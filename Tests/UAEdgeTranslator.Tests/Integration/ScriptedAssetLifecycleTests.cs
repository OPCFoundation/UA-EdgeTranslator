namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua;
    using Opc.Ua.Client;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The life of an asset in a running server, from onboarding to deletion, with a driver
    /// whose every answer the test decides.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class ScriptedAssetLifecycleTests : IAsyncLifetime
    {
        private const string Endpoint = "script://192.0.2.10:1234";

        private readonly ScriptedDriver _driver = new();
        private OpcUaServerFixture _fixture;

        private static UANodeManager Manager => UANodeManager.Instance;

        private string Settings => Path.Combine(_fixture.WorkingDirectory, "settings");

        public Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();
            Program.Drivers.Register(_driver);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync() => await _fixture.DisposeAsync();

        [Fact]
        public async Task A_raised_alarm_becomes_a_condition_until_the_asset_is_deleted()
        {
            ScriptedAsset asset = await ImportAsync("press");
            asset.OnStop = () => throw new InvalidOperationException("stop failed");
            asset.OnDisconnect = () => throw new InvalidOperationException("disconnect failed");

            asset.Raise(null);
            asset.Raise(new AlarmEvent { Source = "Ram", ConditionName = "Stuck", Message = "ram is stuck", Active = true });

            var conditions = (ConcurrentDictionary<string, AlarmConditionState>)PrivateField("_alarmConditions");
            await WaitUntilAsync(() => conditions.ContainsKey("press:Ram:Stuck"), "the condition is created");
            AlarmConditionState condition = conditions["press:Ram:Stuck"];
            Assert.Same(condition, Manager.Find(condition.NodeId));

            ServiceResult deleted = await Manager.DeleteAssetByNameAsync("press");

            Assert.True(ServiceResult.IsGood(deleted));
            Assert.Equal(1, asset.StopCount);
            Assert.Equal(1, asset.DisconnectCount);
            Assert.False(asset.HasAlarmHandler);
            Assert.Empty(conditions);
            Assert.DoesNotContain(Manager.GetConnectedAssets(), a => a.Name == "press");
            Assert.True(File.Exists(Path.Combine(Settings, "press.jsonld")));
            Assert.Equal(StatusCodes.BadNodeIdUnknown, (await Manager.DeleteAssetByNameAsync("press")).StatusCode);
        }

        [Fact]
        public async Task An_asset_whose_event_subscription_fails_is_not_onboarded()
        {
            ScriptedAsset failing = new() { OnStart = () => throw new InvalidOperationException("no events") };
            _driver.Assets["press"] = failing;

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Manager.ImportWoTFileAsync("press.jsonld", ThingDescription("press")));

            Assert.Equal("no events", error.Message);
            Assert.False(failing.HasAlarmHandler);
            Assert.Equal(1, failing.DisconnectCount);
            Assert.True(AssetNodeId("press").IsNull);
            Assert.False(File.Exists(Path.Combine(Settings, "press.jsonld")));

            ScriptedAsset working = await ImportAsync("press");
            Assert.True(working.HasAlarmHandler);
        }

        [Fact]
        public async Task A_server_shutdown_stops_every_event_subscription()
        {
            ScriptedAsset failing = await ImportAsync("first");
            ScriptedAsset other = await ImportAsync("second");
            failing.OnStop = () => throw new InvalidOperationException("stop failed");

            await _fixture.DisposeAsync();

            Assert.Equal(1, failing.StopCount);
            Assert.Equal(1, other.StopCount);
            Assert.False(failing.HasAlarmHandler);
            Assert.False(other.HasAlarmHandler);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_lost_connection_marks_the_value_and_is_reopened_without_hammering_the_asset(bool readThrows)
        {
            ScriptedAsset asset = await ImportAsync("press");
            BaseDataVariableState variable = Variable("press", "state");
            await WaitUntilAsync(() => TextOf(variable) == "running" && StatusCode.IsGood(variable.StatusCode), "the first value is read");

            int reads = 0;
            ConcurrentQueue<int> readsAtAttempt = new();
            asset.OnConnect = () =>
            {
                readsAtAttempt.Enqueue(Volatile.Read(ref reads));
                return Task.CompletedTask;
            };
            asset.OnRead = _ =>
            {
                Interlocked.Increment(ref reads);
                asset.IsConnected = false;
                return readThrows ? throw new IOException("link down") : null;
            };

            await WaitUntilAsync(() => readsAtAttempt.Count >= 2, "the connection is retried");
            Assert.Equal([1, 2], readsAtAttempt.Take(2));
            Assert.Equal(StatusCodes.BadDataUnavailable, variable.StatusCode);
            Assert.Equal(("192.0.2.10", 1234), asset.LastConnect);

            int startsBefore = asset.StartCount;
            asset.OnRead = _ => asset.IsConnected ? "restarted" : throw new IOException("link down");
            asset.OnConnect = () =>
            {
                asset.IsConnected = true;
                return Task.CompletedTask;
            };

            await WaitUntilAsync(() => TextOf(variable) == "restarted" && StatusCode.IsGood(variable.StatusCode), "the value is read again");
            Assert.Equal(startsBefore + 1, asset.StartCount);
        }

        [Fact]
        public async Task A_value_of_bad_quality_keeps_the_last_value_and_shows_the_quality()
        {
            ScriptedAsset asset = await ImportAsync("press");
            BaseDataVariableState variable = Variable("press", "state");
            await WaitUntilAsync(() => TextOf(variable) == "running", "the first value is read");
            DateTime measured = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

            asset.OnRead = _ => new AssetValue("garbage", StatusCodes.BadSensorFailure.Code, measured);

            await WaitUntilAsync(() => variable.StatusCode == StatusCodes.BadSensorFailure, "the quality is applied");
            Assert.Equal("running", TextOf(variable));
            Assert.Equal(measured, (DateTime)variable.Timestamp);
        }

        [Fact]
        public async Task A_client_write_reaches_the_asset_and_its_failure_reaches_the_client()
        {
            ScriptedAsset asset = await ImportAsync("press");
            NodeId state = Variable("press", "state").NodeId;

            using ISession session = await CreateClientSessionAsync(_fixture);
            try
            {
                Assert.Equal([StatusCodes.Good], await WriteAsync(session, (state, "stopped")));
                Assert.Equal([("press:state", (object)"stopped")], asset.Writes);

                asset.OnWrite = () => throw new IOException("link down");
                Assert.Equal([StatusCodes.BadDataUnavailable], await WriteAsync(session, (state, "running")));
            }
            finally
            {
                await session.CloseAsync();
            }
        }

        [Fact]
        public async Task The_writes_of_one_request_reach_a_batch_asset_together()
        {
            ScriptedBatchAsset asset = new();
            await ImportAsync("press", asset);

            using ISession session = await CreateClientSessionAsync(_fixture);
            try
            {
                StatusCode[] written = await WriteAsync(
                    session,
                    (Variable("press", "state").NodeId, "stopped"),
                    (Variable("press", "mode").NodeId, "refused"));

                Assert.Equal(StatusCodes.Good, written[0]);
                Assert.True(StatusCode.IsBad(written[1]));
                Assert.Equal(["press:state=stopped,press:mode=refused"], asset.Batches);
                Assert.Empty(asset.Writes);
            }
            finally
            {
                await session.CloseAsync();
            }
        }

        [Fact]
        public async Task An_action_returns_its_output_in_the_declared_type_and_its_failure_as_a_status()
        {
            ScriptedAsset asset = await ImportAsync("press");
            NodeId objectId = AssetNodeId("press");
            NodeState method = Manager.Find(objectId).FindChild(Manager.SystemContext, new QualifiedName("count", Variable("press", "state").NodeId.NamespaceIndex));

            using ISession session = await CreateClientSessionAsync(_fixture);
            try
            {
                asset.OnAction = () => AssetActionResult.Success("done", [42L]);
                CallMethodResult counted = await CallAsync(session, objectId, method.NodeId);
                Assert.True(StatusCode.IsGood(counted.StatusCode));
                Assert.Equal("42", Assert.Single(counted.OutputArguments.ToArray()).ToString());

                asset.OnAction = () => AssetActionResult.Failure("jammed");
                Assert.Equal(StatusCodes.Bad, (await CallAsync(session, objectId, method.NodeId)).StatusCode);

                asset.OnAction = () => throw new IOException("link down");
                Assert.Equal(StatusCodes.BadInternalError, (await CallAsync(session, objectId, method.NodeId)).StatusCode);
            }
            finally
            {
                await session.CloseAsync();
            }
        }

        [Fact]
        public async Task A_provided_thing_description_is_checked_before_an_asset_is_created()
        {
            Assert.Equal(StatusCodes.BadDecodingError, (await Manager.CreateAssetFromThingDescriptionAsync("{ \"name\": ")).StatusCode);
            Assert.Equal(StatusCodes.BadInvalidArgument, (await Manager.CreateAssetFromThingDescriptionAsync(ThingDescription("../press"))).StatusCode);
            Assert.Equal(StatusCodes.BadInvalidArgument, (await Manager.CreateAssetFromThingDescriptionAsync(null)).StatusCode);
            Assert.Equal(StatusCodes.BadNotSupported, (await Manager.CreateAssetFromThingDescriptionAsync(ThingDescription("press", "unknown://192.0.2.10:1"))).StatusCode);
            Assert.True(ServiceResult.IsBad(await Manager.CreateAssetFromThingDescriptionAsync(ThingDescription("press", "script://169.254.169.254:80"))));
            Assert.True(AssetNodeId("press").IsNull);

            Assert.True(ServiceResult.IsGood(await Manager.CreateAssetFromThingDescriptionAsync(ThingDescription("press"))));
            Assert.False(AssetNodeId("press").IsNull);
            Assert.Equal(StatusCodes.BadBrowseNameDuplicated, (await Manager.CreateAssetFromThingDescriptionAsync(ThingDescription("press"))).StatusCode);
        }

        [Fact]
        public async Task An_asset_that_cannot_be_browsed_leaves_no_node_behind()
        {
            _driver.OnBrowse = _ => throw new IOException("no answer");
            await Assert.ThrowsAsync<IOException>(() => Manager.CreateAssetForEndpointAsync("press", Endpoint));
            Assert.True(AssetNodeId("press").IsNull);

            _driver.OnBrowse = _ => throw new NotImplementedException("cannot be browsed");
            ServiceResult unsupported = await Manager.CreateAssetForEndpointAsync("press", Endpoint);
            Assert.Equal(StatusCodes.BadNotImplemented, unsupported.StatusCode);
            Assert.Equal("cannot be browsed", unsupported.LocalizedText.Text);
            Assert.True(AssetNodeId("press").IsNull);

            Assert.True(ServiceResult.IsBad(await Manager.CreateAssetForEndpointAsync("press", "script://169.254.169.254:80")));
            Assert.True(AssetNodeId("press").IsNull);

            _driver.OnBrowse = name => Newtonsoft.Json.JsonConvert.DeserializeObject<ThingDescription>(ThingDescription(name));
            Assert.True(ServiceResult.IsGood(await Manager.CreateAssetForEndpointAsync("press", Endpoint)));
            Assert.Equal(StatusCodes.BadBrowseNameDuplicated, (await Manager.CreateAssetForEndpointAsync("press", Endpoint)).StatusCode);
        }

        [Fact]
        public async Task Discovery_reports_each_new_host_once_and_no_blocked_one()
        {
            await ImportAsync("press");
            _driver.OnDiscover = () =>
            [
                "script://192.0.2.10:9",
                "script://192.0.2.11:9",
                "script://192.0.2.11:10",
                "script://169.254.169.254:80"
            ];

            IReadOnlyList<string> found = await Manager.DiscoverAssetEndpointsAsync();

            Assert.Equal(["script://192.0.2.11:9"], found.Where(endpoint => endpoint.StartsWith("script:", StringComparison.Ordinal)));

            _driver.OnDiscover = () => throw new IOException("no network");
            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(() => Manager.DiscoverAssetEndpointsAsync());
            Assert.Equal(StatusCodes.BadTimeout, error.StatusCode);
        }

        [Fact]
        public async Task Local_files_are_onboarded_once_and_a_broken_one_does_not_stop_the_others()
        {
            await ImportAsync("loaded");
            _driver.Assets["failing"] = new ScriptedAsset { OnStart = () => throw new InvalidOperationException("no events") };
            await File.WriteAllTextAsync(Path.Combine(Settings, "broken.jsonld"), "{ not json");
            await File.WriteAllTextAsync(Path.Combine(Settings, "failing.jsonld"), ThingDescription("failing"));
            await File.WriteAllTextAsync(Path.Combine(Settings, "pending.jsonld"), ThingDescription("pending"));

            Assert.Equal((1, 1, 2), await Manager.OnboardLocalWoTFilesAsync());

            Assert.Contains(Manager.GetConnectedAssets(), a => a.Name == "pending");
            Assert.True(AssetNodeId("failing").IsNull);
            Assert.True(File.Exists(Path.Combine(Settings, "failing.jsonld")));
        }

        [Fact]
        public async Task Unloading_a_file_removes_its_asset_and_only_files_of_the_settings_folder()
        {
            ScriptedAsset asset = await ImportAsync("press");
            string outside = Path.Combine(_fixture.WorkingDirectory, "outside.jsonld");
            await File.WriteAllTextAsync(outside, ThingDescription("outside"));

            Assert.False(await Manager.UnloadWoTFileAsync(Path.Combine("..", "outside.jsonld")));
            Assert.False(await Manager.UnloadWoTFileAsync(" "));
            Assert.False(await Manager.UnloadWoTFileAsync("missing.jsonld"));
            Assert.True(File.Exists(outside));

            Assert.True(await Manager.UnloadWoTFileAsync("press.jsonld"));
            Assert.False(File.Exists(Path.Combine(Settings, "press.jsonld")));
            Assert.True(AssetNodeId("press").IsNull);
            Assert.Equal(1, asset.DisconnectCount);
        }

        private async Task<ScriptedAsset> ImportAsync(string name, ScriptedAsset asset = null)
        {
            asset ??= new ScriptedAsset();
            _driver.Assets[name] = asset;
            await Manager.ImportWoTFileAsync(name + ".jsonld", ThingDescription(name));
            return asset;
        }

        // The event makes the server connect the asset although the fixture disables connection tests.
        private static string ThingDescription(string name, string endpoint = Endpoint) => $$"""
            {
              "@context": [ "https://www.w3.org/2022/wot/td/v1.1" ],
              "@type": [ "Thing" ],
              "id": "urn:{{name}}",
              "name": "{{name}}",
              "title": "{{name}}",
              "base": "{{endpoint}}",
              "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
              "security": [ "nosec_sc" ],
              "properties": {
                "state": { "type": "string", "forms": [ { "href": "state", "op": [ "readproperty", "writeproperty" ] } ] },
                "mode": { "type": "string", "forms": [ { "href": "mode", "op": [ "readproperty", "writeproperty" ] } ] }
              },
              "actions": {
                "count": {
                  "output": { "type": "object", "properties": { "total": { "type": "integer" } } },
                  "forms": [ { "href": "count", "op": "invokeaction" } ]
                }
              },
              "events": {
                "alarm": { "data": { "type": "object" }, "forms": [ { "href": "alarm", "op": [ "subscribeevent" ] } ] }
              }
            }
            """;

        private static NodeId AssetNodeId(string name) =>
            (NodeId)typeof(UANodeManager).GetMethod("FindAssetNodeIdByName", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(Manager, [name]);

        private static object PrivateField(string name) =>
            typeof(UANodeManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Manager);

        private static BaseDataVariableState Variable(string asset, string property) =>
            ((ConcurrentDictionary<string, BaseDataVariableState>)PrivateField("_uaVariables"))[asset + ":" + property];

        private static string TextOf(BaseDataVariableState variable) => variable.Value.TryGetValue(out string text) ? text : null;

        private static async Task WaitUntilAsync(Func<bool> condition, string what)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting until " + what + ".");
                await Task.Delay(20);
            }
        }

        private static async Task<StatusCode[]> WriteAsync(ISession session, params (NodeId Node, string Value)[] writes)
        {
            WriteValue[] values = [.. writes.Select(w => new WriteValue
            {
                NodeId = w.Node,
                AttributeId = Attributes.Value,
                Value = new DataValue(Variant.From(w.Value))
            })];
            WriteResponse response = await session.WriteAsync(null, new ArrayOf<WriteValue>(values), CancellationToken.None);
            return response.Results.ToArray();
        }

        private static async Task<CallMethodResult> CallAsync(ISession session, NodeId objectId, NodeId methodId)
        {
            CallMethodRequest request = new() { ObjectId = objectId, MethodId = methodId };
            CallResponse response = await session.CallAsync(null, new ArrayOf<CallMethodRequest>(new[] { request }), CancellationToken.None);
            return response.Results[0];
        }

        private static async Task<ISession> CreateClientSessionAsync(OpcUaServerFixture fixture)
        {
            EndpointDescription selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(
                fixture.App.ApplicationConfiguration,
                fixture.EndpointUrl,
                useSecurity: false,
                fixture.Telemetry);

            ConfiguredEndpoint configuredEndpoint = new(
                null,
                selectedEndpoint,
                EndpointConfiguration.Create(fixture.App.ApplicationConfiguration));

            return await new DefaultSessionFactory(fixture.Telemetry).CreateAsync(
                fixture.App.ApplicationConfiguration,
                configuredEndpoint,
                updateBeforeConnect: true,
                checkDomain: false,
                "UAEdgeTranslator scripted asset tests",
                30_000,
                new UserIdentity(),
                default);
        }

        private sealed class ScriptedDriver : IProtocolDriver
        {
            public ConcurrentDictionary<string, ScriptedAsset> Assets { get; } = new();

            public Func<IReadOnlyList<string>> OnDiscover { get; set; } = () => [];

            public Func<string, ThingDescription> OnBrowse { get; set; } = _ => throw new NotImplementedException();

            public string Scheme => "script";

            public string WoTBindingUri => "https://opcfoundation.org/UA-EdgeTranslator/script";

            public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(OnDiscover());

            public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default) =>
                Task.FromResult(OnBrowse(assetName));

            public Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default) =>
                Task.FromResult(new AssetConnection(Assets.GetOrAdd(td.Name, _ => new ScriptedAsset()), 1));

            public AssetTag CreateTag(ThingDescription td, object form, string assetId, byte unitId, string variableId, string mappedUAExpandedNodeId, string mappedUAFieldPath) =>
                new() { Name = variableId, Address = variableId, UnitID = unitId, Type = "string", PollingInterval = 50, MappedUAExpandedNodeID = mappedUAExpandedNodeId };
        }

        private class ScriptedAsset : IEventingAsset
        {
            private int _startCount;

            public Func<AssetTag, object> OnRead { get; set; } = _ => "running";

            public Action OnWrite { get; set; } = () => { };

            public Action OnStart { get; set; } = () => { };

            public Action OnStop { get; set; } = () => { };

            public Action OnDisconnect { get; set; } = () => { };

            public Func<Task> OnConnect { get; set; } = () => Task.CompletedTask;

            public Func<AssetActionResult> OnAction { get; set; } = () => null;

            public ConcurrentQueue<(string Tag, object Value)> Writes { get; } = new();

            public int StartCount => Volatile.Read(ref _startCount);

            public int StopCount { get; private set; }

            public int DisconnectCount { get; private set; }

            public (string Host, int Port) LastConnect { get; private set; }

            public bool HasAlarmHandler => AlarmReceived != null;

            public event EventHandler<AlarmEvent> AlarmReceived;

            public bool IsConnected { get; set; } = true;

            public void Raise(AlarmEvent alarm) => AlarmReceived?.Invoke(this, alarm);

            public void StartEventSubscription()
            {
                Interlocked.Increment(ref _startCount);
                OnStart();
            }

            public void RefreshEventSubscription() { }

            public void StopEventSubscription()
            {
                StopCount++;
                OnStop();
            }

            public string GetRemoteEndpoint() => Endpoint;

            public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
            {
                LastConnect = (ipAddress, port);
                return OnConnect();
            }

            public Task DisconnectAsync(CancellationToken cancellationToken = default)
            {
                DisconnectCount++;
                OnDisconnect();
                return Task.CompletedTask;
            }

            public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default) => Task.FromResult(OnRead(tag));

            public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
            {
                OnWrite();
                Writes.Enqueue((tag.Name, value));
                return Task.CompletedTask;
            }

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default) =>
                Task.FromResult(OnAction());

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class ScriptedBatchAsset : ScriptedAsset, IBatchAsset
        {
            public ConcurrentQueue<string> Batches { get; } = new();

            public Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<AssetTagResult>>([.. tags.Select(tag => AssetTagResult.Success(OnRead(tag)))]);

            public Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
            {
                Batches.Enqueue(string.Join(",", tags.Zip(values, (tag, value) => tag.Name + "=" + value)));
                return Task.FromResult<IReadOnlyList<AssetTagResult>>([.. values.Select(value => "refused".Equals(value)
                    ? AssetTagResult.Failure(new InvalidOperationException("refused"))
                    : AssetTagResult.Success())]);
            }
        }
    }
}
