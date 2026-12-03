namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using libplctag;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Batched access (<see cref="IBatchAsset"/>): the tags of a batch are grouped by the
    /// controller tag they address, each controller tag is read (or read, modified and
    /// written) once, and the groups run concurrently, so libplctag packs their requests
    /// into CIP Multiple Service Packets. The libplctag tags of the groups are kept open
    /// between batches.
    /// </summary>
    public partial class RockwellAsset
    {
        // libplctag statuses that mean the controller cannot be reached.
        private static readonly HashSet<Status> s_connectionStatuses =
        [
            Status.ErrorTimeout, Status.ErrorBadConnection, Status.ErrorBadGateway, Status.ErrorWinsock,
            Status.ErrorOpen, Status.ErrorRead, Status.ErrorWrite
        ];

        private readonly ConcurrentDictionary<string, CachedTag> _tagCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Reads the tags; tags that address the same controller tag share one read. A tag
        /// that fails does not fail the others; when every tag fails because the controller
        /// cannot be reached, the whole batch fails so the host reconnects.
        /// </summary>
        public async Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            RequireConnected();

            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<List<int>> groups = Group(tags, results, write: false);

            await Task.WhenAll(groups.Select(async group =>
            {
                AssetTag[] members = group.Select(i => tags[i]).ToArray();
                try
                {
                    Store(results, group, await ReadGroupAsync(members, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    Fail(results, group, ex);
                }
            })).ConfigureAwait(false);

            ThrowIfUnreachable(results, groups, "read");
            return results;
        }

        /// <summary>
        /// Writes the tags. Tags that address the same controller tag are written with one
        /// read-modify-write in batch order; writes to different members of one tag run
        /// one after the other, and writes to unrelated tags run concurrently.
        /// </summary>
        public async Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tags);
            ArgumentNullException.ThrowIfNull(values);
            if (tags.Count != values.Count)
            {
                throw new ArgumentException("The number of values does not match the number of tags.", nameof(values));
            }

            RequireConnected();

            AssetTagResult[] results = new AssetTagResult[tags.Count];
            List<List<int>> groups = Group(tags, results, write: true);

            // Groups of one root tag (Recipe, Recipe.Speed, Recipe[2]) overlap, so they share a lane.
            IEnumerable<IGrouping<string, List<int>>> lanes = groups.GroupBy(group => RootOf(EipTagReference.Parse(tags[group[0]].Address).TagPath), StringComparer.OrdinalIgnoreCase);

            await Task.WhenAll(lanes.Select(async lane =>
            {
                foreach (List<int> group in lane)
                {
                    AssetTag[] members = group.Select(i => tags[i]).ToArray();
                    object[] memberValues = group.Select(i => values[i]).ToArray();
                    try
                    {
                        Store(results, group, await WriteGroupAsync(members, memberValues, cancellationToken).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        Fail(results, group, ex);
                    }
                }
            })).ConfigureAwait(false);

            ThrowIfUnreachable(results, groups, "write");
            return results;
        }

        /// <summary>
        /// Reads the tags of one group, which all address the same controller tag with the
        /// same element count and timeout, with a single libplctag read.
        /// </summary>
        protected virtual async Task<IReadOnlyList<AssetTagResult>> ReadGroupAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken)
        {
            EIPForm form = FormOf(tags[0]);
            EipTagReference reference = EipTagReference.Parse(tags[0].Address);
            string key = KeyOf(reference, form);

            CachedTag cached = await AcquireAsync(key, reference.TagPath, form, cancellationToken).ConfigureAwait(false);
            try
            {
                try
                {
                    await cached.Tag.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    Evict(key, cached);
                    throw;
                }

                AssetTagResult[] results = new AssetTagResult[tags.Count];
                for (int i = 0; i < tags.Count; i++)
                {
                    results[i] = Attempt(() => AssetTagResult.Success(DecodeRead(tags[i], FormOf(tags[i]), EipTagReference.Parse(tags[i].Address), cached.Tag)));
                }

                return results;
            }
            finally
            {
                cached.Exit();
            }
        }

        /// <summary>
        /// Writes the tags of one group with one read-modify-write of their controller tag:
        /// the values are applied in batch order, so a later write of the same member wins.
        /// </summary>
        protected virtual async Task<IReadOnlyList<AssetTagResult>> WriteGroupAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken)
        {
            EIPForm form = FormOf(tags[0]);
            EipTagReference reference = EipTagReference.Parse(tags[0].Address);
            string key = KeyOf(reference, form);

            CachedTag cached = await AcquireAsync(key, reference.TagPath, form, cancellationToken).ConfigureAwait(false);
            try
            {
                AssetTagResult[] results = new AssetTagResult[tags.Count];
                try
                {
                    // Read first: a write must preserve the bytes no member covers, such as padding.
                    await cached.Tag.ReadAsync(cancellationToken).ConfigureAwait(false);
                    bool rejected = Apply(cached.Tag, tags, values, results, null);

                    // A value that could not be encoded may have left part of the buffer
                    // changed: start again from the controller's bytes with the good values.
                    if (rejected && results.Any(r => r == null))
                    {
                        await cached.Tag.ReadAsync(cancellationToken).ConfigureAwait(false);
                        Apply(cached.Tag, tags, values, results, results.Select(r => r == null).ToArray());
                    }

                    if (results.Any(r => r == null))
                    {
                        await cached.Tag.WriteAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch
                {
                    Evict(key, cached);
                    throw;
                }

                for (int i = 0; i < results.Length; i++)
                {
                    results[i] ??= AssetTagResult.Success();
                }

                return results;
            }
            finally
            {
                cached.Exit();
            }
        }

        /// <summary>
        /// Encodes the values into the buffer of the tag; a value that cannot be encoded gets
        /// its failure in <paramref name="results"/>. Returns true when a value was rejected.
        /// </summary>
        private bool Apply(Tag plcTag, IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, AssetTagResult[] results, bool[] only)
        {
            bool rejected = false;
            for (int i = 0; i < tags.Count; i++)
            {
                if ((only != null) && !only[i])
                {
                    continue;
                }

                try
                {
                    EncodeWrite(tags[i], FormOf(tags[i]), EipTagReference.Parse(tags[i].Address), plcTag, values[i] ?? throw new ArgumentNullException(nameof(values), $"No value to write to tag '{tags[i].Name}'."));
                }
                catch (Exception ex)
                {
                    results[i] = AssetTagResult.Failure(ex);
                    rejected = true;
                }
            }

            return rejected;
        }

        /// <summary>
        /// Groups the tag indexes by the controller tag they address, in batch order. Tags
        /// that cannot be grouped get their result in <paramref name="results"/>.
        /// </summary>
        private List<List<int>> Group(IReadOnlyList<AssetTag> tags, AssetTagResult[] results, bool write)
        {
            Dictionary<string, List<int>> byKey = new(StringComparer.OrdinalIgnoreCase);
            List<List<int>> groups = new();
            for (int i = 0; i < tags.Count; i++)
            {
                try
                {
                    AssetTag tag = tags[i] ?? throw new ArgumentNullException(nameof(tags), "A tag of the batch is null.");
                    EipTagReference reference = EipTagReference.Parse(tag.Address);

                    // Connection entries hold no data (see RockwellProtocolDriver.IsTag).
                    if (reference.TagPath.StartsWith("Cxn:", StringComparison.Ordinal))
                    {
                        results[i] = write
                            ? AssetTagResult.Failure(new NotSupportedException($"The connection entry {reference.TagPath} cannot be written."))
                            : AssetTagResult.Success();
                        continue;
                    }

                    string key = KeyOf(reference, FormOf(tag));
                    if (!byKey.TryGetValue(key, out List<int> group))
                    {
                        group = new List<int>();
                        byKey.Add(key, group);
                        groups.Add(group);
                    }

                    group.Add(i);
                }
                catch (Exception ex)
                {
                    results[i] = AssetTagResult.Failure(ex);
                }
            }

            return groups;
        }

        // Tags share a libplctag tag when they name the same controller tag with the same element count and timeout.
        private static string KeyOf(EipTagReference reference, EIPForm form) =>
            string.Concat(reference.TagPath, "\n", (form?.IsArray == true ? form.EffectiveElementCount : 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "\n", form?.Timeout?.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // The base tag of a tag path: Recipe for Recipe.Speed, Recipe[2] and Recipe.3.
        private static string RootOf(string tagPath)
        {
            int end = tagPath.IndexOfAny(['.', '[']);
            if (tagPath.StartsWith("Program:", StringComparison.OrdinalIgnoreCase))
            {
                // Program:Main.Recipe.Speed: the program scope is part of the base tag.
                int scope = tagPath.IndexOf('.');
                end = scope < 0 ? -1 : tagPath.IndexOfAny(['.', '['], scope + 1);
            }

            return end < 0 ? tagPath : tagPath.Substring(0, end);
        }

        private static void Store(AssetTagResult[] results, List<int> group, IReadOnlyList<AssetTagResult> groupResults)
        {
            if ((groupResults == null) || (groupResults.Count != group.Count))
            {
                throw new InvalidOperationException("A tag group returned the wrong number of results.");
            }

            for (int i = 0; i < group.Count; i++)
            {
                results[group[i]] = groupResults[i] ?? AssetTagResult.Failure(new InvalidOperationException("A tag group returned no result for a tag."));
            }
        }

        private static void Fail(AssetTagResult[] results, List<int> group, Exception ex)
        {
            foreach (int i in group)
            {
                results[i] = AssetTagResult.Failure(ex);
            }
        }

        private static AssetTagResult Attempt(Func<AssetTagResult> operation)
        {
            try
            {
                return operation();
            }
            catch (Exception ex)
            {
                return AssetTagResult.Failure(ex);
            }
        }

        /// <summary>
        /// When every controller tag of the batch failed because the controller cannot be
        /// reached, the asset is marked disconnected and the batch fails as a whole.
        /// </summary>
        private void ThrowIfUnreachable(AssetTagResult[] results, List<List<int>> groups, string operation)
        {
            if (groups.Count == 0)
            {
                return;
            }

            Exception first = null;
            foreach (List<int> group in groups)
            {
                foreach (int i in group)
                {
                    if (results[i].IsSuccess || !IsConnectionError(results[i].Error))
                    {
                        return;
                    }

                    first ??= results[i].Error;
                }
            }

            IsConnected = false;
            throw new IOException($"The {operation} of {results.Length} tags at {GetRemoteEndpoint()} failed: {first.Message}", first);
        }

        private static bool IsConnectionError(Exception error) =>
            error is LibPlcTagException && Enum.TryParse(error.Message, out Status status) && s_connectionStatuses.Contains(status);

        private void RequireConnected()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException($"The Rockwell asset {GetRemoteEndpoint()} is not connected.");
            }
        }

        private async Task<CachedTag> AcquireAsync(string key, string tagPath, EIPForm form, CancellationToken cancellationToken)
        {
            while (true)
            {
                if (!_tagCache.TryGetValue(key, out CachedTag cached))
                {
                    CachedTag created = new(NewTag(tagPath, form));
                    cached = _tagCache.GetOrAdd(key, created);
                    if (!ReferenceEquals(cached, created))
                    {
                        created.Retire();
                    }
                }

                if (await cached.EnterAsync(cancellationToken).ConfigureAwait(false))
                {
                    return cached;
                }

                // The tag was retired while waiting for it; a fresh one is cached next.
                _tagCache.TryRemove(new KeyValuePair<string, CachedTag>(key, cached));
            }
        }

        // A tag whose transfer failed is dropped, so the next batch starts with a fresh one.
        private void Evict(string key, CachedTag cached)
        {
            _tagCache.TryRemove(new KeyValuePair<string, CachedTag>(key, cached));
            cached.Retire();
        }

        private void ReleaseCachedTags()
        {
            foreach (KeyValuePair<string, CachedTag> entry in _tagCache)
            {
                if (_tagCache.TryRemove(entry))
                {
                    entry.Value.Retire();
                }
            }
        }

        /// <summary>
        /// A libplctag tag kept open between batches. One batch at a time uses it; a retired
        /// tag is disposed as soon as no batch uses it.
        /// </summary>
        private sealed class CachedTag
        {
            private readonly SemaphoreSlim _gate = new(1, 1);
            private readonly object _sync = new();
            private bool _busy;
            private bool _retired;
            private bool _disposed;

            public CachedTag(Tag tag)
            {
                Tag = tag;
            }

            public Tag Tag { get; }

            public async Task<bool> EnterAsync(CancellationToken cancellationToken)
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (_sync)
                {
                    if (_retired)
                    {
                        _gate.Release();
                        return false;
                    }

                    _busy = true;
                    return true;
                }
            }

            public void Exit()
            {
                lock (_sync)
                {
                    _busy = false;
                    if (_retired)
                    {
                        DisposeTag();
                    }
                }

                _gate.Release();
            }

            public void Retire()
            {
                lock (_sync)
                {
                    _retired = true;
                    if (!_busy)
                    {
                        DisposeTag();
                    }
                }
            }

            private void DisposeTag()
            {
                if (!_disposed)
                {
                    _disposed = true;
                    try
                    {
                        Tag.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Debug(ex, "Disposing the libplctag tag {Tag} failed.", Tag.Name);
                    }
                }
            }
        }
    }
}
