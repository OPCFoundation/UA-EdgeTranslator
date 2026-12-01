namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// An OPC HDA server, accessed as the OPC HDA binding maps the WoT operations and the OPC UA history services:
    /// readproperty reads the most recently historized value with ReadRaw, observeproperty advises the item with
    /// AdviseRaw at the update interval of its Form, a Form that addresses the server object reads the historian
    /// status, and HistoryRead and HistoryUpdate map onto the synchronous read and update methods of the server.
    /// </summary>
    public sealed class OPCHDAAsset : IHistoricalAsset
    {
        private static readonly int[] s_historyAttributes =
        {
            OpcHdaMapping.AttributeStepped,
            OpcHdaMapping.AttributeArchiving,
            OpcHdaMapping.AttributeDeriveEquation
        };

        private readonly OpcClassicServer _server;

        private readonly object _lock = new();

        private readonly Dictionary<string, Opc.ItemIdentifier> _handles = new(StringComparer.Ordinal);

        private readonly Dictionary<string, Observation> _observations = new(StringComparer.Ordinal);

        private readonly Dictionary<string, AssetHistoryCapabilities> _capabilities = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, OpcHdaTagConfig> _configs = new(StringComparer.Ordinal);

        private Opc.Hda.Server _client;

        private IReadOnlyCollection<string> _aggregates = Array.Empty<string>();

        private uint _maxReturnValues;

        private OpcHdaUpdateCapabilities _updateCapabilities;

        private volatile string _shutdownReason;

        private bool _disposed;

        public OPCHDAAsset(OpcClassicServer server)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
        }

        public bool IsConnected
        {
            get
            {
                Opc.Hda.Server client = _client;
                return client != null && client.IsConnected;
            }
        }

        /// <summary>Creates the client of the server; the binding uses local COM only.</summary>
        internal static Opc.Hda.Server CreateClient(OpcClassicServer server) => new(new OpcCom.Factory(), new Opc.URL(server.ClassicUrl));

        /// <summary>Disconnects and releases a client, ignoring the errors of a server that is already gone.</summary>
        internal static void Release(Opc.Hda.Server client)
        {
            if (client == null)
            {
                return;
            }

            try
            {
                if (client.IsConnected)
                {
                    client.Disconnect();
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Disconnecting from the OPC HDA server failed.");
            }
            finally
            {
                client.Dispose();
            }
        }

        /// <summary>Gives a missing OPC Core Components installation a helpful message.</summary>
        internal static Exception Explain(Exception ex, OpcClassicServer server) => ex switch
        {
            FileNotFoundException or TypeLoadException or DllNotFoundException => new InvalidOperationException(
                "OPC Classic Core Components are required for OPC HDA. Install the 32-bit OPC Foundation Core Components redistributable, then restart UA Edge Translator.", ex),
            Opc.ResultIDException result => new InvalidOperationException($"The OPC HDA server {server.ServerId} failed: {result.Result}. {result.Message}", ex),
            _ => ex
        };

        /// <summary>
        /// Reads the current values of attributes of an item, for which the client obtains and releases a handle.
        /// Attributes the server does not return are missing from the result.
        /// </summary>
        internal static Dictionary<int, object> ReadCurrentAttributes(Opc.Hda.Server client, string itemId, int[] attributeIds)
        {
            Opc.ItemIdentifier handle = CreateHandle(client, itemId, out uint status);
            if (handle == null)
            {
                throw new InvalidOperationException($"The OPC HDA item {itemId} has no handle: 0x{status:X8}.");
            }

            try
            {
                return ReadAttributes(client, handle, attributeIds);
            }
            finally
            {
                ReleaseHandles(client, [handle]);
            }
        }

        /// <summary>The OPC HDA time of an OPC UA time: null, which OPC HDA reads as not specified, for null and DateTime.MinValue.</summary>
        internal static Opc.Hda.Time ToTime(DateTime? time) =>
            time is DateTime value && value != DateTime.MinValue ? new Opc.Hda.Time(OpcHdaMapping.ToUtc(value)) : null;

        /// <summary>The combined quality of a value: the OPC DA quality in the low and the historian flags in the high 16 bits.</summary>
        internal static int QualityOf(Opc.Hda.ItemValue value) => (value.Quality.GetCode() & 0xFFFF) | (int)value.HistorianQuality;

        public string GetRemoteEndpoint() => _server.Uri;

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ConnectCore();
            }

            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                DisconnectCore();
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (_lock)
            {
                _disposed = true;
                DisconnectCore();
            }

            return ValueTask.CompletedTask;
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            OpcHdaTagConfig config = ConfigOf(tag);
            Task<object> read = Task.Run(() => ReadCore(config), cancellationToken);
            try
            {
                return config.Timeout is uint timeout && timeout > 0
                    ? await read.WaitAsync(TimeSpan.FromMilliseconds(timeout), cancellationToken).ConfigureAwait(false)
                    : await read.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.Logger.Warning("Reading OPC HDA item {ItemId} timed out after {Timeout} ms.", config.ItemId ?? "(historian status)", config.Timeout);
                return new AssetValue(null, StatusCodes.BadTimeout.Code, DateTime.UtcNow);
            }
        }

        public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The OPC HDA binding defines no mapping for writeproperty; history is changed through OPC UA HistoryUpdate.");

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default) =>
            Task.FromResult(AssetActionResult.Failure("The OPC HDA binding defines no mapping for invokeaction."));

        public Task<AssetHistoryCapabilities> GetHistoryCapabilitiesAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            OpcHdaTagConfig config = ConfigOf(tag);
            if (config.IsServer)
            {
                return Task.FromResult<AssetHistoryCapabilities>(null);
            }

            return Task.Run(() =>
            {
                lock (_lock)
                {
                    if (_capabilities.TryGetValue(config.ItemId, out AssetHistoryCapabilities cached))
                    {
                        return cached;
                    }

                    Opc.Hda.Server client = RequireClient();
                    Opc.ItemIdentifier handle = GetHandle(client, config.ItemId, out uint status);
                    if (handle == null)
                    {
                        Log.Logger.Warning("OPC HDA item {ItemId} has no history: 0x{Status:X8}.", config.ItemId, status);
                        return null;
                    }

                    Dictionary<int, object> attributes;
                    try
                    {
                        attributes = ReadAttributes(client, handle, s_historyAttributes);
                    }
                    catch (Exception ex) when (ex is Opc.ResultIDException or COMException or NotSupportedException)
                    {
                        Log.Logger.Warning("Reading the attributes of OPC HDA item {ItemId} failed: {Message}", config.ItemId, ex.Message);
                        attributes = new Dictionary<int, object>();
                    }

                    AssetHistoryCapabilities capabilities = OpcHdaMapping.Capabilities(attributes, _aggregates, _updateCapabilities, _maxReturnValues);
                    _capabilities[config.ItemId] = capabilities;
                    return capabilities;
                }
            }, cancellationToken);
        }

        public Task<AssetHistoryReadResult<AssetValue>> ReadRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, bool returnBounds, CancellationToken cancellationToken = default) =>
            HistoryAsync(tag, false, (client, handle) =>
            {
                int max = Limit(maxValues, out bool limited);
                Opc.Hda.ItemValueCollection values = client.ReadRaw(ToTime(startTime), ToTime(endTime), max, returnBounds, [handle])?.FirstOrDefault();
                return ToResult(values, max, limited, false);
            }, status => new AssetHistoryReadResult<AssetValue>(status, null), cancellationToken);

        public Task<AssetHistoryReadResult<AssetModifiedValue>> ReadModifiedAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, CancellationToken cancellationToken = default) =>
            HistoryAsync(tag, false, (client, handle) =>
            {
                int max = Limit(maxValues, out bool limited);
                Opc.Hda.ModifiedValueCollection values = client.ReadModified(ToTime(startTime), ToTime(endTime), max, [handle])?.FirstOrDefault();
                if (!Succeeded(values, false, out uint status, out bool noData))
                {
                    return new AssetHistoryReadResult<AssetModifiedValue>(status, null);
                }

                List<AssetModifiedValue> result = new();
                if (!noData)
                {
                    foreach (Opc.Hda.ModifiedValue value in values)
                    {
                        result.Add(new AssetModifiedValue(
                            ToAssetValue(value),
                            OpcHdaMapping.ToUtc(value.ModificationTime),
                            OpcHdaMapping.ToEditType((int)value.EditType),
                            value.User));
                    }
                }

                return new AssetHistoryReadResult<AssetModifiedValue>(status, result, MoreData(values, max, limited));
            }, status => new AssetHistoryReadResult<AssetModifiedValue>(status, null), cancellationToken);

        public Task<AssetHistoryReadResult<AssetValue>> ReadProcessedAsync(AssetTag tag, DateTime startTime, DateTime endTime, TimeSpan processingInterval, string aggregate, CancellationToken cancellationToken = default)
        {
            if (OpcHdaMapping.AggregateId(aggregate) is not int aggregateId)
            {
                return Task.FromResult(new AssetHistoryReadResult<AssetValue>(StatusCodes.BadAggregateNotSupported.Code, null));
            }

            return HistoryAsync(tag, true, (client, handle) =>
            {
                Opc.Hda.Item item = new(handle) { AggregateID = aggregateId };
                decimal resampleInterval = (decimal)processingInterval.Ticks / TimeSpan.TicksPerSecond;
                Opc.Hda.ItemValueCollection values = client.ReadProcessed(ToTime(startTime), ToTime(endTime), resampleInterval, [item])?.FirstOrDefault();
                return ToResult(values, 0, false, true);
            }, status => new AssetHistoryReadResult<AssetValue>(status, null), cancellationToken);
        }

        public Task<AssetHistoryReadResult<AssetValue>> ReadAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default)
        {
            DateTime[] times = (timestamps ?? Array.Empty<DateTime>()).Select(OpcHdaMapping.ToUtc).ToArray();
            return HistoryAsync(tag, false, (client, handle) =>
            {
                Opc.Hda.ItemValueCollection values = client.ReadAtTime(times, [handle])?.FirstOrDefault();
                return ToResult(values, 0, false, false);
            }, status => new AssetHistoryReadResult<AssetValue>(status, null), cancellationToken);
        }

        public Task<IReadOnlyList<uint>> UpdateAsync(AssetTag tag, AssetHistoryUpdateType updateType, IReadOnlyList<AssetValue> values, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<AssetValue> updates = values ?? Array.Empty<AssetValue>();
            return HistoryAsync(tag, false, (client, handle) =>
            {
                Opc.Hda.ItemValueCollection collection = new(handle);
                foreach (AssetValue value in updates)
                {
                    collection.Add(ToItemValue(value));
                }

                Opc.Hda.ResultCollection[] results = updateType switch
                {
                    AssetHistoryUpdateType.Insert => client.Insert([collection], false),
                    AssetHistoryUpdateType.Replace => client.Replace([collection]),
                    _ => client.Insert([collection], true)
                };

                return PerValue(results?.FirstOrDefault(), updates.Count);
            }, status => Repeat(status, updates.Count), cancellationToken);
        }

        public Task<uint> DeleteRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, CancellationToken cancellationToken = default) =>
            HistoryAsync(tag, false, (client, handle) =>
            {
                Opc.IdentifiedResult result = client.Delete(ToTime(startTime), ToTime(endTime), [handle])?.FirstOrDefault();
                return result == null ? StatusCodes.BadUnexpectedError.Code : StatusOf(result.ResultID, false);
            }, status => status, cancellationToken);

        public Task<IReadOnlyList<uint>> DeleteAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default)
        {
            DateTime[] times = (timestamps ?? Array.Empty<DateTime>()).Select(OpcHdaMapping.ToUtc).ToArray();
            return HistoryAsync(tag, false, (client, handle) =>
            {
                Opc.Hda.ItemTimeCollection collection = new(handle);
                foreach (DateTime time in times)
                {
                    collection.Add(time);
                }

                return PerValue(client.DeleteAtTime([collection])?.FirstOrDefault(), times.Length);
            }, status => Repeat(status, times.Length), cancellationToken);
        }

        /// <summary>The value an OPC HDA update passes: the quality derived from the status code, OPC_QUALITY_GOOD for Good.</summary>
        internal static Opc.Hda.ItemValue ToItemValue(AssetValue value) => new()
        {
            Value = value?.Value,
            Timestamp = OpcHdaMapping.ToUtc(value?.SourceTimestamp ?? DateTime.UtcNow),
            Quality = new Opc.Da.Quality(OpcClassicQuality.ToQuality(value?.StatusCode ?? 0))
        };

        internal static AssetValue ToAssetValue(Opc.Hda.ItemValue value) => OpcHdaMapping.ToAssetValue(value.Value, value.Timestamp, QualityOf(value));

        internal static uint StatusOf(Opc.ResultID result, bool processedRead) =>
            OpcHdaMapping.ToStatusCode(result.Name?.Name, result.Code, processedRead);

        private static IReadOnlyList<uint> Repeat(uint status, int count) => Enumerable.Repeat(status, count).ToArray();

        private static IReadOnlyList<uint> PerValue(Opc.Hda.ResultCollection results, int count)
        {
            uint[] statuses = new uint[count];
            for (int i = 0; i < count; i++)
            {
                statuses[i] = results != null && i < results.Count && results[i] != null
                    ? StatusOf(results[i].ResultID, false)
                    : StatusCodes.BadUnexpectedError.Code;
            }

            return statuses;
        }

        /// <summary>
        /// Checks the result of a read of one item. A read that found no data succeeds with GoodNoData; a failed read
        /// returns false with the OPC UA status code of its result.
        /// </summary>
        private static bool Succeeded(Opc.Hda.ItemValueCollection values, bool processedRead, out uint status, out bool noData)
        {
            noData = false;
            if (values == null)
            {
                status = StatusCodes.BadUnexpectedError.Code;
                return false;
            }

            if (values.ResultID.Name?.Name == "S_NODATA")
            {
                status = StatusCodes.GoodNoData.Code;
                noData = true;
                return true;
            }

            status = StatusOf(values.ResultID, processedRead);
            return !StatusCode.IsBad(status);
        }

        private static bool MoreData(Opc.Hda.ItemValueCollection values, int max, bool limited) =>
            values.ResultID.Name?.Name == "S_MOREDATA" || (limited && max > 0 && values.Count >= max);

        private static AssetHistoryReadResult<AssetValue> ToResult(Opc.Hda.ItemValueCollection values, int max, bool limited, bool processedRead)
        {
            if (!Succeeded(values, processedRead, out uint status, out bool noData))
            {
                return new AssetHistoryReadResult<AssetValue>(status, null);
            }

            List<AssetValue> result = new();
            if (!noData)
            {
                foreach (Opc.Hda.ItemValue value in values)
                {
                    result.Add(ToAssetValue(value));
                }
            }

            return new AssetHistoryReadResult<AssetValue>(status, result, MoreData(values, max, limited));
        }

        private static Opc.ItemIdentifier CreateHandle(Opc.Hda.Server client, string itemId, out uint status)
        {
            Opc.IdentifiedResult result = client.CreateItems([new Opc.ItemIdentifier(itemId) { ClientHandle = itemId }])?.FirstOrDefault();
            if (result == null)
            {
                status = StatusCodes.BadUnexpectedError.Code;
                return null;
            }

            if (result.ResultID.Failed())
            {
                status = StatusOf(result.ResultID, false);
                return null;
            }

            status = StatusCodes.Good.Code;
            return new Opc.ItemIdentifier(result);
        }

        private static void ReleaseHandles(Opc.Hda.Server client, Opc.ItemIdentifier[] handles)
        {
            if (handles.Length == 0)
            {
                return;
            }

            try
            {
                client.ReleaseItems(handles);
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Releasing OPC HDA item handles failed.");
            }
        }

        private static Dictionary<int, object> ReadAttributes(Opc.Hda.Server client, Opc.ItemIdentifier handle, int[] attributeIds)
        {
            // the current value of an attribute is read at NOW, without an end time
            Opc.Hda.ItemAttributeCollection result = client.ReadAttributes(new Opc.Hda.Time("NOW"), null, handle, attributeIds);
            Dictionary<int, object> values = new();
            if (result == null)
            {
                return values;
            }

            foreach (Opc.Hda.AttributeValueCollection attribute in result)
            {
                if (attribute == null || attribute.ResultID.Failed() || attribute.Count == 0)
                {
                    continue;
                }

                values[attribute.AttributeID] = attribute[attribute.Count - 1].Value;
            }

            return values;
        }

        /// <summary>The update capabilities that IOPCHDA_SyncUpdate::QueryCapabilities reports; none when the server does not implement it.</summary>
        private static OpcHdaUpdateCapabilities QueryUpdateCapabilities(Opc.Hda.Server client)
        {
            // the OPC .NET API does not wrap QueryCapabilities, so the COM object of the server is asked directly
            const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
            object wrapper = typeof(Opc.Server).GetField("m_server", Instance)?.GetValue(client);
            object server = wrapper == null ? null : typeof(OpcCom.Server).GetField("m_server", Instance)?.GetValue(wrapper);
            if (server is not OpcRcw.Hda.IOPCHDA_SyncUpdate update)
            {
                return OpcHdaUpdateCapabilities.None;
            }

            update.QueryCapabilities(out OpcRcw.Hda.OPCHDA_UPDATECAPABILITIES capabilities);
            return (OpcHdaUpdateCapabilities)(int)capabilities;
        }

        private static Opc.Hda.ItemValue Latest(Opc.Hda.ItemValueCollection values)
        {
            Opc.Hda.ItemValue latest = null;
            foreach (Opc.Hda.ItemValue value in values)
            {
                if (value != null && (latest == null || value.Timestamp >= latest.Timestamp))
                {
                    latest = value;
                }
            }

            return latest;
        }

        /// <summary>The number of values a read requests: at most the maximum the historian returns per call.</summary>
        private int Limit(uint maxValues, out bool limited)
        {
            int max = (int)Math.Min(maxValues, int.MaxValue);
            uint serverMax = _maxReturnValues;
            limited = serverMax > 0 && (max == 0 || max > serverMax);
            return limited ? (int)Math.Min(serverMax, int.MaxValue) : max;
        }

        private Task<T> HistoryAsync<T>(AssetTag tag, bool processedRead, Func<Opc.Hda.Server, Opc.ItemIdentifier, T> operation, Func<uint, T> failure, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(tag);
            OpcHdaTagConfig config = ConfigOf(tag);
            if (config.IsServer)
            {
                return Task.FromResult(failure(StatusCodes.BadHistoryOperationUnsupported.Code));
            }

            return Task.Run(() =>
            {
                try
                {
                    lock (_lock)
                    {
                        Opc.Hda.Server client = _client;
                        if (client == null || !client.IsConnected)
                        {
                            return failure(StatusCodes.BadNoCommunication.Code);
                        }

                        Opc.ItemIdentifier handle = GetHandle(client, config.ItemId, out uint status);
                        return handle == null ? failure(status) : operation(client, handle);
                    }
                }
                catch (Opc.ResultIDException ex)
                {
                    Log.Logger.Warning("The OPC HDA history operation on {ItemId} failed: {Result}", config.ItemId, ex.Result);
                    return failure(StatusOf(ex.Result, processedRead));
                }
                catch (COMException ex)
                {
                    Log.Logger.Warning("The OPC HDA history operation on {ItemId} failed: {Message}", config.ItemId, ex.Message);
                    return failure(OpcHdaMapping.ToStatusCode(null, ex.HResult, processedRead));
                }
            }, cancellationToken);
        }

        private OpcHdaTagConfig ConfigOf(AssetTag tag) =>
            _configs.GetOrAdd(tag.Address ?? string.Empty, address => JsonConvert.DeserializeObject<OpcHdaTagConfig>(address)
                ?? throw new ArgumentException($"The tag {tag.Name} has no OPC HDA configuration."));

        private object ReadCore(OpcHdaTagConfig config)
        {
            lock (_lock)
            {
                Opc.Hda.Server client = RequireClient();
                if (config.IsServer)
                {
                    return ReadStatus(client);
                }

                Opc.ItemIdentifier handle = GetHandle(client, config.ItemId, out uint status);
                if (handle == null)
                {
                    return new AssetValue(null, status, DateTime.UtcNow);
                }

                if (config.Observe && Observe(client, config, handle).Latest is AssetValue notified)
                {
                    // the host polls an observed item at its update interval; the latest value the server delivered is what it reports
                    return notified;
                }

                return ReadLatest(client, handle);
            }
        }

        /// <summary>readproperty: ReadRaw with an unspecified start time, the end time NOW, one value, and no bounds.</summary>
        private static AssetValue ReadLatest(Opc.Hda.Server client, Opc.ItemIdentifier handle)
        {
            Opc.Hda.ItemValueCollection values = client.ReadRaw(null, new Opc.Hda.Time("NOW"), 1, false, [handle])?.FirstOrDefault();
            if (!Succeeded(values, false, out uint status, out bool noData))
            {
                return new AssetValue(null, status, DateTime.UtcNow);
            }

            Opc.Hda.ItemValue latest = noData ? null : Latest(values);
            return latest == null
                ? new AssetValue(null, StatusCodes.BadNoData.Code, DateTime.UtcNow)
                : ToAssetValue(latest);
        }

        /// <summary>
        /// observeproperty: advises the item with AdviseRaw from NOW at the update interval of the Form. A server that
        /// cannot advise the item is read at the update interval instead.
        /// </summary>
        private Observation Observe(Opc.Hda.Server client, OpcHdaTagConfig config, Opc.ItemIdentifier handle)
        {
            ulong interval = config.UpdateInterval ?? 1000;
            string key = config.ItemId + "|" + interval.ToString(CultureInfo.InvariantCulture);
            if (_observations.TryGetValue(key, out Observation observation))
            {
                return observation;
            }

            observation = new Observation();
            try
            {
                Opc.IdentifiedResult result = client.AdviseRaw(
                    new Opc.Hda.Time("NOW"),
                    (decimal)interval / 1000m,
                    [handle],
                    observation,
                    OnDataUpdate,
                    out Opc.IRequest request)?.FirstOrDefault();

                if (result != null && result.ResultID.Failed())
                {
                    Log.Logger.Warning("OPC HDA item {ItemId} cannot be advised ({Result}); it is read every {Interval} ms instead.", config.ItemId, result.ResultID, interval);
                    if (request != null)
                    {
                        client.CancelRequest(request);
                    }
                }
                else
                {
                    observation.Request = request;
                }
            }
            catch (Exception ex) when (ex is Opc.ResultIDException or COMException or NotSupportedException or InvalidCastException)
            {
                Log.Logger.Warning("OPC HDA item {ItemId} cannot be advised ({Message}); it is read every {Interval} ms instead.", config.ItemId, ex.Message, interval);
            }

            _observations[key] = observation;
            return observation;
        }

        private static void OnDataUpdate(Opc.IRequest request, Opc.Hda.ItemValueCollection[] results)
        {
            if (request?.Handle is not Observation observation)
            {
                return;
            }

            foreach (Opc.Hda.ItemValueCollection values in results ?? [])
            {
                if (values == null || values.ResultID.Failed() || values.Count == 0)
                {
                    continue;
                }

                Opc.Hda.ItemValue latest = Latest(values);
                if (latest != null)
                {
                    observation.Latest = ToAssetValue(latest);
                }
            }
        }

        private Opc.ItemIdentifier GetHandle(Opc.Hda.Server client, string itemId, out uint status)
        {
            if (_handles.TryGetValue(itemId, out Opc.ItemIdentifier handle))
            {
                status = StatusCodes.Good.Code;
                return handle;
            }

            handle = CreateHandle(client, itemId, out status);
            if (handle != null)
            {
                _handles[itemId] = handle;
            }
            else
            {
                Log.Logger.Warning("OPC HDA item {ItemId} has no handle: 0x{Status:X8}.", itemId, status);
            }

            return handle;
        }

        private object ReadStatus(Opc.Hda.Server client)
        {
            Opc.Hda.ServerStatus status = client.GetStatus();
            _maxReturnValues = (uint)Math.Max(0, status.MaxReturnValues);
            Dictionary<string, object> result = new(StringComparer.Ordinal);
            OpcClassicServerStatus.AddText(result, "state", OpcClassicServerStatus.HdaStateName((int)status.ServerState));
            OpcClassicServerStatus.AddTime(result, "currentTime", OpcHdaMapping.ToUtc(status.CurrentTime));
            OpcClassicServerStatus.AddTime(result, "startTime", OpcHdaMapping.ToUtc(status.StartTime));
            OpcClassicServerStatus.AddText(result, "version", status.ProductVersion);
            result["maxReturnValues"] = _maxReturnValues;
            OpcClassicServerStatus.AddText(result, "statusString", status.StatusInfo);
            OpcClassicServerStatus.AddText(result, "vendorInfo", status.VendorInfo);
            return result;
        }

        private Opc.Hda.Server RequireClient()
        {
            Opc.Hda.Server client = _client;
            if (client != null && client.IsConnected)
            {
                return client;
            }

            string reason = _shutdownReason;
            throw new InvalidOperationException(reason != null
                ? $"The OPC HDA server {_server.ServerId} shut down: {reason}"
                : $"The OPC HDA server {_server.ServerId} is not connected.");
        }

        private void ConnectCore()
        {
            DisconnectCore();

            Opc.Hda.Server client = CreateClient(_server);
            try
            {
                client.Connect();
                client.ServerShutdown += OnShutdown;
                LoadServerInfo(client);
            }
            catch (Exception ex)
            {
                client.ServerShutdown -= OnShutdown;
                Release(client);
                Exception explained = Explain(ex, _server);
                if (!ReferenceEquals(explained, ex))
                {
                    throw explained;
                }

                throw;
            }

            _client = client;
            _shutdownReason = null;
            Log.Logger.Information("Connected to OPC HDA server {ServerId}", _server.ServerId);
        }

        /// <summary>Reads what the history services of the server support: the maximum number of values per call, the aggregates, and the update capabilities.</summary>
        private void LoadServerInfo(Opc.Hda.Server client)
        {
            try
            {
                _maxReturnValues = (uint)Math.Max(0, client.GetStatus().MaxReturnValues);
            }
            catch (Exception ex) when (ex is Opc.ResultIDException or COMException)
            {
                Log.Logger.Warning("Reading the status of OPC HDA server {ServerId} failed: {Message}", _server.ServerId, ex.Message);
                _maxReturnValues = 0;
            }

            try
            {
                _aggregates = OpcHdaMapping.AggregateNames((client.GetAggregates() ?? []).Where(a => a != null).Select(a => a.ID));
            }
            catch (Exception ex) when (ex is Opc.ResultIDException or COMException)
            {
                Log.Logger.Warning("Reading the aggregates of OPC HDA server {ServerId} failed: {Message}", _server.ServerId, ex.Message);
                _aggregates = Array.Empty<string>();
            }

            try
            {
                _updateCapabilities = QueryUpdateCapabilities(client);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or TargetInvocationException)
            {
                Log.Logger.Warning("Reading the update capabilities of OPC HDA server {ServerId} failed: {Message}", _server.ServerId, ex.Message);
                _updateCapabilities = OpcHdaUpdateCapabilities.None;
            }
        }

        private void DisconnectCore()
        {
            Opc.Hda.Server client = _client;
            _client = null;
            if (client != null)
            {
                foreach (Observation observation in _observations.Values)
                {
                    if (observation.Request == null)
                    {
                        continue;
                    }

                    try
                    {
                        client.CancelRequest(observation.Request);
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Debug(ex, "Cancelling an OPC HDA advise request failed.");
                    }
                }

                ReleaseHandles(client, _handles.Values.ToArray());
                client.ServerShutdown -= OnShutdown;
                Release(client);
                Log.Logger.Information("Disconnected from OPC HDA server {ServerId}", _server.ServerId);
            }

            _observations.Clear();
            _handles.Clear();
            _capabilities.Clear();
        }

        private void OnShutdown(string reason)
        {
            // the server asks its clients to release all references: end the observations; the host reconnects later
            _shutdownReason = string.IsNullOrEmpty(reason) ? "no reason given" : reason;
            Log.Logger.Error("The OPC HDA server {ServerId} is shutting down, which ends its observations: {Reason}", _server.ServerId, _shutdownReason);
            Opc.Hda.Server sender = _client;
            _ = Task.Run(() =>
            {
                lock (_lock)
                {
                    if (!_disposed && ReferenceEquals(_client, sender))
                    {
                        DisconnectCore();
                    }
                }
            });
        }

        /// <summary>An observeproperty operation, with the latest value the server delivered for it.</summary>
        private sealed class Observation
        {
            private volatile AssetValue _latest;

            public Opc.IRequest Request { get; set; }

            public AssetValue Latest
            {
                get => _latest;
                set => _latest = value;
            }
        }
    }
}
