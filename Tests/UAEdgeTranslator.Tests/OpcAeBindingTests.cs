namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using System;
    using System.Collections.Generic;
    using Xunit;

    /// <summary>
    /// The Forms, event mapping and EventIds of the W3C WoT OPC A&amp;E binding, which the OPCAE driver resolves
    /// through the shared OPC Classic sources.
    /// </summary>
    public sealed class OpcAeBindingTests
    {
        private const string SpecEventId = "EgAAAFBsYW50MS5UYW5rMy5MZXZlbAcAAABQVkxFVkVMZ3bdAdBHIicuSQAA";

        private static readonly OpcClassicServer s_server = ParseServer("opcae://localhost/Vendor.OPCAEServer.1/");

        private static readonly OpcClassicServer s_legacyServer = ParseServer("opc.ae://localhost/Matrikon.OPC.Simulation.1");

        private static OpcClassicServer ParseServer(string uri)
        {
            Assert.Null(OpcClassicUri.TryParseServer(uri, "opcae", "opc.ae", out OpcClassicServer server));
            return server;
        }

        private static OpcAeForm Form(string json) => OpcClassicOps.ReadForm<OpcAeForm>(JObject.Parse(json));

        private static OpcAeSubscriptionConfig ResolveEvent(string json, OpcClassicServer server = null)
        {
            string problem = Form(json).ResolveEvent(server ?? s_server, out OpcAeSubscriptionConfig config);
            Assert.True(problem == null, problem);
            return config;
        }

        [Fact]
        public void An_event_form_describes_a_filtered_subscription()
        {
            OpcAeSubscriptionConfig config = ResolveEvent(
                """
                {
                  "href": "./", "op": ["subscribeevent", "unsubscribeevent"],
                  "opcaev:eventTypes": ["condition"], "opcaev:categories": [1, 2],
                  "opcaev:lowSeverity": 500, "opcaev:highSeverity": 1000,
                  "opcaev:areas": ["Plant1/Area2"], "opcaev:bufferTime": 500, "opcaev:maxSize": 100,
                  "opcaev:keepAlive": 10000, "opcaev:refresh": true, "opcaev:timeout": 3000,
                  "opcaev:returnedAttributes": [{ "opcaev:category": 1, "opcaev:attributeIds": [2, 5] }]
                }
                """);

            Assert.Equal(OpcAeMapping.ConditionEvent, config.EventTypes);
            Assert.Equal(new[] { 1, 2 }, config.Categories);
            Assert.Equal(500, config.LowSeverity);
            Assert.Equal(1000, config.HighSeverity);
            Assert.Equal(new[] { "Plant1/Area2" }, config.Areas);
            Assert.Empty(config.Sources);
            Assert.Equal(500u, config.BufferTime);
            Assert.Equal(100u, config.MaxSize);
            Assert.Equal(10000u, config.KeepAlive);
            Assert.True(config.Refresh);
            Assert.Equal(3000u, config.Timeout);
            Assert.Equal(new[] { 2, 5 }, config.ReturnedAttributes[1]);
            Assert.Equal(1 | 2 | 4 | 8, config.RequiredFilters());
        }

        [Fact]
        public void An_event_form_without_terms_subscribes_to_everything_without_filters()
        {
            OpcAeSubscriptionConfig config = ResolveEvent("""{ "href": "./" }""");

            Assert.Equal(7, config.EventTypes);
            Assert.Equal(1, config.LowSeverity);
            Assert.Equal(1000, config.HighSeverity);
            Assert.Equal(0u, config.BufferTime);
            Assert.Equal(0u, config.MaxSize);
            Assert.Null(config.KeepAlive);
            Assert.False(config.Refresh);
            Assert.Equal(0, config.RequiredFilters());
        }

        [Fact]
        public void An_event_form_whose_target_names_a_source_filters_by_that_source()
        {
            OpcAeSubscriptionConfig config = ResolveEvent("""{ "href": "Plant1.Tank3%2FLevel" }""");

            Assert.Equal(new[] { "Plant1.Tank3/Level" }, config.Sources);
            Assert.Equal(16, config.RequiredFilters());
        }

        [Theory]
        [InlineData("""{ "op": "subscribeevent" }""", "href is required")]
        [InlineData("""{ "href": "./", "op": "readproperty" }""", "no mapping for readproperty on an event")]
        [InlineData("""{ "href": "./", "opcaev:eventTypes": ["alarm"] }""", "use simple, tracking and condition")]
        [InlineData("""{ "href": "./", "opcaev:eventTypes": [] }""", "must not be empty")]
        [InlineData("""{ "href": "./", "opcaev:lowSeverity": 0 }""", "from 1 to 1000")]
        [InlineData("""{ "href": "./", "opcaev:highSeverity": 1001 }""", "from 1 to 1000")]
        [InlineData("""{ "href": "./", "opcaev:lowSeverity": 800, "opcaev:highSeverity": 200 }""", "must not be higher")]
        [InlineData("""{ "href": "Tank3", "opcaev:sources": ["Tank4"] }""", "must not carry opcaev:sources")]
        [InlineData("""{ "href": "./", "opcaev:returnedAttributes": [{ "opcaev:category": 1 }] }""", "needs opcaev:category and opcaev:attributeIds")]
        [InlineData("""{ "href": "./", "opcaev:returnedAttributes": [{ "opcaev:category": 1, "opcaev:attributeIds": [2] }, { "opcaev:category": 1, "opcaev:attributeIds": [3] }] }""", "more than once")]
        public void An_event_form_that_breaks_a_rule_of_the_binding_is_rejected(string json, string reason)
        {
            string problem = Form(json).ResolveEvent(s_server, out OpcAeSubscriptionConfig config);

            Assert.Null(config);
            Assert.NotNull(problem);
            Assert.Contains(reason, problem, StringComparison.Ordinal);
        }

        [Fact]
        public void The_legacy_form_of_the_old_sample_keeps_its_subscription()
        {
            OpcAeSubscriptionConfig config = ResolveEvent(
                """
                {
                  "href": "opc.ae://localhost/Matrikon.OPC.Simulation.1",
                  "categories": [], "areas": [], "sources": [], "eventTypes": 7,
                  "lowSeverity": 1, "highSeverity": 1000, "bufferTime": 1000, "maxEvents": 1000,
                  "keepAlive": 0, "refreshOnConnect": true
                }
                """,
                s_legacyServer);

            Assert.Equal(7, config.EventTypes);
            Assert.Equal(1000u, config.BufferTime);
            Assert.Equal(1000u, config.MaxSize);
            Assert.Null(config.KeepAlive);
            Assert.True(config.Refresh);
            Assert.Equal(0, config.RequiredFilters());
        }

        [Fact]
        public void A_legacy_form_clamps_its_severities_and_masks_its_event_types()
        {
            OpcAeSubscriptionConfig config = ResolveEvent(
                """{ "href": "", "eventTypes": 12, "lowSeverity": 0, "highSeverity": 5000, "keepAlive": 2000 }""",
                s_legacyServer);

            Assert.Equal(OpcAeMapping.ConditionEvent, config.EventTypes);
            Assert.Equal(1, config.LowSeverity);
            Assert.Equal(1000, config.HighSeverity);
            Assert.Equal(2000u, config.KeepAlive);
            Assert.Equal(1, config.RequiredFilters());
        }

        [Fact]
        public void A_property_form_only_reads_the_server_status()
        {
            Property readOnly = new() { Type = TypeEnum.Object, ReadOnly = true };

            Assert.Null(Form("""{ "href": "./", "opcaev:timeout": 2000 }""").ResolveProperty(s_server, readOnly, out uint? timeout));
            Assert.Equal(2000u, timeout);

            Assert.Contains("source name", Form("""{ "href": "Tank3" }""").ResolveProperty(s_server, readOnly, out _), StringComparison.Ordinal);
            Assert.Contains("no mapping for writeproperty", Form("""{ "href": "./", "op": "writeproperty" }""").ResolveProperty(s_server, readOnly, out _), StringComparison.Ordinal);
            Assert.Contains("subscription terms", Form("""{ "href": "./", "opcaev:refresh": true }""").ResolveProperty(s_server, readOnly, out _), StringComparison.Ordinal);
            Assert.Contains("declare the property readOnly", Form("""{ "href": "./" }""").ResolveProperty(s_server, new Property { Type = TypeEnum.Object }, out _), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(OpcAeMapping.ConditionEvent, "Level", "PVLEVEL", "ExclusiveLevelAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "level", "SP_LEVEL", "ExclusiveLevelAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "Level", "HI", "NonExclusiveLevelAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "Level", "ROC", "LimitAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "Deviation", "DV_HI", "NonExclusiveDeviationAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "Discrete", "CFN", "OffNormalAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "Discrete", "TRIP", "TripAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "Discrete", "COS", "DiscreteAlarmType")]
        [InlineData(OpcAeMapping.ConditionEvent, "Vendor Alarms", "X", "AlarmConditionType")]
        [InlineData(OpcAeMapping.TrackingEvent, "Operator Process Change", null, "AuditEventType")]
        [InlineData(OpcAeMapping.SimpleEvent, "Device Failure", null, "DeviceFailureEventType")]
        [InlineData(OpcAeMapping.SimpleEvent, "System Message", null, "SystemEventType")]
        [InlineData(OpcAeMapping.SimpleEvent, "Batch Status", null, "BaseEventType")]
        public void The_event_type_follows_the_event_type_category_and_condition(int eventType, string category, string condition, string expected)
        {
            Assert.Equal(expected, OpcAeMapping.SelectEventType(eventType, category, condition));
        }

        [Theory]
        [InlineData("HI_HI", "PVLEVEL", "HighHigh")]
        [InlineData("HI", "PVLEVEL", "High")]
        [InlineData("DV_LO", "DVLEVEL", "Low")]
        [InlineData(null, "LOLO", "LowLow")]
        [InlineData("ROC", "PVLEVEL", null)]
        public void The_limit_follows_the_subcondition_or_else_the_condition(string subCondition, string condition, string expected)
        {
            Assert.Equal(expected, OpcAeMapping.SelectLimit(subCondition, condition));
        }

        [Fact]
        public void The_EventId_of_the_spec_example_round_trips()
        {
            OpcAeEventKey key = new("Plant1.Tank3.Level", "PVLEVEL", new DateTime(2026, 11, 17, 7, 42, 10, 125, DateTimeKind.Utc), 18734);

            Assert.Equal(SpecEventId, Convert.ToBase64String(OpcAeMapping.EncodeEventId(key)));
            Assert.True(OpcAeMapping.TryDecodeEventId(Convert.FromBase64String(SpecEventId), out OpcAeEventKey decoded));
            Assert.Equal(key, decoded);
        }

        [Fact]
        public void An_EventId_the_driver_did_not_make_is_not_decoded()
        {
            Assert.False(OpcAeMapping.TryDecodeEventId(null, out _));
            Assert.False(OpcAeMapping.TryDecodeEventId(new byte[] { 1, 2, 3 }, out _));

            byte[] tooLong = Convert.FromBase64String(SpecEventId);
            Array.Resize(ref tooLong, tooLong.Length + 1);
            Assert.False(OpcAeMapping.TryDecodeEventId(tooLong, out _));
        }

        [Fact]
        public void An_active_level_condition_becomes_an_exclusive_level_alarm()
        {
            DateTime time = new(2026, 11, 17, 7, 42, 10, 125, DateTimeKind.Utc);
            OpcAeEventData data = new()
            {
                Source = "Plant1.Tank3.Level",
                Time = time,
                ActiveTime = time,
                Message = "Tank 3 level high",
                EventType = OpcAeMapping.ConditionEvent,
                Category = 1,
                Severity = 700,
                ConditionName = "PVLEVEL",
                SubConditionName = "HI",
                NewState = OpcAeMapping.ConditionEnabled | OpcAeMapping.ConditionActive,
                Quality = OpcClassicQuality.Good,
                AckRequired = true,
                Cookie = 18734,
                Attributes = new[]
                {
                    new KeyValuePair<string, object>("ACK COMMENT", "checked"),
                    new KeyValuePair<string, object>("Area", "Tanks"),
                    new KeyValuePair<string, object>("Severity", 1)
                }
            };

            AlarmEvent alarm = OpcAeMapping.ToAlarmEvent(data, "Level", "opcae://localhost/Vendor.OPCAEServer.1/", time.AddSeconds(1));

            Assert.Equal("ExclusiveLevelAlarmType", alarm.EventType);
            Assert.Equal(SpecEventId, Convert.ToBase64String(alarm.EventId));
            Assert.Equal("High", alarm.LimitState);
            Assert.True(alarm.Retain);
            Assert.Equal("Level", alarm.ConditionClassName);
            Assert.Equal("checked", alarm.Comment);
            Assert.Equal(StatusCodes.Good.Code, alarm.Quality);

            IReadOnlyDictionary<string, object> fields = alarm.Fields;
            Assert.Equal(SpecEventId, fields["EventId"]);
            Assert.Equal("2026-11-17T07:42:10.1250000Z", fields["Time"]);
            Assert.Equal("2026-11-17T07:42:11.1250000Z", fields["ReceiveTime"]);
            Assert.Equal(700, fields["Severity"]);
            Assert.Equal("checked", fields["Comment"]);
            Assert.Equal("High", ((Dictionary<string, object>)fields["LimitState"])["CurrentState"]);
            Dictionary<string, object> active = (Dictionary<string, object>)fields["ActiveState"];
            Assert.True(Assert.IsType<bool>(active["Id"]));
            Assert.Equal("HI", active["EffectiveDisplayName"]);
            Assert.False(Assert.IsType<bool>(((Dictionary<string, object>)fields["AckedState"])["Id"]));
            Assert.Equal("Tanks", fields["Area"]);
            Assert.Equal(new[] { "Area" }, alarm.Attributes.Keys);
        }

        [Fact]
        public void A_deviation_condition_reports_the_state_of_every_limit()
        {
            OpcAeEventData data = new()
            {
                Source = "Plant1.Reactor.Temperature",
                Time = DateTime.UtcNow,
                EventType = OpcAeMapping.ConditionEvent,
                ConditionName = "DVLEVEL",
                SubConditionName = "DV_LO",
                NewState = OpcAeMapping.ConditionEnabled | OpcAeMapping.ConditionActive | OpcAeMapping.ConditionAcked,
                Quality = OpcClassicQuality.Good
            };

            AlarmEvent alarm = OpcAeMapping.ToAlarmEvent(data, "Deviation", "opcae://localhost/X/", DateTime.UtcNow);

            Assert.Equal("NonExclusiveDeviationAlarmType", alarm.EventType);
            Assert.True(Assert.IsType<bool>(((Dictionary<string, object>)alarm.Fields["LowState"])["Id"]));
            Assert.False(Assert.IsType<bool>(((Dictionary<string, object>)alarm.Fields["HighState"])["Id"]));
            Assert.True(alarm.Retain);
            Assert.Null(alarm.ActiveTime);
        }

        [Fact]
        public void A_tracking_event_becomes_an_audit_event()
        {
            DateTime time = new(2026, 11, 17, 7, 42, 10, DateTimeKind.Utc);
            OpcAeEventData data = new()
            {
                Source = "Plant1.Tank3.Setpoint",
                Time = time,
                Message = "Setpoint changed",
                EventType = OpcAeMapping.TrackingEvent,
                Severity = 200,
                ActorId = "operator1"
            };

            AlarmEvent alarm = OpcAeMapping.ToAlarmEvent(data, "Operator Process Change", "opcae://localhost/X/", time);

            Assert.Equal("AuditEventType", alarm.EventType);
            Assert.Null(alarm.ConditionClassName);
            Assert.Null(alarm.ConditionName);
            Assert.Null(alarm.Retain);
            Assert.True(alarm.Enabled);
            Assert.Equal("operator1", alarm.Fields["ClientUserId"]);
            Assert.Equal("opcae://localhost/X/", alarm.Fields["ServerId"]);
            Assert.True(Assert.IsType<bool>(alarm.Fields["Status"]));
            Assert.False(alarm.Fields.ContainsKey("ActiveState"));
        }

        [Fact]
        public void Acknowledge_and_enable_results_map_onto_status_codes()
        {
            Assert.Equal(StatusCodes.Good.Code, OpcAeMapping.AcknowledgeResult("S_OK", true));
            Assert.Equal(StatusCodes.BadConditionBranchAlreadyAcked.Code, OpcAeMapping.AcknowledgeResult("S_ALREADYACKED", true));
            Assert.Equal(StatusCodes.BadEventIdUnknown.Code, OpcAeMapping.AcknowledgeResult("E_INVALIDTIME", false));
            Assert.Equal(StatusCodes.BadUnexpectedError.Code, OpcAeMapping.AcknowledgeResult("E_FAIL", false));
            Assert.Equal(StatusCodes.BadNodeIdUnknown.Code, OpcAeMapping.EnableResult("E_INVALIDARG", false));
            Assert.Equal(StatusCodes.Good.Code, OpcAeMapping.EnableResult("S_OK", true));
        }
    }
}
