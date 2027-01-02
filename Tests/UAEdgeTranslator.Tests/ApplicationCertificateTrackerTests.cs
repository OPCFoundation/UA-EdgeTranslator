namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua;
    using Opc.Ua.Security.Certificates;
    using System;
    using System.IO;
    using System.Threading.Tasks;
    using Xunit;

    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class ApplicationCertificateTrackerTests : IDisposable
    {
        private const string Subject = "CN=Tracker, O=Test";

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "tracker-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        [Fact]
        public async Task A_client_finds_its_certificate_after_it_was_replaced()
        {
            SecurityConfiguration configuration = Configuration();
            using Certificate first = await StoreNewCertificateAsync();
            configuration.ApplicationCertificates[0].Thumbprint = first.Thumbprint;

            using (ICertificateStore store = CertificateIdentifierResolver.OpenStore(configuration.ApplicationCertificates[0], Program.Telemetry))
            {
                await store.DeleteAsync(first.Thumbprint);
            }

            using Certificate second = await StoreNewCertificateAsync();
            Assert.Null(await FindAsync(configuration));

            new ApplicationCertificateTracker(configuration).OnNext(Replaced(first, second));

            using Certificate found = await FindAsync(configuration);
            Assert.Equal(second.Thumbprint, found.Thumbprint);
            Assert.True(found.HasPrivateKey);
        }

        [Fact]
        public async Task Other_changes_leave_the_configured_certificate_alone()
        {
            SecurityConfiguration configuration = Configuration();
            using Certificate certificate = await StoreNewCertificateAsync();
            CertificateIdentifier identifier = configuration.ApplicationCertificates[0];
            identifier.Thumbprint = "configured";
            ApplicationCertificateTracker tracker = new(configuration);

            tracker.OnNext(null);
            tracker.OnNext(Replaced(certificate, null));
            tracker.OnNext(Replaced(null, certificate) with { Kind = CertificateChangeKind.TrustListUpdated });
            tracker.OnNext(Replaced(null, certificate) with { CertificateType = ObjectTypeIds.EccNistP256ApplicationCertificateType });
            tracker.OnError(new InvalidOperationException());
            tracker.OnCompleted();

            Assert.Equal("configured", identifier.Thumbprint);
        }

        [Fact]
        public void Nothing_is_followed_without_a_certificate_manager()
        {
            Assert.Null(ApplicationCertificateTracker.Follow(null));
            Assert.Null(ApplicationCertificateTracker.Follow(new ApplicationConfiguration(Program.Telemetry)));
        }

        private static CertificateChangeEvent Replaced(Certificate oldCertificate, Certificate newCertificate) => new(
            CertificateChangeKind.ApplicationCertificateUpdated,
            TrustListIdentifier.Peers,
            ObjectTypeIds.RsaSha256ApplicationCertificateType,
            oldCertificate,
            newCertificate,
            null);

        private static Task<Certificate> FindAsync(SecurityConfiguration configuration) =>
            configuration.FindApplicationCertificateAsync(SecurityPolicies.Basic256Sha256, true, Program.Telemetry);

        private SecurityConfiguration Configuration() => new()
        {
            ApplicationCertificates =
            [
                new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = _directory,
                    SubjectName = Subject,
                    CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType
                }
            ]
        };

        private async Task<Certificate> StoreNewCertificateAsync()
        {
            Certificate certificate = CertificateBuilder.Create(Subject).SetRSAKeySize(2048).CreateForRSA();
            using ICertificateStore store = CertificateIdentifierResolver.OpenStore(
                new CertificateIdentifier { StoreType = CertificateStoreType.Directory, StorePath = _directory }, Program.Telemetry);
            await store.AddAsync(certificate);
            return certificate;
        }
    }
}