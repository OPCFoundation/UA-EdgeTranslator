namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;
    using static UAEdgeTranslator.Tests.BeckhoffAssetTests;

    /// <summary>
    /// TwinCAT structures (DUTs) described by <c>adsv:structureDefinition</c>: read and written as a whole, checked
    /// against the rules of the binding, and discovered from the data type table of the PLC or a TMC file.
    /// </summary>
    public class BeckhoffStructureTests
    {
        private const string Base = "ads://192.168.0.2/192.168.0.2.1.1:851/";

        internal const byte Padding = 0xAA;

        [Fact]
        public async Task A_structure_is_read_with_one_request_as_one_member_per_field()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.motor"] = Motor(true, -3, 1.5f, 10, -20, "ab");
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            Dictionary<string, object> motor = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(StructTag("MAIN.motor", MotorDefinition())));

            Assert.Equal(["bOn", "nSpeed", "fCurrent", "aPos", "sName"], motor.Keys);
            Assert.Equal(true, motor["bOn"]);
            Assert.Equal((short)-3, motor["nSpeed"]);
            Assert.Equal(1.5f, motor["fCurrent"]);
            Assert.Equal(new short[] { 10, -20 }, motor["aPos"]);
            Assert.Equal("ab", motor["sName"]);
            Assert.Equal("MAIN.motor", Assert.Single(plc.HandleRequests));
        }

        [Fact]
        public async Task A_structure_write_keeps_the_padding_and_the_fields_the_value_omits()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.motor"] = Motor(true, -3, 1.5f, 10, -20, "ab");
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = StructTag("MAIN.motor", MotorDefinition());

            // IEC 61131-3 names are compared without regard to case
            await asset.WriteAsync(tag, JObject.Parse("""{ "NSPEED": 100, "aPos": [1, 2] }"""));
            Assert.Equal(Motor(true, 100, 1.5f, 1, 2, "ab"), plc.Symbols["MAIN.motor"]);

            // a shorter string leaves no characters of the previous one behind
            await asset.WriteAsync(tag, new Dictionary<string, object> { ["sName"] = "z", ["fCurrent"] = null });
            Assert.Equal(Motor(true, 100, 1.5f, 1, 2, "z"), plc.Symbols["MAIN.motor"]);

            await asset.WriteAsync(tag, """{ "bOn": false, "fCurrent": -0.25 }""");
            Assert.Equal(Motor(false, 100, -0.25f, 1, 2, "z"), plc.Symbols["MAIN.motor"]);

            Dictionary<string, object> motor = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag));
            Assert.Equal((false, (short)100, -0.25f, "z"), ((bool)motor["bOn"], (short)motor["nSpeed"], (float)motor["fCurrent"], (string)motor["sName"]));
        }

        public static TheoryData<object> InvalidMotors => new()
        {
            JObject.Parse("""{ "nope": 1 }"""),
            JObject.Parse("""{ "aPos": [1] }"""),
            JObject.Parse("""{ "aPos": [1, 2, 3] }"""),
            JObject.Parse("""{ "aPos": 1 }"""),
            JObject.Parse("""{ "nSpeed": [1, 2] }"""),
            JObject.Parse("""{ "nSpeed": 40000 }"""),
            JObject.Parse("""{ "bOn": true, "fCurrent": "fast" }"""),
            new Dictionary<string, object>(StringComparer.Ordinal) { ["nSpeed"] = 1, ["NSPEED"] = 2 },
            "{ not json",
            "fast",
            5,
            new[] { 1, 2 },
            new byte[3]
        };

        [Theory]
        [MemberData(nameof(InvalidMotors))]
        public async Task A_structure_value_the_definition_does_not_describe_never_reaches_the_device(object value)
        {
            FakeAdsDevice plc = new();
            byte[] before = Motor(true, -3, 1.5f, 10, -20, "ab");
            plc.Symbols["MAIN.motor"] = [.. before];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(StructTag("MAIN.motor", MotorDefinition()), value));

            Assert.Equal(before, plc.Symbols["MAIN.motor"]);
            Assert.Empty(plc.HandleRequests);
        }

        [Fact]
        public async Task An_OPC_UA_structure_is_written_from_its_binary_encoding()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.motor"] = Motor(true, -3, 1.5f, 10, -20, "ab");
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = StructTag("MAIN.motor", MotorDefinition());

            // Boolean, Int16, Float, Int32 length and Int16 elements, and a null String, which keeps the field
            byte[] body = Body(false, 1234, 0.5f, [7, 8], null);
            await asset.WriteAsync(tag, new global::Opc.Ua.ExtensionObject(new global::Opc.Ua.NodeId("ST_MotorType", 2), new global::Opc.Ua.ByteString(body)));
            Assert.Equal(Motor(false, 1234, 0.5f, 7, 8, "ab"), plc.Symbols["MAIN.motor"]);

            await asset.WriteAsync(tag, Body(true, 1, 2f, [3, 4], "hi"));
            Assert.Equal(Motor(true, 1, 2f, 3, 4, "hi"), plc.Symbols["MAIN.motor"]);

            // the encoding must describe exactly the fields of the definition
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, Body(true, 1, 2f, [3, 4], "hi").Append((byte)0).ToArray()));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, Body(true, 1, 2f, [3, 4], "hi")[..^1]));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, Body(true, 1, 2f, [3, 4, 5], "hi")));
            Assert.Equal(Motor(true, 1, 2f, 3, 4, "hi"), plc.Symbols["MAIN.motor"]);
        }

        [Fact]
        public async Task Nested_structures_and_arrays_of_structures_are_transferred_as_a_whole()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.axes"] = [.. Axis(1f, (true, 5), (false, 1), (true, 2)), .. Axis(2f, (false, 6), (true, 3), (false, 4))];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = StructTag("MAIN.axes", AxisDefinition(), 2);

            Dictionary<string, object>[] axes = Assert.IsType<Dictionary<string, object>[]>(await asset.ReadAsync(tag));
            Assert.Equal(2, axes.Length);
            Assert.Equal(2f, axes[1]["fPos"]);
            Dictionary<string, object> state = Assert.IsType<Dictionary<string, object>>(axes[1]["stState"]);
            Assert.Equal((false, (short)6), ((bool)state["bReady"], (short)state["nCode"]));
            Dictionary<string, object>[] states = Assert.IsType<Dictionary<string, object>[]>(axes[0]["aStates"]);
            Assert.Equal([(short)1, (short)2], states.Select(s => (short)s["nCode"]));

            await asset.WriteAsync(tag, JArray.Parse("""
                [
                  { "stState": { "nCode": 7 } },
                  { "fPos": 2.5, "aStates": [ { "bReady": false }, { } ] }
                ]
                """));
            Assert.Equal([.. Axis(1f, (true, 7), (false, 1), (true, 2)), .. Axis(2.5f, (false, 6), (false, 3), (false, 4))], plc.Symbols["MAIN.axes"]);

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, JArray.Parse("""[ { "fPos": 1 } ]""")));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, JArray.Parse("""[ { }, { "aStates": [ { } ] } ]""")));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, JObject.Parse("""{ "fPos": 1 }""")));
        }

        [Fact]
        public async Task A_device_that_holds_another_size_than_the_definition_is_reported()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.motor"] = new byte[12];
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = StructTag("MAIN.motor", MotorDefinition());

            await Assert.ThrowsAsync<InvalidDataException>(() => asset.ReadAsync(tag));
            await Assert.ThrowsAsync<InvalidDataException>(() => asset.WriteAsync(tag, JObject.Parse("""{ "nSpeed": 1 }""")));
            Assert.Equal(new byte[12], plc.Symbols["MAIN.motor"]);
        }

        [Fact]
        public void A_structure_form_is_tagged_with_its_type_name()
        {
            AssetTag tag = StructTag("MAIN.motor", MotorDefinition());
            AdsForm form = FormOf(tag);

            Assert.Equal("ST_Motor", tag.Type);
            Assert.True(form.IsStructure);
            Assert.Null(form.Type);
            Assert.Equal(16, form.TotalSize);
            Assert.Equal(32, FormOf(StructTag("MAIN.motors", MotorDefinition(), 2)).TotalSize);
        }

        [Theory]
        [InlineData("type and structure")]
        [InlineData("scale")]
        [InlineData("offset")]
        [InlineData("overlap")]
        [InlineData("beyond the byte size")]
        [InlineData("duplicate name")]
        [InlineData("field type and structure")]
        [InlineData("field without type")]
        [InlineData("field name")]
        [InlineData("length of an integer")]
        [InlineData("array of strings")]
        [InlineData("no byte offset")]
        [InlineData("negative byte offset")]
        [InlineData("no type name")]
        [InlineData("no byte size")]
        [InlineData("no fields")]
        [InlineData("unknown field type")]
        [InlineData("zero element count")]
        public void A_structure_definition_that_breaks_a_rule_of_the_binding_is_rejected(string rule)
        {
            JObject definition = MotorDefinition();
            JArray fields = (JArray)definition["adsv:fields"];
            JObject form = StructForm("MAIN.motor", definition);
            switch (rule)
            {
                case "type and structure": form["adsv:type"] = "adsv:INT"; break;
                case "scale": form["adsv:scale"] = 2; break;
                case "offset": form["adsv:offset"] = 1; break;
                case "overlap": fields[1]["adsv:byteOffset"] = 0; break;
                case "beyond the byte size": definition["adsv:byteSize"] = 14; break;
                case "duplicate name": fields[2]["adsv:name"] = "NSPEED"; break;
                case "field type and structure": fields[0]["adsv:structureDefinition"] = StateDefinition(); break;
                case "field without type": ((JObject)fields[0]).Remove("adsv:type"); break;
                case "field name": fields[0]["adsv:name"] = "b On"; break;
                case "length of an integer": fields[1]["adsv:length"] = 2; break;
                case "array of strings": fields[4]["adsv:elementCount"] = 2; break;
                case "no byte offset": ((JObject)fields[0]).Remove("adsv:byteOffset"); break;
                case "negative byte offset": fields[0]["adsv:byteOffset"] = -1; break;
                case "no type name": definition.Remove("adsv:typeName"); break;
                case "no byte size": definition.Remove("adsv:byteSize"); break;
                case "no fields": definition["adsv:fields"] = new JArray(); break;
                case "unknown field type": fields[0]["adsv:type"] = "adsv:MOTOR"; break;
                case "zero element count": fields[3]["adsv:elementCount"] = 0; break;
            }

            form["adsv:structureDefinition"] = definition;
            Assert.Throws<ArgumentException>(() => CreateTags(Thing(Base, ("x", StructProperty(form)))));
        }

        [Fact]
        public void Structure_definitions_nest_no_more_than_32_levels()
        {
            AdsStructureDefinition Nest(int levels)
            {
                AdsStructureDefinition definition = new()
                {
                    TypeName = "ST_Level1",
                    ByteSize = 1,
                    Fields = [new AdsFieldDefinition { Name = "b", Type = "adsv:BYTE", ByteOffset = 0 }]
                };

                for (int level = 2; level <= levels; level++)
                {
                    definition = new()
                    {
                        TypeName = "ST_Level" + level,
                        ByteSize = 1,
                        Fields = [new AdsFieldDefinition { Name = "inner", StructureDefinition = definition, ByteOffset = 0 }]
                    };
                }

                return definition;
            }

            Assert.Null(Nest(AdsStructureDefinition.MaxDepth).Validate());
            Assert.Contains("32", Nest(AdsStructureDefinition.MaxDepth + 1).Validate());
            Assert.Equal(AdsStructureDefinition.MaxDepth, Nest(AdsStructureDefinition.MaxDepth).SelfAndNested().Count());
        }

        [Theory]
        [InlineData("object", null, null, true)]
        [InlineData(null, null, null, false)]
        [InlineData("number", null, null, false)]
        [InlineData("string", null, null, false)]
        [InlineData("array", "object", 2, true)]
        [InlineData("array", null, 2, true)]
        [InlineData("array", "number", 2, false)]
        public void The_value_of_a_structure_property_is_an_object(string type, string itemType, int? count, bool valid)
        {
            JObject form = StructForm("MAIN.motor", MotorDefinition(), count);
            JObject property = new() { ["forms"] = new JArray(form) };
            if (type != null)
            {
                property["type"] = type;
            }

            if (itemType != null)
            {
                property["items"] = new JObject { ["type"] = itemType };
            }

            if (valid)
            {
                Assert.Single(CreateTags(Thing(Base, ("x", property))));
            }
            else
            {
                Assert.Throws<ArgumentException>(() => CreateTags(Thing(Base, ("x", property))));
            }
        }

        [Fact]
        public void A_type_name_has_one_layout_in_a_thing_description()
        {
            JObject other = MotorDefinition();
            other["adsv:fields"][0]["description"] = "the motor runs";
            Assert.Equal(2, CreateTags(Thing(Base, ("a", StructProperty(StructForm("MAIN.a", MotorDefinition()))), ("b", StructProperty(StructForm("MAIN.b", other))))).Count);

            other["adsv:byteSize"] = 20;
            Assert.Throws<ArgumentException>(() => CreateTags(Thing(Base, ("a", StructProperty(StructForm("MAIN.a", MotorDefinition()))), ("b", StructProperty(StructForm("MAIN.b", other))))));

            // a nested definition counts too
            JObject state = StateDefinition();
            state["adsv:typeName"] = "ST_Motor";
            JObject axis = AxisDefinition();
            axis["adsv:fields"][1]["adsv:structureDefinition"] = state;
            axis["adsv:fields"][2]["adsv:structureDefinition"] = state.DeepClone();
            Assert.Throws<ArgumentException>(() => CreateTags(Thing(Base, ("a", StructProperty(StructForm("MAIN.a", MotorDefinition()))), ("b", StructProperty(StructForm("MAIN.b", axis))))));
        }

        [Fact]
        public void Layouts_are_compared_without_descriptions_but_with_element_counts()
        {
            AdsStructureDefinition a = MotorDefinition().ToObject<AdsStructureDefinition>();
            AdsStructureDefinition b = MotorDefinition().ToObject<AdsStructureDefinition>();
            b.Fields[0].Description = "the motor runs";
            Assert.True(a.SameLayout(b));

            b.Fields[1].ElementCount = 1;
            Assert.False(a.SameLayout(b));
        }

        [Fact]
        public void A_driver_without_a_thing_or_server_registers_no_types()
        {
            BeckhoffProtocolDriver driver = new();

            driver.RegisterStructureTypes(null, null);
            driver.RegisterStructureTypes(Thing(Base, ("x", StructProperty(StructForm("MAIN.motor", MotorDefinition())))), null);
        }

        [Fact]
        public async Task The_data_type_table_of_the_plc_is_uploaded()
        {
            FakeAdsDevice plc = new();
            AddMotorDataTypes(plc);
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            IReadOnlyList<AdsDataTypeInfo> dataTypes = await asset.GetDataTypesAsync();

            Assert.Equal(["E_State", "ST_Motor"], dataTypes.Select(t => t.Name));
            Assert.Equal(("INT", 2L), (dataTypes[0].TypeName, dataTypes[0].Size));
            AdsDataTypeInfo motor = dataTypes[1];
            Assert.Equal(24, motor.Size);
            Assert.Equal(["bOn", "eState", "fCurrent", "aPos", "sName", "pNext", "nSpeed"], motor.SubItems.Select(m => m.Name));
            Assert.Equal("is running", motor.SubItems[0].Comment);
            Assert.Equal((1L, 2L), (motor.SubItems[3].ArrayDimensions.Single().LowerBound, motor.SubItems[3].ArrayDimensions.Single().Elements));
            Assert.Equal((12L, 3L), (motor.SubItems[4].Offset, motor.SubItems[4].Size));
            Assert.True(motor.SubItems[5].IsPointer);
            Assert.True(motor.SubItems[6].HasNoByteOffset);
        }

        [Fact]
        public async Task A_malformed_data_type_table_is_reported()
        {
            FakeAdsDevice plc = new();
            byte[] entry = FakeAdsDevice.DataType("ST_Bad", "", 4);
            BitConverter.GetBytes((ushort)1).CopyTo(entry, 40);
            plc.DataTypeTable.Add(entry);
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await Assert.ThrowsAsync<InvalidDataException>(() => asset.GetDataTypesAsync());
        }

        [Fact]
        public async Task Browse_describes_structures_with_the_data_type_table_of_the_plc()
        {
            FakeAdsDevice plc = new();
            AddMotorDataTypes(plc);
            byte[] motor = [1, Padding, 2, 0, .. BitConverter.GetBytes(3.5f), 4, 0, 5, 0, (byte)'h', (byte)'i', 0, Padding, 1, 2, 3, 4, 5, 6, 7, 8];
            plc.AddSymbol("MAIN.motor", "ST_Motor", motor);
            plc.AddSymbol("MAIN.motors", "ARRAY [0..1] OF ST_Motor", new byte[48]);
            plc.AddSymbol("MAIN.state", "E_State", BitConverter.GetBytes((short)2));
            plc.AddSymbol("MAIN.unknown", "ST_Unknown", new byte[4]);
            plc.AddSymbol("MAIN.matrix", "ARRAY [0..1, 0..1] OF ST_Motor", new byte[96]);
            plc.AddSymbol("MAIN.temp", "REAL", BitConverter.GetBytes(21.5f));
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            ThingDescription browsed = await BeckhoffProtocolDriver.BrowseAsync(asset, "plc", Base);
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(JsonConvert.SerializeObject(browsed));

            Assert.Equal(["MAIN.motor", "MAIN.motors", "MAIN.state", "MAIN.temp"], td.Properties.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Property property = td.Properties["MAIN.motor"];
            Assert.Equal((TypeEnum.Object, true, "nsu=http://opcfoundation.org/UA/plc/;s=ST_MotorType"), (property.Type, property.ReadOnly, property.OpcUaType));

            BeckhoffProtocolDriver driver = new();
            Dictionary<string, AssetTag> tags = td.Properties.ToDictionary(
                p => p.Key,
                p => driver.CreateTag(td, Assert.Single(p.Value.Forms), td.Name, 1, p.Key, null, null));

            AdsStructureDefinition definition = FormOf(tags["MAIN.motor"]).StructureDefinition;
            Assert.Equal(("ST_Motor", 24L), (definition.TypeName, definition.ByteSize));

            // the pointer and the property have no value in the structure, the enumeration is its base type
            Assert.Equal(["bOn", "eState", "fCurrent", "aPos", "sName"], definition.Fields.Select(f => f.Name));
            Assert.Equal(["adsv:BOOL", "adsv:INT", "adsv:REAL", "adsv:INT", "adsv:STRING"], definition.Fields.Select(f => f.Type));
            Assert.Equal([0L, 2L, 4L, 8L, 12L], definition.Fields.Select(f => f.ByteOffset.Value));
            Assert.Equal((2L, 2L), (definition.Fields[3].ElementCount, definition.Fields[4].Length));
            Assert.Equal("is running", definition.Fields[0].Description);

            Dictionary<string, object> value = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tags["MAIN.motor"]));
            Assert.Equal((true, (short)2, 3.5f, "hi"), ((bool)value["bOn"], (short)value["eState"], (float)value["fCurrent"], (string)value["sName"]));
            Assert.Equal(new short[] { 4, 5 }, value["aPos"]);

            Property motors = td.Properties["MAIN.motors"];
            Assert.Equal((TypeEnum.Array, TypeEnum.Object, 2, 2), (motors.Type, motors.Items.Type, motors.MinItems, motors.MaxItems));
            Assert.Equal(("ST_Motor", 2L), (FormOf(tags["MAIN.motors"]).StructureDefinition.TypeName, FormOf(tags["MAIN.motors"]).ElementCount));
            Assert.Equal(2, Assert.IsType<Dictionary<string, object>[]>(await asset.ReadAsync(tags["MAIN.motors"])).Length);

            Assert.Equal(("MAIN.state", "adsv:INT"), (FormOf(tags["MAIN.state"]).Href, FormOf(tags["MAIN.state"]).Type));
            Assert.Equal((short)2, await asset.ReadAsync(tags["MAIN.state"]));
        }

        [Fact]
        public async Task Browse_without_a_data_type_table_leaves_the_structures_out()
        {
            FakeAdsDevice plc = new();
            byte[] entry = FakeAdsDevice.DataType("ST_Bad", "", 4);
            BitConverter.GetBytes((ushort)1).CopyTo(entry, 40);
            plc.DataTypeTable.Add(entry);
            plc.AddSymbol("MAIN.motor", "ST_Motor", new byte[24]);
            plc.AddSymbol("MAIN.temp", "REAL", BitConverter.GetBytes(21.5f));
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            ThingDescription td = await BeckhoffProtocolDriver.BrowseAsync(asset, "plc", Base);

            Assert.Equal("MAIN.temp", Assert.Single(td.Properties.Keys));
        }

        [Fact]
        public void A_TMC_structure_is_mapped_with_its_nested_structures()
        {
            Dictionary<string, AdsDataTypeInfo> dataTypes = AxisDataTypes();
            List<string> skipped = [];

            Assert.True(AdsTypeMapping.TryCreateProperty("MAIN.axis", "ST_Axis", 16, dataTypes, "plc", out Property property, skipped));

            Assert.Equal((TypeEnum.Object, "nsu=http://opcfoundation.org/UA/plc/;s=ST_AxisType"), (property.Type, property.OpcUaType));
            AdsForm form = Assert.IsType<AdsForm>(Assert.Single(property.Forms));
            Assert.Null(form.Validate());
            AdsStructureDefinition axis = form.StructureDefinition;
            Assert.Equal(["fPos", "stState", "aStates"], axis.Fields.Select(f => f.Name));
            Assert.Equal("ST_State", axis.Fields[1].StructureDefinition.TypeName);
            Assert.Equal(("ST_State", 2L, 8L), (axis.Fields[2].StructureDefinition.TypeName, axis.Fields[2].ElementCount.Value, axis.Fields[2].ByteOffset.Value));
            Assert.Equal(2, skipped.Count);
            Assert.Contains(skipped, s => s.StartsWith("ST_Axis.bBit ", StringComparison.Ordinal));
            Assert.Contains(skipped, s => s.StartsWith("ST_Axis.pSelf ", StringComparison.Ordinal));

            // the generator writes the form as the binding terms
            JObject json = JObject.FromObject(property, JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
            Assert.Equal("ST_State", (string)json["forms"][0]["adsv:structureDefinition"]["adsv:fields"][1]["adsv:structureDefinition"]["adsv:typeName"]);
            Assert.Null(json["forms"][0]["adsv:type"]);

            Assert.True(AdsTypeMapping.TryCreateProperty("MAIN.states", "ARRAY [1..3] OF ST_State", 12, dataTypes, "plc", out Property states));
            Assert.Equal((TypeEnum.Array, TypeEnum.Object, 3), (states.Type, states.Items.Type, states.MaxItems));
            Assert.Equal(3L, ((AdsForm)states.Forms[0]).ElementCount);

            Assert.True(AdsTypeMapping.TryCreateProperty("MAIN.state", "E_Mode", 2, dataTypes, "plc", out Property mode));
            Assert.Equal(("adsv:UINT", TypeEnum.Integer), (((AdsForm)mode.Forms[0]).Type, mode.Type));
            Assert.Equal("nsu=http://opcfoundation.org/UA/;i=5", mode.OpcUaType);

            Assert.True(AdsTypeMapping.TryCreateProperty("MAIN.x", "INT", 2, dataTypes, "plc", out Property elementary));
            Assert.Equal(TypeEnum.Integer, elementary.Type);
        }

        [Theory]
        [InlineData("ST_Axis", 20)]
        [InlineData("ARRAY [0..1, 0..1] OF ST_State", 16)]
        [InlineData("ARRAY [0..2] OF ST_State", 8)]
        [InlineData("ST_Pointers", 8)]
        [InlineData("ST_Loop", 4)]
        [InlineData("ST_Unknown", 4)]
        [InlineData("POINTER TO ST_State", 8)]
        [InlineData("REFERENCE TO ST_State", 8)]
        [InlineData("T_Vector", 8)]
        public void TMC_types_the_binding_cannot_describe_are_not_mapped(string typeName, long size)
        {
            Assert.False(AdsTypeMapping.TryCreateProperty("MAIN.x", typeName, size, AxisDataTypes(), "plc", out _));
        }

        private static JObject MotorDefinition() => JObject.Parse("""
            {
              "adsv:typeName": "ST_Motor",
              "adsv:byteSize": 16,
              "adsv:fields": [
                { "adsv:name": "bOn", "adsv:type": "adsv:BOOL", "adsv:byteOffset": 0 },
                { "adsv:name": "nSpeed", "adsv:type": "adsv:INT", "adsv:byteOffset": 2 },
                { "adsv:name": "fCurrent", "adsv:type": "adsv:REAL", "adsv:byteOffset": 4 },
                { "adsv:name": "aPos", "adsv:type": "adsv:INT", "adsv:byteOffset": 8, "adsv:elementCount": 2 },
                { "adsv:name": "sName", "adsv:type": "adsv:STRING", "adsv:byteOffset": 12, "adsv:length": 2 }
              ]
            }
            """);

        /// <summary>The bytes of an ST_Motor, with padding after bOn and sName.</summary>
        private static byte[] Motor(bool on, short speed, float current, short pos0, short pos1, string name)
        {
            byte[] text = new byte[3];
            Encoding.ASCII.GetBytes(name).CopyTo(text, 0);
            return [(byte)(on ? 1 : 0), Padding, .. BitConverter.GetBytes(speed), .. BitConverter.GetBytes(current), .. BitConverter.GetBytes(pos0), .. BitConverter.GetBytes(pos1), .. text, Padding];
        }

        /// <summary>The OPC UA binary encoding of an ST_MotorType value.</summary>
        private static byte[] Body(bool on, short speed, float current, short[] positions, string name)
        {
            List<byte> body = [(byte)(on ? 1 : 0), .. BitConverter.GetBytes(speed), .. BitConverter.GetBytes(current), .. BitConverter.GetBytes(positions.Length)];
            foreach (short position in positions)
            {
                body.AddRange(BitConverter.GetBytes(position));
            }

            body.AddRange(BitConverter.GetBytes(name == null ? -1 : name.Length));
            body.AddRange(Encoding.UTF8.GetBytes(name ?? string.Empty));
            return [.. body];
        }

        internal static JObject StateDefinition() => JObject.Parse("""
            {
              "adsv:typeName": "ST_State",
              "adsv:byteSize": 4,
              "adsv:fields": [
                { "adsv:name": "bReady", "adsv:type": "adsv:BOOL", "adsv:byteOffset": 0 },
                { "adsv:name": "nCode", "adsv:type": "adsv:INT", "adsv:byteOffset": 2 }
              ]
            }
            """);

        private static JObject AxisDefinition() => new()
        {
            ["adsv:typeName"] = "ST_Axis",
            ["adsv:byteSize"] = 16,
            ["adsv:fields"] = new JArray(
                new JObject { ["adsv:name"] = "fPos", ["adsv:type"] = "adsv:REAL", ["adsv:byteOffset"] = 0 },
                new JObject { ["adsv:name"] = "stState", ["adsv:structureDefinition"] = StateDefinition(), ["adsv:byteOffset"] = 4 },
                new JObject { ["adsv:name"] = "aStates", ["adsv:structureDefinition"] = StateDefinition(), ["adsv:byteOffset"] = 8, ["adsv:elementCount"] = 2 })
        };

        /// <summary>The bytes of an ST_Axis: fPos, stState and aStates, with padding after every bReady.</summary>
        private static byte[] Axis(float pos, (bool Ready, short Code) state, (bool Ready, short Code) first, (bool Ready, short Code) second)
        {
            static byte[] State((bool Ready, short Code) s) => [(byte)(s.Ready ? 1 : 0), Padding, .. BitConverter.GetBytes(s.Code)];
            return [.. BitConverter.GetBytes(pos), .. State(state), .. State(first), .. State(second)];
        }

        private static JObject StructForm(string href, JObject definition, int? count = null)
        {
            JObject form = new()
            {
                ["href"] = href,
                ["op"] = new JArray("readproperty", "writeproperty"),
                ["contentType"] = AdsForm.OctetStream,
                ["adsv:structureDefinition"] = definition
            };

            if (count != null)
            {
                form["adsv:elementCount"] = count;
            }

            return form;
        }

        private static JObject StructProperty(JObject form)
        {
            JObject property = new() { ["type"] = "object", ["forms"] = new JArray(form) };
            if (form["adsv:elementCount"] is JValue count)
            {
                property["type"] = "array";
                property["items"] = new JObject { ["type"] = "object" };
                property["minItems"] = count.DeepClone();
                property["maxItems"] = count.DeepClone();
            }

            return property;
        }

        internal static AssetTag StructTag(string href, JObject definition, int? count = null)
        {
            return CreateTags(Thing(Base, ("x", StructProperty(StructForm(href, definition, count)))))["x"];
        }

        /// <summary>
        /// ST_Motor as the PLC's data type table describes it: an enumeration, an array, a string, a pointer and a
        /// property, which has no storage in the instance.
        /// </summary>
        private static void AddMotorDataTypes(FakeAdsDevice plc)
        {
            plc.DataTypeTable.Add(FakeAdsDevice.DataType("E_State", "INT", 2));
            plc.DataTypeTable.Add(FakeAdsDevice.DataType(
                "ST_Motor",
                "",
                24,
                members:
                [
                    FakeAdsDevice.DataType("bOn", "BOOL", 1, 0, comment: "is running"),
                    FakeAdsDevice.DataType("eState", "E_State", 2, 2),
                    FakeAdsDevice.DataType("fCurrent", "REAL", 4, 4),
                    FakeAdsDevice.DataType("aPos", "ARRAY [1..2] OF INT", 4, 8, dimensions: [(1, 2)]),
                    FakeAdsDevice.DataType("sName", "STRING(2)", 3, 12),
                    FakeAdsDevice.DataType("pNext", "POINTER TO ST_Motor", 8, 16),
                    FakeAdsDevice.DataType("nSpeed", "INT", 2, 0, flags: AdsDataTypeInfo.PropItem)
                ]));
        }

        /// <summary>ST_Axis and the types around it, as a TMC file describes them.</summary>
        private static Dictionary<string, AdsDataTypeInfo> AxisDataTypes()
        {
            static AdsDataTypeInfo Member(string name, string type, long size, long offset, uint flags = 0, bool pointer = false) =>
                new() { Name = name, TypeName = type, Size = size, Offset = offset, Flags = flags, IsPointer = pointer };

            AdsDataTypeInfo state = new() { Name = "ST_State", Size = 4 };
            state.SubItems.Add(Member("bReady", "BOOL", 1, 0));
            state.SubItems.Add(Member("nCode", "INT", 2, 2));

            AdsDataTypeInfo axis = new() { Name = "ST_Axis", Size = 16 };
            axis.SubItems.Add(Member("fPos", "REAL", 4, 0));
            axis.SubItems.Add(Member("stState", "ST_State", 4, 4));
            AdsDataTypeInfo states = Member("aStates", "ST_State", 8, 8);
            states.ArrayDimensions.Add(new AdsArrayDimension(0, 2));
            axis.SubItems.Add(states);
            axis.SubItems.Add(Member("bBit", "BIT", 0, 4, AdsDataTypeInfo.BitValues));
            axis.SubItems.Add(Member("pSelf", "POINTER TO ST_Axis", 8, 8, pointer: true));

            AdsDataTypeInfo pointers = new() { Name = "ST_Pointers", Size = 8 };
            pointers.SubItems.Add(Member("p", "POINTER TO INT", 8, 0, pointer: true));

            AdsDataTypeInfo loop = new() { Name = "ST_Loop", Size = 4 };
            loop.SubItems.Add(Member("next", "ST_Loop", 4, 0));

            AdsDataTypeInfo vector = new() { Name = "T_Vector", TypeName = "REAL", Size = 8 };
            vector.ArrayDimensions.Add(new AdsArrayDimension(0, 2));

            return AdsDataTypeInfo.ByName([state, axis, pointers, loop, vector, new AdsDataTypeInfo { Name = "E_Mode", TypeName = "UINT", Size = 2 }]);
        }
    }
}
