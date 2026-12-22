namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Server;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading.Tasks;
    using UAEdgeTranslator.Tests;
    using Xunit;

    /// <summary>
    /// The structures an OPC UA Thing Description describes with <c>uav:structureDefinition</c> become structure
    /// DataTypes in the asset's own namespace, and a value of such a DataType is written back to the remote server
    /// in the layout of its DataType.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class OPCUAStructureTypeTests
    {
        private const string Point = """
            {"uav:typeName":"Point","uav:fields":[
              {"uav:name":"X","uav:dataType":"Double"},
              {"uav:name":"Stamp","uav:dataType":"DateTime"},
              {"uav:name":"Mode","uav:dataType":"Enumeration"},
              {"uav:name":"Inner","uav:structureDefinition":{"uav:typeName":"Inner","uav:fields":[
                {"uav:name":"Count","uav:dataType":"UInt16","description":"the number of items"}]}},
              {"uav:name":"History","uav:dataType":"Int32","uav:valueRank":1}]}
            """;

        private static Property StructureProperty(TypeEnum type, string definition, string mapToType = null)
        {
            JObject form = new() { ["href"] = "nsu=urn:plc;s=Value", ["uav:structureDefinition"] = JObject.Parse(definition) };
            return new Property { Type = type, OpcUaType = mapToType, Forms = [form] };
        }

        [Fact]
        public async Task Structure_types_are_registered_and_their_values_are_written_back_in_the_layout_of_the_server()
        {
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;
            Program.Drivers.Register(new OPCUAProtocolDriver());
            ThingDescription td = new()
            {
                Name = "plc",
                Base = "opc.tcp://plc:4840",
                Properties = new Dictionary<string, Property>
                {
                    ["Point"] = StructureProperty(TypeEnum.Object, Point),
                    ["Points"] = StructureProperty(TypeEnum.Array, Point),
                    ["Authored"] = StructureProperty(TypeEnum.Object, Point, "nsu=urn:x;s=Other"),
                    ["Conflicting"] = StructureProperty(TypeEnum.Object, """{"uav:typeName":"Inner","uav:fields":[{"uav:name":"Size","uav:dataType":"Int32"}]}"""),
                    ["Invalid"] = StructureProperty(TypeEnum.Object, """{"uav:typeName":"Bad","uav:fields":[{"uav:name":"V","uav:dataType":"Variant"}]}"""),
                    ["Plain"] = new Property { Type = TypeEnum.Number, Forms = [JObject.Parse("""{"href":"nsu=urn:plc;s=Plain","type":"xsd:float"}""")] }
                }
            };

            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));

            string uri = UANodeManager.AssetNamespaceUri(td.Name);
            Assert.Equal("nsu=" + uri + ";s=PointType", td.Properties["Point"].OpcUaType);
            Assert.Equal("nsu=" + uri + ";s=PointType", td.Properties["Points"].OpcUaType);
            Assert.Equal("nsu=urn:x;s=Other", td.Properties["Authored"].OpcUaType);
            Assert.Null(td.Properties["Conflicting"].OpcUaType);
            Assert.Null(td.Properties["Invalid"].OpcUaType);
            Assert.Null(td.Properties["Plain"].OpcUaType);

            ushort ns = (ushort)server.CurrentInstance.NamespaceUris.GetIndex(uri);
            NodeId pointTypeId = new("PointType", ns);
            NodeId innerTypeId = new("InnerType", ns);
            Assert.Null(UANodeManager.Instance.Find(new NodeId("BadType", ns)));

            // a DateTime is the text of the time and an enumeration its value in the translator
            DataTypeState pointType = Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(pointTypeId));
            Assert.True(pointType.DataTypeDefinition.TryGetValue(out StructureDefinition point, server.CurrentInstance.MessageContext));
            StructureField[] fields = point.Fields.ToArray();
            Assert.Equal(["X", "Stamp", "Mode", "Inner", "History"], fields.Select(f => f.Name));
            Assert.Equal([DataTypeIds.Double, DataTypeIds.String, DataTypeIds.Int32, innerTypeId, DataTypeIds.Int32], fields.Select(f => f.DataType));
            Assert.Equal([-1, -1, -1, -1, 1], fields.Select(f => f.ValueRank));

            DataTypeState innerType = Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(innerTypeId));
            Assert.True(innerType.DataTypeDefinition.TryGetValue(out StructureDefinition inner, server.CurrentInstance.MessageContext));
            StructureField count = Assert.Single(inner.Fields.ToArray());
            Assert.Equal((DataTypeIds.UInt16, "the number of items"), (count.DataType, count.Description.Text));

            // registering the Thing Description again keeps the types
            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));
            Assert.Same(pointType, UANodeManager.Instance.Find(pointTypeId));

            // the value the driver reads is encoded by the server with the registered DataType, and the driver
            // decodes that encoding back to the same value when it is written, both as bytes and as a decoded structure
            Dictionary<string, object> value = new()
            {
                ["X"] = 1.5,
                ["Stamp"] = "2024-05-01T12:00:00.0000000Z",
                ["Mode"] = 1,
                ["Inner"] = new Dictionary<string, object> { ["Count"] = (ushort)7 },
                ["History"] = new object[] { 1, 2 }
            };
            UAStructureDefinition definition = UAStructureDefinition.FromForm(td.Properties["Point"].Forms[0]);
            MethodInfo decodeLocal = typeof(OPCUAAsset).GetMethod("DecodeLocal", BindingFlags.Static | BindingFlags.NonPublic)!;

            foreach (bool decoded in new[] { false, true })
            {
                Assert.True(UANodeManager.Instance.TryEncodeStructure(pointTypeId, value, out ExtensionObject encoded, decoded));

                Dictionary<string, object> local = Assert.IsType<Dictionary<string, object>>(decodeLocal.Invoke(null, [definition, encoded, "Point"]));

                Assert.Equal(1.5, local["X"]);
                Assert.Equal("2024-05-01T12:00:00.0000000Z", local["Stamp"]);
                Assert.Equal(1, local["Mode"]);
                Assert.Equal((ushort)7, Assert.IsAssignableFrom<IDictionary<string, object>>(local["Inner"])["Count"]);
                Assert.Equal(new object[] { 1, 2 }, local["History"]);

                // in the layout of the server the time is a DateTime again
                IServiceMessageContext context = server.CurrentInstance.MessageContext;
                byte[] remote = UAStructureCodec.Encode(definition, local, context, "Point");
                Assert.Equal("2024-05-01T12:00:00.0000000Z", UAStructureCodec.Decode(definition, remote, context, localLayout: false, "Point")["Stamp"]);
                Assert.Throws<ArgumentException>(() => UAStructureCodec.Decode(definition, [.. remote, 0], context, localLayout: false, "Point"));
            }
        }

        [Fact]
        public void A_thing_description_without_structures_or_a_node_manager_registers_nothing()
        {
            OPCUAProtocolDriver driver = new();

            Assert.Null(Record.Exception(() => driver.RegisterStructureTypes(null, null)));
            Assert.Null(Record.Exception(() => driver.RegisterStructureTypes(new ThingDescription { Name = "plc", Properties = new Dictionary<string, Property>() }, null)));
        }
    }
}
