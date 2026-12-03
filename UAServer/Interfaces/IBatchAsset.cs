namespace Opc.Ua.Edge.Translator.Interfaces
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Optional contract for assets whose protocol transfers many tags in one request, such as
    /// the ADS sum commands. The host reads all tags of such an asset that are due in a poll
    /// cycle with one call, and passes all values one OPC UA Write sends to the asset with one call.
    /// </summary>
    public interface IBatchAsset : IAsset
    {
        /// <summary>Reads the current values of <paramref name="tags"/>.</summary>
        /// <returns>
        /// One result per tag, in the order of <paramref name="tags"/>. A tag the asset could not
        /// read has a failed result; an exception means that the request as a whole failed, for
        /// example because the connection was lost.
        /// </returns>
        Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default);

        /// <summary>Writes <paramref name="values"/> to <paramref name="tags"/>, in this order.</summary>
        /// <returns>
        /// One result per tag, in the order of <paramref name="tags"/>; a successful result has no value.
        /// An exception means that the request as a whole failed.
        /// </returns>
        Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default);
    }

    /// <summary>The outcome of reading or writing one tag of a batch.</summary>
    public sealed class AssetTagResult
    {
        private AssetTagResult(object value, Exception error)
        {
            Value = value;
            Error = error;
        }

        /// <summary>The value read, as <see cref="IAsset.ReadAsync"/> returns it.</summary>
        public object Value { get; }

        /// <summary>Why the tag could not be read or written, or null on success.</summary>
        public Exception Error { get; }

        public bool IsSuccess => Error == null;

        public static AssetTagResult Success(object value = null) => new(value, null);

        public static AssetTagResult Failure(Exception error) => new(null, error ?? throw new ArgumentNullException(nameof(error)));
    }
}
