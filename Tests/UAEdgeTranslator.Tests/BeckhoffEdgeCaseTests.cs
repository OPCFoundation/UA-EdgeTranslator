namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Buffers.Binary;
    using System.Collections;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Viscon.Communication.Ads.Common;
    using Xunit;
    using static UAEdgeTranslator.Tests.BeckhoffStructureTests;

    /// <summary>
    /// The driver connected over a real AMS/TCP connection, every elementary type, and the forms and values it refuses.
    /// </summary>
    public partial class BeckhoffAssetTests
    {
        private const string Variable = "MAIN.value";

        /// <summary>Writes the value to a device that holds <paramref name="current"/> and returns the bytes it received.</summary>
        private static async Task<byte[]> WrittenAsync(AssetTag tag, object value, byte[] current = null)
        {
            FakeAdsDevice plc = new();
            plc.Symbols[Variable] = current ?? [];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            await asset.WriteAsync(tag, value);
            return plc.Symbols[Variable];
        }

        [Fact]
        public async Task The_identity_is_the_device_info_the_plc_reports()
        {
            await using AdsTcpBridge bridge = new(new FakeAdsDevice());

            AssetIdentity identity = await new BeckhoffProtocolDriver().GetAssetIdentityAsync(bridge.Endpoint);

            Assert.Equal("Beckhoff Automation", identity.Manufacturer);
            Assert.Equal("Plc30 App", identity.Model);
            Assert.Equal("3.1.4024", identity.Version);
        }

        [Fact]
        public async Task Browsing_a_connected_plc_describes_its_symbols()
        {
            FakeAdsDevice plc = new();
            plc.AddSymbol("MAIN.speed", "REAL", BitConverter.GetBytes(1.5f));
            await using AdsTcpBridge bridge = new(plc);

            ThingDescription td = await new BeckhoffProtocolDriver().BrowseAndGenerateTDAsync("press", bridge.Endpoint);

            Assert.Equal("press", td.Name);
            AdsForm form = FormOf(CreateTags(td).Values.Single());
            Assert.Equal("adsv:REAL", form.Type);
            Assert.Contains("MAIN.speed", form.Href, StringComparison.Ordinal);
        }

        [Fact]
        public async Task An_onboarded_plc_is_read_and_written_over_ams_tcp()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.speed"] = BitConverter.GetBytes(1.5f);
            await using AdsTcpBridge bridge = new(plc);
            ThingDescription td = Thing(bridge.Endpoint, ("speed", SpecProperty(Form("MAIN.speed", "adsv:REAL"))));

            AssetConnection connection = await new BeckhoffProtocolDriver().CreateAndConnectAssetAsync(td);

            await using BeckhoffAsset asset = Assert.IsType<BeckhoffAsset>(connection.Asset);
            AssetTag tag = CreateTags(td)["speed"];
            Assert.True(asset.IsConnected);
            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            await asset.WriteAsync(tag, 2.25f);
            Assert.Equal(2.25f, BitConverter.ToSingle(plc.Symbols["MAIN.speed"]));
        }

        [Fact]
        public async Task A_thing_without_a_base_takes_the_endpoint_from_its_absolute_hrefs()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.speed"] = BitConverter.GetBytes(4.5f);
            await using AdsTcpBridge bridge = new(plc);
            ThingDescription td = Thing(null, ("speed", SpecProperty(Form(bridge.Endpoint + "MAIN.speed", "adsv:REAL"))));

            AssetConnection connection = await new BeckhoffProtocolDriver().CreateAndConnectAssetAsync(td);

            await using BeckhoffAsset asset = Assert.IsType<BeckhoffAsset>(connection.Asset);
            Assert.True(asset.IsConnected);
            Assert.Equal(4.5f, await asset.ReadAsync(CreateTags(td)["speed"]));
        }

        [Fact]
        public async Task A_thing_without_any_endpoint_is_refused()
        {
            ThingDescription td = Thing(null, ("speed", SpecProperty(Form("MAIN.speed", "adsv:REAL"))));

            Exception ex = await Assert.ThrowsAsync<Exception>(() => new BeckhoffProtocolDriver().CreateAndConnectAssetAsync(td));

            Assert.Contains(EndpointFormat, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_plc_that_does_not_listen_fails_the_identity_and_the_browse_with_the_reason()
        {
            string endpoint;
            await using (AdsTcpBridge bridge = new(new FakeAdsDevice()))
            {
                endpoint = bridge.Endpoint;
            }

            BeckhoffProtocolDriver driver = new();
            Exception identity = await Assert.ThrowsAsync<Exception>(() => driver.GetAssetIdentityAsync(endpoint));
            Exception browse = await Assert.ThrowsAsync<Exception>(() => driver.BrowseAndGenerateTDAsync("press", endpoint));

            Assert.StartsWith($"Could not connect to the Beckhoff PLC at {endpoint}: ", identity.Message, StringComparison.Ordinal);
            Assert.StartsWith($"Could not connect to the Beckhoff PLC at {endpoint}: ", browse.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_connection_can_be_named_by_uri_and_renewed_by_host()
        {
            await using AdsTcpBridge bridge = new(new FakeAdsDevice());
            await using BeckhoffAsset asset = new();

            await asset.ConnectAsync(bridge.Endpoint, 0);
            Assert.True(asset.IsConnected);
            Assert.Equal("Plc30 App", asset.DeviceInfo.DeviceName);

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);

            await asset.ConnectAsync("127.0.0.1", 851);
            Assert.True(asset.IsConnected);
            Assert.Equal(2, bridge.Connections);
        }

        [Theory]
        [InlineData("ads://192.168.0.2/1.2.3:851/", 0)]
        [InlineData("plc.example", 851)]
        [InlineData("plc.example", 0)]
        [InlineData("192.168.0.1:not-an-address", 851)]
        [InlineData("192.168.0.2", 70000)]
        [InlineData("", 0)]
        [InlineData(null, 0)]
        public async Task A_connection_to_an_address_that_breaks_the_binding_is_not_made(string address, int port)
        {
            await using BeckhoffAsset asset = new();

            await asset.ConnectAsync(address, port);

            Assert.False(asset.IsConnected);
            Assert.Null(asset.DeviceInfo);
        }

        [Fact]
        public async Task The_driver_discovers_nothing_and_has_no_actions()
        {
            await using BeckhoffAsset asset = new();

            Assert.Empty(await new BeckhoffProtocolDriver().DiscoverAsync());
            AssetActionResult result = await asset.ExecuteActionAsync(null, []);

            Assert.Null(result.Outputs);
            Assert.False(result.IsSuccess);
        }

        public static TheoryData<string, object> ArrayValues => new()
        {
            { "SINT", new sbyte[] { -128, 127 } },
            { "USINT", new ushort[] { 0, 255 } },
            { "BYTE", new ushort[] { 1, 2 } },
            { "INT", new short[] { -32768, 32767 } },
            { "UINT", new ushort[] { 0, 65535 } },
            { "WORD", new ushort[] { 3, 4 } },
            { "DINT", new[] { int.MinValue, int.MaxValue } },
            { "UDINT", new[] { 0U, uint.MaxValue } },
            { "DWORD", new[] { 5U, 6U } },
            { "LINT", new[] { long.MinValue, long.MaxValue } },
            { "ULINT", new[] { 0UL, ulong.MaxValue } },
            { "LWORD", new[] { 7UL, 8UL } },
            { "REAL", new[] { -1.5f, 2.5f } },
            { "LREAL", new[] { -1.25, 2.75 } },
            { "BOOL", new[] { true, false } },
            { "TIME", new[] { "PT1.5S", "PT0S" } },
            { "DATE", new[] { "2024-05-17", "1970-01-01" } },
            { "DT", new[] { "2024-05-17T13:45:30Z", "1970-01-01T00:00:00Z" } },
            { "TOD", new[] { "13:45:30.25", "00:00:00" } }
        };

        [Theory]
        [MemberData(nameof(ArrayValues))]
        public async Task An_array_of_every_type_survives_the_way_to_the_controller_and_back(string type, object values)
        {
            JObject json = Form(Variable, "adsv:" + type);
            json["adsv:elementCount"] = 2;
            AssetTag tag = SpecTag(json);

            byte[] bytes = await WrittenAsync(tag, values);
            FakeAdsDevice plc = new();
            plc.Symbols[Variable] = bytes;
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            Array decoded = Assert.IsAssignableFrom<Array>(await asset.ReadAsync(tag));

            Assert.Equal(FormOf(tag).TotalSize, bytes.Length);
            Assert.Equal(bytes, await WrittenAsync(tag, decoded));
            if (values is not string[])
            {
                Assert.Equal(values, decoded);
            }
        }

        [Fact]
        public async Task A_value_of_the_wrong_rank_is_refused()
        {
            AssetTag scalar = SpecTag(Form(Variable, "adsv:INT"));
            JObject json = Form(Variable, "adsv:INT");
            json["adsv:elementCount"] = 2;
            AssetTag array = SpecTag(json);

            ArgumentException notScalar = await Assert.ThrowsAsync<ArgumentException>(() => WrittenAsync(scalar, new short[] { 1 }));
            ArgumentException notArray = await Assert.ThrowsAsync<ArgumentException>(() => WrittenAsync(array, (short)1));
            ArgumentException tooLong = await Assert.ThrowsAsync<ArgumentException>(() => WrittenAsync(array, new short[] { 1, 2, 3 }));

            Assert.Equal("Expected a single adsv:INT value, not an array.", notScalar.Message);
            Assert.Equal("Expected an array of 2 adsv:INT values.", notArray.Message);
            Assert.StartsWith("Expected 2 adsv:INT values, not 3;", tooLong.Message, StringComparison.Ordinal);
        }

        public static TheoryData<string, object, byte[]> ConvertedValues => new()
        {
            { "BOOL", "1", [1] },
            { "BOOL", "0", [0] },
            { "BOOL", "true", [1] },
            { "TIME", TimeSpan.FromMilliseconds(1500), BitConverter.GetBytes(1500U) },
            { "TIME", 250.0, BitConverter.GetBytes(250U) },
            { "LTIME", TimeSpan.FromTicks(1), BitConverter.GetBytes(100UL) },
            { "TOD", new TimeSpan(1, 0, 0), BitConverter.GetBytes(3600000U) },
            { "TOD", new DateTime(2024, 5, 17, 0, 0, 2, DateTimeKind.Utc), BitConverter.GetBytes(2000U) },
            { "TOD", 1234.0, BitConverter.GetBytes(1234U) },
            { "DT", new DateTime(1970, 1, 1, 0, 1, 0, DateTimeKind.Utc), BitConverter.GetBytes(60U) },
            { "DT", new DateTimeOffset(1970, 1, 1, 2, 0, 0, TimeSpan.FromHours(1)), BitConverter.GetBytes(3600U) }
        };

        [Theory]
        [MemberData(nameof(ConvertedValues))]
        public async Task A_value_of_a_related_type_is_converted(string type, object value, byte[] expected)
        {
            Assert.Equal(expected, await WrittenAsync(SpecTag(Form(Variable, "adsv:" + type)), value));
        }

        public static TheoryData<string, object, Type> InvalidValues => new()
        {
            { "TIME", TimeSpan.FromMilliseconds(-1), typeof(OverflowException) },
            { "TIME", -1.0, typeof(OverflowException) },
            { "TIME", double.NaN, typeof(OverflowException) },
            { "TOD", "noon", typeof(FormatException) },
            { "TOD", "13:60:00", typeof(FormatException) },
            { "DATE", "17.05.2024", typeof(FormatException) },
            { "DT", "yesterday", typeof(FormatException) }
        };

        [Theory]
        [MemberData(nameof(InvalidValues))]
        public async Task A_time_or_date_that_is_not_valid_is_refused(string type, object value, Type expected)
        {
            await Assert.ThrowsAsync(expected, () => WrittenAsync(SpecTag(Form(Variable, "adsv:" + type)), value));
        }

        [Fact]
        public async Task A_structure_written_as_a_binary_body_takes_every_numeric_type()
        {
            (string Type, int Size)[] fields = [("USINT", 1), ("SINT", 1), ("UINT", 2), ("UDINT", 4), ("DINT", 4), ("LREAL", 8), ("ULINT", 8), ("LINT", 8)];
            JArray definitions = [];
            int offset = 0;
            foreach ((string type, int size) in fields)
            {
                definitions.Add(new JObject { ["adsv:name"] = "f" + type, ["adsv:type"] = "adsv:" + type, ["adsv:byteOffset"] = offset });
                offset += size;
            }

            AssetTag tag = StructTag(Variable, new JObject { ["adsv:typeName"] = "ST_All", ["adsv:byteSize"] = offset, ["adsv:fields"] = definitions });
            byte[] body =
            [
                200,
                unchecked((byte)-5),
                .. BitConverter.GetBytes((ushort)65000),
                .. BitConverter.GetBytes(4000000000U),
                .. BitConverter.GetBytes(-7),
                .. BitConverter.GetBytes(0.5),
                .. BitConverter.GetBytes(ulong.MaxValue),
                .. BitConverter.GetBytes(long.MinValue)
            ];

            // the fields have no padding, so the controller layout equals the OPC UA binary body
            Assert.Equal(body, await WrittenAsync(tag, body, new byte[body.Length]));
            ArgumentException tooLong = await Assert.ThrowsAsync<ArgumentException>(() => WrittenAsync(tag, new List<byte>(body) { 0 }.ToArray(), new byte[body.Length]));
            Assert.Contains("1 bytes more", tooLong.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_structure_is_written_from_a_map_onto_what_the_device_holds()
        {
            AssetTag tag = StructTag(Variable, StateDefinition());
            Hashtable map = new() { ["ncode"] = new JValue(12) };

            byte[] bytes = await WrittenAsync(tag, map, [1, Padding, 0, 0]);

            Assert.Equal([1, Padding, 12, 0], bytes);
            ArgumentException unencoded = await Assert.ThrowsAsync<ArgumentException>(() => WrittenAsync(tag, new ExtensionObject(new NodeId(1u)), new byte[4]));
            Assert.Contains("neither binary encoded nor a decoded structure", unencoded.Message, StringComparison.Ordinal);
        }

        public static TheoryData<string, string> BrokenForms => new()
        {
            { """{"href":""}""", "href is required." },
            { """{"op":null}""", "op is required." },
            { """{"op":["invokeaction"]}""", "The operation invokeaction has no ADS mapping" },
            { """{"op":["unobserveproperty"]}""", "must also carry observeproperty" },
            { """{"contentType":"application/json"}""", "contentType must be application/octet-stream." },
            { """{"adsv:type":"adsv:POINTER"}""", "is not supported" },
            { """{"adsv:scale":0}""", "adsv:scale must not be zero." },
            { """{"adsv:scale":1e400}""", "finite" },
            { """{"adsv:timeout":-1}""", "must be unsignedInt values" },
            { """{"adsv:length":4}""", "applies only to adsv:STRING" },
            { """{"adsv:type":"adsv:STRING","adsv:length":0}""", "adsv:length must be a positive integer." },
            { """{"adsv:elementCount":0}""", "adsv:elementCount must be a positive integer." },
            { """{"adsv:type":"adsv:LREAL","adsv:elementCount":400000000}""", "too large for one ADS request" },
            { """{"adsv:type":"adsv:STRING","adsv:elementCount":2}""", "must not be used with adsv:elementCount" },
            { """{"adsv:cycleTime":100}""", "require adsv:service AddDeviceNotification" },
            { """{"adsv:service":"Read"}""", "adsv:service Read does not perform the operation writeproperty." },
            { """{"adsv:service":"Peek"}""", "Unknown adsv:service Peek" },
            { """{"adsv:service":"Write","op":["writeproperty"],"adsv:maxDelay":5}""", "require adsv:service AddDeviceNotification" },
            { """{"adsv:service":"AddDeviceNotification","op":["observeproperty"],"adsv:cycleTime":500000000}""", "must not exceed" },
            { """{"adsv:indexOffset":4}""", "adsv:indexOffset requires adsv:indexGroup." },
            { """{"adsv:indexGroup":4}""", "adsv:indexOffset is required" },
            { """{"adsv:indexGroup":4,"adsv:indexOffset":4294967296}""", "must be unsignedInt values" },
            { """{"href":"0xF020/0x10","adsv:indexGroup":61472,"adsv:indexOffset":17}""", "describe different locations" },
            { """{"href":"0xF021/0x10"}""", "holds adsv:BOOL values only" },
            { """{"href":"0xF021/0x10","adsv:type":"adsv:BOOL","adsv:elementCount":2}""", "must not address the bit index groups" },
            { """{"adsv:type":"adsv:BOOL","adsv:scale":2}""", "do not apply to adsv:BOOL" }
        };

        [Theory]
        [MemberData(nameof(BrokenForms))]
        public void A_form_that_breaks_a_rule_is_refused_with_the_reason(string changes, string expected)
        {
            JObject form = Form("MAIN.x", "adsv:INT");
            foreach (JProperty change in JObject.Parse(changes).Properties())
            {
                form[change.Name] = change.Value;
            }

            ArgumentException ex = Assert.Throws<ArgumentException>(() => SpecTag(form));

            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_structure_in_a_bit_index_group_is_refused()
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(() => StructTag("0xF021/0x10", StateDefinition()));

            Assert.Contains("A structure must not be addressed in the bit index groups", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("MAIN.x?8", "xsd:double", "adsv:LREAL", 8L)]
        [InlineData("MAIN.x?1", "xsd:boolean", "adsv:BOOL", 1L)]
        [InlineData("MAIN.x?1", "xsd:integer", "adsv:SINT", 1L)]
        [InlineData("MAIN.x?8", "xsd:integer", "adsv:LINT", 8L)]
        public void A_legacy_form_names_its_type_by_the_schema_type_and_the_byte_count(string href, string type, string expected, long size)
        {
            AdsForm form = FormOf(CreateTags(Thing(LegacyBase, ("x", ScalarProperty(href, type, "number"))))["x"]);

            Assert.Equal(expected, form.Type);
            Assert.Equal(size, form.TotalSize);
        }

        [Theory]
        [InlineData("Double", 8)]
        [InlineData("Boolean", 1)]
        [InlineData("adsv:UDINT", 4)]
        public async Task A_tag_with_a_bare_address_is_read_by_its_type(string type, int size)
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.x"] = new byte[size];
            plc.Symbols["MAIN.x"][0] = 1;
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            object value = await asset.ReadAsync(Tag(type.StartsWith("adsv", StringComparison.Ordinal) ? "MAIN.x" : "MAIN.x?" + size, type));

            object expected = type switch { "Double" => BitConverter.ToDouble(plc.Symbols["MAIN.x"]), "Boolean" => true, _ => 1U };
            Assert.Equal(expected, value);
        }

        [Fact]
        public async Task A_tag_that_is_no_form_or_has_an_unknown_type_is_refused()
        {
            await using BeckhoffAsset asset = await ConnectAsync(new FakeAdsDevice());

            ArgumentException type = await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(Tag("MAIN.x", "Colour")));
            ArgumentException json = await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(Tag("{\"href\":", "Float")));

            Assert.Equal("Type Colour not supported by Beckhoff.", type.Message);
            Assert.StartsWith("Beckhoff tag tag: the form is not valid JSON:", json.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_batch_reports_every_failure_at_its_own_tag(bool sumCommands)
        {
            FakeAdsDevice plc = new() { SumCommandsSupported = sumCommands };
            plc.Symbols["MAIN.a"] = new byte[2];
            plc.Symbols["MAIN.short"] = new byte[1];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag good = SpecTag(Form("MAIN.a", "adsv:INT"));
            AssetTag missing = SpecTag(Form("MAIN.missing", "adsv:INT"));

            IReadOnlyList<AssetTagResult> writes = await asset.WriteManyAsync([good, missing], [(short)5, (short)6]);
            IReadOnlyList<AssetTagResult> reads = await asset.ReadManyAsync([good, missing]);

            Assert.Null(writes[0].Error);
            Assert.Equal(AdsError.SymbolNotFound, Assert.IsType<AdsException>(writes[1].Error).ErrorCode);
            Assert.Equal((short)5, reads[0].Value);
            Assert.Equal(AdsError.SymbolNotFound, Assert.IsType<AdsException>(reads[1].Error).ErrorCode);
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteManyAsync([good, missing], [(short)5]));
        }

        [Fact]
        public async Task A_batch_without_sum_commands_still_reports_a_refused_write()
        {
            FakeAdsDevice plc = new() { SumCommandsSupported = false, WriteError = (uint)AdsError.ReadWriteNotPermitted };
            plc.Symbols["MAIN.a"] = new byte[2];
            plc.Symbols["MAIN.b"] = new byte[2];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            IReadOnlyList<AssetTagResult> writes = await asset.WriteManyAsync(
                [SpecTag(Form("MAIN.a", "adsv:INT")), SpecTag(Form("MAIN.b", "adsv:INT"))],
                [(short)5, (short)6]);

            Assert.All(writes, w => Assert.Equal(AdsError.ReadWriteNotPermitted, Assert.IsType<AdsException>(w.Error).ErrorCode));
        }

        [Fact]
        public async Task A_value_shorter_than_its_type_is_reported()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.short"] = new byte[1];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() => asset.ReadAsync(SpecTag(Form("MAIN.short", "adsv:DINT"))));

            Assert.Equal("The Beckhoff ADS device returned 1 bytes for MAIN.short, but adsv:DINT needs 4.", ex.Message);
        }

        [Fact]
        public async Task A_batch_reads_a_large_array_next_to_small_values()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes((short)3);
            plc.Symbols["MAIN.b"] = BitConverter.GetBytes((short)4);
            plc.Symbols["MAIN.big"] = new byte[4 * 200000];
            BinaryPrimitives.WriteInt32LittleEndian(plc.Symbols["MAIN.big"].AsSpan(4 * 199999), 77);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            JObject big = Form("MAIN.big", "adsv:DINT");
            big["adsv:elementCount"] = 200000;

            IReadOnlyList<AssetTagResult> reads = await asset.ReadManyAsync(
                [SpecTag(Form("MAIN.a", "adsv:INT")), SpecTag(big), SpecTag(Form("MAIN.b", "adsv:INT"))]);

            Assert.Equal((short)3, reads[0].Value);
            Assert.Equal(77, Assert.IsType<int[]>(reads[1].Value)[^1]);
            Assert.Equal((short)4, reads[2].Value);
        }

        [Fact]
        public async Task Unobserving_a_polled_or_unknown_tag_deletes_no_notification()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = new byte[2];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await asset.UnobserveAsync(SpecTag(Form("MAIN.a", "adsv:INT")));
            await asset.UnobserveAsync(NotifiedTag("MAIN.a"));

            Assert.Empty(plc.DeletedNotifications);
        }

        [Fact]
        public async Task A_notification_the_plc_no_longer_knows_does_not_fail_the_disconnect()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = BitConverter.GetBytes(1f);
            BeckhoffAsset asset = await ConnectAsync(plc);
            await asset.ReadAsync(NotifiedTag("MAIN.a"));
            uint handle = Assert.Single(plc.Notifications).Key;
            plc.Notifications.Clear();

            await asset.DisconnectAsync();

            Assert.Equal(handle, Assert.Single(plc.DeletedNotifications));
            Assert.False(asset.IsConnected);
        }

        [Theory]
        [InlineData(32, 0xFFFF, "A name in the data type table of the PLC is malformed.")]
        [InlineData(38, 500, "The data type ST_A in the data type table of the PLC is malformed.")]
        [InlineData(40, 2, "A member of the data type ST_A in the data type table of the PLC is malformed.")]
        [InlineData(49, 0, "A member of the data type ST_A in the data type table of the PLC is malformed.")]
        [InlineData(49, 0xFFFF, "A member of the data type ST_A in the data type table of the PLC is malformed.")]
        public async Task A_malformed_data_type_entry_is_reported(int offset, ushort value, string expected)
        {
            FakeAdsDevice plc = new();
            byte[] entry = [.. FakeAdsDevice.DataType("ST_A", "", 4, members: [FakeAdsDevice.DataType("nX", "DINT", 4)]), 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)entry.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(offset), value);
            plc.DataTypeTable.Add(entry);
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() => asset.GetDataTypesAsync());

            Assert.Equal(expected, ex.Message);
        }

        /// <summary>Carries the frames of an AMS/TCP connection to the simulated device and answers ADS Read Device Info.</summary>
        private sealed class AdsTcpBridge : IAsyncDisposable
        {
            private const int HeaderLength = 6;
            private const ushort ReadDeviceInfo = 1;

            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly FakeAdsDevice _device;
            private readonly Task _accept;
            private int _connections;

            public AdsTcpBridge(FakeAdsDevice device)
            {
                _device = device;
                _listener.Start();
                Endpoint = FormattableString.Invariant($"ads://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/5.24.37.144.1.1:851/");
                _accept = AcceptAsync();
            }

            public string Endpoint { get; }

            public int Connections => _connections;

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                await _accept;
                _stop.Dispose();
            }

            private async Task AcceptAsync()
            {
                List<Task> clients = [];
                try
                {
                    while (true)
                    {
                        TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        Interlocked.Increment(ref _connections);
                        clients.Add(ServeAsync(client));
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    await Task.WhenAll(clients);
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        NetworkStream stream = client.GetStream();
                        byte[] header = new byte[HeaderLength];
                        while (true)
                        {
                            await stream.ReadExactlyAsync(header, _stop.Token);
                            byte[] frame = new byte[HeaderLength + BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2))];
                            header.CopyTo(frame, 0);
                            await stream.ReadExactlyAsync(frame.AsMemory(HeaderLength), _stop.Token);

                            byte[] reply = BitConverter.ToUInt16(frame, HeaderLength + 16) == ReadDeviceInfo ? DeviceInfo(frame) : _device.Respond(frame);
                            await stream.WriteAsync((byte[])[0, 0, .. BitConverter.GetBytes(reply.Length), .. reply], _stop.Token);
                        }
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException)
                    {
                    }
                }
            }

            private static byte[] DeviceInfo(byte[] request)
            {
                byte[] name = new byte[16];
                Encoding.ASCII.GetBytes("Plc30 App").CopyTo(name, 0);
                byte[] data = [0, 0, 0, 0, 3, 1, .. BitConverter.GetBytes((ushort)4024), .. name];
                byte[] ams = request[HeaderLength..(HeaderLength + 32)];
                return
                [
                    .. ams[8..16],
                    .. ams[0..8],
                    .. BitConverter.GetBytes(ReadDeviceInfo),
                    .. BitConverter.GetBytes((ushort)5),
                    .. BitConverter.GetBytes(data.Length),
                    .. new byte[4],
                    .. ams[28..32],
                    .. data
                ];
            }
        }
    }
}
