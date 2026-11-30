namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Server;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using UAEdgeTranslator.Tests;
    using Xunit;

    /// <summary>
    /// A Beckhoff Thing Description defines its TwinCAT structures with <c>adsv:structureDefinition</c>; the driver
    /// registers them as OPC UA structure DataTypes in the asset's own namespace, and a value the driver reads is
    /// encoded by the server with that DataType and written back by the driver from the encoding.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class BeckhoffStructureTypeTests
    {
        private const string Base = "ads://127.0.0.1:1/127.0.0.1.1.1:851/";

        [Fact]
        public async Task Structure_types_are_registered_and_their_values_round_trip_through_the_server()
        {
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;
            Program.Drivers.Register(new BeckhoffProtocolDriver());

            JObject state = new()
            {
                ["adsv:typeName"] = "ST_State",
                ["adsv:byteSize"] = 4,
                ["adsv:fields"] = new JArray(
                    new JObject { ["adsv:name"] = "bReady", ["adsv:type"] = "adsv:BOOL", ["adsv:byteOffset"] = 0 },
                    new JObject { ["adsv:name"] = "nCode", ["adsv:type"] = "adsv:INT", ["adsv:byteOffset"] = 2 })
            };
            JObject axis = new()
            {
                ["adsv:typeName"] = "ST_Axis",
                ["adsv:byteSize"] = 40,
                ["adsv:fields"] = new JArray(
                    new JObject { ["adsv:name"] = "fPos", ["adsv:type"] = "adsv:LREAL", ["adsv:byteOffset"] = 0, ["description"] = "position in mm" },
                    new JObject { ["adsv:name"] = "stState", ["adsv:structureDefinition"] = state, ["adsv:byteOffset"] = 8 },
                    new JObject { ["adsv:name"] = "aStates", ["adsv:structureDefinition"] = state.DeepClone(), ["adsv:byteOffset"] = 12, ["adsv:elementCount"] = 2 },
                    new JObject { ["adsv:name"] = "aRaw", ["adsv:type"] = "adsv:BYTE", ["adsv:byteOffset"] = 20, ["adsv:elementCount"] = 3 },
                    new JObject { ["adsv:name"] = "sName", ["adsv:type"] = "adsv:STRING", ["adsv:byteOffset"] = 23, ["adsv:length"] = 9 },
                    new JObject { ["adsv:name"] = "tCycle", ["adsv:type"] = "adsv:TIME", ["adsv:byteOffset"] = 36 })
            };
            JObject form = new()
            {
                ["href"] = "MAIN.axis",
                ["op"] = new JArray("readproperty", "writeproperty"),
                ["contentType"] = AdsForm.OctetStream,
                ["adsv:structureDefinition"] = axis
            };
            ThingDescription td = BeckhoffAssetTests.Thing(Base, ("axis", new JObject { ["type"] = "object", ["forms"] = new JArray(form) }));

            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));

            // a structure property without uav:mapToType is mapped to the DataType of its structure
            Assert.Equal("nsu=http://opcfoundation.org/UA/plc/;s=ST_AxisType", td.Properties["axis"].OpcUaType);

            ushort ns = (ushort)server.CurrentInstance.NamespaceUris.GetIndex("http://opcfoundation.org/UA/plc/");
            NodeId axisTypeId = new("ST_AxisType", ns);
            DataTypeState axisType = Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(axisTypeId));
            Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(new NodeId("ST_StateType", ns)));
            Assert.True(axisType.DataTypeDefinition.TryGetValue(out StructureDefinition definition, server.CurrentInstance.MessageContext));
            StructureField[] fields = definition.Fields.ToArray();
            Assert.Equal(["fPos", "stState", "aStates", "aRaw", "sName", "tCycle"], fields.Select(f => f.Name));
            Assert.Equal(DataTypeIds.Double, fields[0].DataType);
            Assert.Equal("position in mm", fields[0].Description.Text);
            Assert.Equal(new NodeId("ST_StateType", ns), fields[1].DataType);
            Assert.Equal((ValueRanks.OneDimension, new NodeId("ST_StateType", ns)), (fields[2].ValueRank, fields[2].DataType));
            Assert.Equal((ValueRanks.OneDimension, DataTypeIds.Byte), (fields[3].ValueRank, fields[3].DataType));
            Assert.Equal((DataTypeIds.String, 9u), (fields[4].DataType, fields[4].MaxStringLength));
            Assert.Equal(DataTypeIds.String, fields[5].DataType);

            string uri = "http://opcfoundation.org/UA/plc/";
            BaseDataVariableState dictionary = Assert.IsType<BaseDataVariableState>(UANodeManager.Instance.Find(new NodeId(uri + ".BinarySchema", ns)));
            Assert.True(dictionary.Value.TryGetValue(out ByteString schemaBytes));
            string schema = Encoding.UTF8.GetString(schemaBytes.ToArray());
            Assert.Contains("<opc:StructuredType Name=\"ST_Axis\"", schema);
            Assert.Contains("<opc:Field Name=\"stState\" TypeName=\"tns:ST_State\" />", schema);
            Assert.Contains("<opc:Field Name=\"aStates\" TypeName=\"tns:ST_State\" LengthField=\"NoOfaStates\" />", schema);

            // registering the Thing Description again keeps the types
            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));
            Assert.Same(axisType, UANodeManager.Instance.Find(axisTypeId));

            BeckhoffAssetTests.FakeAdsDevice plc = new();
            byte[] original =
            [
                .. System.BitConverter.GetBytes(12.5),
                1, 0xAA, 7, 0,
                0, 0xAA, 8, 0, 1, 0xAA, 9, 0,
                1, 2, 255,
                .. Encoding.ASCII.GetBytes("axis 1"), 0, 0, 0, 0,
                0xAA, 0xAA, 0xAA,
                .. System.BitConverter.GetBytes(1500u)
            ];
            Assert.Equal(40, original.Length);
            plc.Symbols["MAIN.axis"] = [.. original];
            await using BeckhoffAsset asset = await BeckhoffAssetTests.ConnectAsync(plc);
            AssetTag tag = BeckhoffAssetTests.CreateTags(td)["axis"];

            Dictionary<string, object> value = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag));

            foreach (bool decoded in new[] { false, true })
            {
                // the server encodes the value the driver read with the DataType the driver registered
                Assert.True(UANodeManager.Instance.TryEncodeStructure(axisTypeId, value, out ExtensionObject encoded, decoded));

                await asset.WriteAsync(tag, new Dictionary<string, object>
                {
                    ["fPos"] = 0.0,
                    ["stState"] = new Dictionary<string, object> { ["bReady"] = false, ["nCode"] = 0 },
                    ["aStates"] = new object[] { new Dictionary<string, object> { ["nCode"] = 0 }, new Dictionary<string, object> { ["bReady"] = false } },
                    ["aRaw"] = new[] { 0, 0, 0 },
                    ["sName"] = "",
                    ["tCycle"] = "PT0S"
                });
                Assert.NotEqual(original, plc.Symbols["MAIN.axis"]);

                // and the driver writes the encoded value back to the same bytes, padding included
                await asset.WriteAsync(tag, encoded);
                Assert.Equal(original, plc.Symbols["MAIN.axis"]);
            }
        }
    }
}
