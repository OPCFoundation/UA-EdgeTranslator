namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Edge.Translator.Tools;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Xml.Linq;
    using Xunit;

    /// <summary>
    /// The UA-WoTGenerator Schneider Electric import turns Control Expert exchange files, Machine Expert
    /// PLCopen XML exports and Machine Expert - Basic projects into Thing Models that follow the W3C WoT Modbus
    /// binding, which the Modbus TCP driver onboards.
    /// </summary>
    public sealed class SchneiderImporterTests
    {
        private static readonly string s_controlExpert = Path.Combine(AppContext.BaseDirectory, "TestData", "Schneider_ControlExpert_Sample.xsy");
        private static readonly string s_machineExpert = Path.Combine(AppContext.BaseDirectory, "TestData", "Schneider_MachineExpert_Sample.xml");
        private static readonly string s_machineExpertBasic = Path.Combine(AppContext.BaseDirectory, "TestData", "Schneider_MachineExpertBasic_Sample.smbp");
        private static readonly string s_m251DriverTest = Path.Combine(AppContext.BaseDirectory, "TestData", "M251_EdgeTranslator.xml");

        private static SchneiderImporter.Result Import(string filename)
        {
            return Assert.IsType<SchneiderImporter.Result>(SchneiderImporter.Import(filename));
        }

        /// <summary>The Thing Description an operator creates from the generated Thing Model on onboarding.</summary>
        internal static ThingDescription Onboard(SchneiderImporter.Result result)
        {
            string json = SchneiderImporter.Serialize(result)
                .Replace("{{address}}", "192.168.10.20")
                .Replace("{{port}}", "502")
                .Replace("{{name}}", "Line1")
                .Replace("tm:ThingModel", "Thing");
            return JsonConvert.DeserializeObject<ThingDescription>(json);
        }

        private static JObject Properties(string filename)
        {
            return (JObject)JObject.Parse(SchneiderImporter.Serialize(Import(filename)))["properties"];
        }

        [Fact]
        public void The_thing_model_declares_the_modbus_binding_and_a_template_base()
        {
            SchneiderImporter.Result result = Import(s_controlExpert);
            JObject tm = JObject.Parse(SchneiderImporter.Serialize(result));

            Assert.Equal(SchneiderTool.ControlExpert, result.Tool);
            Assert.Contains(tm["@context"], c => c is JObject o && (string)o[SchneiderImporter.ModbusPrefix] == SchneiderImporter.ModbusNamespace);
            Assert.Equal("tm:ThingModel", (string)Assert.Single((JArray)tm["@type"]));
            Assert.Equal("urn:Schneider_ControlExpert_Sample", (string)tm["id"]);

            (string host, int port, byte unitId) = ModbusTCPProtocolDriver.ParseBase(Onboard(result).Base);
            Assert.Equal("192.168.10.20", host);
            Assert.Equal(502, port);
            Assert.Equal(1, unitId);
        }

        [Theory]
        [InlineData("Schneider_ControlExpert_Sample.xsy", 1)]
        [InlineData("Schneider_MachineExpert_Sample.xml", 255)]
        [InlineData("Schneider_MachineExpertBasic_Sample.smbp", 1)]
        [InlineData("M251_EdgeTranslator.xml", 255)]
        public void Machine_Expert_controllers_are_reached_on_unit_id_255(string sample, int expectedUnitId)
        {
            (_, _, byte unitId) = ModbusTCPProtocolDriver.ParseBase(Onboard(Import(Path.Combine(AppContext.BaseDirectory, "TestData", sample))).Base);

            Assert.Equal(expectedUnitId, unitId);
        }

        [Theory]
        [InlineData("Schneider_ControlExpert_Sample.xsy", 12)]
        [InlineData("Schneider_MachineExpert_Sample.xml", 8)]
        [InlineData("Schneider_MachineExpertBasic_Sample.smbp", 6)]
        [InlineData("M251_EdgeTranslator.xml", 42)]
        public void Every_property_is_accepted_by_the_modbus_driver(string sample, int count)
        {
            ThingDescription td = Onboard(Import(Path.Combine(AppContext.BaseDirectory, "TestData", sample)));
            ModbusTCPProtocolDriver driver = new();

            Assert.Equal(count, td.Properties.Count);
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                object form = Assert.Single(property.Value.Forms);
                AssetTag tag = driver.CreateTag(td, form, td.Name, 1, property.Key, null, null);
                Assert.Equal(property.Key, tag.Name);
                Assert.False(property.Value.ReadOnly);
            }
        }

        [Theory]
        [InlineData("Pump_Run", "10?quantity=1", "xsd:boolean", "Coil", "boolean", null)]
        [InlineData("Valve_Open", "11?quantity=1", "xsd:boolean", "Coil", "boolean", null)]
        [InlineData("Tank_Level", "100?quantity=2", "xsd:float", "HoldingRegister", "number", false)]
        [InlineData("Setpoint", "200?quantity=1", "xsd:short", "HoldingRegister", "integer", null)]
        [InlineData("Status_Word", "201?quantity=1", "xsd:unsignedShort", "HoldingRegister", "integer", null)]
        [InlineData("Batch_Count", "202?quantity=2", "xsd:integer", "HoldingRegister", "integer", false)]
        [InlineData("Total_Energy", "204?quantity=2", "xsd:unsignedInt", "HoldingRegister", "integer", false)]
        [InlineData("Cycle_Time", "206?quantity=2", "xsd:unsignedInt", "HoldingRegister", "integer", false)]
        [InlineData("Flow_Total", "208?quantity=4", "xsd:double", "HoldingRegister", "number", false)]
        public void Control_Expert_variables_on_M_and_MW_become_coils_and_holding_registers(
            string name, string href, string modbusType, string entity, string wotType, bool? mostSignificantWord)
        {
            AssertProperty(Properties(s_controlExpert), name, href, modbusType, entity, wotType, mostSignificantWord);
        }

        [Theory]
        [InlineData("Speed_Setpoint", "0?quantity=1", "xsd:short", "integer", null)]
        [InlineData("Actual_Speed", "2?quantity=2", "xsd:float", "number", false)]
        [InlineData("Product_Count", "4?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Energy_Total", "8?quantity=4", "xsd:double", "number", false)]
        [InlineData("Status", "30?quantity=1", "xsd:unsignedShort", "integer", null)]
        public void Machine_Expert_counts_MD_in_double_words_and_ML_in_long_words(
            string name, string href, string modbusType, string wotType, bool? mostSignificantWord)
        {
            AssertProperty(Properties(s_machineExpert), name, href, modbusType, "HoldingRegister", wotType, mostSignificantWord);
        }

        [Theory]
        [InlineData("PUMP_RUNNING", "0?quantity=1", "xsd:boolean", "Coil", "boolean", null)]
        [InlineData("PUMP_START", "1?quantity=1", "xsd:boolean", "Coil", "boolean", null)]
        [InlineData("TANK_LEVEL", "0?quantity=1", "xsd:short", "HoldingRegister", "integer", null)]
        [InlineData("LEVEL_SETPOINT", "1?quantity=1", "xsd:short", "HoldingRegister", "integer", null)]
        [InlineData("BOTTLE_COUNT", "10?quantity=2", "xsd:integer", "HoldingRegister", "integer", false)]
        [InlineData("FLOW_RATE", "20?quantity=2", "xsd:float", "HoldingRegister", "number", false)]
        public void Machine_Expert_Basic_memory_objects_take_their_type_from_their_area(
            string name, string href, string modbusType, string entity, string wotType, bool? mostSignificantWord)
        {
            AssertProperty(Properties(s_machineExpertBasic), name, href, modbusType, entity, wotType, mostSignificantWord);
        }

        [Theory]
        [InlineData("Amplitude", "0?quantity=1", "xsd:short", "integer", null)]
        [InlineData("Sine_Period_ms", "1?quantity=1", "xsd:unsignedShort", "integer", null)]
        [InlineData("Control_Word", "2?quantity=1", "xsd:unsignedShort", "integer", null)]
        [InlineData("Offset_DINT", "4?quantity=2", "xsd:integer", "integer", false)]
        [InlineData("Gain_REAL", "6?quantity=2", "xsd:float", "number", false)]
        [InlineData("Setpoint_LREAL", "8?quantity=4", "xsd:double", "number", false)]
        [InlineData("Clock_Set_DT", "12?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Sine_INT", "1000?quantity=1", "xsd:short", "integer", null)]
        [InlineData("Random_DWORD", "1040?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Uptime_TIME", "1046?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Cycle_Count", "1048?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Clock_DATE", "1184?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Clock_TOD", "1188?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Clock_DT", "1192?quantity=2", "xsd:unsignedInt", "integer", false)]
        [InlineData("Sine_LREAL", "1056?quantity=4", "xsd:double", "number", false)]
        [InlineData("Saw_LINT", "1060?quantity=4", "xsd:long", "integer", false)]
        [InlineData("Counter_ULINT", "1064?quantity=4", "xsd:unsignedLong", "integer", false)]
        [InlineData("Pattern_LWORD", "1068?quantity=4", "xsd:unsignedLong", "integer", false)]
        [InlineData("Uptime_LTIME", "1072?quantity=4", "xsd:unsignedLong", "integer", false)]
        [InlineData("Echo_LREAL", "1076?quantity=4", "xsd:double", "number", false)]
        public void The_M251_driver_test_maps_every_type_onto_holding_registers(
            string name, string href, string modbusType, string wotType, bool? mostSignificantWord)
        {
            AssertProperty(Properties(s_m251DriverTest), name, href, modbusType, "HoldingRegister", wotType, mostSignificantWord);
        }

        [Theory]
        [InlineData("Schneider_ControlExpert_Sample.xsy", "Zone_Temp", "300?quantity=8", "xsd:float", "HoldingRegister", "number", 4, false)]
        [InlineData("Schneider_ControlExpert_Sample.xsy", "Alarm_Bits", "100?quantity=3", "xsd:boolean", "Coil", "boolean", 3, null)]
        [InlineData("Schneider_MachineExpert_Sample.xml", "Recipe", "20?quantity=3", "xsd:short", "HoldingRegister", "integer", 3, null)]
        [InlineData("Schneider_MachineExpert_Sample.xml", "Matrix", "70?quantity=4", "xsd:short", "HoldingRegister", "integer", 4, null)]
        [InlineData("M251_EdgeTranslator.xml", "Text_Chars", "1010?quantity=8", "xsd:short", "HoldingRegister", "integer", 8, null)]
        [InlineData("M251_EdgeTranslator.xml", "Wave_INT", "1020?quantity=8", "xsd:short", "HoldingRegister", "integer", 8, null)]
        [InlineData("M251_EdgeTranslator.xml", "Wave_REAL", "1028?quantity=8", "xsd:float", "HoldingRegister", "number", 4, false)]
        [InlineData("M251_EdgeTranslator.xml", "Matrix_INT", "1172?quantity=12", "xsd:short", "HoldingRegister", "integer", 12, null)]
        public void Arrays_become_one_property_that_reads_all_elements_at_once(
            string sample, string name, string href, string modbusType, string entity, string itemType, int count, bool? mostSignificantWord)
        {
            JObject property = Assert.IsType<JObject>(Properties(Path.Combine(AppContext.BaseDirectory, "TestData", sample))[name]);
            JObject form = (JObject)Assert.Single((JArray)property["forms"]);

            Assert.Equal("array", (string)property["type"]);
            Assert.Equal(itemType, (string)property["items"]["type"]);
            Assert.Equal(count, (int)property["minItems"]);
            Assert.Equal(count, (int)property["maxItems"]);
            Assert.Equal(href, (string)form["href"]);
            Assert.Equal(modbusType, (string)form["modv:type"]);
            Assert.Equal(entity, (string)form["modv:entity"]);
            Assert.Equal(count, (int)form["modv:elementCount"]);
            Assert.Equal(mostSignificantWord, (bool?)form["modv:mostSignificantWord"]);
        }

        [Fact]
        public void Array_descriptions_name_bounds_that_do_not_start_at_zero_and_flattened_dimensions()
        {
            Assert.Equal("Zone temperature, in degrees Celsius (ARRAY[1..4])", (string)Properties(s_controlExpert)["Zone_Temp"]["description"]);
            Assert.Equal("ARRAY[0..1,0..1], flattened row by row", (string)Properties(s_machineExpert)["Matrix"]["description"]);
            Assert.EndsWith("(ARRAY[0..2,0..3], flattened row by row)", (string)Properties(s_m251DriverTest)["Matrix_INT"]["description"], StringComparison.Ordinal);
            Assert.Null(Properties(s_m251DriverTest)["Wave_INT"]["items"]["description"]);
        }

        [Fact]
        public void A_Control_Expert_DDT_becomes_a_structure_property()
        {
            JObject conveyor = Assert.IsType<JObject>(Properties(s_controlExpert)["Conveyor"]);
            JObject form = (JObject)Assert.Single((JArray)conveyor["forms"]);
            JObject definition = (JObject)form["modv:structureDefinition"];

            Assert.Equal("object", (string)conveyor["type"]);
            Assert.Equal("500?quantity=2", (string)form["href"]);
            Assert.Null(form["modv:type"]);
            Assert.Null(form["modv:elementCount"]);
            Assert.Equal("HoldingRegister", (string)form["modv:entity"]);
            Assert.True((bool)form["modv:mostSignificantByte"]);
            Assert.False((bool)form["modv:mostSignificantWord"]);
            Assert.Equal("T_CONVEYOR", (string)definition["modv:typeName"]);
            Assert.Equal(4, (int)definition["modv:byteSize"]);
            AssertField(definition, "Speed", "xsd:short", 0);
            AssertField(definition, "Running", "xsd:boolean", 2);
            Assert.Equal("Conveyor speed, in mm/s", (string)Field(definition, "Speed")["description"]);
        }

        [Fact]
        public void A_Machine_Expert_structure_becomes_a_structure_property()
        {
            JObject form = (JObject)Assert.Single((JArray)Properties(s_machineExpert)["Axis"]["forms"]);
            JObject definition = (JObject)form["modv:structureDefinition"];

            Assert.Equal("50?quantity=2", (string)form["href"]);
            Assert.Equal("ST_Axis", (string)definition["modv:typeName"]);
            Assert.Equal(4, (int)definition["modv:byteSize"]);
            AssertField(definition, "Position", "xsd:float", 0);
        }

        [Fact]
        public void The_M251_structures_are_laid_out_as_CODESYS_aligns_them()
        {
            JObject properties = Properties(s_m251DriverTest);
            JObject axisForm = (JObject)Assert.Single((JArray)properties["Axis_Command"]["forms"]);
            JObject axis = (JObject)axisForm["modv:structureDefinition"];

            Assert.Equal("16?quantity=16", (string)axisForm["href"]);
            Assert.Equal("ST_Axis", (string)axis["modv:typeName"]);
            Assert.Equal(32, (int)axis["modv:byteSize"]);
            AssertField(axis, "Position", "xsd:float", 0);
            AssertField(axis, "Velocity", "xsd:float", 4);
            AssertField(axis, "Torque", "xsd:short", 8);
            AssertField(axis, "Enabled", "xsd:boolean", 10);
            AssertField(axis, "State", "xsd:short", 12);
            AssertField(axis, "Moves", "xsd:unsignedInt", 16);
            AssertField(axis, "Name", "xsd:string", 20);
            Assert.Equal(12, (int)Field(axis, "Name")["modv:length"]);

            JObject cellForm = (JObject)Assert.Single((JArray)properties["Cell"]["forms"]);
            JObject cell = (JObject)cellForm["modv:structureDefinition"];
            Assert.Equal("1096?quantity=28", (string)cellForm["href"]);
            Assert.Equal(56, (int)cell["modv:byteSize"]);
            AssertField(cell, "Alarm", "xsd:boolean", 0);
            AssertField(cell, "Energy_kWh", "xsd:double", 8);
            AssertField(cell, "Temperatures", "xsd:short", 48);
            Assert.Equal(4, (int)Field(cell, "Temperatures")["modv:elementCount"]);
            JObject nested = Field(cell, "Axis");
            Assert.Equal(16, (int)nested["modv:byteOffset"]);
            Assert.Null(nested["modv:type"]);
            Assert.True(JToken.DeepEquals(axis, nested["modv:structureDefinition"]));

            JObject axes = Assert.IsType<JObject>(properties["Axes"]);
            JObject axesForm = (JObject)Assert.Single((JArray)axes["forms"]);
            Assert.Equal("array", (string)axes["type"]);
            Assert.Equal("object", (string)axes["items"]["type"]);
            Assert.Equal(3, (int)axes["minItems"]);
            Assert.Equal("1124?quantity=48", (string)axesForm["href"]);
            Assert.Equal(3, (int)axesForm["modv:elementCount"]);
            Assert.True(JToken.DeepEquals(axis, axesForm["modv:structureDefinition"]));
        }

        [Fact]
        public void PLCopen_data_types_are_laid_out_with_aliases_strings_and_nesting_and_problems_are_reported()
        {
            string file = Path.Combine(Directory.CreateTempSubdirectory("schneider").FullName, "Types.xml");
            try
            {
                File.WriteAllText(file, PlcOpenProject(
                    DataType("E_Mode", "<enum><values><value name=\"Off\" value=\"0\" /></values><baseType><DINT /></baseType></enum>")
                    + DataType("T_Level", "<REAL />")
                    + Struct("ST_Inner", Member("Flag", "<BOOL />") + Member("Big", "<LREAL />"))
                    + Struct("ST_Outer", Member("Text", "<string length=\"4\" />") + Member("Mode", "<derived name=\"E_Mode\" />")
                        + Member("Level", "<derived name=\"T_Level\" />") + Member("Inner", "<derived name=\"ST_Inner\" />")
                        + Member("Small", "<SINT />"))
                    + Struct("ST_Loop", Member("Next", "<derived name=\"ST_Loop\" />"))
                    + Struct("ST_Wide", Member("Text", "<wstring length=\"8\" />"))
                    + Struct("ST_Large", Member("Values", "<array><dimension lower=\"0\" upper=\"124\" /><baseType><INT /></baseType></array>")),
                    Variable("Outer", "%MW100", "<derived name=\"ST_Outer\" />")
                    + Variable("Mode", "%MW200", "<derived name=\"E_Mode\" />")
                    + Variable("Loop", "%MW300", "<derived name=\"ST_Loop\" />")
                    + Variable("Wide", "%MW400", "<derived name=\"ST_Wide\" />")
                    + Variable("Large", "%MW500", "<derived name=\"ST_Large\" />")
                    + Variable("Pair", "%MW1000", "<array><dimension lower=\"0\" upper=\"1\" /><baseType><derived name=\"ST_Large\" /></baseType></array>")
                    + Variable("Inners", "%MW2000", "<array><dimension lower=\"1\" upper=\"2\" /><baseType><derived name=\"ST_Inner\" /></baseType></array>")));

                SchneiderImporter.Result result = Import(file);
                JObject properties = (JObject)JObject.Parse(SchneiderImporter.Serialize(result))["properties"];
                JObject outer = (JObject)((JObject)Assert.Single((JArray)properties["Outer"]["forms"]))["modv:structureDefinition"];

                // STRING(4) takes 5 bytes, the enumeration its DINT base type, and the LREAL of ST_Inner aligns it to 8 bytes.
                AssertField(outer, "Text", "xsd:string", 0);
                Assert.Equal(5, (int)Field(outer, "Text")["modv:length"]);
                AssertField(outer, "Mode", "xsd:integer", 8);
                AssertField(outer, "Level", "xsd:float", 12);
                Assert.Equal(16, (int)Field(outer, "Inner")["modv:byteOffset"]);
                Assert.Equal(16, (int)Field(outer, "Inner")["modv:structureDefinition"]["modv:byteSize"]);
                AssertField(outer, "Small", "xsd:byte", 32);
                Assert.Equal(40, (int)outer["modv:byteSize"]);
                Assert.Equal("100?quantity=20", (string)((JObject)Assert.Single((JArray)properties["Outer"]["forms"]))["href"]);

                Assert.Equal("xsd:integer", (string)((JObject)Assert.Single((JArray)properties["Mode"]["forms"]))["modv:type"]);
                JObject inners = (JObject)Assert.Single((JArray)properties["Inners"]["forms"]);
                Assert.Equal("2000?quantity=16", (string)inners["href"]);
                Assert.Equal(2, (int)inners["modv:elementCount"]);

                Assert.Equal(4, result.Skipped.Count);
                Assert.Contains(result.Skipped, s => s.StartsWith("Loop: ", StringComparison.Ordinal) && s.Contains("ST_Loop contains itself", StringComparison.Ordinal));
                Assert.Contains(result.Skipped, s => s.StartsWith("Wide: ST_Wide.Text: WSTRING member", StringComparison.Ordinal));
                Assert.Contains(result.Skipped, s => s.StartsWith("Large: ST_Large spans 125 registers", StringComparison.Ordinal));
                Assert.Contains(result.Skipped, s => s.StartsWith("Pair: ARRAY[0..1] OF ST_Large spans 250 registers", StringComparison.Ordinal));
                Assert.All(result.ThingModel.Properties.Keys, k => Assert.DoesNotContain(k, new[] { "Loop", "Wide", "Large", "Pair" }));

                ThingDescription td = Onboard(result);
                ModbusTCPProtocolDriver driver = new();
                foreach (KeyValuePair<string, Property> property in td.Properties)
                {
                    Assert.Null(ModbusStructureCodec.Validate(driver.CreateTag(td, Assert.Single(property.Value.Forms), td.Name, 255, property.Key, null, null)));
                }
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(file), true);
            }
        }

        [Fact]
        public void Control_Expert_DDTs_store_strings_in_their_length_and_align_to_at_most_4_bytes()
        {
            string file = Path.Combine(Directory.CreateTempSubdirectory("schneider").FullName, "Types.xsy");
            try
            {
                File.WriteAllText(file, """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <VariablesExchangeFile>
                      <DDTSource DDTName="T_RECORD">
                        <structure>
                          <variables name="Label" typeName="string[6]"></variables>
                          <variables name="Count" typeName="INT"></variables>
                          <variables name="Total" typeName="LREAL"></variables>
                          <variables name="Flag" typeName="BOOL"></variables>
                        </structure>
                      </DDTSource>
                      <DDTSource DDTName="T_BITS">
                        <structure>
                          <variables name="Bit" typeName="EBOOL"></variables>
                        </structure>
                      </DDTSource>
                      <dataBlock>
                        <variables name="Record" typeName="T_RECORD" topologicalAddress="%MW10"></variables>
                        <variables name="Bits" typeName="T_BITS" topologicalAddress="%MW40"></variables>
                        <variables name="Records" typeName="ARRAY[0..1] OF T_RECORD" topologicalAddress="%M50"></variables>
                      </dataBlock>
                    </VariablesExchangeFile>
                    """);

                SchneiderImporter.Result result = Import(file);
                JObject form = (JObject)Assert.Single((JArray)Properties(file)["Record"]["forms"]);
                JObject record = (JObject)form["modv:structureDefinition"];

                AssertField(record, "Label", "xsd:string", 0);
                Assert.Equal(6, (int)Field(record, "Label")["modv:length"]);
                AssertField(record, "Count", "xsd:short", 6);
                AssertField(record, "Total", "xsd:double", 8);
                AssertField(record, "Flag", "xsd:boolean", 16);
                Assert.Equal(20, (int)record["modv:byteSize"]);
                Assert.Equal("10?quantity=10", (string)form["href"]);

                Assert.Equal(2, result.Skipped.Count);
                Assert.Contains(result.Skipped, s => s.StartsWith("Bits: T_BITS.Bit: ", StringComparison.Ordinal));
                Assert.Contains("Records: ARRAY[0..1] OF T_RECORD located on the bit %M50; locate it on %MW", result.Skipped);
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(file), true);
            }
        }

        private static JObject Field(JObject definition, string name)
        {
            return Assert.Single(((JArray)definition["modv:fields"]).Cast<JObject>(), f => (string)f["modv:name"] == name);
        }

        private static void AssertField(JObject definition, string name, string type, int byteOffset)
        {
            JObject field = Field(definition, name);
            Assert.Equal(type, (string)field["modv:type"]);
            Assert.Equal(byteOffset, (int)field["modv:byteOffset"]);
        }

        private static string PlcOpenProject(string dataTypes, string variables)
        {
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?><project xmlns=\"http://www.plcopen.org/xml/tc6_0200\"><types><dataTypes>"
                + dataTypes
                + "</dataTypes><pous /></types><instances><configurations><configuration name=\"TM251MESE\"><resource name=\"Application\"><globalVars name=\"GVL\">"
                + variables
                + "</globalVars></resource></configuration></configurations></instances></project>";
        }

        private static string DataType(string name, string baseType)
        {
            return "<dataType name=\"" + name + "\"><baseType>" + baseType + "</baseType></dataType>";
        }

        private static string Struct(string name, string members)
        {
            return DataType(name, "<struct>" + members + "</struct>");
        }

        private static string Member(string name, string type)
        {
            return "<variable name=\"" + name + "\"><type>" + type + "</type></variable>";
        }

        private static string Variable(string name, string address, string type)
        {
            return "<variable name=\"" + name + "\" address=\"" + address + "\"><type>" + type + "</type></variable>";
        }

        [Fact]
        public void The_M251_driver_test_imports_every_located_variable_without_overlap()
        {
            SchneiderImporter.Result result = Import(s_m251DriverTest);
            List<(int Start, int End, string Name)> ranges = new();
            foreach (KeyValuePair<string, Property> property in result.ThingModel.Properties)
            {
                string href = (string)((JObject)Assert.Single(property.Value.Forms))["href"];
                string[] parts = href.Split("?quantity=");
                int start = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
                ranges.Add((start, start + int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) - 1, property.Key));
            }

            Assert.Empty(result.Skipped);
            Assert.Equal(32, result.Unlocated);
            ranges.Sort();
            for (int i = 1; i < ranges.Count; i++)
            {
                Assert.True(ranges[i].Start > ranges[i - 1].End, ranges[i - 1].Name + " overlaps " + ranges[i].Name);
            }

            JObject properties = Properties(s_m251DriverTest);
            Assert.StartsWith("Date of the simulated clock", (string)properties["Clock_DATE"]["description"], StringComparison.Ordinal);
            Assert.EndsWith("(DATE, in seconds since 1970-01-01)", (string)properties["Clock_DATE"]["description"], StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("DATE", "seconds since 1970-01-01")]
        [InlineData("DT", "seconds since 1970-01-01 00:00:00")]
        [InlineData("DATE_AND_TIME", "seconds since 1970-01-01 00:00:00")]
        [InlineData("TOD", "milliseconds since midnight")]
        [InlineData("TIME_OF_DAY", "milliseconds since midnight")]
        public void Machine_Expert_dates_and_times_are_32_bit_counts_and_Control_Expert_ones_BCD(string dataType, string note)
        {
            SchneiderImporter.VariableType machineExpert = SchneiderImporter.ParseDataType(dataType, SchneiderTool.MachineExpert);
            SchneiderImporter.VariableType controlExpert = SchneiderImporter.ParseDataType(dataType, SchneiderTool.ControlExpert);

            Assert.Equal(TypeString.UnsignedInt, machineExpert.Type.ModbusType);
            Assert.Equal(2, machineExpert.Type.Registers);
            Assert.EndsWith(note, machineExpert.Type.Note, StringComparison.Ordinal);
            Assert.Null(controlExpert.Type);
            Assert.Contains("BCD-coded", controlExpert.Problem, StringComparison.Ordinal);
            Assert.Null(SchneiderImporter.ParseDataType(dataType, SchneiderTool.MachineExpertBasic).Type);
        }

        [Fact]
        public void A_Machine_Expert_Basic_project_imports_its_symbolized_memory_objects_only()
        {
            SchneiderImporter.Result result = Import(s_machineExpertBasic);
            JObject tm = JObject.Parse(SchneiderImporter.Serialize(result));
            JObject properties = (JObject)tm["properties"];

            Assert.Equal(SchneiderTool.MachineExpertBasic, result.Tool);
            Assert.Equal("Modicon TM221CE16R", (string)tm["description"]);
            Assert.Equal(1, ModbusTCPProtocolDriver.ParseBase(Onboard(result).Base).Item3);

            // %M2 and %MW5 have no symbol; system, constant and timer objects are not served over Modbus.
            Assert.Equal(2, result.Unnamed);
            Assert.Equal(0, result.Unlocated);
            Assert.Equal(
                new[] { "PUMP_RUNNING", "PUMP_START", "TANK_LEVEL", "LEVEL_SETPOINT", "BOTTLE_COUNT", "FLOW_RATE" },
                properties.Properties().Select(p => p.Name));

            Assert.Equal("Pump is running", (string)properties["PUMP_RUNNING"]["description"]);
            Assert.Null(properties["PUMP_START"]["description"]);
            Assert.Equal("Tank level in mm", (string)properties["TANK_LEVEL"]["description"]);
            Assert.Equal(-32768, (long)properties["TANK_LEVEL"]["minimum"]);
            Assert.Null(properties["LEVEL_SETPOINT"]["description"]);
        }

        [Theory]
        [InlineData("START_BUTTON", "I/O object %I0.0; the Modbus server serves memory, so copy it to %MW or %M")]
        [InlineData("PUMP_OUTPUT", "I/O object %Q0.0; the Modbus server serves memory, so copy it to %MW or %M")]
        [InlineData("LEVEL_SENSOR", "I/O object %IW0.0; the Modbus server serves memory, so copy it to %MW or %M")]
        public void Symbolized_Machine_Expert_Basic_IO_objects_are_reported_with_a_reason(string name, string reason)
        {
            SchneiderImporter.Result result = Import(s_machineExpertBasic);

            Assert.Equal(3, result.Skipped.Count);
            Assert.Contains(name + ": " + reason, result.Skipped);
        }

        private static void AssertProperty(JObject properties, string name, string href, string modbusType, string entity, string wotType, bool? mostSignificantWord)
        {
            JObject property = Assert.IsType<JObject>(properties[name]);
            JObject form = (JObject)Assert.Single((JArray)property["forms"]);

            Assert.Equal(wotType, (string)property["type"]);
            Assert.Equal(href, (string)form["href"]);
            Assert.Equal(modbusType, (string)form["modv:type"]);
            Assert.Equal(modbusType == "xsd:unsignedLong" ? Property.UInt64MapToType : null, (string)property["uav:mapToType"]);
            Assert.Equal(entity, (string)form["modv:entity"]);
            Assert.True((bool)form["modv:mostSignificantByte"]);
            Assert.Equal(mostSignificantWord, (bool?)form["modv:mostSignificantWord"]);
            Assert.Equal(new[] { "readproperty", "writeproperty", "observeproperty" }, ((JArray)form["op"]).Values<string>());
            Assert.DoesNotContain(property.Descendants().OfType<JProperty>(), p => p.Value.Type == JTokenType.Null);
        }

        [Fact]
        public void A_value_Schneider_stores_low_word_first_decodes_through_the_generated_form()
        {
            ThingDescription td = Onboard(Import(s_controlExpert));
            AssetTag tag = new ModbusTCPProtocolDriver().CreateTag(td, Assert.Single(td.Properties["Tank_Level"].Forms), td.Name, 1, "Tank_Level", null, null);

            // 12.5 is 0x41480000: %MW100 holds the low word 0x0000 and %MW101 the high word 0x4148.
            byte[] wire = ModbusValueCodec.RegistersToWireBytes(new ushort[] { 0x0000, 0x4148 });

            Assert.Equal(12.5f, Assert.IsType<float>(ModbusValueCodec.Decode(tag, wire)));
        }

        [Fact]
        public void Comments_become_descriptions_and_integers_carry_the_range_of_their_type()
        {
            JObject properties = Properties(s_controlExpert);

            Assert.Equal("Tank level, in percent", (string)properties["Tank_Level"]["description"]);
            Assert.Equal("TIME, in milliseconds", (string)properties["Cycle_Time"]["description"]);
            Assert.Equal(-32768, (long)properties["Setpoint"]["minimum"]);
            Assert.Equal(32767, (long)properties["Setpoint"]["maximum"]);
            Assert.Equal(uint.MaxValue, (long)properties["Total_Energy"]["maximum"]);
            Assert.Null(properties["Tank_Level"]["minimum"]);

            JObject machineExpert = Properties(s_machineExpert);
            Assert.Equal("Measured conveyor speed, in mm/s", (string)machineExpert["Actual_Speed"]["description"]);
            Assert.Null(machineExpert["Product_Count"]["description"]);
        }

        [Theory]
        [InlineData("Schneider_ControlExpert_Sample.xsy", 5, "Recipe_Name", "low byte")]
        [InlineData("Schneider_ControlExpert_Sample.xsy", 5, "Start_Button", "I/O object %I0.1.0")]
        [InlineData("Schneider_ControlExpert_Sample.xsy", 5, "Motor_Cmd", "I/O object %Q0.2.0")]
        [InlineData("Schneider_ControlExpert_Sample.xsy", 5, "Ready_Bit", "bit %MW201.3 of a word")]
        [InlineData("Schneider_ControlExpert_Sample.xsy", 5, "Production_Date", "BCD-coded date")]
        [InlineData("Schneider_MachineExpert_Sample.xml", 4, "Machine_Ready", "byte-addressed %MX40.0")]
        [InlineData("Schneider_MachineExpert_Sample.xml", 4, "Mode", "8-bit type")]
        [InlineData("Schneider_MachineExpert_Sample.xml", 4, "Start_PB", "I/O object %IX0.0")]
        [InlineData("Schneider_MachineExpert_Sample.xml", 4, "Operator", "low byte")]
        public void Variables_the_modbus_server_does_not_reach_are_reported_with_a_reason(string sample, int skipped, string name, string reason)
        {
            SchneiderImporter.Result result = Import(Path.Combine(AppContext.BaseDirectory, "TestData", sample));

            Assert.Equal(skipped, result.Skipped.Count);
            Assert.Contains(result.Skipped, s => s.StartsWith(name + ": ", StringComparison.Ordinal) && s.Contains(reason, StringComparison.Ordinal));
            Assert.False(result.ThingModel.Properties.ContainsKey(name));
        }

        [Fact]
        public void Unlocated_variables_and_structure_members_are_counted_but_not_imported()
        {
            SchneiderImporter.Result controlExpert = Import(s_controlExpert);
            SchneiderImporter.Result machineExpert = Import(s_machineExpert);

            Assert.Equal(2, controlExpert.Unlocated);
            Assert.False(controlExpert.ThingModel.Properties.ContainsKey("Speed"));
            Assert.Equal(2, machineExpert.Unlocated);
            Assert.False(machineExpert.ThingModel.Properties.ContainsKey("Position"));
            Assert.False(machineExpert.ThingModel.Properties.ContainsKey("iStep"));
        }

        [Fact]
        public void An_XEF_and_a_ZEF_import_like_the_variables_export()
        {
            string directory = Directory.CreateTempSubdirectory("schneider").FullName;
            try
            {
                XDocument xsy = XDocument.Load(s_controlExpert);
                XDocument xef = new(new XElement("FEFExchangeFile", xsy.Root.Elements()));
                string xefFile = Path.Combine(directory, "Water_Treatment.xef");
                xef.Save(xefFile);

                string zefFile = Path.Combine(directory, "Water_Treatment.zef");
                using (ZipArchive zip = ZipFile.Open(zefFile, ZipArchiveMode.Create))
                {
                    zip.CreateEntryFromFile(xefFile, "Water_Treatment.xef");
                    zip.CreateEntry("DTMConfiguration/Topology.xml");
                }

                string expected = Properties(s_controlExpert).ToString();
                Assert.Equal(expected, Properties(xefFile).ToString());
                Assert.Equal(expected, Properties(zefFile).ToString());
                Assert.Equal(SchneiderTool.ControlExpert, Import(zefFile).Tool);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void Files_that_are_not_Schneider_exports_are_not_imported()
        {
            string directory = Directory.CreateTempSubdirectory("schneider").FullName;
            try
            {
                string otherXml = Path.Combine(directory, "Other.xml");
                File.WriteAllText(otherXml, "<UANodeSet xmlns=\"http://opcfoundation.org/UA/2011/03/UANodeSet.xsd\" />");
                string notXml = Path.Combine(directory, "Labels.xml");
                File.WriteAllText(notXml, "Label Name,Data Type\nA,INT");
                string notZip = Path.Combine(directory, "Broken.zef");
                File.WriteAllText(notZip, "not a zip");
                string otherDescriptor = Path.Combine(directory, "Other.smbp");
                File.WriteAllText(otherDescriptor, "<ProjectDescriptor><Name>Other</Name></ProjectDescriptor>");

                Assert.Null(SchneiderImporter.Import(otherXml));
                Assert.Null(SchneiderImporter.Import(notXml));
                Assert.Null(SchneiderImporter.Import(notZip));
                Assert.Null(SchneiderImporter.Import(otherDescriptor));
                Assert.Null(SchneiderImporter.Import(Path.Combine(AppContext.BaseDirectory, "TestData", "GX_Works3_Sample_Labels.csv")));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Theory]
        [InlineData("%MW100", SchneiderTool.ControlExpert, "HoldingRegister", 100)]
        [InlineData("%MD100", SchneiderTool.ControlExpert, "HoldingRegister", 100)]
        [InlineData("%MF100", SchneiderTool.ControlExpert, "HoldingRegister", 100)]
        [InlineData("%m7", SchneiderTool.ControlExpert, "Coil", 7)]
        [InlineData("%MW100", SchneiderTool.MachineExpert, "HoldingRegister", 100)]
        [InlineData("%MD100", SchneiderTool.MachineExpert, "HoldingRegister", 200)]
        [InlineData("%ML100", SchneiderTool.MachineExpert, "HoldingRegister", 400)]
        [InlineData("%MW100", SchneiderTool.MachineExpertBasic, "HoldingRegister", 100)]
        [InlineData("%MD100", SchneiderTool.MachineExpertBasic, "HoldingRegister", 100)]
        [InlineData("%MF101", SchneiderTool.MachineExpertBasic, "HoldingRegister", 101)]
        [InlineData("%M7", SchneiderTool.MachineExpertBasic, "Coil", 7)]
        public void Addresses_map_onto_modbus_as_each_tool_overlaps_its_memory(string address, SchneiderTool tool, string entity, int offset)
        {
            Assert.Null(SchneiderImporter.ParseAddress(address, tool, out SchneiderImporter.ModbusLocation location));
            Assert.Equal(entity, location.Entity);
            Assert.Equal(offset, location.Offset);
        }

        [Theory]
        [InlineData("%M7", SchneiderTool.MachineExpert)]
        [InlineData("%ML1", SchneiderTool.ControlExpert)]
        [InlineData("%MF1", SchneiderTool.MachineExpert)]
        [InlineData("%KW3", SchneiderTool.ControlExpert)]
        [InlineData("%SW50", SchneiderTool.ControlExpert)]
        [InlineData("%MD40000", SchneiderTool.MachineExpert)]
        [InlineData("MW100", SchneiderTool.ControlExpert)]
        [InlineData("%ML1", SchneiderTool.MachineExpertBasic)]
        [InlineData("%KD4", SchneiderTool.MachineExpertBasic)]
        [InlineData("%MW3:X2", SchneiderTool.MachineExpertBasic)]
        [InlineData("%TM0", SchneiderTool.MachineExpertBasic)]
        public void Addresses_the_modbus_server_does_not_serve_are_rejected(string address, SchneiderTool tool)
        {
            Assert.NotNull(SchneiderImporter.ParseAddress(address, tool, out SchneiderImporter.ModbusLocation location));
            Assert.Null(location);
        }

        [Theory]
        [InlineData("ARRAY[1..256] OF INT", 1, 256)]
        [InlineData("ARRAY [ -2 .. 2 ] OF REAL", -2, 5)]
        [InlineData("ARRAY[0..2, 1..4] OF INT", 0, 12)]
        [InlineData("ARRAY[0..65535] OF BOOL", 0, 65536)]
        public void Array_bounds_are_read_over_all_dimensions(string dataType, int lowerBound, int count)
        {
            SchneiderImporter.VariableType type = SchneiderImporter.ParseDataType(dataType);

            Assert.NotNull(type.Type);
            Assert.Equal(lowerBound, type.LowerBound);
            Assert.Equal(count, type.ElementCount);
        }

        [Fact]
        public void Arrays_beyond_the_Modbus_addresses_and_arrays_of_unsupported_types_are_rejected()
        {
            Assert.Contains("more elements than the 65536 Modbus addresses", SchneiderImporter.ParseDataType("ARRAY[0..65536] OF INT").Problem, StringComparison.Ordinal);
            Assert.Contains("array of arrays", SchneiderImporter.ParseDataType("ARRAY[0..1] OF ARRAY[0..1] OF INT").Problem, StringComparison.Ordinal);
            Assert.Null(SchneiderImporter.ParseDataType("ARRAY[0..9] OF STRING").Type);
            Assert.Null(SchneiderImporter.ParseDataType("ARRAY[0..9] OF T_MOTOR").ElementCount);
        }

        [Fact]
        public void Arrays_too_large_for_one_request_are_expanded_up_to_256_elements()
        {
            string file = Path.Combine(Directory.CreateTempSubdirectory("schneider").FullName, "Arrays.xml");
            try
            {
                File.WriteAllText(file, PlcOpenProject(
                    string.Empty,
                    Variable("Medium", "%MW0", "<array><dimension lower=\"0\" upper=\"199\" /><baseType><INT /></baseType></array>")
                    + Variable("Huge", "%MW1000", "<array><dimension lower=\"0\" upper=\"299\" /><baseType><INT /></baseType></array>")
                    + Variable("Fits", "%MW2000", "<array><dimension lower=\"0\" upper=\"122\" /><baseType><INT /></baseType></array>")));

                SchneiderImporter.Result result = Import(file);
                Dictionary<string, Property> properties = result.ThingModel.Properties;

                Assert.Equal(201, properties.Count);
                Assert.True(properties.ContainsKey("Medium_0"));
                Assert.True(properties.ContainsKey("Medium_199"));
                Assert.Equal("199?quantity=1", (string)((JObject)Assert.Single(properties["Medium_199"].Forms))["href"]);
                Assert.Equal(TypeEnum.Array, properties["Fits"].Type);
                Assert.Contains(result.Skipped, s => s.StartsWith("Huge: array of 300 elements", StringComparison.Ordinal) && s.Contains("arrays of up to 256 elements", StringComparison.Ordinal));
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(file), true);
            }
        }
    }
}
