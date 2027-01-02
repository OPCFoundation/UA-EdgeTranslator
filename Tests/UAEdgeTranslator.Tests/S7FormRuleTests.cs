namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>The S7Comm forms and addresses the driver refuses, and the legacy terms it still reads.</summary>
    public class S7FormRuleTests
    {
        private static S7Form Form(string changes)
        {
            JObject form = new() { ["href"] = "./%25DB1.DBW20:INT", ["op"] = new JArray("readproperty") };
            foreach (JProperty change in JObject.Parse(changes).Properties())
            {
                form[change.Name] = change.Value;
            }

            return JsonConvert.DeserializeObject<S7Form>(form.ToString());
        }

        [Theory]
        [InlineData("""{"href":""}""", "href is required.")]
        [InlineData("""{"op":[]}""", "op is required.")]
        [InlineData("""{"op":["invokeaction"]}""", "The operation Invokeaction has no S7Comm mapping.")]
        [InlineData("""{"contentType":"application/json"}""", "contentType must be application/octet-stream.")]
        [InlineData("""{"s7v:scale":0}""", "s7v:scale must not be zero.")]
        [InlineData("""{"s7v:pollingTime":-1}""", "s7v:pollingTime and s7v:timeout must not be negative.")]
        [InlineData("""{"s7v:timeout":-1}""", "s7v:pollingTime and s7v:timeout must not be negative.")]
        [InlineData("""{"s7v:length":0}""", "s7v:length must be positive.")]
        [InlineData("""{"s7v:service":"Peek"}""", "Unknown s7v:service Peek.")]
        [InlineData("""{"s7v:service":"WriteVariable"}""", "s7v:service WriteVariable does not perform the operation Readproperty.")]
        [InlineData("""{"s7v:dbNumber":1}""", "s7v:dbNumber, s7v:byteOffset and s7v:bitOffset require s7v:area.")]
        [InlineData("""{"s7v:area":"DB"}""", "s7v:byteOffset is required when s7v:area is present.")]
        [InlineData("""{"href":"./speed"}""", "A form needs an address in href or the explicit address terms.")]
        [InlineData("""{"s7v:type":"s7v:REAL"}""", "s7v:type s7v:REAL differs from the address type INT.")]
        [InlineData("""{"s7v:area":"M","s7v:byteOffset":20}""", "The explicit address terms and the href address %DB1.DBW20:INT describe different locations.")]
        [InlineData("""{"href":"speed","s7v:area":"M","s7v:byteOffset":20}""", "s7v:type is required.")]
        [InlineData("""{"href":"speed","s7v:type":"s7v:INT","s7v:area":"M","s7v:byteOffset":-1}""", "s7v:byteOffset must not be negative.")]
        [InlineData("""{"href":"speed","s7v:type":"s7v:INT","s7v:area":"DB","s7v:byteOffset":1}""", "s7v:dbNumber must be a positive integer for the DB area.")]
        [InlineData("""{"href":"speed","s7v:type":"s7v:BOOL","s7v:area":"M","s7v:byteOffset":1}""", "A BOOL value needs a bit offset.")]
        [InlineData("""{"href":"./%25M1.8:BOOL"}""", "s7v:bitOffset must be between 0 and 7.")]
        [InlineData("""{"href":"./%25DB1.DBB0:STRING(0)"}""", "s7v:length must be positive.")]
        [InlineData("""{"href":"./%25DB1.DBB0:STRING(255)"}""", "A STRING holds at most 254 characters.")]
        [InlineData("""{"href":"./%25C1:DINT"}""", "Counter and timer values are 16-bit; DINT cannot be read from the C area.")]
        [InlineData("""{"href":"./%25M1.0:BOOL","s7v:scale":2}""", "s7v:scale and s7v:offset do not apply to BOOL.")]
        public void A_form_that_breaks_a_rule_is_refused_with_the_reason(string changes, string expected)
        {
            Assert.Equal(expected, Form(changes).Validate());
        }

        [Theory]
        [InlineData("%DB1.DBB0:STRING(x)", "has an unreadable length.")]
        [InlineData("%DB1.DBB0:STRING(4", "has an unreadable length.")]
        [InlineData("%DB1.XW0:INT", "names the unsupported type")]
        [InlineData("%M10:COLOUR", "names the unsupported type COLOUR.")]
        [InlineData("%M10", "is not an S7 address (%<area><offset>:<type>).")]
        [InlineData("%K10:INT", "names an unsupported memory area.")]
        [InlineData("%M:INT", "has no byte offset.")]
        [InlineData("%M1.x:BOOL", "has an unreadable bit offset.")]
        [InlineData("%M1.2.3:BOOL", "is not an S7 address.")]
        [InlineData("%M1.2:INT", "has a bit offset, which only a BOOL value takes.")]
        [InlineData("%DBI1.DBW0:INT", "uses the DBI memory area")]
        public void An_address_that_cannot_be_read_is_refused_with_the_reason(string text, string expected)
        {
            string problem = S7Address.TryParse(text, out S7Address address);

            Assert.StartsWith($"'{text}' ", problem, StringComparison.Ordinal);
            if (text != "%DB1.XW0:INT")
            {
                Assert.Contains(expected, problem, StringComparison.Ordinal);
            }

            Assert.Null(address);
        }

        [Theory]
        [InlineData("boolean", S7DataType.BOOL)]
        [InlineData("byte", S7DataType.BYTE)]
        [InlineData("short", S7DataType.INT)]
        [InlineData("unsignedShort", S7DataType.UINT)]
        [InlineData("integer", S7DataType.DINT)]
        [InlineData("int", S7DataType.DINT)]
        [InlineData("long", S7DataType.LINT)]
        [InlineData("unsignedLong", S7DataType.ULINT)]
        [InlineData("float", S7DataType.REAL)]
        [InlineData("double", S7DataType.LREAL)]
        [InlineData("dateTime", S7DataType.DTL)]
        [InlineData("duration", S7DataType.TIME)]
        [InlineData("string", S7DataType.STRING)]
        [InlineData("anyURI", null)]
        public void A_legacy_xsd_type_names_the_matching_s7_type(string xsd, S7DataType? expected)
        {
            S7Form form = JsonConvert.DeserializeObject<S7Form>($$"""{"href":"x","type":"xsd:{{xsd}}","s7:target":"MB","s7:start":4,"s7:pos":0,"s7:dbnumber":0,"s7:maxlen":12}""");

            Assert.Equal(expected, form.Type);
            Assert.Equal(S7MemoryArea.M, form.Area);
            Assert.Null(form.DbNumber);
            Assert.Equal(4, form.ByteOffset);
            Assert.Equal(12, form.Length);
        }

        [Theory]
        [InlineData("DB", S7MemoryArea.DB)]
        [InlineData("EB", S7MemoryArea.I)]
        [InlineData("AB", S7MemoryArea.Q)]
        [InlineData("TM", S7MemoryArea.T)]
        [InlineData("CT", S7MemoryArea.C)]
        [InlineData("XX", null)]
        public void A_legacy_target_names_the_memory_area(string target, S7MemoryArea? expected)
        {
            Assert.Equal(expected, JsonConvert.DeserializeObject<S7Form>($$"""{"href":"x","s7:target":"{{target}}"}""").Area);
        }

        [Theory]
        [InlineData("TIME_OF_DAY", S7DataType.TOD)]
        [InlineData("s7v:LTIME_OF_DAY", S7DataType.LTOD)]
        [InlineData("date_and_time", S7DataType.DT)]
        public void The_long_siemens_type_names_are_read(string text, S7DataType expected)
        {
            Assert.True(S7DataTypes.TryParse(text, out S7DataType type));
            Assert.Equal(expected, type);
            Assert.False(S7DataTypes.TryParse(" ", out _));
        }

        [Theory]
        [InlineData(S7DataType.BOOL, TypeEnum.Boolean, 'X', null, null)]
        [InlineData(S7DataType.LREAL, TypeEnum.Number, 'X', null, null)]
        [InlineData(S7DataType.REAL, TypeEnum.Number, 'D', null, null)]
        [InlineData(S7DataType.SINT, TypeEnum.Integer, 'B', -128L, 127L)]
        [InlineData(S7DataType.DINT, TypeEnum.Integer, 'D', -2147483648L, 2147483647L)]
        [InlineData(S7DataType.ULINT, TypeEnum.Integer, 'X', 0L, null)]
        [InlineData(S7DataType.TIME, TypeEnum.String, 'D', null, null)]
        public void A_type_has_its_schema_type_short_code_and_bounds(S7DataType type, TypeEnum schema, char code, long? minimum, long? maximum)
        {
            S7DataTypes.Bounds(type, out long? min, out long? max);

            Assert.Equal(schema, S7DataTypes.WotTypeOf(type));
            Assert.Equal(code, S7DataTypes.ShortCode(type));
            Assert.Equal((minimum, maximum), (min, max));
        }

        [Fact]
        public void An_href_escapes_the_reserved_characters_of_an_address()
        {
            Assert.Equal("./%25a%5B1%5D%3Fb%23c%2Fd%20e", S7Address.ToHref("%a[1]?b#c/d e"));
            Assert.Equal("%a[1]?b#c/d e", S7Address.FromHref("./%25a%5B1%5D%3Fb%23c%2Fd%20e"));
            Assert.Null(S7Address.FromHref("./speed"));
        }

        [Fact]
        public void A_scaled_real_is_neither_rounded_nor_clamped()
        {
            S7Form form = new() { Scale = 2, Offset = 1 };

            Assert.Equal(1.25, form.ToControllerValue(3.5, S7DataType.REAL));
            Assert.Equal(1.0, form.ToControllerValue(3.5, S7DataType.INT));
            Assert.Equal(32767.0, form.ToControllerValue(1E+9, S7DataType.INT));
            Assert.Equal(3.5, form.ToApplicationValue(1.25));
        }

        [Fact]
        public void A_bit_offset_of_the_href_completes_the_explicit_terms()
        {
            S7Form form = Form("""{"href":"./%25M4.0:BOOL","s7v:area":"M","s7v:byteOffset":4}""");

            Assert.Null(form.Validate());
            Assert.Null(form.TryResolveAddress(out S7Address address));
            Assert.Equal("%M4.0:BOOL", address.ToString());
        }

        [Fact]
        public void Connection_terms_and_order_numbers_that_cannot_be_read_are_refused()
        {
            static ThingDescription Td(string term, object value) => new() { AdditionalData = new Dictionary<string, object> { [term] = value } };

            Assert.Equal("s7v:localTsap must be an unsigned 16-bit number, not '0x1FFFF'.", Assert.Throws<ArgumentException>(() => S7ConnectionTerms.FromThingDescription(Td("s7v:localTsap", "0x1FFFF"))).Message);
            Assert.Equal("s7v:pduSize must be at least 128.", Assert.Throws<ArgumentException>(() => S7ConnectionTerms.FromThingDescription(Td("s7v:pduSize", 64))).Message);
            Assert.Equal("Unknown s7v:controller ' '.", Assert.Throws<ArgumentException>(() => S7ConnectionTerms.FromThingDescription(Td("s7v:controller", " "))).Message);
            Assert.Equal((ushort)0x4D57, S7ConnectionTerms.FromThingDescription(Td("s7v:remoteTsap", "0x4D57")).RemoteTsap);
            Assert.Null(S7Controllers.FromOrderNumber("6ES7 912-0AB00"));
            Assert.Null(S7Controllers.FromOrderNumber("6AV2"));
            Assert.False(S7Endpoint.TryParse("s7://plc/0,a/", out _));
            Assert.False(S7Endpoint.TryParse("s7://plc/0/", out _));
        }
    }
}
