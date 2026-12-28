namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using Xunit;
    using static PubSubTest;

    public sealed class StructureJsonTests
    {
        private static readonly (string Name, uint Type)[] s_types =
        [
            ("Float", DataTypes.Float), ("Double", DataTypes.Double), ("Boolean", DataTypes.Boolean), ("SByte", DataTypes.SByte),
            ("Byte", DataTypes.Byte), ("Int16", DataTypes.Int16), ("UInt16", DataTypes.UInt16), ("Int32", DataTypes.Int32),
            ("UInt32", DataTypes.UInt32), ("Int64", DataTypes.Int64), ("UInt64", DataTypes.UInt64), ("String", DataTypes.String)
        ];

        private readonly ServiceMessageContext _context = CreateContext();
        private readonly Dictionary<NodeId, StructureDefinition> _definitions = [];
        private readonly NodeId _type;

        public StructureJsonTests()
        {
            _type = new NodeId("Axis", _context.NamespaceUris.GetIndexOrAppend("http://types/"));
        }

        private StructureDefinition Find(NodeId type) => _definitions.GetValueOrDefault(type);

        private static StructureField Field(string name, NodeId type, int rank = ValueRanks.Scalar) => new() { Name = name, DataType = type, ValueRank = rank };

        private static StructureDefinition Definition(params StructureField[] fields) => new() { Fields = fields };

        private ExtensionObject Binary(Action<BinaryEncoder> encode)
        {
            using var encoder = new BinaryEncoder(_context);
            encode(encoder);
            return new ExtensionObject(NodeId.ToExpandedNodeId(_type, _context.NamespaceUris), new ByteString(encoder.CloseAndReturnBuffer()));
        }

        private JsonElement ToJson(ExtensionObject structure)
        {
            ExtensionObject result = StructureJson.FromBinary(structure, _type, Find, _context);
            Assert.True(result.TryGetAsJson(out string json));
            return Json(json);
        }

        private bool IsUnchanged(ExtensionObject structure) =>
            !StructureJson.FromBinary(structure, _type, Find, _context).TryGetAsJson(out _);

        [Fact]
        public void Every_type_of_field_survives_the_way_to_json_and_back()
        {
            _definitions[_type] = Definition([.. s_types.Select(t => Field(t.Name, new NodeId(t.Type)))]);
            JsonElement json = ToJson(Binary(e =>
            {
                e.WriteFloat(null, 1.5f);
                e.WriteDouble(null, double.PositiveInfinity);
                e.WriteBoolean(null, true);
                e.WriteSByte(null, -1);
                e.WriteByte(null, 2);
                e.WriteInt16(null, -3);
                e.WriteUInt16(null, 4);
                e.WriteInt32(null, -5);
                e.WriteUInt32(null, 6);
                e.WriteInt64(null, long.MinValue);
                e.WriteUInt64(null, ulong.MaxValue);
                e.WriteString(null, "text");
            }));

            Assert.Equal("Infinity", json.GetProperty("Double").GetString());
            Assert.Equal("18446744073709551615", json.GetProperty("UInt64").GetString());

            Dictionary<string, object> fields = StructureJson.ParseFields(json.GetRawText(), Find(_type), Find);
            Assert.Equal([1.5f, double.PositiveInfinity, true, (sbyte)-1, (byte)2, (short)-3, (ushort)4, -5, 6u, long.MinValue, ulong.MaxValue, "text"], fields.Values);
        }

        [Fact]
        public void Nested_structures_and_arrays_are_translated()
        {
            var inner = new NodeId("Inner", _type.NamespaceIndex);
            _definitions[inner] = Definition(Field("X", new NodeId(DataTypes.Int16)));
            _definitions[_type] = Definition(Field("One", inner), Field("Many", inner, ValueRanks.OneDimension));

            JsonElement json = ToJson(Binary(e =>
            {
                e.WriteInt16(null, 1);
                e.WriteInt32(null, 2);
                e.WriteInt16(null, 2);
                e.WriteInt16(null, 3);
            }));

            Assert.Equal("""{"One":{"X":1},"Many":[{"X":2},{"X":3}]}""", json.GetRawText());
            Dictionary<string, object> fields = StructureJson.ParseFields(json.GetRawText(), Find(_type), Find);
            Assert.Equal((short)3, ((Dictionary<string, object>)((object[])fields["Many"])[1])["X"]);
        }

        [Fact]
        public void A_decoded_structure_is_translated()
        {
            _definitions[_type] = Definition(Field("Low", new NodeId(DataTypes.Double)), Field("High", new NodeId(DataTypes.Double)));

            Assert.Equal("""{"Low":1,"High":2}""", ToJson(new ExtensionObject(new Opc.Ua.Range { Low = 1, High = 2 })).GetRawText());
        }

        [Fact]
        public void A_structure_that_cannot_be_translated_stays_as_it_is()
        {
            ExtensionObject structure = Binary(e => e.WriteInt32(null, int.MaxValue));
            Assert.True(IsUnchanged(structure));

            _definitions[_type] = Definition(Field("Many", new NodeId(DataTypes.Int16), ValueRanks.OneDimension));
            Assert.True(IsUnchanged(structure));

            _definitions[_type] = Definition(Field("Time", new NodeId(DataTypes.DateTime)));
            Assert.True(IsUnchanged(structure));

            _definitions[_type] = Definition(Field("Other", new NodeId("Unknown", _type.NamespaceIndex)));
            Assert.True(IsUnchanged(structure));

            _definitions[_type] = Definition(Field("Self", _type));
            Assert.True(IsUnchanged(structure));

            _definitions[_type] = Definition(Field("Long", new NodeId(DataTypes.Int64)));
            Assert.True(IsUnchanged(structure));

            Assert.True(IsUnchanged(ExtensionObject.Null));
        }

        [Theory]
        [InlineData("{", "not valid JSON")]
        [InlineData("5", "The value must be an object")]
        [InlineData("""{"Speed":1,"Steps":[],"Part":{"X":1},"More":1}""", "no field More")]
        [InlineData("""{"Speed":1,"Steps":[]}""", "Part of the structure is missing")]
        [InlineData("""{"Speed":null,"Steps":[],"Part":{"X":1}}""", "Speed of the structure is missing")]
        [InlineData("""{"Speed":1,"Steps":3,"Part":{"X":1}}""", "Steps must be an array")]
        [InlineData("""{"Speed":1,"Steps":[70000],"Part":{"X":1}}""", "70000 is not a valid value of the field Steps")]
        [InlineData("""{"Speed":"fast","Steps":[],"Part":{"X":1}}""", "fast is not a valid value of the field Speed")]
        [InlineData("""{"Speed":1,"Steps":[],"Part":7}""", "Part must be an object")]
        [InlineData("""{"Speed":1,"Steps":[],"Part":{"X":1,"Y":2}}""", "no field Part.Y")]
        [InlineData("""{"Speed":1,"Steps":[],"Part":{"X":{}}}""", "not a valid value of the field Part.X")]
        public void What_does_not_match_the_structure_is_refused(string json, string expected)
        {
            var inner = new NodeId("Inner", _type.NamespaceIndex);
            _definitions[inner] = Definition(Field("X", new NodeId(DataTypes.Int16)));
            _definitions[_type] = Definition(Field("Speed", new NodeId(DataTypes.Float)), Field("Steps", new NodeId(DataTypes.UInt16), ValueRanks.OneDimension), Field("Part", inner));

            ServiceResultException ex = Assert.Throws<ServiceResultException>(() => StructureJson.ParseFields(json, Find(_type), Find));

            Assert.Equal(StatusCodes.BadTypeMismatch, ex.StatusCode);
            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_field_of_an_unknown_type_is_refused()
        {
            StructureDefinition definition = Definition(Field("Part", new NodeId("Unknown", _type.NamespaceIndex)));

            Assert.Throws<ServiceResultException>(() => StructureJson.ParseFields("""{"UaTypeId":"i=1","Part":{}}""", definition, Find));
        }
    }
}
