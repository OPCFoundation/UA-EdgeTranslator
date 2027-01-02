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

    /// <summary>The Rockwell driver registers the UDTs of a Thing Description as OPC UA structure DataTypes.</summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class RockwellStructureTypeTests
    {
        private static readonly (string Type, uint DataType, string Schema)[] s_types =
        [
            ("BOOL", DataTypes.Boolean, "opc:Boolean"),
            ("SINT", DataTypes.SByte, "opc:SByte"),
            ("INT", DataTypes.Int16, "opc:Int16"),
            ("DINT", DataTypes.Int32, "opc:Int32"),
            ("LINT", DataTypes.Int64, "opc:Int64"),
            ("USINT", DataTypes.Byte, "opc:Byte"),
            ("BYTE", DataTypes.Byte, "opc:Byte"),
            ("UINT", DataTypes.UInt16, "opc:UInt16"),
            ("WORD", DataTypes.UInt16, "opc:UInt16"),
            ("UDINT", DataTypes.UInt32, "opc:UInt32"),
            ("DWORD", DataTypes.UInt32, "opc:UInt32"),
            ("ULINT", DataTypes.UInt64, "opc:UInt64"),
            ("LWORD", DataTypes.UInt64, "opc:UInt64"),
            ("REAL", DataTypes.Float, "opc:Float"),
            ("LREAL", DataTypes.Double, "opc:Double"),
            ("STRING", DataTypes.String, "opc:String")
        ];

        [Fact]
        public async Task Every_logix_type_gets_its_opc_ua_field_and_schema_type()
        {
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;
            RockwellProtocolDriver driver = new();
            Program.Drivers.Register(driver);

            JArray fields = [.. s_types.Select(t => new JObject { ["eipv:name"] = "f" + t.Type, ["eipv:type"] = "eipv:" + t.Type, ["eipv:byteOffset"] = 0 })];
            fields.Add(new JObject { ["eipv:name"] = "step", ["eipv:byteOffset"] = 0, ["eipv:structureDefinition"] = Nested() });
            fields.Add(new JObject { ["eipv:name"] = "steps", ["eipv:byteOffset"] = 0, ["eipv:dimensions"] = new JArray(2), ["eipv:structureDefinition"] = Nested() });
            fields.Add(new JObject { ["eipv:name"] = "unknown", ["eipv:byteOffset"] = 0 });
            JObject definition = new() { ["eipv:typeName"] = "Recipe", ["eipv:fields"] = fields };
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(new JObject
            {
                ["name"] = "logix",
                ["base"] = "eip://127.0.0.1:1/1,0/",
                ["properties"] = new JObject
                {
                    ["recipe"] = new JObject { ["type"] = "object", ["forms"] = new JArray(new JObject { ["href"] = "Recipe", ["eipv:structureDefinition"] = definition }) },
                    ["other"] = new JObject { ["type"] = "object", ["forms"] = new JArray(new JObject { ["href"] = "Other", ["eipv:structureDefinition"] = Nested() }) },
                    ["plain"] = new JObject { ["type"] = "integer", ["forms"] = new JArray(new JObject { ["href"] = "Counter", ["eipv:type"] = "eipv:DINT" }) },
                    ["broken"] = new JObject { ["type"] = "integer", ["forms"] = new JArray(new JObject { ["href"] = "Counter", ["eipv:type"] = "Colour" }) },
                    ["virtual"] = new JObject { ["type"] = "integer" }
                }
            }.ToString());

            Assert.True(UANodeManager.Instance.RegisterOwnStructureTypes(td));

            const string uri = "http://opcfoundation.org/UA/logix/";
            ushort ns = (ushort)server.CurrentInstance.NamespaceUris.GetIndex(uri);
            DataTypeState recipe = Assert.IsType<DataTypeState>(UANodeManager.Instance.Find(new NodeId("RecipeType", ns)));
            Assert.True(recipe.DataTypeDefinition.TryGetValue(out StructureDefinition structure, server.CurrentInstance.MessageContext));
            Dictionary<string, StructureField> registered = structure.Fields.ToArray().ToDictionary(f => f.Name);
            Assert.All(s_types, t => Assert.Equal(new NodeId(t.DataType), registered["f" + t.Type].DataType));
            Assert.Equal((new NodeId("StepType", ns), ValueRanks.Scalar), (registered["step"].DataType, registered["step"].ValueRank));
            Assert.Equal((new NodeId("StepType", ns), ValueRanks.OneDimension), (registered["steps"].DataType, registered["steps"].ValueRank));
            Assert.Equal(DataTypeIds.BaseDataType, registered["unknown"].DataType);

            BaseDataVariableState dictionary = Assert.IsType<BaseDataVariableState>(UANodeManager.Instance.Find(new NodeId(uri + ".BinarySchema", ns)));
            Assert.True(dictionary.Value.TryGetValue(out ByteString bytes));
            string schema = Encoding.UTF8.GetString(bytes.ToArray());
            Assert.All(s_types, t => Assert.Contains($"<opc:Field Name=\"f{t.Type}\" TypeName=\"{t.Schema}\" />", schema));
            Assert.Contains("<opc:Field Name=\"step\" TypeName=\"tns:Step\" />", schema);
            Assert.Contains("<opc:Field Name=\"steps\" TypeName=\"tns:Step\" LengthField=\"NoOfsteps\" />", schema);
            Assert.Contains("<opc:Field Name=\"unknown\" TypeName=\"opc:Variant\" />", schema);

            // a Thing Description without properties has no structures to register
            driver.RegisterStructureTypes(new ThingDescription { Name = "logix" }, UANodeManager.Instance);
            Assert.Same(recipe, UANodeManager.Instance.Find(new NodeId("RecipeType", ns)));
        }

        private static JObject Nested() => new()
        {
            ["eipv:typeName"] = "Step",
            ["eipv:byteSize"] = 4,
            ["eipv:fields"] = new JArray(new JObject { ["eipv:name"] = "Number", ["eipv:type"] = "eipv:DINT", ["eipv:byteOffset"] = 0 })
        };
    }
}
