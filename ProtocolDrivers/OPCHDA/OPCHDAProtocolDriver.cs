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

    /// <summary>
    /// The driver of the W3C WoT OPC HDA binding. The server URI is opchda://localhost/{server-id}/; a property Form
    /// addresses a historized item, whose most recently historized value readproperty returns and whose newly
    /// historized values observeproperty delivers, and a Form that addresses the server object reads the historian
    /// status. The history of the items is read and updated through OPC UA HistoryRead and HistoryUpdate.
    /// </summary>
    public sealed class OPCHDAProtocolDriver : IProtocolDriver
    {
        public const string BindingScheme = "opchda";

        private const string ServerStatusProperty = "ServerStatus";

        private const int MaxBrowseDepth = 32;

        private const int MaxBrowseItems = 10000;

        private const ulong DefaultUpdateInterval = 1000;

        private static readonly int[] s_describingAttributes =
        {
            OpcHdaMapping.AttributeDataType,
            OpcHdaMapping.AttributeDescription,
            OpcHdaMapping.AttributeEngineeringUnits,
            OpcHdaMapping.AttributeArchiving,
            OpcHdaMapping.AttributeMinTimeInterval
        };

        public string Scheme => BindingScheme;

        public string WoTBindingUri => OpcHdaForm.BindingNamespace;

        // The OPC HDA client is synchronous COM.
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
                using OpcCom.ServerEnumerator enumerator = new();
                foreach (Opc.Server server in enumerator.GetAvailableServers(Opc.Specification.COM_HDA_10) ?? [])
                {
                    string uri = ServerUri(server?.Url?.Path);
                    if (uri != null)
                    {
                        discovered.Add(uri);
                        Log.Logger.Information("Discovered OPC HDA server {Server}", uri);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Error discovering OPC HDA servers: {Message}", ex.Message);
            }

            return discovered;
        }

        /// <summary>The server URI of a server the OPC Core Components enumerate, whose URL path is ProgID/CLSID.</summary>
        internal static string ServerUri(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            string[] parts = path.Split('/');
            string progId = parts[0];
            Guid clsid = parts.Length > 1 && Guid.TryParse(parts[1], out Guid parsed) ? parsed : Guid.Empty;
            if (clsid == Guid.Empty)
            {
                return OpcClassicUri.TryParseServer($"{BindingScheme}://{OpcClassicUri.LocalHost}/{progId}/", BindingScheme, null, out OpcClassicServer server) == null
                    ? server.Uri
                    : null;
            }

            return OpcClassicUri.DiscoveredServerUri(BindingScheme, progId, clsid);
        }

        /// <summary>
        /// Browses the server and describes every item as a read-only property, as the binding suggests: the data type
        /// (item attribute 1) gives the type, the description (2) and engineering units (3) the description and unit,
        /// and an item that is archiving (5) is observable with an update interval not shorter than its minimum time
        /// interval (15). The historian status becomes the ServerStatus property.
        /// </summary>
        private ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint)
        {
            OpcClassicServer server = ParseServer(assetEndpoint);
            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { OpcHdaForm.Prefix, OpcHdaForm.BindingNamespace } }],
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
                        OpcUaType = OpcClassicServerStatus.MapToType(assetName, OpcClassicServerKind.Hda),
                        Forms = [new JObject { ["href"] = "./", ["op"] = OpcClassicOps.ReadProperty }]
                    }
                },
                Actions = new Dictionary<string, TDAction>()
            };

            try
            {
                Opc.Hda.Server client = OPCHDAAsset.CreateClient(server);
                try
                {
                    client.Connect();
                    List<string> items = new();
                    Opc.Hda.IBrowser browser = client.CreateBrowser([], out _);
                    try
                    {
                        Browse(browser, null, items, 0);
                    }
                    finally
                    {
                        (browser as IDisposable)?.Dispose();
                    }

                    foreach (string itemId in items)
                    {
                        AddItem(client, itemId, td);
                    }
                }
                finally
                {
                    OPCHDAAsset.Release(client);
                }
            }
            catch (Exception ex) when (ex is not ArgumentException)
            {
                Exception explained = OPCHDAAsset.Explain(ex, server);
                if (ReferenceEquals(explained, ex))
                {
                    throw;
                }

                throw explained;
            }

            return td;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(td);
            OPCHDAAsset asset = new(ParseServer(td.Base));
            await asset.ConnectAsync(OpcClassicUri.LocalHost, 0, cancellationToken).ConfigureAwait(false);
            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Checks a Form against the binding and creates its tag; the address of the tag is the resolved configuration
        /// as JSON. A Form that breaks a rule of the binding is rejected with an <see cref="ArgumentException"/>.
        /// </summary>
        public AssetTag CreateTag(ThingDescription td, object form, string assetId, byte unitId, string variableId, string mappedUAExpandedNodeId, string mappedUAFieldPath)
        {
            ArgumentNullException.ThrowIfNull(td);
            ArgumentNullException.ThrowIfNull(form);

            OpcClassicServer server = ParseServer(td.Base);
            OpcHdaForm hdaForm = ReadForm(form, variableId);
            Property property = FindProperty(td, variableId, hdaForm.Href);
            string problem = hdaForm.Resolve(server, property, out OpcHdaTagConfig config);
            if (problem != null)
            {
                throw new ArgumentException($"The OPC HDA Form {hdaForm.Href} of {variableId} is not valid: {problem}");
            }

            return new AssetTag
            {
                Name = variableId,
                Address = JsonConvert.SerializeObject(config),
                UnitID = unitId,
                Type = config.IsServer ? OpcClassicServerStatus.TypeName(OpcClassicServerKind.Hda) : (property?.Type.ToString() ?? "item"),
                PollingInterval = PollingInterval(config),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>Makes every property that reads the historian status a variable of the OPC HDA server status DataType.</summary>
        public void RegisterStructureTypes(ThingDescription td, UANodeManager nodeManager)
        {
            if (td?.Properties == null || nodeManager == null || string.IsNullOrEmpty(td.Name)
                || OpcClassicUri.TryParseServer(td.Base, BindingScheme, null, out OpcClassicServer server) != null)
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

                OpcClassicServerStatus.ApplyTo(property, td.Name, OpcClassicServerKind.Hda);
                if (!registered)
                {
                    OpcClassicServerStatus.Register(td.Name, OpcClassicServerKind.Hda, nodeManager);
                    registered = true;
                }
            }
        }

        /// <summary>The host polls an observed item at its update interval; other properties once a second.</summary>
        internal static int PollingInterval(OpcHdaTagConfig config)
        {
            ulong interval = config.Observe && config.UpdateInterval is ulong update && update > 0 ? update : DefaultUpdateInterval;
            return (int)Math.Min(interval, int.MaxValue);
        }

        /// <summary>
        /// Describes an item from the current values of its attributes. Returns the property, or null when its data
        /// type is not a data type of the binding.
        /// </summary>
        internal static Property DescribeItem(string itemId, IReadOnlyDictionary<int, object> attributes)
        {
            attributes ??= new Dictionary<int, object>();
            OpcDaDataType type = OpcDaTypes.R8;
            bool isArray = false;
            if (attributes.TryGetValue(OpcHdaMapping.AttributeDataType, out object dataType) && dataType != null)
            {
                int varType = Convert.ToInt32(dataType, CultureInfo.InvariantCulture);
                isArray = (varType & OpcDaTypes.VtArray) != 0;
                type = OpcDaTypes.FromVarType(varType & ~OpcDaTypes.VtArray);
                if (type == null)
                {
                    Log.Logger.Warning("OPC HDA item {ItemId} skipped: its data type {VarType} is not a data type of the OPC HDA binding.", itemId, varType);
                    return null;
                }
            }

            bool archiving = attributes.TryGetValue(OpcHdaMapping.AttributeArchiving, out object archive) && archive != null
                && Convert.ToBoolean(archive, CultureInfo.InvariantCulture);

            JObject form = new() { ["href"] = OpcClassicUri.EncodeItemHref(itemId) };
            if (archiving)
            {
                ulong interval = DefaultUpdateInterval;
                if (attributes.TryGetValue(OpcHdaMapping.AttributeMinTimeInterval, out object minimum) && minimum != null)
                {
                    // the minimum time interval is a CY of seconds
                    double milliseconds = Math.Ceiling(Convert.ToDouble(minimum, CultureInfo.InvariantCulture) * 1000);
                    if (milliseconds > interval)
                    {
                        interval = (ulong)Math.Min(milliseconds, uint.MaxValue);
                    }
                }

                form["op"] = new JArray(OpcClassicOps.ReadProperty, OpcClassicOps.ObserveProperty, OpcClassicOps.UnobserveProperty);
                form["opchdav:updateInterval"] = interval;
            }
            else
            {
                form["op"] = OpcClassicOps.ReadProperty;
            }

            return new Property
            {
                Type = isArray ? TypeEnum.Array : type.SchemaType,
                Items = isArray ? new ArrayItems { Type = type.SchemaType } : null,
                Description = Text(attributes, OpcHdaMapping.AttributeDescription),
                Unit = Text(attributes, OpcHdaMapping.AttributeEngineeringUnits),
                ReadOnly = true,
                Observable = archiving,
                OpcUaType = type == OpcDaTypes.UI8 ? Property.UInt64MapToType : null,
                Forms = [form]
            };
        }

        private static string Text(IReadOnlyDictionary<int, object> attributes, int id) =>
            attributes.TryGetValue(id, out object value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

        private static void Browse(Opc.Hda.IBrowser browser, Opc.ItemIdentifier parent, List<string> items, int depth)
        {
            if (depth > MaxBrowseDepth || items.Count >= MaxBrowseItems)
            {
                return;
            }

            Opc.Hda.BrowseElement[] elements;
            try
            {
                elements = browser.Browse(parent) ?? [];
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("Browsing OPC HDA branch {Branch} failed: {Message}", parent?.ItemName ?? "(root)", ex.Message);
                return;
            }

            foreach (Opc.Hda.BrowseElement element in elements)
            {
                if (element.IsItem && !string.IsNullOrEmpty(element.ItemName) && !items.Contains(element.ItemName))
                {
                    if (items.Count >= MaxBrowseItems)
                    {
                        Log.Logger.Warning("Browsing the OPC HDA server stopped after {Count} items.", MaxBrowseItems);
                        return;
                    }

                    items.Add(element.ItemName);
                }

                if (element.HasChildren)
                {
                    Browse(browser, element, items, depth + 1);
                }
            }
        }

        private static void AddItem(Opc.Hda.Server client, string itemId, ThingDescription td)
        {
            Dictionary<int, object> attributes;
            try
            {
                attributes = OPCHDAAsset.ReadCurrentAttributes(client, itemId, s_describingAttributes);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("Reading the attributes of OPC HDA item {ItemId} failed: {Message}", itemId, ex.Message);
                attributes = new Dictionary<int, object>();
            }

            Property property = DescribeItem(itemId, attributes);
            if (property != null && !td.Properties.TryAdd(itemId, property))
            {
                Log.Logger.Warning("OPC HDA item {ItemId} skipped: a property of that name exists.", itemId);
            }
        }

        private static bool AddressesServer(OpcClassicServer server, object form)
        {
            try
            {
                OpcHdaForm hdaForm = OpcClassicOps.ReadForm<OpcHdaForm>(form);
                return hdaForm?.Href != null && OpcClassicUri.TryResolveItem(server, hdaForm.Href, out string itemId) == null && itemId == null;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static OpcHdaForm ReadForm(object form, string name)
        {
            try
            {
                return OpcClassicOps.ReadForm<OpcHdaForm>(form) ?? throw new ArgumentException($"The OPC HDA Form of {name} is empty.");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"The OPC HDA Form of {name} is not valid: {ex.Message}", ex);
            }
        }

        private static OpcClassicServer ParseServer(string uri)
        {
            string problem = OpcClassicUri.TryParseServer(uri, BindingScheme, null, out OpcClassicServer server);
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
                return OpcClassicOps.ReadForm<OpcHdaForm>(form)?.Href;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
