namespace UAEdgeTranslator.Tests
{
    using System;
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
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The Mitsubishi driver as an implementation of the W3C WoT MC protocol binding: message frames,
    /// endpoints, device addresses, data types and the forms of Thing Descriptions, against an in-memory
    /// MELSEC controller answering the 3E and 4E frames in binary and ASCII code.
    /// </summary>
    public partial class MitsubishiAssetTests
    {
        private const string Base = "mc://192.168.3.39:5007/0,255/";

        /// <summary>
        /// A structure of 8 words: a REAL, two BOOL fields in bits 0 and 1 of word 2, a nested structure of an INT and a
        /// UDINT, and an array of two INT.
        /// </summary>
        private const string Motor = """
            {"mcv:typeName":"stMotor","mcv:wordSize":8,"mcv:fields":[
            {"mcv:name":"Speed","mcv:type":"mcv:REAL","mcv:wordOffset":0},
            {"mcv:name":"Running","mcv:type":"mcv:BOOL","mcv:wordOffset":2},
            {"mcv:name":"Fault","mcv:type":"mcv:BOOL","mcv:wordOffset":2,"mcv:bitOffset":1},
            {"mcv:name":"State","mcv:wordOffset":3,"mcv:structureDefinition":
              {"mcv:typeName":"stState","mcv:wordSize":3,"mcv:fields":[
                {"mcv:name":"Mode","mcv:type":"mcv:INT","mcv:wordOffset":0},
                {"mcv:name":"ErrorCode","mcv:type":"mcv:UDINT","mcv:wordOffset":1}]}},
            {"mcv:name":"Setpoints","mcv:type":"mcv:INT","mcv:wordOffset":6,"mcv:elementCount":2}]}
            """;

        private const string State = """
            {"mcv:typeName":"stState","mcv:wordSize":3,"mcv:fields":[
              {"mcv:name":"Mode","mcv:type":"mcv:INT","mcv:wordOffset":0},
              {"mcv:name":"ErrorCode","mcv:type":"mcv:UDINT","mcv:wordOffset":1}]}
            """;

        public static TheoryData<string, string> MessageFormats => new()
        {
            { "3E", "binary" },
            { "4E", "binary" },
            { "3E", "ascii" },
            { "4E", "ascii" }
        };

        // message frames

        [Fact]
        public void Binary_3E_batch_read_in_word_units()
        {
            byte[] frame = McFrames.BuildRequest(new McSettings(), Route(), 0, 0x0010, McCommands.BatchRead, McCommands.WordUnits, Device("D"), 100, 2);

            Assert.Equal(Bytes("50 00 00 FF FF 03 00 0C 00 10 00 01 04 00 00 64 00 00 A8 02 00"), frame);
        }

        [Fact]
        public void Binary_4E_request_carries_the_serial_number()
        {
            McSettings settings = new() { Frame = McFrameFormat.Frame4E };

            byte[] frame = McFrames.BuildRequest(settings, Route(), 0x1234, 0x0010, McCommands.BatchRead, McCommands.WordUnits, Device("D"), 100, 2);

            Assert.Equal(Bytes("54 00 34 12 00 00 00 FF FF 03 00 0C 00 10 00 01 04 00 00 64 00 00 A8 02 00"), frame);
        }

        [Fact]
        public void Binary_batch_write_in_word_units_sends_words_little_endian()
        {
            byte[] frame = McFrames.BuildRequest(new McSettings(), Route(), 0, 0x0010, McCommands.BatchWrite, McCommands.WordUnits, Device("D"), 100, 2, words: [0x1234, 0xABCD]);

            Assert.Equal(Bytes("50 00 00 FF FF 03 00 10 00 10 00 01 14 00 00 64 00 00 A8 02 00 34 12 CD AB"), frame);
        }

        [Fact]
        public void Binary_batch_write_in_bit_units_packs_two_points_per_byte()
        {
            byte[] frame = McFrames.BuildRequest(new McSettings(), Route(), 0, 0x0010, McCommands.BatchWrite, McCommands.BitUnits, Device("M"), 100, 3, bits: [true, false, true]);

            Assert.Equal(Bytes("50 00 00 FF FF 03 00 0E 00 10 00 01 14 01 00 64 00 00 90 03 00 10 10"), frame);
        }

        [Fact]
        public void Request_destination_comes_from_the_route_and_the_thing_terms()
        {
            McSettings settings = new() { IoNumber = 0x03E0, ModuleStation = 3 };
            McEndpoint route = new() { Host = "plc", Port = 5007, Network = 1, Station = 2 };

            byte[] frame = McFrames.BuildRequest(settings, route, 0, 0x0004, McCommands.BatchRead, McCommands.WordUnits, Device("W"), 0x1A0, 1);

            Assert.Equal(Bytes("50 00 01 02 E0 03 03 0C 00 04 00 01 04 00 00 A0 01 00 B4 01 00"), frame);
        }

        [Fact]
        public void Ascii_3E_batch_read_in_word_units()
        {
            McSettings settings = new() { DataCode = McDataCode.Ascii };

            byte[] frame = McFrames.BuildRequest(settings, Route(), 0, 0x0010, McCommands.BatchRead, McCommands.WordUnits, Device("D"), 100, 2);

            Assert.Equal("500000FF03FF000018001004010000D*0001000002", Encoding.ASCII.GetString(frame));
        }

        [Fact]
        public void Ascii_4E_request_writes_hexadecimal_device_numbers()
        {
            McSettings settings = new() { Frame = McFrameFormat.Frame4E, DataCode = McDataCode.Ascii };

            byte[] frame = McFrames.BuildRequest(settings, Route(), 0x1234, 0x0010, McCommands.BatchRead, McCommands.WordUnits, Device("W"), 0x1A0, 1);

            Assert.Equal("54001234000000FF03FF000018001004010000W*0001A00001", Encoding.ASCII.GetString(frame));
        }

        [Fact]
        public void Ascii_batch_write_in_bit_units_sends_one_character_per_point()
        {
            McSettings settings = new() { DataCode = McDataCode.Ascii };

            byte[] frame = McFrames.BuildRequest(settings, Route(), 0, 0x0010, McCommands.BatchWrite, McCommands.BitUnits, Device("M"), 100, 3, bits: [true, false, true]);

            Assert.Equal("500000FF03FF00001B001014010001M*0001000003101", Encoding.ASCII.GetString(frame));
        }

        [Theory]
        [InlineData("SM", 400u, "Q", "ascii", "SM000400")]
        [InlineData("X", 15u, "Q", "ascii", "X*00000F")]
        [InlineData("X", 15u, "iQ-F", "ascii", "X*00000F")]
        [InlineData("X", 15u, "iQ-F", "asciiOctal", "X*000017")]
        [InlineData("B", 0x2Fu, "iQ-R", "ascii", "B*00002F")]
        [InlineData("ZR", 100u, "Q", "ascii", "ZR000064")]
        [InlineData("ZR", 100u, "iQ-R", "ascii", "ZR000064")]
        [InlineData("S", 20u, "Q", "ascii", "S*000020")]
        [InlineData("STS", 5u, "Q", "ascii", "SS000005")]
        [InlineData("STC", 5u, "Q", "ascii", "SC000005")]
        [InlineData("STN", 5u, "Q", "ascii", "SN000005")]
        public void Ascii_device_code_and_number_follow_the_device_notation(string device, uint number, string series, string dataCode, string expected)
        {
            McSettings settings = Settings("3E", dataCode, series);

            string frame = Encoding.ASCII.GetString(McFrames.BuildRequest(settings, Route(), 0, 0x0010, McCommands.BatchRead, McCommands.BitUnits, Device(device), number, 1));

            Assert.Equal(expected, frame.Substring(30, 8));
        }

        [Fact]
        public void Bits_of_a_binary_response_are_read_high_nibble_first()
        {
            Assert.Equal(new[] { false, true, false }, McFrames.DecodeBits(new McSettings(), Bytes("01 00"), 3));
            Assert.Equal(new[] { true, false, true }, McFrames.DecodeBits(new McSettings(), Bytes("10 10"), 3));
            Assert.Throws<InvalidDataException>(() => McFrames.DecodeBits(new McSettings(), Bytes("10"), 3));
        }

        [Fact]
        public void Words_of_an_ascii_response_are_read_most_significant_digit_first()
        {
            McSettings settings = new() { DataCode = McDataCode.Ascii };

            Assert.Equal(new ushort[] { 0x1234, 0xABCD }, McFrames.DecodeWords(settings, Encoding.ASCII.GetBytes("1234ABCD"), 2));
            Assert.Throws<InvalidDataException>(() => McFrames.DecodeWords(settings, Encoding.ASCII.GetBytes("1234"), 2));
        }

        [Fact]
        public void Response_headers_are_checked()
        {
            McSettings fourE = new() { Frame = McFrameFormat.Frame4E };

            Assert.Equal(4, McFrames.ParseResponseHeader(new McSettings(), 0, Bytes("D0 00 00 FF FF 03 00 04 00")));
            Assert.Equal(2, McFrames.ParseResponseHeader(fourE, 0x1234, Bytes("D4 00 34 12 00 00 00 FF FF 03 00 02 00")));
            Assert.Equal(4, McFrames.ParseResponseHeader(new McSettings { DataCode = McDataCode.Ascii }, 0, Encoding.ASCII.GetBytes("D00000FF03FF000004")));
            Assert.Throws<InvalidDataException>(() => McFrames.ParseResponseHeader(new McSettings(), 0, Bytes("50 00 00 FF FF 03 00 04 00")));
            Assert.Throws<InvalidDataException>(() => McFrames.ParseResponseHeader(fourE, 0x1234, Bytes("D4 00 35 12 00 00 00 FF FF 03 00 02 00")));
            Assert.Throws<InvalidDataException>(() => McFrames.ParseResponseHeader(new McSettings(), 0, Bytes("D0 00 00 FF FF 03 00 01 00")));
        }

        // endpoints

        [Theory]
        [InlineData("mc://192.168.3.39:5007", "192.168.3.39", 5007, 0, 255)]
        [InlineData("mc://192.168.3.39:5007/", "192.168.3.39", 5007, 0, 255)]
        [InlineData("mc://plc.local:1025/1,2/", "plc.local", 1025, 1, 2)]
        [InlineData("mc://10.0.0.1:5000/239,120", "10.0.0.1", 5000, 239, 120)]
        [InlineData("MC://10.0.0.1:5000/0,255/", "10.0.0.1", 5000, 0, 255)]
        [InlineData("mcp://10.0.0.1:5000/1,2/", "10.0.0.1", 5000, 1, 2)]
        [InlineData("MCP://10.0.0.1:5000", "10.0.0.1", 5000, 0, 255)]
        public void Endpoints_name_host_port_network_and_station(string uri, string host, int port, int network, int station)
        {
            Assert.Null(McEndpoint.TryParse(uri, out McEndpoint endpoint));

            Assert.Equal(host, endpoint.Host);
            Assert.Equal(port, endpoint.Port);
            Assert.Equal(network, endpoint.Network);
            Assert.Equal(station, endpoint.Station);
            Assert.Equal($"mc://{host}:{port}/{network},{station}/", endpoint.ToBaseUri());
        }

        [Theory]
        [InlineData("mc://192.168.3.39")]
        [InlineData("mc://192.168.3.39/0,255/")]
        [InlineData("mc://[::1]:5007")]
        [InlineData("mc://fe80::1:5007")]
        [InlineData("mc://192.168.3.39:0")]
        [InlineData("mc://192.168.3.39:70000")]
        [InlineData("mc://192.168.3.39:5007/240,1/")]
        [InlineData("mc://192.168.3.39:5007/0,0/")]
        [InlineData("mc://192.168.3.39:5007/0,121/")]
        [InlineData("mc://192.168.3.39:5007/0,255/D100:INT")]
        [InlineData("mc://192.168.3.39:5007?x")]
        [InlineData("mc://user@192.168.3.39:5007")]
        [InlineData("opc.tcp://192.168.3.39:4840")]
        [InlineData("mcx://192.168.3.39:5007/0,255/")]
        [InlineData("mc:192.168.3.39:5007")]
        [InlineData("")]
        [InlineData(null)]
        public void Malformed_endpoints_are_rejected(string uri)
        {
            Assert.NotNull(McEndpoint.TryParse(uri, out _));
            Assert.ThrowsAny<Exception>(() => MitsubishiProtocolDriver.ParseEndpoint(uri));
        }

