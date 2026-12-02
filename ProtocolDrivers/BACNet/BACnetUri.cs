namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO.BACnet;
    using System.Linq;
    using System.Text.RegularExpressions;

    /// <summary>How the value of a query key of a 'bacnet' URI is supplied: as a literal or by a URI variable.</summary>
    public sealed record BACnetUriParameter(string Literal, string Variable);

    /// <summary>A parsed 'bacnet' URI: bacnet://device/object-type,instance[/property[/index]][?key=value&amp;...].</summary>
    public sealed class BACnetHref
    {
        /// <summary>The device instance; null for .this or an href relative to the base.</summary>
        public uint? Device { get; init; }

        public uint ObjectType { get; init; }

        public uint Instance { get; init; }

        public uint PropertyId { get; init; }

        public uint? ArrayIndex { get; init; }

        /// <summary>True when the href names no property, so it addresses present-value.</summary>
        public bool PropertyOmitted { get; init; }

        public IReadOnlyDictionary<string, BACnetUriParameter> Parameters { get; init; } = new Dictionary<string, BACnetUriParameter>();
    }

    /// <summary>The 'bacnet' URI scheme of the W3C WoT BACnet binding (Annex Q.8 of ASHRAE 135 with query parameters).</summary>
    public static class BACnetUri
    {
        public const string Scheme = "bacnet";

        public const uint MaxObjectType = 1023;

        public const uint MaxInstance = 4194303;

        public const uint PresentValue = 85;

        public const uint DeviceObjectType = 8;

        public const uint FileObjectType = 10;

        public const uint NotificationClassObjectType = 15;

        public const string CommandPriority = "commandPriority";

        public const string Relinquish = "relinquish";

        public const string CovIncrement = "covIncrement";

        private const string ObjectTypePrefix = "OBJECT_";

        private const string PropertyPrefix = "PROP_";

        private static readonly Regex s_expression = new(@"\{([?&])([^{}]*)\}", RegexOptions.CultureInvariant);

        private static readonly Regex s_number = new("^(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant);

        private static readonly Regex s_identifier = new("^[a-z][A-Za-z0-9]*(-[A-Za-z0-9]+)*$", RegexOptions.CultureInvariant);

        private static readonly Lazy<Dictionary<string, uint>> s_objectTypes = new(() => Identifiers<BacnetObjectTypes>(ObjectTypePrefix));

        private static readonly Lazy<Dictionary<string, uint>> s_properties = new(() => Identifiers<BacnetPropertyIds>(PropertyPrefix));

        private static readonly string[] s_keys = [CommandPriority, Relinquish, CovIncrement];

        /// <summary>
        /// Parses the base of a Thing Description, bacnet://host[:port]/device-instance, which names the BACnet/IP
        /// address of the device and its device instance. Returns null, or the problem.
        /// </summary>
        public static string TryParseBase(string uri, out string host, out int port, out uint device)
        {
            host = null;
            port = 0xBAC0;
            device = 0;
            if (string.IsNullOrWhiteSpace(uri)
                || !Uri.TryCreate(uri.Trim(), UriKind.Absolute, out Uri parsed)
                || !string.Equals(parsed.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(parsed.Host))
            {
                return $"The base {uri} is not of the form bacnet://host[:port]/device-instance.";
            }

            string path = parsed.AbsolutePath.Trim('/');
            if (!TryParseNumber(path, out device) || device >= MaxInstance)
            {
                return $"The base {uri} names no device instance in the range 0 to {MaxInstance - 1}; expected bacnet://host[:port]/device-instance.";
            }

            host = parsed.Host;
            if (!parsed.IsDefaultPort && parsed.Port > 0)
            {
                port = parsed.Port;
            }

            return null;
        }

        /// <summary>Parses the href of a Form. Returns null, or the problem.</summary>
        public static string TryParseHref(string href, out BACnetHref result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(href))
            {
                return "The Form has no href.";
            }

            Dictionary<string, BACnetUriParameter> parameters = new(StringComparer.Ordinal);
            string problem = null;
            string text = s_expression.Replace(href.Trim(), match =>
            {
                foreach (string name in match.Groups[2].Value.Split(','))
                {
                    problem ??= AddParameter(parameters, name.Trim(), new BACnetUriParameter(null, name.Trim()));
                }

                return string.Empty;
            });

            if (problem != null)
            {
                return problem;
            }

            int query = text.IndexOf('?', StringComparison.Ordinal);
            string path = query < 0 ? text : text.Substring(0, query);
            if (path.Contains('{', StringComparison.Ordinal) || path.Contains('}', StringComparison.Ordinal))
            {
                return $"The href {href} has a URI template expression in its path; only query parameters may be URI variables.";
            }

            if (query >= 0)
            {
                problem = ParseQuery(text.Substring(query + 1), parameters);
                if (problem != null)
                {
                    return $"The href {href} is not valid: {problem}";
                }
            }

            uint? device = null;
            const string prefix = Scheme + "://";
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string rest = path.Substring(prefix.Length);
                int slash = rest.IndexOf('/', StringComparison.Ordinal);
                if (slash < 0)
                {
                    return $"The href {href} names no object; expected bacnet://device/object-type,instance[/property[/index]].";
                }

                string authority = rest.Substring(0, slash);
                if (authority != ".this")
                {
                    if (!TryParseNumber(authority, out uint number) || number > MaxInstance)
                    {
                        return $"The device {authority} of the href {href} is neither .this nor a device instance up to {MaxInstance}.";
                    }

                    device = number;
                }

                path = rest.Substring(slash + 1);
            }
            else if (Regex.IsMatch(path, "^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant))
            {
                return $"The href {href} does not use the bacnet scheme.";
            }
            else
            {
                path = path.StartsWith("./", StringComparison.Ordinal) ? path.Substring(2) : path.TrimStart('/');
            }

            string[] segments = path.TrimEnd('/').Split('/');
            if (segments.Length == 0 || segments.Length > 3 || segments.Any(string.IsNullOrEmpty))
            {
                return $"The href {href} is not of the form bacnet://device/object-type,instance[/property[/index]].";
            }

            string[] objectId = segments[0].Split(',');
            if (objectId.Length != 2)
            {
                return $"The object {segments[0]} of the href {href} is not of the form object-type,instance.";
            }

            if (!TryParseObjectType(objectId[0], out uint objectType))
            {
                return $"The object type {objectId[0]} of the href {href} is neither a number up to {MaxObjectType} nor a BACnetObjectType identifier.";
            }

            if (!TryParseNumber(objectId[1], out uint instance) || instance > MaxInstance)
            {
                return $"The object instance {objectId[1]} of the href {href} is not a number up to {MaxInstance}.";
            }

            bool propertyOmitted = segments.Length < 2;
            uint propertyId = PresentValue;
            if (!propertyOmitted && !TryParseProperty(segments[1], out propertyId))
            {
                return $"The property {segments[1]} of the href {href} is neither a number nor a BACnetPropertyIdentifier identifier.";
            }

            if (propertyOmitted && objectType == FileObjectType)
            {
                return $"The href {href} addresses the content of a File object, which needs Stream Access; the binding driver does not support it.";
            }

            uint? arrayIndex = null;
            if (segments.Length == 3)
            {
                if (!TryParseNumber(segments[2], out uint index) || index == uint.MaxValue)
                {
                    return $"The array index {segments[2]} of the href {href} is not a number below {uint.MaxValue}.";
                }

                arrayIndex = index;
            }

            result = new BACnetHref
            {
                Device = device,
                ObjectType = objectType,
                Instance = instance,
                PropertyId = propertyId,
                ArrayIndex = arrayIndex,
                PropertyOmitted = propertyOmitted,
                Parameters = parameters
            };

            return null;
        }

        /// <summary>The IRI of an object, as events and ObjectIdentifier values report it.</summary>
        public static string ObjectIri(uint device, uint objectType, uint instance) =>
            string.Create(CultureInfo.InvariantCulture, $"{Scheme}://{device}/{objectType},{instance}");

        /// <summary>Parses an object IRI, bacnet://device/type,instance, or a bare type,instance.</summary>
        public static bool TryParseObjectIri(string iri, out uint? device, out uint objectType, out uint instance)
        {
            device = null;
            objectType = 0;
            instance = 0;
            if (string.IsNullOrWhiteSpace(iri) || TryParseHref(iri, out BACnetHref href) != null
                || !href.PropertyOmitted || href.Parameters.Count > 0)
            {
                return false;
            }

            device = href.Device;
            objectType = href.ObjectType;
            instance = href.Instance;
            return true;
        }

        public static bool TryParseObjectType(string text, out uint objectType)
        {
            if (TryParseNumber(text, out objectType))
            {
                return objectType <= MaxObjectType;
            }

            return s_identifier.IsMatch(text ?? string.Empty) && s_objectTypes.Value.TryGetValue(text, out objectType);
        }

        public static bool TryParseProperty(string text, out uint propertyId)
        {
            if (TryParseNumber(text, out propertyId))
            {
                return true;
            }

            return s_identifier.IsMatch(text ?? string.Empty) && s_properties.Value.TryGetValue(text, out propertyId);
        }

        /// <summary>The identifier of an object type, such as analog-input, or its number when it has none.</summary>
        public static string ObjectTypeName(uint objectType) => NameOf(s_objectTypes.Value, objectType);

        /// <summary>A decimal number without leading zeros, as the URI grammar defines it.</summary>
        public static bool TryParseNumber(string text, out uint value)
        {
            value = 0;
            return text != null && s_number.IsMatch(text) && uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static string ParseQuery(string query, Dictionary<string, BACnetUriParameter> parameters)
        {
            if (query.Length == 0)
            {
                return null;
            }

            foreach (string pair in query.Split('&'))
            {
                int equals = pair.IndexOf('=', StringComparison.Ordinal);
                if (equals <= 0)
                {
                    return $"the query parameter {pair} is not of the form key=value.";
                }

                string key = Uri.UnescapeDataString(pair.Substring(0, equals));
                string value = pair.Substring(equals + 1);
                BACnetUriParameter parameter;
                if (value.Length > 2 && value[0] == '{' && value[^1] == '}' && value.IndexOfAny(['{', '}'], 1, value.Length - 2) < 0)
                {
                    parameter = new BACnetUriParameter(null, value.Substring(1, value.Length - 2));
                }
                else if (value.Contains('{', StringComparison.Ordinal) || value.Contains('}', StringComparison.Ordinal))
                {
                    return $"the value {value} of the query parameter {key} is neither a literal nor a URI variable {{name}}.";
                }
                else
                {
                    parameter = new BACnetUriParameter(Uri.UnescapeDataString(value), null);
                }

                string problem = AddParameter(parameters, key, parameter);
                if (problem != null)
                {
                    return problem;
                }
            }

            return null;
        }

        private static string AddParameter(Dictionary<string, BACnetUriParameter> parameters, string key, BACnetUriParameter parameter)
        {
            if (!s_keys.Contains(key, StringComparer.Ordinal))
            {
                return $"The query parameter {key} is not one of {string.Join(", ", s_keys)}.";
            }

            if (!parameters.TryAdd(key, parameter))
            {
                return $"The query parameter {key} is given more than once.";
            }

            return null;
        }

        private static Dictionary<string, uint> Identifiers<T>(string prefix)
            where T : struct, Enum
        {
            Dictionary<string, uint> identifiers = new(StringComparer.Ordinal);
            foreach (string name in Enum.GetNames<T>())
            {
                if (!name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string identifier = name.Substring(prefix.Length).ToLowerInvariant().Replace('_', '-');
                identifiers.TryAdd(identifier, Convert.ToUInt32(Enum.Parse<T>(name), CultureInfo.InvariantCulture));
            }

            return identifiers;
        }

        private static string NameOf(Dictionary<string, uint> identifiers, uint value)
        {
            foreach (KeyValuePair<string, uint> identifier in identifiers)
            {
                if (identifier.Value == value)
                {
                    return identifier.Key;
                }
            }

            return value.ToString(CultureInfo.InvariantCulture);
        }
    }
}
