namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;

    /// <summary>
    /// Converts between the OPC UA binary body of a structure (OPC 10000-6, 5.2.6) that a
    /// <see cref="UAStructureDefinition"/> describes and its field values: one member per field in declaration order,
    /// an array as an <see cref="object"/> array, a nested structure as a nested dictionary.
    /// The remote layout is the one of the server's DataType. The local layout is the one of the DataType the driver
    /// registers in the translator, where a DateTime field is a String and an enumeration an Int32.
    /// </summary>
    public static class UAStructureCodec
    {
        /// <summary>Decodes a structure body; a DateTime of the remote layout becomes its ISO 8601 text.</summary>
        public static Dictionary<string, object> Decode(UAStructureDefinition definition, byte[] body, IServiceMessageContext context, bool localLayout, string path)
        {
            ArgumentNullException.ThrowIfNull(definition);
            body ??= [];

            using BinaryDecoder decoder = new(body, context);
            Dictionary<string, object> values;
            try
            {
                values = ReadFields(decoder, definition, localLayout, body.Length, path);
            }
            catch (Exception ex) when (ex is ServiceResultException or EndOfStreamException or IOException)
            {
                throw new ArgumentException($"{path}: the encoded structure does not match the fields of {definition.TypeName}: {ex.Message}", ex);
            }

            if (decoder.Position != body.Length)
            {
                throw new ArgumentException($"{path}: the encoded structure has {body.Length - decoder.Position} bytes more than the fields of {definition.TypeName}.");
            }

            return values;
        }

        /// <summary>Encodes field values in the remote layout; every field must have a value.</summary>
        public static byte[] Encode(UAStructureDefinition definition, IDictionary<string, object> values, IServiceMessageContext context, string path)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(values);

            using BinaryEncoder encoder = new(context);
            WriteFields(encoder, definition, values, path);
            return encoder.CloseAndReturnBuffer();
        }

        /// <summary>
        /// The fields of <paramref name="current"/> with the members of <paramref name="update"/> applied: a member of
        /// a nested structure is merged into it, any other member replaces the field. A member that names no field
        /// is rejected, so a typo does not silently write nothing.
        /// </summary>
        public static Dictionary<string, object> Merge(UAStructureDefinition definition, IDictionary<string, object> current, object update, string path)
        {
            ArgumentNullException.ThrowIfNull(definition);

            Dictionary<string, object> result = (current == null) ? new(StringComparer.Ordinal) : new(current, StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> member in MembersOf(update, definition.TypeName, path))
            {
                UAFieldDefinition field = definition.Fields.Find(f => string.Equals(f.Name, member.Key, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"{path}: {definition.TypeName} has no field named {member.Key}.");

                object value = Normalize(member.Value);
                if ((field.StructureDefinition != null) && !field.IsArray && (value != null)
                    && result.TryGetValue(field.Name, out object existing) && (existing is IDictionary<string, object> nested))
                {
                    value = Merge(field.StructureDefinition, nested, value, path + "." + field.Name);
                }

                result[field.Name] = value;
            }

            return result;
        }

        /// <summary>The members of a structure value: a dictionary, a JSON object or the text of one.</summary>
        public static Dictionary<string, object> MembersOf(object value, string typeName, string path)
        {
            IEnumerable<KeyValuePair<string, object>> members = value switch
            {
                IDictionary<string, object> dictionary => dictionary,
                JObject json => Properties(json),
                string text when text.TrimStart().StartsWith('{') => Properties(ParseObject(text, path)),
                IDictionary map => Entries(map),
                _ => throw new ArgumentException($"{path}: expected a {typeName} structure, an object with one member per field.")
            };

            Dictionary<string, object> result = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> member in members)
            {
                if (!result.TryAdd(member.Key, Normalize(member.Value)))
                {
                    throw new ArgumentException($"{path}: the field {member.Key} is given more than once.");
                }
            }

            return result;
        }

        private static IEnumerable<KeyValuePair<string, object>> Properties(JObject json)
        {
            foreach (JProperty property in json.Properties())
            {
                yield return new KeyValuePair<string, object>(property.Name, property.Value);
            }
        }

        private static IEnumerable<KeyValuePair<string, object>> Entries(IDictionary map)
        {
            foreach (DictionaryEntry entry in map)
            {
                yield return new KeyValuePair<string, object>(Convert.ToString(entry.Key, CultureInfo.InvariantCulture), entry.Value);
            }
        }

        private static JObject ParseObject(string text, string path)
        {
            try
            {
                return JObject.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"{path}: the structure value is not a JSON object: {ex.Message}", ex);
            }
        }

        /// <summary>A JSON value as the CLR value it holds, a JSON array as a list.</summary>
        private static object Normalize(object value)
        {
            switch (value)
            {
                case JValue json:
                    return json.Value;
                case JObject json:
                    Dictionary<string, object> members = new(StringComparer.Ordinal);
                    foreach (JProperty property in json.Properties())
                    {
                        members[property.Name] = Normalize(property.Value);
                    }

                    return members;
                case JArray json:
                    List<object> elements = new(json.Count);
                    foreach (JToken element in json)
                    {
                        elements.Add(Normalize(element));
                    }

                    return elements;
                default:
                    return value;
            }
        }

        private static Dictionary<string, object> ReadFields(BinaryDecoder decoder, UAStructureDefinition definition, bool localLayout, int bodyLength, string path)
        {
            Dictionary<string, object> values = new(StringComparer.Ordinal);
            foreach (UAFieldDefinition field in definition.Fields)
            {
                string fieldPath = path + "." + field.Name;
                if (!field.IsArray)
                {
                    values[field.Name] = ReadElement(decoder, field, localLayout, bodyLength, fieldPath);
                    continue;
                }

                int length = decoder.ReadInt32(field.Name);
                if (length > bodyLength)
                {
                    throw new ArgumentException($"{fieldPath}: the encoded array claims {length} elements, more than the structure holds.");
                }

                object[] elements = new object[Math.Max(length, 0)];
                for (int i = 0; i < elements.Length; i++)
                {
                    elements[i] = ReadElement(decoder, field, localLayout, bodyLength, fieldPath);
                }

                values[field.Name] = elements;
            }

            return values;
        }

        private static object ReadElement(BinaryDecoder decoder, UAFieldDefinition field, bool localLayout, int bodyLength, string path)
        {
            if (field.StructureDefinition != null)
            {
                return ReadFields(decoder, field.StructureDefinition, localLayout, bodyLength, path);
            }

            string name = field.Name;
            switch (field.DataType)
            {
                case "Boolean": return decoder.ReadBoolean(name);
                case "SByte": return decoder.ReadSByte(name);
                case "Byte": return decoder.ReadByte(name);
                case "Int16": return decoder.ReadInt16(name);
                case "UInt16": return decoder.ReadUInt16(name);
                case "Int32":
                case "Enumeration": return decoder.ReadInt32(name);
                case "UInt32": return decoder.ReadUInt32(name);
                case "Int64": return decoder.ReadInt64(name);
                case "UInt64": return decoder.ReadUInt64(name);
                case "Float": return decoder.ReadFloat(name);
                case "Double": return decoder.ReadDouble(name);
                case "String": return decoder.ReadString(name);
                case "DateTime": return localLayout ? decoder.ReadString(name) : ToText((DateTime)decoder.ReadDateTime(name));
                default: throw new ArgumentException($"{path}: the field type {field.DataType} is not supported.");
            }
        }

        private static string ToText(DateTime time)
        {
            return DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
        }

        private static void WriteFields(BinaryEncoder encoder, UAStructureDefinition definition, IDictionary<string, object> values, string path)
        {
            foreach (UAFieldDefinition field in definition.Fields)
            {
                string fieldPath = path + "." + field.Name;
                if (!TryGetMember(values, field.Name, out object value))
                {
                    throw new ArgumentException($"{fieldPath}: the structure value has no member for this field.");
                }

                if (!field.IsArray)
                {
                    WriteElement(encoder, field, value, fieldPath);
                    continue;
                }

                if ((value is string) || ((value != null) && (value is not IEnumerable)))
                {
                    throw new ArgumentException($"{fieldPath}: expected an array.");
                }

                List<object> elements = new();
                foreach (object element in (IEnumerable)value ?? Array.Empty<object>())
                {
                    elements.Add(element);
                }

                encoder.WriteInt32(field.Name, elements.Count);
                foreach (object element in elements)
                {
                    WriteElement(encoder, field, element, fieldPath);
                }
            }
        }

        private static bool TryGetMember(IDictionary<string, object> values, string name, out object value)
        {
            if (values.TryGetValue(name, out value))
            {
                return true;
            }

            foreach (KeyValuePair<string, object> member in values)
            {
                if (string.Equals(member.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = member.Value;
                    return true;
                }
            }

            return false;
        }

        private static void WriteElement(BinaryEncoder encoder, UAFieldDefinition field, object value, string path)
        {
            value = Normalize(value);
            if (field.StructureDefinition != null)
            {
                WriteFields(encoder, field.StructureDefinition, MembersOf(value, field.StructureDefinition.TypeName, path), path);
                return;
            }

            string name = field.Name;
            CultureInfo invariant = CultureInfo.InvariantCulture;
            try
            {
                switch (field.DataType)
                {
                    case "Boolean": encoder.WriteBoolean(name, Convert.ToBoolean(value, invariant)); break;
                    case "SByte": encoder.WriteSByte(name, Convert.ToSByte(value, invariant)); break;
                    case "Byte": encoder.WriteByte(name, Convert.ToByte(value, invariant)); break;
                    case "Int16": encoder.WriteInt16(name, Convert.ToInt16(value, invariant)); break;
                    case "UInt16": encoder.WriteUInt16(name, Convert.ToUInt16(value, invariant)); break;
                    case "Int32":
                    case "Enumeration": encoder.WriteInt32(name, Convert.ToInt32(value, invariant)); break;
                    case "UInt32": encoder.WriteUInt32(name, Convert.ToUInt32(value, invariant)); break;
                    case "Int64": encoder.WriteInt64(name, Convert.ToInt64(value, invariant)); break;
                    case "UInt64": encoder.WriteUInt64(name, Convert.ToUInt64(value, invariant)); break;
                    case "Float": encoder.WriteFloat(name, Convert.ToSingle(value, invariant)); break;
                    case "Double": encoder.WriteDouble(name, Convert.ToDouble(value, invariant)); break;
                    case "String": encoder.WriteString(name, (value == null) ? null : Convert.ToString(value, invariant)); break;
                    case "DateTime": encoder.WriteDateTime(name, ToDateTime(value)); break;
                    default: throw new ArgumentException($"{path}: the field type {field.DataType} is not supported.");
                }
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                throw new ArgumentException($"{path}: {value} is not a valid {field.DataType}: {ex.Message}", ex);
            }
        }

        private static DateTime ToDateTime(object value)
        {
            return value switch
            {
                null => DateTime.MinValue,
                DateTime time => (time.Kind == DateTimeKind.Unspecified) ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime(),
                DateTimeOffset time => time.UtcDateTime,
                string text when string.IsNullOrWhiteSpace(text) => DateTime.MinValue,
                string text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                _ => throw new InvalidCastException($"a {value.GetType().Name} is not a date and time.")
            };
        }
    }
}