        [Theory]
        [InlineData("mc://h:5007/1,2/", "./D100:INT", 1, 2, "D100:INT")]
        [InlineData("mc://h:5007/", "./D100:INT", 0, 255, "D100:INT")]
        [InlineData("mc://h:5007", "./D100:INT", 0, 255, "D100:INT")]
        [InlineData("mc://h:5007/1,2/", "D100%3AINT", 1, 2, "D100:INT")]
        [InlineData("mc://h:5007/1,2/", "mc://h:5007/3,4/D100:INT", 3, 4, "D100:INT")]
        [InlineData("mc://h:5007/1,2/", "TankLevel", 1, 2, "TankLevel")]
        public void Hrefs_resolve_against_the_base(string baseUri, string href, int network, int station, string address)
        {
            Assert.Null(McEndpoint.TryResolve(baseUri, href, out McEndpoint target, out string resolved));

            Assert.Equal(network, target.Network);
            Assert.Equal(station, target.Station);
            Assert.Equal(address, resolved);
        }

        [Fact]
        public void A_relative_address_without_dot_slash_is_a_uri_scheme()
        {
            string problem = McEndpoint.TryResolve(Base, "D100:INT", out _, out _);

            Assert.Contains("./D100:INT", problem, StringComparison.Ordinal);
        }

        // device addresses

        [Theory]
        [InlineData("D100:INT", "D", 100u, McDataType.INT, null)]
        [InlineData("X1F:BOOL", "X", 0x1Fu, McDataType.BOOL, null)]
        [InlineData("W1a0:DINT", "W", 0x1A0u, McDataType.DINT, null)]
        [InlineData("SB10:BOOL", "SB", 0x10u, McDataType.BOOL, null)]
        [InlineData("SM400:BOOL", "SM", 400u, McDataType.BOOL, null)]
        [InlineData("SD100:WORD", "SD", 100u, McDataType.WORD, null)]
        [InlineData("SW1F:UINT", "SW", 0x1Fu, McDataType.UINT, null)]
        [InlineData("DX10:BOOL", "DX", 0x10u, McDataType.BOOL, null)]
        [InlineData("DY1F:BOOL", "DY", 0x1Fu, McDataType.BOOL, null)]
        [InlineData("ZR100:LREAL", "ZR", 100u, McDataType.LREAL, null)]
        [InlineData("S20:BOOL", "S", 20u, McDataType.BOOL, null)]
        [InlineData("STS5:BOOL", "STS", 5u, McDataType.BOOL, null)]
        [InlineData("STC5:BOOL", "STC", 5u, McDataType.BOOL, null)]
        [InlineData("STN5:INT", "STN", 5u, McDataType.INT, null)]
        [InlineData("R10:REAL", "R", 10u, McDataType.REAL, null)]
        [InlineData("TN5:INT", "TN", 5u, McDataType.INT, null)]
        [InlineData("TS5:BOOL", "TS", 5u, McDataType.BOOL, null)]
        [InlineData("CN5:UINT", "CN", 5u, McDataType.UINT, null)]
        [InlineData("Z1:DWORD", "Z", 1u, McDataType.DWORD, null)]
        [InlineData("BA:BOOL", "B", 0xAu, McDataType.BOOL, null)]
        [InlineData("D300:STRING(20)", "D", 300u, McDataType.STRING, 20)]
        [InlineData("D400:WSTRING(8)", "D", 400u, McDataType.WSTRING, 8)]
        [InlineData("D500:TIME", "D", 500u, McDataType.TIME, null)]
        [InlineData("D16777215:INT", "D", 0xFFFFFFu, McDataType.INT, null)]
        public void Addresses_name_device_number_type_and_length(string text, string device, uint number, McDataType type, int? length)
        {
            Assert.Null(McAddress.TryParse(text, McSeries.Q, out McAddress address));

            Assert.Equal(device, address.Device.Name);
            Assert.Equal(number, address.Number);
            Assert.Equal(type, address.Type);
            Assert.Equal(length, address.Length);
        }

        [Theory]
        [InlineData("D100")]
        [InlineData("d100:INT")]
        [InlineData("D100:int")]
        [InlineData("D100:FLOAT")]
        [InlineData("SS10:BOOL")]
        [InlineData("SN5:INT")]
        [InlineData("S1A:BOOL")]
        [InlineData("Q100:INT")]
        [InlineData("D1A:INT")]
        [InlineData("X1G:BOOL")]
        [InlineData("D:INT")]
        [InlineData("D-1:INT")]
        [InlineData("D16777216:INT")]
        [InlineData("D100:INT(2)")]
        [InlineData("D300:STRING(0)")]
        [InlineData("D300:STRING(")]
        public void Malformed_addresses_are_rejected(string text)
        {
            Assert.NotNull(McAddress.TryParse(text, McSeries.Q, out _));
        }

        [Fact]
        public void X_and_Y_are_octal_on_iQ_F()
        {
            Assert.Null(McAddress.TryParse("X17:BOOL", McSeries.IqF, out McAddress octal));
            Assert.Equal(15u, octal.Number);
            Assert.Equal("X17:BOOL", octal.ToString(McSeries.IqF));
            Assert.Equal("XF:BOOL", octal.ToString(McSeries.Q));

            Assert.Contains("octal", McAddress.TryParse("X18:BOOL", McSeries.IqF, out _), StringComparison.Ordinal);
            Assert.Null(McAddress.TryParse("X18:BOOL", McSeries.Q, out _));
            Assert.Null(McAddress.TryParse("B1F:BOOL", McSeries.IqF, out _));
        }

        [Fact]
        public void Retentive_timers_are_named_STS_STC_and_STN()
        {
            Assert.Contains("STN5", McAddress.TryParse("SN5:INT", McSeries.Q, out _), StringComparison.Ordinal);
            Assert.Contains("STS10", McAddress.TryParse("SS10:BOOL", McSeries.Q, out _), StringComparison.Ordinal);

            // legacy hrefs keep the former names
            Assert.Null(McAddress.TryParseLegacy("sn5", out McDevice device, out uint number));
            Assert.Equal("STN", device.Name);
            Assert.Equal(5u, number);
        }

        [Fact]
        public void Longest_device_name_wins()
        {
            Assert.Null(McAddress.TryParse("SB10:BOOL", McSeries.Q, out McAddress link));
            Assert.Equal("SB", link.Device.Name);
            Assert.Null(McAddress.TryParse("STS10:BOOL", McSeries.Q, out McAddress timer));
            Assert.Equal("STS", timer.Device.Name);
            Assert.Null(McAddress.TryParse("S10:BOOL", McSeries.Q, out McAddress step));
            Assert.Equal("S", step.Device.Name);
        }

        // forms

        [Fact]
        public void Explicit_terms_address_a_form_whose_href_is_an_identifier()
        {
            McForm form = Form("TankLevel", """{"mcv:type":"mcv:STRING","mcv:device":"D","mcv:deviceNumber":300,"mcv:length":20}""");

            Assert.Null(form.Validate());
            Assert.Null(form.TryResolveAddress(McSeries.Q, out McAddress address));
            Assert.Equal("D300:STRING(20)", address.ToString());
        }

        [Fact]
        public void Explicit_device_numbers_are_numeric_values()
        {
            McForm form = Form("./W1A0:INT", """{"mcv:device":"W","mcv:deviceNumber":416}""");

            Assert.Null(form.Validate());
        }

