namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Lextm.SharpSnmpLib;
    using System;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Text;
    using System.Xml;

    /// <summary>
    /// Converts between the values of SNMP variables and the CLR values exposed for the
    /// xsd type of a form (<c>Float</c>, <c>Integer</c>, <c>String</c>, ... as in <see cref="Models.TypeString"/>).
    /// </summary>
    public static class SnmpValueCodec
    {
        /// <summary>The TruthValue textual convention of RFC 2579: true(1), false(2).</summary>
        public const int TruthValueTrue = 1;
        public const int TruthValueFalse = 2;

        /// <summary>Converts the value of a variable to the CLR type of <paramref name="xsdType"/>.</summary>
        /// <exception cref="SnmpVariableException">The agent has no such object or instance.</exception>
        /// <exception cref="FormatException">The value cannot be represented as the type.</exception>
        public static object Decode(ISnmpData data, string xsdType)
        {
            ArgumentNullException.ThrowIfNull(data);
            SnmpType syntax = data.TypeCode;
            switch (syntax)
            {
                case SnmpType.NoSuchObject:
                case SnmpType.NoSuchInstance:
                case SnmpType.EndOfMibView:
                    throw new SnmpVariableException(syntax);
                case SnmpType.Null:
                    return null;
            }

            switch (xsdType)
            {
                case "String":
                    return ToText(data);

                case "Boolean":
                    long truth = ToInteger(data);
                    return truth switch
                    {
                        TruthValueTrue => true,
                        TruthValueFalse or 0 => false,
                        _ => throw new FormatException($"{truth} is not a TruthValue: true is 1 and false is 2.")
                    };

                case "Duration":
                    if (data is TimeTicks ticks)
                    {
                        return XmlConvert.ToString(ticks.ToTimeSpan());
                    }

                    throw new FormatException($"A {SnmpSyntax.ToName(syntax)} value cannot be read as xsd:duration.");

                case "DateTime":
                    if (data is OctetString dateAndTime)
                    {
                        return DecodeDateAndTime(dateAndTime.GetRaw());
                    }

                    throw new FormatException($"A {SnmpSyntax.ToName(syntax)} value cannot be read as xsd:dateTime.");

                case "Float":
                    return (float)ToDouble(data);
                case "Double":
                    return ToDouble(data);
                case "Byte":
                    return checked((byte)ToInteger(data));
                case "Short":
                    return checked((short)ToInteger(data));
                case "UnsignedShort":
                    return checked((ushort)ToInteger(data));
                case "Integer":
                    return checked((int)ToInteger(data));
                case "UnsignedInt":
                    return checked((uint)ToInteger(data));
                case "Long":
                    return data is Counter64 big ? checked((long)big.ToUInt64()) : ToInteger(data);
                case "UnsignedLong":
                    return data is Counter64 counter ? counter.ToUInt64() : checked((ulong)ToInteger(data));

                default:
                    throw new NotSupportedException($"The SNMP binding does not support the type {xsdType}.");
            }
        }

        /// <summary>
        /// Converts a CLR value to an SNMP value of <paramref name="syntax"/>. <paramref name="xsdType"/>
        /// tells how strings are interpreted, for example as an xsd:duration for TimeTicks.
        /// </summary>
        public static ISnmpData Encode(object value, SnmpType syntax, string xsdType)
        {
            ArgumentNullException.ThrowIfNull(value);
            CultureInfo invariant = CultureInfo.InvariantCulture;

            switch (syntax)
            {
                case SnmpType.Integer32:
                    if (value is bool flag)
                    {
                        return new Integer32(flag ? TruthValueTrue : TruthValueFalse);
                    }

                    if ((xsdType == "Boolean") && bool.TryParse(value.ToString(), out bool parsedFlag))
                    {
                        return new Integer32(parsedFlag ? TruthValueTrue : TruthValueFalse);
                    }

                    return new Integer32(Convert.ToInt32(value, invariant));

                case SnmpType.Counter32:
                    return new Counter32(Convert.ToUInt32(value, invariant));

                case SnmpType.Gauge32:
                    return new Gauge32(Convert.ToUInt32(value, invariant));

                case SnmpType.Counter64:
                    return new Counter64(Convert.ToUInt64(value, invariant));

                case SnmpType.TimeTicks:
                    if (value is TimeSpan span)
                    {
                        return new TimeTicks(span);
                    }

                    if ((value is string text) && text.TrimStart().StartsWith('P'))
                    {
                        return new TimeTicks(XmlConvert.ToTimeSpan(text.Trim()));
                    }

                    return new TimeTicks(Convert.ToUInt32(value, invariant));

                case SnmpType.OctetString:
                    if (value is byte[] bytes)
                    {
                        return new OctetString(bytes);
                    }

                    if ((value is DateTime when) || ((xsdType == "DateTime") && DateTime.TryParse(value.ToString(), invariant, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out when)))
                    {
                        return new OctetString(EncodeDateAndTime(when));
                    }

                    return new OctetString(Convert.ToString(value, invariant), Encoding.UTF8);

                case SnmpType.ObjectIdentifier:
                    string problem = SnmpOid.TryNormalize(value.ToString(), out string oid);
                    if (problem != null)
                    {
                        throw new FormatException(problem);
                    }

                    return new ObjectIdentifier(oid);

                case SnmpType.IPAddress:
                    return new IP(value.ToString().Trim());

                default:
                    throw new NotSupportedException($"Values of syntax {SnmpSyntax.ToName(syntax)} cannot be written.");
            }
        }

        /// <summary>The text of a value: printable octet strings as text, others in hexadecimal.</summary>
        public static string ToText(ISnmpData data)
        {
            return data switch
            {
                OctetString octets => IsPrintable(octets.GetRaw()) ? Encoding.UTF8.GetString(octets.GetRaw()) : ToHex(octets.GetRaw()),
                Opaque opaque => ToHex(opaque.GetRaw()),
                Integer32 integer => integer.ToInt32().ToString(CultureInfo.InvariantCulture),
                Counter32 counter => counter.ToUInt32().ToString(CultureInfo.InvariantCulture),
                Gauge32 gauge => gauge.ToUInt32().ToString(CultureInfo.InvariantCulture),
                TimeTicks ticks => ticks.ToUInt32().ToString(CultureInfo.InvariantCulture),
                Counter64 big => big.ToUInt64().ToString(CultureInfo.InvariantCulture),
                IP address => new IPAddress(address.GetRaw()).ToString(),
                _ => data.ToString()
            };
        }

        /// <summary>Decodes a DateAndTime (RFC 2579) of 8 or 11 octets to a UTC DateTime.</summary>
        public static DateTime DecodeDateAndTime(byte[] raw)
        {
            if ((raw == null) || ((raw.Length != 8) && (raw.Length != 11)))
            {
                throw new FormatException("A DateAndTime has 8 or 11 octets.");
            }

            int year = (raw[0] << 8) | raw[1];
            DateTime local = new(year, raw[2], raw[3], raw[4], raw[5], raw[6], raw[7] * 100, DateTimeKind.Unspecified);
            if (raw.Length == 8)
            {
                // no offset: the agent's local time, taken as UTC
                return DateTime.SpecifyKind(local, DateTimeKind.Utc);
            }

            if ((raw[8] != '+') && (raw[8] != '-'))
            {
                throw new FormatException("The direction from UTC of a DateAndTime is '+' or '-'.");
            }

            TimeSpan offset = new(raw[9], raw[10], 0);
            return new DateTimeOffset(local, raw[8] == '-' ? -offset : offset).UtcDateTime;
        }

        /// <summary>Encodes a DateTime as an 11-octet DateAndTime (RFC 2579) in UTC.</summary>
        public static byte[] EncodeDateAndTime(DateTime value)
        {
            DateTime utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
            return
            [
                (byte)(utc.Year >> 8), (byte)utc.Year, (byte)utc.Month, (byte)utc.Day,
                (byte)utc.Hour, (byte)utc.Minute, (byte)utc.Second, (byte)(utc.Millisecond / 100),
                (byte)'+', 0, 0
            ];
        }

        private static long ToInteger(ISnmpData data)
        {
            return data switch
            {
                Integer32 integer => integer.ToInt32(),
                Counter32 counter => counter.ToUInt32(),
                Gauge32 gauge => gauge.ToUInt32(),
                TimeTicks ticks => ticks.ToUInt32(),
                Counter64 big => checked((long)big.ToUInt64()),
                OctetString text => long.Parse(Encoding.UTF8.GetString(text.GetRaw()).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture),
                _ => throw new FormatException($"A {SnmpSyntax.ToName(data.TypeCode)} value is not a number.")
            };
        }

        private static double ToDouble(ISnmpData data)
        {
            return data switch
            {
                Counter64 big => big.ToUInt64(),
                OctetString text => double.Parse(Encoding.UTF8.GetString(text.GetRaw()).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture),
                _ => ToInteger(data)
            };
        }

        private static bool IsPrintable(byte[] raw)
        {
            if (raw.Length == 0)
            {
                return true;
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(raw);
            }
            catch (ArgumentException)
            {
                return false;
            }

            // a trailing NUL terminator is common in DisplayStrings
            return text.TrimEnd('\0').All(c => !char.IsControl(c) || (c == '\r') || (c == '\n') || (c == '\t'));
        }

        private static string ToHex(byte[] raw)
        {
            return string.Join(' ', raw.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>The agent returned an exception (noSuchObject, noSuchInstance or endOfMibView) instead of a value.</summary>
    public sealed class SnmpVariableException : Exception
    {
        public SnmpVariableException(SnmpType exception)
            : base(exception switch
            {
                SnmpType.NoSuchObject => "The agent has no such object (noSuchObject).",
                SnmpType.NoSuchInstance => "The agent has no such instance (noSuchInstance).",
                _ => "The OID is beyond the end of the MIB view (endOfMibView)."
            })
        {
            Exception = exception;
        }

        public SnmpType Exception { get; }
    }

    /// <summary>The agent answered a request with an error status.</summary>
    public sealed class SnmpErrorStatusException : Exception
    {
        public SnmpErrorStatusException(ErrorCode status, int index)
            : base($"The agent returned the error {status} (index {index}).")
        {
            Status = status;
            Index = index;
        }

        public ErrorCode Status { get; }

        /// <summary>The 1-based index of the variable binding that caused the error, or 0.</summary>
        public int Index { get; }
    }

    /// <summary>The agent rejected a request with a USM report, for example for wrong credentials.</summary>
    public sealed class SnmpSecurityException : Exception
    {
        public SnmpSecurityException(string message)
            : base(message)
        {
        }
    }
}
