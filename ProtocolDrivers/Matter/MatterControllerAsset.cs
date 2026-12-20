
namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Makaretu.Dns;
    using Matter.Core;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.Threading;
    using System.Linq;
    using System.Threading.Tasks;
    using static Matter.Core.MessageExchange;

    public class MatterControllerAsset : IAsset
    {
        private readonly MulticastService _mDNSService = new();
        public readonly Fabric _fabric;
        private readonly ServiceDiscovery _serviceDiscovery;
        private readonly BluetoothCommissioner _commissioner;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _thingNodes = new();

        public bool IsConnected { get; private set; } = false;

        public MatterControllerAsset()
        {
            _fabric = Fabric.Load();

            _mDNSService.NetworkInterfaceDiscovered += (s, e) =>
            {
                _mDNSService.SendQuery("_matter._tcp.local");
            };

            _mDNSService.AnswerReceived += _mDNSService_AnswerReceived;

            _serviceDiscovery = new ServiceDiscovery(_mDNSService);
            _serviceDiscovery.ServiceDiscovered += _serviceDiscovery_ServiceDiscovered;
            _serviceDiscovery.ServiceInstanceDiscovered += _serviceDiscovery_ServiceInstanceDiscovered;

            _commissioner = new BluetoothCommissioner(_fabric);

            _mDNSService.Start();
        }

        private void ConnectCore(string ipAddress, int port)
        {
            if (MatterProtocolBinding.TryParseNodeUri(ipAddress, out ulong compressedFabricId, out ulong nodeId))
            {
                ConnectOperationalNode(compressedFabricId, nodeId);
                return;
            }

            string[] ipParts = ipAddress.Split(['/']);

            try
            {
                CommissioningPayload commissioningPayload = ParseManualSetupCode(ipParts[3], ipParts[4]);

                // check if the node is already commissioned into our Fabric
                if (!_fabric.Nodes.Values.Any(n => n.SetupCode == commissioningPayload.Passcode.ToString() && n.Discriminator == commissioningPayload.Discriminator.ToString() && n.Name != null))
                {
                    Console.WriteLine($"Matter device {ipParts[2]} is not commissioned. Starting commissioning process.");

                    // clear any old fabric entry for this node
                    Matter.Core.Node oldNode = _fabric.Nodes.Values.FirstOrDefault(n => n.SetupCode == commissioningPayload.Passcode.ToString() && n.Discriminator == commissioningPayload.Discriminator.ToString());
                    if (oldNode != null)
                    {
                        _fabric.DeleteNode(oldNode.NodeId);
                        _fabric.Save();
                    }

                    _commissioner.StartBluetoothDiscovery(commissioningPayload).GetAwaiter().GetResult();

                    // wait 60 seconds or until we have an IP address for the node
                    uint numRetries = 60;
                    while ((numRetries > 0) && !_fabric.Nodes.Values.Any(n => n.SetupCode == commissioningPayload.Passcode.ToString() && n.Discriminator == commissioningPayload.Discriminator.ToString() && n.LastKnownIpAddress != null))
                    {
                        Task.Delay(1000).GetAwaiter().GetResult();
                        numRetries--;
                    }

                    if (numRetries == 0)
                    {
                        Console.WriteLine("Commissioning process timed out waiting for IP address.");
                    }
                }

                Matter.Core.Node node = _fabric.Nodes.Values.FirstOrDefault(n => n.SetupCode == commissioningPayload.Passcode.ToString() && n.Discriminator == commissioningPayload.Discriminator.ToString() && n.LastKnownIpAddress != null);
                if (node != null)
                {
                    if (node.Connect(_fabric))
                    {
                        node.Name = ipParts[2];
                        _fabric.Save();
                    }

                    node.FetchDescriptionsAsync(_fabric).GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                throw new Exception("Failed to connect to Matter device: " + ex.Message);
            }
        }

        private void DisconnectCore()
        {
            IsConnected = false;
        }

        /// <summary>The compressed fabric identifier of the fabric of the controller.</summary>
        public ulong CompressedFabricId => BinaryPrimitives.ReadUInt64BigEndian(_fabric.CompressedFabricId);

        /// <summary>Records which node a Thing Description, named <paramref name="thingName"/>, describes.</summary>
        public void RegisterThing(string thingName, string instanceName)
        {
            _thingNodes[thingName] = instanceName;
        }

        /// <summary>
        /// A node of a node URI is commissioned already, by the controller or another administrator,
        /// so it is only checked to be a member of our fabric and connected when its address is known.
        /// </summary>
        private void ConnectOperationalNode(ulong compressedFabricId, ulong nodeId)
        {
            string instanceName = MatterProtocolBinding.FormatInstanceName(compressedFabricId, nodeId);
            if (compressedFabricId != CompressedFabricId)
            {
                throw new Exception($"Failed to connect to Matter device: Node {instanceName} belongs to another fabric than the controller's fabric {CompressedFabricId:X16}.");
            }

            Matter.Core.Node node = _fabric.Nodes.Values.FirstOrDefault(n => n.NodeId == nodeId);
            if (node == null)
            {
                throw new Exception($"Failed to connect to Matter device: Node {instanceName} is not a member of the controller's fabric.");
            }

            if (node.LastKnownIpAddress != null)
            {
                IsConnected = node.Connect(_fabric);
            }
        }

        /// <summary>
        /// Finds a node by the operational instance name, by the name of the Thing Description that
        /// describes it, or by its device name.
        /// </summary>
        private Matter.Core.Node FindNode(string identity)
        {
            if (identity == null)
            {
                return null;
            }

            if (_thingNodes.TryGetValue(identity, out string instanceName))
            {
                identity = instanceName;
            }

            if (MatterProtocolBinding.TryParseInstanceName(identity, out ulong compressedFabricId, out ulong nodeId))
            {
                return (compressedFabricId == CompressedFabricId) ? _fabric.Nodes.Values.FirstOrDefault(n => n.NodeId == nodeId) : null;
            }

            return _fabric.Nodes.Values.FirstOrDefault(n => n.Name == identity);
        }

        private Matter.Core.Node ConnectNode(string identity)
        {
            Matter.Core.Node node = FindNode(identity);
            if (node == null)
            {
                IsConnected = false;
                throw new Exception($"Node {identity} not found");
            }

            if (!node.Connect(_fabric))
            {
                IsConnected = false;
                throw new Exception($"Failed to connect to Node {identity}");
            }

            IsConnected = true;
            return node;
        }

        private const ushort RootEndpoint = 0;
        private const uint BasicInformationCluster = 0x0028;
        private const uint VendorNameAttribute = 0x0001;
        private const uint ProductNameAttribute = 0x0003;
        private const uint SoftwareVersionStringAttribute = 0x000A;

        /// <summary>
        /// Reads the vendor name, product name and software version from the Basic Information cluster of a node of
        /// the fabric; null when the node is not commissioned yet, since reading it must not start commissioning.
        /// </summary>
        public AssetIdentity ReadIdentity(string identity)
        {
            Matter.Core.Node node = FindNode(identity);
            if (node == null)
            {
                return null;
            }

            if (!node.Connect(_fabric))
            {
                throw new Exception($"Failed to connect to Node {identity}");
            }

            return AssetIdentity.Create(
                ReadBasicInformation(node, VendorNameAttribute),
                ReadBasicInformation(node, ProductNameAttribute),
                ReadBasicInformation(node, SoftwareVersionStringAttribute));
        }

        private string ReadBasicInformation(Matter.Core.Node node, uint attributeId)
        {
            try
            {
                return node.ReadAttributeValue(_fabric, RootEndpoint, BasicInformationCluster, attributeId, false) as string;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private object ReadBindingAttribute(MatterAssetTag tag)
        {
            Matter.Core.Node node = ConnectNode(tag.Entity ?? tag.Name);
            MatterElementPath path = tag.Path;
            object raw = node.ReadAttributeValue(_fabric, path.Endpoint, path.ClusterId, path.ElementId, tag.FabricFiltered);
            return MatterProtocolBinding.DecodeValue(tag.MatterType, raw, tag.Scale, tag.Offset);
        }

        private void WriteBindingAttribute(MatterAssetTag tag, object value)
        {
            if (tag.MatterType == null)
            {
                throw new ArgumentException($"{MatterProtocolBinding.TypeTerm} is required to write attribute {tag.Address}.");
            }

            object encoded = MatterProtocolBinding.EncodeValue(tag.MatterType, value, tag.Scale, tag.Offset);
            Matter.Core.Node node = ConnectNode(tag.Entity ?? tag.Name);
            MatterElementPath path = tag.Path;
            string response = node.WriteAttribute(_fabric, path.Endpoint, path.ClusterId, path.ElementId, encoded, tag.TimedRequestTimeoutMs);
            if (response != "success")
            {
                throw new Exception($"Failed to write attribute {tag.Address} on Node {tag.Entity ?? tag.Name} with {response}!");
            }
        }

        /// <summary>
        /// Finds the command that a Form of an Action addresses with an element path, and the timeout of
        /// its Timed Request from <c>matterv:timedRequest</c>, or the default for <c>xsd:timedCommand</c>.
        /// </summary>
        internal static bool TryGetCommandForm(MethodState method, out MatterElementPath path, out ushort? timedRequestTimeoutMs)
        {
            path = null;
            timedRequestTimeoutMs = null;
            if (method.Handle is not IEnumerable<GenericForm> forms)
            {
                return false;
            }

            foreach (GenericForm form in forms)
            {
                if (MatterProtocolBinding.TryParseElementPath(form.Href, out MatterElementPath formPath) && (formPath.Kind == MatterElementKind.Command))
                {
                    path = formPath;
                    object timedRequest = null;
                    form.AdditionalData?.TryGetValue(MatterProtocolBinding.TimedRequestTerm, out timedRequest);
                    timedRequestTimeoutMs = MatterProtocolBinding.ReadTimedRequest(timedRequest, form.Href);
                    break;
                }
            }

            if ((path != null) && (timedRequestTimeoutMs == null) && forms.Any(f => f.Type == TypeString.TimedCommand))
            {
                timedRequestTimeoutMs = Matter.Core.Node.DefaultTimedRequestTimeoutMs;
            }

            return path != null;
        }

        private AssetActionResult InvokeBindingCommand(MethodState method, IList<object> inputArgs, MatterElementPath path, ushort? timedRequestTimeoutMs)
        {
            string thingName = method.Parent?.BrowseName.Name;
            Matter.Core.Node node;
            try
            {
                node = ConnectNode(thingName);
            }
            catch (Exception ex)
            {
                return AssetActionResult.Failure(ex.Message);
            }

            // the fields of the command in the order of their context tags; null leaves a field out
            object[] parameters = inputArgs?.ToArray() ?? [];

            Matter.Core.Node.MatterCommandResult result;
            try
            {
                result = node.InvokeCommand(_fabric, path.Endpoint, path.ClusterId, path.ElementId, parameters, timedRequestTimeoutMs);
            }
            catch (Exception ex)
            {
                return AssetActionResult.Failure(ex.Message);
            }

            if (!result.IsSuccess)
            {
                return AssetActionResult.Failure(result.Status);
            }

            return AssetActionResult.Success(result.Status, (result.ResponseFields != null) ? [result.ResponseFields] : null);
        }

        public string GetRemoteEndpoint()
        {
            return string.Empty;
        }

        private object ReadCore(AssetTag tag)
        {
            if (tag is MatterAssetTag { Path: not null } bindingTag)
            {
                return ReadBindingAttribute(bindingTag);
            }

            // find the node in the fabric
            string[] nameParts = tag.Name.Split([':']);
            Matter.Core.Node node = _fabric.Nodes.Values.FirstOrDefault(n => n.Name == nameParts[0]);
            if (node != null)
            {
                if (node.Connect(_fabric))
                {
                    IsConnected = true;
                    return node.ReadAttribute(_fabric, 1, nameParts[1], 0);
                }
                else
                {
                    IsConnected = false;
                    return $"Failed to connect to Node {tag.Name}";
                }
            }
            else
            {
                IsConnected = false;
                return $"Node {tag.Name} not found";
            }
        }

        private void WriteCore(AssetTag tag, object value)
        {
            if (tag is MatterAssetTag { Path: not null } bindingTag)
            {
                WriteBindingAttribute(bindingTag, value);
                return;
            }

            // find the node in the fabric
            string[] nameParts = tag.Name.Split([':']);
            Matter.Core.Node node = _fabric.Nodes.Values.FirstOrDefault(n => n.Name == nameParts[0]);
            if (node != null)
            {
                if (node.Connect(_fabric))
                {
                    IsConnected = true;

                    // without a type, the value is written as an unsigned integer
                    string matterType = (tag as MatterAssetTag)?.MatterType;
                    object encoded = (matterType != null) ? MatterProtocolBinding.EncodeValue(matterType, value) : uint.Parse(value.ToString());
                    string response = node.WriteAttribute(_fabric, 1, nameParts[1], 0, encoded);
                    if (response != "success")
                    {
                        throw new Exception($"Failed to write attribute {tag.Address} on Node {tag.Name} with {response}!");
                    }
                }
                else
                {
                    IsConnected = false;
                    throw new Exception($"Failed to connect to Node {tag.Name}");
                }
            }
            else
            {
                IsConnected = false;
                throw new Exception($"Node {tag.Name} not found");
            }
        }

        private string ExecuteActionCore(MethodState method, IList<object> inputArgs, ref IList<object> outputArgs)
        {
            outputArgs = null; // not used

            string nodeName = method.Parent?.BrowseName.Name;

            // find the node in the fabric
            Matter.Core.Node node = _fabric.Nodes.Values.FirstOrDefault(n => n.Name == nodeName);
            if (node != null)
            {
                if (node.Connect(_fabric))
                {
                    // check if the method is a timed command
                    bool timed = false;
                    uint targetClusterId = 0;
                    if (method.Handle is List<GenericForm> forms)
                    {
                        foreach (GenericForm form in forms)
                        {
                            if (form.Type == TypeString.TimedCommand)
                            {
                                timed = true;
                                break;
                            }

                            if (form.Href != null)
                            {
                                if (uint.TryParse(form.Href, out uint parsedClusterId))
                                {
                                    targetClusterId = parsedClusterId;
                                }
                            }
                        }
                    }

                    object[] parameters = null;
                    bool attribute = false;
                    if (inputArgs.Count() > 0)
                    {
                        // command or attribute? Without argument declarations, the first argument is the command.
                        string firstArgument = ArgumentName(method, 0);
                        if (firstArgument == "attribute")
                        {
                            attribute = true;
                        }
                        else
                        {
                            if ((firstArgument != null) && (firstArgument != "command"))
                            {
                                throw new Exception("First argument must be 'command' for commands or 'attribute' for attribute writes.");
                            }

                            if (inputArgs.Count > 1)
                            {
                                parameters = new object[inputArgs.Count() - 1];
                                for (int i = 1; i < inputArgs.Count(); i++)
                                {
                                    switch (ArgumentName(method, i))
                                    {
                                        case "subjects": parameters[i - 1] = new ulong[] { _fabric.RootNodeId }; break;
                                        case "targets": parameters[i - 1] = new AccessControlTarget[] { new AccessControlTarget() { Cluster = targetClusterId } }; break;
                                        default: parameters[i - 1] = inputArgs[i]; break;
                                    }
                                }
                            }
                        }
                    }

                    if (method.BrowseName.Name == "fetch descriptions")
                    {
                        return node.FetchDescriptionsAsync(_fabric).GetAwaiter().GetResult();
                    }

                    if (attribute)
                    {
                        // TODO: Support more than just attributeId = 0
                        return node.WriteAttribute(_fabric, 1, method.BrowseName.Name, 0, inputArgs[0]);
                    }

                    if ((inputArgs == null) || (inputArgs.Count == 0))
                    {
                        return "First argument is the command and cannot be null.";
                    }

                    return node.ExecuteCommand(_fabric, method.BrowseName.Name, inputArgs[0].ToString(), parameters, timed);
                }
                else
                {
                    return $"Failed to connect to Node {nodeName}";
                }
            }
            else
            {
                return $"Node {nodeName} not found";
            }
        }

        private CommissioningPayload ParseManualSetupCode(string hexDataset, string manualSetupCode)
        {
            byte[] data = DecodeSetupCode(manualSetupCode);
            ushort discriminator = (ushort)ReadBits(data, 45, 12);
            uint passcode = ReadBits(data, 57, 27);
            uint padding = ReadBits(data, 84, 4);

            if (padding != 0)
            {
                throw new ArgumentException("Invalid QR Code");
            }

            byte[] bytes = Array.Empty<byte>();
            try
            {
                if (hexDataset.Length % 2 != 0)
                {
                    throw new ArgumentException("Hex string must have an even length.");
                }

                bytes = new byte[hexDataset.Length / 2];
                for (int i = 0; i < hexDataset.Length; i += 2)
                {
                    bytes[i / 2] = Convert.ToByte(hexDataset.Substring(i, 2), 16);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error converting hex string to byte array: " + ex.Message);
            }

            return new CommissioningPayload()
            {
                Discriminator = discriminator,
                Passcode = passcode,
                ThreadDataset = bytes
            };
        }

        private static byte[] DecodeSetupCode(string str)
        {
            List<byte> data = new List<byte>();

            for (int i = 0; i < str.Length; i += 5)
            {
                data.AddRange(UnpackSetupCode(str.Substring(i, Math.Min(5, str.Length - i))));
            }

            return data.ToArray();
        }

        private static byte[] UnpackSetupCode(string str)
        {
            uint digit = DecodeBase38(str);

            if (str.Length == 5)
            {
                byte[] result = new byte[3];
                result[0] = (byte)digit;
                result[1] = (byte)(digit >> 8);
                result[2] = (byte)(digit >> 16);
                return result;
            }
            else if (str.Length == 4)
            {
                return [(byte)digit, (byte)(digit >> 8)];
            }
            else if (str.Length == 2)
            {
                return [(byte)(digit & 0xFF)];
            }
            else
            {
                throw new ArgumentException("Invalid QR String");
            }
        }

        private static uint DecodeBase38(string sIn)
        {
            const string map = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-.";
            uint ret = 0;

            for (int i = sIn.Length - 1; i >= 0; i--)
            {
                ret = (uint)(ret * 38 + map.IndexOf(sIn[i]));
            }

            return ret;
        }


        private static uint ReadBits(byte[] buf, int index, int numberOfBitsToRead)
        {
            uint dest = 0;

            int currentIndex = index;
            for (int bitsRead = 0; bitsRead < numberOfBitsToRead; bitsRead++)
            {
                if ((buf[currentIndex / 8] & 1 << currentIndex % 8) != 0)
                {
                    dest |= (uint)(1 << bitsRead);
                }

                currentIndex++;
            }

            return dest;
        }

        private void _mDNSService_AnswerReceived(object sender, MessageEventArgs e)
        {
            var servers = e.Message.Answers.OfType<SRVRecord>();

            foreach (var server in servers)
            {
                var instanceName = server.Name.ToString();
                if (instanceName.EndsWith("_matter._tcp.local"))
                {
                    Console.WriteLine($"Discovered Matter Node {instanceName} via mDNS.");

                    var addresses = e.Message.AdditionalRecords.OfType<AddressRecord>();

                    if (!addresses.Any())
                    {
                        Console.WriteLine("No IP address received from Matter device: " + instanceName);
                        continue;
                    }

                    string[] parts = instanceName.Replace("._matter._tcp.local", "").Split('-');

                    if (parts.Length < 2)
                    {
                        Console.WriteLine("Invalid Matter ID format: " + instanceName);
                        continue;
                    }

                    string compressedFabricId = parts[0];
                    string nodeId = parts[1];

                    // compare the IDs as numbers, so that neither case nor leading zeros matter
                    if (!ulong.TryParse(compressedFabricId, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out ulong fabricId) || (fabricId != CompressedFabricId))
                    {
                        Console.WriteLine($"Ignoring node from different fabric: {instanceName}");
                        continue;
                    }

                    _fabric.UpdateNodeWithIPAddress(nodeId, addresses.FirstOrDefault()?.Address.ToString(), server.Port);
                    _fabric.Save();
                }
            }
        }

        private void _serviceDiscovery_ServiceInstanceDiscovered(object sender, ServiceInstanceDiscoveryEventArgs e)
        {
            _mDNSService.SendQuery(e.ServiceInstanceName, type: DnsType.SRV);
        }

        private void _serviceDiscovery_ServiceDiscovered(object sender, DomainName serviceName)
        {
            _mDNSService.SendQuery(serviceName, type: DnsType.PTR);
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            ConnectCore(ipAddress, port);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            DisconnectCore();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisconnectCore();
            return ValueTask.CompletedTask;
        }

        public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(ReadCore(tag));
        }

        public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            WriteCore(tag, value);
            return Task.CompletedTask;
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            if (TryGetCommandForm(method, out MatterElementPath path, out ushort? timedRequestTimeoutMs))
            {
                return Task.FromResult(InvokeBindingCommand(method, inputArgs, path, timedRequestTimeoutMs));
            }

            IList<object> outputArgs = null;
            string status = ExecuteActionCore(method, inputArgs ?? [], ref outputArgs);
            return Task.FromResult(AssetActionResult.FromOutputs(status, outputArgs));
        }

        /// <summary>The name of an input argument, or null when the method does not declare its arguments.</summary>
        private static string ArgumentName(MethodState method, int index)
        {
            ArrayOf<Argument>? arguments = method.InputArguments?.Value;
            return ((arguments != null) && (index < arguments.Value.Count)) ? arguments.Value[index].Name : null;
        }
    }
}
