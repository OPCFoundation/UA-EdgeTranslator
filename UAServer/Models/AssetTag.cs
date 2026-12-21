
namespace Opc.Ua.Edge.Translator.Models
{
    public class AssetTag
    {
        public string Name { get; set; }

        public byte UnitID { get; set; }

        public string Address { get; set; }

        public string Type { get; set; }

        public bool IsBigEndian { get; set; } = false;

        public bool SwapPerWord { get; set; } = false;

        public float Multiplier { get; set; } = 1.0f;

        /// <summary>
        /// True when the form only reads the value: its <c>op</c> lists neither <c>writeproperty</c> nor
        /// <c>invokeaction</c>. A form without <c>op</c> may write.
        /// </summary>
        public bool IsReadOnly { get; set; } = false;

        public string BitMask { get; set; }

        public int PollingInterval { get; set; } = 1000;

        public string Entity { get; set; } = null;

        public string MappedUAExpandedNodeID { get; set; }

        public string MappedUAFieldPath { get; set; }

        /// <summary>The number of elements of a value that is a one-dimensional array (Modbus <c>modv:elementCount</c>).</summary>
        public int? ElementCount { get; set; }

        /// <summary>The memory layout of a value that is a structure (Modbus <c>modv:structureDefinition</c>).</summary>
        public ModbusStructureDefinition Structure { get; set; }
    }
}
