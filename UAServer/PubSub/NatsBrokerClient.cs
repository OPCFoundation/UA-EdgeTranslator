namespace Opc.Ua.Edge.Translator.PubSub
{
    using Microsoft.Extensions.Primitives;
    using NATS.Client.Core;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Net.Security;
    using System.Runtime.CompilerServices;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    internal sealed class NatsBrokerClient : BrokerClient
    {
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

        private readonly Func<Task<X509Certificate2>> _loadCertificate;
        private volatile NatsConnection _connection;

        public NatsBrokerClient(BrokerOptions options, string clientName, Func<Task<X509Certificate2>> loadCertificate)
            : base(options, clientName)
        {
            _loadCertificate = loadCertificate;
        }

        public override async Task PublishAsync(BrokerMessage message, CancellationToken cancellationToken)
        {
            NatsConnection connection = _connection;
            if (connection == null || connection.ConnectionState != NatsConnectionState.Open)
            {
                throw new BrokerNotConnectedException();
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(s_timeout);

            // Core NATS does not acknowledge messages. The answer to a ping sent on the same
            // connection shows that the server has processed the message.
            (string server, ulong client) = Identity(connection);
            await connection.PublishAsync(ToSubject(message.Topic), message.Payload, CreateHeaders(message), cancellationToken: timeout.Token).ConfigureAwait(false);
            await connection.PingAsync(timeout.Token).ConfigureAwait(false);
            if (Identity(connection) != (server, client))
            {
                throw new BrokerNotConnectedException("The connection was lost while a message was being sent.");
            }
        }

        /// <summary>Converts an MQTT-style topic, so the same topic can be configured for every protocol.</summary>
        internal static string ToSubject(string topic) =>
            topic.Contains('/', StringComparison.Ordinal)
                ? topic.Trim('/').Replace('/', '.').Replace('#', '>').Replace('+', '*')
                : topic;

        internal static NatsHeaders CreateHeaders(BrokerMessage message)
        {
            var headers = new NatsHeaders { ["Content-Type"] = JsonContentType };
            foreach ((string name, string value) in message.CloudEvent ?? new Dictionary<string, string>())
            {
                if (name != "datacontenttype")
                {
                    headers["ce-" + name] = new StringValues(PercentEncode(value));
                }
            }

            return headers;
        }

        internal async Task<NatsOpts> CreateOptionsAsync()
        {
            string scheme = Options.Scheme.Length == 0 ? "nats" : Options.Scheme;
            return new NatsOpts
            {
                Url = $"{scheme}://{Options.Host}:{Options.Port.ToString(CultureInfo.InvariantCulture)}",
                Name = ClientName,
                AuthOpts = CreateAuthentication(),
                TlsOpts = await CreateTlsOptionsAsync().ConfigureAwait(false),
                ConnectTimeout = s_timeout,
                IgnoreAuthErrorAbort = true,
                ReconnectWaitMin = RetryDelay,
                ReconnectWaitMax = RetryDelay
            };
        }

        protected override async Task RunConnectionAsync(CancellationToken cancellationToken)
        {
            // Once connected, the NATS client reconnects and subscribes again by itself.
            var connection = new NatsConnection(await CreateOptionsAsync().ConfigureAwait(false));
            await using ConfiguredAsyncDisposable _ = connection.ConfigureAwait(false);

            // The events are raised in order, but on another thread. Only they report the state:
            // the connection may already be lost again by the time ConnectAsync returns.
            connection.ConnectionOpened += (_, _) =>
            {
                if (_connection == connection)
                {
                    ReportConnected();
                }

                return default;
            };
            connection.ConnectionDisconnected += (_, args) =>
            {
                if (_connection == connection && !cancellationToken.IsCancellationRequested)
                {
                    ReportDisconnected(string.IsNullOrEmpty(args.Message) ? "The connection was lost." : args.Message);
                }

                return default;
            };

            using var closing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task[] subscriptions = [];
            try
            {
                _connection = connection;
                await connection.ConnectAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                connection.ServerError += (_, args) =>
                {
                    ReportProblem(args.Error);
                    return default;
                };
                subscriptions = Subscriptions.Select(s => ReceiveAsync(connection, s.Topic, s.Handler, closing.Token)).ToArray();
                await Task.WhenAny([Task.Delay(Timeout.Infinite, cancellationToken), .. subscriptions]).Unwrap().ConfigureAwait(false);
            }
            finally
            {
                _connection = null;
                await closing.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(subscriptions).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private static async Task ReceiveAsync(NatsConnection connection, string topic, Action<ReceivedMessage> handler, CancellationToken cancellationToken)
        {
            await foreach (NatsMsg<byte[]> message in connection.SubscribeAsync<byte[]>(ToSubject(topic), cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                Dispatch(handler, new ReceivedMessage(message.Subject, message.Data ?? [], string.IsNullOrEmpty(message.ReplyTo) ? null : message.ReplyTo));
            }
        }

        private static (string Server, ulong Client) Identity(NatsConnection connection) =>
            (connection.ServerInfo?.Id, connection.ServerInfo?.ClientId ?? 0);

        // CloudEvents' NATS binding percent-encodes what HTTP headers cannot carry.
        private static string PercentEncode(string value)
        {
            var result = new StringBuilder(value.Length);
            foreach (byte b in Encoding.UTF8.GetBytes(value))
            {
                if (b is <= 0x20 or (byte)'"' or (byte)'%' or >= 0x7F)
                {
                    result.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
                else
                {
                    result.Append((char)b);
                }
            }

            return result.ToString();
        }

        private NatsAuthOpts CreateAuthentication()
        {
            if (!string.IsNullOrEmpty(Options.Username))
            {
                return new NatsAuthOpts { Username = Options.Username, Password = Options.Password };
            }

            return string.IsNullOrEmpty(Options.Password) ? NatsAuthOpts.Default : new NatsAuthOpts { Token = Options.Password };
        }

        private async Task<NatsTlsOpts> CreateTlsOptionsAsync()
        {
            if (!Options.UseTls)
            {
                return new NatsTlsOpts { Mode = TlsMode.Disable };
            }

            X509Certificate2 certificate = Options.UseClientCertificate ? await _loadCertificate().ConfigureAwait(false) : null;
            return new NatsTlsOpts
            {
                Mode = TlsMode.Require,
                InsecureSkipVerify = Options.AllowUntrustedCertificate,
                ConfigureClientAuthentication = options =>
                {
                    if (certificate != null)
                    {
                        options.ClientCertificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true);
                    }

                    return default;
                }
            };
        }
    }
}
