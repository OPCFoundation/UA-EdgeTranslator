namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.NetworkInformation;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The KNX driver. It talks KNXnet/IP to a tunnelling server (an IP interface or IP router) or joins a
    /// KNXnet/IP routing group, and maps the group addresses of an installation onto Thing properties.
    /// <para>
    /// The W3C has not published a KNX protocol binding yet, so the driver defines one in the style of the
    /// published bindings: base <c>knx://host[:port]/</c>, a group address as href and the knxv vocabulary
    /// (knxv:dpt, knxv:statusAddress, knxv:pollingTime, knxv:maxAge, knxv:timeout, knxv:individualAddress).
    /// </para>
    /// </summary>
    public class KnxProtocolDriver : IProtocolDriver
    {
        private const string EndpointFormat = "knx://host[:port]/";

        /// <summary>The time to wait for the answers to a search request.</summary>
        public static TimeSpan DiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(3);

        public string Scheme => KnxEndpoint.Scheme;

        public string WoTBindingUri => KnxForm.BindingNamespace;

        /// <summary>Sends a KNXnet/IP search request on every IPv4 interface and returns the endpoints of the servers that answer.</summary>
        public async Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return (await SearchAsync(DiscoveryTimeout, cancellationToken).ConfigureAwait(false))
                    .Select(result => new KnxEndpoint(result.ControlEndpoint.Address.ToString(), result.ControlEndpoint.Port).ToBaseUri())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Error(ex, "KNXnet/IP discovery failed.");
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// KNX devices cannot be browsed for their group addresses, so the generated Thing Description only names
        /// the endpoint; its properties are added by hand or from the group address export of ETS.
        /// </summary>
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            KnxEndpoint endpoint = ParseEndpoint(assetEndpoint);

            return Task.FromResult(new ThingDescription()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { KnxForm.Prefix, KnxForm.BindingNamespace } }],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = endpoint.ToBaseUri(),
                Title = assetName,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            });
        }

        /// <summary>Parses a KNXnet/IP endpoint, knx://host[:port][/].</summary>
        public static KnxEndpoint ParseEndpoint(string assetEndpoint)
        {
            string problem = KnxEndpoint.TryParse(assetEndpoint, out KnxEndpoint endpoint);
            if (problem != null)
            {
                throw new Exception($"Expected a KNXnet/IP endpoint in the format {EndpointFormat}, such as knx://192.168.1.10:3671/: {problem}");
            }

            return endpoint;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            KnxEndpoint endpoint = DeviceEndpoint(td);
            KnxSettings settings = KnxSettings.FromThingDescription(td);

            KnxAsset asset = new(settings);
            await asset.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);

            // KNX has no unit IDs
            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Checks a form against the binding and creates its tag. The tag address holds the normalized form as
        /// JSON, with the group addresses in the three-level notation and the datapoint type as main.sub.
        /// Forms that break a rule of the binding are rejected with an <see cref="ArgumentException"/>.
        /// </summary>
        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
        {
            ArgumentNullException.ThrowIfNull(form);
            JObject json = (form is string text) ? JObject.Parse(text) : (JObject)((form as JObject)?.DeepClone() ?? JObject.FromObject(form));
            string href = json["href"]?.ToString();

            KnxForm knxForm;
            try
            {
                knxForm = json.ToObject<KnxForm>();
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Form {href}: {ex.Message}", ex);
            }

            Property property = FindProperty(td, variableId, href);
            string problem = Check(td, property, knxForm);
            if (problem != null)
            {
                throw new ArgumentException($"Form {href}: {problem}");
            }

            return new AssetTag()
            {
                Name = variableId,
                Address = JsonConvert.SerializeObject(knxForm),
                UnitID = unitId,
                Type = knxForm.Dpt,
                PollingInterval = (int)Math.Min(knxForm.EffectivePollingTime, int.MaxValue),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>Resolves the href of a form against the endpoint and checks the form; returns null when it is valid.</summary>
        private static string Check(ThingDescription td, Property property, KnxForm form)
        {
            KnxEndpoint device;
            try
            {
                KnxSettings.FromThingDescription(td);
                device = DeviceEndpoint(td);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }

            string baseUri = string.IsNullOrWhiteSpace(td?.Base) ? null : td.Base.Trim();
            string problem = KnxEndpoint.TryResolve(baseUri, form.Href, out KnxEndpoint target, out KnxGroupAddress address);
            if (problem != null)
            {
                return problem;
            }

            if (!target.SameTarget(device))
            {
                return $"The href resolves to the endpoint {target}, but this Thing Description connects to {device}.";
            }

            form.Href = address.ToString();
            problem = form.Validate();
            if (problem != null)
            {
                return problem;
            }

            KnxDatapointType dpt = form.DatapointType;
            form.Dpt = dpt.ToString();
            if (!string.IsNullOrEmpty(form.StatusAddress))
            {
                form.StatusAddress = form.ReadAddress.ToString();
            }

            if (property == null)
            {
                return null;
            }

            if ((property.Forms?.Length ?? 0) > 1)
            {
                return "A KNX property has one form; a separate group address for the state of the datapoint is named with knxv:statusAddress.";
            }

            problem = CheckType(property.Type, dpt);
            if (problem != null)
            {
                return problem;
            }

            if (property.ReadOnly && (form.Op != null) && form.HasOp(KnxForm.WriteProperty))
            {
                return "A readOnly property must not have a form with writeproperty.";
            }

            return null;
        }

        /// <summary>Checks that the type of a property can hold the values of a datapoint type; returns null when it can.</summary>
        private static string CheckType(TypeEnum type, KnxDatapointType dpt)
        {
            bool matches = type switch
            {
                TypeEnum.Boolean => dpt.Kind == KnxValueKind.Boolean,
                TypeEnum.Integer => dpt.Kind == KnxValueKind.Integer,
                TypeEnum.Number => dpt.Kind is KnxValueKind.Integer or KnxValueKind.Number,
                TypeEnum.String => dpt.Kind == KnxValueKind.String,
                _ => false
            };

            if (matches)
            {
                return null;
            }

            string expected = dpt.Kind switch
            {
                KnxValueKind.Boolean => "boolean",
                KnxValueKind.Integer => "integer or number",
                KnxValueKind.Number => "number",
                _ => "string"
            };

            return $"DPT {dpt} needs a property of type {expected}, not {type.ToString().ToLowerInvariant()}.";
        }

        /// <summary>The endpoint of the installation: the base of the Thing Description, else the first absolute knx href.</summary>
        private static KnxEndpoint DeviceEndpoint(ThingDescription td)
        {
            if (!string.IsNullOrWhiteSpace(td?.Base))
            {
                return ParseEndpoint(td.Base.Trim());
            }

            foreach (object form in td?.Properties?.Values.Where(p => p?.Forms != null).SelectMany(p => p.Forms) ?? [])
            {
                string href = HrefOf(form);
                if ((href != null) && href.StartsWith(KnxEndpoint.Scheme + "://", StringComparison.OrdinalIgnoreCase)
                    && (KnxEndpoint.TryParseAbsolute(href, out KnxEndpoint endpoint, out _) == null))
                {
                    return endpoint;
                }
            }

            throw new Exception($"The Thing Description needs a base in the format {EndpointFormat} or absolute knx hrefs.");
        }

        /// <summary>
        /// The property a form belongs to: the one named by the variable id with a form of this href, else the first
        /// with a form of this href. The variable id is the property name, optionally prefixed by "assetId:".
        /// </summary>
        private static Property FindProperty(ThingDescription td, string variableId, string href)
        {
            Property match = null;
            if ((td?.Properties == null) || string.IsNullOrEmpty(href))
            {
                return null;
            }

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                if ((property.Value?.Forms == null) || !property.Value.Forms.Any(f => HrefOf(f) == href))
                {
                    continue;
                }

                if ((variableId == property.Key) || (variableId?.EndsWith(":" + property.Key, StringComparison.Ordinal) == true))
                {
                    return property.Value;
                }

                match ??= property.Value;
            }

            return match;
        }

        private static string HrefOf(object form)
        {
            try
            {
                return ((form as JToken) ?? ((form is string text) ? JToken.Parse(text) : JToken.FromObject(form)))["href"]?.ToString();
            }
            catch (Exception)
            {
                // not a form object
                return null;
            }
        }

        /// <summary>Sends a search request on every IPv4 interface that supports multicast and collects the answers.</summary>
        public static async Task<IReadOnlyList<KnxSearchResult>> SearchAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            List<IPAddress> interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => (n.OperationalStatus == OperationalStatus.Up) && n.SupportsMulticast && (n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .ToList();

            IReadOnlyList<KnxSearchResult>[] results = await Task.WhenAll(interfaces.Select(local => SearchOnAsync(local, timeout, cancellationToken))).ConfigureAwait(false);
            return results.SelectMany(r => r).ToList();
        }

        private static async Task<IReadOnlyList<KnxSearchResult>> SearchOnAsync(IPAddress local, TimeSpan timeout, CancellationToken cancellationToken)
        {
            List<KnxSearchResult> found = [];
            try
            {
                using UdpClient client = new(new IPEndPoint(local, 0));
                client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                IPEndPoint discovery = (IPEndPoint)client.Client.LocalEndPoint;
                await client.SendAsync(KnxFrames.SearchRequest(discovery), new IPEndPoint(IPAddress.Parse(KnxEndpoint.RoutingMulticastAddress), KnxEndpoint.DefaultPort), cancellationToken).ConfigureAwait(false);

                using CancellationTokenSource window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                window.CancelAfter(timeout);
                while (true)
                {
                    UdpReceiveResult received;
                    try
                    {
                        received = await client.ReceiveAsync(window.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    KnxSearchResult result = KnxFrames.ParseSearchResponse(received.Buffer, received.RemoteEndPoint);
                    if (result != null)
                    {
                        found.Add(result);
                    }
                }
            }
            catch (SocketException ex)
            {
                Log.Logger.Debug(ex, "KNXnet/IP search on {Interface} failed.", local);
            }

            return found;
        }
    }
}
