namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua;
    using Opc.Ua.Client;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>Limit states, audit events, condition methods that fail, and ConditionRefresh.</summary>
    public sealed partial class OpcUaServerAlarmProjectionIntegrationTests
    {
        [Theory]
        [InlineData("HighHigh", Objects.ExclusiveLimitStateMachineType_HighHigh)]
        [InlineData("High", Objects.ExclusiveLimitStateMachineType_High)]
        [InlineData("Low", Objects.ExclusiveLimitStateMachineType_Low)]
        [InlineData("LowLow", Objects.ExclusiveLimitStateMachineType_LowLow)]
        public void An_exclusive_limit_alarm_is_in_the_state_of_the_exceeded_limit(string limit, uint state)
        {
            string assetId = NewEventSource();

            InvokeReportAlarm(assetId, LimitAlarm("ExclusiveLevelAlarmType", limit, active: true));

            ExclusiveLevelAlarmState level = Assert.IsType<ExclusiveLevelAlarmState>(GetCondition(assetId + ":Tank:Level"));
            Assert.Equal(new NodeId(state), level.LimitState.CurrentState.Id.Value);
            Assert.True(level.ActiveState.Id.Value);
        }

        [Theory]
        [InlineData("HighHigh")]
        [InlineData("High")]
        [InlineData("Low")]
        [InlineData("LowLow")]
        public void A_non_exclusive_limit_alarm_reports_its_limit_until_it_is_inactive(string limit)
        {
            string assetId = NewEventSource();

            InvokeReportAlarm(assetId, LimitAlarm("NonExclusiveLimitAlarmType", limit, active: true));
            NonExclusiveLimitAlarmState level = Assert.IsType<NonExclusiveLimitAlarmState>(GetCondition(assetId + ":Tank:Level"));
            Assert.Equal([limit], ActiveLimits(level));

            InvokeReportAlarm(assetId, LimitAlarm("NonExclusiveLimitAlarmType", limit, active: false));
            Assert.Empty(ActiveLimits(level));
        }

        [Theory]
        [InlineData("LimitAlarmType", typeof(LimitAlarmState))]
        [InlineData("ExclusiveLimitAlarmType", typeof(ExclusiveLimitAlarmState))]
        [InlineData("NonExclusiveDeviationAlarmType", typeof(NonExclusiveDeviationAlarmState))]
        [InlineData("DiscreteAlarmType", typeof(DiscreteAlarmState))]
        [InlineData("OffNormalAlarmType", typeof(OffNormalAlarmState))]
        [InlineData("TripAlarmType", typeof(TripAlarmState))]
        public void A_condition_gets_the_type_its_event_names(string eventType, Type expected)
        {
            string assetId = NewEventSource();

            InvokeReportAlarm(assetId, LimitAlarm(eventType, null, active: true));

            Assert.IsType(expected, GetCondition(assetId + ":Tank:Level"));
        }

        [Fact]
        public void The_time_and_the_sub_condition_of_an_activation_are_kept_on_the_active_state()
        {
            string assetId = NewEventSource();
            DateTime activated = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

            InvokeReportAlarm(assetId, new AlarmEvent
            {
                Source = "Tank",
                ConditionName = "Level",
                SubConditionName = "Overfill",
                ActiveTime = activated,
                Active = true
            });

            AlarmConditionState condition = GetCondition(assetId + ":Tank:Level");
            Assert.Equal(activated, (DateTime?)condition.ActiveState.TransitionTime?.Value);
            Assert.Equal("Overfill", condition.ActiveState.EffectiveDisplayName?.Value.Text);
        }

        [Fact]
        public void An_alarm_of_an_asset_without_an_event_source_is_dropped()
        {
            string assetId = "asset-unknown-" + Guid.NewGuid().ToString("N");

            InvokeReportAlarm(assetId, new AlarmEvent { Source = "S", ConditionName = "C", Active = true });

            Assert.DoesNotContain(GetAlarmConditions().Keys, key => key.StartsWith(assetId, StringComparison.Ordinal));
        }

        [Fact]
        public async Task Enable_reports_why_it_failed()
        {
            string assetId = NewEventSource();
            InvokeReportAlarm(assetId, new AlarmEvent { Source = "S", ConditionName = "C", Active = true });
            AlarmConditionState condition = GetCondition(assetId + ":S:C");

            Assert.Equal(StatusCodes.BadNotSupported, Enable(condition));

            await using ScriptedConditionAsset asset = new();
            Assets[assetId] = asset;

            asset.OnEnable = () => throw new InvalidOperationException("no link");
            Assert.Equal(StatusCodes.BadUnexpectedError, Enable(condition));

            asset.OnEnable = () => Task.FromCanceled<uint>(new CancellationToken(canceled: true));
            Assert.Equal(StatusCodes.BadTimeout, Enable(condition));

            asset.OnEnable = () => Task.FromResult(StatusCodes.BadConditionAlreadyEnabled.Code);
            Assert.Equal(StatusCodes.BadConditionAlreadyEnabled, Enable(condition));

            var events = (ConcurrentDictionary<NodeId, AlarmEvent>)GetPrivateField("_conditionEvents");
            Assert.True(events.TryRemove(condition.NodeId, out _));
            Assert.Equal(StatusCodes.BadNodeIdUnknown, Enable(condition));
        }

        [Fact]
        public void An_audit_event_names_the_user_and_the_server()
        {
            string assetId = NewEventSource();
            MethodInfo create = _sut.GetMethod("CreateSimpleEvent", BindingFlags.Instance | BindingFlags.NonPublic);
            var sources = (ConcurrentDictionary<string, BaseObjectState>)GetPrivateField("_eventSources");

            AuditEventState audit = Assert.IsType<AuditEventState>(create.Invoke(_nodeManager, [assetId, sources[assetId], AuditEvent(assetId)]));

            Assert.Equal(ByteString.From([7, 8, 9]), audit.EventId.Value);
            Assert.Equal("audit " + assetId, audit.Message.Value.Text);
            Assert.Equal("Operator", audit.SourceName.Value);
            Assert.Equal(sources[assetId].NodeId, audit.SourceNode.Value);
            Assert.Equal("alice", audit.ClientUserId.Value);
            Assert.Equal("opcda://plant", audit.ServerId.Value);
            Assert.True(audit.Status.Value);
        }

        [Fact]
        public async Task A_client_without_encryption_receives_events_and_refreshed_conditions_but_no_audit_events()
        {
            string assetId = NewEventSource();
            await using ScriptedConditionAsset asset = new();
            Assets[assetId] = asset;
            asset.OnRefresh = () => Task.FromResult<IReadOnlyList<AlarmEvent>>(
            [
                new AlarmEvent { Source = "Tank", ConditionName = "Level", Message = "refreshed " + assetId, Active = true },
                null,
                new AlarmEvent { EventType = "SystemEventType", Source = "Tank", Message = "no condition " + assetId }
            ]);

            ISession session = await CreateClientSessionAsync(_fixture);
            try
            {
                ConcurrentQueue<Variant[]> received = new();
#pragma warning disable CS0618 // The classic subscription API is enough to observe notifications here.
                Subscription subscription = new(session.DefaultSubscription) { PublishingInterval = 50 };
#pragma warning restore CS0618
                EventFilter filter = new()
                {
                    SelectClauses =
                    [
                        EventField(ObjectTypeIds.BaseEventType, BrowseNames.Message),
                        EventField(ObjectTypeIds.BaseEventType, BrowseNames.EventId),
                        EventField(ObjectTypeIds.BaseEventType, BrowseNames.SourceName)
                    ]
                };
                MonitoredItem item = new(subscription.DefaultItem)
                {
                    StartNodeId = ObjectIds.Server,
                    NodeClass = NodeClass.Object,
                    AttributeId = Attributes.EventNotifier,
                    SamplingInterval = 0,
                    QueueSize = 100,
                    Filter = filter
                };
                item.Notification += (_, e) =>
                {
                    if (e.NotificationValue is EventFieldList fields)
                    {
                        received.Enqueue(fields.EventFields.ToArray());
                    }
                };

                subscription.AddItem(item);
                Assert.True(session.AddSubscription(subscription));
                await subscription.CreateAsync();

                InvokeReportAlarm(assetId, AuditEvent(assetId));
                InvokeReportAlarm(assetId, new AlarmEvent
                {
                    EventType = "SystemEventType",
                    EventId = [1, 2, 3],
                    Source = "Operator",
                    Message = "system " + assetId,
                    Severity = 100
                });

                Variant[] simple = await WaitForMessageAsync(received, "system " + assetId);
                Assert.Equal(ByteString.From([1, 2, 3]), simple[1].GetByteString());
                Assert.Equal("Operator", simple[2].GetString());
                Assert.DoesNotContain(received, e => MessageOf(e) == "audit " + assetId);

                Assert.True(await subscription.ConditionRefreshAsync());
                await WaitForMessageAsync(received, "refreshed " + assetId);
                Assert.DoesNotContain(received, e => MessageOf(e) == "no condition " + assetId);
                Assert.Equal("refreshed " + assetId, GetCondition(assetId + ":Tank:Level").Message.Value.Text);

                await subscription.DeleteAsync(true);
            }
            finally
            {
                await session.CloseAsync();
                session.Dispose();
            }
        }

        [Fact]
        public async Task A_refresh_without_condition_methods_returns_the_retained_conditions()
        {
            string assetId = NewEventSource();
            InvokeReportAlarm(assetId, new AlarmEvent { Source = "S", ConditionName = "Open", Active = true });
            InvokeReportAlarm(assetId, new AlarmEvent { Source = "S", ConditionName = "Done", Active = false, Acknowledged = true });

            BaseEventState retained = Assert.Single(await RefreshConditionsAsync(assetId));

            Assert.Same(GetCondition(assetId + ":S:Open"), retained);
            Assert.Empty(await RefreshConditionsAsync("asset-unknown"));
        }

        [Fact]
        public async Task A_refresh_that_fails_or_returns_nothing_reports_no_condition()
        {
            string assetId = NewEventSource();
            await using ScriptedConditionAsset asset = new();
            Assets[assetId] = asset;
            InvokeReportAlarm(assetId, new AlarmEvent { Source = "S", ConditionName = "Open", Active = true });

            asset.OnRefresh = () => throw new InvalidOperationException("no link");
            Assert.Empty(await RefreshConditionsAsync(assetId));

            asset.OnRefresh = () => Task.FromResult<IReadOnlyList<AlarmEvent>>(null);
            Assert.Empty(await RefreshConditionsAsync(assetId));
        }

        private ConcurrentDictionary<string, Interfaces.IAsset> Assets => (ConcurrentDictionary<string, Interfaces.IAsset>)GetPrivateField("_assets");

        private string NewEventSource()
        {
            string assetId = "asset-" + Guid.NewGuid().ToString("N");
            EnsureEventSource(assetId);
            return assetId;
        }

        private static AlarmEvent AuditEvent(string assetId) => new()
        {
            EventType = "AuditEventType",
            EventId = [7, 8, 9],
            Source = "Operator",
            Message = "audit " + assetId,
            ActorId = "alice",
            Severity = 100,
            Fields = new Dictionary<string, object> { ["ServerId"] = "opcda://plant" }
        };

        private static AlarmEvent LimitAlarm(string eventType, string limit, bool active) => new()
        {
            EventType = eventType,
            Source = "Tank",
            ConditionName = "Level",
            LimitState = limit,
            Active = active
        };

        private static List<string> ActiveLimits(NonExclusiveLimitAlarmState alarm) =>
            new (string Name, TwoStateVariableState State)[]
            {
                ("HighHigh", alarm.HighHighState),
                ("High", alarm.HighState),
                ("Low", alarm.LowState),
                ("LowLow", alarm.LowLowState)
            }.Where(limit => limit.State.Id.Value).Select(limit => limit.Name).ToList();

        private StatusCode Enable(AlarmConditionState condition) =>
            condition.OnEnableDisable(_nodeManager.SystemContext, condition, true).StatusCode;

        private async Task<List<BaseEventState>> RefreshConditionsAsync(string assetId)
        {
            MethodInfo refresh = _sut.GetMethod("RefreshConditionsAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            return await (Task<List<BaseEventState>>)refresh.Invoke(_nodeManager, [assetId, CancellationToken.None]);
        }

        private static SimpleAttributeOperand EventField(NodeId eventType, string name) => new()
        {
            TypeDefinitionId = eventType,
            BrowsePath = [QualifiedName.From(name)],
            AttributeId = Attributes.Value
        };

        private static string MessageOf(Variant[] e) => e[0].GetLocalizedText().Text;

        private static async Task<Variant[]> WaitForMessageAsync(ConcurrentQueue<Variant[]> received, string message)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                if (received.FirstOrDefault(e => MessageOf(e) == message) is Variant[] match)
                {
                    return match;
                }

                await Task.Delay(25);
            }

            throw new Xunit.Sdk.XunitException($"Event '{message}' not received, only: " + string.Join(", ", received.Select(MessageOf)));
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
                "UAEdgeTranslator condition tests",
                30_000,
                new UserIdentity(),
                default);
        }

        private sealed class ScriptedConditionAsset : Interfaces.IConditionAsset
        {
            public Func<Task<uint>> OnEnable { get; set; } = () => Task.FromResult(0u);

            public Func<Task<IReadOnlyList<AlarmEvent>>> OnRefresh { get; set; } = () => Task.FromResult<IReadOnlyList<AlarmEvent>>([]);

#pragma warning disable CS0067 // The event is never used
            public event EventHandler<AlarmEvent> AlarmReceived;
#pragma warning restore CS0067

            public bool IsConnected => true;

            public Task<uint> AcknowledgeAsync(byte[] eventId, string comment, string acknowledgerId, CancellationToken cancellationToken = default) => Task.FromResult(0u);

            public Task<uint> SetConditionEnabledAsync(string source, string conditionName, bool enable, CancellationToken cancellationToken = default) => OnEnable();

            public Task<IReadOnlyList<AlarmEvent>> RefreshConditionsAsync(CancellationToken cancellationToken = default) => OnRefresh();

            public void StartEventSubscription() { }

            public void RefreshEventSubscription() { }

            public void StopEventSubscription() { }

            public string GetRemoteEndpoint() => "fake";

            public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default) => Task.FromResult<object>(null);

            public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default) =>
                Task.FromResult<AssetActionResult>(null);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
