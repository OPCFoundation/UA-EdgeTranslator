namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.Suggestions;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Covers "Suggest projection" on the Projections page: the vocabulary, reading companion
    /// models offline, classifying a Thing, proposing projections, finding and loading the
    /// companion model that fits, the Copilot agent's tools and the fallback to the heuristic.
    /// </summary>
    public sealed class ProjectionSuggestionTests
    {
        private const string Pnem = "http://opcfoundation.org/UA/PNEM/";
        private const string Pumps = "http://opcfoundation.org/UA/Pumps/";
        private const string PackML = "http://opcfoundation.org/UA/PackML/";
        private const string Weihenstephan = "http://opcfoundation.org/UA/Weihenstephan/";

        private const string AcPe = "nsu=http://opcfoundation.org/UA/PNEM/;i=3005";
        private const string AcPp = "nsu=http://opcfoundation.org/UA/PNEM/;i=3006";
        private const string EnergyMeasurement = "nsu=http://opcfoundation.org/UA/PNEM/;i=1006";
        private const string PumpType = "nsu=http://opcfoundation.org/UA/Pumps/;i=1001";

        // A trimmed-down PNEM: the three-phase structures, an enumeration and an ObjectType
        // whose variables are referenced forward from the type and inverse from a child.
        private const string PnemNodeSet = """
            <?xml version="1.0" encoding="utf-8"?>
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris>
                <Uri>http://opcfoundation.org/UA/PNEM/</Uri>
                <Uri>http://opcfoundation.org/UA/DI/</Uri>
              </NamespaceUris>
              <Aliases>
                <Alias Alias="Float">i=10</Alias>
                <Alias Alias="HasComponent">i=47</Alias>
                <Alias Alias="HasProperty">i=46</Alias>
                <Alias Alias="HasSubtype">i=45</Alias>
              </Aliases>
              <UADataType NodeId="ns=1;i=3005" BrowseName="1:AcPeDataType">
                <DisplayName>AcPeDataType</DisplayName>
                <References><Reference ReferenceType="HasSubtype" IsForward="false">i=22</Reference></References>
                <Definition Name="1:AcPeDataType">
                  <Field Name="A" DataType="Float" />
                  <Field Name="B" DataType="Float" />
                  <Field Name="C" DataType="Float" />
                </Definition>
              </UADataType>
              <UADataType NodeId="ns=1;i=3006" BrowseName="1:AcPpDataType">
                <DisplayName>AcPpDataType</DisplayName>
                <Definition Name="1:AcPpDataType">
                  <Field Name="A_b" DataType="Float" />
                  <Field Name="B_c" DataType="Float" />
                  <Field Name="C_a" DataType="Float" />
                </Definition>
              </UADataType>
              <UADataType NodeId="ns=1;i=3009" BrowseName="1:AccuracyClassEnumeration">
                <DisplayName>AccuracyClassEnumeration</DisplayName>
                <Definition Name="1:AccuracyClassEnumeration">
                  <Field Name="ACCURACY_CLASS_0" Value="0" />
                  <Field Name="ACCURACY_CLASS_1" Value="1" />
                </Definition>
              </UADataType>
              <UAObjectType NodeId="ns=1;i=1006" BrowseName="1:EnergyMeasurementType">
                <DisplayName>EnergyMeasurementType</DisplayName>
                <References>
                  <Reference ReferenceType="HasSubtype" IsForward="false">i=58</Reference>
                  <Reference ReferenceType="HasComponent">ns=1;i=6001</Reference>
                </References>
              </UAObjectType>
              <UAVariable NodeId="ns=1;i=6001" BrowseName="1:&lt;MeasurementValue&gt;" DataType="Float">
                <DisplayName>&lt;MeasurementValue&gt;</DisplayName>
              </UAVariable>
              <UAVariable NodeId="ns=1;i=6002" BrowseName="1:AccuracyClass" DataType="i=3">
                <References><Reference ReferenceType="HasProperty" IsForward="false">ns=1;i=1006</Reference></References>
              </UAVariable>
            </UANodeSet>
            """;

        private const string PumpsNodeSet = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>http://opcfoundation.org/UA/Pumps/</Uri></NamespaceUris>
              <UAObjectType NodeId="ns=1;i=1001" BrowseName="1:PumpType">
                <DisplayName>PumpType</DisplayName>
                <References>
                  <Reference ReferenceType="i=47">ns=1;i=6010</Reference>
                  <Reference ReferenceType="i=47">ns=1;i=6011</Reference>
                </References>
              </UAObjectType>
              <UAVariable NodeId="ns=1;i=6010" BrowseName="1:Speed" DataType="i=11"><DisplayName>Speed</DisplayName></UAVariable>
              <UAVariable NodeId="ns=1;i=6011" BrowseName="1:FlowRate" DataType="i=11"><DisplayName>FlowRate</DisplayName></UAVariable>
            </UANodeSet>
            """;

        private const string PumpThing = """
            {
              "@context": [ "https://www.w3.org/2022/wot/td/v1.1" ],
              "name": "pump-1",
              "title": "Circulation pump",
              "base": "modbus+tcp://10.0.0.5:502/1",
              "properties": {
                "Speed": { "type": "number", "forms": [ { "href": "1" } ] },
                "FlowRate": { "type": "number", "unit": "m3/h", "forms": [ { "href": "3" } ] },
                "Running": { "type": "boolean", "forms": [ { "href": "5" } ] },
                "Tag": { "type": "string", "uav:mapToNodeId": "s=PumpTag", "uav:mapToType": "nsu=urn:x;i=1", "forms": [ { "href": "6" } ] }
              }
            }
            """;

        // Trimmed-down PackML and Weihenstephan models: PackML counts and products, the
        // Weihenstephan alarm with its "WS"-prefixed variables.
        private const string PackMLNodeSet = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>http://opcfoundation.org/UA/PackML/</Uri></NamespaceUris>
              <UADataType NodeId="ns=1;i=3001" BrowseName="1:PackMLCountDataType">
                <DisplayName>PackMLCountDataType</DisplayName>
                <Definition Name="1:PackMLCountDataType">
                  <Field Name="ID" DataType="i=6" />
                  <Field Name="Name" DataType="i=12" />
                  <Field Name="Count" DataType="i=6" />
                  <Field Name="AccCount" DataType="i=6" />
                </Definition>
              </UADataType>
              <UADataType NodeId="ns=1;i=3002" BrowseName="1:PackMLProductDataType">
                <DisplayName>PackMLProductDataType</DisplayName>
                <Definition Name="1:PackMLProductDataType">
                  <Field Name="ProductID" DataType="i=6" />
                </Definition>
              </UADataType>
            </UANodeSet>
            """;

        private const string WeihenstephanNodeSet = """
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>http://opcfoundation.org/UA/Weihenstephan/</Uri></NamespaceUris>
              <UAObjectType NodeId="ns=1;i=1002" BrowseName="1:WSAlarmType">
                <DisplayName>WSAlarmType</DisplayName>
                <References>
                  <Reference ReferenceType="i=46">ns=1;i=6016</Reference>
                  <Reference ReferenceType="i=46">ns=1;i=6017</Reference>
                </References>
              </UAObjectType>
              <UAVariable NodeId="ns=1;i=6016" BrowseName="1:WSAlarmCode" DataType="i=7"><DisplayName>WSAlarmCode</DisplayName></UAVariable>
              <UAVariable NodeId="ns=1;i=6017" BrowseName="1:WSAlarmMessage" DataType="i=21"><DisplayName>WSAlarmMessage</DisplayName></UAVariable>
            </UANodeSet>
            """;

        // A chocolate line like the Rockwell sample: machines named only in the tag prefixes.
        private const string ChocolateLineThing = """
            {
              "@context": [ "https://www.w3.org/2022/wot/td/v1.1" ],
              "name": "RockwellSample",
              "title": "Rockwell_Sample_Tags",
              "base": "eip://192.168.0.10/1,0/",
              "properties": {
                "Mixer.mBatchCounter": { "type": "integer", "forms": [ { "href": "1" } ] },
                "Mixer.Running": { "type": "boolean", "forms": [ { "href": "2" } ] },
                "Oven.Recipe_ID": { "type": "integer", "forms": [ { "href": "3" } ] },
                "Oven.Zone": { "type": "integer", "forms": [ { "href": "4" } ] },
                "Packer.mGoodParts": { "type": "integer", "forms": [ { "href": "5" } ] },
                "Packer.mScrapParts": { "type": "integer", "forms": [ { "href": "6" } ] },
                "Packer.FAULT_Code": { "type": "integer", "forms": [ { "href": "7" } ] },
                "Wrapper.FAULT_Code": { "type": "integer", "forms": [ { "href": "8" } ] },
                "Wrapper.FilmRoll": { "type": "integer", "forms": [ { "href": "9" } ] },
                "Palletizer.Layer": { "type": "integer", "forms": [ { "href": "10" } ] },
                "Mixer.mEnergy": { "type": "number", "unit": "kWh", "forms": [ { "href": "11" } ] }
              }
            }
            """;

        private static IReadOnlyList<MappableType> PnemTypes => NodeSetTypeReader.Read(PnemNodeSet);

        private static IReadOnlyList<MappableType> PumpTypes => NodeSetTypeReader.Read(PumpsNodeSet);

        /// <summary>The PAC4200 sample with its hand-made projections removed.</summary>
        private static WotMappingDocument UnmappedPac4200()
        {
            WotMappingDocument document = WotMappingDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "pac4200.td.jsonld")));
            foreach (WotMappingProperty property in document.Properties)
            {
                property.ClearMapping();
            }

            return document;
        }

        private static PropertySuggestion For(IEnumerable<PropertySuggestion> suggestions, string property)
            => Assert.Single(suggestions, s => s.PropertyName == property);

        // ---------- Vocabulary ----------

        [Theory]
        [InlineData("VoltageL1-N", new[] { "voltage", "phase1" })]
        [InlineData("VoltageL3-L1", new[] { "voltage", "phase13" })]
        [InlineData("CurrentPhaseB", new[] { "current", "phase2" })]
        [InlineData("PowerFactorL2", new[] { "powerfactor", "phase2" })]
        [InlineData("tempValue", new[] { "temperature" })]
        [InlineData("Voltages", new[] { "voltage" })]
        [InlineData("Status", new[] { "status" })]
        [InlineData("Packer.mScrapParts", new[] { "packer", "defective", "count" })]
        [InlineData("FAULT_Code", new[] { "error", "code" })]
        [InlineData("PT-101", new[] { "pressure", "instrument" })]
        [InlineData("FIC101A", new[] { "flow", "instrument" })]
        [InlineData("LT_301.PV", new[] { "level", "instrument", "pv" })]
        [InlineData("AI01", new[] { "ai01" })]
        [InlineData("FT", new[] { "ft" })]
        public void Tokenize_folds_phases_synonyms_plurals_and_compounds(string text, string[] expected)
        {
            Assert.Equal(expected, ProjectionVocabulary.Tokenize(text));
        }

        [Theory]
        [InlineData("A", new[] { "phase1" })]
        [InlineData("c", new[] { "phase3" })]
        [InlineData("A_b", new[] { "phase12" })]
        [InlineData("C_a", new[] { "phase13" })]
        [InlineData("<MeasurementValue>", new[] { "measurement" })]
        [InlineData("FlowRate", new[] { "flow", "rate" })]
        [InlineData("WSAlarmCode", new[] { "alarm", "code" })]
        [InlineData("WS", new[] { "ws" })]
        public void TokenizeField_reads_phase_letters_phase_pairs_and_placeholders(string name, string[] expected)
        {
            Assert.Equal(expected, ProjectionVocabulary.TokenizeField(name));
        }

        [Fact]
        public void Tokenize_ignores_empty_text_and_lone_letters()
        {
            Assert.Empty(ProjectionVocabulary.Tokenize(null));
            Assert.Empty(ProjectionVocabulary.Tokenize("  "));
            Assert.Equal(["serial"], ProjectionVocabulary.Tokenize("x SN"));
        }

        [Theory]
        [InlineData("kWh", "energy")]
        [InlineData("V", "voltage")]
        [InlineData("unit:degC", "temperature")]
        [InlineData("rpm", "speed")]
        [InlineData("furlong", null)]
        [InlineData("", null)]
        public void UnitQuantity_names_what_a_unit_measures(string unit, string expected)
        {
            Assert.Equal(expected, ProjectionVocabulary.UnitQuantity(unit));
        }

        [Fact]
        public void ModelTokens_expand_well_known_acronyms_and_joined_words()
        {
            HashSet<string> pnem = ProjectionVocabulary.ModelTokens(Pnem);
            Assert.Contains("pnem", pnem);
            Assert.Contains("energy", pnem);
            Assert.DoesNotContain("opcfoundation", pnem);

            Assert.Contains("cnc", ProjectionVocabulary.ModelTokens("http://opcfoundation.org/UA/MachineTool/"));
            Assert.Contains("example", ProjectionVocabulary.ModelTokens("http://vendor.example/Thing/"));
            Assert.Empty(ProjectionVocabulary.ModelTokens(null));
        }

        [Theory]
        [InlineData("number", "Float", 1.0)]
        [InlineData("integer", "Double", 0.85)]
        [InlineData("boolean", "Float", 0.3)]
        [InlineData("string", "LocalizedText", 1.0)]
        [InlineData("object", "nsu=urn:x;i=1", 1.0)]
        [InlineData(null, "Float", 1.0)]
        [InlineData("number", "", 1.0)]
        public void TypeCompatibility_rates_how_well_a_wot_type_fits_an_opc_ua_type(string wotType, string dataType, double expected)
        {
            Assert.Equal(expected, ProjectionVocabulary.TypeCompatibility(wotType, dataType), 2);
        }

        // ---------- Reading companion models offline ----------

        [Fact]
        public void NodeSetTypeReader_reads_structures_and_object_type_variables_but_not_enumerations()
        {
            IReadOnlyList<MappableType> types = PnemTypes;

            Assert.Equal([EnergyMeasurement, AcPe, AcPp], types.Select(t => t.TypeNodeId).Order(StringComparer.Ordinal));

            MappableType acPe = Assert.Single(types, t => t.TypeNodeId == AcPe);
            Assert.Equal("AcPeDataType", acPe.DisplayName);
            Assert.Equal(Pnem, acPe.NamespaceUri);
            Assert.False(acPe.IsObjectType);
            Assert.Equal(["A:Float", "B:Float", "C:Float"], acPe.Fields.Select(f => f.Path + ":" + f.DataType));

            MappableType measurement = Assert.Single(types, t => t.TypeNodeId == EnergyMeasurement);
            Assert.True(measurement.IsObjectType);
            Assert.Equal(["<MeasurementValue>:Float", "AccuracyClass:Byte"], measurement.Fields.Select(f => f.Name + ":" + f.DataType));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not xml")]
        [InlineData("<Other />")]
        public void NodeSetTypeReader_returns_no_types_for_anything_but_a_nodeset(string xml)
        {
            Assert.Empty(NodeSetTypeReader.Read(xml));
        }

        // ---------- Classifying ----------

        [Fact]
        public void A_power_meter_is_classified_as_an_energy_meter()
        {
            DocumentProfile profile = DocumentProfile.From(UnmappedPac4200());

            Assert.Equal("energy meter", profile.Category?.Name);
            Assert.Equal("modbus", profile.Protocol);
            Assert.Contains("voltage", profile.Keywords);
        }

        [Fact]
        public void A_thing_without_telling_vocabulary_is_not_classified()
        {
            WotMappingDocument document = WotMappingDocument.Parse("""{ "title": "Box", "properties": { "x": { "type": "number" } } }""");

            Assert.Null(DocumentProfile.From(document).Category);
        }

        [Fact]
        public void Chemical_oil_and_gas_plants_are_classified_as_process_plants_and_rank_padim_first()
        {
            string[] models = [Pnem, Pumps, PackML, "http://opcfoundation.org/UA/Machinery/ProcessValues/", "http://opcfoundation.org/UA/PADIM/"];

            // Named only by ISA-5.1 instrument tags, next to a pump.
            DocumentProfile crudeUnit = DocumentProfile.From(WotMappingDocument.Parse("""
                { "title": "Crude unit", "properties": {
                  "FT-101": { "type": "number", "unit": "m3/h" }, "PT-102": { "type": "number" }, "TT-103": { "type": "number" },
                  "LT-104": { "type": "number" }, "FIC-105.SP": { "type": "number" }, "P-106.Running": { "type": "boolean" } } }
                """));
            Assert.Equal("chemical, oil or gas process plant", crudeUnit.Category?.Name);
            Assert.Equal("http://opcfoundation.org/UA/PADIM/", ProjectionSuggester.RankModels(crudeUnit, models)[0].NamespaceUri);

            DocumentProfile wellhead = DocumentProfile.From(WotMappingDocument.Parse("""
                { "title": "Gas wellhead 7", "properties": { "Pressure": {}, "Temperature": {}, "ChokePosition": {} } }
                """));
            Assert.Equal("chemical, oil or gas process plant", wellhead.Category?.Name);
            Assert.Equal("http://opcfoundation.org/UA/PADIM/", ProjectionSuggester.RankModels(wellhead, models)[0].NamespaceUri);
        }

        [Fact]
        public void A_food_line_whose_machines_meter_their_energy_is_classified_by_its_machines_and_ranks_weihenstephan_and_packml_first()
        {
            DocumentProfile profile = DocumentProfile.From(WotMappingDocument.Parse(ChocolateLineThing));

            Assert.Equal("food and beverage production", profile.Category?.Name);

            List<ModelCandidate> ranked = ProjectionSuggester.RankModels(profile,
                [Pnem, Pumps, "http://opcfoundation.org/UA/Machinery/", "http://opcfoundation.org/UA/Machinery/Energy/", PackML, Weihenstephan]);

            Assert.Equal([PackML, Weihenstephan], ranked.Take(2).Select(m => m.NamespaceUri).Order(StringComparer.Ordinal));

            DocumentProfile packaging = DocumentProfile.From(WotMappingDocument.Parse("""{ "title": "Line 4", "properties": { "Wrapper.Speed": {}, "Palletizer.Layers": {}, "Packer.Cases": {} } }"""));
            Assert.Equal("packaging machine", packaging.Category?.Name);
            Assert.Equal(PackML, ProjectionSuggester.RankModels(packaging, [Pnem, PackML])[0].NamespaceUri);
        }

        // ---------- Proposing ----------

        [Fact]
        public void The_pac4200_phase_quantities_are_projected_onto_the_pnem_structures_like_the_hand_made_sample()
        {
            WotMappingDocument document = UnmappedPac4200();

            List<PropertySuggestion> suggestions = ProjectionSuggester.Propose(document, [.. PumpTypes, .. PnemTypes]);

            foreach ((string property, string field, string nodeId) in new[]
            {
                ("VoltageL1-N", "A", "s=VoltageL-N"), ("VoltageL2-N", "B", "s=VoltageL-N"), ("VoltageL3-N", "C", "s=VoltageL-N"),
                ("CurrentL1", "A", "s=Current"), ("CurrentL2", "B", "s=Current"), ("CurrentL3", "C", "s=Current"),
                ("PowerFactorL1", "A", "s=PowerFactor"), ("PowerFactorL2", "B", "s=PowerFactor"), ("PowerFactorL3", "C", "s=PowerFactor"),
            })
            {
                PropertySuggestion suggestion = For(suggestions, property);
                Assert.Equal(AcPe, suggestion.TypeNodeId);
                Assert.Equal(field, suggestion.FieldPath);
                Assert.Equal(nodeId, suggestion.NodeId);
                Assert.Equal(Pnem, suggestion.NamespaceUri);
                Assert.InRange(suggestion.Score, ProjectionSuggester.DefaultThreshold, 1.0);
                Assert.Contains(property, suggestion.Reason, StringComparison.Ordinal);
            }

            Assert.Equal("A_b", For(suggestions, "VoltageL1-L2").FieldPath);
            Assert.Equal("B_c", For(suggestions, "VoltageL2-L3").FieldPath);
            Assert.Equal("C_a", For(suggestions, "VoltageL3-L1").FieldPath);
            Assert.Equal(AcPp, For(suggestions, "VoltageL2-L3").TypeNodeId);
            Assert.DoesNotContain(suggestions, s => s.PropertyName == "site");
            Assert.DoesNotContain(suggestions, s => s.TypeNodeId == PumpType);
        }

        [Fact]
        public void A_variable_of_the_same_name_is_a_certain_match_and_unrelated_or_mapped_properties_are_left_alone()
        {
            WotMappingDocument document = WotMappingDocument.Parse(PumpThing);

            List<PropertySuggestion> suggestions = ProjectionSuggester.Propose(document, [.. PnemTypes, .. PumpTypes]);

            PropertySuggestion speed = For(suggestions, "Speed");
            Assert.Equal(PumpType, speed.TypeNodeId);
            Assert.Equal("Speed", speed.FieldPath);
            Assert.Equal(1.0, speed.Score);
            Assert.Equal("FlowRate", For(suggestions, "FlowRate").FieldPath);

            // Speed and FlowRate are variables of one pump, so they share its NodeId.
            Assert.Equal("s=Pump", speed.NodeId);
            Assert.Equal("s=Pump", For(suggestions, "FlowRate").NodeId);

            Assert.DoesNotContain(suggestions, s => s.PropertyName is "Running" or "Tag");
        }

        [Fact]
        public void Fault_codes_counters_and_recipes_of_a_food_line_are_projected_onto_weihenstephan_and_packml()
        {
            WotMappingDocument document = WotMappingDocument.Parse(ChocolateLineThing);

            List<PropertySuggestion> suggestions = ProjectionSuggester.Propose(document,
                [.. NodeSetTypeReader.Read(PackMLNodeSet), .. NodeSetTypeReader.Read(WeihenstephanNodeSet)]);

            // A PLC's fault code is the alarm code of a Weihenstephan alarm, one per machine.
            PropertySuggestion packerFault = For(suggestions, "Packer.FAULT_Code");
            Assert.Equal("WSAlarmType", packerFault.TypeName);
            Assert.Equal("WSAlarmCode", packerFault.FieldPath);
            Assert.Equal("WSAlarmCode", For(suggestions, "Wrapper.FAULT_Code").FieldPath);

            Assert.Equal("Count", For(suggestions, "Packer.mGoodParts").FieldPath);
            Assert.Equal("Count", For(suggestions, "Packer.mScrapParts").FieldPath);
            Assert.Equal("Count", For(suggestions, "Mixer.mBatchCounter").FieldPath);
            Assert.Equal("ProductID", For(suggestions, "Oven.Recipe_ID").FieldPath);
            Assert.DoesNotContain(suggestions, s => s.PropertyName is "Oven.Zone" or "Palletizer.Layer" or "Wrapper.FilmRoll");
        }

        [Fact]
        public void Nothing_is_proposed_without_types()
        {
            Assert.Empty(ProjectionSuggester.Propose(UnmappedPac4200(), []));
            Assert.Empty(ProjectionSuggester.Propose(UnmappedPac4200(), null));
        }

        [Fact]
        public void An_edited_node_id_is_kept_and_a_taken_shared_node_id_gets_a_suffix()
        {
            WotMappingDocument document = UnmappedPac4200();
            document.Properties.Single(p => p.Name == "CurrentL3").SetNodeId("s=MyCurrent");
            document.Properties.Single(p => p.Name == "site").SetNodeId("s=VoltageL-N");

            List<PropertySuggestion> suggestions = ProjectionSuggester.Propose(document, PnemTypes);

            Assert.Null(For(suggestions, "CurrentL3").NodeId);
            Assert.Equal("s=Current", For(suggestions, "CurrentL1").NodeId);
            Assert.Equal("s=VoltageL-N_2", For(suggestions, "VoltageL1-N").NodeId);
        }

        [Fact]
        public void Repeated_fields_start_another_instance()
        {
            WotMappingDocument document = WotMappingDocument.Parse("""
                { "title": "Meter", "properties": {
                    "VoltageL1": { "type": "number" }, "VoltageL2": { "type": "number" },
                    "VoltagePhaseA": { "type": "number" } } }
                """);
            MappableType acPe = PnemTypes.Single(t => t.TypeNodeId == AcPe);
            List<PropertySuggestion> suggestions =
            [
                new("VoltageL1", AcPe, acPe.DisplayName, Pnem, "A", 0.9, "r"),
                new("VoltageL2", AcPe, acPe.DisplayName, Pnem, "B", 0.9, "r"),
                new("VoltagePhaseA", AcPe, acPe.DisplayName, Pnem, "A", 0.9, "r"),
            ];

            List<PropertySuggestion> grouped = ProjectionSuggester.AssignTargetNodeIds(document, suggestions);

            Assert.Equal("s=Voltage", For(grouped, "VoltageL1").NodeId);
            Assert.Equal("s=Voltage", For(grouped, "VoltageL2").NodeId);
            Assert.Null(For(grouped, "VoltagePhaseA").NodeId);
        }

        // ---------- Applying ----------

        [Fact]
        public void Applying_suggestions_maps_the_properties_and_declares_the_companion_model()
        {
            WotMappingDocument document = UnmappedPac4200();
            List<PropertySuggestion> suggestions = ProjectionSuggester.Propose(document, PnemTypes);
            suggestions.Add(new PropertySuggestion("missing", AcPe, "AcPeDataType", Pnem, "A", 1, "r"));
            suggestions.Add(new PropertySuggestion("site", null, null, null, null, 1, "r"));

            int applied = ProjectionSuggester.Apply(document, suggestions);

            Assert.Equal(suggestions.Count - 2, applied);
            WotMappingProperty voltage = document.Properties.Single(p => p.Name == "VoltageL2-N");
            Assert.Equal(AcPe, voltage.MapToType);
            Assert.Equal("B", voltage.MapByFieldPath);
            Assert.Equal("s=VoltageL-N", voltage.MapToNodeId);
            Assert.False(document.Properties.Single(p => p.Name == "site").IsMapped);
            Assert.Contains(Pnem, document.Serialize(), StringComparison.Ordinal);
            Assert.Equal(0, ProjectionSuggester.Apply(document, null));
        }

        // ---------- Finding companion models ----------

        [Fact]
        public void The_energy_model_ranks_first_for_an_energy_meter_and_the_core_model_never_does()
        {
            DocumentProfile profile = DocumentProfile.From(UnmappedPac4200());

            List<ModelCandidate> ranked = ProjectionSuggester.RankModels(profile,
                [Pumps, "http://opcfoundation.org/UA/MachineTool/", Pnem, "http://opcfoundation.org/UA/", "", Pnem]);

            Assert.Equal(Pnem, ranked[0].NamespaceUri);
            Assert.DoesNotContain(ranked, m => m.NamespaceUri == "http://opcfoundation.org/UA/");
            Assert.DoesNotContain(ranked, m => m.NamespaceUri == Pumps);
            Assert.Single(ranked, m => m.NamespaceUri == Pnem);
        }

        [Fact]
        public void Extra_keywords_rank_a_model_the_document_does_not_hint_at()
        {
            DocumentProfile profile = DocumentProfile.From(WotMappingDocument.Parse("""{ "title": "Box", "properties": {} }"""));

            Assert.Empty(ProjectionSuggester.RankModels(profile, [Pumps]));
            Assert.Equal(Pumps, Assert.Single(ProjectionSuggester.RankModels(profile, [Pumps], ["pump"])).NamespaceUri);
        }

        [Fact]
        public void A_model_the_cloud_library_finds_ranks_by_its_title_and_keywords_despite_a_terse_uri()
        {
            const string Terse = "http://example.com/UA/X42/";
            DocumentProfile profile = DocumentProfile.From(WotMappingDocument.Parse(PumpThing));
            Dictionary<string, CloudLibraryModelInfo> found = new(StringComparer.Ordinal)
            {
                [Terse] = new(Terse, "Pumps and Vacuum Pumps", "Centrifugal pumps.", ["Pump"]),
            };

            Assert.DoesNotContain(ProjectionSuggester.RankModels(profile, [Pumps, Terse]), m => m.NamespaceUri == Terse);

            List<ModelCandidate> ranked = ProjectionSuggester.RankModels(profile, [Pumps, Terse], found: found);
            Assert.Equal([Pumps, Terse], ranked.Select(m => m.NamespaceUri));
            Assert.True(ranked[1].Score >= 1.5);
        }

        [Fact]
        public void The_cloud_library_metadata_adds_at_most_a_bounded_score_and_a_type_name_match_counts_more()
        {
            DocumentProfile profile = DocumentProfile.From(UnmappedPac4200());
            HashSet<string> hints = new(profile.Category.ModelHints, StringComparer.Ordinal);
            HashSet<string> none = new(StringComparer.Ordinal);
            CloudLibraryModelInfo rich = new("urn:x", "Energy Power Measurement Electrical Meter", "Sentron PAC energy meters.", ["PNEM"]);
            CloudLibraryModelInfo bare = new("urn:y", "Unrelated", null, []);

            Assert.Equal(ProjectionSuggester.MaxMetadataScore, ProjectionSuggester.MetadataScore(rich, none, profile, hints, none));
            Assert.Equal(0.5, ProjectionSuggester.MetadataScore(bare, none, profile, hints, none));
            Assert.Equal(1.5, ProjectionSuggester.MetadataScore(bare with { MatchedTypeName = true }, none, profile, hints, none));

            // Words the namespace URI already shows are not counted twice.
            Assert.True(ProjectionSuggester.MetadataScore(rich, ProjectionVocabulary.ModelTokens(Pnem), profile, hints, none)
                < ProjectionSuggester.MetadataScore(rich, none, profile, hints, none));
        }

        [Fact]
        public void The_cloud_library_is_searched_for_the_header_words_and_model_hints()
        {
            List<string> energyMeter = ProjectionSuggester.SearchKeywords(DocumentProfile.From(UnmappedPac4200()));
            Assert.Contains("pnem", energyMeter);
            Assert.Contains("energy", energyMeter);
            Assert.DoesNotContain(energyMeter, k => k.Length < 3 || k.StartsWith("phase", StringComparison.Ordinal) || ProjectionVocabulary.IsWeak(k));
            Assert.Equal(energyMeter.Count, energyMeter.Distinct(StringComparer.Ordinal).Count());

            Assert.Contains("padim", ProjectionSuggester.SearchKeywords(DocumentProfile.From(WotMappingDocument.Parse(
                """{ "title": "Crude distillation unit", "properties": { "FT101": { "type": "number" }, "PT102": { "type": "number" } } }"""))));

            // Without a header, the most frequent property words are searched for.
            Assert.NotEmpty(ProjectionSuggester.SearchKeywords(DocumentProfile.From(WotMappingDocument.Parse(
                """{ "properties": { "OvenTemperature": { "type": "number" } } }"""))));
        }

        [Fact]
        public async Task A_model_only_the_cloud_library_search_finds_is_previewed_and_loaded()
        {
            const string Terse = "http://example.com/UA/X42/";
            FakeEnvironment environment = new();
            environment.Available.Add(Terse);
            environment.NodeSets[Terse] = PnemNodeSet;

            ProjectionSuggestionResult withoutSearch = await new ProjectionSuggester(environment).SuggestAsync(UnmappedPac4200());
            Assert.Empty(withoutSearch.LoadedModels);

            environment.Searches.Clear();
            environment.Found.Add(new(Terse, "Energy Management", "Power and energy measurement of electrical devices.", ["PNEM"]));
            List<string> progress = [];

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(UnmappedPac4200(), new SyncProgress(progress.Add));

            Assert.Equal([Terse], result.LoadedModels);
            Assert.NotEmpty(result.Suggestions);
            Assert.Contains("energy", Assert.Single(environment.Searches));
            Assert.Contains(progress, p => p.StartsWith("Searching the UA Cloud Library", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_failing_cloud_library_search_falls_back_to_the_namespace_uris()
        {
            FakeEnvironment environment = new() { FailSearch = true };
            environment.Available.Add(Pnem);
            environment.NodeSets[Pnem] = PnemNodeSet;

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(UnmappedPac4200());

            Assert.Equal([Pnem], result.LoadedModels);
            Assert.Single(environment.Searches);
        }

        [Fact]
        public async Task When_the_loaded_types_do_not_fit_the_best_companion_model_is_loaded()
        {
            FakeEnvironment environment = new();
            environment.Load(Pumps, PumpsNodeSet);
            environment.Available.AddRange([Pumps, Pnem, "http://opcfoundation.org/UA/Robotics/"]);
            environment.NodeSets[Pnem] = PnemNodeSet;
            List<string> progress = [];

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment)
                .SuggestAsync(UnmappedPac4200(), new SyncProgress(progress.Add));

            Assert.Equal([Pnem], result.LoadedModels);
            Assert.Equal([Pnem], environment.LoadCalls);
            Assert.Equal("energy meter", result.Classification);
            Assert.Equal(17, result.UnmappedCount);
            Assert.True(result.Suggestions.Count >= 12);
            Assert.False(result.UsedCopilot);
            Assert.Contains(progress, p => p.Contains(Pnem, StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_runner_up_model_checked_before_is_loaded_next_to_the_best_one()
        {
            FakeEnvironment environment = new();
            environment.Available.AddRange([Pnem, PackML, Weihenstephan, "http://opcfoundation.org/UA/Machinery/"]);
            environment.NodeSets[PackML] = PackMLNodeSet;
            environment.NodeSets[Weihenstephan] = WeihenstephanNodeSet;
            environment.NodeSets[Pnem] = PnemNodeSet;

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(WotMappingDocument.Parse(ChocolateLineThing));

            Assert.Equal("food and beverage production", result.Classification);
            Assert.Equal([PackML, Weihenstephan], result.LoadedModels);
            Assert.Contains(result.Suggestions, s => s.PropertyName == "Packer.FAULT_Code" && s.NamespaceUri == Weihenstephan);
            Assert.Contains(result.Suggestions, s => s.PropertyName == "Packer.mGoodParts" && s.NamespaceUri == PackML);
        }

        [Fact]
        public async Task Fitting_loaded_types_need_no_companion_model()
        {
            FakeEnvironment environment = new();
            environment.Load(Pnem, PnemNodeSet);
            environment.Available.Add(Pnem);

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(UnmappedPac4200());

            Assert.Empty(result.LoadedModels);
            Assert.Empty(environment.LoadCalls);
            Assert.NotEmpty(result.Suggestions);
        }

        [Fact]
        public async Task Without_companion_models_the_reason_is_noted()
        {
            FakeEnvironment environment = new();

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(UnmappedPac4200());

            Assert.Empty(result.Suggestions);
            Assert.Contains(result.Notes, n => n.Contains("No companion models are available", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Companion_models_that_do_not_help_are_not_loaded()
        {
            FakeEnvironment environment = new();
            environment.Available.Add("http://opcfoundation.org/UA/Energy/");
            environment.NodeSets["http://opcfoundation.org/UA/Energy/"] = PumpsNodeSet;

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(UnmappedPac4200());

            Assert.Empty(environment.LoadCalls);
            Assert.Contains(result.Notes, n => n.Contains("none of their types fits", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_model_that_fails_to_load_is_noted_and_listing_failures_are_survived()
        {
            FakeEnvironment environment = new() { FailLoads = true };
            environment.Available.Add(Pnem);
            environment.NodeSets[Pnem] = PnemNodeSet;

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(UnmappedPac4200());

            Assert.Empty(result.LoadedModels);
            Assert.Contains(result.Notes, n => n.Contains("could not be loaded", StringComparison.Ordinal));

            FakeEnvironment broken = new() { FailListing = true };
            ProjectionSuggestionResult listing = await new ProjectionSuggester(broken).SuggestAsync(UnmappedPac4200());
            Assert.Contains(listing.Notes, n => n.Contains("could not be listed", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_fully_mapped_thing_needs_no_suggestion()
        {
            FakeEnvironment environment = new();
            WotMappingDocument document = WotMappingDocument.Parse("""{ "title": "T", "properties": { "a": { "type": "number", "uav:mapToType": "nsu=urn:x;i=1" } } }""");

            ProjectionSuggestionResult result = await new ProjectionSuggester(environment).SuggestAsync(document);

            Assert.Equal(0, result.UnmappedCount);
            Assert.Empty(result.Suggestions);
            Assert.Contains("Every property is already mapped.", result.Notes);
        }

        // ---------- The Copilot agent's tools ----------

        [Fact]
        public async Task The_agent_tools_describe_the_thing_and_search_types_and_models()
        {
            FakeEnvironment environment = new();
            environment.Load(Pumps, PumpsNodeSet);
            environment.Available.AddRange([Pumps, Pnem]);
            environment.NodeSets[Pnem] = PnemNodeSet;
            ProjectionAgentTools tools = new(UnmappedPac4200(), environment);

            string description = await tools.DescribeThingAsync();
            Assert.Contains("Siemens SENTRON PAC4200", description, StringComparison.Ordinal);
            Assert.Contains("energy meter", description, StringComparison.Ordinal);
            Assert.Contains("- VoltageL1-N | number", description, StringComparison.Ordinal);

            Assert.Contains("PumpType", await tools.SearchLoadedTypesAsync("pump speed"), StringComparison.Ordinal);
            Assert.StartsWith("No loaded type matches", await tools.SearchLoadedTypesAsync("voltage"), StringComparison.Ordinal);
            Assert.StartsWith(Pnem, await tools.SearchCompanionModelsAsync("energy"), StringComparison.Ordinal);

            environment.Found.Add(new(Pnem, "Energy Management", null, ["Energy"]));
            Assert.StartsWith(Pnem + " \"Energy Management\"", await tools.SearchCompanionModelsAsync("energy, type:AcPeDataType"), StringComparison.Ordinal);
            Assert.Equal("type:AcPeDataType", environment.Searches[^1].First());
            Assert.Contains("energy", environment.Searches[^1]);

            string preview = await tools.PreviewCompanionModelAsync(Pnem, "phase voltage AcPe");
            Assert.Contains(AcPe + " | AcPeDataType (structure DataType): A:Float, B:Float, C:Float", preview, StringComparison.Ordinal);
            Assert.Contains("EnergyMeasurementType", await tools.PreviewCompanionModelAsync(Pnem), StringComparison.Ordinal);
            Assert.Contains("not available", await tools.PreviewCompanionModelAsync("urn:unknown"), StringComparison.Ordinal);
            Assert.StartsWith("Name the namespace URI", await tools.PreviewCompanionModelAsync(" "), StringComparison.Ordinal);
            Assert.StartsWith("The heuristic has no suggestion", await tools.HeuristicSuggestionsAsync(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_agent_loads_models_within_its_limit_and_then_sees_their_types()
        {
            FakeEnvironment environment = new();
            environment.Available.Add(Pnem);
            environment.NodeSets[Pnem] = PnemNodeSet;
            ProjectionAgentTools tools = new(UnmappedPac4200(), environment);

            Assert.StartsWith("No loaded type matches", await tools.SearchLoadedTypesAsync("ac pe"), StringComparison.Ordinal);
            Assert.StartsWith("Loaded " + Pnem, await tools.LoadCompanionModelAsync(Pnem), StringComparison.Ordinal);
            Assert.EndsWith("is already loaded.", await tools.LoadCompanionModelAsync(Pnem), StringComparison.Ordinal);
            Assert.Contains("AcPeDataType", await tools.SearchLoadedTypesAsync("ac pe"), StringComparison.Ordinal);
            Assert.Contains("VoltageL1-N -> " + AcPe, await tools.HeuristicSuggestionsAsync(), StringComparison.Ordinal);
            Assert.Equal([Pnem], tools.LoadedModels);

            for (int i = 1; i < ProjectionAgentTools.MaxModelLoads; i++)
            {
                environment.NodeSets["urn:model" + i] = PumpsNodeSet.Replace(Pumps, "urn:model" + i, StringComparison.Ordinal);
                await tools.LoadCompanionModelAsync("urn:model" + i);
            }

            Assert.StartsWith("No more companion models", await tools.LoadCompanionModelAsync("urn:another"), StringComparison.Ordinal);
            Assert.Contains("could not be loaded", await new ProjectionAgentTools(UnmappedPac4200(), new FakeEnvironment()).LoadCompanionModelAsync("urn:none"), StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_agents_proposals_are_validated_and_grouped()
        {
            FakeEnvironment environment = new();
            environment.Load(Pnem, PnemNodeSet);
            WotMappingDocument document = UnmappedPac4200();
            document.Properties.Single(p => p.Name == "site").ApplyMapping("nsu=urn:x;i=1", null);
            ProjectionAgentTools tools = new(document, environment);

            Assert.StartsWith("Rejected: the Thing has no property", await tools.ProposeMappingAsync("nope", AcPe, "A"), StringComparison.Ordinal);
            Assert.StartsWith("Rejected: 'site' is already mapped", await tools.ProposeMappingAsync("site", AcPe, "A"), StringComparison.Ordinal);
            Assert.StartsWith("Rejected: 'nsu=urn:x;i=9' is not a loaded type", await tools.ProposeMappingAsync("CurrentL1", "nsu=urn:x;i=9", "A"), StringComparison.Ordinal);
            Assert.StartsWith("Rejected: AcPeDataType has no variable or field 'D'", await tools.ProposeMappingAsync("CurrentL1", AcPe, "D"), StringComparison.Ordinal);

            WotMappingDocument withSwitch = WotMappingDocument.Parse("""{ "title": "T", "properties": { "on": { "type": "boolean" } } }""");
            Assert.Contains("cannot hold", await new ProjectionAgentTools(withSwitch, environment).ProposeMappingAsync("on", AcPe, "A"), StringComparison.Ordinal);

            Assert.StartsWith("Accepted", await tools.ProposeMappingAsync("CurrentL1", AcPe, "a"), StringComparison.Ordinal);
            Assert.StartsWith("Accepted", await tools.ProposeMappingAsync("CurrentL2", AcPe, "B"), StringComparison.Ordinal);
            Assert.StartsWith("Accepted", await tools.ProposeMappingAsync("VoltageL1-L2", EnergyMeasurement, "<MeasurementValue>"), StringComparison.Ordinal);

            List<PropertySuggestion> suggestions = tools.BuildSuggestions();
            Assert.Equal(3, tools.Proposals.Count);
            Assert.Equal("A", For(suggestions, "CurrentL1").FieldPath);
            Assert.Equal("s=Current", For(suggestions, "CurrentL1").NodeId);
            Assert.Equal("s=Current", For(suggestions, "CurrentL2").NodeId);
            Assert.Null(For(suggestions, "VoltageL1-L2").NodeId);
            Assert.Contains("GitHub Copilot", For(suggestions, "CurrentL1").Reason, StringComparison.Ordinal);
        }

        // ---------- Agent or heuristic ----------

        [Fact]
        public async Task The_agents_suggestions_are_used_and_completed_by_the_heuristic()
        {
            FakeEnvironment environment = new();
            environment.Load(Pnem, PnemNodeSet);
            FakeAgent agent = new() { Propose = ("CurrentL1", AcPe, "A") };

            ProjectionSuggestionResult result = await new ProjectionSuggestionService(environment, agent).SuggestAsync(UnmappedPac4200());

            Assert.True(result.UsedCopilot);
            Assert.Equal("fake-model", result.CopilotModel);
            Assert.Equal(1, agent.Calls);
            Assert.True(result.Suggestions.Count >= 12);
            Assert.Equal("s=Current", For(result.Suggestions, "CurrentL1").NodeId);
            Assert.Equal("s=Current", For(result.Suggestions, "CurrentL3").NodeId);
            Assert.Contains(result.Notes, n => n.StartsWith("The heuristic added", StringComparison.Ordinal));
        }

        [Fact]
        public async Task The_heuristic_takes_over_when_the_agent_fails_finds_nothing_or_is_not_configured()
        {
            FakeEnvironment environment = new();
            environment.Load(Pnem, PnemNodeSet);

            ProjectionSuggestionResult failed = await new ProjectionSuggestionService(environment, new FakeAgent { Fail = true }).SuggestAsync(UnmappedPac4200());
            Assert.False(failed.UsedCopilot);
            Assert.NotEmpty(failed.Suggestions);
            Assert.StartsWith("The GitHub Copilot agent failed (agent down)", failed.Notes[0], StringComparison.Ordinal);

            ProjectionSuggestionResult empty = await new ProjectionSuggestionService(environment, new FakeAgent()).SuggestAsync(UnmappedPac4200());
            Assert.StartsWith("The GitHub Copilot agent (fake-model) found no projection", empty.Notes[0], StringComparison.Ordinal);

            FakeAgent unavailable = new() { Unavailable = "Set the token." };
            ProjectionSuggestionResult heuristic = await new ProjectionSuggestionService(environment, unavailable).SuggestAsync(UnmappedPac4200());
            Assert.Equal("Set the token.", heuristic.Notes[0]);
            Assert.Equal(0, unavailable.Calls);

            ProjectionSuggestionResult plain = await new ProjectionSuggestionService(environment).SuggestAsync(UnmappedPac4200());
            Assert.Equal(heuristic.Suggestions, plain.Suggestions);
        }

        [Fact]
        public async Task Cancelling_stops_the_suggestion()
        {
            FakeEnvironment environment = new();
            using CancellationTokenSource cancelled = new();
            await cancelled.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => new ProjectionSuggestionService(environment, new FakeAgent { Fail = true }).SuggestAsync(UnmappedPac4200(), null, cancelled.Token));
        }

        [Fact]
        public void The_copilot_agent_needs_a_token_and_the_cli()
        {
            string[] names = [CopilotProjectionAgent.TokenVariable, CopilotProjectionAgent.CliPathVariable];
            Dictionary<string, string> saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
            string cli = Path.GetTempFileName();
            try
            {
                CopilotProjectionAgent agent = new();

                Environment.SetEnvironmentVariable(CopilotProjectionAgent.TokenVariable, null);
                Assert.False(agent.IsAvailable(out string reason));
                Assert.Contains(CopilotProjectionAgent.TokenVariable, reason, StringComparison.Ordinal);

                Environment.SetEnvironmentVariable(CopilotProjectionAgent.TokenVariable, "token");
                Environment.SetEnvironmentVariable(CopilotProjectionAgent.CliPathVariable, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
                Assert.False(agent.IsAvailable(out reason));
                Assert.Contains(CopilotProjectionAgent.CliPathVariable, reason, StringComparison.Ordinal);

                Environment.SetEnvironmentVariable(CopilotProjectionAgent.CliPathVariable, cli);
                Assert.True(agent.IsAvailable(out reason));
                Assert.Null(reason);
            }
            finally
            {
                foreach (KeyValuePair<string, string> pair in saved)
                {
                    Environment.SetEnvironmentVariable(pair.Key, pair.Value);
                }

                File.Delete(cli);
            }
        }

        [Fact]
        public void The_copilot_settings_are_listed()
        {
            Assert.All(
                [CopilotProjectionAgent.TokenVariable, CopilotProjectionAgent.CliPathVariable, CopilotProjectionAgent.ModelVariable],
                name => Assert.Equal("GitHub Copilot", TranslatorSettings.FindDefinition(name)?.Category));
            Assert.True(TranslatorSettings.FindDefinition(CopilotProjectionAgent.TokenVariable).IsSecret);
        }

        private sealed class SyncProgress(Action<string> report) : IProgress<string>
        {
            public void Report(string value) => report(value);
        }

        private sealed class FakeEnvironment : IProjectionEnvironment
        {
            private readonly List<MappableType> _types = [];
            private readonly HashSet<string> _namespaces = new(StringComparer.Ordinal) { "http://opcfoundation.org/UA/" };

            public List<string> Available { get; } = [];

            public Dictionary<string, string> NodeSets { get; } = new(StringComparer.Ordinal);

            public List<string> LoadCalls { get; } = [];

            public bool FailLoads { get; init; }

            public bool FailListing { get; init; }

            public void Load(string uri, string nodeSet)
            {
                _types.AddRange(NodeSetTypeReader.Read(nodeSet));
                _namespaces.Add(uri);
            }

            public Task<IReadOnlyList<MappableType>> GetLoadedTypesAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult<IReadOnlyList<MappableType>>([.. _types]);
            }

            public IReadOnlyCollection<string> GetLoadedNamespaces() => [.. _namespaces];

            public Task<IReadOnlyList<string>> GetAvailableModelsAsync(CancellationToken cancellationToken)
                => FailListing ? throw new InvalidOperationException("offline") : Task.FromResult<IReadOnlyList<string>>([.. Available]);

            /// <summary>The Cloud Library's search results, returned when a keyword occurs in a model's title, description or keywords.</summary>
            public List<CloudLibraryModelInfo> Found { get; } = [];

            public List<IReadOnlyCollection<string>> Searches { get; } = [];

            public bool FailSearch { get; init; }

            public Task<IReadOnlyList<CloudLibraryModelInfo>> FindModelsAsync(IReadOnlyCollection<string> keywords, CancellationToken cancellationToken)
            {
                Searches.Add(keywords);
                if (FailSearch)
                {
                    throw new HttpRequestException("Cloud Library down");
                }

                return Task.FromResult<IReadOnlyList<CloudLibraryModelInfo>>(Found
                    .Where(m => keywords.Any(k => $"{m.Title} {m.Description} {string.Join(' ', m.Keywords)}".Contains(k, StringComparison.OrdinalIgnoreCase)))
                    .ToList());
            }

            public Task<string> GetModelNodeSetAsync(string namespaceUri, CancellationToken cancellationToken)
                => Task.FromResult(NodeSets.GetValueOrDefault(namespaceUri));

            public Task<bool> LoadModelAsync(string namespaceUri, CancellationToken cancellationToken)
            {
                LoadCalls.Add(namespaceUri);
                if (FailLoads || !NodeSets.TryGetValue(namespaceUri, out string nodeSet))
                {
                    return Task.FromResult(false);
                }

                Load(namespaceUri, nodeSet);
                return Task.FromResult(true);
            }
        }

        private sealed class FakeAgent : IProjectionAgent
        {
            public string Unavailable { get; init; }

            public bool Fail { get; init; }

            public (string Property, string Type, string Field)? Propose { get; init; }

            public int Calls { get; private set; }

            public bool IsAvailable(out string reason)
            {
                reason = Unavailable;
                return Unavailable is null;
            }

            public async Task<ProjectionSuggestionResult> SuggestAsync(WotMappingDocument document, IProjectionEnvironment environment, IProgress<string> progress, CancellationToken cancellationToken)
            {
                Calls++;
                cancellationToken.ThrowIfCancellationRequested();
                if (Fail)
                {
                    throw new InvalidOperationException("agent down");
                }

                ProjectionAgentTools tools = new(document, environment, progress);
                if (Propose is { } proposal)
                {
                    await tools.ProposeMappingAsync(proposal.Property, proposal.Type, proposal.Field, cancellationToken);
                }

                ProjectionSuggestionResult result = new() { UsedCopilot = true, CopilotModel = "fake-model", UnmappedCount = document.Properties.Count(p => !p.IsMapped) };
                result.Suggestions.AddRange(tools.BuildSuggestions());
                return result;
            }
        }
    }
}
