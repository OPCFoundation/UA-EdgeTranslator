namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    public class OPCUAProtocolDriver: IProtocolDriver
    {
        public string Scheme => "opc.tcp";

        public string WoTBindingUri => "https://www.w3.org/2019/wot/opcua";

        /// <summary>The port of the OPC UA TCP protocol (IANA), used when an endpoint names none.</summary>
        public const int DefaultPort = 4840;

        private const string EndpointFormatMessage = "Expected OPC UA server address in the format opc.tcp://ipaddress[:port] (default port 4840)!";

        /// <summary>
        /// Splits an endpoint of the format <c>opc.tcp://{host}[:{port}][/]</c> into its host and port; without a
        /// port the port is <see cref="DefaultPort"/>. False for any other format, including endpoints with a path.
        /// </summary>
        public static bool TryParseEndpoint(string endpoint, out string host, out int port)
        {
            host = null;
            port = 0;

            string[] address = (endpoint ?? string.Empty).TrimEnd('/').Split([':', '/']);
            if ((address.Length < 4) || (address.Length > 5) || (address[0] != "opc.tcp")
                || (address[1].Length != 0) || (address[2].Length != 0) || string.IsNullOrEmpty(address[3]))
            {
                return false;
            }

            if (address.Length == 4)
            {
                port = DefaultPort;
            }
            else if (!int.TryParse(address[4], NumberStyles.None, CultureInfo.InvariantCulture, out port) || (port < 1) || (port > ushort.MaxValue))
            {
                port = 0;
                return false;
            }

            host = address[3];
            return true;
        }

        public async Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            List<string> discoveredServers = new();

            // connect to an OPC UA Global Discovery Server
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPC_UA_GDS_ENDPOINT_URL")))
            {
                var client = await DiscoveryClient.CreateAsync(
                    new Uri(Environment.GetEnvironmentVariable("OPC_UA_GDS_ENDPOINT_URL")), Program.Telemetry, ct: cancellationToken).ConfigureAwait(false);

                var servers = await client.FindServersAsync(default, cancellationToken).ConfigureAwait(false);
                foreach (var server in servers)
                {
                    Log.Logger.Information($"Server: {server.ApplicationName}");
                    foreach (var endpoint in server.DiscoveryUrls)
                    {
                        discoveredServers.Add(endpoint);
                    }
                }
            }

            return discoveredServers;
        }

        public async Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1"],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = assetEndpoint,
                Title = assetName,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            if (!TryParseEndpoint(assetEndpoint, out string host, out int port))
            {
                throw new Exception(EndpointFormatMessage);
            }

            OPCUAAsset asset = new();
            try
            {
                await asset.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);

                List<BrowsedNode> nodes = await asset.BrowseObjectsFolderAsync(cancellationToken).ConfigureAwait(false);
                foreach (BrowsedNode node in nodes)
                {
                    if (node.IsMethod)
                    {
                        if (string.IsNullOrEmpty(node.BrowsePath) || td.Actions.ContainsKey(node.BrowsePath))
                        {
                            continue;
                        }

                        // An action names both its method and the object it is called on, so
                        // it can be invoked without browsing the server again.
                        UAForm actionForm = new()
                        {
                            Href = node.ExpandedNodeId,
                            ObjectId = node.ObjectExpandedNodeId,
                            Op = [Op.Invokeaction]
                        };

                        td.Actions.Add(node.BrowsePath, new TDAction()
                        {
                            Input = node.InputArguments == null ? null : new TDArguments() { Type = TypeEnum.Object, Properties = node.InputArguments },
                            Output = node.OutputArguments == null ? null : new TDArguments() { Type = TypeEnum.Object, Properties = node.OutputArguments },
                            Forms = [actionForm]
                        });
                        continue;
                    }

                    if (string.IsNullOrEmpty(node.BrowsePath) || td.Properties.ContainsKey(node.BrowsePath))
                    {
                        continue;
                    }

                    td.Properties.Add(node.BrowsePath, CreateProperty(node));
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Failed to browse OPC UA server {Endpoint}", assetEndpoint);
            }
            finally
            {
                await asset.DisconnectAsync().ConfigureAwait(false);
            }

            return td;
        }

        /// <summary>The property of the Thing Description for a variable found while browsing.</summary>
        public static Property CreateProperty(BrowsedNode node)
        {
            // A structure keeps its fields together: its form describes the layout and its value is an object.
            UAForm form = new()
            {
                Href = node.ExpandedNodeId,
                Op = node.ReadOnly
                    ? [Op.Readproperty, Op.Observeproperty]
                    : [Op.Readproperty, Op.Observeproperty, Op.Writeproperty],
                Type = (node.StructureDefinition == null) ? node.XsdType : null,
                PollingTime = 1000,
                StructureDefinition = node.StructureDefinition
            };

            return new Property()
            {
                Type = node.WoTType,
                ReadOnly = node.ReadOnly,
                Observable = true,
                OpcUaType = (node.XsdType == TypeString.UnsignedLong) ? Property.UInt64MapToType : null,
                Items = (node.ItemsType is TypeEnum itemsType) ? new ArrayItems() { Type = itemsType } : null,
                MaxItems = node.MaxItems,
                Forms = [form]
            };
        }

        /// <summary>Reports the manufacturer, product name and software version in the BuildInfo of the server.</summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            if (!TryParseEndpoint(assetEndpoint, out string host, out int port))
            {
                throw new ArgumentException(EndpointFormatMessage, nameof(assetEndpoint));
            }

            OPCUAAsset asset = new() { LoadComplexTypes = false };
            try
            {
                await asset.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
                return await asset.ReadBuildInfoAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await asset.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = 1; // not used for OPC UA

            if (!TryParseEndpoint(td.Base, out string host, out int port))
            {
                throw new Exception(EndpointFormatMessage);
            }

            // check if we can reach the OPC UA asset
            OPCUAAsset asset = new() { ThingDescription = td };
            await asset.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);

            return new AssetConnection(asset, unitId);
        }

        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
        {
            GenericForm opcuaForm = JsonConvert.DeserializeObject<GenericForm>(form.ToString());

            return new AssetTag()
            {
                Name = variableId,
                Address = opcuaForm.Href,
                UnitID = unitId,
                Type = (UAStructureDefinition.FromForm(form) != null) ? OPCUAAsset.StructureTagType : opcuaForm.Type.ToString(),
                PollingInterval = (int)opcuaForm.PollingTime,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>
        /// Creates the OPC UA DataTypes of the structures (uav:structureDefinition) the property forms describe in
        /// the namespace of the asset, nested ones first, and maps each structure property without a
        /// <c>uav:mapToType</c> onto its DataType. A DateTime field is a String in the translator and an enumeration
        /// an Int32. A definition that is invalid, or whose type name has another layout elsewhere in the Thing
        /// Description, is logged and skipped.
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

            Dictionary<string, UAStructureDefinition> layouts = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value?.Forms ?? [])
                {
                    UAStructureDefinition definition = UAStructureDefinition.FromForm(form);
                    if (definition == null)
                    {
                        continue;
                    }

                    string problem = definition.Validate();
                    UAStructureDefinition conflict = (problem == null)
                        ? definition.SelfAndNested().FirstOrDefault(d => layouts.TryGetValue(d.TypeName, out UAStructureDefinition known) && !known.SameLayout(d))
                        : null;
                    if (conflict != null)
                    {
                        problem = $"The structure {conflict.TypeName} is defined with different layouts in this Thing Description; one type name has one layout.";
                    }

                    if (problem != null)
                    {
                        Log.Logger.Error("The structure definition of the OPC UA property {Property} is not registered: {Problem}", property.Key, problem);
                        continue;
                    }

                    foreach (UAStructureDefinition structure in definition.SelfAndNested())
                    {
                        if (layouts.TryAdd(structure.TypeName, structure))
                        {
                            StructureDataTypes.Register(nodeManager, (ushort)namespaceIndex, structure.TypeName, FieldsOf(structure, (ushort)namespaceIndex));
                        }
                    }

                    if (string.IsNullOrEmpty(property.Value.OpcUaType))
                    {
                        property.Value.OpcUaType = StructureDataTypes.MapToType(td.Name, definition.TypeName);
                    }
                }
            }
        }

        private static List<StructureField> FieldsOf(UAStructureDefinition definition, ushort namespaceIndex)
        {
            List<StructureField> fields = new();
            foreach (UAFieldDefinition field in definition.Fields)
            {
                fields.Add(new StructureField()
                {
                    Name = field.Name,
                    Description = new LocalizedText("en", field.Description ?? string.Empty),
                    DataType = (field.StructureDefinition != null) ? StructureDataTypes.DataTypeId(field.StructureDefinition.TypeName, namespaceIndex) : LocalDataTypeOf(field.DataType),
                    ValueRank = field.ValueRank,
                    IsOptional = false
                });
            }

            return fields;
        }

        /// <summary>The DataType of a field in the translator, which encodes a DateTime as its ISO 8601 text and an enumeration as its value.</summary>
        private static NodeId LocalDataTypeOf(string dataType)
        {
            return dataType switch
            {
                "Boolean" => DataTypeIds.Boolean,
                "SByte" => DataTypeIds.SByte,
                "Byte" => DataTypeIds.Byte,
                "Int16" => DataTypeIds.Int16,
                "UInt16" => DataTypeIds.UInt16,
                "Int32" or "Enumeration" => DataTypeIds.Int32,
                "UInt32" => DataTypeIds.UInt32,
                "Int64" => DataTypeIds.Int64,
                "UInt64" => DataTypeIds.UInt64,
                "Float" => DataTypeIds.Float,
                "Double" => DataTypeIds.Double,
                _ => DataTypeIds.String
            };
        }
    }
}
