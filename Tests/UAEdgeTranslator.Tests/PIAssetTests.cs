namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The PI asset's connection, address resolution, current value reads and writes, actions and
    /// failure handling, exercised against a fake PI Web API.
    /// </summary>
    public sealed class PIAssetTests
    {
        private const string BaseUrl = "http://pi.example.com/piwebapi";
        private const string WebId = "F1AbEfLbwwL8F6EiShvDV-QH70AAAAAAAAAAAAAAAAAAAAAA";
        private const string AttributePath = @"\\AF\Database\Plant\Unit|Temperature";
        private const string PointPath = @"\\PISERVER\SINUSOID";
        private const string Value = """{ "Timestamp": "2024-01-01T09:00:00Z", "Value": 42.5, "Good": true, "Questionable": false }""";
        private static readonly DateTime s_t0 = new(2024, 1, 1, 9, 0, 0, DateTimeKind.Utc);

        private static AssetTag Tag(string address, string type = "Float") =>
            new() { Name = "Plant.Unit.Temperature", Address = address, Type = type };

        private static async Task<(PIAsset Asset, PIFakeHandler Server)> ConnectAsync(Func<PIFakeHandler.Received, (HttpStatusCode, string)> respond)
        {
            var server = new PIFakeHandler(respond);
            var asset = new PIAsset(server);
            await asset.ConnectAsync(BaseUrl, 0);
            return (asset, server);
        }

        // ---------------------------
        // Connection
        // ---------------------------

        [Fact]
        public void A_null_handler_is_rejected()
        {
            Assert.Throws<ArgumentNullException>(() => new PIAsset(null));
        }

        [Fact]
        public async Task A_failed_HEAD_falls_back_to_a_GET_of_the_root()
        {
            var server = new PIFakeHandler(r => r.Method == HttpMethod.Head ? (HttpStatusCode.MethodNotAllowed, null) : (HttpStatusCode.OK, """{ "Links": {} }"""))
            {
                AnswerConnect = false
            };
            var asset = new PIAsset(server);

            await asset.ConnectAsync(BaseUrl, 0);

            Assert.True(asset.IsConnected);
            Assert.Equal(BaseUrl, asset.GetRemoteEndpoint());
            Assert.Equal([HttpMethod.Head, HttpMethod.Get], server.Requests.Select(r => r.Method));
            Assert.All(server.Requests, r => Assert.Equal(string.Empty, r.Path));
        }

        [Fact]
        public async Task A_root_that_fails_HEAD_and_GET_does_not_connect()
        {
            var server = new PIFakeHandler(r => (HttpStatusCode.ServiceUnavailable, null)) { AnswerConnect = false };
            var asset = new PIAsset(server);

            await Assert.ThrowsAsync<HttpRequestException>(() => asset.ConnectAsync(BaseUrl, 0));

            Assert.False(asset.IsConnected);
            Assert.Equal(2, server.Requests.Count);
        }

        [Fact]
        public async Task Connecting_without_a_host_fails()
        {
            var asset = new PIAsset(new PIFakeHandler(r => (HttpStatusCode.OK, null)));

            await Assert.ThrowsAsync<ArgumentException>(() => asset.ConnectAsync("  ", 0));
            Assert.False(asset.IsConnected);
            Assert.Throws<ArgumentException>(() => PIAsset.ResolveBaseUrl(BaseUrl, null, 0));
        }

        [Fact]
        public void A_host_without_a_usable_base_url_gets_the_default_https_path()
        {
            Assert.Equal("https://pi.example.com/piwebapi", PIAsset.ResolveBaseUrl("ftp://old.example.com/piwebapi", "pi.example.com", 0));
            Assert.Equal("https://pi.example.com:8443/piwebapi", PIAsset.ResolveBaseUrl(null, " pi.example.com ", 8443));
        }

        [Fact]
        public async Task Disconnecting_and_disposing_mark_the_asset_as_disconnected()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, null));
            Assert.True(asset.IsConnected);

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);

            await asset.ConnectAsync(BaseUrl, 0);
            await asset.DisposeAsync();
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task The_default_constructor_talks_HTTP_to_the_PI_Web_API()
        {
            using var server = new RecordingHttpServer();
            server.Respond("HEAD", "/piwebapi", 200, string.Empty)
                .Respond("GET", $"/piwebapi/streams/{WebId}/value", Value);
            var asset = new PIAsset();
            try
            {
                await asset.ConnectAsync(server.BaseUrl + "/piwebapi/", 0);

                Assert.True(asset.IsConnected);
                Assert.Equal(server.BaseUrl + "/piwebapi", asset.GetRemoteEndpoint());
                var value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag($"streams/{WebId}/value")));
                Assert.Equal(42.5f, value.Value);
                Assert.Equal(s_t0, value.SourceTimestamp);
                Assert.Contains(server.Requests, r => r.Method == "HEAD" && r.Path == "/piwebapi");
            }
            finally
            {
                await asset.DisposeAsync();
            }
        }

        // ---------------------------
        // Address resolution and reads
        // ---------------------------

        [Theory]
        [InlineData(AttributePath, "attributes")]
        [InlineData(PointPath, "points")]
        public async Task A_path_address_is_resolved_to_a_WebId_once(string address, string lookup)
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => r.Path == lookup
                ? (HttpStatusCode.OK, """{ "WebId": "W1", "Name": "Temperature" }""")
                : r.Path == "streams/W1/value" ? (HttpStatusCode.OK, Value) : (HttpStatusCode.NotFound, null));

            var first = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag(address)));
            var second = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag(address)));

            Assert.Equal(42.5f, first.Value);
            Assert.Equal(42.5f, second.Value);
            PIFakeHandler.Received resolve = Assert.Single(server.DataRequests, r => r.Path == lookup);
            Assert.Equal("path=" + address, resolve.Query);
            Assert.Equal(2, server.DataRequests.Count(r => r.Path == "streams/W1/value"));
        }

        [Fact]
        public async Task A_WebId_address_reads_the_stream_value_without_a_lookup()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.OK, Value));

            var value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag(WebId, "Double")));

            Assert.Equal(42.5, value.Value);
            PIFakeHandler.Received read = Assert.Single(server.DataRequests);
            Assert.Equal($"streams/{WebId}/value", read.Path);
            Assert.Equal(HttpMethod.Get, read.Method);
        }

        [Theory]
        [InlineData("Temperature")]
        [InlineData("Plant/Unit/Temperature")]
        [InlineData("")]
        [InlineData(null)]
        public async Task An_unsupported_address_reads_bad_without_a_request(string address)
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.OK, Value));

            var value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag(address)));

            Assert.Null(value.Value);
            Assert.Equal(StatusCodes.BadNodeIdInvalid.Code, value.StatusCode);
            Assert.Empty(server.DataRequests);
        }

        [Theory]
        [InlineData(HttpStatusCode.NotFound, null)]
        [InlineData(HttpStatusCode.OK, """{ "Name": "Temperature" }""")]
        [InlineData(HttpStatusCode.OK, "not json")]
        [InlineData(HttpStatusCode.OK, "")]
        public async Task An_address_the_server_cannot_resolve_reads_unknown(HttpStatusCode status, string lookupResponse)
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => r.Path == "attributes" ? (status, lookupResponse) : (HttpStatusCode.OK, Value));

            var value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag(AttributePath)));

            Assert.Null(value.Value);
            Assert.Equal(StatusCodes.BadNodeIdUnknown.Code, value.StatusCode);
            Assert.DoesNotContain(server.DataRequests, r => r.Path.StartsWith("streams/", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("""{ "Value": 7 }""", "Integer", 7)]
        [InlineData("""{ "Value": "on" }""", "String", "on")]
        [InlineData(" 21.5 ", "Double", 21.5)]
        [InlineData("1", "Boolean", true)]
        [InlineData("", "String", "")]
        public async Task A_value_without_a_timestamp_converts_to_the_tag_type(string content, string type, object expected)
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, content));

            Assert.Equal(expected, await asset.ReadAsync(Tag($"streams/{WebId}/value", type)));
        }

        [Theory]
        [InlineData("""{ "Value": "abc" }""", "Float")]
        [InlineData("abc", "Integer")]
        [InlineData("{ not json }", "Float")]
        [InlineData("99999", "Byte")]
        public async Task A_value_that_does_not_convert_reads_type_mismatch(string content, string type)
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, content));

            var value = Assert.IsType<AssetValue>(await asset.ReadAsync(Tag($"streams/{WebId}/value", type)));

            Assert.Null(value.Value);
            Assert.Equal(StatusCodes.BadTypeMismatch.Code, value.StatusCode);
        }

        [Fact]
        public async Task A_JSON_array_is_returned_as_text()
        {
            const string document = """[ { "Name": "A" } ]""";
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.OK, document));

            Assert.Equal(document, await asset.ReadAsync(Tag("attributes?path=x", "String")));
            Assert.Equal("attributes", Assert.Single(server.DataRequests).Path);
        }

        [Fact]
        public async Task Transport_failures_read_as_communication_and_timeout_errors()
        {
            (PIAsset asset, _) = await ConnectAsync(r => throw new HttpRequestException("connection refused"));
            Assert.Equal(StatusCodes.BadNoCommunication.Code, Assert.IsType<AssetValue>(await asset.ReadAsync(Tag(WebId))).StatusCode);

            (asset, _) = await ConnectAsync(r => throw new TaskCanceledException("timed out"));
            Assert.Equal(StatusCodes.BadTimeout.Code, Assert.IsType<AssetValue>(await asset.ReadAsync(Tag(WebId))).StatusCode);
        }

        [Fact]
        public async Task A_cancelled_read_is_not_reported_as_a_timeout()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, Value));
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asset.ReadAsync(Tag(WebId), cancellation.Token));
        }

        [Fact]
        public async Task A_null_tag_is_rejected()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, Value));

            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.ReadAsync(null));
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.WriteAsync(null, 1));
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.GetHistoryCapabilitiesAsync(null));
        }

        // ---------------------------
        // Writes
        // ---------------------------

        [Theory]
        [InlineData("12.5", "Float", JTokenType.Float, "12.5")]
        [InlineData("abc", "Float", JTokenType.String, "abc")]
        [InlineData("hello", "String", JTokenType.String, "hello")]
        [InlineData("7", "", JTokenType.String, "7")]
        [InlineData("7", "Integer", JTokenType.Integer, "7")]
        [InlineData(5, "Integer", JTokenType.Integer, "5")]
        [InlineData(true, "Boolean", JTokenType.Boolean, "True")]
        public async Task Writing_an_attribute_path_posts_the_converted_value_to_its_stream(object value, string type, JTokenType expectedType, string expected)
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => r.Path == "attributes"
                ? (HttpStatusCode.OK, """{ "WebId": "W1" }""")
                : (HttpStatusCode.Accepted, null));

            await asset.WriteAsync(Tag(AttributePath, type), value);

            PIFakeHandler.Received post = Assert.Single(server.DataRequests, r => r.Method == HttpMethod.Post);
            Assert.Equal("streams/W1/value", post.Path);
            var body = (JObject)PIHistoryMapping.Parse(post.Body);
            Assert.Equal("*", body.Value<string>("Timestamp"));
            Assert.Equal(expectedType, body["Value"].Type);
            Assert.Equal(expected, body["Value"].ToString());
        }

        [Theory]
        [InlineData("Temperature")]
        [InlineData("streamsets/" + WebId + "/value")]
        [InlineData("")]
        public async Task Writing_an_address_that_is_not_a_stream_throws_without_posting(string address)
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.Accepted, null));

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag(address), 1.0f));

            Assert.Contains($"'{address}'", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(server.Requests, r => r.Method == HttpMethod.Post);
        }

        [Fact]
        public async Task A_write_that_cannot_reach_the_server_throws()
        {
            (PIAsset asset, _) = await ConnectAsync(r => throw new HttpRequestException("connection refused"));

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag(WebId), 1.0f));

            Assert.Contains(WebId, error.Message, StringComparison.Ordinal);
        }

        // ---------------------------
        // Actions
        // ---------------------------

        private static MethodState Method(string name) => new(null) { BrowseName = new QualifiedName(name) };

        [Fact]
        public async Task An_action_posts_its_first_argument_and_returns_the_response()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => r.Path == "Reset" ? (HttpStatusCode.OK, """{ "Result": "done" }""") : (HttpStatusCode.NotFound, null));

            AssetActionResult result = await asset.ExecuteActionAsync(Method("Reset"), ["""{ "Mode": 1 }""", "ignored"]);

            Assert.Equal("""{ "Result": "done" }""", result.Status);
            Assert.Equal("""{ "Result": "done" }""", Assert.Single(result.Outputs));
            PIFakeHandler.Received post = Assert.Single(server.DataRequests);
            Assert.Equal(HttpMethod.Post, post.Method);
            Assert.Equal("""{ "Mode": 1 }""", post.Body);
        }

        [Fact]
        public async Task An_action_without_arguments_posts_an_empty_body()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.OK, "ok"));

            AssetActionResult result = await asset.ExecuteActionAsync(Method("Start"), null);
            await asset.ExecuteActionAsync(Method("Start"), new List<object> { null });

            Assert.Equal("ok", result.Status);
            Assert.All(server.DataRequests, r => Assert.Equal(string.Empty, r.Body));
            Assert.Equal(2, server.DataRequests.Length);
        }

        [Fact]
        public async Task A_failed_action_returns_no_status_and_no_outputs()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.InternalServerError, "boom"));

            AssetActionResult result = await asset.ExecuteActionAsync(Method("Reset"), ["x"]);

            Assert.Null(result.Status);
            Assert.Null(result.Outputs);
            Assert.False(result.IsSuccess);
        }

        [Fact]
        public async Task A_cancelled_action_throws()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, "ok"));
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asset.ExecuteActionAsync(Method("Reset"), ["x"], cancellation.Token));
        }

        // ---------------------------
        // History capabilities and unresolvable history addresses
        // ---------------------------

        [Theory]
        [InlineData("Temperature")]
        [InlineData("")]
        public async Task A_tag_whose_address_does_not_resolve_has_no_history(string address)
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.OK, """{ "DataReferencePlugIn": "PI Point" }"""));

            Assert.Null(await asset.GetHistoryCapabilitiesAsync(Tag(address)));
            Assert.Empty(server.DataRequests);
        }

        [Fact]
        public async Task A_stream_that_is_neither_attribute_nor_point_has_no_history()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.NotFound, null));

            Assert.Null(await asset.GetHistoryCapabilitiesAsync(Tag(WebId)));
            Assert.Equal([$"attributes/{WebId}", $"points/{WebId}"], server.DataRequests.Select(r => r.Path));
        }

        [Fact]
        public async Task A_failed_attribute_lookup_has_no_history_and_is_not_cached()
        {
            bool failing = true;
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => failing
                ? (HttpStatusCode.InternalServerError, null)
                : (HttpStatusCode.OK, """{ "DataReferencePlugIn": "PI Point" }"""));

            Assert.Null(await asset.GetHistoryCapabilitiesAsync(Tag(WebId)));
            Assert.DoesNotContain(server.DataRequests, r => r.Path.StartsWith("points/", StringComparison.Ordinal));

            failing = false;
            AssetHistoryCapabilities capabilities = await asset.GetHistoryCapabilitiesAsync(Tag(WebId));
            Assert.NotNull(capabilities);
            Assert.True(capabilities.Historizing);
        }

        [Fact]
        public async Task A_PI_point_with_an_invalid_document_is_archived_and_not_stepped()
        {
            (PIAsset asset, _) = await ConnectAsync(r => r.Path.StartsWith("attributes/", StringComparison.Ordinal)
                ? (HttpStatusCode.NotFound, null)
                : (HttpStatusCode.OK, "{ invalid"));

            AssetHistoryCapabilities capabilities = await asset.GetHistoryCapabilitiesAsync(Tag(WebId));

            Assert.NotNull(capabilities);
            Assert.True(capabilities.Historizing);
            Assert.False(capabilities.Stepped);
            Assert.Equal("PI Point", capabilities.Definition);
        }

        [Fact]
        public async Task An_escaped_stream_address_and_a_path_address_resolve_their_WebId()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => r.Path switch
            {
                "attributes" => (HttpStatusCode.OK, """{ "WebId": "W2" }"""),
                _ => (HttpStatusCode.OK, """{ "DataReferencePlugIn": "Table Lookup", "Step": "yes" }""")
            });

            AssetHistoryCapabilities escaped = await asset.GetHistoryCapabilitiesAsync(Tag("streams/W%2B1/value"));
            AssetHistoryCapabilities path = await asset.GetHistoryCapabilitiesAsync(Tag(AttributePath));

            Assert.False(escaped.Historizing);
            Assert.False(escaped.Stepped);
            Assert.Equal("Table Lookup", path.Definition);
            Assert.Contains(server.DataRequests, r => r.Path == "attributes/W+1");
            Assert.Contains(server.DataRequests, r => r.Path == "attributes/W2");
        }

        [Fact]
        public async Task History_operations_on_an_unresolvable_address_return_its_status()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.OK, "{}"));
            AssetTag tag = Tag("Temperature");
            uint invalid = StatusCodes.BadNodeIdInvalid.Code;

            Assert.Equal(invalid, (await asset.ReadRawAsync(tag, s_t0, s_t0.AddHours(1), 10, false)).StatusCode);
            Assert.Equal(invalid, (await asset.ReadProcessedAsync(tag, s_t0, s_t0.AddHours(1), TimeSpan.FromMinutes(10), "Average")).StatusCode);
            Assert.Equal(invalid, (await asset.ReadAtTimeAsync(tag, [s_t0])).StatusCode);
            Assert.Equal([invalid, invalid], await asset.UpdateAsync(tag, AssetHistoryUpdateType.Insert, [new AssetValue(1.0, 0, s_t0), new AssetValue(2.0, 0, s_t0)]));
            Assert.Equal(invalid, await asset.DeleteRawAsync(tag, s_t0, s_t0.AddHours(1)));
            Assert.Equal([invalid], await asset.DeleteAtTimeAsync(tag, [s_t0]));
            Assert.Empty(server.DataRequests);
        }

        [Fact]
        public async Task History_requests_that_fail_return_their_status()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => (HttpStatusCode.ServiceUnavailable, null));
            AssetTag tag = Tag(WebId);
            uint failed = StatusCodes.BadNoCommunication.Code;

            Assert.Equal(failed, (await asset.ReadRawAsync(tag, s_t0, s_t0.AddHours(1), 10, false)).StatusCode);
            Assert.Equal(failed, (await asset.ReadProcessedAsync(tag, s_t0, s_t0.AddHours(1), TimeSpan.FromMinutes(10), "Average")).StatusCode);
            Assert.Equal(failed, (await asset.ReadProcessedAsync(tag, s_t0.AddHours(1), s_t0, TimeSpan.FromMinutes(10), "Average")).StatusCode);
            Assert.Equal(failed, (await asset.ReadProcessedAsync(tag, s_t0, s_t0.AddHours(1), TimeSpan.FromMinutes(10), "Interpolative")).StatusCode);
            Assert.Equal(failed, (await asset.ReadProcessedAsync(tag, s_t0, s_t0.AddHours(1), TimeSpan.Zero, "Interpolative")).StatusCode);
            Assert.Equal(failed, (await asset.ReadAtTimeAsync(tag, [s_t0])).StatusCode);
            Assert.Equal([failed], await asset.UpdateAsync(tag, AssetHistoryUpdateType.InsertReplace, [new AssetValue(1.0, 0, s_t0)]));
            Assert.Equal(failed, await asset.DeleteRawAsync(tag, s_t0, s_t0.AddHours(1)));
            Assert.Equal([failed], await asset.DeleteAtTimeAsync(tag, [s_t0]));
            Assert.DoesNotContain(server.DataRequests, r => r.Method == HttpMethod.Post);

            int requests = server.Requests.Count;
            AssetHistoryReadResult<AssetValue> empty = await asset.ReadProcessedAsync(tag, s_t0, s_t0, TimeSpan.FromMinutes(10), "Average");
            Assert.Equal(StatusCodes.GoodNoData.Code, empty.StatusCode);
            Assert.Equal(requests, server.Requests.Count);
        }

        [Fact]
        public async Task A_backward_read_fails_when_the_partial_interval_summary_fails()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => r.Query.Contains("summaryDuration=1500s", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, """{ "Items": [] }""")
                : (HttpStatusCode.ServiceUnavailable, null));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(Tag(WebId), s_t0.AddHours(1), s_t0, TimeSpan.FromMinutes(25), "Average");

            Assert.Equal(StatusCodes.BadNoCommunication.Code, result.StatusCode);
            Assert.Empty(result.Values);
            Assert.Equal(2, server.DataRequests.Count(r => r.Path == $"streams/{WebId}/summary"));
        }

        [Fact]
        public async Task A_failed_removal_stops_deleting_raw_history()
        {
            (PIAsset asset, PIFakeHandler server) = await ConnectAsync(r => r.Method == HttpMethod.Post
                ? (HttpStatusCode.Forbidden, null)
                : (HttpStatusCode.OK, """{ "Items": [ { "Timestamp": "2024-01-01T09:00:00Z", "Value": 1.5 } ] }"""));

            uint status = await asset.DeleteRawAsync(Tag(WebId), s_t0, s_t0.AddHours(1));

            Assert.Equal(StatusCodes.BadUserAccessDenied.Code, status);
            Assert.Single(server.DataRequests, r => r.Method == HttpMethod.Post);
        }

        [Fact]
        public async Task A_history_response_that_is_not_JSON_is_a_decoding_error()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, "<html>maintenance</html>"));

            AssetHistoryReadResult<AssetValue> result = await asset.ReadRawAsync(Tag(WebId), s_t0, s_t0.AddHours(1), 10, false);

            Assert.Equal(StatusCodes.BadDecodingError.Code, result.StatusCode);
            Assert.Empty(result.Values);
        }

        [Fact]
        public async Task History_operations_reject_a_null_tag()
        {
            (PIAsset asset, _) = await ConnectAsync(r => (HttpStatusCode.OK, "{}"));

            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.ReadRawAsync(null, s_t0, null, 0, false));
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.ReadProcessedAsync(null, s_t0, s_t0, TimeSpan.Zero, "Average"));
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.ReadAtTimeAsync(null, []));
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.UpdateAsync(null, AssetHistoryUpdateType.Insert, []));
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.DeleteRawAsync(null, null, null));
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.DeleteAtTimeAsync(null, []));
        }
    }
}
