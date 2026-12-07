namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua.Export;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;

    /// <summary>
    /// An uploaded NodeSet2 document with the models it defines and the ones it requires,
    /// so several documents uploaded together (typically a companion model and the
    /// nodesets it builds on) can be loaded in dependency order.
    /// </summary>
    public sealed class NodesetUpload
    {
        private NodesetUpload(string fileName, string xml, IReadOnlyList<string> models, IReadOnlyList<string> requiredModels)
        {
            FileName = fileName;
            Xml = xml;
            Models = models;
            RequiredModels = requiredModels;
        }

        /// <summary>The name of the uploaded file, or null when it is unknown.</summary>
        public string FileName { get; }

        /// <summary>The NodeSet2 XML.</summary>
        public string Xml { get; }

        /// <summary>The model URIs the document defines; never empty.</summary>
        public IReadOnlyList<string> Models { get; }

        /// <summary>
        /// The model URIs the document's models require, without the OPC UA base model,
        /// which is always loaded, and without the models the document defines itself.
        /// </summary>
        public IReadOnlyList<string> RequiredModels { get; }

        /// <summary>
        /// Reads an uploaded document. Throws an <see cref="InvalidOperationException"/>
        /// when it is not a NodeSet2 document or declares no model.
        /// </summary>
        public static NodesetUpload Read(string fileName, byte[] nodeSetXml)
        {
            ArgumentNullException.ThrowIfNull(nodeSetXml);

            string name = string.IsNullOrWhiteSpace(fileName) ? "The document" : $"'{fileName}'";

            UANodeSet nodeSet;
            try
            {
                using MemoryStream read = new(nodeSetXml, writable: false);
                nodeSet = UANodeSet.Read(read);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{name} is not a NodeSet2 document.", ex);
            }

            List<string> models = (nodeSet.Models ?? [])
                .Select(m => m.ModelUri)
                .Where(uri => !string.IsNullOrEmpty(uri))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (models.Count == 0)
            {
                throw new InvalidOperationException($"{name} is a NodeSet2 document that does not declare a model.");
            }

            List<string> required = (nodeSet.Models ?? [])
                .SelectMany(m => m.RequiredModel ?? [])
                .Select(m => m.ModelUri)
                .Where(uri => !string.IsNullOrEmpty(uri)
                    && !string.Equals(uri, Namespaces.OpcUa, StringComparison.Ordinal)
                    && !models.Contains(uri, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            string xml;
            using (StreamReader reader = new(new MemoryStream(nodeSetXml, writable: false), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                xml = reader.ReadToEnd();
            }

            return new NodesetUpload(fileName, xml, models, required);
        }

        /// <summary>
        /// Orders the documents so each comes after the documents defining the models it
        /// requires; otherwise the given order is kept. Documents that require each other
        /// stay in the given order relative to one another.
        /// </summary>
        public static IReadOnlyList<NodesetUpload> InDependencyOrder(IEnumerable<NodesetUpload> nodesets)
        {
            ArgumentNullException.ThrowIfNull(nodesets);

            List<NodesetUpload> given = nodesets.Where(n => n is not null).ToList();

            Dictionary<string, NodesetUpload> definedBy = new(StringComparer.Ordinal);
            foreach (NodesetUpload nodeset in given)
            {
                foreach (string model in nodeset.Models)
                {
                    definedBy.TryAdd(model, nodeset);
                }
            }

            List<NodesetUpload> ordered = new(given.Count);
            HashSet<NodesetUpload> visited = [];

            void Visit(NodesetUpload nodeset)
            {
                // A document is marked before its requirements are visited, so a cycle ends here.
                if (!visited.Add(nodeset))
                {
                    return;
                }

                foreach (string required in nodeset.RequiredModels)
                {
                    if (definedBy.TryGetValue(required, out NodesetUpload dependency))
                    {
                        Visit(dependency);
                    }
                }

                ordered.Add(nodeset);
            }

            foreach (NodesetUpload nodeset in given)
            {
                Visit(nodeset);
            }

            return ordered;
        }
    }
}
