namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Buffers.Binary;
    using System.Collections;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>The application tags of BACnet (Clause 20.2.1.4).</summary>
    public static class BACnetApplicationTag
    {
        public const int Null = 0;
        public const int Boolean = 1;
        public const int Unsigned = 2;
        public const int Signed = 3;
        public const int Real = 4;
        public const int Double = 5;
        public const int OctetString = 6;
        public const int CharacterString = 7;
        public const int BitString = 8;
        public const int Enumerated = 9;
        public const int Date = 10;
        public const int Time = 11;
        public const int ObjectIdentifier = 12;
    }

    /// <summary>A decoded tag header.</summary>
    public readonly record struct BACnetTag(int Number, bool IsContext, bool IsOpening, bool IsClosing, int Lvt, int Length, int HeaderLength);

    /// <summary>Encodes BACnet tagged values (Clause 20.2).</summary>
    public sealed class BACnetWriter
    {
        private readonly List<byte> _bytes = new();

        public int Length => _bytes.Count;

        public byte[] ToArray() => _bytes.ToArray();

        public void Raw(byte[] bytes) => _bytes.AddRange(bytes ?? []);

        public void Opening(int number) => Header(number, true, 6, 0);

        public void Closing(int number) => Header(number, true, 7, 0);

        public void Null(int? context = null) => Primitive(BACnetApplicationTag.Null, [], context);

        public void Boolean(bool value, int? context = null)
        {
            if (context is int tag)
            {
                Primitive(tag, [(byte)(value ? 1 : 0)], tag);
            }
            else
            {
                Header(BACnetApplicationTag.Boolean, false, value ? 1 : 0, 0);
            }
        }

        public void Unsigned(ulong value, int? context = null) => Primitive(BACnetApplicationTag.Unsigned, BACnetCodec.UnsignedBytes(value), context);

        public void Signed(long value, int? context = null) => Primitive(BACnetApplicationTag.Signed, BACnetCodec.SignedBytes(value), context);

        public void Real(float value, int? context = null)
        {
            byte[] content = new byte[4];
            BinaryPrimitives.WriteSingleBigEndian(content, value);
            Primitive(BACnetApplicationTag.Real, content, context);
        }

        public void Double(double value, int? context = null)
        {
            byte[] content = new byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(content, value);
            Primitive(BACnetApplicationTag.Double, content, context);
        }

        public void OctetString(byte[] value, int? context = null) => Primitive(BACnetApplicationTag.OctetString, value, context);

        public void CharacterString(string value, int? context = null)
        {
            byte[] text = Encoding.UTF8.GetBytes(value ?? string.Empty);
            byte[] content = new byte[text.Length + 1];
            text.CopyTo(content, 1);
            Primitive(BACnetApplicationTag.CharacterString, content, context);
        }

        public void BitString(bool[] bits, int? context = null) => Primitive(BACnetApplicationTag.BitString, BACnetCodec.BitStringBytes(bits), context);

        public void Enumerated(ulong value, int? context = null) => Primitive(BACnetApplicationTag.Enumerated, BACnetCodec.UnsignedBytes(value), context);

        public void Date(byte[] value, int? context = null) => Primitive(BACnetApplicationTag.Date, value, context);

        public void Time(byte[] value, int? context = null) => Primitive(BACnetApplicationTag.Time, value, context);

        public void ObjectIdentifier(uint objectType, uint instance, int? context = null)
        {
            byte[] content = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(content, ((objectType & 0x3FF) << 22) | (instance & 0x3FFFFF));
            Primitive(BACnetApplicationTag.ObjectIdentifier, content, context);
        }

        /// <summary>Writes a primitive with its application tag, or with the context tag when one is given.</summary>
        public void Primitive(int applicationTag, byte[] content, int? context)
        {
            content ??= [];
            Header(context ?? applicationTag, context.HasValue, content.Length < 5 ? content.Length : 5, content.Length);
            _bytes.AddRange(content);
        }

        private void Header(int number, bool context, int lvt, int length)
        {
            if (number < 0 || number > 254)
            {
                throw new ArgumentOutOfRangeException(nameof(number), "A BACnet tag number is 0 to 254.");
            }

            _bytes.Add((byte)((number < 15 ? number << 4 : 0xF0) | (context ? 0x08 : 0) | lvt));
            if (number >= 15)
            {
                _bytes.Add((byte)number);
            }

            if (lvt != 5)
            {
                return;
            }

            if (length < 254)
            {
                _bytes.Add((byte)length);
            }
            else if (length <= ushort.MaxValue)
            {
                _bytes.Add(254);
                _bytes.Add((byte)(length >> 8));
                _bytes.Add((byte)length);
            }
            else
            {
                _bytes.Add(255);
                _bytes.Add((byte)(length >> 24));
                _bytes.Add((byte)(length >> 16));
                _bytes.Add((byte)(length >> 8));
                _bytes.Add((byte)length);
            }
        }
    }

    /// <summary>Decodes BACnet tagged values (Clause 20.2).</summary>
    public sealed class BACnetReader
    {
        private readonly byte[] _data;

        private readonly int _end;

        public BACnetReader(byte[] data, int offset = 0, int? length = null)
        {
            _data = data ?? [];
            Position = offset;
            _end = length.HasValue ? offset + length.Value : _data.Length;
            if (Position < 0 || _end > _data.Length || Position > _end)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }
        }

        public int Position { get; private set; }

        public bool AtEnd => Position >= _end;

        public BACnetTag Peek()
        {
            int position = Position;
            if (position >= _end)
            {
                throw new FormatException("The BACnet data ends where a tag is expected.");
            }

            byte first = _data[position++];
            int number = first >> 4;
            if (number == 15)
            {
                number = Byte(ref position);
            }

            bool context = (first & 0x08) != 0;
            int lvt = first & 0x07;
            if (context && lvt == 6)
            {
                return new BACnetTag(number, true, true, false, lvt, 0, position - Position);
            }

            if (context && lvt == 7)
            {
                return new BACnetTag(number, true, false, true, lvt, 0, position - Position);
            }

            int length = lvt;
            if (!context && number == BACnetApplicationTag.Boolean)
            {
                length = 0;
            }
            else if (lvt == 5)
            {
                length = Byte(ref position);
                if (length == 254)
                {
                    length = (Byte(ref position) << 8) | Byte(ref position);
                }
                else if (length == 255)
                {
                    long wide = ((long)Byte(ref position) << 24) | ((long)Byte(ref position) << 16) | ((long)Byte(ref position) << 8) | (long)Byte(ref position);
                    length = wide > int.MaxValue ? int.MaxValue : (int)wide;
                }
            }

            if (length > _end - position)
            {
                throw new FormatException("A BACnet value is longer than the data that holds it.");
            }

            return new BACnetTag(number, context, false, false, lvt, length, position - Position);
        }

        public BACnetTag ReadTag()
        {
            BACnetTag tag = Peek();
            Position += tag.HeaderLength;
            return tag;
        }

        /// <summary>Reads the content of the primitive whose tag was just read.</summary>
        public byte[] ReadContent(BACnetTag tag)
        {
            byte[] content = new byte[tag.Length];
            Array.Copy(_data, Position, content, 0, tag.Length);
            Position += tag.Length;
            return content;
        }

        /// <summary>Reads a primitive or a constructed element with everything it encloses, as encoded.</summary>
        public byte[] ReadRawElement()
        {
            int start = Position;
            BACnetTag tag = ReadTag();
            if (tag.IsClosing)
            {
                throw new FormatException($"A closing tag [{tag.Number}] is not an element.");
            }

            if (tag.IsOpening)
            {
                while (!(Peek() is { IsClosing: true } closing && closing.Number == tag.Number))
                {
                    ReadRawElement();
                }

                ReadTag();
            }
            else
            {
                Position += tag.Length;
            }

            return _data[start..Position];
        }

        public bool IsOpening(int number) => !AtEnd && Peek() is { IsOpening: true } tag && tag.Number == number;

        public bool IsClosing(int number) => !AtEnd && Peek() is { IsClosing: true } tag && tag.Number == number;

        public bool IsClosingAny => !AtEnd && Peek().IsClosing;

        /// <summary>True when the next element is the context-tagged primitive or opening tag <paramref name="number"/>.</summary>
        public bool IsContext(int number) => !AtEnd && Peek() is { IsContext: true, IsClosing: false } tag && tag.Number == number;

        public void ExpectOpening(int number)
        {
            if (!IsOpening(number))
            {
                throw new FormatException($"The opening tag [{number}] is missing.");
            }

            ReadTag();
        }

        public void ExpectClosing(int number)
        {
            if (!IsClosing(number))
            {
                throw new FormatException($"The closing tag [{number}] is missing.");
            }

            ReadTag();
        }

        /// <summary>Reads the content of the context-tagged primitive <paramref name="number"/>.</summary>
        public byte[] ReadContext(int number)
        {
            if (AtEnd || Peek() is not { IsContext: true, IsOpening: false, IsClosing: false } tag || tag.Number != number)
            {
                throw new FormatException($"The context tag [{number}] is missing.");
            }

            return ReadContent(ReadTag());
        }

        public ulong ReadContextUnsigned(int number) => BACnetCodec.DecodeUnsigned(ReadContext(number));

        public (uint Type, uint Instance) ReadContextObjectId(int number) => BACnetCodec.DecodeObjectId(ReadContext(number));

        /// <summary>Reads an application-tagged primitive and returns its tag and content.</summary>
        public byte[] ReadApplication(out BACnetTag tag)
        {
            tag = ReadTag();
            if (tag.IsContext)
            {
                throw new FormatException($"An application tag is expected where the context tag [{tag.Number}] is.");
            }

            return ReadContent(tag);
        }

        private int Byte(ref int position)
        {
            if (position >= _end)
            {
                throw new FormatException("The BACnet data ends within a tag.");
            }

            return _data[position++];
        }
    }

    /// <summary>
    /// The mapping between BACnet values and the logical values of the binding: the WoT Data Schema table of the
    /// binding, with the value maps, the date and time formats and the binary representations of octet strings.
    /// Logical values are null, bool, ulong, long, float, double, string, int bit numbers, List&lt;object&gt; and
    /// Dictionary&lt;string, object&gt;.
    /// </summary>
    public static class BACnetCodec
    {
        private static readonly Regex s_date = new(@"^\s*(?<y>\*|[0-9]{4,})-(?<m>\*|O|E|[0-9]{2})-(?<d>\*|O|E|L|[0-9]{2})(\s*\((?<w>[1-7*])\))?\s*$", RegexOptions.CultureInvariant);

        private static readonly Regex s_time = new(@"^\s*(?<h>\*|[0-9]{2}):(?<m>\*|[0-9]{2}):(?<s>\*|[0-9]{2})(\.(?<f>[0-9]+|\*))?(Z|[+-][0-9]{2}:[0-9]{2})?\s*$", RegexOptions.CultureInvariant);

        private static readonly Regex s_weekNDay = new(@"^\s*(?<m>\*|O|E|1[0-2]|0[1-9])-(?<w>\*|01|08|15|22|29|L7|B7|B14|B21)-(?<d>\*|[1-7])\s*$", RegexOptions.CultureInvariant);

        private static readonly string[] s_weeks = ["01", "08", "15", "22", "29", "L7", "B7", "B14", "B21"];

        public static byte[] UnsignedBytes(ulong value)
        {
            int length = 1;
            while (length < 8 && (value >> (8 * length)) != 0)
            {
                length++;
            }

            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++)
            {
                bytes[length - 1 - i] = (byte)(value >> (8 * i));
            }

            return bytes;
        }

        public static byte[] SignedBytes(long value)
        {
            int length = 1;
            while (length < 8 && (value < -(1L << ((8 * length) - 1)) || value >= (1L << ((8 * length) - 1))))
            {
                length++;
            }

            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++)
            {
                bytes[length - 1 - i] = (byte)(value >> (8 * i));
            }

            return bytes;
        }

        public static byte[] BitStringBytes(bool[] bits)
        {
            bits ??= [];
            byte[] bytes = new byte[1 + ((bits.Length + 7) / 8)];
            bytes[0] = (byte)((8 - (bits.Length % 8)) % 8);
            for (int i = 0; i < bits.Length; i++)
            {
                if (bits[i])
                {
                    bytes[1 + (i / 8)] |= (byte)(0x80 >> (i % 8));
                }
            }

            return bytes;
        }

        public static ulong DecodeUnsigned(byte[] content)
        {
            if (content.Length is 0 or > 8)
            {
                throw new FormatException($"An unsigned value of {content.Length} octets is not valid.");
            }

            ulong value = 0;
            foreach (byte b in content)
            {
                value = (value << 8) | b;
            }

            return value;
        }

        public static long DecodeSigned(byte[] content)
        {
            if (content.Length is 0 or > 8)
            {
                throw new FormatException($"A signed value of {content.Length} octets is not valid.");
            }

            long value = (sbyte)content[0];
            for (int i = 1; i < content.Length; i++)
            {
                value = (value << 8) | content[i];
            }

            return value;
        }

        public static float DecodeReal(byte[] content) => content.Length == 4
            ? BinaryPrimitives.ReadSingleBigEndian(content)
            : throw new FormatException($"A Real of {content.Length} octets is not valid.");

        public static double DecodeDouble(byte[] content) => content.Length == 8
            ? BinaryPrimitives.ReadDoubleBigEndian(content)
            : throw new FormatException($"A Double of {content.Length} octets is not valid.");

        public static string DecodeCharacterString(byte[] content)
        {
            if (content.Length == 0)
            {
                throw new FormatException("A CharacterString has no character set.");
            }

            return content[0] switch
            {
                0 => Encoding.UTF8.GetString(content, 1, content.Length - 1),
                3 => new UTF32Encoding(true, false).GetString(content, 1, content.Length - 1),
                4 => Encoding.BigEndianUnicode.GetString(content, 1, content.Length - 1),
                5 => Encoding.Latin1.GetString(content, 1, content.Length - 1),
                _ => throw new FormatException($"The character set {content[0]} of a CharacterString is not supported.")
            };
        }

        public static bool[] DecodeBitString(byte[] content)
        {
            if (content.Length == 0 || content[0] > 7 || (content.Length == 1 && content[0] != 0))
            {
                throw new FormatException("A BitString is not valid.");
            }

            int count = ((content.Length - 1) * 8) - content[0];
            bool[] bits = new bool[count];
            for (int i = 0; i < count; i++)
            {
                bits[i] = (content[1 + (i / 8)] & (0x80 >> (i % 8))) != 0;
            }

            return bits;
        }

        public static (uint Type, uint Instance) DecodeObjectId(byte[] content)
        {
            if (content.Length != 4)
            {
                throw new FormatException($"An ObjectIdentifier of {content.Length} octets is not valid.");
            }

            uint value = BinaryPrimitives.ReadUInt32BigEndian(content);
            return (value >> 22, value & 0x3FFFFF);
        }

        /// <summary>Decodes the value of a property, as the type describes it, into its logical value.</summary>
        public static object Decode(byte[] data, BACnetDataType type, uint device)
        {
            BACnetReader reader = new(data);
            object value = DecodeValue(reader, type ?? BACnetDataType.Any, null, device);
            if (!reader.AtEnd && type != null && !type.IsConstructed)
            {
                // an array property read without an index holds more elements than the type describes
                List<object> values = [value];
                while (!reader.AtEnd)
                {
                    values.Add(DecodeValue(reader, type ?? BACnetDataType.Any, null, device));
                }

                return values;
            }

            return value;
        }

        public static object Decode(BACnetReader reader, BACnetDataType type, int? contextTag, uint device) =>
            DecodeValue(reader, type ?? BACnetDataType.Any, contextTag, device);

        /// <summary>Encodes a logical value as the type describes it.</summary>
        public static byte[] Encode(object value, BACnetDataType type, uint device)
        {
            BACnetWriter writer = new();
            Encode(writer, type, value, null, device);
            return writer.ToArray();
        }

        public static void Encode(BACnetWriter writer, BACnetDataType type, object value, int? contextTag, uint device) =>
            EncodeValue(writer, type ?? BACnetDataType.Any, ToToken(value), contextTag, device);

        /// <summary>The application tag the type is encoded with, or null for the constructed types.</summary>
        public static int? ApplicationTagOf(BACnetTypeKind kind) => kind switch
        {
            BACnetTypeKind.Null => BACnetApplicationTag.Null,
            BACnetTypeKind.Boolean => BACnetApplicationTag.Boolean,
            BACnetTypeKind.Unsigned => BACnetApplicationTag.Unsigned,
            BACnetTypeKind.Signed => BACnetApplicationTag.Signed,
            BACnetTypeKind.Real => BACnetApplicationTag.Real,
            BACnetTypeKind.Double => BACnetApplicationTag.Double,
            BACnetTypeKind.OctetString or BACnetTypeKind.WeekNDay => BACnetApplicationTag.OctetString,
            BACnetTypeKind.String => BACnetApplicationTag.CharacterString,
            BACnetTypeKind.BitString => BACnetApplicationTag.BitString,
            BACnetTypeKind.Enumerated => BACnetApplicationTag.Enumerated,
            BACnetTypeKind.Date => BACnetApplicationTag.Date,
            BACnetTypeKind.Time => BACnetApplicationTag.Time,
            BACnetTypeKind.ObjectIdentifier => BACnetApplicationTag.ObjectIdentifier,
            _ => null
        };

        /// <summary>The type of an application tag, which a write of an Any value uses once a read has shown it.</summary>
        public static BACnetTypeKind? KindOf(int applicationTag) => applicationTag switch
        {
            BACnetApplicationTag.Null => BACnetTypeKind.Null,
            BACnetApplicationTag.Boolean => BACnetTypeKind.Boolean,
            BACnetApplicationTag.Unsigned => BACnetTypeKind.Unsigned,
            BACnetApplicationTag.Signed => BACnetTypeKind.Signed,
            BACnetApplicationTag.Real => BACnetTypeKind.Real,
            BACnetApplicationTag.Double => BACnetTypeKind.Double,
            BACnetApplicationTag.OctetString => BACnetTypeKind.OctetString,
            BACnetApplicationTag.CharacterString => BACnetTypeKind.String,
            BACnetApplicationTag.BitString => BACnetTypeKind.BitString,
            BACnetApplicationTag.Enumerated => BACnetTypeKind.Enumerated,
            BACnetApplicationTag.Date => BACnetTypeKind.Date,
            BACnetApplicationTag.Time => BACnetTypeKind.Time,
            BACnetApplicationTag.ObjectIdentifier => BACnetTypeKind.ObjectIdentifier,
            _ => null
        };

        private static object DecodeValue(BACnetReader reader, BACnetDataType type, int? contextTag, uint device)
        {
            if (contextTag is int context)
            {
                if (type.IsConstructed)
                {
                    reader.ExpectOpening(context);
                    object inner = DecodeInner(reader, type, device);
                    reader.ExpectClosing(context);
                    return inner;
                }

                BACnetTag tag = reader.Peek();
                if (!tag.IsContext || tag.IsOpening || tag.IsClosing || tag.Number != context)
                {
                    throw new FormatException($"The context tag [{context}] is missing.");
                }

                reader.ReadTag();
                return DecodePrimitive(type, tag, reader.ReadContent(tag), device);
            }

            return DecodeInner(reader, type, device);
        }

        private static object DecodeInner(BACnetReader reader, BACnetDataType type, uint device)
        {
            switch (type.Kind)
            {
                case BACnetTypeKind.Any:
                    List<object> items = new();
                    while (!reader.AtEnd && !reader.IsClosingAny)
                    {
                        items.Add(DecodeAnyElement(reader, device));
                    }

                    return items.Count switch
                    {
                        0 => null,
                        1 => items[0],
                        _ => items
                    };

                case BACnetTypeKind.Sequence:
                    Dictionary<string, object> fields = new(StringComparer.Ordinal);
                    foreach (BACnetNamedMember member in type.NamedMembers ?? [])
                    {
                        if (reader.AtEnd || reader.IsClosingAny || (member.ContextTag is int tag && !reader.IsContext(tag)))
                        {
                            continue;
                        }

                        fields[member.FieldName] = DecodeValue(reader, member.DataType ?? BACnetDataType.Any, member.ContextTag, device);
                    }

                    if (type.IsISO8601)
                    {
                        string date = fields.GetValueOrDefault(type.NamedMembers[0].FieldName) as string;
                        string time = fields.GetValueOrDefault(type.NamedMembers[1].FieldName) as string;
                        return time == null ? date : date + "T" + time;
                    }

                    return fields;

                case BACnetTypeKind.SequenceOf:
                case BACnetTypeKind.List:
                    List<object> elements = new();
                    while (!reader.AtEnd && !reader.IsClosingAny)
                    {
                        elements.Add(DecodeValue(reader, type.Member ?? BACnetDataType.Any, null, device));
                    }

                    return elements;

                case BACnetTypeKind.Choice:
                    BACnetTag next = reader.Peek();
                    BACnetNamedMember chosen = next.IsContext
                        ? type.NamedMembers?.FirstOrDefault(m => m.ContextTag == next.Number)
                        : type.NamedMembers?.FirstOrDefault(m => m.ContextTag == null
                            && (m.DataType == null || m.DataType.IsConstructed || ApplicationTagOf(m.DataType.Kind) == next.Number));
                    if (chosen == null)
                    {
                        return next.IsContext
                            ? throw new FormatException($"The context tag [{next.Number}] is no alternative of the Choice.")
                            : DecodeAnyElement(reader, device);
                    }

                    return DecodeValue(reader, chosen.DataType ?? BACnetDataType.Any, chosen.ContextTag, device);

                default:
                    BACnetTag primitive = reader.Peek();
                    if (primitive.IsContext)
                    {
                        throw new FormatException($"An application tag is expected where the context tag [{primitive.Number}] is.");
                    }

                    reader.ReadTag();
                    byte[] content = reader.ReadContent(primitive);
                    return ApplicationTagOf(type.Kind) == primitive.Number
                        ? DecodePrimitive(type, primitive, content, device)
                        : DecodeApplication(primitive, content, device);
            }
        }

        private static object DecodePrimitive(BACnetDataType type, BACnetTag tag, byte[] content, uint device)
        {
            switch (type.Kind)
            {
                case BACnetTypeKind.Null:
                    return null;
                case BACnetTypeKind.Boolean:
                    bool flag = tag.IsContext ? content.Length == 1 && content[0] != 0 : tag.Lvt == 1;
                    return type.MapToLogical(flag ? 1 : 0) ?? flag;
                case BACnetTypeKind.Unsigned:
                case BACnetTypeKind.Enumerated:
                    ulong number = DecodeUnsigned(content);
                    return (number <= long.MaxValue ? type.MapToLogical((long)number) : null) ?? number;
                case BACnetTypeKind.Signed:
                    return DecodeSigned(content);
                case BACnetTypeKind.Real:
                    return DecodeReal(content);
                case BACnetTypeKind.Double:
                    return DecodeDouble(content);
                case BACnetTypeKind.OctetString:
                    return FormatOctets(content, type.BinaryRepresentation);
                case BACnetTypeKind.String:
                    return DecodeCharacterString(content);
                case BACnetTypeKind.BitString:
                    bool[] bits = DecodeBitString(content);
                    if (type.FlagArray)
                    {
                        return bits.Select(bit => (object)(bit ? 1 : 0)).ToList();
                    }

                    List<object> set = new();
                    for (int i = 0; i < bits.Length; i++)
                    {
                        if (bits[i])
                        {
                            set.Add(type.MapToLogical(i) ?? i);
                        }
                    }

                    return set;
                case BACnetTypeKind.Date:
                    return FormatDate(content);
                case BACnetTypeKind.Time:
                    return FormatTime(content);
                case BACnetTypeKind.ObjectIdentifier:
                    (uint objectType, uint instance) = DecodeObjectId(content);
                    return BACnetUri.ObjectIri(device, objectType, instance);
                case BACnetTypeKind.WeekNDay:
                    return FormatWeekNDay(content);
                default:
                    throw new FormatException($"The type {type.Kind} is not a primitive type.");
            }
        }

        private static object DecodeAnyElement(BACnetReader reader, uint device)
        {
            BACnetTag tag = reader.ReadTag();
            string key = tag.Number.ToString(CultureInfo.InvariantCulture);
            if (tag.IsOpening)
            {
                List<object> items = new();
                while (!reader.IsClosing(tag.Number))
                {
                    items.Add(DecodeAnyElement(reader, device));
                }

                reader.ReadTag();
                return new Dictionary<string, object>(StringComparer.Ordinal) { [key] = items.Count == 1 ? items[0] : items };
            }

            if (tag.IsClosing)
            {
                throw new FormatException($"The closing tag [{tag.Number}] has no opening tag.");
            }

            byte[] content = reader.ReadContent(tag);
            return tag.IsContext
                ? new Dictionary<string, object>(StringComparer.Ordinal) { [key] = Convert.ToHexString(content) }
                : DecodeApplication(tag, content, device);
        }

        private static object DecodeApplication(BACnetTag tag, byte[] content, uint device)
        {
            BACnetTypeKind? kind = KindOf(tag.Number);
            return kind == null
                ? Convert.ToHexString(content)
                : DecodePrimitive(BACnetDataType.Of(kind.Value), tag, content, device);
        }

        private static void EncodeValue(BACnetWriter writer, BACnetDataType type, JToken value, int? contextTag, uint device)
        {
            if (type.IsConstructed)
            {
                if (contextTag is int context)
                {
                    writer.Opening(context);
                    EncodeInner(writer, type, value, device);
                    writer.Closing(context);
                }
                else
                {
                    EncodeInner(writer, type, value, device);
                }

                return;
            }

            EncodePrimitive(writer, type, value, contextTag, device);
        }

        private static void EncodeInner(BACnetWriter writer, BACnetDataType type, JToken value, uint device)
        {
            switch (type.Kind)
            {
                case BACnetTypeKind.Any:
                    EncodeAny(writer, value);
                    return;

                case BACnetTypeKind.Sequence:
                    if (type.IsISO8601)
                    {
                        string text = value?.Type == JTokenType.String ? (string)value : throw new ArgumentException($"The date-time {Describe(value)} is not a string.");
                        int separator = text.IndexOf('T', StringComparison.Ordinal);
                        if (separator < 0)
                        {
                            throw new ArgumentException($"The date-time {text} has no T between the date and the time.");
                        }

                        value = new JObject
                        {
                            [type.NamedMembers[0].FieldName] = text.Substring(0, separator),
                            [type.NamedMembers[1].FieldName] = text.Substring(separator + 1)
                        };
                    }

                    if (Parsed(value) is not JObject fields)
                    {
                        throw new ArgumentException($"The value {Describe(value)} of a Sequence is not an object.");
                    }

                    foreach (JProperty field in fields.Properties())
                    {
                        if (type.NamedMembers.All(member => member.FieldName != field.Name))
                        {
                            throw new ArgumentException($"The field {field.Name} is not a member of the Sequence.");
                        }
                    }

                    foreach (BACnetNamedMember member in type.NamedMembers)
                    {
                        if (fields.TryGetValue(member.FieldName, StringComparison.Ordinal, out JToken field))
                        {
                            EncodeValue(writer, member.DataType ?? BACnetDataType.Any, field, member.ContextTag, device);
                        }
                    }

                    return;

                case BACnetTypeKind.SequenceOf:
                case BACnetTypeKind.List:
                    if (Parsed(value) is not JArray elements)
                    {
                        throw new ArgumentException($"The value {Describe(value)} of a {type.Kind} is not an array.");
                    }

                    foreach (JToken element in elements)
                    {
                        EncodeValue(writer, type.Member ?? BACnetDataType.Any, element, null, device);
                    }

                    return;

                case BACnetTypeKind.Choice:
                    JToken parsed = Parsed(value);
                    if (parsed is JObject { Count: 1 } named && type.NamedMembers.FirstOrDefault(m => m.FieldName == named.Properties().First().Name) is BACnetNamedMember selected)
                    {
                        EncodeValue(writer, selected.DataType ?? BACnetDataType.Any, named.Properties().First().Value, selected.ContextTag, device);
                        return;
                    }

                    ArgumentException last = null;
                    foreach (BACnetNamedMember member in type.NamedMembers)
                    {
                        BACnetWriter attempt = new();
                        try
                        {
                            EncodeValue(attempt, member.DataType ?? BACnetDataType.Any, value, member.ContextTag, device);
                            writer.Raw(attempt.ToArray());
                            return;
                        }
                        catch (ArgumentException ex)
                        {
                            last = ex;
                        }
                    }

                    throw new ArgumentException($"The value {Describe(value)} fits no alternative of the Choice. {last?.Message}", last);
            }
        }

        private static void EncodePrimitive(BACnetWriter writer, BACnetDataType type, JToken value, int? context, uint device)
        {
            switch (type.Kind)
            {
                case BACnetTypeKind.Null:
                    if (value != null && value.Type != JTokenType.Null)
                    {
                        throw new ArgumentException($"The value {Describe(value)} of a Null is not null.");
                    }

                    writer.Null(context);
                    return;

                case BACnetTypeKind.Boolean:
                    writer.Boolean(ToBoolean(type, value), context);
                    return;

                case BACnetTypeKind.Unsigned:
                    writer.Unsigned(ToUnsigned(type, value), context);
                    return;

                case BACnetTypeKind.Enumerated:
                    writer.Enumerated(ToUnsigned(type, value), context);
                    return;

                case BACnetTypeKind.Signed:
                    writer.Signed(ToSigned(value), context);
                    return;

                case BACnetTypeKind.Real:
                    double real = ToDouble(value);
                    if (double.IsFinite(real) && (real > float.MaxValue || real < float.MinValue))
                    {
                        throw new ArgumentException($"The value {real.ToString(CultureInfo.InvariantCulture)} is beyond the range of a Real.");
                    }

                    writer.Real((float)real, context);
                    return;

                case BACnetTypeKind.Double:
                    writer.Double(ToDouble(value), context);
                    return;

                case BACnetTypeKind.OctetString:
                    writer.OctetString(value?.Type == JTokenType.Bytes ? (byte[])value : ParseOctets(ToText(value), type.BinaryRepresentation), context);
                    return;

                case BACnetTypeKind.String:
                    writer.CharacterString(ToText(value), context);
                    return;

                case BACnetTypeKind.BitString:
                    writer.BitString(ToBits(type, value), context);
                    return;

                case BACnetTypeKind.Date:
                    writer.Date(ParseDate(ToText(value)), context);
                    return;

                case BACnetTypeKind.Time:
                    writer.Time(ParseTime(ToText(value)), context);
                    return;

                case BACnetTypeKind.WeekNDay:
                    writer.OctetString(ParseWeekNDay(ToText(value)), context);
                    return;

                case BACnetTypeKind.ObjectIdentifier:
                    string iri = ToText(value);
                    if (!BACnetUri.TryParseObjectIri(iri, out _, out uint objectType, out uint instance)
                        && !BACnetUri.TryParseObjectIri(BACnetUri.Scheme + "://.this/" + iri, out _, out objectType, out instance))
                    {
                        throw new ArgumentException($"The object identifier {iri} is neither bacnet://device/object-type,instance nor object-type,instance.");
                    }

                    writer.ObjectIdentifier(objectType, instance, context);
                    return;
            }
        }

        /// <summary>Encodes a value without a data type by its JSON type, as the application tags that fit it best.</summary>
        private static void EncodeAny(BACnetWriter writer, JToken value)
        {
            switch (value?.Type ?? JTokenType.Null)
            {
                case JTokenType.Null:
                case JTokenType.Undefined:
                    writer.Null();
                    return;
                case JTokenType.Boolean:
                    writer.Boolean((bool)value);
                    return;
                case JTokenType.Integer:
                    if (value.ToObject<decimal>() >= 0)
                    {
                        writer.Unsigned(value.ToObject<ulong>());
                    }
                    else
                    {
                        writer.Signed((long)value);
                    }

                    return;
                case JTokenType.Float:
                    writer.Real((float)(double)value);
                    return;
                case JTokenType.String:
                    writer.CharacterString((string)value);
                    return;
                case JTokenType.Bytes:
                    writer.OctetString((byte[])value);
                    return;
                case JTokenType.Array:
                    foreach (JToken element in (JArray)value)
                    {
                        EncodeAny(writer, element);
                    }

                    return;
                default:
                    throw new ArgumentException($"The value {Describe(value)} has no bacv:hasDataType that tells how to encode it.");
            }
        }

        private static bool ToBoolean(BACnetDataType type, JToken value)
        {
            if (type.ValueMap != null && type.TryMapToProtocol(value, out long mapped) && type.ValueMap.Any(e => JToken.DeepEquals(e.Logical, value)))
            {
                return mapped != 0;
            }

            switch (value?.Type)
            {
                case JTokenType.Boolean:
                    return (bool)value;
                case JTokenType.Integer when (long)value is 0 or 1:
                    return (long)value == 1;
                case JTokenType.Float when (double)value is 0 or 1:
                    return (double)value == 1;
                case JTokenType.String when bool.TryParse((string)value, out bool parsed):
                    return parsed;
                default:
                    throw new ArgumentException($"The value {Describe(value)} is not a Boolean.");
            }
        }

        private static ulong ToUnsigned(BACnetDataType type, JToken value)
        {
            if (value?.Type == JTokenType.Integer && value.ToObject<decimal>() > long.MaxValue && value.ToObject<decimal>() <= ulong.MaxValue)
            {
                return value.ToObject<ulong>();
            }

            if (type.TryMapToProtocol(value, out long protocol))
            {
                return (ulong)protocol;
            }

            throw new ArgumentException(type.ValueMap == null
                ? $"The value {Describe(value)} is not a non-negative integer."
                : $"The value {Describe(value)} is neither a logical value of the value map nor a non-negative integer.");
        }

        private static long ToSigned(JToken value)
        {
            switch (value?.Type)
            {
                case JTokenType.Integer:
                    return value.ToObject<decimal>() is decimal big && big >= long.MinValue && big <= long.MaxValue
                        ? (long)big
                        : throw new ArgumentException($"The value {Describe(value)} is beyond the range of a Signed.");
                case JTokenType.Float when Math.Floor((double)value) == (double)value && Math.Abs((double)value) < 9.2e18:
                    return (long)(double)value;
                case JTokenType.String when long.TryParse((string)value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed):
                    return parsed;
                default:
                    throw new ArgumentException($"The value {Describe(value)} is not an integer.");
            }
        }

        private static double ToDouble(JToken value)
        {
            switch (value?.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    return (double)value;
                case JTokenType.String when double.TryParse((string)value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed):
                    return parsed;
                default:
                    throw new ArgumentException($"The value {Describe(value)} is not a number.");
            }
        }

        private static string ToText(JToken value) => value switch
        {
            null => throw new ArgumentException("The value is null."),
            JValue { Type: JTokenType.Null } => throw new ArgumentException("The value is null."),
            JValue { Type: JTokenType.String } text => (string)text,
            JValue primitive => Convert.ToString(primitive.Value, CultureInfo.InvariantCulture),
            _ => throw new ArgumentException($"The value {Describe(value)} is not a string.")
        };

        private static bool[] ToBits(BACnetDataType type, JToken value)
        {
            if (Parsed(value) is not JArray items)
            {
                throw new ArgumentException($"The value {Describe(value)} of a BitString is not an array of bit numbers.");
            }

            List<int> set = new();
            foreach (JToken item in items)
            {
                if (!type.TryMapToProtocol(item, out long bit) || bit > 4095)
                {
                    throw new ArgumentException($"The bit {Describe(item)} is neither a logical value of the value map nor a bit number.");
                }

                set.Add((int)bit);
            }

            int length = Math.Max(set.Count == 0 ? 0 : set.Max() + 1, type.ValueMap == null || type.ValueMap.Count == 0 ? 0 : (int)type.ValueMap.Max(e => e.Protocol) + 1);
            bool[] bits = new bool[length];
            foreach (int bit in set)
            {
                bits[bit] = true;
            }

            return bits;
        }

        /// <summary>A JSON text where an object or an array is expected, as OPC UA String variables hold them.</summary>
        private static JToken Parsed(JToken value)
        {
            if (value?.Type == JTokenType.String && ((string)value).TrimStart() is { Length: > 0 } text && (text[0] == '{' || text[0] == '['))
            {
                try
                {
                    return ParseJson(text);
                }
                catch (JsonReaderException)
                {
                    return value;
                }
            }

            return value;
        }

        /// <summary>
        /// A JSON text as a token that keeps date and time texts as strings, so that they reach BACnet exactly as written.
        /// </summary>
        public static JToken ParseJson(string text)
        {
            using JsonTextReader reader = new(new System.IO.StringReader(text)) { DateParseHandling = DateParseHandling.None };
            JToken token = JToken.ReadFrom(reader);
            if (reader.Read())
            {
                throw new JsonReaderException("Additional text after the JSON value.");
            }

            return token;
        }

        /// <summary>A JSON object text as an object that keeps date and time texts as strings.</summary>
        public static JObject ParseJsonObject(string text) =>
            ParseJson(text) as JObject ?? throw new JsonReaderException("The JSON text is not an object.");

        private static string Describe(JToken value) => value == null ? "null" : value.ToString(Formatting.None);

        /// <summary>Converts a value of the host (CLR values, arrays and dictionaries) to JSON.</summary>
        public static JToken ToToken(object value)
        {
            switch (value)
            {
                case null:
                    return JValue.CreateNull();
                case JToken token:
                    return token;
                case string text:
                    return new JValue(text);
                case byte[] bytes:
                    return new JValue(bytes);
                case IDictionary<string, object> dictionary:
                    JObject result = new();
                    foreach (KeyValuePair<string, object> entry in dictionary)
                    {
                        result[entry.Key] = ToToken(entry.Value);
                    }

                    return result;
                case IDictionary dictionary:
                    JObject converted = new();
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        converted[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = ToToken(entry.Value);
                    }

                    return converted;
                case IEnumerable sequence:
                    return new JArray(sequence.Cast<object>().Select(ToToken));
                case bool or float or double or decimal or sbyte or byte or short or ushort or int or uint or long or ulong:
                    return new JValue(value);
                case DateTime time:
                    return new JValue(time.ToString("o", CultureInfo.InvariantCulture));
                default:
                    try
                    {
                        return JToken.FromObject(value);
                    }
                    catch (JsonException)
                    {
                        return new JValue(value.ToString());
                    }
            }
        }

        /// <summary>
        /// Converts a logical value to the value of an OPC UA variable: structures are dictionaries when the variable
        /// has a structured DataType and JSON text otherwise, homogeneous arrays are typed arrays, and integers are
        /// the narrowest of Int32/UInt32 and Int64/UInt64.
        /// </summary>
        public static object ToHost(object logical, bool structured)
        {
            switch (logical)
            {
                case null:
                    return null;
                case Dictionary<string, object> fields:
                    return structured ? ToHostFields(fields) : JsonConvert.SerializeObject(fields);
                case List<object> items:
                    if (items.Count > 0 && items.All(item => item is Dictionary<string, object>))
                    {
                        return structured
                            ? items.Select(item => (IDictionary<string, object>)ToHostFields((Dictionary<string, object>)item)).ToArray()
                            : items.Select(item => JsonConvert.SerializeObject(item)).ToArray();
                    }

                    if (items.Any(item => item is null or List<object> or Dictionary<string, object>))
                    {
                        return JsonConvert.SerializeObject(items);
                    }

                    object[] scalars = items.Select(item => ToHost(item, structured)).ToArray();
                    Type elementType = scalars.Length == 0 ? typeof(string) : scalars[0].GetType();
                    if (scalars.Any(item => item.GetType() != elementType))
                    {
                        if (!scalars.All(item => item is int or uint or long or ulong or float or double))
                        {
                            return JsonConvert.SerializeObject(items);
                        }

                        elementType = typeof(double);
                        scalars = scalars.Select(item => (object)Convert.ToDouble(item, CultureInfo.InvariantCulture)).ToArray();
                    }

                    Array array = Array.CreateInstance(elementType, scalars.Length);
                    for (int i = 0; i < scalars.Length; i++)
                    {
                        array.SetValue(scalars[i], i);
                    }

                    return array;
                case ulong unsigned:
                    return unsigned <= uint.MaxValue ? (uint)unsigned : (object)unsigned;
                case long signed:
                    return signed is >= int.MinValue and <= int.MaxValue ? (int)signed : (object)signed;
                default:
                    return logical;
            }
        }

        private static Dictionary<string, object> ToHostFields(Dictionary<string, object> fields)
        {
            Dictionary<string, object> result = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> field in fields)
            {
                result[field.Key] = ToHost(field.Value, true);
            }

            return result;
        }

        public static string FormatOctets(byte[] content, string representation) => representation switch
        {
            "dotted-decimal" => string.Join(".", content.Select(b => b.ToString(CultureInfo.InvariantCulture))),
            "base64" => Convert.ToBase64String(content),
            _ => Convert.ToHexString(content)
        };

        public static byte[] ParseOctets(string text, string representation)
        {
            text = text?.Trim() ?? string.Empty;
            try
            {
                switch (representation)
                {
                    case "dotted-decimal":
                        if (text.Length == 0)
                        {
                            return [];
                        }

                        return text.Split('.').Select(part => byte.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
                    case "base64":
                        return Convert.FromBase64String(text);
                    default:
                        return Convert.FromHexString(text.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal));
                }
            }
            catch (FormatException ex)
            {
                throw new ArgumentException($"The value {text} is not an octet string in the {representation ?? "hex"} representation.", ex);
            }
            catch (OverflowException ex)
            {
                throw new ArgumentException($"The value {text} is not an octet string in the {representation} representation.", ex);
            }
        }

        /// <summary>Formats a Date as YYYY-MM-DD, with * for any, O and E for odd and even, L for the last day, and the day of week in parentheses when the date does not imply it.</summary>
        public static string FormatDate(byte[] content)
        {
            if (content.Length != 4)
            {
                throw new FormatException($"A Date of {content.Length} octets is not valid.");
            }

            string year = content[0] == 255 ? "*" : (1900 + content[0]).ToString(CultureInfo.InvariantCulture);
            string month = content[1] switch
            {
                255 => "*",
                13 => "O",
                14 => "E",
                _ => content[1].ToString("D2", CultureInfo.InvariantCulture)
            };
            string day = content[2] switch
            {
                255 => "*",
                32 => "L",
                33 => "O",
                34 => "E",
                _ => content[2].ToString("D2", CultureInfo.InvariantCulture)
            };

            string date = $"{year}-{month}-{day}";
            if (content[3] is >= 1 and <= 7)
            {
                bool implied = content[0] != 255 && content[1] is >= 1 and <= 12 && content[2] is >= 1 and <= 31
                    && TryDayOfWeek(1900 + content[0], content[1], content[2], out int dayOfWeek) && dayOfWeek == content[3];
                if (!implied)
                {
                    date += " (" + content[3].ToString(CultureInfo.InvariantCulture) + ")";
                }
            }

            return date;
        }

        public static byte[] ParseDate(string text)
        {
            Match match = s_date.Match(text ?? string.Empty);
            if (!match.Success)
            {
                throw new ArgumentException($"The date {text} is not of the form YYYY-MM-DD with an optional day of week (1-7) in parentheses.");
            }

            byte year = 255;
            if (match.Groups["y"].Value != "*")
            {
                int number = int.Parse(match.Groups["y"].Value, CultureInfo.InvariantCulture);
                year = number is >= 1900 and <= 2154 ? (byte)(number - 1900) : throw new ArgumentException($"The year of the date {text} is not from 1900 to 2154.");
            }

            byte month = match.Groups["m"].Value switch
            {
                "*" => 255,
                "O" => 13,
                "E" => 14,
                string m when int.Parse(m, CultureInfo.InvariantCulture) is >= 1 and <= 12 => byte.Parse(m, CultureInfo.InvariantCulture),
                _ => throw new ArgumentException($"The month of the date {text} is not from 01 to 12.")
            };

            byte day = match.Groups["d"].Value switch
            {
                "*" => 255,
                "L" => 32,
                "O" => 33,
                "E" => 34,
                string d when int.Parse(d, CultureInfo.InvariantCulture) is >= 1 and <= 31 => byte.Parse(d, CultureInfo.InvariantCulture),
                _ => throw new ArgumentException($"The day of the date {text} is not from 01 to 31.")
            };

            byte dayOfWeek = 255;
            if (match.Groups["w"].Success && match.Groups["w"].Value != "*")
            {
                dayOfWeek = byte.Parse(match.Groups["w"].Value, CultureInfo.InvariantCulture);
            }
            else if (!match.Groups["w"].Success && year != 255 && month <= 12 && day <= 31)
            {
                dayOfWeek = TryDayOfWeek(1900 + year, month, day, out int computed)
                    ? (byte)computed
                    : throw new ArgumentException($"The date {text} does not exist.");
            }

            return [year, month, day, dayOfWeek];
        }

        /// <summary>Formats a Time as HH:MM:SS with * for any and the hundredths as a fraction when they are not 0.</summary>
        public static string FormatTime(byte[] content)
        {
            if (content.Length != 4)
            {
                throw new FormatException($"A Time of {content.Length} octets is not valid.");
            }

            static string Part(byte value) => value == 255 ? "*" : value.ToString("D2", CultureInfo.InvariantCulture);
            string time = $"{Part(content[0])}:{Part(content[1])}:{Part(content[2])}";
            return content[3] is 0 or 255 ? time : time + "." + content[3].ToString("D2", CultureInfo.InvariantCulture);
        }

        public static byte[] ParseTime(string text)
        {
            Match match = s_time.Match(text ?? string.Empty);
            if (!match.Success)
            {
                throw new ArgumentException($"The time {text} is not of the form HH:MM:SS with an optional fraction.");
            }

            static byte Part(string value, int max, string what, string text) => value == "*"
                ? (byte)255
                : int.Parse(value, CultureInfo.InvariantCulture) is int number && number <= max
                    ? (byte)number
                    : throw new ArgumentException($"The {what} of the time {text} is greater than {max}.");

            byte hour = Part(match.Groups["h"].Value, 23, "hour", text);
            byte minute = Part(match.Groups["m"].Value, 59, "minute", text);
            byte second = Part(match.Groups["s"].Value, 59, "second", text);
            byte hundredths = second == 255 ? (byte)255 : (byte)0;
            if (match.Groups["f"].Success)
            {
                string fraction = match.Groups["f"].Value;
                hundredths = fraction == "*" ? (byte)255 : byte.Parse(fraction.PadRight(2, '0').Substring(0, 2), CultureInfo.InvariantCulture);
            }

            return [hour, minute, second, hundredths];
        }

        /// <summary>Formats a BACnetWeekNDay as MM-WW-D.</summary>
        public static string FormatWeekNDay(byte[] content)
        {
            if (content.Length != 3)
            {
                throw new FormatException($"A WeekNDay of {content.Length} octets is not valid.");
            }

            string month = content[0] switch
            {
                255 => "*",
                13 => "O",
                14 => "E",
                _ => content[0].ToString("D2", CultureInfo.InvariantCulture)
            };
            string week = content[1] is >= 1 and <= 9 ? s_weeks[content[1] - 1] : content[1] == 255 ? "*" : content[1].ToString(CultureInfo.InvariantCulture);
            string day = content[2] == 255 ? "*" : content[2].ToString(CultureInfo.InvariantCulture);
            return $"{month}-{week}-{day}";
        }

        public static byte[] ParseWeekNDay(string text)
        {
            Match match = s_weekNDay.Match(text ?? string.Empty);
            if (!match.Success)
            {
                throw new ArgumentException($"The value {text} is not a WeekNDay of the form MM-WW-D.");
            }

            byte month = match.Groups["m"].Value switch
            {
                "*" => 255,
                "O" => 13,
                "E" => 14,
                string m => byte.Parse(m, CultureInfo.InvariantCulture)
            };
            string weekText = match.Groups["w"].Value;
            byte week = weekText == "*" ? (byte)255 : (byte)(Array.IndexOf(s_weeks, weekText) + 1);
            byte day = match.Groups["d"].Value == "*" ? (byte)255 : byte.Parse(match.Groups["d"].Value, CultureInfo.InvariantCulture);
            return [month, week, day];
        }

        /// <summary>The BACnet day of week, 1 for Monday to 7 for Sunday.</summary>
        public static int DayOfWeek(DateTime date) => (((int)date.DayOfWeek + 6) % 7) + 1;

        private static bool TryDayOfWeek(int year, int month, int day, out int dayOfWeek)
        {
            dayOfWeek = 0;
            if (day > DateTime.DaysInMonth(year, month))
            {
                return false;
            }

            dayOfWeek = DayOfWeek(new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified));
            return true;
        }
    }
}
