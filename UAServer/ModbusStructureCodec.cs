namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Buffers.Binary;
    using System.Collections;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text;

    /// <summary>
    /// Decodes and encodes composite Modbus values: one-dimensional arrays (<c>modv:elementCount</c>) and
    /// structures (<c>modv:structureDefinition</c>), shared by the ModbusTCP and ModbusRTU drivers.
    /// <para>
    /// A structure is a block of PLC memory mapped onto consecutive registers. The byte and word order of the
    /// form say how the registers hold that memory: the bytes of each register are swapped when
    /// <see cref="AssetTag.SwapPerWord"/>, and the memory is little endian when <see cref="AssetTag.IsBigEndian"/>
    /// equals <see cref="AssetTag.SwapPerWord"/>. A controller that stores a DINT low word first (CDAB,
    /// <c>modv:mostSignificantByte: true</c> and <c>modv:mostSignificantWord: false</c>, such as a CODESYS based
    /// Schneider Electric M2xx) therefore has little endian memory whose bytes are in register order.
    /// </para>
    /// </summary>
    public static class ModbusStructureCodec
    {
        /// <summary>True when <paramref name="tag"/> is an array or a structure.</summary>
        public static bool IsComposite(AssetTag tag)
        {
            return (tag != null) && (tag.ElementCount.HasValue || (tag.Structure != null));
        }

        /// <summary>The number of registers (or, for coils and discrete inputs, bits) a composite value spans.</summary>
        public static int Quantity(AssetTag tag)
        {
            int count = tag.ElementCount ?? 1;
            if (IsBitEntity(tag))
            {
                return count;
            }

            if (tag.Structure != null)
            {
                return (int)(((tag.Structure.ByteSize.Value * count) + 1) / 2);
            }

            return (ModbusValueCodec.RegisterCount(tag.Type) ?? 1) * count;
        }

        /// <summary>Checks a composite tag; returns null when it is valid, otherwise the reason.</summary>
        public static string Validate(AssetTag tag)
        {
            if (tag.ElementCount is int count && count < 1)
            {
                return "modv:elementCount must be a positive integer.";
            }

            bool bits = IsBitEntity(tag);
            if (tag.Structure != null)
            {
                if (bits)
                {
                    return $"modv:structureDefinition requires a register entity, not {tag.Entity}.";
                }

                if ((tag.Multiplier != 0.0f) && (tag.Multiplier != 1.0f))
                {
                    return "modv:multiplier does not apply to a modv:structureDefinition.";
                }

                string problem = tag.Structure.Validate();
                if (problem != null)
                {
                    return problem;
                }
            }
            else if (bits)
            {
                if (tag.Type != "Boolean")
                {
                    return $"An array of {tag.Entity} values has the type xsd:boolean, not {tag.Type}.";
                }
            }
            else if ((tag.Type != "Boolean") && (ModbusValueCodec.RegisterCount(tag.Type) == null))
            {
                return $"An array of {tag.Type} values is not supported; use a modv:structureDefinition for strings.";
            }

            long quantity = (tag.Structure != null)
                ? ((tag.Structure.ByteSize.Value * (tag.ElementCount ?? 1)) + 1) / 2
                : Quantity(tag);
            // A value that is also written must fit the smaller limit of the write functions.
            int limit = tag.Entity switch
            {
                "Coil" => tag.IsReadOnly ? ModbusBatch.MaxReadBits : ModbusBatch.MaxWriteCoils,
                "DiscreteInput" => ModbusBatch.MaxReadBits,
                "InputRegister" => ModbusBatch.MaxReadRegisters,
                _ => tag.IsReadOnly ? ModbusBatch.MaxReadRegisters : ModbusBatch.MaxWriteRegisters
            };

            if (quantity > limit)
            {
                return $"The value spans {quantity} {(bits ? "bits" : "registers")}, more than the {limit} one Modbus request of {tag.Entity} transfers.";
            }

            string[] addressParts = tag.Address?.Split(['?', '&', '=']) ?? [];
            if ((addressParts.Length != 3) || (addressParts[1] != "quantity")
                || !int.TryParse(addressParts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int declared))
            {
                return $"The href '{tag.Address}' must end with '?quantity={quantity}'.";
            }

            if (declared != quantity)
            {
                return $"The value spans {quantity} {(bits ? "bits" : "registers")}, but the href '{tag.Address}' reads {declared}. Set '?quantity={quantity}'.";
            }

            return null;
        }

        /// <summary>
        /// Decodes the wire bytes of a composite value: a typed array for elementary arrays, a <see cref="bool"/> array
        /// for coils and discrete inputs, a dictionary with one member per field for a structure, and an array of such
        /// dictionaries for an array of structures.
        /// </summary>
        public static object Decode(AssetTag tag, byte[] wireBytes)
        {
            ArgumentNullException.ThrowIfNull(wireBytes);

            int quantity = Quantity(tag);
            int expected = IsBitEntity(tag) ? (quantity + 7) / 8 : quantity * 2;
            if (wireBytes.Length < expected)
            {
                throw new ArgumentException($"Modbus tag '{tag.Name}' requires {expected} wire byte(s) but {wireBytes.Length} were read. Check the '?quantity=' in the href.");
            }

            if (IsBitEntity(tag))
            {
                bool[] bits = new bool[quantity];
                for (int i = 0; i < quantity; i++)
                {
                    bits[i] = (wireBytes[i / 8] & (1 << (i % 8))) != 0;
                }

                return bits;
            }

            if (tag.Structure == null)
            {
                return DecodeElementaryArray(tag, wireBytes);
            }

            byte[] memory = ToMemory(tag, wireBytes, expected);
            bool littleEndian = IsLittleEndian(tag);
            ModbusStructureDefinition definition = tag.Structure;
            if (!tag.ElementCount.HasValue)
            {
                return DecodeStructure(definition, memory, 0, littleEndian);
            }

            Dictionary<string, object>[] elements = new Dictionary<string, object>[tag.ElementCount.Value];
            for (int i = 0; i < elements.Length; i++)
            {
                elements[i] = DecodeStructure(definition, memory, (int)(i * definition.ByteSize.Value), littleEndian);
            }

            return elements;
        }

        /// <summary>
        /// Encodes a composite value into wire bytes (big endian per register), or, for coils, into one byte per
        /// coil. The fields a structure value omits keep the bytes of <paramref name="currentWireBytes"/>, the
        /// current registers, or are zero when they are not given. Arrays are only written as a whole.
        /// </summary>
        public static byte[] Encode(AssetTag tag, object value, byte[] currentWireBytes = null)
        {
            if (IsBitEntity(tag))
            {
                return EncodeCoils(tag, value).Select(b => b ? (byte)1 : (byte)0).ToArray();
            }

            if (tag.Structure == null)
            {
                return EncodeElementaryArray(tag, value);
            }

            int byteCount = Quantity(tag) * 2;
            byte[] memory = ((currentWireBytes != null) && (currentWireBytes.Length >= byteCount))
                ? ToMemory(tag, currentWireBytes, byteCount)
                : new byte[byteCount];

            bool littleEndian = IsLittleEndian(tag);
            ModbusStructureDefinition definition = tag.Structure;
            if (tag.ElementCount.HasValue)
            {
                EncodeStructureArray(definition, tag.ElementCount.Value, value, memory, 0, littleEndian, tag.Name);
            }
            else
            {
                if (value == null)
                {
                    throw new ArgumentNullException(nameof(value), $"No {definition.TypeName} value to write to {tag.Name}.");
                }

                EncodeStructure(definition, value, memory, 0, littleEndian, tag.Name);
            }

            return ToMemory(tag, memory, byteCount);
        }

        /// <summary>The values of a coil array to write, exactly <see cref="AssetTag.ElementCount"/> of them.</summary>
        public static bool[] EncodeCoils(AssetTag tag, object value)
        {
            int count = tag.ElementCount ?? 1;
            List<object> elements = ElementsOf(value, $"{tag.Name}: expected an array of {count} xsd:boolean values.");
            if (elements.Count != count)
            {
                throw new ArgumentException($"{tag.Name}: expected {count} xsd:boolean values, not {elements.Count}; the array is only written as a whole.");
            }

            bool[] coils = new bool[count];
            for (int i = 0; i < count; i++)
            {
                object element = elements[i] ?? throw new ArgumentNullException(nameof(value), $"{tag.Name}[{i}] is null.");
                coils[i] = ToBoolean(element);
            }

            return coils;
        }

        /// <summary>True when the write of <paramref name="tag"/> merges into the current registers, which must be read first.</summary>
        public static bool NeedsCurrentValue(AssetTag tag)
        {
            return (tag?.Structure != null) && (tag.Entity == "HoldingRegister");
        }

        private static bool IsBitEntity(AssetTag tag)
        {
            return (tag.Entity == "Coil") || (tag.Entity == "DiscreteInput");
        }

        private static bool IsLittleEndian(AssetTag tag)
        {
            return tag.IsBigEndian == tag.SwapPerWord;
        }

        // Converts between wire bytes and memory bytes; swapping the bytes of each register is its own inverse.
        private static byte[] ToMemory(AssetTag tag, byte[] bytes, int count)
        {
            byte[] result = new byte[count];
            Array.Copy(bytes, result, count);
            if (tag.SwapPerWord)
            {
                for (int i = 0; i + 1 < count; i += 2)
                {
                    (result[i], result[i + 1]) = (result[i + 1], result[i]);
                }
            }

            return result;
        }

        private static AssetTag ElementTag(AssetTag tag)
        {
            return new AssetTag()
            {
                Name = tag.Name,
                Type = tag.Type,
                Entity = tag.Entity,
                IsBigEndian = tag.IsBigEndian,
                SwapPerWord = tag.SwapPerWord,
                Multiplier = tag.Multiplier,
                UnitID = tag.UnitID
            };
        }

        private static object DecodeElementaryArray(AssetTag tag, byte[] wireBytes)
        {
            AssetTag elementTag = ElementTag(tag);
            int registers = ModbusValueCodec.RegisterCount(tag.Type) ?? 1;
            int count = tag.ElementCount.Value;

            object[] values = new object[count];
            uint? worstStatus = null;
            for (int i = 0; i < count; i++)
            {
                byte[] slice = new byte[registers * 2];
                Array.Copy(wireBytes, i * slice.Length, slice, 0, slice.Length);
                object decoded = ModbusValueCodec.Decode(elementTag, slice);
                if (decoded is AssetValue assetValue)
                {
                    worstStatus = assetValue.StatusCode;
                    decoded = assetValue.Value;
                }

                values[i] = decoded;
            }

            Array typed = Array.CreateInstance(values[0].GetType(), count);
            for (int i = 0; i < count; i++)
            {
                typed.SetValue(values[i], i);
            }

            return worstStatus.HasValue ? new AssetValue(typed, worstStatus.Value) : typed;
        }

        private static byte[] EncodeElementaryArray(AssetTag tag, object value)
        {
            AssetTag elementTag = ElementTag(tag);
            int count = tag.ElementCount.Value;
            int registers = ModbusValueCodec.RegisterCount(tag.Type) ?? 1;
            List<object> elements = ElementsOf(value, $"{tag.Name}: expected an array of {count} values.");
            if (elements.Count != count)
            {
                throw new ArgumentException($"{tag.Name}: expected {count} values, not {elements.Count}; the array is only written as a whole.");
            }

            bool wireOrder = ModbusValueCodec.EncodesWireOrder(elementTag);
            byte[] wire = new byte[count * registers * 2];
            for (int i = 0; i < count; i++)
            {
                object element = elements[i] ?? throw new ArgumentNullException(nameof(value), $"{tag.Name}[{i}] is null.");
                int at = i * registers * 2;
                if (tag.Type == "Boolean")
                {
                    wire[at + 1] = ToBoolean(element) ? (byte)1 : (byte)0;
                    continue;
                }

                byte[] bytes = ModbusValueCodec.Encode(elementTag, element);
                for (int j = 0; j + 1 < bytes.Length; j += 2)
                {
                    wire[at + j] = wireOrder ? bytes[j] : bytes[j + 1];
                    wire[at + j + 1] = wireOrder ? bytes[j + 1] : bytes[j];
                }
            }

            return wire;
        }

        private static Dictionary<string, object> DecodeStructure(ModbusStructureDefinition definition, byte[] memory, int offset, bool littleEndian)
        {
            Dictionary<string, object> values = new(StringComparer.Ordinal);
            foreach (ModbusFieldDefinition field in definition.Fields)
            {
                int at = offset + (int)field.ByteOffset.Value;
                if (field.StructureDefinition != null)
                {
                    if (!field.ElementCount.HasValue)
                    {
                        values[field.Name] = DecodeStructure(field.StructureDefinition, memory, at, littleEndian);
                        continue;
                    }

                    Dictionary<string, object>[] structures = new Dictionary<string, object>[field.ElementCount.Value];
                    for (int i = 0; i < structures.Length; i++)
                    {
                        structures[i] = DecodeStructure(field.StructureDefinition, memory, at + (int)(i * field.ElementSize), littleEndian);
                    }

                    values[field.Name] = structures;
                    continue;
                }

                ModbusFieldType type = field.DataType.Value;
                if (!field.ElementCount.HasValue)
                {
                    values[field.Name] = DecodeValue(type, (int)field.ElementSize, memory, at, littleEndian);
                    continue;
                }

                Array elements = Array.CreateInstance(ClrType(type), field.ElementCount.Value);
                for (int i = 0; i < elements.Length; i++)
                {
                    elements.SetValue(DecodeValue(type, (int)field.ElementSize, memory, at + (int)(i * field.ElementSize), littleEndian), i);
                }

                values[field.Name] = elements;
            }

            return values;
        }

        private static object DecodeValue(ModbusFieldType type, int size, byte[] memory, int at, bool littleEndian)
        {
            ReadOnlySpan<byte> span = memory.AsSpan(at, size);
            return type switch
            {
                ModbusFieldType.Boolean => span[0] != 0,
                ModbusFieldType.SByte => (sbyte)span[0],
                ModbusFieldType.Byte => span[0],
                ModbusFieldType.Int16 => littleEndian ? BinaryPrimitives.ReadInt16LittleEndian(span) : BinaryPrimitives.ReadInt16BigEndian(span),
                ModbusFieldType.UInt16 => littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span),
                ModbusFieldType.Int32 => littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span),
                ModbusFieldType.UInt32 => littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span),
                ModbusFieldType.Int64 => littleEndian ? BinaryPrimitives.ReadInt64LittleEndian(span) : BinaryPrimitives.ReadInt64BigEndian(span),
                ModbusFieldType.UInt64 => littleEndian ? BinaryPrimitives.ReadUInt64LittleEndian(span) : BinaryPrimitives.ReadUInt64BigEndian(span),
                ModbusFieldType.Float => littleEndian ? BinaryPrimitives.ReadSingleLittleEndian(span) : BinaryPrimitives.ReadSingleBigEndian(span),
                ModbusFieldType.Double => littleEndian ? BinaryPrimitives.ReadDoubleLittleEndian(span) : BinaryPrimitives.ReadDoubleBigEndian(span),
                _ => DecodeString(span)
            };
        }

        // PLC strings hold one byte per character (ISO 8859-1) up to the first NUL.
        private static string DecodeString(ReadOnlySpan<byte> span)
        {
            int end = span.IndexOf((byte)0);
            return Encoding.Latin1.GetString((end >= 0) ? span[..end] : span);
        }

        private static Type ClrType(ModbusFieldType type)
        {
            return type switch
            {
                ModbusFieldType.Boolean => typeof(bool),
                ModbusFieldType.SByte => typeof(sbyte),
                ModbusFieldType.Byte => typeof(byte),
                ModbusFieldType.Int16 => typeof(short),
                ModbusFieldType.UInt16 => typeof(ushort),
                ModbusFieldType.Int32 => typeof(int),
                ModbusFieldType.UInt32 => typeof(uint),
                ModbusFieldType.Int64 => typeof(long),
                ModbusFieldType.UInt64 => typeof(ulong),
                ModbusFieldType.Float => typeof(float),
                ModbusFieldType.Double => typeof(double),
                _ => typeof(string)
            };
        }

        private static void EncodeStructureArray(ModbusStructureDefinition definition, int count, object value, byte[] memory, int offset, bool littleEndian, string path)
        {
            List<object> elements = ElementsOf(value, $"{path}: expected an array of {count} {definition.TypeName} values.");
            if (elements.Count != count)
            {
                throw new ArgumentException($"{path}: expected {count} {definition.TypeName} values, not {elements.Count}; the array is only written as a whole.");
            }

            for (int i = 0; i < count; i++)
            {
                if (elements[i] != null)
                {
                    EncodeStructure(definition, elements[i], memory, offset + (int)(i * definition.ByteSize.Value), littleEndian, string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"));
                }
            }
        }

        /// <summary>Encodes the fields a structure value names; a field the value omits keeps its bytes.</summary>
        private static void EncodeStructure(ModbusStructureDefinition definition, object value, byte[] memory, int offset, bool littleEndian, string path)
        {
            Dictionary<string, object> members = MembersOf(definition, value, path);
            foreach (string name in members.Keys)
            {
                if (!definition.Fields.Exists(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"{path}: the structure {definition.TypeName} has no field {name}.");
                }
            }

            foreach (ModbusFieldDefinition field in definition.Fields)
            {
                if (!members.TryGetValue(field.Name, out object member) || (member == null))
                {
                    continue;
                }

                int at = offset + (int)field.ByteOffset.Value;
                string fieldPath = path + "." + field.Name;
                if (field.StructureDefinition != null)
                {
                    if (field.ElementCount.HasValue)
                    {
                        EncodeStructureArray(field.StructureDefinition, (int)field.ElementCount.Value, member, memory, at, littleEndian, fieldPath);
                    }
                    else
                    {
                        EncodeStructure(field.StructureDefinition, member, memory, at, littleEndian, fieldPath);
                    }

                    continue;
                }

                if (!field.ElementCount.HasValue)
                {
                    if ((member is IEnumerable) && !(member is string))
                    {
                        throw new ArgumentException($"{fieldPath}: expected a single {field.Type} value, not an array.");
                    }

                    EncodeField(field, member, memory, at, littleEndian, fieldPath);
                    continue;
                }

                long count = field.ElementCount.Value;
                List<object> elements = ElementsOf(member, $"{fieldPath}: expected an array of {count} {field.Type} values.");
                if (elements.Count != count)
                {
                    throw new ArgumentException($"{fieldPath}: expected {count} {field.Type} values, not {elements.Count}; the array is only written as a whole.");
                }

                for (int i = 0; i < elements.Count; i++)
                {
                    if (elements[i] != null)
                    {
                        EncodeField(field, elements[i], memory, at + (int)(i * field.ElementSize), littleEndian, fieldPath);
                    }
                }
            }
        }

        private static void EncodeField(ModbusFieldDefinition field, object value, byte[] memory, int at, bool littleEndian, string path)
        {
            try
            {
                EncodeValue(field.DataType.Value, (int)field.ElementSize, value, memory.AsSpan(at, (int)field.ElementSize), littleEndian);
            }
            catch (Exception ex) when ((ex is ArgumentException) || (ex is FormatException) || (ex is OverflowException) || (ex is InvalidCastException))
            {
                throw new ArgumentException($"{path}: {ex.Message}", ex);
            }
        }

        private static void EncodeValue(ModbusFieldType type, int size, object value, Span<byte> target, bool littleEndian)
        {
            if (value is JValue json)
            {
                value = json.Value;
            }

            CultureInfo invariant = CultureInfo.InvariantCulture;
            switch (type)
            {
                case ModbusFieldType.Boolean:
                    target[0] = ToBoolean(value) ? (byte)1 : (byte)0;
                    break;
                case ModbusFieldType.SByte:
                    target[0] = (byte)Convert.ToSByte(value, invariant);
                    break;
                case ModbusFieldType.Byte:
                    target[0] = Convert.ToByte(value, invariant);
                    break;
                case ModbusFieldType.Int16:
                    WriteInt16(target, Convert.ToInt16(value, invariant), littleEndian);
                    break;
                case ModbusFieldType.UInt16:
                    WriteInt16(target, (short)Convert.ToUInt16(value, invariant), littleEndian);
                    break;
                case ModbusFieldType.Int32:
                    WriteInt32(target, Convert.ToInt32(value, invariant), littleEndian);
                    break;
                case ModbusFieldType.UInt32:
                    WriteInt32(target, (int)Convert.ToUInt32(value, invariant), littleEndian);
                    break;
                case ModbusFieldType.Int64:
                    WriteInt64(target, Convert.ToInt64(value, invariant), littleEndian);
                    break;
                case ModbusFieldType.UInt64:
                    WriteInt64(target, (long)Convert.ToUInt64(value, invariant), littleEndian);
                    break;
                case ModbusFieldType.Float:
                {
                    double number = Convert.ToDouble(value, invariant);
                    if (double.IsFinite(number) && (Math.Abs(number) > float.MaxValue))
                    {
                        throw new OverflowException($"{number} is outside the range of xsd:float.");
                    }

                    WriteInt32(target, BitConverter.SingleToInt32Bits((float)number), littleEndian);
                    break;
                }

                case ModbusFieldType.Double:
                    WriteInt64(target, BitConverter.DoubleToInt64Bits(Convert.ToDouble(value, invariant)), littleEndian);
                    break;
                default:
                {
                    byte[] text = Encoding.Latin1.GetBytes(Convert.ToString(value, invariant) ?? string.Empty);
                    if (text.Length > size - 1)
                    {
                        throw new ArgumentException($"The string is {text.Length} characters long, but the field holds at most {size - 1}.");
                    }

                    target.Clear();
                    text.CopyTo(target);
                    break;
                }
            }
        }

        private static void WriteInt16(Span<byte> target, short value, bool littleEndian)
        {
            if (littleEndian)
            {
                BinaryPrimitives.WriteInt16LittleEndian(target, value);
            }
            else
            {
                BinaryPrimitives.WriteInt16BigEndian(target, value);
            }
        }

        private static void WriteInt32(Span<byte> target, int value, bool littleEndian)
        {
            if (littleEndian)
            {
                BinaryPrimitives.WriteInt32LittleEndian(target, value);
            }
            else
            {
                BinaryPrimitives.WriteInt32BigEndian(target, value);
            }
        }

        private static void WriteInt64(Span<byte> target, long value, bool littleEndian)
        {
            if (littleEndian)
            {
                BinaryPrimitives.WriteInt64LittleEndian(target, value);
            }
            else
            {
                BinaryPrimitives.WriteInt64BigEndian(target, value);
            }
        }

        private static bool ToBoolean(object value)
        {
            if (value is JValue json)
            {
                value = json.Value;
            }

            return value is string text ? bool.Parse(text.Trim()) : Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }

        private static List<object> ElementsOf(object value, string message)
        {
            if (value is string text && text.TrimStart().StartsWith('['))
            {
                try
                {
                    value = JArray.Parse(text);
                }
                catch (JsonException ex)
                {
                    throw new ArgumentException($"{message} {ex.Message}", ex);
                }
            }

            if ((value is string) || (value is byte[]) || !(value is IEnumerable items) || (value is IDictionary) || (value is JObject)
                || (value is IDictionary<string, object>))
            {
                throw new ArgumentException(message);
            }

            List<object> elements = new();
            foreach (object item in items)
            {
                elements.Add((item is JValue json) ? json.Value : item);
            }

            return elements;
        }

        /// <summary>The members of a structure value by field name, compared without regard to case.</summary>
        private static Dictionary<string, object> MembersOf(ModbusStructureDefinition definition, object value, string path)
        {
            IEnumerable<KeyValuePair<string, object>> members = value switch
            {
                IDictionary<string, object> dictionary => dictionary,
                JObject json => json.Properties().Select(p => new KeyValuePair<string, object>(p.Name, p.Value)),
                string text when text.TrimStart().StartsWith('{') => ParseObject(text, path).Properties().Select(p => new KeyValuePair<string, object>(p.Name, p.Value)),
                IDictionary map => map.Keys.Cast<object>().Select(k => new KeyValuePair<string, object>(Convert.ToString(k, CultureInfo.InvariantCulture), map[k])),
                ExtensionObject extension => ReadBody(definition, BodyOf(extension, path), path),
                byte[] body => ReadBody(definition, body, path),
                _ => throw new ArgumentException($"{path}: expected a {definition.TypeName} structure, an object with one member per field.")
            };

            Dictionary<string, object> result = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> member in members)
            {
                object memberValue = (member.Value is JValue json) ? json.Value : member.Value;
                if (!result.TryAdd(member.Key, memberValue))
                {
                    throw new ArgumentException($"{path}: the field {member.Key} is given more than once.");
                }
            }

            return result;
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

        private static byte[] BodyOf(ExtensionObject extension, string path)
        {
            if (extension.TryGetAsBinary(out ByteString binary))
            {
                return binary.IsNull ? [] : binary.ToArray();
            }

            // values that pass the WoT Connectivity registry carry a decoded structure with the same binary layout
            if (extension.TryGetValue(out IEncodeable encodeable))
            {
                using BinaryEncoder encoder = new(ServiceMessageContext.Create(Program.Telemetry));
                encodeable.Encode(encoder);
                return encoder.CloseAndReturnBuffer();
            }

            throw new ArgumentException($"{path}: the structure value is neither binary encoded nor a decoded structure.");
        }

        /// <summary>
        /// Reads the OPC UA binary body of a structure (OPC 10000-6, 5.2) into one member per field: the fields in
        /// declaration order, an array as an Int32 length and its elements, a nested structure inline. The elementary
        /// types follow the DataTypes registered for the fields (see <see cref="ModbusStructureTypes"/>). A null
        /// string leaves its field unchanged.
        /// </summary>
        public static Dictionary<string, object> ReadBody(ModbusStructureDefinition definition, byte[] body, string path)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(body);

            int position = 0;
            Dictionary<string, object> values = ReadBodyFields(definition, body, ref position, path);
            if (position != body.Length)
            {
                throw new ArgumentException($"{path}: the encoded structure has {body.Length - position} bytes more than the fields of {definition.TypeName}.");
            }

            return values;
        }

        private static Dictionary<string, object> ReadBodyFields(ModbusStructureDefinition definition, byte[] body, ref int position, string path)
        {
            Dictionary<string, object> values = new(StringComparer.Ordinal);
            foreach (ModbusFieldDefinition field in definition.Fields)
            {
                string fieldPath = path + "." + field.Name;
                if (!field.ElementCount.HasValue)
                {
                    values[field.Name] = ReadBodyElement(field, body, ref position, fieldPath);
                    continue;
                }

                int length = BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, fieldPath));
                if (length != field.ElementCount.Value)
                {
                    throw new ArgumentException($"{fieldPath}: expected {field.ElementCount.Value} values, not {Math.Max(length, 0)}; the array is only written as a whole.");
                }

                object[] elements = new object[length];
                for (int i = 0; i < length; i++)
                {
                    elements[i] = ReadBodyElement(field, body, ref position, fieldPath);
                }

                values[field.Name] = elements;
            }

            return values;
        }

        private static object ReadBodyElement(ModbusFieldDefinition field, byte[] body, ref int position, string path)
        {
            if (field.StructureDefinition != null)
            {
                return ReadBodyFields(field.StructureDefinition, body, ref position, path);
            }

            switch (field.DataType.Value)
            {
                case ModbusFieldType.Boolean: return Take(body, ref position, 1, path)[0] != 0;
                case ModbusFieldType.SByte: return (sbyte)Take(body, ref position, 1, path)[0];
                case ModbusFieldType.Byte: return Take(body, ref position, 1, path)[0];
                case ModbusFieldType.Int16: return BinaryPrimitives.ReadInt16LittleEndian(Take(body, ref position, 2, path));
                case ModbusFieldType.UInt16: return BinaryPrimitives.ReadUInt16LittleEndian(Take(body, ref position, 2, path));
                case ModbusFieldType.Int32: return BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, path));
                case ModbusFieldType.UInt32: return BinaryPrimitives.ReadUInt32LittleEndian(Take(body, ref position, 4, path));
                case ModbusFieldType.Int64: return BinaryPrimitives.ReadInt64LittleEndian(Take(body, ref position, 8, path));
                case ModbusFieldType.UInt64: return BinaryPrimitives.ReadUInt64LittleEndian(Take(body, ref position, 8, path));
                case ModbusFieldType.Float: return BinaryPrimitives.ReadSingleLittleEndian(Take(body, ref position, 4, path));
                case ModbusFieldType.Double: return BinaryPrimitives.ReadDoubleLittleEndian(Take(body, ref position, 8, path));
                default:
                    int length = BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, path));
                    return (length < 0) ? null : Encoding.UTF8.GetString(Take(body, ref position, length, path));
            }
        }

        private static ReadOnlySpan<byte> Take(byte[] body, ref int position, int count, string path)
        {
            if ((count < 0) || (position + count > body.Length))
            {
                throw new ArgumentException($"{path}: the encoded structure ends before its fields do.");
            }

            ReadOnlySpan<byte> span = body.AsSpan(position, count);
            position += count;
            return span;
        }
    }
}
