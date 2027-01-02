namespace Opc.Ua.Edge.Translator.PubSub
{
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Text.Json;

    /// <summary>
    /// The commands of UA Cloud Publisher, which control what is published. Everything in the WoT
    /// files is published to begin with, so these pause nodes and resume them.
    /// </summary>
    internal sealed class ManagementCommands
    {
        /// <summary>The largest status a response carries, so that the response fits into 128 KiB.</summary>
        internal const int MaxStatusLength = (128 * 1024) - 256;

        private const string CroppedMessage = "Results have been cropped due to message size limitations!";

        private static readonly TimeSpan s_maxAge = TimeSpan.FromSeconds(15);

        private readonly IPubSubDataSource _source;
        private readonly PausedNodes _paused;
        private readonly Func<Publisher> _publisher;
        private readonly ControlDiagnostics _diagnostics;

        public ManagementCommands(IPubSubDataSource source, PausedNodes paused, Func<Publisher> publisher, ControlDiagnostics diagnostics)
        {
            _source = source;
            _paused = paused;
            _publisher = publisher;
            _diagnostics = diagnostics;
        }

        /// <summary>
        /// Finds the command a message holds: its Command property or, as with Azure IoT Hub
        /// direct methods, the last segment of the topic. Returns null when there is none.
        /// </summary>
        public static string FindCommand(string topic, JsonElement message)
        {
            if (GetProperty(message, "Command") is { ValueKind: JsonValueKind.String } command)
            {
                return command.GetString();
            }

            int query = topic.IndexOf('?', StringComparison.Ordinal);
            string last = (query < 0 ? topic : topic[..query]).TrimEnd('/').Split('/', '.')[^1];
            return IsKnown(last) ? last : null;
        }

        /// <summary>Executes a command. Returns null when it is outdated and gets no response.</summary>
        public (string Response, bool Success)? Handle(string command, JsonElement message, DateTime? sentAt)
        {
            DateTime? created = GetProperty(message, "TimeStamp") is { ValueKind: JsonValueKind.String } time && time.TryGetDateTime(out DateTime parsed)
                ? parsed.ToUniversalTime()
                : sentAt;
            if (created < DateTime.UtcNow - s_maxAge)
            {
                Log.Logger.Warning("The command {Command} was discarded because it is outdated: it was sent at {Timestamp}.", command, created);
                _diagnostics.CountDiscarded();
                return null;
            }

            bool success = true;
            string status;
            string summary;
            try
            {
                if (command.Equals("GetInfo", StringComparison.OrdinalIgnoreCase) && _publisher() is Publisher publisher)
                {
                    status = GetInfo(publisher);
                    summary = "Diagnostics";
                }
                else
                {
                    List<string> results = Execute(command, message);
                    status = Crop(results);
                    summary = results.Count == 1 ? results[0] : $"{results.Count} results";
                }
            }
            catch (Exception ex)
            {
                success = false;
                status = Crop([ex.Message]);
                summary = ex.Message;
            }

            Log.Logger.Information("Control: command {Command} {Outcome}.", command, success ? "succeeded" : "failed");
            _diagnostics.Record(command, string.Empty, summary, success);

            string correlationId = GetProperty(message, "CorrelationId") is { ValueKind: JsonValueKind.String } id ? id.GetString() : null;
            return (JsonSerializer.Serialize(new { CorrelationId = correlationId, TimeStamp = DateTime.UtcNow, Success = success, Status = status }), success);
        }

        internal static string Crop(List<string> results)
        {
            string status = JsonSerializer.Serialize(results);
            if (Encoding.UTF8.GetByteCount(status) <= MaxStatusLength)
            {
                return status;
            }

            int count = results.Count;
            do
            {
                count /= 2;
                status = JsonSerializer.Serialize(results.Take(count).Append(CroppedMessage));
            }
            while (Encoding.UTF8.GetByteCount(status) > MaxStatusLength);
            return status;
        }

        private static bool IsKnown(string command) =>
            command.ToUpperInvariant() is "PUBLISHNODES" or "UNPUBLISHNODES" or "UNPUBLISHALLNODES" or "GETPUBLISHEDNODES" or "GETINFO";

        private static JsonElement? GetProperty(JsonElement element, string name)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        return property.Value;
                    }
                }
            }

            return null;
        }

        private List<string> Execute(string command, JsonElement message)
        {
            switch (command.ToUpperInvariant())
            {
                case "PUBLISHNODES":
                    List<string> resumed = GetNodes(message);
                    if (resumed.Count == 0)
                    {
                        _paused.ResumeAll();
                        return ["Publishing all nodes was successful."];
                    }

                    _paused.Resume(resumed);
                    return resumed.Select(n => $"Publishing node {n} was successful.").ToList();

                case "UNPUBLISHNODES":
                    List<string> paused = GetNodes(message);
                    if (paused.Count == 0)
                    {
                        throw new ArgumentException("The command names no nodes.");
                    }

                    _paused.Pause(paused);
                    return paused.Select(n => $"Unpublishing node {n} was successful.").ToList();

                case "UNPUBLISHALLNODES":
                    _paused.Pause(_source.GetPublishableNodes());
                    return ["Unpublishing all nodes was successful."];

                case "GETPUBLISHEDNODES":
                    return _publisher() == null ? [] : _source.GetPublishableNodes().Where(n => !_paused.Contains(n)).ToList();

                case "GETINFO":
                    return ["Publishing is not enabled."];

                default:
                    throw new NotSupportedException($"The command {command} is not supported.");
            }
        }

        // OpcEvents name the asset whose events are published.
        private List<string> GetNodes(JsonElement message)
        {
            var nodes = new List<string>();
            foreach ((string list, string id) in new[] { ("OpcNodes", "Id"), ("OpcEvents", "ExpandedNodeId") })
            {
                if (GetProperty(message, list) is { ValueKind: JsonValueKind.Array } entries)
                {
                    foreach (JsonElement entry in entries.EnumerateArray())
                    {
                        string node = (GetProperty(entry, id) ?? GetProperty(entry, "Id") ?? GetProperty(entry, "ExpandedNodeId")) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
                        nodes.Add(PublishedNodeId.Normalize(node, _source.MessageContext.NamespaceUris));
                    }
                }
            }

            return nodes;
        }

        // The same object UA Cloud Publisher answers with. Its names differ from those of the
        // published diagnostics.
        private static string GetInfo(Publisher publisher)
        {
            PublisherDiagnostics diagnostics = publisher.Diagnostics;
            PublishedSources sources = publisher.CountSources();
            return JsonSerializer.Serialize(new
            {
                PublisherStartTime = diagnostics.StartedAt,
                publisher.ConnectedToBroker,
                publisher.ConnectedToAltBroker,
                ConnectedToCloudStorage = false,
                NumberOfOpcSessionsConnected = sources.Assets,
                NumberOfOpcSubscriptionsConnected = sources.PollingGroups,
                NumberOfOpcMonitoredItemsMonitored = sources.Nodes,
                MonitoredItemsQueueCount = publisher.QueueCount,
                EnqueueCount = diagnostics.Enqueued,
                EnqueueFailureCount = diagnostics.EnqueueFailures,
                NumberOfEvents = diagnostics.Events,
                MissedSendIntervalCount = diagnostics.MissedSendIntervals,
                TooLargeCount = diagnostics.TooLarge,
                diagnostics.SentBytes,
                diagnostics.SentMessages,
                SentLastTime = diagnostics.LastSentAt ?? diagnostics.StartedAt,
                FailedMessages = diagnostics.SendFailures,
                AverageMessageLatency = (long)diagnostics.AverageLatency,
                AverageNotificationsInBrokerMessage = (long)diagnostics.AverageValuesPerMessage,
                StoredMessagesCount = publisher.Store.Count
            });
        }
    }
}
