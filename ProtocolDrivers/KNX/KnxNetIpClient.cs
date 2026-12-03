namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// A KNXnet/IP client for group communication over tunnelling (KNX Standard Volume 3, Part 8, Chapter 4)
    /// or routing (Chapter 5). It keeps the last value received for every group address, as KNX devices
    /// send their changes on their own and the bus is too slow to be polled.
    /// </summary>
    public sealed class KnxNetIpClient : IAsyncDisposable
    {
        private readonly KnxEndpoint _endpoint;
        private readonly KnxSettings _settings;
        private readonly Func<CancellationToken, Task<IKnxTransport>> _connector;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly ConcurrentDictionary<KnxGroupAddress, (KnxGroupData Value, DateTime Timestamp)> _values = new();
        private readonly ConcurrentDictionary<KnxGroupAddress, TaskCompletionSource<KnxGroupData>> _reads = new();
        private readonly ConcurrentDictionary<ushort, TaskCompletionSource<byte[]>> _controlResponses = new();
        private readonly object _stateLock = new();

        private IKnxTransport _transport;
        private CancellationTokenSource _lifetime;
        private Task _receiveLoop;
        private Task _heartbeatLoop;
        private volatile bool _connected;
        private byte _channel;
        private byte _sendSequence;
        private int _expectedSequence;
        private TaskCompletionSource<byte> _pendingAck;
        private byte _pendingAckSequence;
        private TaskCompletionSource<bool> _pendingConfirmation;
        private KnxGroupAddress _pendingConfirmationAddress;
        private long _routingPausedUntil;

        public KnxNetIpClient(KnxEndpoint endpoint, KnxSettings settings, Func<CancellationToken, Task<IKnxTransport>> connector = null)
        {
            _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _settings = settings ?? new KnxSettings();
            _connector = connector ?? (ct => UdpKnxTransport.OpenAsync(endpoint, ct));
        }

        /// <summary>The interval of the connection state requests that keep a tunnel open; the server drops it after 120 s.</summary>
        public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>The time to wait for a connect, connection state or disconnect response.</summary>
        public TimeSpan ControlTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The time to wait for the acknowledgement of a tunnelling request.</summary>
        public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(1);

        public bool IsConnected => _connected;

        /// <summary>The individual address the tunnelling server assigned, or the configured one for routing.</summary>
        public KnxIndividualAddress IndividualAddress { get; private set; }

        /// <summary>Raised for every group value received, from the receive loop.</summary>
        public event Action<KnxGroupAddress, KnxGroupData> GroupValueReceived;

        public async Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            await DisconnectAsync().ConfigureAwait(false);

            IKnxTransport transport = await _connector(cancellationToken).ConfigureAwait(false);
            CancellationTokenSource lifetime = new();
            lock (_stateLock)
            {
                _transport = transport;
                _lifetime = lifetime;
                _sendSequence = 0;
                _expectedSequence = 0;
                _routingPausedUntil = 0;
            }

            Task receiveLoop = Task.Run(() => ReceiveLoopAsync(transport, lifetime.Token), CancellationToken.None);
            lock (_stateLock)
            {
                _receiveLoop = receiveLoop;
            }

            if (_endpoint.IsRouting)
            {
                IndividualAddress = _settings.IndividualAddress;
                _connected = true;
                return;
            }

            try
            {
                byte[] response = await ControlRequestAsync(
                    transport,
                    KnxFrames.ConnectRequest(transport.LocalEndPoint, transport.LocalEndPoint),
                    KnxServices.ConnectResponse,
                    cancellationToken).ConfigureAwait(false);

                // channel id, status, data endpoint HPAI and the connection response data block
                byte status = response[KnxFrames.HeaderLength + 1];
                if (status != 0)
                {
                    throw new IOException($"The KNXnet/IP server {_endpoint} refused the tunnelling connection: {DescribeStatus(status)}.");
                }

                _channel = response[KnxFrames.HeaderLength];
                int crd = KnxFrames.HeaderLength + 2 + 8;
                IndividualAddress = (response.Length >= crd + 4) ? new KnxIndividualAddress((ushort)((response[crd + 2] << 8) | response[crd + 3])) : default;
                Task heartbeatLoop = Task.Run(() => HeartbeatLoopAsync(transport, lifetime.Token), CancellationToken.None);
                lock (_stateLock)
                {
                    _heartbeatLoop = heartbeatLoop;
                    _connected = true;
                }
                Log.Logger.Information("Connected to the KNXnet/IP tunnelling server {Endpoint} on channel {Channel} as {Address}.", _endpoint, _channel, IndividualAddress);
            }
            catch
            {
                await DisconnectAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>Closes the tunnel, if any, and the transport. Never throws.</summary>
        public async Task DisconnectAsync()
        {
            IKnxTransport transport;
            CancellationTokenSource lifetime;
            Task receiveLoop;
            Task heartbeatLoop;
            bool wasConnected;
            lock (_stateLock)
            {
                wasConnected = _connected;
                transport = _transport;
                lifetime = _lifetime;
                receiveLoop = _receiveLoop;
                heartbeatLoop = _heartbeatLoop;
                _transport = null;
                _lifetime = null;
                _receiveLoop = null;
                _heartbeatLoop = null;
                _connected = false;
            }

            if (transport == null)
            {
                return;
            }

            if (wasConnected && !_endpoint.IsRouting)
            {
                try
                {
                    // the response is not awaited for long: the transport is closed either way
                    TaskCompletionSource<byte[]> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _controlResponses[KnxServices.DisconnectResponse] = response;
                    await transport.SendAsync(KnxFrames.DisconnectRequest(_channel, transport.LocalEndPoint), CancellationToken.None).ConfigureAwait(false);
                    await Task.WhenAny(response.Task, Task.Delay(TimeSpan.FromMilliseconds(Math.Min(ControlTimeout.TotalMilliseconds, 1000)))).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "The KNXnet/IP disconnect request to {Endpoint} failed.", _endpoint);
                }
                finally
                {
                    _controlResponses.TryRemove(KnxServices.DisconnectResponse, out _);
                }
            }

            try
            {
                lifetime?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // already closed
            }

            transport.Dispose();
            try
            {
                if (receiveLoop != null)
                {
                    await receiveLoop.ConfigureAwait(false);
                }

                if (heartbeatLoop != null)
                {
                    await heartbeatLoop.ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "A KNXnet/IP background task of {Endpoint} ended with an error.", _endpoint);
            }

            lifetime?.Dispose();
            FailPending(new IOException($"The connection to {_endpoint} was closed."));
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            _sendLock.Dispose();
        }

        /// <summary>The last value received for a group address, and the UTC time it was received.</summary>
        public bool TryGetValue(KnxGroupAddress address, out KnxGroupData value, out DateTime timestamp)
        {
            if (_values.TryGetValue(address, out (KnxGroupData Value, DateTime Timestamp) entry))
            {
                value = entry.Value;
                timestamp = entry.Timestamp;
                return true;
            }

            value = null;
            timestamp = default;
            return false;
        }

        /// <summary>
        /// Sends a GroupValue_Read and waits for the GroupValue_Response, or any GroupValue_Write, of the group
        /// address. Concurrent reads of one group address share one request.
        /// </summary>
        /// <exception cref="TimeoutException">No device answered within the timeout.</exception>
        public async Task<KnxGroupData> ReadAsync(KnxGroupAddress address, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<KnxGroupData> waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<KnxGroupData> shared = _reads.GetOrAdd(address, waiter);
            if (ReferenceEquals(shared, waiter))
            {
                try
                {
                    await SendGroupAsync(address, KnxCemi.GroupValueRead, null, false, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _reads.TryRemove(new(address, waiter));
                    waiter.TrySetException(ex);
                    throw;
                }
            }

            try
            {
                return await shared.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _reads.TryRemove(new(address, shared));
                throw new TimeoutException($"No device answered the read of group address {address} within {timeout.TotalMilliseconds} ms.");
            }
        }

        /// <summary>
        /// Sends a GroupValue_Write. Over tunnelling it waits for the confirmation that the telegram was sent
        /// on the bus; the value is then kept as the last value of the group address.
        /// </summary>
        public async Task WriteAsync(KnxGroupAddress address, KnxGroupData value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(value);
            await SendGroupAsync(address, KnxCemi.GroupValueWrite, value, true, cancellationToken).ConfigureAwait(false);
            _values[address] = (value, DateTime.UtcNow);
        }

        private async Task SendGroupAsync(KnxGroupAddress address, int service, KnxGroupData value, bool confirm, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                IKnxTransport transport = _transport;
                if (!_connected || (transport == null))
                {
                    throw new IOException($"Not connected to the KNXnet/IP endpoint {_endpoint}.");
                }

                if (_endpoint.IsRouting)
                {
                    long wait = Interlocked.Read(ref _routingPausedUntil) - Environment.TickCount64;
                    if (wait > 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(wait), cancellationToken).ConfigureAwait(false);
                    }

                    byte[] indication = KnxFrames.GroupData(KnxCemi.LDataInd, _settings.IndividualAddress.Value, address, service, value);
                    await transport.SendAsync(KnxFrames.RoutingIndication(indication), cancellationToken).ConfigureAwait(false);
                    return;
                }

                TaskCompletionSource<bool> confirmation = null;
                if (confirm)
                {
                    confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_stateLock)
                    {
                        _pendingConfirmation = confirmation;
                        _pendingConfirmationAddress = address;
                    }
                }

                try
                {
                    byte[] request = KnxFrames.GroupData(KnxCemi.LDataReq, 0, address, service, value);
                    await SendTunnelledAsync(transport, request, cancellationToken).ConfigureAwait(false);

                    if (confirmation != null)
                    {
                        bool sent;
                        try
                        {
                            sent = await confirmation.Task.WaitAsync(TimeSpan.FromMilliseconds(_settings.Timeout), cancellationToken).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            throw new TimeoutException($"The KNXnet/IP server {_endpoint} did not confirm the write to group address {address} within {_settings.Timeout} ms.");
                        }

                        if (!sent)
                        {
                            throw new IOException($"The write to group address {address} could not be sent on the KNX bus (negative confirmation).");
                        }
                    }
                }
                finally
                {
                    if (confirmation != null)
                    {
                        lock (_stateLock)
                        {
                            _pendingConfirmation = null;
                        }
                    }
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>
        /// Sends a tunnelling request and waits for its acknowledgement. A request that is not acknowledged is
        /// repeated once; if that is not acknowledged either, the tunnel is closed, as the standard requires.
        /// </summary>
        private async Task SendTunnelledAsync(IKnxTransport transport, byte[] cemi, CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                TaskCompletionSource<byte> ack = new(TaskCreationOptions.RunContinuationsAsynchronously);
                byte sequence;
                lock (_stateLock)
                {
                    sequence = _sendSequence;
                    _pendingAckSequence = sequence;
                    _pendingAck = ack;
                }

                await transport.SendAsync(KnxFrames.TunnellingRequest(_channel, sequence, cemi), cancellationToken).ConfigureAwait(false);

                byte status;
                try
                {
                    status = await ack.Task.WaitAsync(AckTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    continue;
                }
                finally
                {
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_pendingAck, ack))
                        {
                            _pendingAck = null;
                        }
                    }
                }

                lock (_stateLock)
                {
                    _sendSequence = unchecked((byte)(sequence + 1));
                }

                if (status != 0)
                {
                    throw new IOException($"The KNXnet/IP server {_endpoint} rejected the tunnelling request: {DescribeStatus(status)}.");
                }

                return;
            }

            Log.Logger.Warning("The KNXnet/IP server {Endpoint} did not acknowledge a tunnelling request; closing the tunnel.", _endpoint);
            _ = DisconnectAsync();
            throw new TimeoutException($"The KNXnet/IP server {_endpoint} did not acknowledge the tunnelling request.");
        }

        private async Task<byte[]> ControlRequestAsync(IKnxTransport transport, byte[] request, ushort responseService, CancellationToken cancellationToken)
        {
            TaskCompletionSource<byte[]> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _controlResponses[responseService] = response;
            try
            {
                await transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
                return await response.Task.WaitAsync(ControlTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"The KNXnet/IP server {_endpoint} did not respond within {ControlTimeout.TotalSeconds} s.");
            }
            finally
            {
                _controlResponses.TryRemove(new(responseService, response));
            }
        }

        private async Task HeartbeatLoopAsync(IKnxTransport transport, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(HeartbeatInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                bool alive = false;
                for (int attempt = 0; (attempt < 3) && !alive && !cancellationToken.IsCancellationRequested; attempt++)
                {
                    try
                    {
                        byte[] response = await ControlRequestAsync(
                            transport,
                            KnxFrames.ConnectionStateRequest(_channel, transport.LocalEndPoint),
                            KnxServices.ConnectionStateResponse,
                            cancellationToken).ConfigureAwait(false);
                        alive = response[KnxFrames.HeaderLength + 1] == 0;
                        if (!alive)
                        {
                            Log.Logger.Warning("The KNXnet/IP server {Endpoint} reports the tunnel as broken: {Status}.", _endpoint, DescribeStatus(response[KnxFrames.HeaderLength + 1]));
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Debug(ex, "The connection state request to {Endpoint} failed.", _endpoint);
                    }
                }

                if (!alive && !cancellationToken.IsCancellationRequested)
                {
                    Log.Logger.Warning("The tunnel to the KNXnet/IP server {Endpoint} is lost.", _endpoint);
                    _connected = false;
                    FailPending(new IOException($"The tunnel to {_endpoint} is lost."));
                    return;
                }
            }
        }

        private async Task ReceiveLoopAsync(IKnxTransport transport, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[] frame;
                try
                {
                    frame = await transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        Log.Logger.Warning(ex, "Receiving from the KNXnet/IP endpoint {Endpoint} failed.", _endpoint);
                        _connected = false;
                        FailPending(new IOException($"The connection to {_endpoint} failed.", ex));
                    }

                    return;
                }

                try
                {
                    await HandleFrameAsync(transport, frame, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Ignoring a KNXnet/IP frame from {Endpoint} that could not be processed.", _endpoint);
                }
            }
        }

        private async Task HandleFrameAsync(IKnxTransport transport, byte[] frame, CancellationToken cancellationToken)
        {
            if ((frame == null) || !KnxFrames.TryReadHeader(frame, out ushort service))
            {
                return;
            }

            int body = KnxFrames.HeaderLength;
            switch (service)
            {
                case KnxServices.TunnellingRequest:
                {
                    if ((frame.Length < body + 4) || (frame[body + 1] != _channel) || _endpoint.IsRouting)
                    {
                        return;
                    }

                    byte sequence = frame[body + 2];
                    int expected = Volatile.Read(ref _expectedSequence);
                    if (sequence == expected)
                    {
                        Volatile.Write(ref _expectedSequence, (expected + 1) & 0xFF);
                        await transport.SendAsync(KnxFrames.TunnellingAck(_channel, sequence, 0), cancellationToken).ConfigureAwait(false);
                        HandleCemi(frame.AsSpan(body + frame[body]));
                    }
                    else if (sequence == ((expected + 255) & 0xFF))
                    {
                        // a repetition of the last request: acknowledge it again, but do not process it twice
                        await transport.SendAsync(KnxFrames.TunnellingAck(_channel, sequence, 0), cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                case KnxServices.TunnellingAck:
                {
                    if ((frame.Length < body + 4) || (frame[body + 1] != _channel))
                    {
                        return;
                    }

                    lock (_stateLock)
                    {
                        if ((_pendingAck != null) && (_pendingAckSequence == frame[body + 2]))
                        {
                            _pendingAck.TrySetResult(frame[body + 3]);
                        }
                    }

                    return;
                }

                case KnxServices.RoutingIndication:
                    if (_endpoint.IsRouting)
                    {
                        HandleCemi(frame.AsSpan(body));
                    }

                    return;

                case KnxServices.RoutingBusy:
                    if (_endpoint.IsRouting && (frame.Length >= body + 4))
                    {
                        int waitTime = (frame[body + 2] << 8) | frame[body + 3];
                        Interlocked.Exchange(ref _routingPausedUntil, Environment.TickCount64 + Math.Clamp(waitTime, 20, 100));
                    }

                    return;

                case KnxServices.DisconnectRequest:
                    if ((frame.Length >= body + 2) && (frame[body] == _channel) && !_endpoint.IsRouting)
                    {
                        Log.Logger.Warning("The KNXnet/IP server {Endpoint} closed the tunnel.", _endpoint);
                        await transport.SendAsync(KnxFrames.DisconnectResponse(_channel, 0), cancellationToken).ConfigureAwait(false);
                        _connected = false;
                        FailPending(new IOException($"The KNXnet/IP server {_endpoint} closed the tunnel."));
                    }

                    return;

                case KnxServices.ConnectResponse:
                case KnxServices.ConnectionStateResponse:
                case KnxServices.DisconnectResponse:
                    if ((frame.Length >= body + 2) && _controlResponses.TryRemove(service, out TaskCompletionSource<byte[]> response))
                    {
                        response.TrySetResult(frame);
                    }

                    return;

                default:
                    return;
            }
        }

        private void HandleCemi(ReadOnlySpan<byte> cemi)
        {
            KnxGroupTelegram telegram = KnxFrames.ParseGroupTelegram(cemi);
            if (telegram == null)
            {
                return;
            }

            if (telegram.MessageCode == KnxCemi.LDataCon)
            {
                lock (_stateLock)
                {
                    if ((_pendingConfirmation != null) && (_pendingConfirmationAddress == telegram.Destination) && (telegram.Service == KnxCemi.GroupValueWrite))
                    {
                        _pendingConfirmation.TrySetResult(!telegram.ConfirmationError);
                    }
                }

                return;
            }

            if (telegram.Service is not (KnxCemi.GroupValueWrite or KnxCemi.GroupValueResponse))
            {
                return;
            }

            _values[telegram.Destination] = (telegram.Value, DateTime.UtcNow);
            if (_reads.TryRemove(telegram.Destination, out TaskCompletionSource<KnxGroupData> waiter))
            {
                waiter.TrySetResult(telegram.Value);
            }

            try
            {
                GroupValueReceived?.Invoke(telegram.Destination, telegram.Value);
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "A handler of KNX group values failed.");
            }
        }

        private void FailPending(Exception error)
        {
            foreach (KnxGroupAddress address in _reads.Keys)
            {
                if (_reads.TryRemove(address, out TaskCompletionSource<KnxGroupData> waiter))
                {
                    waiter.TrySetException(error);
                }
            }

            lock (_stateLock)
            {
                _pendingAck?.TrySetException(error);
                _pendingConfirmation?.TrySetException(error);
            }
        }

        private static string DescribeStatus(byte status)
        {
            return status switch
            {
                0x01 => "host protocol type not supported (0x01)",
                0x02 => "protocol version not supported (0x02)",
                0x04 => "sequence number out of order (0x04)",
                0x21 => "no active connection with this channel (0x21)",
                0x22 => "connection type not supported (0x22)",
                0x23 => "connection option not supported (0x23)",
                0x24 => "all tunnelling connections are in use (0x24)",
                0x26 => "data connection error (0x26)",
                0x27 => "KNX subnetwork connection error (0x27)",
                0x29 => "tunnelling layer not supported (0x29)",
                _ => $"error 0x{status:X2}"
            };
        }
    }
}