        [Theory]
        [InlineData("./D100:BOOL", "{}", "word device")]
        [InlineData("./K10:BOOL", "{}", "supported device")]
        [InlineData("./D100:INT", """{"op":["invokeaction"]}""", "no MC protocol mapping")]
        [InlineData("./D100:INT", """{"op":["unobserveproperty"]}""", "observeproperty")]
        [InlineData("./D100:INT", """{"op":"readproperty"}""", null)]
        [InlineData("./D100:INT", """{"contentType":null}""", "contentType")]
        [InlineData("./D100:INT", """{"contentType":"application/json"}""", "contentType")]
        [InlineData("./D100:INT", """{"mcv:type":null}""", "mcv:type or mcv:structureDefinition is required")]
        [InlineData("./D100:INT", """{"mcv:service":"BatchWrite"}""", "BatchWrite")]
        [InlineData("./D100:INT", """{"op":["writeproperty"],"mcv:service":"BatchWrite"}""", null)]
        [InlineData("./D100:INT", """{"op":["readproperty","observeproperty","unobserveproperty"],"mcv:service":"BatchRead"}""", null)]
        [InlineData("./D100:INT", """{"mcv:service":"RandomRead"}""", "RandomRead")]
        [InlineData("./D100:INT", """{"mcv:scale":0}""", "zero")]
        [InlineData("./D100:INT", """{"mcv:pollingTime":-1}""", "unsignedInt")]
        [InlineData("./D100:INT", """{"mcv:length":4}""", "STRING")]
        [InlineData("./D300:STRING", """{"mcv:type":"mcv:STRING"}""", "length")]
        [InlineData("./D300:STRING(10)", """{"mcv:type":"mcv:STRING","mcv:length":12}""", "mcv:length")]
        [InlineData("./D300:STRING(10)", """{"mcv:type":"mcv:STRING","mcv:length":10}""", null)]
        [InlineData("./D300:STRING(10)", """{"mcv:type":"mcv:STRING","mcv:scale":2}""", "do not apply")]
        [InlineData("./D100:INT", """{"mcv:type":"mcv:DINT"}""", "mcv:type")]
        [InlineData("./D101:INT", """{"mcv:device":"D","mcv:deviceNumber":100}""", "different locations")]
        [InlineData("./D100:INT", """{"mcv:device":"W","mcv:deviceNumber":100}""", "different locations")]
        [InlineData("TankLevel", """{"mcv:type":"mcv:INT","mcv:deviceNumber":100}""", "requires mcv:device")]
        [InlineData("TankLevel", """{"mcv:type":"mcv:INT","mcv:device":"D"}""", "mcv:deviceNumber is required")]
        [InlineData("TankLevel", """{"mcv:type":"mcv:INT","mcv:device":"K","mcv:deviceNumber":1}""", "not supported")]
        [InlineData("TankLevel", """{"mcv:type":"mcv:STRING","mcv:device":"D","mcv:deviceNumber":300}""", "mcv:length is required")]
        [InlineData("TankLevel", """{"mcv:type":"mcv:INT"}""", "names no device address")]
        [InlineData("./D0:WSTRING(959)", """{"mcv:type":"mcv:WSTRING"}""", null)]
        [InlineData("./D0:WSTRING(960)", """{"mcv:type":"mcv:WSTRING"}""", "960")]
        [InlineData("./D16777214:DINT", """{"mcv:type":"mcv:DINT"}""", null)]
        [InlineData("./D16777215:DINT", """{"mcv:type":"mcv:DINT"}""", "highest device number")]
        [InlineData("./M16777200:INT", "{}", null)]
        [InlineData("./M16777201:INT", "{}", "highest device number")]
        [InlineData("./D100:INT", """{"mcv:elementCount":0}""", "positive")]
        [InlineData("./D100:INT", """{"mcv:elementCount":960}""", null)]
        [InlineData("./D100:INT", """{"mcv:elementCount":961}""", "960")]
        [InlineData("./D100:DINT", """{"mcv:elementCount":481}""", "960 words")]
        [InlineData("./D100:STRING(10)", """{"mcv:elementCount":3}""", null)]
        [InlineData("./D100:REAL", """{"mcv:elementCount":3,"mcv:scale":2}""", null)]
        [InlineData("./M0:BOOL", """{"mcv:elementCount":7168}""", null)]
        [InlineData("./M0:BOOL", """{"mcv:elementCount":7169}""", "does not fit")]
        [InlineData("./D0:BOOL", """{"mcv:elementCount":2}""", "word device")]
        [InlineData("./M16777200:BOOL", """{"mcv:elementCount":16}""", null)]
        [InlineData("./M16777200:BOOL", """{"mcv:elementCount":17}""", "highest device number")]
        [InlineData("./D2000", """{"mcv:structureDefinition":""" + Motor + "}", null)]
        [InlineData("./M2000", """{"mcv:structureDefinition":""" + Motor + "}", null)]
        [InlineData("./D2000", """{"mcv:elementCount":120,"mcv:structureDefinition":""" + Motor + "}", null)]
        [InlineData("./D2000", """{"mcv:elementCount":121,"mcv:structureDefinition":""" + Motor + "}", "960 words")]
        [InlineData("./D2000:INT", """{"mcv:structureDefinition":""" + Motor + "}", "exactly one")]
        [InlineData("./D2000:INT", """{"mcv:type":null,"mcv:structureDefinition":""" + Motor + "}", "names a data type")]
        [InlineData("./D2000", """{"mcv:scale":2,"mcv:structureDefinition":""" + Motor + "}", "must not carry")]
        [InlineData("Motor", """{"mcv:device":"D","mcv:deviceNumber":2000,"mcv:structureDefinition":""" + Motor + "}", null)]
        [InlineData("Motor", """{"mcv:structureDefinition":""" + Motor + "}", "names no device such as")]
        [InlineData("./D16777208", """{"mcv:structureDefinition":""" + Motor + "}", null)]
        [InlineData("./D16777209", """{"mcv:structureDefinition":""" + Motor + "}", "highest device number")]
        public void Forms_are_checked_against_the_binding(string href, string terms, string problem)
        {
            string result = Form(href, terms).Validate();

            if (problem == null)
            {
                Assert.Null(result);
            }
            else
            {
                Assert.Contains(problem, result, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void Ascii_code_limits_device_numbers_to_six_characters()
        {
            McSettings ascii = new() { DataCode = McDataCode.Ascii };

            Assert.Null(Form("./D999999:INT").Validate(ascii));
            Assert.Contains("ASCII", Form("./D1000000:INT").Validate(ascii), StringComparison.Ordinal);
            Assert.Null(Form("./D1000000:INT").Validate());
            Assert.Null(Form("./WFFFFFF:INT").Validate(ascii));

            // ZR is hexadecimal in ASCII code
            Assert.Null(Form("./ZR16777215:INT").Validate(ascii));
        }

        [Theory]
        [InlineData("./ZR100:INT", "{}")]
        [InlineData("./", """{"mcv:device":"ZR","mcv:deviceNumber":100,"mcv:type":"mcv:INT"}""")]
        [InlineData("./ZR100", """{"mcv:structureDefinition":""" + Motor + "}")]
        public void ZR_is_rejected_on_iQ_F_only(string href, string terms)
        {
            foreach (string dataCode in new[] { "binary", "ascii", "asciiOctal" })
            {
                Assert.Contains("iQ-F series do not support the device ZR", Form(href, terms).Validate(Settings("3E", dataCode, "iQ-F")), StringComparison.Ordinal);
            }

            foreach (string series in new[] { "iQ-R", "iQ-L", "Q", "L", "QnA" })
            {
                Assert.Null(Form(href, terms).Validate(Settings("3E", "binary", series)));
            }
        }

        [Fact]
        public void CreateTag_rejects_ZR_on_iQ_F()
        {
            ThingDescription iqF = Td(Base, """ "mcv:series":"iQ-F", """);
            const string legacy = """{"href":"ZR100?2","op":["readproperty"],"type":"xsd:integer"}""";

            Assert.Throws<ArgumentException>(() => CreateTag(iqF, BindingForm("./ZR100:INT")));
            Assert.Throws<ArgumentException>(() => CreateTag(iqF, legacy));
            Assert.NotNull(CreateTag(iqF, BindingForm("./R100:INT")));
            Assert.NotNull(CreateTag(Td(Base), BindingForm("./ZR100:INT")));
            Assert.NotNull(CreateTag(Td(Base), legacy));
        }

        [Theory]
        [InlineData("iQ-R", "binary", 960, 7168)]
        [InlineData("Q", "ascii", 960, 3584)]
        [InlineData("iQ-F", "binary", 960, 3584)]
        [InlineData("iQ-F", "ascii", 480, 1792)]
        [InlineData("iQ-F", "asciiOctal", 480, 1792)]
        [InlineData("QnA", "binary", 480, 3584)]
        [InlineData("QnA", "ascii", 480, 1792)]
        public void Transfer_limits_depend_on_series_and_data_code(string series, string dataCode, int words, int bits)
        {
            McSettings settings = Settings("3E", dataCode, series);
            Assert.Equal(words, settings.MaxWords);
            Assert.Equal(bits, settings.MaxBits);

            Assert.Null(Form("./D0:INT", $$"""{"mcv:elementCount":{{words}}}""").Validate(settings));
            Assert.Contains($"{words} words", Form("./D0:INT", $$"""{"mcv:elementCount":{{words + 1}}}""").Validate(settings), StringComparison.Ordinal);
            Assert.Null(Form("./M0:BOOL", $$"""{"mcv:elementCount":{{bits}}}""").Validate(settings));
            Assert.Contains("does not fit", Form("./M0:BOOL", $$"""{"mcv:elementCount":{{bits + 1}}}""").Validate(settings), StringComparison.Ordinal);
        }

        [Fact]
        public void Polling_time_and_timeout_have_defaults()
        {
            McForm form = Form("./D100:INT");
            Assert.Equal(1000, form.EffectivePollingTime);
            Assert.Equal(5000, form.EffectiveTimeout);
            Assert.Equal(20, form.MonitoringTimer);

            form = Form("./D100:INT", """{"mcv:pollingTime":250,"mcv:timeout":1001}""");
            Assert.Equal(250, form.EffectivePollingTime);
            Assert.Equal(5, form.MonitoringTimer);
        }

        [Theory]
        [InlineData("D100?4", "xsd:float", "D", 100u, "mcv:REAL", null)]
        [InlineData("D100", "xsd:float", "D", 100u, "mcv:REAL", null)]
        [InlineData("D100?8", "xsd:float", "D", 100u, "mcv:LREAL", null)]
        [InlineData("D100", "xsd:double", "D", 100u, "mcv:LREAL", null)]
        [InlineData("D200?2", "xsd:integer", "D", 200u, "mcv:INT", null)]
        [InlineData("W1A0?4", "xsd:integer", "W", 0x1A0u, "mcv:DINT", null)]
        [InlineData("d10", "xsd:integer", "D", 10u, "mcv:DINT", null)]
        [InlineData("x1f", "xsd:boolean", "X", 0x1Fu, "mcv:BOOL", null)]
        [InlineData("/M100", "xsd:boolean", "M", 100u, "mcv:BOOL", null)]
        [InlineData("D300?16", "xsd:string", "D", 300u, "mcv:STRING", 15L)]
        public void Legacy_forms_are_mapped_onto_the_binding(string href, string type, string device, uint number, string mcType, long? length)
        {
            McForm form = JsonConvert.DeserializeObject<McForm>($$"""{"href":"{{href}}","op":["readproperty"],"type":"{{type}}","pollingTime":500}""");

            Assert.True(form.IsLegacy);
            Assert.Null(form.Validate());
            Assert.Equal(device, form.Device);
            Assert.Equal(number, (uint)form.DeviceNumber.Value);
            Assert.Equal(mcType, form.Type);
            Assert.Equal(length, form.Length);
            Assert.Equal(500, form.EffectivePollingTime);
            Assert.Equal(McForm.OctetStream, form.ContentType);
        }

        [Theory]
        [InlineData("D5", "xsd:boolean")]
        [InlineData("D300", "xsd:string")]
        [InlineData("D300?1", "xsd:string")]
        [InlineData("K10", "xsd:boolean")]
        [InlineData("Q100?4", "xsd:float")]
        [InlineData("100?4", "xsd:float")]
        [InlineData("D100?3", "xsd:integer")]
        [InlineData("D100?2", "xsd:float")]
        [InlineData("D100?0", "xsd:float")]
        [InlineData("D100?abc", "xsd:float")]
        [InlineData("D100", "xsd:dateTime")]
        public void Legacy_forms_the_binding_cannot_express_are_rejected(string href, string type)
        {
            McForm form = JsonConvert.DeserializeObject<McForm>($$"""{"href":"{{href}}","op":["readproperty"],"type":"{{type}}"}""");

            Assert.NotNull(form.Validate());
        }

        [Fact]
        public void Thing_terms_select_the_message_format()
        {
            ThingDescription td = Td(Base, """ "mcv:series":"iQ-R","mcv:frame":"4E","mcv:dataCode":"ascii","mcv:ioNumber":992,"mcv:moduleStation":2, """);

            McSettings settings = McSettings.FromThingDescription(td);

            Assert.Equal(McSeries.IqR, settings.Series);
            Assert.Equal(McFrameFormat.Frame4E, settings.Frame);
            Assert.Equal(McDataCode.Ascii, settings.DataCode);
            Assert.Equal(992, settings.IoNumber);
            Assert.Equal(2, settings.ModuleStation);

            McSettings defaults = McSettings.FromThingDescription(Td(Base));
            Assert.Equal(McSeries.Q, defaults.Series);
            Assert.Equal(McFrameFormat.Frame3E, defaults.Frame);
            Assert.Equal(McDataCode.Binary, defaults.DataCode);
            Assert.Equal(1023, defaults.IoNumber);
            Assert.Equal(0, defaults.ModuleStation);

            McSettings octal = McSettings.FromThingDescription(Td(Base, """ "mcv:series":"iQ-F","mcv:dataCode":"asciiOctal", """));
            Assert.Equal(McDataCode.AsciiOctal, octal.DataCode);
            Assert.True(octal.IsAscii);
        }

        [Theory]
        [InlineData(""" "mcv:series":"FX", """)]
        [InlineData(""" "mcv:frame":"1E", """)]
        [InlineData(""" "mcv:dataCode":"hex", """)]
        [InlineData(""" "mcv:ioNumber":65536, """)]
        [InlineData(""" "mcv:moduleStation":-1, """)]
        [InlineData(""" "mcv:series":"iQ-F","mcv:frame":"4E", """)]
        [InlineData(""" "mcv:series":"Q","mcv:dataCode":"asciiOctal", """)]
        [InlineData(""" "mcv:dataCode":"asciiOctal", """)]
        public void Invalid_thing_terms_are_rejected(string terms)
        {
            Assert.Throws<ArgumentException>(() => McSettings.FromThingDescription(Td(Base, terms)));
        }

        // reading and writing

        [Theory]
        [MemberData(nameof(MessageFormats))]
        public async Task Every_type_round_trips_in_every_message_format(string frame, string dataCode)
        {
            FakeMcPlc plc = new(Settings(frame, dataCode));
            await using MitsubishiAsset asset = new(plc.Client());

            (string Address, object Value)[] values =
            [
                ("D0:WORD", (ushort)0xBEEF),
                ("D1:INT", (short)-5),
                ("D2:UINT", (ushort)65535),
                ("D4:DWORD", 0xDEADBEEFu),
                ("D6:DINT", -123456),
                ("D8:UDINT", 4000000000u),
                ("D10:REAL", 21.5f),
                ("D12:LREAL", Math.PI),
                ("D16:TIME", "PT1M30.5S"),
                ("D18:TIME", "-PT1S"),
                ("D20:STRING(10)", "Recipe A"),
                ("D30:WSTRING(5)", "Grüße"),
                ("M100:BOOL", true),
                ("X1F:BOOL", true),
                ("W1A0:DINT", -7),
                ("M200:DINT", 0x12345678)
            ];

            foreach ((string address, object value) in values)
            {
                AssetTag tag = Tag(address);
                await asset.WriteAsync(tag, value);
                Assert.Equal(value, await asset.ReadAsync(tag));
            }

            Assert.Equal(values.Length * 2, plc.Requests.Count);
            Assert.All(plc.Requests, r => Assert.Equal(20, r.Timer));
        }

        [Fact]
        public async Task Multi_word_values_are_stored_least_significant_word_first()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(Tag("D6:DINT"), 0x12345678);

            Assert.Equal(new ushort[] { 0x5678, 0x1234 }, plc.GetWords("D", 6, 2));
            Assert.Equal(new McRequest(McCommands.BatchWrite, McCommands.WordUnits, "D", 6, 2, 20), plc.Requests.Single());
        }

        [Fact]
        public async Task A_bool_is_accessed_in_bit_units()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(Tag("Y1F:BOOL"), true);
            Assert.True(plc.Bits[("Y", 0x1F)]);
            Assert.Equal(true, await asset.ReadAsync(Tag("Y1F:BOOL")));

            Assert.All(plc.Requests, r => Assert.Equal(McCommands.BitUnits, r.Subcommand));
            Assert.All(plc.Requests, r => Assert.Equal(1, r.Points));
        }

        [Fact]
        public async Task Other_types_in_a_bit_device_are_accessed_in_word_units_of_16_bits()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(Tag("M200:DINT"), 0x00010003);

            Assert.True(plc.Bits[("M", 200)]);
            Assert.True(plc.Bits[("M", 201)]);
            Assert.False(plc.Bits[("M", 202)]);
            Assert.True(plc.Bits[("M", 216)]);
            Assert.Equal(new McRequest(McCommands.BatchWrite, McCommands.WordUnits, "M", 200, 2, 20), plc.Requests.Single());
        }

