namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The Mitsubishi Electric MELSEC driver, an implementation of the W3C WoT MC protocol binding
    /// (https://w3c.github.io/wot-binding-templates/bindings/protocols/mc/).
    /// Thing Descriptions written before the binding, with an mcp base, "device?bytes" hrefs and an XSD type,
    /// and those written for its drafts, with an mcp base and mcpv terms, are still accepted.
    /// </summary>
    public class MitsubishiProtocolDriver : IProtocolDriver, IProtocolDriverSchemeAliases
    {
        private const string EndpointFormat = "mc://host:port[/network,station][/]";

        public string Scheme => McEndpoint.Scheme;

        public IReadOnlyList<string> SchemeAliases => [McEndpoint.LegacyScheme];

        public string WoTBindingUri => McForm.BindingNamespace;

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // the MC protocol has no discovery
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        /// <summary>
        /// The MC protocol cannot browse the device memory of a controller, so after checking the endpoint this
        /// throws <see cref="NotImplementedException"/>: the Thing Description must be provided.
        /// </summary>
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            ParseEndpoint(assetEndpoint);

            return Task.FromException<ThingDescription>(new NotImplementedException("MELSEC controllers cannot be browsed for their device memory over the MC protocol, so a WoT Thing Description must be provided for them."));
        }

        /// <summary>Parses an MC protocol endpoint, mc://host:port[/network,station][/].</summary>
        public static McEndpoint ParseEndpoint(string assetEndpoint)
        {
            string problem = McEndpoint.TryParse(assetEndpoint, out McEndpoint endpoint);
            if (problem != null)
            {
                throw new Exception($"Expected an MC protocol endpoint in the format {EndpointFormat}, such as mc://192.168.3.39:5007/0,255/: {problem}");
            }

            return endpoint;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            McEndpoint endpoint = DeviceEndpoint(td);
            McSettings settings = McSettings.FromThingDescription(td);

            // check if we can reach the controller
            MitsubishiAsset asset = new(settings);
            await asset.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);

            // MELSEC controllers have no unit IDs
            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Reads the model name of the controller with Read CPU model name, in the default message format of the
        /// binding (3E frame, binary code). MELSEC controllers do not report their firmware version over the MC protocol.
        /// </summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            McEndpoint endpoint = ParseEndpoint(assetEndpoint);

            McClient client = new(new McSettings(), endpoint, McClient.TcpConnector(endpoint.Host, endpoint.Port));
            await using (client.ConfigureAwait(false))
            {
                McCpuModel model = await client.ReadCpuModelAsync(
                    (ushort)(McForm.DefaultTimeout / McForm.MonitoringTimerUnit),
                    TimeSpan.FromMilliseconds(McForm.DefaultTimeout),
                    cancellationToken).ConfigureAwait(false);

                return AssetIdentity.Create("Mitsubishi Electric", model.Name, null);
            }
        }

        /// <summary>
        /// Checks a form against the binding and creates its tag. The tag address holds the normalized form as JSON:
        /// the href is reduced to the device address in the notation of the controller series, and legacy terms are
        /// replaced by the binding terms. Forms that break a rule of the binding are rejected with an <see cref="ArgumentException"/>.
        /// </summary>
        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
        {
            ArgumentNullException.ThrowIfNull(form);
            JObject json = (form is string text) ? JObject.Parse(text) : (JObject)((form as JObject)?.DeepClone() ?? JObject.FromObject(form));
            string href = json["href"]?.ToString();
            McForm.UpgradeDraftTerms(json);

            McForm mcForm;
            try
            {
                mcForm = json.ToObject<McForm>();
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Form {href}: {ex.Message}", ex);
            }

            Property property = FindProperty(td, variableId, href);
            string problem = Check(td, property, mcForm);
            if (problem != null)
            {
                throw new ArgumentException($"Form {href}: {problem}");
            }

            return new AssetTag()
            {
                Name = variableId,
                Address = JsonConvert.SerializeObject(mcForm),
                UnitID = unitId,
                Type = mcForm.IsStructure ? mcForm.StructureDefinition.TypeName : mcForm.DataType.Value.ToString(),
                PollingInterval = (int)Math.Min(mcForm.EffectivePollingTime, int.MaxValue),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>Resolves the href of a form against the device and checks the form; returns null when it is valid.</summary>
        private static string Check(ThingDescription td, Property property, McForm form)
        {
            if (string.IsNullOrWhiteSpace(form.Href))
            {
                return "href is required.";
            }

            if (!form.IsLegacy && (form.Href.IndexOfAny(['?', '#']) >= 0))
            {
                return "An mc href has no query or fragment.";
            }

            McSettings settings;
            McEndpoint device;
            try
            {
                settings = McSettings.FromThingDescription(td);
                device = DeviceEndpoint(td);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }

            string baseUri = td?.Base?.Trim();
            if (!string.IsNullOrEmpty(baseUri))
            {
                int path = baseUri.IndexOf('/', McEndpoint.SchemeLength(baseUri) + 2);
                if ((path >= 0) && (path < baseUri.Length - 1) && !baseUri.EndsWith('/'))
                {
                    return $"The base {baseUri} has a path, so it must end with '/'; otherwise relative hrefs replace its network and station number.";
                }
            }

            string problem = McEndpoint.TryResolve(baseUri, form.Href, out McEndpoint target, out string address);
            if (problem != null)
            {
                return problem;
            }

            if (!target.SameTarget(device))
            {
                return $"The href resolves to the request destination {target}, but this Thing Description connects to {device}.";
            }

            form.Href = address;
            problem = form.Validate(settings);
            if (problem != null)
            {
                return problem;
            }

            form.TryResolveAddress(settings.Series, out McAddress resolved);
            form.Href = resolved.ToString(settings.Series);

            if (form.IsStructure)
            {
                problem = CheckStructureNames(td, form.StructureDefinition);
                if (problem != null)
                {
                    return problem;
                }
            }

            if (property == null)
            {
                return null;
            }

            if (form.IsStructure)
            {
                TypeEnum? valueType = form.ElementCount.HasValue ? property.Items?.Type : property.Type;
                if ((property.Type != TypeEnum.Array || form.ElementCount.HasValue) && (valueType != null) && (valueType != TypeEnum.Object))
                {
                    return form.ElementCount.HasValue
                        ? "The items of an array property with mcv:structureDefinition must be of type object."
                        : "A property with mcv:structureDefinition must be of type object.";
                }
            }

            if (form.ElementCount.HasValue)
            {
                if (property.Type != TypeEnum.Array)
                {
                    return "mcv:elementCount requires a property of type array.";
                }

                if (((property.MinItems != null) && (property.MinItems != form.ElementCount)) || ((property.MaxItems != null) && (property.MaxItems != form.ElementCount)))
                {
                    return $"minItems and maxItems of the array property must equal mcv:elementCount {form.ElementCount}, since the array is transferred as a whole.";
                }
            }
            else if (property.Type == TypeEnum.Array)
            {
                return "An array property needs mcv:elementCount.";
            }

            if (property.ReadOnly && form.HasOp(McForm.WriteProperty))
            {
                return "A readOnly property must not have a form with writeproperty.";
            }

            return null;
        }

        /// <summary>
        /// Registers the OPC UA DataTypes of the structure definitions of a Thing Description in the namespace of the
        /// asset, so that structure properties become variables of these DataTypes. A structure property without
        /// uav:mapToType is mapped to the DataType of its structure.
        /// </summary>
        public void RegisterStructureTypes(ThingDescription td, UANodeManager nodeManager)
        {
            if ((td?.Properties == null) || (nodeManager == null) || string.IsNullOrEmpty(td.Name))
            {
                return;
            }

            int namespaceIndex = nodeManager.Server.NamespaceUris.GetIndex(UANodeManager.AssetNamespaceUri(td.Name));
            if (namespaceIndex < 0)
            {
                return;
            }

            List<McStructureDefinition> definitions = [];
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value?.Forms ?? [])
                {
                    McStructureDefinition definition = StructureDefinitionOf(form);
                    if (definition == null)
                    {
                        continue;
                    }

                    string problem = definition.Validate() ?? CheckStructureNames(td, definition);
                    if (problem != null)
                    {
                        Log.Logger.Error($"The structure definition of the MC protocol property {property.Key} is not registered: {problem}");
                        continue;
                    }

                    definitions.Add(definition);
                    if (string.IsNullOrEmpty(property.Value.OpcUaType))
                    {
                        property.Value.OpcUaType = McStructureTypes.MapToType(td.Name, definition.TypeName);
                    }
                }
            }

            McStructureTypes.Register(definitions, nodeManager, (ushort)namespaceIndex);
        }

        /// <summary>
        /// Checks that every structure type the definition names has the same layout wherever the Thing Description
        /// defines it, since the type name identifies the OPC UA DataType; returns null when it does.
        /// </summary>
        private static string CheckStructureNames(ThingDescription td, McStructureDefinition definition)
        {
            ThingDescription key = td ?? s_noThing;
            int count = key.Properties?.Count ?? 0;
            StructureLayoutCache cache = s_layouts.GetValue(key, _ => new StructureLayoutCache());
            Dictionary<string, List<McStructureDefinition>> layouts;
            lock (cache)
            {
                if ((cache.Layouts == null) || (cache.PropertyCount != count))
                {
                    cache.Layouts = StructureLayouts(key);
                    cache.PropertyCount = count;
                }

                layouts = cache.Layouts;
            }

            foreach (McStructureDefinition nested in definition.SelfAndNested())
            {
                if (layouts.TryGetValue(nested.TypeName, out List<McStructureDefinition> known) && known.Exists(k => !k.SameLayout(nested)))
                {
                    return $"The structure {nested.TypeName} is defined with different layouts in this Thing Description; one type name has one layout.";
                }
            }

            return null;
        }

        private static readonly ThingDescription s_noThing = new();

        private static readonly ConditionalWeakTable<ThingDescription, StructureLayoutCache> s_layouts = new();

        /// <summary>The structure layouts of a Thing Description, recomputed when its properties change.</summary>
        private sealed class StructureLayoutCache
        {
            public int PropertyCount;

            public Dictionary<string, List<McStructureDefinition>> Layouts;
        }

        /// <summary>The distinct layouts of each structure type defined in the forms of a Thing Description.</summary>
        private static Dictionary<string, List<McStructureDefinition>> StructureLayouts(ThingDescription td)
        {
            Dictionary<string, List<McStructureDefinition>> layouts = new(StringComparer.Ordinal);
            foreach (object form in td.Properties?.Values.Where(p => p?.Forms != null).SelectMany(p => p.Forms) ?? [])
            {
                McStructureDefinition definition = StructureDefinitionOf(form);
                if ((definition == null) || (definition.Validate() != null))
                {
                    continue;
                }

                foreach (McStructureDefinition nested in definition.SelfAndNested())
                {
                    if (!layouts.TryGetValue(nested.TypeName, out List<McStructureDefinition> known))
                    {
                        layouts[nested.TypeName] = known = [];
                    }

                    if (!known.Exists(k => k.SameLayout(nested)))
                    {
                        known.Add(nested);
                    }
                }
            }

            return layouts;
        }

        private static McStructureDefinition StructureDefinitionOf(object form)
        {
            try
            {
                JToken json = (form is string text) ? JToken.Parse(text) : ((form as JToken) ?? JToken.FromObject(form));
                JToken definition = (json as JObject)?["mcv:structureDefinition"] ?? (json as JObject)?[McForm.DraftPrefix + ":structureDefinition"];
                if (definition == null)
                {
                    return null;
                }

                definition = definition.DeepClone();
                McForm.UpgradeDraftTerms(definition);
                return definition.ToObject<McStructureDefinition>();
            }
            catch (Exception)
            {
                // not a form with a structure definition; CreateTag reports why
                return null;
            }
        }

        /// <summary>The endpoint of the controller: the base of the Thing Description, else the first absolute mc href.</summary>
        private static McEndpoint DeviceEndpoint(ThingDescription td)
        {
            if (!string.IsNullOrWhiteSpace(td?.Base))
            {
                string baseUri = td.Base.Trim();
                string problem = McEndpoint.TryParseAbsolute(baseUri, out McEndpoint endpoint, out string path);
                if ((problem == null) && (path.Length > 0) && !baseUri.EndsWith('/'))
                {
                    // the last segment of a base without a final slash is not part of the request destination
                    return endpoint;
                }

                return ParseEndpoint(baseUri);
            }

            foreach (object form in td?.Properties?.Values.Where(p => p?.Forms != null).SelectMany(p => p.Forms) ?? [])
            {
                string href = HrefOf(form);
                if ((href != null) && (McEndpoint.SchemeLength(href) > 0)
                    && (McEndpoint.TryParseAbsolute(href, out McEndpoint endpoint, out _) == null))
                {
                    return endpoint;
                }
            }

            throw new Exception($"The Thing Description needs a base in the format {EndpointFormat} or absolute mc hrefs.");
        }

        /// <summary>
        /// The property a form belongs to: the one named by the variable id with a form of this href, else the first
        /// with a form of this href. The variable id is the property name, optionally prefixed by "assetId:".
        /// </summary>
        private static Property FindProperty(ThingDescription td, string variableId, string href)
        {
            Property match = null;
            if ((td?.Properties == null) || string.IsNullOrEmpty(href))
            {
                return null;
            }

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                if ((property.Value?.Forms == null) || !property.Value.Forms.Any(f => HrefOf(f) == href))
                {
                    continue;
                }

                if ((variableId == property.Key) || (variableId?.EndsWith(":" + property.Key, StringComparison.Ordinal) == true))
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
                return ((form as JToken) ?? JToken.FromObject(form))["href"]?.ToString();
            }
            catch (Exception)
            {
                // not a form object
                return null;
            }
        }
    }
}
