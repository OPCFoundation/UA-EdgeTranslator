namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>The KNX driver over real UDP datagrams, and how its client treats failures and malformed frames.</summary>
    public partial class KnxAssetTests
    {
        [Fact]
        public async Task The_driver_reads_and_writes_over_a_udp_tunnel()
        {
            FakeKnxGateway gateway = new();
            KnxGroupAddress light = new((1 << 11) | (1 << 8));
            gateway.Bus[light] = KnxGroupData.Short(1);
            await using UdpGateway server = new(gateway);
            ThingDescription td = Td(server.BaseUri);
            KnxProtocolDriver driver = new();

            AssetConnection connection = await driver.CreateAndConnectAssetAsync(td);
            KnxAsset asset = Assert.IsType<KnxAsset>(connection.Asset);
            AssetTag tag = driver.CreateTag(td, td.Properties["Light"].Forms[0], "knx", connection.UnitId, "Light", null, null);

            Assert.True(asset.IsConnected);
            Assert.Equal(1, connection.UnitId);
            Assert.Equal(server.BaseUri, asset.GetRemoteEndpoint());
            Assert.Equal(true, Assert.IsType<AssetValue>(await asset.ReadAsync(tag)).Value);
            await asset.WriteAsync(tag, false);
            Assert.Equal([0], gateway.Bus[light].Data);

            // the client announces the local endpoint of its socket
            byte[] connect = Assert.Single(gateway.SentOf(KnxServices.ConnectRequest));
            Assert.Equal(new byte[] { 127, 0, 0, 1 }, connect[8..12]);

            await asset.DisposeAsync();
            Assert.Single(gateway.SentOf(KnxServices.DisconnectRequest));
        }

        [Fact]
        public async Task An_endpoint_without_an_address_cannot_be_opened()
        {
            await Assert.ThrowsAsync<ArgumentNullException>(() => UdpKnxTransport.OpenAsync(null, default));
            await Assert.ThrowsAnyAsync<SocketException>(() => UdpKnxTransport.OpenAsync(new KnxEndpoint("no-such-host.invalid", 3671), default));
        }

        [Theory]
        [InlineData(0x01, "host protocol type not supported (0x01)")]
        [InlineData(0x02, "protocol version not supported (0x02)")]
        [InlineData(0x04, "sequence number out of order (0x04)")]
        [InlineData(0x21, "no active connection with this channel (0x21)")]
        [InlineData(0x22, "connection type not supported (0x22)")]
        [InlineData(0x23, "connection option not supported (0x23)")]
        [InlineData(0x24, "all tunnelling connections are in use (0x24)")]
        [InlineData(0x26, "data connection error (0x26)")]
        [InlineData(0x27, "KNX subnetwork connection error (0x27)")]
        [InlineData(0x29, "tunnelling layer not supported (0x29)")]
        [InlineData(0x7E, "error 0x7E")]
        public async Task A_refused_connection_names_the_status_of_the_server(byte status, string expected)
        {
            await using KnxNetIpClient client = new(Gateway, null, _ => Task.FromResult<IKnxTransport>(new FakeKnxGateway { ConnectStatus = status }));

            IOException ex = await Assert.ThrowsAsync<IOException>(() => client.ConnectAsync());

            Assert.EndsWith($"refused the tunnelling connection: {expected}.", ex.Message, StringComparison.Ordinal);
            Assert.False(client.IsConnected);
        }

        [Fact]
        public async Task A_tunnel_the_server_reports_as_broken_is_lost_at_once()
        {
            FakeKnxGateway gateway = new() { ConnectionStateStatus = 0x21 };
            await using KnxAsset asset = await ConnectAsync(gateway, configure: client => client.HeartbeatInterval = TimeSpan.FromMilliseconds(20));

            await WaitUntilAsync(() => !asset.IsConnected);

            Assert.Single(gateway.SentOf(KnxServices.ConnectionStateRequest));
        }

        [Fact]
        public async Task A_failing_transport_fails_the_pending_write_and_closes_the_tunnel()
        {
            FakeKnxGateway gateway = new() { AckTunnelling = false };
            await using KnxNetIpClient client = new(Gateway, new KnxSettings(), _ => Task.FromResult<IKnxTransport>(gateway))
            {
                AckTimeout = TimeSpan.FromSeconds(30)
            };
            await client.ConnectAsync();
            Task write = client.WriteAsync(new KnxGroupAddress(1), KnxGroupData.Short(1));
            await WaitUntilAsync(() => gateway.SentOf(KnxServices.TunnellingRequest).Count == 1);

            gateway.Dispose();

            IOException ex = await Assert.ThrowsAsync<IOException>(() => write);
            Assert.Contains("failed", ex.Message, StringComparison.Ordinal);
            Assert.False(client.IsConnected);
            await Assert.ThrowsAsync<IOException>(() => client.ReadAsync(new KnxGroupAddress(1), TimeSpan.FromSeconds(1)));
            ex = await Assert.ThrowsAsync<IOException>(() => client.WriteAsync(new KnxGroupAddress(1), KnxGroupData.Short(1)));
            Assert.StartsWith("Not connected to the KNXnet/IP endpoint", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Malformed_frames_and_failing_handlers_do_not_stop_the_telegrams()
        {
            FakeKnxGateway gateway = new();
            await using KnxNetIpClient client = new(Gateway, new KnxSettings(), _ => Task.FromResult<IKnxTransport>(gateway));
            List<KnxGroupAddress> raised = [];
            client.GroupValueReceived += (address, _) =>
            {
                lock (raised)
                {
                    raised.Add(address);
                }

                throw new InvalidOperationException("handler");
            };
            await client.ConnectAsync();
            KnxGroupAddress first = new(10);
            KnxGroupAddress second = new(11);

            gateway.Push([0x01, 0x02]);
            gateway.Push(Frame(0x0999, 1, 2, 3));
            gateway.Push(Frame(KnxServices.TunnellingRequest, 4));
            gateway.Push(Frame(KnxServices.TunnellingAck, 4));
            gateway.Push(Frame(KnxServices.DisconnectRequest));
            gateway.Push(Frame(KnxServices.TunnellingRequest, 4, 99, 0, 0));
            gateway.PushIndication(first, KnxCemi.GroupValueWrite, KnxGroupData.Short(1));
            gateway.PushIndication(first, KnxCemi.GroupValueRead, null);
            gateway.PushIndication(second, KnxCemi.GroupValueWrite, KnxGroupData.Short(1));

            await WaitUntilAsync(() =>
            {
                lock (raised)
                {
                    return raised.Count == 2;
                }
            });
            Assert.True(client.IsConnected);
            Assert.Equal([first, second], raised);
            Assert.True(client.TryGetValue(first, out KnxGroupData value, out _));
            Assert.Equal([1], value.Data);
        }

        [Fact]
        public async Task An_asset_without_an_endpoint_or_with_invalid_terms_is_not_created()
        {
            KnxProtocolDriver driver = new();

            Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => driver.CreateAndConnectAssetAsync(new ThingDescription { Name = "knx" }));
            Assert.Contains("needs a base in the format knx://host[:port]/", ex.Message, StringComparison.Ordinal);

            ThingDescription td = Td("knx://127.0.0.1:1/");
            td.AdditionalData = new Dictionary<string, object> { ["knxv:timeout"] = 0 };
            await Assert.ThrowsAnyAsync<ArgumentException>(() => driver.CreateAndConnectAssetAsync(td));
        }

        [Fact]
        public void A_form_outside_of_the_properties_is_checked_on_its_own()
        {
            KnxProtocolDriver driver = new();
            ThingDescription td = Td("knx://127.0.0.1/");
            JObject form = new() { ["href"] = "1/2/3", ["knxv:dpt"] = "9.001" };

            Assert.Equal("9.001", driver.CreateTag(td, form, "knx", 1, "Other", null, null).Type);
            Assert.Equal("9.001", driver.CreateTag(new ThingDescription { Base = td.Base }, form.ToString(), "knx", 1, "Other", null, null).Type);

            // the property is found by its href when the variable has another name, so its type is still checked
            form["href"] = "1/1/0";
            ArgumentException ex = Assert.Throws<ArgumentException>(() => driver.CreateTag(td, form, "knx", 1, "Other", null, null));
            Assert.Contains("needs a property of type number, not boolean", ex.Message, StringComparison.Ordinal);

            form["knxv:dpt"] = "13.001";
            ex = Assert.Throws<ArgumentException>(() => driver.CreateTag(td, form, "knx", 1, "Light", null, null));
            Assert.Contains("needs a property of type integer or number, not boolean", ex.Message, StringComparison.Ordinal);

            form["knxv:pollingTime"] = "often";
            ex = Assert.Throws<ArgumentException>(() => driver.CreateTag(td, form, "knx", 1, "Light", null, null));
            Assert.StartsWith("Form 1/1/0: ", ex.Message, StringComparison.Ordinal);
        }

        public static TheoryData<string, object, string> ConvertedValues => new()
        {
            { "1.001", "True", "01" },
            { "1.001", " ON ", "01" },
            { "1.001", "1", "01" },
            { "1.001", 1.0, "01" },
            { "5.010", true, "01" },
            { "5.010", " 12 ", "0C" },
            { "7.001", 500m, "01F4" },
            { "9.001", "21", "0C1A" },
            { "10.001", new TimeSpan(8, 5, 1), "080501" },
            { "10.001", new TimeOnly(8, 5, 2), "080502" },
            { "11.001", new DateOnly(2026, 3, 15), "0F031A" },
            { "11.001", new DateTime(2026, 3, 15, 1, 2, 3, DateTimeKind.Utc), "0F031A" }
        };

        [Theory]
        [MemberData(nameof(ConvertedValues))]
        public void A_value_of_another_clr_type_is_converted_to_the_datapoint_type(string dpt, object value, string hex)
        {
            KnxGroupData data = KnxDatapointType.Parse(dpt).Encode(value);

            Assert.Equal(hex, Convert.ToHexString(data.Data));
            Assert.Equal(data.IsShort ? "short 0x" + hex : hex, data.ToString());
        }

        public static TheoryData<string, object, string> RefusedValues => new()
        {
            { "1.001", new object(), "is not a boolean for DPT 1.001." },
            { "5.010", "many", "is not an integer for DPT 5.010." },
            { "5.010", new object(), "is not an integer for DPT 5.010." },
            { "5.010", 1E+30, "is not an integer for DPT 5.010." },
            { "9.001", "warm", "is not a number for DPT 9.001." },
            { "9.001", new object(), "is not a number for DPT 9.001." },
            { "10.001", TimeSpan.FromDays(1), "DPT 10.001 is a time of day." },
            { "10.001", TimeSpan.FromSeconds(-1), "DPT 10.001 is a time of day." },
            { "232.600", "#FFF", "is not of the form #RRGGBB for DPT 232.600." },
            { "232.600", "#GG0000", "is not of the form #RRGGBB for DPT 232.600." }
        };

        [Theory]
        [MemberData(nameof(RefusedValues))]
        public void A_value_that_cannot_be_converted_is_refused_with_the_reason(string dpt, object value, string expected)
        {
            ArgumentException ex = Assert.ThrowsAny<ArgumentException>(() => KnxDatapointType.Parse(dpt).Encode(value));

            Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(double.NaN)]
        [InlineData(1E+6)]
        [InlineData(-1E+6)]
        public void A_float16_outside_of_its_range_is_refused(double value)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => KnxDatapointType.EncodeFloat16(value));
        }

        [Fact]
        public void Equal_datapoint_types_are_interchangeable_as_keys()
        {
            HashSet<KnxDatapointType> types = [KnxDatapointType.Parse("9.001"), KnxDatapointType.Parse("DPST-9-1"), KnxDatapointType.Parse("9.002")];

            Assert.Equal(2, types.Count);
            Assert.False(KnxDatapointType.Parse("9.001").Equals("9.001"));
        }

        [Fact]
        public void Frames_without_a_usable_endpoint_or_telegram_are_ignored()
        {
            byte[] search = KnxFrames.SearchRequest(new IPEndPoint(IPAddress.Parse("10.1.2.3"), 1000));
            Assert.Equal(Frame(KnxServices.SearchRequest, 8, 1, 10, 1, 2, 3, 0x03, 0xE8), search);

            IPEndPoint sender = new(IPAddress.Loopback, 3671);
            Assert.Null(KnxFrames.ParseSearchResponse(Frame(KnxServices.SearchResponse, 8, 2, 10, 1, 2, 3, 0x03, 0xE8), sender));

            byte[] cemi = KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, new KnxGroupAddress(1), KnxCemi.GroupValueWrite, KnxGroupData.Short(1));
            cemi[8] = 5;
            Assert.Null(KnxFrames.ParseGroupTelegram(cemi));
        }

        private static ThingDescription Td(string baseUri)
        {
            ThingDescription td = JObject.Parse("""
                { "name": "knx", "properties": { "Light": { "type": "boolean", "forms": [ { "href": "1/1/0", "knxv:dpt": "1.001" } ] } } }
                """).ToObject<ThingDescription>();
            td.Base = baseUri;
            return td;
        }

        /// <summary>Carries the frames of a fake gateway over a loopback UDP socket.</summary>
        private sealed class UdpGateway : IAsyncDisposable
        {
            private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
            private readonly CancellationTokenSource _stop = new();
            private readonly Task _loop;

            public UdpGateway(FakeKnxGateway gateway)
            {
                BaseUri = $"knx://127.0.0.1:{((IPEndPoint)_udp.Client.LocalEndPoint).Port}/";
                _loop = Task.Run(() => RunAsync(gateway));
            }

            public string BaseUri { get; }

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                await _loop;
                _udp.Dispose();
                _stop.Dispose();
            }

            private async Task RunAsync(FakeKnxGateway gateway)
            {
                Task replies = null;
                try
                {
                    while (true)
                    {
                        UdpReceiveResult received = await _udp.ReceiveAsync(_stop.Token);
                        await gateway.SendAsync(received.Buffer, _stop.Token);
                        replies ??= ReplyAsync(gateway, received.RemoteEndPoint);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException)
                {
                    // stopped, or the client closed its socket
                }

                await (replies ?? Task.CompletedTask);
            }

            private async Task ReplyAsync(FakeKnxGateway gateway, IPEndPoint client)
            {
                try
                {
                    while (true)
                    {
                        byte[] frame = await gateway.ReceiveAsync(_stop.Token);
                        await _udp.SendAsync(frame, client, _stop.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    // stopped
                }
            }
        }
    }
}
