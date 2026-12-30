namespace Opc.Ua.Edge.Translator.Tests
{
    using LoRaWan;
    using LoRaWan.NetworkServer;
    using LoRaWan.NetworkServer.BasicsStation;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.Extensions.Logging;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.WebSockets;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Only gateways with a trusted certificate may connect to the LoRaWAN network server over TLS,
    /// and each of them only under the EUI in its certificate.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class StationCertificatesTests : IDisposable
    {
        private const string Gateway = "2CCF67FFFE005678";
        private const string OtherGateway = "2CCF67FFFE009999";
        private const string Refusal = "The certificate does not belong to this gateway.";

        private readonly TestWorkingDirectory _directory = new();
        private readonly DeviceCertificateStore _store = StationCertificates.OpenStore();
        private readonly DiagnosticsService _diagnostics = new();
        private readonly X509Certificate2 _applicationCertificate = TestCertificates.Create("CN=UAEdgeTranslator");
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
        private string _serverThumbprint;

        public StationCertificatesTests()
        {
            Directory.CreateDirectory("settings");
            Directory.CreateDirectory(Path.Combine("pki", "own", "private"));
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(StationCertificates.AllowUntrustedVariable, null);
            WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.TryRemove(StationEui.Parse(Gateway), out _);
            WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.TryRemove(StationEui.Parse(OtherGateway), out _);
            _timeout.Dispose();
            _applicationCertificate.Dispose();
            _directory.Dispose();
        }

        [Theory]
        [InlineData("CN=2CCF67FFFE005678", Gateway, true)]
        [InlineData("CN=2ccf67fffe005678, O=Vendor", Gateway, true)]
        [InlineData("CN=2C-CF-67-FF-FE-00-56-78", "2ccf:67ff:fe00:5678", true)]
        [InlineData("CN=2CCF67FFFE005678", OtherGateway, false)]
        [InlineData("CN=2CCF67FFFE005678", "", false)]
        [InlineData("CN=eui 2CCF67FFFE005678", Gateway, false)]
        [InlineData("CN=2CCF67FFFE005678, CN=2CCF67FFFE009999", Gateway, false)]
        [InlineData("O=2CCF67FFFE005678", Gateway, false)]
        public void A_gateway_may_only_use_the_eui_in_its_certificate(string subject, string eui, bool allowed)
        {
            using X509Certificate2 certificate = TestCertificates.Create(subject);

            Assert.Equal(allowed, StationCertificates.IsAllowed(_store, certificate, eui));
        }

        [Fact]
        public void A_different_name_in_the_certificate_can_be_mapped()
        {
            File.WriteAllText(Path.Combine("settings", "lorawan-certificate-names.json"), /*lang=json,strict*/ """{ "2c-cf-67-ff-fe-00-56-78": "gateway-roof" }""");
            using X509Certificate2 mapped = TestCertificates.Create("CN=gateway-roof");
            using X509Certificate2 own = TestCertificates.Create("CN=" + Gateway);

            Assert.True(StationCertificates.IsAllowed(_store, mapped, Gateway));
            Assert.False(StationCertificates.IsAllowed(_store, mapped, OtherGateway));
            Assert.False(StationCertificates.IsAllowed(_store, own, Gateway));
        }

        [Theory]
        [InlineData("router-data/" + Gateway)]
        [InlineData("router-info")]
        public async Task A_gateway_without_a_certificate_is_refused(string path)
        {
            await using WebApplication server = await StartServerAsync();

            Assert.Null(await TryConnectAsync(server, null, path));
        }

        [Fact]
        public async Task A_gateway_can_connect_once_it_is_trusted_and_until_it_is_deleted()
        {
            await using WebApplication server = await StartServerAsync();

            // The openssl command in the README creates a certificate that is marked as a CA.
            using X509Certificate2 certificate = TestCertificates.Create("CN=" + Gateway, isCa: true);

            Assert.Null(await TryConnectAsync(server, certificate, "router-data/" + Gateway));
            Assert.Equal(certificate.Thumbprint, Assert.Single(GetOverview().RejectedCertificates).Thumbprint);

            Assert.True(_diagnostics.TrustRejectedCertificate(certificate.Thumbprint, _store.Name).Success);
            using (ClientWebSocket socket = await TryConnectAsync(server, certificate, "router-data/" + Gateway))
            {
                Assert.Equal(WebSocketState.Open, socket?.State);
            }

            // It is not trusted as an OPC UA client.
            Assert.False(Directory.Exists(Path.Combine("pki", "trusted", "certs")));

            Assert.True(_diagnostics.UntrustCertificate(certificate.Thumbprint, _store.Name).Success);
            Assert.Null(await TryConnectAsync(server, certificate, "router-data/" + Gateway));
        }

        [Fact]
        public async Task A_gateway_of_a_trusted_ca_can_send_a_discovery_request_and_connect()
        {
            using X509Certificate2 ca = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 certificate = TestCertificates.Create("CN=" + Gateway, ca);
            Directory.CreateDirectory(_store.IssuerDirectory);
            File.WriteAllText(Path.Combine(_store.IssuerDirectory, "ca.pem"), ca.ExportCertificatePem());
            await using WebApplication server = await StartServerAsync();

            using ClientWebSocket discovery = await TryConnectAsync(server, certificate, "router-info");
            Assert.NotNull(discovery);
            await AssertDiscoveryIsAllowedAsync(discovery, Gateway);
            using ClientWebSocket data = await TryConnectAsync(server, certificate, "router-data/" + Gateway);

            Assert.Equal(WebSocketState.Open, data?.State);
        }

        [Fact]
        public async Task A_gateway_cannot_take_over_the_connection_of_another_one()
        {
            using X509Certificate2 victim = TestCertificates.Create("CN=" + Gateway);
            using X509Certificate2 attacker = TestCertificates.Create("CN=" + OtherGateway);
            Trust(victim);
            Trust(attacker);
            await using WebApplication server = await StartServerAsync();
            using ClientWebSocket socket = await TryConnectAsync(server, victim, "router-data/" + Gateway);
            Assert.NotNull(socket);
            WebSocket connection = await WaitForConnectionAsync(Gateway);

            HttpStatusCode status = 0;
            Assert.Null(await TryConnectAsync(server, attacker, "router-data/" + Gateway, s => status = s));
            Assert.Equal(HttpStatusCode.Forbidden, status);

            // A discovery request names the gateway in its message instead of the URL.
            using ClientWebSocket discovery = await TryConnectAsync(server, attacker, "router-info");
            Assert.NotNull(discovery);
            JObject answer = await DiscoverAsync(discovery, Gateway);
            Assert.Equal(Refusal, (string)answer["error"]);
            Assert.Null(answer["uri"]);
            WebSocketReceiveResult closed = await discovery.ReceiveAsync(new byte[256], _timeout.Token);
            Assert.Equal(WebSocketCloseStatus.PolicyViolation, closed.CloseStatus);

            Assert.Same(connection, WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways[StationEui.Parse(Gateway)].WebSocket);
            Assert.Equal(WebSocketState.Open, connection.State);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Without_the_check_any_gateway_can_connect(bool hasCertificate)
        {
            Environment.SetEnvironmentVariable(StationCertificates.AllowUntrustedVariable, "1");
            using X509Certificate2 certificate = TestCertificates.Create("CN=Something else");
            await using WebApplication server = await StartServerAsync();

            using ClientWebSocket data = await TryConnectAsync(server, hasCertificate ? certificate : null, "router-data/" + Gateway);
            using ClientWebSocket discovery = await TryConnectAsync(server, hasCertificate ? certificate : null, "router-info");

            Assert.Equal(WebSocketState.Open, data?.State);
            await AssertDiscoveryIsAllowedAsync(discovery, OtherGateway);
            Assert.True(GetOverview().AllowsUntrusted);
            Assert.Equal(hasCertificate ? 1 : 0, GetOverview().RejectedCertificates.Count);
        }

        private DeviceStoreOverview GetOverview() =>
            _diagnostics.GetCertificateOverview().DeviceStores.Single(s => s.Name == _store.Name);

        private void Trust(X509Certificate2 certificate)
        {
            Directory.CreateDirectory(_store.TrustedDirectory);
            File.WriteAllBytes(Path.Combine(_store.TrustedDirectory, certificate.Thumbprint + ".der"), certificate.RawData);
        }

        /// <summary>Starts the network server with its own TLS settings, but on a free local port.</summary>
        private async Task<WebApplication> StartServerAsync()
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost
                .UseUrls("https://127.0.0.1:0")
                .UseKestrel(o => o.ConfigureHttpsDefaults(https =>
                {
                    BasicsStationNetworkServer.ConfigureHttpsSettings(_store, _applicationCertificate, https);
                    _serverThumbprint = https.ServerCertificate.Thumbprint;
                }));

            BasicsStationNetworkServerStartup startup = new();
            startup.ConfigureServices(builder.Services);
            WebApplication server = builder.Build();
            startup.Configure(server);
            await server.StartAsync(_timeout.Token);
            return server;
        }

        /// <summary>Connects as a gateway; returns null if the server refuses.</summary>
        private async Task<ClientWebSocket> TryConnectAsync(WebApplication server, X509Certificate2 certificate, string path, Action<HttpStatusCode> status = null)
        {
            ClientWebSocket socket = new();
            if (certificate != null)
            {
                socket.Options.ClientCertificates.Add(certificate);
            }

            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.RemoteCertificateValidationCallback = (_, received, _, _) => received?.GetCertHashString() == _serverThumbprint;

            try
            {
                await socket.ConnectAsync(new Uri(server.Urls.Single().Replace("https://", "wss://", StringComparison.Ordinal) + "/" + path), _timeout.Token);
                return socket;
            }
            catch (WebSocketException)
            {
                status?.Invoke(socket.HttpStatusCode);
                socket.Dispose();
                return null;
            }
        }

        /// <summary>
        /// Only an allowed gateway is registered. Its answer has no URI on Windows, as the server needs
        /// a MAC address for it, which the loopback adapter does not have there.
        /// </summary>
        private async Task AssertDiscoveryIsAllowedAsync(ClientWebSocket socket, string eui)
        {
            Assert.NotEqual(Refusal, (string)(await DiscoverAsync(socket, eui))["error"]);
            Assert.Contains(StationEui.Parse(eui), WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.Keys);
        }

        /// <summary>Sends a discovery request with the EUI in the ID6 notation of LoRa Basics Station.</summary>
        private async Task<JObject> DiscoverAsync(ClientWebSocket socket, string eui)
        {
            string router = Id6.Format(StationEui.Parse(eui).AsUInt64, Id6.FormatOptions.Lowercase);
            await socket.SendAsync(Encoding.UTF8.GetBytes($$"""{"router":"{{router}}"}"""), WebSocketMessageType.Text, true, _timeout.Token);
            byte[] buffer = new byte[4096];
            WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, _timeout.Token);
            Assert.Equal(WebSocketMessageType.Text, received.MessageType);
            return JObject.Parse(Encoding.UTF8.GetString(buffer, 0, received.Count));
        }

        private async Task<WebSocket> WaitForConnectionAsync(string eui)
        {
            while (true)
            {
                if (WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.TryGetValue(StationEui.Parse(eui), out GatewayConnection connection))
                {
                    return connection.WebSocket;
                }

                await Task.Delay(10, _timeout.Token);
            }
        }
    }
}
