
namespace OCPPCentralSystem
{
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.AspNetCore.Server.Kestrel.Https;
    using Microsoft.Extensions.DependencyInjection;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading.Tasks;

    public static class CentralSystemServer
    {
        public static async Task RunServerAsync()
        {
            // The driver is loaded before the OPC UA server starts, but the TLS certificate
            // below is the OPC UA application certificate.
            await Program.ServerStarted.ConfigureAwait(false);

            bool secureComms = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISABLE_TLS"));
            X509Certificate2 serverCertificate = secureComms
                ? await TlsServerCertificates.GetApplicationCertificateAsync(Program.App.ApplicationConfiguration).ConfigureAwait(false)
                : null;

            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<OCPPStartup>();

            builder.WebHost
                .UseUrls(secureComms ? [FormattableString.Invariant($"https://0.0.0.0:19521")]
                                     : [FormattableString.Invariant($"http://0.0.0.0:19520")])
                .UseKestrel(config =>
                {
                    // Only counts connections that are not a WebSocket yet, so that idle ones cannot add up either.
                    config.Limits.MaxConcurrentConnections = DeviceConnectionLimit.GetMaxConnections(WebsocketJsonMiddlewareOCPP.MaxConnectionsVariable);

                    if (secureComms)
                    {
                        DeviceCertificateStore store = ChargePointCertificates.OpenStore();
                        config.ConfigureHttpsDefaults(https => ConfigureHttpsSettings(store, serverCertificate, https));
                    }
                });

            var preBuildStartup = new OCPPStartup(builder.Configuration);
            preBuildStartup.ConfigureServices(builder.Services);

            var webHost = builder.Build();

            var startup = webHost.Services.GetRequiredService<OCPPStartup>();
            startup.Configure(webHost, webHost.Environment);

            try
            {
                await webHost.RunAsync().ConfigureAwait(false);
            }
            finally
            {
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        internal static void ConfigureHttpsSettings(DeviceCertificateStore store, X509Certificate2 serverCertificate, HttpsConnectionAdapterOptions https)
        {
            https.ServerCertificate = serverCertificate;
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation = (certificate, chain, _) => store.Accept(certificate, chain?.ChainPolicy.ExtraStore);
        }
    }
}
