namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Globalization;
    using System.Linq;
    using System.Net.Http;
    using System.Reflection;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The PI Web API protocol driver: AF hierarchy browsing into a Thing Description, endpoint
    /// normalization when connecting, and tag naming from PI addresses.
    /// </summary>
    public sealed class PIDriverTests
    {
        private static readonly PIProtocolDriver s_driver = new();

        [Fact]
        public async Task The_driver_identifies_itself_and_discovers_nothing()
        {
            Assert.Equal("piwebapi", s_driver.Scheme);
            Assert.Equal("https://www.w3.org/2011/http", s_driver.WoTBindingUri);
            Assert.Empty(await s_driver.DiscoverAsync());
        }

        // ---------------------------
        // Browse
        // ---------------------------

        [Fact]
        public async Task Browsing_walks_the_AF_hierarchy_into_stream_properties()
        {
            using var server = new RecordingHttpServer();
            server.Respond("GET", "/piwebapi/elements", """{ "WebId": "E0", "Name": "Plant A" }""")
                .Respond("GET", "/piwebapi/elements/E0", """{ "WebId": "E0", "Name": "Plant A" }""")
                .Respond("GET", "/piwebapi/elements/E0/attributes", """
                    { "Items": [
                        { "Name": "Temp", "WebId": "A1" },
                        { "Name": "", "WebId": "A2" },
                        { "Name": "Flow rate", "WebId": "A3" },
                        { "Name": "Temp", "WebId": "A9" },
                        { "Name": "NoWebId" } ] }
                    """)
                .Respond("GET", "/piwebapi/elements/E0/elements", """{ "Items": [ { "WebId": "E1" }, { "WebId": "" }, { "Name": "x" } ] }""")
                .Respond("GET", "/piwebapi/elements/E1", """{ "WebId": "E1", "Name": "Pump" }""")
                .Respond("GET", "/piwebapi/elements/E1/attributes", """{ "Items": [ { "Name": "Speed", "WebId": "A4" } ] }""")
                .Respond("GET", "/piwebapi/elements/E1/elements", """{ "Links": {} }""");

            ThingDescription td = await s_driver.BrowseAndGenerateTDAsync("Plant A", server.BaseUrl + @"/piwebapi#\\AF\Database\Plant A");

            Assert.Equal("Plant A", td.Name);
            Assert.Equal("Plant A", td.Title);
            Assert.Equal(server.BaseUrl + "/piwebapi", td.Base);
            Assert.Equal(ThingDescriptionId.FromAssetName("Plant A"), td.Id);
            Assert.Equal(["nosec_sc"], td.Security);
            Assert.Equal("nosec", td.SecurityDefinitions.NosecSc.Scheme);
            Assert.Empty(td.Actions);
            Assert.Equal(["Plant_A.Flow_rate", "Plant_A.Pump.Speed", "Plant_A.Temp"], td.Properties.Keys.Order(StringComparer.Ordinal));

            Assert.Equal("streams/A1/value", Form(td, "Plant_A.Temp").Href);
            Assert.Equal("streams/A3/value", Form(td, "Plant_A.Flow_rate").Href);
            GenericForm speed = Form(td, "Plant_A.Pump.Speed");
            Assert.Equal("streams/A4/value", speed.Href);
            Assert.Equal(TypeString.Float, speed.Type);
            Assert.Equal(1000, speed.PollingTime);
            Assert.Equal([Op.Readproperty, Op.Observeproperty], speed.Op);
            Assert.Equal(TypeEnum.Number, td.Properties["Plant_A.Pump.Speed"].Type);

            Assert.Equal(7, server.RequestsFor("GET").Length);
        }

        private static GenericForm Form(ThingDescription td, string property) =>
            Assert.IsType<GenericForm>(Assert.Single(td.Properties[property].Forms));

        [Fact]
        public async Task Browsing_requires_an_AF_root_path_in_the_fragment()
        {
            using var server = new RecordingHttpServer();

            Exception error = await Assert.ThrowsAsync<Exception>(() => s_driver.BrowseAndGenerateTDAsync("Plant", server.BaseUrl + "/piwebapi"));

            Assert.Contains("AF root path", error.Message, StringComparison.Ordinal);
            Assert.Empty(server.Requests);
        }

        [Fact]
        public async Task Browsing_fails_when_the_root_element_has_no_WebId()
        {
            using var server = new RecordingHttpServer();
            server.Respond("GET", "/piwebapi/elements", """{ "Name": "Plant" }""");

            Exception error = await Assert.ThrowsAsync<Exception>(() => s_driver.BrowseAndGenerateTDAsync("Plant", server.BaseUrl + @"/piwebapi#\\AF\Db\Plant"));

            Assert.Equal("Failed to resolve AF root element.", error.Message);
        }

        [Fact]
        public async Task Browsing_fails_when_the_PI_Web_API_answers_with_an_error()
        {
            using var server = new RecordingHttpServer();

            await Assert.ThrowsAsync<HttpRequestException>(() => s_driver.BrowseAndGenerateTDAsync("Plant", server.BaseUrl + @"/piwebapi#\\AF\Db\Plant"));

            Assert.Equal("/piwebapi/elements", Assert.Single(server.Requests).Path);
        }

        [Theory]
        [InlineData(@"https://pi.example.com/piwebapi#\\AF\Database\Plant A", "https://pi.example.com/piwebapi", @"\\AF\Database\Plant A")]
        [InlineData(@"https://pi.example.com/piwebapi#\\AF\Db\Area%2FLine", "https://pi.example.com/piwebapi", @"\\AF\Db\Area/Line")]
        [InlineData("https://pi.example.com:8443/piwebapi", "https://pi.example.com:8443/piwebapi", "")]
        public void The_AF_root_path_is_unescaped_from_the_endpoint_fragment(string endpoint, string baseUrl, string afPath)
        {
            // Regression: the fragment was used escaped (%5C), so the root lookup escaped it a second time.
            MethodInfo parse = typeof(PIProtocolDriver).GetMethod("ParseEndpoint", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(parse);

            var (parsedBase, parsedPath) = ((string, string))parse.Invoke(null, [endpoint]);

            Assert.Equal(baseUrl, parsedBase);
            Assert.Equal(afPath, parsedPath);
        }

        // ---------------------------
        // Connect
        // ---------------------------

        [Theory]
        [InlineData("piwebapi://{0}", "/piwebapi")]
        [InlineData("piwebapi://{0}/", "/piwebapi")]
        [InlineData("HTTP://{0}/piwebapi/", "/piwebapi")]
        [InlineData("http://{0}/site", "/site/piwebapi")]
        [InlineData("piwebapi://{0}/site/PIWebAPI", "/site/PIWebAPI")]
        public async Task Connecting_normalizes_the_endpoint_to_the_PI_Web_API_base_url(string baseTemplate, string path)
        {
            using var server = new RecordingHttpServer();
            server.Respond("HEAD", path, 200, string.Empty);
            string authority = "127.0.0.1:" + server.Port.ToString(CultureInfo.InvariantCulture);
            var td = new ThingDescription { Base = string.Format(CultureInfo.InvariantCulture, baseTemplate, authority) };

            AssetConnection connection = await s_driver.CreateAndConnectAssetAsync(td);

            Assert.Equal(1, connection.UnitId);
            PIAsset asset = Assert.IsType<PIAsset>(connection.Asset);
            try
            {
                Assert.True(asset.IsConnected);
                Assert.Equal("http://" + authority + path, asset.GetRemoteEndpoint());
                Assert.Equal(path, Assert.Single(server.RequestsFor("HEAD")).Path);
            }
            finally
            {
                await asset.DisposeAsync();
            }
        }

        [Fact]
        public async Task Connecting_fails_when_the_PI_Web_API_is_not_there()
        {
            using var server = new RecordingHttpServer();
            var td = new ThingDescription { Base = server.BaseUrl + "/piwebapi" };

            await Assert.ThrowsAsync<HttpRequestException>(() => s_driver.CreateAndConnectAssetAsync(td));

            Assert.Equal(["HEAD", "GET"], server.Requests.Select(r => r.Method));
        }

        [Theory]
        [InlineData("not a uri", "Expected PI Web API endpoint")]
        [InlineData(null, "Expected PI Web API endpoint")]
        [InlineData("ftp://pi.example.com/piwebapi", "Expected piwebapi, piwebapis, http or https scheme")]
        [InlineData("opc.tcp://pi.example.com:4840", "Expected piwebapi, piwebapis, http or https scheme")]
        public async Task Connecting_rejects_an_endpoint_that_is_not_a_PI_Web_API_URL(string endpoint, string message)
        {
            var td = new ThingDescription { Base = endpoint };

            Exception error = await Assert.ThrowsAsync<Exception>(() => s_driver.CreateAndConnectAssetAsync(td));

            Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
        }

        // ---------------------------
        // Tags
        // ---------------------------

        [Theory]
        [InlineData(@"\\AF\Database\Plant\Unit|Temperature", "Plant.Unit.Temperature")]
        [InlineData(@"\\AF\Database\Plant Area\Unit 1|Temp (C)", "Plant_Area.Unit_1.Temp__C_")]
        [InlineData(@"\\AF\Database\.Plant.|.Temp", "Plant.Temp")]
        [InlineData(@"\\AF\Database\Plant|", "Plant")]
        [InlineData(@"\\AF\Database|Temperature", "Temperature")]
        [InlineData(@"\\AF|", "variable")]
        [InlineData(@"\\PISERVER\SINUSOID", "SINUSOID")]
        [InlineData(@"\\PISERVER\Area\CDT-158", "Area.CDT-158")]
        [InlineData(@" \\PISERVER ", "__PISERVER")]
        [InlineData("streams/F1AbEf/value", "variable")]
        [InlineData("STREAMSETS/F1AbEf/value", "variable")]
        [InlineData("F1AbEfLbwwL8F6EiShvDV-QH70AAAAAAAAAAAAAAAAAAAAAA", "variable")]
        [InlineData("", "variable")]
        public void A_tag_is_named_after_the_hierarchy_of_its_PI_address(string href, string expectedName)
        {
            string form = JsonConvert.SerializeObject(new GenericForm { Href = href, Type = TypeString.Double, PollingTime = 500 });

            AssetTag tag = s_driver.CreateTag(new ThingDescription(), form, "asset", 3, "variable", "nsu=http://x;i=1", "Field");

            Assert.Equal(expectedName, tag.Name);
            Assert.Equal(href, tag.Address);
            Assert.Equal("Double", tag.Type);
            Assert.Equal(500, tag.PollingInterval);
            Assert.Equal(3, tag.UnitID);
            Assert.Equal("nsu=http://x;i=1", tag.MappedUAExpandedNodeID);
            Assert.Equal("Field", tag.MappedUAFieldPath);
        }

        [Fact]
        public void A_tag_without_an_href_keeps_the_variable_name()
        {
            AssetTag tag = s_driver.CreateTag(new ThingDescription(), """{ "type": "xsd:float", "pollingTime": 1000 }""", "asset", 1, "variable", null, null);

            Assert.Equal("variable", tag.Name);
            Assert.Null(tag.Address);
            Assert.Equal("Float", tag.Type);
        }
    }
}
