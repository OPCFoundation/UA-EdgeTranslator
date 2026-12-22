namespace Opc.Ua.Edge.Translator.Diagnostics
{
    using Opc.Ua;
    using Opc.Ua.Server;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Read-only, in-process browser over the running server's address space.
    /// <para>
    /// The UA Cloud Library explorer this is modelled on talks to a *remote*
    /// server over a client session. The translator hosts its own server, so
    /// rather than looping back through a real OPC UA connection (which would
    /// need certificate trust plus credentials) we go straight at the
    /// <see cref="MasterNodeManager"/> that the server already exposes. That
    /// keeps browsing free of network and security round-trips.
    /// </para>
    /// <para>
    /// Like <see cref="DiagnosticsService"/>, this type holds no state and is
    /// defensive throughout: a failure to browse or read one node must never
    /// throw the page, it degrades to an empty result or an error string.
    /// </para>
    /// </summary>
    public sealed class AddressSpaceService
    {
        // No limit: the Explorer browses without a session, so the server cannot hand out a continuation point
        // and a browse of a node with more references than a limit fails with BadNoContinuationPoints as a whole.
        private const uint _maxReferencesPerNode = 0;

        // Bounds the type enumeration behind projection suggestions.
        private const int _maxMappableTypes = 2000;

        private const string WotConNamespaceUri = "http://opcfoundation.org/UA/WoT-Con/";

        /// <summary>
        /// True when the OPC UA server is up and its address space can be browsed.
        /// </summary>
        public bool IsAvailable => TryGetServer(out _);

        /// <summary>
        /// Returns the namespaces registered in the live namespace table. Index 0
        /// is always the OPC UA core namespace.
        /// </summary>
        public IReadOnlyList<NamespaceInfo> GetNamespaces()
        {
            List<NamespaceInfo> namespaces = [];

            try
            {
                if (!TryGetServer(out IServerInternal server))
                {
                    return namespaces;
                }

                NamespaceTable table = server.NamespaceUris;
                string[] uris = table?.ToArray() ?? [];

                for (int i = 0; i < uris.Length; i++)
                {
                    namespaces.Add(new NamespaceInfo(i, uris[i] ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to enumerate the server namespace table for the Explorer.");
            }

            return namespaces;
        }

        /// <summary>
        /// Returns the root of the tree.
        /// <para>
        /// This is the server's Root folder rather than the Objects folder, so
        /// the Types tree (ObjectTypes, VariableTypes, DataTypes,
        /// ReferenceTypes) and Views are browsable alongside the instance
        /// hierarchy.
        /// </para>
        /// </summary>
        public async Task<IReadOnlyList<AddressSpaceNode>> GetRootNodesAsync(CancellationToken cancellationToken = default)
        {
            AddressSpaceNode root = await GetNodeAsync(ObjectIds.RootFolder, cancellationToken).ConfigureAwait(false);

            return root is null ? [] : [root];
        }

        /// <summary>
        /// Node ids the tree should open on first load. Rooted at Root, the
        /// Objects folder is the instance hierarchy an operator wants to see
        /// first, so it is opened for them rather than costing an extra click.
        /// </summary>
        public IReadOnlyList<string> GetDefaultExpandedNodeIds() =>
        [
            ObjectIds.RootFolder.ToString(),
            ObjectIds.ObjectsFolder.ToString()
        ];

        /// <summary>
        /// Browses the hierarchical children of <paramref name="nodeId"/>.
        /// </summary>
        public async Task<IReadOnlyList<AddressSpaceNode>> BrowseChildrenAsync(string nodeId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(nodeId) || !TryParseNodeId(nodeId, out NodeId parsed))
            {
                return [];
            }

            return await BrowseChildrenAsync(parsed, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads the current value of many variable nodes in one operation.
        /// <para>
        /// The Explorer polls this on a timer to show live values next to the
        /// nodes in the tree, so it is deliberately a single batched read: one
        /// call per tick regardless of how many nodes are visible, rather than
        /// one round-trip per node.
        /// </para>
        /// </summary>
        /// <returns>
        /// A map of node id to formatted value. Nodes that are not variables,
        /// or that cannot be read, are omitted so the caller simply shows
        /// nothing for them.
        /// </returns>
        public async Task<IReadOnlyDictionary<string, string>> ReadValuesAsync(IEnumerable<string> nodeIds, CancellationToken cancellationToken = default)
        {
            Dictionary<string, string> values = new(StringComparer.Ordinal);

            if (nodeIds is null)
            {
                return values;
            }

            try
            {
                if (!TryGetServer(out IServerInternal server))
                {
                    return values;
                }

                List<string> ids = [];
                List<ReadValueId> reads = [];

                foreach (string nodeId in nodeIds)
                {
                    if (string.IsNullOrWhiteSpace(nodeId) || !TryParseNodeId(nodeId, out NodeId parsed))
                    {
                        continue;
                    }

                    ids.Add(nodeId);

                    // Value and DataType are read as a pair: a structure value is
                    // an opaque ExtensionObject, and its DataType is what lets us
                    // resolve the StructureDefinition needed to decode it. Both
                    // still travel in the same single batched read.
                    reads.Add(NewRead(parsed, Attributes.Value));
                    reads.Add(NewRead(parsed, Attributes.DataType));
                }

                if (reads.Count == 0)
                {
                    return values;
                }

                ArrayOf<DataValue> results = await ReadAsync(server, reads, cancellationToken).ConfigureAwait(false);

                if (results.IsNull)
                {
                    return values;
                }

                for (int i = 0; i < ids.Count; i++)
                {
                    int valueIndex = i * 2;
                    int dataTypeIndex = valueIndex + 1;

                    if (valueIndex >= results.Count)
                    {
                        break;
                    }

                    DataValue result = results[valueIndex];

                    // Non-variable nodes come back as BadAttributeIdInvalid /
                    // BadNodeIdUnknown. Those are expected (the caller passes in
                    // whatever is on screen), so skip them silently rather than
                    // decorating Objects and Methods with an error string.
                    if (result.IsNull || IsMissingValueAttribute(result.StatusCode))
                    {
                        continue;
                    }

                    if (result.WrappedValue.TryGetValue(out ExtensionObject extension) && dataTypeIndex < results.Count)
                    {
                        results[dataTypeIndex].WrappedValue.TryGetValue(out NodeId dataTypeId);

                        IReadOnlyList<StructureFieldValue> fields =
                            DecodeStructure(server, extension, dataTypeId);

                        if (fields.Count > 0)
                        {
                            values[ids[i]] = FormatStructureSummary(fields);
                            continue;
                        }
                    }
                    else if (result.WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> extensions) && dataTypeIndex < results.Count)
                    {
                        results[dataTypeIndex].WrappedValue.TryGetValue(out NodeId dataTypeId);

                        IReadOnlyList<StructureFieldValue> elements =
                            DecodeStructureArray(server, extensions, dataTypeId);

                        if (elements.Count > 0)
                        {
                            values[ids[i]] = FormatStructureArraySummary(elements);
                            continue;
                        }
                    }

                    values[ids[i]] = FormatValue(result);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to batch-read values for the Explorer.");
            }

            return values;
        }

        private static bool IsMissingValueAttribute(StatusCode statusCode)
        {
            return statusCode == StatusCodes.BadAttributeIdInvalid
                || statusCode == StatusCodes.BadNodeIdUnknown
                || statusCode == StatusCodes.BadNodeIdInvalid;
        }

        private async Task<IReadOnlyList<AddressSpaceNode>> BrowseChildrenAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            List<AddressSpaceNode> children = [];

            try
            {
                if (!TryGetServer(out IServerInternal server))
                {
                    return children;
                }

                ArrayOf<ReferenceDescription> references = await BrowseAsync(server, nodeId, cancellationToken).ConfigureAwait(false);

                // A node can be reached through more than one hierarchical
                // reference (for example both Organizes and HasComponent), so
                // the same target can come back several times. The tree keys
                // siblings by node id, and duplicate keys are a hard render
                // error in Blazor, so collapse them to the first occurrence.
                HashSet<string> seen = new(StringComparer.Ordinal);
                List<NodeId> targets = [];

                foreach (ReferenceDescription reference in references)
                {
                    NodeId targetId = ExpandedNodeId.ToNodeId(reference.NodeId, server.NamespaceUris);
                    if (targetId.IsNull)
                    {
                        // External/unreachable target
                        continue;
                    }

                    string id = targetId.ToString();
                    if (!seen.Add(id))
                    {
                        continue;
                    }

                    children.Add(new AddressSpaceNode
                    {
                        Id = id,
                        Text = GetNodeText(reference),
                        NodeClass = reference.NodeClass.ToString(),
                        Icon = ResolveNodeIcon(server, reference, targetId),
                        NamespaceIndex = targetId.NamespaceIndex,

                        // Provisionally true; resolved accurately below so the
                        // tree never offers an expander that opens onto nothing.
                        HasChildren = true
                    });

                    targets.Add(targetId);
                }

                await ResolveHasChildrenAsync(server, children, targets, cancellationToken).ConfigureAwait(false);

                // Tie-break on the node id so that siblings sharing a display
                // name keep a stable, repeatable order between refreshes.
                children.Sort(static (a, b) =>
                {
                    int byText = string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase);

                    return byText != 0 ? byText : string.CompareOrdinal(a.Id, b.Id);
                });
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to browse children of {NodeId} for the Explorer.", nodeId);
            }

            return children;
        }

        /// <summary>
        /// Determines, for each freshly browsed child, whether it actually has
        /// hierarchical children of its own.
        /// <para>
        /// This is what lets the tree hide the expander on leaf nodes instead of
        /// offering one that opens onto "(no children)". The whole set is
        /// resolved in a single Browse call - <c>BrowseAsync</c> accepts a
        /// collection of descriptions - so one expansion still costs one extra
        /// round-trip rather than one per child. Only the first reference of
        /// each node is needed, hence <c>maxReferencesPerNode: 1</c>.
        /// </para>
        /// </summary>
        private static async Task ResolveHasChildrenAsync(
            IServerInternal server,
            List<AddressSpaceNode> children,
            List<NodeId> targets,
            CancellationToken cancellationToken)
        {
            if (targets.Count == 0)
            {
                return;
            }

            try
            {
                List<BrowseDescription> nodesToBrowse = [];

                foreach (NodeId target in targets)
                {
                    nodesToBrowse.Add(new BrowseDescription
                    {
                        NodeId = target,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        NodeClassMask = 0,
                        ResultMask = (uint)BrowseResultMask.None
                    });
                }

                var browseResponse = await server.NodeManager.BrowseAsync(
                    CreateContext(),
                    null,
                    1,
                    nodesToBrowse,
                    cancellationToken).ConfigureAwait(false);

                ArrayOf<BrowseResult> results = browseResponse.Item1;

                if (results.IsNull)
                {
                    return;
                }

                for (int i = 0; i < children.Count && i < results.Count; i++)
                {
                    BrowseResult result = results[i];

                    // On a bad status leave the expander in place: better to
                    // offer an expansion that turns out empty than to hide a
                    // branch the user cannot then reach.
                    if (result is null || StatusCode.IsBad(result.StatusCode))
                    {
                        continue;
                    }

                    children[i].HasChildren = !result.References.IsNull && result.References.Count > 0;
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to resolve child counts for the Explorer.");
            }
        }

        /// <summary>
        /// Reads the attribute detail set shown in the Explorer's right-hand panel.
        /// </summary>
        public async Task<NodeDetail> GetNodeDetailAsync(string nodeId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(nodeId) || !TryParseNodeId(nodeId, out NodeId parsed))
            {
                return new NodeDetail { NodeId = nodeId ?? string.Empty, Error = "The node id could not be parsed." };
            }

            try
            {
                if (!TryGetServer(out IServerInternal server))
                {
                    return new NodeDetail { NodeId = nodeId, Error = "The OPC UA server is not running." };
                }

                // Attributes common to every node class.
                ArrayOf<ReadValueId> reads = new ReadValueId[]
                {
                    NewRead(parsed, Attributes.NodeClass),
                    NewRead(parsed, Attributes.BrowseName),
                    NewRead(parsed, Attributes.DisplayName),
                    NewRead(parsed, Attributes.Description),
                    NewRead(parsed, Attributes.WriteMask),
                    NewRead(parsed, Attributes.UserWriteMask),

                    // Variable-only attributes. Unsupported attributes come back
                    // as BadAttributeIdInvalid rather than failing the batch, so
                    // a single round-trip covers every node class.
                    NewRead(parsed, Attributes.Value),
                    NewRead(parsed, Attributes.DataType),
                    NewRead(parsed, Attributes.ValueRank),
                    NewRead(parsed, Attributes.AccessLevel),
                    NewRead(parsed, Attributes.UserAccessLevel),
                };

                ArrayOf<DataValue> values = await ReadAsync(server, reads, cancellationToken).ConfigureAwait(false);

                if (values.IsNull || values.Count < reads.Count)
                {
                    return new NodeDetail { NodeId = nodeId, Error = "The node attributes could not be read." };
                }

                string displayName = FormatValue(values[2]);
                string nodeClass = FormatNodeClass(values[0]);

                List<NodeAttribute> attributes =
                [
                    new NodeAttribute("NodeId", parsed.ToString()),
                    new NodeAttribute("NodeClass", nodeClass),
                    new NodeAttribute("BrowseName", FormatValue(values[1])),
                    new NodeAttribute("DisplayName", displayName),
                    new NodeAttribute("Description", FormatValue(values[3])),
                    new NodeAttribute("WriteMask", FormatValue(values[4])),
                    new NodeAttribute("UserWriteMask", FormatValue(values[5])),
                ];

                List<NodeAttribute> valueAttributes = [];
                IReadOnlyList<StructureFieldValue> fields = [];

                // Only surface the value block when the node actually has one.
                if (StatusCode.IsGood(values[6].StatusCode) || StatusCode.IsGood(values[7].StatusCode))
                {
                    // A structure arrives as an ExtensionObject holding an opaque
                    // binary body. Decode it so the panel can show named fields
                    // instead of a byte count; an array of structures shows one
                    // row per element.
                    string summary = null;
                    values[7].WrappedValue.TryGetValue(out NodeId valueDataTypeId);
                    if (values[6].WrappedValue.TryGetValue(out ExtensionObject extension))
                    {
                        fields = DecodeStructure(server, extension, valueDataTypeId);
                        summary = fields.Count > 0 ? FormatStructureSummary(fields) : null;
                    }
                    else if (values[6].WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> extensions))
                    {
                        fields = DecodeStructureArray(server, extensions, valueDataTypeId);
                        summary = fields.Count > 0 ? FormatStructureArraySummary(fields) : null;
                    }

                    valueAttributes.Add(new NodeAttribute("Value", summary ?? FormatValue(values[6])));
                    valueAttributes.Add(new NodeAttribute("Status", values[6].StatusCode.ToString()));
                    valueAttributes.Add(new NodeAttribute("SourceTimestamp", FormatTimestamp(values[6].SourceTimestamp)));
                    valueAttributes.Add(new NodeAttribute("ServerTimestamp", FormatTimestamp(values[6].ServerTimestamp)));
                    valueAttributes.Add(new NodeAttribute("DataType", FormatDataType(values[7], server)));
                    valueAttributes.Add(new NodeAttribute("ValueRank", FormatValueRank(values[8])));
                    valueAttributes.Add(new NodeAttribute("AccessLevel", FormatAccessLevel(values[9])));
                    valueAttributes.Add(new NodeAttribute("UserAccessLevel", FormatAccessLevel(values[10])));
                }

                return new NodeDetail
                {
                    NodeId = parsed.ToString(),
                    DisplayName = string.IsNullOrEmpty(displayName) ? parsed.ToString() : displayName,
                    NodeClass = nodeClass,
                    NamespaceUri = GetNamespaceUri(server, parsed.NamespaceIndex),
                    Attributes = attributes,
                    ValueAttributes = valueAttributes,
                    Fields = fields,
                    References = await GetReferencesAsync(server, parsed, cancellationToken).ConfigureAwait(false)
                };
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to read details of {NodeId} for the Explorer.", nodeId);

                return new NodeDetail { NodeId = nodeId, Error = "The node could not be read: " + ex.Message };
            }
        }

        /// <summary>
        /// Returns the Types folder as the root of the OPC UA Mappings page's type tree, so it
        /// shows the OPC UA types (core and every loaded companion model) a WoT property can
        /// be mapped onto, without the instance hierarchy.
        /// </summary>
        public async Task<IReadOnlyList<AddressSpaceNode>> GetTypesRootNodesAsync(CancellationToken cancellationToken = default)
        {
            AddressSpaceNode root = await GetNodeAsync(ObjectIds.TypesFolder, cancellationToken).ConfigureAwait(false);

            return root is null ? [] : [root];
        }

        /// <summary>
        /// Resolves what mapping a WoT property onto <paramref name="nodeId"/> means: a
        /// DataType maps directly (structures through one of their fields), a Variable maps
        /// onto its DataType, and an ObjectType maps through one of its variables, matched
        /// by display name like the registry's target-variable resolution does.
        /// </summary>
        public async Task<NodeMappingInfo> GetNodeMappingAsync(string nodeId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(nodeId) || !TryParseNodeId(nodeId, out NodeId parsed))
            {
                return new NodeMappingInfo { NodeId = nodeId ?? string.Empty, Error = "The node id could not be parsed." };
            }

            try
            {
                if (!TryGetServer(out IServerInternal server))
                {
                    return new NodeMappingInfo { NodeId = nodeId, Error = "The OPC UA server is not running." };
                }

                ArrayOf<ReadValueId> reads = new ReadValueId[]
                {
                    NewRead(parsed, Attributes.NodeClass),
                    NewRead(parsed, Attributes.DisplayName),
                    NewRead(parsed, Attributes.DataType)
                };

                ArrayOf<DataValue> values = await ReadAsync(server, reads, cancellationToken).ConfigureAwait(false);
                if (values.IsNull || values.Count < reads.Count || !values[0].WrappedValue.TryGetValue(out int rawNodeClass))
                {
                    return new NodeMappingInfo { NodeId = nodeId, Error = "The node could not be read." };
                }

                NodeClass nodeClass = (NodeClass)rawNodeClass;
                string displayName = FormatValue(values[1]);
                if (string.IsNullOrEmpty(displayName))
                {
                    displayName = parsed.ToString();
                }

                NodeId typeId;
                IReadOnlyList<MappingField> fields;
                switch (nodeClass)
                {
                    case NodeClass.Variable:
                        if (!values[2].WrappedValue.TryGetValue(out typeId) || typeId.IsNull)
                        {
                            return new NodeMappingInfo { NodeId = nodeId, DisplayName = displayName, Error = $"The variable {displayName} has no data type." };
                        }

                        fields = await GetStructureFieldsAsync(server, typeId, cancellationToken).ConfigureAwait(false);
                        break;

                    case NodeClass.DataType:
                        typeId = parsed;
                        fields = await GetStructureFieldsAsync(server, typeId, cancellationToken).ConfigureAwait(false);
                        break;

                    case NodeClass.ObjectType:
                        typeId = parsed;
                        fields = await GetObjectTypeVariablesAsync(server, typeId, cancellationToken).ConfigureAwait(false);
                        if (fields.Count == 0)
                        {
                            return new NodeMappingInfo { NodeId = nodeId, DisplayName = displayName, Error = $"The ObjectType {displayName} has no variables a WoT property could be mapped onto." };
                        }

                        break;

                    default:
                        return new NodeMappingInfo { NodeId = nodeId, DisplayName = displayName, Error = $"{displayName} is a {nodeClass}; drag a DataType, an ObjectType or a Variable onto a WoT property." };
                }

                return new NodeMappingInfo
                {
                    NodeId = parsed.ToString(),
                    DisplayName = displayName,
                    TypeNodeId = ToExpandedNodeIdString(server, typeId),
                    NamespaceUri = typeId.NamespaceIndex == 0 ? string.Empty : GetNamespaceUri(server, typeId.NamespaceIndex),
                    IsObjectType = nodeClass == NodeClass.ObjectType,
                    Fields = fields
                };
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to resolve the mapping of {NodeId} for the OPC UA Mappings page.", nodeId);

                return new NodeMappingInfo { NodeId = nodeId, Error = "The node could not be read: " + ex.Message };
            }
        }

        /// <summary>
        /// Every type a WoT property could be mapped onto, for suggesting mappings: the
        /// ObjectTypes (except events) with their variables and the structure DataTypes with
        /// their fields, of the namespaces <paramref name="includeNamespace"/> accepts. The
        /// OPC UA core and the WoT Connectivity namespaces are never included.
        /// </summary>
        public async Task<IReadOnlyList<Suggestions.MappableType>> GetMappableTypesAsync(Func<string, bool> includeNamespace = null, CancellationToken cancellationToken = default)
        {
            List<Suggestions.MappableType> types = [];
            if (!TryGetServer(out IServerInternal server))
            {
                return types;
            }

            try
            {
                List<(NodeId Id, bool IsObjectType)> candidates = [];
                HashSet<NodeId> visited = [];
                Queue<(NodeId Id, bool IsObjectType)> queue = new();
                queue.Enqueue((ObjectTypeIds.BaseObjectType, true));
                queue.Enqueue((DataTypeIds.Structure, false));

                while (queue.Count > 0 && candidates.Count < _maxMappableTypes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (NodeId id, bool isObjectType) = queue.Dequeue();
                    if (!visited.Add(id) || id == ObjectTypeIds.BaseEventType)
                    {
                        continue;
                    }

                    if (id.NamespaceIndex != 0)
                    {
                        string uri = GetNamespaceUri(server, id.NamespaceIndex);
                        if (!string.IsNullOrEmpty(uri)
                            && !string.Equals(uri, WotConNamespaceUri, StringComparison.Ordinal)
                            && (includeNamespace is null || includeNamespace(uri)))
                        {
                            candidates.Add((id, isObjectType));
                        }
                    }

                    foreach (var subType in server.TypeTree.FindSubTypes(id))
                    {
                        NodeId subTypeId = ExpandedNodeId.ToNodeId(subType, server.NamespaceUris);
                        if (!subTypeId.IsNull)
                        {
                            queue.Enqueue((subTypeId, isObjectType));
                        }
                    }
                }

                if (candidates.Count == 0)
                {
                    return types;
                }

                ArrayOf<ReadValueId> reads = candidates
                    .SelectMany(c => new[] { NewRead(c.Id, Attributes.DisplayName), NewRead(c.Id, Attributes.IsAbstract) })
                    .ToArray();
                ArrayOf<DataValue> values = await ReadAsync(server, reads, cancellationToken).ConfigureAwait(false);

                for (int i = 0; i < candidates.Count; i++)
                {
                    (NodeId id, bool isObjectType) = candidates[i];
                    string displayName = !values.IsNull && 2 * i < values.Count ? FormatValue(values[2 * i]) : string.Empty;
                    bool isAbstract = !values.IsNull && 2 * i + 1 < values.Count && values[2 * i + 1].WrappedValue.TryGetValue(out bool flag) && flag;

                    IReadOnlyList<MappingField> fields = isObjectType
                        ? await GetObjectTypeVariablesAsync(server, id, cancellationToken).ConfigureAwait(false)
                        : await GetStructureFieldsAsync(server, id, cancellationToken).ConfigureAwait(false);
                    if (fields.Count == 0)
                    {
                        continue;
                    }

                    types.Add(new Suggestions.MappableType(
                        ToExpandedNodeIdString(server, id),
                        string.IsNullOrEmpty(displayName) ? id.ToString() : displayName,
                        GetNamespaceUri(server, id.NamespaceIndex),
                        isObjectType,
                        isAbstract,
                        fields));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Warning(ex, "Enumerating the mappable OPC UA types for a mapping suggestion failed.");
            }

            return types;
        }

        /// <summary>The fields of a structure DataType, from its DataTypeDefinition; empty for any other type.</summary>
        private static async Task<IReadOnlyList<MappingField>> GetStructureFieldsAsync(IServerInternal server, NodeId dataTypeId, CancellationToken cancellationToken)
        {
            List<MappingField> fields = [];

            ArrayOf<DataValue> values = await ReadAsync(server, new ReadValueId[] { NewRead(dataTypeId, Attributes.DataTypeDefinition) }, cancellationToken).ConfigureAwait(false);
            if (values.IsNull || values.Count == 0
                || !values[0].WrappedValue.TryGetValue(out ExtensionObject extension)
                || !extension.TryGetValue(out StructureDefinition definition, null)
                || definition.Fields.IsNull)
            {
                return fields;
            }

            foreach (StructureField field in definition.Fields)
            {
                string name = field.Name ?? string.Empty;
                fields.Add(new MappingField(name, name, FormatTypeName(server, field.DataType)));
            }

            return fields;
        }

        /// <summary>
        /// The variables an instance of the ObjectType carries: its own HasComponent and
        /// HasProperty children. uav:mapByFieldPath names one of them by display name,
        /// placeholders such as "&lt;MeasurementValue&gt;" included.
        /// </summary>
        private static async Task<IReadOnlyList<MappingField>> GetObjectTypeVariablesAsync(IServerInternal server, NodeId objectTypeId, CancellationToken cancellationToken)
        {
            List<(string Name, NodeId Id)> variables = [];

            ArrayOf<ReferenceDescription> references = await BrowseAsync(server, objectTypeId, cancellationToken, ReferenceTypeIds.Aggregates).ConfigureAwait(false);
            foreach (ReferenceDescription reference in references)
            {
                if (reference.NodeClass != NodeClass.Variable
                    || (reference.ReferenceTypeId != ReferenceTypeIds.HasComponent && reference.ReferenceTypeId != ReferenceTypeIds.HasProperty))
                {
                    continue;
                }

                NodeId id = ExpandedNodeId.ToNodeId(reference.NodeId, server.NamespaceUris);
                string name = reference.DisplayName.Text;
                variables.Add((string.IsNullOrEmpty(name) ? reference.BrowseName.Name ?? string.Empty : name, id));
            }

            List<MappingField> fields = [];
            if (variables.Count == 0)
            {
                return fields;
            }

            ArrayOf<ReadValueId> reads = variables.Select(v => NewRead(v.Id, Attributes.DataType)).ToArray();
            ArrayOf<DataValue> dataTypes = await ReadAsync(server, reads, cancellationToken).ConfigureAwait(false);

            for (int i = 0; i < variables.Count; i++)
            {
                string dataType = !dataTypes.IsNull && i < dataTypes.Count && dataTypes[i].WrappedValue.TryGetValue(out NodeId dataTypeId)
                    ? FormatTypeName(server, dataTypeId)
                    : string.Empty;

                fields.Add(new MappingField(variables[i].Name, variables[i].Name, dataType));
            }

            return fields;
        }

        /// <summary>A built-in type by name (Double, String, ...), anything else as an expanded node id.</summary>
        private static string FormatTypeName(IServerInternal server, NodeId dataTypeId)
        {
            if (dataTypeId.IsNull)
            {
                return string.Empty;
            }

            BuiltInType builtInType = TypeInfo.GetBuiltInType(dataTypeId);

            return dataTypeId.NamespaceIndex == 0 && builtInType != BuiltInType.Null && builtInType != BuiltInType.ExtensionObject
                ? builtInType.ToString()
                : ToExpandedNodeIdString(server, dataTypeId);
        }

        /// <summary>A node id with its namespace URI, e.g. <c>nsu=http://opcfoundation.org/UA/PNEM/;i=3005</c>.</summary>
        private static string ToExpandedNodeIdString(IServerInternal server, NodeId nodeId)
        {
            return NodeId.ToExpandedNodeId(nodeId, server.NamespaceUris).ToString() ?? nodeId.ToString();
        }

        /// <summary>
        /// Builds a single tree node for an arbitrary node id, used to seed the root.
        /// </summary>
        private async Task<AddressSpaceNode> GetNodeAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            try
            {
                if (!TryGetServer(out IServerInternal server))
                {
                    return null;
                }

                ArrayOf<ReadValueId> reads = new ReadValueId[] { NewRead(nodeId, Attributes.DisplayName), NewRead(nodeId, Attributes.NodeClass) };
                ArrayOf<DataValue> values = await ReadAsync(server, reads, cancellationToken).ConfigureAwait(false);

                string text = values.Count == 2 ? FormatValue(values[0]) : string.Empty;

                return new AddressSpaceNode
                {
                    Id = nodeId.ToString(),
                    Text = string.IsNullOrEmpty(text) ? nodeId.ToString() : text,
                    NodeClass = values.Count == 2 ? FormatNodeClass(values[1]) : NodeClass.Object.ToString(),
                    NamespaceIndex = nodeId.NamespaceIndex,
                    HasChildren = true
                };
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to resolve root node {NodeId} for the Explorer.", nodeId);

                return null;
            }
        }

        private async Task<IReadOnlyList<NodeReferenceInfo>> GetReferencesAsync(IServerInternal server, NodeId nodeId, CancellationToken cancellationToken)
        {
            List<NodeReferenceInfo> result = [];

            try
            {
                // Both directions, all reference types, so the panel shows the
                // node's full relationship set rather than just its children.
                ArrayOf<ReferenceDescription> references = await BrowseAsync(
                    server,
                    nodeId,
                    cancellationToken,
                    ReferenceTypeIds.References,
                    BrowseDirection.Both).ConfigureAwait(false);

                foreach (ReferenceDescription reference in references)
                {
                    result.Add(new NodeReferenceInfo(
                        GetReferenceTypeName(server, reference.ReferenceTypeId),
                        reference.IsForward ? "Forward" : "Inverse",
                        GetNodeText(reference),
                        reference.NodeId.IsNull ? string.Empty : reference.NodeId.ToString()));
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to read references of {NodeId} for the Explorer.", nodeId);
            }

            return result;
        }

        /// <summary>
        /// Picks the icon key for a node using the UA-NodeSetEditor rules: instances are
        /// iconised by the type family of their TypeDefinition (FolderType -> folder,
        /// PropertyType -> property, ConditionType -> condition), ObjectTypes are iconised
        /// by the nearest family they derive from (ConditionType -> condition,
        /// BaseEventType -> eventType, BaseInterfaceType -> interfaceType), and everything
        /// else falls back to its NodeClass glyph. An Object typed by a non-Condition event
        /// type keeps the object glyph: only Conditions exist as instances.
        /// </summary>
        private static string ResolveNodeIcon(IServerInternal server, ReferenceDescription reference, NodeId nodeId)
        {
            switch (reference.NodeClass)
            {
                case NodeClass.Object:
                    if (IsTypeOf(server, reference.TypeDefinition, ObjectTypeIds.FolderType))
                    {
                        return "folder";
                    }

                    return IsTypeOf(server, reference.TypeDefinition, ObjectTypeIds.ConditionType) ? "condition" : "object";

                case NodeClass.Variable:
                    return IsTypeOf(server, reference.TypeDefinition, VariableTypeIds.PropertyType) ? "property" : "dataVariable";

                case NodeClass.Method:
                    return "method";

                case NodeClass.View:
                    return "view";

                case NodeClass.ObjectType:
                    if (IsTypeOf(server, nodeId, ObjectTypeIds.ConditionType))
                    {
                        return "condition";
                    }

                    if (IsTypeOf(server, nodeId, ObjectTypeIds.BaseEventType))
                    {
                        return "eventType";
                    }

                    return IsTypeOf(server, nodeId, ObjectTypeIds.BaseInterfaceType) ? "interfaceType" : "objectType";

                case NodeClass.VariableType:
                    return "variableType";

                case NodeClass.DataType:
                    return "dataType";

                case NodeClass.ReferenceType:
                    return "referenceType";

                default:
                    return "unknown";
            }
        }

        private static bool IsTypeOf(IServerInternal server, ExpandedNodeId typeId, NodeId superTypeId)
        {
            NodeId type = ExpandedNodeId.ToNodeId(typeId, server.NamespaceUris);

            return !type.IsNull && server.TypeTree.IsTypeOf(type, superTypeId);
        }

        private static async Task<ArrayOf<ReferenceDescription>> BrowseAsync(
            IServerInternal server,
            NodeId nodeId,
            CancellationToken cancellationToken,
            NodeId referenceTypeId = default,
            BrowseDirection direction = BrowseDirection.Forward)
        {
            ArrayOf<BrowseDescription> nodesToBrowse = new BrowseDescription[]
            {
                new BrowseDescription
                {
                    NodeId = nodeId,
                    BrowseDirection = direction,
                    ReferenceTypeId = referenceTypeId.IsNull ? ReferenceTypeIds.HierarchicalReferences : referenceTypeId,
                    IncludeSubtypes = true,
                    NodeClassMask = 0,
                    ResultMask = (uint)BrowseResultMask.All
                }
            };

            // Off the circuit thread for the same reason as ReadAsync.
            var browseResponse = await Task.Run(
                async () => await server.NodeManager.BrowseAsync(
                    CreateContext(),
                    null,
                    _maxReferencesPerNode,
                    nodesToBrowse,
                    cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            ArrayOf<BrowseResult> results = browseResponse.Item1;

            if (results.IsNull || results.Count == 0)
            {
                return ArrayOf<ReferenceDescription>.Empty;
            }

            if (StatusCode.IsBad(results[0].StatusCode))
            {
                // Otherwise the tree just shows an empty node, with no hint why.
                Log.Logger.Warning("The Explorer could not browse {NodeId}: {StatusCode}", nodeId, results[0].StatusCode);
                return ArrayOf<ReferenceDescription>.Empty;
            }

            return results[0].References.IsNull ? ArrayOf<ReferenceDescription>.Empty : results[0].References;
        }

        private static async Task<ArrayOf<DataValue>> ReadAsync(IServerInternal server, ArrayOf<ReadValueId> reads, CancellationToken cancellationToken)
        {
            // Run on the thread pool, not the Blazor circuit: WoT-Con direct-read
            // handlers call protocol drivers whose ReadAsync is often synchronous
            // (e.g. BACnet/Rockwell return Task.FromResult(ReadCore(...))) and can
            // block for seconds on timeouts. Executed inline, that blocks the
            // circuit's synchronization context and freezes the whole UI.
            (ArrayOf<DataValue> values, _) = await Task.Run(
                async () => await server.NodeManager.ReadAsync(
                    CreateContext(),
                    0,
                    TimestampsToReturn.Both,
                    reads,
                    cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            return values;
        }

        /// <summary>
        /// Builds a synthetic operation context. There is no client session
        /// behind the diagnostics UI, so we present the request as an internal
        /// system-user read. Access to the dashboard is already gated by HTTP
        /// Basic auth against the same credentials the OPC UA server uses
        /// (see <c>DiagnosticsWebHost</c>), and this service is read-only.
        /// </summary>
        private static OperationContext CreateContext()
        {
            RequestHeader header = new()
            {
                Timestamp = DateTime.UtcNow,
                TimeoutHint = 10000,
                ReturnDiagnostics = 0
            };

            return new OperationContext(header, new SecureChannelContext(string.Empty, null, RequestEncoding.Binary), RequestType.Browse, RequestLifetime.None, new UserIdentity());
        }

        private static ReadValueId NewRead(NodeId nodeId, uint attributeId) => new() { NodeId = nodeId, AttributeId = attributeId };

        /// <summary>
        /// False until the OPC UA server has started: while it onboards the assets in settings/
        /// its address space is still being built, so browsing or reading it fails.
        /// </summary>
        public bool IsServerRunning => TryGetServer(out _);

        private static bool TryGetServer(out IServerInternal server)
        {
            server = null;

            try
            {
                server = UANodeManager.Instance?.Server;

                return server?.NodeManager is not null && server.IsRunning;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryParseNodeId(string nodeId, out NodeId parsed)
        {
            parsed = NodeId.Null;

            try
            {
                parsed = NodeId.Parse(nodeId);

                return !parsed.IsNull;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string GetNodeText(ReferenceDescription reference)
        {
            string text = reference.DisplayName.Text;

            if (string.IsNullOrEmpty(text))
            {
                text = reference.BrowseName.Name;
            }

            return string.IsNullOrEmpty(text) ? (reference.NodeId.IsNull ? string.Empty : reference.NodeId.ToString()) : text;
        }

        private static string GetReferenceTypeName(IServerInternal server, NodeId referenceTypeId)
        {
            if (referenceTypeId.IsNull)
            {
                return string.Empty;
            }

            try
            {
                // The browse name of the reference type is far more useful than
                // its numeric id ("Organizes" vs "i=35"). Every node manager registers
                // the reference types it loads in the server's type tree.
                QualifiedName browseName = server.TypeTree.FindReferenceTypeName(referenceTypeId);

                if (!browseName.IsNull && !string.IsNullOrEmpty(browseName.Name))
                {
                    return browseName.Name;
                }
            }
            catch (Exception)
            {
                // fall through to the raw id
            }

            return referenceTypeId.ToString();
        }

        private static string GetNamespaceUri(IServerInternal server, ushort namespaceIndex)
        {
            try
            {
                return server.NamespaceUris?.GetString(namespaceIndex) ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string FormatNodeClass(DataValue value)
        {
            if (value.WrappedValue.TryGetValue(out int raw) && Enum.IsDefined(typeof(NodeClass), raw))
            {
                return ((NodeClass)raw).ToString();
            }

            return value.IsNull ? string.Empty : value.WrappedValue.ToString() ?? string.Empty;
        }

        private static string FormatDataType(DataValue value, IServerInternal server)
        {
            if (value.WrappedValue.TryGetValue(out NodeId dataTypeId) && !dataTypeId.IsNull)
            {
                // Built-in types resolve to a friendly name; anything else falls
                // back to the qualified id.
                string name = TypeInfo.GetBuiltInType(dataTypeId).ToString();

                return name == BuiltInType.Null.ToString()
                    ? GetNamespaceQualifiedId(server, dataTypeId)
                    : name;
            }

            return FormatValue(value);
        }

        private static string GetNamespaceQualifiedId(IServerInternal server, NodeId nodeId)
        {
            string uri = GetNamespaceUri(server, nodeId.NamespaceIndex);

            return string.IsNullOrEmpty(uri) ? nodeId.ToString() : string.Create(CultureInfo.InvariantCulture, $"{nodeId} ({uri})");
        }

        private static string FormatValueRank(DataValue value)
        {
            if (value.WrappedValue.TryGetValue(out int rank))
            {
                return rank switch
                {
                    ValueRanks.Scalar => "Scalar",
                    ValueRanks.OneDimension => "OneDimension",
                    ValueRanks.OneOrMoreDimensions => "OneOrMoreDimensions",
                    ValueRanks.Any => "Any",
                    ValueRanks.ScalarOrOneDimension => "ScalarOrOneDimension",
                    _ => rank.ToString(CultureInfo.InvariantCulture)
                };
            }

            return FormatValue(value);
        }

        private static string FormatAccessLevel(DataValue value)
        {
            if (value.WrappedValue.TryGetValue(out byte level))
            {
                List<string> parts = [];

                if ((level & AccessLevels.CurrentRead) != 0)
                {
                    parts.Add("Read");
                }

                if ((level & AccessLevels.CurrentWrite) != 0)
                {
                    parts.Add("Write");
                }

                if ((level & AccessLevels.HistoryRead) != 0)
                {
                    parts.Add("HistoryRead");
                }

                if ((level & AccessLevels.HistoryWrite) != 0)
                {
                    parts.Add("HistoryWrite");
                }

                return parts.Count == 0 ? "None" : string.Join(", ", parts);
            }

            return FormatValue(value);
        }

        private static string FormatTimestamp(DateTimeUtc timestamp)
        {
            return timestamp.IsNull || timestamp == DateTimeUtc.MinValue
                ? string.Empty
                : timestamp.ToDateTime().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Decodes a structure (UDT) value into its named fields.
        /// <para>
        /// The translator stores structures as an <see cref="ExtensionObject"/>
        /// whose body is a positionally binary-encoded <c>byte[]</c> written by
        /// <c>UANodeManager.EncodeField</c> (values served through the WoT
        /// Connectivity registry carry a decoded structure, which is binary-encoded
        /// into that same layout first). There is no self-describing header,
        /// so the only way to read it back is to walk the
        /// <see cref="StructureDefinition"/> fields in declaration order using
        /// the same type switch the encoder used. This mirror must stay in
        /// lockstep with <c>EncodeField</c>.
        /// </para>
        /// </summary>
        private static IReadOnlyList<StructureFieldValue> DecodeStructure(IServerInternal server, ExtensionObject extension, NodeId dataTypeId)
        {
            List<StructureFieldValue> fields = [];

            if (extension.IsNull)
            {
                return fields;
            }

            ServiceMessageContext messageContext = ServiceMessageContext.Create(Program.Telemetry);
            messageContext.NamespaceUris = server.NamespaceUris;

            byte[] body;
            if (extension.TryGetAsBinary(out ByteString bodyBytes))
            {
                body = bodyBytes.IsEmpty ? null : bodyBytes.ToArray();
            }
            else if (extension.TryGetValue(out IEncodeable encodeable))
            {
                // Values served through the WoT Connectivity registry carry a decoded
                // structure; its binary encoding has the same positional layout.
                try
                {
                    using BinaryEncoder encoder = new(messageContext);
                    encodeable.Encode(encoder);
                    body = encoder.CloseAndReturnBuffer();
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Failed to encode structure value for data type {DataType}.", dataTypeId);
                    return fields;
                }
            }
            else
            {
                return fields;
            }

            if (body == null || body.Length == 0)
            {
                return fields;
            }

            StructureDefinition definition = GetStructureDefinition(dataTypeId);

            if (definition?.Fields is null || definition.Fields.Count == 0)
            {
                return fields;
            }

            try
            {
                using BinaryDecoder decoder = new(body, messageContext);

                foreach (StructureField field in definition.Fields)
                {
                    if (!TryDecodeField(decoder, field, 0, out string value, out string typeName))
                    {
                        // An unsupported field type means every following field
                        // would be read at the wrong offset, so stop rather than
                        // present garbage.
                        fields.Add(new StructureFieldValue(field.Name, typeName, "(unsupported type)"));
                        break;
                    }

                    fields.Add(new StructureFieldValue(field.Name, typeName, value));
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to decode structure value for data type {DataType}.", dataTypeId);
            }

            return fields;
        }

        /// <summary>
        /// Decodes every element of an array of structures; one entry per element
        /// (named <c>[index]</c>), or none when any element cannot be decoded.
        /// </summary>
        private static IReadOnlyList<StructureFieldValue> DecodeStructureArray(IServerInternal server, ArrayOf<ExtensionObject> extensions, NodeId dataTypeId)
        {
            List<StructureFieldValue> elements = [];

            if (extensions.IsNull)
            {
                return elements;
            }

            string typeName = GetFieldTypeName(dataTypeId);
            for (int i = 0; i < extensions.Count && i < MaxDecodedArrayElements; i++)
            {
                IReadOnlyList<StructureFieldValue> fields = DecodeStructure(server, extensions[i], dataTypeId);
                if (fields.Count == 0)
                {
                    return [];
                }

                elements.Add(new StructureFieldValue(
                    string.Create(CultureInfo.InvariantCulture, $"[{i}]"),
                    typeName,
                    FormatStructureSummary(fields)));
            }

            return elements;
        }

        private const int MaxDecodedArrayElements = 100;

        private const int MaxDecodedArrayFieldLength = 65535;

        private const int MaxStructureNestingDepth = 8;

        /// <summary>
        /// Reads one field. Mirrors <c>UANodeManager.EncodeField</c>: an array
        /// field is an Int32 length followed by its elements, a nested structure
        /// field has its own fields inline, anything else is a built-in scalar.
        /// Returns false for anything that encoder cannot write, since the byte
        /// offsets would then be unknown.
        /// </summary>
        private static bool TryDecodeField(BinaryDecoder decoder, StructureField field, int depth, out string value, out string typeName)
        {
            value = string.Empty;
            typeName = string.Empty;

            if (field is null || field.DataType.IsNull || depth > MaxStructureNestingDepth)
            {
                return false;
            }

            if (field.ValueRank >= ValueRanks.OneDimension)
            {
                typeName = GetFieldTypeName(field.DataType) + "[]";

                int count = decoder.ReadInt32(field.Name);
                if (count < 0 || count > MaxDecodedArrayFieldLength)
                {
                    return false;
                }

                StructureField elementField = new()
                {
                    Name = field.Name,
                    DataType = field.DataType,
                    ValueRank = ValueRanks.Scalar
                };

                List<string> elements = new(count);
                for (int i = 0; i < count; i++)
                {
                    if (!TryDecodeField(decoder, elementField, depth + 1, out string element, out _))
                    {
                        return false;
                    }

                    elements.Add(element);
                }

                value = FormatArraySummary(elements, count);
                return true;
            }

            if (field.DataType.NamespaceIndex != 0)
            {
                typeName = GetFieldTypeName(field.DataType);

                StructureDefinition nested = GetStructureDefinition(field.DataType);
                if (nested?.Fields is null || nested.Fields.Count == 0)
                {
                    return false;
                }

                List<StructureFieldValue> nestedFields = [];
                foreach (StructureField nestedField in nested.Fields)
                {
                    if (!TryDecodeField(decoder, nestedField, depth + 1, out string nestedValue, out string nestedType))
                    {
                        return false;
                    }

                    nestedFields.Add(new StructureFieldValue(nestedField.Name, nestedType, nestedValue));
                }

                value = FormatStructureSummary(nestedFields);
                return true;
            }

            if (!field.DataType.TryGetValue(out uint id))
            {
                return false;
            }

            switch (id)
            {
                case DataTypes.Float:
                    typeName = nameof(BuiltInType.Float);
                    value = decoder.ReadFloat(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.Double:
                    typeName = nameof(BuiltInType.Double);
                    value = decoder.ReadDouble(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.Boolean:
                    typeName = nameof(BuiltInType.Boolean);
                    value = decoder.ReadBoolean(field.Name).ToString();
                    return true;

                case DataTypes.SByte:
                    typeName = nameof(BuiltInType.SByte);
                    value = decoder.ReadSByte(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.Byte:
                    typeName = nameof(BuiltInType.Byte);
                    value = decoder.ReadByte(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.Int16:
                    typeName = nameof(BuiltInType.Int16);
                    value = decoder.ReadInt16(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.UInt16:
                    typeName = nameof(BuiltInType.UInt16);
                    value = decoder.ReadUInt16(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.Int32:
                    typeName = nameof(BuiltInType.Int32);
                    value = decoder.ReadInt32(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.UInt32:
                    typeName = nameof(BuiltInType.UInt32);
                    value = decoder.ReadUInt32(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.Int64:
                    typeName = nameof(BuiltInType.Int64);
                    value = decoder.ReadInt64(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.UInt64:
                    typeName = nameof(BuiltInType.UInt64);
                    value = decoder.ReadUInt64(field.Name).ToString(CultureInfo.InvariantCulture);
                    return true;

                case DataTypes.String:
                    typeName = nameof(BuiltInType.String);
                    value = decoder.ReadString(field.Name) ?? string.Empty;
                    return true;

                default:
                    typeName = field.DataType.ToString();
                    return false;
            }
        }

        /// <summary>
        /// Resolves the <see cref="StructureDefinition"/> that describes a
        /// structure data type, using the same node lookup the node manager
        /// performs when it encodes the value.
        /// </summary>
        private static StructureDefinition GetStructureDefinition(NodeId dataTypeId)
        {
            if (dataTypeId.IsNull)
            {
                return null;
            }

            try
            {
                return UANodeManager.Instance?.Find(dataTypeId) is DataTypeState dataType
                    && dataType.DataTypeDefinition.TryGetValue(out StructureDefinition definition, null)
                    ? definition
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The display name of a field's data type: the built-in type name for
        /// namespace 0, the DataType's browse name otherwise.
        /// </summary>
        private static string GetFieldTypeName(NodeId dataTypeId)
        {
            if (dataTypeId.IsNull)
            {
                return string.Empty;
            }

            if (dataTypeId.NamespaceIndex == 0)
            {
                BuiltInType builtInType = TypeInfo.GetBuiltInType(dataTypeId);
                return builtInType == BuiltInType.Null ? dataTypeId.ToString() : builtInType.ToString();
            }

            try
            {
                return UANodeManager.Instance?.Find(dataTypeId) is DataTypeState dataType && !dataType.BrowseName.IsNull
                    ? dataType.BrowseName.Name
                    : dataTypeId.ToString();
            }
            catch (Exception)
            {
                return dataTypeId.ToString();
            }
        }

        /// <summary>
        /// Renders decoded structure fields as a compact one-line summary for
        /// the tree, e.g. <c>{ Speed = 12.5, Running = True }</c>.
        /// </summary>
        private static string FormatStructureSummary(IReadOnlyList<StructureFieldValue> fields)
        {
            const int maxFields = 6;

            IEnumerable<string> parts = fields.Take(maxFields).Select(f => $"{f.Name} = {f.Value}");
            string joined = string.Join(", ", parts);

            return fields.Count > maxFields
                ? string.Create(CultureInfo.InvariantCulture, $"{{ {joined}, ... ({fields.Count} fields) }}")
                : string.Create(CultureInfo.InvariantCulture, $"{{ {joined} }}");
        }

        /// <summary>
        /// Renders decoded array-of-structure elements for the tree, e.g.
        /// <c>[{ Speed = 12.5 }, { Speed = 3 }]</c>.
        /// </summary>
        private static string FormatStructureArraySummary(IReadOnlyList<StructureFieldValue> elements)
        {
            return FormatArraySummary(elements.Select(e => e.Value).ToList(), elements.Count);
        }

        /// <summary>Renders array elements as <c>[a, b, c]</c>, truncated after a few elements.</summary>
        private static string FormatArraySummary(IReadOnlyList<string> elements, int count)
        {
            const int maxElements = 10;

            string joined = string.Join(", ", elements.Take(maxElements));

            return count > maxElements
                ? string.Create(CultureInfo.InvariantCulture, $"[{joined}, ... ({count} items)]")
                : string.Create(CultureInfo.InvariantCulture, $"[{joined}]");
        }

        /// <summary>Formats a value for display in the Address Space Explorer.</summary>
        public static string FormatValue(DataValue value)
        {
            if (value.IsNull)
            {
                return string.Empty;
            }

            // Description, WriteMask and UserWriteMask are optional in OPC UA.
            // A node that does not implement an attribute answers
            // BadAttributeIdInvalid; that means "not present", not "error", so
            // render it as an empty cell rather than leaking a status code.
            if (IsMissingValueAttribute(value.StatusCode))
            {
                return string.Empty;
            }

            // Any other bad status is genuine and worth surfacing: in
            // provisioning mode tag reads are deliberately rejected
            // (see UANodeManager.OnReadValue).
            if (StatusCode.IsBad(value.StatusCode))
            {
                return value.StatusCode.ToString();
            }

            // Format the CLR value, not the Variant wrapper: boxed, the wrapper matches
            // IFormattable, and SDK 2.0 arrays (ArrayOf<T>) and byte strings would never
            // reach the array or byte[] formatting below.
            return FormatVariant(VariantConversion.ToClrValue(value.WrappedValue));
        }

        private static string FormatVariant(object value)
        {
            switch (value)
            {
                case null:
                    return string.Empty;

                // Elements of a Variant[] (and any other nested Variant) are unwrapped too.
                case Variant variant:
                    return FormatVariant(VariantConversion.ToClrValue(variant));

                case LocalizedText text:
                    return text.Text ?? string.Empty;

                case QualifiedName name:
                    return name.Name ?? string.Empty;

                case byte[] bytes:
                    return string.Create(CultureInfo.InvariantCulture, $"byte[{bytes.Length}]");

                case Array array:
                    // Keep long arrays from flooding the panel.
                    IEnumerable<string> items = array.Cast<object>().Take(20).Select(FormatVariant);
                    string joined = string.Join(", ", items);

                    return array.Length > 20
                        ? string.Create(CultureInfo.InvariantCulture, $"[{joined}, ... ({array.Length} items)]")
                        : string.Create(CultureInfo.InvariantCulture, $"[{joined}]");

                case IFormattable formattable:
                    return formattable.ToString(null, CultureInfo.InvariantCulture);

                default:
                    return value.ToString() ?? string.Empty;
            }
        }
    }
}
