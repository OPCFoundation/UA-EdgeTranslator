namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.Text.RegularExpressions;

    /// <summary>
    /// The value of <c>uav:structureDefinition</c> in the form of an OPC UA property: the layout of the structure
    /// DataType of the remote variable, as its <c>DataTypeDefinition</c> describes it. A form with a structure
    /// definition reads and writes the whole structure; its value is a JSON object with one member per field, or
    /// an array of such objects for a variable that is an array of structures. The translator exposes the value
    /// as a variable of the structure DataType <c>{typeName}Type</c> it registers in the namespace of the asset.
    /// </summary>
    public sealed class UAStructureDefinition
    {
        /// <summary>The deepest nesting of structure definitions the driver allows.</summary>
        public const int MaxDepth = 16;

        private static readonly Regex s_identifier = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        /// <summary>The name of the structure type, unique within the Thing Description.</summary>
        [JsonProperty("uav:typeName", NullValueHandling = NullValueHandling.Ignore)]
        public string TypeName { get; set; }

        /// <summary>The fields of the structure, in the order of its binary encoding.</summary>
        [JsonProperty("uav:fields", NullValueHandling = NullValueHandling.Ignore)]
        public List<UAFieldDefinition> Fields { get; set; }

        /// <summary>The structure definition of a property form, or null when it has none or it cannot be read.</summary>
        public static UAStructureDefinition FromForm(object form)
        {
            try
            {
                JToken json = (form is string text) ? JToken.Parse(text) : ((form as JToken) ?? JToken.FromObject(form));
                return (json as JObject)?["uav:structureDefinition"]?.ToObject<UAStructureDefinition>();
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException)
            {
                return null;
            }
        }

        internal static bool IsIdentifier(string name) => (name != null) && s_identifier.IsMatch(name);

        /// <summary>Checks the definition; returns null when it is valid, otherwise the reason.</summary>
        public string Validate() => Validate(1);

        internal string Validate(int depth)
        {
            if (depth > MaxDepth)
            {
                return $"Structure definitions must not be nested more than {MaxDepth} levels deep.";
            }

            if (!IsIdentifier(TypeName))
            {
                return $"uav:typeName '{TypeName}' must start with a letter or underscore and contain only letters, digits and underscores.";
            }

            if ((Fields == null) || (Fields.Count == 0))
            {
                return $"uav:fields of {TypeName} must list at least one field.";
            }

            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (UAFieldDefinition field in Fields)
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
            }

            return null;
        }

        /// <summary>True when <paramref name="other"/> has the same type name and the same fields; descriptions are not compared.</summary>
        public bool SameLayout(UAStructureDefinition other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if ((other == null) || !string.Equals(TypeName, other.TypeName, StringComparison.Ordinal)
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
        public IEnumerable<UAStructureDefinition> SelfAndNested()
        {
            List<UAStructureDefinition> result = new();
            Collect(this, result, 1);
            return result;
        }

        private static void Collect(UAStructureDefinition definition, List<UAStructureDefinition> result, int depth)
        {
            if ((definition == null) || (depth > MaxDepth))
            {
                return;
            }

            foreach (UAFieldDefinition field in definition.Fields ?? [])
            {
                Collect(field?.StructureDefinition, result, depth + 1);
            }

            result.Add(definition);
        }
    }

    /// <summary>
    /// A field of a <see cref="UAStructureDefinition"/>: a scalar or one-dimensional array of an OPC UA built-in
    /// type, or of a nested structure.
    /// </summary>
    public sealed class UAFieldDefinition
    {
        /// <summary>The built-in types a field can have, named as in OPC 10000-6; an enumeration is encoded as an Int32.</summary>
        public static readonly IReadOnlySet<string> SupportedDataTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Boolean", "SByte", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
            "Float", "Double", "String", "DateTime", "Enumeration"
        };

        /// <summary>The name of the field; the member name of the field in the value.</summary>
        [JsonProperty("uav:name", NullValueHandling = NullValueHandling.Ignore)]
        public string Name { get; set; }

        /// <summary>The built-in type of a field that is not a structure, one of <see cref="SupportedDataTypes"/>.</summary>
        [JsonProperty("uav:dataType", NullValueHandling = NullValueHandling.Ignore)]
        public string DataType { get; set; }

        /// <summary>-1 for a scalar field, 1 for a one-dimensional array.</summary>
        [JsonProperty("uav:valueRank")]
        public int ValueRank { get; set; } = ValueRanks.Scalar;

        /// <summary>The layout of a field that is itself a structure.</summary>
        [JsonProperty("uav:structureDefinition", NullValueHandling = NullValueHandling.Ignore)]
        public UAStructureDefinition StructureDefinition { get; set; }

        /// <summary>A human-readable description of the field.</summary>
        [JsonProperty("description", NullValueHandling = NullValueHandling.Ignore)]
        public string Description { get; set; }

        /// <summary>True when the field is a one-dimensional array.</summary>
        [JsonIgnore]
        public bool IsArray => ValueRank == ValueRanks.OneDimension;

        internal string Validate(int depth)
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return "uav:name is required.";
            }

            if ((DataType == null) == (StructureDefinition == null))
            {
                return "Exactly one of uav:dataType and uav:structureDefinition is required.";
            }

            if ((DataType != null) && !SupportedDataTypes.Contains(DataType))
            {
                return $"The field type {DataType} is not supported. Expected one of: {string.Join(", ", SupportedDataTypes)}.";
            }

            if ((ValueRank != ValueRanks.Scalar) && (ValueRank != ValueRanks.OneDimension))
            {
                return "uav:valueRank must be -1 (scalar) or 1 (one-dimensional array).";
            }

            return StructureDefinition?.Validate(depth + 1);
        }

        internal bool SameLayout(UAFieldDefinition other)
        {
            if ((other == null) || !string.Equals(Name, other.Name, StringComparison.Ordinal) || (ValueRank != other.ValueRank)
                || !string.Equals(DataType, other.DataType, StringComparison.Ordinal))
            {
                return false;
            }

            return (StructureDefinition == null) ? (other.StructureDefinition == null) : StructureDefinition.SameLayout(other.StructureDefinition);
        }
    }
}
