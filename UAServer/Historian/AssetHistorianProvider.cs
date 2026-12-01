namespace Opc.Ua.Edge.Translator.Historian
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Server.Historian;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Maps the OPC UA HistoryRead and HistoryUpdate services of the Variables of tags
    /// whose asset is an <see cref="IHistoricalAsset"/> onto that asset. The resolver
    /// returns the asset and tag of a NodeId, or null when the node has no history.
    /// </summary>
    public sealed class AssetHistorianProvider : HistorianProviderBase,
        IHistorianDataProvider,
        IHistorianProcessedProvider,
        IHistorianAtTimeProvider,
        IHistorianModifiedProvider
    {
        private static readonly Dictionary<NodeId, string> s_aggregateNames = typeof(ObjectIds)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.Name.StartsWith("AggregateFunction_", StringComparison.Ordinal) && p.PropertyType == typeof(NodeId))
            .ToDictionary(p => (NodeId)p.GetValue(null), p => p.Name.Substring("AggregateFunction_".Length));

        private readonly Func<NodeId, (IHistoricalAsset Asset, AssetTag Tag)?> _resolve;

        public AssetHistorianProvider(Func<NodeId, (IHistoricalAsset Asset, AssetTag Tag)?> resolve)
        {
            _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        }

        /// <summary>Returns the browse name of an OPC UA AggregateFunction, or null when it is unknown.</summary>
        public static string GetAggregateName(NodeId aggregateId)
        {
            return s_aggregateNames.TryGetValue(aggregateId, out string name) ? name : null;
        }

        /// <summary>Returns the NodeId of the OPC UA AggregateFunction with the given browse name, or null.</summary>
        public static NodeId GetAggregateId(string aggregateName)
        {
            foreach (KeyValuePair<NodeId, string> entry in s_aggregateNames)
            {
                if (string.Equals(entry.Value, aggregateName, StringComparison.Ordinal))
                {
                    return entry.Key;
                }
            }

            return NodeId.Null;
        }

        public override async ValueTask<bool> IsHistorizingAsync(NodeId nodeId, CancellationToken ct)
        {
            return await GetAssetCapabilitiesAsync(nodeId, ct).ConfigureAwait(false) != null;
        }

        public override async ValueTask<HistorianNodeCapabilities> GetCapabilitiesAsync(NodeId nodeId, CancellationToken ct)
        {
            AssetHistoryCapabilities capabilities = await GetAssetCapabilitiesAsync(nodeId, ct).ConfigureAwait(false);
            if (capabilities == null)
            {
                return HistorianNodeCapabilities.None;
            }

            return new HistorianNodeCapabilities
            {
                ReadRawData = true,
                ReadModifiedData = capabilities.ReadModified,
                ReadAtTime = capabilities.ReadAtTime,
                ReadProcessedData = capabilities.Aggregates.Count > 0,
                InsertData = capabilities.Insert,
                ReplaceData = capabilities.Replace,
                UpdateData = capabilities.InsertReplace,
                DeleteRaw = capabilities.DeleteRaw,
                DeleteAtTime = capabilities.DeleteAtTime,
                MaxReturnDataValues = capabilities.MaxReturnValues,
                ServerTimestampSupported = true,
                Stepped = capabilities.Stepped,
                Definition = capabilities.Definition
            };
        }

        public async ValueTask<HistorianPage<HistoricalDataValue>> ReadRawAsync(
            HistorianOperationContext context,
            HistorianRawReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            (IHistoricalAsset asset, AssetTag tag) = Resolve(request.NodeId);
            HistoryWindow window = HistoryWindow.FromRequest(request.StartTime, request.EndTime, request.IsForward);
            ReadCursor cursor = ReadCursor.Decode(resumeToken);
            uint pageSize = PageSize(window, request.MaxValues, request.PageLimit, cursor.Returned);
            (DateTime? start, DateTime? end) = window.Continue(cursor);

            AssetHistoryReadResult<AssetValue> result = await asset.ReadRawAsync(
                tag, start, end, Requested(pageSize, cursor.Skip), request.ReturnBounds, ct).ConfigureAwait(false);
            ThrowIfBad(result.StatusCode);

            List<AssetValue> values = Page(result.Values, v => v.SourceTimestamp, cursor, pageSize, out bool truncated);
            var page = new HistoricalDataValue[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                page[i] = new HistoricalDataValue(ToDataValue(values[i]), false);
            }

            bool more = (result.MoreData || truncated) && values.Count > 0 && !window.Complete(request.MaxValues, cursor.Returned + (uint)values.Count);
            return new HistorianPage<HistoricalDataValue>(page.ToArrayOf(), more ? cursor.Next(values, v => v.SourceTimestamp).Encode() : default);
        }

        public async ValueTask<HistorianPage<ModifiedDataValue>> ReadModifiedAsync(
            HistorianOperationContext context,
            HistorianModifiedReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            (IHistoricalAsset asset, AssetTag tag) = Resolve(request.NodeId);
            AssetHistoryCapabilities capabilities = await asset.GetHistoryCapabilitiesAsync(tag, ct).ConfigureAwait(false);
            HistoryWindow window = HistoryWindow.FromRequest(request.StartTime, request.EndTime, request.IsForward);
            ReadCursor cursor = ReadCursor.Decode(resumeToken);
            uint pageSize = PageSize(window, request.MaxValues, capabilities?.MaxReturnValues ?? 0, cursor.Returned);
            (DateTime? start, DateTime? end) = window.Continue(cursor);

            AssetHistoryReadResult<AssetModifiedValue> result = await asset.ReadModifiedAsync(
                tag, start, end, Requested(pageSize, cursor.Skip), ct).ConfigureAwait(false);
            ThrowIfBad(result.StatusCode);

            List<AssetModifiedValue> values = Page(result.Values, v => v.Value?.SourceTimestamp, cursor, pageSize, out bool truncated);
            var page = new ModifiedDataValue[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                AssetModifiedValue value = values[i];
                page[i] = new ModifiedDataValue(
                    ToDataValue(value.Value),
                    new ModificationInfo
                    {
                        ModificationTime = value.ModificationTime,
                        UpdateType = value.EditType switch
                        {
                            AssetHistoryEditType.Insert => HistoryUpdateType.Insert,
                            AssetHistoryEditType.Replace => HistoryUpdateType.Replace,
                            AssetHistoryEditType.Delete => HistoryUpdateType.Delete,
                            _ => HistoryUpdateType.Update
                        },
                        UserName = value.User
                    });
            }

            bool more = (result.MoreData || truncated) && values.Count > 0 && !window.Complete(request.MaxValues, cursor.Returned + (uint)values.Count);
            return new HistorianPage<ModifiedDataValue>(page.ToArrayOf(), more ? cursor.Next(values, v => v.Value?.SourceTimestamp).Encode() : default);
        }

        public async ValueTask<HistorianPage<DataValue>> ReadProcessedAsync(
            HistorianOperationContext context,
            HistorianProcessedReadRequest request,
            HistorianResumeToken resumeToken,
            CancellationToken ct)
        {
            (IHistoricalAsset asset, AssetTag tag) = Resolve(request.NodeId);
            string aggregate = GetAggregateName(request.AggregateId);
            AssetHistoryCapabilities capabilities = await asset.GetHistoryCapabilitiesAsync(tag, ct).ConfigureAwait(false);
            if (aggregate == null || capabilities == null || !capabilities.Aggregates.Contains(aggregate))
            {
                throw new ServiceResultException(StatusCodes.BadAggregateNotSupported);
            }

            DateTime start = (DateTime)request.StartTime;
            DateTime end = (DateTime)request.EndTime;
            ReadCursor cursor = ReadCursor.Decode(resumeToken);
            if (cursor.Timestamp.HasValue)
            {
                start = cursor.Timestamp.Value;
            }

            TimeSpan interval = TimeSpan.FromMilliseconds(request.ProcessingInterval);
            AssetHistoryReadResult<AssetValue> result = await asset.ReadProcessedAsync(tag, start, end, interval, aggregate, ct).ConfigureAwait(false);
            ThrowIfBad(result.StatusCode);

            DataValue[] page = result.Values.Select(ToDataValue).ToArray();
            DateTime? last = result.Values.Count > 0 ? result.Values[^1].SourceTimestamp : null;
            HistorianResumeToken next = default;
            if (result.MoreData && last.HasValue && interval > TimeSpan.Zero)
            {
                DateTime nextStart = start <= end ? last.Value + interval : last.Value - interval;
                if (start <= end ? nextStart < end : nextStart > end)
                {
                    next = new ReadCursor(nextStart, 0, 0).Encode();
                }
            }

            return new HistorianPage<DataValue>(page.ToArrayOf(), next);
        }

        public async ValueTask<ArrayOf<DataValue>> ReadAtTimeAsync(
            HistorianOperationContext context,
            HistorianAtTimeReadRequest request,
            CancellationToken ct)
        {
            (IHistoricalAsset asset, AssetTag tag) = Resolve(request.NodeId);
            DateTime[] times = request.RequestedTimes.ToArray().Select(t => (DateTime)t).ToArray();
            AssetHistoryReadResult<AssetValue> result = await asset.ReadAtTimeAsync(tag, times, ct).ConfigureAwait(false);
            ThrowIfBad(result.StatusCode);

            var values = new DataValue[times.Length];
            for (int i = 0; i < times.Length; i++)
            {
                values[i] = i < result.Values.Count && result.Values[i] != null
                    ? ToDataValue(result.Values[i])
                    : new DataValue(Variant.Null, StatusCodes.BadNoData, times[i]);
            }

            return values.ToArrayOf();
        }

        public ValueTask<HistorianUpdateOutcome<DataValue>> InsertAsync(HistorianOperationContext context, NodeId nodeId, ArrayOf<DataValue> values, CancellationToken ct)
        {
            return UpdateAsync(nodeId, AssetHistoryUpdateType.Insert, values, ct);
        }

        public ValueTask<HistorianUpdateOutcome<DataValue>> ReplaceAsync(HistorianOperationContext context, NodeId nodeId, ArrayOf<DataValue> values, CancellationToken ct)
        {
            return UpdateAsync(nodeId, AssetHistoryUpdateType.Replace, values, ct);
        }

        public ValueTask<HistorianUpdateOutcome<DataValue>> UpdateAsync(HistorianOperationContext context, NodeId nodeId, ArrayOf<DataValue> values, CancellationToken ct)
        {
            return UpdateAsync(nodeId, AssetHistoryUpdateType.InsertReplace, values, ct);
        }

        public async ValueTask<HistorianUpdateOutcome<DataValue>> DeleteRawAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            DateTimeUtc startTime,
            DateTimeUtc endTime,
            bool isDeleteModified,
            CancellationToken ct)
        {
            if (isDeleteModified)
            {
                return new HistorianUpdateOutcome<DataValue>(RepeatStatus(StatusCodes.BadHistoryOperationUnsupported, 1));
            }

            (IHistoricalAsset asset, AssetTag tag) = Resolve(nodeId);
            uint status = await asset.DeleteRawAsync(tag, Specified(startTime), Specified(endTime), ct).ConfigureAwait(false);
            return new HistorianUpdateOutcome<DataValue>(RepeatStatus(status, 1));
        }

        public async ValueTask<HistorianUpdateOutcome<DataValue>> DeleteAtTimeAsync(
            HistorianOperationContext context,
            NodeId nodeId,
            ArrayOf<DateTimeUtc> timestamps,
            CancellationToken ct)
        {
            (IHistoricalAsset asset, AssetTag tag) = Resolve(nodeId);
            DateTime[] times = timestamps.ToArray().Select(t => (DateTime)t).ToArray();
            IReadOnlyList<uint> results = await asset.DeleteAtTimeAsync(tag, times, ct).ConfigureAwait(false);
            return new HistorianUpdateOutcome<DataValue>(Statuses(results, times.Length));
        }

        private async ValueTask<HistorianUpdateOutcome<DataValue>> UpdateAsync(NodeId nodeId, AssetHistoryUpdateType updateType, ArrayOf<DataValue> values, CancellationToken ct)
        {
            (IHistoricalAsset asset, AssetTag tag) = Resolve(nodeId);
            AssetValue[] assetValues = values.ToArray()
                .Select(v => new AssetValue(VariantConversion.ToClrValue(v.WrappedValue), v.StatusCode.Code, (DateTime)v.SourceTimestamp))
                .ToArray();
            IReadOnlyList<uint> results = await asset.UpdateAsync(tag, updateType, assetValues, ct).ConfigureAwait(false);
            return new HistorianUpdateOutcome<DataValue>(Statuses(results, assetValues.Length));
        }

        private async ValueTask<AssetHistoryCapabilities> GetAssetCapabilitiesAsync(NodeId nodeId, CancellationToken ct)
        {
            if (_resolve(nodeId) is not { } entry)
            {
                return null;
            }

            try
            {
                return await entry.Asset.GetHistoryCapabilitiesAsync(entry.Tag, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }

        private (IHistoricalAsset Asset, AssetTag Tag) Resolve(NodeId nodeId)
        {
            return _resolve(nodeId) ?? throw new ServiceResultException(StatusCodes.BadHistoryOperationUnsupported);
        }

        private static void ThrowIfBad(uint statusCode)
        {
            if (StatusCode.IsBad(statusCode))
            {
                throw new ServiceResultException(statusCode);
            }
        }

        private static ArrayOf<StatusCode> Statuses(IReadOnlyList<uint> results, int count)
        {
            var statuses = new StatusCode[count];
            for (int i = 0; i < count; i++)
            {
                statuses[i] = results != null && i < results.Count ? new StatusCode(results[i]) : StatusCodes.BadUnexpectedError;
            }

            return statuses.ToArrayOf();
        }

        private static DateTime? Specified(DateTimeUtc time)
        {
            return time == DateTimeUtc.MinValue || time == DateTimeUtc.MaxValue ? null : (DateTime)time;
        }

        internal static DataValue ToDataValue(AssetValue value)
        {
            if (value == null)
            {
                return new DataValue(Variant.Null, StatusCodes.BadNoData);
            }

            Variant variant = Variant.Null;
            if (value.Value != null)
            {
#pragma warning disable CS0618 // Type or member is obsolete
                variant = new Variant(value.Value, Opc.Ua.TypeInfo.Construct(value.Value));
#pragma warning restore CS0618
            }

            return new DataValue(variant, value.StatusCode, value.SourceTimestamp ?? DateTime.MinValue);
        }

        // The number of values to return in one page: numValuesPerNode when a time range
        // bounds the read (0 is all), else what remains of it, both capped by the page limit.
        private static uint PageSize(HistoryWindow window, uint maxValues, uint pageLimit, uint returned)
        {
            uint size = maxValues;
            if (maxValues != 0 && !window.Bounded)
            {
                size = maxValues > returned ? maxValues - returned : 1;
            }

            if (pageLimit != 0 && (size == 0 || pageLimit < size))
            {
                size = pageLimit;
            }

            return size;
        }

        private static uint Requested(uint pageSize, int skip)
        {
            return pageSize == 0 ? 0 : pageSize + (uint)skip;
        }

        // Drops the values a continued read returns again at the timestamp it resumes from,
        // and cuts the page to its size.
        private static List<T> Page<T>(IReadOnlyList<T> values, Func<T, DateTime?> timestamp, ReadCursor cursor, uint pageSize, out bool truncated)
        {
            var page = new List<T>(values.Count);
            int skip = cursor.Skip;
            foreach (T value in values)
            {
                if (skip > 0 && timestamp(value) == cursor.Timestamp)
                {
                    skip--;
                    continue;
                }

                page.Add(value);
            }

            truncated = pageSize != 0 && page.Count > pageSize;
            if (truncated)
            {
                page.RemoveRange((int)pageSize, page.Count - (int)pageSize);
            }

            return page;
        }

        /// <summary>The time range of a read as the client gave it, reconstructed from the normalized request.</summary>
        internal readonly struct HistoryWindow
        {
            private HistoryWindow(DateTime? start, DateTime? end)
            {
                Start = start;
                End = end;
            }

            public DateTime? Start { get; }

            public DateTime? End { get; }

            /// <summary>True when both times are specified, so numValuesPerNode limits a page, not the read.</summary>
            public bool Bounded => Start.HasValue && End.HasValue;

            public static HistoryWindow FromRequest(DateTimeUtc start, DateTimeUtc end, bool isForward)
            {
                if (isForward)
                {
                    return new HistoryWindow(Specified(start), Specified(end));
                }

                if (start == DateTimeUtc.MinValue)
                {
                    return new HistoryWindow(null, Specified(end));
                }

                return new HistoryWindow(Specified(end), Specified(start));
            }

            /// <summary>The times of the next read: the moving end of the range is the cursor.</summary>
            public (DateTime? Start, DateTime? End) Continue(ReadCursor cursor)
            {
                if (!cursor.Timestamp.HasValue)
                {
                    return (Start, End);
                }

                return Start.HasValue ? (cursor.Timestamp, End) : (null, cursor.Timestamp);
            }

            /// <summary>True when a read with one unspecified time returned all its values.</summary>
            public bool Complete(uint maxValues, uint returned)
            {
                return !Bounded && maxValues != 0 && returned >= maxValues;
            }
        }

        /// <summary>Where a continued read resumes: the timestamp of the last value returned, how many values with that timestamp were returned, and how many in total.</summary>
        internal readonly struct ReadCursor
        {
            public ReadCursor(DateTime? timestamp, int skip, uint returned)
            {
                Timestamp = timestamp;
                Skip = skip;
                Returned = returned;
            }

            public DateTime? Timestamp { get; }

            public int Skip { get; }

            public uint Returned { get; }

            public ReadCursor Next<T>(IReadOnlyList<T> page, Func<T, DateTime?> timestamp)
            {
                DateTime? last = timestamp(page[^1]);
                int atLast = 0;
                for (int i = page.Count - 1; i >= 0 && timestamp(page[i]) == last; i--)
                {
                    atLast++;
                }

                if (last == Timestamp)
                {
                    atLast += Skip;
                }

                return new ReadCursor(last, atLast, Returned + (uint)page.Count);
            }

            public HistorianResumeToken Encode()
            {
                byte[] state = new byte[17];
                state[0] = Timestamp.HasValue ? (byte)1 : (byte)0;
                BitConverter.TryWriteBytes(state.AsSpan(1, 8), Timestamp?.Ticks ?? 0);
                BitConverter.TryWriteBytes(state.AsSpan(9, 4), Skip);
                BitConverter.TryWriteBytes(state.AsSpan(13, 4), Returned);
                return new HistorianResumeToken(ByteString.From(state));
            }

            public static ReadCursor Decode(HistorianResumeToken token)
            {
                if (token.IsEmpty)
                {
                    return default;
                }

                byte[] state = token.State.ToArray();
                if (state == null || state.Length != 17)
                {
                    throw new ServiceResultException(StatusCodes.BadContinuationPointInvalid);
                }

                DateTime? timestamp = state[0] == 1 ? new DateTime(BitConverter.ToInt64(state, 1), DateTimeKind.Utc) : null;
                return new ReadCursor(timestamp, BitConverter.ToInt32(state, 9), BitConverter.ToUInt32(state, 13));
            }
        }
    }
}
