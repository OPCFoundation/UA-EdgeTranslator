namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The Redfish driver reads properties with GET plus a JSON Pointer fragment, writes
    /// them with a minimal PATCH document and invokes Redfish Actions with POST. The tests
    /// run against an in-process HTTP stub of a Redfish service.
    /// </summary>
    public class RedfishAssetTests
    {
        private const string SystemJson = """
            {
              "@odata.id": "/redfish/v1/Systems/1",
              "PowerState": "On",
              "Status": { "Health": "OK" },
              "ProcessorSummary": { "Count": 2 },
              "MemoryGB": 15.5,
              "Enabled": true,
              "Big": 12345678901,
              "Empty": "",
              "a/b": "slash",
              "m~n": "tilde",
              "Links": [ { "@odata.id": "/redfish/v1/Chassis/1" } ]
            }
            """;

        [Fact]
        public async Task Connecting_reads_the_service_root_and_asks_for_json()
        {
            using EnvScope user = new("REDFISH_USERNAME", null);
            using RecordingHttpServer server = Service();
            await using RedfishAsset asset = new();

            await asset.ConnectAsync(server.BaseUrl + "/", 0);

            Assert.True(asset.IsConnected);
            Assert.Equal(server.BaseUrl, asset.GetRemoteEndpoint());
            RecordingHttpServer.Request request = Assert.Single(server.Requests);
            Assert.Equal("/redfish/v1/", request.Path);
            Assert.Equal("application/json", request.Accept);
            Assert.Null(request.Authorization);
        }

        [Fact]
        public async Task Credentials_from_the_environment_are_sent_with_basic_authentication()
        {
            using EnvScope user = new("REDFISH_USERNAME", "admin");
            using EnvScope password = new("REDFISH_PASSWORD", "s3cret");
            using RecordingHttpServer server = Service();
            await using RedfishAsset asset = new();

            await asset.ConnectAsync(server.BaseUrl, 0);

            string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:s3cret"));
            Assert.Equal(expected, Assert.Single(server.Requests).Authorization);
        }

        [Fact]
        public async Task A_user_name_without_a_password_sends_no_credentials()
        {
            using EnvScope user = new("REDFISH_USERNAME", "admin");
            using EnvScope password = new("REDFISH_PASSWORD", null);
            using RecordingHttpServer server = Service();
            await using RedfishAsset asset = new();

            await asset.ConnectAsync(server.BaseUrl, 0);

            Assert.Null(Assert.Single(server.Requests).Authorization);
        }

        [Fact]
        public async Task A_service_without_a_redfish_root_is_not_connected()
        {
            using RecordingHttpServer server = new();
            await using RedfishAsset asset = new();

            await asset.ConnectAsync(server.BaseUrl, 0);

            Assert.False(asset.IsConnected);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public async Task An_empty_host_is_not_connected(string host)
        {
            await using RedfishAsset asset = new();

            await asset.ConnectAsync(host, 443);

            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task A_bare_host_is_reached_over_https()
        {
            using RecordingHttpServer server = Service();
            await using RedfishAsset withPort = new();
            await using RedfishAsset withoutPort = new();

            // The stub only speaks plain HTTP, so the HTTPS handshake fails.
            await withPort.ConnectAsync("127.0.0.1", server.Port);
            await withoutPort.ConnectAsync("127.0.0.1", 0);

            Assert.Equal($"https://127.0.0.1:{server.Port}", withPort.GetRemoteEndpoint());
            Assert.False(withPort.IsConnected);
            Assert.Equal("https://127.0.0.1", withoutPort.GetRemoteEndpoint());
        }

        [Fact]
        public async Task Disconnecting_and_disposing_mark_the_asset_disconnected()
        {
            using RecordingHttpServer server = Service();
            RedfishAsset asset = new();
            await asset.ConnectAsync(server.BaseUrl, 0);
            Assert.True(asset.IsConnected);

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);

            await asset.ConnectAsync(server.BaseUrl, 0);
            await asset.DisposeAsync();
            Assert.False(asset.IsConnected);
        }

        [Theory]
        [InlineData("#/PowerState", "String", "On")]
        [InlineData("#/Status/Health", "String", "OK")]
        [InlineData("#/ProcessorSummary/Count", "Integer", 2)]
        [InlineData("#/MemoryGB", "Float", 15.5f)]
        [InlineData("#/MemoryGB", "Double", 15.5d)]
        [InlineData("#/Enabled", "Boolean", true)]
        [InlineData("#/Big", "Long", 12345678901L)]
        [InlineData("#/@odata.id", "String", "/redfish/v1/Systems/1")]
        [InlineData("#/a~1b", "String", "slash")]
        [InlineData("#/m~0n", "String", "tilde")]
        [InlineData("#/Links/0/@odata.id", "String", "/redfish/v1/Chassis/1")]
        [InlineData("#/Status", "String", "{\"Health\":\"OK\"}")]
        public async Task Reads_extract_the_json_pointer_and_convert_it_to_the_tag_type(string pointer, string type, object expected)
        {
            using RecordingHttpServer server = Service();
            await using RedfishAsset asset = await ConnectAsync(server);

            object value = await asset.ReadAsync(Tag("/redfish/v1/Systems/1" + pointer, type));

            Assert.Equal(expected, value);
        }

        [Theory]
        [InlineData("#/Missing")]
        [InlineData("#/Status/Missing/Deeper")]
        [InlineData("#/Links/5")]
        [InlineData("#/Links/first")]
        [InlineData("#/PowerState/Nested")]
        [InlineData("#/Empty")]
        public async Task Reads_of_missing_or_empty_values_return_null(string pointer)
        {
            using RecordingHttpServer server = Service();
            await using RedfishAsset asset = await ConnectAsync(server);

            Assert.Null(await asset.ReadAsync(Tag("/redfish/v1/Systems/1" + pointer, "String")));
        }

        [Fact]
        public async Task A_read_without_a_pointer_returns_the_whole_resource()
        {
            using RecordingHttpServer server = Service();
            await using RedfishAsset asset = await ConnectAsync(server);

            string value = (string)await asset.ReadAsync(Tag("redfish/v1/Systems/1", "String"));

            Assert.Equal("On", JObject.Parse(value)["PowerState"]!.ToString());
        }

        [Fact]
        public async Task Plain_text_resources_are_converted_directly()
        {
            using RecordingHttpServer server = Service();
            server.Respond("GET", "/redfish/v1/plain", "42");
            server.Respond("GET", "/redfish/v1/quoted", "\"hello\"");
            await using RedfishAsset asset = await ConnectAsync(server);

            Assert.Equal(42, await asset.ReadAsync(Tag("/redfish/v1/plain", "Integer")));
            Assert.Equal("hello", await asset.ReadAsync(Tag("/redfish/v1/quoted#/ignored", "String")));
        }

        [Fact]
        public async Task Failed_or_unaddressed_reads_return_null()
        {
            using RecordingHttpServer server = Service();
            server.Respond("GET", "/redfish/v1/broken", 500, "{}");
            await using RedfishAsset asset = await ConnectAsync(server);

            Assert.Null(await asset.ReadAsync(Tag("/redfish/v1/broken#/x", "String")));
            Assert.Null(await asset.ReadAsync(Tag(" ", "String")));
            Assert.Null(await asset.ReadAsync(null));
            Assert.Null(await asset.ReadAsync(Tag("/redfish/v1/Systems/1#/PowerState", "Integer")));
        }

        [Theory]
        [InlineData("#/IndicatorLED", "String", "Lit", "{\"IndicatorLED\":\"Lit\"}")]
        [InlineData("#/Boot/BootSourceOverrideTarget", "String", "Pxe", "{\"Boot\":{\"BootSourceOverrideTarget\":\"Pxe\"}}")]
        [InlineData("#/Count", "Integer", "7", "{\"Count\":7}")]
        [InlineData("#/Big", "Long", "12345678901", "{\"Big\":12345678901}")]
        [InlineData("#/Ratio", "Float", "1.5", "{\"Ratio\":1.5}")]
        [InlineData("#/Ratio", "Double", "2.25", "{\"Ratio\":2.25}")]
        [InlineData("#/Enabled", "Boolean", "true", "{\"Enabled\":true}")]
        [InlineData("#/a~1b/m~0n", "String", "x", "{\"a/b\":{\"m~n\":\"x\"}}")]
        public async Task Writes_PATCH_a_document_holding_only_the_addressed_field(string pointer, string type, string value, string expectedBody)
        {
            using RecordingHttpServer server = Service();
            server.Respond("PATCH", "/redfish/v1/Systems/1", "{}");
            await using RedfishAsset asset = await ConnectAsync(server);

            await asset.WriteAsync(Tag("/redfish/v1/Systems/1" + pointer, type), value);

            RecordingHttpServer.Request patch = Assert.Single(server.RequestsFor("PATCH"));
            Assert.Equal("/redfish/v1/Systems/1", patch.Path);
            Assert.True(JToken.DeepEquals(JObject.Parse(expectedBody), JObject.Parse(patch.Body)), patch.Body);
        }

        [Fact]
        public async Task Writes_without_a_pointer_value_or_address_send_nothing()
        {
            using RecordingHttpServer server = Service();
            await using RedfishAsset asset = await ConnectAsync(server);

            await asset.WriteAsync(Tag("/redfish/v1/Systems/1", "String"), "x");
            await asset.WriteAsync(Tag("/redfish/v1/Systems/1#/", "String"), "x");
            await asset.WriteAsync(Tag("/redfish/v1/Systems/1#/IndicatorLED", "String"), null);
            await asset.WriteAsync(Tag(string.Empty, "String"), "x");
            await asset.WriteAsync(Tag("/redfish/v1/Systems/1#/Count", "Integer"), "not a number");

            Assert.Empty(server.RequestsFor("PATCH"));
        }

        [Fact]
        public async Task A_rejected_write_is_logged_and_not_thrown()
        {
            using RecordingHttpServer server = Service();
            server.Respond("PATCH", "/redfish/v1/Systems/1", 400, "{}");
            await using RedfishAsset asset = await ConnectAsync(server);

            await asset.WriteAsync(Tag("/redfish/v1/Systems/1#/IndicatorLED", "String"), "Off");

            Assert.Single(server.RequestsFor("PATCH"));
        }

        [Theory]
        [InlineData("ForceRestart", "{\"ResetType\":\"ForceRestart\"}")]
        [InlineData("say \"hi\"", "{\"ResetType\":\"say \\\"hi\\\"\"}")]
        [InlineData(" {\"ResetType\":\"On\"} ", " {\"ResetType\":\"On\"} ")]
        [InlineData("[1,2]", "[1,2]")]
        [InlineData("", "{\"ResetType\":\"\"}")]
        public async Task Actions_POST_json_bodies_as_is_and_wrap_plain_values_as_reset_type(string argument, string expectedBody)
        {
            using RecordingHttpServer server = Service();
            server.Respond("POST", ResetPath, "{\"Result\":\"ok\"}");
            await using RedfishAsset asset = await ConnectAsync(server);

            AssetActionResult result = await asset.ExecuteActionAsync(Method(ResetPath), [argument]);

            Assert.True(result.IsSuccess);
            Assert.Equal("{\"Result\":\"ok\"}", result.Status);
            Assert.Equal("{\"Result\":\"ok\"}", Assert.Single(result.Outputs));
            Assert.Equal(expectedBody, Assert.Single(server.RequestsFor("POST")).Body);
        }

        [Fact]
        public async Task Actions_without_arguments_POST_an_empty_object()
        {
            using RecordingHttpServer server = Service();
            server.Respond("POST", ResetPath, string.Empty);
            await using RedfishAsset asset = await ConnectAsync(server);

            await asset.ExecuteActionAsync(Method(ResetPath), null);
            await asset.ExecuteActionAsync(Method(ResetPath), [null]);

            Assert.All(server.RequestsFor("POST"), r => Assert.Equal("{}", r.Body));
            Assert.Equal(2, server.RequestsFor("POST").Length);
        }

        [Fact]
        public async Task A_failed_action_reports_no_status()
        {
            using RecordingHttpServer server = Service();
            server.Respond("POST", ResetPath, 500, "{}");
            await using RedfishAsset asset = await ConnectAsync(server);

            AssetActionResult result = await asset.ExecuteActionAsync(Method(ResetPath), ["On"]);

            Assert.False(result.IsSuccess);
            Assert.Null(result.Status);
        }

        [Theory]
        [InlineData("redfish://bmc", "https://bmc")]
        [InlineData("redfish://bmc:8443/redfish/v1", "https://bmc:8443")]
        [InlineData("https://bmc:443", "https://bmc")]
        [InlineData("https://bmc:8443", "https://bmc:8443")]
        [InlineData("http://bmc", "http://bmc")]
        [InlineData("http://bmc:8000/x", "http://bmc:8000")]
        [InlineData("ftp://bmc", "https://bmc")]
        public void Base_addresses_are_normalized_to_an_http_origin(string endpoint, string expected)
        {
            Assert.Equal(expected, RedfishProtocolDriver.NormalizeBase(endpoint));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public void An_empty_base_address_is_rejected(string endpoint)
        {
            Assert.Throws<ArgumentException>(() => RedfishProtocolDriver.NormalizeBase(endpoint));
        }

        [Fact]
        public async Task The_driver_advertises_the_http_binding_and_does_not_discover()
        {
            RedfishProtocolDriver driver = new();

            Assert.Equal("redfish", driver.Scheme);
            Assert.Equal("https://www.w3.org/2011/http", driver.WoTBindingUri);
            Assert.Empty(await driver.DiscoverAsync());
        }

        [Fact]
        public async Task Browsing_maps_the_first_system_manager_and_chassis_onto_properties_and_a_reset_action()
        {
            using EnvScope user = new("REDFISH_USERNAME", "admin");
            using EnvScope password = new("REDFISH_PASSWORD", "pw");
            using RecordingHttpServer server = Service();
            server.Respond("GET", "/redfish/v1/Systems", Collection("/redfish/v1/Systems/1", "/redfish/v1/Systems/2"));
            server.Respond("GET", "/redfish/v1/Managers", Collection("/redfish/v1/Managers/BMC"));
            server.Respond("GET", "/redfish/v1/Chassis", Collection("/redfish/v1/Chassis/1"));
            RedfishProtocolDriver driver = new();

            ThingDescription td = await driver.BrowseAndGenerateTDAsync("server1", server.BaseUrl);

            Assert.Equal("server1", td.Name);
            Assert.Equal(server.BaseUrl, td.Base);
            Assert.Equal(
                new[] { "BootProgress", "ChassisHealth", "ChassisType", "ManagerDateTime", "ManagerFirmwareVersion", "ManagerHealth", "ManufacturerName", "ModelName", "PowerState", "SecureBootEnable", "SerialNumber" },
                td.Properties.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal("/redfish/v1/Systems/1#/PowerState", Href(td.Properties["PowerState"].Forms[0]));
            Assert.Equal("/redfish/v1/Systems/1/SecureBoot#/SecureBootEnable", Href(td.Properties["SecureBootEnable"].Forms[0]));
            Assert.Equal(TypeEnum.Boolean, td.Properties["SecureBootEnable"].Type);
            Assert.Equal("/redfish/v1/Managers/BMC#/Status/Health", Href(td.Properties["ManagerHealth"].Forms[0]));
            Assert.Equal("/redfish/v1/Chassis/1#/ChassisType", Href(td.Properties["ChassisType"].Forms[0]));
            Assert.All(td.Properties.Values, p => Assert.True(p.ReadOnly));
            TDAction reset = Assert.Single(td.Actions).Value;
            Assert.Equal("/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", Href(reset.Forms[0]));
            Assert.All(server.Requests, r => Assert.StartsWith("Basic ", r.Authorization));
        }

        [Fact]
        public async Task Browsing_skips_collections_that_are_missing_or_empty()
        {
            using RecordingHttpServer server = Service();
            server.Respond("GET", "/redfish/v1/Systems", "{\"Members\":[]}");
            server.Respond("GET", "/redfish/v1/Managers", 500, "{}");
            server.Respond("GET", "/redfish/v1/Chassis", "not json");
            RedfishProtocolDriver driver = new();

            ThingDescription td = await driver.BrowseAndGenerateTDAsync("server1", server.BaseUrl);

            Assert.Empty(td.Properties);
            Assert.Empty(td.Actions);
        }

        [Fact]
        public async Task Browsing_a_service_without_a_root_returns_an_empty_description()
        {
            using RecordingHttpServer server = new();
            RedfishProtocolDriver driver = new();

            ThingDescription td = await driver.BrowseAndGenerateTDAsync("server1", server.BaseUrl);

            Assert.Equal("server1", td.Title);
            Assert.Empty(td.Properties);
            Assert.Empty(td.Actions);
            Assert.Single(server.Requests);
        }

        [Fact]
        public async Task The_driver_connects_to_the_normalized_base()
        {
            using RecordingHttpServer server = Service();
            RedfishProtocolDriver driver = new();

            AssetConnection connection = await driver.CreateAndConnectAssetAsync(new ThingDescription { Base = server.BaseUrl + "/redfish/v1" });

            await using IAsset asset = connection.Asset;
            Assert.IsType<RedfishAsset>(asset);
            Assert.Equal(1, connection.UnitId);
            Assert.True(asset.IsConnected);
            Assert.Equal(server.BaseUrl, asset.GetRemoteEndpoint());
        }

        [Theory]
        [InlineData("not a url")]
        [InlineData("ftp://bmc")]
        public async Task The_driver_rejects_a_base_that_is_not_a_redfish_url(string baseUrl)
        {
            RedfishProtocolDriver driver = new();

            await Assert.ThrowsAsync<Exception>(() => driver.CreateAndConnectAssetAsync(new ThingDescription { Base = baseUrl }));
        }

        [Fact]
        public void The_driver_creates_tags_from_generic_forms()
        {
            RedfishProtocolDriver driver = new();
            string form = "{\"href\":\"/redfish/v1/Systems/1#/PowerState\",\"type\":\"xsd:string\",\"pollingTime\":10000}";

            AssetTag tag = driver.CreateTag(new ThingDescription(), form, "server1", 1, "PowerState", "nsu=urn:x;i=7", null);

            Assert.Equal("PowerState", tag.Name);
            Assert.Equal("/redfish/v1/Systems/1#/PowerState", tag.Address);
            Assert.Equal("String", tag.Type);
            Assert.Equal(10000, tag.PollingInterval);
            Assert.Equal("nsu=urn:x;i=7", tag.MappedUAExpandedNodeID);
        }

        private const string ResetPath = "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset";

        private static RecordingHttpServer Service()
        {
            RecordingHttpServer server = new();
            server.Respond("GET", "/redfish/v1/", """
                {
                  "Systems": { "@odata.id": "/redfish/v1/Systems" },
                  "Managers": { "@odata.id": "/redfish/v1/Managers" },
                  "Chassis": { "@odata.id": "/redfish/v1/Chassis" }
                }
                """);
            server.Respond("GET", "/redfish/v1/Systems/1", SystemJson);
            return server;
        }

        private static string Collection(params string[] members) =>
            new JObject { ["Members"] = new JArray(members.Select(m => new JObject { ["@odata.id"] = m })) }.ToString();

        private static string Href(object form) => ((GenericForm)form).Href;

        private static async Task<RedfishAsset> ConnectAsync(RecordingHttpServer server)
        {
            RedfishAsset asset = new();
            await asset.ConnectAsync(server.BaseUrl, 0);
            Assert.True(asset.IsConnected);
            return asset;
        }

        private static AssetTag Tag(string address, string type) => new() { Name = "tag", Address = address, Type = type };

        private static MethodState Method(string name) => new(null) { BrowseName = new QualifiedName(name) };

        private sealed class EnvScope : IDisposable
        {
            private readonly string _name;
            private readonly string _previous;

            public EnvScope(string name, string value)
            {
                _name = name;
                _previous = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }

            public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
        }
    }
}
