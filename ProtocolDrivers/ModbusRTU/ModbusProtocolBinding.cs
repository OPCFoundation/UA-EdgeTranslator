
namespace Opc.Ua.Edge.Translator.Models
{
    using Newtonsoft.Json;
    using System.Runtime.Serialization;

    public class ModbusForm
    {
        [JsonProperty("href")]
        public string Href { get; set; }

        [JsonProperty("op")]
        [JsonConverter(typeof(SingleOrArrayConverter<Op>))]
        public Op[] Op { get; set; }

        [JsonProperty("modv:type")]
        public TypeString ModbusType { get; set; }

        [JsonProperty("modv:entity")]
        public ModbusEntity ModbusEntity { get; set; }

        // W3C Modbus binding: true = the most significant byte of each register comes first (big endian bytes).
        // Defaults to true when absent.
        [JsonProperty("modv:mostSignificantByte")]
        public bool? MostSignificantByte { get; set; }

        // W3C Modbus binding: true = the most significant register (word) comes first, false = word swapped.
        // Defaults to true when absent.
        [JsonProperty("modv:mostSignificantWord")]
        public bool? MostSignificantWord { get; set; }

        [JsonProperty("modv:pollingTime")]
        public long PollingTime { get; set; }

        // W3C Modbus binding: the value is the register value times this factor; writes divide by it
        [JsonProperty("modv:multiplier")]
        public float? Multiplier { get; set; }

        // W3C Modbus binding: the value is a one-dimensional array of this many elements
        [JsonProperty("modv:elementCount")]
        public int? ElementCount { get; set; }

        // W3C Modbus binding: the value is a structure with this memory layout
        [JsonProperty("modv:structureDefinition")]
        public ModbusStructureDefinition StructureDefinition { get; set; }
    }

    [JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum ModbusEntity
    {
        [EnumMember(Value = "HoldingRegister")]
        HoldingRegister,

        [EnumMember(Value = "InputRegister")]
        InputRegister,

        [EnumMember(Value = "Coil")]
        Coil,

        [EnumMember(Value = "DiscreteInput")]
        DiscreteInput
    };
}
