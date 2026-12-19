namespace Opc.Ua.Edge.Translator.WotCon
{
    using Opc.Ua.Encoders;
    using Opc.Ua.Server;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Xml;

    /// <summary>
    /// Reads, from the running server's address space, what a
    /// <c>uav:mapToType</c> names, so a 1.02-style mapping target can be created
    /// the way the 1.02 node manager created it.
    /// </summary>
    /// <remarks>
    /// Companion models (for example PNEM) are loaded as nodes, but no CLR type is
    /// generated for their structures. The registry's structured-field mapping needs
    /// an encodeable type, so <see cref="EnsureStructureRegistered"/> registers the
    /// SDK's dynamic <see cref="Structure"/> built from the DataType's
    /// <c>DataTypeDefinition</c>.
    /// <para>
    /// The address space can only be read asynchronously, but the registry's
    /// <c>IWotTargetVariableResolver.Resolve</c> is synchronous. The <c>Load...Async</c>
    /// methods therefore read what a mapping needs ahead of resolution (see
    /// <see cref="CreatingTargetVariableResolver.PrepareAsync"/>), and the synchronous
    /// members only look the loaded results up, so nothing blocks on asynchronous work.
    /// </para>
    /// </remarks>
    internal sealed class WotMappingTypeModel
    {
        private readonly IServerInternal _server;

        private readonly HashSet<NodeId> _registered = new();

        private readonly object _gate = new();

        private readonly ConcurrentDictionary<NodeId, NodeClass> _nodeClasses = new();

        private readonly ConcurrentDictionary<(NodeId TypeId, string Name), VariableDeclaration> _declarations = new();

        private readonly ConcurrentDictionary<NodeId, StructureDescription> _structures = new();

        public WotMappingTypeModel(IServerInternal server)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
        }

        /// <summary>The server's namespace table.</summary>
        public NamespaceTable NamespaceUris => _server.NamespaceUris;

        /// <summary>Reads and remembers the NodeClass of <paramref name="nodeId"/>, or Unspecified when unknown.</summary>
        public async Task<NodeClass> LoadNodeClassAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            DataValue value = await ReadAsync(nodeId, Attributes.NodeClass, cancellationToken).ConfigureAwait(false);
            NodeClass result = StatusCode.IsGood(value.StatusCode) && value.WrappedValue.TryGetValue(out int nodeClass)
                ? (NodeClass)nodeClass
                : NodeClass.Unspecified;

            _nodeClasses[nodeId] = result;
            return result;
        }

        /// <summary>
        /// The NodeClass of <paramref name="nodeId"/> that <see cref="LoadNodeClassAsync"/>
        /// read, or Unspecified when unknown or not loaded.
        /// </summary>
        public NodeClass ReadNodeClass(NodeId nodeId)
        {
            if (_nodeClasses.TryGetValue(nodeId, out NodeClass nodeClass))
            {
                return nodeClass;
            }

            Log.Logger.Warning("The NodeClass of {NodeId} was not loaded before its WoT mapping was resolved.", nodeId);
            return NodeClass.Unspecified;
        }

        /// <summary>
        /// Reads and remembers what <see cref="EnsureStructureRegistered"/> needs to
        /// register a dynamic type for the structure DataType <paramref name="dataTypeId"/>.
        /// Nothing is read when the server already knows a type for it.
        /// </summary>
        public async Task LoadStructureAsync(NodeId dataTypeId, CancellationToken cancellationToken)
        {
            if (IsTypeKnown(dataTypeId))
            {
                return;
            }

            DataValue definitionValue = await ReadAsync(dataTypeId, Attributes.DataTypeDefinition, cancellationToken).ConfigureAwait(false);
            if (!StatusCode.IsGood(definitionValue.StatusCode)
                || !definitionValue.WrappedValue.TryGetStructure(out StructureDefinition definition)
                || definition.Fields.IsNull || definition.Fields.Count == 0)
            {
                _structures[dataTypeId] = null;
                return;
            }

            ExpandedNodeId binaryEncodingId = await FindEncodingAsync(dataTypeId, BrowseNames.DefaultBinary, cancellationToken).ConfigureAwait(false);
            ExpandedNodeId xmlEncodingId = await FindEncodingAsync(dataTypeId, BrowseNames.DefaultXml, cancellationToken).ConfigureAwait(false);
            QualifiedName browseName = await ReadBrowseNameAsync(dataTypeId, cancellationToken).ConfigureAwait(false);

            _structures[dataTypeId] = new StructureDescription(definition, binaryEncodingId, xmlEncodingId, browseName);
        }

        /// <summary>
        /// Registers a dynamic encodeable type for the structure DataType
        /// <paramref name="dataTypeId"/> when the server knows no type for it, from what
        /// <see cref="LoadStructureAsync"/> read. Returns false when the DataType is not
        /// a structure the server describes.
        /// </summary>
        public bool EnsureStructureRegistered(NodeId dataTypeId)
        {
            if (IsTypeKnown(dataTypeId))
            {
                return true;
            }

            if (!_structures.TryGetValue(dataTypeId, out StructureDescription description))
            {
                Log.Logger.Warning("The DataType {DataType} was not loaded before its WoT mapping was resolved.", dataTypeId);
                return false;
            }

            if (description == null)
            {
                return false;
            }

            StructureDefinition definition = description.Definition;
            Dictionary<string, BuiltInType> fieldTypes = new(StringComparer.Ordinal);
            foreach (StructureField field in definition.Fields)
            {
                fieldTypes[field.Name] = TypeInfo.GetBuiltInType(field.DataType);
            }

            ExpandedNodeId typeId = NodeId.ToExpandedNodeId(dataTypeId, _server.NamespaceUris);
            ExpandedNodeId binaryEncodingId = description.BinaryEncodingId;
            ExpandedNodeId xmlEncodingId = description.XmlEncodingId;
            QualifiedName browseName = description.BrowseName;

            Structure structure = new(
                new XmlQualifiedName(browseName.Name ?? dataTypeId.ToString(), _server.NamespaceUris.GetString(dataTypeId.NamespaceIndex) ?? string.Empty),
                typeId,
                binaryEncodingId,
                xmlEncodingId,
                definition,
                fieldTypes);

            #pragma warning disable UA_NETStandard_1 // the dynamic-type registration API is marked experimental
            IEncodeableFactoryBuilder builder = _server.Factory.Builder;
            builder.AddEncodeableType(typeId, structure);
            if (!binaryEncodingId.IsNull)
            {
                builder.AddEncodeableType(binaryEncodingId, structure);
            }

            if (!xmlEncodingId.IsNull)
            {
                builder.AddEncodeableType(xmlEncodingId, structure);
            }

            builder.Commit();
#pragma warning restore UA_NETStandard_1

            lock (_gate)
            {
                _registered.Add(dataTypeId);
            }

            Log.Logger.Debug("Registered a dynamic structure type for DataType {DataType} ({Name}).", dataTypeId, browseName.Name);
            return true;
        }

        /// <summary>
        /// Reads and remembers the Variable declaration of <paramref name="objectTypeId"/>
        /// whose name matches <paramref name="fieldPath"/> (placeholder brackets ignored),
        /// for <see cref="TryFindVariableDeclaration"/>.
        /// </summary>
        public async Task LoadVariableDeclarationAsync(NodeId objectTypeId, string fieldPath, CancellationToken cancellationToken)
        {
            string wanted = DeclarationName(fieldPath);
            NodeId current = objectTypeId;

            // Walk the supertype chain, as an instance carries inherited declarations too.
            for (int depth = 0; depth < 16 && !current.IsNull; depth++)
            {
                foreach (ReferenceDescription reference in await BrowseAsync(current, ReferenceTypeIds.HierarchicalReferences, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false))
                {
                    if (reference.NodeClass != NodeClass.Variable)
                    {
                        continue;
                    }

                    string name = reference.BrowseName.Name ?? string.Empty;
                    if (!string.Equals(DeclarationName(name), wanted, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    NodeId declarationId = ExpandedNodeId.ToNodeId(reference.NodeId, _server.NamespaceUris);
                    DataValue dataTypeValue = await ReadAsync(declarationId, Attributes.DataType, cancellationToken).ConfigureAwait(false);
                    _declarations[(objectTypeId, wanted)] = new VariableDeclaration(
                        new QualifiedName(DeclarationName(name), reference.BrowseName.NamespaceIndex),
                        dataTypeValue.WrappedValue.TryGetValue(out NodeId id) ? id : DataTypeIds.BaseDataType,
                        reference.ReferenceTypeId == ReferenceTypeIds.HasProperty);
                    return;
                }

                current = await SuperTypeOfAsync(current, cancellationToken).ConfigureAwait(false);
            }

            _declarations[(objectTypeId, wanted)] = null;
        }

        /// <summary>
        /// Finds the Variable declaration of <paramref name="objectTypeId"/> whose
        /// name matches <paramref name="fieldPath"/> (placeholder brackets ignored),
        /// from what <see cref="LoadVariableDeclarationAsync"/> read.
        /// </summary>
        public bool TryFindVariableDeclaration(NodeId objectTypeId, string fieldPath, out QualifiedName browseName, out NodeId dataType, out bool isProperty)
        {
            browseName = QualifiedName.Null;
            dataType = NodeId.Null;
            isProperty = false;

            if (!_declarations.TryGetValue((objectTypeId, DeclarationName(fieldPath)), out VariableDeclaration declaration))
            {
                Log.Logger.Warning("The declarations of ObjectType {ObjectType} were not loaded before its WoT mapping was resolved.", objectTypeId);
                return false;
            }

            if (declaration == null)
            {
                return false;
            }

            browseName = declaration.BrowseName;
            dataType = declaration.DataType;
            isProperty = declaration.IsProperty;
            return true;
        }

        private static string DeclarationName(string name) => (name ?? string.Empty).Trim('<', '>');

        private bool IsTypeKnown(NodeId dataTypeId)
        {
            lock (_gate)
            {
                if (_registered.Contains(dataTypeId))
                {
                    return true;
                }
            }

            ExpandedNodeId typeId = NodeId.ToExpandedNodeId(dataTypeId, _server.NamespaceUris);
#pragma warning disable UA_NETStandard_1 // the dynamic-type registration API is marked experimental
            return ((IEncodeableTypeLookup)_server.Factory).TryGetEncodeableType(typeId, out IEncodeableType _);
#pragma warning restore UA_NETStandard_1
        }

        private async Task<NodeId> SuperTypeOfAsync(NodeId typeId, CancellationToken cancellationToken)
        {
            foreach (ReferenceDescription reference in await BrowseAsync(typeId, ReferenceTypeIds.HasSubtype, BrowseDirection.Inverse, cancellationToken).ConfigureAwait(false))
            {
                return ExpandedNodeId.ToNodeId(reference.NodeId, _server.NamespaceUris);
            }

            return NodeId.Null;
        }

        private async Task<ExpandedNodeId> FindEncodingAsync(NodeId dataTypeId, string encodingName, CancellationToken cancellationToken)
        {
            foreach (ReferenceDescription reference in await BrowseAsync(dataTypeId, ReferenceTypeIds.HasEncoding, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reference.BrowseName.Name, encodingName, StringComparison.Ordinal))
                {
                    return reference.NodeId;
                }
            }

            return ExpandedNodeId.Null;
        }

        private async Task<QualifiedName> ReadBrowseNameAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            DataValue value = await ReadAsync(nodeId, Attributes.BrowseName, cancellationToken).ConfigureAwait(false);
            return value.WrappedValue.TryGetValue(out QualifiedName name) ? name : QualifiedName.Null;
        }

        private async Task<DataValue> ReadAsync(NodeId nodeId, uint attributeId, CancellationToken cancellationToken)
        {
            ArrayOf<ReadValueId> reads = new[] { new ReadValueId { NodeId = nodeId, AttributeId = attributeId } };
            (ArrayOf<DataValue> values, _) = await _server.NodeManager
                .ReadAsync(CreateContext(), 0, TimestampsToReturn.Neither, reads, cancellationToken)
                .ConfigureAwait(false);

            return values.IsNull || values.Count == 0 ? DataValue.FromStatusCode(StatusCodes.BadNoData) : values[0];
        }

        private async Task<IEnumerable<ReferenceDescription>> BrowseAsync(NodeId nodeId, NodeId referenceTypeId, BrowseDirection direction, CancellationToken cancellationToken)
        {
            ArrayOf<BrowseDescription> nodes = new[]
            {
                new BrowseDescription
                {
                    NodeId = nodeId,
                    BrowseDirection = direction,
                    ReferenceTypeId = referenceTypeId,
                    IncludeSubtypes = true,
                    NodeClassMask = 0,
                    ResultMask = (uint)BrowseResultMask.All
                }
            };

            (ArrayOf<BrowseResult> results, _) = await _server.NodeManager
                .BrowseAsync(CreateContext(), new ViewDescription(), 0, nodes, cancellationToken)
                .ConfigureAwait(false);

            if (results.IsNull || results.Count == 0 || StatusCode.IsBad(results[0].StatusCode) || results[0].References.IsNull)
            {
                return Array.Empty<ReferenceDescription>();
            }

            return results[0].References.ToArray();
        }

        private static OperationContext CreateContext()
        {
            RequestHeader header = new() { Timestamp = DateTime.UtcNow, TimeoutHint = 10000 };
            return new OperationContext(header, new SecureChannelContext(string.Empty, null, RequestEncoding.Binary), RequestType.Browse, RequestLifetime.None, new UserIdentity());
        }

        private sealed record VariableDeclaration(QualifiedName BrowseName, NodeId DataType, bool IsProperty);

        private sealed record StructureDescription(StructureDefinition Definition, ExpandedNodeId BinaryEncodingId, ExpandedNodeId XmlEncodingId, QualifiedName BrowseName);
    }
}
