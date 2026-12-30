namespace Opc.Ua.Edge.Translator.Tests
{
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.Extensions.Logging;
    using OCPPCentralSystem;
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.WebSockets;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Only charge points with a trusted certificate may connect to the OCPP central system over
    /// TLS, and each of them only under the ID in its certificate.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class ChargePointCertificatesTests : IDisposable
    {
        private readonly TestWorkingDirectory _directory = new();
        private readonly DeviceCertificateStore _store = ChargePointCertificates.OpenStore();
        private readonly DiagnosticsService _diagnostics = new();
        private readonly X509Certificate2 _serverCertificate = TestCertificates.Create("CN=localhost");
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

        public ChargePointCertificatesTests()
        {
            Directory.CreateDirectory("settings");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(ChargePointCertificates.AllowUntrustedVariable, null);
            _timeout.Dispose();
            _serverCertificate.Dispose();
            _directory.Dispose();
        }

        [Theory]
        [InlineData("CN=CP-1", "CP-1", true)]
        [InlineData("CN=cp-1, O=Vendor", "CP-1", true)]
        [InlineData("CN=CP-1", "CP-2", false)]
        [InlineData("CN=CP-1", "", false)]
        [InlineData("O=CP-1", "CP-1", false)]
        [InlineData("CN=CP-1, CN=CP-2", "CP-1", false)]
        [InlineData("O=\"Vendor, CN=CP-1\", CN=CP-2", "CP-1", false)]
        public void A_charge_point_may_only_use_the_id_in_its_certificate(string subject, string id, bool allowed)
        {
            using X509Certificate2 certificate = TestCertificates.Create(subject);

            Assert.Equal(allowed, ChargePointCertificates.IsAllowed(_store, certificate, id));
        }

        [Fact]
        public void A_charge_point_without_a_certificate_is_not_allowed()
        {
            Assert.False(ChargePointCertificates.IsAllowed(_store, null, "CP-1"));
        }

        [Fact]
        public void A_different_name_in_the_certificate_can_be_mapped()
        {
            WriteNames(/*lang=json,strict*/ """{ "CP-1": "SN0001" }""");
            using X509Certificate2 mapped = TestCertificates.Create("CN=SN0001");
            using X509Certificate2 own = TestCertificates.Create("CN=CP-1");
            using X509Certificate2 other = TestCertificates.Create("CN=CP-2");

            Assert.True(ChargePointCertificates.IsAllowed(_store, mapped, "cp-1"));
            Assert.False(ChargePointCertificates.IsAllowed(_store, mapped, "CP-2"));
            Assert.False(ChargePointCertificates.IsAllowed(_store, own, "CP-1"));
            Assert.True(ChargePointCertificates.IsAllowed(_store, other, "CP-2"));
        }

        [Fact]
        public void A_names_file_with_an_error_lets_nobody_in()
        {
            WriteNames("{ not json");
            using X509Certificate2 certificate = TestCertificates.Create("CN=CP-1");

            Assert.False(ChargePointCertificates.IsAllowed(_store, certificate, "CP-1"));
        }

        [Fact]
        public async Task A_charge_point_can_connect_once_it_is_trusted_and_until_it_is_deleted()
        {
            await using WebApplication server = await StartServerAsync();
            using X509Certificate2 certificate = TestCertificates.Create("CN=CP-TRUST");

            Assert.Null(await TryConnectAsync(server, certificate, "CP-TRUST"));
            Assert.Equal(certificate.Thumbprint, Assert.Single(GetOverview().RejectedCertificates).Thumbprint);

            Assert.True(_diagnostics.TrustRejectedCertificate(certificate.Thumbprint, _store.Name).Success);
            Assert.Empty(GetOverview().RejectedCertificates);
            using (ClientWebSocket socket = await TryConnectAsync(server, certificate, "CP-TRUST"))
            {
                Assert.Equal(WebSocketState.Open, socket?.State);
                Assert.Equal("ocpp1.6", socket.SubProtocol);
            }

            // It is not trusted as an OPC UA client.
            Assert.False(Directory.Exists(Path.Combine("pki", "trusted", "certs")));

            Assert.True(_diagnostics.UntrustCertificate(certificate.Thumbprint, _store.Name).Success);
            Assert.Null(await TryConnectAsync(server, certificate, "CP-TRUST"));
        }

        [Fact]
        public async Task A_charge_point_of_a_trusted_ca_can_connect()
        {
            using X509Certificate2 ca = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 certificate = TestCertificates.Create("CN=CP-CA", ca);
            Directory.CreateDirectory(_store.IssuerDirectory);
            File.WriteAllText(Path.Combine(_store.IssuerDirectory, "ca.pem"), ca.ExportCertificatePem());
            await using WebApplication server = await StartServerAsync();

            using ClientWebSocket socket = await TryConnectAsync(server, certificate, "CP-CA");

            Assert.Equal(WebSocketState.Open, socket?.State);
            Assert.Equal("CN=CA", Assert.Single(GetOverview().IssuerCertificates).Subject);
        }

        [Fact]
        public async Task A_charge_point_cannot_take_over_the_connection_of_another_one()
        {
            using X509Certificate2 victim = TestCertificates.Create("CN=CP-VICTIM");
            using X509Certificate2 attacker = TestCertificates.Create("CN=CP-ATTACKER");
            Trust(victim);
            Trust(attacker);
            await using WebApplication server = await StartServerAsync();
            using ClientWebSocket socket = await TryConnectAsync(server, victim, "CP-VICTIM");
            Assert.NotNull(socket);
            await WaitForConnectionAsync("CP-VICTIM");

            HttpStatusCode status = 0;
            Assert.Null(await TryConnectAsync(server, attacker, "CP-VICTIM", s => status = s));

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal("ocpp1.6", WebsocketJsonMiddlewareOCPP.GetConnectedSubProtocol("CP-VICTIM"));

            // The answer shows that the first connection still works.
            await socket.SendAsync("[2,\"1\",\"Heartbeat\",{}]"u8.ToArray(), WebSocketMessageType.Text, true, _timeout.Token);
            WebSocketReceiveResult received = await socket.ReceiveAsync(new byte[4096], _timeout.Token);
            Assert.Equal(WebSocketMessageType.Text, received.MessageType);
        }

        [Fact]
        public async Task Without_the_check_any_charge_point_can_connect_but_is_listed()
        {
            Environment.SetEnvironmentVariable(ChargePointCertificates.AllowUntrustedVariable, "1");
            using X509Certificate2 certificate = TestCertificates.Create("CN=Something else");
            await using WebApplication server = await StartServerAsync();

            using ClientWebSocket socket = await TryConnectAsync(server, certificate, "CP-ANY");

            Assert.Equal(WebSocketState.Open, socket?.State);
            Assert.True(GetOverview().AllowsUntrusted);
            Assert.Equal(certificate.Thumbprint, Assert.Single(GetOverview().RejectedCertificates).Thumbprint);
        }

        [Fact]
        public void Trust_operations_on_an_unknown_store_fail_gracefully()
        {
            Assert.False(_diagnostics.TrustRejectedCertificate("00", "unknown").Success);
            Assert.False(_diagnostics.UntrustCertificate("00", "unknown").Success);
        }

        private DeviceStoreOverview GetOverview() =>
            _diagnostics.GetCertificateOverview().DeviceStores.Single(s => s.Name == _store.Name);

        private void Trust(X509Certificate2 certificate)
        {
            Directory.CreateDirectory(_store.TrustedDirectory);
            File.WriteAllBytes(Path.Combine(_store.TrustedDirectory, certificate.Thumbprint + ".der"), certificate.RawData);
        }

        private static void WriteNames(string json) =>
            File.WriteAllText(Path.Combine("settings", ChargePointCertificates.NamesFile), json);

        /// <summary>Starts the central system with its own TLS settings, but on a free local port.</summary>
        private async Task<WebApplication> StartServerAsync()
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost
                .UseUrls("https://127.0.0.1:0")
                .UseKestrel(o => o.ConfigureHttpsDefaults(https => CentralSystemServer.ConfigureHttpsSettings(_store, _serverCertificate, https)));

            OCPPStartup startup = new(builder.Configuration);
            startup.ConfigureServices(builder.Services);
            WebApplication server = builder.Build();
            startup.Configure(server, server.Environment);
            await server.StartAsync(_timeout.Token);
            return server;
        }

        /// <summary>Connects as a charge point; returns null if the server refuses.</summary>
        private async Task<ClientWebSocket> TryConnectAsync(WebApplication server, X509Certificate2 certificate, string id, Action<HttpStatusCode> status = null)
        {
            ClientWebSocket socket = new();
            socket.Options.AddSubProtocol("ocpp1.6");
            socket.Options.ClientCertificates.Add(certificate);
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.RemoteCertificateValidationCallback = (_, received, _, _) => received?.GetCertHashString() == _serverCertificate.Thumbprint;

            try
            {
                await socket.ConnectAsync(new Uri(server.Urls.Single().Replace("https://", "wss://", StringComparison.Ordinal) + "/ocpp/" + id), _timeout.Token);
                return socket;
            }
            catch (WebSocketException)
            {
                status?.Invoke(socket.HttpStatusCode);
                socket.Dispose();
                return null;
            }
        }

        private async Task WaitForConnectionAsync(string id)
        {
            while (WebsocketJsonMiddlewareOCPP.GetConnectedSubProtocol(id) == null)
            {
                await Task.Delay(10, _timeout.Token);
            }
        }
    }
}
