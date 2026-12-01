namespace Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>The WoT operations of the OPC Classic bindings.</summary>
    public static class OpcClassicOps
    {
        public const string ReadProperty = "readproperty";
        public const string WriteProperty = "writeproperty";
        public const string ObserveProperty = "observeproperty";
        public const string UnobserveProperty = "unobserveproperty";
        public const string SubscribeEvent = "subscribeevent";
        public const string UnsubscribeEvent = "unsubscribeevent";

        /// <summary>
        /// Returns the operations of a property Form; when op is absent, the default of the Thing Description
        /// specification applies (readproperty, and writeproperty unless the property is readOnly).
        /// </summary>
        public static string[] PropertyOps(string[] ops, Property property)
        {
            if (ops != null && ops.Length > 0)
            {
                return ops;
            }

            return property?.ReadOnly == true ? new[] { ReadProperty } : new[] { ReadProperty, WriteProperty };
        }

        /// <summary>Returns the first operation not in <paramref name="allowed"/>, or null when all are allowed.</summary>
        public static string FirstUnsupported(IEnumerable<string> ops, params string[] allowed)
        {
            return ops?.FirstOrDefault(op => !allowed.Contains(op, StringComparer.Ordinal));
        }

        /// <summary>Reads a Form, given as a JObject, a JSON string or an object, into <typeparamref name="T"/>.</summary>
        public static T ReadForm<T>(object form)
            where T : class
        {
            return form switch
            {
                null => null,
                T typed => typed,
                JToken token when token.Type == JTokenType.Object => token.ToObject<T>(),
                JToken token when token.Type == JTokenType.String => JsonConvert.DeserializeObject<T>(token.Value<string>()),
                string json => JsonConvert.DeserializeObject<T>(json),
                _ => JObject.FromObject(form).ToObject<T>()
            };
        }
    }

    /// <summary>Reads the op member of a Form, which is a string or an array of strings.</summary>
    internal sealed class OpcStringOrArrayConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(string[]);

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            JToken token = JToken.Load(reader);
            if (token.Type == JTokenType.Null)
            {
                return null;
            }

            if (token.Type == JTokenType.Array)
            {
                return token.Select(item => item.Type == JTokenType.Null ? null : item.ToString()).ToArray();
            }

            return new[] { token.ToString() };
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            string[] values = (string[])value;
            if (values.Length == 1)
            {
                writer.WriteValue(values[0]);
                return;
            }

            writer.WriteStartArray();
            foreach (string item in values)
            {
                writer.WriteValue(item);
            }

            writer.WriteEndArray();
        }
    }

    /// <summary>A Form of the W3C WoT OPC DA binding, with the members of the Forms written before the binding.</summary>
    public sealed class OpcDaForm
    {
        public const string BindingNamespace = "https://www.w3.org/2026/wot/opcda";

        public const string Prefix = "opcdav";

        [JsonProperty("href")]
        public string Href { get; set; }

        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(OpcStringOrArrayConverter))]
        public string[] Op { get; set; }

        [JsonProperty("opcdav:type", NullValueHandling = NullValueHandling.Ignore)]
        public string Type { get; set; }

        [JsonProperty("opcdav:array", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Array { get; set; }

        [JsonProperty("opcdav:accessPath", NullValueHandling = NullValueHandling.Ignore)]
        public string AccessPath { get; set; }

        [JsonProperty("opcdav:maxAge", NullValueHandling = NullValueHandling.Ignore)]
        public uint? MaxAge { get; set; }

        [JsonProperty("opcdav:updateRate", NullValueHandling = NullValueHandling.Ignore)]
        public uint? UpdateRate { get; set; }

        [JsonProperty("opcdav:deadband", NullValueHandling = NullValueHandling.Ignore)]
        public float? Deadband { get; set; }

        [JsonProperty("opcdav:propertyId", NullValueHandling = NullValueHandling.Ignore)]
        public uint? PropertyId { get; set; }

        [JsonProperty("opcdav:timeout", NullValueHandling = NullValueHandling.Ignore)]
        public uint? Timeout { get; set; }

        /// <summary>The xsd: type of a Form written before the binding.</summary>
        [JsonProperty("type", NullValueHandling = NullValueHandling.Ignore)]
        public string LegacyType { get; set; }

        /// <summary>The polling time of a Form written before the binding.</summary>
        [JsonProperty("pollingTime", NullValueHandling = NullValueHandling.Ignore)]
        public long? LegacyPollingTime { get; set; }

        /// <summary>
        /// Resolves the Form against the server of the Thing Description and checks it against the binding.
        /// Returns null and the resolved configuration on success, otherwise the reason.
        /// </summary>
        public string Resolve(OpcClassicServer server, Property property, out OpcDaTagConfig config)
        {
            config = null;
            if (Href == null)
            {
                return "href is required.";
            }

            string problem = OpcClassicUri.TryResolveItem(server, Href, out string itemId);
            if (problem != null)
            {
                return problem;
            }

            string[] ops = OpcClassicOps.PropertyOps(Op, property);
            OpcDaDataType type = null;
            if (Type != null)
            {
                type = OpcDaTypes.FromTerm(Type);
                if (type == null)
                {
                    return $"opcdav:type '{Type}' is not a data type of the binding; use one of {string.Join(", ", OpcDaTypes.All.Select(t => t.Term))}.";
                }
            }

            OpcDaDataType legacyType = null;
            if (server.IsLegacy && Type == null && LegacyType != null)
            {
                legacyType = OpcDaTypes.FromLegacyName(LegacyType);
                if (legacyType == null)
                {
                    return $"The type '{LegacyType}' is not supported; use opcdav:type.";
                }
            }

            if (Array == true && type == null)
            {
                return "A Form that sets opcdav:array must also carry opcdav:type.";
            }

            if (Deadband is float deadband && (float.IsNaN(deadband) || deadband < 0 || deadband > 100))
            {
                return "opcdav:deadband must be a percentage from 0 to 100.";
            }

            if (itemId == null)
            {
                string unsupported = OpcClassicOps.FirstUnsupported(ops, OpcClassicOps.ReadProperty, OpcClassicOps.ObserveProperty, OpcClassicOps.UnobserveProperty);
                if (unsupported != null)
                {
                    return $"A Form that addresses the server object only supports readproperty, observeproperty and unobserveproperty, not {unsupported}.";
                }

                if (PropertyId != null || Type != null || Array != null || AccessPath != null)
                {
                    return "A Form that addresses the server object reads the server status; opcdav:propertyId, opcdav:type, opcdav:array and opcdav:accessPath do not apply.";
                }
            }
            else
            {
                string unsupported = OpcClassicOps.FirstUnsupported(ops, OpcClassicOps.ReadProperty, OpcClassicOps.WriteProperty, OpcClassicOps.ObserveProperty, OpcClassicOps.UnobserveProperty);
                if (unsupported != null)
                {
                    return $"The OPC DA binding defines no mapping for {unsupported}.";
                }

                if (PropertyId != null)
                {
                    if (ops.Length != 1 || ops[0] != OpcClassicOps.ReadProperty)
                    {
                        return "A Form that carries opcdav:propertyId must only contain the readproperty operation.";
                    }

                    if (UpdateRate != null || Deadband != null)
                    {
                        return "A Form that carries opcdav:propertyId must not carry opcdav:updateRate or opcdav:deadband.";
                    }
                }
            }

            bool write = ops.Contains(OpcClassicOps.WriteProperty);
            if (write && property?.ReadOnly == true)
            {
                return "A readOnly property must not have a Form with writeproperty.";
            }

            if (Array == true && property != null && property.Type != TypeEnum.Array)
            {
                return "A Form with opcdav:array requires a property of type array.";
            }

            if (Array != true && type != null && property?.Type == TypeEnum.Array)
            {
                return "An array property needs opcdav:array and opcdav:type.";
            }

            bool observe = ops.Contains(OpcClassicOps.ObserveProperty);
            uint? legacyRate = LegacyPollingTime is long polling && polling > 0 ? (uint)Math.Min(polling, uint.MaxValue) : null;
            config = new OpcDaTagConfig
            {
                ItemId = itemId,
                AccessPath = AccessPath ?? string.Empty,
                VarType = type?.VarType,
                IsArray = Array == true,
                LegacyVarType = legacyType?.VarType,
                MaxAge = MaxAge ?? 0,
                UpdateRate = UpdateRate ?? legacyRate ?? 1000,
                Deadband = Deadband ?? 0,
                PropertyId = PropertyId,
                Timeout = Timeout,
                Read = ops.Contains(OpcClassicOps.ReadProperty),
                Write = write,
                Observe = observe
            };

            return null;
        }
    }

    /// <summary>The resolved configuration of an OPC DA tag, kept as the address of the tag.</summary>
    public sealed class OpcDaTagConfig
    {
        /// <summary>The item ID; null for the server object.</summary>
        public string ItemId { get; set; }

        public string AccessPath { get; set; } = string.Empty;

        /// <summary>The requested VARTYPE without VT_ARRAY; null requests the canonical data type.</summary>
        public short? VarType { get; set; }

        public bool IsArray { get; set; }

        /// <summary>The type the value of a Form written before the binding is converted to after a read of the canonical type.</summary>
        public short? LegacyVarType { get; set; }

        public uint MaxAge { get; set; }

        public uint UpdateRate { get; set; } = 1000;

        public float Deadband { get; set; }

        public uint? PropertyId { get; set; }

        public uint? Timeout { get; set; }

        public bool Read { get; set; } = true;

        public bool Write { get; set; }

        public bool Observe { get; set; }

        [JsonIgnore]
        public bool IsServer => ItemId == null;

        /// <summary>The requested data type in the item definition: VT_EMPTY, or the type combined with VT_ARRAY.</summary>
        [JsonIgnore]
        public short RequestedVarType => VarType is short vt ? (short)(IsArray ? vt | OpcDaTypes.VtArray : vt) : OpcDaTypes.VtEmpty;

        /// <summary>The key of the OPC group of an observed item.</summary>
        [JsonIgnore]
        public string GroupKey => FormattableString.Invariant($"{UpdateRate}/{Deadband}");
    }

    /// <summary>An element of opcaev:returnedAttributes.</summary>
    public sealed class OpcAeReturnedAttributes
    {
        [JsonProperty("opcaev:category")]
        public int Category { get; set; }

        [JsonProperty("opcaev:attributeIds")]
        public int[] AttributeIds { get; set; }
    }

    /// <summary>A Form of the W3C WoT OPC A&amp;E binding, with the members of the Forms written before the binding.</summary>
    public sealed class OpcAeForm
    {
        public const string BindingNamespace = "https://www.w3.org/2026/wot/opcae";

        public const string Prefix = "opcaev";

        private static readonly string[] s_eventTypeNames = { "simple", "tracking", "condition" };

        [JsonProperty("href")]
        public string Href { get; set; }

        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(OpcStringOrArrayConverter))]
        public string[] Op { get; set; }

        [JsonProperty("opcaev:eventTypes", NullValueHandling = NullValueHandling.Ignore)]
        public string[] EventTypes { get; set; }

        [JsonProperty("opcaev:categories", NullValueHandling = NullValueHandling.Ignore)]
        public int[] Categories { get; set; }

        [JsonProperty("opcaev:lowSeverity", NullValueHandling = NullValueHandling.Ignore)]
        public int? LowSeverity { get; set; }

        [JsonProperty("opcaev:highSeverity", NullValueHandling = NullValueHandling.Ignore)]
        public int? HighSeverity { get; set; }

        [JsonProperty("opcaev:areas", NullValueHandling = NullValueHandling.Ignore)]
        public string[] Areas { get; set; }

        [JsonProperty("opcaev:sources", NullValueHandling = NullValueHandling.Ignore)]
        public string[] Sources { get; set; }

        [JsonProperty("opcaev:bufferTime", NullValueHandling = NullValueHandling.Ignore)]
        public uint? BufferTime { get; set; }

        [JsonProperty("opcaev:maxSize", NullValueHandling = NullValueHandling.Ignore)]
        public uint? MaxSize { get; set; }

        [JsonProperty("opcaev:keepAlive", NullValueHandling = NullValueHandling.Ignore)]
        public uint? KeepAlive { get; set; }

        [JsonProperty("opcaev:returnedAttributes", NullValueHandling = NullValueHandling.Ignore)]
        public OpcAeReturnedAttributes[] ReturnedAttributes { get; set; }

        [JsonProperty("opcaev:refresh", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Refresh { get; set; }

        [JsonProperty("opcaev:timeout", NullValueHandling = NullValueHandling.Ignore)]
        public uint? Timeout { get; set; }

        [JsonProperty("categories", NullValueHandling = NullValueHandling.Ignore)]
        public int[] LegacyCategories { get; set; }

        [JsonProperty("areas", NullValueHandling = NullValueHandling.Ignore)]
        public string[] LegacyAreas { get; set; }

        [JsonProperty("sources", NullValueHandling = NullValueHandling.Ignore)]
        public string[] LegacySources { get; set; }

        /// <summary>The event type bit mask of a Form written before the binding.</summary>
        [JsonProperty("eventTypes", NullValueHandling = NullValueHandling.Ignore)]
        public int? LegacyEventTypes { get; set; }

        [JsonProperty("lowSeverity", NullValueHandling = NullValueHandling.Ignore)]
        public int? LegacyLowSeverity { get; set; }

        [JsonProperty("highSeverity", NullValueHandling = NullValueHandling.Ignore)]
        public int? LegacyHighSeverity { get; set; }

        [JsonProperty("bufferTime", NullValueHandling = NullValueHandling.Ignore)]
        public int? LegacyBufferTime { get; set; }

        [JsonProperty("maxEvents", NullValueHandling = NullValueHandling.Ignore)]
        public int? LegacyMaxEvents { get; set; }

        [JsonProperty("keepAlive", NullValueHandling = NullValueHandling.Ignore)]
        public int? LegacyKeepAlive { get; set; }

        [JsonProperty("refreshOnConnect", NullValueHandling = NullValueHandling.Ignore)]
        public bool? LegacyRefreshOnConnect { get; set; }

        private bool HasSubscriptionTerms =>
            EventTypes != null || Categories != null || LowSeverity != null || HighSeverity != null || Areas != null || Sources != null
            || BufferTime != null || MaxSize != null || KeepAlive != null || ReturnedAttributes != null || Refresh != null;

        /// <summary>
        /// Resolves the Form of a property against the server; only the server status can be read.
        /// Returns null on success, otherwise the reason.
        /// </summary>
        public string ResolveProperty(OpcClassicServer server, Property property, out uint? timeout)
        {
            timeout = Timeout;
            if (Href == null)
            {
                return "href is required.";
            }

            string problem = OpcClassicUri.TryResolveItem(server, Href, out string source);
            if (problem != null)
            {
                return problem;
            }

            if (source != null)
            {
                return "A Form whose target contains a source name must not contain readproperty; only the server status can be read.";
            }

            string[] ops = Op is { Length: > 0 } ? Op : new[] { OpcClassicOps.ReadProperty };
            string unsupported = OpcClassicOps.FirstUnsupported(ops, OpcClassicOps.ReadProperty);
            if (unsupported != null)
            {
                return $"The OPC A&E binding defines no mapping for {unsupported} on a property.";
            }

            if (HasSubscriptionTerms)
            {
                return "The subscription terms of the OPC A&E binding must not be used in a Form that contains readproperty.";
            }

            if (property != null && !property.ReadOnly)
            {
                return "The server status is read-only; declare the property readOnly.";
            }

            return null;
        }

        /// <summary>
        /// Resolves the Form of an event against the server and returns the subscription it describes.
        /// Returns null on success, otherwise the reason.
        /// </summary>
        public string ResolveEvent(OpcClassicServer server, out OpcAeSubscriptionConfig config)
        {
            config = null;
            if (Href == null)
            {
                return "href is required.";
            }

            string problem = OpcClassicUri.TryResolveItem(server, Href, out string source);
            if (problem != null)
            {
                return problem;
            }

            string[] ops = Op is { Length: > 0 } ? Op : new[] { OpcClassicOps.SubscribeEvent, OpcClassicOps.UnsubscribeEvent };
            string unsupported = OpcClassicOps.FirstUnsupported(ops, OpcClassicOps.SubscribeEvent, OpcClassicOps.UnsubscribeEvent);
            if (unsupported != null)
            {
                return $"The OPC A&E binding defines no mapping for {unsupported} on an event.";
            }

            int eventTypes = 0;
            if (EventTypes != null)
            {
                foreach (string name in EventTypes)
                {
                    int index = System.Array.IndexOf(s_eventTypeNames, name);
                    if (index < 0)
                    {
                        return $"opcaev:eventTypes contains '{name}'; use simple, tracking and condition.";
                    }

                    eventTypes |= 1 << index;
                }

                if (eventTypes == 0)
                {
                    return "opcaev:eventTypes must not be empty.";
                }
            }
            else
            {
                eventTypes = server.IsLegacy && LegacyEventTypes is int legacy && (legacy & 7) != 0 ? legacy & 7 : 7;
            }

            int low = LowSeverity ?? (server.IsLegacy ? LegacyLowSeverity : null) ?? 1;
            int high = HighSeverity ?? (server.IsLegacy ? LegacyHighSeverity : null) ?? 1000;
            if (server.IsLegacy)
            {
                low = Math.Clamp(low, 1, 1000);
                high = Math.Clamp(high, 1, 1000);
            }

            if (low < 1 || low > 1000 || high < 1 || high > 1000)
            {
                return "opcaev:lowSeverity and opcaev:highSeverity must be from 1 to 1000.";
            }

            if (low > high)
            {
                return "opcaev:lowSeverity must not be higher than opcaev:highSeverity.";
            }

            string[] sources = Sources ?? (server.IsLegacy ? LegacySources : null);
            if (source != null)
            {
                if (Sources != null)
                {
                    return "A Form whose target contains a source name must not carry opcaev:sources.";
                }

                sources = new[] { source };
            }

            foreach (OpcAeReturnedAttributes returned in ReturnedAttributes ?? System.Array.Empty<OpcAeReturnedAttributes>())
            {
                if (returned == null || returned.AttributeIds == null)
                {
                    return "Every element of opcaev:returnedAttributes needs opcaev:category and opcaev:attributeIds.";
                }
            }

            if (ReturnedAttributes != null && ReturnedAttributes.GroupBy(returned => returned.Category).Any(group => group.Count() > 1))
            {
                return "opcaev:returnedAttributes lists a category more than once.";
            }

            config = new OpcAeSubscriptionConfig
            {
                EventTypes = eventTypes,
                Categories = Categories ?? (server.IsLegacy ? LegacyCategories : null) ?? System.Array.Empty<int>(),
                LowSeverity = low,
                HighSeverity = high,
                Areas = Areas ?? (server.IsLegacy ? LegacyAreas : null) ?? System.Array.Empty<string>(),
                Sources = sources ?? System.Array.Empty<string>(),
                BufferTime = BufferTime ?? (server.IsLegacy && LegacyBufferTime is int buffer ? (uint)Math.Max(0, buffer) : server.IsLegacy ? 1000u : 0u),
                MaxSize = MaxSize ?? (server.IsLegacy && LegacyMaxEvents is int max ? (uint)Math.Max(0, max) : server.IsLegacy ? 1000u : 0u),
                KeepAlive = KeepAlive ?? (server.IsLegacy && LegacyKeepAlive is int keepAlive && keepAlive > 0 ? (uint)keepAlive : null),
                ReturnedAttributes = (ReturnedAttributes ?? System.Array.Empty<OpcAeReturnedAttributes>())
                    .ToDictionary(returned => returned.Category, returned => returned.AttributeIds),
                Refresh = Refresh ?? (server.IsLegacy && (LegacyRefreshOnConnect ?? true)),
                Timeout = Timeout
            };

            return null;
        }
    }

    /// <summary>The OPC A&amp;E event subscription described by an event Form.</summary>
    public sealed class OpcAeSubscriptionConfig
    {
        /// <summary>The combination of OPC_SIMPLE_EVENT (1), OPC_TRACKING_EVENT (2) and OPC_CONDITION_EVENT (4).</summary>
        public int EventTypes { get; set; } = 7;

        public int[] Categories { get; set; } = System.Array.Empty<int>();

        public int LowSeverity { get; set; } = 1;

        public int HighSeverity { get; set; } = 1000;

        public string[] Areas { get; set; } = System.Array.Empty<string>();

        public string[] Sources { get; set; } = System.Array.Empty<string>();

        public uint BufferTime { get; set; }

        public uint MaxSize { get; set; }

        public uint? KeepAlive { get; set; }

        /// <summary>The attribute identifiers returned with the events of each category.</summary>
        public IReadOnlyDictionary<int, int[]> ReturnedAttributes { get; set; } = new Dictionary<int, int[]>();

        public bool Refresh { get; set; }

        public uint? Timeout { get; set; }

        /// <summary>The filter types (OPC_FILTER_BY_*) the subscription needs from the server.</summary>
        public int RequiredFilters()
        {
            int filters = 0;
            if (EventTypes != 7)
            {
                filters |= 1;
            }

            if (Categories.Length > 0)
            {
                filters |= 2;
            }

            if (LowSeverity != 1 || HighSeverity != 1000)
            {
                filters |= 4;
            }

            if (Areas.Length > 0)
            {
                filters |= 8;
            }

            if (Sources.Length > 0)
            {
                filters |= 16;
            }

            return filters;
        }
    }

    /// <summary>A Form of the W3C WoT OPC HDA binding.</summary>
    public sealed class OpcHdaForm
    {
        public const string BindingNamespace = "https://www.w3.org/2026/wot/opchda";

        public const string Prefix = "opchdav";

        [JsonProperty("href")]
        public string Href { get; set; }

        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(OpcStringOrArrayConverter))]
        public string[] Op { get; set; }

        [JsonProperty("opchdav:updateInterval", NullValueHandling = NullValueHandling.Ignore)]
        public ulong? UpdateInterval { get; set; }

        [JsonProperty("opchdav:timeout", NullValueHandling = NullValueHandling.Ignore)]
        public uint? Timeout { get; set; }

        /// <summary>
        /// Resolves the Form against the server of the Thing Description and checks it against the binding.
        /// Returns null and the resolved configuration on success, otherwise the reason.
        /// </summary>
        public string Resolve(OpcClassicServer server, Property property, out OpcHdaTagConfig config)
        {
            config = null;
            if (Href == null)
            {
                return "href is required.";
            }

            string problem = OpcClassicUri.TryResolveItem(server, Href, out string itemId);
            if (problem != null)
            {
                return problem;
            }

            string[] ops = Op is { Length: > 0 } ? Op : new[] { OpcClassicOps.ReadProperty };
            if (itemId == null)
            {
                string unsupported = OpcClassicOps.FirstUnsupported(ops, OpcClassicOps.ReadProperty);
                if (unsupported != null)
                {
                    return $"A Form that addresses the server object must only contain readproperty, not {unsupported}.";
                }
            }
            else
            {
                string unsupported = OpcClassicOps.FirstUnsupported(ops, OpcClassicOps.ReadProperty, OpcClassicOps.ObserveProperty, OpcClassicOps.UnobserveProperty);
                if (unsupported != null)
                {
                    return unsupported == OpcClassicOps.WriteProperty
                        ? "The OPC HDA binding defines no mapping for writeproperty; history is changed through OPC UA HistoryUpdate."
                        : $"The OPC HDA binding defines no mapping for {unsupported}.";
                }
            }

            bool observe = ops.Contains(OpcClassicOps.ObserveProperty);
            if (observe && UpdateInterval == null)
            {
                return "A Form with observeproperty must carry opchdav:updateInterval.";
            }

            if (property != null && !property.ReadOnly)
            {
                return "A property that uses an opchda Form must be declared readOnly.";
            }

            config = new OpcHdaTagConfig
            {
                ItemId = itemId,
                UpdateInterval = UpdateInterval,
                Timeout = Timeout,
                Observe = observe
            };

            return null;
        }
    }

    /// <summary>The resolved configuration of an OPC HDA tag, kept as the address of the tag.</summary>
    public sealed class OpcHdaTagConfig
    {
        /// <summary>The item ID; null for the server object.</summary>
        public string ItemId { get; set; }

        public ulong? UpdateInterval { get; set; }

        public uint? Timeout { get; set; }

        public bool Observe { get; set; }

        [JsonIgnore]
        public bool IsServer => ItemId == null;
    }
}
