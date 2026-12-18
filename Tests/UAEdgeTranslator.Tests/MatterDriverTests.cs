namespace Opc.Ua.Edge.Translator.Tests
{
    using Makaretu.Dns;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.IO;
    using System.Net;
    using System.Reflection;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;
    using MatterNode = Matter.Core.Node;

    /// <summary>
    /// The Matter driver commissions devices from their onboarding QR payload into its own
    /// fabric and then reads, writes and invokes clusters of the commissioned nodes. The
    /// tests pre-populate the fabric so that no Bluetooth commissioning or CASE session to
    /// a real device is attempted.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public class MatterDriverTests
    {
        // Every driver loads the fabric and starts mDNS discovery, so share one.
        private static readonly MatterProtocolDriver Driver = new();

        private static MatterControllerAsset Controller =>
            (MatterControllerAsset)typeof(MatterProtocolDriver).GetField("_matterController", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Driver);

        [Fact]
        public void The_driver_advertises_the_matter_binding()
        {
            Assert.Equal("matter", Driver.Scheme);
            Assert.Equal("https://www.w3.org/2026/wot/matter", Driver.WoTBindingUri);
            Assert.Equal(string.Empty, Controller.GetRemoteEndpoint());
        }

        [Fact]
        public async Task Matter_devices_cannot_be_browsed()
        {
            await Assert.ThrowsAsync<NotImplementedException>(() => Driver.BrowseAndGenerateTDAsync("lamp", "matter://lamp/00/X"));
        }

        [Fact]
        public async Task Nodes_of_the_fabric_are_discovered()
        {
            using NodeScope scope = new(1234, 20202021);

            Assert.Contains(scope.Key, await Driver.DiscoverAsync());
        }

        [Fact]
        public async Task A_commissioned_device_is_connected_without_commissioning_it_again()
        {
            using NodeScope scope = new(3840, 20202021);

            AssetConnection connection = await Driver.CreateAndConnectAssetAsync(new ThingDescription { Base = $"matter://{scope.Name}/0e080000000000010000/{EncodeQr(3840, 20202021)}" });

            Assert.Same(Controller, connection.Asset);
            Assert.Equal(1, connection.UnitId);
            Assert.Same(scope.Node, Controller._fabric.Nodes[scope.Key]);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("ZZ")]
        public async Task A_malformed_thread_dataset_does_not_prevent_the_connection(string dataset)
        {
            using NodeScope scope = new(77, 12345678);

            await Controller.ConnectAsync($"matter://{scope.Name}/{dataset}/{EncodeQr(77, 12345678)}", 0);
        }

        [Fact]
        public async Task A_qr_payload_with_padding_bits_set_is_rejected()
        {
            Exception error = await Assert.ThrowsAsync<Exception>(() => Controller.ConnectAsync("matter://lamp/00/" + EncodeQr(1, 1, padding: 1), 0));

            Assert.Equal("Failed to connect to Matter device: Invalid QR Code", error.Message);
        }

        [Fact]
        public async Task A_qr_payload_of_the_wrong_length_is_rejected()
        {
            Exception error = await Assert.ThrowsAsync<Exception>(() => Controller.ConnectAsync("matter://lamp/00/" + EncodeQr(1, 1)[..18], 0));

            Assert.Equal("Failed to connect to Matter device: Invalid QR String", error.Message);
        }

        [Theory]
        [InlineData("matter://lamp/00")]
        [InlineData("matter://lamp/00/QR/extra")]
        [InlineData("http://lamp/00/QR")]
        public async Task Other_addresses_are_rejected(string baseAddress)
        {
            await Assert.ThrowsAsync<Exception>(() => Driver.CreateAndConnectAssetAsync(new ThingDescription { Base = baseAddress }));
        }

        [Fact]
        public void The_driver_creates_tags_from_generic_forms()
        {
            string form = "{\"href\":\"6\",\"type\":\"xsd:boolean\",\"pollingTime\":500}";

            AssetTag tag = Driver.CreateTag(new ThingDescription(), form, "lamp", 1, "lamp:OnOff", "nsu=urn:x;i=4", "Value");

            Assert.Equal("lamp:OnOff", tag.Name);
            Assert.Equal("6", tag.Address);
            Assert.Equal("Boolean", tag.Type);
            Assert.Equal(500, tag.PollingInterval);
            Assert.Equal("nsu=urn:x;i=4", tag.MappedUAExpandedNodeID);
        }

        [Fact]
        public async Task Reading_an_unknown_node_reports_it()
        {
            string tagName = "missing-" + Guid.NewGuid().ToString("N") + ":OnOff";

            Assert.Equal($"Node {tagName} not found", await Controller.ReadAsync(new AssetTag { Name = tagName }));
            Assert.False(Controller.IsConnected);
        }

        [Fact]
        public async Task Reading_a_node_without_a_known_address_reports_the_failed_connection()
        {
            using NodeScope scope = new(5, 5);
            string tagName = scope.Name + ":OnOff";

            Assert.Equal($"Failed to connect to Node {tagName}", await Controller.ReadAsync(new AssetTag { Name = tagName }));
            Assert.False(Controller.IsConnected);
        }

        [Fact]
        public async Task Writing_to_an_unknown_or_unreachable_node_fails()
        {
            using NodeScope scope = new(6, 6);
            string missing = "missing-" + Guid.NewGuid().ToString("N") + ":OnOff";

            Exception notFound = await Assert.ThrowsAsync<Exception>(() => Controller.WriteAsync(new AssetTag { Name = missing }, 1));
            Exception unreachable = await Assert.ThrowsAsync<Exception>(() => Controller.WriteAsync(new AssetTag { Name = scope.Name + ":OnOff" }, 1));

            Assert.Equal($"Node {missing} not found", notFound.Message);
            Assert.Equal($"Failed to connect to Node {scope.Name}:OnOff", unreachable.Message);
        }

        [Fact]
        public async Task An_action_is_sent_to_the_node_named_by_its_parent_object()
        {
            using NodeScope scope = new(7, 7);
            BaseObjectState parent = new(null) { BrowseName = new QualifiedName(scope.Name) };
            MethodState method = new(parent) { BrowseName = new QualifiedName("OnOff") };
            BaseObjectState unknownParent = new(null) { BrowseName = new QualifiedName("missing-" + Guid.NewGuid().ToString("N")) };

            AssetActionResult unreachable = await Controller.ExecuteActionAsync(method, ["Toggle"]);
            AssetActionResult notFound = await Controller.ExecuteActionAsync(new MethodState(unknownParent) { BrowseName = new QualifiedName("OnOff") }, ["Toggle"]);

            Assert.Equal($"Failed to connect to Node {scope.Name}", unreachable.Status);
            Assert.False(unreachable.IsSuccess);
            Assert.Equal($"Node {unknownParent.BrowseName.Name} not found", notFound.Status);
        }

        [Fact]
        public async Task Disconnecting_marks_the_controller_disconnected()
        {
            await Controller.DisconnectAsync();
            Assert.False(Controller.IsConnected);

            await Controller.DisposeAsync();
            Assert.False(Controller.IsConnected);
        }

        [Fact]
        public async Task Connecting_a_commissioned_device_with_a_known_address_names_the_node_after_the_thing()
        {
            using NodeScope scope = new(10, 10);
            using TestWorkingDirectory workingDirectory = new();
            scope.Node.LastKnownIpAddress = "10.1.1.1";
            scope.Connect();
            string thingName = "thing-" + Guid.NewGuid().ToString("N");

            await Controller.ConnectAsync($"matter://{thingName}/00/{EncodeQr(10, 10)}", 0);

            Assert.Equal(thingName, scope.Node.Name);
            string settings = Path.Combine(workingDirectory.Path, "pki", "fabric", "settings.json");
            await WaitUntilAsync(() => File.Exists(settings) && ReadShared(settings).Contains(thingName, StringComparison.Ordinal));
        }

        [Fact]
        public async Task Reads_and_writes_of_a_connected_node_go_to_the_named_cluster()
        {
            using NodeScope scope = new(11, 11);
            scope.Connect();

            Assert.Equal("Cluster name 'Bogus' not found.", await Controller.ReadAsync(new AssetTag { Name = scope.Name + ":Bogus" }));
            Assert.True(Controller.IsConnected);

            Exception error = await Assert.ThrowsAsync<Exception>(() => Controller.WriteAsync(new AssetTag { Name = scope.Name + ":Bogus", Address = "0" }, 1));
            Assert.Contains("Cluster name 'Bogus' not found.", error.Message);
            Assert.True(Controller.IsConnected);

            await Assert.ThrowsAsync<InvalidOperationException>(() => Controller.ReadAsync(new AssetTag { Name = scope.Name + ":On/Off" }));
        }

        [Fact]
        public async Task A_command_action_needs_the_command_as_first_argument()
        {
            using NodeScope scope = new(12, 12);
            scope.Connect();
            MethodState method = Action(scope, "On/Off");
            method.Handle = new List<GenericForm> { new() { Href = "6" }, new() { Type = TypeString.TimedCommand } };

            AssetActionResult result = await Controller.ExecuteActionAsync(method, []);

            Assert.Equal("First argument is the command and cannot be null.", result.Status);
        }

        [Fact]
        public async Task A_command_action_maps_its_arguments_before_sending_the_command()
        {
            using NodeScope scope = new(13, 13);
            scope.Connect();
            MethodState method = Action(scope, "Bogus", "command", "subjects", "targets", "level");
            method.Handle = new List<GenericForm> { new() { Href = "not a cluster" }, new() { Href = "31" } };

            AssetActionResult result = await Controller.ExecuteActionAsync(method, ["0", null, null, (byte)5]);

            Assert.Equal("Cluster name 'Bogus' not found.", result.Status);
        }

        [Fact]
        public async Task An_attribute_action_writes_the_attribute()
        {
            using NodeScope scope = new(14, 14);
            scope.Connect();

            AssetActionResult result = await Controller.ExecuteActionAsync(Action(scope, "Bogus", "attribute"), [1u]);

            Assert.Equal("Cluster name 'Bogus' not found.", result.Status);
        }

        [Fact]
        public async Task An_action_with_an_unknown_first_argument_is_rejected()
        {
            using NodeScope scope = new(15, 15);
            scope.Connect();

            Exception error = await Assert.ThrowsAsync<Exception>(() => Controller.ExecuteActionAsync(Action(scope, "On/Off", "value"), [1]));

            Assert.StartsWith("First argument must be 'command'", error.Message);
        }

        [Fact]
        public async Task Fetching_descriptions_reports_why_the_device_did_not_answer()
        {
            using NodeScope scope = new(16, 16);
            scope.Connect();

            AssetActionResult result = await Controller.ExecuteActionAsync(Action(scope, "fetch descriptions"), []);

            Assert.Equal(OfflineSession.Reason, result.Status);
        }

        [Fact]
        public void Discovered_matter_services_are_queried_for_their_instances_and_records()
        {
            Invoke("_serviceDiscovery_ServiceDiscovered", new DomainName("_matter._tcp.local"));
            Invoke("_serviceDiscovery_ServiceInstanceDiscovered", new ServiceInstanceDiscoveryEventArgs { ServiceInstanceName = new DomainName("node._matter._tcp.local") });
        }

        [Fact]
        public async Task An_mdns_answer_from_our_fabric_updates_the_node_address()
        {
            using NodeScope scope = new(8, 8);
            using TestWorkingDirectory workingDirectory = new();
            string settings = Path.Combine(workingDirectory.Path, "pki", "fabric", "settings.json");

            AnswerReceived(Answer($"{OurFabricId()}-{scope.Node.NodeId:X16}._matter._tcp.local", IPAddress.Parse("10.20.30.40"), 5540));

            Assert.Equal("10.20.30.40", scope.Node.LastKnownIpAddress);
            Assert.Equal(5540, scope.Node.LastKnownPort);

            // The fabric is saved in the background; let the write finish before the directory goes.
            await WaitUntilAsync(() => File.Exists(settings) && ReadShared(settings).Contains("10.20.30.40", StringComparison.Ordinal));
        }

        [Fact]
        public void Mdns_answers_that_do_not_identify_a_node_of_our_fabric_are_ignored()
        {
            using NodeScope scope = new(9, 9);
            string nodeId = scope.Node.NodeId.ToString("X16");

            AnswerReceived(Answer($"{OurFabricId()}-{nodeId}._other._tcp.local", IPAddress.Parse("10.0.0.1"), 1));
            AnswerReceived(Answer($"{OurFabricId()}-{nodeId}._matter._tcp.local", null, 2));
            AnswerReceived(Answer($"{OurFabricId()}{nodeId}._matter._tcp.local", IPAddress.Parse("10.0.0.3"), 3));
            AnswerReceived(Answer($"0000000000000000-{nodeId}._matter._tcp.local", IPAddress.Parse("10.0.0.4"), 4));

            Assert.Null(scope.Node.LastKnownIpAddress);
            Assert.Equal(0, scope.Node.LastKnownPort);
        }

        [Fact]
        public async Task A_node_of_our_fabric_is_addressed_by_its_operational_instance_name()
        {
            using NodeScope scope = new(20, 20);
            string thingName = "thing-" + Guid.NewGuid().ToString("N");
            ThingDescription td = new() { Name = thingName, Base = NodeUri(scope) };

            AssetConnection connection = await Driver.CreateAndConnectAssetAsync(td);

            Assert.Same(Controller, connection.Asset);
            MatterAssetTag tag = (MatterAssetTag)Driver.CreateTag(td, "{\"href\":\"1/6/attributes/0\",\"matterv:type\":\"matterv:bool\"}", thingName, 1, "OnOff", "nsu=urn:x;i=5", "Value");
            Assert.Equal(InstanceName(scope), tag.Entity);
            Assert.Equal(new MatterElementPath(1, 6, MatterElementKind.Attribute, 0), tag.Path);
            Assert.Equal("bool", tag.MatterType);

            // the node has no known address, so it cannot be reached
            Exception error = await Assert.ThrowsAsync<Exception>(() => Controller.ReadAsync(tag));
            Assert.Equal($"Failed to connect to Node {InstanceName(scope)}", error.Message);

            MethodState method = Action(thingName, new GenericForm { Href = "1/6/commands/2" });
            AssetActionResult result = await Controller.ExecuteActionAsync(method, []);
            Assert.False(result.IsSuccess);
            Assert.Equal($"Failed to connect to Node {thingName}", result.Status);
        }

        [Fact]
        public async Task A_node_of_another_fabric_or_an_unknown_node_is_rejected()
        {
            ulong otherFabric = Controller.CompressedFabricId ^ 0xFFUL;
            ulong unknownNode = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8));

            Exception otherFabricError = await Assert.ThrowsAsync<Exception>(() => Driver.CreateAndConnectAssetAsync(new ThingDescription { Base = $"matter://{otherFabric:X16}-{unknownNode:X16}/" }));
            Exception unknownNodeError = await Assert.ThrowsAsync<Exception>(() => Driver.CreateAndConnectAssetAsync(new ThingDescription { Base = $"matter://{Controller.CompressedFabricId:X16}-{unknownNode:X16}/" }));

            Assert.Contains("another fabric", otherFabricError.Message);
            Assert.Contains("not a member", unknownNodeError.Message);
        }

        [Fact]
        public async Task Reads_writes_and_commands_of_the_binding_go_to_the_element_path()
        {
            using NodeScope scope = new(21, 21);
            scope.Connect();
            ThingDescription td = new() { Base = NodeUri(scope) };
            AssetTag typed = Driver.CreateTag(td, "{\"href\":\"1/0x0008/attributes/0\",\"matterv:type\":\"matterv:uint8\",\"matterv:timedRequest\":500}", "lamp", 1, "Level", null, null);
            AssetTag untyped = Driver.CreateTag(td, "{\"href\":\"1/0x0008/attributes/0\"}", "lamp", 1, "Level", null, null);

            Assert.Equal(OfflineSession.Reason, (await Assert.ThrowsAsync<InvalidOperationException>(() => Controller.ReadAsync(typed))).Message);
            Assert.Equal(OfflineSession.Reason, (await Assert.ThrowsAsync<InvalidOperationException>(() => Controller.WriteAsync(typed, 128))).Message);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Controller.WriteAsync(typed, 256));
            await Assert.ThrowsAsync<ArgumentException>(() => Controller.WriteAsync(untyped, 1));

            AssetActionResult result = await Controller.ExecuteActionAsync(Action(InstanceName(scope), new GenericForm { Href = "1/0x0008/commands/0" }), [(byte)128, (ushort)10]);
            Assert.False(result.IsSuccess);
            Assert.Equal(OfflineSession.Reason, result.Status);
        }

        [Theory]
        [InlineData("{\"href\":\"1/6/commands/1\"}")]
        [InlineData("{\"href\":\"1/6/events/0\"}")]
        [InlineData("{\"href\":\"1/6/attributes/0\",\"matterv:scale\":0}")]
        public void Forms_of_properties_must_address_attributes_with_valid_terms(string form)
        {
            Assert.Throws<ArgumentException>(() => Driver.CreateTag(new ThingDescription { Base = "matter://0123456789ABCDEF-0000000000000001/" }, form, "lamp", 1, "OnOff", null, null));
        }

        /// <summary>
        /// Encodes a Matter onboarding payload (spec 5.1.3) as the base-38 string the driver
        /// expects after the "MT:" prefix: 3 bytes become 5 characters, the trailing 2 bytes 4.
        /// </summary>
        private static string EncodeQr(ushort discriminator, uint passcode, uint padding = 0)
        {
            const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-.";
            byte[] payload = new byte[11];
            WriteBits(payload, 0, 3, 0); // version
            WriteBits(payload, 3, 16, 0xFFF1); // vendor
            WriteBits(payload, 19, 16, 0x8000); // product
            WriteBits(payload, 37, 8, 1 << 1); // BLE rendezvous
            WriteBits(payload, 45, 12, discriminator);
            WriteBits(payload, 57, 27, passcode);
            WriteBits(payload, 84, 4, padding);

            StringBuilder text = new();
            for (int i = 0; i < payload.Length; i += 3)
            {
                int length = Math.Min(3, payload.Length - i);
                uint value = 0;
                for (int b = 0; b < length; b++)
                {
                    value |= (uint)payload[i + b] << (8 * b);
                }

                for (int c = 0; c < (length == 3 ? 5 : 4); c++)
                {
                    text.Append(Alphabet[(int)(value % 38)]);
                    value /= 38;
                }
            }

            return text.ToString();
        }

        private static void WriteBits(byte[] buffer, int index, int count, uint value)
        {
            for (int bit = 0; bit < count; bit++)
            {
                if ((value & (1u << bit)) != 0)
                {
                    buffer[(index + bit) / 8] |= (byte)(1 << ((index + bit) % 8));
                }
            }
        }

        private static string OurFabricId() => BinaryPrimitives.ReadUInt64BigEndian(Controller._fabric.CompressedFabricId).ToString("X4");

        private static Message Answer(string instanceName, IPAddress address, ushort port)
        {
            Message message = new();
            message.Answers.Add(new SRVRecord { Name = instanceName, Port = port, Target = "device.local" });
            if (address != null)
            {
                message.AdditionalRecords.Add(new ARecord { Name = "device.local", Address = address });
            }

            return message;
        }

        private static void AnswerReceived(Message message) => Invoke("_mDNSService_AnswerReceived", new MessageEventArgs { Message = message });

        private static void Invoke(string handler, object args) =>
            typeof(MatterControllerAsset)
                .GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(Controller, [null, args]);

        private static MethodState Action(NodeScope scope, string name, params string[] arguments)
        {
            BaseObjectState parent = new(null) { BrowseName = new QualifiedName(scope.Name) };
            MethodState method = new(parent) { BrowseName = new QualifiedName(name) };
            if (arguments.Length > 0)
            {
                method.CreateOrReplaceInputArguments(new SystemContext(null), null, false).Value =
                    new ArrayOf<Argument>(Array.ConvertAll(arguments, a => new Argument { Name = a }));
            }

            return method;
        }

        private static string InstanceName(NodeScope scope) => $"{Controller.CompressedFabricId:X16}-{scope.Node.NodeId:X16}";

        private static string NodeUri(NodeScope scope) => $"matter://{InstanceName(scope)}/";

        private static MethodState Action(string thingName, params GenericForm[] forms)
        {
            BaseObjectState parent = new(null) { BrowseName = new QualifiedName(thingName) };
            return new MethodState(parent) { BrowseName = new QualifiedName("command"), Handle = new List<GenericForm>(forms) };
        }

        private static string ReadShared(string path)
        {
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using StreamReader reader = new(stream);
                return reader.ReadToEnd();
            }
            catch (IOException)
            {
                return string.Empty;
            }
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            for (int i = 0; (i < 100) && !condition(); i++)
            {
                await Task.Delay(50);
            }

            Assert.True(condition());
        }

        /// <summary>Adds a named, commissioned node without a known address to the fabric for one test.</summary>
        private sealed class NodeScope : IDisposable
        {
            public NodeScope(ushort discriminator, uint passcode)
            {
                Key = passcode.ToString(System.Globalization.CultureInfo.InvariantCulture) + discriminator.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Name = "node-" + Guid.NewGuid().ToString("N");
                Node = new MatterNode
                {
                    Name = Name,
                    NodeId = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8)),
                    SetupCode = passcode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Discriminator = discriminator.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };

                Controller._fabric.Nodes[Key] = Node;
            }

            public string Key { get; }

            public string Name { get; }

            public MatterNode Node { get; }

            /// <summary>Gives the node a secure session, as if CASE had succeeded with an offline device.</summary>
            public void Connect() =>
                typeof(MatterNode).GetField("_secureSession", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Node, new OfflineSession());

            public void Dispose() => Controller._fabric.Nodes.TryRemove(Key, out _);
        }

        /// <summary>A secure session whose device stopped answering: no exchange can be opened.</summary>
        private sealed class OfflineSession : Matter.Core.ISession
        {
            public const string Reason = "The test device is offline.";

            public Matter.Core.IConnection Connection => null;

            public ulong SourceNodeId { get; set; }

            public ulong DestinationNodeId { get; set; }

            public ushort SessionId => 1;

            public ushort PeerSessionId => 1;

            public bool UseMRP => false;

            public uint MessageCounter { get; set; }

            public Matter.Core.MessageExchange CreateExchange(ulong sourceNodeId, ulong destinationNodeId) => throw new InvalidOperationException(Reason);

            public byte[] Encode(Matter.Core.MessageFrame message) => throw new InvalidOperationException(Reason);

            public Matter.Core.MessageFrame Decode(byte[] messageFrameBytes) => throw new InvalidOperationException(Reason);

            public Task<byte[]> ReadAsync(CancellationToken token) => throw new InvalidOperationException(Reason);

            public Task SendAsync(byte[] payload) => throw new InvalidOperationException(Reason);
        }
    }
}
