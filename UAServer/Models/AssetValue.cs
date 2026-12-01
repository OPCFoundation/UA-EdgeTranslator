namespace Opc.Ua.Edge.Translator.Models
{
    using System;

    /// <summary>
    /// A value read from an asset together with its quality and source timestamp.
    /// Drivers whose protocol reports both (OPC DA, OPC HDA) return this from
    /// <see cref="Interfaces.IAsset.ReadAsync"/>; the host then exposes the quality as the
    /// OPC UA status code and the timestamp as the SourceTimestamp of the value.
    /// Drivers that return a plain value keep the previous behavior.
    /// </summary>
    public sealed class AssetValue
    {
        /// <param name="statusCode">The OPC UA status code; 0 is Good.</param>
        public AssetValue(object value, uint statusCode = 0, DateTime? sourceTimestamp = null)
        {
            Value = value;
            StatusCode = statusCode;
            SourceTimestamp = sourceTimestamp;
        }

        public object Value { get; }

        /// <summary>The OPC UA status code of the value.</summary>
        public uint StatusCode { get; }

        /// <summary>The UTC time at which the source produced the value, when the protocol reports it.</summary>
        public DateTime? SourceTimestamp { get; }

        /// <summary>
        /// Returns the plain value of <paramref name="value"/>, and its status code and source
        /// timestamp when it is an <see cref="AssetValue"/>.
        /// </summary>
        public static object Unwrap(object value, out uint? statusCode, out DateTime? sourceTimestamp)
        {
            if (value is AssetValue assetValue)
            {
                statusCode = assetValue.StatusCode;
                sourceTimestamp = assetValue.SourceTimestamp;
                return assetValue.Value;
            }

            statusCode = null;
            sourceTimestamp = null;
            return value;
        }
    }
}
