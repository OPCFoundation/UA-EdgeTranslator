namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using Xunit;

    /// <summary>
    /// The <c>op</c> member of a form, which the W3C WoT Thing Description allows as text or as a list.
    /// </summary>
    public sealed class FormOperationTests
    {
        public static TheoryData<Type> FormTypes =>
        [
            typeof(GenericForm),
            typeof(LoRaWANForm),
            typeof(UAForm),
            typeof(EIPForm),
            typeof(S7Form),
            typeof(SnmpForm),
            typeof(ModbusTCPProtocolDriver).Assembly.GetType("Opc.Ua.Edge.Translator.Models.ModbusForm", true),
            typeof(ModbusRTUProtocolDriver).Assembly.GetType("Opc.Ua.Edge.Translator.Models.ModbusForm", true)
        ];

        [Theory]
        [MemberData(nameof(FormTypes))]
        public void The_operation_of_a_form_is_text_or_a_list(Type form)
        {
            Assert.Equal([Op.Invokeaction], Read(form, "\"invokeaction\""));
            Assert.Equal([Op.Readproperty, Op.Writeproperty], Read(form, "[\"readproperty\",\"writeproperty\"]"));
            Assert.Empty(Read(form, "[]"));
            Assert.Null(Read(form, "null"));
            Assert.ThrowsAny<JsonException>(() => Read(form, "\"fly\""));
            Assert.ThrowsAny<JsonException>(() => Read(form, "7"));
            Assert.ThrowsAny<JsonException>(() => Read(form, "[\"readproperty\""));
        }

        [Theory]
        [MemberData(nameof(FormTypes))]
        public void The_operation_of_a_form_is_written_as_a_list(Type form)
        {
            object value = JsonConvert.DeserializeObject("{\"href\":\"x\",\"op\":\"readproperty\"}", form);

            JObject written = JObject.Parse(JsonConvert.SerializeObject(value));

            Assert.Equal("[\"readproperty\"]", written["op"].ToString(Formatting.None));
        }

        private static Op[] Read(Type form, string op)
        {
            JObject written = JObject.FromObject(JsonConvert.DeserializeObject("{\"href\":\"x\",\"op\":" + op + "}", form));
            return written["op"]?.ToObject<Op[]>();
        }
    }
}
