namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// An OPC A&amp;E server, accessed as the OPC A&amp;E binding maps the WoT operations: every event Form is an event
    /// subscription whose events become OPC UA events and conditions, the OPC UA condition methods are mapped onto
    /// AckCondition and Enable/DisableConditionBySource, ConditionRefresh onto a refresh of the subscriptions, and a
    /// property Form that addresses the server object reads the server status.
    /// </summary>
    public sealed class OPCAEAsset : IConditionAsset
    {
        private const string SubscriptionName = "UAEdgeTranslator";

        private const int RecentEventCapacity = 1024;

        private static readonly TimeSpan s_refreshTimeout = TimeSpan.FromSeconds(30);

        private static readonly TimeSpan s_maxReconnectDelay = TimeSpan.FromSeconds(60);

        private readonly OpcClassicServer _server;

        private readonly IReadOnlyList<OpcAeSubscriptionConfig> _configs;

        private readonly object _lock = new();

        private readonly List<SubscriptionContext> _subscriptions = new();

        private readonly Dictionary<int, string> _categories = new();

        private readonly Dictionary<(int Category, int Attribute), string> _attributeNames = new();

        private readonly HashSet<string> _recentEvents = new(StringComparer.Ordinal);

        private readonly Queue<string> _recentOrder = new();

        private readonly SemaphoreSlim _refreshGate = new(1, 1);

        private Opc.Ae.Server _client;

        private bool _subscribed;

        private volatile string _shutdownReason;

        private CancellationTokenSource _reconnect;

        private bool _disposed;

        public OPCAEAsset(OpcClassicServer server, IReadOnlyList<OpcAeSubscriptionConfig> subscriptions)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _configs = subscriptions ?? Array.Empty<OpcAeSubscriptionConfig>();
        }

        public event EventHandler<AlarmEvent> AlarmReceived;

        public bool IsConnected
        {
            get
            {
                Opc.Ae.Server client = _client;
                return client != null && client.IsConnected;
            }
        }

        /// <summary>Creates the client of the server; the binding uses local COM only.</summary>
        internal static Opc.Ae.Server CreateClient(OpcClassicServer server)
        {
            Opc.URL url = new(server.ClassicUrl);
            return new Opc.Ae.Server(new OpcCom.Factory(), url);
        }

        /// <summary>Disconnects and releases a client, ignoring the errors of a server that is already gone.</summary>
        internal static void Release(Opc.Ae.Server client)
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
                Log.Logger.Debug(ex, "Disconnecting from the OPC A&E server failed.");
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
                "OPC Classic Core Components are required for OPC A&E. Install the 32-bit OPC Foundation Core Components redistributable, then restart UA Edge Translator.", ex),
            Opc.ResultIDException result => new InvalidOperationException($"The OPC A&E server {server.ServerId} failed: {result.Result}. {result.Message}", ex),
            _ => ex
        };

        public string GetRemoteEndpoint() => _server.Uri;

        /// <summary>Throws the explained exception when <see cref="Explain"/> replaces <paramref name="ex"/>; otherwise returns so that the caller rethrows.</summary>
        private void Rethrow(Exception ex)
        {
            Exception explained = Explain(ex, _server);
            if (!ReferenceEquals(explained, ex))
            {
                throw explained;
            }
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                StopReconnect();
                ConnectCore();
            }

            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                StopReconnect();
                DisconnectCore();
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (_lock)
            {
                _disposed = true;
                _subscribed = false;
                StopReconnect();
                DisconnectCore();
            }

            return ValueTask.CompletedTask;
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            OpcAeStatusConfig config = JsonConvert.DeserializeObject<OpcAeStatusConfig>(tag.Address ?? "{}") ?? new OpcAeStatusConfig();
            Task<object> read = Task.Run(ReadStatus, cancellationToken);
            try
            {
                return config.Timeout is uint timeout && timeout > 0
                    ? await read.WaitAsync(TimeSpan.FromMilliseconds(timeout), cancellationToken).ConfigureAwait(false)
                    : await read.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.Logger.Warning("Reading the status of OPC A&E server {ServerId} timed out after {Timeout} ms.", _server.ServerId, config.Timeout);
                return new AssetValue(null, StatusCodes.BadTimeout.Code, DateTime.UtcNow);
            }
        }

        public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The OPC A&E binding defines no mapping for writeproperty.");

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default) =>
            Task.FromResult(AssetActionResult.Failure("The OPC A&E binding defines no mapping for invokeaction."));

        /// <summary>Creates the event subscriptions of the event Forms; does nothing when they exist.</summary>
        public void StartEventSubscription()
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _subscribed = true;
                if (_subscriptions.Count == 0)
                {
                    Subscribe(RequireClient());
                }
            }
        }

        /// <summary>Requests a refresh of every subscription; its events are reported like any other.</summary>
        public void RefreshEventSubscription()
        {
            lock (_lock)
            {
                foreach (SubscriptionContext context in _subscriptions)
                {
                    try
                    {
                        context.Subscription.Refresh();
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Warning("Refreshing an OPC A&E subscription of {ServerId} failed: {Message}", _server.ServerId, ex.Message);
                    }
                }
            }
        }

        public void StopEventSubscription()
        {
            lock (_lock)
            {
                _subscribed = false;
                Unsubscribe();
            }
        }

        public Task<uint> AcknowledgeAsync(byte[] eventId, string comment, string acknowledgerId, CancellationToken cancellationToken = default)
        {
            if (!OpcAeMapping.TryDecodeEventId(eventId, out OpcAeEventKey key) || string.IsNullOrEmpty(key.Source) || string.IsNullOrEmpty(key.ConditionName))
            {
                return Task.FromResult(StatusCodes.BadEventIdUnknown.Code);
            }

            // the acknowledger ID becomes part of the alarm record and must not be empty
            string acknowledger = string.IsNullOrWhiteSpace(acknowledgerId) ? SubscriptionName : acknowledgerId;
            return Task.Run(() =>
            {
                Opc.Ae.EventAcknowledgement acknowledgement = new()
                {
                    SourceName = key.Source,
                    ConditionName = key.ConditionName,
                    ActiveTime = key.ActiveTime.ToLocalTime(),
                    Cookie = key.Cookie
                };

                try
                {
                    Opc.ResultID[] results = RequireClient().AcknowledgeCondition(acknowledger, comment ?? string.Empty, [acknowledgement]);
                    Opc.ResultID result = results is { Length: > 0 } ? results[0] : Opc.ResultID.S_OK;
                    return OpcAeMapping.AcknowledgeResult(result.Name?.Name, result.Succeeded());
                }
                catch (Opc.ResultIDException ex)
                {
                    return OpcAeMapping.AcknowledgeResult(ex.Result.Name?.Name, false);
                }
            }, cancellationToken);
        }

        /// <summary>
        /// OPC A&amp;E can only enable and disable all conditions of a source, so a condition is only enabled or disabled
        /// when it is the only condition of its source.
        /// </summary>
        public Task<uint> SetConditionEnabledAsync(string source, string conditionName, bool enable, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(conditionName))
            {
                return Task.FromResult(StatusCodes.BadNodeIdUnknown.Code);
            }

            return Task.Run(() =>
            {
                Opc.Ae.Server client = RequireClient();
                try
                {
                    string[] conditions = client.QueryConditionNames(source) ?? [];
                    if (conditions.Length != 1 || !string.Equals(conditions[0], conditionName, StringComparison.Ordinal))
                    {
                        return StatusCodes.BadNotSupported.Code;
                    }

                    Opc.ResultID[] results = enable ? client.EnableConditionBySource([source]) : client.DisableConditionBySource([source]);
                    Opc.ResultID result = results is { Length: > 0 } ? results[0] : Opc.ResultID.S_OK;
                    return OpcAeMapping.EnableResult(result.Name?.Name, result.Succeeded());
                }
                catch (Opc.ResultIDException ex)
                {
                    return OpcAeMapping.EnableResult(ex.Result.Name?.Name, false);
                }
            }, cancellationToken);
        }

        /// <summary>
        /// Refreshes every subscription and returns the condition events of the refresh callbacks, which are not
        /// reported through <see cref="AlarmReceived"/>.
        /// </summary>
        public async Task<IReadOnlyList<AlarmEvent>> RefreshConditionsAsync(CancellationToken cancellationToken = default)
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SubscriptionContext[] contexts;
                lock (_lock)
                {
                    contexts = _subscriptions.ToArray();
                }

                Dictionary<string, AlarmEvent> conditions = new(StringComparer.Ordinal);
                foreach (SubscriptionContext context in contexts)
                {
                    foreach (AlarmEvent alarm in await RefreshAsync(context, cancellationToken).ConfigureAwait(false))
                    {
                        conditions[alarm.Source + "\u0000" + alarm.ConditionName] = alarm;
                    }
                }

                return conditions.Values.ToArray();
            }
            finally
            {
                _refreshGate.Release();
            }
        }

        private async Task<IReadOnlyList<AlarmEvent>> RefreshAsync(SubscriptionContext context, CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<AlarmEvent> collected = new();
            lock (context)
            {
                context.RefreshEvents = collected;
                context.RefreshDone = done;
            }

            try
            {
                await Task.Run(() => context.Subscription.Refresh(), cancellationToken).ConfigureAwait(false);
                await done.Task.WaitAsync(s_refreshTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Opc.ResultIDException ex) when (ex.Result.Name?.Name == "E_BUSY")
            {
                throw new InvalidOperationException($"A refresh is already in progress for an OPC A&E subscription of {_server.ServerId}.", ex);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // the refresh did not complete in time: cancel it, and report what arrived
                try
                {
                    context.Subscription.CancelRefresh();
                }
                catch (Exception cancel)
                {
                    Log.Logger.Debug(cancel, "Cancelling an OPC A&E refresh failed.");
                }

                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }
            finally
            {
                lock (context)
                {
                    context.RefreshEvents = null;
                    context.RefreshDone = null;
                }
            }

            lock (context)
            {
                return collected.ToArray();
            }
        }

        private void ConnectCore()
        {
            DisconnectCore();

            Opc.Ae.Server client = CreateClient(_server);
            try
            {
                client.Connect();
                client.ServerShutdown += OnShutdown;
                LoadEventSpace(client);
            }
            catch (Exception ex)
            {
                client.ServerShutdown -= OnShutdown;
                Release(client);
                Rethrow(ex);
                throw;
            }

            _client = client;
            _shutdownReason = null;
            Log.Logger.Information("Connected to OPC A&E server {ServerId}", _server.ServerId);

            if (_subscribed)
            {
                // events that occurred while the connection was lost are only recovered by a refresh
                Subscribe(client, forceRefresh: true);
            }
        }

        private void DisconnectCore()
        {
            Opc.Ae.Server client = _client;
            _client = null;
            Unsubscribe();
            if (client == null)
            {
                return;
            }

            client.ServerShutdown -= OnShutdown;
            Release(client);
            Log.Logger.Information("Disconnected from OPC A&E server {ServerId}", _server.ServerId);
        }

        /// <summary>Reads the category descriptions and attribute descriptions that the conversion of events needs.</summary>
        private void LoadEventSpace(Opc.Ae.Server client)
        {
            _categories.Clear();
            _attributeNames.Clear();
            foreach (int eventType in new[] { OpcAeMapping.SimpleEvent, OpcAeMapping.TrackingEvent, OpcAeMapping.ConditionEvent })
            {
                Opc.Ae.Category[] categories;
                try
                {
                    categories = client.QueryEventCategories(eventType) ?? [];
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning("Querying the OPC A&E event categories of {ServerId} failed: {Message}", _server.ServerId, ex.Message);
                    continue;
                }

                foreach (Opc.Ae.Category category in categories)
                {
                    _categories[category.ID] = category.Name;
                }
            }

            foreach (int category in _configs.SelectMany(config => config.ReturnedAttributes.Keys).Distinct())
            {
                try
                {
                    foreach (Opc.Ae.Attribute attribute in client.QueryEventAttributes(category) ?? [])
                    {
                        _attributeNames[(category, attribute.ID)] = attribute.Name;
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning("Querying the OPC A&E event attributes of category {Category} failed: {Message}", category, ex.Message);
                }
            }
        }

        private void Subscribe(Opc.Ae.Server client, bool forceRefresh = false)
        {
            int available;
            try
            {
                available = client.QueryAvailableFilters();
            }
            catch (Exception ex)
            {
                Rethrow(ex);
                throw;
            }

            try
            {
                foreach (OpcAeSubscriptionConfig config in _configs)
                {
                    _subscriptions.Add(CreateSubscription(client, config, available, forceRefresh));
                }
            }
            catch (Exception ex)
            {
                Unsubscribe();
                Rethrow(ex);
                throw;
            }
        }

        private SubscriptionContext CreateSubscription(Opc.Ae.Server client, OpcAeSubscriptionConfig config, int availableFilters, bool forceRefresh)
        {
            int missing = config.RequiredFilters() & ~availableFilters;
            if (missing != 0)
            {
                // an unfiltered subscription would deliver events the Form excludes
                throw new NotSupportedException($"The OPC A&E server {_server.ServerId} does not support the filter {(Opc.Ae.FilterType)missing} that an event Form requests.");
            }

            Opc.Ae.SubscriptionState state = new()
            {
                Name = SubscriptionName,
                Active = false,
                BufferTime = (int)Math.Min(config.BufferTime, int.MaxValue),
                MaxSize = (int)Math.Min(config.MaxSize, int.MaxValue)
            };

            if (config.KeepAlive is uint keepAlive)
            {
                state.KeepAlive = (int)Math.Min(keepAlive, int.MaxValue);
            }

            Opc.Ae.ISubscription subscription = client.CreateSubscription(state);
            SubscriptionContext context = new(subscription, config);
            try
            {
                Opc.Ae.SubscriptionFilters filters = new()
                {
                    EventTypes = config.EventTypes,
                    LowSeverity = config.LowSeverity,
                    HighSeverity = config.HighSeverity
                };

                filters.Categories.AddRange(config.Categories);
                filters.Areas.AddRange(config.Areas);
                filters.Sources.AddRange(config.Sources);
                subscription.SetFilters(filters);

                foreach ((int category, int[] attributeIds) in config.ReturnedAttributes)
                {
                    subscription.SelectReturnedAttributes(category, attributeIds);
                }

                context.Handler = (notifications, refresh, lastRefresh) => OnEvents(context, notifications, refresh, lastRefresh);
                subscription.EventChanged += context.Handler;
                Opc.Ae.SubscriptionState revised = subscription.ModifyState((int)Opc.Ae.StateMask.Active, new Opc.Ae.SubscriptionState { Active = true });
                if (revised != null && (revised.BufferTime != state.BufferTime || revised.MaxSize != state.MaxSize || (config.KeepAlive != null && revised.KeepAlive != state.KeepAlive)))
                {
                    Log.Logger.Information(
                        "The OPC A&E server {ServerId} revised a subscription to buffer time {BufferTime} ms, maximum size {MaxSize} and keep-alive {KeepAlive} ms.",
                        _server.ServerId, revised.BufferTime, revised.MaxSize, revised.KeepAlive);
                }

                if (config.Refresh || forceRefresh)
                {
                    subscription.Refresh();
                }
            }
            catch
            {
                Close(context);
                throw;
            }

            return context;
        }

        private void Unsubscribe()
        {
            foreach (SubscriptionContext context in _subscriptions)
            {
                Close(context);
            }

            _subscriptions.Clear();
            lock (_recentEvents)
            {
                _recentEvents.Clear();
                _recentOrder.Clear();
            }
        }

        private static void Close(SubscriptionContext context)
        {
            try
            {
                if (context.Handler != null)
                {
                    context.Subscription.EventChanged -= context.Handler;
                }

                lock (context)
                {
                    if (context.RefreshDone != null)
                    {
                        context.Subscription.CancelRefresh();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Closing an OPC A&E subscription failed.");
            }
            finally
            {
                (context.Subscription as IDisposable)?.Dispose();
                lock (context)
                {
                    context.RefreshDone?.TrySetCanceled();
                }
            }
        }

        private void OnEvents(SubscriptionContext context, Opc.Ae.EventNotification[] notifications, bool refresh, bool lastRefresh)
        {
            // an empty callback is a keep-alive, not a notification
            DateTime receiveTime = DateTime.UtcNow;
            foreach (Opc.Ae.EventNotification notification in notifications ?? [])
            {
                AlarmEvent alarm;
                try
                {
                    alarm = Convert(context.Config, notification, receiveTime);
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning("Converting an OPC A&E event of {ServerId} failed: {Message}", _server.ServerId, ex.Message);
                    continue;
                }

                if (refresh)
                {
                    lock (context)
                    {
                        if (context.RefreshEvents != null)
                        {
                            context.RefreshEvents.Add(alarm);
                            continue;
                        }
                    }
                }

                if (_subscriptions.Count > 1 && !IsNew(alarm, notification))
                {
                    continue;
                }

                try
                {
                    AlarmReceived?.Invoke(this, alarm);
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "Reporting an OPC A&E event of {ServerId} failed.", _server.ServerId);
                }
            }

            if (refresh && lastRefresh)
            {
                lock (context)
                {
                    context.RefreshDone?.TrySetResult(true);
                }
            }
        }

        /// <summary>Drops an event that another subscription with an overlapping filter has already reported.</summary>
        private bool IsNew(AlarmEvent alarm, Opc.Ae.EventNotification notification)
        {
            string key = string.Concat(System.Convert.ToBase64String(alarm.EventId ?? []), "|", notification.ChangeMask.ToString(System.Globalization.CultureInfo.InvariantCulture), "|",
                alarm.Time.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), "|", alarm.Message);
            lock (_recentEvents)
            {
                if (!_recentEvents.Add(key))
                {
                    return false;
                }

                _recentOrder.Enqueue(key);
                if (_recentOrder.Count > RecentEventCapacity)
                {
                    _recentEvents.Remove(_recentOrder.Dequeue());
                }

                return true;
            }
        }

        private AlarmEvent Convert(OpcAeSubscriptionConfig config, Opc.Ae.EventNotification notification, DateTime receiveTime)
        {
            List<KeyValuePair<string, object>> attributes = new();
            object[] values = notification.Attributes?.ToArray()?.Cast<object>().ToArray() ?? [];
            if (values.Length > 0 && config.ReturnedAttributes.TryGetValue(notification.EventCategory, out int[] ids))
            {
                for (int i = 0; i < values.Length && i < ids.Length; i++)
                {
                    string name = _attributeNames.TryGetValue((notification.EventCategory, ids[i]), out string description) && !string.IsNullOrEmpty(description)
                        ? description
                        : "Attribute" + ids[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
                    attributes.Add(new KeyValuePair<string, object>(name, values[i]));
                }
            }

            OpcAeEventData data = new()
            {
                Source = notification.SourceID,
                Time = OpcHdaMapping.ToUtc(notification.Time),
                Message = notification.Message,
                EventType = (int)notification.EventType,
                Category = notification.EventCategory,
                Severity = notification.Severity,
                ConditionName = notification.ConditionName,
                SubConditionName = notification.SubConditionName,
                ChangeMask = notification.ChangeMask,
                NewState = notification.NewState,
                Quality = notification.Quality.GetCode(),
                AckRequired = notification.AckRequired,
                ActiveTime = OpcHdaMapping.ToUtc(notification.ActiveTime),
                Cookie = notification.Cookie,
                ActorId = notification.ActorID,
                Attributes = attributes
            };

            _categories.TryGetValue(notification.EventCategory, out string category);
            return OpcAeMapping.ToAlarmEvent(data, category, _server.Uri, receiveTime);
        }

        private object ReadStatus()
        {
            Opc.Ae.ServerStatus status = RequireClient().GetStatus();
            Dictionary<string, object> result = new(StringComparer.Ordinal);
            OpcClassicServerStatus.AddText(result, "state", OpcClassicServerStatus.StateName((int)status.ServerState));
            OpcClassicServerStatus.AddTime(result, "startTime", OpcHdaMapping.ToUtc(status.StartTime));
            OpcClassicServerStatus.AddTime(result, "currentTime", OpcHdaMapping.ToUtc(status.CurrentTime));
            OpcClassicServerStatus.AddTime(result, "lastUpdateTime", OpcHdaMapping.ToUtc(status.LastUpdateTime));
            OpcClassicServerStatus.AddText(result, "version", status.ProductVersion);
            OpcClassicServerStatus.AddText(result, "vendorInfo", status.VendorInfo);
            return result;
        }

        private Opc.Ae.Server RequireClient()
        {
            Opc.Ae.Server client = _client;
            if (client != null && client.IsConnected)
            {
                return client;
            }

            string reason = _shutdownReason;
            throw new InvalidOperationException(reason != null
                ? $"The OPC A&E server {_server.ServerId} shut down: {reason}"
                : $"The OPC A&E server {_server.ServerId} is not connected.");
        }

        private void OnShutdown(string reason)
        {
            // the server asks its clients to release all references: end the subscriptions, and reconnect later
            _shutdownReason = string.IsNullOrEmpty(reason) ? "no reason given" : reason;
            Log.Logger.Error("The OPC A&E server {ServerId} is shutting down, which ends its event subscriptions: {Reason}", _server.ServerId, _shutdownReason);
            Opc.Ae.Server sender = _client;
            _ = Task.Run(() =>
            {
                lock (_lock)
                {
                    if (_disposed || !ReferenceEquals(_client, sender))
                    {
                        return;
                    }

                    DisconnectCore();
                    if (_subscribed)
                    {
                        StartReconnect();
                    }
                }
            });
        }

        /// <summary>Reconnects in the background, because an asset with only events is not polled by the host.</summary>
        private void StartReconnect()
        {
            StopReconnect();
            CancellationTokenSource cancellation = new();
            _reconnect = cancellation;
            _ = Task.Run(async () =>
            {
                TimeSpan delay = TimeSpan.FromSeconds(5);
                while (!cancellation.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    lock (_lock)
                    {
                        if (cancellation.IsCancellationRequested || _disposed || IsConnected)
                        {
                            return;
                        }

                        try
                        {
                            ConnectCore();
                            return;
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Warning("Reconnecting to OPC A&E server {ServerId} failed: {Message}", _server.ServerId, ex.Message);
                        }
                    }

                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, s_maxReconnectDelay.Ticks));
                }
            });
        }

        private void StopReconnect()
        {
            CancellationTokenSource reconnect = _reconnect;
            _reconnect = null;
            if (reconnect != null)
            {
                reconnect.Cancel();
                reconnect.Dispose();
            }
        }

        /// <summary>An event subscription of an event Form.</summary>
        private sealed class SubscriptionContext
        {
            public SubscriptionContext(Opc.Ae.ISubscription subscription, OpcAeSubscriptionConfig config)
            {
                Subscription = subscription;
                Config = config;
            }

            public Opc.Ae.ISubscription Subscription { get; }

            public OpcAeSubscriptionConfig Config { get; }

            public Opc.Ae.EventChangedEventHandler Handler { get; set; }

            /// <summary>The events of a refresh that <see cref="RefreshConditionsAsync"/> requested.</summary>
            public List<AlarmEvent> RefreshEvents { get; set; }

            public TaskCompletionSource<bool> RefreshDone { get; set; }
        }
    }
}
