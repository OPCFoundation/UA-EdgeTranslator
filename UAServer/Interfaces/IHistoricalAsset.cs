namespace Opc.Ua.Edge.Translator.Interfaces
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Optional contract for assets that keep the history of their tags (historians such as
    /// OPC HDA servers). The host maps the OPC UA HistoryRead and HistoryUpdate services of
    /// the Variables of such tags onto it. Times are UTC; a null time is not specified.
    /// As in OPC UA, a start time later than the end time, or an unspecified start time,
    /// reads backward in time. Status codes are OPC UA status codes.
    /// </summary>
    public interface IHistoricalAsset : IAsset
    {
        /// <summary>Returns what the history of <paramref name="tag"/> supports, or null when it has none.</summary>
        Task<AssetHistoryCapabilities> GetHistoryCapabilitiesAsync(AssetTag tag, CancellationToken cancellationToken = default);

        Task<AssetHistoryReadResult<AssetValue>> ReadRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, bool returnBounds, CancellationToken cancellationToken = default);

        Task<AssetHistoryReadResult<AssetModifiedValue>> ReadModifiedAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, CancellationToken cancellationToken = default);

        /// <param name="aggregate">The browse name of the OPC UA AggregateFunction, for example <c>Average</c>.</param>
        Task<AssetHistoryReadResult<AssetValue>> ReadProcessedAsync(AssetTag tag, DateTime startTime, DateTime endTime, TimeSpan processingInterval, string aggregate, CancellationToken cancellationToken = default);

        Task<AssetHistoryReadResult<AssetValue>> ReadAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default);

        /// <summary>Inserts, replaces, or inserts and replaces values; returns one status code per value.</summary>
        Task<IReadOnlyList<uint>> UpdateAsync(AssetTag tag, AssetHistoryUpdateType updateType, IReadOnlyList<AssetValue> values, CancellationToken cancellationToken = default);

        Task<uint> DeleteRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<uint>> DeleteAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default);
    }

    public enum AssetHistoryUpdateType
    {
        Insert,
        Replace,
        InsertReplace
    }
}