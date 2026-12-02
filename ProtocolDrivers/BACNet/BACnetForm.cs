namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    /// <summary>The operations and services of the binding.</summary>
    public static class BACnetOps
    {
        public const string ReadProperty = "readproperty";
        public const string WriteProperty = "writeproperty";
        public const string ObserveProperty = "observeproperty";
        public const string UnobserveProperty = "unobserveproperty";
        public const string SubscribeEvent = "subscribeevent";
        public const string UnsubscribeEvent = "unsubscribeevent";
        public const string InvokeAction = "invokeaction";

        public const string ReadPropertyService = "ReadProperty";
        public const string WritePropertyService = "WriteProperty";
        public const string SubscribeCovService = "SubscribeCOV";
        public const string GetEventInfoService = "GetEventInfo";
        public const string AcknowledgeAlarmService = "AcknowledgeAlarm";
        public const string AddListElementService = "AddListElement";
        public const string RemoveListElementService = "RemoveListElement";

        public const string ContentType = "application/octet-stream";

        public const uint RecipientList = 102;

        public static readonly string[] Services =
        [
            ReadPropertyService, WritePropertyService, SubscribeCovService, GetEventInfoService,
            AcknowledgeAlarmService, AddListElementService, RemoveListElementService
        ];
    }

    /// <summary>How one operation of a property is performed: the BACnet property, the service and its parameters.</summary>
    public sealed class BACnetRequestConfig
    {
        public uint ObjectType { get; set; }

        public uint Instance { get; set; }

        public uint PropertyId { get; set; }

        public uint? ArrayIndex { get; set; }

        /// <summary>True when the href names no property, so the object is observed with SubscribeCOV.</summary>
        public bool PropertyOmitted { get; set; }

        public string Service { get; set; }

        public BACnetDataType DataType { get; set; }

        /// <summary>The command priority of WriteProperty; null sends none.</summary>
        public int? Priority { get; set; }

        /// <summary>Writes NULL to relinquish the command at the priority.</summary>
        public bool Relinquish { get; set; }

        /// <summary>The COV increment of SubscribeCOVProperty.</summary>
        public float? CovIncrement { get; set; }

        /// <summary>True when a change of value is subscribed with SubscribeCOVProperty rather than SubscribeCOV.</summary>
        [JsonIgnore]
        public bool UsesCovProperty => CovIncrement.HasValue || ArrayIndex.HasValue || (!PropertyOmitted && PropertyId != BACnetUri.PresentValue);
    }

    /// <summary>
    /// The configuration of a tag, the address of an <see cref="Models.AssetTag"/> as JSON. The host creates one tag
    /// per Form but writes through only one of them, so every tag of a property carries the operations of all its Forms.
    /// </summary>
    public sealed class BACnetTagConfig
    {
        public string Property { get; set; }

        /// <summary>True when the property has a structured OPC UA DataType, so structures are dictionaries rather than JSON text.</summary>
        public bool Structured { get; set; }

        public BACnetRequestConfig Read { get; set; }

        public BACnetRequestConfig Write { get; set; }

        public BACnetRequestConfig Observe { get; set; }

        public static readonly JsonSerializerSettings SerializerSettings = new()
        {
            NullValueHandling = NullValueHandling.Ignore,
            DefaultValueHandling = DefaultValueHandling.Ignore
        };

        public string ToJson() => JsonConvert.SerializeObject(this, SerializerSettings);

        public static BACnetTagConfig FromJson(string json) => JsonConvert.DeserializeObject<BACnetTagConfig>(json, SerializerSettings);
    }

    /// <summary>A Form of the binding, parsed and checked.</summary>
    public sealed class BACnetForm
    {
        public string Href { get; init; }

        public IReadOnlyList<string> Ops { get; init; }

        public string Service { get; init; }

        public BACnetHref Target { get; init; }

        public BACnetDataType DataType { get; init; }

        public static JObject ToJObject(object form)
        {
            return form switch
            {
                null => null,
                JObject json => json,
                string text => BACnetCodec.ParseJsonObject(text),
                _ => JObject.FromObject(form)
            };
        }

        /// <summary>The href of a Form, or null.</summary>
        public static string HrefOf(object form)
        {
            try
            {
                return ToJObject(form)?["href"] is JValue { Type: JTokenType.String } href ? (string)href : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The bacv:usesService of a Form, or null.</summary>
        public static string ServiceOf(object form)
        {
            try
            {
                return BACnetDataType.Term(ToJObject(form), "usesService") is JValue { Type: JTokenType.String } service ? (string)service : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>Parses the common terms of a Form: href, contentType, op, bacv:usesService and bacv:hasDataType.</summary>
        public static string TryParse(object form, uint device, string[] defaultOps, out BACnetForm parsed)
        {
            parsed = null;
            JObject json;
            try
            {
                json = ToJObject(form);
            }
            catch (JsonException ex)
            {
                return $"The Form is not a JSON object: {ex.Message}";
            }

            if (json == null)
            {
                return "The Form is empty.";
            }

            if (json["href"] is not JValue { Type: JTokenType.String } hrefToken)
            {
                return "The Form has no href.";
            }

            string href = (string)hrefToken;
            if (json["contentType"] is JToken contentType
                && (contentType.Type != JTokenType.String || !string.Equals(((string)contentType).Split(';')[0].Trim(), BACnetOps.ContentType, StringComparison.OrdinalIgnoreCase)))
            {
                return $"The contentType of the Form {href} is {contentType}; the binding uses {BACnetOps.ContentType}.";
            }

            List<string> ops = new();
            switch (json["op"])
            {
                case null:
                    ops.AddRange(defaultOps);
                    break;
                case JValue { Type: JTokenType.String } single:
                    ops.Add((string)single);
                    break;
                case JArray list when list.All(op => op.Type == JTokenType.String):
                    ops.AddRange(list.Select(op => (string)op));
                    break;
                default:
                    return $"The op of the Form {href} is neither a string nor an array of strings.";
            }

            string service = null;
            JToken serviceToken = BACnetDataType.Term(json, "usesService");
            if (serviceToken != null)
            {
                service = serviceToken.Type == JTokenType.String ? (string)serviceToken : null;
                if (!BACnetOps.Services.Contains(service, StringComparer.Ordinal))
                {
                    return $"The bacv:usesService {serviceToken} of the Form {href} is not one of {string.Join(", ", BACnetOps.Services)}.";
                }
            }

            string problem = BACnetDataType.TryParse(BACnetDataType.Term(json, "hasDataType"), out BACnetDataType dataType);
            if (problem != null)
            {
                return $"The bacv:hasDataType of the Form {href} is not valid: {problem}";
            }

            problem = BACnetUri.TryParseHref(href, out BACnetHref target);
            if (problem != null)
            {
                return problem;
            }

            if (target.Device is uint other && other != device)
            {
                return $"The href {href} addresses the device {other}, but the Thing is the device {device}.";
            }

            parsed = new BACnetForm { Href = href, Ops = ops, Service = service, Target = target, DataType = dataType };
            return null;
        }

        /// <summary>
        /// Checks the Forms of a property and merges them into the configuration of its tags: the first Form with
        /// readproperty is read, the first with writeproperty written and the first with observeproperty observed.
        /// </summary>
        public static string TryResolveProperty(ThingDescription td, string propertyName, Property property, object form, uint device, out BACnetTagConfig config)
        {
            config = new BACnetTagConfig { Property = propertyName, Structured = !string.IsNullOrEmpty(property?.OpcUaType) };
            List<object> forms = new() { form };
            forms.AddRange((property?.Forms ?? []).Where(other => other != null && !ReferenceEquals(other, form)));
            string[] defaultOps = property?.ReadOnly == true
                ? [BACnetOps.ReadProperty]
                : [BACnetOps.ReadProperty, BACnetOps.WriteProperty];

            BACnetRequestConfig read = null;
            BACnetRequestConfig write = null;
            BACnetRequestConfig observe = null;
            foreach (object candidate in forms)
            {
                string problem = TryParse(candidate, device, defaultOps, out BACnetForm parsed);
                if (problem != null)
                {
                    config = null;
                    return problem;
                }

                problem = parsed.ResolvePropertyOps(td, property, out BACnetRequestConfig formRead, out BACnetRequestConfig formWrite, out BACnetRequestConfig formObserve);
                if (problem != null)
                {
                    config = null;
                    return problem;
                }

                read ??= formRead;
                write ??= formWrite;
                observe ??= formObserve;
            }

            config.Read = read;
            config.Write = write;
            config.Observe = observe;
            return null;
        }

        private string ResolvePropertyOps(ThingDescription td, Property property, out BACnetRequestConfig read, out BACnetRequestConfig write, out BACnetRequestConfig observe)
        {
            read = null;
            write = null;
            observe = null;
            foreach (string op in Ops)
            {
                string[] services = op switch
                {
                    BACnetOps.ReadProperty => [BACnetOps.ReadPropertyService],
                    BACnetOps.WriteProperty => [BACnetOps.WritePropertyService, BACnetOps.AddListElementService, BACnetOps.RemoveListElementService],
                    BACnetOps.ObserveProperty or BACnetOps.UnobserveProperty => [BACnetOps.SubscribeCovService],
                    _ => null
                };

                if (services == null)
                {
                    return $"The op {op} of the Form {Href} is not one of the property operations of the binding: readproperty, writeproperty, observeproperty and unobserveproperty.";
                }

                if (Service != null && !services.Contains(Service, StringComparer.Ordinal))
                {
                    return $"The Form {Href} performs {op}, which the bacv:usesService {Service} cannot do; it needs {string.Join(" or ", services)}.";
                }
            }

            bool writes = Ops.Contains(BACnetOps.WriteProperty);
            bool observes = Ops.Contains(BACnetOps.ObserveProperty);
            string writeService = writes ? Service ?? BACnetOps.WritePropertyService : null;
            int? priority = null;
            bool relinquish = false;
            float? covIncrement = null;
            foreach ((string key, BACnetUriParameter parameter) in Target.Parameters)
            {
                string problem = ResolveParameter(td, property, parameter, out JToken value);
                if (problem != null)
                {
                    return problem;
                }

                switch (key)
                {
                    case BACnetUri.CommandPriority:
                    case BACnetUri.Relinquish:
                        if (writeService != BACnetOps.WritePropertyService)
                        {
                            return $"The query parameter {key} of the Form {Href} applies only to writeproperty with WriteProperty.";
                        }

                        if (key == BACnetUri.CommandPriority)
                        {
                            if (!TryInteger(value, out long number) && value != null)
                            {
                                return $"The commandPriority {value} of the Form {Href} is not an integer.";
                            }

                            if (value != null && (number is < 1 or > 16 || number == 6))
                            {
                                return $"The commandPriority {number} of the Form {Href} is not from 1 to 16 without 6, which is reserved for minimum on/off.";
                            }

                            priority = value == null ? null : (int)number;
                        }
                        else
                        {
                            bool? flag = value?.Type switch
                            {
                                null => false,
                                JTokenType.Boolean => (bool)value,
                                JTokenType.String when bool.TryParse((string)value, out bool parsed) => parsed,
                                _ => null
                            };
                            if (flag == null)
                            {
                                return $"The relinquish {value} of the Form {Href} is not a boolean.";
                            }

                            relinquish = flag.Value;
                        }

                        break;

                    case BACnetUri.CovIncrement:
                        if (!observes)
                        {
                            return $"The query parameter covIncrement of the Form {Href} applies only to observeproperty.";
                        }

                        if (value != null)
                        {
                            double? increment = value.Type switch
                            {
                                JTokenType.Integer or JTokenType.Float => (double)value,
                                JTokenType.String when double.TryParse((string)value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
                                _ => null
                            };
                            if (increment is not double positive || !double.IsFinite(positive) || positive < 0 || positive > float.MaxValue)
                            {
                                return $"The covIncrement {value} of the Form {Href} is not a number of at least 0.";
                            }

                            covIncrement = (float)positive;
                        }

                        break;
                }
            }

            BACnetRequestConfig Request(string service) => new()
            {
                ObjectType = Target.ObjectType,
                Instance = Target.Instance,
                PropertyId = Target.PropertyId,
                ArrayIndex = Target.ArrayIndex,
                PropertyOmitted = Target.PropertyOmitted,
                Service = service,
                DataType = DataType
            };

            if (Ops.Contains(BACnetOps.ReadProperty))
            {
                read = Request(BACnetOps.ReadPropertyService);
            }

            if (writes)
            {
                write = Request(writeService);
                write.Priority = priority;
                write.Relinquish = relinquish;
            }

            if (observes)
            {
                observe = Request(BACnetOps.SubscribeCovService);
                observe.CovIncrement = covIncrement;
            }

            return null;
        }

        /// <summary>
        /// The value of a query parameter: the literal of the href, else the default of the URI variable it names, else
        /// null for the protocol default. The host gives no runtime values for URI variables.
        /// </summary>
        private string ResolveParameter(ThingDescription td, Property property, BACnetUriParameter parameter, out JToken value)
        {
            value = null;
            if (parameter.Literal != null)
            {
                value = new JValue(parameter.Literal);
                return null;
            }

            object definition = null;
            if (property?.UriVariables?.TryGetValue(parameter.Variable, out object local) == true)
            {
                definition = local;
            }
            else if (td?.AdditionalData?.TryGetValue("uriVariables", out object shared) == true && JTokenOf(shared) is JObject variables)
            {
                definition = variables[parameter.Variable];
            }

            if (definition == null)
            {
                return $"The URI variable {parameter.Variable} of the Form {Href} is not defined in uriVariables.";
            }

            JToken schema = JTokenOf(definition);
            value = schema is JObject schemaObject ? schemaObject["default"] : null;
            if (value?.Type == JTokenType.Null)
            {
                value = null;
            }

            return null;
        }

        private static JToken JTokenOf(object value) => value switch
        {
            null => null,
            JToken token => token,
            string text => new JValue(text),
            _ => JToken.FromObject(value)
        };

        private static bool TryInteger(JToken value, out long number)
        {
            number = 0;
            switch (value?.Type)
            {
                case JTokenType.Integer:
                    number = (long)value;
                    return true;
                case JTokenType.Float when Math.Floor((double)value) == (double)value:
                    number = (long)(double)value;
                    return true;
                case JTokenType.String:
                    return long.TryParse((string)value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
                default:
                    return false;
            }
        }

        /// <summary>
        /// The Notification Class objects whose recipient lists the event affordances subscribe to: every Form of an
        /// event addresses the recipient-list (102) of a Notification Class object.
        /// </summary>
        public static string TryResolveEvents(ThingDescription td, uint device, out List<uint> notificationClasses)
        {
            notificationClasses = new List<uint>();
            foreach ((string name, TDEvent tdEvent) in td?.Events ?? new Dictionary<string, TDEvent>())
            {
                foreach (object form in tdEvent?.Forms ?? [])
                {
                    string problem = TryParse(form, device, [BACnetOps.SubscribeEvent, BACnetOps.UnsubscribeEvent], out BACnetForm parsed);
                    if (problem != null)
                    {
                        return $"The event {name}: {problem}";
                    }

                    if (parsed.Ops.Any(op => op is not (BACnetOps.SubscribeEvent or BACnetOps.UnsubscribeEvent)))
                    {
                        return $"The event {name}: the Form {parsed.Href} performs an op other than subscribeevent and unsubscribeevent.";
                    }

                    if (parsed.Service is not (null or BACnetOps.AddListElementService or BACnetOps.RemoveListElementService))
                    {
                        return $"The event {name}: the bacv:usesService {parsed.Service} of the Form {parsed.Href} does not subscribe to events.";
                    }

                    if (parsed.Target.ObjectType != BACnetUri.NotificationClassObjectType
                        || (!parsed.Target.PropertyOmitted && parsed.Target.PropertyId != BACnetOps.RecipientList)
                        || parsed.Target.ArrayIndex.HasValue || parsed.Target.Parameters.Count > 0)
                    {
                        return $"The event {name}: the href {parsed.Href} does not address the recipient-list (102) of a Notification Class object (15).";
                    }

                    if (!notificationClasses.Contains(parsed.Target.Instance))
                    {
                        notificationClasses.Add(parsed.Target.Instance);
                    }
                }
            }

            return null;
        }

        /// <summary>The event actions of the Thing, GetEventInfo or AcknowledgeAlarm, by the name of the action.</summary>
        public static string TryResolveActions(ThingDescription td, uint device, out Dictionary<string, string> actions)
        {
            actions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string name, TDAction action) in td?.Actions ?? new Dictionary<string, TDAction>())
            {
                foreach (object form in action?.Forms ?? [])
                {
                    string problem = TryParse(form, device, [BACnetOps.InvokeAction], out BACnetForm parsed);
                    if (problem != null)
                    {
                        return $"The action {name}: {problem}";
                    }

                    if (parsed.Ops.Any(op => op != BACnetOps.InvokeAction))
                    {
                        return $"The action {name}: the Form {parsed.Href} performs an op other than invokeaction.";
                    }

                    if (parsed.Service is not (BACnetOps.GetEventInfoService or BACnetOps.AcknowledgeAlarmService))
                    {
                        return $"The action {name}: the Form {parsed.Href} has no bacv:usesService GetEventInfo or AcknowledgeAlarm, the actions of the binding.";
                    }

                    if (parsed.Target.ObjectType != BACnetUri.DeviceObjectType || !parsed.Target.PropertyOmitted || parsed.Target.Parameters.Count > 0)
                    {
                        return $"The action {name}: the href {parsed.Href} does not address the Device object (8).";
                    }

                    actions.TryAdd(name, parsed.Service);
                }
            }

            return null;
        }
    }
}
