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
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using TitaniumAS.Opc.Client.Common;
    using TitaniumAS.Opc.Client.Da;
    using TitaniumAS.Opc.Client.Da.Browsing;

    /// <summary>
    /// An OPC DA server, accessed as the OPC DA binding maps the WoT operations: readproperty reads an item of an
    /// inactive group (with the maxAge of OPC DA 3.0, or from the device), observeproperty adds the item to an active
    /// group per update rate and deadband whose data change notifications the host delivers, writeproperty writes the
    /// converted value, and a Form that addresses the server object reads the server status.
    /// </summary>
    public sealed class OPCDAAsset : IAsset
    {
        private const string ReadGroupName = "UAEdgeTranslator.Read";

        private const string ObserveGroupPrefix = "UAEdgeTranslator.Observe.";

        private const int TimeZoneProperty = 108;

        private readonly OpcClassicServer _server;

        private readonly object _lock = new();

        private readonly Dictionary<string, OpcDaGroup> _groups = new(StringComparer.Ordinal);

        private readonly Dictionary<string, OpcDaItem> _items = new(StringComparer.Ordinal);

        private readonly Dictionary<string, int?> _timeZones = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<OpcDaItem, OpcDaItemValue> _notifications = new();

        private readonly ConcurrentDictionary<string, OpcDaTagConfig> _configs = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, bool> _precisionWarnings = new(StringComparer.Ordinal);

        private OpcDaServer _client;

        private volatile string _shutdownReason;

        public OPCDAAsset(OpcClassicServer server)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
        }

        public bool IsConnected
        {
            get
            {
                OpcDaServer client = _client;
                return client != null && client.IsConnected;
            }
        }

        /// <summary>Creates the client of the server; the binding uses local COM only.</summary>
        internal static OpcDaServer CreateClient(OpcClassicServer server) =>
            server.Clsid is Guid clsid ? new OpcDaServer(clsid, OpcClassicUri.LocalHost) : new OpcDaServer(server.ServerId, OpcClassicUri.LocalHost);

        public string GetRemoteEndpoint() => _server.Uri;

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                DisconnectCore();

                OpcDaServer client = CreateClient(_server);
                try
                {
                    client.Connect();
                }
                catch
                {
                    client.Dispose();
                    throw;
                }

                client.Shutdown += OnShutdown;
                _client = client;
                _shutdownReason = null;
            }

            Log.Logger.Information("Connected to OPC DA server {ServerId}", _server.ServerId);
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
                DisconnectCore();
            }

            return ValueTask.CompletedTask;
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            OpcDaTagConfig config = ConfigOf(tag);
            if (!config.Read && !config.Observe)
            {
                // a write-only property has no value to read
                return null;
            }

            try
            {
                return await RunAsync(config.Timeout, () => ReadCore(config), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.Logger.Warning("Reading OPC DA item {ItemId} timed out after {Timeout} ms.", config.ItemId ?? "(server status)", config.Timeout);
                return new AssetValue(null, StatusCodes.BadTimeout.Code, DateTime.UtcNow);
            }
        }

        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);
            OpcDaTagConfig config = ConfigOf(tag);
            if (!config.Write)
            {
                throw new InvalidOperationException($"The property {tag.Name} has no OPC DA Form with writeproperty.");
            }

            await RunAsync(config.Timeout, () => WriteCore(config, value), cancellationToken).ConfigureAwait(false);
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(AssetActionResult.Failure("The OPC DA binding defines no mapping for invokeaction."));
        }

        private static async Task<T> RunAsync<T>(uint? timeout, Func<T> operation, CancellationToken cancellationToken)
        {
            Task<T> task = Task.Run(operation, cancellationToken);
            return timeout is uint milliseconds && milliseconds > 0
                ? await task.WaitAsync(TimeSpan.FromMilliseconds(milliseconds), cancellationToken).ConfigureAwait(false)
                : await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private OpcDaTagConfig ConfigOf(AssetTag tag) =>
            _configs.GetOrAdd(tag.Address ?? string.Empty, address => JsonConvert.DeserializeObject<OpcDaTagConfig>(address)
                ?? throw new ArgumentException($"The tag {tag.Name} has no OPC DA configuration."));

        private object ReadCore(OpcDaTagConfig config)
        {
            lock (_lock)
            {
                OpcDaServer client = RequireClient();
                if (config.IsServer)
                {
                    return ReadStatus(client);
                }

                if (config.PropertyId is uint propertyId)
                {
                    return ReadItemProperty(client, config, propertyId);
                }

                OpcDaItem item = GetItem(client, config, out int error);
                if (item == null)
                {
                    return new AssetValue(null, OpcClassicHResults.ToStatusCode(error), DateTime.UtcNow);
                }

                if (item.AccessRights != OpcDaAccessRights.Ignore && (item.AccessRights & OpcDaAccessRights.Read) == 0)
                {
                    return new AssetValue(null, StatusCodes.BadNotReadable.Code, DateTime.UtcNow);
                }

                // The host polls an observed item at its update rate; the latest data change notification is what it delivers.
                if (!config.Observe || !_notifications.TryGetValue(item, out OpcDaItemValue value))
                {
                    value = ReadItem(item, config);
                }

                return ToAssetValue(client, config, value);
            }
        }

        private static OpcDaItemValue ReadItem(OpcDaItem item, OpcDaTagConfig config)
        {
            OpcDaGroup group = item.Group;
            if (group.IsSupported(OpcDaGroupFeatures.ReadMaxAge))
            {
                // 0xFFFFFFFF requests the cached value regardless of its age; the longest TimeSpan the
                // client library passes as a DWORD of milliseconds is int.MaxValue (24.8 days).
                TimeSpan maxAge = TimeSpan.FromMilliseconds(Math.Min(config.MaxAge, int.MaxValue));
                return group.ReadMaxAge(new[] { item }, maxAge)?.FirstOrDefault();
            }

            bool cacheAllowed = config.MaxAge > 0 && group.IsActive && item.IsActive
                && (config.MaxAge == uint.MaxValue || group.UpdateRate.TotalMilliseconds <= config.MaxAge);
            return group.Read(new[] { item }, cacheAllowed ? OpcDaDataSource.Cache : OpcDaDataSource.Device)?.FirstOrDefault();
        }

        private AssetValue ToAssetValue(OpcDaServer client, OpcDaTagConfig config, OpcDaVQTE value)
        {
            if (value == null)
            {
                return new AssetValue(null, StatusCodes.BadNoData.Code, DateTime.UtcNow);
            }

            if (value.Error.Failed)
            {
                return new AssetValue(null, OpcClassicHResults.ToStatusCode(value.Error), DateTime.UtcNow);
            }

            uint status = OpcClassicQuality.ToStatusCode(value.Quality);
            DateTime? timestamp = value.Timestamp.UtcDateTime.Year > 1601 ? value.Timestamp.UtcDateTime : null;
            object raw = value.Value;
            if (!IsBindingValue(raw))
            {
                // the binding rejects an unsupported type rather than decoding it as another type
                return new AssetValue(null, StatusCodes.BadTypeMismatch.Code, timestamp);
            }

            if (config.LegacyVarType is short legacy && raw != null && raw is not Array)
            {
                try
                {
                    OpcDaDataType legacyType = OpcDaTypes.FromVarType(legacy);
                    raw = legacyType == OpcDaTypes.Date || legacyType == OpcDaTypes.Bstr && raw is DateTime
                        ? raw
                        : Convert.ChangeType(raw, legacyType.ClrType, CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException)
                {
                    return new AssetValue(null, StatusCodes.BadTypeMismatch.Code, timestamp);
                }
            }

            int? timeZone = ContainsDate(raw) ? TimeZoneOf(client, config.ItemId) : null;
            object converted = OpcDaTypes.FromVariant(raw, timeZone);
            if (OpcDaTypes.ExceedsJsonPrecision(converted) && _precisionWarnings.TryAdd(config.ItemId, true))
            {
                Log.Logger.Warning("The OPC DA item {ItemId} holds a 64-bit integer beyond 2^53, which JSON numbers cannot represent exactly.", config.ItemId);
            }

            return new AssetValue(converted, status, timestamp);
        }

        private object WriteCore(OpcDaTagConfig config, object value)
        {
            lock (_lock)
            {
                OpcDaServer client = RequireClient();
                if (config.IsServer || config.PropertyId != null)
                {
                    throw new InvalidOperationException("The server status and item properties are read-only.");
                }

                OpcDaItem item = GetItem(client, config, out int error);
                if (item == null)
                {
                    throw new InvalidOperationException($"The OPC DA item {config.ItemId} could not be added: {new StatusCode(OpcClassicHResults.ToStatusCode(error))} (0x{error:X8}).");
                }

                if (item.AccessRights != OpcDaAccessRights.Ignore && (item.AccessRights & OpcDaAccessRights.Write) == 0)
                {
                    throw new InvalidOperationException($"The OPC DA item {config.ItemId} is not writable.");
                }

                OpcDaDataType type = OpcDaTypes.FromVarType(config.VarType ?? config.LegacyVarType ?? OpcDaTypes.VtEmpty);
                bool isArray = config.IsArray;
                if (type == null && item.CanonicalDataType != null)
                {
                    type = OpcDaTypes.FromClrType(item.CanonicalDataType);
                    isArray = item.CanonicalDataType.IsArray;
                }

                object converted;
                try
                {
                    int? timeZone = type == OpcDaTypes.Date ? TimeZoneOf(client, config.ItemId) : null;
                    converted = OpcDaTypes.ToVariant(value, type, isArray, timeZone);
                }
                catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException)
                {
                    throw new ArgumentException($"The value cannot be written to the OPC DA item {config.ItemId} as {type?.Term}: {ex.Message}", ex);
                }

                if (type == OpcDaTypes.Cy && converted is decimal currency)
                {
                    // a decimal is marshaled as VT_DECIMAL; the wrapper makes it a VT_CY
                    converted = new CurrencyWrapper(currency);
                }

                HRESULT[] results = item.Group.Write(new[] { item }, new[] { converted });
                if (results == null || results.Length == 0 || results[0].Failed)
                {
                    int code = results?.Length > 0 ? (int)results[0] : OpcClassicHResults.InvalidArg;
                    throw new InvalidOperationException($"Writing the OPC DA item {config.ItemId} failed: {new StatusCode(OpcClassicHResults.ToStatusCode(code))} (0x{code:X8}).");
                }

                return null;
            }
        }

        private AssetValue ReadStatus(OpcDaServer client)
        {
            OpcDaServerStatus status = client.GetStatus();
            Dictionary<string, object> members = new(StringComparer.Ordinal);
            OpcClassicServerStatus.AddText(members, "state", OpcClassicServerStatus.StateName((int)status.ServerState));
            OpcClassicServerStatus.AddTime(members, "startTime", status.StartTime.UtcDateTime);
            OpcClassicServerStatus.AddTime(members, "currentTime", status.CurrentTime.UtcDateTime);
            OpcClassicServerStatus.AddTime(members, "lastUpdateTime", status.LastUpdateTime.UtcDateTime);
            members["groupCount"] = unchecked((uint)status.GroupCount);
            members["bandWidth"] = unchecked((uint)status.Bandwidth);
            if (status.Version != null)
            {
                members["version"] = OpcClassicServerStatus.FormatVersion(status.Version.Major, status.Version.Minor, Math.Max(status.Version.Build, 0));
            }

            OpcClassicServerStatus.AddText(members, "vendorInfo", status.VendorInfo);
            return new AssetValue(members, StatusCodes.Good.Code, status.CurrentTime.UtcDateTime);
        }

        private static AssetValue ReadItemProperty(OpcDaServer client, OpcDaTagConfig config, uint propertyId)
        {
            OpcDaBrowserAuto browser = new(client);
            OpcDaItemProperties[] results = browser.GetProperties(new[] { config.ItemId }, new OpcDaPropertiesQuery(true, new[] { (int)propertyId }));
            OpcDaItemProperties result = results?.FirstOrDefault();
            if (result == null)
            {
                return new AssetValue(null, OpcClassicHResults.ToStatusCode(OpcClassicHResults.InvalidPid), DateTime.UtcNow);
            }

            if (result.ErrorId.Failed)
            {
                return new AssetValue(null, OpcClassicHResults.ToStatusCode(result.ErrorId), DateTime.UtcNow);
            }

            OpcDaItemProperty property = result.Properties?.FirstOrDefault(p => p.PropertyId == (int)propertyId);
            if (property == null || property.ErrorId.Failed)
            {
                int error = property == null ? OpcClassicHResults.InvalidPid : property.ErrorId;
                return new AssetValue(null, OpcClassicHResults.ToStatusCode(error), DateTime.UtcNow);
            }

            object value = property.Value;
            if (config.VarType is short varType)
            {
                try
                {
                    value = OpcDaTypes.ToVariant(value, OpcDaTypes.FromVarType(varType), config.IsArray);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidCastException || ex is FormatException || ex is OverflowException)
                {
                    return new AssetValue(null, StatusCodes.BadTypeMismatch.Code, DateTime.UtcNow);
                }
            }
            else if (!IsBindingValue(value))
            {
                return new AssetValue(null, StatusCodes.BadTypeMismatch.Code, DateTime.UtcNow);
            }

            return new AssetValue(OpcDaTypes.FromVariant(value), StatusCodes.Good.Code, DateTime.UtcNow);
        }

        /// <summary>
        /// Returns the item of a configuration, adding it to its group on first use: an inactive group for reads and
        /// writes, or an active group per update rate and deadband for an observed item. Null when the server rejects it.
        /// </summary>
        private OpcDaItem GetItem(OpcDaServer client, OpcDaTagConfig config, out int error)
        {
            error = 0;
            string groupName = config.Observe ? ObserveGroupPrefix + config.GroupKey : ReadGroupName;
            string key = string.Join('\n', groupName, config.ItemId, config.AccessPath, config.RequestedVarType.ToString(CultureInfo.InvariantCulture));
            if (_items.TryGetValue(key, out OpcDaItem existing))
            {
                return existing;
            }

            OpcDaGroup group = GetGroup(client, groupName, config);
            OpcDaItemDefinition definition = new()
            {
                ItemId = config.ItemId,
                AccessPath = config.AccessPath ?? string.Empty,
                RequestedDataType = RequestedType(config),
                IsActive = config.Observe
            };

            OpcDaItemResult result = group.AddItems(new[] { definition })?.FirstOrDefault();
            if (result == null || result.Error.Failed || result.Item == null)
            {
                error = result == null ? OpcClassicHResults.InvalidArg : result.Error;
                return null;
            }

            _items[key] = result.Item;
            return result.Item;
        }

        private OpcDaGroup GetGroup(OpcDaServer client, string name, OpcDaTagConfig config)
        {
            if (_groups.TryGetValue(name, out OpcDaGroup group))
            {
                return group;
            }

            OpcDaGroupState state = config.Observe
                ? new OpcDaGroupState { IsActive = true, UpdateRate = TimeSpan.FromMilliseconds(config.UpdateRate), PercentDeadband = config.Deadband }
                : new OpcDaGroupState { IsActive = false, UpdateRate = TimeSpan.FromSeconds(1), PercentDeadband = 0 };

            group = client.AddGroup(name, state);
            if (config.Observe)
            {
                group.ValuesChanged += OnValuesChanged;
                group.IsSubscribed = true;
                if (group.UpdateRate.TotalMilliseconds != config.UpdateRate)
                {
                    Log.Logger.Information("The OPC DA server revised the update rate {Requested} ms to {Revised} ms.", config.UpdateRate, group.UpdateRate.TotalMilliseconds);
                }
            }

            _groups[name] = group;
            return group;
        }

        private static Type RequestedType(OpcDaTagConfig config)
        {
            OpcDaDataType type = config.VarType is short varType ? OpcDaTypes.FromVarType(varType) : null;
            if (type == null)
            {
                return null;
            }

            return config.IsArray ? type.ClrType.MakeArrayType() : type.ClrType;
        }

        /// <summary>
        /// The time zone of the VT_DATE values of an item, as the offset from UTC in minutes. Item property 108 holds the
        /// bias in minutes (UTC = local time + bias), as the Win32 time zone information; without it the values are UTC.
        /// </summary>
        private int? TimeZoneOf(OpcDaServer client, string itemId)
        {
            if (_timeZones.TryGetValue(itemId, out int? cached))
            {
                return cached;
            }

            int? offset = null;
            try
            {
                OpcDaItemProperties properties = new OpcDaBrowserAuto(client)
                    .GetProperties(new[] { itemId }, new OpcDaPropertiesQuery(true, new[] { TimeZoneProperty }))?.FirstOrDefault();
                OpcDaItemProperty timeZone = properties?.Properties?.FirstOrDefault(p => p.PropertyId == TimeZoneProperty && !p.ErrorId.Failed);
                if (timeZone?.Value != null)
                {
                    offset = -Convert.ToInt32(timeZone.Value, CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidCastException || ex is FormatException || ex is OverflowException)
            {
                Log.Logger.Debug(ex, "The time zone of the OPC DA item {ItemId} could not be read; its dates are UTC.", itemId);
            }

            _timeZones[itemId] = offset;
            return offset;
        }

        private static bool ContainsDate(object value) => value switch
        {
            DateTime => true,
            DateTime[] => true,
            object[] elements => elements.Any(ContainsDate),
            _ => false
        };

        /// <summary>True when a value COM interop returned is of a data type of the binding, or an array of these.</summary>
        private static bool IsBindingValue(object value) => value switch
        {
            null => true,
            object[] elements => elements.All(element => element is not Array && IsBindingValue(element)),
            Array array => array.Rank == 1 && OpcDaTypes.FromClrType(array.GetType()) != null,
            _ => OpcDaTypes.FromClrType(value.GetType()) != null
        };

        private void OnValuesChanged(object sender, OpcDaItemValuesChangedEventArgs e)
        {
            foreach (OpcDaItemValue value in e?.Values ?? [])
            {
                if (value?.Item != null)
                {
                    _notifications[value.Item] = value;
                }
            }
        }

        private void OnShutdown(object sender, OpcShutdownEventArgs e)
        {
            // the server asks its clients to release all references; the host ends the observations and reconnects later
            _shutdownReason = string.IsNullOrEmpty(e?.Reason) ? "no reason given" : e.Reason;
            Log.Logger.Warning("The OPC DA server {ServerId} is shutting down: {Reason}", _server.ServerId, _shutdownReason);
            _ = Task.Run(() =>
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_client, sender))
                    {
                        DisconnectCore();
                    }
                }
            });
        }

        private OpcDaServer RequireClient()
        {
            OpcDaServer client = _client;
            if (client != null && client.IsConnected)
            {
                return client;
            }

            string reason = _shutdownReason;
            throw new InvalidOperationException(reason != null
                ? $"The OPC DA server {_server.ServerId} shut down: {reason}"
                : $"The OPC DA server {_server.ServerId} is not connected.");
        }

        private void DisconnectCore()
        {
            OpcDaServer client = _client;
            _client = null;
            if (client == null)
            {
                return;
            }

            client.Shutdown -= OnShutdown;
            foreach (OpcDaGroup group in _groups.Values)
            {
                try
                {
                    group.ValuesChanged -= OnValuesChanged;
                    client.RemoveGroup(group);
                }
                catch (Exception ex)
                {
                    // a reconnect often begins after COM has already lost the server
                    Log.Logger.Debug(ex, "Removing an OPC DA group during disconnect failed.");
                }
            }

            _groups.Clear();
            _items.Clear();
            _timeZones.Clear();
            _notifications.Clear();

            try
            {
                client.Disconnect();
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Disconnecting from the OPC DA server failed.");
            }
            finally
            {
                client.Dispose();
            }

            Log.Logger.Information("Disconnected from OPC DA server {ServerId}", _server.ServerId);
        }
    }
}
