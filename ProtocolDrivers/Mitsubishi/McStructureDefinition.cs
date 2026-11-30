namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text.RegularExpressions;

    /// <summary>
    /// The value of <c>mcpv:structureDefinition</c>: the layout of a GX Works3 structure in the device memory, in words
    /// of 16 bits. A form with a structure definition transfers the whole structure, <c>mcpv:wordSize</c> words, with
    /// one Batch Read or Batch Write request in word units; its value is a JSON object with one member per field.
    /// </summary>
    public sealed class McStructureDefinition
    {
        /// <summary>The deepest nesting of structure definitions the binding allows.</summary>
        public const int MaxDepth = 32;

        /// <summary>The name of the structure type, such as <c>stMotor</c>.</summary>
        [JsonProperty("mcpv:typeName", NullValueHandling = NullValueHandling.Ignore)]
        public string TypeName { get; set; }

        /// <summary>The size of one value of the structure in words, including unused words; the stride of an array of it.</summary>
        [JsonProperty("mcpv:wordSize", NullValueHandling = NullValueHandling.Ignore)]
        public long? WordSize { get; set; }

        /// <summary>The fields of the structure, in declaration order.</summary>
        [JsonProperty("mcpv:fields", NullValueHandling = NullValueHandling.Ignore)]
        public List<McFieldDefinition> Fields { get; set; }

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
                return "mcpv:typeName of a structure definition is required.";
            }

            if (!WordSize.HasValue)
            {
                return $"mcpv:wordSize of {TypeName} is required.";
            }

            if ((WordSize.Value < 1) || (WordSize.Value > McForm.MaxWords))
            {
                return $"mcpv:wordSize of {TypeName} must be a positive integer of at most {McForm.MaxWords}, the most words a single request transfers.";
            }

            if ((Fields == null) || (Fields.Count == 0))
            {
                return $"mcpv:fields of {TypeName} must list at least one field.";
            }

            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<McFieldDefinition> byOffset = new List<McFieldDefinition>(Fields.Count);
            foreach (McFieldDefinition field in Fields)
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

                if (field.EndBit > WordSize.Value * 16)
                {
                    return string.Format(
                        CultureInfo.InvariantCulture,
                        "Field {0} of {1} ends at word {2}, beyond mcpv:wordSize {3}.",
                        field.Name,
                        TypeName,
                        (field.EndBit + 15) / 16,
                        WordSize.Value);
                }

                byOffset.Add(field);
            }

            byOffset.Sort((a, b) => a.StartBit.CompareTo(b.StartBit));
            for (int i = 1; i < byOffset.Count; i++)
            {
                McFieldDefinition previous = byOffset[i - 1];
                if (byOffset[i].StartBit < previous.EndBit)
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
        public bool SameLayout(McStructureDefinition other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if ((other == null) || !string.Equals(TypeName, other.TypeName, StringComparison.Ordinal) || (WordSize != other.WordSize)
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
        public IEnumerable<McStructureDefinition> SelfAndNested()
        {
            List<McStructureDefinition> result = new List<McStructureDefinition>();
            Collect(this, result, 1);
            return result;
        }

        private static void Collect(McStructureDefinition definition, List<McStructureDefinition> result, int depth)
        {
            if ((definition == null) || (depth > MaxDepth))
            {
                return;
            }

            if (definition.Fields != null)
            {
                foreach (McFieldDefinition field in definition.Fields)
                {
                    Collect(field?.StructureDefinition, result, depth + 1);
                }
            }

            result.Add(definition);
        }
    }

    /// <summary>
    /// A field of an <see cref="McStructureDefinition"/>: an elementary type, a one-dimensional array of one, or a
    /// nested structure or array of structures, at a word offset relative to its enclosing structure. A
    /// <c>mcpv:BOOL</c> field occupies one bit, at <c>mcpv:bitOffset</c> of its word; the elements of a
    /// <c>mcpv:BOOL</c> array occupy consecutive bits, continuing with bit 0 of the next word after bit 15.
    /// </summary>
    public sealed class McFieldDefinition
    {
        private static readonly Regex s_identifier = new Regex(@"^[\p{L}_][\p{L}\p{Nd}_]*$", RegexOptions.CultureInvariant);

        /// <summary>The name of the field as declared in the structure; the member name of the field in the value.</summary>
        [JsonProperty("mcpv:name", NullValueHandling = NullValueHandling.Ignore)]
        public string Name { get; set; }

        /// <summary>The data type of an elementary field, such as <c>mcpv:REAL</c>.</summary>
        [JsonProperty("mcpv:type", NullValueHandling = NullValueHandling.Ignore)]
        public string Type { get; set; }

        /// <summary>The layout of a field that is itself a structure.</summary>
        [JsonProperty("mcpv:structureDefinition", NullValueHandling = NullValueHandling.Ignore)]
        public McStructureDefinition StructureDefinition { get; set; }

        /// <summary>The offset of the field from the start of the enclosing structure, in words.</summary>
        [JsonProperty("mcpv:wordOffset", NullValueHandling = NullValueHandling.Ignore)]
        public long? WordOffset { get; set; }

        /// <summary>The bit of the word at <see cref="WordOffset"/> that holds a <c>mcpv:BOOL</c> field, 0 to 15.</summary>
        [JsonProperty("mcpv:bitOffset", NullValueHandling = NullValueHandling.Ignore)]
        public long? BitOffset { get; set; }

        /// <summary>The declared length in characters of a STRING or WSTRING field.</summary>
        [JsonProperty("mcpv:length", NullValueHandling = NullValueHandling.Ignore)]
        public long? Length { get; set; }

        /// <summary>The number of elements of a field that is a one-dimensional array.</summary>
        [JsonProperty("mcpv:elementCount", NullValueHandling = NullValueHandling.Ignore)]
        public long? ElementCount { get; set; }

        /// <summary>A human-readable description of the field, such as the comment of its declaration.</summary>
        [JsonProperty("description", NullValueHandling = NullValueHandling.Ignore)]
        public string Description { get; set; }

        /// <summary>The parsed <see cref="Type"/>, or null when it names no supported type.</summary>
        [JsonIgnore]
        public McDataType? DataType => McDataTypes.TryParse(Type, out McDataType type) ? type : (McDataType?)null;

        /// <summary>True for a <c>mcpv:BOOL</c> field, which occupies bits instead of words.</summary>
        [JsonIgnore]
        public bool IsBit => (StructureDefinition == null) && (DataType == McDataType.BOOL);

        /// <summary>The declared length of a string field, or zero.</summary>
        [JsonIgnore]
        public int StringLength => Length.HasValue && Length.Value > 0 && Length.Value <= int.MaxValue ? (int)Length.Value : 0;

        /// <summary>The number of words one element of the field occupies; zero for a <c>mcpv:BOOL</c>.</summary>
        [JsonIgnore]
        public long ElementWords => StructureDefinition != null
            ? StructureDefinition.WordSize ?? 0
            : DataType.HasValue ? McDataTypes.WordCount(DataType.Value, StringLength) : 0;

        /// <summary>The number of elements, one for a single value.</summary>
        [JsonIgnore]
        public long Count => ElementCount ?? 1;

        /// <summary>The first bit the field occupies, counted from bit 0 of the first word of the structure.</summary>
        [JsonIgnore]
        public long StartBit => ((WordOffset ?? 0) * 16) + (IsBit ? BitOffset ?? 0 : 0);

        /// <summary>The bit after the last bit the field occupies.</summary>
        [JsonIgnore]
        public long EndBit => StartBit + (IsBit ? Count : ElementWords * Count * 16);

        internal string Validate(int depth)
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return "mcpv:name is required.";
            }

            if (!s_identifier.IsMatch(Name))
            {
                return $"mcpv:name {Name} is not a label name: letters, digits and underscores, not starting with a digit.";
            }

            if ((Type == null) == (StructureDefinition == null))
            {
                return "Exactly one of mcpv:type and mcpv:structureDefinition is required.";
            }

            if (!WordOffset.HasValue)
            {
                return "mcpv:wordOffset is required.";
            }

            if ((WordOffset.Value < 0) || (WordOffset.Value >= McForm.MaxWords))
            {
                return $"mcpv:wordOffset must be a non-negative integer below {McForm.MaxWords}.";
            }

            if (ElementCount.HasValue && ((ElementCount.Value < 1) || (ElementCount.Value > McForm.MaxBits)))
            {
                return $"mcpv:elementCount must be a positive integer of at most {McForm.MaxBits}.";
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
                    return "mcpv:length applies only to mcpv:STRING and mcpv:WSTRING.";
                }

                if (BitOffset.HasValue)
                {
                    return "mcpv:bitOffset applies only to mcpv:BOOL.";
                }

                return null;
            }

            if (!DataType.HasValue)
            {
                return $"The MC protocol type {Type} is not supported.";
            }

            McDataType type = DataType.Value;
            if (McDataTypes.IsString(type))
            {
                if (!Length.HasValue)
                {
                    return $"mcpv:length is required for a {Type} field.";
                }

                if ((Length.Value < 1) || (Length.Value > McForm.MaxWords * 2))
                {
                    return "mcpv:length must be a positive integer.";
                }
            }
            else if (Length.HasValue)
            {
                return "mcpv:length applies only to mcpv:STRING and mcpv:WSTRING.";
            }

            if (BitOffset.HasValue)
            {
                if (type != McDataType.BOOL)
                {
                    return "mcpv:bitOffset applies only to mcpv:BOOL.";
                }

                if ((BitOffset.Value < 0) || (BitOffset.Value > 15))
                {
                    return "mcpv:bitOffset must be an integer from 0 to 15.";
                }
            }

            return null;
        }

        internal bool SameLayout(McFieldDefinition other)
        {
            if ((other == null) || !string.Equals(Name, other.Name, StringComparison.Ordinal) || (WordOffset != other.WordOffset)
                || ((BitOffset ?? 0) != (other.BitOffset ?? 0)) || (ElementCount != other.ElementCount))
            {
                return false;
            }

            if (StructureDefinition != null)
            {
                return StructureDefinition.SameLayout(other.StructureDefinition);
            }

            return (other.StructureDefinition == null) && (DataType == other.DataType) && (StringLength == other.StringLength);
        }

        public override string ToString()
        {
            return IsBit
                ? string.Format(CultureInfo.InvariantCulture, "{0} @{1}.{2}", Name, WordOffset, BitOffset ?? 0)
                : string.Format(CultureInfo.InvariantCulture, "{0} @{1}", Name, WordOffset);
        }
    }
}
