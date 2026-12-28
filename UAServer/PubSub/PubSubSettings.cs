namespace Opc.Ua.Edge.Translator.PubSub
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    /// <summary>The PubSub protocols a path can use.</summary>
    public enum BrokerProtocol
    {
        MQTT,
        Kafka,
        NATS
    }

    /// <summary>What a message is sent or received for; each path can use a broker of its own.</summary>
    public enum PubSubPath
    {
        Data,
        Metadata,
        Commands,
        Responses
    }

    /// <summary>
    /// How to reach a broker. Paths with equal options share one connection.
    /// </summary>
    public sealed record BrokerOptions
    {
        public BrokerProtocol Protocol { get; init; }

        /// <summary>Host name, optionally with a scheme and port; a comma-separated list for Kafka.</summary>
        public string Url { get; init; } = string.Empty;

        /// <summary>The configured port, or 0 to use the one in <see cref="Url"/> or the protocol's default.</summary>
        public int ConfiguredPort { get; init; }

        public string Username { get; init; } = string.Empty;

        public string Password { get; init; } = string.Empty;

        public bool TlsEnabled { get; init; }

        public bool AllowUntrustedCertificate { get; init; }

        /// <summary>Derive the MQTT password (an Azure IoT Hub SAS token) from <see cref="Password"/>, a base64 key.</summary>
        public bool CreateSasToken { get; init; }

        public bool UseClientCertificate { get; init; }

        /// <summary>Use the uploaded certificate rather than the OPC UA application certificate.</summary>
        public bool UseCustomCertificate { get; init; }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(Url);

        public string Scheme
        {
            get
            {
                int end = Url.IndexOf("://", StringComparison.Ordinal);
                return end < 0 ? string.Empty : Url[..end].Trim().ToLowerInvariant();
            }
        }

        public bool UsesWebSocket => Scheme is "ws" or "wss";

        /// <summary>Whether the connection is encrypted. A scheme in the URL wins, and client certificates require TLS.</summary>
        public bool UseTls => Scheme switch
        {
            "wss" or "tls" or "ssl" or "mqtts" => true,
            "ws" => false,
            _ => TlsEnabled || UseClientCertificate
        };

        /// <summary>The host without scheme, port and path.</summary>
        public string Host => Address.Host;

        public int Port
        {
            get
            {
                if (ConfiguredPort > 0)
                {
                    return ConfiguredPort;
                }

                if (Address.Port > 0)
                {
                    return Address.Port;
                }

                return Protocol switch
                {
                    BrokerProtocol.MQTT when UsesWebSocket => UseTls ? 443 : 80,
                    BrokerProtocol.MQTT => UseTls ? 8883 : 1883,
                    BrokerProtocol.Kafka => UseTls ? 9093 : 9092,
                    _ => 4222
                };
            }
        }

        /// <summary>Kafka's bootstrap server list, with the port added to every host without one.</summary>
        public string BootstrapServers =>
            string.Join(',', Url.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(server =>
                {
                    (string host, int port) = ParseAddress(server);
                    return $"{host}:{(ConfiguredPort > 0 ? ConfiguredPort : port > 0 ? port : Port).ToString(CultureInfo.InvariantCulture)}";
                }));

        /// <summary>How the broker is named in the log and the dashboard; never contains credentials.</summary>
        public string DisplayName =>
            !IsConfigured
                ? "not configured"
                : Protocol == BrokerProtocol.Kafka ? $"{Protocol} {BootstrapServers}" : $"{Protocol} {Host}:{Port.ToString(CultureInfo.InvariantCulture)}";

        private (string Host, int Port) Address => ParseAddress(Url);

        // A record's generated ToString would print the password.
        public override string ToString() => DisplayName;

        private static (string Host, int Port) ParseAddress(string address)
        {
            address = (address ?? string.Empty).Trim();
            string absolute = address.Contains("://", StringComparison.Ordinal) ? address : "broker://" + address;
            return Uri.TryCreate(absolute, UriKind.Absolute, out Uri uri) && !string.IsNullOrEmpty(uri.Host)
                ? (uri.Host, uri.Port)
                : (address, -1);
        }
    }

    /// <summary>
    /// A snapshot of the settings of the Publishing and Control features, taken from the
    /// environment variables <see cref="Definitions"/> describes.
    /// </summary>
    public sealed record PubSubSettings
    {
        public const string PublishingCategory = "Publishing";
        public const string DataBrokerCategory = "Data broker";
        public const string MetadataBrokerCategory = "Metadata broker";
        public const string ControlCategory = "Control";
        public const string CommandBrokerCategory = "Command broker";
        public const string ResponseBrokerCategory = "Response broker";

        public const string PublishingEnabledVariable = "PUBLISHING_ENABLED";
        public const string ControlEnabledVariable = "CONTROL_ENABLED";

        /// <summary>Largest message size used when none is configured: what Azure IoT Hub accepts.</summary>
        public const int MaxBrokerMessageSize = 256 * 1024;

        private static readonly string[] s_onOff = ["0", "1"];

        /// <summary>The setting categories shown on the Publishing page.</summary>
        public static IReadOnlyList<string> PublishingCategories { get; } = [PublishingCategory, DataBrokerCategory, MetadataBrokerCategory];

        /// <summary>The setting categories shown on the Control page.</summary>
        public static IReadOnlyList<string> ControlCategories { get; } = [ControlCategory, CommandBrokerCategory, ResponseBrokerCategory];

        public static IReadOnlyList<SettingDefinition> Definitions { get; } =
        [
            Switch(PublishingEnabledVariable, PublishingCategory, "Publish everything the assets' WoT files describe to the data broker.", "0"),
            new("PUBLISHING_MODE", PublishingCategory, "change publishes a value when it or its status changes; interval publishes it each time it is polled, at the polling interval of the WoT file.", "change", Choices: ["change", "interval"]),
            new("PUBSUB_PUBLISHER_NAME", PublishingCategory, "PublisherId of the messages, client name at the brokers and MQTT client ID. Also used by Control. Must be the device ID for Azure IoT Hub.", "APP_NAME"),
            Number("PUBLISHING_HEARTBEAT_INTERVAL", PublishingCategory, "Seconds after which an unchanged value is published again in change mode; 0 turns the heartbeat off.", "0"),
            Switch("PUBLISHING_SKIP_FIRST", PublishingCategory, "Do not publish the first value of a variable after a start.", "0"),
            Switch("PUBLISHING_INCLUDE_ASSET_NAME", PublishingCategory, "Put the asset name in front of the field names, as in Pump1.Pressure.", "0"),
            Number("PUBLISHING_SEND_INTERVAL", PublishingCategory, "Seconds values are collected for before a message is sent. 0 sends as soon as the queue is empty.", "1"),
            Number("PUBLISHING_MESSAGE_SIZE", PublishingCategory, "Maximum size of a message in bytes. With a send interval of 0, 0 sends one message per value.", "262144"),
            Number("PUBLISHING_QUEUE_CAPACITY", PublishingCategory, "Number of values the queue holds while messages are being sent; further values are dropped.", "1000"),
            Number("PUBLISHING_STORE_LIMIT", PublishingCategory, "Megabytes of unsent messages kept on disk while the data broker is unreachable; the oldest are dropped first. 0 turns store and forward off.", "1024"),
            Switch("PUBLISHING_REVERSIBLE_ENCODING", PublishingCategory, "Encode values with their OPC UA type information (the verbose JSON encoding) rather than compact.", "0"),
            Switch("PUBLISHING_OMIT_HEADER", PublishingCategory, "Leave out the NetworkMessage header of data messages, which are then a plain JSON array.", "0"),
            Switch("PUBLISHING_METADATA", PublishingCategory, "Send OPC UA PubSub metadata messages, which describe the published values.", "0"),
            Number("PUBLISHING_METADATA_INTERVAL", PublishingCategory, "Seconds between repeated metadata messages and constant values; 0 sends them once.", "30"),
            Switch("PUBLISHING_CLOUDEVENTS", PublishingCategory, "Send metadata as CloudEvents: the header becomes broker message attributes.", "0"),
            Switch("PUBLISHING_STATUS_MESSAGES", PublishingCategory, "Send an OPC UA PubSub status message at the diagnostics interval.", "0"),
            Switch("PUBLISHING_CONNECTION_MESSAGES", PublishingCategory, "Send an OPC UA PubSub connection message whenever something new is published.", "0"),
            Switch("PUBLISHING_DIAGNOSTICS_MESSAGES", PublishingCategory, "Publish the publisher's own diagnostics values with the data.", "1"),
            Number("PUBLISHING_DIAGNOSTICS_INTERVAL", PublishingCategory, "Seconds between diagnostics and status messages; 0 turns both off.", "30"),
            .. BrokerDefinitions(PubSubPath.Data, DataBrokerCategory, "Topic data messages are sent to.", null),
            .. BrokerDefinitions(PubSubPath.Metadata, MetadataBrokerCategory, "Topic metadata, status and connection messages are sent to.", "the data broker"),

            Switch(ControlEnabledVariable, ControlCategory, "Execute commands received from the command broker: read, read history, write and call actions of the assets.", "0"),
            .. BrokerDefinitions(PubSubPath.Commands, CommandBrokerCategory, "Topic commands are received from.", "the data broker"),
            .. BrokerDefinitions(PubSubPath.Responses, ResponseBrokerCategory, "Topic responses are sent to when a command does not name one.", "the command broker"),
        ];

        public bool PublishingEnabled { get; init; }

        public bool ControlEnabled { get; init; }

        public string PublisherName { get; init; } = "UAEdgeTranslator";

        /// <summary>Publish at the polling interval rather than on change.</summary>
        public bool PublishOnInterval { get; init; }

        public TimeSpan HeartbeatInterval { get; init; }

        public bool SkipFirst { get; init; }

        public bool IncludeAssetName { get; init; }

        public TimeSpan SendInterval { get; init; } = TimeSpan.FromSeconds(1);

        public int MessageSize { get; init; } = MaxBrokerMessageSize;

        public int QueueCapacity { get; init; } = 1000;

        public long StoreLimitBytes { get; init; } = 1024L * 1024 * 1024;

        public bool ReversibleEncoding { get; init; }

        public bool OmitHeader { get; init; }

        public bool SendMetadata { get; init; }

        public TimeSpan MetadataInterval { get; init; } = TimeSpan.FromSeconds(30);

        public bool UseCloudEvents { get; init; }

        public bool SendStatusMessages { get; init; }

        public bool SendConnectionMessages { get; init; }

        public bool SendDiagnosticsMessages { get; init; }

        public TimeSpan DiagnosticsInterval { get; init; } = TimeSpan.FromSeconds(30);

        public IReadOnlyDictionary<PubSubPath, BrokerOptions> Brokers { get; init; } = new Dictionary<PubSubPath, BrokerOptions>();

        public IReadOnlyDictionary<PubSubPath, string> Topics { get; init; } = new Dictionary<PubSubPath, string>();

        /// <summary>The name of the environment variable <paramref name="suffix"/> of a path's broker.</summary>
        public static string BrokerVariable(PubSubPath path, string suffix) =>
            $"PUBSUB_{path.ToString().ToUpperInvariant()}_{suffix}";

        public BrokerOptions Broker(PubSubPath path) => Brokers.TryGetValue(path, out BrokerOptions options) ? options : new BrokerOptions();

        public string Topic(PubSubPath path) => Topics.TryGetValue(path, out string topic) ? topic : string.Empty;

        public static PubSubSettings FromEnvironment() => Read(Environment.GetEnvironmentVariable);

        internal static PubSubSettings Read(Func<string, string> get)
        {
            string Text(string name) => get(name)?.Trim() ?? string.Empty;
            bool On(string name) => Definitions.First(d => d.Name == name).IsOn(get(name));

            int Whole(string name)
            {
                if (!int.TryParse(Text(name), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                {
                    value = int.Parse(Definitions.First(d => d.Name == name).DefaultValue, CultureInfo.InvariantCulture);
                }

                return value;
            }

            string publisherName = Text("PUBSUB_PUBLISHER_NAME");
            if (publisherName.Length == 0)
            {
                publisherName = Text("APP_NAME");
            }

            if (publisherName.Length == 0)
            {
                publisherName = "UAEdgeTranslator";
            }

            var brokers = new Dictionary<PubSubPath, BrokerOptions>();
            var topics = new Dictionary<PubSubPath, string>();
            foreach (PubSubPath path in Enum.GetValues<PubSubPath>())
            {
                BrokerOptions options = new()
                {
                    Protocol = Enum.TryParse(Text(BrokerVariable(path, "PROTOCOL")), ignoreCase: true, out BrokerProtocol protocol) ? protocol : BrokerProtocol.MQTT,
                    Url = Text(BrokerVariable(path, "BROKER_URL")),
                    ConfiguredPort = int.TryParse(Text(BrokerVariable(path, "BROKER_PORT")), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : 0,
                    Username = Text(BrokerVariable(path, "USERNAME")),
                    Password = get(BrokerVariable(path, "PASSWORD")) ?? string.Empty,
                    TlsEnabled = On(BrokerVariable(path, "USE_TLS")),
                    AllowUntrustedCertificate = On(BrokerVariable(path, "ALLOW_UNTRUSTED_CERTIFICATE")),
                    CreateSasToken = On(BrokerVariable(path, "CREATE_SAS_TOKEN")),
                    UseClientCertificate = On(BrokerVariable(path, "USE_CLIENT_CERTIFICATE")) || On(BrokerVariable(path, "USE_CUSTOM_CERTIFICATE")),
                    UseCustomCertificate = On(BrokerVariable(path, "USE_CUSTOM_CERTIFICATE"))
                };

                // Enum.GetValues is ordered, so the path a broker is taken over from is already resolved.
                if (!options.IsConfigured && Fallback(path) is PubSubPath fallback)
                {
                    options = brokers[fallback];
                }

                brokers[path] = options;

                string topic = Text(BrokerVariable(path, "TOPIC"));
                topics[path] = topic.Length > 0 ? topic : DefaultTopic(publisherName, path);
            }

            return new PubSubSettings
            {
                PublishingEnabled = On(PublishingEnabledVariable),
                ControlEnabled = On(ControlEnabledVariable),
                PublisherName = publisherName,
                PublishOnInterval = Text("PUBLISHING_MODE").Equals("interval", StringComparison.OrdinalIgnoreCase),
                HeartbeatInterval = TimeSpan.FromSeconds(Whole("PUBLISHING_HEARTBEAT_INTERVAL")),
                SkipFirst = On("PUBLISHING_SKIP_FIRST"),
                IncludeAssetName = On("PUBLISHING_INCLUDE_ASSET_NAME"),
                SendInterval = TimeSpan.FromSeconds(Whole("PUBLISHING_SEND_INTERVAL")),
                MessageSize = Whole("PUBLISHING_MESSAGE_SIZE"),
                QueueCapacity = Math.Max(1, Whole("PUBLISHING_QUEUE_CAPACITY")),
                StoreLimitBytes = Whole("PUBLISHING_STORE_LIMIT") * 1024L * 1024,
                ReversibleEncoding = On("PUBLISHING_REVERSIBLE_ENCODING"),
                OmitHeader = On("PUBLISHING_OMIT_HEADER"),
                SendMetadata = On("PUBLISHING_METADATA"),
                MetadataInterval = TimeSpan.FromSeconds(Whole("PUBLISHING_METADATA_INTERVAL")),
                UseCloudEvents = On("PUBLISHING_CLOUDEVENTS"),
                SendStatusMessages = On("PUBLISHING_STATUS_MESSAGES"),
                SendConnectionMessages = On("PUBLISHING_CONNECTION_MESSAGES"),
                SendDiagnosticsMessages = On("PUBLISHING_DIAGNOSTICS_MESSAGES"),
                DiagnosticsInterval = TimeSpan.FromSeconds(Whole("PUBLISHING_DIAGNOSTICS_INTERVAL")),
                Brokers = brokers,
                Topics = topics
            };
        }

        /// <summary>
        /// A topic of this translator's own, so translators sharing a broker do not execute each
        /// other's commands. Limited to characters MQTT, Kafka and NATS all accept.
        /// </summary>
        internal static string DefaultTopic(string publisherName, PubSubPath path)
        {
            string name = string.Concat(publisherName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
            return $"{name}.{path.ToString().ToLowerInvariant()}";
        }

        // The path whose broker is used when a path has none of its own.
        private static PubSubPath? Fallback(PubSubPath path) => path switch
        {
            PubSubPath.Metadata or PubSubPath.Commands => PubSubPath.Data,
            PubSubPath.Responses => PubSubPath.Commands,
            _ => null
        };

        private static IEnumerable<SettingDefinition> BrokerDefinitions(PubSubPath path, string category, string topicDescription, string fallback)
        {
            string none = fallback == null
                ? "Required for publishing."
                : $"When empty, {fallback} is used and only the topic below applies.";

            yield return new(BrokerVariable(path, "PROTOCOL"), category, "PubSub protocol of the broker.", nameof(BrokerProtocol.MQTT), Choices: Enum.GetNames<BrokerProtocol>());
            yield return new(BrokerVariable(path, "BROKER_URL"), category, $"Host name of the broker, optionally with a scheme (ws:// or wss:// for WebSockets) and port; Kafka accepts a comma-separated list. {none}");
            yield return Number(BrokerVariable(path, "BROKER_PORT"), category, "Port of the broker.", "by protocol: MQTT 8883 (1883 without TLS), Kafka 9093 (9092), NATS 4222");
            yield return new(BrokerVariable(path, "USERNAME"), category, "Username at the broker.");
            yield return new(BrokerVariable(path, "PASSWORD"), category, "Password at the broker; a NATS token when no username is set, or the device key when a SAS token is created.", IsSecret: true);
            yield return Switch(BrokerVariable(path, "USE_TLS"), category, "Encrypt the connection with TLS.", "1");
            yield return Switch(BrokerVariable(path, "ALLOW_UNTRUSTED_CERTIFICATE"), category, "Accept any broker certificate. For testing only.", "0");
            yield return Switch(BrokerVariable(path, "CREATE_SAS_TOKEN"), category, "Create an Azure IoT Hub SAS token from the password (MQTT only).", "0");
            yield return Switch(BrokerVariable(path, "USE_CLIENT_CERTIFICATE"), category, "Authenticate with a client certificate: the OPC UA application certificate, unless a custom one is used.", "0");
            yield return Switch(BrokerVariable(path, "USE_CUSTOM_CERTIFICATE"), category, "Authenticate with the client certificate uploaded on the dashboard.", "0");
            yield return new(BrokerVariable(path, "TOPIC"), category, $"{topicDescription} A NATS subject or Kafka topic for those protocols.", $"<publisher name>.{path.ToString().ToLowerInvariant()}");
        }

        private static SettingDefinition Switch(string name, string category, string description, string defaultValue) =>
            new(name, category, description, defaultValue, Choices: s_onOff, IsSwitch: true);

        private static SettingDefinition Number(string name, string category, string description, string defaultValue) =>
            new(name, category, description, defaultValue, IsNumber: true);
    }
}
