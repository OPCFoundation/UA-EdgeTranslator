namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using OCPPCentralSystem;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The central system builds the requests of its commands in the OCPP version that a charge
    /// point speaks and answers the OCPP-J frames that charge points send.
    /// </summary>
    public class OCPPBindingTests
    {
        [Fact]
        public void Ocpp16_requests_are_built_from_the_action_inputs()
        {
            Assert.Equal("{\"type\":\"Hard\"}", Payload(OCPP16Processor.BuildCentralSystemRequest("Reset", [])));
            Assert.Equal("{\"type\":\"Soft\"}", Payload(OCPP16Processor.BuildCentralSystemRequest("Reset", ["Soft"])));
            Assert.Equal("{\"connectorId\":1,\"type\":\"Operative\"}", Payload(OCPP16Processor.BuildCentralSystemRequest("ChangeAvailability", ["1", "Operative"])));
            Assert.Equal("{\"transactionId\":42}", Payload(OCPP16Processor.BuildCentralSystemRequest("RemoteStopTransaction", ["42"])));
            Assert.Equal("{}", Payload(OCPP16Processor.BuildCentralSystemRequest("GetConfiguration", [])));
            Assert.Equal("{\"key\":[\"a\",\"b\"]}", Payload(OCPP16Processor.BuildCentralSystemRequest("GetConfiguration", ["a", null, "b"])));
            Assert.Equal("{\"key\":\"HeartbeatInterval\",\"value\":\"\"}", Payload(OCPP16Processor.BuildCentralSystemRequest("ChangeConfiguration", ["HeartbeatInterval"])));
        }

        [Fact]
        public void An_ocpp16_charging_profile_on_connector_0_limits_the_charge_point()
        {
            OCPPRequest request = OCPP16Processor.BuildCentralSystemRequest("SetChargingProfile", ["0", "11000", "3"]);
            JObject profile = (JObject)request.Payload["csChargingProfiles"];

            Assert.Equal("SetChargingProfile", request.Action);
            Assert.Equal("ChargePointMaxProfile", (string)profile["chargingProfilePurpose"]);
            Assert.Equal(11000m, (decimal)profile["chargingSchedule"]["chargingSchedulePeriod"][0]["limit"]);
            Assert.Equal(3, (int)profile["chargingSchedule"]["chargingSchedulePeriod"][0]["numberPhases"]);
            Assert.Equal("TxDefaultProfile", (string)OCPP16Processor.BuildCentralSystemRequest("SetChargingProfile", ["1", "7400"]).Payload["csChargingProfiles"]["chargingProfilePurpose"]);
        }

        [Theory]
        [InlineData("Reset", new[] { "Immediate" })]
        [InlineData("ChangeAvailability", new[] { "1" })]
        [InlineData("RemoteStopTransaction", new[] { "abc" })]
        [InlineData("RemoteStartTransaction", new string[0])]
        [InlineData("SetChargingProfile", new[] { "1", "lots" })]
        [InlineData("SetVariables", new[] { null, "1", "C", "V" })]
        public void Invalid_ocpp16_requests_are_rejected(string action, string[] arguments)
        {
            Assert.Throws<ArgumentException>(() => OCPP16Processor.BuildCentralSystemRequest(action, arguments));
        }

        [Fact]
        public void Ocpp2_requests_use_the_successors_of_the_ocpp16_commands()
        {
            OCPPRequest start = OCPP21Processor.BuildCentralSystemRequest("RemoteStartTransaction", ["TAG1"]);
            Assert.Equal("RequestStartTransaction", start.Action);
            Assert.Equal("TAG1", (string)start.Payload["idToken"]["idToken"]);
            Assert.Equal("Central", (string)start.Payload["idToken"]["type"]);

            OCPPRequest stop = OCPP21Processor.BuildCentralSystemRequest("RemoteStopTransaction", ["tx-1"]);
            Assert.Equal("RequestStopTransaction", stop.Action);
            Assert.Equal("{\"transactionId\":\"tx-1\"}", Payload(stop));

            Assert.Equal("GetTransactionStatus", OCPP21Processor.BuildCentralSystemRequest("GetTransactionStatusRequest", []).Action);
            Assert.Equal("{\"type\":\"Immediate\"}", Payload(OCPP21Processor.BuildCentralSystemRequest("Reset", [])));
            Assert.Equal("{\"type\":\"Immediate\"}", Payload(OCPP21Processor.BuildCentralSystemRequest("Reset", ["Hard"])));
            Assert.Equal("{\"type\":\"OnIdle\"}", Payload(OCPP21Processor.BuildCentralSystemRequest("Reset", ["Soft"])));
            Assert.Equal("{\"operationalStatus\":\"Inoperative\"}", Payload(OCPP21Processor.BuildCentralSystemRequest("ChangeAvailability", ["0", "Inoperative"])));
            Assert.Equal("{\"operationalStatus\":\"Operative\",\"evse\":{\"id\":2}}", Payload(OCPP21Processor.BuildCentralSystemRequest("ChangeAvailability", ["2", "Operative"])));
            Assert.Equal("{\"evseId\":2,\"connectorId\":1}", Payload(OCPP21Processor.BuildCentralSystemRequest("UnlockConnector", ["2"])));
        }

        [Fact]
        public void Ocpp2_variables_are_addressed_by_component_and_variable()
        {
            JObject set = OCPP21Processor.BuildCentralSystemRequest("SetVariables", [null, "30", "OCPPCommCtrlr", "HeartbeatInterval"]).Payload;
            JObject get = OCPP21Processor.BuildCentralSystemRequest("GetVariables", ["Target", "SmartChargingCtrlr", "Enabled"]).Payload;

            Assert.Equal(
                "{\"setVariableData\":[{\"attributeValue\":\"30\",\"component\":{\"name\":\"OCPPCommCtrlr\"},\"variable\":{\"name\":\"HeartbeatInterval\"}}]}",
                set.ToString(Newtonsoft.Json.Formatting.None));
            Assert.Equal(
                "{\"getVariableData\":[{\"component\":{\"name\":\"SmartChargingCtrlr\"},\"variable\":{\"name\":\"Enabled\"},\"attributeType\":\"Target\"}]}",
                get.ToString(Newtonsoft.Json.Formatting.None));
        }

        [Fact]
        public void An_ocpp2_charging_profile_on_evse_0_limits_the_charging_station()
        {
            JObject profile = (JObject)OCPP21Processor.BuildCentralSystemRequest("SetChargingProfile", ["0", "22000"]).Payload["chargingProfile"];

            Assert.Equal("ChargingStationMaxProfile", (string)profile["chargingProfilePurpose"]);
            Assert.Equal(22000m, (decimal)profile["chargingSchedule"][0]["chargingSchedulePeriod"][0]["limit"]);
        }

        [Theory]
        [InlineData("ChangeConfiguration", new[] { "HeartbeatInterval", "30" })]
        [InlineData("GetConfiguration", new string[0])]
        [InlineData("Reset", new[] { "Later" })]
        [InlineData("SetVariables", new[] { null, "30", "OCPPCommCtrlr" })]
        [InlineData("GetVariables", new[] { "Bogus", "C", "V" })]
        [InlineData("DataTransfer", new string[0])]
        public void Invalid_ocpp2_requests_are_rejected(string action, string[] arguments)
        {
            Assert.Throws<ArgumentException>(() => OCPP21Processor.BuildCentralSystemRequest(action, arguments));
        }

        [Theory]
        [InlineData("ocpp1.6")]
        [InlineData("ocpp2.0.1")]
        [InlineData("ocpp2.1")]
        public async Task A_call_is_answered_with_a_call_result(string subProtocol)
        {
            JArray response = await ProcessAsync(subProtocol, "[2,\"m1\",\"Heartbeat\",{}]");

            Assert.Equal(3, (int)response[0]);
            Assert.Equal("m1", (string)response[1]);
            Assert.NotNull(response[2]["currentTime"]);
        }

        [Fact]
        public async Task A_notification_is_confirmed_with_an_empty_payload()
        {
            string chargePoint = "cp-" + Guid.NewGuid().ToString("N");
            try
            {
                JArray response = await ProcessAsync("ocpp1.6", "[2,\"m2\",\"StatusNotification\",{\"connectorId\":1,\"errorCode\":\"NoError\",\"status\":\"Available\"}]", chargePoint);

                Assert.Equal("[3,\"m2\",{}]", response.ToString(Newtonsoft.Json.Formatting.None));
            }
            finally
            {
                OCPPCentralSystemAsset.ChargePoints.TryRemove(chargePoint, out _);
            }
        }

        [Theory]
        [InlineData("ocpp1.6", "[2,\"m3\",\"Bogus\",{}]", "NotImplemented")]
        [InlineData("ocpp2.0.1", "[2,\"m3\",\"Bogus\",{}]", "NotImplemented")]
        [InlineData("ocpp1.6", "[2,\"m3\",\"Heartbeat\"]", "FormationViolation")]
        [InlineData("ocpp2.1", "[2,\"m3\",\"Heartbeat\",[]]", "FormatViolation")]
        [InlineData("ocpp1.6", "[2,\"m3\",\"MeterValues\",{\"connectorId\":\"one\",\"meterValue\":[]}]", "FormationViolation")]
        public async Task A_call_that_cannot_be_processed_is_answered_with_a_call_error(string subProtocol, string frame, string errorCode)
        {
            JArray response = await ProcessAsync(subProtocol, frame);

            Assert.Equal(4, (int)response[0]);
            Assert.Equal("m3", (string)response[1]);
            Assert.Equal(errorCode, (string)response[2]);
            Assert.Equal(JTokenType.Object, response[4].Type);
        }

        [Theory]
        [InlineData("ocpp1.6", "[2,7,\"Heartbeat\",{}]")]
        [InlineData("ocpp1.6", "[3,\"unknown\",{}]")]
        [InlineData("ocpp1.6", "[4,\"unknown\",\"GenericError\",\"\",{}]")]
        [InlineData("ocpp1.6", "[6,\"m4\",\"Heartbeat\",{}]")]
        [InlineData("ocpp2.1", "[6,\"m4\",\"Heartbeat\",{}]")]
        [InlineData("ocpp1.6", "[9,\"m4\"]")]
        [InlineData("ocpp1.5", "[2,\"m4\",\"Heartbeat\",{}]")]
        public async Task Responses_sends_and_unknown_frames_are_not_answered(string subProtocol, string frame)
        {
            Assert.Null(await WebsocketJsonMiddlewareOCPP.ProcessMessageAsync("cp-" + Guid.NewGuid().ToString("N"), subProtocol, JArray.Parse(frame)));
        }

        [Fact]
        public void A_call_error_has_an_empty_error_details_object()
        {
            Assert.Equal("[4,\"m5\",\"InternalError\",\"\",{}]", WebsocketJsonMiddlewareOCPP.BuildCallError("m5", "InternalError", null));
        }

        [Fact]
        public async Task A_call_to_a_charge_point_that_is_not_connected_fails()
        {
            string chargePoint = "missing-" + Guid.NewGuid().ToString("N");

            OCPPCallResult result = await WebsocketJsonMiddlewareOCPP.SendCallAsync(chargePoint, "Reset", new JObject { ["type"] = "Hard" }, TimeSpan.FromMilliseconds(200));

            Assert.False(result.IsSuccess);
            Assert.Contains(chargePoint, result.ErrorDescription);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WebsocketJsonMiddlewareOCPP.ExecuteCommandAsync(chargePoint, "Reset", [], TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public void Call_results_describe_their_outcome()
        {
            Assert.True(OCPPCallResult.Succeeded("{}").IsSuccess);
            Assert.Contains("NotSupported", OCPPCallResult.CallError("NotSupported", "no").ToString());
            Assert.False(OCPPCallResult.Failed("gone").IsSuccess);
        }

        private static string Payload(OCPPRequest request) => request.Payload.ToString(Newtonsoft.Json.Formatting.None);

        private static async Task<JArray> ProcessAsync(string subProtocol, string frame, string chargePoint = null)
        {
            string response = await WebsocketJsonMiddlewareOCPP.ProcessMessageAsync(chargePoint ?? "cp-" + Guid.NewGuid().ToString("N"), subProtocol, JArray.Parse(frame));
            Assert.NotNull(response);
            return JArray.Parse(response);
        }
    }
}
