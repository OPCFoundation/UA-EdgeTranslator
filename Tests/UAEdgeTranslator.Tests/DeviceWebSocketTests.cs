namespace Opc.Ua.Edge.Translator.Tests
{
    using LoRaWan;
    using LoRaWan.NetworkServer;
    using LoRaWan.NetworkServer.BasicsStation;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.Extensions.Logging;
    using Newtonsoft.Json.Linq;
    using OCPPCentralSystem;
    using OCPPCentralSystem.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Net.WebSockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// A message from a charge point or gateway is limited while it is received, so that a device
    /// cannot use up the memory of the translator with a message that never ends.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class DeviceWebSocketTests : IDisposable
    {
        private const string Gateway = "E45F01FFFE61F8AA";
        private const string TimeSync = "{\"msgtype\":\"timesync\",\"txtime\":1}";
        private const string Heartbeat = "[2,\"1\",\"Heartbeat\",{}]";

        private readonly TimeSpan _sendTimeout = DeviceWebSocket.SendTimeout;
        private readonly TimeSpan _discoveryTimeout = WebsocketJsonMiddlewareLoRaWAN.DiscoveryTimeout;
        private readonly TestWorkingDirectory _directory = new();
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

        public DeviceWebSocketTests()
        {
            WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.Clear();
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxMessageBytesVariable, null);
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareLoRaWAN.MaxMessageBytesVariable, null);
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable, null);
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareLoRaWAN.MaxConnectionsVariable, null);
            DeviceWebSocket.SendTimeout = _sendTimeout;
            WebsocketJsonMiddlewareLoRaWAN.DiscoveryTimeout = _discoveryTimeout;
            WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.Clear();
            _timeout.Dispose();
            _directory.Dispose();
        }

        [Theory]
        [InlineData(null, 500)]
        [InlineData(" ", 500)]
        [InlineData("2000", 2000)]
        [InlineData("0", 500)]
        [InlineData("-1", 500)]
        [InlineData("1 MB", 500)]
        [InlineData("99999999999", 500)]
        public void The_limit_is_the_default_unless_a_positive_number_is_set(string value, int expected)
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxMessageBytesVariable, value);

            Assert.Equal(expected, DeviceWebSocket.GetLimit(WebsocketJsonMiddlewareOCPP.MaxMessageBytesVariable, 500));
        }

        [Theory]
        [InlineData(10)]
        [InlineData(1023)]
        [InlineData(1024)]
        [InlineData(5000)]
        public async Task A_message_may_be_as_large_as_the_limit(int limit)
        {
            FragmentSocket exact = new(new byte[limit], fragmentSize: 7);
            FragmentSocket larger = new(new byte[limit + 1], fragmentSize: 7);

            DeviceMessage received = await DeviceWebSocket.ReceiveAsync(exact, limit, _timeout.Token);

            Assert.Equal(DeviceMessageStatus.Received, received.Status);
            Assert.Equal(limit, received.Text.Length);
            Assert.Equal(new DeviceMessage(DeviceMessageStatus.TooLarge), await DeviceWebSocket.ReceiveAsync(larger, limit, _timeout.Token));
        }

        [Fact]
        public async Task A_message_that_never_ends_is_not_read_beyond_the_limit()
        {
            FragmentSocket endless = new(null, fragmentSize: int.MaxValue);

            DeviceMessage received = await DeviceWebSocket.ReceiveAsync(endless, 100_000, _timeout.Token);

            Assert.Equal(DeviceMessageStatus.TooLarge, received.Status);
            Assert.Equal(100_001, endless.BytesRead);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(1000)]
        public async Task Characters_split_between_fragments_stay_intact(int fragmentSize)
        {
            string text = string.Concat(Enumerable.Repeat("Ladesäule €5 🔌", 200));
            FragmentSocket socket = new(Encoding.UTF8.GetBytes(text), fragmentSize);

            Assert.Equal(text, (await DeviceWebSocket.ReceiveAsync(socket, 10_000, _timeout.Token)).Text);
        }

        [Fact]
        public async Task A_charge_point_with_an_endless_message_is_disconnected_and_others_are_not()
        {
            await using WebApplication server = await StartOcppAsync();
            using ClientWebSocket other = await ConnectAsync(server, "ocpp/CP-OTHER", "ocpp1.6");
            using ClientWebSocket attacker = await ConnectAsync(server, "ocpp/CP-ENDLESS", "ocpp1.6");
            await AssertAnswersAsync(attacker);

            Assert.Equal(WebSocketCloseStatus.MessageTooBig, await SendEndlessAsync(attacker));

            Assert.Null(WebsocketJsonMiddlewareOCPP.GetConnectedSubProtocol("CP-ENDLESS"));
            Assert.DoesNotContain("CP-ENDLESS", OCPPCentralSystemAsset.ChargePoints.Keys);
            await AssertAnswersAsync(other);

            using ClientWebSocket again = await ConnectAsync(server, "ocpp/CP-ENDLESS", "ocpp1.6");
            await AssertAnswersAsync(again);
        }

        [Fact]
        public async Task The_limit_for_charge_points_can_be_changed()
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxMessageBytesVariable, "100");
            await using WebApplication server = await StartOcppAsync();
            using ClientWebSocket socket = await ConnectAsync(server, "ocpp/CP-LIMIT", "ocpp1.6");

            await SendAsync(socket, Heartbeat.PadRight(100));
            Assert.Equal(WebSocketMessageType.Text, (await ReceiveAsync(socket)).MessageType);
            await SendAsync(socket, Heartbeat.PadRight(101));

            Assert.Equal(WebSocketCloseStatus.MessageTooBig, (await ReceiveAsync(socket)).CloseStatus);
        }

        [Fact]
        public async Task A_replaced_connection_of_a_charge_point_is_closed_even_within_a_message()
        {
            await using WebApplication server = await StartOcppAsync();
            using ClientWebSocket first = await ConnectAsync(server, "ocpp/CP-REPLACED", "ocpp1.6");
            await AssertAnswersAsync(first);
            await first.SendAsync(new byte[1000], WebSocketMessageType.Text, false, _timeout.Token);

            using ClientWebSocket second = await ConnectAsync(server, "ocpp/CP-REPLACED", "ocpp1.6");

            // The server ends the connection although the message and the close handshake are unfinished.
            // The close frame it sends before may get lost.
            await Assert.ThrowsAnyAsync<WebSocketException>(async () =>
            {
                while (true)
                {
                    await first.SendAsync(new byte[1000], WebSocketMessageType.Text, false, _timeout.Token);
                    await Task.Delay(10, _timeout.Token);
                }
            });
            await AssertAnswersAsync(second);
        }

        [Fact]
        public async Task Stopping_the_server_does_not_wait_for_an_unfinished_message()
        {
            await using WebApplication server = await StartOcppAsync();
            using ClientWebSocket socket = await ConnectAsync(server, "ocpp/CP-STOP", "ocpp1.6");
            await AssertAnswersAsync(socket);
            await socket.SendAsync(new byte[1000], WebSocketMessageType.Text, false, _timeout.Token);

            await server.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), _timeout.Token);
        }

        [Theory]
        [InlineData("router-data/" + Gateway)]
        [InlineData("router-info")]
        public async Task A_gateway_with_an_endless_message_is_disconnected(string path)
        {
            await using WebApplication server = await StartLoRaWanAsync();
            using ClientWebSocket socket = await ConnectAsync(server, path);

            Assert.Equal(WebSocketCloseStatus.MessageTooBig, await SendEndlessAsync(socket));

            Assert.DoesNotContain(StationEui.Parse(Gateway), WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.Keys);
            using ClientWebSocket again = await ConnectAsync(server, path);
            Assert.Equal(WebSocketState.Open, again.State);
        }

        [Fact]
        public async Task The_limit_for_gateways_can_be_changed()
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareLoRaWAN.MaxMessageBytesVariable, "100");
            await using WebApplication server = await StartLoRaWanAsync();
            using ClientWebSocket socket = await ConnectAsync(server, "router-data/" + Gateway);

            await SendAsync(socket, TimeSync.PadRight(100));
            Assert.Equal(WebSocketMessageType.Text, (await ReceiveAsync(socket)).MessageType);
            await SendAsync(socket, TimeSync.PadRight(101));

            Assert.Equal(WebSocketCloseStatus.MessageTooBig, (await ReceiveAsync(socket)).CloseStatus);
        }

        [Fact]
        public async Task A_charge_point_that_does_not_read_its_answers_is_disconnected_and_others_are_not()
        {
            DeviceWebSocket.SendTimeout = TimeSpan.FromSeconds(2);
            await using WebApplication server = await StartOcppAsync();
            using ClientWebSocket other = await ConnectAsync(server, "ocpp/CP-OTHER", "ocpp1.6");
            using ClientWebSocket attacker = await ConnectAsync(server, "ocpp/CP-DEAF", "ocpp1.6");
            string request = "[2,\"" + new string('x', 20_000) + "\",\"Heartbeat\",{}]";
            int sent = 0;

            // The server stops to read once it cannot send the answers, and then closes the connection.
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                while (true)
                {
                    await SendAsync(attacker, request);
                    if (++sent == 100)
                    {
                        await AssertAnswersAsync(other);
                    }
                }
            });

            Assert.False(_timeout.IsCancellationRequested);
            Assert.Null(WebsocketJsonMiddlewareOCPP.GetConnectedSubProtocol("CP-DEAF"));
            await AssertAnswersAsync(other);
        }

        [Fact]
        public async Task A_call_to_a_charge_point_that_does_not_read_fails()
        {
            DeviceWebSocket.SendTimeout = TimeSpan.FromMilliseconds(500);
            await using WebApplication server = await StartOcppAsync();
            using ClientWebSocket socket = await ConnectAsync(server, "ocpp/CP-DEAF-CALL", "ocpp1.6");
            await AssertAnswersAsync(socket);
            JObject large = new() { ["data"] = new string('x', 50_000_000) };

            // The operating system may take the first calls completely, although nobody reads them.
            OCPPCallResult result;
            int calls = 0;
            do
            {
                result = await WebsocketJsonMiddlewareOCPP.SendCallAsync("CP-DEAF-CALL", "DataTransfer", large, TimeSpan.FromSeconds(2), _timeout.Token);
                Assert.False(result.IsSuccess);
            }
            while ((++calls < 8) && result.ErrorDescription.StartsWith("No response", StringComparison.Ordinal));

            Assert.Contains("does not read", result.ErrorDescription, StringComparison.Ordinal);
            Assert.Null(WebsocketJsonMiddlewareOCPP.GetConnectedSubProtocol("CP-DEAF-CALL"));
        }

        [Fact]
        public async Task A_hundred_charge_points_can_connect_by_default()
        {
            await using WebApplication server = await StartOcppAsync();
            List<ClientWebSocket> sockets = [];
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    sockets.Add(await ConnectAsync(server, "ocpp/CP-MANY-" + i, "ocpp1.6"));
                }

                await AssertRefusedAsync(server, "ocpp/CP-MANY-100", "ocpp1.6");
                await AssertAnswersAsync(sockets[0]);
                await AssertAnswersAsync(sockets[99]);
            }
            finally
            {
                sockets.ForEach(s => s.Dispose());
            }
        }

        [Theory]
        [InlineData("ocpp/CP-LIMIT-", "ocpp1.6")]
        [InlineData("router-data/E45F01FFFE61F8A", null)]
        public async Task Beyond_the_limit_only_a_connected_device_can_connect_again(string path, string subProtocol)
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable, "2");
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareLoRaWAN.MaxConnectionsVariable, "2");
            await using WebApplication server = await ((subProtocol == null) ? StartLoRaWanAsync() : StartOcppAsync());
            string message = (subProtocol == null) ? TimeSync : Heartbeat;
            using ClientWebSocket first = await ConnectAsync(server, path + "1", subProtocol);
            using ClientWebSocket second = await ConnectAsync(server, path + "2", subProtocol);
            await AssertRefusedAsync(server, path + "3", subProtocol);

            // Often enough to also connect while the server is still ending the previous connection.
            for (int i = 0; i < 100; i++)
            {
                using ClientWebSocket again = await ConnectAsync(server, path + "1", subProtocol);
                await AssertAnswersAsync(again, message);
                await AssertRefusedAsync(server, path + "3", subProtocol);
            }

            await Assert.ThrowsAnyAsync<WebSocketException>(() => ReceiveAsync(first));
            await AssertAnswersAsync(second, message);

            // A place is free again once a device disconnects.
            await second.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);
            using ClientWebSocket third = await ConnectWhenFreeAsync(server, path + "3", subProtocol);
            await AssertAnswersAsync(third, message);
        }

        [Fact]
        public async Task A_device_gets_its_place_while_its_previous_connection_is_still_being_ended()
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable, "1");
            DeviceConnectionLimit limit = new(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable);
            Assert.True(await limit.TryEnterAsync("A", () => null));

            // The connection is lost and no longer registered, but its place is not free yet.
            Task<bool> again = limit.TryEnterAsync("A", () => null);
            Assert.False(again.IsCompleted);
            Assert.False(await limit.TryEnterAsync("B", () => null));

            limit.Leave("A");
            Assert.True(await again);
            Assert.False(await limit.TryEnterAsync("B", () => null));

            limit.Leave("A");
            Assert.True(await limit.TryEnterAsync("B", () => null));
            Assert.False(await limit.TryEnterAsync("A", () => null));
        }

        [Fact]
        public async Task A_connection_that_is_just_starting_is_replaced_once_it_is_known()
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable, "1");
            DeviceConnectionLimit limit = new(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable);
            Assert.True(await limit.TryEnterAsync("A", () => null));
            using WebSocket starting = WebSocket.CreateFromStream(new MemoryStream(), new WebSocketCreationOptions { IsServer = true });
            WebSocket known = null;

            Task<bool> again = limit.TryEnterAsync("A", () => known);
            known = starting;
            while (starting.State == WebSocketState.Open)
            {
                await Task.Delay(20, _timeout.Token);
            }

            limit.Leave("A");
            Assert.True(await again);
        }

        [Fact]
        public async Task A_connection_that_does_not_end_keeps_its_place()
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable, "1");
            DeviceConnectionLimit limit = new(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable);
            Assert.True(await limit.TryEnterAsync("A", () => null));

            Assert.False(await limit.TryEnterAsync("A", () => null));

            limit.Leave("A");
            Assert.True(await limit.TryEnterAsync("B", () => null));
            Assert.False(await limit.TryEnterAsync("A", () => null));
        }

        [Fact]
        public async Task A_gateway_can_ask_for_the_address_although_all_places_are_taken()
        {
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareLoRaWAN.MaxConnectionsVariable, "1");
            await using WebApplication server = await StartLoRaWanAsync();
            using ClientWebSocket lost = await ConnectAsync(server, "router-data/" + Gateway);

            using ClientWebSocket discovery = await ConnectAsync(server, "router-info");
            await AssertRefusedAsync(server, "router-info", null);
            await AssertAnswersAsync(discovery, "{\"router\":\"e45f:1ff:fe61:f8aa\"}");

            using ClientWebSocket again = await ConnectWhenFreeAsync(server, "router-data/" + Gateway, null);
            await AssertAnswersAsync(again, TimeSync);
        }

        [Fact]
        public async Task A_discovery_connection_does_not_stay_open()
        {
            WebsocketJsonMiddlewareLoRaWAN.DiscoveryTimeout = TimeSpan.FromMilliseconds(300);
            Environment.SetEnvironmentVariable(WebsocketJsonMiddlewareLoRaWAN.MaxConnectionsVariable, "1");
            await using WebApplication server = await StartLoRaWanAsync();
            using ClientWebSocket idle = await ConnectAsync(server, "router-info");

            await Assert.ThrowsAnyAsync<WebSocketException>(() => ReceiveAsync(idle));

            using ClientWebSocket next = await ConnectWhenFreeAsync(server, "router-info", null);
            Assert.Equal(WebSocketState.Open, next.State);
        }

        [Fact]
        public async Task Connections_that_are_not_a_websocket_yet_have_their_own_limit()
        {
            await using WebApplication server = await StartAsync(builder =>
            {
                builder.WebHost.ConfigureKestrel(config => config.Limits.MaxConcurrentConnections = 1);
                OCPPStartup startup = new(builder.Configuration);
                startup.ConfigureServices(builder.Services);
                return app => startup.Configure(app, app.Environment);
            });
            int port = new Uri(server.Urls.Single()).Port;
            using ClientWebSocket first = await ConnectAsync(server, "ocpp/CP-KESTREL-1", "ocpp1.6");
            using ClientWebSocket second = await ConnectAsync(server, "ocpp/CP-KESTREL-2", "ocpp1.6");
            using TcpClient idle = new();
            await idle.ConnectAsync("127.0.0.1", port, _timeout.Token);
            await Task.Delay(200, _timeout.Token);

            await Assert.ThrowsAnyAsync<WebSocketException>(() => ConnectAsync(server, "ocpp/CP-KESTREL-3", "ocpp1.6"));

            await AssertAnswersAsync(first);
            await AssertAnswersAsync(second);
        }

        [Theory]
        [InlineData("ocpp1.6")]
        [InlineData("ocpp2.0.1")]
        public async Task The_state_kept_for_a_charge_point_is_limited(string subProtocol)
        {
            string id = "CP-STATE-" + subProtocol;
            string longText = new('x', 10_000);
            string transactionAction = (subProtocol == "ocpp1.6") ? "StartTransaction" : "TransactionEvent";

            string error = null;
            for (int i = 1; i <= ChargePoint.MaxConnectors + 1; i++)
            {
                error = await ProcessAsync("StatusNotification", new JObject { ["connectorId"] = i, ["evseId"] = i });
            }

            for (int i = 0; i < Connector.MaxTransactions + 5; i++)
            {
                await ProcessAsync(transactionAction, new JObject
                {
                    ["connectorId"] = 1,
                    ["evse"] = new JObject { ["id"] = 1, ["connectorId"] = 1 },
                    ["idTag"] = longText,
                    ["idToken"] = new JObject { ["idToken"] = "badge", ["type"] = "Central" },
                    ["transactionInfo"] = new JObject { ["transactionId"] = i + longText },
                    ["timestamp"] = DateTime.UnixEpoch.AddMinutes(i)
                });
            }

            Assert.StartsWith("[4,", error, StringComparison.Ordinal);
            Assert.True(OCPPCentralSystemAsset.ChargePoints.TryRemove(id, out ChargePoint chargePoint));
            Assert.Equal(ChargePoint.MaxConnectors, chargePoint.Connectors.Count);
            ICollection<ChargePointTransaction> transactions = chargePoint.Connectors[1].CurrentTransactions.Values;
            Assert.Equal(Connector.MaxTransactions, transactions.Count);
            Assert.Equal(DateTime.UnixEpoch.AddMinutes(5), transactions.Min(t => t.StartTime));
            Assert.All(transactions, t => Assert.Equal(255, t.BadgeID.Length));

            Task<string> ProcessAsync(string action, JObject payload) =>
                WebsocketJsonMiddlewareOCPP.ProcessMessageAsync(id, subProtocol, new JArray { 2, "1", action, payload });
        }

        [Fact]
        public void Only_recent_meter_readings_and_transactions_are_kept()
        {
            Connector connector = new(1);
            connector.AddTransaction(1, new ChargePointTransaction { StopTime = DateTime.UtcNow.AddDays(-2) });
            connector.AddTransaction(2, new ChargePointTransaction { StopTime = DateTime.UtcNow, BadgeID = null });
            for (int i = 0; i < 12; i++)
            {
                connector.AddMeterReading(new MeterReading { MeterValue = i, MeterValueUnit = new string('W', 1000) });
            }

            Assert.Equal(2, Assert.Single(connector.CurrentTransactions).Key);
            Assert.Equal(Enumerable.Range(2, 10), connector.MeterReadings.Select(r => r.MeterValue));
            Assert.All(connector.MeterReadings, r => Assert.Equal(255, r.MeterValueUnit.Length));
        }

        private Task<WebApplication> StartOcppAsync() => StartAsync(builder =>
        {
            OCPPStartup startup = new(builder.Configuration);
            startup.ConfigureServices(builder.Services);
            return app => startup.Configure(app, app.Environment);
        });

        private Task<WebApplication> StartLoRaWanAsync() => StartAsync(builder =>
        {
            BasicsStationNetworkServerStartup startup = new();
            startup.ConfigureServices(builder.Services);
            return startup.Configure;
        });

        private async Task<WebApplication> StartAsync(Func<WebApplicationBuilder, Action<WebApplication>> configure)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            Action<WebApplication> configureApp = configure(builder);
            WebApplication server = builder.Build();
            configureApp(server);
            await server.StartAsync(_timeout.Token);
            return server;
        }

        private async Task<ClientWebSocket> ConnectAsync(WebApplication server, string path, string subProtocol = null)
        {
            ClientWebSocket socket = new();
            if (subProtocol != null)
            {
                socket.Options.AddSubProtocol(subProtocol);
            }

            await socket.ConnectAsync(new Uri(server.Urls.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/" + path), _timeout.Token);
            return socket;
        }

        private Task SendAsync(ClientWebSocket socket, string text) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, _timeout.Token);

        private Task<WebSocketReceiveResult> ReceiveAsync(ClientWebSocket socket) =>
            socket.ReceiveAsync(new byte[4096], _timeout.Token);

        private async Task AssertRefusedAsync(WebApplication server, string path, string subProtocol) =>
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await TryConnectAsync(server, path, subProtocol, _ => { }));

        /// <summary>The server notices only after a moment that a device has disconnected.</summary>
        private async Task<ClientWebSocket> ConnectWhenFreeAsync(WebApplication server, string path, string subProtocol)
        {
            ClientWebSocket connected = null;
            while (await TryConnectAsync(server, path, subProtocol, socket => connected = socket) == HttpStatusCode.ServiceUnavailable)
            {
                await Task.Delay(20, _timeout.Token);
            }

            return connected;
        }

        private async Task<HttpStatusCode> TryConnectAsync(WebApplication server, string path, string subProtocol, Action<ClientWebSocket> connected)
        {
            ClientWebSocket socket = new();
            socket.Options.CollectHttpResponseDetails = true;
            if (subProtocol != null)
            {
                socket.Options.AddSubProtocol(subProtocol);
            }

            try
            {
                await socket.ConnectAsync(new Uri(server.Urls.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/" + path), _timeout.Token);
                connected(socket);
            }
            catch (WebSocketException)
            {
                socket.Dispose();
            }

            return socket.HttpStatusCode;
        }

        private async Task AssertAnswersAsync(ClientWebSocket socket, string message = Heartbeat)
        {
            await SendAsync(socket, message);
            Assert.Equal(WebSocketMessageType.Text, (await ReceiveAsync(socket)).MessageType);
        }

        /// <summary>Sends fragments of one message until the server closes the connection.</summary>
        private async Task<WebSocketCloseStatus?> SendEndlessAsync(ClientWebSocket socket)
        {
            Task<WebSocketReceiveResult> closed = ReceiveAsync(socket);
            byte[] fragment = Enumerable.Repeat((byte)'a', 4096).ToArray();
            while (!closed.IsCompleted)
            {
                await socket.SendAsync(fragment, WebSocketMessageType.Text, false, _timeout.Token);
            }

            WebSocketCloseStatus? status = (await closed).CloseStatus;
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);
            return status;
        }

        /// <summary>Delivers one message in fragments; without a message, the fragments never end.</summary>
        private sealed class FragmentSocket(byte[] message, int fragmentSize) : WebSocket
        {
            public int BytesRead { get; private set; }

            public override WebSocketCloseStatus? CloseStatus => null;
            public override string CloseStatusDescription => null;
            public override WebSocketState State => WebSocketState.Open;
            public override string SubProtocol => null;
            public override void Abort() { }
            public override Task CloseAsync(WebSocketCloseStatus s, string d, CancellationToken t) => Task.CompletedTask;
            public override Task CloseOutputAsync(WebSocketCloseStatus s, string d, CancellationToken t) => Task.CompletedTask;
            public override void Dispose() { }
            public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType m, bool e, CancellationToken t) => Task.CompletedTask;

            public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            {
                int count = Math.Min(buffer.Count, fragmentSize);
                if (message != null)
                {
                    count = Math.Min(count, message.Length - BytesRead);
                    message.AsSpan(BytesRead, count).CopyTo(buffer);
                }

                BytesRead += count;
                return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Text, BytesRead == message?.Length));
            }
        }
    }
}
