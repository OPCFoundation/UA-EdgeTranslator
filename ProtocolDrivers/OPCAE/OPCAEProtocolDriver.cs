namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The driver of the W3C WoT OPC A&amp;E binding. The server URI is opcae://localhost/{server-id}/; an event Form
    /// describes an event subscription, whose events the host reports as OPC UA events and conditions, and a property
    /// Form that addresses the server object reads the server status. Thing Descriptions written before the binding,
    /// with the scheme opc.ae and the former subscription terms, keep working.
    /// </summary>
    public sealed class OPCAEProtocolDriver : IProtocolDriver, IProtocolDriverSchemeAliases
    {
        public const string BindingScheme = "opcae";

        public const string LegacyScheme = "opc.ae";

        private const string ServerStatusProperty = "ServerStatus";

        private const string AlarmsEvent = "Alarms";

        public string Scheme => BindingScheme;

        public IReadOnlyList<string> SchemeAliases => [LegacyScheme];

        public string WoTBindingUri => OpcAeForm.BindingNamespace;

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // OPC A&E servers register no component category that the OPC Core Components enumerate reliably, so the
            // server ID is given explicitly
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        // The OPC A&E client is synchronous COM.
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
            => Task.FromResult(BrowseAndGenerateTD(assetName, assetEndpoint));

        /// <summary>
        /// Describes the server: one property for the server status, and one event for all events of the server,
        /// with a refresh, and the event attributes of every category as returned attributes.
        /// </summary>
        private static ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint)
        {
            OpcClassicServer server = ParseServer(assetEndpoint);
            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { OpcAeForm.Prefix, OpcAeForm.BindingNamespace } }],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new SecurityDefinitions { NosecSc = new NosecSc { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Title = assetName,
                Base = server.Uri,
                Properties = new Dictionary<string, Property>
                {
                    [ServerStatusProperty] = new Property
                    {
                        Type = TypeEnum.Object,
                        ReadOnly = true,
                        Observable = false,
                        OpcUaType = OpcClassicServerStatus.MapToType(assetName, OpcClassicServerKind.Ae),
                        Forms = [new JObject { ["href"] = "./", ["op"] = OpcClassicOps.ReadProperty }]
                    }
                },
                Actions = new Dictionary<string, TDAction>(),
                Events = new Dictionary<string, TDEvent>()
            };

            JObject form = new()
            {
                ["href"] = "./",
                ["op"] = new JArray(OpcClassicOps.SubscribeEvent, OpcClassicOps.UnsubscribeEvent),
                ["opcaev:refresh"] = true
            };

            JObject data = EventDataSchema();
            JArray returned = new();
            try
            {
                Opc.Ae.Server client = OPCAEAsset.CreateClient(server);
                try
                {
                    client.Connect();
                    DescribeEventSpace(client, returned, (JObject)data["properties"]);
                }
                finally
                {
                    OPCAEAsset.Release(client);
                }
            }
            catch (Exception ex) when (ex is not ArgumentException)
            {
                Exception explained = OPCAEAsset.Explain(ex, server);
                if (ReferenceEquals(explained, ex))
                {
                    throw;
                }

                throw explained;
            }

            if (returned.Count > 0)
            {
                form["opcaev:returnedAttributes"] = returned;
            }

            td.Events[AlarmsEvent] = new TDEvent
            {
                Title = "Events of " + server.ServerId,
                Data = data,
                Forms = [form]
            };

            return td;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(td);
            OpcClassicServer server = ParseServer(td.Base);
            OPCAEAsset asset = new(server, ResolveSubscriptions(td, server));
            await asset.ConnectAsync(OpcClassicUri.LocalHost, 0, cancellationToken).ConfigureAwait(false);
            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Checks the Form of a property against the binding: only the server status can be read. The address of the
        /// tag is the timeout of the read, as JSON.
        /// </summary>
        public AssetTag CreateTag(ThingDescription td, object form, string assetId, byte unitId, string variableId, string mappedUAExpandedNodeId, string mappedUAFieldPath)
        {
            ArgumentNullException.ThrowIfNull(td);
            ArgumentNullException.ThrowIfNull(form);

            OpcClassicServer server = ParseServer(td.Base);
            OpcAeForm aeForm = ReadForm(form, variableId);
            Property property = FindProperty(td, variableId, aeForm.Href);
            string problem = aeForm.ResolveProperty(server, property, out uint? timeout);
            if (problem != null)
            {
                throw new ArgumentException($"The OPC A&E Form {aeForm.Href} of {variableId} is not valid: {problem}");
            }

            return new AssetTag
            {
                Name = variableId,
                Address = JsonConvert.SerializeObject(new OpcAeStatusConfig { Timeout = timeout }),
                UnitID = unitId,
                Type = OpcClassicServerStatus.TypeName(OpcClassicServerKind.Ae),
                PollingInterval = 1000,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>Makes every property that reads the server status a variable of the OPC A&amp;E server status DataType.</summary>
        public void RegisterStructureTypes(ThingDescription td, UANodeManager nodeManager)
        {
            if (td?.Properties == null || nodeManager == null || string.IsNullOrEmpty(td.Name)
                || OpcClassicUri.TryParseServer(td.Base, BindingScheme, LegacyScheme, out OpcClassicServer server) != null)
            {
                return;
            }

            bool registered = false;
            foreach (Property property in td.Properties.Values)
            {
                if (!(property?.Forms ?? []).Any(form => AddressesServer(server, form)))
                {
                    continue;
                }

                OpcClassicServerStatus.ApplyTo(property, td.Name, OpcClassicServerKind.Ae);
                if (!registered)
                {
                    OpcClassicServerStatus.Register(td.Name, OpcClassicServerKind.Ae, nodeManager);
                    registered = true;
                }
            }
        }

        /// <summary>
        /// Resolves the event Forms of the Thing Description into the event subscriptions of the asset. A Form that breaks
        /// a rule of the binding is rejected with an <see cref="ArgumentException"/>. A Thing Description written before
        /// the binding without an event Form subscribes to all events, as the former driver did.
        /// </summary>
        internal static IReadOnlyList<OpcAeSubscriptionConfig> ResolveSubscriptions(ThingDescription td, OpcClassicServer server)
        {
            List<OpcAeSubscriptionConfig> subscriptions = new();
            foreach ((string name, TDEvent tdEvent) in td.Events ?? new Dictionary<string, TDEvent>())
            {
                foreach (object form in tdEvent?.Forms ?? [])
                {
                    OpcAeForm aeForm = ReadForm(form, name);
                    string problem = aeForm.ResolveEvent(server, out OpcAeSubscriptionConfig config);
                    if (problem != null)
                    {
                        throw new ArgumentException($"The OPC A&E Form {aeForm.Href} of event {name} is not valid: {problem}");
                    }

                    subscriptions.Add(config);
                }
            }

            if (subscriptions.Count == 0 && server.IsLegacy)
            {
                new OpcAeForm { Href = server.Uri }.ResolveEvent(server, out OpcAeSubscriptionConfig config);
                subscriptions.Add(config);
            }

            return subscriptions;
        }

        private static void DescribeEventSpace(Opc.Ae.Server client, JArray returned, JObject members)
        {
            foreach (int eventType in new[] { OpcAeMapping.SimpleEvent, OpcAeMapping.TrackingEvent, OpcAeMapping.ConditionEvent })
            {
                Opc.Ae.Category[] categories;
                try
                {
                    categories = client.QueryEventCategories(eventType) ?? [];
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning("Querying the OPC A&E event categories of event type {EventType} failed: {Message}", eventType, ex.Message);
                    continue;
                }

                foreach (Opc.Ae.Category category in categories)
                {
                    Opc.Ae.Attribute[] attributes;
                    try
                    {
                        attributes = client.QueryEventAttributes(category.ID) ?? [];
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Warning("Querying the OPC A&E event attributes of category {Category} failed: {Message}", category.ID, ex.Message);
                        continue;
                    }

                    if (attributes.Length == 0 || returned.Any(r => (int)r["opcaev:category"] == category.ID))
                    {
                        continue;
                    }

                    returned.Add(new JObject
                    {
                        ["opcaev:category"] = category.ID,
                        ["opcaev:attributeIds"] = new JArray(attributes.Select(attribute => attribute.ID))
                    });

                    foreach (Opc.Ae.Attribute attribute in attributes)
                    {
                        string name = OpcAeMapping.Normalize(attribute.Name) == "ACKCOMMENT" ? "Comment" : attribute.Name;
                        if (!string.IsNullOrEmpty(name) && members[name] == null)
                        {
                            members[name] = AttributeSchema(attribute.DataType);
                        }
                    }
                }
            }
        }

        private static JObject AttributeSchema(Type type)
        {
            Type element = type != null && type.IsArray ? type.GetElementType() : type;
            OpcDaDataType dataType = element == null ? null : OpcDaTypes.FromClrType(element);
            JObject schema = new() { ["type"] = dataType?.SchemaType.ToString().ToLowerInvariant() ?? "string" };
            if (dataType == OpcDaTypes.Date)
            {
                schema["format"] = "date-time";
            }

            if (type != null && type.IsArray)
            {
                schema = new JObject { ["type"] = "array", ["items"] = schema };
            }

            return schema;
        }

        /// <summary>The Data Schema of the event notification of the binding.</summary>
        private static JObject EventDataSchema()
        {
            static JObject Text() => new() { ["type"] = "string" };
            static JObject Time() => new() { ["type"] = "string", ["format"] = "date-time" };
            static JObject Flag() => new() { ["type"] = "boolean" };
            static JObject State(params (string Name, JObject Schema)[] members) =>
                new() { ["type"] = "object", ["properties"] = new JObject(members.Select(m => new JProperty(m.Name, m.Schema))) };

            return new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["EventId"] = new JObject { ["type"] = "string", ["contentEncoding"] = "base64" },
                    ["EventType"] = Text(),
                    ["SourceName"] = Text(),
                    ["Time"] = Time(),
                    ["ReceiveTime"] = Time(),
                    ["Message"] = Text(),
                    ["Severity"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 1000 },
                    ["ClientUserId"] = Text(),
                    ["ConditionClassName"] = Text(),
                    ["ConditionName"] = Text(),
                    ["Quality"] = new JObject { ["type"] = "integer" },
                    ["Retain"] = Flag(),
                    ["EnabledState"] = State(("Id", Flag())),
                    ["ActiveState"] = State(("Id", Flag()), ("TransitionTime", Time()), ("EffectiveDisplayName", Text())),
                    ["AckedState"] = State(("Id", Flag())),
                    ["Comment"] = Text()
                }
            };
        }

        private static bool AddressesServer(OpcClassicServer server, object form)
        {
            try
            {
                OpcAeForm aeForm = OpcClassicOps.ReadForm<OpcAeForm>(form);
                return aeForm?.Href != null && OpcClassicUri.TryResolveItem(server, aeForm.Href, out string source) == null && source == null;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static OpcAeForm ReadForm(object form, string name)
        {
            try
            {
                return OpcClassicOps.ReadForm<OpcAeForm>(form) ?? throw new ArgumentException($"The OPC A&E Form of {name} is empty.");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"The OPC A&E Form of {name} is not valid: {ex.Message}", ex);
            }
        }

        private static OpcClassicServer ParseServer(string uri)
        {
            string problem = OpcClassicUri.TryParseServer(uri, BindingScheme, LegacyScheme, out OpcClassicServer server);
            if (problem != null)
            {
                throw new ArgumentException(problem);
            }

            return server;
        }

        private static Property FindProperty(ThingDescription td, string variableId, string href)
        {
            if (td?.Properties == null)
            {
                return null;
            }

            Property match = null;
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                if (property.Value?.Forms == null || !property.Value.Forms.Any(f => HrefOf(f) == href))
                {
                    continue;
                }

                if (variableId == property.Key || variableId?.EndsWith(":" + property.Key, StringComparison.Ordinal) == true)
                {
                    return property.Value;
                }

                match ??= property.Value;
            }

            return match;
        }

        private static string HrefOf(object form)
        {
            try
            {
                return OpcClassicOps.ReadForm<OpcAeForm>(form)?.Href;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>The address of a tag that reads the server status of an OPC A&amp;E server.</summary>
    internal sealed class OpcAeStatusConfig
    {
        [JsonProperty("timeout", NullValueHandling = NullValueHandling.Ignore)]
        public uint? Timeout { get; set; }
    }
}
