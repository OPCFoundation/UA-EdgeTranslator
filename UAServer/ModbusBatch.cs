namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>The four Modbus data tables, numbered by their read function code.</summary>
    public enum ModbusTable : byte
    {
        Coil = 1,
        DiscreteInput = 2,
        HoldingRegister = 3,
        InputRegister = 4
    }

    /// <summary>One coalesced Modbus read request and the batch tags it serves.</summary>
    public sealed class ModbusReadBlock
    {
        internal ModbusReadBlock(byte unitId, ModbusTable table, ushort start, ushort quantity, IReadOnlyList<int> members)
        {
            UnitId = unitId;
            Table = table;
            Start = start;
            Quantity = quantity;
            Members = members;
        }

        public byte UnitId { get; }

        public ModbusTable Table { get; }

        public ushort Start { get; }

        /// <summary>Number of registers (or bits for coils and discrete inputs) to read.</summary>
        public ushort Quantity { get; }

        /// <summary>Indices into the batch of the tags this request serves.</summary>
        public IReadOnlyList<int> Members { get; }

        public bool IsBitTable => (Table == ModbusTable.Coil) || (Table == ModbusTable.DiscreteInput);
    }

    /// <summary>One coalesced Modbus write request and the batch tags it serves.</summary>
    public sealed class ModbusWriteBlock
    {
        internal ModbusWriteBlock(byte unitId, ushort start, ushort[] registers, bool[] coils, IReadOnlyList<int> members, IReadOnlyList<int> memberOffsets)
        {
            UnitId = unitId;
            Start = start;
            Registers = registers;
            Coils = coils;
            Members = members;
            MemberOffsets = memberOffsets;
        }

        public byte UnitId { get; }

        public ushort Start { get; }

        /// <summary>The holding registers to write, or null for a coil write.</summary>
        public ushort[] Registers { get; }

        /// <summary>The coils to write, or null for a holding register write.</summary>
        public bool[] Coils { get; }

        public bool IsCoil => Coils != null;

        /// <summary>Indices into the batch of the tags this request serves.</summary>
        public IReadOnlyList<int> Members { get; }

        // Offset of each member's first register (or coil) within the block, in address order.
        internal IReadOnlyList<int> MemberOffsets { get; }
    }

    /// <summary>
    /// Batched reads and writes for the Modbus drivers (<see cref="IBatchAsset"/>). Tags of
    /// the same unit and data table whose address ranges touch or overlap are coalesced
    /// into one request, up to the Modbus PDU limits. The drivers supply the transport.
    /// </summary>
    public static class ModbusBatch
    {
        /// <summary>Maximum registers per read (FC 3, 4), per the Modbus application protocol.</summary>
        public const int MaxReadRegisters = 125;

        /// <summary>Maximum bits per read (FC 1, 2).</summary>
        public const int MaxReadBits = 2000;

        /// <summary>Maximum registers per write (FC 16).</summary>
        public const int MaxWriteRegisters = 123;

        /// <summary>Maximum coils per write (FC 15).</summary>
        public const int MaxWriteCoils = 1968;

        /// <summary>
        /// Plans the coalesced read requests for <paramref name="tags"/>. Tags whose entity or
        /// address cannot be batched are returned in <paramref name="singles"/>, to be read
        /// with the driver's single-tag read so they fail (or succeed) exactly as before.
        /// </summary>
        public static IReadOnlyList<ModbusReadBlock> PlanReads(IReadOnlyList<AssetTag> tags, out IReadOnlyList<int> singles)
        {
            List<int> unbatched = new();
            List<(int Index, byte Unit, ModbusTable Table, int Start, int Quantity)> items = new();

            for (int i = 0; i < tags.Count; i++)
            {
                AssetTag tag = tags[i];
                if (TryGetReadTable(tag?.Entity, out ModbusTable table) && TryParseReadAddress(tag.Address, out int start, out int quantity)
                    && (quantity <= (IsBits(table) ? MaxReadBits : MaxReadRegisters)))
                {
                    items.Add((i, tag.UnitID, table, start, quantity));
                }
                else
                {
                    unbatched.Add(i);
                }
            }

            List<ModbusReadBlock> blocks = new();
            foreach (var group in items.GroupBy(item => (item.Unit, item.Table)))
            {
                int limit = IsBits(group.Key.Table) ? MaxReadBits : MaxReadRegisters;
                int blockStart = -1;
                int blockEnd = -1;
                List<int> members = null;

                foreach (var item in group.OrderBy(item => item.Start).ThenByDescending(item => item.Quantity))
                {
                    int end = item.Start + item.Quantity;
                    if ((members != null) && (item.Start <= blockEnd) && (Math.Max(blockEnd, end) - blockStart <= limit))
                    {
                        blockEnd = Math.Max(blockEnd, end);
                        members.Add(item.Index);
                        continue;
                    }

                    if (members != null)
                    {
                        blocks.Add(new ModbusReadBlock(group.Key.Unit, group.Key.Table, (ushort)blockStart, (ushort)(blockEnd - blockStart), members));
                    }

                    blockStart = item.Start;
                    blockEnd = end;
                    members = new List<int> { item.Index };
                }

                if (members != null)
                {
                    blocks.Add(new ModbusReadBlock(group.Key.Unit, group.Key.Table, (ushort)blockStart, (ushort)(blockEnd - blockStart), members));
                }
            }

            singles = unbatched;
            return blocks;
        }

        /// <summary>
        /// Reads <paramref name="tags"/> with as few requests as possible.
        /// </summary>
        /// <param name="tags">The tags to read.</param>
        /// <param name="readBlock">
        /// Reads one block and returns its wire bytes: big-endian registers, or LSB-first
        /// packed bits for coils and discrete inputs.
        /// </param>
        /// <param name="readSingle">The driver's single-tag read, used for tags that cannot be batched.</param>
        /// <param name="isFatal">
        /// True for errors that fail the whole batch (connection lost); the host then
        /// reconnects the asset.
        /// </param>
        /// <param name="retryIndividually">
        /// True for errors after which the tags of a coalesced block are read one by one,
        /// e.g. a Modbus exception caused by a register between two tags.
        /// </param>
        /// <param name="cancellationToken">Cancels the batch.</param>
        public static async Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(
            IReadOnlyList<AssetTag> tags,
            Func<ModbusReadBlock, CancellationToken, Task<byte[]>> readBlock,
            Func<AssetTag, CancellationToken, Task<object>> readSingle,
            Func<Exception, bool> isFatal,
            Func<Exception, bool> retryIndividually,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            AssetTagResult[] results = new AssetTagResult[tags.Count];

            IReadOnlyList<ModbusReadBlock> blocks = PlanReads(tags, out IReadOnlyList<int> singles);
            foreach (ModbusReadBlock block in blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();

                byte[] data;
                try
                {
                    data = await readBlock(block, cancellationToken).ConfigureAwait(false);
                    int expected = block.IsBitTable ? (block.Quantity + 7) / 8 : block.Quantity * 2;
                    if ((data == null) || (data.Length < expected))
                    {
                        throw new InvalidDataException($"Modbus read of {block.Quantity} item(s) at {block.Start} returned {data?.Length ?? 0} of {expected} byte(s).");
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !isFatal(ex))
                {
                    if ((block.Members.Count > 1) && retryIndividually(ex))
                    {
                        foreach (int index in block.Members)
                        {
                            results[index] = await ReadSingleAsync(tags[index], readSingle, isFatal, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        foreach (int index in block.Members)
                        {
                            results[index] = AssetTagResult.Failure(ex);
                        }
                    }

                    continue;
                }

                foreach (int index in block.Members)
                {
                    results[index] = Slice(tags[index], block, data);
                }
            }

            foreach (int index in singles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[index] = await ReadSingleAsync(tags[index], readSingle, isFatal, cancellationToken).ConfigureAwait(false);
            }

            return results;
        }

        /// <summary>
        /// Plans the coalesced write requests for <paramref name="tags"/>. Adjacent holding
        /// registers (or coils) of the same unit are merged; when two writes of a unit
        /// overlap, that unit's writes are not merged and keep their order. Tags that cannot
        /// be batched are returned in <paramref name="singles"/> and encoding errors in
        /// <paramref name="failures"/>.
        /// </summary>
        public static IReadOnlyList<ModbusWriteBlock> PlanWrites(
            IReadOnlyList<AssetTag> tags,
            IReadOnlyList<object> values,
            out IReadOnlyList<int> singles,
            out IReadOnlyDictionary<int, Exception> failures)
        {
            List<int> unbatched = new();
            Dictionary<int, Exception> errors = new();
            List<(int Index, byte Unit, bool IsCoil, int Start, ushort[] Registers, bool Coil)> items = new();

            for (int i = 0; i < tags.Count; i++)
            {
                AssetTag tag = tags[i];
                bool? isCoil = tag?.Entity switch
                {
                    "HoldingRegister" => false,
                    "Coil" => true,
                    _ => null
                };

                // Structures merge into the current registers and arrays span several coils,
                // so both are written with the driver's single-tag write.
                if ((isCoil == null) || ModbusStructureCodec.IsComposite(tag) || !TryParseStart(tag.Address, out int start))
                {
                    unbatched.Add(i);
                    continue;
                }

                try
                {
                    byte[] bytes = ModbusValueCodec.Encode(tag, values[i]) ?? Array.Empty<byte>();
                    if (isCoil.Value)
                    {
                        items.Add((i, tag.UnitID, true, start, null, (bytes.Length > 0) && (bytes[0] != 0)));
                        continue;
                    }

                    ushort[] registers = ToRegisters(bytes, ModbusValueCodec.EncodesWireOrder(tag));
                    if ((registers.Length == 0) || (registers.Length > MaxWriteRegisters) || (start + registers.Length > 0x10000))
                    {
                        unbatched.Add(i);
                        continue;
                    }

                    items.Add((i, tag.UnitID, false, start, registers, false));
                }
                catch (Exception ex)
                {
                    errors[i] = ex;
                }
            }

            List<ModbusWriteBlock> blocks = new();
            foreach (var group in items.GroupBy(item => (item.Unit, item.IsCoil)))
            {
                var ordered = group.OrderBy(item => item.Start).ToList();
                bool overlapping = false;
                for (int i = 1; i < ordered.Count; i++)
                {
                    if (ordered[i].Start < End(ordered[i - 1]))
                    {
                        overlapping = true;
                        break;
                    }
                }

                if (overlapping)
                {
                    foreach (var item in group.OrderBy(item => item.Index))
                    {
                        blocks.Add(ToWriteBlock(group.Key.Unit, group.Key.IsCoil, new[] { item }));
                    }

                    continue;
                }

                int limit = group.Key.IsCoil ? MaxWriteCoils : MaxWriteRegisters;
                var run = new List<(int Index, byte Unit, bool IsCoil, int Start, ushort[] Registers, bool Coil)>();
                foreach (var item in ordered)
                {
                    if ((run.Count > 0) && ((item.Start != End(run[^1])) || (End(item) - run[0].Start > limit)))
                    {
                        blocks.Add(ToWriteBlock(group.Key.Unit, group.Key.IsCoil, run));
                        run = new();
                    }

                    run.Add(item);
                }

                if (run.Count > 0)
                {
                    blocks.Add(ToWriteBlock(group.Key.Unit, group.Key.IsCoil, run));
                }
            }

            singles = unbatched;
            failures = errors;
            return blocks;

            static int End((int Index, byte Unit, bool IsCoil, int Start, ushort[] Registers, bool Coil) item) =>
                item.Start + (item.IsCoil ? 1 : item.Registers.Length);
        }

        /// <summary>
        /// Writes <paramref name="values"/> to <paramref name="tags"/> with as few requests as
        /// possible. The delegates have the same meaning as for <see cref="ReadManyAsync"/>;
        /// <paramref name="writeBlock"/> writes one coalesced block.
        /// </summary>
        public static async Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(
            IReadOnlyList<AssetTag> tags,
            IReadOnlyList<object> values,
            Func<ModbusWriteBlock, CancellationToken, Task> writeBlock,
            Func<AssetTag, object, CancellationToken, Task> writeSingle,
            Func<Exception, bool> isFatal,
            Func<Exception, bool> retryIndividually,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ArgumentNullException.ThrowIfNull(values);
            if (tags.Count != values.Count)
            {
                throw new ArgumentException("The number of values does not match the number of tags.", nameof(values));
            }

            AssetTagResult[] results = new AssetTagResult[tags.Count];

            IReadOnlyList<ModbusWriteBlock> blocks = PlanWrites(tags, values, out IReadOnlyList<int> singles, out IReadOnlyDictionary<int, Exception> failures);
            foreach (KeyValuePair<int, Exception> failure in failures)
            {
                results[failure.Key] = AssetTagResult.Failure(failure.Value);
            }

            foreach (ModbusWriteBlock block in blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    await writeBlock(block, cancellationToken).ConfigureAwait(false);
                    foreach (int index in block.Members)
                    {
                        results[index] = AssetTagResult.Success();
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !isFatal(ex))
                {
                    if ((block.Members.Count > 1) && retryIndividually(ex))
                    {
                        foreach (ModbusWriteBlock single in Split(block))
                        {
                            results[single.Members[0]] = await WriteBlockAsync(single, writeBlock, isFatal, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        foreach (int index in block.Members)
                        {
                            results[index] = AssetTagResult.Failure(ex);
                        }
                    }
                }
            }

            foreach (int index in singles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await writeSingle(tags[index], values[index], cancellationToken).ConfigureAwait(false);
                    results[index] = AssetTagResult.Success();
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !isFatal(ex))
                {
                    results[index] = AssetTagResult.Failure(ex);
                }
            }

            return results;
        }

        private static async Task<AssetTagResult> ReadSingleAsync(
            AssetTag tag,
            Func<AssetTag, CancellationToken, Task<object>> readSingle,
            Func<Exception, bool> isFatal,
            CancellationToken cancellationToken)
        {
            try
            {
                return AssetTagResult.Success(await readSingle(tag, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !isFatal(ex))
            {
                return AssetTagResult.Failure(ex);
            }
        }

        private static async Task<AssetTagResult> WriteBlockAsync(
            ModbusWriteBlock block,
            Func<ModbusWriteBlock, CancellationToken, Task> writeBlock,
            Func<Exception, bool> isFatal,
            CancellationToken cancellationToken)
        {
            try
            {
                await writeBlock(block, cancellationToken).ConfigureAwait(false);
                return AssetTagResult.Success();
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !isFatal(ex))
            {
                return AssetTagResult.Failure(ex);
            }
        }

        private static AssetTagResult Slice(AssetTag tag, ModbusReadBlock block, byte[] data)
        {
            try
            {
                TryParseReadAddress(tag.Address, out int start, out int quantity);
                int offset = start - block.Start;

                byte[] slice;
                if (block.IsBitTable)
                {
                    bool[] bits = new bool[quantity];
                    for (int i = 0; i < quantity; i++)
                    {
                        int bit = offset + i;
                        bits[i] = (data[bit / 8] & (1 << (bit % 8))) != 0;
                    }

                    slice = ModbusValueCodec.CoilsToWireBytes(bits);
                }
                else
                {
                    slice = new byte[quantity * 2];
                    Array.Copy(data, offset * 2, slice, 0, slice.Length);
                }

                return AssetTagResult.Success(ModbusValueCodec.Decode(tag, slice));
            }
            catch (Exception ex)
            {
                return AssetTagResult.Failure(ex);
            }
        }

        private static IEnumerable<ModbusWriteBlock> Split(ModbusWriteBlock block)
        {
            for (int i = 0; i < block.Members.Count; i++)
            {
                int offset = block.MemberOffsets[i];
                int length = ((i + 1 < block.Members.Count) ? block.MemberOffsets[i + 1] : (block.IsCoil ? block.Coils.Length : block.Registers.Length)) - offset;
                ushort start = (ushort)(block.Start + offset);
                int[] member = new[] { block.Members[i] };

                yield return block.IsCoil
                    ? new ModbusWriteBlock(block.UnitId, start, null, block.Coils.AsSpan(offset, length).ToArray(), member, new[] { 0 })
                    : new ModbusWriteBlock(block.UnitId, start, block.Registers.AsSpan(offset, length).ToArray(), null, member, new[] { 0 });
            }
        }

        private static ModbusWriteBlock ToWriteBlock(byte unit, bool isCoil, IReadOnlyList<(int Index, byte Unit, bool IsCoil, int Start, ushort[] Registers, bool Coil)> run)
        {
            int[] members = run.Select(item => item.Index).ToArray();
            int[] offsets = run.Select(item => item.Start - run[0].Start).ToArray();
            if (isCoil)
            {
                return new ModbusWriteBlock(unit, (ushort)run[0].Start, null, run.Select(item => item.Coil).ToArray(), members, offsets);
            }

            return new ModbusWriteBlock(unit, (ushort)run[0].Start, run.SelectMany(item => item.Registers).ToArray(), null, members, offsets);
        }

        private static ushort[] ToRegisters(byte[] bytes, bool wireOrder)
        {
            if ((bytes.Length % 2) != 0)
            {
                throw new ArgumentException("Register write values must be an even number of bytes.");
            }

            ushort[] registers = new ushort[bytes.Length / 2];
            for (int i = 0; i < registers.Length; i++)
            {
                int offset = i * 2;
                registers[i] = wireOrder
                    ? (ushort)((bytes[offset] << 8) | bytes[offset + 1])
                    : BitConverter.ToUInt16(bytes, offset);
            }

            return registers;
        }

        private static bool IsBits(ModbusTable table) => (table == ModbusTable.Coil) || (table == ModbusTable.DiscreteInput);

        private static bool TryGetReadTable(string entity, out ModbusTable table)
        {
            switch (entity)
            {
                case "HoldingRegister": table = ModbusTable.HoldingRegister; return true;
                case "InputRegister": table = ModbusTable.InputRegister; return true;
                case "Coil": table = ModbusTable.Coil; return true;
                case "DiscreteInput": table = ModbusTable.DiscreteInput; return true;
                default: table = default; return false;
            }
        }

        // Same address syntax as the drivers' single-tag read: "<start>?quantity=<n>".
        private static bool TryParseReadAddress(string address, out int start, out int quantity)
        {
            start = 0;
            quantity = 0;
            string[] parts = address?.Split(['?', '&', '=']);
            if ((parts == null) || (parts.Length != 3) || (parts[1] != "quantity")
                || !ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ushort parsedStart)
                || !ushort.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out ushort parsedQuantity)
                || (parsedQuantity == 0) || (parsedStart + parsedQuantity > 0x10000))
            {
                return false;
            }

            start = parsedStart;
            quantity = parsedQuantity;
            return true;
        }

        private static bool TryParseStart(string address, out int start)
        {
            start = 0;
            string text = address?.Split(['?', '&', '='])[0];
            if (!ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ushort parsed))
            {
                return false;
            }

            start = parsed;
            return true;
        }
    }
}
