namespace Opc.Ua.Edge.Translator.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>What the history of a tag supports; see <see cref="Interfaces.IHistoricalAsset"/>.</summary>
    public sealed class AssetHistoryCapabilities
    {
        /// <summary>True while the historian collects values of the tag.</summary>
        public bool Historizing { get; init; }

        public bool ReadModified { get; init; }

        public bool ReadAtTime { get; init; }

        /// <summary>Browse names of the OPC UA AggregateFunctions the history supports.</summary>
        public IReadOnlyCollection<string> Aggregates { get; init; } = Array.Empty<string>();

        public bool Insert { get; init; }

        public bool Replace { get; init; }

        public bool InsertReplace { get; init; }

        public bool DeleteRaw { get; init; }

        public bool DeleteAtTime { get; init; }

        /// <summary>Maximum number of values the historian returns per call; 0 means no limit.</summary>
        public uint MaxReturnValues { get; init; }

        public bool Stepped { get; init; }

        public string Definition { get; init; }

        public bool SupportsUpdates => Insert || Replace || InsertReplace || DeleteRaw || DeleteAtTime;
    }

    /// <summary>The values of one history read and whether the time range holds more of them.</summary>
    public sealed class AssetHistoryReadResult<T>
    {
        public AssetHistoryReadResult(uint statusCode, IReadOnlyList<T> values, bool moreData = false)
        {
            StatusCode = statusCode;
            Values = values ?? Array.Empty<T>();
            MoreData = moreData;
        }

        /// <summary>The OPC UA status code of the read.</summary>
        public uint StatusCode { get; }

        public IReadOnlyList<T> Values { get; }

        /// <summary>True when the historian returned fewer values than the time range holds.</summary>
        public bool MoreData { get; }
    }

    /// <summary>A historical value together with the change that produced it.</summary>
    public sealed class AssetModifiedValue
    {
        public AssetModifiedValue(AssetValue value, DateTime modificationTime, AssetHistoryEditType editType, string user)
        {
            Value = value;
            ModificationTime = modificationTime;
            EditType = editType;
            User = user;
        }

        public AssetValue Value { get; }

        public DateTime ModificationTime { get; }

        public AssetHistoryEditType EditType { get; }

        public string User { get; }
    }

    public enum AssetHistoryEditType
    {
        Insert,
        Replace,
        Update,
        Delete
    }
}