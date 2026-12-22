namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using Xunit;

    /// <summary>
    /// The Modbus drivers follow the W3C WoT Modbus binding for multi-register values:
    /// <c>modv:mostSignificantByte</c> orders the bytes within a register and
    /// <c>modv:mostSignificantWord</c> orders the registers, true meaning most significant
    /// first; both default to true. A SENTRON PAC4200 sends big-endian floats (ABCD); its sample Thing Descriptions
    /// set <c>modv:mostSignificantByte</c> true and leave the word order at its default (see
    /// <see cref="ModbusPac4200SampleTests"/>). The drivers used to word-swap that into garbage.
    /// </summary>
    public class ModbusByteWordOrderTests
    {
        // 236.698 V, exactly as read from a PAC4200 (0x436CB2B1).
        private static readonly float Voltage = BitConverter.Int32BitsToSingle(0x436CB2B1);

        public static TheoryData<string, string, byte[]> Orders => new()
        {
            { "modbus+tcp", "\"modv:mostSignificantByte\": true, \"modv:mostSignificantWord\": true", new byte[] { 0x43, 0x6C, 0xB2, 0xB1 } },
            { "modbus+tcp", "\"modv:mostSignificantByte\": true", new byte[] { 0x43, 0x6C, 0xB2, 0xB1 } },
            { "modbus+tcp", "\"modv:mostSignificantByte\": true, \"modv:mostSignificantWord\": false", new byte[] { 0xB2, 0xB1, 0x43, 0x6C } },
            { "modbus+tcp", "\"modv:mostSignificantByte\": false, \"modv:mostSignificantWord\": true", new byte[] { 0x6C, 0x43, 0xB1, 0xB2 } },
            { "modbus+tcp", "\"modv:mostSignificantByte\": false, \"modv:mostSignificantWord\": false", new byte[] { 0xB1, 0xB2, 0x6C, 0x43 } },
            // Both terms default to true, as in the binding.
            { "modbus+tcp", string.Empty, new byte[] { 0x43, 0x6C, 0xB2, 0xB1 } },
            { "modbus+tcp", "\"modv:mostSignificantWord\": false", new byte[] { 0xB2, 0xB1, 0x43, 0x6C } },
            { "modbus+tcp", "\"modv:mostSignificantByte\": false", new byte[] { 0x6C, 0x43, 0xB1, 0xB2 } },
            { "modbus+rtu", "\"modv:mostSignificantByte\": true, \"modv:mostSignificantWord\": true", new byte[] { 0x43, 0x6C, 0xB2, 0xB1 } },
            { "modbus+rtu", "\"modv:mostSignificantByte\": true, \"modv:mostSignificantWord\": false", new byte[] { 0xB2, 0xB1, 0x43, 0x6C } },
            { "modbus+rtu", "\"modv:mostSignificantByte\": false, \"modv:mostSignificantWord\": true", new byte[] { 0x6C, 0x43, 0xB1, 0xB2 } },
            { "modbus+rtu", string.Empty, new byte[] { 0x43, 0x6C, 0xB2, 0xB1 } },
        };

        [Theory]
        [MemberData(nameof(Orders))]
        public void A_float_decodes_in_the_order_its_form_declares(string scheme, string orderFlags, byte[] wire)
        {
            AssetTag tag = CreateTag(scheme, orderFlags, "xsd:float");

            object value = ModbusValueCodec.Decode(tag, wire);

            Assert.Equal(Voltage, Assert.IsType<float>(value), 3);
        }

        [Theory]
        [MemberData(nameof(Orders))]
        public void A_float_written_in_wire_order_reaches_the_registers_in_the_declared_order(string scheme, string orderFlags, byte[] wire)
        {
            AssetTag tag = CreateTag(scheme, orderFlags, "xsd:float");

            byte[] encoded = ModbusValueCodec.Encode(tag, Voltage);

            if (ModbusValueCodec.EncodesWireOrder(tag))
            {
                Assert.Equal(wire, encoded);
            }

            Assert.Equal(Voltage, Assert.IsType<float>(ModbusValueCodec.Decode(tag, ModbusValueCodec.EncodesWireOrder(tag) ? encoded : wire)), 3);
        }

        [Fact]
        public void A_double_with_little_endian_bytes_and_most_significant_word_first_round_trips()
        {
            AssetTag tag = CreateTag("modbus+tcp", "\"modv:mostSignificantByte\": false, \"modv:mostSignificantWord\": true", "xsd:double");
            byte[] bigEndian = BitConverter.GetBytes(1234.5678);
            Array.Reverse(bigEndian);
            byte[] wire = new byte[8];
            for (int i = 0; i < 8; i += 2)
            {
                wire[i] = bigEndian[i + 1];
                wire[i + 1] = bigEndian[i];
            }

            Assert.Equal(1234.5678, Assert.IsType<double>(ModbusValueCodec.Decode(tag, wire)), 6);
            Assert.Equal(wire, ModbusValueCodec.Encode(tag, 1234.5678));
        }

        [Fact]
        public void A_single_register_value_is_not_affected_by_the_word_order()
        {
            AssetTag msw = CreateTag("modbus+tcp", "\"modv:mostSignificantByte\": true, \"modv:mostSignificantWord\": true", "xsd:unsignedShort");
            AssetTag noMsw = CreateTag("modbus+tcp", "\"modv:mostSignificantByte\": true", "xsd:unsignedShort");

            Assert.Equal((ushort)50000, Assert.IsType<ushort>(ModbusValueCodec.Decode(msw, [0xC3, 0x50])));
            Assert.Equal((ushort)50000, Assert.IsType<ushort>(ModbusValueCodec.Decode(noMsw, [0xC3, 0x50])));
        }

        [Theory]
        [InlineData("modbus+tcp")]
        [InlineData("modbus+rtu")]
        public void A_32_bit_unsigned_register_pair_is_read_as_unsignedInt_and_rejected_as_unsignedLong(string scheme)
        {
            ThingDescription td = new() { Name = "pac", Base = scheme + "://127.0.0.1:502/1" };
            string form = "{ \"href\": \"209?quantity=2\", \"modv:type\": \"{0}\", \"modv:entity\": \"HoldingRegister\", \"modv:mostSignificantByte\": true, \"modv:mostSignificantWord\": true }";
            Func<string, AssetTag> create = type => scheme == "modbus+tcp"
                ? new ModbusTCPProtocolDriver().CreateTag(td, form.Replace("{0}", type, StringComparison.Ordinal), "pac", 1, "Status_of_the_digital_outputs", null, null)
                : new ModbusRTUProtocolDriver().CreateTag(td, form.Replace("{0}", type, StringComparison.Ordinal), "pac", 1, "Status_of_the_digital_outputs", null, null);

            ArgumentException error = Assert.Throws<ArgumentException>(() => create("xsd:unsignedLong"));
            Assert.Contains("Status_of_the_digital_outputs", error.Message, StringComparison.Ordinal);
            Assert.Contains("use xsd:unsignedInt", error.Message, StringComparison.Ordinal);

            AssetTag tag = create("xsd:unsignedInt");
            tag.Multiplier = 0.0f;
            Assert.Equal("UnsignedInt", tag.Type);
            Assert.Equal(0x80000003u, Assert.IsType<uint>(ModbusValueCodec.Decode(tag, [0x80, 0x00, 0x00, 0x03])));
        }

        [Fact]
        public void ReverseWords_keeps_the_bytes_of_each_word()
        {
            Assert.Equal(new byte[] { 5, 6, 3, 4, 1, 2 }, ByteSwapper.ReverseWords([1, 2, 3, 4, 5, 6]));
            Assert.Equal(new byte[] { 1, 2 }, ByteSwapper.ReverseWords([1, 2]));
        }

        private static AssetTag CreateTag(string scheme, string orderFlags, string type)
        {
            string flags = string.IsNullOrEmpty(orderFlags) ? string.Empty : ", " + orderFlags;
            string form = "{ \"href\": \"1?quantity=" + (type == "xsd:double" ? "4" : type == "xsd:unsignedShort" ? "1" : "2") + "\", \"modv:type\": \"" + type + "\", \"modv:entity\": \"HoldingRegister\"" + flags + " }";
            ThingDescription td = new() { Name = "order", Base = scheme + "://127.0.0.1:502/1" };

            AssetTag tag = scheme == "modbus+tcp"
                ? new ModbusTCPProtocolDriver().CreateTag(td, form, "order", 1, "value", null, null)
                : new ModbusRTUProtocolDriver().CreateTag(td, form, "order", 1, "value", null, null);

            tag.Multiplier = 0.0f;
            return tag;
        }
    }
}
