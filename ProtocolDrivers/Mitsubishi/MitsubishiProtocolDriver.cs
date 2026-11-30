namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public class MitsubishiProtocolDriver: IProtocolDriver
    {
        public string Scheme => "mcp";

        public string WoTBindingUri => "https://www.w3.org/2019/wot/mcp";

        public IEnumerable<string> Discover()
        {
            // MCP does not support discovery
            return new List<string>();
        }

        public ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint)
        {
            return new ThingDescription()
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
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = 1;
            unitId = 1; // Mitsubishi PLCs do not use unit IDs

            string[] address = td.Base.Split([':', '/']);
            if ((address.Length != 5) || (address[0] != "mcp"))
            {
                throw new Exception("Expected Mitsubishi PLC address in the format mcp://ipaddress:port!");
            }

            // check if we can reach the Mitsubishi asset
            MitsubishiAsset asset = new();
            await asset.ConnectAsync(address[3], int.Parse(address[4])).ConfigureAwait(false);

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
            GenericForm mitsubishiForm = JsonConvert.DeserializeObject<GenericForm>(form.ToString());

            AssetTag tag = new AssetTag()
            {
                Name = variableId,
                Address = mitsubishiForm.Href,
                UnitID = unitId,
                Type = mitsubishiForm.Type.ToString(),
                PollingInterval = (int)mitsubishiForm.PollingTime,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };

            // reject unknown devices and sizes when the TD is loaded instead of sending them to the PLC
            McAddress address = McAddress.Parse(mitsubishiForm.Href);
            MitsubishiAsset.GetByteCount(tag, address);

            return tag;
        }
    }
}
