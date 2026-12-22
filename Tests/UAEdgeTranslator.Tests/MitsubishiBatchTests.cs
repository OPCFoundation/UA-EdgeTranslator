namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// Batched access of the Mitsubishi driver: Multiple Block Batch Read, Multiple Block Batch Write and
    /// Random Write in bit units, their limits, and the fallback to Batch Read and Batch Write.
    /// </summary>
    public partial class MitsubishiAssetTests
    {
        [Fact]
        public void Binary_multiple_block_read_lists_word_blocks_then_bit_blocks()
        {
            byte[] frame = McFrames.BuildMultiBlockRead(new McSettings(), Route(), 0, 0x0010, [new McBlock(Device("D"), 100, 2)], [new McBlock(Device("M"), 0, 1)]);

            Assert.Equal(Bytes("50 00 00 FF FF 03 00 14 00 10 00 06 04 00 00 01 01 64 00 00 A8 02 00 00 00 00 90 01 00"), frame);
        }

        [Fact]
        public void Binary_multiple_block_write_follows_each_block_with_its_words()
        {
            byte[] frame = McFrames.BuildMultiBlockWrite(
                new McSettings(), Route(), 0, 0x0010, [new McBlock(Device("D"), 100, 2)], [[0x1234, 0xABCD]], [new McBlock(Device("M"), 16, 1)], [[0x0005]]);

            Assert.Equal(Bytes("50 00 00 FF FF 03 00 1A 00 10 00 06 14 00 00 01 01 64 00 00 A8 02 00 34 12 CD AB 10 00 00 90 01 00 05 00"), frame);
        }

        [Fact]
        public void Binary_random_write_in_bit_units_sets_and_resets_each_bit()
        {
            byte[] frame = McFrames.BuildRandomBitWrite(new McSettings(), Route(), 0, 0x0010, [new McBitPoint(Device("M"), 5, true), new McBitPoint(Device("Y"), 0x1F, false)]);

            Assert.Equal(Bytes("50 00 00 FF FF 03 00 11 00 10 00 02 14 01 00 02 05 00 00 90 01 1F 00 00 9D 00"), frame);
        }

        [Fact]
        public void Ascii_multiple_block_and_random_requests()
        {
            McSettings settings = Settings("3E", "ascii");

            Assert.Equal(
                "500000FF03FF0000280010040600000101D*0001000002M*0000000001",
                Encoding.ASCII.GetString(McFrames.BuildMultiBlockRead(settings, Route(), 0, 0x0010, [new McBlock(Device("D"), 100, 2)], [new McBlock(Device("M"), 0, 1)])));
            Assert.Equal(
                "500000FF03FF0000240010140600000100D*00010000021234ABCD",
                Encoding.ASCII.GetString(McFrames.BuildMultiBlockWrite(settings, Route(), 0, 0x0010, [new McBlock(Device("D"), 100, 2)], [[0x1234, 0xABCD]], [], [])));
            Assert.Equal(
                "500000FF03FF000022001014020001" + "02M*00000501Y*00001F00",
                Encoding.ASCII.GetString(McFrames.BuildRandomBitWrite(settings, Route(), 0, 0x0010, [new McBitPoint(Device("M"), 5, true), new McBitPoint(Device("Y"), 0x1F, false)])));
        }

        [Fact]
        public void A_block_needs_one_word_per_point_to_write()
        {
            Assert.Throws<ArgumentException>(() => McFrames.BuildMultiBlockWrite(
                new McSettings(), Route(), 0, 0x0010, [new McBlock(Device("D"), 100, 2)], [[0x1234]], [], []));
        }

        [Theory]
        [InlineData("3E", "binary", "Q")]
        [InlineData("4E", "binary", "iQ-R")]
        [InlineData("3E", "ascii", "Q")]
        [InlineData("3E", "ascii", "iQ-F")]
        [InlineData("3E", "asciiOctal", "iQ-F")]
        [InlineData("3E", "binary", "QnA")]
        public async Task A_batch_is_read_with_one_multiple_block_request(string frame, string dataCode, string series)
        {
            FakeMcPlc plc = new(Settings(frame, dataCode, series));
            plc.SetWords("D", 100, 0xFFF9);
            plc.SetWords("D", 200, 0x5678, 0x1234);
            plc.SetWords("D", 300, 1, 2, 3);
            plc.SetWords("W", 0x1A, 0xBEEF);
            plc.SetWords("M", 32, 0xA5A5);
            plc.Bits[("M", 3)] = true;
            plc.Bits[("M", 21)] = true;
            plc.Bits[("Y", 17)] = true;
            await using MitsubishiAsset asset = new(plc.Client());

            AssetTag[] tags =
            [
                Tag("D100:INT"),
                Tag("M3:BOOL"),
                Tag("D200:DINT"),
                Tag("M5:BOOL"),
                Tag("M20:BOOL", """{"mcv:elementCount":3}"""),
                Tag("D300:INT", """{"mcv:elementCount":3}"""),
                Tag(series == "Q" ? "W1A:WORD" : "D400:WORD"),
                Tag("M32:WORD"),
                Tag(series == "iQ-F" ? "Y21:BOOL" : "Y11:BOOL")
            ];

            List<object> expected = [];
            foreach (AssetTag tag in tags)
            {
                expected.Add(await asset.ReadAsync(tag));
            }

            plc.Requests.Clear();
            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

            Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));
            Assert.Equal(JsonConvert.SerializeObject(expected), JsonConvert.SerializeObject(results.Select(r => r.Value)));
            Assert.Equal((short)-7, results[0].Value);
            Assert.Equal(true, results[1].Value);
            Assert.Equal(0x12345678, results[2].Value);
            Assert.Equal(false, results[3].Value);
            Assert.Equal(new[] { false, true, false }, (bool[])results[4].Value);
            Assert.Equal(true, results[8].Value);

            McRequest request = Assert.Single(plc.Requests);
            Assert.Equal(McCommands.MultipleBlockRead, request.Command);

            // M3 and M5 share the 16 bits from M0, M20 to M22 are read with those from M16, Y11 (or Y21 in octal) with those from Y10
            Assert.Contains((McCommands.MultipleBlockRead, "M", 0u, 1), plc.Blocks);
            Assert.Contains((McCommands.MultipleBlockRead, "M", 16u, 1), plc.Blocks);
            Assert.Contains((McCommands.MultipleBlockRead, "Y", 16u, 1), plc.Blocks);
            Assert.Contains((McCommands.MultipleBlockRead, "D", 200u, 2), plc.Blocks);
            Assert.Contains((McCommands.MultipleBlockRead, "D", 300u, 3), plc.Blocks);
            Assert.Equal(8, plc.Blocks.Count);
        }

        [Theory]
        [InlineData("binary")]
        [InlineData("ascii")]
        public async Task A_batch_is_written_with_multiple_block_write_and_random_bit_write(string dataCode)
        {
            FakeMcPlc plc = new(Settings("4E", dataCode));
            plc.Bits[("M", 11)] = true;
            await using MitsubishiAsset asset = new(plc.Client());

            AssetTag[] tags =
            [
                Tag("D100:INT"),
                Tag("M5:BOOL"),
                Tag("D200:DINT"),
                Tag("M10:BOOL", """{"mcv:elementCount":3}"""),
                Tag("M32:WORD"),
                Tag("Y1F:BOOL"),
                Tag("D300:INT", """{"mcv:elementCount":3}""")
            ];
            object[] values = [(short)-7, true, 0x12345678, new[] { true, false, true }, (ushort)0xA5A5, true, new short[] { 1, 2, 3 }];

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(tags, values);

            Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));
            Assert.Equal(new[] { McCommands.MultipleBlockWrite, McCommands.RandomWrite }, plc.Requests.Select(r => r.Command).ToArray());
            Assert.Equal(new ushort[] { 0xFFF9 }, plc.GetWords("D", 100, 1));
            Assert.Equal(new ushort[] { 0x5678, 0x1234 }, plc.GetWords("D", 200, 2));
            Assert.Equal(new ushort[] { 1, 2, 3 }, plc.GetWords("D", 300, 3));
            Assert.Equal(new ushort[] { 0xA5A5 }, plc.GetWords("M", 32, 1));
            Assert.True(plc.Bits[("M", 5)]);
            Assert.True(plc.Bits[("M", 10)]);
            Assert.False(plc.Bits[("M", 11)]);
            Assert.True(plc.Bits[("M", 12)]);
            Assert.True(plc.Bits[("Y", 0x1F)]);
            Assert.Equal(5, plc.Blocks.Count(b => b.Command == McCommands.RandomWrite));
        }

        [Fact]
        public async Task Structures_and_timer_contacts_are_transferred_one_by_one()
        {
            FakeMcPlc plc = new();
            plc.Bits[("TS", 4)] = true;
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag structure = StructureTag("./D2000");
            AssetTag contact = Tag("TS4:BOOL");
            AssetTag word = Tag("D100:INT");

            IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync([structure, contact, word]);

            Assert.All(read, r => Assert.True(r.IsSuccess, r.Error?.Message));
            Assert.Equal(true, read[1].Value);
            Assert.Equal(new[] { McCommands.MultipleBlockRead, McCommands.BatchRead }, plc.Requests.Select(r => r.Command).ToArray());
            Assert.Equal("TS", plc.Requests[1].Device);

            plc.Requests.Clear();
            IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync([word, contact, structure], [(short)1, false, read[0].Value]);

            Assert.All(written, r => Assert.True(r.IsSuccess, r.Error?.Message));
            Assert.False(plc.Bits[("TS", 4)]);
            Assert.Equal(
                new[] { McCommands.MultipleBlockWrite, McCommands.BatchWrite, McCommands.BatchRead, McCommands.BatchWrite },
                plc.Requests.Select(r => r.Command).ToArray());
        }

        [Fact]
        public async Task Batches_are_split_at_the_limits_of_the_commands()
        {
            FakeMcPlc plc = new();
            await using MitsubishiAsset asset = new(plc.Client());

            AssetTag[] words = Enumerable.Range(0, 130).Select(i => Tag($"D{i * 2}:INT")).ToArray();
            IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync(words);
            Assert.All(read, r => Assert.True(r.IsSuccess));
            Assert.Equal(new[] { 120, 10 }, plc.Requests.Select(r => r.Points).ToArray());

            plc.Requests.Clear();
            AssetTag[] arrays = Enumerable.Range(0, 10).Select(i => Tag($"D{1000 + (i * 100)}:INT", """{"mcv:elementCount":100}""")).ToArray();
            object[] values = arrays.Select((_, i) => (object)Enumerable.Repeat((short)i, 100).ToArray()).ToArray();
            IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync(arrays, values);
            Assert.All(written, r => Assert.True(r.IsSuccess, r.Error?.Message));

            // a block of 100 points counts 104 against the 960 points of a write, so nine fit
            Assert.Equal(new[] { 9, 1 }, plc.Requests.Select(r => r.Points).ToArray());
            Assert.Equal(Enumerable.Repeat((ushort)9, 100).ToArray(), plc.GetWords("D", 1900, 100));

            plc.Requests.Clear();
            AssetTag[] bits = Enumerable.Range(0, 200).Select(i => Tag($"M{i}:BOOL")).ToArray();
            written = await asset.WriteManyAsync(bits, bits.Select(_ => (object)true).ToArray());
            Assert.All(written, r => Assert.True(r.IsSuccess));
            Assert.Equal(new[] { McCommands.MaxRandomBits, 200 - McCommands.MaxRandomBits }, plc.Requests.Select(r => r.Points).ToArray());
            Assert.All(Enumerable.Range(0, 200), i => Assert.True(plc.Bits[("M", (uint)i)]));
        }

        [Theory]
        [InlineData("binary")]
        [InlineData("ascii")]
        public async Task A_controller_without_the_multiple_block_commands_is_served_one_by_one(string dataCode)
        {
            FakeMcPlc plc = new(Settings("3E", dataCode));
            plc.RejectedCommands.Add(McCommands.MultipleBlockRead);
            plc.RejectedCommands.Add(McCommands.MultipleBlockWrite);
            plc.RejectedCommands.Add(McCommands.RandomWrite);
            plc.SetWords("D", 100, 11, 12);
            plc.Bits[("M", 7)] = true;
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag[] tags = [Tag("D100:INT"), Tag("M7:BOOL"), Tag("D101:INT")];

            IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync(tags);

            Assert.Equal(new object[] { (short)11, true, (short)12 }, read.Select(r => r.Value).ToArray());
            Assert.True(asset.BlockReadRefused);
            Assert.Equal(1, plc.Requests.Count(r => r.Command == McCommands.MultipleBlockRead));

            // the refusal is remembered: the next batch goes one by one at once
            plc.Requests.Clear();
            read = await asset.ReadManyAsync(tags);
            Assert.All(read, r => Assert.True(r.IsSuccess));
            Assert.All(plc.Requests, r => Assert.Equal(McCommands.BatchRead, r.Command));
            Assert.Equal(3, plc.Requests.Count);

            plc.Requests.Clear();
            IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync(tags, [(short)21, false, (short)22]);
            Assert.All(written, r => Assert.True(r.IsSuccess, r.Error?.Message));
            Assert.True(asset.BlockWriteRefused);
            Assert.True(asset.RandomWriteRefused);
            Assert.Equal(new ushort[] { 21, 22 }, plc.GetWords("D", 100, 2));
            Assert.False(plc.Bits[("M", 7)]);

            plc.Requests.Clear();
            await asset.WriteManyAsync(tags, [(short)31, true, (short)32]);
            Assert.All(plc.Requests, r => Assert.Equal(McCommands.BatchWrite, r.Command));
            Assert.Equal(3, plc.Requests.Count);
        }

        [Fact]
        public async Task A_rejected_device_fails_only_its_own_tag_and_is_read_alone_afterwards()
        {
            FakeMcPlc plc = new();
            plc.RejectedDevices.Add("R");
            plc.SetWords("D", 100, 1, 2);
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag[] tags = [Tag("D100:INT"), Tag("R5:INT"), Tag("D101:INT")];

            IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync(tags);

            Assert.Equal((short)1, read[0].Value);
            McProtocolException error = Assert.IsType<McProtocolException>(read[1].Error);
            Assert.Equal(0xC056, error.EndCode);
            Assert.Equal((short)2, read[2].Value);
            Assert.False(asset.BlockReadRefused);

            plc.Requests.Clear();
            plc.Blocks.Clear();
            read = await asset.ReadManyAsync(tags);

            Assert.False(read[1].IsSuccess);
            Assert.True(read[0].IsSuccess && read[2].IsSuccess);
            Assert.Equal(new[] { McCommands.MultipleBlockRead, McCommands.BatchRead }, plc.Requests.Select(r => r.Command).ToArray());
            Assert.DoesNotContain(plc.Blocks, b => b.Device == "R");
        }

        [Fact]
        public async Task A_value_the_device_cannot_hold_fails_alone_and_never_reaches_the_controller()
        {
            FakeMcPlc plc = new();
            plc.SetWords("D", 100, 5);
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag[] tags = [Tag("D100:INT"), Tag("D101:INT"), Tag("Q5:INT")];

            IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync(tags, [70000, (short)9, (short)1]);

            Assert.IsType<OverflowException>(written[0].Error);
            Assert.True(written[1].IsSuccess);
            Assert.IsType<ArgumentException>(written[2].Error);
            Assert.Equal(new ushort[] { 5, 9 }, plc.GetWords("D", 100, 2));
            (ushort Command, string Device, uint Number, int Points) block = Assert.Single(plc.Blocks);
            Assert.Equal((McCommands.MultipleBlockWrite, "D", 101u, 1), block);
        }

        [Fact]
        public async Task A_lost_connection_fails_the_whole_batch()
        {
            FakeMcPlc plc = new() { Silent = true };
            await using MitsubishiAsset asset = new(plc.Client());
            AssetTag[] tags = [Tag("D100:INT", """{"mcv:timeout":300}"""), Tag("M0:BOOL", """{"mcv:timeout":300}""")];

            await Assert.ThrowsAsync<TimeoutException>(() => asset.ReadManyAsync(tags));
            await Assert.ThrowsAsync<TimeoutException>(() => asset.WriteManyAsync(tags, [(short)1, true]));
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task A_batch_needs_a_connection_and_a_value_per_tag()
        {
            await using MitsubishiAsset asset = new();
            AssetTag[] tags = [Tag("D100:INT")];

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadManyAsync(tags));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteManyAsync(tags, [(short)1]));

            FakeMcPlc plc = new();
            await using MitsubishiAsset connected = new(plc.Client());
            await Assert.ThrowsAsync<ArgumentException>(() => connected.WriteManyAsync(tags, []));
            Assert.Empty(await connected.ReadManyAsync([]));
            Assert.Empty(plc.Requests);
        }
    }
}
