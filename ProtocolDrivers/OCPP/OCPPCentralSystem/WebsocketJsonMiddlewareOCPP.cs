/*
Copyright 2020 Cognizant
Copyright 2021 Microsoft Corporation
*/

namespace OCPPCentralSystem
{
    using Microsoft.AspNetCore.Http;
    using Microsoft.AspNetCore.Http.Features;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using OCPPCentralSystem.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.WebSockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    public class WebsocketJsonMiddlewareOCPP
    {
        public class QueuedMessage
        {
            public string Destination { get; set; }

            public string Payload { get; set; }

            /// <summary>
            /// The message ID of a CALL sent by the central system, so that the call fails at once
            /// when the message cannot be sent; <c>null</c> for responses.
            /// </summary>
            public string CallId { get; set; }
        }

        private sealed class PendingCall
        {
            public string ChargePoint { get; init; }

            public TaskCompletionSource<OCPPCallResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// The response time allowed for a CALL when the action form carries no <c>ocppv:timeout</c>.
        /// </summary>
        public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(30);

        public static ConcurrentQueue<QueuedMessage> PendingMessages { get; } = new();

        private readonly RequestDelegate _next;

        private static ConcurrentDictionary<string, ChargePointConnection> _connectedChargePoints = new();

        private static readonly ConcurrentDictionary<string, PendingCall> _pendingCalls = new();

        // OCPP allows only one outstanding CALL per direction, so CALLs to a charge point are serialized.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _callLocks = new();

        public WebsocketJsonMiddlewareOCPP(RequestDelegate next)
        {
            _next = next;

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
                    string chargePointName = message.Destination;

                    try
                    {
                        if (!_connectedChargePoints.ContainsKey(chargePointName))
                        {
                            Log.Logger.Error($"Charge point {chargePointName} not found in the connected charge points list!");
                            FailCall(message.CallId, $"Charge point {chargePointName} is not connected.");
                            PendingMessages.TryDequeue(out _);
                            continue;
                        }

                        if (_connectedChargePoints[chargePointName].WebSocket.State == WebSocketState.Open)
                        {
                            try
                            {
                                await _connectedChargePoints[chargePointName].WebSocket.SendAsync(
                                    Encoding.UTF8.GetBytes(message.Payload),
                                    WebSocketMessageType.Text,
                                    true,
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Log.Logger.Error("Exception: " + ex.Message);
                                FailCall(message.CallId, $"Sending to charge point {chargePointName} failed: {ex.Message}");
                            }
                        }
                        else
                        {
                            Log.Logger.Error($"WebSocket for charge point {chargePointName} is not open. Cannot send request.");
                            FailCall(message.CallId, $"Charge point {chargePointName} is not connected.");
                        }

                        PendingMessages.TryDequeue(out _);
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error($"Exception while processing command for charge point {chargePointName}: {ex.Message}");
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

        /// <summary>
        /// The OCPP subprotocol negotiated with a connected charge point, or <c>null</c> when the
        /// charge point is not connected.
        /// </summary>
        public static string GetConnectedSubProtocol(string chargePointName)
        {
            if ((chargePointName != null)
                && _connectedChargePoints.TryGetValue(chargePointName, out ChargePointConnection connection)
                && (connection.WebSocket?.State == WebSocketState.Open))
            {
                return connection.WebSocket.SubProtocol;
            }

            return null;
        }

        public static bool IsOCPP2(string subProtocol) => (subProtocol == "ocpp2.0") || (subProtocol == "ocpp2.0.1") || (subProtocol == "ocpp2.1");

        /// <summary>
        /// Builds the request for a central system command in the version that the charge point
        /// speaks and sends it as a CALL, returning the CALLRESULT or CALLERROR.
        /// </summary>
        /// <exception cref="InvalidOperationException">The charge point is not connected.</exception>
        /// <exception cref="ArgumentException">The command or its arguments are not valid for the version.</exception>
        public static Task<OCPPCallResult> ExecuteCommandAsync(string chargePointName, string command, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            string subProtocol = GetConnectedSubProtocol(chargePointName);
            if (subProtocol == null)
            {
                throw new InvalidOperationException($"Charge point {chargePointName} is not connected.");
            }

            OCPPRequest request;
            if (subProtocol == "ocpp1.6")
            {
                request = OCPP16Processor.BuildCentralSystemRequest(command, arguments);
            }
            else if (IsOCPP2(subProtocol))
            {
                request = OCPP21Processor.BuildCentralSystemRequest(command, arguments);
            }
            else
            {
                throw new InvalidOperationException($"Charge point {chargePointName} uses the unsupported subprotocol {subProtocol}.");
            }

            Log.Logger.Information($"Sending {request.Action} to charge point {chargePointName}");

            return SendCallAsync(chargePointName, request.Action, request.Payload, timeout, cancellationToken);
        }

        /// <summary>
        /// Sends a CALL <c>[2, messageId, action, payload]</c> to a charge point once no other CALL
        /// to it is outstanding, and waits for the CALLRESULT or CALLERROR with the same message ID.
        /// The call fails when no response arrives within <paramref name="timeout"/> or the charge
        /// point disconnects.
        /// </summary>
        public static async Task<OCPPCallResult> SendCallAsync(string chargePointName, string action, JObject payload, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            SemaphoreSlim callLock = _callLocks.GetOrAdd(chargePointName, _ => new SemaphoreSlim(1, 1));
            await callLock.WaitAsync(cancellationToken).ConfigureAwait(false);

            string messageId = Guid.NewGuid().ToString("N");
            PendingCall call = new() { ChargePoint = chargePointName };
            _pendingCalls[messageId] = call;

            try
            {
                PendingMessages.Enqueue(new QueuedMessage
                {
                    Destination = chargePointName,
                    CallId = messageId,
                    Payload = JsonConvert.SerializeObject(new JArray { 2, messageId, action, payload ?? new JObject() })
                });

                try
                {
                    return await call.Completion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return OCPPCallResult.Failed($"No response from charge point {chargePointName} to {action} within {timeout.TotalMilliseconds} ms.");
                }
            }
            finally
            {
                _pendingCalls.TryRemove(messageId, out _);
                callLock.Release();
            }
        }

        private static void CompleteCall(string messageId, OCPPCallResult result)
        {
            if ((messageId != null) && _pendingCalls.TryRemove(messageId, out PendingCall call))
            {
                call.Completion.TrySetResult(result);
            }
        }

        private static void FailCall(string messageId, string reason)
        {
            CompleteCall(messageId, OCPPCallResult.Failed(reason));
        }

        private static void FailCallsOf(string chargePointName)
        {
            foreach (KeyValuePair<string, PendingCall> call in _pendingCalls.ToArray())
            {
                if (call.Value.ChargePoint == chargePointName)
                {
                    FailCall(call.Key, $"Charge point {chargePointName} disconnected.");
                }
            }
        }

        /// <summary>
        /// Builds a CALLERROR <c>[4, messageId, errorCode, errorDescription, {}]</c>.
        /// </summary>
        public static string BuildCallError(string messageId, string errorCode, string errorDescription)
        {
            return JsonConvert.SerializeObject(new JArray
            {
                4,
                messageId,
                errorCode,
                errorDescription ?? string.Empty,
                new JObject()
            });
        }

        private async Task AddWebSocketAsync(HttpContext httpContext)
        {
            try
            {
                string chargepointName = httpContext.Request.Path.Value.TrimEnd('/').Split('/').LastOrDefault();

                // The feature is only there on TLS connections and, unlike the scheme of the request,
                // cannot be changed by a header.
                ITlsConnectionFeature tls = httpContext.Features.Get<ITlsConnectionFeature>();
                if ((tls != null) && !ChargePointCertificates.IsAllowed(ChargePointCertificates.OpenStore(), tls.ClientCertificate, chargepointName))
                {
                    httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                IList<string> chargerProtocols = httpContext.WebSockets.WebSocketRequestedProtocols;
                if (chargerProtocols.Count == 0)
                {
                    Log.Logger.Error($"Invalid protocol list received!");
                    return;
                }

                WebSocket socket = null;
                foreach (string protocol in chargerProtocols)
                {
                    if ((protocol == "ocpp1.6") || (protocol == "ocpp2.0") || (protocol == "ocpp2.0.1") || (protocol == "ocpp2.1"))
                    {
                        socket = await httpContext.WebSockets.AcceptWebSocketAsync(protocol).ConfigureAwait(false);
                        break;
                    }
                }

                if (socket == null || socket.State != WebSocketState.Open)
                {
                    Log.Logger.Error("Accepting websocket failed!");
                    await _next(httpContext).ConfigureAwait(false);
                    return;
                }

                if (!_connectedChargePoints.ContainsKey(chargepointName))
                {
                    _connectedChargePoints.TryAdd(chargepointName, new ChargePointConnection(chargepointName, socket));
                }
                else
                {
                    try
                    {
                        var oldSocket = _connectedChargePoints[chargepointName].WebSocket;
                        _connectedChargePoints[chargepointName].WebSocket = socket;

                        if (oldSocket != null)
                        {
                            Log.Logger.Information($"New websocket request received for {chargepointName}");
                            if (oldSocket != socket && oldSocket.State != WebSocketState.Closed)
                            {
                                Log.Logger.Information($"Closing old websocket for {chargepointName}");

                                await oldSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client sent new websocket request", CancellationToken.None).ConfigureAwait(false);
                            }
                        }

                        Log.Logger.Information($"Websocket replaced successfully for {chargepointName}");
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error("Exception: " + ex.Message);
                    }
                }

                if (socket.State == WebSocketState.Open)
                {
                    await SendAndReceiveAsync(chargepointName, socket).ConfigureAwait(false);
                }
                else
                {
                    await RemoveWebSocketAsync(chargepointName, socket).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);
            }
        }

        private async Task RemoveWebSocketAsync(string chargepointName, WebSocket webSocket)
        {
            try
            {
                if (_connectedChargePoints.TryRemove(chargepointName, out ChargePointConnection charger))
                {
                    Log.Logger.Information($"Removed charge points {chargepointName}");
                }
                else
                {
                    Log.Logger.Error($"Cannot remove charge points {chargepointName}");
                }

                FailCallsOf(chargepointName);

                // also remove from the OPC UA mapping
                if (OCPPCentralSystemAsset.ChargePoints.ContainsKey(chargepointName))
                {
                    OCPPCentralSystemAsset.ChargePoints.TryRemove(chargepointName, out ChargePoint cp);
                }

                await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client requested closed", CancellationToken.None).ConfigureAwait(false);
                Log.Logger.Information($"Closed websocket for charge point {chargepointName}. Remaining active charge points : {_connectedChargePoints.Count}");
            }
            catch (Exception ex)
            {
                Log.Logger.Error("Exception: " + ex.Message);
            }
        }

        private async Task SendAndReceiveAsync(string chargepointName, WebSocket webSocket)
        {
            while (webSocket.State == WebSocketState.Open)
            {
                try
                {
                    string payloadString = await ReceiveDataFromWebSocketAsync(webSocket, chargepointName).ConfigureAwait(false);
                    if (payloadString != null)
                    {
                        // switching based on messageTypeId
                        JArray ocppMessage = JArray.Parse(payloadString);
                        string response = await ProcessMessageAsync(chargepointName, webSocket.SubProtocol, ocppMessage).ConfigureAwait(false);
                        if (response != null)
                        {
                            PendingMessages.Enqueue(new QueuedMessage { Destination = chargepointName, Payload = response });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Error("Exception: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Processes one OCPP-J frame received from a charge point and returns the frame to send
        /// back, or <c>null</c> when the frame is not answered.
        /// </summary>
        public static async Task<string> ProcessMessageAsync(string chargepointName, string subProtocol, JArray ocppMessage)
        {
            bool ocpp16 = subProtocol == "ocpp1.6";
            if (!ocpp16 && !IsOCPP2(subProtocol))
            {
                Log.Logger.Error($"Unsupported subprotocol {subProtocol} of charge point {chargepointName}.");
                return null;
            }

            string messageId = (ocppMessage.Count > 1) && (ocppMessage[1].Type == JTokenType.String) ? (string)ocppMessage[1] : null;

            switch ((int)ocppMessage[0])
            {
                case 2: // CALL

                    if ((messageId == null) || (ocppMessage.Count < 4) || (ocppMessage[2].Type != JTokenType.String) || (ocppMessage[3].Type != JTokenType.Object))
                    {
                        Log.Logger.Error($"Invalid request received from charge point {chargepointName}: {ocppMessage.ToString(Formatting.None)}");
                        return (messageId == null) ? null : BuildCallError(messageId, ocpp16 ? "FormationViolation" : "FormatViolation", "The CALL frame is malformed.");
                    }

                    return ocpp16
                        ? await OCPP16Processor.ProcessRequestPayloadAsync(chargepointName, messageId, (string)ocppMessage[2], ocppMessage[3].ToString(Formatting.None)).ConfigureAwait(false)
                        : await OCPP21Processor.ProcessRequestPayloadAsync(chargepointName, messageId, (string)ocppMessage[2], ocppMessage[3].ToString(Formatting.None)).ConfigureAwait(false);

                case 3: // CALLRESULT [3, messageId, payload]

                    if ((messageId == null) || (ocppMessage.Count < 3))
                    {
                        Log.Logger.Error($"Invalid response received from charge point {chargepointName}: {ocppMessage.ToString(Formatting.None)}");
                        return null;
                    }

                    Log.Logger.Information($"Response from charge point {chargepointName}: {ocppMessage[2].ToString(Formatting.None)}");
                    CompleteCall(messageId, OCPPCallResult.Succeeded(ocppMessage[2].ToString(Formatting.None)));
                    return null;

                case 4: // CALLERROR [4, messageId, errorCode, errorDescription, errorDetails]

                    Log.Logger.Error($"Error from charge point {chargepointName}: {ocppMessage.ToString(Formatting.None)}");

                    if (messageId != null)
                    {
                        string errorCode = (ocppMessage.Count > 2) ? ocppMessage[2].ToString() : "GenericError";
                        string errorDescription = (ocppMessage.Count > 3) ? ocppMessage[3].ToString() : string.Empty;
                        CompleteCall(messageId, OCPPCallResult.CallError(errorCode, errorDescription));
                    }

                    return null;

                case 6: // SEND (OCPP 2.1), processed like a CALL but not answered

                    if ((subProtocol == "ocpp2.1") && (messageId != null) && (ocppMessage.Count >= 4) && (ocppMessage[2].Type == JTokenType.String) && (ocppMessage[3].Type == JTokenType.Object))
                    {
                        await OCPP21Processor.ProcessRequestPayloadAsync(chargepointName, messageId, (string)ocppMessage[2], ocppMessage[3].ToString(Formatting.None)).ConfigureAwait(false);
                    }

                    return null;

                default:

                    Log.Logger.Error($"Unknown message type received from charge point {chargepointName}: {ocppMessage.ToString(Formatting.None)}");
                    return null;
            }
        }

        private async Task<string> ReceiveDataFromWebSocketAsync(WebSocket webSocket, string chargepointName)
        {
            try
            {
                ArraySegment<byte> data = new ArraySegment<byte>(new byte[1024]);
                WebSocketReceiveResult result;
                string payloadString = string.Empty;

                do
                {
                    result = await webSocket.ReceiveAsync(data, CancellationToken.None).ConfigureAwait(false);

                    // client sent close frame
                    if (result.CloseStatus.HasValue)
                    {
                        if (webSocket != _connectedChargePoints[chargepointName].WebSocket)
                        {
                            if (webSocket.State != WebSocketState.CloseReceived)
                            {
                                await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "New websocket request received for this charge point", CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            await RemoveWebSocketAsync(chargepointName, webSocket).ConfigureAwait(false);
                        }

                        return null;
                    }

                    // append received data
                    payloadString += Encoding.UTF8.GetString(data.Array, 0, result.Count);

                } while (!result.EndOfMessage);

                return payloadString;
            }
            catch (WebSocketException websocex)
            {
                if (webSocket != _connectedChargePoints[chargepointName].WebSocket)
                {
                    Log.Logger.Error($"WebsocketException occured in the old socket while receiving payload from charge point {chargepointName}. Error : {websocex.Message}");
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
