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
    using Viscon.Communication.Ads.Common;
    using AdsDataType = Opc.Ua.Edge.Translator.Models.AdsDataType;

    /// <summary>
    /// The Beckhoff TwinCAT driver, an implementation of the W3C WoT ADS binding
    /// (https://w3c.github.io/wot-binding-templates/bindings/protocols/ads/).
    /// Thing Descriptions written before the binding, with the base ads://localAddress:plcAddress:amsPort
    /// and "symbol?bytes" forms with an XSD type, are still accepted.
    /// </summary>
    public class BeckhoffProtocolDriver : IProtocolDriver
    {
        private const string EndpointFormat = "ads://host[:port][/amsNetId:amsPort][/]";

        public string Scheme => AdsEndpoint.Scheme;

        public string WoTBindingUri => AdsForm.BindingNamespace;

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // network discovery is not implemented; assets are onboarded by endpoint and browsed
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public async Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            AdsEndpoint endpoint = ParseEndpoint(assetEndpoint);

            BeckhoffAsset asset = new();
            try
            {
                await asset.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                if (!asset.IsConnected)
                {
                    throw new Exception($"Could not connect to the Beckhoff PLC at {assetEndpoint}: {asset.LastConnectError ?? "Check that an AMS route to this translator exists on the PLC."}");
                }

                return await BrowseAsync(asset, assetName, assetEndpoint, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await asset.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Reports the ADS device name and TwinCAT version the PLC returns for ADS Read Device Info.</summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            AdsEndpoint endpoint = ParseEndpoint(assetEndpoint);

            BeckhoffAsset asset = new();
            try
            {
                await asset.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                if (!asset.IsConnected || asset.DeviceInfo == null)
                {
                    throw new Exception($"Could not connect to the Beckhoff PLC at {assetEndpoint}: {asset.LastConnectError ?? "Check that an AMS route to this translator exists on the PLC."}");
                }

                AdsDeviceInfo info = asset.DeviceInfo;
                return AssetIdentity.Create("Beckhoff Automation", info.DeviceName, FormattableString.Invariant($"{info.MajorVersion}.{info.MinorVersion}.{info.VersionBuild}"));
            }
            finally
            {
                await asset.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Generates a Thing Description from the symbol and data type tables of a connected PLC: every symbol of an
        /// elementary ADS type (or an alias or enumeration of one), every structure and every one-dimensional array of
        /// these becomes a read-only, observable property with a binding form; other symbols are skipped. A structure
        /// property is mapped to the OPC UA DataType the driver registers for its structure.
        /// </summary>
        public static async Task<ThingDescription> BrowseAsync(BeckhoffAsset asset, string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(asset);
            AdsEndpoint endpoint = ParseEndpoint(assetEndpoint);
            if (endpoint.IsLegacy)
            {
                // the binding keeps the source AMS Net ID out of the Thing Description
                Log.Logger.Warning(
                    "The legacy endpoint {Endpoint} names the source AMS Net ID {Source}; the generated Thing Description does not. Set {Variable} to {Source} if the AMS route on the PLC needs it.",
                    assetEndpoint,
                    endpoint.SourceNetId,
                    BeckhoffAsset.SourceNetIdVariable,
                    endpoint.SourceNetId);
            }

            // the asset may have asked the device for the AMS Net ID the endpoint does not name
            AdsEndpoint connected = asset.Endpoint;
            if ((connected != null)
                && string.Equals(connected.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase)
                && (connected.TcpPort == endpoint.TcpPort)
                && (connected.AmsPort == endpoint.AmsPort)
                && endpoint.TargetNetIdAssumed)
            {
                endpoint = connected;
            }

            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { AdsForm.Prefix, AdsForm.BindingNamespace } }],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = endpoint.ToBaseUri(),
                Title = assetName,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            IReadOnlyList<AdsSymbol> symbols = await asset.GetSymbolsAsync(cancellationToken).ConfigureAwait(false);

            Dictionary<string, AdsDataTypeInfo> dataTypes = null;
            if (symbols.Count > 0)
            {
                try
                {
                    dataTypes = AdsDataTypeInfo.ByName(await asset.GetDataTypesAsync(cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // without the data type table only symbols of elementary types and arrays of them are described
                    Log.Logger.Warning($"The data type table of the Beckhoff PLC could not be read, so structures are skipped: {ex.Message}");
                }
            }

            foreach (AdsSymbol symbol in symbols)
            {
                List<string> skipped = [];
                if (!AdsTypeMapping.TryCreateProperty(symbol.Name, symbol.TypeName, symbol.Size, dataTypes, assetName, out Property property, skipped))
                {
                    Log.Logger.Warning($"ADS symbol {symbol.Name} of type {symbol.TypeName} skipped: not an elementary type, structure or one-dimensional array the ADS binding describes.");
                    continue;
                }

                foreach (string member in skipped)
                {
                    Log.Logger.Information($"ADS symbol {symbol.Name}: the member {member} is not described, since the ADS binding has no mapping for it; writes keep its bytes.");
                }

                if (td.Properties.TryAdd(symbol.Name, property))
                {
                    Log.Logger.Information($"ADS symbol: Name={symbol.Name} Type={symbol.TypeName} Size={symbol.Size}");
                }
            }

            return td;
        }

        /// <summary>Parses an ADS endpoint, ads://host[:port][/amsNetId:amsPort][/], or a legacy base.</summary>
        public static AdsEndpoint ParseEndpoint(string assetEndpoint)
        {
            string problem = AdsEndpoint.TryParse(assetEndpoint, out AdsEndpoint endpoint);
            if (endpoint == null)
            {
                throw new Exception($"Expected a Beckhoff ADS endpoint in the format {EndpointFormat}, such as ads://192.168.0.10/192.168.0.10.1.1:851/: {problem}");
            }

            return endpoint;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            AdsEndpoint endpoint = DeviceEndpoint(td);

            // check if we can reach the Beckhoff asset
            BeckhoffAsset asset = new();
            await asset.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);

            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Checks a form against the binding and creates its tag. The tag address holds the normalized form as JSON:
        /// the href is reduced to the percent-encoded address relative to the device, and legacy terms are replaced
        /// by the binding terms. Forms that break a rule of the binding are rejected with an <see cref="ArgumentException"/>.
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

            Property property = FindProperty(td, variableId, href);
            if ((property?.Type == TypeEnum.Array) && (json["adsv:type"] == null) && (json["adsv:structureDefinition"] == null) && (json["adsv:elementCount"] == null) && (json["type"] != null))
            {
                // a legacy array form has no element count; it follows from the property and the byte count of the href
                json["adsv:elementCount"] = LegacyElementCount(property, json);
            }

            AdsForm adsForm;
            try
            {
                adsForm = json.ToObject<AdsForm>();
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Form {href}: {ex.Message}", ex);
            }

            string problem = Check(td, property, adsForm);
            if (problem != null)
            {
                throw new ArgumentException($"Form {href}: {problem}");
            }

            return new AssetTag()
            {
                Name = variableId,
                Address = JsonConvert.SerializeObject(adsForm),
                UnitID = unitId,
                Type = adsForm.IsStructure ? adsForm.StructureDefinition.TypeName : adsForm.DataType.Value.ToString(),
                PollingInterval = (int)Math.Min(adsForm.EffectivePollingTime, int.MaxValue),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>Resolves the href of a form against the device and checks the form; returns null when it is valid.</summary>
        private static string Check(ThingDescription td, Property property, AdsForm form)
        {
            if (string.IsNullOrWhiteSpace(form.Href))
            {
                return "href is required.";
            }

            if (!form.IsLegacy && (form.Href.IndexOfAny(['?', '#']) >= 0))
            {
                return "An ADS href has no query or fragment; percent-encode ? and # in a symbol name.";
            }

            AdsEndpoint device;
            try
            {
                device = DeviceEndpoint(td);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }

            string baseUri = td?.Base?.Trim();
            if (!device.IsLegacy && !string.IsNullOrEmpty(baseUri))
            {
                int path = baseUri.IndexOf('/', AdsEndpoint.Scheme.Length + 3);
                if ((path >= 0) && (path < baseUri.Length - 1) && !baseUri.EndsWith('/'))
                {
                    return $"The base {baseUri} has a path, so it must end with '/'; otherwise relative hrefs replace its AMS Net ID and AMS port.";
                }
            }

            string problem = AdsEndpoint.TryResolve(baseUri, form.Href, out AdsEndpoint target, out string address);
            if (problem != null)
            {
                return problem;
            }

            if (!target.SameTarget(device))
            {
                return $"The href resolves to the device {target}, but this Thing Description connects to {device}.";
            }

            form.Href = (address.Length == 0) ? "./" : AdsAddress.ToHref(address);
            if (form.IsLegacy)
            {
                form.ContentType = AdsForm.OctetStream;
            }

            problem = form.Validate();
            if (problem != null)
            {
                return problem;
            }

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
                        ? "The items of an array property with adsv:structureDefinition must be of type object."
                        : "A property with adsv:structureDefinition must be of type object.";
                }
            }

            if (form.ElementCount.HasValue)
            {
                if (property.Type != TypeEnum.Array)
                {
                    return "adsv:elementCount requires a property of type array.";
                }

                if (((property.MinItems != null) && (property.MinItems != form.ElementCount)) || ((property.MaxItems != null) && (property.MaxItems != form.ElementCount)))
                {
                    return $"minItems and maxItems of the array property must equal adsv:elementCount {form.ElementCount}, since the array is transferred as a whole.";
                }
            }
            else if (property.Type == TypeEnum.Array)
            {
                return "An array property needs adsv:elementCount.";
            }

            if (property.ReadOnly && form.HasOp(AdsForm.WriteProperty))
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

            List<AdsStructureDefinition> definitions = [];
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value?.Forms ?? [])
                {
                    AdsStructureDefinition definition = StructureDefinitionOf(form);
                    if (definition == null)
                    {
                        continue;
                    }

                    string problem = definition.Validate() ?? CheckStructureNames(td, definition);
                    if (problem != null)
                    {
                        Log.Logger.Error($"The structure definition of the ADS property {property.Key} is not registered: {problem}");
                        continue;
                    }

                    definitions.Add(definition);
                    if (string.IsNullOrEmpty(property.Value.OpcUaType))
                    {
                        property.Value.OpcUaType = AdsStructureTypes.MapToType(td.Name, definition.TypeName);
                    }
                }
            }

            AdsStructureTypes.Register(definitions, nodeManager, (ushort)namespaceIndex);
        }

        /// <summary>
        /// Checks that every structure type the definition names has the same layout wherever the Thing Description
        /// defines it, since the type name identifies the OPC UA DataType; returns null when it does.
        /// </summary>
        private static string CheckStructureNames(ThingDescription td, AdsStructureDefinition definition)
        {
            ThingDescription key = td ?? s_noThing;
            int count = key.Properties?.Count ?? 0;
            StructureLayoutCache cache = s_layouts.GetValue(key, _ => new StructureLayoutCache());
            Dictionary<string, List<AdsStructureDefinition>> layouts;
            lock (cache)
            {
                if ((cache.Layouts == null) || (cache.PropertyCount != count))
                {
                    cache.Layouts = StructureLayouts(key);
                    cache.PropertyCount = count;
                }

                layouts = cache.Layouts;
            }

            foreach (AdsStructureDefinition nested in definition.SelfAndNested())
            {
                if (layouts.TryGetValue(nested.TypeName, out List<AdsStructureDefinition> known) && known.Exists(k => !k.SameLayout(nested)))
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

            public Dictionary<string, List<AdsStructureDefinition>> Layouts;
        }

        /// <summary>The distinct layouts of each structure type defined in the forms of a Thing Description.</summary>
        private static Dictionary<string, List<AdsStructureDefinition>> StructureLayouts(ThingDescription td)
        {
            Dictionary<string, List<AdsStructureDefinition>> layouts = new(StringComparer.Ordinal);
            foreach (object form in td.Properties?.Values.Where(p => p?.Forms != null).SelectMany(p => p.Forms) ?? [])
            {
                AdsStructureDefinition definition = StructureDefinitionOf(form);
                if ((definition == null) || (definition.Validate() != null))
                {
                    continue;
                }

                foreach (AdsStructureDefinition nested in definition.SelfAndNested())
                {
                    if (!layouts.TryGetValue(nested.TypeName, out List<AdsStructureDefinition> known))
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

        private static AdsStructureDefinition StructureDefinitionOf(object form)
        {
            try
            {
                JToken json = (form is string text) ? JToken.Parse(text) : ((form as JToken) ?? JToken.FromObject(form));
                return (json as JObject)?["adsv:structureDefinition"]?.ToObject<AdsStructureDefinition>();
            }
            catch (Exception)
            {
                // not a form with a structure definition; CreateTag reports why
                return null;
            }
        }

        /// <summary>The device of a Thing Description: its base, else the endpoint of its first absolute ads href.</summary>
        private static AdsEndpoint DeviceEndpoint(ThingDescription td)
        {
            if (!string.IsNullOrWhiteSpace(td?.Base))
            {
                return ParseEndpoint(td.Base);
            }

            foreach (object form in td?.Properties?.Values.Where(p => p?.Forms != null).SelectMany(p => p.Forms) ?? [])
            {
                string href = HrefOf(form);
                if ((href != null) && href.StartsWith(AdsEndpoint.Scheme + "://", StringComparison.OrdinalIgnoreCase)
                    && (AdsEndpoint.TryParseAbsolute(href, out AdsEndpoint endpoint, out _) == null))
                {
                    return endpoint;
                }
            }

            throw new Exception($"The Thing Description needs a base in the format {EndpointFormat} or absolute ads hrefs.");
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

        /// <summary>
        /// The element count of a legacy array form: maxItems or minItems of the property, else the byte count of
        /// the href divided by the size of a float, double or boolean element.
        /// </summary>
        private static long LegacyElementCount(Property property, JObject form)
        {
            string href = form["href"]?.ToString();
            long byteCount = AdsForm.LegacyByteCount(href)
                ?? throw new ArgumentException($"The Beckhoff array {href} needs the byte count of the whole array in its href, for example MAIN.values?20.");

            string type = form["type"]?.ToString() ?? string.Empty;
            string xsdType = type.Substring(type.IndexOf(':') + 1).Trim().ToLowerInvariant();
            if (xsdType == "string")
            {
                throw new NotSupportedException($"The Beckhoff array {href}: arrays of strings are not supported.");
            }

            if ((property.MinItems != null) && (property.MaxItems != null) && (property.MinItems != property.MaxItems))
            {
                throw new ArgumentException($"The Beckhoff array {href} has a fixed size, so minItems and maxItems must be equal.");
            }

            // without maxItems the count follows from the element size, which only an integer array leaves open
            long count = property.MaxItems ?? property.MinItems ?? xsdType switch
            {
                "float" => byteCount / 4,
                "double" => byteCount / 8,
                "boolean" => byteCount,
                _ => throw new ArgumentException($"The Beckhoff array {href} needs maxItems, since its elements may be 1, 2, 4 or 8 bytes.")
            };

            if (count <= 0)
            {
                throw new ArgumentException($"The Beckhoff array {href} needs at least one element.");
            }

            return count;
        }
    }
}
