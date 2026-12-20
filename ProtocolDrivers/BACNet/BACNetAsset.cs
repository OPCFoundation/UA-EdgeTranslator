namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO.BACnet;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// A BACnet/IP device as the BACnet binding describes it: ReadProperty, WriteProperty with a command priority,
    /// Add/RemoveListElement, change-of-value subscriptions, event notifications through the recipient lists of
    /// Notification Class objects, and the GetEventInformation and AcknowledgeAlarm actions. Change-of-value
    /// notifications are pushed to the host (<see cref="IObservableAsset"/>) as they arrive.
    /// </summary>
    public class BACNetAsset : IObservableAsset
    {
        public const uint StatusFlagsProperty = 111;
        public const uint UtcOffsetProperty = 119;
        public const uint DaylightSavingsStatusProperty = 24;

        /// <summary>How long a property value read for one tag serves the other tags of the property.</summary>
        private static readonly TimeSpan s_readCacheTime = TimeSpan.FromMilliseconds(500);

        private const uint CovLifetimeSeconds = 300;

        private static readonly TimeSpan s_covRenewal = TimeSpan.FromSeconds(150);

        private const int MaxEventPages = 100;

        private const string DefaultAckSource = "UA Edge Translator";

        private static int s_processId = 0x10000;

        private readonly ThingDescription _td;

        private readonly string _host;

        private readonly int _port;

        private readonly uint _device;

        private readonly IReadOnlyList<uint> _notificationClasses;

        private readonly IReadOnlyDictionary<string, string> _actions;

        private readonly SemaphoreSlim _lifecycle = new(1, 1);

        private readonly ConcurrentDictionary<string, BACnetTagConfig> _configs = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, CachedValue> _readCache = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, BACnetTypeKind> _learnedKinds = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, CovSubscription> _subscriptions = new(StringComparer.Ordinal);

        private readonly BACnetEventCache _events = new();

        private volatile BACnetConnection _connection;

        private volatile bool _connected;

        private volatile bool _eventsStarted;

        private TimeSpan _localOffset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);

        public BACNetAsset(ThingDescription td, string host, int port, uint device, IReadOnlyList<uint> notificationClasses = null, IReadOnlyDictionary<string, string> actions = null)
        {
            _td = td;
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _port = port;
            _device = device;
            _notificationClasses = notificationClasses ?? [];
            _actions = actions ?? new Dictionary<string, string>();
        }

        public bool IsConnected => _connected;

        /// <summary>The time zone of the device: its local time minus UTC.</summary>
        public TimeSpan LocalOffset => _localOffset;

        /// <summary>The local endpoint the device sends notifications to, while connected.</summary>
        public IPEndPoint LocalEndPoint => _connection?.LocalEndPoint;

        public event EventHandler<AlarmEvent> AlarmReceived;

        public event EventHandler<AssetTagValueChangedEventArgs> TagValueChanged;

        public string GetRemoteEndpoint() =>
            string.Create(CultureInfo.InvariantCulture, $"{BACnetUri.Scheme}://{(_host.Contains(':', StringComparison.Ordinal) ? "[" + _host + "]" : _host)}:{_port}/{_device}");

        public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_connected)
                {
                    return;
                }

                CloseConnection();
                IPAddress address = await ResolveAsync(_host, cancellationToken).ConfigureAwait(false);
                string localIp = GetLocalIpForTarget(address);
                BACnetConnection connection = new(new IPEndPoint(address, _port), localIp, OnNotificationAsync);
                _connection = connection;
                Log.Logger.Information("BACnet: using local endpoint {Local} to reach the device {Device} at {Address}:{Port}.", connection.LocalEndPoint, _device, address, _port);

                try
                {
                    _localOffset = await ReadLocalOffsetAsync(connection, cancellationToken).ConfigureAwait(false);
                }
                catch (BACnetRequestException ex) when (ex.IsTimeout)
                {
                    Log.Logger.Warning("BACnet: the device {Device} at {Address}:{Port} does not answer.", _device, address, _port);
                    CloseConnection();
                    return;
                }

                _connected = true;
                Log.Logger.Information("BACnet: connected to the device {Device} at {Address}:{Port}.", _device, address, _port);
            }
            finally
            {
                _lifecycle.Release();
            }
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                BACnetConnection connection = _connection;
                if (connection != null && _connected)
                {
                    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
                    foreach (CovSubscription subscription in _subscriptions.Values.Where(s => s.Active))
                    {
                        try
                        {
                            await connection.RequestAsync(subscription.Service, EncodeSubscription(subscription, false), timeout.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is BACnetRequestException or OperationCanceledException or ObjectDisposedException)
                        {
                            Log.Logger.Debug("BACnet: cancelling a COV subscription failed: {Message}", ex.Message);
                        }
                    }
                }

                CloseConnection();
            }
            finally
            {
                _lifecycle.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        private void CloseConnection()
        {
            _connected = false;
            BACnetConnection connection = _connection;
            _connection = null;
            connection?.Dispose();
            _subscriptions.Clear();
            _readCache.Clear();
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            if (!_connected)
            {
                return null;
            }

            BACnetTagConfig config = ConfigOf(tag);
            try
            {
                if (config.Observe != null)
                {
                    CovSubscription subscription = await EnsureSubscriptionAsync(config.Observe, cancellationToken).ConfigureAwait(false);
                    subscription.Tags[tag] = config;
                    if (subscription.Active)
                    {
                        CovValue latest = subscription.Latest;
                        if (latest != null)
                        {
                            return new AssetValue(BACnetCodec.ToHost(latest.Value, config.Structured), latest.Status, latest.Time);
                        }

                        if (config.Read == null)
                        {
                            return new AssetValue(null, StatusCodes.BadWaitingForInitialData.Code);
                        }
                    }
                }

                BACnetRequestConfig read = config.Read ?? (config.Observe == null ? null : Polled(config.Observe));
                if (read == null)
                {
                    // a write-only property
                    return null;
                }

                if (_readCache.TryGetValue(tag.Address, out CachedValue cached) && DateTime.UtcNow - cached.Time < s_readCacheTime)
                {
                    return cached.Value;
                }

                object logical = await ReadPropertyAsync(read, cancellationToken).ConfigureAwait(false);
                object value = BACnetCodec.ToHost(logical, config.Structured);
                _readCache[tag.Address] = new CachedValue(value, DateTime.UtcNow);
                return value;
            }
            catch (BACnetRequestException ex) when (ex.IsTimeout)
            {
                Log.Logger.Warning("BACnet: {Message}", ex.Message);
                return null;
            }
            catch (BACnetRequestException ex)
            {
                Log.Logger.Warning("BACnet: reading {Property} failed: {Message}", config.Property, ex.Message);
                return new AssetValue(null, StatusCodeOf(ex, StatusCodes.BadNotReadable.Code));
            }
            catch (FormatException ex)
            {
                Log.Logger.Warning("BACnet: the value of {Property} could not be decoded: {Message}", config.Property, ex.Message);
                return new AssetValue(null, StatusCodes.BadDecodingError.Code);
            }
        }

        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            BACnetTagConfig config = ConfigOf(tag);
            BACnetRequestConfig write = config.Write ?? throw new InvalidOperationException($"The property {config.Property} is not writable with the BACnet binding.");
            BACnetWriter writer = new();
            writer.ObjectIdentifier(write.ObjectType, write.Instance, 0);
            writer.Unsigned(write.PropertyId, 1);
            if (write.ArrayIndex is uint index)
            {
                writer.Unsigned(index, 2);
            }

            writer.Opening(3);
            BacnetConfirmedServices service;
            if (write.Service == BACnetOps.WritePropertyService)
            {
                service = BacnetConfirmedServices.SERVICE_CONFIRMED_WRITE_PROPERTY;
                if (write.Relinquish)
                {
                    writer.Null();
                }
                else
                {
                    BACnetDataType type = await WriteTypeAsync(write, cancellationToken).ConfigureAwait(false);
                    BACnetCodec.Encode(writer, type, value, null, _device);
                }

                writer.Closing(3);
                if (write.Priority is int priority)
                {
                    writer.Unsigned((ulong)priority, 4);
                }
            }
            else
            {
                service = write.Service == BACnetOps.AddListElementService
                    ? BacnetConfirmedServices.SERVICE_CONFIRMED_ADD_LIST_ELEMENT
                    : BacnetConfirmedServices.SERVICE_CONFIRMED_REMOVE_LIST_ELEMENT;
                BACnetDataType member = write.DataType is { Kind: BACnetTypeKind.SequenceOf or BACnetTypeKind.List } list
                    ? list.Member ?? BACnetDataType.Any
                    : write.DataType ?? BACnetDataType.Any;
                JToken elements = BACnetCodec.ToToken(value);
                if (elements?.Type == JTokenType.String && ((string)elements).TrimStart().StartsWith('['))
                {
                    elements = BACnetCodec.ParseJson((string)elements);
                }

                foreach (JToken element in elements is JArray array ? array : new JArray(elements))
                {
                    BACnetCodec.Encode(writer, member, element, null, _device);
                }

                writer.Closing(3);
            }

            await RequestAsync(service, writer.ToArray(), cancellationToken).ConfigureAwait(false);
            _readCache.Clear();
        }

        /// <summary>The type a value is written with: the type of the Form, else the type the device has shown in a read.</summary>
        private async Task<BACnetDataType> WriteTypeAsync(BACnetRequestConfig write, CancellationToken cancellationToken)
        {
            if (write.DataType != null && write.DataType.Kind != BACnetTypeKind.Any)
            {
                return write.DataType;
            }

            string key = PropertyKey(write);
            if (!_learnedKinds.ContainsKey(key))
            {
                try
                {
                    await ReadPropertyAsync(Polled(write), cancellationToken).ConfigureAwait(false);
                }
                catch (BACnetRequestException ex) when (!ex.IsTimeout)
                {
                    Log.Logger.Debug("BACnet: reading {Key} for the type of a write failed: {Message}", key, ex.Message);
                }
                catch (FormatException)
                {
                    // the value is written with the type of the JSON value
                }
            }

            return _learnedKinds.TryGetValue(key, out BACnetTypeKind kind) && kind != BACnetTypeKind.Null
                ? BACnetDataType.Of(kind)
                : write.DataType ?? BACnetDataType.Any;
        }

        /// <summary>Reads a property and decodes it into its logical value.</summary>
        public async Task<object> ReadPropertyAsync(BACnetRequestConfig read, CancellationToken cancellationToken = default)
        {
            BACnetWriter writer = new();
            writer.ObjectIdentifier(read.ObjectType, read.Instance, 0);
            writer.Unsigned(read.PropertyId, 1);
            if (read.ArrayIndex is uint index)
            {
                writer.Unsigned(index, 2);
            }

            byte[] ack = await RequestAsync(BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY, writer.ToArray(), cancellationToken).ConfigureAwait(false);
            BACnetReader reader = new(ack ?? []);
            reader.ReadContextObjectId(0);
            reader.ReadContextUnsigned(1);
            if (reader.IsContext(2))
            {
                reader.ReadContext(2);
            }

            byte[] data = ReadEnclosed(reader, 3);
            if (data.Length > 0 && (read.DataType == null || read.DataType.Kind == BACnetTypeKind.Any))
            {
                BACnetTag first = new BACnetReader(data).Peek();
                if (!first.IsContext && BACnetCodec.KindOf(first.Number) is BACnetTypeKind kind)
                {
                    _learnedKinds[PropertyKey(read)] = kind;
                }
            }

            return BACnetCodec.Decode(data, read.DataType, _device);
        }

        private async Task<byte[]> RequestAsync(BacnetConfirmedServices service, byte[] parameters, CancellationToken cancellationToken)
        {
            BACnetConnection connection = _connection;
            if (connection == null || !_connected)
            {
                throw new BACnetRequestException($"The device {_device} is not connected.", true);
            }

            try
            {
                return await connection.RequestAsync(service, parameters, cancellationToken).ConfigureAwait(false);
            }
            catch (BACnetRequestException ex) when (ex.IsTimeout)
            {
                _connected = false;
                throw;
            }
            catch (ObjectDisposedException)
            {
                throw new BACnetRequestException($"The connection to the device {_device} is closed.", true);
            }
        }

        private async Task<TimeSpan> ReadLocalOffsetAsync(BACnetConnection connection, CancellationToken cancellationToken)
        {
            TimeSpan fallback = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
            object utcOffset;
            try
            {
                utcOffset = await ReadDevicePropertyAsync(connection, UtcOffsetProperty, cancellationToken).ConfigureAwait(false);
            }
            catch (BACnetRequestException ex) when (!ex.IsTimeout)
            {
                Log.Logger.Information("BACnet: the device {Device} has no utc-offset; its events are taken to be in the time zone of the translator.", _device);
                return fallback;
            }
            catch (FormatException)
            {
                return fallback;
            }

            bool dst = false;
            try
            {
                dst = await ReadDevicePropertyAsync(connection, DaylightSavingsStatusProperty, cancellationToken).ConfigureAwait(false) is true;
            }
            catch (Exception ex) when ((ex is BACnetRequestException request && !request.IsTimeout) || ex is FormatException)
            {
                Log.Logger.Debug("BACnet: the device {Device} has no daylight-savings-status.", _device);
            }

            if (utcOffset is not (long or ulong))
            {
                return fallback;
            }

            // UTC = local standard time + utc-offset; daylight saving time is an hour ahead of standard time
            long minutes = Convert.ToInt64(utcOffset, CultureInfo.InvariantCulture);
            return minutes is < -1440 or > 1440 ? fallback : TimeSpan.FromMinutes(-minutes + (dst ? 60 : 0));
        }

        private async Task<object> ReadDevicePropertyAsync(BACnetConnection connection, uint propertyId, CancellationToken cancellationToken)
        {
            BACnetWriter writer = new();
            writer.ObjectIdentifier(BACnetUri.DeviceObjectType, _device, 0);
            writer.Unsigned(propertyId, 1);
            byte[] ack = await connection.RequestAsync(BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY, writer.ToArray(), cancellationToken).ConfigureAwait(false);
            BACnetReader reader = new(ack ?? []);
            reader.ReadContextObjectId(0);
            reader.ReadContextUnsigned(1);
            return BACnetCodec.Decode(ReadEnclosed(reader, 3), null, _device);
        }

        private BACnetTagConfig ConfigOf(AssetTag tag) => _configs.GetOrAdd(tag.Address ?? string.Empty, static address =>
        {
            try
            {
                return BACnetTagConfig.FromJson(address) ?? throw new ArgumentException("The BACnet tag has no configuration.");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"The BACnet tag configuration {address} is not valid: {ex.Message}", ex);
            }
        });

        private static BACnetRequestConfig Polled(BACnetRequestConfig request) => new()
        {
            ObjectType = request.ObjectType,
            Instance = request.Instance,
            PropertyId = request.PropertyId,
            ArrayIndex = request.ArrayIndex,
            PropertyOmitted = request.PropertyOmitted,
            Service = BACnetOps.ReadPropertyService,
            DataType = request.DataType
        };

        private static string PropertyKey(BACnetRequestConfig request) =>
            string.Create(CultureInfo.InvariantCulture, $"{request.ObjectType},{request.Instance}/{request.PropertyId}/{request.ArrayIndex}");

        /// <summary>The elements enclosed in the context tag, as encoded.</summary>
        internal static byte[] ReadEnclosed(BACnetReader reader, int context)
        {
            reader.ExpectOpening(context);
            List<byte> data = new();
            while (!reader.IsClosing(context))
            {
                if (reader.AtEnd)
                {
                    throw new FormatException($"The closing tag [{context}] is missing.");
                }

                data.AddRange(reader.ReadRawElement());
            }

            reader.ExpectClosing(context);
            return data.ToArray();
        }

        private static uint StatusCodeOf(BACnetRequestException ex, uint fallback)
        {
            string message = ex.Message;
            return message.Contains("UNKNOWN_OBJECT", StringComparison.Ordinal) || message.Contains("UNKNOWN_PROPERTY", StringComparison.Ordinal)
                ? StatusCodes.BadNodeIdUnknown.Code
                : message.Contains("READ_ACCESS_DENIED", StringComparison.Ordinal)
                    ? StatusCodes.BadNotReadable.Code
                    : message.Contains("INVALID_ARRAY_INDEX", StringComparison.Ordinal)
                        ? StatusCodes.BadIndexRangeNoData.Code
                        : fallback;
        }

        // ---- change of value ----

        private async Task<CovSubscription> EnsureSubscriptionAsync(BACnetRequestConfig observe, CancellationToken cancellationToken)
        {
            CovSubscription subscription = _subscriptions.GetOrAdd(
                JsonConvert.SerializeObject(observe, BACnetTagConfig.SerializerSettings),
                _ => new CovSubscription(observe, (uint)Interlocked.Increment(ref s_processId)));
            if (subscription.Failed || (subscription.Active && DateTime.UtcNow < subscription.RenewAt))
            {
                return subscription;
            }

            try
            {
                await RequestAsync(subscription.Service, EncodeSubscription(subscription, true), cancellationToken).ConfigureAwait(false);
                subscription.Active = true;
                subscription.RenewAt = DateTime.UtcNow + s_covRenewal;
            }
            catch (BACnetRequestException ex) when (!ex.IsTimeout)
            {
                subscription.Failed = true;
                subscription.Active = false;
                Log.Logger.Warning(
                    "BACnet: the device {Device} does not accept {Service} of {Object}/{Property}, so it is polled: {Message}",
                    _device,
                    BACnetConnection.ServiceName(subscription.Service),
                    BACnetUri.ObjectIri(_device, observe.ObjectType, observe.Instance),
                    observe.PropertyId,
                    ex.Message);
            }

            return subscription;
        }

        private static byte[] EncodeSubscription(CovSubscription subscription, bool subscribe)
        {
            BACnetRequestConfig observe = subscription.Config;
            BACnetWriter writer = new();
            writer.Unsigned(subscription.ProcessId, 0);
            writer.ObjectIdentifier(observe.ObjectType, observe.Instance, 1);
            if (subscribe)
            {
                writer.Boolean(true, 2);
                writer.Unsigned(CovLifetimeSeconds, 3);
            }

            if (observe.UsesCovProperty)
            {
                writer.Opening(4);
                writer.Unsigned(observe.PropertyId, 0);
                if (observe.ArrayIndex is uint index)
                {
                    writer.Unsigned(index, 1);
                }

                writer.Closing(4);
                if (subscribe && observe.CovIncrement is float increment)
                {
                    writer.Real(increment, 5);
                }
            }

            return writer.ToArray();
        }

        private void OnCovNotification(byte[] body)
        {
            BACnetReader reader = new(body);
            uint processId = (uint)reader.ReadContextUnsigned(0);
            (_, uint device) = reader.ReadContextObjectId(1);
            (uint objectType, uint instance) = reader.ReadContextObjectId(2);
            reader.ReadContextUnsigned(3);
            CovSubscription subscription = _subscriptions.Values.FirstOrDefault(s =>
                s.ProcessId == processId && s.Config.ObjectType == objectType && s.Config.Instance == instance);
            if (device != _device || subscription == null)
            {
                return;
            }

            reader.ExpectOpening(4);
            bool found = false;
            object value = null;
            uint? status = null;
            while (!reader.IsClosing(4))
            {
                uint propertyId = (uint)reader.ReadContextUnsigned(0);
                if (reader.IsContext(1))
                {
                    reader.ReadContext(1);
                }

                byte[] data = ReadEnclosed(reader, 2);
                if (reader.IsContext(3))
                {
                    reader.ReadContext(3);
                }

                if (propertyId == subscription.Config.PropertyId)
                {
                    value = BACnetCodec.Decode(data, subscription.Config.DataType, _device);
                    found = true;
                }
                else if (propertyId == StatusFlagsProperty && data.Length > 0)
                {
                    BACnetReader flags = new(data);
                    byte[] content = flags.ReadApplication(out BACnetTag tag);
                    if (tag.Number == BACnetApplicationTag.BitString)
                    {
                        status = QualityOf(BACnetCodec.DecodeBitString(content));
                    }
                }
            }

            CovValue previous = subscription.Latest;
            if (found)
            {
                subscription.Latest = new CovValue(value, status ?? previous?.Status ?? StatusCodes.Good.Code, DateTime.UtcNow);
            }
            else if (status.HasValue && previous != null)
            {
                subscription.Latest = new CovValue(previous.Value, status.Value, DateTime.UtcNow);
            }
            else
            {
                return;
            }

            PushValue(subscription);
        }

        // Hands the latest value of a subscription to the host for every tag that reads it.
        private void PushValue(CovSubscription subscription)
        {
            EventHandler<AssetTagValueChangedEventArgs> handler = TagValueChanged;
            CovValue latest = subscription.Latest;
            if (handler == null || latest == null)
            {
                return;
            }

            foreach (KeyValuePair<AssetTag, BACnetTagConfig> entry in subscription.Tags)
            {
                try
                {
                    object value = BACnetCodec.ToHost(latest.Value, entry.Value.Structured);
                    handler(this, new AssetTagValueChangedEventArgs(entry.Key, new AssetValue(value, latest.Status, latest.Time)));
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "BACnet: pushing the value of {Tag} failed.", entry.Key.Name);
                }
            }
        }

        /// <summary>The quality of a value with the status flags in-alarm, fault, overridden and out-of-service.</summary>
        public static uint QualityOf(bool[] statusFlags)
        {
            bool Flag(int index) => statusFlags != null && index < statusFlags.Length && statusFlags[index];
            return Flag(1)
                ? StatusCodes.BadDeviceFailure.Code
                : Flag(3)
                    ? StatusCodes.UncertainSubstituteValue.Code
                    : Flag(2) ? StatusCodes.GoodLocalOverride.Code : StatusCodes.Good.Code;
        }

        private Task OnNotificationAsync(BACnetNotification notification)
        {
            try
            {
                if (notification.Service == BacnetConfirmedServices.SERVICE_CONFIRMED_COV_NOTIFICATION)
                {
                    OnCovNotification(notification.Body);
                }
                else if (notification.Service == BacnetConfirmedServices.SERVICE_CONFIRMED_EVENT_NOTIFICATION)
                {
                    OnEventNotification(notification.Body);
                }
            }
            catch (FormatException ex)
            {
                Log.Logger.Warning("BACnet: a notification of the device {Device} could not be decoded: {Message}", _device, ex.Message);
            }

            return Task.CompletedTask;
        }

        // ---- events ----

        private void OnEventNotification(byte[] body)
        {
            BACnetEventNotification notification = BACnetEventNotification.Decode(body, _device, _localOffset);
            if (notification.InitiatingDevice != _device)
            {
                return;
            }

            BACnetEventRecord record = BACnetEvents.FromNotification(notification, _device, _events);
            if (!record.IsAck)
            {
                _events.Add(record);
            }

            AlarmReceived?.Invoke(this, record.ToAlarmEvent());
        }

        public void StartEventSubscription()
        {
            _eventsStarted = true;
            _ = RunLoggedAsync(() => RegisterRecipientsAsync(true, CancellationToken.None), "subscribing to the events");
        }

        public void RefreshEventSubscription() => StartEventSubscription();

        public void StopEventSubscription()
        {
            if (!_eventsStarted)
            {
                return;
            }

            _eventsStarted = false;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            RunLoggedAsync(() => RegisterRecipientsAsync(false, timeout.Token), "unsubscribing from the events").Wait(TimeSpan.FromSeconds(10));
        }

        private async Task RunLoggedAsync(Func<Task> action, string what)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "BACnet: {What} of the device {Device} failed.", what, _device);
            }
        }

        /// <summary>
        /// Adds the translator to the recipient-list of every Notification Class object the events address, replacing
        /// entries of an earlier run on another port, or removes it.
        /// </summary>
        public async Task RegisterRecipientsAsync(bool register, CancellationToken cancellationToken = default)
        {
            IPEndPoint local = LocalEndPoint;
            if (!_connected || local == null)
            {
                return;
            }

            byte[] ours = BACnetEvents.EncodeDestination(local);
            foreach (uint notificationClass in _notificationClasses)
            {
                try
                {
                    BACnetWriter read = new();
                    read.ObjectIdentifier(BACnetUri.NotificationClassObjectType, notificationClass, 0);
                    read.Unsigned(BACnetOps.RecipientList, 1);
                    byte[] ack = await RequestAsync(BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY, read.ToArray(), cancellationToken).ConfigureAwait(false);
                    BACnetReader reader = new(ack ?? []);
                    reader.ReadContextObjectId(0);
                    reader.ReadContextUnsigned(1);
                    byte[] list = ReadEnclosed(reader, 3);

                    List<byte[]> destinations = BACnetEvents.SplitRecipientList(list);
                    bool present = destinations.Any(d => d.AsSpan().SequenceEqual(ours));
                    List<byte[]> remove = destinations
                        .Where(d => register ? !d.AsSpan().SequenceEqual(ours) && BACnetEvents.IsTranslatorDestination(d, local) : d.AsSpan().SequenceEqual(ours))
                        .ToList();
                    if (remove.Count > 0)
                    {
                        await ChangeRecipientsAsync(notificationClass, BacnetConfirmedServices.SERVICE_CONFIRMED_REMOVE_LIST_ELEMENT, remove, cancellationToken).ConfigureAwait(false);
                    }

                    if (register && !present)
                    {
                        await ChangeRecipientsAsync(notificationClass, BacnetConfirmedServices.SERVICE_CONFIRMED_ADD_LIST_ELEMENT, [ours], cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is BACnetRequestException or FormatException)
                {
                    Log.Logger.Warning(
                        "BACnet: the recipient-list of the Notification Class {NotificationClass} of the device {Device} could not be {Change}: {Message}",
                        notificationClass,
                        _device,
                        register ? "joined" : "left",
                        ex.Message);
                }
            }
        }

        private Task ChangeRecipientsAsync(uint notificationClass, BacnetConfirmedServices service, IEnumerable<byte[]> destinations, CancellationToken cancellationToken)
        {
            BACnetWriter writer = new();
            writer.ObjectIdentifier(BACnetUri.NotificationClassObjectType, notificationClass, 0);
            writer.Unsigned(BACnetOps.RecipientList, 1);
            writer.Opening(3);
            foreach (byte[] destination in destinations)
            {
                writer.Raw(destination);
            }

            writer.Closing(3);
            return RequestAsync(service, writer.ToArray(), cancellationToken);
        }

        /// <summary>GetEventInformation, one page: the events and whether the device has more.</summary>
        public async Task<(List<BACnetEventRecord> Events, bool MoreEvents, (uint Type, uint Instance)? Last)> GetEventInformationAsync((uint Type, uint Instance)? lastReceived, CancellationToken cancellationToken = default)
        {
            byte[] data = await RequestAsync(BacnetConfirmedServices.SERVICE_CONFIRMED_GET_EVENT_INFORMATION, BACnetEvents.EncodeGetEventInformation(lastReceived), cancellationToken).ConfigureAwait(false);
            List<BACnetEventSummary> summaries = BACnetEvents.DecodeGetEventInformation(data ?? [], _localOffset, out bool more);
            List<BACnetEventRecord> records = summaries.SelectMany(summary => BACnetEvents.Split(summary, _device, _events)).ToList();
            (uint, uint)? last = summaries.Count == 0 ? null : (summaries[^1].ObjectType, summaries[^1].Instance);
            return (records, more, last);
        }

        public async Task<IReadOnlyList<AlarmEvent>> RefreshConditionsAsync(CancellationToken cancellationToken = default)
        {
            List<AlarmEvent> conditions = new();
            (uint, uint)? last = null;
            for (int page = 0; page < MaxEventPages; page++)
            {
                (List<BACnetEventRecord> records, bool more, (uint, uint)? next) = await GetEventInformationAsync(last, cancellationToken).ConfigureAwait(false);
                conditions.AddRange(records.Select(record => record.ToAlarmEvent()));
                if (!more || next == null)
                {
                    break;
                }

                last = next;
            }

            return conditions;
        }

        public async Task<uint> AcknowledgeAsync(byte[] eventId, string comment, string acknowledgerId, CancellationToken cancellationToken = default)
        {
            if (!BACnetEvents.TryParseEventId(eventId, _localOffset, out string source, out uint state, out BACnetTimeStamp stamp)
                || !BACnetUri.TryParseObjectIri(source, out _, out uint objectType, out uint instance))
            {
                return StatusCodes.BadEventIdUnknown.Code;
            }

            string ackSource = string.IsNullOrWhiteSpace(acknowledgerId) ? DefaultAckSource : acknowledgerId;
            if (!string.IsNullOrWhiteSpace(comment))
            {
                ackSource += ": " + comment;
            }

            try
            {
                await AcknowledgeAlarmAsync(objectType, instance, state, stamp, ackSource, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                return StatusCodes.Good.Code;
            }
            catch (BACnetRequestException ex)
            {
                Log.Logger.Warning("BACnet: acknowledging the event of {Source} failed: {Message}", source, ex.Message);
                return StatusCodes.BadCommunicationError.Code;
            }
        }

        public Task<uint> SetConditionEnabledAsync(string source, string conditionName, bool enable, CancellationToken cancellationToken = default) =>
            Task.FromResult(StatusCodes.BadNotSupported.Code);

        public Task AcknowledgeAlarmAsync(uint objectType, uint instance, uint state, BACnetTimeStamp eventTime, string ackSource, DateTimeOffset ackTime, CancellationToken cancellationToken = default) =>
            RequestAsync(
                BacnetConfirmedServices.SERVICE_CONFIRMED_ACKNOWLEDGE_ALARM,
                BACnetEvents.EncodeAcknowledgeAlarm(objectType, instance, state, eventTime, ackSource, BACnetTimeStamp.FromTime(ackTime, _localOffset)),
                cancellationToken);

        // ---- actions ----

        public async Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            string name = method?.BrowseName.Name;
            if (name == null || !_actions.TryGetValue(name, out string service))
            {
                return AssetActionResult.Failure($"The action {name} has no Form of the BACnet binding.");
            }

            Dictionary<string, object> inputs = NamedInputs(name, inputArgs);
            try
            {
                return service == BACnetOps.GetEventInfoService
                    ? await GetCurrentEventsAsync(inputs, cancellationToken).ConfigureAwait(false)
                    : await AcknowledgeEventAsync(inputs, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is BACnetRequestException or FormatException or ArgumentException)
            {
                return AssetActionResult.Failure($"{name} failed: {ex.Message}");
            }
        }

        private async Task<AssetActionResult> GetCurrentEventsAsync(Dictionary<string, object> inputs, CancellationToken cancellationToken)
        {
            (uint, uint)? last = null;
            string lastSource = Text(inputs, "lastReceivedSource");
            if (lastSource != null)
            {
                if (!BACnetUri.TryParseObjectIri(lastSource, out uint? device, out uint objectType, out uint instance) || (device.HasValue && device != _device))
                {
                    return AssetActionResult.Failure($"The lastReceivedSource {lastSource} is not an object of the device {_device}.");
                }

                last = (objectType, instance);
            }

            (List<BACnetEventRecord> records, bool more, _) = await GetEventInformationAsync(last, cancellationToken).ConfigureAwait(false);
            string currentEvents = JsonConvert.SerializeObject(records.Select(record => record.ToPayload()));
            return AssetActionResult.FromOutputs("ok", [currentEvents, more]);
        }

        private async Task<AssetActionResult> AcknowledgeEventAsync(Dictionary<string, object> inputs, CancellationToken cancellationToken)
        {
            string source = Text(inputs, "source") ?? Text(inputs, "eventSource");
            if (source == null || !BACnetUri.TryParseObjectIri(source, out uint? device, out uint objectType, out uint instance) || (device.HasValue && device != _device))
            {
                return AssetActionResult.Failure($"The source {source} is not an object of the device {_device}.");
            }

            string iri = BACnetUri.ObjectIri(_device, objectType, instance);
            string toState = Text(inputs, "toState") ?? Text(inputs, "eventState") ?? Text(inputs, "ackState");
            if (toState is not (null or "offnormal" or "fault" or "normal"))
            {
                return AssetActionResult.Failure($"The toState {toState} is not offnormal, fault or normal.");
            }

            string eventTime = Text(inputs, "eventTime") ?? Text(inputs, "time");
            BACnetEventRecord seen = _events.Find(iri, null, toState, eventTime);
            BACnetTimeStamp stamp = seen?.TimeStamp;
            if (stamp == null && !BACnetTimeStamp.TryParse(eventTime, _localOffset, out stamp))
            {
                return AssetActionResult.Failure($"The eventTime {eventTime} is not a time.");
            }

            uint state = seen?.State ?? toState switch
            {
                "fault" => BACnetEvents.Fault,
                "normal" => BACnetEvents.Normal,
                _ => await OffnormalStateAsync(objectType, instance, cancellationToken).ConfigureAwait(false)
            };

            DateTimeOffset ackTime = DateTimeOffset.UtcNow;
            string ackTimeText = Text(inputs, "ackTime");
            if (ackTimeText != null)
            {
                if (!BACnetTimeStamp.TryParse(ackTimeText, _localOffset, out BACnetTimeStamp parsed))
                {
                    return AssetActionResult.Failure($"The ackTime {ackTimeText} is not a time.");
                }

                ackTime = parsed.Time;
            }

            await AcknowledgeAlarmAsync(objectType, instance, state, stamp, Text(inputs, "ackSource") ?? DefaultAckSource, ackTime, cancellationToken).ConfigureAwait(false);
            return AssetActionResult.FromStatus("ok");
        }

        /// <summary>The offnormal state of an object, which the event-state of the object tells while it is in it.</summary>
        private async Task<uint> OffnormalStateAsync(uint objectType, uint instance, CancellationToken cancellationToken)
        {
            try
            {
                object state = await ReadPropertyAsync(
                    new BACnetRequestConfig { ObjectType = objectType, Instance = instance, PropertyId = BACnetEvents.EventStateProperty, DataType = BACnetDataType.Of(BACnetTypeKind.Enumerated) },
                    cancellationToken).ConfigureAwait(false);
                return state is ulong value && value is >= BACnetEvents.Offnormal and <= uint.MaxValue && value != BACnetEvents.Fault ? (uint)value : BACnetEvents.Offnormal;
            }
            catch (BACnetRequestException ex) when (!ex.IsTimeout)
            {
                return BACnetEvents.Offnormal;
            }
        }

        /// <summary>The inputs of an action by name: positional arguments named by the input of the action, or one JSON object.</summary>
        private Dictionary<string, object> NamedInputs(string action, IList<object> inputs)
        {
            Dictionary<string, object> named = new(StringComparer.OrdinalIgnoreCase);
            if (inputs is { Count: 1 })
            {
                JObject json = inputs[0] switch
                {
                    string text when text.TrimStart().StartsWith('{') => TryParseObject(text),
                    byte[] bytes => TryParseObject(Encoding.UTF8.GetString(bytes)),
                    IDictionary<string, object> dictionary => JObject.FromObject(dictionary),
                    _ => null
                };

                if (json != null)
                {
                    foreach (JProperty property in json.Properties())
                    {
                        named[property.Name] = property.Value.Type is JTokenType.Null ? null : property.Value.Type is JTokenType.String ? (string)property.Value : property.Value.ToString(Formatting.None);
                    }

                    return named;
                }
            }

            string[] names = _td?.Actions != null && _td.Actions.TryGetValue(action, out TDAction tdAction)
                ? tdAction?.Input?.Properties?.Keys.ToArray() ?? []
                : [];
            for (int i = 0; i < Math.Min(names.Length, inputs?.Count ?? 0); i++)
            {
                named[names[i]] = inputs[i];
            }

            return named;
        }

        private static JObject TryParseObject(string text)
        {
            try
            {
                return BACnetCodec.ParseJsonObject(text);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string Text(Dictionary<string, object> inputs, string name) =>
            inputs.TryGetValue(name, out object value) && value != null && Convert.ToString(value, CultureInfo.InvariantCulture) is string text && !string.IsNullOrWhiteSpace(text)
                ? text.Trim()
                : null;

        // ---- network ----

        private static async Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress address))
            {
                return address;
            }

            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? throw new SocketException((int)SocketError.HostNotFound);
        }

        /// <summary>The local IPv4 address on the subnet of the device, else the one the routing table picks.</summary>
        public static string GetLocalIpForTarget(IPAddress target)
        {
            ArgumentNullException.ThrowIfNull(target);
            string configured = Environment.GetEnvironmentVariable("BACNET_LOCAL_IP");
            if (!string.IsNullOrWhiteSpace(configured) && !IPAddress.IsLoopback(target))
            {
                return configured.Trim();
            }

            byte[] t = target.MapToIPv4().GetAddressBytes();
            foreach (System.Net.NetworkInformation.NetworkInterface nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                {
                    continue;
                }

                foreach (System.Net.NetworkInformation.UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null)
                    {
                        continue;
                    }

                    byte[] l = unicast.Address.GetAddressBytes();
                    byte[] m = unicast.IPv4Mask.GetAddressBytes();
                    bool match = true;
                    for (int i = 0; i < 4; i++)
                    {
                        if ((l[i] & m[i]) != (t[i] & m[i]))
                        {
                            match = false;
                            break;
                        }
                    }

                    if (match)
                    {
                        return unicast.Address.ToString();
                    }
                }
            }

            // let the routing table pick the interface
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(target.MapToIPv4(), 0xBAC0);
            return ((IPEndPoint)socket.LocalEndPoint).Address.ToString();
        }

        private sealed record CachedValue(object Value, DateTime Time);

        private sealed record CovValue(object Value, uint Status, DateTime Time);

        private sealed class CovSubscription
        {
            public CovSubscription(BACnetRequestConfig config, uint processId)
            {
                Config = config;
                ProcessId = processId;
            }

            public BACnetRequestConfig Config { get; }

            public uint ProcessId { get; }

            /// <summary>The tags that read the subscribed property, with their configuration.</summary>
            public ConcurrentDictionary<AssetTag, BACnetTagConfig> Tags { get; } = new(ReferenceEqualityComparer.Instance);

            public BacnetConfirmedServices Service => Config.UsesCovProperty
                ? BacnetConfirmedServices.SERVICE_CONFIRMED_SUBSCRIBE_COV_PROPERTY
                : BacnetConfirmedServices.SERVICE_CONFIRMED_SUBSCRIBE_COV;

            public volatile bool Active;

            public volatile bool Failed;

            public DateTime RenewAt;

            public volatile CovValue Latest;
        }
    }

    /// <summary>A BACnet device whose Thing Description has events: its events are OPC UA conditions that can be acknowledged.</summary>
    public sealed class BACNetConditionAsset : BACNetAsset, IConditionAsset
    {
        public BACNetConditionAsset(ThingDescription td, string host, int port, uint device, IReadOnlyList<uint> notificationClasses, IReadOnlyDictionary<string, string> actions)
            : base(td, host, port, device, notificationClasses, actions)
        {
        }
    }
}
