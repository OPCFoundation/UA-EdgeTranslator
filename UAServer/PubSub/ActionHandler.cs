namespace Opc.Ua.Edge.Translator.PubSub
{
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>The operation an action request asks for.</summary>
    public enum ActionTarget
    {
        Read = 1,
        HistoricalRead = 2,
        Write = 3,
        MethodCall = 4
    }

    /// <summary>The JSON ActionRequest and ActionResponse network message of OPC UA PubSub.</summary>
    internal sealed class ActionNetworkMessage
    {
        public const string RequestType = "ua-action-request";
        public const string ResponseType = "ua-action-response";

        public string MessageId { get; set; }

        public string MessageType { get; set; }

        public string PublisherId { get; set; }

        public DateTime? Timestamp { get; set; }

        /// <summary>The topic the response is to be sent to.</summary>
        public string ResponseAddress { get; set; }

        public byte[] CorrelationData { get; set; }

        public string RequestorId { get; set; }

        /// <summary>Milliseconds after which the requestor no longer waits for the response.</summary>
        public double? TimeoutHint { get; set; }

        public List<ActionDataSetMessage> Messages { get; set; }
    }

    internal sealed class ActionDataSetMessage
    {
        public const int StateDone = 2;

        public ushort DataSetWriterId { get; set; }

        public ushort ActionTargetId { get; set; }

        public string MessageType { get; set; }

        public ushort RequestId { get; set; }

        public DateTime? Timestamp { get; set; }

        public int? ActionState { get; set; }

        public uint? Status { get; set; }

        public JsonElement? Payload { get; set; }
    }

    /// <summary>
    /// Executes OPC UA PubSub action requests on the translator's nodes, in the message format
    /// of UA Cloud Commander.
    /// </summary>
    internal sealed class ActionHandler
    {
        private static readonly TimeSpan s_defaultTimeout = TimeSpan.FromSeconds(15);

        private static readonly JsonSerializerOptions s_json = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private readonly IPubSubDataSource _source;
        private readonly string _publisherName;
        private readonly ControlDiagnostics _diagnostics;

        public ActionHandler(IPubSubDataSource source, string publisherName, ControlDiagnostics diagnostics)
        {
            _source = source;
            _publisherName = publisherName;
            _diagnostics = diagnostics;
        }

        /// <summary>
        /// Executes a request. Returns the response and the topic it asks for (null when it does
        /// not name one), or null when the request is outdated or invalid and gets no response.
        /// </summary>
        public async Task<(string Response, string ResponseAddress)?> HandleAsync(JsonElement message, DateTime? sentAt, CancellationToken cancellationToken)
        {
            ActionNetworkMessage request;
            try
            {
                request = message.Deserialize<ActionNetworkMessage>(s_json);
            }
            catch (JsonException ex)
            {
                Log.Logger.Warning("An action request was discarded because it is not valid: {Reason}", ex.Message);
                _diagnostics.CountDiscarded();
                return null;
            }

            TimeSpan timeout = request.TimeoutHint is > 0 and < int.MaxValue ? TimeSpan.FromMilliseconds(request.TimeoutHint.Value) : s_defaultTimeout;
            DateTime? created = request.Timestamp?.ToUniversalTime() ?? sentAt;
            if (created < DateTime.UtcNow - timeout)
            {
                Log.Logger.Warning("An action request was discarded because it is outdated: it was sent at {Timestamp}.", created);
                _diagnostics.CountDiscarded();
                return null;
            }

            var response = new ActionNetworkMessage
            {
                MessageId = Guid.NewGuid().ToString(),
                MessageType = ActionNetworkMessage.ResponseType,
                PublisherId = _publisherName,
                CorrelationData = request.CorrelationData,
                RequestorId = request.RequestorId,
                Messages = []
            };

            foreach (ActionDataSetMessage action in request.Messages ?? [])
            {
                if (action != null)
                {
                    response.Messages.Add(await ExecuteAsync(action, timeout, cancellationToken).ConfigureAwait(false));
                }
            }

            response.Timestamp = DateTime.UtcNow;
            return (JsonSerializer.Serialize(response, s_json), string.IsNullOrWhiteSpace(request.ResponseAddress) ? null : request.ResponseAddress);
        }

        private async Task<ActionDataSetMessage> ExecuteAsync(ActionDataSetMessage action, TimeSpan timeout, CancellationToken cancellationToken)
        {
            StatusCode status = StatusCodes.Good;
            Dictionary<string, string> payload;
            string target = string.Empty;
            try
            {
                using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limited.CancelAfter(timeout);
                using var decoder = new JsonDecoder(
                    action.Payload is { ValueKind: JsonValueKind.Object } parameters ? UpdateVariants(parameters) : "{}",
                    _source.MessageContext);
                target = decoder.ReadString(action.ActionTargetId == (int)ActionTarget.MethodCall ? "MethodNodeId" : "NodeId") ?? string.Empty;
                string result = await ExecuteAsync((ActionTarget)action.ActionTargetId, target, decoder, limited.Token).ConfigureAwait(false);
                payload = new Dictionary<string, string> { ["Result"] = result };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                status = StatusCodes.BadTimeout;
                payload = new Dictionary<string, string> { ["Error"] = "The operation did not complete in time." };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                status = ex is ServiceResultException failure ? failure.StatusCode : (StatusCode)StatusCodes.Bad;
                payload = new Dictionary<string, string> { ["Error"] = ex.Message };
            }

            string command = Enum.IsDefined((ActionTarget)action.ActionTargetId) ? ((ActionTarget)action.ActionTargetId).ToString() : $"Action {action.ActionTargetId}";
            bool succeeded = !StatusCode.IsBad(status);
            Log.Logger.Information("Control: {Command} of {Target} ended with {Status}.", command, target, status);
            _diagnostics.Record(command, target, succeeded ? status.ToString() : payload.GetValueOrDefault("Error"), succeeded);

            return new ActionDataSetMessage
            {
                DataSetWriterId = Math.Max((ushort)1, action.DataSetWriterId),
                ActionTargetId = action.ActionTargetId,
                MessageType = ActionNetworkMessage.ResponseType,
                RequestId = action.RequestId,
                Timestamp = DateTime.UtcNow,
                ActionState = ActionDataSetMessage.StateDone,
                Status = status.Code,
                Payload = JsonSerializer.SerializeToElement(payload, s_json)
            };
        }

        // UA Cloud Commander documents values as {"Type":…,"Body":…}, which was the encoding
        // before OPC UA 1.05. The decoder would take these for null without telling.
        // It also accepts 64-bit integers only as text, but most senders write a number.
        private static string UpdateVariants(JsonElement payload)
        {
            JsonObject parameters = JsonObject.Create(payload);
            IEnumerable<JsonNode> variants = parameters["Arguments"] is JsonArray arguments ? [parameters["ValueToWrite"], .. arguments] : [parameters["ValueToWrite"]];
            foreach (JsonObject variant in variants.OfType<JsonObject>().ToList())
            {
                if (variant.ContainsKey("Type") && !variant.ContainsKey("UaType"))
                {
                    variant["UaType"] = variant["Type"]?.DeepClone();
                    variant["Value"] = variant["Body"]?.DeepClone();
                    variant.Remove("Type");
                    variant.Remove("Body");
                }

                if (variant["UaType"]?.ToJsonString() is "8" or "9")
                {
                    if (variant["Value"] is JsonArray elements)
                    {
                        variant["Value"] = new JsonArray([.. elements.Select(ToText)]);
                    }
                    else
                    {
                        variant["Value"] = ToText(variant["Value"]);
                    }
                }
            }

            return parameters.ToJsonString();

            static JsonNode ToText(JsonNode number) => number?.GetValueKind() == JsonValueKind.Number ? number.ToJsonString() : number?.DeepClone();
        }

        private async Task<string> ExecuteAsync(ActionTarget action, string target, JsonDecoder parameters, CancellationToken cancellationToken)
        {
            NodeId Resolve(string nodeId) => PublishedNodeId.Resolve(nodeId, _source.MessageContext.NamespaceUris);

            switch (action)
            {
                case ActionTarget.Read:
                    DataValue current = await _source.ReadAsync(Resolve(target), cancellationToken).ConfigureAwait(false);
                    return StatusCode.IsBad(current.StatusCode)
                        ? throw new ServiceResultException(current.StatusCode, $"The value cannot be read: {current.StatusCode}")
                        : current.WrappedValue.ToString();

                case ActionTarget.HistoricalRead:
                    IReadOnlyList<DataValue> history = await _source.ReadHistoryAsync(
                        Resolve(target),
                        (DateTime)parameters.ReadDateTime("StartTime"),
                        (DateTime)parameters.ReadDateTime("EndTime"),
                        cancellationToken).ConfigureAwait(false);
                    return string.Join(',', history.Select(v => $"{((DateTime)v.SourceTimestamp).ToString("o", CultureInfo.InvariantCulture)}={v.WrappedValue}"));

                case ActionTarget.Write:
                    Variant value = parameters.ReadVariant("ValueToWrite");
                    if (value.IsNull)
                    {
                        throw new ServiceResultException(StatusCodes.BadInvalidArgument, "ValueToWrite is missing or not a valid value.");
                    }

                    await _source.WriteAsync(Resolve(target), value, cancellationToken).ConfigureAwait(false);
                    return string.Empty;

                case ActionTarget.MethodCall:
                    string parent = parameters.ReadString("ParentNodeId");
                    IReadOnlyList<Variant> outputs = await _source.CallAsync(
                        string.IsNullOrWhiteSpace(parent) ? NodeId.Null : Resolve(parent),
                        Resolve(target),
                        parameters.ReadVariantArray("Arguments").ToArray() ?? [],
                        cancellationToken).ConfigureAwait(false);
                    return string.Join(',', outputs.Select(v => v.ToString()));

                default:
                    throw new ServiceResultException(StatusCodes.BadNotSupported, $"Action target {(int)action} is not supported.");
            }
        }
    }
}
