namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using Xunit;

    /// <summary>Which device certificates a <see cref="DeviceCertificateStore"/> accepts.</summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class DeviceCertificateStoreTests : IDisposable
    {
        private const string AllowUntrusted = "TEST_DEVICES_ALLOW_UNTRUSTED";

        private readonly TestWorkingDirectory _directory = new();
        private readonly DeviceCertificateStore _store = DeviceCertificateStore.Open("test-devices", "Test devices", AllowUntrusted);

        public DeviceCertificateStoreTests()
        {
            // The store is created once per process, but the working directory once per test.
            Directory.CreateDirectory(_store.TrustedDirectory);
            Directory.CreateDirectory(_store.IssuerDirectory);
            Directory.CreateDirectory(_store.RevocationDirectory);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(AllowUntrusted, null);
            _directory.Dispose();
        }

        [Fact]
        public void An_unknown_certificate_is_rejected_and_kept_without_its_key()
        {
            using X509Certificate2 device = TestCertificates.Create("CN=Device");

            Assert.False(_store.Accept(device));

            string file = Assert.Single(Directory.GetFiles(_store.RejectedDirectory));
            Assert.Equal(device.Thumbprint + ".der", Path.GetFileName(file));
            Assert.Equal(device.RawData, File.ReadAllBytes(file));
        }

        [Fact]
        public void A_trusted_certificate_is_accepted()
        {
            using X509Certificate2 device = TestCertificates.Create("CN=Device");
            using X509Certificate2 impostor = TestCertificates.Create("CN=Device");
            Save(_store.TrustedDirectory, device);

            Assert.True(_store.Accept(device));
            Assert.False(_store.Accept(impostor));
        }

        [Theory]
        [InlineData(-10, -1)]
        [InlineData(1, 10)]
        public void A_certificate_outside_its_validity_is_rejected_even_if_trusted(int from, int to)
        {
            using X509Certificate2 device = TestCertificates.Create("CN=Device", validFromDays: from, validToDays: to);
            Save(_store.TrustedDirectory, device);

            Assert.False(_store.Accept(device));

            // Trusting it would not help, so it is not offered.
            Assert.False(Directory.Exists(_store.RejectedDirectory) && Directory.EnumerateFiles(_store.RejectedDirectory).Any());
        }

        [Fact]
        public void A_trusted_device_cannot_issue_certificates_for_others()
        {
            using X509Certificate2 device = TestCertificates.Create("CN=Device", isCa: true);
            using X509Certificate2 other = TestCertificates.Create("CN=Other", device);
            Save(_store.TrustedDirectory, device);

            Assert.True(_store.Accept(device));
            Assert.False(_store.Accept(other, [device]));
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData(TestCertificates.ClientAuthentication, true)]
        [InlineData(TestCertificates.ServerAuthentication, false)]
        public void A_certificate_of_a_trusted_ca_is_accepted_for_client_authentication(string usage, bool accepted)
        {
            using X509Certificate2 ca = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 device = TestCertificates.Create("CN=Device", ca, usage: usage);
            File.WriteAllText(Path.Combine(_store.IssuerDirectory, "ca.pem"), ca.ExportCertificatePem());

            Assert.Equal(accepted, _store.Accept(device));
        }

        [Fact]
        public void A_certificate_that_only_claims_to_be_of_a_trusted_ca_is_rejected()
        {
            using X509Certificate2 ca = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 fake = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 device = TestCertificates.Create("CN=Device", fake);
            Save(_store.IssuerDirectory, ca);

            Assert.False(_store.Accept(device));
            Assert.False(_store.Accept(device, [fake]));
        }

        [Fact]
        public void A_certificate_in_the_issuer_folder_that_is_no_ca_cannot_issue()
        {
            using X509Certificate2 noCa = TestCertificates.Create("CN=Not a CA");
            using X509Certificate2 device = TestCertificates.Create("CN=Device", noCa);
            Save(_store.IssuerDirectory, noCa);

            Assert.False(_store.Accept(device));
            Assert.False(_store.Accept(noCa));
        }

        [Fact]
        public void An_intermediate_sent_by_the_device_is_used_but_not_trusted()
        {
            using X509Certificate2 root = TestCertificates.Create("CN=Root", isCa: true);
            using X509Certificate2 intermediate = TestCertificates.Create("CN=Intermediate", root, isCa: true);
            using X509Certificate2 device = TestCertificates.Create("CN=Device", intermediate);

            Assert.False(_store.Accept(device, [intermediate, root]));

            Save(_store.IssuerDirectory, root);

            Assert.False(_store.Accept(device));
            Assert.True(_store.Accept(device, [intermediate]));
        }

        [Fact]
        public void An_intermediate_can_be_trusted_without_its_root()
        {
            using X509Certificate2 root = TestCertificates.Create("CN=Root", isCa: true);
            using X509Certificate2 intermediate = TestCertificates.Create("CN=Intermediate", root, isCa: true);
            using X509Certificate2 fake = TestCertificates.Create("CN=Intermediate", isCa: true);
            using X509Certificate2 device = TestCertificates.Create("CN=Device", intermediate);
            using X509Certificate2 sibling = TestCertificates.Create("CN=Sibling", root);
            using X509Certificate2 forged = TestCertificates.Create("CN=Forged", fake);
            Save(_store.IssuerDirectory, intermediate);

            Assert.True(_store.Accept(device));
            Assert.True(_store.Accept(device, [root]));
            Assert.False(_store.Accept(sibling, [root]));
            Assert.False(_store.Accept(forged));
        }

        [Theory]
        [InlineData(false, 10)]
        [InlineData(true, 10)]
        [InlineData(false, -5)]
        public void A_revoked_certificate_is_rejected_even_if_trusted(bool pem, int nextUpdateDays)
        {
            using X509Certificate2 ca = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 revoked = TestCertificates.Create("CN=Revoked", ca);
            using X509Certificate2 device = TestCertificates.Create("CN=Device", ca);
            Save(_store.IssuerDirectory, ca);
            Save(_store.TrustedDirectory, revoked);
            Assert.True(_store.Accept(revoked));

            byte[] list = TestCertificates.CreateRevocationList(ca, revoked, nextUpdateDays);
            File.WriteAllBytes(
                Path.Combine(_store.RevocationDirectory, "ca.crl"),
                pem ? System.Text.Encoding.ASCII.GetBytes(PemEncoding.WriteString("X509 CRL", list)) : list);

            Assert.False(_store.Accept(revoked));
            Assert.True(_store.Accept(device));
        }

        [Fact]
        public void A_revoked_intermediate_cannot_issue()
        {
            using X509Certificate2 root = TestCertificates.Create("CN=Root", isCa: true);
            using X509Certificate2 intermediate = TestCertificates.Create("CN=Intermediate", root, isCa: true);
            using X509Certificate2 device = TestCertificates.Create("CN=Device", intermediate);
            Save(_store.IssuerDirectory, root);
            File.WriteAllBytes(Path.Combine(_store.RevocationDirectory, "root.crl"), TestCertificates.CreateRevocationList(root, intermediate));

            Assert.False(_store.Accept(device, [intermediate]));
        }

        [Fact]
        public void A_revocation_list_that_is_not_from_the_ca_is_ignored()
        {
            using X509Certificate2 ca = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 fake = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 other = TestCertificates.Create("CN=Other CA", isCa: true);
            using X509Certificate2 device = TestCertificates.Create("CN=Device", ca);
            Save(_store.IssuerDirectory, ca);
            File.WriteAllBytes(Path.Combine(_store.RevocationDirectory, "fake.crl"), TestCertificates.CreateRevocationList(fake, device));
            File.WriteAllBytes(Path.Combine(_store.RevocationDirectory, "other.crl"), TestCertificates.CreateRevocationList(other, device));

            Assert.True(_store.Accept(device));
        }

        [Fact]
        public void An_unreadable_revocation_list_blocks_the_certificates_of_a_ca()
        {
            using X509Certificate2 ca = TestCertificates.Create("CN=CA", isCa: true);
            using X509Certificate2 issued = TestCertificates.Create("CN=Issued", ca);
            using X509Certificate2 trusted = TestCertificates.Create("CN=Trusted");
            Save(_store.IssuerDirectory, ca);
            Save(_store.TrustedDirectory, trusted);
            File.WriteAllText(Path.Combine(_store.RevocationDirectory, "broken.crl"), "not a list");

            Assert.False(_store.Accept(issued));
            Assert.True(_store.Accept(trusted));
        }

        [Fact]
        public void Unreadable_certificate_files_are_ignored()
        {
            using X509Certificate2 device = TestCertificates.Create("CN=Device");
            File.WriteAllText(Path.Combine(_store.TrustedDirectory, "broken.der"), "not a certificate");
            File.WriteAllText(Path.Combine(_store.TrustedDirectory, "notes.txt"), "not a certificate");
            Save(_store.TrustedDirectory, device);

            Assert.True(_store.Accept(device));
        }

        [Fact]
        public void Only_the_latest_rejected_certificates_are_kept()
        {
            Directory.CreateDirectory(_store.RejectedDirectory);
            for (int i = 0; i < DeviceCertificateStore.MaxRejected; i++)
            {
                string file = Path.Combine(_store.RejectedDirectory, $"{i}.der");
                File.WriteAllText(file, "old");
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1 - i));
            }

            using X509Certificate2 device = TestCertificates.Create("CN=Device");
            Assert.False(_store.Accept(device));

            string[] files = Directory.GetFiles(_store.RejectedDirectory).Select(Path.GetFileNameWithoutExtension).ToArray();
            Assert.Equal(DeviceCertificateStore.MaxRejected, files.Length);
            Assert.Contains(device.Thumbprint, files);
            Assert.DoesNotContain($"{DeviceCertificateStore.MaxRejected - 1}", files);
        }

        [Theory]
        [InlineData("1", true)]
        [InlineData("true", true)]
        [InlineData("0", false)]
        [InlineData("false", false)]
        [InlineData("", false)]
        public void The_check_is_only_turned_off_explicitly(string value, bool off)
        {
            Environment.SetEnvironmentVariable(AllowUntrusted, value);
            using X509Certificate2 device = TestCertificates.Create("CN=Device");

            Assert.Equal(off, _store.AllowsUntrusted);
            Assert.Equal(off, _store.Accept(device));

            // It is still listed, so that it can be trusted before the check is turned on again.
            Assert.Single(Directory.GetFiles(_store.RejectedDirectory));
        }

        [Fact]
        public void Opening_a_store_creates_its_folders_and_lists_it()
        {
            string name = "test-" + Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable(AllowUntrusted, "1");

            DeviceCertificateStore store = DeviceCertificateStore.Open(name, "Other devices", AllowUntrusted);

            Assert.Same(store, DeviceCertificateStore.Open(name, "Other devices", AllowUntrusted));
            Assert.Contains(store, DeviceCertificateStore.Opened);
            Assert.All([store.TrustedDirectory, store.IssuerDirectory, store.RevocationDirectory, store.RejectedDirectory], d => Assert.True(Directory.Exists(d)));
        }

        private static void Save(string directory, X509Certificate2 certificate) =>
            File.WriteAllBytes(Path.Combine(directory, certificate.Thumbprint + ".der"), certificate.RawData);
    }
}
