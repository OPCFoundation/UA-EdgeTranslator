namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// What the Mitsubishi driver does with incomplete forms, unusual references, malformed structure values and
    /// responses that break the protocol.
    /// </summary>
    public partial class MitsubishiAssetTests
    {
        /// <summary>A structure with a field of every data type, arrays of elements, of bits and of structures.</summary>
        internal const string Everything = """
            {"mcv:typeName":"stAll","mcv:wordSize":39,"mcv:fields":[
            {"mcv:name":"On","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":3},
            {"mcv:name":"Flags","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":4,"mcv:elementCount":3},
            {"mcv:name":"Raw","mcv:type":"mcv:WORD","mcv:wordOffset":1},
            {"mcv:name":"Count","mcv:type":"mcv:UINT","mcv:wordOffset":2},
            {"mcv:name":"Position","mcv:type":"mcv:DINT","mcv:wordOffset":3},
            {"mcv:name":"Speed","mcv:type":"mcv:REAL","mcv:wordOffset":5},
            {"mcv:name":"Energy","mcv:type":"mcv:LREAL","mcv:wordOffset":7},
            {"mcv:name":"Mask","mcv:type":"mcv:DWORD","mcv:wordOffset":11},
            {"mcv:name":"Cycle","mcv:type":"mcv:TIME","mcv:wordOffset":13},
            {"mcv:name":"Label","mcv:type":"mcv:STRING","mcv:wordOffset":15,"mcv:length":4},
            {"mcv:name":"Steps","mcv:type":"mcv:DINT","mcv:wordOffset":18,"mcv:elementCount":2},
            {"mcv:name":"States","mcv:wordOffset":22,"mcv:elementCount":2,"mcv:structureDefinition":
              {"mcv:typeName":"stState","mcv:wordSize":3,"mcv:fields":[
                {"mcv:name":"Mode","mcv:type":"mcv:INT","mcv:wordOffset":0},
                {"mcv:name":"ErrorCode","mcv:type":"mcv:UDINT","mcv:wordOffset":1}]}},
            {"mcv:name":"State","mcv:wordOffset":28,"mcv:structureDefinition":
              {"mcv:typeName":"stState","mcv:wordSize":3,"mcv:fields":[
                {"mcv:name":"Mode","mcv:type":"mcv:INT","mcv:wordOffset":0},
                {"mcv:name":"ErrorCode","mcv:type":"mcv:UDINT","mcv:wordOffset":1}]}},
            {"mcv:name":"Totals","mcv:type":"mcv:UINT","mcv:wordOffset":31,"mcv:elementCount":2},
            {"mcv:name":"Masks","mcv:type":"mcv:UDINT","mcv:wordOffset":33,"mcv:elementCount":1},
            {"mcv:name":"Energies","mcv:type":"mcv:LREAL","mcv:wordOffset":35,"mcv:elementCount":1}]}
            """;

        internal static Dictionary<string, object> EverythingValue() => new()
        {
            ["On"] = true,
            ["Flags"] = new[] { true, false, true },
            ["Raw"] = (ushort)0xFFFE,
            ["Count"] = (ushort)7,
            ["Position"] = -70000,
            ["Speed"] = 1.5f,
            ["Energy"] = 12345.678,
            ["Mask"] = 0xDEADBEEF,
            ["Cycle"] = "PT1.5S",
            ["Label"] = "axis",
            ["Steps"] = new[] { -1, 100000 },
            ["States"] = new[] { StateValue(1, 2), StateValue(-3, 70000) },
            ["State"] = StateValue(5, 6),
            ["Totals"] = new ushort[] { 8, 9 },
            ["Masks"] = new[] { 4000000000 },
            ["Energies"] = new[] { -0.25 }
        };

        private static Dictionary<string, object> StateValue(short mode, uint errorCode) => new() { ["Mode"] = mode, ["ErrorCode"] = errorCode };

        internal static McAddress StructureAddress(string definition, string terms = null)
        {
            JObject form = FormJson("./D2000", terms);
            form["mcv:structureDefinition"] = JObject.Parse(definition);
            McForm parsed = form.ToObject<McForm>();
            Assert.Null(parsed.Validate());
            Assert.Null(parsed.TryResolveAddress(new McSettings().Series, out McAddress address));
            return address;
        }

        private static McAddress Address(string href, string terms = null)
        {
            Assert.Null(Form(href, terms).TryResolveAddress(new McSettings().Series, out McAddress address));
            return address;
        }

        private static string Json(object value) => JsonConvert.SerializeObject(value);

        // structure values

        [Fact]
        public void A_structure_with_every_field_type_is_encoded_and_decoded()
        {
            McAddress address = StructureAddress(Everything);

            ushort[] words = MitsubishiAsset.Encode(address, EverythingValue());

            Assert.Equal(39, words.Length);
            Assert.Equal(0b0101_1000, words[0]);
            Assert.Equal(new ushort[] { 0xBEEF, 0xDEAD }, words[11..13]);
            Dictionary<string, object> decoded = Assert.IsType<Dictionary<string, object>>(MitsubishiAsset.Decode(address, words));
            Assert.Equal(Json(EverythingValue()), Json(decoded));
            Assert.IsType<bool[]>(decoded["Flags"]);
            Assert.IsType<ushort[]>(decoded["Totals"]);
            Assert.IsType<uint[]>(decoded["Masks"]);
            Assert.IsType<double[]>(decoded["Energies"]);
        }

        [Fact]
        public void A_structure_with_every_field_type_is_written_from_its_opc_ua_binary_body()
        {
            McAddress address = StructureAddress(Everything);

            ushort[] words = MitsubishiAsset.Encode(address, EverythingBody());

            Assert.Equal(MitsubishiAsset.Encode(address, EverythingValue()), words);
        }

        [Fact]
        public void A_binary_body_with_a_wrong_array_length_or_extra_bytes_is_rejected()
        {
            McAddress address = StructureAddress(Everything);
            byte[] body = EverythingBody();

            byte[] shortArray = [.. body];
            shortArray[1] = 2;
            Assert.Contains("expected 3 values, not 2", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(address, shortArray)).Message, StringComparison.Ordinal);

            byte[] longer = [.. body, 1, 2];
            Assert.Contains("2 bytes more", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(address, longer)).Message, StringComparison.Ordinal);
        }

        private static byte[] EverythingBody()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Write(true);
            writer.Write(3);
            writer.Write(true);
            writer.Write(false);
            writer.Write(true);
            writer.Write((ushort)0xFFFE);
            writer.Write((ushort)7);
            writer.Write(-70000);
            writer.Write(1.5f);
            writer.Write(12345.678);
            writer.Write(0xDEADBEEF);
            foreach (string text in new[] { "PT1.5S", "axis" })
            {
                writer.Write(text.Length);
                writer.Write(Encoding.UTF8.GetBytes(text));
            }

            writer.Write(2);
            writer.Write(-1);
            writer.Write(100000);
            writer.Write(2);
            writer.Write((short)1);
            writer.Write(2u);
            writer.Write((short)-3);
            writer.Write(70000u);
            writer.Write((short)5);
            writer.Write(6u);
            writer.Write(2);
            writer.Write((ushort)8);
            writer.Write((ushort)9);
            writer.Write(1);
            writer.Write(4000000000);
            writer.Write(1);
            writer.Write(-0.25);
            writer.Flush();
            return stream.ToArray();
        }

        [Fact]
        public void Structure_members_come_from_json_text_and_untyped_maps()
        {
            McAddress address = StructureAddress(State);
            ushort[] expected = MitsubishiAsset.Encode(address, StateValue(4, 9));

            Assert.Equal(expected, MitsubishiAsset.Encode(address, """ {"Mode":4,"ErrorCode":9} """));
            Assert.Equal(expected, MitsubishiAsset.Encode(address, new Hashtable { ["Mode"] = 4, ["ErrorCode"] = 9 }));
            Assert.Equal(expected, MitsubishiAsset.Encode(address, new Dictionary<string, object> { ["Mode"] = new JValue(4), ["ErrorCode"] = new JValue(9) }));
        }

        [Fact]
        public void Structure_values_that_name_no_fields_are_rejected()
        {
            McAddress address = StructureAddress(Motor);

            Assert.Contains("not a JSON object", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(address, "{\"Speed\":")).Message, StringComparison.Ordinal);
            Assert.Contains("expected a stMotor structure", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(address, 5)).Message, StringComparison.Ordinal);
            Assert.Contains("expected a single mcv:REAL value", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(address, new Dictionary<string, object> { ["Speed"] = new[] { 1f } })).Message, StringComparison.Ordinal);
            Assert.Contains("neither binary encoded nor a decoded structure", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(address, ExtensionObject.Null)).Message, StringComparison.Ordinal);
            Assert.Contains("more than once", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(address, new Hashtable { ["5"] = 1, [5] = 2 })).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_null_member_keeps_the_words_the_controller_holds()
        {
            McAddress address = StructureAddress(Motor);
            ushort[] current = [1, 2, 3, 4, 5, 6, 7, 8];

            Assert.Equal(current, MitsubishiAsset.Encode(address, new Dictionary<string, object> { ["State"] = null }, current));
            Assert.Throws<InvalidDataException>(() => MitsubishiAsset.Encode(address, new Dictionary<string, object>(), [1]));
        }

        [Fact]
        public void Word_counts_that_do_not_fit_the_address_are_rejected()
        {
            Assert.Contains("occupies 3 words", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Decode(StructureAddress(State), [1, 2])).Message, StringComparison.Ordinal);

            McAddress array = Address("./D100:DINT", """{"mcv:elementCount":2}""");
            Assert.Contains("occupy 4 words", Assert.Throws<ArgumentException>(() => MitsubishiAsset.Decode(array, [1, 2, 3])).Message, StringComparison.Ordinal);
            Assert.Equal(new[] { 1, -1 }, MitsubishiAsset.Decode(array, [1, 0, 0xFFFF, 0xFFFF]));

            McAddress bit = Address("./M0:BOOL");
            Assert.Throws<ArgumentException>(() => MitsubishiAsset.Decode(bit, [1]));
            Assert.Throws<ArgumentException>(() => MitsubishiAsset.Encode(bit, true));
        }

        [Fact]
        public void Values_to_write_must_be_present()
        {
            McAddress array = Address("./D100:INT", """{"mcv:elementCount":2}""");

            Assert.Throws<ArgumentNullException>(() => MitsubishiAsset.Encode(array, null));
            Assert.Contains("Element 1", Assert.Throws<ArgumentNullException>(() => MitsubishiAsset.Encode(array, new object[] { 1, null })).Message, StringComparison.Ordinal);
            Assert.Equal(new ushort[] { 1, 2 }, MitsubishiAsset.Encode(array, new object[] { new JValue(1), new JValue(2) }));
        }

        [Fact]
        public void Durations_are_written_from_numbers_iso_text_and_time_spans()
        {
            McAddress address = Address("./D100:TIME");

            Assert.Equal(new ushort[] { 1500, 0 }, MitsubishiAsset.Encode(address, 1500));
            Assert.Equal(new ushort[] { 60000, 0 }, MitsubishiAsset.Encode(address, "PT1M"));
            Assert.Equal(new ushort[] { 250, 0 }, MitsubishiAsset.Encode(address, TimeSpan.FromMilliseconds(250)));
            Assert.ThrowsAny<Exception>(() => MitsubishiAsset.Encode(address, TimeSpan.FromTicks(1)));
        }

        [Fact]
        public async Task A_bool_is_written_from_json_and_text()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(Tag("M5:BOOL"), new JValue(true));
            Assert.True(plc.Bits[("M", 5)]);
            await asset.WriteAsync(Tag("M5:BOOL"), " false ");
            Assert.False(plc.Bits[("M", 5)]);
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.WriteAsync(Tag("M5:BOOL", """{"mcv:elementCount":2}"""), null));
        }

        [Fact]
        public async Task The_binding_maps_no_action()
        {
            await using MitsubishiAsset asset = new(new McSettings());

            AssetActionResult result = await asset.ExecuteActionAsync(null, []);

            Assert.NotNull(result);
            Assert.Equal(McFrameFormat.Frame3E, asset.Settings.Frame);
        }

        // forms and structure definitions

        [Theory]
        [InlineData(null, "{}", "href is required")]
        [InlineData("./D0:INT", """{"op":null}""", "op is required")]
        [InlineData("./D0:INT", """{"op":[]}""", "op is required")]
        [InlineData("./D0:INT", """{"mcv:type":"mcv:BCD"}""", "BCD is not supported")]
        [InlineData("./D0:INT", """{"mcv:scale":"NaN"}""", "finite numbers")]
        [InlineData("./D0:INT", """{"mcv:offset":"Infinity"}""", "finite numbers")]
        [InlineData("./D0:STRING(4)", """{"mcv:length":0}""", "positive integer")]
        [InlineData("x", """{"mcv:type":"mcv:INT","mcv:device":"D","mcv:deviceNumber":-1}""", "unsignedInt")]
        [InlineData("x", """{"mcv:type":"mcv:INT","mcv:device":"D","mcv:deviceNumber":16777216}""", "highest device number")]
        [InlineData("./D0:INT", """{"mcv:device":"D","mcv:deviceNumber":1}""", "")]
        [InlineData("mc://plc/D0:INT", """{"mcv:type":"mcv:INT"}""", "not an mc URI")]
        public void Incomplete_forms_are_rejected(string href, string terms, string problem)
        {
            JObject json = FormJson(href ?? "./D0:INT", terms);
            if (href == null)
            {
                json.Remove("href");
            }

            string result = json.ToObject<McForm>().Validate();

            Assert.NotNull(result);
            Assert.Contains(problem, result, StringComparison.Ordinal);
        }

        [Fact]
        public void Ignored_parts_of_an_href_do_not_change_its_address()
        {
            Assert.Null(McAddress.FromHref(null));
            Assert.Null(McAddress.FromHref("mc://plc/D1:INT"));
            Assert.Equal("D1:INT", McAddress.FromHref("./D1:INT?unit=1"));
            Assert.Equal("D1:INT", McAddress.FromHref("/D1%3AINT#x"));
            Assert.Equal("D1:INT", McAddress.FromHref("mc://plc:5007/0,255/D1:INT"));
        }

        [Theory]
        [InlineData("""{"mcv:wordSize":1,"mcv:fields":[{"mcv:name":"v","mcv:type":"mcv:INT","mcv:wordOffset":0}]}""", "mcv:typeName of a structure definition is required")]
        [InlineData("""{"mcv:typeName":"s","mcv:fields":[{"mcv:name":"v","mcv:type":"mcv:INT","mcv:wordOffset":0}]}""", "mcv:wordSize of s is required")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":1}""", "at least one field")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":1,"mcv:fields":[null]}""", "must be an object")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":1,"mcv:fields":[{"mcv:type":"mcv:INT","mcv:wordOffset":0}]}""", "mcv:name is required")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":1,"mcv:fields":[{"mcv:name":"v","mcv:type":"mcv:INT","mcv:wordOffset":-1}]}""", "mcv:wordOffset must be")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":1,"mcv:fields":[{"mcv:name":"v","mcv:type":"mcv:INT","mcv:wordOffset":0,"mcv:elementCount":0}]}""", "mcv:elementCount must be")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":3,"mcv:fields":[{"mcv:name":"v","mcv:type":"mcv:STRING","mcv:wordOffset":0,"mcv:length":0}]}""", "mcv:length must be")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":3,"mcv:fields":[{"mcv:name":"v","mcv:wordOffset":0,"mcv:length":2,"mcv:structureDefinition":""" + State + "}]}", "mcv:length applies only")]
        [InlineData("""{"mcv:typeName":"s","mcv:wordSize":3,"mcv:fields":[{"mcv:name":"v","mcv:wordOffset":0,"mcv:bitOffset":2,"mcv:structureDefinition":""" + State + "}]}", "mcv:bitOffset applies only")]
        public void Incomplete_structure_definitions_are_rejected(string definition, string problem)
        {
            Assert.Contains(problem, JObject.Parse(definition).ToObject<McStructureDefinition>().Validate(), StringComparison.Ordinal);
        }

        [Fact]
        public void Structure_definitions_are_compared_field_by_field()
        {
            McStructureDefinition state = JObject.Parse(State).ToObject<McStructureDefinition>();

            Assert.True(state.SameLayout(state));
            Assert.True(state.SameLayout(JObject.Parse(State).ToObject<McStructureDefinition>()));
            Assert.False(state.SameLayout(null));
            Assert.False(state.SameLayout(JObject.Parse(State.Replace("ErrorCode", "Code", StringComparison.Ordinal)).ToObject<McStructureDefinition>()));
        }

        [Fact]
        public void Fields_are_named_with_their_position_in_messages()
        {
            McStructureDefinition motor = JObject.Parse(Motor).ToObject<McStructureDefinition>();

            Assert.Equal(["Speed @0", "Running @2.0", "Fault @2.1", "State @3", "Setpoints @6"], motor.Fields.Select(f => f.ToString()));
        }

        [Theory]
        [InlineData("UINT", 70000.0, ushort.MaxValue)]
        [InlineData("UINT", -1.0, ushort.MinValue)]
        [InlineData("UINT", 7.0, (ushort)7)]
        [InlineData("REAL", 7.25, 7.25f)]
        [InlineData("LREAL", 7.25, 7.25)]
        public async Task Scaled_values_keep_the_range_of_their_type(string type, double value, object stored)
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D100:" + type, """{"mcv:scale":2}""");

            await asset.WriteAsync(tag, value * 2);
            Assert.Equal(Convert.ToDouble(stored, CultureInfo.InvariantCulture) * 2, await asset.ReadAsync(tag));
            Assert.Equal(stored, await asset.ReadAsync(Tag("D100:" + type)));
        }

        [Fact]
        public void Word_counts_and_ranges_are_defined_for_the_binding_types_only()
        {
            Assert.Equal(0, McDataTypes.WordCount(McDataType.BOOL, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => McDataTypes.WordCount((McDataType)999, 0));
            McDataTypes.Range(McDataType.REAL, out double min, out double max);
            Assert.Equal((float.MinValue, float.MaxValue), ((float)min, (float)max));
            McDataTypes.Range(McDataType.LREAL, out min, out max);
            Assert.Equal((double.MinValue, double.MaxValue), (min, max));
        }

        [Fact]
        public void Device_numbers_have_at_most_six_ascii_characters()
        {
            McDevice d = Device("D");
            McSettings ascii = Settings("3E", "ascii");

            Assert.Equal("000012", d.FormatAsciiNumber(12, ascii));
            Assert.Throws<ArgumentOutOfRangeException>(() => d.FormatAsciiNumber(1000000, ascii));
            Assert.False(d.TryParseNumber(string.Empty, ascii.Series, out _));
            Assert.False(d.TryParseNumber("12345678901", ascii.Series, out _));
            Assert.Equal("D", d.ToString());
        }

        [Fact]
        public void Null_thing_terms_keep_their_defaults()
        {
            Assert.Null(McSettings.TryRead(
                new Dictionary<string, object> { [McSettings.FrameTerm] = JValue.CreateNull(), [McSettings.SeriesTerm] = null, [McSettings.DataCodeTerm] = new JValue("ascii") },
                out McSettings settings));

            Assert.Equal(McFrameFormat.Frame3E, settings.Frame);
            Assert.True(settings.IsAscii);
        }

        // references

        [Theory]
        [InlineData("mc://plc:5007/3,4/", "./D1:INT", "D1:INT", 3)]
        [InlineData("mc://plc:5007/3,4/?a=b", "D1%3AINT?unit=2", "D1:INT", 3)]
        [InlineData("mc://plc:5007/3,4/", "/5,6/D1%3AINT", "D1:INT", 5)]
        [InlineData("mc://plc:5007/3,4/", "../5,6/D1%3AINT", "D1:INT", 5)]
        [InlineData("mc://plc:5007/3,4/", "", "", 3)]
        [InlineData("mc://plc:5007/3,4/", "x/..", "", 3)]
        [InlineData("mc://plc:5007/3,4/", "x/.", "x/", 3)]
        [InlineData("mc://plc:5007", "D1%3AINT", "D1:INT", 0)]
        public void References_resolve_like_any_uri(string baseUri, string href, string address, int network)
        {
            Assert.Null(McEndpoint.TryResolve(baseUri, href, out McEndpoint target, out string resolved));

            Assert.Equal(address, resolved);
            Assert.Equal(network, target.Network);
            Assert.Equal("plc", target.Host);
        }

        [Theory]
        [InlineData("http://plc/", "./D1:INT", "not an mc URI")]
        [InlineData("mc://plc:5007/", "//other/D1", "relative to the base")]
        [InlineData("mc://plc:5007/", "mc://plc/D1:INT", "port must be given")]
        [InlineData("mc://plc:5007/", "mc://a b:5007/D1:INT", "IPv4 address or a host name")]
        public void Unresolvable_references_name_the_reason(string baseUri, string href, string problem)
        {
            Assert.Contains(problem, McEndpoint.TryResolve(baseUri, href, out _, out _), StringComparison.Ordinal);
            Assert.Equal(0, McEndpoint.SchemeLength(null));
        }

        // responses that break the protocol

        [Theory]
        [InlineData("3E", "D0000", "truncated")]
        [InlineData("3E", "400000FF03FF000008", "subheader")]
        [InlineData("3E", "D00000FF03FF000002", "no end code")]
        [InlineData("3E", "D00000FF03FF00zzzz", "hexadecimal")]
        [InlineData("4E", "D4000002000000FF03FF000004", "serial number")]
        public void Malformed_ascii_response_headers_are_rejected(string frame, string header, string problem)
        {
            InvalidDataException ex = Assert.Throws<InvalidDataException>(() => McFrames.ParseResponseHeader(Settings(frame, "ascii"), 1, Encoding.ASCII.GetBytes(header)));

            Assert.Contains(problem, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void Ascii_bits_are_zeros_and_ones()
        {
            McSettings ascii = Settings("3E", "ascii");

            Assert.Equal([true, false], McFrames.DecodeBits(ascii, Encoding.ASCII.GetBytes("10"), 2));
            Assert.Contains("instead of 3", Assert.Throws<InvalidDataException>(() => McFrames.DecodeBits(ascii, Encoding.ASCII.GetBytes("10"), 3)).Message, StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => McFrames.DecodeBits(ascii, Encoding.ASCII.GetBytes("12"), 2));
        }

        [Fact]
        public async Task A_response_that_breaks_the_protocol_closes_the_connection()
        {
            byte[] withData = Bytes("D0 00 00 FF FF 03 00 04 00 00 00 01 00");
            await using MitsubishiAsset writing = new(new McClient(new McSettings(), Route(), _ => Task.FromResult<Stream>(new ScriptedStream(withData))));
            await Assert.ThrowsAsync<InvalidDataException>(() => writing.WriteAsync(Tag("D100:INT"), 1));

            await using MitsubishiAsset closed = new(new McClient(new McSettings(), Route(), _ => Task.FromResult<Stream>(new ScriptedStream([]))));
            await Assert.ThrowsAnyAsync<IOException>(() => closed.ReadAsync(Tag("D100:INT")));
            Assert.False(closed.IsConnected);
        }

        [Fact]
        public async Task A_tag_that_breaks_the_binding_fails_alone_in_a_batch()
        {
            FakeMcPlc plc = new();
            plc.SetWords("D", 100, 42);
            await using MitsubishiAsset asset = new(plc.Client());

            IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync([Tag("D100:INT"), Tag("Q0:INT")]);

            Assert.Equal((short)42, read[0].Value);
            Assert.False(read[1].IsSuccess);
        }

        /// <summary>Accepts every request and answers with the same bytes, then with the end of the stream.</summary>
        private sealed class ScriptedStream(byte[] response) : MemoryStream(response)
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.CompletedTask;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        }

        // the driver

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_driver_connects_to_the_base_or_the_first_absolute_href(bool useBase)
        {
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            string endpoint = $"mc://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/1,2/";
            ThingDescription td = Td(
                useBase ? endpoint : string.Empty,
                "\"mcv:frame\":\"4E\",",
                "{\"none\":{\"type\":\"integer\"},\"relative\":{\"type\":\"integer\",\"forms\":[{\"href\":\"./D0:INT\"},\"text\"]},\"value\":{\"type\":\"integer\",\"forms\":[{\"href\":\"" + endpoint + "D100:INT\"}]}}");

            AssetConnection connection = await new MitsubishiProtocolDriver().CreateAndConnectAssetAsync(td);

            MitsubishiAsset asset = Assert.IsType<MitsubishiAsset>(connection.Asset);
            await using (asset)
            {
                Assert.True(asset.IsConnected);
                Assert.Equal(endpoint, asset.GetRemoteEndpoint());
                Assert.Equal(McFrameFormat.Frame4E, asset.Settings.Frame);
            }
        }

        [Fact]
        public async Task A_thing_without_an_endpoint_cannot_be_connected()
        {
            Exception ex = await Assert.ThrowsAsync<Exception>(() => new MitsubishiProtocolDriver().CreateAndConnectAssetAsync(Td(string.Empty)));

            Assert.Contains("needs a base", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void CreateTag_names_the_form_it_rejects()
        {
            Assert.Contains("href is required", Assert.Throws<ArgumentException>(() => CreateTag(Td(Base), "{\"op\":\"readproperty\"}")).Message, StringComparison.Ordinal);
            Assert.StartsWith("Form ./D0:INT:", Assert.Throws<ArgumentException>(() => CreateTag(Td(Base), "{\"href\":\"./D0:INT\",\"mcv:length\":{}}")).Message, StringComparison.Ordinal);
            Assert.Contains("needs mcv:elementCount", Assert.Throws<ArgumentException>(() => CreateTag(
                Td(Base, properties: "{\"other\":{\"type\":\"array\",\"forms\":[{\"href\":\"./D0:INT\"}]}}"), BindingForm("./D0:INT"))).Message, StringComparison.Ordinal);
        }
    }
}
