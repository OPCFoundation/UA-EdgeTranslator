namespace Opc.Ua.Edge.Translator.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Protocol-neutral alarm, condition, or event supplied by an eventing asset.
    /// The host projects these values to OPC UA events and Alarms &amp; Conditions.
    /// </summary>
    public sealed class AlarmEvent
    {
        /// <summary>
        /// Browse name of the OPC UA event type to report, for example
        /// <c>ExclusiveLevelAlarmType</c> or <c>AuditEventType</c>. When it is null the event
        /// is reported as an <c>AlarmConditionType</c> condition.
        /// </summary>
        public string EventType { get; init; }

        /// <summary>
        /// The EventId of the event. Drivers whose conditions can be acknowledged encode in it
        /// what they need to identify the event again; see <see cref="Interfaces.IConditionAsset"/>.
        /// </summary>
        public byte[] EventId { get; init; }

        public string ConditionClassName { get; init; }

        /// <summary>The OPC UA status code of the quality of the condition's source.</summary>
        public uint Quality { get; init; }

        /// <summary>When the condition, or its active subcondition, last became active.</summary>
        public DateTime? ActiveTime { get; init; }

        /// <summary>When the driver received the event; the host uses the current time when it is null.</summary>
        public DateTime? ReceiveTime { get; init; }

        /// <summary>The exceeded limit of a limit alarm: <c>HighHigh</c>, <c>High</c>, <c>Low</c>, or <c>LowLow</c>.</summary>
        public string LimitState { get; init; }

        /// <summary>The Retain flag; when it is null the host derives it from the condition state.</summary>
        public bool? Retain { get; init; }

        /// <summary>The user who caused the event, such as the acknowledger of a condition or the actor of a tracking event.</summary>
        public string ClientUserId { get; init; }

        /// <summary>
        /// The event as the binding defines its payload: OPC UA event field browse names mapped to
        /// values, with nested dictionaries for TwoStateVariable fields such as <c>ActiveState</c>.
        /// When present, subscribeevent delivers these members instead of the legacy ones.
        /// </summary>
        public IReadOnlyDictionary<string, object> Fields { get; init; }

        /// <summary>
        /// Further fields of the event (vendor event attributes), reported as event fields of the
        /// asset's namespace under their names.
        /// </summary>
        public IReadOnlyDictionary<string, object> Attributes { get; init; }

        public string ConditionKey { get; init; }

        public string Source { get; init; }

        public string ConditionName { get; init; }

        public string SubConditionName { get; init; }

        public int Category { get; init; }

        public int Severity { get; init; }

        public string Message { get; init; }

        public DateTime Time { get; init; }

        public bool Enabled { get; init; } = true;

        public bool Active { get; init; }

        public bool Acknowledged { get; init; }

        public string ActorId { get; init; }

        public string Comment { get; init; }
    }
}
