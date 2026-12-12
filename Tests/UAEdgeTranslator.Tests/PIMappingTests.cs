namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using Xunit;

    /// <summary>The PI value, quality and time mapping of <see cref="PIHistoryMapping"/>.</summary>
    public sealed class PIMappingTests
    {
        private static readonly DateTime s_t0 = new(2024, 1, 1, 9, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData("1.5", "Double", 1.5)]
        [InlineData("1.5", "Float", 1.5f)]
        [InlineData("200", "Byte", (byte)200)]
        [InlineData("-5", "Short", (short)-5)]
        [InlineData("65535", "UnsignedShort", (ushort)65535)]
        [InlineData("-7", "Integer", -7)]
        [InlineData("9007199254740993", "Long", 9007199254740993L)]
        [InlineData("\"18446744073709551615\"", "UnsignedLong", 18446744073709551615UL)]
        [InlineData("42", "String", "42")]
        [InlineData("\"text\"", "String", "text")]
        [InlineData("true", "Boolean", true)]
        [InlineData("\"1\"", "Boolean", true)]
        [InlineData("\" 0 \"", "Boolean", false)]
        [InlineData("\" False \"", "Boolean", false)]
        [InlineData("2", "Boolean", true)]
        [InlineData("0.0", "Boolean", false)]
        [InlineData("\"PT1S\"", "Duration", "PT1S")]
        [InlineData("[1,2]", "String", "[1,2]")]
        public void Scalar_values_convert_to_the_tag_type(string json, string type, object expected)
        {
            Assert.Equal(expected, PIHistoryMapping.ConvertValue(PIHistoryMapping.Parse(json), type));
        }

        [Fact]
        public void Times_and_missing_values_convert()
        {
            Assert.Equal(s_t0, PIHistoryMapping.ConvertValue(new JValue("2024-01-01T10:00:00+01:00"), "DateTime"));
            Assert.Equal(s_t0, PIHistoryMapping.ConvertValue(new JValue(s_t0), "DateTime"));
            Assert.Null(PIHistoryMapping.ConvertValue(null, "Float"));
            Assert.Null(PIHistoryMapping.ConvertValue(JValue.CreateNull(), "Float"));
            Assert.Null(PIHistoryMapping.Parse("  "));
            Assert.Null(PIHistoryMapping.Parse(null));
            Assert.Throws<FormatException>(() => PIHistoryMapping.ConvertValue(new JValue("maybe"), "Boolean"));
        }

        [Fact]
        public void Local_and_unspecified_times_are_taken_to_UTC()
        {
            DateTime local = s_t0.ToLocalTime();

            Assert.Equal(DateTimeKind.Local, local.Kind);
            Assert.Equal(s_t0, PIHistoryMapping.ToUtc(local));
            Assert.Equal(DateTimeKind.Utc, PIHistoryMapping.ToUtc(local).Kind);
            Assert.Equal(DateTimeKind.Utc, PIHistoryMapping.ToUtc(DateTime.SpecifyKind(s_t0, DateTimeKind.Unspecified)).Kind);
            Assert.Equal("2024-01-01T09:00:00.0000000Z", PIHistoryMapping.FormatTime(local));
        }

        [Fact]
        public void Quality_follows_the_good_and_questionable_flags()
        {
            Assert.Equal(StatusCodes.Good.Code, PIHistoryMapping.QualityOf(null));
            Assert.Equal(StatusCodes.Good.Code, PIHistoryMapping.QualityOf(JObject.Parse("""{ "Value": 1 }""")));
            Assert.Equal(StatusCodes.Bad.Code, PIHistoryMapping.QualityOf(JObject.Parse("""{ "Value": 1, "Good": false }""")));
            Assert.Equal(StatusCodes.BadOutOfService.Code, PIHistoryMapping.QualityOf(JObject.Parse("""{ "Value": { "Name": "Shutdown", "Value": 254 }, "Good": false }""")));
            Assert.Equal(StatusCodes.Uncertain.Code, PIHistoryMapping.QualityOf(JObject.Parse("""{ "Value": 1, "Good": true, "Questionable": true }""")));
            Assert.Equal(StatusCodes.Good.Code, PIHistoryMapping.QualityOf(JObject.Parse("""{ "Value": 1, "Good": "no", "Questionable": "yes" }""")));
        }

        [Fact]
        public void Only_objects_flagged_as_system_are_system_states()
        {
            Assert.False(PIHistoryMapping.IsSystemState(new JValue(1), out string name));
            Assert.Null(name);
            Assert.False(PIHistoryMapping.IsSystemState(JObject.Parse("""{ "Name": "Running", "IsSystem": false }"""), out _));
            Assert.False(PIHistoryMapping.IsSystemState(JObject.Parse("""{ "Name": "Running", "IsSystem": "true" }"""), out _));
            Assert.True(PIHistoryMapping.IsSystemState(JObject.Parse("""{ "Name": "No Data", "IsSystem": true }"""), out name));
            Assert.Equal("No Data", name);
            Assert.Equal(StatusCodes.Bad.Code, PIHistoryMapping.SystemStateStatus(null));
            Assert.Equal(StatusCodes.BadOutOfService.Code, PIHistoryMapping.SystemStateStatus(" OUT OF SERVICE "));
            Assert.Equal(StatusCodes.BadNoData.Code, PIHistoryMapping.SystemStateStatus("Arc Off-line"));
        }

        [Fact]
        public void A_bare_value_converts_without_quality_or_timestamp()
        {
            AssetValue value = PIHistoryMapping.ToAssetValue(new JValue("12"), "Integer");

            Assert.Equal(12, value.Value);
            Assert.Equal(StatusCodes.Good.Code, value.StatusCode);
            Assert.Null(value.SourceTimestamp);
        }

        [Fact]
        public void A_timed_value_that_does_not_convert_is_a_type_mismatch_at_its_time()
        {
            AssetValue value = PIHistoryMapping.ToAssetValue(PIHistoryMapping.Parse("""{ "Timestamp": "2024-01-01T09:00:00Z", "Value": "abc", "Good": true }"""), "Float");

            Assert.Null(value.Value);
            Assert.Equal(StatusCodes.BadTypeMismatch.Code, value.StatusCode);
            Assert.Equal(s_t0, value.SourceTimestamp);
        }

        [Fact]
        public void A_timed_value_without_a_timestamp_has_none()
        {
            AssetValue value = PIHistoryMapping.ToAssetValue(JObject.Parse("""{ "Timestamp": 5, "Value": 1.5 }"""), "Double");

            Assert.Equal(1.5, value.Value);
            Assert.Null(value.SourceTimestamp);
        }

        [Fact]
        public void Values_are_written_as_PI_JSON()
        {
            JToken token = new JValue(3);

            Assert.Equal(JTokenType.Null, PIHistoryMapping.ToPiValue(null).Type);
            Assert.Same(token, PIHistoryMapping.ToPiValue(token));
            Assert.Equal("2024-01-01T09:00:00.0000000Z", PIHistoryMapping.ToPiValue(s_t0).ToString());
            Assert.Equal(JTokenType.Float, PIHistoryMapping.ToPiValue(1.25).Type);

            JObject plain = PIHistoryMapping.ToTimedValue("*", "on");
            JObject questionable = PIHistoryMapping.ToTimedValue("*", 1, questionable: true);
            Assert.False(plain.ContainsKey("Questionable"));
            Assert.True(questionable.Value<bool>("Questionable"));
            Assert.Equal("on", plain.Value<string>("Value"));
        }

        [Fact]
        public void Unknown_aggregates_have_no_PI_summary()
        {
            Assert.False(PIHistoryMapping.TryGetSummary(null, out string summaryType, out string calculationBasis));
            Assert.Null(summaryType);
            Assert.Null(calculationBasis);
            Assert.False(PIHistoryMapping.TryGetSummary("Total", out _, out _));
            Assert.True(PIHistoryMapping.TryGetSummary("TimeAverage", out summaryType, out calculationBasis));
            Assert.Equal(("Average", "TimeWeighted"), (summaryType, calculationBasis));
        }
    }
}
