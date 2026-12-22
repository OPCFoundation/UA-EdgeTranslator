namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Runtime.Serialization;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Form vocabulary of the W3C WoT MC protocol binding
    /// (https://w3c.github.io/wot-binding-templates/bindings/protocols/mc/),
    /// prefix <c>mcv</c>, namespace <see cref="BindingNamespace"/>.
    /// <para>
    /// A form addresses one value by the device address in its <c>href</c>, such as
    /// <c>./D100:INT</c>, or by the explicit terms <c>mcv:device</c> and
    /// <c>mcv:deviceNumber</c>. Forms written before the binding (<c>D100?4</c> hrefs
    /// with an XSD <c>type</c> and <c>pollingTime</c>) are still read: the legacy terms
    /// are mapped onto the binding terms when the form is deserialized.
    /// </para>
    /// </summary>
    public class McForm
    {
        /// <summary>The provisional namespace of the binding vocabulary.</summary>
        public const string BindingNamespace = "https://www.w3.org/2026/wot/mc";

        /// <summary>The conventional prefix of the binding vocabulary.</summary>
        public const string Prefix = "mcv";

        /// <summary>The prefix of the vocabulary in drafts of the binding, whose terms are read as the binding terms.</summary>
        public const string DraftPrefix = "mcpv";

        /// <summary>The only content type the binding allows.</summary>
        public const string OctetStream = "application/octet-stream";

        /// <summary>The polling interval when <c>mcv:pollingTime</c> is absent, in milliseconds.</summary>
        public const long DefaultPollingTime = 1000;

        /// <summary>The response timeout when <c>mcv:timeout</c> is absent, in milliseconds.</summary>
        public const long DefaultTimeout = 5000;

        /// <summary>
        /// The most words a single Batch Read or Batch Write request transfers on any series; see
        /// <see cref="McSettings.MaxWords"/> for the limit of a controller.
        /// </summary>
        public const int MaxWords = 960;

        /// <summary>
        /// The most bits a single Batch Read or Batch Write request transfers on any series; see
        /// <see cref="McSettings.MaxBits"/> for the limit of a controller.
        /// </summary>
        public const int MaxBits = 7168;

        /// <summary>The unit of the monitoring timer, in milliseconds.</summary>
        public const int MonitoringTimerUnit = 250;

        public const string ReadProperty = "readproperty";
        public const string WriteProperty = "writeproperty";
        public const string ObserveProperty = "observeproperty";
        public const string UnobserveProperty = "unobserveproperty";

        public const string BatchRead = "BatchRead";
        public const string BatchWrite = "BatchWrite";

        [JsonProperty("href")]
        public string Href { get; set; }

        /// <summary>The WoT operations of the form, written as a string or an array of strings.</summary>
        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(McOpConverter))]
        public string[] Op { get; set; }

        /// <summary>Media type of the payload; the binding requires <c>application/octet-stream</c>.</summary>
        [JsonProperty("contentType", NullValueHandling = NullValueHandling.Ignore)]
        public string ContentType { get; set; }

        /// <summary>MC protocol data type, such as <c>mcv:INT</c>.</summary>
        [JsonProperty("mcv:type", NullValueHandling = NullValueHandling.Ignore)]
        public string Type { get; set; }

        /// <summary>MC protocol command of the form; the default commands of the operations apply when absent.</summary>
        [JsonProperty("mcv:service", NullValueHandling = NullValueHandling.Ignore)]
        public string Service { get; set; }

        /// <summary>Requested polling interval for observeproperty, in milliseconds.</summary>
        [JsonProperty("mcv:pollingTime", NullValueHandling = NullValueHandling.Ignore)]
        public long? PollingTime { get; set; }

        /// <summary>Maximum time to wait for the controller response, in milliseconds.</summary>
        [JsonProperty("mcv:timeout", NullValueHandling = NullValueHandling.Ignore)]
        public long? Timeout { get; set; }

        /// <summary>Device of the explicit address, such as <c>D</c>.</summary>
        [JsonProperty("mcv:device", NullValueHandling = NullValueHandling.Ignore)]
        public string Device { get; set; }

        /// <summary>Numeric value of the first device number of the explicit address.</summary>
        [JsonProperty("mcv:deviceNumber", NullValueHandling = NullValueHandling.Ignore)]
        public long? DeviceNumber { get; set; }

        /// <summary>Declared length of a STRING value, in bytes, or of a WSTRING value, in UTF-16 code units.</summary>
        [JsonProperty("mcv:length", NullValueHandling = NullValueHandling.Ignore)]
        public long? Length { get; set; }

        /// <summary>Factor applied to the controller value: value = raw * scale + offset.</summary>
        [JsonProperty("mcv:scale", NullValueHandling = NullValueHandling.Ignore)]
        public double? Scale { get; set; }

        /// <summary>Summand applied after <see cref="Scale"/>.</summary>
        [JsonProperty("mcv:offset", NullValueHandling = NullValueHandling.Ignore)]
        public double? Offset { get; set; }

        /// <summary>The number of elements of a one-dimensional array transferred as a whole.</summary>
        [JsonProperty("mcv:elementCount", NullValueHandling = NullValueHandling.Ignore)]
        public long? ElementCount { get; set; }

        /// <summary>The layout of a structure transferred as a whole, used instead of <see cref="Type"/>.</summary>
        [JsonProperty("mcv:structureDefinition", NullValueHandling = NullValueHandling.Ignore)]
        public McStructureDefinition StructureDefinition { get; set; }

        /// <summary>True when the form transfers a structure or an array of structures.</summary>
        [JsonIgnore]
        public bool IsStructure => StructureDefinition != null;

        /// <summary>The type of the value for messages: the data type term, or the name of the structure.</summary>
        [JsonIgnore]
        public string TypeLabel => IsStructure ? StructureDefinition.TypeName : Type;

        // Legacy terms, read but never written.

        private string _legacyType;

        [JsonProperty("type")]
        private string LegacyType { set => _legacyType = value; }

        [JsonProperty("pollingTime")]
        private long? LegacyPollingTime { set => PollingTime = PollingTime ?? value; }

        /// <summary>True when the form names its type only with the XSD <c>type</c> of the forms written before the binding.</summary>
        [JsonIgnore]
        public bool IsLegacy { get; private set; }

        /// <summary>Why a legacy form cannot be mapped onto the binding, or null.</summary>
        [JsonIgnore]
        public string LegacyProblem { get; private set; }

        /// <summary>
        /// A legacy form named the device in its href, the coarse XSD <c>type</c> and the size of
        /// the value in bytes after a <c>?</c> ("D100?4"); once the form is read the device becomes
        /// the explicit address and the matching MC protocol type is used.
        /// </summary>
        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            if (Type != null || string.IsNullOrWhiteSpace(_legacyType))
            {
                return;
            }

            IsLegacy = true;
            string href = Href ?? string.Empty;
            int query = href.IndexOf('?');
            string path = query >= 0 ? href.Substring(0, query) : href;
            long? byteCount = null;
            if (query >= 0)
            {
                if (!long.TryParse(href.Substring(query + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long count) || count < 1)
                {
                    LegacyProblem = $"The byte count after '?' in the href {href} must be a positive number.";
                    return;
                }

                byteCount = count;
            }

            string problem = McAddress.TryParseLegacy(path, out McDevice device, out uint number);
            if (problem != null)
            {
                LegacyProblem = problem;
                return;
            }

            int colon = _legacyType.IndexOf(':');
            string xsdType = (colon >= 0 ? _legacyType.Substring(colon + 1) : _legacyType).Trim().ToLowerInvariant();
            McDataType type;
            switch (xsdType)
            {
                case "float":
                case "double":
                    if (byteCount.HasValue && byteCount.Value != 4 && byteCount.Value != 8)
                    {
                        LegacyProblem = $"{byteCount} bytes hold no {_legacyType} value; use 4 for mcv:REAL or 8 for mcv:LREAL.";
                        return;
                    }

                    type = (byteCount ?? (xsdType == "double" ? 8 : 4)) == 8 ? McDataType.LREAL : McDataType.REAL;
                    break;
                case "boolean":
                    if (!device.IsBit)
                    {
                        LegacyProblem = $"The word device {device.Name} holds no xsd:boolean; address a bit device, or read the word with mcv:type mcv:WORD.";
                        return;
                    }

                    type = McDataType.BOOL;
                    break;
                case "integer":
                case "int":
                case "long":
                case "short":
                    switch (byteCount ?? 4)
                    {
                        case 2: type = McDataType.INT; break;
                        case 4: type = McDataType.DINT; break;
                        default:
                            LegacyProblem = $"{byteCount} bytes hold no {_legacyType} value; use 2 for mcv:INT or 4 for mcv:DINT.";
                            return;
                    }

                    break;
                case "string":
                    if (!byteCount.HasValue || byteCount.Value < 2)
                    {
                        LegacyProblem = $"The legacy string {href} needs its size in bytes including the terminating zero after '?', for example {path}?21.";
                        return;
                    }

                    type = McDataType.STRING;
                    Length = Length ?? byteCount.Value - 1;
                    break;
                default:
                    LegacyProblem = $"The type {_legacyType} is not supported.";
                    return;
            }

            Type = McDataTypes.ToTerm(type);
            ContentType = ContentType ?? OctetStream;
            Device = Device ?? device.Name;
            DeviceNumber = DeviceNumber ?? number;
            Href = path;
        }

        /// <summary>The parsed <see cref="Type"/>, or null when it names no supported type.</summary>
        [JsonIgnore]
        public McDataType? DataType => McDataTypes.TryParse(Type, out McDataType type) ? type : (McDataType?)null;

        /// <summary>The polling interval, with the driver default when none is given.</summary>
        [JsonIgnore]
        public long EffectivePollingTime => PollingTime.HasValue && PollingTime.Value > 0 ? PollingTime.Value : DefaultPollingTime;

        /// <summary>The response timeout, with the driver default when none is given.</summary>
        [JsonIgnore]
        public long EffectiveTimeout => Timeout.HasValue && Timeout.Value > 0 ? Timeout.Value : DefaultTimeout;

        /// <summary>The monitoring timer of the requests of the form: the timeout rounded up to units of 250 ms.</summary>
        [JsonIgnore]
        public ushort MonitoringTimer => (ushort)Math.Min(ushort.MaxValue, (EffectiveTimeout + MonitoringTimerUnit - 1) / MonitoringTimerUnit);

        /// <summary>True when <c>mcv:scale</c> or <c>mcv:offset</c> changes the value.</summary>
        [JsonIgnore]
        public bool HasValueConversion => (Scale.HasValue && Scale.Value != 1.0) || (Offset.HasValue && Offset.Value != 0.0);

        /// <summary>True when the form names the operation <paramref name="op"/>.</summary>
        public bool HasOp(string op)
        {
            return Op != null && Array.IndexOf(Op, op) >= 0;
        }

        /// <summary>
        /// Renames the terms of drafts of the binding, prefixed <c>mcpv</c>, to the binding terms prefixed <c>mcv</c>,
        /// in the member names and string values of <paramref name="token"/> and its descendants, in place.
        /// A binding term wins over its draft spelling.
        /// </summary>
        public static void UpgradeDraftTerms(JToken token)
        {
            switch (token)
            {
                case JObject json:
                    foreach (JProperty property in json.Properties().ToList())
                    {
                        UpgradeDraftTerms(property.Value);
                        string name = UpgradeDraftTerm(property.Name);
                        if (name == property.Name)
                        {
                            continue;
                        }

                        if (json.ContainsKey(name))
                        {
                            property.Remove();
                        }
                        else
                        {
                            property.Replace(new JProperty(name, property.Value));
                        }
                    }

                    break;
                case JArray array:
                    foreach (JToken item in array)
                    {
                        UpgradeDraftTerms(item);
                    }

                    break;
                case JValue value when value.Type == JTokenType.String:
                    value.Value = UpgradeDraftTerm((string)value.Value);
                    break;
            }
        }

        /// <summary>The binding term of a draft term such as <c>mcpv:INT</c>; any other text is returned unchanged.</summary>
        public static string UpgradeDraftTerm(string term)
        {
            return (term != null) && term.StartsWith(DraftPrefix + ":", StringComparison.Ordinal) ? Prefix + term.Substring(DraftPrefix.Length) : term;
        }

        /// <summary>
        /// Resolves the address of the form: the explicit terms, which take precedence,
        /// and the address in <c>href</c>, whose device numbers are read in the notation of
        /// <paramref name="series"/>. Returns null on success, otherwise the reason the form
        /// must be rejected.
        /// </summary>
        public string TryResolveAddress(McSeries series, out McAddress address)
        {
            address = null;

            string text = McAddress.FromHref(Href);
            if (text == null)
            {
                return $"The href {Href} is not an mc URI.";
            }

            int? count = ElementCount.HasValue ? (int)Math.Min(Math.Max(ElementCount.Value, 1), int.MaxValue) : (int?)null;

            // with the explicit terms the href may only name the form target, as in "TankLevel"
            McAddress fromHref = null;
            if (text.IndexOf(':') >= 0)
            {
                if (IsStructure)
                {
                    return $"The href {Href} names a data type, but a structure is addressed by its first device alone, as in ./D2000.";
                }

                string problem = McAddress.TryParse(text, series, out fromHref);
                if (problem != null)
                {
                    return problem;
                }
            }
            else if (IsStructure && (Device == null) && (text.Length > 0))
            {
                string problem = McAddress.TryParseDevice(text, series, out McDevice hrefDevice, out uint hrefNumber);
                if (problem != null)
                {
                    return $"The href {Href} names no device such as ./D2000, and the form has no mcv:device and mcv:deviceNumber ({problem})";
                }

                fromHref = new McAddress(hrefDevice, hrefNumber, StructureDefinition, count);
            }

            McDataType? type = DataType;
            if (DeviceNumber.HasValue && Device == null)
            {
                return "mcv:deviceNumber requires mcv:device.";
            }

            if (Device == null)
            {
                if (fromHref == null)
                {
                    return IsStructure
                        ? $"The href {Href} names no device such as ./D2000, and the form has no mcv:device and mcv:deviceNumber."
                        : $"The href {Href} names no device address such as ./D100:INT, and the form has no mcv:device and mcv:deviceNumber.";
                }

                if (IsStructure)
                {
                    address = fromHref;
                    return null;
                }

                string mismatch = Mismatch(fromHref, type);
                if (mismatch != null)
                {
                    return mismatch;
                }

                address = new McAddress(fromHref.Device, fromHref.Number, fromHref.Type, fromHref.Length ?? (int?)Length, count);
                return null;
            }

            if (!McDevice.TryGet(Device, out McDevice device))
            {
                return $"The device {Device} is not supported; the binding defines {McDevice.Names}.";
            }

            if (!DeviceNumber.HasValue)
            {
                return "mcv:deviceNumber is required when mcv:device is present.";
            }

            if (DeviceNumber.Value < 0 || DeviceNumber.Value > uint.MaxValue)
            {
                return "mcv:deviceNumber must be an unsignedInt value.";
            }

            if (DeviceNumber.Value > McDevice.MaxNumber)
            {
                return $"The device number {DeviceNumber} exceeds {McDevice.MaxNumber}, the highest device number of the Q/L format of the device commands.";
            }

            if (IsStructure)
            {
                address = new McAddress(device, (uint)DeviceNumber.Value, StructureDefinition, count);
                return null;
            }

            if (!type.HasValue)
            {
                return "mcv:type is required.";
            }

            if (McDataTypes.IsString(type.Value) && !Length.HasValue)
            {
                return "mcv:length is required for a string addressed with mcv:device and mcv:deviceNumber.";
            }

            if (fromHref != null)
            {
                if (fromHref.Device != device || fromHref.Number != DeviceNumber.Value)
                {
                    return $"The explicit terms mcv:device and mcv:deviceNumber and the href address {fromHref.ToString(series)} describe different locations.";
                }

                string mismatch = Mismatch(fromHref, type);
                if (mismatch != null)
                {
                    return mismatch;
                }
            }

            address = new McAddress(device, (uint)DeviceNumber.Value, type.Value, (int?)Length, count);
            return null;
        }

        private string Mismatch(McAddress fromHref, McDataType? type)
        {
            if (type.HasValue && fromHref.Type != type.Value)
            {
                return $"The href names the type {fromHref.Type}, but mcv:type is {Type}.";
            }

            if (Length.HasValue && fromHref.Length.HasValue && Length.Value != fromHref.Length.Value)
            {
                return $"The href declares the length {fromHref.Length}, but mcv:length is {Length}.";
            }

            return null;
        }

        /// <summary>
        /// Checks the form against every normative rule of the binding, for a controller described by
        /// <paramref name="settings"/> (the defaults of the binding when null).
        /// Returns null when the form is valid, otherwise the reason.
        /// </summary>
        public string Validate(McSettings settings = null)
        {
            settings = settings ?? new McSettings();

            if (string.IsNullOrWhiteSpace(Href))
            {
                return "href is required.";
            }

            if (LegacyProblem != null)
            {
                return LegacyProblem;
            }

            if (Op == null || Op.Length == 0)
            {
                return "op is required.";
            }

            foreach (string op in Op)
            {
                if (op != ReadProperty && op != WriteProperty && op != ObserveProperty && op != UnobserveProperty)
                {
                    return $"The operation {op} has no MC protocol mapping; the binding maps readproperty, writeproperty, observeproperty and unobserveproperty.";
                }
            }

            if (HasOp(UnobserveProperty) && !HasOp(ObserveProperty))
            {
                return "A form with unobserveproperty must also carry observeproperty.";
            }

            if (ContentType != OctetStream)
            {
                return $"contentType must be {OctetStream}.";
            }

            McDataType? type = null;
            if (IsStructure)
            {
                if (Type != null)
                {
                    return "A form carries exactly one of mcv:type and mcv:structureDefinition.";
                }

                string structureProblem = StructureDefinition.Validate();
                if (structureProblem != null)
                {
                    return structureProblem;
                }

                if (Length.HasValue || Scale.HasValue || Offset.HasValue)
                {
                    return "A form with mcv:structureDefinition must not carry mcv:length, mcv:scale or mcv:offset.";
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(Type))
                {
                    return "mcv:type or mcv:structureDefinition is required.";
                }

                if (!DataType.HasValue)
                {
                    return $"The MC protocol type {Type} is not supported; the binding defines {string.Join(", ", McDataTypes.All.Select(McDataTypes.ToTerm))}.";
                }

                type = DataType.Value;
            }

            if (ElementCount.HasValue && ElementCount.Value < 1)
            {
                return "mcv:elementCount must be a positive integer.";
            }

            if (ElementCount.HasValue && ElementCount.Value > MaxBits)
            {
                return $"An array of {ElementCount} elements does not fit in a single Batch Read or Batch Write request; the binding does not split values.";
            }

            if (Scale.HasValue && Scale.Value == 0.0)
            {
                return "mcv:scale must not be zero.";
            }

            if ((Scale.HasValue && (double.IsNaN(Scale.Value) || double.IsInfinity(Scale.Value)))
                || (Offset.HasValue && (double.IsNaN(Offset.Value) || double.IsInfinity(Offset.Value))))
            {
                return "mcv:scale and mcv:offset must be finite numbers.";
            }

            if (!IsUnsignedInt(PollingTime) || !IsUnsignedInt(Timeout))
            {
                return "mcv:pollingTime and mcv:timeout must be unsignedInt values.";
            }

            if (Length.HasValue && type.HasValue)
            {
                if (Length.Value < 1)
                {
                    return "mcv:length must be a positive integer.";
                }

                if (!McDataTypes.IsString(type.Value))
                {
                    return "mcv:length applies only to mcv:STRING and mcv:WSTRING.";
                }
            }

            string serviceProblem = ValidateService();
            if (serviceProblem != null)
            {
                return serviceProblem;
            }

            string addressProblem = TryResolveAddress(settings.Series, out McAddress address);
            if (addressProblem != null)
            {
                return addressProblem;
            }

            if (!address.Device.IsAvailableOn(settings.Series))
            {
                return $"Controllers of the {McSettings.SeriesName(settings.Series)} series do not support the device {address.Device.Name}.";
            }

            if (type.HasValue && McDataTypes.IsString(type.Value) && !address.Length.HasValue)
            {
                return $"A {Type} needs its declared length, in the href as in D300:{type}(20) or with mcv:length.";
            }

            string what = ElementCount.HasValue ? $"An array of {ElementCount} {TypeLabel}" : $"A {TypeLabel}";
            if (address.IsBit)
            {
                if (!address.Device.IsBit)
                {
                    return $"The word device {address.Device.Name} holds no mcv:BOOL; a mcv:BOOL must be addressed in a bit device.";
                }

                if (address.Count > settings.MaxBits)
                {
                    return $"{what} of {address.Count} bits does not fit in a single Batch Read or Batch Write request of at most {settings.MaxBits} bits {settings.LimitContext}; the binding does not split values.";
                }
            }
            else if (address.WordCount > settings.MaxWords)
            {
                return $"{what} of {address.WordCount} words does not fit in a single Batch Read or Batch Write request of at most {settings.MaxWords} words {settings.LimitContext}; the binding does not split values.";
            }

            long last = address.LastDeviceNumber;
            long highest = settings.HighestDeviceNumber(address.Device);
            if (last > highest)
            {
                string notation = settings.IsAscii ? " in the six characters of ASCII code" : string.Empty;
                return $"The value at {address.ToString(settings.Series)} ends at device number {address.Device.FormatNumber((uint)Math.Min(last, uint.MaxValue), settings.Series)}, beyond the highest device number{notation}, {address.Device.FormatNumber((uint)highest, settings.Series)}.";
            }

            if (HasValueConversion && (!type.HasValue || !McDataTypes.IsNumeric(type.Value)))
            {
                return $"mcv:scale and mcv:offset do not apply to {Type}.";
            }

            return null;
        }

        private string ValidateService()
        {
            if (Service == null)
            {
                return null;
            }

            string[] allowed;
            switch (Service)
            {
                case BatchRead:
                    allowed = new[] { ReadProperty, ObserveProperty, UnobserveProperty };
                    break;
                case BatchWrite:
                    allowed = new[] { WriteProperty };
                    break;
                default:
                    return $"Unknown mcv:service {Service}; the binding defines BatchRead and BatchWrite.";
            }

            foreach (string op in Op)
            {
                if (Array.IndexOf(allowed, op) < 0)
                {
                    return $"mcv:service {Service} does not perform the operation {op}.";
                }
            }

            return null;
        }

        private static bool IsUnsignedInt(long? value)
        {
            return !value.HasValue || (value.Value >= 0 && value.Value <= uint.MaxValue);
        }

        /// <summary>Applies <c>mcv:scale</c> and <c>mcv:offset</c> to a value read from the controller.</summary>
        public object ToApplicationValue(object raw)
        {
            if (raw == null || !HasValueConversion)
            {
                return raw;
            }

            return Convert.ToDouble(raw, CultureInfo.InvariantCulture) * (Scale ?? 1.0) + (Offset ?? 0.0);
        }

        /// <summary>
        /// Applies the inverse conversion to a value written by the application,
        /// rounding to the nearest representable value of the declared type.
        /// </summary>
        public object ToControllerValue(object value)
        {
            if (value == null || !HasValueConversion || !DataType.HasValue)
            {
                return value;
            }

            McDataType type = DataType.Value;
            double raw = (Convert.ToDouble(value, CultureInfo.InvariantCulture) - (Offset ?? 0.0)) / (Scale ?? 1.0);
            if (type == McDataType.REAL || type == McDataType.LREAL)
            {
                return raw;
            }

            raw = Math.Round(raw, MidpointRounding.AwayFromZero);
            McDataTypes.Range(type, out double min, out double max);
            return raw >= max ? max : raw <= min ? min : raw;
        }
    }

    /// <summary>The data types of the binding, named after the data types of GX Works3.</summary>
    public enum McDataType
    {
        BOOL,
        WORD,
        INT,
        UINT,
        DWORD,
        DINT,
        UDINT,
        REAL,
        LREAL,
        STRING,
        WSTRING,
        TIME
    }

    /// <summary>Sizes, ranges and vocabulary terms of the <see cref="McDataType"/> values.</summary>
    public static class McDataTypes
    {
        /// <summary>Every data type of the binding.</summary>
        public static IEnumerable<McDataType> All => (McDataType[])Enum.GetValues(typeof(McDataType));

        /// <summary>Parses a vocabulary term such as <c>mcv:INT</c>; the bare name <c>INT</c> is accepted too.</summary>
        public static bool TryParse(string term, out McDataType type)
        {
            type = default;
            if (string.IsNullOrWhiteSpace(term))
            {
                return false;
            }

            string name = McForm.UpgradeDraftTerm(term.Trim());
            if (name.StartsWith(McForm.Prefix + ":", StringComparison.Ordinal))
            {
                name = name.Substring(McForm.Prefix.Length + 1);
            }

            return name.Length > 0 && char.IsLetter(name[0]) && Enum.TryParse(name, false, out type) && Enum.IsDefined(typeof(McDataType), type);
        }

        /// <summary>The vocabulary term of a type, such as <c>mcv:INT</c>.</summary>
        public static string ToTerm(McDataType type)
        {
            return McForm.Prefix + ":" + type;
        }

        /// <summary>True for <c>mcv:STRING</c> and <c>mcv:WSTRING</c>.</summary>
        public static bool IsString(McDataType type)
        {
            return type == McDataType.STRING || type == McDataType.WSTRING;
        }

        /// <summary>True for the integer and floating point types, to which scale and offset apply.</summary>
        public static bool IsNumeric(McDataType type)
        {
            return type >= McDataType.WORD && type <= McDataType.LREAL;
        }

        /// <summary>The number of words a value occupies; zero for a <c>mcv:BOOL</c>, which occupies one bit.</summary>
        public static long WordCount(McDataType type, long length)
        {
            switch (type)
            {
                case McDataType.BOOL: return 0;
                case McDataType.WORD:
                case McDataType.INT:
                case McDataType.UINT: return 1;
                case McDataType.DWORD:
                case McDataType.DINT:
                case McDataType.UDINT:
                case McDataType.REAL:
                case McDataType.TIME: return 2;
                case McDataType.LREAL: return 4;
                case McDataType.STRING: return (length + 2) / 2;
                case McDataType.WSTRING: return length + 1;
                default: throw new ArgumentOutOfRangeException(nameof(type));
            }
        }

        /// <summary>The range of the integer types; the range of a double for the floating point types.</summary>
        public static void Range(McDataType type, out double min, out double max)
        {
            switch (type)
            {
                case McDataType.WORD:
                case McDataType.UINT: min = 0; max = ushort.MaxValue; break;
                case McDataType.INT: min = short.MinValue; max = short.MaxValue; break;
                case McDataType.DWORD:
                case McDataType.UDINT: min = 0; max = uint.MaxValue; break;
                case McDataType.DINT:
                case McDataType.TIME: min = int.MinValue; max = int.MaxValue; break;
                case McDataType.REAL: min = float.MinValue; max = float.MaxValue; break;
                default: min = double.MinValue; max = double.MaxValue; break;
            }
        }
    }

    /// <summary>
    /// A device of the binding: the part of the controller memory a device number refers to,
    /// whether it holds bits or words, the notation of its device numbers and its device code.
    /// </summary>
    public sealed class McDevice
    {
        /// <summary>The highest device number of the three-byte device number of the Q/L format.</summary>
        public const uint MaxNumber = 0xFFFFFF;

        private static readonly McDevice[] s_devices =
        {
            new McDevice("X", 0x9C, true, true),
            new McDevice("Y", 0x9D, true, true),
            new McDevice("M", 0x90, true, false),
            new McDevice("L", 0x92, true, false),
            new McDevice("F", 0x93, true, false),
            new McDevice("V", 0x94, true, false),
            new McDevice("B", 0xA0, true, true),
            new McDevice("S", 0x98, true, false),
            new McDevice("SM", 0x91, true, false),
            new McDevice("SB", 0xA1, true, true),
            new McDevice("DX", 0xA2, true, true),
            new McDevice("DY", 0xA3, true, true),
            new McDevice("TS", 0xC1, true, false),
            new McDevice("TC", 0xC0, true, false),
            new McDevice("STS", 0xC7, true, false, "SS"),
            new McDevice("STC", 0xC6, true, false, "SC"),
            new McDevice("CS", 0xC4, true, false),
            new McDevice("CC", 0xC3, true, false),
            new McDevice("D", 0xA8, false, false),
            new McDevice("W", 0xB4, false, true),
            new McDevice("R", 0xAF, false, false),
            new McDevice("ZR", 0xB0, false, false),
            new McDevice("SD", 0xA9, false, false),
            new McDevice("SW", 0xB5, false, true),
            new McDevice("TN", 0xC2, false, false),
            new McDevice("STN", 0xC8, false, false, "SN"),
            new McDevice("CN", 0xC5, false, false),
            new McDevice("Z", 0xCC, false, false)
        };

        private static readonly Dictionary<string, McDevice> s_byName = s_devices.ToDictionary(d => d.Name, StringComparer.Ordinal);

        /// <summary>The longest device name, which address parsing tries first.</summary>
        public static readonly int MaxNameLength = s_devices.Max(d => d.Name.Length);

        private McDevice(string name, byte code, bool isBit, bool isHexadecimal, string asciiCode = null)
        {
            Name = name;
            Code = code;
            IsBit = isBit;
            IsHexadecimal = isHexadecimal;
            AsciiCode = asciiCode ?? (name.Length == 1 ? name + "*" : name);
        }

        /// <summary>The device name, such as <c>D</c> or <c>SM</c>.</summary>
        public string Name { get; }

        /// <summary>The device code of the Q/L format in binary code.</summary>
        public byte Code { get; }

        /// <summary>True for a bit device, false for a word device.</summary>
        public bool IsBit { get; }

        /// <summary>True when device numbers are hexadecimal (on iQ-F, X and Y are octal instead).</summary>
        public bool IsHexadecimal { get; }

        /// <summary>
        /// The device code in ASCII code of the Q/L format: two characters, such as <c>D*</c> or <c>SM</c>; the
        /// retentive timer devices STS, STC and STN have the codes SS, SC and SN.
        /// </summary>
        public string AsciiCode { get; }

        /// <summary>Every device of the binding.</summary>
        public static IReadOnlyList<McDevice> All => s_devices;

        /// <summary>The device names, for messages.</summary>
        public static string Names => string.Join(", ", s_devices.Select(d => d.Name));

        /// <summary>Looks up a device by its name; device names are upper case.</summary>
        public static bool TryGet(string name, out McDevice device)
        {
            device = null;
            return name != null && s_byName.TryGetValue(name, out device);
        }

        /// <summary>False for a device that controllers of <paramref name="series"/> do not have: ZR on iQ-F.</summary>
        public bool IsAvailableOn(McSeries series)
        {
            return series != McSeries.IqF || Name != "ZR";
        }

        /// <summary>
        /// The radix of the address notation of the device numbers, the notation of GX Works2 and GX Works3, on a
        /// controller of <paramref name="series"/>.
        /// </summary>
        public int Radix(McSeries series)
        {
            if (series == McSeries.IqF && (Name == "X" || Name == "Y"))
            {
                return 8;
            }

            return IsHexadecimal ? 16 : 10;
        }

        /// <summary>
        /// The radix of the device number digits of a request in ASCII code: those of the address notation, except
        /// that ZR is hexadecimal, and that X and Y of iQ-F are hexadecimal with <c>ascii</c> and octal with
        /// <c>asciiOctal</c>.
        /// </summary>
        public int AsciiRadix(McSettings settings)
        {
            McSeries series = (settings ?? throw new ArgumentNullException(nameof(settings))).Series;
            if (series == McSeries.IqF && (Name == "X" || Name == "Y"))
            {
                return settings.DataCode == McDataCode.AsciiOctal ? 8 : 16;
            }

            return Name == "ZR" ? 16 : Radix(series);
        }

        /// <summary>Writes a device number in the address notation of the device.</summary>
        public string FormatNumber(uint number, McSeries series)
        {
            return Format(number, Radix(series));
        }

        /// <summary>Writes the six device number digits of a request in ASCII code.</summary>
        public string FormatAsciiNumber(uint number, McSettings settings)
        {
            string digits = Format(number, AsciiRadix(settings));
            if (digits.Length > 6)
            {
                throw new ArgumentOutOfRangeException(nameof(number), $"The device number {FormatNumber(number, settings.Series)} of {Name} does not fit in the six characters of ASCII code.");
            }

            return digits.PadLeft(6, '0');
        }

        private static string Format(uint number, int radix)
        {
            switch (radix)
            {
                case 16: return number.ToString("X", CultureInfo.InvariantCulture);
                case 8: return Convert.ToString((long)number, 8);
                default: return number.ToString(CultureInfo.InvariantCulture);
            }
        }

        /// <summary>Reads a device number written in the notation of the device.</summary>
        public bool TryParseNumber(string digits, McSeries series, out uint number)
        {
            number = 0;
            if (string.IsNullOrEmpty(digits) || digits.Length > 10)
            {
                return false;
            }

            int radix = Radix(series);
            ulong value = 0;
            foreach (char c in digits)
            {
                int digit = c >= '0' && c <= '9' ? c - '0'
                    : c >= 'A' && c <= 'F' ? c - 'A' + 10
                    : c >= 'a' && c <= 'f' ? c - 'a' + 10
                    : int.MaxValue;
                if (digit >= radix)
                {
                    return false;
                }

                value = value * (ulong)radix + (ulong)digit;
            }

            if (value > MaxNumber)
            {
                return false;
            }

            number = (uint)value;
            return true;
        }

        public override string ToString()
        {
            return Name;
        }
    }

    /// <summary>
    /// The device address of a value: device, first device number, data type and, for strings,
    /// the declared length, written <c>D100:INT</c> or <c>D300:STRING(20)</c>.
    /// </summary>
    public sealed class McAddress
    {
        private static readonly Regex s_type = new Regex(@"^([A-Z]+)(?:\(([0-9]+)\))?$", RegexOptions.CultureInvariant);

        public McAddress(McDevice device, uint number, McDataType type, int? length)
            : this(device, number, type, length, null)
        {
        }

        /// <summary>A value, or with <paramref name="elementCount"/> a one-dimensional array of values, of an elementary type.</summary>
        public McAddress(McDevice device, uint number, McDataType type, int? length, int? elementCount)
        {
            Device = device ?? throw new ArgumentNullException(nameof(device));
            Number = number;
            Type = type;
            Length = McDataTypes.IsString(type) ? length : null;
            ElementCount = elementCount;
        }

        /// <summary>A structure, or with <paramref name="elementCount"/> a one-dimensional array of structures; <see cref="Type"/> is WORD.</summary>
        public McAddress(McDevice device, uint number, McStructureDefinition structure, int? elementCount)
        {
            Device = device ?? throw new ArgumentNullException(nameof(device));
            Number = number;
            Structure = structure ?? throw new ArgumentNullException(nameof(structure));
            Type = McDataType.WORD;
            ElementCount = elementCount;
        }

        public McDevice Device { get; }

        /// <summary>The numeric value of the first device number.</summary>
        public uint Number { get; }

        /// <summary>The elementary type of the value or of its elements; WORD for a structure.</summary>
        public McDataType Type { get; }

        /// <summary>The declared length of a STRING in bytes or of a WSTRING in UTF-16 code units, or null.</summary>
        public int? Length { get; }

        /// <summary>The number of elements of an array, or null for a single value.</summary>
        public int? ElementCount { get; }

        /// <summary>The layout of a structure, or null for an elementary type.</summary>
        public McStructureDefinition Structure { get; }

        /// <summary>True for a structure or an array of structures.</summary>
        public bool IsStructure => Structure != null;

        /// <summary>True for a <c>mcv:BOOL</c> or an array of them, which are transferred in bit units.</summary>
        public bool IsBit => !IsStructure && Type == McDataType.BOOL;

        /// <summary>The number of elements, one for a single value.</summary>
        public int Count => ElementCount ?? 1;

        /// <summary>The number of words one element occupies; zero for a <c>mcv:BOOL</c>.</summary>
        public long ElementWords => IsStructure ? Structure.WordSize ?? 0 : McDataTypes.WordCount(Type, Length ?? 0);

        /// <summary>The number of words the value occupies; zero for a <c>mcv:BOOL</c>.</summary>
        public long WordCount => ElementWords * Count;

        /// <summary>
        /// The last device number the value occupies: a word of a bit device holds 16 bits,
        /// with the lowest device number in the least significant bit.
        /// </summary>
        public long LastDeviceNumber => IsBit
            ? Number + Count - 1
            : Number + (Device.IsBit ? WordCount * 16 : WordCount) - 1;

        /// <summary>
        /// The address in the notation of <paramref name="series"/>, such as <c>D100:INT</c>; a structure
        /// is addressed by its first device alone, such as <c>D2000</c>.
        /// </summary>
        public string ToString(McSeries series)
        {
            string device = Device.Name + Device.FormatNumber(Number, series);
            if (IsStructure)
            {
                return device;
            }

            string type = Length.HasValue ? string.Format(CultureInfo.InvariantCulture, "{0}({1})", Type, Length.Value) : Type.ToString();
            return device + ":" + type;
        }

        public override string ToString()
        {
            return ToString(McSeries.Q);
        }

        /// <summary>
        /// The percent-decoded address of an href relative to the device: the path after the
        /// network and station number of an absolute mc URI, or a relative reference without
        /// its leading <c>./</c>. Returns null when the href is not an mc URI.
        /// </summary>
        public static string FromHref(string href)
        {
            if (href == null)
            {
                return null;
            }

            string text = href.Trim();
            int query = text.IndexOfAny(new[] { '?', '#' });
            if (query >= 0)
            {
                text = text.Substring(0, query);
            }

            if (McEndpoint.SchemeLength(text) > 0)
            {
                if (McEndpoint.TryParseAbsolute(text, out _, out string path) != null)
                {
                    return null;
                }

                text = path;
            }
            else
            {
                while (text.StartsWith("./", StringComparison.Ordinal))
                {
                    text = text.Substring(2);
                }

                text = text.TrimStart('/');
            }

            try
            {
                return Uri.UnescapeDataString(text);
            }
            catch (UriFormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// Parses an address such as <c>D100:INT</c>, <c>X1F:BOOL</c> or <c>D300:STRING(20)</c>, with the
        /// device number in the notation of the device on a controller of <paramref name="series"/>.
        /// Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryParse(string text, McSeries series, out McAddress address)
        {
            address = null;
            int colon = text == null ? -1 : text.IndexOf(':');
            if (colon < 0)
            {
                return $"{text} is not a device address such as D100:INT.";
            }

            string typeText = text.Substring(colon + 1);
            Match match = s_type.Match(typeText);
            if (!match.Success || !Enum.TryParse(match.Groups[1].Value, false, out McDataType type) || !Enum.IsDefined(typeof(McDataType), type))
            {
                return $"The data type {typeText} of the address {text} is not supported; the binding defines {string.Join(", ", McDataTypes.All)}.";
            }

            int? length = null;
            if (match.Groups[2].Success)
            {
                if (!McDataTypes.IsString(type))
                {
                    return $"The address {text} declares a length, which applies only to STRING and WSTRING.";
                }

                if (!int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int declared) || declared < 1)
                {
                    return $"The length of the address {text} must be a positive integer.";
                }

                length = declared;
            }

            string problem = TryParseDevice(text.Substring(0, colon), series, out McDevice device, out uint number);
            if (problem != null)
            {
                return problem;
            }

            address = new McAddress(device, number, type, length);
            return null;
        }

        /// <summary>
        /// Parses the device of a legacy href such as <c>D100</c> or <c>x1f</c>: case-insensitive, with
        /// the hexadecimal device numbers of the Q series. Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryParseLegacy(string text, out McDevice device, out uint number)
        {
            string device_ = (text ?? string.Empty).Trim().TrimStart('/').ToUpperInvariant();
            if (TryRenamed(device_, out string renamed))
            {
                device_ = renamed;
            }

            return TryParseDevice(device_, McSeries.Q, out device, out number);
        }

        /// <summary>
        /// Parses a device and device number without a data type, such as <c>D2000</c>, in the notation of the device on a
        /// controller of <paramref name="series"/>. Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryParseDevice(string text, McSeries series, out McDevice device, out uint number)
        {
            text = text ?? string.Empty;
            device = null;
            number = 0;
            McDevice invalidNumber = null;

            // the longest device name first, so that SB10 is SB 0x10 and STN5 is STN 5 rather than an S device
            for (int prefix = McDevice.MaxNameLength; prefix > 0; prefix--)
            {
                if (text.Length <= prefix || !McDevice.TryGet(text.Substring(0, prefix), out McDevice candidate))
                {
                    continue;
                }

                if (candidate.TryParseNumber(text.Substring(prefix), series, out number))
                {
                    device = candidate;
                    return null;
                }

                invalidNumber = invalidNumber ?? candidate;
            }

            if (TryRenamed(text, out string renamedText))
            {
                return $"{text}: the retentive timer device {text.Substring(0, 2)} is named {renamedText.Substring(0, 3)} in this binding, as in {renamedText}.";
            }

            if (invalidNumber != null)
            {
                string notation;
                switch (invalidNumber.Radix(series))
                {
                    case 16: notation = "hexadecimal"; break;
                    case 8: notation = "octal"; break;
                    default: notation = "decimal"; break;
                }

                string onSeries = series == McSeries.IqF && invalidNumber.Radix(series) == 8 ? " on iQ-F" : string.Empty;
                return $"{text}: the device numbers of {invalidNumber.Name} are {notation}{onSeries}, from 0 to {invalidNumber.FormatNumber(McDevice.MaxNumber, series)}.";
            }

            return $"{text} names no supported device; the binding defines {McDevice.Names}.";
        }

        /// <summary>
        /// Rewrites a device with the former name of a retentive timer device, such as <c>SN5</c>, to its name in the
        /// binding, such as <c>STN5</c>.
        /// </summary>
        private static bool TryRenamed(string text, out string renamed)
        {
            renamed = null;
            if (text == null || text.Length < 3 || !text.Skip(2).All(c => c >= '0' && c <= '9'))
            {
                return false;
            }

            string name;
            switch (text.Substring(0, 2))
            {
                case "SS": name = "STS"; break;
                case "SC": name = "STC"; break;
                case "SN": name = "STN"; break;
                default: return false;
            }

            renamed = name + text.Substring(2);
            return true;
        }
    }

    /// <summary>The controller series of <c>mcv:series</c>.</summary>
    public enum McSeries
    {
        IqR,
        IqL,
        IqF,
        Q,
        L,
        QnA
    }

    /// <summary>The message frame of <c>mcv:frame</c>.</summary>
    public enum McFrameFormat
    {
        Frame3E,
        Frame4E
    }

    /// <summary>The communication data code of <c>mcv:dataCode</c>.</summary>
    public enum McDataCode
    {
        Binary,

        /// <summary>ASCII code; on iQ-F, the setting ASCII code (X, Y HEX).</summary>
        Ascii,

        /// <summary>ASCII code (X, Y OCT) of iQ-F, which transfers the device numbers of X and Y in octal.</summary>
        AsciiOctal
    }

    /// <summary>
    /// The Thing-level terms of the binding, which describe the message format the controller
    /// was configured for and the request destination module.
    /// </summary>
    public sealed class McSettings
    {
        public const string SeriesTerm = "mcv:series";
        public const string FrameTerm = "mcv:frame";
        public const string DataCodeTerm = "mcv:dataCode";
        public const string IoNumberTerm = "mcv:ioNumber";
        public const string ModuleStationTerm = "mcv:moduleStation";

        /// <summary>The request destination module I/O number of the connected CPU.</summary>
        public const ushort DefaultIoNumber = 0x03FF;

        private static readonly string[] s_seriesNames = { "iQ-R", "iQ-L", "iQ-F", "Q", "L", "QnA" };

        public McSeries Series { get; set; } = McSeries.Q;

        public McFrameFormat Frame { get; set; } = McFrameFormat.Frame3E;

        public McDataCode DataCode { get; set; } = McDataCode.Binary;

        public ushort IoNumber { get; set; } = DefaultIoNumber;

        public byte ModuleStation { get; set; }

        /// <summary>True for ASCII code, with either notation of X and Y on iQ-F.</summary>
        public bool IsAscii => DataCode != McDataCode.Binary;

        /// <summary>The most words a single Batch Read or Batch Write request transfers for the series and data code.</summary>
        public int MaxWords => (Series == McSeries.QnA) || (Series == McSeries.IqF && IsAscii) ? 480 : McForm.MaxWords;

        /// <summary>The most bits a single Batch Read or Batch Write request transfers for the series and data code.</summary>
        public int MaxBits => (Series == McSeries.QnA) || (Series == McSeries.IqF)
            ? (IsAscii ? 1792 : 3584)
            : (IsAscii ? 3584 : McForm.MaxBits);

        /// <summary>The series and data code of the transfer limits, for messages.</summary>
        public string LimitContext => $"on {SeriesName(Series)} in {DataCodeName(DataCode)} code";

        /// <summary>The vocabulary value of a data code, such as <c>asciiOctal</c>.</summary>
        public static string DataCodeName(McDataCode dataCode)
        {
            switch (dataCode)
            {
                case McDataCode.Ascii: return "ascii";
                case McDataCode.AsciiOctal: return "asciiOctal";
                default: return "binary";
            }
        }

        /// <summary>The vocabulary value of a series, such as <c>iQ-R</c>.</summary>
        public static string SeriesName(McSeries series)
        {
            return s_seriesNames[(int)series];
        }

        /// <summary>
        /// The highest device number a request can carry for <paramref name="device"/>: the three bytes of the
        /// Q/L format in binary code, and six digits of the device's ASCII radix in ASCII code.
        /// </summary>
        public long HighestDeviceNumber(McDevice device)
        {
            if (DataCode == McDataCode.Binary)
            {
                return McDevice.MaxNumber;
            }

            long radix = device.AsciiRadix(this);
            return Math.Min(McDevice.MaxNumber, radix * radix * radix * radix * radix * radix - 1);
        }

        /// <summary>
        /// Reads and checks the Thing-level terms of a Thing Description; absent terms keep the defaults of the
        /// binding. Throws an <see cref="ArgumentException"/> for a term with an invalid value.
        /// </summary>
        public static McSettings FromThingDescription(ThingDescription td)
        {
            string problem = TryRead(td?.AdditionalData, out McSettings settings);
            if (problem != null)
            {
                throw new ArgumentException(problem);
            }

            return settings;
        }

        /// <summary>Reads the Thing-level terms; returns null on success, otherwise the reason.</summary>
        public static string TryRead(IDictionary<string, object> data, out McSettings settings)
        {
            settings = new McSettings();
            if (data == null)
            {
                return null;
            }

            string text = Text(data, SeriesTerm);
            if (text != null)
            {
                int index = Array.FindIndex(s_seriesNames, n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    return $"{SeriesTerm} must be one of {string.Join(", ", s_seriesNames)}, not {text}.";
                }

                settings.Series = (McSeries)index;
            }

            text = Text(data, FrameTerm);
            if (text != null)
            {
                switch (text.ToUpperInvariant())
                {
                    case "3E": settings.Frame = McFrameFormat.Frame3E; break;
                    case "4E": settings.Frame = McFrameFormat.Frame4E; break;
                    default: return $"{FrameTerm} must be 3E or 4E, not {text}.";
                }
            }

            text = Text(data, DataCodeTerm);
            if (text != null)
            {
                switch (text.ToLowerInvariant())
                {
                    case "binary": settings.DataCode = McDataCode.Binary; break;
                    case "ascii": settings.DataCode = McDataCode.Ascii; break;
                    case "asciioctal": settings.DataCode = McDataCode.AsciiOctal; break;
                    default: return $"{DataCodeTerm} must be binary, ascii or asciiOctal, not {text}.";
                }
            }

            if (settings.Series == McSeries.IqF && settings.Frame == McFrameFormat.Frame4E)
            {
                return $"Of the frame types of the binding, controllers of the iQ-F series support only the 3E frame, so {FrameTerm} must not be 4E.";
            }

            if (settings.DataCode == McDataCode.AsciiOctal && settings.Series != McSeries.IqF)
            {
                return $"{DataCodeTerm} asciiOctal exists only on the iQ-F series; {SeriesTerm} must be iQ-F, not {SeriesName(settings.Series)}.";
            }

            text = Text(data, IoNumberTerm);
            if (text != null)
            {
                if (!ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ushort ioNumber))
                {
                    return $"{IoNumberTerm} must be an unsignedShort value, such as 1023 for the connected CPU, not {text}.";
                }

                settings.IoNumber = ioNumber;
            }

            text = Text(data, ModuleStationTerm);
            if (text != null)
            {
                if (!byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out byte station))
                {
                    return $"{ModuleStationTerm} must be an unsignedByte value, not {text}.";
                }

                settings.ModuleStation = station;
            }

            return null;
        }

        private static string Text(IDictionary<string, object> data, string term)
        {
            if ((!data.TryGetValue(term, out object value) || value == null)
                && !data.TryGetValue(McForm.DraftPrefix + term.Substring(McForm.Prefix.Length), out value))
            {
                return null;
            }

            if (value == null)
            {
                return null;
            }

            if (value is JValue json)
            {
                value = json.Value;
                if (value == null)
                {
                    return null;
                }
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
        }
    }

    /// <summary>
    /// An MC protocol endpoint, <c>mc://host:port[/network,station][/]</c>: the controller or Ethernet
    /// module the driver connects to, and the network and station number of the request destination.
    /// </summary>
    public sealed class McEndpoint
    {
        public const string Scheme = "mc";

        /// <summary>The URI scheme of Thing Descriptions written before the binding and of its drafts, still accepted.</summary>
        public const string LegacyScheme = "mcp";

        /// <summary>
        /// The length of the scheme and colon that <paramref name="uri"/> starts with, <c>mc:</c> or the legacy
        /// <c>mcp:</c>, compared without regard to case; 0 when it starts with neither.
        /// </summary>
        public static int SchemeLength(string uri)
        {
            if (uri == null)
            {
                return 0;
            }

            foreach (string scheme in new[] { Scheme, LegacyScheme })
            {
                if (uri.StartsWith(scheme + ":", StringComparison.OrdinalIgnoreCase))
                {
                    return scheme.Length + 1;
                }
            }

            return 0;
        }

        /// <summary>The network number of the connected station.</summary>
        public const byte DefaultNetwork = 0;

        /// <summary>The station number of the connected station.</summary>
        public const byte DefaultStation = 255;

        private const string Format = "mc://host:port[/network,station][/]";

        private static readonly Regex s_route = new Regex(@"^([0-9]{1,3}),([0-9]{1,3})$", RegexOptions.CultureInvariant);

        private static readonly Regex s_scheme = new Regex(@"^[A-Za-z][A-Za-z0-9+.\-]*:", RegexOptions.CultureInvariant);

        public string Host { get; set; }

        public int Port { get; set; }

        /// <summary>The network number of the request destination, 0 to 239.</summary>
        public byte Network { get; set; } = DefaultNetwork;

        /// <summary>The station number of the request destination, 1 to 120, or 255 for the connected station.</summary>
        public byte Station { get; set; } = DefaultStation;

        /// <summary>The endpoint as the base of a Thing Description, with network and station number and a final slash.</summary>
        public string ToBaseUri()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}://{1}:{2}/{3},{4}/", Scheme, Host, Port, Network, Station);
        }

        public override string ToString()
        {
            return ToBaseUri();
        }

        /// <summary>True when both endpoints address the same request destination over the same connection.</summary>
        public bool SameTarget(McEndpoint other)
        {
            return other != null
                && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase)
                && Port == other.Port
                && Network == other.Network
                && Station == other.Station;
        }

        /// <summary>Parses an endpoint without an address. Returns null on success, otherwise the reason.</summary>
        public static string TryParse(string uri, out McEndpoint endpoint)
        {
            string problem = TryParseAbsolute(uri, out endpoint, out string path);
            if (problem != null)
            {
                return problem;
            }

            if (path.Length > 0)
            {
                endpoint = null;
                return $"An MC protocol endpoint has the format {Format}, without a device address.";
            }

            return null;
        }

        /// <summary>
        /// Parses an absolute mc URI into its endpoint and the path after the optional
        /// <c>network,station</c> segment, which is the still percent-encoded address.
        /// Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryParseAbsolute(string uri, out McEndpoint endpoint, out string path)
        {
            endpoint = null;
            path = null;
            string text = uri == null ? string.Empty : uri.Trim();
            int schemeLength = SchemeLength(text);
            if ((schemeLength == 0) || (string.CompareOrdinal(text, schemeLength, "//", 0, 2) != 0))
            {
                return $"An MC protocol endpoint has the format {Format}.";
            }

            string rest = text.Substring(schemeLength + 2);
            if (rest.IndexOfAny(new[] { '?', '#' }) >= 0)
            {
                return "An mc URI has no query or fragment.";
            }

            int slash = rest.IndexOf('/');
            string authority = slash < 0 ? rest : rest.Substring(0, slash);
            string remainder = slash < 0 ? string.Empty : rest.Substring(slash + 1);

            if (authority.IndexOf('@') >= 0)
            {
                return "An mc URI has no user information.";
            }

            if (authority.StartsWith("[", StringComparison.Ordinal))
            {
                return "IPv6 is not supported by MELSEC controllers and must not be used in an mc URI.";
            }

            int colon = authority.IndexOf(':');
            if (colon < 0)
            {
                return $"The MC protocol has no default port, so the port must be given: {Format}.";
            }

            if (authority.IndexOf(':', colon + 1) >= 0)
            {
                return "IPv6 is not supported by MELSEC controllers and must not be used in an mc URI.";
            }

            string host = authority.Substring(0, colon);
            if (!int.TryParse(authority.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port < 1 || port > 65535)
            {
                return "The port of an MC protocol endpoint must be a number from 1 to 65535.";
            }

            UriHostNameType hostType = host.Length == 0 ? UriHostNameType.Unknown : Uri.CheckHostName(host);
            if (hostType == UriHostNameType.IPv6)
            {
                return "IPv6 is not supported by MELSEC controllers and must not be used in an mc URI.";
            }

            if (hostType != UriHostNameType.IPv4 && hostType != UriHostNameType.Dns)
            {
                return "An MC protocol endpoint needs an IPv4 address or a host name.";
            }

            byte network = DefaultNetwork;
            byte station = DefaultStation;
            int segmentEnd = remainder.IndexOf('/');
            string segment = segmentEnd < 0 ? remainder : remainder.Substring(0, segmentEnd);
            Match route = s_route.Match(segment);
            if (route.Success)
            {
                int networkNumber = int.Parse(route.Groups[1].Value, CultureInfo.InvariantCulture);
                int stationNumber = int.Parse(route.Groups[2].Value, CultureInfo.InvariantCulture);
                if (networkNumber > 239)
                {
                    return "The network number of an MC protocol endpoint must be from 0 to 239.";
                }

                if ((stationNumber < 1 || stationNumber > 120) && stationNumber != 255)
                {
                    return "The station number of an MC protocol endpoint must be from 1 to 120, or 255 for the connected station.";
                }

                network = (byte)networkNumber;
                station = (byte)stationNumber;
                remainder = segmentEnd < 0 ? string.Empty : remainder.Substring(segmentEnd + 1);
            }

            endpoint = new McEndpoint
            {
                Host = host,
                Port = port,
                Network = network,
                Station = station
            };

            path = remainder;
            return null;
        }

        /// <summary>
        /// Resolves a form href against the base of a Thing Description, as in RFC 3986,
        /// into the target endpoint and the percent-decoded address. A query, which only
        /// the legacy forms have, is ignored. Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryResolve(string baseUri, string href, out McEndpoint target, out string address)
        {
            target = null;
            address = null;

            string reference = href == null ? string.Empty : href.Trim();
            int query = reference.IndexOfAny(new[] { '?', '#' });
            if (query >= 0)
            {
                reference = reference.Substring(0, query);
            }

            string absolute;
            if (SchemeLength(reference) > 0)
            {
                absolute = reference;
            }
            else if (s_scheme.IsMatch(reference))
            {
                return $"The href {href} is not an mc URI; a relative href with a device address must start with ./, as in ./D100:INT.";
            }
            else
            {
                string text = (baseUri ?? string.Empty).Trim();
                int baseQuery = text.IndexOfAny(new[] { '?', '#' });
                if (baseQuery >= 0)
                {
                    text = text.Substring(0, baseQuery);
                }

                if (TryParseAbsolute(text, out _, out _) != null)
                {
                    return "The base of the Thing Description is not an mc URI, so the relative href cannot be resolved.";
                }

                if (reference.StartsWith("//", StringComparison.Ordinal))
                {
                    return "A form href must be relative to the base or an absolute mc URI.";
                }

                int authorityEnd = text.IndexOf('/', SchemeLength(text) + 2);
                string authority = authorityEnd < 0 ? text : text.Substring(0, authorityEnd);
                string basePath = authorityEnd < 0 ? string.Empty : text.Substring(authorityEnd);

                string path;
                if (reference.StartsWith("/", StringComparison.Ordinal))
                {
                    path = reference;
                }
                else if (reference.Length == 0)
                {
                    path = basePath;
                }
                else
                {
                    path = basePath.Length == 0 ? "/" + reference : basePath.Substring(0, basePath.LastIndexOf('/') + 1) + reference;
                }

                absolute = authority + RemoveDotSegments(path);
            }

            string parseProblem = TryParseAbsolute(absolute, out target, out string rest);
            if (parseProblem != null)
            {
                return parseProblem;
            }

            try
            {
                address = Uri.UnescapeDataString(rest);
            }
            catch (UriFormatException)
            {
                return $"The href {href} is not correctly percent-encoded.";
            }

            return null;
        }

        private static string RemoveDotSegments(string path)
        {
            if (path.Length == 0)
            {
                return path;
            }

            var output = new List<string>();
            string[] segments = path.Split('/');
            for (int i = 1; i < segments.Length; i++)
            {
                bool last = i == segments.Length - 1;
                if (segments[i] == ".")
                {
                    if (last)
                    {
                        output.Add(string.Empty);
                    }
                }
                else if (segments[i] == "..")
                {
                    if (output.Count > 0)
                    {
                        output.RemoveAt(output.Count - 1);
                    }

                    if (last)
                    {
                        output.Add(string.Empty);
                    }
                }
                else
                {
                    output.Add(segments[i]);
                }
            }

            return "/" + string.Join("/", output);
        }
    }

    /// <summary>Reads a JSON string or array of strings as an array.</summary>
    internal sealed class McOpConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(string[]);

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            JToken token = JToken.Load(reader);
            if (token.Type == JTokenType.Null)
            {
                return null;
            }

            if (token.Type == JTokenType.Array)
            {
                var values = new List<string>();
                foreach (JToken item in token)
                {
                    values.Add(item.Type == JTokenType.Null ? null : item.ToString());
                }

                return values.ToArray();
            }

            return new[] { token.ToString() };
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            writer.WriteStartArray();
            foreach (string item in (string[])value)
            {
                writer.WriteValue(item);
            }

            writer.WriteEndArray();
        }
    }
}
