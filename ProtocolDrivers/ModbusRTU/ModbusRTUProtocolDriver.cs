namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public class ModbusRTUProtocolDriver: IProtocolDriver
    {
        public string Scheme => "modbus+rtu";

        public string WoTBindingUri => "https://www.w3.org/2019/wot/modbus";

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // ModbusRTU does not support discovery
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        /// <summary>Modbus has no way to list the registers of a device, so its Thing Description must be provided.</summary>
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            return Task.FromException<ThingDescription>(new NotImplementedException("Modbus RTU devices cannot be browsed for their registers, so a WoT Thing Description must be provided for them."));
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = ParseUnitId(td.Base);

            ModbusRTUAsset asset = new();

            // check if we can reach the Modbus RTU asset
            await asset.ConnectAsync(td.Base, 0).ConfigureAwait(false);

            // Register any WoT actions so that invoking them issues a Modbus write.
            asset.SetActionTags(BuildActionTags(td, unitId));

            return new AssetConnection(asset, unitId);
        }

        /// <summary>Reads the vendor name, model and revision of the device with Read Device Identification (function code 43 / 14).</summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            byte unitId = ParseUnitId(assetEndpoint);

            ModbusRTUAsset asset = new();
            await using (asset.ConfigureAwait(false))
            {
                await asset.ConnectAsync(assetEndpoint, 0, cancellationToken).ConfigureAwait(false);
                return await asset.ReadDeviceIdentificationAsync(unitId, cancellationToken).ConfigureAwait(false);
            }
        }

        private static byte ParseUnitId(string baseAddress)
        {
            // The WoT Modbus binding ends the base with "/" so that relative hrefs resolve to an address after the unit ID.
            if ((baseAddress != null) && baseAddress.EndsWith('/'))
            {
                baseAddress = baseAddress[..^1];
            }

            string[] address = baseAddress?.Split([':', '/']) ?? [];
            if ((address.Length != 9) || (address[0] != "modbus+rtu"))
            {
                throw new Exception("Expected Modbus RTU server address in the format modbus+rtu://comPort/baudRate/dataBits/parity/stopBits/unitId/, e.g. modbus+rtu://ttyUSB1/9600/8/E/1/1/");
            }

            // modbus+rtu://comPort/baudRate/dataBits/parity/stopBits/unitId splits into
            // [scheme, "", "", comPort, baudRate, dataBits, parity, stopBits, unitId].
            return byte.Parse(address[8]);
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
                Type = modbusForm.StructureDefinition?.TypeName ?? modbusForm.ModbusType.ToString(),
                PollingInterval = (int)modbusForm.PollingTime,
                Entity = modbusForm.ModbusEntity.ToString(),
                IsBigEndian = modbusForm.MostSignificantByte ?? true,
                SwapPerWord = ModbusValueCodec.SwapsWords(modbusForm.MostSignificantByte ?? true, modbusForm.MostSignificantWord),
                Multiplier = modbusForm.Multiplier ?? 1.0f,
                IsReadOnly = ModbusValueCodec.ReadsOnly(modbusForm.Op),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath,
                ElementCount = modbusForm.ElementCount,
                Structure = modbusForm.StructureDefinition
            };

            if (modbusForm.Multiplier == 0.0f)
            {
                throw new ArgumentException($"modv:multiplier of tag '{variableId}' must not be zero.");
            }

            ModbusValueCodec.ValidateQuantity(tag);

            return tag;
        }

        /// <summary>Creates the OPC UA DataTypes of the structures (modv:structureDefinition) the forms define.</summary>
        public void RegisterStructureTypes(ThingDescription td, UANodeManager nodeManager)
        {
            ModbusStructureTypes.RegisterFromThingDescription(td, nodeManager);
        }
    }
}
