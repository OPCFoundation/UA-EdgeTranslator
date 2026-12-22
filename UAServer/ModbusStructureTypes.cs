namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// Creates the OPC UA DataTypes of Modbus structure definitions (<c>modv:structureDefinition</c>) in the namespace
    /// of an asset: a structure DataType named <c>{typeName}Type</c> with one field per structure field, its Default
    /// Binary encoding and its entry in the OPC Binary type dictionary of the namespace. A structure property is
    /// mapped onto the DataType with <c>uav:mapToType</c>, which is set automatically when the property has none.
    /// </summary>
    public static class ModbusStructureTypes
    {
        /// <summary>The value of uav:mapToType for a structure of an asset.</summary>
        public static string MapToType(string assetName, string typeName) => StructureDataTypes.MapToType(assetName, typeName);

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
            List<StructureField> fields = new();
            foreach (ModbusFieldDefinition field in definition.Fields)
            {
                fields.Add(new StructureField()
                {
                    Name = field.Name,
                    Description = new LocalizedText("en", field.Description ?? string.Empty),
                    DataType = (field.StructureDefinition != null) ? StructureDataTypes.DataTypeId(field.StructureDefinition.TypeName, namespaceIndex) : DataTypeOf(field.DataType.Value),
                    ValueRank = field.ElementCount.HasValue ? ValueRanks.OneDimension : ValueRanks.Scalar,
                    ArrayDimensions = field.ElementCount.HasValue ? new ArrayOf<uint>(new[] { (uint)field.ElementCount.Value }) : default,
                    MaxStringLength = (field.DataType == ModbusFieldType.String) ? (uint)(field.Length.Value - 1) : 0,
                    IsOptional = false
                });
            }

            // a DataType that already exists is defined by a companion model, or by an earlier load of this Thing Description
            StructureDataTypes.Register(nodeManager, namespaceIndex, definition.TypeName, fields);
        }
    }
}
