namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using IEC61850.Common;
    using System;
    using System.Globalization;

    /// <summary>Converts between MMS values and the CLR values of WoT form types (Float, Integer, Boolean, String, ...).</summary>
    public static class IEC61850ValueConverter
    {
        /// <summary>Converts a value read from the server to the CLR type of the WoT form type.</summary>
        public static object ToTagValue(MmsValue value, string tagType)
        {
            return ConvertTo(ToClrValue(value), tagType);
        }

        /// <summary>Converts an MMS value to the closest CLR value: bool, long, double, DateTime or string.</summary>
        public static object ToClrValue(MmsValue value)
        {
            ArgumentNullException.ThrowIfNull(value);

            return value.GetType() switch
            {
                MmsType.MMS_BOOLEAN => value.GetBoolean(),
                MmsType.MMS_INTEGER => value.ToInt64(),
                MmsType.MMS_UNSIGNED => (long)value.ToUint32(),
                MmsType.MMS_FLOAT => value.ToDouble(),
                MmsType.MMS_BIT_STRING => (long)value.BitStringToUInt32(),
                MmsType.MMS_UTC_TIME => value.GetUtcTimeAsDateTimeOffset().UtcDateTime,
                MmsType.MMS_DATA_ACCESS_ERROR => throw new InvalidOperationException($"The IEC 61850 server returned the data access error {value.GetDataAccessError()}."),
                _ => value.ToString()
            };
        }

        /// <summary>Converts a CLR value to the CLR type of the WoT form type; unknown form types keep the value.</summary>
        public static object ConvertTo(object value, string tagType)
        {
            ArgumentNullException.ThrowIfNull(value);

            return tagType switch
            {
                "Float" => Convert.ToSingle(value, CultureInfo.InvariantCulture),
                "Double" => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                "Boolean" => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
                "Byte" => Convert.ToByte(value, CultureInfo.InvariantCulture),
                "Short" => Convert.ToInt16(value, CultureInfo.InvariantCulture),
                "UnsignedShort" => Convert.ToUInt16(value, CultureInfo.InvariantCulture),
                "Integer" => Convert.ToInt32(value, CultureInfo.InvariantCulture),
                "Long" => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                "UnsignedLong" => Convert.ToUInt64(value, CultureInfo.InvariantCulture),
                "String" => Convert.ToString(value, CultureInfo.InvariantCulture),
                "DateTime" => Convert.ToDateTime(value, CultureInfo.InvariantCulture),
                _ => value
            };
        }

        /// <summary>
        /// Creates the MMS value to write, using the MMS type (and float width) of the current value
        /// of the data attribute, so the server accepts it.
        /// </summary>
        public static MmsValue ToMmsValue(object value, MmsValue current)
        {
            ArgumentNullException.ThrowIfNull(value);
            ArgumentNullException.ThrowIfNull(current);

            switch (current.GetType())
            {
                case MmsType.MMS_BOOLEAN:
                    return new MmsValue(Convert.ToBoolean(value, CultureInfo.InvariantCulture));

                case MmsType.MMS_INTEGER:
                    return new MmsValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));

                case MmsType.MMS_UNSIGNED:
                    return new MmsValue(Convert.ToUInt32(value, CultureInfo.InvariantCulture));

                case MmsType.MMS_FLOAT:
                {
                    MmsValue floatValue = current.Clone();
                    floatValue.SetDouble(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                    return floatValue;
                }

                case MmsType.MMS_BIT_STRING:
                {
                    MmsValue bitString = current.Clone();
                    bitString.BitStringFromUInt32(Convert.ToUInt32(value, CultureInfo.InvariantCulture));
                    return bitString;
                }

                case MmsType.MMS_VISIBLE_STRING:
                case MmsType.MMS_STRING:
                    return new MmsValue(Convert.ToString(value, CultureInfo.InvariantCulture));

                default:
                    throw new NotSupportedException($"Writing IEC 61850 values of type {current.GetType()} is not supported.");
            }
        }
    }
}
