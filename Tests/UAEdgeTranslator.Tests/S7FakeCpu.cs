namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;

    /// <summary>
    /// A minimal S7 CPU speaking ISO-on-TCP on a free loopback port: connection confirm
    /// (or refusal), PDU negotiation, Read Var / Write Var with any number of items backed
    /// by memory per area and DB, and the SZL read of the CPU order code.
    /// </summary>
    internal sealed class S7FakeCpu : IDisposable
    {
        public const byte ReadVar = 0x04;
        public const byte WriteVar = 0x05;

        public const int AreaPeripheral = 0x80;
        public const int AreaInputs = 0x81;
        public const int AreaOutputs = 0x82;
        public const int AreaMerker = 0x83;
        public const int AreaDb = 0x84;
        public const int AreaLocalData = 0x86;
        public const int AreaCounter = 0x1C;
        public const int AreaTimer = 0x1D;

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<(int Area, int Db), byte[]> _memory = new();
        private readonly ConcurrentBag<TcpClient> _clients = new();
        private readonly object _log = new();
        private readonly List<(byte Function, int Items)> _requests = new();

        public S7FakeCpu()
        {
            _listener.Start();
            StartThread(Accept);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int PduSize { get; init; } = 480;

        public bool RejectMultiVariable { get; init; }

        /// <summary>Answers the COTP connection request with a disconnect instead of a confirm.</summary>
        public bool RefuseConnection { get; init; }

        /// <summary>The order code the SZL 0x0011 read returns; null refuses the SZL read.</summary>
        public string OrderCode { get; init; }

        /// <summary>When set, the SZL 0x0011 read also returns the basic hardware and firmware records, this the firmware version.</summary>
        public byte[] FirmwareVersion { get; init; }

        /// <summary>Returns the order code with an SZL header claiming no data.</summary>
        public bool TruncatedOrderCode { get; init; }

        public Func<int, int, int, bool> RejectItem { get; set; } = (_, _, _) => false;

        public ushort LocalTsap { get; private set; }

        public ushort RemoteTsap { get; private set; }

        public int RequestedPdu { get; private set; }

        public int SzlRequests { get; private set; }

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

        public byte[] Memory(int area, int db = 0) => _memory.GetOrAdd((area, db), _ => new byte[65536]);

        public void ClearRequests()
        {
            lock (_log)
            {
                _requests.Clear();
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
        private static void StartThread(ThreadStart work) => new Thread(work) { IsBackground = true, Name = "S7FakeCpu" }.Start();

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
                LocalTsap = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(16));
                RemoteTsap = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(20));

                // COTP connection confirm (0xD0) with TPDU size and TSAPs, or a disconnect request (0x80).
                byte type = RefuseConnection ? (byte)0x80 : (byte)0xD0;
                return [0x03, 0x00, 0x00, 0x16, 0x11, type, 0x00, 0x01, 0x00, 0x01, 0x00, 0xC0, 0x01, 0x0A, 0xC1, 0x02, 0x01, 0x00, 0xC2, 0x02, 0x01, 0x01];
            }

            if (packet[8] == 0x07)
            {
                return UserData(packet);
            }

            byte function = packet[17];
            if (function == 0xF0)
            {
                int requested = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(23));
                RequestedPdu = requested;
                int pdu = Math.Min(requested, PduSize);
                return [0x03, 0x00, 0x00, 0x1B, 0x02, 0xF0, 0x80, 0x32, 0x03, 0x00, 0x00, packet[11], packet[12], 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0xF0, 0x00, 0x00, 0x01, 0x00, 0x01, (byte)(pdu >> 8), (byte)pdu];
            }

            int count = packet[18];
            lock (_log)
            {
                _requests.Add((function, count));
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

            List<byte> reply = [0x03, 0x00, 0x00, 0x00, 0x02, 0xF0, 0x80, 0x32, 0x03, 0x00, 0x00, packet[11], packet[12], 0x00, 0x02, (byte)(data.Count >> 8), (byte)data.Count, 0x00, 0x00, function, (byte)count];
            reply.AddRange(data);
            return Frame(reply);
        }

        // Userdata: the SZL read (function group 4, subfunction 1) of the order code, else an error.
        private byte[] UserData(byte[] packet)
        {
            bool szl = packet[22] == 0x44 && packet[23] == 0x01;
            if (szl)
            {
                SzlRequests++;
            }

            int id = szl ? BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(29)) : 0;
            bool answer = szl && id == 0x0011 && OrderCode != null;

            List<byte> reply = [0x03, 0x00, 0x00, 0x00, 0x02, 0xF0, 0x80, 0x32, 0x07, 0x00, 0x00, packet[11], packet[12], 0x00, 0x0C, 0x00, 0x00];

            // Parameters: head, length, method, type/group, subfunction, sequence, data unit, last unit, error.
            reply.AddRange([0x00, 0x01, 0x12, 0x08, 0x12, 0x84, packet[23], 0x01, 0x00, 0x00]);
            if (!answer)
            {
                reply.AddRange([0x81, 0x04, 0x0A, 0x00, 0x00, 0x00]);
            }
            else
            {
                // SZL 0x0011 records of 28 bytes: index, 20 characters of order code, module type and versions; a
                // real CPU adds the basic hardware (index 6) and basic firmware (index 7, 'V' major minor patch).
                List<byte> records = [.. Record(0x01, OrderCode, [0x00, 0x00, 0x00, 0x05])];
                if (FirmwareVersion != null)
                {
                    records.AddRange(Record(0x06, OrderCode, [0x00, 0x00, 0x00, 0x03]));
                    records.AddRange(Record(0x07, string.Empty, [0x00, 0x00, (byte)'V', FirmwareVersion[0], FirmwareVersion[1], FirmwareVersion[2]]));
                }

                int count = records.Count / 28;
                int length = 8 + records.Count;
                reply.AddRange([0x00, 0x00, 0xFF, 0x09, (byte)(length >> 8), (byte)length, 0x00, 0x11, 0x00, 0x00, 0x00, TruncatedOrderCode ? (byte)0 : (byte)28, 0x00, (byte)count]);
                reply.AddRange(records);
            }

            int dataLength = reply.Count - 29;
            reply[15] = (byte)(dataLength >> 8);
            reply[16] = (byte)dataLength;
            return Frame(reply);
        }

        private static byte[] Record(byte index, string orderCode, byte[] tail)
        {
            byte[] record = new byte[28];
            record[1] = index;
            Encoding.ASCII.GetBytes(orderCode.PadRight(20).Substring(0, 20)).CopyTo(record, 2);
            tail.CopyTo(record, record.Length - tail.Length);
            return record;
        }

        private static byte[] Frame(List<byte> reply)
        {
            reply[2] = (byte)(reply.Count >> 8);
            reply[3] = (byte)reply.Count;
            return reply.ToArray();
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
    }
}
