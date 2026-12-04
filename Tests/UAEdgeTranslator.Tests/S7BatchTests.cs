namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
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
    /// Batched reads and writes of the Siemens driver: tags travel in S7Comm
    /// multi-variable requests that fit the negotiated PDU.
    /// </summary>
    public class S7BatchTests
    {
        private const int AreaDb = 0x84;
        private const int AreaMerker = 0x83;
        private const int AreaCounter = 0x1C;

        private static readonly SiemensProtocolDriver Driver = new();

        private static AssetTag Tag(string address, S7DataType type)
        {
            ThingDescription td = new() { Name = "plc", Base = "s7://127.0.0.1/0,1/" };
            S7Form form = new() { Href = "./" + address.Replace("%", "%25", StringComparison.Ordinal), Op = [Op.Readproperty, Op.Writeproperty], Type = type };
            return Driver.CreateTag(td, JsonConvert.SerializeObject(form), "plc", 1, address, null, null);
        }

        private static SiemensAsset Connect(FakeS7Cpu cpu)
        {
            // Sharp7 pings the CPU with BeginConnect and gives up after its 2 s connect
            // timeout; that completion needs a thread-pool thread, which a busy test run
            // (many parallel fixtures) may not have at hand, so retry while the pool grows.
            SiemensAsset asset = new();
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            do
            {
                asset.Connect(new S7Endpoint("127.0.0.1", cpu.Port, 0, 1), new S7ConnectionTerms());
            }
            while (!asset.IsConnected && DateTime.UtcNow < deadline);

            Assert.True(asset.IsConnected);
            return asset;
        }

        [Fact]
        public async Task Reads_travel_in_one_multi_variable_request()
        {
            using FakeS7Cpu cpu = new();
            BinaryPrimitives.WriteInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(20), -1234);
            BinaryPrimitives.WriteSingleBigEndian(cpu.Memory(AreaDb, 1).AsSpan(24), 3.5f);
            cpu.Memory(AreaMerker, 0)[10] = 0b0000_1000;
            BinaryPrimitives.WriteUInt16BigEndian(cpu.Memory(AreaCounter, 0).AsSpan(10), 0x0042);

            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags =
                [
                    Tag("%DB1.DBW20:INT", S7DataType.INT),
                    Tag("%DB1.DBD24:REAL", S7DataType.REAL),
                    Tag("%M10.3:BOOL", S7DataType.BOOL),
                    Tag("%M10.2:BOOL", S7DataType.BOOL),
                    Tag("%C5:WORD", S7DataType.WORD)
                ];

                cpu.ClearRequests();
                IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

                Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));
                Assert.Equal(-1234, Convert.ToInt32(results[0].Value));
                Assert.Equal(3.5f, Convert.ToSingle(results[1].Value));
                Assert.Equal(true, results[2].Value);
                Assert.Equal(false, results[3].Value);
                Assert.Equal(0x42, Convert.ToInt32(results[4].Value));
                Assert.Equal(new[] { (FakeS7Cpu.ReadVar, 5) }, cpu.Requests);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_rejected_item_or_an_invalid_form_fails_only_its_tag()
        {
            using FakeS7Cpu cpu = new();
            cpu.RejectItem = (area, db, _) => area == AreaDb && db == 9;
            BinaryPrimitives.WriteInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(0), 7);
            BinaryPrimitives.WriteInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(2), 8);

            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag broken = new() { Name = "broken", Address = "not a form" };
                AssetTag[] tags = [Tag("%DB1.DBW0:INT", S7DataType.INT), Tag("%DB9.DBW0:INT", S7DataType.INT), broken, Tag("%DB1.DBW2:INT", S7DataType.INT)];

                IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

                Assert.Equal(7, Convert.ToInt32(results[0].Value));
                Assert.False(results[1].IsSuccess);
                Assert.IsType<IOException>(results[1].Error);
                Assert.False(results[2].IsSuccess);
                Assert.IsType<ArgumentException>(results[2].Error);
                Assert.Equal(8, Convert.ToInt32(results[3].Value));
                Assert.True(asset.IsConnected);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task Requests_are_split_to_fit_the_negotiated_pdu()
        {
            using FakeS7Cpu cpu = new() { PduSize = 240 };
            byte[] db = cpu.Memory(AreaDb, 3);
            for (int i = 0; i < 30; i++)
            {
                BinaryPrimitives.WriteInt16BigEndian(db.AsSpan(i * 4), (short)(i * 11));
            }

            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags = Enumerable.Range(0, 30).Select(i => Tag($"%DB3.DBW{i * 4}:INT", S7DataType.INT)).ToArray();

                cpu.ClearRequests();
                IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

                for (int i = 0; i < 30; i++)
                {
                    Assert.Equal(i * 11, Convert.ToInt32(results[i].Value));
                }

                // (240 - 19) / 12 = 18 items fit one request.
                Assert.Equal(new[] { (FakeS7Cpu.ReadVar, 18), (FakeS7Cpu.ReadVar, 12) }, cpu.Requests);
                Assert.All(cpu.PacketSizes, size => Assert.True(size <= 240, $"packet of {size} bytes"));
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task Writes_travel_in_one_multi_variable_request_and_bits_stay_isolated()
        {
            using FakeS7Cpu cpu = new();
            cpu.Memory(AreaMerker, 0)[4] = 0b1111_0000;

            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags =
                [
                    Tag("%DB1.DBW20:INT", S7DataType.INT),
                    Tag("%DB1.DBD24:REAL", S7DataType.REAL),
                    Tag("%M4.1:BOOL", S7DataType.BOOL),
                    Tag("%M4.7:BOOL", S7DataType.BOOL)
                ];

                cpu.ClearRequests();
                IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(tags, [(short)-42, 1.25f, true, false]);

                Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));
                Assert.Equal(-42, BinaryPrimitives.ReadInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(20)));
                Assert.Equal(1.25f, BinaryPrimitives.ReadSingleBigEndian(cpu.Memory(AreaDb, 1).AsSpan(24)));
                Assert.Equal(0b0111_0010, cpu.Memory(AreaMerker, 0)[4]);
                Assert.Equal(new[] { (FakeS7Cpu.WriteVar, 4) }, cpu.Requests);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_rejected_write_item_fails_only_its_tag()
        {
            using FakeS7Cpu cpu = new();
            cpu.RejectItem = (area, db, _) => area == AreaDb && db == 9;

            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags = [Tag("%DB1.DBW0:INT", S7DataType.INT), Tag("%DB9.DBW0:INT", S7DataType.INT)];

                IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(tags, [(short)5, (short)6]);

                Assert.True(results[0].IsSuccess);
                Assert.False(results[1].IsSuccess);
                Assert.Equal(5, BinaryPrimitives.ReadInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(0)));
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_cpu_without_multi_variable_support_is_served_item_by_item()
        {
            using FakeS7Cpu cpu = new() { RejectMultiVariable = true };
            BinaryPrimitives.WriteInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(0), 1);
            BinaryPrimitives.WriteInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(2), 2);

            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags = [Tag("%DB1.DBW0:INT", S7DataType.INT), Tag("%DB1.DBW2:INT", S7DataType.INT)];

                cpu.ClearRequests();
                IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync(tags);
                Assert.Equal(new[] { 1, 2 }, read.Select(r => Convert.ToInt32(r.Value)));

                IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync(tags, [(short)3, (short)4]);
                Assert.All(written, r => Assert.True(r.IsSuccess, r.Error?.Message));
                Assert.Equal(3, BinaryPrimitives.ReadInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(0)));
                Assert.Equal(4, BinaryPrimitives.ReadInt16BigEndian(cpu.Memory(AreaDb, 1).AsSpan(2)));

                // The refusal is remembered: the writes do not try a multi-variable request again.
                Assert.Equal(
                    new[] { (FakeS7Cpu.ReadVar, 2), (FakeS7Cpu.ReadVar, 1), (FakeS7Cpu.ReadVar, 1), (FakeS7Cpu.WriteVar, 1), (FakeS7Cpu.WriteVar, 1) },
                    cpu.Requests);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_lost_connection_fails_the_whole_batch()
        {
            using FakeS7Cpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            try
            {
                cpu.DropConnections();
                AssetTag[] tags = [Tag("%DB1.DBW0:INT", S7DataType.INT), Tag("%DB1.DBW2:INT", S7DataType.INT)];

                await Assert.ThrowsAsync<IOException>(() => asset.ReadManyAsync(tags));
                Assert.False(asset.IsConnected);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_disconnected_asset_throws()
        {
            SiemensAsset asset = new();
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadManyAsync([Tag("%DB1.DBW0:INT", S7DataType.INT)]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteManyAsync([Tag("%DB1.DBW0:INT", S7DataType.INT)], [(short)1]));
        }

        /// <summary>
        /// A minimal S7 CPU speaking ISO-on-TCP: connection confirm, PDU negotiation and
        /// Read Var / Write Var with any number of items, backed by memory per area and DB.
        /// </summary>
        private sealed class FakeS7Cpu : IDisposable
        {
            public const byte ReadVar = 0x04;
            public const byte WriteVar = 0x05;

            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly ConcurrentDictionary<(int Area, int Db), byte[]> _memory = new();
            private readonly ConcurrentBag<TcpClient> _clients = new();
            private readonly object _log = new();
            private readonly List<(byte Function, int Items)> _requests = new();
            private readonly List<int> _packetSizes = new();

            public FakeS7Cpu()
            {
                _listener.Start();
                StartThread(Accept);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public int PduSize { get; init; } = 480;

            public bool RejectMultiVariable { get; init; }

            public Func<int, int, int, bool> RejectItem { get; set; } = (_, _, _) => false;

            public IReadOnlyList<(byte Function, int Items)> Requests
            {
                get
                {
                    lock (_log)
                    {
                        return _requests.ToList();
                    }
                }
            }

            public IReadOnlyList<int> PacketSizes
            {
                get
                {
                    lock (_log)
                    {
                        return _packetSizes.ToList();
                    }
                }
            }

            public byte[] Memory(int area, int db) => _memory.GetOrAdd((area, db), _ => new byte[65536]);

            public void ClearRequests()
            {
                lock (_log)
                {
                    _requests.Clear();
                    _packetSizes.Clear();
                }
            }

            public void DropConnections()
            {
                _listener.Stop();
                while (_clients.TryTake(out TcpClient client))
                {
                    try
                    {
                        client.Client?.LingerState = new LingerOption(true, 0);
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                    {
                    }

                    client.Dispose();
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                DropConnections();
                _stop.Dispose();
            }

            // Dedicated threads with blocking I/O: Sharp7 waits synchronously with short
            // timeouts, so replies must not depend on the availability of thread-pool threads.
            private static void StartThread(ThreadStart work) => new Thread(work) { IsBackground = true, Name = "FakeS7Cpu" }.Start();

            private void Accept()
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        TcpClient client = _listener.AcceptTcpClient();
                        _clients.Add(client);
                        StartThread(() => Serve(client));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or SocketException)
                {
                }
            }

            private void Serve(TcpClient client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    byte[] header = new byte[4];
                    while (!_stop.IsCancellationRequested)
                    {
                        stream.ReadExactly(header);
                        int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
                        byte[] packet = new byte[length];
                        header.CopyTo(packet, 0);
                        stream.ReadExactly(packet.AsSpan(4, length - 4));

                        byte[] reply = Handle(packet);
                        stream.Write(reply);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or EndOfStreamException or SocketException)
                {
                }
            }

            private byte[] Handle(byte[] packet)
            {
                if (packet[5] == 0xE0)
                {
                    // COTP connection confirm with TPDU size and TSAPs.
                    return [0x03, 0x00, 0x00, 0x16, 0x11, 0xD0, 0x00, 0x01, 0x00, 0x01, 0x00, 0xC0, 0x01, 0x0A, 0xC1, 0x02, 0x01, 0x00, 0xC2, 0x02, 0x01, 0x01];
                }

                byte function = packet[17];
                if (function == 0xF0)
                {
                    int requested = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(23));
                    int pdu = Math.Min(requested, PduSize);
                    return [0x03, 0x00, 0x00, 0x1B, 0x02, 0xF0, 0x80, 0x32, 0x03, 0x00, 0x00, packet[11], packet[12], 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0xF0, 0x00, 0x00, 0x01, 0x00, 0x01, (byte)(pdu >> 8), (byte)pdu];
                }

                int count = packet[18];
                lock (_log)
                {
                    _requests.Add((function, count));
                    _packetSizes.Add(packet.Length);
                }

                if (RejectMultiVariable && count > 1)
                {
                    // "Function not available": an ack-data header with the error and nothing else.
                    return [0x03, 0x00, 0x00, 0x13, 0x02, 0xF0, 0x80, 0x32, 0x03, 0x00, 0x00, packet[11], packet[12], 0x00, 0x00, 0x00, 0x00, 0x81, 0x04];
                }

                List<byte> data = new();
                int dataOffset = 19 + (12 * count);
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> item = packet.AsSpan(19 + (12 * i), 12);
                    int wordLength = item[3];
                    int amount = BinaryPrimitives.ReadUInt16BigEndian(item[4..]);
                    int db = BinaryPrimitives.ReadUInt16BigEndian(item[6..]);
                    int area = item[8];
                    int address = (item[9] << 16) | (item[10] << 8) | item[11];
                    if (area != AreaDb)
                    {
                        db = 0;
                    }

                    if (function == ReadVar)
                    {
                        Read(data, area, db, wordLength, amount, address);
                    }
                    else
                    {
                        int size = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(dataOffset + 2));
                        int bytes = packet[dataOffset + 1] == 0x04 ? size >> 3 : size;
                        byte[] value = packet.AsSpan(dataOffset + 4, bytes).ToArray();
                        dataOffset += 4 + bytes + (bytes & 1);
                        data.Add(Write(area, db, wordLength, address, value));
                    }
                }

                return AckData(packet, function, count, data);
            }

            private void Read(List<byte> data, int area, int db, int wordLength, int amount, int address)
            {
                if (RejectItem(area, db, address))
                {
                    data.AddRange([0x0A, 0x00, 0x00, 0x00]);
                    return;
                }

                byte[] memory = Memory(area, db);
                byte[] value;
                byte transport;
                int length;
                switch (wordLength)
                {
                    case 0x01:
                        value = [(byte)((memory[address >> 3] >> (address & 7)) & 1)];
                        transport = 0x03;
                        length = 1;
                        break;
                    case 0x1C:
                    case 0x1D:
                        value = memory.AsSpan(address * 2, amount * 2).ToArray();
                        transport = 0x09;
                        length = value.Length;
                        break;
                    default:
                        value = memory.AsSpan(address >> 3, amount).ToArray();
                        transport = 0x04;
                        length = value.Length * 8;
                        break;
                }

                data.AddRange([0xFF, transport, (byte)(length >> 8), (byte)length]);
                data.AddRange(value);
                if ((value.Length & 1) != 0)
                {
                    data.Add(0x00);
                }
            }

            private byte Write(int area, int db, int wordLength, int address, byte[] value)
            {
                if (RejectItem(area, db, address))
                {
                    return 0x0A;
                }

                byte[] memory = Memory(area, db);
                switch (wordLength)
                {
                    case 0x01:
                        int bit = 1 << (address & 7);
                        memory[address >> 3] = (byte)((value[0] & 1) != 0 ? memory[address >> 3] | bit : memory[address >> 3] & ~bit);
                        break;
                    case 0x1C:
                    case 0x1D:
                        value.CopyTo(memory, address * 2);
                        break;
                    default:
                        value.CopyTo(memory, address >> 3);
                        break;
                }

                return 0xFF;
            }

            private static byte[] AckData(byte[] request, byte function, int count, List<byte> data)
            {
                List<byte> reply = [0x03, 0x00, 0x00, 0x00, 0x02, 0xF0, 0x80, 0x32, 0x03, 0x00, 0x00, request[11], request[12], 0x00, 0x02, (byte)(data.Count >> 8), (byte)data.Count, 0x00, 0x00, function, (byte)count];
                reply.AddRange(data);
                reply[2] = (byte)(reply.Count >> 8);
                reply[3] = (byte)reply.Count;
                return reply.ToArray();
            }
        }
    }
}
