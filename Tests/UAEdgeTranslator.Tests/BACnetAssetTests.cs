namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;
    using static UAEdgeTranslator.Tests.BACnetBindingTests;

    /// <summary>
    /// The BACnet asset and the browsing of the driver against a BACnet/IP device on the loopback interface: the
    /// services ReadProperty, WriteProperty, SubscribeCOV, AddListElement, RemoveListElement, GetEventInformation and
    /// AcknowledgeAlarm, and the confirmed COV and event notifications of the device.
    /// </summary>
    public partial class BACnetAssetTests
    {
        private const uint Device = 1005;

        private const string RealType = """{"@type":"bacv:Real"}""";

        private const string BinaryType = """{"@type":"bacv:Enumerated","bacv:hasValueMap":[{"bacv:hasProtocolVal":0,"bacv:hasLogicalVal":false},{"bacv:hasProtocolVal":1,"bacv:hasLogicalVal":true}]}""";

        private const byte ReadPropertyService = 12;
        private const byte WritePropertyService = 15;
        private const byte SubscribeCovService = 5;
        private const byte SubscribeCovPropertyService = 28;
        private const byte AddListElementService = 8;
        private const byte RemoveListElementService = 9;
        private const byte GetEventInformationService = 29;
        private const byte AcknowledgeAlarmService = 0;
        private const byte CovNotificationService = 1;
        private const byte EventNotificationService = 2;

        /// <summary>2024-05-01, a Wednesday, 10:00 local time of the device.</summary>
        private static readonly byte[] s_eventDate = [124, 5, 1, 3];

        private static readonly byte[] s_eventTime = [10, 0, 0, 0];

        [Fact]
        public async Task Connecting_reads_the_time_zone_of_the_device()
        {
            using FakeBACnetDevice device = new();
            device.Set(8, Device, 119, w => w.Signed(-60));
            device.Set(8, Device, 24, w => w.Boolean(true));

            await using BACNetAsset asset = await ConnectAsync(device, string.Empty);

            Assert.True(asset.IsConnected);
            Assert.Equal(TimeSpan.FromHours(2), asset.LocalOffset);
            Assert.Equal($"bacnet://127.0.0.1:{device.Port}/{Device}", asset.GetRemoteEndpoint());
            Assert.Equal(IPAddress.Loopback, asset.LocalEndPoint.Address);
        }

        [Fact]
        public async Task A_device_without_a_utc_offset_is_taken_to_be_in_the_time_zone_of_the_translator()
        {
            using FakeBACnetDevice device = new();
            device.Remove(8, Device, 119);

            await using BACNetAsset asset = await ConnectAsync(device, string.Empty);

            Assert.True(asset.IsConnected);
            Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow), asset.LocalOffset);
        }

        [Fact]
        public async Task A_property_is_read_with_ReadProperty()
        {
            using FakeBACnetDevice device = new();
            device.Set(0, 1, 85, w => w.Real(21.5f));
            ThingDescription td = Td(device, Property("temperature", "number", true, Form("./0,1/85", "ReadProperty", RealType, "readproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);

            Assert.Equal(21.5f, await asset.ReadAsync(CreateTag(td, "temperature")));
            FakeRequest read = device.Requests.Last(r => r.Service == ReadPropertyService);
            BACnetReader reader = new(read.Body);
            Assert.Equal((0u, 1u), reader.ReadContextObjectId(0));
            Assert.Equal(85ul, reader.ReadContextUnsigned(1));
            Assert.True(reader.AtEnd);
        }

        [Fact]
        public async Task A_write_commands_the_priority_and_a_relinquish_writes_null()
        {
            using FakeBACnetDevice device = new();
            device.Set(2, 1, 85, w => w.Real(20f));
            ThingDescription td = Td(device,
                Property("setpoint", "number", false,
                    Form("./2,1/85", "ReadProperty", RealType, "readproperty"),
                    Form("./2,1/85?commandPriority=8", "WriteProperty", RealType, "writeproperty")) + "," +
                Property("setpointRelease", "number", false,
                    Form("./2,1/85?commandPriority=8&relinquish=true", "WriteProperty", RealType, "writeproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag setpoint = CreateTag(td, "setpoint");
            Assert.Equal(20f, await asset.ReadAsync(setpoint));

            await asset.WriteAsync(setpoint, 22.5);

            (uint Type, uint Instance, uint Property, ulong? Index, byte[] Value, ulong? Priority) write = DecodeWrite(device.Requests.Last(r => r.Service == WritePropertyService));
            Assert.Equal((2u, 1u, 85u), (write.Type, write.Instance, write.Property));
            Assert.Null(write.Index);
            Assert.Equal([0x44, 0x41, 0xB4, 0x00, 0x00], write.Value);
            Assert.Equal(8ul, write.Priority);
            Assert.Equal(22.5f, await asset.ReadAsync(setpoint));

            await asset.WriteAsync(CreateTag(td, "setpointRelease"), null);

            write = DecodeWrite(device.Requests.Last(r => r.Service == WritePropertyService));
            Assert.Equal([0x00], write.Value);
            Assert.Equal(8ul, write.Priority);
        }

        [Fact]
        public async Task A_write_without_a_data_type_uses_the_type_the_device_reports()
        {
            using FakeBACnetDevice device = new();
            device.Set(2, 1, 85, w => w.Real(20f));
            ThingDescription td = Td(device, Property("setpoint", "number", false, Form("./2,1/85", null, null)));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            await asset.WriteAsync(CreateTag(td, "setpoint"), 23);

            (_, _, _, _, byte[] value, ulong? priority) = DecodeWrite(device.Requests.Last(r => r.Service == WritePropertyService));
            Assert.Equal([0x44, 0x41, 0xB8, 0x00, 0x00], value);
            Assert.Null(priority);
        }

        [Fact]
        public async Task A_value_map_maps_a_binary_present_value_to_a_boolean()
        {
            using FakeBACnetDevice device = new();
            device.Set(5, 2, 85, w => w.Enumerated(1));
            ThingDescription td = Td(device, Property("fan", "boolean", false, Form("./5,2/85", null, BinaryType)));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag fan = CreateTag(td, "fan");
            Assert.Equal(true, await asset.ReadAsync(fan));

            await asset.WriteAsync(fan, false);

            Assert.Equal([0x91, 0x00], DecodeWrite(device.Requests.Last(r => r.Service == WritePropertyService)).Value);
            Assert.Equal(false, await asset.ReadAsync(fan));
        }

        [Fact]
        public async Task A_missing_object_is_reported_as_an_unknown_node()
        {
            using FakeBACnetDevice device = new();
            ThingDescription td = Td(device, Property("missing", "number", true, Form("./2,99/85", null, RealType)));

            await using BACNetAsset asset = await ConnectAsync(device, td);

            AssetValue value = Assert.IsType<AssetValue>(await asset.ReadAsync(CreateTag(td, "missing")));
            Assert.Null(value.Value);
            Assert.Equal(StatusCodes.BadNodeIdUnknown.Code, value.StatusCode);
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task An_observed_property_takes_its_value_and_quality_from_cov_notifications()
        {
            using FakeBACnetDevice device = new();
            device.Set(0, 1, 85, w => w.Real(21.5f));
            ThingDescription td = Td(device, Property("temperature", "number", true,
                Form("./0,1/85", "ReadProperty", RealType, "readproperty"),
                Form("./0,1/85", "SubscribeCOV", RealType, "observeproperty", "unobserveproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag tag = CreateTag(td, "temperature");

            // until the first notification, the value is polled
            Assert.Equal(21.5f, await asset.ReadAsync(tag));
            BACnetReader subscribe = new(device.Requests.Single(r => r.Service == SubscribeCovService).Body);
            uint processId = (uint)subscribe.ReadContextUnsigned(0);
            Assert.Equal((0u, 1u), subscribe.ReadContextObjectId(1));
            Assert.Equal([1], subscribe.ReadContext(2));
            Assert.Equal(300ul, subscribe.ReadContextUnsigned(3));
            Assert.True(subscribe.AtEnd);

            await device.SendConfirmedAsync(CovNotificationService, CovNotification(processId, 0, 1, w => w.Real(25.25f), [true, true, false, false]));

            AssetValue value = await PollAsync(asset, tag, v => v is AssetValue { Value: 25.25f });
            Assert.Equal(StatusCodes.BadDeviceFailure.Code, value.StatusCode);
            Assert.NotNull(value.SourceTimestamp);
            await device.WaitForAsync(r => r.IsSimpleAck && r.Service == CovNotificationService);
        }

        [Fact]
        public async Task A_cov_increment_subscribes_to_the_property_with_SubscribeCOVProperty()
        {
            using FakeBACnetDevice device = new();
            ThingDescription td = Td(device, Property("temperature", "number", true,
                Form("./0,2/85?covIncrement=0.5", "SubscribeCOV", RealType, "observeproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag tag = CreateTag(td, "temperature");

            AssetValue waiting = Assert.IsType<AssetValue>(await asset.ReadAsync(tag));
            Assert.Equal(StatusCodes.BadWaitingForInitialData.Code, waiting.StatusCode);
            BACnetReader subscribe = new(device.Requests.Single(r => r.Service == SubscribeCovPropertyService).Body);
            uint processId = (uint)subscribe.ReadContextUnsigned(0);
            Assert.Equal((0u, 2u), subscribe.ReadContextObjectId(1));
            subscribe.ReadContext(2);
            subscribe.ReadContext(3);
            subscribe.ExpectOpening(4);
            Assert.Equal(85ul, subscribe.ReadContextUnsigned(0));
            subscribe.ExpectClosing(4);
            Assert.Equal([0x3F, 0x00, 0x00, 0x00], subscribe.ReadContext(5));

            await device.SendConfirmedAsync(CovNotificationService, CovNotification(processId, 0, 2, w => w.Real(19f), [false, false, true, false]));

            AssetValue value = await PollAsync(asset, tag, v => v is AssetValue { Value: 19f });
            Assert.Equal(StatusCodes.GoodLocalOverride.Code, value.StatusCode);
        }

        [Fact]
        public async Task A_cov_notification_is_pushed_at_once_to_every_tag_that_reads_the_property()
        {
            using FakeBACnetDevice device = new();
            device.Set(0, 1, 85, w => w.Real(21.5f));
            ThingDescription td = Td(device, Property("temperature", "number", true,
                Form("./0,1/85", "ReadProperty", RealType, "readproperty"),
                Form("./0,1/85", "SubscribeCOV", RealType, "observeproperty", "unobserveproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag first = CreateTag(td, "temperature");
            AssetTag second = CreateTag(td, "temperature");
            Assert.Equal(21.5f, await asset.ReadAsync(first));
            Assert.Equal(21.5f, await asset.ReadAsync(second));
            uint processId = (uint)new BACnetReader(device.Requests.Single(r => r.Service == SubscribeCovService).Body).ReadContextUnsigned(0);

            ConcurrentDictionary<AssetTag, AssetValue> pushed = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
            TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
            asset.TagValueChanged += (sender, e) =>
            {
                pushed[e.Tag] = e.Value as AssetValue;
                if (pushed.Count == 2)
                {
                    both.TrySetResult();
                }
            };

            await device.SendConfirmedAsync(CovNotificationService, CovNotification(processId, 0, 1, w => w.Real(25.25f), [false, false, false, false]));

            // without polling: the host is told as soon as the notification arrives
            await both.Task.WaitAsync(TimeSpan.FromSeconds(5));
            foreach (AssetTag tag in new[] { first, second })
            {
                Assert.Equal(25.25f, pushed[tag].Value);
                Assert.Equal(StatusCodes.Good.Code, pushed[tag].StatusCode);
                Assert.NotNull(pushed[tag].SourceTimestamp);
            }
        }

        [Fact]
        public async Task The_event_services_join_the_recipient_list_and_report_and_acknowledge_alarms()
        {
            using FakeBACnetDevice device = new();
            byte[] stale = BACnetEvents.EncodeDestination(new IPEndPoint(IPAddress.Loopback, 1));
            byte[] foreign = BACnetEvents.EncodeDestination(new IPEndPoint(IPAddress.Parse("10.0.0.9"), 47808));
            device.Set(15, 7, 102, w => w.Raw([.. stale, .. foreign]));
            ThingDescription td = Td(device, string.Empty, """
                ,"events":{"alarms":{"forms":[
                  {"href":"./15,7/102","op":"subscribeevent","bacv:usesService":"AddListElement"},
                  {"href":"./15,7/102","op":"unsubscribeevent","bacv:usesService":"RemoveListElement"}]}},
                "actions":{
                  "GetCurrentEvents":{"input":{"type":"object","properties":{"lastReceivedSource":{"type":"string"}}},
                    "forms":[{"href":"./8,1005","op":"invokeaction","bacv:usesService":"GetEventInfo"}]},
                  "AcknowledgeEvent":{"input":{"type":"object","properties":{"source":{"type":"string"},"toState":{"type":"string"},"eventTime":{"type":"string"}}},
                    "forms":[{"href":"./8,1005","op":"invokeaction","bacv:usesService":"AcknowledgeAlarm"}]}}
                """);

            await using BACNetAsset asset = await ConnectAsync(device, td);
            BACNetConditionAsset conditions = Assert.IsType<BACNetConditionAsset>(asset);
            byte[] ours = BACnetEvents.EncodeDestination(asset.LocalEndPoint);
            TaskCompletionSource<AlarmEvent> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            conditions.AlarmReceived += (_, alarm) => received.TrySetResult(alarm);

            // subscribing replaces the entry of an earlier run and adds the translator
            conditions.StartEventSubscription();
            await device.WaitForAsync(r => r.Service == AddListElementService);
            Assert.Equal(stale, ListElements(device.Requests.Single(r => r.Service == RemoveListElementService)).Single());
            Assert.Equal(ours, ListElements(device.Requests.Single(r => r.Service == AddListElementService)).Single());
            Assert.Equal([foreign, ours], BACnetEvents.SplitRecipientList(device.Get(15, 7, 102)));

            // an alarm
            await device.SendConfirmedAsync(EventNotificationService, OutOfRangeNotification());
            AlarmEvent alarm = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("bacnet://1005/0,1", alarm.Source);
            Assert.Equal("bacnet://1005/0,1", alarm.ConditionKey);
            Assert.Equal("High temperature", alarm.Message);
            Assert.Equal(608, alarm.Severity);
            Assert.Equal("High", alarm.LimitState);
            Assert.True(alarm.Active);
            Assert.False(alarm.Acknowledged);
            Assert.Equal(new DateTime(2024, 5, 1, 9, 0, 0, DateTimeKind.Utc), alarm.Time);
            Assert.Equal("out-of-range", alarm.Attributes["EventType"]);
            IReadOnlyDictionary<string, object> values = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(alarm.Fields["values"]);
            Assert.Equal(31.5f, values["exceedingValue"]);
            Assert.Equal(30f, values["exceededLimit"]);

            // the condition is acknowledged with AcknowledgeAlarm
            Assert.Equal(StatusCodes.Good.Code, await conditions.AcknowledgeAsync(alarm.EventId, "checked", "operator"));
            BACnetReader ack = new(device.Requests.Last(r => r.Service == AcknowledgeAlarmService).Body);
            Assert.Equal((ulong)BACnetEvents.ProcessId, ack.ReadContextUnsigned(0));
            Assert.Equal((0u, 1u), ack.ReadContextObjectId(1));
            Assert.Equal(3ul, ack.ReadContextUnsigned(2));
            Assert.Equal(EventStamp(), Enclosed(ack, 3));
            Assert.Equal("operator: checked", BACnetCodec.DecodeCharacterString(ack.ReadContext(4)));

            // the action GetCurrentEvents is GetEventInformation
            device.GetEventInformationAck = EventSummary();
            AssetActionResult current = await asset.ExecuteActionAsync(Method("GetCurrentEvents"), []);
            Assert.True(current.IsSuccess, current.Status);
            Assert.Empty(device.Requests.Last(r => r.Service == GetEventInformationService).Body);
            JObject summary = Assert.IsType<JObject>(Assert.Single(JsonConvert.DeserializeObject<JArray>(
                            Assert.IsType<string>(current.Outputs[0]),
                            new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })));
            Assert.Equal("bacnet://1005/0,1", (string)summary["source"]);
            Assert.Equal("offnormal", (string)summary["toState"]);
            Assert.Equal("2024-05-01T10:00:00+01:00", (string)summary["time"]);
            Assert.Equal(100, (int)summary["prio"]);
            Assert.Equal(1, (int)summary["ackReq"]);
            Assert.Equal("High temperature", (string)summary["message"]);
            Assert.Equal(false, current.Outputs[1]);

            // the action AcknowledgeEvent is AcknowledgeAlarm, with the inputs as one JSON object
            AssetActionResult acknowledged = await asset.ExecuteActionAsync(
                Method("AcknowledgeEvent"),
                ["""{"source":"bacnet://1005/0,1","toState":"offnormal","eventTime":"2024-05-01T10:00:00+01:00"}"""]);
            Assert.True(acknowledged.IsSuccess, acknowledged.Status);
            ack = new BACnetReader(device.Requests.Last(r => r.Service == AcknowledgeAlarmService).Body);
            ack.ReadContextUnsigned(0);
            Assert.Equal((0u, 1u), ack.ReadContextObjectId(1));
            Assert.Equal(3ul, ack.ReadContextUnsigned(2));
            Assert.Equal(EventStamp(), Enclosed(ack, 3));
            Assert.Equal("UA Edge Translator", BACnetCodec.DecodeCharacterString(ack.ReadContext(4)));

            AssetActionResult unknown = await asset.ExecuteActionAsync(Method("AcknowledgeEvent"), ["bacnet://1005/0,1", "unknown", "now"]);
            Assert.False(unknown.IsSuccess);

            // unsubscribing removes the translator from the recipient-list
            conditions.StopEventSubscription();
            Assert.Equal(ours, ListElements(device.Requests.Last(r => r.Service == RemoveListElementService)).Single());
            Assert.Equal([foreign], BACnetEvents.SplitRecipientList(device.Get(15, 7, 102)));
        }

        [Fact]
        public async Task Browsing_describes_the_objects_notification_classes_and_alarm_services_of_the_device()
        {
            using FakeBACnetDevice device = new();
            SetUpBrowsing(device);

            ThingDescription td = await new BACNetProtocolDriver().BrowseAndGenerateTDAsync("room", $"bacnet://127.0.0.1:{device.Port}/{Device}");

            await AssertBrowsedAsync(device, td, observable: true);
        }

        [Fact]
        public async Task Browsing_reads_the_object_list_element_by_element_when_the_device_cannot_send_it_whole()
        {
            using FakeBACnetDevice device = new();
            SetUpBrowsing(device);
            device.Remove(8, Device, 97);

            // abort: segmentation not supported
            device.Override = request => request.Service == ReadPropertyService && IsWholeObjectList(request.Body) ? [0x71, request.InvokeId, 4] : null;

            ThingDescription td = await new BACNetProtocolDriver().BrowseAndGenerateTDAsync("room", $"bacnet://127.0.0.1:{device.Port}/{Device}");

            Assert.Contains(device.Requests, r => r.Service == ReadPropertyService && ReadIndex(r.Body) == 0);
            Assert.Contains(device.Requests, r => r.Service == ReadPropertyService && ReadIndex(r.Body) == 6);
            await AssertBrowsedAsync(device, td, observable: false);
        }

        private static void SetUpBrowsing(FakeBACnetDevice device)
        {
            bool[] services = new bool[40];
            services[0] = true; // acknowledgeAlarm
            services[5] = true; // subscribeCOV
            services[39] = true; // getEventInformation
            device.Set(8, Device, 97, w => w.BitString(services));
            device.Set(8, Device, 76, w =>
            {
                w.ObjectIdentifier(8, Device);
                w.ObjectIdentifier(0, 1);
                w.ObjectIdentifier(4, 3);
                w.ObjectIdentifier(19, 4);
                w.ObjectIdentifier(15, 7);
                w.ObjectIdentifier(17, 1);
            });
            device.Set(0, 1, 77, w => w.CharacterString("Temperature"));
            device.Set(4, 3, 77, w => w.CharacterString("Fan"));
            device.Set(19, 4, 77, w => w.CharacterString("Mode"));
            device.Set(15, 7, 77, w => w.CharacterString("Alarms"));
            device.Set(19, 4, 110, w =>
            {
                w.CharacterString("Off");
                w.CharacterString("Auto");
                w.CharacterString("On");
            });
            device.Set(0, 1, 85, w => w.Real(21.5f));
            device.Set(4, 3, 85, w => w.Enumerated(1));
            device.Set(19, 4, 85, w => w.Unsigned(2));
        }

        private static async Task AssertBrowsedAsync(FakeBACnetDevice device, ThingDescription td, bool observable)
        {
            Assert.Equal($"bacnet://127.0.0.1:{device.Port}/{Device}", td.Base);
            Assert.Equal(["Temperature", "Fan", "Mode"], td.Properties.Keys);
            Assert.True(td.Properties["Temperature"].ReadOnly);
            Assert.Equal(TypeEnum.Number, td.Properties["Temperature"].Type);
            Assert.Equal(observable ? 2 : 1, td.Properties["Temperature"].Forms.Length);
            Assert.False(td.Properties["Fan"].ReadOnly);
            Assert.Equal(TypeEnum.Boolean, td.Properties["Fan"].Type);
            Assert.Equal(observable ? 3 : 2, td.Properties["Fan"].Forms.Length);
            Assert.Equal(TypeEnum.String, td.Properties["Mode"].Type);
            Assert.Equal(observable, td.Properties["Mode"].Observable);
            Assert.Equal(["Alarms"], td.Events.Keys);
            Assert.Equal(["GetCurrentEvents", "AcknowledgeEvent"], td.Actions.Keys);
            Assert.Null(BACnetForm.TryResolveEvents(td, Device, out List<uint> classes));
            Assert.Equal([7u], classes);

            await using BACNetAsset asset = await ConnectAsync(device, td);
            Assert.IsType<BACNetConditionAsset>(asset);
            BACNetProtocolDriver driver = new();
            foreach ((string name, Property property) in td.Properties)
            {
                foreach (object form in property.Forms)
                {
                    driver.CreateTag(td, form, td.Name, 1, name, null, null);
                }
            }

            Assert.Equal(21.5f, await asset.ReadAsync(CreateTag(td, "Temperature")));
            Assert.Equal(true, await asset.ReadAsync(CreateTag(td, "Fan")));
            AssetTag mode = CreateTag(td, "Mode");
            Assert.Equal("Auto", await asset.ReadAsync(mode));

            await asset.WriteAsync(CreateTag(td, "Mode", 1), "On");
            Assert.Equal([0x21, 0x03], device.Get(19, 4, 85));
        }

        private static bool IsWholeObjectList(byte[] body)
        {
            BACnetReader reader = new(body);
            return reader.ReadContextObjectId(0).Type == 8 && reader.ReadContextUnsigned(1) == 76 && reader.AtEnd;
        }

        private static ulong? ReadIndex(byte[] body)
        {
            BACnetReader reader = new(body);
            reader.ReadContextObjectId(0);
            return reader.ReadContextUnsigned(1) == 76 && reader.IsContext(2) ? reader.ReadContextUnsigned(2) : null;
        }

        private static ThingDescription Td(FakeBACnetDevice device, string properties, string extra = "") =>
            BACnetBindingTests.Td(properties, $"bacnet://127.0.0.1:{device.Port}/{Device}", extra);

        private static async Task<BACNetAsset> ConnectAsync(FakeBACnetDevice device, string properties) =>
            await ConnectAsync(device, Td(device, properties));

        private static async Task<BACNetAsset> ConnectAsync(FakeBACnetDevice device, ThingDescription td)
        {
            AssetConnection connection = await new BACNetProtocolDriver().CreateAndConnectAssetAsync(td);
            BACNetAsset asset = Assert.IsAssignableFrom<BACNetAsset>(connection.Asset);
            Assert.True(asset.IsConnected, $"The asset did not connect to the device on port {device.Port}.");
            return asset;
        }

        private static async Task<AssetValue> PollAsync(BACNetAsset asset, AssetTag tag, Func<object, bool> done)
        {
            object last = null;
            for (int i = 0; i < 200; i++)
            {
                last = await asset.ReadAsync(tag);
                if (done(last))
                {
                    return (AssetValue)last;
                }

                await Task.Delay(25);
            }

            Assert.Fail($"The value is still {last}.");
            return null;
        }

        private static Opc.Ua.MethodState Method(string name) => new(null) { BrowseName = new QualifiedName(name) };

        private static (uint Type, uint Instance, uint Property, ulong? Index, byte[] Value, ulong? Priority) DecodeWrite(FakeRequest request)
        {
            BACnetReader reader = new(request.Body);
            (uint type, uint instance) = reader.ReadContextObjectId(0);
            uint property = (uint)reader.ReadContextUnsigned(1);
            ulong? index = reader.IsContext(2) ? reader.ReadContextUnsigned(2) : null;
            byte[] value = Enclosed(reader, 3);
            ulong? priority = reader.IsContext(4) ? reader.ReadContextUnsigned(4) : null;
            Assert.True(reader.AtEnd);
            return (type, instance, property, index, value, priority);
        }

        private static List<byte[]> ListElements(FakeRequest request)
        {
            BACnetReader reader = new(request.Body);
            reader.ReadContextObjectId(0);
            reader.ReadContextUnsigned(1);
            return BACnetEvents.SplitRecipientList(Enclosed(reader, 3));
        }

        internal static byte[] Enclosed(BACnetReader reader, int context)
        {
            reader.ExpectOpening(context);
            List<byte> data = new();
            while (!reader.IsClosing(context))
            {
                data.AddRange(reader.ReadRawElement());
            }

            reader.ExpectClosing(context);
            return data.ToArray();
        }

        private static byte[] CovNotification(uint processId, uint objectType, uint instance, Action<BACnetWriter> value, bool[] statusFlags)
        {
            BACnetWriter writer = new();
            writer.Unsigned(processId, 0);
            writer.ObjectIdentifier(8, Device, 1);
            writer.ObjectIdentifier(objectType, instance, 2);
            writer.Unsigned(250, 3);
            writer.Opening(4);
            writer.Unsigned(85, 0);
            writer.Opening(2);
            value(writer);
            writer.Closing(2);
            writer.Unsigned(111, 0);
            writer.Opening(2);
            writer.BitString(statusFlags);
            writer.Closing(2);
            writer.Closing(4);
            return writer.ToArray();
        }

        /// <summary>The BACnetTimeStamp of the events, a date-time.</summary>
        private static byte[] EventStamp()
        {
            BACnetWriter writer = new();
            writer.Opening(2);
            writer.Date(s_eventDate);
            writer.Time(s_eventTime);
            writer.Closing(2);
            return writer.ToArray();
        }

        /// <summary>An out-of-range alarm of analog-input 1: 31.5 exceeds the high limit 30, to-state high-limit.</summary>
        private static byte[] OutOfRangeNotification()
        {
            BACnetWriter writer = new();
            writer.Unsigned(BACnetEvents.ProcessId, 0);
            writer.ObjectIdentifier(8, Device, 1);
            writer.ObjectIdentifier(0, 1, 2);
            writer.Opening(3);
            writer.Raw(EventStamp());
            writer.Closing(3);
            writer.Unsigned(7, 4);
            writer.Unsigned(100, 5);
            writer.Enumerated(5, 6);
            writer.CharacterString("High temperature", 7);
            writer.Enumerated(0, 8);
            writer.Boolean(true, 9);
            writer.Enumerated(0, 10);
            writer.Enumerated(3, 11);
            writer.Opening(12);
            writer.Opening(5);
            writer.Real(31.5f, 0);
            writer.BitString([true, false, false, false], 1);
            writer.Real(0.5f, 2);
            writer.Real(30f, 3);
            writer.Closing(5);
            writer.Closing(12);
            return writer.ToArray();
        }

        /// <summary>The GetEventInformation-ACK of analog-input 1 in high-limit, the transition to offnormal not acknowledged.</summary>
        private static byte[] EventSummary()
        {
            BACnetWriter writer = new();
            writer.Opening(0);
            writer.ObjectIdentifier(0, 1, 0);
            writer.Enumerated(3, 1);
            writer.BitString([false, true, true], 2);
            writer.Opening(3);
            writer.Raw(EventStamp());
            writer.Unsigned(0, 1);
            writer.Unsigned(0, 1);
            writer.Closing(3);
            writer.Enumerated(0, 4);
            writer.BitString([true, true, true], 5);
            writer.Opening(6);
            writer.Unsigned(100);
            writer.Unsigned(50);
            writer.Unsigned(200);
            writer.Closing(6);
            writer.Closing(0);
            writer.Boolean(false, 1);
            return writer.ToArray();
        }

        internal sealed record FakeRequest(byte Service, byte InvokeId, byte[] Body, bool IsSimpleAck = false);

        /// <summary>
        /// A BACnet/IP device on the loopback interface: original-unicast-NPDU frames, the confirmed services the
        /// binding uses on a property table, and confirmed notifications to the last client.
        /// </summary>
        internal sealed class FakeBACnetDevice : IDisposable
        {
            private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));

            private readonly CancellationTokenSource _stop = new();

            private readonly object _lock = new();

            private readonly Dictionary<(uint Type, uint Instance, uint Property), byte[]> _properties = new();

            private readonly List<FakeRequest> _requests = new();

            private readonly Task _loop;

            private IPEndPoint _client;

            private byte _invokeId;

            public FakeBACnetDevice()
            {
                Set(8, Device, 119, w => w.Signed(-60));
                Set(8, Device, 24, w => w.Boolean(false));
                _loop = Task.Run(ReceiveAsync);
            }

            public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint).Port;

            /// <summary>The service data of the GetEventInformation-ACK.</summary>
            public byte[] GetEventInformationAck { get; set; }

            /// <summary>Answers a request with an APDU before the device does, or not with null.</summary>
            public Func<FakeRequest, byte[]> Override { get; set; }

            public IReadOnlyList<FakeRequest> Requests
            {
                get
                {
                    lock (_lock)
                    {
                        return _requests.ToList();
                    }
                }
            }

            public void Set(uint type, uint instance, uint property, Action<BACnetWriter> value)
            {
                BACnetWriter writer = new();
                value(writer);
                lock (_lock)
                {
                    _properties[(type, instance, property)] = writer.ToArray();
                }
            }

            public void Remove(uint type, uint instance, uint property)
            {
                lock (_lock)
                {
                    _properties.Remove((type, instance, property));
                }
            }

            public byte[] Get(uint type, uint instance, uint property)
            {
                lock (_lock)
                {
                    return _properties[(type, instance, property)];
                }
            }

            public async Task<FakeRequest> WaitForAsync(Func<FakeRequest, bool> match)
            {
                for (int i = 0; i < 400; i++)
                {
                    FakeRequest request = Requests.FirstOrDefault(match);
                    if (request != null)
                    {
                        return request;
                    }

                    await Task.Delay(25);
                }

                throw new TimeoutException("The device did not receive the expected request.");
            }

            /// <summary>Sends a confirmed request to the client, as notifications are sent.</summary>
            public Task SendConfirmedAsync(byte service, byte[] body)
            {
                IPEndPoint client;
                byte invokeId;
                lock (_lock)
                {
                    client = _client ?? throw new InvalidOperationException("No client has sent a request yet.");
                    invokeId = unchecked(++_invokeId);
                }

                return SendAsync([0x00, 0x05, invokeId, service, .. body], client, 0x04);
            }

            private async Task ReceiveAsync()
            {
                while (!_stop.IsCancellationRequested)
                {
                    UdpReceiveResult received;
                    try
                    {
                        received = await _udp.ReceiveAsync(_stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        // an ICMP port unreachable of a closed client
                        continue;
                    }

                    byte[] apdu = Apdu(received.Buffer);
                    if (apdu == null || apdu.Length < 3)
                    {
                        continue;
                    }

                    int type = apdu[0] >> 4;
                    if (type == 2)
                    {
                        lock (_lock)
                        {
                            _requests.Add(new FakeRequest(apdu[2], apdu[1], [], true));
                        }

                        continue;
                    }

                    if (type != 0 || apdu.Length < 4)
                    {
                        continue;
                    }

                    FakeRequest request = new(apdu[3], apdu[2], apdu[4..]);
                    lock (_lock)
                    {
                        _client = received.RemoteEndPoint;
                        _requests.Add(request);
                    }

                    byte[] reply = Override?.Invoke(request) ?? Answer(request);
                    await SendAsync(reply, received.RemoteEndPoint, 0x00);
                }
            }

            private static byte[] Apdu(byte[] frame)
            {
                if (frame.Length < 6 || frame[0] != 0x81 || frame[4] != 0x01)
                {
                    return null;
                }

                byte control = frame[5];
                int offset = 6;
                if ((control & 0x20) != 0)
                {
                    offset += 2;
                    offset += 1 + frame[offset];
                }

                if ((control & 0x08) != 0)
                {
                    offset += 2;
                    offset += 1 + frame[offset];
                }

                if ((control & 0x20) != 0)
                {
                    offset++;
                }

                return (control & 0x80) != 0 || offset >= frame.Length ? null : frame[offset..];
            }

            private byte[] Answer(FakeRequest request)
            {
                BACnetReader reader = new(request.Body);
                switch (request.Service)
                {
                    case ReadPropertyService:
                        {
                            (uint type, uint instance) = reader.ReadContextObjectId(0);
                            uint property = (uint)reader.ReadContextUnsigned(1);
                            ulong? index = reader.IsContext(2) ? reader.ReadContextUnsigned(2) : null;
                            byte[] value;
                            lock (_lock)
                            {
                                if (!_properties.TryGetValue((type, instance, property), out value))
                                {
                                    bool known = _properties.Keys.Any(key => key.Type == type && key.Instance == instance);
                                    return Error(request, known ? (byte)2 : (byte)1, known ? (byte)32 : (byte)31);
                                }
                            }

                            if (index is ulong element)
                            {
                                List<byte[]> elements = new();
                                BACnetReader items = new(value);
                                while (!items.AtEnd)
                                {
                                    elements.Add(items.ReadRawElement());
                                }

                                if (element > (ulong)elements.Count)
                                {
                                    return Error(request, 2, 42);
                                }

                                BACnetWriter count = new();
                                count.Unsigned((ulong)elements.Count);
                                value = element == 0 ? count.ToArray() : elements[(int)element - 1];
                            }

                            BACnetWriter ack = new();
                            ack.ObjectIdentifier(type, instance, 0);
                            ack.Unsigned(property, 1);
                            if (index.HasValue)
                            {
                                ack.Unsigned(index.Value, 2);
                            }

                            ack.Opening(3);
                            ack.Raw(value);
                            ack.Closing(3);
                            return [0x30, request.InvokeId, request.Service, .. ack.ToArray()];
                        }

                    case WritePropertyService:
                        {
                            (uint type, uint instance) = reader.ReadContextObjectId(0);
                            uint property = (uint)reader.ReadContextUnsigned(1);
                            if (reader.IsContext(2))
                            {
                                reader.ReadContext(2);
                            }

                            byte[] value = Enclosed(reader, 3);
                            if (value is not [0x00])
                            {
                                lock (_lock)
                                {
                                    _properties[(type, instance, property)] = value;
                                }
                            }

                            return SimpleAck(request);
                        }

                    case AddListElementService:
                    case RemoveListElementService:
                        {
                            (uint type, uint instance) = reader.ReadContextObjectId(0);
                            uint property = (uint)reader.ReadContextUnsigned(1);
                            List<byte[]> elements = BACnetEvents.SplitRecipientList(Enclosed(reader, 3));
                            lock (_lock)
                            {
                                List<byte[]> list = _properties.TryGetValue((type, instance, property), out byte[] current)
                                    ? BACnetEvents.SplitRecipientList(current)
                                    : new List<byte[]>();
                                if (request.Service == AddListElementService)
                                {
                                    list.AddRange(elements);
                                }
                                else
                                {
                                    list.RemoveAll(entry => elements.Any(element => element.AsSpan().SequenceEqual(entry)));
                                }

                                _properties[(type, instance, property)] = list.SelectMany(entry => entry).ToArray();
                            }

                            return SimpleAck(request);
                        }

                    case SubscribeCovService:
                    case SubscribeCovPropertyService:
                    case AcknowledgeAlarmService:
                        return SimpleAck(request);

                    case GetEventInformationService:
                        {
                            byte[] data = GetEventInformationAck;
                            if (data == null)
                            {
                                BACnetWriter empty = new();
                                empty.Opening(0);
                                empty.Closing(0);
                                empty.Boolean(false, 1);
                                data = empty.ToArray();
                            }

                            return [0x30, request.InvokeId, request.Service, .. data];
                        }

                    default:
                        // reject: unrecognized-service
                        return [0x60, request.InvokeId, 9];
                }
            }

            private static byte[] SimpleAck(FakeRequest request) => [0x20, request.InvokeId, request.Service];

            private static byte[] Error(FakeRequest request, byte errorClass, byte errorCode) =>
                [0x50, request.InvokeId, request.Service, 0x91, errorClass, 0x91, errorCode];

            private async Task SendAsync(byte[] apdu, IPEndPoint target, byte control)
            {
                int length = 6 + apdu.Length;
                byte[] frame = [0x81, 0x0A, (byte)(length >> 8), (byte)length, 0x01, control, .. apdu];
                try
                {
                    await _udp.SendAsync(frame, target, _stop.Token);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    // the client is gone
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                _udp.Dispose();
                _loop.Wait(TimeSpan.FromSeconds(2));
                _stop.Dispose();
            }
        }
    }
}
