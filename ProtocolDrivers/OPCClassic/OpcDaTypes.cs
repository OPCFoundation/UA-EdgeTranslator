namespace Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    /// <summary>A data type of the opcdav:type term: its VARTYPE, CLR type and recommended WoT Data Schema.</summary>
    public sealed class OpcDaDataType
    {
        internal OpcDaDataType(string name, short vt, Type clrType, TypeEnum schemaType, long? minimum, long? maximum, params string[] legacyNames)
        {
            Name = name;
            VarType = vt;
            ClrType = clrType;
            SchemaType = schemaType;
            Minimum = minimum;
            Maximum = maximum;
            LegacyNames = legacyNames;
        }

        /// <summary>The name, such as <c>VT_R8</c>.</summary>
        public string Name { get; }

        /// <summary>The value of opcdav:type, such as <c>opcdav:VT_R8</c>.</summary>
        public string Term => OpcDaTypes.Prefix + Name;

        public short VarType { get; }

        /// <summary>The CLR type COM interop uses for the VARTYPE; a VT_CY value is a decimal and a VT_DATE value a DateTime.</summary>
        public Type ClrType { get; }

        public TypeEnum SchemaType { get; }

        public long? Minimum { get; }

        public long? Maximum { get; }

        /// <summary>The xsd: types of the Thing Descriptions written before the binding that map to this type.</summary>
        public IReadOnlyList<string> LegacyNames { get; }

        public override string ToString() => Term;
    }

    /// <summary>The data types of the OPC DA binding and the conversion between VARIANT values and WoT values.</summary>
    public static class OpcDaTypes
    {
        public const string Prefix = "opcdav:";

        public const short VtEmpty = 0;
        public const short VtArray = 0x2000;

        public static readonly OpcDaDataType Bool = new("VT_BOOL", 11, typeof(bool), TypeEnum.Boolean, null, null, "xsd:boolean");
        public static readonly OpcDaDataType I1 = new("VT_I1", 16, typeof(sbyte), TypeEnum.Integer, sbyte.MinValue, sbyte.MaxValue, "xsd:byte");
        public static readonly OpcDaDataType UI1 = new("VT_UI1", 17, typeof(byte), TypeEnum.Integer, byte.MinValue, byte.MaxValue, "xsd:unsignedByte");
        public static readonly OpcDaDataType I2 = new("VT_I2", 2, typeof(short), TypeEnum.Integer, short.MinValue, short.MaxValue, "xsd:short");
        public static readonly OpcDaDataType UI2 = new("VT_UI2", 18, typeof(ushort), TypeEnum.Integer, ushort.MinValue, ushort.MaxValue, "xsd:unsignedShort");
        public static readonly OpcDaDataType I4 = new("VT_I4", 3, typeof(int), TypeEnum.Integer, int.MinValue, int.MaxValue, "xsd:integer", "xsd:int");
        public static readonly OpcDaDataType UI4 = new("VT_UI4", 19, typeof(uint), TypeEnum.Integer, uint.MinValue, uint.MaxValue, "xsd:unsignedInt");
        public static readonly OpcDaDataType I8 = new("VT_I8", 20, typeof(long), TypeEnum.Integer, null, null, "xsd:long");
        public static readonly OpcDaDataType UI8 = new("VT_UI8", 21, typeof(ulong), TypeEnum.Integer, 0, null, "xsd:unsignedLong");
        public static readonly OpcDaDataType R4 = new("VT_R4", 4, typeof(float), TypeEnum.Number, null, null, "xsd:float");
        public static readonly OpcDaDataType R8 = new("VT_R8", 5, typeof(double), TypeEnum.Number, null, null, "xsd:double");
        public static readonly OpcDaDataType Cy = new("VT_CY", 6, typeof(decimal), TypeEnum.Number, null, null, "xsd:decimal");
        public static readonly OpcDaDataType Date = new("VT_DATE", 7, typeof(DateTime), TypeEnum.String, null, null, "xsd:dateTime");
        public static readonly OpcDaDataType Bstr = new("VT_BSTR", 8, typeof(string), TypeEnum.String, null, null, "xsd:string");

        public static IReadOnlyList<OpcDaDataType> All { get; } = new[] { Bool, I1, UI1, I2, UI2, I4, UI4, I8, UI8, R4, R8, Cy, Date, Bstr };

        private const string NamespaceIri = "https://www.w3.org/2026/wot/opcda";

        private const long MaxSafeInteger = 9007199254740992;

        /// <summary>
        /// Returns the data type of an opcdav:type value, written as the compact IRI <c>opcdav:VT_R8</c>
        /// or as the expanded IRI; null when the value is not one of the data types of the binding.
        /// </summary>
        public static OpcDaDataType FromTerm(string term)
        {
            if (string.IsNullOrWhiteSpace(term))
            {
                return null;
            }

            string name = term.Trim();
            if (name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                name = name.Substring(Prefix.Length);
            }
            else if (name.StartsWith(NamespaceIri, StringComparison.Ordinal) && name.Length > NamespaceIri.Length + 1
                && (name[NamespaceIri.Length] == '#' || name[NamespaceIri.Length] == '/'))
            {
                name = name.Substring(NamespaceIri.Length + 1);
            }
            else
            {
                return null;
            }

            return All.FirstOrDefault(type => string.Equals(type.Name, name, StringComparison.Ordinal));
        }

        /// <summary>Returns the data type of an xsd: type of a Thing Description written before the binding, or null.</summary>
        public static OpcDaDataType FromLegacyName(string xsdType)
        {
            if (string.IsNullOrWhiteSpace(xsdType))
            {
                return null;
            }

            return All.FirstOrDefault(type => type.LegacyNames.Contains(xsdType.Trim(), StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Returns the data type of a VARTYPE without its VT_ARRAY flag, or null for a VARTYPE outside the binding.</summary>
        public static OpcDaDataType FromVarType(int vt)
        {
            int element = vt & ~VtArray;
            return All.FirstOrDefault(type => type.VarType == element);
        }

        /// <summary>Returns the data type of a CLR type, such as the canonical data type TitaniumAS reports, or null.</summary>
        public static OpcDaDataType FromClrType(Type type)
        {
            if (type == null)
            {
                return null;
            }

            Type element = type.IsArray ? type.GetElementType() : type;
            return All.FirstOrDefault(candidate => candidate.ClrType == element);
        }

        /// <summary>
        /// Converts a value COM interop returned for a VARIANT into the value delivered to the application:
        /// VT_DATE becomes an RFC 3339 date-time in the time zone <paramref name="timeZoneMinutes"/> (UTC when
        /// null), VT_CY a number, and a SAFEARRAY an array whose elements follow the same rules.
        /// </summary>
        public static object FromVariant(object value, int? timeZoneMinutes = null)
        {
            switch (value)
            {
                case null:
                    return null;
                case DateTime dateTime:
                    return FormatDate(dateTime, timeZoneMinutes);
                case decimal currency:
                    return (double)currency;
                case string:
                    return value;
                case DateTime[] dates:
                    return dates.Select(date => FormatDate(date, timeZoneMinutes)).ToArray();
                case decimal[] currencies:
                    return currencies.Select(currency => (double)currency).ToArray();
                case Array array when array.Rank == 1 && (array.GetType().GetElementType() == typeof(object)):
                    object[] elements = new object[array.Length];
                    for (int i = 0; i < array.Length; i++)
                    {
                        elements[i] = FromVariant(array.GetValue(i), timeZoneMinutes);
                    }

                    return elements;
                default:
                    return value;
            }
        }

        /// <summary>True when an integer value, or an element of an integer array, cannot be represented exactly as a JSON number.</summary>
        public static bool ExceedsJsonPrecision(object value)
        {
            switch (value)
            {
                case long signed:
                    return signed > MaxSafeInteger || signed < -MaxSafeInteger;
                case ulong unsigned:
                    return unsigned > MaxSafeInteger;
                case Array array when array is long[] || array is ulong[] || array is object[]:
                    foreach (object element in array)
                    {
                        if (ExceedsJsonPrecision(element))
                        {
                            return true;
                        }
                    }

                    return false;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Converts a value supplied by the application into the value written to the server: of
        /// <paramref name="type"/> (or an array of it) when the Form requests a data type, otherwise unchanged.
        /// VT_DATE values are RFC 3339 date-times and are converted into the time zone <paramref name="timeZoneMinutes"/>.
        /// </summary>
        public static object ToVariant(object value, OpcDaDataType type, bool isArray, int? timeZoneMinutes = null)
        {
            if (type == null || value == null)
            {
                return value;
            }

            if (isArray)
            {
                if (value is string || value is not IEnumerable elements)
                {
                    throw new ArgumentException($"A value of {type.Term} with opcdav:array must be an array.");
                }

                List<object> converted = new();
                foreach (object element in elements)
                {
                    converted.Add(ToVariant(element, type, false, timeZoneMinutes));
                }

                Array array = Array.CreateInstance(type.ClrType, converted.Count);
                for (int i = 0; i < converted.Count; i++)
                {
                    array.SetValue(converted[i], i);
                }

                return array;
            }

            if (value is not string && value is IEnumerable)
            {
                throw new ArgumentException($"A value of {type.Term} without opcdav:array must not be an array.");
            }

            if (type == Date)
            {
                return ParseDate(value, timeZoneMinutes);
            }

            if (type == Bool && value is string text)
            {
                return bool.Parse(text);
            }

            if (type == Bstr)
            {
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            }

            // Convert.ChangeType rejects out-of-range values with an OverflowException rather than truncating them.
            return Convert.ChangeType(value, type.ClrType, CultureInfo.InvariantCulture);
        }

        /// <summary>Formats a VT_DATE value, which has no time zone, as an RFC 3339 date-time in the given time zone.</summary>
        public static string FormatDate(DateTime value, int? timeZoneMinutes)
        {
            DateTime unspecified = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
            int minutes = timeZoneMinutes ?? 0;
            if (minutes == 0)
            {
                return unspecified.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + "Z";
            }

            DateTimeOffset local = new(unspecified, TimeSpan.FromMinutes(minutes));
            return local.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);
        }

        /// <summary>Formats a UTC time as an RFC 3339 date-time in UTC, as in the examples of the bindings.</summary>
        public static string FormatUtc(DateTime value)
        {
            DateTime utc = value.Kind switch
            {
                DateTimeKind.Local => value.ToUniversalTime(),
                DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
                _ => value
            };

            return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        }

        private static DateTime ParseDate(object value, int? timeZoneMinutes)
        {
            DateTimeOffset instant = value switch
            {
                DateTimeOffset offset => offset,
                DateTime dateTime => dateTime.Kind == DateTimeKind.Local
                    ? new DateTimeOffset(dateTime)
                    : new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
                string text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                _ => throw new ArgumentException($"A value of {Date.Term} must be an RFC 3339 date-time.")
            };

            return DateTime.SpecifyKind(instant.ToOffset(TimeSpan.FromMinutes(timeZoneMinutes ?? 0)).DateTime, DateTimeKind.Unspecified);
        }
    }
}
