namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Clears every setting of Publishing and Control, applies the given ones and restores all when disposed.
    /// </summary>
    internal sealed class PubSubEnvironment : IDisposable
    {
        private readonly Dictionary<string, string> _previous = new();

        public PubSubEnvironment(params (string Name, string Value)[] settings)
        {
            foreach (string name in PubSubSettings.Definitions.Select(d => d.Name).Append("APP_NAME"))
            {
                _previous[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, null);
            }

            foreach ((string name, string value) in settings)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        public void Dispose()
        {
            foreach ((string name, string value) in _previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    /// <summary>A folder that is deleted when disposed.</summary>
    internal sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uaet-pubsub-" + Guid.NewGuid().ToString("N"));

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    /// <summary>A broker connection whose state and failures the test decides.</summary>
    internal sealed class FakeBrokerClient(BrokerOptions options = null, string clientName = "test") : IBrokerClient
    {
        private readonly List<(string Topic, Action<ReceivedMessage> Handler)> _subscriptions = [];

        public ConcurrentQueue<BrokerMessage> Sent { get; } = new();

        public BrokerOptions Options { get; } = options ?? new BrokerOptions();

        public string ClientName { get; } = clientName;

        public bool IsConnected { get; set; } = true;

        public string LastError { get; set; }

        public bool IsStarted { get; private set; }

        public bool IsDisposed { get; private set; }

        /// <summary>Thrown instead of sending, if set.</summary>
        public Exception Failure { get; set; }

        /// <summary>Holds back sending until it completes, if set.</summary>
        public Task Hold { get; set; } = Task.CompletedTask;

        public IEnumerable<string> Topics => _subscriptions.Select(s => s.Topic);

        public void Subscribe(string topic, Action<ReceivedMessage> handler) => _subscriptions.Add((topic, handler));

        public void Start() => IsStarted = true;

        public async Task PublishAsync(BrokerMessage message, CancellationToken cancellationToken)
        {
            await Hold.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Failure != null)
            {
                throw Failure;
            }

            if (!IsConnected)
            {
                throw new BrokerNotConnectedException();
            }

            Sent.Enqueue(message);
        }

        public void Receive(string topic, string payload, string replyTo = null, DateTime? sentAt = null)
        {
            foreach ((_, Action<ReceivedMessage> handler) in _subscriptions)
            {
                handler(new ReceivedMessage(topic, Encoding.UTF8.GetBytes(payload), replyTo, sentAt));
            }
        }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class FakeDataSource : IPubSubDataSource
    {
        public const string Namespace = "http://opcfoundation.org/UA/pump/";

        public FakeDataSource()
        {
            MessageContext = PubSubTest.CreateContext();
        }

        public IServiceMessageContext MessageContext { get; }

        public List<string> Nodes { get; } = [$"nsu={Namespace};s=pressure", $"nsu={Namespace};s=speed"];

        public List<PublishedDataSet> Constants { get; } = [];

        public Func<NodeId, CancellationToken, Task<DataValue>> Read { get; set; } = (_, _) => Task.FromResult(new DataValue(new Variant(42.5)));

        public List<(NodeId Node, DateTime Start, DateTime End)> HistoryReads { get; } = [];

        public List<(NodeId Node, Variant Value)> Writes { get; } = [];

        public List<(NodeId Object, NodeId Method, IReadOnlyList<Variant> Arguments)> Calls { get; } = [];

        public IReadOnlyList<string> GetPublishableNodes() => Nodes;

        public (int Assets, int PollingGroups) CountConnections() => (2, 3);

        public IEnumerable<PublishedDataSet> GetConstants() => Constants;

        public Task<DataValue> ReadAsync(NodeId nodeId, CancellationToken cancellationToken) => Read(nodeId, cancellationToken);

        public Task<IReadOnlyList<DataValue>> ReadHistoryAsync(NodeId nodeId, DateTime start, DateTime end, CancellationToken cancellationToken)
        {
            HistoryReads.Add((nodeId, start, end));
            return Task.FromResult<IReadOnlyList<DataValue>>(
            [
                new DataValue(new Variant(1), StatusCodes.Good, start),
                new DataValue(new Variant(2), StatusCodes.Good, end)
            ]);
        }

        public Task WriteAsync(NodeId nodeId, Variant value, CancellationToken cancellationToken)
        {
            Writes.Add((nodeId, value));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Variant>> CallAsync(NodeId objectId, NodeId methodId, IReadOnlyList<Variant> arguments, CancellationToken cancellationToken)
        {
            Calls.Add((objectId, methodId, arguments));
            return Task.FromResult<IReadOnlyList<Variant>>([new Variant("started"), new Variant(7)]);
        }
    }

    internal static class PubSubTest
    {
        public static ServiceMessageContext CreateContext()
        {
            var context = ServiceMessageContext.Create(Program.Telemetry);
            context.NamespaceUris.GetIndexOrAppend(FakeDataSource.Namespace);
            return context;
        }

        public static PublishedDataSet DataSet(string name, Variant value, StatusCode status = default, string asset = "pump", bool isEvent = false) => new(
            asset,
            $"nsu={FakeDataSource.Namespace};s={name}",
            "urn:translator",
            [new PublishedField(name, value)],
            status,
            new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            isEvent);

        public static JsonElement Json(string text)
        {
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }

        public static JsonElement Json(byte[] payload) => Json(Encoding.UTF8.GetString(payload));

        public static async Task WaitForAsync(Func<bool> condition, string what, int seconds = 20)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new Xunit.Sdk.XunitException($"Timed out waiting for {what}.");
                }

                await Task.Delay(20).ConfigureAwait(false);
            }
        }
    }
}
