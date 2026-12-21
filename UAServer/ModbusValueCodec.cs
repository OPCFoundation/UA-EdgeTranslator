namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Globalization;
    using System.Text;

    /// <summary>
    /// Size- and endian-aware conversion between Modbus wire bytes and CLR values.
    /// Shared by the ModbusTCP and ModbusRTU drivers so both honour the width the
    /// Thing Description declares (via <see cref="AssetTag.Type"/>) and the actual
    /// number of wire bytes read, instead of unconditionally treating everything as
    /// a 32-bit integer. Native 16-bit registers can therefore be read at
    /// <c>quantity=1</c> without a zero-padded neighbour register.
    /// </summary>
    public static class ModbusValueCodec
    {
        /// <summary>
        /// Decode raw Modbus wire bytes (big-endian [Hi][Lo] per register) into a CLR
        /// value according to <paramref name="tag"/>.Type. The byte/word order is applied
        /// from <see cref="AssetTag.IsBigEndian"/> / <see cref="AssetTag.SwapPerWord"/>.
        /// Throws (and logs at Error) when the declared type cannot be satisfied by the
        /// number of wire bytes, rather than silently decoding a short buffer.
        /// </summary>
        public static object Decode(AssetTag tag, byte[] wireBytes)
        {
            if (wireBytes == null)
            {
                throw new ArgumentNullException(nameof(wireBytes));
            }

            if (ModbusStructureCodec.IsComposite(tag))
            {
                return ModbusStructureCodec.Decode(tag, wireBytes);
            }

            switch (tag.Type)
            {
                case "Boolean":
                    return IsNonZero(wireBytes);

                case "String":
                    return DecodeString(wireBytes);

                case "Byte":
                    RequireWireLength(tag, wireBytes, 2);
                    return Scale(tag, (byte)(BitConverter.ToUInt16(Ordered(tag, wireBytes), 0) & 0xFF));

                case "Short":
                    RequireWireLength(tag, wireBytes, 2);
                    return Scale(tag, BitConverter.ToInt16(Ordered(tag, wireBytes), 0));

                case "UnsignedShort":
                    RequireWireLength(tag, wireBytes, 2);
                    return Scale(tag, BitConverter.ToUInt16(Ordered(tag, wireBytes), 0));

                case "Integer":
                    RequireWireLength(tag, wireBytes, 4);
                    return Scale(tag, BitConverter.ToInt32(Ordered(tag, wireBytes), 0));

                case "UnsignedInt":
                    RequireWireLength(tag, wireBytes, 4);
                    return Scale(tag, BitConverter.ToUInt32(Ordered(tag, wireBytes), 0));

                case "Long":
                    RequireWireLength(tag, wireBytes, 8);
                    return Scale(tag, BitConverter.ToInt64(Ordered(tag, wireBytes), 0));

                case "UnsignedLong":
                    RequireWireLength(tag, wireBytes, 8);
                    return Scale(tag, BitConverter.ToUInt64(Ordered(tag, wireBytes), 0));

                case "Float":
                    RequireWireLength(tag, wireBytes, 4);
                    return Scale(tag, BitConverter.ToSingle(Ordered(tag, wireBytes), 0));

                case "Double":
                    RequireWireLength(tag, wireBytes, 8);
                    return Scale(tag, BitConverter.ToDouble(Ordered(tag, wireBytes), 0));

                default:
                    throw UnsupportedType(tag);
            }
        }

        /// <summary>
        /// Encode a CLR value into Modbus wire bytes of the exact width declared by
        /// <paramref name="tag"/>.Type. The returned buffer is in the convention the
        /// drivers' register-packing expects: wire order when
        /// <see cref="EncodesWireOrder"/>, host order otherwise. A 16-bit type therefore produces a
        /// single register and is never promoted to a 32-bit write.
        /// </summary>
        public static byte[] Encode(AssetTag tag, object value)
        {
            if (ModbusStructureCodec.IsComposite(tag))
            {
                return ModbusStructureCodec.Encode(tag, value);
            }

            byte[] raw;

            // modv:multiplier scales readings, so a write divides by it and rounds to the nearest value of an integer type.
            if (!IsIdentity(tag) && (tag.Type != "Boolean") && (tag.Type != "String"))
            {
                double scaled = Convert.ToDouble(value, CultureInfo.InvariantCulture) / DecimalMultiplier(tag);
                value = (tag.Type is "Float" or "Double") ? scaled : Math.Round(scaled, MidpointRounding.AwayFromZero);
            }

            switch (tag.Type)
            {
                case "Boolean":
                    // A whole register (2 bytes) so Boolean holding-register writes address
                    // one register; coil writes only look at the first byte.
                    return BitConverter.GetBytes((ushort)(Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? 1 : 0));

                case "String":
                    return EncodeString(value);

                case "Byte":
                    raw = BitConverter.GetBytes((ushort)Convert.ToByte(value, CultureInfo.InvariantCulture));
                    break;

                case "Short":
                    raw = BitConverter.GetBytes(Convert.ToInt16(value, CultureInfo.InvariantCulture));
                    break;

                case "UnsignedShort":
                    raw = BitConverter.GetBytes(Convert.ToUInt16(value, CultureInfo.InvariantCulture));
                    break;

                case "Integer":
                    raw = BitConverter.GetBytes(Convert.ToInt32(value, CultureInfo.InvariantCulture));
                    break;

                case "UnsignedInt":
                    raw = BitConverter.GetBytes(Convert.ToUInt32(value, CultureInfo.InvariantCulture));
                    break;

                case "Long":
                    raw = BitConverter.GetBytes(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                    break;

                case "UnsignedLong":
                    raw = BitConverter.GetBytes(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
                    break;

                case "Float":
                    raw = BitConverter.GetBytes(Convert.ToSingle(value, CultureInfo.InvariantCulture));
                    break;

                case "Double":
                    raw = BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                    break;

                default:
                    throw UnsupportedType(tag);
            }

            return Ordered(tag, raw);
        }

        /// <summary>
        /// The number of 16-bit registers a value of the Modbus <paramref name="type"/>
        /// (<see cref="AssetTag.Type"/>) occupies, or null when it has no fixed width
        /// (Boolean, String).
        /// </summary>
        public static int? RegisterCount(string type)
        {
            return type switch
            {
                "Byte" or "Short" or "UnsignedShort" => 1,
                "Integer" or "UnsignedInt" or "Float" => 2,
                "Long" or "UnsignedLong" or "Double" => 4,
                _ => null
            };
        }

        /// <summary>
        /// Rejects a register tag whose <c>?quantity=</c> does not match the width of its
        /// declared type, so the mismatch is reported when the Thing Description is loaded
        /// instead of failing every read. Coils and discrete inputs count bits, not registers,
        /// and are not checked.
        /// </summary>
        public static void ValidateQuantity(AssetTag tag)
        {
            if (ModbusStructureCodec.IsComposite(tag))
            {
                string problem = ModbusStructureCodec.Validate(tag);
                if (problem != null)
                {
                    throw new ArgumentException($"Modbus tag '{tag.Name}': {problem}");
                }

                return;
            }

            if ((tag.Entity != "HoldingRegister") && (tag.Entity != "InputRegister"))
            {
                return;
            }

            int? registers = RegisterCount(tag.Type);
            string[] addressParts = tag.Address?.Split(['?', '&', '=']) ?? [];

            if ((registers == null) || (addressParts.Length != 3) || (addressParts[1] != "quantity")
                || !int.TryParse(addressParts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int quantity)
                || (quantity == registers))
            {
                return;
            }

            string hint = (tag.Type == "UnsignedLong" || tag.Type == "Long") && quantity == 2
                ? $" For a 32-bit value, use {(tag.Type == "Long" ? "xsd:integer" : "xsd:unsignedInt")}."
                : string.Empty;

            throw new ArgumentException($"Modbus type '{tag.Type}' for tag '{tag.Name}' occupies {registers} register(s), but its href '{tag.Address}' reads {quantity}. Set '?quantity={registers}' or declare a type of {quantity} register(s).{hint}");
        }

        /// <summary>
        /// Maps the W3C Modbus binding's <c>modv:mostSignificantWord</c> onto
        /// <see cref="AssetTag.SwapPerWord"/>: the registers of a multi-register value
        /// are in the opposite order of the bytes within a register. Like
        /// <c>modv:mostSignificantByte</c>, <c>modv:mostSignificantWord</c> defaults to true,
        /// so a form without either term reads big-endian (ABCD) values.
        /// <list type="table">
        /// <item><term>byte true, word true</term><description>ABCD</description></item>
        /// <item><term>byte true, word false</term><description>CDAB</description></item>
        /// <item><term>byte false, word false</term><description>DCBA</description></item>
        /// <item><term>byte false, word true</term><description>BADC</description></item>
        /// </list>
        /// </summary>
        public static bool SwapsWords(bool mostSignificantByte, bool? mostSignificantWord)
        {
            return (mostSignificantWord ?? true) != mostSignificantByte;
        }

        /// <summary>
        /// Whether a form with the operations <paramref name="op"/> only reads its value, which lets a
        /// composite value of holding registers or coils use the larger limits of the read functions.
        /// A form without <c>op</c> may write, so it is not read-only.
        /// </summary>
        public static bool ReadsOnly(Op[] op)
        {
            return (op != null) && (op.Length > 0) && (Array.IndexOf(op, Op.Writeproperty) < 0) && (Array.IndexOf(op, Op.Invokeaction) < 0);
        }

        /// <summary>
        /// Whether <see cref="Encode"/> returns <paramref name="tag"/>'s bytes in wire
        /// order ([Hi][Lo] per register) rather than host order, i.e. how the drivers
        /// must pack them into registers.
        /// </summary>
        public static bool EncodesWireOrder(AssetTag tag)
        {
            return tag.IsBigEndian || tag.SwapPerWord || ModbusStructureCodec.IsComposite(tag);
        }

        /// <summary>
        /// Convert Modbus register values into wire-format bytes: big-endian [Hi][Lo]
        /// per register. Use this to bridge an NModbus register read into the raw byte
        /// buffer that <see cref="Decode"/> consumes.
        /// </summary>
        public static byte[] RegistersToWireBytes(ushort[] registers)
        {
            byte[] bytes = new byte[registers.Length * 2];
            int j = 0;

            for (int i = 0; i < registers.Length; i++)
            {
                bytes[j++] = (byte)(registers[i] >> 8);
                bytes[j++] = (byte)(registers[i] & 0xFF);
            }

            return bytes;
        }

        /// <summary>
        /// Pack coil/discrete-input booleans into Modbus bit-packed format (LSB-first per
        /// byte). Use this to bridge an NModbus coil/input read into the raw byte buffer
        /// that <see cref="Decode"/> consumes.
        /// </summary>
        public static byte[] CoilsToWireBytes(bool[] coils)
        {
            int byteCount = (coils.Length + 7) / 8;
            byte[] data = new byte[byteCount];

            for (int i = 0; i < coils.Length; i++)
            {
                if (coils[i])
                {
                    data[i / 8] |= (byte)(1 << (i % 8)); // LSB-first
                }
            }

            return data;
        }

        // Converts between wire bytes and host (little endian) order; each case is its own inverse.
        private static byte[] Ordered(AssetTag tag, byte[] bytes)
        {
            if (tag.IsBigEndian)
            {
                return ByteSwapper.Swap(bytes, tag.SwapPerWord);
            }

            return tag.SwapPerWord ? ByteSwapper.ReverseWords(bytes) : bytes;
        }

        private static bool IsNonZero(byte[] wireBytes)
        {
            foreach (byte b in wireBytes)
            {
                if (b != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static string DecodeString(byte[] wireBytes)
        {
            string decoded = Encoding.UTF8.GetString(wireBytes);

            int terminator = decoded.IndexOf('\0');
            return terminator >= 0 ? decoded.Substring(0, terminator) : decoded;
        }

        private static byte[] EncodeString(object value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value?.ToString() ?? string.Empty);

            if ((utf8.Length % 2) != 0)
            {
                // Modbus registers are 16 bits wide; pad to a whole number of registers.
                Array.Resize(ref utf8, utf8.Length + 1);
            }

            return utf8;
        }

        // The largest magnitude up to which a double holds every integer count (2^53).
        private const long MaxExactDoubleInteger = 1L << 53;

        // 8-, 16-bit and Float readings fit a float exactly, so a configured (non-zero)
        // multiplier scales them and returns a float, which the default multiplier of 1
        // projects onto the Float-typed node; otherwise the natural width is preserved.
        private static object Scale(AssetTag tag, byte raw)
        {
            return tag.Multiplier != 0.0f ? (object)((float)raw * tag.Multiplier) : raw;
        }

        private static object Scale(AssetTag tag, short raw)
        {
            return tag.Multiplier != 0.0f ? (object)((float)raw * tag.Multiplier) : raw;
        }

        private static object Scale(AssetTag tag, ushort raw)
        {
            return tag.Multiplier != 0.0f ? (object)((float)raw * tag.Multiplier) : raw;
        }

        // A float holds integers exactly only up to 2^24, so 32- and 64-bit integers keep
        // their natural width when not scaled (multiplier 0 or 1) and are scaled in double
        // otherwise, which holds every 32-bit count and 64-bit counts up to 2^53 exactly.
        private static object Scale(AssetTag tag, int raw)
        {
            return IsIdentity(tag) ? raw : (object)(raw * DecimalMultiplier(tag));
        }

        private static object Scale(AssetTag tag, uint raw)
        {
            return IsIdentity(tag) ? raw : (object)(raw * DecimalMultiplier(tag));
        }

        private static object Scale(AssetTag tag, long raw)
        {
            if (IsIdentity(tag))
            {
                return raw;
            }

            return ScaledInteger(raw * DecimalMultiplier(tag), raw > MaxExactDoubleInteger || raw < -MaxExactDoubleInteger);
        }

        private static object Scale(AssetTag tag, ulong raw)
        {
            if (IsIdentity(tag))
            {
                return raw;
            }

            return ScaledInteger(raw * DecimalMultiplier(tag), raw > (ulong)MaxExactDoubleInteger);
        }

        private static object Scale(AssetTag tag, float raw)
        {
            return tag.Multiplier != 0.0f ? (object)(raw * tag.Multiplier) : raw;
        }

        private static object Scale(AssetTag tag, double raw)
        {
            return IsIdentity(tag) ? raw : raw * DecimalMultiplier(tag);
        }

        private static bool IsIdentity(AssetTag tag)
        {
            return tag.Multiplier is 0.0f or 1.0f;
        }

        // The multiplier as the decimal number the Thing Description states (0.1, not the
        // 0.100000001490116 a float widens to), so scaling in double does not add the
        // float's representation error.
        private static double DecimalMultiplier(AssetTag tag)
        {
            return double.Parse(tag.Multiplier.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }

        // A 64-bit count beyond 2^53 cannot be scaled without dropping its low-order counts,
        // so the scaled value is reported as Uncertain rather than Good.
        private static object ScaledInteger(double scaled, bool lostCounts)
        {
            return lostCounts ? new AssetValue(scaled, StatusCodes.Uncertain.Code) : scaled;
        }

        private static void RequireWireLength(AssetTag tag, byte[] wireBytes, int expected)
        {
            if (wireBytes.Length != expected)
            {
                string message = $"Modbus type '{tag.Type}' for tag '{tag.Name}' requires {expected} wire byte(s) but {wireBytes.Length} were read. Check the '?quantity=' in the href matches the declared type width.";
                Log.Logger.Error(message);
                throw new ArgumentException(message);
            }
        }

        private static Exception UnsupportedType(AssetTag tag)
        {
            string message = $"Modbus type '{tag.Type ?? "(null)"}' for tag '{tag.Name}' is not supported. Expected one of: Boolean, Byte, Short, UnsignedShort, Integer, UnsignedInt, Long, UnsignedLong, Float, Double, String.";
            Log.Logger.Error(message);
            return new ArgumentException(message);
        }
    }
}
