namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using libplctag;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The Rockwell asset against a simulated Logix controller: connecting, reading and
    /// writing every Logix type, bits, arrays and structures, single and batched.
    /// </summary>
    public sealed class RockwellAssetTests : IDisposable
    {
        private readonly RockwellLogixSimulator _plc = new();

        public void Dispose() => _plc.Dispose();

        private static AssetTag Tag(string href) => new() { Name = href, Address = href };

        private static EIPForm Form(string href, EIPTypeString? type = null, params int[] dimensions) => new()
        {
            Href = href,
            Op = [Op.Readproperty, Op.Writeproperty],
            Type = type,
            Dimensions = dimensions.Length > 0 ? dimensions : null,
            Timeout = 5000
        };

        private async Task<RockwellAsset> ConnectAsync()
        {
            Assert.True(EipEndpoint.TryParse(_plc.BaseUri, out EipEndpoint endpoint));
            RockwellAsset asset = new();
            await asset.ConnectAsync(endpoint);
            Assert.True(asset.IsConnected);
            return asset;
        }

        private static AssetTag Register(RockwellAsset asset, EIPForm form)
        {
            asset.RegisterForm(form.Href, form);
            return Tag(form.Href);
        }

        /// <summary>A structure with a member of every Logix type, an array member and an array of structures.</summary>
        private static EIPStructureDefinition AllTypes() => new()
        {
            TypeName = "AllTypes",
            Size = 144,
            Fields =
            [
                new() { Name = "Flag", Type = EIPTypeString.BOOL, ByteOffset = 0, BitOffset = 1 },
                new() { Name = "Small", Type = EIPTypeString.SINT, ByteOffset = 1 },
                new() { Name = "Octet", Type = EIPTypeString.USINT, ByteOffset = 2 },
                new() { Name = "Bits8", Type = EIPTypeString.BYTE, ByteOffset = 3 },
                new() { Name = "Short", Type = EIPTypeString.INT, ByteOffset = 4 },
                new() { Name = "Word16", Type = EIPTypeString.UINT, ByteOffset = 6 },
                new() { Name = "Counter", Type = EIPTypeString.DINT, ByteOffset = 8 },
                new() { Name = "Word32", Type = EIPTypeString.UDINT, ByteOffset = 12 },
                new() { Name = "Big", Type = EIPTypeString.LINT, ByteOffset = 16 },
                new() { Name = "Word64", Type = EIPTypeString.ULINT, ByteOffset = 24 },
                new() { Name = "Speed", Type = EIPTypeString.REAL, ByteOffset = 32 },
                new() { Name = "Precise", Type = EIPTypeString.LREAL, ByteOffset = 40 },
                new() { Name = "Text", Type = EIPTypeString.STRING, ByteOffset = 48 },
                new() { Name = "Limits", Type = EIPTypeString.INT, ByteOffset = 136, Dimensions = [2] },
                new() { Name = "Pairs", ByteOffset = 140, Dimensions = [1], StructureDefinition = Pair() }
            ]
        };

        private static EIPStructureDefinition Pair() => new()
        {
            TypeName = "Pair",
            Size = 4,
            Fields =
            [
                new() { Name = "A", Type = EIPTypeString.INT, ByteOffset = 0 },
                new() { Name = "B", Type = EIPTypeString.WORD, ByteOffset = 2 }
            ]
        };

        private static byte[] AllTypesData()
        {
            byte[] data = new byte[144];
            data[0] = 0b1000_0010;
            data[1] = 0xFF;
            data[2] = 200;
            data[3] = 0x5A;
            BitConverter.GetBytes((short)-300).CopyTo(data, 4);
            BitConverter.GetBytes((ushort)60000).CopyTo(data, 6);
            BitConverter.GetBytes(-70000).CopyTo(data, 8);
            BitConverter.GetBytes(4000000000u).CopyTo(data, 12);
            BitConverter.GetBytes(-9000000000L).CopyTo(data, 16);
            BitConverter.GetBytes(18000000000000000000ul).CopyTo(data, 24);
            BitConverter.GetBytes(1.25f).CopyTo(data, 32);
            BitConverter.GetBytes(-2.5).CopyTo(data, 40);
            BitConverter.GetBytes(5).CopyTo(data, 48);
            Encoding.ASCII.GetBytes("Hello").CopyTo(data, 52);
            BitConverter.GetBytes((short)11).CopyTo(data, 136);
            BitConverter.GetBytes((short)-12).CopyTo(data, 138);
            BitConverter.GetBytes((short)13).CopyTo(data, 140);
            BitConverter.GetBytes((ushort)14).CopyTo(data, 142);
            return data;
        }

        /// <summary>The OPC UA binary body of an AllTypes value, fields in definition order.</summary>
        private static byte[] AllTypesBody(bool flag, string text)
        {
            using MemoryStream body = new();
            using BinaryWriter writer = new(body);
            writer.Write(flag);
            writer.Write((sbyte)-3);
            writer.Write((byte)4);
            writer.Write((byte)5);
            writer.Write((short)-6);
            writer.Write((ushort)7);
            writer.Write(-8);
            writer.Write(9u);
            writer.Write(-10L);
            writer.Write(11ul);
            writer.Write(12.5f);
            writer.Write(13.25);
            writer.Write(text.Length);
            writer.Write(Encoding.ASCII.GetBytes(text));
            writer.Write(2);
            writer.Write((short)14);
            writer.Write((short)15);
            writer.Write(1);
            writer.Write((short)16);
            writer.Write((ushort)17);
            writer.Flush();
            return body.ToArray();
        }

        [Fact]
        public async Task Every_atomic_type_is_read_and_written()
        {
            (string Name, byte Code, EIPTypeString Type, byte[] Data, object Value, object Written, byte[] Expected)[] cases =
            [
                ("Flag", 0xC1, EIPTypeString.BOOL, [1], true, false, [0]),
                ("Small", 0xC2, EIPTypeString.SINT, [0xFE], (sbyte)-2, (sbyte)-5, [0xFB]),
                ("Short", 0xC3, EIPTypeString.INT, [0x18, 0xFC], (short)-1000, (short)1000, [0xE8, 0x03]),
                ("Counter", 0xC4, EIPTypeString.DINT, BitConverter.GetBytes(42), 42, 43, BitConverter.GetBytes(43)),
                ("Big", 0xC5, EIPTypeString.LINT, BitConverter.GetBytes(-5L), -5L, 6L, BitConverter.GetBytes(6L)),
                ("Octet", 0xC6, EIPTypeString.USINT, [7], (byte)7, (byte)8, [8]),
                ("Word16", 0xC7, EIPTypeString.UINT, BitConverter.GetBytes((ushort)65000), (ushort)65000, (ushort)9, BitConverter.GetBytes((ushort)9)),
                ("Word32", 0xC8, EIPTypeString.UDINT, BitConverter.GetBytes(7u), 7u, 10u, BitConverter.GetBytes(10u)),
                ("Word64", 0xC9, EIPTypeString.ULINT, BitConverter.GetBytes(7ul), 7ul, 11ul, BitConverter.GetBytes(11ul)),
                ("Speed", 0xCA, EIPTypeString.REAL, BitConverter.GetBytes(1.5f), 1.5f, 2.5f, BitConverter.GetBytes(2.5f)),
                ("Precise", 0xCB, EIPTypeString.LREAL, BitConverter.GetBytes(2.5), 2.5, 3.5, BitConverter.GetBytes(3.5)),
                ("Bits8", 0xD1, EIPTypeString.BYTE, [1], (byte)1, (byte)2, [2]),
                ("Bits16", 0xD2, EIPTypeString.WORD, [1, 0], (ushort)1, (ushort)3, [3, 0]),
                ("Bits32", 0xD3, EIPTypeString.DWORD, [1, 0, 0, 0], 1u, 4u, [4, 0, 0, 0]),
                ("Bits64", 0xD4, EIPTypeString.LWORD, BitConverter.GetBytes(1ul), 1ul, 5ul, BitConverter.GetBytes(5ul))
            ];

            RockwellAsset asset = await ConnectAsync();
            foreach (var c in cases)
            {
                _plc.AddAtomic(c.Name, c.Code, c.Data);
                AssetTag tag = Register(asset, Form(c.Name, c.Type));

                Assert.Equal(c.Value, await asset.ReadAsync(tag));
                await asset.WriteAsync(tag, c.Written);
                Assert.Equal(c.Expected, _plc.DataOf(c.Name));
            }

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task A_string_a_scaled_value_and_a_value_at_an_offset_are_converted()
        {
            _plc.AddString("Name", "Mixer");
            _plc.AddAtomic("Raw", 0xC4, BitConverter.GetBytes(10));
            _plc.AddAtomic("Pair", 0xC5, [1, 0, 0, 0, 2, 0, 0, 0]);
            RockwellAsset asset = await ConnectAsync();

            AssetTag name = Register(asset, Form("Name", EIPTypeString.STRING));
            Assert.Equal("Mixer", await asset.ReadAsync(name));
            await asset.WriteAsync(name, "Oven");
            Assert.Equal("Oven", RockwellAsset.ExtractPlcString(_plc.DataOf("Name"), 0));

            EIPForm scaled = Form("Raw", EIPTypeString.DINT);
            scaled.Scale = 0.5;
            scaled.Offset = 1;
            AssetTag raw = Register(asset, scaled);
            Assert.Equal(6.0, await asset.ReadAsync(raw));
            await asset.WriteAsync(raw, 11.0);
            Assert.Equal(20, BitConverter.ToInt32(_plc.DataOf("Raw")));

            AssetTag second = Register(asset, Form("Pair?offset=4", EIPTypeString.DINT));
            Assert.Equal(2, await asset.ReadAsync(second));
            await asset.WriteAsync(second, 7);
            Assert.Equal(new byte[] { 1, 0, 0, 0, 7, 0, 0, 0 }, _plc.DataOf("Pair"));

            AssetTag beyond = Register(asset, Form("Pair?offset=6", EIPTypeString.DINT));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => asset.ReadAsync(beyond));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => asset.WriteAsync(beyond, 1));
        }

        [Fact]
        public async Task A_bit_of_a_dint_is_read_and_written_alone()
        {
            _plc.AddAtomic("Status", 0xC4, [0b0000_1000, 0, 0, 0x80]);
            RockwellAsset asset = await ConnectAsync();

            AssetTag bit3 = Register(asset, Form("Status.3", EIPTypeString.BOOL));
            AssetTag bit0 = Register(asset, Form("Status.0", EIPTypeString.BOOL));
            Assert.Equal(true, await asset.ReadAsync(bit3));
            Assert.Equal(false, await asset.ReadAsync(bit0));

            await asset.WriteAsync(bit0, true);
            await asset.WriteAsync(bit3, false);

            Assert.Equal(new byte[] { 0b0000_0001, 0, 0, 0x80 }, _plc.DataOf("Status"));
            Assert.Contains((byte)0x4E, _plc.Services);
        }

        [Fact]
        public async Task Arrays_are_read_and_written_element_by_element()
        {
            _plc.AddAtomic("Levels", 0xCA, new byte[16], 4);
            _plc.AddAtomic("Counts", 0xC4, Enumerable.Range(1, 100).SelectMany(BitConverter.GetBytes).ToArray(), 100);
            RockwellAsset asset = await ConnectAsync();

            AssetTag levels = Register(asset, Form("Levels", EIPTypeString.REAL, 4));
            await asset.WriteAsync(levels, new[] { 1.5f, 2.5f, 3.5f, 4.5f });
            Assert.Equal(new[] { 1.5f, 2.5f, 3.5f, 4.5f }, await asset.ReadAsync(levels));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(levels, new[] { 1.0f }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(levels, "1,2,3,4"));

            // 400 bytes travel in fragments; a scaled array is converted to double.
            EIPForm scaled = Form("Counts", EIPTypeString.DINT, 10, 10);
            scaled.Scale = 2;
            AssetTag counts = Register(asset, scaled);
            double[] values = Assert.IsType<double[]>(await asset.ReadAsync(counts));
            Assert.Equal(200.0, values[99]);
            await asset.WriteAsync(counts, Enumerable.Range(0, 100).Select(i => (object)(i * 4.0)).ToList());
            Assert.Equal(198, BitConverter.ToInt32(_plc.DataOf("Counts"), 396));
            Assert.Contains((byte)0x52, _plc.Services);
        }

        [Fact]
        public async Task A_structure_is_decoded_into_its_fields_and_written_from_its_binary_body()
        {
            _plc.AddStructure("Mixed", 0x200, AllTypesData());
            RockwellAsset asset = await ConnectAsync();
            EIPForm form = Form("Mixed");
            form.StructureDefinition = AllTypes();
            AssetTag tag = Register(asset, form);

            Dictionary<string, object> fields = Assert.IsType<Dictionary<string, object>>(await asset.ReadAsync(tag));
            Assert.Equal(true, fields["Flag"]);
            Assert.Equal((sbyte)-1, fields["Small"]);
            Assert.Equal((byte)200, fields["Octet"]);
            Assert.Equal((byte)0x5A, fields["Bits8"]);
            Assert.Equal((short)-300, fields["Short"]);
            Assert.Equal((ushort)60000, fields["Word16"]);
            Assert.Equal(-70000, fields["Counter"]);
            Assert.Equal(4000000000u, fields["Word32"]);
            Assert.Equal(-9000000000L, fields["Big"]);
            Assert.Equal(18000000000000000000ul, fields["Word64"]);
            Assert.Equal(1.25f, fields["Speed"]);
            Assert.Equal(-2.5, fields["Precise"]);
            Assert.Equal("Hello", fields["Text"]);
            Assert.Equal(new short[] { 11, -12 }, fields["Limits"]);
            Dictionary<string, object> pair = Assert.Single(Assert.IsType<Dictionary<string, object>[]>(fields["Pairs"]));
            Assert.Equal((short)13, pair["A"]);
            Assert.Equal((ushort)14, pair["B"]);

            await asset.WriteAsync(tag, new ExtensionObject(new NodeId("AllTypesType", 2), new ByteString(AllTypesBody(false, "Bye"))));

            byte[] data = _plc.DataOf("Mixed");
            Assert.Equal(0b1000_0000, data[0]);
            Assert.Equal(0xFD, data[1]);
            Assert.Equal(4, data[2]);
            Assert.Equal(5, data[3]);
            Assert.Equal(-6, BitConverter.ToInt16(data, 4));
            Assert.Equal(7, BitConverter.ToUInt16(data, 6));
            Assert.Equal(-8, BitConverter.ToInt32(data, 8));
            Assert.Equal(9u, BitConverter.ToUInt32(data, 12));
            Assert.Equal(-10L, BitConverter.ToInt64(data, 16));
            Assert.Equal(11ul, BitConverter.ToUInt64(data, 24));
            Assert.Equal(12.5f, BitConverter.ToSingle(data, 32));
            Assert.Equal(13.25, BitConverter.ToDouble(data, 40));
            Assert.Equal("Bye", RockwellAsset.ExtractPlcString(data, 48));
            Assert.Equal(15, BitConverter.ToInt16(data, 138));
            Assert.Equal(17, BitConverter.ToUInt16(data, 142));

            await asset.WriteAsync(tag, new ExtensionObject(new NodeId("AllTypesType", 2), new ByteString(AllTypesBody(true, string.Empty))));
            Assert.Equal(0b1000_0010, _plc.DataOf("Mixed")[0]);
        }

        [Fact]
        public async Task An_array_member_of_the_wrong_length_is_rejected()
        {
            _plc.AddStructure("Mixed", 0x200, AllTypesData());
            RockwellAsset asset = await ConnectAsync();
            EIPForm form = Form("Mixed");
            form.StructureDefinition = AllTypes();
            AssetTag tag = Register(asset, form);

            byte[] body = AllTypesBody(true, "x");
            // The Limits count follows 44 bytes of scalars and the one-character string.
            BitConverter.GetBytes(3).CopyTo(body, 49);
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new ExtensionObject(new NodeId("AllTypesType", 2), new ByteString(body))));

            // A structure array member needs the stride of its element.
            form.StructureDefinition.Fields[^1].StructureDefinition.Size = null;
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new ExtensionObject(new NodeId("AllTypesType", 2), new ByteString(AllTypesBody(true, "x")))));
        }

        [Fact]
        public async Task An_array_of_structures_is_read_and_written_per_element()
        {
            byte[] data = new byte[12];
            BitConverter.GetBytes((short)1).CopyTo(data, 0);
            BitConverter.GetBytes((short)2).CopyTo(data, 6);
            _plc.AddStructure("Pairs", 0x201, data, 2);
            RockwellAsset asset = await ConnectAsync();
            EIPForm form = Form("Pairs", null, 2);
            form.StructureDefinition = Pair();
            form.StructureDefinition.Size = 6;
            AssetTag tag = Register(asset, form);

            Dictionary<string, object>[] pairs = Assert.IsType<Dictionary<string, object>[]>(await asset.ReadAsync(tag));
            Assert.Equal((short)2, pairs[1]["A"]);

            byte[] first = [3, 0, 4, 0];
            ExtensionObject second = new(new NodeId("PairType", 2), new ByteString(new byte[] { 5, 0, 6, 0 }));
            await asset.WriteAsync(tag, new List<object> { first, second });
            Assert.Equal(new byte[] { 3, 0, 4, 0, 0, 0, 5, 0, 6, 0, 0, 0 }, _plc.DataOf("Pairs"));

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new List<object> { first }));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new byte[8]));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, new List<object> { first, "no structure" }));
        }

        [Fact]
        public async Task A_tag_without_a_form_reads_raw_bytes_and_cannot_be_written()
        {
            _plc.AddStructure("Opaque", 0x202, [1, 2, 3, 4]);
            RockwellAsset asset = await ConnectAsync();

            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await asset.ReadAsync(Tag("Opaque")));
            await Assert.ThrowsAsync<NotSupportedException>(() => asset.WriteAsync(Tag("Opaque"), new byte[4]));
            Assert.Null(await asset.ReadAsync(Tag("./Cxn:Standard:fc7fc958")));
            await Assert.ThrowsAsync<LibPlcTagException>(() => asset.ReadAsync(Register(asset, Form("Missing", EIPTypeString.DINT))));

            AssetActionResult result = await asset.ExecuteActionAsync(null, []);
            Assert.Null(result.Status);
            Assert.Null(result.Outputs);
        }

        [Fact]
        public async Task A_host_and_port_connect_with_the_default_route()
        {
            _plc.AddAtomic("Counter", 0xC4, BitConverter.GetBytes(42));
            await using RockwellAsset asset = new();

            await asset.ConnectAsync("127.0.0.1", _plc.Port);

            Assert.True(asset.IsConnected);
            Assert.Equal("127.0.0.1:" + _plc.Port, asset.GetRemoteEndpoint());
            Assert.Equal("1,0", asset.RoutePath);
            Assert.Equal(42, await asset.ReadAsync(Register(asset, Form("Counter", EIPTypeString.DINT))));

            RockwellAsset byUri = new();
            await byUri.ConnectAsync(_plc.BaseUri, 0);
            Assert.True(byUri.IsConnected);
            Assert.Equal(EIPController.ControlLogix, byUri.Controller);
        }

        [Fact]
        public async Task A_controller_whose_tag_list_cannot_be_read_stays_disconnected()
        {
            _plc.ListingErrors[string.Empty] = 0x08;
            RockwellAsset asset = new();

            await asset.ConnectAsync(_plc.BaseUri, 0);

            Assert.False(asset.IsConnected);
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadManyAsync([Tag("Counter")]));
        }

        [Fact]
        public async Task A_batch_reads_each_controller_tag_once_and_fails_only_the_broken_ones()
        {
            _plc.AddAtomic("Block", 0xC4, [1, 0, 0, 0, 2, 0, 0, 0], 2);
            _plc.AddAtomic("Speed", 0xCA, BitConverter.GetBytes(1.5f));
            _plc.AddAtomic("Status", 0xC4, [0b100, 0, 0, 0]);
            RockwellAsset asset = await ConnectAsync();
            AssetTag first = Register(asset, Form("Block?offset=0", EIPTypeString.DINT));
            AssetTag second = Register(asset, Form("Block?offset=4", EIPTypeString.DINT));
            AssetTag beyond = Register(asset, Form("Block?offset=8", EIPTypeString.DINT));
            AssetTag speed = Register(asset, Form("Speed", EIPTypeString.REAL));
            AssetTag bit = Register(asset, Form("Status.2", EIPTypeString.BOOL));
            AssetTag missing = Register(asset, Form("Missing", EIPTypeString.DINT));

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync([first, second, beyond, speed, bit, missing, Tag("Cxn:1:Main"), null]);

            Assert.Equal(1, results[0].Value);
            Assert.Equal(2, results[1].Value);
            Assert.IsType<ArgumentOutOfRangeException>(results[2].Error);
            Assert.Equal(1.5f, results[3].Value);
            Assert.Equal(true, results[4].Value);
            Assert.IsType<LibPlcTagException>(results[5].Error);
            Assert.True(results[6].IsSuccess);
            Assert.Null(results[6].Value);
            Assert.IsType<ArgumentNullException>(results[7].Error);
            Assert.True(asset.IsConnected);

            // The cached tags are read again; the failed one was dropped and is recreated.
            int reads = _plc.Services.Count(s => s == 0x52 || s == 0x4C);
            results = await asset.ReadManyAsync([first, missing]);
            Assert.Equal(1, results[0].Value);
            Assert.False(results[1].IsSuccess);
            Assert.True(_plc.Services.Count(s => s == 0x52 || s == 0x4C) > reads);

            await asset.DisposeAsync();
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task A_batch_writes_each_controller_tag_once_with_only_the_good_values()
        {
            _plc.AddAtomic("Block", 0xC4, new byte[8], 2);
            _plc.AddAtomic("Speed", 0xCA, BitConverter.GetBytes(1.5f));
            RockwellAsset asset = await ConnectAsync();
            AssetTag first = Register(asset, Form("Block?offset=0", EIPTypeString.DINT));
            AssetTag second = Register(asset, Form("Block?offset=4", EIPTypeString.DINT));
            AssetTag speed = Register(asset, Form("Speed", EIPTypeString.REAL));
            AssetTag missing = Register(asset, Form("Missing", EIPTypeString.DINT));

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(
                [first, second, first, speed, missing, Tag("Cxn:1:Main")],
                [5, "not a number", 6, null, 1, 1]);

            Assert.True(results[0].IsSuccess);
            Assert.IsType<FormatException>(results[1].Error);
            Assert.True(results[2].IsSuccess);
            Assert.IsType<ArgumentNullException>(results[3].Error);
            Assert.IsType<LibPlcTagException>(results[4].Error);
            Assert.IsType<NotSupportedException>(results[5].Error);
            Assert.Equal(new byte[] { 6, 0, 0, 0, 0, 0, 0, 0 }, _plc.DataOf("Block"));
            Assert.Equal(1.5f, BitConverter.ToSingle(_plc.DataOf("Speed")));

            results = await asset.WriteManyAsync([second, speed], [7, 2.5f]);
            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(new byte[] { 6, 0, 0, 0, 7, 0, 0, 0 }, _plc.DataOf("Block"));
            Assert.Equal(2.5f, BitConverter.ToSingle(_plc.DataOf("Speed")));

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteManyAsync([first], [1, 2]));
        }

        [Fact]
        public async Task An_unreachable_controller_fails_the_whole_batch_and_disconnects()
        {
            _plc.AddAtomic("Counter", 0xC4, BitConverter.GetBytes(42));
            RockwellAsset asset = await ConnectAsync();
            EIPForm form = Form("Counter", EIPTypeString.DINT);
            form.Timeout = 300;
            AssetTag tag = Register(asset, form);
            _plc.Dispose();

            await Assert.ThrowsAsync<IOException>(() => asset.ReadManyAsync([tag]));
            Assert.False(asset.IsConnected);
        }

        [Theory]
        [InlineData(EIPController.ControlLogix, PlcType.ControlLogix)]
        [InlineData(EIPController.CompactLogix, PlcType.ControlLogix)]
        [InlineData(EIPController.Micro800, PlcType.Micro800)]
        [InlineData(EIPController.MicroLogix, PlcType.MicroLogix)]
        [InlineData(EIPController.SLC500, PlcType.Slc500)]
        [InlineData(EIPController.PLC5, PlcType.Plc5)]
        [InlineData(EIPController.Omron, PlcType.Omron)]
        public void Each_controller_family_maps_to_its_libplctag_type(EIPController controller, PlcType plcType)
        {
            Assert.Equal(plcType, RockwellAsset.ToPlcType(controller));
        }

        [Theory]
        [InlineData("Status.3", EIPController.ControlLogix, true)]
        [InlineData("Recipe.Speed", EIPController.ControlLogix, false)]
        [InlineData("Status.", EIPController.ControlLogix, false)]
        [InlineData("Status", EIPController.ControlLogix, false)]
        [InlineData("", EIPController.ControlLogix, false)]
        [InlineData("B3:0/3", EIPController.SLC500, true)]
        [InlineData("N7:0", EIPController.MicroLogix, false)]
        public void A_bit_path_is_recognised_per_address_grammar(string path, EIPController controller, bool isBit)
        {
            Assert.Equal(isBit, RockwellAsset.IsBitPath(path, controller));
        }

        [Fact]
        public void The_buffer_helpers_reject_what_does_not_fit()
        {
            EIPStructureDefinition unsized = Pair();
            unsized.Size = null;

            Assert.Equal(4, RockwellAsset.StructureStride(unsized, 12, 4, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => RockwellAsset.StructureStride(unsized, 11, 0, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => RockwellAsset.StructureStride(unsized, 8, 0, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => RockwellAsset.DecodeStructureArray(new byte[8], 0, 3, Pair()));
            Assert.Equal(2, RockwellAsset.DecodeStructureArray(new byte[8], 0, 2, unsized).Length);

            Assert.Throws<ArgumentOutOfRangeException>(() => RockwellAsset.DecodeArray(new byte[4], 0, EIPTypeString.DINT, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => RockwellAsset.DecodeArray(new byte[4], -1, EIPTypeString.SINT, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => RockwellAsset.EncodeArray(new byte[4], 0, EIPTypeString.DINT, 2, new[] { 1, 2 }));
            Assert.Throws<ArgumentException>(() => RockwellAsset.EncodeArray(new byte[4], 0, EIPTypeString.DINT, 1, null));
            Assert.Throws<NotSupportedException>(() => RockwellAsset.EncodeArray(new byte[4], 0, EIPTypeString.STRING, 1, new[] { "a" }));

            Assert.Equal(string.Empty, RockwellAsset.ExtractPlcString(new byte[3], 0));
            Assert.Equal(string.Empty, RockwellAsset.ExtractPlcString([9, 0, 0, 0, 65], 0));
            Assert.Equal(string.Empty, RockwellAsset.ExtractPlcString([0, 0, 0, 0], 0));

            // A field beyond the buffer or without a type decodes as null.
            EIPStructureDefinition outside = new()
            {
                TypeName = "Outside",
                Fields = [new() { Name = "Far", Type = EIPTypeString.LREAL, ByteOffset = 4 }, new() { Name = "Untyped" }]
            };
            Dictionary<string, object> fields = RockwellAsset.DecodeUdtFields(new byte[8], 0, outside);
            Assert.Null(fields["Far"]);
            Assert.Null(fields["Untyped"]);
        }

        [Fact]
        public void Every_element_type_is_encoded_and_decoded_back()
        {
            (EIPTypeString Type, object[] Values)[] cases =
            [
                (EIPTypeString.BOOL, [true, false]),
                (EIPTypeString.SINT, [(sbyte)-1, (sbyte)2]),
                (EIPTypeString.USINT, [(byte)1, (byte)2]),
                (EIPTypeString.BYTE, [(byte)3, (byte)4]),
                (EIPTypeString.INT, [(short)-1, (short)2]),
                (EIPTypeString.UINT, [(ushort)1, (ushort)2]),
                (EIPTypeString.WORD, [(ushort)3, (ushort)4]),
                (EIPTypeString.DINT, [-1, 2]),
                (EIPTypeString.UDINT, [1u, 2u]),
                (EIPTypeString.DWORD, [3u, 4u]),
                (EIPTypeString.LINT, [-1L, 2L]),
                (EIPTypeString.ULINT, [1ul, 2ul]),
                (EIPTypeString.LWORD, [3ul, 4ul]),
                (EIPTypeString.REAL, [1.5f, 2.5f]),
                (EIPTypeString.LREAL, [1.5, 2.5])
            ];

            foreach ((EIPTypeString type, object[] values) in cases)
            {
                byte[] buffer = new byte[16];
                if (type == EIPTypeString.BOOL)
                {
                    Assert.Throws<NotSupportedException>(() => RockwellAsset.EncodeArray(buffer, 0, type, 2, values));
                    buffer[0] = 1;
                }
                else
                {
                    RockwellAsset.EncodeArray(buffer, 0, type, 2, values);
                }

                Assert.Equal(values, RockwellAsset.DecodeArray(buffer, 0, type, 2).Cast<object>());
            }
        }
    }
}
