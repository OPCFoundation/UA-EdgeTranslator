namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using System;
    using System.Collections.Generic;
    using System.Linq;

    public sealed class ProtocolDriverRegistry
    {
        private readonly Dictionary<string, IProtocolDriver> _drivers = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<IProtocolDriver> AllDrivers => _drivers.Values.Distinct();

        /// <summary>
        /// Every URI scheme a driver is registered for: its <see cref="IProtocolDriver.Scheme"/>
        /// and any legacy aliases it still accepts.
        /// </summary>
        public IEnumerable<string> AllSchemes => _drivers.Keys;

        public void Register(IProtocolDriver driver)
        {
            _drivers[driver.Scheme] = driver;

            if (driver is IProtocolDriverSchemeAliases aliases && aliases.SchemeAliases != null)
            {
                foreach (string alias in aliases.SchemeAliases.Where(a => !string.IsNullOrWhiteSpace(a)))
                {
                    _drivers[alias] = driver;
                }
            }
        }

        public bool TryGetByUri(string uri, out IProtocolDriver driver)
        {
            driver = null;

            if (string.IsNullOrWhiteSpace(uri))
            {
                return false;
            }

            var idx = uri.IndexOf("://", StringComparison.Ordinal);
            if (idx <= 0)
            {
                return false;
            }

            var scheme = uri[..idx];
            return _drivers.TryGetValue(scheme, out driver);
        }
    }
}
