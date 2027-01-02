namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Xunit;
    using static PubSubTest;

    public sealed class PublisherTests : IDisposable
    {
        private readonly TemporaryFolder _folder = new();
        private readonly FakeBrokerClient _data = new();
        private readonly FakeBrokerClient _metadata = new();

        // Values are sent at once and nothing else is, unless a test asks for it.
        private static readonly PubSubSettings s_plain = new()
        {
            PublisherName = "line1",
            Topics = new Dictionary<PubSubPath, string> { [PubSubPath.Data] = "data", [PubSubPath.Metadata] = "metadata" },
            SendInterval = TimeSpan.Zero,
            MessageSize = 0,
            QueueCapacity = 100,
            StoreLimitBytes = 1_000_000,
            SendMetadata = false,
            SendConnectionMessages = false,
            SendStatusMessages = false,
            SendDiagnosticsMessages = false
        };

        public void Dispose() => _folder.Dispose();

        private Publisher Create(PubSubSettings settings = null, Func<IEnumerable<PublishedDataSet>> constants = null, Func<string, bool> isPaused = null) =>
            new(settings ?? s_plain, new PubSubEncoder(CreateContext(), settings ?? s_plain), _data, _metadata, new MessageStore(_folder.Path, s_plain.StoreLimitBytes))
            {
                Constants = constants ?? (() => []),
                IsPaused = isPaused ?? (_ => false),
                SendTimeout = TimeSpan.FromSeconds(2)
            };

        private static List<double> Values(FakeBrokerClient broker, string field = "pressure") =>
            broker.Sent
                .Select(m => Json(m.Payload))
                .SelectMany(m => m.GetProperty("Messages").EnumerateArray())
                .Where(m => m.GetProperty("Payload").TryGetProperty(field, out _))
                .Select(m => m.GetProperty("Payload").GetProperty(field).GetProperty("Value").GetProperty("Value").GetDouble())
                .ToList();

        private static IEnumerable<string> Types(FakeBrokerClient broker) => broker.Sent.Select(m => Json(m.Payload).GetProperty("MessageType").GetString());

        [Fact]
        public async Task Change_mode_publishes_a_value_only_when_it_or_its_status_changed()
        {
            await using (Publisher publisher = Create())
            {
                publisher.Start();
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.Publish(DataSet("pressure", new Variant(2.0)), PublishReason.Pushed);
                publisher.Publish(DataSet("pressure", new Variant(2.0), StatusCodes.BadNoCommunication), PublishReason.Polled);
                publisher.Publish(DataSet("pressure", new Variant(2.0), StatusCodes.BadNoCommunication), PublishReason.Polled);
            }

            Assert.Equal([1, 2, 2], Values(_data));
            Assert.All(_data.Sent, m => Assert.Equal("data", m.Topic));
        }

        [Fact]
        public async Task Interval_mode_publishes_every_polled_value_and_no_other()
        {
            await using (Publisher publisher = Create(s_plain with { PublishOnInterval = true, HeartbeatInterval = TimeSpan.FromSeconds(1) }))
            {
                publisher.Start();
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.Publish(DataSet("pressure", new Variant(2.0)), PublishReason.Pushed);
                await publisher.TickAsync(DateTime.UtcNow.AddHours(1), default);
            }

            Assert.Equal([1, 1], Values(_data));
        }

        [Fact]
        public async Task The_first_value_can_be_skipped()
        {
            await using (Publisher publisher = Create(s_plain with { SkipFirst = true }))
            {
                publisher.Start();
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.Publish(DataSet("pressure", new Variant(2.0)), PublishReason.Polled);
            }

            Assert.Equal([2], Values(_data));
        }

        [Fact]
        public async Task Values_are_collected_until_the_send_interval_has_passed()
        {
            await using Publisher publisher = Create(s_plain with { SendInterval = TimeSpan.FromMilliseconds(500), MessageSize = 100_000 });
            publisher.Start();
            publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
            await Task.Delay(50);
            publisher.Publish(DataSet("speed", new Variant(2.0)), PublishReason.Polled);

            await WaitForAsync(() => !_data.Sent.IsEmpty, "the message");
            Assert.Equal(2, Json(Assert.Single(_data.Sent).Payload).GetProperty("Messages").GetArrayLength());
            Assert.Equal(2, publisher.Diagnostics.AverageValuesPerMessage);
        }

        [Fact]
        public async Task Events_do_not_wait_for_the_send_interval()
        {
            await using Publisher publisher = Create(s_plain with { SendInterval = TimeSpan.FromMinutes(5), MessageSize = 100_000 });
            publisher.Start();
            publisher.PublishEvent(DataSet("Severity", new Variant(500.0), isEvent: true));

            await WaitForAsync(() => !_data.Sent.IsEmpty, "the event");
            Assert.Equal(1, publisher.Diagnostics.Events);
        }

        [Fact]
        public async Task A_full_message_is_sent_and_a_value_that_is_too_large_dropped()
        {
            await using (Publisher publisher = Create(s_plain with { SendInterval = TimeSpan.FromMinutes(5), MessageSize = 1024 }))
            {
                publisher.Start();
                publisher.Publish(DataSet("large", new Variant(new string('x', 2000))), PublishReason.Polled);
                for (int i = 0; i < 6; i++)
                {
                    publisher.Publish(DataSet("pressure", new Variant((double)i)), PublishReason.Polled);
                }

                await WaitForAsync(() => !_data.Sent.IsEmpty, "a full message");
                Assert.Equal(1, publisher.Diagnostics.TooLarge);
            }

            Assert.True(_data.Sent.Count > 1);
            Assert.All(_data.Sent, m => Assert.True(m.Payload.Length <= 1024));
            Assert.Equal([0, 1, 2, 3, 4, 5], Values(_data));
        }

        [Fact]
        public async Task Values_are_dropped_and_counted_when_the_queue_is_full()
        {
            await using Publisher publisher = Create(s_plain with { QueueCapacity = 2 });
            for (int i = 0; i < 5; i++)
            {
                publisher.Publish(DataSet("pressure", new Variant((double)i)), PublishReason.Polled);
            }

            Assert.Equal(2, publisher.QueueCount);
            Assert.Equal(2, publisher.Diagnostics.Enqueued);
            Assert.Equal(3, publisher.Diagnostics.EnqueueFailures);
        }

        [Fact]
        public async Task Messages_are_stored_while_the_broker_is_away_and_sent_when_it_is_back()
        {
            await using Publisher publisher = Create();
            _data.IsConnected = false;
            publisher.Start();
            publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
            publisher.Publish(DataSet("pressure", new Variant(2.0)), PublishReason.Polled);
            await WaitForAsync(() => publisher.Store.Count == 2, "the stored messages");
            Assert.Equal(2, publisher.Diagnostics.SendFailures);

            _data.IsConnected = true;
            await publisher.TickAsync(DateTime.UtcNow, default);
            await WaitForAsync(() => publisher.Store.Count == 0, "the store to empty");
            Assert.Equal([1, 2], Values(_data));
        }

        [Fact]
        public async Task A_sent_message_takes_the_stored_ones_along()
        {
            await using Publisher publisher = Create();
            publisher.Store.Add("""{"Messages":[]}"""u8.ToArray());
            publisher.Start();
            publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);

            await WaitForAsync(() => _data.Sent.Count == 2, "both messages");
            Assert.Equal([1], Values(_data));
        }

        [Fact]
        public async Task What_is_queued_when_stopping_is_kept_for_the_next_start()
        {
            _data.IsConnected = false;
            await using (Publisher publisher = Create(s_plain with { SendInterval = TimeSpan.FromMinutes(5), MessageSize = 100_000 }))
            {
                publisher.Start();
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.Publish(DataSet("speed", new Variant(2.0)), PublishReason.Polled);
            }

            Assert.Equal(1, new MessageStore(_folder.Path, 1000).Count);
        }

        [Fact]
        public async Task Values_are_stored_when_the_broker_does_not_answer_while_stopping()
        {
            _data.Hold = new TaskCompletionSource().Task;
            await using (Publisher publisher = Create(s_plain with { MessageSize = 1024 }))
            {
                publisher.Start();
                for (int i = 0; i < 8; i++)
                {
                    publisher.Publish(DataSet("pressure", new Variant((double)i)), PublishReason.Polled);
                }
            }

            _data.Hold = Task.CompletedTask;
            var store = new MessageStore(_folder.Path, 1_000_000);
            await store.ForwardAsync(payload => _data.PublishAsync(new BrokerMessage("data", payload), default), default);
            Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Values(_data).Order());
        }

        [Fact]
        public async Task Heartbeats_repeat_values_that_do_not_change()
        {
            await using (Publisher publisher = Create(s_plain with { HeartbeatInterval = TimeSpan.FromSeconds(10), MetadataInterval = TimeSpan.Zero }, () => [DataSet("serial", new Variant(7.0))]))
            {
                publisher.Start();
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                await publisher.TickAsync(DateTime.UtcNow.AddSeconds(5), default);
                await publisher.TickAsync(DateTime.UtcNow.AddSeconds(11), default);
            }

            Assert.Equal([1, 1], Values(_data));
            Assert.Equal([7], Values(_data, "serial"));
        }

        [Fact]
        public async Task Constants_are_repeated_with_the_metadata()
        {
            await using (Publisher publisher = Create(s_plain with { MetadataInterval = TimeSpan.FromSeconds(30) }, () => [DataSet("serial", new Variant(7.0))]))
            {
                publisher.Start();
                await publisher.TickAsync(DateTime.UtcNow.AddSeconds(31), default);
                await publisher.TickAsync(DateTime.UtcNow.AddSeconds(32), default);
            }

            Assert.Equal([7, 7], Values(_data, "serial"));
        }

        [Fact]
        public async Task Paused_nodes_are_not_published()
        {
            string paused = $"nsu={FakeDataSource.Namespace};s=pressure";
            await using (Publisher publisher = Create(isPaused: node => node == paused))
            {
                publisher.Start();
                publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                publisher.PublishEvent(DataSet("pressure", new Variant(1.0), isEvent: true));
                publisher.Publish(DataSet("speed", new Variant(2.0)), PublishReason.Polled);
                Assert.Equal(1, publisher.WriterCount);
            }

            Assert.Empty(Values(_data));
            Assert.Equal([2], Values(_data, "speed"));
        }

        [Fact]
        public async Task Values_put_together_from_several_readings_are_published_once()
        {
            await using (Publisher publisher = Create())
            {
                publisher.Start();
                for (int i = 0; i < 3; i++)
                {
                    publisher.PublishLater("node", () => DataSet("speed", new Variant(3.0)));
                }

                publisher.PublishLater("removed", () => null);
                publisher.PublishDeferred();
            }

            Assert.Equal([3], Values(_data, "speed"));
        }

        [Fact]
        public async Task Metadata_is_sent_once_per_node_and_repeated_at_its_interval()
        {
            PubSubSettings settings = s_plain with { SendMetadata = true, SendConnectionMessages = true, MetadataInterval = TimeSpan.FromSeconds(30) };
            await using Publisher publisher = Create(settings);
            publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
            await publisher.TickAsync(DateTime.UtcNow, default);
            await publisher.TickAsync(DateTime.UtcNow, default);
            Assert.Equal(["ua-metadata", "ua-connection"], Types(_metadata));
            Assert.All(_metadata.Sent, m => Assert.Equal("metadata", m.Topic));

            await publisher.TickAsync(DateTime.UtcNow.AddSeconds(31), default);
            Assert.Equal(["ua-metadata", "ua-connection", "ua-metadata"], Types(_metadata));

            publisher.RemoveAsset("pump");
            Assert.Equal(0, publisher.WriterCount);
            await publisher.TickAsync(DateTime.UtcNow.AddSeconds(90), default);
            Assert.Equal(3, _metadata.Sent.Count);
        }

        [Fact]
        public async Task Metadata_waits_for_its_broker()
        {
            await using Publisher publisher = Create(s_plain with { SendMetadata = true, SendConnectionMessages = true });
            publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
            _metadata.IsConnected = false;
            await publisher.TickAsync(DateTime.UtcNow, default);
            _metadata.IsConnected = true;
            _metadata.Failure = new InvalidOperationException("refused");
            await publisher.TickAsync(DateTime.UtcNow, default);
            Assert.Empty(_metadata.Sent);

            _metadata.Failure = null;
            await publisher.TickAsync(DateTime.UtcNow, default);
            Assert.Equal(["ua-metadata", "ua-connection"], Types(_metadata));
        }

        [Fact]
        public async Task Cloud_events_have_attributes_in_the_message_headers()
        {
            await using Publisher publisher = Create(s_plain with { SendMetadata = true, UseCloudEvents = true });
            publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
            await publisher.TickAsync(DateTime.UtcNow, default);

            BrokerMessage message = Assert.Single(_metadata.Sent);
            Assert.Equal("ua-metadata", message.CloudEvent["type"]);
            Assert.False(Json(message.Payload).TryGetProperty("MessageType", out _));
        }

        [Fact]
        public async Task Diagnostics_and_status_are_sent_at_their_interval()
        {
            PubSubSettings settings = s_plain with { SendStatusMessages = true, SendDiagnosticsMessages = true, DiagnosticsInterval = TimeSpan.FromSeconds(30), MessageSize = 100_000 };
            await using (Publisher publisher = Create(settings))
            {
                publisher.Start();
                await publisher.TickAsync(DateTime.UtcNow.AddSeconds(31), default);
            }

            Assert.Equal(["ua-status"], Types(_metadata));
            Assert.Equal([100], Values(_data, "QueueCapacity"));
            Assert.Single(_data.Sent, m => System.Text.Encoding.UTF8.GetString(m.Payload).Contains("\"SentMessages\"", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Diagnostics_have_the_names_and_types_of_ua_cloud_publisher()
        {
            PubSubSettings settings = s_plain with { SendDiagnosticsMessages = true, DiagnosticsInterval = TimeSpan.FromSeconds(30) };
            await using (var publisher = new Publisher(settings, new PubSubEncoder(CreateContext(), settings), _data, _metadata, new MessageStore(_folder.Path, 0))
            {
                CountSources = () => new PublishedSources(2, 3, 40)
            })
            {
                publisher.Diagnostics.CountSent(100, 4, TimeSpan.FromMilliseconds(7.5));
                publisher.Diagnostics.CountSent(201, 4, TimeSpan.FromMilliseconds(7.5));
                publisher.Start();
                await publisher.TickAsync(DateTime.UtcNow.AddSeconds(31), default);
            }

            Dictionary<string, (BuiltInType Type, string Value)> fields = _data.Sent
                .SelectMany(m => Json(m.Payload).GetProperty("Messages").EnumerateArray())
                .SelectMany(m => m.GetProperty("Payload").EnumerateObject())
                .ToDictionary(
                    f => f.Name,
                    f => ((BuiltInType)f.Value.GetProperty("Value").GetProperty("UaType").GetInt32(), f.Value.GetProperty("Value").GetProperty("Value").ToString()));

            Assert.Equal(
                [
                    ("ConnectedToBroker", BuiltInType.Boolean),
                    ("ConnectedToAltBroker", BuiltInType.Boolean),
                    ("NumOpcSessions", BuiltInType.Int32),
                    ("NumOpcSubscriptions", BuiltInType.Int32),
                    ("NumOpcMonitoredItems", BuiltInType.Int32),
                    ("QueueCapacity", BuiltInType.Int32),
                    ("QueueCount", BuiltInType.Int64),
                    ("EnqueueFailures", BuiltInType.Int64),
                    ("SentMessages", BuiltInType.Int64),
                    ("BrokerMessageSize", BuiltInType.Int64),
                    ("BrokerMessageLatency", BuiltInType.Int64),
                    ("BrokerMessagesSecond", BuiltInType.Float),
                    ("NumOpcMonitoredItemsSecond", BuiltInType.Float),
                    ("BrokerMessageSendFailures", BuiltInType.Int64),
                    ("StoredMessagesLeftToSend", BuiltInType.Int64),
                    ("CurrentWorkingSetMBs", BuiltInType.Int64)
                ],
                fields.Select(f => (f.Key, f.Value.Type)));
            Assert.Equal(["2", "3", "40"], new[] { "NumOpcSessions", "NumOpcSubscriptions", "NumOpcMonitoredItems" }.Select(n => fields[n].Value));
            Assert.Equal(["2", "150", "7"], new[] { "SentMessages", "BrokerMessageSize", "BrokerMessageLatency" }.Select(n => fields[n].Value));
        }

        [Fact]
        public async Task Only_a_metadata_broker_of_its_own_counts_as_the_alternative_broker()
        {
            await using Publisher separate = Create();
            Assert.True(separate.ConnectedToAltBroker);
            _metadata.IsConnected = false;
            Assert.False(separate.ConnectedToAltBroker);

            await using var shared = new Publisher(s_plain, new PubSubEncoder(CreateContext(), s_plain), _data, _data, new MessageStore(_folder.Path, 0));
            Assert.True(shared.ConnectedToBroker);
            Assert.False(shared.ConnectedToAltBroker);
        }

        [Fact]
        public async Task A_value_that_cannot_be_encoded_does_not_end_publishing()
        {
            await using (Publisher publisher = Create())
            {
                publisher.Start();
                publisher.Publish(DataSet("broken", new Variant(1.0)) with { Fields = [null] }, PublishReason.Always);
                publisher.Publish(DataSet("pressure", new Variant(2.0)), PublishReason.Polled);
            }

            Assert.Equal([2], Values(_data));
        }

        [Fact]
        public async Task A_node_keeps_its_writer_id_and_gets_one_of_its_own()
        {
            async Task<Dictionary<string, int>> GetIdsAsync()
            {
                var broker = new FakeBrokerClient();
                await using (var publisher = new Publisher(s_plain, new PubSubEncoder(CreateContext(), s_plain), broker, broker, new MessageStore(_folder.Path, 0)))
                {
                    publisher.Start();
                    publisher.Publish(DataSet("pressure", new Variant(1.0)), PublishReason.Polled);
                    publisher.Publish(DataSet("speed", new Variant(1.0)), PublishReason.Polled);
                }

                return broker.Sent.Select(m => Json(m.Payload).GetProperty("Messages")[0])
                    .ToDictionary(m => m.GetProperty("Payload").EnumerateObject().Single().Name, m => m.GetProperty("DataSetWriterId").GetInt32());
            }

            Dictionary<string, int> first = await GetIdsAsync();
            Assert.Equal(first, await GetIdsAsync());
            Assert.NotEqual(first["pressure"], first["speed"]);
        }

        [Fact]
        public async Task Colliding_writer_ids_are_moved_apart()
        {
            PubSubSettings settings = s_plain with { QueueCapacity = 2000, MessageSize = 1_000_000, SendInterval = TimeSpan.FromMilliseconds(1) };
            await using (Publisher publisher = Create(settings))
            {
                publisher.Start();
                for (int i = 0; i < 2000; i++)
                {
                    publisher.Publish(DataSet("node" + i, new Variant(1.0)), PublishReason.Always);
                }
            }

            List<int> ids = _data.Sent.SelectMany(m => Json(m.Payload).GetProperty("Messages").EnumerateArray()).Select(m => m.GetProperty("DataSetWriterId").GetInt32()).ToList();
            Assert.Equal(2000, ids.Distinct().Count());
        }

        [Fact]
        public void Rates_are_calculated_between_samples()
        {
            var diagnostics = new PublisherDiagnostics();
            Assert.Null(diagnostics.LastSentAt);
            Assert.Equal(0, diagnostics.AverageLatency);
            DateTime now = DateTime.UtcNow.AddSeconds(1);
            diagnostics.Sample(now);
            for (int i = 0; i < 150; i++)
            {
                diagnostics.CountSent(10, 4, TimeSpan.FromMilliseconds(3));
            }

            diagnostics.Sample(now.AddSeconds(10));
            diagnostics.Sample(now);

            Assert.Equal(15, diagnostics.MessagesPerSecond);
            Assert.Equal(60, diagnostics.ValuesPerSecond);
            Assert.Equal(3, diagnostics.AverageLatency, 3);
            Assert.Equal(1500, diagnostics.SentBytes);
            Assert.NotNull(diagnostics.LastSentAt);
        }
    }
}
