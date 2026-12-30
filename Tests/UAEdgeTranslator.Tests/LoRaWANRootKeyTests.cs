namespace Opc.Ua.Edge.Translator.Tests
{
    using LoRaWan;
    using LoRaWan.NetworkServer;
    using LoRaWan.NetworkServer.BasicsStation;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Logging.Abstractions;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.IO;
    using System.Linq;
    using System.Net.WebSockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The root key of a device must never leave the network server. A station names itself, so
    /// one that uses the DevEUI of an onboarded device must not be answered with that device's key.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class LoRaWANRootKeyTests : IDisposable
    {
        private const string Device = "70B3D57ED0001234";
        private const string Gateway = "2CCF67FFFE005678";
        private const string RootKey = "00112233445566778899AABBCCDDEEFF";
        private const string KeyVariable = "LORAWAN_APPKEY_" + Device;
        private const string RouterConfig = /*lang=json,strict*/ """{"msgtype":"router_config","region":"EU863","hwspec":"sx1301/1"}""";
        private const string Version = /*lang=json,strict*/ """{"msgtype":"version","station":"2.0.6","firmware":"1","package":"1","model":"linux","protocol":2,"features":""}""";

        private readonly string _settings = Directory.CreateTempSubdirectory("lorawan-key-").FullName;
        private readonly LoRaWANNetworkServerAsset _asset = new();

        public LoRaWANRootKeyTests()
        {
            Environment.SetEnvironmentVariable(KeyVariable, RootKey);
            RouterConfigStore.LoadAll(_settings);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(KeyVariable, null);
            File.Delete(Path.Combine(_settings, "SX1301EU.json"));
            RouterConfigStore.LoadAll(_settings);
            Directory.Delete(_settings, recursive: true);
            SearchDevicesResult.DeviceList.Remove(Device);
            SearchDevicesResult.DeviceList.Remove(Gateway);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_station_named_like_a_device_is_not_sent_its_root_key(bool hasRouterConfig)
        {
            if (hasRouterConfig)
            {
                AddRouterConfig();
            }

            await _asset.ConnectAsync($"lorawan://localhost/{Device}/uplink", 0);

            Assert.Equal(hasRouterConfig ? RouterConfig : null, await AskForRouterConfigAsync(Device));
        }

        [Fact]
        public async Task An_onboarded_gateway_is_sent_its_router_configuration()
        {
            AddRouterConfig();
            await _asset.ConnectAsync($"lorawan://{Gateway}/sx1301/routerconfig", 0);

            Assert.Equal(RouterConfig, await AskForRouterConfigAsync(Gateway));
            Assert.Equal(RouterConfig, await ReadRouterConfigTagAsync(Gateway));
        }

        [Fact]
        public async Task A_router_configuration_tag_does_not_read_a_root_key()
        {
            await _asset.ConnectAsync($"lorawan://localhost/{Device}/uplink", 0);
            await _asset.ConnectAsync($"lorawan://{Device}/sx1301/routerconfig", 0);

            Assert.Null(await ReadRouterConfigTagAsync(Device));
        }

        [Fact]
        public async Task A_device_can_still_join_when_a_gateway_uses_its_number()
        {
            AddRouterConfig();
            await _asset.ConnectAsync($"lorawan://localhost/{Device}/uplink", 0);
            await _asset.ConnectAsync($"lorawan://{Device}/sx1301/routerconfig", 0);
            await _asset.ConnectAsync($"lorawan://{Gateway}/sx1301/routerconfig", 0);

            var handler = new JoinRequestMessageHandler(null, NullLogger<JoinRequestMessageHandler>.Instance);

            Assert.Equal(AppKey.Parse(RootKey), handler.GetDeviceForJoinRequestAsync(DevEui.Parse(Device)).AppKey);
            Assert.Null(handler.GetDeviceForJoinRequestAsync(DevEui.Parse(Gateway)));
        }

        private void AddRouterConfig()
        {
            File.WriteAllText(Path.Combine(_settings, "SX1301EU.json"), RouterConfig);
            RouterConfigStore.LoadAll(_settings);
        }

        private Task<object> ReadRouterConfigTagAsync(string devEui) =>
            _asset.ReadAsync(new AssetTag { Name = "config", Address = $"lorawan://{devEui}/sx1301/routerconfig".ToLowerInvariant(), Type = "String" });

        /// <summary>Connects as a station and returns the answer to its version message, or null if there is none.</summary>
        private static async Task<string> AskForRouterConfigAsync(string station)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var startup = new BasicsStationNetworkServerStartup();
            startup.ConfigureServices(builder.Services);
            await using WebApplication server = builder.Build();
            startup.Configure(server);
            await server.StartAsync(timeout.Token);

            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri(server.Urls.Single().Replace("http://", "ws://", StringComparison.Ordinal) + "/router-data/" + station), timeout.Token);
            await socket.SendAsync(Encoding.UTF8.GetBytes(Version), WebSocketMessageType.Text, true, timeout.Token);

            // The server handles messages in order, so it closes the socket only after its answer.
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            byte[] buffer = new byte[4096];
            WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, timeout.Token);
            return received.MessageType == WebSocketMessageType.Close ? null : Encoding.UTF8.GetString(buffer, 0, received.Count);
        }
    }
}
