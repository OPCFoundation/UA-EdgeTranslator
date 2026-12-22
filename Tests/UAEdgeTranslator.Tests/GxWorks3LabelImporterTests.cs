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
    using System.Linq;
    using System.Text;
    using Xunit;

    /// <summary>
    /// The UA-WoTGenerator GX Works3 label import produces Thing Models that follow the W3C WoT
    /// MC protocol binding, checked on a global label export written as GX Works3 writes it.
    /// </summary>
    public sealed class GxWorks3LabelImporterTests
    {
        private static readonly string s_sample = Path.Combine(AppContext.BaseDirectory, "TestData", "GX_Works3_Sample_Labels.csv");

        private static GxWorks3LabelImporter.Result ImportSample()
        {
            return Assert.IsType<GxWorks3LabelImporter.Result>(GxWorks3LabelImporter.Import(s_sample));
        }

        /// <summary>The Thing Description an operator creates from the generated Thing Model on onboarding.</summary>
        public static ThingDescription Onboard(GxWorks3LabelImporter.Result result)
        {
            string json = GxWorks3LabelImporter.Serialize(result)
                .Replace("{{address}}", "192.168.3.39")
                .Replace("{{port}}", "5007")
                .Replace("{{name}}", "Line1")
                .Replace("tm:ThingModel", "Thing");
            return JsonConvert.DeserializeObject<ThingDescription>(json);
        }

        [Fact]
        public void The_sample_is_a_UTF16_tab_separated_export_like_GX_Works3_writes()
        {
            byte[] bytes = File.ReadAllBytes(s_sample);

            Assert.Equal(new byte[] { 0xFF, 0xFE }, bytes.Take(2).ToArray());
            Assert.Contains("\tLabel Name\t", Encoding.Unicode.GetString(bytes), StringComparison.Ordinal);
        }

        [Fact]
        public void The_thing_model_names_the_binding_the_series_and_a_template_base()
        {
            JObject tm = JObject.Parse(GxWorks3LabelImporter.Serialize(ImportSample()));

            Assert.Contains(tm["@context"], c => c is JObject o && (string)o[McForm.Prefix] == McForm.BindingNamespace);
            Assert.Equal("iQ-R", (string)tm[McSettings.SeriesTerm]);
            Assert.Equal("tm:ThingModel", (string)Assert.Single((JArray)tm["@type"]));

            ThingDescription td = Onboard(ImportSample());
            McEndpoint endpoint = MitsubishiProtocolDriver.ParseEndpoint(td.Base);
            Assert.Equal("192.168.3.39", endpoint.Host);
            Assert.Equal(5007, endpoint.Port);
            Assert.Equal(McSeries.IqR, McSettings.FromThingDescription(td).Series);
        }

        [Fact]
        public void Every_property_is_accepted_by_the_driver()
        {
            ThingDescription td = Onboard(ImportSample());
            MitsubishiProtocolDriver driver = new();
            McSettings settings = McSettings.FromThingDescription(td);

            Assert.Equal(11, td.Properties.Count);
            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                object form = Assert.Single(property.Value.Forms);
                Assert.Null(JObject.FromObject(form).ToObject<McForm>().Validate(settings));
                Assert.NotNull(driver.CreateTag(td, form, td.Name, 1, property.Key, null, null));
            }
        }

        [Theory]
        [InlineData("Temperature", "./D100:REAL", "number", null, false)]
        [InlineData("Setpoint", "./D200:INT", "integer", null, false)]
        [InlineData("StartButton", "./X10:BOOL", "boolean", null, true)]
        [InlineData("Lamp", "./Y20:BOOL", "boolean", null, false)]
        [InlineData("RecipeName", "./D300:STRING(20)", "string", null, false)]
        [InlineData("OperatorName", "./D400:WSTRING(16)", "string", null, false)]
        [InlineData("TemperatureHistory", "./D500:REAL", "number", 10, false)]
        [InlineData("Matrix", "./D600:INT", "integer", 12, false)]
        [InlineData("Alarms", "./M100:BOOL", "boolean", 16, false)]
        [InlineData("PartCounter", "./D700:DWORD", "integer", null, false)]
        [InlineData("CycleTime", "./D710:TIME", "integer", null, false)]
        public void Labels_assigned_to_devices_become_properties(string label, string href, string wotType, int? elementCount, bool readOnly)
        {
            JObject property = (JObject)JObject.Parse(GxWorks3LabelImporter.Serialize(ImportSample()))["properties"][label];
            JObject form = (JObject)Assert.Single((JArray)property["forms"]);

            Assert.Equal(href, (string)form["href"]);
            Assert.Equal("mcv:" + href.Substring(href.IndexOf(':') + 1).Split('(')[0], (string)form["mcv:type"]);
            Assert.Equal("application/octet-stream", (string)form["contentType"]);
            Assert.Equal(readOnly, (bool)property["readOnly"]);
            Assert.Equal(readOnly, !((JArray)form["op"]).Values<string>().Contains("writeproperty"));
            Assert.Equal(elementCount, (int?)form["mcv:elementCount"]);
            Assert.DoesNotContain(property.Descendants().OfType<JProperty>(), p => p.Value.Type == JTokenType.Null);

            if (elementCount.HasValue)
            {
                Assert.Equal("array", (string)property["type"]);
                Assert.Equal(wotType, (string)property["items"]["type"]);
                Assert.Equal(elementCount, (int)property["minItems"]);
                Assert.Equal(elementCount, (int)property["maxItems"]);
            }
            else
            {
                Assert.Equal(wotType, (string)property["type"]);
            }
        }

        [Fact]
        public void Integer_properties_carry_the_range_of_their_type_and_comments_become_descriptions()
        {
            JObject properties = (JObject)JObject.Parse(GxWorks3LabelImporter.Serialize(ImportSample()))["properties"];

            Assert.Equal(-32768, (long)properties["Setpoint"]["minimum"]);
            Assert.Equal(32767, (long)properties["Setpoint"]["maximum"]);
            Assert.Equal(-32768, (long)properties["Matrix"]["items"]["minimum"]);
            Assert.Equal(uint.MaxValue, (long)properties["PartCounter"]["maximum"]);
            Assert.Null(properties["Temperature"]["minimum"]);

            Assert.Equal("Oven temperature", (string)properties["Temperature"]["description"]);
            Assert.Equal("Setpoint, in 0.1 degrees", (string)properties["Setpoint"]["description"]);
            Assert.Null(properties["Lamp"]["description"]);
        }

        [Theory]
        [InlineData("Motor", "Structure Device Setting")]
        [InlineData("Scratch", "no device assigned")]
        [InlineData("ReadyBit", "bit of a word device")]
        [InlineData("Digits", "digit-specified")]
        [InlineData("Delay", "Timer has no MC protocol data type")]
        [InlineData("MaxSpeed", "constant")]
        [InlineData("Remote", "module access")]
        public void Labels_the_binding_cannot_address_are_reported(string label, string reason)
        {
            GxWorks3LabelImporter.Result result = ImportSample();

            Assert.False(result.ThingModel.Properties.ContainsKey(label));
            string skipped = Assert.Single(result.Skipped, s => s.StartsWith(label + ":", StringComparison.Ordinal));
            Assert.Contains(reason, skipped, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("Bit", McDataType.BOOL, null, null)]
        [InlineData("Word [Signed]", McDataType.INT, null, null)]
        [InlineData("Word  [Signed]", McDataType.INT, null, null)]
        [InlineData("Word [Unsigned]/Bit String [16-bit]", McDataType.WORD, null, null)]
        [InlineData("Double Word [Signed]", McDataType.DINT, null, null)]
        [InlineData("Double Word [Unsigned]/Bit String [32-bit]", McDataType.DWORD, null, null)]
        [InlineData("FLOAT [Single Precision]", McDataType.REAL, null, null)]
        [InlineData("FLOAT [Double Precision]", McDataType.LREAL, null, null)]
        [InlineData("Time", McDataType.TIME, null, null)]
        [InlineData("String", McDataType.STRING, 32, null)]
        [InlineData("String(20)", McDataType.STRING, 20, null)]
        [InlineData("String [Unicode](16)", McDataType.WSTRING, 16, null)]
        [InlineData("String(10)(0..4)", McDataType.STRING, 10, 5)]
        [InlineData("Word [Signed](0..9)", McDataType.INT, null, 10)]
        [InlineData("Word [Signed](1..3,0..3)", McDataType.INT, null, 12)]
        [InlineData("Bit(0..2,0..1,0..1)", McDataType.BOOL, null, 12)]
        [InlineData("INT", McDataType.INT, null, null)]
        [InlineData("UDINT", McDataType.UDINT, null, null)]
        [InlineData("STRING[20]", McDataType.STRING, 20, null)]
        [InlineData("WSTRING(8)", McDataType.WSTRING, 8, null)]
        [InlineData("ARRAY [0..9] OF REAL", McDataType.REAL, null, 10)]
        [InlineData("ARRAY[0..1,0..2] OF DINT", McDataType.DINT, null, 6)]
        public void Data_types_are_read_in_GX_Works3_and_IEC_notation(string text, McDataType type, int? length, int? elementCount)
        {
            GxWorks3LabelImporter.LabelType result = GxWorks3LabelImporter.ParseDataType(text);

            Assert.Null(result.Problem);
            Assert.Equal(type, result.Type);
            Assert.Equal(length, result.Length);
            Assert.Equal(elementCount, result.ElementCount);
        }

        [Theory]
        [InlineData("Timer", "no MC protocol data type")]
        [InlineData("Long Counter", "no MC protocol data type")]
        [InlineData("stMotor", "Structure Device Setting")]
        [InlineData("stMotor(0..3)", "Structure Device Setting")]
        [InlineData("Word [Signed](3..1)", "cannot be read")]
        [InlineData("Word [Signed](0..1,0..1,0..1,0..1)", "cannot be read")]
        [InlineData("String(0)", "cannot be read")]
        [InlineData("", "no data type")]
        public void Data_types_without_an_MC_protocol_type_are_explained(string text, string problem)
        {
            GxWorks3LabelImporter.LabelType result = GxWorks3LabelImporter.ParseDataType(text);

            Assert.Null(result.Type);
            Assert.Contains(problem, result.Problem, StringComparison.Ordinal);
        }

        [Fact]
        public void A_file_that_is_no_label_export_is_left_to_the_other_importers()
        {
            string rockwell = Path.Combine(AppContext.BaseDirectory, "TestData", "Rockwell_Sample_Tags.csv");

            Assert.Null(GxWorks3LabelImporter.Import(rockwell));
        }

        [Fact]
        public void Columns_are_found_by_their_header_in_comma_separated_exports_too()
        {
            string csv = Path.Combine(Path.GetTempPath(), "gxworks3-" + Guid.NewGuid().ToString("N") + ".csv");
            File.WriteAllText(
                csv,
                "Label Name,Data Type,Class,Assign (Device/Label),Initial Value,Constant,Comment\n"
                + "Speed,Word [Signed],VAR_GLOBAL,D10,0,,\"Speed, in rpm\"\n"
                + "Inputs,Bit(0..7),VAR_GLOBAL,X0,,,\n"
                + "Elapsed,Word [Signed],VAR_GLOBAL,STN10,,,\n"
                + "Step,Bit,VAR_GLOBAL,S20,,,\n"
                + "Recipe,Word [Signed],VAR_GLOBAL,ZR100,,,\n",
                new UTF8Encoding(true));
            try
            {
                GxWorks3LabelImporter.Result result = Assert.IsType<GxWorks3LabelImporter.Result>(GxWorks3LabelImporter.Import(csv, McSeries.IqF));
                JObject tm = JObject.Parse(GxWorks3LabelImporter.Serialize(result));

                Assert.Equal("Recipe: Controllers of the iQ-F series do not support the device ZR.", Assert.Single(result.Skipped));
                Assert.Null(tm["properties"]["Recipe"]);
                Assert.Equal("iQ-F", (string)tm[McSettings.SeriesTerm]);
                Assert.Equal("./D10:INT", (string)tm["properties"]["Speed"]["forms"][0]["href"]);
                Assert.Equal("Speed, in rpm", (string)tm["properties"]["Speed"]["description"]);
                Assert.Equal("./X0:BOOL", (string)tm["properties"]["Inputs"]["forms"][0]["href"]);
                Assert.True((bool)tm["properties"]["Inputs"]["readOnly"]);
                Assert.Equal("./STN10:INT", (string)tm["properties"]["Elapsed"]["forms"][0]["href"]);
                Assert.False((bool)tm["properties"]["Elapsed"]["readOnly"]);
                Assert.Equal("./S20:BOOL", (string)tm["properties"]["Step"]["forms"][0]["href"]);
                Assert.False((bool)tm["properties"]["Step"]["readOnly"]);
            }
            finally
            {
                File.Delete(csv);
            }
        }

        [Theory]
        [InlineData("X18", McSeries.IqF, "octal")]
        [InlineData("X18", McSeries.IqR, null)]
        [InlineData("d100", McSeries.IqR, null)]
        [InlineData("Q100", McSeries.IqR, "no supported device")]
        [InlineData("D100Z0", McSeries.IqR, "decimal")]
        [InlineData("STN10", McSeries.IqR, null)]
        [InlineData("STS10", McSeries.IqR, null)]
        [InlineData("STC10", McSeries.IqF, null)]
        [InlineData("S20", McSeries.IqF, null)]
        [InlineData("SB1F", McSeries.IqR, null)]
        [InlineData("SN10", McSeries.IqR, "named STN in this binding")]
        public void Device_assignments_are_read_in_the_notation_of_the_series(string assignment, McSeries series, string problem)
        {
            string result = GxWorks3LabelImporter.ParseAssignment(assignment, series, out McDevice device, out string text);

            if (problem == null)
            {
                Assert.Null(result);
                Assert.NotNull(device);
                Assert.StartsWith(device.Name, text, StringComparison.Ordinal);
                Assert.True(char.IsDigit(text[device.Name.Length]), "the device name is followed by its number");
                Assert.Equal(assignment.ToUpperInvariant(), text);
            }
            else
            {
                Assert.Contains(problem, result, StringComparison.Ordinal);
            }
        }
    }
}
