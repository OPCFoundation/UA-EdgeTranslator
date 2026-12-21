namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Opc.Ua.Edge.Translator.Tools;
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using Xunit;

    /// <summary>
    /// Structures and arrays of a Modbus form (<c>modv:structureDefinition</c>, <c>modv:elementCount</c>) are read and
    /// written as one block of registers. The tags come from the Thing Model UA-WoTGenerator generates for the M251
    /// driver test, so the layouts are the ones the controller uses: little-endian memory, whose first byte is the low
    /// byte of the first register.
    /// </summary>
    public sealed class ModbusStructureCodecTests
    {
        private static readonly string s_m251DriverTest = Path.Combine(AppContext.BaseDirectory, "TestData", "M251_EdgeTranslator.xml");
        private static readonly string s_controlExpert = Path.Combine(AppContext.BaseDirectory, "TestData", "Schneider_ControlExpert_Sample.xsy");

        private static AssetTag Tag(string sample, string property)
        {
            ThingDescription td = SchneiderImporterTests.Onboard(Assert.IsType<SchneiderImporter.Result>(SchneiderImporter.Import(sample)));
            return new ModbusTCPProtocolDriver().CreateTag(td, Assert.Single(td.Properties[property].Forms), td.Name, 255, property, null, null);
        }

        /// <summary>The wire bytes of controller memory whose first byte is the low byte of the first register.</summary>
        private static byte[] LittleEndianMemoryToWire(byte[] memory)
        {
            byte[] wire = new byte[memory.Length];
            for (int i = 0; i + 1 < memory.Length; i += 2)
            {
                wire[i] = memory[i + 1];
                wire[i + 1] = memory[i];
            }

            return wire;
        }

        /// <summary>An ST_Axis as the M251 stores it, with 0xAA in the padding bytes.</summary>
        private static byte[] AxisMemory(float position, float velocity, short torque, bool enabled, short state, uint moves, string name)
        {
            byte[] memory = Enumerable.Repeat((byte)0xAA, 32).ToArray();
            BinaryPrimitives.WriteSingleLittleEndian(memory.AsSpan(0), position);
            BinaryPrimitives.WriteSingleLittleEndian(memory.AsSpan(4), velocity);
            BinaryPrimitives.WriteInt16LittleEndian(memory.AsSpan(8), torque);
            memory[10] = enabled ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt16LittleEndian(memory.AsSpan(12), state);
            BinaryPrimitives.WriteUInt32LittleEndian(memory.AsSpan(16), moves);
            memory.AsSpan(20, 12).Clear();
            Encoding.Latin1.GetBytes(name).CopyTo(memory, 20);
            return memory;
        }

        [Fact]
        public void A_structure_is_decoded_from_the_memory_layout_of_the_controller()
        {
            AssetTag tag = Tag(s_m251DriverTest, "Axis_Command");
            byte[] wire = LittleEndianMemoryToWire(AxisMemory(1.5f, -2.25f, -300, true, 2, 123456, "Axis X"));

            Assert.True(ModbusStructureCodec.IsComposite(tag));
            Assert.Equal(16, ModbusStructureCodec.Quantity(tag));
            Assert.Null(ModbusStructureCodec.Validate(tag));
            Dictionary<string, object> axis = Assert.IsType<Dictionary<string, object>>(ModbusValueCodec.Decode(tag, wire));

            Assert.Equal(["Position", "Velocity", "Torque", "Enabled", "State", "Moves", "Name"], axis.Keys);
            Assert.Equal(1.5f, axis["Position"]);
            Assert.Equal(-2.25f, axis["Velocity"]);
            Assert.Equal((short)-300, axis["Torque"]);
            Assert.Equal(true, axis["Enabled"]);
            Assert.Equal((short)2, axis["State"]);
            Assert.Equal(123456u, axis["Moves"]);
            Assert.Equal("Axis X", axis["Name"]);
        }

        [Fact]
        public void A_write_of_some_fields_keeps_the_other_fields_and_the_padding()
        {
            AssetTag tag = Tag(s_m251DriverTest, "Axis_Command");
            byte[] current = LittleEndianMemoryToWire(AxisMemory(1.5f, -2.25f, -300, true, 2, 123456, "Axis X"));

            Assert.True(ModbusStructureCodec.NeedsCurrentValue(tag));
            byte[] written = ModbusValueCodec.Encode(tag, new Dictionary<string, object> { ["velocity"] = 5.0, ["Name"] = "Y" });

            Dictionary<string, object> alone = Assert.IsType<Dictionary<string, object>>(ModbusValueCodec.Decode(tag, written));
            Assert.Equal(32, written.Length);
            Assert.Equal(0f, alone["Position"]);
            Assert.Equal(5.0f, alone["Velocity"]);
            Assert.Equal("Y", alone["Name"]);
            byte[] merged = ModbusStructureCodec.Encode(tag, new Dictionary<string, object> { ["velocity"] = 5.0, ["Name"] = "Y" }, current);
            Assert.Equal(LittleEndianMemoryToWire(AxisMemory(1.5f, 5.0f, -300, true, 2, 123456, "Y")), merged);
        }

        [Fact]
        public void A_nested_structure_with_an_LREAL_and_an_array_field_round_trips()
        {
            AssetTag tag = Tag(s_m251DriverTest, "Cell");
            Dictionary<string, object> cell = new()
            {
                ["Alarm"] = true,
                ["Energy_kWh"] = 12.75,
                ["Axis"] = new Dictionary<string, object>
                {
                    ["Position"] = 100.5f, ["Velocity"] = 10f, ["Torque"] = 250, ["Enabled"] = true, ["State"] = 1, ["Moves"] = 3, ["Name"] = "Axis X"
                },
                ["Temperatures"] = new[] { 1500, 2000, 2500, 2000 }
            };

            byte[] wire = ModbusValueCodec.Encode(tag, cell);

            Assert.Equal(56, wire.Length);
            byte[] memory = LittleEndianMemoryToWire(wire);
            Assert.Equal(1, memory[0]);
            Assert.Equal(12.75, BinaryPrimitives.ReadDoubleLittleEndian(memory.AsSpan(8)));
            Assert.Equal(100.5f, BinaryPrimitives.ReadSingleLittleEndian(memory.AsSpan(16)));
            Assert.Equal("Axis X", Encoding.Latin1.GetString(memory, 36, 6));
            Assert.Equal(2500, BinaryPrimitives.ReadInt16LittleEndian(memory.AsSpan(52)));

            Dictionary<string, object> decoded = Assert.IsType<Dictionary<string, object>>(ModbusValueCodec.Decode(tag, wire));
            Assert.Equal(true, decoded["Alarm"]);
            Assert.Equal(12.75, decoded["Energy_kWh"]);
            Dictionary<string, object> axis = Assert.IsType<Dictionary<string, object>>(decoded["Axis"]);
            Assert.Equal(100.5f, axis["Position"]);
            Assert.Equal(3u, axis["Moves"]);
            Assert.Equal(new short[] { 1500, 2000, 2500, 2000 }, Assert.IsType<short[]>(decoded["Temperatures"]));
        }

        [Fact]
        public void An_array_of_structures_is_read_and_written_as_a_whole()
        {
            AssetTag tag = Tag(s_m251DriverTest, "Axes");
            byte[] memory = [.. AxisMemory(1f, 2f, 3, false, 0, 10, "AXIS_0"), .. AxisMemory(4f, 5f, 6, true, 1, 11, "AXIS_1"), .. AxisMemory(7f, 8f, 9, false, 2, 12, "AXIS_2")];

            Assert.Equal(48, ModbusStructureCodec.Quantity(tag));
            Dictionary<string, object>[] axes = Assert.IsType<Dictionary<string, object>[]>(ModbusValueCodec.Decode(tag, LittleEndianMemoryToWire(memory)));

            Assert.Equal(3, axes.Length);
            Assert.Equal(["AXIS_0", "AXIS_1", "AXIS_2"], axes.Select(a => a["Name"]));
            Assert.Equal(true, axes[1]["Enabled"]);
            Assert.Equal((short)2, axes[2]["State"]);

            byte[] written = ModbusStructureCodec.Encode(tag, axes, LittleEndianMemoryToWire(memory));
            Assert.Equal(LittleEndianMemoryToWire(memory), written);

            ArgumentException error = Assert.Throws<ArgumentException>(() => ModbusValueCodec.Encode(tag, axes.Take(2).ToArray()));
            Assert.Contains("only written as a whole", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_two_dimensional_array_is_one_flat_array_in_row_order()
        {
            AssetTag tag = Tag(s_m251DriverTest, "Matrix_INT");
            ushort[] registers = new ushort[12];
            for (int row = 0; row < 3; row++)
            {
                for (int column = 0; column < 4; column++)
                {
                    registers[(row * 4) + column] = (ushort)((row * 100) + (column * 10) + 7);
                }
            }

            byte[] wire = ModbusValueCodec.RegistersToWireBytes(registers);

            // the elements are scaled by the multiplier (1.0) of the form, exactly like a single INT
            float[] matrix = Assert.IsType<float[]>(ModbusValueCodec.Decode(tag, wire));

            Assert.Equal(12, tag.ElementCount);
            Assert.Equal(107f, matrix[4]);
            Assert.Equal(237f, matrix[11]);
            Assert.Equal(wire, ModbusValueCodec.Encode(tag, matrix));
            Assert.Throws<ArgumentException>(() => ModbusValueCodec.Encode(tag, new short[11]));
        }

        [Fact]
        public void An_array_of_bits_is_read_from_consecutive_coils()
        {
            AssetTag tag = Tag(s_controlExpert, "Alarm_Bits");

            Assert.Equal("Coil", tag.Entity);
            Assert.Equal(new[] { true, false, true }, Assert.IsType<bool[]>(ModbusValueCodec.Decode(tag, new byte[] { 0b101 })));
            Assert.Equal(new[] { false, true, true }, ModbusStructureCodec.EncodeCoils(tag, new object[] { false, true, "true" }));
            Assert.Throws<ArgumentException>(() => ModbusStructureCodec.EncodeCoils(tag, new[] { true }));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void Structures_round_trip_in_every_byte_order(bool isBigEndian, bool swapPerWord)
        {
            AssetTag tag = new()
            {
                Name = "record",
                Entity = "HoldingRegister",
                Address = "0?quantity=12",
                IsBigEndian = isBigEndian,
                SwapPerWord = swapPerWord,
                Structure = new ModbusStructureDefinition
                {
                    TypeName = "Record",
                    ByteSize = 24,
                    Fields =
                    [
                        new() { Name = "Count", Type = "xsd:int", ByteOffset = 0 },
                        new() { Name = "Level", Type = "xsd:float", ByteOffset = 4 },
                        new() { Name = "Total", Type = "xsd:double", ByteOffset = 8 },
                        new() { Name = "Delta", Type = "xsd:byte", ByteOffset = 16 },
                        new() { Name = "Code", Type = "xsd:unsignedShort", ByteOffset = 18 },
                        new() { Name = "Tag", Type = "xsd:string", ByteOffset = 20, Length = 4 }
                    ]
                }
            };
            Dictionary<string, object> record = new()
            {
                ["Count"] = 0x01020304, ["Level"] = -1.5f, ["Total"] = 1e9 + 0.25, ["Delta"] = -5, ["Code"] = 0xBEEF, ["Tag"] = "abc"
            };

            Assert.Null(ModbusStructureCodec.Validate(tag));
            byte[] wire = ModbusValueCodec.Encode(tag, record);
            Dictionary<string, object> decoded = Assert.IsType<Dictionary<string, object>>(ModbusValueCodec.Decode(tag, wire));

            Assert.Equal(0x01020304, decoded["Count"]);
            Assert.Equal(-1.5f, decoded["Level"]);
            Assert.Equal(1e9 + 0.25, decoded["Total"]);
            Assert.Equal((sbyte)-5, decoded["Delta"]);
            Assert.Equal((ushort)0xBEEF, decoded["Code"]);
            Assert.Equal("abc", decoded["Tag"]);

            // a 32-bit field has the byte order of a 32-bit value the form reads on its own
            AssetTag single = new() { Name = "count", Type = "Integer", Entity = "HoldingRegister", Address = "0?quantity=2", IsBigEndian = isBigEndian, SwapPerWord = swapPerWord };
            Assert.Equal(0x01020304, ModbusValueCodec.Decode(single, wire[..4]));
        }

        [Fact]
        public void A_binary_encoded_OPC_UA_structure_is_written_field_by_field()
        {
            AssetTag tag = Tag(s_m251DriverTest, "Axis_Command");
            List<byte> body = [];
            body.AddRange(BitConverter.GetBytes(7.5f));
            body.AddRange(BitConverter.GetBytes(-1f));
            body.AddRange(BitConverter.GetBytes((short)42));
            body.Add(1);
            body.AddRange(BitConverter.GetBytes((short)1));
            body.AddRange(BitConverter.GetBytes(9u));
            body.AddRange(BitConverter.GetBytes(4));
            body.AddRange(Encoding.UTF8.GetBytes("Belt"));

            Dictionary<string, object> fields = ModbusStructureCodec.ReadBody(tag.Structure, [.. body], tag.Name);
            byte[] current = LittleEndianMemoryToWire(AxisMemory(0f, 0f, 0, false, 0, 0, string.Empty));
            byte[] wire = ModbusStructureCodec.Encode(tag, body.ToArray(), current);

            Assert.Equal("Belt", fields["Name"]);
            Assert.Equal(LittleEndianMemoryToWire(AxisMemory(7.5f, -1f, 42, true, 1, 9, "Belt")), wire);
            Assert.Throws<ArgumentException>(() => ModbusStructureCodec.ReadBody(tag.Structure, [.. body, 0], tag.Name));
        }

        [Fact]
        public void Values_that_do_not_fit_the_structure_are_rejected()
        {
            AssetTag tag = Tag(s_m251DriverTest, "Cell");

            Assert.Contains("has no field Speed", Assert.Throws<ArgumentException>(() => ModbusValueCodec.Encode(tag, new Dictionary<string, object> { ["Speed"] = 1 })).Message, StringComparison.Ordinal);
            Assert.Contains("holds at most 11", Assert.Throws<ArgumentException>(() => ModbusValueCodec.Encode(tag, "{\"Axis\":{\"Name\":\"A name that is too long\"}}")).Message, StringComparison.Ordinal);
            Assert.Contains("Cell.Temperatures", Assert.Throws<ArgumentException>(() => ModbusValueCodec.Encode(tag, "{\"Temperatures\":[1,2,3]}")).Message, StringComparison.Ordinal);

            tag.Address = "1096?quantity=27";
            Assert.Contains("?quantity=28", ModbusStructureCodec.Validate(tag), StringComparison.Ordinal);
        }

        [Fact]
        public void Composites_are_written_one_by_one_and_read_in_blocks()
        {
            AssetTag cell = Tag(s_m251DriverTest, "Cell");
            AssetTag axes = Tag(s_m251DriverTest, "Axes");
            AssetTag echo = Tag(s_m251DriverTest, "Echo_LREAL");

            IReadOnlyList<ModbusWriteBlock> writes = ModbusBatch.PlanWrites([cell, echo, axes], [new Dictionary<string, object>(), 1.0, Array.Empty<object>()], out IReadOnlyList<int> singles, out IReadOnlyDictionary<int, Exception> failures);

            Assert.Equal([0, 2], singles);
            Assert.Empty(failures);
            Assert.Equal([1], Assert.Single(writes).Members);

            IReadOnlyList<ModbusReadBlock> reads = ModbusBatch.PlanReads([cell, echo, axes], out IReadOnlyList<int> readSingles);
            Assert.Empty(readSingles);
            Assert.Equal(2, reads.Count);
            Assert.Contains(reads, r => (r.Start == 1076) && (r.Quantity == 4));
            Assert.Contains(reads, r => (r.Start == 1096) && (r.Quantity == 76));
        }
    }
}
