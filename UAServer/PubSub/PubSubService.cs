namespace Opc.Ua.Edge.Translator.PubSub
{
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Channels;
    using System.Threading.Tasks;

    /// <summary>The state of one path, for the dashboard.</summary>
    /// <param name="IsActive">Whether the path is in use, that is, its feature is running.</param>
    public sealed record PubSubPathStatus(PubSubPath Path, string Broker, string Topic, bool IsActive, bool IsConnected, string Error);

    /// <summary>Creates the client for a broker.</summary>
    internal delegate IBrokerClient BrokerClientFactory(BrokerOptions options, string clientName, string groupName);

    /// <summary>
    /// Runs Publishing and Control: owns the broker connections and starts both features again
    /// when their settings change.
    /// </summary>
    public sealed class PubSubService : IAsyncDisposable
    {
        private const int MaxPendingCommands = 1000;

        private readonly Func<IPubSubDataSource> _getSource;
        private readonly BrokerClientFactory _createClient;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly string _storeFolder;
        private volatile Session _session;
        private bool _disposed;

        internal PubSubService(Func<IPubSubDataSource> getSource, BrokerClientFactory createClient)
        {
            _getSource = getSource;
            _createClient = createClient;
            _storeFolder = MessageStore.DefaultFolder;
            Paused = new PausedNodes(PausedNodes.DefaultFile);
        }

        /// <summary>The service of the running server, or null before it was started.</summary>
        public static PubSubService Current { get; internal set; }

        public PubSubSettings Settings => _session?.Settings ?? PubSubSettings.FromEnvironment();

        /// <summary>Why an enabled feature is not running, or null.</summary>
        public string ConfigurationError => _session?.Error;

        public PublisherDiagnostics PublisherDiagnostics => Publisher?.Diagnostics;

        public ControlDiagnostics ControlDiagnostics => _session?.Control;

        public int QueueCount => Publisher?.QueueCount ?? 0;

        public int PublishedNodeCount => Publisher?.WriterCount ?? 0;

        public int StoredMessageCount => Publisher?.Store.Count ?? 0;

        public long DroppedMessageCount => Publisher?.Store.Dropped ?? 0;

        public int PausedNodeCount => Paused.Count;

        /// <summary>The running publisher, or null.</summary>
        internal Publisher Publisher => _session?.Publisher;

        internal PausedNodes Paused { get; }

        /// <summary>Starts the features that are enabled; connecting to the brokers continues in the background.</summary>
        public static async Task StartCurrentAsync()
        {
            var service = new PubSubService(
                () => UANodeManager.Instance,
                (options, name, group) => BrokerClient.Create(options, name, group, () => BrokerClientCertificate.LoadAsync(options.UseCustomCertificate, Program.App.ApplicationConfiguration, Program.Telemetry)));
            Current = service;
            await service.RestartAsync().ConfigureAwait(false);
        }

        public static async Task StopCurrentAsync()
        {
            PubSubService service = Current;
            Current = null;
            if (service != null)
            {
                await service.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Applies the current settings.</summary>
        public async Task RestartAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed)
                {
                    return;
                }

                await StopAsync().ConfigureAwait(false);
                PubSubSettings settings = PubSubSettings.FromEnvironment();
                var session = new Session(settings);
                try
                {
                    Start(session);
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "Publishing and Control could not be started.");
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = new Session(settings) { Error = $"Publishing and Control could not be started: {ex.Message}" };
                }

                _session = session;
            }
            finally
            {
                _gate.Release();
            }
        }

        public void ResumeAllNodes() => Paused.ResumeAll();

        public IReadOnlyList<PubSubPathStatus> GetPathStatus()
        {
            Session session = _session;
            PubSubSettings settings = Settings;
            return Enum.GetValues<PubSubPath>().Select(path =>
            {
                IBrokerClient client = session?.Clients.GetValueOrDefault(path);
                return new PubSubPathStatus(path, settings.Broker(path).DisplayName, settings.Topic(path), client != null, client?.IsConnected == true, client?.LastError);
            }).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _disposed = true;
                await StopAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task StopAsync()
        {
            Session session = _session;
            _session = null;
            if (session == null)
            {
                return;
            }

            await session.DisposeAsync().ConfigureAwait(false);
        }

        private void Start(Session session)
        {
            PubSubSettings settings = session.Settings;
            var errors = new List<string>();
            IPubSubDataSource source = _getSource();
            bool publish = settings.PublishingEnabled;
            if (publish && !settings.Broker(PubSubPath.Data).IsConfigured)
            {
                errors.Add("Publishing is enabled, but no data broker is configured.");
                publish = false;
            }

            bool control = settings.ControlEnabled;
            if (control && !settings.Broker(PubSubPath.Commands).IsConfigured)
            {
                errors.Add("Control is enabled, but no command broker is configured.");
                control = false;
            }

            session.Error = errors.Count == 0 ? null : string.Join(' ', errors);
            foreach (string error in errors)
            {
                Log.Logger.Error("{Error}", error);
            }

            if (source == null || (!publish && !control))
            {
                return;
            }

            if (publish)
            {
                session.Publisher = new Publisher(
                    settings,
                    new PubSubEncoder(source.MessageContext, settings),
                    Connect(session, PubSubPath.Data),
                    Connect(session, PubSubPath.Metadata),
                    new MessageStore(_storeFolder, settings.StoreLimitBytes))
                {
                    Constants = source.GetConstants,
                    IsPaused = Paused.Contains,
                    CountSources = () =>
                    {
                        (int assets, int pollingGroups) = source.CountConnections();
                        return new PublishedSources(assets, pollingGroups, source.GetPublishableNodes().Count(n => !Paused.Contains(n)));
                    }
                };
            }

            if (control)
            {
                session.Control = new ControlDiagnostics();
                IBrokerClient commands = Connect(session, PubSubPath.Commands);
                Connect(session, PubSubPath.Responses);
                var actions = new ActionHandler(source, settings.PublisherName, session.Control);
                var management = new ManagementCommands(source, Paused, () => Publisher, session.Control);
                commands.Subscribe(settings.Topic(PubSubPath.Commands), session.Accept);
                session.Worker = Task.Run(() => session.ExecuteCommandsAsync(actions, management));
            }

            foreach (IBrokerClient client in session.Clients.Values.Distinct())
            {
                client.Start();
            }

            session.Publisher?.Start();
            Log.Logger.Information("Publishing is {Publishing} and Control is {Control}.", publish ? "running" : "off", control ? "running" : "off");
        }

        // Paths with the same broker share a connection. A second connection to the same server
        // (as another user, say) needs a client ID of its own.
        private IBrokerClient Connect(Session session, PubSubPath path)
        {
            PubSubSettings settings = session.Settings;
            BrokerOptions options = settings.Broker(path);
            IBrokerClient client = session.Clients.Values.FirstOrDefault(c => c.Options == options);
            if (client == null)
            {
                int others = session.Clients.Values.Distinct().Count(c => c.Options.DisplayName == options.DisplayName);
                string name = others == 0 ? settings.PublisherName : $"{settings.PublisherName}-{others + 1}";
                client = _createClient(options, name, settings.PublisherName);
            }

            session.Clients[path] = client;
            return client;
        }

        // Everything that runs with one set of settings.
        private sealed class Session(PubSubSettings settings) : IAsyncDisposable
        {
            private static readonly TimeSpan s_responseTimeout = TimeSpan.FromSeconds(15);

            private readonly CancellationTokenSource _stopping = new();
            private readonly Channel<ReceivedMessage> _commands = Channel.CreateBounded<ReceivedMessage>(new BoundedChannelOptions(MaxPendingCommands) { SingleReader = true });

            public PubSubSettings Settings { get; } = settings;

            public string Error { get; set; }

            public Dictionary<PubSubPath, IBrokerClient> Clients { get; } = [];

            public Publisher Publisher { get; set; }

            public ControlDiagnostics Control { get; set; }

            public Task Worker { get; set; } = Task.CompletedTask;

            // Must not block: the client also needs its receive loop for the answers to what it sends.
            public void Accept(ReceivedMessage message)
            {
                Control.CountReceived();
                if (!_commands.Writer.TryWrite(message))
                {
                    Control.CountDiscarded();
                    Log.Logger.Warning("A command was discarded because {Count} are already waiting.", MaxPendingCommands);
                }
            }

            // One at a time, so that writes take effect in the order they were sent.
            public async Task ExecuteCommandsAsync(ActionHandler actions, ManagementCommands management)
            {
                try
                {
                    await foreach (ReceivedMessage message in _commands.Reader.ReadAllAsync(_stopping.Token).ConfigureAwait(false))
                    {
                        try
                        {
                            await ExecuteAsync(message, actions, management).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!_stopping.IsCancellationRequested)
                        {
                            Log.Logger.Error(ex, "A command received on {Topic} could not be handled.", message.Topic);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stopping.
                }
            }

            public async ValueTask DisposeAsync()
            {
                if (Publisher != null)
                {
                    await Publisher.DisposeAsync().ConfigureAwait(false);
                }

                await _stopping.CancelAsync().ConfigureAwait(false);
                await Worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await Task.WhenAll(Clients.Values.Distinct().Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
                _stopping.Dispose();
            }

            private async Task ExecuteAsync(ReceivedMessage message, ActionHandler actions, ManagementCommands management)
            {
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(message.Payload.Length == 0 ? "{}"u8.ToArray() : message.Payload);
                }
                catch (JsonException ex)
                {
                    Control.CountDiscarded();
                    Log.Logger.Warning("A message received on {Topic} was discarded because it is not JSON: {Reason}", message.Topic, ex.Message);
                    return;
                }

                using (document)
                {
                    JsonElement root = document.RootElement;
                    if (IsActionRequest(root))
                    {
                        (string Response, string Address)? result = await actions.HandleAsync(root, message.SentAt, _stopping.Token).ConfigureAwait(false);
                        if (result != null)
                        {
                            await RespondAsync(message, result.Value.Address, result.Value.Response, null).ConfigureAwait(false);
                        }
                    }
                    else if (ManagementCommands.FindCommand(message.Topic, root) is string command)
                    {
                        (string Response, bool Success)? result = management.Handle(command, root, message.SentAt);
                        if (result != null)
                        {
                            await RespondAsync(message, null, result.Value.Response, result.Value.Success).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // This includes our own responses when both topics are the same, so it is not worth a warning.
                        Control.CountDiscarded();
                        Log.Logger.Debug("A message received on {Topic} is not a command.", message.Topic);
                    }
                }
            }

            private static bool IsActionRequest(JsonElement root) =>
                root.ValueKind == JsonValueKind.Object
                && root.EnumerateObject().Any(p =>
                    p.Name.Equals(nameof(ActionNetworkMessage.MessageType), StringComparison.OrdinalIgnoreCase)
                    && p.Value.ValueKind == JsonValueKind.String
                    && p.Value.GetString() == ActionNetworkMessage.RequestType);

            // The address in the request wins, then the reply address of the protocol, which
            // belongs to the connection the command came from, then the configured topic.
            private async Task RespondAsync(ReceivedMessage command, string address, string response, bool? success)
            {
                IBrokerClient client = Clients[PubSubPath.Responses];
                string topic = address;
                if (topic == null && command.ReplyTo != null)
                {
                    client = Clients[PubSubPath.Commands];
                    topic = command.ReplyTo;
                }

                topic ??= Settings.Topic(PubSubPath.Responses);

                // Azure IoT Hub direct methods name the request after a question mark and expect
                // the outcome and that name in the topic of the response.
                int request = command.Topic.IndexOf('?', StringComparison.Ordinal);
                if (success != null && address == null && command.ReplyTo == null && request >= 0 && client.Options.Protocol == BrokerProtocol.MQTT)
                {
                    topic = $"{topic}/{(success.Value ? "200" : "500")}/{command.Topic[request..]}";
                }

                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                    timeout.CancelAfter(s_responseTimeout);
                    await client.PublishAsync(new BrokerMessage(topic, Encoding.UTF8.GetBytes(response)), timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!_stopping.IsCancellationRequested)
                {
                    Control.CountResponseFailure();
                    Log.Logger.Warning("The response to a command could not be sent to {Topic}: {Reason}", topic, ex.Message);
                }
            }
        }
    }
}
