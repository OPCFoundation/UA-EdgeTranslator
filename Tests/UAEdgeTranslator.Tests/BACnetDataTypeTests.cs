namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Linq;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>The bacv:hasDataType of a Form: the data types of the binding, their members, value maps and representations.</summary>
    public class BACnetDataTypeTests
    {
        [Fact]
        public void A_missing_data_type_is_any()
        {
            Assert.Null(BACnetDataType.TryParse(null, out BACnetDataType missing));
            Assert.Equal(BACnetTypeKind.Any, missing.Kind);
            Assert.Null(BACnetDataType.TryParse(JValue.CreateNull(), out BACnetDataType nullType));
            Assert.Equal(BACnetTypeKind.Any, nullType.Kind);
        }

        [Fact]
        public void Every_type_of_the_binding_parses_with_or_without_the_prefix()
        {
            foreach (BACnetTypeKind kind in Enum.GetValues<BACnetTypeKind>().Where(k => !BACnetDataType.Of(k).IsConstructed || k == BACnetTypeKind.Any))
            {
                Assert.Null(BACnetDataType.TryParse(new JObject { ["@type"] = "bacv:" + kind }, out BACnetDataType prefixed));
                Assert.Equal(kind, prefixed.Kind);
                Assert.Null(BACnetDataType.TryParse(new JObject { ["@type"] = kind.ToString() }, out BACnetDataType bare));
                Assert.Equal(kind, bare.Kind);
            }
        }

        [Fact]
        public void Constructed_types_parse_their_members()
        {
            string json = """
                {"@type":"bacv:Sequence","bacv:hasNamedMember":[
                  {"bacv:hasFieldName":"id","bacv:hasContextTag":0,"bacv:hasDataType":{"@type":"bacv:Unsigned"}},
                  {"hasFieldName":"values","hasContextTag":1,"hasDataType":{"@type":"bacv:SequenceOf","bacv:hasMember":{"@type":"bacv:Real"}}},
                  {"bacv:hasFieldName":"name"},
                  {"bacv:hasFieldName":"either","bacv:hasDataType":{"@type":"bacv:Choice","bacv:hasNamedMember":{"bacv:hasFieldName":"a","bacv:hasContextTag":0}}}]}
                """;

            Assert.Null(BACnetDataType.TryParse(JToken.Parse(json), out BACnetDataType type));

            Assert.Equal(BACnetTypeKind.Sequence, type.Kind);
            Assert.Equal(["id", "values", "name", "either"], type.NamedMembers.Select(m => m.FieldName));
            Assert.Equal([0, 1, null, null], type.NamedMembers.Select(m => m.ContextTag));
            Assert.Equal(BACnetTypeKind.Unsigned, type.NamedMembers[0].DataType.Kind);
            Assert.Equal(BACnetTypeKind.SequenceOf, type.NamedMembers[1].DataType.Kind);
            Assert.Equal(BACnetTypeKind.Real, type.NamedMembers[1].DataType.Member.Kind);
            Assert.Equal(BACnetTypeKind.Any, type.NamedMembers[2].DataType.Kind);
            BACnetNamedMember alternative = Assert.Single(type.NamedMembers[3].DataType.NamedMembers);
            Assert.Equal("a", alternative.FieldName);
            Assert.False(type.IsISO8601);
        }

        [Fact]
        public void An_iso_8601_sequence_may_name_its_date_and_time()
        {
            string json = """
                {"@type":"bacv:Sequence","bacv:isISO8601":true,"bacv:hasNamedMember":[
                  {"bacv:hasFieldName":"d","bacv:hasDataType":{"@type":"bacv:Date"}},
                  {"bacv:hasFieldName":"t","bacv:hasDataType":{"@type":"bacv:Time"}}]}
                """;

            Assert.Null(BACnetDataType.TryParse(JToken.Parse(json), out BACnetDataType type));

            Assert.True(type.IsISO8601);
            Assert.Equal("2024-05-01T10:00:00", BACnetCodec.Decode([0xA4, 124, 5, 1, 3, 0xB4, 10, 0, 0, 0], type, 1));
            Assert.Null(BACnetDataType.TryParse(JToken.Parse("""{"@type":"bacv:Sequence","bacv:isISO8601":false,"bacv:hasNamedMember":{"bacv:hasFieldName":"x"}}"""), out BACnetDataType plain));
            Assert.False(plain.IsISO8601);
        }

        [Fact]
        public void An_octet_string_names_its_binary_representation()
        {
            Assert.Null(BACnetDataType.TryParse(JToken.Parse("""{"@type":"bacv:OctetString","bacv:hasBinaryRepresentation":"dotted-decimal"}"""), out BACnetDataType type));
            Assert.Equal("dotted-decimal", type.BinaryRepresentation);
        }

        [Fact]
        public void A_value_map_may_be_a_list_a_single_entry_or_a_map_entry_wrapper()
        {
            Assert.Null(BACnetDataType.TryParse(JToken.Parse("""{"@type":"bacv:Enumerated","bacv:hasValueMap":{"bacv:hasMapEntry":[{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":"on"},{"bacv:hasProtocolVal":0,"bacv:hasLogicalVal":"off"}]}}"""), out BACnetDataType wrapped));
            Assert.Equal([1L, 0L], wrapped.ValueMap.Select(e => e.Protocol));
            Assert.Equal("on", wrapped.MapToLogical(1));
            Assert.Null(wrapped.MapToLogical(2));

            Assert.Null(BACnetDataType.TryParse(JToken.Parse("""{"@type":"bacv:BitString","bacv:hasValueMap":{"hasProtocolVal":4095,"hasLogicalVal":"last"}}"""), out BACnetDataType single));
            Assert.Equal(4095L, Assert.Single(single.ValueMap).Protocol);

            Assert.Null(BACnetDataType.TryParse(JToken.Parse("""{"@type":"bacv:Boolean","bacv:hasValueMap":[{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":true}]}"""), out BACnetDataType boolean));
            Assert.Equal(true, boolean.MapToLogical(1));
        }

        [Fact]
        public void Logical_values_map_to_protocol_values_or_pass_as_raw_numbers()
        {
            BACnetDataType type = new()
            {
                Kind = BACnetTypeKind.Unsigned,
                ValueMap = [new() { Protocol = 3, Logical = 30 }, new() { Protocol = 4, Logical = "four" }]
            };

            Assert.True(type.TryMapToProtocol(new JValue(30), out long fromInteger));
            Assert.Equal(3, fromInteger);
            Assert.True(type.TryMapToProtocol(new JValue(30.0), out long fromFloat));
            Assert.Equal(3, fromFloat);
            Assert.True(type.TryMapToProtocol(new JValue("four"), out long fromName));
            Assert.Equal(4, fromName);
            Assert.True(type.TryMapToProtocol(new JValue(7), out long raw));
            Assert.Equal(7, raw);
            Assert.True(type.TryMapToProtocol(new JValue(8.0), out long rawFloat));
            Assert.Equal(8, rawFloat);
            Assert.True(type.TryMapToProtocol(new JValue("9"), out long rawText));
            Assert.Equal(9, rawText);
            Assert.False(type.TryMapToProtocol(null, out _));
            Assert.False(type.TryMapToProtocol(new JValue(-1), out _));
            Assert.False(type.TryMapToProtocol(new JValue(-1.0), out _));
            Assert.False(type.TryMapToProtocol(new JValue(1.5), out _));
            Assert.False(type.TryMapToProtocol(new JValue("-1"), out _));
            Assert.False(type.TryMapToProtocol(new JValue(true), out _));
        }

        [Theory]
        [InlineData("""[1]""", "not an object with an @type")]
        [InlineData("""{}""", "has no @type")]
        [InlineData("""{"@type":5}""", "has no @type")]
        [InlineData("""{"@type":"bacv:Float"}""", "not a BACnet data type")]
        [InlineData("""{"@type":"bacv:real"}""", "not a BACnet data type")]
        [InlineData("""{"@type":"bacv:3"}""", "not a BACnet data type")]
        [InlineData("""{"@type":"bacv:SequenceOf"}""", "bacv:hasMember is missing")]
        [InlineData("""{"@type":"bacv:Real","bacv:hasMember":{"@type":"bacv:Real"}}""", "hasMember applies only")]
        [InlineData("""{"@type":"bacv:List","bacv:hasMember":{"@type":"bacv:Float"}}""", "not a BACnet data type")]
        [InlineData("""{"@type":"bacv:Sequence"}""", "hasNamedMember is missing")]
        [InlineData("""{"@type":"bacv:Real","bacv:hasNamedMember":[]}""", "hasNamedMember applies only")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[]}""", "hasNamedMember is empty")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[1]}""", "is not an object")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":""}]}""", "no bacv:hasFieldName")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":5}]}""", "no bacv:hasFieldName")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":"a"},{"bacv:hasFieldName":"a"}]}""", "more than once")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":"a","bacv:hasContextTag":255}]}""", "0 to 254")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":"a","bacv:hasContextTag":-1}]}""", "0 to 254")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":"a","bacv:hasContextTag":"1"}]}""", "0 to 254")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":"a","bacv:hasContextTag":1},{"bacv:hasFieldName":"b","bacv:hasContextTag":1}]}""", "context tag 1 is given more than once")]
        [InlineData("""{"@type":"bacv:Choice","bacv:hasNamedMember":[{"bacv:hasFieldName":"a","bacv:hasDataType":"Real"}]}""", "the member a")]
        [InlineData("""{"@type":"bacv:Sequence","bacv:isISO8601":"yes"}""", "hasNamedMember is missing")]
        [InlineData("""{"@type":"bacv:Sequence","bacv:isISO8601":"yes","bacv:hasNamedMember":{"bacv:hasFieldName":"a"}}""", "isISO8601 is not a boolean")]
        [InlineData("""{"@type":"bacv:Choice","bacv:isISO8601":true}""", "isISO8601 applies only")]
        [InlineData("""{"@type":"bacv:Sequence","bacv:isISO8601":true,"bacv:hasNamedMember":[{"bacv:hasFieldName":"d","bacv:hasDataType":{"@type":"bacv:Date"}}]}""", "a bacv:Date and then a bacv:Time")]
        [InlineData("""{"@type":"bacv:Sequence","bacv:isISO8601":true,"bacv:hasNamedMember":[{"bacv:hasFieldName":"t","bacv:hasDataType":{"@type":"bacv:Time"}},{"bacv:hasFieldName":"d","bacv:hasDataType":{"@type":"bacv:Date"}}]}""", "a bacv:Date and then a bacv:Time")]
        [InlineData("""{"@type":"bacv:Real","bacv:hasBinaryRepresentation":"hex"}""", "hasBinaryRepresentation applies only")]
        [InlineData("""{"@type":"bacv:OctetString","bacv:hasBinaryRepresentation":"base32"}""", "is not one of")]
        [InlineData("""{"@type":"bacv:OctetString","bacv:hasBinaryRepresentation":1}""", "is not one of")]
        [InlineData("""{"@type":"bacv:Real","bacv:hasValueMap":[]}""", "hasValueMap applies only")]
        [InlineData("""{"@type":"bacv:Enumerated","bacv:hasValueMap":[1]}""", "is not an object")]
        [InlineData("""{"@type":"bacv:Enumerated","bacv:hasValueMap":[{"bacv:hasLogicalVal":"a"}]}""", "non-negative integer")]
        [InlineData("""{"@type":"bacv:Enumerated","bacv:hasValueMap":[{"bacv:hasProtocolVal":-1,"bacv:hasLogicalVal":"a"}]}""", "non-negative integer")]
        [InlineData("""{"@type":"bacv:Enumerated","bacv:hasValueMap":[{"bacv:hasProtocolVal":"1","bacv:hasLogicalVal":"a"}]}""", "non-negative integer")]
        [InlineData("""{"@type":"bacv:Boolean","bacv:hasValueMap":[{"bacv:hasProtocolVal":2,"bacv:hasLogicalVal":"a"}]}""", "neither 0 nor 1")]
        [InlineData("""{"@type":"bacv:BitString","bacv:hasValueMap":[{"bacv:hasProtocolVal":4096,"bacv:hasLogicalVal":"a"}]}""", "beyond the bits")]
        [InlineData("""{"@type":"bacv:Unsigned","bacv:hasValueMap":[{"bacv:hasProtocolVal":1}]}""", "no bacv:hasLogicalVal")]
        [InlineData("""{"@type":"bacv:Unsigned","bacv:hasValueMap":[{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":1.5}]}""", "no bacv:hasLogicalVal")]
        [InlineData("""{"@type":"bacv:Unsigned","bacv:hasValueMap":[{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":"a"},{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":"b"}]}""", "hasProtocolVal 1 is given more than once")]
        [InlineData("""{"@type":"bacv:Unsigned","bacv:hasValueMap":[{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":"a"},{"bacv:hasProtocolVal":2,"bacv:hasLogicalVal":"a"}]}""", "hasLogicalVal \"a\" is given more than once")]
        public void A_data_type_that_breaks_the_binding_is_rejected(string json, string problem)
        {
            string result = BACnetDataType.TryParse(JToken.Parse(json), out BACnetDataType type);

            Assert.Contains(problem, result, StringComparison.Ordinal);
            Assert.Null(type);
        }

        [Fact]
        public void Data_types_nested_too_deeply_are_rejected()
        {
            JObject type = new() { ["@type"] = "bacv:Real" };
            for (int i = 0; i < 18; i++)
            {
                type = new JObject { ["@type"] = "bacv:SequenceOf", ["bacv:hasMember"] = type };
            }

            Assert.Contains("nested deeper than 16 levels", BACnetDataType.TryParse(type, out _), StringComparison.Ordinal);
        }

        [Fact]
        public void A_tagged_sequence_numbers_its_members_from_zero()
        {
            BACnetDataType type = BACnetDataType.TaggedSequence(("a", BACnetDataType.Of(BACnetTypeKind.Real)), ("b", null));

            Assert.Equal([0, 1], type.NamedMembers.Select(m => m.ContextTag));
            Assert.True(type.IsConstructed);
            Assert.False(BACnetDataType.Of(BACnetTypeKind.Real).IsConstructed);
            Assert.Equal("x", (string)BACnetDataType.Term(new JObject { ["bacv:name"] = "x", ["name"] = "y" }, "name"));
            Assert.Equal("y", (string)BACnetDataType.Term(new JObject { ["name"] = "y" }, "name"));
            Assert.Null(BACnetDataType.Term(null, "name"));
        }
    }
}
