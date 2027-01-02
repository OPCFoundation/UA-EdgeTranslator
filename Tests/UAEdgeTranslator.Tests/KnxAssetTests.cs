namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The KNX asset and its KNXnet/IP client against an in-memory KNXnet/IP gateway that answers tunnelling
    /// connections, acknowledges and confirms tunnelling requests and plays the devices on the bus.
    /// </summary>
    public partial class KnxAssetTests
    {
        private static readonly KnxEndpoint Gateway = new("192.168.1.10", 3671);
        private static readonly KnxEndpoint Routing = new(KnxEndpoint.RoutingMulticastAddress, 3671);

        // tunnelling connection

        [Fact]
        public async Task Connect_opens_a_tunnel_and_learns_the_individual_address()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway);

            Assert.True(asset.IsConnected);
            Assert.Equal("knx://192.168.1.10:3671/", asset.GetRemoteEndpoint());
            byte[] connect = Assert.Single(gateway.SentOf(KnxServices.ConnectRequest));
            Assert.Equal(new byte[] { 0x04, 0x04, 0x02, 0x00 }, connect[^4..]);
        }

        [Fact]
        public async Task The_client_reports_the_assigned_individual_address()
        {
            FakeKnxGateway gateway = new();
            await using KnxNetIpClient client = new(Gateway, new KnxSettings(), _ => Task.FromResult<IKnxTransport>(gateway));

            await client.ConnectAsync();

            Assert.True(client.IsConnected);
            Assert.Equal("1.1.5", client.IndividualAddress.ToString());
        }

        [Fact]
        public async Task Connect_with_the_default_port()
        {
            FakeKnxGateway gateway = new();
            KnxEndpoint connected = null;
            await using KnxAsset asset = new(new KnxSettings(), (endpoint, _) =>
            {
                connected = endpoint;
                return Task.FromResult<IKnxTransport>(gateway);
            });

            await asset.ConnectAsync("192.168.1.10", 0);

            Assert.Equal(3671, connected.Port);
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_refused_connection_leaves_the_asset_disconnected()
        {
            FakeKnxGateway gateway = new() { ConnectStatus = 0x24 };
            await using KnxAsset asset = await ConnectAsync(gateway);

            Assert.False(asset.IsConnected);
            Assert.True(gateway.Disposed);
            await Assert.ThrowsAsync<IOException>(() => asset.ReadAsync(Tag("1/1/0", "1.001")));
        }

        [Fact]
        public async Task An_unreachable_gateway_leaves_the_asset_disconnected()
        {
            await using KnxAsset asset = new(new KnxSettings(), (_, _) => throw new SocketException((int)SocketError.HostUnreachable));

            await asset.ConnectAsync(Gateway);

            Assert.False(asset.IsConnected);
            Assert.Equal("knx://192.168.1.10:3671/", asset.GetRemoteEndpoint());
        }

        [Fact]
        public async Task A_gateway_that_does_not_answer_the_connect_request_leaves_the_asset_disconnected()
        {
            FakeKnxGateway gateway = new() { AnswerConnect = false };
            await using KnxAsset asset = await ConnectAsync(gateway, configure: client => client.ControlTimeout = TimeSpan.FromMilliseconds(500));

            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task Disconnect_closes_the_tunnel()
        {
            FakeKnxGateway gateway = new();
            KnxAsset asset = await ConnectAsync(gateway);

            await asset.DisposeAsync();

            Assert.False(asset.IsConnected);
            byte[] disconnect = Assert.Single(gateway.SentOf(KnxServices.DisconnectRequest));
            Assert.Equal(FakeKnxGateway.Channel, disconnect[6]);
            Assert.True(gateway.Disposed);
        }

        [Fact]
        public async Task A_disconnect_request_of_the_gateway_closes_the_tunnel()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway);

            gateway.Push(KnxFrames.DisconnectRequest(FakeKnxGateway.Channel, null));

            await WaitUntilAsync(() => !asset.IsConnected);
            await WaitUntilAsync(() => gateway.SentOf(KnxServices.DisconnectResponse).Count == 1);
        }

        [Fact]
        public async Task The_heartbeat_keeps_the_tunnel_open()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway, configure: client => client.HeartbeatInterval = TimeSpan.FromMilliseconds(50));

            await WaitUntilAsync(() => gateway.SentOf(KnxServices.ConnectionStateRequest).Count >= 2);

            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_tunnel_without_heartbeat_responses_is_lost()
        {
            FakeKnxGateway gateway = new() { AnswerConnectionState = false };
            KnxNetIpClient knx = null;
            await using KnxAsset asset = await ConnectAsync(gateway, configure: client =>
            {
                knx = client;
                client.HeartbeatInterval = TimeSpan.FromMilliseconds(50);
            });
            Assert.True(asset.IsConnected);

            // shortened only now, so that the connect response is not held to it
            knx.ControlTimeout = TimeSpan.FromMilliseconds(100);
            await WaitUntilAsync(() => !asset.IsConnected);

            Assert.Equal(3, gateway.SentOf(KnxServices.ConnectionStateRequest).Count);
        }

        // reads

        [Fact]
        public async Task A_value_is_read_once_and_then_kept_from_the_telegrams()
        {
            FakeKnxGateway gateway = new();
            gateway.Bus[KnxGroupAddress.Parse("3/1/0")] = new KnxGroupData([0x0C, 0x1A], false);
            await using KnxAsset asset = await ConnectAsync(gateway);
            AssetTag tag = Tag("3/1/0", "9.001");

            AssetValue first = Assert.IsType<AssetValue>(await asset.ReadAsync(tag));
            Assert.Equal(21.0, first.Value);
            Assert.Equal(0u, first.StatusCode);
            Assert.Equal(1, gateway.ReadRequests(KnxGroupAddress.Parse("3/1/0")));

            gateway.PushIndication(KnxGroupAddress.Parse("3/1/0"), KnxCemi.GroupValueWrite, new KnxGroupData([0x0C, 0x4C], false));
            await WaitUntilAsync(async () => ((AssetValue)await asset.ReadAsync(tag)).Value is 22.0);

            Assert.Equal(1, gateway.ReadRequests(KnxGroupAddress.Parse("3/1/0")));
        }

        [Fact]
        public async Task A_value_sent_by_a_device_is_read_without_a_request()
        {
            FakeKnxGateway gateway = new();
            ConcurrentQueue<KnxGroupAddress> received = new();
            await using KnxAsset asset = await ConnectAsync(gateway, configure: client => client.GroupValueReceived += (address, _) => received.Enqueue(address));
            DateTime before = DateTime.UtcNow;

            gateway.PushIndication(KnxGroupAddress.Parse("1/1/1"), KnxCemi.GroupValueWrite, KnxGroupData.Short(1));
            await WaitUntilAsync(() => received.Contains(KnxGroupAddress.Parse("1/1/1")));

            AssetValue value = (AssetValue)await asset.ReadAsync(Tag("1/1/0", "1.001", status: "1/1/1"));
            Assert.Equal(true, value.Value);
            Assert.InRange(value.SourceTimestamp.Value, before, DateTime.UtcNow);
            Assert.Equal(0, gateway.ReadRequests(KnxGroupAddress.Parse("1/1/1")));
            Assert.Equal(1, gateway.SentOf(KnxServices.TunnellingAck).Count);
        }

        [Fact]
        public async Task The_status_address_is_read_and_the_href_is_written()
        {
            FakeKnxGateway gateway = new();
            gateway.Bus[KnxGroupAddress.Parse("1/1/1")] = KnxGroupData.Short(0);
            await using KnxAsset asset = await ConnectAsync(gateway);
            AssetTag tag = Tag("1/1/0", "1.001", status: "1/1/1");

            Assert.Equal(false, ((AssetValue)await asset.ReadAsync(tag)).Value);
            await asset.WriteAsync(tag, true);

            Assert.Equal(1, gateway.ReadRequests(KnxGroupAddress.Parse("1/1/1")));
            Assert.Equal(0, gateway.ReadRequests(KnxGroupAddress.Parse("1/1/0")));
            Assert.Equal(KnxGroupData.Short(1).Data, gateway.Bus[KnxGroupAddress.Parse("1/1/0")].Data);
        }

        [Fact]
        public async Task A_datapoint_that_does_not_answer_is_waiting_for_initial_data_and_not_asked_again_at_once()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway, timeout: 100);
            AssetTag tag = Tag("5/0/0", "9.001");

            AssetValue first = (AssetValue)await asset.ReadAsync(tag);
            AssetValue second = (AssetValue)await asset.ReadAsync(tag);

            Assert.Equal(Opc.Ua.StatusCodes.BadWaitingForInitialData.Code, first.StatusCode);
            Assert.Equal(Opc.Ua.StatusCodes.BadWaitingForInitialData.Code, second.StatusCode);
            Assert.Null(first.Value);
            Assert.Equal(1, gateway.ReadRequests(KnxGroupAddress.Parse("5/0/0")));
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_value_older_than_max_age_is_requested_again()
        {
            FakeKnxGateway gateway = new();
            KnxGroupAddress address = KnxGroupAddress.Parse("3/1/0");
            gateway.Bus[address] = new KnxGroupData([0x0C, 0x1A], false);
            await using KnxAsset asset = await ConnectAsync(gateway);
            AssetTag tag = Tag("3/1/0", "9.001", maxAge: 1000);

            Assert.Equal(21.0, ((AssetValue)await asset.ReadAsync(tag)).Value);
            Assert.Equal(21.0, ((AssetValue)await asset.ReadAsync(tag)).Value);
            Assert.Equal(1, gateway.ReadRequests(address));

            gateway.Bus[address] = new KnxGroupData([0x0C, 0x4C], false);
            await Task.Delay(1100);

            Assert.Equal(22.0, ((AssetValue)await asset.ReadAsync(tag)).Value);
            Assert.Equal(2, gateway.ReadRequests(address));
        }

        [Fact]
        public async Task A_value_that_does_not_fit_the_datapoint_type_is_a_decoding_error()
        {
            FakeKnxGateway gateway = new();
            gateway.Bus[KnxGroupAddress.Parse("3/1/0")] = new KnxGroupData([0x0C], false);
            await using KnxAsset asset = await ConnectAsync(gateway);

            AssetValue value = (AssetValue)await asset.ReadAsync(Tag("3/1/0", "9.001"));

            Assert.Equal(Opc.Ua.StatusCodes.BadDecodingError.Code, value.StatusCode);
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_write_only_form_is_not_read_from_the_bus()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway);
            AssetTag tag = Tag("0/0/1", "17.001", op: [KnxForm.WriteProperty]);

            Assert.Equal(Opc.Ua.StatusCodes.BadWaitingForInitialData.Code, ((AssetValue)await asset.ReadAsync(tag)).StatusCode);
            await asset.WriteAsync(tag, 5);

            Assert.Equal(5, ((AssetValue)await asset.ReadAsync(tag)).Value);
            Assert.Equal(0, gateway.ReadRequests(KnxGroupAddress.Parse("0/0/1")));
        }

        [Fact]
        public async Task Concurrent_reads_of_a_group_address_share_one_request()
        {
            FakeKnxGateway gateway = new() { AnswerReads = false };
            await using KnxNetIpClient client = new(Gateway, new KnxSettings(), _ => Task.FromResult<IKnxTransport>(gateway));
            await client.ConnectAsync();
            KnxGroupAddress address = KnxGroupAddress.Parse("3/1/0");

            Task<KnxGroupData> first = client.ReadAsync(address, TimeSpan.FromSeconds(10));
            Task<KnxGroupData> second = client.ReadAsync(address, TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => gateway.ReadRequests(address) == 1);
            gateway.PushIndication(address, KnxCemi.GroupValueResponse, new KnxGroupData([0x0C, 0x1A], false));

            Assert.Equal(new byte[] { 0x0C, 0x1A }, (await first).Data);
            Assert.Equal(new byte[] { 0x0C, 0x1A }, (await second).Data);
            Assert.Equal(1, gateway.ReadRequests(address));
        }

        [Fact]
        public async Task Reading_without_a_connection_fails()
        {
            await using KnxAsset asset = new();

            await Assert.ThrowsAsync<IOException>(() => asset.ReadAsync(Tag("1/1/0", "1.001")));
            await Assert.ThrowsAsync<IOException>(() => asset.ReadManyAsync([Tag("1/1/0", "1.001")]));
        }

        // tunnelling

        [Fact]
        public async Task A_repeated_tunnelling_request_is_acknowledged_but_processed_once()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway);
            KnxGroupAddress address = KnxGroupAddress.Parse("1/2/1");
            AssetTag tag = Tag("1/2/0", "5.001", status: "1/2/1");

            gateway.PushTunnelled(0, KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, address, KnxCemi.GroupValueWrite, new KnxGroupData([0xFF], false)));
            gateway.PushTunnelled(0, KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, address, KnxCemi.GroupValueWrite, new KnxGroupData([0x00], false)));
            await WaitUntilAsync(() => gateway.SentOf(KnxServices.TunnellingAck).Count == 2);

            Assert.Equal(100.0, ((AssetValue)await asset.ReadAsync(tag)).Value);
            Assert.All(gateway.SentOf(KnxServices.TunnellingAck), ack => Assert.Equal(0, ack[8]));

            gateway.PushTunnelled(1, KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, address, KnxCemi.GroupValueWrite, new KnxGroupData([0x00], false)));
            await WaitUntilAsync(async () => ((AssetValue)await asset.ReadAsync(tag)).Value is 0.0);
        }

        [Fact]
        public async Task Tunnelling_requests_of_another_channel_or_out_of_sequence_are_ignored()
        {
            FakeKnxGateway gateway = new();
            ConcurrentQueue<KnxGroupAddress> received = new();
            await using KnxAsset asset = await ConnectAsync(gateway, configure: client => client.GroupValueReceived += (address, _) => received.Enqueue(address));
            KnxGroupAddress address = KnxGroupAddress.Parse("1/1/1");
            byte[] cemi = KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, address, KnxCemi.GroupValueWrite, KnxGroupData.Short(1));

            gateway.Push(KnxFrames.TunnellingRequest((byte)(FakeKnxGateway.Channel + 1), 0, cemi));
            gateway.PushTunnelled(5, cemi);
            gateway.PushTunnelled(0, KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, address, KnxCemi.GroupValueWrite, KnxGroupData.Short(0)));
            await WaitUntilAsync(() => !received.IsEmpty);

            Assert.Single(received);
            Assert.Single(gateway.SentOf(KnxServices.TunnellingAck));
            Assert.Equal(false, ((AssetValue)await asset.ReadAsync(Tag("1/1/0", "1.001", status: "1/1/1"))).Value);
        }

        [Fact]
        public async Task Writes_are_sent_with_increasing_sequence_numbers()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway);
            AssetTag tag = Tag("3/1/1", "9.001");

            await asset.WriteAsync(tag, 21.0);
            await asset.WriteAsync(tag, 22.0);

            List<byte[]> requests = gateway.SentOf(KnxServices.TunnellingRequest);
            Assert.Equal(new[] { 0, 1 }, requests.Select(r => (int)r[8]));
            Assert.All(requests, r => Assert.Equal(FakeKnxGateway.Channel, r[7]));
            Assert.Equal(new byte[] { 0x0C, 0x4C }, gateway.Bus[KnxGroupAddress.Parse("3/1/1")].Data);
            Assert.Equal(22.0, ((AssetValue)await asset.ReadAsync(tag)).Value);
        }

        [Fact]
        public async Task A_negative_confirmation_fails_the_write()
        {
            FakeKnxGateway gateway = new() { ConfirmPositive = false };
            await using KnxAsset asset = await ConnectAsync(gateway);

            await Assert.ThrowsAsync<IOException>(() => asset.WriteAsync(Tag("1/1/0", "1.001"), true));

            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_write_without_confirmation_times_out()
        {
            FakeKnxGateway gateway = new() { Confirm = false };
            await using KnxAsset asset = await ConnectAsync(gateway, timeout: 100);

            await Assert.ThrowsAsync<TimeoutException>(() => asset.WriteAsync(Tag("1/1/0", "1.001"), true));

            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_tunnelling_request_without_ack_is_repeated_once_and_then_closes_the_tunnel()
        {
            FakeKnxGateway gateway = new() { AckTunnelling = false };
            await using KnxAsset asset = await ConnectAsync(gateway, configure: client => client.AckTimeout = TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAsync<TimeoutException>(() => asset.WriteAsync(Tag("1/1/0", "1.001"), true));

            List<byte[]> requests = gateway.SentOf(KnxServices.TunnellingRequest);
            Assert.Equal(2, requests.Count);
            Assert.Equal(requests[0], requests[1]);
            await WaitUntilAsync(() => !asset.IsConnected);
            await WaitUntilAsync(() => gateway.SentOf(KnxServices.DisconnectRequest).Count == 1);
        }

        [Fact]
        public async Task A_rejected_tunnelling_request_fails_the_write()
        {
            FakeKnxGateway gateway = new() { AckStatus = 0x29 };
            await using KnxAsset asset = await ConnectAsync(gateway);

            await Assert.ThrowsAsync<IOException>(() => asset.WriteAsync(Tag("1/1/0", "1.001"), true));
        }

        [Fact]
        public async Task Writes_check_the_operation_and_the_value()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway);

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag("3/1/0", "9.001", op: [KnxForm.ReadProperty]), 21.0));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => asset.WriteAsync(Tag("1/2/0", "5.001"), 120));
            Assert.Empty(gateway.SentOf(KnxServices.TunnellingRequest));
        }

        // routing

        [Fact]
        public async Task Routing_sends_indications_with_the_configured_source()
        {
            FakeKnxGateway gateway = new() { IsRouting = true };
            KnxSettings settings = new() { IndividualAddress = new KnxIndividualAddress(0x11FA) };
            await using KnxAsset asset = new(settings, (_, _) => Task.FromResult<IKnxTransport>(gateway));
            await asset.ConnectAsync(Routing);

            Assert.True(asset.IsConnected);
            Assert.Empty(gateway.SentOf(KnxServices.ConnectRequest));

            await asset.WriteAsync(Tag("1/1/0", "1.001"), true);

            byte[] indication = Assert.Single(gateway.SentOf(KnxServices.RoutingIndication));
            KnxGroupTelegram telegram = KnxFrames.ParseGroupTelegram(indication.AsSpan(6));
            Assert.Equal(KnxCemi.LDataInd, telegram.MessageCode);
            Assert.Equal(0x11FA, telegram.Source);
            Assert.Equal("1/1/0", telegram.Destination.ToString());
            Assert.Equal(KnxCemi.GroupValueWrite, telegram.Service);
            Assert.Equal(new byte[] { 0x01 }, telegram.Value.Data);
        }

        [Fact]
        public async Task Routing_reads_answer_from_routing_indications()
        {
            FakeKnxGateway gateway = new() { IsRouting = true };
            gateway.Bus[KnxGroupAddress.Parse("3/1/0")] = new KnxGroupData([0x0C, 0x1A], false);
            ConcurrentQueue<KnxGroupAddress> received = new();
            await using KnxAsset asset = new(new KnxSettings(), (_, _) => Task.FromResult<IKnxTransport>(gateway))
            {
                ConfigureClient = client => client.GroupValueReceived += (address, _) => received.Enqueue(address)
            };
            await asset.ConnectAsync(Routing);

            Assert.Equal(21.0, ((AssetValue)await asset.ReadAsync(Tag("3/1/0", "9.001"))).Value);

            gateway.Push(KnxFrames.RoutingIndication(KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, KnxGroupAddress.Parse("5/0/0"), KnxCemi.GroupValueWrite, new KnxGroupData([0x86, 0xA0], false))));
            await WaitUntilAsync(() => received.Contains(KnxGroupAddress.Parse("5/0/0")));

            Assert.Equal(-3.52, ((AssetValue)await asset.ReadAsync(Tag("5/0/0", "9.001"))).Value);
            Assert.Equal(0, gateway.ReadRequests(KnxGroupAddress.Parse("5/0/0")));
        }

        [Fact]
        public async Task Routing_busy_delays_the_next_indication()
        {
            FakeKnxGateway gateway = new() { IsRouting = true };
            ConcurrentQueue<KnxGroupAddress> received = new();
            await using KnxAsset asset = new(new KnxSettings(), (_, _) => Task.FromResult<IKnxTransport>(gateway))
            {
                ConfigureClient = client => client.GroupValueReceived += (address, _) => received.Enqueue(address)
            };
            await asset.ConnectAsync(Routing);

            // The pause starts when the client handles the busy frame, which is no earlier than this push, so the
            // write must not be sent before the 100 ms wait time has passed since the push, however slow the machine is.
            Stopwatch watch = Stopwatch.StartNew();
            gateway.Push(Frame(KnxServices.RoutingBusy, 0x06, 0x00, 0x00, 0x64, 0x00, 0x00));

            // frames are handled in order, so once this indication arrived the busy frame has been handled too
            gateway.PushIndication(KnxGroupAddress.Parse("5/0/0"), KnxCemi.GroupValueWrite, KnxGroupData.Short(1));
            await WaitUntilAsync(() => received.Contains(KnxGroupAddress.Parse("5/0/0")));

            await asset.WriteAsync(Tag("1/1/0", "1.001"), true);

            // allows for the coarse resolution (about 16 ms on Windows) of Environment.TickCount64 the pause is measured with
            Assert.True(watch.ElapsedMilliseconds >= 80, $"The write was sent {watch.ElapsedMilliseconds} ms after the busy frame.");
        }

        // batches

        [Fact]
        public async Task ReadMany_reads_all_tags_together()
        {
            FakeKnxGateway gateway = new();
            gateway.Bus[KnxGroupAddress.Parse("3/1/0")] = new KnxGroupData([0x0C, 0x1A], false);
            gateway.Bus[KnxGroupAddress.Parse("1/1/1")] = KnxGroupData.Short(1);
            await using KnxAsset asset = await ConnectAsync(gateway, timeout: 1000);
            Assert.IsAssignableFrom<IBatchAsset>(asset);

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(
            [
                Tag("3/1/0", "9.001"),
                Tag("1/1/0", "1.001", status: "1/1/1"),
                Tag("5/0/0", "9.001")
            ]);

            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(21.0, ((AssetValue)results[0].Value).Value);
            Assert.Equal(true, ((AssetValue)results[1].Value).Value);
            Assert.Equal(Opc.Ua.StatusCodes.BadWaitingForInitialData.Code, ((AssetValue)results[2].Value).StatusCode);
        }

        [Fact]
        public async Task ReadMany_fails_when_the_connection_is_lost()
        {
            FakeKnxGateway gateway = new() { AnswerReads = false };
            await using KnxAsset asset = await ConnectAsync(gateway, timeout: 2000);

            Task<IReadOnlyList<AssetTagResult>> read = asset.ReadManyAsync([Tag("3/1/0", "9.001")]);
            await WaitUntilAsync(() => gateway.ReadRequests(KnxGroupAddress.Parse("3/1/0")) == 1);
            gateway.Push(KnxFrames.DisconnectRequest(FakeKnxGateway.Channel, null));

            await Assert.ThrowsAsync<IOException>(() => read);
        }

        [Fact]
        public async Task WriteMany_reports_every_tag()
        {
            FakeKnxGateway gateway = new();
            await using KnxAsset asset = await ConnectAsync(gateway);

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(
                [Tag("1/1/0", "1.001"), Tag("3/1/0", "9.001", op: [KnxForm.ReadProperty]), Tag("3/1/1", "9.001")],
                [true, 20.0, 21.0]);

            Assert.True(results[0].IsSuccess);
            Assert.IsType<InvalidOperationException>(results[1].Error);
            Assert.True(results[2].IsSuccess);
            Assert.Equal(2, gateway.SentOf(KnxServices.TunnellingRequest).Count);
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteManyAsync([Tag("1/1/0", "1.001")], []));
        }

        [Fact]
        public async Task Actions_are_not_mapped()
        {
            await using KnxAsset asset = new();

            AssetActionResult result = await asset.ExecuteActionAsync(null, null);

            Assert.NotNull(result);
        }

        // helpers

        private static async Task<KnxAsset> ConnectAsync(FakeKnxGateway gateway, int timeout = 1000, Action<KnxNetIpClient> configure = null)
        {
            KnxAsset asset = new(new KnxSettings { Timeout = timeout }, (_, _) => Task.FromResult<IKnxTransport>(gateway))
            {
                ConfigureClient = client =>
                {
                    // The fake answers at once, but the receive loop runs on the thread pool, which a busy
                    // test run may not serve for a while; tests that expect no answer shorten these.
                    client.ControlTimeout = TimeSpan.FromSeconds(10);
                    client.AckTimeout = TimeSpan.FromSeconds(10);
                    configure?.Invoke(client);
                }
            };

            await asset.ConnectAsync(Gateway);
            return asset;
        }

        private static AssetTag Tag(string href, string dpt, string status = null, long? maxAge = null, string[] op = null)
        {
            KnxForm form = new() { Href = href, Dpt = dpt, StatusAddress = status, MaxAge = maxAge, Op = op };
            return new AssetTag { Name = href, Address = JsonConvert.SerializeObject(form), Type = dpt, PollingInterval = 1000 };
        }

        private static byte[] Frame(ushort service, params byte[] body)
        {
            int total = 6 + body.Length;
            return [0x06, 0x10, (byte)(service >> 8), (byte)service, (byte)(total >> 8), (byte)total, .. body];
        }

        private static Task WaitUntilAsync(Func<bool> condition)
        {
            return WaitUntilAsync(() => Task.FromResult(condition()));
        }

        private static async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (!await condition())
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(30))
                {
                    Assert.Fail("The condition was not met within 30 s.");
                }

                await Task.Delay(10);
            }
        }

        /// <summary>
        /// A KNXnet/IP tunnelling server, or a routing group, with the devices of a bus: it answers the control
        /// requests, acknowledges and confirms tunnelling requests, answers GroupValue_Read from <see cref="Bus"/>
        /// and keeps the values written.
        /// </summary>
        private sealed class FakeKnxGateway : IKnxTransport
        {
            public const byte Channel = 7;

            private readonly System.Threading.Channels.Channel<byte[]> _toClient = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
            private readonly List<byte[]> _sent = [];
            private readonly ConcurrentDictionary<KnxGroupAddress, int> _reads = new();
            private byte _sequence;

            public ConcurrentDictionary<KnxGroupAddress, KnxGroupData> Bus { get; } = new();

            public bool IsRouting { get; init; }

            public bool AnswerConnect { get; init; } = true;

            public byte ConnectStatus { get; init; }

            public bool AnswerConnectionState { get; init; } = true;

            public byte ConnectionStateStatus { get; init; }

            public bool AckTunnelling { get; init; } = true;

            public byte AckStatus { get; init; }

            public bool Confirm { get; init; } = true;

            public bool ConfirmPositive { get; init; } = true;

            public bool AnswerReads { get; init; } = true;

            public bool Disposed { get; private set; }

            public IPEndPoint LocalEndPoint => IsRouting ? null : new IPEndPoint(IPAddress.Parse("192.168.1.50"), 50000);

            public int ReadRequests(KnxGroupAddress address) => _reads.TryGetValue(address, out int count) ? count : 0;

            public List<byte[]> SentOf(ushort service)
            {
                lock (_sent)
                {
                    return _sent.Where(f => KnxFrames.TryReadHeader(f, out ushort s) && (s == service)).ToList();
                }
            }

            public void Push(byte[] frame) => _toClient.Writer.TryWrite(frame);

            public void PushTunnelled(byte sequence, byte[] cemi) => Push(KnxFrames.TunnellingRequest(Channel, sequence, cemi));

            /// <summary>Sends a group telegram of a device to the client, in the frame of the connection.</summary>
            public void PushIndication(KnxGroupAddress address, int service, KnxGroupData value)
            {
                byte[] cemi = KnxFrames.GroupData(KnxCemi.LDataInd, 0x1101, address, service, value);
                if (IsRouting)
                {
                    Push(KnxFrames.RoutingIndication(cemi));
                }
                else
                {
                    PushTunnelled(_sequence++, cemi);
                }
            }

            public Task SendAsync(byte[] datagram, CancellationToken cancellationToken)
            {
                lock (_sent)
                {
                    _sent.Add(datagram);
                }

                Assert.True(KnxFrames.TryReadHeader(datagram, out ushort service));
                switch (service)
                {
                    case KnxServices.ConnectRequest:
                        if (AnswerConnect)
                        {
                            // channel, status, data endpoint HPAI and the CRD with the individual address 1.1.5
                            Push(Frame(KnxServices.ConnectResponse, Channel, ConnectStatus, 0x08, 0x01, 192, 168, 1, 10, 0x0E, 0x57, 0x04, 0x04, 0x11, 0x05));
                        }

                        break;

                    case KnxServices.ConnectionStateRequest:
                        if (AnswerConnectionState)
                        {
                            Push(Frame(KnxServices.ConnectionStateResponse, Channel, ConnectionStateStatus));
                        }

                        break;

                    case KnxServices.DisconnectRequest:
                        Push(KnxFrames.DisconnectResponse(Channel, 0));
                        break;

                    case KnxServices.TunnellingRequest:
                        Assert.Equal(Channel, datagram[7]);
                        if (!AckTunnelling)
                        {
                            break;
                        }

                        Push(KnxFrames.TunnellingAck(Channel, datagram[8], AckStatus));
                        if (AckStatus == 0)
                        {
                            OnTelegram(KnxFrames.ParseGroupTelegram(datagram.AsSpan(10)));
                        }

                        break;

                    case KnxServices.RoutingIndication:
                        OnTelegram(KnxFrames.ParseGroupTelegram(datagram.AsSpan(6)));
                        break;
                }

                return Task.CompletedTask;
            }

            public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
            {
                return await _toClient.Reader.ReadAsync(cancellationToken);
            }

            public void Dispose()
            {
                Disposed = true;
                _toClient.Writer.TryComplete();
            }

            private void OnTelegram(KnxGroupTelegram telegram)
            {
                Assert.NotNull(telegram);
                if (!IsRouting && Confirm)
                {
                    byte[] confirmation = KnxFrames.GroupData(KnxCemi.LDataCon, 0x1105, telegram.Destination, telegram.Service, telegram.Service == KnxCemi.GroupValueRead ? null : telegram.Value);
                    if (!ConfirmPositive)
                    {
                        confirmation[2] |= 0x01;
                    }

                    PushTunnelled(_sequence++, confirmation);
                }

                if (telegram.Service == KnxCemi.GroupValueRead)
                {
                    _reads.AddOrUpdate(telegram.Destination, 1, (_, count) => count + 1);
                    if (AnswerReads && Bus.TryGetValue(telegram.Destination, out KnxGroupData value))
                    {
                        PushIndication(telegram.Destination, KnxCemi.GroupValueResponse, value);
                    }
                }
                else if (telegram.Service == KnxCemi.GroupValueWrite)
                {
                    Bus[telegram.Destination] = telegram.Value;
                }
            }
        }
    }
}
