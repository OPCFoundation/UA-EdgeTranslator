namespace Opc.Ua.Edge.Translator.Diagnostics
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Cloud;
    using Opc.Ua.Edge.Translator.Generation;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Threading;
using System.Threading.Tasks;

    /// <summary>
    /// Read-only provider that produces point-in-time snapshots for the
    /// diagnostics UI. It deliberately holds no state: every call re-reads the
    /// live OPC UA <see cref="ApplicationConfiguration"/>, the on-disk settings
    /// and pki folders, and the active <see cref="UANodeManager"/>, so the
    /// dashboard always reflects the current state of the running translator.
    /// All reads are defensive — a single bad file or driver must never throw
    /// the page.
    /// </summary>
    public sealed class DiagnosticsService
    {
        public ServerOverview GetServerOverview()
        {
            ApplicationConfiguration config = Program.App?.ApplicationConfiguration;
            IReadOnlyList<DeviceStatus> devices = GetConnectedDevices();
            bool provisioning = IsProvisioningMode(config?.SecurityConfiguration);

            ServerOverview overview = new()
            {
                ApplicationName = config?.ApplicationName ?? "UA Edge Translator",
                ApplicationUri = config?.ApplicationUri ?? string.Empty,
                ProductUri = config?.ProductUri ?? string.Empty,
                Version = GetVersion(),
                BuildNumber = GetBuildNumber(),
                Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                HostName = Environment.MachineName,
                Endpoints = GetEndpoints(config),
                DriverCount = SafeDriverCount(),
                DeviceCount = devices.Count,
                ConnectedDeviceCount = devices.Count(d => d.IsConnected),
                WoTFileCount = CountWoTFiles(),
                ProvisioningMode = provisioning,
                IgnoreProvisioningMode = IsIgnoreProvisioningModeSet(),
                TagAccessBlocked = provisioning && !IsIgnoreProvisioningModeSet(),
                Counters = GetTelemetryCounters()
            };

            try
            {
                using Process proc = Process.GetCurrentProcess();
                overview.StartTimeUtc = proc.StartTime.ToUniversalTime();
                overview.MemoryWorkingSetMB = (int)(proc.WorkingSet64 / (1024L * 1024L));
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to read process diagnostics.");
                overview.StartTimeUtc = DateTime.UtcNow;
            }

            return overview;
        }

        private static TelemetryCounters GetTelemetryCounters()
        {
            ConsoleTelemetry telemetry = Program.Telemetry;
            if (telemetry == null)
            {
                return new TelemetryCounters(0, 0, 0, 0, 0, 0);
            }

            return new TelemetryCounters(
                telemetry.TagReadCount,
                telemetry.TagReadErrorCount,
                telemetry.TagWriteCount,
                telemetry.TagWriteErrorCount,
                telemetry.AssetReconnectCount,
                telemetry.AssetReconnectFailureCount);
        }

        /// <summary>
        /// True when asset-tag reads and writes are currently blocked: the server is in
        /// provisioning mode and the IGNORE_PROVISIONING_MODE escape hatch is unset. This
        /// mirrors the gate enforced by UANodeManager.OnReadValue / OnWriteValue.
        /// </summary>
        public bool IsTagAccessBlocked()
        {
            ApplicationConfiguration config = Program.App?.ApplicationConfiguration;
            return IsProvisioningMode(config?.SecurityConfiguration) && !IsIgnoreProvisioningModeSet();
        }

        public OpcUaSettingsInfo GetOpcUaSettings()
        {
            ApplicationConfiguration config = Program.App?.ApplicationConfiguration;
            if (config == null)
            {
                return new OpcUaSettingsInfo();
            }

            ServerConfiguration server = config.ServerConfiguration;
            SecurityConfiguration security = config.SecurityConfiguration;
            TransportQuotas quotas = config.TransportQuotas;

            List<SecurityPolicyInfo> policies = new();
            if (server?.SecurityPolicies != null)
            {
                foreach (ServerSecurityPolicy policy in server.SecurityPolicies)
                {
                    policies.Add(new SecurityPolicyInfo(policy.SecurityMode.ToString(), ShortPolicy(policy.SecurityPolicyUri)));
                }
            }

            List<string> tokenPolicies = new();
            if (server?.UserTokenPolicies != null)
            {
                foreach (UserTokenPolicy token in server.UserTokenPolicies)
                {
                    tokenPolicies.Add(token.TokenType.ToString());
                }
            }

            List<SettingItem> sessionLimits = new();
            if (server != null)
            {
                sessionLimits.Add(new SettingItem("Max session count", Num(server.MaxSessionCount)));
                sessionLimits.Add(new SettingItem("Min session timeout (ms)", Num(server.MinSessionTimeout)));
                sessionLimits.Add(new SettingItem("Max session timeout (ms)", Num(server.MaxSessionTimeout)));
                sessionLimits.Add(new SettingItem("Min request threads", Num(server.MinRequestThreadCount)));
                sessionLimits.Add(new SettingItem("Max request threads", Num(server.MaxRequestThreadCount)));
                sessionLimits.Add(new SettingItem("Max queued requests", Num(server.MaxQueuedRequestCount)));
                sessionLimits.Add(new SettingItem("Diagnostics enabled", server.DiagnosticsEnabled.ToString()));
            }

            List<SettingItem> transport = new();
            if (quotas != null)
            {
                transport.Add(new SettingItem("Operation timeout (ms)", Num(quotas.OperationTimeout)));
                transport.Add(new SettingItem("Max string length", Num(quotas.MaxStringLength)));
                transport.Add(new SettingItem("Max byte-string length", Num(quotas.MaxByteStringLength)));
                transport.Add(new SettingItem("Max array length", Num(quotas.MaxArrayLength)));
                transport.Add(new SettingItem("Max message size", Num(quotas.MaxMessageSize)));
                transport.Add(new SettingItem("Max buffer size", Num(quotas.MaxBufferSize)));
                transport.Add(new SettingItem("Channel lifetime (ms)", Num(quotas.ChannelLifetime)));
                transport.Add(new SettingItem("Security token lifetime (ms)", Num(quotas.SecurityTokenLifetime)));
            }

            List<SettingItem> securitySettings = new();
            if (security != null)
            {
                securitySettings.Add(new SettingItem("Auto-accept untrusted certs", security.AutoAcceptUntrustedCertificates.ToString()));
                securitySettings.Add(new SettingItem("Reject SHA-1 signed certs", security.RejectSHA1SignedCertificates.ToString()));
                securitySettings.Add(new SettingItem("Minimum certificate key size", Num(security.MinimumCertificateKeySize)));
                securitySettings.Add(new SettingItem("Application certificate subject", security.ApplicationCertificate?.SubjectName ?? string.Empty));
            }

            return new OpcUaSettingsInfo
            {
                ApplicationName = config.ApplicationName ?? string.Empty,
                ApplicationUri = config.ApplicationUri ?? string.Empty,
                ProductUri = config.ProductUri ?? string.Empty,
                ApplicationType = config.ApplicationType.ToString(),
                Endpoints = GetEndpoints(config),
                SecurityPolicies = policies,
                UserTokenPolicies = tokenPolicies,
                SessionLimits = sessionLimits,
                TransportQuotas = transport,
                SecuritySettings = securitySettings
            };
        }

        public IReadOnlyList<DeviceStatus> GetConnectedDevices()
        {
            UANodeManager manager = UANodeManager.Instance;
            if (manager == null)
            {
                return [];
            }

            Dictionary<string, string> protocols = new(StringComparer.OrdinalIgnoreCase);
            foreach (WoTFileInfo wot in GetWoTFiles())
            {
                string key = !string.IsNullOrEmpty(wot.Name)
                    ? wot.Name
                    : Path.GetFileNameWithoutExtension(wot.FileName);

                protocols[key] = ParseScheme(wot.Base);
            }

            List<DeviceStatus> result = new();
            foreach (ConnectedAssetInfo asset in manager.GetConnectedAssets())
            {
                string protocol = protocols.TryGetValue(asset.Name, out string scheme) ? scheme : "unknown";
                result.Add(new DeviceStatus(asset.Name, protocol, asset.Endpoint, asset.IsConnected, asset.TagCount));
            }

            return result.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Runs DiscoverAssets: the endpoints every protocol driver reports, after the
        /// endpoint policy. Empty when the server is not running.
        /// </summary>
        public async Task<IReadOnlyList<string>> DiscoverAssetsAsync()
        {
            UANodeManager manager = UANodeManager.Instance;
            return manager == null ? Array.Empty<string>() : await manager.DiscoverAssetEndpointsAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Runs CreateAssetForEndpoint. When the asset's driver cannot browse it (BadNotImplemented),
        /// <see cref="CreateAssetOutcome.BrowseNotSupported"/> is set and the error is the driver's reason.
        /// </summary>
        public async Task<CreateAssetOutcome> CreateAssetForEndpointAsync(string assetName, string endpoint)
        {
            UANodeManager manager = UANodeManager.Instance;
            if (manager == null)
            {
                return new CreateAssetOutcome("The OPC UA server is not running.", false);
            }

            try
            {
                ServiceResult result = await manager.CreateAssetForEndpointAsync(assetName, endpoint).ConfigureAwait(false);
                if (ServiceResult.IsGood(result))
                {
                    return CreateAssetOutcome.Created;
                }

                if (result.StatusCode == StatusCodes.BadNotImplemented)
                {
                    string reason = result.LocalizedText.Text;
                    return new CreateAssetOutcome(string.IsNullOrEmpty(reason) ? "The protocol driver cannot browse this asset." : reason, true);
                }

                return new CreateAssetOutcome(Describe(result), false);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Creating asset {AssetName} for {Endpoint} from the dashboard failed.", assetName, endpoint);
                return new CreateAssetOutcome(ex.Message, false);
            }
        }

        /// <summary>
        /// Generates the Thing Description of an asset its driver cannot browse; GitHub Copilot by default.
        /// </summary>
        public IThingDescriptionGenerator ThingDescriptionGenerator { get; set; } = new CopilotThingDescriptionGenerator();

        /// <summary>How long <see cref="QueryAssetIdentityAsync"/> waits for the asset to answer.</summary>
        public TimeSpan AssetIdentityTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Asks the driver of <paramref name="endpoint"/> for the make, model and version of the asset
        /// (<see cref="IProtocolDriver.GetAssetIdentityAsync"/>). Returns null when the endpoint policy rejects the
        /// endpoint, no driver handles it, the driver has no such query, the asset reports nothing, does not answer
        /// within <see cref="AssetIdentityTimeout"/> or the query fails; failures are logged. Cancellation is thrown.
        /// </summary>
        public async Task<AssetIdentity> QueryAssetIdentityAsync(string endpoint, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(endpoint) || (Program.Drivers == null)
                || ServiceResult.IsBad(WotCon.AssetEndpointPolicy.Validate(endpoint, Program.Drivers))
                || !Program.Drivers.TryGetByUri(endpoint, out IProtocolDriver driver))
            {
                return null;
            }

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AssetIdentityTimeout);
            try
            {
                // WaitAsync also ends the wait for a driver that does not observe the token
                AssetIdentity identity = await driver.GetAssetIdentityAsync(endpoint, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                return identity?.IsEmpty == false ? identity : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string error = ex is OperationCanceledException ? $"no answer within {AssetIdentityTimeout.TotalSeconds} s" : ex.Message;
                Log.Logger.Warning("Reading the make and model of the asset at {Endpoint} failed: {Error}", endpoint, error);
                return null;
            }
        }

        /// <summary>True when <see cref="ThingDescriptionGenerator"/> can run; otherwise <paramref name="reason"/> says why not.</summary>
        public bool CanGenerateThingDescription(out string reason)
        {
            if (ThingDescriptionGenerator == null)
            {
                reason = "No Thing Description generator is configured.";
                return false;
            }

            return ThingDescriptionGenerator.IsAvailable(out reason);
        }

        /// <summary>
        /// Generates the Thing Description of the asset in <paramref name="request"/> from its make and model.
        /// Failures are returned, not thrown; cancellation is thrown.
        /// </summary>
        public async Task<ThingDescriptionGenerationResult> GenerateThingDescriptionAsync(ThingDescriptionRequest request, IProgress<string> progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (!CanGenerateThingDescription(out string reason))
            {
                return ThingDescriptionGenerationResult.Failed(reason);
            }

            if (Program.Drivers == null || !Program.Drivers.TryGetByUri(request.Endpoint, out IProtocolDriver driver))
            {
                return ThingDescriptionGenerationResult.Failed($"No driver installed for endpoint: {request.Endpoint}");
            }

            try
            {
                return await ThingDescriptionGenerator.GenerateAsync(request, driver, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Generating the Thing Description of {AssetName} ({Product}) failed.", request.AssetName, request.Product);
                return ThingDescriptionGenerationResult.Failed("Generating the Thing Description failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Checks a generated (and possibly edited) Thing Description with its protocol driver and
        /// creates its asset. Returns null on success, else the reason.
        /// </summary>
        public async Task<string> CreateAssetFromThingDescriptionAsync(string json)
        {
            UANodeManager manager = UANodeManager.Instance;
            if (manager == null)
            {
                return "The OPC UA server is not running.";
            }

            try
            {
                JObject td = JObject.Parse(json ?? string.Empty);
                string endpoint = td["base"]?.Type == JTokenType.String ? (string)td["base"] : null;
                if (Program.Drivers != null && Program.Drivers.TryGetByUri(endpoint, out IProtocolDriver driver))
                {
                    IReadOnlyList<string> problems = ThingDescriptionNormalizer.Validate(td, driver, out _);
                    if (problems.Count > 0)
                    {
                        return string.Join(" ", problems);
                    }
                }

                ServiceResult result = await manager.CreateAssetFromThingDescriptionAsync(json).ConfigureAwait(false);
                return ServiceResult.IsGood(result) ? null : Describe(result);
            }
            catch (JsonException ex)
            {
                return "The Thing Description is not valid JSON: " + ex.Message;
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Creating an asset from a generated Thing Description failed.");
                return ex.Message;
            }
        }

        /// <summary>Runs DeleteAsset for the named asset; returns null on success, else the reason.</summary>
        public async Task<string> DeleteAssetAsync(string assetName)
        {
            UANodeManager manager = UANodeManager.Instance;
            if (manager == null)
            {
                return "The OPC UA server is not running.";
            }

            try
            {
                ServiceResult result = await manager.DeleteAssetByNameAsync(assetName).ConfigureAwait(false);
                return ServiceResult.IsGood(result) ? null : Describe(result);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Deleting asset {AssetName} from the dashboard failed.", assetName);
                return ex.Message;
            }
        }

        private static string Describe(ServiceResult result)
        {
            string text = result.LocalizedText.Text;
            string status = result.StatusCode.ToString();
            return string.IsNullOrEmpty(text) ? status : status + " (" + text + ")";
        }

        /// <summary>
        /// Snapshot of the protocol drivers currently registered in
        /// <see cref="Program.Drivers"/>. Reads are defensive so a single
        /// misbehaving driver can never throw the page.
        /// </summary>
        public IReadOnlyList<ProtocolDriverInfo> GetProtocolDrivers()
        {
            List<ProtocolDriverInfo> drivers = new();

            IEnumerable<IProtocolDriver> registered;
            try
            {
                registered = Program.Drivers?.AllDrivers ?? [];
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to enumerate protocol drivers.");
                return drivers;
            }

            foreach (IProtocolDriver driver in registered)
            {
                if (driver is null)
                {
                    continue;
                }

                try
                {
                    Type type = driver.GetType();

                    drivers.Add(new ProtocolDriverInfo(
                        driver.Scheme ?? string.Empty,
                        driver.WoTBindingUri ?? string.Empty,
                        type.FullName ?? type.Name,
                        type.Assembly.GetName().Name ?? string.Empty,
                        AppVersion.Of(type.Assembly)));
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Failed to describe protocol driver {DriverType}.", driver.GetType().FullName);
                }
            }

            return drivers.OrderBy(d => d.Scheme, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// A WoT file from the settings folder for the WoT Files page's export download;
        /// null unless <paramref name="fileName"/> is a plain *.jsonld file name that exists there.
        /// </summary>
        public WoTFileDownload GetWoTFileDownload(string fileName)
        {
            // Only a bare file name: no directory part, so nothing outside settings/ is served.
            if (string.IsNullOrWhiteSpace(fileName)
                || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
                || !fileName.EndsWith(".jsonld", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string path = Path.Combine(Directory.GetCurrentDirectory(), "settings", fileName);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                return new WoTFileDownload(File.ReadAllBytes(path), fileName, "application/td+json");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Logger.Warning(ex, "Could not read WoT file {FileName} for export.", fileName);
                return null;
            }
        }

        public IReadOnlyList<WoTFileInfo> GetWoTFiles()
        {
            string directory = Path.Combine(Directory.GetCurrentDirectory(), "settings");
            if (!Directory.Exists(directory))
            {
                return [];
            }

            List<WoTFileInfo> files = new();
            foreach (string file in Directory.EnumerateFiles(directory, "*.jsonld"))
            {
                try
                {
                    FileInfo info = new(file);
                    string raw = File.ReadAllText(file);

                    WoTFileInfo entry = new()
                    {
                        FileName = Path.GetFileName(file),
                        SizeBytes = info.Length,
                        LastModifiedUtc = info.LastWriteTimeUtc,
                        RawJson = raw,
                        PrettyJson = raw
                    };

                    try
                    {
                        ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(raw);
                        if (td != null)
                        {
                            entry.Title = td.Title;
                            entry.Name = td.Name;
                            entry.Base = td.Base;
                            entry.Description = td.Description;
                            entry.PropertyCount = td.Properties?.Count ?? 0;
                            entry.ActionCount = td.Actions?.Count ?? 0;
                        }

                        entry.PrettyJson = JToken.Parse(raw).ToString(Formatting.Indented);
                    }
                    catch (Exception ex)
                    {
                        entry.ParseError = ex.Message;
                    }

                    files.Add(entry);
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Failed to read WoT file {File}", file);
                }
            }

            return files.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public CertificateOverview GetCertificateOverview()
        {
            SecurityConfiguration security = Program.App?.ApplicationConfiguration?.SecurityConfiguration;

            string ownCerts = ResolveCertsDirectory(security?.ApplicationCertificate?.StorePath, "pki/own");
            string trustedCerts = ResolveCertsDirectory(security?.TrustedPeerCertificates?.StorePath, "pki/trusted");
            string issuerCerts = ResolveCertsDirectory(security?.TrustedIssuerCertificates?.StorePath, "pki/issuer");
            string rejectedCerts = ResolveCertsDirectory(security?.RejectedCertificateStore?.StorePath, "pki/rejected");

            return new CertificateOverview
            {
                ProvisioningMode = IsProvisioningMode(security),
                IgnoreProvisioningMode = IsIgnoreProvisioningModeSet(),
                ApplicationCertificates = LoadCertificates(ownCerts, 10),
                TrustedCertificates = LoadCertificates(trustedCerts, 50),
                IssuerCertificates = LoadCertificates(issuerCerts, 50),
                RejectedCertificates = LoadCertificates(rejectedCerts, 50),
                TrustedCount = CountCertificates(trustedCerts),
                IssuerCount = CountCertificates(issuerCerts),
                RejectedCount = CountCertificates(rejectedCerts),
                OwnStorePath = ownCerts,
                TrustedStorePath = trustedCerts,
                IssuerStorePath = issuerCerts,
                RejectedStorePath = rejectedCerts,
                DeviceStores = DeviceCertificateStore.Opened.Select(DescribeDeviceStore).ToList()
            };
        }

        private static DeviceStoreOverview DescribeDeviceStore(DeviceCertificateStore store) => new()
        {
            Name = store.Name,
            Title = store.Title,
            AllowUntrustedVariable = store.AllowUntrustedVariable,
            AllowsUntrusted = store.AllowsUntrusted,
            TrustedCertificates = LoadCertificates(store.TrustedDirectory, 50),
            IssuerCertificates = LoadCertificates(store.IssuerDirectory, 50),
            RejectedCertificates = LoadCertificates(store.RejectedDirectory, 50),
            TrustedCount = CountCertificates(store.TrustedDirectory),
            IssuerCount = CountCertificates(store.IssuerDirectory),
            RejectedCount = CountCertificates(store.RejectedDirectory),
            TrustedStorePath = store.TrustedDirectory,
            IssuerStorePath = store.IssuerDirectory,
            RejectedStorePath = store.RejectedDirectory
        };

        /// <summary>
        /// The trusted and rejected folders of the OPC UA clients, or of the devices of a protocol
        /// driver if the name of its <see cref="DeviceCertificateStore"/> is given.
        /// </summary>
        private static (string Trusted, string Rejected) GetTrustDirectories(string deviceStore)
        {
            if (deviceStore != null)
            {
                DeviceCertificateStore store = DeviceCertificateStore.Opened.FirstOrDefault(s => s.Name == deviceStore)
                    ?? throw new ArgumentException($"There is no certificate store '{deviceStore}'.", nameof(deviceStore));

                return (store.TrustedDirectory, store.RejectedDirectory);
            }

            SecurityConfiguration security = Program.App?.ApplicationConfiguration?.SecurityConfiguration;
            return (ResolveCertsDirectory(security?.TrustedPeerCertificates?.StorePath, "pki/trusted"),
                ResolveCertsDirectory(security?.RejectedCertificateStore?.StorePath, "pki/rejected"));
        }

        /// <summary>
        /// Moves a certificate from the rejected store into the trusted peer store so
        /// the matching client is allowed to connect. The certificate is located by its
        /// thumbprint; only the public certificate file is moved, which is all the
        /// directory-based trust list requires. The running OPC UA stack re-reads the
        /// trusted folder on the next validation, so no restart is needed.
        /// </summary>
        public TrustCertificateResult TrustRejectedCertificate(string thumbprint, string deviceStore = null)
        {
            if (string.IsNullOrWhiteSpace(thumbprint))
            {
                return new TrustCertificateResult(false, "No certificate thumbprint was provided.");
            }

            try
            {
                (string trustedCerts, string rejectedCerts) = GetTrustDirectories(deviceStore);

                if (!Directory.Exists(rejectedCerts))
                {
                    return new TrustCertificateResult(false, "The rejected certificate store does not exist.");
                }

                string normalized = thumbprint.Replace(" ", string.Empty).Trim();
                string sourceFile = FindCertificateFileByThumbprint(rejectedCerts, normalized);
                if (sourceFile == null)
                {
                    return new TrustCertificateResult(false, "The certificate could not be found in the rejected store.");
                }

                Directory.CreateDirectory(trustedCerts);

                string destFile = Path.Combine(trustedCerts, Path.GetFileName(sourceFile));
                if (File.Exists(destFile))
                {
                    // An entry with the same file name is already trusted; drop the
                    // rejected copy so it stops showing up as rejected.
                    File.Delete(sourceFile);
                    return new TrustCertificateResult(true, "The certificate is already in the trusted store.");
                }

                File.Move(sourceFile, destFile);

                Log.Logger.Information("Moved rejected certificate {Thumbprint} to {Directory}.", normalized, trustedCerts);
                return new TrustCertificateResult(true, "Certificate moved to the trusted store.");
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Failed to trust rejected certificate {Thumbprint}.", thumbprint);
                return new TrustCertificateResult(false, $"Failed to trust certificate: {ex.Message}");
            }
        }

        /// <summary>
        /// Removes a certificate from the trusted peer store so the matching client is
        /// no longer allowed to connect. The certificate is located by its thumbprint
        /// and its public certificate file is deleted from the trusted folder. The
        /// running OPC UA stack re-reads the trusted folder on the next validation, so
        /// no restart is needed.
        /// </summary>
        public TrustCertificateResult UntrustCertificate(string thumbprint, string deviceStore = null)
        {
            if (string.IsNullOrWhiteSpace(thumbprint))
            {
                return new TrustCertificateResult(false, "No certificate thumbprint was provided.");
            }

            try
            {
                (string trustedCerts, _) = GetTrustDirectories(deviceStore);

                if (!Directory.Exists(trustedCerts))
                {
                    return new TrustCertificateResult(false, "The trusted certificate store does not exist.");
                }

                string normalized = thumbprint.Replace(" ", string.Empty).Trim();
                string sourceFile = FindCertificateFileByThumbprint(trustedCerts, normalized);
                if (sourceFile == null)
                {
                    return new TrustCertificateResult(false, "The certificate could not be found in the trusted store.");
                }

                File.Delete(sourceFile);

                Log.Logger.Information("Removed certificate {Thumbprint} from {Directory}.", normalized, trustedCerts);
                return new TrustCertificateResult(true, "Certificate deleted from the trusted store.");
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Failed to delete certificate {Thumbprint}.", thumbprint);
                return new TrustCertificateResult(false, $"Failed to delete certificate: {ex.Message}");
            }
        }

        /// <summary>
        /// Returns the public application certificate identified by <paramref name="thumbprint"/>
        /// as a raw byte stream so it can be offered to the browser as a download. The matching
        /// file is located in the own/certs store (never the own/private store) and is re-exported
        /// as a public-only DER certificate via <see cref="X509ContentType.Cert"/>, so a private
        /// key can never be emitted even if the source file happened to contain one. Returns
        /// <c>null</c> when no matching certificate is found.
        /// </summary>
        public CertificateFile GetApplicationCertificateFile(string thumbprint)
        {
            if (string.IsNullOrWhiteSpace(thumbprint))
            {
                return null;
            }

            try
            {
                SecurityConfiguration security = Program.App?.ApplicationConfiguration?.SecurityConfiguration;
                string ownCerts = ResolveCertsDirectory(security?.ApplicationCertificate?.StorePath, "pki/own");

                if (!Directory.Exists(ownCerts))
                {
                    return null;
                }

                string normalized = thumbprint.Replace(" ", string.Empty).Trim();
                string sourceFile = FindCertificateFileByThumbprint(ownCerts, normalized);
                if (sourceFile == null)
                {
                    return null;
                }

                using X509Certificate2 certificate = X509CertificateLoader.LoadCertificateFromFile(sourceFile);
                if (certificate == null)
                {
                    return null;
                }

                // Export ONLY the public certificate (DER). X509ContentType.Cert never
                // includes the private key, guaranteeing the download is public-only.
                byte[] content = certificate.Export(X509ContentType.Cert);
                string fileName = Path.ChangeExtension(Path.GetFileName(sourceFile), ".der");
                return new CertificateFile(content, fileName, "application/x-x509-ca-cert");
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Failed to read application certificate {Thumbprint} for download.", thumbprint);
                return null;
            }
        }

        private static string FindCertificateFileByThumbprint(string certsDirectory, string thumbprint)
        {
            foreach (string file in Directory.EnumerateFiles(certsDirectory))
            {
                if (!DeviceCertificateStore.IsCertificateFile(file))
                {
                    continue;
                }

                try
                {
                    using X509Certificate2 certificate = X509CertificateLoader.LoadCertificateFromFile(file);
                    if (certificate != null
                        && string.Equals(certificate.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase))
                    {
                        return file;
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Failed to read certificate {File}", file);
                }
            }

            return null;
        }

        private static IReadOnlyList<string> GetEndpoints(ApplicationConfiguration config)
        {
            List<string> endpoints = new();
            if (config?.ServerConfiguration?.BaseAddresses != null)
            {
                foreach (string address in config.ServerConfiguration.BaseAddresses)
                {
                    endpoints.Add(address);
                }
            }

            return endpoints;
        }

        private static int SafeDriverCount()
        {
            try
            {
                return Program.Drivers?.AllDrivers?.Count() ?? 0;
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to count protocol drivers.");
                return 0;
            }
        }

        private static int CountWoTFiles()
        {
            string directory = Path.Combine(Directory.GetCurrentDirectory(), "settings");
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            return Directory.EnumerateFiles(directory, "*.jsonld").Count();
        }

        private static bool IsProvisioningMode(SecurityConfiguration security)
        {
            try
            {
                string issuerCerts = ResolveCertsDirectory(security?.TrustedIssuerCertificates?.StorePath, "pki/issuer");
                return !Directory.Exists(issuerCerts) || !Directory.EnumerateFiles(issuerCerts).Any();
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Failed to determine provisioning mode.");
                return true;
            }
        }

        private static bool IsIgnoreProvisioningModeSet()
            => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IGNORE_PROVISIONING_MODE"));

        private static IReadOnlyList<CertificateInfo> LoadCertificates(string certsDirectory, int max)
        {
            List<CertificateInfo> certificates = new();
            if (!Directory.Exists(certsDirectory))
            {
                return certificates;
            }

            foreach (string file in Directory.EnumerateFiles(certsDirectory))
            {
                if (certificates.Count >= max)
                {
                    break;
                }

                if (!DeviceCertificateStore.IsCertificateFile(file))
                {
                    continue;
                }

                try
                {
                    using X509Certificate2 certificate = X509CertificateLoader.LoadCertificateFromFile(file);
                    if (certificate != null)
                    {
                        certificates.Add(Describe(certificate, Path.GetFileName(file)));
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Failed to read certificate {File}", file);
                }
            }

            return certificates
                .OrderBy(c => c.Subject, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static CertificateInfo Describe(X509Certificate2 certificate, string fileName)
        {
            DateTime now = DateTime.Now;

            string status;
            if (now < certificate.NotBefore)
            {
                status = "Not yet valid";
            }
            else if (now > certificate.NotAfter)
            {
                status = "Expired";
            }
            else if ((certificate.NotAfter - now).TotalDays <= 30)
            {
                status = "Expiring soon";
            }
            else
            {
                status = "Valid";
            }

            int keySize = 0;
            try
            {
                using RSA rsa = certificate.GetRSAPublicKey();
                if (rsa != null)
                {
                    keySize = rsa.KeySize;
                }
                else
                {
                    using ECDsa ecdsa = certificate.GetECDsaPublicKey();
                    if (ecdsa != null)
                    {
                        keySize = ecdsa.KeySize;
                    }
                }
            }
            catch (CryptographicException ex)
            {
                Log.Logger.Debug(ex, "Failed to read public key for certificate {File}", fileName);
            }

            return new CertificateInfo
            {
                FileName = fileName,
                Subject = certificate.Subject,
                Issuer = certificate.Issuer,
                Thumbprint = certificate.Thumbprint,
                SerialNumber = certificate.SerialNumber,
                NotBefore = certificate.NotBefore,
                NotAfter = certificate.NotAfter,
                SignatureAlgorithm = certificate.SignatureAlgorithm?.FriendlyName ?? "unknown",
                KeySize = keySize,
                Status = status,
                DaysUntilExpiry = (int)Math.Floor((certificate.NotAfter - now).TotalDays),
                SelfSigned = string.Equals(certificate.Subject, certificate.Issuer, StringComparison.Ordinal)
            };
        }

        private static int CountCertificates(string certsDirectory)
        {
            if (!Directory.Exists(certsDirectory))
            {
                return 0;
            }

            return Directory.EnumerateFiles(certsDirectory).Count(DeviceCertificateStore.IsCertificateFile);
        }

        private static string ResolveCertsDirectory(string storePath, string fallbackRelative)
        {
            string baseDirectory = Directory.GetCurrentDirectory();

            string store = string.IsNullOrEmpty(storePath)
                ? Path.Combine(baseDirectory, fallbackRelative.Replace('/', Path.DirectorySeparatorChar))
                : Path.GetFullPath(storePath, baseDirectory);

            return Path.Combine(store, "certs");
        }

        private static string ParseScheme(string uri)
        {
            if (string.IsNullOrEmpty(uri))
            {
                return "unknown";
            }

            int index = uri.IndexOf("://", StringComparison.Ordinal);
            return index > 0 ? uri[..index] : "unknown";
        }

        private static string ShortPolicy(string policyUri)
        {
            if (string.IsNullOrEmpty(policyUri))
            {
                return "None";
            }

            int index = policyUri.LastIndexOf('#');
            return index >= 0 && index < policyUri.Length - 1 ? policyUri[(index + 1)..] : policyUri;
        }

        private static string GetVersion()
        {
            return string.IsNullOrEmpty(AppVersion.Version) ? "unknown" : AppVersion.Version;
        }

        // The build number (the CI run number, 0 for local builds), followed by the
        // short commit hash when the build knew it.
        private static string GetBuildNumber()
        {
            return string.IsNullOrEmpty(AppVersion.Commit)
                ? AppVersion.BuildNumber
                : AppVersion.BuildNumber + " (" + AppVersion.Commit + ")";
        }

        private static string Num(IFormattable value)
        {
            return value.ToString(null, CultureInfo.InvariantCulture);
        }
    }
}
