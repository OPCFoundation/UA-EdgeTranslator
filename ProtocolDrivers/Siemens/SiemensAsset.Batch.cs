namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using Sharp7;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Batched access (<see cref="IBatchAsset"/>): the tags are read and written with
    /// S7Comm multi-variable requests (Read Var / Write Var with up to 20 items), packed
    /// so that both the request and the response fit the negotiated PDU.
    /// </summary>
    public partial class SiemensAsset
    {
        // TPKT (4) + COTP (3) + S7 job header (10) + function and item count (2).
        private const int MultiVarRequestHeader = 19;

        // TPKT (4) + COTP (3) + S7 ack-data header (12) + function and item count (2).
        private const int MultiVarResponseHeader = 21;

        // The S7Comm request item: var spec, length, syntax id, transport size, amount, DB, area, address.
        private const int MultiVarItemSize = 12;

        // A data item: return code (or reserved), transport size and length.
        private const int DataItemHeader = 4;

        // Sharp7 never requests a PDU smaller than this.
        private const int MinimumPdu = 240;

        private readonly object _s7Lock = new();

        // Set when the CPU refused a multi-variable request that it then served item by item.
        private bool _multiVariableRefused;

        private sealed class BatchItem
        {
            public int Index;
            public S7Form Form;
            public S7Address Address;
            public byte[] Buffer;
        }

        /// <summary>
        /// Reads the tags with multi-variable requests. An item the CPU rejects fails only
        /// its own tag; a transport error fails the whole batch so the host reconnects.
        /// </summary>
        public Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<BatchItem> items = Resolve(tags, null, results);

            lock (_s7Lock)
            {
                S7Client client = RequireClient();
                int pdu = Pdu(client);

                foreach (List<BatchItem> chunk in Chunk(items, pdu, write: false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ApplyTimeout(chunk);

                    if ((chunk.Count == 1) || _multiVariableRefused)
                    {
                        foreach (BatchItem item in chunk)
                        {
                            results[item.Index] = ReadSingle(client, item);
                        }

                        continue;
                    }

                    S7MultiVar request = new(client);
                    foreach (BatchItem item in chunk)
                    {
                        item.Buffer = new byte[Math.Max(WireSize(item.Address), DataSize(item.Address))];
                        request.Add(AreaCode(item.Address), (int)WordLength(item.Address), DbNumber(item.Address), Start(item.Address), Amount(item.Address), ref item.Buffer);
                    }

                    int err = request.Read();
                    if (err != 0)
                    {
                        ThrowIfTcpError(client, err, "read");

                        // The CPU refused the request as a whole: read the items one by one.
                        foreach (BatchItem item in chunk)
                        {
                            results[item.Index] = ReadSingle(client, item);
                        }

                        RememberRefusal(client, err, chunk, results);
                        continue;
                    }

                    for (int i = 0; i < chunk.Count; i++)
                    {
                        BatchItem item = chunk[i];
                        results[item.Index] = request.Results[i] == 0
                            ? DecodeResult(item, item.Buffer)
                            : AssetTagResult.Failure(new IOException($"S7 read of {item.Address} failed: {client.ErrorText(request.Results[i])}"));
                    }
                }
            }

            return Task.FromResult<IReadOnlyList<AssetTagResult>>(results);
        }

        /// <summary>
        /// Writes the tags with multi-variable requests. A BOOL is written as a single bit.
        /// An item the CPU rejects fails only its own tag; a transport error fails the
        /// whole batch.
        /// </summary>
        public Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ArgumentNullException.ThrowIfNull(values);
            if (tags.Count != values.Count)
            {
                throw new ArgumentException("The number of values does not match the number of tags.", nameof(values));
            }

            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<BatchItem> items = Resolve(tags, values, results);

            lock (_s7Lock)
            {
                S7Client client = RequireClient();
                int pdu = Pdu(client);

                foreach (List<BatchItem> chunk in Chunk(items, pdu, write: true))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ApplyTimeout(chunk);

                    if ((chunk.Count == 1) || _multiVariableRefused)
                    {
                        foreach (BatchItem item in chunk)
                        {
                            results[item.Index] = WriteSingle(client, item);
                        }

                        continue;
                    }

                    S7MultiVar request = new(client);
                    foreach (BatchItem item in chunk)
                    {
                        request.Add(AreaCode(item.Address), (int)WordLength(item.Address), DbNumber(item.Address), Start(item.Address), Amount(item.Address), ref item.Buffer);
                    }

                    int err = request.Write();
                    if (err != 0)
                    {
                        ThrowIfTcpError(client, err, "write");

                        foreach (BatchItem item in chunk)
                        {
                            results[item.Index] = WriteSingle(client, item);
                        }

                        RememberRefusal(client, err, chunk, results);
                        continue;
                    }

                    for (int i = 0; i < chunk.Count; i++)
                    {
                        BatchItem item = chunk[i];
                        results[item.Index] = request.Results[i] == 0
                            ? AssetTagResult.Success()
                            : AssetTagResult.Failure(new IOException($"S7 write of {item.Address} failed: {client.ErrorText(request.Results[i])}"));
                    }
                }
            }

            return Task.FromResult<IReadOnlyList<AssetTagResult>>(results);
        }

        /// <summary>
        /// Resolves the forms of the tags (and encodes the values of a write); tags whose
        /// form or value is invalid get their failure in <paramref name="results"/>.
        /// </summary>
        private List<BatchItem> Resolve(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, AssetTagResult[] results)
        {
            List<BatchItem> items = new(tags.Count);
            for (int i = 0; i < tags.Count; i++)
            {
                try
                {
                    (S7Form form, S7Address address) = ResolveTag(tags[i]);
                    if (address == null)
                    {
                        throw new ArgumentException($"The S7 form of tag '{tags[i]?.Name}' is invalid.");
                    }

                    BatchItem item = new() { Index = i, Form = form, Address = address };
                    if (values != null)
                    {
                        item.Buffer = EncodeForWrite(form, address, values[i] ?? throw new ArgumentNullException(nameof(values), $"No value to write to tag '{tags[i].Name}'."));
                    }

                    items.Add(item);
                }
                catch (Exception ex)
                {
                    results[i] = AssetTagResult.Failure(ex);
                }
            }

            return items;
        }

        /// <summary>
        /// Packs the items into multi-variable requests of at most <see cref="S7Client.MaxVars"/>
        /// items whose request and response fit <paramref name="pdu"/>. An item that does not
        /// fit a request on its own becomes a chunk of one, which is transferred with
        /// ReadArea/WriteArea (Sharp7 splits those over several PDUs).
        /// </summary>
        private static IEnumerable<List<BatchItem>> Chunk(List<BatchItem> items, int pdu, bool write)
        {
            List<BatchItem> chunk = new();
            int requestSize = MultiVarRequestHeader;
            int responseSize = MultiVarResponseHeader;

            foreach (BatchItem item in items)
            {
                int data = DataItemHeader + Even(DataSize(item.Address));
                int request = MultiVarItemSize + (write ? data : 0);
                int response = write ? 1 : data;

                if ((MultiVarRequestHeader + request > pdu) || (MultiVarResponseHeader + response > pdu))
                {
                    yield return new List<BatchItem> { item };
                    continue;
                }

                if ((chunk.Count == S7Client.MaxVars) || (requestSize + request > pdu) || (responseSize + response > pdu))
                {
                    yield return chunk;
                    chunk = new();
                    requestSize = MultiVarRequestHeader;
                    responseSize = MultiVarResponseHeader;
                }

                chunk.Add(item);
                requestSize += request;
                responseSize += response;
            }

            if (chunk.Count > 0)
            {
                yield return chunk;
            }
        }

        // The bytes of an item on the wire: one for a bit, two per counter or timer, else the value's size.
        private static int DataSize(S7Address address) =>
            address.Type == S7DataType.BOOL ? 1 : IsCounterOrTimer(address) ? 2 * Amount(address) : WireSize(address);

        private static int Even(int size) => size + (size & 1);

        private AssetTagResult ReadSingle(S7Client client, BatchItem item)
        {
            byte[] buffer = new byte[Math.Max(WireSize(item.Address), DataSize(item.Address))];
            int err = client.ReadArea(AreaCode(item.Address), DbNumber(item.Address), Start(item.Address), Amount(item.Address), (int)WordLength(item.Address), buffer);
            if (err != 0)
            {
                ThrowIfTransportError(client, err, "read");
                return AssetTagResult.Failure(new IOException($"S7 read of {item.Address} failed: {client.ErrorText(err)}"));
            }

            return DecodeResult(item, buffer);
        }

        private AssetTagResult WriteSingle(S7Client client, BatchItem item)
        {
            int err = client.WriteArea(AreaCode(item.Address), DbNumber(item.Address), Start(item.Address), Amount(item.Address), (int)WordLength(item.Address), item.Buffer);
            if (err != 0)
            {
                ThrowIfTransportError(client, err, "write");
                return AssetTagResult.Failure(new IOException($"S7 write of {item.Address} failed: {client.ErrorText(err)}"));
            }

            return AssetTagResult.Success();
        }

        private static AssetTagResult DecodeResult(BatchItem item, byte[] buffer)
        {
            try
            {
                return AssetTagResult.Success(item.Form.ToApplicationValue(Decode(buffer, item.Address.Type.Value, item.Address)));
            }
            catch (Exception ex)
            {
                return AssetTagResult.Failure(ex);
            }
        }

        /// <summary>
        /// TCP and ISO-on-TCP errors (the low 20 bits of a Sharp7 error) mean the connection
        /// is broken: mark the asset disconnected and fail the whole batch.
        /// </summary>
        private void ThrowIfTransportError(S7Client client, int err, string operation)
        {
            if ((err & 0x000FFFFF) != 0)
            {
                IsConnected = false;
                throw new IOException($"S7 {operation} failed: {client.ErrorText(err)}");
            }
        }

        /// <summary>
        /// Only a TCP error (the low 16 bits) is fatal for a multi-variable request: a CPU
        /// that refuses the request answers with a short error PDU that Sharp7 reports as an
        /// invalid ISO PDU, so those requests are retried item by item instead.
        /// </summary>
        private void ThrowIfTcpError(S7Client client, int err, string operation)
        {
            if ((err & 0x0000FFFF) != 0)
            {
                IsConnected = false;
                throw new IOException($"S7 {operation} failed: {client.ErrorText(err)}");
            }
        }

        /// <summary>
        /// When the items of a refused multi-variable request succeed one by one, the CPU
        /// does not support those requests: transfer item by item until the next connect.
        /// </summary>
        private void RememberRefusal(S7Client client, int err, List<BatchItem> chunk, AssetTagResult[] results)
        {
            if (chunk.Exists(item => results[item.Index].IsSuccess))
            {
                _multiVariableRefused = true;
                Log.Logger.Warning("The S7 CPU {Endpoint} refused a multi-variable request ({Error}); tags are transferred one by one until it reconnects.", GetRemoteEndpoint(), client.ErrorText(err));
            }
        }

        private S7Client RequireClient()
        {
            if ((S7 == null) || !S7.Connected)
            {
                IsConnected = false;
                throw new InvalidOperationException($"The Siemens S7 asset {GetRemoteEndpoint()} is not connected.");
            }

            return S7;
        }

        private static int Pdu(S7Client client) => client.PduSizeNegotiated > 0 ? client.PduSizeNegotiated : MinimumPdu;

        // One timeout applies to a whole request: use the longest of the forms in it.
        private void ApplyTimeout(List<BatchItem> chunk)
        {
            S7Form longest = null;
            foreach (BatchItem item in chunk)
            {
                if ((item.Form?.Timeout ?? 0) > (longest?.Timeout ?? 0))
                {
                    longest = item.Form;
                }
            }

            ApplyTimeout(longest);
        }
    }
}
