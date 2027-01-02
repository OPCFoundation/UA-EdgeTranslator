namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Viscon.Communication.Ads;
    using Viscon.Communication.Ads.Common;
    using Xunit;

    /// <summary>
    /// The Beckhoff driver, an implementation of the W3C WoT ADS binding, run against a simulated TwinCAT ADS device.
    /// </summary>
    public partial class BeckhoffAssetTests
    {
        private const string Base = "ads://192.168.0.2/192.168.0.2.1.1:851/";

        private const string LegacyBase = "ads://192.168.0.1:192.168.0.2:851";

        private const string EndpointFormat = "ads://host[:port][/amsNetId:amsPort][/]";

        [Fact]
        public async Task Write_resolves_the_symbol_handle_and_writes_the_value()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.someReal"] = new byte[4];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await asset.WriteAsync(Tag("MAIN.someReal?4", "Float"), 12.5f);

            Assert.Equal(12.5f, BitConverter.ToSingle(plc.Symbols["MAIN.someReal"]));
            Assert.Equal("MAIN.someReal", Assert.Single(plc.HandleRequests));
        }

        [Fact]
        public async Task Write_without_a_byte_count_uses_the_symbol_name()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.counter"] = new byte[4];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await asset.WriteAsync(Tag("MAIN.counter", "Integer"), 42);

            Assert.Equal(42, BitConverter.ToInt32(plc.Symbols["MAIN.counter"]));
        }

        [Fact]
        public async Task Reads_and_writes_reuse_one_handle_per_symbol()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.sine"] = BitConverter.GetBytes(1.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = Tag("MAIN.sine?4", "Float");

            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            await asset.WriteAsync(tag, 3.25f);
            Assert.Equal(3.25f, await asset.ReadAsync(tag));

            Assert.Single(plc.HandleRequests);
            Assert.Single(plc.ActiveHandles);
        }

        [Fact]
        public async Task Write_surfaces_ads_errors_from_the_plc()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.readOnly"] = new byte[4];
            plc.WriteError = (uint)AdsError.ReadWriteNotPermitted;
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            AdsException error = await Assert.ThrowsAsync<AdsException>(() => asset.WriteAsync(Tag("MAIN.readOnly?4", "Float"), 1.0f));

            Assert.Equal(AdsError.ReadWriteNotPermitted, error.ErrorCode);
            Assert.Equal(new byte[4], plc.Symbols["MAIN.readOnly"]);
        }

        [Fact]
        public async Task Write_to_an_unknown_symbol_fails()
        {
            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            AdsException error = await Assert.ThrowsAsync<AdsException>(() => asset.WriteAsync(Tag("MAIN.missing?4", "Float"), 1.0f));

            Assert.Equal(AdsError.SymbolNotFound, error.ErrorCode);
        }

        [Fact]
        public async Task Stale_handles_are_released_and_refreshed_after_a_program_download()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.sine"] = BitConverter.GetBytes(1.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = Tag("MAIN.sine?4", "Float");

            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            uint staleHandle = plc.ActiveHandles.Keys.Single();

            plc.DownloadProgram();
            await asset.WriteAsync(tag, 2.5f);

            Assert.Equal(2.5f, BitConverter.ToSingle(plc.Symbols["MAIN.sine"]));
            Assert.Contains(staleHandle, plc.ReleasedHandles);
            Assert.Equal(2, plc.HandleRequests.Count);
            Assert.Equal(2.5f, await asset.ReadAsync(tag));
        }

        [Fact]
        public async Task Disconnect_releases_the_symbol_handles()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = new byte[4];
            plc.Symbols["MAIN.b"] = new byte[4];
            BeckhoffAsset asset = await ConnectAsync(plc);

            await asset.ReadAsync(Tag("MAIN.a?4", "Integer"));
            await asset.WriteAsync(Tag("MAIN.b?4", "Integer"), 7);
            Assert.Equal(2, plc.ActiveHandles.Count);

            await asset.DisconnectAsync();

            Assert.Empty(plc.ActiveHandles);
            Assert.Equal(2, plc.ReleasedHandles.Count);
            Assert.False(asset.IsConnected);
            Assert.False(plc.Connected);
        }

        [Fact]
        public async Task Write_rejects_an_empty_symbol()
        {
            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("?4", "Float"), 1.0f));
            Assert.Empty(plc.HandleRequests);
        }

        [Fact]
        public async Task Read_and_write_fail_when_not_connected()
        {
            BeckhoffAsset asset = new();

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(Tag("MAIN.sine?4", "Float")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag("MAIN.sine?4", "Float"), 1.0f));
        }

        [Fact]
        public async Task A_16_bit_INT_is_read_and_written_as_two_bytes()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.myCounter"] = BitConverter.GetBytes((short)-3);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = Tag("MAIN.myCounter?2", "Integer");

            Assert.Equal((short)-3, await asset.ReadAsync(tag));

            await asset.WriteAsync(tag, 1234);

            Assert.Equal(BitConverter.GetBytes((short)1234), plc.Symbols["MAIN.myCounter"]);
            Assert.Equal((short)1234, await asset.ReadAsync(tag));
            await Assert.ThrowsAsync<OverflowException>(() => asset.WriteAsync(tag, 40000));
        }

        [Fact]
        public async Task A_device_that_returns_fewer_bytes_than_the_type_needs_is_rejected()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.small"] = new byte[2];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await Assert.ThrowsAsync<InvalidDataException>(() => asset.ReadAsync(SpecTag(Form("MAIN.small", "adsv:DINT"))));
        }

        [Theory]
        [InlineData("cx-257846.td.jsonld")]
        [InlineData("Simple PLC.tm.jsonld")]
        public async Task The_samples_follow_the_binding_and_are_served_by_the_driver(string fileName)
        {
            // a Thing Model gets its placeholders filled in on onboarding
            string json = File.ReadAllText(FindRepositoryFile(Path.Combine("Samples", fileName)))
                .Replace("{{name}}", "plc")
                .Replace("{{address}}", "192.168.178.26")
                .Replace("{{amsNetId}}", "192.168.178.26.1.1")
                .Replace("{{amsPort}}", "851");
            Assert.DoesNotContain("{{", json);

            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(json);
            Assert.Contains(td.Context, c => (c as JObject)?["adsv"]?.ToString() == AdsForm.BindingNamespace);
            AdsEndpoint endpoint = BeckhoffProtocolDriver.ParseEndpoint(td.Base);
            Assert.False(endpoint.IsLegacy);
            Assert.Equal(td.Base, endpoint.ToBaseUri());

            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            BeckhoffProtocolDriver driver = new();
            Assert.NotEmpty(td.Properties);

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value.Forms)
                {
                    JObject original = Assert.IsType<JObject>(form);
                    Assert.Equal(AdsForm.OctetStream, original["contentType"]?.ToString());
                    Assert.True((original["adsv:type"] == null) != (original["adsv:structureDefinition"] == null));
                    Assert.Null(original["type"]);

                    AssetTag tag = driver.CreateTag(td, form, td.Name, 1, property.Key, null, null);
                    AdsForm adsForm = FormOf(tag);
                    Assert.False(adsForm.IsLegacy);
                    Assert.Equal(original["href"].ToString(), adsForm.Href);

                    plc.Symbols[adsForm.Href] = new byte[adsForm.TotalSize];
                    Assert.NotNull(await asset.ReadAsync(tag));
                }
            }
        }

        [Fact]
        public async Task A_legacy_thing_description_is_mapped_onto_the_binding()
        {
            ThingDescription td = Thing(
                LegacyBase,
                ("temp", ScalarProperty("GVL_VAR.temp?4", "xsd:float", "number")),
                ("counter", ScalarProperty("MAIN.myCounter?2", "xsd:integer", "integer")),
                ("total", ScalarProperty("MAIN.total?4", "xsd:integer", "integer")),
                ("run", ScalarProperty("MAIN.run?1", "xsd:boolean", "boolean")),
                ("text", ScalarProperty("MAIN.text?21", "xsd:string", "string")));
            Dictionary<string, AssetTag> tags = CreateTags(td);

            Assert.Equal(("GVL_VAR.temp", "adsv:REAL", "REAL"), Describe(tags["temp"]));
            Assert.Equal(("MAIN.myCounter", "adsv:INT", "INT"), Describe(tags["counter"]));
            Assert.Equal(("MAIN.total", "adsv:DINT", "DINT"), Describe(tags["total"]));
            Assert.Equal(("MAIN.run", "adsv:BOOL", "BOOL"), Describe(tags["run"]));
            Assert.Equal(("MAIN.text", "adsv:STRING", "STRING"), Describe(tags["text"]));
            Assert.Equal(20, FormOf(tags["text"]).Length);
            Assert.All(tags.Values, t => Assert.Equal(AdsForm.OctetStream, FormOf(t).ContentType));
            Assert.All(tags.Values, t => Assert.Equal(1000, t.PollingInterval));

            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.myCounter"] = BitConverter.GetBytes((short)-3);
            plc.Symbols["MAIN.text"] = new byte[21];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            Assert.Equal((short)-3, await asset.ReadAsync(tags["counter"]));
            await asset.WriteAsync(tags["text"], "hello");
            Assert.Equal("hello", await asset.ReadAsync(tags["text"]));
        }

        [Fact]
        public async Task Browse_turns_the_plc_symbol_table_into_properties()
        {
            FakeAdsDevice plc = new();
            plc.AddSymbol("GVL_VAR.temp", "REAL", BitConverter.GetBytes(21.5f));
            plc.AddSymbol("MAIN.myCounter", "INT", BitConverter.GetBytes((short)-3));
            plc.AddSymbol("MAIN.total", "DINT", BitConverter.GetBytes(70000));
            plc.AddSymbol("MAIN.run", "BOOL", [1]);
            plc.AddSymbol("MAIN.text", "STRING(80)", new byte[81]);
            plc.AddSymbol("MAIN.big", "LREAL", BitConverter.GetBytes(2.5));
            plc.AddSymbol("MAIN.cycle", "TIME", BitConverter.GetBytes(1500u));
            plc.AddSymbol("MAIN.motor", "ST_Motor", new byte[12]);
            plc.AddSymbol("MAIN.values", "ARRAY [0..9] OF INT", [.. Enumerable.Range(-5, 10).SelectMany(i => BitConverter.GetBytes((short)i))]);
            plc.AddSymbol("MAIN.temps", "ARRAY [1..3] OF REAL", [.. new[] { 1.5f, 2.5f, 3.5f }.SelectMany(f => BitConverter.GetBytes(f))]);
            plc.AddSymbol("MAIN.matrix", "ARRAY [0..1, 0..2] OF REAL", new byte[24]);
            plc.AddSymbol("MAIN.names", "ARRAY [0..3] OF STRING(20)", new byte[84]);
            plc.AddSymbol("MAIN.motors", "ARRAY [0..1] OF ST_Motor", new byte[24]);
            plc.AddSymbol("MAIN.ptr", "POINTER TO INT", new byte[8]);
            plc.AddSymbol("TwinCAT_SystemInfoVarList._AppInfo", "PlcAppSystemInfo", new byte[2048]);
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            ThingDescription browsed = await BeckhoffProtocolDriver.BrowseAsync(asset, "plc", "ads://192.168.0.2");

            // the server persists the browsed TD as JSON and onboards it from there
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(JsonConvert.SerializeObject(browsed));
            Assert.Equal("plc", td.Name);
            Assert.Equal(Base, td.Base);
            Assert.Contains(td.Context, c => (c as JObject)?["adsv"]?.ToString() == AdsForm.BindingNamespace);
            Assert.Equal(
                new[] { "GVL_VAR.temp", "MAIN.big", "MAIN.cycle", "MAIN.myCounter", "MAIN.run", "MAIN.temps", "MAIN.text", "MAIN.total", "MAIN.values" },
                td.Properties.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.All(td.Properties.Values, p => Assert.True(p.ReadOnly));

            BeckhoffProtocolDriver driver = new();
            Dictionary<string, AssetTag> tags = td.Properties.ToDictionary(
                p => p.Key,
                p => driver.CreateTag(td, Assert.Single(p.Value.Forms), td.Name, 1, p.Key, null, null));

            Assert.Equal(("GVL_VAR.temp", "adsv:REAL", "REAL"), Describe(tags["GVL_VAR.temp"]));
            Assert.Equal(("MAIN.myCounter", "adsv:INT", "INT"), Describe(tags["MAIN.myCounter"]));
            Assert.Equal(("MAIN.total", "adsv:DINT", "DINT"), Describe(tags["MAIN.total"]));
            Assert.Equal(("MAIN.run", "adsv:BOOL", "BOOL"), Describe(tags["MAIN.run"]));
            Assert.Equal(("MAIN.text", "adsv:STRING", "STRING"), Describe(tags["MAIN.text"]));
            Assert.Equal(("MAIN.big", "adsv:LREAL", "LREAL"), Describe(tags["MAIN.big"]));
            Assert.Equal(("MAIN.cycle", "adsv:TIME", "TIME"), Describe(tags["MAIN.cycle"]));
            Assert.Equal(TypeEnum.Number, td.Properties["GVL_VAR.temp"].Type);
            Assert.Equal((TypeEnum.Integer, -32768L, 32767L), (td.Properties["MAIN.myCounter"].Type, td.Properties["MAIN.myCounter"].Minimum, td.Properties["MAIN.myCounter"].Maximum));
            Assert.Equal(TypeEnum.Boolean, td.Properties["MAIN.run"].Type);
            Assert.Equal(TypeEnum.String, td.Properties["MAIN.text"].Type);
            Assert.Equal(TypeEnum.String, td.Properties["MAIN.cycle"].Type);

            // every browsed property is served by the same connection
            Assert.Equal(21.5f, await asset.ReadAsync(tags["GVL_VAR.temp"]));
            Assert.Equal((short)-3, await asset.ReadAsync(tags["MAIN.myCounter"]));
            Assert.Equal(70000, await asset.ReadAsync(tags["MAIN.total"]));
            Assert.Equal(true, await asset.ReadAsync(tags["MAIN.run"]));
            Assert.Equal(string.Empty, await asset.ReadAsync(tags["MAIN.text"]));
            Assert.Equal(2.5, await asset.ReadAsync(tags["MAIN.big"]));
            Assert.Equal("PT1.5S", await asset.ReadAsync(tags["MAIN.cycle"]));

            // one-dimensional arrays are read as a whole
            Property values = td.Properties["MAIN.values"];
            Assert.Equal((TypeEnum.Array, TypeEnum.Integer, 10, 10), (values.Type, values.Items.Type, values.MinItems, values.MaxItems));
            Assert.Equal(("MAIN.values", "adsv:INT", 10L), (FormOf(tags["MAIN.values"]).Href, FormOf(tags["MAIN.values"]).Type, FormOf(tags["MAIN.values"]).ElementCount));
            Assert.Equal(Enumerable.Range(-5, 10).Select(i => (short)i).ToArray(), await asset.ReadAsync(tags["MAIN.values"]));

            Property temps = td.Properties["MAIN.temps"];
            Assert.Equal((TypeEnum.Array, TypeEnum.Number, 3), (temps.Type, temps.Items.Type, temps.MaxItems));
            Assert.Equal(3L, FormOf(tags["MAIN.temps"]).ElementCount);
            Assert.Equal(new[] { 1.5f, 2.5f, 3.5f }, await asset.ReadAsync(tags["MAIN.temps"]));

            Assert.Null(FormOf(tags["GVL_VAR.temp"]).ElementCount);
        }

        [Fact]
        public async Task Browse_of_an_empty_symbol_table_yields_no_properties()
        {
            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            ThingDescription td = await BeckhoffProtocolDriver.BrowseAsync(asset, "plc", Base);

            Assert.Empty(td.Properties);
        }

        [Fact]
        public async Task Browse_fails_when_not_connected()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => BeckhoffProtocolDriver.BrowseAsync(new BeckhoffAsset(), "plc", Base));
        }

        [Fact]
        public async Task Browse_of_a_legacy_endpoint_yields_a_binding_base()
        {
            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            ThingDescription td = await BeckhoffProtocolDriver.BrowseAsync(asset, "plc", LegacyBase);

            Assert.Equal(Base, td.Base);
        }

        [Theory]
        [InlineData("ads://[::1]/")]
        [InlineData("ads://plc01/")]
        [InlineData("ads://user@192.168.0.2/")]
        [InlineData("ads://192.168.0.2/MAIN.x")]
        [InlineData("eip://192.168.0.2/")]
        [InlineData("ads://192.168.0.1:192.168.0.2:port")]
        [InlineData("")]
        [InlineData(null)]
        public async Task Browse_rejects_an_endpoint_that_is_not_an_ads_endpoint(string endpoint)
        {
            // the endpoint is checked before any connection attempt
            Exception error = await Assert.ThrowsAsync<Exception>(() => new BeckhoffProtocolDriver().BrowseAndGenerateTDAsync("plc", endpoint));

            Assert.Contains(EndpointFormat, error.Message);
        }

        [Theory]
        [InlineData("ads://192.168.0.2", "192.168.0.2", 48898, "192.168.0.2.1.1", 851, Base)]
        [InlineData("ads://192.168.0.2/", "192.168.0.2", 48898, "192.168.0.2.1.1", 851, Base)]
        [InlineData("ads://192.168.0.2:48898/192.168.0.2.1.1:851/", "192.168.0.2", 48898, "192.168.0.2.1.1", 851, Base)]
        [InlineData("ads://192.168.0.2:851", "192.168.0.2", 851, "192.168.0.2.1.1", 851, "ads://192.168.0.2:851/192.168.0.2.1.1:851/")]
        [InlineData("ads://192.168.0.2:48899/192.168.0.7.1.1:852", "192.168.0.2", 48899, "192.168.0.7.1.1", 852, "ads://192.168.0.2:48899/192.168.0.7.1.1:852/")]
        [InlineData("ADS://plc01/5.24.37.144.1.1:851/", "plc01", 48898, "5.24.37.144.1.1", 851, "ads://plc01/5.24.37.144.1.1:851/")]
        [InlineData(LegacyBase, "192.168.0.2", 48898, "192.168.0.2.1.1", 851, Base)]
        public void Endpoints_are_parsed(string uri, string host, int tcpPort, string netId, int amsPort, string baseUri)
        {
            Assert.Null(AdsEndpoint.TryParse(uri, out AdsEndpoint endpoint));

            Assert.Equal((host, tcpPort, netId, amsPort), (endpoint.Host, endpoint.TcpPort, endpoint.TargetNetId, endpoint.AmsPort));
            Assert.Equal(baseUri, endpoint.ToBaseUri());
        }

        [Theory]
        [InlineData("ads://192.168.0.2", true)]
        [InlineData("ads://192.168.0.2:851", true)]
        [InlineData(LegacyBase, true)]
        [InlineData(Base, false)]
        [InlineData("ads://plc01/5.24.37.144.1.1:851/", false)]
        public void An_endpoint_without_an_AMS_Net_ID_assumes_one(string uri, bool assumed)
        {
            Assert.Null(AdsEndpoint.TryParse(uri, out AdsEndpoint endpoint));

            Assert.Equal(assumed, endpoint.TargetNetIdAssumed);
        }

        [Fact]
        public void A_copy_with_another_AMS_Net_ID_keeps_the_rest_of_the_endpoint()
        {
            Assert.Null(AdsEndpoint.TryParse(LegacyBase, out AdsEndpoint legacy));

            AdsEndpoint copy = legacy.WithTargetNetId("5.24.37.144.1.1");

            Assert.Equal(
                ("192.168.0.2", 48898, "5.24.37.144.1.1", 851, "192.168.0.1.1.1", true, false),
                (copy.Host, copy.TcpPort, copy.TargetNetId, copy.AmsPort, copy.SourceNetId, copy.IsLegacy, copy.TargetNetIdAssumed));
            Assert.Equal("192.168.0.2.1.1", legacy.TargetNetId);
        }

        [Fact]
        public async Task Discovery_asks_the_device_for_its_AMS_Net_ID()
        {
            using DiscoveryResponder responder = new(Response(26, 0x80000001));

            string netId = await BeckhoffAsset.DiscoverNetIdAsync("127.0.0.1", responder.Port, TimeSpan.FromSeconds(5));

            Assert.Equal("192.168.178.26.1.1", netId);
            byte[] request = await responder.Request.Task;
            Assert.Equal(24, request.Length);
            Assert.Equal(new byte[] { 0x03, 0x66, 0x14, 0x71, 0, 0, 0, 0, 1, 0, 0, 0 }, request[..12]);
            Assert.Equal(new byte[] { 0x10, 0x27 }, request[18..20]);
        }

        [Fact]
        public async Task Discovery_skips_answers_that_are_not_search_responses()
        {
            using DiscoveryResponder responder = new(new byte[] { 1, 2, 3 }, Response(27, 0x00000001), Response(28, 0x80000001));

            string netId = await BeckhoffAsset.DiscoverNetIdAsync("127.0.0.1", responder.Port, TimeSpan.FromSeconds(5));

            Assert.Equal("192.168.178.28.1.1", netId);
        }

        [Fact]
        public async Task Discovery_yields_nothing_when_the_device_does_not_answer()
        {
            using DiscoveryResponder responder = new();

            string netId = await BeckhoffAsset.DiscoverNetIdAsync("127.0.0.1", responder.Port, TimeSpan.FromMilliseconds(200));

            Assert.Null(netId);
        }

        [Fact]
        public async Task Connecting_without_an_AMS_Net_ID_uses_the_one_the_device_tells()
        {
            using DiscoveryResponder responder = new(Response(26, 0x80000001));
            System.Net.Sockets.TcpListener closed = new(System.Net.IPAddress.Loopback, 0);
            closed.Start();
            int tcpPort = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();

            await using BeckhoffAsset asset = new() { DiscoveryPort = responder.Port, DiscoveryTimeout = TimeSpan.FromSeconds(5) };
            Assert.Null(AdsEndpoint.TryParse($"ads://127.0.0.1:{tcpPort}/", out AdsEndpoint endpoint));

            // nothing listens on the AMS/TCP port, and the failure must not escape from closing the connection
            await asset.ConnectAsync(endpoint);

            Assert.False(asset.IsConnected);
            Assert.Equal("192.168.178.26.1.1", asset.Endpoint.TargetNetId);
            Assert.Equal($"ads://127.0.0.1:{tcpPort}/192.168.178.26.1.1:851/", asset.GetRemoteEndpoint());
            Assert.Contains($"Nothing accepted a connection on the AMS/TCP port {tcpPort} of 127.0.0.1", asset.LastConnectError);
        }

        [Fact]
        public async Task A_device_that_accepts_but_does_not_answer_points_to_the_AMS_route()
        {
            System.Net.Sockets.TcpListener silent = new(System.Net.IPAddress.Loopback, 0);
            silent.Start();
            try
            {
                int tcpPort = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;
                await using BeckhoffAsset asset = new();
                Assert.Null(AdsEndpoint.TryParse($"ads://127.0.0.1:{tcpPort}/5.24.37.144.1.1:851/", out AdsEndpoint endpoint));
                using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(1));

                await asset.ConnectAsync(endpoint, cancel.Token);

                Assert.False(asset.IsConnected);
                Assert.Contains("did not answer in time", asset.LastConnectError);
                Assert.Contains("to the AMS Net ID 5.24.37.144.1.1, AMS port 851", asset.LastConnectError);
                Assert.Contains(BeckhoffAsset.SourceNetIdVariable, asset.LastConnectError);
                Assert.Contains($"ads://127.0.0.1:{tcpPort}/5.24.37.144.1.1:851/", asset.LastConnectError);
            }
            finally
            {
                silent.Stop();
            }
        }

        [Fact]
        public async Task A_device_that_closes_the_accepted_connection_points_to_the_AMS_route()
        {
            // TwinCAT accepts the TCP connection of an address it has no AMS route for and closes it at once
            System.Net.Sockets.TcpListener closing = new(System.Net.IPAddress.Loopback, 0);
            closing.Start();
            try
            {
                int tcpPort = ((System.Net.IPEndPoint)closing.LocalEndpoint).Port;
                Task accept = Task.Run(async () =>
                {
                    using System.Net.Sockets.Socket peer = await closing.AcceptSocketAsync();
                    peer.Close();
                });

                await using BeckhoffAsset asset = new();
                Assert.Null(AdsEndpoint.TryParse($"ads://127.0.0.1:{tcpPort}/5.24.37.144.1.1:851/", out AdsEndpoint endpoint));
                using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(30));

                await asset.ConnectAsync(endpoint, cancel.Token);
                await accept;

                Assert.False(asset.IsConnected);
                Assert.DoesNotContain("Nothing accepted a connection", asset.LastConnectError);
                Assert.Contains($"accepted the connection on the AMS/TCP port {tcpPort} of 127.0.0.1 and closed it", asset.LastConnectError);
                Assert.Contains("no AMS route", asset.LastConnectError);
                Assert.Contains(BeckhoffAsset.SourceNetIdVariable, asset.LastConnectError);
            }
            finally
            {
                closing.Stop();
            }
        }

        [Fact]
        public async Task Connecting_with_an_AMS_Net_ID_does_not_ask_the_device()
        {
            using DiscoveryResponder responder = new(Response(26, 0x80000001));
            System.Net.Sockets.TcpListener closed = new(System.Net.IPAddress.Loopback, 0);
            closed.Start();
            int tcpPort = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();

            await using BeckhoffAsset asset = new() { DiscoveryPort = responder.Port, DiscoveryTimeout = TimeSpan.FromSeconds(5) };
            Assert.Null(AdsEndpoint.TryParse($"ads://127.0.0.1:{tcpPort}/127.0.0.1.1.1:851/", out AdsEndpoint endpoint));

            await asset.ConnectAsync(endpoint);

            Assert.False(asset.IsConnected);
            Assert.Equal("127.0.0.1.1.1", asset.Endpoint.TargetNetId);
            Assert.False(responder.Request.Task.IsCompleted);
        }

        private static byte[] Response(byte netIdOctet, uint service)
        {
            byte[] response = new byte[24];
            BitConverter.GetBytes(0x71146603u).CopyTo(response, 0);
            BitConverter.GetBytes(service).CopyTo(response, 8);
            new byte[] { 192, 168, 178, netIdOctet, 1, 1 }.CopyTo(response, 12);
            BitConverter.GetBytes((ushort)10000).CopyTo(response, 18);
            return response;
        }

        /// <summary>Answers the UDP search of the TwinCAT router like a TwinCAT device.</summary>
        private sealed class DiscoveryResponder : IDisposable
        {
            private readonly System.Net.Sockets.UdpClient _udp = new(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));

            public DiscoveryResponder(params byte[][] responses)
            {
                Port = ((System.Net.IPEndPoint)_udp.Client.LocalEndPoint).Port;
                _ = AnswerAsync(responses);
            }

            public int Port { get; }

            public TaskCompletionSource<byte[]> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Dispose() => _udp.Dispose();

            private async Task AnswerAsync(byte[][] responses)
            {
                try
                {
                    System.Net.Sockets.UdpReceiveResult received = await _udp.ReceiveAsync();
                    Request.TrySetResult(received.Buffer);
                    foreach (byte[] response in responses)
                    {
                        await _udp.SendAsync(response, response.Length, received.RemoteEndPoint);
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    Request.TrySetCanceled();
                }
            }
        }

        [Fact]
        public void A_legacy_endpoint_keeps_its_source_address_but_the_binding_names_none()
        {
            Assert.Null(AdsEndpoint.TryParse(LegacyBase, out AdsEndpoint legacy));
            Assert.Null(AdsEndpoint.TryParse(Base, out AdsEndpoint endpoint));

            Assert.True(legacy.IsLegacy);
            Assert.Equal("192.168.0.1.1.1", legacy.SourceNetId);
            Assert.Null(endpoint.SourceNetId);
            Assert.True(legacy.SameTarget(endpoint));
        }

        [Theory]
        [InlineData("ads://[::1]/")]
        [InlineData("ads://[fe80::1]:48898/")]
        [InlineData("ads://plc01/")]
        [InlineData("ads://plc01")]
        [InlineData("ads://user@192.168.0.2/")]
        [InlineData("ads://192.168.0.2/?x=1")]
        [InlineData("ads://192.168.0.2/#x")]
        [InlineData("ads://192.168.0.2:0/")]
        [InlineData("ads://192.168.0.2:70000/")]
        [InlineData("ads://192.168.0.2/1.2.3.4.5:851/")]
        [InlineData("ads://192.168.0.2/1.2.3.4.5.256:851/")]
        [InlineData("ads://192.168.0.2/192.168.0.2.1.1:0/")]
        [InlineData("ads://192.168.0.2/MAIN.x")]
        [InlineData("ads:///")]
        [InlineData("http://192.168.0.2/")]
        [InlineData("")]
        [InlineData(null)]
        public void Endpoints_that_break_the_binding_are_rejected(string uri)
        {
            Assert.NotNull(AdsEndpoint.TryParse(uri, out AdsEndpoint endpoint));
            Assert.Null(endpoint);
        }

        [Theory]
        [InlineData(Base, "MAIN.x", Base, "MAIN.x")]
        [InlineData(Base, "./GVL.a%5B3%5D.b", Base, "GVL.a[3].b")]
        [InlineData(Base, "0xF020/0x10", Base, "0xF020/0x10")]
        [InlineData(Base, "", Base, "")]
        [InlineData(Base, "./", Base, "")]
        [InlineData(Base, "../192.168.0.2.1.1:852/MAIN.x", "ads://192.168.0.2/192.168.0.2.1.1:852/", "MAIN.x")]
        [InlineData(Base, "/192.168.0.3.1.1:851/MAIN.x", "ads://192.168.0.2/192.168.0.3.1.1:851/", "MAIN.x")]
        [InlineData("ads://192.168.0.2/", "MAIN.x", Base, "MAIN.x")]
        [InlineData("ads://192.168.0.2", "MAIN.x", Base, "MAIN.x")]
        [InlineData("ads://10.0.0.1/", "ads://192.168.0.2/MAIN.x", Base, "MAIN.x")]
        [InlineData(LegacyBase, "MAIN.x?4", Base, "MAIN.x")]
        public void Hrefs_are_resolved_against_the_base(string baseUri, string href, string target, string address)
        {
            Assert.Null(AdsEndpoint.TryResolve(baseUri, href, out AdsEndpoint endpoint, out string resolved));

            Assert.Equal(target, endpoint.ToBaseUri());
            Assert.Equal(address, resolved);
        }

        [Theory]
        [InlineData("{'href':null}", "href is required")]
        [InlineData("{'op':null}", "op is required")]
        [InlineData("{'op':'invokeaction'}", "invokeaction")]
        [InlineData("{'op':['readproperty','unobserveproperty']}", "unobserveproperty")]
        [InlineData("{'contentType':null}", "contentType")]
        [InlineData("{'contentType':'application/json'}", "contentType")]
        [InlineData("{'adsv:type':null}", "adsv:type or adsv:structureDefinition is required")]
        [InlineData("{'adsv:type':'adsv:BIT'}", "not supported")]
        [InlineData("{'adsv:scale':0}", "must not be zero")]
        [InlineData("{'adsv:type':'adsv:STRING','adsv:scale':2}", "do not apply")]
        [InlineData("{'adsv:length':10}", "adsv:length applies only")]
        [InlineData("{'adsv:type':'adsv:STRING','adsv:length':0}", "positive")]
        [InlineData("{'adsv:elementCount':0}", "positive")]
        [InlineData("{'adsv:type':'adsv:STRING','adsv:elementCount':2}", "adsv:elementCount")]
        [InlineData("{'adsv:elementCount':2}", "property of type array")]
        [InlineData("{'href':'0x4021/0'}", "adsv:BOOL values only")]
        [InlineData("{'href':'0xF031/3','adsv:type':'adsv:BOOL','adsv:elementCount':2}", "bit index groups")]
        [InlineData("{'adsv:service':'Write'}", "does not perform")]
        [InlineData("{'adsv:service':'Notify'}", "Unknown adsv:service")]
        [InlineData("{'adsv:cycleTime':100}", "require adsv:service AddDeviceNotification")]
        [InlineData("{'op':'observeproperty','adsv:service':'AddDeviceNotification','adsv:transmissionMode':'sometimes'}", "Unknown adsv:transmissionMode")]
        [InlineData("{'op':'observeproperty','adsv:service':'AddDeviceNotification','adsv:maxDelay':429497}", "must not exceed")]
        [InlineData("{'adsv:pollingTime':-1}", "unsignedInt")]
        [InlineData("{'adsv:indexOffset':4}", "requires adsv:indexGroup")]
        [InlineData("{'adsv:indexGroup':16416}", "adsv:indexOffset is required")]
        [InlineData("{'href':'0x4020/0','adsv:indexGroup':61472,'adsv:indexOffset':0}", "different locations")]
        [InlineData("{'href':'MAIN..x'}", "neither a symbol name")]
        [InlineData("{'href':'1MAIN'}", "neither a symbol name")]
        [InlineData("{'href':'./'}", "names no variable")]
        [InlineData("{'href':'MAIN.x?raw'}", "query or fragment")]
        [InlineData("{'href':'MAIN.x#f'}", "query or fragment")]
        [InlineData("{'href':'ads://192.168.0.9/MAIN.x'}", "connects to")]
        [InlineData("{'href':'../192.168.0.2.1.1:852/MAIN.x'}", "connects to")]
        public void Forms_that_break_the_binding_are_rejected(string change, string reason)
        {
            JObject form = Form("MAIN.x", "adsv:INT");
            foreach (JProperty term in JObject.Parse(change).Properties())
            {
                if (term.Value.Type == JTokenType.Null)
                {
                    form.Remove(term.Name);
                }
                else
                {
                    form[term.Name] = term.Value;
                }
            }

            ThingDescription td = Thing(Base, ("x", new JObject { ["type"] = "number", ["forms"] = new JArray(form) }));

            ArgumentException error = Assert.Throws<ArgumentException>(() => CreateTags(td));
            Assert.Contains(reason, error.Message);
        }

        [Fact]
        public void A_readOnly_property_must_not_be_written()
        {
            JObject property = new() { ["type"] = "integer", ["readOnly"] = true, ["forms"] = new JArray(Form("MAIN.x", "adsv:INT")) };

            ArgumentException error = Assert.Throws<ArgumentException>(() => CreateTags(Thing(Base, ("x", property))));
            Assert.Contains("readOnly", error.Message);
        }

        [Fact]
        public void An_array_property_and_its_form_must_agree_on_the_element_count()
        {
            JObject form = Form("MAIN.x", "adsv:INT");
            form["adsv:elementCount"] = 4;
            JObject property = SpecProperty(form);
            property["maxItems"] = 3;
            Assert.Contains("minItems and maxItems", Assert.Throws<ArgumentException>(() => CreateTags(Thing(Base, ("x", property)))).Message);

            form.Remove("adsv:elementCount");
            property = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "integer" }, ["forms"] = new JArray(form) };
            Assert.Contains("needs adsv:elementCount", Assert.Throws<ArgumentException>(() => CreateTags(Thing(Base, ("x", property)))).Message);
        }

        [Fact]
        public void A_base_with_a_path_must_end_with_a_slash()
        {
            ThingDescription td = Thing("ads://192.168.0.2/192.168.0.2.1.1:851", ("x", SpecProperty(Form("MAIN.x", "adsv:INT"))));

            Assert.Contains("must end with '/'", Assert.Throws<ArgumentException>(() => CreateTags(td)).Message);
        }

        [Fact]
        public async Task Valid_forms_are_normalized_and_address_the_right_variable()
        {
            JObject explicitForm = Form("./", "adsv:INT");
            explicitForm["adsv:indexGroup"] = 0x4020;
            explicitForm["adsv:indexOffset"] = 4;
            JObject namedForm = Form("MAIN.y", "adsv:INT");
            namedForm["adsv:indexGroup"] = 0x4020;
            namedForm["adsv:indexOffset"] = 8;
            ThingDescription td = Thing(
                Base,
                ("encoded", SpecProperty(Form("./GVL.a%5B3%5D", "adsv:INT"))),
                ("absolute", SpecProperty(Form("ads://192.168.0.2/192.168.0.2.1.1:851/MAIN.x", "adsv:INT"))),
                ("explicit", SpecProperty(explicitForm)),
                ("named", SpecProperty(namedForm)),
                ("index", SpecProperty(Form("0xF020/0x10", "adsv:INT"))));
            Dictionary<string, AssetTag> tags = CreateTags(td);

            Assert.Equal("GVL.a%5B3%5D", FormOf(tags["encoded"]).Href);
            Assert.Equal("MAIN.x", FormOf(tags["absolute"]).Href);
            Assert.Equal("./", FormOf(tags["explicit"]).Href);
            Assert.Equal("MAIN.y", FormOf(tags["named"]).Href);
            Assert.Equal("0xF020/0x10", FormOf(tags["index"]).Href);

            FakeAdsDevice plc = new();
            plc.Symbols["GVL.a[3]"] = BitConverter.GetBytes((short)1);
            plc.Symbols["MAIN.x"] = BitConverter.GetBytes((short)2);
            plc.Memory[(0x4020, 4)] = BitConverter.GetBytes((short)3);
            plc.Memory[(0x4020, 8)] = BitConverter.GetBytes((short)4);
            plc.Memory[(0xF020, 16)] = BitConverter.GetBytes((short)5);
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            Assert.Equal((short)1, await asset.ReadAsync(tags["encoded"]));
            Assert.Equal((short)2, await asset.ReadAsync(tags["absolute"]));
            Assert.Equal((short)3, await asset.ReadAsync(tags["explicit"]));
            Assert.Equal((short)4, await asset.ReadAsync(tags["named"]));
            Assert.Equal((short)5, await asset.ReadAsync(tags["index"]));

            // the explicit terms address the variable, so the symbol named in the href is not resolved
            Assert.Equal(new[] { "GVL.a[3]", "MAIN.x" }, plc.HandleRequests);
        }

        [Fact]
        public async Task Index_group_addresses_and_bits_are_read_and_written_directly()
        {
            FakeAdsDevice plc = new();
            plc.Memory[(0x4020, 4)] = BitConverter.GetBytes((short)-12);
            plc.Memory[(0x4021, 35)] = [1];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag word = SpecTag(Form("0x4020/4", "adsv:INT"));
            AssetTag bit = SpecTag(Form("16417/35", "adsv:BOOL"));

            Assert.Equal((short)-12, await asset.ReadAsync(word));
            Assert.Equal(true, await asset.ReadAsync(bit));
            await asset.WriteAsync(word, 99);
            await asset.WriteAsync(bit, false);

            Assert.Equal(BitConverter.GetBytes((short)99), plc.Memory[(0x4020, 4)]);
            Assert.Equal(new byte[] { 0 }, plc.Memory[(0x4021, 35)]);
            Assert.Contains((0x4021u, 35u, 1u), plc.IndexReads);
            Assert.Empty(plc.HandleRequests);
        }

        public static TheoryData<string, long?, object, byte[], object> TypeCases => new()
        {
            { "adsv:BOOL", null, true, [1], true },
            { "adsv:BYTE", null, 200, [200], (byte)200 },
            { "adsv:WORD", null, 60000, [0x60, 0xEA], (ushort)60000 },
            { "adsv:DWORD", null, 4000000000L, BitConverter.GetBytes(4000000000u), 4000000000u },
            { "adsv:LWORD", null, ulong.MaxValue, BitConverter.GetBytes(ulong.MaxValue), ulong.MaxValue },
            { "adsv:SINT", null, -5, [0xFB], (sbyte)-5 },
            { "adsv:USINT", null, 255, [255], (byte)255 },
            { "adsv:INT", null, -300, BitConverter.GetBytes((short)-300), (short)-300 },
            { "adsv:UINT", null, 65535, [0xFF, 0xFF], (ushort)65535 },
            { "adsv:DINT", null, -70000, BitConverter.GetBytes(-70000), -70000 },
            { "adsv:UDINT", null, 4000000000L, BitConverter.GetBytes(4000000000u), 4000000000u },
            { "adsv:LINT", null, long.MinValue, BitConverter.GetBytes(long.MinValue), long.MinValue },
            { "adsv:ULINT", null, ulong.MaxValue, BitConverter.GetBytes(ulong.MaxValue), ulong.MaxValue },
            { "adsv:REAL", null, 1.5f, BitConverter.GetBytes(1.5f), 1.5f },
            { "adsv:LREAL", null, -2.25, BitConverter.GetBytes(-2.25), -2.25 },
            { "adsv:STRING", 5L, "h\u00e9llo", [0x68, 0xE9, 0x6C, 0x6C, 0x6F, 0], "h\u00e9llo" },
            { "adsv:STRING", null, "abc", [0x61, 0x62, 0x63, .. new byte[78]], "abc" },
            { "adsv:WSTRING", 3L, "a\u03b2c", [0x61, 0, 0xB2, 0x03, 0x63, 0, 0, 0], "a\u03b2c" },
            { "adsv:TIME", null, "PT1.5S", BitConverter.GetBytes(1500u), "PT1.5S" },
            { "adsv:TIME", null, 2000, BitConverter.GetBytes(2000u), "PT2S" },
            { "adsv:LTIME", null, "P1DT2H3M4.000000005S", BitConverter.GetBytes(93784000000005UL), "P1DT2H3M4.000000005S" },
            { "adsv:TOD", null, "13:45:30.250", BitConverter.GetBytes(49530250u), "13:45:30.250" },
            { "adsv:DATE", null, "2024-05-17", BitConverter.GetBytes(1715904000u), "2024-05-17" },
            { "adsv:DT", null, "2024-05-17T13:45:30", BitConverter.GetBytes(1715953530u), "2024-05-17T13:45:30" },
        };

        [Theory]
        [MemberData(nameof(TypeCases))]
        public async Task Every_binding_type_is_encoded_and_decoded(string type, long? length, object written, byte[] bytes, object read)
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.x"] = new byte[bytes.Length];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject form = Form("MAIN.x", type);
            if (length != null)
            {
                form["adsv:length"] = length;
            }

            AssetTag tag = SpecTag(form);
            await asset.WriteAsync(tag, written);

            Assert.Equal(bytes, plc.Symbols["MAIN.x"]);
            object value = await asset.ReadAsync(tag);
            Assert.IsType(read.GetType(), value);
            Assert.Equal(read, value);
        }

        [Theory]
        [InlineData("adsv:USINT", 0, 256, typeof(OverflowException))]
        [InlineData("adsv:SINT", 0, -129, typeof(OverflowException))]
        [InlineData("adsv:UINT", 0, -1, typeof(OverflowException))]
        [InlineData("adsv:UDINT", 0, -1, typeof(OverflowException))]
        [InlineData("adsv:TIME", 0, "-PT1S", typeof(OverflowException))]
        [InlineData("adsv:TIME", 0, "soon", typeof(FormatException))]
        [InlineData("adsv:TOD", 0, "24:00:00", typeof(OverflowException))]
        [InlineData("adsv:DATE", 0, "1969-12-31", typeof(OverflowException))]
        [InlineData("adsv:STRING", 3, "abcd", typeof(ArgumentException))]
        [InlineData("adsv:STRING", 0, "\u03b2", typeof(ArgumentException))]
        [InlineData("adsv:WSTRING", 2, "abc", typeof(ArgumentException))]
        [InlineData("adsv:BOOL", 0, "maybe", typeof(FormatException))]
        public async Task Values_a_type_cannot_hold_never_reach_the_device(string type, int length, object value, Type expected)
        {
            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject form = Form("MAIN.x", type);
            if (length > 0)
            {
                form["adsv:length"] = length;
            }

            Exception error = await Assert.ThrowsAnyAsync<Exception>(() => asset.WriteAsync(SpecTag(form), value));

            Assert.IsType(expected, error);
            Assert.Empty(plc.HandleRequests);
        }

        [Fact]
        public async Task Scale_and_offset_convert_numeric_values()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.temp"] = BitConverter.GetBytes((short)615);
            plc.Symbols["MAIN.levels"] = new byte[4];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject form = Form("MAIN.temp", "adsv:INT");
            form["adsv:scale"] = 0.1;
            form["adsv:offset"] = -40;
            AssetTag tag = SpecTag(form);

            Assert.Equal(21.5, Assert.IsType<double>(await asset.ReadAsync(tag)), 9);

            await asset.WriteAsync(tag, 22.0);
            Assert.Equal(BitConverter.GetBytes((short)620), plc.Symbols["MAIN.temp"]);

            // values beyond the range of the type are clamped to it
            await asset.WriteAsync(tag, 1e9);
            Assert.Equal(BitConverter.GetBytes(short.MaxValue), plc.Symbols["MAIN.temp"]);
            await asset.WriteAsync(tag, -1e9);
            Assert.Equal(BitConverter.GetBytes(short.MinValue), plc.Symbols["MAIN.temp"]);

            JObject arrayForm = Form("MAIN.levels", "adsv:UINT");
            arrayForm["adsv:elementCount"] = 2;
            arrayForm["adsv:scale"] = 0.5;
            AssetTag arrayTag = SpecTag(arrayForm);

            await asset.WriteAsync(arrayTag, new[] { 1.0, 2.5 });
            Assert.Equal(new byte[] { 2, 0, 5, 0 }, plc.Symbols["MAIN.levels"]);
            Assert.Equal(new[] { 1.0, 2.5 }, Assert.IsType<double[]>(await asset.ReadAsync(arrayTag)));
        }

        [Fact]
        public async Task A_device_that_does_not_answer_times_out()
        {
            FakeAdsDevice plc = new();
            plc.Memory[(0x4020, 0)] = new byte[2];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject form = Form("0x4020/0", "adsv:INT");
            form["adsv:timeout"] = 100;
            AssetTag tag = SpecTag(form);

            plc.Silent = true;
            await Assert.ThrowsAsync<TimeoutException>(() => asset.ReadAsync(tag));
            await Assert.ThrowsAsync<TimeoutException>(() => asset.WriteAsync(tag, 1));

            // the default timeout, so that a slow test runner cannot time out the read once the device answers again
            plc.Silent = false;
            Assert.Equal((short)0, await asset.ReadAsync(SpecTag(Form("0x4020/0", "adsv:INT"))));
        }

        [Fact]
        public async Task A_write_only_form_reports_the_value_last_written()
        {
            FakeAdsDevice plc = new();
            plc.Memory[(0x4020, 0)] = BitConverter.GetBytes(5);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject form = Form("0x4020/0", "adsv:DINT");
            form["op"] = "writeproperty";
            AssetTag tag = SpecTag(form);

            // before the first write the device is read
            Assert.Equal(5, await asset.ReadAsync(tag));

            await asset.WriteAsync(tag, 9);
            plc.Memory[(0x4020, 0)] = BitConverter.GetBytes(11);
            int reads = plc.IndexReads.Count;

            Assert.Equal(9, await asset.ReadAsync(tag));
            Assert.Equal(reads, plc.IndexReads.Count);
        }

        [Fact]
        public async Task Observe_with_device_notifications_follows_the_values_the_device_pushes()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.temp"] = BitConverter.GetBytes(1.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject form = Form("MAIN.temp", "adsv:REAL");
            form["op"] = new JArray("observeproperty", "unobserveproperty");
            form["adsv:service"] = "AddDeviceNotification";
            form["adsv:transmissionMode"] = "cyclic";
            form["adsv:cycleTime"] = 100;
            form["adsv:maxDelay"] = 50;
            AssetTag tag = SpecTag(form);

            // the first read adds the notification and reads the current value once
            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            FakeAdsDevice.Subscription subscription = Assert.Single(plc.Notifications.Values);
            Assert.Equal(0xF005u, subscription.IndexGroup);
            Assert.Equal("MAIN.temp", plc.ActiveHandles[subscription.IndexOffset]);

            // ADS counts the cycle time and the maximum delay in 100 ns
            Assert.Equal((4u, 3u, 500000u, 1000000u), (subscription.Length, subscription.Mode, subscription.MaxDelay, subscription.CycleTime));

            plc.Push(subscription.Handle, BitConverter.GetBytes(7.25f));
            Assert.Equal(7.25f, await WaitForAsync(() => asset.ReadAsync(tag), 7.25f));
            plc.Push(subscription.Handle, BitConverter.GetBytes(8.5f));
            Assert.Equal(8.5f, await WaitForAsync(() => asset.ReadAsync(tag), 8.5f));
            Assert.Single(plc.Notifications);

            await asset.UnobserveAsync(tag);

            Assert.Empty(plc.Notifications);
            Assert.Equal(subscription.Handle, Assert.Single(plc.DeletedNotifications));
        }

        [Fact]
        public async Task Disconnect_deletes_the_device_notifications()
        {
            FakeAdsDevice plc = new();
            plc.Memory[(0xF020, 0)] = new byte[2];
            BeckhoffAsset asset = await ConnectAsync(plc);
            JObject form = Form("0xF020/0", "adsv:WORD");
            form["op"] = "observeproperty";
            form["adsv:service"] = "AddDeviceNotification";

            Assert.Equal((ushort)0, await asset.ReadAsync(SpecTag(form)));
            FakeAdsDevice.Subscription subscription = Assert.Single(plc.Notifications.Values);
            Assert.Equal((0xF020u, 0u, 2u, 4u, 0u, 0u), (subscription.IndexGroup, subscription.IndexOffset, subscription.Length, subscription.Mode, subscription.MaxDelay, subscription.CycleTime));

            await asset.DisconnectAsync();

            Assert.Empty(plc.Notifications);
            Assert.False(plc.Connected);
        }

        [Fact]
        public async Task ReadMany_gets_handles_and_values_of_many_variables_with_one_sum_command_each()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes(1);
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(2);
            plc.Symbols["MAIN.c"] = BitConverter.GetBytes(3.5f);
            plc.Memory[(0xF020, 0)] = BitConverter.GetBytes((ushort)9);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag[] tags = [Tag("MAIN.a?4", "Integer"), Tag("MAIN.b?4", "Integer"), Tag("MAIN.c?4", "Float"), SpecTag(Form("0xF020/0", "adsv:WORD"))];

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

            Assert.Equal([1, 2, 3.5f, (ushort)9], results.Select(r => r.Value));
            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal([(0xF082u, 3u), (0xF080u, 4u)], plc.SumRequests);
            Assert.Equal(3, plc.HandleRequests.Count);

            // the handles are kept, so the next poll is a single request
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(20);
            int requests = plc.Requests.Count;
            results = await asset.ReadManyAsync(tags);

            Assert.Equal([1, 20, 3.5f, (ushort)9], results.Select(r => r.Value));
            Assert.Equal(requests + 1, plc.Requests.Count);
            Assert.Equal((0xF080u, 4u), plc.SumRequests.Last());
        }

        [Fact]
        public async Task ReadMany_fails_only_the_variables_the_device_does_not_know()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes(1);
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(2);
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync([Tag("MAIN.a?4", "Integer"), Tag("MAIN.missing?4", "Integer"), Tag("MAIN.b?4", "Integer"), Tag("?4", "Integer")]);

            Assert.Equal(1, results[0].Value);
            Assert.Equal(AdsError.SymbolNotFound, Assert.IsType<AdsException>(results[1].Error).ErrorCode);
            Assert.Equal(2, results[2].Value);
            Assert.IsAssignableFrom<ArgumentException>(results[3].Error);
        }

        [Fact]
        public async Task ReadMany_gets_fresh_handles_after_a_program_download()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes(1);
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(2);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag[] tags = [Tag("MAIN.a?4", "Integer"), Tag("MAIN.b?4", "Integer")];
            await asset.ReadManyAsync(tags);
            List<uint> staleHandles = [.. plc.ActiveHandles.Keys];

            plc.DownloadProgram();
            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

            Assert.Equal([1, 2], results.Select(r => r.Value));
            Assert.All(staleHandles, h => Assert.Contains(h, plc.ReleasedHandles));
            Assert.Equal(4, plc.HandleRequests.Count);
            Assert.Equal(2, plc.ActiveHandles.Count);
        }

        [Fact]
        public async Task WriteMany_writes_many_variables_with_one_sum_command()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = new byte[4];
            plc.Symbols["MAIN.b"] = new byte[4];
            plc.Memory[(0xF020, 0)] = new byte[2];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag a = Tag("MAIN.a?4", "Integer");
            AssetTag b = Tag("MAIN.b?4", "Integer");
            AssetTag word = SpecTag(Form("0xF020/0", "adsv:WORD"));

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync([a, b, word], [5, 6, 7]);

            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal((5, 6, (ushort)7), (BitConverter.ToInt32(plc.Symbols["MAIN.a"]), BitConverter.ToInt32(plc.Symbols["MAIN.b"]), BitConverter.ToUInt16(plc.Memory[(0xF020, 0)])));
            Assert.Equal([(0xF082u, 2u), (0xF081u, 3u)], plc.SumRequests);

            // a variable the device does not know, or a value the variable cannot hold, fails alone
            results = await asset.WriteManyAsync([a, Tag("MAIN.missing?4", "Integer"), b], [8, 1, "not a number"]);

            Assert.True(results[0].IsSuccess);
            Assert.Equal(AdsError.SymbolNotFound, Assert.IsType<AdsException>(results[1].Error).ErrorCode);
            Assert.False(results[2].IsSuccess);
            Assert.Equal((8, 6), (BitConverter.ToInt32(plc.Symbols["MAIN.a"]), BitConverter.ToInt32(plc.Symbols["MAIN.b"])));
        }

        [Fact]
        public async Task Disconnect_releases_all_symbol_handles_with_one_sum_command()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = new byte[4];
            plc.Symbols["MAIN.b"] = new byte[4];
            plc.Symbols["MAIN.c"] = new byte[4];
            BeckhoffAsset asset = await ConnectAsync(plc);
            await asset.ReadManyAsync([Tag("MAIN.a?4", "Integer"), Tag("MAIN.b?4", "Integer"), Tag("MAIN.c?4", "Integer")]);

            await asset.DisconnectAsync();

            Assert.Equal((0xF081u, 3u), plc.SumRequests.Last());
            Assert.Empty(plc.ActiveHandles);
            Assert.Equal(3, plc.ReleasedHandles.Count);
        }

        [Fact]
        public async Task Devices_without_sum_commands_are_read_and_written_one_variable_at_a_time()
        {
            FakeAdsDevice plc = new() { SumCommandsSupported = false };
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes(1);
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(2);
            plc.Symbols["MAIN.c"] = BitConverter.GetBytes(3);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag[] tags = [Tag("MAIN.a?4", "Integer"), Tag("MAIN.b?4", "Integer")];

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);
            IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync(tags, [10, 20]);
            object c = await asset.ReadAsync(Tag("MAIN.c?4", "Integer"));

            Assert.Equal([1, 2], results.Select(r => r.Value));
            Assert.All(written, r => Assert.True(r.IsSuccess));
            Assert.Equal((10, 20, 3), (BitConverter.ToInt32(plc.Symbols["MAIN.a"]), BitConverter.ToInt32(plc.Symbols["MAIN.b"]), c));

            // the device refused the first sum command, so the asset sends no more
            Assert.Single(plc.Requests, r => r.Group is >= 0xF080 and <= 0xF082);
        }

        [Fact]
        public async Task Concurrent_reads_share_sum_reads()
        {
            FakeAdsDevice plc = new();
            AssetTag[] tags = new AssetTag[10];
            for (int i = 0; i < tags.Length; i++)
            {
                plc.Symbols[$"MAIN.v{i}"] = BitConverter.GetBytes(i);
                tags[i] = Tag($"MAIN.v{i}?4", "Integer");
            }

            await using BeckhoffAsset asset = await ConnectAsync(plc);

            // hold the answers until every read is queued, so the reads cannot finish one by one
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            plc.ResponseGate = release.Task;
            Task<object>[] reads = tags.Select(t => asset.ReadAsync(t)).ToArray();
            release.SetResult();
            object[] values = await Task.WhenAll(reads);

            Assert.Equal(Enumerable.Range(0, 10).Cast<object>(), values);
            int requests = plc.Requests.Count(r => ((r.Command == 2) && (r.Group == 0xF005)) || ((r.Command == 9) && (r.Group == 0xF080)));

            // the first read goes out alone, the nine queued behind it share one sum read
            Assert.InRange(requests, 1, 2);
        }

        [Fact]
        public async Task Notifications_beyond_the_limit_of_the_asset_are_polled()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes(1.5f);
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(2.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            asset.MaxDeviceNotifications = 1;
            AssetTag a = NotifiedTag("MAIN.a");
            AssetTag b = NotifiedTag("MAIN.b");

            Assert.Equal(1.5f, await asset.ReadAsync(a));
            Assert.Equal(2.5f, await asset.ReadAsync(b));
            Assert.Single(plc.Notifications);

            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(3.5f);
            Assert.Equal(3.5f, await asset.ReadAsync(b));
            Assert.Equal([1.5f, 3.5f], (await asset.ReadManyAsync([a, b])).Select(r => r.Value));
        }

        [Fact]
        public async Task Notifications_the_device_refuses_are_polled()
        {
            FakeAdsDevice plc = new() { MaxNotifications = 1 };
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes(1.5f);
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(2.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag a = NotifiedTag("MAIN.a");
            AssetTag b = NotifiedTag("MAIN.b");

            Assert.Equal(1.5f, await asset.ReadAsync(a));
            Assert.Equal(2.5f, await asset.ReadAsync(b));
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes(3.5f);

            Assert.Equal(3.5f, await asset.ReadAsync(b));
            Assert.Single(plc.Notifications);
            Assert.Equal(2, plc.Requests.Count(r => r.Command == 6));
        }

        [Fact]
        public async Task Notifications_are_registered_anew_after_a_program_download()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.temp"] = BitConverter.GetBytes(1.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            asset.SymbolVersionCheckInterval = TimeSpan.Zero;
            AssetTag tag = NotifiedTag("MAIN.temp");

            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            FakeAdsDevice.Subscription first = Assert.Single(plc.Notifications.Values);
            plc.Push(first.Handle, BitConverter.GetBytes(7.25f));
            Assert.Equal(7.25f, await WaitForAsync(() => asset.ReadAsync(tag), 7.25f));

            // the new program ends the notification and invalidates the handle it was added on
            plc.DownloadProgram();
            plc.Symbols["MAIN.temp"] = BitConverter.GetBytes(9.5f);

            Assert.Equal(9.5f, await asset.ReadAsync(tag));
            FakeAdsDevice.Subscription second = Assert.Single(plc.Notifications.Values);
            Assert.NotEqual(first.Handle, second.Handle);
            Assert.Equal("MAIN.temp", plc.ActiveHandles[second.IndexOffset]);
            Assert.Contains(first.Handle, plc.DeletedNotifications);

            plc.Push(second.Handle, BitConverter.GetBytes(11.0f));
            Assert.Equal(11.0f, await WaitForAsync(() => asset.ReadAsync(tag), 11.0f));
        }

        [Fact]
        public async Task Notified_reads_notice_a_device_that_stopped_answering()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.temp"] = BitConverter.GetBytes(1.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            asset.SymbolVersionCheckInterval = TimeSpan.Zero;
            JObject form = NotifiedForm("MAIN.temp");
            form["adsv:timeout"] = 200;
            AssetTag tag = SpecTag(form);
            Assert.Equal(1.5f, await asset.ReadAsync(tag));

            plc.Silent = true;

            await Assert.ThrowsAsync<TimeoutException>(() => asset.ReadAsync(tag));
        }

        private static JObject NotifiedForm(string symbol)
        {
            JObject form = Form(symbol, "adsv:REAL");
            form["op"] = "observeproperty";
            form["adsv:service"] = "AddDeviceNotification";
            return form;
        }

        private static AssetTag NotifiedTag(string symbol) => SpecTag(NotifiedForm(symbol));

        [Theory]
        [InlineData("REAL", 4, TypeEnum.Number, "adsv:REAL", null)]
        [InlineData("LREAL", 8, TypeEnum.Number, "adsv:LREAL", null)]
        [InlineData("BOOL", 1, TypeEnum.Boolean, "adsv:BOOL", null)]
        [InlineData("BYTE", 1, TypeEnum.Integer, "adsv:BYTE", null)]
        [InlineData("INT", 2, TypeEnum.Integer, "adsv:INT", null)]
        [InlineData("uint", 2, TypeEnum.Integer, "adsv:UINT", null)]
        [InlineData("WORD", 2, TypeEnum.Integer, "adsv:WORD", null)]
        [InlineData("DINT", 4, TypeEnum.Integer, "adsv:DINT", null)]
        [InlineData("UDINT", 4, TypeEnum.Integer, "adsv:UDINT", null)]
        [InlineData("DWORD", 4, TypeEnum.Integer, "adsv:DWORD", null)]
        [InlineData("OTCID", 4, TypeEnum.Integer, "adsv:UDINT", null)]
        [InlineData("LINT", 8, TypeEnum.Integer, "adsv:LINT", null)]
        [InlineData("ULINT", 8, TypeEnum.Integer, "adsv:ULINT", null)]
        [InlineData("STRING", 81, TypeEnum.String, "adsv:STRING", null)]
        [InlineData("STRING(20)", 21, TypeEnum.String, "adsv:STRING", 20L)]
        [InlineData("WSTRING(10)", 22, TypeEnum.String, "adsv:WSTRING", 10L)]
        [InlineData("TIME", 4, TypeEnum.String, "adsv:TIME", null)]
        [InlineData("LTIME", 8, TypeEnum.String, "adsv:LTIME", null)]
        [InlineData("TIME_OF_DAY", 4, TypeEnum.String, "adsv:TOD", null)]
        [InlineData("DATE", 4, TypeEnum.String, "adsv:DATE", null)]
        [InlineData("DATE_AND_TIME", 4, TypeEnum.String, "adsv:DT", null)]
        public void Scalar_TwinCAT_types_are_mapped(string typeName, long size, TypeEnum propertyType, string adsType, long? length)
        {
            Assert.True(AdsTypeMapping.TryCreateProperty("MAIN.x", typeName, size, out Property property));

            AdsForm form = Assert.IsType<AdsForm>(Assert.Single(property.Forms));
            Assert.Equal(propertyType, property.Type);
            Assert.Equal(adsType, form.Type);
            Assert.Equal(length, form.Length);
            Assert.Equal("MAIN.x", form.Href);
            Assert.Equal(AdsForm.OctetStream, form.ContentType);
            Assert.Equal(new[] { "readproperty", "observeproperty" }, form.Op);
            Assert.Null(form.Validate());
            Assert.True(property.ReadOnly);
            Assert.True(property.Observable);
            Assert.Equal(AdsTypeMapping.BuiltInMapToType(form.DataType.Value), property.OpcUaType);
        }

        [Theory]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.BOOL, 1)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.SINT, 2)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.BYTE, 3)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.USINT, 3)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.INT, 4)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.WORD, 5)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.UINT, 5)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.DINT, 6)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.DWORD, 7)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.UDINT, 7)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.LINT, 8)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.LWORD, 9)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.ULINT, 9)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.REAL, 10)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.LREAL, 11)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.STRING, 12)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.WSTRING, 12)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.TIME, 12)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.LTIME, 12)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.TOD, 12)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.DATE, 12)]
        [InlineData(Opc.Ua.Edge.Translator.Models.AdsDataType.DT, 12)]
        public void Elementary_types_map_to_the_built_in_DataType_of_their_value(Opc.Ua.Edge.Translator.Models.AdsDataType type, int dataTypeId)
        {
            Assert.Equal("nsu=http://opcfoundation.org/UA/;i=" + dataTypeId, AdsTypeMapping.BuiltInMapToType(type));
        }
        [InlineData("LREAL", 4)]
        [InlineData("INT", 8)]
        [InlineData("INT", 4)]
        [InlineData("WORD", 4)]
        [InlineData("DINT", 2)]
        [InlineData("OTCID", 2)]
        [InlineData("BOOL", 4)]
        [InlineData("BIT", 1)]
        [InlineData("STRING(20)", 20)]
        [InlineData("ST_Motor", 12)]
        [InlineData("POINTER TO INT", 8)]
        [InlineData("STRINGS", 8)]
        [InlineData("REAL", 0)]
        [InlineData("", 4)]
        [InlineData(null, 4)]
        public void Other_TwinCAT_types_are_not_mapped(string typeName, long size)
        {
            Assert.False(AdsTypeMapping.TryCreateProperty("MAIN.x", typeName, size, out Property property));
            Assert.Null(property);
        }

        [Theory]
        [InlineData("")]
        [InlineData("1MAIN.x")]
        [InlineData("MAIN..x")]
        [InlineData("MAIN.x y")]
        public void Symbols_whose_name_the_binding_cannot_address_are_not_mapped(string name)
        {
            Assert.False(AdsTypeMapping.TryCreateProperty(name, "INT", 2, out _));
        }

        [Fact]
        public async Task Arrays_are_read_and_written_as_a_whole()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.reals"] = new byte[12];
            plc.Symbols["MAIN.ints"] = new byte[8];
            plc.Symbols["MAIN.dints"] = new byte[8];
            plc.Symbols["MAIN.flags"] = new byte[3];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            ThingDescription td = Thing(
                LegacyBase,
                ("reals", ArrayProperty("MAIN.reals?12", "xsd:float", "number", 3)),
                ("ints", ArrayProperty("MAIN.ints?8", "xsd:integer", "integer", 4)),
                ("dints", ArrayProperty("MAIN.dints?8", "xsd:integer", "integer", 2)),
                ("flags", ArrayProperty("MAIN.flags?3", "xsd:boolean", "boolean", 3)));
            Dictionary<string, AssetTag> tags = CreateTags(td);

            // OPC UA clients write arrays of the variable's element type or a neighbouring one
            await asset.WriteAsync(tags["reals"], new double[] { 1.5, -2.25, 3 });
            await asset.WriteAsync(tags["ints"], new[] { -1, 2, 32767, -32768 });
            await asset.WriteAsync(tags["dints"], new short[] { -7, 7 });
            await asset.WriteAsync(tags["flags"], new[] { true, false, true });

            Assert.Equal(new[] { 1.5f, -2.25f, 3f }.SelectMany(f => BitConverter.GetBytes(f)), plc.Symbols["MAIN.reals"]);
            Assert.Equal(new short[] { -1, 2, 32767, -32768 }.SelectMany(s => BitConverter.GetBytes(s)), plc.Symbols["MAIN.ints"]);
            Assert.Equal(new[] { -7, 7 }.SelectMany(i => BitConverter.GetBytes(i)), plc.Symbols["MAIN.dints"]);
            Assert.Equal(new byte[] { 1, 0, 1 }, plc.Symbols["MAIN.flags"]);

            Assert.Equal(new[] { 1.5f, -2.25f, 3f }, await asset.ReadAsync(tags["reals"]));
            Assert.Equal(new short[] { -1, 2, 32767, -32768 }, await asset.ReadAsync(tags["ints"]));
            Assert.Equal(new[] { -7, 7 }, await asset.ReadAsync(tags["dints"]));
            Assert.Equal(new[] { true, false, true }, await asset.ReadAsync(tags["flags"]));

            // a TwinCAT BOOL array element is true for any non-zero byte
            plc.Symbols["MAIN.flags"] = [0, 2, 0xFF];
            Assert.Equal(new[] { false, true, true }, await asset.ReadAsync(tags["flags"]));
        }

        [Fact]
        public async Task Arrays_of_every_element_size_are_transferred_as_a_whole()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.bytes"] = [1, 2, 255];
            plc.Symbols["MAIN.lreals"] = new byte[16];
            plc.Symbols["MAIN.times"] = new byte[8];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject bytes = Form("MAIN.bytes", "adsv:BYTE");
            bytes["adsv:elementCount"] = 3;
            JObject lreals = Form("MAIN.lreals", "adsv:LREAL");
            lreals["adsv:elementCount"] = 2;
            JObject times = Form("MAIN.times", "adsv:TIME");
            times["adsv:elementCount"] = 2;

            // a byte array would become an OPC UA ByteString, so BYTE elements are widened
            Assert.Equal(new ushort[] { 1, 2, 255 }, await asset.ReadAsync(SpecTag(bytes)));

            await asset.WriteAsync(SpecTag(lreals), new[] { 1.5, -2.5 });
            Assert.Equal(new[] { 1.5, -2.5 }, await asset.ReadAsync(SpecTag(lreals)));

            await asset.WriteAsync(SpecTag(times), new[] { "PT1S", "PT0.5S" });
            Assert.Equal(new[] { 1000, 500 }.SelectMany(i => BitConverter.GetBytes(i)), plc.Symbols["MAIN.times"]);
            Assert.Equal(new[] { "PT1S", "PT0.5S" }, await asset.ReadAsync(SpecTag(times)));
        }

        [Fact]
        public async Task An_array_write_must_supply_every_element()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.ints"] = new byte[8];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = CreateTags(Thing(LegacyBase, ("ints", ArrayProperty("MAIN.ints?8", "xsd:integer", "integer", 4))))["ints"];

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new[] { 1, 2, 3 }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new[] { 1, 2, 3, 4, 5 }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, 1));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, "1,2,3,4"));
            await Assert.ThrowsAsync<OverflowException>(() => asset.WriteAsync(tag, new[] { 1, 2, 3, 40000 }));

            Assert.Equal(new byte[8], plc.Symbols["MAIN.ints"]);
            Assert.Empty(plc.HandleRequests);
        }

        [Theory]
        [InlineData("MAIN.reals?12", "xsd:float", "number", null, 3, "adsv:REAL")]
        [InlineData("MAIN.flags?5", "xsd:boolean", "boolean", null, 5, "adsv:BOOL")]
        [InlineData("MAIN.ints?8", "xsd:integer", "integer", 4, 4, "adsv:INT")]
        [InlineData("MAIN.ints?8", "xsd:integer", "integer", 2, 2, "adsv:DINT")]
        public void A_legacy_array_property_gets_an_element_count(string href, string formType, string itemType, int? count, long expectedCount, string expectedType)
        {
            ThingDescription td = Thing(LegacyBase, ("array", ArrayProperty(href, formType, itemType, count)));

            AdsForm form = FormOf(CreateTags(td)["array"]);

            Assert.Equal(expectedCount, form.ElementCount);
            Assert.Equal(expectedType, form.Type);
            Assert.Equal(href.Split('?')[0], form.Href);
        }

        [Theory]
        [InlineData("MAIN.reals", "xsd:float", "number", 3)]
        [InlineData("MAIN.reals?10", "xsd:float", "number", 3)]
        [InlineData("MAIN.reals?24", "xsd:float", "number", 3)]
        [InlineData("MAIN.ints?8", "xsd:integer", "integer", null)]
        [InlineData("MAIN.ints?24", "xsd:integer", "integer", 4)]
        [InlineData("MAIN.flags?6", "xsd:boolean", "boolean", 3)]
        [InlineData("MAIN.reals?12", "xsd:float", "number", 0)]
        public void An_array_property_the_driver_cannot_serve_is_rejected_on_onboarding(string href, string formType, string itemType, int? count)
        {
            ThingDescription td = Thing(LegacyBase, ("array", ArrayProperty(href, formType, itemType, count)));

            Assert.Throws<ArgumentException>(() => CreateTags(td));
        }

        [Fact]
        public void An_array_needs_a_fixed_size()
        {
            JObject property = ArrayProperty("MAIN.reals?12", "xsd:float", "number", 3);
            property["minItems"] = 1;

            Assert.Throws<ArgumentException>(() => CreateTags(Thing(LegacyBase, ("array", property))));
        }

        [Fact]
        public void An_array_of_strings_is_not_supported()
        {
            ThingDescription td = Thing(LegacyBase, ("names", ArrayProperty("MAIN.names?84", "xsd:string", "string", 4)));

            Assert.ThrowsAny<Exception>(() => CreateTags(td));
        }

        [Fact]
        public void Forms_with_the_same_href_are_checked_against_their_own_property()
        {
            JObject array = Form("MAIN.reals", "adsv:REAL");
            array["adsv:elementCount"] = 3;
            ThingDescription td = Thing(
                Base,
                ("first", SpecProperty(array)),
                ("firstElement", SpecProperty(Form("MAIN.reals", "adsv:REAL"))));
            BeckhoffProtocolDriver driver = new();

            // the server names variables "assetId:property", the WoT binding by the plain property name
            AssetTag scalar = driver.CreateTag(td, td.Properties["firstElement"].Forms[0], "plc", 1, "plc:firstElement", null, null);
            AssetTag whole = driver.CreateTag(td, td.Properties["first"].Forms[0], "plc", 1, "first", null, null);

            Assert.Null(FormOf(scalar).ElementCount);
            Assert.Equal(3L, FormOf(whole).ElementCount);
            Assert.Throws<ArgumentException>(() => driver.CreateTag(td, td.Properties["first"].Forms[0], "plc", 1, "plc:firstElement", null, null));
        }

        [Theory]
        [InlineData("ARRAY [0..9] OF INT", 20, TypeEnum.Integer, "adsv:INT", 10)]
        [InlineData("array[1..3] of real", 12, TypeEnum.Number, "adsv:REAL", 3)]
        [InlineData("ARRAY [-2..2] OF BOOL", 5, TypeEnum.Boolean, "adsv:BOOL", 5)]
        [InlineData("ARRAY [0..1] OF DINT", 8, TypeEnum.Integer, "adsv:DINT", 2)]
        [InlineData("ARRAY [ 0 .. 0 ] OF UDINT", 4, TypeEnum.Integer, "adsv:UDINT", 1)]
        [InlineData("ARRAY [0..1] OF LREAL", 16, TypeEnum.Number, "adsv:LREAL", 2)]
        [InlineData("ARRAY [0..2] OF TIME", 12, TypeEnum.String, "adsv:TIME", 3)]
        public void One_dimensional_arrays_of_scalars_are_mapped(string typeName, long size, TypeEnum itemType, string adsType, int count)
        {
            Assert.True(AdsTypeMapping.TryCreateProperty("MAIN.x", typeName, size, out Property property));

            AdsForm form = Assert.IsType<AdsForm>(Assert.Single(property.Forms));
            Assert.Equal(TypeEnum.Array, property.Type);
            Assert.Equal(itemType, property.Items.Type);
            Assert.Equal(count, property.MinItems);
            Assert.Equal(count, property.MaxItems);
            Assert.Equal(adsType, form.Type);
            Assert.Equal(count, form.ElementCount);
            Assert.Equal("MAIN.x", form.Href);
            Assert.Null(form.Validate());
            Assert.Null(property.OpcUaType);
        }

        [Theory]
        [InlineData("ARRAY [0..1, 0..2] OF REAL", 24)]
        [InlineData("ARRAY [0..1] OF ARRAY [0..2] OF INT", 12)]
        [InlineData("ARRAY [0..3] OF STRING(20)", 84)]
        [InlineData("ARRAY [0..1] OF ST_Motor", 24)]
        [InlineData("ARRAY [0..9] OF INT", 40)]
        [InlineData("ARRAY [0..2] OF INT", 7)]
        [InlineData("ARRAY [0..1] OF INT", 8)]
        [InlineData("ARRAY [5..1] OF INT", 10)]
        [InlineData("ARRAY [0..9] OF", 20)]
        public void Other_arrays_are_not_mapped(string typeName, long size)
        {
            Assert.False(AdsTypeMapping.TryCreateProperty("MAIN.x", typeName, size, out Property property));
            Assert.Null(property);
        }

        [Fact]
        public void A_TMC_array_is_mapped_from_its_element_type_and_count()
        {
            Assert.True(AdsTypeMapping.TryCreateArrayProperty("MAIN.x", "INT", 10, 20, out Property property));
            Assert.Equal((TypeEnum.Array, TypeEnum.Integer, 10), (property.Type, property.Items.Type, property.MaxItems));
            Assert.Equal((-32768L, 32767L), (property.Items.Minimum, property.Items.Maximum));

            Assert.False(AdsTypeMapping.TryCreateArrayProperty("MAIN.x", "INT", 0, 20, out _));
            Assert.False(AdsTypeMapping.TryCreateArrayProperty("MAIN.x", "STRING(9)", 2, 20, out _));
            Assert.False(AdsTypeMapping.TryCreateArrayProperty("", "INT", 10, 20, out _));
        }

        private static string FindRepositoryFile(string relativePath)
        {
            for (DirectoryInfo dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException(relativePath);
        }

        private static async Task<object> WaitForAsync(Func<Task<object>> read, object expected)
        {
            object value = null;
            for (int i = 0; i < 200; i++)
            {
                value = await read();
                if (Equals(value, expected))
                {
                    break;
                }

                await Task.Delay(10);
            }

            return value;
        }

        internal static ThingDescription Thing(string baseUri, params (string Name, JObject Property)[] properties)
        {
            JObject props = new();
            foreach ((string name, JObject property) in properties)
            {
                props[name] = property;
            }

            JObject td = new()
            {
                ["name"] = "plc",
                ["base"] = baseUri,
                ["properties"] = props
            };

            return JsonConvert.DeserializeObject<ThingDescription>(td.ToString());
        }

        private static JObject Form(string href, string type) => new()
        {
            ["href"] = href,
            ["op"] = new JArray("readproperty", "writeproperty"),
            ["contentType"] = AdsForm.OctetStream,
            ["adsv:type"] = type
        };

        /// <summary>A property for a binding form: an array of fixed size when the form has an element count.</summary>
        private static JObject SpecProperty(JObject form)
        {
            JObject property = new() { ["type"] = "number", ["forms"] = new JArray(form) };
            if (form["adsv:elementCount"] is JValue count)
            {
                property["type"] = "array";
                property["items"] = new JObject { ["type"] = "number" };
                property["minItems"] = count.DeepClone();
                property["maxItems"] = count.DeepClone();
            }

            return property;
        }

        private static AssetTag SpecTag(JObject form)
        {
            return CreateTags(Thing(Base, ("x", SpecProperty(form))))["x"];
        }

        private static JObject ScalarProperty(string href, string formType, string type) => new()
        {
            ["type"] = type,
            ["forms"] = new JArray(new JObject
            {
                ["href"] = href,
                ["op"] = new JArray("readproperty", "writeproperty"),
                ["type"] = formType,
                ["pollingTime"] = 1000
            })
        };

        private static JObject ArrayProperty(string href, string formType, string itemType, int? count)
        {
            JObject property = ScalarProperty(href, formType, "array");
            property["items"] = new JObject { ["type"] = itemType };
            if (count != null)
            {
                property["minItems"] = count;
                property["maxItems"] = count;
            }

            return property;
        }

        internal static Dictionary<string, AssetTag> CreateTags(ThingDescription td)
        {
            BeckhoffProtocolDriver driver = new();
            return td.Properties.ToDictionary(
                p => p.Key,
                p => driver.CreateTag(td, Assert.Single(p.Value.Forms), td.Name, 1, td.Name + ":" + p.Key, null, null));
        }

        internal static AdsForm FormOf(AssetTag tag)
        {
            return JsonConvert.DeserializeObject<AdsForm>(tag.Address);
        }

        private static (string Href, string Type, string TagType) Describe(AssetTag tag)
        {
            AdsForm form = FormOf(tag);
            return (form.Href, form.Type, tag.Type);
        }

        private static AssetTag Tag(string href, string type) => new()
        {
            Name = "tag",
            Address = href,
            Type = type
        };

        internal static async Task<BeckhoffAsset> ConnectAsync(FakeAdsDevice plc)
        {
            AdsClient client = new("10.0.0.1.1.1", plc, "10.0.0.2.1.1", 851);
            await client.Ams.ConnectAsync();
            return new BeckhoffAsset(client);
        }

        /// <summary>
        /// Answers ADS symbol handle, read, write, release and device notification requests like a TwinCAT runtime.
        /// </summary>
        internal sealed class FakeAdsDevice : IAmsSocket
        {
            private const uint SymbolHandleByName = 0xF003;
            private const uint SymbolValueByHandle = 0xF005;
            private const uint SymbolReleaseHandle = 0xF006;
            private const uint SymbolVersionGroup = 0xF008;
            private const uint SymbolUpload = 0xF00B;
            private const uint SymbolUploadInfo2 = 0xF00F;
            private const uint DataTypeUpload = 0xF00E;
            private const uint SumRead = 0xF080;
            private const uint SumWrite = 0xF081;
            private const uint SumReadWrite = 0xF082;

            private const ushort ReadCommand = 2;
            private const ushort WriteCommand = 3;
            private const ushort AddNotificationCommand = 6;
            private const ushort DeleteNotificationCommand = 7;
            private const ushort NotificationCommand = 8;
            private const ushort ReadWriteCommand = 9;

            private const int AmsHeader = 6;
            private const int Data = 38;

            private readonly object _gate = new();
            private IIncomingMessageHandler _handler;
            private uint _nextHandle = 0x10;
            private uint _nextNotification = 0x100;
            private byte[] _plcAddress = new byte[8];
            private byte[] _clientAddress = new byte[8];

            public sealed record Subscription(uint Handle, uint IndexGroup, uint IndexOffset, uint Length, uint Mode, uint MaxDelay, uint CycleTime);

            public Dictionary<string, byte[]> Symbols { get; } = [];

            /// <summary>Variables addressed by index group and offset.</summary>
            public Dictionary<(uint Group, uint Offset), byte[]> Memory { get; } = [];

            /// <summary>The symbols the PLC publishes in its symbol table, with their TwinCAT type names.</summary>
            public List<(string Name, string Type)> SymbolTable { get; } = [];

            public void AddSymbol(string name, string type, byte[] value)
            {
                Symbols[name] = value;
                SymbolTable.Add((name, type));
            }

            /// <summary>The entries of the PLC's data type table (ADSIGRP_SYM_DT_UPLOAD), see <see cref="DataType"/>.</summary>
            public List<byte[]> DataTypeTable { get; } = [];

            /// <summary>
            /// Encodes an AdsDatatypeEntry the way TwinCAT uploads it: the header, the zero-terminated name, type and
            /// comment, the array dimensions and the member entries, padded to 4 bytes.
            /// </summary>
            public static byte[] DataType(string name, string type, uint size, uint offset = 0, uint flags = 0, (int Lower, uint Elements)[] dimensions = null, string comment = "", params byte[][] members)
            {
                byte[] nameBytes = Encoding.ASCII.GetBytes(name);
                byte[] typeBytes = Encoding.ASCII.GetBytes(type);
                byte[] commentBytes = Encoding.ASCII.GetBytes(comment);
                dimensions ??= [];

                List<byte> entry = [];
                entry.AddRange(BitConverter.GetBytes(1u));
                entry.AddRange(BitConverter.GetBytes(0u));
                entry.AddRange(BitConverter.GetBytes(0u));
                entry.AddRange(BitConverter.GetBytes(size));
                entry.AddRange(BitConverter.GetBytes(offset));
                entry.AddRange(BitConverter.GetBytes(65u));
                entry.AddRange(BitConverter.GetBytes(flags | 1u));
                entry.AddRange(BitConverter.GetBytes((ushort)nameBytes.Length));
                entry.AddRange(BitConverter.GetBytes((ushort)typeBytes.Length));
                entry.AddRange(BitConverter.GetBytes((ushort)commentBytes.Length));
                entry.AddRange(BitConverter.GetBytes((ushort)dimensions.Length));
                entry.AddRange(BitConverter.GetBytes((ushort)members.Length));
                entry.AddRange(nameBytes);
                entry.Add(0);
                entry.AddRange(typeBytes);
                entry.Add(0);
                entry.AddRange(commentBytes);
                entry.Add(0);
                foreach ((int lower, uint elements) in dimensions)
                {
                    entry.AddRange(BitConverter.GetBytes(lower));
                    entry.AddRange(BitConverter.GetBytes(elements));
                }

                foreach (byte[] member in members)
                {
                    entry.AddRange(member);
                }

                int entryLength = 4 + entry.Count;
                entryLength += (4 - (entryLength % 4)) % 4;
                return [.. BitConverter.GetBytes((uint)entryLength), .. entry, .. new byte[entryLength - 4 - entry.Count]];
            }

            public ConcurrentDictionary<uint, string> ActiveHandles { get; } = new();

            public List<uint> ReleasedHandles { get; } = [];

            public List<string> HandleRequests { get; } = [];

            public List<(uint Group, uint Offset, uint Length)> IndexReads { get; } = [];

            public ConcurrentDictionary<uint, Subscription> Notifications { get; } = new();

            public List<uint> DeletedNotifications { get; } = [];

            public uint WriteError { get; set; }

            /// <summary>The sum commands received: their index group and number of sub-requests.</summary>
            public List<(uint Group, uint Count)> SumRequests { get; } = [];

            /// <summary>Every request received: its command and index group.</summary>
            public List<(ushort Command, uint Group)> Requests { get; } = [];

            /// <summary>When cleared, the device refuses sum commands, as some TwinCAT 2 controllers do.</summary>
            public bool SumCommandsSupported { get; set; } = true;

            /// <summary>The symbol version (ADSIGRP_SYM_VERSION), which a program download increments.</summary>
            public byte SymbolVersion { get; set; } = 1;

            /// <summary>The most device notifications the device accepts.</summary>
            public int MaxNotifications { get; set; } = int.MaxValue;

            /// <summary>When set, requests are not answered.</summary>
            public bool Silent { get; set; }

            /// <summary>When set, answers are delivered only once this task has completed.</summary>
            public Task ResponseGate { get; set; }

            public bool Connected { get; private set; }

            /// <summary>
            /// Invalidates all handles and ends the notifications on them, as TwinCAT does when a new PLC program is downloaded.
            /// </summary>
            public void DownloadProgram()
            {
                lock (_gate)
                {
                    ActiveHandles.Clear();
                    SymbolVersion++;
                    foreach (Subscription subscription in Notifications.Values.Where(s => s.IndexGroup == SymbolValueByHandle).ToList())
                    {
                        Notifications.TryRemove(subscription.Handle, out _);
                    }
                }
            }

            /// <summary>Sends a device notification with one sample, as the PLC does when an observed value changes.</summary>
            public void Push(uint handle, byte[] value)
            {
                List<byte> stamp = [.. BitConverter.GetBytes(0UL), .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(handle), .. BitConverter.GetBytes((uint)value.Length), .. value];
                List<byte> data = [.. BitConverter.GetBytes((uint)(stamp.Count + 4)), .. BitConverter.GetBytes(1u), .. stamp];

                List<byte> message = [];
                message.AddRange(_clientAddress);
                message.AddRange(_plcAddress);
                message.AddRange(BitConverter.GetBytes(NotificationCommand));
                message.AddRange(BitConverter.GetBytes((ushort)4));
                message.AddRange(BitConverter.GetBytes((uint)data.Count));
                message.AddRange(BitConverter.GetBytes(0u));
                message.AddRange(BitConverter.GetBytes(0u));
                message.AddRange(data);
                _handler.HandleMessage([.. message]);
            }

            public void Close()
            {
                Connected = false;
            }

            public Task ConnectAsync(IIncomingMessageHandler messageHandler, CancellationToken cancellationToken = default)
            {
                _handler = messageHandler;
                Connected = true;
                return Task.CompletedTask;
            }

            public Task SendAsync(byte[] message)
            {
                return SendAsync(new ArraySegment<byte>(message));
            }

            public Task SendAsync(ArraySegment<byte> buffer)
            {
                if (Silent)
                {
                    return Task.CompletedTask;
                }

                // the client returns the buffer to a pool after sending, so copy it first
                byte[] request = buffer.ToArray();
                byte[] response = Respond(request);
                Task gate = ResponseGate ?? Task.CompletedTask;
                Task.Run(async () =>
                {
                    await gate.ConfigureAwait(false);
                    _handler.HandleMessage(response);
                });
                return Task.CompletedTask;
            }

            internal byte[] Respond(byte[] request)
            {
                ushort command = BitConverter.ToUInt16(request, AmsHeader + 16);
                uint indexGroup = BitConverter.ToUInt32(request, Data);
                uint indexOffset = request.Length >= Data + 8 ? BitConverter.ToUInt32(request, Data + 4) : 0;
                uint length = request.Length >= Data + 12 ? BitConverter.ToUInt32(request, Data + 8) : 0;

                uint result = 0;
                byte[] payload = null;

                lock (_gate)
                {
                    _plcAddress = request.Skip(AmsHeader).Take(8).ToArray();
                    _clientAddress = request.Skip(AmsHeader + 8).Take(8).ToArray();
                    Requests.Add((command, indexGroup));

                    switch (command)
                    {
                        case ReadCommand:
                            result = Execute(command, indexGroup, indexOffset, length, [], out payload);
                            break;

                        case WriteCommand:
                            result = Execute(command, indexGroup, indexOffset, length, request.Skip(Data + 12).Take((int)length).ToArray(), out payload);
                            break;

                        case ReadWriteCommand:
                            uint writeLength = BitConverter.ToUInt32(request, Data + 12);
                            byte[] written = request.Skip(Data + 16).Take((int)writeLength).ToArray();
                            result = (SumCommandsSupported && indexGroup is SumRead or SumWrite or SumReadWrite)
                                ? ExecuteSum(indexGroup, indexOffset, written, out payload)
                                : Execute(command, indexGroup, indexOffset, length, written, out payload);
                            break;

                        case AddNotificationCommand:
                            if (Notifications.Count >= MaxNotifications)
                            {
                                result = (uint)AdsError.NoMoreNotificationHandles;
                                break;
                            }

                            if ((indexGroup == SymbolValueByHandle) && !ActiveHandles.ContainsKey(indexOffset))
                            {
                                result = (uint)AdsError.SymbolVersionInvalid;
                                break;
                            }

                            uint notification = _nextNotification++;
                            Notifications[notification] = new Subscription(
                                notification,
                                indexGroup,
                                indexOffset,
                                length,
                                BitConverter.ToUInt32(request, Data + 12),
                                BitConverter.ToUInt32(request, Data + 16),
                                BitConverter.ToUInt32(request, Data + 20));
                            payload = BitConverter.GetBytes(notification);
                            break;

                        case DeleteNotificationCommand:
                            DeletedNotifications.Add(indexGroup);
                            if (!Notifications.TryRemove(indexGroup, out _))
                            {
                                result = (uint)AdsError.InvalidNotificationHandle;
                            }

                            break;

                        default:
                            result = (uint)AdsError.ServiceNotSupported;
                            break;
                    }
                }

                // read results carry their length; a notification handle is sent bare
                List<byte> data = [.. BitConverter.GetBytes(result)];
                if ((result == 0) && (payload != null))
                {
                    if ((command == ReadCommand) || (command == ReadWriteCommand))
                    {
                        data.AddRange(BitConverter.GetBytes((uint)payload.Length));
                    }

                    data.AddRange(payload);
                }

                // the reply goes from the PLC (request target) back to the client (request source)
                List<byte> reply = [];
                reply.AddRange(request.Skip(AmsHeader + 8).Take(8));
                reply.AddRange(request.Skip(AmsHeader).Take(8));
                reply.AddRange(BitConverter.GetBytes(command));
                reply.AddRange(BitConverter.GetBytes((ushort)5));
                reply.AddRange(BitConverter.GetBytes((uint)data.Count));
                reply.AddRange(BitConverter.GetBytes(0u));
                reply.AddRange(request.Skip(AmsHeader + 28).Take(4));
                reply.AddRange(data);
                return reply.ToArray();
            }

            /// <summary>Runs one ADS Read, Write or ReadWrite request, alone or as a sub-request of a sum command.</summary>
            private uint Execute(ushort command, uint indexGroup, uint indexOffset, uint length, byte[] written, out byte[] payload)
            {
                payload = null;
                switch (command)
                {
                    case ReadWriteCommand when indexGroup == SymbolHandleByName:
                        string name = Encoding.ASCII.GetString(written).TrimEnd('\0');
                        HandleRequests.Add(name);
                        if (!Symbols.ContainsKey(name))
                        {
                            return (uint)AdsError.SymbolNotFound;
                        }

                        uint handle = _nextHandle++;
                        ActiveHandles[handle] = name;
                        payload = BitConverter.GetBytes(handle);
                        return 0;

                    case ReadCommand when indexGroup == SymbolValueByHandle:
                        if (!ActiveHandles.TryGetValue(indexOffset, out string readSymbol))
                        {
                            return (uint)AdsError.SymbolVersionInvalid;
                        }

                        payload = Symbols[readSymbol].Take((int)length).ToArray();
                        return 0;

                    case WriteCommand when indexGroup == SymbolValueByHandle:
                        if (!ActiveHandles.TryGetValue(indexOffset, out string writeSymbol))
                        {
                            return (uint)AdsError.SymbolVersionInvalid;
                        }

                        if (WriteError != 0)
                        {
                            return WriteError;
                        }

                        Symbols[writeSymbol] = written;
                        return 0;

                    case ReadCommand when indexGroup == SymbolVersionGroup:
                        payload = [SymbolVersion];
                        return 0;

                    case ReadCommand when indexGroup == SymbolUploadInfo2:
                        // symbol count, symbol table length, data type count and length, extra count and length
                        payload = [
                            .. BitConverter.GetBytes((uint)SymbolTable.Count),
                            .. BitConverter.GetBytes((uint)EncodeSymbolTable().Length),
                            .. BitConverter.GetBytes((uint)DataTypeTable.Count),
                            .. BitConverter.GetBytes((uint)DataTypeTable.Sum(e => e.Length)),
                            .. new byte[8]];
                        return 0;

                    case ReadCommand when indexGroup == DataTypeUpload:
                        payload = [.. DataTypeTable.SelectMany(e => e).Take((int)length)];
                        return 0;

                    case ReadCommand when indexGroup == SymbolUpload:
                        payload = EncodeSymbolTable();
                        return 0;

                    case WriteCommand when indexGroup == SymbolReleaseHandle:
                        uint released = BitConverter.ToUInt32(written, 0);
                        ReleasedHandles.Add(released);
                        return ActiveHandles.TryRemove(released, out _) ? 0 : (uint)AdsError.SymbolVersionInvalid;

                    case ReadCommand:
                        IndexReads.Add((indexGroup, indexOffset, length));
                        if (!Memory.TryGetValue((indexGroup, indexOffset), out byte[] memory))
                        {
                            return (uint)AdsError.InvalidIndexOffset;
                        }

                        payload = memory.Take((int)length).ToArray();
                        return 0;

                    case WriteCommand:
                        if (WriteError != 0)
                        {
                            return WriteError;
                        }

                        if (!Memory.ContainsKey((indexGroup, indexOffset)))
                        {
                            return (uint)AdsError.InvalidIndexOffset;
                        }

                        Memory[(indexGroup, indexOffset)] = written;
                        return 0;

                    default:
                        return (uint)AdsError.ServiceNotSupported;
                }
            }

            /// <summary>
            /// Runs the sub-requests of a sum command like TwinCAT: the response carries the error code of every
            /// sub-request and, for reads, their data, each as long as requested.
            /// </summary>
            private uint ExecuteSum(uint indexGroup, uint count, byte[] written, out byte[] payload)
            {
                SumRequests.Add((indexGroup, count));
                int entrySize = (indexGroup == SumReadWrite) ? 16 : 12;
                int dataOffset = (int)count * entrySize;
                List<byte> header = [];
                List<byte> data = [];
                for (int i = 0; i < count; i++)
                {
                    uint group = BitConverter.ToUInt32(written, i * entrySize);
                    uint offset = BitConverter.ToUInt32(written, (i * entrySize) + 4);
                    uint length = BitConverter.ToUInt32(written, (i * entrySize) + 8);
                    byte[] result;
                    uint error;
                    switch (indexGroup)
                    {
                        case SumRead:
                            error = Execute(ReadCommand, group, offset, length, [], out result);
                            header.AddRange(BitConverter.GetBytes(error));
                            byte[] padded = new byte[length];
                            if (error == 0)
                            {
                                result.AsSpan(0, Math.Min(result.Length, (int)length)).CopyTo(padded);
                            }

                            data.AddRange(padded);
                            break;

                        case SumWrite:
                            error = Execute(WriteCommand, group, offset, length, written.Skip(dataOffset).Take((int)length).ToArray(), out _);
                            dataOffset += (int)length;
                            header.AddRange(BitConverter.GetBytes(error));
                            break;

                        default:
                            uint writeLength = BitConverter.ToUInt32(written, (i * entrySize) + 12);
                            error = Execute(ReadWriteCommand, group, offset, length, written.Skip(dataOffset).Take((int)writeLength).ToArray(), out result);
                            dataOffset += (int)writeLength;
                            result = (error == 0) ? (result ?? []) : [];
                            header.AddRange(BitConverter.GetBytes(error));
                            header.AddRange(BitConverter.GetBytes((uint)result.Length));
                            data.AddRange(result);
                            break;
                    }
                }

                payload = [.. header, .. data];
                return 0;
            }

            /// <summary>Encodes the symbol table entries the way TwinCAT uploads them (ADSIGRP_SYM_UPLOAD).</summary>
            private byte[] EncodeSymbolTable()
            {
                List<byte> table = [];
                uint offset = 0;
                foreach ((string name, string type) in SymbolTable)
                {
                    uint size = (uint)Symbols[name].Length;
                    byte[] nameBytes = Encoding.ASCII.GetBytes(name);
                    byte[] typeBytes = Encoding.ASCII.GetBytes(type);

                    List<byte> entry = [];
                    entry.AddRange(BitConverter.GetBytes(0x4040u));
                    entry.AddRange(BitConverter.GetBytes(offset));
                    entry.AddRange(BitConverter.GetBytes(size));
                    entry.AddRange(BitConverter.GetBytes(65u));
                    entry.AddRange(BitConverter.GetBytes((ushort)8));
                    entry.AddRange(BitConverter.GetBytes((ushort)0));
                    entry.AddRange(BitConverter.GetBytes((ushort)nameBytes.Length));
                    entry.AddRange(BitConverter.GetBytes((ushort)typeBytes.Length));
                    entry.AddRange(BitConverter.GetBytes((ushort)0));
                    entry.AddRange(nameBytes);
                    entry.Add(0);
                    entry.AddRange(typeBytes);
                    entry.Add(0);
                    entry.Add(0);

                    // the entry length includes itself and TwinCAT pads entries to 4 bytes
                    int entryLength = 4 + entry.Count;
                    entryLength += (4 - (entryLength % 4)) % 4;
                    table.AddRange(BitConverter.GetBytes((uint)entryLength));
                    table.AddRange(entry);
                    table.AddRange(new byte[entryLength - 4 - entry.Count]);
                    offset += size;
                }

                return [.. table];
            }
        }
    }
}
