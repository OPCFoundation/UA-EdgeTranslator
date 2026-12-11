namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public class HTTPClientProtocolDriver : IProtocolDriver
    {
        public string Scheme => "http";

        public string WoTBindingUri => "https://www.w3.org/2011/http";

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // HTTP REST endpoints do not support discovery
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        /// <summary>A REST API cannot be listed generically, so its Thing Description must be provided.</summary>
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            return Task.FromException<ThingDescription>(new NotImplementedException("HTTP endpoints cannot be browsed for their resources, so a WoT Thing Description must be provided for them."));
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = 1;

            Uri uri;
            try
            {
                uri = new Uri(td.Base);
            }
            catch (Exception)
            {
                throw new Exception("Expected HTTP endpoint address in the format http://host:port/path!");
            }

            if (uri.Scheme != "http" && uri.Scheme != "https")
            {
                throw new Exception("Expected HTTP or HTTPS scheme in the endpoint address!");
            }

            HTTPClientAsset asset = new();
            await asset.ConnectAsync(uri.GetLeftPart(UriPartial.Authority), 0, cancellationToken).ConfigureAwait(false);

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
            GenericForm httpForm = JsonConvert.DeserializeObject<GenericForm>(form.ToString());

            return new AssetTag()
            {
                Name = variableId,
                Address = httpForm.Href,
                UnitID = unitId,
                Type = httpForm.Type.ToString(),
                PollingInterval = (int)httpForm.PollingTime,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }
    }
}
