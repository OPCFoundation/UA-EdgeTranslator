namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using LoRaWan;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using System.Security.Cryptography.X509Certificates;

    /// <summary>
    /// Authenticates the LoRaWAN gateways (Basics Stations) that connect over TLS. The common name in
    /// the certificate of a gateway must be its EUI, unless another name is mapped to the EUI.
    /// </summary>
    internal static class StationCertificates
    {
        public const string AllowUntrustedVariable = "LORAWAN_ALLOW_UNTRUSTED_CERTIFICATES";

        public static DeviceCertificateStore OpenStore() =>
            DeviceCertificateStore.Open("lorawan", "LoRaWAN gateways", AllowUntrustedVariable);

        public static bool IsAllowed(DeviceCertificateStore store, X509Certificate2 certificate, string stationEui) =>
            store.AllowsName(certificate, stationEui, EuiComparer.Instance);

        /// <summary>
        /// An EUI can be written in several ways, such as <c>2CCF67FFFE005678</c>,
        /// <c>2c-cf-67-ff-fe-00-56-78</c> or <c>2ccf:67ff:fe00:5678</c>.
        /// </summary>
        private sealed class EuiComparer : IEqualityComparer<string>
        {
            public static readonly EuiComparer Instance = new();

            public bool Equals(string x, string y) =>
                string.Equals(Normalize(x), Normalize(y), StringComparison.OrdinalIgnoreCase);

            public int GetHashCode([DisallowNull] string obj) =>
                StringComparer.OrdinalIgnoreCase.GetHashCode(Normalize(obj));

            private static string Normalize(string name) =>
                StationEui.TryParse(name, out StationEui eui) ? eui.ToString() : name;
        }
    }
}
