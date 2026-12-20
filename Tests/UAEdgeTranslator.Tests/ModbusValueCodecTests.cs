namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using Xunit;

    /// <summary>
    /// Unit tests for <see cref="ModbusValueCodec"/>: the size- and endian-aware
    /// decode/encode shared by the ModbusTCP and ModbusRTU drivers. These lock in
    /// the fix that lets native 16-bit registers be read at <c>quantity=1</c>
    /// (a single register) instead of forcing <c>quantity=2</c> with a zero-padded
    /// neighbour register.
    /// </summary>
    public class ModbusValueCodecTests
    {
        // Multiplier 0 disables scaling so decode returns the natural CLR width,
        // which makes width assertions unambiguous.
        private static AssetTag Tag(string type, bool bigEndian = false, bool swapPerWord = false, float multiplier = 0.0f)
        {
            return new AssetTag
            {
                Name = "t",
                Type = type,
                IsBigEndian = bigEndian,
                SwapPerWord = swapPerWord,
                Multiplier = multiplier
            };
        }

        [Fact]
        public void Short_decodes_from_single_register_little_endian()
        {
            byte[] wire = BitConverter.GetBytes((short)1234);

            object value = ModbusValueCodec.Decode(Tag("Short"), wire);

            Assert.Equal(2, wire.Length);
            Assert.Equal((short)1234, Assert.IsType<short>(value));
        }

        [Fact]
        public void Short_decodes_from_single_register_big_endian()
        {
            byte[] wire = { 0x04, 0xD2 }; // 1234 in Modbus wire order [Hi][Lo]

            object value = ModbusValueCodec.Decode(Tag("Short", bigEndian: true), wire);

            Assert.Equal((short)1234, Assert.IsType<short>(value));
        }

        [Fact]
        public void UnsignedShort_decodes_values_above_short_max_without_sign_wrap()
        {
            byte[] wire = { 0xC3, 0x50 }; // 50000 in Modbus wire order [Hi][Lo]

            object value = ModbusValueCodec.Decode(Tag("UnsignedShort", bigEndian: true), wire);

            Assert.Equal((ushort)50000, Assert.IsType<ushort>(value));
        }

        [Fact]
        public void UnsignedShort_encodes_to_a_single_register()
        {
            byte[] bytes = ModbusValueCodec.Encode(Tag("UnsignedShort", bigEndian: true), (ushort)50000);

            Assert.Equal(new byte[] { 0xC3, 0x50 }, bytes);
        }

        [Fact]
        public void Byte_decodes_low_byte_of_register()
        {
            byte[] wire = BitConverter.GetBytes((ushort)0x00AB);

            object value = ModbusValueCodec.Decode(Tag("Byte"), wire);

            Assert.Equal((byte)0xAB, Assert.IsType<byte>(value));
        }

        [Fact]
        public void Integer_decodes_from_two_registers()
        {
            byte[] wire = BitConverter.GetBytes(70000);

            Assert.Equal(70000, Assert.IsType<int>(ModbusValueCodec.Decode(Tag("Integer"), wire)));
        }

        [Fact]
        public void Long_decodes_from_four_registers()
        {
            byte[] wire = BitConverter.GetBytes(1234567890123L);

            Assert.Equal(1234567890123L, Assert.IsType<long>(ModbusValueCodec.Decode(Tag("Long"), wire)));
        }

        [Fact]
        public void UnsignedLong_decodes_from_four_registers()
        {
            byte[] wire = BitConverter.GetBytes(9876543210UL);

            Assert.Equal(9876543210UL, Assert.IsType<ulong>(ModbusValueCodec.Decode(Tag("UnsignedLong"), wire)));
        }

        [Fact]
        public void UnsignedInt_decodes_values_above_int_max_from_two_registers()
        {
            byte[] wire = { 0xF0, 0x00, 0x00, 0x01 }; // 0xF0000001 in Modbus wire order

            object value = ModbusValueCodec.Decode(Tag("UnsignedInt", bigEndian: true), wire);

            Assert.Equal(0xF0000001u, Assert.IsType<uint>(value));
        }

        [Fact]
        public void UnsignedLong_rejects_two_registers()
        {
            ArgumentException error = Assert.Throws<ArgumentException>(() => ModbusValueCodec.Decode(Tag("UnsignedLong"), new byte[4]));

            Assert.Contains("requires 8 wire byte(s) but 4 were read", error.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("Byte", 1)]
        [InlineData("Short", 1)]
        [InlineData("UnsignedShort", 1)]
        [InlineData("Integer", 2)]
        [InlineData("UnsignedInt", 2)]
        [InlineData("Float", 2)]
        [InlineData("Long", 4)]
        [InlineData("UnsignedLong", 4)]
        [InlineData("Double", 4)]
        [InlineData("Boolean", null)]
        [InlineData("String", null)]
        public void RegisterCount_is_the_type_width_in_registers(string type, int? registers)
        {
            Assert.Equal(registers, ModbusValueCodec.RegisterCount(type));
        }

        [Theory]
        [InlineData("UnsignedLong", "HoldingRegister", "209?quantity=2", "use xsd:unsignedInt")]
        [InlineData("Long", "InputRegister", "209?quantity=2", "use xsd:integer")]
        [InlineData("Float", "HoldingRegister", "1?quantity=1", "Set '?quantity=2'")]
        [InlineData("Short", "InputRegister", "1?quantity=2", "Set '?quantity=1'")]
        public void ValidateQuantity_rejects_a_register_read_that_does_not_fit_the_type(string type, string entity, string href, string hint)
        {
            AssetTag tag = new() { Name = "t", Type = type, Entity = entity, Address = href };

            ArgumentException error = Assert.Throws<ArgumentException>(() => ModbusValueCodec.ValidateQuantity(tag));

            Assert.Contains(hint, error.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("UnsignedInt", "HoldingRegister", "209?quantity=2")]
        [InlineData("UnsignedLong", "HoldingRegister", "209?quantity=4")]
        [InlineData("String", "HoldingRegister", "100?quantity=8")]
        [InlineData("Boolean", "HoldingRegister", "100?quantity=2")]
        [InlineData("UnsignedShort", "Coil", "0?quantity=16")]
        [InlineData("Float", "HoldingRegister", "1")]
        public void ValidateQuantity_accepts_matching_widths_bit_entities_and_untyped_reads(string type, string entity, string href)
        {
            ModbusValueCodec.ValidateQuantity(new AssetTag { Name = "t", Type = type, Entity = entity, Address = href });
        }

        [Fact]
        public void Float_decodes_from_two_registers()
        {
            byte[] wire = BitConverter.GetBytes(123.5f);

            Assert.Equal(123.5f, Assert.IsType<float>(ModbusValueCodec.Decode(Tag("Float"), wire)));
        }

        [Fact]
        public void Double_decodes_from_four_registers()
        {
            byte[] wire = BitConverter.GetBytes(1234.5678d);

            Assert.Equal(1234.5678d, Assert.IsType<double>(ModbusValueCodec.Decode(Tag("Double"), wire)));
        }

        [Theory]
        [InlineData(new byte[] { 0x00, 0x00 }, false)]
        [InlineData(new byte[] { 0x00, 0x01 }, true)] // high byte set: previously false via ToBoolean(bytes[0])
        [InlineData(new byte[] { 0x01, 0x00 }, true)]
        [InlineData(new byte[] { 0x01 }, true)] // packed coil bit
        public void Boolean_is_true_when_any_register_byte_is_nonzero(byte[] wire, bool expected)
        {
            Assert.Equal(expected, Assert.IsType<bool>(ModbusValueCodec.Decode(Tag("Boolean"), wire)));
        }

        [Fact]
        public void String_decodes_utf8_and_trims_nul_padding()
        {
            byte[] wire = { (byte)'H', (byte)'i', 0x00, 0x00 };

            Assert.Equal("Hi", Assert.IsType<string>(ModbusValueCodec.Decode(Tag("String"), wire)));
        }

        [Fact]
        public void String_encodes_utf8_padded_to_whole_registers()
        {
            Assert.Equal(new byte[] { (byte)'H', (byte)'i' }, ModbusValueCodec.Encode(Tag("String"), "Hi"));
            Assert.Equal(new byte[] { (byte)'a', (byte)'b', (byte)'c', 0x00 }, ModbusValueCodec.Encode(Tag("String"), "abc"));
        }

        [Fact]
        public void String_encodes_null_as_no_registers_and_round_trips()
        {
            Assert.Empty(ModbusValueCodec.Encode(Tag("String"), null));

            byte[] wire = ModbusValueCodec.Encode(Tag("String"), "Pump 7");
            Assert.Equal("Pump 7", ModbusValueCodec.Decode(Tag("String"), wire));
        }

        [Fact]
        public void Multiplier_scales_reading_and_returns_float()
        {
            byte[] wire = BitConverter.GetBytes((short)5);

            object value = ModbusValueCodec.Decode(Tag("Short", multiplier: 10.0f), wire);

            Assert.Equal(50.0f, Assert.IsType<float>(value));
        }

        // 2^24 + 1: the first count a float cannot hold, so it used to read as 2^24.
        private const long FirstCountBeyondFloat = 16_777_217;

        [Fact]
        public void Default_multiplier_returns_32_and_64_bit_counts_exactly_in_their_own_width()
        {
            Assert.Equal((int)FirstCountBeyondFloat, Assert.IsType<int>(ModbusValueCodec.Decode(Tag("Integer", multiplier: 1.0f), BitConverter.GetBytes((int)FirstCountBeyondFloat))));
            Assert.Equal((uint)FirstCountBeyondFloat, Assert.IsType<uint>(ModbusValueCodec.Decode(Tag("UnsignedInt", multiplier: 1.0f), BitConverter.GetBytes((uint)FirstCountBeyondFloat))));
            Assert.Equal(FirstCountBeyondFloat, Assert.IsType<long>(ModbusValueCodec.Decode(Tag("Long", multiplier: 1.0f), BitConverter.GetBytes(FirstCountBeyondFloat))));
            Assert.Equal(ulong.MaxValue, Assert.IsType<ulong>(ModbusValueCodec.Decode(Tag("UnsignedLong", multiplier: 1.0f), BitConverter.GetBytes(ulong.MaxValue))));
        }

        [Fact]
        public void A_default_tag_decodes_with_the_default_multiplier_of_one()
        {
            AssetTag tag = new() { Name = "kWh", Type = "UnsignedLong" };

            Assert.Equal(1.0f, tag.Multiplier);
            Assert.Equal(9_876_543_210_123UL, Assert.IsType<ulong>(ModbusValueCodec.Decode(tag, BitConverter.GetBytes(9_876_543_210_123UL))));
        }

        [Theory]
        [InlineData("Integer")]
        [InlineData("UnsignedInt")]
        [InlineData("Long")]
        [InlineData("UnsignedLong")]
        public void Scaled_counts_above_2_pow_24_keep_every_count(string type)
        {
            byte[] count = type switch
            {
                "Integer" => BitConverter.GetBytes((int)FirstCountBeyondFloat),
                "UnsignedInt" => BitConverter.GetBytes((uint)FirstCountBeyondFloat),
                "Long" => BitConverter.GetBytes(FirstCountBeyondFloat),
                _ => BitConverter.GetBytes((ulong)FirstCountBeyondFloat)
            };

            object value = ModbusValueCodec.Decode(Tag(type, multiplier: 0.001f), count);

            Assert.Equal(16_777.217, Assert.IsType<double>(value), 9);
        }

        [Fact]
        public void A_kWh_counter_scaled_by_a_tenth_keeps_its_last_digit()
        {
            // 1,234,567,890,123 counts of 0.1 kWh; a float would round this to 123,456,790,528.
            object value = ModbusValueCodec.Decode(Tag("UnsignedLong", multiplier: 0.1f), BitConverter.GetBytes(1_234_567_890_123UL));

            Assert.Equal(123_456_789_012.3, Assert.IsType<double>(value), 4);
        }

        [Fact]
        public void A_double_is_scaled_by_the_decimal_value_of_the_multiplier()
        {
            // 0.1f widens to 0.100000001490116, which would read 1234.5000184.
            object value = ModbusValueCodec.Decode(Tag("Double", multiplier: 0.1f), BitConverter.GetBytes(12_345.0));

            Assert.Equal(1_234.5, Assert.IsType<double>(value));
        }

        [Fact]
        public void A_scaled_64_bit_count_up_to_2_pow_53_is_good()
        {
            object value = ModbusValueCodec.Decode(Tag("UnsignedLong", multiplier: 10.0f), BitConverter.GetBytes(1UL << 53));

            Assert.Equal(90_071_992_547_409_920.0, Assert.IsType<double>(value));
        }

        [Theory]
        [InlineData("UnsignedLong", (1UL << 53) + 1)]
        [InlineData("Long", (1UL << 53) + 1)]
        [InlineData("Long", unchecked((ulong)(-(1L << 53) - 1)))]
        public void A_scaled_64_bit_count_beyond_2_pow_53_is_uncertain(string type, ulong bits)
        {
            object value = ModbusValueCodec.Decode(Tag(type, multiplier: 10.0f), BitConverter.GetBytes(bits));

            AssetValue result = Assert.IsType<AssetValue>(value);
            Assert.Equal(StatusCodes.Uncertain.Code, result.StatusCode);
            Assert.IsType<double>(result.Value);
        }

        [Fact]
        public void Decode_throws_when_wire_length_does_not_match_type_width()
        {
            byte[] wire = BitConverter.GetBytes((short)5); // 2 bytes, but Integer needs 4

            Assert.Throws<ArgumentException>(() => ModbusValueCodec.Decode(Tag("Integer"), wire));
        }

        [Fact]
        public void Decode_throws_for_unknown_type()
        {
            Assert.Throws<ArgumentException>(() => ModbusValueCodec.Decode(Tag("NotAModbusType"), new byte[] { 0x00, 0x00 }));
        }

        [Fact]
        public void Encode_short_produces_a_single_register_without_promotion()
        {
            byte[] bytes = ModbusValueCodec.Encode(Tag("Short"), (short)1234);

            Assert.Equal(2, bytes.Length);
        }

        [Fact]
        public void Encode_integer_produces_two_registers()
        {
            byte[] bytes = ModbusValueCodec.Encode(Tag("Integer"), 70000);

            Assert.Equal(4, bytes.Length);
        }

        [Fact]
        public void Encode_throws_for_unknown_type()
        {
            Assert.Throws<ArgumentException>(() => ModbusValueCodec.Encode(Tag("NotAModbusType"), 1));
        }

        [Theory]
        [InlineData("Short", false, (short)1234)]
        [InlineData("Short", true, (short)1234)]
        [InlineData("Byte", false, (byte)200)]
        [InlineData("Integer", false, 70000)]
        [InlineData("Integer", true, 70000)]
        [InlineData("Float", false, 123.5f)]
        [InlineData("Float", true, 123.5f)]
        [InlineData("Double", false, 1234.5678d)]
        [InlineData("Long", false, 1234567890123L)]
        [InlineData("UnsignedLong", false, 9876543210UL)]
        [InlineData("UnsignedInt", false, 4000000000u)]
        [InlineData("UnsignedInt", true, 4000000000u)]
        public void Encode_then_decode_round_trips(string type, bool bigEndian, object expected)
        {
            AssetTag tag = Tag(type, bigEndian: bigEndian);

            byte[] encoded = ModbusValueCodec.Encode(tag, expected);
            object decoded = ModbusValueCodec.Decode(tag, encoded);

            Assert.Equal(expected, decoded);
        }

        [Fact]
        public void Encode_then_decode_round_trips_with_byte_and_word_swap()
        {
            AssetTag tag = Tag("Integer", bigEndian: true, swapPerWord: true);

            byte[] encoded = ModbusValueCodec.Encode(tag, 70000);

            Assert.Equal(70000, ModbusValueCodec.Decode(tag, encoded));
        }
    }
}
