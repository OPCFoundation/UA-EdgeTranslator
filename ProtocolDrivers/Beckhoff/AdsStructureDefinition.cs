namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text.RegularExpressions;

    /// <summary>
    /// The value of <c>adsv:structureDefinition</c>: the memory layout of a TwinCAT structure (DUT) as the
    /// device holds it. A form with a structure definition transfers the whole structure, <c>adsv:byteSize</c>
    /// bytes, with one request; its value is a JSON object with one member per field.
    /// </summary>
    public sealed class AdsStructureDefinition
    {
        /// <summary>The deepest nesting of structure definitions the binding allows.</summary>
        public const int MaxDepth = 32;

        /// <summary>The name of the structure type, such as <c>ST_Motor</c>.</summary>
        [JsonProperty("adsv:typeName", NullValueHandling = NullValueHandling.Ignore)]
        public string TypeName { get; set; }

        /// <summary>The size of one value of the structure in bytes, including padding; the stride of an array of it.</summary>
        [JsonProperty("adsv:byteSize", NullValueHandling = NullValueHandling.Ignore)]
        public long? ByteSize { get; set; }

        /// <summary>The fields of the structure, in declaration order.</summary>
        [JsonProperty("adsv:fields", NullValueHandling = NullValueHandling.Ignore)]
        public List<AdsFieldDefinition> Fields { get; set; }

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
                return "adsv:typeName of a structure definition is required.";
            }

            if (!ByteSize.HasValue)
            {
                return $"adsv:byteSize of {TypeName} is required.";
            }

            if ((ByteSize.Value < 1) || (ByteSize.Value > int.MaxValue))
            {
                return $"adsv:byteSize of {TypeName} must be a positive integer.";
            }

            if ((Fields == null) || (Fields.Count == 0))
            {
                return $"adsv:fields of {TypeName} must list at least one field.";
            }

            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<AdsFieldDefinition> byOffset = new List<AdsFieldDefinition>(Fields.Count);
            foreach (AdsFieldDefinition field in Fields)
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
                    return $"Field {field.Name} of {TypeName} ends at byte {end}, beyond adsv:byteSize {ByteSize.Value}.";
                }

                byOffset.Add(field);
            }

            byOffset.Sort((a, b) => a.ByteOffset.Value.CompareTo(b.ByteOffset.Value));
            for (int i = 1; i < byOffset.Count; i++)
            {
                AdsFieldDefinition previous = byOffset[i - 1];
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
        public bool SameLayout(AdsStructureDefinition other)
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
        public IEnumerable<AdsStructureDefinition> SelfAndNested()
        {
            List<AdsStructureDefinition> result = new List<AdsStructureDefinition>();
            Collect(this, result, 1);
            return result;
        }

        private static void Collect(AdsStructureDefinition definition, List<AdsStructureDefinition> result, int depth)
        {
            if ((definition == null) || (depth > MaxDepth))
            {
                return;
            }

            if (definition.Fields != null)
            {
                foreach (AdsFieldDefinition field in definition.Fields)
                {
                    Collect(field?.StructureDefinition, result, depth + 1);
                }
            }

            result.Add(definition);
        }
    }

    /// <summary>
    /// A field of an <see cref="AdsStructureDefinition"/>: an elementary ADS type, a one-dimensional array of
    /// one, or a nested structure or array of structures, at a byte offset relative to its enclosing structure.
    /// </summary>
    public sealed class AdsFieldDefinition
    {
        private static readonly Regex s_identifier = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        /// <summary>The name of the field as declared in the structure; the member name of the field in the value.</summary>
        [JsonProperty("adsv:name", NullValueHandling = NullValueHandling.Ignore)]
        public string Name { get; set; }

        /// <summary>The ADS data type of an elementary field, such as <c>adsv:REAL</c>.</summary>
        [JsonProperty("adsv:type", NullValueHandling = NullValueHandling.Ignore)]
        public string Type { get; set; }

        /// <summary>The layout of a field that is itself a structure.</summary>
        [JsonProperty("adsv:structureDefinition", NullValueHandling = NullValueHandling.Ignore)]
        public AdsStructureDefinition StructureDefinition { get; set; }

        /// <summary>The offset of the field from the start of the enclosing structure, in bytes.</summary>
        [JsonProperty("adsv:byteOffset", NullValueHandling = NullValueHandling.Ignore)]
        public long? ByteOffset { get; set; }

        /// <summary>The declared maximum number of characters of a STRING or WSTRING field.</summary>
        [JsonProperty("adsv:length", NullValueHandling = NullValueHandling.Ignore)]
        public long? Length { get; set; }

        /// <summary>The number of elements of a field that is a one-dimensional array.</summary>
        [JsonProperty("adsv:elementCount", NullValueHandling = NullValueHandling.Ignore)]
        public long? ElementCount { get; set; }

        /// <summary>A human-readable description of the field, such as the comment of its declaration.</summary>
        [JsonProperty("description", NullValueHandling = NullValueHandling.Ignore)]
        public string Description { get; set; }

        /// <summary>The parsed <see cref="Type"/>, or null when it names no supported type.</summary>
        [JsonIgnore]
        public AdsDataType? DataType => AdsDataTypes.TryParse(Type, out AdsDataType type) ? type : (AdsDataType?)null;

        /// <summary>The declared length of a string field.</summary>
        [JsonIgnore]
        public int StringLength => Length.HasValue && Length.Value > 0 && Length.Value <= int.MaxValue ? (int)Length.Value : AdsForm.DefaultStringLength;

        /// <summary>The size of one element of the field in bytes.</summary>
        [JsonIgnore]
        public long ElementSize => StructureDefinition != null
            ? StructureDefinition.ByteSize ?? 0
            : DataType.HasValue ? AdsDataTypes.ByteSize(DataType.Value, StringLength) : 0;

        /// <summary>The number of bytes the field occupies: the element size times the element count.</summary>
        [JsonIgnore]
        public long TotalSize => ElementSize * (ElementCount ?? 1);

        internal string Validate(int depth)
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return "adsv:name is required.";
            }

            if (!s_identifier.IsMatch(Name))
            {
                return $"adsv:name {Name} is not an IEC 61131-3 identifier.";
            }

            if ((Type == null) == (StructureDefinition == null))
            {
                return "Exactly one of adsv:type and adsv:structureDefinition is required.";
            }

            if (!ByteOffset.HasValue)
            {
                return "adsv:byteOffset is required.";
            }

            if ((ByteOffset.Value < 0) || (ByteOffset.Value > int.MaxValue))
            {
                return "adsv:byteOffset must be a non-negative integer.";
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
                    return "adsv:length applies only to adsv:STRING and adsv:WSTRING.";
                }
            }
            else
            {
                if (!DataType.HasValue)
                {
                    return $"The ADS type {Type} is not supported.";
                }

                if (Length.HasValue)
                {
                    if ((Length.Value < 1) || (Length.Value > int.MaxValue / 2 - 1))
                    {
                        return "adsv:length must be a positive integer.";
                    }

                    if (!AdsDataTypes.IsString(DataType.Value))
                    {
                        return "adsv:length applies only to adsv:STRING and adsv:WSTRING.";
                    }
                }
            }

            if (ElementCount.HasValue)
            {
                if (ElementCount.Value < 1)
                {
                    return "adsv:elementCount must be a positive integer.";
                }

                if (DataType.HasValue && AdsDataTypes.IsString(DataType.Value))
                {
                    return "adsv:STRING and adsv:WSTRING must not be used with adsv:elementCount.";
                }
            }

            if (TotalSize > int.MaxValue)
            {
                return "The field is too large for one ADS request.";
            }

            return null;
        }

        internal bool SameLayout(AdsFieldDefinition other)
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
}
