namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    public enum MatterElementKind
    {
        Attribute,
        Command,
        Event
    }

    /// <summary>An element path of the binding: <c>{endpoint}/{cluster}/{attributes|commands|events}/{id}</c>.</summary>
    public sealed record MatterElementPath(ushort Endpoint, uint ClusterId, MatterElementKind Kind, uint ElementId);

    /// <summary>A tag created from a Form of the Matter binding, with the terms that its reads and writes need.</summary>
    public class MatterAssetTag : AssetTag
    {
        public MatterElementPath Path { get; set; }

        /// <summary>The <c>matterv:type</c> without its prefix, e.g. <c>int16</c>, or null when not given.</summary>
        public string MatterType { get; set; }

        public double Scale { get; set; } = 1.0;

        public double Offset { get; set; } = 0.0;

        public ushort? TimedRequestTimeoutMs { get; set; }

        public bool FabricFiltered { get; set; } = true;
    }

    /// <summary>
    /// Terms and value conversions of the W3C WoT Binding Template for Matter.
    /// </summary>
    public static class MatterProtocolBinding
    {
        public const string BindingNamespace = "https://www.w3.org/2026/wot/matter";

        public const string TypeTerm = "matterv:type";
        public const string PollingTimeTerm = "matterv:pollingTime";
        public const string TimedRequestTerm = "matterv:timedRequest";
        public const string FabricFilteredTerm = "matterv:fabricFiltered";
        public const string ScaleTerm = "matterv:scale";
        public const string OffsetTerm = "matterv:offset";

        private const string Scheme = "matter://";
        private const string TypePrefix = "matterv:";

        /// <summary>
        /// Parses an element path, relative or resolved against a <c>matter://</c> node URI.
        /// </summary>
        public static bool TryParseElementPath(string href, out MatterElementPath path)
        {
            path = null;
            if (string.IsNullOrWhiteSpace(href))
            {
                return false;
            }

            string relative = href.Trim();
            if (relative.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            {
                int slash = relative.IndexOf('/', Scheme.Length);
                if (slash < 0)
                {
                    return false;
                }

                relative = relative[(slash + 1)..];
            }
            else if (relative.StartsWith("./", StringComparison.Ordinal))
            {
                relative = relative[2..];
            }
            else if (relative.StartsWith('/'))
            {
                relative = relative[1..];
            }

            string[] segments = relative.Split('/');
            if (segments.Length != 4)
            {
                return false;
            }

            MatterElementKind kind;
            switch (segments[2])
            {
                case "attributes": kind = MatterElementKind.Attribute; break;
                case "commands": kind = MatterElementKind.Command; break;
                case "events": kind = MatterElementKind.Event; break;
                default: return false;
            }

            if (!TryParseNumber(segments[0], ushort.MaxValue, out ulong endpoint)
             || !TryParseNumber(segments[1], uint.MaxValue, out ulong cluster)
             || !TryParseNumber(segments[3], uint.MaxValue, out ulong element))
            {
                return false;
            }

            path = new MatterElementPath((ushort)endpoint, (uint)cluster, kind, (uint)element);
            return true;
        }

        /// <summary>
        /// Parses a node URI <c>matter://{compressed fabric ID}-{node ID}/</c>, with the IDs in 16 hexadecimal digits each.
        /// </summary>
        public static bool TryParseNodeUri(string uri, out ulong compressedFabricId, out ulong nodeId)
        {
            compressedFabricId = 0;
            nodeId = 0;
            if ((uri == null) || !uri.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string authority = uri[Scheme.Length..];
            int slash = authority.IndexOf('/');
            if (slash >= 0)
            {
                if (slash != authority.Length - 1)
                {
                    return false;
                }

                authority = authority[..slash];
            }

            return TryParseInstanceName(authority, out compressedFabricId, out nodeId);
        }

        /// <summary>
        /// Parses an operational instance name <c>{compressed fabric ID}-{node ID}</c>, without regard to case.
        /// </summary>
        public static bool TryParseInstanceName(string instanceName, out ulong compressedFabricId, out ulong nodeId)
        {
            compressedFabricId = 0;
            nodeId = 0;
            string[] parts = instanceName?.Split('-');
            return (parts != null)
                && (parts.Length == 2)
                && (parts[0].Length == 16)
                && (parts[1].Length == 16)
                && ulong.TryParse(parts[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out compressedFabricId)
                && ulong.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out nodeId);
        }

        public static string FormatInstanceName(ulong compressedFabricId, ulong nodeId)
        {
            return $"{compressedFabricId:X16}-{nodeId:X16}";
        }

        /// <summary>Reads the Matter binding terms of a Form into a tag.</summary>
        public static MatterAssetTag CreateTag(JObject form, MatterElementPath path)
        {
            MatterAssetTag tag = new() { Path = path, Address = (string)form["href"] };

            string matterType = (string)form[TypeTerm];
            if (matterType != null)
            {
                tag.MatterType = NormalizeType(matterType);
                tag.Type = tag.MatterType;
            }
            else if (form["type"] != null)
            {
                // the legacy xsd type of the Edge Translator
                GenericForm legacy = form.ToObject<GenericForm>();
                tag.Type = legacy.Type.ToString();
                tag.MatterType = FromLegacyType(legacy.Type);
            }

            JToken pollingTime = form[PollingTimeTerm] ?? form["pollingTime"];
            if (pollingTime != null)
            {
                tag.PollingInterval = pollingTime.Value<int>();
            }

            JToken scale = form[ScaleTerm];
            if (scale != null)
            {
                tag.Scale = scale.Value<double>();
                if (tag.Scale == 0)
                {
                    throw new ArgumentException($"{ScaleTerm} of '{tag.Address}' must not be zero.");
                }
            }

            JToken offset = form[OffsetTerm];
            if (offset != null)
            {
                tag.Offset = offset.Value<double>();
            }

            JToken fabricFiltered = form[FabricFilteredTerm];
            if (fabricFiltered != null)
            {
                tag.FabricFiltered = fabricFiltered.Value<bool>();
            }

            tag.TimedRequestTimeoutMs = ReadTimedRequest(form[TimedRequestTerm], tag.Address);

            return tag;
        }

        /// <summary>Reads <c>matterv:timedRequest</c>, a timeout of 1 to 65535 milliseconds.</summary>
        public static ushort? ReadTimedRequest(object value, string href)
        {
            if (value == null)
            {
                return null;
            }

            JToken token = value as JToken ?? JToken.FromObject(value);
            if (token.Type == JTokenType.Null)
            {
                return null;
            }

            if ((token.Type != JTokenType.Integer) || (token.Value<long>() < 1) || (token.Value<long>() > ushort.MaxValue))
            {
                throw new ArgumentException($"{TimedRequestTerm} of '{href}' must be an integer from 1 to 65535.");
            }

            return token.Value<ushort>();
        }

        /// <summary>Returns the Matter type without the prefix <c>matterv:</c>.</summary>
        public static string NormalizeType(string matterType)
        {
            return matterType.StartsWith(TypePrefix, StringComparison.Ordinal) ? matterType[TypePrefix.Length..] : matterType;
        }

        public static string FromLegacyType(TypeString type)
        {
            return type switch
            {
                TypeString.Boolean => "bool",
                TypeString.Float => "single",
                TypeString.Double => "double",
                TypeString.String => "string",
                TypeString.Short or TypeString.Integer or TypeString.Long or TypeString.Byte => "int64",
                _ => "uint64",
            };
        }

        /// <summary>
        /// Converts an application value to the CLR value that <see cref="Matter.Core.MatterTLV.AddObject"/> encodes
        /// as <paramref name="matterType"/>, applying the inverse of <c>matterv:scale</c> and <c>matterv:offset</c>.
        /// </summary>
        public static object EncodeValue(string matterType, object value, double scale = 1.0, double offset = 0.0)
        {
            if (value == null)
            {
                return null;
            }

            string type = NormalizeType(matterType ?? string.Empty);
            switch (type)
            {
                case "bool":
                    return Convert.ToBoolean(Unwrap(value), CultureInfo.InvariantCulture);

                case "string":
                    return Convert.ToString(Unwrap(value), CultureInfo.InvariantCulture);

                case "octstr":
                    object raw = Unwrap(value);
                    return raw as byte[] ?? Convert.FromBase64String(Convert.ToString(raw, CultureInfo.InvariantCulture));

                case "single":
                    return (float)ToRaw(value, scale, offset);

                case "double":
                    return ToRaw(value, scale, offset);

                case "struct":
                case "list":
                    throw new NotSupportedException($"Writing values of the Matter type '{type}' is not supported.");
            }

            int bits = IntegerBits(type, out bool signed);
            if (bits == 0)
            {
                throw new ArgumentException($"Unknown Matter type '{matterType}'.");
            }

            double rounded = Math.Round(ToRaw(value, scale, offset), MidpointRounding.AwayFromZero);
            if (signed)
            {
                double min = -Math.Pow(2, bits - 1);
                double max = Math.Pow(2, bits - 1) - 1;
                if ((rounded < min) || (rounded > max))
                {
                    throw new ArgumentOutOfRangeException(nameof(value), $"{value} is out of the range of the Matter type '{type}'.");
                }

                return (bits == 64) && (rounded >= long.MaxValue) ? long.MaxValue : (long)rounded;
            }
            else
            {
                double max = Math.Pow(2, bits) - 1;
                if ((rounded < 0) || (rounded > max))
                {
                    throw new ArgumentOutOfRangeException(nameof(value), $"{value} is out of the range of the Matter type '{type}'.");
                }

                return (bits == 64) && (rounded >= ulong.MaxValue) ? ulong.MaxValue : (ulong)rounded;
            }
        }

        /// <summary>
        /// Converts a decoded TLV value to the application value: octet strings become base64 and
        /// numbers are scaled with <c>matterv:scale</c> and <c>matterv:offset</c>.
        /// </summary>
        public static object DecodeValue(string matterType, object raw, double scale = 1.0, double offset = 0.0)
        {
            if (raw == null)
            {
                return null;
            }

            if (raw is byte[] bytes)
            {
                return Convert.ToBase64String(bytes);
            }

            bool isNumber = raw is long || raw is ulong || raw is float || raw is double;
            if (isNumber && ((scale != 1.0) || (offset != 0.0)))
            {
                return Convert.ToDouble(raw, CultureInfo.InvariantCulture) * scale + offset;
            }

            if ((raw is ulong || raw is long) && (NormalizeType(matterType ?? string.Empty) == "bool"))
            {
                return Convert.ToUInt64(raw, CultureInfo.InvariantCulture) != 0;
            }

            return raw;
        }

        private static double ToRaw(object value, double scale, double offset)
        {
            double number = Convert.ToDouble(Unwrap(value), CultureInfo.InvariantCulture);
            return (number - offset) / scale;
        }

        private static object Unwrap(object value)
        {
            return value is JValue jValue ? jValue.Value : value;
        }

        private static int IntegerBits(string type, out bool signed)
        {
            signed = false;
            string digits;
            if (type.StartsWith("uint", StringComparison.Ordinal))
            {
                digits = type[4..];
            }
            else if (type.StartsWith("int", StringComparison.Ordinal))
            {
                signed = true;
                digits = type[3..];
            }
            else if (type.StartsWith("enum", StringComparison.Ordinal) || type.StartsWith("map", StringComparison.Ordinal))
            {
                digits = type[(type[0] == 'e' ? 4 : 3)..];
            }
            else
            {
                return 0;
            }

            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int bits) || !ValidBits.Contains(bits))
            {
                return 0;
            }

            if (type.StartsWith("enum", StringComparison.Ordinal) && (bits > 16))
            {
                return 0;
            }

            if (type.StartsWith("map", StringComparison.Ordinal) && (bits % 8 != 0 || bits == 24 || bits == 40 || bits == 48 || bits == 56))
            {
                return 0;
            }

            return bits;
        }

        private static readonly HashSet<int> ValidBits = [8, 16, 24, 32, 40, 48, 56, 64];

        private static bool TryParseNumber(string text, ulong max, out ulong value)
        {
            value = 0;
            bool parsed = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? (text.Length > 2) && ulong.TryParse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
                : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
            return parsed && (value <= max);
        }
    }
}
