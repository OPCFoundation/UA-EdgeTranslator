namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text.RegularExpressions;

    /// <summary>
    /// The value of <c>modv:structureDefinition</c>: the memory layout of a PLC structure that is mapped onto
    /// consecutive Modbus registers. A form with a structure definition transfers the whole structure,
    /// <c>modv:byteSize</c> bytes (rounded up to whole registers), with one request; its value is a JSON object
    /// with one member per field. The register byte and word order of the form decides how the memory bytes of
    /// the structure are laid out in the registers.
    /// </summary>
    public sealed class ModbusStructureDefinition
    {
        /// <summary>The deepest nesting of structure definitions the binding allows.</summary>
        public const int MaxDepth = 32;

        /// <summary>The name of the structure type, such as <c>ST_Motor</c>.</summary>
        [JsonProperty("modv:typeName", NullValueHandling = NullValueHandling.Ignore)]
        public string TypeName { get; set; }

        /// <summary>The size of one value of the structure in bytes, including padding; the stride of an array of it.</summary>
        [JsonProperty("modv:byteSize", NullValueHandling = NullValueHandling.Ignore)]
        public long? ByteSize { get; set; }

        /// <summary>The fields of the structure, in declaration order.</summary>
        [JsonProperty("modv:fields", NullValueHandling = NullValueHandling.Ignore)]
        public List<ModbusFieldDefinition> Fields { get; set; }

        /// <summary>Checks the definition against the rules of the binding; returns null when it is valid, otherwise the reason.</summary>
        public string Validate()
        {
            return Validate(1);
        }

        internal string Validate(int depth)
        {
            if (depth > MaxDepth)
            {
                return $"Structure definitions must not be nested more than {MaxDepth} levels deep.";
            }

            if (string.IsNullOrWhiteSpace(TypeName))
            {
                return "modv:typeName of a structure definition is required.";
            }

            if (!ModbusFieldDefinition.IsIdentifier(TypeName))
            {
                return $"modv:typeName {TypeName} is not an IEC 61131-3 identifier.";
            }

            if (!ByteSize.HasValue)
            {
                return $"modv:byteSize of {TypeName} is required.";
            }

            if ((ByteSize.Value < 1) || (ByteSize.Value > ModbusStructureLimits.MaxBytes))
            {
                return $"modv:byteSize of {TypeName} must be a positive integer of at most {ModbusStructureLimits.MaxBytes}.";
            }

            if ((Fields == null) || (Fields.Count == 0))
            {
                return $"modv:fields of {TypeName} must list at least one field.";
            }

            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<ModbusFieldDefinition> byOffset = new List<ModbusFieldDefinition>(Fields.Count);
            foreach (ModbusFieldDefinition field in Fields)
            {
                if (field == null)
                {
                    return $"Every field of {TypeName} must be an object.";
                }

                string problem = field.Validate(depth);
                if (problem != null)
                {
                    return $"Field {field.Name ?? "(unnamed)"} of {TypeName}: {problem}";
                }

                if (!names.Add(field.Name))
                {
                    return $"{TypeName} has more than one field named {field.Name}; field names are compared without regard to case.";
                }

                long end = field.ByteOffset.Value + field.TotalSize;
                if (end > ByteSize.Value)
                {
                    return $"Field {field.Name} of {TypeName} ends at byte {end}, beyond modv:byteSize {ByteSize.Value}.";
                }

                byOffset.Add(field);
            }

            byOffset.Sort((a, b) => a.ByteOffset.Value.CompareTo(b.ByteOffset.Value));
            for (int i = 1; i < byOffset.Count; i++)
            {
                ModbusFieldDefinition previous = byOffset[i - 1];
                if (byOffset[i].ByteOffset.Value < previous.ByteOffset.Value + previous.TotalSize)
                {
                    return $"Fields {previous.Name} and {byOffset[i].Name} of {TypeName} overlap; the binding does not describe unions.";
                }
            }

            return null;
        }

        /// <summary>
        /// True when <paramref name="other"/> describes the same layout: the same type name and size and the same
        /// fields with the same names, types, offsets, lengths and element counts. Descriptions are not compared.
        /// </summary>
        public bool SameLayout(ModbusStructureDefinition other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if ((other == null) || !string.Equals(TypeName, other.TypeName, StringComparison.Ordinal) || (ByteSize != other.ByteSize)
                || (Fields == null) || (other.Fields == null) || (Fields.Count != other.Fields.Count))
            {
                return false;
            }

            for (int i = 0; i < Fields.Count; i++)
            {
                if (!Fields[i].SameLayout(other.Fields[i]))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>This definition and every structure definition nested in it, nested ones first.</summary>
        public IEnumerable<ModbusStructureDefinition> SelfAndNested()
        {
            List<ModbusStructureDefinition> result = new List<ModbusStructureDefinition>();
            Collect(this, result, 1);
            return result;
        }

        private static void Collect(ModbusStructureDefinition definition, List<ModbusStructureDefinition> result, int depth)
        {
            if ((definition == null) || (depth > MaxDepth))
            {
                return;
            }

            if (definition.Fields != null)
            {
                foreach (ModbusFieldDefinition field in definition.Fields)
                {
                    Collect(field?.StructureDefinition, result, depth + 1);
                }
            }

            result.Add(definition);
        }
    }

    /// <summary>
    /// A field of a <see cref="ModbusStructureDefinition"/>: an elementary type, a one-dimensional array of one,
    /// or a nested structure or array of structures, at a byte offset relative to its enclosing structure.
    /// </summary>
    public sealed class ModbusFieldDefinition
    {
        private static readonly Regex s_identifier = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        /// <summary>The name of the field as declared in the structure; the member name of the field in the value.</summary>
        [JsonProperty("modv:name", NullValueHandling = NullValueHandling.Ignore)]
        public string Name { get; set; }

        /// <summary>The type of an elementary field, such as <c>xsd:float</c>; see <see cref="ModbusFieldTypes"/>.</summary>
        [JsonProperty("modv:type", NullValueHandling = NullValueHandling.Ignore)]
        public string Type { get; set; }

        /// <summary>The layout of a field that is itself a structure.</summary>
        [JsonProperty("modv:structureDefinition", NullValueHandling = NullValueHandling.Ignore)]
        public ModbusStructureDefinition StructureDefinition { get; set; }

        /// <summary>The offset of the field from the start of the enclosing structure, in bytes.</summary>
        [JsonProperty("modv:byteOffset", NullValueHandling = NullValueHandling.Ignore)]
        public long? ByteOffset { get; set; }

        /// <summary>The number of bytes an <c>xsd:string</c> field occupies, including its terminating NUL.</summary>
        [JsonProperty("modv:length", NullValueHandling = NullValueHandling.Ignore)]
        public long? Length { get; set; }

        /// <summary>The number of elements of a field that is a one-dimensional array.</summary>
        [JsonProperty("modv:elementCount", NullValueHandling = NullValueHandling.Ignore)]
        public long? ElementCount { get; set; }

        /// <summary>A human-readable description of the field, such as the comment of its declaration.</summary>
        [JsonProperty("description", NullValueHandling = NullValueHandling.Ignore)]
        public string Description { get; set; }

        /// <summary>The parsed <see cref="Type"/>, or null when it names no supported type.</summary>
        [JsonIgnore]
        public ModbusFieldType? DataType => ModbusFieldTypes.TryParse(Type, out ModbusFieldType type) ? (ModbusFieldType?)type : null;

        /// <summary>The size of one element of the field in bytes.</summary>
        [JsonIgnore]
        public long ElementSize => StructureDefinition != null
            ? StructureDefinition.ByteSize ?? 0
            : DataType == ModbusFieldType.String ? Length ?? 0
            : DataType.HasValue ? ModbusFieldTypes.ByteSize(DataType.Value) : 0;

        /// <summary>The number of bytes the field occupies: the element size times the element count.</summary>
        [JsonIgnore]
        public long TotalSize => ElementSize * (ElementCount ?? 1);

        internal static bool IsIdentifier(string name)
        {
            return (name != null) && s_identifier.IsMatch(name);
        }

        internal string Validate(int depth)
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return "modv:name is required.";
            }

            if (!IsIdentifier(Name))
            {
                return $"modv:name {Name} is not an IEC 61131-3 identifier.";
            }

            if ((Type == null) == (StructureDefinition == null))
            {
                return "Exactly one of modv:type and modv:structureDefinition is required.";
            }

            if (!ByteOffset.HasValue)
            {
                return "modv:byteOffset is required.";
            }

            if ((ByteOffset.Value < 0) || (ByteOffset.Value > ModbusStructureLimits.MaxBytes))
            {
                return "modv:byteOffset must be a non-negative integer.";
            }

            if (StructureDefinition != null)
            {
                string problem = StructureDefinition.Validate(depth + 1);
                if (problem != null)
                {
                    return problem;
                }

                if (Length.HasValue)
                {
                    return "modv:length applies only to xsd:string.";
                }
            }
            else
            {
                if (!DataType.HasValue)
                {
                    return $"The field type {Type} is not supported. Expected one of: {ModbusFieldTypes.Supported}.";
                }

                if (DataType == ModbusFieldType.String)
                {
                    if (!Length.HasValue)
                    {
                        return "modv:length is required for xsd:string.";
                    }

                    if ((Length.Value < 1) || (Length.Value > ModbusStructureLimits.MaxBytes))
                    {
                        return "modv:length must be a positive integer.";
                    }
                }
                else if (Length.HasValue)
                {
                    return "modv:length applies only to xsd:string.";
                }
            }

            if (ElementCount.HasValue && ((ElementCount.Value < 1) || (ElementCount.Value > ModbusStructureLimits.MaxBytes)))
            {
                return "modv:elementCount must be a positive integer.";
            }

            if (TotalSize > ModbusStructureLimits.MaxBytes)
            {
                return $"The field is larger than the {ModbusStructureLimits.MaxBytes} bytes Modbus registers can address.";
            }

            return null;
        }

        internal bool SameLayout(ModbusFieldDefinition other)
        {
            if ((other == null) || !string.Equals(Name, other.Name, StringComparison.Ordinal) || (ByteOffset != other.ByteOffset)
                || (ElementCount != other.ElementCount))
            {
                return false;
            }

            if (StructureDefinition != null)
            {
                return StructureDefinition.SameLayout(other.StructureDefinition);
            }

            return (other.StructureDefinition == null) && (DataType == other.DataType) && (ElementSize == other.ElementSize);
        }

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} @{1}", Name, ByteOffset);
        }
    }

    /// <summary>The elementary types of a field of a <see cref="ModbusStructureDefinition"/>.</summary>
    public enum ModbusFieldType
    {
        Boolean,
        SByte,
        Byte,
        Int16,
        UInt16,
        Int32,
        UInt32,
        Int64,
        UInt64,
        Float,
        Double,
        String
    }

    /// <summary>
    /// The XML Schema names of <see cref="ModbusFieldType"/>. Inside a structure each type has its natural width,
    /// so <c>xsd:byte</c> is a signed 8-bit field and <c>xsd:boolean</c> one byte that is true when not zero.
    /// </summary>
    public static class ModbusFieldTypes
    {
        /// <summary>The supported names, for messages.</summary>
        public const string Supported = "xsd:boolean, xsd:byte, xsd:unsignedByte, xsd:short, xsd:unsignedShort, xsd:int, xsd:integer, xsd:unsignedInt, xsd:long, xsd:unsignedLong, xsd:float, xsd:double, xsd:string";

        private static readonly Dictionary<string, ModbusFieldType> s_names = new Dictionary<string, ModbusFieldType>(StringComparer.Ordinal)
        {
            ["boolean"] = ModbusFieldType.Boolean,
            ["byte"] = ModbusFieldType.SByte,
            ["unsignedByte"] = ModbusFieldType.Byte,
            ["short"] = ModbusFieldType.Int16,
            ["unsignedShort"] = ModbusFieldType.UInt16,
            ["int"] = ModbusFieldType.Int32,
            ["integer"] = ModbusFieldType.Int32,
            ["unsignedInt"] = ModbusFieldType.UInt32,
            ["long"] = ModbusFieldType.Int64,
            ["unsignedLong"] = ModbusFieldType.UInt64,
            ["float"] = ModbusFieldType.Float,
            ["double"] = ModbusFieldType.Double,
            ["string"] = ModbusFieldType.String
        };

        /// <summary>Parses <c>xsd:float</c> and the other names of <see cref="Supported"/>; the <c>xsd:</c> prefix is optional.</summary>
        public static bool TryParse(string name, out ModbusFieldType type)
        {
            type = default;
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            string local = name.Trim();
            if (local.StartsWith("xsd:", StringComparison.Ordinal))
            {
                local = local.Substring(4);
            }

            return s_names.TryGetValue(local, out type);
        }

        /// <summary>The number of bytes a value of <paramref name="type"/> occupies; 0 for strings, whose size is their length.</summary>
        public static int ByteSize(ModbusFieldType type)
        {
            switch (type)
            {
                case ModbusFieldType.Boolean:
                case ModbusFieldType.SByte:
                case ModbusFieldType.Byte:
                    return 1;
                case ModbusFieldType.Int16:
                case ModbusFieldType.UInt16:
                    return 2;
                case ModbusFieldType.Int32:
                case ModbusFieldType.UInt32:
                case ModbusFieldType.Float:
                    return 4;
                case ModbusFieldType.Int64:
                case ModbusFieldType.UInt64:
                case ModbusFieldType.Double:
                    return 8;
                default:
                    return 0;
            }
        }
    }

    /// <summary>The size limits of composite Modbus values.</summary>
    public static class ModbusStructureLimits
    {
        /// <summary>The most bytes a composite value can span: the whole 16-bit register address space.</summary>
        public const int MaxBytes = 0x10000 * 2;
    }
}
