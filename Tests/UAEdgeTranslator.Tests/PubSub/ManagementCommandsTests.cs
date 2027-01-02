namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Xunit;
    using static PubSubTest;

    public sealed class ManagementCommandsTests : IAsyncLifetime
    {
        private const string Pressure = "nsu=" + FakeDataSource.Namespace + ";s=pressure";
        private const string Speed = "nsu=" + FakeDataSource.Namespace + ";s=speed";

        private readonly TemporaryFolder _folder = new();
        private readonly FakeDataSource _source = new();
        private readonly ControlDiagnostics _diagnostics = new();
        private readonly PausedNodes _paused;
        private readonly Publisher _publisher;

        public ManagementCommandsTests()
        {
            _paused = new PausedNodes(_folder.File("paused.json"));
            var settings = new PubSubSettings();
            var broker = new FakeBrokerClient();
            _publisher = new Publisher(settings, new PubSubEncoder(_source.MessageContext, settings), broker, broker, new MessageStore(_folder.File("store"), 1000))
            {
                CountSources = () => new PublishedSources(2, 3, 40)
            };

        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            await _publisher.DisposeAsync();
            _folder.Dispose();
        }

        private (List<string> Status, bool Success, JsonElement Response) Execute(string command, string message = "{}", bool publishing = true)
        {
            var commands = new ManagementCommands(_source, _paused, () => publishing ? _publisher : null, _diagnostics);
            (string response, bool success) = commands.Handle(command, Json(message), null).Value;
            JsonElement json = Json(response);
            Assert.Equal(success, json.GetProperty("Success").GetBoolean());
            return (JsonSerializer.Deserialize<List<string>>(json.GetProperty("Status").GetString()), success, json);
        }

        [Fact]
        public void Nodes_can_be_paused_and_resumed()
        {
            (List<string> status, bool success, JsonElement response) = Execute(
                "UnpublishNodes",
                """{"Command":"UnpublishNodes","CorrelationId":"abc","OpcNodes":[{"Id":"ns=1;s=pressure","OpcPublishingInterval":1000}]}""");
            Assert.True(success);
            Assert.Equal([$"Unpublishing node {Pressure} was successful."], status);
            Assert.Equal("abc", response.GetProperty("CorrelationId").GetString());
            Assert.Equal([Speed], Execute("GetPublishedNodes").Status);

            Assert.True(new PausedNodes(_folder.File("paused.json")).Contains(Pressure));

            Execute("publishnodes", $$"""{"opcevents":[{"ExpandedNodeId":"{{Pressure}}"}]}""");
            Assert.Equal([Pressure, Speed], Execute("GetPublishedNodes").Status);
        }

        [Fact]
        public void All_nodes_can_be_paused_and_resumed()
        {
            Execute("UnpublishAllNodes");
            Assert.Empty(Execute("GetPublishedNodes").Status);
            Assert.Equal(2, _paused.Count);

            Assert.Equal(["Publishing all nodes was successful."], Execute("PublishNodes").Status);
            Assert.Equal(0, _paused.Count);
        }

        [Theory]
        [InlineData("UnpublishNodes", "{}", "names no nodes")]
        [InlineData("UnpublishNodes", """{"OpcNodes":[{}]}""", "The NodeId is missing")]
        [InlineData("Dance", "{}", "The command Dance is not supported.")]
        public void A_command_that_fails_is_answered_with_the_reason(string command, string message, string expected)
        {
            (List<string> status, bool success, _) = Execute(command, message);

            Assert.False(success);
            Assert.Contains(expected, Assert.Single(status), StringComparison.Ordinal);
            Assert.Equal(1, _diagnostics.Failed);
        }

        [Fact]
        public void Info_is_the_diagnostics_object_of_ua_cloud_publisher()
        {
            var commands = new ManagementCommands(_source, _paused, () => _publisher, _diagnostics);
            (string response, bool success) = commands.Handle("getinfo", Json("{}"), null).Value;
            Assert.True(success);
            JsonElement info = Json(Json(response).GetProperty("Status").GetString());

            Assert.Equal(
                [
                    "PublisherStartTime", "ConnectedToBroker", "ConnectedToAltBroker", "ConnectedToCloudStorage",
                    "NumberOfOpcSessionsConnected", "NumberOfOpcSubscriptionsConnected", "NumberOfOpcMonitoredItemsMonitored",
                    "MonitoredItemsQueueCount", "EnqueueCount", "EnqueueFailureCount", "NumberOfEvents", "MissedSendIntervalCount",
                    "TooLargeCount", "SentBytes", "SentMessages", "SentLastTime", "FailedMessages", "AverageMessageLatency",
                    "AverageNotificationsInBrokerMessage", "StoredMessagesCount"
                ],
                info.EnumerateObject().Select(p => p.Name));
            Assert.Equal(40, info.GetProperty("NumberOfOpcMonitoredItemsMonitored").GetInt32());
            Assert.True(info.GetProperty("ConnectedToBroker").GetBoolean());
            Assert.Equal(info.GetProperty("PublisherStartTime").GetDateTime(), info.GetProperty("SentLastTime").GetDateTime());

            Assert.Equal(["Publishing is not enabled."], Execute("GetInfo", publishing: false).Status);
            Assert.Empty(Execute("GetPublishedNodes", publishing: false).Status);
        }

        [Fact]
        public void Outdated_commands_are_discarded()
        {
            var commands = new ManagementCommands(_source, _paused, () => null, _diagnostics);

            Assert.Null(commands.Handle("UnpublishAllNodes", Json("""{"TimeStamp":"2020-01-01T00:00:00Z"}"""), null));
            Assert.Null(commands.Handle("UnpublishAllNodes", Json("{}"), DateTime.UtcNow.AddMinutes(-1)));
            Assert.Equal(0, _paused.Count);
            Assert.Equal(2, _diagnostics.Discarded);
        }

        [Theory]
        [InlineData("commands", """{"command":"GetInfo"}""", "GetInfo")]
        [InlineData("$iothub/methods/POST/GetInfo/?$rid=1", "{}", "GetInfo")]
        [InlineData("plant.getinfo", "[]", "getinfo")]
        [InlineData("commands", "{}", null)]
        [InlineData("commands", "7", null)]
        public void The_command_is_in_the_message_or_in_the_topic(string topic, string message, string expected)
        {
            Assert.Equal(expected, ManagementCommands.FindCommand(topic, Json(message)));
        }

        [Fact]
        public void A_long_status_is_cropped()
        {
            string cropped = ManagementCommands.Crop(Enumerable.Range(0, 5000).Select(i => $"{Pressure}{i}").ToList());

            Assert.True(Encoding.UTF8.GetByteCount(cropped) <= ManagementCommands.MaxStatusLength);
            Assert.Contains("cropped", JsonSerializer.Deserialize<List<string>>(cropped)[^1], StringComparison.Ordinal);
        }

        [Fact]
        public void An_unreadable_list_of_paused_nodes_pauses_nothing()
        {
            Directory.CreateDirectory(_folder.Path);
            File.WriteAllText(_folder.File("broken.json"), "{");

            Assert.Equal(0, new PausedNodes(_folder.File("broken.json")).Count);
        }
    }
}
