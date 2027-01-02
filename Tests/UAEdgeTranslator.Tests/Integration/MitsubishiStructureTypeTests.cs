namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Newtonsoft.Json;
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
    /// The Mitsubishi driver registers the structures of a Thing Description as OPC UA structure DataTypes in the
    /// asset's own namespace, and writes the values the server encodes with them.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class MitsubishiStructureTypeTests
    {
        [Fact]
        public async Task Structure_types_are_registered_and_their_values_round_trip_through_the_server()
        {
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;
            Program.Drivers.Register(new MitsubishiProtocolDriver());

            JObject form = new()
            {
                ["href"] = "./D2000",
                ["op"] = new JArray("readproperty", "writeproperty"),
                ["contentType"] = McForm.OctetStream,
                ["mcv:structureDefinition"] = JObject.Parse(MitsubishiAssetTests.Everything)
            };
            JObject broken = (JObject)form.DeepClone();
            broken["mcv:structureDefinition"]["mcv:typeName"] = "stBroken";
            broken["mcv:structureDefinition"]["mcv:wordSize"] = 1;
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(new JObject
            {
                ["name"] = "melsec",
                ["base"] = "mc://127.0.0.1:1/0,255/",
                ["properties"] = new JObject
                {
                    ["all"] = new JObject { ["type"] = "object", ["forms"] = new JArray(form) },
                    ["broken"] = new JObject { ["type"] = "object", ["forms"] = new JArray(broken) },
                    ["plain"] = new JObject { ["type"] = "integer", ["forms"] = new JArray(new JObject { ["href"] = "./D1:INT" }) }
                }
            }.ToString());

            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));

            const string uri = "http://opcfoundation.org/UA/melsec/";
            Assert.Equal($"nsu={uri};s=stAllType", td.Properties["all"].OpcUaType);
            Assert.True(string.IsNullOrEmpty(td.Properties["broken"].OpcUaType));
            Assert.True(string.IsNullOrEmpty(td.Properties["plain"].OpcUaType));

            ushort ns = (ushort)server.CurrentInstance.NamespaceUris.GetIndex(uri);
            NodeId allId = new("stAllType", ns);
            NodeId stateId = new("stStateType", ns);
            DataTypeState all = Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(allId));
            Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(stateId));
            Assert.Null(UANodeManager.Instance.Find(new NodeId("stBrokenType", ns)));

            Assert.True(all.DataTypeDefinition.TryGetValue(out StructureDefinition definition, server.CurrentInstance.MessageContext));
            Dictionary<string, StructureField> fields = definition.Fields.ToArray().ToDictionary(f => f.Name);
            Assert.Equal(DataTypeIds.Boolean, fields["On"].DataType);
            Assert.Equal(DataTypeIds.UInt16, fields["Raw"].DataType);
            Assert.Equal(DataTypeIds.Int32, fields["Position"].DataType);
            Assert.Equal(DataTypeIds.Float, fields["Speed"].DataType);
            Assert.Equal(DataTypeIds.Double, fields["Energy"].DataType);
            Assert.Equal(DataTypeIds.UInt32, fields["Mask"].DataType);
            Assert.Equal(DataTypeIds.String, fields["Cycle"].DataType);
            Assert.Equal((DataTypeIds.String, 4u), (fields["Label"].DataType, fields["Label"].MaxStringLength));
            Assert.Equal((stateId, ValueRanks.OneDimension), (fields["States"].DataType, fields["States"].ValueRank));
            Assert.Equal((stateId, ValueRanks.Scalar), (fields["State"].DataType, fields["State"].ValueRank));

            BaseDataVariableState dictionary = Assert.IsType<BaseDataVariableState>(UANodeManager.Instance.Find(new NodeId(uri + ".BinarySchema", ns)));
            Assert.True(dictionary.Value.TryGetValue(out ByteString bytes));
            string schema = Encoding.UTF8.GetString(bytes.ToArray());
            Assert.Contains("<opc:StructuredType Name=\"stAll\"", schema);
            Assert.Contains("<opc:StructuredType Name=\"stState\"", schema);
            Assert.Contains("<opc:Field Name=\"State\" TypeName=\"tns:stState\" />", schema);
            Assert.Contains("<opc:Field Name=\"States\" TypeName=\"tns:stState\" LengthField=\"NoOfStates\" />", schema);
            Assert.Contains("<opc:Field Name=\"Energy\" TypeName=\"opc:Double\" />", schema);

            // registering the Thing Description again keeps the types
            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));
            Assert.Same(all, UANodeManager.Instance.Find(allId));

            McAddress address = MitsubishiAssetTests.StructureAddress(MitsubishiAssetTests.Everything);
            ushort[] words = MitsubishiAsset.Encode(address, MitsubishiAssetTests.EverythingValue());
            Dictionary<string, object> value = Assert.IsType<Dictionary<string, object>>(MitsubishiAsset.Decode(address, words));
            foreach (bool decoded in new[] { false, true })
            {
                Assert.True(UANodeManager.Instance.TryEncodeStructure(allId, value, out ExtensionObject encoded, decoded));
                Assert.Equal(words, MitsubishiAsset.Encode(address, encoded));
            }
        }
    }
}
