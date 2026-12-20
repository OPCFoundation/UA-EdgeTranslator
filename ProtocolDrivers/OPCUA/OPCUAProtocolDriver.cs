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
    using System.Threading;
    using System.Threading.Tasks;

    public class OPCUAProtocolDriver: IProtocolDriver
    {
        public string Scheme => "opc.tcp";

        public string WoTBindingUri => "https://www.w3.org/2019/wot/opcua";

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

            string[] address = assetEndpoint.Split([':', '/']);
            if ((address.Length != 5) || (address[0] != "opc.tcp"))
            {
                throw new Exception("Expected OPC UA server address in the format opc.tcp://ipaddress:port!");
            }

            OPCUAAsset asset = new();
            try
            {
                await asset.ConnectAsync(address[3], int.Parse(address[4])).ConfigureAwait(false);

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

                    UAForm form = new()
                    {
                        Href = node.ExpandedNodeId,
                        Op = node.ReadOnly
                            ? [Op.Readproperty, Op.Observeproperty]
                            : [Op.Readproperty, Op.Observeproperty, Op.Writeproperty],
                        Type = node.XsdType,
                        PollingTime = 1000
                    };

                    Property property = new()
                    {
                        Type = node.WoTType,
                        ReadOnly = node.ReadOnly,
                        Observable = true,
                        Forms = [form]
                    };

                    td.Properties.Add(node.BrowsePath, property);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, $"Failed to browse OPC UA server {assetEndpoint}");
            }
            finally
            {
                await asset.DisconnectAsync().ConfigureAwait(false);
            }

            return td;
        }

        /// <summary>Reports the manufacturer, product name and software version in the BuildInfo of the server.</summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            string[] address = assetEndpoint.Split([':', '/']);
            if ((address.Length != 5) || (address[0] != "opc.tcp") || !int.TryParse(address[4], NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            {
                throw new ArgumentException("Expected OPC UA server address in the format opc.tcp://ipaddress:port!", nameof(assetEndpoint));
            }

            OPCUAAsset asset = new() { LoadComplexTypes = false };
            try
            {
                await asset.ConnectAsync(address[3], port, cancellationToken).ConfigureAwait(false);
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

            string[] address = td.Base.Split([':', '/']);
            if ((address.Length != 5) || (address[0] != "opc.tcp"))
            {
                throw new Exception("Expected OPC UA server address in the format opc.tcp://ipaddress:port!");
            }

            // check if we can reach the OPC UA asset
            OPCUAAsset asset = new() { ThingDescription = td };
            await asset.ConnectAsync(address[3], int.Parse(address[4]), cancellationToken).ConfigureAwait(false);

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
                Type = opcuaForm.Type.ToString(),
                PollingInterval = (int)opcuaForm.PollingTime,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }
    }
}
