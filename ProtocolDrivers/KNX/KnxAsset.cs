namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// A KNX installation reached through a KNXnet/IP tunnelling server or a KNXnet/IP routing group.
    /// <para>
    /// KNX devices send the changes of their datapoints on their own, and the twisted pair bus runs at
    /// 9600 bit/s, so values are not polled from the bus: every group value received is kept, and a read
    /// returns the last value. A GroupValue_Read is only sent when no value has been received yet, or when it
    /// is older than knxv:maxAge, and a group address that does not answer is asked again at most once per
    /// <see cref="RetryInterval"/>.
    /// </para>
    /// </summary>
    public sealed class KnxAsset : IBatchAsset
    {
        /// <summary>The shortest interval between two read requests to a group address that has not answered.</summary>
        public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);

        private readonly KnxSettings _settings;
        private readonly Func<KnxEndpoint, CancellationToken, Task<IKnxTransport>> _connector;
        private readonly ConcurrentDictionary<string, KnxForm> _forms = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<KnxGroupAddress, long> _lastRequests = new();
        private readonly SemaphoreSlim _connectLock = new(1, 1);

        private KnxEndpoint _endpoint;
        private KnxNetIpClient _client;

        /// <param name="connector">Opens the transport to an endpoint; UDP when null. Tests inject a fake gateway here.</param>
        public KnxAsset(KnxSettings settings = null, Func<KnxEndpoint, CancellationToken, Task<IKnxTransport>> connector = null)
        {
            _settings = settings ?? new KnxSettings();
            _connector = connector ?? UdpKnxTransport.OpenAsync;
        }

        /// <summary>Applied to every client the asset creates; tests shorten the KNXnet/IP timers here.</summary>
        public Action<KnxNetIpClient> ConfigureClient { get; set; }

        public bool IsConnected => _client?.IsConnected == true;

        public string GetRemoteEndpoint()
        {
            return _endpoint?.ToBaseUri() ?? string.Empty;
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            return ConnectAsync(new KnxEndpoint(ipAddress, port <= 0 ? KnxEndpoint.DefaultPort : port), cancellationToken);
        }

        /// <summary>Connects to the KNXnet/IP endpoint; a failure is logged and leaves the asset disconnected.</summary>
        public async Task ConnectAsync(KnxEndpoint endpoint, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await DisconnectCoreAsync().ConfigureAwait(false);

                _endpoint = endpoint;
                _lastRequests.Clear();
                KnxNetIpClient client = new(endpoint, _settings, ct => _connector(endpoint, ct));
                ConfigureClient?.Invoke(client);
                try
                {
                    await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                    _client = client;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    Log.Logger.Error(ex, "Could not connect to the KNXnet/IP endpoint {Endpoint}.", endpoint);
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _connectLock.Release();
            }
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await DisconnectCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _connectLock.Release();
            }
        }

        private async Task DisconnectCoreAsync()
        {
            KnxNetIpClient client = _client;
            _client = null;
            if (client != null)
            {
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Closing the KNXnet/IP connection to {Endpoint} failed.", _endpoint);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            _connectLock.Dispose();
        }

        /// <summary>
        /// Returns the last value of the group address of the tag, as an <see cref="AssetValue"/> with the time it
        /// was received. When the device has not answered yet, the value has the status BadWaitingForInitialData.
        /// </summary>
        /// <exception cref="IOException">The asset is not connected.</exception>
        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            KnxForm form = FormOf(tag);
            KnxNetIpClient client = ConnectedClient();
            KnxGroupAddress address = form.ReadAddress;
            KnxDatapointType dpt = form.DatapointType;

            bool known = client.TryGetValue(address, out KnxGroupData value, out DateTime timestamp);
            bool fresh = known && ((form.MaxAge == null) || (DateTime.UtcNow - timestamp < TimeSpan.FromMilliseconds(form.MaxAge.Value)));
            if (fresh || !form.CanRead || !IsRequestDue(address, form))
            {
                return known ? Decode(tag, dpt, value, timestamp) : WaitingForInitialData();
            }

            try
            {
                value = await client.ReadAsync(address, TimeSpan.FromMilliseconds(_settings.Timeout), cancellationToken).ConfigureAwait(false);
                return Decode(tag, dpt, value, DateTime.UtcNow);
            }
            catch (TimeoutException ex)
            {
                Log.Logger.Debug(ex.Message);
                return known ? Decode(tag, dpt, value, timestamp) : WaitingForInitialData();
            }
        }

        /// <summary>Encodes the value as the datapoint type of the tag and writes it to the group address of its href.</summary>
        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            KnxForm form = FormOf(tag);
            if (!form.HasOp(KnxForm.WriteProperty))
            {
                throw new InvalidOperationException($"The form of {tag.Name} has no writeproperty operation.");
            }

            KnxGroupData data = form.DatapointType.Encode(value);
            await ConnectedClient().WriteAsync(form.GroupAddress, data, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads all due tags at once, so that the read requests for the group addresses without a value are sent
        /// back to back and their responses are awaited together rather than one after the other.
        /// </summary>
        public async Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ConnectedClient();

            Task<object>[] reads = tags.Select(tag => ReadAsync(tag, cancellationToken)).ToArray();
            try
            {
                await Task.WhenAll(reads).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && IsConnected)
            {
                // the failed tags are reported one by one below
            }

            if (!IsConnected)
            {
                throw new IOException($"The connection to {GetRemoteEndpoint()} was lost.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return reads.Select(read => read.IsCompletedSuccessfully
                ? AssetTagResult.Success(read.Result)
                : AssetTagResult.Failure(read.Exception?.InnerException ?? new OperationCanceledException())).ToList();
        }

        /// <summary>Writes the values one after the other, as KNX has no service that writes several group addresses.</summary>
        public async Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ArgumentNullException.ThrowIfNull(values);
            if (tags.Count != values.Count)
            {
                throw new ArgumentException($"{tags.Count} tags but {values.Count} values.", nameof(values));
            }

            List<AssetTagResult> results = new(tags.Count);
            for (int i = 0; i < tags.Count; i++)
            {
                try
                {
                    await WriteAsync(tags[i], values[i], cancellationToken).ConfigureAwait(false);
                    results.Add(AssetTagResult.Success());
                }
                catch (Exception ex) when (ex is not OperationCanceledException && IsConnected)
                {
                    results.Add(AssetTagResult.Failure(ex));
                }
            }

            return results;
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            // the binding maps no action
            return Task.FromResult(AssetActionResult.FromOutputs(null, null));
        }

        private KnxNetIpClient ConnectedClient()
        {
            KnxNetIpClient client = _client;
            if ((client == null) || !client.IsConnected)
            {
                throw new IOException($"Not connected to the KNXnet/IP endpoint {GetRemoteEndpoint()}.");
            }

            return client;
        }

        private KnxForm FormOf(AssetTag tag)
        {
            ArgumentNullException.ThrowIfNull(tag);
            return _forms.GetOrAdd(tag.Address ?? string.Empty, address =>
            {
                KnxForm form = JsonConvert.DeserializeObject<KnxForm>(address)
                    ?? throw new ArgumentException($"The tag {tag.Name} has no KNX form.", nameof(tag));
                string problem = form.Validate();
                return problem == null ? form : throw new ArgumentException($"The tag {tag.Name} has an invalid KNX form: {problem}", nameof(tag));
            });
        }

        /// <summary>True when the group address may be asked again; records the request when it may.</summary>
        private bool IsRequestDue(KnxGroupAddress address, KnxForm form)
        {
            long now = Stopwatch.GetTimestamp();
            TimeSpan interval = form.MaxAge.HasValue ? TimeSpan.FromMilliseconds(Math.Min(form.MaxAge.Value, RetryInterval.TotalMilliseconds)) : RetryInterval;
            while (true)
            {
                if (!_lastRequests.TryGetValue(address, out long last))
                {
                    if (_lastRequests.TryAdd(address, now))
                    {
                        return true;
                    }

                    continue;
                }

                if (Stopwatch.GetElapsedTime(last, now) < interval)
                {
                    return false;
                }

                if (_lastRequests.TryUpdate(address, now, last))
                {
                    return true;
                }
            }
        }

        private static object Decode(AssetTag tag, KnxDatapointType dpt, KnxGroupData data, DateTime timestamp)
        {
            try
            {
                return new AssetValue(dpt.Decode(data), 0, timestamp);
            }
            catch (InvalidDataException ex)
            {
                Log.Logger.Warning("The value of {Tag} cannot be decoded as DPT {Dpt}: {Reason}", tag.Name, dpt, ex.Message);
                return new AssetValue(null, StatusCodes.BadDecodingError.Code, timestamp);
            }
        }

        private static AssetValue WaitingForInitialData()
        {
            return new AssetValue(null, StatusCodes.BadWaitingForInitialData.Code, DateTime.UtcNow);
        }
    }
}
