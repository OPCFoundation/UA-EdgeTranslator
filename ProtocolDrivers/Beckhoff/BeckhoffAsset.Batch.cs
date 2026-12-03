namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Buffers.Binary;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Viscon.Communication.Ads;
    using Viscon.Communication.Ads.CommandResponse;
    using Viscon.Communication.Ads.Commands;
    using Viscon.Communication.Ads.Common;
    using static Opc.Ua.Edge.Translator.ProtocolDrivers.AdsSumCommands;

    /// <summary>
    /// Symbol handles and batched access: the asset keeps one handle per symbol and reads and writes
    /// many variables with one ADS sum command (ADSIGRP_SUMUP_READ, ADSIGRP_SUMUP_WRITE and, to get
    /// many handles at once, ADSIGRP_SUMUP_READWRITE), as the TwinCAT OPC UA Server does.
    /// </summary>
    public partial class BeckhoffAsset
    {
        private const uint SymbolHandleByName = 0xF003;

        private const uint SymbolValueByHandle = 0xF005;

        private const uint SymbolReleaseHandle = 0xF006;

        private const uint SymbolVersion = 0xF008;

        private readonly ConcurrentDictionary<string, uint> _symbolHandles = new(StringComparer.Ordinal);

        private readonly object _readQueueGate = new();

        private List<PendingRead> _pendingReads = [];

        private bool _readerActive;

        private volatile bool _sumCommandsUnsupported;

        /// <summary>
        /// Reads many tags with as few requests as possible: all variables that are polled go to the
        /// device in one sum read, after their missing symbol handles were requested with one sum command.
        /// </summary>
        public async Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");

            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<int> polled = [];
            List<ParsedTag> polledTags = [];
            for (int i = 0; i < tags.Count; i++)
            {
                ParsedTag parsed;
                try
                {
                    parsed = ParseTag(tags[i]);
                }
                catch (ArgumentException ex)
                {
                    results[i] = AssetTagResult.Failure(ex);
                    continue;
                }

                if (IsNotified(parsed) || TryGetWrittenValue(parsed, out _))
                {
                    // these are served from the values the device pushed or the asset wrote
                    try
                    {
                        results[i] = AssetTagResult.Success(await ReadAsync(tags[i], cancellationToken).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (IsTagError(ex))
                    {
                        results[i] = AssetTagResult.Failure(ex);
                    }
                }
                else
                {
                    polled.Add(i);
                    polledTags.Add(parsed);
                }
            }

            if (polled.Count > 0)
            {
                ReadOutcome[] outcomes = await ReadManyBytesAsync(client, polledTags, cancellationToken).ConfigureAwait(false);
                for (int j = 0; j < polled.Count; j++)
                {
                    results[polled[j]] = ToResult(polledTags[j], outcomes[j]);
                }
            }

            return results;
        }

        /// <summary>
        /// Writes many tags in this order with as few requests as possible: the values go to the device in
        /// one sum write. A structure is read before it is written, so the writes before it are sent first.
        /// </summary>
        public async Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ArgumentNullException.ThrowIfNull(values);
            if (tags.Count != values.Count)
            {
                throw new ArgumentException($"{tags.Count} tags need {tags.Count} values, not {values.Count}.", nameof(values));
            }

            AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");

            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<PendingWrite> writes = [];
            for (int i = 0; i < tags.Count; i++)
            {
                ParsedTag parsed;
                byte[] bytes;
                try
                {
                    // encode first, so that a value the variable cannot hold never reaches the device
                    parsed = ParseTag(tags[i]);
                    bytes = Encode(parsed.Form, values[i]);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results[i] = AssetTagResult.Failure(ex);
                    continue;
                }

                if (!parsed.Form.IsStructure)
                {
                    writes.Add(new PendingWrite(i, parsed, bytes));
                    continue;
                }

                await WriteBatchAsync(client, writes, results, cancellationToken).ConfigureAwait(false);
                writes.Clear();
                try
                {
                    await WriteAsync(tags[i], values[i], cancellationToken).ConfigureAwait(false);
                    results[i] = AssetTagResult.Success();
                }
                catch (Exception ex) when (IsTagError(ex))
                {
                    results[i] = AssetTagResult.Failure(ex);
                }
            }

            await WriteBatchAsync(client, writes, results, cancellationToken).ConfigureAwait(false);
            return results;
        }

        /// <summary>
        /// Reads a polled form. A read that starts while another one is in flight waits for it and then goes
        /// to the device together with all reads that arrived meanwhile, in one sum read: a single read is not
        /// delayed, and concurrent reads, such as the polls of many properties, share one round trip.
        /// </summary>
        private Task<byte[]> ReadPolledAsync(AdsClient client, ParsedTag parsed, CancellationToken cancellationToken)
        {
            if (_sumCommandsUnsupported)
            {
                return ReadBytesAsync(client, parsed, cancellationToken);
            }

            PendingRead pending = new(parsed, cancellationToken);
            bool lead;
            lock (_readQueueGate)
            {
                _pendingReads.Add(pending);
                lead = !_readerActive;
                _readerActive = true;
            }

            if (lead)
            {
                _ = DrainReadsAsync();
            }

            return pending.Completion.Task.WaitAsync(cancellationToken);
        }

        private async Task DrainReadsAsync()
        {
            while (true)
            {
                List<PendingRead> batch;
                lock (_readQueueGate)
                {
                    if (_pendingReads.Count == 0)
                    {
                        _readerActive = false;
                        return;
                    }

                    batch = _pendingReads;
                    _pendingReads = [];
                }

                batch.RemoveAll(p => p.CancellationToken.IsCancellationRequested && p.Completion.TrySetCanceled(p.CancellationToken));
                if (batch.Count == 0)
                {
                    continue;
                }

                try
                {
                    AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");

                    // a batch serves many callers, so it is bounded by the timeouts of its forms alone
                    CancellationToken token = (batch.Count == 1) ? batch[0].CancellationToken : CancellationToken.None;
                    ReadOutcome[] outcomes = await ReadManyBytesAsync(client, [.. batch.Select(p => p.Parsed)], token).ConfigureAwait(false);
                    for (int i = 0; i < batch.Count; i++)
                    {
                        if (outcomes[i].Error != null)
                        {
                            batch[i].Completion.TrySetException(outcomes[i].Error);
                        }
                        else
                        {
                            batch[i].Completion.TrySetResult(outcomes[i].Bytes);
                        }
                    }
                }
                catch (Exception ex)
                {
                    foreach (PendingRead pending in batch)
                    {
                        if ((ex is OperationCanceledException) && pending.CancellationToken.IsCancellationRequested)
                        {
                            pending.Completion.TrySetCanceled(pending.CancellationToken);
                        }
                        else
                        {
                            pending.Completion.TrySetException(ex);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Reads the bytes of many forms. Forms that read the same bytes share one sub-request; a failure of
        /// one variable is reported in its outcome, a failure of the request as a whole is thrown.
        /// </summary>
        private async Task<ReadOutcome[]> ReadManyBytesAsync(AdsClient client, IReadOnlyList<ParsedTag> tags, CancellationToken cancellationToken)
        {
            Dictionary<string, List<int>> byLocation = new(StringComparer.Ordinal);
            List<ParsedTag> distinct = [];
            for (int i = 0; i < tags.Count; i++)
            {
                string location = LocationKey(tags[i]);
                if (!byLocation.TryGetValue(location, out List<int> indices))
                {
                    indices = [];
                    byLocation[location] = indices;
                    distinct.Add(tags[i]);
                }

                indices.Add(i);
            }

            ReadOutcome[] distinctOutcomes = new ReadOutcome[distinct.Count];
            List<int> summed = [];
            List<int> single = [];
            for (int i = 0; i < distinct.Count; i++)
            {
                if (_sumCommandsUnsupported || (ReadCost((uint)distinct[i].Form.TotalSize) > MaxData))
                {
                    single.Add(i);
                }
                else
                {
                    summed.Add(i);
                }
            }

            if (summed.Count == 1)
            {
                single.Add(summed[0]);
                summed.Clear();
            }

            if (summed.Count > 0)
            {
                try
                {
                    await SumReadAsync(client, distinct, summed, distinctOutcomes, cancellationToken).ConfigureAwait(false);
                }
                catch (AdsException ex) when (IsSumUnsupported(ex))
                {
                    MarkSumUnsupported(ex);
                    single.AddRange(summed);
                }
            }

            foreach (int i in single)
            {
                try
                {
                    distinctOutcomes[i] = new ReadOutcome(await ReadBytesAsync(client, distinct[i], cancellationToken).ConfigureAwait(false), null);
                }
                catch (Exception ex) when (IsTagError(ex))
                {
                    distinctOutcomes[i] = new ReadOutcome(null, ex);
                }
            }

            ReadOutcome[] outcomes = new ReadOutcome[tags.Count];
            for (int i = 0; i < distinct.Count; i++)
            {
                foreach (int index in byLocation[LocationKey(distinct[i])])
                {
                    outcomes[index] = distinctOutcomes[i];
                }
            }

            return outcomes;
        }

        private async Task SumReadAsync(AdsClient client, List<ParsedTag> tags, List<int> indices, ReadOutcome[] outcomes, CancellationToken cancellationToken)
        {
            await WithTimeoutAsync(
                indices.Max(i => tags[i].Form.EffectiveTimeout),
                async token =>
                {
                    List<int> pending = indices;
                    for (int attempt = 0; (attempt < 2) && (pending.Count > 0); attempt++)
                    {
                        Dictionary<string, Exception> handleErrors = await EnsureHandlesAsync(client, pending.Select(i => tags[i].Address), token).ConfigureAwait(false);

                        List<(int Index, uint? Handle, SubRead Read)> reads = [];
                        List<int> stale = [];
                        foreach (int i in pending)
                        {
                            AdsAddress address = tags[i].Address;
                            uint length = (uint)tags[i].Form.TotalSize;
                            if (address.IsIndexAddress)
                            {
                                reads.Add((i, null, new SubRead(address.IndexGroup.Value, address.IndexOffset.Value, length)));
                            }
                            else if (handleErrors.TryGetValue(address.Symbol, out Exception error))
                            {
                                outcomes[i] = new ReadOutcome(null, error);
                            }
                            else if (_symbolHandles.TryGetValue(address.Symbol, out uint handle))
                            {
                                reads.Add((i, handle, new SubRead(SymbolValueByHandle, handle, length)));
                            }
                            else
                            {
                                // the handles were dropped meanwhile, because the PLC program changed
                                stale.Add(i);
                            }
                        }

                        List<(string Symbol, uint Handle)> staleHandles = [];
                        foreach (List<(int Index, uint? Handle, SubRead Read)> chunk in Chunk(reads, r => ReadCost(r.Read.Length)))
                        {
                            SubResult[] results = await AdsSumCommands.ReadAsync(client, [.. chunk.Select(r => r.Read)], token).ConfigureAwait(false);
                            for (int k = 0; k < chunk.Count; k++)
                            {
                                (int i, uint? handle, SubRead read) = chunk[k];
                                SubResult result = results[k];
                                if (result.Error != 0)
                                {
                                    if ((attempt == 0) && handle.HasValue && IsStaleHandle((AdsError)result.Error))
                                    {
                                        staleHandles.Add((tags[i].Address.Symbol, handle.Value));
                                        stale.Add(i);
                                    }
                                    else
                                    {
                                        outcomes[i] = new ReadOutcome(null, new AdsException(result.Error));
                                    }
                                }
                                else if ((result.Data == null) || (result.Data.Length != read.Length))
                                {
                                    outcomes[i] = new ReadOutcome(null, ShortRead(tags[i], result.Data));
                                }
                                else
                                {
                                    outcomes[i] = new ReadOutcome(result.Data, null);
                                }
                            }
                        }

                        // TwinCAT invalidates handles when the PLC program is downloaded again, so get fresh ones and retry once
                        await DropHandlesAsync(client, staleHandles, token).ConfigureAwait(false);
                        pending = stale;
                    }

                    foreach (int i in pending)
                    {
                        outcomes[i] = new ReadOutcome(null, new AdsException((uint)AdsError.SymbolVersionInvalid));
                    }

                    return true;
                },
                cancellationToken).ConfigureAwait(false);
        }

        private async Task WriteBatchAsync(AdsClient client, List<PendingWrite> writes, AssetTagResult[] results, CancellationToken cancellationToken)
        {
            if (writes.Count == 0)
            {
                return;
            }

            if (!_sumCommandsUnsupported && (writes.Count > 1) && writes.All(w => WriteCost(w.Bytes.Length) <= MaxData))
            {
                try
                {
                    await SumWriteAsync(client, writes, results, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (AdsException ex) when (IsSumUnsupported(ex))
                {
                    MarkSumUnsupported(ex);
                }
            }

            foreach (PendingWrite write in writes)
            {
                try
                {
                    await WriteBytesAsync(client, write.Parsed, write.Bytes, cancellationToken).ConfigureAwait(false);
                    results[write.Index] = AssetTagResult.Success();
                }
                catch (Exception ex) when (IsTagError(ex))
                {
                    results[write.Index] = AssetTagResult.Failure(ex);
                }
            }
        }

        private async Task SumWriteAsync(AdsClient client, List<PendingWrite> writes, AssetTagResult[] results, CancellationToken cancellationToken)
        {
            await WithTimeoutAsync(
                writes.Max(w => w.Parsed.Form.EffectiveTimeout),
                async token =>
                {
                    List<PendingWrite> pending = writes;
                    for (int attempt = 0; (attempt < 2) && (pending.Count > 0); attempt++)
                    {
                        Dictionary<string, Exception> handleErrors = await EnsureHandlesAsync(client, pending.Select(w => w.Parsed.Address), token).ConfigureAwait(false);

                        List<(PendingWrite Write, uint? Handle, SubWrite Sub)> subs = [];
                        List<PendingWrite> stale = [];
                        foreach (PendingWrite write in pending)
                        {
                            AdsAddress address = write.Parsed.Address;
                            if (address.IsIndexAddress)
                            {
                                subs.Add((write, null, new SubWrite(address.IndexGroup.Value, address.IndexOffset.Value, write.Bytes)));
                            }
                            else if (handleErrors.TryGetValue(address.Symbol, out Exception error))
                            {
                                results[write.Index] = AssetTagResult.Failure(error);
                            }
                            else if (_symbolHandles.TryGetValue(address.Symbol, out uint handle))
                            {
                                subs.Add((write, handle, new SubWrite(SymbolValueByHandle, handle, write.Bytes)));
                            }
                            else
                            {
                                stale.Add(write);
                            }
                        }

                        List<(string Symbol, uint Handle)> staleHandles = [];
                        foreach (List<(PendingWrite Write, uint? Handle, SubWrite Sub)> chunk in Chunk(subs, s => WriteCost(s.Sub.Data.Length)))
                        {
                            SubResult[] subResults = await AdsSumCommands.WriteAsync(client, [.. chunk.Select(s => s.Sub)], token).ConfigureAwait(false);
                            for (int k = 0; k < chunk.Count; k++)
                            {
                                (PendingWrite write, uint? handle, _) = chunk[k];
                                uint error = subResults[k].Error;
                                if (error == 0)
                                {
                                    _lastValues[write.Parsed.Address.Key] = write.Bytes;
                                    results[write.Index] = AssetTagResult.Success();
                                }
                                else if ((attempt == 0) && handle.HasValue && IsStaleHandle((AdsError)error))
                                {
                                    staleHandles.Add((write.Parsed.Address.Symbol, handle.Value));
                                    stale.Add(write);
                                }
                                else
                                {
                                    results[write.Index] = AssetTagResult.Failure(new AdsException(error));
                                }
                            }
                        }

                        await DropHandlesAsync(client, staleHandles, token).ConfigureAwait(false);
                        pending = stale;
                    }

                    foreach (PendingWrite write in pending)
                    {
                        results[write.Index] = AssetTagResult.Failure(new AdsException((uint)AdsError.SymbolVersionInvalid));
                    }

                    return true;
                },
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The cached handle of a symbol, or a new one (ADSIGRP_SYM_HNDBYNAME).</summary>
        private async Task<uint> GetHandleAsync(AdsClient client, string symbol, CancellationToken cancellationToken)
        {
            if (_symbolHandles.TryGetValue(symbol, out uint handle))
            {
                return handle;
            }

            AdsWriteReadCommandResponse response = await new AdsWriteReadCommand(SymbolHandleByName, 0, SymbolName(symbol), 4)
                .RunAsync(client.Ams, cancellationToken)
                .ConfigureAwait(false);
            if ((response.Data == null) || (response.Data.Length < 4))
            {
                throw new InvalidDataException($"The Beckhoff ADS device returned no handle for {symbol}.");
            }

            return await CacheHandleAsync(client, symbol, BinaryPrimitives.ReadUInt32LittleEndian(response.Data), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the handles of the symbols among <paramref name="addresses"/> that have none yet, with one sum
        /// command when there are several, and returns why the device refused a handle, by symbol.
        /// </summary>
        private async Task<Dictionary<string, Exception>> EnsureHandlesAsync(AdsClient client, IEnumerable<AdsAddress> addresses, CancellationToken cancellationToken)
        {
            Dictionary<string, Exception> errors = new(StringComparer.Ordinal);
            List<string> missing = [.. addresses
                .Where(a => !a.IsIndexAddress && !_symbolHandles.ContainsKey(a.Symbol))
                .Select(a => a.Symbol)
                .Distinct(StringComparer.Ordinal)];

            if ((missing.Count == 1) || _sumCommandsUnsupported)
            {
                foreach (string symbol in missing)
                {
                    try
                    {
                        await GetHandleAsync(client, symbol, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsTagError(ex))
                    {
                        errors[symbol] = ex;
                    }
                }

                return errors;
            }

            List<(string Symbol, SubReadWrite Request)> requests = [.. missing.Select(s => (s, new SubReadWrite(SymbolHandleByName, 0, 4, SymbolName(s))))];
            foreach (List<(string Symbol, SubReadWrite Request)> chunk in Chunk(requests, r => ReadWriteCost(4, r.Request.Data.Length)))
            {
                SubResult[] results = await AdsSumCommands.ReadWriteAsync(client, [.. chunk.Select(r => r.Request)], cancellationToken).ConfigureAwait(false);
                for (int k = 0; k < chunk.Count; k++)
                {
                    string symbol = chunk[k].Symbol;
                    if (results[k].Error != 0)
                    {
                        errors[symbol] = new AdsException(results[k].Error);
                    }
                    else if ((results[k].Data == null) || (results[k].Data.Length < 4))
                    {
                        errors[symbol] = new InvalidDataException($"The Beckhoff ADS device returned no handle for {symbol}.");
                    }
                    else
                    {
                        await CacheHandleAsync(client, symbol, BinaryPrimitives.ReadUInt32LittleEndian(results[k].Data), cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return errors;
        }

        private async Task<uint> CacheHandleAsync(AdsClient client, string symbol, uint handle, CancellationToken cancellationToken)
        {
            uint cached = _symbolHandles.GetOrAdd(symbol, handle);
            if (cached != handle)
            {
                // another request got a handle for the symbol at the same time
                await ReleaseHandlesAsync(client, [handle], cancellationToken).ConfigureAwait(false);
            }

            return cached;
        }

        /// <summary>Forgets handles the device no longer knows and releases them, in case it still does.</summary>
        private Task DropHandlesAsync(AdsClient client, List<(string Symbol, uint Handle)> stale, CancellationToken cancellationToken)
        {
            foreach ((string symbol, uint handle) in stale)
            {
                _symbolHandles.TryRemove(new KeyValuePair<string, uint>(symbol, handle));
            }

            return ReleaseHandlesAsync(client, [.. stale.Select(s => s.Handle).Distinct()], cancellationToken);
        }

        /// <summary>
        /// Releases symbol handles (ADSIGRP_SYM_RELEASEHND), with one sum command when there are several. Handles
        /// the device does not know are ignored.
        /// </summary>
        private async Task ReleaseHandlesAsync(AdsClient client, IReadOnlyList<uint> handles, CancellationToken cancellationToken)
        {
            if (handles.Count == 0)
            {
                return;
            }

            if ((handles.Count > 1) && !_sumCommandsUnsupported)
            {
                try
                {
                    List<SubWrite> releases = [.. handles.Select(h => new SubWrite(SymbolReleaseHandle, 0, BitConverter.GetBytes(h)))];
                    foreach (List<SubWrite> chunk in Chunk(releases, r => WriteCost(r.Data.Length)))
                    {
                        await AdsSumCommands.WriteAsync(client, chunk, cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }
                catch (AdsException ex) when (IsSumUnsupported(ex))
                {
                    MarkSumUnsupported(ex);
                }
            }

            foreach (uint handle in handles)
            {
                try
                {
                    await new AdsWriteCommand(SymbolReleaseHandle, 0, BitConverter.GetBytes(handle)).RunAsync(client.Ams, cancellationToken).ConfigureAwait(false);
                }
                catch (AdsException)
                {
                    // the handle is already gone on the PLC side
                }
            }
        }

        /// <summary>Takes the cached handles, for releasing them on disconnect.</summary>
        private List<uint> TakeHandles()
        {
            List<uint> handles = [];
            foreach (string symbol in _symbolHandles.Keys)
            {
                if (_symbolHandles.TryRemove(symbol, out uint handle))
                {
                    handles.Add(handle);
                }
            }

            return handles;
        }

        private static byte[] SymbolName(string symbol)
        {
            // the name is zero-terminated, as in the TwinCAT ADS samples
            byte[] name = s_windows1252.GetBytes(symbol);
            byte[] bytes = new byte[name.Length + 1];
            name.CopyTo(bytes, 0);
            return bytes;
        }

        private static AssetTagResult ToResult(ParsedTag parsed, ReadOutcome outcome)
        {
            if (outcome.Error != null)
            {
                return AssetTagResult.Failure(outcome.Error);
            }

            try
            {
                return AssetTagResult.Success(Decode(parsed.Form, outcome.Bytes));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return AssetTagResult.Failure(ex);
            }
        }

        private static string LocationKey(ParsedTag parsed) => parsed.Address.Key + "|" + parsed.Form.TotalSize.ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static InvalidDataException ShortRead(ParsedTag parsed, byte[] bytes)
        {
            return new InvalidDataException($"The Beckhoff ADS device returned {bytes?.Length ?? 0} bytes for {parsed.Address}, but {parsed.Form.TypeLabel} needs {parsed.Form.TotalSize}.");
        }

        /// <summary>A failure of one variable; other exceptions, such as timeouts, concern the device as a whole.</summary>
        private static bool IsTagError(Exception ex) => (ex is AdsException) || (ex is InvalidDataException);

        /// <summary>Devices without sum commands, such as some TwinCAT 2 Bus Terminal Controllers, refuse their index groups.</summary>
        private static bool IsSumUnsupported(AdsException ex) => (ex.ErrorCode == AdsError.ServiceNotSupported) || (ex.ErrorCode == AdsError.InvalidIndexGroup);

        private void MarkSumUnsupported(AdsException ex)
        {
            if (!_sumCommandsUnsupported)
            {
                _sumCommandsUnsupported = true;
                Log.Logger.Information("The Beckhoff ADS device {Endpoint} does not support sum commands ({Message}); every variable is read and written with its own request.", _remoteEndpoint, ex.Message);
            }
        }

        private readonly record struct ReadOutcome(byte[] Bytes, Exception Error);

        private sealed record PendingWrite(int Index, ParsedTag Parsed, byte[] Bytes);

        private sealed class PendingRead(ParsedTag parsed, CancellationToken cancellationToken)
        {
            public ParsedTag Parsed { get; } = parsed;

            public CancellationToken CancellationToken { get; } = cancellationToken;

            public TaskCompletionSource<byte[]> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
