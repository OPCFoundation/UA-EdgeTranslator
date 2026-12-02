namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Serilog;
    using System;
    using System.IO.BACnet;
    using System.IO.BACnet.Serialize;
    using System.Net;
    using System.Threading;
    using System.Threading.Channels;
    using System.Threading.Tasks;

    /// <summary>A confirmed request that failed: the device answered with an error, reject or abort, or did not answer.</summary>
    public sealed class BACnetRequestException : Exception
    {
        public BACnetRequestException()
        {
        }

        public BACnetRequestException(string message)
            : base(message)
        {
        }

        public BACnetRequestException(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        public BACnetRequestException(string message, bool isTimeout)
            : base(message)
        {
            IsTimeout = isTimeout;
        }

        /// <summary>True when the device did not answer.</summary>
        public bool IsTimeout { get; }
    }

    /// <summary>A confirmed notification from the device: the service and its parameters, as encoded.</summary>
    public sealed record BACnetNotification(BacnetConfirmedServices Service, byte[] Body);

    /// <summary>
    /// The BACnet/IP connection of an asset: confirmed requests to the device with the service parameters encoded by
    /// the driver, and the confirmed COV and event notifications of the device, acknowledged and handed on in order.
    /// </summary>
    public sealed class BACnetConnection : IDisposable
    {
        private readonly BacnetClient _client;

        private readonly BacnetIpUdpProtocolTransport _transport;

        private readonly SemaphoreSlim _gate = new(1, 1);

        private readonly Channel<BACnetNotification> _notifications = Channel.CreateUnbounded<BACnetNotification>(new UnboundedChannelOptions { SingleReader = true });

        private readonly Func<BACnetNotification, Task> _handler;

        private readonly Task _dispatcher;

        private byte _invokeId = (byte)Random.Shared.Next(256);

        private int _disposed;

        /// <param name="device">The IP endpoint of the device.</param>
        /// <param name="localIp">The local IP address to bind; the port is chosen by the system.</param>
        /// <param name="handler">Receives the notifications of the device, one at a time.</param>
        public BACnetConnection(IPEndPoint device, string localIp, Func<BACnetNotification, Task> handler, int timeoutMs = 3000, int retries = 2)
        {
            ArgumentNullException.ThrowIfNull(device);
            Device = device;
            Address = new BacnetAddress(BacnetAddressTypes.IP, device.Address.MapToIPv4() + ":" + device.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _handler = handler;
            _transport = new BacnetIpUdpProtocolTransport(0, true, localEndpointIp: localIp ?? string.Empty);
            _client = new BacnetClient(_transport, timeoutMs, retries);
            _client.OnConfirmedServiceRequest += OnConfirmedServiceRequest;

            // the library rejects the notifications it has no handler for, after they are acknowledged here
            _client.OnCOVNotification += static (_, _, _, _, _, _, _, _, _, _) => { };
            _client.OnEventNotify += static (_, _, _, _, _) => { };
            _client.Start();
            _dispatcher = Task.Run(DispatchAsync);
        }

        public IPEndPoint Device { get; }

        public BacnetAddress Address { get; }

        /// <summary>The local endpoint the device sends notifications to.</summary>
        public IPEndPoint LocalEndPoint
        {
            get
            {
                IPEndPoint local = _transport.LocalEndPoint;
                return local == null ? null : new IPEndPoint(local.Address.MapToIPv4(), local.Port);
            }
        }

        /// <summary>Sends a confirmed request and returns the service-ack data, or null for a simple ack.</summary>
        public async Task<byte[]> RequestAsync(BacnetConfirmedServices service, byte[] parameters, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                byte invokeId = unchecked(++_invokeId);
                int header = _client.Transport.HeaderLength;
                EncodeBuffer buffer = _client.GetEncodeBuffer(header);
                NPDU.Encode(buffer, BacnetNpduControls.PriorityNormalMessage | BacnetNpduControls.ExpectingReply, Address.RoutedSource, Address.RoutedDestination);
                APDU.EncodeConfirmedServiceRequest(buffer, BacnetPduTypes.PDU_TYPE_CONFIRMED_SERVICE_REQUEST, service, BacnetMaxSegments.MAX_SEG0, _client.Transport.MaxAdpuLength, invokeId, 0, 0);
                buffer.Add(parameters ?? [], parameters?.Length ?? 0);

                using BacnetAsyncResult result = new(_client, Address, invokeId, buffer.buffer, buffer.offset - header, false, _client.TransmitTimeout);
                for (int attempt = 0; attempt <= Math.Max(0, _client.Retries); attempt++)
                {
                    result.Resend();
                    if (await result.GetResultOrTimeout(_client.Timeout, cancellationToken).ConfigureAwait(false))
                    {
                        if (result.Error != null)
                        {
                            throw new BACnetRequestException($"{ServiceName(service)} failed: {result.Error.Message}", false);
                        }

                        return result.Result;
                    }
                }

                throw new BACnetRequestException($"{ServiceName(service)} to the device at {Device} timed out.", true);
            }
            finally
            {
                _gate.Release();
            }
        }

        public static string ServiceName(BacnetConfirmedServices service) => service switch
        {
            BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY => "ReadProperty",
            BacnetConfirmedServices.SERVICE_CONFIRMED_WRITE_PROPERTY => "WriteProperty",
            BacnetConfirmedServices.SERVICE_CONFIRMED_SUBSCRIBE_COV => "SubscribeCOV",
            BacnetConfirmedServices.SERVICE_CONFIRMED_SUBSCRIBE_COV_PROPERTY => "SubscribeCOVProperty",
            BacnetConfirmedServices.SERVICE_CONFIRMED_ADD_LIST_ELEMENT => "AddListElement",
            BacnetConfirmedServices.SERVICE_CONFIRMED_REMOVE_LIST_ELEMENT => "RemoveListElement",
            BacnetConfirmedServices.SERVICE_CONFIRMED_GET_EVENT_INFORMATION => "GetEventInformation",
            BacnetConfirmedServices.SERVICE_CONFIRMED_ACKNOWLEDGE_ALARM => "AcknowledgeAlarm",
            _ => service.ToString()
        };

        private void OnConfirmedServiceRequest(BacnetClient sender, BacnetAddress address, BacnetPduTypes type, BacnetConfirmedServices service, BacnetMaxSegments maxSegments, BacnetMaxAdpu maxAdpu, byte invokeId, byte[] buffer, int offset, int length)
        {
            if (service is not (BacnetConfirmedServices.SERVICE_CONFIRMED_COV_NOTIFICATION or BacnetConfirmedServices.SERVICE_CONFIRMED_EVENT_NOTIFICATION)
                || !Address.Equals(address))
            {
                return;
            }

            try
            {
                sender.SimpleAckResponse(address, service, invokeId);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "BACnet: could not acknowledge a notification of the device at {Device}.", Device);
            }

            byte[] body = new byte[Math.Max(0, length)];
            Array.Copy(buffer, offset, body, 0, body.Length);
            _notifications.Writer.TryWrite(new BACnetNotification(service, body));
        }

        private async Task DispatchAsync()
        {
            await foreach (BACnetNotification notification in _notifications.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (_handler != null)
                    {
                        await _handler(notification).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "BACnet: a notification of the device at {Device} could not be processed.", Device);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _notifications.Writer.TryComplete();
            _client.OnConfirmedServiceRequest -= OnConfirmedServiceRequest;
            try
            {
                _client.Dispose();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                Log.Logger.Debug(ex, "BACnet: closing the connection to {Device} failed.", Device);
            }

            _dispatcher.Wait(TimeSpan.FromSeconds(2));
        }
    }
}
