namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Serilog;
    using System;
    using System.IO.BACnet;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// BACnet/IP unicast to one device. The transport of the library handles datagrams in parallel, so a notification
    /// can overtake the one before it; this transport hands them on one after the other, in the order they arrive.
    /// Its receivers must not wait for another datagram.
    /// </summary>
    internal sealed class BACnetUnicastTransport : BacnetTransportBase
    {
        private const int BvlcHeaderLength = 4;

        private const byte BvlcType = 0x81;

        private const byte OriginalUnicastNpdu = 0x0A;

        private const int ReceiveBufferSize = 1024 * 1024;

        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        private readonly IPEndPoint _bind;

        private int _disposed;

        /// <param name="localIp">The local IP address to bind, all addresses when empty; the port is chosen by the system.</param>
        public BACnetUnicastTransport(string localIp)
        {
            _bind = new IPEndPoint(string.IsNullOrEmpty(localIp) ? IPAddress.Any : IPAddress.Parse(localIp), 0);
            Type = BacnetAddressTypes.IP;
            HeaderLength = BvlcHeaderLength;
            MaxBufferLength = 1472;
            MaxAdpuLength = BacnetMaxAdpu.MAX_APDU1476;
        }

        /// <summary>The local endpoint, or null once the transport is closed.</summary>
        public IPEndPoint LocalEndPoint => Volatile.Read(ref _disposed) == 0 ? (IPEndPoint)_socket.LocalEndPoint : null;

        public override void Start()
        {
            if (OperatingSystem.IsWindows())
            {
                // SIO_UDP_CONNRESET: otherwise an ICMP port unreachable fails the next receive
                _socket.IOControl(unchecked((int)0x9800000C), [0], null);
            }

            _socket.ExclusiveAddressUse = true;
            _socket.ReceiveBufferSize = ReceiveBufferSize;
            _socket.Bind(_bind);
            _ = Task.Run(ReceiveAsync);
        }

        private async Task ReceiveAsync()
        {
            byte[] buffer = new byte[ushort.MaxValue];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    SocketReceiveFromResult received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any).ConfigureAwait(false);
                    int length = received.ReceivedBytes;
                    if (length <= BvlcHeaderLength || buffer[0] != BvlcType || buffer[1] != OriginalUnicastNpdu || ((buffer[2] << 8) | buffer[3]) != length)
                    {
                        continue;
                    }

                    // the receivers keep the datagram of an answer
                    byte[] datagram = buffer.AsSpan(0, length).ToArray();
                    BacnetIpUdpProtocolTransport.Convert((IPEndPoint)received.RemoteEndPoint, out BacnetAddress sender);
                    InvokeMessageRecieved(datagram, BvlcHeaderLength, length - BvlcHeaderLength, sender);
                }
                catch (Exception) when (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Logger.Warning(ex, "BACnet: a datagram could not be processed.");
                }
            }
        }

        public override int Send(byte[] buffer, int offset, int dataLength, BacnetAddress address, bool waitForTransmission, int timeout)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            int start = offset - BvlcHeaderLength;
            int length = dataLength + BvlcHeaderLength;
            buffer[start] = BvlcType;
            buffer[start + 1] = OriginalUnicastNpdu;
            buffer[start + 2] = (byte)(length >> 8);
            buffer[start + 3] = (byte)length;
            BacnetIpUdpProtocolTransport.Convert(address, out IPEndPoint receiver);
            try
            {
                return _socket.SendTo(buffer, start, length, SocketFlags.None, receiver);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // the request is sent again or times out
                Serilog.Log.Logger.Debug(ex, "BACnet: sending to {Device} failed.", receiver);
                return 0;
            }
        }

        public override BacnetAddress GetBroadcastAddress() => throw new NotSupportedException("The connection to a BACnet device does not broadcast.");

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _socket.Dispose();
            }
        }
    }
}
