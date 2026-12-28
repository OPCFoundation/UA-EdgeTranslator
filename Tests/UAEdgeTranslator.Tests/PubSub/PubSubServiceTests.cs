namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using Xunit;
    using static PubSubTest;

    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class PubSubServiceTests : IDisposable
    {
        private readonly TemporaryFolder _folder = new();
        private readonly string _previousDirectory = Directory.GetCurrentDirectory();
        private readonly FakeDataSource _source = new();
        private readonly List<FakeBrokerClient> _clients = [];

        public PubSubServiceTests()
        {
            Directory.CreateDirectory(_folder.Path);
            Directory.SetCurrentDirectory(_folder.Path);
        }

        public void Dispose()
        {
            Directory.SetCurrentDirectory(_previousDirectory);
            _folder.Dispose();
        }

        private PubSubService Create() => new(() => _source, (options, name, _) =>
        {
            var client = new FakeBrokerClient(options, name);
            _clients.Add(client);
            return client;
        });

        [Fact]
        public async Task Nothing_runs_until_a_feature_is_enabled()
        {
            using var environment = new PubSubEnvironment(("PUBSUB_DATA_BROKER_URL", "broker.local"));
            await using PubSubService service = Create();
            await service.RestartAsync();

            Assert.Empty(_clients);
            Assert.Null(service.Publisher);
            Assert.Null(service.PublisherDiagnostics);
            Assert.Null(service.ControlDiagnostics);
            Assert.Null(service.ConfigurationError);
            Assert.All(service.GetPathStatus(), p => Assert.False(p.IsActive || p.IsConnected));
            Assert.Equal(0, service.QueueCount + service.PublishedNodeCount + service.StoredMessageCount + service.DroppedMessageCount + service.PausedNodeCount);
        }

        [Fact]
        public async Task Enabled_features_without_a_broker_say_so()
        {
            using var environment = new PubSubEnvironment(("PUBLISHING_ENABLED", "1"), ("CONTROL_ENABLED", "1"));
            await using PubSubService service = Create();
            await service.RestartAsync();

            Assert.Contains("no data broker", service.ConfigurationError, StringComparison.Ordinal);
            Assert.Contains("no command broker", service.ConfigurationError, StringComparison.Ordinal);
            Assert.Empty(_clients);
        }

        [Fact]
        public async Task A_broker_that_cannot_be_created_is_reported()
        {
            using var environment = new PubSubEnvironment(("PUBLISHING_ENABLED", "1"), ("PUBSUB_DATA_BROKER_URL", "broker.local"));
            await using var service = new PubSubService(() => _source, (_, _, _) => throw new InvalidOperationException("bad options"));
            await service.RestartAsync();

            Assert.Contains("bad options", service.ConfigurationError, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Paths_with_the_same_broker_share_a_connection()
        {
            using var environment = new PubSubEnvironment(
                ("PUBLISHING_ENABLED", "1"),
                ("CONTROL_ENABLED", "1"),
                ("PUBSUB_PUBLISHER_NAME", "line1"),
                ("PUBSUB_DATA_BROKER_URL", "broker.local"),
                ("PUBSUB_RESPONSES_BROKER_URL", "broker.local"),
                ("PUBSUB_RESPONSES_USERNAME", "other"));
            await using (PubSubService service = Create())
            {
                await service.RestartAsync();

                Assert.Equal(["line1", "line1-2"], _clients.Select(c => c.ClientName));
                Assert.All(_clients, c => Assert.True(c.IsStarted));
                Assert.Equal(["line1.commands"], _clients[0].Topics);
                Assert.All(service.GetPathStatus(), p => Assert.True(p.IsActive && p.IsConnected));

                await service.RestartAsync();
                Assert.Equal(4, _clients.Count);
                Assert.True(_clients[0].IsDisposed && _clients[1].IsDisposed);
            }

            Assert.All(_clients, c => Assert.True(c.IsDisposed));
        }

        [Fact]
        public async Task Commands_are_answered_on_the_path_for_responses()
        {
            using var environment = new PubSubEnvironment(
                ("CONTROL_ENABLED", "1"),
                ("PUBSUB_COMMANDS_BROKER_URL", "commands.local"),
                ("PUBSUB_RESPONSES_BROKER_URL", "responses.local"),
                ("PUBSUB_RESPONSES_TOPIC", "answers"));
            await using PubSubService service = Create();
            await service.RestartAsync();
            FakeBrokerClient commands = _clients.Single(c => c.Options.Host == "commands.local");
            FakeBrokerClient responses = _clients.Single(c => c.Options.Host == "responses.local");
            string read = $$$"""{"MessageType":"ua-action-request","Messages":[{"ActionTargetId":1,"Payload":{"NodeId":"nsu={{{FakeDataSource.Namespace}}};s=pressure"}}]}""";

            commands.Receive("commands", read);
            await WaitForAsync(() => responses.Sent.Count == 1, "the first response");
            commands.Receive("commands", read.Replace("\"Messages\"", "\"ResponseAddress\":\"mine\",\"Messages\"", StringComparison.Ordinal));
            await WaitForAsync(() => responses.Sent.Count == 2, "the second response");
            commands.Receive("commands", """{"Command":"UnpublishAllNodes"}""", replyTo: "inbox");
            await WaitForAsync(() => commands.Sent.Count == 1, "the third response");
            commands.Receive("$iothub/methods/POST/GetInfo/?$rid=5", string.Empty);
            commands.Receive("$iothub/methods/POST/UnpublishNodes/?$rid=6", string.Empty);
            await WaitForAsync(() => responses.Sent.Count == 4, "the last response");

            Assert.Equal(["answers", "mine", "answers/200/?$rid=5", "answers/500/?$rid=6"], responses.Sent.Select(m => m.Topic));
            Assert.Equal("inbox", commands.Sent.Single().Topic);
            Assert.Equal("42.5", Json(responses.Sent.First().Payload).GetProperty("Messages")[0].GetProperty("Payload").GetProperty("Result").GetString());
            Assert.Equal(5, service.ControlDiagnostics.Received);
            Assert.Equal(4, service.ControlDiagnostics.Succeeded);
            Assert.Equal(2, service.PausedNodeCount);
            service.ResumeAllNodes();
            Assert.Equal(0, service.PausedNodeCount);
        }

        [Fact]
        public async Task Messages_that_are_no_commands_are_discarded()
        {
            using var environment = new PubSubEnvironment(("CONTROL_ENABLED", "1"), ("PUBSUB_COMMANDS_BROKER_URL", "commands.local"));
            await using PubSubService service = Create();
            await service.RestartAsync();
            FakeBrokerClient broker = Assert.Single(_clients);

            broker.Receive("commands", "not json");
            broker.Receive("commands", """{"MessageType":"ua-action-response"}""");
            await WaitForAsync(() => service.ControlDiagnostics.Discarded == 2, "both messages to be discarded");
            Assert.Empty(broker.Sent);

            broker.Failure = new InvalidOperationException("refused");
            broker.Receive("commands", """{"Command":"GetInfo"}""");
            await WaitForAsync(() => service.ControlDiagnostics.ResponseFailures == 1, "the response to fail");
        }

        [Fact]
        public async Task Commands_that_come_in_faster_than_they_are_executed_are_limited()
        {
            using var environment = new PubSubEnvironment(("CONTROL_ENABLED", "1"), ("PUBSUB_COMMANDS_BROKER_URL", "commands.local"));
            var hold = new TaskCompletionSource<DataValue>();
            _source.Read = (_, token) => hold.Task.WaitAsync(token);
            await using PubSubService service = Create();
            await service.RestartAsync();
            for (int i = 0; i < 1100; i++)
            {
                _clients[0].Receive("commands", """{"MessageType":"ua-action-request","Messages":[{"ActionTargetId":1,"Payload":{"NodeId":"i=1"}}]}""");
            }

            Assert.InRange(service.ControlDiagnostics.Discarded, 99, 100);
        }

        [Fact]
        public async Task Publishing_starts_with_the_constants_and_keeps_unsent_messages()
        {
            using var environment = new PubSubEnvironment(
                ("PUBLISHING_ENABLED", "1"),
                ("PUBLISHING_SEND_INTERVAL", "0"),
                ("PUBSUB_DATA_BROKER_URL", "broker.local"),
                ("PUBSUB_DATA_TOPIC", "plant"));
            _source.Constants.Add(DataSet("serial", new Variant(7)));
            await using (PubSubService service = Create())
            {
                await service.RestartAsync();
                await WaitForAsync(() => _clients[0].Sent.Any(m => m.Topic == "plant"), "the constant");
                Assert.Contains("serial", Encoding.UTF8.GetString(_clients[0].Sent.First(m => m.Topic == "plant").Payload), StringComparison.Ordinal);
                Assert.Equal(1, service.PublishedNodeCount);

                _clients[0].IsConnected = false;
                service.Publisher.Publish(DataSet("pressure", new Variant(1)), PublishReason.Polled);
                await WaitForAsync(() => service.StoredMessageCount == 1, "the message to be stored");
            }

            Assert.Single(Directory.GetFiles(Path.Combine(_folder.Path, "settings", "unsent-messages")));
        }

        [Fact]
        public async Task A_service_that_was_stopped_does_not_start_again()
        {
            using var environment = new PubSubEnvironment(("CONTROL_ENABLED", "1"), ("PUBSUB_COMMANDS_BROKER_URL", "commands.local"));
            PubSubService service = Create();
            PubSubService.Current = service;
            await PubSubService.StopCurrentAsync();
            Assert.Null(PubSubService.Current);

            await service.RestartAsync();
            Assert.Empty(_clients);
            await PubSubService.StopCurrentAsync();
        }
    }
}
