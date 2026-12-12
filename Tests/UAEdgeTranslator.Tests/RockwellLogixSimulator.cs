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
    using System.Threading.Tasks;

    /// <summary>
    /// A small Logix controller on a loopback port that speaks the EtherNet/IP
    /// encapsulation and the CIP services libplctag uses: RegisterSession, Forward Open
    /// and Forward Close, connected Read/Write Tag (fragmented too), Read-Modify-Write,
    /// Multiple Service Packet, the symbol object tag list and the template object.
    /// </summary>
    internal sealed class RockwellLogixSimulator : IDisposable
    {
        /// <summary>Largest read reply payload, so bigger tags travel in fragments.</summary>
        private const int MaxFragment = 240;

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, SimulatedTag> _tags = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, List<ListEntry>> _listings = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<int, byte[]> _templates = new();
        private readonly ConcurrentDictionary<int, (uint Size, ushort Members, ushort Handle)> _templateAttributes = new();
        private readonly ConcurrentBag<TcpClient> _clients = new();
        private readonly object _listingSync = new();
        private int _nextSession = 0x100;
        private int _nextConnection = 0x2000;
        private uint _nextInstance = 1;
        private int _disposed;

        public RockwellLogixSimulator()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _listings[string.Empty] = new List<ListEntry>();
            _ = AcceptAsync();
        }

        public int Port { get; }

        /// <summary>The Thing Description base of the controller: slot 0 behind the backplane.</summary>
        public string BaseUri => $"eip://127.0.0.1:{Port}/1,0/";

        /// <summary>The CIP services received, in order (embedded services of a packet too).</summary>
        public ConcurrentQueue<byte> Services { get; } = new();

        /// <summary>The number of Multiple Service Packets received.</summary>
        public int PackedRequests => Services.Count(s => s == 0x0A);

        /// <summary>A reply status for every request to the tag list of a scope.</summary>
        public ConcurrentDictionary<string, byte> ListingErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Adds an atomic tag, listed in its scope with its symbol type.</summary>
        public SimulatedTag AddAtomic(string name, byte typeCode, byte[] data, params uint[] dimensions)
        {
            ushort symbolType = (ushort)(typeCode | (dimensions.Length << 13));
            return Add(name, [typeCode, 0x00], data, symbolType, ElementSizeOf(typeCode), dimensions);
        }

        /// <summary>Adds an unlisted Logix STRING tag: a DINT length and 82 characters, 88 bytes in all.</summary>
        public SimulatedTag AddString(string name, string value)
        {
            byte[] data = new byte[88];
            byte[] text = Encoding.ASCII.GetBytes(value);
            BinaryPrimitives.WriteInt32LittleEndian(data, text.Length);
            text.CopyTo(data, 4);
            return Add(name, [0xA0, 0x02, 0xCE, 0x0F], data, 0, 88, null);
        }

        /// <summary>Adds a tag of a UDT, listed with the structure bit and the template instance.</summary>
        public SimulatedTag AddStructure(string name, int templateId, byte[] data, params uint[] dimensions)
        {
            // A structure without a template is read and written, but cannot be browsed.
            (uint size, ushort handle) = _templateAttributes.TryGetValue(templateId, out var attributes)
                ? (attributes.Size, attributes.Handle)
                : ((uint)(data.Length / Math.Max(1, dimensions.Aggregate(1u, (a, d) => a * d))), (ushort)(0x5A00 | templateId));
            ushort symbolType = (ushort)(0x8000 | templateId | (dimensions.Length << 13));
            return Add(name, [0xA0, 0x02, (byte)handle, (byte)(handle >> 8)], data, symbolType, (ushort)size, dimensions);
        }

        /// <summary>Adds an entry to the tag list of a scope without any data behind it.</summary>
        public void AddListing(string scope, string name, ushort symbolType, ushort elementSize = 0, params uint[] dimensions)
        {
            lock (_listingSync)
            {
                _listings.GetOrAdd(scope, _ => new List<ListEntry>()).Add(new ListEntry(_nextInstance++, name, symbolType, elementSize, Dims(dimensions)));
            }
        }

        /// <summary>
        /// Adds a UDT template: its members (name, info word, type word, byte offset) as the
        /// template object returns them, then the type name and the member names.
        /// </summary>
        public void AddTemplate(int id, string typeName, uint instanceSize, params (string Name, ushort Info, ushort Type, uint Offset)[] members)
        {
            using MemoryStream template = new();
            foreach ((string _, ushort info, ushort type, uint offset) in members)
            {
                template.Write(U16(info));
                template.Write(U16(type));
                template.Write(U32(offset));
            }

            template.Write(Encoding.ASCII.GetBytes(typeName + ";n00000000\0"));
            foreach ((string name, ushort _, ushort _, uint _) in members)
            {
                template.Write(Encoding.ASCII.GetBytes(name + "\0"));
            }

            _templates[id] = template.ToArray();
            _templateAttributes[id] = (instanceSize, (ushort)members.Length, (ushort)(0x5A00 | id));
        }

        public bool TryGetTag(string name, out SimulatedTag tag) => _tags.TryGetValue(name, out tag);

        public byte[] DataOf(string name)
        {
            SimulatedTag tag = _tags[name];
            lock (tag)
            {
                return (byte[])tag.Data.Clone();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _stop.Cancel();
            _listener.Stop();
            foreach (TcpClient client in _clients)
            {
                client.Dispose();
            }

            _stop.Dispose();
        }

        private SimulatedTag Add(string name, byte[] typeInfo, byte[] data, ushort symbolType, ushort elementSize, uint[] dimensions)
        {
            SimulatedTag tag = new(name, typeInfo, data);
            _tags[name] = tag;

            string scope = string.Empty;
            string listed = name;
            if (name.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) && name.IndexOf('.') > 0)
            {
                scope = name[..name.IndexOf('.')];
                listed = name[(name.IndexOf('.') + 1)..];
            }

            if (dimensions != null && !listed.Contains('[') && !listed.Contains('.'))
            {
                AddListing(scope, listed, symbolType, elementSize, dimensions);
            }

            return tag;
        }

        private static uint[] Dims(uint[] dimensions)
        {
            uint[] dims = new uint[3];
            Array.Copy(dimensions, dims, Math.Min(3, dimensions.Length));
            return dims;
        }

        private static ushort ElementSizeOf(byte typeCode) => typeCode switch
        {
            0xC1 or 0xC2 or 0xC6 or 0xD1 => 1,
            0xC3 or 0xC7 or 0xD2 => 2,
            0xC5 or 0xC9 or 0xCB or 0xD4 => 8,
            _ => 4
        };

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                client.NoDelay = true;
                _clients.Add(client);
                _ = ServeAsync(client);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            Connection connection = new();
            try
            {
                NetworkStream stream = client.GetStream();
                byte[] header = new byte[24];
                while (!_stop.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(header, _stop.Token).ConfigureAwait(false);
                    ushort command = BinaryPrimitives.ReadUInt16LittleEndian(header);
                    byte[] body = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2))];
                    await stream.ReadExactlyAsync(body, _stop.Token).ConfigureAwait(false);

                    byte[] reply;
                    switch (command)
                    {
                        case 0x65:
                            connection.Session = (uint)Interlocked.Increment(ref _nextSession);
                            reply = body;
                            break;
                        case 0x6F:
                            reply = SendRRData(connection, body);
                            break;
                        case 0x70:
                            reply = SendUnitData(connection, body);
                            break;
                        default:
                            // UnRegisterSession and anything unknown end the session.
                            return;
                    }

                    byte[] packet = new byte[24 + reply.Length];
                    BinaryPrimitives.WriteUInt16LittleEndian(packet, command);
                    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)reply.Length);
                    BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), connection.Session);
                    header.AsSpan(12, 8).CopyTo(packet.AsSpan(12));
                    reply.CopyTo(packet, 24);
                    await stream.WriteAsync(packet, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException or EndOfStreamException)
            {
                // The client or the simulator closed the connection.
            }
            finally
            {
                client.Dispose();
            }
        }

        private byte[] SendRRData(Connection connection, byte[] body)
        {
            ushort length = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(14));
            ReadOnlySpan<byte> cip = body.AsSpan(16, length);
            byte service = cip[0];
            Services.Enqueue(service);

            byte[] reply;
            if (service is 0x5B or 0x54)
            {
                // Forward Open: our O->T connection, the client's T->O connection and its serials echoed.
                connection.OriginatorConnection = BinaryPrimitives.ReadUInt32LittleEndian(cip[12..]);
                reply = Concat(
                    [(byte)(service | 0x80), 0, 0, 0],
                    U32((uint)Interlocked.Increment(ref _nextConnection)),
                    cip.Slice(12, 4).ToArray(),
                    cip.Slice(16, 8).ToArray(),
                    U32(100000),
                    U32(100000),
                    [0, 0]);
            }
            else if (service == 0x4E)
            {
                // Forward Close: the connection serial, vendor and originator serial echoed.
                reply = Concat([0xCE, 0, 0, 0], cip.Slice(8, 8).ToArray(), [0, 0]);
            }
            else
            {
                reply = Error(service, 0x08);
            }

            return Concat(new byte[8] { 0, 0, 0, 0, 0, 0, 2, 0 }, [0, 0, 0, 0, 0xB2, 0], U16((ushort)reply.Length), reply);
        }

        private byte[] SendUnitData(Connection connection, byte[] body)
        {
            ushort length = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(18));
            byte[] sequence = body.AsSpan(20, 2).ToArray();
            byte[] reply = Process(body.AsSpan(22, length - 2));
            return Concat(
                new byte[8] { 0, 0, 0, 0, 0, 0, 2, 0 },
                [0xA1, 0, 4, 0],
                U32(connection.OriginatorConnection),
                [0xB1, 0],
                U16((ushort)(reply.Length + 2)),
                sequence,
                reply);
        }

        private byte[] Process(ReadOnlySpan<byte> cip)
        {
            byte service = cip[0];
            int pathLength = cip[1] * 2;
            CipPath path = CipPath.Parse(cip.Slice(2, pathLength));
            ReadOnlySpan<byte> data = cip[(2 + pathLength)..];
            Services.Enqueue(service);

            return service switch
            {
                0x0A when path.Class == 0x02 => MultipleServices(data),
                0x55 when path.Class == 0x6B => ListTags(path),
                0x03 when path.Class == 0x6C => TemplateAttributes(path.Instance),
                0x4C when path.Class == 0x6C => TemplateRead(path.Instance, data),
                0x4C or 0x52 when path.Class < 0 => ReadTag(service, path.Symbol, data),
                0x4D or 0x53 when path.Class < 0 => WriteTag(service, path.Symbol, data),
                0x4E when path.Class < 0 => ReadModifyWrite(path.Symbol, data),
                _ => Error(service, 0x08)
            };
        }

        private byte[] MultipleServices(ReadOnlySpan<byte> data)
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(data);
            List<byte[]> replies = new();
            for (int i = 0; i < count; i++)
            {
                int start = BinaryPrimitives.ReadUInt16LittleEndian(data[(2 + (2 * i))..]);
                int end = i + 1 < count ? BinaryPrimitives.ReadUInt16LittleEndian(data[(2 + (2 * (i + 1)))..]) : data.Length;
                replies.Add(Process(data[start..end]));
            }

            using MemoryStream reply = new();
            reply.Write([0x8A, 0, (byte)(replies.Any(r => r[2] != 0 && r[2] != 0x06) ? 0x1E : 0), 0]);
            reply.Write(U16((ushort)count));
            int offset = 2 + (2 * count);
            foreach (byte[] embedded in replies)
            {
                reply.Write(U16((ushort)offset));
                offset += embedded.Length;
            }

            foreach (byte[] embedded in replies)
            {
                reply.Write(embedded);
            }

            return reply.ToArray();
        }

        private byte[] ListTags(CipPath path)
        {
            if (ListingErrors.TryGetValue(path.Symbol, out byte status))
            {
                return Error(0x55, status);
            }

            List<ListEntry> entries;
            lock (_listingSync)
            {
                if (!_listings.TryGetValue(path.Symbol, out List<ListEntry> scope))
                {
                    return Error(0x55, 0x05);
                }

                entries = scope.Where(e => e.Id >= path.Instance).OrderBy(e => e.Id).ToList();
            }

            using MemoryStream reply = new();
            reply.Write([0xD5, 0, 0, 0]);
            foreach (ListEntry entry in entries)
            {
                byte[] name = Encoding.ASCII.GetBytes(entry.Name);
                reply.Write(U32(entry.Id));
                reply.Write(U16(entry.SymbolType));
                reply.Write(U16(entry.ElementSize));
                foreach (uint dimension in entry.Dimensions)
                {
                    reply.Write(U32(dimension));
                }

                reply.Write(U16((ushort)name.Length));
                reply.Write(name);
            }

            return reply.ToArray();
        }

        private byte[] TemplateAttributes(int id)
        {
            if (!_templates.TryGetValue(id, out byte[] template))
            {
                return Error(0x03, 0x05);
            }

            (uint size, ushort members, ushort handle) = _templateAttributes[id];
            uint definitionWords = (uint)((template.Length + 23 + 3) / 4);
            return Concat(
                [0x83, 0, 0, 0],
                U16(4),
                U16(4), U16(0), U32(definitionWords),
                U16(5), U16(0), U32(size),
                U16(2), U16(0), U16(members),
                U16(1), U16(0), U16(handle));
        }

        private byte[] TemplateRead(int id, ReadOnlySpan<byte> data)
        {
            if (!_templates.TryGetValue(id, out byte[] template))
            {
                return Error(0x4C, 0x05);
            }

            int offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
            byte[] chunk = new byte[length];
            if (offset < template.Length)
            {
                Array.Copy(template, offset, chunk, 0, Math.Min(length, template.Length - offset));
            }

            return Concat([0xCC, 0, 0, 0], chunk);
        }

        private byte[] ReadTag(byte service, string name, ReadOnlySpan<byte> data)
        {
            if (!_tags.TryGetValue(name, out SimulatedTag tag))
            {
                return Error(service, 0x04);
            }

            if (tag.Status is byte status)
            {
                return Error(service, status);
            }

            int offset = service == 0x52 ? (int)BinaryPrimitives.ReadUInt32LittleEndian(data[2..]) : 0;
            lock (tag)
            {
                int remaining = Math.Max(0, tag.Data.Length - offset);
                int chunk = service == 0x52 ? Math.Min(remaining, MaxFragment) : remaining;
                byte fragment = chunk < remaining ? (byte)0x06 : (byte)0;
                tag.Reads++;
                return Concat([(byte)(service | 0x80), 0, fragment, 0], tag.TypeInfo, tag.Data.AsSpan(offset, chunk).ToArray());
            }
        }

        private byte[] WriteTag(byte service, string name, ReadOnlySpan<byte> data)
        {
            if (!_tags.TryGetValue(name, out SimulatedTag tag))
            {
                return Error(service, 0x04);
            }

            if (tag.Status is byte status)
            {
                return Error(service, status);
            }

            int position = (data[0] == 0xA0 ? 2 + data[1] : 2) + 2;
            int offset = 0;
            if (service == 0x53)
            {
                offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
                position += 4;
            }

            ReadOnlySpan<byte> payload = data[position..];
            lock (tag)
            {
                if (offset + payload.Length > tag.Data.Length)
                {
                    byte[] grown = new byte[offset + payload.Length];
                    tag.Data.CopyTo(grown, 0);
                    tag.Data = grown;
                }

                payload.CopyTo(tag.Data.AsSpan(offset));
                tag.Writes++;
            }

            return [(byte)(service | 0x80), 0, 0, 0];
        }

        private byte[] ReadModifyWrite(string name, ReadOnlySpan<byte> data)
        {
            if (!_tags.TryGetValue(name, out SimulatedTag tag))
            {
                return Error(0x4E, 0x04);
            }

            int size = BinaryPrimitives.ReadUInt16LittleEndian(data);
            lock (tag)
            {
                for (int i = 0; i < size && i < tag.Data.Length; i++)
                {
                    tag.Data[i] = (byte)((tag.Data[i] | data[2 + i]) & data[2 + size + i]);
                }

                tag.Writes++;
            }

            return [0xCE, 0, 0, 0];
        }

        private static byte[] Error(byte service, byte status) => [(byte)(service | 0x80), 0, status, 0];

        private static byte[] U16(ushort value)
        {
            byte[] bytes = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
            return bytes;
        }

        private static byte[] U32(uint value)
        {
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            return bytes;
        }

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        /// <summary>A tag of the simulated controller.</summary>
        internal sealed class SimulatedTag
        {
            public SimulatedTag(string name, byte[] typeInfo, byte[] data)
            {
                Name = name;
                TypeInfo = typeInfo;
                Data = data;
            }

            public string Name { get; }

            public byte[] TypeInfo { get; }

            public byte[] Data { get; set; }

            /// <summary>A CIP general status returned for every read and write of the tag.</summary>
            public byte? Status { get; set; }

            public int Reads { get; set; }

            public int Writes { get; set; }
        }

        private sealed record ListEntry(uint Id, string Name, ushort SymbolType, ushort ElementSize, uint[] Dimensions);

        private sealed class Connection
        {
            public uint Session { get; set; }

            public uint OriginatorConnection { get; set; }
        }

        /// <summary>A decoded EPATH: the symbolic tag name with its elements, or a class and instance.</summary>
        private sealed class CipPath
        {
            public string Symbol { get; private set; } = string.Empty;

            public int Class { get; private set; } = -1;

            public int Instance { get; private set; }

            public static CipPath Parse(ReadOnlySpan<byte> path)
            {
                CipPath result = new();
                StringBuilder symbol = new();
                bool lastWasElement = false;
                int i = 0;
                while (i < path.Length)
                {
                    byte segment = path[i];
                    uint element;
                    switch (segment)
                    {
                        case 0x91:
                            int length = path[i + 1];
                            if (symbol.Length > 0)
                            {
                                symbol.Append('.');
                            }

                            symbol.Append(Encoding.ASCII.GetString(path.Slice(i + 2, length)));
                            i += 2 + length + (length % 2);
                            lastWasElement = false;
                            continue;
                        case 0x28: element = path[i + 1]; i += 2; break;
                        case 0x29: element = BinaryPrimitives.ReadUInt16LittleEndian(path[(i + 2)..]); i += 4; break;
                        case 0x2A: element = BinaryPrimitives.ReadUInt32LittleEndian(path[(i + 2)..]); i += 6; break;
                        case 0x20: result.Class = path[i + 1]; i += 2; continue;
                        case 0x21: result.Class = BinaryPrimitives.ReadUInt16LittleEndian(path[(i + 2)..]); i += 4; continue;
                        case 0x24: result.Instance = path[i + 1]; i += 2; continue;
                        case 0x25: result.Instance = BinaryPrimitives.ReadUInt16LittleEndian(path[(i + 2)..]); i += 4; continue;
                        default: i = path.Length; continue;
                    }

                    if (lastWasElement)
                    {
                        symbol.Length--;
                        symbol.Append(',').Append(element).Append(']');
                    }
                    else
                    {
                        symbol.Append('[').Append(element).Append(']');
                    }

                    lastWasElement = true;
                }

                result.Symbol = symbol.ToString();
                return result;
            }
        }
    }
}
