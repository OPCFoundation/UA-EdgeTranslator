namespace Opc.Ua.Edge.Translator.PubSub
{
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Channels;
    using System.Threading.Tasks;

    /// <summary>Why a value is handed to the publisher.</summary>
    internal enum PublishReason
    {
        /// <summary>The value was read at the polling interval of the WoT file.</summary>
        Polled,

        /// <summary>The asset reported the value by itself, or it was written.</summary>
        Pushed,

        /// <summary>The value never changes, or is the publisher's own: it is published whenever it is handed over.</summary>
        Always
    }

    /// <summary>
    /// Queues values, combines them into OPC UA PubSub messages and sends these to the data
    /// broker, or stores them until the broker can be reached. Also sends the messages that
    /// describe the data to the metadata broker.
    /// </summary>
    internal sealed class Publisher : IAsyncDisposable
    {
        private const int HeaderReserve = 512;

        private static readonly TimeSpan s_sampleInterval = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan s_deferral = TimeSpan.FromMilliseconds(200);

        private readonly PubSubSettings _settings;
        private readonly PubSubEncoder _encoder;
        private readonly IBrokerClient _dataBroker;
        private readonly IBrokerClient _metadataBroker;
        private readonly MessageStore _store;
        private readonly Channel<(ushort WriterId, PublishedDataSet DataSet)> _queue;
        private readonly CancellationTokenSource _stopping = new();
        private readonly ConcurrentDictionary<string, Writer> _writers = new(StringComparer.Ordinal);
        private readonly HashSet<ushort> _writerIds = [];
        private readonly ConcurrentDictionary<string, Func<PublishedDataSet>> _deferred = new(StringComparer.Ordinal);
        private readonly int _maxMessageSize;
        private readonly bool _oneValuePerMessage;

        private Task _sendLoop = Task.CompletedTask;
        private Task _periodicLoop = Task.CompletedTask;
        private Task _deferredLoop = Task.CompletedTask;
        private long _messageId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private DateTime _nextMetadata;
        private DateTime _nextDiagnostics;
        private DateTime _nextSample;

        public Publisher(PubSubSettings settings, PubSubEncoder encoder, IBrokerClient dataBroker, IBrokerClient metadataBroker, MessageStore store)
        {
            _settings = settings;
            _encoder = encoder;
            _dataBroker = dataBroker;
            _metadataBroker = metadataBroker;
            _store = store;
            _queue = Channel.CreateBounded<(ushort, PublishedDataSet)>(new BoundedChannelOptions(settings.QueueCapacity) { SingleReader = true });
            _oneValuePerMessage = settings.MessageSize == 0 && settings.SendInterval == TimeSpan.Zero;
            _maxMessageSize = Math.Max(settings.MessageSize > 0 ? settings.MessageSize : PubSubSettings.MaxBrokerMessageSize, 2 * HeaderReserve) - HeaderReserve;
            DateTime now = DateTime.UtcNow;
            _nextMetadata = now + settings.MetadataInterval;
            _nextDiagnostics = now + settings.DiagnosticsInterval;
            _nextSample = now + s_sampleInterval;
        }

        public PublisherDiagnostics Diagnostics { get; } = new();

        public MessageStore Store => _store;

        public int QueueCount => _queue.Reader.Count;

        public int WriterCount => _writers.Values.Count(w => w.Latest?.AssetName != null);

        public bool ConnectedToBroker => _dataBroker.IsConnected;

        /// <summary>Whether a broker of its own for the metadata, if there is one, is connected.</summary>
        public bool ConnectedToAltBroker => !ReferenceEquals(_dataBroker, _metadataBroker) && _metadataBroker.IsConnected;

        /// <summary>Hands over the values that never change; called again each time they are to be repeated.</summary>
        public Func<IEnumerable<PublishedDataSet>> Constants { get; init; } = () => [];

        /// <summary>Tells whether publishing a node was paused with a command.</summary>
        public Func<string, bool> IsPaused { get; init; } = _ => false;

        /// <summary>Counts what the published values come from.</summary>
        public Func<PublishedSources> CountSources { get; init; } = () => default;

        /// <summary>How long the broker may take to accept a message, also when stopping.</summary>
        internal TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(15);

        public void Start()
        {
            PublishConstants();
            _sendLoop = Task.Run(() => SendAsync(_stopping.Token));
            _periodicLoop = Task.Run(() => RepeatAsync(TimeSpan.FromSeconds(1), () => TickAsync(DateTime.UtcNow, _stopping.Token)));
            _deferredLoop = Task.Run(() => RepeatAsync(s_deferral, () =>
            {
                PublishDeferred();
                return Task.CompletedTask;
            }));
        }

        public async ValueTask DisposeAsync()
        {
            // What was queued is still sent, or stored if that is not possible.
            _queue.Writer.TryComplete();
            await _sendLoop.WaitAsync(SendTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _stopping.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(_sendLoop, _periodicLoop, _deferredLoop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stopping.Dispose();
        }

        /// <summary>Publishes a value if the publishing mode asks for it. Never blocks.</summary>
        public void Publish(PublishedDataSet dataSet, PublishReason reason)
        {
            if (IsPaused(dataSet.NodeId))
            {
                return;
            }

            Writer writer = GetWriter(dataSet);
            lock (writer)
            {
                bool first = writer.Latest == null;
                writer.Latest = dataSet;
                writer.IsVariable = reason != PublishReason.Always;

                bool publish = reason == PublishReason.Always
                    || (_settings.PublishOnInterval
                        ? reason == PublishReason.Polled
                        : writer.Published == null || writer.Published.Status != dataSet.Status || !SameValues(writer.Published, dataSet));
                if (!publish)
                {
                    return;
                }

                if (first && _settings.SkipFirst && writer.IsVariable)
                {
                    writer.Published = dataSet;
                    return;
                }

                Enqueue(writer, dataSet);
            }
        }

        /// <summary>
        /// Publishes a value that is still being put together from several readings. It is taken
        /// a moment later, once, however often this is called until then.
        /// </summary>
        public void PublishLater(string nodeId, Func<PublishedDataSet> getDataSet) => _deferred[nodeId] = getDataSet;

        public void PublishEvent(PublishedDataSet dataSet)
        {
            if (IsPaused(dataSet.NodeId))
            {
                return;
            }

            Writer writer = GetWriter(dataSet);
            lock (writer)
            {
                writer.Latest = dataSet;
                Enqueue(writer, dataSet);
            }
        }

        /// <summary>Forgets an asset that was removed, so that it is not described or repeated any more.</summary>
        public void RemoveAsset(string assetName)
        {
            foreach ((string name, Writer writer) in _writers)
            {
                if (string.Equals(writer.Latest?.AssetName, assetName, StringComparison.Ordinal) && _writers.TryRemove(name, out _))
                {
                    lock (_writerIds)
                    {
                        _writerIds.Remove(writer.Id);
                    }
                }
            }
        }

        internal void PublishDeferred()
        {
            foreach (string nodeId in _deferred.Keys)
            {
                if (_deferred.TryRemove(nodeId, out Func<PublishedDataSet> getDataSet) && getDataSet() is PublishedDataSet dataSet)
                {
                    Publish(dataSet, PublishReason.Polled);
                }
            }
        }

        /// <summary>Does what is due at <paramref name="now"/>; called every second.</summary>
        internal async Task TickAsync(DateTime now, CancellationToken cancellationToken)
        {
            if (now >= _nextSample)
            {
                _nextSample = now + s_sampleInterval;
                Diagnostics.Sample(now);
            }

            PublishHeartbeats(now);

            bool repeatMetadata = _settings.MetadataInterval > TimeSpan.Zero && now >= _nextMetadata;
            if (repeatMetadata)
            {
                _nextMetadata = now + _settings.MetadataInterval;
                PublishConstants();
            }

            if (_settings.DiagnosticsInterval > TimeSpan.Zero && now >= _nextDiagnostics)
            {
                _nextDiagnostics = now + _settings.DiagnosticsInterval;
                if (_settings.SendDiagnosticsMessages)
                {
                    PublishDiagnostics(now);
                }

                if (_settings.SendStatusMessages)
                {
                    await SendMetadataMessageAsync(id => (_encoder.EncodeStatus(id, _settings.DiagnosticsInterval), null), cancellationToken).ConfigureAwait(false);
                }
            }

            await DescribeAsync(repeatMetadata, cancellationToken).ConfigureAwait(false);

            // Sending also forwards what is stored, but nothing may have to be sent for a long time.
            if (_dataBroker.IsConnected && _store.Count > 0)
            {
                await ForwardStoredAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The hash UA Cloud Publisher derives its DataSetWriterIds from, so that a node keeps its
        /// ID across restarts.
        /// </summary>
        internal static int GetDeterministicHashCode(string text)
        {
            unchecked
            {
                int hash1 = (5381 << 16) + 5381;
                int hash2 = hash1;
                for (int i = 0; i < text.Length; i += 2)
                {
                    hash1 = ((hash1 << 5) + hash1) ^ text[i];
                    if (i == text.Length - 1)
                    {
                        break;
                    }

                    hash2 = ((hash2 << 5) + hash2) ^ text[i + 1];
                }

                return hash1 + (hash2 * 1566083941);
            }
        }

        private static bool SameValues(PublishedDataSet a, PublishedDataSet b) =>
            a.Fields.Count == b.Fields.Count && a.Fields.Zip(b.Fields).All(pair => pair.First.Value.Equals(pair.Second.Value));

        private static async Task RepeatAsync(TimeSpan interval, Func<Task> action, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        await action().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        Log.Logger.Error(ex, "A periodic publishing task failed.");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }

        private Task RepeatAsync(TimeSpan interval, Func<Task> action) => RepeatAsync(interval, action, _stopping.Token);

        private Writer GetWriter(PublishedDataSet dataSet)
        {
            string name = dataSet.Name;
            if (_writers.TryGetValue(name, out Writer writer))
            {
                return writer;
            }

            lock (_writerIds)
            {
                if (!_writers.TryGetValue(name, out writer))
                {
                    writer = new Writer(AssignWriterId(dataSet));
                    _writers[name] = writer;
                }

                return writer;
            }
        }

        // Call with _writerIds locked. IDs only collide in rare cases, and 0 is not a valid ID.
        private ushort AssignWriterId(PublishedDataSet dataSet)
        {
            ushort id = unchecked((ushort)(GetDeterministicHashCode(dataSet.ApplicationUri) ^ GetDeterministicHashCode(dataSet.NodeId)));
            for (int attempts = 0; attempts < ushort.MaxValue; attempts++)
            {
                if (id != 0 && _writerIds.Add(id))
                {
                    return id;
                }

                id = unchecked((ushort)(id + 1));
            }

            Log.Logger.Warning("More than {Count} nodes are published; {Node} shares its DataSetWriterId with another one.", ushort.MaxValue, dataSet.NodeId);
            return Math.Max((ushort)1, id);
        }

        // Call with the writer locked. A value that does not fit is not remembered as published,
        // so it is tried again when it is polled next.
        private void Enqueue(Writer writer, PublishedDataSet dataSet)
        {
            if (!_queue.Writer.TryWrite((writer.Id, dataSet)))
            {
                long failures = Diagnostics.CountEnqueueFailure();
                if (failures == 1 || failures % 10000 == 0)
                {
                    Log.Logger.Warning("The publishing queue is full; {Count} values were dropped since the start.", failures);
                }

                return;
            }

            writer.Published = dataSet;
            writer.PublishedAt = DateTime.UtcNow;
            Diagnostics.CountEnqueued(dataSet.IsEvent);
        }

        private void PublishConstants()
        {
            foreach (PublishedDataSet dataSet in Constants())
            {
                Publish(dataSet, PublishReason.Always);
            }
        }

        private void PublishHeartbeats(DateTime now)
        {
            if (_settings.HeartbeatInterval == TimeSpan.Zero || _settings.PublishOnInterval)
            {
                return;
            }

            foreach (Writer writer in _writers.Values)
            {
                lock (writer)
                {
                    if (writer.IsVariable && writer.Published != null && now - writer.PublishedAt >= _settings.HeartbeatInterval && !IsPaused(writer.Latest.NodeId))
                    {
                        Enqueue(writer, writer.Latest);
                    }
                }
            }
        }

        // The names, DataTypes and meaning are those of UA Cloud Publisher, so that what evaluates
        // its diagnostics works with the translator too.
        private void PublishDiagnostics(DateTime now)
        {
            void Report(string name, Variant value) => Publish(
                new PublishedDataSet(
                    null,
                    "nsu=http://opcfoundation.org/UA/CloudPublisher/;s=" + name,
                    "urn:" + _settings.PublisherName,
                    [new PublishedField(name, value)],
                    StatusCodes.Good,
                    now),
                PublishReason.Always);

            PublishedSources sources = CountSources();
            // Read together, because the first values reported below may already be sent, and counted,
            // while the others are still being added.
            long sentMessages = Diagnostics.SentMessages;
            long messageSize = Diagnostics.SentBytes / Math.Max(1, sentMessages);
            long latency = (long)Diagnostics.AverageLatency;
            Report("ConnectedToBroker", ConnectedToBroker);
            Report("ConnectedToAltBroker", ConnectedToAltBroker);
            Report("NumOpcSessions", sources.Assets);
            Report("NumOpcSubscriptions", sources.PollingGroups);
            Report("NumOpcMonitoredItems", sources.Nodes);
            Report("QueueCapacity", _settings.QueueCapacity);
            Report("QueueCount", (long)QueueCount);
            Report("EnqueueFailures", Diagnostics.EnqueueFailures);
            Report("SentMessages", sentMessages);
            Report("BrokerMessageSize", messageSize);
            Report("BrokerMessageLatency", latency);
            Report("BrokerMessagesSecond", (float)Diagnostics.MessagesPerSecond);
            Report("NumOpcMonitoredItemsSecond", (float)Diagnostics.ValuesPerSecond);
            Report("BrokerMessageSendFailures", Diagnostics.SendFailures);
            Report("StoredMessagesLeftToSend", (long)_store.Count);
            Report("CurrentWorkingSetMBs", Environment.WorkingSet / (1024 * 1024));
        }

        // Describes what is new, or everything when it is time to repeat the metadata.
        private async Task DescribeAsync(bool repeat, CancellationToken cancellationToken)
        {
            List<Writer> undescribed = _writers.Values.Where(w => w.Latest != null && (repeat || !w.Described)).ToList();
            if (undescribed.Count == 0 || !_metadataBroker.IsConnected)
            {
                return;
            }

            bool hasNew = undescribed.Any(w => !w.Described);
            if (_settings.SendMetadata)
            {
                foreach (Writer writer in undescribed)
                {
                    PublishedDataSet dataSet = writer.Latest;
                    if (!await SendMetadataMessageAsync(id => EncodeMetadata(id, writer.Id, dataSet), cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    writer.Described = true;

                    // Do not hold up the data when there are thousands of writers.
                    await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                }
            }

            if (_settings.SendConnectionMessages && hasNew)
            {
                Dictionary<ushort, string> writers = _writers.Values.Where(w => w.Latest != null).DistinctBy(w => w.Id).ToDictionary(w => w.Id, w => w.Latest.Name);
                if (!await SendMetadataMessageAsync(id => (_encoder.EncodeConnection(id, writers), null), cancellationToken).ConfigureAwait(false))
                {
                    undescribed.ForEach(w => w.Described = false);
                    return;
                }
            }

            undescribed.ForEach(w => w.Described = true);
        }

        private (string Payload, IReadOnlyDictionary<string, string> CloudEvent) EncodeMetadata(ulong messageId, ushort writerId, PublishedDataSet dataSet) =>
            _settings.UseCloudEvents
                ? (_encoder.EncodeCloudEventMetadata(dataSet), _encoder.CreateCloudEventAttributes(messageId, writerId))
                : (_encoder.EncodeMetadata(messageId, writerId, dataSet), null);

        // Metadata is not stored when it cannot be sent: it is sent again anyway.
        private async Task<bool> SendMetadataMessageAsync(Func<ulong, (string Payload, IReadOnlyDictionary<string, string> CloudEvent)> encode, CancellationToken cancellationToken)
        {
            if (!_metadataBroker.IsConnected)
            {
                return false;
            }

            try
            {
                (string payload, IReadOnlyDictionary<string, string> cloudEvent) = encode(NextMessageId());
                await SendAsync(_metadataBroker, new BrokerMessage(_settings.Topic(PubSubPath.Metadata), Encoding.UTF8.GetBytes(payload), cloudEvent), cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Warning("A metadata message could not be sent: {Reason}", ex.Message);
                return false;
            }
        }

        private ulong NextMessageId() => (ulong)Interlocked.Increment(ref _messageId);

        private async Task SendAsync(IBrokerClient broker, BrokerMessage message, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SendTimeout);
            await broker.PublishAsync(message, timeout.Token).ConfigureAwait(false);
        }

        private async Task SendAsync(CancellationToken cancellationToken)
        {
            var batch = new Batch();
            Task<bool> more = null;
            while (true)
            {
                try
                {
                    while ((batch.Count == 0 || _settings.SendInterval == TimeSpan.Zero || DateTime.UtcNow < batch.SendAt)
                        && _queue.Reader.TryRead(out (ushort WriterId, PublishedDataSet DataSet) entry))
                    {
                        await AddAsync(batch, entry.WriterId, entry.DataSet, cancellationToken).ConfigureAwait(false);
                    }

                    more ??= _queue.Reader.WaitToReadAsync(cancellationToken).AsTask();
                    if (batch.Count > 0)
                    {
                        TimeSpan remaining = batch.SendAt - DateTime.UtcNow;
                        if (remaining > TimeSpan.Zero && !more.IsCompleted)
                        {
                            await Task.WhenAny(more, Task.Delay(remaining, cancellationToken)).ConfigureAwait(false);
                        }

                        if (more.IsCompleted && await more.ConfigureAwait(false) && DateTime.UtcNow < batch.SendAt)
                        {
                            more = null;
                            continue;
                        }

                        // The message is due, or there will be no more values.
                        await FlushAsync(batch, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (!await more.ConfigureAwait(false))
                    {
                        return;
                    }

                    more = null;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    StoreRemaining(batch);
                    return;
                }
                catch (Exception ex)
                {
                    // One message that cannot be created must not end publishing.
                    Log.Logger.Error(ex, "A data message could not be created.");
                    batch.Clear();
                }
            }
        }

        // The broker did not take the queued values in time before the publisher stopped.
        private void StoreRemaining(Batch batch)
        {
            while (_queue.Reader.TryRead(out (ushort WriterId, PublishedDataSet DataSet) entry))
            {
                try
                {
                    string message = _encoder.EncodeDataSet(entry.WriterId, entry.DataSet);
                    int size = Encoding.UTF8.GetByteCount(message);
                    if (batch.Count > 0 && batch.Size + size + 1 > _maxMessageSize)
                    {
                        _store.Add(CreateMessage(batch));
                        batch.Clear();
                    }

                    batch.Add(message, size + 1);
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "A value of {Node} cannot be encoded and is not published.", entry.DataSet.NodeId);
                }
            }

            if (batch.Count > 0)
            {
                _store.Add(CreateMessage(batch));
            }
        }

        private async Task AddAsync(Batch batch, ushort writerId, PublishedDataSet dataSet, CancellationToken cancellationToken)
        {
            string message;
            try
            {
                message = _encoder.EncodeDataSet(writerId, dataSet);
            }
            catch (Exception ex)
            {
                // The values collected so far are still sent.
                Log.Logger.Error(ex, "A value of {Node} cannot be encoded and is not published.", dataSet.NodeId);
                return;
            }

            int size = Encoding.UTF8.GetByteCount(message);
            if (size > _maxMessageSize)
            {
                long count = Diagnostics.CountTooLarge();
                if (count == 1 || count % 1000 == 0)
                {
                    Log.Logger.Warning("A value of {Node} is larger than a message may be ({Size} bytes); {Count} such values were dropped since the start.", dataSet.NodeId, size, count);
                }

                return;
            }

            if (batch.Count > 0 && batch.Size + size + 1 > _maxMessageSize)
            {
                await FlushAsync(batch, cancellationToken).ConfigureAwait(false);
            }

            if (batch.Count == 0)
            {
                batch.SendAt = DateTime.UtcNow + _settings.SendInterval;
            }

            batch.Add(message, size + 1);

            // Events are not held back.
            if (_oneValuePerMessage || dataSet.IsEvent)
            {
                batch.SendAt = DateTime.UtcNow;
                await FlushAsync(batch, cancellationToken).ConfigureAwait(false);
            }
        }

        private byte[] CreateMessage(Batch batch) =>
            Encoding.UTF8.GetBytes(_encoder.EncodeDataHeader(NextMessageId()) + string.Join(',', batch.Messages) + _encoder.DataTrailer);

        private async Task FlushAsync(Batch batch, CancellationToken cancellationToken)
        {
            if (_settings.SendInterval > TimeSpan.Zero && DateTime.UtcNow - batch.SendAt > _settings.SendInterval)
            {
                Diagnostics.CountMissedSendInterval();
            }

            byte[] payload = CreateMessage(batch);
            int count = batch.Count;
            batch.Clear();
            try
            {
                await SendDataAsync(payload, count, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Also when stopping: what could not be sent any more is sent after the next start.
                Diagnostics.CountSendFailure();
                Log.Logger.Debug("A data message could not be sent: {Reason}", ex.Message);
                _store.Add(payload);
                return;
            }

            if (_store.Count > 0)
            {
                _ = ForwardStoredAsync(cancellationToken);
            }
        }

        private async Task SendDataAsync(byte[] payload, int count, CancellationToken cancellationToken)
        {
            long start = Stopwatch.GetTimestamp();
            await SendAsync(_dataBroker, new BrokerMessage(_settings.Topic(PubSubPath.Data), payload), cancellationToken).ConfigureAwait(false);
            Diagnostics.CountSent(payload.Length, count, Stopwatch.GetElapsedTime(start));
        }

        private async Task ForwardStoredAsync(CancellationToken cancellationToken)
        {
            try
            {
                int sent = await _store.ForwardAsync(payload => SendDataAsync(payload, 0, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (sent > 0)
                {
                    Log.Logger.Information("{Count} stored messages were sent; {Left} are left.", sent, _store.Count);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopping; the messages stay stored.
            }
        }

        private sealed class Writer(ushort id)
        {
            private volatile PublishedDataSet _latest;
            private volatile bool _described;

            public ushort Id { get; } = id;

            /// <summary>The current value, whether it was published or not.</summary>
            public PublishedDataSet Latest { get => _latest; set => _latest = value; }

            public PublishedDataSet Published { get; set; }

            public DateTime PublishedAt { get; set; }

            /// <summary>Whether this is a value of an asset that can change.</summary>
            public bool IsVariable { get; set; }

            public bool Described { get => _described; set => _described = value; }
        }

        private sealed class Batch
        {
            public List<string> Messages { get; } = [];

            public int Count => Messages.Count;

            public int Size { get; private set; }

            public DateTime SendAt { get; set; }

            public void Add(string message, int size)
            {
                Messages.Add(message);
                Size += size;
            }

            public void Clear()
            {
                Messages.Clear();
                Size = 0;
            }
        }
    }
}
