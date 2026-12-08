using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Client.ComplexTypes;
using Opc.Ua.Configuration;
using ISession = Opc.Ua.Client.ISession;

namespace WotOpcUaMapper.UAClientLib
{
    /// <summary>
    /// Loads one or more NodeSet2 XML documents into an in-process OPC UA server and
    /// exposes browse/read operations for the right-pane type explorer. Rewritten from the
    /// UA Cloud Library reference to consume nodeset XML strings (from file or Cloud Library)
    /// instead of a database.
    /// </summary>
    public class UAClient : IAsyncDisposable
    {
        /// <summary>namespaceUri -&gt; (requestedVersion, loadedVersion)</summary>
        public Dictionary<string, Tuple<string, string>> LoadedNamespaces { get; } = new();

        /// <summary>Required namespaces that could not be resolved from the Cloud Library.</summary>
        public List<string> MissingNamespaces { get; } = new();

        /// <summary>The NodeSet2 XML of every loaded model, by model URI.</summary>
        public IReadOnlyDictionary<string, string> LoadedNodesets => _loadedNodesets;

        private readonly Dictionary<string, string> _loadedNodesets = new(StringComparer.Ordinal);

        private readonly OpcUaApplication _opcUaApp;
        private static uint _port = 5000;

        private SimpleServer? _server;
        private ISession? _session;
        private ITelemetryContext _telemetry = null!;

        public UAClient(OpcUaApplication opcUaApp)
        {
            _opcUaApp = opcUaApp;
        }

        public bool IsLoaded => _session is { Connected: true };

        private static void AdvancePort()
        {
            _port++;
            if (_port > 10000)
            {
                _port = 5000;
            }
        }

