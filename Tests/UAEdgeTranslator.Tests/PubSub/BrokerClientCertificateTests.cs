namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using Opc.Ua.Edge.Translator.Tests.Integration;
    using System;
    using System.IO;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading.Tasks;
    using Xunit;

    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class BrokerClientCertificateTests
    {
        internal static byte[] CreatePkcs12(string password, bool withPrivateKey = true)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=broker client", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            if (withPrivateKey)
            {
                return certificate.Export(X509ContentType.Pkcs12, password);
            }

            using X509Certificate2 publicPart = X509CertificateLoader.LoadCertificate(certificate.RawData);
            return publicPart.Export(X509ContentType.Pkcs12, password);
        }

        [Fact]
        public async Task An_uploaded_certificate_can_be_used()
        {
            await using var fixture = new OpcUaServerFixture();
            Assert.Null(BrokerClientCertificate.GetSubject());
            await Assert.ThrowsAsync<FileNotFoundException>(() => BrokerClientCertificate.LoadAsync(true, null, null));

            Assert.Equal("CN=broker client", await BrokerClientCertificate.SaveAsync(CreatePkcs12("secret"), "secret"));

            Assert.Equal("CN=broker client", BrokerClientCertificate.GetSubject());
            using X509Certificate2 loaded = await BrokerClientCertificate.LoadAsync(true, null, null);
            Assert.Equal("CN=broker client", loaded.Subject);
            Assert.True(loaded.HasPrivateKey);

            // A file that cannot be used leaves the current certificate alone.
            await Assert.ThrowsAnyAsync<CryptographicException>(() => BrokerClientCertificate.SaveAsync(CreatePkcs12("secret"), "wrong"));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => BrokerClientCertificate.SaveAsync(CreatePkcs12("secret", withPrivateKey: false), "secret"));
            Assert.Equal("CN=broker client", BrokerClientCertificate.GetSubject());

            await File.WriteAllTextAsync(BrokerClientCertificate.FilePath, "broken");
            Assert.Null(BrokerClientCertificate.GetSubject());
        }

        [Fact]
        public async Task The_application_certificate_comes_with_its_private_key()
        {
            await using var fixture = new OpcUaServerFixture();

            using X509Certificate2 certificate = await BrokerClientCertificate.LoadAsync(false, fixture.App.ApplicationConfiguration, fixture.Telemetry);

            using RSA key = certificate.GetRSAPrivateKey();
            byte[] data = [1, 2, 3];
            byte[] signature = key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using RSA publicKey = certificate.GetRSAPublicKey();
            Assert.True(publicKey.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
    }
}
