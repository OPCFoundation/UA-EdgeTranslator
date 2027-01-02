namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO.BACnet;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading.Tasks;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;
    using static UAEdgeTranslator.Tests.BACnetBindingTests;

    /// <summary>
    /// What the BACnet driver does when a device refuses a service, answers with something unexpected or reports more
    /// than one page of events, and the Forms it rejects.
    /// </summary>
    public partial class BACnetAssetTests
    {
        private const string AlarmActions = """
            ,"actions":{
              "GetCurrentEvents":{"input":{"type":"object","properties":{"lastReceivedSource":{"type":"string"}}},
                "forms":[{"href":"./8,1005","op":"invokeaction","bacv:usesService":"GetEventInfo"}]},
              "AcknowledgeEvent":{"input":{"type":"object","properties":{"source":{"type":"string"},"toState":{"type":"string"},"eventTime":{"type":"string"}}},
                "forms":[{"href":"./8,1005","op":"invokeaction","bacv:usesService":"AcknowledgeAlarm"}]}}
            """;

        private const string AlarmEvents = """
            ,"events":{"alarms":{"forms":[{"href":"./15,7/102","op":["subscribeevent","unsubscribeevent"],"bacv:usesService":"AddListElement"}]}}
            """;

        private static byte[] Refuse(FakeRequest request, byte service) =>
            request.Service == service ? [0x50, request.InvokeId, request.Service, 0x91, 2, 0x91, 40] : null;

        private static ThingDescription CovTd(FakeBACnetDevice device) => Td(device, Property("temperature", "number", true,
            Form("./0,1/85", "ReadProperty", RealType, "readproperty"),
            Form("./0,1/85", "SubscribeCOV", RealType, "observeproperty", "unobserveproperty")));

        private static uint ProcessIdOf(FakeBACnetDevice device) =>
            (uint)new BACnetReader(device.Requests.First(r => r.Service == SubscribeCovService).Body).ReadContextUnsigned(0);

        [Fact]
        public async Task The_identity_is_taken_from_the_device_object()
        {
            using FakeBACnetDevice device = new();
            device.Set(8, Device, 121, w => w.CharacterString("Contoso"));
            device.Set(8, Device, 70, w => w.CharacterString("RC-100"));
            device.Set(8, Device, 44, w => w.CharacterString("2.1"));
            device.Set(8, Device, 12, w => w.CharacterString("7.0"));
            string endpoint = $"bacnet://127.0.0.1:{device.Port}/{Device}";
            BACNetProtocolDriver driver = new();

            Assert.Equal(new AssetIdentity("Contoso", "RC-100", "2.1"), await driver.GetAssetIdentityAsync(endpoint));

            // without a firmware revision, the version of the application is reported
            device.Set(8, Device, 44, w => w.CharacterString(" "));
            device.Remove(8, Device, 70);
            Assert.Equal(new AssetIdentity("Contoso", null, "7.0"), await driver.GetAssetIdentityAsync(endpoint));
        }

        [Fact]
        public async Task An_endpoint_that_is_no_device_is_rejected()
        {
            BACNetProtocolDriver driver = new();

            await Assert.ThrowsAsync<ArgumentException>(() => driver.GetAssetIdentityAsync("bacnet://127.0.0.1"));
            await Assert.ThrowsAsync<ArgumentException>(() => driver.BrowseAndGenerateTDAsync("room", "opc.tcp://127.0.0.1/5"));
            await Assert.ThrowsAsync<ArgumentException>(() => driver.CreateAndConnectAssetAsync(BACnetBindingTests.Td(string.Empty, "bacnet://127.0.0.1")));
        }

        [Fact]
        public async Task An_array_element_is_read_and_written_with_its_index()
        {
            using FakeBACnetDevice device = new();
            device.Set(19, 4, 110, w =>
            {
                w.CharacterString("Off");
                w.CharacterString("Auto");
            });
            ThingDescription td = Td(device, Property("text", "string", false,
                Form("./19,4/110/2", "ReadProperty", null, "readproperty"),
                Form("./19,4/110/2", "WriteProperty", null, "writeproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);

            Assert.Equal("Auto", await asset.ReadAsync(CreateTag(td, "text")));
            await asset.WriteAsync(CreateTag(td, "text", 1), "Manual");
            (uint type, uint instance, uint property, ulong? index, byte[] value, ulong? priority) = DecodeWrite(device.Requests.Last(r => r.Service == WritePropertyService));
            Assert.Equal((19u, 4u, 110u), (type, instance, property));
            Assert.Equal(2ul, index);
            Assert.Null(priority);
            Assert.Equal("Manual", BACnetCodec.Decode(value, null, Device));
        }

        [Theory]
        [InlineData("AddListElement", AddListElementService, "[3,4]")]
        [InlineData("RemoveListElement", RemoveListElementService, "5")]
        public async Task List_elements_are_added_and_removed(string service, byte expected, string elements)
        {
            using FakeBACnetDevice device = new();
            device.Override = request => request.Service == expected ? [0x20, request.InvokeId, request.Service] : null;
            ThingDescription td = Td(device, Property("alarmValues", "array", false,
                Form("./14,4/7", service, """{"@type":"bacv:List","bacv:hasMember":{"@type":"bacv:Unsigned"}}""", "writeproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            await asset.WriteAsync(CreateTag(td, "alarmValues"), elements);

            BACnetReader reader = new(device.Requests.Single(r => r.Service == expected).Body);
            Assert.Equal((14u, 4u), reader.ReadContextObjectId(0));
            Assert.Equal(7ul, reader.ReadContextUnsigned(1));
            Assert.Equal(elements == "5" ? [0x21, 5] : new byte[] { 0x21, 3, 0x21, 4 }, Enclosed(reader, 3));
        }

        [Fact]
        public async Task A_write_to_a_property_that_cannot_be_read_uses_the_type_of_the_value()
        {
            using FakeBACnetDevice device = new();
            ThingDescription td = Td(device, Property("note", "string", false, Form("./2,1/28", "WriteProperty", null, "writeproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag tag = CreateTag(td, "note");
            await asset.WriteAsync(tag, "hello");

            Assert.Equal("hello", BACnetCodec.Decode(DecodeWrite(device.Requests.Single(r => r.Service == WritePropertyService)).Value, null, Device));

            // the property has no Form to read it with
            Assert.Null(await asset.ReadAsync(tag));
        }

        [Fact]
        public async Task A_read_only_property_is_not_written()
        {
            using FakeBACnetDevice device = new();
            ThingDescription td = Td(device, Property("temperature", "number", true, Form("./0,1/85", "ReadProperty", RealType, "readproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(CreateTag(td, "temperature"), 1.5f));
            Assert.DoesNotContain(device.Requests, r => r.Service == WritePropertyService);
        }

        [Fact]
        public async Task A_value_that_cannot_be_decoded_is_a_decoding_error()
        {
            using FakeBACnetDevice device = new();
            device.Set(0, 1, 85, w => w.Raw([0x42, 1, 2]));
            ThingDescription td = Td(device, Property("temperature", "number", true, Form("./0,1/85", "ReadProperty", RealType, "readproperty")));

            await using BACNetAsset asset = await ConnectAsync(device, td);

            AssetValue value = Assert.IsType<AssetValue>(await asset.ReadAsync(CreateTag(td, "temperature")));
            Assert.Null(value.Value);
            Assert.Equal(StatusCodes.BadDecodingError.Code, value.StatusCode);
        }

        [Fact]
        public async Task A_disconnected_asset_reads_nothing_and_reconnects()
        {
            using FakeBACnetDevice device = new();
            device.Set(0, 1, 85, w => w.Real(21.5f));
            ThingDescription td = CovTd(device);
            BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag tag = CreateTag(td, "temperature");
            Assert.Equal(21.5f, await asset.ReadAsync(tag));

            // a device that refuses to cancel the subscription does not keep the asset from closing
            device.Override = request => Refuse(request, SubscribeCovService);
            await asset.DisconnectAsync();

            Assert.False(asset.IsConnected);
            Assert.Null(await asset.ReadAsync(tag));
            BACnetRequestException ex = await Assert.ThrowsAsync<BACnetRequestException>(
                () => asset.ReadPropertyAsync(new BACnetRequestConfig { ObjectType = 0, Instance = 1, PropertyId = 85 }));
            Assert.True(ex.IsTimeout);

            device.Override = null;
            await asset.ConnectAsync("127.0.0.1", device.Port);
            await asset.ConnectAsync("127.0.0.1", device.Port);
            Assert.True(asset.IsConnected);
            Assert.Equal(21.5f, await asset.ReadAsync(tag));
            await asset.DisposeAsync();
        }

        [Fact]
        public async Task A_device_that_refuses_the_cov_subscription_is_polled()
        {
            using FakeBACnetDevice device = new();
            device.Override = request => Refuse(request, SubscribeCovService);
            device.Set(0, 1, 85, w => w.Real(21.5f));
            ThingDescription td = CovTd(device);

            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag tag = CreateTag(td, "temperature");

            Assert.Equal(21.5f, await asset.ReadAsync(tag));
            device.Set(0, 1, 85, w => w.Real(22f));

            // a value is read again once it is older than the read cache
            object value = null;
            for (int i = 0; i < 200 && value is not 22f; i++)
            {
                value = await asset.ReadAsync(tag);
                await Task.Delay(25);
            }

            Assert.Equal(22f, value);
            Assert.Single(device.Requests, r => r.Service == SubscribeCovService);
        }

        [Fact]
        public async Task A_notification_with_the_status_only_keeps_the_value()
        {
            using FakeBACnetDevice device = new();
            device.Set(0, 1, 85, w => w.Real(21.5f));
            ThingDescription td = CovTd(device);
            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag tag = CreateTag(td, "temperature");
            await asset.ReadAsync(tag);
            uint processId = ProcessIdOf(device);

            static byte[] StatusOnly(uint processId, uint device, bool[] flags)
            {
                BACnetWriter writer = new();
                writer.Unsigned(processId, 0);
                writer.ObjectIdentifier(8, device, 1);
                writer.ObjectIdentifier(0, 1, 2);
                writer.Unsigned(250, 3);
                writer.Opening(4);
                writer.Unsigned(111, 0);
                writer.Opening(2);
                writer.BitString(flags);
                writer.Closing(2);
                writer.Closing(4);
                return writer.ToArray();
            }

            // a status without a value, a notification that cannot be decoded and one of another device change nothing
            await device.SendConfirmedAsync(CovNotificationService, StatusOnly(processId, Device, [false, true, false, false]));
            await device.SendConfirmedAsync(CovNotificationService, [0xFF]);
            await device.SendConfirmedAsync(CovNotificationService, CovNotification(processId, 0, 1, w => w.Real(25.25f), [false, false, false, false]));
            await PollAsync(asset, tag, v => v is AssetValue { Value: 25.25f });
            await device.SendConfirmedAsync(CovNotificationService, StatusOnly(processId, Device + 1, [false, false, true, false]));
            await device.SendConfirmedAsync(CovNotificationService, StatusOnly(processId, Device, [false, true, false, false]));

            AssetValue faulty = await PollAsync(asset, tag, v => v is AssetValue { Value: 25.25f } value && value.StatusCode != StatusCodes.Good.Code);
            Assert.Equal(StatusCodes.BadDeviceFailure.Code, faulty.StatusCode);
        }

        [Fact]
        public async Task A_tag_subscriber_that_fails_does_not_lose_the_value()
        {
            using FakeBACnetDevice device = new();
            device.Set(0, 1, 85, w => w.Real(21.5f));
            ThingDescription td = CovTd(device);
            await using BACNetAsset asset = await ConnectAsync(device, td);
            AssetTag tag = CreateTag(td, "temperature");
            await asset.ReadAsync(tag);
            int calls = 0;
            asset.TagValueChanged += (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("subscriber");
            };

            await device.SendConfirmedAsync(CovNotificationService, CovNotification(ProcessIdOf(device), 0, 1, w => w.Real(25.25f), [false, false, false, false]));

            await PollAsync(asset, tag, v => v is AssetValue { Value: 25.25f });
            Assert.True(calls <= 1);
        }

        [Fact]
        public async Task A_time_zone_out_of_range_falls_back_to_the_one_of_the_translator()
        {
            using FakeBACnetDevice device = new();
            TimeSpan local = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);

            device.Set(8, Device, 119, w => w.Signed(-5000));
            await using (BACNetAsset asset = await ConnectAsync(device, string.Empty))
            {
                Assert.Equal(local, asset.LocalOffset);
            }

            device.Set(8, Device, 119, w => w.CharacterString("CET"));
            await using (BACNetAsset asset = await ConnectAsync(device, string.Empty))
            {
                Assert.Equal(local, asset.LocalOffset);
            }
        }

        [Fact]
        public async Task The_conditions_are_read_page_by_page()
        {
            using FakeBACnetDevice device = new();
            await using BACNetAsset asset = await ConnectAsync(device, Td(device, string.Empty, AlarmEvents + AlarmActions));
            BACNetConditionAsset conditions = Assert.IsType<BACNetConditionAsset>(asset);
            byte[] last = EventSummary();
            byte[] first = [.. last[..^1], 1];
            device.Override = request => request.Service == GetEventInformationService
                ? [0x30, request.InvokeId, request.Service, .. request.Body.Length == 0 ? first : last]
                : null;

            IReadOnlyList<AlarmEvent> events = await conditions.RefreshConditionsAsync();

            Assert.Equal(2, events.Count);
            Assert.All(events, e =>
            {
                Assert.Equal("bacnet://1005/0,1", e.Source);
                Assert.Equal("bacnet://1005/0,1 is offnormal", e.Message);
                Assert.True(e.Active);
                Assert.True(e.Retain);
            });

            // the second page starts after the last object of the first one
            FakeRequest[] pages = device.Requests.Where(r => r.Service == GetEventInformationService).ToArray();
            Assert.Equal(2, pages.Length);
            Assert.Equal((0u, 1u), new BACnetReader(pages[1].Body).ReadContextObjectId(0));
        }

        [Fact]
        public async Task An_acknowledgement_that_fails_has_a_bad_status()
        {
            using FakeBACnetDevice device = new();
            await using BACNetAsset asset = await ConnectAsync(device, Td(device, string.Empty, AlarmEvents));
            BACNetConditionAsset conditions = Assert.IsType<BACNetConditionAsset>(asset);
            device.GetEventInformationAck = EventSummary();
            byte[] eventId = (await conditions.RefreshConditionsAsync())[0].EventId;

            Assert.Equal(StatusCodes.BadEventIdUnknown.Code, await conditions.AcknowledgeAsync([1, 2, 3], "x", "y"));
            Assert.Equal(StatusCodes.BadEventIdUnknown.Code, await conditions.AcknowledgeAsync(null, "x", "y"));
            Assert.DoesNotContain(device.Requests, r => r.Service == AcknowledgeAlarmService);

            device.Override = request => Refuse(request, AcknowledgeAlarmService);
            Assert.Equal(StatusCodes.BadCommunicationError.Code, await conditions.AcknowledgeAsync(eventId, "x", "y"));
            Assert.Equal(StatusCodes.BadNotSupported.Code, await conditions.SetConditionEnabledAsync("bacnet://1005/0,1", "alarms", false));
        }

        [Fact]
        public async Task An_event_of_another_device_is_ignored_and_an_acknowledgement_takes_the_state_of_its_event()
        {
            using FakeBACnetDevice device = new();
            await using BACNetAsset asset = await ConnectAsync(device, Td(device, string.Empty, AlarmEvents));
            BACNetConditionAsset conditions = Assert.IsType<BACNetConditionAsset>(asset);
            System.Threading.Channels.Channel<AlarmEvent> received = System.Threading.Channels.Channel.CreateUnbounded<AlarmEvent>();
            conditions.AlarmReceived += (_, alarm) => received.Writer.TryWrite(alarm);

            byte[] foreign = OutOfRangeNotification();
            BACnetWriter processId = new();
            processId.Unsigned(BACnetEvents.ProcessId, 0);
            foreign[processId.ToArray().Length + 4]++;
            await device.SendConfirmedAsync(EventNotificationService, foreign);
            await device.SendConfirmedAsync(EventNotificationService, OutOfRangeNotification());


            BACnetWriter ack = new();
            ack.Unsigned(BACnetEvents.ProcessId, 0);
            ack.ObjectIdentifier(8, Device, 1);
            ack.ObjectIdentifier(0, 1, 2);
            ack.Opening(3);
            ack.Raw(EventStamp());
            ack.Closing(3);
            ack.Unsigned(7, 4);
            ack.Unsigned(100, 5);
            ack.Enumerated(5, 6);
            ack.Enumerated(BACnetEvents.AckNotification, 8);
            await device.SendConfirmedAsync(EventNotificationService, ack.ToArray());

            using System.Threading.CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            AlarmEvent alarm = await received.Reader.ReadAsync(timeout.Token);
            AlarmEvent acknowledged = await received.Reader.ReadAsync(timeout.Token);
            Assert.False(alarm.Acknowledged);
            Assert.True(acknowledged.Acknowledged);
            Assert.True(acknowledged.Active);
            Assert.Equal("High", acknowledged.LimitState);
            Assert.Equal("ack", acknowledged.Fields["eventType"]);
            Assert.False(received.Reader.TryRead(out _));
        }

        [Fact]
        public async Task Notifications_sent_back_to_back_are_handled_in_their_order()
        {
            const int count = 2000;
            using UdpClient device = new(new IPEndPoint(IPAddress.Loopback, 0));
            List<int> received = [];
            TaskCompletionSource complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using BACnetConnection connection = new((IPEndPoint)device.Client.LocalEndPoint, "127.0.0.1", notification =>
            {
                received.Add((int)new BACnetReader(notification.Body).ReadContextUnsigned(0));
                if (received.Count == count)
                {
                    complete.TrySetResult();
                }

                return Task.CompletedTask;
            });

            for (int i = 0; i < count; i++)
            {
                byte[] datagram = NotificationDatagram((byte)i, CovNotification((uint)i, 0, 1, w => w.Real(21.5f), [false, false, false, false]));
                await device.SendAsync(datagram, connection.LocalEndPoint);

                // the acknowledgements pace the device, so that no datagram is lost
                if (i % 50 == 49)
                {
                    for (int acks = 0; acks < 50; acks++)
                    {
                        using System.Threading.CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
                        Assert.Equal(0x20, (await device.ReceiveAsync(timeout.Token)).Buffer[6]);
                    }
                }
            }

            await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(Enumerable.Range(0, count), received);
        }

        [Fact]
        public async Task Datagrams_that_are_no_unicast_of_the_device_are_ignored()
        {
            using UdpClient device = new(new IPEndPoint(IPAddress.Loopback, 0));
            using UdpClient stranger = new(new IPEndPoint(IPAddress.Loopback, 0));
            System.Threading.Channels.Channel<byte[]> received = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
            BACnetConnection connection = new((IPEndPoint)device.Client.LocalEndPoint, "127.0.0.1", notification =>
            {
                received.Writer.TryWrite(notification.Body);
                return Task.CompletedTask;
            });
            IPEndPoint target = connection.LocalEndPoint;
            byte[] broadcast = NotificationDatagram(1, [1]);
            broadcast[1] = 0x0B;
            byte[] truncated = NotificationDatagram(2, [2])[..^1];

            await device.SendAsync(new byte[] { 0x81 }, target);
            await device.SendAsync(Encoding.ASCII.GetBytes("no BACnet at all"), target);
            await device.SendAsync(broadcast, target);
            await device.SendAsync(truncated, target);
            await stranger.SendAsync(NotificationDatagram(3, [3]), target);
            await device.SendAsync(NotificationDatagram(4, [4]), target);

            using System.Threading.CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            Assert.Equal([4], await received.Reader.ReadAsync(timeout.Token));
            Assert.False(received.Reader.TryRead(out _));

            connection.Dispose();
            connection.Dispose();
            Assert.Null(connection.LocalEndPoint);
        }

        private static byte[] NotificationDatagram(byte invokeId, byte[] body) =>
            [0x81, 0x0A, 0, (byte)(10 + body.Length), 0x01, 0x04, 0x00, 0x05, invokeId, CovNotificationService, .. body];

        [Fact]
        public async Task A_recipient_list_that_cannot_be_read_is_not_changed()
        {
            using FakeBACnetDevice device = new();
            await using BACNetAsset asset = await ConnectAsync(device, Td(device, string.Empty, AlarmEvents));
            BACNetConditionAsset conditions = Assert.IsType<BACNetConditionAsset>(asset);

            conditions.StopEventSubscription();
            Assert.DoesNotContain(device.Requests, r => r.Service == ReadPropertyService && new BACnetReader(r.Body).ReadContextObjectId(0).Type == 15);

            conditions.RefreshEventSubscription();
            await device.WaitForAsync(r => r.Service == ReadPropertyService && new BACnetReader(r.Body).ReadContextObjectId(0).Type == 15);
            conditions.StopEventSubscription();

            Assert.DoesNotContain(device.Requests, r => r.Service is AddListElementService or RemoveListElementService);
            Assert.True(asset.IsConnected);
        }

        [Theory]
        [InlineData("Reboot", "{}", "has no Form")]
        [InlineData("GetCurrentEvents", """{"lastReceivedSource":"bacnet://99/0,1"}""", "not an object of the device 1005")]
        [InlineData("AcknowledgeEvent", """{"toState":"normal"}""", "not an object of the device 1005")]
        [InlineData("AcknowledgeEvent", """{"source":"bacnet://1005/0,1","eventTime":"yesterday"}""", "eventTime yesterday")]
        [InlineData("AcknowledgeEvent", """{"source":"bacnet://1005/0,1","toState":"odd"}""", "toState odd")]
        [InlineData("AcknowledgeEvent", """{"source":"bacnet://1005/0,1","toState":"fault","eventTime":"2024-05-01T10:00:00Z","ackTime":"later"}""", "ackTime later")]
        public async Task An_action_with_wrong_inputs_fails_without_a_request(string action, string inputs, string expected)
        {
            using FakeBACnetDevice device = new();
            await using BACNetAsset asset = await ConnectAsync(device, Td(device, string.Empty, AlarmActions));

            AssetActionResult result = await asset.ExecuteActionAsync(Method(action), [inputs]);

            Assert.False(result.IsSuccess);
            Assert.Contains(expected, result.Status, StringComparison.Ordinal);
            Assert.DoesNotContain(device.Requests, r => r.Service is AcknowledgeAlarmService or GetEventInformationService);
        }

        [Theory]
        [InlineData("fault", null, 1ul)]
        [InlineData("normal", null, 0ul)]
        [InlineData("offnormal", 4u, 4ul)]
        [InlineData("offnormal", 0u, 2ul)]
        [InlineData("offnormal", null, 2ul)]
        public async Task An_event_that_was_not_seen_is_acknowledged_with_the_state_of_the_object(string toState, uint? eventState, ulong expected)
        {
            using FakeBACnetDevice device = new();
            device.Set(8, Device, 119, w => w.Signed(0));
            if (eventState.HasValue)
            {
                device.Set(0, 1, 36, w => w.Enumerated(eventState.Value));
            }

            await using BACNetAsset asset = await ConnectAsync(device, Td(device, string.Empty, AlarmActions));
            Dictionary<string, object> inputs = new()
            {
                ["eventSource"] = "bacnet://1005/0,1",
                ["eventState"] = toState,
                ["time"] = "2024-05-01T10:00:00Z",
                ["ackTime"] = "2024-05-02T11:30:15.25Z",
                ["ackSource"] = "operator"
            };

            AssetActionResult result = await asset.ExecuteActionAsync(Method("AcknowledgeEvent"), [inputs]);

            Assert.True(result.IsSuccess, result.Status);
            BACnetReader ack = new(device.Requests.Single(r => r.Service == AcknowledgeAlarmService).Body);
            ack.ReadContextUnsigned(0);
            Assert.Equal((0u, 1u), ack.ReadContextObjectId(1));
            Assert.Equal(expected, ack.ReadContextUnsigned(2));
            Assert.Equal(EventStamp(), Enclosed(ack, 3));
            Assert.Equal("operator", BACnetCodec.DecodeCharacterString(ack.ReadContext(4)));
            BACnetTimeStamp ackTime = BACnetTimeStamp.Read(ack, 5, TimeSpan.Zero);
            Assert.Equal(new DateTimeOffset(2024, 5, 2, 11, 30, 15, 250, TimeSpan.Zero), ackTime.Time);
        }

        [Fact]
        public async Task The_current_events_continue_after_the_last_received_source()
        {
            using FakeBACnetDevice device = new();
            await using BACNetAsset asset = await ConnectAsync(device, Td(device, string.Empty, AlarmActions));

            AssetActionResult result = await asset.ExecuteActionAsync(
                Method("GetCurrentEvents"),
                [Encoding.UTF8.GetBytes("""{"lastReceivedSource":"bacnet://1005/2,9"}""")]);

            Assert.True(result.IsSuccess, result.Status);
            Assert.Equal("[]", result.Outputs[0]);
            Assert.Equal((2u, 9u), new BACnetReader(device.Requests.Single(r => r.Service == GetEventInformationService).Body).ReadContextObjectId(0));

            // a device that refuses the service fails the action
            device.Override = request => Refuse(request, GetEventInformationService);
            AssetActionResult refused = await asset.ExecuteActionAsync(Method("GetCurrentEvents"), []);
            Assert.False(refused.IsSuccess);
            Assert.StartsWith("GetCurrentEvents failed: GetEventInformation failed", refused.Status, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Browsing_describes_the_values_by_the_type_of_the_object()
        {
            using FakeBACnetDevice device = new();
            (uint Type, TypeEnum Expected, string DataType, bool ReadOnly)[] objects =
            [
                (45, TypeEnum.Integer, "bacv:Signed", false),
                (48, TypeEnum.Integer, "bacv:Unsigned", false),
                (23, TypeEnum.Integer, "bacv:Unsigned", true),
                (46, TypeEnum.Number, "bacv:Double", false),
                (40, TypeEnum.String, "bacv:String", false),
                (13, TypeEnum.Integer, "bacv:Unsigned", true)
            ];
            device.Set(8, Device, 76, w =>
            {
                foreach ((uint type, _, _, _) in objects)
                {
                    w.ObjectIdentifier(type, 1);
                }

                w.ObjectIdentifier(45, 2);
            });
            foreach ((uint type, _, _, _) in objects)
            {
                device.Set(type, 1, 77, w => w.CharacterString($"point{type}"));
            }

            // two objects of one name, the second of which gets its identifier appended
            device.Set(45, 2, 77, w => w.CharacterString("point45"));

            ThingDescription td = await new BACNetProtocolDriver().BrowseAndGenerateTDAsync("room", $"bacnet://127.0.0.1:{device.Port}/{Device}");

            Assert.Equal(objects.Length + 1, td.Properties.Count);
            foreach ((uint type, TypeEnum expected, string dataType, bool readOnly) in objects)
            {
                Property property = td.Properties[$"point{type}"];
                Assert.Equal(expected, property.Type);
                Assert.Equal(readOnly, property.ReadOnly);
                Assert.Equal(readOnly ? 1 : 2, property.Forms.Length);
                Assert.Equal(dataType, (string)((JObject)property.Forms[0])["bacv:hasDataType"]["@type"]);
            }

            Assert.Contains(td.Properties.Keys, name => name.StartsWith("point45_", StringComparison.Ordinal) && name.EndsWith("-2", StringComparison.Ordinal));
            Assert.Empty(td.Events);
            Assert.Empty(td.Actions);
        }

        [Theory]
        [InlineData("""{"op":"readproperty"}""", "no href")]
        [InlineData("""{"href":"./2,1/85","op":5}""", "neither a string nor an array")]
        [InlineData("""{"href":"./2,1/85?commandPriority={unknown}","op":"writeproperty"}""", "not defined in uriVariables")]
        [InlineData("""{"href":"./2,1/85?commandPriority={text}","op":"writeproperty"}""", "is not an integer")]
        [InlineData("""{"href":"./2,1/85?covIncrement={flag}","op":"observeproperty"}""", "covIncrement")]
        public void A_form_that_breaks_a_rule_is_rejected(string form, string expected)
        {
            ThingDescription td = BACnetBindingTests.Td($$$"""
                "setpoint": {"type":"number","uriVariables":{"text":{"default":"high"},"flag":{"default":true}},"forms":[{{{form}}}]}
                """);

            ArgumentException ex = Assert.Throws<ArgumentException>(() => CreateTag(td, "setpoint"));

            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("not json", "not a JSON object")]
        [InlineData(null, "empty")]
        public void A_form_that_is_no_object_is_reported(string form, string expected)
        {
            Assert.Contains(expected, BACnetForm.TryParse(form, Device, [BACnetOps.ReadProperty], out BACnetForm parsed), StringComparison.Ordinal);
            Assert.Null(parsed);
            Assert.Null(BACnetForm.HrefOf(form));
            Assert.Null(BACnetForm.ServiceOf(form));
        }

        [Fact]
        public void A_form_is_read_from_text_and_from_an_object()
        {
            Assert.Equal("ReadProperty", BACnetForm.ServiceOf("""{"href":"./2,1/85","bacv:usesService":"ReadProperty"}"""));
            Assert.Null(BACnetForm.TryParse(new { href = "./2,1/85" }, Device, [BACnetOps.ReadProperty], out BACnetForm parsed));
            Assert.Equal((2u, 1u, 85u), (parsed.Target.ObjectType, parsed.Target.Instance, parsed.Target.PropertyId));
            Assert.Equal([BACnetOps.ReadProperty], parsed.Ops);
        }

        [Theory]
        [InlineData("""{"default":8.0}""", 8)]
        [InlineData("""{"default":null}""", null)]
        public void A_uri_variable_of_the_thing_applies_to_its_properties(string definition, int? expected)
        {
            ThingDescription td = BACnetBindingTests.Td(
                """ "setpoint": {"type":"number","forms":[{"href":"./2,1/85?commandPriority={prio}","op":"writeproperty"}]}""",
                extra: $$""","uriVariables":{"prio":{{definition}}}""");

            Assert.Equal(expected, BACnetTagConfig.FromJson(CreateTag(td, "setpoint").Address).Write.Priority);
        }

        [Theory]
        [InlineData("""{"op":"subscribeevent"}""", "no href")]
        [InlineData("""{"href":"./15,7/102","op":"readproperty"}""", "other than subscribeevent")]
        [InlineData("""{"href":"./15,7/102","op":"subscribeevent","bacv:usesService":"ReadProperty"}""", "does not subscribe to events")]
        [InlineData("""{"href":"./0,1/102","op":"subscribeevent"}""", "recipient-list (102)")]
        public async Task An_event_form_that_breaks_a_rule_is_rejected(string form, string expected)
        {
            ThingDescription td = BACnetBindingTests.Td(string.Empty, $"bacnet://127.0.0.1/{Device}", $$""","events":{"alarms":{"forms":[{{form}}] } }""");

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => new BACNetProtocolDriver().CreateAndConnectAssetAsync(td));

            Assert.StartsWith("The event alarms: ", ex.Message, StringComparison.Ordinal);
            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("""{"op":"invokeaction"}""", "no href")]
        [InlineData("""{"href":"./8,1005","op":"readproperty","bacv:usesService":"GetEventInfo"}""", "other than invokeaction")]
        [InlineData("""{"href":"./8,1005","bacv:usesService":"WriteProperty"}""", "GetEventInfo or AcknowledgeAlarm")]
        public void An_action_form_that_breaks_a_rule_is_rejected(string form, string expected)
        {
            ThingDescription td = BACnetBindingTests.Td(string.Empty, extra: $$""","actions":{"ack":{"forms":[{{form}}] } }""");

            string problem = BACnetForm.TryResolveActions(td, Device, out Dictionary<string, string> actions);

            Assert.StartsWith("The action ack: ", problem, StringComparison.Ordinal);
            Assert.Contains(expected, problem, StringComparison.Ordinal);
            Assert.Empty(actions);
        }

        [Theory]
        [InlineData(0u, "change-of-bitstring")]
        [InlineData(1u, "change-of-state")]
        [InlineData(2u, "change-of-value")]
        [InlineData(3u, "command-failure")]
        [InlineData(4u, "floating-limit")]
        [InlineData(8u, "change-of-life-safety")]
        [InlineData(9u, "extended")]
        [InlineData(10u, "buffer-ready")]
        [InlineData(11u, "unsigned-range")]
        [InlineData(13u, "access-event")]
        [InlineData(14u, "double-out-of-range")]
        [InlineData(15u, "signed-out-of-range")]
        [InlineData(16u, "unsigned-out-of-range")]
        [InlineData(17u, "change-of-characterstring")]
        [InlineData(18u, "change-of-status-flags")]
        [InlineData(19u, "change-of-reliability")]
        [InlineData(20u, "none")]
        [InlineData(21u, "change-of-discrete-value")]
        [InlineData(22u, "change-of-timer")]
        [InlineData(600u, "600")]
        public void An_event_type_has_the_name_of_the_standard(uint eventType, string expected) =>
            Assert.Equal(expected, BACnetEvents.EventTypeName(eventType));

        [Fact]
        public void A_time_stamp_is_a_time_a_sequence_number_or_a_date_and_time()
        {
            BACnetWriter time = new();
            time.Raw([0x0C, 8, 15, 30, 50]);
            BACnetTimeStamp timeOnly = BACnetTimeStamp.FromRaw(time.ToArray(), TimeSpan.Zero);
            Assert.Equal(new TimeSpan(0, 8, 15, 30, 500), timeOnly.Time.TimeOfDay);
            Assert.False(timeOnly.IsSequence);

            BACnetWriter sequence = new();
            sequence.Unsigned(42, 1);
            BACnetTimeStamp counted = BACnetTimeStamp.FromRaw(sequence.ToArray(), TimeSpan.Zero);
            Assert.True(counted.IsSequence);
            Assert.Equal(sequence.ToArray(), counted.Raw);

            // unspecified parts of a date are taken from now, and day 32 is the last day of the month
            BACnetWriter lastDay = new();
            lastDay.Opening(2);
            lastDay.Date([124, 2, 32, 255]);
            lastDay.Time([255, 255, 255, 255]);
            lastDay.Closing(2);
            Assert.Equal(new DateTimeOffset(2024, 2, 29, 0, 0, 0, TimeSpan.Zero), BACnetTimeStamp.FromRaw(lastDay.ToArray(), TimeSpan.Zero).Time);

            BACnetWriter swapped = new();
            swapped.Opening(2);
            swapped.Time(s_eventTime);
            swapped.Date(s_eventDate);
            swapped.Closing(2);
            Assert.Throws<FormatException>(() => BACnetTimeStamp.FromRaw(swapped.ToArray(), TimeSpan.Zero));
            Assert.Throws<FormatException>(() => BACnetTimeStamp.FromRaw([0x21, 5], TimeSpan.Zero));
            Assert.False(BACnetTimeStamp.TryParse(" ", TimeSpan.Zero, out _));
        }

        [Fact]
        public void A_time_without_a_zone_is_in_the_zone_of_the_device()
        {
            Assert.True(BACnetTimeStamp.TryParse("2024-05-01T10:00:00", TimeSpan.FromHours(3), out BACnetTimeStamp local));
            Assert.True(BACnetTimeStamp.TryParse("2024-05-01T10:00:00+01:00", TimeSpan.FromHours(3), out BACnetTimeStamp zoned));

            Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.FromHours(3)), local.Time);
            Assert.Equal(new DateTimeOffset(2024, 5, 1, 12, 0, 0, TimeSpan.FromHours(3)), zoned.Time);
            Assert.Equal(zoned.Time.Offset, TimeSpan.FromHours(3));
        }

        [Fact]
        public void Event_values_that_differ_from_their_type_are_decoded_generically()
        {
            BACnetWriter values = new();
            values.Opening(12);
            values.Opening(5);
            values.Unsigned(3, 9);
            values.Closing(5);
            values.Closing(12);

            Assert.NotNull(BACnetEvents.DecodeEventValues(values.ToArray(), 5, Device));
            Assert.Throws<FormatException>(() => BACnetEvents.DecodeEventValues([0xCE, 0x21], 20, Device));
        }

        [Fact]
        public void The_event_cache_keeps_the_latest_events_of_a_source()
        {
            BACnetEventCache cache = new();
            DateTimeOffset start = new(2024, 5, 1, 10, 0, 0, TimeSpan.Zero);
            for (int i = 0; i < 20; i++)
            {
                cache.Add(new BACnetEventRecord
                {
                    Source = "bacnet://1005/0,1",
                    State = i % 2 == 0 ? BACnetEvents.HighLimit : BACnetEvents.Normal,
                    TimeStamp = BACnetTimeStamp.FromTime(start.AddMinutes(i), TimeSpan.Zero)
                });
            }

            BACnetTimeStamp oldest = BACnetTimeStamp.FromTime(start, TimeSpan.Zero);
            BACnetTimeStamp kept = BACnetTimeStamp.FromTime(start.AddMinutes(4), TimeSpan.Zero);
            Assert.Null(cache.Find("bacnet://1005/0,2"));
            Assert.Null(cache.Find("bacnet://1005/0,1", oldest.Raw));
            Assert.Equal(kept.Time, cache.Find("bacnet://1005/0,1", kept.Raw).TimeStamp.Time);
            Assert.Equal(start.AddMinutes(18), cache.Find("bacnet://1005/0,1", toState: "offnormal").TimeStamp.Time);
            Assert.Equal(start.AddMinutes(19), cache.Find("bacnet://1005/0,1").TimeStamp.Time);
        }

        [Fact]
        public void A_destination_that_is_no_address_of_the_translator_is_left_alone()
        {
            IPEndPoint local = new(IPAddress.Loopback, 47808);
            BACnetWriter byDevice = new();
            byDevice.BitString([true, true, true, true, true, true, true]);
            byDevice.Time([0, 0, 0, 0]);
            byDevice.Time([23, 59, 59, 99]);
            byDevice.ObjectIdentifier(8, 77, 0);
            byDevice.Unsigned(1);

            Assert.True(BACnetEvents.IsTranslatorDestination(BACnetEvents.EncodeDestination(local), new IPEndPoint(IPAddress.Loopback, 5)));
            Assert.False(BACnetEvents.IsTranslatorDestination(byDevice.ToArray(), local));
            Assert.False(BACnetEvents.IsTranslatorDestination([0x21], local));
        }

        [Fact]
        public async Task A_device_that_does_not_answer_times_out()
        {
            using UdpClient silent = new(new IPEndPoint(IPAddress.Loopback, 0));
            using BACnetConnection connection = new((IPEndPoint)silent.Client.LocalEndPoint, "127.0.0.1", null, timeoutMs: 20, retries: 1);

            BACnetRequestException ex = await Assert.ThrowsAsync<BACnetRequestException>(
                () => connection.RequestAsync(BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY, [1]));

            Assert.True(ex.IsTimeout);
            Assert.Contains("ReadProperty to the device at", ex.Message, StringComparison.Ordinal);
            connection.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.RequestAsync(BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY, [1]));
        }

        [Fact]
        public void A_service_has_the_name_of_the_standard()
        {
            Dictionary<BacnetConfirmedServices, string> names = new()
            {
                [BacnetConfirmedServices.SERVICE_CONFIRMED_WRITE_PROPERTY] = "WriteProperty",
                [BacnetConfirmedServices.SERVICE_CONFIRMED_SUBSCRIBE_COV] = "SubscribeCOV",
                [BacnetConfirmedServices.SERVICE_CONFIRMED_SUBSCRIBE_COV_PROPERTY] = "SubscribeCOVProperty",
                [BacnetConfirmedServices.SERVICE_CONFIRMED_ADD_LIST_ELEMENT] = "AddListElement",
                [BacnetConfirmedServices.SERVICE_CONFIRMED_REMOVE_LIST_ELEMENT] = "RemoveListElement",
                [BacnetConfirmedServices.SERVICE_CONFIRMED_ACKNOWLEDGE_ALARM] = "AcknowledgeAlarm",
                [BacnetConfirmedServices.SERVICE_CONFIRMED_REINITIALIZE_DEVICE] = "SERVICE_CONFIRMED_REINITIALIZE_DEVICE"
            };

            Assert.All(names, pair => Assert.Equal(pair.Value, BACnetConnection.ServiceName(pair.Key)));
        }
    }
}