        // True when nothing listens on the port, such as this application's own web UI on 5000.
        private static bool IsPortFree(uint port)
        {
            System.Net.Sockets.TcpListener listener = System.Net.Sockets.TcpListener.Create((int)port);
            try
            {
                listener.Start();
                return true;
            }
            catch (System.Net.Sockets.SocketException)
            {
                return false;
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>
        /// Loads the given main nodeset XML together with all of its dependencies. The
        /// <paramref name="dependencyResolver"/> is invoked for each required namespace URI and
        /// should return the NodeSet2 XML for it (typically downloaded from the Cloud Library).
        /// </summary>
        public async Task LoadNodesetAsync(string mainXml, Func<string, Task<string?>> dependencyResolver)
        {
            await DisposeSessionAndServerAsync().ConfigureAwait(false);
            LoadedNamespaces.Clear();
            MissingNamespaces.Clear();
            _loadedNodesets.Clear();

            ApplicationInstance app = await _opcUaApp.GetAppAsync().ConfigureAwait(false);
            _telemetry = _opcUaApp.Telemetry;
            ApplicationConfiguration appConfig = app.ApplicationConfiguration ?? throw new InvalidOperationException("OPC UA application configuration is not loaded.");

            // Pick a free port first, so that a failure to start the server is reported as what
            // it is. Retrying every failure on the next port turned errors such as an invalid
            // configuration into 200 attempts ending in a misleading "no free port".
            int candidates = 200;
            while (!IsPortFree(_port))
            {
                if (--candidates < 1)
                {
                    throw new InvalidOperationException("Failed to start the local OPC UA server: no free port found between 5000 and 10000.");
                }

                AdvancePort();
            }

            uint port = _port;
            AdvancePort();

            EndpointDescription selectedEndpoint;
            try
            {
                _server = new SimpleServer(app, port, _telemetry);
                await app.StartAsync(_server).ConfigureAwait(false);
                selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(
                    appConfig, "opc.tcp://localhost:" + port, false, _telemetry).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The server offers no endpoint.");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to start the local OPC UA server on port {port}: {ex.Message}", ex);
            }

            NodesetFileNodeManager nodeManager = _server!.NodesetNodeManager
                ?? throw new InvalidOperationException("The local OPC UA server did not create its NodeSet node manager.");

            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // load dependencies (depth-first) then the main nodeset
            await LoadDependenciesRecursiveAsync(mainXml, nodeManager, dependencyResolver, loaded).ConfigureAwait(false);
            await LoadSingleNodesetAsync(mainXml, nodeManager, loaded).ConfigureAwait(false);

            // connect a client session to the just-started server
            var configuredEndpoint = new ConfiguredEndpoint(null, selectedEndpoint,
                EndpointConfiguration.Create(appConfig));

            _session = await new DefaultSessionFactory(_telemetry).CreateAsync(
                app.ApplicationConfiguration,
                configuredEndpoint,
                true,
                false,
                string.Empty,
                30000,
                new UserIdentity(new AnonymousIdentityToken()),
                default).ConfigureAwait(false);

            if (_session == null || !_session.Connected)
            {
                throw new InvalidOperationException("Failed to create OPC UA session for the loaded nodeset.");
            }

            await _session.FetchNamespaceTablesAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a nodeset, with the dependencies that are not loaded yet, to the models already
        /// loaded; loads it like <see cref="LoadNodesetAsync"/> when nothing is loaded yet.
        /// </summary>
        public async Task AddNodesetAsync(string xml, Func<string, Task<string?>> dependencyResolver)
        {
            if (_server?.NodesetNodeManager is not NodesetFileNodeManager nodeManager || _session is not { Connected: true })
            {
                await LoadNodesetAsync(xml, dependencyResolver).ConfigureAwait(false);
                return;
            }

            var loaded = new HashSet<string>(LoadedNamespaces.Keys, StringComparer.OrdinalIgnoreCase);
            string modelUri = ParseModelNamespaceAndVersion(xml).Namespace;
            if (!string.IsNullOrEmpty(modelUri) && loaded.Contains(modelUri))
            {
                return;
            }

            await LoadDependenciesRecursiveAsync(xml, nodeManager, dependencyResolver, loaded).ConfigureAwait(false);
            await LoadSingleNodesetAsync(xml, nodeManager, loaded).ConfigureAwait(false);
            MissingNamespaces.RemoveAll(LoadedNamespaces.ContainsKey);

            await _session.FetchNamespaceTablesAsync().ConfigureAwait(false);
        }

        private async Task LoadDependenciesRecursiveAsync(
            string nodesetXml,
            NodesetFileNodeManager nodeManager,
            Func<string, Task<string?>> resolver,
            HashSet<string> loaded)
        {
            foreach (var (modelUri, version) in ParseRequiredModels(nodesetXml))
            {
                if (string.Equals(modelUri, Namespaces.OpcUa, StringComparison.Ordinal))
                {
                    // base UA nodeset is always present
                    continue;
                }

                if (loaded.Contains(modelUri) || nodeManager.NamespaceUris.Contains(modelUri))
                {
                    continue;
                }

                string? depXml = await resolver(modelUri).ConfigureAwait(false);
                if (string.IsNullOrEmpty(depXml))
                {
                    if (!MissingNamespaces.Contains(modelUri))
                    {
                        MissingNamespaces.Add(modelUri);
                    }
                    continue;
                }

                // resolve the dependency's own dependencies first
                await LoadDependenciesRecursiveAsync(depXml, nodeManager, resolver, loaded).ConfigureAwait(false);
                await LoadSingleNodesetAsync(depXml, nodeManager, loaded, version).ConfigureAwait(false);
            }
        }

        private async Task LoadSingleNodesetAsync(string xml, NodesetFileNodeManager nodeManager, HashSet<string> loaded, string? requestedVersion = null)
        {
            nodeManager.AddNamespace(xml);
            await nodeManager.AddNodesAsync(xml).ConfigureAwait(false);

            var (ns, loadedVersion) = ParseModelNamespaceAndVersion(xml);
            if (!string.IsNullOrEmpty(ns))
            {
                loaded.Add(ns);
                _loadedNodesets[ns] = xml;
                if (!LoadedNamespaces.ContainsKey(ns))
                {
                    LoadedNamespaces.Add(ns, new Tuple<string, string>(requestedVersion ?? loadedVersion, loadedVersion));
                }
            }
        }

        private static IEnumerable<(string ModelUri, string Version)> ParseRequiredModels(string xml)
        {
            var results = new List<(string, string)>();
            try
            {
                XDocument doc = XDocument.Parse(xml);
                XNamespace ns = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
                foreach (var required in doc.Descendants(ns + "RequiredModel"))
                {
                    var uri = required.Attribute("ModelUri")?.Value;
                    var version = required.Attribute("Version")?.Value ?? string.Empty;
                    if (!string.IsNullOrEmpty(uri))
                    {
                        results.Add((uri!, version));
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ParseRequiredModels: " + ex.Message);
            }
            return results;
        }

        private static (string Namespace, string Version) ParseModelNamespaceAndVersion(string xml)
        {
            try
            {
                XDocument doc = XDocument.Parse(xml);
                XNamespace ns = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
                var model = doc.Descendants(ns + "Model").FirstOrDefault();
                if (model != null)
                {
                    return (model.Attribute("ModelUri")?.Value ?? string.Empty,
                            model.Attribute("Version")?.Value ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ParseModelNamespaceAndVersion: " + ex.Message);
            }
            return (string.Empty, string.Empty);
        }

        public async Task<List<NodesetViewerNode>?> GetChildren(string nodeId, bool includeTypes = true)
        {
            if (_session == null || !_session.Connected)
            {
                return null;
            }

            uint mask = (uint)(NodeClass.Object | NodeClass.Variable);
            if (includeTypes)
            {
                mask |= (uint)(NodeClass.DataType | NodeClass.VariableType | NodeClass.ObjectType);
            }

            List<ReferenceDescription> references;
            try
            {
                references = await Browse(new BrowseDescription
                {
                    NodeId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(nodeId), _session.NamespaceUris),
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    NodeClassMask = mask,
                    ResultMask = (uint)BrowseResultMask.All
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetChildren: " + ex.Message);
                return null;
            }

            var nodes = new List<NodesetViewerNode>();
            foreach (ReferenceDescription description in references)
            {
                NodeId id = ExpandedNodeId.ToNodeId(description.NodeId, _session.NamespaceUris);
                nodes.Add(new NodesetViewerNode
                {
                    Id = NodeId.ToExpandedNodeId(id, _session.NamespaceUris).ToString(),
                    Text = description.DisplayName.ToString(),
                    NodeClass = description.NodeClass.ToString(),
                    NamespaceUri = _session.NamespaceUris.GetString(id.NamespaceIndex) ?? string.Empty,
                    Children = new List<NodesetViewerNode>()
                });
            }

            return nodes;
        }

        private async Task<List<ReferenceDescription>> Browse(BrowseDescription nodeToBrowse)
        {
            // NodeId is a struct in SDK 2.0.0, so `??` no longer applies; IsNull is the
            // equivalent of the old null fallback.
            NodeId referenceTypeId = nodeToBrowse.ReferenceTypeId.IsNull
                ? ReferenceTypeIds.HierarchicalReferences
                : nodeToBrowse.ReferenceTypeId;

            var (_, continuationPoints, firstReferences) = await _session!.BrowseAsync(
                null, null, nodeToBrowse.NodeId, 0, BrowseDirection.Forward, referenceTypeId, true, nodeToBrowse.NodeClassMask).ConfigureAwait(false);

            // ArrayOf<T> is not IEnumerable<T>, so accumulate into a list.
            List<ReferenceDescription> referencesList = new();
            foreach (ReferenceDescription reference in firstReferences)
            {
                referencesList.Add(reference);
            }

            // The continuation point is a ByteString struct now; IsNull mirrors the old
            // `!= null` test on byte[] exactly.
            while (referencesList.Count > 0 && !continuationPoints.IsNull)
            {
                var (_, continuationPointsNext, referencesListNext) =
                    await _session!.BrowseNextAsync(null, false, continuationPoints).ConfigureAwait(false);

                foreach (ReferenceDescription reference in referencesListNext)
                {
                    referencesList.Add(reference);
                }

                if (continuationPointsNext.IsNull)
                {
                    break;
                }
                continuationPoints = continuationPointsNext;
            }

            return referencesList;
        }

        /// <summary>
        /// Returns mapping information for a selected node so that a WoT property mapping can be
        /// created: the node id, the data type node id (nsu=...;i=...) and, for complex/structure
        /// types, the list of selectable field paths.
        /// </summary>
        public async Task<NodeMappingInfo?> GetNodeMappingAsync(string nodeId)
        {
            if (_session == null || !_session.Connected)
            {
                return null;
            }

            try
            {
                var localNodeId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(nodeId), _session.NamespaceUris);
                Node node = await _session.ReadNodeAsync(localNodeId).ConfigureAwait(false);
                var info = new NodeMappingInfo
                {
                    NodeId = ShortNodeId(localNodeId),
                    DisplayName = node.DisplayName.ToString() ?? string.Empty
                };

                if (node is VariableNode variableNode)
                {
                    NodeId dataTypeId = ExpandedNodeId.ToNodeId(variableNode.DataType, _session.NamespaceUris);
                    info.TypeNodeId = ExpandedNodeIdString(dataTypeId);

                    var fields = await GetComplexTypeFieldsAsync(dataTypeId).ConfigureAwait(false);
                    info.Fields = fields;
                    info.IsComplex = fields.Count > 0;
                }
                else if (node.NodeClass == NodeClass.DataType)
                {
                    info.TypeNodeId = ExpandedNodeIdString(localNodeId);
                    var fields = await GetComplexTypeFieldsAsync(localNodeId).ConfigureAwait(false);
                    info.Fields = fields;
                    info.IsComplex = fields.Count > 0;
                }
                else if (node.NodeClass == NodeClass.ObjectType)
                {
                    // A property maps onto an ObjectType through one of its variables:
                    // uav:mapToType names the type, uav:mapByFieldPath the variable.
                    info.TypeNodeId = ExpandedNodeIdString(localNodeId);
                    info.IsObjectType = true;
                    info.Fields = await GetObjectTypeVariablesAsync(localNodeId).ConfigureAwait(false);
                    info.IsComplex = info.Fields.Count > 0;
                }

                return info;
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetNodeMappingAsync: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The variables an instance of the ObjectType carries: its own HasComponent and
        /// HasProperty children. Edge Translator matches uav:mapByFieldPath against their
        /// display names exactly, placeholders such as "&lt;MeasurementValue&gt;" included.
        /// </summary>
        private async Task<List<ComplexTypeField>> GetObjectTypeVariablesAsync(NodeId objectTypeId)
        {
            var fields = new List<ComplexTypeField>();
            try
            {
                List<ReferenceDescription> references = await Browse(new BrowseDescription
                {
                    NodeId = objectTypeId,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.Aggregates,
                    IncludeSubtypes = true,
                    NodeClassMask = (uint)NodeClass.Variable,
                    ResultMask = (uint)BrowseResultMask.All
                }).ConfigureAwait(false);

                foreach (ReferenceDescription reference in references)
                {
                    if (reference.ReferenceTypeId != ReferenceTypeIds.HasComponent
                        && reference.ReferenceTypeId != ReferenceTypeIds.HasProperty)
                    {
                        continue;
                    }

                    string name = reference.DisplayName.Text ?? string.Empty;
                    string dataType = string.Empty;
                    NodeId childId = ExpandedNodeId.ToNodeId(reference.NodeId, _session!.NamespaceUris);
                    if (await _session.ReadNodeAsync(childId).ConfigureAwait(false) is VariableNode variable)
                    {
                        dataType = ExpandedNodeIdString(ExpandedNodeId.ToNodeId(variable.DataType, _session.NamespaceUris));
                    }

                    fields.Add(new ComplexTypeField { Name = name, DataType = dataType, Path = name });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetObjectTypeVariablesAsync: " + ex.Message);
            }
            return fields;
        }

        private async Task<List<ComplexTypeField>> GetComplexTypeFieldsAsync(NodeId dataTypeId)
        {
            var fields = new List<ComplexTypeField>();
            try
            {
                Node dtNode = await _session!.ReadNodeAsync(dataTypeId).ConfigureAwait(false);
                if (dtNode is DataTypeNode dataTypeNode &&
                    dataTypeNode.DataTypeDefinition.TryGetValue(out StructureDefinition? structure, _session!.MessageContext) &&
                    structure?.Fields != null)
                {
                    foreach (StructureField field in structure.Fields)
                    {
                        fields.Add(new ComplexTypeField
                        {
                            Name = field.Name ?? string.Empty,
                            DataType = !field.DataType.IsNull ? ExpandedNodeIdString(field.DataType) : string.Empty,
                            Path = field.Name ?? string.Empty
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetComplexTypeFieldsAsync: " + ex.Message);
            }
            return fields;
        }

        public async Task<string> ReadValueAsync(string nodeId)
        {
            if (_session == null || !_session.Connected)
            {
                return string.Empty;
            }

            try
            {
                var localNodeId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(nodeId), _session.NamespaceUris);
                if (await _session.ReadNodeAsync(localNodeId).ConfigureAwait(false) is not VariableNode variableNode)
                {
                    return string.Empty;
                }

                ArrayOf<ReadValueId> nodesToRead = new[]
                {
                    new ReadValueId { NodeId = localNodeId, AttributeId = Attributes.Value }
                };

                try
                {
                    // The loaded types are registered in the session's encodeable factory
                    // and stay there after the type system is disposed, so the read below
                    // can decode them. The type system owns (and disposes) the resolver
                    // and the node cache it creates.
                    using var complexTypeSystem = new ComplexTypeSystem(
                        new NodeCacheResolver(_session, _telemetry),
                        new DefaultComplexTypeFactory(),
                        _telemetry,
                        ownsResolver: true);
                    await complexTypeSystem.LoadTypeAsync(variableNode.DataType).ConfigureAwait(false);
                }
                catch
                {
                    // ignore complex type loading failures for display purposes
                }

                ReadResponse response = await _session.ReadAsync(null, 0, TimestampsToReturn.Both, nodesToRead, CancellationToken.None).ConfigureAwait(false);
                if (response.Results.Count > 0 && !response.Results[0].WrappedValue.IsNull)
                {
                    return response.Results[0].ToString() ?? string.Empty;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ReadValueAsync: " + ex.Message);
            }

            return string.Empty;
        }

        private string ShortNodeId(NodeId nodeId)
        {
            // e.g. "s=VoltageL-N" or "i=3005"
            return nodeId.ToString().Split(';').Last();
        }

        private string ExpandedNodeIdString(NodeId nodeId)
        {
            // e.g. "nsu=http://opcfoundation.org/UA/PNEM/;i=3005"
            ExpandedNodeId expanded = NodeId.ToExpandedNodeId(nodeId, _session!.NamespaceUris);
            return expanded.ToString() ?? nodeId.ToString();
        }

        private async Task DisposeSessionAndServerAsync()
        {
            if (_session != null)
            {
                try
                {
                    if (_session.Connected)
                    {
                        await _session.CloseAsync().ConfigureAwait(false);
                    }
                    _session.Dispose();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("DisposeSession: " + ex.Message);
                }
                _session = null;
            }

            if (_server != null)
            {
                try
                {
                    await _server.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("StopServer: " + ex.Message);
                }
                _server = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeSessionAndServerAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>
    /// Mapping information extracted from a selected OPC UA node for creating a WoT property mapping.
    /// </summary>
    public class NodeMappingInfo
    {
        public string NodeId { get; set; } = string.Empty;
        public string TypeNodeId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsComplex { get; set; }

        /// <summary>True for an ObjectType, which maps through one of its variables (see <see cref="Fields"/>).</summary>
        public bool IsObjectType { get; set; }

        public List<ComplexTypeField> Fields { get; set; } = new();
    }
}
