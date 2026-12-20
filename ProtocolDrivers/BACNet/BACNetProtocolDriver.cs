namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO.BACnet;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The driver of the W3C WoT BACnet binding. The base of a Thing Description is bacnet://host[:port]/device-instance,
    /// the BACnet/IP address of the device and its device instance, and the href of a Form is a 'bacnet' URI of an
    /// object and property of the device: bacnet://device/object-type,instance[/property[/index]][?query].
    /// </summary>
    public class BACNetProtocolDriver : IProtocolDriver
    {
        public const string BindingUri = "https://example.org/bacnet";

        public const string Prefix = "bacv";

        public const string GetCurrentEventsAction = "GetCurrentEvents";

        public const string AcknowledgeEventAction = "AcknowledgeEvent";

        private const uint ObjectListProperty = 76;

        private const uint ObjectNameProperty = 77;

        private const uint StateTextProperty = 110;

        private const uint ProtocolServicesSupportedProperty = 97;

        private const uint VendorNameProperty = 121;

        private const uint ModelNameProperty = 70;

        private const uint FirmwareRevisionProperty = 44;

        private const uint ApplicationSoftwareVersionProperty = 12;

        private const int MaxObjects = 10000;

        private const int PollingInterval = 1000;

        private static readonly TimeSpan s_browseTimeout = TimeSpan.FromMinutes(5);

        private readonly List<string> _discoveredAssets = new();

        private readonly object _discoveryLock = new();

        private BacnetClient _client;

        public string Scheme => BACnetUri.Scheme;

        public string WoTBindingUri => BindingUri;

        // Picks the IPv4 interface used for BACnet/IP broadcasts. Override with the
        // BACNET_LOCAL_IP environment variable; otherwise prefer an operational,
        // non-virtual interface that has a default gateway (skips Docker/WSL/VPN adapters).
        private static string GetLocalEndpointIp()
        {
            string configured = Environment.GetEnvironmentVariable("BACNET_LOCAL_IP");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                Log.Logger.Information("BACNet: using local interface {LocalIp} for discovery (from BACNET_LOCAL_IP).", configured.Trim());
                return configured.Trim();
            }

            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                    || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                bool hasIpv4Gateway = false;
                foreach (var gw in props.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any))
                    {
                        hasIpv4Gateway = true;
                        break;
                    }
                }

                if (!hasIpv4Gateway)
                {
                    continue;
                }

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        Log.Logger.Information("BACNet: using local interface {LocalIp} ({Interface}) for discovery.", addr.Address, nic.Name);
                        return addr.Address.ToString();
                    }
                }
            }

            // Fall back to the library's automatic selection.
            Log.Logger.Warning("BACNet: no IPv4 interface with a default gateway found; letting the BACnet library pick the local interface for discovery. Set BACNET_LOCAL_IP to choose one.");
            return string.Empty;
        }

        public async Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            lock (_discoveryLock)
            {
                // Reset previous discovery results and avoid accumulating handlers
                // when DiscoverAsync() is called more than once.
                _discoveredAssets.Clear();
                if (_client == null)
                {
                    // I-Am answers are broadcast to the BACnet/IP port, so discovery listens on it
                    _client = new BacnetClient(new BacnetIpUdpProtocolTransport(0xBAC0, false, localEndpointIp: GetLocalEndpointIp()));
                    _client.Start();
                }

                _client.OnIam -= OnIAm;
                _client.OnIam += OnIAm;
                _client.WhoIs();
            }

            await Task.Delay(10000, cancellationToken).ConfigureAwait(false);

            lock (_discoveryLock)
            {
                return _discoveredAssets.ToList();
            }
        }

        private void OnIAm(BacnetClient sender, BacnetAddress adr, uint deviceId, uint maxAPDU, BacnetSegmentations segmentation, ushort vendorId)
        {
            // BacnetAddress.ToString() already contains the IP and port (e.g. "192.168.1.5:47808").
            // Include the BACnet device instance so the resulting URI is the base of a Thing Description:
            // bacnet://host:port/device-instance.
            string newAddress = BACnetUri.Scheme + "://" + adr.ToString() + "/" + deviceId.ToString(CultureInfo.InvariantCulture);

            lock (_discoveryLock)
            {
                if (!adr.IsMyRouter(adr) && !_discoveredAssets.Contains(newAddress))
                {
                    _discoveredAssets.Add(newAddress);
                }
            }
        }

        /// <summary>
        /// Reads the object-list of the device and describes the present-value of every input, output and value object
        /// as a property, every Notification Class object as an event, and the alarm services as the actions
        /// GetCurrentEvents and AcknowledgeEvent.
        /// </summary>
        public async Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
        {
            string problem = BACnetUri.TryParseBase(assetEndpoint, out string host, out int port, out uint device);
            if (problem != null)
            {
                throw new ArgumentException(problem, nameof(assetEndpoint));
            }

            ThingDescription td = NewThingDescription(assetName, assetEndpoint.Trim());
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(s_browseTimeout);
            await BrowseAsync(td, host, port, device, timeout.Token).ConfigureAwait(false);
            return td;
        }

        /// <summary>
        /// Reports the vendor-name, model-name and firmware-revision (or application-software-version) of the
        /// Device object.
        /// </summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            string problem = BACnetUri.TryParseBase(assetEndpoint, out string host, out int port, out uint device);
            if (problem != null)
            {
                throw new ArgumentException(problem, nameof(assetEndpoint));
            }

            IPAddress address = await ResolveAsync(host, cancellationToken).ConfigureAwait(false);
            using BACnetConnection connection = new(new IPEndPoint(address, port), BACNetAsset.GetLocalIpForTarget(address), null);
            string vendor = await ReadCharacterStringAsync(connection, BACnetUri.DeviceObjectType, device, VendorNameProperty, cancellationToken).ConfigureAwait(false);
            string model = await ReadCharacterStringAsync(connection, BACnetUri.DeviceObjectType, device, ModelNameProperty, cancellationToken).ConfigureAwait(false);
            string version = await ReadCharacterStringAsync(connection, BACnetUri.DeviceObjectType, device, FirmwareRevisionProperty, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(version))
            {
                version = await ReadCharacterStringAsync(connection, BACnetUri.DeviceObjectType, device, ApplicationSoftwareVersionProperty, cancellationToken).ConfigureAwait(false);
            }

            return AssetIdentity.Create(vendor, model, version);
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(td);

            List<uint> notificationClasses = null;
            Dictionary<string, string> actions = null;
            string problem = BACnetUri.TryParseBase(td.Base, out string host, out int port, out uint device);
            problem ??= BACnetForm.TryResolveEvents(td, device, out notificationClasses);
            problem ??= BACnetForm.TryResolveActions(td, device, out actions);
            if (problem != null)
            {
                throw new ArgumentException(problem, nameof(td));
            }

            BACNetAsset asset = td.Events?.Count > 0
                ? new BACNetConditionAsset(td, host, port, device, notificationClasses, actions)
                : new BACNetAsset(td, host, port, device, notificationClasses, actions);
            await asset.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);

            return new AssetConnection(asset, 1);
        }

        /// <summary>
        /// Checks a Form against the binding and creates its tag; the address of the tag is the configuration of the
        /// property, merged from all its Forms, as JSON. A Form that breaks a rule of the binding is rejected with an
        /// <see cref="ArgumentException"/>.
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
            ArgumentNullException.ThrowIfNull(td);
            ArgumentNullException.ThrowIfNull(form);

            string problem = BACnetUri.TryParseBase(td.Base, out _, out _, out uint device);
            if (problem != null)
            {
                throw new ArgumentException(problem, nameof(td));
            }

            (string name, Property property) = FindProperty(td, variableId, BACnetForm.HrefOf(form));
            problem = BACnetForm.TryResolveProperty(td, name ?? variableId, property, form, device, out BACnetTagConfig config);
            if (problem != null)
            {
                throw new ArgumentException($"The BACnet Form of {variableId} is not valid: {problem}");
            }

            BACnetDataType dataType = config.Read?.DataType ?? config.Observe?.DataType ?? config.Write?.DataType;
            return new AssetTag()
            {
                Name = variableId,
                Address = config.ToJson(),
                UnitID = unitId,
                Type = dataType != null && dataType.Kind != BACnetTypeKind.Any
                    ? dataType.Kind.ToString()
                    : property?.Type.ToString() ?? nameof(BACnetTypeKind.Any),
                PollingInterval = PollingInterval,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        private static (string Name, Property Property) FindProperty(ThingDescription td, string variableId, string href)
        {
            if (td?.Properties == null)
            {
                return (null, null);
            }

            (string, Property) match = (null, null);
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                if (property.Value?.Forms == null || !property.Value.Forms.Any(f => BACnetForm.HrefOf(f) == href))
                {
                    continue;
                }

                if (variableId == property.Key || variableId?.EndsWith(":" + property.Key, StringComparison.Ordinal) == true)
                {
                    return (property.Key, property.Value);
                }

                if (match.Item2 == null)
                {
                    match = (property.Key, property.Value);
                }
            }

            return match;
        }

        // ---- browsing ----

        private static ThingDescription NewThingDescription(string assetName, string baseUri) => new()
        {
            Context = ["https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { { Prefix, BindingUri } }],
            Id = ThingDescriptionId.FromAssetName(assetName),
            SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
            Security = ["nosec_sc"],
            Type = ["Thing"],
            Name = assetName,
            Base = baseUri,
            Title = assetName,
            Properties = new Dictionary<string, Property>(StringComparer.Ordinal),
            Actions = new Dictionary<string, TDAction>(StringComparer.Ordinal),
            Events = new Dictionary<string, TDEvent>(StringComparer.Ordinal)
        };

        private static async Task BrowseAsync(ThingDescription td, string host, int port, uint device, CancellationToken cancellationToken)
        {
            IPAddress address = await ResolveAsync(host, cancellationToken).ConfigureAwait(false);

            using BACnetConnection connection = new(new IPEndPoint(address, port), BACNetAsset.GetLocalIpForTarget(address), null);
            bool[] services = await ReadServicesSupportedAsync(connection, device, cancellationToken).ConfigureAwait(false);
            List<(uint Type, uint Instance)> objects = await ReadObjectListAsync(connection, device, cancellationToken).ConfigureAwait(false);
            bool cov = Supports(services, BacnetServicesSupported.SERVICE_SUPPORTED_SUBSCRIBE_COV);

            HashSet<string> eventNames = new(StringComparer.Ordinal);
            HashSet<string> propertyNames = new(StringComparer.Ordinal);
            foreach ((uint objectType, uint instance) in objects)
            {
                PointKind? kind = PointKindOf(objectType);
                if (kind == null && objectType != BACnetUri.NotificationClassObjectType)
                {
                    continue;
                }

                string objectName = await ReadNameAsync(connection, objectType, instance, cancellationToken).ConfigureAwait(false)
                    ?? string.Create(CultureInfo.InvariantCulture, $"{BACnetUri.ObjectTypeName(objectType)}-{instance}");

                if (kind == null)
                {
                    td.Events[UniqueName(objectName, objectType, instance, eventNames)] = NotificationClassEvent(objectType, instance, objectName);
                    continue;
                }

                List<string> stateTexts = kind == PointKind.MultiState
                    ? await ReadStateTextsAsync(connection, objectType, instance, cancellationToken).ConfigureAwait(false)
                    : null;
                string name = UniqueName(objectName, objectType, instance, propertyNames);
                td.Properties[name] = PresentValueProperty(objectType, instance, kind.Value, stateTexts, cov && IsCovObject(objectType));
            }

            if (td.Events.Count > 0)
            {
                if (services == null || Supports(services, BacnetServicesSupported.SERVICE_SUPPORTED_GET_EVENT_INFORMATION))
                {
                    td.Actions[GetCurrentEventsAction] = GetCurrentEvents(device);
                }

                if (services == null || Supports(services, BacnetServicesSupported.SERVICE_SUPPORTED_ACKNOWLEDGE_ALARM))
                {
                    td.Actions[AcknowledgeEventAction] = AcknowledgeEvent(device);
                }
            }

            Log.Logger.Information(
                "BACnet: the device {Device} has {Objects} objects; described {Properties} properties, {Events} events and {Actions} actions.",
                device, objects.Count, td.Properties.Count, td.Events.Count, td.Actions.Count);
        }

        private static bool Supports(bool[] services, BacnetServicesSupported service) =>
            services != null && (int)service < services.Length && services[(int)service];

        /// <summary>The object-name, or with the object identifier appended when another affordance has it already.</summary>
        private static string UniqueName(string name, uint objectType, uint instance, HashSet<string> taken)
        {
            string trimmed = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            string fallback = string.Create(CultureInfo.InvariantCulture, $"{BACnetUri.ObjectTypeName(objectType)}-{instance}");
            string unique = trimmed != null && !taken.Contains(trimmed)
                ? trimmed
                : trimmed != null && !taken.Contains(trimmed + "_" + fallback) ? trimmed + "_" + fallback : fallback;
            taken.Add(unique);
            return unique;
        }

        private enum PointKind
        {
            Analog,
            Binary,
            MultiState,
            Integer,
            Unsigned,
            Double,
            CharacterString
        }

        private static PointKind? PointKindOf(uint objectType) => (BacnetObjectTypes)objectType switch
        {
            BacnetObjectTypes.OBJECT_ANALOG_INPUT or BacnetObjectTypes.OBJECT_ANALOG_OUTPUT or BacnetObjectTypes.OBJECT_ANALOG_VALUE => PointKind.Analog,
            BacnetObjectTypes.OBJECT_BINARY_INPUT or BacnetObjectTypes.OBJECT_BINARY_OUTPUT or BacnetObjectTypes.OBJECT_BINARY_VALUE => PointKind.Binary,
            BacnetObjectTypes.OBJECT_MULTI_STATE_INPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_OUTPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_VALUE => PointKind.MultiState,
            BacnetObjectTypes.OBJECT_INTEGER_VALUE => PointKind.Integer,
            BacnetObjectTypes.OBJECT_POSITIVE_INTEGER_VALUE or BacnetObjectTypes.OBJECT_ACCUMULATOR => PointKind.Unsigned,
            BacnetObjectTypes.OBJECT_LARGE_ANALOG_VALUE => PointKind.Double,
            BacnetObjectTypes.OBJECT_CHARACTERSTRING_VALUE => PointKind.CharacterString,
            _ => null
        };

        /// <summary>The objects whose present-value ASHRAE 135 has report changes of value when the device supports SubscribeCOV.</summary>
        private static bool IsCovObject(uint objectType) => (BacnetObjectTypes)objectType is
            BacnetObjectTypes.OBJECT_ANALOG_INPUT or BacnetObjectTypes.OBJECT_ANALOG_OUTPUT or BacnetObjectTypes.OBJECT_ANALOG_VALUE
            or BacnetObjectTypes.OBJECT_BINARY_INPUT or BacnetObjectTypes.OBJECT_BINARY_OUTPUT or BacnetObjectTypes.OBJECT_BINARY_VALUE
            or BacnetObjectTypes.OBJECT_MULTI_STATE_INPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_OUTPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_VALUE;

        /// <summary>Inputs and accumulators are read-only; the present-value of outputs and value objects is commanded.</summary>
        private static bool IsReadOnly(uint objectType) => (BacnetObjectTypes)objectType is
            BacnetObjectTypes.OBJECT_ANALOG_INPUT or BacnetObjectTypes.OBJECT_BINARY_INPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_INPUT
            or BacnetObjectTypes.OBJECT_ACCUMULATOR;

        private static Property PresentValueProperty(uint objectType, uint instance, PointKind kind, List<string> stateTexts, bool observable)
        {
            string href = string.Create(CultureInfo.InvariantCulture, $"./{objectType},{instance}/{BACnetUri.PresentValue}");
            bool readOnly = IsReadOnly(objectType);
            (TypeEnum type, JObject dataType) = kind switch
            {
                PointKind.Analog => (TypeEnum.Number, DataType("Real")),
                PointKind.Binary => (TypeEnum.Boolean, DataType("Enumerated", ValueMap([(0L, new JValue(false)), (1L, new JValue(true))]))),
                PointKind.MultiState when stateTexts?.Count > 0 =>
                    (TypeEnum.String, DataType("Unsigned", ValueMap(stateTexts.Select((text, i) => ((long)i + 1, (JToken)text))))),
                PointKind.MultiState => (TypeEnum.Integer, DataType("Unsigned")),
                PointKind.Integer => (TypeEnum.Integer, DataType("Signed")),
                PointKind.Unsigned => (TypeEnum.Integer, DataType("Unsigned")),
                PointKind.Double => (TypeEnum.Number, DataType("Double")),
                _ => (TypeEnum.String, DataType("String"))
            };

            List<object> forms = new()
            {
                Form(href, BACnetOps.ReadPropertyService, dataType, BACnetOps.ReadProperty)
            };

            if (!readOnly)
            {
                forms.Add(Form(href, BACnetOps.WritePropertyService, dataType, BACnetOps.WriteProperty));
            }

            if (observable)
            {
                forms.Add(Form(href, BACnetOps.SubscribeCovService, dataType, BACnetOps.ObserveProperty, BACnetOps.UnobserveProperty));
            }

            return new Property
            {
                Type = type,
                Description = string.Create(CultureInfo.InvariantCulture, $"The present-value of {BACnetUri.ObjectTypeName(objectType)} {instance}."),
                ReadOnly = readOnly,
                Observable = observable,
                Forms = forms.ToArray()
            };
        }

        private static JObject Form(string href, string service, JObject dataType, params string[] ops)
        {
            JObject form = new()
            {
                ["href"] = href,
                ["contentType"] = BACnetOps.ContentType,
                ["op"] = ops.Length == 1 ? new JValue(ops[0]) : new JArray(ops),
                [Prefix + ":usesService"] = service
            };

            if (dataType != null)
            {
                form[Prefix + ":hasDataType"] = dataType.DeepClone();
            }

            return form;
        }

        private static JObject DataType(string type, JArray valueMap = null)
        {
            JObject dataType = new() { ["@type"] = Prefix + ":" + type };
            if (valueMap != null)
            {
                dataType[Prefix + ":hasValueMap"] = valueMap;
            }

            return dataType;
        }

        private static JArray ValueMap(IEnumerable<(long Protocol, JToken Logical)> entries)
        {
            JArray map = new();
            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach ((long protocol, JToken logical) in entries)
            {
                // a value map needs distinct logical values; a repeated state text stays unmapped
                if (seen.Add(logical.ToString(Newtonsoft.Json.Formatting.None)))
                {
                    map.Add(new JObject { [Prefix + ":hasProtocolVal"] = protocol, [Prefix + ":hasLogicalVal"] = logical });
                }
            }

            return map;
        }

        private static TDEvent NotificationClassEvent(uint objectType, uint instance, string objectName)
        {
            string href = string.Create(CultureInfo.InvariantCulture, $"./{objectType},{instance}/{BACnetOps.RecipientList}");
            return new TDEvent
            {
                Title = objectName,
                Description = string.Create(CultureInfo.InvariantCulture, $"The event notifications of notification-class {instance}."),
                Data = EventSchema(),
                Forms =
                [
                    Form(href, BACnetOps.AddListElementService, null, BACnetOps.SubscribeEvent),
                    Form(href, BACnetOps.RemoveListElementService, null, BACnetOps.UnsubscribeEvent)
                ]
            };
        }

        private static JObject EventSchema() => new()
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["source"] = new JObject { ["type"] = "string", ["description"] = "The object that generated the event, bacnet://device/object-type,instance." },
                ["time"] = new JObject { ["type"] = "string", ["format"] = "date-time" },
                ["prio"] = new JObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 255 },
                ["message"] = new JObject { ["type"] = "string" },
                ["ackReq"] = new JObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 1 },
                ["toState"] = new JObject { ["type"] = "string" },
                ["eventType"] = new JObject { ["type"] = "string", ["enum"] = new JArray("regular", "ack") },
                ["values"] = new JObject { ["type"] = "object" },
                ["inactive"] = new JObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 1 }
            }
        };

        private static TDAction GetCurrentEvents(uint device) => new()
        {
            Input = new TDArguments
            {
                Type = TypeEnum.Object,
                Properties = new Dictionary<string, Property>(StringComparer.Ordinal)
                {
                    ["lastReceivedSource"] = new Property { Type = TypeEnum.String, Description = "The last object of the previous page, bacnet://device/object-type,instance; empty for the first page." }
                }
            },
            Output = new TDArguments
            {
                Type = TypeEnum.Object,
                Properties = new Dictionary<string, Property>(StringComparer.Ordinal)
                {
                    ["currentEvents"] = new Property { Type = TypeEnum.String, Description = "The active and unacknowledged events, a JSON array of event payloads." },
                    ["moreEvents"] = new Property { Type = TypeEnum.Boolean, Description = "True when the device has more events than this page." }
                }
            },
            Forms = [DeviceForm(device, BACnetOps.GetEventInfoService)]
        };

        private static TDAction AcknowledgeEvent(uint device) => new()
        {
            Input = new TDArguments
            {
                Type = TypeEnum.Object,
                Properties = new Dictionary<string, Property>(StringComparer.Ordinal)
                {
                    ["source"] = new Property { Type = TypeEnum.String, Description = "The object of the event, bacnet://device/object-type,instance." },
                    ["toState"] = new Property { Type = TypeEnum.String, Description = "The state the event is a transition to: offnormal, fault or normal." },
                    ["eventTime"] = new Property { Type = TypeEnum.String, Description = "The time stamp of the event, as the event reports it." },
                    ["ackSource"] = new Property { Type = TypeEnum.String, Description = "Who acknowledges the event." },
                    ["ackTime"] = new Property { Type = TypeEnum.String, Description = "When the event is acknowledged; now when empty." }
                },
                Required = ["source", "toState", "eventTime"]
            },
            Forms = [DeviceForm(device, BACnetOps.AcknowledgeAlarmService)]
        };

        private static JObject DeviceForm(uint device, string service) => new()
        {
            ["href"] = string.Create(CultureInfo.InvariantCulture, $"./{BACnetUri.DeviceObjectType},{device}"),
            ["contentType"] = BACnetOps.ContentType,
            ["op"] = BACnetOps.InvokeAction,
            [Prefix + ":usesService"] = service
        };

        // ---- reading the device ----

        private static async Task<byte[]> ReadAsync(BACnetConnection connection, uint objectType, uint instance, uint propertyId, uint? index, CancellationToken cancellationToken)
        {
            BACnetWriter writer = new();
            writer.ObjectIdentifier(objectType, instance, 0);
            writer.Unsigned(propertyId, 1);
            if (index is uint arrayIndex)
            {
                writer.Unsigned(arrayIndex, 2);
            }

            byte[] ack = await connection.RequestAsync(BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY, writer.ToArray(), cancellationToken).ConfigureAwait(false);
            BACnetReader reader = new(ack ?? []);
            reader.ReadContextObjectId(0);
            reader.ReadContextUnsigned(1);
            if (reader.IsContext(2))
            {
                reader.ReadContext(2);
            }

            return BACNetAsset.ReadEnclosed(reader, 3);
        }

        /// <summary>The protocol-services-supported of the device, or null when it cannot be read.</summary>
        private static async Task<bool[]> ReadServicesSupportedAsync(BACnetConnection connection, uint device, CancellationToken cancellationToken)
        {
            try
            {
                byte[] data = await ReadAsync(connection, BACnetUri.DeviceObjectType, device, ProtocolServicesSupportedProperty, null, cancellationToken).ConfigureAwait(false);
                byte[] content = new BACnetReader(data).ReadApplication(out BACnetTag tag);
                return tag.Number == BACnetApplicationTag.BitString ? BACnetCodec.DecodeBitString(content) : null;
            }
            catch (Exception ex) when ((ex is BACnetRequestException request && !request.IsTimeout) || ex is FormatException)
            {
                Log.Logger.Information("BACnet: the protocol-services-supported of the device {Device} cannot be read: {Message}", device, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The object-list of the device: whole, else element by element, for a device that cannot send the whole
        /// list without segmentation.
        /// </summary>
        private static async Task<List<(uint Type, uint Instance)>> ReadObjectListAsync(BACnetConnection connection, uint device, CancellationToken cancellationToken)
        {
            List<(uint, uint)> objects = new();
            try
            {
                byte[] data = await ReadAsync(connection, BACnetUri.DeviceObjectType, device, ObjectListProperty, null, cancellationToken).ConfigureAwait(false);
                BACnetReader reader = new(data);
                while (!reader.AtEnd && objects.Count < MaxObjects)
                {
                    objects.Add(ReadObjectId(reader));
                }

                return objects;
            }
            catch (BACnetRequestException ex) when (!ex.IsTimeout)
            {
                Log.Logger.Information("BACnet: the object-list of the device {Device} is read element by element: {Message}", device, ex.Message);
            }

            byte[] count = await ReadAsync(connection, BACnetUri.DeviceObjectType, device, ObjectListProperty, 0, cancellationToken).ConfigureAwait(false);
            ulong length = BACnetCodec.DecodeUnsigned(new BACnetReader(count).ReadApplication(out _));
            for (uint index = 1; index <= Math.Min(length, MaxObjects); index++)
            {
                byte[] element = await ReadAsync(connection, BACnetUri.DeviceObjectType, device, ObjectListProperty, index, cancellationToken).ConfigureAwait(false);
                objects.Add(ReadObjectId(new BACnetReader(element)));
            }

            return objects;
        }

        private static (uint Type, uint Instance) ReadObjectId(BACnetReader reader)
        {
            byte[] content = reader.ReadApplication(out BACnetTag tag);
            if (tag.Number != BACnetApplicationTag.ObjectIdentifier)
            {
                throw new FormatException($"The object-list holds the application tag {tag.Number} where an ObjectIdentifier is expected.");
            }

            return BACnetCodec.DecodeObjectId(content);
        }

        private static async Task<IPAddress> ResolveAsync(string host, CancellationToken cancellationToken) =>
            IPAddress.TryParse(host.Trim('[', ']'), out IPAddress parsed)
                ? parsed
                : (await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? throw new SocketException((int)SocketError.HostNotFound);

        private static Task<string> ReadNameAsync(BACnetConnection connection, uint objectType, uint instance, CancellationToken cancellationToken)
            => ReadCharacterStringAsync(connection, objectType, instance, ObjectNameProperty, cancellationToken);

        /// <summary>A CharacterString property, or null when the object does not have it.</summary>
        private static async Task<string> ReadCharacterStringAsync(BACnetConnection connection, uint objectType, uint instance, uint propertyId, CancellationToken cancellationToken)
        {
            try
            {
                byte[] data = await ReadAsync(connection, objectType, instance, propertyId, null, cancellationToken).ConfigureAwait(false);
                byte[] content = new BACnetReader(data).ReadApplication(out BACnetTag tag);
                return tag.Number == BACnetApplicationTag.CharacterString ? BACnetCodec.DecodeCharacterString(content) : null;
            }
            catch (Exception ex) when ((ex is BACnetRequestException request && !request.IsTimeout) || ex is FormatException)
            {
                return null;
            }
        }

        private static async Task<List<string>> ReadStateTextsAsync(BACnetConnection connection, uint objectType, uint instance, CancellationToken cancellationToken)
        {
            try
            {
                byte[] data = await ReadAsync(connection, objectType, instance, StateTextProperty, null, cancellationToken).ConfigureAwait(false);
                List<string> texts = new();
                BACnetReader reader = new(data);
                while (!reader.AtEnd)
                {
                    byte[] content = reader.ReadApplication(out BACnetTag tag);
                    if (tag.Number != BACnetApplicationTag.CharacterString)
                    {
                        return null;
                    }

                    texts.Add(BACnetCodec.DecodeCharacterString(content));
                }

                return texts;
            }
            catch (Exception ex) when ((ex is BACnetRequestException request && !request.IsTimeout) || ex is FormatException)
            {
                return null;
            }
        }
    }
}
