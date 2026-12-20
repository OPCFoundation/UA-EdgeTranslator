namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Buffers.Binary;
    using System.Collections;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Reflection;
    using System.Text;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Xml;
    using Viscon.Communication.Ads;
    using Viscon.Communication.Ads.CommandResponse;
    using Viscon.Communication.Ads.Commands;
    using Viscon.Communication.Ads.Common;
    using AdsDataType = Opc.Ua.Edge.Translator.Models.AdsDataType;

    /*
    Authorize this Beckhoff ADS client for accessing the Beckhoff PLC by adding an AMS route.
    -----------------------------------------------------------------------------------------

    TwinCAT Engineering: Go to the tree item SYSTEM/Routes and add a static route.
    TwinCAT Systray: Open the context menu by right clicking the TwinCAT systray icon. (not available on Windows CE devices)
    TC2: Go to Properties/AMS Router/Remote Computers and restart TwinCAT
    TC3: Go to Router/Edit routes.
    TcAmsRemoteMgr: Windows CE devices can be configured locally (TC2 requires a TwinCAT restart). Tool location: /Hard Disk/System/TcAmsRemoteMgr.exe
    IPC Diagnose: Beckhoff IPC’s provide a web interface for diagnose and configuration.
    Further information: http://infosys.beckhoff.de/content/1033/devicemanager/index.html?id=286

    Sample AMS route:
      Name:           UA-EdgeTranslator
      AMS Net Id:     192.168.0.1.1.1 # NetId of UA-EdgeTranslator, derived from its IP address
      Address:        192.168.0.1     # IP address of UA-EdgeTranslator
      Transport Type: TCP/IP
      Remote Route:   None / Server
      Unidirectional: false
      Secure ADS:     false
    */

    /// <summary>
    /// An ADS device served by the W3C WoT ADS binding: reads and writes variables by symbol
    /// name or by index group and offset, decodes the 22 elementary ADS types, applies
    /// <c>adsv:scale</c> and <c>adsv:offset</c>, and observes with device notifications when a
    /// form names the AddDeviceNotification service.
    /// </summary>
    /// <remarks>
    /// Variables are polled with ReadByHandle by default: each symbol gets one handle, which is kept until the
    /// asset disconnects, and many variables are read or written with one ADS sum command. Device notifications
    /// move the polling into the real-time context of the PLC, so they are used only where a form asks for them,
    /// at most <see cref="MaxDeviceNotifications"/> per device; further forms are polled. When the PLC program is
    /// downloaded again, the symbol version changes, and the asset registers its notifications and handles anew.
    /// </remarks>
    public partial class BeckhoffAsset : IBatchAsset
    {
        /// <summary>The environment variable that configures the source AMS Net ID of this translator.</summary>
        public const string SourceNetIdVariable = "ADS_SOURCE_AMS_NET_ID";

        /// <summary>The UDP port on which TwinCAT answers broadcast searches with its AMS Net ID.</summary>
        public const int DefaultDiscoveryPort = 48899;

        private const uint DiscoveryMagic = 0x71146603;

        private const uint DiscoveryService = 1;

        private const uint DiscoveryResponse = 0x80000000;

        private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(10);

        private static readonly TimeSpan s_cleanupTimeout = TimeSpan.FromSeconds(2);

        private static readonly Type s_amsSocketType = typeof(AdsClient).Assembly.GetType("Viscon.Communication.Ads.AmsSocket");

        private static readonly Type s_readCommandType = typeof(AdsClient).Assembly.GetType("Viscon.Communication.Ads.Commands.AdsReadCommand");

        private static readonly Encoding s_windows1252;

        private static readonly Regex s_duration = new(
            @"^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)(?:\.(\d{1,9}))?S)?)?$",
            RegexOptions.CultureInvariant);

        private static readonly Regex s_timeOfDay = new(
            @"^(\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,3}))?)?$",
            RegexOptions.CultureInvariant);

        private static readonly string[] s_dateTimeFormats =
        [
            "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd'T'HH:mm",
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd"
        ];

        private readonly ConcurrentDictionary<string, ParsedTag> _parsedTags = new();

        private readonly ConcurrentDictionary<string, byte[]> _lastValues = new();

        private readonly ConcurrentDictionary<string, NotificationState> _notifications = new();

        private readonly ConcurrentDictionary<uint, NotificationState> _notificationsByHandle = new();

        private readonly SemaphoreSlim _notificationLock = new(1, 1);

        private readonly ConcurrentDictionary<string, bool> _polledNotifications = new();

        private int _symbolVersion = -1;

        private long _nextSymbolVersionCheck;

        private volatile bool _symbolVersionUnsupported;

        private AdsClient _adsClient = null;

        private AdsEndpoint _endpoint = null;

        private string _remoteEndpoint = string.Empty;

        public bool IsConnected { get; private set; } = false;

        /// <summary>
        /// The most device notifications the asset adds on the device. TwinCAT allows about 500 per connection,
        /// and each one loads the real-time context of the PLC; forms beyond the limit are polled.
        /// </summary>
        public int MaxDeviceNotifications { get; set; } = 500;

        /// <summary>How often reads of notified forms check whether the PLC program was downloaded again.</summary>
        public TimeSpan SymbolVersionCheckInterval { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>The UDP port the asset asks for the AMS Net ID of a device whose endpoint names none.</summary>
        public int DiscoveryPort { get; set; } = DefaultDiscoveryPort;

        /// <summary>How long the asset waits for a device to tell its AMS Net ID.</summary>
        public TimeSpan DiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>Why the last connect failed, or null when it succeeded.</summary>
        public string LastConnectError { get; private set; }

        /// <summary>The device name and TwinCAT version the device reported on the last successful connect.</summary>
        public AdsDeviceInfo DeviceInfo { get; private set; }

        static BeckhoffAsset()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            s_windows1252 = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
        }

        public BeckhoffAsset()
        {
        }

        /// <summary>
        /// Uses an already connected ADS client, for example one created over a custom <see cref="IAmsSocket"/>.
        /// </summary>
        public BeckhoffAsset(AdsClient adsClient)
        {
            _adsClient = adsClient ?? throw new ArgumentNullException(nameof(adsClient));
            Attach(adsClient);
            IsConnected = true;
        }

        /// <summary>The endpoint the asset connects to, or null before the first connect.</summary>
        public AdsEndpoint Endpoint => _endpoint;

        public string GetRemoteEndpoint()
        {
            return _remoteEndpoint;
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            AdsEndpoint endpoint;
            try
            {
                endpoint = ResolveEndpoint(ipAddress, port);
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Beckhoff ADS endpoint {Endpoint}: {Message}", ipAddress, ex.Message);
                IsConnected = false;
                return Task.CompletedTask;
            }

            return ConnectAsync(endpoint, cancellationToken);
        }

        /// <summary>
        /// Connects to an ADS endpoint. Errors are logged and leave <see cref="IsConnected"/> false,
        /// so that the server retries the connection.
        /// </summary>
        public async Task ConnectAsync(AdsEndpoint endpoint, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(endpoint);

            await DisconnectAsync(cancellationToken).ConfigureAwait(false);

            _endpoint = endpoint;
            _remoteEndpoint = endpoint.ToBaseUri();
            LastConnectError = null;

            AdsClient client = null;
            string sourceNetId = null;
            bool tcpConnected = false;
            try
            {
                if (endpoint.TargetNetIdAssumed)
                {
                    // the AMS Net ID of a TwinCAT device need not follow its IP address, so ask the device
                    string discovered = await DiscoverNetIdAsync(endpoint.Host, DiscoveryPort, DiscoveryTimeout, cancellationToken).ConfigureAwait(false);
                    if (discovered != null)
                    {
                        if (discovered != endpoint.TargetNetId)
                        {
                            Log.Logger.Information("Beckhoff ADS device {Host} has the AMS Net ID {NetId}, not {Assumed}.", endpoint.Host, discovered, endpoint.TargetNetId);
                        }

                        endpoint = endpoint.WithTargetNetId(discovered);
                        _endpoint = endpoint;
                        _remoteEndpoint = endpoint.ToBaseUri();
                    }
                }

                sourceNetId = ResolveSourceNetId(endpoint);
                IAmsSocket socket = CreateSocket(endpoint);
                client = (socket != null)
                    ? new AdsClient(sourceNetId, socket, endpoint.TargetNetId, (ushort)endpoint.AmsPort)
                    : new AdsClient(sourceNetId, endpoint.Host, endpoint.TargetNetId, (ushort)endpoint.AmsPort);
                Attach(client);

                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(s_connectTimeout);
                await client.Ams.ConnectAsync(timeout.Token).ConfigureAwait(false);
                tcpConnected = true;
                AdsDeviceInfo info = await client.ReadDeviceInfoAsync(timeout.Token).ConfigureAwait(false);
                DeviceInfo = info;

                _adsClient = client;
                client = null;
                IsConnected = true;
                Log.Logger.Information("Connected to Beckhoff TwinCAT ADS device {Endpoint} from AMS Net ID {Source}: {Info}", _remoteEndpoint, sourceNetId, info);
            }
            catch (Exception ex)
            {
                // the ADS library closes its socket when the device closes the connection; a request sent just before
                // that is never answered, so a timeout on a closed socket is a closed connection, too
                bool closedByDevice = tcpConnected
                    && !cancellationToken.IsCancellationRequested
                    && ex is not AdsException
                    && (ex is not OperationCanceledException || !IsSocketConnected(client));
                LastConnectError = DescribeConnectError(endpoint, sourceNetId, tcpConnected, closedByDevice, ex);
                Log.Logger.Error("Connecting to Beckhoff ADS device {Endpoint} failed: {Message}", _remoteEndpoint, LastConnectError);
                IsConnected = false;
            }
            finally
            {
                DisposeClient(client);
            }
        }

        /// <summary>
        /// Asks a TwinCAT device for its AMS Net ID with the UDP search of the TwinCAT router, which also answers
        /// devices without an AMS route to this translator. Returns null when the device does not answer in time.
        /// </summary>
        public static async Task<string> DiscoverNetIdAsync(string host, int port = DefaultDiscoveryPort, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(host);

            using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(timeout ?? TimeSpan.FromSeconds(2));
            try
            {
                if (!IPAddress.TryParse(host, out IPAddress address))
                {
                    address = (await Dns.GetHostAddressesAsync(host, wait.Token).ConfigureAwait(false))
                        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (address == null)
                    {
                        return null;
                    }
                }

                using UdpClient udp = new(AddressFamily.InterNetwork);
                udp.Connect(address, port);
                await udp.SendAsync(CreateDiscoveryRequest(), wait.Token).ConfigureAwait(false);
                while (true)
                {
                    UdpReceiveResult result = await udp.ReceiveAsync(wait.Token).ConfigureAwait(false);
                    string netId = ParseDiscoveryResponse(result.Buffer);
                    if (netId != null)
                    {
                        return netId;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Debug("Beckhoff ADS device {Host} did not tell its AMS Net ID on UDP port {Port}.", host, port);
                return null;
            }
            catch (SocketException ex)
            {
                Log.Logger.Debug("Asking Beckhoff ADS device {Host} for its AMS Net ID failed: {Message}", host, ex.Message);
                return null;
            }
        }

        /// <summary>The UDP search request of the TwinCAT router for the AMS Net ID of a device.</summary>
        internal static byte[] CreateDiscoveryRequest()
        {
            byte[] request = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(0), DiscoveryMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), DiscoveryService);
            request.AsSpan(12, 6).Fill(1);
            BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(18), 10000);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(20), 0);
            return request;
        }

        /// <summary>The AMS Net ID in a response to <see cref="CreateDiscoveryRequest"/>, or null when it is none.</summary>
        internal static string ParseDiscoveryResponse(byte[] response)
        {
            if ((response == null)
                || (response.Length < 20)
                || (BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(0)) != DiscoveryMagic)
                || (BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(8)) != (DiscoveryResponse | DiscoveryService)))
            {
                return null;
            }

            return string.Join('.', response.Skip(12).Take(6).Select(b => b.ToString(CultureInfo.InvariantCulture)));
        }

        private static string DescribeConnectError(AdsEndpoint endpoint, string sourceNetId, bool tcpConnected, bool closedByDevice, Exception ex)
        {
            string message = (ex is OperationCanceledException) ? "the device did not answer in time" : ex.Message;
            if (sourceNetId == null)
            {
                return message;
            }

            string tcpPort = endpoint.TcpPort.ToString(CultureInfo.InvariantCulture);
            if (!tcpConnected)
            {
                return $"{message}. Nothing accepted a connection on the AMS/TCP port {tcpPort} of {endpoint.Host}; "
                    + "check that this is the address of the network adapter the TwinCAT router of the PLC listens on.";
            }

            if (closedByDevice)
            {
                string host = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase)
                    ? "the IP address of the computer that hosts this translator's container (the PLC sees the connection come from there, not from the container's own address)"
                    : "the IP address of this translator";
                return $"The PLC accepted the connection on the AMS/TCP port {tcpPort} of {endpoint.Host} and closed it before answering, "
                    + "which TwinCAT does when it has no AMS route for the IP address the connection comes from. "
                    + $"Add a route on the PLC with the AMS Net ID {sourceNetId} and {host}, "
                    + $"or set {SourceNetIdVariable} to the AMS Net ID of an existing route to that address.";
            }

            return $"{message}. The translator connected from the AMS Net ID {sourceNetId} to the AMS Net ID {endpoint.TargetNetId}, AMS port {endpoint.AmsPort}. "
                + $"Check that the PLC has an AMS route to {sourceNetId} (or set {SourceNetIdVariable} to an AMS Net ID it has a route to), "
                + $"and that {endpoint.TargetNetId} is the AMS Net ID of the PLC; give it in the endpoint, as in {endpoint.ToBaseUri()}, if it differs.";
        }

        private static bool IsSocketConnected(AdsClient client)
        {
            try
            {
                return client?.Ams?.AmsSocket?.Connected == true;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                return false;
            }
        }

        private static void DisposeClient(AdsClient client)
        {
            try
            {
                client?.Dispose();
            }
            catch (Exception ex)
            {
                // closing a socket whose receive loop failed rethrows the failure, which must not hide the original error
                Log.Logger.Debug("Closing the Beckhoff ADS connection failed: {Message}", ex.Message);
            }
        }

        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            AdsClient client = _adsClient;
            _adsClient = null;
            IsConnected = false;

            List<NotificationState> notifications = [.. _notifications.Values];
            _notifications.Clear();
            _notificationsByHandle.Clear();
            _polledNotifications.Clear();
            _lastValues.Clear();
            List<uint> handles = TakeHandles();
            _symbolVersion = -1;
            _nextSymbolVersionCheck = 0;
            _symbolVersionUnsupported = false;

            if (client == null)
            {
                _sumCommandsUnsupported = false;
                return;
            }

            try
            {
                if (client.Ams.AmsSocket.Connected)
                {
                    // the device keeps notifications and handles of a closed connection, so delete them first
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(s_cleanupTimeout);
                    foreach (NotificationState notification in notifications)
                    {
                        try
                        {
                            await client.DeleteNotificationAsync(notification.Handle, timeout.Token).ConfigureAwait(false);
                        }
                        catch (AdsException ex)
                        {
                            Log.Logger.Warning("Deleting Beckhoff ADS notification {Handle} failed: {Message}", notification.Handle, ex.Message);
                        }
                    }

                    // release the symbol handles (SYM_RELEASEHND) so they do not pile up in the TwinCAT runtime
                    await ReleaseHandlesAsync(client, handles, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("Releasing Beckhoff ADS notifications and symbol handles failed: " + ex.Message);
            }
            finally
            {
                _sumCommandsUnsupported = false;
                client.OnNotification -= OnNotification;
                client.ClearSymhandleDictionary();
                DisposeClient(client);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Uploads the PLC's symbol table (ADSIGRP_SYM_UPLOADINFO2 and ADSIGRP_SYM_UPLOAD), which lists the name,
        /// TwinCAT type and size of every variable the PLC program publishes.
        /// </summary>
        public async Task<IReadOnlyList<AdsSymbol>> GetSymbolsAsync(CancellationToken cancellationToken = default)
        {
            AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");
            return await client.GetSymbolsAsync(cancellationToken).ConfigureAwait(false);
        }

        private const uint DataTypeUpload = 0xF00E;

        private const uint SymbolUploadInfo2 = 0xF00F;

        /// <summary>
        /// Uploads the PLC's data type table (ADSIGRP_SYM_UPLOADINFO2 and ADSIGRP_SYM_DT_UPLOAD), which describes the
        /// structures, function blocks, aliases and enumerations the symbols use, with the offset of every member.
        /// </summary>
        public async Task<IReadOnlyList<AdsDataTypeInfo>> GetDataTypesAsync(CancellationToken cancellationToken = default)
        {
            AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");

            // symbol count, symbol table length, data type count, data type table length, extended entries
            byte[] info = await ReadByIndexAsync(client, SymbolUploadInfo2, 0, 24, cancellationToken).ConfigureAwait(false);
            if ((info == null) || (info.Length < 16))
            {
                throw new InvalidDataException("The PLC answered the symbol upload info with too few bytes.");
            }

            uint tableLength = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(12, 4));
            if (tableLength == 0)
            {
                return [];
            }

            byte[] table = await ReadByIndexAsync(client, DataTypeUpload, 0, tableLength, cancellationToken).ConfigureAwait(false);
            return ParseDataTypeTable(table);
        }

        /// <summary>
        /// Parses the data type table of a PLC: a sequence of AdsDatatypeEntry records, each a 42-byte header (entry
        /// length, version, hash values, size, offset, data type, flags, then the lengths of name, type and comment and
        /// the numbers of array dimensions and members), the zero-terminated name, type and comment, the array
        /// dimensions and the member entries, which have the same layout.
        /// </summary>
        internal static List<AdsDataTypeInfo> ParseDataTypeTable(byte[] table)
        {
            List<AdsDataTypeInfo> dataTypes = [];
            int position = 0;
            while ((table != null) && (position + 4 <= table.Length))
            {
                uint entryLength = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(position, 4));
                if ((entryLength < DataTypeHeaderLength) || (entryLength > table.Length - position))
                {
                    break;
                }

                dataTypes.Add(ParseDataTypeEntry(table.AsSpan(position, (int)entryLength), 0));
                position += (int)entryLength;
            }

            return dataTypes;
        }

        private const int DataTypeHeaderLength = 42;

        private static AdsDataTypeInfo ParseDataTypeEntry(ReadOnlySpan<byte> entry, int depth)
        {
            if ((entry.Length < DataTypeHeaderLength) || (depth > AdsStructureDefinition.MaxDepth))
            {
                throw new InvalidDataException("The data type table of the PLC is malformed.");
            }

            AdsDataTypeInfo info = new()
            {
                Size = BinaryPrimitives.ReadUInt32LittleEndian(entry[16..]),
                Offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[20..]),
                Flags = BinaryPrimitives.ReadUInt32LittleEndian(entry[28..])
            };

            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(entry[32..]);
            int typeLength = BinaryPrimitives.ReadUInt16LittleEndian(entry[34..]);
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(entry[36..]);
            int arrayDimensions = BinaryPrimitives.ReadUInt16LittleEndian(entry[38..]);
            int subItems = BinaryPrimitives.ReadUInt16LittleEndian(entry[40..]);

            int position = DataTypeHeaderLength;
            info.Name = ReadTableString(entry, ref position, nameLength);
            info.TypeName = ReadTableString(entry, ref position, typeLength);
            info.Comment = ReadTableString(entry, ref position, commentLength);
            info.IsPointer = (info.TypeName?.StartsWith("POINTER TO ", StringComparison.OrdinalIgnoreCase) == true)
                || (info.Name?.StartsWith("POINTER TO ", StringComparison.OrdinalIgnoreCase) == true);

            for (int i = 0; i < arrayDimensions; i++)
            {
                if (position + 8 > entry.Length)
                {
                    throw new InvalidDataException($"The data type {info.Name} in the data type table of the PLC is malformed.");
                }

                info.ArrayDimensions.Add(new AdsArrayDimension(
                    BinaryPrimitives.ReadInt32LittleEndian(entry[position..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(entry[(position + 4)..])));
                position += 8;
            }

            for (int i = 0; i < subItems; i++)
            {
                if (position + 4 > entry.Length)
                {
                    throw new InvalidDataException($"The data type {info.Name} in the data type table of the PLC is malformed.");
                }

                uint length = BinaryPrimitives.ReadUInt32LittleEndian(entry[position..]);
                if ((length < DataTypeHeaderLength) || (length > entry.Length - position))
                {
                    throw new InvalidDataException($"A member of the data type {info.Name} in the data type table of the PLC is malformed.");
                }

                info.SubItems.Add(ParseDataTypeEntry(entry.Slice(position, (int)length), depth + 1));
                position += (int)length;
            }

            return info;
        }

        private static string ReadTableString(ReadOnlySpan<byte> entry, ref int position, int length)
        {
            if (position + length + 1 > entry.Length)
            {
                throw new InvalidDataException("A name in the data type table of the PLC is malformed.");
            }

            string text = s_windows1252.GetString(entry.Slice(position, length));
            position += length + 1;
            return text;
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ParsedTag parsed = ParseTag(tag);
            AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");
            AdsForm form = parsed.Form;

            byte[] bytes;
            if (IsNotified(parsed))
            {
                bytes = await ReadNotifiedAsync(client, parsed, cancellationToken).ConfigureAwait(false);
            }
            else if (TryGetWrittenValue(parsed, out byte[] cached))
            {
                bytes = cached;
            }
            else
            {
                bytes = await ReadPolledAsync(client, parsed, cancellationToken).ConfigureAwait(false);
            }

            return Decode(form, bytes);
        }

        /// <summary>Whether a form is served by a device notification rather than by polling.</summary>
        private bool IsNotified(ParsedTag parsed)
        {
            return parsed.Form.UsesDeviceNotification && !_polledNotifications.ContainsKey(NotificationKey(parsed));
        }

        /// <summary>A write-only form does not read the device while a written value is known.</summary>
        private bool TryGetWrittenValue(ParsedTag parsed, out byte[] bytes)
        {
            AdsForm form = parsed.Form;
            if (!form.HasOp(AdsForm.ReadProperty) && !form.HasOp(AdsForm.ObserveProperty)
                && _lastValues.TryGetValue(parsed.Address.Key, out bytes) && (bytes.Length == form.TotalSize))
            {
                return true;
            }

            bytes = null;
            return false;
        }

        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            ParsedTag parsed = ParseTag(tag);

            // encode first, so that a value the variable cannot hold never reaches the device
            byte[] bytes = Encode(parsed.Form, value);
            AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");

            if (parsed.Form.IsStructure)
            {
                // a structure is written as a whole, so the bytes no field of the value covers (padding, members the
                // definition leaves out and fields the value omits) keep what the device holds
                byte[] current = await ReadBytesAsync(client, parsed, cancellationToken).ConfigureAwait(false);
                bytes = Encode(parsed.Form, value, current);
            }

            await WriteBytesAsync(client, parsed, bytes, cancellationToken).ConfigureAwait(false);
        }

        private async Task WriteBytesAsync(AdsClient client, ParsedTag parsed, byte[] bytes, CancellationToken cancellationToken)
        {
            AdsAddress address = parsed.Address;
            await WithTimeoutAsync(
                parsed.Form,
                async token =>
                {
                    if (address.IsIndexAddress)
                    {
                        await new AdsWriteCommand(address.IndexGroup.Value, address.IndexOffset.Value, bytes).RunAsync(client.Ams, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await WithSymbolHandleAsync(
                            client,
                            address.Symbol,
                            async handle =>
                            {
                                await client.WriteBytesAsync(handle, bytes, token).ConfigureAwait(false);
                                return true;
                            },
                            token).ConfigureAwait(false);
                    }

                    return true;
                },
                cancellationToken).ConfigureAwait(false);

            _lastValues[address.Key] = bytes;
        }

        /// <summary>
        /// Ends the observation of a form that uses device notifications: the notification is deleted
        /// on the device with ADS Delete Device Notification. Other forms are not affected.
        /// </summary>
        public async Task UnobserveAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ParsedTag parsed = ParseTag(tag);
            if (!parsed.Form.UsesDeviceNotification)
            {
                return;
            }

            _polledNotifications.TryRemove(NotificationKey(parsed), out _);
            if (!_notifications.TryRemove(NotificationKey(parsed), out NotificationState notification))
            {
                return;
            }

            _notificationsByHandle.TryRemove(notification.Handle, out _);
            AdsClient client = _adsClient;
            if (client != null)
            {
                await WithTimeoutAsync(
                    parsed.Form,
                    async token =>
                    {
                        await client.DeleteNotificationAsync(notification.Handle, token).ConfigureAwait(false);
                        return true;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(AssetActionResult.FromOutputs(null, null));
        }

        private void Attach(AdsClient client)
        {
            // each request is bounded by the adsv:timeout of its form instead of the client-wide timeout
            client.RequestTimeout = Timeout.InfiniteTimeSpan;
            client.OnNotification += OnNotification;
        }

        private void OnNotification(object sender, AdsNotificationArgs e)
        {
            AdsNotification received = e?.Notification;
            if ((received?.ByteValue == null) || !_notificationsByHandle.TryGetValue(received.NotificationHandle, out NotificationState notification))
            {
                return;
            }

            byte[] value = (byte[])received.ByteValue.Clone();
            if (value.Length == notification.Size)
            {
                notification.Value = value;
                _lastValues[notification.LocationKey] = value;
            }
        }

        private AdsEndpoint ResolveEndpoint(string ipAddress, int port)
        {
            string text = ipAddress?.Trim() ?? string.Empty;
            if (text.StartsWith(AdsEndpoint.Scheme + "://", StringComparison.OrdinalIgnoreCase))
            {
                string problem = AdsEndpoint.TryParse(text, out AdsEndpoint parsed);
                return parsed ?? throw new ArgumentException(problem);
            }

            // the "localAddress:plcAddress" pair of a legacy base, with the AMS port
            string[] addresses = text.Split(':');
            if (addresses.Length == 2)
            {
                string problem = AdsEndpoint.TryParse($"ads://{addresses[0]}:{addresses[1]}:{port.ToString(CultureInfo.InvariantCulture)}", out AdsEndpoint legacy);
                return legacy ?? throw new ArgumentException(problem);
            }

            // a reconnect passes the host of GetRemoteEndpoint, so keep the rest of the endpoint
            if ((_endpoint != null) && string.Equals(_endpoint.Host, text, StringComparison.OrdinalIgnoreCase))
            {
                return _endpoint;
            }

            string uri = $"ads://{text}/";
            if (port > 0)
            {
                if (!IPAddress.TryParse(text, out _))
                {
                    throw new ArgumentException($"The AMS Net ID of {text} must be given, as in ads://{text}/5.24.37.144.1.1:851/.");
                }

                uri = $"ads://{text}/{text}.1.1:{port.ToString(CultureInfo.InvariantCulture)}/";
                string assumedError = AdsEndpoint.TryParse(uri, out AdsEndpoint assumed);
                if (assumed == null)
                {
                    throw new ArgumentException(assumedError);
                }

                assumed.TargetNetIdAssumed = true;
                return assumed;
            }

            string error = AdsEndpoint.TryParse(uri, out AdsEndpoint endpoint);
            return endpoint ?? throw new ArgumentException(error);
        }

        /// <summary>
        /// The source AMS Net ID: the one of a legacy base, else the <c>ADS_SOURCE_AMS_NET_ID</c> environment variable,
        /// else the IPv4 address this host uses to reach the device followed by ".1.1".
        /// </summary>
        private static string ResolveSourceNetId(AdsEndpoint endpoint)
        {
            if (!string.IsNullOrEmpty(endpoint.SourceNetId))
            {
                return endpoint.SourceNetId;
            }

            string configured = Environment.GetEnvironmentVariable(SourceNetIdVariable);
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (!AdsEndpoint.IsNetId(configured))
                {
                    throw new ArgumentException($"{SourceNetIdVariable} must be an AMS Net ID of six octets, such as 192.168.0.1.1.1, not {configured}.");
                }

                return configured.Trim();
            }

            if (!IPAddress.TryParse(endpoint.Host, out IPAddress target))
            {
                target = Dns.GetHostAddresses(endpoint.Host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? throw new ArgumentException($"The host {endpoint.Host} has no IPv4 address.");
            }

            // connecting a UDP socket sends nothing, but selects the local address of the route to the device
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(target, endpoint.TcpPort);
            return ((IPEndPoint)socket.LocalEndPoint).Address.ToString() + ".1.1";
        }

        private static IAmsSocket CreateSocket(AdsEndpoint endpoint)
        {
            try
            {
                // the library connects to a non-default AMS/TCP port only through its internal socket class
                if (s_amsSocketType != null)
                {
                    return (IAmsSocket)Activator.CreateInstance(
                        s_amsSocketType,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        [endpoint.Host, endpoint.TcpPort],
                        CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex) when ((ex is MissingMethodException) || (ex is TargetInvocationException) || (ex is InvalidCastException))
            {
                Log.Logger.Warning("Creating the ADS socket failed: {Message}", ex.Message);
            }

            if (endpoint.TcpPort != AdsEndpoint.DefaultTcpPort)
            {
                throw new NotSupportedException($"The ADS library cannot connect to the AMS/TCP port {endpoint.TcpPort}.");
            }

            return null;
        }

        private ParsedTag ParseTag(AssetTag tag)
        {
            ArgumentNullException.ThrowIfNull(tag);
            string key = (tag.Address ?? string.Empty) + "\n" + (tag.Type ?? string.Empty);
            if (_parsedTags.TryGetValue(key, out ParsedTag parsed))
            {
                return parsed;
            }

            AdsForm form;
            string address = tag.Address?.Trim() ?? string.Empty;
            try
            {
                form = address.StartsWith('{') ? JsonConvert.DeserializeObject<AdsForm>(address) : LegacyForm(address, tag.Type);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Beckhoff tag {tag.Name}: the form is not valid JSON: {ex.Message}", ex);
            }

            string problem = form.Validate();
            if (problem == null)
            {
                problem = form.TryResolveAddress(out AdsAddress resolved);
                parsed = new ParsedTag(form, resolved);
            }

            if (problem != null)
            {
                throw new ArgumentException($"Beckhoff tag {tag.Name} ({address}): {problem}");
            }

            _parsedTags[key] = parsed;
            return parsed;
        }

        /// <summary>
        /// The form of a tag created before the binding: its address is the "symbol?bytes" href and its type
        /// the XSD type name of the form (Float, Boolean, Integer or String) or an ADS type.
        /// </summary>
        private static AdsForm LegacyForm(string href, string type)
        {
            JObject form = new()
            {
                ["href"] = href,
                ["op"] = new JArray(AdsForm.ReadProperty, AdsForm.WriteProperty)
            };

            if (AdsDataTypes.TryParse(type, out AdsDataType adsType))
            {
                form["adsv:type"] = AdsDataTypes.ToTerm(adsType);
                form["contentType"] = AdsForm.OctetStream;
            }
            else
            {
                form["type"] = type switch
                {
                    "Float" => "xsd:float",
                    "Double" => "xsd:double",
                    "Boolean" => "xsd:boolean",
                    "Integer" => "xsd:integer",
                    "String" => "xsd:string",
                    _ => throw new ArgumentException($"Type {type} not supported by Beckhoff.")
                };
            }

            return form.ToObject<AdsForm>();
        }

        private static Task<T> WithTimeoutAsync<T>(AdsForm form, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        {
            return WithTimeoutAsync(form.EffectiveTimeout, operation, cancellationToken);
        }

        private static async Task<T> WithTimeoutAsync<T>(long milliseconds, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(milliseconds));
            try
            {
                return await operation(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The Beckhoff ADS device did not respond within {milliseconds} ms.");
            }
        }

        private Task<byte[]> ReadBytesAsync(AdsClient client, ParsedTag parsed, CancellationToken cancellationToken)
        {
            AdsForm form = parsed.Form;
            AdsAddress address = parsed.Address;
            uint length = (uint)form.TotalSize;

            return WithTimeoutAsync(
                form,
                async token =>
                {
                    byte[] bytes = address.IsIndexAddress
                        ? await ReadByIndexAsync(client, address.IndexGroup.Value, address.IndexOffset.Value, length, token).ConfigureAwait(false)
                        : await WithSymbolHandleAsync(client, address.Symbol, handle => client.ReadBytesAsync(handle, length, token), token).ConfigureAwait(false);

                    if ((bytes == null) || (bytes.Length != length))
                    {
                        throw new InvalidDataException($"The Beckhoff ADS device returned {bytes?.Length ?? 0} bytes for {address}, but {form.TypeLabel} needs {length}.");
                    }

                    return bytes;
                },
                cancellationToken);
        }

        private static async Task<byte[]> ReadByIndexAsync(AdsClient client, uint indexGroup, uint indexOffset, uint length, CancellationToken cancellationToken)
        {
            // the library has no public read by index group and offset, so its internal Read command is used
            if (s_readCommandType == null)
            {
                throw new NotSupportedException("The ADS library has no Read command.");
            }

            AdsCommand<AdsReadCommandResponse> command = (AdsCommand<AdsReadCommandResponse>)Activator.CreateInstance(
                s_readCommandType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [indexGroup, indexOffset, length],
                CultureInfo.InvariantCulture);

            AdsReadCommandResponse response = await command.RunAsync(client.Ams, cancellationToken).ConfigureAwait(false);
            return response.Data;
        }

        /// <summary>
        /// The value of a form observed with device notifications: the first read adds the notification
        /// on the device, later reads return the value of the latest notification. When the device has no
        /// notification left for the form, the form is polled instead.
        /// </summary>
        private async Task<byte[]> ReadNotifiedAsync(AdsClient client, ParsedTag parsed, CancellationToken cancellationToken)
        {
            // a silent device sends no notifications, so this check also notices a lost connection
            await CheckSymbolVersionAsync(client, parsed.Form, cancellationToken).ConfigureAwait(false);

            string key = NotificationKey(parsed);
            if (_notifications.TryGetValue(key, out NotificationState notification) && (notification.Value != null))
            {
                return notification.Value;
            }

            await _notificationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_notifications.TryGetValue(key, out notification) && !_polledNotifications.ContainsKey(key))
                {
                    if (_notifications.Count >= MaxDeviceNotifications)
                    {
                        PollInstead(key, parsed, $"the asset already uses {MaxDeviceNotifications} device notifications");
                    }
                    else
                    {
                        try
                        {
                            notification = await AddNotificationAsync(client, parsed, cancellationToken).ConfigureAwait(false);
                            _notificationsByHandle[notification.Handle] = notification;
                            _notifications[key] = notification;
                        }
                        catch (AdsException ex) when (ex.ErrorCode == AdsError.NoMoreNotificationHandles)
                        {
                            PollInstead(key, parsed, "the device has no notification handles left");
                        }
                    }
                }
            }
            finally
            {
                _notificationLock.Release();
            }

            if (notification == null)
            {
                return await ReadPolledAsync(client, parsed, cancellationToken).ConfigureAwait(false);
            }

            byte[] value = notification.Value;
            if (value == null)
            {
                // notifications that arrive before the handle is known are lost, so read the value once
                value = await ReadBytesAsync(client, parsed, cancellationToken).ConfigureAwait(false);
                Interlocked.CompareExchange(ref notification.Value, value, null);
            }

            return notification.Value ?? value;
        }

        private void PollInstead(string key, ParsedTag parsed, string reason)
        {
            if (_polledNotifications.TryAdd(key, true))
            {
                Log.Logger.Warning("Beckhoff ADS device {Endpoint}: {Address} is polled instead of observed with a device notification, because {Reason}.", _remoteEndpoint, parsed.Address, reason);
            }
        }

        /// <summary>
        /// Reads the symbol version of the PLC (ADSIGRP_SYM_VERSION), at most once per <see cref="SymbolVersionCheckInterval"/>.
        /// It changes when the PLC program is downloaded again; the notifications and symbol handles of the old program
        /// are then deleted, and each form registers anew on its next read.
        /// </summary>
        private async Task CheckSymbolVersionAsync(AdsClient client, AdsForm form, CancellationToken cancellationToken)
        {
            if (_symbolVersionUnsupported)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            long due = Interlocked.Read(ref _nextSymbolVersionCheck);
            long next = now + (long)(SymbolVersionCheckInterval.TotalSeconds * Stopwatch.Frequency);
            if ((now < due) || (Interlocked.CompareExchange(ref _nextSymbolVersionCheck, next, due) != due))
            {
                return;
            }

            byte[] bytes;
            try
            {
                bytes = await WithTimeoutAsync(form, token => ReadByIndexAsync(client, SymbolVersion, 0, 1, token), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NotSupportedException || ((ex is AdsException ads) && (ads.ErrorCode is AdsError.ServiceNotSupported or AdsError.InvalidIndexGroup or AdsError.InvalidIndexOffset)))
            {
                _symbolVersionUnsupported = true;
                Log.Logger.Information("The Beckhoff ADS device {Endpoint} has no symbol version ({Message}); device notifications are not renewed after a program download.", _remoteEndpoint, ex.Message);
                return;
            }

            if ((bytes == null) || (bytes.Length < 1))
            {
                return;
            }

            int previous = Interlocked.Exchange(ref _symbolVersion, bytes[0]);
            if ((previous >= 0) && (previous != bytes[0]))
            {
                Log.Logger.Information("The PLC program of the Beckhoff ADS device {Endpoint} changed; its device notifications and symbol handles are registered anew.", _remoteEndpoint);
                await ResetSymbolsAsync(client, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task ResetSymbolsAsync(AdsClient client, CancellationToken cancellationToken)
        {
            await _notificationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                List<NotificationState> notifications = [.. _notifications.Values];
                _notifications.Clear();
                _notificationsByHandle.Clear();
                _polledNotifications.Clear();
                List<uint> handles = TakeHandles();

                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(s_cleanupTimeout);
                try
                {
                    foreach (NotificationState notification in notifications)
                    {
                        try
                        {
                            await client.DeleteNotificationAsync(notification.Handle, timeout.Token).ConfigureAwait(false);
                        }
                        catch (AdsException)
                        {
                            // the notification ended with the old program
                        }
                    }

                    await ReleaseHandlesAsync(client, handles, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // the next read notices when the device is gone
                }
            }
            finally
            {
                _notificationLock.Release();
            }
        }

        private async Task<NotificationState> AddNotificationAsync(AdsClient client, ParsedTag parsed, CancellationToken cancellationToken)
        {
            AdsForm form = parsed.Form;
            AdsAddress address = parsed.Address;
            AdsTransmissionMode mode = (form.TransmissionMode == AdsTransmissionModes.Cyclic) ? AdsTransmissionMode.Cyclic : AdsTransmissionMode.OnChange;
            uint size = (uint)form.TotalSize;

            return await WithTimeoutAsync(
                form,
                token => address.IsIndexAddress
                    ? AddAsync(address.IndexGroup.Value, address.IndexOffset.Value, token)
                    : WithSymbolHandleAsync(client, address.Symbol, handle => AddAsync(SymbolValueByHandle, handle, token), token),
                cancellationToken).ConfigureAwait(false);

            async Task<NotificationState> AddAsync(uint indexGroup, uint indexOffset, CancellationToken token)
            {
                AdsAddDeviceNotificationCommand command = new(indexGroup, indexOffset, size, mode)
                {
                    // ADS counts both times in 100 ns; the CycleTime setter converts milliseconds itself
                    CycleTime = (uint)(form.CycleTime ?? 0),
                    MaxDelay = (uint)((form.MaxDelay ?? 0) * 10000)
                };

                AdsAddDeviceNotificationCommandResponse response = await command.RunAsync(client.Ams, token).ConfigureAwait(false);
                command.Notification.NotificationHandle = response.NotificationHandle;
                return new NotificationState(response.NotificationHandle, address.Key, (int)size);
            }
        }

        private static string NotificationKey(ParsedTag parsed)
        {
            AdsForm form = parsed.Form;
            return string.Join(
                "|",
                parsed.Address.Key,
                form.TotalSize.ToString(CultureInfo.InvariantCulture),
                form.TransmissionMode ?? AdsTransmissionModes.OnChange,
                (form.CycleTime ?? 0).ToString(CultureInfo.InvariantCulture),
                (form.MaxDelay ?? 0).ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Runs an ADS operation against the handle of a symbol. The asset caches one handle per symbol,
        /// so repeated polls reuse it; the cached handles are released on disconnect.
        /// </summary>
        private async Task<T> WithSymbolHandleAsync<T>(AdsClient client, string symbol, Func<uint, Task<T>> operation, CancellationToken cancellationToken)
        {
            uint handle = await GetHandleAsync(client, symbol, cancellationToken).ConfigureAwait(false);

            try
            {
                return await operation(handle).ConfigureAwait(false);
            }
            catch (AdsException ex) when (IsStaleHandle(ex.ErrorCode))
            {
                // TwinCAT invalidates handles when the PLC program is downloaded again, so get a fresh one and retry once.
                await DropHandlesAsync(client, [(symbol, handle)], cancellationToken).ConfigureAwait(false);
                handle = await GetHandleAsync(client, symbol, cancellationToken).ConfigureAwait(false);
                return await operation(handle).ConfigureAwait(false);
            }
        }

        private static bool IsStaleHandle(AdsError error)
        {
            return error == AdsError.SymbolNotFound
                || error == AdsError.SymbolVersionInvalid
                || error == AdsError.SymbolNotActive;
        }

        /// <summary>Decodes the little-endian device bytes of a form into the application value.</summary>
        internal static object Decode(AdsForm form, byte[] bytes)
        {
            if (form.IsStructure)
            {
                return form.ElementCount.HasValue
                    ? DecodeStructureArray(form.StructureDefinition, (int)form.ElementCount.Value, bytes, 0)
                    : DecodeStructure(form.StructureDefinition, bytes, 0);
            }

            AdsDataType type = form.DataType.Value;
            int size = (int)form.ElementSize;

            if (!form.ElementCount.HasValue)
            {
                return form.ToApplicationValue(DecodeValue(type, bytes, 0, size));
            }

            int count = (int)form.ElementCount.Value;
            if (form.HasValueConversion)
            {
                double[] scaled = new double[count];
                for (int i = 0; i < count; i++)
                {
                    scaled[i] = (double)form.ToApplicationValue(DecodeValue(type, bytes, i * size, size));
                }

                return scaled;
            }

            return DecodeArray(type, size, count, bytes, 0);
        }

        private static Array DecodeArray(AdsDataType type, int size, int count, byte[] bytes, int offset)
        {
            // a byte array would become a ByteString in OPC UA, so BYTE and USINT elements are widened
            Type elementType = (type == AdsDataType.BYTE) || (type == AdsDataType.USINT) ? typeof(ushort) : ClrType(type);
            Array values = Array.CreateInstance(elementType, count);
            for (int i = 0; i < count; i++)
            {
                object value = DecodeValue(type, bytes, offset + (i * size), size);
                values.SetValue((elementType == typeof(ushort)) && (value is byte b) ? (ushort)b : value, i);
            }

            return values;
        }

        /// <summary>Decodes a structure into one member per field; the server encodes such a dictionary with the structure's DataType.</summary>
        private static Dictionary<string, object> DecodeStructure(AdsStructureDefinition definition, byte[] bytes, int offset)
        {
            Dictionary<string, object> values = new(StringComparer.Ordinal);
            foreach (AdsFieldDefinition field in definition.Fields)
            {
                int at = offset + (int)field.ByteOffset.Value;
                int count = (int)(field.ElementCount ?? 1);
                if (field.StructureDefinition != null)
                {
                    values[field.Name] = field.ElementCount.HasValue
                        ? DecodeStructureArray(field.StructureDefinition, count, bytes, at)
                        : DecodeStructure(field.StructureDefinition, bytes, at);
                }
                else
                {
                    AdsDataType type = field.DataType.Value;
                    int size = (int)field.ElementSize;
                    values[field.Name] = field.ElementCount.HasValue ? DecodeArray(type, size, count, bytes, at) : DecodeValue(type, bytes, at, size);
                }
            }

            return values;
        }

        private static Dictionary<string, object>[] DecodeStructureArray(AdsStructureDefinition definition, int count, byte[] bytes, int offset)
        {
            int stride = (int)definition.ByteSize.Value;
            Dictionary<string, object>[] elements = new Dictionary<string, object>[count];
            for (int i = 0; i < count; i++)
            {
                elements[i] = DecodeStructure(definition, bytes, offset + (i * stride));
            }

            return elements;
        }

        private static object DecodeValue(AdsDataType type, byte[] bytes, int offset, int size)
        {
            ReadOnlySpan<byte> span = bytes.AsSpan(offset, size);
            switch (type)
            {
                case AdsDataType.BOOL: return span[0] != 0;
                case AdsDataType.BYTE:
                case AdsDataType.USINT: return span[0];
                case AdsDataType.SINT: return unchecked((sbyte)span[0]);
                case AdsDataType.WORD:
                case AdsDataType.UINT: return BinaryPrimitives.ReadUInt16LittleEndian(span);
                case AdsDataType.INT: return BinaryPrimitives.ReadInt16LittleEndian(span);
                case AdsDataType.DWORD:
                case AdsDataType.UDINT: return BinaryPrimitives.ReadUInt32LittleEndian(span);
                case AdsDataType.DINT: return BinaryPrimitives.ReadInt32LittleEndian(span);
                case AdsDataType.LWORD:
                case AdsDataType.ULINT: return BinaryPrimitives.ReadUInt64LittleEndian(span);
                case AdsDataType.LINT: return BinaryPrimitives.ReadInt64LittleEndian(span);
                case AdsDataType.REAL: return BinaryPrimitives.ReadSingleLittleEndian(span);
                case AdsDataType.LREAL: return BinaryPrimitives.ReadDoubleLittleEndian(span);
                case AdsDataType.STRING:
                    int end = span.IndexOf((byte)0);
                    return s_windows1252.GetString(end < 0 ? span : span[..end]);
                case AdsDataType.WSTRING:
                    int chars = size / 2;
                    StringBuilder text = new(chars);
                    for (int i = 0; i < chars; i++)
                    {
                        char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(2 * i, 2));
                        if (c == '\0')
                        {
                            break;
                        }

                        text.Append(c);
                    }

                    return text.ToString();
                case AdsDataType.TIME: return FormatDuration(BinaryPrimitives.ReadUInt32LittleEndian(span) * 1000000UL);
                case AdsDataType.LTIME: return FormatDuration(BinaryPrimitives.ReadUInt64LittleEndian(span));
                case AdsDataType.TOD: return FormatTimeOfDay(BinaryPrimitives.ReadUInt32LittleEndian(span));
                case AdsDataType.DATE:
                    return DateTime.UnixEpoch.AddSeconds(BinaryPrimitives.ReadUInt32LittleEndian(span)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                case AdsDataType.DT:
                    return DateTime.UnixEpoch.AddSeconds(BinaryPrimitives.ReadUInt32LittleEndian(span)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
                default:
                    throw new NotSupportedException($"The ADS type {type} is not supported.");
            }
        }

        private static Type ClrType(AdsDataType type)
        {
            switch (type)
            {
                case AdsDataType.BOOL: return typeof(bool);
                case AdsDataType.BYTE:
                case AdsDataType.USINT: return typeof(byte);
                case AdsDataType.SINT: return typeof(sbyte);
                case AdsDataType.WORD:
                case AdsDataType.UINT: return typeof(ushort);
                case AdsDataType.INT: return typeof(short);
                case AdsDataType.DWORD:
                case AdsDataType.UDINT: return typeof(uint);
                case AdsDataType.DINT: return typeof(int);
                case AdsDataType.LWORD:
                case AdsDataType.ULINT: return typeof(ulong);
                case AdsDataType.LINT: return typeof(long);
                case AdsDataType.REAL: return typeof(float);
                case AdsDataType.LREAL: return typeof(double);
                default: return typeof(string);
            }
        }

        /// <summary>
        /// Encodes an application value into the little-endian device bytes of a form. An array form needs exactly
        /// adsv:elementCount values; values out of the range of the type are rejected with an <see cref="OverflowException"/>.
        /// A structure is encoded over <paramref name="current"/>, the bytes the device holds, so that the bytes
        /// the value does not cover keep their content; without them they are zero.
        /// </summary>
        internal static byte[] Encode(AdsForm form, object value, byte[] current = null)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (form.IsStructure)
            {
                return EncodeStructureForm(form, value, current);
            }

            AdsDataType type = form.DataType.Value;
            int size = (int)form.ElementSize;
            byte[] bytes = new byte[form.TotalSize];

            if (!form.ElementCount.HasValue)
            {
                if ((value is IEnumerable) && !(value is string))
                {
                    throw new ArgumentException($"Expected a single {form.Type} value, not an array.");
                }

                EncodeValue(type, form.StringLength, form.ToControllerValue(value), bytes.AsSpan());
                return bytes;
            }

            long count = form.ElementCount.Value;
            if ((value is string) || !(value is IEnumerable items))
            {
                throw new ArgumentException($"Expected an array of {count} {form.Type} values.");
            }

            List<object> elements = [.. items.Cast<object>()];
            if (elements.Count != count)
            {
                throw new ArgumentException($"Expected {count} {form.Type} values, not {elements.Count}; the array is only written as a whole.");
            }

            for (int i = 0; i < elements.Count; i++)
            {
                EncodeValue(type, form.StringLength, form.ToControllerValue(elements[i]), bytes.AsSpan(i * size, size));
            }

            return bytes;
        }

        private static byte[] EncodeStructureForm(AdsForm form, object value, byte[] current)
        {
            byte[] bytes = new byte[form.TotalSize];
            if (current != null)
            {
                if (current.Length != bytes.Length)
                {
                    throw new InvalidDataException($"The device holds {current.Length} bytes for {form.TypeLabel}, but the structure definition describes {bytes.Length}.");
                }

                current.CopyTo(bytes, 0);
            }

            AdsStructureDefinition definition = form.StructureDefinition;
            if (form.ElementCount.HasValue)
            {
                EncodeStructureArray(definition, (int)form.ElementCount.Value, value, bytes, 0, definition.TypeName);
            }
            else
            {
                EncodeStructure(definition, value, bytes, 0, definition.TypeName);
            }

            return bytes;
        }

        private static void EncodeStructureArray(AdsStructureDefinition definition, int count, object value, byte[] bytes, int offset, string path)
        {
            List<object> elements = ElementsOf(value, $"Expected an array of {count} {definition.TypeName} values for {path}.");
            if (elements.Count != count)
            {
                throw new ArgumentException($"Expected {count} {definition.TypeName} values for {path}, not {elements.Count}; the array is only written as a whole.");
            }

            int stride = (int)definition.ByteSize.Value;
            for (int i = 0; i < count; i++)
            {
                EncodeStructure(definition, elements[i], bytes, offset + (i * stride), string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"));
            }
        }

        /// <summary>
        /// Encodes the fields a structure value names; a field the value omits keeps its bytes. The value is an object with
        /// one member per field (a dictionary or JSON object) or an OPC UA structure (an ExtensionObject or its binary body).
        /// </summary>
        private static void EncodeStructure(AdsStructureDefinition definition, object value, byte[] bytes, int offset, string path)
        {
            Dictionary<string, object> members = MembersOf(definition, value, path);
            foreach (string name in members.Keys)
            {
                if (!definition.Fields.Exists(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"{path}: the structure {definition.TypeName} has no field {name}.");
                }
            }

            foreach (AdsFieldDefinition field in definition.Fields)
            {
                if (!members.TryGetValue(field.Name, out object member) || (member == null))
                {
                    continue;
                }

                int at = offset + (int)field.ByteOffset.Value;
                string fieldPath = path + "." + field.Name;
                if (field.StructureDefinition != null)
                {
                    if (field.ElementCount.HasValue)
                    {
                        EncodeStructureArray(field.StructureDefinition, (int)field.ElementCount.Value, member, bytes, at, fieldPath);
                    }
                    else
                    {
                        EncodeStructure(field.StructureDefinition, member, bytes, at, fieldPath);
                    }

                    continue;
                }

                AdsDataType type = field.DataType.Value;
                int size = (int)field.ElementSize;
                if (!field.ElementCount.HasValue)
                {
                    if ((member is IEnumerable) && !(member is string))
                    {
                        throw new ArgumentException($"{fieldPath}: expected a single {field.Type} value, not an array.");
                    }

                    EncodeField(type, field.StringLength, member, bytes.AsSpan(at, size), fieldPath);
                    continue;
                }

                long count = field.ElementCount.Value;
                List<object> elements = ElementsOf(member, $"{fieldPath}: expected an array of {count} {field.Type} values.");
                if (elements.Count != count)
                {
                    throw new ArgumentException($"{fieldPath}: expected {count} {field.Type} values, not {elements.Count}; the array is only written as a whole.");
                }

                for (int i = 0; i < elements.Count; i++)
                {
                    if (elements[i] != null)
                    {
                        EncodeField(type, field.StringLength, elements[i], bytes.AsSpan(at + (i * size), size), fieldPath);
                    }
                }
            }
        }

        private static void EncodeField(AdsDataType type, int length, object value, Span<byte> span, string path)
        {
            if (value is JValue json)
            {
                value = json.Value;
            }

            try
            {
                // the field owns its bytes, so a shorter string leaves no characters of the previous one behind
                span.Clear();
                EncodeValue(type, length, value, span);
            }
            catch (Exception ex) when ((ex is ArgumentException) || (ex is FormatException) || (ex is OverflowException) || (ex is InvalidCastException))
            {
                throw new ArgumentException($"{path}: {ex.Message}", ex);
            }
        }

        private static List<object> ElementsOf(object value, string message)
        {
            if ((value is string) || (value is byte[]) || !(value is IEnumerable items) || (value is IDictionary) || (value is JObject))
            {
                throw new ArgumentException(message);
            }

            List<object> elements = [];
            foreach (object item in items)
            {
                elements.Add((item is JValue json) ? json.Value : item);
            }

            return elements;
        }

        /// <summary>The members of a structure value by field name, compared without regard to case as IEC 61131-3 does.</summary>
        private static Dictionary<string, object> MembersOf(AdsStructureDefinition definition, object value, string path)
        {
            IEnumerable<KeyValuePair<string, object>> members = value switch
            {
                IDictionary<string, object> dictionary => dictionary,
                JObject json => json.Properties().Select(p => new KeyValuePair<string, object>(p.Name, p.Value)),
                string text when text.TrimStart().StartsWith('{') => ParseObject(text, path).Properties().Select(p => new KeyValuePair<string, object>(p.Name, p.Value)),
                IDictionary map => map.Keys.Cast<object>().Select(k => new KeyValuePair<string, object>(Convert.ToString(k, CultureInfo.InvariantCulture), map[k])),
                ExtensionObject extension => ReadBody(definition, BodyOf(extension, path), path),
                byte[] body => ReadBody(definition, body, path),
                _ => throw new ArgumentException($"{path}: expected a {definition.TypeName} structure, an object with one member per field.")
            };

            Dictionary<string, object> result = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> member in members)
            {
                if (!result.TryAdd(member.Key, (member.Value is JValue json) ? json.Value : member.Value))
                {
                    throw new ArgumentException($"{path}: the field {member.Key} is given more than once.");
                }
            }

            return result;
        }

        private static JObject ParseObject(string text, string path)
        {
            try
            {
                return JObject.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"{path}: the structure value is not a JSON object: {ex.Message}", ex);
            }
        }

        private static byte[] BodyOf(ExtensionObject extension, string path)
        {
            if (extension.TryGetAsBinary(out ByteString binary))
            {
                return binary.IsNull ? [] : binary.ToArray();
            }

            // values that pass the WoT Connectivity registry carry a decoded structure with the same binary layout
            if (extension.TryGetValue(out IEncodeable encodeable))
            {
                using BinaryEncoder encoder = new(ServiceMessageContext.Create(Program.Telemetry));
                encodeable.Encode(encoder);
                return encoder.CloseAndReturnBuffer();
            }

            throw new ArgumentException($"{path}: the structure value is neither binary encoded nor a decoded structure.");
        }

        /// <summary>
        /// Reads the OPC UA binary body of a structure (OPC 10000-6, 5.2) into one member per field: the fields in
        /// declaration order, an array as an Int32 length and its elements, a nested structure inline. The elementary
        /// types follow the DataTypes the driver registers for the fields (see <see cref="AdsStructureTypes"/>).
        /// A null string leaves its field unchanged.
        /// </summary>
        internal static Dictionary<string, object> ReadBody(AdsStructureDefinition definition, byte[] body, string path)
        {
            int position = 0;
            Dictionary<string, object> values = ReadBodyFields(definition, body, ref position, path);
            if (position != body.Length)
            {
                throw new ArgumentException($"{path}: the encoded structure has {body.Length - position} bytes more than the fields of {definition.TypeName}.");
            }

            return values;
        }

        private static Dictionary<string, object> ReadBodyFields(AdsStructureDefinition definition, byte[] body, ref int position, string path)
        {
            Dictionary<string, object> values = new(StringComparer.Ordinal);
            foreach (AdsFieldDefinition field in definition.Fields)
            {
                string fieldPath = path + "." + field.Name;
                if (!field.ElementCount.HasValue)
                {
                    values[field.Name] = ReadBodyElement(field, body, ref position, fieldPath);
                    continue;
                }

                int length = BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, fieldPath));
                if (length != field.ElementCount.Value)
                {
                    throw new ArgumentException($"{fieldPath}: expected {field.ElementCount.Value} values, not {Math.Max(length, 0)}; the array is only written as a whole.");
                }

                object[] elements = new object[length];
                for (int i = 0; i < length; i++)
                {
                    elements[i] = ReadBodyElement(field, body, ref position, fieldPath);
                }

                values[field.Name] = elements;
            }

            return values;
        }

        private static object ReadBodyElement(AdsFieldDefinition field, byte[] body, ref int position, string path)
        {
            if (field.StructureDefinition != null)
            {
                return ReadBodyFields(field.StructureDefinition, body, ref position, path);
            }

            switch (field.DataType.Value)
            {
                case AdsDataType.BOOL: return Take(body, ref position, 1, path)[0] != 0;
                case AdsDataType.BYTE:
                case AdsDataType.USINT: return Take(body, ref position, 1, path)[0];
                case AdsDataType.SINT: return unchecked((sbyte)Take(body, ref position, 1, path)[0]);
                case AdsDataType.WORD:
                case AdsDataType.UINT: return BinaryPrimitives.ReadUInt16LittleEndian(Take(body, ref position, 2, path));
                case AdsDataType.INT: return BinaryPrimitives.ReadInt16LittleEndian(Take(body, ref position, 2, path));
                case AdsDataType.DWORD:
                case AdsDataType.UDINT: return BinaryPrimitives.ReadUInt32LittleEndian(Take(body, ref position, 4, path));
                case AdsDataType.DINT: return BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, path));
                case AdsDataType.LWORD:
                case AdsDataType.ULINT: return BinaryPrimitives.ReadUInt64LittleEndian(Take(body, ref position, 8, path));
                case AdsDataType.LINT: return BinaryPrimitives.ReadInt64LittleEndian(Take(body, ref position, 8, path));
                case AdsDataType.REAL: return BinaryPrimitives.ReadSingleLittleEndian(Take(body, ref position, 4, path));
                case AdsDataType.LREAL: return BinaryPrimitives.ReadDoubleLittleEndian(Take(body, ref position, 8, path));
                default:
                    // strings, durations, times of day and dates are OPC UA Strings
                    int length = BinaryPrimitives.ReadInt32LittleEndian(Take(body, ref position, 4, path));
                    return (length < 0) ? null : Encoding.UTF8.GetString(Take(body, ref position, length, path));
            }
        }

        private static ReadOnlySpan<byte> Take(byte[] body, ref int position, int count, string path)
        {
            if ((count < 0) || (position + count > body.Length))
            {
                throw new ArgumentException($"{path}: the encoded structure ends before its fields do.");
            }

            ReadOnlySpan<byte> span = body.AsSpan(position, count);
            position += count;
            return span;
        }

        private static void EncodeValue(AdsDataType type, int length, object value, Span<byte> span)
        {
            ArgumentNullException.ThrowIfNull(value);
            CultureInfo invariant = CultureInfo.InvariantCulture;
            switch (type)
            {
                case AdsDataType.BOOL:
                    span[0] = ToBoolean(value) ? (byte)1 : (byte)0;
                    break;
                case AdsDataType.BYTE:
                case AdsDataType.USINT:
                    span[0] = Convert.ToByte(value, invariant);
                    break;
                case AdsDataType.SINT:
                    span[0] = unchecked((byte)Convert.ToSByte(value, invariant));
                    break;
                case AdsDataType.WORD:
                case AdsDataType.UINT:
                    BinaryPrimitives.WriteUInt16LittleEndian(span, Convert.ToUInt16(value, invariant));
                    break;
                case AdsDataType.INT:
                    BinaryPrimitives.WriteInt16LittleEndian(span, Convert.ToInt16(value, invariant));
                    break;
                case AdsDataType.DWORD:
                case AdsDataType.UDINT:
                    BinaryPrimitives.WriteUInt32LittleEndian(span, Convert.ToUInt32(value, invariant));
                    break;
                case AdsDataType.DINT:
                    BinaryPrimitives.WriteInt32LittleEndian(span, Convert.ToInt32(value, invariant));
                    break;
                case AdsDataType.LWORD:
                case AdsDataType.ULINT:
                    BinaryPrimitives.WriteUInt64LittleEndian(span, Convert.ToUInt64(value, invariant));
                    break;
                case AdsDataType.LINT:
                    BinaryPrimitives.WriteInt64LittleEndian(span, Convert.ToInt64(value, invariant));
                    break;
                case AdsDataType.REAL:
                    BinaryPrimitives.WriteSingleLittleEndian(span, Convert.ToSingle(value, invariant));
                    break;
                case AdsDataType.LREAL:
                    BinaryPrimitives.WriteDoubleLittleEndian(span, Convert.ToDouble(value, invariant));
                    break;
                case AdsDataType.STRING:
                    string text = Convert.ToString(value, invariant);
                    if (text.Length > length)
                    {
                        throw new ArgumentException($"The string has {text.Length} characters, but the variable holds at most {length}.");
                    }

                    byte[] encoded;
                    try
                    {
                        encoded = s_windows1252.GetBytes(text);
                    }
                    catch (EncoderFallbackException ex)
                    {
                        throw new ArgumentException("The string contains characters that Windows-1252 cannot represent.", ex);
                    }

                    // the remaining bytes stay zero, which terminates the string
                    encoded.CopyTo(span);
                    break;
                case AdsDataType.WSTRING:
                    string wide = Convert.ToString(value, invariant);
                    if (wide.Length > length)
                    {
                        throw new ArgumentException($"The string has {wide.Length} characters, but the variable holds at most {length}.");
                    }

                    for (int i = 0; i < wide.Length; i++)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2 * i, 2), wide[i]);
                    }

                    break;
                case AdsDataType.TIME:
                    BinaryPrimitives.WriteUInt32LittleEndian(span, checked((uint)Math.Round(ParseDuration(value) / 1000000.0, MidpointRounding.AwayFromZero)));
                    break;
                case AdsDataType.LTIME:
                    BinaryPrimitives.WriteUInt64LittleEndian(span, ParseDuration(value));
                    break;
                case AdsDataType.TOD:
                    BinaryPrimitives.WriteUInt32LittleEndian(span, ParseTimeOfDay(value));
                    break;
                case AdsDataType.DATE:
                case AdsDataType.DT:
                    BinaryPrimitives.WriteUInt32LittleEndian(span, ParseDateTime(value, type == AdsDataType.DATE));
                    break;
                default:
                    throw new NotSupportedException($"The ADS type {type} is not supported.");
            }
        }

        private static bool ToBoolean(object value)
        {
            if (value is string text)
            {
                text = text.Trim();
                if (text == "1")
                {
                    return true;
                }

                if (text == "0")
                {
                    return false;
                }

                return bool.Parse(text);
            }

            return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }

        /// <summary>Formats nanoseconds as an ISO 8601 duration such as P1DT2H3M4.5S.</summary>
        internal static string FormatDuration(ulong nanoseconds)
        {
            if (nanoseconds == 0)
            {
                return "PT0S";
            }

            const ulong Second = 1000000000UL;
            ulong days = nanoseconds / (86400 * Second);
            ulong rest = nanoseconds % (86400 * Second);
            ulong hours = rest / (3600 * Second);
            rest %= 3600 * Second;
            ulong minutes = rest / (60 * Second);
            rest %= 60 * Second;
            ulong seconds = rest / Second;
            ulong fraction = rest % Second;

            StringBuilder text = new("P");
            if (days > 0)
            {
                text.Append(days.ToString(CultureInfo.InvariantCulture)).Append('D');
            }

            if ((hours > 0) || (minutes > 0) || (seconds > 0) || (fraction > 0))
            {
                text.Append('T');
                if (hours > 0)
                {
                    text.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('H');
                }

                if (minutes > 0)
                {
                    text.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('M');
                }

                if ((seconds > 0) || (fraction > 0))
                {
                    text.Append(seconds.ToString(CultureInfo.InvariantCulture));
                    if (fraction > 0)
                    {
                        text.Append('.').Append(fraction.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));
                    }

                    text.Append('S');
                }
            }

            return text.ToString();
        }

        /// <summary>
        /// Parses an ISO 8601 duration, a <see cref="TimeSpan"/> or a number of milliseconds into nanoseconds.
        /// Negative durations are rejected, since TIME and LTIME are unsigned.
        /// </summary>
        internal static ulong ParseDuration(object value)
        {
            if (value is TimeSpan span)
            {
                if (span < TimeSpan.Zero)
                {
                    throw new OverflowException("A TIME or LTIME value must not be negative.");
                }

                return checked((ulong)span.Ticks * 100UL);
            }

            if (!(value is string text))
            {
                double milliseconds = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if ((milliseconds < 0) || double.IsNaN(milliseconds) || (milliseconds * 1000000.0 >= ulong.MaxValue))
                {
                    throw new OverflowException($"{milliseconds} ms is not a valid TIME or LTIME value.");
                }

                return (ulong)Math.Round(milliseconds * 1000000.0, MidpointRounding.AwayFromZero);
            }

            text = text.Trim();
            Match match = s_duration.Match(text);
            if (match.Success && (text != "P") && !text.EndsWith('T'))
            {
                checked
                {
                    ulong nanoseconds = (Part(match, 1) * 86400UL + Part(match, 2) * 3600UL + Part(match, 3) * 60UL + Part(match, 4)) * 1000000000UL;
                    if (match.Groups[5].Success)
                    {
                        nanoseconds += ulong.Parse(match.Groups[5].Value.PadRight(9, '0'), CultureInfo.InvariantCulture);
                    }

                    return nanoseconds;
                }
            }

            TimeSpan parsed;
            try
            {
                parsed = XmlConvert.ToTimeSpan(text);
            }
            catch (FormatException ex)
            {
                throw new FormatException($"{text} is not an ISO 8601 duration such as PT1.5S.", ex);
            }

            return ParseDuration(parsed);
        }

        private static ulong Part(Match match, int group)
        {
            return match.Groups[group].Success ? ulong.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0UL;
        }

        private static string FormatTimeOfDay(uint milliseconds)
        {
            uint hours = milliseconds / 3600000;
            uint minutes = milliseconds / 60000 % 60;
            uint seconds = milliseconds / 1000 % 60;
            uint fraction = milliseconds % 1000;
            return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}:{2:D2}.{3:D3}", hours, minutes, seconds, fraction);
        }

        private static uint ParseTimeOfDay(object value)
        {
            if (value is TimeSpan span)
            {
                return ToTimeOfDay(span.TotalMilliseconds);
            }

            if (value is DateTime dateTime)
            {
                return ToTimeOfDay(dateTime.TimeOfDay.TotalMilliseconds);
            }

            if (!(value is string text))
            {
                return ToTimeOfDay(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            }

            Match match = s_timeOfDay.Match(text.Trim());
            if (!match.Success)
            {
                throw new FormatException($"{text} is not an ISO 8601 time of day such as 13:45:30.250.");
            }

            double milliseconds = (Part(match, 1) * 3600000UL) + (Part(match, 2) * 60000UL) + (Part(match, 3) * 1000UL);
            if (match.Groups[4].Success)
            {
                milliseconds += double.Parse(match.Groups[4].Value.PadRight(3, '0'), CultureInfo.InvariantCulture);
            }

            if ((Part(match, 2) > 59) || (Part(match, 3) > 59))
            {
                throw new FormatException($"{text} is not a valid time of day.");
            }

            return ToTimeOfDay(milliseconds);
        }

        private static uint ToTimeOfDay(double milliseconds)
        {
            if ((milliseconds < 0) || (milliseconds >= 86400000) || double.IsNaN(milliseconds))
            {
                throw new OverflowException("A TOD value must lie within one day.");
            }

            return (uint)Math.Round(milliseconds, MidpointRounding.AwayFromZero);
        }

        private static uint ParseDateTime(object value, bool dateOnly)
        {
            DateTime dateTime;
            if (value is DateTime given)
            {
                dateTime = (given.Kind == DateTimeKind.Local) ? given.ToUniversalTime() : given;
            }
            else if (value is DateTimeOffset offset)
            {
                dateTime = offset.UtcDateTime;
            }
            else
            {
                string text = Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
                if (!DateTime.TryParseExact(text, s_dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dateTime))
                {
                    throw new FormatException(dateOnly
                        ? $"{text} is not an ISO 8601 date such as 2024-05-17."
                        : $"{text} is not an ISO 8601 date and time such as 2024-05-17T13:45:30.");
                }
            }

            if (dateOnly)
            {
                dateTime = dateTime.Date;
            }

            double seconds = Math.Floor((dateTime - DateTime.UnixEpoch).TotalSeconds);
            if ((seconds < 0) || (seconds > uint.MaxValue))
            {
                throw new OverflowException("A DATE or DT value must lie between 1970-01-01 and 2106-02-07.");
            }

            return (uint)seconds;
        }

        private sealed record ParsedTag(AdsForm Form, AdsAddress Address);

        private sealed class NotificationState(uint handle, string locationKey, int size)
        {
            public byte[] Value;

            public uint Handle { get; } = handle;

            public string LocationKey { get; } = locationKey;

            public int Size { get; } = size;
        }
    }
}
