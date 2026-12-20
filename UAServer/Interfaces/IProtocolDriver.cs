namespace Opc.Ua.Edge.Translator.Interfaces
{
    using Opc.Ua.Edge.Translator.Models;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public interface IProtocolDriver
    {
        public string Scheme { get; } // e.g. "modbus+tcp", etc.

        public string WoTBindingUri { get; }

        /// <summary>
        /// Returns the endpoints of the assets this driver finds on the network.
        /// </summary>
        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Browses the asset at <paramref name="assetEndpoint"/> and generates its Thing Description.
        /// Drivers whose protocol cannot list the data points of an asset throw
        /// <see cref="System.NotImplementedException"/>; CreateAssetForEndpoint then returns
        /// BadNotImplemented, and the dashboard offers to generate the Thing Description with
        /// GitHub Copilot from the asset's make and model instead.
        /// </summary>
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default);

        /// <summary>
        /// Creates the asset for the given Thing Description and connects it.
        /// </summary>
        /// <returns>The connected asset together with its protocol unit id.</returns>
        public Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default);

        /// <summary>
        /// Asks the asset at <paramref name="assetEndpoint"/> for its manufacturer, model and firmware or software
        /// version, e.g. with Modbus Read Device Identification. The dashboard uses the answer to prefill the
        /// Generate Thing Description dialog. Returns null when the protocol has no such query or the asset
        /// reports nothing, and throws when the asset cannot be reached. The default implementation returns null.
        /// </summary>
        public Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<AssetIdentity>(null);
        }

        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath);

        /// <summary>
        /// Called after namespace setup but before property/variable creation.
        /// Allows protocol drivers to register custom OPC UA DataType nodes
        /// (e.g. StructureTypes for PLCs with UDTs) into the address space
        /// so that uav:mapToType references resolve during AddNodeForWoTForm().
        /// </summary>
        public void RegisterStructureTypes(ThingDescription td, UANodeManager nodeManager)
        {
            // Default implementation does nothing
        }
    }
}
