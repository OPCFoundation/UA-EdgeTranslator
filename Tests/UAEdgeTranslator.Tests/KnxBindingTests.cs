namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The KNX driver as an implementation of the knxv protocol binding: group and individual addresses,
    /// endpoints, datapoint types, KNXnet/IP and cEMI frames, and the forms of Thing Descriptions.
    /// </summary>
    public class KnxBindingTests
    {
        private const string Base = "knx://192.168.1.10:3671/";

        // group and individual addresses

        [Theory]
        [InlineData("1/2/3", 0x0A03, "1/2/3")]
        [InlineData("31/7/255", 0xFFFF, "31/7/255")]
        [InlineData("1/515", 0x0A03, "1/2/3")]
        [InlineData("2563", 0x0A03, "1/2/3")]
        [InlineData(" 0/0/1 ", 0x0001, "0/0/1")]
        public void Group_addresses_are_parsed_in_three_level_two_level_and_free_notation(string text, int value, string threeLevel)
        {
            Assert.Null(KnxGroupAddress.TryParse(text, out KnxGroupAddress address));

            Assert.Equal(value, address.Value);
            Assert.Equal(threeLevel, address.ToString());
        }

        [Theory]
        [InlineData("")]
        [InlineData("0/0/0")]
        [InlineData("0")]
        [InlineData("32/0/0")]
        [InlineData("1/8/0")]
        [InlineData("1/0/256")]
        [InlineData("1/2048")]
        [InlineData("65536")]
        [InlineData("1/2/3/4")]
        [InlineData("1/-2/3")]
        [InlineData("a/b/c")]
        [InlineData("1//3")]
        public void Invalid_group_addresses_are_rejected(string text)
        {
            Assert.NotNull(KnxGroupAddress.TryParse(text, out _));
            Assert.Throws<ArgumentException>(() => KnxGroupAddress.Parse(text));
        }

        [Fact]
        public void Individual_addresses_are_area_line_device()
        {
            Assert.Null(KnxIndividualAddress.TryParse("1.1.250", out KnxIndividualAddress address));
            Assert.Equal(0x11FA, address.Value);
            Assert.Equal("1.1.250", address.ToString());

            Assert.NotNull(KnxIndividualAddress.TryParse("16.0.0", out _));
            Assert.NotNull(KnxIndividualAddress.TryParse("1.1", out _));
            Assert.NotNull(KnxIndividualAddress.TryParse(null, out _));
        }

        // endpoints

        [Theory]
        [InlineData("knx://192.168.1.10:3671/", "192.168.1.10", 3671, false)]
        [InlineData("knx://192.168.1.10", "192.168.1.10", 3671, false)]
        [InlineData("KNX://gateway.local:3700", "gateway.local", 3700, false)]
        [InlineData("knx://224.0.23.12/", "224.0.23.12", 3671, true)]
        public void Endpoints_name_a_tunnelling_server_or_a_routing_group(string uri, string host, int port, bool routing)
        {
            Assert.Null(KnxEndpoint.TryParse(uri, out KnxEndpoint endpoint));

            Assert.Equal(host, endpoint.Host);
            Assert.Equal(port, endpoint.Port);
            Assert.Equal(routing, endpoint.IsRouting);
            Assert.Equal($"knx://{host}:{port}/", endpoint.ToBaseUri());
        }

        [Theory]
        [InlineData("")]
        [InlineData("http://192.168.1.10/")]
        [InlineData("knx://192.168.1.10/1/2/3")]
        [InlineData("knx://192.168.1.10/?x=1")]
        [InlineData("knx://user@192.168.1.10/")]
        public void Invalid_endpoints_are_rejected(string uri)
        {
            Assert.NotNull(KnxEndpoint.TryParse(uri, out _));
        }

        [Theory]
        [InlineData("1/2/3", "1/2/3")]
        [InlineData("./1/2/3", "1/2/3")]
        [InlineData("./1/515", "1/2/3")]
        [InlineData("knx://192.168.1.10:3671/1/2/3", "1/2/3")]
        [InlineData("knx://192.168.1.10/1/2/3", "1/2/3")]
        public void Hrefs_resolve_against_the_base(string href, string expected)
        {
            Assert.Null(KnxEndpoint.TryResolve(Base, href, out KnxEndpoint target, out KnxGroupAddress address));

            Assert.True(target.SameTarget(new KnxEndpoint("192.168.1.10", 3671)));
            Assert.Equal(expected, address.ToString());
        }

        [Theory]
        [InlineData("/1/2/3")]
        [InlineData("1/2/3?x")]
        [InlineData("")]
        [InlineData("x:1/2/3")]
        public void Hrefs_that_are_not_group_addresses_are_rejected(string href)
        {
            Assert.NotNull(KnxEndpoint.TryResolve(Base, href, out _, out _));
        }

        [Fact]
        public void A_relative_href_needs_a_base()
        {
            Assert.NotNull(KnxEndpoint.TryResolve(null, "1/2/3", out _, out _));
        }

        // Thing-level terms

        [Fact]
        public void Settings_come_from_the_thing_level_terms()
        {
            KnxSettings settings = KnxSettings.FromThingDescription(Td("""{"knxv:timeout":500,"knxv:individualAddress":"1.1.250"}"""));

            Assert.Equal(500, settings.Timeout);
            Assert.Equal("1.1.250", settings.IndividualAddress.ToString());

            KnxSettings defaults = KnxSettings.FromThingDescription(Td("{}"));
            Assert.Equal(KnxSettings.DefaultTimeout, defaults.Timeout);
            Assert.Equal(KnxSettings.DefaultIndividualAddress, defaults.IndividualAddress.ToString());
        }

        [Theory]
        [InlineData("""{"knxv:timeout":0}""")]
        [InlineData("""{"knxv:timeout":60001}""")]
        [InlineData("""{"knxv:timeout":"fast"}""")]
        [InlineData("""{"knxv:individualAddress":"1.1"}""")]
        public void Invalid_thing_level_terms_are_rejected(string terms)
        {
            Assert.Throws<ArgumentException>(() => KnxSettings.FromThingDescription(Td(terms)));
        }

        // datapoint types

        [Theory]
        [InlineData("9.001", 9, 1, "9.001")]
        [InlineData("9", 9, null, "9")]
        [InlineData("DPT9.001", 9, 1, "9.001")]
        [InlineData("dpt-9", 9, null, "9")]
        [InlineData("DPST-9-1", 9, 1, "9.001")]
        [InlineData("DPT 232.600", 232, 600, "232.600")]
        [InlineData("1.1", 1, 1, "1.001")]
        public void Datapoint_types_are_parsed_in_the_common_notations(string text, int main, int? sub, string normalized)
        {
            Assert.Null(KnxDatapointType.TryParse(text, out KnxDatapointType dpt));

            Assert.Equal(main, dpt.Main);
            Assert.Equal(sub, dpt.Sub);
            Assert.Equal(normalized, dpt.ToString());
            Assert.Equal(KnxDatapointType.Parse(normalized), dpt);
        }

        [Theory]
        [InlineData("")]
        [InlineData("15.000")]
        [InlineData("19.001")]
        [InlineData("nine")]
        [InlineData("9.")]
        [InlineData("DPST-9")]
        public void Unknown_or_unsupported_datapoint_types_are_rejected(string text)
        {
            Assert.NotNull(KnxDatapointType.TryParse(text, out _));
        }

        [Theory]
        [InlineData("1.001", KnxValueKind.Boolean)]
        [InlineData("5.001", KnxValueKind.Number)]
        [InlineData("5.010", KnxValueKind.Integer)]
        [InlineData("8.010", KnxValueKind.Number)]
        [InlineData("9.001", KnxValueKind.Number)]
        [InlineData("13.010", KnxValueKind.Integer)]
        [InlineData("14.056", KnxValueKind.Number)]
        [InlineData("16.000", KnxValueKind.String)]
        [InlineData("10.001", KnxValueKind.String)]
        [InlineData("232.600", KnxValueKind.Integer)]
        public void Datapoint_types_have_the_kind_of_their_values(string text, KnxValueKind kind)
        {
            Assert.Equal(kind, KnxDatapointType.Parse(text).Kind);
        }

        public static TheoryData<string, object, string, object> Values => new()
        {
            { "1.001", true, "01", true },
            { "1.001", "off", "00", false },
            { "2.001", 3, "03", 3 },
            { "3.007", 9, "09", 9 },
            { "4.001", "A", "41", "A" },
            { "4.002", "é", "E9", "é" },
            { "5.001", 100, "FF", 100.0 },
            { "5.001", 0, "00", 0.0 },
            { "5.003", 360, "FF", 360.0 },
            { "5.010", 200, "C8", 200 },
            { "6.010", -5, "FB", -5 },
            { "7.001", 65535, "FFFF", 65535 },
            { "8.001", -2, "FFFE", -2 },
            { "8.010", -1.5, "FF6A", -1.5 },
            { "9.001", 21.0, "0C1A", 21.0 },
            { "9.001", -30.0, "8A24", -30.0 },
            { "9.001", 0.0, "0000", 0.0 },
            { "9.004", 670433.28, "7FFE", 670433.28 },
            { "10.001", "13:45:30", "0D2D1E", "13:45:30" },
            { "11.001", "2026-03-15", "0F031A", "2026-03-15" },
            { "11.001", "1995-12-31", "1F0C5F", "1995-12-31" },
            { "12.001", 4000000000L, "EE6B2800", 4000000000L },
            { "13.010", -1, "FFFFFFFF", -1 },
            { "14.056", 1.5, "3FC00000", 1.5f },
            { "16.000", "KNX is OK", "4B4E58206973204F4B0000000000", "KNX is OK" },
            { "17.001", 63, "3F", 63 },
            { "18.001", 129, "81", 129 },
            { "20.102", 3, "03", 3 },
            { "29.010", -2L, "FFFFFFFFFFFFFFFE", -2L },
            { "232.600", "#FF8000", "FF8000", 0xFF8000 },
            { "232.600", 0x0080FF, "0080FF", 0x0080FF }
        };

        [Theory]
        [MemberData(nameof(Values))]
        public void Values_are_encoded_and_decoded_as_their_datapoint_type(string dptText, object value, string hex, object decoded)
        {
            KnxDatapointType dpt = KnxDatapointType.Parse(dptText);

            KnxGroupData data = dpt.Encode(value);

            Assert.Equal(dpt.IsShort, data.IsShort);
            Assert.Equal(Convert.FromHexString(hex), data.Data);
            Assert.Equal(decoded, dpt.Decode(data));
        }

        [Fact]
        public void A_float16_of_0x7FFF_is_invalid_data()
        {
            Assert.True(double.IsNaN((double)KnxDatapointType.Parse("9.001").Decode(new KnxGroupData([0x7F, 0xFF], false))));
            Assert.Equal(21.0, KnxDatapointType.DecodeFloat16(0x0C1A));
            Assert.Equal((ushort)0x0C1A, KnxDatapointType.EncodeFloat16(21.0));
        }

        [Fact]
        public void A_scaled_percentage_rounds_to_the_nearest_step()
        {
            KnxDatapointType dpt = KnxDatapointType.Parse("5.001");

            Assert.Equal([0x80], dpt.Encode(50).Data);
            Assert.Equal(50.2, dpt.Decode(new KnxGroupData([0x80], false)));
        }

        [Fact]
        public void A_time_of_day_carries_the_day_of_the_week_of_a_date_time()
        {
            KnxDatapointType dpt = KnxDatapointType.Parse("10.001");

            // 2026-03-15 is a Sunday, day 7
            KnxGroupData data = dpt.Encode(new DateTime(2026, 3, 15, 8, 5, 0, DateTimeKind.Local));

            Assert.Equal(Convert.FromHexString("E80500"), data.Data);
            Assert.Equal("08:05:00", dpt.Decode(data));
        }

        [Fact]
        public void A_boolean_sent_in_an_extra_octet_is_decoded()
        {
            Assert.Equal(true, KnxDatapointType.Parse("1.001").Decode(new KnxGroupData([0x01], false)));
        }

        [Theory]
        [InlineData("1.001", "maybe")]
        [InlineData("1.001", 2)]
        [InlineData("2.001", 4)]
        [InlineData("4.001", "AB")]
        [InlineData("4.001", "é")]
        [InlineData("5.001", 101)]
        [InlineData("5.010", 256)]
        [InlineData("5.010", 1.5)]
        [InlineData("6.010", 128)]
        [InlineData("7.001", -1)]
        [InlineData("8.010", 327.68)]
        [InlineData("9.001", 670761)]
        [InlineData("9.001", 670760.96)]
        [InlineData("9.001", double.NaN)]
        [InlineData("9.001", true)]
        [InlineData("10.001", "25:00")]
        [InlineData("11.001", "2090-01-01")]
        [InlineData("11.001", "15.03.2026")]
        [InlineData("16.000", "fifteen chars!!")]
        [InlineData("17.001", 64)]
        [InlineData("18.001", 0x40)]
        [InlineData("232.600", 0x1000000)]
        public void Values_out_of_the_range_of_the_datapoint_type_are_rejected(string dpt, object value)
        {
            Assert.ThrowsAny<ArgumentException>(() => KnxDatapointType.Parse(dpt).Encode(value));
        }

        [Fact]
        public void A_null_value_is_rejected()
        {
            Assert.ThrowsAny<ArgumentException>(() => KnxDatapointType.Parse("9.001").Encode(null));
        }

        [Fact]
        public void A_telegram_of_the_wrong_length_cannot_be_decoded()
        {
            KnxDatapointType dpt = KnxDatapointType.Parse("9.001");

            Assert.Throws<InvalidDataException>(() => dpt.Decode(new KnxGroupData([0x0C], false)));
            Assert.Throws<InvalidDataException>(() => dpt.Decode(KnxGroupData.Short(1)));
            Assert.Throws<InvalidDataException>(() => KnxDatapointType.Parse("1.001").Decode(new KnxGroupData([], true)));
            Assert.Throws<InvalidDataException>(() => KnxDatapointType.Parse("10.001").Decode(new KnxGroupData([0x18, 0x00, 0x00], false)));
            Assert.Throws<InvalidDataException>(() => KnxDatapointType.Parse("11.001").Decode(new KnxGroupData([0x1F, 0x02, 0x1A], false)));
        }

        // KNXnet/IP and cEMI frames

        [Fact]
        public void Connect_request_asks_for_a_tunnel_on_the_link_layer()
        {
            IPEndPoint local = new(IPAddress.Parse("192.168.1.50"), 0xC350);

            byte[] frame = KnxFrames.ConnectRequest(local, local);

            Assert.Equal(Convert.FromHexString("06100205001A" + "0801C0A80132C350" + "0801C0A80132C350" + "04040200"), frame);
        }

        [Fact]
        public void An_unknown_local_endpoint_is_sent_as_route_back()
        {
            byte[] frame = KnxFrames.ConnectRequest(null, null);

            Assert.Equal(Convert.FromHexString("06100205001A" + "0801000000000000" + "0801000000000000" + "04040200"), frame);
        }

        [Fact]
        public void Tunnelling_request_and_ack_carry_the_channel_and_sequence()
        {
            byte[] cemi = KnxFrames.GroupData(KnxCemi.LDataReq, 0, KnxGroupAddress.Parse("1/2/3"), KnxCemi.GroupValueWrite, KnxGroupData.Short(1));

            Assert.Equal(Convert.FromHexString("1100BCE000000A03010081"), cemi);
            Assert.Equal(Convert.FromHexString("061004200015" + "04071200" + "1100BCE000000A03010081"), KnxFrames.TunnellingRequest(7, 0x12, cemi));
            Assert.Equal(Convert.FromHexString("06100421000A" + "04071200"), KnxFrames.TunnellingAck(7, 0x12, 0));
        }

        [Fact]
        public void A_long_value_follows_the_service_and_a_read_carries_no_value()
        {
            KnxGroupAddress address = KnxGroupAddress.Parse("3/1/0");

            Assert.Equal(
                Convert.FromHexString("2900BCE011FA19000300800C1A"),
                KnxFrames.GroupData(KnxCemi.LDataInd, 0x11FA, address, KnxCemi.GroupValueWrite, new KnxGroupData([0x0C, 0x1A], false)));
            Assert.Equal(
                Convert.FromHexString("1100BCE0000019000100" + "00"),
                KnxFrames.GroupData(KnxCemi.LDataReq, 0, address, KnxCemi.GroupValueRead, null));
        }

        [Fact]
        public void Group_telegrams_are_parsed_with_their_service_and_value()
        {
            KnxGroupTelegram write = KnxFrames.ParseGroupTelegram(Convert.FromHexString("2900BCE0110519000300800C1A"));
            Assert.Equal(KnxCemi.LDataInd, write.MessageCode);
            Assert.Equal(0x1105, write.Source);
            Assert.Equal("3/1/0", write.Destination.ToString());
            Assert.Equal(KnxCemi.GroupValueWrite, write.Service);
            Assert.False(write.Value.IsShort);
            Assert.Equal(new byte[] { 0x0C, 0x1A }, write.Value.Data);

            KnxGroupTelegram response = KnxFrames.ParseGroupTelegram(Convert.FromHexString("2900BCE011050A03010041"));
            Assert.Equal(KnxCemi.GroupValueResponse, response.Service);
            Assert.True(response.Value.IsShort);
            Assert.Equal(new byte[] { 0x01 }, response.Value.Data);

            KnxGroupTelegram negative = KnxFrames.ParseGroupTelegram(Convert.FromHexString("2E00BDE011050A03010081"));
            Assert.Equal(KnxCemi.LDataCon, negative.MessageCode);
            Assert.True(negative.ConfirmationError);
        }

        [Fact]
        public void Additional_info_is_skipped()
        {
            KnxGroupTelegram telegram = KnxFrames.ParseGroupTelegram(Convert.FromHexString("2904" + "03020000" + "BCE011050A03010081"));

            Assert.Equal("1/2/3", telegram.Destination.ToString());
            Assert.Equal(KnxCemi.GroupValueWrite, telegram.Service);
        }

        [Theory]
        [InlineData("2900BC6011051105010081")] // individually addressed
        [InlineData("2900BCE011050A03")] // truncated
        [InlineData("FC00BCE011050A03010081")] // not L_Data
        [InlineData("29")]
        public void Frames_that_are_not_group_telegrams_are_ignored(string hex)
        {
            Assert.Null(KnxFrames.ParseGroupTelegram(Convert.FromHexString(hex)));
        }

        [Fact]
        public void Headers_are_checked_for_version_and_length()
        {
            Assert.True(KnxFrames.TryReadHeader(KnxFrames.TunnellingAck(1, 2, 0), out ushort service));
            Assert.Equal(KnxServices.TunnellingAck, service);

            Assert.False(KnxFrames.TryReadHeader(Convert.FromHexString("06100421000B04010200"), out _));
            Assert.False(KnxFrames.TryReadHeader(Convert.FromHexString("06200421000A04010200"), out _));
            Assert.False(KnxFrames.TryReadHeader(Convert.FromHexString("0610"), out _));
        }

        [Fact]
        public void Search_responses_name_the_control_endpoint_and_the_device()
        {
            byte[] dib = new byte[54];
            dib[0] = 54;
            dib[1] = 0x01;
            System.Text.Encoding.Latin1.GetBytes("IP Router").CopyTo(dib, 24);
            byte[] body = [.. Convert.FromHexString("0801C0A8010A0E57"), .. dib];
            byte[] frame = [.. Convert.FromHexString("06100202"), (byte)((6 + body.Length) >> 8), (byte)(6 + body.Length), .. body];

            KnxSearchResult result = KnxFrames.ParseSearchResponse(frame, new IPEndPoint(IPAddress.Parse("192.168.1.10"), 3671));

            Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.1.10"), 3671), result.ControlEndpoint);
            Assert.Equal("IP Router", result.FriendlyName);
        }

        [Fact]
        public void A_search_response_with_route_back_is_reached_at_the_sender()
        {
            byte[] frame = Convert.FromHexString("06100202000E" + "0801000000000000");

            KnxSearchResult result = KnxFrames.ParseSearchResponse(frame, new IPEndPoint(IPAddress.Parse("10.0.0.7"), 3671));

            Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 3671), result.ControlEndpoint);
            Assert.Null(result.FriendlyName);
            Assert.Null(KnxFrames.ParseSearchResponse(KnxFrames.TunnellingAck(1, 2, 0), null));
        }

        // driver

        [Fact]
        public void Driver_names_the_scheme_and_the_binding()
        {
            KnxProtocolDriver driver = new();

            Assert.Equal("knx", driver.Scheme);
            Assert.Equal("https://www.w3.org/2026/wot/knx", driver.WoTBindingUri);
        }

        [Fact]
        public async System.Threading.Tasks.Task BrowseAndGenerateTD_names_the_endpoint()
        {
            ThingDescription td = await new KnxProtocolDriver().BrowseAndGenerateTDAsync("home", "knx://192.168.1.10");

            Assert.Equal(Base, td.Base);
            Assert.Equal("home", td.Name);
            Assert.Contains(td.Context, c => JToken.FromObject(c).ToString(Formatting.None).Contains(KnxForm.BindingNamespace, StringComparison.Ordinal));
            Assert.Empty(td.Properties);
            await Assert.ThrowsAnyAsync<Exception>(() => new KnxProtocolDriver().BrowseAndGenerateTDAsync("home", "http://192.168.1.10"));
        }

        [Fact]
        public void CreateTag_stores_the_normalized_form()
        {
            ThingDescription td = Td("{}", """
                "Setpoint": {"type":"number","forms":[{"href":"./3/257","op":["readproperty","writeproperty"],"contentType":"application/octet-stream","knxv:dpt":"DPST-9-1","knxv:statusAddress":"6402","knxv:pollingTime":5000,"knxv:maxAge":60000}]}
                """);

            AssetTag tag = CreateTag(td, "Setpoint");

            JObject form = JObject.Parse(tag.Address);
            Assert.Equal("3/1/1", (string)form["href"]);
            Assert.Equal("9.001", (string)form["knxv:dpt"]);
            Assert.Equal("3/1/2", (string)form["knxv:statusAddress"]);
            Assert.Equal(60000, (long)form["knxv:maxAge"]);
            Assert.Equal("9.001", tag.Type);
            Assert.Equal(5000, tag.PollingInterval);
            Assert.Equal("Setpoint", tag.Name);
        }

        [Fact]
        public void CreateTag_polls_every_second_by_default()
        {
            AssetTag tag = CreateTag(Td("{}", """ "Light": {"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001"}]} """), "Light");

            Assert.Equal(1000, tag.PollingInterval);
            Assert.Equal("1.001", tag.Type);
        }

        [Fact]
        public void CreateTag_accepts_an_absolute_href_of_the_same_endpoint()
        {
            AssetTag tag = CreateTag(Td("{}", """ "Light": {"type":"boolean","forms":[{"href":"knx://192.168.1.10/1/1/0","knxv:dpt":"1.001"}]} """), "Light");

            Assert.Equal("1/1/0", (string)JObject.Parse(tag.Address)["href"]);
        }

        [Theory]
        [InlineData("""{"type":"boolean","forms":[{"href":"knx://192.168.1.11/1/1/0","knxv:dpt":"1.001"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"/1/1/0","knxv:dpt":"1.001"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"0/0/0","knxv:dpt":"1.001"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"15.000"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001","knxv:statusAddress":"32/0/0"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001","op":"invokeaction"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001","op":[]}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001","contentType":"application/json"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001","knxv:pollingTime":50}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001","knxv:maxAge":500}]}""")]
        [InlineData("""{"type":"boolean","readOnly":true,"forms":[{"href":"1/1/0","knxv:dpt":"1.001","op":["readproperty","writeproperty"]}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001"},{"href":"1/1/1","knxv:dpt":"1.001"}]}""")]
        [InlineData("""{"type":"boolean","forms":[{"href":"3/1/0","knxv:dpt":"9.001"}]}""")]
        [InlineData("""{"type":"integer","forms":[{"href":"3/1/0","knxv:dpt":"9.001"}]}""")]
        [InlineData("""{"type":"string","forms":[{"href":"3/1/0","knxv:dpt":"9.001"}]}""")]
        [InlineData("""{"type":"number","forms":[{"href":"6/0/0","knxv:dpt":"16.000"}]}""")]
        [InlineData("""{"type":"object","forms":[{"href":"1/1/0","knxv:dpt":"1.001"}]}""")]
        public void CreateTag_rejects_forms_that_break_the_binding(string property)
        {
            ThingDescription td = Td("{}", "\"P\": " + property);

            Assert.Throws<ArgumentException>(() => CreateTag(td, "P"));
        }

        [Fact]
        public void CreateTag_accepts_an_integer_datapoint_for_a_number_property()
        {
            AssetTag tag = CreateTag(Td("{}", """ "Energy": {"type":"number","forms":[{"href":"4/0/0","knxv:dpt":"13.010"}]} """), "Energy");

            Assert.Equal("13.010", tag.Type);
        }

        [Fact]
        public void CreateTag_rejects_a_thing_with_invalid_terms_or_base()
        {
            const string property = """ "Light": {"type":"boolean","forms":[{"href":"1/1/0","knxv:dpt":"1.001"}]} """;

            Assert.Throws<ArgumentException>(() => CreateTag(Td("""{"knxv:timeout":0}""", property), "Light"));
            Assert.Throws<ArgumentException>(() => CreateTag(Td("{}", property, "knx://192.168.1.10/1/2/3"), "Light"));
            Assert.Throws<ArgumentException>(() => CreateTag(Td("{}", property, "http://192.168.1.10/"), "Light"));
        }

        [Fact]
        public void The_endpoint_may_come_from_absolute_hrefs()
        {
            ThingDescription td = Td("{}", """ "Light": {"type":"boolean","forms":[{"href":"knx://192.168.1.10/1/1/0","knxv:dpt":"1.001"}]} """, baseUri: null);

            AssetTag tag = CreateTag(td, "Light");

            Assert.Equal("1/1/0", (string)JObject.Parse(tag.Address)["href"]);
        }

        [Fact]
        public void Every_form_of_the_sample_follows_the_binding()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "TestData", "KNX_Building.td.jsonld");
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(File.ReadAllText(path));
            KnxProtocolDriver driver = new();

            Assert.Equal(Base, td.Base);
            Assert.Equal(3000, KnxSettings.FromThingDescription(td).Timeout);
            Assert.NotEmpty(td.Properties);

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                Assert.Single(property.Value.Forms);
                AssetTag tag = driver.CreateTag(td, property.Value.Forms[0], "KNX.Building", 1, property.Key, null, null);
                Assert.Equal(property.Key, tag.Name);
                Assert.Null(JsonConvert.DeserializeObject<KnxForm>(tag.Address).Validate());
            }
        }

        private static AssetTag CreateTag(ThingDescription td, string property)
        {
            return new KnxProtocolDriver().CreateTag(td, td.Properties[property].Forms[0], "knx", 1, property, null, null);
        }

        private static ThingDescription Td(string terms, string properties = "", string baseUri = Base)
        {
            JObject json = JObject.Parse(terms);
            json["@context"] = new JArray("https://www.w3.org/2022/wot/td/v1.1", new JObject { ["knxv"] = KnxForm.BindingNamespace });
            json["name"] = "knx";
            json["title"] = "knx";
            if (baseUri != null)
            {
                json["base"] = baseUri;
            }

            json["properties"] = JObject.Parse("{" + properties + "}");
            return json.ToObject<ThingDescription>();
        }
    }
}
