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
    /// <para>
    /// An array becomes one array property with <c>modv:elementCount</c>; the dimensions of a multi-dimensional array
    /// are flattened in the order the controller stores the elements. A structure (Machine Expert DUT, Control Expert
    /// DDT) the export declares becomes a property with a <c>modv:structureDefinition</c> that lays out its members
    /// the way the controller stores them, which the Edge Translator turns into an OPC UA structure DataType.
    /// </para>
    /// </summary>
    public static class SchneiderImporter
    {
        /// <summary>
        /// The base of a Control Expert or Machine Expert - Basic Thing Model; Schneider recommends unit ID 1 to reach the
        /// application memory.
        /// </summary>
        public const string BaseTemplate = "modbus+tcp://{{address}}:{{port}}/1";

        /// <summary>
        /// The base of a Machine Expert Thing Model; the Modbus server of an M241, M251 or M262 serves its %MW words on unit ID
        /// 255, while the other unit IDs reach the Modbus TCP Slave Device exchange area.
        /// </summary>
        public const string MachineExpertBaseTemplate = "modbus+tcp://{{address}}:{{port}}/255";

        /// <summary>The prefix of the W3C WoT Modbus binding vocabulary.</summary>
        public const string ModbusPrefix = "modv";

        /// <summary>The namespace of the W3C WoT Modbus binding vocabulary.</summary>
        public const string ModbusNamespace = "https://www.w3.org/2019/wot/modbus#";

        /// <summary>The most holding registers one form transfers: a Write Multiple Registers request carries at most 123.</summary>
        public const int MaxRegistersPerForm = 123;

        /// <summary>The most coils one form transfers: a Write Multiple Coils request carries at most 1968.</summary>
        public const int MaxCoilsPerForm = 1968;

        /// <summary>
        /// An array of elementary values too large for one form is expanded into one property per element when it has
        /// at most this many elements, and reported otherwise.
        /// </summary>
        public const int MaxArrayElements = 256;

        /// <summary>The deepest nesting of data types that is laid out.</summary>
        public const int MaxTypeDepth = 32;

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
            "derived data type or function block the export does not declare; export the data type with the variables, or locate its "
            + "members as separate variables";

        private const string EBoolMemberReason =
            "EBOOL member, whose byte also holds the forcing and edge bits; declare it as BOOL";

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

        // Machine Expert (CODESYS) stores these as 32-bit counts rather than BCD, so they read as UDINT.
        private static readonly Dictionary<string, ElementaryType> s_machineExpertDateTypes = new Dictionary<string, ElementaryType>(StringComparer.Ordinal)
        {
            { "DATE", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, "DATE, in seconds since 1970-01-01") },
            { "TOD", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, "TIME_OF_DAY, in milliseconds since midnight") },
            { "TIME_OF_DAY", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, "TIME_OF_DAY, in milliseconds since midnight") },
            { "DT", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, "DATE_AND_TIME, in seconds since 1970-01-01 00:00:00") },
            { "DATE_AND_TIME", new ElementaryType(TypeString.UnsignedInt, TypeEnum.Integer, 2, uint.MinValue, uint.MaxValue, "DATE_AND_TIME, in seconds since 1970-01-01 00:00:00") }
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

            /// <summary>The lower bound of the first dimension of an array; null for a single value.</summary>
            public int? LowerBound { get; set; }

            /// <summary>The number of elements of an array, over all its dimensions; null for a single value.</summary>
            public int? ElementCount { get; set; }

            /// <summary>The lower and upper bound of each dimension of an array; null for a single value.</summary>
            public int[][] Bounds { get; set; }

            /// <summary>The declared dimensions of an array, such as <c>0..1,0..2</c>; null for a single value.</summary>
            public string Dimensions { get; set; }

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
                TypeLibrary library = new TypeLibrary(SchneiderTool.ControlExpert);
                foreach (XElement ddt in root.Descendants("DDTSource"))
                {
                    XElement structure = ddt.Element("structure");
                    if (structure != null)
                    {
                        library.AddStructure(
                            (string)ddt.Attribute("DDTName") ?? string.Empty,
                            structure.Elements("variables").Select(m => new Member(
                                (string)m.Attribute("name") ?? string.Empty,
                                (string)m.Attribute("typeName") ?? string.Empty,
                                CollapseWhitespace((string)m.Element("comment")))));
                    }
                }

                foreach (XElement variable in root.Elements("dataBlock").Elements("variables"))
                {
                    AddVariable(
                        result,
                        (string)variable.Attribute("name") ?? string.Empty,
                        (string)variable.Attribute("typeName") ?? string.Empty,
                        (string)variable.Attribute("topologicalAddress") ?? string.Empty,
                        ((string)variable.Element("comment") ?? string.Empty).Trim(),
                        library);
                }

                return result;
            }

            if (root.Name.LocalName == "project" && root.Name.NamespaceName.StartsWith(PlcOpenNamespacePrefix, StringComparison.Ordinal))
            {
                Result result = CreateResult(title, SchneiderTool.MachineExpert);
                TypeLibrary library = ReadPlcOpenDataTypes(root);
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

                    AddVariable(
                        result,
                        name,
                        PlcOpenTypeName(variable.Elements().FirstOrDefault(e => e.Name.LocalName == "type")),
                        address,
                        Documentation(variable),
                        library);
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
                    Base = tool == SchneiderTool.MachineExpert ? MachineExpertBaseTemplate : BaseTemplate,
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

        private static void AddVariable(Result result, string name, string dataType, string address, string comment, TypeLibrary library = null)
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

            // An enumeration or alias is read as the type it stands for.
            if (library != null)
            {
                dataType = library.ExpandAliases(dataType);
            }

            VariableType type = ParseDataType(dataType, result.Tool);
            Shape structure = null;
            if (type.Type == null)
            {
                structure = library?.ResolveStructure(dataType);
                if (structure == null || structure.Problem != null)
                {
                    result.Skipped.Add(name + ": " + (structure?.Problem ?? type.Problem));
                    return;
                }
            }

            string problem = ParseAddress(address, result.Tool, out ModbusLocation location);
            if (problem != null)
            {
                result.Skipped.Add(name + ": " + problem);
                return;
            }

            if (structure != null)
            {
                AddStructureProperty(result, name, structure, CollapseWhitespace(dataType), address, location, comment);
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
                AddProperty(result, name, element, location.Entity, location.Offset, null, description);
                return;
            }

            int limit = isBit ? MaxCoilsPerForm : MaxRegistersPerForm;
            if ((long)count * width <= limit)
            {
                // The array property holds the element at the lower bound at index 0; name the declared bounds when they start elsewhere.
                if (type.Bounds.Length > 1 || type.Bounds[0][0] != 0)
                {
                    string declared = "ARRAY[" + type.Dimensions + "]" + (type.Bounds.Length > 1 ? ", flattened row by row" : string.Empty);
                    description = description.Length == 0 ? declared : description + " (" + declared + ")";
                }

                AddProperty(result, name, element, location.Entity, location.Offset, count, description);
                return;
            }

            if (count > MaxArrayElements)
            {
                result.Skipped.Add(name + ": array of " + count.ToString(CultureInfo.InvariantCulture) + " elements, more than the "
                    + limit.ToString(CultureInfo.InvariantCulture) + (isBit ? " coils" : " registers") + " one Modbus request transfers; arrays of up to "
                    + MaxArrayElements.ToString(CultureInfo.InvariantCulture) + " elements are expanded into one property per element");
                return;
            }

            // Too large for one request, the array becomes one property per element.
            for (int i = 0; i < count; i++)
            {
                AddProperty(
                    result,
                    name + "_" + ElementSuffix(type.Bounds, i),
                    element,
                    location.Entity,
                    location.Offset + (i * width),
                    null,
                    description);
            }
        }

        /// <summary>The indices of element <paramref name="index"/> of a flattened array, such as <c>1_0</c>.</summary>
        private static string ElementSuffix(int[][] bounds, int index)
        {
            string[] indices = new string[bounds.Length];
            for (int dimension = bounds.Length - 1; dimension >= 0; dimension--)
            {
                int length = bounds[dimension][1] - bounds[dimension][0] + 1;
                indices[dimension] = (bounds[dimension][0] + (index % length)).ToString(CultureInfo.InvariantCulture);
                index /= length;
            }

            return string.Join("_", indices);
        }

        private static void AddProperty(Result result, string name, ElementaryType type, string entity, int offset, int? elementCount, string description)
        {
            if (result.ThingModel.Properties.ContainsKey(name))
            {
                result.Skipped.Add(name + ": duplicate variable name");
                return;
            }

            int count = elementCount ?? 1;
            Property property = new Property()
            {
                Description = description.Length == 0 ? null : description,
                ReadOnly = false,
                Observable = true,
                OpcUaType = type.ModbusType == TypeString.UnsignedLong ? Property.UInt64MapToType : null,
                Forms = new object[]
                {
                    CreateForm(offset, Math.Max(type.Registers, 1) * count, entity, JToken.FromObject(type.ModbusType), null, elementCount, type.Registers > 1)
                }
            };

            if (elementCount.HasValue)
            {
                property.Type = TypeEnum.Array;
                property.Items = new ArrayItems { Type = type.WotType, Minimum = type.Minimum, Maximum = type.Maximum };
                property.MinItems = count;
                property.MaxItems = count;
            }
            else
            {
                property.Type = type.WotType;
                property.Minimum = type.Minimum;
                property.Maximum = type.Maximum;
            }

            result.ThingModel.Properties.Add(name, property);
        }

        /// <summary>
        /// Adds a structure, or an array of structures, as one property whose form carries the layout of the structure; the
        /// Edge Translator creates an OPC UA structure DataType for it.
        /// </summary>
        private static void AddStructureProperty(Result result, string name, Shape structure, string dataType, string address, ModbusLocation location, string comment)
        {
            if (location.Entity != HoldingRegister)
            {
                result.Skipped.Add(name + ": " + dataType + " located on the bit " + address + "; locate it on %MW");
                return;
            }

            long count = structure.ElementCount ?? 1;
            long quantity = ((structure.Size * count) + 1) / 2;
            if (quantity > MaxRegistersPerForm)
            {
                result.Skipped.Add(name + ": " + dataType + " spans " + quantity.ToString(CultureInfo.InvariantCulture) + " registers, more than the "
                    + MaxRegistersPerForm.ToString(CultureInfo.InvariantCulture) + " one Modbus request transfers; locate its members as separate variables");
                return;
            }

            if (location.Offset + quantity - 1 > ushort.MaxValue)
            {
                result.Skipped.Add(name + ": " + address + " extends beyond the 65536 Modbus addresses");
                return;
            }

            string problem = structure.Structure.ToObject<ModbusStructureDefinition>().Validate();
            if (problem != null)
            {
                result.Skipped.Add(name + ": " + problem);
                return;
            }

            if (result.ThingModel.Properties.ContainsKey(name))
            {
                result.Skipped.Add(name + ": duplicate variable name");
                return;
            }

            // Schneider controllers store the first byte of a structure in the low byte of its first register.
            int? elementCount = structure.ElementCount.HasValue ? (int?)count : null;
            Property property = new Property()
            {
                Type = elementCount.HasValue ? TypeEnum.Array : TypeEnum.Object,
                Description = comment.Length == 0 ? null : comment,
                ReadOnly = false,
                Observable = true,
                Forms = new object[] { CreateForm(location.Offset, (int)quantity, HoldingRegister, null, structure.Structure, elementCount, true) }
            };

            if (elementCount.HasValue)
            {
                property.Items = new ArrayItems { Type = TypeEnum.Object };
                property.MinItems = elementCount;
                property.MaxItems = elementCount;
            }

            result.ThingModel.Properties.Add(name, property);
        }

        /// <summary>
        /// Writes a form in the terms of the W3C WoT Modbus binding (ModbusForm), which both Modbus drivers compile.
        /// <paramref name="lowWordFirst"/> declares <c>modv:mostSignificantWord: false</c>.
        /// </summary>
        private static JObject CreateForm(int offset, int quantity, string entity, JToken modbusType, JObject structure, int? elementCount, bool lowWordFirst)
        {
            JObject form = new JObject
            {
                { "href", offset.ToString(CultureInfo.InvariantCulture) + "?quantity=" + quantity.ToString(CultureInfo.InvariantCulture) },
                { "op", new JArray("readproperty", "writeproperty", "observeproperty") }
            };

            if (modbusType != null)
            {
                form.Add("modv:type", modbusType);
            }

            form.Add("modv:entity", entity);
            if (elementCount.HasValue)
            {
                form.Add("modv:elementCount", elementCount.Value);
            }

            if (structure != null)
            {
                form.Add("modv:structureDefinition", structure);
            }

            form.Add("modv:mostSignificantByte", true);
            if (lowWordFirst)
            {
                form.Add("modv:mostSignificantWord", false);
            }

            form.Add("modv:pollingTime", DefaultPollingTime);
            return form;
        }
        /// <summary>
        /// Reads a data type in IEC 61131-3 notation, such as <c>INT</c>, <c>EBOOL</c>, <c>string[16]</c> or
        /// <c>ARRAY[0..9] OF REAL</c>, as Control Expert writes them. Arrays may have several dimensions and up to 65536 elements.
        /// </summary>
        public static VariableType ParseDataType(string text)
        {
            return ParseDataType(text, SchneiderTool.ControlExpert);
        }

        /// <summary>
        /// Reads a data type in IEC 61131-3 notation as the given tool stores it: Control Expert stores <c>DATE</c>,
        /// <c>TOD</c> and <c>DT</c> BCD-coded, Machine Expert as 32-bit counts of seconds or milliseconds.
        /// </summary>
        public static VariableType ParseDataType(string text, SchneiderTool tool)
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
                if (!TrySplitArray(type, out string dimensions, out string elementType))
                {
                    result.Problem = "array " + type + " that cannot be read";
                    return result;
                }

                string problem = ParseBounds(dimensions, out int[][] bounds, out long elements);
                if (problem != null)
                {
                    result.Problem = problem;
                    return result;
                }

                if (TrySplitArray(elementType, out _, out _))
                {
                    result.Problem = "array of arrays " + type + "; declare it with several dimensions instead";
                    return result;
                }

                result.LowerBound = bounds[0][0];
                result.ElementCount = (int)elements;
                result.Bounds = bounds;
                result.Dimensions = dimensions;
                type = elementType;
            }

            string key = type.ToUpperInvariant();
            int length = key.IndexOfAny(new[] { '[', '(' });
            if (length > 0)
            {
                key = key.Substring(0, length).Trim();
            }

            if (s_types.TryGetValue(key, out ElementaryType elementary)
                || (tool == SchneiderTool.MachineExpert && s_machineExpertDateTypes.TryGetValue(key, out elementary)))
            {
                result.Type = elementary;
                return result;
            }

            result.Problem = s_unsupportedTypes.TryGetValue(key, out string reason) ? type + ": " + reason : type + ": " + DerivedReason;
            result.LowerBound = null;
            result.ElementCount = null;
            result.Bounds = null;
            result.Dimensions = null;
            return result;
        }

        /// <summary>Splits <c>ARRAY[0..9] OF INT</c> into its dimensions and element type; false when it is no array.</summary>
        private static bool TrySplitArray(string type, out string dimensions, out string elementType)
        {
            dimensions = null;
            elementType = null;
            if (!type.StartsWith("ARRAY", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int open = type.IndexOf('[');
            int close = type.IndexOf(']');
            int of = type.IndexOf(" OF ", StringComparison.OrdinalIgnoreCase);
            if (open < 0 || close < open || of < close)
            {
                return false;
            }

            dimensions = type.Substring(open + 1, close - open - 1);
            elementType = type.Substring(of + 4).Trim();
            return true;
        }

        /// <summary>Reads array dimensions such as <c>0..1, 1..3</c>; returns why they cannot be read, or null.</summary>
        private static string ParseBounds(string dimensions, out int[][] bounds, out long elements)
        {
            string[] parts = dimensions.Split(',');
            bounds = new int[parts.Length][];
            elements = 1;
            for (int i = 0; i < parts.Length; i++)
            {
                string[] limits = parts[i].Split(new[] { ".." }, StringSplitOptions.None);
                if (limits.Length != 2
                    || !int.TryParse(limits[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int lower)
                    || !int.TryParse(limits[1].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int upper)
                    || upper < lower)
                {
                    bounds = null;
                    return "array with dimensions [" + dimensions + "] that cannot be read";
                }

                bounds[i] = new[] { lower, upper };
                elements *= (long)upper - lower + 1;
                if (elements > ushort.MaxValue + 1L)
                {
                    bounds = null;
                    return "array with dimensions [" + dimensions + "], more elements than the 65536 Modbus addresses";
                }
            }

            return null;
        }

        /// <summary>
        /// The type of a structure member: its <c>modv:type</c> and size in bytes. Inside a structure every value takes
        /// its natural size, so a BOOL is one byte and 8-bit types can be read.
        /// </summary>
        private static bool TryGetFieldType(string key, SchneiderTool tool, out string fieldType, out int size)
        {
            switch (key)
            {
                case "BYTE":
                case "USINT":
                    fieldType = "xsd:unsignedByte";
                    size = 1;
                    return true;
                case "SINT":
                    fieldType = "xsd:byte";
                    size = 1;
                    return true;
                case "EBOOL":
                    fieldType = null;
                    size = 0;
                    return false;
            }

            if (s_types.TryGetValue(key, out ElementaryType elementary)
                || (tool == SchneiderTool.MachineExpert && s_machineExpertDateTypes.TryGetValue(key, out elementary)))
            {
                fieldType = (string)JToken.FromObject(elementary.ModbusType);
                size = elementary.Registers == 0 ? 1 : elementary.Registers * 2;
                return true;
            }

            fieldType = null;
            size = 0;
            return false;
        }

        private static long Align(long offset, int alignment)
        {
            return (offset + alignment - 1) / alignment * alignment;
        }

        /// <summary>
        /// Reads the data types of a PLCopen XML export: structures, and enumerations, subranges and aliases as the type
        /// they stand for.
        /// </summary>
        private static TypeLibrary ReadPlcOpenDataTypes(XElement root)
        {
            TypeLibrary library = new TypeLibrary(SchneiderTool.MachineExpert);
            foreach (XElement dataType in root.Descendants().Where(e => e.Name.LocalName == "dataType"))
            {
                string name = (string)dataType.Attribute("name") ?? string.Empty;
                XElement baseType = dataType.Elements().FirstOrDefault(e => e.Name.LocalName == "baseType");
                XElement definition = baseType?.Elements().FirstOrDefault();
                if (name.Length == 0 || definition == null)
                {
                    continue;
                }

                switch (definition.Name.LocalName)
                {
                    case "struct":
                        library.AddStructure(
                            name,
                            definition.Elements().Where(e => e.Name.LocalName == "variable").Select(m => new Member(
                                (string)m.Attribute("name") ?? string.Empty,
                                PlcOpenTypeName(m.Elements().FirstOrDefault(e => e.Name.LocalName == "type")),
                                Documentation(m))));
                        break;
                    case "enum":
                        // An enumeration is stored as its base type, INT unless it declares another.
                        XElement enumBase = definition.Elements().FirstOrDefault(e => e.Name.LocalName == "baseType");
                        library.AddAlias(name, enumBase != null && enumBase.HasElements ? PlcOpenTypeName(enumBase) : "INT");
                        break;
                    case "subrangeSigned":
                    case "subrangeUnsigned":
                        library.AddAlias(name, PlcOpenTypeName(definition.Elements().FirstOrDefault(e => e.Name.LocalName == "baseType")));
                        break;
                    default:
                        library.AddAlias(name, PlcOpenTypeName(baseType));
                        break;
                }
            }

            return library;
        }

        private static string Documentation(XElement element)
        {
            XElement documentation = element.Elements().FirstOrDefault(e => e.Name.LocalName == "documentation");
            return documentation == null ? string.Empty : CollapseWhitespace(documentation.Value);
        }

        /// <summary>A member of a structure as an export declares it.</summary>
        private sealed class Member
        {
            public Member(string name, string typeText, string comment)
            {
                Name = name;
                TypeText = typeText;
                Comment = comment ?? string.Empty;
            }

            public string Name { get; }

            public string TypeText { get; }

            public string Comment { get; }
        }

        /// <summary>How a data type is laid out in the memory of the controller.</summary>
        private sealed class Shape
        {
            /// <summary>Why the type cannot be laid out; null when it can.</summary>
            public string Problem { get; set; }

            /// <summary>The <c>modv:type</c> of an elementary type; null for a structure.</summary>
            public string FieldType { get; set; }

            /// <summary>The <c>modv:length</c> of a string, in bytes.</summary>
            public long? Length { get; set; }

            /// <summary>The <c>modv:structureDefinition</c> of a structure; null for an elementary type.</summary>
            public JObject Structure { get; set; }

            /// <summary>The size of one element in bytes, including the padding of a structure.</summary>
            public long Size { get; set; }

            public int Alignment { get; set; }

            /// <summary>The number of elements of an array, over all its dimensions; null for a single value.</summary>
            public long? ElementCount { get; set; }

            public static Shape Fail(string problem)
            {
                return new Shape { Problem = problem };
            }

            public Shape WithElementCount(long count)
            {
                return new Shape { FieldType = FieldType, Length = Length, Structure = Structure, Size = Size, Alignment = Alignment, ElementCount = count };
            }
        }

        /// <summary>
        /// The data types an export declares, laid out the way the controller stores them. Machine Expert (CODESYS on ARM)
        /// aligns every value to its size, up to 8 bytes, and stores <c>STRING(n)</c> in n + 1 bytes; Control Expert on
        /// M340 and M580 aligns 16-bit values to even and 32-bit values to multiples of 4 bytes, and stores
        /// <c>string[n]</c> in n bytes. A structure is aligned to its most strictly aligned member and padded to a
        /// multiple of that alignment.
        /// </summary>
        private sealed class TypeLibrary
        {
            private readonly SchneiderTool _tool;
            private readonly Dictionary<string, Tuple<string, List<Member>>> _structures = new Dictionary<string, Tuple<string, List<Member>>>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, string> _aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, Shape> _built = new Dictionary<string, Shape>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _building = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public TypeLibrary(SchneiderTool tool)
            {
                _tool = tool;
            }

            private int MaxAlignment => _tool == SchneiderTool.MachineExpert ? 8 : 4;

            public void AddStructure(string name, IEnumerable<Member> members)
            {
                name = name.Trim();
                if (name.Length > 0 && !_structures.ContainsKey(name) && !_aliases.ContainsKey(name))
                {
                    _structures.Add(name, Tuple.Create(name, members.ToList()));
                }
            }

            public void AddAlias(string name, string typeText)
            {
                name = name.Trim();
                if (name.Length > 0 && !string.IsNullOrWhiteSpace(typeText) && !_structures.ContainsKey(name) && !_aliases.ContainsKey(name))
                {
                    _aliases.Add(name, typeText);
                }
            }

            /// <summary>Replaces an enumeration or alias, also as the element type of an array, by the type it stands for.</summary>
            public string ExpandAliases(string dataType)
            {
                return ExpandAliases(CollapseWhitespace(dataType), 0);
            }

            /// <summary>Lays out a structure the export declares, or an array of one; null for any other data type.</summary>
            public Shape ResolveStructure(string dataType)
            {
                string text = CollapseWhitespace(dataType);
                string element = TrySplitArray(text, out _, out string elementType) ? elementType : text;
                return _structures.ContainsKey(element) ? Resolve(text, 0) : null;
            }

            private string ExpandAliases(string text, int depth)
            {
                if (depth > MaxTypeDepth)
                {
                    return text;
                }

                if (TrySplitArray(text, out string dimensions, out string elementType))
                {
                    string expanded = ExpandAliases(elementType, depth + 1);
                    return TrySplitArray(expanded, out _, out _) ? text : "ARRAY[" + dimensions + "] OF " + expanded;
                }

                return _aliases.TryGetValue(text, out string alias) ? ExpandAliases(CollapseWhitespace(alias), depth + 1) : text;
            }

            private Shape Resolve(string text, int depth)
            {
                if (depth > MaxTypeDepth)
                {
                    return Shape.Fail("data types nested more than " + MaxTypeDepth.ToString(CultureInfo.InvariantCulture) + " levels deep");
                }

                text = CollapseWhitespace(text);
                if (TrySplitArray(text, out string dimensions, out string elementType))
                {
                    string problem = ParseBounds(dimensions, out _, out long count);
                    if (problem != null)
                    {
                        return Shape.Fail(problem);
                    }

                    Shape element = Resolve(elementType, depth + 1);
                    if (element.Problem != null)
                    {
                        return element;
                    }

                    return element.ElementCount.HasValue
                        ? Shape.Fail("array of arrays " + text + "; declare it with several dimensions instead")
                        : element.WithElementCount(count);
                }

                string key = text.ToUpperInvariant();
                int bracket = key.IndexOfAny(new[] { '[', '(' });
                string baseKey = bracket > 0 ? key.Substring(0, bracket).Trim() : key;
                if (baseKey == "STRING")
                {
                    int characters = _tool == SchneiderTool.MachineExpert ? 80 : 16;
                    if (bracket > 0)
                    {
                        int close = key.IndexOfAny(new[] { ']', ')' }, bracket);
                        if (close < 0
                            || !int.TryParse(key.Substring(bracket + 1, close - bracket - 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out characters)
                            || characters < 1)
                        {
                            return Shape.Fail("string " + text + " that cannot be read");
                        }
                    }

                    long bytes = _tool == SchneiderTool.MachineExpert ? characters + 1L : characters;
                    return new Shape { FieldType = "xsd:string", Length = bytes, Size = bytes, Alignment = 1 };
                }

                if (baseKey == "EBOOL")
                {
                    return Shape.Fail(EBoolMemberReason);
                }

                if (TryGetFieldType(baseKey, _tool, out string fieldType, out int size))
                {
                    return new Shape { FieldType = fieldType, Size = size, Alignment = Math.Min(size, MaxAlignment) };
                }

                if (_aliases.TryGetValue(text, out string alias))
                {
                    return Resolve(alias, depth + 1);
                }

                if (_structures.TryGetValue(text, out Tuple<string, List<Member>> structure))
                {
                    return BuildStructure(structure.Item1, structure.Item2, depth);
                }

                if (baseKey == "WSTRING")
                {
                    return Shape.Fail("WSTRING member, which the Modbus binding has no type for");
                }

                return Shape.Fail(text + ": " + (s_unsupportedTypes.TryGetValue(baseKey, out string reason) ? reason : DerivedReason));
            }

            private Shape BuildStructure(string name, List<Member> members, int depth)
            {
                if (_built.TryGetValue(name, out Shape built))
                {
                    return built;
                }

                if (!_building.Add(name))
                {
                    return Shape.Fail(name + " contains itself");
                }

                try
                {
                    JArray fields = new JArray();
                    long offset = 0;
                    int alignment = 1;
                    foreach (Member member in members)
                    {
                        Shape shape = Resolve(member.TypeText, depth + 1);
                        if (shape.Problem != null)
                        {
                            return Remember(name, Shape.Fail(name + "." + member.Name + ": " + shape.Problem));
                        }

                        offset = Align(offset, shape.Alignment);
                        JObject field = new JObject { { "modv:name", member.Name } };
                        if (shape.Structure != null)
                        {
                            field.Add("modv:structureDefinition", shape.Structure);
                        }
                        else
                        {
                            field.Add("modv:type", shape.FieldType);
                        }

                        field.Add("modv:byteOffset", offset);
                        if (shape.Length.HasValue)
                        {
                            field.Add("modv:length", shape.Length.Value);
                        }

                        if (shape.ElementCount.HasValue)
                        {
                            field.Add("modv:elementCount", shape.ElementCount.Value);
                        }

                        if (member.Comment.Length > 0)
                        {
                            field.Add("description", member.Comment);
                        }

                        fields.Add(field);
                        offset += shape.Size * (shape.ElementCount ?? 1);
                        alignment = Math.Max(alignment, shape.Alignment);
                    }

                    if (fields.Count == 0)
                    {
                        return Remember(name, Shape.Fail(name + " has no members"));
                    }

                    long size = Align(offset, alignment);
                    JObject definition = new JObject
                    {
                        { "modv:typeName", name },
                        { "modv:byteSize", size },
                        { "modv:fields", fields }
                    };

                    return Remember(name, new Shape { Structure = definition, Size = size, Alignment = alignment });
                }
                finally
                {
                    _building.Remove(name);
                }
            }

            private Shape Remember(string name, Shape shape)
            {
                _built[name] = shape;
                return shape;
            }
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
                    string length = (string)element.Attribute("length");
                    return element.Name.LocalName.ToUpperInvariant() + (string.IsNullOrEmpty(length) ? string.Empty : "(" + length + ")");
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
