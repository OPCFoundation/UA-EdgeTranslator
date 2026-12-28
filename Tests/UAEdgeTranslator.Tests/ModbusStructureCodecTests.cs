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

        private static ModbusFieldDefinition Field(string name, string type, long? offset) => new() { Name = name, Type = type, ByteOffset = offset };

        private static AssetTag EveryType(bool swapPerWord) => new()
        {
            Name = "all",
            Entity = "HoldingRegister",
            Address = "0?quantity=30",
            SwapPerWord = swapPerWord,
            Structure = new ModbusStructureDefinition
            {
                TypeName = "Everything",
                ByteSize = 60,
                Fields =
                [
                    Field("Bool", "xsd:boolean", 0),
                    Field("SByte", "xsd:byte", 1),
                    Field("Byte", "xsd:unsignedByte", 2),
                    Field("Int16", "xsd:short", 4),
                    Field("UInt16", "xsd:unsignedShort", 6),
                    Field("Int32", "xsd:int", 8),
                    Field("UInt32", "xsd:unsignedInt", 12),
                    Field("Int64", "xsd:long", 16),
                    Field("UInt64", "xsd:unsignedLong", 24),
                    Field("Float", "xsd:float", 32),
                    Field("Double", "xsd:double", 40),
                    new() { Name = "Text", Type = "xsd:string", ByteOffset = 48, Length = 6 },
                    new() { Name = "Pair", Type = "xsd:short", ByteOffset = 54, ElementCount = 2 }
                ]
            }
        };

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Every_field_type_keeps_its_largest_value(bool swapPerWord)
        {
            AssetTag tag = EveryType(swapPerWord);
            Dictionary<string, object> values = new()
            {
                ["Bool"] = true, ["SByte"] = sbyte.MinValue, ["Byte"] = byte.MaxValue, ["Int16"] = short.MinValue, ["UInt16"] = ushort.MaxValue,
                ["Int32"] = int.MinValue, ["UInt32"] = uint.MaxValue, ["Int64"] = long.MinValue, ["UInt64"] = ulong.MaxValue,
                ["Float"] = float.MaxValue, ["Double"] = double.MaxValue, ["Text"] = "Größe", ["Pair"] = new short[] { 1, -1 }
            };

            Assert.Null(ModbusStructureCodec.Validate(tag));
            Dictionary<string, object> decoded = Assert.IsType<Dictionary<string, object>>(ModbusStructureCodec.Decode(tag, ModbusStructureCodec.Encode(tag, values)));

            Assert.Equal(values, decoded);
        }

        [Fact]
        public void The_binary_body_of_every_field_type_is_read()
        {
            List<byte> body = [1, 0x80, 255];
            body.AddRange(BitConverter.GetBytes(short.MinValue));
            body.AddRange(BitConverter.GetBytes(ushort.MaxValue));
            body.AddRange(BitConverter.GetBytes(int.MinValue));
            body.AddRange(BitConverter.GetBytes(uint.MaxValue));
            body.AddRange(BitConverter.GetBytes(long.MinValue));
            body.AddRange(BitConverter.GetBytes(ulong.MaxValue));
            body.AddRange(BitConverter.GetBytes(1.5f));
            body.AddRange(BitConverter.GetBytes(2.5));
            body.AddRange(BitConverter.GetBytes(-1));
            int array = body.Count;
            body.AddRange(BitConverter.GetBytes(2));
            body.AddRange(BitConverter.GetBytes((short)3));
            body.AddRange(BitConverter.GetBytes((short)4));
            ModbusStructureDefinition definition = EveryType(false).Structure;

            Dictionary<string, object> read = ModbusStructureCodec.ReadBody(definition, [.. body], "all");

            Assert.Equal(sbyte.MinValue, read["SByte"]);
            Assert.Equal(long.MinValue, read["Int64"]);
            Assert.Equal(ulong.MaxValue, read["UInt64"]);
            Assert.Equal(2.5, read["Double"]);
            Assert.Null(read["Text"]);
            Assert.Equal(new object[] { (short)3, (short)4 }, read["Pair"]);
            Assert.Contains("ends before", Assert.Throws<ArgumentException>(() => ModbusStructureCodec.ReadBody(definition, [.. body.Take(20)], "all")).Message, StringComparison.Ordinal);
            body[array] = 3;
            Assert.Contains("expected 2 values, not 3", Assert.Throws<ArgumentException>(() => ModbusStructureCodec.ReadBody(definition, [.. body], "all")).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void Structure_values_of_the_wrong_shape_are_rejected_with_the_field_at_fault()
        {
            AssetTag tag = EveryType(false);
            string Reject(object value) => Assert.ThrowsAny<ArgumentException>(() => ModbusStructureCodec.Encode(tag, value)).Message;

            Assert.Contains("No Everything value", Reject(null), StringComparison.Ordinal);
            Assert.Contains("expected a Everything structure", Reject(5), StringComparison.Ordinal);
            Assert.Contains("is not a JSON object", Reject("{oops"), StringComparison.Ordinal);
            Assert.Contains("given more than once", Reject("{\"Bool\":true,\"bool\":false}"), StringComparison.Ordinal);
            Assert.Contains("all.Int32: expected a single xsd:int value", Reject(new Dictionary<string, object> { ["Int32"] = new[] { 1 } }), StringComparison.Ordinal);
            Assert.Contains("all.Float: ", Reject(new Dictionary<string, object> { ["Float"] = 1e300 }), StringComparison.Ordinal);
            Assert.Contains("all.Byte: ", Reject(new Dictionary<string, object> { ["Byte"] = 256 }), StringComparison.Ordinal);
            Assert.Contains("all.Pair: expected an array", Reject("{\"Pair\":\"[1,\"}"), StringComparison.Ordinal);
            Assert.Contains("all.Pair: expected an array", Reject("{\"Pair\":7}"), StringComparison.Ordinal);
        }

        [Fact]
        public void Invalid_structure_definitions_are_rejected_with_the_reason()
        {
            static ModbusStructureDefinition With(params ModbusFieldDefinition[] fields) => new() { TypeName = "T", ByteSize = 8, Fields = [.. fields] };

            ModbusStructureDefinition nested = With(Field("A", "xsd:int", 0));
            for (int i = 0; i < ModbusStructureDefinition.MaxDepth; i++)
            {
                nested = With(new ModbusFieldDefinition { Name = "N", ByteOffset = 0, StructureDefinition = nested });
            }

            (string Reason, ModbusStructureDefinition Definition)[] cases =
            [
                ("must not be nested more than", nested),
                ("modv:typeName of a structure definition is required", new()),
                ("modv:typeName 1T is not", new() { TypeName = "1T" }),
                ("modv:byteSize of T is required", new() { TypeName = "T" }),
                ("modv:byteSize of T must be a positive", new() { TypeName = "T", ByteSize = 0 }),
                ("must list at least one field", new() { TypeName = "T", ByteSize = 8, Fields = [] }),
                ("must be an object", With((ModbusFieldDefinition)null)),
                ("(unnamed) of T: modv:name is required", With(Field(null, "xsd:int", 0))),
                ("modv:name a-b is not", With(Field("a-b", "xsd:int", 0))),
                ("more than one field named a", With(Field("A", "xsd:int", 0), Field("a", "xsd:int", 4))),
                ("ends at byte 10", With(Field("A", "xsd:int", 6))),
                ("Fields A and B of T overlap", With(Field("B", "xsd:int", 2), Field("A", "xsd:int", 0))),
                ("Exactly one of modv:type", With(Field("A", null, 0))),
                ("modv:byteOffset is required", With(Field("A", "xsd:int", null))),
                ("modv:byteOffset must be", With(Field("A", "xsd:int", -1))),
                ("modv:length applies only", With(new ModbusFieldDefinition { Name = "A", ByteOffset = 0, Length = 2, StructureDefinition = With(Field("B", "xsd:int", 0)) })),
                ("type xsd:date is not supported", With(Field("A", "xsd:date", 0))),
                ("modv:length is required", With(Field("A", "xsd:string", 0))),
                ("modv:length must be", With(new ModbusFieldDefinition { Name = "A", Type = "xsd:string", ByteOffset = 0, Length = 0 })),
                ("modv:length applies only", With(new ModbusFieldDefinition { Name = "A", Type = "xsd:int", ByteOffset = 0, Length = 4 })),
                ("modv:elementCount must be", With(new ModbusFieldDefinition { Name = "A", Type = "xsd:int", ByteOffset = 0, ElementCount = 0 })),
                ("The field is larger than", With(new ModbusFieldDefinition { Name = "A", Type = "xsd:double", ByteOffset = 0, ElementCount = ModbusStructureLimits.MaxBytes }))
            ];

            Assert.All(cases, c => Assert.Contains(c.Reason, c.Definition.Validate(), StringComparison.Ordinal));
        }

        [Fact]
        public void Definitions_with_another_name_size_or_field_have_another_layout()
        {
            ModbusStructureDefinition first = EveryType(false).Structure;
            Assert.True(first.SameLayout(first));
            Assert.True(first.SameLayout(EveryType(true).Structure));
            Assert.False(first.SameLayout(null));

            ModbusStructureDefinition moved = EveryType(false).Structure;
            moved.Fields[^1].ElementCount = 3;
            Assert.False(first.SameLayout(moved));
            Assert.Equal([first], first.SelfAndNested());
        }

        [Fact]
        public void Composite_tags_that_no_Modbus_request_can_transfer_are_rejected()
        {
            static string Check(AssetTag tag) => ModbusStructureCodec.Validate(tag);

            Assert.Contains("elementCount must be", Check(new() { Entity = "Coil", ElementCount = 0 }), StringComparison.Ordinal);
            Assert.Contains("requires a register entity", Check(new() { Entity = "Coil", Structure = EveryType(false).Structure }), StringComparison.Ordinal);
            Assert.Contains("multiplier does not apply", Check(new() { Entity = "HoldingRegister", Multiplier = 2f, Structure = EveryType(false).Structure }), StringComparison.Ordinal);
            Assert.Contains("has the type xsd:boolean", Check(new() { Entity = "DiscreteInput", Type = "Float", ElementCount = 2 }), StringComparison.Ordinal);
            Assert.Contains("is not supported", Check(new() { Entity = "HoldingRegister", Type = "String", ElementCount = 2 }), StringComparison.Ordinal);
            Assert.Contains("more than the", Check(new() { Entity = "InputRegister", Type = "Float", ElementCount = 1000 }), StringComparison.Ordinal);
            Assert.Contains("must end with '?quantity=4'", Check(new() { Entity = "HoldingRegister", Type = "Float", ElementCount = 2, Address = "7" }), StringComparison.Ordinal);
            Assert.Contains("wire byte(s)", Assert.Throws<ArgumentException>(() => ModbusStructureCodec.Decode(EveryType(false), new byte[4])).Message, StringComparison.Ordinal);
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
