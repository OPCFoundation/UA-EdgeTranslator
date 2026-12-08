using Opc.Ua;
using Opc.Ua.Export;
using Opc.Ua.Server;
using System.Text;

namespace WotOpcUaMapper.UAClientLib
{
    /// <summary>
    /// Custom node manager that imports NodeSet2 XML files into the address space so that
    /// OPC UA types and instances can be browsed. Ported from the UA Cloud Library reference
    /// (DB/value-patching dependencies removed).
    /// </summary>
    public class NodesetFileNodeManager : AsyncCustomNodeManager
    {
        // Serializes namespace registration; the node states synchronize themselves.
        private readonly Lock _namespaceLock = new();

        public NodesetFileNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        : base(server, configuration)
        {
            SystemContext.NodeIdFactory = this;

            NamespaceUris = new List<string>();
        }

        public override async ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences, CancellationToken cancellationToken = default)
        {
            await base.CreateAddressSpaceAsync(externalReferences, cancellationToken).ConfigureAwait(false);

            if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out _))
            {
                externalReferences[ObjectIds.ObjectsFolder] = new List<IReference>();
            }
        }

        public void AddNamespace(string nodesetXml)
        {
            if (string.IsNullOrEmpty(nodesetXml))
            {
                return;
            }

            using Stream stream = new MemoryStream(Encoding.UTF8.GetBytes(nodesetXml));
            UANodeSet? nodeSet = UANodeSet.Read(stream);

            if ((nodeSet?.NamespaceUris == null) || (nodeSet.NamespaceUris.Length == 0))
            {
                return;
            }

            List<string> newNamespaceUris = nodeSet.NamespaceUris.ToList();

            lock (_namespaceLock)
            {
                List<string> existingNamespaceUris = NamespaceUris.ToList();

                foreach (string ns in newNamespaceUris)
                {
                    if (!existingNamespaceUris.Contains(ns))
                    {
                        existingNamespaceUris.Add(ns);

                        // update the table used by this NodeManager
                        SetNamespaces(existingNamespaceUris.ToArray());

                        // register the new URI with the MasterNodeManager
                        Server.NodeManager.RegisterNamespaceManager(ns, this);
                    }
                }
            }
        }

        public async Task AddNodesAsync(string nodesetXml, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(nodesetXml))
            {
                return;
            }

            using Stream stream = new MemoryStream(Encoding.UTF8.GetBytes(nodesetXml));

            // import nodes
            UANodeSet? nodeSet = UANodeSet.Read(stream);
            if ((nodeSet?.NamespaceUris == null) || (nodeSet.NamespaceUris.Length == 0) || (nodeSet.Items == null))
            {
                return;
            }

            NodeStateCollection predefinedNodes = new NodeStateCollection();
            nodeSet.Import(SystemContext, predefinedNodes);

            // add nodes
            for (int i = 0; i < predefinedNodes.Count; i++)
            {
                try
                {
                    await AddPredefinedNodeAsync(SystemContext, predefinedNodes[i], PredefinedNodeRegistration.TopLevel, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message, ex);
                }
            }

            // add references for our top-level nodes to the objects folder
            string namespaceUri = nodeSet.NamespaceUris[0];

            foreach (UANode node in nodeSet.Items)
            {
                if (node is UAObject uAObject)
                {
                    if ((uAObject.ParentNodeId == ObjectIds.ObjectsFolder.ToString())
                     || ((uAObject.References != null) && uAObject.References.Where(r => (r.ReferenceType == "Organizes") && (r.Value == ObjectIds.ObjectsFolder.ToString())).ToList().Count > 0))
                    {
                        if ((node.DisplayName != null) && (node.DisplayName.Length > 0))
                        {
                            List<IReference> references = new()
                            {
                                new NodeStateReference(
                                    ReferenceTypeIds.Organizes,
                                    false,
                                    NodeId.Parse(uAObject.NodeId ?? string.Empty).WithNamespaceIndex(
                                    (ushort)Server.NamespaceUris.GetIndex(namespaceUri))
                                )
                            };

                            await Server.NodeManager.AddReferencesAsync(ObjectIds.ObjectsFolder, references, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
    }
}
