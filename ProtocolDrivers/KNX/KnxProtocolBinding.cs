namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Net;
    using System.Net.Sockets;

    /// <summary>
    /// A KNX group address. It is written in the three-level notation main/middle/sub (0-31/0-7/0-255),
    /// the two-level notation main/sub (0-31/0-2047) or as a free 16-bit number (1-65535).
    /// </summary>
    public readonly record struct KnxGroupAddress(ushort Value)
    {
        public int Main => Value >> 11;

        public int Middle => (Value >> 8) & 0x07;

        public int Sub => Value & 0xFF;

        /// <summary>Parses a group address; returns null on success, otherwise the reason it is invalid.</summary>
        public static string TryParse(string text, out KnxGroupAddress address)
        {
            address = default;
            if (string.IsNullOrWhiteSpace(text))
            {
                return "The group address is empty.";
            }

            string[] parts = text.Trim().Split('/');
            int[] numbers = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if ((parts[i].Length == 0) || (parts[i].Length > 5) || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                {
                    return $"The group address {text} is not of the form main/middle/sub, main/sub or a number.";
                }
            }

            int value;
            switch (numbers.Length)
            {
                case 3:
                    if ((numbers[0] > 31) || (numbers[1] > 7) || (numbers[2] > 255))
                    {
                        return $"The group address {text} is out of range; main/middle/sub are 0-31/0-7/0-255.";
                    }

                    value = (numbers[0] << 11) | (numbers[1] << 8) | numbers[2];
                    break;

                case 2:
                    if ((numbers[0] > 31) || (numbers[1] > 2047))
                    {
                        return $"The group address {text} is out of range; main/sub are 0-31/0-2047.";
                    }

                    value = (numbers[0] << 11) | numbers[1];
                    break;

                case 1:
                    if (numbers[0] > ushort.MaxValue)
                    {
                        return $"The group address {text} is out of range; a free group address is 1-65535.";
                    }

                    value = numbers[0];
                    break;

                default:
                    return $"The group address {text} is not of the form main/middle/sub, main/sub or a number.";
            }

            if (value == 0)
            {
                return "The group address 0/0/0 is the broadcast address and cannot be a datapoint.";
            }

            address = new KnxGroupAddress((ushort)value);
            return null;
        }

        /// <summary>Parses a group address; throws an <see cref="ArgumentException"/> when it is invalid.</summary>
        public static KnxGroupAddress Parse(string text)
        {
            string problem = TryParse(text, out KnxGroupAddress address);
            return problem == null ? address : throw new ArgumentException(problem, nameof(text));
        }

        /// <summary>The address in the three-level notation.</summary>
        public override string ToString()
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Main}/{Middle}/{Sub}");
        }
    }

    /// <summary>A KNX individual (physical) address area.line.device, 0-15.0-15.0-255.</summary>
    public readonly record struct KnxIndividualAddress(ushort Value)
    {
        /// <summary>Parses an individual address; returns null on success, otherwise the reason it is invalid.</summary>
        public static string TryParse(string text, out KnxIndividualAddress address)
        {
            address = default;
            string[] parts = text?.Trim().Split('.') ?? [];
            if ((parts.Length != 3)
                || !byte.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out byte area) || (area > 15)
                || !byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out byte line) || (line > 15)
                || !byte.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out byte device))
            {
                return $"The individual address {text} is not of the form area.line.device (0-15.0-15.0-255).";
            }

            address = new KnxIndividualAddress((ushort)((area << 12) | (line << 8) | device));
            return null;
        }

        public override string ToString()
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Value >> 12}.{(Value >> 8) & 0x0F}.{Value & 0xFF}");
        }
    }

    /// <summary>
    /// The KNXnet/IP endpoint of a Thing, knx://host[:port]/. A unicast host is a KNXnet/IP tunnelling
    /// server (an IP interface or router); a multicast host, normally 224.0.23.12, is a KNXnet/IP
    /// routing group on which the driver sends and receives routing indications.
    /// </summary>
    public sealed class KnxEndpoint
    {
        public const string Scheme = "knx";

        public const int DefaultPort = 3671;

        /// <summary>The KNXnet/IP system setup multicast address used for routing and discovery.</summary>
        public const string RoutingMulticastAddress = "224.0.23.12";

        public KnxEndpoint(string host, int port)
        {
            Host = host;
            Port = port;
        }

        public string Host { get; }

        public int Port { get; }

        /// <summary>True when the host is a multicast group, so KNXnet/IP routing rather than tunnelling is used.</summary>
        public bool IsRouting => IPAddress.TryParse(Host, out IPAddress ip) && IsMulticast(ip);

        public string ToBaseUri()
        {
            string host = (Host.Contains(':', StringComparison.Ordinal) && !Host.StartsWith('[')) ? $"[{Host}]" : Host;
            return string.Create(CultureInfo.InvariantCulture, $"{Scheme}://{host}:{Port}/");
        }

        public bool SameTarget(KnxEndpoint other)
        {
            return (other != null) && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) && (Port == other.Port);
        }

        public override string ToString()
        {
            return ToBaseUri();
        }

        /// <summary>
        /// Parses knx://host[:port][/][group address]; returns null on success, otherwise the reason it is invalid.
        /// The path, if any, is returned without its leading slash.
        /// </summary>
        public static string TryParseAbsolute(string uri, out KnxEndpoint endpoint, out string path)
        {
            endpoint = null;
            path = string.Empty;
            if (string.IsNullOrWhiteSpace(uri))
            {
                return "The endpoint is empty.";
            }

            if (!Uri.TryCreate(uri.Trim(), UriKind.Absolute, out Uri parsed) || !string.Equals(parsed.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return $"{uri} is not a {Scheme}:// URI.";
            }

            if (string.IsNullOrEmpty(parsed.Host))
            {
                return $"{uri} has no host.";
            }

            if (!string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment) || !string.IsNullOrEmpty(parsed.UserInfo))
            {
                return $"{uri} must not have user information, a query or a fragment.";
            }

            int port = parsed.Port <= 0 ? DefaultPort : parsed.Port;
            endpoint = new KnxEndpoint(parsed.IdnHost.Trim('[', ']'), port);
            path = Uri.UnescapeDataString(parsed.AbsolutePath).TrimStart('/');
            return null;
        }

        /// <summary>Parses the endpoint of a Thing, knx://host[:port][/]; returns null on success, otherwise the reason it is invalid.</summary>
        public static string TryParse(string uri, out KnxEndpoint endpoint)
        {
            string problem = TryParseAbsolute(uri, out endpoint, out string path);
            if ((problem == null) && (path.Length > 0))
            {
                endpoint = null;
                return $"The endpoint {uri} must not have a path; group addresses belong in the hrefs of the forms.";
            }

            return problem;
        }

        /// <summary>
        /// Resolves the href of a form against the base of the Thing to its endpoint and group address;
        /// returns null on success, otherwise the reason it is invalid.
        /// </summary>
        public static string TryResolve(string baseUri, string href, out KnxEndpoint target, out KnxGroupAddress address)
        {
            target = null;
            address = default;
            if (string.IsNullOrWhiteSpace(href))
            {
                return "href is required.";
            }

            string absolute = href.Trim();
            if (!absolute.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(baseUri))
                {
                    return $"The relative href {href} needs a base.";
                }

                if (absolute.StartsWith('/'))
                {
                    return $"The href {href} must be relative to the base, such as 1/2/3 or ./1/2/3, or an absolute knx:// URI.";
                }

                string problem = TryParse(baseUri, out KnxEndpoint baseEndpoint);
                if (problem != null)
                {
                    return problem;
                }

                if (absolute.StartsWith("./", StringComparison.Ordinal))
                {
                    absolute = absolute[2..];
                }

                if (absolute.IndexOfAny(['?', '#', ':']) >= 0)
                {
                    return $"The href {href} is not a group address.";
                }

                target = baseEndpoint;
                return KnxGroupAddress.TryParse(absolute, out address);
            }

            string absoluteProblem = TryParseAbsolute(absolute, out target, out string path);
            if (absoluteProblem != null)
            {
                return absoluteProblem;
            }

            return KnxGroupAddress.TryParse(path, out address);
        }

        private static bool IsMulticast(IPAddress ip)
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                return (ip.GetAddressBytes()[0] & 0xF0) == 0xE0;
            }

            return ip.IsIPv6Multicast;
        }
    }

    /// <summary>The Thing-level terms of the KNX binding.</summary>
    public sealed class KnxSettings
    {
        public const int DefaultTimeout = 3000;

        /// <summary>The individual address used as source of routing indications when none is configured.</summary>
        public const string DefaultIndividualAddress = "15.15.255";

        /// <summary>The time to wait for a group value response or a confirmation, in milliseconds.</summary>
        public int Timeout { get; init; } = DefaultTimeout;

        /// <summary>The source address of the telegrams sent over KNXnet/IP routing; a tunnelling server assigns its own.</summary>
        public KnxIndividualAddress IndividualAddress { get; init; } = new(0xFFFF);

        /// <summary>Reads the Thing-level terms knxv:timeout and knxv:individualAddress.</summary>
        public static KnxSettings FromThingDescription(ThingDescription td)
        {
            KnxSettings settings = new();
            if (td?.AdditionalData == null)
            {
                return settings;
            }

            int timeout = DefaultTimeout;
            if (td.AdditionalData.TryGetValue(KnxForm.Prefix + ":timeout", out object timeoutValue) && (timeoutValue != null))
            {
                JToken token = JToken.FromObject(timeoutValue);
                if ((token.Type != JTokenType.Integer) || (token.Value<long>() < 1) || (token.Value<long>() > 60000))
                {
                    throw new ArgumentException($"{KnxForm.Prefix}:timeout must be an integer number of milliseconds from 1 to 60000.");
                }

                timeout = token.Value<int>();
            }

            KnxIndividualAddress individualAddress = settings.IndividualAddress;
            if (td.AdditionalData.TryGetValue(KnxForm.Prefix + ":individualAddress", out object addressValue) && (addressValue != null))
            {
                string problem = KnxIndividualAddress.TryParse(addressValue.ToString(), out individualAddress);
                if (problem != null)
                {
                    throw new ArgumentException($"{KnxForm.Prefix}:individualAddress: {problem}");
                }
            }

            return new KnxSettings { Timeout = timeout, IndividualAddress = individualAddress };
        }
    }

    /// <summary>
    /// A form of the KNX binding. The href names the group address of the datapoint, relative to the base
    /// knx://host[:port]/ of the Thing; knxv:dpt names its KNX datapoint type.
    /// </summary>
    public sealed class KnxForm
    {
        public const string Prefix = "knxv";

        public const string BindingNamespace = "https://www.w3.org/2026/wot/knx";

        public const string ReadProperty = "readproperty";

        public const string WriteProperty = "writeproperty";

        public const string ObserveProperty = "observeproperty";

        public const long DefaultPollingTime = 1000;

        [JsonProperty("href")]
        public string Href { get; set; }

        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(KnxOpConverter))]
        public string[] Op { get; set; }

        [JsonProperty("contentType", NullValueHandling = NullValueHandling.Ignore)]
        public string ContentType { get; set; }

        /// <summary>The KNX datapoint type, such as <c>9.001</c>, <c>DPT-9</c> or <c>DPST-9-1</c>.</summary>
        [JsonProperty("knxv:dpt", NullValueHandling = NullValueHandling.Ignore)]
        public string Dpt { get; set; }

        /// <summary>
        /// The group address on which the device reports the state of the datapoint, when it differs from the
        /// group address in href that is written, as with a switch object and its status object.
        /// </summary>
        [JsonProperty("knxv:statusAddress", NullValueHandling = NullValueHandling.Ignore)]
        public string StatusAddress { get; set; }

        /// <summary>The interval in milliseconds at which the value is refreshed from the telegrams received.</summary>
        [JsonProperty("knxv:pollingTime", NullValueHandling = NullValueHandling.Ignore)]
        public long? PollingTime { get; set; }

        /// <summary>
        /// The age in milliseconds after which a value is requested again with a GroupValue_Read; without it a
        /// value is only requested when none has been received yet, as devices send their changes themselves.
        /// </summary>
        [JsonProperty("knxv:maxAge", NullValueHandling = NullValueHandling.Ignore)]
        public long? MaxAge { get; set; }

        [JsonIgnore]
        public long EffectivePollingTime => PollingTime ?? DefaultPollingTime;

        [JsonIgnore]
        public KnxGroupAddress GroupAddress => KnxGroupAddress.Parse(Href);

        /// <summary>The group address from which the value is read: knxv:statusAddress, else the href.</summary>
        [JsonIgnore]
        public KnxGroupAddress ReadAddress => string.IsNullOrEmpty(StatusAddress) ? GroupAddress : KnxGroupAddress.Parse(StatusAddress);

        [JsonIgnore]
        public KnxDatapointType DatapointType => KnxDatapointType.Parse(Dpt);

        /// <summary>True when the form names the operation; a form without op allows reading and writing.</summary>
        public bool HasOp(string op)
        {
            return (Op == null) || (Array.IndexOf(Op, op) >= 0);
        }

        /// <summary>True when the value can be read, either with readproperty or observeproperty.</summary>
        [JsonIgnore]
        public bool CanRead => HasOp(ReadProperty) || HasOp(ObserveProperty);

        /// <summary>
        /// Checks the terms of the form, whose href already holds the group address; returns null when it is
        /// valid, otherwise the reason it must be rejected.
        /// </summary>
        public string Validate()
        {
            string problem = KnxGroupAddress.TryParse(Href, out _);
            if (problem != null)
            {
                return problem;
            }

            if (string.IsNullOrWhiteSpace(Dpt))
            {
                return $"{Prefix}:dpt is required.";
            }

            problem = KnxDatapointType.TryParse(Dpt, out _);
            if (problem != null)
            {
                return problem;
            }

            if (!string.IsNullOrEmpty(StatusAddress))
            {
                problem = KnxGroupAddress.TryParse(StatusAddress, out _);
                if (problem != null)
                {
                    return $"{Prefix}:statusAddress: {problem}";
                }
            }

            if (Op != null)
            {
                if (Op.Length == 0)
                {
                    return "op must name at least one operation.";
                }

                foreach (string op in Op)
                {
                    if ((op != ReadProperty) && (op != WriteProperty) && (op != ObserveProperty))
                    {
                        return $"The operation {op} is not supported; a KNX form has readproperty, writeproperty or observeproperty.";
                    }
                }
            }

            if ((ContentType != null) && !string.Equals(ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                return "The contentType of a KNX form is application/octet-stream.";
            }

            if (PollingTime is long polling && ((polling < 100) || (polling > int.MaxValue)))
            {
                return $"{Prefix}:pollingTime must be at least 100 milliseconds.";
            }

            if (MaxAge is long maxAge && ((maxAge < 1000) || (maxAge > int.MaxValue)))
            {
                return $"{Prefix}:maxAge must be at least 1000 milliseconds, so the bus is not flooded with read requests.";
            }

            return null;
        }
    }

    /// <summary>Accepts op as a single operation or an array of operations.</summary>
    internal sealed class KnxOpConverter : JsonConverter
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
                List<string> values = [];
                foreach (JToken item in token)
                {
                    values.Add(item.ToString());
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
