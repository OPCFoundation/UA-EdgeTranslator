namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public class ModbusTCPProtocolDriver : IProtocolDriver
    {
        public string Scheme => "modbus+tcp";

        public string WoTBindingUri => "https://www.w3.org/2019/wot/modbus";

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // ModbusTCP does not support discovery
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        /// <summary>Modbus has no way to list the registers of a device, so its Thing Description must be provided.</summary>
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            return Task.FromException<ThingDescription>(new NotImplementedException("Modbus TCP devices cannot be browsed for their registers, so a WoT Thing Description must be provided for them."));
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            string[] address = td.Base.Split([':', '/']);
            if ((address.Length != 6) || (address[0] != "modbus+tcp"))
            {
                throw new Exception("Expected Modbus server address in the format modbus+tcp://ipaddress:port/unitID!");
            }

            byte unitId = byte.Parse(address[5]);

            ModbusTCPAsset asset = new();

            // check if we can reach the Modbus asset
            await asset.ConnectAsync(address[3], int.Parse(address[4]), cancellationToken).ConfigureAwait(false);

            // Register any WoT actions so that invoking them issues a Modbus write.
            asset.SetActionTags(BuildActionTags(td, unitId));

            return new AssetConnection(asset, unitId);
        }

        private Dictionary<string, AssetTag> BuildActionTags(ThingDescription td, byte unitId)
        {
            Dictionary<string, AssetTag> actionTags = new();

            if (td.Actions != null)
            {
                foreach (KeyValuePair<string, TDAction> action in td.Actions)
                {
                    if ((action.Value.Forms != null) && (action.Value.Forms.Length > 0) && (action.Value.Forms[0] != null))
                    {
                        actionTags[action.Key] = CreateTag(td, action.Value.Forms[0], td.Name, unitId, action.Key, null, null);
                    }
                }
            }

            return actionTags;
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
            ModbusForm modbusForm = JsonConvert.DeserializeObject<ModbusForm>(form.ToString());

            AssetTag tag = new()
            {
                Name = variableId,
                Address = modbusForm.Href,
                UnitID = unitId,
                Type = modbusForm.ModbusType.ToString(),
                PollingInterval = (int)modbusForm.PollingTime,
                Entity = modbusForm.ModbusEntity.ToString(),
                IsBigEndian = modbusForm.MostSignificantByte,
                SwapPerWord = ModbusValueCodec.SwapsWords(modbusForm.MostSignificantByte, modbusForm.MostSignificantWord),
                Multiplier = modbusForm.Multiplier == null ? 1.0f : (float)modbusForm.Multiplier,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };

            ModbusValueCodec.ValidateQuantity(tag);

            return tag;
        }
    }
}
