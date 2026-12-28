namespace Opc.Ua.Edge.Translator.PubSub
{
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>A message to send.</summary>
    /// <param name="CloudEvent">The CloudEvents attributes the message carries, or null when it is not a CloudEvent.</param>
    public sealed record BrokerMessage(string Topic, byte[] Payload, IReadOnlyDictionary<string, string> CloudEvent = null);

    /// <summary>A message received from a broker.</summary>
    /// <param name="ReplyTo">Where the sender expects the reply (MQTT response topic, NATS reply subject), or null.</param>
    /// <param name="SentAt">When the message was sent, if the broker tells.</param>
    public sealed record ReceivedMessage(string Topic, byte[] Payload, string ReplyTo = null, DateTime? SentAt = null);

    /// <summary>
    /// A connection to one broker, established and kept up in the background.
    /// </summary>
    public interface IBrokerClient : IAsyncDisposable
    {
        BrokerOptions Options { get; }

        bool IsConnected { get; }

        /// <summary>Why the client is not connected, or null.</summary>
        string LastError { get; }

        /// <summary>Has <paramref name="handler"/> called for messages on a topic. Call before <see cref="Start"/>.</summary>
        void Subscribe(string topic, Action<ReceivedMessage> handler);

        void Start();

        /// <summary>
        /// Sends a message and returns once the broker accepted it. Throws
        /// <see cref="BrokerNotConnectedException"/> when there is no connection.
        /// </summary>
        Task PublishAsync(BrokerMessage message, CancellationToken cancellationToken);
    }

    public sealed class BrokerNotConnectedException : Exception
    {
        public BrokerNotConnectedException()
            : base("The broker is not connected.")
        {
        }

        public BrokerNotConnectedException(string message)
            : base(message)
        {
        }

        public BrokerNotConnectedException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// What the clients of all protocols share: the connect loop, the connection state and dispatching.
    /// </summary>
    internal abstract class BrokerClient : IBrokerClient
    {
        protected const string JsonContentType = "application/json";

        private readonly List<(string Topic, Action<ReceivedMessage> Handler)> _subscriptions = [];
        private readonly CancellationTokenSource _stopping = new();
        private Task _connectLoop = Task.CompletedTask;
        private volatile bool _connected;
        private volatile string _lastError;

        protected BrokerClient(BrokerOptions options, string clientName)
        {
            Options = options;
            ClientName = clientName;
        }

        public BrokerOptions Options { get; }

        public bool IsConnected => _connected;

        public string LastError => _lastError;

        internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

        protected string ClientName { get; }

        protected IReadOnlyList<(string Topic, Action<ReceivedMessage> Handler)> Subscriptions => _subscriptions;

        public static IBrokerClient Create(BrokerOptions options, string clientName, string groupName, Func<Task<System.Security.Cryptography.X509Certificates.X509Certificate2>> loadCertificate) =>
            options.Protocol switch
            {
                BrokerProtocol.Kafka => new KafkaBrokerClient(options, clientName, groupName, loadCertificate),
                BrokerProtocol.NATS => new NatsBrokerClient(options, clientName, loadCertificate),
                _ => new MqttBrokerClient(options, clientName, loadCertificate)
            };

        public void Subscribe(string topic, Action<ReceivedMessage> handler) => _subscriptions.Add((topic, handler));

        public void Start() => _connectLoop = Task.Run(() => RunAsync(_stopping.Token));

        public abstract Task PublishAsync(BrokerMessage message, CancellationToken cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
            await _connectLoop.ConfigureAwait(false);
            _connected = false;
            _stopping.Dispose();
        }

        /// <summary>
        /// Connects, calls <see cref="ReportConnected"/> and returns, or throws, once the connection
        /// is lost for good or <paramref name="cancellationToken"/> is canceled.
        /// </summary>
        protected abstract Task RunConnectionAsync(CancellationToken cancellationToken);

        protected void ReportConnected()
        {
            _lastError = null;
            if (!_connected)
            {
                _connected = true;
                Log.Logger.Information("Connected to broker {Broker}.", Options.DisplayName);
            }
        }

        protected void ReportDisconnected(string reason)
        {
            bool repeated = !_connected && string.Equals(_lastError, reason, StringComparison.Ordinal);
            _connected = false;
            _lastError = reason;
            if (!repeated)
            {
                Log.Logger.Warning("Not connected to broker {Broker}: {Reason}", Options.DisplayName, reason);
            }
        }

        /// <summary>Records a problem that does not end the connection.</summary>
        protected void ReportProblem(string reason)
        {
            _lastError = reason;
            Log.Logger.Warning("Broker {Broker} reported a problem: {Reason}", Options.DisplayName, reason);
        }

        /// <summary>Forgets a reported problem once things work again.</summary>
        protected void ClearProblem()
        {
            if (_connected)
            {
                _lastError = null;
            }
        }

        protected static void Dispatch(Action<ReceivedMessage> handler, ReceivedMessage message)
        {
            try
            {
                handler(message);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "A message received on {Topic} could not be handled.", message.Topic);
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await RunConnectionAsync(cancellationToken).ConfigureAwait(false);
                    if (!cancellationToken.IsCancellationRequested && _connected)
                    {
                        ReportDisconnected("The connection was lost.");
                    }
                }
                catch (Exception ex)
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        ReportDisconnected(ex.GetBaseException().Message);
                    }
                }

                await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
