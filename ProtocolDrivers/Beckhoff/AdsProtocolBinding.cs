namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Runtime.Serialization;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Form vocabulary of the W3C WoT ADS protocol binding
    /// (https://w3c.github.io/wot-binding-templates/bindings/protocols/ads/),
    /// prefix <c>adsv</c>, namespace <see cref="BindingNamespace"/>.
    /// <para>
    /// A form addresses one variable by the symbol name or the
    /// <c>indexGroup/indexOffset</c> in its <c>href</c>, or by the explicit terms
    /// <c>adsv:indexGroup</c> and <c>adsv:indexOffset</c>. Forms written before the
    /// binding (<c>symbol?bytes</c> hrefs with an XSD <c>type</c> and <c>pollingTime</c>)
    /// are still read: the legacy terms are mapped onto the binding terms when the
    /// form is deserialized.
    /// </para>
    /// </summary>
    public class AdsForm
    {
        /// <summary>The provisional namespace of the binding vocabulary.</summary>
        public const string BindingNamespace = "https://www.w3.org/2026/wot/ads";

        /// <summary>The conventional prefix of the binding vocabulary.</summary>
        public const string Prefix = "adsv";

        /// <summary>The only content type the binding allows.</summary>
        public const string OctetStream = "application/octet-stream";

        /// <summary>The declared length of a string when <c>adsv:length</c> is absent, as in STRING(80).</summary>
        public const int DefaultStringLength = 80;

        /// <summary>The polling interval when <c>adsv:pollingTime</c> is absent, in milliseconds.</summary>
        public const long DefaultPollingTime = 1000;

        /// <summary>The response timeout when <c>adsv:timeout</c> is absent, in milliseconds.</summary>
        public const long DefaultTimeout = 5000;

        /// <summary>
        /// The longest <c>adsv:cycleTime</c> or <c>adsv:maxDelay</c>: ADS sends both as
        /// 32-bit counts of 100 nanoseconds.
        /// </summary>
        public const long MaxNotificationTime = uint.MaxValue / 10000L;

        public const string ReadProperty = "readproperty";
        public const string WriteProperty = "writeproperty";
        public const string ObserveProperty = "observeproperty";
        public const string UnobserveProperty = "unobserveproperty";

        [JsonProperty("href")]
        public string Href { get; set; }

        /// <summary>The WoT operations of the form, written as a string or an array of strings.</summary>
        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(StringOrArrayConverter))]
        public string[] Op { get; set; }

        /// <summary>Media type of the payload; the binding requires <c>application/octet-stream</c>.</summary>
        [JsonProperty("contentType", NullValueHandling = NullValueHandling.Ignore)]
        public string ContentType { get; set; }

        /// <summary>ADS data type, such as <c>adsv:INT</c>.</summary>
        [JsonProperty("adsv:type", NullValueHandling = NullValueHandling.Ignore)]
        public string Type { get; set; }

        /// <summary>The layout of a structure (DUT) the form transfers as a whole; used instead of <see cref="Type"/>.</summary>
        [JsonProperty("adsv:structureDefinition", NullValueHandling = NullValueHandling.Ignore)]
        public AdsStructureDefinition StructureDefinition { get; set; }

        /// <summary>ADS service of the form; the default services of the operations apply when absent.</summary>
        [JsonProperty("adsv:service", NullValueHandling = NullValueHandling.Ignore)]
        public string Service { get; set; }

        /// <summary>Requested polling interval for observeproperty with the Read service, in milliseconds.</summary>
        [JsonProperty("adsv:pollingTime", NullValueHandling = NullValueHandling.Ignore)]
        public long? PollingTime { get; set; }

        /// <summary>Maximum time to wait for the device response, in milliseconds.</summary>
        [JsonProperty("adsv:timeout", NullValueHandling = NullValueHandling.Ignore)]
        public long? Timeout { get; set; }

        /// <summary>Transmission mode of a device notification: <c>cyclic</c> or <c>onChange</c> (the default).</summary>
        [JsonProperty("adsv:transmissionMode", NullValueHandling = NullValueHandling.Ignore)]
        public string TransmissionMode { get; set; }

        /// <summary>Interval at which the device samples the variable for a device notification, in milliseconds.</summary>
        [JsonProperty("adsv:cycleTime", NullValueHandling = NullValueHandling.Ignore)]
        public long? CycleTime { get; set; }

        /// <summary>Longest time the device may delay a device notification, in milliseconds.</summary>
        [JsonProperty("adsv:maxDelay", NullValueHandling = NullValueHandling.Ignore)]
        public long? MaxDelay { get; set; }

        /// <summary>Index group of the explicit address.</summary>
        [JsonProperty("adsv:indexGroup", NullValueHandling = NullValueHandling.Ignore)]
        public long? IndexGroup { get; set; }

        /// <summary>Index offset of the explicit address; required with <see cref="IndexGroup"/>.</summary>
        [JsonProperty("adsv:indexOffset", NullValueHandling = NullValueHandling.Ignore)]
        public long? IndexOffset { get; set; }

        /// <summary>Declared maximum number of characters of a STRING or WSTRING.</summary>
        [JsonProperty("adsv:length", NullValueHandling = NullValueHandling.Ignore)]
        public long? Length { get; set; }

        /// <summary>Number of elements of the one-dimensional array the form transfers as a whole.</summary>
        [JsonProperty("adsv:elementCount", NullValueHandling = NullValueHandling.Ignore)]
        public long? ElementCount { get; set; }

        /// <summary>Factor applied to the device value: value = raw * scale + offset.</summary>
        [JsonProperty("adsv:scale", NullValueHandling = NullValueHandling.Ignore)]
        public double? Scale { get; set; }

        /// <summary>Summand applied after <see cref="Scale"/>.</summary>
        [JsonProperty("adsv:offset", NullValueHandling = NullValueHandling.Ignore)]
        public double? Offset { get; set; }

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
        /// A legacy form named the coarse XSD <c>type</c> and the size of the variable in
        /// bytes after a <c>?</c> in its href ("MAIN.counter?2"); once the form is read
        /// the matching ADS type is used.
        /// </summary>
        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            if (Type != null || StructureDefinition != null || string.IsNullOrWhiteSpace(_legacyType))
            {
                return;
            }

            IsLegacy = true;
            long? byteCount = LegacyByteCount(Href);
            long count = ElementCount ?? 1;
            long? elementSize = null;
            if (byteCount.HasValue)
            {
                if (count < 1 || byteCount.Value % count != 0)
                {
                    LegacyProblem = $"{byteCount} bytes do not hold {count} elements.";
                    return;
                }

                elementSize = byteCount.Value / count;
            }

            int colon = _legacyType.IndexOf(':');
            string xsdType = (colon >= 0 ? _legacyType.Substring(colon + 1) : _legacyType).Trim().ToLowerInvariant();
            AdsDataType type;
            switch (xsdType)
            {
                case "float": type = AdsDataType.REAL; break;
                case "double": type = AdsDataType.LREAL; break;
                case "boolean": type = AdsDataType.BOOL; break;
                case "integer":
                case "int":
                case "long":
                case "short":
                    switch (elementSize ?? 4)
                    {
                        case 1: type = AdsDataType.SINT; break;
                        case 2: type = AdsDataType.INT; break;
                        case 4: type = AdsDataType.DINT; break;
                        case 8: type = AdsDataType.LINT; break;
                        default:
                            LegacyProblem = $"{_legacyType} elements of {elementSize} bytes are not supported.";
                            return;
                    }

                    break;
                case "string":
                    type = AdsDataType.STRING;
                    if (elementSize.HasValue && elementSize.Value - 1 != DefaultStringLength)
                    {
                        Length = elementSize.Value - 1;
                    }

                    break;
                default:
                    LegacyProblem = $"The type {_legacyType} is not supported.";
                    return;
            }

            Type = AdsDataTypes.ToTerm(type);
            ContentType = ContentType ?? OctetStream;

            if (elementSize.HasValue && type != AdsDataType.STRING && elementSize.Value != AdsDataTypes.ByteSize(type))
            {
                LegacyProblem = $"{byteCount} bytes do not hold {count} {_legacyType} value(s).";
            }
        }

        /// <summary>The byte count after the <c>?</c> of a legacy "symbol?bytes" href, or null.</summary>
        public static long? LegacyByteCount(string href)
        {
            int query = href == null ? -1 : href.IndexOf('?');
            return query >= 0 && long.TryParse(href.Substring(query + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long count) ? count : (long?)null;
        }

        /// <summary>The parsed <see cref="Type"/>, or null when it names no supported type.</summary>
        [JsonIgnore]
        public AdsDataType? DataType => AdsDataTypes.TryParse(Type, out AdsDataType type) ? type : (AdsDataType?)null;

        /// <summary>The declared length of a string.</summary>
        [JsonIgnore]
        public int StringLength => Length.HasValue && Length.Value > 0 && Length.Value <= int.MaxValue ? (int)Length.Value : DefaultStringLength;

        /// <summary>True when the form transfers a structure described by <c>adsv:structureDefinition</c>.</summary>
        [JsonIgnore]
        public bool IsStructure => StructureDefinition != null;

        /// <summary>The ADS type of the form for messages: the <c>adsv:type</c> or the name of the structure type.</summary>
        [JsonIgnore]
        public string TypeLabel => IsStructure ? StructureDefinition.TypeName : Type;

        /// <summary>The size of one value of the form's type, in bytes; for a structure its <c>adsv:byteSize</c>.</summary>
        [JsonIgnore]
        public long ElementSize => IsStructure
            ? StructureDefinition.ByteSize ?? 0
            : DataType.HasValue ? AdsDataTypes.ByteSize(DataType.Value, StringLength) : 0;

        /// <summary>The number of bytes one request transfers: the element size times the element count.</summary>
        [JsonIgnore]
        public long TotalSize => ElementSize * (ElementCount ?? 1);

        /// <summary>The polling interval, with the driver default when none is given.</summary>
        [JsonIgnore]
        public long EffectivePollingTime => PollingTime.HasValue && PollingTime.Value > 0 ? PollingTime.Value : DefaultPollingTime;

        /// <summary>The response timeout, with the driver default when none is given.</summary>
        [JsonIgnore]
        public long EffectiveTimeout => Timeout.HasValue && Timeout.Value > 0 ? Timeout.Value : DefaultTimeout;

        /// <summary>True when the form observes its variable with device notifications instead of polling.</summary>
        [JsonIgnore]
        public bool UsesDeviceNotification => Service == AdsServices.AddDeviceNotification;

        /// <summary>True when <c>adsv:scale</c> or <c>adsv:offset</c> changes the value.</summary>
        [JsonIgnore]
        public bool HasValueConversion => (Scale.HasValue && Scale.Value != 1.0) || (Offset.HasValue && Offset.Value != 0.0);

        /// <summary>True when the form names the operation <paramref name="op"/>.</summary>
        public bool HasOp(string op)
        {
            return Op != null && Array.IndexOf(Op, op) >= 0;
        }

        /// <summary>
        /// Resolves the address of the form: the explicit terms, which take precedence,
        /// and the address in <c>href</c>. Returns null on success, otherwise the reason
        /// the form must be rejected.
        /// </summary>
        public string TryResolveAddress(out AdsAddress address)
        {
            address = null;

            string text = AdsAddress.FromHref(Href);
            if (text == null)
            {
                return $"The href {Href} is not an ads URI.";
            }

            // with the explicit terms the href may name no variable, for example "./"
            AdsAddress fromHref = null;
            if ((text.Length > 0) || !IndexGroup.HasValue)
            {
                string problem = AdsAddress.TryParse(text, out fromHref);
                if (problem != null)
                {
                    return problem;
                }
            }

            if (IndexOffset.HasValue && !IndexGroup.HasValue)
            {
                return "adsv:indexOffset requires adsv:indexGroup.";
            }

            if (!IndexGroup.HasValue)
            {
                address = fromHref;
                return null;
            }

            if (!IndexOffset.HasValue)
            {
                return "adsv:indexOffset is required when adsv:indexGroup is present.";
            }

            if (IndexGroup.Value < 0 || IndexGroup.Value > uint.MaxValue || IndexOffset.Value < 0 || IndexOffset.Value > uint.MaxValue)
            {
                return "adsv:indexGroup and adsv:indexOffset must be unsignedInt values.";
            }

            if (fromHref != null && fromHref.IsIndexAddress && (fromHref.IndexGroup.Value != IndexGroup.Value || fromHref.IndexOffset.Value != IndexOffset.Value))
            {
                return $"The explicit terms adsv:indexGroup and adsv:indexOffset and the href address {fromHref} describe different locations.";
            }

            // With a symbol href the explicit terms address the variable and the symbol only names it.
            address = new AdsAddress
            {
                Symbol = fromHref?.Symbol,
                IndexGroup = (uint)IndexGroup.Value,
                IndexOffset = (uint)IndexOffset.Value
            };

            return null;
        }

        /// <summary>
        /// Checks the form against every normative rule of the binding.
        /// Returns null when the form is valid, otherwise the reason.
        /// </summary>
        public string Validate()
        {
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
                    return $"The operation {op} has no ADS mapping; the binding maps readproperty, writeproperty, observeproperty and unobserveproperty.";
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

            AdsDataType? type = null;
            if (IsStructure)
            {
                if (Type != null)
                {
                    return "A form names either adsv:type or adsv:structureDefinition, not both.";
                }

                string structureProblem = StructureDefinition.Validate();
                if (structureProblem != null)
                {
                    return structureProblem;
                }

                if (Scale.HasValue || Offset.HasValue)
                {
                    return "adsv:scale and adsv:offset do not apply to a structure.";
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(Type))
                {
                    return "adsv:type or adsv:structureDefinition is required.";
                }

                if (!DataType.HasValue)
                {
                    return $"The ADS type {Type} is not supported.";
                }

                type = DataType.Value;
            }

            if (Scale.HasValue && Scale.Value == 0.0)
            {
                return "adsv:scale must not be zero.";
            }

            if ((Scale.HasValue && (double.IsNaN(Scale.Value) || double.IsInfinity(Scale.Value)))
                || (Offset.HasValue && (double.IsNaN(Offset.Value) || double.IsInfinity(Offset.Value))))
            {
                return "adsv:scale and adsv:offset must be finite numbers.";
            }

            if (!IsUnsignedInt(PollingTime) || !IsUnsignedInt(Timeout) || !IsUnsignedInt(CycleTime) || !IsUnsignedInt(MaxDelay))
            {
                return "adsv:pollingTime, adsv:timeout, adsv:cycleTime and adsv:maxDelay must be unsignedInt values.";
            }

            if ((CycleTime.HasValue && CycleTime.Value > MaxNotificationTime) || (MaxDelay.HasValue && MaxDelay.Value > MaxNotificationTime))
            {
                return $"adsv:cycleTime and adsv:maxDelay must not exceed {MaxNotificationTime} ms, since ADS sends them as 32-bit counts of 100 ns.";
            }

            if (Length.HasValue)
            {
                if (Length.Value < 1 || Length.Value > int.MaxValue / 2 - 1)
                {
                    return "adsv:length must be a positive integer.";
                }

                if (!type.HasValue || !AdsDataTypes.IsString(type.Value))
                {
                    return "adsv:length applies only to adsv:STRING and adsv:WSTRING.";
                }
            }

            if (ElementCount.HasValue)
            {
                if (ElementCount.Value < 1)
                {
                    return "adsv:elementCount must be a positive integer.";
                }

                if (type.HasValue && AdsDataTypes.IsString(type.Value))
                {
                    return "adsv:STRING and adsv:WSTRING must not be used with adsv:elementCount.";
                }

                if (TotalSize > int.MaxValue)
                {
                    return "The array is too large for one ADS request.";
                }
            }

            string serviceProblem = ValidateService();
            if (serviceProblem != null)
            {
                return serviceProblem;
            }

            string addressProblem = TryResolveAddress(out AdsAddress address);
            if (addressProblem != null)
            {
                return addressProblem;
            }

            if (address.IsBitGroup)
            {
                if (type != AdsDataType.BOOL)
                {
                    if (IsStructure)
                    {
                        return "A structure must not be addressed in the bit index groups 0x4021, 0xF021 and 0xF031.";
                    }

                    return $"The bit index group 0x{address.IndexGroup.Value:X} holds adsv:BOOL values only.";
                }

                if (ElementCount.HasValue)
                {
                    return "A form with adsv:elementCount must not address the bit index groups 0x4021, 0xF021 and 0xF031.";
                }
            }

            if (HasValueConversion && (!type.HasValue || !AdsDataTypes.IsNumeric(type.Value)))
            {
                return $"adsv:scale and adsv:offset do not apply to {Type}.";
            }

            return null;
        }

        private string ValidateService()
        {
            bool notificationTerms = TransmissionMode != null || CycleTime.HasValue || MaxDelay.HasValue;
            if (Service == null)
            {
                return notificationTerms ? "adsv:transmissionMode, adsv:cycleTime and adsv:maxDelay require adsv:service AddDeviceNotification." : null;
            }

            string[] allowed;
            switch (Service)
            {
                case AdsServices.Read:
                    allowed = new[] { ReadProperty, ObserveProperty, UnobserveProperty };
                    break;
                case AdsServices.Write:
                    allowed = new[] { WriteProperty };
                    break;
                case AdsServices.AddDeviceNotification:
                    allowed = new[] { ObserveProperty, UnobserveProperty };
                    break;
                default:
                    return $"Unknown adsv:service {Service}; the binding defines Read, Write and AddDeviceNotification.";
            }

            foreach (string op in Op)
            {
                if (Array.IndexOf(allowed, op) < 0)
                {
                    return $"adsv:service {Service} does not perform the operation {op}.";
                }
            }

            if (Service != AdsServices.AddDeviceNotification && notificationTerms)
            {
                return "adsv:transmissionMode, adsv:cycleTime and adsv:maxDelay require adsv:service AddDeviceNotification.";
            }

            if (TransmissionMode != null && TransmissionMode != AdsTransmissionModes.Cyclic && TransmissionMode != AdsTransmissionModes.OnChange)
            {
                return $"Unknown adsv:transmissionMode {TransmissionMode}; the binding defines cyclic and onChange.";
            }

            return null;
        }

        private static bool IsUnsignedInt(long? value)
        {
            return !value.HasValue || (value.Value >= 0 && value.Value <= uint.MaxValue);
        }

        /// <summary>Applies <c>adsv:scale</c> and <c>adsv:offset</c> to a value read from the device.</summary>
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

            AdsDataType type = DataType.Value;
            double raw = (Convert.ToDouble(value, CultureInfo.InvariantCulture) - (Offset ?? 0.0)) / (Scale ?? 1.0);
            if (type == AdsDataType.REAL || type == AdsDataType.LREAL)
            {
                return raw;
            }

            raw = Math.Round(raw, MidpointRounding.AwayFromZero);
            AdsDataTypes.Range(type, out double min, out double max);

            // long/ulong bounds round up as doubles, so stay just inside them.
            if (raw >= max)
            {
                return max >= long.MaxValue ? BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(max) - 1) : max;
            }

            return raw <= min ? min : raw;
        }
    }

    /// <summary>
    /// A variable address of the binding: a symbol name such as <c>MAIN.fTemperature</c>
    /// or <c>GVL.aValues[3]</c>, or an index group and offset such as <c>0xF020/4</c>.
    /// </summary>
    public sealed class AdsAddress
    {
        /// <summary>Flag bits, %MX.</summary>
        public const uint FlagBits = 0x4021;

        /// <summary>Input bits, %IX.</summary>
        public const uint InputBits = 0xF021;

        /// <summary>Output bits, %QX.</summary>
        public const uint OutputBits = 0xF031;

        private static readonly Regex s_symbol = new Regex(
            @"^\.?[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*|\[-?[0-9]+\])*$",
            RegexOptions.CultureInvariant);

        private static readonly Regex s_index = new Regex(
            @"^(0x[0-9A-Fa-f]+|[0-9]+)/(0x[0-9A-Fa-f]+|[0-9]+)$",
            RegexOptions.CultureInvariant);

        /// <summary>The symbol name, when the href names one.</summary>
        public string Symbol { get; set; }

        /// <summary>The index group, when the variable is addressed by index group and offset.</summary>
        public uint? IndexGroup { get; set; }

        /// <summary>The index offset, when the variable is addressed by index group and offset.</summary>
        public uint? IndexOffset { get; set; }

        /// <summary>True when the variable is accessed by index group and offset rather than by a symbol handle.</summary>
        public bool IsIndexAddress => IndexGroup.HasValue && IndexOffset.HasValue;

        /// <summary>True when the address is in one of the bit index groups 0x4021, 0xF021 and 0xF031.</summary>
        public bool IsBitGroup => IndexGroup.HasValue && (IndexGroup.Value == FlagBits || IndexGroup.Value == InputBits || IndexGroup.Value == OutputBits);

        /// <summary>A key that is equal for addresses of the same location; symbol names are not case-sensitive.</summary>
        public string Key => IsIndexAddress
            ? string.Format(CultureInfo.InvariantCulture, "0x{0:X}/{1}", IndexGroup.Value, IndexOffset.Value)
            : Symbol.ToUpperInvariant();

        public override string ToString()
        {
            return IsIndexAddress ? string.Format(CultureInfo.InvariantCulture, "0x{0:X}/{1}", IndexGroup.Value, IndexOffset.Value) : Symbol;
        }

        /// <summary>True when <paramref name="name"/> is a symbol name of the binding grammar.</summary>
        public static bool IsSymbolName(string name)
        {
            return name != null && s_symbol.IsMatch(name);
        }

        /// <summary>
        /// The percent-decoded address carried by a form href: relative (<c>MAIN.x</c>,
        /// <c>./MAIN.x</c>) or absolute (<c>ads://host/netId:port/MAIN.x</c>). The legacy
        /// <c>?bytes</c> suffix is ignored. Null when the href is not an ads URI.
        /// </summary>
        public static string FromHref(string href)
        {
            string text = href == null ? string.Empty : href.Trim();
            int query = text.IndexOfAny(new[] { '?', '#' });
            if (query >= 0)
            {
                text = text.Substring(0, query);
            }

            if (text.StartsWith(AdsEndpoint.Scheme + ":", StringComparison.OrdinalIgnoreCase))
            {
                if (AdsEndpoint.TryParseAbsolute(text, out _, out string path) != null)
                {
                    return null;
                }

                text = path;
            }
            else if (text.StartsWith("./", StringComparison.Ordinal))
            {
                text = text.Substring(2);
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
        /// The relative href of an address, with the reserved characters of a symbol
        /// name percent-encoded, in particular <c>[</c> as <c>%5B</c> and <c>]</c> as <c>%5D</c>.
        /// </summary>
        public static string ToHref(string address)
        {
            var builder = new StringBuilder();
            foreach (char c in address ?? string.Empty)
            {
                switch (c)
                {
                    case '%': builder.Append("%25"); break;
                    case '[': builder.Append("%5B"); break;
                    case ']': builder.Append("%5D"); break;
                    case '?': builder.Append("%3F"); break;
                    case '#': builder.Append("%23"); break;
                    case ' ': builder.Append("%20"); break;
                    case ':': builder.Append("%3A"); break;
                    default: builder.Append(c); break;
                }
            }

            return builder.ToString();
        }

        /// <summary>Parses a decoded address; returns null on success, otherwise the reason.</summary>
        public static string TryParse(string text, out AdsAddress address)
        {
            address = null;
            string value = text == null ? string.Empty : text.Trim();
            if (value.Length == 0)
            {
                return "The href names no variable; it needs a symbol name or indexGroup/indexOffset.";
            }

            Match index = s_index.Match(value);
            if (index.Success)
            {
                if (!TryParseNumber(index.Groups[1].Value, out uint group) || !TryParseNumber(index.Groups[2].Value, out uint offset))
                {
                    return $"The index group and offset of {value} must be unsignedInt values.";
                }

                address = new AdsAddress { IndexGroup = group, IndexOffset = offset };
                return null;
            }

            if (s_symbol.IsMatch(value))
            {
                address = new AdsAddress { Symbol = value };
                return null;
            }

            return $"{value} is neither a symbol name nor an indexGroup/indexOffset address.";
        }

        private static bool TryParseNumber(string text, out uint value)
        {
            return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? uint.TryParse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
                : uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }
    }

    /// <summary>ADS data types of the binding (<c>adsv:BOOL</c> ... <c>adsv:DT</c>).</summary>
    public enum AdsDataType
    {
        BOOL,
        BYTE,
        WORD,
        DWORD,
        LWORD,
        SINT,
        USINT,
        INT,
        UINT,
        DINT,
        UDINT,
        LINT,
        ULINT,
        REAL,
        LREAL,
        STRING,
        WSTRING,
        TIME,
        LTIME,
        TOD,
        DATE,
        DT
    }

    /// <summary>Parses, sizes and classifies <see cref="AdsDataType"/> values.</summary>
    public static class AdsDataTypes
    {
        /// <summary>The binding term for <paramref name="type"/>, such as <c>adsv:INT</c>.</summary>
        public static string ToTerm(AdsDataType type) => AdsForm.Prefix + ":" + type;

        /// <summary>Parses a type written as the term <c>adsv:INT</c> or the bare name <c>INT</c>.</summary>
        public static bool TryParse(string text, out AdsDataType type)
        {
            type = default(AdsDataType);
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string name = text.Trim();
            if (name.StartsWith(AdsForm.Prefix + ":", StringComparison.Ordinal))
            {
                name = name.Substring(AdsForm.Prefix.Length + 1);
            }
            else if (name.StartsWith(AdsForm.BindingNamespace + "#", StringComparison.Ordinal))
            {
                name = name.Substring(AdsForm.BindingNamespace.Length + 1);
            }
            else if (name.IndexOf(':') >= 0)
            {
                return false;
            }

            foreach (AdsDataType value in Enum.GetValues(typeof(AdsDataType)))
            {
                if (value.ToString() == name)
                {
                    type = value;
                    return true;
                }
            }

            return false;
        }

        /// <summary>The size of a value in bytes; strings hold <paramref name="length"/> characters and a terminator.</summary>
        public static long ByteSize(AdsDataType type, long length = AdsForm.DefaultStringLength)
        {
            switch (type)
            {
                case AdsDataType.BOOL:
                case AdsDataType.BYTE:
                case AdsDataType.SINT:
                case AdsDataType.USINT:
                    return 1;
                case AdsDataType.WORD:
                case AdsDataType.INT:
                case AdsDataType.UINT:
                    return 2;
                case AdsDataType.DWORD:
                case AdsDataType.DINT:
                case AdsDataType.UDINT:
                case AdsDataType.REAL:
                case AdsDataType.TIME:
                case AdsDataType.TOD:
                case AdsDataType.DATE:
                case AdsDataType.DT:
                    return 4;
                case AdsDataType.STRING:
                    return length + 1;
                case AdsDataType.WSTRING:
                    return 2 * (length + 1);
                default:
                    return 8;
            }
        }

        public static bool IsString(AdsDataType type) => type == AdsDataType.STRING || type == AdsDataType.WSTRING;

        public static bool IsInteger(AdsDataType type)
        {
            switch (type)
            {
                case AdsDataType.BYTE:
                case AdsDataType.WORD:
                case AdsDataType.DWORD:
                case AdsDataType.LWORD:
                case AdsDataType.SINT:
                case AdsDataType.USINT:
                case AdsDataType.INT:
                case AdsDataType.UINT:
                case AdsDataType.DINT:
                case AdsDataType.UDINT:
                case AdsDataType.LINT:
                case AdsDataType.ULINT:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>True for the integer and floating-point types, to which <c>adsv:scale</c> and <c>adsv:offset</c> apply.</summary>
        public static bool IsNumeric(AdsDataType type) => IsInteger(type) || type == AdsDataType.REAL || type == AdsDataType.LREAL;

        /// <summary>The WoT data schema type the binding recommends for <paramref name="type"/>.</summary>
        public static TypeEnum WotTypeOf(AdsDataType type)
        {
            if (type == AdsDataType.BOOL)
            {
                return TypeEnum.Boolean;
            }

            if (IsInteger(type))
            {
                return TypeEnum.Integer;
            }

            return type == AdsDataType.REAL || type == AdsDataType.LREAL ? TypeEnum.Number : TypeEnum.String;
        }

        /// <summary>The <c>minimum</c> and <c>maximum</c> the binding recommends for the data schema of <paramref name="type"/>.</summary>
        public static void SchemaBounds(AdsDataType type, out long? minimum, out long? maximum)
        {
            minimum = null;
            maximum = null;
            switch (type)
            {
                case AdsDataType.BYTE:
                case AdsDataType.USINT:
                    minimum = 0; maximum = byte.MaxValue; break;
                case AdsDataType.SINT:
                    minimum = sbyte.MinValue; maximum = sbyte.MaxValue; break;
                case AdsDataType.WORD:
                case AdsDataType.UINT:
                    minimum = 0; maximum = ushort.MaxValue; break;
                case AdsDataType.INT:
                    minimum = short.MinValue; maximum = short.MaxValue; break;
                case AdsDataType.DINT:
                    minimum = int.MinValue; maximum = int.MaxValue; break;
                case AdsDataType.DWORD:
                case AdsDataType.UDINT:
                case AdsDataType.LWORD:
                case AdsDataType.ULINT:
                    minimum = 0; break;
            }
        }

        /// <summary>The range of an integer type, as doubles.</summary>
        public static void Range(AdsDataType type, out double minimum, out double maximum)
        {
            switch (type)
            {
                case AdsDataType.BYTE:
                case AdsDataType.USINT: minimum = 0; maximum = byte.MaxValue; break;
                case AdsDataType.SINT: minimum = sbyte.MinValue; maximum = sbyte.MaxValue; break;
                case AdsDataType.WORD:
                case AdsDataType.UINT: minimum = 0; maximum = ushort.MaxValue; break;
                case AdsDataType.INT: minimum = short.MinValue; maximum = short.MaxValue; break;
                case AdsDataType.DWORD:
                case AdsDataType.UDINT: minimum = 0; maximum = uint.MaxValue; break;
                case AdsDataType.DINT: minimum = int.MinValue; maximum = int.MaxValue; break;
                case AdsDataType.LWORD:
                case AdsDataType.ULINT: minimum = 0; maximum = ulong.MaxValue; break;
                case AdsDataType.LINT: minimum = long.MinValue; maximum = long.MaxValue; break;
                default: minimum = double.MinValue; maximum = double.MaxValue; break;
            }
        }
    }

    /// <summary>The ADS services a form can name in <c>adsv:service</c>.</summary>
    public static class AdsServices
    {
        public const string Read = "Read";
        public const string Write = "Write";
        public const string AddDeviceNotification = "AddDeviceNotification";
    }

    /// <summary>The values of <c>adsv:transmissionMode</c>.</summary>
    public static class AdsTransmissionModes
    {
        public const string Cyclic = "cyclic";
        public const string OnChange = "onChange";
    }

    /// <summary>
    /// The endpoint of an ADS device, <c>ads://host[:port][/amsNetId:amsPort][/]</c>.
    /// The legacy base <c>ads://localAddress:plcAddress:amsPort</c> of Thing Descriptions
    /// written before the binding is also read; it carries the source AMS Net ID that
    /// the binding leaves to the configuration of the Consumer.
    /// </summary>
    public sealed class AdsEndpoint
    {
        public const string Scheme = "ads";

        /// <summary>The AMS/TCP port.</summary>
        public const int DefaultTcpPort = 48898;

        /// <summary>The AMS port of the first TwinCAT 3 PLC runtime.</summary>
        public const int DefaultAmsPort = 851;

        private static readonly Regex s_netIdAndPort = new Regex(
            @"^([0-9]{1,3}(?:\.[0-9]{1,3}){5}):([0-9]+)$",
            RegexOptions.CultureInvariant);

        private static readonly Regex s_legacy = new Regex(
            @"^ads://([0-9]{1,3}(?:\.[0-9]{1,3}){3}):([0-9]{1,3}(?:\.[0-9]{1,3}){3}):([0-9]+)/?$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>Host name or IPv4 address of the device.</summary>
        public string Host { get; set; }

        /// <summary>AMS/TCP port of the device.</summary>
        public int TcpPort { get; set; } = DefaultTcpPort;

        /// <summary>AMS Net ID of the target device.</summary>
        public string TargetNetId { get; set; }

        /// <summary>AMS port of the target component.</summary>
        public int AmsPort { get; set; } = DefaultAmsPort;

        /// <summary>The source AMS Net ID of a legacy base; null for a binding endpoint.</summary>
        public string SourceNetId { get; set; }

        /// <summary>True when the endpoint was written in the legacy format.</summary>
        public bool IsLegacy { get; set; }

        /// <summary>
        /// True when the endpoint names no AMS Net ID, so the target AMS Net ID is assumed to be the IPv4 address of
        /// the host followed by ".1.1". TwinCAT does not require that, so the asset asks the device for its AMS Net ID.
        /// </summary>
        public bool TargetNetIdAssumed { get; set; }

        /// <summary>A copy of the endpoint that addresses the AMS Net ID <paramref name="targetNetId"/>.</summary>
        public AdsEndpoint WithTargetNetId(string targetNetId)
        {
            return new AdsEndpoint
            {
                Host = Host,
                TcpPort = TcpPort,
                TargetNetId = targetNetId,
                AmsPort = AmsPort,
                SourceNetId = SourceNetId,
                IsLegacy = IsLegacy,
                TargetNetIdAssumed = false
            };
        }

        /// <summary>The endpoint as the base URI of a Thing Description, with the AMS Net ID and AMS port and a trailing slash.</summary>
        public string ToBaseUri()
        {
            string port = TcpPort == DefaultTcpPort ? string.Empty : ":" + TcpPort.ToString(CultureInfo.InvariantCulture);
            return Scheme + "://" + Host + port + "/" + TargetNetId + ":" + AmsPort.ToString(CultureInfo.InvariantCulture) + "/";
        }

        public override string ToString() => ToBaseUri();

        /// <summary>True when both endpoints address the same component of the same device.</summary>
        public bool SameTarget(AdsEndpoint other)
        {
            return other != null
                && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase)
                && TcpPort == other.TcpPort
                && TargetNetId == other.TargetNetId
                && AmsPort == other.AmsPort;
        }

        /// <summary>True when <paramref name="text"/> is an AMS Net ID of six octets.</summary>
        public static bool IsNetId(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string[] octets = text.Trim().Split('.');
            if (octets.Length != 6)
            {
                return false;
            }

            foreach (string octet in octets)
            {
                if (octet.Length == 0 || octet.Length > 3 || !byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Parses an endpoint; returns null on success, otherwise the reason.</summary>
        public static string TryParse(string uri, out AdsEndpoint endpoint)
        {
            endpoint = null;
            string text = uri == null ? string.Empty : uri.Trim();

            Match legacy = s_legacy.Match(text);
            if (legacy.Success)
            {
                if (!IsIPv4(legacy.Groups[1].Value) || !IsIPv4(legacy.Groups[2].Value) || !TryParsePort(legacy.Groups[3].Value, out int amsPort))
                {
                    return "The legacy endpoint ads://localAddress:plcAddress:amsPort needs two IPv4 addresses and an AMS port from 1 to 65535.";
                }

                endpoint = new AdsEndpoint
                {
                    Host = legacy.Groups[2].Value,
                    TargetNetId = legacy.Groups[2].Value + ".1.1",
                    SourceNetId = legacy.Groups[1].Value + ".1.1",
                    AmsPort = amsPort,
                    IsLegacy = true,
                    TargetNetIdAssumed = true
                };

                return null;
            }

            string problem = TryParseAbsolute(text, out endpoint, out string path);
            if (problem != null)
            {
                return problem;
            }

            if (path.Length > 0)
            {
                endpoint = null;
                return "The first path segment of an ADS endpoint must be amsNetId:amsPort, as in ads://192.168.0.10/192.168.0.10.1.1:851/.";
            }

            return null;
        }

        /// <summary>
        /// Resolves a form href against the base of a Thing Description, as in RFC 3986,
        /// into the target endpoint and the percent-decoded variable address.
        /// Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryResolve(string baseUri, string href, out AdsEndpoint target, out string address)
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
            if (reference.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase))
            {
                absolute = reference;
            }
            else
            {
                string problem = TryParse(baseUri, out AdsEndpoint baseEndpoint);
                if (problem != null && !(baseUri ?? string.Empty).Trim().StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase))
                {
                    return "The base of the Thing Description is not an ads URI.";
                }

                if (baseEndpoint != null && baseEndpoint.IsLegacy)
                {
                    // A legacy base is not a hierarchical URI, so its hrefs are plain addresses.
                    target = baseEndpoint;
                    address = AdsAddress.FromHref(reference);
                    return address == null ? $"The href {href} is not a valid address." : null;
                }

                if (reference.StartsWith("//", StringComparison.Ordinal))
                {
                    return "A form href must be relative to the base or an absolute ads URI.";
                }

                string text = baseUri.Trim();
                int baseQuery = text.IndexOfAny(new[] { '?', '#' });
                if (baseQuery >= 0)
                {
                    text = text.Substring(0, baseQuery);
                }

                int authorityEnd = text.IndexOf('/', Scheme.Length + 3);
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

        /// <summary>
        /// Parses an absolute ads URI into its endpoint and the path after the optional
        /// <c>amsNetId:amsPort</c> segment, which is the still percent-encoded address.
        /// Returns null on success, otherwise the reason.
        /// </summary>
        public static string TryParseAbsolute(string uri, out AdsEndpoint endpoint, out string path)
        {
            endpoint = null;
            path = null;
            string text = uri == null ? string.Empty : uri.Trim();
            string prefix = Scheme + "://";
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return "An ADS endpoint has the format ads://host[:port][/amsNetId:amsPort][/].";
            }

            string rest = text.Substring(prefix.Length);
            if (rest.IndexOfAny(new[] { '?', '#' }) >= 0)
            {
                return "An ADS URI has no query or fragment.";
            }

            int slash = rest.IndexOf('/');
            string authority = slash < 0 ? rest : rest.Substring(0, slash);
            string remainder = slash < 0 ? string.Empty : rest.Substring(slash + 1);

            if (authority.IndexOf('@') >= 0)
            {
                return "An ADS URI has no user information.";
            }

            if (authority.StartsWith("[", StringComparison.Ordinal))
            {
                return "IPv6 is not supported by the AMS router and must not be used in an ADS URI.";
            }

            string host = authority;
            int tcpPort = DefaultTcpPort;
            int colon = authority.IndexOf(':');
            if (colon >= 0)
            {
                if (authority.IndexOf(':', colon + 1) >= 0)
                {
                    return "An ADS endpoint has the format ads://host[:port][/amsNetId:amsPort][/].";
                }

                host = authority.Substring(0, colon);
                if (!TryParsePort(authority.Substring(colon + 1), out tcpPort))
                {
                    return "The port of an ADS endpoint must be a number from 1 to 65535.";
                }
            }

            UriHostNameType hostType = host.Length == 0 ? UriHostNameType.Unknown : Uri.CheckHostName(host);
            if (hostType == UriHostNameType.IPv6)
            {
                return "IPv6 is not supported by the AMS router and must not be used in an ADS URI.";
            }

            if (hostType != UriHostNameType.IPv4 && hostType != UriHostNameType.Dns)
            {
                return "An ADS endpoint needs an IPv4 address or a host name.";
            }

            string targetNetId = null;
            int amsPort = DefaultAmsPort;
            int segmentEnd = remainder.IndexOf('/');
            string segment = segmentEnd < 0 ? remainder : remainder.Substring(0, segmentEnd);
            Match netId = s_netIdAndPort.Match(segment);
            if (netId.Success)
            {
                if (!IsNetId(netId.Groups[1].Value) || !TryParsePort(netId.Groups[2].Value, out amsPort))
                {
                    return "The AMS Net ID needs six octets from 0 to 255 and the AMS port must be a number from 1 to 65535.";
                }

                targetNetId = netId.Groups[1].Value;
                remainder = segmentEnd < 0 ? string.Empty : remainder.Substring(segmentEnd + 1);
            }

            if (targetNetId == null)
            {
                if (hostType != UriHostNameType.IPv4 || !IsIPv4(host))
                {
                    return "The AMS Net ID must be given when the host is a name, as in ads://plc01/5.24.37.144.1.1:851/.";
                }

                targetNetId = host + ".1.1";
            }

            endpoint = new AdsEndpoint
            {
                Host = host,
                TcpPort = tcpPort,
                TargetNetId = targetNetId,
                AmsPort = amsPort,
                TargetNetIdAssumed = !netId.Success
            };

            path = remainder;
            return null;
        }

        private static string RemoveDotSegments(string path)
        {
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

        private static bool TryParsePort(string text, out int port)
        {
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port >= 1 && port <= 65535;
        }

        private static bool IsIPv4(string text)
        {
            string[] octets = text.Split('.');
            if (octets.Length != 4)
            {
                return false;
            }

            foreach (string octet in octets)
            {
                if (octet.Length == 0 || octet.Length > 3 || !byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Reads a JSON string or array of strings as an array.</summary>
    internal sealed class StringOrArrayConverter : JsonConverter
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
