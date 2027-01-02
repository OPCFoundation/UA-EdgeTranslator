namespace Opc.Ua.Edge.Translator.Tests
{
    using LoRaWan;
    using LoRaWan.NetworkServer;
    using LoRaWan.NetworkServer.BasicsStation;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Values read from the last payloads of a joined device, from the form in the Thing
    /// Description to the decoded value, and the onboarding of the device itself.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class LoRaWANUplinkDecodingTests : IDisposable
    {
        private const string Device = "70B3D57ED000BEEF";
        private const string DeviceKey = "LORAWAN_APPKEY_" + Device;
        private const string SharedKey = "LORAWAN_APPKEY";
        private const string RootKey = "00112233445566778899AABBCCDDEEFF";

        private static readonly StationEui _station = StationEui.Parse("2CCF67FFFE00BEEF");
        private static readonly DateTime _start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly string _sharedKey = Environment.GetEnvironmentVariable(SharedKey);
        private readonly LoRaWANProtocolDriver _driver = new();
        private readonly LoRaDevice _device = new(DevEui.Parse(Device));
        private ThingDescription _td;

        public LoRaWANUplinkDecodingTests()
        {
            var gateway = new GatewayConnection(_station.ToString(), null);
            gateway.Devices[DevEui.Parse(Device)] = _device;
            WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways[_station] = gateway;
        }

        public void Dispose()
        {
            WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.TryRemove(_station, out _);
            SearchDevicesResult.DeviceList.Remove(Device);
            Environment.SetEnvironmentVariable(DeviceKey, null);
            Environment.SetEnvironmentVariable(SharedKey, _sharedKey);
            _device.Dispose();
        }

        [Theory]
        [InlineData("Short", "s16", "big", "FF9C00000000", (float)-100)]
        [InlineData("Short", "s16", "little", "9CFF00000000", (float)-100)]
        [InlineData("Integer", "s32", "big", "000186A00000", (float)100000)]
        [InlineData("Float", "f32", "big", "414800000000", 12.5f)]
        [InlineData("Byte", "u8", "big", "C80000000000", (float)200)]
        [InlineData("Boolean", "bool", "big", "010000000000", true)]
        [InlineData("Boolean", "bool", "big", "000000000000", false)]
        public async Task A_field_is_decoded_by_its_type_and_byte_order(string type, string wireType, string endian, string payload, object expected)
        {
            Receive(payload);
            Describe($$"""{"value":{{Form($$""" "type":"{{type}}","lorav:byteOffset":0,"lorav:wireType":"{{wireType}}","lorav:endian":"{{endian}}" """)}}}""");

            Assert.Equal(expected, await ReadAsync("value"));
        }

        [Fact]
        public async Task Text_is_decoded_as_utf8()
        {
            Receive("00C3A474657874");
            Describe($$"""{"value":{{Form(""" "type":"String","lorav:byteOffset":1,"lorav:byteLength":6,"lorav:endian":"little" """)}}}""");

            Assert.Equal("\u00e4text", await ReadAsync("value"));
        }

        [Fact]
        public async Task A_type_the_driver_cannot_decode_is_an_error()
        {
            Receive("000102030405060708");
            Describe($$"""{"value":{{Form(""" "type":"Short","lorav:byteOffset":0,"lorav:byteLength":2 """)}}}""");
            AssetTag tag = Tag("value");
            tag.Type = "Double";

            await Assert.ThrowsAsync<ArgumentException>(() => _driver.NetworkServer.ReadAsync(tag));
        }

        [Theory]
        [InlineData("0x0FFF", 0x0234)]
        [InlineData("FFF", 0x0234)]
        [InlineData("F000", 0x1000)]
        public async Task A_bitmask_selects_bits_before_the_byte_order_is_applied(string mask, int expected)
        {
            Receive("123400000000");
            Describe($$"""{"value":{{Form($$""" "type":"Short","lorav:byteOffset":0,"lorav:byteLength":2,"lorav:bitmask":"{{mask}}" """)}}}""");

            Assert.Equal((float)expected, await ReadAsync("value"));
        }

        [Fact]
        public async Task A_bitmask_of_another_length_is_an_error()
        {
            Receive("123400000000");
            Describe($$"""{"value":{{Form(""" "type":"Short","lorav:byteOffset":0,"lorav:byteLength":2,"lorav:bitmask":"FFFFFF" """)}}}""");

            ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() => ReadAsync("value"));

            Assert.Contains("Bitmask length 3 does not match tag bytes length 2", error.Message);
        }

        [Fact]
        public async Task A_tagged_field_is_found_in_the_latest_payload_that_carries_it()
        {
            const string events = /*lang=json,strict*/ """
                {"battery":{"forms":[{"href":"uplink","type":"Byte","lorav:tag":[1,117],"lorav:wireType":"u8"}]},
                 "x":{"forms":[{"href":"uplink","type":"Short","lorav:tag":[2,113],"lorav:slot":0,"lorav:wireType":"s16"}]},
                 "y":{"forms":[{"href":"uplink","type":"Short","lorav:tag":[2,113],"lorav:slot":1,"lorav:wireType":"s16"}]},
                 "gone":{"forms":[{"href":"uplink","type":"Short","lorav:tag":[9,9],"lorav:wireType":"s16"}]}}
                """;
            Receive("017550", minute: 2);
            Receive("02710001000201755F", minute: 1);
            Describe(events);

            Assert.Equal(80f, await ReadAsync("battery"));
            Assert.Equal(1f, await ReadAsync("x"));
            Assert.Equal(2f, await ReadAsync("y"));
            Assert.Null(await ReadAsync("gone"));

            Receive("0175000000", minute: 3);
            Assert.Equal(0f, await ReadAsync("battery"));
        }

        [Theory]
        [InlineData("07", "Byte", "u8", 7f)]
        [InlineData("0102", "Short", "s16", 258f)]
        public async Task A_payload_that_is_as_short_as_its_field_is_read(string payload, string type, string wireType, float expected)
        {
            Receive(payload);
            Describe($$"""{"value":{{Form($$""" "type":"{{type}}","lorav:byteOffset":0,"lorav:wireType":"{{wireType}}" """)}}}""");

            Assert.Equal(expected, await ReadAsync("value"));
        }

        [Fact]
        public async Task A_field_at_an_offset_is_read_from_the_latest_payload_that_reaches_it()
        {
            Receive("0000000A", minute: 3);
            Receive("000000000007", minute: 2);
            Receive("00000000000900", minute: 1);
            Describe($$"""{"value":{{Form(""" "type":"Short","lorav:byteOffset":4,"lorav:wireType":"s16" """)}}}""");

            Assert.Equal(7f, await ReadAsync("value"));
        }

        [Fact]
        public async Task A_device_without_payloads_has_no_values()
        {
            Describe($$"""{"value":{{Form(""" "type":"Short","lorav:byteOffset":0,"lorav:wireType":"s16" """)}}}""");
            Assert.Null(await ReadAsync("value"));

            WebsocketJsonMiddlewareLoRaWAN.ConnectedGateways.TryRemove(_station, out _);
            Receive("000100000000");
            Assert.Null(await ReadAsync("value"));
        }

        [Fact]
        public async Task An_address_that_cannot_be_parsed_has_no_value()
        {
            Receive("000100000000");

            Assert.Null(await _driver.NetworkServer.ReadAsync(new AssetTag { Name = "bad", Address = "not-an-eui/0?quantity=2", Type = "Short" }));
            Assert.Null(await _driver.NetworkServer.ReadAsync(new AssetTag { Name = "bad", Address = Device + "/0", Type = "Short" }));
        }

        [Fact]
        public async Task Values_are_mapped_gated_and_post_processed()
        {
            const string events = /*lang=json,strict*/ """
                {"flags":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":0,"lorav:wireType":"u8","lorav:valueMap":[{"wireValue":2,"value":"alarm"}]}]},
                 "kind":{"forms":[{"href":"uplink","type":"Short","lorav:alias":"k","lorav:byteOffset":1,"lorav:wireType":"u16"}]},
                 "bit1":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":3,"lorav:wireType":"u8","lorav:presentWhen":{"field":"flags","bit":1}}]},
                 "bit0":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":3,"lorav:wireType":"u8","lorav:presentWhen":{"field":"flags","bit":0}}]},
                 "kind258":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":3,"lorav:wireType":"u8","lorav:presentWhen":{"field":"$k","value":258}}]},
                 "kind1":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":3,"lorav:wireType":"u8","lorav:presentWhen":{"field":"k","value":1}}]},
                 "always":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":3,"lorav:wireType":"u8","lorav:presentWhen":{"field":"k"}}]},
                 "lost":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":3,"lorav:wireType":"u8","lorav:presentWhen":{"field":"nowhere","bit":0}}]},
                 "rounded":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":3,"lorav:wireType":"u8","lorav:derived":{"transform":[{"div":8,"add":1,"round":1}]}}]}}
                """;
            Receive("02010264");
            Describe(events);

            Assert.Equal("alarm", await ReadAsync("flags"));
            Assert.Equal(100f, await ReadAsync("bit1"));
            Assert.Null(await ReadAsync("bit0"));
            Assert.Equal(100f, await ReadAsync("kind258"));
            Assert.Null(await ReadAsync("kind1"));
            Assert.Equal(100f, await ReadAsync("always"));
            Assert.Null(await ReadAsync("lost"));
            Assert.Equal(13.5, await ReadAsync("rounded"));
        }

        [Theory]
        [InlineData("Byte", "u8", "\"lorav:addend\":-40", "64000000", 60f)]
        [InlineData("Byte", "u8", "\"lorav:multiplier\":0.5,\"lorav:addend\":-40", "64000000", 10f)]
        [InlineData("Short", "s16", "\"lorav:multiplier\":0.1,\"lorav:addend\":2.5", "FF9C0000", -7.5f)]
        [InlineData("Byte", "u8", "\"lorav:addend\":0", "64000000", 100f)]
        [InlineData("Byte", "u8", "\"lorav:addend\":-40,\"lorav:derived\":{\"transform\":[{\"div\":8}]}", "64000000", 7.5)]
        [InlineData("Boolean", "bool", "\"lorav:addend\":1", "01000000", true)]
        public async Task An_addend_is_added_after_the_multiplication(string type, string wireType, string terms, string payload, object expected)
        {
            Receive(payload);
            Describe($$"""{"value":{{Form($$""" "type":"{{type}}","lorav:byteOffset":0,"lorav:wireType":"{{wireType}}",{{terms}} """)}}}""");

            Assert.Equal(expected, await ReadAsync("value"));
        }

        [Fact]
        public async Task An_addend_applies_to_neither_a_mapped_value_nor_twice_to_a_referenced_one()
        {
            const string events = /*lang=json,strict*/ """
                {"level":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":0,"lorav:wireType":"u8","lorav:addend":5,"lorav:valueMap":[{"wireValue":255,"value":-1}]}]},
                 "double":{"forms":[{"href":"uplink","type":"Float","lorav:byteOffset":0,"lorav:wireType":"number","lorav:derived":{"ref":"$level","polynomial":[0,2]}}]}}
                """;
            Describe(events);

            Receive("0A000000", minute: 1);
            Assert.Equal(15f, await ReadAsync("level"));
            Assert.Equal(30.0, await ReadAsync("double"));

            Receive("FF000000", minute: 2);
            Assert.Equal(-1.0, Convert.ToDouble(await ReadAsync("level"), System.Globalization.CultureInfo.InvariantCulture));
        }

        [Fact]
        public async Task Values_are_computed_from_other_fields()
        {
            const string events = /*lang=json,strict*/ """
                {"in":{"forms":[{"href":"uplink","type":"Byte","lorav:alias":"solar","lorav:byteOffset":0,"lorav:wireType":"u8"}]},
                 "out":{"forms":[{"href":"uplink","type":"Byte","lorav:byteOffset":1,"lorav:wireType":"u8"}]},
                 "ratio":{"forms":[{"href":"uplink","type":"Float","lorav:byteOffset":0,"lorav:wireType":"number","lorav:derived":{"compute":{"op":"div","a":"$out","b":"$solar"},"guard":{"when":[{"field":"$solar","gt":0}],"else":0}}}]},
                 "line":{"forms":[{"href":"uplink","type":"Float","lorav:byteOffset":0,"lorav:wireType":"number","lorav:derived":{"ref":"$out","polynomial":[1,2]}}]},
                 "gated":{"forms":[{"href":"uplink","type":"Float","lorav:byteOffset":0,"lorav:wireType":"number","lorav:presentWhen":{"field":"out","bit":7},"lorav:derived":{"ref":"$out","polynomial":[1,2]}}]},
                 "itself":{"forms":[{"href":"uplink","type":"Float","lorav:byteOffset":0,"lorav:wireType":"number","lorav:derived":{"ref":"$itself","polynomial":[1,2]}}]},
                 "unknown":{"forms":[{"href":"uplink","type":"Float","lorav:byteOffset":0,"lorav:wireType":"number","lorav:derived":{"ref":"$nobody","polynomial":[1,2]}}]},
                 "power":{"forms":[{"href":"uplink","type":"Float","lorav:byteOffset":0,"lorav:wireType":"number","lorav:derived":{"compute":{"op":"pow","a":"$out","b":2}}}]}}
                """;
            Receive("280A0000");
            Describe(events);

            Assert.Equal(0.25, await ReadAsync("ratio"));
            Assert.Equal(21.0, await ReadAsync("line"));
            Assert.Null(await ReadAsync("gated"));
            Assert.Null(await ReadAsync("itself"));
            Assert.Null(await ReadAsync("unknown"));
            Assert.Null(await ReadAsync("power"));
        }

        [Fact]
        public async Task Onboarding_a_device_registers_its_key_for_joining()
        {
            Environment.SetEnvironmentVariable(DeviceKey, null);
            Environment.SetEnvironmentVariable(SharedKey, RootKey);
            ThingDescription td = Thing("\"lorav:devEUI\":\"" + Device + "\",\"lorav:defaultEventingFrequencyMinutes\":10");
            td.Base = "lorawan://localhost/0000000000000001/";

            AssetConnection connection = await _driver.CreateAndConnectAssetAsync(td);

            Assert.Same(_driver.NetworkServer, connection.Asset);
            Assert.True(connection.Asset.IsConnected);
            Assert.Equal(RootKey, SearchDevicesResult.DeviceList[Device]);
            Assert.DoesNotContain("0000000000000001", SearchDevicesResult.DeviceList.Keys);
            Assert.Equal(string.Empty, connection.Asset.GetRemoteEndpoint());

            await connection.Asset.DisconnectAsync();
            Assert.False(connection.Asset.IsConnected);
        }

        [Fact]
        public async Task A_device_without_a_key_cannot_join()
        {
            Environment.SetEnvironmentVariable(DeviceKey, null);
            Environment.SetEnvironmentVariable(SharedKey, null);

            await _driver.CreateAndConnectAssetAsync(Thing());

            Assert.DoesNotContain(Device, SearchDevicesResult.DeviceList.Keys);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("\"often\"")]
        [InlineData("null")]
        public async Task An_invalid_eventing_frequency_is_refused(string minutes)
        {
            NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(
                () => _driver.CreateAndConnectAssetAsync(Thing("\"lorav:defaultEventingFrequencyMinutes\":" + minutes)));

            Assert.Contains("requires a number greater than 0", error.Message);
        }

        [Fact]
        public async Task Devices_are_neither_discovered_nor_written_nor_called()
        {
            Assert.Empty(await _driver.DiscoverAsync());

            Receive("000100000000");
            Describe($$"""{"value":{{Form(""" "type":"Short","lorav:byteOffset":0,"lorav:wireType":"s16" """)}}}""");
            await _driver.NetworkServer.WriteAsync(Tag("value"), 5f);
            Assert.Equal(1f, await ReadAsync("value"));

            AssetActionResult result = await _driver.NetworkServer.ExecuteActionAsync(null, []);
            Assert.Null(result.Status);
        }

        [Fact]
        public void A_router_configuration_is_exposed_as_text()
        {
            ThingDescription td = Thing();
            td.Base = "lorawan://2CCF67FFFE00BEEF/SX1301/RouterConfig";

            AssetTag tag = _driver.CreateTag(td, null, "gateway", 1, "config", "nsu=x;i=1", "field");

            Assert.Equal("lorawan://2ccf67fffe00beef/sx1301/routerconfig", tag.Address);
            Assert.Equal("String", tag.Type);
            Assert.Equal("nsu=x;i=1", tag.MappedUAExpandedNodeID);
            Assert.Equal("field", tag.MappedUAFieldPath);
        }

        [Fact]
        public void A_form_with_another_content_type_is_refused()
        {
            NotSupportedException error = Assert.Throws<NotSupportedException>(() => Create(/*lang=json,strict*/ """{"href":"uplink","type":"Short","contentType":"application/json"}"""));

            Assert.Contains("application/octet-stream", error.Message);
        }

        [Fact]
        public void A_tag_that_does_not_match_the_declared_tag_fields_is_refused()
        {
            const string form = /*lang=json,strict*/ """{"href":"uplink","type":"Short","lorav:tag":[1,2],"lorav:wireType":"s16"}""";

            NotSupportedException error = Assert.Throws<NotSupportedException>(() => Create(form, """ "lorav:tagFields":[{"name":"channel","type":"u8"}] """));
            Assert.Contains("declares 1 'lorav:tagFields'", error.Message);

            Assert.Equal(Device + "/1/2?quantity=2", Create(form, """ "lorav:tagFields":{"name":"channel"} """).Address);
        }

        [Theory]
        [InlineData("s32", 4)]
        [InlineData("f64", 8)]
        [InlineData("something", 2)]
        public void The_length_of_a_field_follows_its_wire_type(string wireType, int length)
        {
            AssetTag tag = Create($$"""{"href":"uplink","type":"Float","lorav:byteOffset":3,"lorav:wireType":"{{wireType}}"}""");

            Assert.Equal($"{Device}/3?quantity={length}", tag.Address);
        }

        [Theory]
        [InlineData("lorawan://" + Device + "/5?quantity=2", Device + "/5?quantity=2")]
        [InlineData(Device + "/5?quantity=2", Device + "/5?quantity=2")]
        [InlineData("5?quantity=2", Device + "/5?quantity=2")]
        public void An_address_in_the_target_is_used_as_it_is(string href, string expected)
        {
            Assert.Equal(expected, Create($$"""{"href":"{{href}}","type":"Short"}""").Address);
        }

        private static string Form(string terms) => """{"forms":[{"href":"uplink",""" + terms + "}]}";

        private static ThingDescription Thing(string terms = null, string events = "{}") =>
            JsonConvert.DeserializeObject<ThingDescription>(
                $$"""{"name":"sensor","base":"lorawan://localhost/{{Device}}/","events":{{events}}{{(terms == null ? string.Empty : "," + terms)}}}""");

        private AssetTag Create(string form, string terms = null) =>
            _driver.CreateTag(Thing(terms), JToken.Parse(form), "asset", 1, "value", "nsu=x;i=1", null);

        private void Receive(string payload, int minute = 1)
        {
            byte[] bytes = Convert.FromHexString(payload);
            _device.LastKnownDecodedPayloads[bytes.Length] = new LoRaDevice.ReceivedPayload { Payload = bytes, Timestamp = _start.AddMinutes(minute) };
        }

        private void Describe(string events)
        {
            _td = Thing(events: events);
            foreach (KeyValuePair<string, TDEvent> value in _td.Events)
            {
                _driver.CreateTag(_td, value.Value.Forms.Single(), "asset", 1, "asset:" + value.Key, "nsu=x;i=1", null);
            }
        }

        private AssetTag Tag(string name) => _driver.NetworkServer.FieldRules.Tags["asset:" + name];

        private Task<object> ReadAsync(string name) => _driver.NetworkServer.ReadAsync(Tag(name));
    }
}
