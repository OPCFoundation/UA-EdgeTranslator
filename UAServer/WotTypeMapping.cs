namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections;
    using System.Globalization;
    using System.Xml;

    /// <summary>
    /// The mapping of WoT property types to OPC UA DataTypes of OPC 10100-1 (WoT Connectivity)
    /// section 6.3.8, Table 14, and the conversion of driver values to those DataTypes.
    /// </summary>
    /// <remarks>
    /// Drivers return the CLR type that suits their protocol (Modbus returns a 16-bit register
    /// as a float), so a value is converted before it is stored in a variable whose DataType
    /// comes from the WoT type.
    /// </remarks>
    public static class WotTypeMapping
    {
        // 2^63 is the smallest double above the Int64 range; -2^63 is still in range.
        private const double Int64UpperBound = 9223372036854775808d;

        // 2^64 is the smallest double above the UInt64 range.
        private const double UInt64UpperBound = 18446744073709551616d;

        /// <summary>
        /// The DataType Table 14 names for a WoT type. The table has no mapping for
        /// <c>object</c> and <c>null</c>; they, and a missing type, give BaseDataType.
        /// </summary>
        public static NodeId ToDataType(TypeEnum? type)
        {
            return type switch
            {
                TypeEnum.Boolean => DataTypeIds.Boolean,
                TypeEnum.Number => DataTypeIds.Double,
                TypeEnum.Integer => DataTypeIds.Int64,
                TypeEnum.String => DataTypeIds.String,
                _ => DataTypeIds.BaseDataType
            };
        }

        /// <summary>
        /// The DataType of a property's value; for an <c>array</c> property that of its elements.
        /// </summary>
        public static NodeId ToDataType(Property property)
        {
            ArgumentNullException.ThrowIfNull(property);

            if (property.IsTypeAbsent)
            {
                return DataTypeIds.BaseDataType;
            }

            return property.Type == TypeEnum.Array ? ToDataType(property.Items) : ToDataType(property.Type);
        }

        private static NodeId ToDataType(ArrayItems items)
        {
            return items == null || items.IsTypeAbsent ? DataTypeIds.BaseDataType : ToDataType(items.Type);
        }

        /// <summary>
        /// The DataType of an action argument. It follows Table 14, except that an <c>object</c>
        /// argument is a ByteString and an <c>array</c> argument a String.
        /// </summary>
        public static NodeId ToArgumentDataType(Property argument)
        {
            ArgumentNullException.ThrowIfNull(argument);

            if (!argument.IsTypeAbsent && argument.Type == TypeEnum.Object)
            {
                return DataTypeIds.ByteString;
            }

            return !argument.IsTypeAbsent && argument.Type == TypeEnum.Array ? DataTypeIds.String : ToDataType(argument);
        }

        /// <summary>
        /// Whether <paramref name="dataType"/> is a DataType of the OPC UA base namespace that is not a structure,
        /// which a <c>uav:mapToType</c> can select for a value or the elements of an array.
        /// </summary>
        public static bool IsElementaryDataType(NodeId dataType, ITypeTable types)
        {
            return types != null && !dataType.IsNull && dataType.NamespaceIndex == 0
                && types.IsTypeOf(dataType, DataTypeIds.BaseDataType) && !types.IsTypeOf(dataType, DataTypeIds.Structure);
        }

        /// <summary>
        /// Converts <paramref name="value"/> to the CLR type of <paramref name="dataType"/> when
        /// that is one of the DataTypes of Table 14 (Boolean, Double, Int64 or String) or UInt64, which
        /// unsigned 64-bit properties are mapped to; arrays are converted element by element. A value
        /// for any other DataType is returned unchanged.
        /// </summary>
        /// <returns>
        /// <c>false</c> when the value has no representation in the DataType, such as text that is
        /// not a number or an integer outside its range.
        /// </returns>
        public static bool TryConvert(object value, NodeId dataType, out object converted)
        {
            converted = value;
            if (value == null || dataType.IsNull || dataType.NamespaceIndex != 0 || !dataType.TryGetValue(out uint id))
            {
                return true;
            }

            Type target = id switch
            {
                DataTypes.Boolean => typeof(bool),
                DataTypes.Double => typeof(double),
                DataTypes.Int64 => typeof(long),
                DataTypes.UInt64 => typeof(ulong),
                DataTypes.String => typeof(string),
                _ => null
            };

            if (target == null)
            {
                return true;
            }

            // Text cannot hold raw bytes, so they are sent as base64.
            if (value is byte[] bytes && target == typeof(string))
            {
                converted = Convert.ToBase64String(bytes);
                return true;
            }

            if (value is Array { Rank: > 1 })
            {
                return true;
            }

            if (value is Array or JArray)
            {
                return TryConvertArray((IList)value, target, out converted);
            }

            return TryConvertScalar(value, target, out converted);
        }

        private static bool TryConvertArray(IList values, Type target, out object converted)
        {
            Array result = Array.CreateInstance(target, values.Count);
            converted = result;
            for (int i = 0; i < values.Count; i++)
            {
                if (!TryConvertScalar(values[i], target, out object element) || (element == null && target.IsValueType))
                {
                    converted = null;
                    return false;
                }

                result.SetValue(element, i);
            }

            return true;
        }

        private static bool TryConvertScalar(object value, Type target, out object converted)
        {
            if (value is JValue json)
            {
                value = json.Value;
            }

            converted = value;
            if (value == null || value.GetType() == target)
            {
                return true;
            }

            converted = null;

            // A structure, list or nested array is no scalar.
            if (value is IEnumerable and not string)
            {
                return false;
            }

            try
            {
                converted = target == typeof(string) ? ToText(value)
                    : target == typeof(bool) ? ToBoolean(value)
                    : target == typeof(double) ? ToDouble(value)
                    : ToInteger(value, target);
                return converted != null;
            }
            catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
            {
                return false;
            }
        }

        private static string ToText(object value)
        {
            return value switch
            {
                TimeSpan duration => XmlConvert.ToString(duration),
                DateTime or DateTimeOffset => ((IFormattable)value).ToString("o", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            };
        }

        private static object ToBoolean(object value)
        {
            if (value is string text)
            {
                return bool.TryParse(text, out bool parsed) ? parsed : ToDouble(text) != 0;
            }

            return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }

        // Rounds the value to an Int64 or UInt64; null when it is outside the range. A polled tag can
        // be out of range on every read, so that is checked instead of left to an OverflowException.
        private static object ToInteger(object value, Type target)
        {
            bool signed = target == typeof(long);
            if (value is string text)
            {
                value = decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal parsed) ? parsed : ToDouble(text);
            }

            if (value is float or double)
            {
                double rounded = Math.Round(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                if (signed)
                {
                    return rounded >= -Int64UpperBound && rounded < Int64UpperBound ? (long)rounded : null;
                }

                return rounded >= 0 && rounded < UInt64UpperBound ? (ulong)rounded : null;
            }

            decimal number = Math.Round(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
            if (signed)
            {
                return number >= long.MinValue && number <= long.MaxValue ? (long)number : null;
            }

            return number >= ulong.MinValue && number <= ulong.MaxValue ? (ulong)number : null;
        }

        private static double ToDouble(object value)
        {
            return value is TimeSpan duration
                ? duration.TotalMilliseconds
                : Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }
    }
}
