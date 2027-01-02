namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.PubSub;
    using Opc.Ua.Edge.Translator.Tests.Integration;
    using Opc.Ua.Edge.Translator.WotCon;
    using Opc.Ua.Server;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;
    using static PubSubTest;

    /// <summary>Publishing and Control for Things that only exist in the WoT Connectivity registry.</summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class RegistryThingsTests : IAsyncLifetime
    {
        private readonly PubSubEnvironment _environment = new(
            ("PUBLISHING_ENABLED", "1"),
            ("CONTROL_ENABLED", "1"),
            ("PUBSUB_DATA_BROKER_URL", "broker.local"),
            ("PUBLISHING_SEND_INTERVAL", "0"),
            ("PUBLISHING_DIAGNOSTICS_MESSAGES", "0"));

        private readonly RecordingAsset _asset = new();
        private OpcUaServerFixture _fixture;
        private WotRegistryHost _registry;
        private FakeBrokerClient _client;

        private static IPubSubDataSource Source => UANodeManager.Instance;

        public async Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();
            Program.Drivers.Register(new RecordingDriver(_asset));

            string folder = Path.Combine(_fixture.WorkingDirectory, "import");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "press.jsonld"), """
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1"],
                  "@type": ["Thing"],
                  "id": "urn:press",
                  "title": "press",
                  "base": "recordmock://device-1:1/1",
                  "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
                  "security": ["nosec_sc"],
                  "properties": {
                    "force": { "type": "integer", "description": "Newton", "observable": true, "forms": [ { "href": "force", "op": [ "readproperty", "writeproperty", "observeproperty" ] } ] },
                    "sealed": { "type": "integer", "readOnly": true, "forms": [ { "href": "sealed", "op": [ "readproperty" ] } ] },
                    "maker": { "type": "string", "const": "Contoso", "readOnly": true }
                  },
                  "actions": { "start": { "forms": [ { "href": "start", "op": [ "invokeaction" ] } ] } },
                  "events": { "jam": { "data": { "type": "string" }, "forms": [ { "href": "jam", "op": [ "subscribeevent" ] } ] } }
                }
                """).ConfigureAwait(false);

            _registry = await WotRegistryHost.StartAsync((StandardServer)_fixture.App.Server, Program.Drivers, Path.Combine(_fixture.WorkingDirectory, "registry")).ConfigureAwait(false);
            await _registry.ImportSettingsFilesAsync(folder, default).ConfigureAwait(false);
            await WaitForAsync(() => Source.GetPublishableNodes().Count > 0, "the Thing").ConfigureAwait(false);
        }

        public async Task DisposeAsync()
        {
            await PubSubService.StopCurrentAsync().ConfigureAwait(false);
            if (_registry != null)
            {
                await _registry.DisposeAsync().ConfigureAwait(false);
            }

            await _fixture.DisposeAsync().ConfigureAwait(false);
            _environment.Dispose();
            Assert.Empty(RegistryThings.GetPublishableNodes());
        }

        private async Task StartAsync()
        {
            PubSubService.Current = new PubSubService(() => Source, (options, name, _) => _client = new FakeBrokerClient(options, name));
            await PubSubService.Current.RestartAsync().ConfigureAwait(false);
        }

        private string[] Published(string field) => [.. _client.Sent
            .Where(m => m.Topic.EndsWith(".data", StringComparison.Ordinal))
            .SelectMany(m => Json(m.Payload).GetProperty("Messages").EnumerateArray())
            .Where(m => m.GetProperty("Payload").TryGetProperty(field, out JsonElement value) && value.GetProperty("Value").TryGetProperty("Value", out _))
            .Select(m => m.GetProperty("Payload").GetProperty(field).GetProperty("Value").GetProperty("Value").ToString())];

        private static NodeId Node(string name) => PublishedNodeId.Resolve(
            Source.GetPublishableNodes().Single(id => id.EndsWith(name, StringComparison.Ordinal)), Source.MessageContext.NamespaceUris);

        [Fact]
        public async Task A_thing_of_the_registry_is_published()
        {
            await StartAsync();

            await WaitForAsync(() => Published("force").Distinct().Count() >= 2 && Published("sealed").Length > 0 && Published("maker").Length > 0, "the properties");
            Assert.Equal("Contoso", Published("maker")[0]);
            Assert.Equal("press", Assert.Single(Source.GetConstants()).AssetName);
            await WaitForAsync(() => Source.CountConnections() == (1, 1), "the connected Thing");
            Assert.Equal(new PublishedSources(1, 1, 4), PubSubService.Current.Publisher.CountSources());

            await WaitForAsync(() => _asset.HasSubscribers, "the event subscription");
            _asset.Raise(new AlarmEvent { Source = "Press", Message = "jammed", Severity = 500, ConditionName = "Jam", Time = DateTime.UtcNow, Active = true, Enabled = true });
            await WaitForAsync(() => _client.Sent.Any(m => System.Text.Encoding.UTF8.GetString(m.Payload).Contains("jammed", StringComparison.Ordinal)), "the event");

            // Without a publisher the asset is left alone.
            await PubSubService.StopCurrentAsync();
            await WaitForAsync(() => !_asset.HasSubscribers, "the end of the subscriptions");
            Assert.Equal((0, 0), Source.CountConnections());
            int reads = _asset.Reads;
            await Task.Delay(500);
            Assert.InRange(_asset.Reads, reads, reads + 1);
        }

        [Fact]
        public async Task An_asset_of_the_same_name_is_not_published_twice()
        {
            var tags = (ConcurrentDictionary<string, List<AssetTag>>)typeof(UANodeManager)
                .GetField("_tags", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(UANodeManager.Instance);
            tags["press"] = [];
            await StartAsync();
            Assert.Empty(Source.GetPublishableNodes());
            Assert.Empty(Source.GetConstants());

            tags.TryRemove("press", out _);
            await WaitForAsync(() => Published("force").Length > 0, "the property");
        }

        [Fact]
        public async Task A_thing_of_the_registry_can_be_controlled()
        {
            NodeId force = Node("force");
            Assert.True(StatusCode.IsGood((await Source.ReadAsync(force, default)).StatusCode));
            Assert.Equal("Contoso", (await Source.ReadAsync(Node("maker"), default)).WrappedValue.ToString());

            await Source.WriteAsync(force, Variant.From((short)5), default);
            Assert.Equal(5L, Convert.ToInt64(Assert.Single(_asset.Writes), System.Globalization.CultureInfo.InvariantCulture));
            await AssertFailsAsync(StatusCodes.BadTypeMismatch, () => Source.WriteAsync(force, Variant.From("much"), default));
            await AssertFailsAsync(StatusCodes.BadNotWritable, () => Source.WriteAsync(Node("sealed"), Variant.From(5L), default));

            await WaitForAsync(() => Methods().Any(m => m.BrowseName.Name == "start"), "the action");
            NodeState start = Methods().Single(m => m.BrowseName.Name == "start");
            NodeId thing = ((BaseInstanceState)start).Parent.NodeId;
            IReadOnlyList<Variant> outputs = await Source.CallAsync(thing, start.NodeId, [], default);
            Assert.Equal("started", Assert.Single(outputs).ToString());
            Assert.Equal("started", Assert.Single(await Source.CallAsync(NodeId.Null, start.NodeId, [], default)).ToString());
            await AssertFailsAsync(StatusCodes.BadMethodInvalid, () => Source.CallAsync(ObjectIds.Server, start.NodeId, [], default));

            _asset.Fails = true;
            await AssertFailsAsync(StatusCodes.Bad, () => Source.CallAsync(thing, start.NodeId, [], default));
            await AssertFailsAsync(StatusCodes.BadDataUnavailable, () => Source.WriteAsync(force, Variant.From(6L), default));
            await AssertFailsAsync(StatusCodes.BadDataUnavailable, () => Source.ReadAsync(force, default));
            Assert.Single(_asset.Writes);

            Environment.SetEnvironmentVariable("IGNORE_PROVISIONING_MODE", null);
            await WaitForAsync(() => ProvisioningGate.IsAssetAccessBlocked(), "provisioning mode");
            NodeId maker = Node("maker");
            await AssertFailsAsync(StatusCodes.BadNotReadable, () => Source.ReadAsync(maker, default));
            await AssertFailsAsync(StatusCodes.BadNotReadable, () => Source.ReadAsync(force, default));
            Environment.SetEnvironmentVariable("IGNORE_PROVISIONING_MODE", "1");
            await WaitForAsync(() => !ProvisioningGate.IsAssetAccessBlocked(), "normal operation");
        }

        private static async Task AssertFailsAsync(StatusCode expected, Func<Task> action)
        {
            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(action);
            Assert.Equal(expected, ex.StatusCode);
        }

        private IEnumerable<MethodState> Methods() => ((StandardServer)_fixture.App.Server).CurrentInstance.NodeManager.AsyncNodeManagers
            .OfType<AsyncCustomNodeManager>()
            .SelectMany(ObjectTypeMappingRuntimeFactory.PredefinedNodes)
            .OfType<MethodState>();

        private sealed class RecordingDriver(RecordingAsset asset) : IProtocolDriver
        {
            public string Scheme => "recordmock";

            public string WoTBindingUri => "https://opcfoundation.org/UA-EdgeTranslator/recordmock";

            public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

            public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default) => Task.FromResult(new AssetConnection(asset, 1));

            public AssetTag CreateTag(ThingDescription td, object form, string assetId, byte unitId, string variableId, string mappedUAExpandedNodeId, string mappedUAFieldPath) =>
                new() { Name = variableId, Address = variableId, UnitID = unitId, Type = "integer", PollingInterval = 200 };
        }

        private sealed class RecordingAsset : IEventingAsset
        {
            private int _reads;

            public event EventHandler<AlarmEvent> AlarmReceived;

            public ConcurrentQueue<object> Writes { get; } = new();

            public bool Fails { get; set; }

            public int Reads => _reads;

            public bool HasSubscribers => AlarmReceived != null;

            public bool IsConnected => true;

            public void Raise(AlarmEvent alarm) => AlarmReceived?.Invoke(this, alarm);

            public void StartEventSubscription()
            {
                // The test raises the events.
            }

            public void RefreshEventSubscription()
            {
                // The test raises the events.
            }

            public void StopEventSubscription()
            {
                // The test raises the events.
            }

            public string GetRemoteEndpoint() => "recordmock://device-1:1";

            public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default) =>
                Fails ? throw new IOException("unreachable") : Task.FromResult<object>(Interlocked.Increment(ref _reads));

            public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
            {
                if (Fails)
                {
                    throw new IOException("unreachable");
                }

                Writes.Enqueue(value);
                return Task.CompletedTask;
            }

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default) =>
                Task.FromResult(Fails ? AssetActionResult.FromStatus("jammed") : AssetActionResult.Success("done", ["started"]));

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
