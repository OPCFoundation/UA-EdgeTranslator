namespace Opc.Ua.Edge.Translator.Tools
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using Property = Models.Property;

    /// <summary>
    /// Builds a Thing Model from a Mitsubishi GX Works3 global label export (Global Label,
    /// Export to File, as Unicode text or CSV), following the W3C WoT MC protocol binding
    /// (https://w3c.github.io/wot-binding-templates/bindings/protocols/mc/).
    /// <para>
    /// The MC protocol device commands address devices, not labels, so only labels assigned
    /// to a device (Assign (Device/Label)) become properties. GX Works3 assigns the members
    /// of a structured label one by one in the Structure Device Setting, which the export
    /// does not contain, so structured labels are reported and left for an author to describe
    /// with <c>mcv:structureDefinition</c>.
    /// </para>
    /// </summary>
    public static class GxWorks3LabelImporter
    {
        /// <summary>The base of the Thing Model; the placeholders are filled in on onboarding.</summary>
        public const string BaseTemplate = "mc://{{address}}:{{port}}/";

        /// <summary>
        /// The default length of a GX Works3 string: 32 single-byte characters, which is 32 bytes for a STRING
        /// and 32 UTF-16 code units for a WSTRING, the units of <c>mcv:length</c>.
        /// </summary>
        public const int DefaultStringLength = 32;

        private const string LabelNameColumn = "label name";
        private const string DataTypeColumn = "data type";
        private const string AssignColumn = "assign (device/label)";
        private const string ClassColumn = "class";
        private const string CommentColumn = "comment";

        private const string StructuredReason =
            "structured data type or function block; GX Works3 assigns the devices of its members in the Structure Device Setting, "
            + "which the label export does not contain. Describe it with mcv:structureDefinition when its members lie in consecutive words of one device";

        // GX Works3 and IEC 61131-3 type names, without whitespace and in lower case.
        private static readonly Dictionary<string, McDataType> s_types = new Dictionary<string, McDataType>(StringComparer.Ordinal)
        {
            { "bit", McDataType.BOOL },
            { "bool", McDataType.BOOL },
            { "word[signed]", McDataType.INT },
            { "int", McDataType.INT },
            { "word[unsigned]/bitstring[16-bit]", McDataType.WORD },
            { "word", McDataType.WORD },
            { "uint", McDataType.UINT },
            { "doubleword[signed]", McDataType.DINT },
            { "dint", McDataType.DINT },
            { "doubleword[unsigned]/bitstring[32-bit]", McDataType.DWORD },
            { "dword", McDataType.DWORD },
            { "udint", McDataType.UDINT },
            { "float[singleprecision]", McDataType.REAL },
            { "real", McDataType.REAL },
            { "float[doubleprecision]", McDataType.LREAL },
            { "lreal", McDataType.LREAL },
            { "time", McDataType.TIME }
        };

        private static readonly HashSet<string> s_unsupportedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "timer", "counter", "retentivetimer", "longtimer", "longcounter", "longretentivetimer", "pointer"
        };

        /// <summary>The Thing Model and why label rows did not become properties, for the console summary.</summary>
        public sealed class Result
        {
            public ThingDescription ThingModel { get; set; }

            /// <summary>The label comments, written as the descriptions of the properties.</summary>
            public Dictionary<string, string> Descriptions { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

            /// <summary>The controller series the device numbers were read for, written as <c>mcv:series</c>.</summary>
            public McSeries Series { get; set; }

            public List<string> Skipped { get; } = new List<string>();
        }

        /// <summary>A label data type read from a Data Type cell.</summary>
        public sealed class LabelType
        {
            /// <summary>The MC protocol data type; null for a structured type or a type the binding has no type for.</summary>
            public McDataType? Type { get; set; }

            /// <summary>
            /// The <c>mcv:length</c> of a STRING, in bytes, or of a WSTRING, in UTF-16 code units. GX Works3 declares
            /// <c>String(n)</c> with n single-byte characters and <c>String [Unicode](n)</c> with n code units, so n is taken as is.
            /// </summary>
            public int? Length { get; set; }

            /// <summary>The number of elements of an array, all dimensions flattened; null for a single value.</summary>
            public int? ElementCount { get; set; }

            /// <summary>Why the type has no MC protocol data type; null when <see cref="Type"/> is set.</summary>
            public string Problem { get; set; }
        }

        /// <summary>
        /// Builds the Thing Model for the label export in <paramref name="filename"/>, for a controller
        /// of <paramref name="series"/>. Returns null when the file is not a GX Works3 label export.
        /// </summary>
        public static Result Import(string filename, McSeries series = McSeries.IqR)
        {
            // GX Works3 writes UTF-16 with a byte order mark; ReadAllLines detects it.
            string[] lines = File.ReadAllLines(filename);

            int headerRow = -1;
            char delimiter = '\t';
            Dictionary<string, int> columns = null;
            for (int i = 0; i < lines.Length && i < 10 && headerRow < 0; i++)
            {
                delimiter = lines[i].IndexOf('\t') >= 0 ? '\t' : ',';
                columns = ReadHeader(SplitLine(lines[i], delimiter));
                if (columns != null)
                {
                    headerRow = i;
                }
            }

            if (headerRow < 0)
            {
                return null;
            }

            string title = Path.GetFileNameWithoutExtension(filename);
            Result result = new Result
            {
                Series = series,
                ThingModel = new ThingDescription()
                {
                    Context = new object[] { "https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { McForm.Prefix, McForm.BindingNamespace } } },
                    Id = "urn:" + title,
                    SecurityDefinitions = new SecurityDefinitions() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                    Security = new string[1] { "nosec_sc" },
                    Type = new string[1] { "tm:ThingModel" },
                    Name = "{{name}}",
                    Base = BaseTemplate,
                    Title = title,
                    Properties = new Dictionary<string, Property>(),
                    Actions = new Dictionary<string, TDAction>()
                }
            };

            McSettings settings = new McSettings { Series = series };
            for (int i = headerRow + 1; i < lines.Length; i++)
            {
                string[] cells = SplitLine(lines[i], delimiter);
                string name = Cell(cells, columns, LabelNameColumn);
                if (name.Length == 0)
                {
                    continue;
                }

                AddLabel(
                    result,
                    settings,
                    name,
                    Cell(cells, columns, DataTypeColumn),
                    Cell(cells, columns, AssignColumn),
                    Cell(cells, columns, ClassColumn),
                    Cell(cells, columns, CommentColumn));
            }

            return result;
        }

        private static void AddLabel(Result result, McSettings settings, string name, string dataType, string assignment, string labelClass, string comment)
        {
            if (labelClass.IndexOf("CONSTANT", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                result.Skipped.Add(name + ": constant, which occupies no device");
                return;
            }

            if (result.ThingModel.Properties.ContainsKey(name))
            {
                result.Skipped.Add(name + ": duplicate label name");
                return;
            }

            LabelType type = ParseDataType(dataType);
            if (!type.Type.HasValue)
            {
                result.Skipped.Add(name + ": " + type.Problem);
                return;
            }

            string problem = ParseAssignment(assignment, settings.Series, out McDevice device, out string deviceText);
            if (problem != null)
            {
                result.Skipped.Add(name + ": " + problem);
                return;
            }

            McDataType mcType = type.Type.Value;
            bool readOnly = device.Name == "X" || device.Name == "DX";
            string href = "./" + deviceText + ":" + mcType;
            if (type.Length.HasValue)
            {
                href += "(" + type.Length.Value.ToString(CultureInfo.InvariantCulture) + ")";
            }

            McForm form = new McForm()
            {
                Href = href,
                Op = readOnly
                    ? new[] { McForm.ReadProperty, McForm.ObserveProperty }
                    : new[] { McForm.ReadProperty, McForm.WriteProperty, McForm.ObserveProperty },
                ContentType = McForm.OctetStream,
                Type = McDataTypes.ToTerm(mcType),
                ElementCount = type.ElementCount,
                PollingTime = McForm.DefaultPollingTime
            };

            problem = form.Validate(settings);
            if (problem != null)
            {
                result.Skipped.Add(name + ": " + problem);
                return;
            }

            Property property = new Property()
            {
                ReadOnly = readOnly,
                Observable = true,
                Forms = new object[] { form }
            };

            TypeEnum wotType = WotTypeOf(mcType);
            Bounds(mcType, out long? minimum, out long? maximum);
            if (type.ElementCount.HasValue)
            {
                property.Type = TypeEnum.Array;
                property.Items = new ArrayItems { Type = wotType, Minimum = minimum, Maximum = maximum };
                property.MinItems = type.ElementCount;
                property.MaxItems = type.ElementCount;
            }
            else
            {
                property.Type = wotType;
                property.Minimum = minimum;
                property.Maximum = maximum;
            }

            result.ThingModel.Properties.Add(name, property);
            if (comment.Length > 0)
            {
                result.Descriptions[name] = comment;
            }
        }

        /// <summary>
        /// Reads a Data Type cell in GX Works3 notation, such as <c>Word [Signed]</c>, <c>String(20)</c> or
        /// <c>FLOAT [Single Precision](0..9)</c>, or in IEC 61131-3 notation, such as <c>ARRAY [0..9] OF INT</c>.
        /// The dimensions of a multi-dimensional array are flattened, in the order the controller stores the elements.
        /// </summary>
        public static LabelType ParseDataType(string text)
        {
            string type = CollapseWhitespace(text);
            LabelType result = new LabelType();
            if (type.Length == 0)
            {
                result.Problem = "no data type";
                return result;
            }

            string dimensions = null;
            if (type.StartsWith("ARRAY", StringComparison.OrdinalIgnoreCase))
            {
                int open = type.IndexOf('[');
                int close = type.IndexOf(']');
                int of = type.IndexOf(" OF ", StringComparison.OrdinalIgnoreCase);
                if (open < 0 || close < open || of < close)
                {
                    result.Problem = "array " + type + " that cannot be read";
                    return result;
                }

                dimensions = type.Substring(open + 1, close - open - 1);
                type = type.Substring(of + 4).Trim();
            }
            else if (type.EndsWith(")", StringComparison.Ordinal))
            {
                int open = type.LastIndexOf('(');
                if (open > 0 && type.IndexOf("..", open, StringComparison.Ordinal) > open)
                {
                    dimensions = type.Substring(open + 1, type.Length - open - 2);
                    type = type.Substring(0, open).Trim();
                }
            }

            if (dimensions != null)
            {
                int? count = ElementCount(dimensions);
                if (!count.HasValue)
                {
                    result.Problem = "array with dimensions (" + dimensions + ") that cannot be read";
                    return result;
                }

                result.ElementCount = count;
            }

            string key = type.Replace(" ", string.Empty).ToLowerInvariant();
            if (key.StartsWith("string", StringComparison.Ordinal) || key.StartsWith("wstring", StringComparison.Ordinal))
            {
                int nameEnd = key.StartsWith("string[unicode]", StringComparison.Ordinal) ? "string[unicode]".Length : 0;
                int lengthStart = key.IndexOfAny(new[] { '(', '[' }, nameEnd);
                int? length = null;
                if (lengthStart > 0)
                {
                    if (!int.TryParse(key.Substring(lengthStart + 1).TrimEnd(')', ']'), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < 1)
                    {
                        result.Problem = "string " + type + " with a length that cannot be read";
                        return result;
                    }

                    length = value;
                    key = key.Substring(0, lengthStart);
                }

                if (key == "string")
                {
                    result.Type = McDataType.STRING;
                }
                else if (key == "string[unicode]" || key == "wstring")
                {
                    result.Type = McDataType.WSTRING;
                }

                if (result.Type.HasValue)
                {
                    result.Length = length ?? DefaultStringLength;
                    return result;
                }
            }

            if (s_types.TryGetValue(key, out McDataType mcType))
            {
                result.Type = mcType;
                return result;
            }

            if (s_unsupportedTypes.Contains(key))
            {
                result.Problem = type + " has no MC protocol data type; address its contact, coil or current value device instead";
                return result;
            }

            result.Problem = type + ": " + StructuredReason;
            return result;
        }

        /// <summary>The number of elements of array dimensions such as <c>0..9</c> or <c>0..2,0..3</c>; null when they cannot be read.</summary>
        public static int? ElementCount(string dimensions)
        {
            string[] parts = dimensions.Split(',');
            if (parts.Length > 3)
            {
                return null;
            }

            long count = 1;
            foreach (string part in parts)
            {
                string[] bounds = part.Trim().Split(new[] { ".." }, StringSplitOptions.None);
                if (bounds.Length != 2
                    || !int.TryParse(bounds[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int lower)
                    || !int.TryParse(bounds[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int upper)
                    || upper < lower)
                {
                    return null;
                }

                count *= (long)upper - lower + 1;
                if (count > int.MaxValue)
                {
                    return null;
                }
            }

            return (int)count;
        }

        /// <summary>
        /// Reads an Assign (Device/Label) cell such as <c>D100</c> or <c>X1F</c> in the notation of the device on a
        /// controller of <paramref name="series"/>. Returns null on success, otherwise why the label cannot be addressed.
        /// </summary>
        public static string ParseAssignment(string assignment, McSeries series, out McDevice device, out string deviceText)
        {
            device = null;
            deviceText = (assignment ?? string.Empty).Trim().ToUpperInvariant();
            if (deviceText.Length == 0)
            {
                return "no device assigned; the label lives in label memory, which the MC protocol device commands do not address";
            }

            if (deviceText.IndexOf('\\') >= 0)
            {
                return deviceText + ": module access and link direct devices are not in the binding";
            }

            if (deviceText.Length > 2 && deviceText[0] == 'K' && char.IsDigit(deviceText[1]))
            {
                return deviceText + ": digit-specified bit devices are not in the binding; assign the label to a word device";
            }

            if (deviceText.IndexOf('.') >= 0)
            {
                return deviceText + ": a bit of a word device is addressed only as a field of a mcv:structureDefinition";
            }

            return McAddress.TryParseDevice(deviceText, series, out device, out _);
        }

        /// <summary>The WoT data schema type the binding recommends for an MC protocol type.</summary>
        public static TypeEnum WotTypeOf(McDataType type)
        {
            switch (type)
            {
                case McDataType.BOOL: return TypeEnum.Boolean;
                case McDataType.REAL:
                case McDataType.LREAL: return TypeEnum.Number;
                case McDataType.STRING:
                case McDataType.WSTRING: return TypeEnum.String;
                default: return TypeEnum.Integer;
            }
        }

        /// <summary>The minimum and maximum of the integer types; none for the other types.</summary>
        private static void Bounds(McDataType type, out long? minimum, out long? maximum)
        {
            minimum = null;
            maximum = null;
            if (WotTypeOf(type) == TypeEnum.Integer)
            {
                McDataTypes.Range(type, out double min, out double max);
                minimum = (long)min;
                maximum = (long)max;
            }
        }

        /// <summary>The columns of a header row by normalized name; null when the row is not a GX Works3 label header.</summary>
        private static Dictionary<string, int> ReadHeader(string[] cells)
        {
            Dictionary<string, int> columns = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < cells.Length; i++)
            {
                string key = CollapseWhitespace(cells[i]).ToLowerInvariant();
                if (key.StartsWith("assign", StringComparison.Ordinal))
                {
                    key = AssignColumn;
                }

                if (key.Length > 0 && !columns.ContainsKey(key))
                {
                    columns.Add(key, i);
                }
            }

            return columns.ContainsKey(LabelNameColumn) && columns.ContainsKey(DataTypeColumn) && columns.ContainsKey(AssignColumn)
                ? columns
                : null;
        }

        private static string Cell(string[] cells, Dictionary<string, int> columns, string column)
        {
            return columns.TryGetValue(column, out int index) && index < cells.Length ? cells[index].Trim() : string.Empty;
        }

        private static string CollapseWhitespace(string text)
        {
            return string.Join(" ", (text ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>Splits a tab- or comma-separated line, keeping delimiters inside double-quoted cells and un-doubling quotes.</summary>
        public static string[] SplitLine(string line, char delimiter)
        {
            List<string> cells = new List<string>();
            StringBuilder cell = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else if (c == delimiter && !inQuotes)
                {
                    cells.Add(cell.ToString());
                    cell.Clear();
                }
                else
                {
                    cell.Append(c);
                }
            }

            cells.Add(cell.ToString());
            return cells.ToArray();
        }

        /// <summary>
        /// Serializes a Thing Model without the null terms the shared model would write, adding the
        /// binding's Thing-level <c>mcv:series</c> after <c>base</c> and the label comments as descriptions.
        /// </summary>
        public static string Serialize(Result result)
        {
            JsonSerializer serializer = JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
            JObject json = JObject.FromObject(result.ThingModel, serializer);
            if (json.Property(McSettings.SeriesTerm) == null)
            {
                json.Property("base")?.AddAfterSelf(new JProperty(McSettings.SeriesTerm, McSettings.SeriesName(result.Series)));
            }

            if (json["properties"] is JObject properties)
            {
                foreach (KeyValuePair<string, string> description in result.Descriptions.Where(d => properties[d.Key] is JObject))
                {
                    ((JObject)properties[description.Key]).AddFirst(new JProperty("description", description.Value));
                }
            }

            return json.ToString(Formatting.Indented, new JsonConverter[0]);
        }
    }
}
