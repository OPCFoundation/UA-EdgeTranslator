namespace Opc.Ua.Edge.Translator.Tests.TestDrivers
{
    using System;
    using System.Collections.Generic;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;

    /// <summary>
    /// Test-only IProtocolDriver implementation whose constructor always
    /// throws. Used by <c>DriverLoadContextExtraBranchesTests</c> to drive
    /// the catch branch in <c>DriverLoadContext.LoadProtocolDrivers</c>.
    /// </summary>
    public sealed class ThrowingProtocolDriver : IProtocolDriver
    {
        public ThrowingProtocolDriver()
        {
            throw new InvalidOperationException("ThrowingProtocolDriver always throws on construction.");
        }

        public string Scheme => "throwing";

        public string WoTBindingUri => "https://example/throwing";

        public System.Threading.Tasks.Task<IReadOnlyList<string>> DiscoverAsync(System.Threading.CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public System.Threading.Tasks.Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, System.Threading.CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public System.Threading.Tasks.Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, System.Threading.CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
            => throw new NotSupportedException();
    }
}
