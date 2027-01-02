namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Reflection;
    using Xunit;

    /// <summary>The OPC UA binary body of a structure and its field values, without a server.</summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public class UAStructureCodecTests
    {
        private readonly IServiceMessageContext _context;

        public UAStructureCodecTests()
        {
            if (Program.Telemetry == null)
            {
                typeof(Program).GetProperty(nameof(Program.Telemetry), BindingFlags.Public | BindingFlags.Static)
                    .SetValue(null, new Opc.Ua.Cloud.ConsoleTelemetry());
            }

            _context = ServiceMessageContext.Create(Program.Telemetry);
        }

        public static TheoryData<string, object, object, int> Scalars => new()
        {
            { "Boolean", "true", true, 1 },
            { "SByte", -5L, (sbyte)-5, 1 },
            { "Byte", 200L, (byte)200, 1 },
            { "Int16", -300L, (short)-300, 2 },
            { "UInt16", 65000L, (ushort)65000, 2 },
            { "Int32", "-70000", -70000, 4 },
            { "Enumeration", 3L, 3, 4 },
            { "UInt32", 4000000000L, 4000000000u, 4 },
            { "Int64", long.MinValue, long.MinValue, 8 },
            { "UInt64", ulong.MaxValue, ulong.MaxValue, 8 },
            { "Float", 1.5d, 1.5f, 4 },
            { "Double", "2.25", 2.25d, 8 },
            { "String", 12L, "12", 6 }
        };

        [Theory]
        [MemberData(nameof(Scalars))]
        public void A_scalar_field_is_converted_to_its_type_and_survives_a_round_trip(string type, object written, object expected, int size)
        {
            UAStructureDefinition definition = Structure("S", Field("F", type));

            byte[] body = UAStructureCodec.Encode(definition, new Dictionary<string, object> { ["F"] = written }, _context, "tag");

            Assert.Equal(size, body.Length);
            Assert.Equal(expected, UAStructureCodec.Decode(definition, body, _context, localLayout: false, "tag")["F"]);
        }

        [Fact]
        public void A_time_is_written_in_UTC_whatever_form_it_has()
        {
            const string noon = "2024-05-01T12:00:00.0000000Z";

            Assert.Equal(noon, WriteTime(new DateTimeOffset(2024, 5, 1, 14, 0, 0, TimeSpan.FromHours(2))));
            Assert.Equal(noon, WriteTime(new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Unspecified)));
            Assert.Equal(noon, WriteTime("2024-05-01T13:00:00+01:00"));
            Assert.Equal(WriteTime(null), WriteTime("  "));
            Assert.NotEqual(noon, WriteTime(null));
        }

        [Fact]
        public void A_value_that_is_no_time_is_refused_with_the_path_of_the_field()
        {
            ArgumentException error = Assert.Throws<ArgumentException>(() => WriteTime(5));

            Assert.StartsWith("tag.T: 5 is not a valid DateTime: a Int32 is not a date and time.", error.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("Byte", 256)]
        [InlineData("Int32", "many")]
        public void A_value_outside_the_type_of_its_field_is_refused(string type, object value)
        {
            UAStructureDefinition definition = Structure("S", Field("F", type));

            ArgumentException error = Assert.Throws<ArgumentException>(
                () => UAStructureCodec.Encode(definition, new Dictionary<string, object> { ["F"] = value }, _context, "tag"));

            Assert.StartsWith($"tag.F: {value} is not a valid {type}: ", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_field_type_the_codec_does_not_know_is_refused_in_both_directions()
        {
            UAStructureDefinition definition = Structure("S", Field("F", "Guid"));

            ArgumentException write = Assert.Throws<ArgumentException>(
                () => UAStructureCodec.Encode(definition, new Dictionary<string, object> { ["F"] = 1 }, _context, "tag"));
            ArgumentException read = Assert.Throws<ArgumentException>(
                () => UAStructureCodec.Decode(definition, new byte[16], _context, localLayout: false, "tag"));

            Assert.Equal("tag.F: the field type Guid is not supported.", write.Message);
            Assert.Equal("tag.F: the field type Guid is not supported.", read.Message);
        }

        [Fact]
        public void Nested_structures_and_arrays_are_written_from_any_kind_of_member_map()
        {
            UAStructureDefinition point = Structure("Point", Field("X", "Int16"), Field("Y", "Int16"));
            UAStructureDefinition definition = Structure(
                "Path",
                new UAFieldDefinition { Name = "Points", DataType = "Point", ValueRank = ValueRanks.OneDimension, StructureDefinition = point },
                new UAFieldDefinition { Name = "Origin", DataType = "Point", ValueRank = ValueRanks.Scalar, StructureDefinition = point },
                new UAFieldDefinition { Name = "Empty", DataType = "Int32", ValueRank = ValueRanks.OneDimension });

            Dictionary<string, object> values = new()
            {
                ["points"] = new ArrayList { new Hashtable { ["x"] = 1, ["y"] = 2 }, JObject.Parse("{ \"X\": 3, \"Y\": 4 }") },
                ["origin"] = "{ \"X\": 5, \"Y\": 6 }",
                ["empty"] = null
            };

            byte[] body = UAStructureCodec.Encode(definition, values, _context, "tag");
            Dictionary<string, object> decoded = UAStructureCodec.Decode(definition, body, _context, localLayout: false, "tag");

            object[] points = Assert.IsType<object[]>(decoded["Points"]);
            Assert.Equal(new Dictionary<string, object> { ["X"] = (short)1, ["Y"] = (short)2 }, points[0]);
            Assert.Equal(new Dictionary<string, object> { ["X"] = (short)3, ["Y"] = (short)4 }, points[1]);
            Assert.Equal(new Dictionary<string, object> { ["X"] = (short)5, ["Y"] = (short)6 }, decoded["Origin"]);
            Assert.Empty(Assert.IsType<object[]>(decoded["Empty"]));
        }

        [Theory]
        [InlineData("text")]
        [InlineData(7)]
        public void A_single_value_for_an_array_field_is_refused(object value)
        {
            UAStructureDefinition definition = Structure("S", new UAFieldDefinition { Name = "A", DataType = "Int32", ValueRank = ValueRanks.OneDimension });

            ArgumentException error = Assert.Throws<ArgumentException>(
                () => UAStructureCodec.Encode(definition, new Dictionary<string, object> { ["A"] = value }, _context, "tag"));

            Assert.Equal("tag.A: expected an array.", error.Message);
        }

        [Fact]
        public void A_missing_field_is_refused_instead_of_written_as_zero()
        {
            UAStructureDefinition definition = Structure("S", Field("A", "Int32"), Field("B", "Int32"));

            ArgumentException error = Assert.Throws<ArgumentException>(
                () => UAStructureCodec.Encode(definition, new Dictionary<string, object> { ["A"] = 1 }, _context, "tag"));

            Assert.Equal("tag.B: the structure value has no member for this field.", error.Message);
        }

        [Fact]
        public void A_body_that_does_not_match_the_fields_is_refused()
        {
            UAStructureDefinition number = Structure("S", Field("F", "Double"));
            UAStructureDefinition array = Structure("S", new UAFieldDefinition { Name = "A", DataType = "Byte", ValueRank = ValueRanks.OneDimension });

            ArgumentException truncated = Assert.Throws<ArgumentException>(() => UAStructureCodec.Decode(number, [1, 2], _context, false, "tag"));
            ArgumentException missing = Assert.Throws<ArgumentException>(() => UAStructureCodec.Decode(number, null, _context, false, "tag"));
            ArgumentException tooMany = Assert.Throws<ArgumentException>(() => UAStructureCodec.Decode(array, [100, 0, 0, 0, 1], _context, false, "tag"));
            ArgumentException trailing = Assert.Throws<ArgumentException>(() => UAStructureCodec.Decode(array, [1, 0, 0, 0, 1, 9, 9], _context, false, "tag"));

            Assert.StartsWith("tag: the encoded structure does not match the fields of S: ", truncated.Message, StringComparison.Ordinal);
            Assert.StartsWith("tag: the encoded structure does not match the fields of S: ", missing.Message, StringComparison.Ordinal);
            Assert.Equal("tag.A: the encoded array claims 100 elements, more than the structure holds.", tooMany.Message);
            Assert.Equal("tag: the encoded structure has 2 bytes more than the fields of S.", trailing.Message);
        }

        [Fact]
        public void Members_that_differ_only_in_case_or_are_no_object_are_refused()
        {
            ArgumentException twice = Assert.Throws<ArgumentException>(
                () => UAStructureCodec.MembersOf(new Dictionary<string, object> { ["a"] = 1, ["A"] = 2 }, "S", "tag"));
            ArgumentException malformed = Assert.Throws<ArgumentException>(() => UAStructureCodec.MembersOf(" { \"a\": ", "S", "tag"));
            ArgumentException number = Assert.Throws<ArgumentException>(() => UAStructureCodec.MembersOf(1, "S", "tag"));

            Assert.Equal("tag: the field A is given more than once.", twice.Message);
            Assert.StartsWith("tag: the structure value is not a JSON object: ", malformed.Message, StringComparison.Ordinal);
            Assert.Equal("tag: expected a S structure, an object with one member per field.", number.Message);
        }

        [Fact]
        public void A_partial_update_keeps_the_other_fields_also_of_a_nested_structure()
        {
            UAStructureDefinition point = Structure("Point", Field("X", "Int16"), Field("Y", "Int16"));
            UAStructureDefinition definition = Structure(
                "S",
                Field("Name", "String"),
                new UAFieldDefinition { Name = "Origin", DataType = "Point", ValueRank = ValueRanks.Scalar, StructureDefinition = point });
            Dictionary<string, object> current = new()
            {
                ["Name"] = "before",
                ["Origin"] = new Dictionary<string, object> { ["X"] = (short)1, ["Y"] = (short)2 }
            };

            Dictionary<string, object> merged = UAStructureCodec.Merge(definition, current, "{ \"origin\": { \"y\": 9 } }", "tag");

            Assert.Equal("before", merged["Name"]);
            Dictionary<string, object> origin = Assert.IsType<Dictionary<string, object>>(merged["Origin"]);
            Assert.Equal((short)1, origin["X"]);
            Assert.Equal(9L, origin["Y"]);

            ArgumentException typo = Assert.Throws<ArgumentException>(
                () => UAStructureCodec.Merge(definition, current, "{ \"Origin\": { \"Z\": 9 } }", "tag"));
            Assert.Equal("tag.Origin: Point has no field named Z.", typo.Message);
        }

        private string WriteTime(object value)
        {
            UAStructureDefinition definition = Structure("S", Field("T", "DateTime"));
            byte[] body = UAStructureCodec.Encode(definition, new Dictionary<string, object> { ["T"] = value }, _context, "tag");
            return Assert.IsType<string>(UAStructureCodec.Decode(definition, body, _context, localLayout: false, "tag")["T"]);
        }

        private static UAStructureDefinition Structure(string name, params UAFieldDefinition[] fields) => new() { TypeName = name, Fields = [.. fields] };

        private static UAFieldDefinition Field(string name, string type) => new() { Name = name, DataType = type, ValueRank = ValueRanks.Scalar };
    }
}
