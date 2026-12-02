namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Text;

    /// <summary>A BACnetTimeStamp as encoded, with the time it denotes.</summary>
    public sealed class BACnetTimeStamp
    {
        /// <summary>The encoded choice: [0] time, [1] sequence number or [2] date and time.</summary>
        public byte[] Raw { get; private init; }

        /// <summary>The time in the time zone of the device.</summary>
        public DateTimeOffset Time { get; private init; }

        /// <summary>True when the time was not from the device, for a sequence-number timestamp.</summary>
        public bool IsSequence { get; private init; }

        /// <summary>The hundredths of the second, or null when the device gives none.</summary>
        public int? Hundredths { get; private init; }

        /// <summary>The time in the format of the binding: yyyy-MM-ddTHH:mm:ss[.ff]+hh:mm in the time zone of the device.</summary>
        public string Text => Time.ToString(Hundredths is > 0 ? "yyyy-MM-ddTHH:mm:ss.ffzzz" : "yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        /// <summary>Reads the timestamp enclosed in the context tag <paramref name="context"/>.</summary>
        public static BACnetTimeStamp Read(BACnetReader reader, int context, TimeSpan localOffset)
        {
            reader.ExpectOpening(context);
            BACnetTimeStamp stamp = FromRaw(reader.ReadRawElement(), localOffset);
            reader.ExpectClosing(context);
            return stamp;
        }

        /// <summary>Reads a timestamp that is not enclosed, as in the array of timestamps of GetEventInformation.</summary>
        public static BACnetTimeStamp ReadChoice(BACnetReader reader, TimeSpan localOffset) => FromRaw(reader.ReadRawElement(), localOffset);

        public static BACnetTimeStamp FromRaw(byte[] raw, TimeSpan localOffset)
        {
            BACnetReader reader = new(raw);
            BACnetTag tag = reader.Peek();
            DateTimeOffset now = DateTimeOffset.UtcNow.ToOffset(localOffset);
            if (tag.IsContext && !tag.IsOpening && tag.Number == 0)
            {
                byte[] time = reader.ReadContext(0);
                return new BACnetTimeStamp { Raw = raw, Time = Combine(null, time, now), Hundredths = HundredthsOf(time) };
            }

            if (tag.IsContext && !tag.IsOpening && tag.Number == 1)
            {
                reader.ReadContext(1);
                return new BACnetTimeStamp { Raw = raw, Time = now, IsSequence = true };
            }

            if (tag.IsOpening && tag.Number == 2)
            {
                reader.ExpectOpening(2);
                byte[] date = reader.ReadApplication(out BACnetTag dateTag);
                byte[] time = reader.ReadApplication(out BACnetTag timeTag);
                reader.ExpectClosing(2);
                if (dateTag.Number != BACnetApplicationTag.Date || timeTag.Number != BACnetApplicationTag.Time)
                {
                    throw new FormatException("The date-time of a BACnetTimeStamp is not a Date and a Time.");
                }

                return new BACnetTimeStamp { Raw = raw, Time = Combine(date, time, now), Hundredths = HundredthsOf(time) };
            }

            throw new FormatException("The element is not a BACnetTimeStamp.");
        }

        /// <summary>A date-time timestamp of a time.</summary>
        public static BACnetTimeStamp FromTime(DateTimeOffset time, TimeSpan localOffset)
        {
            DateTimeOffset local = time.ToOffset(localOffset);
            int hundredths = local.Millisecond / 10;
            BACnetWriter writer = new();
            writer.Opening(2);
            writer.Date([(byte)Math.Clamp(local.Year - 1900, 0, 254), (byte)local.Month, (byte)local.Day, (byte)BACnetCodec.DayOfWeek(local.Date)]);
            writer.Time([(byte)local.Hour, (byte)local.Minute, (byte)local.Second, (byte)hundredths]);
            writer.Closing(2);
            return new BACnetTimeStamp
            {
                Raw = writer.ToArray(),
                Time = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, local.Minute, local.Second, hundredths * 10, localOffset),
                Hundredths = hundredths
            };
        }

        /// <summary>Parses a time of the binding, or an ISO 8601 time; a time without zone is in the time zone of the device.</summary>
        public static bool TryParse(string text, TimeSpan localOffset, out BACnetTimeStamp stamp)
        {
            stamp = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTimeOffset parsed))
            {
                bool zoned = text.TrimEnd().EndsWith('Z') || System.Text.RegularExpressions.Regex.IsMatch(text, @"[+-][0-9]{2}:?[0-9]{2}\s*$");
                stamp = FromTime(zoned ? parsed : new DateTimeOffset(parsed.DateTime, localOffset), localOffset);
                return true;
            }

            return false;
        }

        public void Write(BACnetWriter writer, int context)
        {
            writer.Opening(context);
            writer.Raw(Raw);
            writer.Closing(context);
        }

        private static int? HundredthsOf(byte[] time) => time.Length == 4 && time[3] != 255 ? time[3] : null;

        private static DateTimeOffset Combine(byte[] date, byte[] time, DateTimeOffset now)
        {
            int year = date is { Length: 4 } && date[0] != 255 ? date[0] + 1900 : now.Year;
            int month = date is { Length: 4 } && date[1] is >= 1 and <= 12 ? date[1] : now.Month;
            int days = DateTime.DaysInMonth(year, month);
            int day = date is { Length: 4 } && date[2] is >= 1 and <= 31 ? Math.Min((int)date[2], days) : date is { Length: 4 } && date[2] == 32 ? days : Math.Min(now.Day, days);
            int hour = time.Length == 4 && time[0] < 24 ? time[0] : 0;
            int minute = time.Length == 4 && time[1] < 60 ? time[1] : 0;
            int second = time.Length == 4 && time[2] < 60 ? time[2] : 0;
            int hundredths = time.Length == 4 && time[3] < 100 ? time[3] : 0;
            return new DateTimeOffset(year, month, day, hour, minute, second, hundredths * 10, now.Offset);
        }
    }

    /// <summary>A ConfirmedEventNotification-Request.</summary>
    public sealed class BACnetEventNotification
    {
        public uint ProcessId { get; init; }

        public uint InitiatingDevice { get; init; }

        public uint ObjectType { get; init; }

        public uint Instance { get; init; }

        public BACnetTimeStamp TimeStamp { get; init; }

        public uint NotificationClass { get; init; }

        public uint Priority { get; init; }

        public uint EventType { get; init; }

        public string Message { get; init; }

        public uint NotifyType { get; init; }

        public bool? AckRequired { get; init; }

        public uint? FromState { get; init; }

        public uint? ToState { get; init; }

        public object Values { get; init; }

        public static BACnetEventNotification Decode(byte[] body, uint device, TimeSpan localOffset)
        {
            BACnetReader reader = new(body);
            uint processId = (uint)reader.ReadContextUnsigned(0);
            (uint deviceType, uint deviceInstance) = reader.ReadContextObjectId(1);
            if (deviceType != BACnetUri.DeviceObjectType)
            {
                throw new FormatException("The initiating device identifier is not a Device object.");
            }

            (uint objectType, uint instance) = reader.ReadContextObjectId(2);
            BACnetTimeStamp stamp = BACnetTimeStamp.Read(reader, 3, localOffset);
            uint notificationClass = (uint)reader.ReadContextUnsigned(4);
            uint priority = (uint)reader.ReadContextUnsigned(5);
            uint eventType = (uint)reader.ReadContextUnsigned(6);
            string message = reader.IsContext(7) ? BACnetCodec.DecodeCharacterString(reader.ReadContext(7)) : null;
            uint notifyType = (uint)reader.ReadContextUnsigned(8);
            bool? ackRequired = reader.IsContext(9) ? reader.ReadContext(9) is [not 0] : null;
            uint? fromState = reader.IsContext(10) ? (uint)reader.ReadContextUnsigned(10) : null;
            uint? toState = reader.IsContext(11) ? (uint)reader.ReadContextUnsigned(11) : null;
            object values = null;
            if (reader.IsOpening(12))
            {
                values = BACnetEvents.DecodeEventValues(reader.ReadRawElement(), eventType, device);
            }

            return new BACnetEventNotification
            {
                ProcessId = processId,
                InitiatingDevice = deviceInstance,
                ObjectType = objectType,
                Instance = instance,
                TimeStamp = stamp,
                NotificationClass = notificationClass,
                Priority = priority,
                EventType = eventType,
                Message = message,
                NotifyType = notifyType,
                AckRequired = ackRequired,
                FromState = fromState,
                ToState = toState,
                Values = values
            };
        }
    }

    /// <summary>An event summary of GetEventInformation.</summary>
    public sealed class BACnetEventSummary
    {
        public uint ObjectType { get; init; }

        public uint Instance { get; init; }

        public uint EventState { get; init; }

        /// <summary>The acknowledged transitions: to-offnormal, to-fault and to-normal.</summary>
        public bool[] AckedTransitions { get; init; }

        public BACnetTimeStamp[] TimeStamps { get; init; }

        public uint NotifyType { get; init; }

        public uint[] Priorities { get; init; }
    }

    /// <summary>An event as the binding reports it.</summary>
    public sealed class BACnetEventRecord
    {
        public string Source { get; init; }

        public uint ObjectType { get; init; }

        public uint Instance { get; init; }

        /// <summary>The event state of the transition, as the device encodes it.</summary>
        public uint State { get; init; }

        public BACnetTimeStamp TimeStamp { get; init; }

        public uint Priority { get; init; }

        public string Message { get; init; }

        public bool AckRequired { get; init; }

        /// <summary>True for an ack-notification.</summary>
        public bool IsAck { get; init; }

        public uint? NotificationClass { get; init; }

        public uint? EventType { get; init; }

        public object Values { get; init; }

        /// <summary>For GetEventInformation: true when the transition is not the current state of the object.</summary>
        public bool? Inactive { get; init; }

        public string ToState => BACnetEvents.StateName(State);

        /// <summary>The event as the payload of the binding.</summary>
        public Dictionary<string, object> ToPayload()
        {
            Dictionary<string, object> payload = new(StringComparer.Ordinal)
            {
                ["source"] = Source,
                ["time"] = TimeStamp.Text,
                ["prio"] = (ulong)Priority
            };

            if (Message != null)
            {
                payload["message"] = Message;
            }

            payload["ackReq"] = AckRequired ? 1UL : 0UL;
            payload["toState"] = ToState;
            payload["eventType"] = IsAck ? "ack" : "regular";
            if (Values != null)
            {
                payload["values"] = Values;
            }

            if (Inactive.HasValue)
            {
                payload["inactive"] = Inactive.Value ? 1UL : 0UL;
            }

            return payload;
        }

        /// <summary>
        /// The EventId of the event: the JSON of what AcknowledgeAlarm needs, so a condition can be acknowledged
        /// without the event in memory.
        /// </summary>
        public byte[] EventId()
        {
            JObject id = new()
            {
                ["source"] = Source,
                ["toState"] = ToState,
                ["time"] = TimeStamp.Text,
                ["state"] = State,
                ["ts"] = Convert.ToHexString(TimeStamp.Raw)
            };
            return Encoding.UTF8.GetBytes(id.ToString(Formatting.None));
        }

        public AlarmEvent ToAlarmEvent()
        {
            bool active = State != BACnetEvents.Normal;
            bool acknowledged = IsAck || !AckRequired;
            Dictionary<string, object> attributes = new(StringComparer.Ordinal) { ["ToState"] = ToState };
            if (NotificationClass.HasValue)
            {
                attributes["NotificationClass"] = NotificationClass.Value;
            }

            if (EventType.HasValue)
            {
                attributes["EventType"] = BACnetEvents.EventTypeName(EventType.Value);
            }

            return new AlarmEvent
            {
                EventType = "AlarmConditionType",
                EventId = EventId(),
                ConditionKey = Source,
                Source = Source,
                Severity = BACnetEvents.Severity(Priority),
                Message = Message ?? $"{Source} is {ToState}",
                Time = TimeStamp.Time.UtcDateTime,
                ReceiveTime = DateTime.UtcNow,
                ActiveTime = active ? TimeStamp.Time.UtcDateTime : null,
                Active = active,
                Acknowledged = acknowledged,
                Retain = active || !acknowledged,
                LimitState = State switch
                {
                    BACnetEvents.HighLimit => "High",
                    BACnetEvents.LowLimit => "Low",
                    _ => null
                },
                Quality = State == BACnetEvents.Fault ? StatusCodes.BadDeviceFailure.Code : StatusCodes.Good.Code,
                Fields = BACnetCodec.ToHost(ToPayload(), true) as IReadOnlyDictionary<string, object>,
                Attributes = attributes
            };
        }
    }

    /// <summary>The events of a device the asset has seen, so acknowledgements and GetEventInformation find their details.</summary>
    public sealed class BACnetEventCache
    {
        private const int PerSource = 16;

        private readonly Dictionary<string, List<BACnetEventRecord>> _events = new(StringComparer.Ordinal);

        private readonly object _lock = new();

        public void Add(BACnetEventRecord record)
        {
            lock (_lock)
            {
                if (!_events.TryGetValue(record.Source, out List<BACnetEventRecord> list))
                {
                    _events[record.Source] = list = new List<BACnetEventRecord>();
                }

                list.Add(record);
                if (list.Count > PerSource)
                {
                    list.RemoveAt(0);
                }
            }
        }

        /// <summary>The latest event of the source with the timestamp, or with the state, or any.</summary>
        public BACnetEventRecord Find(string source, byte[] rawTimeStamp = null, string toState = null, string time = null)
        {
            lock (_lock)
            {
                if (!_events.TryGetValue(source, out List<BACnetEventRecord> list))
                {
                    return null;
                }

                for (int i = list.Count - 1; i >= 0; i--)
                {
                    BACnetEventRecord record = list[i];
                    if ((rawTimeStamp == null || record.TimeStamp.Raw.AsSpan().SequenceEqual(rawTimeStamp))
                        && (toState == null || record.ToState == toState)
                        && (time == null || record.TimeStamp.Text == time))
                    {
                        return record;
                    }
                }

                return null;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _events.Clear();
            }
        }
    }

    /// <summary>The event services of the binding: notifications, GetEventInformation, AcknowledgeAlarm and recipient lists.</summary>
    public static class BACnetEvents
    {
        public const uint Normal = 0;
        public const uint Fault = 1;
        public const uint Offnormal = 2;
        public const uint HighLimit = 3;
        public const uint LowLimit = 4;

        public const uint AckNotification = 2;

        /// <summary>The process identifier of the notifications to the translator, "UE".</summary>
        public const uint ProcessId = 0x5545;

        public const uint EventStateProperty = 36;

        public static string StateName(uint state) => state switch
        {
            Normal => "normal",
            Fault => "fault",
            _ => "offnormal"
        };

        /// <summary>The OPC UA severity of a BACnet priority: 0 is the most urgent.</summary>
        public static int Severity(uint priority) => (int)Math.Round(1000 - (Math.Min(priority, 255) * 999.0 / 255), MidpointRounding.AwayFromZero);

        public static string EventTypeName(uint eventType) => eventType switch
        {
            0 => "change-of-bitstring",
            1 => "change-of-state",
            2 => "change-of-value",
            3 => "command-failure",
            4 => "floating-limit",
            5 => "out-of-range",
            8 => "change-of-life-safety",
            9 => "extended",
            10 => "buffer-ready",
            11 => "unsigned-range",
            13 => "access-event",
            14 => "double-out-of-range",
            15 => "signed-out-of-range",
            16 => "unsigned-out-of-range",
            17 => "change-of-characterstring",
            18 => "change-of-status-flags",
            19 => "change-of-reliability",
            20 => "none",
            21 => "change-of-discrete-value",
            22 => "change-of-timer",
            _ => eventType.ToString(CultureInfo.InvariantCulture)
        };

        private static readonly string[] s_propertyStates =
        [
            "booleanValue", "binaryValue", "eventType", "polarity", "programChange", "programState", "reasonForHalt",
            "reliability", "state", "systemStatus", "units", "unsignedValue", "lifeSafetyMode", "lifeSafetyState",
            "restartReason", "doorAlarmState", "action", "doorSecuredStatus", "doorStatus", "doorValue",
            "fileAccessMethod", "lockStatus", "lifeSafetyOperation", "maintenance", "nodeType", "notifyType",
            "securityLevel", "shedState", "silencedState"
        ];

        private static readonly Lazy<Dictionary<uint, BACnetDataType>> s_descriptors = new(CreateDescriptors);

        /// <summary>How the event values of an event type are decoded; Any for the event types the binding does not describe.</summary>
        public static BACnetDataType Descriptor(uint eventType) =>
            s_descriptors.Value.TryGetValue(eventType, out BACnetDataType type) ? type : BACnetDataType.Any;

        private static Dictionary<uint, BACnetDataType> CreateDescriptors()
        {
            BACnetDataType Flags() => new() { Kind = BACnetTypeKind.BitString, FlagArray = true };
            BACnetDataType Of(BACnetTypeKind kind) => BACnetDataType.Of(kind);

            BACnetDataType propertyStates = new()
            {
                Kind = BACnetTypeKind.Choice,
                NamedMembers = Enumerable.Range(0, 64).Select(tag => new BACnetNamedMember
                {
                    FieldName = tag < s_propertyStates.Length ? s_propertyStates[tag] : tag == 41 ? "integerValue" : tag == 63 ? "extendedValue" : "state" + tag.ToString(CultureInfo.InvariantCulture),
                    ContextTag = tag,
                    DataType = Of(tag switch
                    {
                        0 => BACnetTypeKind.Boolean,
                        11 or 63 => BACnetTypeKind.Unsigned,
                        41 => BACnetTypeKind.Signed,
                        _ => BACnetTypeKind.Enumerated
                    })
                }).ToList()
            };

            BACnetDataType changeOfValue = new()
            {
                Kind = BACnetTypeKind.Choice,
                NamedMembers =
                [
                    new BACnetNamedMember { FieldName = "changedBits", ContextTag = 0, DataType = Of(BACnetTypeKind.BitString) },
                    new BACnetNamedMember { FieldName = "changedValue", ContextTag = 1, DataType = Of(BACnetTypeKind.Real) }
                ]
            };

            BACnetDataType OutOfRange(BACnetTypeKind value, BACnetTypeKind deadband) => BACnetDataType.TaggedSequence(
                ("exceedingValue", Of(value)), ("statusFlags", Flags()), ("deadband", Of(deadband)), ("exceededLimit", Of(value)));

            return new Dictionary<uint, BACnetDataType>
            {
                [0] = BACnetDataType.TaggedSequence(("referencedBitstring", Of(BACnetTypeKind.BitString)), ("statusFlags", Flags())),
                [1] = BACnetDataType.TaggedSequence(("newState", propertyStates), ("statusFlags", Flags())),
                [2] = BACnetDataType.TaggedSequence(("newValue", changeOfValue), ("statusFlags", Flags())),
                [3] = BACnetDataType.TaggedSequence(("commandValue", BACnetDataType.Any), ("statusFlags", Flags()), ("feedbackValue", BACnetDataType.Any)),
                [4] = BACnetDataType.TaggedSequence(("referenceValue", Of(BACnetTypeKind.Real)), ("statusFlags", Flags()), ("setpointValue", Of(BACnetTypeKind.Real)), ("errorLimit", Of(BACnetTypeKind.Real))),
                [5] = OutOfRange(BACnetTypeKind.Real, BACnetTypeKind.Real),
                [8] = BACnetDataType.TaggedSequence(("newState", Of(BACnetTypeKind.Enumerated)), ("newMode", Of(BACnetTypeKind.Enumerated)), ("statusFlags", Flags()), ("operationExpected", Of(BACnetTypeKind.Enumerated))),
                [9] = BACnetDataType.TaggedSequence(("vendorId", Of(BACnetTypeKind.Unsigned)), ("extendedEventType", Of(BACnetTypeKind.Unsigned)), ("parameters", BACnetDataType.Any)),
                [10] = BACnetDataType.TaggedSequence(("bufferProperty", BACnetDataType.Any), ("previousNotification", Of(BACnetTypeKind.Unsigned)), ("currentNotification", Of(BACnetTypeKind.Unsigned))),
                [11] = BACnetDataType.TaggedSequence(("exceedingValue", Of(BACnetTypeKind.Unsigned)), ("statusFlags", Flags()), ("exceededLimit", Of(BACnetTypeKind.Unsigned))),
                [14] = OutOfRange(BACnetTypeKind.Double, BACnetTypeKind.Double),
                [15] = OutOfRange(BACnetTypeKind.Signed, BACnetTypeKind.Unsigned),
                [16] = OutOfRange(BACnetTypeKind.Unsigned, BACnetTypeKind.Unsigned),
                [17] = BACnetDataType.TaggedSequence(("changedValue", Of(BACnetTypeKind.String)), ("statusFlags", Flags()), ("alarmValue", Of(BACnetTypeKind.String))),
                [18] = BACnetDataType.TaggedSequence(("presentValue", BACnetDataType.Any), ("referencedFlags", Flags())),
                [19] = BACnetDataType.TaggedSequence(("reliability", Of(BACnetTypeKind.Enumerated)), ("statusFlags", Flags()), ("propertyValues", BACnetDataType.Any)),
                [21] = BACnetDataType.TaggedSequence(("newValue", BACnetDataType.Any), ("statusFlags", Flags()))
            };
        }

        /// <summary>Decodes the [12] event values of a notification, falling back to the generic decoding when they differ from the descriptor.</summary>
        public static object DecodeEventValues(byte[] raw, uint eventType, uint device)
        {
            foreach (BACnetDataType type in new[] { Descriptor(eventType), BACnetDataType.Any }.Distinct())
            {
                try
                {
                    BACnetReader reader = new(raw);
                    reader.ExpectOpening(12);
                    object values = reader.IsOpening((int)Math.Min(eventType, int.MaxValue))
                        ? BACnetCodec.Decode(reader, type, (int)eventType, device)
                        : BACnetCodec.Decode(reader, BACnetDataType.Any, null, device);
                    reader.ExpectClosing(12);
                    return values;
                }
                catch (FormatException) when (type.Kind != BACnetTypeKind.Any)
                {
                }
            }

            return null;
        }

        /// <summary>The event of a notification; an ack-notification takes its state from the event it acknowledges.</summary>
        public static BACnetEventRecord FromNotification(BACnetEventNotification notification, uint device, BACnetEventCache cache)
        {
            string source = BACnetUri.ObjectIri(device, notification.ObjectType, notification.Instance);
            bool isAck = notification.NotifyType == AckNotification;
            uint state = notification.ToState ?? Offnormal;
            if (isAck && notification.ToState == null)
            {
                BACnetEventRecord acknowledged = cache?.Find(source, notification.TimeStamp.Raw) ?? cache?.Find(source);
                state = acknowledged?.State ?? Offnormal;
            }

            return new BACnetEventRecord
            {
                Source = source,
                ObjectType = notification.ObjectType,
                Instance = notification.Instance,
                State = state,
                TimeStamp = notification.TimeStamp,
                Priority = notification.Priority,
                Message = notification.Message,
                AckRequired = !isAck && notification.AckRequired == true,
                IsAck = isAck,
                NotificationClass = notification.NotificationClass,
                EventType = notification.EventType,
                Values = notification.Values
            };
        }

        public static byte[] EncodeGetEventInformation((uint Type, uint Instance)? lastReceived)
        {
            BACnetWriter writer = new();
            if (lastReceived is (uint type, uint instance))
            {
                writer.ObjectIdentifier(type, instance, 0);
            }

            return writer.ToArray();
        }

        public static List<BACnetEventSummary> DecodeGetEventInformation(byte[] data, TimeSpan localOffset, out bool moreEvents)
        {
            List<BACnetEventSummary> summaries = new();
            BACnetReader reader = new(data);
            reader.ExpectOpening(0);
            while (!reader.IsClosing(0))
            {
                (uint objectType, uint instance) = reader.ReadContextObjectId(0);
                uint state = (uint)reader.ReadContextUnsigned(1);
                bool[] acked = BACnetCodec.DecodeBitString(reader.ReadContext(2));
                reader.ExpectOpening(3);
                BACnetTimeStamp[] stamps = new BACnetTimeStamp[3];
                for (int i = 0; i < 3; i++)
                {
                    stamps[i] = BACnetTimeStamp.ReadChoice(reader, localOffset);
                }

                reader.ExpectClosing(3);
                uint notifyType = (uint)reader.ReadContextUnsigned(4);
                reader.ReadContext(5);
                reader.ExpectOpening(6);
                uint[] priorities = new uint[3];
                for (int i = 0; i < 3; i++)
                {
                    priorities[i] = (uint)BACnetCodec.DecodeUnsigned(reader.ReadApplication(out _));
                }

                reader.ExpectClosing(6);
                summaries.Add(new BACnetEventSummary
                {
                    ObjectType = objectType,
                    Instance = instance,
                    EventState = state,
                    AckedTransitions = acked,
                    TimeStamps = stamps,
                    NotifyType = notifyType,
                    Priorities = priorities
                });
            }

            reader.ExpectClosing(0);
            moreEvents = reader.ReadContext(1) is [not 0];
            return summaries;
        }

        /// <summary>
        /// The events of a summary: the transition to the current state unless it is normal, and every transition that
        /// is not acknowledged. Messages and values come from the notifications seen of the same transition.
        /// </summary>
        public static List<BACnetEventRecord> Split(BACnetEventSummary summary, uint device, BACnetEventCache cache)
        {
            List<BACnetEventRecord> records = new();
            string source = BACnetUri.ObjectIri(device, summary.ObjectType, summary.Instance);
            int current = TransitionOf(summary.EventState);
            for (int i = 0; i < 3; i++)
            {
                bool acked = i >= summary.AckedTransitions.Length || summary.AckedTransitions[i];
                if (!((i == current && summary.EventState != Normal) || !acked))
                {
                    continue;
                }

                uint state = i switch
                {
                    0 => summary.EventState is not (Normal or Fault) ? summary.EventState : Offnormal,
                    1 => Fault,
                    _ => Normal
                };

                BACnetTimeStamp stamp = summary.TimeStamps[i];
                BACnetEventRecord seen = cache?.Find(source, stamp.Raw, StateName(state));
                records.Add(new BACnetEventRecord
                {
                    Source = source,
                    ObjectType = summary.ObjectType,
                    Instance = summary.Instance,
                    State = seen?.State ?? state,
                    TimeStamp = stamp,
                    Priority = summary.Priorities[i],
                    Message = seen?.Message,
                    AckRequired = !acked,
                    NotificationClass = seen?.NotificationClass,
                    EventType = seen?.EventType,
                    Values = seen?.Values,
                    Inactive = i != current
                });
            }

            return records;
        }

        /// <summary>The index of the transition to a state in the event-time-stamps and acked-transitions.</summary>
        public static int TransitionOf(uint state) => state switch
        {
            Normal => 2,
            Fault => 1,
            _ => 0
        };

        public static byte[] EncodeAcknowledgeAlarm(uint objectType, uint instance, uint state, BACnetTimeStamp eventTime, string ackSource, BACnetTimeStamp ackTime)
        {
            BACnetWriter writer = new();
            writer.Unsigned(ProcessId, 0);
            writer.ObjectIdentifier(objectType, instance, 1);
            writer.Enumerated(state, 2);
            eventTime.Write(writer, 3);
            writer.CharacterString(ackSource ?? string.Empty, 4);
            ackTime.Write(writer, 5);
            return writer.ToArray();
        }

        /// <summary>
        /// The BACnetDestination of the translator: every day and time, its IP address and port, the process identifier
        /// of the translator, confirmed notifications and all transitions.
        /// </summary>
        public static byte[] EncodeDestination(IPEndPoint local)
        {
            BACnetWriter writer = new();
            writer.BitString([true, true, true, true, true, true, true]);
            writer.Time([0, 0, 0, 0]);
            writer.Time([23, 59, 59, 99]);
            writer.Opening(1);
            writer.Unsigned(0);
            writer.OctetString(MacOf(local));
            writer.Closing(1);
            writer.Unsigned(ProcessId);
            writer.Boolean(true);
            writer.BitString([true, true, true]);
            return writer.ToArray();
        }

        /// <summary>The BACnet/IP MAC address of an endpoint: the IPv4 address and the port.</summary>
        public static byte[] MacOf(IPEndPoint endpoint)
        {
            byte[] address = endpoint.Address.MapToIPv4().GetAddressBytes();
            return [.. address, (byte)(endpoint.Port >> 8), (byte)endpoint.Port];
        }

        /// <summary>Splits a recipient-list into its BACnetDestinations, as encoded.</summary>
        public static List<byte[]> SplitRecipientList(byte[] data)
        {
            List<byte[]> destinations = new();
            BACnetReader reader = new(data);
            while (!reader.AtEnd)
            {
                List<byte> destination = new();
                for (int i = 0; i < 7; i++)
                {
                    destination.AddRange(reader.ReadRawElement());
                }

                destinations.Add(destination.ToArray());
            }

            return destinations;
        }

        /// <summary>True when the destination sends to the process of the translator on the IP address of the endpoint, on any port.</summary>
        public static bool IsTranslatorDestination(byte[] destination, IPEndPoint local)
        {
            try
            {
                BACnetReader reader = new(destination);
                for (int i = 0; i < 3; i++)
                {
                    reader.ReadRawElement();
                }

                if (!reader.IsOpening(1))
                {
                    return false;
                }

                reader.ExpectOpening(1);
                reader.ReadApplication(out _);
                byte[] mac = reader.ReadApplication(out _);
                reader.ExpectClosing(1);
                uint processId = (uint)BACnetCodec.DecodeUnsigned(reader.ReadApplication(out _));
                byte[] ours = MacOf(local);
                return processId == ProcessId && mac.Length == 6 && mac.AsSpan(0, 4).SequenceEqual(ours.AsSpan(0, 4));
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>The parts of an EventId of <see cref="BACnetEventRecord.EventId"/>.</summary>
        public static bool TryParseEventId(byte[] eventId, TimeSpan localOffset, out string source, out uint state, out BACnetTimeStamp stamp)
        {
            source = null;
            state = 0;
            stamp = null;
            try
            {
                JObject id = BACnetCodec.ParseJsonObject(Encoding.UTF8.GetString(eventId ?? []));
                source = (string)id["source"];
                state = (uint)id["state"];
                stamp = BACnetTimeStamp.FromRaw(Convert.FromHexString((string)id["ts"]), localOffset);
                return source != null && BACnetUri.TryParseObjectIri(source, out _, out _, out _);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidCastException or OverflowException)
            {
                return false;
            }
        }
    }
}
