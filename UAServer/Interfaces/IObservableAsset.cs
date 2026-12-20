namespace Opc.Ua.Edge.Translator.Interfaces
{
    using Opc.Ua.Edge.Translator.Models;
    using System;

    /// <summary>
    /// Optional contract for assets that push value changes of tags, such as BACnet change-of-value
    /// notifications. The host applies a pushed value to the tag's OPC UA node as soon as it arrives
    /// instead of waiting for the tag's next poll; polling continues as the fallback and refresh.
    /// </summary>
    public interface IObservableAsset : IAsset
    {
        /// <summary>
        /// Raised when the value of a tag the host read with <see cref="IAsset.ReadAsync"/> changed on the asset.
        /// The event carries the same <see cref="AssetTag"/> instance the host passed to <see cref="IAsset.ReadAsync"/>.
        /// </summary>
        event EventHandler<AssetTagValueChangedEventArgs> TagValueChanged;
    }

    /// <summary>A new value of a tag, pushed by the asset.</summary>
    public sealed class AssetTagValueChangedEventArgs : EventArgs
    {
        public AssetTagValueChangedEventArgs(AssetTag tag, object value)
        {
            Tag = tag ?? throw new ArgumentNullException(nameof(tag));
            Value = value;
        }

        /// <summary>The tag whose value changed.</summary>
        public AssetTag Tag { get; }

        /// <summary>The new value, as <see cref="IAsset.ReadAsync"/> returns it (optionally an <see cref="AssetValue"/>).</summary>
        public object Value { get; }
    }
}