        [Fact]
        public async Task Strings_hold_two_characters_per_word_low_byte_first()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(Tag("D300:STRING(15)"), "abc");

            Assert.Equal(new ushort[] { 0x6261, 0x0063, 0, 0, 0, 0, 0, 0 }, plc.GetWords("D", 300, 8));
            Assert.Equal(8, plc.Requests.Single().Points);
        }

        [Fact]
        public async Task Strings_end_at_the_first_zero_byte()
        {
            FakeMcPlc plc = new();
            plc.SetWords("D", 0, 0x6261, 0x7800, 0x7979);
            await using MitsubishiAsset asset = new(plc.Client());

            Assert.Equal("ab", await asset.ReadAsync(Tag("D0:STRING(5)")));
        }

        [Fact]
        public async Task Strings_are_shift_jis_encoded()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D300:STRING(4)");

            await asset.WriteAsync(tag, "温度");

            Assert.Equal(new ushort[] { 0xB789, 0x7893, 0 }, plc.GetWords("D", 300, 3));
            Assert.Equal("温度", await asset.ReadAsync(tag));
        }

        [Fact]
        public async Task Values_the_device_cannot_hold_never_reach_the_controller()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await Assert.ThrowsAsync<OverflowException>(() => asset.WriteAsync(Tag("D0:INT"), 40000));
            await Assert.ThrowsAsync<OverflowException>(() => asset.WriteAsync(Tag("D0:UINT"), -1));
            await Assert.ThrowsAsync<OverflowException>(() => asset.WriteAsync(Tag("D0:REAL"), 1e300));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("D300:STRING(15)"), "0123456789abcdef"));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("D300:STRING(15)"), "\U0001F600"));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("D300:WSTRING(2)"), "abc"));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("D0:TIME"), "PT0.0005S"));

            Assert.Empty(plc.Requests);
        }

        [Fact]
        public async Task Scale_and_offset_convert_between_controller_and_application_values()
        {
            FakeMcPlc plc = new();
            plc.SetWords("D", 0, 200);
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D0:INT", """{"mcv:scale":0.1,"mcv:offset":5}""");

            Assert.Equal(25.0, (double)await asset.ReadAsync(tag), 10);

            await asset.WriteAsync(tag, 30.0);
            Assert.Equal(250, plc.GetWords("D", 0, 1)[0]);

            await asset.WriteAsync(tag, 1e9);
            Assert.Equal((ushort)short.MaxValue, plc.GetWords("D", 0, 1)[0]);
        }

        [Fact]
        public async Task End_codes_are_reported_and_keep_the_connection()
        {
            FakeMcPlc plc = new() { EndCode = 0xC051 };
            await using MitsubishiAsset asset = new(plc.Client());

            McProtocolException read = await Assert.ThrowsAsync<McProtocolException>(() => asset.ReadAsync(Tag("D100:REAL")));
            Assert.Equal(0xC051, read.EndCode);
            Assert.Contains("0xC051", read.Message, StringComparison.Ordinal);
            await Assert.ThrowsAsync<McProtocolException>(() => asset.WriteAsync(Tag("M0:BOOL"), true));

            Assert.True(asset.IsConnected);
            Assert.Equal(1, plc.Connections);
        }

        [Theory]
        [InlineData("binary")]
        [InlineData("ascii")]
        public async Task End_codes_with_error_information_are_read_completely(string dataCode)
        {
            FakeMcPlc plc = new(Settings("4E", dataCode)) { EndCode = 0xC056 };
            await using MitsubishiAsset asset = new(plc.Client());

            await Assert.ThrowsAsync<McProtocolException>(() => asset.ReadAsync(Tag("D100:INT")));
            plc.EndCode = 0;
            plc.SetWords("D", 100, 7);

            Assert.Equal((short)7, await asset.ReadAsync(Tag("D100:INT")));
        }

        [Fact]
        public async Task A_controller_that_does_not_answer_times_out_and_the_connection_is_reopened()
        {
            FakeMcPlc plc = new() { Silent = true };
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D0:INT", """{"mcv:timeout":300}""");

            await Assert.ThrowsAsync<TimeoutException>(() => asset.ReadAsync(tag));
            Assert.False(asset.IsConnected);
            Assert.Equal(2, plc.Requests.Single().Timer);

            // the default timeout, so that a slow test runner cannot time out the read on the new connection
            plc.Silent = false;
            Assert.Equal((short)0, await asset.ReadAsync(Tag("D0:INT")));
            Assert.True(asset.IsConnected);
            Assert.Equal(2, plc.Connections);
        }

        [Fact]
        public async Task Requests_go_to_the_route_of_the_endpoint()
        {
            FakeMcPlc plc = new(new McSettings { IoNumber = 0x03E0, ModuleStation = 3 });
            await using MitsubishiAsset asset = new(plc.Client(new McEndpoint { Host = "plc", Port = 5007, Network = 1, Station = 2 }));

            await asset.ReadAsync(Tag("D0:INT"));

            Assert.Equal((1, 2, 0x03E0, 3), plc.Destinations.Single());
            Assert.Equal("mc://plc:5007/1,2/", asset.GetRemoteEndpoint());
        }

        [Fact]
        public async Task Read_and_write_fail_when_not_connected()
        {
            MitsubishiAsset asset = new();

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(Tag("D100:REAL")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag("D100:REAL"), 1.0f));
            Assert.False(asset.IsConnected);
            Assert.Equal(string.Empty, asset.GetRemoteEndpoint());
        }

        [Fact]
        public async Task Tags_created_before_the_binding_are_still_served()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(LegacyTag("D100?4", "Float"), 21.5f);
            Assert.Equal(21.5f, await asset.ReadAsync(LegacyTag("D100?4", "Float")));
            await asset.WriteAsync(LegacyTag("x1f", "Boolean"), true);
            Assert.True(plc.Bits[("X", 0x1F)]);

            await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(LegacyTag("D5", "Boolean")));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(LegacyTag("K10", "Boolean")));
            Assert.Equal(3, plc.Requests.Count);
        }

        [Fact]
        public async Task Connect_reaches_the_controller_and_reconnect_keeps_the_route()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                await using MitsubishiAsset asset = new();

                await asset.ConnectAsync(new McEndpoint { Host = "127.0.0.1", Port = port, Network = 1, Station = 2 });
                Assert.True(asset.IsConnected);

                string remote = asset.GetRemoteEndpoint();
                Assert.Equal($"mc://127.0.0.1:{port}/1,2/", remote);
                Assert.True(Uri.TryCreate(remote, UriKind.Absolute, out Uri uri));

                await asset.DisconnectAsync();
                Assert.False(asset.IsConnected);

                await asset.ConnectAsync(uri.Host, uri.Port);
                Assert.True(asset.IsConnected);
                Assert.Equal(remote, asset.GetRemoteEndpoint());
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task A_failed_connect_leaves_the_asset_disconnected()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            await using MitsubishiAsset asset = new();

            await asset.ConnectAsync("127.0.0.1", port);

            Assert.False(asset.IsConnected);
            Assert.Equal($"mc://127.0.0.1:{port}/0,255/", asset.GetRemoteEndpoint());
        }

        // driver

        [Fact]
        public async Task Driver_uses_the_binding_namespace()
        {
            MitsubishiProtocolDriver driver = new();

            Assert.Equal("mc", driver.Scheme);
            Assert.Equal("https://www.w3.org/2026/wot/mc", driver.WoTBindingUri);
            Assert.Equal(new[] { "mcp" }, driver.SchemeAliases);
            Assert.Empty(await driver.DiscoverAsync());
        }

        [Theory]
        [InlineData("mc://192.168.3.39:5007/0,255/")]
        [InlineData("mcp://192.168.3.39:5007")]
        public void The_registry_routes_the_scheme_and_the_legacy_scheme_to_the_driver(string uri)
        {
            MitsubishiProtocolDriver driver = new();
            ProtocolDriverRegistry registry = new();
            registry.Register(driver);

            Assert.True(registry.TryGetByUri(uri, out IProtocolDriver found));
            Assert.Same(driver, found);
        }

        [Fact]
        public void CreateTag_reads_thing_descriptions_written_for_the_drafts_of_the_binding()
        {
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(
                """{"@context":["https://www.w3.org/2022/wot/td/v1.1",{"mcpv":"https://www.w3.org/2026/wot/mcp"}],"name":"plc","mcpv:series":"iQ-F","base":"mcp://192.168.3.39:5007/0,255/","properties":{}}""");

            AssetTag tag = CreateTag(td, """{"href":"./X17:BOOL","op":["readproperty","observeproperty"],"contentType":"application/octet-stream","mcpv:type":"mcpv:BOOL","mcpv:pollingTime":250}""");

            JObject form = JObject.Parse(tag.Address);
            Assert.Equal("X17:BOOL", (string)form["href"]);
            Assert.Equal("mcv:BOOL", (string)form["mcv:type"]);
            Assert.Null(form["mcpv:type"]);
            Assert.Equal("BOOL", tag.Type);
            Assert.Equal(250, tag.PollingInterval);
            Assert.Equal(McSeries.IqF, McSettings.FromThingDescription(td).Series);

            // X18 is no device number on iQ-F, whose X and Y numbers are octal, so the draft series term is honoured
            Assert.Throws<ArgumentException>(() => CreateTag(td, """{"href":"./X18:BOOL","op":["readproperty"],"contentType":"application/octet-stream","mcpv:type":"mcpv:BOOL"}"""));
        }

        [Fact]
        public void CreateTag_reads_structure_definitions_written_for_the_drafts_of_the_binding()
        {
            string form = """
                {"href":"./D2000","op":["readproperty"],"contentType":"application/octet-stream",
                 "mcpv:structureDefinition":{"mcpv:typeName":"stValve","mcpv:wordSize":2,"mcpv:fields":[
                   {"mcpv:name":"Open","mcpv:type":"mcpv:BOOL","mcpv:wordOffset":0,"mcpv:bitOffset":3},
                   {"mcpv:name":"Position","mcpv:type":"mcpv:INT","mcpv:wordOffset":1}]}}
                """;

            AssetTag tag = CreateTag(Td("mcp://192.168.3.39:5007/0,255/"), form);

            JObject stored = JObject.Parse(tag.Address);
            Assert.Equal("stValve", tag.Type);
            Assert.Equal("mcv:BOOL", (string)stored["mcv:structureDefinition"]["mcv:fields"][0]["mcv:type"]);
            Assert.Equal(3, (int)stored["mcv:structureDefinition"]["mcv:fields"][0]["mcv:bitOffset"]);
        }

        [Fact]
        public void Binding_terms_win_over_their_draft_spelling()
        {
            JObject form = JObject.Parse("""{"href":"./D100:INT","mcv:type":"mcv:INT","mcpv:type":"mcpv:REAL","mcpv:scale":0.5,"description":"mcpvx:none"}""");

            McForm.UpgradeDraftTerms(form);

            Assert.Equal("mcv:INT", (string)form["mcv:type"]);
            Assert.Null(form["mcpv:type"]);
            Assert.Equal(0.5, (double)form["mcv:scale"]);
            Assert.Equal("mcpvx:none", (string)form["description"]);
            Assert.Equal(new[] { "href", "mcv:type", "mcv:scale", "description" }, form.Properties().Select(p => p.Name));
            Assert.True(McDataTypes.TryParse("mcpv:LREAL", out McDataType type));
            Assert.Equal(McDataType.LREAL, type);
        }

        [Fact]
        public async Task Browsing_is_not_supported_but_the_endpoint_is_still_checked()
        {
            NotImplementedException notImplemented = await Assert.ThrowsAsync<NotImplementedException>(() => new MitsubishiProtocolDriver().BrowseAndGenerateTDAsync("plc", "mc://192.168.3.39:5007"));
            Assert.False(string.IsNullOrWhiteSpace(notImplemented.Message));

            Exception invalid = await Assert.ThrowsAnyAsync<Exception>(() => new MitsubishiProtocolDriver().BrowseAndGenerateTDAsync("plc", "mc://192.168.3.39"));
            Assert.IsNotType<NotImplementedException>(invalid);
        }

        [Fact]
        public void CreateTag_stores_the_normalized_form()
        {
            AssetTag tag = CreateTag(Td(Base), """{"href":"./W1a0:DINT","op":["readproperty","observeproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:DINT","mcv:pollingTime":250}""");

            JObject form = JObject.Parse(tag.Address);
            Assert.Equal("W1A0:DINT", (string)form["href"]);
            Assert.Equal("mcv:DINT", (string)form["mcv:type"]);
            Assert.Equal("DINT", tag.Type);
            Assert.Equal(250, tag.PollingInterval);
        }

        [Fact]
        public void CreateTag_maps_legacy_forms_onto_the_binding()
        {
            AssetTag tag = CreateTag(Td("mcp://192.168.3.39:5007"), """{"href":"D100?4","op":["readproperty","observeproperty"],"type":"xsd:float","pollingTime":500}""");

            JObject form = JObject.Parse(tag.Address);
            Assert.Equal("D100:REAL", (string)form["href"]);
            Assert.Equal("mcv:REAL", (string)form["mcv:type"]);
            Assert.Equal("D", (string)form["mcv:device"]);
            Assert.Equal(100, (int)form["mcv:deviceNumber"]);
            Assert.Equal(McForm.OctetStream, (string)form["contentType"]);
            Assert.Null(form["type"]);
            Assert.Equal("REAL", tag.Type);
            Assert.Equal(500, tag.PollingInterval);
        }

        [Fact]
        public void CreateTag_writes_device_numbers_in_the_notation_of_the_series()
        {
            ThingDescription td = Td(Base, """ "mcv:series":"iQ-F", """);

            Assert.Equal("X17:BOOL", (string)JObject.Parse(CreateTag(td, BindingForm("./X17:BOOL")).Address)["href"]);
            Assert.Throws<ArgumentException>(() => CreateTag(td, BindingForm("./X18:BOOL")));
        }

        [Fact]
        public void CreateTag_checks_device_numbers_against_the_data_code()
        {
            Assert.Throws<ArgumentException>(() => CreateTag(Td(Base, """ "mcv:dataCode":"ascii", """), BindingForm("./D1000000:INT")));
            Assert.NotNull(CreateTag(Td(Base), BindingForm("./D1000000:INT")));
        }

        [Theory]
        [InlineData(Base, """{"href":"D100:INT","op":["readproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""")]
        [InlineData(Base, """{"href":"./D100:INT?x","op":["readproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""")]
        [InlineData(Base, """{"href":"mc://192.168.3.40:5007/0,255/D100:INT","op":["readproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""")]
        [InlineData(Base, """{"href":"mc://192.168.3.39:5007/1,2/D100:INT","op":["readproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""")]
        [InlineData("mc://192.168.3.39:5007/0,255", """{"href":"./D100:INT","op":["readproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""")]
        [InlineData("mc://192.168.3.39", """{"href":"./D100:INT","op":["readproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""")]
        [InlineData(Base, """{"href":"./D100:BOOL","op":["readproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:BOOL"}""")]
        [InlineData(Base, """{"href":"./D100:INT","op":["invokeaction"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""")]
        [InlineData(Base, """{"href":"D5","op":["readproperty"],"type":"xsd:boolean"}""")]
        [InlineData(Base, """{"href":"D300","op":["readproperty"],"type":"xsd:string"}""")]
        public void CreateTag_rejects_forms_that_break_the_binding(string baseUri, string form)
        {
            Assert.Throws<ArgumentException>(() => CreateTag(Td(baseUri), form));
        }

        [Fact]
        public void CreateTag_accepts_absolute_hrefs_to_the_device()
        {
            AssetTag tag = CreateTag(Td(Base), BindingForm("mc://192.168.3.39:5007/0,255/D100:INT"));

            Assert.Equal("D100:INT", (string)JObject.Parse(tag.Address)["href"]);
        }

        [Fact]
        public void CreateTag_rejects_invalid_thing_terms()
        {
            Assert.Throws<ArgumentException>(() => CreateTag(Td(Base, """ "mcv:series":"FX", """), BindingForm("./D100:INT")));
        }

        [Fact]
        public void CreateTag_checks_the_property_of_the_form()
        {
            string form = """{"href":"./D100:INT","op":["readproperty","writeproperty"],"contentType":"application/octet-stream","mcv:type":"mcv:INT"}""";
            ThingDescription readOnly = Td(Base, properties: $$$"""{"Level":{"type":"integer","readOnly":true,"forms":[{{{form}}}]}}""");
            ThingDescription array = Td(Base, properties: $$$"""{"Level":{"type":"array","forms":[{{{form}}}]}}""");
            ThingDescription writable = Td(Base, properties: $$$"""{"Level":{"type":"integer","forms":[{{{form}}}]}}""");

            Assert.Contains("readOnly", Assert.Throws<ArgumentException>(() => new MitsubishiProtocolDriver().CreateTag(readOnly, form, "plc", 1, "plc:Level", null, null)).Message, StringComparison.Ordinal);
            Assert.Contains("array", Assert.Throws<ArgumentException>(() => new MitsubishiProtocolDriver().CreateTag(array, form, "plc", 1, "plc:Level", null, null)).Message, StringComparison.Ordinal);
            Assert.NotNull(new MitsubishiProtocolDriver().CreateTag(writable, form, "plc", 1, "plc:Level", null, null));
        }

        [Fact]
        public async Task Tags_created_by_the_driver_are_served_by_the_asset()
        {
            ThingDescription td = Td(Base, """ "mcv:series":"iQ-F","mcv:frame":"3E","mcv:dataCode":"asciiOctal", """);
            AssetTag tag = CreateTag(td, BindingForm("./Y17:BOOL"));
            FakeMcPlc plc = new(McSettings.FromThingDescription(td));
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(tag, true);

            Assert.True(plc.Bits[("Y", 15)]);
            Assert.Equal(true, await asset.ReadAsync(tag));
        }

        [Fact]
        public async Task The_sample_thing_description_is_served_by_the_driver()
        {
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(
                File.ReadAllText(FindRepositoryFile(Path.Combine("Samples", "Mitsubishi_MC_PLC.td.jsonld"))));
            MitsubishiProtocolDriver driver = new();
            McEndpoint endpoint = MitsubishiProtocolDriver.ParseEndpoint(td.Base);
            Assert.Equal("192.168.178.3", endpoint.Host);
            Assert.Equal(4999, endpoint.Port);

            FakeMcPlc plc = new(McSettings.FromThingDescription(td));
            await using MitsubishiAsset asset = new(plc.Client(endpoint));
            Assert.NotEmpty(td.Properties);

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value.Forms)
                {
                    AssetTag tag = driver.CreateTag(td, form, td.Name, 1, property.Key, null, null);
                    object read = await asset.ReadAsync(tag);
                    Assert.NotNull(read);

                    if (property.Value.Type == TypeEnum.Array)
                    {
                        Assert.Equal(property.Value.MaxItems, Assert.IsAssignableFrom<Array>(read).Length);
                    }

                    if (!property.Value.ReadOnly)
                    {
                        object value = tag.Type switch
                        {
                            "REAL" => 21.5f,
                            "INT" => (short)42,
                            "DINT" => 42,
                            "BOOL" => true,
                            _ => "Recipe A"
                        };

                        await asset.WriteAsync(tag, value);
                        Assert.Equal(value, await asset.ReadAsync(tag));
                    }
                }
            }
        }

        [Fact]
        public async Task A_thing_model_generated_from_a_GX_Works3_label_export_is_served_by_the_driver()
        {
            string export = Path.Combine(AppContext.BaseDirectory, "TestData", "GX_Works3_Sample_Labels.csv");
            ThingDescription td = Opc.Ua.Edge.Translator.Tests.GxWorks3LabelImporterTests.Onboard(
                Opc.Ua.Edge.Translator.Tools.GxWorks3LabelImporter.Import(export));
            MitsubishiProtocolDriver driver = new();
            FakeMcPlc plc = new(McSettings.FromThingDescription(td));
            await using MitsubishiAsset asset = new(plc.Client(MitsubishiProtocolDriver.ParseEndpoint(td.Base)));

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                object form = Assert.Single(property.Value.Forms);
                McForm mcForm = JObject.FromObject(form).ToObject<McForm>();
                AssetTag tag = driver.CreateTag(td, form, td.Name, 1, property.Key, null, null);
                Assert.NotNull(await asset.ReadAsync(tag));
                if (property.Value.ReadOnly)
                {
                    continue;
                }

                int count = (int)(mcForm.ElementCount ?? 1);
                object value = mcForm.DataType switch
                {
                    McDataType.BOOL when mcForm.ElementCount.HasValue => Enumerable.Range(0, count).Select(i => i % 3 == 0).ToArray(),
                    McDataType.BOOL => true,
                    McDataType.INT when mcForm.ElementCount.HasValue => Enumerable.Range(0, count).Select(i => (short)(i - 5)).ToArray(),
                    McDataType.INT => (short)-42,
                    McDataType.REAL when mcForm.ElementCount.HasValue => Enumerable.Range(0, count).Select(i => i + 0.5f).ToArray(),
                    McDataType.REAL => 21.5f,
                    McDataType.DWORD => 4000000000u,
                    McDataType.TIME => "PT1.5S",
                    McDataType.WSTRING => "Operator \u6E29\u5EA6",
                    _ => "Recipe A"
                };

                await asset.WriteAsync(tag, value);
                Assert.Equal(value, await asset.ReadAsync(tag));
            }
        }

        // arrays and structures

        [Theory]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:INT","mcv:wordOffset":0}""", 1, null)]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:DINT","mcv:wordOffset":0}""", 1, "beyond mcv:wordSize")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:INT","mcv:wordOffset":0},{"mcv:name":"B","mcv:type":"mcv:INT","mcv:wordOffset":0}""", 2, "overlap")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:BOOL","mcv:wordOffset":0},{"mcv:name":"B","mcv:type":"mcv:INT","mcv:wordOffset":0}""", 1, "overlap")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":15},{"mcv:name":"B","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":14}""", 1, null)]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":14,"mcv:elementCount":2},{"mcv:name":"B","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":15}""", 1, "overlap")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":12,"mcv:elementCount":5}""", 1, "beyond mcv:wordSize")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:BOOL","mcv:wordOffset":0,"mcv:bitOffset":16}""", 1, "0 to 15")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:INT","mcv:wordOffset":0,"mcv:bitOffset":0}""", 1, "applies only to mcv:BOOL")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:STRING","mcv:wordOffset":0}""", 4, "mcv:length is required")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:STRING","mcv:wordOffset":0,"mcv:length":6}""", 4, null)]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:STRING","mcv:wordOffset":0,"mcv:length":6,"mcv:elementCount":2}""", 8, null)]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:INT","mcv:wordOffset":0,"mcv:length":6}""", 4, "mcv:length applies only")]
        [InlineData("""{"mcv:name":"1A","mcv:type":"mcv:INT","mcv:wordOffset":0}""", 1, "label name")]
        [InlineData("""{"mcv:name":"温度","mcv:type":"mcv:INT","mcv:wordOffset":0}""", 1, null)]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:INT","mcv:wordOffset":0},{"mcv:name":"a","mcv:type":"mcv:INT","mcv:wordOffset":1}""", 2, "more than one field")]
        [InlineData("""{"mcv:name":"A","mcv:wordOffset":0}""", 1, "Exactly one")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:INT"}""", 1, "mcv:wordOffset is required")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:LINT","mcv:wordOffset":0}""", 4, "not supported")]
        [InlineData("""{"mcv:name":"A","mcv:type":"mcv:INT","mcv:wordOffset":0}""", 961, "at most 960")]
        [InlineData("""{"mcv:name":"S","mcv:wordOffset":1,"mcv:elementCount":2,"mcv:structureDefinition":""" + State + "}", 7, null)]
        [InlineData("""{"mcv:name":"S","mcv:wordOffset":2,"mcv:elementCount":2,"mcv:structureDefinition":""" + State + "}", 7, "beyond mcv:wordSize")]
        public void Structure_definitions_are_checked_against_the_binding(string fields, int wordSize, string problem)
        {
            string definition = $$"""{"mcv:typeName":"stTest","mcv:wordSize":{{wordSize}},"mcv:fields":[{{fields}}]}""";
            string result = Form("./D0", $$"""{"mcv:structureDefinition":{{definition}}}""").Validate();

            if (problem == null)
            {
                Assert.Null(result);
            }
            else
            {
                Assert.Contains(problem, result, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void Structure_definitions_nest_at_most_32_levels_deep()
        {
            // built in the object model: a Thing Description this deep exceeds the JSON reader's default depth
            Assert.Null(Nested(McStructureDefinition.MaxDepth).Validate());
            Assert.Contains("32 levels", Nested(McStructureDefinition.MaxDepth + 1).Validate(), StringComparison.Ordinal);
            Assert.Equal(McStructureDefinition.MaxDepth, Nested(McStructureDefinition.MaxDepth).SelfAndNested().Count());

            McForm form = Form("./D0", """{"mcv:structureDefinition":{"mcv:typeName":"s","mcv:wordSize":1,"mcv:fields":[{"mcv:name":"v","mcv:type":"mcv:INT","mcv:wordOffset":0}]}}""");
            form.StructureDefinition = Nested(McStructureDefinition.MaxDepth + 1);
            Assert.Contains("32 levels", form.Validate(), StringComparison.Ordinal);

            static McStructureDefinition Nested(int levels)
            {
                McStructureDefinition definition = new()
                {
                    TypeName = "s1",
                    WordSize = 1,
                    Fields = [new McFieldDefinition { Name = "v", Type = "mcv:INT", WordOffset = 0 }]
                };

                for (int level = 2; level <= levels; level++)
                {
                    definition = new()
                    {
                        TypeName = $"s{level}",
                        WordSize = 1,
                        Fields = [new McFieldDefinition { Name = "v", WordOffset = 0, StructureDefinition = definition }]
                    };
                }

                return definition;
            }
        }

        [Fact]
        public async Task An_array_of_words_is_transferred_with_one_request()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D100:INT", """{"mcv:elementCount":3}""");

            await asset.WriteAsync(tag, new object[] { 1, -2, 3L });

            Assert.Equal(new ushort[] { 1, 0xFFFE, 3 }, plc.GetWords("D", 100, 3));
            Assert.Equal(new short[] { 1, -2, 3 }, Assert.IsType<short[]>(await asset.ReadAsync(tag)));
            Assert.Equal(new McRequest(McCommands.BatchWrite, McCommands.WordUnits, "D", 100, 3, 20), plc.Requests[0]);
            Assert.Equal(new McRequest(McCommands.BatchRead, McCommands.WordUnits, "D", 100, 3, 20), plc.Requests[1]);
        }

        [Fact]
        public async Task Multi_word_elements_follow_each_other()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D200:REAL", """{"mcv:elementCount":2}""");

            await asset.WriteAsync(tag, new JArray(1.5, -2.25));

            Assert.Equal(new float[] { 1.5f, -2.25f }, Assert.IsType<float[]>(await asset.ReadAsync(tag)));
            Assert.Equal(new ushort[] { 0x0000, 0x3FC0, 0x0000, 0xC010 }, plc.GetWords("D", 200, 4));
            Assert.Equal(4, plc.Requests[0].Points);
        }

        [Fact]
        public async Task An_array_of_bools_is_transferred_in_bit_units()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("M10:BOOL", """{"mcv:elementCount":3}""");

            await asset.WriteAsync(tag, new[] { true, false, true });

            Assert.True(plc.Bits[("M", 10)]);
            Assert.False(plc.Bits[("M", 11)]);
            Assert.True(plc.Bits[("M", 12)]);
            Assert.Equal(new[] { true, false, true }, Assert.IsType<bool[]>(await asset.ReadAsync(tag)));
            Assert.All(plc.Requests, r => Assert.Equal(McCommands.BitUnits, r.Subcommand));
            Assert.All(plc.Requests, r => Assert.Equal(3, r.Points));
        }

        [Fact]
        public async Task Strings_of_an_array_have_the_stride_of_their_declared_length()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D300:STRING(3)", """{"mcv:elementCount":2}""");

            await asset.WriteAsync(tag, new[] { "ab", "cde" });

            Assert.Equal(new ushort[] { 0x6261, 0x0000, 0x6463, 0x0065 }, plc.GetWords("D", 300, 4));
            Assert.Equal(new[] { "ab", "cde" }, Assert.IsType<string[]>(await asset.ReadAsync(tag)));
        }

        [Fact]
        public async Task Scale_and_offset_apply_to_each_element()
        {
            FakeMcPlc plc = new();
            plc.SetWords("D", 0, 100, 200);
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = Tag("D0:INT", """{"mcv:elementCount":2,"mcv:scale":0.1}""");

            Assert.Equal(new[] { 10.0, 20.0 }, Assert.IsType<double[]>(await asset.ReadAsync(tag)));

            await asset.WriteAsync(tag, new[] { 1.5, 2.5 });
            Assert.Equal(new ushort[] { 15, 25 }, plc.GetWords("D", 0, 2));
        }

        [Fact]
        public async Task Arrays_are_only_written_as_a_whole()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("D0:INT", """{"mcv:elementCount":3}"""), new[] { 1, 2 }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("D0:INT", """{"mcv:elementCount":3}"""), 1));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("M0:BOOL", """{"mcv:elementCount":2}"""), new[] { true }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("D0:INT"), new[] { 1, 2 }));
            await Assert.ThrowsAsync<OverflowException>(() => asset.WriteAsync(Tag("D0:INT", """{"mcv:elementCount":2}"""), new[] { 1, 40000 }));

            Assert.Empty(plc.Requests);
        }

        [Fact]
        public async Task A_structure_is_read_with_one_request_in_word_units()
        {
            FakeMcPlc plc = new();
            plc.SetWords("D", 2000, 0x0000, 0x4120, 0x0002, 0xFFFF, 0x5678, 0x1234, 7, 0xFFF9);
            await using MitsubishiAsset asset = new(plc.Client());

            Dictionary<string, object> motor = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(StructureTag("./D2000")));

            Assert.Equal(10f, motor["Speed"]);
            Assert.Equal(false, motor["Running"]);
            Assert.Equal(true, motor["Fault"]);
            Dictionary<string, object> state = Assert.IsType<Dictionary<string, object>>(motor["State"]);
            Assert.Equal((short)-1, state["Mode"]);
            Assert.Equal(0x12345678u, state["ErrorCode"]);
            Assert.Equal(new short[] { 7, -7 }, motor["Setpoints"]);
            Assert.Equal(new McRequest(McCommands.BatchRead, McCommands.WordUnits, "D", 2000, 8, 20), plc.Requests.Single());
        }

        [Fact]
        public async Task Writing_some_fields_of_a_structure_keeps_the_others()
        {
            FakeMcPlc plc = new();
            plc.SetWords("D", 2000, 0x0000, 0x4120, 0xFF01, 0xFFFF, 0x5678, 0x1234, 7, 0xFFF9);
            await using MitsubishiAsset asset = new(plc.Client());

            await asset.WriteAsync(StructureTag("./D2000"), JObject.Parse("""{"running":false,"Fault":true,"State":{"Mode":3}}"""));

            Assert.Equal(new ushort[] { 0x0000, 0x4120, 0xFF02, 3, 0x5678, 0x1234, 7, 0xFFF9 }, plc.GetWords("D", 2000, 8));
            Assert.Equal(new McRequest(McCommands.BatchRead, McCommands.WordUnits, "D", 2000, 8, 20), plc.Requests[0]);
            Assert.Equal(new McRequest(McCommands.BatchWrite, McCommands.WordUnits, "D", 2000, 8, 20), plc.Requests[1]);
        }

        [Fact]
        public async Task Structure_values_that_do_not_fit_never_reach_the_controller()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = StructureTag("./D2000");

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new Dictionary<string, object> { ["Torque"] = 1 }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new Dictionary<string, object> { ["Setpoints"] = new[] { 1 } }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, """{"State":{"Mode":40000}}"""));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, 42));

            Assert.Empty(plc.Requests);
        }

        [Fact]
        public async Task A_structure_is_written_from_its_opc_ua_binary_body()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = StructureTag("./D500", State);

            byte[] body = [.. BitConverter.GetBytes((short)-5), .. BitConverter.GetBytes(0xCAFEu)];
            await asset.WriteAsync(tag, body);

            Assert.Equal(new ushort[] { 0xFFFB, 0xCAFE, 0 }, plc.GetWords("D", 500, 3));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, body[..5]));
        }

        [Fact]
        public async Task An_array_of_structures_has_the_stride_of_the_word_size()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = StructureTag("./D600", State, """{"mcv:elementCount":2}""");

            await asset.WriteAsync(tag, JArray.Parse("""[{"Mode":1,"ErrorCode":2},{"Mode":3}]"""));

            Assert.Equal(new ushort[] { 1, 2, 0, 3, 0, 0 }, plc.GetWords("D", 600, 6));
            Dictionary<string, object>[] states = Assert.IsType<Dictionary<string, object>[]>(await asset.ReadAsync(tag));
            Assert.Equal((short)3, states[1]["Mode"]);
            Assert.Equal(6, plc.Requests.Last().Points);
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, JArray.Parse("""[{"Mode":1}]""")));
        }

        [Fact]
        public async Task A_structure_in_a_bit_device_is_read_in_words_of_16_bits()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag tag = StructureTag("./M100", State);

            await asset.WriteAsync(tag, new Dictionary<string, object> { ["Mode"] = 5 });

            Assert.True(plc.Bits[("M", 100)]);
            Assert.False(plc.Bits[("M", 101)]);
            Assert.True(plc.Bits[("M", 102)]);
            Assert.Equal((short)5, Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag))["Mode"]);
            Assert.All(plc.Requests, r => Assert.Equal(McCommands.WordUnits, r.Subcommand));
        }

        [Fact]
        public void CreateTag_checks_array_and_structure_properties()
        {
            string array = FormJson("./D100:INT", """{"mcv:elementCount":3}""").ToString(Formatting.None);
            string structure = FormJson("./D2000", """{"mcv:structureDefinition":""" + Motor + "}").ToString(Formatting.None);

            AssetTag levels = CreateTag(Td(Base, properties: $$$"""{"value":{"type":"array","items":{"type":"integer"},"minItems":3,"maxItems":3,"forms":[{{{array}}}]}}"""), array);
            Assert.Equal("INT", levels.Type);
            Assert.Equal(3, (int)JObject.Parse(levels.Address)["mcv:elementCount"]);

            AssetTag motor = CreateTag(Td(Base, properties: $$$"""{"value":{"type":"object","forms":[{{{structure}}}]}}"""), structure);
            Assert.Equal("stMotor", motor.Type);
            Assert.Equal("D2000", (string)JObject.Parse(motor.Address)["href"]);
            Assert.Equal("stState", (string)JObject.Parse(motor.Address).SelectToken("['mcv:structureDefinition']['mcv:fields'][3]['mcv:structureDefinition']['mcv:typeName']"));

            Assert.Contains("minItems", Assert.Throws<ArgumentException>(() => CreateTag(Td(Base, properties: $$$"""{"value":{"type":"array","minItems":2,"forms":[{{{array}}}]}}"""), array)).Message, StringComparison.Ordinal);
            Assert.Contains("type array", Assert.Throws<ArgumentException>(() => CreateTag(Td(Base, properties: $$$"""{"value":{"type":"integer","forms":[{{{array}}}]}}"""), array)).Message, StringComparison.Ordinal);
            Assert.Contains("needs mcv:elementCount", Assert.Throws<ArgumentException>(() => CreateTag(Td(Base, properties: $$$"""{"value":{"type":"array","forms":[{{{BindingForm("./D100:INT")}}}]}}"""), BindingForm("./D100:INT"))).Message, StringComparison.Ordinal);
            Assert.Contains("type object", Assert.Throws<ArgumentException>(() => CreateTag(Td(Base, properties: $$$"""{"value":{"type":"number","forms":[{{{structure}}}]}}"""), structure)).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void CreateTag_requires_one_layout_per_structure_type()
        {
            string motor = FormJson("./D2000", """{"mcv:structureDefinition":""" + Motor + "}").ToString(Formatting.None);
            string other = FormJson("./D3000", """{"mcv:structureDefinition":""" + State.Replace("\"mcv:wordSize\":3", "\"mcv:wordSize\":4", StringComparison.Ordinal) + "}").ToString(Formatting.None);
            string same = FormJson("./D4000", """{"mcv:structureDefinition":""" + State + "}").ToString(Formatting.None);

            ThingDescription consistent = Td(Base, properties: $$$"""{"Motor":{"type":"object","forms":[{{{motor}}}]},"State":{"type":"object","forms":[{{{same}}}]}}""");
            ThingDescription conflicting = Td(Base, properties: $$$"""{"Motor":{"type":"object","forms":[{{{motor}}}]},"State":{"type":"object","forms":[{{{other}}}]}}""");

            Assert.NotNull(new MitsubishiProtocolDriver().CreateTag(consistent, same, "plc", 1, "plc:State", null, null));
            Assert.Contains("different layouts", Assert.Throws<ArgumentException>(() => new MitsubishiProtocolDriver().CreateTag(conflicting, motor, "plc", 1, "plc:Motor", null, null)).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void RegisterStructureTypes_ignores_missing_inputs()
        {
            MitsubishiProtocolDriver driver = new();

            driver.RegisterStructureTypes(null, null);
            driver.RegisterStructureTypes(Td(Base), null);
        }

        // helpers

        private static McEndpoint Route() => new() { Host = "plc", Port = 5007 };

        private static McDevice Device(string name)
        {
            Assert.True(McDevice.TryGet(name, out McDevice device));
            return device;
        }

        private static byte[] Bytes(string hex) => hex.Split(' ').Select(b => byte.Parse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();

        private static McSettings Settings(string frame, string dataCode, string series = "Q")
        {
            Assert.Null(McSettings.TryRead(
                new Dictionary<string, object> { [McSettings.FrameTerm] = frame, [McSettings.DataCodeTerm] = dataCode, [McSettings.SeriesTerm] = series },
                out McSettings settings));
            return settings;
        }

        /// <summary>A binding form for the address, with the type of the address; <paramref name="terms"/> adds or replaces terms.</summary>
        private static JObject FormJson(string href, string terms = null)
        {
            string type = href.Substring(href.LastIndexOf(':') + 1);
            int parenthesis = type.IndexOf('(');
            if (parenthesis >= 0)
            {
                type = type.Substring(0, parenthesis);
            }

            JObject form = new()
            {
                ["href"] = href,
                ["op"] = new JArray("readproperty", "writeproperty", "observeproperty"),
                ["contentType"] = McForm.OctetStream
            };

            if (href.Contains(':', StringComparison.Ordinal))
            {
                form["mcv:type"] = "mcv:" + type;
            }

            if (terms != null)
            {
                foreach (JProperty term in JObject.Parse(terms).Properties())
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
            }

            return form;
        }

        private static McForm Form(string href, string terms = null) => FormJson(href, terms).ToObject<McForm>();

        private static string BindingForm(string href) => FormJson(href).ToString(Formatting.None);

        private static AssetTag Tag(string address, string terms = null) => new()
        {
            Name = "tag",
            Address = FormJson("./" + address, terms).ToString(Formatting.None),
            Type = "tag"
        };

        private static AssetTag StructureTag(string href, string definition = Motor, string terms = null)
        {
            JObject form = FormJson(href, terms);
            form["mcv:structureDefinition"] = JObject.Parse(definition);
            return new AssetTag() { Name = "tag", Address = form.ToString(Formatting.None), Type = "tag" };
        }

        private static AssetTag LegacyTag(string href, string type) => new()
        {
            Name = "tag",
            Address = href,
            Type = type
        };

        private static ThingDescription Td(string baseUri, string thingTerms = "", string properties = "{}")
        {
            return JsonConvert.DeserializeObject<ThingDescription>(
                $$"""{"@context":["https://www.w3.org/2022/wot/td/v1.1",{"mcv":"https://www.w3.org/2026/wot/mc"}],"name":"plc",{{thingTerms}}"base":"{{baseUri}}","properties":{{properties}}}""");
        }

        private static AssetTag CreateTag(ThingDescription td, string form) => new MitsubishiProtocolDriver().CreateTag(td, form, "plc", 1, "value", null, null);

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

        private sealed record McRequest(ushort Command, ushort Subcommand, string Device, uint Number, int Points, ushort Timer);

        /// <summary>
        /// In-memory MELSEC device memory answering Batch Read and Batch Write requests in the 3E and 4E frames,
        /// in binary and ASCII code. A bit device read in word units composes 16 bits, the lowest device first.
        /// </summary>
        private sealed class FakeMcPlc
        {
            public FakeMcPlc(McSettings settings = null)
            {
                Settings = settings ?? new McSettings();
            }

            public McSettings Settings { get; }

            public Dictionary<(string Device, uint Number), bool> Bits { get; } = [];

            public Dictionary<(string Device, uint Number), ushort> Words { get; } = [];

            public List<McRequest> Requests { get; } = [];

            public List<(int Network, int Station, int IoNumber, int ModuleStation)> Destinations { get; } = [];

            public ushort EndCode { get; set; }

            /// <summary>Commands answered with end code 0xC059, command not supported.</summary>
            public HashSet<ushort> RejectedCommands { get; } = [];

            /// <summary>Devices any request touching is answered with end code 0xC056, device out of range.</summary>
            public HashSet<string> RejectedDevices { get; } = [];

            /// <summary>The blocks of Multiple Block Batch Read and Write and the bits of Random Write.</summary>
            public List<(ushort Command, string Device, uint Number, int Points)> Blocks { get; } = [];

            public bool Silent { get; set; }

            public int Connections { get; private set; }

            public McClient Client(McEndpoint endpoint = null)
            {
                return new McClient(Settings, endpoint ?? Route(), _ =>
                {
                    Connections++;
                    return Task.FromResult<Stream>(new FakeStream(this));
                });
            }

            public void SetWords(string device, uint number, params ushort[] words)
            {
                McDevice d = Device(device);
                for (int i = 0; i < words.Length; i++)
                {
                    WriteWord(d, number + (uint)i, words[i]);
                }
            }

            public ushort[] GetWords(string device, uint number, int count)
            {
                McDevice d = Device(device);
                return Enumerable.Range(0, count).Select(i => ReadWord(d, number + (uint)i)).ToArray();
            }

            private ushort ReadWord(McDevice device, uint index)
            {
                if (!device.IsBit)
                {
                    return Words.TryGetValue((device.Name, index), out ushort word) ? word : (ushort)0;
                }

                int value = 0;
                for (int bit = 0; bit < 16; bit++)
                {
                    if (Bits.TryGetValue((device.Name, index + (uint)bit), out bool on) && on)
                    {
                        value |= 1 << bit;
                    }
                }

                return (ushort)value;
            }

            private void WriteWord(McDevice device, uint index, ushort value)
            {
                if (!device.IsBit)
                {
                    Words[(device.Name, index)] = value;
                    return;
                }

                for (int bit = 0; bit < 16; bit++)
                {
                    Bits[(device.Name, index + (uint)bit)] = (value & (1 << bit)) != 0;
                }
            }

            public byte[] Handle(byte[] frame)
            {
                bool fourE = Settings.Frame == McFrameFormat.Frame4E;
                bool ascii = Settings.IsAscii;
                ushort serial;
                int network, station, ioNumber, moduleStation, points;
                ushort command, subcommand, timer;
                McDevice device;
                uint number;
                ushort[] words = null;
                bool[] bits = null;

                if (ascii)
                {
                    string s = Encoding.ASCII.GetString(frame);
                    Assert.StartsWith(fourE ? "5400" : "5000", s, StringComparison.Ordinal);
                    int p = 4;
                    serial = 0;
                    if (fourE)
                    {
                        serial = (ushort)Hex(s, 4, 4);
                        Assert.Equal("0000", s.Substring(8, 4));
                        p = 12;
                    }

                    network = Hex(s, p, 2);
                    station = Hex(s, p + 2, 2);
                    ioNumber = Hex(s, p + 4, 4);
                    moduleStation = Hex(s, p + 8, 2);
                    Assert.Equal(s.Length - (p + 14), Hex(s, p + 10, 4));
                    timer = (ushort)Hex(s, p + 14, 4);
                    command = (ushort)Hex(s, p + 18, 4);
                    subcommand = (ushort)Hex(s, p + 22, 4);
                    if (IsMultiple(command))
                    {
                        return HandleMultiple(new Cursor(this, s, null, p + 26), serial, network, station, ioNumber, moduleStation, timer, command, subcommand);
                    }

                    string code = s.Substring(p + 26, 2);
                    device = McDevice.All.Single(d => d.AsciiCode == code);
                    number = Convert.ToUInt32(s.Substring(p + 28, 6), device.AsciiRadix(Settings));
                    points = Hex(s, p + 34, 4);
                    string data = s.Substring(p + 38);
                    if (command == McCommands.BatchWrite)
                    {
                        if (subcommand == McCommands.BitUnits)
                        {
                            Assert.Equal(points, data.Length);
                            bits = data.Select(c => c == '1').ToArray();
                        }
                        else
                        {
                            Assert.Equal(points * 4, data.Length);
                            words = Enumerable.Range(0, points).Select(i => (ushort)Hex(data, i * 4, 4)).ToArray();
                        }
                    }
                    else
                    {
                        Assert.Empty(data);
                    }
                }
                else
                {
                    Assert.Equal(fourE ? 0x54 : 0x50, frame[0]);
                    Assert.Equal(0, frame[1]);
                    int p = 2;
                    serial = 0;
                    if (fourE)
                    {
                        serial = U16(frame, 2);
                        Assert.Equal(0, U16(frame, 4));
                        p = 6;
                    }

                    network = frame[p];
                    station = frame[p + 1];
                    ioNumber = U16(frame, p + 2);
                    moduleStation = frame[p + 4];
                    Assert.Equal(frame.Length - (p + 7), U16(frame, p + 5));
                    timer = U16(frame, p + 7);
                    command = U16(frame, p + 9);
                    subcommand = U16(frame, p + 11);
                    if (IsMultiple(command))
                    {
                        return HandleMultiple(new Cursor(this, null, frame, p + 13), serial, network, station, ioNumber, moduleStation, timer, command, subcommand);
                    }

                    number = (uint)(frame[p + 13] | (frame[p + 14] << 8) | (frame[p + 15] << 16));
                    byte code = frame[p + 16];
                    device = McDevice.All.Single(d => d.Code == code);
                    points = U16(frame, p + 17);
                    byte[] data = frame[(p + 19)..];
                    if (command == McCommands.BatchWrite)
                    {
                        if (subcommand == McCommands.BitUnits)
                        {
                            Assert.Equal((points + 1) / 2, data.Length);
                            bits = Enumerable.Range(0, points).Select(i => ((i % 2 == 0 ? data[i / 2] >> 4 : data[i / 2]) & 0x0F) != 0).ToArray();
                        }
                        else
                        {
                            Assert.Equal(points * 2, data.Length);
                            words = Enumerable.Range(0, points).Select(i => U16(data, i * 2)).ToArray();
                        }
                    }
                    else
                    {
                        Assert.Empty(data);
                    }
                }

                Requests.Add(new McRequest(command, subcommand, device.Name, number, points, timer));
                Destinations.Add((network, station, ioNumber, moduleStation));
                if (Silent)
                {
                    return null;
                }

                if (subcommand == McCommands.BitUnits)
                {
                    Assert.True(device.IsBit, "bit units on a word device");
                }

                List<ushort> readWords = [];
                List<bool> readBits = [];
                ushort endCode = RejectedDevices.Contains(device.Name) ? (ushort)0xC056 : EndCode;
                if (endCode == 0)
                {
                    if (command == McCommands.BatchWrite)
                    {
                        for (int i = 0; i < points; i++)
                        {
                            if (bits != null)
                            {
                                Bits[(device.Name, number + (uint)i)] = bits[i];
                            }
                            else
                            {
                                WriteWord(device, number + ((uint)i * (device.IsBit ? 16u : 1u)), words[i]);
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < points; i++)
                        {
                            if (subcommand == McCommands.BitUnits)
                            {
                                readBits.Add(Bits.TryGetValue((device.Name, number + (uint)i), out bool on) && on);
                            }
                            else
                            {
                                readWords.Add(ReadWord(device, number + ((uint)i * (device.IsBit ? 16u : 1u))));
                            }
                        }
                    }
                }

                return Respond(serial, network, station, ioNumber, moduleStation, command, subcommand, endCode, readWords, readBits);
            }

            private static bool IsMultiple(ushort command)
            {
                return command == McCommands.MultipleBlockRead || command == McCommands.MultipleBlockWrite || command == McCommands.RandomWrite;
            }

            private byte[] HandleMultiple(Cursor cursor, ushort serial, int network, int station, int ioNumber, int moduleStation, ushort timer, ushort command, ushort subcommand)
            {
                List<(McDevice Device, uint Number, int Points, ushort[] Data)> blocks = [];
                List<(McDevice Device, uint Number, bool Value)> bits = [];
                int wordBlocks = 0;
                if (command == McCommands.RandomWrite)
                {
                    Assert.Equal(McCommands.BitUnits, subcommand);
                    int count = cursor.Count();
                    for (int i = 0; i < count; i++)
                    {
                        (McDevice device, uint number) = cursor.Device();
                        Assert.True(device.IsBit, "Random Write in bit units of a word device");
                        bits.Add((device, number, cursor.BitValue()));
                    }

                    Assert.InRange(count, 1, McCommands.MaxRandomBits);
                }
                else
                {
                    Assert.Equal(McCommands.WordUnits, subcommand);
                    wordBlocks = cursor.Count();
                    int bitBlocks = cursor.Count();
                    for (int i = 0; i < wordBlocks + bitBlocks; i++)
                    {
                        (McDevice device, uint number) = cursor.Device();
                        Assert.Equal(i >= wordBlocks, device.IsBit);
                        int points = cursor.Points();
                        ushort[] data = command == McCommands.MultipleBlockWrite
                            ? Enumerable.Range(0, points).Select(_ => cursor.Word()).ToArray()
                            : null;
                        blocks.Add((device, number, points, data));
                    }

                    int total = blocks.Sum(b => b.Points) + (command == McCommands.MultipleBlockWrite ? 4 * blocks.Count : 0);
                    Assert.InRange(blocks.Count, 1, McCommands.MaxBlocks);
                    Assert.InRange(total, 1, McCommands.MaxBlockPoints);
                }

                Assert.True(cursor.AtEnd, "data after the last block");
                Requests.Add(new McRequest(command, subcommand, null, 0, blocks.Count + bits.Count, timer));
                Destinations.Add((network, station, ioNumber, moduleStation));
                foreach ((McDevice device, uint number, int points, _) in blocks)
                {
                    Blocks.Add((command, device.Name, number, points));
                }

                foreach ((McDevice device, uint number, _) in bits)
                {
                    Blocks.Add((command, device.Name, number, 1));
                }

                if (Silent)
                {
                    return null;
                }

                ushort endCode = EndCode;
                if (RejectedCommands.Contains(command))
                {
                    endCode = 0xC059;
                }
                else if ((endCode == 0) && (blocks.Any(b => RejectedDevices.Contains(b.Device.Name)) || bits.Any(b => RejectedDevices.Contains(b.Device.Name))))
                {
                    endCode = 0xC056;
                }

                List<ushort> readWords = [];
                if (endCode == 0)
                {
                    foreach ((McDevice device, uint number, int points, ushort[] data) in blocks)
                    {
                        for (int i = 0; i < points; i++)
                        {
                            uint index = number + ((uint)i * (device.IsBit ? 16u : 1u));
                            if (data != null)
                            {
                                WriteWord(device, index, data[i]);
                            }
                            else
                            {
                                readWords.Add(ReadWord(device, index));
                            }
                        }
                    }

                    foreach ((McDevice device, uint number, bool value) in bits)
                    {
                        Bits[(device.Name, number)] = value;
                    }
                }

                return Respond(serial, network, station, ioNumber, moduleStation, command, subcommand, endCode, readWords, []);
            }

            private byte[] Respond(ushort serial, int network, int station, int ioNumber, int moduleStation, ushort command, ushort subcommand, ushort endCode, List<ushort> readWords, List<bool> readBits)
            {
                bool fourE = Settings.Frame == McFrameFormat.Frame4E;
                if (Settings.IsAscii)
                {
                    StringBuilder body = new();
                    body.Append(endCode.ToString("X4", CultureInfo.InvariantCulture));
                    if (endCode != 0)
                    {
                        body.Append(network.ToString("X2", CultureInfo.InvariantCulture)).Append(station.ToString("X2", CultureInfo.InvariantCulture))
                            .Append(ioNumber.ToString("X4", CultureInfo.InvariantCulture)).Append(moduleStation.ToString("X2", CultureInfo.InvariantCulture))
                            .Append(command.ToString("X4", CultureInfo.InvariantCulture)).Append(subcommand.ToString("X4", CultureInfo.InvariantCulture));
                    }

                    foreach (ushort word in readWords)
                    {
                        body.Append(word.ToString("X4", CultureInfo.InvariantCulture));
                    }

                    foreach (bool bit in readBits)
                    {
                        body.Append(bit ? '1' : '0');
                    }

                    string header = (fourE ? "D400" + serial.ToString("X4", CultureInfo.InvariantCulture) + "0000" : "D000")
                        + network.ToString("X2", CultureInfo.InvariantCulture) + station.ToString("X2", CultureInfo.InvariantCulture)
                        + ioNumber.ToString("X4", CultureInfo.InvariantCulture) + moduleStation.ToString("X2", CultureInfo.InvariantCulture)
                        + body.Length.ToString("X4", CultureInfo.InvariantCulture);
                    return Encoding.ASCII.GetBytes(header + body);
                }

                List<byte> response = [];
                response.AddRange(BitConverter.GetBytes(endCode));
                if (endCode != 0)
                {
                    response.AddRange([(byte)network, (byte)station, (byte)ioNumber, (byte)(ioNumber >> 8), (byte)moduleStation]);
                    response.AddRange(BitConverter.GetBytes(command));
                    response.AddRange(BitConverter.GetBytes(subcommand));
                }

                foreach (ushort word in readWords)
                {
                    response.AddRange(BitConverter.GetBytes(word));
                }

                for (int i = 0; i < readBits.Count; i += 2)
                {
                    response.Add((byte)((readBits[i] ? 0x10 : 0) | ((i + 1 < readBits.Count) && readBits[i + 1] ? 0x01 : 0)));
                }

                List<byte> result = fourE ? [0xD4, 0x00, (byte)serial, (byte)(serial >> 8), 0x00, 0x00] : [0xD0, 0x00];
                result.AddRange([(byte)network, (byte)station, (byte)ioNumber, (byte)(ioNumber >> 8), (byte)moduleStation]);
                result.AddRange(BitConverter.GetBytes((ushort)response.Count));
                result.AddRange(response);
                return result.ToArray();
            }

            private static int Hex(string text, int start, int length) => int.Parse(text.AsSpan(start, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

            private static ushort U16(byte[] data, int offset) => (ushort)(data[offset] | (data[offset + 1] << 8));

            /// <summary>Reads the body of a multiple block or random request, in ASCII or binary code.</summary>
            private sealed class Cursor(FakeMcPlc plc, string text, byte[] bytes, int position)
            {
                private int _position = position;

                public bool AtEnd => _position == (text?.Length ?? bytes.Length);

                public int Count()
                {
                    return text != null ? Take(2) : bytes[_position++];
                }

                public int Points()
                {
                    return text != null ? Take(4) : Take16();
                }

                public ushort Word()
                {
                    return text != null ? (ushort)Take(4) : Take16();
                }

                public bool BitValue()
                {
                    int value = text != null ? Take(2) : bytes[_position++];
                    Assert.True(value <= 1, $"bit value {value}");
                    return value == 1;
                }

                public (McDevice Device, uint Number) Device()
                {
                    if (text != null)
                    {
                        string code = text.Substring(_position, 2);
                        McDevice device = McDevice.All.Single(d => d.AsciiCode == code);
                        uint number = Convert.ToUInt32(text.Substring(_position + 2, 6), device.AsciiRadix(plc.Settings));
                        _position += 8;
                        return (device, number);
                    }

                    uint binaryNumber = (uint)(bytes[_position] | (bytes[_position + 1] << 8) | (bytes[_position + 2] << 16));
                    byte binaryCode = bytes[_position + 3];
                    _position += 4;
                    return (McDevice.All.Single(d => d.Code == binaryCode), binaryNumber);
                }

                private int Take(int length)
                {
                    int value = Hex(text, _position, length);
                    _position += length;
                    return value;
                }

                private ushort Take16()
                {
                    ushort value = U16(bytes, _position);
                    _position += 2;
                    return value;
                }
            }
        }

        /// <summary>The connection to a <see cref="FakeMcPlc"/>: each write is one request, whose response is then read.</summary>
        private sealed class FakeStream : Stream
        {
            private readonly FakeMcPlc _plc;
            private byte[] _response = [];
            private int _position;
            private bool _disposed;

            public FakeStream(FakeMcPlc plc)
            {
                _plc = plc;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return Read(buffer.AsSpan(offset, count));
            }

            public override int Read(Span<byte> buffer)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                int count = Math.Min(buffer.Length, _response.Length - _position);
                _response.AsSpan(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_position >= _response.Length && _plc.Silent)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }

                return Read(buffer.Span);
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _response = _plc.Handle(buffer.AsSpan(offset, count).ToArray()) ?? [];
                _position = 0;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                byte[] bytes = buffer.ToArray();
                Write(bytes, 0, bytes.Length);
                return ValueTask.CompletedTask;
            }

            protected override void Dispose(bool disposing)
            {
                _disposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
