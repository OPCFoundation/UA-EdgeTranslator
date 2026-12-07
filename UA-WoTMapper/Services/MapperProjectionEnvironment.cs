using Opc.Ua.Edge.Translator;
using Opc.Ua.Edge.Translator.Suggestions;
using WotOpcUaMapper.UAClientLib;

namespace WotOpcUaMapper.Services
{
    /// <summary>
    /// The mapper as an <see cref="IProjectionEnvironment"/> for the projection suggestions shared
    /// with UA Edge Translator: types come from the nodesets loaded into the mapper's OPC UA
    /// server, companion models from the picked NodeSet2 files and the UA Cloud Library, and a
    /// suggested model is loaded next to the ones already loaded.
    /// </summary>
    public sealed class MapperProjectionEnvironment : IProjectionEnvironment
    {
        private const string CoreNamespace = "http://opcfoundation.org/UA/";

        private readonly UAClient _client;
        private readonly CloudLibraryClient _cloudLibrary;
        private readonly LocalNodesetFiles _localNodesets;
        private readonly Dictionary<string, string> _downloaded = new(StringComparer.Ordinal);
        private List<CloudLibNodeset>? _cloudNodesets;
        private IReadOnlyList<MappableType>? _types;
        private int _typesFrom = -1;

        public MapperProjectionEnvironment(UAClient client, CloudLibraryClient cloudLibrary, LocalNodesetFiles localNodesets)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _cloudLibrary = cloudLibrary ?? throw new ArgumentNullException(nameof(cloudLibrary));
            _localNodesets = localNodesets ?? throw new ArgumentNullException(nameof(localNodesets));
        }

        public string ModelSources => "the picked NodeSet2 files and the UA Cloud Library";

        public string NoModelsHint => _cloudLibrary.HasCredentials
            ? $"the UA Cloud Library at {_cloudLibrary.Url} listed no models (it could not be reached or rejected the credentials; see the mapper's log), so open the companion NodeSet2 files with \"Open NodeSet2 XML\""
            : "open the companion NodeSet2 files with \"Open NodeSet2 XML\", or enter UA Cloud Library credentials on the Settings page (or set CLOUDLIB_USERNAME and CLOUDLIB_PASSWORD for the mapper) so they are downloaded automatically";

        public Task<IReadOnlyList<MappableType>> GetLoadedTypesAsync(CancellationToken cancellationToken)
        {
            // Every nodeset loaded into the mapper is a companion model; read again once more are loaded.
            IReadOnlyCollection<string> nodesets = _client.LoadedNodesets.Values.ToList();
            if (_types is null || _typesFrom != nodesets.Count)
            {
                _types = nodesets.SelectMany(NodeSetTypeReader.Read).ToList();
                _typesFrom = nodesets.Count;
            }

            return Task.FromResult(_types);
        }

        public IReadOnlyCollection<string> GetLoadedNamespaces()
            => _client.LoadedNamespaces.Keys.Append(CoreNamespace).Distinct(StringComparer.Ordinal).ToList();

        public async Task<IReadOnlyList<string>> GetAvailableModelsAsync(CancellationToken cancellationToken)
        {
            List<CloudLibNodeset> cloudNodesets = await GetCloudNodesetsAsync().ConfigureAwait(false);
            return _localNodesets.Models
                .Concat(cloudNodesets.Select(n => n.NamespaceUri))
                .Where(uri => !string.IsNullOrEmpty(uri))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        public Task<IReadOnlyList<CloudLibraryModelInfo>> FindModelsAsync(IReadOnlyCollection<string> keywords, CancellationToken cancellationToken)
            => _cloudLibrary.FindModelsAsync(keywords, cancellationToken);

        public async Task<string?> GetModelNodeSetAsync(string namespaceUri, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(namespaceUri))
            {
                return null;
            }

            if (_client.LoadedNodesets.TryGetValue(namespaceUri, out string? loaded))
            {
                return loaded;
            }

            string? local = _localNodesets.FindXml(namespaceUri);
            if (local != null)
            {
                return local;
            }

            if (_downloaded.TryGetValue(namespaceUri, out string? downloaded))
            {
                return downloaded;
            }

            List<CloudLibNodeset> cloudNodesets = await GetCloudNodesetsAsync().ConfigureAwait(false);
            CloudLibNodeset? latest = cloudNodesets
                .Where(n => SameNamespace(n.NamespaceUri, namespaceUri))
                .OrderByDescending(n => ParseVersion(n.Version))
                .FirstOrDefault();
            if (latest is null)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            string? xml = await _cloudLibrary.DownloadNodesetXmlAsync(latest.Identifier).ConfigureAwait(false);
            if (string.IsNullOrEmpty(xml))
            {
                return null;
            }

            _downloaded[namespaceUri] = xml;
            return xml;
        }

        public async Task<bool> LoadModelAsync(string namespaceUri, CancellationToken cancellationToken)
        {
            if (IsLoaded(namespaceUri))
            {
                return true;
            }

            string? xml = await GetModelNodeSetAsync(namespaceUri, cancellationToken).ConfigureAwait(false);
            if (xml is null)
            {
                return false;
            }

            await _client.AddNodesetAsync(xml, uri => GetModelNodeSetAsync(uri, cancellationToken)).ConfigureAwait(false);
            return IsLoaded(namespaceUri);
        }

        private bool IsLoaded(string namespaceUri)
            => _client.LoadedNamespaces.Keys.Any(uri => SameNamespace(uri, namespaceUri));

        private async Task<List<CloudLibNodeset>> GetCloudNodesetsAsync()
        {
            if (_cloudNodesets is null && _cloudLibrary.HasCredentials)
            {
                List<CloudLibNodeset> nodesets = await _cloudLibrary.GetNamespaceIdentifiersAsync().ConfigureAwait(false);

                // An empty list is not kept, so a Cloud Library that comes up later is seen.
                if (nodesets.Count > 0)
                {
                    _cloudNodesets = nodesets;
                }

                return nodesets;
            }

            return _cloudNodesets ?? new List<CloudLibNodeset>();
        }

        private static bool SameNamespace(string a, string b)
            => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        private static Version ParseVersion(string? version)
            => Version.TryParse(version?.Trim().TrimStart('v', 'V'), out Version? parsed) ? parsed : new Version(0, 0);
    }
}
