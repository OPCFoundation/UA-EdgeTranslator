namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Minimal coverage requested in PR review for the read-only alarm projection
    /// path: condition instance reuse, state mapping (including boolean Id fields),
    /// and Retain/Time/ReceiveTime behavior.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed partial class OpcUaServerAlarmProjectionIntegrationTests : IAsyncLifetime
    {
        private static readonly Type _sut = typeof(UANodeManager);

        private OpcUaServerFixture _fixture;
        private UANodeManager _nodeManager;

        public Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();
            _nodeManager = UANodeManager.Instance;
            Assert.NotNull(_nodeManager);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_fixture != null)
            {
                await _fixture.DisposeAsync().ConfigureAwait(false);
                _fixture = null;
            }
        }

        [Fact]
        public void ReportAlarm_reuses_same_condition_instance_for_same_conditionKey()
        {
            string assetId = "asset-reuse-" + Guid.NewGuid().ToString("N");
            string conditionKey = "pump-overheat";
            EnsureEventSource(assetId);

            AlarmEvent first = new AlarmEvent
            {
                ConditionKey = conditionKey,
                Source = "A",
                ConditionName = "C",
                Severity = 100,
                Message = "first",
                Enabled = true,
                Active = true,
                Acknowledged = false,
                Time = DateTime.UtcNow.AddSeconds(-5)
            };

            AlarmEvent second = new AlarmEvent
            {
                ConditionKey = conditionKey,
                Source = "A",
                ConditionName = "C",
                Severity = 600,
                Message = "second",
                Enabled = true,
                Active = false,
                Acknowledged = true,
                Time = DateTime.UtcNow
            };

            InvokeReportAlarm(assetId, first);
            ConcurrentDictionary<string, AlarmConditionState> conditions = GetAlarmConditions();
            string mapKey = assetId + ":" + conditionKey;
            Assert.True(conditions.TryGetValue(mapKey, out AlarmConditionState initial));

            InvokeReportAlarm(assetId, second);
            Assert.True(conditions.TryGetValue(mapKey, out AlarmConditionState afterSecond));

            Assert.Single(conditions, kvp => kvp.Key == mapKey);
            Assert.Same(initial, afterSecond);
        }

        [Fact]
        public void ReportAlarm_maps_enabled_active_acked_states_and_boolean_ids()
        {
            string assetId = "asset-state-" + Guid.NewGuid().ToString("N");
            EnsureEventSource(assetId);

            AlarmEvent alarm = new AlarmEvent
            {
                ConditionKey = "state-map",
                Source = "Compressor1",
                ConditionName = "HighPressure",
                Severity = 500,
                Message = "Pressure threshold exceeded",
                Enabled = false,
                Active = true,
                Acknowledged = false,
                Time = DateTime.UtcNow
            };

            InvokeReportAlarm(assetId, alarm);
            AlarmConditionState condition = GetCondition(assetId + ":state-map");

            Assert.Equal("Disabled", condition.EnabledState?.Value.Text);
            Assert.False(condition.EnabledState?.Id?.Value ?? true);

            Assert.Equal("Active", condition.ActiveState?.Value.Text);
            Assert.True(condition.ActiveState?.Id?.Value ?? false);

            Assert.Equal("Unacknowledged", condition.AckedState?.Value.Text);
            Assert.False(condition.AckedState?.Id?.Value ?? true);
        }

        [Fact]
        public void ReportAlarm_maps_retain_time_and_receivetime_as_expected()
        {
            string assetId = "asset-time-" + Guid.NewGuid().ToString("N");
            EnsureEventSource(assetId);

            DateTime fixedTime = new DateTime(2026, 7, 29, 12, 0, 0, DateTimeKind.Utc);
            DateTime beforeFirst = DateTime.UtcNow;
            InvokeReportAlarm(assetId, new AlarmEvent
            {
                ConditionKey = "retain-false",
                Source = "LineA",
                ConditionName = "Warning",
                Severity = 10,
                Message = "warn",
                Enabled = true,
                Active = false,
                Acknowledged = true,
                Time = fixedTime
            });
            DateTime afterFirst = DateTime.UtcNow;

            AlarmConditionState first = GetCondition(assetId + ":retain-false");
            Assert.False(first.Retain?.Value ?? true);
            // Time is a DateTimeUtc in SDK 2.0.0; convert so this compares DateTime to
            // DateTime rather than a DateTime to a boxed DateTimeUtc (never equal).
            Assert.Equal(fixedTime, (DateTime?)first.Time?.Value);
            Assert.InRange((DateTime?)first.ReceiveTime?.Value ?? DateTime.MinValue, beforeFirst.AddSeconds(-1), afterFirst.AddSeconds(1));

            DateTime beforeSecond = DateTime.UtcNow;
            InvokeReportAlarm(assetId, new AlarmEvent
            {
                ConditionKey = "retain-true",
                Source = "LineB",
                ConditionName = "Alarm",
                Severity = 900,
                Message = "alarm",
                Enabled = true,
                Active = true,
                Acknowledged = true,
                Time = default
            });
            DateTime afterSecond = DateTime.UtcNow;

            AlarmConditionState second = GetCondition(assetId + ":retain-true");
            Assert.True(second.Retain?.Value ?? false);
            Assert.InRange((DateTime?)second.Time?.Value ?? DateTime.MinValue, beforeSecond.AddSeconds(-1), afterSecond.AddSeconds(1));
            Assert.InRange((DateTime?)second.ReceiveTime?.Value ?? DateTime.MinValue, beforeSecond.AddSeconds(-1), afterSecond.AddSeconds(1));
        }

        [Fact]
        public void ReportAlarm_creates_the_condition_type_of_the_event_with_its_limit_state()
        {
            string assetId = "asset-type-" + Guid.NewGuid().ToString("N");
            EnsureEventSource(assetId);

            InvokeReportAlarm(assetId, new AlarmEvent
            {
                EventType = "NonExclusiveLevelAlarmType",
                Source = "Tank1",
                ConditionName = "Level",
                LimitState = "High",
                Severity = 700,
                Enabled = true,
                Active = true,
                ConditionClassName = "Process",
                Quality = StatusCodes.UncertainLastUsableValue.Code,
                Attributes = new Dictionary<string, object> { ["Area"] = "North" }
            });

            AlarmConditionState condition = GetCondition(assetId + ":Tank1:Level");
            NonExclusiveLevelAlarmState level = Assert.IsType<NonExclusiveLevelAlarmState>(condition);
            Assert.True(level.HighState?.Id?.Value ?? false);
            Assert.False(level.LowState?.Id?.Value ?? true);
            Assert.False(level.HighHighState?.Id?.Value ?? true);
            Assert.Equal("Tank1.Level", condition.BrowseName.Name);
            Assert.Equal("Process", condition.ConditionClassName?.Value.Text);
            Assert.Equal(StatusCodes.UncertainLastUsableValue.Code, condition.Quality?.Value.Code);

            BaseVariableState area = condition.FindChild(_nodeManager.SystemContext, new QualifiedName("Area", condition.NodeId.NamespaceIndex)) as BaseVariableState;
            Assert.NotNull(area);
            Assert.Equal("North", area.Value);
        }

        [Fact]
        public void ReportAlarm_reports_events_of_non_condition_types_without_a_condition()
        {
            string assetId = "asset-simple-" + Guid.NewGuid().ToString("N");
            EnsureEventSource(assetId);

            InvokeReportAlarm(assetId, new AlarmEvent
            {
                EventType = "DeviceFailureEventType",
                Source = "Pump",
                Message = "failed",
                Severity = 900
            });

            Assert.DoesNotContain(GetAlarmConditions().Keys, key => key.StartsWith(assetId + ":", StringComparison.Ordinal));
        }

        [Fact]
        public void Acknowledge_and_enable_are_forwarded_to_a_condition_asset()
        {
            string assetId = "asset-ack-" + Guid.NewGuid().ToString("N");
            EnsureEventSource(assetId);
            var asset = new FakeConditionAsset { AcknowledgeResult = StatusCodes.BadConditionBranchAlreadyAcked.Code };
            var assets = (ConcurrentDictionary<string, Interfaces.IAsset>)GetPrivateField("_assets");
            assets[assetId] = asset;
            try
            {
                byte[] eventId = { 1, 2, 3 };
                InvokeReportAlarm(assetId, new AlarmEvent
                {
                    Source = "Boiler",
                    ConditionName = "HighTemp",
                    EventId = eventId,
                    Enabled = true,
                    Active = true
                });

                AlarmConditionState condition = GetCondition(assetId + ":Boiler:HighTemp");
                Assert.Equal(eventId, condition.EventId.Value.ToArray());

                ServiceResult ack = condition.OnAcknowledge(_nodeManager.SystemContext, condition, ByteString.From(eventId), new LocalizedText("seen"));
                Assert.Equal(StatusCodes.BadConditionBranchAlreadyAcked.Code, ack.StatusCode.Code);
                Assert.Equal(eventId, asset.AcknowledgedEventId);
                Assert.Equal("seen", asset.AcknowledgeComment);
                Assert.False(string.IsNullOrEmpty(asset.Acknowledger));

                ServiceResult disable = condition.OnEnableDisable(_nodeManager.SystemContext, condition, false);
                Assert.True(ServiceResult.IsGood(disable));
                Assert.Equal(("Boiler", "HighTemp", false), asset.EnableCall);
            }
            finally
            {
                assets.TryRemove(assetId, out _);
            }
        }

        [Fact]
        public void Acknowledge_of_a_condition_of_an_asset_without_condition_methods_is_not_supported()
        {
            string assetId = "asset-noack-" + Guid.NewGuid().ToString("N");
            EnsureEventSource(assetId);
            InvokeReportAlarm(assetId, new AlarmEvent { Source = "S", ConditionName = "C", Active = true });

            AlarmConditionState condition = GetCondition(assetId + ":S:C");
            ServiceResult ack = condition.OnAcknowledge(_nodeManager.SystemContext, condition, condition.EventId.Value, new LocalizedText(string.Empty));
            Assert.Equal(StatusCodes.BadNotSupported.Code, ack.StatusCode.Code);
        }

        private sealed class FakeConditionAsset : Interfaces.IConditionAsset
        {
            public uint AcknowledgeResult { get; set; }

            public byte[] AcknowledgedEventId { get; private set; }

            public string AcknowledgeComment { get; private set; }

            public string Acknowledger { get; private set; }

            public (string Source, string Condition, bool Enable) EnableCall { get; private set; }

#pragma warning disable CS0067 // The event is never used
            public event EventHandler<AlarmEvent> AlarmReceived;
#pragma warning restore CS0067

            public bool IsConnected => true;

            public Task<uint> AcknowledgeAsync(byte[] eventId, string comment, string acknowledgerId, CancellationToken cancellationToken = default)
            {
                AcknowledgedEventId = eventId;
                AcknowledgeComment = comment;
                Acknowledger = acknowledgerId;
                return Task.FromResult(AcknowledgeResult);
            }

            public Task<uint> SetConditionEnabledAsync(string source, string conditionName, bool enable, CancellationToken cancellationToken = default)
            {
                EnableCall = (source, conditionName, enable);
                return Task.FromResult(0u);
            }

            public Task<IReadOnlyList<AlarmEvent>> RefreshConditionsAsync(CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<AlarmEvent>>(Array.Empty<AlarmEvent>());

            public void StartEventSubscription() { }

            public void RefreshEventSubscription() { }

            public void StopEventSubscription() { }

            public string GetRemoteEndpoint() => "fake";

            public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default) => Task.FromResult<object>(null);

            public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
                => Task.FromResult<AssetActionResult>(null);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private void EnsureEventSource(string assetId)
        {
            var eventSources = (ConcurrentDictionary<string, BaseObjectState>)GetPrivateField("_eventSources");
            eventSources[assetId] = new BaseObjectState(parent: null)
            {
                NodeId = new NodeId("event-source-" + assetId, 2),
                BrowseName = new QualifiedName("event-source-" + assetId, 2),
                DisplayName = new LocalizedText("event-source-" + assetId)
            };
        }

        private void InvokeReportAlarm(string assetId, AlarmEvent alarm)
        {
            MethodInfo report = _sut.GetMethod("ReportAlarm", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(report);
            report.Invoke(_nodeManager, new object[] { assetId, alarm });
        }

        private ConcurrentDictionary<string, AlarmConditionState> GetAlarmConditions()
            => (ConcurrentDictionary<string, AlarmConditionState>)GetPrivateField("_alarmConditions");

        private AlarmConditionState GetCondition(string key)
        {
            ConcurrentDictionary<string, AlarmConditionState> map = GetAlarmConditions();
            Assert.True(map.TryGetValue(key, out AlarmConditionState condition), $"Condition key '{key}' not found.");
            return condition;
        }

        private object GetPrivateField(string name)
        {
            FieldInfo field = _sut.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            object value = field.GetValue(_nodeManager);
            Assert.NotNull(value);
            return value;
        }
    }
}
