namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography.X509Certificates;

    /// <summary>
    /// Authenticates the charge points that connect over TLS: which certificates are accepted, and
    /// which charge point ID each of them may use.
    /// </summary>
    internal static class ChargePointCertificates
    {
        public const string AllowUntrustedVariable = "OCPP_ALLOW_UNTRUSTED_CERTIFICATES";

        /// <summary>
        /// Optional file in the settings folder with the common name in the certificate of each charge
        /// point whose ID is a different one: <c>{ "&lt;charge point ID&gt;": "&lt;common name&gt;" }</c>.
        /// </summary>
        public const string NamesFile = "ocpp-certificate-names.json";

        private const string CommonNameOid = "2.5.4.3";

        public static DeviceCertificateStore OpenStore() =>
            DeviceCertificateStore.Open("ocpp", "OCPP charge points", AllowUntrustedVariable);

        /// <summary>
        /// Whether the owner of the certificate may connect as this charge point. A charge point
        /// chooses its ID itself, so without this check any of them could pose as another one.
        /// </summary>
        public static bool IsAllowed(DeviceCertificateStore store, X509Certificate2 certificate, string chargePointId)
        {
            string problem = FindProblem(certificate, chargePointId);
            if (problem == null)
            {
                return true;
            }

            bool allow = store.AllowsUntrusted;
            Log.Logger.Warning(
                "{Action} charge point {ChargePointId} with certificate [{Subject}]: {Problem}",
                allow ? "Accepting" : "Rejecting",
                chargePointId,
                certificate?.Subject,
                problem);

            return allow;
        }

        private static string FindProblem(X509Certificate2 certificate, string chargePointId)
        {
            if (string.IsNullOrWhiteSpace(chargePointId))
            {
                return "there is no charge point ID in the URL.";
            }

            string commonName = GetCommonName(certificate);
            if (string.IsNullOrWhiteSpace(commonName))
            {
                return "its certificate must have exactly one common name (CN).";
            }

            string expected = chargePointId;
            string path = Path.Combine(Directory.GetCurrentDirectory(), "settings", NamesFile);
            try
            {
                if (File.Exists(path))
                {
                    Dictionary<string, string> names = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
                    expected = names.FirstOrDefault(n => string.Equals(n.Key, chargePointId, StringComparison.OrdinalIgnoreCase)).Value ?? chargePointId;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return $"{path} cannot be read: {ex.Message}";
            }

            // OCPP identifiers are case-insensitive.
            return string.Equals(commonName, expected, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"the common name of its certificate must be '{expected}'. If the charge point uses another name in its certificate, add it to settings/{NamesFile}.";
        }

        private static string GetCommonName(X509Certificate2 certificate)
        {
            if (certificate == null)
            {
                return null;
            }

            List<string> names = certificate.SubjectName.EnumerateRelativeDistinguishedNames()
                .Where(n => !n.HasMultipleElements && (n.GetSingleElementType().Value == CommonNameOid))
                .Select(n => n.GetSingleElementValue())
                .ToList();

            return names.Count == 1 ? names[0] : null;
        }
    }
}
