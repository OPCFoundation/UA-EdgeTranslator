namespace Opc.Ua.Edge.Translator.Tools
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Xml;
    using System.Xml.Linq;
    using Formatting = Newtonsoft.Json.Formatting;
    using Property = Models.Property;

    /// <summary>The Schneider Electric engineering tool an export comes from; it decides how addresses map onto Modbus.</summary>
    public enum SchneiderTool
    {
        /// <summary>EcoStruxure Control Expert (formerly Unity Pro), for Modicon M340, M580, Premium and Quantum.</summary>
        ControlExpert,

        /// <summary>EcoStruxure Machine Expert (CODESYS based), for Modicon M241, M251, M262 and LMC.</summary>
        MachineExpert,

        /// <summary>EcoStruxure Machine Expert - Basic (formerly SoMachine Basic), for Modicon M221.</summary>
        MachineExpertBasic
    }

    /// <summary>
    /// Builds a Thing Model from a Schneider Electric project export, following the W3C WoT Modbus
    /// protocol binding (https://w3c.github.io/wot-binding-templates/bindings/protocols/modbus/), as Modicon
    /// controllers serve their located memory through their Modbus TCP server:
    /// <list type="bullet">
    /// <item>an EcoStruxure Control Expert / Unity Pro variables export (<c>.XSY</c>), full application
    /// exchange file (<c>.XEF</c>) or zipped exchange file (<c>.ZEF</c>);</item>
    /// <item>an EcoStruxure Machine Expert PLCopen XML export (<c>.xml</c>);</item>
    /// <item>an EcoStruxure Machine Expert - Basic / SoMachine Basic project (<c>.smbp</c>), whose symbolized
    /// memory objects become properties named by their symbols.</item>
    /// </list>
    /// <para>
    /// Only variables located in memory the Modbus server reaches become properties: <c>%MW</c>, <c>%MD</c>
    /// and <c>%MF</c> (and <c>%ML</c> in Machine Expert) as holding registers, and <c>%M</c> bits of Control
    /// Expert and Machine Expert - Basic as coils. Schneider controllers store the low word of a 32- or 64-bit
    /// value first, so those forms declare <c>modv:mostSignificantWord: false</c>.
    /// </para>
    /// </summary>
    public static class SchneiderImporter
    {
        /// <summary>The base of the Thing Model; Schneider recommends unit ID 1 to reach the application memory.</summary>
        public const string BaseTemplate = "modbus+tcp://{{address}}:{{port}}/1";

        /// <summary>The prefix of the W3C WoT Modbus binding vocabulary.</summary>
        public const string ModbusPrefix = "modv";

        /// <summary>The namespace of the W3C WoT Modbus binding vocabulary.</summary>
        public const string ModbusNamespace = "https://www.w3.org/2019/wot/modbus#";

        /// <summary>Arrays with more elements are reported instead of being expanded into one property per element.</summary>
        public const int MaxArrayElements = 256;

        /// <summary>The polling interval of every generated form, in milliseconds.</summary>
        public const long DefaultPollingTime = 1000;

        /// <summary>The <c>modv:entity</c> of a value in the %MW words.</summary>
        public const string HoldingRegister = "HoldingRegister";

        /// <summary>The <c>modv:entity</c> of a %M bit of Control Expert or Machine Expert - Basic.</summary>
        public const string Coil = "Coil";

        private const string PlcOpenNamespacePrefix = "http://www.plcopen.org/xml/tc6";

        private const string StringReason =
            "Schneider controllers store the first character of a string in the low byte of a register, which the Modbus binding "
            + "reads the other way round; copy the text into words (INT) to read it";

        private const string DerivedReason =
            "derived data type (DDT/structure) or function block; the Modbus binding reads elementary values, so locate its members "
            + "as separate variables";

        private static readonly Dictionary<string, ElementaryType> s_types = new Dictionary<string, ElementaryType>(StringComparer.Ordinal)
        {
            { "BOOL", new ElementaryType(TypeString.Boolean, TypeEnum.Boolean, 0, null, null, null) },
            { "EBOOL", new ElementaryType(TypeString.Boolean, TypeEnum.Boolean, 0, null, null, null) },
            { "INT", new ElementaryType(TypeString.Short, TypeEnum.Integer, 1, short.MinValue, short.MaxValue, null) },
            { "UINT", new ElementaryType(TypeString.UnsignedShort, TypeEnum.Integer, 1, ushort.MinValue, ushort.MaxValue, null) },
            { "WORD", new ElementaryType(TypeString.UnsignedShort, TypeEnum.Integer, 1, ushort.MinValue, ushort.MaxValue, null) },
            { "DINT", new ElementaryType(TypeString.Integer, TypeEnum.Integer, 2, int.MinValue, int.MaxValue, null) },
            { "UDINT", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, null) },
            { "DWORD", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, null) },
            { "TIME", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, "TIME, in milliseconds") },
            { "REAL", new ElementaryType(TypeString.Float, TypeEnum.Number, 2, null, null, null) },
            { "LINT", new ElementaryType(TypeString.Long, TypeEnum.Integer, 4, long.MinValue, long.MaxValue, null) },
            { "ULINT", new ElementaryType(TypeString.UnsignedLong, TypeEnum.Integer, 4, 0, null, null) },
            { "LWORD", new ElementaryType(TypeString.UnsignedLong, TypeEnum.Integer, 4, 0, null, null) },
            { "LTIME", new ElementaryType(TypeString.UnsignedLong, TypeEnum.Integer, 4, 0, null, "LTIME, in nanoseconds") },
            { "LREAL", new ElementaryType(TypeString.Double, TypeEnum.Number, 4, null, null, null) }
        };

        private static readonly Dictionary<string, string> s_unsupportedTypes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "BYTE", "8-bit type; the Modbus binding reads whole registers, so locate it as INT or WORD" },
            { "SINT", "8-bit type; the Modbus binding reads whole registers, so locate it as INT or WORD" },
            { "USINT", "8-bit type; the Modbus binding reads whole registers, so locate it as INT or WORD" },
            { "DATE", "BCD-coded date, which the Modbus binding has no type for" },
            { "TOD", "BCD-coded time of day, which the Modbus binding has no type for" },
            { "TIME_OF_DAY", "BCD-coded time of day, which the Modbus binding has no type for" },
            { "DT", "BCD-coded date and time, which the Modbus binding has no type for" },
            { "DATE_AND_TIME", "BCD-coded date and time, which the Modbus binding has no type for" },
            { "STRING", StringReason },
            { "WSTRING", StringReason }
        };

        /// <summary>The Thing Model and why variables did not become properties, for the console summary.</summary>
        public sealed class Result
        {
            public ThingDescription ThingModel { get; set; }

            /// <summary>The engineering tool the export was written by.</summary>
            public SchneiderTool Tool { get; set; }

            /// <summary>
            /// The number of variables without an address; the Modbus server does not reach them, and a project has too
            /// many of them to list one by one.
            /// </summary>
            public int Unlocated { get; set; }

            /// <summary>
            /// The number of memory objects of a Machine Expert - Basic project that have no symbol; they have no name to
            /// become a property by.
            /// </summary>
            public int Unnamed { get; set; }

            public List<string> Skipped { get; } = new List<string>();
        }

        /// <summary>An elementary IEC 61131-3 type and how the Modbus binding describes it.</summary>
        public sealed class ElementaryType
        {
            public ElementaryType(TypeString modbusType, TypeEnum wotType, int registers, long? minimum, long? maximum, string note)
            {
                ModbusType = modbusType;
                WotType = wotType;
                Registers = registers;
                Minimum = minimum;
                Maximum = maximum;
                Note = note;
            }

            public TypeString ModbusType { get; }

            public TypeEnum WotType { get; }

            /// <summary>The number of holding registers a value occupies; 0 for a bit.</summary>
            public int Registers { get; }

            public long? Minimum { get; }

            public long? Maximum { get; }

            /// <summary>The unit of the value, added to the description; null when the type speaks for itself.</summary>
            public string Note { get; }
        }

        /// <summary>A variable data type read from an export.</summary>
        public sealed class VariableType
        {
            /// <summary>The element type; null when the binding cannot describe it.</summary>
            public ElementaryType Type { get; set; }

            /// <summary>The lower bound of an array; null for a single value.</summary>
            public int? LowerBound { get; set; }

            /// <summary>The number of elements of an array; null for a single value.</summary>
            public int? ElementCount { get; set; }

            /// <summary>Why the type has no Modbus description; null when <see cref="Type"/> is set.</summary>
            public string Problem { get; set; }
        }

        /// <summary>Where a located variable lies in the Modbus server of the controller.</summary>
        public sealed class ModbusLocation
        {
            /// <summary>The <c>modv:entity</c>: <see cref="HoldingRegister"/> or <see cref="Coil"/>.</summary>
            public string Entity { get; set; }

            /// <summary>The zero-based Modbus address of the first register or coil.</summary>
            public int Offset { get; set; }
        }

        /// <summary>
        /// Builds the Thing Model for the Schneider Electric export in <paramref name="filename"/>.
        /// Returns null when the file is not a Control Expert exchange file, a PLCopen XML export or a Machine Expert - Basic project.
        /// </summary>
        public static Result Import(string filename)
        {
            XDocument document = Load(filename);
            if (document == null)
            {
                return null;
            }

            XElement root = document.Root;
            string title = Path.GetFileNameWithoutExtension(filename).Replace(" ", "_");
            if (root.Name.LocalName == "FEFExchangeFile" || root.Name.LocalName == "VariablesExchangeFile")
            {
                Result result = CreateResult(title, SchneiderTool.ControlExpert);
                foreach (XElement variable in root.Elements("dataBlock").Elements("variables"))
                {
                    AddVariable(
                        result,
                        (string)variable.Attribute("name") ?? string.Empty,
                        (string)variable.Attribute("typeName") ?? string.Empty,
                        (string)variable.Attribute("topologicalAddress") ?? string.Empty,
                        ((string)variable.Element("comment") ?? string.Empty).Trim());
                }

                return result;
            }

            if (root.Name.LocalName == "project" && root.Name.NamespaceName.StartsWith(PlcOpenNamespacePrefix, StringComparison.Ordinal))
            {
                Result result = CreateResult(title, SchneiderTool.MachineExpert);
                foreach (XElement variable in root.Descendants().Where(e => e.Name.LocalName == "variable"))
                {
                    // Structure members are part of a data type, not variables of their own.
                    if (variable.Ancestors().Any(a => a.Name.LocalName == "dataTypes"))
                    {
                        continue;
                    }

                    string name = (string)variable.Attribute("name") ?? string.Empty;
                    string address = (string)variable.Attribute("address") ?? string.Empty;
                    XElement list = variable.Parent;
                    if (address.Length > 0 && list != null && (string)list.Attribute("constant") == "true")
                    {
                        result.Skipped.Add(name + ": constant, which occupies no memory");
                        continue;
                    }

                    XElement documentation = variable.Elements().FirstOrDefault(e => e.Name.LocalName == "documentation");
                    AddVariable(
                        result,
                        name,
                        PlcOpenTypeName(variable.Elements().FirstOrDefault(e => e.Name.LocalName == "type")),
                        address,
                        documentation == null ? string.Empty : CollapseWhitespace(documentation.Value));
                }

                return result;
            }

            if (root.Name == "ProjectDescriptor" && root.Element("SoftwareConfiguration") != null)
            {
                return ImportMachineExpertBasic(root, title);
            }

            return null;
        }

        /// <summary>
        /// Reads a Machine Expert - Basic project. Its memory objects have no declared data type: <c>%M</c> is a BOOL,
        /// <c>%MW</c> an INT, <c>%MD</c> a DINT and <c>%MF</c> a REAL. System and constant objects are not read, as the
        /// Modbus server does not serve them and every project lists all of the system ones.
        /// </summary>
        private static Result ImportMachineExpertBasic(XElement root, string title)
        {
            Result result = CreateResult(title, SchneiderTool.MachineExpertBasic);
            string cpu = ((string)root.Element("HardwareConfiguration")?.Element("Plc")?.Element("Cpu")?.Element("Reference") ?? string.Empty).Trim();
            if (cpu.Length > 0)
            {
                result.ThingModel.Description = "Modicon " + cpu;
            }

            XElement software = root.Element("SoftwareConfiguration");
            AddMemoryObjects(result, software.Elements("MemoryBits").Elements("MemoryBit"), "BOOL");
            AddMemoryObjects(result, software.Elements("MemoryWords").Elements("MemoryWord"), "INT");
            AddMemoryObjects(result, software.Elements("MemoryDoubleWords").Elements("MemoryDoubleWord"), "DINT");
            AddMemoryObjects(result, software.Elements("MemoryFloats").Elements("MemoryFloat"), "REAL");

            // Symbolized I/O objects are reported with the advice to copy them to memory the Modbus server serves.
            XElement hardware = root.Element("HardwareConfiguration");
            if (hardware != null)
            {
                foreach (XElement io in hardware.Descendants().Where(e => e.Element("Address") != null && e.Element("Symbol") != null))
                {
                    string address = ((string)io.Element("Address")).Trim();
                    string symbol = ((string)io.Element("Symbol")).Trim();
                    if (symbol.Length > 0)
                    {
                        bool isWord = address.StartsWith("%IW", StringComparison.OrdinalIgnoreCase) || address.StartsWith("%QW", StringComparison.OrdinalIgnoreCase);
                        AddVariable(result, symbol, isWord ? "INT" : "BOOL", address, string.Empty);
                    }
                }
            }

            return result;
        }

        private static void AddMemoryObjects(Result result, IEnumerable<XElement> objects, string dataType)
        {
            foreach (XElement memoryObject in objects)
            {
                string symbol = ((string)memoryObject.Element("Symbol") ?? string.Empty).Trim();
                if (symbol.Length == 0)
                {
                    result.Unnamed++;
                    continue;
                }

                // Machine Expert - Basic writes placeholders such as __NOT__ for comments that were never entered.
                string comment = ((string)memoryObject.Element("Comment") ?? string.Empty).Trim();
                if (comment.Length > 4 && comment.StartsWith("__", StringComparison.Ordinal) && comment.EndsWith("__", StringComparison.Ordinal))
                {
                    comment = string.Empty;
                }

                AddVariable(result, symbol, dataType, ((string)memoryObject.Element("Address") ?? string.Empty).Trim(), CollapseWhitespace(comment));
            }
        }

        private static Result CreateResult(string title, SchneiderTool tool)
        {
            return new Result
            {
                Tool = tool,
                ThingModel = new ThingDescription()
                {
                    Context = new object[] { "https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { ModbusPrefix, ModbusNamespace } } },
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
        }

        private static XDocument Load(string filename)
        {
            XmlReaderSettings settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            try
            {
                if (filename.EndsWith(".zef", StringComparison.OrdinalIgnoreCase))
                {
                    // A ZEF is a zip of the XEF and the DTM configuration.
                    using (ZipArchive zip = ZipFile.OpenRead(filename))
                    {
                        ZipArchiveEntry entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".xef", StringComparison.OrdinalIgnoreCase));
                        if (entry == null)
                        {
                            return null;
                        }

                        using (Stream stream = entry.Open())
                        using (XmlReader reader = XmlReader.Create(stream, settings))
                        {
                            return XDocument.Load(reader);
                        }
                    }
                }

                using (XmlReader reader = XmlReader.Create(filename, settings))
                {
                    return XDocument.Load(reader);
                }
            }
            catch (Exception ex) when (ex is XmlException || ex is InvalidDataException || ex is IOException)
            {
                return null;
            }
        }

        private static void AddVariable(Result result, string name, string dataType, string address, string comment)
        {
            if (name.Length == 0)
            {
                return;
            }

            if (address.Length == 0)
            {
                result.Unlocated++;
                return;
            }

            VariableType type = ParseDataType(dataType);
            if (type.Type == null)
            {
                result.Skipped.Add(name + ": " + type.Problem);
                return;
            }

            string problem = ParseAddress(address, result.Tool, out ModbusLocation location);
            if (problem != null)
            {
                result.Skipped.Add(name + ": " + problem);
                return;
            }

            ElementaryType element = type.Type;
            bool isBit = element.Registers == 0;
            if (isBit != (location.Entity == Coil))
            {
                result.Skipped.Add(name + ": " + (isBit
                    ? dataType + " located on " + address + (result.Tool == SchneiderTool.MachineExpert
                        ? "; the Modbus server of Machine Expert serves no coils, so read a WORD instead"
                        : "; a Boolean must be located on a %M bit to be read as a coil")
                    : dataType + " located on the bit " + address + "; locate it on %MW"));
                return;
            }

            int count = type.ElementCount ?? 1;
            int width = isBit ? 1 : element.Registers;
            if ((long)location.Offset + ((long)count * width) - 1 > ushort.MaxValue)
            {
                result.Skipped.Add(name + ": " + address + " extends beyond the 65536 Modbus addresses");
                return;
            }

            string description = comment;
            if (element.Note != null)
            {
                description = description.Length == 0 ? element.Note : description + " (" + element.Note + ")";
            }

            if (!type.ElementCount.HasValue)
            {
                AddProperty(result, name, element, location.Entity, location.Offset, description);
                return;
            }

            // The Modbus binding reads one value per form, so an array becomes one property per element.
            for (int i = 0; i < count; i++)
            {
                AddProperty(
                    result,
                    name + "_" + (type.LowerBound.Value + i).ToString(CultureInfo.InvariantCulture),
                    element,
                    location.Entity,
                    location.Offset + (i * width),
                    description);
            }
        }

        private static void AddProperty(Result result, string name, ElementaryType type, string entity, int offset, string description)
        {
            if (result.ThingModel.Properties.ContainsKey(name))
            {
                result.Skipped.Add(name + ": duplicate variable name");
                return;
            }

            // The form is written in the terms of the W3C WoT Modbus binding (ModbusForm), which both Modbus drivers compile.
            int quantity = Math.Max(type.Registers, 1);
            JObject form = new JObject
            {
                { "href", offset.ToString(CultureInfo.InvariantCulture) + "?quantity=" + quantity.ToString(CultureInfo.InvariantCulture) },
                { "op", new JArray("readproperty", "writeproperty", "observeproperty") },
                { "modv:type", JToken.FromObject(type.ModbusType) },
                { "modv:entity", entity },
                { "modv:mostSignificantByte", true }
            };

            if (quantity > 1)
            {
                form.Add("modv:mostSignificantWord", false);
            }

            form.Add("modv:pollingTime", DefaultPollingTime);

            result.ThingModel.Properties.Add(name, new Property()
            {
                Type = type.WotType,
                Description = description.Length == 0 ? null : description,
                ReadOnly = false,
                Observable = true,
                Minimum = type.Minimum,
                Maximum = type.Maximum,
                Forms = new object[] { form }
            });
        }

        /// <summary>
        /// Reads a data type in IEC 61131-3 notation, such as <c>INT</c>, <c>EBOOL</c>, <c>string[16]</c> or
        /// <c>ARRAY[0..9] OF REAL</c>. Arrays must have one dimension of elementary values.
        /// </summary>
        public static VariableType ParseDataType(string text)
        {
            string type = CollapseWhitespace(text);
            VariableType result = new VariableType();
            if (type.Length == 0)
            {
                result.Problem = "no data type";
                return result;
            }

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

                string dimensions = type.Substring(open + 1, close - open - 1);
                string[] bounds = dimensions.Split(new[] { ".." }, StringSplitOptions.None);
                if (dimensions.IndexOf(',') >= 0
                    || bounds.Length != 2
                    || !int.TryParse(bounds[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int lower)
                    || !int.TryParse(bounds[1].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int upper)
                    || upper < lower)
                {
                    result.Problem = "array with dimensions [" + dimensions + "]; only arrays of one dimension are expanded";
                    return result;
                }

                long elements = (long)upper - lower + 1;
                if (elements > MaxArrayElements)
                {
                    result.Problem = "array of " + elements.ToString(CultureInfo.InvariantCulture) + " elements; arrays of up to "
                        + MaxArrayElements.ToString(CultureInfo.InvariantCulture) + " elements are expanded into one property per element";
                    return result;
                }

                result.LowerBound = lower;
                result.ElementCount = (int)elements;
                type = type.Substring(of + 4).Trim();
            }

            string key = type.ToUpperInvariant();
            int length = key.IndexOfAny(new[] { '[', '(' });
            if (length > 0)
            {
                key = key.Substring(0, length).Trim();
            }

            if (s_types.TryGetValue(key, out ElementaryType elementary))
            {
                result.Type = elementary;
                return result;
            }

            result.Problem = s_unsupportedTypes.TryGetValue(key, out string reason) ? type + ": " + reason : type + ": " + DerivedReason;
            result.LowerBound = null;
            result.ElementCount = null;
            return result;
        }

        /// <summary>
        /// Maps a located address onto the Modbus server of the controller. Control Expert and Machine Expert - Basic
        /// overlap <c>%MDi</c> and <c>%MFi</c> with <c>%MWi</c> and <c>%MWi+1</c>; Machine Expert (CODESYS) counts <c>%MD</c> in double words
        /// and <c>%ML</c> in long words, so <c>%MD5</c> starts at <c>%MW10</c>. Returns why the address is not
        /// reachable, or null.
        /// </summary>
        public static string ParseAddress(string address, SchneiderTool tool, out ModbusLocation location)
        {
            location = null;
            string text = address.Trim().ToUpperInvariant();
            if (!text.StartsWith("%", StringComparison.Ordinal))
            {
                return "address " + address + " that cannot be read";
            }

            int digits = 1;
            while (digits < text.Length && char.IsLetter(text[digits]))
            {
                digits++;
            }

            string area = text.Substring(1, digits - 1);
            string number = text.Substring(digits);
            if (area.StartsWith("I", StringComparison.Ordinal) || area.StartsWith("Q", StringComparison.Ordinal))
            {
                return "I/O object " + address + "; the Modbus server serves memory, so copy it to "
                    + (tool == SchneiderTool.MachineExpert ? "%MW" : "%MW or %M");
            }

            if (area.StartsWith("K", StringComparison.Ordinal))
            {
                return "constant " + address + ", which the Modbus server does not serve";
            }

            if (area.StartsWith("S", StringComparison.Ordinal))
            {
                return "system object " + address + ", which the Modbus server does not serve";
            }

            if (area == "MX" || area == "MB")
            {
                return "byte-addressed " + address + "; the Modbus binding reads whole registers, so locate it on %MW";
            }

            if (number.IndexOf('.') >= 0 || number.IndexOf(':') >= 0)
            {
                return "bit " + address + " of a word; the Modbus binding reads whole registers, so "
                    + (tool == SchneiderTool.MachineExpert ? "read the whole word" : "locate it on its own %M bit");
            }

            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                return "address " + address + " that cannot be read";
            }

            long offset;
            string entity = HoldingRegister;
            switch (area)
            {
                case "MW":
                    offset = index;
                    break;
                case "MD":
                    offset = tool == SchneiderTool.MachineExpert ? index * 2L : index;
                    break;
                case "MF":
                    if (tool == SchneiderTool.MachineExpert)
                    {
                        return "address " + address + " that cannot be read";
                    }

                    offset = index;
                    break;
                case "ML":
                    if (tool != SchneiderTool.MachineExpert)
                    {
                        return "address " + address + " that cannot be read";
                    }

                    offset = index * 4L;
                    break;
                case "M":
                    if (tool == SchneiderTool.MachineExpert)
                    {
                        return "address " + address + " that cannot be read";
                    }

                    entity = Coil;
                    offset = index;
                    break;
                default:
                    return "address " + address + " that the Modbus server does not serve";
            }

            if (offset > ushort.MaxValue)
            {
                return address + " lies beyond the 65536 Modbus addresses";
            }

            location = new ModbusLocation { Entity = entity, Offset = (int)offset };
            return null;
        }

        /// <summary>Writes a PLCopen XML <c>type</c> element in IEC 61131-3 notation, e.g. <c>ARRAY[0..9] OF INT</c>.</summary>
        private static string PlcOpenTypeName(XElement type)
        {
            XElement element = type?.Elements().FirstOrDefault();
            if (element == null)
            {
                return string.Empty;
            }

            switch (element.Name.LocalName)
            {
                case "derived":
                    return (string)element.Attribute("name") ?? "derived";
                case "string":
                case "wstring":
                    return element.Name.LocalName.ToUpperInvariant();
                case "array":
                    string dimensions = string.Join(",", element.Elements()
                        .Where(e => e.Name.LocalName == "dimension")
                        .Select(d => (string)d.Attribute("lower") + ".." + (string)d.Attribute("upper")));
                    XElement baseType = element.Elements().FirstOrDefault(e => e.Name.LocalName == "baseType");
                    return "ARRAY[" + dimensions + "] OF " + PlcOpenTypeName(baseType);
                default:
                    return element.Name.LocalName;
            }
        }

        private static string CollapseWhitespace(string text)
        {
            return string.Join(" ", (text ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>The Thing Model as JSON, without the members that are not set.</summary>
        public static string Serialize(Result result)
        {
            JsonSerializer serializer = JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
            return JObject.FromObject(result.ThingModel, serializer).ToString(Formatting.Indented, new JsonConverter[0]);
        }
    }
}
