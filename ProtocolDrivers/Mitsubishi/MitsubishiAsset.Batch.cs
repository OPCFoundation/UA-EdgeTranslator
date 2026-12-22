namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Batched access (<see cref="IBatchAsset"/>): the tags are read with Multiple Block Batch Read, values of
    /// word types are written with Multiple Block Batch Write and <c>mcv:BOOL</c> values with Random Write in
    /// bit units, each request packed up to the limits of the command. Structures, which are written over the
    /// words the controller holds, and the contacts and coils of timers and counters, which the multiple block
    /// commands do not accept, use Batch Read and Batch Write.
    /// </summary>
    public partial class MitsubishiAsset
    {
        // the end code of a command or subcommand the controller does not support
        private const ushort CommandNotSupported = 0xC059;

        // contacts and coils of timers, retentive timers and counters
        private static readonly HashSet<string> s_singleDevices = new(StringComparer.Ordinal) { "TS", "TC", "STS", "STC", "CS", "CC" };

        // tags the controller rejected in a batch, which then use Batch Read and Batch Write until the next connect
        private readonly ConcurrentDictionary<string, bool> _singleTags = new(StringComparer.Ordinal);

        private volatile bool _blockReadRefused;

        private volatile bool _blockWriteRefused;

        private volatile bool _randomWriteRefused;

        private sealed class BatchItem
        {
            public int Index;
            public AssetTag Tag;
            public ParsedTag Parsed;
            public McBlock Block;
            public int BitOffset;
            public ushort[] Words;
            public McBitPoint[] Bits;
            public object Value;

            public int Points => Bits?.Length ?? Block.Points;
        }

        private sealed class Chunk
        {
            public readonly List<BatchItem> Items = new();
            public readonly List<McBlock> WordBlocks = new();
            public readonly List<McBlock> BitBlocks = new();
            public readonly Dictionary<McBlock, int> Shared = new();
            public int Points;
        }

        /// <summary>Whether the controller refused Multiple Block Batch Read since the last connect.</summary>
        public bool BlockReadRefused => _blockReadRefused;

        /// <summary>Whether the controller refused Multiple Block Batch Write since the last connect.</summary>
        public bool BlockWriteRefused => _blockWriteRefused;

        /// <summary>Whether the controller refused Random Write in bit units since the last connect.</summary>
        public bool RandomWriteRefused => _randomWriteRefused;

        /// <summary>
        /// Reads the tags with Multiple Block Batch Read. A tag the controller rejects fails on its own; a lost
        /// connection or a timeout fails the whole batch, so that the host reconnects.
        /// </summary>
        public async Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            McClient client = _client ?? throw new InvalidOperationException("Not connected to the MELSEC controller.");
            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<BatchItem> batched = new();
            List<int> singles = new();

            for (int i = 0; i < tags.Count; i++)
            {
                ParsedTag parsed;
                try
                {
                    parsed = ParseTag(tags[i]);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results[i] = AssetTagResult.Failure(ex);
                    continue;
                }

                McAddress address = parsed.Address;
                McBlock block = ReadBlock(address, out int bitOffset);
                if (_blockReadRefused || !Batchable(tags[i], address) || (block.Points > BlockPointLimit))
                {
                    singles.Add(i);
                    continue;
                }

                batched.Add(new BatchItem { Index = i, Tag = tags[i], Parsed = parsed, Block = block, BitOffset = bitOffset });
            }

            foreach (Chunk chunk in Pack(batched, write: false, BlockPointLimit))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ushort[] words;
                try
                {
                    words = await client.ReadBlocksAsync(chunk.WordBlocks, chunk.BitBlocks, Timer(chunk), Timeout(chunk), cancellationToken).ConfigureAwait(false);
                }
                catch (McProtocolException ex)
                {
                    Log.Logger.Warning($"The MELSEC controller rejected a Multiple Block Batch Read of {chunk.Items.Count} tags with end code 0x{ex.EndCode:X4}; reading them one by one.");
                    foreach (BatchItem item in chunk.Items)
                    {
                        results[item.Index] = await ReadSingleAsync(item.Tag, cancellationToken).ConfigureAwait(false);
                    }

                    _blockReadRefused |= Remember(ex, chunk, results, "Multiple Block Batch Read");
                    continue;
                }

                int[] offsets = Offsets(chunk, words.Length);
                foreach (BatchItem item in chunk.Items)
                {
                    int offset = offsets[Position(chunk, item.Block)];
                    try
                    {
                        results[item.Index] = AssetTagResult.Success(Slice(item, words, offset));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        results[item.Index] = AssetTagResult.Failure(ex);
                    }
                }
            }

            foreach (int i in singles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[i] = await ReadSingleAsync(tags[i], cancellationToken).ConfigureAwait(false);
            }

            return results;
        }

        /// <summary>
        /// Writes the values: those of word types with Multiple Block Batch Write, those of <c>mcv:BOOL</c> with
        /// Random Write in bit units, structures with Batch Write over the words the controller holds. A value the
        /// device cannot hold fails on its own and never reaches the controller.
        /// </summary>
        public async Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ArgumentNullException.ThrowIfNull(values);
            if (values.Count != tags.Count)
            {
                throw new ArgumentException($"{tags.Count} tags but {values.Count} values to write.", nameof(values));
            }

            McClient client = _client ?? throw new InvalidOperationException("Not connected to the MELSEC controller.");
            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<BatchItem> blocks = new();
            List<BatchItem> bits = new();
            List<int> singles = new();

            for (int i = 0; i < tags.Count; i++)
            {
                BatchItem item = new() { Index = i, Tag = tags[i], Value = values[i] };
                try
                {
                    item.Parsed = ParseTag(tags[i]);
                    McAddress address = item.Parsed.Address;
                    if (!Batchable(tags[i], address) || address.IsStructure)
                    {
                        singles.Add(i);
                    }
                    else if (address.IsBit)
                    {
                        if (_randomWriteRefused || (address.Count > McCommands.MaxRandomBits))
                        {
                            singles.Add(i);
                            continue;
                        }

                        bool[] states = ToBits(address, values[i]);
                        item.Bits = new McBitPoint[states.Length];
                        for (int b = 0; b < states.Length; b++)
                        {
                            item.Bits[b] = new McBitPoint(address.Device, address.Number + (uint)b, states[b]);
                        }

                        bits.Add(item);
                    }
                    else
                    {
                        if (_blockWriteRefused || (address.WordCount + 4 > BlockPointLimit))
                        {
                            singles.Add(i);
                            continue;
                        }

                        item.Words = ToWords(item.Parsed.Form, address, values[i]);
                        item.Block = new McBlock(address.Device, address.Number, item.Words.Length);
                        blocks.Add(item);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results[i] = AssetTagResult.Failure(ex);
                }
            }

            foreach (Chunk chunk in Pack(blocks, write: true, BlockPointLimit))
            {
                cancellationToken.ThrowIfCancellationRequested();
                List<ushort[]> wordData = new();
                List<ushort[]> bitData = new();
                foreach (BatchItem item in chunk.Items)
                {
                    (item.Block.Device.IsBit ? bitData : wordData).Add(item.Words);
                }

                try
                {
                    await client.WriteBlocksAsync(chunk.WordBlocks, wordData, chunk.BitBlocks, bitData, Timer(chunk), Timeout(chunk), cancellationToken).ConfigureAwait(false);
                    foreach (BatchItem item in chunk.Items)
                    {
                        results[item.Index] = AssetTagResult.Success();
                    }
                }
                catch (McProtocolException ex)
                {
                    Log.Logger.Warning($"The MELSEC controller rejected a Multiple Block Batch Write of {chunk.Items.Count} tags with end code 0x{ex.EndCode:X4}; writing them one by one.");
                    await WriteSinglesAsync(chunk.Items, results, cancellationToken).ConfigureAwait(false);
                    _blockWriteRefused |= Remember(ex, chunk, results, "Multiple Block Batch Write");
                }
            }

            foreach (Chunk chunk in PackBits(bits))
            {
                cancellationToken.ThrowIfCancellationRequested();
                List<McBitPoint> points = new();
                foreach (BatchItem item in chunk.Items)
                {
                    points.AddRange(item.Bits);
                }

                try
                {
                    await client.WriteRandomBitsAsync(points, Timer(chunk), Timeout(chunk), cancellationToken).ConfigureAwait(false);
                    foreach (BatchItem item in chunk.Items)
                    {
                        results[item.Index] = AssetTagResult.Success();
                    }
                }
                catch (McProtocolException ex)
                {
                    Log.Logger.Warning($"The MELSEC controller rejected a Random Write of {points.Count} bits with end code 0x{ex.EndCode:X4}; writing the tags one by one.");
                    await WriteSinglesAsync(chunk.Items, results, cancellationToken).ConfigureAwait(false);
                    _randomWriteRefused |= Remember(ex, chunk, results, "Random Write");
                }
            }

            foreach (int i in singles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[i] = await WriteSingleAsync(tags[i], values[i], cancellationToken).ConfigureAwait(false);
            }

            return results;
        }

        private void ResetBatching()
        {
            _singleTags.Clear();
            _blockReadRefused = false;
            _blockWriteRefused = false;
            _randomWriteRefused = false;
        }

        private bool Batchable(AssetTag tag, McAddress address)
        {
            return !s_singleDevices.Contains(address.Device.Name) && !_singleTags.ContainsKey(tag.Address ?? string.Empty);
        }

        /// <summary>
        /// The block a value is read with: its words, or for <c>mcv:BOOL</c> the 16-bit words of the bit device
        /// that hold its bits, starting at a device number that is a multiple of 16.
        /// </summary>
        private static McBlock ReadBlock(McAddress address, out int bitOffset)
        {
            if (!address.IsBit)
            {
                bitOffset = 0;
                return new McBlock(address.Device, address.Number, (int)address.WordCount);
            }

            uint start = address.Number & ~15u;
            bitOffset = (int)(address.Number - start);
            return new McBlock(address.Device, start, (bitOffset + address.Count + 15) / 16);
        }

        /// <summary>
        /// The points of one Multiple Block Batch Read or Write: <see cref="McCommands.MaxBlockPoints"/>, and no
        /// more than a Batch Read transfers on the series in the data code.
        /// </summary>
        private int BlockPointLimit => Math.Min(McCommands.MaxBlockPoints, _settings.MaxWords);

        /// <summary>
        /// Packs blocks into requests of at most <see cref="McCommands.MaxBlocks"/> blocks and
        /// <paramref name="maxPoints"/> points, a write counting four points per block; tags of the
        /// same block share it.
        /// </summary>
        private static List<Chunk> Pack(List<BatchItem> items, bool write, int maxPoints)
        {
            List<Chunk> chunks = new();
            Chunk current = new();
            foreach (BatchItem item in items)
            {
                bool shared = !write && current.Shared.ContainsKey(item.Block);
                if (!shared)
                {
                    int blocks = current.WordBlocks.Count + current.BitBlocks.Count + 1;
                    int points = current.Points + item.Block.Points + (write ? 4 : 0);
                    if ((blocks > McCommands.MaxBlocks) || (points > maxPoints))
                    {
                        chunks.Add(current);
                        current = new Chunk();
                    }

                    List<McBlock> list = item.Block.Device.IsBit ? current.BitBlocks : current.WordBlocks;
                    current.Shared[item.Block] = list.Count;
                    list.Add(item.Block);
                    current.Points += item.Block.Points + (write ? 4 : 0);
                }

                current.Items.Add(item);
            }

            if (current.Items.Count > 0)
            {
                chunks.Add(current);
            }

            return chunks;
        }

        private static List<Chunk> PackBits(List<BatchItem> items)
        {
            List<Chunk> chunks = new();
            Chunk current = new();
            foreach (BatchItem item in items)
            {
                if (current.Points + item.Points > McCommands.MaxRandomBits)
                {
                    chunks.Add(current);
                    current = new Chunk();
                }

                current.Items.Add(item);
                current.Points += item.Points;
            }

            if (current.Items.Count > 0)
            {
                chunks.Add(current);
            }

            return chunks;
        }

        /// <summary>The position of a block in the request and the response: word blocks first, then bit blocks.</summary>
        private static int Position(Chunk chunk, McBlock block)
        {
            int index = chunk.Shared[block];
            return block.Device.IsBit ? chunk.WordBlocks.Count + index : index;
        }

        /// <summary>The offset of each block in the words of the response, by its position.</summary>
        private static int[] Offsets(Chunk chunk, int received)
        {
            int[] offsets = new int[chunk.WordBlocks.Count + chunk.BitBlocks.Count];
            int offset = 0;
            int index = 0;
            foreach (McBlock block in chunk.WordBlocks)
            {
                offsets[index++] = offset;
                offset += block.Points;
            }

            foreach (McBlock block in chunk.BitBlocks)
            {
                offsets[index++] = offset;
                offset += block.Points;
            }

            if (received != offset)
            {
                throw new InvalidDataException($"The controller returned {received} words for a Multiple Block Batch Read of {offset} points.");
            }

            return offsets;
        }

        private static object Slice(BatchItem item, ushort[] words, int offset)
        {
            McAddress address = item.Parsed.Address;
            if (address.IsBit)
            {
                bool[] bits = new bool[address.Count];
                for (int b = 0; b < bits.Length; b++)
                {
                    int bit = item.BitOffset + b;
                    bits[b] = (words[offset + (bit / 16)] & (1 << (bit % 16))) != 0;
                }

                return FromBits(address, bits);
            }

            ushort[] value = new ushort[item.Block.Points];
            Array.Copy(words, offset, value, 0, value.Length);
            return FromWords(item.Parsed.Form, address, value);
        }

        private static ushort Timer(Chunk chunk)
        {
            ushort timer = 0;
            foreach (BatchItem item in chunk.Items)
            {
                timer = Math.Max(timer, item.Parsed.Form.MonitoringTimer);
            }

            return timer;
        }

        private static TimeSpan Timeout(Chunk chunk)
        {
            long milliseconds = 0;
            foreach (BatchItem item in chunk.Items)
            {
                milliseconds = Math.Max(milliseconds, item.Parsed.Form.EffectiveTimeout);
            }

            return TimeSpan.FromMilliseconds(milliseconds);
        }

        /// <summary>
        /// After the controller rejected a batch that was then transferred tag by tag: a command it does not support,
        /// or a batch whose tags all succeed on their own, turns the command off until the next connect; otherwise
        /// the tags that failed on their own use Batch Read and Batch Write until the next connect.
        /// </summary>
        /// <returns>True when the command is turned off.</returns>
        private bool Remember(McProtocolException ex, Chunk chunk, AssetTagResult[] results, string command)
        {
            List<BatchItem> failed = chunk.Items.FindAll(item => !results[item.Index].IsSuccess);
            if ((ex.EndCode == CommandNotSupported) || (failed.Count == 0))
            {
                Log.Logger.Warning($"The MELSEC controller does not accept {command}; the tags are transferred one by one until the next connect.");
                return true;
            }

            foreach (BatchItem item in failed)
            {
                _singleTags[item.Tag.Address ?? string.Empty] = true;
            }

            return false;
        }

        private async Task<AssetTagResult> ReadSingleAsync(AssetTag tag, CancellationToken cancellationToken)
        {
            try
            {
                return AssetTagResult.Success(await ReadAsync(tag, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (!IsTransportFailure(ex))
            {
                return AssetTagResult.Failure(ex);
            }
        }

        private async Task<AssetTagResult> WriteSingleAsync(AssetTag tag, object value, CancellationToken cancellationToken)
        {
            try
            {
                await WriteAsync(tag, value, cancellationToken).ConfigureAwait(false);
                return AssetTagResult.Success();
            }
            catch (Exception ex) when (!IsTransportFailure(ex))
            {
                return AssetTagResult.Failure(ex);
            }
        }

        private async Task WriteSinglesAsync(List<BatchItem> items, AssetTagResult[] results, CancellationToken cancellationToken)
        {
            foreach (BatchItem item in items)
            {
                results[item.Index] = await WriteSingleAsync(item.Tag, item.Value, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>A failure of the connection rather than of a tag, which fails the whole batch.</summary>
        private bool IsTransportFailure(Exception ex)
        {
            return ex is IOException
                || ex is TimeoutException
                || ex is InvalidDataException
                || ex is SocketException
                || ex is ObjectDisposedException
                || ex is OperationCanceledException
                || (ex is InvalidOperationException && (_client == null));
        }
    }
}
