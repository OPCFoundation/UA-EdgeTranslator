namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Edge.Translator.Tools;
    using Opc.Ua.Edge.Translator.WotCon;
    using Opc.Ua.Server;
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Text;
    using System.Threading.Tasks;
    using UAEdgeTranslator.Tests;
    using Xunit;

    /// <summary>
    /// The structures of a Modbus Thing Description (<c>modv:structureDefinition</c>) become OPC UA structure DataTypes
    /// in the asset's own namespace, and the Modbus TCP driver reads and writes their values as one block of registers.
    /// The Thing Description is the one UA-WoTGenerator generates for the M251 driver test.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class ModbusStructureTypeTests
    {
        private static ThingDescription M251()
        {
            string export = Path.Combine(AppContext.BaseDirectory, "TestData", "M251_EdgeTranslator.xml");
            return SchneiderImporterTests.Onboard(Assert.IsType<SchneiderImporter.Result>(SchneiderImporter.Import(export)));
        }

        /// <summary>The registers of an ST_Axis the M251 stores little endian, with 0xAA in the padding bytes.</summary>
        private static byte[] AxisWire(float position, string name)
        {
            byte[] memory = Enumerable.Repeat((byte)0xAA, 32).ToArray();
            BinaryPrimitives.WriteSingleLittleEndian(memory.AsSpan(0), position);
            BinaryPrimitives.WriteSingleLittleEndian(memory.AsSpan(4), 10f);
            BinaryPrimitives.WriteInt16LittleEndian(memory.AsSpan(8), 250);
            memory[10] = 1;
            BinaryPrimitives.WriteInt16LittleEndian(memory.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(memory.AsSpan(16), 42);
            memory.AsSpan(20, 12).Clear();
            Encoding.Latin1.GetBytes(name).CopyTo(memory, 20);

            byte[] wire = new byte[memory.Length];
            for (int i = 0; i < memory.Length; i += 2)
            {
                wire[i] = memory[i + 1];
                wire[i + 1] = memory[i];
            }

            return wire;
        }

        [Fact]
        public async Task Structure_types_are_registered_and_their_values_round_trip_through_the_driver()
        {
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;
            Program.Drivers.Register(new ModbusTCPProtocolDriver());
            ThingDescription td = M251();

            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));

            string uri = UANodeManager.AssetNamespaceUri(td.Name);
            Assert.Equal("nsu=" + uri + ";s=ST_AxisType", td.Properties["Axis_Command"].OpcUaType);
            Assert.Equal("nsu=" + uri + ";s=ST_AxisType", td.Properties["Axes"].OpcUaType);
            Assert.Equal("nsu=" + uri + ";s=ST_CellType", td.Properties["Cell"].OpcUaType);
            Assert.Null(td.Properties["Matrix_INT"].OpcUaType);

            ushort ns = (ushort)server.CurrentInstance.NamespaceUris.GetIndex(uri);
            NodeId axisTypeId = new("ST_AxisType", ns);
            NodeId cellTypeId = new("ST_CellType", ns);
            DataTypeState axisType = Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(axisTypeId));
            DataTypeState cellType = Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(cellTypeId));

            Assert.True(axisType.DataTypeDefinition.TryGetValue(out StructureDefinition axis, server.CurrentInstance.MessageContext));
            StructureField[] axisFields = axis.Fields.ToArray();
            Assert.Equal(["Position", "Velocity", "Torque", "Enabled", "State", "Moves", "Name"], axisFields.Select(f => f.Name));
            Assert.Equal(
                [DataTypeIds.Float, DataTypeIds.Float, DataTypeIds.Int16, DataTypeIds.Boolean, DataTypeIds.Int16, DataTypeIds.UInt32, DataTypeIds.String],
                axisFields.Select(f => f.DataType));
            Assert.Equal(11u, axisFields[6].MaxStringLength);

            Assert.True(cellType.DataTypeDefinition.TryGetValue(out StructureDefinition cell, server.CurrentInstance.MessageContext));
            StructureField[] cellFields = cell.Fields.ToArray();
            Assert.Equal(["Alarm", "Energy_kWh", "Axis", "Temperatures"], cellFields.Select(f => f.Name));
            Assert.Equal(DataTypeIds.Double, cellFields[1].DataType);
            Assert.Equal(axisTypeId, cellFields[2].DataType);
            Assert.Equal((ValueRanks.OneDimension, DataTypeIds.Int16), (cellFields[3].ValueRank, cellFields[3].DataType));

            // registering the Thing Description again keeps the types
            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));
            Assert.Same(axisType, UANodeManager.Instance.Find(axisTypeId));

            byte[] original = AxisWire(12.5f, "Axis X");
            AssetTag tag = new ModbusTCPProtocolDriver().CreateTag(td, Assert.Single(td.Properties["Axis_Command"].Forms), td.Name, 255, "Axis_Command", null, null);
            using MockModbusTcpServer plc = new(registerReadData: original);
            ModbusTCPAsset asset = new();
            await asset.ConnectAsync(IPAddress.Loopback.ToString(), plc.Port);

            try
            {
                Dictionary<string, object> value = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag));
                Assert.Equal(12.5f, value["Position"]);
                Assert.Equal("Axis X", value["Name"]);

                // the server encodes the value the driver read with the DataType the driver registered
                Assert.True(UANodeManager.Instance.TryEncodeStructure(axisTypeId, value, out ExtensionObject encoded, false));

                // a write of some fields reads the registers first and keeps the other fields and the padding
                await asset.WriteAsync(tag, new Dictionary<string, object> { ["Position"] = -3.0, ["Name"] = "Axis Y" });
                Assert.Equal(AxisWire(-3f, "Axis Y"), ModbusValueCodec.RegistersToWireBytes(Assert.Single(plc.RegisterWrites)));

                // and the encoded value is written back to the same registers
                plc.RegisterWrites.Clear();
                await asset.WriteAsync(tag, encoded);
                Assert.Equal(original, ModbusValueCodec.RegistersToWireBytes(Assert.Single(plc.RegisterWrites)));
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task Structure_arrays_and_nested_structures_are_read_and_shown_through_the_registry()
        {
            // Regression: a generated Modbus Thing Model names no uav:mapToType, so the registry registered no structure
            // types and read its structures with BadTypeMismatch; the Explorer also showed an array of structures as
            // byte strings and stopped decoding at the first nested structure field.
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;
            Program.Drivers.Register(new ModbusTCPProtocolDriver());

            byte[] axes = [.. AxisWire(1f, "X"), .. AxisWire(2f, "Y"), .. AxisWire(3f, "Z")];
            using MockModbusTcpServer plc = new(registerReadData: axes);

            string export = Path.Combine(AppContext.BaseDirectory, "TestData", "M251_EdgeTranslator.xml");
            JObject tm = JObject.Parse(SchneiderImporter.Serialize(Assert.IsType<SchneiderImporter.Result>(SchneiderImporter.Import(export)))
                .Replace("{{address}}", "127.0.0.1", StringComparison.Ordinal)
                .Replace("{{port}}", plc.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{{name}}", "M251", StringComparison.Ordinal)
                .Replace("tm:ThingModel", "Thing", StringComparison.Ordinal));
            JObject properties = (JObject)tm["properties"];
            foreach (string name in properties.Properties().Select(p => p.Name).Where(n => n is not ("Axes" or "Cell")).ToList())
            {
                properties.Remove(name);
            }

            string folder = Path.Combine(fixture.WorkingDirectory, "m251-import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "M251.jsonld"), tm.ToString());
            string storage = Path.Combine(fixture.WorkingDirectory, "wot-registry-" + Guid.NewGuid().ToString("N"));
            await using WotRegistryHost host = await WotRegistryHost.StartAsync(server, Program.Drivers, storage);
            await host.ImportSettingsFilesAsync(folder, default);

            AddressSpaceService service = new();
            string thing = (string)tm["title"] + " [xRegistry]";
            (NodeId axesId, DataValue axesValue) = await ReadUntilGoodAsync(server, service, thing, "Axes");
            (NodeId cellId, DataValue cellValue) = await ReadUntilGoodAsync(server, service, thing, "Cell");

            ushort ns = (ushort)server.CurrentInstance.NamespaceUris.GetIndex(UANodeManager.AssetNamespaceUri("M251"));
            Assert.Equal(new NodeId("ST_AxisType", ns), await ReadDataTypeAsync(server, axesId));
            Assert.Equal(new NodeId("ST_CellType", ns), await ReadDataTypeAsync(server, cellId));

            Assert.True(axesValue.WrappedValue.TryGetValue(out ArrayOf<ExtensionObject> elements), axesValue.WrappedValue.ToString());
            Assert.Equal(
                [1f, 2f, 3f],
                elements.ToArray().Select(e =>
                {
                    Assert.True(e.TryGetValue(out IEncodeable body));
                    return Assert.IsAssignableFrom<IStructure>(body)["Position"].GetFloat();
                }));
            Assert.True(cellValue.WrappedValue.TryGetValue(out ExtensionObject _), cellValue.WrappedValue.ToString());

            // The Explorer tree shows every element with its fields, and the nested structure and array fields of a structure.
            IReadOnlyDictionary<string, string> shown = await service.ReadValuesAsync([axesId.ToString(), cellId.ToString()]);
            Assert.StartsWith(
                "[{ Position = 1, Velocity = 10, Torque = 250, Enabled = True, State = 1, Moves = 42, ... (7 fields) }, { Position = 2, ",
                shown[axesId.ToString()],
                StringComparison.Ordinal);
            Assert.Contains("{ Position = 3, ", shown[axesId.ToString()], StringComparison.Ordinal);
            Assert.Contains(", Axis = { Position = ", shown[cellId.ToString()], StringComparison.Ordinal);
            Assert.Contains(", Temperatures = [", shown[cellId.ToString()], StringComparison.Ordinal);

            // The detail panel lists one row per element, and the nested fields of a structure.
            NodeDetail axesDetail = await service.GetNodeDetailAsync(axesId.ToString());
            Assert.Equal(["[0]", "[1]", "[2]"], axesDetail.Fields.Select(f => f.Name));
            Assert.All(axesDetail.Fields, f => Assert.Equal("ST_AxisType", f.DataType));
            Assert.StartsWith("{ Position = 2, ", axesDetail.Fields[1].Value, StringComparison.Ordinal);

            NodeDetail cellDetail = await service.GetNodeDetailAsync(cellId.ToString());
            Assert.Equal(["Alarm", "Energy_kWh", "Axis", "Temperatures"], cellDetail.Fields.Select(f => f.Name));
            Assert.Equal("ST_AxisType", cellDetail.Fields[2].DataType);
            Assert.StartsWith("{ Position = ", cellDetail.Fields[2].Value, StringComparison.Ordinal);
            Assert.Equal("Int16[]", cellDetail.Fields[3].DataType);
            Assert.StartsWith("[", cellDetail.Fields[3].Value, StringComparison.Ordinal);
        }

        private static async Task<(NodeId Id, DataValue Value)> ReadUntilGoodAsync(StandardServer server, AddressSpaceService service, string thing, string property)
        {
            NodeId id = NodeId.Null;
            DataValue value = DataValue.FromStatusCode(StatusCodes.BadWaitingForInitialData);
            for (int attempt = 0; attempt < 200; attempt++)
            {
                if (id.IsNull)
                {
                    AddressSpaceNode thingNode = (await service.BrowseChildrenAsync(ObjectIds.ObjectsFolder.ToString())).FirstOrDefault(c => c.Text == thing);
                    AddressSpaceNode child = thingNode == null
                        ? null
                        : (await service.BrowseChildrenAsync(thingNode.Id)).FirstOrDefault(c => c.Text == property);
                    id = child == null ? NodeId.Null : NodeId.Parse(child.Id);
                }

                if (!id.IsNull)
                {
                    value = await ReadAttributeAsync(server, id, Attributes.Value);
                    if (StatusCode.IsGood(value.StatusCode))
                    {
                        return (id, value);
                    }
                }

                await Task.Delay(50);
            }

            Assert.False(id.IsNull, property + " was never materialized.");
            Assert.Fail(property + " read: " + value.StatusCode);
            return (id, value);
        }

        private static async Task<NodeId> ReadDataTypeAsync(StandardServer server, NodeId id)
        {
            Assert.True((await ReadAttributeAsync(server, id, Attributes.DataType)).WrappedValue.TryGetValue(out NodeId dataType));
            return dataType;
        }

        private static async Task<DataValue> ReadAttributeAsync(StandardServer server, NodeId id, uint attribute)
        {
            var read = await server.CurrentInstance.NodeManager.ReadAsync(
                new OperationContext(new RequestHeader(), null, RequestType.Read, RequestLifetime.None),
                0,
                TimestampsToReturn.Both,
                new[] { new ReadValueId { NodeId = id, AttributeId = attribute } },
                default);
            return read.Item1[0];
        }
    }
}
