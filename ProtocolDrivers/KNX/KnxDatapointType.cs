namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using System;
    using System.Buffers.Binary;
    using System.Globalization;
    using System.IO;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>The kind of value a KNX datapoint type maps to in a Thing Description.</summary>
    public enum KnxValueKind
    {
        Boolean,
        Integer,
        Number,
        String
    }

    /// <summary>
    /// The value of a group telegram. Datapoint types of up to 6 bits travel in the low bits of the APCI
    /// octet; <see cref="IsShort"/> is then set and <see cref="Data"/> holds that one value.
    /// </summary>
    public sealed record KnxGroupData(byte[] Data, bool IsShort)
    {
        public static KnxGroupData Short(int value) => new([(byte)(value & 0x3F)], true);

        public override string ToString()
        {
            return IsShort ? $"short 0x{Data[0]:X2}" : Convert.ToHexString(Data);
        }
    }

    /// <summary>
    /// A KNX datapoint type (DPT), main number and optional subtype, with its encoding as defined in
    /// KNX Standard Volume 3, Part 7, Chapter 2 "Datapoint Types".
    /// </summary>
    public sealed partial class KnxDatapointType : IEquatable<KnxDatapointType>
    {
        /// <summary>
        /// The largest value of the KNX 2-byte float, DPT 9, that can be written: 670760.96 would be encoded
        /// as 0x7FFF, which is the "invalid data" value.
        /// </summary>
        public const double MaxFloat16 = 670433.28;

        /// <summary>The minimum value of the KNX 2-byte float, DPT 9.</summary>
        public const double MinFloat16 = -671088.64;

        private static readonly Encoding s_latin1 = Encoding.Latin1;

        private KnxDatapointType(int main, int? sub)
        {
            Main = main;
            Sub = sub;
        }

        public int Main { get; }

        public int? Sub { get; }

        /// <summary>True when the value fits into the 6 bits of the APCI octet (DPT 1, 2 and 3).</summary>
        public bool IsShort => Main is 1 or 2 or 3;

        /// <summary>The number of octets following the APCI octet; 0 for short types.</summary>
        public int DataLength => Main switch
        {
            1 or 2 or 3 => 0,
            4 or 5 or 6 or 17 or 18 or 20 => 1,
            7 or 8 or 9 => 2,
            10 or 11 or 232 => 3,
            12 or 13 or 14 => 4,
            16 => 14,
            29 => 8,
            _ => throw new InvalidOperationException($"DPT {this} is not supported.")
        };

        public KnxValueKind Kind
        {
            get
            {
                if (Main == 1)
                {
                    return KnxValueKind.Boolean;
                }

                if (Main is 4 or 10 or 11 or 16)
                {
                    return KnxValueKind.String;
                }

                if ((Main is 9 or 14) || IsScaled)
                {
                    return KnxValueKind.Number;
                }

                return KnxValueKind.Integer;
            }
        }

        /// <summary>DPT 5.001 (0-100 %), 5.003 (0-360 °) and 8.010 (percent difference) scale their raw value.</summary>
        private bool IsScaled => (Main == 5 && Sub is 1 or 3) || (Main == 8 && Sub == 10);

        [GeneratedRegex(@"^\s*(?:DPST-(?<main>\d{1,3})-(?<sub>\d{1,5})|(?:DPT[-\s]?)?(?<main>\d{1,3})(?:\.(?<sub>\d{1,5}))?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex DptPattern();

        /// <summary>
        /// Parses a datapoint type written as <c>9.001</c>, <c>9</c>, <c>DPT9.001</c>, <c>DPT-9</c> or as the ETS
        /// identifier <c>DPST-9-1</c>; returns null on success, otherwise the reason it is invalid.
        /// </summary>
        public static string TryParse(string text, out KnxDatapointType dpt)
        {
            dpt = null;
            Match match = DptPattern().Match(text ?? string.Empty);
            if (!match.Success)
            {
                return $"The datapoint type {text} is not of the form main.sub, such as 9.001, or DPST-main-sub.";
            }

            int main = int.Parse(match.Groups["main"].Value, CultureInfo.InvariantCulture);
            int? sub = match.Groups["sub"].Success ? int.Parse(match.Groups["sub"].Value, CultureInfo.InvariantCulture) : null;
            if (main is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 16 or 17 or 18 or 20 or 29 or 232))
            {
                return $"The datapoint type {text} is not supported; supported are DPT 1-14, 16, 17, 18, 20, 29 and 232.";
            }

            dpt = new KnxDatapointType(main, sub);
            return null;
        }

        public static KnxDatapointType Parse(string text)
        {
            string problem = TryParse(text, out KnxDatapointType dpt);
            return problem == null ? dpt : throw new ArgumentException(problem, nameof(text));
        }

        public override string ToString()
        {
            return Sub.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{Main}.{Sub.Value:000}") : Main.ToString(CultureInfo.InvariantCulture);
        }

        public bool Equals(KnxDatapointType other) => (other != null) && (Main == other.Main) && (Sub == other.Sub);

        public override bool Equals(object obj) => Equals(obj as KnxDatapointType);

        public override int GetHashCode() => HashCode.Combine(Main, Sub);

        /// <summary>Decodes the value of a group telegram.</summary>
        /// <exception cref="InvalidDataException">The telegram does not carry a value of this type.</exception>
        public object Decode(KnxGroupData value)
        {
            ArgumentNullException.ThrowIfNull(value);
            byte[] data = value.Data ?? [];

            if (IsShort)
            {
                // some devices send a short value in an extra octet; the value is then in that octet
                if (data.Length < 1)
                {
                    throw new InvalidDataException($"The telegram carries no value for DPT {this}.");
                }

                int raw = data[0];
                return Main switch
                {
                    1 => (raw & 0x01) != 0,
                    2 => raw & 0x03,
                    _ => raw & 0x0F
                };
            }

            if (value.IsShort || (data.Length < DataLength))
            {
                throw new InvalidDataException($"The telegram carries {(value.IsShort ? "a 6-bit value" : $"{data.Length} octets")}, but DPT {this} has {DataLength}.");
            }

            ReadOnlySpan<byte> span = data.AsSpan(0, DataLength);
            switch (Main)
            {
                case 4:
                    return (Sub == 2 ? s_latin1 : Encoding.ASCII).GetString(span);

                case 5:
                    return Sub switch
                    {
                        1 => Math.Round(span[0] * 100.0 / 255.0, 1),
                        3 => Math.Round(span[0] * 360.0 / 255.0, 1),
                        _ => (object)(int)span[0]
                    };

                case 6:
                    return (int)(sbyte)span[0];

                case 7:
                    return (int)BinaryPrimitives.ReadUInt16BigEndian(span);

                case 8:
                    short signed = BinaryPrimitives.ReadInt16BigEndian(span);
                    return Sub == 10 ? signed / 100.0 : (object)(int)signed;

                case 9:
                    return DecodeFloat16(BinaryPrimitives.ReadUInt16BigEndian(span));

                case 10:
                    int hour = span[0] & 0x1F;
                    int minute = span[1] & 0x3F;
                    int second = span[2] & 0x3F;
                    if ((hour > 23) || (minute > 59) || (second > 59))
                    {
                        throw new InvalidDataException($"The telegram carries the invalid time {hour}:{minute}:{second}.");
                    }

                    return string.Create(CultureInfo.InvariantCulture, $"{hour:00}:{minute:00}:{second:00}");

                case 11:
                    int day = span[0] & 0x1F;
                    int month = span[1] & 0x0F;
                    int year = span[2] & 0x7F;
                    year += (year >= 90) ? 1900 : 2000;
                    if ((day < 1) || (month < 1) || (month > 12) || (day > DateTime.DaysInMonth(year, month)))
                    {
                        throw new InvalidDataException($"The telegram carries the invalid date {year}-{month}-{day}.");
                    }

                    return string.Create(CultureInfo.InvariantCulture, $"{year:0000}-{month:00}-{day:00}");

                case 12:
                    return (long)BinaryPrimitives.ReadUInt32BigEndian(span);

                case 13:
                    return BinaryPrimitives.ReadInt32BigEndian(span);

                case 14:
                    return BinaryPrimitives.ReadSingleBigEndian(span);

                case 16:
                    string text = (Sub == 1 ? s_latin1 : Encoding.ASCII).GetString(span);
                    int end = text.IndexOf('\0', StringComparison.Ordinal);
                    return end >= 0 ? text[..end] : text;

                case 17:
                    return span[0] & 0x3F;

                case 18:
                case 20:
                    return (int)span[0];

                case 29:
                    return BinaryPrimitives.ReadInt64BigEndian(span);

                case 232:
                    return (span[0] << 16) | (span[1] << 8) | span[2];

                default:
                    throw new InvalidOperationException($"DPT {this} is not supported.");
            }
        }

        /// <summary>Encodes a value as the data of a group telegram.</summary>
        /// <exception cref="ArgumentException">The value cannot be represented in this type.</exception>
        public KnxGroupData Encode(object value)
        {
            if (value == null)
            {
                throw new ArgumentException($"A null value cannot be written as DPT {this}.", nameof(value));
            }

            switch (Main)
            {
                case 1:
                    return KnxGroupData.Short(ToBoolean(value) ? 1 : 0);

                case 2:
                    return KnxGroupData.Short((int)ToInteger(value, 0, 3));

                case 3:
                    return KnxGroupData.Short((int)ToInteger(value, 0, 15));

                case 4:
                    string character = ToText(value);
                    if (character.Length != 1)
                    {
                        throw new ArgumentException($"DPT {this} holds exactly one character.", nameof(value));
                    }

                    return Long(EncodeText(character, 1, Sub == 2));

                case 5:
                    return Long([Sub switch
                    {
                        1 => (byte)Math.Round(ToNumber(value, 0, 100) * 255.0 / 100.0, MidpointRounding.AwayFromZero),
                        3 => (byte)Math.Round(ToNumber(value, 0, 360) * 255.0 / 360.0, MidpointRounding.AwayFromZero),
                        _ => (byte)ToInteger(value, 0, 255)
                    }]);

                case 6:
                    return Long([(byte)(sbyte)ToInteger(value, sbyte.MinValue, sbyte.MaxValue)]);

                case 7:
                    return Long(BigEndian16((ushort)ToInteger(value, 0, ushort.MaxValue)));

                case 8:
                    short signed = Sub == 10
                        ? (short)Math.Round(ToNumber(value, -327.68, 327.67) * 100.0, MidpointRounding.AwayFromZero)
                        : (short)ToInteger(value, short.MinValue, short.MaxValue);
                    return Long(BigEndian16((ushort)signed));

                case 9:
                    return Long(BigEndian16(EncodeFloat16(ToNumber(value, MinFloat16, MaxFloat16))));

                case 10:
                    return Long(EncodeTime(value));

                case 11:
                    return Long(EncodeDate(value));

                case 12:
                {
                    byte[] data = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(data, (uint)ToInteger(value, 0, uint.MaxValue));
                    return Long(data);
                }

                case 13:
                {
                    byte[] data = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(data, (int)ToInteger(value, int.MinValue, int.MaxValue));
                    return Long(data);
                }

                case 14:
                {
                    double number = ToNumber(value, float.MinValue, float.MaxValue);
                    byte[] data = new byte[4];
                    BinaryPrimitives.WriteSingleBigEndian(data, (float)number);
                    return Long(data);
                }

                case 16:
                    string text = ToText(value);
                    if (text.Length > 14)
                    {
                        throw new ArgumentException($"DPT {this} holds at most 14 characters.", nameof(value));
                    }

                    return Long(EncodeText(text, 14, Sub == 1));

                case 17:
                    return Long([(byte)ToInteger(value, 0, 63)]);

                case 18:
                    long sceneControl = ToInteger(value, 0, 255);
                    if ((sceneControl & 0x40) != 0)
                    {
                        throw new ArgumentException($"DPT {this} is the learn bit (0x80) and a scene number 0-63; bit 0x40 is reserved.", nameof(value));
                    }

                    return Long([(byte)sceneControl]);

                case 20:
                    return Long([(byte)ToInteger(value, 0, 255)]);

                case 29:
                {
                    byte[] data = new byte[8];
                    BinaryPrimitives.WriteInt64BigEndian(data, ToInteger(value, long.MinValue, long.MaxValue));
                    return Long(data);
                }

                case 232:
                    long rgb = (value is string color && color.StartsWith('#'))
                        ? ParseColor(color)
                        : ToInteger(value, 0, 0xFFFFFF);
                    return Long([(byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb]);

                default:
                    throw new InvalidOperationException($"DPT {this} is not supported.");
            }
        }

        /// <summary>Decodes the KNX 2-byte float: 0.01 * M * 2^E, with a 12-bit two's complement mantissa.</summary>
        public static double DecodeFloat16(ushort raw)
        {
            if (raw == 0x7FFF)
            {
                // the "invalid data" value of DPT 9
                return double.NaN;
            }

            int mantissa = raw & 0x07FF;
            if ((raw & 0x8000) != 0)
            {
                mantissa -= 0x0800;
            }

            int exponent = (raw >> 11) & 0x0F;
            return mantissa * (1 << exponent) / 100.0;
        }

        /// <summary>Encodes the KNX 2-byte float with the smallest exponent that holds the value.</summary>
        public static ushort EncodeFloat16(double value)
        {
            if (double.IsNaN(value) || (value < MinFloat16) || (value > MaxFloat16))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"A KNX 2-byte float is {MinFloat16} to {MaxFloat16}.");
            }

            double scaled = value * 100.0;
            int exponent = 0;
            long mantissa = (long)Math.Round(scaled, MidpointRounding.AwayFromZero);
            while ((mantissa < -2048) || (mantissa > 2047))
            {
                exponent++;
                mantissa = (long)Math.Round(scaled / (1 << exponent), MidpointRounding.AwayFromZero);
            }

            if (exponent > 15)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The value does not fit a KNX 2-byte float.");
            }

            int raw = (exponent << 11) | (int)(mantissa & 0x07FF);
            if (mantissa < 0)
            {
                raw |= 0x8000;
            }

            return (ushort)raw;
        }

        private static KnxGroupData Long(byte[] data) => new(data, false);

        private static byte[] BigEndian16(ushort value) => [(byte)(value >> 8), (byte)value];

        private bool ToBoolean(object value)
        {
            switch (value)
            {
                case bool flag:
                    return flag;

                case string text:
                    string trimmed = text.Trim();
                    if (bool.TryParse(trimmed, out bool parsed))
                    {
                        return parsed;
                    }

                    if (trimmed is "1" || trimmed.Equals("on", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (trimmed is "0" || trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    break;

                default:
                    if (IsNumeric(value))
                    {
                        return ToInteger(value, 0, 1) != 0;
                    }

                    break;
            }

            throw new ArgumentException($"The value {value} is not a boolean for DPT {this}.", nameof(value));
        }

        private long ToInteger(object value, long minimum, long maximum)
        {
            decimal number;
            try
            {
                number = value switch
                {
                    bool flag => flag ? 1 : 0,
                    string text => decimal.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture),
                    float or double => (decimal)Convert.ToDouble(value, CultureInfo.InvariantCulture),
                    _ when IsNumeric(value) => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                    _ => throw new FormatException()
                };
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
            {
                throw new ArgumentException($"The value {value} is not an integer for DPT {this}.", nameof(value), ex);
            }

            if (number != decimal.Truncate(number))
            {
                throw new ArgumentException($"The value {value} is not an integer for DPT {this}.", nameof(value));
            }

            if ((number < minimum) || (number > maximum))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"DPT {this} holds {minimum} to {maximum}.");
            }

            return (long)number;
        }

        private double ToNumber(object value, double minimum, double maximum)
        {
            double number;
            try
            {
                number = value switch
                {
                    string text => double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture),
                    bool => throw new FormatException(),
                    _ when IsNumeric(value) => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                    _ => throw new FormatException()
                };
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
            {
                throw new ArgumentException($"The value {value} is not a number for DPT {this}.", nameof(value), ex);
            }

            if (!double.IsFinite(number) || (number < minimum) || (number > maximum))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, string.Create(CultureInfo.InvariantCulture, $"DPT {this} holds {minimum} to {maximum}."));
            }

            return number;
        }

        private static string ToText(object value)
        {
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        private byte[] EncodeText(string text, int length, bool latin1)
        {
            byte[] data = new byte[length];
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c > (latin1 ? 0xFF : 0x7F))
                {
                    throw new ArgumentException($"The character '{c}' cannot be written as DPT {this}, which is {(latin1 ? "ISO 8859-1" : "ASCII")}.", nameof(text));
                }

                data[i] = (byte)c;
            }

            return data;
        }

        private byte[] EncodeTime(object value)
        {
            int day = 0;
            TimeSpan time;
            switch (value)
            {
                case DateTime dateTime:
                    // KNX numbers the days from Monday = 1 to Sunday = 7
                    day = dateTime.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)dateTime.DayOfWeek;
                    time = dateTime.TimeOfDay;
                    break;

                case TimeSpan span:
                    time = span;
                    break;

                case TimeOnly timeOnly:
                    time = timeOnly.ToTimeSpan();
                    break;

                default:
                    if (!TimeSpan.TryParseExact(ToText(value).Trim(), [@"hh\:mm\:ss", @"hh\:mm", @"h\:mm\:ss", @"h\:mm"], CultureInfo.InvariantCulture, out time))
                    {
                        throw new ArgumentException($"The value {value} is not a time of day HH:mm:ss for DPT {this}.", nameof(value));
                    }

                    break;
            }

            if ((time < TimeSpan.Zero) || (time >= TimeSpan.FromDays(1)))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"DPT {this} is a time of day.");
            }

            return [(byte)((day << 5) | time.Hours), (byte)time.Minutes, (byte)time.Seconds];
        }

        private byte[] EncodeDate(object value)
        {
            DateTime date = value switch
            {
                DateTime dateTime => dateTime,
                DateOnly dateOnly => dateOnly.ToDateTime(TimeOnly.MinValue),
                _ => DateTime.TryParseExact(ToText(value).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
                    ? parsed
                    : throw new ArgumentException($"The value {value} is not a date yyyy-MM-dd for DPT {this}.", nameof(value))
            };

            if ((date.Year < 1990) || (date.Year > 2089))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"DPT {this} holds the years 1990 to 2089.");
            }

            return [(byte)date.Day, (byte)date.Month, (byte)(date.Year % 100)];
        }

        private long ParseColor(string color)
        {
            if ((color.Length != 7) || !int.TryParse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
            {
                throw new ArgumentException($"The color {color} is not of the form #RRGGBB for DPT {this}.", nameof(color));
            }

            return rgb;
        }

        private static bool IsNumeric(object value)
        {
            return value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;
        }
    }
}
