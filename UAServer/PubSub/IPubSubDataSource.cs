namespace Opc.Ua.Edge.Translator.PubSub
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The translator's data as Publishing and Control see it. They work directly on the
    /// translator's nodes and assets rather than through an OPC UA client. Operations that are
    /// not possible throw a <see cref="ServiceResultException"/>.
    /// </summary>
    internal interface IPubSubDataSource
    {
        IServiceMessageContext MessageContext { get; }

        /// <summary>The published IDs of all nodes that can be published.</summary>
        IReadOnlyList<string> GetPublishableNodes();

        /// <summary>The values WoT files define as constant.</summary>
        IEnumerable<PublishedDataSet> GetConstants();

        Task<DataValue> ReadAsync(NodeId nodeId, CancellationToken cancellationToken);

        Task<IReadOnlyList<DataValue>> ReadHistoryAsync(NodeId nodeId, DateTime start, DateTime end, CancellationToken cancellationToken);

        Task WriteAsync(NodeId nodeId, Variant value, CancellationToken cancellationToken);

        Task<IReadOnlyList<Variant>> CallAsync(NodeId objectId, NodeId methodId, IReadOnlyList<Variant> arguments, CancellationToken cancellationToken);
    }

    internal static class PublishedNodeId
    {
        /// <summary>
        /// Resolves a NodeId of a message, which names its namespace by URI (nsu=…;s=… or just
        /// http://…;s=…) or by index.
        /// </summary>
        public static NodeId Resolve(string text, NamespaceTable namespaceUris)
        {
            ExpandedNodeId parsed = Parse(text);
            NodeId nodeId = ExpandedNodeId.ToNodeId(parsed, namespaceUris);
            return nodeId.IsNull ? throw new ServiceResultException(StatusCodes.BadNodeIdUnknown, $"{text} is not a node of this translator.") : nodeId;
        }

        /// <summary>Brings a NodeId of a message into the form nodes are published with.</summary>
        public static string Normalize(string text, NamespaceTable namespaceUris)
        {
            ExpandedNodeId parsed = Parse(text);
            NodeId nodeId = ExpandedNodeId.ToNodeId(parsed, namespaceUris);
            return nodeId.IsNull ? parsed.ToString() : Format(nodeId, namespaceUris);
        }

        public static string Format(NodeId nodeId, NamespaceTable namespaceUris) =>
            NodeId.ToExpandedNodeId(nodeId, namespaceUris).ToString();

        private static ExpandedNodeId Parse(string text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid, "The NodeId is missing.");
            }

            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("urn:", StringComparison.OrdinalIgnoreCase))
            {
                text = "nsu=" + text;
            }

            try
            {
                return ExpandedNodeId.Parse(text);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or ServiceResultException)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid, $"{text} is not a valid NodeId.", ex);
            }
        }
    }
}
