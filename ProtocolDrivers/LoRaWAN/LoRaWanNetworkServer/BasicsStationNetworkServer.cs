// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace LoRaWan.NetworkServer.BasicsStation
{
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.AspNetCore.Server.Kestrel.Https;
    using Microsoft.Extensions.DependencyInjection;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Security.Certificates;
    using System;
    using System.IO;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading;
    using System.Threading.Tasks;

    public static class BasicsStationNetworkServer
    {
        internal const int LnsSecurePort = 5001;
        internal const int LnsPort = 5000;

        public static async Task RunServerAsync()
        {
            // The driver is loaded before the OPC UA server starts, but the TLS certificate
            // below is derived from the OPC UA application certificate.
            await Program.ServerStarted.ConfigureAwait(false);

            bool secureComms = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISABLE_TLS"));
            X509Certificate2 opcuaCert = secureComms
                ? await TlsServerCertificates.GetApplicationCertificateAsync(Program.App.ApplicationConfiguration).ConfigureAwait(false)
                : null;

            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<BasicsStationNetworkServerStartup>();

            builder.WebHost
                .UseUrls(secureComms ? [FormattableString.Invariant($"https://0.0.0.0:{LnsSecurePort}")]
                                     : [FormattableString.Invariant($"http://0.0.0.0:{LnsPort}")])
                .UseKestrel(config =>
                {
                    // Only counts connections that are not a WebSocket yet, so that idle ones cannot add up either.
                    config.Limits.MaxConcurrentConnections = DeviceConnectionLimit.GetMaxConnections(WebsocketJsonMiddlewareLoRaWAN.MaxConnectionsVariable);

                    if (secureComms)
                    {
                        DeviceCertificateStore store = StationCertificates.OpenStore();
                        config.ConfigureHttpsDefaults(https => ConfigureHttpsSettings(store, opcuaCert, https));
                    }
                });


            var preBuildStartup = new BasicsStationNetworkServerStartup();
            preBuildStartup.ConfigureServices(builder.Services);

            var webHost = builder.Build();

            var startup = webHost.Services.GetRequiredService<BasicsStationNetworkServerStartup>();
            startup.Configure(webHost);

            try
            {
                await webHost.RunAsync().ConfigureAwait(false);
            }
            finally
            {
                await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
        }

        internal static void ConfigureHttpsSettings(DeviceCertificateStore store, X509Certificate2 opcuaCert, HttpsConnectionAdapterOptions https)
        {
            if (File.Exists(Path.Combine("pki/own/private", $"UAEdgeTranslator-with-san.pfx")))
            {
                https.ServerCertificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine("pki/own/private", $"UAEdgeTranslator-with-san.pfx"), string.Empty);
            }
            else
            {
                // create a new X.509 certificate for LoRaWAN Network Server, based on the OPC UA application certificate, but set the certificate alternate name to the gateway ID
                https.ServerCertificate = TlsServerCertificates.ToX509CertificateWithPrivateKey(
                    DefaultCertificateFactory.Instance.CreateCertificate(opcuaCert.Subject)
                    .AddExtension(new X509SubjectAltNameExtension("urn:UAEdgeTranslator", ["UAEdgeTranslator"]))
                    .SetNotBefore(DateTime.Today.AddDays(-1))
                    .SetLifeTime(12)
                    .SetHashAlgorithm(X509Utils.GetRSAHashAlgorithmName(2048))
                    .SetCAConstraint()
                    .SetRSAKeySize(2048)
                    .CreateForRSA());

                byte[] bytes = https.ServerCertificate.Export(X509ContentType.Cert);
                string base64 = Convert.ToBase64String(bytes);

                string pem = "-----BEGIN CERTIFICATE-----\n";
                for (int i = 0; i < base64.Length; i += 64)
                {
                    pem += base64.Substring(i, Math.Min(64, base64.Length - i)) + "\n";
                }
                pem += "-----END CERTIFICATE-----\n";

                File.WriteAllText(Path.Combine("pki/own/private", $"UAEdgeTranslator-with-san.pem"), pem);
                File.WriteAllBytes(Path.Combine("pki/own/private", $"UAEdgeTranslator-with-san.pfx"), https.ServerCertificate.Export(X509ContentType.Pfx, string.Empty));
            }

            // Gateways that were set up for an earlier version may have no certificate at all, so they
            // can only connect without one while the check is turned off.
            https.ClientCertificateMode = store.AllowsUntrusted ? ClientCertificateMode.AllowCertificate : ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation = (certificate, chain, _) => store.Accept(certificate, chain?.ChainPolicy.ExtraStore);
        }
    }
}
