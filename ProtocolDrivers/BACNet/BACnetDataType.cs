namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Converters;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    /// <summary>The BACnet data types of the binding, the values of the @type of bacv:hasDataType.</summary>
    public enum BACnetTypeKind
    {
        Any,
        Null,
        Boolean,
        Unsigned,
        Signed,
        Real,
        Double,
        OctetString,
        String,
        BitString,
        Enumerated,
        Date,
        Time,
        ObjectIdentifier,
        WeekNDay,
        Sequence,
        SequenceOf,
        List,
        Choice
    }

    /// <summary>An entry of bacv:hasValueMap: the protocol value and the logical value it stands for.</summary>
    public sealed class BACnetValueMapEntry
    {
        public long Protocol { get; set; }

        public JToken Logical { get; set; }
    }

    /// <summary>A bacv:hasNamedMember of a Sequence or Choice.</summary>
    public sealed class BACnetNamedMember
    {
        public string FieldName { get; set; }

        public int? ContextTag { get; set; }

        public BACnetDataType DataType { get; set; }
    }

    /// <summary>The BACnet data type a Form describes with bacv:hasDataType.</summary>
    public sealed class BACnetDataType
    {
        public const string Prefix = "bacv:";

        private const int MaxDepth = 16;

        private static readonly string[] s_binaryRepresentations = ["hex", "dotted-decimal", "base64"];

        [JsonConverter(typeof(StringEnumConverter))]
        public BACnetTypeKind Kind { get; set; }

        /// <summary>The type of the elements of a SequenceOf or List.</summary>
        public BACnetDataType Member { get; set; }

        /// <summary>The members of a Sequence or the alternatives of a Choice.</summary>
        public List<BACnetNamedMember> NamedMembers { get; set; }

        /// <summary>A Sequence of a Date and a Time that is one ISO 8601 date-time string.</summary>
        public bool IsISO8601 { get; set; }

        /// <summary>hex, dotted-decimal or base64, for an OctetString.</summary>
        public string BinaryRepresentation { get; set; }

        public List<BACnetValueMapEntry> ValueMap { get; set; }

        /// <summary>A BitString that is reported as an array of 0 and 1 per bit, as the status flags of event values are.</summary>
        public bool FlagArray { get; set; }

        public static BACnetDataType Any => new() { Kind = BACnetTypeKind.Any };

        /// <summary>True for the types that a context tag encloses in an opening and a closing tag.</summary>
        [JsonIgnore]
        public bool IsConstructed => Kind is BACnetTypeKind.Any or BACnetTypeKind.Sequence or BACnetTypeKind.SequenceOf
            or BACnetTypeKind.List or BACnetTypeKind.Choice;

        public static BACnetDataType Of(BACnetTypeKind kind) => new() { Kind = kind };

        /// <summary>A Sequence of context-tagged members, numbered from 0 in the order given.</summary>
        public static BACnetDataType TaggedSequence(params (string Name, BACnetDataType Type)[] members) => new()
        {
            Kind = BACnetTypeKind.Sequence,
            NamedMembers = members.Select((member, index) => new BACnetNamedMember { FieldName = member.Name, ContextTag = index, DataType = member.Type }).ToList()
        };

        /// <summary>Reads the value of a term with or without the bacv: prefix.</summary>
        public static JToken Term(JObject owner, string name) => owner?[Prefix + name] ?? owner?[name];

        /// <summary>Parses and checks the value of bacv:hasDataType; a missing value is Any. Returns null, or the problem.</summary>
        public static string TryParse(JToken token, out BACnetDataType type) => TryParse(token, 0, out type);

        private static string TryParse(JToken token, int depth, out BACnetDataType type)
        {
            type = null;
            if (token == null || token.Type == JTokenType.Null)
            {
                type = Any;
                return null;
            }

            if (depth > MaxDepth)
            {
                return $"bacv:hasDataType is nested deeper than {MaxDepth} levels.";
            }

            if (token is not JObject definition)
            {
                return "bacv:hasDataType is not an object with an @type.";
            }

            string name = (definition["@type"] as JValue)?.Value as string;
            if (string.IsNullOrEmpty(name))
            {
                return "bacv:hasDataType has no @type.";
            }

            string bare = name.StartsWith(Prefix, StringComparison.Ordinal) ? name.Substring(Prefix.Length) : name;
            if (!Enum.TryParse(bare, false, out BACnetTypeKind kind) || !Enum.IsDefined(kind) || bare != kind.ToString())
            {
                return $"The @type {name} of bacv:hasDataType is not a BACnet data type of the binding.";
            }

            type = new BACnetDataType { Kind = kind };
            string problem = ParseMember(definition, depth, type)
                ?? ParseNamedMembers(definition, depth, type)
                ?? ParseISO8601(definition, type)
                ?? ParseBinaryRepresentation(definition, type)
                ?? ParseValueMap(definition, type);
            if (problem != null)
            {
                type = null;
                return $"bacv:{bare}: {problem}";
            }

            return null;
        }

        private static string ParseMember(JObject definition, int depth, BACnetDataType type)
        {
            JToken member = Term(definition, "hasMember");
            bool allowed = type.Kind is BACnetTypeKind.SequenceOf or BACnetTypeKind.List;
            if (member == null)
            {
                return allowed ? "bacv:hasMember is missing." : null;
            }

            if (!allowed)
            {
                return "bacv:hasMember applies only to bacv:SequenceOf and bacv:List.";
            }

            string problem = TryParse(member, depth + 1, out BACnetDataType memberType);
            type.Member = memberType;
            return problem;
        }

        private static string ParseNamedMembers(JObject definition, int depth, BACnetDataType type)
        {
            JToken members = Term(definition, "hasNamedMember");
            bool allowed = type.Kind is BACnetTypeKind.Sequence or BACnetTypeKind.Choice;
            if (members == null)
            {
                bool iso = Term(definition, "isISO8601") is JValue { Type: JTokenType.Boolean } flag && (bool)flag;
                return allowed && !iso ? "bacv:hasNamedMember is missing." : null;
            }

            if (!allowed)
            {
                return "bacv:hasNamedMember applies only to bacv:Sequence and bacv:Choice.";
            }

            JArray list = members as JArray ?? new JArray(members);
            if (list.Count == 0)
            {
                return "bacv:hasNamedMember is empty.";
            }

            type.NamedMembers = new List<BACnetNamedMember>();
            HashSet<string> names = new(StringComparer.Ordinal);
            HashSet<int> tags = new();
            foreach (JToken item in list)
            {
                if (item is not JObject entry)
                {
                    return "an entry of bacv:hasNamedMember is not an object.";
                }

                if (Term(entry, "hasFieldName") is not JValue { Type: JTokenType.String } field || string.IsNullOrEmpty((string)field))
                {
                    return "an entry of bacv:hasNamedMember has no bacv:hasFieldName.";
                }

                string fieldName = (string)field;
                if (!names.Add(fieldName))
                {
                    return $"the field name {fieldName} is given more than once.";
                }

                int? contextTag = null;
                JToken tag = Term(entry, "hasContextTag");
                if (tag != null)
                {
                    if (tag.Type != JTokenType.Integer || (long)tag < 0 || (long)tag > 254)
                    {
                        return $"the bacv:hasContextTag of {fieldName} is not an integer from 0 to 254.";
                    }

                    contextTag = (int)(long)tag;
                    if (!tags.Add(contextTag.Value))
                    {
                        return $"the context tag {contextTag} is given more than once.";
                    }
                }

                string problem = TryParse(Term(entry, "hasDataType"), depth + 1, out BACnetDataType memberType);
                if (problem != null)
                {
                    return $"the member {fieldName}: {problem}";
                }

                type.NamedMembers.Add(new BACnetNamedMember { FieldName = fieldName, ContextTag = contextTag, DataType = memberType });
            }

            return null;
        }

        private static string ParseISO8601(JObject definition, BACnetDataType type)
        {
            JToken iso = Term(definition, "isISO8601");
            if (iso == null)
            {
                return null;
            }

            if (iso.Type != JTokenType.Boolean)
            {
                return "bacv:isISO8601 is not a boolean.";
            }

            if (!(bool)iso)
            {
                return null;
            }

            if (type.Kind != BACnetTypeKind.Sequence)
            {
                return "bacv:isISO8601 applies only to bacv:Sequence.";
            }

            type.NamedMembers ??=
            [
                new BACnetNamedMember { FieldName = "date", DataType = Of(BACnetTypeKind.Date) },
                new BACnetNamedMember { FieldName = "time", DataType = Of(BACnetTypeKind.Time) }
            ];

            if (type.NamedMembers.Count != 2 || type.NamedMembers[0].DataType.Kind != BACnetTypeKind.Date
                || type.NamedMembers[1].DataType.Kind != BACnetTypeKind.Time)
            {
                return "a Sequence with bacv:isISO8601 has a bacv:Date and then a bacv:Time member.";
            }

            type.IsISO8601 = true;
            return null;
        }

        private static string ParseBinaryRepresentation(JObject definition, BACnetDataType type)
        {
            JToken representation = Term(definition, "hasBinaryRepresentation");
            if (representation == null)
            {
                return null;
            }

            if (type.Kind != BACnetTypeKind.OctetString)
            {
                return "bacv:hasBinaryRepresentation applies only to bacv:OctetString.";
            }

            string value = representation.Type == JTokenType.String ? (string)representation : null;
            if (!s_binaryRepresentations.Contains(value, StringComparer.Ordinal))
            {
                return $"bacv:hasBinaryRepresentation is not one of {string.Join(", ", s_binaryRepresentations)}.";
            }

            type.BinaryRepresentation = value;
            return null;
        }

        private static string ParseValueMap(JObject definition, BACnetDataType type)
        {
            JToken map = Term(definition, "hasValueMap");
            if (map == null)
            {
                return null;
            }

            if (type.Kind is not (BACnetTypeKind.Boolean or BACnetTypeKind.Enumerated or BACnetTypeKind.Unsigned or BACnetTypeKind.BitString))
            {
                return "bacv:hasValueMap applies only to bacv:Boolean, bacv:Enumerated, bacv:Unsigned and bacv:BitString.";
            }

            if (map is JObject wrapper && Term(wrapper, "hasMapEntry") is JToken entries)
            {
                map = entries;
            }

            JArray list = map as JArray ?? new JArray(map);
            type.ValueMap = new List<BACnetValueMapEntry>();
            HashSet<long> protocolValues = new();
            List<JToken> logicalValues = new();
            foreach (JToken item in list)
            {
                if (item is not JObject entry)
                {
                    return "an entry of bacv:hasValueMap is not an object.";
                }

                JToken protocol = Term(entry, "hasProtocolVal");
                if (protocol == null || protocol.Type != JTokenType.Integer || (long)protocol < 0)
                {
                    return "an entry of bacv:hasValueMap has no bacv:hasProtocolVal that is a non-negative integer.";
                }

                long protocolValue = (long)protocol;
                if (type.Kind == BACnetTypeKind.Boolean && protocolValue > 1)
                {
                    return $"the bacv:hasProtocolVal {protocolValue} of a bacv:Boolean is neither 0 nor 1.";
                }

                if (type.Kind == BACnetTypeKind.BitString && protocolValue > 4095)
                {
                    return $"the bit {protocolValue} is beyond the bits a BitString of the binding driver holds.";
                }

                JToken logical = Term(entry, "hasLogicalVal");
                if (logical == null || logical.Type is not (JTokenType.Integer or JTokenType.String or JTokenType.Boolean))
                {
                    return $"the entry of bacv:hasProtocolVal {protocolValue} has no bacv:hasLogicalVal that is an integer, a string or a boolean.";
                }

                if (!protocolValues.Add(protocolValue))
                {
                    return $"the bacv:hasProtocolVal {protocolValue} is given more than once.";
                }

                if (logicalValues.Any(known => JToken.DeepEquals(known, logical)))
                {
                    return $"the bacv:hasLogicalVal {logical.ToString(Formatting.None)} is given more than once.";
                }

                logicalValues.Add(logical);
                type.ValueMap.Add(new BACnetValueMapEntry { Protocol = protocolValue, Logical = logical.DeepClone() });
            }

            return null;
        }

        /// <summary>The logical value of a protocol value, or null when the value map does not name it.</summary>
        public object MapToLogical(long protocol)
        {
            BACnetValueMapEntry entry = ValueMap?.FirstOrDefault(e => e.Protocol == protocol);
            return entry == null ? null : ((JValue)entry.Logical).Value;
        }

        /// <summary>The protocol value of a logical value: a mapped logical value, or an integral raw value.</summary>
        public bool TryMapToProtocol(JToken logical, out long protocol)
        {
            protocol = 0;
            if (logical == null)
            {
                return false;
            }

            foreach (BACnetValueMapEntry entry in ValueMap ?? [])
            {
                if (JToken.DeepEquals(entry.Logical, logical)
                    || (logical.Type == JTokenType.Float && entry.Logical.Type == JTokenType.Integer && (double)logical == (long)entry.Logical))
                {
                    protocol = entry.Protocol;
                    return true;
                }
            }

            switch (logical.Type)
            {
                case JTokenType.Integer:
                    protocol = (long)logical;
                    return protocol >= 0;
                case JTokenType.Float:
                    double number = (double)logical;
                    protocol = (long)number;
                    return number >= 0 && number == Math.Floor(number) && number <= long.MaxValue;
                case JTokenType.String:
                    return long.TryParse((string)logical, NumberStyles.None, CultureInfo.InvariantCulture, out protocol);
                default:
                    return false;
            }
        }
    }
}
