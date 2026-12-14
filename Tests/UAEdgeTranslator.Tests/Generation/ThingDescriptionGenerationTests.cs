namespace Opc.Ua.Edge.Translator.Tests.Generation
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Generation;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Drivers that cannot browse their assets throw <see cref="NotImplementedException"/>, and the
    /// Thing Description GitHub Copilot generates for such an asset instead is normalized and
    /// checked with the asset's driver before it is offered for review.
    /// </summary>
    public class ThingDescriptionGenerationTests
    {
        private const string ModbusEndpoint = "modbus+tcp://10.0.0.5:502/1";

        private static readonly ThingDescriptionRequest s_modbusRequest = new("pac", ModbusEndpoint, "Siemens", "SENTRON PAC4200");

        public static TheoryData<string> UnbrowsableSchemes => new() { "modbus+tcp", "modbus+rtu", "http", "matter", "lorawan", "knx", "mcp" };

        private static IProtocolDriver Driver(string scheme) => scheme switch
        {
            "modbus+tcp" => new ModbusTCPProtocolDriver(),
            "modbus+rtu" => new ModbusRTUProtocolDriver(),
            "http" => new HTTPClientProtocolDriver(),
            "matter" => new MatterProtocolDriver(),
            "lorawan" => new LoRaWANProtocolDriver(),
            "knx" => new KnxProtocolDriver(),
            "mcp" => new MitsubishiProtocolDriver(),
            _ => throw new ArgumentOutOfRangeException(nameof(scheme))
        };

        private static string Endpoint(string scheme) => scheme switch
        {
            "modbus+tcp" => ModbusEndpoint,
            "modbus+rtu" => "modbus+rtu://COM3:9600/1",
            "http" => "http://10.0.0.5/",
            "matter" => "matter://10.0.0.5:5540/1",
            "lorawan" => "lorawan://10.0.0.5:1700/a84041000181c61d",
            "knx" => "knx://10.0.0.5:3671",
            "mcp" => "mcp://10.0.0.5:5007",
            _ => throw new ArgumentOutOfRangeException(nameof(scheme))
        };

        private static string ModbusTd(string properties) => $$"""
            {
              "@context": ["https://www.w3.org/2022/wot/td/v1.1", {"modv": "https://www.w3.org/2019/wot/modbus#"}],
              "@type": ["tm:ThingModel"],
              "title": "Siemens SENTRON PAC4200",
              "properties": { {{properties}} }
            }
            """;

        private const string VoltageL1 = """
            "voltageL1": {"type":"number","readOnly":true,"unit":"V","forms":[{"href":"1?quantity=2","op":["readproperty","observeproperty"],"modv:type":"xsd:float","modv:entity":"HoldingRegister","modv:mostSignificantByte":true,"modv:mostSignificantWord":true,"modv:pollingTime":1000}]}
            """;

        [Theory]
        [MemberData(nameof(UnbrowsableSchemes))]
        public async Task Drivers_that_cannot_browse_their_assets_say_so(string scheme)
        {
            IProtocolDriver driver = Driver(scheme);

            NotImplementedException ex = await Assert.ThrowsAsync<NotImplementedException>(() => driver.BrowseAndGenerateTDAsync("asset", Endpoint(scheme)));

            Assert.Equal(scheme, driver.Scheme);
            Assert.Contains("Thing Description", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [MemberData(nameof(UnbrowsableSchemes))]
        public void Every_unbrowsable_binding_has_an_example_its_driver_accepts(string scheme)
        {
            Assert.Contains(scheme, BindingExamples.Schemes);

            JObject example = BindingExamples.Get(scheme);

            Assert.NotNull(example);
            Assert.DoesNotContain(example.Descendants().OfType<JProperty>(), p => p.Name.StartsWith("uav:", StringComparison.Ordinal));
            Assert.All(new[] { "properties", "actions", "events" }, a => Assert.True(((example[a] as JObject)?.Count ?? 0) <= 4));

            ThingDescriptionRequest request = new("example", Endpoint(scheme), "Acme", "Example");
            JObject normalized = ThingDescriptionNormalizer.Normalize(example, request, BindingExamples.Get(scheme));
            Assert.Empty(ThingDescriptionNormalizer.Validate(normalized, Driver(scheme), out ThingDescription parsed));
            Assert.True(ThingDescriptionNormalizer.CountDataPoints(parsed) > 0);
        }

        [Fact]
        public void There_is_no_example_for_an_unknown_binding()
        {
            Assert.Null(BindingExamples.Get("nosuchprotocol"));
            Assert.Null(BindingExamples.Get(null));
        }

        [Fact]
        public void Normalize_makes_a_thing_description_for_the_requested_asset()
        {
            JObject td = JObject.Parse(ModbusTd(VoltageL1));
            td["name"] = "wrong";
            td["base"] = "modbus+tcp://192.168.1.1:502/9";
            ((JObject)td["properties"]["voltageL1"])["uav:mapToNodeId"] = "nsu=http://opcfoundation.org/UA/Machinery/;i=1";
            ((JArray)td["@context"]).Add(new JObject { ["machinery"] = "http://opcfoundation.org/UA/Machinery/" });

            JObject normalized = ThingDescriptionNormalizer.Normalize(td, s_modbusRequest, BindingExamples.Get("modbus+tcp"));

            Assert.Equal("pac", (string)normalized["name"]);
            Assert.Equal(ThingDescriptionId.FromAssetName("pac"), (string)normalized["id"]);
            Assert.StartsWith(ModbusEndpoint, (string)normalized["base"], StringComparison.Ordinal);
            Assert.Equal(["Thing"], normalized["@type"].Values<string>());
            Assert.Equal("Siemens SENTRON PAC4200", (string)normalized["title"]);
            Assert.Equal("nosec", (string)normalized["securityDefinitions"]["nosec_sc"]["scheme"]);
            Assert.Equal(["nosec_sc"], normalized["security"].Values<string>());
            Assert.Equal(ThingDescriptionNormalizer.TdContext, (string)normalized["@context"][0]);
            Assert.NotNull(normalized["@context"][1]["modv"]);
            Assert.Null(normalized["@context"][1]["machinery"]);
            Assert.DoesNotContain("uav:", normalized.ToString(), StringComparison.Ordinal);
            Assert.Equal(["@context", "id", "securityDefinitions", "security", "@type", "name", "base", "title", "properties"], normalized.Properties().Select(p => p.Name));
        }

        [Fact]
        public void Normalize_defaults_the_title_to_the_product_and_keeps_existing_security()
        {
            JObject td = JObject.Parse("""{"securityDefinitions":{"basic_sc":{"scheme":"basic","in":"header"}},"properties":{}}""");

            JObject normalized = ThingDescriptionNormalizer.Normalize(td, s_modbusRequest with { Revision = "V3.2" }, null);

            Assert.Equal("Siemens SENTRON PAC4200 V3.2", (string)normalized["title"]);
            Assert.Equal(["basic_sc"], normalized["security"].Values<string>());
            Assert.Equal(ModbusEndpoint, (string)normalized["base"]);
            Assert.Single((JArray)normalized["@context"]);
        }

        [Fact]
        public async Task An_agent_submission_the_driver_accepts_is_kept()
        {
            List<string> progress = new();
            ThingDescriptionAgentTools tools = new(s_modbusRequest, new ModbusTCPProtocolDriver(), new SynchronousProgress(progress));

            string example = await tools.GetBindingExampleAsync();
            string answer = await tools.SubmitThingDescriptionAsync(ModbusTd(VoltageL1 + "," + VoltageL1.Replace("voltageL1", "voltageL2", StringComparison.Ordinal).Replace("\"1?quantity", "\"3?quantity", StringComparison.Ordinal)));

            Assert.Contains("modv:", example, StringComparison.Ordinal);
            Assert.Contains(ModbusEndpoint, example, StringComparison.Ordinal);
            Assert.StartsWith("Accepted with 2 data point(s)", answer, StringComparison.Ordinal);
            Assert.Equal(2, tools.DataPointCount);
            Assert.Empty(tools.LastErrors);
            Assert.Equal(1, tools.Submissions);
            JObject accepted = JObject.Parse(tools.AcceptedJson);
            Assert.Equal("pac", (string)accepted["name"]);
            Assert.NotEmpty(progress);
        }

        [Theory]
        [InlineData("not json", "not a JSON object")]
        [InlineData("""{"title":"{{TITLE}}","properties":{"p":{"type":"number","forms":[{"href":"1?quantity=2","modv:type":"xsd:float","modv:entity":"HoldingRegister"}]}}}""", "placeholder")]
        [InlineData("""{"properties":{}}""", "at least one property")]
        [InlineData("""{"properties":{"p":{"type":"number"}}}""", "neither a form nor a const")]
        [InlineData("""{"properties":{"p":{"type":"number","forms":[{"op":["readproperty"],"modv:type":"xsd:float","modv:entity":"HoldingRegister"}]}}}""", "has no href")]
        [InlineData("""{"properties":{"p":{"type":"number","forms":[{"href":"1?quantity=2","modv:type":"xsd:float","modv:entity":"Register"}]}}}""", "modbus+tcp driver rejects its form")]
        [InlineData("""{"properties":{"p":{"type":"integer","forms":[{"href":"209?quantity=2","modv:type":"xsd:unsignedLong","modv:entity":"HoldingRegister"}]}}}""", "use xsd:unsignedInt")]
        [InlineData("""{"properties":{"p":{"type":"number","forms":[{"href":"1?quantity=2","modv:type":"xsd:float","modv:entity":"HoldingRegister"}]}},"actions":{"reset":{"forms":[]}}}""", "Action 'reset' has no form")]
        public async Task An_agent_submission_with_problems_is_rejected_with_the_reasons(string submission, string reason)
        {
            ThingDescriptionAgentTools tools = new(s_modbusRequest, new ModbusTCPProtocolDriver());

            string answer = await tools.SubmitThingDescriptionAsync(submission);

            Assert.StartsWith("Rejected.", answer, StringComparison.Ordinal);
            Assert.Contains(reason, answer, StringComparison.Ordinal);
            Assert.Contains(tools.LastErrors, e => e.Contains(reason, StringComparison.Ordinal));
            Assert.Null(tools.AcceptedJson);
        }

        [Fact]
        public async Task A_rejected_submission_can_be_corrected()
        {
            ThingDescriptionAgentTools tools = new(s_modbusRequest, new ModbusTCPProtocolDriver());

            await tools.SubmitThingDescriptionAsync(ModbusTd(VoltageL1.Replace("HoldingRegister", "Register", StringComparison.Ordinal)));
            string answer = await tools.SubmitThingDescriptionAsync(ModbusTd(VoltageL1));

            Assert.StartsWith("Accepted", answer, StringComparison.Ordinal);
            Assert.Equal(2, tools.Submissions);
            Assert.Empty(tools.LastErrors);
        }

        [Fact]
        public async Task The_agent_can_report_an_unknown_device()
        {
            ThingDescriptionAgentTools tools = new(s_modbusRequest, new ModbusTCPProtocolDriver());

            string answer = await tools.ReportUnknownDeviceAsync("  I do not know the register map of this meter.  ");

            Assert.Equal("Noted. Stop here.", answer);
            Assert.Equal("I do not know the register map of this meter.", tools.UnknownDeviceReason);
            Assert.Null(tools.AcceptedJson);
        }

        [Fact]
        public void Request_product_joins_make_model_and_revision()
        {
            Assert.Equal("Siemens SENTRON PAC4200", s_modbusRequest.Product);
            Assert.Equal("Siemens SENTRON PAC4200 V3.2", (s_modbusRequest with { Revision = " V3.2 " }).Product);
        }

        [Fact]
        public void A_failed_generation_carries_only_the_error()
        {
            ThingDescriptionGenerationResult failed = ThingDescriptionGenerationResult.Failed("no token");

            Assert.False(failed.Succeeded);
            Assert.Equal("no token", failed.Error);
            Assert.Null(failed.Json);
        }

        private sealed class SynchronousProgress(List<string> reports) : IProgress<string>
        {
            public void Report(string value) => reports.Add(value);
        }
    }
}
