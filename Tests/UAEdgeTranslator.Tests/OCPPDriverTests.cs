namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using OCPPCentralSystem;
    using OCPPCentralSystem.Models;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The OCPP driver is a central system that charge points connect to. Its asset serves
    /// connector meter values and status from the charge points that have connected and
    /// forwards actions to them.
    /// </summary>
    public class OCPPDriverTests
    {
        // Every driver instance starts the central system's web host, so share one.
        private static readonly OCPPProtocolDriver Driver = new();

        [Fact]
        public void The_driver_advertises_the_ocpp_binding()
        {
            Assert.Equal("ocpp", Driver.Scheme);
            Assert.Equal("https://www.w3.org/2026/wot/ocpp", Driver.WoTBindingUri);
        }

        [Fact]
        public async Task Connected_charge_points_are_discovered()
        {
            using ChargePointScope scope = new();

            Assert.Contains("ocpp://" + scope.Id, await Driver.DiscoverAsync());
        }

        [Fact]
        public async Task Browsing_a_connected_charge_point_adds_meter_and_status_properties_per_connector()
        {
            using ChargePointScope scope = new(1, 2);
            string endpoint = "ocpp://" + scope.Id;

            ThingDescription td = await Driver.BrowseAndGenerateTDAsync("charger", endpoint);

            Assert.Equal("charger", td.Name);
            Assert.Equal(endpoint, td.Base);
            Assert.Equal(
                new[] { "Connector1Meter", "Connector1Status", "Connector2Meter", "Connector2Status" },
                td.Properties.Keys.OrderBy(k => k, StringComparer.Ordinal));
            GenericForm meter = (GenericForm)td.Properties["Connector2Meter"].Forms[0];
            Assert.Equal(endpoint + "?2", meter.Href);
            Assert.Equal(TypeString.Float, meter.Type);
            Assert.Equal(TypeEnum.Number, td.Properties["Connector2Meter"].Type);
            Assert.Equal(TypeString.String, ((GenericForm)td.Properties["Connector1Status"].Forms[0]).Type);
            Assert.All(td.Properties.Values, p => Assert.True(p.ReadOnly));
        }

        [Fact]
        public async Task Browsing_offers_the_central_system_commands_as_actions()
        {
            ThingDescription td = await Driver.BrowseAndGenerateTDAsync("charger", "ocpp://unknown-" + Guid.NewGuid().ToString("N"));

            Assert.Empty(td.Properties);
            Assert.Equal(
                new[]
                {
                    "ChangeAvailability", "ChangeConfiguration", "ClearCache", "GetConfiguration", "GetTransactionStatusRequest", "GetVariables",
                    "RemoteStartTransaction", "RemoteStopTransaction", "Reset", "SetChargingProfile", "SetVariables", "UnlockConnector"
                },
                td.Actions.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.All(td.Actions.Values, a => Assert.Contains("ChargePointId", a.Input.Properties.Keys));
            Assert.Equal(4, td.Actions["SetChargingProfile"].Input.Properties.Count);
        }

        [Fact]
        public async Task Creating_an_asset_returns_the_central_system_without_contacting_the_charge_point()
        {
            AssetConnection connection = await Driver.CreateAndConnectAssetAsync(new ThingDescription { Base = "ocpp://charger" });

            Assert.IsType<OCPPCentralSystemAsset>(connection.Asset);
            Assert.Equal(1, connection.UnitId);
            Assert.True(connection.Asset.IsConnected);
            Assert.Equal(string.Empty, connection.Asset.GetRemoteEndpoint());

            await connection.Asset.ConnectAsync("ignored", 0);
            await connection.Asset.DisconnectAsync();
            Assert.True(connection.Asset.IsConnected);
        }

        [Theory]
        [InlineData("modbus://charger")]
        [InlineData("ocpp://charger/1")]
        [InlineData("ocpp:charger")]
        public async Task Creating_an_asset_rejects_other_addresses(string baseAddress)
        {
            await Assert.ThrowsAsync<Exception>(() => Driver.CreateAndConnectAssetAsync(new ThingDescription { Base = baseAddress }));
        }

        [Fact]
        public void The_driver_creates_tags_from_generic_forms()
        {
            string form = "{\"href\":\"ocpp://charger?1\",\"type\":\"xsd:float\",\"pollingTime\":1000}";

            AssetTag tag = Driver.CreateTag(new ThingDescription(), form, "charger", 1, "Connector1Meter", "nsu=urn:x;i=3", "Value");

            Assert.Equal("Connector1Meter", tag.Name);
            Assert.Equal("ocpp://charger?1", tag.Address);
            Assert.Equal("Float", tag.Type);
            Assert.Equal("nsu=urn:x;i=3", tag.MappedUAExpandedNodeID);
            Assert.Equal("Value", tag.MappedUAFieldPath);
        }

        [Fact]
        public async Task Reading_a_meter_returns_the_latest_reading()
        {
            using ChargePointScope scope = new(1, 2);
            scope.ChargePoint.Connectors[1].MeterReadings.Add(new MeterReading { MeterValue = 100 });
            scope.ChargePoint.Connectors[1].MeterReadings.Add(new MeterReading { MeterValue = 250 });
            IAsset asset = await CreateAssetAsync();

            Assert.Equal("250", await asset.ReadAsync(Tag(scope, "Connector1Meter", 1)));
            Assert.Equal("0", await asset.ReadAsync(Tag(scope, "Connector2Meter", 2)));
        }

        [Fact]
        public async Task Reading_a_status_returns_the_connector_status()
        {
            using ChargePointScope scope = new(1);
            scope.ChargePoint.Connectors[1].Status = "Charging";
            IAsset asset = await CreateAssetAsync();

            Assert.Equal("Charging", await asset.ReadAsync(Tag(scope, "Connector1Status", 1)));
        }

        [Fact]
        public async Task Reading_an_unknown_charge_point_or_connector_returns_null()
        {
            using ChargePointScope scope = new(1);
            IAsset asset = await CreateAssetAsync();

            Assert.Null(await asset.ReadAsync(Tag(scope, "Connector9Status", 9)));
            Assert.Null(await asset.ReadAsync(new AssetTag { Name = "Connector1Status", Address = "ocpp://missing-" + Guid.NewGuid().ToString("N") + "?1" }));
        }

        [Fact]
        public async Task Reading_an_unknown_value_is_rejected()
        {
            using ChargePointScope scope = new(1);
            IAsset asset = await CreateAssetAsync();

            await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(Tag(scope, "Connector1Voltage", 1)));
        }

        [Theory]
        [InlineData("Float", "1.5")]
        [InlineData("Boolean", "true")]
        [InlineData("Integer", "7")]
        [InlineData("String", "text")]
        public async Task Writes_of_supported_types_are_accepted(string type, string value)
        {
            IAsset asset = await CreateAssetAsync();

            await asset.WriteAsync(new AssetTag { Name = "x", Address = "ocpp://charger?1", Type = type }, value);
        }

        [Fact]
        public async Task Writes_of_other_types_or_malformed_values_are_rejected()
        {
            IAsset asset = await CreateAssetAsync();

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(new AssetTag { Name = "x", Address = "ocpp://charger?1", Type = "Double" }, 1.0));
            await Assert.ThrowsAsync<FormatException>(() => asset.WriteAsync(new AssetTag { Name = "x", Address = "ocpp://charger?1", Type = "Integer" }, "seven"));
        }

        [Fact]
        public async Task An_action_needs_the_charge_point_as_first_argument()
        {
            IAsset asset = await CreateAssetAsync();

            await Assert.ThrowsAsync<ArgumentException>(() => asset.ExecuteActionAsync(Method("Reset"), []));
        }

        [Fact]
        public async Task An_action_for_a_charge_point_that_is_not_connected_fails()
        {
            IAsset asset = await CreateAssetAsync();

            Exception error = await Assert.ThrowsAsync<Exception>(() => asset.ExecuteActionAsync(Method("Reset"), ["missing-" + Guid.NewGuid().ToString("N"), null]));

            Assert.Contains("Reset", error.Message);
        }

        [Fact]
        public async Task Actions_take_the_reset_type_and_the_ocpp2_variables_as_inputs()
        {
            ThingDescription td = await Driver.BrowseAndGenerateTDAsync("charger", "ocpp://unknown-" + Guid.NewGuid().ToString("N"));

            Assert.Contains("Type", td.Actions["Reset"].Input.Properties.Keys);
            Assert.Contains("Component", td.Actions["SetVariables"].Input.Properties.Keys);
            Assert.Contains("Variable", td.Actions["GetVariables"].Input.Properties.Keys);
            Assert.Contains("Response", td.Actions["Reset"].Output.Properties.Keys);
        }

        [Fact]
        public void The_response_time_of_an_action_is_the_timeout_of_its_form()
        {
            Assert.Equal(TimeSpan.FromMilliseconds(1500), OCPPCentralSystemAsset.GetActionTimeout(Method("Reset", new JValue(1500))));
            Assert.Equal(TimeSpan.FromMilliseconds(2500), OCPPCentralSystemAsset.GetActionTimeout(Method("Reset", "2500")));
            Assert.Equal(WebsocketJsonMiddlewareOCPP.DefaultCallTimeout, OCPPCentralSystemAsset.GetActionTimeout(Method("Reset", new JValue(0))));
            Assert.Equal(WebsocketJsonMiddlewareOCPP.DefaultCallTimeout, OCPPCentralSystemAsset.GetActionTimeout(Method("Reset")));
            Assert.Equal(WebsocketJsonMiddlewareOCPP.DefaultCallTimeout, OCPPCentralSystemAsset.GetActionTimeout(null));
        }

        private static async Task<IAsset> CreateAssetAsync()
        {
            AssetConnection connection = await Driver.CreateAndConnectAssetAsync(new ThingDescription { Base = "ocpp://charger" });
            return connection.Asset;
        }

        private static AssetTag Tag(ChargePointScope scope, string name, int connector) =>
            new() { Name = name, Address = $"ocpp://{scope.Id}?{connector}", Type = "String" };

        private static MethodState Method(string name) => new(null) { BrowseName = new QualifiedName(name) };

        private static MethodState Method(string name, object timeout)
        {
            MethodState method = Method(name);
            method.Handle = new List<GenericForm> { new() { Href = "ocpp://charger", AdditionalData = new() { [OCPPProtocolDriver.TimeoutTerm] = timeout } } };
            return method;
        }

        /// <summary>Registers a uniquely named charge point for the duration of a test.</summary>
        private sealed class ChargePointScope : IDisposable
        {
            public ChargePointScope(params int[] connectors)
            {
                Id = "cp-" + Guid.NewGuid().ToString("N");
                ChargePoint = new ChargePoint { ID = Id };
                foreach (int connector in connectors)
                {
                    ChargePoint.Connectors[connector] = new Connector(connector);
                }

                OCPPCentralSystemAsset.ChargePoints[Id] = ChargePoint;
            }

            public string Id { get; }

            public ChargePoint ChargePoint { get; }

            public void Dispose() => OCPPCentralSystemAsset.ChargePoints.TryRemove(Id, out _);
        }
    }
}
