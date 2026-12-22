namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Xunit;

    /// <summary>
    /// The Forms, item descriptions, history capabilities and result mapping of the W3C WoT OPC HDA binding, which the
    /// OPCHDA driver resolves through the shared OPC Classic sources.
    /// </summary>
    public sealed class OpcHdaBindingTests
    {
        private static readonly OpcClassicServer s_server = ParseServer("opchda://localhost/Vendor.OPCHDAServer.1/");

        private static OpcClassicServer ParseServer(string uri)
        {
            Assert.Null(OpcClassicUri.TryParseServer(uri, "opchda", null, out OpcClassicServer server));
            return server;
        }

        private static string Resolve(string json, Property property, out OpcHdaTagConfig config) =>
            OpcClassicOps.ReadForm<OpcHdaForm>(JObject.Parse(json)).Resolve(s_server, property, out config);

        private static Property ReadOnly => new() { Type = TypeEnum.Number, ReadOnly = true };

        [Fact]
        public void An_observed_item_form_polls_at_its_update_interval()
        {
            Assert.Null(Resolve(
                """{ "href": "Plant1.Unit3.Reactor%2FTemperature", "op": ["readproperty", "observeproperty", "unobserveproperty"], "opchdav:updateInterval": 5000, "opchdav:timeout": 3000 }""",
                ReadOnly, out OpcHdaTagConfig config));

            Assert.Equal("Plant1.Unit3.Reactor/Temperature", config.ItemId);
            Assert.True(config.Observe);
            Assert.Equal(5000ul, config.UpdateInterval);
            Assert.Equal(3000u, config.Timeout);
            Assert.False(config.IsServer);
            Assert.Equal(5000, OpcHdaMapping.PollingInterval(config));
        }

        [Fact]
        public void A_read_only_form_polls_once_a_second()
        {
            Assert.Null(Resolve("""{ "href": "BatchId", "opchdav:updateInterval": 10 }""", ReadOnly, out OpcHdaTagConfig config));

            Assert.False(config.Observe);
            Assert.Equal(1000, OpcHdaMapping.PollingInterval(config));
            Assert.Equal(int.MaxValue, OpcHdaMapping.PollingInterval(new OpcHdaTagConfig { ItemId = "x", Observe = true, UpdateInterval = ulong.MaxValue }));
        }

        [Fact]
        public void A_server_form_reads_the_server_status()
        {
            Assert.Null(Resolve("""{ "href": "./" }""", new Property { Type = TypeEnum.Object, ReadOnly = true }, out OpcHdaTagConfig config));

            Assert.True(config.IsServer);
        }

        [Theory]
        [InlineData("""{ "op": "readproperty" }""", "href is required")]
        [InlineData("""{ "href": "Flow", "op": "writeproperty" }""", "HistoryUpdate")]
        [InlineData("""{ "href": "Flow", "op": "invokeaction" }""", "no mapping for invokeaction")]
        [InlineData("""{ "href": "Flow", "op": ["readproperty", "observeproperty"] }""", "must carry opchdav:updateInterval")]
        [InlineData("""{ "href": "./", "op": "observeproperty", "opchdav:updateInterval": 1000 }""", "must only contain readproperty")]
        [InlineData("""{ "href": "Plant1/Flow" }""", "single path segment")]
        public void A_form_that_breaks_a_rule_of_the_binding_is_rejected(string json, string reason)
        {
            string problem = Resolve(json, ReadOnly, out OpcHdaTagConfig config);

            Assert.Null(config);
            Assert.NotNull(problem);
            Assert.Contains(reason, problem, StringComparison.Ordinal);
        }

        [Fact]
        public void A_property_of_an_opchda_form_must_be_read_only()
        {
            Assert.Contains("must be declared readOnly", Resolve("""{ "href": "Flow" }""", new Property { Type = TypeEnum.Number }, out _), StringComparison.Ordinal);
        }

        [Fact]
        public void An_archiving_item_is_described_as_an_observable_property()
        {
            Property property = OpcHdaMapping.DescribeItem("Plant1.Unit3.Reactor/Temperature", new Dictionary<int, object>
            {
                [OpcHdaMapping.AttributeDataType] = (short)4,
                [OpcHdaMapping.AttributeDescription] = "Reactor temperature",
                [OpcHdaMapping.AttributeEngineeringUnits] = "degC",
                [OpcHdaMapping.AttributeArchiving] = true,
                [OpcHdaMapping.AttributeMinTimeInterval] = 2.0001m
            });

            Assert.Equal(TypeEnum.Number, property.Type);
            Assert.True(property.ReadOnly);
            Assert.True(property.Observable);
            Assert.Equal("Reactor temperature", property.Description);
            Assert.Equal("degC", property.Unit);

            JObject form = Assert.IsType<JObject>(Assert.Single(property.Forms));
            Assert.Equal("Plant1.Unit3.Reactor%2FTemperature", (string)form["href"]);
            Assert.Equal(new[] { "readproperty", "observeproperty", "unobserveproperty" }, form["op"].ToObject<string[]>());
            Assert.Equal(2001ul, (ulong)form["opchdav:updateInterval"]);

            Assert.Null(OpcClassicOps.ReadForm<OpcHdaForm>(form).Resolve(s_server, property, out OpcHdaTagConfig config));
            Assert.Equal(2001, OpcHdaMapping.PollingInterval(config));
        }

        [Fact]
        public void An_item_that_does_not_archive_is_read_only_and_polls_no_faster_than_once_a_second()
        {
            Property plain = OpcHdaMapping.DescribeItem("Flow", null);

            Assert.Equal(TypeEnum.Number, plain.Type);
            Assert.False(plain.Observable);
            Assert.Null(plain.Description);
            Assert.Null(plain.Unit);
            Assert.Equal("readproperty", (string)((JObject)plain.Forms[0])["op"]);

            Property fast = OpcHdaMapping.DescribeItem("Fast", new Dictionary<int, object> { [OpcHdaMapping.AttributeArchiving] = 1, [OpcHdaMapping.AttributeMinTimeInterval] = 0.1 });
            Assert.Equal(1000ul, (ulong)((JObject)fast.Forms[0])["opchdav:updateInterval"]);
        }

        [Fact]
        public void The_data_type_attribute_selects_the_type_of_the_property()
        {
            Property array = OpcHdaMapping.DescribeItem("Names", new Dictionary<int, object> { [OpcHdaMapping.AttributeDataType] = 8 | 0x2000 });

            Assert.Equal(TypeEnum.Array, array.Type);
            Assert.Equal(TypeEnum.String, array.Items.Type);
            Assert.Equal(TypeEnum.Boolean, OpcHdaMapping.DescribeItem("Flag", new Dictionary<int, object> { [OpcHdaMapping.AttributeDataType] = 11 }).Type);
            Assert.Null(OpcHdaMapping.DescribeItem("Unsupported", new Dictionary<int, object> { [OpcHdaMapping.AttributeDataType] = 13 }));

            Assert.Null(OpcHdaMapping.DescribeItem("Signed", new Dictionary<int, object> { [OpcHdaMapping.AttributeDataType] = 20 }).OpcUaType);
            Assert.Equal(Property.UInt64MapToType, OpcHdaMapping.DescribeItem("Unsigned", new Dictionary<int, object> { [OpcHdaMapping.AttributeDataType] = 21 }).OpcUaType);
            Assert.Equal(Property.UInt64MapToType, OpcHdaMapping.DescribeItem("Array", new Dictionary<int, object> { [OpcHdaMapping.AttributeDataType] = 21 | 0x2000 }).OpcUaType);
        }

        [Fact]
        public void The_description_and_unit_of_a_property_are_written_only_when_present()
        {
            string described = JsonConvert.SerializeObject(new Property { Type = TypeEnum.Number, Description = "Flow", Unit = "m3/h" });
            string plain = JsonConvert.SerializeObject(new Property { Type = TypeEnum.Number });

            JObject json = JObject.Parse(described);
            Assert.Equal("Flow", (string)json["description"]);
            Assert.Equal("m3/h", (string)json["unit"]);
            Assert.False(JObject.Parse(plain).ContainsKey("description"));
            Assert.False(JObject.Parse(plain).ContainsKey("unit"));
            Assert.Equal("m3/h", JsonConvert.DeserializeObject<Property>(described).Unit);
        }

        [Fact]
        public void The_capabilities_follow_the_attributes_and_the_server()
        {
            AssetHistoryCapabilities capabilities = OpcHdaMapping.Capabilities(
                new Dictionary<int, object>
                {
                    [OpcHdaMapping.AttributeArchiving] = true,
                    [OpcHdaMapping.AttributeStepped] = "not a flag",
                    [OpcHdaMapping.AttributeDeriveEquation] = "a + b"
                },
                new[] { "TimeAverage" },
                OpcHdaUpdateCapabilities.Insert | OpcHdaUpdateCapabilities.DeleteRaw,
                500);

            Assert.True(capabilities.Historizing);
            Assert.False(capabilities.Stepped);
            Assert.Equal("a + b", capabilities.Definition);
            Assert.True(capabilities.ReadModified);
            Assert.True(capabilities.ReadAtTime);
            Assert.Equal(new[] { "TimeAverage" }, capabilities.Aggregates);
            Assert.True(capabilities.Insert);
            Assert.False(capabilities.Replace);
            Assert.False(capabilities.InsertReplace);
            Assert.True(capabilities.DeleteRaw);
            Assert.False(capabilities.DeleteAtTime);
            Assert.Equal(500u, capabilities.MaxReturnValues);

            AssetHistoryCapabilities none = OpcHdaMapping.Capabilities(null, null, OpcHdaUpdateCapabilities.None, 0);
            Assert.False(none.Historizing);
            Assert.Null(none.Definition);
            Assert.Empty(none.Aggregates);
        }

        [Fact]
        public void The_aggregates_of_the_binding_map_onto_OPC_HDA_aggregate_identifiers()
        {
            Assert.Equal(19, OpcHdaMapping.Aggregates.Count);
            Assert.Equal(1, OpcHdaMapping.AggregateId("Interpolative"));
            Assert.Equal(4, OpcHdaMapping.AggregateId("TimeAverage"));
            Assert.Equal(24, OpcHdaMapping.AggregateId("AnnotationCount"));
            Assert.Null(OpcHdaMapping.AggregateId("timeaverage"));
            Assert.Null(OpcHdaMapping.AggregateId("StandardDeviationSample"));
            Assert.Equal(new[] { "Interpolative", "TimeAverage", "Maximum" }, OpcHdaMapping.AggregateNames(new[] { 10, 4, 1, 99 }));
            Assert.Empty(OpcHdaMapping.AggregateNames(null));
        }

        [Fact]
        public void History_updates_map_onto_OPC_HDA_edit_types_and_back()
        {
            Assert.Equal(1, OpcHdaMapping.EditType(AssetHistoryUpdateType.Insert));
            Assert.Equal(2, OpcHdaMapping.EditType(AssetHistoryUpdateType.Replace));
            Assert.Equal(3, OpcHdaMapping.EditType(AssetHistoryUpdateType.InsertReplace));
            Assert.Equal(AssetHistoryEditType.Insert, OpcHdaMapping.ToEditType(1));
            Assert.Equal(AssetHistoryEditType.Replace, OpcHdaMapping.ToEditType(2));
            Assert.Equal(AssetHistoryEditType.Update, OpcHdaMapping.ToEditType(3));
            Assert.Equal(AssetHistoryEditType.Delete, OpcHdaMapping.ToEditType(4));
        }

        [Fact]
        public void OPC_HDA_results_map_onto_status_codes()
        {
            Assert.Equal(StatusCodes.Good.Code, OpcHdaMapping.ToStatusCode("S_MOREDATA", 0));
            Assert.Equal(StatusCodes.GoodNoData.Code, OpcHdaMapping.ToStatusCode("S_NODATA", 0));
            Assert.Equal(StatusCodes.GoodEntryInserted.Code, OpcHdaMapping.ToStatusCode("S_INSERTED", 0));
            Assert.Equal(StatusCodes.GoodEntryReplaced.Code, OpcHdaMapping.ToStatusCode("S_REPLACED", 0));
            Assert.Equal(StatusCodes.BadEntryExists.Code, OpcHdaMapping.ToStatusCode("E_DATAEXISTS", -1));
            Assert.Equal(StatusCodes.BadNoEntryExists.Code, OpcHdaMapping.ToStatusCode("E_NODATAEXISTS", -1));
            Assert.Equal(StatusCodes.BadAggregateNotSupported.Code, OpcHdaMapping.ToStatusCode("E_INVALIDAGGREGATE", -1, processedRead: true));
            Assert.Equal(StatusCodes.BadHistoryOperationUnsupported.Code, OpcHdaMapping.ToStatusCode("E_NOT_AVAIL", -1));
            Assert.Equal(StatusCodes.BadNodeIdUnknown.Code, OpcHdaMapping.ToStatusCode(null, OpcClassicHResults.UnknownItemId));
            Assert.Equal(StatusCodes.BadUserAccessDenied.Code, OpcHdaMapping.ToStatusCode(null, OpcClassicHResults.AccessDenied));
            Assert.Equal(StatusCodes.Good.Code, OpcHdaMapping.ToStatusCode(null, 1));
            Assert.Equal(StatusCodes.BadUnexpectedError.Code, OpcHdaMapping.ToStatusCode(null, unchecked((int)0x80004005)));
        }

        [Fact]
        public void OPC_HDA_qualities_map_onto_status_codes_with_historian_bits()
        {
            Assert.Equal(StatusCodes.Good.Code | 0x400u, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaRaw | 0xC0));
            Assert.Equal(StatusCodes.Good.Code | 0x400u | 0x2u, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaInterpolated | 0xC0));
            Assert.Equal(StatusCodes.Uncertain.Code | 0x400u | 0x1u | 0x4u, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaCalculated | OpcClassicQuality.HdaPartial | 0x40));
            Assert.Equal(StatusCodes.Good.Code | 0x400u | 0x8u, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaExtraData | 0xC0));
            Assert.Equal(StatusCodes.Good.Code, OpcClassicQuality.HdaToStatusCode(0xC0));
            Assert.Equal(StatusCodes.BadBoundNotFound.Code, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaNoBound | OpcClassicQuality.HdaRaw));
            Assert.Equal(StatusCodes.BadNoData.Code, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaNoData));
            Assert.Equal(StatusCodes.BadDataLost.Code, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaDataLost | 0xC0));
            Assert.Equal(StatusCodes.BadTypeMismatch.Code, OpcClassicQuality.HdaToStatusCode(OpcClassicQuality.HdaConversion | 0xC0));
        }

        [Fact]
        public void A_history_value_carries_its_status_and_UTC_time()
        {
            AssetValue good = OpcHdaMapping.ToAssetValue(1.5m, new DateTime(2026, 11, 17, 7, 42, 10, DateTimeKind.Unspecified), OpcClassicQuality.HdaRaw | 0xC0);

            Assert.Equal(1.5, good.Value);
            Assert.Equal(StatusCodes.Good.Code | 0x400u, good.StatusCode);
            Assert.Equal(DateTimeKind.Utc, good.SourceTimestamp.Value.Kind);
            Assert.Equal(new DateTime(2026, 11, 17, 7, 42, 10, DateTimeKind.Utc), good.SourceTimestamp);

            AssetValue missing = OpcHdaMapping.ToAssetValue(0.0, DateTime.UtcNow, OpcClassicQuality.HdaNoData);
            Assert.Null(missing.Value);
            Assert.Equal(StatusCodes.BadNoData.Code, missing.StatusCode);
        }

        [Fact]
        public void The_server_status_of_a_historian_has_the_members_of_the_binding()
        {
            Assert.Equal(
                new[] { "state", "currentTime", "startTime", "version", "maxReturnValues", "statusString", "vendorInfo" },
                OpcClassicServerStatus.Members(OpcClassicServerKind.Hda).Select(member => member.Key));
            Assert.Equal("up", OpcClassicServerStatus.HdaStateName(1));
            Assert.Equal("indeterminate", OpcClassicServerStatus.HdaStateName(3));
            Assert.Null(OpcClassicServerStatus.HdaStateName(4));
            Assert.Equal("OpcHdaServerStatusType", OpcClassicServerStatus.TypeName(OpcClassicServerKind.Hda));
        }
    }
}
