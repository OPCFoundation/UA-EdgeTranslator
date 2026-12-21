namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Security;
    using System.Text;

    /// <summary>
    /// Creates the OPC UA DataTypes of Modbus structure definitions (<c>modv:structureDefinition</c>) in the namespace
    /// of an asset: a structure DataType named <c>{typeName}Type</c> with one field per structure field, its Default
    /// Binary encoding and its entry in the OPC Binary type dictionary of the namespace. A structure property is
    /// mapped onto the DataType with <c>uav:mapToType</c>, which is set automatically when the property has none.
    /// </summary>
    public static class ModbusStructureTypes
    {
        /// <summary>The value of uav:mapToType for a structure of an asset.</summary>
        public static string MapToType(string assetName, string typeName) => $"nsu={UANodeManager.AssetNamespaceUri(assetName)};s={typeName}Type";

        /// <summary>The OPC UA DataType of an elementary structure field.</summary>
        public static NodeId DataTypeOf(ModbusFieldType type)
        {
            return type switch
            {
                ModbusFieldType.Boolean => DataTypeIds.Boolean,
                ModbusFieldType.SByte => DataTypeIds.SByte,
                ModbusFieldType.Byte => DataTypeIds.Byte,
                ModbusFieldType.Int16 => DataTypeIds.Int16,
                ModbusFieldType.UInt16 => DataTypeIds.UInt16,
                ModbusFieldType.Int32 => DataTypeIds.Int32,
                ModbusFieldType.UInt32 => DataTypeIds.UInt32,
                ModbusFieldType.Int64 => DataTypeIds.Int64,
                ModbusFieldType.UInt64 => DataTypeIds.UInt64,
                ModbusFieldType.Float => DataTypeIds.Float,
                ModbusFieldType.Double => DataTypeIds.Double,
                _ => DataTypeIds.String
            };
        }

        /// <summary>The structure definition of a Modbus form, or null when it has none or it cannot be read.</summary>
        public static ModbusStructureDefinition DefinitionOf(object form)
        {
            try
            {
                JToken json = (form is string text) ? JToken.Parse(text) : ((form as JToken) ?? JToken.FromObject(form));
                return (json as JObject)?["modv:structureDefinition"]?.ToObject<ModbusStructureDefinition>();
            }
            catch (Exception)
            {
                // not a form with a readable structure definition; CreateTag reports why
                return null;
            }
        }

        /// <summary>
        /// Registers the structure types the property forms of a Thing Description define and maps each structure
        /// property without a <c>uav:mapToType</c> onto its type. A definition that is invalid, or whose type name
        /// has another layout elsewhere in the Thing Description, is logged and skipped.
        /// </summary>
        public static void RegisterFromThingDescription(ThingDescription td, UANodeManager nodeManager)
        {
            if ((td?.Properties == null) || (nodeManager == null) || string.IsNullOrEmpty(td.Name))
            {
                return;
            }

            int namespaceIndex = nodeManager.Server.NamespaceUris.GetIndex(UANodeManager.AssetNamespaceUri(td.Name));
            if (namespaceIndex < 0)
            {
                return;
            }

            Dictionary<string, ModbusStructureDefinition> layouts = new(StringComparer.Ordinal);
            List<ModbusStructureDefinition> definitions = new();
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value?.Forms ?? [])
                {
                    ModbusStructureDefinition definition = DefinitionOf(form);
                    if (definition == null)
                    {
                        continue;
                    }

                    string problem = definition.Validate();
                    ModbusStructureDefinition conflict = (problem == null)
                        ? definition.SelfAndNested().FirstOrDefault(d => layouts.TryGetValue(d.TypeName, out ModbusStructureDefinition known) && !known.SameLayout(d))
                        : null;
                    if (conflict != null)
                    {
                        problem = $"The structure {conflict.TypeName} is defined with different layouts in this Thing Description; one type name has one layout.";
                    }

                    if (problem != null)
                    {
                        Log.Logger.Error("The structure definition of the Modbus property {Property} is not registered: {Problem}", property.Key, problem);
                        continue;
                    }

                    foreach (ModbusStructureDefinition nested in definition.SelfAndNested())
                    {
                        layouts.TryAdd(nested.TypeName, nested);
                    }

                    definitions.Add(definition);
                    if (string.IsNullOrEmpty(property.Value.OpcUaType))
                    {
                        property.Value.OpcUaType = MapToType(td.Name, definition.TypeName);
                    }
                }
            }

            Register(definitions, nodeManager, (ushort)namespaceIndex);
        }

        /// <summary>Registers the definitions, nested ones first; a type name already registered or defined is skipped.</summary>
        public static void Register(IEnumerable<ModbusStructureDefinition> definitions, UANodeManager nodeManager, ushort namespaceIndex)
        {
            HashSet<string> registered = new(StringComparer.Ordinal);
            foreach (ModbusStructureDefinition root in definitions)
            {
                foreach (ModbusStructureDefinition definition in root.SelfAndNested())
                {
                    if (registered.Add(definition.TypeName))
                    {
                        Create(definition, nodeManager, namespaceIndex);
                    }
                }
            }
        }

        private static void Create(ModbusStructureDefinition definition, UANodeManager nodeManager, ushort namespaceIndex)
        {
            NodeId dataTypeId = new(definition.TypeName + "Type", namespaceIndex);
            if (nodeManager.Find(dataTypeId) != null)
            {
                // defined by a companion model, or by an earlier load of this Thing Description
                return;
            }

            List<StructureField> fields = new();
            foreach (ModbusFieldDefinition field in definition.Fields)
            {
                fields.Add(new StructureField()
                {
                    Name = field.Name,
                    Description = new LocalizedText("en", field.Description ?? string.Empty),
                    DataType = (field.StructureDefinition != null) ? new NodeId(field.StructureDefinition.TypeName + "Type", namespaceIndex) : DataTypeOf(field.DataType.Value),
                    ValueRank = field.ElementCount.HasValue ? ValueRanks.OneDimension : ValueRanks.Scalar,
                    ArrayDimensions = field.ElementCount.HasValue ? new ArrayOf<uint>(new[] { (uint)field.ElementCount.Value }) : default,
                    MaxStringLength = (field.DataType == ModbusFieldType.String) ? (uint)(field.Length.Value - 1) : 0,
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
            Log.Logger.Information("Registered the OPC UA structure DataType {TypeName}Type with {FieldCount} fields.", definition.TypeName, fields.Count);
        }

        /// <summary>Adds the structure to the OPC Binary type dictionary of the namespace, for clients that decode structures with it.</summary>
        private static void AddDescription(ModbusStructureDefinition definition, BaseObjectState encoding, UANodeManager nodeManager, ushort namespaceIndex)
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
            List<BaseInstanceState> children = new();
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
