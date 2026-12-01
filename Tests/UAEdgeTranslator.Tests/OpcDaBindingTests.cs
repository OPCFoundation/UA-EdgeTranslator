namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using System;
    using System.Linq;
    using Xunit;

    /// <summary>
    /// The Forms, data types, qualities and server status of the W3C WoT OPC DA binding, which the OPCDA driver
    /// resolves through the shared OPC Classic sources.
    /// </summary>
    public sealed class OpcDaBindingTests
    {
        private static readonly OpcClassicServer s_server = ParseServer("opcda://localhost/Matrikon.OPC.Simulation.1/");

        private static readonly OpcClassicServer s_legacyServer = ParseServer("opc.da://localhost/Matrikon.OPC.Simulation.1");

        private static OpcClassicServer ParseServer(string uri)
        {
            Assert.Null(OpcClassicUri.TryParseServer(uri, "opcda", "opc.da", out OpcClassicServer server));
            return server;
        }

        private static string Resolve(string form, Property property, out OpcDaTagConfig config, OpcClassicServer server = null) =>
            OpcClassicOps.ReadForm<OpcDaForm>(JObject.Parse(form)).Resolve(server ?? s_server, property, out config);

        private static OpcDaTagConfig ResolveValid(string form, Property property, OpcClassicServer server = null)
        {
            string problem = Resolve(form, property, out OpcDaTagConfig config, server);
            Assert.True(problem == null, problem);
            return config;
        }

        [Fact]
        public void An_item_form_resolves_to_the_item_its_type_and_its_subscription()
        {
            OpcDaTagConfig config = ResolveValid(
                """{ "href": "Random.Int4", "op": ["readproperty", "observeproperty", "unobserveproperty"], "opcdav:type": "opcdav:VT_I4", "opcdav:updateRate": 500, "opcdav:deadband": 2.5, "opcdav:maxAge": 100 }""",
                new Property { Type = TypeEnum.Integer, ReadOnly = true });

            Assert.Equal("Random.Int4", config.ItemId);
            Assert.Equal((short)3, config.VarType);
            Assert.Equal((short)3, config.RequestedVarType);
            Assert.True(config.Read);
            Assert.True(config.Observe);
            Assert.False(config.Write);
            Assert.Equal(500u, config.UpdateRate);
            Assert.Equal(2.5f, config.Deadband);
            Assert.Equal(100u, config.MaxAge);
            Assert.Equal("500/2.5", config.GroupKey);
            Assert.False(config.IsServer);
        }

        [Fact]
        public void Without_op_a_writable_property_reads_and_writes_and_requests_the_canonical_type()
        {
            OpcDaTagConfig config = ResolveValid("""{ "href": "Bucket%20Brigade.Real8" }""", new Property { Type = TypeEnum.Number });

            Assert.Equal("Bucket Brigade.Real8", config.ItemId);
            Assert.True(config.Read);
            Assert.True(config.Write);
            Assert.Null(config.VarType);
            Assert.Equal(OpcDaTypes.VtEmpty, config.RequestedVarType);
            Assert.Equal(1000u, config.UpdateRate);
        }

        [Fact]
        public void An_array_form_requests_the_element_type_with_VT_ARRAY()
        {
            OpcDaTagConfig config = ResolveValid(
                """{ "href": "Random.ArrayOfReal8", "op": "readproperty", "opcdav:type": "opcdav:VT_R8", "opcdav:array": true }""",
                new Property { Type = TypeEnum.Array, ReadOnly = true, Items = new ArrayItems { Type = TypeEnum.Number } });

            Assert.True(config.IsArray);
            Assert.Equal((short)(5 | 0x2000), config.RequestedVarType);
        }

        [Fact]
        public void A_server_form_reads_the_server_status()
        {
            OpcDaTagConfig config = ResolveValid(
                """{ "href": "./", "op": ["readproperty", "observeproperty"], "opcdav:updateRate": 1000 }""",
                new Property { Type = TypeEnum.Object, ReadOnly = true });

            Assert.True(config.IsServer);
            Assert.True(config.Observe);
        }

        [Theory]
        [InlineData("""{ "op": "readproperty" }""", "href is required")]
        [InlineData("""{ "href": "Random.Int4", "opcdav:type": "opcdav:VT_UNKNOWN" }""", "not a data type of the binding")]
        [InlineData("""{ "href": "Random.Int4", "opcdav:type": "xsd:int" }""", "not a data type of the binding")]
        [InlineData("""{ "href": "Random.ArrayOfReal8", "opcdav:array": true }""", "must also carry opcdav:type")]
        [InlineData("""{ "href": "Random.Int4", "opcdav:deadband": 150 }""", "percentage from 0 to 100")]
        [InlineData("""{ "href": "Random.Int4", "op": "invokeaction" }""", "no mapping for invokeaction")]
        [InlineData("""{ "href": "./", "op": "writeproperty" }""", "only supports readproperty")]
        [InlineData("""{ "href": "./", "op": "readproperty", "opcdav:type": "opcdav:VT_I4" }""", "do not apply")]
        [InlineData("""{ "href": "Random.Int4", "op": ["readproperty", "observeproperty"], "opcdav:propertyId": 101 }""", "only contain the readproperty")]
        [InlineData("""{ "href": "Random.Int4", "op": "readproperty", "opcdav:propertyId": 101, "opcdav:updateRate": 10 }""", "must not carry opcdav:updateRate")]
        [InlineData("""{ "href": "Random/Int4" }""", "single path segment")]
        public void A_form_that_breaks_a_rule_of_the_binding_is_rejected(string form, string reason)
        {
            string problem = Resolve(form, new Property { Type = TypeEnum.Integer }, out OpcDaTagConfig config);

            Assert.Null(config);
            Assert.NotNull(problem);
            Assert.Contains(reason, problem, StringComparison.Ordinal);
        }

        [Fact]
        public void A_readOnly_property_must_not_be_written()
        {
            string problem = Resolve("""{ "href": "Random.Int4", "op": "writeproperty" }""", new Property { Type = TypeEnum.Integer, ReadOnly = true }, out _);

            Assert.Contains("readOnly", problem, StringComparison.Ordinal);
        }

        [Fact]
        public void The_array_term_and_the_type_of_the_property_must_agree()
        {
            Assert.Contains("requires a property of type array", Resolve(
                """{ "href": "Random.ArrayOfReal8", "opcdav:type": "opcdav:VT_R8", "opcdav:array": true }""",
                new Property { Type = TypeEnum.Number }, out _), StringComparison.Ordinal);

            Assert.Contains("needs opcdav:array", Resolve(
                """{ "href": "Random.ArrayOfReal8", "opcdav:type": "opcdav:VT_R8" }""",
                new Property { Type = TypeEnum.Array }, out _), StringComparison.Ordinal);
        }

        [Fact]
        public void A_legacy_form_keeps_its_xsd_type_and_polling_time()
        {
            OpcDaTagConfig config = ResolveValid(
                """{ "href": "Random.Real4", "op": ["readproperty"], "type": "xsd:float", "pollingTime": 250 }""",
                new Property { Type = TypeEnum.Number },
                s_legacyServer);

            Assert.Equal("Random.Real4", config.ItemId);
            Assert.Null(config.VarType);
            Assert.Equal(OpcDaTypes.R4.VarType, config.LegacyVarType);
            Assert.Equal(250u, config.UpdateRate);
        }

        [Fact]
        public void A_legacy_form_with_an_unknown_xsd_type_is_rejected()
        {
            Assert.Contains("is not supported", Resolve(
                """{ "href": "Random.Real4", "type": "xsd:duration" }""", new Property { Type = TypeEnum.String }, out _, s_legacyServer), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("opcdav:VT_R8", "VT_R8")]
        [InlineData("https://www.w3.org/2026/wot/opcda#VT_I2", "VT_I2")]
        [InlineData("https://www.w3.org/2026/wot/opcda/VT_BSTR", "VT_BSTR")]
        [InlineData("VT_R8", null)]
        [InlineData("opcdav:VT_VARIANT", null)]
        [InlineData("", null)]
        public void A_type_term_is_a_compact_or_expanded_IRI_of_the_binding(string term, string name)
        {
            Assert.Equal(name, OpcDaTypes.FromTerm(term)?.Name);
        }

        [Fact]
        public void Every_data_type_maps_its_VARTYPE_and_CLR_type_both_ways()
        {
            Assert.Equal(14, OpcDaTypes.All.Count);
            foreach (OpcDaDataType type in OpcDaTypes.All)
            {
                Assert.Same(type, OpcDaTypes.FromVarType(type.VarType));
                Assert.Same(type, OpcDaTypes.FromVarType(type.VarType | OpcDaTypes.VtArray));
                Assert.Same(type, OpcDaTypes.FromClrType(type.ClrType));
                Assert.Same(type, OpcDaTypes.FromTerm(type.Term));
                Assert.Equal("opcdav:" + type.Name, type.ToString());
            }

            Assert.Null(OpcDaTypes.FromVarType(13));
            Assert.Same(OpcDaTypes.I4, OpcDaTypes.FromLegacyName("xsd:int"));
            Assert.Same(OpcDaTypes.I4, OpcDaTypes.FromLegacyName("XSD:INTEGER"));
            Assert.Same(OpcDaTypes.R8, OpcDaTypes.FromClrType(typeof(double[])));
        }

        [Fact]
        public void A_written_value_is_converted_to_the_requested_type()
        {
            Assert.Equal((short)42, OpcDaTypes.ToVariant(42L, OpcDaTypes.I2, false));
            Assert.True(Assert.IsType<bool>(OpcDaTypes.ToVariant("true", OpcDaTypes.Bool, false)));
            Assert.Equal("1.5", OpcDaTypes.ToVariant(1.5, OpcDaTypes.Bstr, false));
            Assert.Equal(new short[] { 1, 2 }, Assert.IsType<short[]>(OpcDaTypes.ToVariant(new JArray(1, 2).ToObject<object[]>(), OpcDaTypes.I2, true)));
            Assert.Equal(7, OpcDaTypes.ToVariant(7, null, false));

            Assert.Throws<OverflowException>(() => OpcDaTypes.ToVariant(70000, OpcDaTypes.I2, false));
            Assert.Throws<ArgumentException>(() => OpcDaTypes.ToVariant(new[] { 1, 2 }, OpcDaTypes.I2, false));
            Assert.Throws<ArgumentException>(() => OpcDaTypes.ToVariant(1, OpcDaTypes.I2, true));
        }

        [Fact]
        public void A_VT_DATE_is_written_and_read_in_the_time_zone_of_the_item()
        {
            object written = OpcDaTypes.ToVariant("2026-11-17T07:42:10Z", OpcDaTypes.Date, false, 60);

            DateTime local = Assert.IsType<DateTime>(written);
            Assert.Equal(new DateTime(2026, 11, 17, 8, 42, 10), local);
            Assert.Equal(DateTimeKind.Unspecified, local.Kind);
            Assert.Equal("2026-11-17T08:42:10+01:00", OpcDaTypes.FromVariant(local, 60));
            Assert.Equal("2026-11-17T08:42:10Z", OpcDaTypes.FromVariant(local));
        }

        [Fact]
        public void A_read_value_becomes_a_JSON_friendly_value()
        {
            Assert.Equal(1.25, OpcDaTypes.FromVariant(1.25m));
            Assert.Equal(new[] { 1.5, 2.5 }, Assert.IsType<double[]>(OpcDaTypes.FromVariant(new[] { 1.5m, 2.5m })));
            Assert.Equal(new object[] { "2026-11-17T07:42:10Z", 3 }, Assert.IsType<object[]>(OpcDaTypes.FromVariant(new object[] { new DateTime(2026, 11, 17, 7, 42, 10), 3 })));
            Assert.Null(OpcDaTypes.FromVariant(null));
            Assert.Equal("2026-11-17T07:42:10.1250000Z", OpcDaTypes.FormatUtc(new DateTime(2026, 11, 17, 7, 42, 10, 125, DateTimeKind.Utc)));
        }

        [Fact]
        public void Integers_beyond_the_JSON_safe_range_are_detected()
        {
            Assert.True(OpcDaTypes.ExceedsJsonPrecision(long.MaxValue));
            Assert.True(OpcDaTypes.ExceedsJsonPrecision(ulong.MaxValue));
            Assert.True(OpcDaTypes.ExceedsJsonPrecision(new object[] { 1, long.MinValue }));
            Assert.False(OpcDaTypes.ExceedsJsonPrecision(9007199254740992L));
            Assert.False(OpcDaTypes.ExceedsJsonPrecision(1.0e300));
        }

        [Theory]
        [InlineData(0xC0, 0x00000000u)]
        [InlineData(0xD8, 0x00960000u)]
        [InlineData(0x40, 0x40000000u)]
        [InlineData(0x44, 0x40900000u)]
        [InlineData(0x00, 0x80000000u)]
        [InlineData(0x08, 0x808A0000u)]
        [InlineData(0x18, 0x80310000u)]
        [InlineData(0x20, 0x80320000u)]
        public void An_OPC_DA_quality_maps_onto_an_OPC_UA_status_code(int quality, uint statusCode)
        {
            Assert.Equal(statusCode, OpcClassicQuality.ToStatusCode(quality));
            Assert.Equal((short)quality, OpcClassicQuality.ToQuality(statusCode));
        }

        [Fact]
        public void The_limit_bits_of_a_quality_become_the_limit_bits_of_the_status_code()
        {
            uint code = OpcClassicQuality.ToStatusCode(0x41);

            Assert.Equal(StatusCodes.Uncertain.Code, code & 0xFFFF0000);
            Assert.Equal(0x400u, code & 0x400);
            Assert.Equal(0x100u, code & 0x300);
            Assert.Equal((short)0x41, OpcClassicQuality.ToQuality(code));
        }

        [Fact]
        public void The_server_status_has_the_members_of_the_binding()
        {
            Assert.Equal(
                new[] { "state", "startTime", "currentTime", "lastUpdateTime", "groupCount", "bandWidth", "version", "vendorInfo" },
                OpcClassicServerStatus.Members(OpcClassicServerKind.Da).Select(member => member.Key));
            Assert.Equal(
                new[] { "state", "startTime", "currentTime", "lastUpdateTime", "version", "vendorInfo" },
                OpcClassicServerStatus.Members(OpcClassicServerKind.Ae).Select(member => member.Key));
            Assert.Equal("running", OpcClassicServerStatus.StateName(1));
            Assert.Equal("commFault", OpcClassicServerStatus.StateName(6));
            Assert.Null(OpcClassicServerStatus.StateName(7));
            Assert.Equal("OpcDaServerStatusType", OpcClassicServerStatus.TypeName(OpcClassicServerKind.Da));
            Assert.Equal("3.0.12", OpcClassicServerStatus.FormatVersion(3, 0, 12));
        }

        [Fact]
        public void The_server_status_omits_the_times_and_texts_the_server_does_not_report()
        {
            System.Collections.Generic.Dictionary<string, object> status = new();

            OpcClassicServerStatus.AddTime(status, "startTime", DateTime.FromFileTimeUtc(0));
            OpcClassicServerStatus.AddTime(status, "lastUpdateTime", DateTime.MinValue);
            OpcClassicServerStatus.AddTime(status, "currentTime", new DateTime(2026, 11, 17, 7, 42, 10, DateTimeKind.Utc));
            OpcClassicServerStatus.AddText(status, "vendorInfo", string.Empty);
            OpcClassicServerStatus.AddText(status, "version", "1.0.0");

            Assert.Equal(new[] { "currentTime", "version" }, status.Keys.OrderBy(key => key, StringComparer.Ordinal));
            Assert.Equal("2026-11-17T07:42:10.0000000Z", status["currentTime"]);
        }

        [Fact]
        public void A_server_status_property_becomes_a_variable_of_the_status_DataType()
        {
            Property property = new() { Type = TypeEnum.String, ReadOnly = true };

            OpcClassicServerStatus.ApplyTo(property, "Plant1", OpcClassicServerKind.Da);

            Assert.Equal(TypeEnum.Object, property.Type);
            Assert.EndsWith(";s=OpcDaServerStatusType", property.OpcUaType, StringComparison.Ordinal);

            Property mapped = new() { Type = TypeEnum.Object, OpcUaType = "nsu=urn:x;s=Mine" };
            OpcClassicServerStatus.ApplyTo(mapped, "Plant1", OpcClassicServerKind.Da);
            Assert.Equal("nsu=urn:x;s=Mine", mapped.OpcUaType);
        }
    }
}
