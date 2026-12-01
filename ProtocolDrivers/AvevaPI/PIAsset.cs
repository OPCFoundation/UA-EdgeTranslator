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
    using System.Linq;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Text;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// An asset served by the AVEVA PI Web API. Besides the current value of a tag it exposes the
    /// PI Data Archive history of stream tags (PI points and AF attributes) through <see cref="IHistoricalAsset"/>.
    /// </summary>
    public class PIAsset : IHistoricalAsset
    {
        /// <summary>
        /// The default number of values requested per PI Web API call. PI Web API silently truncates
        /// at maxCount, and the server caps every call at MaxReturnedItemsPerCall (150000 by default).
        /// </summary>
        public const int DefaultMaxValuesPerCall = 10000;

        // Times passed per interpolatedattimes call; each one is a query parameter of the URL.
        private const int TimesPerCall = 100;

        private static readonly Regex s_streamAddress = new(@"^streams/([^/?]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly TimeSpan s_cacheTtl = TimeSpan.FromHours(12);

        private readonly HttpClient _client;

        // Cache AF/PI path -> WebId to avoid repeated lookups
        private readonly ConcurrentDictionary<string, (string WebId, DateTimeOffset Expires)> _webIdCache = new();

        // WebId -> history capabilities; null for streams without history (static AF attributes).
        private readonly ConcurrentDictionary<string, AssetHistoryCapabilities> _capabilities = new();

        private string _baseUrl = string.Empty;

        public PIAsset()
            : this(new HttpClientHandler())
        {
        }

        /// <summary>Creates an asset that sends its PI Web API requests through <paramref name="handler"/>.</summary>
        public PIAsset(HttpMessageHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            _client = new HttpClient(handler, disposeHandler: true);
        }

        public bool IsConnected { get; private set; }

        /// <summary>The maximum number of values requested per PI Web API call; see <see cref="DefaultMaxValuesPerCall"/>.</summary>
        public int MaxValuesPerCall { get; set; } = DefaultMaxValuesPerCall;

        private int Cap => Math.Max(1, MaxValuesPerCall);

        public string GetRemoteEndpoint()
        {
            return _baseUrl;
        }

        public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            try
            {
                _baseUrl = ResolveBaseUrl(_baseUrl, ipAddress, port);

                ApplyAuthFromEnvironment(_client);

                // PI Web API may not support HEAD everywhere; try HEAD then fall back to GET
                // (the root usually returns a JSON document with links).
                using var head = new HttpRequestMessage(HttpMethod.Head, _baseUrl);
                using HttpResponseMessage headResponse = await _client.SendAsync(head, cancellationToken).ConfigureAwait(false);
                if (!headResponse.IsSuccessStatusCode)
                {
                    using HttpResponseMessage getResponse = await _client.GetAsync(_baseUrl, cancellationToken).ConfigureAwait(false);
                    getResponse.EnsureSuccessStatusCode();
                }

                IsConnected = true;
                Log.Logger.Information("Connected to PI Web API endpoint at " + _baseUrl);
            }
            catch (Exception ex)
            {
                IsConnected = false;
                Log.Logger.Error(ex, ex.Message);
                throw;
            }
        }

        /// <summary>
        /// Resolves the PI Web API base URL for <see cref="ConnectAsync"/>. PIProtocolDriver passes the full
        /// base URL (such as <c>https://pi.example.com/piwebapi</c>) with a port of 0, while the host's
        /// reconnect logic passes only the host and port parsed from <see cref="GetRemoteEndpoint"/>;
        /// in that case the scheme and path of the <paramref name="currentBaseUrl"/> are kept.
        /// </summary>
        public static string ResolveBaseUrl(string currentBaseUrl, string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                throw new ArgumentException("A PI Web API host or base URL is required.", nameof(host));
            }

            host = host.Trim();
            if (Uri.TryCreate(host, UriKind.Absolute, out Uri url)
                && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps))
            {
                if (port > 0)
                {
                    url = new UriBuilder(url) { Port = port }.Uri;
                }

                return url.AbsoluteUri.TrimEnd('/');
            }

            if (Uri.TryCreate(currentBaseUrl, UriKind.Absolute, out Uri current)
                && (current.Scheme == Uri.UriSchemeHttp || current.Scheme == Uri.UriSchemeHttps))
            {
                var builder = new UriBuilder(current) { Host = host };
                if (port > 0)
                {
                    builder.Port = port;
                }

                return builder.Uri.AbsoluteUri.TrimEnd('/');
            }

            string authority = port > 0 ? $"{host}:{port.ToString(CultureInfo.InvariantCulture)}" : host;
            return $"https://{authority}/piwebapi";
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _client.Dispose();
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Reads the tag. A PI timed value (such as <c>streams/{webId}/value</c>) comes back as an
        /// <see cref="AssetValue"/> carrying its quality and timestamp; other JSON documents as their text.
        /// </summary>
        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            (uint status, string relativeUrl) = await ResolveReadRelativeUrlAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (relativeUrl == null)
            {
                return new AssetValue(null, status);
            }

            PIResponse response = await SendAsync(HttpMethod.Get, relativeUrl, null, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(response.Status))
            {
                return new AssetValue(null, response.Status);
            }

            try
            {
                return ToReadValue(response.Content, tag.Type);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or JsonException)
            {
                Log.Logger.Warning("PI Web API value of tag {Tag} does not convert to {Type}: {Message}", tag.Name, tag.Type, ex.Message);
                return new AssetValue(null, StatusCodes.BadTypeMismatch.Code);
            }
        }

        /// <summary>Writes the current value of the tag: POST streams/{webId}/value with the timestamp "*" (now).</summary>
        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                throw new InvalidOperationException($"PI address '{tag.Address}' does not name a writable stream (0x{status:X8}).");
            }

            JObject body = PIHistoryMapping.ToTimedValue("*", ConvertForWrite(value, tag.Type));
            PIResponse response = await SendAsync(HttpMethod.Post, $"streams/{Escape(webId)}/value", body, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(response.Status))
            {
                throw new InvalidOperationException($"Writing PI stream {webId} failed (0x{response.Status:X8}).");
            }
        }

        public async Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            try
            {
                // PI Web API doesn't have a universal "action" concept like generic HTTP endpoints,
                // but we keep the same pattern: POST to {Base}/{ActionName}.
                string actionName = method.BrowseName.Name;
                string body = inputArgs != null && inputArgs.Count > 0 ? inputArgs[0]?.ToString() ?? string.Empty : string.Empty;

                using var request = new HttpRequestMessage(HttpMethod.Post, Url(actionName))
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                string result = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return AssetActionResult.FromOutputs(result, new List<object> { result });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Error(ex, ex.Message);
                return AssetActionResult.FromOutputs(null, null);
            }
        }

        /// <summary>
        /// Stream tags (PI points and AF attributes) have history. A PI point, or an AF attribute with the
        /// "PI Point" data reference, is archived: it is historizing and its history can be updated.
        /// An attribute with another data reference (such as a formula) has computed, read-only history;
        /// a static attribute, and addresses that are not streams, have none.
        /// </summary>
        public async Task<AssetHistoryCapabilities> GetHistoryCapabilitiesAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                if (status != StatusCodes.BadHistoryOperationUnsupported.Code)
                {
                    Log.Logger.Warning("PI tag {Tag} has no history: its address does not resolve (0x{Status:X8}).", tag.Name, status);
                }

                return null;
            }

            if (_capabilities.TryGetValue(webId, out AssetHistoryCapabilities cached))
            {
                return cached;
            }

            AssetHistoryCapabilities capabilities;
            PIResponse attribute = await SendAsync(HttpMethod.Get, $"attributes/{Escape(webId)}", null, cancellationToken, logFailure: false).ConfigureAwait(false);
            if (!StatusCode.IsBad(attribute.Status))
            {
                JToken json = TryParse(attribute.Content);
                string dataReference = json?["DataReferencePlugIn"]?.ToString();
                capabilities = string.IsNullOrWhiteSpace(dataReference)
                    ? null
                    : Capabilities(string.Equals(dataReference, "PI Point", StringComparison.OrdinalIgnoreCase), IsStepped(json), dataReference);
            }
            else if (attribute.Status == StatusCodes.BadNodeIdUnknown.Code || attribute.Status == StatusCodes.BadInvalidArgument.Code)
            {
                // Not an AF attribute: a PI point is archived.
                PIResponse point = await SendAsync(HttpMethod.Get, $"points/{Escape(webId)}", null, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(point.Status))
                {
                    Log.Logger.Warning("PI tag {Tag} has no history: stream {WebId} is neither an AF attribute nor a PI point (0x{Status:X8}).", tag.Name, webId, point.Status);
                    return null;
                }

                capabilities = Capabilities(true, IsStepped(TryParse(point.Content)), "PI Point");
            }
            else
            {
                Log.Logger.Warning("Reading the history capabilities of PI tag {Tag} failed (0x{Status:X8}).", tag.Name, attribute.Status);
                return null;
            }

            _capabilities[webId] = capabilities;
            return capabilities;
        }

        /// <summary>Reads recorded values: GET streams/{webId}/recorded. Without a start time the read runs backward from the end time.</summary>
        public async Task<AssetHistoryReadResult<AssetValue>> ReadRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, bool returnBounds, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                return new AssetHistoryReadResult<AssetValue>(status, null);
            }

            // PI returns values in descending order when the end time is earlier than the start time.
            string from;
            string to;
            if (startTime.HasValue)
            {
                from = PIHistoryMapping.FormatTime(startTime.Value);
                to = endTime.HasValue ? PIHistoryMapping.FormatTime(endTime.Value) : "*";
            }
            else
            {
                from = endTime.HasValue ? PIHistoryMapping.FormatTime(endTime.Value) : "*";
                to = PIHistoryMapping.Epoch;
            }

            int maxCount = maxValues == 0 || maxValues > Cap ? Cap : (int)maxValues;
            string url = $"streams/{Escape(webId)}/recorded?startTime={Escape(from)}&endTime={Escape(to)}"
                + $"&boundaryType={(returnBounds ? "Outside" : "Inside")}&maxCount={maxCount}";

            (uint readStatus, List<JObject> items) = await GetItemsAsync(url, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(readStatus))
            {
                return new AssetHistoryReadResult<AssetValue>(readStatus, null);
            }

            List<AssetValue> values = items.Select(item => PIHistoryMapping.ToAssetValue(item, tag.Type)).ToList();
            return new AssetHistoryReadResult<AssetValue>(NoDataIfEmpty(values.Count), values, values.Count >= maxCount);
        }

        /// <summary>PI Web API does not expose the audit trail of archive edits.</summary>
        public Task<AssetHistoryReadResult<AssetModifiedValue>> ReadModifiedAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new AssetHistoryReadResult<AssetModifiedValue>(StatusCodes.BadHistoryOperationUnsupported.Code, null));
        }

        /// <summary>
        /// Reads aggregates: GET streams/{webId}/summary for the summary aggregates, and
        /// GET streams/{webId}/interpolated for Interpolative. Intervals are aligned to the start time,
        /// timestamped with their start, and limited to <see cref="MaxValuesPerCall"/> per call.
        /// </summary>
        public async Task<AssetHistoryReadResult<AssetValue>> ReadProcessedAsync(AssetTag tag, DateTime startTime, DateTime endTime, TimeSpan processingInterval, string aggregate, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            bool interpolative = aggregate == PIHistoryMapping.Interpolative;
            string summaryType = null;
            string calculationBasis = null;
            if (!interpolative && !PIHistoryMapping.TryGetSummary(aggregate, out summaryType, out calculationBasis))
            {
                return new AssetHistoryReadResult<AssetValue>(StatusCodes.BadAggregateNotSupported.Code, null);
            }

            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                return new AssetHistoryReadResult<AssetValue>(status, null);
            }

            DateTime start = PIHistoryMapping.ToUtc(startTime);
            DateTime end = PIHistoryMapping.ToUtc(endTime);
            if (start == end)
            {
                return new AssetHistoryReadResult<AssetValue>(StatusCodes.GoodNoData.Code, null);
            }

            bool backward = start > end;
            TimeSpan range = backward ? start - end : end - start;

            // A processing interval of 0 is one interval spanning the whole range.
            TimeSpan interval = processingInterval > TimeSpan.Zero ? processingInterval : range;
            long count = (range.Ticks + interval.Ticks - 1) / interval.Ticks;
            bool moreData = count > Cap;
            if (moreData)
            {
                count = Cap;
            }

            uint readStatus;
            List<AssetValue> values;
            if (interpolative)
            {
                (readStatus, values) = await InterpolativeAsync(webId, start, interval, count, backward, tag.Type, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                string valueType = SummaryValueType(aggregate, tag.Type);
                (readStatus, values) = await SummariesAsync(webId, start, end, interval, count, backward, moreData, summaryType, calculationBasis, valueType, cancellationToken).ConfigureAwait(false);
            }

            if (StatusCode.IsBad(readStatus))
            {
                return new AssetHistoryReadResult<AssetValue>(readStatus, null);
            }

            return new AssetHistoryReadResult<AssetValue>(NoDataIfEmpty(values.Count), values, moreData);
        }

        /// <summary>Reads interpolated values at the times: GET streams/{webId}/interpolatedattimes, in the order of the requested times.</summary>
        public async Task<AssetHistoryReadResult<AssetValue>> ReadAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            IReadOnlyList<DateTime> times = timestamps ?? Array.Empty<DateTime>();
            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                return new AssetHistoryReadResult<AssetValue>(status, null);
            }

            (uint readStatus, AssetValue[] values) = await ReadAtTimesAsync(webId, times, tag.Type, cancellationToken).ConfigureAwait(false);
            return StatusCode.IsBad(readStatus)
                ? new AssetHistoryReadResult<AssetValue>(readStatus, null)
                : new AssetHistoryReadResult<AssetValue>(StatusCodes.Good.Code, values);
        }

        /// <summary>
        /// Inserts or replaces archive values one at a time: POST streams/{webId}/value with the
        /// updateOption NoReplace (Insert), ReplaceOnly (Replace) or Replace (InsertReplace), never buffered.
        /// Whether a value exists is checked first, because PI ignores NoReplace and ReplaceOnly silently.
        /// </summary>
        public async Task<IReadOnlyList<uint>> UpdateAsync(AssetTag tag, AssetHistoryUpdateType updateType, IReadOnlyList<AssetValue> values, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            IReadOnlyList<AssetValue> updates = values ?? Array.Empty<AssetValue>();
            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                return Enumerable.Repeat(status, updates.Count).ToArray();
            }

            var results = new uint[updates.Count];
            for (int i = 0; i < updates.Count; i++)
            {
                AssetValue value = updates[i];
                if (value?.SourceTimestamp is not DateTime timestamp)
                {
                    results[i] = StatusCodes.BadInvalidTimestamp.Code;
                    continue;
                }

                if (StatusCode.IsBad(value.StatusCode))
                {
                    // PI archives bad values as system digital states, which OPC UA cannot name.
                    results[i] = StatusCodes.BadNotSupported.Code;
                    continue;
                }

                (uint existsStatus, JObject existing) = await RecordedAtAsync(webId, timestamp, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(existsStatus))
                {
                    results[i] = existsStatus;
                    continue;
                }

                bool exists = existing != null;
                (string updateOption, uint outcome) = updateType switch
                {
                    AssetHistoryUpdateType.Insert => exists
                        ? (null, StatusCodes.BadEntryExists.Code)
                        : ("NoReplace", StatusCodes.GoodEntryInserted.Code),
                    AssetHistoryUpdateType.Replace => exists
                        ? ("ReplaceOnly", StatusCodes.GoodEntryReplaced.Code)
                        : (null, StatusCodes.BadNoEntryExists.Code),
                    _ => ("Replace", exists ? StatusCodes.GoodEntryReplaced.Code : StatusCodes.GoodEntryInserted.Code)
                };

                if (updateOption == null)
                {
                    results[i] = outcome;
                    continue;
                }

                JObject body = PIHistoryMapping.ToTimedValue(
                    PIHistoryMapping.FormatTime(timestamp),
                    ConvertForWrite(value.Value, tag.Type),
                    StatusCode.IsUncertain(value.StatusCode));
                PIResponse response = await SendAsync(HttpMethod.Post, UpdateUrl($"streams/{Escape(webId)}/value", updateOption), body, cancellationToken).ConfigureAwait(false);
                results[i] = StatusCode.IsBad(response.Status) ? response.Status : outcome;
            }

            return results;
        }

        /// <summary>Deletes the recorded values in the range, a page at a time: POST streams/{webId}/recorded with updateOption Remove.</summary>
        public async Task<uint> DeleteRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                return status;
            }

            DateTime? first = startTime;
            DateTime? last = endTime;
            if (first.HasValue && last.HasValue && first > last)
            {
                (first, last) = (last, first);
            }

            string from = first.HasValue ? PIHistoryMapping.FormatTime(first.Value) : PIHistoryMapping.Epoch;
            string to = last.HasValue ? PIHistoryMapping.FormatTime(last.Value) : "*";
            string readUrl = $"streams/{Escape(webId)}/recorded?startTime={Escape(from)}&endTime={Escape(to)}&boundaryType=Inside&maxCount={Cap}";

            bool deleted = false;
            string previousFirst = null;
            while (true)
            {
                (uint readStatus, List<JObject> items) = await GetItemsAsync(readUrl, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(readStatus))
                {
                    return readStatus;
                }

                if (items.Count == 0)
                {
                    return deleted ? StatusCodes.Good.Code : StatusCodes.GoodNoData.Code;
                }

                string firstTimestamp = items[0]["Timestamp"]?.ToString();
                if (deleted && firstTimestamp == previousFirst)
                {
                    // The previous page is still there: stop rather than loop forever.
                    Log.Logger.Warning("Deleting the history of PI stream {WebId} did not remove the values at {Timestamp}.", webId, firstTimestamp);
                    return StatusCodes.BadUnexpectedError.Code;
                }

                previousFirst = firstTimestamp;
                var body = new JArray(items.Select(item => new JObject
                {
                    ["Timestamp"] = item["Timestamp"],
                    ["Value"] = item["Value"]
                }));

                PIResponse response = await SendAsync(HttpMethod.Post, UpdateUrl($"streams/{Escape(webId)}/recorded", "Remove"), body, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(response.Status))
                {
                    return response.Status;
                }

                deleted = true;
                if (items.Count < Cap)
                {
                    return StatusCodes.Good.Code;
                }
            }
        }

        /// <summary>Deletes the archive value at each time: POST streams/{webId}/value with updateOption Remove.</summary>
        public async Task<IReadOnlyList<uint>> DeleteAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tag);

            IReadOnlyList<DateTime> times = timestamps ?? Array.Empty<DateTime>();
            (uint status, string webId) = await StreamWebIdAsync(tag.Address, cancellationToken).ConfigureAwait(false);
            if (webId == null)
            {
                return Enumerable.Repeat(status, times.Count).ToArray();
            }

            var results = new uint[times.Count];
            for (int i = 0; i < times.Count; i++)
            {
                (uint existsStatus, JObject existing) = await RecordedAtAsync(webId, times[i], cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(existsStatus))
                {
                    results[i] = existsStatus;
                    continue;
                }

                if (existing == null)
                {
                    results[i] = StatusCodes.BadNoEntryExists.Code;
                    continue;
                }

                var body = new JObject
                {
                    ["Timestamp"] = existing["Timestamp"] ?? PIHistoryMapping.FormatTime(times[i]),
                    ["Value"] = existing["Value"]
                };

                PIResponse response = await SendAsync(HttpMethod.Post, UpdateUrl($"streams/{Escape(webId)}/value", "Remove"), body, cancellationToken).ConfigureAwait(false);
                results[i] = StatusCode.IsBad(response.Status) ? response.Status : StatusCodes.Good.Code;
            }

            return results;
        }

        public void ApplyAuthFromEnvironment(HttpClient client)
        {
            ArgumentNullException.ThrowIfNull(client);

            // Optional (keeps TD simple):
            // PIWEBAPI_AUTH=basic|bearer
            // PIWEBAPI_USERNAME / PIWEBAPI_PASSWORD
            // PIWEBAPI_BEARER_TOKEN
            var mode = (Environment.GetEnvironmentVariable("PIWEBAPI_AUTH") ?? "").Trim().ToLowerInvariant();
            client.DefaultRequestHeaders.Authorization = null;

            if (mode == "basic")
            {
                var user = Environment.GetEnvironmentVariable("PIWEBAPI_USERNAME");
                var pass = Environment.GetEnvironmentVariable("PIWEBAPI_PASSWORD");

                if (string.IsNullOrWhiteSpace(user) || pass == null)
                {
                    throw new Exception("PIWEBAPI_AUTH=basic requires PIWEBAPI_USERNAME and PIWEBAPI_PASSWORD");
                }

                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
            }
            else if (mode == "bearer")
            {
                var token = Environment.GetEnvironmentVariable("PIWEBAPI_BEARER_TOKEN");
                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new Exception("PIWEBAPI_AUTH=bearer requires PIWEBAPI_BEARER_TOKEN");
                }

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        // ---------------------------
        // Helpers
        // ---------------------------

        private AssetHistoryCapabilities Capabilities(bool archived, bool stepped, string definition) => new()
        {
            Historizing = archived,
            ReadModified = false,
            ReadAtTime = true,
            Aggregates = PIHistoryMapping.Aggregates,
            Insert = archived,
            Replace = archived,
            InsertReplace = archived,
            DeleteRaw = archived,
            DeleteAtTime = archived,
            MaxReturnValues = (uint)Cap,
            Stepped = stepped,
            Definition = definition
        };

        private static bool IsStepped(JToken json) => json?["Step"]?.Type == JTokenType.Boolean && json.Value<bool>("Step");

        private static uint NoDataIfEmpty(int count) => count == 0 ? StatusCodes.GoodNoData.Code : StatusCodes.Good.Code;

        // Count is an integer; Minimum, Maximum and Range keep the type of the tag; the other aggregates are doubles.
        private static string SummaryValueType(string aggregate, string tagType) => aggregate switch
        {
            "Count" => "Integer",
            "Minimum" or "Maximum" or "Range" => tagType,
            _ => "Double"
        };

        private static string Escape(string value) => Uri.EscapeDataString(value);

        private static string UpdateUrl(string relativeUrl, string updateOption) =>
            $"{relativeUrl}?updateOption={updateOption}&bufferOption=DoNotBuffer";

        private static object ConvertForWrite(object value, string type)
        {
            if (value is not string text || string.IsNullOrEmpty(type) || type == "String")
            {
                return value;
            }

            try
            {
                return PIHistoryMapping.ConvertValue(new JValue(text), type);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return text;
            }
        }

        private static object ToReadValue(string content, string type)
        {
            if (LooksLikeJson(content))
            {
                // Many PI Web API endpoints return JSON objects. For streams/{webId}/value,
                // the value is in JSON field "Value", with its "Timestamp" and quality flags.
                if (PIHistoryMapping.Parse(content) is JObject item && item.ContainsKey("Value"))
                {
                    return item.ContainsKey("Timestamp")
                        ? PIHistoryMapping.ToAssetValue(item, type)
                        : PIHistoryMapping.ConvertValue(item["Value"], type);
                }

                // If it's JSON but not a "Value" object, return the full JSON string
                return content;
            }

            return PIHistoryMapping.ConvertValue(new JValue((content ?? string.Empty).Trim()), type);
        }

        private static bool LooksLikeJson(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return false;
            }

            content = content.Trim();
            return (content.StartsWith('{') && content.EndsWith('}')) || (content.StartsWith('[') && content.EndsWith(']'));
        }

        private static JToken TryParse(string content)
        {
            try
            {
                return PIHistoryMapping.Parse(content);
            }
            catch (JsonException ex)
            {
                Log.Logger.Warning("PI Web API returned invalid JSON: {Message}", ex.Message);
                return null;
            }
        }

        private string Url(string relativeUrl) => _baseUrl.TrimEnd('/') + "/" + relativeUrl.TrimStart('/');

        private async Task<PIResponse> SendAsync(HttpMethod method, string relativeUrl, JToken body, CancellationToken cancellationToken, bool logFailure = true)
        {
            using var request = new HttpRequestMessage(method, Url(relativeUrl));
            if (body != null)
            {
                request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
            }

            try
            {
                using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                uint status = PIHistoryMapping.ToStatusCode(response.StatusCode);
                if (logFailure && StatusCode.IsBad(status))
                {
                    Log.Logger.Warning(
                        "PI Web API {Method} {Url} failed with HTTP {HttpStatus}: {Content}",
                        method,
                        relativeUrl,
                        (int)response.StatusCode,
                        content?.Length > 500 ? content[..500] : content);
                }

                return new PIResponse(status, content);
            }
            catch (HttpRequestException ex)
            {
                Log.Logger.Warning("PI Web API {Method} {Url} failed: {Message}", method, relativeUrl, ex.Message);
                return new PIResponse(StatusCodes.BadNoCommunication.Code, null);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Warning("PI Web API {Method} {Url} timed out: {Message}", method, relativeUrl, ex.Message);
                return new PIResponse(StatusCodes.BadTimeout.Code, null);
            }
        }

        private async Task<(uint Status, List<JObject> Items)> GetItemsAsync(string relativeUrl, CancellationToken cancellationToken)
        {
            PIResponse response = await SendAsync(HttpMethod.Get, relativeUrl, null, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(response.Status))
            {
                return (response.Status, null);
            }

            JToken json = TryParse(response.Content);
            if (json == null && !string.IsNullOrWhiteSpace(response.Content))
            {
                return (StatusCodes.BadDecodingError.Code, null);
            }

            List<JObject> items = (json?["Items"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            return (StatusCodes.Good.Code, items);
        }

        /// <summary>Returns the archive value at exactly <paramref name="time"/>, or null when there is none ("No Data").</summary>
        private async Task<(uint Status, JObject Existing)> RecordedAtAsync(string webId, DateTime time, CancellationToken cancellationToken)
        {
            string url = $"streams/{Escape(webId)}/recordedattime?time={Escape(PIHistoryMapping.FormatTime(time))}&retrievalMode=Exact";
            PIResponse response = await SendAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(response.Status))
            {
                return (response.Status, null);
            }

            if (TryParse(response.Content) is not JObject item
                || (PIHistoryMapping.IsSystemState(item["Value"], out string state) && string.Equals(state, "No Data", StringComparison.OrdinalIgnoreCase)))
            {
                return (StatusCodes.Good.Code, null);
            }

            return (StatusCodes.Good.Code, item);
        }

        /// <summary>
        /// Reads interpolated values at the times, at most <see cref="TimesPerCall"/> per call. PI returns them
        /// sorted by time, so they are matched back to the requested order.
        /// </summary>
        private async Task<(uint Status, AssetValue[] Values)> ReadAtTimesAsync(string webId, IReadOnlyList<DateTime> times, string type, CancellationToken cancellationToken)
        {
            var result = new AssetValue[times.Count];
            int[] order = Enumerable.Range(0, times.Count).OrderBy(i => PIHistoryMapping.ToUtc(times[i])).ToArray();
            foreach (int[] chunk in order.Chunk(TimesPerCall))
            {
                string query = string.Join("&", chunk.Select(i => "time=" + Escape(PIHistoryMapping.FormatTime(times[i]))));
                (uint status, List<JObject> items) = await GetItemsAsync($"streams/{Escape(webId)}/interpolatedattimes?{query}&sortOrder=Ascending", cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(status))
                {
                    return (status, null);
                }

                List<AssetValue> values = items.Select(item => PIHistoryMapping.ToAssetValue(item, type)).ToList();
                if (values.Count == chunk.Length)
                {
                    for (int k = 0; k < chunk.Length; k++)
                    {
                        result[chunk[k]] = values[k];
                    }
                }
                else
                {
                    foreach (int i in chunk)
                    {
                        DateTime requested = PIHistoryMapping.ToUtc(times[i]);
                        result[i] = values.FirstOrDefault(v => v.SourceTimestamp is DateTime t && Math.Abs((t - requested).Ticks) < TimeSpan.TicksPerMillisecond);
                    }
                }
            }

            return (StatusCodes.Good.Code, result);
        }

        /// <summary>Interpolated values at the start of each of the <paramref name="count"/> intervals.</summary>
        private async Task<(uint Status, List<AssetValue> Values)> InterpolativeAsync(string webId, DateTime start, TimeSpan interval, long count, bool backward, string type, CancellationToken cancellationToken)
        {
            if (count == 1)
            {
                (uint atStatus, AssetValue[] atValues) = await ReadAtTimesAsync(webId, [start], type, cancellationToken).ConfigureAwait(false);
                return (atStatus, atValues?.Where(v => v != null).ToList());
            }

            TimeSpan span = TimeSpan.FromTicks(interval.Ticks * (count - 1));
            DateTime from = backward ? start - span : start;
            DateTime to = backward ? start : start + span;
            string url = $"streams/{Escape(webId)}/interpolated?startTime={Escape(PIHistoryMapping.FormatTime(from))}"
                + $"&endTime={Escape(PIHistoryMapping.FormatTime(to))}&interval={Escape(PIHistoryMapping.FormatInterval(interval))}";

            (uint status, List<JObject> items) = await GetItemsAsync(url, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(status))
            {
                return (status, null);
            }

            IEnumerable<AssetValue> values = items.Select(item => PIHistoryMapping.ToAssetValue(item, type));
            if (backward)
            {
                values = values.Reverse();
            }

            return (status, values.Take((int)count).ToList());
        }

        /// <summary>
        /// The summaries of the <paramref name="count"/> intervals from <paramref name="start"/>. A backward read
        /// is timestamped with the later end of each interval, its start in OPC UA terms; when the range is not a
        /// whole number of intervals, the partial interval nearest the end time is summarized on its own.
        /// </summary>
        private async Task<(uint Status, List<AssetValue> Values)> SummariesAsync(
            string webId,
            DateTime start,
            DateTime end,
            TimeSpan interval,
            long count,
            bool backward,
            bool truncated,
            string summaryType,
            string calculationBasis,
            string type,
            CancellationToken cancellationToken)
        {
            if (!backward)
            {
                DateTime to = truncated ? start + TimeSpan.FromTicks(interval.Ticks * count) : end;
                (uint status, List<AssetValue> values) = await SummaryAsync(webId, start, to, interval, summaryType, calculationBasis, "EarliestTime", type, cancellationToken).ConfigureAwait(false);
                return (status, values?.Take((int)count).ToList());
            }

            bool whole = truncated || (start - end).Ticks % interval.Ticks == 0;
            long fullIntervals = whole ? count : count - 1;
            var result = new List<AssetValue>();
            DateTime partialStart = start - TimeSpan.FromTicks(interval.Ticks * fullIntervals);
            if (fullIntervals > 0)
            {
                (uint status, List<AssetValue> values) = await SummaryAsync(webId, partialStart, start, interval, summaryType, calculationBasis, "MostRecentTime", type, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(status))
                {
                    return (status, null);
                }

                result.AddRange(values.TakeLast((int)fullIntervals).Reverse());
            }

            if (!whole)
            {
                (uint status, List<AssetValue> values) = await SummaryAsync(webId, end, partialStart, partialStart - end, summaryType, calculationBasis, "MostRecentTime", type, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(status))
                {
                    return (status, null);
                }

                result.AddRange(values.Take(1));
            }

            return (StatusCodes.Good.Code, result);
        }

        private async Task<(uint Status, List<AssetValue> Values)> SummaryAsync(
            string webId,
            DateTime from,
            DateTime to,
            TimeSpan duration,
            string summaryType,
            string calculationBasis,
            string timeType,
            string type,
            CancellationToken cancellationToken)
        {
            string url = $"streams/{Escape(webId)}/summary?startTime={Escape(PIHistoryMapping.FormatTime(from))}&endTime={Escape(PIHistoryMapping.FormatTime(to))}"
                + $"&summaryType={summaryType}&calculationBasis={calculationBasis}&timeType={timeType}"
                + $"&summaryDuration={Escape(PIHistoryMapping.FormatInterval(duration))}";

            (uint status, List<JObject> items) = await GetItemsAsync(url, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(status))
            {
                return (status, null);
            }

            // Each item is {"Type": "Average", "Value": {timed value}}.
            List<AssetValue> values = items
                .Select(item => item["Value"] as JObject)
                .Where(value => value != null)
                .Select(value => PIHistoryMapping.ToAssetValue(value, type))
                .ToList();
            return (status, values);
        }

        /// <summary>The WebId of the stream of a tag, or why the tag has none.</summary>
        private async Task<(uint Status, string WebId)> StreamWebIdAsync(string address, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return (StatusCodes.BadNodeIdInvalid.Code, null);
            }

            string trimmed = address.Trim();
            Match match = s_streamAddress.Match(trimmed);
            if (match.Success)
            {
                return (StatusCodes.Good.Code, Uri.UnescapeDataString(match.Groups[1].Value));
            }

            if (IsRelativeUrl(trimmed))
            {
                // streamsets/..., attributes?... and points?... are not the stream of one value.
                return (StatusCodes.BadHistoryOperationUnsupported.Code, null);
            }

            return await ResolveWebIdAsync(trimmed, cancellationToken).ConfigureAwait(false);
        }

        private async Task<(uint Status, string RelativeUrl)> ResolveReadRelativeUrlAsync(string address, CancellationToken cancellationToken)
        {
            // If the address is already a PI Web API relative URL, use it as-is.
            // e.g. "streams/{webId}/value", "streamsets/{webId}", etc.
            // If it's attributes?path=... the caller will get a WebId JSON, not a scalar "Value" response.
            if (!string.IsNullOrWhiteSpace(address) && (address.StartsWith("streams/", StringComparison.OrdinalIgnoreCase) || IsRelativeUrl(address)))
            {
                return (StatusCodes.Good.Code, address);
            }

            // Otherwise treat as AF attribute path or PI point path or WebId and read the snapshot (current value).
            (uint status, string webId) = await ResolveWebIdAsync(address, cancellationToken).ConfigureAwait(false);
            return webId == null ? (status, null) : (StatusCodes.Good.Code, $"streams/{Escape(webId)}/value");
        }

        private static bool IsRelativeUrl(string address) =>
            address.StartsWith("streamsets/", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("attributes?", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("points?", StringComparison.OrdinalIgnoreCase);

        private async Task<(uint Status, string WebId)> ResolveWebIdAsync(string address, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return (StatusCodes.BadNodeIdInvalid.Code, null);
            }

            // If it looks like a WebId (heuristic), accept it
            if (address.Length > 25 && !address.Contains('\\') && !address.Contains('|') && !address.Contains('/'))
            {
                return (StatusCodes.Good.Code, address);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_webIdCache.TryGetValue(address, out (string WebId, DateTimeOffset Expires) cached) && cached.Expires > now)
            {
                return (StatusCodes.Good.Code, cached.WebId);
            }

            // AF attribute path: contains '|'; PI point path: contains '\'
            string lookup = address.Contains('|') ? "attributes?path=" : address.Contains('\\') ? "points?path=" : null;
            if (lookup == null)
            {
                Log.Logger.Warning("Unsupported PI address format {Address}. Use a WebId, an AF attribute path (\\\\AFServer\\Db\\Element|Attribute) or a PI point path (\\\\PIServer\\Tag).", address);
                return (StatusCodes.BadNodeIdInvalid.Code, null);
            }

            PIResponse response = await SendAsync(HttpMethod.Get, lookup + Escape(address), null, cancellationToken).ConfigureAwait(false);
            if (StatusCode.IsBad(response.Status))
            {
                return (response.Status, null);
            }

            string webId = TryParse(response.Content)?["WebId"]?.ToString();
            if (string.IsNullOrWhiteSpace(webId))
            {
                Log.Logger.Warning("PI Web API did not return a WebId for {Address}.", address);
                return (StatusCodes.BadNodeIdUnknown.Code, null);
            }

            _webIdCache[address] = (webId, now.Add(s_cacheTtl));
            return (StatusCodes.Good.Code, webId);
        }

        private readonly record struct PIResponse(uint Status, string Content);
    }
}
