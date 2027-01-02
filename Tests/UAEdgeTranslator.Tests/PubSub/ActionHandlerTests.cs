namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;
    using static PubSubTest;

    public sealed class ActionHandlerTests
    {
        private const string Pressure = "nsu=" + FakeDataSource.Namespace + ";s=pressure";

        private readonly FakeDataSource _source = new();
        private readonly ControlDiagnostics _diagnostics = new();

        private static string Request(int target, string payload, string header = "") =>
            $$"""{"MessageId":"1","MessageType":"ua-action-request"{{header}},"Messages":[{"DataSetWriterId":5,"ActionTargetId":{{target}},"RequestId":9,"Payload":{{payload}}}]}""";

        private async Task<JsonElement> HandleAsync(string request)
        {
            (string Response, string ResponseAddress)? result = await new ActionHandler(_source, "line1", _diagnostics).HandleAsync(Json(request), null, default);
            return Json(result.Value.Response);
        }

        private static string Result(JsonElement response) => response.GetProperty("Messages")[0].GetProperty("Payload").GetProperty("Result").GetString();

        private static string Error(JsonElement response) => response.GetProperty("Messages")[0].GetProperty("Payload").GetProperty("Error").GetString();

        private static uint Status(JsonElement response) => response.GetProperty("Messages")[0].GetProperty("Status").GetUInt32();

        [Fact]
        public async Task The_response_refers_to_its_request()
        {
            (string Response, string ResponseAddress)? result = await new ActionHandler(_source, "line1", _diagnostics).HandleAsync(
                Json(Request(1, $$"""{"NodeId":"{{Pressure}}"}""", ""","CorrelationData":"AQID","RequestorId":"me","ResponseAddress":"plant/answers" """)), null, default);
            JsonElement response = Json(result.Value.Response);

            Assert.Equal("plant/answers", result.Value.ResponseAddress);
            Assert.Equal("ua-action-response", response.GetProperty("MessageType").GetString());
            Assert.Equal("line1", response.GetProperty("PublisherId").GetString());
            Assert.Equal("AQID", response.GetProperty("CorrelationData").GetString());
            Assert.Equal("me", response.GetProperty("RequestorId").GetString());
            JsonElement message = response.GetProperty("Messages")[0];
            Assert.Equal(5, message.GetProperty("DataSetWriterId").GetInt32());
            Assert.Equal(1, message.GetProperty("ActionTargetId").GetInt32());
            Assert.Equal(9, message.GetProperty("RequestId").GetInt32());
            Assert.Equal(2, message.GetProperty("ActionState").GetInt32());
            Assert.Equal(0u, Status(response));
            Assert.Equal("42.5", Result(response));
            CommandRecord record = Assert.Single(_diagnostics.Recent);
            Assert.Equal(("Read", Pressure, true), (record.Command, record.Target, record.Succeeded));
        }

        [Fact]
        public async Task A_value_with_a_bad_status_is_an_error()
        {
            _source.Read = (_, _) => Task.FromResult(new DataValue(new Variant(1), StatusCodes.BadNoCommunication));

            JsonElement response = await HandleAsync(Request(1, $$"""{"NodeId":"{{Pressure}}"}"""));

            Assert.Equal(StatusCodes.BadNoCommunication, Status(response));
            Assert.Contains("cannot be read", Error(response), StringComparison.Ordinal);
            Assert.Equal(1, _diagnostics.Failed);
        }

        [Fact]
        public async Task History_is_read_for_the_requested_period()
        {
            string result = Result(await HandleAsync(Request(2, $$"""{"NodeId":"{{Pressure}}","StartTime":"2026-01-01T00:00:00Z","EndTime":"2026-01-02T00:00:00Z"}""")));

            Assert.Equal("2026-01-01T00:00:00.0000000Z=1,2026-01-02T00:00:00.0000000Z=2", result);
            Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Assert.Single(_source.HistoryReads).Start);
        }

        [Theory]
        [InlineData("""{"UaType":11,"Value":7.5}""")]
        [InlineData("""{"Type":11,"Body":7.5}""")]
        public async Task Both_encodings_of_a_value_to_write_are_understood(string value)
        {
            JsonElement response = await HandleAsync(Request(3, $$"""{"NodeId":"{{Pressure}}","ValueToWrite":{{value}}}"""));

            Assert.Equal(0u, Status(response));
            (NodeId node, Variant written) = Assert.Single(_source.Writes);
            Assert.Equal("pressure", node.IdentifierAsString);
            Assert.Equal(new Variant(7.5), written);
        }

        // OPC UA JSON holds 64-bit integers as text, but senders often use numbers.
        [Theory]
        [InlineData("""{"UaType":8,"Value":-7}""", "-7")]
        [InlineData("""{"UaType":8,"Value":"-7"}""", "-7")]
        [InlineData("""{"UaType":9,"Value":18446744073709551615}""", "18446744073709551615")]
        [InlineData("""{"UaType":8,"Value":[1,"2"]}""", "[1,2]")]
        public async Task Integers_of_64_bits_may_be_numbers(string value, string expected)
        {
            JsonElement response = await HandleAsync(Request(3, $$"""{"NodeId":"{{Pressure}}","ValueToWrite":{{value}}}"""));

            Assert.Equal(0u, Status(response));
            Variant written = Assert.Single(_source.Writes).Value;
            Assert.Equal(expected, written.TryGetValue(out ArrayOf<long> integers) ? JsonSerializer.Serialize(integers.ToArray()) : written.ToString());
        }

        [Fact]
        public async Task Methods_are_called_with_their_arguments()
        {
            string result = Result(await HandleAsync(Request(
                4,
                $$"""{"ParentNodeId":"nsu={{FakeDataSource.Namespace}};s=pump","MethodNodeId":"nsu={{FakeDataSource.Namespace}};s=start","Arguments":[{"Type":6,"Body":3},{"UaType":12,"Value":"fast"}]}""")));

            Assert.Equal("started,7", result);
            (NodeId parent, NodeId method, var arguments) = Assert.Single(_source.Calls);
            Assert.Equal("pump", parent.IdentifierAsString);
            Assert.Equal("start", method.IdentifierAsString);
            Assert.Equal([new Variant(3), new Variant("fast")], arguments);
        }

        // UA Cloud Action sends null or an empty text when no object is configured.
        [Theory]
        [InlineData("")]
        [InlineData("\"ParentNodeId\":null,")]
        [InlineData("\"ParentNodeId\":\"\",")]
        public async Task Methods_can_be_called_without_naming_their_object(string parentNodeId)
        {
            Assert.Equal("started,7", Result(await HandleAsync(Request(4, $$"""{{{parentNodeId}}"MethodNodeId":"nsu={{FakeDataSource.Namespace}};s=start"}"""))));

            Assert.True(Assert.Single(_source.Calls).Object.IsNull);
        }

        [Theory]
        [InlineData(1, "{}", "The NodeId is missing.")]
        [InlineData(1, """{"NodeId":"nsu=http://unknown/;s=x"}""", "is not a node of this translator")]
        [InlineData(1, """{"NodeId":"what?"}""", "is not a valid NodeId")]
        [InlineData(3, """{"NodeId":"i=1"}""", "ValueToWrite is missing")]
        [InlineData(3, """{"NodeId":"i=1","ValueToWrite":5}""", "ValueToWrite")]
        [InlineData(9, "{}", "Action target 9 is not supported.")]
        public async Task A_request_that_cannot_be_executed_is_answered_with_the_reason(int target, string payload, string expected)
        {
            JsonElement response = await HandleAsync(Request(target, payload));

            Assert.True(StatusCode.IsBad(Status(response)));
            Assert.Contains(expected, Error(response), StringComparison.Ordinal);
        }

        [Fact]
        public async Task An_operation_that_takes_too_long_times_out()
        {
            _source.Read = async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return default;
            };

            JsonElement response = await HandleAsync(Request(1, $$"""{"NodeId":"{{Pressure}}"}""", ""","TimeoutHint":100"""));

            Assert.Equal(StatusCodes.BadTimeout, Status(response));
        }

        [Fact]
        public async Task Outdated_and_invalid_requests_get_no_response()
        {
            var handler = new ActionHandler(_source, "line1", _diagnostics);
            string request = Request(1, $$"""{"NodeId":"{{Pressure}}"}""");

            Assert.Null(await handler.HandleAsync(Json(Request(1, "{}", ""","Timestamp":"2020-01-01T00:00:00Z" """)), null, default));
            Assert.Null(await handler.HandleAsync(Json(request), DateTime.UtcNow.AddMinutes(-1), default));
            Assert.Null(await handler.HandleAsync(Json("""{"MessageType":"ua-action-request","Messages":"none"}"""), null, default));
            Assert.Equal(3, _diagnostics.Discarded);
            Assert.NotNull(await handler.HandleAsync(Json(request), DateTime.UtcNow, default));
        }

        [Fact]
        public void The_dashboard_shows_only_the_last_commands()
        {
            for (int i = 0; i < 60; i++)
            {
                _diagnostics.Record("Read", i.ToString(System.Globalization.CultureInfo.InvariantCulture), "ok", true);
            }

            Assert.Equal(50, _diagnostics.Recent.Count);
            Assert.Equal("59", _diagnostics.Recent[0].Target);
            Assert.Equal(60, _diagnostics.Succeeded);
        }

        [Theory]
        [InlineData("nsu=http://opcfoundation.org/UA/pump/;s=pressure")]
        [InlineData("http://opcfoundation.org/UA/pump/;s=pressure")]
        [InlineData(" ns=1;s=pressure ")]
        public void Node_ids_are_accepted_in_all_notations(string text)
        {
            Assert.Equal(Pressure, PublishedNodeId.Normalize(text, _source.MessageContext.NamespaceUris));
            Assert.Equal("nsu=http://unknown/;s=x", PublishedNodeId.Normalize("nsu=http://unknown/;s=x", _source.MessageContext.NamespaceUris));
        }
    }
}
