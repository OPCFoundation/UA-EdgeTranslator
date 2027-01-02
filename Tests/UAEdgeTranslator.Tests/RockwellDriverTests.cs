namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The Rockwell protocol driver against a simulated Logix controller: browsing the
    /// controller tag list and the UDT templates into a Thing Description, connecting an
    /// asset and creating tags with the live structure layout.
    /// </summary>
    public sealed class RockwellDriverTests : IDisposable
    {
        private const int RecipeId = 0x123;
        private const int StepId = 0x124;

        private readonly RockwellLogixSimulator _plc = new();

        public RockwellDriverTests()
        {
            // Step: DINT Number @0, REAL Time @4.
            _plc.AddTemplate(StepId, "Step", 8, ("Number", 0, 0xC4, 0), ("Time", 0, 0xCA, 4));

            // Recipe: DINT Count @0, REAL Speed @4, BOOL Run bit 2 of byte 8, INT[2] Limits @10, Step Current @16.
            _plc.AddTemplate(
                RecipeId,
                "Recipe",
                24,
                ("Count", 0, 0xC4, 0),
                ("Speed", 0, 0xCA, 4),
                ("Run", 2, 0xC1, 8),
                ("Limits", 2, 0x20C3, 10),
                ("Current", 0, 0x8000 | StepId, 16));
        }

        public void Dispose() => _plc.Dispose();

        private static EIPForm FormOf(Property property) => JsonConvert.DeserializeObject<EIPForm>(JsonConvert.SerializeObject(property.Forms[0]));

        private static byte[] Le(params int[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();

        private void AddScalars()
        {
            _plc.AddAtomic("Flag", 0xC1, [1]);
            _plc.AddAtomic("Small", 0xC2, [0xFE]);
            _plc.AddAtomic("Short", 0xC3, BitConverter.GetBytes((short)-2));
            _plc.AddAtomic("Counter", 0xC4, BitConverter.GetBytes(42));
            _plc.AddAtomic("Big", 0xC5, BitConverter.GetBytes(-5L));
            _plc.AddAtomic("Octet", 0xC6, [7]);
            _plc.AddAtomic("Word16", 0xC7, BitConverter.GetBytes((ushort)7));
            _plc.AddAtomic("Word32", 0xC8, BitConverter.GetBytes(7u));
            _plc.AddAtomic("Word64", 0xC9, BitConverter.GetBytes(7ul));
            _plc.AddAtomic("Speed", 0xCA, BitConverter.GetBytes(1.5f));
            _plc.AddAtomic("Precise", 0xCB, BitConverter.GetBytes(2.5));
            _plc.AddAtomic("Bits8", 0xD1, [1]);
            _plc.AddAtomic("Bits16", 0xD2, [1, 0]);
            _plc.AddAtomic("Bits32", 0xD3, [1, 0, 0, 0]);
            _plc.AddAtomic("Bits64", 0xD4, new byte[8]);
        }

        [Fact]
        public async Task Browsing_lists_every_atomic_tag_with_its_type_and_bounds()
        {
            AddScalars();

            ThingDescription td = await new RockwellProtocolDriver().BrowseAndGenerateTDAsync("Line1", _plc.BaseUri);

            Assert.Equal(_plc.BaseUri, td.Base);
            Assert.Equal("ControlLogix", td.AdditionalData["eipv:controller"]);
            Assert.Equal(15, td.Properties.Count);
            Assert.Equal(TypeEnum.Boolean, td.Properties["Flag"].Type);
            Assert.Equal(TypeEnum.Integer, td.Properties["Counter"].Type);
            Assert.Equal(int.MinValue, td.Properties["Counter"].Minimum);
            Assert.Equal(int.MaxValue, td.Properties["Counter"].Maximum);
            Assert.Equal(TypeEnum.Number, td.Properties["Speed"].Type);
            Assert.Equal(TypeEnum.Number, td.Properties["Precise"].Type);

            Dictionary<string, EIPTypeString> types = td.Properties.ToDictionary(p => p.Key, p => FormOf(p.Value).Type.Value);
            Assert.Equal(EIPTypeString.SINT, types["Small"]);
            Assert.Equal(EIPTypeString.INT, types["Short"]);
            Assert.Equal(EIPTypeString.LINT, types["Big"]);
            Assert.Equal(EIPTypeString.USINT, types["Octet"]);
            Assert.Equal(EIPTypeString.UINT, types["Word16"]);
            Assert.Equal(EIPTypeString.UDINT, types["Word32"]);
            Assert.Equal(EIPTypeString.ULINT, types["Word64"]);
            Assert.Equal(EIPTypeString.BYTE, types["Bits8"]);
            Assert.Equal(EIPTypeString.WORD, types["Bits16"]);
            Assert.Equal(EIPTypeString.DWORD, types["Bits32"]);
            Assert.Equal(EIPTypeString.LWORD, types["Bits64"]);
            Assert.Equal(["Bits64", "Word64"], td.Properties.Where(p => p.Value.OpcUaType == Property.UInt64MapToType).Select(p => p.Key).Order());
            Assert.Null(td.Properties["Big"].OpcUaType);

            EIPForm form = FormOf(td.Properties["Counter"]);
            Assert.Equal("Counter", form.Href);
            Assert.Equal(1000, form.PollingTime);
            Assert.Equal(new[] { Op.Readproperty, Op.Observeproperty, Op.Writeproperty }, form.Op);
        }

        [Fact]
        public async Task Browsing_skips_system_entries_and_types_the_binding_cannot_map()
        {
            _plc.AddAtomic("Counter", 0xC4, BitConverter.GetBytes(42));
            _plc.AddListing(string.Empty, "Program:MainProgram", 0x1068);
            _plc.AddListing(string.Empty, "Task:MainTask", 0x1070);
            _plc.AddListing(string.Empty, "Map:Local", 0x1069);
            _plc.AddListing(string.Empty, "Cxn:Standard:fc7fc958", 0x107E);
            _plc.AddListing(string.Empty, "__Hidden", 0xC4, 4);
            _plc.AddListing(string.Empty, "Flags", 0x20C1, 1, 32);
            _plc.AddListing(string.Empty, "Odd", 0x00C0, 4);
            _plc.AddListing(string.Empty, "Bcd", 0x00CE, 4);
            _plc.AddListing(string.Empty, "SystemStruct", 0x9000 | 0x0FCE, 88);

            ThingDescription td = await new RockwellProtocolDriver().BrowseAndGenerateTDAsync("Line1", _plc.BaseUri);

            Assert.Equal("Counter", Assert.Single(td.Properties).Key);
        }

        [Fact]
        public async Task Browsing_describes_arrays_with_their_dimensions_and_item_bounds()
        {
            _plc.AddAtomic("Levels", 0xCA, new byte[40], 10);
            _plc.AddAtomic("Grid", 0xC3, new byte[24], 3, 4);
            _plc.AddListing(string.Empty, "Flat", 0x20C4, 4, 0);

            ThingDescription td = await new RockwellProtocolDriver().BrowseAndGenerateTDAsync("Line1", _plc.BaseUri);

            Property levels = td.Properties["Levels"];
            Assert.Equal(TypeEnum.Array, levels.Type);
            Assert.Equal(TypeEnum.Number, levels.Items.Type);
            Assert.Equal(10, levels.MinItems);
            Assert.Equal(10, levels.MaxItems);
            Assert.Equal(new[] { 10 }, FormOf(levels).Dimensions);

            Property grid = td.Properties["Grid"];
            Assert.Equal(TypeEnum.Array, grid.Type);
            Assert.Equal(short.MinValue, grid.Items.Minimum);
            Assert.Equal(short.MaxValue, grid.Items.Maximum);
            Assert.Equal(12, grid.MaxItems);
            Assert.Equal(new[] { 3, 4 }, FormOf(grid).Dimensions);

            // A dimension of zero is no array.
            Property flat = td.Properties["Flat"];
            Assert.Equal(TypeEnum.Integer, flat.Type);
            Assert.Null(FormOf(flat).Dimensions);
        }

        [Fact]
        public async Task Browsing_reads_the_udt_templates_into_structure_definitions()
        {
            _plc.AddStructure("Recipe1", RecipeId, new byte[24]);
            _plc.AddStructure("Recipes", RecipeId, new byte[48], 2);

            ThingDescription td = await new RockwellProtocolDriver().BrowseAndGenerateTDAsync("Line1", _plc.BaseUri);

            Property recipe = td.Properties["Recipe1"];
            Assert.Equal(TypeEnum.Object, recipe.Type);
            Assert.Equal("nsu=http://opcfoundation.org/UA/Line1/;s=RecipeType", recipe.OpcUaType);

            EIPStructureDefinition definition = FormOf(recipe).StructureDefinition;
            Assert.Equal("Recipe", definition.TypeName);
            Assert.Equal(24, definition.Size);
            Assert.Equal(new[] { "Count", "Speed", "Run", "Limits", "Current" }, definition.Fields.Select(f => f.Name));
            Assert.Equal(EIPTypeString.DINT, definition.Fields[0].Type);
            Assert.Equal(EIPTypeString.REAL, definition.Fields[1].Type);
            Assert.Equal(4, definition.Fields[1].ByteOffset);
            Assert.Equal(EIPTypeString.BOOL, definition.Fields[2].Type);
            Assert.Equal(8, definition.Fields[2].ByteOffset);
            Assert.Equal(2, definition.Fields[2].BitOffset);
            Assert.Equal(EIPTypeString.INT, definition.Fields[3].Type);
            Assert.Equal(new[] { 2 }, definition.Fields[3].Dimensions);
            Assert.Null(definition.Fields[3].BitOffset);
            Assert.Equal("Step", definition.Fields[4].StructureDefinition.TypeName);
            Assert.Equal(16, definition.Fields[4].ByteOffset);
            Assert.Equal(EIPTypeString.REAL, definition.Fields[4].StructureDefinition.Fields[1].Type);

            // An array of the structure; its template comes from the cache.
            Property recipes = td.Properties["Recipes"];
            Assert.Equal(TypeEnum.Array, recipes.Type);
            Assert.Equal(TypeEnum.Object, recipes.Items.Type);
            Assert.Equal(2, recipes.MaxItems);
            Assert.Equal(new[] { 2 }, FormOf(recipes).Dimensions);
            Assert.Equal(2, _plc.Services.Count(s => s == 0x03));
        }

        [Fact]
        public async Task Browsing_a_non_eip_endpoint_fails()
        {
            await Assert.ThrowsAnyAsync<Exception>(() => new RockwellProtocolDriver().BrowseAndGenerateTDAsync("Line1", "modbus+tcp://127.0.0.1:502"));
        }

        private ThingDescription Td(string controller = null) => new()
        {
            Name = "Line1",
            Base = _plc.BaseUri,
            AdditionalData = controller == null ? null : new Dictionary<string, object> { ["eipv:controller"] = controller }
        };

        [Fact]
        public async Task A_connected_driver_creates_structured_tags_from_the_live_template()
        {
            _plc.AddStructure("Recipe1", RecipeId, new byte[24]);
            _plc.AddStructure("Program:Main.Batch", RecipeId, new byte[48], 2);
            RockwellProtocolDriver driver = new();
            ThingDescription td = Td();

            AssetConnection connection = await driver.CreateAndConnectAssetAsync(td);
            RockwellAsset asset = Assert.IsType<RockwellAsset>(connection.Asset);
            Assert.True(asset.IsConnected);
            Assert.Equal("1,0", asset.RoutePath);
            Assert.Equal(EIPController.ControlLogix, asset.Controller);
            Assert.Equal("127.0.0.1:" + _plc.Port, asset.GetRemoteEndpoint());

            AssetTag tag = driver.CreateTag(td, new JObject { ["href"] = "Recipe1", ["op"] = new JArray("readproperty") }, "Line1", 1, "Recipe1", "nsu=urn:x;i=1", null);
            Assert.Equal("UDT", tag.Type);
            Assert.Equal("Recipe1", tag.Address);
            Assert.Equal(1000, tag.PollingInterval);

            AssetTag batch = driver.CreateTag(td, new JObject { ["href"] = "./Program:Main.Batch", ["op"] = new JArray("readproperty"), ["eipv:pollingTime"] = 250 }, "Line1", 1, "Batch", null, null);
            Assert.Equal("UDT", batch.Type);
            Assert.Equal(250, batch.PollingInterval);

            // The tags decode with the template's layout: an array of two Recipes.
            byte[] data = _plc.DataOf("Program:Main.Batch");
            BitConverter.GetBytes(9).CopyTo(data, 24);
            _plc.TryGetTag("Program:Main.Batch", out RockwellLogixSimulator.SimulatedTag simulated);
            simulated.Data = data;
            Dictionary<string, object>[] recipes = Assert.IsType<Dictionary<string, object>[]>(await asset.ReadAsync(batch));
            Assert.Equal(2, recipes.Length);
            Assert.Equal(9, recipes[1]["Count"]);

            await asset.DisposeAsync();
        }

        [Fact]
        public async Task A_tag_without_a_live_structure_keeps_its_form()
        {
            _plc.AddAtomic("Counter", 0xC4, BitConverter.GetBytes(42));
            _plc.AddStructure("Recipe1", RecipeId, new byte[24]);
            RockwellProtocolDriver driver = new();
            ThingDescription td = Td("ControlLogix");
            await driver.CreateAndConnectAssetAsync(td);

            // A member path, an atomic tag and an unknown tag have no live structure: their bytes are read raw.
            Assert.Null(driver.CreateTag(td, new JObject { ["href"] = "Recipe1.Count", ["op"] = new JArray("readproperty") }, "Line1", 1, "Count", null, null).Type);
            Assert.Null(driver.CreateTag(td, new JObject { ["href"] = "Counter", ["op"] = new JArray("readproperty") }, "Line1", 1, "Counter", null, null).Type);
            Assert.Null(driver.CreateTag(td, new JObject { ["href"] = "Missing", ["op"] = new JArray("readproperty") }, "Line1", 1, "Missing", null, null).Type);

            // A program whose tag list cannot be read.
            _plc.ListingErrors["Program:Broken"] = 0x05;
            Assert.Null(driver.CreateTag(td, new JObject { ["href"] = "./Program:Broken.Recipe", ["op"] = new JArray("readproperty") }, "Line1", 1, "Recipe", null, null).Type);

            // A typed form is not looked up.
            Assert.Equal("DINT", driver.CreateTag(td, new JObject { ["href"] = "Counter", ["op"] = new JArray("readproperty"), ["eipv:type"] = "eipv:DINT" }, "Line1", 1, "Counter", null, null).Type);
        }

        [Fact]
        public async Task The_live_structure_replaces_a_stale_embedded_definition()
        {
            _plc.AddStructure("Recipes", RecipeId, new byte[48], 2);
            RockwellProtocolDriver driver = new();
            ThingDescription td = Td();
            AssetConnection connection = await driver.CreateAndConnectAssetAsync(td);

            JObject form = new()
            {
                ["href"] = "Recipes",
                ["op"] = new JArray("readproperty", "writeproperty"),
                ["eipv:dimensions"] = new JArray(2),
                ["eipv:structureDefinition"] = new JObject
                {
                    ["eipv:typeName"] = "Recipe",
                    ["eipv:byteSize"] = 24,
                    ["eipv:fields"] = new JArray(new JObject { ["eipv:name"] = "Count", ["eipv:type"] = "eipv:DINT", ["eipv:byteOffset"] = 0 })
                }
            };

            AssetTag tag = driver.CreateTag(td, form, "Line1", 1, "Recipes", null, null);
            Assert.Equal("UDT", tag.Type);

            // Decoded with all five members of the live template.
            Dictionary<string, object>[] recipes = Assert.IsType<Dictionary<string, object>[]>(await connection.Asset.ReadAsync(tag));
            Assert.Equal(5, recipes[0].Count);
        }

        [Fact]
        public async Task A_browsed_structure_form_still_matches_the_live_template()
        {
            _plc.AddStructure("Recipe1", RecipeId, [.. Le(7, 0, 4, 0, 3, 0)]);
            RockwellProtocolDriver driver = new();
            ThingDescription td = await driver.BrowseAndGenerateTDAsync("Line1", _plc.BaseUri);
            AssetConnection connection = await driver.CreateAndConnectAssetAsync(td);

            AssetTag tag = driver.CreateTag(td, JsonConvert.SerializeObject(td.Properties["Recipe1"].Forms[0]), "Line1", 1, "Recipe1", null, null);

            Dictionary<string, object> recipe = Assert.IsType<Dictionary<string, object>>(await connection.Asset.ReadAsync(tag));
            Assert.Equal(7, recipe["Count"]);
            Assert.Equal(true, recipe["Run"]);
            Assert.Equal(3, Assert.IsType<Dictionary<string, object>>(recipe["Current"])["Number"]);
            await connection.Asset.DisposeAsync();
        }

        [Fact]
        public async Task An_invalid_form_is_rejected()
        {
            RockwellProtocolDriver driver = new();
            ThingDescription td = Td();
            await driver.CreateAndConnectAssetAsync(td);

            Assert.Throws<ArgumentException>(() => driver.CreateTag(td, new JObject { ["href"] = "Counter", ["op"] = new JArray("readproperty"), ["eipv:type"] = "eipv:DINT", ["eipv:scale"] = 0 }, "Line1", 1, "Counter", null, null));
        }

        [Fact]
        public async Task An_asset_needs_an_eip_endpoint_and_a_known_controller()
        {
            RockwellProtocolDriver driver = new();

            await Assert.ThrowsAnyAsync<Exception>(() => driver.CreateAndConnectAssetAsync(new ThingDescription { Name = "Line1", Base = "opc.tcp://127.0.0.1:4840" }));
            await Assert.ThrowsAsync<ArgumentException>(() => driver.CreateAndConnectAssetAsync(Td("Unknown")));
        }

        [Fact]
        public async Task A_pccc_controller_connects_without_browsing_and_its_tags_are_not_looked_up()
        {
            RockwellProtocolDriver driver = new();
            ThingDescription td = Td("MicroLogix");
            AssetConnection connection = await driver.CreateAndConnectAssetAsync(td);

            Assert.True(((RockwellAsset)connection.Asset).IsConnected);
            AssetTag tag = driver.CreateTag(td, new JObject { ["href"] = "N7:0", ["op"] = new JArray("readproperty"), ["eipv:type"] = "eipv:INT" }, "Line1", 1, "N7_0", null, null);
            Assert.Equal("INT", tag.Type);
            Assert.DoesNotContain((byte)0x55, _plc.Services);
        }

        [Fact]
        public void A_tag_of_an_unconnected_asset_uses_the_controller_of_the_description()
        {
            AssetTag tag = new RockwellProtocolDriver().CreateTag(Td("SLC500"), new JObject { ["href"] = "N7:0", ["op"] = new JArray("readproperty"), ["eipv:type"] = "eipv:INT" }, "Line1", 1, "N7_0", null, null);

            Assert.Equal("INT", tag.Type);
            Assert.Throws<ArgumentException>(() => new RockwellProtocolDriver().CreateTag(Td("SLC500"), new JObject { ["href"] = "N7:0?offset=1", ["op"] = new JArray("readproperty"), ["eipv:type"] = "eipv:INT" }, "Line1", 1, "N7_0", null, null));
        }
    }
}
