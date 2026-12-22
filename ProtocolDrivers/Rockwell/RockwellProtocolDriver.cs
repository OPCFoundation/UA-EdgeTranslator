namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using libplctag;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Security;
    using System.Text;

    public class RockwellProtocolDriver : IProtocolDriver
    {
        // libplctag.NativeImport extracts the native library matching the current
        // OS/architecture into AppContext.BaseDirectory (the host's /app), but this
        // driver runs in its own plugin load context from /app/drivers/rockwell, so
        // default probing never looks there. Point the "plctag" import at the
        // extracted file explicitly; returning IntPtr.Zero falls back to default
        // probing.
        static RockwellProtocolDriver()
        {
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(libplctag.NativeImport.plctag).Assembly, ResolvePlcTagNativeLibrary);
            }
            catch (InvalidOperationException)
            {
                // A resolver is already registered for this assembly instance.
            }
        }

        private static IntPtr ResolvePlcTagNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (libraryName != "plctag")
            {
                return IntPtr.Zero;
            }

            string fileName = OperatingSystem.IsWindows() ? "plctag.dll"
                : OperatingSystem.IsMacOS() ? "libplctag.dylib"
                : "libplctag.so";

            return NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, fileName), out IntPtr handle) ? handle : IntPtr.Zero;
        }

        public string Scheme => "eip";

        public string WoTBindingUri => EIPForm.BindingNamespace;

        // Cache of UDT definitions resolved during BrowseAndGenerateTD, keyed by UDT type ID.
        // Avoids re-reading the same UDT definition from the PLC when multiple tags share a type.
        private readonly Dictionary<int, EIPStructureDefinition> _udtDefinitionCache = new();

        /// <summary>
        /// Cache of assets created by this driver, keyed by asset name.
        /// Used to register UDT definitions on the asset during tag creation.
        /// </summary>
        private readonly Dictionary<string, RockwellAsset> _assets = new();

        // ListIdentity discovery waits on a blocking UDP receive, so it runs on the thread pool.
        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.Run<IReadOnlyList<string>>(Discover, cancellationToken);

        // libplctag is synchronous.
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
            => Task.FromResult(BrowseAndGenerateTD(assetName, assetEndpoint));

        /// <summary>Reports the vendor, product name and revision the device returns for ListIdentity.</summary>
        public async Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
        {
            if (!EipEndpoint.TryParse(assetEndpoint, out EipEndpoint endpoint))
            {
                throw new ArgumentException($"Expected Rockwell PLC address in the format eip://host[:port][/route-path]/, not '{assetEndpoint}'.", nameof(assetEndpoint));
            }

            EipIdentity identity = await EipListIdentity.QueryAsync(endpoint.Host, endpoint.Port, cancellationToken).ConfigureAwait(false);
            return identity?.ToAssetIdentity();
        }

        private List<string> Discover()
        {
            List<string> assets = new();

            // Ethernet/IP uses the broadcast message "ListIdentity" (command 0x63) to discover PLCs on the network
            (IPAddress localIp, IPAddress broadcastAddress) = GetDiscoveryInterface();

            try
            {
                using var udpClient = new UdpClient(AddressFamily.InterNetwork);
                udpClient.EnableBroadcast = true;

                // Bind to the chosen interface so the broadcast leaves on the PLC network,
                // not on a Docker/WSL/VPN adapter the OS might prefer.
                udpClient.Client.Bind(new IPEndPoint(localIp, 0));

                var listIdentityMessage = new byte[24];
                listIdentityMessage[0] = 0x63;

                udpClient.Send(listIdentityMessage, listIdentityMessage.Length, new IPEndPoint(broadcastAddress, EipEndpoint.DefaultPort));
                Log.Logger.Information("Ethernet/IP discovery: sent ListIdentity from {LocalIp} to {Broadcast}.", localIp, broadcastAddress);

                udpClient.Client.ReceiveTimeout = 3000;
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);

                while (DateTime.UtcNow < deadline)
                {
                    var receiveEndPoint = new IPEndPoint(IPAddress.Any, 0);
                    byte[] response;
                    try
                    {
                        response = udpClient.Receive(ref receiveEndPoint);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // ICMP port unreachable from some host; keep listening
                        continue;
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        break;
                    }

                    // only accept ListIdentity replies
                    if (response.Length < 24 || response[0] != 0x63 || response[1] != 0x00)
                    {
                        continue;
                    }

                    if (receiveEndPoint.Address.Equals(localIp))
                    {
                        continue;
                    }

                    // W3C EtherNet/IP binding form: eip://host/1,0/
                    if (EipEndpoint.TryParse("eip://" + receiveEndPoint.Address, out EipEndpoint endpoint))
                    {
                        string uri = endpoint.ToBaseUri();
                        if (!assets.Contains(uri))
                        {
                            Log.Logger.Information("Ethernet/IP discovery: received response from {Address}.", receiveEndPoint.Address);
                            assets.Add(uri);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Ethernet/IP discovery failed.");
            }

            return assets;
        }

        /// <summary>
        /// Picks the local IPv4 interface and its subnet broadcast address for discovery:
        /// ROCKWELL_LOCAL_IP if set, else the first operational, non-loopback, non-tunnel
        /// interface with an IPv4 default gateway (skips Docker/WSL/VPN adapters).
        /// </summary>
        private static (IPAddress Local, IPAddress Broadcast) GetDiscoveryInterface()
        {
            string configured = Environment.GetEnvironmentVariable("ROCKWELL_LOCAL_IP");
            IPAddress configuredIp = null;
            if (!string.IsNullOrWhiteSpace(configured) && !IPAddress.TryParse(configured.Trim(), out configuredIp))
            {
                Log.Logger.Warning("Ethernet/IP discovery: ignoring invalid ROCKWELL_LOCAL_IP {Value}.", configured);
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
                bool hasIpv4Gateway = props.GatewayAddresses.Any(gw =>
                    gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any));

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    bool match = configuredIp != null ? addr.Address.Equals(configuredIp) : hasIpv4Gateway;
                    if (match)
                    {
                        Log.Logger.Information("Ethernet/IP discovery: using local interface {LocalIp} ({Interface}).", addr.Address, nic.Name);
                        return (addr.Address, GetSubnetBroadcast(addr.Address, addr.IPv4Mask));
                    }
                }
            }

            Log.Logger.Warning("Ethernet/IP discovery: no IPv4 interface with a default gateway found; using 255.255.255.255. Set ROCKWELL_LOCAL_IP to choose one.");
            return (IPAddress.Any, IPAddress.Broadcast);
        }

        private static IPAddress GetSubnetBroadcast(IPAddress address, IPAddress mask)
        {
            if (mask == null || mask.Equals(IPAddress.Any))
            {
                return IPAddress.Broadcast;
            }

            byte[] ip = address.GetAddressBytes();
            byte[] m = mask.GetAddressBytes();
            var result = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                result[i] = (byte)(ip[i] | ~m[i]);
            }

            return new IPAddress(result);
        }

        private ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint)
        {
            ThingDescription td = new()
            {
                Context = new string[1] { "https://www.w3.org/2022/wot/td/v1.1" },
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = assetEndpoint,
                Title = assetName,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            if (!EipEndpoint.TryParse(td.Base, out EipEndpoint endpoint))
            {
                throw new Exception("Expected Rockwell PLC address in the format eip://host[:port][/route-path]/!");
            }

            // The binding wants the route path in base, which must end in / so relative
            // tag hrefs resolve below it, and the binding vocabulary in the context.
            td.Base = endpoint.ToBaseUri();
            td.Context = ["https://www.w3.org/2022/wot/td/v1.1", new Dictionary<string, string> { [EIPForm.Prefix] = EIPForm.BindingNamespace }];

            // Browsing reads the Logix tag list, so the controller is a Logix family.
            td.AdditionalData = new Dictionary<string, object> { [EIPControllers.Term] = EIPController.ControlLogix.ToString() };

            string gateway = endpoint.Gateway;
            string routePath = endpoint.RoutePath;

            // Clear the UDT cache for each new browse
            _udtDefinitionCache.Clear();

            Tag tags = new()
            {
                Gateway = gateway,
                Path = routePath,
                PlcType = PlcType.ControlLogix,
                Protocol = Protocol.ab_eip,
                Name = "@tags",
                Timeout = TimeSpan.FromSeconds(10),
            };

            tags.Read();
            var tagInfos = DecodeAllTags(tags);
            foreach (var tag in tagInfos)
            {
                if (!IsTag(tag))
                {
                    // not interested in anything that is not a tag
                    continue;
                }

                if (TagIsUdt(tag))
                {
                    var udtTypeId = GetUdtId(tag);

                    // Recursively build the structure definition, resolving nested UDTs
                    EIPStructureDefinition structDef = ResolveUdtDefinition(gateway, routePath, udtTypeId);

                    Log.Logger.Information($"EIP Tag: Id={tag.Name} UDT={structDef.TypeName}");

                    string propertyName = tag.Name;
                    string assetNamespaceUri = "http://opcfoundation.org/UA/" + assetName + "/";

                    EIPForm form = new()
                    {
                        Href = EipTagReference.ToHref(propertyName),
                        Op = [Op.Readproperty, Op.Observeproperty, Op.Writeproperty],
                        PollingTime = 1000,
                        StructureDefinition = structDef,
                        Dimensions = ArrayDimensions(tag)
                    };

                    Property property = new()
                    {
                        Type = TypeEnum.Object,
                        ReadOnly = false,
                        Observable = true,
                        OpcUaType = $"nsu={assetNamespaceUri};s={structDef.TypeName}Type",
                        Forms = [form]
                    };

                    // Proposed array extension: an array of this structure.
                    if (form.IsArray)
                    {
                        property.Items = new ArrayItems { Type = TypeEnum.Object };
                        property.Type = TypeEnum.Array;
                        property.MinItems = form.EffectiveElementCount;
                        property.MaxItems = form.EffectiveElementCount;
                    }

                    if (!td.Properties.ContainsKey(propertyName))
                    {
                        td.Properties.Add(propertyName, property);
                    }
                }
                else
                {
                    EIPTypeString primitiveType;
                    try
                    {
                        // The low byte is the atomic type; the high bits carry array dimensions.
                        primitiveType = ParseDataType((ushort)(tag.Type & 0xFF));
                    }
                    catch (NotSupportedException ex)
                    {
                        // The binding forbids decoding an unsupported type as another one.
                        Log.Logger.Warning($"EIP Tag: Id={tag.Name} skipped: {ex.Message}");
                        continue;
                    }

                    // Proposed array extension: the type word carries the number of array
                    // dimensions in bits 13-14 and the tag list their sizes.
                    int[] dimensions = ArrayDimensions(tag);
                    if (dimensions != null && (primitiveType == EIPTypeString.BOOL || primitiveType == EIPTypeString.STRING))
                    {
                        Log.Logger.Warning($"EIP Tag: Id={tag.Name} skipped: arrays of {primitiveType} are not supported.");
                        continue;
                    }

                    Log.Logger.Information($"EIP Tag: Id={tag.Name} Type=" + primitiveType + (dimensions != null ? "[" + string.Join(",", dimensions) + "]" : string.Empty));

                    string properyName = tag.Name;

                    EIPForm form = new()
                    {
                        Href = EipTagReference.ToHref(properyName),
                        Op = [Op.Readproperty, Op.Observeproperty, Op.Writeproperty],
                        PollingTime = 1000,
                        Type = primitiveType,
                        Dimensions = dimensions
                    };

                    Property property = new()
                    {
                        Type = WotTypeOf(form.Type.Value),
                        ReadOnly = false,
                        Observable = true,
                        OpcUaType = primitiveType is EIPTypeString.ULINT or EIPTypeString.LWORD ? Property.UInt64MapToType : null,
                        Forms = [form]
                    };

                    if (form.IsArray)
                    {
                        property.Items = new ArrayItems { Type = property.Type };
                        EIPTypes.Bounds(primitiveType, out long? itemMin, out long? itemMax);
                        property.Items.Minimum = itemMin;
                        property.Items.Maximum = itemMax;
                        property.Type = TypeEnum.Array;
                        property.MinItems = form.EffectiveElementCount;
                        property.MaxItems = form.EffectiveElementCount;
                    }
                    else
                    {
                        EIPTypes.Bounds(primitiveType, out long? min, out long? max);
                        property.Minimum = min;
                        property.Maximum = max;
                    }

                    if (!td.Properties.ContainsKey(properyName))
                    {
                        td.Properties.Add(properyName, property);
                    }
                }
            }

            return td;
        }

        /// <summary>
        /// Resolves a UDT type ID into a full EIPStructureDefinition, recursively
        /// resolving any nested UDT fields. Results are cached by type ID so each
        /// UDT is only read from the PLC once.
        /// </summary>
        private EIPStructureDefinition ResolveUdtDefinition(string gateway, string routePath, int udtTypeId)
        {
            if (_udtDefinitionCache.TryGetValue(udtTypeId, out EIPStructureDefinition cached))
            {
                return cached;
            }

            Tag udtTag = new() {
                Gateway = gateway,
                Path = routePath,
                PlcType = PlcType.ControlLogix,
                Protocol = Protocol.ab_eip,
                Name = $"@udt/{udtTypeId}",
            };

            udtTag.Read();
            var udt = DecodeUdtInfo(udtTag);

            EIPStructureDefinition structDef = new()
            {
                TypeName = udt.Name,
                Size = udt.Size > 0 ? (int?)udt.Size : null,
                Fields = new EIPFieldDefinition[udt.NumFields]
            };

            for (int i = 0; i < udt.NumFields; i++)
            {
                var field = udt.Fields[i];

                // An array member: the template's member info word holds its element count.
                int[] memberDimensions = (field.Type & TYPE_IS_ARRAY_MEMBER) != 0 && field.Metadata > 0 ? [field.Metadata] : null;

                if (FieldIsUdt(field))
                {
                    // Nested UDT: recursively resolve its definition
                    int nestedUdtTypeId = GetFieldUdtId(field);
                    EIPStructureDefinition nestedDef = ResolveUdtDefinition(gateway, routePath, nestedUdtTypeId);

                    structDef.Fields[i] = new EIPFieldDefinition {
                        Name = field.Name,
                        ByteOffset = (int)field.Offset,
                        StructureDefinition = nestedDef,
                        Dimensions = memberDimensions
                    };

                    Log.Logger.Information(
                        $"  Field: {field.Name} -> nested UDT '{nestedDef.TypeName}' at offset {field.Offset}");
                }
                else
                {
                    ushort atomicType = memberDimensions != null ? (ushort)(field.Type & 0xFF) : field.Type;
                    structDef.Fields[i] = new EIPFieldDefinition {
                        Name = field.Name,
                        Type = ParseDataType(atomicType),
                        ByteOffset = (int)field.Offset,
                        BitOffset = memberDimensions == null && IsBool(field.Type) ? BitOf(field) : null,
                        Dimensions = memberDimensions
                    };
                }
            }

            _udtDefinitionCache[udtTypeId] = structDef;
            return structDef;
        }

        /// <summary>The bit of a template member type that marks an array member.</summary>
        private const ushort TYPE_IS_ARRAY_MEMBER = 0x2000;

        /// <summary>
        /// Checks whether a UDT field is itself a nested UDT (struct).
        /// Uses the same bit mask as TagIsUdt but on the field's element type.
        /// </summary>
        private static bool FieldIsUdt(UdtFieldInfo field)
        {
            const ushort TYPE_IS_STRUCT = 0x8000;
            const ushort TYPE_IS_SYSTEM = 0x1000;

            return (field.Type & TYPE_IS_STRUCT) != 0 && (field.Type & TYPE_IS_SYSTEM) == 0;
        }

        /// <summary>
        /// Extracts the UDT type ID from a nested UDT field's element type.
        /// </summary>
        private static int GetFieldUdtId(UdtFieldInfo field)
        {
            const ushort TYPE_UDT_ID_MASK = 0x0FFF;
            return field.Type & TYPE_UDT_ID_MASK;
        }

        /// <summary>
        /// Scans all properties in the TD for eip:structureDefinition entries and
        /// creates corresponding OPC UA StructureType DataType nodes in the asset's namespace.
        /// Nested UDTs are created bottom-up (dependencies first) via recursion.
        /// Called by UANodeManager after namespace setup, before AddNodeForWoTForm().
        /// </summary>
        public void RegisterStructureTypes(ThingDescription td, UANodeManager nodeManager)
        {
            if (td?.Properties == null || td.Properties.Count == 0)
            {
                return;
            }

            string assetNamespaceUri = "http://opcfoundation.org/UA/" + td.Name + "/";
            ushort assetNamespaceIndex = (ushort)nodeManager.Server.NamespaceUris.GetIndex(assetNamespaceUri);

            // Track which type names we've already created to avoid duplicates
            // (multiple tags can share the same UDT type)
            HashSet<string> registeredTypes = new();

            foreach (var property in td.Properties)
            {
                if (property.Value.Forms == null)
                {
                    continue;
                }

                foreach (object formObj in property.Value.Forms)
                {
                    EIPForm eipForm;
                    try
                    {
                        eipForm = JsonConvert.DeserializeObject<EIPForm>(formObj.ToString());
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error($"Failed to parse EIP form for property '{property.Key}': {ex.Message}");
                        continue;
                    }

                    if (eipForm?.StructureDefinition == null)
                    {
                        continue;
                    }

                    // Recursively register this type and all its nested dependencies
                    RegisterStructureTypeRecursive(
                        eipForm.StructureDefinition,
                        nodeManager,
                        assetNamespaceIndex,
                        registeredTypes);
                }
            }
        }

        /// <summary>
        /// Recursively registers an EIP structure definition as an OPC UA DataType.
        /// Nested UDT fields are registered first (depth-first) so that when a parent
        /// type is created, the DataType NodeIds for its nested fields already exist.
        /// </summary>
        private static void RegisterStructureTypeRecursive(
            EIPStructureDefinition structDef,
            UANodeManager nodeManager,
            ushort namespaceIndex,
            HashSet<string> registeredTypes)
        {
            if (structDef?.TypeName == null || registeredTypes.Contains(structDef.TypeName))
            {
                return;
            }

            // Depth-first: register nested types before the parent
            if (structDef.Fields != null)
            {
                foreach (var field in structDef.Fields)
                {
                    if (field.StructureDefinition != null)
                    {
                        RegisterStructureTypeRecursive(
                            field.StructureDefinition,
                            nodeManager,
                            namespaceIndex,
                            registeredTypes);
                    }
                }
            }

            CreateStructureDataType(structDef, nodeManager, namespaceIndex);
            registeredTypes.Add(structDef.TypeName);

            Log.Logger.Information(
                $"Registered OPC UA StructureType '{structDef.TypeName}' " +
                $"with {structDef.Fields?.Length ?? 0} fields");
        }

        /// <summary>
        /// Creates an OPC UA DataTypeState node with StructureDefinition and
        /// Default Binary encoding. For fields that are nested UDTs, the
        /// StructureField.DataType points to the nested type's NodeId (which
        /// must already exist — ensured by depth-first registration).
        /// Plus a Binary Schema type dictionary entry so legacy clients can
        /// decode the structure.
        /// </summary>
        private static void CreateStructureDataType(
            EIPStructureDefinition structDef,
            UANodeManager nodeManager,
            ushort namespaceIndex)
        {
            NodeId dataTypeNodeId = new(structDef.TypeName + "Type", namespaceIndex);

            // Check if this type already exists (e.g. loaded from a Companion Spec)
            if (nodeManager.Find(dataTypeNodeId) != null)
            {
                return;
            }

            // --- 1. DataType node ---
            DataTypeState dataTypeNode = new() {
                SymbolicName = structDef.TypeName,
                NodeId = dataTypeNodeId,
                BrowseName = new QualifiedName(structDef.TypeName + "Type", namespaceIndex),
                DisplayName = new LocalizedText("en", structDef.TypeName + "Type"),
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                IsAbstract = false,
                SuperTypeId = DataTypeIds.Structure
            };

            // StructureDefinition with fields
            StructureDefinition structureDefinition = new() {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure
            };

            List<StructureField> fields = new();
            if (structDef.Fields != null)
            {
                foreach (EIPFieldDefinition eipField in structDef.Fields)
                {
                    NodeId fieldDataType = eipField.StructureDefinition != null
                        ? new NodeId(eipField.StructureDefinition.TypeName + "Type", namespaceIndex)
                        : MapEIPTypeToOpcUaDataType(eipField.Type);

                    fields.Add(new StructureField() {
                        Name = eipField.Name,
                        Description = new LocalizedText("en", eipField.Description ?? string.Empty),
                        DataType = fieldDataType,
                        ValueRank = eipField.IsArray ? ValueRanks.OneDimension : ValueRanks.Scalar,
                        ArrayDimensions = default,
                        MaxStringLength = 0,
                        IsOptional = false
                    });
                }
            }

            structureDefinition.Fields = new ArrayOf<StructureField>(fields.ToArray());

            // --- 2. Default Binary encoding node ---
            NodeId encodingNodeId = new(structDef.TypeName + "Type_Encoding_DefaultBinary", namespaceIndex);
            BaseObjectState encodingNode = new(null)
            {
                SymbolicName = "Default Binary",
                NodeId = encodingNodeId,
                BrowseName = new QualifiedName("Default Binary", 0),
                DisplayName = new LocalizedText("en", "Default Binary"),
                TypeDefinitionId = ObjectTypeIds.DataTypeEncodingType,
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None
            };

            structureDefinition.DefaultEncodingId = encodingNodeId;
            dataTypeNode.DataTypeDefinition = new ExtensionObject(structureDefinition);

            // Wire DataType <-> Encoding using HasEncoding only (NOT AddChild which uses HasComponent)
            dataTypeNode.AddReference(ReferenceTypeIds.HasSubtype, true, DataTypeIds.Structure);
            dataTypeNode.AddReference(ReferenceTypeIds.HasEncoding, false, encodingNode.NodeId);
            encodingNode.AddReference(ReferenceTypeIds.HasEncoding, true, dataTypeNode.NodeId);

            // Add both nodes individually (no parent-child — they're linked by HasEncoding)
            nodeManager.AddPredefinedNodePublic(dataTypeNode);
            nodeManager.AddPredefinedNodePublic(encodingNode);

            // --- 3. Binary Schema type dictionary ---
            string namespaceUri = nodeManager.Server.NamespaceUris.GetString(namespaceIndex);
            NodeId dictionaryNodeId = new(namespaceUri + ".BinarySchema", namespaceIndex);
            BaseDataVariableState dictionary = nodeManager.Find(dictionaryNodeId) as BaseDataVariableState;

            bool dictionaryIsNew = (dictionary == null);
            if (dictionaryIsNew)
            {
                dictionary = new BaseDataVariableState(null) {
                    NodeId = dictionaryNodeId,
                    SymbolicName = namespaceUri + ".BinarySchema",
                    BrowseName = new QualifiedName(namespaceUri, namespaceIndex),
                    DisplayName = new LocalizedText("en", namespaceUri),
                    WriteMask = AttributeWriteMask.None,
                    UserWriteMask = AttributeWriteMask.None,
                    TypeDefinitionId = VariableTypeIds.DataTypeDictionaryType,
                    DataType = DataTypeIds.ByteString,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                };

                // Link to OPC Binary type system
                dictionary.AddReference(
                    ReferenceTypeIds.HasComponent, true,
                    ObjectIds.OPCBinarySchema_TypeSystem);

                var typeSystemNode = nodeManager.Find(ObjectIds.OPCBinarySchema_TypeSystem);
                typeSystemNode?.AddReference(
                    ReferenceTypeIds.HasComponent, false,
                    dictionaryNodeId);

                // NamespaceUri property — add as child BEFORE registering the dictionary
                PropertyState<string> nsProperty = PropertyState<string>.With<VariantBuilder>(dictionary);
                nsProperty.NodeId = new NodeId(namespaceUri + ".BinarySchema.NamespaceUri", namespaceIndex);
                nsProperty.BrowseName = new QualifiedName("NamespaceUri", 0);
                nsProperty.DisplayName = new LocalizedText("en", "NamespaceUri");
                nsProperty.ReferenceTypeId = ReferenceTypeIds.HasProperty;
                nsProperty.TypeDefinitionId = VariableTypeIds.PropertyType;
                nsProperty.DataType = DataTypeIds.String;
                nsProperty.ValueRank = ValueRanks.Scalar;
                nsProperty.AccessLevel = AccessLevels.CurrentRead;
                nsProperty.UserAccessLevel = AccessLevels.CurrentRead;
                nsProperty.Value = namespaceUri;

                // AddChild here is fine — dictionary hasn't been added to the node manager yet
                dictionary.AddChild(nsProperty);
            }

            // --- 4. DataTypeDescription for this structure type ---
            NodeId descriptionNodeId = new(structDef.TypeName + "Type_Description", namespaceIndex);
            BaseDataVariableState description = new(dictionary)
            {
                NodeId = descriptionNodeId,
                BrowseName = new QualifiedName(structDef.TypeName, namespaceIndex),
                DisplayName = new LocalizedText("en", structDef.TypeName),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = VariableTypeIds.DataTypeDescriptionType,
                DataType = DataTypeIds.String,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = structDef.TypeName
            };

            // HasDescription: encoding <-> description
            encodingNode.AddReference(ReferenceTypeIds.HasDescription, false, descriptionNodeId);
            description.AddReference(ReferenceTypeIds.HasDescription, true, encodingNodeId);

            // Add description as child of dictionary BEFORE the dictionary is registered
            dictionary.AddChild(description);

            if (dictionaryIsNew)
            {
                // First type: dictionary and all children get registered together
                nodeManager.AddPredefinedNodePublic(dictionary);
            }
            else
            {
                // Dictionary already registered: add the new description individually
                nodeManager.AddPredefinedNodePublic(description);
            }

            // --- 5. Rebuild BSD XML with all types registered so far ---
            RebuildBinarySchemaXml(dictionary, namespaceUri, namespaceIndex, nodeManager);
        }

        private static NodeId MapEIPTypeToOpcUaDataType(EIPTypeString? eipType)
        {
            return eipType switch
            {
                EIPTypeString.BOOL => DataTypeIds.Boolean,
                EIPTypeString.SINT => DataTypeIds.SByte,
                EIPTypeString.INT => DataTypeIds.Int16,
                EIPTypeString.DINT => DataTypeIds.Int32,
                EIPTypeString.LINT => DataTypeIds.Int64,
                EIPTypeString.USINT or EIPTypeString.BYTE => DataTypeIds.Byte,
                EIPTypeString.UINT or EIPTypeString.WORD => DataTypeIds.UInt16,
                EIPTypeString.UDINT or EIPTypeString.DWORD => DataTypeIds.UInt32,
                EIPTypeString.ULINT or EIPTypeString.LWORD => DataTypeIds.UInt64,
                EIPTypeString.REAL => DataTypeIds.Float,
                EIPTypeString.LREAL => DataTypeIds.Double,
                EIPTypeString.STRING => DataTypeIds.String,
                _ => DataTypeIds.BaseDataType
            };
        }

        /// <summary>The WoT data schema type the binding recommends for a Logix type.</summary>
        internal static TypeEnum WotTypeOf(EIPTypeString type)
        {
            return type switch
            {
                EIPTypeString.BOOL => TypeEnum.Boolean,
                EIPTypeString.REAL or EIPTypeString.LREAL => TypeEnum.Number,
                EIPTypeString.STRING => TypeEnum.String,
                _ => TypeEnum.Integer
            };
        }

        /// <summary>
        /// The declared dimensions of an array tag (outermost first), or null for a scalar.
        /// Logix keeps the number of dimensions in bits 13-14 of the symbol type.
        /// </summary>
        private static int[] ArrayDimensions(TagInfo tag)
        {
            int count = (tag.Type >> 13) & 0x03;
            if (count == 0 || tag.Dimensions == null)
            {
                return null;
            }

            int[] dimensions = new int[count];
            for (int i = 0; i < count; i++)
            {
                dimensions[i] = (int)tag.Dimensions[i];
                if (dimensions[i] <= 0)
                {
                    return null;
                }
            }

            return dimensions;
        }

        private static bool IsBool(ushort eipDataTypeId) => (eipDataTypeId & 0xFF) == 0xC1;

        /// <summary>The bit of a packed BOOL member, which a Logix template keeps in the member info word.</summary>
        private static int? BitOf(UdtFieldInfo field) => field.Metadata & 0x07;

        /// <summary>
        /// Rebuilds the OPC Binary Schema XML content for the dictionary from
        /// all DataTypeDescription children. Called each time a new type is
        /// registered so the schema stays current.
        /// </summary>
        private static void RebuildBinarySchemaXml(
            BaseDataVariableState dictionary,
            string namespaceUri,
            ushort namespaceIndex,
            UANodeManager nodeManager)
        {
            var structuredTypes = new StringBuilder();

            // The descriptions are children of the dictionary (AddChild), which GetReferences does not report
            var children = new List<BaseInstanceState>();
            dictionary.GetChildren(nodeManager.SystemContext, children);

            foreach (BaseInstanceState child in children)
            {
                // Only process description nodes (skip the NamespaceUri property etc.)
                if (child is BaseDataVariableState descNode
                    && descNode.TypeDefinitionId == VariableTypeIds.DataTypeDescriptionType)
                {
                    string typeName = descNode.BrowseName.Name;
                    NodeId dtNodeId = new(typeName + "Type", namespaceIndex);
                    var dtNode = nodeManager.Find(dtNodeId) as DataTypeState;

                    if (dtNode != null
                        && !dtNode.DataTypeDefinition.IsNull
                        && dtNode.DataTypeDefinition.TryGetValue(out StructureDefinition sd, nodeManager.Server.MessageContext)
                        && sd != null)
                    {
                        structuredTypes.AppendLine($"  <opc:StructuredType Name=\"{SecurityElement.Escape(typeName)}\" BaseType=\"ua:ExtensionObject\">");

                        foreach (StructureField field in sd.Fields)
                        {
                            string fieldName = SecurityElement.Escape(field.Name);
                            string bsdType = MapNodeIdToBsdTypeName(field.DataType, namespaceIndex, nodeManager);
                            if (field.ValueRank == ValueRanks.OneDimension)
                            {
                                structuredTypes.AppendLine($"    <opc:Field Name=\"NoOf{fieldName}\" TypeName=\"opc:Int32\" />");
                                structuredTypes.AppendLine($"    <opc:Field Name=\"{fieldName}\" TypeName=\"{bsdType}\" LengthField=\"NoOf{fieldName}\" />");
                            }
                            else
                            {
                                structuredTypes.AppendLine($"    <opc:Field Name=\"{fieldName}\" TypeName=\"{bsdType}\" />");
                            }
                        }

                        structuredTypes.AppendLine("  </opc:StructuredType>");
                    }
                }
            }

            string schemaXml =
                "<opc:TypeDictionary" +
                " xmlns:opc=\"http://opcfoundation.org/BinarySchema/\"" +
                " xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"" +
                " xmlns:ua=\"http://opcfoundation.org/UA/\"" +
                $" xmlns:tns=\"{SecurityElement.Escape(namespaceUri)}\"" +
                " DefaultByteOrder=\"LittleEndian\"" +
                $" TargetNamespace=\"{SecurityElement.Escape(namespaceUri)}\">" +
                Environment.NewLine +
                "  <opc:Import Namespace=\"http://opcfoundation.org/UA/\" Location=\"Opc.Ua.BinarySchema.bsd\"/>" +
                Environment.NewLine +
                structuredTypes.ToString() +
                "</opc:TypeDictionary>";

            dictionary.Value = Variant.From((ByteString)Encoding.UTF8.GetBytes(schemaXml));
        }

        /// <summary>
        /// Maps an OPC UA DataType NodeId to a BSD type name.
        /// Built-in types → "opc:X", custom types in our namespace → "tns:X".
        /// </summary>
        private static string MapNodeIdToBsdTypeName(
            NodeId dataType,
            ushort namespaceIndex,
            UANodeManager nodeManager)
        {
            if (dataType.NamespaceIndex == 0 && dataType.IdType == IdType.Numeric && dataType.TryGetValue(out uint numericId))
            {
                return numericId switch
                {
                    DataTypes.Boolean => "opc:Boolean",
                    DataTypes.SByte   => "opc:SByte",
                    DataTypes.Byte    => "opc:Byte",
                    DataTypes.Int16   => "opc:Int16",
                    DataTypes.UInt16  => "opc:UInt16",
                    DataTypes.Int32   => "opc:Int32",
                    DataTypes.UInt32  => "opc:UInt32",
                    DataTypes.Int64   => "opc:Int64",
                    DataTypes.UInt64  => "opc:UInt64",
                    DataTypes.Float   => "opc:Float",
                    DataTypes.Double  => "opc:Double",
                    DataTypes.String  => "opc:String",
                    _                 => "opc:Variant"
                };
            }

            // A nested structure is described under its type name, the DataType name without the Type suffix
            if (dataType.NamespaceIndex == namespaceIndex
                && nodeManager.Find(dataType) is DataTypeState customType
                && customType.BrowseName.Name.EndsWith("Type", StringComparison.Ordinal))
            {
                return "tns:" + SecurityElement.Escape(customType.BrowseName.Name[..^"Type".Length]);
            }

            return "opc:Variant";
        }

        private EIPTypeString ParseDataType(ushort eipDataTypeId)
        {
            // Data Type:   Tag Type Value:     Size of Transmitted Data:
            // BOOL         0x0nC1              1 byte
            // The BOOL value includes an additional field (n) for specifying the bit position within the SINT (n = 0 - 7).
            if (IsBool(eipDataTypeId))
            {
                return EIPTypeString.BOOL;
            }

            switch (eipDataTypeId)
            {
                case 0xC2: return EIPTypeString.SINT;
                case 0xC3: return EIPTypeString.INT;
                case 0xC4: return EIPTypeString.DINT;
                case 0xC5: return EIPTypeString.LINT;
                case 0xC6: return EIPTypeString.USINT;
                case 0xC7: return EIPTypeString.UINT;
                case 0xC8: return EIPTypeString.UDINT;
                case 0xC9: return EIPTypeString.ULINT;
                case 0xCA: return EIPTypeString.REAL;
                case 0xCB: return EIPTypeString.LREAL;
                case 0xD1: return EIPTypeString.BYTE;
                case 0xD2: return EIPTypeString.WORD;
                case 0xD3: return EIPTypeString.DWORD;
                case 0xD4: return EIPTypeString.LWORD;
                default: throw new NotSupportedException($"EtherNet/IP type 0x{eipDataTypeId:X4} is not supported.");
            }
        }

        private TagInfo DecodeOneTagInfo(Tag tag, int offset, out int elementSize)
        {
            var tagInstanceId = tag.GetUInt32(offset);
            var tagType = tag.GetUInt16(offset + 4);
            var tagLength = tag.GetUInt16(offset + 6);
            var tagArrayDims = new uint[]
            {
                tag.GetUInt32(offset + 8),
                tag.GetUInt32(offset + 12),
                tag.GetUInt32(offset + 16)
            };

            var apparentTagNameLength = (int)tag.GetUInt16(offset + 20);
            var actualTagNameLength = Math.Min(apparentTagNameLength, 200 * 2 - 1);

            var tagNameBytes = Enumerable.Range(offset + 22, actualTagNameLength)
                .Select(o => tag.GetUInt8(o))
                .Select(Convert.ToByte)
                .ToArray();

            var tagName = Encoding.ASCII.GetString(tagNameBytes);

            elementSize = 22 + actualTagNameLength;

            return new TagInfo()
            {
                Id = tagInstanceId,
                Type = tagType,
                Name = tagName,
                Length = tagLength,
                Dimensions = tagArrayDims
            };
        }

        private TagInfo[] DecodeAllTags(Tag tag)
        {
            var buffer = new List<TagInfo>();

            var tagSize = tag.GetSize();

            var offset = 0;
            while (offset < tagSize)
            {
                buffer.Add(DecodeOneTagInfo(tag, offset, out var elementSize));
                offset += elementSize;
            }

            return buffer.ToArray();
        }

        private UdtInfo DecodeUdtInfo(Tag tag)
        {
            var template_id = tag.GetUInt16(0);
            var member_desc_size = tag.GetUInt32(2);
            var udt_instance_size = tag.GetUInt32(6);
            var num_members = tag.GetUInt16(10);
            var struct_handle = tag.GetUInt16(12);

            var udtInfo = new UdtInfo()
            {
                Fields = new UdtFieldInfo[num_members],
                NumFields = num_members,
                Handle = struct_handle,
                Id = template_id,
                Size = udt_instance_size
            };

            var offset = 14;

            for (var field_index = 0; field_index < num_members; field_index++)
            {
                var field_metadata = tag.GetUInt16(offset);
                offset += 2;

                var field_element_type = tag.GetUInt16(offset);
                offset += 2;

                var field_offset = tag.GetUInt16(offset);
                offset += 4;

                var field = new UdtFieldInfo()
                {
                    Offset = field_offset,
                    Metadata = field_metadata,
                    Type = field_element_type,
                };

                udtInfo.Fields[field_index] = field;
            }

            var name_str = tag.GetString(offset).Split(';')[0];
            udtInfo.Name = name_str;

            offset += tag.GetStringTotalLength(offset);

            for (var field_index = 0; field_index < num_members; field_index++)
            {
                udtInfo.Fields[field_index].Name = tag.GetString(offset);
                offset += tag.GetStringTotalLength(offset);
            }

            return udtInfo;
        }

        private bool TagIsUdt(TagInfo tag)
        {
            const ushort TYPE_IS_STRUCT = 0x8000;
            const ushort TYPE_IS_SYSTEM = 0x1000;

            return (tag.Type & TYPE_IS_STRUCT) != 0 && !((tag.Type & TYPE_IS_SYSTEM) != 0);
        }

        private int GetUdtId(TagInfo tag)
        {
            const ushort TYPE_UDT_ID_MASK = 0x0FFF;
            return tag.Type & TYPE_UDT_ID_MASK;
        }

        private bool IsTag(TagInfo tag)
        {
            if (tag.Name.StartsWith("Program:"))
            {
                return false;
            }

            if (tag.Name.StartsWith("Task:"))
            {
                return false;
            }

            if (tag.Name.StartsWith("Map:"))
            {
                return false;
            }

            // Controller connection entries (such as Cxn:Standard:fc7fc958) and system
            // tags (__*) are listed with the tags but hold no readable data, per the
            // Logix 5000 Data Access manual (1756-PM020).
            if (tag.Name.StartsWith("Cxn:") || tag.Name.StartsWith("__"))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Reads the UDT layout of <paramref name="tagPath"/> from the controller: the tag's
        /// type id from the tag list (the program's list for a program-scoped tag), then its
        /// template. Returns null when the tag is not a structure or cannot be found, in
        /// which case reads return the raw bytes.
        /// </summary>
        private EIPStructureDefinition ResolveLiveDefinition(RockwellAsset asset, string tagPath, out int[] dimensions)
        {
            dimensions = null;
            try
            {
                // Program:Mixer.Recipe.Step -> list "Program:Mixer.@tags", tag "Recipe".
                string path = tagPath.Split('[')[0];
                string list = "@tags";
                if (path.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) && path.IndexOf('.') > 0)
                {
                    list = path.Substring(0, path.IndexOf('.')) + ".@tags";
                    path = path.Substring(path.IndexOf('.') + 1);
                }

                // The template describes a whole tag, so a member path is not decoded with it.
                if (path.Contains('.'))
                {
                    return null;
                }

                string name = path;

                Tag tags = new()
                {
                    Gateway = asset.GetRemoteEndpoint(),
                    Path = asset.RoutePath,
                    PlcType = PlcType.ControlLogix,
                    Protocol = Protocol.ab_eip,
                    Name = list,
                    Timeout = TimeSpan.FromSeconds(10),
                };

                tags.Read();
                foreach (TagInfo info in DecodeAllTags(tags))
                {
                    if (string.Equals(info.Name, name, StringComparison.OrdinalIgnoreCase) && TagIsUdt(info))
                    {
                        dimensions = ArrayDimensions(info);
                        return ResolveUdtDefinition(asset.GetRemoteEndpoint(), asset.RoutePath, GetUdtId(info));
                    }
                }

                Log.Logger.Warning($"EIP tag {tagPath}: no structure found in the controller tag list.");
            }
            catch (Exception ex)
            {
                Log.Logger.Warning($"EIP tag {tagPath}: could not read its structure from the controller: {ex.Message}");
            }

            return null;
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            byte unitId = 1;

            if (!EipEndpoint.TryParse(td.Base, out EipEndpoint endpoint))
            {
                throw new Exception("Expected Rockwell PLC address in the format eip://host[:port][/route-path]/!");
            }

            RockwellAsset asset = new();
            await asset.ConnectAsync(endpoint, EIPControllers.FromThingDescription(td), cancellationToken).ConfigureAwait(false);

            _assets[td.Name] = asset;

            return new AssetConnection(asset, unitId);
        }

        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
        {
            EIPForm eipForm = JsonConvert.DeserializeObject<EIPForm>(form.ToString());

            _assets.TryGetValue(td.Name, out RockwellAsset asset);
            EIPController controller = asset?.Controller ?? EIPControllers.FromThingDescription(td);

            // A Consumer that can browse the controller prefers the live structure layout
            // over an embedded one, which can go stale after a program download. An
            // unreachable controller is not asked: each tag would wait out the timeout while
            // the server is still starting.
            if (eipForm.Type == null && asset != null && asset.IsConnected && EIPControllers.IsBrowsable(controller))
            {
                EIPStructureDefinition live = ResolveLiveDefinition(asset, EipTagReference.Parse(eipForm.Href).TagPath, out int[] liveDimensions);
                if (live != null)
                {
                    if (eipForm.StructureDefinition != null && !SameLayout(eipForm.StructureDefinition, live))
                    {
                        Log.Logger.Warning($"EIP tag {eipForm.Href}: the embedded eipv:structureDefinition differs from the controller's; using the controller's.");
                    }

                    eipForm.StructureDefinition = live;

                    // An array of the structure keeps the dimensions the TD states, or the live ones.
                    if (eipForm.Dimensions == null)
                    {
                        eipForm.Dimensions = liveDimensions;
                    }
                }
            }

            // Every normative rule of the binding, for the declared controller family.
            string problem = eipForm.Validate(controller);
            if (problem != null)
            {
                throw new ArgumentException($"Form {eipForm.Href}: {problem}");
            }

            // The asset encodes and decodes the value from the form: its type, conversion,
            // timeout and structure definition.
            asset?.RegisterForm(eipForm.Href, eipForm);

            return new AssetTag()
            {
                Name = variableId,
                Address = eipForm.Href,
                UnitID = unitId,
                Type = eipForm.StructureDefinition != null ? "UDT" : eipForm.Type?.ToString(),
                PollingInterval = (int)eipForm.EffectivePollingTime,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }

        /// <summary>
        /// True when two structure definitions describe the same wire layout: the same
        /// fields, types, byte and bit offsets, array dimensions and, when both state it,
        /// the same byte size.
        /// </summary>
        internal static bool SameLayout(EIPStructureDefinition a, EIPStructureDefinition b)
        {
            if (a == null || b == null)
            {
                return a == b;
            }

            if ((a.Size.HasValue && b.Size.HasValue && a.Size != b.Size)
                || (a.Fields?.Length ?? 0) != (b.Fields?.Length ?? 0))
            {
                return false;
            }

            for (int i = 0; i < (a.Fields?.Length ?? 0); i++)
            {
                EIPFieldDefinition x = a.Fields[i];
                EIPFieldDefinition y = b.Fields[i];
                if (!string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase)
                    || x.Type != y.Type
                    || x.ByteOffset != y.ByteOffset
                    || (x.Type == EIPTypeString.BOOL && (x.BitOffset ?? 0) != (y.BitOffset ?? 0))
                    || x.ElementCount != y.ElementCount
                    || !SameLayout(x.StructureDefinition, y.StructureDefinition))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
