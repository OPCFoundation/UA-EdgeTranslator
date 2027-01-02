namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua;
    using Opc.Ua.Security.Certificates;
    using Serilog;
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Points the configured application certificates at the certificate a GDS has pushed.
    /// </summary>
    /// <remarks>
    /// At startup the SDK notes the thumbprint of the certificate it found in the configured
    /// identifiers. A push replaces the certificate, but not that thumbprint, and OPC UA client
    /// sessions look their certificate up by it: without this, none could be opened any more
    /// ("ApplicationCertificate for the security profile ... cannot be found") until a restart.
    /// </remarks>
    internal sealed class ApplicationCertificateTracker : IObserver<CertificateChangeEvent>
    {
        private readonly SecurityConfiguration _configuration;

        internal ApplicationCertificateTracker(SecurityConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            _configuration = configuration;
        }

        /// <summary>Follows the certificate changes of a running server until the result is disposed.</summary>
        internal static IDisposable Follow(ApplicationConfiguration configuration)
        {
            return configuration?.CertificateManager?.CertificateChanges.Subscribe(
                new ApplicationCertificateTracker(configuration.SecurityConfiguration));
        }

        public void OnNext(CertificateChangeEvent value)
        {
            if (value?.Kind != CertificateChangeKind.ApplicationCertificateUpdated || value.NewCertificate == null)
            {
                return;
            }

            List<CertificateIdentifier> identifiers = [.. _configuration.ApplicationCertificates];
            if (_configuration.ApplicationCertificate != null)
            {
                identifiers.Add(_configuration.ApplicationCertificate);
            }

            foreach (CertificateIdentifier identifier in identifiers)
            {
                if (identifier.CertificateType.IsNull || identifier.CertificateType == (value.CertificateType ?? NodeId.Null))
                {
                    identifier.Thumbprint = value.NewCertificate.Thumbprint;
                }
            }

            Log.Logger.Information(
                "The application certificate was replaced, new OPC UA sessions use [{Subject}] [{Thumbprint}], valid until {NotAfter:u}.",
                value.NewCertificate.Subject, value.NewCertificate.Thumbprint, value.NewCertificate.NotAfter.ToUniversalTime());
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}