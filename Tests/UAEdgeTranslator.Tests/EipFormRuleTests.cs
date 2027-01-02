namespace UAEdgeTranslator.Tests
{
    using System.Linq;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>The EtherNet/IP forms and structure definitions the driver refuses, and the legacy terms it still reads.</summary>
    public class EipFormRuleTests
    {
        private static EIPForm Form(string changes)
        {
            JObject form = new() { ["href"] = "Counter", ["op"] = new JArray("readproperty"), ["eipv:type"] = "eipv:DINT" };
            foreach (JProperty change in JObject.Parse(changes).Properties())
            {
                form[change.Name] = change.Value;
            }

            return JsonConvert.DeserializeObject<EIPForm>(form.ToString());
        }

        [Theory]
        [InlineData("""{"href":" "}""", "href is required.")]
        [InlineData("""{"op":[]}""", "op is required.")]
        [InlineData("""{"op":["invokeaction"]}""", "The operation Invokeaction has no EtherNet/IP mapping.")]
        [InlineData("""{"contentType":"application/json"}""", "contentType must be application/octet-stream.")]
        [InlineData("""{"eipv:structureDefinition":{"eipv:typeName":"T","eipv:fields":[]}}""", "A form has an eipv:type or an eipv:structureDefinition, not both.")]
        [InlineData("""{"eipv:pollingTime":-1}""", "eipv:pollingTime must not be negative.")]
        [InlineData("""{"eipv:timeout":-1}""", "eipv:timeout must not be negative.")]
        [InlineData("""{"eipv:service":"Peek"}""", "Unknown eipv:service Peek.")]
        [InlineData("""{"eipv:service":"WriteTag"}""", "eipv:service WriteTag does not perform the operation Readproperty.")]
        [InlineData("""{"eipv:service":"ExecutePCCC"}""", "The ControlLogix controller family does not support eipv:service ExecutePCCC.")]
        [InlineData("""{"eipv:elementCount":2}""", "eipv:elementCount requires eipv:dimensions.")]
        [InlineData("""{"eipv:dimensions":[1,2,3,4]}""", "eipv:dimensions has more than three dimensions.")]
        [InlineData("""{"eipv:dimensions":[0]}""", "eipv:dimensions must be positive.")]
        [InlineData("""{"eipv:type":null,"eipv:dimensions":[2]}""", "An array form names its element type with eipv:type or eipv:structureDefinition.")]
        [InlineData("""{"eipv:dimensions":[2],"eipv:elementCount":3}""", "eipv:elementCount must be between 1 and the number of declared elements.")]
        [InlineData("""{"eipv:type":null,"eipv:dimensions":[2],"eipv:scale":2,"eipv:structureDefinition":{"eipv:typeName":"T","eipv:byteSize":4,"eipv:fields":[]}}""", "eipv:scale and eipv:offset must not be used with an array of structures.")]
        public void A_form_that_breaks_a_rule_is_refused_with_the_reason(string changes, string expected)
        {
            Assert.Equal(expected, Form(changes).Validate(EIPController.ControlLogix));
        }

        [Theory]
        [InlineData("""{}""", "eipv:structureDefinition needs eipv:typeName.")]
        [InlineData("""{"eipv:typeName":"T"}""", "eipv:structureDefinition T needs eipv:fields.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[],"eipv:byteSize":0}""", "eipv:byteSize of T must be at least 1.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[null]}""", "T has an empty field.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:type":"eipv:INT"}]}""", "A field of T needs eipv:name.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a"}]}""", "Field T.a needs either eipv:type or eipv:structureDefinition.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a","eipv:type":"eipv:INT","eipv:byteOffset":-2}]}""", "Field T.a has a negative eipv:byteOffset.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a","eipv:type":"eipv:BOOL"}]}""", "BOOL field T.a needs eipv:bitOffset.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a","eipv:type":"eipv:BOOL","eipv:bitOffset":8}]}""", "eipv:bitOffset of T.a must be between 0 and 7.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a","eipv:type":"eipv:INT","eipv:dimensions":[]}]}""", "eipv:dimensions of T.a must have one to three dimensions.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a","eipv:type":"eipv:INT","eipv:dimensions":[2,0]}]}""", "eipv:dimensions of T.a must be positive.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a","eipv:type":"eipv:STRING","eipv:dimensions":[2]}]}""", "Field T.a: STRING must not be used with eipv:dimensions.")]
        [InlineData("""{"eipv:typeName":"T","eipv:fields":[{"eipv:name":"a","eipv:dimensions":[2],"eipv:structureDefinition":{"eipv:typeName":"U","eipv:fields":[]}}]}""", "eipv:structureDefinition U is an array element and needs eipv:byteSize.")]
        public void A_structure_that_breaks_a_rule_is_refused_with_the_reason(string definition, string expected)
        {
            EIPForm form = Form($$"""{"eipv:type":null,"eipv:structureDefinition":{{definition}}}""");

            Assert.Equal(expected, form.Validate(EIPController.ControlLogix));
        }

        [Fact]
        public void The_legacy_terms_of_a_structured_form_are_read()
        {
            EIPForm form = JsonConvert.DeserializeObject<EIPForm>("""
                {
                  "href": "Recipe", "op": ["readproperty"], "type": "xsd:BOOL", "pollingTime": 250,
                  "eip:structureDefinition": {
                    "typeName": "Recipe", "eipv:size": 12,
                    "fields": [
                      { "name": "Count", "type": "xsd:DINT", "offset": 4 },
                      { "name": "Step", "offset": 8, "eip:structureDefinition": { "typeName": "Step", "fields": [] } },
                      { "name": "Odd", "type": " " }
                    ]
                  }
                }
                """);

            Assert.Null(form.Type);
            Assert.Equal(250, form.EffectivePollingTime);
            Assert.Equal(1, form.EffectiveElementCount);
            Assert.Equal(("Recipe", 12), (form.StructureDefinition.TypeName, form.StructureDefinition.Size));
            Assert.Equal(["Count", "Step", "Odd"], form.StructureDefinition.Fields.Select(f => f.Name));
            Assert.Equal((EIPTypeString.DINT, 4), (form.StructureDefinition.Fields[0].Type, form.StructureDefinition.Fields[0].ByteOffset));
            Assert.Equal("Step", form.StructureDefinition.Fields[1].StructureDefinition.TypeName);
            Assert.Null(form.StructureDefinition.Fields[2].Type);
        }

        [Theory]
        [InlineData("SINT", -128.0, 127.0)]
        [InlineData("INT", -32768.0, 32767.0)]
        [InlineData("DINT", -2147483648.0, 2147483647.0)]
        [InlineData("LINT", -9223372036854775808.0, 9223372036854774784.0)]
        [InlineData("USINT", 0.0, 255.0)]
        [InlineData("BYTE", 0.0, 255.0)]
        [InlineData("UINT", 0.0, 65535.0)]
        [InlineData("WORD", 0.0, 65535.0)]
        [InlineData("UDINT", 0.0, 4294967295.0)]
        [InlineData("DWORD", 0.0, 4294967295.0)]
        [InlineData("ULINT", 0.0, 18446744073709549568.0)]
        [InlineData("LWORD", 0.0, 18446744073709549568.0)]
        [InlineData("REAL", -1E+30, 1E+30)]
        public void A_scaled_value_outside_the_range_of_its_type_is_clamped_to_it(string type, double minimum, double maximum)
        {
            EIPForm form = Form($$"""{"eipv:type":"eipv:{{type}}","eipv:scale":0.1}""");

            Assert.Equal(minimum, (double)form.ToControllerValue(-1E+29), 1E-9 * -minimum);
            Assert.Equal(maximum, (double)form.ToControllerValue(1E+29), 1E-9 * maximum);
            Assert.Equal(10.0, (double)form.ToControllerValue(1.0), 1E-9);
            Assert.Null(form.ToControllerValue(null));
        }

        [Fact]
        public void A_blank_controller_or_type_is_unknown()
        {
            Assert.False(EIPControllers.TryParse(" ", out EIPController controller));
            Assert.Equal(EIPController.ControlLogix, controller);
            Assert.False(EIPTypes.TryParse("", out _));
        }
    }
}
