namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Lextm.SharpSnmpLib;
    using Lextm.SharpSnmpLib.Messaging;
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
    /// The SNMPv3 driver. It reads and writes the variables of SNMP agents with the user-based security
    /// model (noAuthNoPriv, authNoPriv or authPriv) and maps them onto Thing properties.
    /// <para>
    /// The W3C has not published an SNMP protocol binding, so the driver defines one in the style of the
    /// published bindings: base <c>snmp://host[:port]</c>, an OID as href (<c>1.3.6.1.2.1.1.5.0</c>) and the
    /// snmpv vocabulary (snmpv:type for the SMI syntax, snmpv:value for actions, and the thing-level terms
    /// snmpv:userName, snmpv:authProtocol, snmpv:privProtocol, snmpv:contextName, snmpv:timeout,
    /// snmpv:retries and snmpv:maxVarBinds). The passphrases are only read from the environment.
    /// </para>
    /// </summary>
    public class SnmpProtocolDriver : IProtocolDriver
    {
        private const string EndpointFormat = "snmp://host[:port]";

        /// <summary>The MIB-II system group, browsed when the endpoint names no OID.</summary>
        public const string SystemOid = "1.3.6.1.2.1.1";

        /// <summary>The ifEntry of the MIB-II interfaces table.</summary>
        public const string IfEntryOid = "1.3.6.1.2.1.2.2.1";

        /// <summary>The most variables a generated Thing Description has.</summary>
        public static int BrowseLimit { get; set; } = 500;

        /// <summary>The time to wait for the answers to a discovery request.</summary>
        public static TimeSpan DiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(3);

        private static readonly Dictionary<string, (string Name, bool Writable)> SystemScalars = new(StringComparer.Ordinal)
        {
            ["1.3.6.1.2.1.1.1.0"] = ("sysDescr", false),
            ["1.3.6.1.2.1.1.2.0"] = ("sysObjectID", false),
            ["1.3.6.1.2.1.1.3.0"] = ("sysUpTime", false),
            ["1.3.6.1.2.1.1.4.0"] = ("sysContact", true),
            ["1.3.6.1.2.1.1.5.0"] = ("sysName", true),
            ["1.3.6.1.2.1.1.6.0"] = ("sysLocation", true),
            ["1.3.6.1.2.1.1.7.0"] = ("sysServices", false)
        };

        private static readonly Dictionary<uint, string> IfColumns = new()
        {
            [2] = "ifDescr",
            [8] = "ifOperStatus",
            [10] = "ifInOctets",
            [16] = "ifOutOctets"
        };

        public string Scheme => SnmpBinding.Scheme;

        public string WoTBindingUri => SnmpBinding.BindingNamespace;

        /// <summary>
        /// Broadcasts an SNMPv3 engine discovery request (which needs no credentials) on every IPv4 interface
        /// and returns the endpoints of the agents that answer.
        /// </summary>
        public async Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                List<IPAddress> broadcasts = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => (n.OperationalStatus == OperationalStatus.Up) && (n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Where(a => (a.Address.AddressFamily == AddressFamily.InterNetwork) && (a.IPv4Mask != null))
                    .Select(a => Broadcast(a.Address, a.IPv4Mask))
                    .Distinct()
                    .ToList();

                return await DiscoverAsync(broadcasts.Select(b => new IPEndPoint(b, SnmpBinding.DefaultPort)), DiscoveryTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Log.Logger.Error(ex, "SNMPv3 discovery failed.");
                return Array.Empty<string>();
            }
        }

        /// <summary>Sends an SNMPv3 engine discovery request to each target and returns the endpoints of the agents that answer.</summary>
        public static async Task<IReadOnlyList<string>> DiscoverAsync(IEnumerable<IPEndPoint> targets, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));

            byte[] request = new Discovery(Messenger.NextMessageId, Messenger.NextRequestId, Messenger.MaxMessageSize).ToBytes();
            foreach (IPEndPoint target in targets)
            {
                try
                {
                    await socket.SendToAsync(request, SocketFlags.None, target, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    Log.Logger.Warning("Could not send an SNMPv3 discovery request to {Target}: {Error}", target, ex.Message);
                }
            }

            HashSet<string> agents = new(StringComparer.OrdinalIgnoreCase);
            using CancellationTokenSource window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            window.CancelAfter(timeout);
            byte[] buffer = new byte[65535];
            while (true)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), window.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException)
                {
                    // e.g. ICMP port unreachable from a host without an agent
                    continue;
                }

                try
                {
                    ISnmpMessage message = MessageFactory.ParseMessages(buffer, 0, received.ReceivedBytes, new Lextm.SharpSnmpLib.Security.UserRegistry()).FirstOrDefault();
                    if ((message?.Pdu().TypeCode == SnmpType.ReportPdu) && (received.RemoteEndPoint is IPEndPoint agent))
                    {
                        agents.Add(new SnmpEndpoint(agent.Address.ToString(), agent.Port).ToBaseUri());
                    }
                }
                catch (Exception ex) when (ex is SnmpException or ArgumentException or FormatException or InvalidOperationException or System.IO.IOException)
                {
                    Log.Logger.Debug("Ignored a malformed SNMP datagram from {Sender}: {Error}", received.RemoteEndPoint, ex.Message);
                }
            }

            return agents.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Walks the subtree named by the path of the endpoint (snmp://host:161/1.3.6.1.4.1.9999), or the MIB-II
        /// system group and the main columns of the interfaces table, and generates a Thing Description with a
        /// property per variable. The credentials are taken from the environment.
        /// </summary>
        public async Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            SnmpEndpoint endpoint = ParseEndpoint(assetEndpoint);
            SnmpSettings settings = SnmpSettings.FromEnvironment();

            IPAddress address = IPAddress.TryParse(endpoint.Host, out IPAddress ip)
                ? ip
                : (await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false))
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).First();

            using SnmpV3Client client = new(new IPEndPoint(address, endpoint.Port), settings);
            await client.DiscoverAsync(cancellationToken).ConfigureAwait(false);

            List<Variable> variables = [];
            if (endpoint.RootOid != null)
            {
                variables.AddRange(await client.WalkAsync(new ObjectIdentifier(endpoint.RootOid), BrowseLimit, cancellationToken).ConfigureAwait(false));
            }
            else
            {
                variables.AddRange(await client.WalkAsync(new ObjectIdentifier(SystemOid), BrowseLimit, cancellationToken).ConfigureAwait(false));
                foreach (uint column in IfColumns.Keys)
                {
                    if (variables.Count >= BrowseLimit)
                    {
                        break;
                    }

                    variables.AddRange(await client.WalkAsync(new ObjectIdentifier(IfEntryOid + "." + column), BrowseLimit - variables.Count, cancellationToken).ConfigureAwait(false));
                }
            }

            return GenerateThingDescription(assetName, endpoint, settings, variables);
        }

        /// <summary>The entPhysicalEntry of the ENTITY-MIB (RFC 6933).</summary>
        public const string EntPhysicalEntryOid = "1.3.6.1.2.1.47.1.1.1.1";

        /// <summary>The upsIdent group of the UPS-MIB (RFC 1628).</summary>
        public const string UpsIdentOid = "1.3.6.1.2.1.33.1.1";

        private const int EntPhysicalClassChassis = 3;
        private const int EntityScanLimit = 64;

        /// <summary>
        /// Reports the manufacturer, model and software (or firmware) revision of the first chassis in the
        /// ENTITY-MIB of the agent, or of the UPS in its UPS-MIB. The credentials are taken from the environment.
        /// </summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            SnmpEndpoint endpoint = ParseEndpoint(assetEndpoint);
            SnmpSettings settings = SnmpSettings.FromEnvironment();

            IPAddress address = IPAddress.TryParse(endpoint.Host, out IPAddress ip)
                ? ip
                : (await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false))
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).First();

            using SnmpV3Client client = new(new IPEndPoint(address, endpoint.Port), settings);
            await client.DiscoverAsync(cancellationToken).ConfigureAwait(false);

            IList<Variable> classes = await client.WalkAsync(new ObjectIdentifier(EntPhysicalEntryOid + ".5"), EntityScanLimit, cancellationToken).ConfigureAwait(false);
            uint? entity = SelectEntity(classes);
            if (entity.HasValue)
            {
                IList<Variable> values = await client.GetAsync(EntityIdentityOids(entity.Value), cancellationToken).ConfigureAwait(false);
                AssetIdentity identity = IdentityFrom(values);
                if (identity != null)
                {
                    return identity;
                }
            }

            try
            {
                return IdentityFrom(await client.GetAsync(UpsIdentityOids(), cancellationToken).ConfigureAwait(false));
            }
            catch (SnmpErrorStatusException)
            {
                // an SNMPv1-style agent answers noSuchName for a MIB it does not implement
                return null;
            }
        }

        /// <summary>The index of the first chassis in the entPhysicalClass column, else of the first entity.</summary>
        public static uint? SelectEntity(IList<Variable> entPhysicalClasses)
        {
            if (entPhysicalClasses == null || entPhysicalClasses.Count == 0)
            {
                return null;
            }

            Variable? chassis = entPhysicalClasses.Where(v => v.Data is Integer32 value && value.ToInt32() == EntPhysicalClassChassis)
                .Select(v => (Variable?)v).FirstOrDefault();
            return (chassis ?? entPhysicalClasses[0]).Id.ToNumerical()[^1];
        }

        /// <summary>entPhysicalMfgName, entPhysicalModelName, entPhysicalSoftwareRev and entPhysicalFirmwareRev of an entity.</summary>
        public static ObjectIdentifier[] EntityIdentityOids(uint entity) =>
        [
            new ObjectIdentifier(EntPhysicalEntryOid + ".12." + entity),
            new ObjectIdentifier(EntPhysicalEntryOid + ".13." + entity),
            new ObjectIdentifier(EntPhysicalEntryOid + ".10." + entity),
            new ObjectIdentifier(EntPhysicalEntryOid + ".9." + entity)
        ];

        /// <summary>upsIdentManufacturer, upsIdentModel, upsIdentUPSSoftwareVersion and upsIdentAgentSoftwareVersion.</summary>
        public static ObjectIdentifier[] UpsIdentityOids() =>
        [
            new ObjectIdentifier(UpsIdentOid + ".1.0"),
            new ObjectIdentifier(UpsIdentOid + ".2.0"),
            new ObjectIdentifier(UpsIdentOid + ".3.0"),
            new ObjectIdentifier(UpsIdentOid + ".4.0")
        ];

        /// <summary>The identity from the values of manufacturer, model, software and firmware version, in this order.</summary>
        public static AssetIdentity IdentityFrom(IList<Variable> values)
        {
            string Text(int index) => (values != null && values.Count > index && values[index].Data is OctetString text)
                ? text.ToString().Trim('\0', ' ')
                : null;

            string software = Text(2);
            return AssetIdentity.Create(Text(0), Text(1), string.IsNullOrEmpty(software) ? Text(3) : software);
        }

        /// <summary>Generates a Thing Description with a property per variable.</summary>
        public static ThingDescription GenerateThingDescription(string assetName, SnmpEndpoint endpoint, SnmpSettings settings, IEnumerable<Variable> variables)
        {
            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1", new JObject { [SnmpBinding.Prefix] = SnmpBinding.BindingNamespace }],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = endpoint.ToBaseUri(),
                Title = assetName,
                Description = "SNMPv3 agent. The credentials are set in the environment variables SNMP_USERNAME, SNMP_AUTH_PASSWORD and SNMP_PRIV_PASSWORD.",
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>(),
                AdditionalData = new Dictionary<string, object>()
            };

            if (!string.IsNullOrEmpty(settings?.UserName))
            {
                td.AdditionalData[SnmpBinding.UserNameTerm] = settings.UserName;
                td.AdditionalData[SnmpBinding.AuthProtocolTerm] = settings.AuthProtocol.ToString();
                td.AdditionalData[SnmpBinding.PrivProtocolTerm] = settings.PrivProtocol.ToString();
            }

            foreach (Variable variable in variables ?? [])
            {
                SnmpType syntax = variable.Data.TypeCode;
                if (!SnmpSyntax.IsValueSyntax(syntax))
                {
                    continue;
                }

                string oid = variable.Id.ToString();
                (string name, bool writable) = NameOf(oid);
                if (td.Properties.ContainsKey(name))
                {
                    continue;
                }

                TypeString xsdType = SnmpSyntax.DefaultXsdType(syntax);
                if (syntax == SnmpType.TimeTicks)
                {
                    xsdType = TypeString.Duration;
                }

                writable &= syntax is not (SnmpType.Counter32 or SnmpType.Counter64 or SnmpType.Opaque);
                JArray ops = writable ? ["readproperty", "observeproperty", "writeproperty"] : ["readproperty", "observeproperty"];

                td.Properties[name] = new Property
                {
                    Type = SnmpSyntax.ToSchemaType(xsdType),
                    ReadOnly = !writable,
                    Observable = true,
                    Description = oid,
                    OpcUaType = xsdType == TypeString.UnsignedLong ? Property.UInt64MapToType : null,
                    Forms =
                    [
                        new JObject
                        {
                            ["href"] = oid,
                            ["op"] = ops,
                            ["type"] = "xsd:" + char.ToLowerInvariant(xsdType.ToString()[0]) + xsdType.ToString().Substring(1),
                            [SnmpBinding.TypeTerm] = SnmpSyntax.ToName(syntax),
                            ["pollingTime"] = 5000
                        }
                    ]
                };
            }

            return td;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(td);
            SnmpEndpoint endpoint = ParseEndpoint(td.Base);
            SnmpSettings settings = SnmpSettings.FromThingDescription(td);

            SnmpAsset asset = new(settings, CreateActions(td, endpoint));
            await asset.ConnectAsync(endpoint.Host, endpoint.Port, cancellationToken).ConfigureAwait(false);

            // SNMP has no unit IDs
            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Checks a form against the binding and creates its tag, whose address is the OID and, when the form
        /// names it, the SMI syntax (<c>1.3.6.1.2.1.1.5.0;OctetString</c>). Forms that break a rule of the
        /// binding are rejected with an <see cref="ArgumentException"/>.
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

            SnmpForm snmpForm;
            try
            {
                snmpForm = SnmpForm.FromObject(form);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Invalid SNMP form: {ex.Message}", ex);
            }

            SnmpEndpoint agent = null;
            if (!string.IsNullOrWhiteSpace(td?.Base) && (SnmpEndpoint.TryParse(td.Base, out SnmpEndpoint parsed) == null))
            {
                agent = parsed;
            }

            string problem = snmpForm.Resolve(agent, out SnmpTagAddress address);
            if ((problem == null) && snmpForm.HasOp(Op.Writeproperty) && (FindProperty(td, variableId, snmpForm.Href)?.ReadOnly == true))
            {
                problem = "A readOnly property must not have a form with writeproperty.";
            }

            if (problem != null)
            {
                throw new ArgumentException($"Form {snmpForm.Href}: {problem}");
            }

            return new AssetTag()
            {
                Name = variableId,
                Address = address.ToString(),
                UnitID = unitId,
                Type = snmpForm.EffectiveType.ToString(),
                PollingInterval = (int)Math.Clamp(snmpForm.PollingTime ?? 1000, 0, int.MaxValue),
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>Parses an SNMP endpoint, snmp://host[:port][/oid].</summary>
        public static SnmpEndpoint ParseEndpoint(string assetEndpoint)
        {
            string problem = SnmpEndpoint.TryParse(assetEndpoint, out SnmpEndpoint endpoint);
            if (problem != null)
            {
                throw new ArgumentException($"Expected an SNMP endpoint in the format {EndpointFormat}, such as snmp://192.168.1.20:161: {problem}");
            }

            return endpoint;
        }

        /// <summary>The actions of a Thing Description, each a SET of the variable of its form.</summary>
        public static IReadOnlyDictionary<string, SnmpAction> CreateActions(ThingDescription td, SnmpEndpoint agent)
        {
            Dictionary<string, SnmpAction> actions = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, TDAction> action in td?.Actions ?? new Dictionary<string, TDAction>())
            {
                object form = action.Value?.Forms?.FirstOrDefault();
                if (form == null)
                {
                    continue;
                }

                SnmpForm snmpForm = SnmpForm.FromObject(form);
                string problem = snmpForm.Resolve(agent, out SnmpTagAddress address);
                if (problem != null)
                {
                    throw new ArgumentException($"Action {action.Key}: {problem}");
                }

                if (snmpForm.Syntax is SnmpType.Counter32 or SnmpType.Counter64 or SnmpType.Opaque)
                {
                    throw new ArgumentException($"Action {action.Key}: a {SnmpSyntax.ToName(snmpForm.Syntax.Value)} cannot be set.");
                }

                actions[action.Key] = new SnmpAction(address, snmpForm.EffectiveType, snmpForm.Value);
            }

            return actions;
        }

        private static (string Name, bool Writable) NameOf(string oid)
        {
            if (SystemScalars.TryGetValue(oid, out (string Name, bool Writable) scalar))
            {
                return scalar;
            }

            string ifPrefix = IfEntryOid + ".";
            if (oid.StartsWith(ifPrefix, StringComparison.Ordinal))
            {
                string[] rest = oid.Substring(ifPrefix.Length).Split('.', 2);
                if ((rest.Length == 2) && uint.TryParse(rest[0], out uint column) && IfColumns.TryGetValue(column, out string columnName))
                {
                    return (columnName + "_" + rest[1].Replace('.', '_'), false);
                }
            }

            return ("oid_" + oid.Replace('.', '_'), false);
        }

        private static Property FindProperty(ThingDescription td, string variableId, string href)
        {
            if ((td?.Properties == null) || string.IsNullOrEmpty(href))
            {
                return null;
            }

            Property match = null;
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

        private static IPAddress Broadcast(IPAddress address, IPAddress mask)
        {
            byte[] bytes = address.GetAddressBytes();
            byte[] maskBytes = mask.GetAddressBytes();
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)(bytes[i] | ~maskBytes[i]);
            }

            return new IPAddress(bytes);
        }
    }
}
