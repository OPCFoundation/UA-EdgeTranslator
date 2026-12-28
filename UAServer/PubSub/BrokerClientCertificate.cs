namespace Opc.Ua.Edge.Translator.PubSub
{
    using System;
    using System.IO;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading.Tasks;

    /// <summary>
    /// The certificate the translator authenticates with at a broker: one uploaded on the
    /// dashboard, or the OPC UA application certificate.
    /// </summary>
    internal static class BrokerClientCertificate
    {
        public const string FileName = "broker-client-certificate.pfx";

        public static string FilePath => Path.Combine(Directory.GetCurrentDirectory(), "settings", FileName);

        /// <summary>Stores an uploaded certificate after checking that it can be used. Returns its subject.</summary>
        public static async Task<string> SaveAsync(byte[] pkcs12, string password)
        {
            string subject;
            byte[] stored;
            using (X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(pkcs12, password, X509KeyStorageFlags.Exportable))
            {
                if (!certificate.HasPrivateKey)
                {
                    throw new CryptographicException("The certificate has no private key.");
                }

                subject = certificate.Subject;
                stored = certificate.Export(X509ContentType.Pkcs12);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            var stream = new FileStream(FilePath, options);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(stored).ConfigureAwait(false);
            }

            return subject;
        }

        /// <summary>Returns the subject of the uploaded certificate, or null when there is none that can be read.</summary>
        public static string GetSubject()
        {
            try
            {
                using X509Certificate2 certificate = File.Exists(FilePath) ? X509CertificateLoader.LoadPkcs12FromFile(FilePath, null) : null;
                return certificate?.Subject;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static async Task<X509Certificate2> LoadAsync(bool useCustomCertificate, ApplicationConfiguration configuration, ITelemetryContext telemetry)
        {
            if (useCustomCertificate)
            {
                return File.Exists(FilePath)
                    ? X509CertificateLoader.LoadPkcs12FromFile(FilePath, null, X509KeyStorageFlags.Exportable)
                    : throw new FileNotFoundException("No client certificate has been uploaded.");
            }

            // The certificate the server holds has no private key when it comes from a directory store.
            using var certificate = await CertificateIdentifierResolver.LoadPrivateKeyAsync(
                configuration.SecurityConfiguration.ApplicationCertificate,
                configuration.SecurityConfiguration.CertificatePasswordProvider,
                configuration.ApplicationUri,
                telemetry).ConfigureAwait(false);
            X509Certificate2 application = certificate?.AsX509Certificate2()
                ?? throw new InvalidOperationException("The OPC UA application certificate could not be loaded.");

            // A copy that outlives the certificate above. It also has to be loaded again because
            // the TLS implementation of Windows cannot use an ephemeral private key.
            return X509CertificateLoader.LoadPkcs12(application.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
        }
    }
}
