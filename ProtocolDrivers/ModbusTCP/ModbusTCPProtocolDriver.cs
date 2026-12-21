namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Net.Sockets;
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
            (string host, int port, byte unitId) = ParseBase(td.Base);

            ModbusTCPAsset asset = new();

            // check if we can reach the Modbus asset
            await asset.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);

            // Register any WoT actions so that invoking them issues a Modbus write.
            asset.SetActionTags(BuildActionTags(td, unitId));

            return new AssetConnection(asset, unitId);
        }

        /// <summary>Reads the vendor name, model and revision of the device with Read Device Identification (function code 43 / 14).</summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            (string host, int port, byte unitId) = ParseBase(assetEndpoint);

            using TcpClient client = new() { NoDelay = true };
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            using NetworkStream stream = client.GetStream();

            ushort transactionId = 0;
            return await ModbusDeviceIdentification.ReadAsync(
                (pdu, token) => ModbusDeviceIdentification.TransactTcpAsync(stream, ++transactionId, unitId, pdu, token),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The Modbus TCP port used when the base URI has none.</summary>
        public const int DefaultPort = 502;

        /// <summary>The unit ID used when the base URI has none.</summary>
        public const byte DefaultUnitId = 1;

        /// <summary>
        /// Parses a base URI of the format <c>modbus+tcp://host[:port][/unitID]</c>, where
        /// the port defaults to <see cref="DefaultPort"/> and the unit ID to <see cref="DefaultUnitId"/>.
        /// </summary>
        public static (string Host, int Port, byte UnitId) ParseBase(string baseUri)
        {
            const string expected = "Expected Modbus server address in the format modbus+tcp://host[:port][/unitID] (port defaults to 502, unit ID to 1)!";

            if (!Uri.TryCreate(baseUri?.Trim(), UriKind.Absolute, out Uri uri)
                || !string.Equals(uri.Scheme, "modbus+tcp", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(uri.DnsSafeHost)
                || (uri.Port == 0)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new ArgumentException(expected);
            }

            int port = uri.Port > 0 ? uri.Port : DefaultPort;

            string path = uri.AbsolutePath.Trim('/');
            byte unitId = DefaultUnitId;
            if ((path.Length > 0) && !byte.TryParse(path, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out unitId))
            {
                throw new ArgumentException(expected);
            }

            return (uri.DnsSafeHost, port, unitId);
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
