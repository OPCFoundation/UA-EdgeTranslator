namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Historian;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Server.Historian;
    using Serilog;
    using System;
    using System.Threading;
    using System.Threading.Tasks;

    public partial class UANodeManager
    {
        private AssetHistorianProvider _historianProvider;

        private AssetHistorianProvider HistorianProvider => _historianProvider ??= new AssetHistorianProvider(ResolveHistoricalTag);

        protected override IHistorianProvider GetHistorianProvider(NodeState node)
        {
            if (node != null && _tagIndex.ContainsKey(node.NodeId))
            {
                return HistorianProvider;
            }

            return base.GetHistorianProvider(node);
        }

        private (IHistoricalAsset Asset, AssetTag Tag)? ResolveHistoricalTag(NodeId nodeId)
        {
            if (_tagIndex.TryGetValue(nodeId, out var indexed)
                && _assets.TryGetValue(indexed.AssetId, out IAsset asset)
                && asset is IHistoricalAsset historicalAsset)
            {
                return (historicalAsset, indexed.Tag);
            }

            return null;
        }

        // Gives the Variable of a tag of a historian the HistoryRead (and HistoryWrite) access
        // level and the Historizing attribute that the history of the tag supports.
        private void ApplyHistoryAccess(string assetId, AssetTag tag, BaseVariableState variable)
        {
            if (variable == null || !_assets.TryGetValue(assetId, out IAsset asset) || asset is not IHistoricalAsset historicalAsset)
            {
                return;
            }

            AssetHistoryCapabilities capabilities;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                capabilities = Task.Run(() => historicalAsset.GetHistoryCapabilitiesAsync(tag, cts.Token)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Could not read the history capabilities of tag {Tag} of asset {Asset}", tag.Name, assetId);
                return;
            }

            if (capabilities == null)
            {
                return;
            }

            byte access = AccessLevels.HistoryRead;
            if (capabilities.SupportsUpdates)
            {
                access |= AccessLevels.HistoryWrite;
            }

            variable.AccessLevel |= access;
            variable.UserAccessLevel |= access;
            variable.Historizing = capabilities.Historizing;
        }
    }
}