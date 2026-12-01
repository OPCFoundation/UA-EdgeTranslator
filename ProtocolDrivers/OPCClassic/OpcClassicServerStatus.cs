namespace Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    /// <summary>The OPC Classic specification whose server status a property reads.</summary>
    public enum OpcClassicServerKind
    {
        Da,
        Ae,
        Hda
    }

    /// <summary>
    /// The server status object of the OPC Classic bindings, and the OPC UA structure DataType a property that reads
    /// it is exposed as: times are RFC 3339 strings and counts are UInt32.
    /// </summary>
    public static class OpcClassicServerStatus
    {
        private static readonly string[] s_daStates = { "running", "failed", "noConfig", "suspended", "test", "commFault" };

        private static readonly string[] s_hdaStates = { "up", "down", "indeterminate" };

        /// <summary>The name of the structure DataType, in the namespace of the asset.</summary>
        public static string TypeName(OpcClassicServerKind kind) => kind switch
        {
            OpcClassicServerKind.Da => "OpcDaServerStatusType",
            OpcClassicServerKind.Ae => "OpcAeServerStatusType",
            _ => "OpcHdaServerStatusType"
        };

        /// <summary>The value of uav:mapToType of a server status property of an asset.</summary>
        public static string MapToType(string assetName, OpcClassicServerKind kind) =>
            $"nsu={UANodeManager.AssetNamespaceUri(assetName)};s={TypeName(kind)}";

        /// <summary>The members of the server status, in the order of the binding, with the OPC UA DataType of each.</summary>
        public static IReadOnlyList<KeyValuePair<string, NodeId>> Members(OpcClassicServerKind kind)
        {
            NodeId text = DataTypeIds.String;
            NodeId count = DataTypeIds.UInt32;
            return kind switch
            {
                OpcClassicServerKind.Da => new[]
                {
                    Member("state", text), Member("startTime", text), Member("currentTime", text), Member("lastUpdateTime", text),
                    Member("groupCount", count), Member("bandWidth", count), Member("version", text), Member("vendorInfo", text)
                },
                OpcClassicServerKind.Ae => new[]
                {
                    Member("state", text), Member("startTime", text), Member("currentTime", text), Member("lastUpdateTime", text),
                    Member("version", text), Member("vendorInfo", text)
                },
                _ => new[]
                {
                    Member("state", text), Member("currentTime", text), Member("startTime", text), Member("version", text),
                    Member("maxReturnValues", count), Member("statusString", text), Member("vendorInfo", text)
                }
            };
        }

        /// <summary>The state of an OPC DA or OPC A&amp;E server, from OPC_STATUS_RUNNING (1) to OPC_STATUS_COMM_FAULT (6); null when unknown.</summary>
        public static string StateName(int state) => state >= 1 && state <= s_daStates.Length ? s_daStates[state - 1] : null;

        /// <summary>The state of an OPC HDA server, from OPCHDA_UP (1) to OPCHDA_INDETERMINATE (3); null when unknown.</summary>
        public static string HdaStateName(int state) => state >= 1 && state <= s_hdaStates.Length ? s_hdaStates[state - 1] : null;

        public static string FormatVersion(int major, int minor, int build) =>
            string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", major, minor, build);

        /// <summary>Adds a time member unless the server did not provide it (a zero FILETIME).</summary>
        public static void AddTime(IDictionary<string, object> status, string name, DateTime time)
        {
            if (time > DateTime.FromFileTimeUtc(0).AddDays(1) && time != DateTime.MinValue)
            {
                status[name] = OpcDaTypes.FormatUtc(time);
            }
        }

        public static void AddText(IDictionary<string, object> status, string name, string value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                status[name] = value;
            }
        }

        /// <summary>
        /// Makes a property that reads the server status a variable of the server status DataType: the type becomes
        /// object and uav:mapToType names the DataType, unless the Thing Description already maps the property.
        /// </summary>
        public static void ApplyTo(Property property, string assetName, OpcClassicServerKind kind)
        {
            if (property == null || !string.IsNullOrEmpty(property.OpcUaType) || property.Type == TypeEnum.Array)
            {
                return;
            }

            property.Type = TypeEnum.Object;
            property.OpcUaType = MapToType(assetName, kind);
        }

        /// <summary>Registers the server status DataType in the namespace of the asset, unless it exists.</summary>
        public static void Register(string assetName, OpcClassicServerKind kind, UANodeManager nodeManager)
        {
            ArgumentNullException.ThrowIfNull(nodeManager);
            int index = nodeManager.Server.NamespaceUris.GetIndex(UANodeManager.AssetNamespaceUri(assetName));
            if (index < 0)
            {
                return;
            }

            ushort namespaceIndex = (ushort)index;
            string typeName = TypeName(kind);
            NodeId dataTypeId = new(typeName, namespaceIndex);
            if (nodeManager.Find(dataTypeId) != null)
            {
                return;
            }

            List<StructureField> fields = new();
            foreach ((string name, NodeId dataType) in Members(kind))
            {
                fields.Add(new StructureField
                {
                    Name = name,
                    Description = new LocalizedText("en", string.Empty),
                    DataType = dataType,
                    ValueRank = ValueRanks.Scalar,
                    IsOptional = false
                });
            }

            NodeId encodingId = new(typeName + "_Encoding_DefaultBinary", namespaceIndex);
            StructureDefinition structure = new()
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                DefaultEncodingId = encodingId,
                Fields = new ArrayOf<StructureField>(fields.ToArray())
            };

            DataTypeState state = new()
            {
                SymbolicName = typeName,
                NodeId = dataTypeId,
                BrowseName = new QualifiedName(typeName, namespaceIndex),
                DisplayName = new LocalizedText("en", typeName),
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                IsAbstract = false,
                SuperTypeId = DataTypeIds.Structure,
                DataTypeDefinition = new ExtensionObject(structure)
            };

            BaseObjectState encoding = new(null)
            {
                SymbolicName = "Default Binary",
                NodeId = encodingId,
                BrowseName = new QualifiedName("Default Binary", 0),
                DisplayName = new LocalizedText("en", "Default Binary"),
                TypeDefinitionId = ObjectTypeIds.DataTypeEncodingType,
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None
            };

            state.AddReference(ReferenceTypeIds.HasSubtype, true, DataTypeIds.Structure);
            state.AddReference(ReferenceTypeIds.HasEncoding, false, encoding.NodeId);
            encoding.AddReference(ReferenceTypeIds.HasEncoding, true, state.NodeId);
            nodeManager.AddPredefinedNodePublic(state);
            nodeManager.AddPredefinedNodePublic(encoding);
        }

        private static KeyValuePair<string, NodeId> Member(string name, NodeId dataType) => new(name, dataType);
    }
}
