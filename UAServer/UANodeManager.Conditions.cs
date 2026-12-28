namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Server;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Projects the events of eventing assets to OPC UA events and Alarms &amp; Conditions.
    /// Conditions become Nodes below the asset's <c>Alarms</c> object, typed by
    /// <see cref="AlarmEvent.EventType"/>; their Acknowledge, Enable and Disable methods and
    /// ConditionRefresh are mapped onto <see cref="IConditionAsset"/> when the asset implements it.
    /// </summary>
    public partial class UANodeManager
    {
        // The acknowledger ID of anonymous sessions, which identifies this server to the asset.
        private const string ConsumerName = "UA Edge Translator";

        private static readonly TimeSpan s_conditionMethodTimeout = TimeSpan.FromSeconds(30);

        private static readonly Dictionary<string, Func<NodeState, AlarmConditionState>> s_conditionTypes = new(StringComparer.Ordinal)
        {
            ["AlarmConditionType"] = parent => new AlarmConditionState(parent),
            ["LimitAlarmType"] = parent => new LimitAlarmState(parent),
            ["ExclusiveLimitAlarmType"] = parent => new ExclusiveLimitAlarmState(parent),
            ["ExclusiveLevelAlarmType"] = parent => new ExclusiveLevelAlarmState(parent),
            ["NonExclusiveLimitAlarmType"] = parent => new NonExclusiveLimitAlarmState(parent),
            ["NonExclusiveLevelAlarmType"] = parent => new NonExclusiveLevelAlarmState(parent),
            ["NonExclusiveDeviationAlarmType"] = parent => new NonExclusiveDeviationAlarmState(parent),
            ["DiscreteAlarmType"] = parent => new DiscreteAlarmState(parent),
            ["OffNormalAlarmType"] = parent => new OffNormalAlarmState(parent),
            ["TripAlarmType"] = parent => new TripAlarmState(parent)
        };

        private static readonly Dictionary<string, Func<NodeState, BaseEventState>> s_eventTypes = new(StringComparer.Ordinal)
        {
            ["BaseEventType"] = parent => new BaseEventState(parent),
            ["SystemEventType"] = parent => new SystemEventState(parent),
            ["DeviceFailureEventType"] = parent => new DeviceFailureEventState(parent),
            ["AuditEventType"] = parent => new AuditEventState(parent)
        };

        // The most recent event of each projected condition, by condition NodeId: the
        // Enable and Disable methods address the asset's condition by its source and name.
        private readonly ConcurrentDictionary<NodeId, AlarmEvent> _conditionEvents = new();

        // Serializes projecting alarms onto the condition Nodes, which the alarm workers
        // and ConditionRefresh update concurrently.
        private readonly Lock _alarmLock = new();

        /// <summary>Reports <paramref name="alarm"/> of asset <paramref name="assetId"/> as an OPC UA event.</summary>
        private void ReportAlarm(string assetId, AlarmEvent alarm)
        {
            if (!_eventSources.TryGetValue(assetId, out BaseObjectState source))
            {
                return;
            }

            BaseEventState e;
            lock (_alarmLock)
            {
                e = IsConditionEvent(alarm)
                    ? ProjectCondition(assetId, source, alarm)
                    : CreateSimpleEvent(assetId, source, alarm);
            }

            Server.ReportEvent(e);
            PublishAlarm(assetId, source, alarm, e);
        }

        private static bool IsConditionEvent(AlarmEvent alarm) =>
            string.IsNullOrEmpty(alarm.EventType) || s_conditionTypes.ContainsKey(alarm.EventType);

        private static string ConditionKeyOf(string assetId, AlarmEvent alarm) =>
            string.IsNullOrWhiteSpace(alarm.ConditionKey)
                ? assetId + ":" + alarm.Source + ":" + alarm.ConditionName
                : assetId + ":" + alarm.ConditionKey;

        /// <summary>
        /// Updates the condition Node of <paramref name="alarm"/>, creating it on its first
        /// event, and returns it. Must be called while holding <c>_alarmLock</c>.
        /// </summary>
        private AlarmConditionState ProjectCondition(string assetId, BaseObjectState source, AlarmEvent alarm)
        {
            string conditionKey = ConditionKeyOf(assetId, alarm);
            AlarmConditionState condition = _alarmConditions.GetOrAdd(conditionKey, key => CreateCondition(assetId, source, key, alarm));

            DateTime now = DateTime.UtcNow;
            DateTime time = alarm.Time == default ? now : alarm.Time;
            ushort namespaceIndex = source.NodeId.NamespaceIndex;

            condition.EventId.Value = alarm.EventId is { Length: > 0 } eventId
                ? ByteString.From(eventId)
                : ByteString.From(Guid.NewGuid().ToByteArray());

            condition.SetChildValue(SystemContext, BrowseNames.SourceNode, source.NodeId, false);
            condition.SetChildValue(SystemContext, BrowseNames.SourceName, alarm.Source ?? assetId, false);
            condition.SetChildValue(SystemContext, BrowseNames.ConditionName, alarm.ConditionName ?? alarm.Source ?? assetId, false);
            condition.SetChildValue(SystemContext, BrowseNames.Severity, (ushort)Math.Clamp(alarm.Severity, 0, ushort.MaxValue), false);
            condition.SetChildValue(SystemContext, BrowseNames.Message, new LocalizedText(alarm.Message ?? string.Empty), false);
            condition.SetChildValue(SystemContext, BrowseNames.Time, (DateTimeUtc)time, false);
            condition.SetChildValue(SystemContext, BrowseNames.ReceiveTime, (DateTimeUtc)(alarm.ReceiveTime ?? now), false);
            condition.SetChildValue(SystemContext, BrowseNames.Retain, alarm.Retain ?? (alarm.Active || !alarm.Acknowledged), false);
            condition.SetChildValue(SystemContext, BrowseNames.Quality, new StatusCode(alarm.Quality), false);
            condition.SetChildValue(SystemContext, BrowseNames.ClientUserId, alarm.ClientUserId ?? alarm.ActorId ?? string.Empty, false);
            condition.SetChildValue(SystemContext, BrowseNames.Comment, new LocalizedText(alarm.Comment ?? string.Empty), false);

            if (!string.IsNullOrEmpty(alarm.ConditionClassName))
            {
                if (condition.ConditionClassName == null)
                {
                    condition.AddConditionClassName(SystemContext, New(SystemContext, null));
                }

                condition.ConditionClassName.Value = new LocalizedText(alarm.ConditionClassName);
            }

            condition.SetChildValue(SystemContext, BrowseNames.EnabledState, new LocalizedText(alarm.Enabled ? "Enabled" : "Disabled"), false);
            condition.SetChildValue(SystemContext, BrowseNames.ActiveState, new LocalizedText(alarm.Active ? "Active" : "Inactive"), false);
            condition.SetChildValue(SystemContext, BrowseNames.AckedState, new LocalizedText(alarm.Acknowledged ? "Acknowledged" : "Unacknowledged"), false);

            condition.EnabledState?.SetChildValue(SystemContext, BrowseNames.Id, alarm.Enabled, false);
            condition.ActiveState?.SetChildValue(SystemContext, BrowseNames.Id, alarm.Active, false);
            condition.AckedState?.SetChildValue(SystemContext, BrowseNames.Id, alarm.Acknowledged, false);

            if (condition.ActiveState != null && alarm.ActiveTime is DateTime activeTime && activeTime != default)
            {
                if (condition.ActiveState.TransitionTime == null)
                {
                    condition.ActiveState.AddTransitionTime(SystemContext, New(SystemContext, null));
                }

                condition.ActiveState.TransitionTime.Value = (DateTimeUtc)activeTime;
            }

            if (condition.ActiveState != null && !string.IsNullOrEmpty(alarm.SubConditionName))
            {
                if (condition.ActiveState.EffectiveDisplayName == null)
                {
                    condition.ActiveState.AddEffectiveDisplayName(SystemContext, New(SystemContext, null));
                }

                condition.ActiveState.EffectiveDisplayName.Value = new LocalizedText(alarm.SubConditionName);
            }

            ProjectLimitState(condition, alarm);
            ProjectAttributes(condition, alarm, namespaceIndex);

            _conditionEvents[condition.NodeId] = alarm;
            return condition;
        }

        private AlarmConditionState CreateCondition(string assetId, BaseObjectState source, string conditionKey, AlarmEvent alarm)
        {
            Func<NodeState, AlarmConditionState> factory = string.IsNullOrEmpty(alarm.EventType)
                ? s_conditionTypes["AlarmConditionType"]
                : s_conditionTypes[alarm.EventType];

            AlarmConditionState condition = factory(source);

            string name = alarm.ConditionName ?? alarm.Source ?? assetId;
            if (!string.IsNullOrEmpty(alarm.Source) && !string.IsNullOrEmpty(alarm.ConditionName))
            {
                name = alarm.Source + "." + alarm.ConditionName;
            }

            ushort namespaceIndex = source.NodeId.NamespaceIndex;
            NodeId nodeId = new(assetId + "_Alarms_" + conditionKey[(assetId.Length + 1)..], namespaceIndex);

            condition.SymbolicName = name;
            condition.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            condition.Create(SystemContext, nodeId, new QualifiedName(name, namespaceIndex), new LocalizedText(name), true);

            switch (condition)
            {
                case NonExclusiveLimitAlarmState nonExclusive:
                    nonExclusive.AddHighHighState(SystemContext, New(SystemContext, null));
                    nonExclusive.AddHighState(SystemContext, New(SystemContext, null));
                    nonExclusive.AddLowState(SystemContext, New(SystemContext, null));
                    nonExclusive.AddLowLowState(SystemContext, New(SystemContext, null));
                    break;
            }

            condition.SetChildValue(SystemContext, BrowseNames.ConditionClassId, ObjectTypeIds.BaseConditionClassType, false);
            condition.SetChildValue(SystemContext, BrowseNames.BranchId, NodeId.Null, false);
            condition.AutoReportStateChanges = false;

            condition.OnAcknowledge = (context, _, eventId, comment) => OnAcknowledgeCondition(assetId, context, eventId, comment);
            condition.OnEnableDisable = (_, state, enabling) => OnEnableDisableCondition(assetId, state, enabling);
            condition.OnAddComment = (_, _, _, _) => StatusCodes.BadNotSupported;

            source.AddChild(condition);
            source.AddReference(ReferenceTypeIds.HasCondition, false, condition.NodeId);
            condition.AddReference(ReferenceTypeIds.HasCondition, true, source.NodeId);

            // Synchronous registration: this runs inside the _alarmConditions.GetOrAdd
            // factory while _alarmLock is held, where nothing can be awaited.
            AddNode(condition);

            return condition;
        }

        private void ProjectLimitState(AlarmConditionState condition, AlarmEvent alarm)
        {
            LimitAlarmStates limit = alarm.Active ? ToLimitAlarmState(alarm.LimitState) : LimitAlarmStates.Inactive;

            switch (condition)
            {
                case ExclusiveLimitAlarmState exclusive:
                    exclusive.SetLimitState(SystemContext, limit);
                    break;
                case NonExclusiveLimitAlarmState nonExclusive:
                    nonExclusive.HighHighState?.SetChildValue(SystemContext, BrowseNames.Id, limit == LimitAlarmStates.HighHigh, false);
                    nonExclusive.HighState?.SetChildValue(SystemContext, BrowseNames.Id, limit == LimitAlarmStates.High, false);
                    nonExclusive.LowState?.SetChildValue(SystemContext, BrowseNames.Id, limit == LimitAlarmStates.Low, false);
                    nonExclusive.LowLowState?.SetChildValue(SystemContext, BrowseNames.Id, limit == LimitAlarmStates.LowLow, false);
                    break;
            }
        }

        private static LimitAlarmStates ToLimitAlarmState(string limitState) => limitState switch
        {
            "HighHigh" => LimitAlarmStates.HighHigh,
            "High" => LimitAlarmStates.High,
            "Low" => LimitAlarmStates.Low,
            "LowLow" => LimitAlarmStates.LowLow,
            _ => LimitAlarmStates.Inactive
        };

        /// <summary>
        /// Reports the vendor attributes of <paramref name="alarm"/> as Properties of the event,
        /// named in the asset's namespace, so that event filters can select them.
        /// </summary>
        private void ProjectAttributes(BaseEventState e, AlarmEvent alarm, ushort namespaceIndex)
        {
            if (alarm.Attributes == null)
            {
                return;
            }

            foreach ((string name, object value) in alarm.Attributes)
            {
                if (string.IsNullOrEmpty(name) || value == null)
                {
                    continue;
                }

                QualifiedName browseName = new(name, namespaceIndex);
                if (e.FindChild(SystemContext, browseName) is not BaseVariableState property)
                {
                    PropertyState created = new(e);
                    created.Create(SystemContext, New(SystemContext, null), browseName, new LocalizedText(name), true);
                    e.AddChild(created);
                    property = created;
                }

                try
                {
                    // Runtime-typed vendor attribute value: see the note in NodeFactory.CreateVariable.
#pragma warning disable CS0618 // Type or member is obsolete
                    property.WrappedValue = new Variant(value, TypeInfo.Construct(value));
#pragma warning restore CS0618
                }
                catch (Exception ex) when (ex is ArgumentException or ServiceResultException)
                {
                    property.WrappedValue = Variant.From(value.ToString());
                }
            }
        }

        private BaseEventState CreateSimpleEvent(string assetId, BaseObjectState source, AlarmEvent alarm)
        {
            DateTime now = DateTime.UtcNow;
            DateTime time = alarm.Time == default ? now : alarm.Time;
            EventSeverity severity = (EventSeverity)Math.Clamp(alarm.Severity, 1, 1000);
            LocalizedText message = new(alarm.Message ?? string.Empty);

            BaseEventState e = s_eventTypes[alarm.EventType](source);
            if (e is AuditEventState audit)
            {
                audit.Initialize(SystemContext, source, severity, message, true, time);
                audit.SetChildValue(SystemContext, BrowseNames.ClientUserId, alarm.ClientUserId ?? alarm.ActorId ?? string.Empty, false);
                if (alarm.Fields != null && alarm.Fields.TryGetValue("ServerId", out object serverId) && serverId is string server)
                {
                    audit.SetChildValue(SystemContext, BrowseNames.ServerId, server, false);
                }
            }
            else
            {
                e.Initialize(SystemContext, source, severity, message);
            }

            if (alarm.EventId is { Length: > 0 } eventId)
            {
                e.EventId.Value = ByteString.From(eventId);
            }

            e.SetChildValue(SystemContext, BrowseNames.SourceNode, source.NodeId, false);
            e.SetChildValue(SystemContext, BrowseNames.SourceName, alarm.Source ?? assetId, false);
            e.SetChildValue(SystemContext, BrowseNames.Time, (DateTimeUtc)time, false);
            e.SetChildValue(SystemContext, BrowseNames.ReceiveTime, (DateTimeUtc)(alarm.ReceiveTime ?? now), false);
            e.SetChildValue(SystemContext, BrowseNames.Severity, (ushort)Math.Clamp(alarm.Severity, 0, ushort.MaxValue), false);

            ProjectAttributes(e, alarm, source.NodeId.NamespaceIndex);
            return e;
        }

        private ServiceResult OnAcknowledgeCondition(string assetId, ISystemContext context, ByteString eventId, LocalizedText comment)
        {
            if (!_assets.TryGetValue(assetId, out IAsset asset) || asset is not IConditionAsset conditionAsset)
            {
                return StatusCodes.BadNotSupported;
            }

            string acknowledger = string.IsNullOrWhiteSpace(context?.UserId) ? ConsumerName : context.UserId;
            byte[] id = eventId.ToArray();
            return CallConditionMethod(assetId, "Acknowledge", token => conditionAsset.AcknowledgeAsync(id, comment.Text ?? string.Empty, acknowledger, token));
        }

        private ServiceResult OnEnableDisableCondition(string assetId, ConditionState condition, bool enabling)
        {
            if (!_assets.TryGetValue(assetId, out IAsset asset) || asset is not IConditionAsset conditionAsset)
            {
                return StatusCodes.BadNotSupported;
            }

            if (!_conditionEvents.TryGetValue(condition.NodeId, out AlarmEvent last))
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            return CallConditionMethod(assetId, enabling ? "Enable" : "Disable", token => conditionAsset.SetConditionEnabledAsync(last.Source, last.ConditionName, enabling, token));
        }

        private static ServiceResult CallConditionMethod(string assetId, string method, Func<CancellationToken, Task<uint>> call)
        {
            using CancellationTokenSource timeout = new(s_conditionMethodTimeout);
            try
            {
                // The SDK calls condition method handlers synchronously.
                uint status = Task.Run(() => call(timeout.Token), timeout.Token).GetAwaiter().GetResult();
                return new ServiceResult(status);
            }
            catch (OperationCanceledException)
            {
                return StatusCodes.BadTimeout;
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "{Method} of a condition of asset {AssetId} failed.", method, assetId);
                return StatusCodes.BadUnexpectedError;
            }
        }

        /// <summary>
        /// Adds the current state of the conditions of the eventing assets to a ConditionRefresh.
        /// The SDK reports the RefreshStartEvent and RefreshEndEvent around this call.
        /// </summary>
        public override async ValueTask<ServiceResult> ConditionRefreshAsync(OperationContext context, IList<IEventMonitoredItem> monitoredItems, CancellationToken cancellationToken = default)
        {
            if (monitoredItems == null)
            {
                return ServiceResult.Good;
            }

            ServiceResult result = await base.ConditionRefreshAsync(context, monitoredItems, cancellationToken).ConfigureAwait(false);

            Dictionary<string, List<BaseEventState>> refreshed = new(StringComparer.Ordinal);

            foreach (IEventMonitoredItem monitoredItem in monitoredItems)
            {
                if (monitoredItem == null)
                {
                    continue;
                }

                IEnumerable<string> assetIds = monitoredItem.NodeId == ObjectIds.Server
                    ? _eventSources.Keys
                    : _eventSources.Where(entry => entry.Value.NodeId == monitoredItem.NodeId).Select(entry => entry.Key);

                foreach (string assetId in assetIds.ToArray())
                {
                    if (!refreshed.TryGetValue(assetId, out List<BaseEventState> conditions))
                    {
                        conditions = await RefreshConditionsAsync(assetId, cancellationToken).ConfigureAwait(false);
                        refreshed[assetId] = conditions;
                    }

                    foreach (BaseEventState condition in conditions)
                    {
                        monitoredItem.QueueEvent(condition);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Returns the retained conditions of <paramref name="assetId"/>: those the asset
        /// reports on a refresh when it implements <see cref="IConditionAsset"/>, otherwise
        /// the retained conditions projected so far.
        /// </summary>
        private async Task<List<BaseEventState>> RefreshConditionsAsync(string assetId, CancellationToken cancellationToken)
        {
            List<BaseEventState> conditions = new();
            if (!_eventSources.TryGetValue(assetId, out BaseObjectState source))
            {
                return conditions;
            }

            if (_assets.TryGetValue(assetId, out IAsset asset) && asset is IConditionAsset conditionAsset)
            {
                IReadOnlyList<AlarmEvent> events;
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(s_conditionMethodTimeout);
                try
                {
                    events = await conditionAsset.RefreshConditionsAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "ConditionRefresh of asset {AssetId} failed.", assetId);
                    return conditions;
                }

                lock (_alarmLock)
                {
                    foreach (AlarmEvent alarm in events ?? Array.Empty<AlarmEvent>())
                    {
                        if (alarm != null && IsConditionEvent(alarm))
                        {
                            conditions.Add(ProjectCondition(assetId, source, alarm));
                        }
                    }
                }

                return conditions;
            }

            string prefix = assetId + ":";
            lock (_alarmLock)
            {
                conditions.AddRange(_alarmConditions
                    .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal) && entry.Value.Retain?.Value == true)
                    .Select(entry => entry.Value));
            }

            return conditions;
        }

        /// <summary>Forgets the conditions projected for <paramref name="assetName"/>.</summary>
        private void RemoveAlarmConditions(string assetName)
        {
            foreach (var entry in _alarmConditions.Where(e => e.Key.StartsWith(assetName + ":", StringComparison.Ordinal)).ToArray())
            {
                if (_alarmConditions.TryRemove(entry.Key, out AlarmConditionState condition))
                {
                    _conditionEvents.TryRemove(condition.NodeId, out _);
                }
            }
        }
    }
}
