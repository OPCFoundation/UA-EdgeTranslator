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
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using TitaniumAS.Opc.Client.Common;
    using TitaniumAS.Opc.Client.Da;
    using TitaniumAS.Opc.Client.Da.Browsing;

    /// <summary>
    /// The driver of the W3C WoT OPC DA binding. The server URI is opcda://localhost/{server-id}/ and the
    /// href of a Form is the percent-encoded item ID, or the server URI for the server status. Thing Descriptions
    /// written before the binding, with the scheme opc.da and verbatim item IDs, keep working.
    /// </summary>
    public class OPCDAProtocolDriver : IProtocolDriver, IProtocolDriverSchemeAliases
    {
        public const string BindingScheme = "opcda";

        public const string LegacyScheme = "opc.da";

        private const string ServerStatusProperty = "ServerStatus";

        private const int MaxBrowseDepth = 32;

        public string Scheme => BindingScheme;

        public IReadOnlyList<string> SchemeAliases => [LegacyScheme];

        public string WoTBindingUri => OpcDaForm.BindingNamespace;

        // The OPC DA client is synchronous COM.
        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(Discover());

        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
            => Task.FromResult(BrowseAndGenerateTD(assetName, assetEndpoint));

        private static List<string> Discover()
        {
            List<string> discovered = new();

            try
            {
                // the binding uses local COM only, so only the servers of this computer are enumerated
                OpcServerEnumeratorAuto enumerator = new();
                OpcServerDescription[] servers = enumerator.Enumerate(
                    OpcClassicUri.LocalHost,
                    OpcServerCategory.OpcDaServer10,
                    OpcServerCategory.OpcDaServer20,
                    OpcServerCategory.OpcDaServer30);

                foreach (OpcServerDescription server in servers)
                {
                    discovered.Add(ServerUri(BindingScheme, server.ProgId, server.CLSID));
                    Log.Logger.Information("Discovered OPC DA server {ProgId}", server.ProgId);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Error discovering OPC DA servers: {Message}", ex.Message);
            }

            return discovered;
        }

        /// <summary>The server URI of a discovered server: by ProgID, or by CLSID when the ProgID is outside the syntax of the binding.</summary>
        internal static string ServerUri(string scheme, string progId, Guid clsid) => OpcClassicUri.DiscoveredServerUri(scheme, progId, clsid);

        /// <summary>
        /// Browses the server and describes every item whose canonical data type the binding defines as a property:
        /// the data type comes from item property 1, readOnly from the access rights (item property 5), and the update
        /// rate from the server scan rate (item property 6). The server status becomes the ServerStatus property.
        /// </summary>
        private ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint)
        {
            OpcClassicServer server = ParseServer(assetEndpoint);
            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { OpcDaForm.Prefix, OpcDaForm.BindingNamespace } }],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = server.Uri,
                Title = assetName,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            td.Properties[ServerStatusProperty] = new Property
            {
                Type = TypeEnum.Object,
                ReadOnly = true,
                Observable = true,
                OpcUaType = OpcClassicServerStatus.MapToType(assetName, OpcClassicServerKind.Da),
                Forms = [new JObject
                {
                    ["href"] = "./",
                    ["op"] = new JArray(OpcClassicOps.ReadProperty, OpcClassicOps.ObserveProperty, OpcClassicOps.UnobserveProperty),
                    ["opcdav:updateRate"] = 1000
                }]
            };

            using OpcDaServer client = OPCDAAsset.CreateClient(server);
            client.Connect();
            try
            {
                OpcDaBrowserAuto browser = new(client);
                BrowseElements(browser, null, td, 0);
            }
            finally
            {
                client.Disconnect();
            }

            return td;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(td);
            OPCDAAsset asset = new(ParseServer(td.Base));
            await asset.ConnectAsync(OpcClassicUri.LocalHost, 0, cancellationToken).ConfigureAwait(false);

            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Checks a Form against the binding and creates its tag; the address of the tag is the resolved configuration
        /// as JSON. A Form that breaks a rule of the binding is rejected with an <see cref="ArgumentException"/>.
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
            ArgumentNullException.ThrowIfNull(td);
            ArgumentNullException.ThrowIfNull(form);

            OpcClassicServer server = ParseServer(td.Base);
            OpcDaForm daForm;
            try
            {
                daForm = OpcClassicOps.ReadForm<OpcDaForm>(form) ?? throw new ArgumentException($"The OPC DA Form of {variableId} is empty.");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"The OPC DA Form of {variableId} is not valid: {ex.Message}", ex);
            }

            Property property = FindProperty(td, variableId, daForm.Href);
            string problem = daForm.Resolve(server, property, out OpcDaTagConfig config);
            if (problem != null)
            {
                throw new ArgumentException($"The OPC DA Form {daForm.Href} of {variableId} is not valid: {problem}");
            }

            if (server.IsLegacy && !config.IsServer)
            {
                // before the binding, Forms only listed readproperty, and every property that was not readOnly was written
                config.Write = property?.ReadOnly != true;
            }

            OpcDaDataType type = OpcDaTypes.FromVarType(config.VarType ?? config.LegacyVarType ?? OpcDaTypes.VtEmpty);
            return new AssetTag()
            {
                Name = variableId,
                Address = JsonConvert.SerializeObject(config),
                UnitID = unitId,
                Type = config.IsServer ? OpcClassicServerStatus.TypeName(OpcClassicServerKind.Da) : (type?.Name ?? "VT_EMPTY"),
                PollingInterval = (int)Math.Min(config.UpdateRate == 0 ? 1000 : config.UpdateRate, int.MaxValue),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>Makes every property that reads the server status a variable of the OPC DA server status DataType.</summary>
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
                if (!(property?.Forms ?? []).Any(form => ReadsServerStatus(server, form)))
                {
                    continue;
                }

                OpcClassicServerStatus.ApplyTo(property, td.Name, OpcClassicServerKind.Da);
                if (!registered)
                {
                    OpcClassicServerStatus.Register(td.Name, OpcClassicServerKind.Da, nodeManager);
                    registered = true;
                }
            }
        }

        private static bool ReadsServerStatus(OpcClassicServer server, object form)
        {
            try
            {
                OpcDaForm daForm = OpcClassicOps.ReadForm<OpcDaForm>(form);
                return daForm?.Href != null && daForm.PropertyId == null
                    && OpcClassicUri.TryResolveItem(server, daForm.Href, out string itemId) == null && itemId == null;
            }
            catch (JsonException)
            {
                return false;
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
                return OpcClassicOps.ReadForm<OpcDaForm>(form)?.Href;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static void BrowseElements(OpcDaBrowserAuto browser, string parentId, ThingDescription td, int depth)
        {
            if (depth > MaxBrowseDepth)
            {
                return;
            }

            OpcDaPropertiesQuery query = new(true, new[] { 1, 5, 6 });
            foreach (OpcDaBrowseElement element in browser.GetElements(parentId, null, query) ?? [])
            {
                if (element.IsItem && !string.IsNullOrEmpty(element.ItemId))
                {
                    AddItem(element, td);
                }

                if (element.HasChildren)
                {
                    BrowseElements(browser, element.ItemId, td, depth + 1);
                }
            }
        }

        private static void AddItem(OpcDaBrowseElement element, ThingDescription td)
        {
            OpcDaItemProperty[] properties = element.ItemProperties?.Properties ?? [];
            object canonical = properties.FirstOrDefault(p => p.PropertyId == 1 && !p.ErrorId.Failed)?.Value;
            object rights = properties.FirstOrDefault(p => p.PropertyId == 5 && !p.ErrorId.Failed)?.Value;
            object scanRate = properties.FirstOrDefault(p => p.PropertyId == 6 && !p.ErrorId.Failed)?.Value;

            int varType = canonical == null ? 0 : Convert.ToInt32(canonical, CultureInfo.InvariantCulture);
            OpcDaDataType type = OpcDaTypes.FromVarType(varType);
            if (type == null)
            {
                Log.Logger.Warning("OPC DA item {ItemId} skipped: its canonical data type {VarType} is not a data type of the OPC DA binding.", element.ItemId, varType);
                return;
            }

            bool isArray = (varType & OpcDaTypes.VtArray) != 0;
            int accessRights = rights == null ? 3 : Convert.ToInt32(rights, CultureInfo.InvariantCulture);
            bool readable = (accessRights & 1) != 0;
            bool writable = (accessRights & 2) != 0;
            if (!readable && !writable)
            {
                return;
            }

            List<string> ops = new();
            if (readable)
            {
                ops.Add(OpcClassicOps.ReadProperty);
            }

            if (writable)
            {
                ops.Add(OpcClassicOps.WriteProperty);
            }

            if (readable)
            {
                ops.Add(OpcClassicOps.ObserveProperty);
                ops.Add(OpcClassicOps.UnobserveProperty);
            }

            JObject form = new()
            {
                ["href"] = OpcClassicUri.EncodeItemHref(element.ItemId),
                ["op"] = new JArray(ops),
                ["opcdav:type"] = type.Term
            };

            if (isArray)
            {
                form["opcdav:array"] = true;
            }

            if (readable && scanRate != null)
            {
                uint rate = (uint)Math.Clamp(Math.Round(Convert.ToDouble(scanRate, CultureInfo.InvariantCulture)), 0, uint.MaxValue);
                if (rate > 0)
                {
                    form["opcdav:maxAge"] = rate;
                    form["opcdav:updateRate"] = rate;
                }
            }

            Property property = new()
            {
                Type = isArray ? TypeEnum.Array : type.SchemaType,
                ReadOnly = !writable,
                Observable = readable,
                OpcUaType = type == OpcDaTypes.UI8 ? Property.UInt64MapToType : null,
                Minimum = isArray ? null : type.Minimum,
                Maximum = isArray ? null : type.Maximum,
                Items = isArray ? new ArrayItems { Type = type.SchemaType, Minimum = type.Minimum, Maximum = type.Maximum } : null,
                Forms = [form]
            };

            if (!td.Properties.TryAdd(element.ItemId, property))
            {
                Log.Logger.Warning("OPC DA item {ItemId} skipped: a property of that name exists.", element.ItemId);
            }
        }
    }
}
