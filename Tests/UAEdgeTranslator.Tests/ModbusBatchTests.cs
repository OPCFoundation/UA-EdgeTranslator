namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The Modbus drivers implement <see cref="IBatchAsset"/>: tags of the same unit and
    /// table whose ranges touch or overlap are read (or written) with one request.
    /// </summary>
    public class ModbusBatchTests
    {
        [Fact]
        public void Touching_and_overlapping_ranges_of_a_unit_and_table_are_coalesced()
        {
            AssetTag[] tags =
            [
                Register("a", 0, 4),
                Register("b", 2, 4),
                Register("c", 6, 1),
                Register("gap", 8, 1),
                Register("other unit", 0, 1, unit: 2),
                Register("input", 0, 1, entity: "InputRegister"),
            ];

            IReadOnlyList<ModbusReadBlock> blocks = ModbusBatch.PlanReads(tags, out IReadOnlyList<int> singles);

            Assert.Empty(singles);
            Assert.Collection(
                blocks.OrderBy(b => b.UnitId).ThenBy(b => b.Table).ThenBy(b => b.Start),
                b => AssertBlock(b, 1, ModbusTable.HoldingRegister, 0, 7, 0, 1, 2),
                b => AssertBlock(b, 1, ModbusTable.HoldingRegister, 8, 1, 3),
                b => AssertBlock(b, 1, ModbusTable.InputRegister, 0, 1, 5),
                b => AssertBlock(b, 2, ModbusTable.HoldingRegister, 0, 1, 4));
        }

        [Fact]
        public void A_coalesced_read_never_exceeds_the_Modbus_limits()
        {
            AssetTag[] tags =
            [
                Register("a", 0, 100),
                Register("b", 100, 30),
                Bit("c", 0, 1990),
                Bit("d", 1990, 20),
            ];

            IReadOnlyList<ModbusReadBlock> blocks = ModbusBatch.PlanReads(tags, out _);

            Assert.Equal(4, blocks.Count);
            Assert.All(blocks, b => Assert.Single(b.Members));
        }

        [Fact]
        public void Tags_that_cannot_be_batched_are_read_one_by_one()
        {
            AssetTag[] tags =
            [
                Register("no quantity", 0, 1),
                Register("unknown entity", 0, 1, entity: "Bogus"),
                Register("too many", 0, 126),
            ];
            tags[0].Address = "0";

            ModbusBatch.PlanReads(tags, out IReadOnlyList<int> singles);

            Assert.Equal(new[] { 0, 1, 2 }, singles);
        }

        [Fact]
        public void Adjacent_writes_are_merged_and_overlapping_writes_keep_their_order()
        {
            AssetTag[] adjacent = [Register("a", 10, 1, type: "Short"), Register("b", 11, 2, type: "Float"), Register("c", 20, 1, type: "Short")];
            IReadOnlyList<ModbusWriteBlock> merged = ModbusBatch.PlanWrites(adjacent, [1, 2.5f, 3], out _, out _);

            Assert.Collection(
                merged.OrderBy(b => b.Start),
                b => { Assert.Equal(10, b.Start); Assert.Equal(3, b.Registers.Length); Assert.Equal(new[] { 0, 1 }, b.Members); },
                b => { Assert.Equal(20, b.Start); Assert.Single(b.Registers); });

            AssetTag[] overlapping = [Register("wide", 10, 2, type: "Integer"), Register("narrow", 11, 1, type: "Short")];
            IReadOnlyList<ModbusWriteBlock> ordered = ModbusBatch.PlanWrites(overlapping, [1, 2], out _, out _);

            Assert.Equal(2, ordered.Count);
            Assert.Equal(new[] { 0 }, ordered[0].Members);
            Assert.Equal(new[] { 1 }, ordered[1].Members);
        }

        [Fact]
        public async Task A_batch_read_issues_one_request_per_coalesced_block()
        {
            using SimulatedModbusServer server = new();
            server.HoldingRegisters[10] = 7;
            server.HoldingRegisters[11] = 0x3FC0; // 1.5f, big-endian
            server.HoldingRegisters[13] = 0xBEEF;
            server.InputRegisters[10] = 42;
            server.Coils[3] = true;
            server.Coils[9] = true;
            server.DiscreteInputs[0] = true;

            await using ModbusTCPAsset asset = await ConnectAsync(server);
            AssetTag[] tags =
            [
                Register("short", 10, 1, type: "Short"),
                Register("float", 11, 2, type: "Float"),
                Register("ushort", 13, 1, type: "UnsignedShort"),
                Register("input", 10, 1, type: "Short", entity: "InputRegister"),
                Bit("coil3", 3, 1),
                Bit("coil4", 4, 1),
                Bit("coil9", 9, 1),
                Bit("di0", 0, 1, entity: "DiscreteInput"),
            ];

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

            Assert.Equal<object>([(short)7, 1.5f, (ushort)0xBEEF, (short)42, true, false, true, true], results.Select(r => r.Value));
            Assert.Equal(
                new[] { (1, 3, 2), (1, 9, 1), (2, 0, 1), (3, 10, 4), (4, 10, 1) },
                server.Requests.Select(r => ((int)r.Function, (int)r.Start, (int)r.Quantity)).OrderBy(r => r));

            server.Requests.Clear();
            for (int i = 0; i < tags.Length; i++)
            {
                Assert.Equal(results[i].Value, await asset.ReadAsync(tags[i]));
            }

            Assert.Equal(tags.Length, server.Requests.Count);
        }

        [Fact]
        public async Task A_rejected_coalesced_read_is_retried_tag_by_tag()
        {
            using SimulatedModbusServer server = new() { Reject = (function, start, quantity) => quantity > 1 };
            server.HoldingRegisters[20] = 1;
            server.HoldingRegisters[21] = 2;

            await using ModbusTCPAsset asset = await ConnectAsync(server);

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync([Register("a", 20, 1, type: "Short"), Register("b", 21, 1, type: "Short")]);

            Assert.Equal<object>([(short)1, (short)2], results.Select(r => r.Value));
            Assert.Equal(new[] { (3, 20, 2), (3, 20, 1), (3, 21, 1) }, server.Requests.Select(r => ((int)r.Function, (int)r.Start, (int)r.Quantity)));
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_batch_read_reports_tag_errors_per_tag()
        {
            using SimulatedModbusServer server = new();
            server.HoldingRegisters[0] = 5;

            await using ModbusTCPAsset asset = await ConnectAsync(server);

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(
            [
                Register("good", 0, 1, type: "Short"),
                Register("too short for an integer", 1, 1, type: "Integer"),
                Register("unknown entity", 0, 1, entity: "Bogus"),
            ]);

            Assert.Equal((short)5, results[0].Value);
            Assert.IsType<ArgumentException>(results[1].Error);
            Assert.IsType<ArgumentException>(results[2].Error);
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_batch_read_fails_as_a_whole_when_the_asset_is_not_connected()
        {
            await using ModbusTCPAsset tcp = new();
            await Assert.ThrowsAsync<InvalidOperationException>(() => tcp.ReadManyAsync([Register("a", 0, 1), Register("b", 1, 1)]));

            await using ModbusRTUAsset rtu = new();
            Assert.IsAssignableFrom<IBatchAsset>(rtu);
            await Assert.ThrowsAsync<InvalidOperationException>(() => rtu.ReadManyAsync([Register("a", 0, 1), Register("b", 1, 1)]));
        }

        [Fact]
        public async Task A_batch_read_fails_as_a_whole_when_the_connection_drops()
        {
            SimulatedModbusServer server = new();
            await using ModbusTCPAsset asset = await ConnectAsync(server);
            server.Dispose();

            await Assert.ThrowsAnyAsync<Exception>(() => asset.ReadManyAsync([Register("a", 0, 1), Register("b", 1, 1)]));
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task A_batch_write_merges_adjacent_registers_and_coils()
        {
            using SimulatedModbusServer server = new();
            await using ModbusTCPAsset asset = await ConnectAsync(server);
            AssetTag[] tags =
            [
                Register("short", 30, 1, type: "Short"),
                Register("float", 31, 2, type: "Float"),
                Bit("coil5", 5, 1),
                Bit("coil6", 6, 1),
            ];

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(tags, [(short)-2, 1.5f, true, true]);

            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(new[] { (15, 5, 2), (16, 30, 3) }, server.Requests.Select(r => ((int)r.Function, (int)r.Start, (int)r.Quantity)).OrderBy(r => r));
            Assert.Equal(new ushort[] { 0xFFFE, 0x3FC0, 0x0000 }, server.HoldingRegisters[30..33]);
            Assert.True(server.Coils[5] && server.Coils[6]);

            IReadOnlyList<AssetTagResult> readBack = await asset.ReadManyAsync(tags);
            Assert.Equal<object>([(short)-2, 1.5f, true, true], readBack.Select(r => r.Value));
        }

        [Fact]
        public async Task Overlapping_batch_writes_are_applied_in_order()
        {
            using SimulatedModbusServer server = new();
            await using ModbusTCPAsset asset = await ConnectAsync(server);

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(
                [Register("wide", 40, 2, type: "Integer"), Register("narrow", 41, 1, type: "Short")],
                [0x00010002, (short)9]);

            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(new[] { (16, 40, 2), (6, 41, 1) }, server.Requests.Select(r => ((int)r.Function, (int)r.Start, (int)r.Quantity)));
            Assert.Equal(new ushort[] { 0x0001, 0x0009 }, server.HoldingRegisters[40..42]);
        }

        [Fact]
        public async Task A_batch_write_reports_tag_errors_per_tag()
        {
            using SimulatedModbusServer server = new();
            await using ModbusTCPAsset asset = await ConnectAsync(server);

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(
                [Register("good", 50, 1, type: "Short"), Register("read-only", 0, 1, type: "Short", entity: "InputRegister"), Register("bad value", 51, 1, type: "Short")],
                [(short)3, (short)4, "not a number"]);

            Assert.True(results[0].IsSuccess);
            Assert.IsType<InvalidOperationException>(results[1].Error);
            Assert.IsType<FormatException>(results[2].Error);
            Assert.Equal(3, server.HoldingRegisters[50]);
            Assert.Single(server.Requests);
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_rejected_coalesced_write_is_retried_tag_by_tag()
        {
            using SimulatedModbusServer server = new() { Reject = (function, start, quantity) => function == 16 };
            await using ModbusTCPAsset asset = await ConnectAsync(server);

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(
                [Register("a", 60, 1, type: "Short"), Register("b", 61, 1, type: "Short")],
                [(short)1, (short)2]);

            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(new[] { (16, 60, 2), (6, 60, 1), (6, 61, 1) }, server.Requests.Select(r => ((int)r.Function, (int)r.Start, (int)r.Quantity)));
            Assert.Equal(new ushort[] { 1, 2 }, server.HoldingRegisters[60..62]);
        }

        private static async Task<ModbusTCPAsset> ConnectAsync(SimulatedModbusServer server)
        {
            ModbusTCPAsset asset = new();
            await asset.ConnectAsync(IPAddress.Loopback.ToString(), server.Port);
            return asset;
        }

        private static AssetTag Register(string name, int start, int quantity, string type = "UnsignedShort", byte unit = 1, string entity = "HoldingRegister") => new()
        {
            Name = name,
            UnitID = unit,
            Entity = entity,
            Type = type,
            IsBigEndian = true,
            Multiplier = 0, // keep the natural type instead of a scaled float
            Address = $"{start}?quantity={quantity}"
        };

        private static AssetTag Bit(string name, int start, int quantity, string entity = "Coil") => new()
        {
            Name = name,
            UnitID = 1,
            Entity = entity,
            Type = "Boolean",
            Address = $"{start}?quantity={quantity}"
        };

        private static void AssertBlock(ModbusReadBlock block, byte unit, ModbusTable table, int start, int quantity, params int[] members)
        {
            Assert.Equal(unit, block.UnitId);
            Assert.Equal(table, block.Table);
            Assert.Equal(start, block.Start);
            Assert.Equal(quantity, block.Quantity);
            Assert.Equal(members, block.Members.OrderBy(m => m));
        }
    }

    /// <summary>
    /// An in-process Modbus TCP server with real coil and register memory that logs every
    /// request and can reject requests with exception code 2 (illegal data address).
    /// </summary>
    internal sealed class SimulatedModbusServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serveTask;

        public SimulatedModbusServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serveTask = Task.Run(() => ServeAsync(_cts.Token));
        }

        public int Port { get; }

        public ushort[] HoldingRegisters { get; } = new ushort[1024];

        public ushort[] InputRegisters { get; } = new ushort[1024];

        public bool[] Coils { get; } = new bool[4096];

        public bool[] DiscreteInputs { get; } = new bool[4096];

        public ConcurrentQueue<(byte Function, ushort Start, ushort Quantity)> Requests { get; } = new();

        /// <summary>Returns true to answer a request (function, start, quantity) with an illegal data address exception.</summary>
        public Func<byte, ushort, ushort, bool> Reject { get; init; } = (function, start, quantity) => false;

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
                _serveTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // best-effort shutdown
            }

            _cts.Dispose();
        }

        private async Task ServeAsync(CancellationToken cancellationToken)
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                using NetworkStream stream = client.GetStream();
                using CancellationTokenRegistration closeOnCancel = cancellationToken.Register(client.Close);
                byte[] header = new byte[7];

                while (!cancellationToken.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
                    byte[] pdu = new byte[((header[4] << 8) | header[5]) - 1];
                    await stream.ReadExactlyAsync(pdu, cancellationToken).ConfigureAwait(false);

                    byte[] response = Handle(pdu);
                    byte[] frame = new byte[7 + response.Length];
                    Array.Copy(header, frame, 4);
                    frame[4] = (byte)((response.Length + 1) >> 8);
                    frame[5] = (byte)(response.Length + 1);
                    frame[6] = header[6];
                    response.CopyTo(frame, 7);
                    await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or EndOfStreamException)
            {
                // client disconnected or server shutting down
            }
        }

        private byte[] Handle(byte[] pdu)
        {
            byte function = pdu[0];
            ushort start = (ushort)((pdu[1] << 8) | pdu[2]);
            ushort quantity = function is 5 or 6 ? (ushort)1 : (ushort)((pdu[3] << 8) | pdu[4]);
            Requests.Enqueue((function, start, quantity));

            if (Reject(function, start, quantity))
            {
                return [(byte)(function | 0x80), 2];
            }

            switch (function)
            {
                case 1:
                case 2:
                {
                    bool[] bits = function == 1 ? Coils : DiscreteInputs;
                    byte[] data = new byte[(quantity + 7) / 8];
                    for (int i = 0; i < quantity; i++)
                    {
                        if (bits[start + i])
                        {
                            data[i / 8] |= (byte)(1 << (i % 8));
                        }
                    }

                    return [function, (byte)data.Length, .. data];
                }

                case 3:
                case 4:
                {
                    ushort[] registers = function == 3 ? HoldingRegisters : InputRegisters;
                    byte[] data = new byte[quantity * 2];
                    for (int i = 0; i < quantity; i++)
                    {
                        data[i * 2] = (byte)(registers[start + i] >> 8);
                        data[(i * 2) + 1] = (byte)registers[start + i];
                    }

                    return [function, (byte)data.Length, .. data];
                }

                case 5:
                    Coils[start] = pdu[3] == 0xFF;
                    return pdu;

                case 6:
                    HoldingRegisters[start] = (ushort)((pdu[3] << 8) | pdu[4]);
                    return pdu;

                case 15:
                    for (int i = 0; i < quantity; i++)
                    {
                        Coils[start + i] = (pdu[6 + (i / 8)] & (1 << (i % 8))) != 0;
                    }

                    return pdu[..5];

                case 16:
                    for (int i = 0; i < quantity; i++)
                    {
                        HoldingRegisters[start + i] = (ushort)((pdu[6 + (i * 2)] << 8) | pdu[7 + (i * 2)]);
                    }

                    return pdu[..5];

                default:
                    return [(byte)(function | 0x80), 1];
            }
        }
    }
}
