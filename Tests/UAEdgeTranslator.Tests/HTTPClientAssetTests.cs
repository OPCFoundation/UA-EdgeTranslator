namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Globalization;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The HTTP driver maps WoT property reads to GET, writes to PUT and actions to POST
    /// against the endpoint in the Thing Description's base.
    /// </summary>
    public class HTTPClientAssetTests
    {
        [Fact]
        public async Task Connecting_with_a_port_targets_http_on_that_port_and_probes_it_with_HEAD()
        {
            using RecordingHttpServer server = new();
            await using HTTPClientAsset asset = new();

            await asset.ConnectAsync("127.0.0.1", server.Port);

            Assert.True(asset.IsConnected);
            Assert.Equal(server.BaseUrl, asset.GetRemoteEndpoint());
            RecordingHttpServer.Request probe = Assert.Single(server.Requests);
            Assert.Equal("HEAD", probe.Method);
        }

        [Fact]
        public async Task Connecting_without_a_port_uses_the_address_as_the_base_url()
        {
            using RecordingHttpServer server = new();
            await using HTTPClientAsset asset = new();

            await asset.ConnectAsync(server.BaseUrl + "/api", 0);

            Assert.True(asset.IsConnected);
            Assert.Equal(server.BaseUrl + "/api", asset.GetRemoteEndpoint());
            Assert.Equal("/api", Assert.Single(server.Requests).Path);
        }

        [Fact]
        public async Task An_unreachable_endpoint_leaves_the_asset_disconnected()
        {
            await using HTTPClientAsset asset = new();

            await asset.ConnectAsync("127.0.0.1", RecordingHttpServer.GetFreeTcpPort());

            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task Disconnecting_and_disposing_mark_the_asset_disconnected()
        {
            using RecordingHttpServer server = new();
            HTTPClientAsset asset = new();
            await asset.ConnectAsync(server.BaseUrl, 0);
            Assert.True(asset.IsConnected);

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);

            await asset.ConnectAsync(server.BaseUrl, 0);
            await asset.DisposeAsync();
            Assert.False(asset.IsConnected);
        }

        [Theory]
        [InlineData("Float", "1.5", 1.5f)]
        [InlineData("Boolean", "true", true)]
        [InlineData("Integer", "42", 42)]
        [InlineData("String", "hello", "hello")]
        public async Task Reads_GET_the_resource_and_convert_it_to_the_tag_type(string type, string body, object expected)
        {
            using RecordingHttpServer server = new();
            server.Respond("GET", "/sensors/value", body);
            await using HTTPClientAsset asset = await ConnectAsync(server);

            object value = await asset.ReadAsync(Tag("/sensors/value", type));

            Assert.Equal(expected, value);
            Assert.Equal("GET", Assert.Single(server.RequestsFor("GET")).Method);
        }

        [Fact]
        public async Task Numbers_are_read_with_the_invariant_culture()
        {
            using RecordingHttpServer server = new();
            server.Respond("GET", "/temperature", "21.25");
            await using HTTPClientAsset asset = await ConnectAsync(server);
            CultureInfo previous = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

                Assert.Equal(21.25f, await asset.ReadAsync(Tag("temperature", "Float")));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public async Task A_failed_or_unparsable_read_returns_null()
        {
            using RecordingHttpServer server = new();
            server.Respond("GET", "/broken", 500, "oops");
            server.Respond("GET", "/text", "not a number");
            await using HTTPClientAsset asset = await ConnectAsync(server);

            Assert.Null(await asset.ReadAsync(Tag("broken", "String")));
            Assert.Null(await asset.ReadAsync(Tag("text", "Integer")));
        }

        [Fact]
        public async Task Writes_PUT_the_value_as_json()
        {
            using RecordingHttpServer server = new();
            server.Respond("PUT", "/setpoint", string.Empty);
            await using HTTPClientAsset asset = await ConnectAsync(server);
            CultureInfo previous = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

                await asset.WriteAsync(Tag("/setpoint", "Float"), 1.5f);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }

            RecordingHttpServer.Request put = Assert.Single(server.RequestsFor("PUT"));
            Assert.Equal("/setpoint", put.Path);
            Assert.Equal("1.5", put.Body);
            Assert.StartsWith("application/json", put.ContentType);
        }

        [Theory]
        [InlineData(true, "true")]
        [InlineData(false, "false")]
        [InlineData(42L, "42")]
        public async Task Booleans_and_integers_are_written_as_json_literals(object value, string expected)
        {
            using RecordingHttpServer server = new();
            server.Respond("PUT", "/enabled", string.Empty);
            await using HTTPClientAsset asset = await ConnectAsync(server);

            await asset.WriteAsync(Tag("/enabled", "Boolean"), value);

            Assert.Equal(expected, Assert.Single(server.RequestsFor("PUT")).Body);
        }

        [Fact]
        public async Task A_rejected_write_is_logged_and_not_thrown()
        {
            using RecordingHttpServer server = new();
            server.Respond("PUT", "/readonly", 405, string.Empty);
            await using HTTPClientAsset asset = await ConnectAsync(server);

            await asset.WriteAsync(Tag("readonly", "Integer"), 1);

            Assert.Single(server.RequestsFor("PUT"));
        }

        [Fact]
        public async Task Actions_POST_the_first_argument_and_return_the_response_body_as_output()
        {
            using RecordingHttpServer server = new();
            server.Respond("POST", "/reboot", "{\"done\":true}");
            await using HTTPClientAsset asset = await ConnectAsync(server);

            AssetActionResult result = await asset.ExecuteActionAsync(Method("reboot"), ["{\"delay\":5}"]);

            Assert.True(result.IsSuccess);
            Assert.Equal("{\"done\":true}", result.Status);
            Assert.Equal("{\"done\":true}", Assert.Single(result.Outputs));
            RecordingHttpServer.Request post = Assert.Single(server.RequestsFor("POST"));
            Assert.Equal("{\"delay\":5}", post.Body);
        }

        [Fact]
        public async Task Actions_without_arguments_POST_an_empty_body()
        {
            using RecordingHttpServer server = new();
            server.Respond("POST", "/ping", "pong");
            await using HTTPClientAsset asset = await ConnectAsync(server);

            AssetActionResult result = await asset.ExecuteActionAsync(Method("/ping"), null);

            Assert.True(result.IsSuccess);
            Assert.Equal(string.Empty, Assert.Single(server.RequestsFor("POST")).Body);
        }

        [Fact]
        public async Task A_failed_action_reports_no_status()
        {
            using RecordingHttpServer server = new();
            await using HTTPClientAsset asset = await ConnectAsync(server);

            AssetActionResult result = await asset.ExecuteActionAsync(Method("missing"), [null]);

            Assert.False(result.IsSuccess);
            Assert.Null(result.Status);
        }

        [Fact]
        public async Task The_driver_advertises_the_http_binding_and_cannot_discover_or_browse()
        {
            HTTPClientProtocolDriver driver = new();

            Assert.Equal("http", driver.Scheme);
            Assert.Equal("https://www.w3.org/2011/http", driver.WoTBindingUri);
            Assert.Empty(await driver.DiscoverAsync());
            await Assert.ThrowsAsync<NotImplementedException>(() => driver.BrowseAndGenerateTDAsync("asset", "http://127.0.0.1"));
        }

        [Fact]
        public async Task The_driver_connects_to_the_authority_of_the_base_url()
        {
            using RecordingHttpServer server = new();
            HTTPClientProtocolDriver driver = new();

            AssetConnection connection = await driver.CreateAndConnectAssetAsync(new ThingDescription { Base = server.BaseUrl + "/devices/1" });

            await using IAsset asset = connection.Asset;
            Assert.IsType<HTTPClientAsset>(asset);
            Assert.Equal(1, connection.UnitId);
            Assert.True(asset.IsConnected);
            Assert.Equal(server.BaseUrl, asset.GetRemoteEndpoint());
        }

        [Theory]
        [InlineData("not a url")]
        [InlineData("ftp://127.0.0.1/file")]
        public async Task The_driver_rejects_a_base_that_is_not_an_http_url(string baseUrl)
        {
            HTTPClientProtocolDriver driver = new();

            await Assert.ThrowsAsync<Exception>(() => driver.CreateAndConnectAssetAsync(new ThingDescription { Base = baseUrl }));
        }

        [Fact]
        public void The_driver_creates_tags_from_generic_forms()
        {
            HTTPClientProtocolDriver driver = new();
            string form = "{\"href\":\"/sensors/temp\",\"type\":\"xsd:float\",\"pollingTime\":2500}";

            AssetTag tag = driver.CreateTag(new ThingDescription(), form, "asset", 3, "temp", "nsu=urn:x;i=1", "Value");

            Assert.Equal("temp", tag.Name);
            Assert.Equal("/sensors/temp", tag.Address);
            Assert.Equal(3, tag.UnitID);
            Assert.Equal("Float", tag.Type);
            Assert.Equal(2500, tag.PollingInterval);
            Assert.Equal("nsu=urn:x;i=1", tag.MappedUAExpandedNodeID);
            Assert.Equal("Value", tag.MappedUAFieldPath);
        }

        private static async Task<HTTPClientAsset> ConnectAsync(RecordingHttpServer server)
        {
            HTTPClientAsset asset = new();
            await asset.ConnectAsync(server.BaseUrl + "/", 0, CancellationToken.None);
            return asset;
        }

        private static AssetTag Tag(string address, string type) => new() { Name = "tag", Address = address, Type = type };

        private static MethodState Method(string name) => new(null) { BrowseName = new QualifiedName(name) };
    }
}
