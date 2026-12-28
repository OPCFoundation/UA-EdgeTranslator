namespace Opc.Ua.Edge.Translator.PubSub
{
    using Opc.Ua;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text.Json;

    /// <summary>
    /// Translates structures between the binary encoding the translator holds them in and the
    /// JSON object with one member per field that OPC UA messages use. Structures of assets are
    /// described by their DataType node only, so the SDK cannot do this.
    /// </summary>
    internal static class StructureJson
    {
        private const int MaxDepth = 16;
        private const int MaxArrayLength = 65535;

        /// <summary>
        /// Returns <paramref name="structure"/> with a JSON body, or unchanged when its layout is not known.
        /// </summary>
        /// <param name="getDefinition">Returns the definition of a structure DataType, or null.</param>
        public static ExtensionObject FromBinary(ExtensionObject structure, NodeId dataType, Func<NodeId, StructureDefinition> getDefinition, IServiceMessageContext context)
        {
            StructureDefinition definition = getDefinition(dataType);
            if (definition == null)
            {
                return structure;
            }

            try
            {
                byte[] body;
                if (structure.TryGetAsBinary(out ByteString bytes, context))
                {
                    body = bytes.ToArray();
                }
                else if (structure.TryGetValue(out IEncodeable encodeable, context))
                {
                    using var encoder = new BinaryEncoder(context);
                    encodeable.Encode(encoder);
                    body = encoder.CloseAndReturnBuffer();
                }
                else
                {
                    return structure;
                }

                using var decoder = new BinaryDecoder(body, context);
                Dictionary<string, object> fields = ReadFields(decoder, definition, getDefinition, 0);
                return new ExtensionObject(NodeId.ToExpandedNodeId(dataType, context.NamespaceUris), JsonSerializer.Serialize(fields));
            }
            catch (Exception ex) when (ex is ServiceResultException or NotSupportedException or System.IO.IOException)
            {
                return structure;
            }
        }

        /// <summary>
        /// Reads the fields of a structure from <paramref name="json"/> in the form the node manager
        /// encodes. Throws when a field is missing, unknown or of another type, because it would
        /// otherwise be written to the asset as zero.
        /// </summary>
        public static Dictionary<string, object> ParseFields(string json, StructureDefinition definition, Func<NodeId, StructureDefinition> getDefinition)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                return ParseFields(document.RootElement, definition, getDefinition, string.Empty);
            }
            catch (JsonException ex)
            {
                throw Mismatch($"The structure is not valid JSON: {ex.Message}");
            }
        }

        private static Dictionary<string, object> ReadFields(BinaryDecoder decoder, StructureDefinition definition, Func<NodeId, StructureDefinition> getDefinition, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new NotSupportedException("The structure is nested too deeply.");
            }

            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (StructureField field in definition.Fields)
            {
                if (field.ValueRank < ValueRanks.OneDimension)
                {
                    fields[field.Name] = ReadValue(decoder, field, getDefinition, depth);
                    continue;
                }

                int count = decoder.ReadInt32(field.Name);
                if (count > MaxArrayLength)
                {
                    throw new NotSupportedException("The array is too long.");
                }

                var elements = new List<object>();
                for (int i = 0; i < count; i++)
                {
                    elements.Add(ReadValue(decoder, field, getDefinition, depth));
                }

                fields[field.Name] = elements;
            }

            return fields;
        }

        // The mirror of UANodeManager.EncodeField. OPC UA JSON holds 64-bit integers as text.
        private static object ReadValue(BinaryDecoder decoder, StructureField field, Func<NodeId, StructureDefinition> getDefinition, int depth)
        {
            if (field.DataType.NamespaceIndex != 0)
            {
                return ReadFields(decoder, getDefinition(field.DataType) ?? throw new NotSupportedException("The type is not known."), getDefinition, depth + 1);
            }

            field.DataType.TryGetValue(out uint id);
            return id switch
            {
                DataTypes.Float => ToJson(decoder.ReadFloat(field.Name)),
                DataTypes.Double => ToJson(decoder.ReadDouble(field.Name)),
                DataTypes.Boolean => decoder.ReadBoolean(field.Name),
                DataTypes.SByte => decoder.ReadSByte(field.Name),
                DataTypes.Byte => decoder.ReadByte(field.Name),
                DataTypes.Int16 => decoder.ReadInt16(field.Name),
                DataTypes.UInt16 => decoder.ReadUInt16(field.Name),
                DataTypes.Int32 => decoder.ReadInt32(field.Name),
                DataTypes.UInt32 => decoder.ReadUInt32(field.Name),
                DataTypes.Int64 => decoder.ReadInt64(field.Name).ToString(CultureInfo.InvariantCulture),
                DataTypes.UInt64 => decoder.ReadUInt64(field.Name).ToString(CultureInfo.InvariantCulture),
                DataTypes.String => decoder.ReadString(field.Name),
                _ => throw new NotSupportedException("The type is not known.")
            };
        }

        private static object ToJson(float value) => float.IsFinite(value) ? value : value.ToString(CultureInfo.InvariantCulture);

        private static object ToJson(double value) => double.IsFinite(value) ? value : value.ToString(CultureInfo.InvariantCulture);

        private static Dictionary<string, object> ParseFields(JsonElement element, StructureDefinition definition, Func<NodeId, StructureDefinition> getDefinition, string path)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw Mismatch($"{(path.Length == 0 ? "The value" : $"The field {path.TrimEnd('.')}")} must be an object.");
            }

            string unknown = element.EnumerateObject()
                .Select(p => p.Name)
                .FirstOrDefault(name => name is not ("UaTypeId" or "UaEncoding") && !definition.Fields.ToArray().Any(f => f.Name == name));
            if (unknown != null)
            {
                throw Mismatch($"The structure has no field {path}{unknown}.");
            }

            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (StructureField field in definition.Fields)
            {
                string name = path + field.Name;
                if (!element.TryGetProperty(field.Name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
                {
                    throw Mismatch($"The field {name} of the structure is missing.");
                }

                if (field.ValueRank < ValueRanks.OneDimension)
                {
                    fields[field.Name] = ParseValue(value, field.DataType, getDefinition, name);
                }
                else if (value.ValueKind == JsonValueKind.Array)
                {
                    fields[field.Name] = value.EnumerateArray().Select(item => ParseValue(item, field.DataType, getDefinition, name)).ToArray();
                }
                else
                {
                    throw Mismatch($"The field {name} must be an array.");
                }
            }

            return fields;
        }

        private static object ParseValue(JsonElement value, NodeId dataType, Func<NodeId, StructureDefinition> getDefinition, string name)
        {
            if (dataType.NamespaceIndex != 0)
            {
                return getDefinition(dataType) is StructureDefinition nested
                    ? ParseFields(value, nested, getDefinition, name + ".")
                    : throw Mismatch($"The type of the field {name} is not known.");
            }

            string text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
            dataType.TryGetValue(out uint id);
            try
            {
                return id switch
                {
                    DataTypes.Float => float.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.Double => double.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.Boolean => bool.Parse(text),
                    DataTypes.SByte => sbyte.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.Byte => byte.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.Int16 => short.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.UInt16 => ushort.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.Int32 => int.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.UInt32 => uint.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.Int64 => long.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.UInt64 => ulong.Parse(text, CultureInfo.InvariantCulture),
                    DataTypes.String when value.ValueKind == JsonValueKind.String => text,
                    _ => throw new FormatException()
                };
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw Mismatch($"{text} is not a valid value of the field {name}.");
            }
        }

        private static ServiceResultException Mismatch(string message) => new(StatusCodes.BadTypeMismatch, message);
    }
}
