namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    /// <summary>
    /// Authenticates the charge points that connect over TLS. The common name in the certificate of a
    /// charge point must be its ID, unless another name is mapped to the ID.
    /// </summary>
    internal static class ChargePointCertificates
    {
        public const string AllowUntrustedVariable = "OCPP_ALLOW_UNTRUSTED_CERTIFICATES";

        public static DeviceCertificateStore OpenStore() =>
            DeviceCertificateStore.Open("ocpp", "OCPP charge points", AllowUntrustedVariable);
    }
}
