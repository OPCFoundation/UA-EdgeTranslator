namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using Xunit;

    /// <summary>
    /// The WoT type to OPC UA DataType mapping of OPC 10100-1 section 6.3.8, Table 14.
    /// </summary>
    public sealed class WotTypeMappingTests
    {
        [Theory]
        [InlineData("""{ "type": "boolean" }""", DataTypes.Boolean)]
        [InlineData("""{ "type": "number" }""", DataTypes.Double)]
        [InlineData("""{ "type": "integer" }""", DataTypes.Int64)]
        [InlineData("""{ "type": "string" }""", DataTypes.String)]
        [InlineData("""{ "type": "object" }""", DataTypes.BaseDataType)]
        [InlineData("""{ "type": "null" }""", DataTypes.BaseDataType)]
        [InlineData("""{ }""", DataTypes.BaseDataType)]
        [InlineData("""{ "type": "array", "items": { "type": "boolean" } }""", DataTypes.Boolean)]
        [InlineData("""{ "type": "array", "items": { "type": "number" } }""", DataTypes.Double)]
        [InlineData("""{ "type": "array", "items": { "type": "integer" } }""", DataTypes.Int64)]
        [InlineData("""{ "type": "array", "items": { "type": "string" } }""", DataTypes.String)]
        [InlineData("""{ "type": "array", "items": { "type": "object" } }""", DataTypes.BaseDataType)]
        [InlineData("""{ "type": "array", "items": { } }""", DataTypes.BaseDataType)]
        [InlineData("""{ "type": "array" }""", DataTypes.BaseDataType)]
        public void A_property_takes_the_data_type_of_its_wot_type(string property, uint expected)
        {
            Assert.Equal(new NodeId(expected), WotTypeMapping.ToDataType(JsonConvert.DeserializeObject<Property>(property)));
        }

        [Theory]
        [InlineData("""{ "type": "boolean" }""", DataTypes.Boolean)]
        [InlineData("""{ "type": "number" }""", DataTypes.Double)]
        [InlineData("""{ "type": "integer" }""", DataTypes.Int64)]
        [InlineData("""{ "type": "string" }""", DataTypes.String)]
        [InlineData("""{ "type": "object" }""", DataTypes.ByteString)]
        [InlineData("""{ "type": "array", "items": { "type": "integer" } }""", DataTypes.String)]
        [InlineData("""{ }""", DataTypes.BaseDataType)]
        public void An_action_argument_takes_the_data_type_of_its_wot_type(string argument, uint expected)
        {
            Assert.Equal(new NodeId(expected), WotTypeMapping.ToArgumentDataType(JsonConvert.DeserializeObject<Property>(argument)));
        }

        [Theory]
        [InlineData("""{ "readOnly": true }""", false)]
        [InlineData("""{ "type": "string" }""", true)]
        [InlineData("""{ "type": "null" }""", true)]
        public void A_missing_type_stays_missing_when_a_property_is_saved(string json, bool hasType)
        {
            Property property = JsonConvert.DeserializeObject<Property>(json);
            JObject saved = JObject.Parse(JsonConvert.SerializeObject(property));

            Assert.Equal(!hasType, property.IsTypeAbsent);
            Assert.Equal((string)JObject.Parse(json)["type"], (string)saved["type"]);
        }

        public static TheoryData<object, uint, object> Convertible => new()
        {
            // Modbus returns 8/16-bit registers as Float.
            { 42f, DataTypes.Int64, 42L },
            { (short)-7, DataTypes.Int64, -7L },
            { 4000000000u, DataTypes.Int64, 4000000000L },
            { 16777217, DataTypes.Int64, 16777217L },
            { 2.6d, DataTypes.Int64, 3L },
            { true, DataTypes.Int64, 1L },
            { "9223372036854775807", DataTypes.Int64, long.MaxValue },
            { "12.0", DataTypes.Int64, 12L },
            { 1.5f, DataTypes.Double, 1.5d },
            { "-2.25", DataTypes.Double, -2.25d },
            { TimeSpan.FromSeconds(1.5), DataTypes.Double, 1500d },
            { 0f, DataTypes.Boolean, false },
            { 1f, DataTypes.Boolean, true },
            { "true", DataTypes.Boolean, true },
            { "0", DataTypes.Boolean, false },
            { "text", DataTypes.String, "text" },
            { 1.5d, DataTypes.String, "1.5" },
            { new byte[] { 1, 2, 3 }, DataTypes.String, "AQID" },
            { TimeSpan.FromSeconds(90), DataTypes.String, "PT1M30S" },
            { new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), DataTypes.String, "2026-01-02T03:04:05.0000000Z" },
            { new short[] { 1, -2 }, DataTypes.Int64, new long[] { 1, -2 } },
            { new float[] { 0.5f, 2f }, DataTypes.Double, new[] { 0.5d, 2d } },
            { Array.Empty<float>(), DataTypes.Int64, Array.Empty<long>() },
            { new JArray(1, 2), DataTypes.Int64, new long[] { 1, 2 } },
            { long.MinValue, DataTypes.Int64, long.MinValue },
            { 13835058055282163712UL, DataTypes.UInt64, 13835058055282163712UL },
            { ulong.MaxValue, DataTypes.UInt64, ulong.MaxValue },
            { 0, DataTypes.UInt64, 0UL },
            { 2.6d, DataTypes.UInt64, 3UL },
            { "18446744073709551615", DataTypes.UInt64, ulong.MaxValue },
            { new object[] { 1, ulong.MaxValue }, DataTypes.UInt64, new[] { 1UL, ulong.MaxValue } },
            // Neither a DataType of Table 14 nor UInt64: the driver's value is kept.
            { 42f, DataTypes.BaseDataType, 42f },
            { 42f, DataTypes.UInt16, 42f }
        };

        [Theory]
        [MemberData(nameof(Convertible))]
        public void A_driver_value_is_converted_to_the_data_type(object value, uint dataType, object expected)
        {
            CultureInfo previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

                Assert.True(WotTypeMapping.TryConvert(value, new NodeId(dataType), out object converted));
                Assert.Equal(expected.GetType(), converted.GetType());
                Assert.Equal(expected, converted);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        public static TheoryData<object, uint> Unconvertible => new()
        {
            { "not a number", DataTypes.Int64 },
            { "not a number", DataTypes.Double },
            { "maybe", DataTypes.Boolean },
            { float.NaN, DataTypes.Int64 },
            { 9223372036854775808d, DataTypes.Int64 },
            { ulong.MaxValue, DataTypes.Int64 },
            { "9223372036854775808", DataTypes.Int64 },
            { -1, DataTypes.UInt64 },
            { -1d, DataTypes.UInt64 },
            { "-1", DataTypes.UInt64 },
            { "18446744073709551616", DataTypes.UInt64 },
            { 18446744073709551616d, DataTypes.UInt64 },
            { double.NaN, DataTypes.UInt64 },
            { DateTime.UnixEpoch, DataTypes.Int64 },
            { new object[] { 1, "x" }, DataTypes.Int64 },
            { new object[] { 1, null }, DataTypes.Int64 },
            { new Dictionary<string, object> { ["A"] = 1 }, DataTypes.String }
        };

        [Fact]
        public void A_value_outside_the_range_is_rejected_without_an_exception()
        {
            // A polled tag can be out of range on every read.
            int thread = Environment.CurrentManagedThreadId;
            int thrown = 0;
            void Count(object sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) => thrown += Environment.CurrentManagedThreadId == thread ? 1 : 0;

            AppDomain.CurrentDomain.FirstChanceException += Count;
            try
            {
                Assert.False(WotTypeMapping.TryConvert(13835058055282163712UL, DataTypeIds.Int64, out _));
                Assert.False(WotTypeMapping.TryConvert(double.NaN, DataTypeIds.Int64, out _));
                Assert.False(WotTypeMapping.TryConvert(-1, DataTypeIds.UInt64, out _));
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= Count;
            }

            Assert.Equal(0, thrown);
        }

        [Theory]
        [MemberData(nameof(Unconvertible))]
        public void A_value_without_a_representation_is_rejected(object value, uint dataType)
        {
            Assert.False(WotTypeMapping.TryConvert(value, new NodeId(dataType), out _));
        }

        [Fact]
        public void A_missing_value_stays_missing()
        {
            Assert.True(WotTypeMapping.TryConvert(null, DataTypeIds.Int64, out object converted));
            Assert.Null(converted);
        }
    }
}
