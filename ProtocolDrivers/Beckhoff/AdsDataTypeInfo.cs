namespace Opc.Ua.Edge.Translator.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// A TwinCAT data type or a member of one, as the data type table of a PLC (ADSIGRP_SYM_DT_UPLOAD) or a TMC file
    /// describes it. The driver's browse and the UA-WoTGenerator TMC import both map it onto structure definitions
    /// with <see cref="Opc.Ua.Edge.Translator.ProtocolDrivers.AdsTypeMapping"/>.
    /// </summary>
    public sealed class AdsDataTypeInfo
    {
        /// <summary>ADSDATATYPEFLAG_REFERENCETO: the member is a reference.</summary>
        public const uint ReferenceTo = 0x4;

        /// <summary>ADSDATATYPEFLAG_BITVALUES: offsets and sizes are in bits.</summary>
        public const uint BitValues = 0x20;

        /// <summary>ADSDATATYPEFLAG_PROPITEM: the member is a property, which has no storage in the instance.</summary>
        public const uint PropItem = 0x40;

        /// <summary>ADSDATATYPEFLAG_STATIC: the member is static, which has no storage in the instance.</summary>
        public const uint Static = 0x20000;

        /// <summary>The name of the data type, or of the member.</summary>
        public string Name { get; set; }

        /// <summary>The type of the member, or the base type of an alias, enumeration or array data type.</summary>
        public string TypeName { get; set; }

        /// <summary>The size in bytes; of an array, all of its elements.</summary>
        public long Size { get; set; }

        /// <summary>The offset of a member from the start of its structure, in bytes.</summary>
        public long Offset { get; set; }

        /// <summary>The ADSDATATYPEFLAG_* flags.</summary>
        public uint Flags { get; set; }

        /// <summary>True for a pointer, which the binding does not describe.</summary>
        public bool IsPointer { get; set; }

        /// <summary>The comment of the declaration.</summary>
        public string Comment { get; set; }

        /// <summary>The dimensions of an array, outermost first.</summary>
        public List<AdsArrayDimension> ArrayDimensions { get; } = new List<AdsArrayDimension>();

        /// <summary>The members of a structure or function block, in declaration order.</summary>
        public List<AdsDataTypeInfo> SubItems { get; } = new List<AdsDataTypeInfo>();

        /// <summary>True for a member that has no bytes of its own in the instance, or whose offset is not in bytes.</summary>
        public bool HasNoByteOffset => (Flags & (BitValues | PropItem | Static)) != 0;

        /// <summary>A dictionary of data types by name; TwinCAT names are compared without regard to case.</summary>
        public static Dictionary<string, AdsDataTypeInfo> ByName(IEnumerable<AdsDataTypeInfo> dataTypes)
        {
            Dictionary<string, AdsDataTypeInfo> byName = new Dictionary<string, AdsDataTypeInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (AdsDataTypeInfo dataType in dataTypes ?? Array.Empty<AdsDataTypeInfo>())
            {
                if (!string.IsNullOrEmpty(dataType?.Name) && !byName.ContainsKey(dataType.Name))
                {
                    byName.Add(dataType.Name, dataType);
                }
            }

            return byName;
        }

        public override string ToString() => $"{Name} : {TypeName}";
    }

    /// <summary>A dimension of an array: its lower bound and number of elements.</summary>
    public sealed class AdsArrayDimension
    {
        public AdsArrayDimension()
        {
        }

        public AdsArrayDimension(long lowerBound, long elements)
        {
            LowerBound = lowerBound;
            Elements = elements;
        }

        public long LowerBound { get; set; }

        public long Elements { get; set; }
    }
}
