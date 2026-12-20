namespace Opc.Ua.Edge.Translator.Models
{
    using Opc.Ua.Edge.Translator.Interfaces;

    /// <summary>
    /// The make, model and version that an asset reports about itself, returned by
    /// <see cref="IProtocolDriver.GetAssetIdentityAsync"/>. Each value is null when the asset does not report it.
    /// </summary>
    public sealed record AssetIdentity(string Manufacturer, string Model, string Version)
    {
        /// <summary>True when the asset reported none of the values.</summary>
        public bool IsEmpty => string.IsNullOrWhiteSpace(Manufacturer) && string.IsNullOrWhiteSpace(Model) && string.IsNullOrWhiteSpace(Version);

        /// <summary>
        /// Trims the values and turns empty ones into null; returns null when none is left, so that a driver
        /// can return the result of this method directly.
        /// </summary>
        public static AssetIdentity Create(string manufacturer, string model, string version)
        {
            AssetIdentity identity = new(Clean(manufacturer), Clean(model), Clean(version));
            return identity.IsEmpty ? null : identity;
        }

        private static string Clean(string value)
        {
            if (value == null)
            {
                return null;
            }

            // devices pad fixed-size text fields with NULs or spaces
            value = value.Trim('\0', ' ', '\t', '\r', '\n');
            return value.Length == 0 ? null : value;
        }
    }
}
