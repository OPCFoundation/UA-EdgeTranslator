namespace Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;

    /// <summary>An event of an OPC A&amp;E ONEVENTSTRUCT, independent of the COM interop library.</summary>
    public sealed class OpcAeEventData
    {
        public string Source { get; init; }

        /// <summary>ftTime, in UTC.</summary>
        public DateTime Time { get; init; }

        public string Message { get; init; }

        /// <summary>OPC_SIMPLE_EVENT (1), OPC_TRACKING_EVENT (2) or OPC_CONDITION_EVENT (4).</summary>
        public int EventType { get; init; }

        public int Category { get; init; }

        public int Severity { get; init; }

        public string ConditionName { get; init; }

        public string SubConditionName { get; init; }

        public int ChangeMask { get; init; }

        /// <summary>wNewState: OPC_CONDITION_ENABLED (1), OPC_CONDITION_ACTIVE (2) and OPC_CONDITION_ACKED (4).</summary>
        public int NewState { get; init; }

        public short Quality { get; init; }

        public bool AckRequired { get; init; }

        /// <summary>ftActiveTime, in UTC.</summary>
        public DateTime ActiveTime { get; init; }

        public int Cookie { get; init; }

        public string ActorId { get; init; }

        /// <summary>The returned attributes in the order of opcaev:attributeIds, named by their descriptions.</summary>
        public IReadOnlyList<KeyValuePair<string, object>> Attributes { get; init; } = Array.Empty<KeyValuePair<string, object>>();
    }

    /// <summary>The source, condition, active time and cookie that identify an OPC A&amp;E event for AckCondition.</summary>
    public readonly record struct OpcAeEventKey(string Source, string ConditionName, DateTime ActiveTime, int Cookie);

    /// <summary>The mapping of OPC A&amp;E events onto OPC UA events and conditions, as the OPC A&amp;E binding specifies.</summary>
    public static class OpcAeMapping
    {
        public const int SimpleEvent = 1;
        public const int TrackingEvent = 2;
        public const int ConditionEvent = 4;

        public const int ConditionEnabled = 1;
        public const int ConditionActive = 2;
        public const int ConditionAcked = 4;

        private static readonly HashSet<string> s_alarmTypes = new(StringComparer.Ordinal)
        {
            "AlarmConditionType", "LimitAlarmType", "ExclusiveLevelAlarmType", "NonExclusiveLevelAlarmType",
            "NonExclusiveDeviationAlarmType", "DiscreteAlarmType", "OffNormalAlarmType", "TripAlarmType"
        };

        /// <summary>The members of an event notification, which event attributes must not replace.</summary>
        private static readonly HashSet<string> s_memberNames = new(StringComparer.Ordinal)
        {
            "EventId", "EventType", "SourceName", "Time", "ReceiveTime", "Message", "Severity", "ActionTimeStamp", "Status",
            "ServerId", "ClientUserId", "ConditionClassName", "ConditionName", "Quality", "Retain", "EnabledState",
            "ActiveState", "AckedState", "Comment", "LimitState", "HighHighState", "HighState", "LowState", "LowLowState"
        };

        /// <summary>
        /// Normalizes a recommended category description or condition name for comparison: the case is ignored,
        /// and a space matches an underscore or nothing.
        /// </summary>
        public static string Normalize(string name) =>
            name == null ? string.Empty : name.Replace(" ", string.Empty).Replace("_", string.Empty).ToUpperInvariant();

        /// <summary>True when the OPC UA event type is AlarmConditionType or one of its subtypes.</summary>
        public static bool IsAlarmType(string eventType) => s_alarmTypes.Contains(eventType);

        /// <summary>Selects the OPC UA event type of an event from its event type, category description and condition name.</summary>
        public static string SelectEventType(int eventType, string categoryDescription, string conditionName)
        {
            string category = Normalize(categoryDescription);
            string condition = Normalize(conditionName);

            if ((eventType & ConditionEvent) != 0)
            {
                return category switch
                {
                    "LEVEL" => condition switch
                    {
                        "PVLEVEL" or "SPLEVEL" => "ExclusiveLevelAlarmType",
                        "HIHI" or "HI" or "LO" or "LOLO" => "NonExclusiveLevelAlarmType",
                        _ => "LimitAlarmType"
                    },
                    "DEVIATION" => "NonExclusiveDeviationAlarmType",
                    "DISCRETE" => condition switch
                    {
                        "CFN" => "OffNormalAlarmType",
                        "TRIP" => "TripAlarmType",
                        _ => "DiscreteAlarmType"
                    },
                    _ => "AlarmConditionType"
                };
            }

            if ((eventType & TrackingEvent) != 0)
            {
                return "AuditEventType";
            }

            return category switch
            {
                "DEVICEFAILURE" => "DeviceFailureEventType",
                "SYSTEMMESSAGE" => "SystemEventType",
                _ => "BaseEventType"
            };
        }

        /// <summary>
        /// Returns the limit a limit or deviation alarm exceeded, selected by its subcondition name or else its
        /// condition name: <c>HighHigh</c>, <c>High</c>, <c>Low</c> or <c>LowLow</c>; null when neither selects one.
        /// </summary>
        public static string SelectLimit(string subConditionName, string conditionName) =>
            LimitOf(subConditionName) ?? LimitOf(conditionName);

        private static string LimitOf(string name) => Normalize(name) switch
        {
            "HIHI" => "HighHigh",
            "HI" or "DVHI" => "High",
            "LO" or "DVLO" => "Low",
            "LOLO" => "LowLow",
            _ => null
        };

        /// <summary>
        /// Converts an OPC A&amp;E event into the event the host reports, with the event notification of the binding as
        /// its Fields.
        /// </summary>
        public static AlarmEvent ToAlarmEvent(OpcAeEventData e, string categoryDescription, string serverUri, DateTime receiveTime)
        {
            ArgumentNullException.ThrowIfNull(e);

            string eventType = SelectEventType(e.EventType, categoryDescription, e.ConditionName);
            bool isCondition = IsAlarmType(eventType);
            bool enabled = (e.NewState & ConditionEnabled) != 0;
            bool active = (e.NewState & ConditionActive) != 0;
            bool acked = (e.NewState & ConditionAcked) != 0;
            DateTime? activeTime = IsAvailable(e.ActiveTime) ? e.ActiveTime : null;
            byte[] eventId = EncodeEventId(new OpcAeEventKey(e.Source, e.ConditionName, activeTime ?? e.Time, e.Cookie));
            uint quality = OpcClassicQuality.ToStatusCode(e.Quality);

            Dictionary<string, object> fields = new(StringComparer.Ordinal)
            {
                ["EventId"] = Convert.ToBase64String(eventId),
                ["EventType"] = eventType
            };

            AddIfPresent(fields, "SourceName", e.Source);
            fields["Time"] = OpcDaTypes.FormatUtc(e.Time);
            fields["ReceiveTime"] = OpcDaTypes.FormatUtc(receiveTime);
            AddIfPresent(fields, "Message", e.Message);
            fields["Severity"] = e.Severity;

            string comment = null;
            string limit = null;
            bool? retain = null;
            if (eventType == "AuditEventType")
            {
                fields["ActionTimeStamp"] = OpcDaTypes.FormatUtc(e.Time);
                fields["Status"] = true;
                AddIfPresent(fields, "ServerId", serverUri);
                AddIfPresent(fields, "ClientUserId", e.ActorId);
            }
            else if (isCondition)
            {
                comment = e.Attributes
                    .Where(attribute => Normalize(attribute.Key) == "ACKCOMMENT" && attribute.Value != null)
                    .Select(attribute => Convert.ToString(OpcDaTypes.FromVariant(attribute.Value), System.Globalization.CultureInfo.InvariantCulture))
                    .FirstOrDefault();
                retain = enabled && (active || !acked);
                AddIfPresent(fields, "ClientUserId", e.ActorId);
                AddIfPresent(fields, "ConditionClassName", categoryDescription);
                AddIfPresent(fields, "ConditionName", e.ConditionName);
                fields["Quality"] = quality;
                fields["Retain"] = retain.Value;
                fields["EnabledState"] = new Dictionary<string, object> { ["Id"] = enabled };

                Dictionary<string, object> activeState = new(StringComparer.Ordinal) { ["Id"] = active };
                if (activeTime is DateTime transition)
                {
                    activeState["TransitionTime"] = OpcDaTypes.FormatUtc(transition);
                }

                if (!string.IsNullOrEmpty(e.SubConditionName))
                {
                    activeState["EffectiveDisplayName"] = e.SubConditionName;
                }

                fields["ActiveState"] = activeState;
                fields["AckedState"] = new Dictionary<string, object> { ["Id"] = acked };
                AddIfPresent(fields, "Comment", comment);

                if (eventType is "ExclusiveLevelAlarmType" or "NonExclusiveLevelAlarmType" or "NonExclusiveDeviationAlarmType")
                {
                    limit = SelectLimit(e.SubConditionName, e.ConditionName);
                }

                if (eventType == "ExclusiveLevelAlarmType")
                {
                    if (active && limit != null)
                    {
                        fields["LimitState"] = new Dictionary<string, object> { ["CurrentState"] = limit };
                    }
                }
                else if (limit != null)
                {
                    foreach (string state in new[] { "HighHigh", "High", "Low", "LowLow" })
                    {
                        fields[state + "State"] = new Dictionary<string, object> { ["Id"] = active && state == limit };
                    }
                }
            }

            Dictionary<string, object> attributes = new(StringComparer.Ordinal);
            bool commentTaken = false;
            foreach ((string name, object raw) in e.Attributes)
            {
                if (string.IsNullOrEmpty(name) || raw == null)
                {
                    continue;
                }

                if (isCondition && !commentTaken && Normalize(name) == "ACKCOMMENT")
                {
                    commentTaken = true;
                    continue;
                }

                if (s_memberNames.Contains(name) || attributes.ContainsKey(name))
                {
                    continue;
                }

                object value = OpcDaTypes.FromVariant(raw);
                attributes[name] = value;
                fields[name] = value;
            }

            return new AlarmEvent
            {
                EventType = eventType,
                EventId = eventId,
                ConditionClassName = isCondition ? categoryDescription : null,
                Quality = quality,
                ActiveTime = activeTime,
                ReceiveTime = receiveTime,
                LimitState = limit,
                Retain = retain,
                ClientUserId = e.ActorId,
                Fields = fields,
                Attributes = attributes.Count > 0 ? attributes : null,
                Source = e.Source,
                ConditionName = isCondition ? e.ConditionName : null,
                SubConditionName = isCondition ? e.SubConditionName : null,
                Category = e.Category,
                Severity = e.Severity,
                Message = e.Message,
                Time = e.Time,
                Enabled = !isCondition || enabled,
                Active = active,
                Acknowledged = acked,
                ActorId = e.ActorId,
                Comment = comment
            };
        }

        /// <summary>
        /// Encodes the EventId of an event as the OPC UA COM wrappers do: the source and the condition name as
        /// length-prefixed UTF-8 strings, the active time as a FILETIME (high part first), and the cookie.
        /// </summary>
        public static byte[] EncodeEventId(OpcAeEventKey key)
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);

            WriteString(writer, key.Source);
            WriteString(writer, key.ConditionName);

            long fileTime = key.ActiveTime <= DateTime.FromFileTimeUtc(0) ? 0 : key.ActiveTime.ToUniversalTime().ToFileTimeUtc();
            writer.Write((uint)(fileTime >> 32));
            writer.Write((uint)(fileTime & 0xFFFFFFFF));
            writer.Write(key.Cookie);
            writer.Flush();

            return stream.ToArray();
        }

        /// <summary>Recovers the key of an event from its EventId; false when the EventId was not made by <see cref="EncodeEventId"/>.</summary>
        public static bool TryDecodeEventId(byte[] eventId, out OpcAeEventKey key)
        {
            key = default;
            if (eventId == null)
            {
                return false;
            }

            ReadOnlySpan<byte> span = eventId;
            if (!TryReadString(ref span, out string source) || !TryReadString(ref span, out string condition) || span.Length != 12)
            {
                return false;
            }

            uint high = BinaryPrimitives.ReadUInt32LittleEndian(span);
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4));
            int cookie = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8));
            long fileTime = ((long)high << 32) | low;
            if (fileTime < 0)
            {
                return false;
            }

            DateTime activeTime;
            try
            {
                activeTime = DateTime.FromFileTimeUtc(fileTime);
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }

            key = new OpcAeEventKey(source, condition, activeTime, cookie);
            return true;
        }

        /// <summary>Converts the result of AckCondition, given by the name of its ResultID, into an OPC UA status code.</summary>
        public static uint AcknowledgeResult(string resultName, bool succeeded) => resultName switch
        {
            "S_ALREADYACKED" => StatusCodes.BadConditionBranchAlreadyAcked.Code,
            "E_INVALIDTIME" or "E_INVALIDARG" => StatusCodes.BadEventIdUnknown.Code,
            _ => succeeded ? StatusCodes.Good.Code : StatusCodes.BadUnexpectedError.Code
        };

        /// <summary>Converts the result of EnableConditionBySource or DisableConditionBySource into an OPC UA status code.</summary>
        public static uint EnableResult(string resultName, bool succeeded) => resultName switch
        {
            "E_INVALIDARG" => StatusCodes.BadNodeIdUnknown.Code,
            _ => succeeded ? StatusCodes.Good.Code : StatusCodes.BadUnexpectedError.Code
        };

        private static bool IsAvailable(DateTime time) => time > DateTime.FromFileTimeUtc(0).AddDays(1);

        private static void AddIfPresent(Dictionary<string, object> fields, string name, string value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                fields[name] = value;
            }
        }

        private static void WriteString(BinaryWriter writer, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static bool TryReadString(ref ReadOnlySpan<byte> span, out string value)
        {
            value = null;
            if (span.Length < 4)
            {
                return false;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(span);
            if (length < 0 || length > span.Length - 4)
            {
                return false;
            }

            value = Encoding.UTF8.GetString(span.Slice(4, length));
            span = span.Slice(4 + length);
            return true;
        }
    }
}
