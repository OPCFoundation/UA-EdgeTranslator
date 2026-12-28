namespace Opc.Ua.Edge.Translator.PubSub
{
    using MQTTnet;
    using MQTTnet.Formatter;
    using MQTTnet.Protocol;
    using System;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Net.Security;
    using System.Net.Sockets;
    using System.Security.Authentication;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    internal sealed class MqttBrokerClient : BrokerClient
    {
        // The return code of an MQTT 3.1.1 broker for a protocol version it does not support.
        private const int Mqtt311UnsupportedVersion = 1;

        private static readonly TimeSpan s_sasTokenLifetime = TimeSpan.FromDays(7);

        private readonly Func<Task<X509Certificate2>> _loadCertificate;
        private volatile IMqttClient _client;

        // Azure IoT Hub does not support MQTT 5. Other brokers that do not are found out about when connecting.
        private MqttProtocolVersion _version;

        public MqttBrokerClient(BrokerOptions options, string clientName, Func<Task<X509Certificate2>> loadCertificate)
            : base(options, clientName)
        {
            _loadCertificate = loadCertificate;
            _version = options.CreateSasToken || options.Host.EndsWith(".azure-devices.net", StringComparison.OrdinalIgnoreCase)
                ? MqttProtocolVersion.V311
                : MqttProtocolVersion.V500;
        }

        public override async Task PublishAsync(BrokerMessage message, CancellationToken cancellationToken)
        {
            IMqttClient client = _client;
            if (client == null || !IsConnected)
            {
                throw new BrokerNotConnectedException();
            }

            MqttApplicationMessageBuilder builder = new MqttApplicationMessageBuilder()
                .WithTopic(message.Topic)
                .WithPayload(message.Payload)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
            if (message.CloudEvent != null && client.Options.ProtocolVersion == MqttProtocolVersion.V500)
            {
                foreach ((string name, string value) in message.CloudEvent)
                {
                    builder.WithUserProperty(name, Encoding.UTF8.GetBytes(value));
                }

                builder.WithContentType(JsonContentType);
            }

            MqttClientPublishResult result = await client.PublishAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                throw new InvalidOperationException($"The broker refused the message: {result.ReasonCode} {result.ReasonString}");
            }
        }

        /// <summary>The shared access signature Azure IoT Hub accepts as the password of a device.</summary>
        internal static string CreateSasToken(string host, string deviceId, string base64Key, DateTimeOffset expiresAt)
        {
            string resource = WebUtility.UrlEncode($"{host}/devices/{deviceId}");
            string expiry = expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            byte[] signature = HMACSHA256.HashData(Convert.FromBase64String(base64Key), Encoding.UTF8.GetBytes($"{resource}\n{expiry}"));
            return $"SharedAccessSignature sr={resource}&sig={WebUtility.UrlEncode(Convert.ToBase64String(signature))}&se={expiry}";
        }

        /// <summary>
        /// Accepts a trusted certificate, also when its revocation cannot be checked: devices
        /// often have no access to the revocation lists.
        /// </summary>
        internal static bool IsAcceptable(SslPolicyErrors errors, X509Chain chain) =>
            errors == SslPolicyErrors.None
            || (errors == SslPolicyErrors.RemoteCertificateChainErrors
                && chain != null
                && chain.ChainStatus.Length > 0
                && chain.ChainStatus.All(s => s.Status is X509ChainStatusFlags.RevocationStatusUnknown or X509ChainStatusFlags.OfflineRevocation));

        internal async Task<MqttClientOptions> CreateOptionsAsync()
        {
            MqttClientOptionsBuilder builder = new MqttClientOptionsBuilder()
                .WithClientId(ClientName)
                .WithProtocolVersion(_version)
                .WithTimeout(TimeSpan.FromSeconds(10))
                .WithKeepAlivePeriod(TimeSpan.FromSeconds(100))
                .WithCleanSession(true);

            if (Options.UsesWebSocket)
            {
                string uri = new UriBuilder(Options.Url) { Port = Options.Port }.Uri.AbsoluteUri;
                builder.WithWebSocketServer(o => o.WithUri(uri));
            }
            else
            {
                builder.WithTcpServer(Options.Host, Options.Port);
            }

            var tls = new MqttClientTlsOptions
            {
                UseTls = Options.UseTls,
                AllowUntrustedCertificates = Options.AllowUntrustedCertificate,
                IgnoreCertificateChainErrors = Options.AllowUntrustedCertificate,
                CertificateValidationHandler = args => Options.AllowUntrustedCertificate || IsAcceptable(args.SslPolicyErrors, args.Chain)
            };

            if (Options.UseClientCertificate)
            {
                tls.ClientCertificatesProvider = new ClientCertificate(await _loadCertificate().ConfigureAwait(false));
                builder.WithCredentials(string.IsNullOrEmpty(Options.Username) ? ClientName : Options.Username, string.Empty);
            }
            else if (!string.IsNullOrEmpty(Options.Username))
            {
                builder.WithCredentials(
                    Options.Username,
                    Options.CreateSasToken
                        ? CreateSasToken(Options.Host, ClientName, Options.Password, DateTimeOffset.UtcNow + s_sasTokenLifetime)
                        : Options.Password);
            }

            return builder.WithTlsOptions(tls).Build();
        }

        // The broker was not reached, so it did not object to the protocol version.
        private static bool IsNetworkFailure(Exception exception)
        {
            for (Exception ex = exception; ex != null; ex = ex.InnerException)
            {
                if (ex is SocketException or AuthenticationException)
                {
                    return true;
                }
            }

            return false;
        }

        // A broker that does not know MQTT 5 refuses it or just closes the connection.
        private void TryOtherVersion() =>
            _version = _version == MqttProtocolVersion.V500 ? MqttProtocolVersion.V311 : MqttProtocolVersion.V500;

        protected override async Task RunConnectionAsync(CancellationToken cancellationToken)
        {
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using IMqttClient client = new MqttClientFactory().CreateMqttClient();
            client.DisconnectedAsync += _ =>
            {
                lost.TrySetResult();
                return Task.CompletedTask;
            };
            client.ApplicationMessageReceivedAsync += args =>
            {
                MqttApplicationMessage message = args.ApplicationMessage;
                var received = new ReceivedMessage(
                    message.Topic,
                    System.Buffers.BuffersExtensions.ToArray(message.Payload),
                    string.IsNullOrEmpty(message.ResponseTopic) ? null : message.ResponseTopic);
                foreach ((string topic, Action<ReceivedMessage> handler) in Subscriptions)
                {
                    if (MqttTopicFilterComparer.Compare(message.Topic, topic) == MqttTopicFilterCompareResult.IsMatch)
                    {
                        Dispatch(handler, received);
                    }
                }

                return Task.CompletedTask;
            };

            MqttClientOptions options = await CreateOptionsAsync().ConfigureAwait(false);
            MqttClientConnectResult result;
            try
            {
                result = await client.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !IsNetworkFailure(ex))
            {
                TryOtherVersion();
                throw;
            }

            if (result.ResultCode != MqttClientConnectResultCode.Success)
            {
                if (result.ResultCode is MqttClientConnectResultCode.UnsupportedProtocolVersion or (MqttClientConnectResultCode)Mqtt311UnsupportedVersion)
                {
                    TryOtherVersion();
                }

                throw new InvalidOperationException($"The broker refused the connection: {result.ResultCode} {result.ReasonString}");
            }

            try
            {
                foreach ((string topic, _) in Subscriptions)
                {
                    MqttClientSubscribeResult subscribed = await client.SubscribeAsync(
                        new MqttTopicFilterBuilder().WithTopic(topic).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce).Build(),
                        cancellationToken).ConfigureAwait(false);
                    MqttClientSubscribeResultItem refused = subscribed.Items.FirstOrDefault(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2);
                    if (refused != null)
                    {
                        throw new InvalidOperationException($"The broker refused the subscription to {topic}: {refused.ResultCode}");
                    }
                }

                _client = client;
                ReportConnected();
                await lost.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _client = null;
                if (client.IsConnected)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await client.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }

        private sealed class ClientCertificate(X509Certificate2 certificate) : IMqttClientCertificatesProvider
        {
            public X509CertificateCollection GetCertificates() => new X509Certificate2Collection(certificate);
        }
    }
}
