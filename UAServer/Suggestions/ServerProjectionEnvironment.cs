namespace Opc.Ua.Edge.Translator.Suggestions
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.WotCon;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The running translator as an <see cref="IProjectionEnvironment"/>: types come from the
    /// live address space, companion models from the nodesets folder and the UA Cloud Library
    /// and are loaded the way the OPC UA Mappings page loads them, by the WoT Connectivity
    /// registry when it is enabled and by the node manager otherwise.
    /// </summary>
    public sealed class ServerProjectionEnvironment : IProjectionEnvironment
    {
        private readonly AddressSpaceService _addressSpace;
        private IReadOnlyList<string> _availableModels;

        public ServerProjectionEnvironment(AddressSpaceService addressSpace)
        {
            _addressSpace = addressSpace ?? throw new ArgumentNullException(nameof(addressSpace));
        }

        public async Task<IReadOnlyList<MappableType>> GetLoadedTypesAsync(CancellationToken cancellationToken)
        {
            // Only companion models are projection targets, not the types the translator
            // generates for its own assets; without a model list every namespace is.
            IReadOnlyList<string> models = await GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
            HashSet<string> companionModels = new(models, StringComparer.Ordinal);
            Func<string, bool> include = companionModels.Count == 0 ? null : companionModels.Contains;

            return await _addressSpace.GetMappableTypesAsync(include, cancellationToken).ConfigureAwait(false);
        }

        public IReadOnlyCollection<string> GetLoadedNamespaces()
            => _addressSpace.GetNamespaces().Select(n => n.Uri).ToList();

        public async Task<IReadOnlyList<string>> GetAvailableModelsAsync(CancellationToken cancellationToken)
        {
            if (_availableModels is null)
            {
                IReadOnlyList<string> models = WotRegistryHost.Current is WotRegistryHost registry
                    ? await registry.GetAvailableCompanionModelsAsync().ConfigureAwait(false)
                    : UANodeManager.Instance is UANodeManager manager
                        ? await manager.GetAvailableCompanionModelsAsync().ConfigureAwait(false)
                        : [];

                // An empty list is not cached, so a Cloud Library that comes up later is seen.
                if (models.Count == 0)
                {
                    return models;
                }

                _availableModels = models;
            }

            return _availableModels;
        }

        public async Task<IReadOnlyList<CloudLibraryModelInfo>> FindModelsAsync(IReadOnlyCollection<string> keywords, CancellationToken cancellationToken)
            => WotRegistryHost.Current is WotRegistryHost registry
                ? await registry.FindCompanionModelsAsync(keywords, cancellationToken).ConfigureAwait(false)
                : UANodeManager.Instance is UANodeManager manager
                    ? await manager.FindCompanionModelsAsync(keywords, cancellationToken).ConfigureAwait(false)
                    : [];

        public async Task<string> GetModelNodeSetAsync(string namespaceUri, CancellationToken cancellationToken)
        {
            string xml = WotRegistryHost.Current is WotRegistryHost registry
                ? await registry.GetCompanionModelNodeSetAsync(namespaceUri).ConfigureAwait(false)
                : UANodeManager.Instance is UANodeManager manager
                    ? await manager.GetCompanionModelNodeSetAsync(namespaceUri).ConfigureAwait(false)
                    : null;

            return string.IsNullOrEmpty(xml) ? null : xml;
        }

        public Task<bool> LoadModelAsync(string namespaceUri, CancellationToken cancellationToken)
            => WotRegistryHost.Current is WotRegistryHost registry ? registry.AddCompanionModelAsync(namespaceUri, cancellationToken)
                : UANodeManager.Instance is UANodeManager manager ? manager.AddCompanionModelAsync(namespaceUri)
                    : throw new InvalidOperationException("The OPC UA server is not ready yet. Please try again in a moment.");
    }
}
