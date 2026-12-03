namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using System;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>The datagram transport of a KNXnet/IP connection.</summary>
    public interface IKnxTransport : IDisposable
    {
        /// <summary>The local endpoint announced to a tunnelling server, or null to ask it to reply to the sender (route back).</summary>
        IPEndPoint LocalEndPoint { get; }

        Task SendAsync(byte[] datagram, CancellationToken cancellationToken);

        /// <summary>Receives the next datagram; throws when the transport is closed.</summary>
        Task<byte[]> ReceiveAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// The UDP transport of KNXnet/IP: a socket connected to the tunnelling server, or a socket that has
    /// joined the routing multicast group.
    /// </summary>
    public sealed class UdpKnxTransport : IKnxTransport
    {
        private readonly UdpClient _client;
        private readonly IPEndPoint _remote;
        private readonly bool _routing;

        private UdpKnxTransport(UdpClient client, IPEndPoint remote, bool routing)
        {
            _client = client;
            _remote = remote;
            _routing = routing;
            LocalEndPoint = routing ? null : client.Client.LocalEndPoint as IPEndPoint;
        }

        public IPEndPoint LocalEndPoint { get; }

        /// <summary>Opens the transport to the endpoint of a Thing.</summary>
        public static async Task<IKnxTransport> OpenAsync(KnxEndpoint endpoint, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            if (!IPAddress.TryParse(endpoint.Host, out IPAddress address))
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
                address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? throw new SocketException((int)SocketError.HostNotFound);
            }

            IPEndPoint remote = new(address, endpoint.Port);
            UdpClient client = new(AddressFamily.InterNetwork);
            try
            {
                if (endpoint.IsRouting)
                {
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    client.Client.Bind(new IPEndPoint(IPAddress.Any, endpoint.Port));
                    client.JoinMulticastGroup(address);
                    client.MulticastLoopback = false;
                    return new UdpKnxTransport(client, remote, true);
                }

                client.Connect(remote);
                return new UdpKnxTransport(client, remote, false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public async Task SendAsync(byte[] datagram, CancellationToken cancellationToken)
        {
            if (_routing)
            {
                await _client.SendAsync(datagram, _remote, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _client.SendAsync(datagram, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
        {
            UdpReceiveResult result = await _client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            return result.Buffer;
        }

        public void Dispose()
        {
            _client.Dispose();
        }
    }
}
