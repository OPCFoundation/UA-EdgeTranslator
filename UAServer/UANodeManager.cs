namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.PubSub;
    using Opc.Ua.Export;
    using Opc.Ua.Server;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Channels;
    using System.Threading.Tasks;

    public partial class UANodeManager : AsyncCustomNodeManager
    {
        private uint _lastUsedId = 0;

        // Polling tasks are fire-and-forget; this CTS is the single source of truth
        // for "server is shutting down, exit gracefully" and lets us cancel the per-tag
        // sleep without waiting up to a full second for the next iteration.
        private readonly CancellationTokenSource _shutdownCts = new();
 
        private readonly NodeFactory _nodeFactory;

        // Serializes registering dynamic structure types in the server's encodeable factory.
        private readonly object _structureTypesLock = new();

        private BaseObjectState _assetManagement;

        // The four dictionaries below are mutated from OPC UA service threads
        // (CreateAsset / DeleteAsset / OnWriteValue) and concurrently read by the
        // per-asset polling tasks. Plain Dictionary<> is not safe for that pattern
        // — a concurrent CreateAsset would throw InvalidOperationException inside
        // the polling foreach. ConcurrentDictionary makes reads, writes and
        // enumeration safe by design.
        private readonly ConcurrentDictionary<string, BaseDataVariableState> _uaVariables = new();

        private readonly ConcurrentDictionary<string, PropertyState> _uaProperties = new();

        private readonly ConcurrentDictionary<string, IAsset> _assets = new();

        // Leases on connections shared with the WoT Connectivity registry, by asset name.
        private readonly ConcurrentDictionary<string, SharedAssetConnections.Lease> _assetLeases = new();

        private readonly ConcurrentDictionary<string, List<AssetTag>> _tags = new();

        private readonly ConcurrentDictionary<string, BaseObjectState> _eventSources = new();

        private readonly ConcurrentDictionary<string, AlarmConditionState> _alarmConditions = new();

        private readonly ConcurrentDictionary<string, (IEventingAsset Asset, EventHandler<AlarmEvent> Handler)> _eventSubscriptions = new();

        // Subscriptions to the value changes assets push (IObservableAsset), by asset name.
        private readonly ConcurrentDictionary<string, (IObservableAsset Asset, EventHandler<AssetTagValueChangedEventArgs> Handler)> _valueSubscriptions = new();

        // Serializes applying polled and pushed values to an asset's nodes, by asset name.
        private readonly ConcurrentDictionary<string, Lock> _tagUpdateGates = new();

        private sealed class AlarmProjectionQueue
        {
            public required Channel<AlarmEvent> Channel { get; init; }
            public required CancellationTokenSource Cancellation { get; init; }
            public required Task Worker { get; init; }
        }

        private readonly ConcurrentDictionary<string, AlarmProjectionQueue> _alarmProjectionQueues = new();

        // Reverse index: maps the OPC UA NodeId of a translated tag to its
        // owning asset and tag, so OnReadValue / OnWriteValue can resolve a
        // tag in O(1) instead of scanning every (asset, tag) pair on every
        // service call.
        private readonly ConcurrentDictionary<NodeId, (string AssetId, AssetTag Tag)> _tagIndex = new();

        private readonly UACloudLibraryClient _uacloudLibraryClient = new();

        // Serializes companion models loaded from the dashboard, so two requests do not import one twice.
        private readonly SemaphoreSlim _companionModelGate = new(1, 1);

        // The models whose nodesets this node manager imported. When the WoT Connectivity
        // registry loaded a model first, the server already knows its namespace, so it never
        // becomes one of this node manager's NamespaceUris although its types are imported here.
        private readonly ConcurrentDictionary<string, byte> _importedModels = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<NodeId, FileManager> _fileManagers = new();

        // Serializes creating and removing asset nodes, so two requests for the same
        // asset name cannot both pass the existence check.
        private readonly SemaphoreSlim _assetGate = new(1, 1);

        // Protects updates of the server's namespace table and NamespaceArray.
        private readonly Lock _namespaceLock = new();

        private const string _cWotCon = "http://opcfoundation.org/UA/WoT-Con/";

        private const uint _cWoTAssetManagement = 31;
        private const uint _cWoTCreateAsset = 32;
        private const uint _cWoTCreateAssetInputArguments = 33;
        private const uint _cWoTCreateAssetOutputArguments = 34;
        private const uint _cWoTDeleteAsset = 35;
        private const uint _cWoTDeleteAssetInputArguments = 36;
        private const uint _cIWoTAssetType = 42;
        private const uint _cWoTAssetFileType = 110;
        private const uint _cWoTAssetConfigurationType = 105;

        // Type-declaration (InstanceDeclaration) NodeIds of the WoT-Con methods on
        // WoTAssetConnectionManagementType / WoTAssetFileType. OPC UA Part 4
        // §5.12.2.2 (Table 59) allows a client to Call a Method using either the
        // per-instance Method NodeId or the type-declaration NodeId.
        //
        // Two resolution paths are needed because the WoT-Con methods reach their
        // parent object two different ways:
        //  * DiscoverAssets/CreateAssetForEndpoint/ConnectionTest are created as
        //    in-memory children and the per-asset WoTFile.CloseAndUpdate is a real
        //    child of the WoTFile, so setting MethodState.MethodDeclarationId lets the
        //    SDK's NodeState.FindMethod (which enumerates children) resolve both
        //    the instance and type-declaration NodeId to the same handler.
        //  * CreateAsset (i=32) and DeleteAsset (i=35) come from the imported
        //    nodeset and are only loosely coupled to the management object via the
        //    reference table (not in its children collection), so FindMethod never
        //    sees them. For those two the Call override below remaps the static
        //    type-declaration NodeId onto the instance NodeId before dispatch.
        private const uint _cWoTCreateAssetType = 26;
        private const uint _cWoTDeleteAssetType = 29;
        private const uint _cWoTDiscoverAssetsType = 41;
        private const uint _cWoTCreateAssetForEndpointType = 49;
        private const uint _cWoTConnectionTestType = 75;
        private const uint _cWoTCloseAndUpdateType = 111;

        private const int _reconnectInitialBackoffMs = 1000;
        private const int _reconnectMaxBackoffMs = 60_000;

        private sealed class ReconnectState
        {
            public int CurrentBackoffMs;
            public long NextAttemptTimestamp; // Stopwatch.GetTimestamp() ticks
            public int ConsecutiveFailures;
        }

        private readonly ConcurrentDictionary<string, ReconnectState> _reconnectStates = new();

        // The provisioning-mode gate is evaluated at the top of every OnReadValue /
        // OnWriteValue call. Enumerating the issuer-certs folder on every OPC UA read
        // and write produces continuous filesystem I/O and allocation churn once a
        // driver is sampling tags. The underlying state only changes at commissioning
        // time (issuer certs are added), so the result is cached with a short TTL: the
        // security semantics are preserved (sub-second staleness) while the per-call
        // filesystem hit is removed from the hot path.
        private const int _provisioningModeTtlMs = 1000;
        private int _provisioningModeCheckedAtTick;
        private bool _provisioningModeChecked;
        private volatile bool _provisioningModeCached;

        // Exposes the most recently constructed node manager so the diagnostics
        // UI can read the live connection state of onboarded assets without
        // taking a dependency on the OPC UA address space or its locks.
        public static UANodeManager Instance { get; private set; }

        public UANodeManager(IServerInternal server, ApplicationConfiguration configuration)
        : base(server, configuration, "http://opcfoundation.org/UA/EdgeTranslator/")
        {
            Instance = this;

            _nodeFactory = new NodeFactory(this);

            // create our settings folder, if required
            if (!Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "settings")))
            {
                Directory.CreateDirectory(Path.Combine(Directory.GetCurrentDirectory(), "settings"));
            }

            // create our nodesets folder, if required
            if (!Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "nodesets")))
            {
                Directory.CreateDirectory(Path.Combine(Directory.GetCurrentDirectory(), "nodesets"));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Signal all per-asset polling tasks to exit before tearing down
                // the rest of the address space; otherwise they would race against
                // the disposed file managers and disposed lock.
                if (_shutdownCts != null)
                {
                    try
                    {
                        _shutdownCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // already disposed — nothing to do
                    }
                }

                if (_eventSubscriptions != null)
                {
                    foreach (var eventSubscription in _eventSubscriptions.Values)
                    {
                        try
                        {
                            eventSubscription.Asset.AlarmReceived -= eventSubscription.Handler;
                            eventSubscription.Asset.StopEventSubscription();
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Warning(ex, "Failed to stop event subscription during server shutdown.");
                        }
                    }

                    _eventSubscriptions.Clear();
                }

                if (_valueSubscriptions != null)
                {
                    foreach (string assetId in _valueSubscriptions.Keys.ToArray())
                    {
                        DetachObservableAsset(assetId);
                    }
                }

                if (_alarmProjectionQueues != null)
                {
                    foreach (string assetId in _alarmProjectionQueues.Keys.ToArray())
                    {
                        StopAlarmProjectionQueue(assetId);
                    }
                }

                if (_fileManagers != null)
                {
                    foreach (NodeId fileId in _fileManagers.Keys.ToArray())
                    {
                        if (_fileManagers.TryRemove(fileId, out FileManager manager))
                        {
                            manager.Dispose();
                        }
                    }
                }

                _shutdownCts?.Dispose();
            }

            base.Dispose(disposing);
        }

        public override NodeId New(ISystemContext context, NodeState node)
        {
            // for new nodes we create, pick our default namespace
            return new NodeId(Utils.IncrementIdentifier(ref _lastUsedId), (ushort)Server.NamespaceUris.GetIndex("http://opcfoundation.org/UA/EdgeTranslator/"));
        }

        // OPC UA Part 4 §5.12.2.2 (Table 59) / v1.04 §5.11.2.2 (Table 65) allow a
        // client to Call a Method using the NodeId of the Method that is the
        // InstanceDeclaration on the ObjectType the addressed Object instantiates
        // ("form 2"), not just the per-instance Method NodeId ("form 1").
        //
        // CreateAsset and DeleteAsset come from the imported WoT-Con nodeset and
        // are only loosely coupled to the WoTAssetConnectionManagement object via
        // the reference table, so the base NodeState.FindMethod (which enumerates
        // in-memory children) cannot see them and a type-declaration methodId
        // resolves to nothing -> Bad_MethodInvalid. Remap the two static
        // type-declaration NodeIds onto their instance NodeIds before dispatch so
        // both forms reach the same handler. (The other WoT-Con methods are real
        // children and are handled via MethodState.MethodDeclarationId instead.)
        public override ValueTask CallAsync(
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            IList<CallMethodResult> results,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            RemapTypeDeclarationMethodIds(methodsToCall);
            return base.CallAsync(context, methodsToCall, results, errors, cancellationToken);
        }

        // Southbound write outcomes for the client Write currently being processed,
        // keyed by variable NodeId. WriteAsync awaits the driver writes first (with no
        // lock held) and records the outcome here; the base WriteAsync then calls
        // OnWriteValue, which applies the recorded outcome instead of doing the
        // I/O itself. AsyncLocal keeps concurrent client writes isolated.
        private static readonly AsyncLocal<Dictionary<NodeId, DriverWriteOutcome>> s_pendingDriverWrites = new();

        // Error is set when the write must fail (unknown asset or driver exception);
        // otherwise Connected decides the value's status code, as before.
        private readonly record struct DriverWriteOutcome(ServiceResult Error, bool Connected);

        // The driver I/O is awaited here first; everything else (access checks, range
        // and type validation, auditing, value update) still runs in base.WriteAsync.
        public override async ValueTask WriteAsync(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            Dictionary<NodeId, DriverWriteOutcome> outcomes = null;
            List<(NodeId NodeId, string AssetId, AssetTag Tag, Variant Value)> writes = null;

            for (int i = 0; i < nodesToWrite.Count; i++)
            {
                WriteValue nodeToWrite = nodesToWrite[i];
                if (nodeToWrite == null
                    || nodeToWrite.Processed
                    || nodeToWrite.AttributeId != Attributes.Value
                    || !_tagIndex.TryGetValue(nodeToWrite.NodeId, out var indexed)
                    || Find(nodeToWrite.NodeId) is not BaseDataVariableState variable
                    || !IsDriverWriteAllowed(variable, nodeToWrite))
                {
                    continue;
                }

                writes ??= new List<(NodeId, string, AssetTag, Variant)>();
                writes.Add((nodeToWrite.NodeId, indexed.AssetId, indexed.Tag, nodeToWrite.Value.WrappedValue));
            }

            if (writes != null)
            {
                outcomes = new Dictionary<NodeId, DriverWriteOutcome>();

                // the writes to one asset go to a driver that batches them in one request, in the order of the client
                foreach (IGrouping<string, (NodeId NodeId, string AssetId, AssetTag Tag, Variant Value)> group in writes.GroupBy(w => w.AssetId))
                {
                    if (group.Skip(1).Any() && _assets.TryGetValue(group.Key, out IAsset asset) && asset is IBatchAsset batchAsset)
                    {
                        await WriteBatchToDriverAsync(batchAsset, [.. group.Select(w => (w.NodeId, w.Tag, w.Value))], outcomes, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    foreach ((NodeId nodeId, string assetId, AssetTag tag, Variant value) in group)
                    {
                        outcomes[nodeId] = await WriteToDriverAsync(assetId, tag, value, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            Dictionary<NodeId, DriverWriteOutcome> previous = s_pendingDriverWrites.Value;
            s_pendingDriverWrites.Value = outcomes;
            try
            {
                await base.WriteAsync(context, nodesToWrite, errors, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                s_pendingDriverWrites.Value = previous;
            }
        }

        // Mirrors the checks the SDK's own WriteAsync applies before it calls OnWriteValue,
        // so a write the server will reject is never sent to the device. Only checks
        // base.WriteAsync really performs belong here: an extra check would silently drop
        // writes the server would otherwise accept.
        private bool IsDriverWriteAllowed(BaseDataVariableState variable, WriteValue nodeToWrite)
        {
            if (IsInProvisioningMode() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IGNORE_PROVISIONING_MODE")))
            {
                return false;
            }

            if ((variable.AccessLevel & AccessLevels.CurrentWrite) == 0
                || (variable.UserAccessLevel & AccessLevels.CurrentWrite) == 0)
            {
                return false;
            }

            return string.IsNullOrEmpty(nodeToWrite.IndexRange);
        }

        private async ValueTask<DriverWriteOutcome> WriteToDriverAsync(string assetId, AssetTag tag, Variant value, CancellationToken cancellationToken)
        {
            try
            {
                if (!_assets.TryGetValue(assetId, out IAsset asset))
                {
                    Program.Telemetry.TagWriteErrors.Add(1);
                    return new DriverWriteOutcome(new ServiceResult(StatusCodes.BadDataUnavailable), false);
                }

                Program.Telemetry.TagWrites.Add(1);

                // Unwrap the Variant to the CLR value drivers have always received;
                // see VariantConversion for why a plain object assignment is wrong.
                await asset.WriteAsync(tag, VariantConversion.ToClrValue(value), cancellationToken).ConfigureAwait(false);

                return new DriverWriteOutcome(null, asset.IsConnected);
            }
            catch (Exception ex)
            {
                Program.Telemetry.TagWriteErrors.Add(1);
                // Log full exception server-side, return only a generic status to the
                // OPC UA client to avoid leaking internal exception text or stack traces.
                Log.Logger.Error(ex, "Failed to write value for tag: {TagName}", tag.Name);
                return new DriverWriteOutcome(new ServiceResult(StatusCodes.BadDataUnavailable), false);
            }
        }

        private static async ValueTask WriteBatchToDriverAsync(
            IBatchAsset asset,
            IReadOnlyList<(NodeId NodeId, AssetTag Tag, Variant Value)> writes,
            Dictionary<NodeId, DriverWriteOutcome> outcomes,
            CancellationToken cancellationToken)
        {
            Program.Telemetry.TagWrites.Add(writes.Count);

            IReadOnlyList<AssetTagResult> results = null;
            try
            {
                results = await asset.WriteManyAsync(
                    [.. writes.Select(w => w.Tag)],
                    [.. writes.Select(w => VariantConversion.ToClrValue(w.Value))],
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Failed to write the values of {Count} tags", writes.Count);
            }

            bool complete = (results != null) && (results.Count == writes.Count);
            for (int i = 0; i < writes.Count; i++)
            {
                AssetTagResult result = complete ? results[i] : null;
                if (result?.IsSuccess == true)
                {
                    outcomes[writes[i].NodeId] = new DriverWriteOutcome(null, asset.IsConnected);
                    continue;
                }

                Program.Telemetry.TagWriteErrors.Add(1);
                if (result?.Error != null)
                {
                    Log.Logger.Error(result.Error, "Failed to write value for tag: {TagName}", writes[i].Tag.Name);
                }

                outcomes[writes[i].NodeId] = new DriverWriteOutcome(new ServiceResult(StatusCodes.BadDataUnavailable), false);
            }
        }

        private void RemapTypeDeclarationMethodIds(ArrayOf<CallMethodRequest> methodsToCall)
        {
            int wotConNamespaceIndex = Server.NamespaceUris.GetIndex(_cWotCon);
            if (wotConNamespaceIndex > 0 && methodsToCall != null)
            {
                ushort ns = (ushort)wotConNamespaceIndex;
                NodeId managementObjectId = new NodeId(_cWoTAssetManagement, ns);
                NodeId createAssetType = new NodeId(_cWoTCreateAssetType, ns);
                NodeId deleteAssetType = new NodeId(_cWoTDeleteAssetType, ns);

                foreach (CallMethodRequest request in methodsToCall)
                {
                    if (request == null || request.ObjectId != managementObjectId)
                    {
                        continue;
                    }

                    if (request.MethodId == createAssetType)
                    {
                        request.MethodId = new NodeId(_cWoTCreateAsset, ns);
                    }
                    else if (request.MethodId == deleteAssetType)
                    {
                        request.MethodId = new NodeId(_cWoTDeleteAsset, ns);
                    }
                }
            }
        }

        // Returns a point-in-time snapshot of every onboarded asset and its
        // current southbound connection state. Reads are lock-free because the
        // backing collections are ConcurrentDictionary; any per-asset failure is
        // swallowed so a single misbehaving driver cannot break the dashboard.
        public IReadOnlyList<ConnectedAssetInfo> GetConnectedAssets()
        {
            List<ConnectedAssetInfo> result = new();

            foreach (KeyValuePair<string, IAsset> entry in _assets)
            {
                IAsset asset = entry.Value;

                bool connected = false;
                string endpoint = string.Empty;

                try
                {
                    connected = asset?.IsConnected ?? false;
                    endpoint = asset?.GetRemoteEndpoint() ?? string.Empty;
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Failed to read diagnostics status for asset {AssetId}", entry.Key);
                }

                int tagCount = _tags.TryGetValue(entry.Key, out List<AssetTag> tags) ? tags.Count : 0;

                result.Add(new ConnectedAssetInfo(entry.Key, connected, endpoint, tagCount));
            }

            return result;
        }

        // Asset names flow into filesystem paths (settings/<name>.jsonld), into
        // namespace URIs ("http://opcfoundation.org/UA/<name>/"), and become the
        // dictionary keys for _assets / _tags. A caller-controlled name like
        // "../etc/passwd" or one containing path separators / NUL would let an
        // OPC UA client write outside of /app/settings or hijack another asset's
        // tag-polling state. Reject anything that isn't a small set of safe
        // characters before we commit it anywhere.
        /// <summary>
        /// Set DELETE_WOT_FILE_ON_ASSET_DELETE=1 to also delete an asset's Thing Description
        /// file from settings/ when the asset is deleted (OPC UA DeleteAsset or the dashboard's
        /// Devices page). Off by default: the file is kept and deleted from the WoT Files page.
        /// </summary>
        public const string DeleteWoTFileOnAssetDeleteVariable = "DELETE_WOT_FILE_ON_ASSET_DELETE";

        private static bool DeleteWoTFileOnAssetDelete =>
            Environment.GetEnvironmentVariable(DeleteWoTFileOnAssetDeleteVariable) is "1" or "true" or "True" or "TRUE";

        private const int _cMaxAssetNameLength = 128;

        private bool IsSafeAssetName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            if (name.Length > _cMaxAssetNameLength)
            {
                return false;
            }

            // Must round-trip through Path.GetFileName unchanged (rejects "..",
            // path separators on every OS, alternate streams, etc.).
            if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
            {
                return false;
            }

            foreach (char c in name)
            {
                // Allow letters, digits, '.', '_', '-' only. This keeps the value
                // safe to embed in URIs, file names and OPC UA browse names
                // without escaping.
                bool ok = char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-';
                if (!ok)
                {
                    return false;
                }
            }

            // Disallow leading dot to avoid Unix hidden files / "..".
            if (name[0] == '.')
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Returns a string that is guaranteed to satisfy
        /// <see cref="IsSafeAssetName"/>: every disallowed character is
        /// replaced with '_', a leading dot is prefixed with '_', empty /
        /// whitespace input falls back to "Asset", and over-long names are
        /// truncated. Used for the local-file load path where the asset name
        /// is derived from a file on the trusted server disk; the OPC UA
        /// upload path still rejects unsafe names outright.
        /// </summary>
        /// <summary>
        /// The asset name for a Thing Description: its <c>name</c>, which also names the asset
        /// node, the settings file, the namespace URI and the driver/tag dictionaries.
        /// </summary>
        private string ThingDescriptionName(string contents)
        {
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(contents.Trim('\uFEFF'));
            if (td == null || !IsSafeAssetName(td.Name))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidArgument, "Invalid Thing Description name.");
            }

            return td.Name;
        }

        public override async ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences, CancellationToken cancellationToken = default)
        {
            if (!externalReferences.ContainsKey(ObjectIds.ObjectsFolder))
            {
                externalReferences[ObjectIds.ObjectsFolder] = new List<IReference>();
            }

            await AddNodesetAsync(_cWotCon).ConfigureAwait(false);

            await AddNodesForAssetManagementAsync(cancellationToken).ConfigureAwait(false);

            await LoadLocalWoTFilesAsync().ConfigureAwait(false);

            // loads no predefined nodes of its own, but adds the reverse references of the nodes added above
            await base.CreateAddressSpaceAsync(externalReferences, cancellationToken).ConfigureAwait(false);
        }

        private async Task LoadLocalWoTFilesAsync()
        {
            IEnumerable<string> WoTFiles = Directory.EnumerateFiles(Path.Combine(Directory.GetCurrentDirectory(), "settings"), "*.jsonld");
            foreach (string file in WoTFiles)
            {
                try
                {
                    string contents = System.IO.File.ReadAllText(file);
                    // The asset is always named after its Thing Description, whatever the file is called.
                    string assetName = ThingDescriptionName(contents);

                    (bool created, NodeState assetNode) = await CreateAssetNodeAsync(assetName).ConfigureAwait(false);
                    if (!created)
                    {
                        throw new Exception("Asset already exists");
                    }

                    await OnboardNewAssetAsync(assetNode, contents).ConfigureAwait(false);
                    TrackSavedWoTFile(assetNode, file);
                }
                catch (Exception ex)
                {
                    // skip this file, but log an error
                    Log.Logger.Error(ex, "Failed to load WoT file: {FileName}", file);
                }
            }
        }

        private async Task AddNodesForAssetManagementAsync(CancellationToken cancellationToken)
        {
            ushort WoTConNamespaceIndex = (ushort)Server.NamespaceUris.GetIndex(_cWotCon);

            _assetManagement = FindPredefinedNode<BaseObjectState>(new NodeId(_cWoTAssetManagement, WoTConNamespaceIndex));

            MethodState createAsset = FindPredefinedNode<MethodState>(new NodeId(_cWoTCreateAsset, WoTConNamespaceIndex));
            createAsset.OnCallMethod2Async = OnCreateAssetAsync;
            createAsset.InputArguments = _nodeFactory.CreateMethodArguments(createAsset, ["AssetName"], ["A unique name for the asset."], [new ExpandedNodeId(DataTypes.String)], true, false, new NodeId(_cWoTCreateAssetInputArguments, WoTConNamespaceIndex));
            createAsset.OutputArguments = _nodeFactory.CreateMethodArguments(createAsset, ["AssetId"], ["The NodeId of the WoTAsset object, if call was successful."], [new ExpandedNodeId(DataTypes.NodeId)], false, false, new NodeId(_cWoTCreateAssetOutputArguments, WoTConNamespaceIndex));

            MethodState deleteAsset = FindPredefinedNode<MethodState>(new NodeId(_cWoTDeleteAsset, WoTConNamespaceIndex));
            deleteAsset.OnCallMethod2Async = OnDeleteAssetAsync;
            deleteAsset.InputArguments = _nodeFactory.CreateMethodArguments(deleteAsset, ["AssetId"], ["The NodeId of the WoTAsset object."], [new ExpandedNodeId(DataTypes.NodeId)], true, false, new NodeId(_cWoTDeleteAssetInputArguments, WoTConNamespaceIndex));

            MethodState discoverAssets = _nodeFactory.CreateMethod(_assetManagement, "DiscoverAssets", WoTConNamespaceIndex);
            discoverAssets.OnCallMethod2Async = OnDiscoverAssetsAsync;
            discoverAssets.MethodDeclarationId = new NodeId(_cWoTDiscoverAssetsType, WoTConNamespaceIndex);
            discoverAssets.OutputArguments = _nodeFactory.CreateMethodArguments(discoverAssets, ["AssetEndpoints"], ["The list of discovered asset endpoints."], [new ExpandedNodeId(DataTypes.String)], false, true);
            await AddPredefinedNodeAsync(discoverAssets, cancellationToken).ConfigureAwait(false);

            MethodState createAssetForEndpoint = _nodeFactory.CreateMethod(_assetManagement, "CreateAssetForEndpoint", WoTConNamespaceIndex);
            createAssetForEndpoint.OnCallMethod2Async = OnCreateAssetForEndpointAsync;
            createAssetForEndpoint.MethodDeclarationId = new NodeId(_cWoTCreateAssetForEndpointType, WoTConNamespaceIndex);
            createAssetForEndpoint.InputArguments = _nodeFactory.CreateMethodArguments(createAssetForEndpoint, ["AssetName", "AssetEndpoint"], ["The name to be assigned to the asset.", "The endpoint to the asset on the network."], [new ExpandedNodeId(DataTypes.String), new ExpandedNodeId(DataTypes.String)], true);
            createAssetForEndpoint.OutputArguments = _nodeFactory.CreateMethodArguments(createAssetForEndpoint, ["AssetId"], ["The NodeId of the WoTAsset object, if call was successful."], [new ExpandedNodeId(DataTypes.NodeId)], false);
            await AddPredefinedNodeAsync(createAssetForEndpoint, cancellationToken).ConfigureAwait(false);

            MethodState connectionTest = _nodeFactory.CreateMethod(_assetManagement, "ConnectionTest", WoTConNamespaceIndex);
            connectionTest.OnCallMethod2Async = OnConnectionTestAsync;
            connectionTest.MethodDeclarationId = new NodeId(_cWoTConnectionTestType, WoTConNamespaceIndex);
            connectionTest.InputArguments = _nodeFactory.CreateMethodArguments(connectionTest, ["AssetEndpoint"], ["The endpoint description of the asset to test the connection to."], [new ExpandedNodeId(DataTypes.String)], true);
            connectionTest.OutputArguments = _nodeFactory.CreateMethodArguments(connectionTest, ["Success", "Status"], ["Returns TRUE if a connection could be established to the asset.", "If a connection was established successfully, an asset-specific status code string describing the current health of the asset is returned."], [new ExpandedNodeId(DataTypes.String), new ExpandedNodeId(DataTypes.String)], false);
            await AddPredefinedNodeAsync(connectionTest, cancellationToken).ConfigureAwait(false);

            // create file node to upload local nodeset files to the server
            FileState fileNode = new(_assetManagement);
            fileNode.Create(SystemContext, new NodeId("NodesetFileUpload", WoTConNamespaceIndex), new QualifiedName("NodesetFileUpload"), Ua.LocalizedText.Null, false);
            fileNode.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            _assetManagement.AddChild(fileNode);

            FileManager fileManager = new(this, fileNode, writeOnly: true);
            _fileManagers[_assetManagement.NodeId] = fileManager;
            await AddPredefinedNodeAsync(fileNode, cancellationToken).ConfigureAwait(false);

            // create a property listing our supported WoT protocol bindings
            PropertyState supportedWoTBindingsProperty = _nodeFactory.CreateProperty(_assetManagement, "SupportedWoTBindings", DataTypes.UriString, WoTConNamespaceIndex, false);
            await AddPredefinedNodeAsync(supportedWoTBindingsProperty, cancellationToken).ConfigureAwait(false);

            // create a property listing our supported OPC UA nodesets to map to
            PropertyState supportedOPCUAInfoModelsProperty = _nodeFactory.CreateProperty(_assetManagement, "SupportedOPCUAInfoModels", DataTypes.UriString, WoTConNamespaceIndex, false);
            await AddPredefinedNodeAsync(supportedOPCUAInfoModelsProperty, cancellationToken).ConfigureAwait(false);

            BaseObjectState configuration = _nodeFactory.CreateObject(
                _assetManagement,
                "Configuration",
                new ExpandedNodeId(_cWoTAssetConfigurationType, _cWotCon), WoTConNamespaceIndex);
            await AddPredefinedNodeAsync(configuration, cancellationToken).ConfigureAwait(false);

            // create a property for the license key
            PropertyState licenseProperty = _nodeFactory.CreateProperty(configuration, "License", DataTypes.String, WoTConNamespaceIndex, true, string.Empty);
            _uaProperties["License"] = licenseProperty;
            await AddPredefinedNodeAsync(licenseProperty, cancellationToken).ConfigureAwait(false);

            // create a variable for the current memory working set
            BaseDataVariableState variable = _nodeFactory.CreateVariable(_assetManagement, "MemoryWorkingSet(MB)", DataTypes.Int32, WoTConNamespaceIndex);
            await AddPredefinedNodeAsync(variable, cancellationToken).ConfigureAwait(false);
        }

        private async Task LoadNamespacesFromThingDescriptionAsync(ThingDescription td)
        {
            // check if an OPC UA companion spec is mentioned in the WoT TD file
            foreach (object ns in td.Context)
            {
                try
                {
                    if (ns.ToString().Contains("https://www.w3.org/") && !ns.ToString().Contains("uav:"))
                    {
                        continue;
                    }

                    Uri namespaceUri = new(((JValue)((JProperty)((JContainer)ns).First).Value).Value.ToString());
                    if (namespaceUri != null)
                    {
                        await AddNodesetAsync(namespaceUri.ToString()).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "Failed to load namespace from Thing Description: {Namespace}", ns);
                }
            }
        }

        public async Task AddNodesetAsync(string namespaceUri)
        {
            if (string.IsNullOrEmpty(namespaceUri))
            {
                Log.Logger.Error("Namespace URI is null or empty.");
                return;
            }

            // special case: Our WoT-Con nodeset is always available
            string nodesetXml;
            if (namespaceUri == _cWotCon)
            {
                nodesetXml = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "Opc.Ua.WotCon.NodeSet2.xml"));
            }
            else
            {
                // download nodeset from UA Cloud Library, if required
                nodesetXml = await _uacloudLibraryClient.DownloadNodesetAsync(namespaceUri).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(nodesetXml))
            {
                Log.Logger.Error($"Required nodeset {namespaceUri} not found.");
                return;
            }

            using (Stream stream = new MemoryStream(Encoding.UTF8.GetBytes(nodesetXml)))
            {
                UANodeSet nodeSet = UANodeSet.Read(stream);

                // first load dependencies
                if ((nodeSet.Models != null) && (nodeSet.Models.Length > 0))
                {
                    foreach (ModelTableEntry te in nodeSet.Models)
                    {
                        if (te.RequiredModel != null && (te.RequiredModel.Length > 0))
                        {
                            foreach (ModelTableEntry rm in te.RequiredModel)
                            {
                                if (rm.ModelUri == Ua.Namespaces.OpcUa)
                                {
                                    // skip the base UA nodeset as it is always loaded
                                    continue;
                                }

                                if (IsModelLoaded(rm.ModelUri))
                                {
                                    // skip any dependent nodesets already loaded
                                    continue;
                                }

                                // recursively add the dependent nodeset
                                await AddNodesetAsync(rm.ModelUri).ConfigureAwait(false);
                            }
                        }
                    }
                }

                if ((nodeSet.NamespaceUris != null) && (nodeSet.NamespaceUris.Length > 0))
                {
                    foreach (string ns in nodeSet.NamespaceUris)
                    {
                        AddNamespace(ns);
                    }
                }

                NodeStateCollection predefinedNodes = new NodeStateCollection();
                nodeSet.Import(SystemContext, predefinedNodes);
                for (int i = 0; i < predefinedNodes.Count; i++)
                {
                    try
                    {
                        await AddPredefinedNodeAsync(predefinedNodes[i]).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error(ex, "Failed to add predefined node: {NodeId}", predefinedNodes[i]?.NodeId);
                    }
                }

                string[] models = nodeSet.Models?.Select(m => m.ModelUri).Where(uri => !string.IsNullOrEmpty(uri)).ToArray();
                foreach (string model in (models?.Length > 0) ? models : [namespaceUri])
                {
                    _importedModels[model] = 0;
                }

                // ensure reverse references are registered for the predefined nodes added at runtime
                Dictionary<NodeId, IList<IReference>> externalReferences = new();
                await AddReverseReferencesAsync(externalReferences).ConfigureAwait(false);

                // apply external refs via MasterNodeManager
                foreach (var kvp in externalReferences)
                {
                    await Server.NodeManager.AddReferencesAsync(kvp.Key, kvp.Value).ConfigureAwait(false);
                }

                RaiseModelChangedEvent(ObjectIds.TypesFolder, ModelChangeStructureVerbMask.NodeAdded);
            }
        }

        /// <summary>
        /// The companion models <see cref="AddCompanionModelAsync(string)"/> can load: the ones
        /// in the local nodesets folder and in the UA Cloud Library (when configured).
        /// </summary>
        public Task<IReadOnlyList<string>> GetAvailableCompanionModelsAsync()
        {
            return UACloudLibraryClient.GetCompanionModelUrisAsync(_uacloudLibraryClient);
        }

        /// <summary>
        /// Searches the UA Cloud Library for companion models matching any of the keywords;
        /// empty when it is not configured or cannot be reached.
        /// </summary>
        public Task<IReadOnlyList<CloudLibraryModelInfo>> FindCompanionModelsAsync(IEnumerable<string> keywords, CancellationToken cancellationToken = default)
        {
            return _uacloudLibraryClient.FindModelsAsync(keywords, cancellationToken);
        }

        /// <summary>
        /// The NodeSet2 XML of a companion model from the local nodesets folder or the UA Cloud
        /// Library, without loading it, so its types can be judged first; empty when unavailable.
        /// </summary>
        public Task<string> GetCompanionModelNodeSetAsync(string namespaceUri)
        {
            return _uacloudLibraryClient.DownloadNodesetAsync(namespaceUri?.Trim());
        }

        /// <summary>
        /// Loads a companion model, with its required models, into this node manager the same
        /// way a Thing Description's <c>@context</c> naming it does, so its types can be mapped
        /// onto WoT properties before an asset uses them. A model that is already loaded is not
        /// loaded again. Returns true when the namespace is loaded afterwards.
        /// </summary>
        public async Task<bool> AddCompanionModelAsync(string namespaceUri)
        {
            if (string.IsNullOrWhiteSpace(namespaceUri))
            {
                return false;
            }

            namespaceUri = namespaceUri.Trim();

            await _companionModelGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsModelLoaded(namespaceUri))
                {
                    await AddNodesetAsync(namespaceUri).ConfigureAwait(false);
                }
            }
            finally
            {
                _companionModelGate.Release();
            }

            return IsModelLoaded(namespaceUri);
        }

        // A namespace this node manager owns, or a companion model whose types it imported.
        private bool IsModelLoaded(string namespaceUri)
        {
            return NamespaceUris.Contains(namespaceUri) || _importedModels.ContainsKey(namespaceUri);
        }

        /// <summary>
        /// Stores an uploaded NodeSet2 document in the local nodesets folder, where
        /// <see cref="AddNodesetAsync"/> looks first, and loads the models it defines.
        /// Returns the model URIs that are loaded afterwards.
        /// </summary>
        public async Task<IReadOnlyList<string>> AddCompanionModelAsync(byte[] nodeSetXml)
        {
            return await AddCompanionModelsAsync([NodesetUpload.Read(null, nodeSetXml)]).ConfigureAwait(false);
        }

        /// <summary>
        /// Stores uploaded NodeSet2 documents in the local nodesets folder, all of them before
        /// any is loaded so they resolve each other's required models there, and loads the
        /// models they define in dependency order. Returns the model URIs that are loaded
        /// afterwards, required models first.
        /// </summary>
        public async Task<IReadOnlyList<string>> AddCompanionModelsAsync(IEnumerable<NodesetUpload> nodesets)
        {
            IReadOnlyList<string> models = await UACloudLibraryClient.SaveLocalNodesetsAsync(nodesets).ConfigureAwait(false);

            List<string> loaded = [];
            foreach (string model in models)
            {
                if (await AddCompanionModelAsync(model).ConfigureAwait(false))
                {
                    loaded.Add(model);
                }
            }

            return loaded;
        }

        // Reads a method argument as a string with the same semantics as the pre-2.0.0
        // `object?.ToString()`: a missing/null argument yields null. Do not replace this
        // with Variant.ToString(): it renders a null value as the literal "<null>",
        // which is non-empty and would slip past the IsNullOrEmpty argument guards,
        // so missing arguments would no longer be rejected with BadInvalidArgument.
        private static string ArgumentAsString(ArrayOf<Variant> arguments, int index)
        {
            return arguments[index].AsBoxedObject()?.ToString();
        }

        public async ValueTask<ServiceResult> OnCreateAssetAsync(ISystemContext context, MethodState method, NodeId objectId, ArrayOf<Variant> inputArguments, List<Variant> outputArguments, CancellationToken cancellationToken)
        {
            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(context, "CreateAsset", mutates: true);
            if (ServiceResult.IsBad(authorized))
            {
                return authorized;
            }

            string assetName = ArgumentAsString(inputArguments, 0);
            if (!IsSafeAssetName(assetName))
            {
                Log.Logger.Warning("Rejecting CreateAsset: invalid asset name [{AssetName}]", assetName);
                return StatusCodes.BadInvalidArgument;
            }

            (bool success, NodeState assetNode) = await CreateAssetNodeAsync(assetName, cancellationToken).ConfigureAwait(false);
            if (!success)
            {
                return new ServiceResult(StatusCodes.BadBrowseNameDuplicated, new Opc.Ua.LocalizedText(assetNode.NodeId.ToString()));
            }
            else
            {
                outputArguments[0] = Variant.From(assetNode.NodeId);

                RaiseModelChangedEvent(assetNode.NodeId, ModelChangeStructureVerbMask.NodeAdded);

                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// The host of an asset endpoint, whatever form the driver uses: a URI
        /// (<c>eip://host/1,0/</c>), <c>host:port</c>, <c>[ipv6]:port</c> or a bare host.
        /// Empty when there is none.
        /// </summary>
        public static string GetEndpointHost(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return string.Empty;
            }

            string text = endpoint.Trim();
            if (text.Contains("://", StringComparison.Ordinal))
            {
                return Uri.TryCreate(text, UriKind.Absolute, out Uri uri) ? uri.Host.Trim('[', ']') : string.Empty;
            }

            if (text.StartsWith('['))
            {
                int close = text.IndexOf(']');
                return close > 0 ? text.Substring(1, close - 1) : text;
            }

            int slash = text.IndexOf('/');
            if (slash >= 0)
            {
                text = text.Substring(0, slash);
            }

            // host:port, but leave a bare IPv6 address alone
            int colon = text.IndexOf(':');
            return colon > 0 && colon == text.LastIndexOf(':') ? text.Substring(0, colon) : text;
        }

        /// <summary>Dashboard entry point for DiscoverAssets: the endpoints the drivers report.</summary>
        public async Task<IReadOnlyList<string>> DiscoverAssetEndpointsAsync(CancellationToken cancellationToken = default)
        {
            List<Variant> outputs = new() { Variant.Null };
            ServiceResult result = await OnDiscoverAssetsAsync(SystemContext, null, NodeId.Null, default, outputs, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(result))
            {
                throw new ServiceResultException(result);
            }

            return outputs[0].TryGetValue(out ArrayOf<string> endpoints) ? endpoints.ToArray() : Array.Empty<string>();
        }

        /// <summary>Dashboard entry point for CreateAssetForEndpoint.</summary>
        public async Task<ServiceResult> CreateAssetForEndpointAsync(string assetName, string endpoint, CancellationToken cancellationToken = default)
        {
            List<Variant> outputs = new() { Variant.Null };
            ArrayOf<Variant> inputs = new ArrayOf<Variant>(new[] { Variant.From(assetName), Variant.From(endpoint) });
            return await OnCreateAssetForEndpointAsync(SystemContext, null, NodeId.Null, inputs, outputs, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Dashboard entry point for an asset whose driver cannot browse it (CreateAssetForEndpoint
        /// returned BadNotImplemented): creates and onboards the asset from the Thing Description
        /// provided for it, after the same name and endpoint checks as CreateAssetForEndpoint.
        /// </summary>
        public async Task<ServiceResult> CreateAssetFromThingDescriptionAsync(string contents)
        {
            ThingDescription td;
            try
            {
                td = JsonConvert.DeserializeObject<ThingDescription>(contents?.Trim('\uFEFF') ?? string.Empty);
            }
            catch (JsonException ex)
            {
                return new ServiceResult(StatusCodes.BadDecodingError, new Ua.LocalizedText("The Thing Description is not valid JSON: " + ex.Message));
            }

            if (td == null || !IsSafeAssetName(td.Name))
            {
                return new ServiceResult(StatusCodes.BadInvalidArgument, new Ua.LocalizedText("The Thing Description needs a name of letters, digits, '.', '_' and '-'."));
            }

            if (string.IsNullOrEmpty(td.Base) || !Program.Drivers.TryGetByUri(td.Base, out _))
            {
                return new ServiceResult(StatusCodes.BadNotSupported, new Ua.LocalizedText($"No driver installed for endpoint: {td.Base}"));
            }

            ServiceResult endpointCheck = WotCon.AssetEndpointPolicy.Validate(td.Base, Program.Drivers);
            if (ServiceResult.IsBad(endpointCheck))
            {
                Log.Logger.Warning("Rejecting the Thing Description of {AssetName}: endpoint {Endpoint} violates the endpoint policy.", td.Name, td.Base);
                return endpointCheck;
            }

            if (!FindAssetNodeIdByName(td.Name).IsNull)
            {
                return new ServiceResult(StatusCodes.BadBrowseNameDuplicated, new Ua.LocalizedText($"An asset named '{td.Name}' already exists."));
            }

            await ImportWoTFileAsync(td.Name + ".jsonld", contents).ConfigureAwait(false);

            return ServiceResult.Good;
        }

        /// <summary>Dashboard entry point for DeleteAsset, by asset name.</summary>
        public async Task<ServiceResult> DeleteAssetByNameAsync(string assetName, CancellationToken cancellationToken = default)
        {
            NodeId assetId = FindAssetNodeIdByName(assetName);

            if (assetId.IsNull)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            List<Variant> outputs = new();
            ArrayOf<Variant> inputs = new ArrayOf<Variant>(new[] { Variant.From(assetId) });
            return await OnDeleteAssetAsync(SystemContext, null, NodeId.Null, inputs, outputs, cancellationToken).ConfigureAwait(false);
        }

        // Returns the existing asset node, and false, when an asset of that name already exists.
        private async Task<(bool Created, NodeState AssetNode)> CreateAssetNodeAsync(string assetName, CancellationToken cancellationToken = default)
        {
            await _assetGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                NodeId existingId = FindAssetNodeIdByName(assetName);
                if (!existingId.IsNull && Find(existingId) is NodeState existing)
                {
                    return (false, existing);
                }

                NodeId iWoTAssetTypeId = ExpandedNodeId.ToNodeId(new ExpandedNodeId(_cIWoTAssetType, _cWotCon), Server.NamespaceUris);

                ushort WoTConNamespaceIndex = (ushort)Server.NamespaceUris.GetIndex(_cWotCon);

                BaseObjectState asset = new(null);
                asset.Create(SystemContext, new NodeId(), new QualifiedName(assetName, WoTConNamespaceIndex), new Opc.Ua.LocalizedText(assetName), true);
                asset.TypeDefinitionId = ObjectTypeIds.BaseObjectType;

                asset.AddReference(ReferenceTypeIds.HasInterface, false, iWoTAssetTypeId);

                FileState fileNode = new(asset);
                fileNode.Create(SystemContext, new NodeId(), new QualifiedName("WoTFile", WoTConNamespaceIndex), Ua.LocalizedText.Null, true);
                fileNode.TypeDefinitionId = ExpandedNodeId.ToNodeId(new ExpandedNodeId(_cWoTAssetFileType, _cWotCon), Server.NamespaceUris);
                fileNode.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                asset.AddChild(fileNode);

                _assetManagement.AddReference(ReferenceTypeIds.Organizes, false, asset.NodeId);
                asset.AddReference(ReferenceTypeIds.Organizes, true, _assetManagement.NodeId);

                FileManager fileManager = new(this, fileNode, closeDiscardsUpload: true);
                _fileManagers[asset.NodeId] = fileManager;

                // WoT-Con §6.3.10: WoTAssetFileType inherits the mandatory 0:FileType
                // methods (Close discards an upload) and adds a separate CloseAndUpdate
                // (applies it). Close keeps its FileType declaration; CloseAndUpdate gets a
                // unique per-asset NodeId and points at its WoTAssetFileType declaration
                // (ns=WoT-Con;i=111), so OPC UA Part 4 §5.12.2.2 (Table 59) type-declaration
                // calls resolve through NodeState.FindMethod to this handler.
                fileNode.Close.MethodDeclarationId = MethodIds.FileType_Close;

                MethodState closeAndUpdate = _nodeFactory.CreateMethod(fileNode, "CloseAndUpdate", WoTConNamespaceIndex);
                closeAndUpdate.NodeId = New(SystemContext, closeAndUpdate);
                closeAndUpdate.MethodDeclarationId = new NodeId(_cWoTCloseAndUpdateType, WoTConNamespaceIndex);
                closeAndUpdate.OnCallMethod2Async = fileManager.OnCloseAndUpdateCallAsync;
                closeAndUpdate.InputArguments = _nodeFactory.CreateMethodArguments(
                    closeAndUpdate,
                    ["FileHandle"],
                    ["The handle of the previously opened file."],
                    [new ExpandedNodeId(DataTypes.UInt32)],
                    true,
                    false,
                    New(SystemContext, null));

                await AddPredefinedNodeAsync(asset, cancellationToken).ConfigureAwait(false);

                return (true, asset);
            }
            finally
            {
                _assetGate.Release();
            }
        }

        public void RaiseModelChangedEvent(NodeId nodeId, ModelChangeStructureVerbMask verb)
        {
            ModelChangeStructureDataType[] changes = new ModelChangeStructureDataType[]
            {
                new ModelChangeStructureDataType
                {
                    Affected = nodeId,
                    AffectedType = ObjectTypeIds.BaseObjectType,
                    Verb = (byte)verb
                }
            };

            var ev = new GeneralModelChangeEventState(null);

            ev.Initialize(SystemContext, null, EventSeverity.Medium, new Ua.LocalizedText("Model change"));
            // PropertyState<T> is abstract in SDK 2.0.0; use the event's typed factory,
            // which builds the correctly-typed PropertyState<ArrayOf<...>> child.
            ev.Changes = ev.CreateOrReplaceChanges(SystemContext, null, false);
            ev.Changes.Value = new ArrayOf<ModelChangeStructureDataType>(changes);

            // SourceNode is NodeId-typed (OPC UA Part 5 BaseEventType); pass the node's id,
            // not the node object itself.
            ev.SetChildValue(SystemContext, BrowseNames.SourceNode, _assetManagement?.NodeId ?? NodeId.Null, false);
            ev.SetChildValue(SystemContext, BrowseNames.SourceName, "AssetManagement", false);

            Server.ReportEvent(ev);
        }

        public async ValueTask<ServiceResult> OnDeleteAssetAsync(ISystemContext context, MethodState method, NodeId objectId, ArrayOf<Variant> inputArguments, List<Variant> outputArguments, CancellationToken cancellationToken)
        {
            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(context, "DeleteAsset", mutates: true);
            if (ServiceResult.IsBad(authorized))
            {
                return authorized;
            }

            if (string.IsNullOrEmpty(ArgumentAsString(inputArguments, 0)))
            {
                return StatusCodes.BadInvalidArgument;
            }

            NodeId assetId = (NodeId)inputArguments[0];

            return await RemoveAssetAsync(assetId, DeleteWoTFileOnAssetDelete, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Removes an asset node and everything onboarding attached to it: tags, the
        /// driver connection, event subscriptions and address-space bookkeeping. The
        /// asset's WoT file in settings/ is deleted only when <paramref name="deleteWoTFile"/> is set.
        /// </summary>
        private async ValueTask<ServiceResult> RemoveAssetAsync(NodeId assetId, bool deleteWoTFile, CancellationToken cancellationToken)
        {
            // The driver's connection is released after the asset gate is released;
            // the asset is already unreachable by then.
            IAsset assetToDisconnect = null;
            SharedAssetConnections.Lease leaseToRelease = null;
            string disconnectedAssetName = null;

            await _assetGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                NodeState asset = FindPredefinedNode<BaseObjectState>(assetId);
                if (asset == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }

                string assetName = asset.DisplayName.Text;

                // Dispose the FileManager (closes any open upload MemoryStream
                // handles and clears its handle table) before dropping it;
                // Remove() alone would leak those streams until finalization.
                if (_fileManagers.TryRemove(assetId, out FileManager fileManager))
                {
                    fileManager.Dispose();
                }

                _assetManagement.RemoveReference(ReferenceTypeIds.Organizes, false, assetId);
                asset.RemoveReference(ReferenceTypeIds.Organizes, true, _assetManagement.NodeId);

                await DeleteNodeAsync(SystemContext, assetId, cancellationToken).ConfigureAwait(false);

                // The Thing Description file in settings/ is kept by default: deleting WoT
                // files is the WoT Files page's job. DELETE_WOT_FILE_ON_ASSET_DELETE=1 opts in
                // to removing <asset name>.jsonld (the file the asset is persisted as) here too.
                if (deleteWoTFile)
                {
                    string settingsFile = Path.Combine(Directory.GetCurrentDirectory(), "settings", assetName + ".jsonld");
                    if (System.IO.File.Exists(settingsFile))
                    {
                        System.IO.File.Delete(settingsFile);
                        Log.Logger.Information("Deleted WoT file [{File}] with asset [{AssetName}].", Path.GetFileName(settingsFile), assetName);
                    }
                }

                if (_tags.ContainsKey(assetName))
                {
                    _tags.TryRemove(assetName, out _);
                }

                if (_assets.TryRemove(assetName, out IAsset removedAsset))
                {
                    if (_eventSubscriptions.TryRemove(assetName, out var eventSubscription))
                    {
                        try
                        {
                            eventSubscription.Asset.AlarmReceived -= eventSubscription.Handler;
                            eventSubscription.Asset.StopEventSubscription();
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Warning(ex, "Failed to stop event subscription for asset {AssetId} during delete.", assetName);
                        }
                    }

                    StopAlarmProjectionQueue(assetName);
                    DetachObservableAsset(assetName);

                    assetToDisconnect = removedAsset;
                    disconnectedAssetName = assetName;
                }

                if (_assetLeases.TryRemove(assetName, out SharedAssetConnections.Lease removedLease))
                {
                    leaseToRelease = removedLease;
                    disconnectedAssetName = assetName;
                }

                _reconnectStates.TryRemove(assetName, out _);
                _tagUpdateGates.TryRemove(assetName, out _);
                _eventSources.TryRemove(assetName, out _);
                RemoveAlarmConditions(assetName);

                // Drop NodeId -> tag entries for this asset from the reverse index.
                foreach (var entry in _tagIndex.Where(e => e.Value.AssetId == assetName).ToArray())
                {
                    _tagIndex.TryRemove(entry.Key, out _);
                }

                string keyPrefix = assetName + ":";
                List<string> variableKeysToRemove = _uaVariables.Keys
                    .Where(k => k.StartsWith(keyPrefix, StringComparison.Ordinal))
                    .ToList();
                foreach (string key in variableKeysToRemove)
                {
                    _uaVariables.TryRemove(key, out _);
                }

                // _uaProperties is keyed by the same "{assetName}:..." variableId as
                // _uaVariables. Prune it here too; otherwise every onboarded property
                // (and the address-space subtree it keeps alive via PropertyState.Parent)
                // leaks for the process lifetime across asset delete/re-create cycles.
                List<string> propertyKeysToRemove = _uaProperties.Keys
                    .Where(k => k.StartsWith(keyPrefix, StringComparison.Ordinal))
                    .ToList();
                foreach (string key in propertyKeysToRemove)
                {
                    _uaProperties.TryRemove(key, out _);
                }

                StopPublishing(assetName);
                RaiseModelChangedEvent(asset.NodeId, ModelChangeStructureVerbMask.NodeDeleted);
            }
            finally
            {
                _assetGate.Release();
            }

            // Release the southbound connection (socket/stream) the driver holds.
            // Dropping only the dictionary reference leaks it until finalization.
            // A connection shared with the registry stays open until its last user
            // releases it. Defensive: a faulty driver must not fail delete.
            if (leaseToRelease != null)
            {
                try
                {
                    await leaseToRelease.ReleaseAsync(a => new ValueTask(a.DisconnectAsync(cancellationToken))).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "Failed to disconnect asset {AssetId} during delete.", disconnectedAssetName);
                }
            }
            else if (assetToDisconnect != null)
            {
                try
                {
                    await assetToDisconnect.DisconnectAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "Failed to disconnect asset {AssetId} during delete.", disconnectedAssetName);
                }
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Onboards a Thing Description into an asset node that was just created for it.
        /// If onboarding fails, the half-built asset is removed again. Otherwise the node
        /// stays in the address space without ever reaching the connected-asset list, so
        /// it is invisible on the dashboard's Assets page yet makes every retry fail with
        /// "already exists". The WoT file in settings/ is never deleted here.
        /// </summary>
        private async Task OnboardNewAssetAsync(NodeState assetNode, string contents)
        {
            try
            {
                await OnboardAssetFromWoTFileAsync(assetNode, contents).ConfigureAwait(false);
            }
            catch
            {
                await RemoveFailedAssetAsync(assetNode).ConfigureAwait(false);
                throw;
            }
        }

        private async Task RemoveFailedAssetAsync(NodeState assetNode)
        {
            string assetName = assetNode.DisplayName.Text;
            try
            {
                ServiceResult removed = await RemoveAssetAsync(assetNode.NodeId, deleteWoTFile: false, CancellationToken.None).ConfigureAwait(false);
                if (ServiceResult.IsBad(removed))
                {
                    Log.Logger.Warning("Could not remove asset [{AssetName}] after it failed to onboard: {Status}", assetName, removed.StatusCode);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Could not remove asset [{AssetName}] after it failed to onboard.", assetName);
            }
        }

        /// <summary>
        /// Deletes a WoT file from the settings folder. When its asset (named after the
        /// Thing Description) is loaded, it is first offboarded through the DeleteAsset
        /// code path, which removes the nodes, disconnects the driver and prunes the tag
        /// state. DeleteAsset itself never touches the settings folder. Returns true when
        /// the file was deleted.
        /// </summary>
        public async Task<bool> UnloadWoTFileAsync(string fileName, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(fileName) || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            {
                return false;
            }

            string path = Path.Combine(Directory.GetCurrentDirectory(), "settings", fileName);
            if (!System.IO.File.Exists(path))
            {
                Log.Logger.Warning("Cannot delete WoT file [{FileName}]: it does not exist.", fileName);
                return false;
            }

            byte[] content = await System.IO.File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);

            // The asset is named after the Thing Description inside the file. Offboard it
            // first when it is loaded; a file that does not parse is simply deleted.
            string assetName = null;
            try
            {
                assetName = ThingDescriptionName(System.IO.File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is JsonException or ServiceResultException)
            {
                Log.Logger.Warning("WoT file [{FileName}] has no valid Thing Description name; deleting the file only.", fileName);
            }

            NodeId assetId = assetName != null ? FindAssetNodeIdByName(assetName) : NodeId.Null;

            if (!assetId.IsNull)
            {
                ServiceResult result = await OnDeleteAssetAsync(SystemContext, null, NodeId.Null, new ArrayOf<Variant>(new[] { Variant.From(assetId) }), new List<Variant>(), cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result))
                {
                    Log.Logger.Warning("Failed to offboard asset [{AssetName}] of WoT file [{FileName}]: {Status}", assetName, fileName, result.StatusCode);
                    return false;
                }
            }

            // DELETE_WOT_FILE_ON_ASSET_DELETE may already have removed it with the asset.
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }

            // The WoT Connectivity registry keeps its own copy of every imported file and
            // rematerializes it - reconnecting its asset - on every startup. Remove it too.
            WotCon.WotRegistryHost registry = WotCon.WotRegistryHost.Current;
            if (registry != null)
            {
                try
                {
                    await registry.RemoveImportedThingAsync(content, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Logger.Warning(ex, "Could not remove the WoT Connectivity registry Thing of WoT file [{FileName}].", fileName);
                }
            }

            Log.Logger.Information("Deleted WoT file [{FileName}] (asset [{AssetName}]).", fileName, assetName);
            return true;
        }

        /// <summary>
        /// Onboards every WoT file in the settings folder whose asset is not loaded yet.
        /// Returns the number onboarded, already loaded, and failed.
        /// </summary>
        public async Task<(int Onboarded, int AlreadyLoaded, int Failed)> OnboardLocalWoTFilesAsync()
        {
            int onboarded = 0, alreadyLoaded = 0, failed = 0;
            foreach (string file in Directory.EnumerateFiles(Path.Combine(Directory.GetCurrentDirectory(), "settings"), "*.jsonld"))
            {
                try
                {
                    string contents = System.IO.File.ReadAllText(file);
                    string assetName = ThingDescriptionName(contents);
                    (bool created, NodeState assetNode) = await CreateAssetNodeAsync(assetName).ConfigureAwait(false);
                    if (!created)
                    {
                        alreadyLoaded++;
                        continue;
                    }

                    await OnboardNewAssetAsync(assetNode, contents).ConfigureAwait(false);
                    TrackSavedWoTFile(assetNode, file);
                    RaiseModelChangedEvent(assetNode.NodeId, ModelChangeStructureVerbMask.NodeAdded);
                    onboarded++;
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "Failed to onboard WoT file: {FileName}", file);
                    failed++;
                }
            }

            return (onboarded, alreadyLoaded, failed);
        }

        // Resolves the NodeId of an asset under the AssetManagement object by its
        // display name. NodeState synchronizes its references, so no lock is needed.
        private NodeId FindAssetNodeIdByName(string assetName)
        {
            if (_assetManagement == null || string.IsNullOrEmpty(assetName))
            {
                return NodeId.Null;
            }

            INodeBrowser browser = _assetManagement.CreateBrowser(SystemContext, null, ReferenceTypeIds.Organizes, true, BrowseDirection.Forward, QualifiedName.Null, null, true);

            for (IReference reference = browser.Next(); reference != null; reference = browser.Next())
            {
                NodeState target = Find(ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris));
                if ((target != null) && (target.DisplayName.Text == assetName))
                {
                    return target.NodeId;
                }
            }

            return NodeId.Null;
        }

        private async ValueTask<ServiceResult> OnDiscoverAssetsAsync(ISystemContext context, MethodState method, NodeId objectId, ArrayOf<Variant> inputArguments, List<Variant> outputArguments, CancellationToken cancellationToken)
        {
            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(context, "DiscoverAssets", mutates: false);
            if (ServiceResult.IsBad(authorized))
            {
                return authorized;
            }

            List<string> allAddresses = new();

            // Hosts of assets already onboarded, and of endpoints already reported in this
            // run. Drivers report onboarded endpoints in their own form (a URI, host:port or
            // a bare gateway), so compare on the host, not the endpoint string.
            HashSet<string> knownHosts = new(StringComparer.OrdinalIgnoreCase);
            foreach (ConnectedAssetInfo asset in GetConnectedAssets())
            {
                string host = GetEndpointHost(asset.Endpoint);
                if (!string.IsNullOrEmpty(host))
                {
                    knownHosts.Add(host);
                }
            }

            try
            {
                foreach (var drv in Program.Drivers.AllDrivers)
                {
                    foreach (string endpoint in await drv.DiscoverAsync(cancellationToken).ConfigureAwait(false))
                    {
                        string host = GetEndpointHost(endpoint);
                        if (!string.IsNullOrEmpty(host) && !knownHosts.Add(host))
                        {
                            Log.Logger.Information("DiscoverAssets skipped endpoint {Endpoint}: already onboarded or discovered.", endpoint);
                            continue;
                        }

                        // WoT-Con 1.1 §Security: endpoints DiscoverAssets reports get the
                        // same endpoint policy as caller-supplied ones, so a driver can't
                        // surface (and a client can't then onboard) a blocked address.
                        if (ServiceResult.IsBad(WotCon.AssetEndpointPolicy.Validate(endpoint, Program.Drivers)))
                        {
                            Log.Logger.Warning("DiscoverAssets dropped endpoint {Endpoint}: rejected by the endpoint policy.", endpoint);
                            continue;
                        }

                        allAddresses.Add(endpoint);
                    }
                }
            }
            catch (Exception ex)
            {
                // Log full exception server-side, return only a generic status to
                // the OPC UA client to avoid leaking internal exception text.
                Log.Logger.Error(ex, "Failed to discover assets");
                return new ServiceResult(StatusCodes.BadTimeout);
            }

            outputArguments[0] = Variant.From(allAddresses.ToArray());

            return ServiceResult.Good;
        }

        private async ValueTask<ServiceResult> OnCreateAssetForEndpointAsync(ISystemContext context, MethodState method, NodeId objectId, ArrayOf<Variant> inputArguments, List<Variant> outputArguments, CancellationToken cancellationToken)
        {
            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(context, "CreateAssetForEndpoint", mutates: true);
            if (ServiceResult.IsBad(authorized))
            {
                return authorized;
            }

            if (string.IsNullOrEmpty(ArgumentAsString(inputArguments, 0)) || string.IsNullOrEmpty(ArgumentAsString(inputArguments, 1)))
            {
                return StatusCodes.BadInvalidArgument;
            }

            string assetName = ArgumentAsString(inputArguments, 0);
            if (!IsSafeAssetName(assetName))
            {
                Log.Logger.Warning("Rejecting CreateAssetForEndpoint: invalid asset name [{AssetName}]", assetName);
                return StatusCodes.BadInvalidArgument;
            }

            string assetEndpoint = ArgumentAsString(inputArguments, 1);
            if (!Program.Drivers.TryGetByUri(assetEndpoint, out var drv))
            {
                return new ServiceResult(StatusCodes.BadNotSupported, new Ua.LocalizedText($"No driver installed for endpoint: {assetEndpoint}"));
            }

            // WoT-Con 1.1 §Security: a caller-chosen endpoint passes the same
            // endpoint policy the binder applies before the server connects to it.
            // Checked before the asset node exists so a rejection leaves nothing behind.
            ServiceResult endpointCheck = WotCon.AssetEndpointPolicy.Validate(assetEndpoint, Program.Drivers);
            if (ServiceResult.IsBad(endpointCheck))
            {
                Log.Logger.Warning("Rejecting CreateAssetForEndpoint: endpoint {Endpoint} violates the endpoint policy.", assetEndpoint);
                return endpointCheck;
            }

            (bool success, NodeState assetNode) = await CreateAssetNodeAsync(assetName, cancellationToken).ConfigureAwait(false);
            if (!success)
            {
                return new ServiceResult(StatusCodes.BadBrowseNameDuplicated, new Ua.LocalizedText(assetNode.NodeId.ToString()));
            }
            else
            {
                outputArguments[0] = assetNode.NodeId;

                string contents;
                try
                {
                    // generate WoT File contents
                    ThingDescription td = await drv.BrowseAndGenerateTDAsync(assetName, assetEndpoint, cancellationToken).ConfigureAwait(false);

                    contents = JsonConvert.SerializeObject(td, Formatting.Indented);
                }
                catch (NotImplementedException ex)
                {
                    // The driver cannot browse this kind of asset; its Thing Description must be provided.
                    await RemoveFailedAssetAsync(assetNode).ConfigureAwait(false);
                    Log.Logger.Information("Cannot browse {Endpoint} for asset {AssetName}: {Reason}", assetEndpoint, assetName, ex.Message);
                    return new ServiceResult(StatusCodes.BadNotImplemented, new Ua.LocalizedText(ex.Message));
                }
                catch
                {
                    // Browsing failed before onboarding started; don't leave the new node behind.
                    await RemoveFailedAssetAsync(assetNode).ConfigureAwait(false);
                    throw;
                }

                await OnboardNewAssetAsync(assetNode, contents).ConfigureAwait(false);

                string settingsPath = Path.Combine(Directory.GetCurrentDirectory(), "settings", assetName + ".jsonld");
                System.IO.File.WriteAllText(settingsPath, contents);
                TrackSavedWoTFile(assetNode, settingsPath);

                RaiseModelChangedEvent(assetNode.NodeId, ModelChangeStructureVerbMask.NodeAdded);

                return ServiceResult.Good;
            }
        }

        private async ValueTask<ServiceResult> OnConnectionTestAsync(ISystemContext context, MethodState method, NodeId objectId, ArrayOf<Variant> inputArguments, List<Variant> outputArguments, CancellationToken cancellationToken)
        {
            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(context, "ConnectionTest", mutates: false);
            if (ServiceResult.IsBad(authorized))
            {
                return authorized;
            }

            if (string.IsNullOrEmpty(ArgumentAsString(inputArguments, 0)))
            {
                return StatusCodes.BadInvalidArgument;
            }

            string endpoint = ArgumentAsString(inputArguments, 0).Trim();

            // Use a TCP probe instead of ICMP. Ping requires CAP_NET_RAW which
            // is not granted to a non-root container by default, so the SDK's
            // hardened image cannot raise raw sockets and would always fail
            // the test. TCP probes also reflect the actual reachability of
            // the OPC UA / Modbus / EIP / S7 service the operator wants to
            // talk to, not just the host's ICMP responder.
            string host = endpoint;
            int port = 0;

            // accept "host", "host:port", "scheme://host:port[/path]"
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out Uri uri))
            {
                host = uri.Host;
                port = uri.IsDefaultPort ? 0 : uri.Port;
            }
            else
            {
                int colon = endpoint.LastIndexOf(':');
                if (colon > 0 && colon < endpoint.Length - 1
                    && int.TryParse(endpoint[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort)
                    && parsedPort > 0 && parsedPort <= 65535)
                {
                    host = endpoint[..colon];
                    port = parsedPort;
                }
            }

            if (port <= 0)
            {
                outputArguments[0] = false;
                outputArguments[1] = $"Connection test to '{endpoint}' rejected: a TCP port is required (e.g. '{endpoint}:4840').";
                Log.Logger.Warning("ConnectionTest rejected: missing port in endpoint {Endpoint}", endpoint);
                return StatusCodes.BadInvalidArgument;
            }

            // WoT-Con 1.1 §Security: the caller chooses this address, so the same
            // endpoint policy as the binder applies and the server must not be
            // usable as a probe against the cloud instance-metadata service.
            if (WotCon.AssetEndpointPolicy.IsAlwaysBlockedHost(host))
            {
                outputArguments[0] = false;
                outputArguments[1] = $"Connection test to '{endpoint}' rejected by the endpoint policy.";
                Log.Logger.Warning("ConnectionTest rejected by endpoint policy: {Endpoint}", endpoint);
                return StatusCodes.BadUserAccessDenied;
            }

            const int probeTimeoutMs = 3000;
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, cancellationToken);
                cts.CancelAfter(probeTimeoutMs);

                await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);

                sw.Stop();
                Log.Logger.Information("TCP probe to {Host}:{Port} successful in {Elapsed} ms.", host, port, sw.ElapsedMilliseconds);
                outputArguments[0] = true;
                outputArguments[1] = $"TCP probe to {host}:{port} successful. Roundtrip time: {sw.ElapsedMilliseconds} ms.";
                return ServiceResult.Good;
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                Log.Logger.Warning("TCP probe to {Host}:{Port} timed out after {Elapsed} ms.", host, port, sw.ElapsedMilliseconds);
                outputArguments[0] = false;
                outputArguments[1] = $"TCP probe to {host}:{port} timed out after {sw.ElapsedMilliseconds} ms.";
                return StatusCodes.BadNotFound;
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log.Logger.Warning(ex, "TCP probe to {Host}:{Port} failed.", host, port);
                outputArguments[0] = false;
                outputArguments[1] = $"TCP probe to {host}:{port} failed: {ex.GetType().Name}.";
                return StatusCodes.BadNotFound;
            }
        }

        /// <summary>The namespace an asset's own nodes and driver-defined types are created in.</summary>
        public static string AssetNamespaceUri(string assetName) => "http://opcfoundation.org/UA/" + assetName + "/";

        /// <summary>
        /// Creates the Thing Description's own namespace and lets its protocol driver
        /// register the structure types its forms define (for example EIP UDTs) there.
        /// Both legacy onboarding and the WoT Connectivity registry call this, so the
        /// types exist whichever of them loads the Thing Description first. Returns false,
        /// registering nothing, when the name is not a safe asset name.
        /// </summary>
        public bool RegisterOwnStructureTypes(ThingDescription td)
        {
            if (td == null || !IsSafeAssetName(td.Name))
            {
                return false;
            }

            AddNamespace(AssetNamespaceUri(td.Name));

            if (Program.Drivers.TryGetByUri(td.Base, out IProtocolDriver driver))
            {
                driver.RegisterStructureTypes(td, this);
            }

            return true;
        }

        public async Task OnboardAssetFromWoTFileAsync(NodeState parent, string contents)
        {
            // parse WoT TD file contents
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(contents.Trim('\uFEFF')); // strip BOM, if present

            // td.Name is caller-controlled (parsed from uploaded JSON-LD) and
            // is later used to build a namespace URI, the _assets / _tags
            // dictionary keys, and the file path written by
            // OnCreateAssetForEndpoint. Reject path-traversal attempts up front
            // so we never touch the filesystem with an unsafe value.
            if (td == null || !IsSafeAssetName(td.Name))
            {
                Log.Logger.Warning("Rejecting WoT onboarding: invalid Thing Description name [{Name}]", td?.Name);
                throw new ServiceResultException(StatusCodes.BadInvalidArgument, "Invalid Thing Description name.");
            }

            await LoadNamespacesFromThingDescriptionAsync(td).ConfigureAwait(false);

            // add the Thing Description's own namespace and let its protocol driver register
            // any structure types (e.g. EIP UDTs) before we create variables that reference them
            RegisterOwnStructureTypes(td);
            await EnsureNamespaceMetadataAsync(AssetNamespaceUri(td.Name)).ConfigureAwait(false);

            byte unitId = 1;
            bool requiresEventConnection = td.Events?.Count > 0;
            if (requiresEventConnection || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISABLE_ASSET_CONNECTION_TEST")))
            {
                unitId = await AssetConnectionTestAsync(td).ConfigureAwait(false);
            }

            await AttachEventingAssetAsync(td.Name, parent).ConfigureAwait(false);

            // create nodes for each TD property
            if ((td.Properties != null) && (td.Properties.Count > 0))
            {
                foreach (KeyValuePair<string, Property> property in td.Properties)
                {
                    if ((property.Value.Forms != null) && (property.Value.Forms.Length > 0))
                    {
                        foreach (object form in property.Value.Forms)
                        {
                            try
                            {
                                await AddNodeForWoTFormAsync(parent, td, property, form, td.Name, unitId).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Log.Logger.Error(ex, "Failed to add node for WoT form: {PropertyKey}", property.Key);
                            }
                        }
                    }
                    else
                    {
                        await AddConstantPropertyAsync(parent, td, property).ConfigureAwait(false);
                    }
                }
            }

            await AddActionsFromWoTFileAsync(parent, td).ConfigureAwait(false);

            await AddNodesForWoTEventsAsync(parent, td, unitId).ConfigureAwait(false);

            AttachObservableAsset(td.Name);

            _ = Task.Run(() => ReadAssetTagsAsync(td.Name));

            // The asset's WoTFile serves the Thing Description it runs to Open in Read mode
            // until the settings file it is saved to is registered (TrackSavedWoTFile).
            if (_fileManagers != null && _fileManagers.TryGetValue(parent.NodeId, out FileManager fileManager))
            {
                fileManager.SetContents(contents);
            }

            RaiseModelChangedEvent(parent.NodeId, ModelChangeStructureVerbMask.NodeAdded);

            Log.Logger.Information($"Successfully parsed WoT file for asset: {td.Name}");
        }

        /// <summary>
        /// Imports a Thing Description supplied by the diagnostics UI. It derives a
        /// safe asset name from the uploaded file name, creates the asset node and
        /// parses the Thing Description through the same onboarding path used for
        /// assets created over OPC UA and for files loaded from the local settings
        /// folder (<see cref="OnboardAssetFromWoTFileAsync"/>), then persists the
        /// file to the settings folder so it survives a restart and appears in the
        /// WoT file list. Returns the persisted settings file name.
        /// </summary>
        public async Task<string> ImportWoTFileAsync(string fileName, string contents)
        {
            if (string.IsNullOrWhiteSpace(contents))
            {
                throw new ArgumentException("The Thing Description file is empty.", nameof(contents));
            }

            // The asset (and its settings file) is always named after the Thing Description.
            string assetName = ThingDescriptionName(contents);

            (bool created, NodeState assetNode) = await CreateAssetNodeAsync(assetName).ConfigureAwait(false);
            if (!created)
            {
                throw new InvalidOperationException($"An asset named '{assetName}' already exists.");
            }

            await OnboardNewAssetAsync(assetNode, contents).ConfigureAwait(false);

            // Persist to the settings folder so the import survives a restart and
            // appears in the WoT file list served by the diagnostics dashboard.
            string settingsFileName = assetName + ".jsonld";
            string settingsPath = Path.Combine(Directory.GetCurrentDirectory(), "settings", settingsFileName);
            File.WriteAllText(settingsPath, contents);
            TrackSavedWoTFile(assetNode, settingsPath);

            Log.Logger.Information("Imported WoT file [{FileName}] as asset [{AssetName}]", fileName, assetName);

            return settingsFileName;
        }

        /// <summary>
        /// Registers the settings file an asset's Thing Description is saved to with the
        /// asset's WoTFile, so Open in Read mode serves the version last saved there -
        /// including runtime changes to it - rather than the one first uploaded.
        /// </summary>
        private void TrackSavedWoTFile(NodeState assetNode, string settingsPath)
        {
            if (_fileManagers != null && _fileManagers.TryGetValue(assetNode.NodeId, out FileManager fileManager))
            {
                fileManager.SetContentsFile(settingsPath);
            }
        }

        // Synchronous, for IProtocolDriver.RegisterStructureTypes; asynchronous callers
        // await AddPredefinedNodeAsync instead.
        public void AddPredefinedNodePublic(NodeState node)
        {
            AddNode(node);
        }

        /// <summary>
        /// Gives a namespace registered at runtime its NamespaceMetadata Object under
        /// Server/Namespaces. Browse checks the namespace's default permissions without
        /// awaiting, and while another node manager (for example the WoT Connectivity
        /// registry) has linked metadata the server has not resolved yet, a namespace
        /// without its own metadata cannot be answered that way: every browse of a node
        /// referencing it fails with BadWouldBlock, so the asset showed no children.
        /// <para>
        /// Linking the new metadata drops the server's namespace metadata cache, which is
        /// rebuilt only by the next asynchronous lookup. Since SDK 2.0.3, every browse of a
        /// node in another namespace (e.g. a new asset under AssetManagement) failed with
        /// BadWouldBlock until such a lookup came in. The lookup below rebuilds the cache.
        /// </para>
        /// </summary>
        public async Task EnsureNamespaceMetadataAsync(string namespaceUri, CancellationToken cancellationToken = default)
        {
            IConfigurationNodeManager configuration = Server?.ConfigurationNodeManager;
            if (configuration == null || string.IsNullOrWhiteSpace(namespaceUri) || Server.NamespaceUris.GetIndex(namespaceUri) < 0)
            {
                return;
            }

            try
            {
                if (await configuration.CreateNamespaceMetadataStateAsync(namespaceUri, cancellationToken).ConfigureAwait(false) == null)
                {
                    Log.Logger.Warning("Could not create the NamespaceMetadata of {NamespaceUri}; browsing its nodes may fail.", namespaceUri);
                }

                await configuration.GetNamespaceMetadataStateAsync(namespaceUri, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Warning(ex, "Could not create the NamespaceMetadata of {NamespaceUri}; browsing its nodes may fail.", namespaceUri);
            }
        }

        private void AddNamespace(string namespaceUri)
        {
            if (string.IsNullOrWhiteSpace(namespaceUri))
            {
                throw new ArgumentNullException(nameof(namespaceUri));
            }

            NamespaceTable serverNSTable = Server.NamespaceUris;

            lock (_namespaceLock)
            {
                int index = serverNSTable.GetIndex(namespaceUri);
                if (index >= 0)
                {
                    // already added
                    return;
                }

                List<string> nodeManagerNSTable = NamespaceUris.ToList();

                serverNSTable.Append(namespaceUri);
                nodeManagerNSTable.Add(namespaceUri);

                // update the table used by this NodeManager
                SetNamespaces(nodeManagerNSTable.ToArray());

                // register the new URI with the MasterNodeManager
                Server.NodeManager.RegisterNamespaceManager(namespaceUri, (IAsyncNodeManager)this);
            }

            if (Server.ServerObject != null)
            {
                // SDK 2.0.0 removed ICoreNodeManager.DataLock, which used to guard these
                // writes to nodes owned by the core node manager, and exposes no public
                // replacement. Reads are unaffected: NamespaceArray is now served by
                // ServerInternalData.OnReadNamespaceArray, which returns a copy of the
                // live namespace table, so readers never observe a partial update here.
                // These writes still matter for subscribers, which are notified through
                // the change masks and the UrisVersion bump below. Serialise them on the
                // namespace lock, taken separately (never nested inside the lock above).
                lock (_namespaceLock)
                {
                    // update the NamespaceArray variable with the new list of namespaces
                    var nsArrayVar = Server.ServerObject.NamespaceArray;
                    if (nsArrayVar != null)
                    {
                        nsArrayVar.Value = Server.NamespaceUris.ToArray();
                        nsArrayVar.Timestamp = DateTime.UtcNow;
                        nsArrayVar.StatusCode = StatusCodes.Good;
                        nsArrayVar.ClearChangeMasks(SystemContext, false);
                    }

                    // update the URIs version variable to trigger client updates of the namespace array
                    var uvVar = Server.ServerObject.UrisVersion;
                    if (uvVar != null)
                    {
                        uvVar.Value = (uint)DateTime.UtcNow.Ticks;
                        uvVar.Timestamp = DateTime.UtcNow;
                        uvVar.StatusCode = StatusCodes.Good;
                        uvVar.ClearChangeMasks(SystemContext, false);
                    }

                    // ensure changes propagate
                    Server.ServerObject.ClearChangeMasks(SystemContext, true);
                }
            }
        }

        /// <summary>
        /// Returns the value of a constant property and the DataType of its Variable, or false when they do not match.
        /// </summary>
        internal static bool TryGetConstant(Property property, out NodeId dataType, out bool isArray, out object value)
        {
            dataType = WotTypeMapping.ToDataType(property);
            isArray = !property.IsTypeAbsent && property.Type == TypeEnum.Array && property.Const is JArray;
            bool isUntypedScalar = property.IsTypeAbsent && property.Const is not JToken;
            if ((dataType == DataTypeIds.BaseDataType && !isUntypedScalar) || (dataType == DataTypeIds.String && !isArray && property.Const is JToken))
            {
                // Table 14 has no mapping for objects and for arrays without an items type: expose their JSON text
                dataType = DataTypeIds.String;
                isArray = false;
                value = property.Const.ToString();
                return true;
            }

            return WotTypeMapping.TryConvert(property.Const, dataType, out value);
        }

        private async Task AddConstantPropertyAsync(NodeState parent, ThingDescription td, KeyValuePair<string, Property> property)
        {
            ushort assetNamespaceIndex = (ushort)Server.NamespaceUris.GetIndex("http://opcfoundation.org/UA/" + td.Name + "/");

            // check for constant
            if (property.Value.Const != null)
            {
                // create a variable with the constant value
                if (!TryGetConstant(property.Value, out NodeId dataType, out bool isArray, out object value))
                {
                    // One bad constant must not keep the rest of the asset from being onboarded.
                    Log.Logger.Error("The constant value of property {PropertyKey} of asset {AssetName} does not match its type {PropertyType}, so it is left out", property.Key, td.Name, property.Value.Type);
                    return;
                }

                BaseDataVariableState variable = _nodeFactory.CreateVariable(parent, property.Key, dataType, assetNamespaceIndex, false, value);
                if (isArray)
                {
                    variable.ValueRank = ValueRanks.OneDimension;
                }

                await AddPredefinedNodeAsync(variable).ConfigureAwait(false);
                _uaVariables.TryAdd($"{td.Name}:{property.Key}", variable);
                PublishConstant(td.Name, variable);
            }
        }

        private async Task AddActionsFromWoTFileAsync(NodeState parent, ThingDescription td)
        {
            ushort assetNamespaceIndex = (ushort)Server.NamespaceUris.GetIndex("http://opcfoundation.org/UA/" + td.Name + "/");

            // create nodes for each TD action
            if ((td.Actions != null) && (td.Actions.Count > 0))
            {
                foreach (KeyValuePair<string, TDAction> action in td.Actions)
                {
                    MethodState method = _nodeFactory.CreateMethod(parent, action.Key, assetNamespaceIndex);
                    method.OnCallMethod2Async = OnTDActionCalledAsync;

                    if ((action.Value.Input != null) && (action.Value.Input.Properties != null) && (action.Value.Input.Properties.Count > 0))
                    {
                        // create expanded node IDs, names and descriptions for each input argument type
                        ExpandedNodeId[] inputArgumentTypes = new ExpandedNodeId[action.Value.Input.Properties.Count];
                        string[] inputArguentNames = new string[action.Value.Input.Properties.Count];

                        for (int i = 0; i < action.Value.Input.Properties.Count; i++)
                        {
                            inputArguentNames[i] = action.Value.Input.Properties.ElementAt(i).Key;

                            inputArgumentTypes[i] = WotTypeMapping.ToArgumentDataType(action.Value.Input.Properties.ElementAt(i).Value);
                        }

                        method.InputArguments = _nodeFactory.CreateMethodArguments(method, inputArguentNames, inputArguentNames, inputArgumentTypes, true);
                    }

                    if ((action.Value.Output != null) && (action.Value.Output.Properties != null) && (action.Value.Output.Properties.Count > 0))
                    {
                        // create expanded node IDs, names and descriptions for each output argument type
                        ExpandedNodeId[] outputArgumentTypes = new ExpandedNodeId[action.Value.Output.Properties.Count];
                        string[] outputArgumentNames = new string[action.Value.Output.Properties.Count];

                        for (int i = 0; i < action.Value.Output.Properties.Count; i++)
                        {
                            outputArgumentNames[i] = action.Value.Output.Properties.ElementAt(i).Key;

                            outputArgumentTypes[i] = WotTypeMapping.ToArgumentDataType(action.Value.Output.Properties.ElementAt(i).Value);
                        }

                        method.OutputArguments = _nodeFactory.CreateMethodArguments(method, outputArgumentNames, outputArgumentNames, outputArgumentTypes, false, true);
                    }

                    // check if there are any specified forms for the action
                    if ((action.Value.Forms != null) && (action.Value.Forms.Length > 0))
                    {
                        List<GenericForm> methodForms = new();
                        foreach (object form in action.Value.Forms)
                        {
                            GenericForm genericForm = JsonConvert.DeserializeObject<GenericForm>(form.ToString());
                            methodForms.Add(genericForm);
                        }

                        method.Handle = methodForms;
                    }

                    parent.AddChild(method);
                    await AddPredefinedNodeAsync(method).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Creates OPC UA variables for a Thing Description's event affordances.
        /// <para>
        /// Push-oriented bindings describe their values as events rather than as
        /// readable properties. The W3C WoT LoRaWAN binding is explicit about
        /// this: a LoRaWAN device transmits on its own schedule, so "a consumer
        /// does not poll a sensor on demand; instead it subscribes to uplinks",
        /// and the binding therefore "models uplink values as WoT events, not
        /// readable properties".
        /// </para>
        /// <para>
        /// Each such event still carries exactly one decoded value, which maps
        /// cleanly onto a single OPC UA variable. Rather than duplicating the
        /// node-creation logic, every event affordance is projected onto the
        /// equivalent <see cref="Property"/> and pushed through the same
        /// <see cref="AddNodeForWoTFormAsync"/> path the property affordances use, so
        /// type mapping, complex types and tag creation behave identically.
        /// </para>
        /// </summary>
        private async Task AddNodesForWoTEventsAsync(NodeState assetFolder, ThingDescription td, byte unitId)
        {
            if ((td.Events == null) || (td.Events.Count == 0))
            {
                return;
            }

            // An eventing asset (OPC A&E) delivers its events as a push stream
            // through the Alarms folder created by AttachEventingAsset, and its
            // driver has no pollable tag to offer. Projecting those events onto
            // variables as well would both duplicate them in the address space
            // and fault on every form, so only non-eventing assets — such as
            // LoRaWAN, whose binding models sensor readings as events rather
            // than properties — take the variable path.
            if (_assets.TryGetValue(td.Name, out IAsset asset) && asset is IEventingAsset)
            {
                return;
            }

            foreach (KeyValuePair<string, TDEvent> tdEvent in td.Events)
            {
                if ((tdEvent.Value?.Forms == null) || (tdEvent.Value.Forms.Length == 0))
                {
                    continue;
                }

                Property property = ProjectEventOntoProperty(tdEvent.Value);

                foreach (object form in tdEvent.Value.Forms)
                {
                    try
                    {
                        await AddNodeForWoTFormAsync(assetFolder, td, new KeyValuePair<string, Property>(tdEvent.Key, property), form, td.Name, unitId).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error(ex, "Failed to add node for WoT event: {EventKey}", tdEvent.Key);
                    }
                }
            }
        }

        /// <summary>
        /// Projects an event affordance onto the property shape the node-creation
        /// path expects. The event's <c>data</c> schema describes what the value
        /// means, so its type and OPC UA mapping hints are lifted from there.
        /// </summary>
        private static Property ProjectEventOntoProperty(TDEvent tdEvent)
        {
            Property property = new()
            {
                // An event value is pushed by the device and cannot be written
                // back through this binding.
                ReadOnly = true,
                Observable = true,
                Forms = tdEvent.Forms,
                IsTypeAbsent = true
            };

            if (tdEvent.Data is null)
            {
                return property;
            }

            // The data schema is a plain JSON schema object; read the same
            // mapping hints a property would carry.
            try
            {
                JObject data = JObject.FromObject(tdEvent.Data);

                if (data["type"] is JToken type && Enum.TryParse(type.ToString(), true, out TypeEnum parsed))
                {
                    property.Type = parsed;
                }

                property.OpcUaNodeId = data["uav:mapToNodeId"]?.ToString();
                property.OpcUaType = data["uav:mapToType"]?.ToString();
                property.OpcUaFieldPath = data["uav:mapByFieldPath"]?.ToString();
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to read the data schema of a WoT event; falling back to defaults.");
            }

            return property;
        }

        /// <summary>
        /// A variable for an <c>array</c> property: a one-dimensional array of the element
        /// type its <c>items</c> schema or <c>uav:mapToType</c> names, sized by <c>maxItems</c> when it is given.
        /// </summary>
        private BaseDataVariableState CreateArrayVariable(NodeState parent, string name, Property property, ushort namespaceIndex)
        {
            NodeId elementType = WotTypeMapping.ToDataType(property);

            // An array of structures takes the structure's DataType from opcua:type.
            if (property.Items?.Type == TypeEnum.Object && !string.IsNullOrEmpty(property.OpcUaType)
                && Find(ExpandedNodeId.ToNodeId(ParseExpandedNodeId(property.OpcUaType), Server.NamespaceUris)) is DataTypeState structureType)
            {
                elementType = structureType.NodeId;
            }
            else if (property.Items?.Type != TypeEnum.Object && TryGetCoreScalarDataType(property.OpcUaType, out NodeId mappedType))
            {
                elementType = mappedType;
            }

            BaseDataVariableState variable = _nodeFactory.CreateVariable(parent, name, elementType, namespaceIndex, !property.ReadOnly);
            variable.ValueRank = ValueRanks.OneDimension;
            if (property.MaxItems is int length && length > 0)
            {
                variable.ArrayDimensions = new ArrayOf<uint>(new[] { (uint)length });
            }

            return variable;
        }

        /// <summary>
        /// Creates and registers the variable for a WoT property the first time
        /// one of its forms is processed. A property with several forms (one per
        /// operation) maps onto a single OPC UA variable, so later forms reuse it.
        /// </summary>
        private async Task AddVariableOnceAsync(string variableId, Func<BaseDataVariableState> create)
        {
            if (_uaVariables.ContainsKey(variableId))
            {
                return;
            }

            BaseDataVariableState variable = create();
            _uaVariables[variableId] = variable;
            await AddPredefinedNodeAsync(variable).ConfigureAwait(false);
        }

        private async Task AddNodeForWoTFormAsync(NodeState assetFolder, ThingDescription td, KeyValuePair<string, Property> property, object form, string assetId, byte unitId)
        {
            string variableId;
            string variableName;
            if (string.IsNullOrEmpty(property.Value.OpcUaNodeId))
            {
                variableId = $"{assetId}:{property.Key}";
                variableName = property.Key;
            }
            else
            {
                variableId = $"{assetId}:{property.Value.OpcUaNodeId}";
                variableName = property.Value.OpcUaNodeId.Substring(property.Value.OpcUaNodeId.IndexOf("=") + 1);
            }

            ushort assetNamespaceIndex = (ushort)Server.NamespaceUris.GetIndex("http://opcfoundation.org/UA/" + td.Name + "/");

            string fieldPath = string.Empty;

            // create an OPC UA variable optionally with a specified type.
            if (property.Value.Type == TypeEnum.Array)
            {
                // An array property becomes a one-dimensional array of its element type.
                await AddVariableOnceAsync(variableId, () => CreateArrayVariable(assetFolder, variableName, property.Value, assetNamespaceIndex)).ConfigureAwait(false);
            }
            else if (string.IsNullOrEmpty(property.Value.OpcUaFieldPath) && TryGetCoreScalarDataType(property.Value.OpcUaType, out NodeId coreDataType))
            {
                // A built-in DataType of the OPC UA base namespace, such as Boolean or Double.
                await AddVariableOnceAsync(variableId, () => _nodeFactory.CreateVariable(assetFolder, variableName, coreDataType, assetNamespaceIndex, !property.Value.ReadOnly)).ConfigureAwait(false);
            }
            else if (!string.IsNullOrEmpty(property.Value.OpcUaType))
            {
                string[] opcuaTypeParts = property.Value.OpcUaType.Split(['=', ';']);
                if ((opcuaTypeParts.Length > 3) && (opcuaTypeParts[0] == "nsu") && (opcuaTypeParts[2] == "i" || opcuaTypeParts[2] == "s"))
                {
                    string namespaceURI = opcuaTypeParts[1];
                    if (IsModelLoaded(namespaceURI))
                    {
                        DataTypeState dataType = Find(ExpandedNodeId.ToNodeId(ParseExpandedNodeId(property.Value.OpcUaType), Server.NamespaceUris)) as DataTypeState;

                        // check if this variable is part of a complex type and we need to load the complex type first and then assign a part of it to the new variable.
                        if (!string.IsNullOrEmpty(property.Value.OpcUaFieldPath))
                        {
                            // Check if the type is an ObjectType (not a DataType/StructureDefinition)
                            BaseObjectTypeState objectType = Find(ExpandedNodeId.ToNodeId(ParseExpandedNodeId(property.Value.OpcUaType), Server.NamespaceUris)) as BaseObjectTypeState;
                            if (objectType != null)
                            {
                                // Object type path: instantiate the object type once, then map WoT properties to child variables

                                // Check if we already created this object instance for a previous field
                                BaseObjectState objectInstance;
                                NodeState childVariable = null;
                                // This node manager creates the instance itself (AddPredefinedNodeAsync
                                // below), so look it up locally. FindNodeInAddressSpace is obsolete
                                // in SDK 2.0.0 and points at the async master node manager, which
                                // would route a lookup for a node we own through the server.
                                var existingNode = Find(new NodeId(variableId, assetNamespaceIndex));
                                if (existingNode == null)
                                {
                                    // Give the object instance the same asset-namespaced NodeId
                                    // (variableId) the lookup above expects, so a second field
                                    // mapped onto the same object reuses this instance instead of
                                    // creating a duplicate in the EdgeTranslator namespace.
                                    objectInstance = _nodeFactory.CreateObject(assetFolder, variableName, ParseExpandedNodeId(property.Value.OpcUaType), assetNamespaceIndex, variableId);
                                    await AddPredefinedNodeAsync(objectInstance).ConfigureAwait(false);
                                }
                                else
                                {
                                    objectInstance = existingNode as BaseObjectState;
                                }

                                // Instantiate a child variable underneath the object instance
                                childVariable = await InstantiateObjectTypeChildAsync(objectInstance, objectType, assetNamespaceIndex, variableName, property.Value.OpcUaFieldPath, !property.Value.ReadOnly).ConfigureAwait(false);
                                if (childVariable != null)
                                {
                                    // variableId names the object instance, which several fields
                                    // can share. Key later children by their own name, or their
                                    // tags would update the first child instead and this child
                                    // would never change after its initial value.
                                    NodeState registered = _uaVariables.TryGetValue(variableId, out BaseDataVariableState registeredVariable)
                                        ? registeredVariable
                                        : _uaProperties.GetValueOrDefault(variableId);
                                    if (registered != null && !ReferenceEquals(registered, childVariable))
                                    {
                                        variableId = $"{variableId}/{childVariable.BrowseName.Name}";
                                    }

                                    if (!_uaVariables.ContainsKey(variableId) && !_uaProperties.ContainsKey(variableId))
                                    {
                                        if (childVariable is BaseDataVariableState)
                                        {
                                            _uaVariables[variableId] = childVariable as BaseDataVariableState;
                                        }
                                        else
                                        {
                                            _uaProperties[variableId] = childVariable as PropertyState;
                                        }
                                    }

                                    fieldPath = property.Value.OpcUaFieldPath;
                                }
                            }
                            else if (TryGetStructureDefinition(dataType, out StructureDefinition structureDefinition))
                            {
                                // Data Structure type path: instantiate a new extension object once, then map WoT properties to fields
                                NodeId defaultBinaryEncodingId = GetDefaultBinaryEncodingId(dataType);
                                if (defaultBinaryEncodingId.IsNull)
                                {
                                    throw new InvalidOperationException($"No 'Default Binary' encoding found for DataType {dataType.BrowseName} ({dataType.NodeId}).");
                                }

                                // ExtensionObject is an immutable struct in SDK 2.0.0 and
                                // ServiceMessageContext takes its Factory via the constructor, so
                                // encode the body first and build the extension object from it.
                                using BinaryEncoder encoder = new(new ServiceMessageContext(Program.Telemetry, Server.Factory)
                                {
                                    NamespaceUris = Server.NamespaceUris
                                });

                                foreach (StructureField field in structureDefinition.Fields)
                                {
                                    EncodeField(encoder, field, null);

                                    if (field.Name == property.Value.OpcUaFieldPath)
                                    {
                                        // capture the field path to make sure we can identify the tag during data updates
                                        fieldPath = field.Name;
                                    }
                                }

                                ExtensionObject complexTypeInstance = new(defaultBinaryEncodingId, new ByteString(encoder.CloseAndReturnBuffer()));

                                // check if we are creating this variable for the first time, or if it's already been created as part of a previous field mapping for this asset
                                if (!_uaVariables.ContainsKey(variableId))
                                {
                                    BaseDataVariableState variable = _nodeFactory.CreateVariable(assetFolder, variableName, dataType.NodeId, assetNamespaceIndex, !property.Value.ReadOnly, complexTypeInstance);
                                    _uaVariables[variableId] = variable;
                                    await AddPredefinedNodeAsync(variable).ConfigureAwait(false);
                                }
                            }
                            else
                            {
                                // OPC UA type info not found, use the WoT type
                                await AddVariableOnceAsync(variableId, () => _nodeFactory.CreateVariable(assetFolder, variableName, WotTypeMapping.ToDataType(property.Value), assetNamespaceIndex, !property.Value.ReadOnly)).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            // No field path — check if it's a structure type that needs an initialized ExtensionObject, or a simple built-in type.
                            if (dataType == null)
                            {
                                // The namespace is known but holds no such DataType: neither a loaded companion
                                // model nor the protocol driver (RegisterStructureTypes) defines this mapping type.
                                throw new InvalidOperationException(
                                    $"uav:mapToType '{property.Value.OpcUaType}' names a DataType that does not exist. Neither a loaded companion model nor the protocol driver for '{td.Base}' defines it.");
                            }

                            if (TryGetStructureDefinition(dataType, out StructureDefinition structDef))
                            {
                                NodeId defaultBinaryEncodingId = GetDefaultBinaryEncodingId(dataType);
                                if (defaultBinaryEncodingId.IsNull)
                                {
                                    throw new InvalidOperationException($"No 'Default Binary' encoding found for DataType {dataType.BrowseName} ({dataType.NodeId}).");
                                }

                                using BinaryEncoder encoder = new(new ServiceMessageContext(Program.Telemetry, Server.Factory) {
                                    NamespaceUris = Server.NamespaceUris
                                });

                                foreach (StructureField field in structDef.Fields)
                                {
                                    EncodeField(encoder, field, null);
                                }

                                ExtensionObject complexTypeInstance = new(defaultBinaryEncodingId, new ByteString(encoder.CloseAndReturnBuffer()));

                                await AddVariableOnceAsync(variableId, () => _nodeFactory.CreateVariable(assetFolder, variableName, dataType.NodeId, assetNamespaceIndex, !property.Value.ReadOnly, complexTypeInstance)).ConfigureAwait(false);
                            }
                            else
                            {
                                // it's an OPC UA built-in type
                                await AddVariableOnceAsync(variableId, () => _nodeFactory.CreateVariable(assetFolder, variableName, dataType.NodeId, assetNamespaceIndex, !property.Value.ReadOnly)).ConfigureAwait(false);
                            }
                        }
                    }
                    else
                    {
                        // no namespace info, use the WoT type
                        await AddVariableOnceAsync(variableId, () => _nodeFactory.CreateVariable(assetFolder, variableName, WotTypeMapping.ToDataType(property.Value), assetNamespaceIndex, !property.Value.ReadOnly)).ConfigureAwait(false);
                    }
                }
                else
                {
                    // can't parse type info, use the WoT type
                    await AddVariableOnceAsync(variableId, () => _nodeFactory.CreateVariable(assetFolder, variableName, WotTypeMapping.ToDataType(property.Value), assetNamespaceIndex, !property.Value.ReadOnly)).ConfigureAwait(false);
                }
            }
            else
            {
                // no mapping to an OPC UA type: the WoT type selects the DataType (OPC 10100-1, Table 14)
                await AddVariableOnceAsync(variableId, () => _nodeFactory.CreateVariable(assetFolder, variableName, WotTypeMapping.ToDataType(property.Value), assetNamespaceIndex, !property.Value.ReadOnly)).ConfigureAwait(false);
            }

            // The property's description, such as the PLC comment a driver's browse found, documents its
            // variable. A field-path mapping shares its variable with other properties, so it does not.
            if (string.IsNullOrEmpty(property.Value.OpcUaFieldPath)
                && !string.IsNullOrWhiteSpace(property.Value.Description)
                && _uaVariables.TryGetValue(variableId, out BaseDataVariableState described)
                && described.Description is not { Text.Length: > 0 })
            {
                described.Description = new Ua.LocalizedText(property.Value.Description);
            }

            // check if we need to create a new asset first
            if (!_tags.ContainsKey(assetId))
            {
                _tags.GetOrAdd(assetId, _ => new List<AssetTag>());
            }

            AddTag(td, form, assetId, unitId, variableId, fieldPath);
        }

        private NodeId GetDefaultBinaryEncodingId(DataTypeState dataType)
        {
            var refs = new List<IReference>();
            dataType.GetReferences(SystemContext, refs, ReferenceTypeIds.HasEncoding, isInverse: false);

            foreach (var r in refs)
            {
                var targetId = ExpandedNodeId.ToNodeId(r.TargetId, SystemContext.NamespaceUris);
                var targetNode = Find(targetId);

                if (targetNode?.BrowseName.Name == "Default Binary")
                {
                    return targetNode.NodeId;
                }
            }

            return NodeId.Null;
        }

        // DataTypeDefinition is an ExtensionObject whose Body property became obsolete in
        // SDK 2.0.0 in favour of the type-safe TryGetValue<T> accessor. Centralised here
        // because the structure definition is needed on several node-creation paths.
        private bool TryGetStructureDefinition(DataTypeState dataType, out StructureDefinition structureDefinition)
        {
            structureDefinition = null;

            if (dataType == null || dataType.DataTypeDefinition.IsNull)
            {
                return false;
            }

            if (!dataType.DataTypeDefinition.TryGetValue(out StructureDefinition definition, Server.MessageContext))
            {
                return false;
            }

            structureDefinition = definition;

            return structureDefinition != null && structureDefinition.Fields.Count > 0;
        }

        private void AddTag(ThingDescription td, object form, string assetId, byte unitId, string variableId, string fieldPath)
        {
            if (!Program.Drivers.TryGetByUri(td.Base, out var drv))
            {
                throw new Exception($"No driver installed for base URI: {td.Base}");
            }

            NodeId mappedNodeId;
            BaseVariableState mappedVariable;
            if (_uaVariables.TryGetValue(variableId, out BaseDataVariableState mappedVar))
            {
                mappedVariable = mappedVar;
            }
            else
            {
                mappedVariable = _uaProperties[variableId];
            }

            mappedNodeId = mappedVariable.NodeId;

            string mappedExpandedNodeId = NodeId.ToExpandedNodeId(mappedNodeId, Server.NamespaceUris).ToString();

            AssetTag tag = drv.CreateTag(td, form, assetId, unitId, variableId, mappedExpandedNodeId, fieldPath);
            _tags[assetId].Add(tag);

            // Maintain the NodeId -> (asset, tag) reverse index so OnReadValue /
            // OnWriteValue can resolve tags in O(1).
            _tagIndex[mappedNodeId] = (assetId, tag);

            ApplyHistoryAccess(assetId, tag, mappedVariable);
        }

        private async Task<byte> AssetConnectionTestAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            if (!Program.Drivers.TryGetByUri(td.Base, out var drv))
            {
                throw new Exception($"No driver installed for base URI: {td.Base}");
            }

            // Assets with events get a connection of their own: their event subscription
            // is started and stopped here, which must not affect registry listeners.
            if (td.Events?.Count > 0)
            {
                AssetConnection ownConnection = await drv.CreateAndConnectAssetAsync(td, cancellationToken).ConfigureAwait(false);

                _assets[td.Name] = ownConnection.Asset;

                return ownConnection.UnitId;
            }

            // Share the connection with the registry's copy of this Thing: many devices
            // accept only one connection, so a second one would be refused.
            SharedAssetConnections.Lease lease = SharedAssetConnections.Instance.Acquire(drv, td);
            AssetConnection connection;
            try
            {
                connection = await lease.Connect.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await lease.ReleaseAsync(a => new ValueTask(a.DisconnectAsync(CancellationToken.None))).ConfigureAwait(false);
                throw;
            }

            _assets[td.Name] = connection.Asset;
            if (_assetLeases.TryGetValue(td.Name, out SharedAssetConnections.Lease previous))
            {
                _assetLeases[td.Name] = lease;
                await previous.ReleaseAsync(a => new ValueTask(a.DisconnectAsync(CancellationToken.None))).ConfigureAwait(false);
            }
            else
            {
                _assetLeases[td.Name] = lease;
            }

            return connection.UnitId;
        }

        private async Task AttachEventingAssetAsync(string assetId, NodeState assetNode)
        {
            if (!_assets.TryGetValue(assetId, out IAsset asset) || asset is not IEventingAsset eventingAsset)
            {
                return;
            }

            string namespaceUri = "http://opcfoundation.org/UA/" + assetId + "/";
            ushort namespaceIndex = (ushort)Server.NamespaceUris.GetIndexOrAppend(namespaceUri);
            BaseObjectState source = _nodeFactory.CreateObject(assetNode as BaseObjectState, "Alarms", ObjectTypeIds.BaseObjectType, namespaceIndex, assetId + "_Alarms");
            source.EventNotifier = EventNotifiers.SubscribeToEvents;
            await AddPredefinedNodeAsync(source).ConfigureAwait(false);
            _eventSources[assetId] = source;

            AlarmProjectionQueue projectionQueue = CreateAlarmProjectionQueue(assetId);

            EventHandler<AlarmEvent> handler = (_, alarm) =>
            {
                if (alarm != null)
                {
                    projectionQueue.Channel.Writer.TryWrite(alarm);
                }
            };

            try
            {
                eventingAsset.AlarmReceived += handler;
                _eventSubscriptions[assetId] = (eventingAsset, handler);
                eventingAsset.StartEventSubscription();
            }
            catch
            {
                eventingAsset.AlarmReceived -= handler;
                _eventSubscriptions.TryRemove(assetId, out _);
                StopAlarmProjectionQueue(assetId);
                throw;
            }
        }

        internal const int AlarmQueueCapacity = 512;

        internal static Channel<AlarmEvent> CreateAlarmChannel(string assetId)
        {
            int droppedAlarms = 0;

            // TryWrite also succeeds when a full channel drops the alarm, so only the callback knows about it
            return Channel.CreateBounded<AlarmEvent>(
                new BoundedChannelOptions(AlarmQueueCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropWrite
                },
                _ =>
                {
                    int dropped = Interlocked.Increment(ref droppedAlarms);
                    if (dropped == 1 || dropped % 100 == 0)
                    {
                        Log.Logger.Warning(
                            "Dropped an alarm of asset {AssetId} because its projection queue is full. Total dropped={DroppedCount}.",
                            assetId,
                            dropped);
                    }
                });
        }

        private AlarmProjectionQueue CreateAlarmProjectionQueue(string assetId)
        {
            Channel<AlarmEvent> queue = CreateAlarmChannel(assetId);

            var cancellation = new CancellationTokenSource();
            Task worker = Task.Run(async () =>
            {
                try
                {
                    await foreach (AlarmEvent alarm in queue.Reader.ReadAllAsync(cancellation.Token).ConfigureAwait(false))
                    {
                        try
                        {
                            ReportAlarm(assetId, alarm);
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Warning(ex, "Failed to project alarm event for asset {AssetId}", assetId);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // expected during delete/shutdown
                }
            }, cancellation.Token);

            var projectionQueue = new AlarmProjectionQueue
            {
                Channel = queue,
                Cancellation = cancellation,
                Worker = worker
            };

            _alarmProjectionQueues[assetId] = projectionQueue;
            return projectionQueue;
        }

        private void StopAlarmProjectionQueue(string assetId)
        {
            if (!_alarmProjectionQueues.TryRemove(assetId, out AlarmProjectionQueue queue))
            {
                return;
            }

            try
            {
                queue.Channel.Writer.TryComplete();
                queue.Cancellation.Cancel();
                queue.Worker.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Failed to stop alarm projection queue for asset {AssetId}.", assetId);
            }
            finally
            {
                queue.Cancellation.Dispose();
            }
        }

        private ExpandedNodeId ParseExpandedNodeId(string nodeString)
        {
            if (!string.IsNullOrEmpty(nodeString))
            {
                string[] parentNodeDetails = nodeString.Split('=', ';');
                if (parentNodeDetails.Length > 3 && parentNodeDetails[0] == "nsu" && (parentNodeDetails[2] == "i" || parentNodeDetails[2] == "s"))
                {
                    string namespaceUri = parentNodeDetails[1];

                    if (!IsModelLoaded(namespaceUri))
                    {
                        return ExpandedNodeId.Null;
                    }

                    switch (parentNodeDetails[2])
                    {
                        case "i":
                            return new ExpandedNodeId(uint.Parse(parentNodeDetails[3]),
                                (ushort)Server.NamespaceUris.GetIndex(namespaceUri));
                        case "s":
                            return new ExpandedNodeId(parentNodeDetails[3],
                                (ushort)Server.NamespaceUris.GetIndex(namespaceUri));
                        default:
                            return ExpandedNodeId.Null;
                    }
                }
            }

            return ExpandedNodeId.Null;
        }

        /// <summary>
        /// Resolves a <c>uav:mapToType</c> of the form <c>nsu=http://opcfoundation.org/UA/;i=&lt;id&gt;</c> naming a
        /// non-structure DataType of the OPC UA base namespace. That namespace is not owned by this node manager,
        /// so <see cref="ParseExpandedNodeId"/> and <c>Find</c> do not resolve it.
        /// </summary>
        private bool TryGetCoreScalarDataType(string opcUaType, out NodeId dataType)
        {
            dataType = NodeId.Null;

            const string prefix = "nsu=" + Ua.Namespaces.OpcUa + ";i=";
            if (string.IsNullOrEmpty(opcUaType)
                || !opcUaType.StartsWith(prefix, StringComparison.Ordinal)
                || !uint.TryParse(opcUaType.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out uint id))
            {
                return false;
            }

            NodeId candidate = new(id);
            if (!WotTypeMapping.IsElementaryDataType(candidate, Server.TypeTree))
            {
                return false;
            }

            dataType = candidate;
            return true;
        }

        // Returns whether the server is in provisioning mode (no issuer certificates
        // present yet). The result is cached for a short TTL so the OPC UA read/write
        // hot paths do not enumerate the filesystem on every single service call.
        private bool IsInProvisioningMode()
        {
            int now = Environment.TickCount;
            if (!_provisioningModeChecked || (uint)(now - _provisioningModeCheckedAtTick) >= _provisioningModeTtlMs)
            {
                string certsPath = Path.Combine(Directory.GetCurrentDirectory(), "pki", "issuer", "certs");
                _provisioningModeCached = !Directory.Exists(certsPath) || !Directory.EnumerateFiles(certsPath).Any();
                _provisioningModeCheckedAtTick = now;
                _provisioningModeChecked = true;
            }

            return _provisioningModeCached;
        }

        public ServiceResult OnReadValue(ISystemContext context, NodeState node, NumericRange indexRange, QualifiedName dataEncoding, ref Variant value, ref StatusCode statusCode, ref DateTimeUtc timestamp)
        {
            bool provisioningMode = IsInProvisioningMode();
            if (provisioningMode && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IGNORE_PROVISIONING_MODE")))
            {
                return new ServiceResult(StatusCodes.BadNotReadable, new Ua.LocalizedText("Access to UA Edge Translator is limited while in provisioning mode!"));
            }

            PropertyState property = node as PropertyState;
            if (property != null)
            {
                if (node.DisplayName.Text == "SupportedWoTBindings")
                {
                    value = Variant.From(Program.Drivers.AllDrivers
                        .Select(d => d.WoTBindingUri)
                        .Where(u => !string.IsNullOrWhiteSpace(u))
                        .ToArray());

                    timestamp = DateTime.UtcNow;
                    statusCode = StatusCodes.Good;

                    return ServiceResult.Good;
                }

                if (node.DisplayName.Text == "SupportedOPCUAInfoModels")
                {
                    value = Variant.From(Directory.GetFiles(Path.Combine(Directory.GetCurrentDirectory(), "nodesets")));

                    timestamp = DateTime.UtcNow;
                    statusCode = StatusCodes.Good;

                    return ServiceResult.Good;
                }

                if (node.DisplayName.Text == "License")
                {
                    value = _uaProperties[node.DisplayName.Text].Value;

                    timestamp = _uaProperties[node.DisplayName.Text].Timestamp;
                    statusCode = StatusCodes.Good;

                    return ServiceResult.Good;
                }
            }

            BaseDataVariableState variable = node as BaseDataVariableState;
            if (variable != null)
            {
                if (node.DisplayName.Text == "MemoryWorkingSet(MB)")
                {
                    using Process currentProcess = Process.GetCurrentProcess();
                    value = Variant.From(currentProcess.WorkingSet64 / (1024 * 1024));
                    timestamp = DateTime.UtcNow;
                    statusCode = StatusCodes.Good;

                    return ServiceResult.Good;
                }

                // Snapshot before enumeration: ConcurrentDictionary protects the
                // outer enumeration but the inner List<AssetTag> is still mutated
                // by AddTag(), so resolving the tag via the reverse NodeId index
                // is both O(1) AND avoids holding any reference to the list.
                if (_tagIndex.TryGetValue(variable.NodeId, out var indexed))
                {
                    string assetId = indexed.AssetId;
                    AssetTag tag = indexed.Tag;

                    try
                    {
                        uint cachedStatus = 0;
                        if (_uaVariables.TryGetValue(tag.Name, out BaseDataVariableState cached))
                        {
                            value = cached.Value;
                            timestamp = cached.Timestamp;
                            cachedStatus = cached.StatusCode.Code;
                        }

                        // A connected asset reports the quality of its last value (OPC DA and
                        // HDA report one); BadDataUnavailable only marks a lost connection.
                        statusCode = (_assets.TryGetValue(assetId, out IAsset asset) && asset.IsConnected)
                            ? (cachedStatus == StatusCodes.BadDataUnavailable ? StatusCodes.Good : cachedStatus)
                            : StatusCodes.BadDataUnavailable;

                        return ServiceResult.Good;
                    }
                    catch (Exception ex)
                    {
                        // Log full exception server-side, return only a generic
                        // status to the OPC UA client to avoid leaking internal
                        // exception text or stack traces over the wire.
                        Log.Logger.Error(ex, "Failed to read value for tag: {TagName}", tag.Name);
                        return new ServiceResult(StatusCodes.BadDataUnavailable);
                    }
                }
            }

            return ServiceResult.Good;
        }

        public ServiceResult OnWriteValue(ISystemContext context, NodeState node, NumericRange indexRange, QualifiedName dataEncoding, ref Variant value, ref StatusCode statusCode, ref DateTimeUtc timestamp)
        {
            bool provisioningMode = IsInProvisioningMode();
            if (provisioningMode && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IGNORE_PROVISIONING_MODE")))
            {
                return new ServiceResult(StatusCodes.BadNotWritable, new Ua.LocalizedText("Access to UA Edge Translator is limited while in provisioning mode!"));
            }

            PropertyState property = node as PropertyState;
            if (property != null)
            {
                if (node.DisplayName.Text == "SupportedWoTBindings")
                {
                    statusCode = StatusCodes.Good;

                    return ServiceResult.Good;
                }

                if (node.DisplayName.Text == "SupportedOPCUAInfoModels")
                {
                    statusCode = StatusCodes.Good;

                    return ServiceResult.Good;
                }

                if (node.DisplayName.Text == "License")
                {
                    // validate license key provided. Read the value once with the same
                    // semantics as the pre-2.0.0 `object?.ToString()`: Variant.ToString()
                    // renders a null value as the non-empty "<null>", which would slip past
                    // this guard. The same string feeds the comparison below.
                    string providedLicenseKey = value.AsBoxedObject()?.ToString();
                    if (string.IsNullOrEmpty(providedLicenseKey))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument, new Ua.LocalizedText("License key cannot be empty!"));
                    }

                    // The expected license key must be supplied out-of-band via the LICENSE_KEY
                    // environment variable. If it is not configured the server refuses the write
                    // rather than falling back to a hard-coded value.
                    string expectedLicenseKey = Environment.GetEnvironmentVariable("LICENSE_KEY");
                    if (string.IsNullOrEmpty(expectedLicenseKey))
                    {
                        Log.Logger.Warning("License write rejected: LICENSE_KEY environment variable is not configured on the server.");
                        return new ServiceResult(StatusCodes.BadNotSupported, new Ua.LocalizedText("License validation is not configured on this server."));
                    }

                    byte[] providedBytes = Encoding.UTF8.GetBytes(providedLicenseKey);
                    byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedLicenseKey);
                    if (providedBytes.Length != expectedBytes.Length
                     || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument, new Ua.LocalizedText("Invalid license key!"));
                    }

                    _uaProperties["License"].Value = value;
                    _uaProperties["License"].Timestamp = DateTime.UtcNow;
                    _uaProperties["License"].ClearChangeMasks(SystemContext, true);
                    statusCode = StatusCodes.Good;

                    // TODO: In a commercial product, you would validate the license key here using some algorithm
                    // and only when the key is valid switch out of provisioning mode

                    return ServiceResult.Good;
                }
            }

            BaseDataVariableState variable = node as BaseDataVariableState;
            if (variable != null)
            {
                if (node.DisplayName.Text == "MemoryWorkingSet")
                {
                    statusCode = StatusCodes.Good;

                    return ServiceResult.Good;
                }

                // Resolve the tag in O(1) via the reverse NodeId index instead
                // of scanning every (asset, tag) pair on every write.
                if (_tagIndex.TryGetValue(variable.NodeId, out var indexed))
                {
                    AssetTag tag = indexed.Tag;

                    // The driver write was already awaited in WriteAsync (no lock held,
                    // no sync-over-async); apply its outcome here. The server always
                    // dispatches Write through WriteAsync, so a missing outcome means
                    // the SDK pre-checks rejected the write and no southbound I/O was
                    // attempted.
                    if (s_pendingDriverWrites.Value is not { } pending
                        || !pending.TryGetValue(variable.NodeId, out DriverWriteOutcome outcome))
                    {
                        return new ServiceResult(StatusCodes.BadNotWritable);
                    }

                    if (outcome.Error != null)
                    {
                        return outcome.Error;
                    }

                    ApplyWrittenValue(indexed.AssetId, tag, value);

                    statusCode = outcome.Connected ? StatusCodes.Good : StatusCodes.BadDataUnavailable;
                    return ServiceResult.Good;
                }
            }

            return ServiceResult.Good;
        }

        private async ValueTask<ServiceResult> OnTDActionCalledAsync(ISystemContext context, MethodState method, NodeId objectId, ArrayOf<Variant> inputArguments, List<Variant> outputArguments, CancellationToken cancellationToken)
        {
            try
            {
                string assetId = method.Parent.BrowseName.Name;

                // The SDK now hands method arguments over as Variant, but the driver-facing
                // IAsset contract is still object-based so protocol drivers do not have to
                // take a dependency on the OPC UA value model. Marshal across the boundary.
                List<object> driverInputs = new(inputArguments.Count);
                foreach (Variant inputArgument in inputArguments)
                {
                    driverInputs.Add(VariantConversion.ToClrValue(inputArgument));
                }

                AssetActionResult actionResult = await _assets[assetId].ExecuteActionAsync(method, driverInputs, cancellationToken).ConfigureAwait(false);

                // Copy the driver's outputs into the buffer the SDK handed us.
                // The previous 'ref IList<object> outputArgs' contract allowed a
                // driver to *replace* the list, which silently dropped its outputs
                // because the SDK reads back the instance it passed in.
                if (actionResult?.Outputs != null && outputArguments != null)
                {
                    for (int i = 0; i < actionResult.Outputs.Count; i++)
                    {
                        object output = actionResult.Outputs[i];
                        ArrayOf<Argument> declared = method.OutputArguments?.Value ?? default;
                        if (!declared.IsNull && i < declared.Count && WotTypeMapping.TryConvert(output, declared[i].DataType, out object typedOutput))
                        {
                            output = typedOutput;
                        }

                        // Driver outputs are runtime-typed: see NodeFactory.CreateVariable.
#pragma warning disable CS0618 // Type or member is obsolete
                        Variant outputVariant = new(output, TypeInfo.Construct(output));
#pragma warning restore CS0618

                        if (i < outputArguments.Count)
                        {
                            outputArguments[i] = outputVariant;
                        }
                        else
                        {
                            outputArguments.Add(outputVariant);
                        }
                    }
                }

                string result = actionResult?.Status;
                if (result == null)
                {
                    return new ServiceResult(StatusCodes.Uncertain, new Ua.LocalizedText("no result"));
                }
                else if (actionResult.IsSuccess)
                {
                    return new ServiceResult(StatusCodes.Good, new Ua.LocalizedText("success"));
                }
                else
                {
                    return new ServiceResult(StatusCodes.Bad, new Ua.LocalizedText(result));
                }
            }
            catch (Exception ex)
            {
                // Log full exception server-side, return only a generic status to
                // the OPC UA client to avoid leaking internal exception text.
                Log.Logger.Error(ex, "Failed to execute action on asset: {AssetId}", method.Parent.BrowseName.Name);
                return new ServiceResult(StatusCodes.BadInternalError);
            }
        }

        // Polls the tags of an asset, each at its own interval. Per-asset reconnect state:
        // we back off exponentially on consecutive failures (1 s -> 2 -> 4 -> 8 -> … ->
        // capped at _reconnectMaxBackoffMs) and skip the asset's polls until the next
        // attempt is due.
        private async Task ReadAssetTagsAsync(object assetNameObject)
        {
            string assetId = (string)assetNameObject;
            CancellationToken shutdownToken = _shutdownCts.Token;

            // Stopwatch is monotonic and won't drift / overflow the way the
            // previous "uint ticks" did (~49 days). All polling decisions are
            // made against elapsed milliseconds since the loop started.
            Stopwatch stopwatch = Stopwatch.StartNew();
            TagPollScheduler scheduler = new(TagPollScheduler.MinPollingIntervalFromEnvironment());

            while (!shutdownToken.IsCancellationRequested)
            {
                if (string.IsNullOrEmpty(assetId)
                    || !_tags.TryGetValue(assetId, out List<AssetTag> assetTags)
                    || !_assets.TryGetValue(assetId, out IAsset asset))
                {
                    // asset was deleted while we were polling — exit gracefully
                    return;
                }

                // Snapshot the inner list so that a concurrent AddTag()/DeleteAsset()
                // cannot mutate the collection mid-enumeration.
                List<AssetTag> dueTags = scheduler.TakeDue(assetTags.ToArray(), stopwatch.ElapsedMilliseconds);
                if (dueTags.Count > 0 && !await PollTagsAsync(assetId, asset, dueTags, shutdownToken).ConfigureAwait(false))
                {
                    return;
                }

                // Sleep until the next tag is due. Awaiting Task.Delay releases the thread
                // between polls and still exits promptly when the host is shutting down.
                int delayMs = scheduler.DelayUntilNextDueMs(stopwatch.ElapsedMilliseconds);
                if (delayMs > 0)
                {
                    try
                    {
                        await Task.Delay(delayMs, shutdownToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        // Reads the due tags of an asset and applies their values. Returns false when the
        // host is shutting down.
        private async Task<bool> PollTagsAsync(string assetId, IAsset asset, List<AssetTag> dueTags, CancellationToken shutdownToken)
        {
            if (dueTags.Count > 1 && asset is IBatchAsset batchAsset)
            {
                return await ReadTagBatchAsync(assetId, batchAsset, dueTags, shutdownToken).ConfigureAwait(false);
            }

            foreach (AssetTag tag in dueTags)
            {
                try
                {
                    if (!IsReconnectAttemptDue(assetId))
                    {
                        // we are inside a backoff window — surface BadDataUnavailable but don't hammer the asset
                        ApplyTagValue(assetId, tag, 0, false);
                        continue;
                    }

                    // read the tag once per poll and reuse the value
                    // for both variable and property updates to halve asset I/O.
                    Program.Telemetry.TagReads.Add(1);
                    object value = await asset.ReadAsync(tag, shutdownToken).ConfigureAwait(false);
                    bool connected = asset.IsConnected;
                    ApplyTagValue(assetId, tag, value, connected);

                    if (connected)
                    {
                        // success — clear reconnect backoff
                        ResetReconnectState(assetId);
                    }
                    else
                    {
                        // Drivers that report failure by returning null/false
                        // (rather than throwing) would otherwise leave the
                        // asset stuck "disconnected forever". Drive the same
                        // backoff/reconnect cycle the catch block uses.
                        Program.Telemetry.TagReadErrors.Add(1);
                        await TryReconnectAsync(assetId, asset, shutdownToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    Program.Telemetry.TagReadErrors.Add(1);
                    ApplyTagValue(assetId, tag, 0, false);
                    Log.Logger.Error(ex, "Failed to read tag: {TagName}, Asset: {AssetId}", tag.Name, assetId);

                    await TryReconnectAsync(assetId, asset, shutdownToken).ConfigureAwait(false);
                }
            }

            return !shutdownToken.IsCancellationRequested;
        }

        // Applies a value read or pushed for a tag to its OPC UA variable and property. Polls
        // and pushed values (IObservableAsset) arrive on different threads; the per-asset gate
        // keeps them from interleaving, as tags mapped onto fields of one structure variable
        // read-modify-write the same value.
        private void ApplyTagValue(string assetId, AssetTag tag, object value, bool connected, PublishReason reason = PublishReason.Polled)
        {
            Lock gate = _tagUpdateGates.GetOrAdd(assetId, _ => new Lock());
            lock (gate)
            {
                UpdateUAServerVariable(tag, value, connected);
                UpdateUAServerProperty(tag, value, connected);
                PublishTagValue(assetId, tag, reason);
            }
        }

        // Applies the values an asset pushes (such as BACnet change-of-value notifications)
        // as they arrive, rather than at the tag's next poll.
        private void AttachObservableAsset(string assetId)
        {
            if (!_assets.TryGetValue(assetId, out IAsset asset) || asset is not IObservableAsset observableAsset)
            {
                return;
            }

            DetachObservableAsset(assetId);
            EventHandler<AssetTagValueChangedEventArgs> handler = (_, e) => OnTagValuePushed(assetId, e);
            observableAsset.TagValueChanged += handler;
            _valueSubscriptions[assetId] = (observableAsset, handler);
        }

        private void DetachObservableAsset(string assetId)
        {
            if (_valueSubscriptions.TryRemove(assetId, out var subscription))
            {
                subscription.Asset.TagValueChanged -= subscription.Handler;
            }
        }

        private void OnTagValuePushed(string assetId, AssetTagValueChangedEventArgs e)
        {
            if (e?.Tag == null
                || !_tags.TryGetValue(assetId, out List<AssetTag> assetTags)
                || !_assets.TryGetValue(assetId, out IAsset asset))
            {
                return;
            }

            // A connection may be shared with other assets and the WoT Connectivity registry:
            // apply only the tags this asset polls.
            AssetTag tag = e.Tag;
            if (!Array.Exists(assetTags.ToArray(), t => ReferenceEquals(t, tag)))
            {
                return;
            }

            try
            {
                ApplyTagValue(assetId, tag, e.Value, asset.IsConnected, PublishReason.Pushed);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Failed to apply a pushed value of tag {TagName}, Asset: {AssetId}", tag.Name, assetId);
            }
        }

        // Reads all due tags of an asset that transfers many tags in one request with one call.
        // A tag the asset could not read turns bad on its own; when the request as a whole fails,
        // all tags turn bad and the asset reconnects, as when a single read throws.
        // Returns false when the host is shutting down.
        private async Task<bool> ReadTagBatchAsync(string assetId, IBatchAsset asset, List<AssetTag> tags, CancellationToken shutdownToken)
        {
            if (!IsReconnectAttemptDue(assetId))
            {
                // we are inside a backoff window — surface BadDataUnavailable but don't hammer the asset
                foreach (AssetTag tag in tags)
                {
                    ApplyTagValue(assetId, tag, 0, false);
                }

                return true;
            }

            Program.Telemetry.TagReads.Add(tags.Count);
            IReadOnlyList<AssetTagResult> results;
            try
            {
                results = await asset.ReadManyAsync(tags, shutdownToken).ConfigureAwait(false);
                if (results == null || results.Count != tags.Count)
                {
                    throw new InvalidOperationException($"The asset returned {results?.Count ?? 0} results for {tags.Count} tags.");
                }
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                Program.Telemetry.TagReadErrors.Add(tags.Count);
                foreach (AssetTag tag in tags)
                {
                    ApplyTagValue(assetId, tag, 0, false);
                }

                Log.Logger.Error(ex, "Failed to read {Count} tags of asset {AssetId}", tags.Count, assetId);
                await TryReconnectAsync(assetId, asset, shutdownToken).ConfigureAwait(false);
                return !shutdownToken.IsCancellationRequested;
            }

            bool connected = asset.IsConnected;
            for (int i = 0; i < tags.Count; i++)
            {
                AssetTag tag = tags[i];
                AssetTagResult result = results[i];
                if (result?.IsSuccess != true)
                {
                    Program.Telemetry.TagReadErrors.Add(1);
                    ApplyTagValue(assetId, tag, 0, false);
                    Log.Logger.Error(result?.Error, "Failed to read tag: {TagName}, Asset: {AssetId}", tag.Name, assetId);
                    continue;
                }

                try
                {
                    ApplyTagValue(assetId, tag, result.Value, connected);
                }
                catch (Exception ex)
                {
                    Program.Telemetry.TagReadErrors.Add(1);
                    Log.Logger.Error(ex, "Failed to update tag: {TagName}, Asset: {AssetId}", tag.Name, assetId);
                }
            }

            if (connected)
            {
                ResetReconnectState(assetId);
            }
            else
            {
                Program.Telemetry.TagReadErrors.Add(1);
                await TryReconnectAsync(assetId, asset, shutdownToken).ConfigureAwait(false);
            }

            return !shutdownToken.IsCancellationRequested;
        }

        private bool IsReconnectAttemptDue(string assetId)
        {
            if (!_reconnectStates.TryGetValue(assetId, out ReconnectState state))
            {
                return true;
            }

            return Stopwatch.GetTimestamp() >= state.NextAttemptTimestamp;
        }

        private void ResetReconnectState(string assetId)
        {
            _reconnectStates.TryRemove(assetId, out _);
        }

        private async Task TryReconnectAsync(string assetId, IAsset asset, CancellationToken cancellationToken = default)
        {
            ReconnectState state = _reconnectStates.AddOrUpdate(
                assetId,
                _ => new ReconnectState { CurrentBackoffMs = _reconnectInitialBackoffMs, ConsecutiveFailures = 0 },
                (_, existing) => existing);

            try
            {
                Program.Telemetry.AssetReconnects.Add(1);
                Log.Logger.Information("Trying to reconnect to asset {AssetId} (attempt {Attempt})", assetId, state.ConsecutiveFailures + 1);

                string remoteEndpoint = asset.GetRemoteEndpoint();
                string host = null;
                int port = 0;

                if (string.IsNullOrWhiteSpace(remoteEndpoint))
                {
                    Log.Logger.Warning("Asset {AssetId} returned an empty remote endpoint; skipping reconnect.", assetId);
                    ScheduleNextReconnect(state);
                    return;
                }

                // Prefer URI parsing for endpoints like
                // opc.da://localhost/Matrikon.OPC.Simulation.1.
                if (Uri.TryCreate(remoteEndpoint, UriKind.Absolute, out Uri uri)
                    && !string.IsNullOrWhiteSpace(uri.Host))
                {
                    host = uri.Host;
                    if (!uri.IsDefaultPort)
                    {
                        port = uri.Port;
                    }
                }
                else if (remoteEndpoint.Contains("://", StringComparison.Ordinal))
                {
                    Log.Logger.Warning("Asset {AssetId} returned an invalid URI-like endpoint [{Endpoint}]; skipping reconnect.", assetId, remoteEndpoint);
                    ScheduleNextReconnect(state);
                    return;
                }
                else
                {
                    // Backward-compatible fallback for host[:port] endpoints.
                    string[] endpointParts = remoteEndpoint.Split(':');
                    host = endpointParts.Length > 0 ? endpointParts[0] : null;

                    if (endpointParts.Length > 1
                        && !string.IsNullOrEmpty(endpointParts[1])
                        && !int.TryParse(endpointParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out port))
                    {
                        Log.Logger.Warning("Asset {AssetId} reported a non-integer port [{Port}]; defaulting to 0.", assetId, endpointParts[1]);
                        port = 0;
                    }
                }

                if (string.IsNullOrWhiteSpace(host))
                {
                    Log.Logger.Warning("Asset {AssetId} returned an endpoint without a valid host [{Endpoint}]; skipping reconnect.", assetId, remoteEndpoint);
                    ScheduleNextReconnect(state);
                    return;
                }

                await asset.DisconnectAsync(cancellationToken).ConfigureAwait(false);

                await asset.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);

                if (asset.IsConnected)
                {
                    if (asset is IEventingAsset eventingAsset)
                    {
                        eventingAsset.StartEventSubscription();
                    }

                    Log.Logger.Information("Reconnected to asset {AssetId}.", assetId);
                    ResetReconnectState(assetId);
                    return;
                }

                Program.Telemetry.AssetReconnectFailures.Add(1);
                ScheduleNextReconnect(state);
            }
            catch (Exception ex)
            {
                Program.Telemetry.AssetReconnectFailures.Add(1);
                Log.Logger.Warning(ex, "Reconnect attempt for asset {AssetId} failed.", assetId);
                ScheduleNextReconnect(state);
            }
        }

        private void ScheduleNextReconnect(ReconnectState state)
        {
            state.ConsecutiveFailures++;
            int backoffMs = Math.Min(_reconnectMaxBackoffMs, state.CurrentBackoffMs);
            state.NextAttemptTimestamp = Stopwatch.GetTimestamp() + (long)(backoffMs * (Stopwatch.Frequency / 1000.0));
            state.CurrentBackoffMs = Math.Min(_reconnectMaxBackoffMs, state.CurrentBackoffMs * 2);
        }

        private void UpdateUAServerVariable(AssetTag tag, object value, bool connected)
        {
            if (!_uaVariables.TryGetValue(tag.Name, out var variable))
            {
                return;
            }

            value = AssetValue.Unwrap(value, out uint? quality, out DateTime? sourceTimestamp);
            if (connected && quality is uint badQuality && StatusCode.IsBad(badQuality))
            {
                // A bad value carries no usable data: keep the last value, report the quality.
                variable.StatusCode = badQuality;
                variable.Timestamp = sourceTimestamp ?? DateTime.UtcNow;
                variable.ClearChangeMasks(SystemContext, true);
                return;
            }

            // check for complex type
            if (IsStructureArray(value))
            {
                // An array of structures: encode each element with the variable's DataType.
                if (!TryEncodeStructureArray(variable.DataType, (System.Collections.IEnumerable)value, out ExtensionObject[] elements))
                {
                    throw new InvalidOperationException($"An array of structures cannot be encoded as {variable.DataType}.");
                }

                variable.Value = Variant.From(new ArrayOf<ExtensionObject>(elements));
            }
            else if (variable.Value.TryGetValue(out ExtensionObject oldEo) && !oldEo.IsNull)
            {
                var opcuaType = (DataTypeState)Find(variable.DataType);

                if (!TryGetStructureDefinition(opcuaType, out StructureDefinition structDef))
                {
                    throw new InvalidOperationException($"DataTypeDefinition for {variable.DataType} is missing or not a structure.");
                }

                if (string.IsNullOrEmpty(tag.MappedUAFieldPath))
                {
                    // Whole-UDT update: driver returns decoded field values
                    if (value is Dictionary<string, object> fieldValues)
                    {
                        using var encoder = new BinaryEncoder(new ServiceMessageContext(Program.Telemetry, Server.Factory)
                        {
                            NamespaceUris = Server.NamespaceUris
                        });

                        foreach (StructureField field in structDef.Fields)
                        {
                            fieldValues.TryGetValue(field.Name, out object fieldVal);
                            EncodeField(encoder, field, fieldVal);
                        }

                        variable.Value = Variant.From(new ExtensionObject(oldEo.TypeId, new ByteString(encoder.CloseAndReturnBuffer())));
                    }
                }
                else
                {
                    // Single-field update: decode all existing values, overwrite the
                    // matching field, and re-encode the entire structure.
                    ByteString oldBody = default;
                    oldEo.TryGetAsBinary(out oldBody, Server.MessageContext);

                    using var decoder = new BinaryDecoder(oldBody.ToArray(), new ServiceMessageContext(Program.Telemetry, Server.Factory) {
                        NamespaceUris = Server.NamespaceUris
                    });

                    using var encoder = new BinaryEncoder(new ServiceMessageContext(Program.Telemetry, Server.Factory) {
                        NamespaceUris = Server.NamespaceUris
                    });

                    foreach (StructureField field in structDef.Fields)
                    {
                        bool isTargetField = field.Name == tag.MappedUAFieldPath;

                        uint fieldDataType = 0;
                        field.DataType.TryGetValue(out fieldDataType);

                        switch (fieldDataType)
                        {
                            case DataTypes.Float:
                            {
                                float v = decoder.ReadFloat(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteFloat(field.Name, v);
                                break;
                            }
                            case DataTypes.Double:
                            {
                                double v = decoder.ReadDouble(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteDouble(field.Name, v);
                                break;
                            }
                            case DataTypes.Boolean:
                            {
                                bool v = decoder.ReadBoolean(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteBoolean(field.Name, v);
                                break;
                            }
                            case DataTypes.SByte:
                            {
                                sbyte v = decoder.ReadSByte(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteSByte(field.Name, v);
                                break;
                            }
                            case DataTypes.Byte:
                            {
                                byte v = decoder.ReadByte(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteByte(field.Name, v);
                                break;
                            }
                            case DataTypes.Int16:
                            {
                                short v = decoder.ReadInt16(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteInt16(field.Name, v);
                                break;
                            }
                            case DataTypes.UInt16:
                            {
                                ushort v = decoder.ReadUInt16(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteUInt16(field.Name, v);
                                break;
                            }
                            case DataTypes.Int32:
                            {
                                int v = decoder.ReadInt32(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteInt32(field.Name, v);
                                break;
                            }
                            case DataTypes.UInt32:
                            {
                                uint v = decoder.ReadUInt32(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteUInt32(field.Name, v);
                                break;
                            }
                            case DataTypes.Int64:
                            {
                                long v = decoder.ReadInt64(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteInt64(field.Name, v);
                                break;
                            }
                            case DataTypes.UInt64:
                            {
                                ulong v = decoder.ReadUInt64(field.Name);
                                if (isTargetField) v = ConvertFieldValue(value, v, field.Name);
                                encoder.WriteUInt64(field.Name, v);
                                break;
                            }
                            case DataTypes.String:
                            {
                                string v = decoder.ReadString(field.Name);
                                if (isTargetField) v = Convert.ToString(value) ?? string.Empty;
                                encoder.WriteString(field.Name, v);
                                break;
                            }
                            default: throw new NotImplementedException("Complex type field data type " + field.DataType.ToString() + " not yet supported!");
                        }
                    }

                    variable.Value = Variant.From(new ExtensionObject(oldEo.TypeId, new ByteString(encoder.CloseAndReturnBuffer())));
                }
            }
            else
            {
                if (!TryConvertToDataType(variable, ref value, connected))
                {
                    SetConversionFailure(variable, connected, sourceTimestamp);
                    return;
                }

                // Convert CLR types that are not OPC UA Variant-compatible.
                if (value is TimeSpan ts)
                {
                    // OPC UA Duration is a Double in milliseconds.
                    value = ts.TotalMilliseconds;
                }
                else if (value is DateTimeOffset dto)
                {
                    value = dto.UtcDateTime;
                }

                // Runtime-typed southbound value: see the note in NodeFactory.CreateVariable.
#pragma warning disable CS0618 // Type or member is obsolete
                variable.Value = new Variant(value, TypeInfo.Construct(value));
#pragma warning restore CS0618
            }

            variable.StatusCode = connected ? (quality ?? StatusCodes.Good) : StatusCodes.BadDataUnavailable;
            variable.Timestamp = sourceTimestamp ?? DateTime.UtcNow;
            variable.ClearChangeMasks(SystemContext, true);
        }

        /// <summary>
        /// Converts a driver value to the DataType of the variable that stores it. Returns false
        /// when the variable must keep its last value.
        /// </summary>
        private static bool TryConvertToDataType(BaseVariableState variable, ref object value, bool connected)
        {
            // Without a connection the value is only a placeholder zero, which an array cannot hold.
            if (!connected && variable.ValueRank >= ValueRanks.OneDimension && value is not Array)
            {
                return false;
            }

            if (!WotTypeMapping.TryConvert(value, variable.DataType, out object converted))
            {
                // Report the first failure only: a polled tag repeats it on every read.
                if (connected && variable.StatusCode.Code != StatusCodes.BadTypeMismatch)
                {
                    Log.Logger.Warning(
                        "Value {Value} ({ValueType}) of {Variable} cannot be represented as {DataType}; keeping the last value.",
                        value, value.GetType().Name, variable.BrowseName.Name, variable.DataType);
                }

                return false;
            }

            value = converted;
            return true;
        }

        private void SetConversionFailure(BaseVariableState variable, bool connected, DateTime? sourceTimestamp)
        {
            variable.StatusCode = connected ? StatusCodes.BadTypeMismatch : StatusCodes.BadDataUnavailable;
            variable.Timestamp = sourceTimestamp ?? DateTime.UtcNow;
            variable.ClearChangeMasks(SystemContext, true);
        }

        private void UpdateUAServerProperty(AssetTag tag, object value, bool connected)
        {
            if (!_uaProperties.TryGetValue(tag.Name, out var property))
            {
                return;
            }

            value = AssetValue.Unwrap(value, out uint? quality, out DateTime? sourceTimestamp);
            if (connected && quality is uint badQuality && StatusCode.IsBad(badQuality))
            {
                property.StatusCode = badQuality;
                property.Timestamp = sourceTimestamp ?? DateTime.UtcNow;
                property.ClearChangeMasks(SystemContext, true);
                return;
            }

            if (!TryConvertToDataType(property, ref value, connected))
            {
                SetConversionFailure(property, connected, sourceTimestamp);
                return;
            }

            // Runtime-typed southbound value: see the note in NodeFactory.CreateVariable.
#pragma warning disable CS0618 // Type or member is obsolete
            property.Value = new Variant(value, TypeInfo.Construct(value));
#pragma warning restore CS0618
            property.StatusCode = connected ? (quality ?? StatusCodes.Good) : StatusCodes.BadDataUnavailable;
            property.Timestamp = sourceTimestamp ?? DateTime.UtcNow;
            property.ClearChangeMasks(SystemContext, true);
        }

        /// <summary>
        /// Encodes a single structure field value for whole-UDT updates.
        /// Used by both AddNodeForWoTForm (initialization) and UpdateUAServerVariable (runtime).
        /// </summary>
        /// <summary>
        /// Converts a southbound value to the CLR type of a structure field.
        /// Drivers routinely return a neighbouring numeric type (a float for a
        /// Double field, an int for an Int16 field); those are converted rather
        /// than silently replaced by zero. When the value cannot be represented
        /// (wrong format or out of range) the fallback is kept and a warning is
        /// logged, so a bad reading never overwrites good data with a fake zero.
        /// </summary>
        private static T ConvertFieldValue<T>(object value, T fallback, string fieldName)
        {
            if (value is null)
            {
                return fallback;
            }

            if (value is T typed)
            {
                return typed;
            }

            try
            {
                return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
            {
                Log.Logger.Warning(
                    "Value {Value} ({ValueType}) cannot be converted to {TargetType} for structure field {Field}; keeping the previous value.",
                    value, value.GetType().Name, typeof(T).Name, fieldName);
                return fallback;
            }
        }

        /// <summary>
        /// Encodes the decoded fields of a driver structure value (field name -> CLR value,
        /// as drivers such as Rockwell return for a UDT) as an ExtensionObject of
        /// <paramref name="dataTypeId"/>. Returns false when the DataType is not a known
        /// structure or a field type is not supported.
        /// </summary>
        /// <summary>
        /// Encodes an array of decoded structures (one field dictionary per element) as
        /// ExtensionObjects of <paramref name="dataTypeId"/>.
        /// </summary>
        /// <param name="decoded">See <see cref="TryEncodeStructure"/>.</param>
        public bool TryEncodeStructureArray(NodeId dataTypeId, System.Collections.IEnumerable elements, out ExtensionObject[] encoded, bool decoded = false)
        {
            encoded = null;
            if (elements == null)
            {
                return false;
            }

            var result = new List<ExtensionObject>();
            foreach (object element in elements)
            {
                if (element is not IDictionary<string, object> fields || !TryEncodeStructure(dataTypeId, fields, out ExtensionObject item, decoded))
                {
                    return false;
                }

                result.Add(item);
            }

            encoded = result.ToArray();
            return true;
        }

        /// <summary>True when <paramref name="value"/> is an array of decoded structures.</summary>
        public static bool IsStructureArray(object value)
        {
            return value is IDictionary<string, object>[];
        }

        /// <param name="decoded">
        /// When true, the ExtensionObject holds a decoded structure of a type registered
        /// in the server's encodeable factory instead of opaque binary bytes. WoT
        /// Connectivity bindings only accept decoded structures, as the registry
        /// translates every structured value between namespace tables.
        /// </param>
        public bool TryEncodeStructure(NodeId dataTypeId, IDictionary<string, object> fieldValues, out ExtensionObject encoded, bool decoded = false)
        {
            encoded = ExtensionObject.Null;
            if (fieldValues == null || Find(dataTypeId) is not DataTypeState dataType
                || !TryGetStructureDefinition(dataType, out StructureDefinition structDef))
            {
                return false;
            }

            try
            {
                var context = new ServiceMessageContext(Program.Telemetry, Server.Factory)
                {
                    NamespaceUris = Server.NamespaceUris
                };

                byte[] body;
                using (var encoder = new BinaryEncoder(context))
                {
                    foreach (StructureField field in structDef.Fields)
                    {
                        fieldValues.TryGetValue(field.Name, out object fieldVal);
                        EncodeField(encoder, field, fieldVal);
                    }

                    body = encoder.CloseAndReturnBuffer();
                }

                if (decoded)
                {
                    if (!TryGetStructureType(dataTypeId, 0, out IEncodeableType type))
                    {
                        Log.Logger.Warning("Cannot register an encodeable type for structure {DataType}.", dataTypeId);
                        return false;
                    }

                    IEncodeable structure = type.CreateInstance();
                    using var decoder = new BinaryDecoder(body, context);
                    structure.Decode(decoder);
                    encoded = new ExtensionObject(structure);
                    return true;
                }

                NodeId encodingId = structDef.DefaultEncodingId.IsNull ? dataTypeId : structDef.DefaultEncodingId;
                encoded = new ExtensionObject(NodeId.ToExpandedNodeId(encodingId, Server.NamespaceUris), new ByteString(body));
                return true;
            }
            catch (Exception ex) when (ex is NotImplementedException or ServiceResultException)
            {
                Log.Logger.Warning("Cannot encode a value of structure {DataType}: {Reason}", dataTypeId, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Returns the encodeable type the server's factory knows for the structure
        /// <paramref name="dataTypeId"/>. Driver-created structures (such as Rockwell
        /// UDTs) have no generated CLR type, so the SDK's dynamic <see cref="Opc.Ua.Encoders.Structure"/>
        /// is registered for them - and for their nested structure fields - from the
        /// DataType's <c>DataTypeDefinition</c>.
        /// </summary>
        private bool TryGetStructureType(NodeId dataTypeId, int depth, out IEncodeableType type)
        {
            ExpandedNodeId typeId = NodeId.ToExpandedNodeId(dataTypeId, Server.NamespaceUris);
#pragma warning disable UA_NETStandard_1 // the dynamic-type registration API is marked experimental
            var lookup = (IEncodeableTypeLookup)Server.Factory;
            if (lookup.TryGetEncodeableType(typeId, out type))
            {
                return true;
            }

            if (depth > 16 || Find(dataTypeId) is not DataTypeState dataType
                || !TryGetStructureDefinition(dataType, out StructureDefinition definition))
            {
                return false;
            }

            Dictionary<string, BuiltInType> fieldTypes = new(StringComparer.Ordinal);
            foreach (StructureField field in definition.Fields)
            {
                BuiltInType builtInType = TypeInfo.GetBuiltInType(field.DataType);

                // A structure field is decoded through the factory, so its type must be known too.
                if (builtInType == BuiltInType.Null && !TryGetStructureType(field.DataType, depth + 1, out _))
                {
                    return false;
                }

                fieldTypes[field.Name] = builtInType;
            }

            ExpandedNodeId binaryEncodingId = definition.DefaultEncodingId.IsNull
                ? typeId
                : NodeId.ToExpandedNodeId(definition.DefaultEncodingId, Server.NamespaceUris);

            var structure = new Opc.Ua.Encoders.Structure(
                new System.Xml.XmlQualifiedName(
                    dataType.BrowseName.Name ?? dataTypeId.ToString(),
                    Server.NamespaceUris.GetString(dataTypeId.NamespaceIndex) ?? string.Empty),
                typeId,
                binaryEncodingId,
                ExpandedNodeId.Null,
                definition,
                fieldTypes);

            lock (_structureTypesLock)
            {
                if (lookup.TryGetEncodeableType(typeId, out type))
                {
                    return true;
                }

                IEncodeableFactoryBuilder builder = Server.Factory.Builder;
                builder.AddEncodeableType(typeId, structure);
                if (binaryEncodingId != typeId)
                {
                    builder.AddEncodeableType(binaryEncodingId, structure);
                }

                builder.Commit();
            }
#pragma warning restore UA_NETStandard_1

            Log.Logger.Debug("Registered a dynamic encodeable type for structure DataType {DataType}.", dataTypeId);
            type = structure;
            return true;
        }

        private void EncodeField(BinaryEncoder encoder, StructureField field, object value)
        {
            // An array field: an Int32 length followed by the elements.
            if (field.ValueRank >= ValueRanks.OneDimension)
            {
                List<object> elements = new();
                if (value is System.Collections.IEnumerable items && value is not string)
                {
                    foreach (object item in items)
                    {
                        elements.Add(item);
                    }
                }

                encoder.WriteInt32(field.Name, elements.Count);
                StructureField elementField = new()
                {
                    Name = field.Name,
                    DataType = field.DataType,
                    ValueRank = ValueRanks.Scalar
                };

                foreach (object element in elements)
                {
                    EncodeField(encoder, elementField, element);
                }

                return;
            }

            // A nested structure field: its fields follow inline.
            if (field.DataType.NamespaceIndex != 0
                && Find(field.DataType) is DataTypeState nestedType
                && TryGetStructureDefinition(nestedType, out StructureDefinition nestedDef))
            {
                IDictionary<string, object> nestedValues = value as IDictionary<string, object>;
                foreach (StructureField nestedField in nestedDef.Fields)
                {
                    object nestedValue = null;
                    nestedValues?.TryGetValue(nestedField.Name, out nestedValue);
                    EncodeField(encoder, nestedField, nestedValue);
                }

                return;
            }

            uint fieldDataType = 0;
            field.DataType.TryGetValue(out fieldDataType);

            switch (fieldDataType)
            {
                case DataTypes.Float:
                    encoder.WriteFloat(field.Name, ConvertFieldValue(value, 0f, field.Name));
                    break;
                case DataTypes.Double:
                    encoder.WriteDouble(field.Name, ConvertFieldValue(value, 0d, field.Name));
                    break;
                case DataTypes.Boolean:
                    encoder.WriteBoolean(field.Name, ConvertFieldValue(value, false, field.Name));
                    break;
                case DataTypes.SByte:
                    encoder.WriteSByte(field.Name, ConvertFieldValue(value, (sbyte)0, field.Name));
                    break;
                case DataTypes.Byte:
                    encoder.WriteByte(field.Name, ConvertFieldValue(value, (byte)0, field.Name));
                    break;
                case DataTypes.Int16:
                    encoder.WriteInt16(field.Name, ConvertFieldValue(value, (short)0, field.Name));
                    break;
                case DataTypes.UInt16:
                    encoder.WriteUInt16(field.Name, ConvertFieldValue(value, (ushort)0, field.Name));
                    break;
                case DataTypes.Int32:
                    encoder.WriteInt32(field.Name, ConvertFieldValue(value, 0, field.Name));
                    break;
                case DataTypes.UInt32:
                    encoder.WriteUInt32(field.Name, ConvertFieldValue(value, 0u, field.Name));
                    break;
                case DataTypes.Int64:
                    encoder.WriteInt64(field.Name, ConvertFieldValue(value, 0L, field.Name));
                    break;
                case DataTypes.UInt64:
                    encoder.WriteUInt64(field.Name, ConvertFieldValue(value, 0UL, field.Name));
                    break;
                case DataTypes.String:
                    encoder.WriteString(field.Name, value?.ToString() ?? string.Empty);
                    break;
                default: throw new NotImplementedException("Complex type field data type " + field.DataType.ToString() + " not yet supported!");
            }
        }

        private async Task<NodeState> InstantiateObjectTypeChildAsync(BaseObjectState objectInstance, BaseObjectTypeState objectType, ushort namespaceIndex, string parentName, string fieldName, bool writeable)
        {
            NodeState mappedChild = null;

            // Browse the object type for its variable and property declarations.
            var browser = objectType.CreateBrowser(SystemContext, null, NodeId.Null, true, BrowseDirection.Forward, QualifiedName.Null, null, true);

            IReference reference = browser.Next();
            while (reference != null)
            {
                bool isComponent = reference.ReferenceTypeId == ReferenceTypeIds.HasComponent;
                bool isProperty = reference.ReferenceTypeId == ReferenceTypeIds.HasProperty;

                if ((isComponent || isProperty)
                    && Find(ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris)) is BaseVariableState declaration)
                {
                    if (declaration.DisplayName.Text == fieldName)
                    {
                        mappedChild = await CreateObjectTypeChildAsync(objectInstance, declaration, isProperty, namespaceIndex, parentName, writeable, mapped: true).ConfigureAwait(false);
                    }
                    else if (declaration.ModellingRuleId == ObjectIds.ModellingRule_Mandatory)
                    {
                        // An instance must carry every mandatory child of its type,
                        // even when the Thing Description maps no tag onto it.
                        await CreateObjectTypeChildAsync(objectInstance, declaration, isProperty, namespaceIndex, parentName, false, mapped: false).ConfigureAwait(false);
                    }
                }

                reference = browser.Next();
            }

            return mappedChild;
        }

        private async Task<BaseVariableState> CreateObjectTypeChildAsync(BaseObjectState objectInstance, BaseVariableState declaration, bool isProperty, ushort namespaceIndex, string parentName, bool writeable, bool mapped)
        {
            // Placeholder declarations are named like "<MeasurementValue>"; the
            // instance uses the plain name, in the type's namespace.
            string childName = declaration.BrowseName.Name.Trim('<', '>');
            QualifiedName browseName = new(childName, declaration.BrowseName.NamespaceIndex);

            // A property with several forms, or a second field mapped onto the
            // same object, reuses the child created the first time.
            if (objectInstance.FindChild(SystemContext, browseName) is BaseVariableState existing)
            {
                return existing;
            }

            // The NodeId stays qualified by the parent name so it is unique within
            // the asset namespace; only the browse and display names are shortened.
            string nodeName = $"{parentName}.{childName}";

            BaseVariableState child;
            if (isProperty)
            {
                child = _nodeFactory.CreateProperty(objectInstance, nodeName, declaration.DataType, namespaceIndex, writeable);
            }
            else if (mapped)
            {
                child = _nodeFactory.CreateVariable(objectInstance, nodeName, declaration.DataType, namespaceIndex, writeable);
            }
            else
            {
                // Unmapped mandatory components are not WoT components, so they are
                // created without the HasWoTComponent reference the factory adds.
                child = new BaseDataVariableState(objectInstance)
                {
                    NodeId = new NodeId(nodeName, namespaceIndex),
                    DataType = declaration.DataType,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    OnReadValue = OnReadValue
                };
                objectInstance.AddChild(child);
            }

            child.SymbolicName = childName;
            child.BrowseName = browseName;
            child.DisplayName = new Ua.LocalizedText("en", childName);
            child.ReferenceTypeId = isProperty ? ReferenceTypeIds.HasProperty : ReferenceTypeIds.HasComponent;
            child.TypeDefinitionId = declaration.TypeDefinitionId;
            child.ValueRank = declaration.ValueRank;

            await AddPredefinedNodeAsync(child).ConfigureAwait(false);

            return child;
        }
    }
}
