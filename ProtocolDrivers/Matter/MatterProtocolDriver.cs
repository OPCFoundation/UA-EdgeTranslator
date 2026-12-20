namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Linq;

    public class MatterProtocolDriver: IProtocolDriver
    {
        public string Scheme => "matter";

        public string WoTBindingUri => MatterProtocolBinding.BindingNamespace;

        private readonly MatterControllerAsset _matterController = new();

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<string>>(_matterController._fabric.Nodes.Select(n => n.Key.ToString()).ToList());
        }

        /// <summary>The driver does not read the clusters of a device, so its Thing Description must be provided.</summary>
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            return Task.FromException<ThingDescription>(new NotImplementedException("Matter devices cannot be browsed for their clusters yet, so a WoT Thing Description must be provided for them."));
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = 1;

            if (MatterProtocolBinding.TryParseNodeUri(td.Base, out ulong compressedFabricId, out ulong nodeId))
            {
                // a node of our fabric, addressed by its operational instance name
                await _matterController.ConnectAsync(td.Base, 0, cancellationToken).ConfigureAwait(false);
                if (td.Name != null)
                {
                    _matterController.RegisterThing(td.Name, MatterProtocolBinding.FormatInstanceName(compressedFabricId, nodeId));
                }

                return new AssetConnection(_matterController, unitId);
            }

            string[] address = td.Base?.Split(['/']) ?? [];
            if ((address.Length != 5) || (address[0] != "matter:"))
            {
                throw new Exception("Expected a Matter node URI in the format matter://{CompressedFabricId}-{NodeId}/ or a Matter device address in the format matter://DeviceName/ThreadNetworkDataset/MatterDeviceCommissioningQRCode!");
            }

            // check if we can reach the Matter asset
            await _matterController.ConnectAsync(td.Base, 0, cancellationToken).ConfigureAwait(false);

            return new AssetConnection(_matterController, unitId);
        }

        /// <summary>
        /// Reads the vendor name, product name and software version from the Basic Information cluster of a node that
        /// is commissioned into the controller's fabric; returns null for a device that is not commissioned yet.
        /// </summary>
        public Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            string identity = NodeIdentity(assetEndpoint);
            if (identity == null)
            {
                return Task.FromException<AssetIdentity>(new ArgumentException("Expected a Matter node URI in the format matter://{CompressedFabricId}-{NodeId}/ or a Matter device address in the format matter://DeviceName/ThreadNetworkDataset/MatterDeviceCommissioningQRCode!"));
            }

            // the Matter controller's requests are synchronous
            return Task.Run(() => _matterController.ReadIdentity(identity), cancellationToken);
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
            JObject formObject = JObject.Parse(form.ToString());
            MatterAssetTag tag;

            if (MatterProtocolBinding.TryParseElementPath((string)formObject["href"], out MatterElementPath path))
            {
                if (path.Kind != MatterElementKind.Attribute)
                {
                    throw new ArgumentException($"The Form of property '{variableId}' must address an attribute, but '{formObject["href"]}' addresses {path.Kind.ToString().ToLowerInvariant()}s.");
                }

                tag = MatterProtocolBinding.CreateTag(formObject, path);
                tag.Entity = NodeIdentity(td?.Base);
            }
            else
            {
                // the cluster is named by the variable, see MatterControllerAsset.ReadCore
                GenericForm matterForm = formObject.ToObject<GenericForm>();
                tag = new MatterAssetTag()
                {
                    Address = matterForm.Href,
                    Type = matterForm.Type.ToString(),
                    MatterType = (formObject["type"] != null) ? MatterProtocolBinding.FromLegacyType(matterForm.Type) : null,
                    PollingInterval = (int)matterForm.PollingTime,
                };
            }

            tag.Name = variableId;
            tag.UnitID = unitId;
            tag.MappedUAExpandedNodeID = mappedUAExpandedNodeId;
            tag.MappedUAFieldPath = mappedUAFieldPath;

            return tag;
        }

        /// <summary>
        /// The node that a Thing Description describes: the operational instance name of a node URI,
        /// or the device name of the commissioning address.
        /// </summary>
        private static string NodeIdentity(string baseUri)
        {
            if (MatterProtocolBinding.TryParseNodeUri(baseUri, out ulong compressedFabricId, out ulong nodeId))
            {
                return MatterProtocolBinding.FormatInstanceName(compressedFabricId, nodeId);
            }

            string[] address = baseUri?.Split(['/']) ?? [];
            return ((address.Length == 5) && (address[0] == "matter:")) ? address[2] : null;
        }
    }
}
