namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Edge.Translator.PubSub;
    using Opc.Ua.Edge.Translator.Tests.Integration;
    using System;
    using System.Collections;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Xunit;
    using static PubSubTest;

    /// <summary>
    /// Publishing and Control with the assets of a running translator: what the drivers read
    /// reaches the broker, and commands from the broker reach the drivers.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class PubSubAssetTests : IAsyncLifetime
    {
        private const BindingFlags _privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        private readonly PubSubEnvironment _environment = new(
            ("PUBLISHING_ENABLED", "1"),
            ("CONTROL_ENABLED", "1"),
            ("PUBSUB_DATA_BROKER_URL", "broker.local"),
            ("PUBLISHING_SEND_INTERVAL", "0"),
            ("PUBLISHING_DIAGNOSTICS_MESSAGES", "0"));

        private OpcUaServerFixture _fixture;
        private FakeBrokerClient _client;
        private int _requests;

        private static UANodeManager Manager => UANodeManager.Instance;

        public Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();

            // The assets get connected drivers only with it; the fixture restores the setting.
            Environment.SetEnvironmentVariable("DISABLE_ASSET_CONNECTION_TEST", null);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            await PubSubService.StopCurrentAsync().ConfigureAwait(false);
            await _fixture.DisposeAsync().ConfigureAwait(false);
            _environment.Dispose();
        }

        private async Task StartAsync()
        {
            var service = new PubSubService(() => Manager, (options, name, _) => _client = new FakeBrokerClient(options, name));
            PubSubService.Current = service;
            await service.RestartAsync().ConfigureAwait(false);
            Assert.Null(service.ConfigurationError);
        }

        private static async Task<MockAsset> OnboardAsync(string name, string affordances)
        {
            await Manager.ImportWoTFileAsync(name + ".jsonld", $$"""
                {
                  "@context": [ "https://www.w3.org/2022/wot/td/v1.1" ],
                  "id": "urn:{{name}}",
                  "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
                  "security": [ "nosec_sc" ],
                  "@type": [ "Thing" ],
                  "name": "{{name}}",
                  "title": "{{name}}",
                  "base": "mock://127.0.0.1:1234/1",
                  {{affordances}}
                }
                """).ConfigureAwait(false);
            return FindMock(Assets()[name]);
        }

        // The asset may be shared with the registry, which wraps it.
        private static MockAsset FindMock(IAsset asset) =>
            asset as MockAsset ?? asset.GetType().GetFields(_privateInstance).Select(f => f.GetValue(asset)).OfType<IAsset>().Select(FindMock).First(a => a != null);

        private static ConcurrentDictionary<string, IAsset> Assets() => (ConcurrentDictionary<string, IAsset>)Field("_assets");

        private static object Field(string name) => typeof(UANodeManager).GetField(name, _privateInstance).GetValue(Manager);

        private static object Invoke(string name, params object[] arguments) =>
            typeof(UANodeManager).GetMethod(name, _privateInstance).Invoke(Manager, arguments);

        private static BaseDataVariableState Variable(string id) => ((ConcurrentDictionary<string, BaseDataVariableState>)Field("_uaVariables"))[id];

        private static string Id(NodeId nodeId) => PublishedNodeId.Format(nodeId, Manager.Server.NamespaceUris);

        /// <summary>The published fields of the given name, as (value, data set message), in the order they were sent.</summary>
        private List<(JsonElement Value, JsonElement Message)> Published(string field) => _client.Sent
            .Where(m => m.Topic.EndsWith(".data", StringComparison.Ordinal))
            .Select(m => Json(m.Payload))
            .SelectMany(m => m.GetProperty("Messages").EnumerateArray())
            .Where(m => m.GetProperty("Payload").TryGetProperty(field, out JsonElement value) && value.GetProperty("Value").TryGetProperty("Value", out _))
            .Select(m => (m.GetProperty("Payload").GetProperty(field).GetProperty("Value").GetProperty("Value"), m))
            .ToList();

        private async Task<JsonElement> WaitForFieldAsync(string field, Func<JsonElement, bool> isExpected)
        {
            try
            {
                await WaitForAsync(() => Published(field).Any(p => isExpected(p.Value)), field).ConfigureAwait(false);
            }
            catch (Xunit.Sdk.XunitException ex)
            {
                throw new InvalidOperationException(ex.Message + " Sent: " + string.Join("\n", _client.Sent.Select(m => System.Text.Encoding.UTF8.GetString(m.Payload))), ex);
            }

            return Published(field).First(p => isExpected(p.Value)).Message;
        }

        private async Task<(uint Status, string Result, string Error)> CommandAsync(int target, string payload)
        {
            string requestor = $"r{++_requests}";
            _client.Receive("commands", $$"""{"MessageId":"1","MessageType":"ua-action-request","RequestorId":"{{requestor}}","Messages":[{"ActionTargetId":{{target}},"Payload":{{payload}}}]}""");
            JsonElement? response = null;
            await WaitForAsync(
                () => (response = _client.Sent
                    .Where(m => m.Topic.EndsWith(".responses", StringComparison.Ordinal))
                    .Select(m => (JsonElement?)Json(m.Payload))
                    .FirstOrDefault(r => r.Value.GetProperty("RequestorId").GetString() == requestor)) != null,
                "the response").ConfigureAwait(false);

            JsonElement message = response.Value.GetProperty("Messages")[0];
            JsonElement answer = message.GetProperty("Payload");
            return (
                message.TryGetProperty("Status", out JsonElement status) ? status.GetUInt32() : 0,
                answer.TryGetProperty("Result", out JsonElement result) ? result.GetString() : null,
                answer.TryGetProperty("Error", out JsonElement error) ? error.GetString() : null);
        }

        private Task<(uint Status, string Result, string Error)> ReadAsync(string nodeId) => CommandAsync(1, $$"""{"NodeId":"{{nodeId}}"}""");

        private Task<(uint Status, string Result, string Error)> WriteAsync(string nodeId, string value) =>
            CommandAsync(3, $$"""{"NodeId":"{{nodeId}}","ValueToWrite":{{value}}}""");

        [Fact]
        public async Task Everything_of_a_wot_file_is_published()
        {
            await StartAsync();
            MockAsset asset = await OnboardAsync("line", """
                "properties": {
                  "speed": { "type": "integer", "description": "How fast", "forms": [ { "href": "1", "pollingTime": 100 } ] },
                  "maker": { "type": "string", "const": "Contoso" }
                },
                "events": {
                  "tripped": { "data": { "type": "boolean" }, "forms": [ { "href": "2", "pollingTime": 100 } ] }
                }
                """);
            asset.Seed("line:speed", 7);
            asset.Seed("line:tripped", true);

            JsonElement message = await WaitForFieldAsync("speed", v => v.ValueKind == JsonValueKind.String && v.GetString() == "7");
            Assert.Equal(8, message.GetProperty("Payload").GetProperty("speed").GetProperty("Value").GetProperty("UaType").GetInt32());
            await WaitForFieldAsync("maker", v => v.GetString() == "Contoso");
            await WaitForFieldAsync("tripped", v => v.ValueKind == JsonValueKind.True);

            asset.Seed("line:speed", 8);
            await WaitForFieldAsync("speed", v => v.GetString() == "8");

            IPubSubDataSource source = Manager;
            string[] ids = [.. new[] { "speed", "maker", "tripped" }.Select(n => Id(Variable("line:" + n).NodeId))];
            Assert.All(ids, id => Assert.Contains(id, source.GetPublishableNodes()));
            PublishedDataSet constant = Assert.Single(source.GetConstants());
            Assert.Equal(("line", "urn:UAEdgeTranslatorTest"), (constant.AssetName, constant.ApplicationUri));

            Assert.True(ServiceResult.IsGood(await Manager.DeleteAssetByNameAsync("line")));
            Assert.All(ids, id => Assert.DoesNotContain(id, source.GetPublishableNodes()));
            Assert.Empty(source.GetConstants());
            Assert.Equal(0, PubSubService.Current.PublishedNodeCount);
        }

        [Fact]
        public async Task Connected_assets_and_their_polling_groups_are_counted()
        {
            await StartAsync();
            Assert.Equal(default, PubSubService.Current.Publisher.CountSources());
            MockAsset line = await OnboardAsync("line", """
                "properties": {
                  "speed": { "type": "integer", "forms": [ { "href": "1", "pollingTime": 1000 } ] },
                  "force": { "type": "integer", "forms": [ { "href": "2", "pollingTime": 1000 } ] },
                  "level": { "type": "integer", "forms": [ { "href": "3", "pollingTime": 5000 } ] }
                }
                """);
            await OnboardAsync("plate", """ "properties": { "maker": { "type": "string", "const": "Contoso" } } """);
            Assert.Equal(new PublishedSources(2, 3, 4), PubSubService.Current.Publisher.CountSources());

            PubSubService.Current.Paused.Pause([Id(Variable("line:speed").NodeId)]);
            Assert.Equal(new PublishedSources(2, 3, 3), PubSubService.Current.Publisher.CountSources());
            PubSubService.Current.Paused.ResumeAll();

            // Both assets have the same address, so they share a connection.
            await line.DisconnectAsync();
            Assert.Equal(new PublishedSources(0, 0, 4), PubSubService.Current.Publisher.CountSources());
        }

        [Fact]
        public async Task The_asset_name_can_be_part_of_the_field_name()
        {
            Environment.SetEnvironmentVariable("PUBLISHING_INCLUDE_ASSET_NAME", "1");
            await StartAsync();
            await OnboardAsync("line", """ "properties": { "maker": { "type": "string", "const": "Contoso" } } """);

            await WaitForFieldAsync("line.maker", v => v.GetString() == "Contoso");
        }

        [Fact]
        public async Task Commands_read_and_write_the_values_of_an_asset()
        {
            await StartAsync();
            MockAsset asset = await OnboardAsync("line", """
                "properties": {
                  "speed": { "type": "integer", "uav:mapToType": "nsu=http://opcfoundation.org/UA/;i=4", "forms": [ { "href": "1", "pollingTime": 100 } ] },
                  "level": { "type": "number", "forms": [ { "href": "2", "pollingTime": 100 } ] },
                  "fixed": { "type": "integer", "readOnly": true, "forms": [ { "href": "3", "pollingTime": 100 } ] },
                  "maker": { "type": "string", "const": "Contoso" }
                }
                """);
            string speed = Id(Variable("line:speed").NodeId);
            string maker = Id(Variable("line:maker").NodeId);

            // The driver gets the value in the DataType of the Variable.
            Assert.Equal((0u, null), Outcome(await WriteAsync(speed, """{"UaType":6,"Value":12}""")));
            Assert.Contains(asset.Writes, w => w.TagName == "line:speed" && Convert.ToInt32(w.Value, System.Globalization.CultureInfo.InvariantCulture) == 12);
            await WaitForFieldAsync("speed", v => v.ValueKind == JsonValueKind.Number && v.GetInt32() == 12);
            Assert.Equal("12", (await ReadAsync(speed)).Result);
            Assert.Equal("Contoso", (await ReadAsync(maker)).Result);
            Assert.Equal((0u, null), Outcome(await WriteAsync(Id(Variable("line:level").NodeId), """{"UaType":6,"Value":3}""")));

            Assert.Equal(StatusCodes.BadTypeMismatch, (await WriteAsync(speed, """{"UaType":6,"Value":70000}""")).Status);
            Assert.Equal(StatusCodes.BadTypeMismatch, (await WriteAsync(speed, """{"UaType":11,"Value":1.5}""")).Status);
            Assert.Equal(StatusCodes.BadTypeMismatch, (await WriteAsync(speed, """{"UaType":12,"Value":"fast"}""")).Status);
            Assert.Equal(StatusCodes.BadNotWritable, (await WriteAsync(maker, """{"UaType":12,"Value":"Fabrikam"}""")).Status);
            Assert.Equal(StatusCodes.BadNotWritable, (await WriteAsync(Id(Variable("line:fixed").NodeId), """{"UaType":8,"Value":1}""")).Status);
            Assert.Equal(2, asset.Writes.Count);

            // Only the nodes of assets can be reached, not those of the server.
            Assert.Equal(StatusCodes.BadNodeIdUnknown, (await ReadAsync("i=2256")).Status);
            Assert.Equal(StatusCodes.BadNodeIdUnknown, (await WriteAsync("i=2256", """{"UaType":6,"Value":1}""")).Status);

            // The history of this asset is not kept.
            Assert.Equal(StatusCodes.BadHistoryOperationUnsupported, (await CommandAsync(2, $$"""{"NodeId":"{{speed}}"}""")).Status);

            static (uint, string) Outcome((uint Status, string Result, string Error) response) => (response.Status, response.Error);
        }

        [Fact]
        public async Task Commands_call_the_actions_of_an_asset()
        {
            await StartAsync();
            MockAsset asset = await OnboardAsync("line", """
                "properties": { "speed": { "type": "integer", "forms": [ { "href": "1", "pollingTime": 1000 } ] } },
                "actions": {
                  "start": { "input": { "type": "object", "properties": { "speed": { "type": "integer" } } }, "forms": [ { "href": "/start", "type": "xsd:string" } ] }
                }
                """);
            var children = new List<BaseInstanceState>();
            NodeState parent = Variable("line:speed").Parent;
            parent.GetChildren(Manager.SystemContext, children);
            MethodState start = children.OfType<MethodState>().First(m => m.BrowseName.Name == "start");

            var (status, result, error) = await CallAsync(parent.NodeId, start.NodeId, """{"UaType":6,"Value":5}""");
            (string action, IList<object> inputs) = Assert.Single(asset.Actions);
            Assert.Equal(("start", 5L), (action, Assert.Single(inputs)));

            // Only "ok" and "success" count as success, so the answer of the driver is the error.
            Assert.Equal(StatusCodes.Bad, status);
            Assert.Null(result);
            Assert.Contains("mock:start:ok", error, StringComparison.Ordinal);

            Assets()["line"] = new SucceedingAsset();
            try
            {
                Assert.Equal((0u, "started,5", null), await CallAsync(parent.NodeId, start.NodeId, """{"UaType":8,"Value":5}"""));
                Assert.Equal(
                    (0u, "started,6", null),
                    await CommandAsync(4, $$"""{"MethodNodeId":"{{Id(start.NodeId)}}","Arguments":[{"UaType":8,"Value":6}]}"""));
            }
            finally
            {
                Assets()["line"] = asset;
            }

            Assert.Equal(StatusCodes.BadMethodInvalid, (await CallAsync(ObjectIds.Server, start.NodeId, """{"UaType":6,"Value":5}""")).Status);
            Assert.NotEqual(0u, (await CallAsync(parent.NodeId, start.NodeId, string.Empty)).Status);

            // The Methods that manage the translator are no actions.
            ushort wotCon = (ushort)Manager.Server.NamespaceUris.GetIndex("http://opcfoundation.org/UA/WoT-Con/");
            Assert.Equal(StatusCodes.BadNodeIdUnknown, (await CallAsync(new NodeId(31u, wotCon), new NodeId(32u, wotCon), """{"UaType":12,"Value":"x"}""")).Status);
            Assert.Single(asset.Actions);
        }

        private Task<(uint Status, string Result, string Error)> CallAsync(NodeId parent, NodeId method, string arguments) =>
            CommandAsync(4, $$"""{"ParentNodeId":"{{Id(parent)}}","MethodNodeId":"{{Id(method)}}","Arguments":[{{arguments}}]}""");

        private sealed class SucceedingAsset : IAsset
        {
            public bool IsConnected => true;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            public string GetRemoteEndpoint() => "127.0.0.1";

            public Task ConnectAsync(string ipAddress, int port, System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task DisconnectAsync(System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<object> ReadAsync(AssetTag tag, System.Threading.CancellationToken cancellationToken = default) => Task.FromResult<object>(1);

            public Task WriteAsync(AssetTag tag, object value, System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, System.Threading.CancellationToken cancellationToken = default) =>
                Task.FromResult(AssetActionResult.Success("done", ["started", .. inputArgs]));
        }

        [Fact]
        public async Task Alarms_are_published_and_can_be_acknowledged_with_a_command()
        {
            await StartAsync();
            var source = new BaseObjectState(parent: null) { NodeId = new NodeId("boiler-alarms", 2), BrowseName = new QualifiedName("Alarms", 2), DisplayName = new LocalizedText("Alarms") };
            ((ConcurrentDictionary<string, BaseObjectState>)Field("_eventSources"))["boiler"] = source;

            Invoke("ReportAlarm", "boiler", new AlarmEvent
            {
                Source = "Boiler",
                ConditionName = "HighTemp",
                Severity = 700,
                Message = "too hot",
                Comment = "again",
                Enabled = true,
                Active = true,
                EventId = [1, 2, 3],
                Attributes = new Dictionary<string, object> { ["Area"] = "North", ["Message"] = "duplicate", ["Odd"] = new Uri("http://x/"), [""] = 1 }
            });
            Invoke("ReportAlarm", "boiler", new AlarmEvent { EventType = "DeviceFailureEventType", Source = "Pump", Message = "failed", Severity = 900 });

            JsonElement message = await WaitForFieldAsync("Condition", v => v.GetString() == "HighTemp");
            Assert.False(message.TryGetProperty("Timestamp", out _));
            JsonElement fields = message.GetProperty("Payload");
            Assert.Equal("Enabled, Active, Unacknowledged", Text("State"));
            Assert.Equal("too hot", Text("Message"));
            Assert.Equal("again", Text("Comment"));
            Assert.Equal("North", Text("Area"));
            Assert.Equal("http://x/", Text("Odd"));
            Assert.Equal("AQID", Text("EventId"));

            JsonElement failure = await WaitForFieldAsync("Type", v => v.GetString() == "DeviceFailureEventType");
            Assert.False(failure.GetProperty("Payload").TryGetProperty("ConditionId", out _));

            // The Methods are those of the type, as an OPC UA client would call them.
            var (status, _, error) = await CommandAsync(4, $$$"""
                {"ParentNodeId":"{{{Text("ConditionId")}}}","MethodNodeId":"i=9111","Arguments":[{"UaType":15,"Value":"{{{Text("EventId")}}}"},{"UaType":21,"Value":{"Text":"seen"}}]}
                """);
            Assert.Equal(StatusCodes.BadNotSupported, status);
            Assert.NotNull(error);

            string Text(string name) => fields.GetProperty(name).GetProperty("Value").GetProperty("Value").GetString();
        }

        [Fact]
        public async Task The_history_an_asset_keeps_can_be_read()
        {
            await StartAsync();
            await OnboardAsync("line", """ "properties": { "level": { "type": "number", "forms": [ { "href": "1", "pollingTime": 60000 } ] } } """);
            string level = Id(Variable("line:level").NodeId);
            var historian = new AssetHistorianProviderTests.FakeHistorian();
            DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 12; i++)
            {
                historian.Values.Add(new AssetValue(i, 0, start.AddSeconds(i)));
            }

            IAsset previous = Assets()["line"];
            Assets()["line"] = historian;
            try
            {
                string request = $$"""{"NodeId":"{{level}}","StartTime":"2026-01-01T00:00:00Z","EndTime":"2026-01-01T00:00:03Z"}""";
                string result = (await CommandAsync(2, request)).Result;
                Assert.Equal("2026-01-01T00:00:00.0000000Z=0,2026-01-01T00:00:01.0000000Z=1,2026-01-01T00:00:02.0000000Z=2,2026-01-01T00:00:03.0000000Z=3", result);

                historian.ReadStatus = StatusCodes.BadNoData.Code;
                Assert.Equal(StatusCodes.BadNoData, (await CommandAsync(2, request)).Status);

                historian.ReadStatus = 0;
                historian.Values.AddRange(Enumerable.Range(12, 10000).Select(i => new AssetValue(i, 0, start.AddSeconds(i))));
                var (status, _, error) = await CommandAsync(2, $$"""{"NodeId":"{{level}}","StartTime":"2026-01-01T00:00:00Z","EndTime":"2027-01-01T00:00:00Z"}""");
                Assert.Equal(StatusCodes.BadResponseTooLarge, status);
                Assert.Contains("10000", error, StringComparison.Ordinal);
            }
            finally
            {
                Assets()["line"] = previous;
            }
        }

        [Fact]
        public async Task Structures_are_published_and_written_by_their_fields()
        {
            await StartAsync();
            Invoke("AddNamespace", "http://opcfoundation.org/UA/line/");
            ushort ns = (ushort)Manager.Server.NamespaceUris.GetIndex("http://opcfoundation.org/UA/line/");
            StructureDataTypes.Register(Manager, ns, "Axis", [new StructureField { Name = "Position", DataType = DataTypeIds.Double, ValueRank = -1 }, new StructureField { Name = "Moves", DataType = DataTypeIds.Int64, ValueRank = -1 }]);
            MockAsset asset = await OnboardAsync("line", """
                "properties": {
                  "axis": { "type": "object", "uav:mapToType": "nsu=http://opcfoundation.org/UA/line/;s=AxisType", "forms": [ { "href": "1", "pollingTime": 100 } ] },
                  "axes": { "type": "array", "items": { "type": "object" }, "uav:mapToType": "nsu=http://opcfoundation.org/UA/line/;s=AxisType", "forms": [ { "href": "2", "pollingTime": 100 } ] }
                }
                """);
            asset.Seed("line:axis", new Dictionary<string, object> { ["Position"] = 1.5, ["Moves"] = 9L });
            asset.Seed("line:axes", new[] { new Dictionary<string, object> { ["Position"] = 2.5, ["Moves"] = 1L } });

            await WaitForFieldAsync("axis", v => v.GetRawText().Contains("\"Position\":1.5", StringComparison.Ordinal) && v.GetRawText().Contains("\"Moves\":\"9\"", StringComparison.Ordinal));
            await WaitForFieldAsync("axes", v => v.ValueKind == JsonValueKind.Array && v.GetRawText().Contains("\"Position\":2.5", StringComparison.Ordinal));

            BaseDataVariableState axis = Variable("line:axis");
            string id = Id(axis.NodeId);
            string type = Id(axis.DataType);
            var (status, _, error) = await WriteAsync(id, $$$"""{"UaType":22,"Value":{"UaTypeId":"{{{type}}}","Position":4.5,"Moves":"3"}}""");
            Assert.Equal((0u, null), (status, error));
            var written = Assert.IsType<ExtensionObject>(asset.Writes.Last(w => w.TagName == "line:axis").Value);
            Assert.True(written.TryGetAsBinary(out ByteString body, Manager.Server.MessageContext));
            Assert.Equal([.. BitConverter.GetBytes(4.5), .. BitConverter.GetBytes(3L)], body.ToArray());

            Assert.Equal(StatusCodes.BadTypeMismatch, (await WriteAsync(id, $$$"""{"UaType":22,"Value":{"UaTypeId":"{{{type}}}","Position":4.5}}""")).Status);
            Assert.Equal(StatusCodes.BadTypeMismatch, (await WriteAsync(id, """{"UaType":6,"Value":1}""")).Status);
            Assert.Equal((0u, null), Outcome(await WriteAsync(Id(Variable("line:axes").NodeId), $$$"""{"UaType":22,"Value":[{"UaTypeId":"{{{type}}}","Position":1,"Moves":"1"}]}""")));

            // Tags that fill single fields publish the whole structure once.
            Invoke("ApplyTagValue", "line", new AssetTag { Name = "line:axis", MappedUAFieldPath = "Position" }, 77.5, true, PublishReason.Polled);
            await WaitForFieldAsync("axis", v => v.GetRawText().Contains("77.5", StringComparison.Ordinal));

            static (uint, string) Outcome((uint Status, string Result, string Error) response) => (response.Status, response.Error);
        }

        [Fact]
        public async Task Nothing_is_published_or_executed_in_provisioning_mode()
        {
            Environment.SetEnvironmentVariable("IGNORE_PROVISIONING_MODE", null);
            await WaitForAsync(() => Translator.WotCon.ProvisioningGate.IsAssetAccessBlocked(), "provisioning mode");
            await StartAsync();
            MockAsset asset = await OnboardAsync("line", """
                "properties": {
                  "speed": { "type": "integer", "forms": [ { "href": "1", "pollingTime": 100 } ] },
                  "maker": { "type": "string", "const": "Contoso" }
                }
                """);
            string speed = Id(Variable("line:speed").NodeId);

            Assert.Empty(((IPubSubDataSource)Manager).GetConstants());
            Assert.Equal(StatusCodes.BadNotReadable, (await ReadAsync(speed)).Status);
            Assert.Equal(StatusCodes.BadNotReadable, (await CommandAsync(2, $$"""{"NodeId":"{{speed}}"}""")).Status);
            Assert.Equal(StatusCodes.BadNotWritable, (await WriteAsync(speed, """{"UaType":8,"Value":"1"}""")).Status);
            Assert.Equal(StatusCodes.BadUserAccessDenied, (await CallAsync(ObjectIds.Server, MethodIds.Server_GetMonitoredItems, string.Empty)).Status);
            Assert.Empty(asset.Writes);
            Assert.Empty(Published("speed"));
            Assert.Empty(Published("maker"));
            Environment.SetEnvironmentVariable("IGNORE_PROVISIONING_MODE", "1");
            await WaitForAsync(() => !Translator.WotCon.ProvisioningGate.IsAssetAccessBlocked(), "normal operation");
        }
    }
}
