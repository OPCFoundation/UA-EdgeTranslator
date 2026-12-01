namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Edge.Translator.WotCon;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The PI driver's <see cref="IHistoricalAsset"/> mapping onto the PI Web API stream endpoints
    /// (recorded, summary, interpolated, interpolatedattimes, recordedattime and value/recorded updates),
    /// exercised against a fake PI Web API.
    /// </summary>
    public sealed class PIHistoryTests
    {
        private const string WebId = "F1AbEfLbwwL8F6EiShvDV-QH70AAAAAAAAAAAAAAAAAAAAAA";
        private static readonly DateTime s_t0 = new(2024, 1, 1, 9, 0, 0, DateTimeKind.Utc);

        private static AssetTag Tag(string type = "Float", string address = "streams/" + WebId + "/value") =>
            new() { Name = "Plant.Unit.Temperature", Address = address, Type = type };

        private static string Time(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static uint Code(string name)
        {
            object status = typeof(StatusCodes).GetField(name)?.GetValue(null) ?? typeof(StatusCodes).GetProperty(name)?.GetValue(null);
            Assert.NotNull(status);
            return status is uint code ? code : ((StatusCode)status).Code;
        }

        private static string Item(DateTime time, object value, bool good = true, bool questionable = false) =>
            new JObject
            {
                ["Timestamp"] = Time(time),
                ["Value"] = value == null ? JValue.CreateNull() : JToken.FromObject(value),
                ["UnitsAbbreviation"] = "°C",
                ["Good"] = good,
                ["Questionable"] = questionable,
                ["Substituted"] = false,
                ["Annotated"] = false
            }.ToString();

        private static string SystemState(DateTime time, string name, int code) =>
            Item(time, new JObject { ["Name"] = name, ["Value"] = code, ["IsSystem"] = true }, good: false);

        private static string Items(params string[] items) => "{\"Items\":[" + string.Join(",", items) + "],\"Links\":{}}";

        private static async Task<(PIAsset Asset, FakePI Server)> ConnectAsync(Func<FakeRequest, (HttpStatusCode, string)> respond)
        {
            var server = new FakePI(respond);
            var asset = new PIAsset(server);
            await asset.ConnectAsync("http://pi.example.com/piwebapi", 0);
            return (asset, server);
        }

        // ---------------------------
        // Capabilities
        // ---------------------------

        [Fact]
        public async Task An_attribute_with_a_PI_point_data_reference_is_historizing_and_updatable()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => r.Path == $"attributes/{WebId}"
                ? (HttpStatusCode.OK, """{ "WebId": "x", "Name": "Temperature", "DataReferencePlugIn": "PI Point", "Step": true }""")
                : (HttpStatusCode.NotFound, null));

            AssetHistoryCapabilities capabilities = await asset.GetHistoryCapabilitiesAsync(Tag());

            Assert.NotNull(capabilities);
            Assert.True(capabilities.Historizing);
            Assert.True(capabilities.ReadAtTime);
            Assert.False(capabilities.ReadModified);
            Assert.True(capabilities.Insert && capabilities.Replace && capabilities.InsertReplace && capabilities.DeleteRaw && capabilities.DeleteAtTime);
            Assert.True(capabilities.Stepped);
            Assert.Equal((uint)PIAsset.DefaultMaxValuesPerCall, capabilities.MaxReturnValues);
            Assert.Equal(
                ["Average", "TimeAverage", "Minimum", "Maximum", "Range", "Count", "PercentGood", "StandardDeviationSample", "StandardDeviationPopulation", "Interpolative"],
                capabilities.Aggregates);
            Assert.DoesNotContain(server.Requests, r => r.Path.StartsWith("points/", StringComparison.Ordinal));
        }

        [Fact]
        public async Task An_attribute_with_a_computed_data_reference_has_read_only_history()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, """{ "DataReferencePlugIn": "Formula", "Step": false }"""));

            AssetHistoryCapabilities capabilities = await asset.GetHistoryCapabilitiesAsync(Tag());

            Assert.NotNull(capabilities);
            Assert.False(capabilities.Historizing);
            Assert.False(capabilities.SupportsUpdates);
            Assert.False(capabilities.Stepped);
            Assert.Equal("Formula", capabilities.Definition);
        }

        [Fact]
        public async Task A_static_attribute_has_no_history()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, """{ "DataReferencePlugIn": "", "Step": false }"""));

            Assert.Null(await asset.GetHistoryCapabilitiesAsync(Tag()));
        }

        [Fact]
        public async Task A_PI_point_stream_is_recognized_when_it_is_not_an_attribute()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => r.Path switch
            {
                _ when r.Path.StartsWith("attributes/", StringComparison.Ordinal) => (HttpStatusCode.BadRequest, """{ "Errors": ["Invalid WebId type"] }"""),
                _ when r.Path == $"points/{WebId}" => (HttpStatusCode.OK, """{ "Name": "SINUSOID", "PointType": "Float32", "Step": false, "Future": false }"""),
                _ => (HttpStatusCode.OK, "{}")
            });

            AssetHistoryCapabilities capabilities = await asset.GetHistoryCapabilitiesAsync(Tag());

            Assert.NotNull(capabilities);
            Assert.True(capabilities.Historizing);
            Assert.True(capabilities.SupportsUpdates);
            Assert.Equal("PI Point", capabilities.Definition);

            // Cached per stream.
            int requests = server.Requests.Count;
            Assert.Same(capabilities, await asset.GetHistoryCapabilitiesAsync(Tag()));
            Assert.Equal(requests, server.Requests.Count);
        }

        [Theory]
        [InlineData("streamsets/" + WebId + "/value")]
        [InlineData("attributes?path=%5C%5CAF%5CDB%7CAttr")]
        [InlineData("points?path=%5C%5CPI%5CSINUSOID")]
        public async Task Addresses_that_are_not_one_stream_have_no_history(string address)
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, "{}"));

            Assert.Null(await asset.GetHistoryCapabilitiesAsync(Tag(address: address)));
            Assert.All(server.Requests, r => Assert.Equal(HttpMethod.Head, r.Method));
        }

        [Fact]
        public async Task An_unreachable_server_yields_no_capabilities_and_they_are_retried()
        {
            bool online = false;
            (PIAsset asset, _) = await ConnectAsync(r => r.Method == HttpMethod.Head || online
                ? (HttpStatusCode.OK, """{ "DataReferencePlugIn": "PI Point" }""")
                : throw new HttpRequestException("connection refused"));

            Assert.Null(await asset.GetHistoryCapabilitiesAsync(Tag()));

            online = true;
            Assert.NotNull(await asset.GetHistoryCapabilitiesAsync(Tag()));
        }

        // ---------------------------
        // Raw reads
        // ---------------------------

        [Fact]
        public async Task A_forward_raw_read_requests_recorded_values_inside_the_range()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(
                Item(s_t0, 21.5),
                Item(s_t0.AddMinutes(1), 22.25, questionable: true),
                SystemState(s_t0.AddMinutes(2), "Comm Fail", 313))));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadRawAsync(Tag(), s_t0, s_t0.AddHours(1), 5, false);

            FakeRequest request = server.Last($"streams/{WebId}/recorded");
            Assert.Equal("2024-01-01T09:00:00.0000000Z", request.Query("startTime"));
            Assert.Equal("2024-01-01T10:00:00.0000000Z", request.Query("endTime"));
            Assert.Equal("Inside", request.Query("boundaryType"));
            Assert.Equal("5", request.Query("maxCount"));

            Assert.Equal(StatusCodes.Good.Code, result.StatusCode);
            Assert.False(result.MoreData);
            Assert.Equal(3, result.Values.Count);

            Assert.Equal(21.5f, result.Values[0].Value);
            Assert.Equal(StatusCodes.Good.Code, result.Values[0].StatusCode);
            Assert.Equal(s_t0, result.Values[0].SourceTimestamp);
            Assert.Equal(DateTimeKind.Utc, result.Values[0].SourceTimestamp.Value.Kind);

            Assert.Equal(22.25f, result.Values[1].Value);
            Assert.Equal(StatusCodes.Uncertain.Code, result.Values[1].StatusCode);

            Assert.Null(result.Values[2].Value);
            Assert.Equal(StatusCodes.BadNoCommunication.Code, result.Values[2].StatusCode);
            Assert.Equal(s_t0.AddMinutes(2), result.Values[2].SourceTimestamp);
        }

        [Fact]
        public async Task A_raw_read_without_a_start_reads_backward_from_the_end_with_bounds()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(Item(s_t0, 1), Item(s_t0.AddMinutes(-1), 2))));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadRawAsync(Tag("Integer"), null, s_t0, 0, true);

            FakeRequest request = server.Last($"streams/{WebId}/recorded");
            Assert.Equal("2024-01-01T09:00:00.0000000Z", request.Query("startTime"));
            Assert.Equal(PIHistoryMapping.Epoch, request.Query("endTime"));
            Assert.Equal("Outside", request.Query("boundaryType"));
            Assert.Equal(PIAsset.DefaultMaxValuesPerCall.ToString(CultureInfo.InvariantCulture), request.Query("maxCount"));
            Assert.Equal([1, 2], result.Values.Select(v => v.Value));
        }

        [Fact]
        public async Task A_raw_read_without_an_end_reads_forward_to_now()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items()));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadRawAsync(Tag(), s_t0, null, 10, false);

            Assert.Equal("*", server.Last($"streams/{WebId}/recorded").Query("endTime"));
            Assert.Equal(StatusCodes.GoodNoData.Code, result.StatusCode);
            Assert.Empty(result.Values);
        }

        [Fact]
        public async Task A_raw_read_that_fills_max_count_reports_more_data()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(Item(s_t0, 1.0), Item(s_t0.AddSeconds(1), 2.0))));
            asset.MaxValuesPerCall = 2;

            AssetHistoryReadResult<AssetValue> result = await asset.ReadRawAsync(Tag("Double"), s_t0, s_t0.AddHours(1), 100, false);

            Assert.Equal("2", server.Last($"streams/{WebId}/recorded").Query("maxCount"));
            Assert.True(result.MoreData);
            Assert.Equal([1.0, 2.0], result.Values.Select(v => v.Value));
        }

        [Fact]
        public async Task Values_and_times_are_culture_independent()
        {
            CultureInfo previous = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            try
            {
                (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(Item(s_t0, 1.5))));

                AssetHistoryReadResult<AssetValue> result = await asset.ReadRawAsync(Tag(), s_t0, s_t0.AddHours(1), 10, false);
                Assert.Equal(1.5f, result.Values[0].Value);
                Assert.Equal("2024-01-01T09:00:00.0000000Z", server.Last($"streams/{WebId}/recorded").Query("startTime"));

                await asset.UpdateAsync(Tag(), AssetHistoryUpdateType.InsertReplace, [new AssetValue(2.5f, 0, s_t0)]);
                Assert.Equal(2.5, ((JObject)PIHistoryMapping.Parse(server.Last($"streams/{WebId}/value", HttpMethod.Post).Body)).Value<double>("Value"));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public async Task Raw_reads_resolve_AF_attribute_paths_once()
        {
            const string path = @"\\AFServer\Plant\Unit|Temperature";
            (PIAsset asset, FakePI server) = await ConnectAsync(r => r.Path switch
            {
                "attributes" => (HttpStatusCode.OK, "{\"WebId\":\"" + WebId + "\"}"),
                _ => (HttpStatusCode.OK, Items(Item(s_t0, 3.0)))
            });

            await asset.ReadRawAsync(Tag(address: path), s_t0, s_t0.AddHours(1), 10, false);
            await asset.ReadRawAsync(Tag(address: path), s_t0, s_t0.AddHours(1), 10, false);

            Assert.Equal(path, Assert.Single(server.Requests, r => r.Path == "attributes").Query("path"));
            Assert.Equal(2, server.Requests.Count(r => r.Path == $"streams/{WebId}/recorded"));
        }

        [Fact]
        public async Task Failed_requests_map_to_OPC_UA_status_codes()
        {
            (PIAsset asset, _) = await ConnectAsync(r => r.Method == HttpMethod.Head ? (HttpStatusCode.OK, null) : (HttpStatusCode.Unauthorized, null));
            Assert.Equal(StatusCodes.BadUserAccessDenied.Code, (await asset.ReadRawAsync(Tag(), s_t0, s_t0.AddHours(1), 10, false)).StatusCode);

            (asset, _) = await ConnectAsync(r => r.Method == HttpMethod.Head ? (HttpStatusCode.OK, null) : throw new HttpRequestException("refused"));
            Assert.Equal(StatusCodes.BadNoCommunication.Code, (await asset.ReadRawAsync(Tag(), s_t0, s_t0.AddHours(1), 10, false)).StatusCode);

            (asset, _) = await ConnectAsync(r => r.Method == HttpMethod.Head ? (HttpStatusCode.OK, null) : throw new TaskCanceledException("timeout"));
            Assert.Equal(StatusCodes.BadTimeout.Code, (await asset.ReadRawAsync(Tag(), s_t0, s_t0.AddHours(1), 10, false)).StatusCode);
        }

        [Fact]
        public async Task Modified_values_are_not_supported()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, "{}"));

            Assert.Equal(StatusCodes.BadHistoryOperationUnsupported.Code, (await asset.ReadModifiedAsync(Tag(), s_t0, s_t0.AddHours(1), 10)).StatusCode);
        }

        // ---------------------------
        // Processed reads
        // ---------------------------

        [Theory]
        [InlineData("Average", "Average", "EventWeighted")]
        [InlineData("TimeAverage", "Average", "TimeWeighted")]
        [InlineData("Minimum", "Minimum", "EventWeighted")]
        [InlineData("Maximum", "Maximum", "EventWeighted")]
        [InlineData("Range", "Range", "EventWeighted")]
        [InlineData("Count", "Count", "EventWeighted")]
        [InlineData("PercentGood", "PercentGood", "TimeWeighted")]
        [InlineData("StandardDeviationSample", "StdDev", "EventWeighted")]
        [InlineData("StandardDeviationPopulation", "PopulationStdDev", "EventWeighted")]
        public async Task A_forward_processed_read_requests_summaries_aligned_to_the_start(string aggregate, string summaryType, string calculationBasis)
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(
                $"{{\"Type\":\"{summaryType}\",\"Value\":{Item(s_t0, 10)}}}",
                $"{{\"Type\":\"{summaryType}\",\"Value\":{Item(s_t0.AddMinutes(10), 12)}}}")));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(Tag(), s_t0, s_t0.AddMinutes(20), TimeSpan.FromMinutes(10), aggregate);

            FakeRequest request = server.Last($"streams/{WebId}/summary");
            Assert.Equal("2024-01-01T09:00:00.0000000Z", request.Query("startTime"));
            Assert.Equal("2024-01-01T09:20:00.0000000Z", request.Query("endTime"));
            Assert.Equal(summaryType, request.Query("summaryType"));
            Assert.Equal(calculationBasis, request.Query("calculationBasis"));
            Assert.Equal("EarliestTime", request.Query("timeType"));
            Assert.Equal("600s", request.Query("summaryDuration"));

            Assert.Equal(StatusCodes.Good.Code, result.StatusCode);
            Assert.False(result.MoreData);
            Assert.Equal([s_t0, s_t0.AddMinutes(10)], result.Values.Select(v => v.SourceTimestamp.Value));
            Assert.Equal(
                aggregate == "Count" ? [10, 12] : aggregate is "Minimum" or "Maximum" or "Range" ? [10f, 12f] : new object[] { 10.0, 12.0 },
                result.Values.Select(v => v.Value));
        }

        [Fact]
        public async Task An_aggregate_PI_cannot_compute_is_not_supported()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items()));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(Tag(), s_t0, s_t0.AddHours(1), TimeSpan.FromMinutes(10), "Total");

            Assert.Equal(StatusCodes.BadAggregateNotSupported.Code, result.StatusCode);
            Assert.All(server.Requests, r => Assert.Equal(HttpMethod.Head, r.Method));
        }

        [Fact]
        public async Task A_processed_read_of_more_intervals_than_a_call_returns_reports_more_data()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(
                $"{{\"Value\":{Item(s_t0, 1)}}}",
                $"{{\"Value\":{Item(s_t0.AddMinutes(10), 2)}}}",
                $"{{\"Value\":{Item(s_t0.AddMinutes(20), 3)}}}")));
            asset.MaxValuesPerCall = 3;

            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(Tag(), s_t0, s_t0.AddMinutes(100), TimeSpan.FromMinutes(10), "Average");

            Assert.Equal("2024-01-01T09:30:00.0000000Z", server.Last($"streams/{WebId}/summary").Query("endTime"));
            Assert.True(result.MoreData);
            Assert.Equal(3, result.Values.Count);
        }

        [Fact]
        public async Task A_backward_processed_read_summarizes_the_partial_interval_nearest_the_end_on_its_own()
        {
            // 10:00 back to 09:35 every 10 minutes: [10:00, 09:50], [09:50, 09:40] and the partial [09:40, 09:35].
            DateTime start = s_t0.AddHours(1);
            (PIAsset asset, FakePI server) = await ConnectAsync(r => r.Query("summaryDuration") == "600s"
                ? (HttpStatusCode.OK, Items($"{{\"Value\":{Item(start.AddMinutes(-10), 2)}}}", $"{{\"Value\":{Item(start, 1)}}}"))
                : (HttpStatusCode.OK, Items($"{{\"Value\":{Item(start.AddMinutes(-20), 3)}}}")));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(Tag(), start, start.AddMinutes(-25), TimeSpan.FromMinutes(10), "Average");

            FakeRequest[] summaries = server.Requests.Where(r => r.Path == $"streams/{WebId}/summary").ToArray();
            Assert.Equal(2, summaries.Length);
            Assert.Equal("2024-01-01T09:40:00.0000000Z", summaries[0].Query("startTime"));
            Assert.Equal("2024-01-01T10:00:00.0000000Z", summaries[0].Query("endTime"));
            Assert.Equal("MostRecentTime", summaries[0].Query("timeType"));
            Assert.Equal("2024-01-01T09:35:00.0000000Z", summaries[1].Query("startTime"));
            Assert.Equal("2024-01-01T09:40:00.0000000Z", summaries[1].Query("endTime"));
            Assert.Equal("300s", summaries[1].Query("summaryDuration"));

            Assert.Equal([1.0, 2.0, 3.0], result.Values.Select(v => v.Value));
            Assert.Equal([start, start.AddMinutes(-10), start.AddMinutes(-20)], result.Values.Select(v => v.SourceTimestamp.Value));
        }

        [Fact]
        public async Task Interpolative_reads_interpolated_values_at_each_interval_start()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(
                Item(s_t0, 1.0), Item(s_t0.AddMinutes(10), 2.0), Item(s_t0.AddMinutes(20), 3.0))));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(Tag("Double"), s_t0, s_t0.AddMinutes(25), TimeSpan.FromMinutes(10), "Interpolative");

            FakeRequest request = server.Last($"streams/{WebId}/interpolated");
            Assert.Equal("2024-01-01T09:00:00.0000000Z", request.Query("startTime"));
            Assert.Equal("2024-01-01T09:20:00.0000000Z", request.Query("endTime"));
            Assert.Equal("600s", request.Query("interval"));
            Assert.Equal([1.0, 2.0, 3.0], result.Values.Select(v => v.Value));
        }

        [Fact]
        public async Task Backward_interpolative_reads_are_returned_latest_first()
        {
            DateTime start = s_t0.AddMinutes(30);
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(
                Item(s_t0.AddMinutes(10), 1.0), Item(s_t0.AddMinutes(20), 2.0), Item(start, 3.0))));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(Tag("Double"), start, s_t0.AddMinutes(5), TimeSpan.FromMinutes(10), "Interpolative");

            FakeRequest request = server.Last($"streams/{WebId}/interpolated");
            Assert.Equal("2024-01-01T09:10:00.0000000Z", request.Query("startTime"));
            Assert.Equal("2024-01-01T09:30:00.0000000Z", request.Query("endTime"));
            Assert.Equal([3.0, 2.0, 1.0], result.Values.Select(v => v.Value));
        }

        // ---------------------------
        // At-time reads
        // ---------------------------

        [Fact]
        public async Task At_time_values_are_returned_in_the_requested_order()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(
                Item(s_t0, 1.0), Item(s_t0.AddMinutes(30), 2.0), Item(s_t0.AddMinutes(60), 3.0))));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadAtTimeAsync(Tag("Double"), [s_t0.AddMinutes(60), s_t0, s_t0.AddMinutes(30)]);

            FakeRequest request = server.Last($"streams/{WebId}/interpolatedattimes");
            Assert.Equal(
                ["2024-01-01T09:00:00.0000000Z", "2024-01-01T09:30:00.0000000Z", "2024-01-01T10:00:00.0000000Z"],
                request.QueryAll("time"));
            Assert.Equal("Ascending", request.Query("sortOrder"));
            Assert.Equal([3.0, 1.0, 2.0], result.Values.Select(v => v.Value));
        }

        [Fact]
        public async Task At_time_values_missing_from_the_response_are_left_empty()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, Items(Item(s_t0, 1.0), Item(s_t0.AddMinutes(60), 3.0))));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadAtTimeAsync(Tag("Double"), [s_t0.AddMinutes(60), s_t0.AddMinutes(30), s_t0]);

            Assert.Equal(3.0, result.Values[0].Value);
            Assert.Null(result.Values[1]);
            Assert.Equal(1.0, result.Values[2].Value);
        }

        [Fact]
        public async Task At_time_reads_are_split_into_calls_of_at_most_100_times()
        {
            DateTime[] times = Enumerable.Range(0, 250).Select(i => s_t0.AddSeconds(i)).ToArray();
            (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.OK, Items(
                r.QueryAll("time").Select(t => Item(DateTime.Parse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal), 1.0)).ToArray())));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadAtTimeAsync(Tag("Double"), times);

            Assert.Equal([100, 100, 50], server.Requests.Where(r => r.Path.EndsWith("/interpolatedattimes", StringComparison.Ordinal)).Select(r => r.QueryAll("time").Length));
            Assert.Equal(times, result.Values.Select(v => v.SourceTimestamp.Value));
        }

        // ---------------------------
        // Updates and deletes
        // ---------------------------

        private static Func<FakeRequest, (HttpStatusCode, string)> Archive(bool exists, HttpStatusCode updateStatus = HttpStatusCode.NoContent) => r =>
            r.Path.EndsWith("/recordedattime", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, exists ? Item(s_t0, 7.0) : SystemState(s_t0, "No Data", 248))
                : r.Method == HttpMethod.Post ? (updateStatus, null) : (HttpStatusCode.OK, null);

        [Theory]
        [InlineData(AssetHistoryUpdateType.Insert, false, "NoReplace", "GoodEntryInserted")]
        [InlineData(AssetHistoryUpdateType.Insert, true, null, "BadEntryExists")]
        [InlineData(AssetHistoryUpdateType.Replace, true, "ReplaceOnly", "GoodEntryReplaced")]
        [InlineData(AssetHistoryUpdateType.Replace, false, null, "BadNoEntryExists")]
        [InlineData(AssetHistoryUpdateType.InsertReplace, true, "Replace", "GoodEntryReplaced")]
        [InlineData(AssetHistoryUpdateType.InsertReplace, false, "Replace", "GoodEntryInserted")]
        public async Task Updates_check_whether_a_value_exists_and_are_never_buffered(AssetHistoryUpdateType updateType, bool exists, string updateOption, string expected)
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(Archive(exists));

            IReadOnlyList<uint> results = await asset.UpdateAsync(Tag(), updateType, [new AssetValue(8.5f, 0, s_t0)]);

            Assert.Equal(Code(expected), Assert.Single(results));
            FakeRequest check = server.Last($"streams/{WebId}/recordedattime");
            Assert.Equal("2024-01-01T09:00:00.0000000Z", check.Query("time"));
            Assert.Equal("Exact", check.Query("retrievalMode"));

            FakeRequest[] posts = server.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
            if (updateOption == null)
            {
                Assert.Empty(posts);
                return;
            }

            FakeRequest post = Assert.Single(posts);
            Assert.Equal($"streams/{WebId}/value", post.Path);
            Assert.Equal(updateOption, post.Query("updateOption"));
            Assert.Equal("DoNotBuffer", post.Query("bufferOption"));
            JObject body = ((JObject)PIHistoryMapping.Parse(post.Body));
            Assert.Equal("2024-01-01T09:00:00.0000000Z", body.Value<string>("Timestamp"));
            Assert.Equal(8.5, body.Value<double>("Value"));
            Assert.Null(body["Questionable"]);
        }

        [Fact]
        public async Task Uncertain_values_are_written_questionable_and_bad_values_are_rejected()
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(Archive(false));

            IReadOnlyList<uint> results = await asset.UpdateAsync(Tag(), AssetHistoryUpdateType.InsertReplace,
            [
                new AssetValue(1.0f, StatusCodes.UncertainLastUsableValue.Code, s_t0),
                new AssetValue(null, StatusCodes.BadSensorFailure.Code, s_t0.AddMinutes(1)),
                new AssetValue(2.0f, 0, null)
            ]);

            Assert.Equal([StatusCodes.GoodEntryInserted.Code, StatusCodes.BadNotSupported.Code, StatusCodes.BadInvalidTimestamp.Code], results);
            Assert.True(((JObject)PIHistoryMapping.Parse(Assert.Single(server.Requests, r => r.Method == HttpMethod.Post).Body)).Value<bool>("Questionable"));
        }

        [Fact]
        public async Task A_rejected_update_reports_the_mapped_HTTP_status()
        {
            (PIAsset asset, _) = await ConnectAsync(Archive(false, HttpStatusCode.Conflict));

            IReadOnlyList<uint> results = await asset.UpdateAsync(Tag(), AssetHistoryUpdateType.Insert, [new AssetValue(1.0f, 0, s_t0)]);

            Assert.Equal(StatusCodes.BadNotSupported.Code, Assert.Single(results));
        }

        [Theory]
        [InlineData(true, "Good")]
        [InlineData(false, "BadNoEntryExists")]
        public async Task Deleting_at_a_time_removes_the_archived_value(bool exists, string expected)
        {
            (PIAsset asset, FakePI server) = await ConnectAsync(Archive(exists));

            IReadOnlyList<uint> results = await asset.DeleteAtTimeAsync(Tag(), [s_t0]);

            Assert.Equal(Code(expected), Assert.Single(results));
            if (exists)
            {
                FakeRequest post = Assert.Single(server.Requests, r => r.Method == HttpMethod.Post);
                Assert.Equal($"streams/{WebId}/value", post.Path);
                Assert.Equal("Remove", post.Query("updateOption"));
                Assert.Equal("DoNotBuffer", post.Query("bufferOption"));
                JObject body = ((JObject)PIHistoryMapping.Parse(post.Body));
                Assert.Equal("2024-01-01T09:00:00Z", body.Value<string>("Timestamp"));
                Assert.Equal(7.0, body.Value<double>("Value"));
            }
            else
            {
                Assert.DoesNotContain(server.Requests, r => r.Method == HttpMethod.Post);
            }
        }

        [Fact]
        public async Task Deleting_a_range_removes_its_recorded_values_page_by_page()
        {
            var archive = new List<DateTime> { s_t0, s_t0.AddMinutes(1), s_t0.AddMinutes(2) };
            (PIAsset asset, FakePI server) = await ConnectAsync(r =>
            {
                if (r.Path.EndsWith("/recorded", StringComparison.Ordinal) && r.Method == HttpMethod.Get)
                {
                    int max = int.Parse(r.Query("maxCount"), CultureInfo.InvariantCulture);
                    return (HttpStatusCode.OK, Items(archive.Take(max).Select(t => Item(t, 1.0)).ToArray()));
                }

                if (r.Method == HttpMethod.Post)
                {
                    foreach (JToken removed in (JArray)PIHistoryMapping.Parse(r.Body))
                    {
                        archive.Remove(DateTime.Parse(removed.Value<string>("Timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
                    }
                }

                return (HttpStatusCode.NoContent, null);
            });
            asset.MaxValuesPerCall = 2;

            uint status = await asset.DeleteRawAsync(Tag(), s_t0.AddHours(1), s_t0);

            Assert.Equal(StatusCodes.Good.Code, status);
            Assert.Empty(archive);
            FakeRequest[] posts = server.Requests.Where(r => r.Method == HttpMethod.Post).ToArray();
            Assert.Equal(2, posts.Length);
            Assert.All(posts, p => Assert.Equal("Remove", p.Query("updateOption")));
            Assert.All(posts, p => Assert.Equal("DoNotBuffer", p.Query("bufferOption")));
            FakeRequest read = server.Requests.First(r => r.Path.EndsWith("/recorded", StringComparison.Ordinal));
            Assert.Equal("2024-01-01T09:00:00.0000000Z", read.Query("startTime"));
            Assert.Equal("2024-01-01T10:00:00.0000000Z", read.Query("endTime"));
            Assert.Equal("Inside", read.Query("boundaryType"));
        }

        [Fact]
        public async Task Deleting_an_empty_range_reports_no_data()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, Items()));

            Assert.Equal(StatusCodes.GoodNoData.Code, await asset.DeleteRawAsync(Tag(), s_t0, s_t0.AddHours(1)));
        }

        [Fact]
        public async Task Deleting_a_range_the_server_does_not_remove_stops()
        {
            (PIAsset asset, _) = await ConnectAsync(r => r.Method == HttpMethod.Post
                ? (HttpStatusCode.Accepted, null)
                : (HttpStatusCode.OK, Items(Item(s_t0, 1.0), Item(s_t0.AddMinutes(1), 2.0))));
            asset.MaxValuesPerCall = 2;

            Assert.Equal(StatusCodes.BadUnexpectedError.Code, await asset.DeleteRawAsync(Tag(), s_t0, s_t0.AddHours(1)));
        }

        // ---------------------------
        // Current values
        // ---------------------------

        [Fact]
        public async Task The_current_value_carries_its_quality_and_timestamp()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, Item(s_t0, 42.5, questionable: true)));

            var value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag()));

            Assert.Equal(42.5f, value.Value);
            Assert.Equal(StatusCodes.Uncertain.Code, value.StatusCode);
            Assert.Equal(s_t0, value.SourceTimestamp);
        }

        [Fact]
        public async Task A_current_system_state_or_failed_read_is_bad()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, SystemState(s_t0, "Shutdown", 254)));
            var value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag()));
            Assert.Null(value.Value);
            Assert.Equal(StatusCodes.BadOutOfService.Code, value.StatusCode);

            (asset, _) = await ConnectAsync(r => r.Method == HttpMethod.Head ? (HttpStatusCode.OK, null) : (HttpStatusCode.NotFound, null));
            value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag()));
            Assert.Equal(StatusCodes.BadNodeIdUnknown.Code, value.StatusCode);
        }

        [Fact]
        public async Task Other_JSON_documents_are_returned_as_text()
        {
            const string document = """{"Items":[{"Name":"A"}]}""";
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, document));

            Assert.Equal(document, await asset.ReadAsync(Tag("String", "streamsets/" + WebId + "/value")));
        }

        [Fact]
        public async Task Writing_posts_the_current_value_to_the_stream()
        {
            CultureInfo previous = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            try
            {
                (PIAsset asset, FakePI server) = await ConnectAsync(r => (HttpStatusCode.Accepted, null));

                await asset.WriteAsync(Tag(), "12.75");

                FakeRequest post = Assert.Single(server.Requests, r => r.Method == HttpMethod.Post);
                Assert.Equal($"streams/{WebId}/value", post.Path);
                JObject body = ((JObject)PIHistoryMapping.Parse(post.Body));
                Assert.Equal("*", body.Value<string>("Timestamp"));
                Assert.Equal(JTokenType.Float, body["Value"].Type);
                Assert.Equal(12.75, body.Value<double>("Value"));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public async Task A_failed_write_throws()
        {
            (PIAsset asset, _) = await ConnectAsync(r => r.Method == HttpMethod.Head ? (HttpStatusCode.OK, null) : (HttpStatusCode.Forbidden, null));

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag(), 1.0f));
        }

        // ---------------------------
        // Connection
        // ---------------------------

        [Theory]
        [InlineData("", "https://pi.example.com/piwebapi/", 0, "https://pi.example.com/piwebapi")]
        [InlineData("", "http://pi.example.com:5460/piwebapi", 0, "http://pi.example.com:5460/piwebapi")]
        [InlineData("", "https://pi.example.com/piwebapi", 8443, "https://pi.example.com:8443/piwebapi")]
        [InlineData("", "pi.example.com", 0, "https://pi.example.com/piwebapi")]
        [InlineData("", "pi.example.com", 8443, "https://pi.example.com:8443/piwebapi")]
        [InlineData("http://pi.example.com/site/piwebapi", "pi.example.com", 0, "http://pi.example.com/site/piwebapi")]
        [InlineData("https://pi.example.com:8443/piwebapi", "pi.example.com", 8443, "https://pi.example.com:8443/piwebapi")]
        [InlineData("https://pi.example.com:8443/piwebapi", "pi2.example.com", 0, "https://pi2.example.com:8443/piwebapi")]
        [InlineData("https://pi.example.com/piwebapi", "[::1]", 0, "https://[::1]/piwebapi")]
        public void The_base_url_keeps_the_scheme_and_path_when_only_a_host_is_given(string current, string host, int port, string expected)
        {
            Assert.Equal(expected, PIAsset.ResolveBaseUrl(current, host, port));
        }

        [Theory]
        [InlineData("http://pi.example.com/piwebapi")]
        [InlineData("https://pi.example.com:8443/piwebapi")]
        public async Task A_reconnect_keeps_the_PI_Web_API_base_url(string baseUrl)
        {
            bool online = true;
            var server = new FakePI(r => online ? (HttpStatusCode.OK, Item(s_t0, 1.5)) : throw new HttpRequestException("refused"));
            var asset = new PIAsset(server);
            await asset.ConnectAsync(baseUrl, 0);

            online = false;
            Assert.Equal(Code("BadNoCommunication"), Assert.IsType<AssetValue>(await asset.ReadAsync(Tag())).StatusCode);
            online = true;

            await WotAssetReconnector.TryReconnectAsync(asset, "pi");

            Assert.True(asset.IsConnected);
            Assert.Equal(baseUrl, asset.GetRemoteEndpoint());
            Assert.Equal(1.5f, Assert.IsType<AssetValue>(await asset.ReadAsync(Tag())).Value);
            Assert.Equal(new Uri(baseUrl + "/streams/" + WebId + "/value"), server.Uris[^1]);
        }

        // ---------------------------
        // Mapping
        // ---------------------------

        [Theory]
        [InlineData("No Data", "BadNoData")]
        [InlineData("Pt Created", "BadNoData")]
        [InlineData("Shutdown", "BadOutOfService")]
        [InlineData("Scan Off", "BadOutOfService")]
        [InlineData("I/O Timeout", "BadNoCommunication")]
        [InlineData("Comm Fail", "BadNoCommunication")]
        [InlineData("Configure", "BadConfigurationError")]
        [InlineData("Over Range", "BadOutOfRange")]
        [InlineData("Bad Input", "Bad")]
        public void System_states_map_to_bad_status_codes(string state, string expected)
        {
            Assert.Equal(Code(expected), PIHistoryMapping.SystemStateStatus(state));
        }

        [Theory]
        [InlineData(HttpStatusCode.OK, "Good")]
        [InlineData(HttpStatusCode.Accepted, "Good")]
        [InlineData(HttpStatusCode.NoContent, "Good")]
        [InlineData(HttpStatusCode.MultiStatus, "BadUnexpectedError")]
        [InlineData(HttpStatusCode.BadRequest, "BadInvalidArgument")]
        [InlineData(HttpStatusCode.Unauthorized, "BadUserAccessDenied")]
        [InlineData(HttpStatusCode.Forbidden, "BadUserAccessDenied")]
        [InlineData(HttpStatusCode.NotFound, "BadNodeIdUnknown")]
        [InlineData(HttpStatusCode.Conflict, "BadNotSupported")]
        [InlineData(HttpStatusCode.ServiceUnavailable, "BadNoCommunication")]
        [InlineData(HttpStatusCode.GatewayTimeout, "BadTimeout")]
        [InlineData(HttpStatusCode.InternalServerError, "BadUnexpectedError")]
        public void HTTP_statuses_map_to_status_codes(HttpStatusCode status, string expected)
        {
            Assert.Equal(Code(expected), PIHistoryMapping.ToStatusCode(status));
        }

        [Fact]
        public void Digital_states_convert_to_their_name_or_code()
        {
            var state = JObject.Parse("""{ "Name": "Running", "Value": 2, "IsSystem": false }""");

            Assert.Equal("Running", PIHistoryMapping.ConvertValue(state, "String"));
            Assert.Equal(2, PIHistoryMapping.ConvertValue(state, "Integer"));
            Assert.Equal(StatusCodes.Good.Code, PIHistoryMapping.QualityOf(JObject.Parse("{\"Value\":" + state + ",\"Good\":true}")));
        }

        [Fact]
        public void Intervals_and_times_use_PI_syntax()
        {
            Assert.Equal("0.5s", PIHistoryMapping.FormatInterval(TimeSpan.FromMilliseconds(500)));
            Assert.Equal("3600s", PIHistoryMapping.FormatInterval(TimeSpan.FromHours(1)));
            Assert.Equal("2024-01-01T09:00:00.0000000Z", PIHistoryMapping.FormatTime(DateTime.SpecifyKind(s_t0, DateTimeKind.Unspecified)));
            Assert.Equal(s_t0, PIHistoryMapping.ParseTime("2024-01-01T10:00:00+01:00"));
        }

        /// <summary>A request the fake PI Web API received.</summary>
        public sealed class FakeRequest
        {
            public FakeRequest(HttpMethod method, string path, IReadOnlyList<KeyValuePair<string, string>> query, string body)
            {
                Method = method;
                Path = path;
                Parameters = query;
                Body = body;
            }

            public HttpMethod Method { get; }

            /// <summary>The path below /piwebapi/, for example <c>streams/{webId}/recorded</c>.</summary>
            public string Path { get; }

            public IReadOnlyList<KeyValuePair<string, string>> Parameters { get; }

            public string Body { get; }

            public string Query(string name) => Parameters.FirstOrDefault(p => p.Key == name).Value;

            public string[] QueryAll(string name) => Parameters.Where(p => p.Key == name).Select(p => p.Value).ToArray();
        }

        private sealed class FakePI : HttpMessageHandler
        {
            private readonly Func<FakeRequest, (HttpStatusCode, string)> _respond;

            public FakePI(Func<FakeRequest, (HttpStatusCode, string)> respond)
            {
                _respond = respond;
            }

            public List<FakeRequest> Requests { get; } = new();

            public List<Uri> Uris { get; } = new();

            public FakeRequest Last(string path, HttpMethod method = null) =>
                Requests.Last(r => r.Path == path && (method == null || r.Method == method));

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                string path = request.RequestUri.AbsolutePath;
                path = path.Length > "/piwebapi/".Length ? path["/piwebapi/".Length..] : string.Empty;
                KeyValuePair<string, string>[] query = request.RequestUri.Query.TrimStart('?')
                    .Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=', 2))
                    .Select(p => new KeyValuePair<string, string>(Uri.UnescapeDataString(p[0]), p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty))
                    .ToArray();

                var received = new FakeRequest(request.Method, path, query, body);
                Requests.Add(received);
                Uris.Add(request.RequestUri);

                (HttpStatusCode status, string content) = request.Method == HttpMethod.Head && path.Length == 0
                    ? (HttpStatusCode.OK, null)
                    : _respond(received);
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(content ?? string.Empty, Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
