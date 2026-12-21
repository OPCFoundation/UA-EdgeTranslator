namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using Xunit;

    /// <summary>
    /// Form terms of the W3C WoT Modbus binding: the request limits of arrays read through a read-only form,
    /// and <c>modv:multiplier</c>, which scales a read value and is divided out of a written one.
    /// </summary>
    public sealed class ModbusFormTermsTests
    {
        private static AssetTag CreateTag(string scheme, string form)
        {
            ThingDescription td = new() { Name = "terms", Base = scheme + "://127.0.0.1:502/1" };
            return scheme == "modbus+tcp"
                ? new ModbusTCPProtocolDriver().CreateTag(td, form, "terms", 1, "value", null, null)
                : new ModbusRTUProtocolDriver().CreateTag(td, form, "terms", 1, "value", null, null);
        }

        private static string ArrayForm(string entity, string type, int count, string op)
        {
            return "{ \"href\": \"0?quantity=" + count + "\", \"modv:entity\": \"" + entity + "\", \"modv:type\": \"" + type + "\", \"modv:elementCount\": " + count
                + (op == null ? string.Empty : ", \"op\": " + op) + " }";
        }

        [Theory]
        [InlineData("modbus+tcp")]
        [InlineData("modbus+rtu")]
        public void A_read_only_form_may_read_125_holding_registers_and_2000_coils(string scheme)
        {
            AssetTag registers = CreateTag(scheme, ArrayForm("HoldingRegister", "xsd:unsignedShort", 125, "[\"readproperty\", \"observeproperty\"]"));
            AssetTag coils = CreateTag(scheme, ArrayForm("Coil", "xsd:boolean", 2000, "[\"readproperty\"]"));

            Assert.True(registers.IsReadOnly);
            Assert.True(coils.IsReadOnly);
            Assert.Null(ModbusStructureCodec.Validate(registers));
            Assert.Null(ModbusStructureCodec.Validate(coils));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("[\"readproperty\", \"writeproperty\"]")]
        [InlineData("[\"invokeaction\"]")]
        public void A_form_that_may_write_is_held_to_the_write_limits(string op)
        {
            Assert.Contains("the 123 one", Assert.Throws<ArgumentException>(() => CreateTag("modbus+tcp", ArrayForm("HoldingRegister", "xsd:unsignedShort", 124, op))).Message, StringComparison.Ordinal);
            Assert.Contains("the 1968 one", Assert.Throws<ArgumentException>(() => CreateTag("modbus+tcp", ArrayForm("Coil", "xsd:boolean", 1969, op))).Message, StringComparison.Ordinal);
            Assert.False(CreateTag("modbus+tcp", ArrayForm("HoldingRegister", "xsd:unsignedShort", 123, op)).IsReadOnly);
        }

        [Fact]
        public void A_read_only_form_is_still_held_to_the_read_limits()
        {
            Assert.Contains("the 125 one", Assert.Throws<ArgumentException>(() => CreateTag("modbus+tcp", ArrayForm("HoldingRegister", "xsd:unsignedShort", 126, "[\"readproperty\"]"))).Message, StringComparison.Ordinal);
            Assert.Contains("the 2000 one", Assert.Throws<ArgumentException>(() => CreateTag("modbus+tcp", ArrayForm("Coil", "xsd:boolean", 2001, "[\"readproperty\"]"))).Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("modbus+tcp")]
        [InlineData("modbus+rtu")]
        public void A_written_value_is_divided_by_the_multiplier_and_rounded_to_the_register_type(string scheme)
        {
            AssetTag tag = CreateTag(scheme, "{ \"href\": \"0?quantity=1\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:short\", \"modv:multiplier\": 0.5 }");
            AssetTag raw = CreateTag(scheme, "{ \"href\": \"0?quantity=1\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:short\" }");
            raw.Multiplier = 0.0f;

            Assert.Equal((short)3, ModbusValueCodec.Decode(raw, ModbusValueCodec.Encode(tag, 1.25)));
            Assert.Equal((short)-3, ModbusValueCodec.Decode(raw, ModbusValueCodec.Encode(tag, -1.25)));
            Assert.Equal((short)200, ModbusValueCodec.Decode(raw, ModbusValueCodec.Encode(tag, 100)));
            Assert.Equal(100.0f, Assert.IsType<float>(ModbusValueCodec.Decode(tag, ModbusValueCodec.Encode(tag, 100))));
        }

        [Fact]
        public void A_decimal_multiplier_round_trips_a_value_with_its_resolution()
        {
            AssetTag tag = CreateTag("modbus+tcp", "{ \"href\": \"0?quantity=2\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:integer\", \"modv:multiplier\": 0.01 }");
            AssetTag raw = CreateTag("modbus+tcp", "{ \"href\": \"0?quantity=2\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:integer\" }");
            raw.Multiplier = 0.0f;

            Assert.Equal(2346, ModbusValueCodec.Decode(raw, ModbusValueCodec.Encode(tag, 23.456)));
            Assert.Equal(-2346, ModbusValueCodec.Decode(raw, ModbusValueCodec.Encode(tag, -23.456)));
        }

        [Fact]
        public void A_floating_point_register_value_is_divided_without_rounding()
        {
            AssetTag tag = CreateTag("modbus+tcp", "{ \"href\": \"0?quantity=2\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:float\", \"modv:multiplier\": 0.5 }");
            AssetTag raw = CreateTag("modbus+tcp", "{ \"href\": \"0?quantity=2\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:float\" }");
            raw.Multiplier = 0.0f;

            Assert.Equal(2.5f, ModbusValueCodec.Decode(raw, ModbusValueCodec.Encode(tag, 1.25)));
        }

        [Fact]
        public void The_multiplier_applies_to_each_array_element()
        {
            AssetTag tag = CreateTag("modbus+tcp", "{ \"href\": \"0?quantity=3\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:short\", \"modv:elementCount\": 3, \"modv:multiplier\": 0.5 }");

            byte[] wire = ModbusValueCodec.Encode(tag, new object[] { 1.0, -2.5, 3.25 });

            Assert.Equal(new byte[] { 0x00, 0x02, 0xFF, 0xFB, 0x00, 0x07 }, wire);
            Assert.Equal(new[] { 1.0f, -2.5f, 3.5f }, Assert.IsType<float[]>(ModbusValueCodec.Decode(tag, wire)));
        }

        [Fact]
        public void A_zero_multiplier_is_rejected()
        {
            ArgumentException error = Assert.Throws<ArgumentException>(() => CreateTag("modbus+tcp", "{ \"href\": \"0?quantity=1\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:short\", \"modv:multiplier\": 0 }"));

            Assert.Contains("must not be zero", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_multiplier_is_rejected_on_a_structure()
        {
            string form = "{ \"href\": \"0?quantity=1\", \"modv:entity\": \"HoldingRegister\", \"modv:type\": \"xsd:short\", \"modv:multiplier\": 0.1,"
                + " \"modv:structureDefinition\": { \"modv:byteSize\": 2, \"modv:fields\": [ { \"modv:name\": \"Speed\", \"modv:type\": \"xsd:short\", \"modv:byteOffset\": 0 } ] } }";

            Assert.Contains("modv:multiplier does not apply", Assert.Throws<ArgumentException>(() => CreateTag("modbus+tcp", form)).Message, StringComparison.Ordinal);
        }
    }
}
