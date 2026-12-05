namespace Opc.Ua.Edge.Translator.Suggestions
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Diagnostics;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Xml;
    using System.Xml.Linq;

    /// <summary>
    /// Reads the mappable types (ObjectTypes with their variables, structure DataTypes with
    /// their fields) of a NodeSet2 document without loading it into the address space, so a
    /// companion model can be judged before it is loaded.
    /// </summary>
    public static class NodeSetTypeReader
    {
        private const string HasComponent = "i=47";
        private const string HasProperty = "i=46";

        /// <summary>
        /// The types the document's own models define. Returns an empty list for a document
        /// that is not a NodeSet2 document.
        /// </summary>
        public static IReadOnlyList<MappableType> Read(string nodeSetXml)
        {
            List<MappableType> types = [];
            if (string.IsNullOrWhiteSpace(nodeSetXml))
            {
                return types;
            }

            XDocument document;
            try
            {
                using StringReader text = new(nodeSetXml.Trim('\uFEFF'));
                using XmlReader reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                document = XDocument.Load(reader);
            }
            catch (XmlException)
            {
                return types;
            }

            XElement root = document.Root;
            if (root is null || root.Name.LocalName != "UANodeSet")
            {
                return types;
            }

            XNamespace ns = root.Name.Namespace;
            List<string> namespaceUris = root.Element(ns + "NamespaceUris")?.Elements(ns + "Uri").Select(e => e.Value.Trim()).ToList() ?? [];
            Dictionary<string, string> aliases = root.Element(ns + "Aliases")?.Elements(ns + "Alias")
                .Where(a => a.Attribute("Alias") != null)
                .GroupBy(a => (string)a.Attribute("Alias"), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Value.Trim(), StringComparer.Ordinal)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);

            Dictionary<string, XElement> nodes = new(StringComparer.Ordinal);
            foreach (XElement node in root.Elements())
            {
                string nodeId = (string)node.Attribute("NodeId");
                if (!string.IsNullOrEmpty(nodeId))
                {
                    nodes[nodeId] = node;
                }
            }

            // Children of ObjectTypes, from forward references on the type and inverse ones on the child.
            Dictionary<string, List<string>> children = new(StringComparer.Ordinal);
            foreach (XElement node in nodes.Values)
            {
                string nodeId = (string)node.Attribute("NodeId");
                foreach (XElement reference in node.Element(ns + "References")?.Elements(ns + "Reference") ?? [])
                {
                    string referenceType = Resolve(aliases, (string)reference.Attribute("ReferenceType"));
                    if (referenceType != HasComponent && referenceType != HasProperty)
                    {
                        continue;
                    }

                    string target = reference.Value.Trim();
                    bool forward = !string.Equals((string)reference.Attribute("IsForward"), "false", StringComparison.OrdinalIgnoreCase);
                    (string parent, string child) = forward ? (nodeId, target) : (target, nodeId);

                    if (!children.TryGetValue(parent, out List<string> list))
                    {
                        children[parent] = list = [];
                    }

                    if (!list.Contains(child, StringComparer.Ordinal))
                    {
                        list.Add(child);
                    }
                }
            }

            foreach (XElement node in nodes.Values)
            {
                string kind = node.Name.LocalName;
                if (kind != "UAObjectType" && kind != "UADataType")
                {
                    continue;
                }

                string nodeId = (string)node.Attribute("NodeId");
                string typeNodeId = ToExpandedNodeId(nodeId, namespaceUris, out string namespaceUri);
                if (string.IsNullOrEmpty(namespaceUri))
                {
                    continue;
                }

                List<MappingField> fields = kind == "UAObjectType"
                    ? ObjectTypeVariables(nodeId, children, nodes, aliases, ns)
                    : StructureFields(node, aliases, ns);
                if (fields is null)
                {
                    continue;
                }

                types.Add(new MappableType(
                    typeNodeId,
                    DisplayName(node, ns),
                    namespaceUri,
                    kind == "UAObjectType",
                    string.Equals((string)node.Attribute("IsAbstract"), "true", StringComparison.OrdinalIgnoreCase),
                    fields));
            }

            return types;
        }

        private static List<MappingField> ObjectTypeVariables(
            string nodeId,
            Dictionary<string, List<string>> children,
            Dictionary<string, XElement> nodes,
            Dictionary<string, string> aliases,
            XNamespace ns)
        {
            List<MappingField> fields = [];
            if (!children.TryGetValue(nodeId, out List<string> childIds))
            {
                return fields;
            }

            foreach (string childId in childIds)
            {
                if (nodes.TryGetValue(childId, out XElement child) && child.Name.LocalName == "UAVariable")
                {
                    string name = DisplayName(child, ns);
                    fields.Add(new MappingField(name, name, DataTypeName(aliases, (string)child.Attribute("DataType"))));
                }
            }

            return fields;
        }

        /// <summary>The fields of a structure; null for an enumeration or a type without a definition.</summary>
        private static List<MappingField> StructureFields(XElement node, Dictionary<string, string> aliases, XNamespace ns)
        {
            XElement definition = node.Element(ns + "Definition");
            List<XElement> fields = definition?.Elements(ns + "Field").ToList();
            if (fields is null || fields.Count == 0 || fields.All(f => f.Attribute("Value") != null && f.Attribute("DataType") == null))
            {
                return null;
            }

            return fields
                .Select(f => (string)f.Attribute("Name") ?? string.Empty)
                .Zip(fields, (name, f) => new MappingField(name, name, DataTypeName(aliases, (string)f.Attribute("DataType"))))
                .ToList();
        }

        private static string DisplayName(XElement node, XNamespace ns)
        {
            string displayName = node.Element(ns + "DisplayName")?.Value.Trim();
            if (!string.IsNullOrEmpty(displayName))
            {
                return displayName;
            }

            string browseName = (string)node.Attribute("BrowseName") ?? string.Empty;
            int colon = browseName.IndexOf(':', StringComparison.Ordinal);
            return colon >= 0 && browseName[..colon].All(char.IsDigit) ? browseName[(colon + 1)..] : browseName;
        }

        /// <summary>An alias ("Float") as it is, a built-in type id as its name, anything else as given.</summary>
        private static string DataTypeName(Dictionary<string, string> aliases, string dataType)
        {
            if (string.IsNullOrEmpty(dataType))
            {
                return string.Empty;
            }

            if (aliases.ContainsKey(dataType))
            {
                return dataType;
            }

            try
            {
                NodeId id = NodeId.Parse(dataType);
                BuiltInType builtIn = TypeInfo.GetBuiltInType(id);
                if (id.NamespaceIndex == 0 && builtIn != BuiltInType.Null && builtIn != BuiltInType.ExtensionObject)
                {
                    return builtIn.ToString();
                }
            }
            catch (Exception ex) when (ex is ServiceResultException or ArgumentException or FormatException)
            {
                // Not a node id: keep the text.
            }

            return dataType;
        }

        private static string Resolve(Dictionary<string, string> aliases, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (aliases.TryGetValue(value, out string resolved))
            {
                return resolved;
            }

            return value switch
            {
                "HasComponent" => HasComponent,
                "HasProperty" => HasProperty,
                _ => value
            };
        }

        /// <summary>"ns=1;i=3005" as "nsu=&lt;first model URI&gt;;i=3005"; core (ns=0) nodes have no namespace URI.</summary>
        private static string ToExpandedNodeId(string nodeId, List<string> namespaceUris, out string namespaceUri)
        {
            namespaceUri = null;
            if (string.IsNullOrEmpty(nodeId))
            {
                return nodeId;
            }

            int index = 0;
            string identifier = nodeId;
            if (nodeId.StartsWith("ns=", StringComparison.Ordinal))
            {
                int separator = nodeId.IndexOf(';', StringComparison.Ordinal);
                if (separator < 0 || !int.TryParse(nodeId.AsSpan(3, separator - 3), out index))
                {
                    return nodeId;
                }

                identifier = nodeId[(separator + 1)..];
            }

            if (index <= 0 || index > namespaceUris.Count)
            {
                return nodeId;
            }

            namespaceUri = namespaceUris[index - 1];
            return "nsu=" + namespaceUri + ";" + identifier;
        }
    }
}
