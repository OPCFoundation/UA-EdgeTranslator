namespace Opc.Ua.Edge.Translator.PubSub
{
    using Confluent.Kafka;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    internal sealed class KafkaBrokerClient : BrokerClient
    {
        private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan s_healthCheckInterval = TimeSpan.FromSeconds(30);

        private readonly Func<Task<X509Certificate2>> _loadCertificate;
        private readonly string _groupName;
        private volatile IProducer<Null, byte[]> _producer;

        public KafkaBrokerClient(BrokerOptions options, string clientName, string groupName, Func<Task<X509Certificate2>> loadCertificate)
            : base(options, clientName)
        {
            _groupName = groupName;
            _loadCertificate = loadCertificate;
        }

        public override async Task PublishAsync(BrokerMessage message, CancellationToken cancellationToken)
        {
            IProducer<Null, byte[]> producer = _producer;
            if (producer == null || !IsConnected)
            {
                throw new BrokerNotConnectedException();
            }

            // Throws a ProduceException when the broker does not accept the message.
            await producer.ProduceAsync(
                message.Topic,
                new Message<Null, byte[]> { Value = message.Payload, Headers = CreateHeaders(message) },
                cancellationToken).ConfigureAwait(false);
        }

        internal static Headers CreateHeaders(BrokerMessage message)
        {
            var headers = new Headers { { "Content-Type", Encoding.UTF8.GetBytes(JsonContentType) } };
            foreach ((string name, string value) in message.CloudEvent ?? new Dictionary<string, string>())
            {
                if (name != "datacontenttype")
                {
                    headers.Add("ce_" + name, Encoding.UTF8.GetBytes(value));
                }
            }

            return headers;
        }

        internal static bool IsConnectionError(ErrorCode code) => code is
            ErrorCode.Local_AllBrokersDown
            or ErrorCode.Local_Transport
            or ErrorCode.Local_Authentication
            or ErrorCode.BrokerNotAvailable
            or ErrorCode.NetworkException;

        internal async Task<ClientConfig> CreateConfigAsync()
        {
            bool useSasl = !string.IsNullOrEmpty(Options.Username);
            var config = new ClientConfig
            {
                BootstrapServers = Options.BootstrapServers,
                ClientId = ClientName,
                SecurityProtocol = Options.UseTls
                    ? useSasl ? SecurityProtocol.SaslSsl : SecurityProtocol.Ssl
                    : useSasl ? SecurityProtocol.SaslPlaintext : SecurityProtocol.Plaintext
            };

            if (useSasl)
            {
                config.SaslMechanism = SaslMechanism.Plain;
                config.SaslUsername = Options.Username;
                config.SaslPassword = Options.Password;
            }

            if (Options.UseTls && Options.AllowUntrustedCertificate)
            {
                config.EnableSslCertificateVerification = false;
            }

            if (Options.UseClientCertificate)
            {
                using X509Certificate2 certificate = await _loadCertificate().ConfigureAwait(false);
                using AsymmetricAlgorithm key = (AsymmetricAlgorithm)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
                if (key == null)
                {
                    throw new InvalidOperationException("The client certificate has no private key.");
                }

                config.SslCertificatePem = certificate.ExportCertificatePem();
                config.SslKeyPem = key.ExportPkcs8PrivateKeyPem();
            }

            return config;
        }

        protected override async Task RunConnectionAsync(CancellationToken cancellationToken)
        {
            ClientConfig config = await CreateConfigAsync().ConfigureAwait(false);

            // An error only triggers a check: brokers also drop idle connections, which are then reopened.
            using var recheck = new SemaphoreSlim(0);
            string lastError = null;
            void OnError(Error error)
            {
                lastError = error.Reason;
                if (error.IsFatal || IsConnectionError(error.Code))
                {
                    recheck.Release();
                }
            }

            IProducer<Null, byte[]> producer = new ProducerBuilder<Null, byte[]>(new ProducerConfig(config)
            {
                MessageTimeoutMs = 10000,
                MessageSendMaxRetries = 2,
                RetryBackoffMs = 100,
                EnableIdempotence = true,
                MaxInFlight = 5,
                MessageMaxBytes = 100 * 1024 * 1024
            })
                .SetErrorHandler((_, error) => OnError(error))
                .SetLogHandler((_, message) => Log.Logger.Debug("Kafka: {Message}", message.Message))
                .Build();

            using var closing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task[] consumers = [];
            try
            {
                using IAdminClient admin = new DependentAdminClientBuilder(producer.Handle).Build();
                await ProbeAsync(admin, s_connectTimeout, () => lastError).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                consumers = Subscriptions
                    .Select(s => Task.Factory.StartNew(
                        () => Consume(config, s.Topic, s.Handler, closing.Token),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default))
                    .ToArray();

                _producer = producer;
                ReportConnected();
                while (true)
                {
                    await recheck.WaitAsync(s_healthCheckInterval, cancellationToken).ConfigureAwait(false);
                    await ProbeAsync(admin, TimeSpan.FromSeconds(5), () => lastError).ConfigureAwait(false);
                }
            }
            finally
            {
                _producer = null;
                await closing.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(consumers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                producer.Dispose();
            }
        }

        private static async Task ProbeAsync(IAdminClient admin, TimeSpan timeout, Func<string> lastError)
        {
            try
            {
                await Task.Run(() => admin.GetMetadata(timeout)).ConfigureAwait(false);
            }
            catch (KafkaException ex)
            {
                throw new BrokerNotConnectedException(lastError() ?? ex.Error.Reason, null);
            }
        }

        private void Consume(ClientConfig clientConfig, string topic, Action<ReceivedMessage> handler, CancellationToken cancellationToken)
        {
            using IConsumer<Ignore, byte[]> consumer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig(clientConfig)
            {
                GroupId = _groupName,
                AutoOffsetReset = AutoOffsetReset.Earliest
            })
                .SetErrorHandler((_, _) => { })
                .SetLogHandler((_, message) => Log.Logger.Debug("Kafka: {Message}", message.Message))
                .Build();
            consumer.Subscribe(topic);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    ConsumeResult<Ignore, byte[]> result = consumer.Consume(cancellationToken);
                    ClearProblem();
                    Timestamp sent = result.Message.Timestamp;
                    Dispatch(handler, new ReceivedMessage(
                        result.Topic,
                        result.Message.Value ?? [],
                        SentAt: sent.Type == TimestampType.NotAvailable ? null : sent.UtcDateTime));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConsumeException ex)
                {
                    ReportProblem(ex.Error.Reason);
                    cancellationToken.WaitHandle.WaitOne(RetryDelay);
                }
            }

            consumer.Close();
        }
    }
}
