namespace Opc.Ua.Edge.Translator.Tests.TestDrivers
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;

    /// <summary>
    /// Test-only driver for assets that cannot be browsed, like Modbus: browsing throws
    /// <see cref="NotImplementedException"/>, while onboarding from a Thing Description
    /// works in memory through <see cref="MockAsset"/> and the mock driver's forms.
    /// </summary>
    public sealed class NoBrowseProtocolDriver : IProtocolDriver
    {
        public const string NoBrowseScheme = "nobrowse";

        public const string Reason = "Nobrowse devices cannot be browsed, so a WoT Thing Description must be provided for them.";

        private readonly MockProtocolDriver _forms = new();

        public string Scheme => NoBrowseScheme;

        public string WoTBindingUri => "https://opcfoundation.org/UA-EdgeTranslator/nobrowse";

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
            => Task.FromException<ThingDescription>(new NotImplementedException(Reason));

        /// <summary>Answers <see cref="GetAssetIdentityAsync"/>; when null, the asset reports nothing.</summary>
        public Func<string, CancellationToken, Task<AssetIdentity>> Identity { get; init; }

        public Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
            => Identity?.Invoke(assetEndpoint, cancellationToken) ?? Task.FromResult<AssetIdentity>(null);

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(td);
            Uri uri = new(td.Base);
            MockAsset asset = new();
            await asset.ConnectAsync(uri.Host, uri.Port, cancellationToken).ConfigureAwait(false);
            return new AssetConnection(asset, 1);
        }

        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
            => _forms.CreateTag(td, form, assetId, unitId, variableId, mappedUAExpandedNodeId, mappedUAFieldPath);
    }
}
