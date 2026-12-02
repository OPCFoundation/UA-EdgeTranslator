namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Text;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The BACnet driver as an implementation of the W3C WoT BACnet protocol binding: the bacnet URI scheme, the Forms
    /// of properties, events and actions, the data types and value maps, and the encodings of the event services.
    /// </summary>
    public class BACnetBindingTests
    {
        private const string Base = "bacnet://10.0.0.5/1005";

        private const string RealType = """{"@type":"bacv:Real"}""";

        private const string BinaryType = """{"@type":"bacv:Enumerated","bacv:hasValueMap":[{"bacv:hasProtocolVal":0,"bacv:hasLogicalVal":false},{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":true}]}""";

        [Theory]
        [InlineData("bacnet://10.0.0.5/1005", "10.0.0.5", 47808, 1005u)]
        [InlineData("bacnet://10.0.0.5:47809/7", "10.0.0.5", 47809, 7u)]
        [InlineData("bacnet://controller.local/4194302", "controller.local", 47808, 4194302u)]
        public void The_base_names_the_address_and_device_instance(string uri, string host, int port, uint device)
        {
            Assert.Null(BACnetUri.TryParseBase(uri, out string parsedHost, out int parsedPort, out uint parsedDevice));
            Assert.Equal(host, parsedHost);
            Assert.Equal(port, parsedPort);
            Assert.Equal(device, parsedDevice);
        }

        [Theory]
        [InlineData("bacnet://10.0.0.5")]
        [InlineData("bacnet://10.0.0.5/4194303")]
        [InlineData("bacnet://10.0.0.5/01")]
        [InlineData("modbus+tcp://10.0.0.5/1005")]
        [InlineData("")]
        public void A_base_without_a_valid_device_instance_is_rejected(string uri)
        {
            Assert.NotNull(BACnetUri.TryParseBase(uri, out _, out _, out _));
        }

        [Fact]
        public void A_relative_href_addresses_an_object_property_of_the_thing()
        {
            Assert.Null(BACnetUri.TryParseHref("./2,5/85", out BACnetHref href));
            Assert.Null(href.Device);
            Assert.Equal(2u, href.ObjectType);
            Assert.Equal(5u, href.Instance);
            Assert.Equal(85u, href.PropertyId);
            Assert.Null(href.ArrayIndex);
            Assert.False(href.PropertyOmitted);
        }

        [Fact]
        public void An_href_may_name_object_types_and_properties_and_an_array_index()
        {
            Assert.Null(BACnetUri.TryParseHref("bacnet://.this/analog-value,5/priority-array/3", out BACnetHref href));
            Assert.Null(href.Device);
            Assert.Equal(2u, href.ObjectType);
            Assert.Equal(5u, href.Instance);
            Assert.Equal(87u, href.PropertyId);
            Assert.Equal(3u, href.ArrayIndex);
        }

        [Fact]
        public void An_href_without_a_property_addresses_the_present_value()
        {
            Assert.Null(BACnetUri.TryParseHref("bacnet://1005/1,85", out BACnetHref href));
            Assert.Equal(1005u, href.Device);
            Assert.Equal(1u, href.ObjectType);
            Assert.Equal(85u, href.Instance);
            Assert.True(href.PropertyOmitted);
            Assert.Equal(BACnetUri.PresentValue, href.PropertyId);
        }

        [Theory]
        [InlineData("./10,1", "Stream Access")]
        [InlineData("./2,1/85?foo=1", "foo")]
        [InlineData("./2,1/85?commandPriority=8&commandPriority=9", "more than once")]
        [InlineData("./1024,1/85", "object type")]
        [InlineData("./2,4194304/85", "instance")]
        [InlineData("./2/85", "object-type,instance")]
        [InlineData("http://10.0.0.5/2,1/85", "bacnet scheme")]
        [InlineData("./{x},1/85", "path")]
        public void An_href_that_breaks_the_uri_scheme_is_rejected(string href, string problem)
        {
            Assert.Contains(problem, BACnetUri.TryParseHref(href, out _), StringComparison.Ordinal);
        }

        [Fact]
        public void Query_parameters_may_be_uri_variables()
        {
            Assert.Null(BACnetUri.TryParseHref("./2,1/85{?commandPriority}", out BACnetHref template));
            Assert.Equal("commandPriority", template.Parameters[BACnetUri.CommandPriority].Variable);

            Assert.Null(BACnetUri.TryParseHref("./2,1/85?commandPriority={prio}&relinquish=true", out BACnetHref query));
            Assert.Equal("prio", query.Parameters[BACnetUri.CommandPriority].Variable);
            Assert.Equal("true", query.Parameters[BACnetUri.Relinquish].Literal);
        }

        [Fact]
        public void The_forms_of_a_property_merge_into_read_write_and_observe()
        {
            ThingDescription td = Td(Property("setpoint", "number", false,
                Form("./2,1/85", "ReadProperty", RealType, "readproperty"),
                Form("./2,1/85?commandPriority=8", "WriteProperty", RealType, "writeproperty"),
                Form("./2,1/85?covIncrement=0.5", "SubscribeCOV", RealType, "observeproperty", "unobserveproperty")));

            AssetTag tag = CreateTag(td, "setpoint");
            BACnetTagConfig config = BACnetTagConfig.FromJson(tag.Address);

            Assert.Equal(nameof(BACnetTypeKind.Real), tag.Type);
            Assert.Equal("ReadProperty", config.Read.Service);
            Assert.Equal(2u, config.Read.ObjectType);
            Assert.Equal(1u, config.Read.Instance);
            Assert.Equal(85u, config.Read.PropertyId);
            Assert.Equal("WriteProperty", config.Write.Service);
            Assert.Equal(8, config.Write.Priority);
            Assert.False(config.Write.Relinquish);
            Assert.Equal("SubscribeCOV", config.Observe.Service);
            Assert.Equal(0.5f, config.Observe.CovIncrement);
            Assert.True(config.Observe.UsesCovProperty);
            Assert.Null(config.Read.Priority);
        }

        [Fact]
        public void Forms_without_op_default_to_read_and_write_unless_the_property_is_read_only()
        {
            ThingDescription td = Td(
                Property("setpoint", "number", false, Form("./2,1/85", null, RealType)) + "," +
                Property("temperature", "number", true, Form("./0,1/85", null, RealType)));

            BACnetTagConfig setpoint = BACnetTagConfig.FromJson(CreateTag(td, "setpoint").Address);
            BACnetTagConfig temperature = BACnetTagConfig.FromJson(CreateTag(td, "temperature").Address);

            Assert.NotNull(setpoint.Read);
            Assert.NotNull(setpoint.Write);
            Assert.NotNull(temperature.Read);
            Assert.Null(temperature.Write);
        }

        [Fact]
        public void A_uri_variable_takes_the_default_of_its_definition()
        {
            ThingDescription td = Td("""
                "setpoint": {"type":"number","uriVariables":{"prio":{"type":"integer","minimum":1,"maximum":16,"default":10}},
                  "forms":[{"href":"./2,1/85?commandPriority={prio}","op":"writeproperty","bacv:usesService":"WriteProperty"}]}
                """);

            Assert.Equal(10, BACnetTagConfig.FromJson(CreateTag(td, "setpoint").Address).Write.Priority);
        }

        [Fact]
        public void A_uri_variable_without_a_default_uses_the_protocol_default()
        {
            ThingDescription td = Td("""
                "setpoint": {"type":"number","uriVariables":{"commandPriority":{"type":"integer"}},
                  "forms":[{"href":"./2,1/85{?commandPriority}","op":"writeproperty"}]}
                """);

            Assert.Null(BACnetTagConfig.FromJson(CreateTag(td, "setpoint").Address).Write.Priority);
        }

        [Theory]
        [InlineData("""{"href":"./2,1/85?commandPriority=6","op":"writeproperty"}""", "reserved")]
        [InlineData("""{"href":"./2,1/85?commandPriority=17","op":"writeproperty"}""", "1 to 16")]
        [InlineData("""{"href":"./2,1/85?commandPriority=8","op":"readproperty"}""", "applies only to writeproperty")]
        [InlineData("""{"href":"./2,1/85?covIncrement=1","op":"readproperty"}""", "applies only to observeproperty")]
        [InlineData("""{"href":"./2,1/85?covIncrement=-1","op":"observeproperty"}""", "at least 0")]
        [InlineData("""{"href":"./2,1/85?relinquish=maybe","op":"writeproperty"}""", "not a boolean")]
        [InlineData("""{"href":"./2,1/85","op":"writeproperty","bacv:usesService":"ReadProperty"}""", "cannot do")]
        [InlineData("""{"href":"./2,1/85","op":"readproperty","bacv:usesService":"ReadPropertyMultiple"}""", "usesService")]
        [InlineData("""{"href":"./2,1/85","op":"invokeaction"}""", "property operations")]
        [InlineData("""{"href":"./2,1/85","contentType":"application/json"}""", "contentType")]
        [InlineData("""{"href":"./2,1/85","bacv:hasDataType":{"@type":"bacv:Float"}}""", "hasDataType")]
        [InlineData("""{"href":"bacnet://99/2,1/85"}""", "device 99")]
        [InlineData("""{"href":"./2,1/85{?prio}","op":"writeproperty"}""", "prio")]
        public void A_form_that_breaks_the_binding_is_rejected(string form, string problem)
        {
            ThingDescription td = Td($$""" "setpoint": {"type":"number","forms":[{{form}}]}""");

            ArgumentException ex = Assert.Throws<ArgumentException>(() => CreateTag(td, "setpoint"));
            Assert.Contains(problem, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_thing_with_a_base_of_another_scheme_is_rejected()
        {
            ThingDescription td = Td(Property("setpoint", "number", false, Form("./2,1/85", null, null)), baseUri: "http://10.0.0.5/1005");

            await Assert.ThrowsAsync<ArgumentException>(() => new BACNetProtocolDriver().CreateAndConnectAssetAsync(td));
            Assert.Throws<ArgumentException>(() => CreateTag(td, "setpoint"));
        }

        [Fact]
        public async Task An_event_form_must_address_a_recipient_list()
        {
            ThingDescription td = Td(string.Empty, extra: """
                ,"events":{"alarm":{"forms":[{"href":"./2,3/85","op":"subscribeevent","bacv:usesService":"AddListElement"}]}}
                """);

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => new BACNetProtocolDriver().CreateAndConnectAssetAsync(td));
            Assert.Contains("recipient-list", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void Event_forms_name_the_notification_classes_and_action_forms_the_alarm_services()
        {
            ThingDescription td = Td(string.Empty, extra: """
                ,"events":{
                  "alarms":{"forms":[
                    {"href":"./15,3/102","op":"subscribeevent","bacv:usesService":"AddListElement"},
                    {"href":"./notification-class,3/recipient-list","op":"unsubscribeevent","bacv:usesService":"RemoveListElement"}]},
                  "faults":{"forms":[{"href":"bacnet://1005/15,4"}]}},
                "actions":{
                  "GetCurrentEvents":{"forms":[{"href":"./8,1005","op":"invokeaction","bacv:usesService":"GetEventInfo"}]},
                  "AcknowledgeEvent":{"forms":[{"href":"./device,1005","bacv:usesService":"AcknowledgeAlarm"}]}}
                """);

            Assert.Null(BACnetForm.TryResolveEvents(td, 1005, out List<uint> classes));
            Assert.Equal([3u, 4u], classes);
            Assert.Null(BACnetForm.TryResolveActions(td, 1005, out Dictionary<string, string> actions));
            Assert.Equal("GetEventInfo", actions["GetCurrentEvents"]);
            Assert.Equal("AcknowledgeAlarm", actions["AcknowledgeEvent"]);
        }

        [Theory]
        [InlineData("""{"href":"./8,1005/76","bacv:usesService":"GetEventInfo"}""", "Device object")]
        [InlineData("""{"href":"./8,1005"}""", "GetEventInfo or AcknowledgeAlarm")]
        [InlineData("""{"href":"./8,1005","op":"readproperty","bacv:usesService":"GetEventInfo"}""", "invokeaction")]
        public void An_action_form_that_breaks_the_binding_is_rejected(string form, string problem)
        {
            ThingDescription td = Td(string.Empty, extra: ""","actions":{"act":{"forms":[""" + form + "]}}");

            Assert.Contains(problem, BACnetForm.TryResolveActions(td, 1005, out _), StringComparison.Ordinal);
        }

        [Fact]
        public void A_real_value_round_trips_through_the_codec()
        {
            BACnetDataType type = DataType(RealType);

            byte[] encoded = BACnetCodec.Encode(21.5, type, 1005);

            Assert.Equal([0x44, 0x41, 0xAC, 0x00, 0x00], encoded);
            Assert.Equal(21.5, Convert.ToDouble(BACnetCodec.Decode(encoded, type, 1005), System.Globalization.CultureInfo.InvariantCulture));
        }

        [Fact]
        public void A_value_map_maps_protocol_values_to_logical_values()
        {
            BACnetDataType type = DataType(BinaryType);

            Assert.Equal([0x91, 0x01], BACnetCodec.Encode(true, type, 1005));
            Assert.Equal([0x91, 0x00], BACnetCodec.Encode(false, type, 1005));
            Assert.Equal(true, BACnetCodec.Decode([0x91, 0x01], type, 1005));
            Assert.Equal(false, BACnetCodec.Decode([0x91, 0x00], type, 1005));
        }

        [Fact]
        public void Without_a_data_type_the_application_tag_decides()
        {
            Assert.Equal(21.5f, BACnetCodec.Decode([0x44, 0x41, 0xAC, 0x00, 0x00], null, 1005));
            Assert.Equal("Fan", BACnetCodec.Decode([0x74, 0x00, (byte)'F', (byte)'a', (byte)'n'], null, 1005));
            Assert.Equal(-60L, Convert.ToInt64(BACnetCodec.ToHost(BACnetCodec.Decode([0x31, 0xC4], null, 1005), false), System.Globalization.CultureInfo.InvariantCulture));
        }

        [Theory]
        [InlineData(0u, 1000)]
        [InlineData(255u, 1)]
        [InlineData(100u, 608)]
        public void The_priority_of_an_event_is_its_severity(uint priority, int severity)
        {
            Assert.Equal(severity, BACnetEvents.Severity(priority));
        }

        [Fact]
        public void The_status_flags_give_the_quality()
        {
            Assert.Equal(StatusCodes.Good.Code, BACNetAsset.QualityOf([false, false, false, false]));
            Assert.Equal(StatusCodes.Good.Code, BACNetAsset.QualityOf([true, false, false, false]));
            Assert.Equal(StatusCodes.BadDeviceFailure.Code, BACNetAsset.QualityOf([true, true, true, true]));
            Assert.Equal(StatusCodes.UncertainSubstituteValue.Code, BACNetAsset.QualityOf([false, false, true, true]));
            Assert.Equal(StatusCodes.GoodLocalOverride.Code, BACNetAsset.QualityOf([false, false, true, false]));
            Assert.Equal(StatusCodes.Good.Code, BACNetAsset.QualityOf(null));
        }

        [Fact]
        public void The_event_id_holds_what_acknowledge_alarm_needs()
        {
            TimeSpan offset = TimeSpan.FromHours(1);
            BACnetTimeStamp stamp = BACnetTimeStamp.FromTime(new DateTimeOffset(2024, 5, 1, 9, 0, 0, TimeSpan.Zero), offset);
            BACnetEventRecord record = new()
            {
                Source = "bacnet://1005/0,1",
                ObjectType = 0,
                Instance = 1,
                State = BACnetEvents.HighLimit,
                TimeStamp = stamp,
                Priority = 100,
                AckRequired = true
            };

            Assert.True(BACnetEvents.TryParseEventId(record.EventId(), offset, out string source, out uint state, out BACnetTimeStamp parsed));
            Assert.Equal("bacnet://1005/0,1", source);
            Assert.Equal(BACnetEvents.HighLimit, state);
            Assert.Equal(stamp.Raw, parsed.Raw);
            Assert.Equal(new DateTimeOffset(2024, 5, 1, 9, 0, 0, TimeSpan.Zero), parsed.Time);
            Assert.Equal("2024-05-01T10:00:00+01:00", parsed.Text);

            AlarmEvent alarm = record.ToAlarmEvent();
            Assert.Equal("High", alarm.LimitState);
            Assert.Equal(608, alarm.Severity);
            Assert.True(alarm.Active);
            Assert.False(alarm.Acknowledged);
            Assert.False(BACnetEvents.TryParseEventId(Encoding.UTF8.GetBytes("not an event"), offset, out _, out _, out _));
        }

        [Fact]
        public void The_recipient_list_entries_of_the_translator_are_recognised_on_any_port()
        {
            byte[] earlier = BACnetEvents.EncodeDestination(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 50000));
            byte[] other = BACnetEvents.EncodeDestination(new IPEndPoint(IPAddress.Parse("10.0.0.2"), 47808));

            List<byte[]> destinations = BACnetEvents.SplitRecipientList([.. earlier, .. other]);

            Assert.Equal(2, destinations.Count);
            Assert.Equal(earlier, destinations[0]);
            Assert.Equal(other, destinations[1]);
            Assert.True(BACnetEvents.IsTranslatorDestination(destinations[0], new IPEndPoint(IPAddress.Parse("10.0.0.1"), 60000)));
            Assert.False(BACnetEvents.IsTranslatorDestination(destinations[1], new IPEndPoint(IPAddress.Parse("10.0.0.1"), 60000)));
            Assert.Equal([10, 0, 0, 1, 0xC3, 0x50], BACnetEvents.MacOf(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 50000)));
        }

        [Fact]
        public void The_driver_identifies_the_binding()
        {
            BACNetProtocolDriver driver = new();

            Assert.Equal("bacnet", driver.Scheme);
            Assert.Equal(BACNetProtocolDriver.BindingUri, driver.WoTBindingUri);
        }

        [Fact]
        public void The_forms_of_the_sample_thing_description_are_valid()
        {
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(File.ReadAllText(FindRepositoryFile(Path.Combine("Samples", "BACNet.td.jsonld"))));
            BACNetProtocolDriver driver = new();

            Assert.Null(BACnetUri.TryParseBase(td.Base, out _, out _, out uint device));
            Assert.Equal(1005u, device);

            Dictionary<string, (string Type, BACnetTagConfig Config)> tags = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value.Forms)
                {
                    AssetTag tag = driver.CreateTag(td, form, td.Name, 1, property.Key, null, null);
                    BACnetTagConfig config = BACnetTagConfig.FromJson(tag.Address);
                    Assert.NotNull(config.Read);
                    tags.TryAdd(property.Key, (tag.Type, config));
                }
            }

            // the setpoint is commanded at the default of its URI variables, priority 16 without relinquishing
            (string type, BACnetTagConfig setpoint) = tags["temperature_setpoint"];
            Assert.Equal(nameof(BACnetTypeKind.Real), type);
            Assert.Equal((1u, 85u, 85u), (setpoint.Read.ObjectType, setpoint.Read.Instance, setpoint.Read.PropertyId));
            Assert.Equal(BACnetOps.WritePropertyService, setpoint.Write.Service);
            Assert.Equal(16, setpoint.Write.Priority);
            Assert.False(setpoint.Write.Relinquish);
            Assert.Null(setpoint.Observe.CovIncrement);

            // the temperature is observed with SubscribeCOVProperty and the default COV increment
            (type, BACnetTagConfig temperature) = tags["temperature"];
            Assert.Equal(nameof(BACnetTypeKind.Real), type);
            Assert.Null(temperature.Write);
            Assert.Equal(0.1f, temperature.Observe.CovIncrement);

            // object types and properties may be named by their BACnet identifiers
            (type, BACnetTagConfig outOfService) = tags["temperature_out_of_service"];
            Assert.Equal(nameof(BACnetTypeKind.Boolean), type);
            Assert.Equal((0u, 85u, 81u), (outOfService.Write.ObjectType, outOfService.Write.Instance, outOfService.Write.PropertyId));
            Assert.Null(outOfService.Observe);

            (type, BACnetTagConfig deviceName) = tags["device_name"];
            Assert.Equal(nameof(BACnetTypeKind.String), type);
            Assert.Equal((8u, 1005u, 77u), (deviceName.Read.ObjectType, deviceName.Read.Instance, deviceName.Read.PropertyId));
            Assert.Null(deviceName.Write);

            Assert.Null(BACnetForm.TryResolveEvents(td, device, out List<uint> classes));
            Assert.Equal([1u], classes);
            Assert.Null(BACnetForm.TryResolveActions(td, device, out Dictionary<string, string> actions));
            Assert.Equal(BACnetOps.GetEventInfoService, actions[BACNetProtocolDriver.GetCurrentEventsAction]);
            Assert.Equal(BACnetOps.AcknowledgeAlarmService, actions[BACNetProtocolDriver.AcknowledgeEventAction]);
        }

        internal static ThingDescription Td(string properties, string baseUri = Base, string extra = "") =>
            JsonConvert.DeserializeObject<ThingDescription>(
                $$"""{"@context":["https://www.w3.org/2022/wot/td/v1.1",{"bacv":"https://example.org/bacnet"}],"title":"device","name":"device","base":"{{baseUri}}","properties":{{{properties}}}{{extra}}}""");

        internal static string Property(string name, string type, bool readOnly, params string[] forms) =>
            $$""" "{{name}}": {"type":"{{type}}","readOnly":{{(readOnly ? "true" : "false")}},"forms":[{{string.Join(",", forms)}}]}""";

        internal static string Form(string href, string service, string dataType, params string[] ops)
        {
            JObject form = new() { ["href"] = href };
            if (ops.Length > 0)
            {
                form["op"] = ops.Length == 1 ? new JValue(ops[0]) : new JArray(ops);
            }

            if (service != null)
            {
                form["bacv:usesService"] = service;
            }

            if (dataType != null)
            {
                form["bacv:hasDataType"] = JObject.Parse(dataType);
            }

            return form.ToString(Formatting.None);
        }

        internal static AssetTag CreateTag(ThingDescription td, string property, int form = 0) =>
            new BACNetProtocolDriver().CreateTag(td, td.Properties[property].Forms[form], td.Name, 1, property, null, null);

        private static BACnetDataType DataType(string json)
        {
            Assert.Null(BACnetDataType.TryParse(JToken.Parse(json), out BACnetDataType type));
            return type;
        }

        private static string FindRepositoryFile(string relativePath)
        {
            for (DirectoryInfo dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException(relativePath);
        }
    }
}
