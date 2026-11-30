namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Security;
    using System.Text;
    using AdsDataType = Opc.Ua.Edge.Translator.Models.AdsDataType;

    /// <summary>
    /// Creates the OPC UA DataTypes of ADS structure definitions in the namespace of an asset: a structure DataType
    /// named <c>{typeName}Type</c> with one field per structure field, its Default Binary encoding and its entry in the
    /// OPC Binary type dictionary of the namespace. A Thing Description refers to such a DataType with
    /// <c>uav:mapToType</c>, so that a structure property becomes a variable of the DataType.
    /// </summary>
    internal static class AdsStructureTypes
    {
        /// <summary>The value of uav:mapToType for a structure of an asset.</summary>
        public static string MapToType(string assetName, string typeName) => $"nsu={UANodeManager.AssetNamespaceUri(assetName)};s={typeName}Type";

        /// <summary>The OPC UA DataType of an elementary ADS type in a structure field; dates, times and durations are ISO 8601 strings.</summary>
        public static NodeId DataTypeOf(AdsDataType type)
        {
            return type switch
            {
                AdsDataType.BOOL => DataTypeIds.Boolean,
                AdsDataType.BYTE or AdsDataType.USINT => DataTypeIds.Byte,
                AdsDataType.SINT => DataTypeIds.SByte,
                AdsDataType.WORD or AdsDataType.UINT => DataTypeIds.UInt16,
                AdsDataType.INT => DataTypeIds.Int16,
                AdsDataType.DWORD or AdsDataType.UDINT => DataTypeIds.UInt32,
                AdsDataType.DINT => DataTypeIds.Int32,
                AdsDataType.LWORD or AdsDataType.ULINT => DataTypeIds.UInt64,
                AdsDataType.LINT => DataTypeIds.Int64,
                AdsDataType.REAL => DataTypeIds.Float,
                AdsDataType.LREAL => DataTypeIds.Double,
                _ => DataTypeIds.String
            };
        }

        /// <summary>Registers the definitions, nested ones first; a type name already registered or defined is skipped.</summary>
        public static void Register(IEnumerable<AdsStructureDefinition> definitions, UANodeManager nodeManager, ushort namespaceIndex)
        {
            HashSet<string> registered = new(StringComparer.Ordinal);
            foreach (AdsStructureDefinition root in definitions)
            {
                foreach (AdsStructureDefinition definition in root.SelfAndNested())
                {
                    if (registered.Add(definition.TypeName))
                    {
                        Create(definition, nodeManager, namespaceIndex);
                    }
                }
            }
        }

        private static void Create(AdsStructureDefinition definition, UANodeManager nodeManager, ushort namespaceIndex)
        {
            NodeId dataTypeId = new(definition.TypeName + "Type", namespaceIndex);
            if (nodeManager.Find(dataTypeId) != null)
            {
                // defined by a companion model, or by an earlier load of this Thing Description
                return;
            }

            List<StructureField> fields = [];
            foreach (AdsFieldDefinition field in definition.Fields)
            {
                fields.Add(new StructureField()
                {
                    Name = field.Name,
                    Description = new LocalizedText("en", field.Description ?? string.Empty),
                    DataType = (field.StructureDefinition != null) ? new NodeId(field.StructureDefinition.TypeName + "Type", namespaceIndex) : DataTypeOf(field.DataType.Value),
                    ValueRank = field.ElementCount.HasValue ? ValueRanks.OneDimension : ValueRanks.Scalar,
                    ArrayDimensions = field.ElementCount.HasValue ? new ArrayOf<uint>(new[] { (uint)field.ElementCount.Value }) : default,
                    MaxStringLength = (field.DataType.HasValue && AdsDataTypes.IsString(field.DataType.Value)) ? (uint)field.StringLength : 0,
                    IsOptional = false
                });
            }

            NodeId encodingId = new(definition.TypeName + "Type_Encoding_DefaultBinary", namespaceIndex);
            StructureDefinition structure = new()
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                DefaultEncodingId = encodingId,
                Fields = new ArrayOf<StructureField>(fields.ToArray())
            };

            DataTypeState dataType = new()
            {
                SymbolicName = definition.TypeName,
                NodeId = dataTypeId,
                BrowseName = new QualifiedName(definition.TypeName + "Type", namespaceIndex),
                DisplayName = new LocalizedText("en", definition.TypeName + "Type"),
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

            dataType.AddReference(ReferenceTypeIds.HasSubtype, true, DataTypeIds.Structure);
            dataType.AddReference(ReferenceTypeIds.HasEncoding, false, encoding.NodeId);
            encoding.AddReference(ReferenceTypeIds.HasEncoding, true, dataType.NodeId);
            nodeManager.AddPredefinedNodePublic(dataType);
            nodeManager.AddPredefinedNodePublic(encoding);

            AddDescription(definition, encoding, nodeManager, namespaceIndex);
            Log.Logger.Information($"Registered the OPC UA structure DataType {definition.TypeName}Type with {fields.Count} fields.");
        }

        /// <summary>Adds the structure to the OPC Binary type dictionary of the namespace, for clients that decode structures with it.</summary>
        private static void AddDescription(AdsStructureDefinition definition, BaseObjectState encoding, UANodeManager nodeManager, ushort namespaceIndex)
        {
            string namespaceUri = nodeManager.Server.NamespaceUris.GetString(namespaceIndex);
            NodeId dictionaryId = new(namespaceUri + ".BinarySchema", namespaceIndex);
            BaseDataVariableState dictionary = nodeManager.Find(dictionaryId) as BaseDataVariableState;

            bool isNew = dictionary == null;
            if (isNew)
            {
                dictionary = new BaseDataVariableState(null)
                {
                    NodeId = dictionaryId,
                    SymbolicName = namespaceUri + ".BinarySchema",
                    BrowseName = new QualifiedName(namespaceUri, namespaceIndex),
                    DisplayName = new LocalizedText("en", namespaceUri),
                    WriteMask = AttributeWriteMask.None,
                    UserWriteMask = AttributeWriteMask.None,
                    TypeDefinitionId = VariableTypeIds.DataTypeDictionaryType,
                    DataType = DataTypeIds.ByteString,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                };

                dictionary.AddReference(ReferenceTypeIds.HasComponent, true, ObjectIds.OPCBinarySchema_TypeSystem);
                nodeManager.Find(ObjectIds.OPCBinarySchema_TypeSystem)?.AddReference(ReferenceTypeIds.HasComponent, false, dictionaryId);

                PropertyState<string> namespaceProperty = PropertyState<string>.With<VariantBuilder>(dictionary);
                namespaceProperty.NodeId = new NodeId(namespaceUri + ".BinarySchema.NamespaceUri", namespaceIndex);
                namespaceProperty.BrowseName = new QualifiedName("NamespaceUri", 0);
                namespaceProperty.DisplayName = new LocalizedText("en", "NamespaceUri");
                namespaceProperty.ReferenceTypeId = ReferenceTypeIds.HasProperty;
                namespaceProperty.TypeDefinitionId = VariableTypeIds.PropertyType;
                namespaceProperty.DataType = DataTypeIds.String;
                namespaceProperty.ValueRank = ValueRanks.Scalar;
                namespaceProperty.AccessLevel = AccessLevels.CurrentRead;
                namespaceProperty.UserAccessLevel = AccessLevels.CurrentRead;
                namespaceProperty.Value = namespaceUri;
                dictionary.AddChild(namespaceProperty);
            }

            NodeId descriptionId = new(definition.TypeName + "Type_Description", namespaceIndex);
            BaseDataVariableState description = new(dictionary)
            {
                NodeId = descriptionId,
                BrowseName = new QualifiedName(definition.TypeName, namespaceIndex),
                DisplayName = new LocalizedText("en", definition.TypeName),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = VariableTypeIds.DataTypeDescriptionType,
                DataType = DataTypeIds.String,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = definition.TypeName
            };

            encoding.AddReference(ReferenceTypeIds.HasDescription, false, descriptionId);
            description.AddReference(ReferenceTypeIds.HasDescription, true, encoding.NodeId);
            dictionary.AddChild(description);
            nodeManager.AddPredefinedNodePublic(isNew ? dictionary : description);

            RebuildSchema(dictionary, namespaceUri, namespaceIndex, nodeManager);
        }

        /// <summary>Rebuilds the OPC Binary schema of the dictionary from the structure DataTypes it describes.</summary>
        private static void RebuildSchema(BaseDataVariableState dictionary, string namespaceUri, ushort namespaceIndex, UANodeManager nodeManager)
        {
            StringBuilder types = new();
            List<BaseInstanceState> children = [];
            dictionary.GetChildren(nodeManager.SystemContext, children);
            foreach (BaseInstanceState child in children)
            {
                if (!(child is BaseDataVariableState description) || (description.TypeDefinitionId != VariableTypeIds.DataTypeDescriptionType))
                {
                    continue;
                }

                string typeName = description.BrowseName.Name;
                if (!(nodeManager.Find(new NodeId(typeName + "Type", namespaceIndex)) is DataTypeState dataType) || dataType.DataTypeDefinition.IsNull
                    || !dataType.DataTypeDefinition.TryGetValue(out StructureDefinition structure, nodeManager.Server.MessageContext) || (structure == null))
                {
                    continue;
                }

                types.AppendLine($"  <opc:StructuredType Name=\"{SecurityElement.Escape(typeName)}\" BaseType=\"ua:ExtensionObject\">");
                foreach (StructureField field in structure.Fields)
                {
                    string name = SecurityElement.Escape(field.Name);
                    string type = BsdTypeName(field.DataType, namespaceIndex, nodeManager);
                    if (field.ValueRank == ValueRanks.OneDimension)
                    {
                        types.AppendLine($"    <opc:Field Name=\"NoOf{name}\" TypeName=\"opc:Int32\" />");
                        types.AppendLine($"    <opc:Field Name=\"{name}\" TypeName=\"{type}\" LengthField=\"NoOf{name}\" />");
                    }
                    else
                    {
                        types.AppendLine($"    <opc:Field Name=\"{name}\" TypeName=\"{type}\" />");
                    }
                }

                types.AppendLine("  </opc:StructuredType>");
            }

            string schema =
                "<opc:TypeDictionary" +
                " xmlns:opc=\"http://opcfoundation.org/BinarySchema/\"" +
                " xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"" +
                " xmlns:ua=\"http://opcfoundation.org/UA/\"" +
                $" xmlns:tns=\"{SecurityElement.Escape(namespaceUri)}\"" +
                " DefaultByteOrder=\"LittleEndian\"" +
                $" TargetNamespace=\"{SecurityElement.Escape(namespaceUri)}\">" +
                Environment.NewLine +
                "  <opc:Import Namespace=\"http://opcfoundation.org/UA/\" Location=\"Opc.Ua.BinarySchema.bsd\"/>" +
                Environment.NewLine +
                types +
                "</opc:TypeDictionary>";

            dictionary.Value = Variant.From((ByteString)Encoding.UTF8.GetBytes(schema));
        }

        private static string BsdTypeName(NodeId dataType, ushort namespaceIndex, UANodeManager nodeManager)
        {
            if ((dataType.NamespaceIndex == 0) && (dataType.IdType == IdType.Numeric) && dataType.TryGetValue(out uint id))
            {
                return id switch
                {
                    DataTypes.Boolean => "opc:Boolean",
                    DataTypes.SByte => "opc:SByte",
                    DataTypes.Byte => "opc:Byte",
                    DataTypes.Int16 => "opc:Int16",
                    DataTypes.UInt16 => "opc:UInt16",
                    DataTypes.Int32 => "opc:Int32",
                    DataTypes.UInt32 => "opc:UInt32",
                    DataTypes.Int64 => "opc:Int64",
                    DataTypes.UInt64 => "opc:UInt64",
                    DataTypes.Float => "opc:Float",
                    DataTypes.Double => "opc:Double",
                    DataTypes.String => "opc:String",
                    _ => "opc:Variant"
                };
            }

            // a nested structure is described under its type name, the DataType name without the Type suffix
            if ((dataType.NamespaceIndex == namespaceIndex) && (nodeManager.Find(dataType) is DataTypeState type) && type.BrowseName.Name.EndsWith("Type", StringComparison.Ordinal))
            {
                return "tns:" + SecurityElement.Escape(type.BrowseName.Name[..^"Type".Length]);
            }

            return "opc:Variant";
        }
    }
}
