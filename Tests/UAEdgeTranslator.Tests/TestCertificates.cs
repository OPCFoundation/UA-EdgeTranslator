namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;

    /// <summary>Creates certificates and revocation lists for tests.</summary>
    internal static class TestCertificates
    {
        public const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";
        public const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

        /// <summary>
        /// Creates a certificate with a private key that can be used for TLS on all platforms. It is
        /// self-signed if no issuer is given.
        /// </summary>
        public static X509Certificate2 Create(
            string subject,
            X509Certificate2 issuer = null,
            bool isCa = false,
            string usage = null,
            int validFromDays = -1,
            int validToDays = 30)
        {
            using RSA key = RSA.Create(2048);
            CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if (isCa)
            {
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
            }

            if (usage != null)
            {
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
            }

            DateTimeOffset from = DateTimeOffset.UtcNow.AddDays(validFromDays);
            DateTimeOffset to = DateTimeOffset.UtcNow.AddDays(validToDays);

            if (issuer == null)
            {
                using X509Certificate2 selfSigned = request.CreateSelfSigned(from, to);
                return Reload(selfSigned);
            }

            using X509Certificate2 issued = request.Create(
                issuer.SubjectName,
                X509SignatureGenerator.CreateForRSA(issuer.GetRSAPrivateKey(), RSASignaturePadding.Pkcs1),
                from,
                to,
                RandomNumberGenerator.GetBytes(8));
            using X509Certificate2 withKey = issued.CopyWithPrivateKey(key);
            return Reload(withKey);
        }

        public static byte[] CreateRevocationList(X509Certificate2 issuer, X509Certificate2 revoked, int nextUpdateDays = 10)
        {
            CertificateRevocationListBuilder builder = new();
            builder.AddEntry(revoked);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return builder.Build(issuer, 1, now.AddDays(nextUpdateDays), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1, now.AddDays(-20));
        }

        // Windows cannot use the in-memory key of a new certificate for TLS.
        private static X509Certificate2 Reload(X509Certificate2 certificate) =>
            X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
