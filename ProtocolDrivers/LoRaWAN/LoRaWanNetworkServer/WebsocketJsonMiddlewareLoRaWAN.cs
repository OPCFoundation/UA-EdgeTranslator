// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace LoRaWan.NetworkServer
{
    using LoRaWan.NetworkServer.BasicsStation;
    using LoRaWANContainer.LoRaWan.NetworkServer.Models;
    using Microsoft.AspNetCore.Http;
    using Microsoft.AspNetCore.Http.Features;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.LoRaWanNetworkServer.Models;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.NetworkInformation;
    using System.Net.WebSockets;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;
    using static LoRaWANContainer.LoRaWan.NetworkServer.Models.LnsData;

    public class WebsocketJsonMiddlewareLoRaWAN
    {
        public class QueuedMessage
        {
            public string Destination { get; set; }

            public string Payload { get; set; }
        }

        /// <summary>The largest message accepted from a gateway, in bytes.</summary>
        public const string MaxMessageBytesVariable = "LORAWAN_MAX_MESSAGE_BYTES";

        public const int DefaultMaxMessageBytes = 64 * 1024;

        /// <summary>The number of gateways that can be connected at the same time.</summary>
        public const string MaxConnectionsVariable = "LORAWAN_MAX_CONNECTIONS";

        // A discovery request only has the EUI of the gateway.
        private const int MaxDiscoveryMessageBytes = 1024;

        private readonly DeviceConnectionLimit _connectionLimit = new(MaxConnectionsVariable);

        // A gateway first asks for the address to connect to, and only names itself in that request.
        // These connections are counted separately, as it could not be told otherwise that a gateway
        // that connects again already has a place.
        private readonly DeviceConnectionLimit _discoveryLimit = new(MaxConnectionsVariable);

        /// <summary>The time a discovery connection may stay open, so that it does not block others.</summary>
        internal static TimeSpan DiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(30);

        public static ConcurrentQueue<QueuedMessage> PendingMessages { get; } = new();

        public static ConcurrentDictionary<StationEui, GatewayConnection> ConnectedGateways { get; } = new();

        private readonly RequestDelegate _next;
        private readonly BasicsStationConfigurationService _basicsStationConfigurationService;
        private readonly DownlinkMessageSender _downstreamMessageSender;
        private readonly MessageDispatcher _messageDispatcher;

        public WebsocketJsonMiddlewareLoRaWAN(
            RequestDelegate next,
            BasicsStationConfigurationService basicsStationConfigurationService,
            DownlinkMessageSender downstreamMessageSender,
            MessageDispatcher messageDispatcher)
        {
            _next = next;
            _basicsStationConfigurationService = basicsStationConfigurationService;
            _downstreamMessageSender = downstreamMessageSender;
            _messageDispatcher = messageDispatcher;

            _ = Task.Run(ProcessPendingMessages);
        }

        private async Task ProcessPendingMessages()
        {
            while (true)
            {
                // process commands every 10ms
                await Task.Delay(10).ConfigureAwait(false);

                // handle commands initiated by the central system
                while (PendingMessages.Count > 0)
                {
                    QueuedMessage message = PendingMessages.First();
                    StationEui gatewayName = StationEui.Parse(message.Destination);

                    try
                    {
                        if (!ConnectedGateways.ContainsKey(gatewayName))
                        {
                            Log.Logger.Error($"Gateway {gatewayName} not found in the connected gateways list!");
                            PendingMessages.TryDequeue(out _);
                            continue;
                        }

                        if (ConnectedGateways[gatewayName].WebSocket.State == WebSocketState.Open)
                        {
                            try
                            {
                                await DeviceWebSocket.SendAsync(ConnectedGateways[gatewayName].WebSocket, message.Payload).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Log.Logger.Error("Exception: " + ex.Message);
                            }
                        }
                        else
                        {
                            Log.Logger.Error($"WebSocket for gateway {gatewayName} is not open. Cannot send request.");
                        }

                        PendingMessages.TryDequeue(out _);
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error($"Exception while processing command for gateway {gatewayName}: {ex.Message}");
                    }
                }
            }
        }

        public async Task Invoke(HttpContext httpContext)
        {
            try
            {
                if (httpContext.WebSockets.IsWebSocketRequest)
                {
                    await AddWebSocketAsync(httpContext).ConfigureAwait(false);
                    return;
                }

                // passed on to next middleware
                await _next(httpContext).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);

                httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

                await httpContext.Response.WriteAsync(ex.Message).ConfigureAwait(false);
            }
        }

        public static string ExecuteCommand(string gatewayName, string command, string[] inputArgs, string[] outputArgs)
        {
            StationEui stationEui = StationEui.Parse(gatewayName);
            if (!ConnectedGateways.ContainsKey(stationEui))
            {
                Log.Logger.Error($"Gateway {gatewayName} not found in the connected gateway list!");
                return null;
            }

            if (ConnectedGateways[stationEui].WebSocket.State != WebSocketState.Open)
            {
                Log.Logger.Error($"WebSocket for gateway {gatewayName} is not open. Cannot send request.");
                return null;
            }

            string subProtocol = ConnectedGateways[stationEui].WebSocket.SubProtocol;

            //OCPP16Processor.SendCentralStationCommand(gatewayName, command, inputArgs);

            return string.Empty;
        }

        private async Task AddWebSocketAsync(HttpContext httpContext)
        {
            try
            {
                string gatewayName = httpContext.Request.Path.Value.TrimEnd('/').Split('/').LastOrDefault();

                // A discovery request names the gateway only in its message, so it is checked there.
                if ((gatewayName != "router-info") && !IsAllowed(httpContext, gatewayName))
                {
                    httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                // All gateways use the same name for discovery, so none replaces another there.
                DeviceConnectionLimit limit = _discoveryLimit;
                string device = httpContext.Connection.Id;
                Func<WebSocket> getPrevious = () => null;
                if (gatewayName != "router-info")
                {
                    StationEui stationEui = StationEui.Parse(gatewayName);
                    limit = _connectionLimit;
                    device = stationEui.ToString();
                    getPrevious = () => ConnectedGateways.GetValueOrDefault(stationEui)?.WebSocket;
                }

                if (!await limit.TryEnterAsync(device, getPrevious).ConfigureAwait(false))
                {
                    Log.Logger.Warning("Refusing gateway connection {Gateway}, as too many gateways are connected. The limit can be changed with {Variable}.", gatewayName, MaxConnectionsVariable);
                    httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                try
                {
                    await RunWebSocketAsync(httpContext, gatewayName).ConfigureAwait(false);
                }
                finally
                {
                    limit.Leave(device);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);
            }
        }

        /// <summary>Accepts the connection of a gateway and serves it until it is closed.</summary>
        private async Task RunWebSocketAsync(HttpContext httpContext, string gatewayName)
        {
            try
            {
                WebSocket socket = await httpContext.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                if (socket == null || socket.State != WebSocketState.Open)
                {
                    Log.Logger.Error("Accepting websocket failed!");
                    await _next(httpContext).ConfigureAwait(false);
                    return;
                }

                if (gatewayName != "router-info")
                {
                    StationEui stationEui = StationEui.Parse(gatewayName);
                    // store the websocket connection in the dictionary
                    if (!ConnectedGateways.ContainsKey(stationEui))
                    {
                        ConnectedGateways.TryAdd(stationEui, new GatewayConnection(gatewayName, socket));
                    }
                    else
                    {
                        try
                        {
                            var oldSocket = ConnectedGateways[stationEui].WebSocket;
                            ConnectedGateways[stationEui].WebSocket = socket;

                            if (oldSocket != null)
                            {
                                Log.Logger.Information($"New websocket request received for {stationEui}");
                                if (oldSocket != socket && oldSocket.State != WebSocketState.Closed)
                                {
                                    Log.Logger.Information($"Closing old websocket for {stationEui}");

                                    await DeviceWebSocket.CloseReplacedAsync(oldSocket).ConfigureAwait(false);
                                }
                            }

                            Log.Logger.Information($"Websocket replaced successfully for {stationEui}");
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Error("Exception: " + ex.Message);
                        }
                    }
                }

                if (socket.State == WebSocketState.Open)
                {
                    await SendAndReceiveAsync(gatewayName, socket, httpContext).ConfigureAwait(false);
                }
                else
                {
                    await RemoveWebSocketAsync(gatewayName, socket).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);
            }
        }

        /// <summary>
        /// Whether the gateway may use this name. The TLS feature is only there on TLS connections and,
        /// unlike the scheme of the request, cannot be changed by a header.
        /// </summary>
        private static bool IsAllowed(HttpContext httpContext, string gatewayName)
        {
            ITlsConnectionFeature tls = httpContext.Features.Get<ITlsConnectionFeature>();
            return (tls == null) || StationCertificates.IsAllowed(StationCertificates.OpenStore(), tls.ClientCertificate, gatewayName);
        }

        private static void RemoveGateway(string gatewayName, WebSocket webSocket)
        {
            if (gatewayName != "router-info")
            {
                StationEui stationEui = StationEui.Parse(gatewayName);

                // Only remove the entry if it still refers to this socket. A
                // station that reconnects replaces the socket first, so
                // removing unconditionally here would delete the live
                // connection when the superseded one is torn down.
                if (ConnectedGateways.TryGetValue(stationEui, out GatewayConnection existing)
                    && !ReferenceEquals(existing.WebSocket, webSocket))
                {
                    Log.Logger.Information($"Ignoring close of superseded websocket for {gatewayName}");
                }
                else if (ConnectedGateways.TryRemove(stationEui, out GatewayConnection gateway))
                {
                    Log.Logger.Information($"Removed gateway {gatewayName}");
                }
                else
                {
                    Log.Logger.Error($"Cannot remove gateway {gatewayName}");
                }
            }
        }

        private static async Task RemoveWebSocketAsync(string gatewayName, WebSocket webSocket)
        {
            try
            {
                RemoveGateway(gatewayName, webSocket);

                await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client requested closed", CancellationToken.None).ConfigureAwait(false);
                Log.Logger.Information($"Closed websocket for gateway {gatewayName}. Remaining active gateways : {ConnectedGateways.Count}");
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);
            }
        }

        private async Task SendAndReceiveAsync(string gatewayName, WebSocket webSocket, HttpContext context)
        {
            using CancellationTokenSource ending = CancellationTokenSource.CreateLinkedTokenSource(context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            int maxMessageBytes = DeviceWebSocket.GetLimit(MaxMessageBytesVariable, DefaultMaxMessageBytes);
            if (gatewayName == "router-info")
            {
                maxMessageBytes = Math.Min(maxMessageBytes, MaxDiscoveryMessageBytes);
                ending.CancelAfter(DiscoveryTimeout);
            }

            while (webSocket.State == WebSocketState.Open)
            {
                try
                {
                    CancellationToken cancellationToken = CancellationToken.None;

                    string payloadString = await ReceiveDataFromWebSocketAsync(webSocket, gatewayName, maxMessageBytes, ending.Token).ConfigureAwait(false);
                    if (payloadString != null)
                    {
                        if (gatewayName == "router-info")
                        {
                            // handle discovery request
                            DiscoveryMessage discoMessage = JsonConvert.DeserializeObject<DiscoveryMessage>(payloadString);
                            StationEui stationEui = StationEui.Parse(discoMessage.Router);

                            Log.Logger.Information("Received discovery request from: {StationEui}", stationEui);

                            // Checked before the connection of this gateway is replaced.
                            if (!IsAllowed(context, stationEui.ToString()))
                            {
                                string refusal = JsonConvert.SerializeObject(new DiscoveryErrorMessage()
                                {
                                    Router = Id6.Format(stationEui.AsUInt64, Id6.FormatOptions.Lowercase),
                                    Error = "The certificate does not belong to this gateway."
                                });

                                await DeviceWebSocket.SendAsync(webSocket, refusal).ConfigureAwait(false);
                                await webSocket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Certificate refused", cancellationToken).ConfigureAwait(false);
                                return;
                            }

                            // store the websocket connection in the dictionary
                            if (!ConnectedGateways.ContainsKey(stationEui))
                            {
                                ConnectedGateways.TryAdd(stationEui, new GatewayConnection(stationEui.ToString(), webSocket));
                            }
                            else
                            {
                                try
                                {
                                    var oldSocket = ConnectedGateways[stationEui].WebSocket;
                                    ConnectedGateways[stationEui].WebSocket = webSocket;

                                    if (oldSocket != null)
                                    {
                                        Log.Logger.Information($"New websocket request received for {stationEui}");
                                        if (oldSocket != webSocket && oldSocket.State != WebSocketState.Closed)
                                        {
                                            Log.Logger.Information($"Closing old websocket for {stationEui}");

                                            await DeviceWebSocket.CloseReplacedAsync(oldSocket).ConfigureAwait(false);
                                        }
                                    }

                                    Log.Logger.Information($"Websocket replaced successfully for {stationEui}");
                                }
                                catch (Exception ex)
                                {
                                    Log.Logger.Error("Exception: " + ex.Message);
                                }
                            }

                            // send response
                            try
                            {
                                UriBuilder uriBuilder = new()
                                {
                                    Scheme = context.Request.IsHttps ? "wss" : "ws",
                                    Host = context.Request.Host.Host
                                };

                                if (context.Request.Host.Port is { } somePort)
                                {
                                    uriBuilder.Port = somePort;
                                }

                                Uri dataEnpoint = new(new Uri(uriBuilder.Uri.AbsoluteUri), $"router-data/{stationEui}");

                                var networkInterface = NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(ni => ni
                                    .GetIPProperties()
                                    .UnicastAddresses
                                    .Any(info => info.Address.Equals(context.Connection.LocalIpAddress)));

                                string response = JsonConvert.SerializeObject(new DiscoveryResponseMessage()
                                {
                                    Router = Id6.Format(stationEui.AsUInt64, Id6.FormatOptions.Lowercase),
                                    Muxs = Id6.Format(networkInterface is { } someNetworkInterface ? someNetworkInterface.GetPhysicalAddress().Convert48To64() : 0, Id6.FormatOptions.FixedWidth),
                                    Uri = dataEnpoint.ToString()
                                });

                                await DeviceWebSocket.SendAsync(webSocket, response).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Log.Logger.Error($"Exception while processing discovery request: {ex.Message}");

                                string response = JsonConvert.SerializeObject(new DiscoveryErrorMessage()
                                {
                                    Router = Id6.Format(stationEui.AsUInt64, Id6.FormatOptions.Lowercase),
                                    Error = ex.Message
                                });

                                await DeviceWebSocket.SendAsync(webSocket, response).ConfigureAwait(false);
                                throw;
                            }
                        }
                        else
                        {
                            // handle data request
                            var basic = JsonConvert.DeserializeObject<BasicMessage>(payloadString);
                            switch (basic.MessageType)
                            {
                                case LnsMessageType.Version:

                                    VersionMessage versionMessage = JsonConvert.DeserializeObject<VersionMessage>(payloadString);

                                    Log.Logger.Information("Received 'version' message for station '{StationVersion}' with package '{StationPackage}'.", versionMessage.MessageType, versionMessage.Package);

                                    // The router configuration is a direct reply on this
                                    // very socket, so send it here rather than queueing it.
                                    // ProcessPendingMessages polls every 10ms and drops any
                                    // message whose gateway is not in ConnectedGateways, so a
                                    // queued reply is lost whenever the socket is replaced or
                                    // removed in between - which leaves the station waiting
                                    // for a router_config that never arrives, timing out and
                                    // reconnecting in a loop.
                                    try
                                    {
                                        string routerConfig = _basicsStationConfigurationService.GetRouterConfigMessage(gatewayName);

                                        await DeviceWebSocket.SendAsync(webSocket, routerConfig).ConfigureAwait(false);

                                        Log.Logger.Information("Sent 'router_config' to station {GatewayName}.", gatewayName);
                                    }
                                    catch (Exception ex)
                                    {
                                        // Without a router configuration the station cannot
                                        // start its radio, so make the reason explicit rather
                                        // than letting it fail as a silent connection drop.
                                        Log.Logger.Error(ex, "Could not send 'router_config' to station {GatewayName}.", gatewayName);
                                    }

                                    break;

                                case LnsMessageType.JoinRequest:

                                    Log.Logger.Information($"Received jreq message: '{payloadString}'.", payloadString);

                                    try
                                    {
                                        JoinRequestMessage jreq = JsonConvert.DeserializeObject<JoinRequestMessage>(payloadString);
                                        RadioMetadata radioMetadata = new()
                                        {
                                            Frequency = new Hertz(jreq.Frequency),
                                            DataRate = (DataRateIndex)jreq.DR,
                                            UpInfo = jreq.UpInfo
                                        };

                                        var loraRequest = new LoRaRequest(radioMetadata, _downstreamMessageSender, DateTime.UtcNow);
                                        loraRequest.SetPayload(new LoRaPayloadJoinRequest(JoinEui.Parse(jreq.JoinEui),
                                                                                          DevEui.Parse(jreq.DevEui),
                                                                                          new DevNonce(jreq.DevNonce),
                                                                                          new MessageIntegrityCode(jreq.Mic)));

                                        loraRequest.SetRegion(_basicsStationConfigurationService.GetRegion(jreq.Frequency));
                                        loraRequest.SetStationEui(StationEui.Parse(gatewayName));
                                        _messageDispatcher.DispatchRequest(loraRequest);
                                    }
                                    catch (JsonException)
                                    {
                                        Log.Logger.Information("Received unexpected 'jreq' message: {Json}.", payloadString);
                                    }

                                    break;

                                case LnsMessageType.UplinkDataFrame:

                                    Log.Logger.Information($"Received updf message: '{payloadString}'.", payloadString);

                                    try
                                    {
                                        UpstreamDataMessage updf = JsonConvert.DeserializeObject<UpstreamDataMessage>(payloadString);
                                        RadioMetadata radioMetadata = new()
                                        {
                                            Frequency = new Hertz(updf.Frequency),
                                            DataRate = (DataRateIndex)updf.DR,
                                            UpInfo = updf.UpInfo
                                        };

                                        // check if the device is registered with us
                                        StationEui stationEui = StationEui.Parse(gatewayName);
                                        if (!ConnectedGateways.ContainsKey(stationEui))
                                        {
                                            Log.Logger.Error($"Gateway {stationEui} not found in the connected gateways list, ignoring updf message!");
                                            return;
                                        }

                                        // check if the device is registered with us
                                        bool deviceFound = false;
                                        foreach (KeyValuePair<DevEui, LoRaDevice> device in ConnectedGateways[stationEui].Devices)
                                        {
                                            if (device.Value.DevAddr == new DevAddr(updf.DevAddr))
                                            {
                                                deviceFound = true;
                                                break;
                                            }
                                        }

                                        if (!deviceFound)
                                        {
                                            Log.Logger.Error($"Device with DevAddr {updf.DevAddr} not joined yet, ignoring updf message!");
                                            return;
                                        }

                                        var loraRequest = new LoRaRequest(radioMetadata, _downstreamMessageSender, DateTime.UtcNow);
                                        loraRequest.SetPayload(new LoRaPayloadData(new DevAddr(updf.DevAddr),
                                                                                   new MacHeader((byte)updf.MacHeader),
                                                                                   (FrameControlFlags)updf.FrameControlFlags,
                                                                                   (ushort)updf.Counter,
                                                                                   updf.Options,
                                                                                   updf.Payload,
                                                                                   (FramePort)updf.Port,
                                                                                   new MessageIntegrityCode(updf.Mic)));

                                        loraRequest.SetRegion(_basicsStationConfigurationService.GetRegion(updf.Frequency));
                                        loraRequest.SetStationEui(StationEui.Parse(gatewayName));
                                        _messageDispatcher.DispatchRequest(loraRequest);
                                    }
                                    catch (JsonException)
                                    {
                                        Log.Logger.Error($"Received unexpected updf message: {payloadString}.", payloadString);
                                    }

                                    break;

                                case LnsMessageType.TransmitConfirmation:

                                    Log.Logger.Information($"Received dntxed message: '{payloadString}'.", payloadString);

                                    break;

                                case var messageType and (LnsMessageType.DownlinkMessage or LnsMessageType.RouterConfig):
                                    throw new NotSupportedException($"'{messageType}' is not a valid message type for this endpoint and is only valid for 'downstream' messages.");

                                case LnsMessageType.TimeSync:

                                    TimeSyncMessage timeSyncData = JsonConvert.DeserializeObject<TimeSyncMessage>(payloadString);

                                    Log.Logger.Information($"Received TimeSync message: '{payloadString}'.", payloadString);

                                    timeSyncData.GpsTime = (ulong)DateTime.UtcNow.Subtract(new DateTime(1980, 1, 6, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds * 1000; // to microseconds
                                    await DeviceWebSocket.SendAsync(webSocket, JsonConvert.SerializeObject(timeSyncData)).ConfigureAwait(false);

                                    break;

                                case var messageType and (LnsMessageType.ProprietaryDataFrame
                                                       or LnsMessageType.MulticastSchedule
                                                       or LnsMessageType.RunCommand
                                                       or LnsMessageType.RemoteShell):
                                    Log.Logger.Warning("'{MessageType}' ({MessageTypeBasicStationString}) is not handled in current LoRaWan Network Server implementation.", messageType, messageType.ToBasicStationString());

                                    break;

                                default:
                                    throw new SwitchExpressionException();
                            }
                        }

                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Error("Exception: " + ex.Message);
                }
            }
        }

        private static async Task<string> ReceiveDataFromWebSocketAsync(WebSocket webSocket, string gatewayName, int maxMessageBytes, CancellationToken cancellationToken)
        {
            try
            {
                DeviceMessage message = await DeviceWebSocket.ReceiveAsync(webSocket, maxMessageBytes, cancellationToken).ConfigureAwait(false);

                if (message.Status == DeviceMessageStatus.TooLarge)
                {
                    Log.Logger.Warning("Disconnecting gateway {Gateway}, as it sent a message of more than {MaxBytes} bytes.", gatewayName, maxMessageBytes);
                    RemoveGateway(gatewayName, webSocket);
                    await DeviceWebSocket.CloseTooLargeAsync(webSocket, maxMessageBytes).ConfigureAwait(false);
                }

                // client sent close frame
                if (message.Status == DeviceMessageStatus.Closed)
                {
                    if ((gatewayName != "router-info") && (webSocket != ConnectedGateways[StationEui.Parse(gatewayName)].WebSocket))
                    {
                        if (webSocket.State != WebSocketState.CloseReceived)
                        {
                            await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "New websocket request received for this gateway", CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await RemoveWebSocketAsync(gatewayName, webSocket).ConfigureAwait(false);
                    }
                }

                return message.Text;
            }
            catch (WebSocketException websocex)
            {
                if (webSocket != ConnectedGateways[StationEui.Parse(gatewayName)].WebSocket)
                {
                    Log.Logger.Error($"WebsocketException occured in the old socket while receiving payload from gateway {gatewayName}. Error : {websocex.Message}");
                }
                else
                {
                    Log.Logger.Error("Exception: " + websocex.Message);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);
            }

            return null;
        }
    }
}
