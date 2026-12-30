namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json;
    using Opc.Ua.Security.Certificates;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;

    /// <summary>
    /// The certificates a protocol driver accepts from devices that connect to it over TLS, kept in
    /// <c>pki/&lt;name&gt;</c>. It is separate from the OPC UA stores, so that trusting a device neither
    /// lets it connect as an OPC UA client nor ends provisioning mode.
    /// <list type="bullet">
    /// <item><c>trusted/certs</c>: individual device certificates. They are never used as an issuer,
    /// even if they are marked as a CA, so that a trusted device cannot vouch for others.</item>
    /// <item><c>issuer/certs</c> and <c>issuer/crl</c>: CAs whose device certificates are accepted,
    /// and their revocation lists.</item>
    /// <item><c>rejected/certs</c>: refused certificates, to be trusted on the Certificates page.</item>
    /// </list>
    /// The files are read for each connection, so changes need no restart.
    /// </summary>
    public sealed class DeviceCertificateStore
    {
        /// <summary>The oldest rejected certificates are removed beyond this number, as anybody can send new ones.</summary>
        internal const int MaxRejected = 50;

        private const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";
        private const string CommonName = "2.5.4.3";

        private static readonly string[] _certificateExtensions = [".der", ".crt", ".cer", ".pem"];

        private static readonly ConcurrentDictionary<string, DeviceCertificateStore> _opened = new(StringComparer.Ordinal);

        private readonly object _rejectedLock = new();

        private DeviceCertificateStore(string name, string title, string allowUntrustedVariable)
        {
            Name = name;
            Title = title;
            AllowUntrustedVariable = allowUntrustedVariable;
        }

        /// <summary>The stores opened by the protocol drivers, shown on the Certificates page.</summary>
        public static IReadOnlyList<DeviceCertificateStore> Opened => _opened.Values.OrderBy(s => s.Title, StringComparer.Ordinal).ToList();

        public string Name { get; }

        public string Title { get; }

        /// <summary>The environment variable that turns the check off when set to <c>1</c> or <c>true</c>.</summary>
        public string AllowUntrustedVariable { get; }

        public bool AllowsUntrusted
        {
            get
            {
                string value = Environment.GetEnvironmentVariable(AllowUntrustedVariable)?.Trim();
                return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        public string TrustedDirectory => GetDirectory("trusted", "certs");

        public string IssuerDirectory => GetDirectory("issuer", "certs");

        public string RevocationDirectory => GetDirectory("issuer", "crl");

        public string RejectedDirectory => GetDirectory("rejected", "certs");

        /// <summary>
        /// Optional file with the common name in the certificate of each device whose ID is a different
        /// one: <c>{ "&lt;ID&gt;": "&lt;common name&gt;" }</c>.
        /// </summary>
        public string NamesFile => Path.Combine(Directory.GetCurrentDirectory(), "settings", $"{Name}-certificate-names.json");

        /// <summary>Opens the store of a driver, creating its folders if needed.</summary>
        public static DeviceCertificateStore Open(string name, string title, string allowUntrustedVariable)
        {
            if (_opened.TryGetValue(name, out DeviceCertificateStore opened))
            {
                return opened;
            }

            DeviceCertificateStore store = _opened.GetOrAdd(name, new DeviceCertificateStore(name, title, allowUntrustedVariable));

            try
            {
                Directory.CreateDirectory(store.TrustedDirectory);
                Directory.CreateDirectory(store.IssuerDirectory);
                Directory.CreateDirectory(store.RevocationDirectory);
                Directory.CreateDirectory(store.RejectedDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Logger.Error(ex, "Could not create the certificate folders of {Title}.", title);
            }

            if (store.AllowsUntrusted)
            {
                Log.Logger.Warning(
                    "{Variable} is set: {Title} are accepted with ANY certificate and under any name. Trust their certificates on the Certificates page, then remove the setting.",
                    allowUntrustedVariable,
                    title);
            }

            return store;
        }

        /// <summary>
        /// Whether a device may connect with this certificate. One that could be trusted is kept in
        /// the rejected folder when it is not.
        /// </summary>
        /// <param name="certificate">The certificate of the device.</param>
        /// <param name="presented">Further certificates the device sent, used to find its issuer but not trusted.</param>
        public bool Accept(X509Certificate2 certificate, X509Certificate2Collection presented = null)
        {
            ArgumentNullException.ThrowIfNull(certificate);

            string problem;
            try
            {
                problem = FindProblem(certificate, presented, out bool canBeTrusted);

                if (canBeTrusted)
                {
                    SaveRejected(certificate);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                problem = "it could not be checked: " + ex.Message;
            }

            if (problem == null)
            {
                return true;
            }

            bool accept = AllowsUntrusted;
            Log.Logger.Warning(
                "{Action} certificate [{Subject}] with thumbprint {Thumbprint} from {Title}: {Problem}",
                accept ? "Accepting untrusted" : "Rejecting",
                certificate.Subject,
                certificate.Thumbprint,
                Title,
                problem);

            return accept;
        }

        /// <summary>
        /// Whether the owner of the certificate may connect under this ID. A device chooses its ID
        /// itself, so without this check any trusted device could pose as another one.
        /// </summary>
        /// <param name="certificate">The certificate of the device, or null if it presented none.</param>
        /// <param name="id">The ID the device connects with.</param>
        /// <param name="comparer">Compares IDs; by default their case is ignored.</param>
        public bool AllowsName(X509Certificate2 certificate, string id, IEqualityComparer<string> comparer = null)
        {
            string problem = FindNameProblem(certificate, id, comparer ?? StringComparer.OrdinalIgnoreCase);
            if (problem == null)
            {
                return true;
            }

            bool allow = AllowsUntrusted;
            Log.Logger.Warning(
                "{Action} the ID '{Id}' for certificate [{Subject}] from {Title}: {Problem}",
                allow ? "Accepting" : "Rejecting",
                id,
                certificate?.Subject,
                Title,
                problem);

            return allow;
        }

        private string FindNameProblem(X509Certificate2 certificate, string id, IEqualityComparer<string> comparer)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return "the ID is empty.";
            }

            if (certificate == null)
            {
                return "the device presented no certificate.";
            }

            string commonName = GetCommonName(certificate);
            if (string.IsNullOrWhiteSpace(commonName))
            {
                return "the certificate must have exactly one common name (CN).";
            }

            string expected = id;
            try
            {
                if (File.Exists(NamesFile))
                {
                    Dictionary<string, string> names = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(NamesFile)) ?? [];
                    expected = names.FirstOrDefault(n => comparer.Equals(n.Key, id)).Value ?? id;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return $"{NamesFile} cannot be read: {ex.Message}";
            }

            return comparer.Equals(commonName, expected)
                ? null
                : $"the common name of the certificate must be '{expected}'. If the device uses another name in its certificate, add it to {NamesFile}.";
        }

        private static string GetCommonName(X509Certificate2 certificate)
        {
            List<string> names = certificate.SubjectName.EnumerateRelativeDistinguishedNames()
                .Where(n => !n.HasMultipleElements && (n.GetSingleElementType().Value == CommonName))
                .Select(n => n.GetSingleElementValue())
                .ToList();

            return names.Count == 1 ? names[0] : null;
        }

        internal static bool IsCertificateFile(string file) =>
            _certificateExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

        private string FindProblem(X509Certificate2 certificate, X509Certificate2Collection presented, out bool canBeTrusted)
        {
            canBeTrusted = false;

            DateTime now = DateTime.Now;
            if ((now < certificate.NotBefore) || (now > certificate.NotAfter))
            {
                return $"it is only valid from {certificate.NotBefore.ToUniversalTime():u} to {certificate.NotAfter.ToUniversalTime():u}.";
            }

            X509Certificate2Collection issuers = LoadCertificates(IssuerDirectory);
            X509Certificate2Collection trusted = LoadCertificates(TrustedDirectory);

            try
            {
                using X509Chain chain = new();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(issuers.Where(IsSelfIssued).ToArray());
                chain.ChainPolicy.ExtraStore.AddRange(issuers);
                chain.ChainPolicy.ExtraStore.AddRange(presented ?? []);
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthentication));

                // Nothing named in an untrusted certificate is contacted. Revocation is checked below
                // against the local lists.
                chain.ChainPolicy.DisableCertificateDownloads = true;
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;

                // Whether the issuer is known is decided by FindIssuer, which also accepts an
                // intermediate CA whose root is not in the store.
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;

                int issuer = chain.Build(certificate) ? FindIssuer(chain, issuers) : 0;
                if (issuer > 0)
                {
                    return FindRevocation(chain, issuer);
                }

                if (Contains(trusted, certificate))
                {
                    return null;
                }

                canBeTrusted = true;
                string status = string.Join(", ", chain.ChainStatus.Select(s => s.Status).Distinct());
                return $"it is neither trusted nor issued by a trusted CA ({(status.Length > 0 ? status : "UntrustedRoot")}). Trust it on the Certificates page, or add its CA to {IssuerDirectory}.";
            }
            finally
            {
                foreach (X509Certificate2 loaded in issuers.Concat(trusted))
                {
                    loaded.Dispose();
                }
            }
        }

        /// <summary>Returns the position of the first trusted CA in the chain, or 0 if there is none.</summary>
        private static int FindIssuer(X509Chain chain, X509Certificate2Collection issuers)
        {
            for (int i = 1; i < chain.ChainElements.Count; i++)
            {
                X509Certificate2 element = chain.ChainElements[i].Certificate;

                if (!element.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority))
                {
                    return 0;
                }

                if (Contains(issuers, element))
                {
                    return i;
                }
            }

            return 0;
        }

        /// <summary>
        /// Checks each certificate below the trusted CA against the revocation lists of its issuer.
        /// An outdated list still applies, as a missing one would.
        /// </summary>
        private string FindRevocation(X509Chain chain, int issuer)
        {
            if (!Directory.Exists(RevocationDirectory))
            {
                return null;
            }

            foreach (string file in Directory.EnumerateFiles(RevocationDirectory))
            {
                try
                {
                    X509CRL list = new(ReadRevocationList(file));

                    for (int i = 0; i < issuer; i++)
                    {
                        using Certificate signer = Certificate.FromRawData(chain.ChainElements[i + 1].Certificate.RawData);
                        using Certificate certificate = Certificate.FromRawData(chain.ChainElements[i].Certificate.RawData);

                        if ((list.IssuerName.Name != signer.SubjectName.Name) || !list.VerifySignature(signer, false))
                        {
                            continue;
                        }

                        if (list.IsRevoked(certificate))
                        {
                            return $"[{certificate.Subject}] was revoked by its CA.";
                        }

                        if ((list.NextUpdate > DateTime.MinValue) && (list.NextUpdate < DateTime.UtcNow))
                        {
                            Log.Logger.Warning("The revocation list {File} is outdated since {NextUpdate}. Replace it with a current one.", file, list.NextUpdate);
                        }
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // It may revoke this very certificate, so it must not be skipped.
                    return $"the revocation list {file} cannot be read: {ex.Message}";
                }
            }

            return null;
        }

        private static byte[] ReadRevocationList(string file)
        {
            byte[] content = File.ReadAllBytes(file);
            string text = Encoding.ASCII.GetString(content);

            return PemEncoding.TryFind(text, out PemFields pem) && (text[pem.Label] == "X509 CRL")
                ? Convert.FromBase64String(text[pem.Base64Data])
                : content;
        }

        private void SaveRejected(X509Certificate2 certificate)
        {
            lock (_rejectedLock)
            {
                try
                {
                    Directory.CreateDirectory(RejectedDirectory);
                    File.WriteAllBytes(Path.Combine(RejectedDirectory, certificate.Thumbprint + ".der"), certificate.RawData);

                    foreach (FileInfo old in new DirectoryInfo(RejectedDirectory).EnumerateFiles()
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .Skip(MaxRejected)
                        .ToList())
                    {
                        old.Delete();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Logger.Error(ex, "Could not save the rejected certificate {Thumbprint} to {Directory}.", certificate.Thumbprint, RejectedDirectory);
                }
            }
        }

        private static X509Certificate2Collection LoadCertificates(string directory)
        {
            X509Certificate2Collection certificates = [];
            if (!Directory.Exists(directory))
            {
                return certificates;
            }

            foreach (string file in Directory.EnumerateFiles(directory).Where(IsCertificateFile))
            {
                try
                {
                    certificates.Add(X509CertificateLoader.LoadCertificateFromFile(file));
                }
                catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
                {
                    Log.Logger.Warning("Ignoring the certificate file {File}, which cannot be read: {Message}", file, ex.Message);
                }
            }

            return certificates;
        }

        private static bool IsSelfIssued(X509Certificate2 certificate) =>
            certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);

        private static bool Contains(X509Certificate2Collection certificates, X509Certificate2 certificate) =>
            certificates.Any(c => c.RawDataMemory.Span.SequenceEqual(certificate.RawDataMemory.Span));

        private string GetDirectory(string store, string content) =>
            Path.Combine(Directory.GetCurrentDirectory(), "pki", Name, store, content);
    }
}
