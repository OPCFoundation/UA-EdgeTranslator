namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The encoding of BACnet tagged values (ASHRAE 135 Clause 20.2) and the mapping between BACnet values and the
    /// logical values of the WoT BACnet binding.
    /// </summary>
    public class BACnetCodecTests
    {
        private const uint Device = 1005;

        [Fact]
        public void The_writer_encodes_application_tags_as_clause_20_2_defines()
        {
            BACnetWriter writer = new();
            writer.Null();
            writer.Boolean(true);
            writer.Boolean(false);
            writer.Unsigned(0);
            writer.Unsigned(256);
            writer.Signed(-1);
            writer.Signed(128);
            writer.Signed(-129);
            writer.Real(1f);
            writer.Double(1.0);
            writer.OctetString([1, 2]);
            writer.CharacterString("A");
            writer.BitString([true, false, true]);
            writer.Enumerated(3);
            writer.Date([124, 5, 1, 3]);
            writer.Time([10, 0, 0, 0]);
            writer.ObjectIdentifier(8, Device);

            Assert.Equal(
                [
                    0x00,
                    0x11,
                    0x10,
                    0x21, 0x00,
                    0x22, 0x01, 0x00,
                    0x31, 0xFF,
                    0x32, 0x00, 0x80,
                    0x32, 0xFF, 0x7F,
                    0x44, 0x3F, 0x80, 0x00, 0x00,
                    0x55, 0x08, 0x3F, 0xF0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                    0x62, 0x01, 0x02,
                    0x72, 0x00, 0x41,
                    0x82, 0x05, 0xA0,
                    0x91, 0x03,
                    0xA4, 124, 5, 1, 3,
                    0xB4, 10, 0, 0, 0,
                    0xC4, 0x02, 0x00, 0x03, 0xED
                ],
                writer.ToArray());
            Assert.Equal(writer.ToArray().Length, writer.Length);
        }

        [Fact]
        public void The_writer_encodes_context_tags_and_extended_tag_numbers()
        {
            BACnetWriter writer = new();
            writer.Null(3);
            writer.Boolean(true, 2);
            writer.Unsigned(5, 20);
            writer.Opening(20);
            writer.Closing(20);
            writer.Opening(1);
            writer.Closing(1);
            writer.Raw(null);

            Assert.Equal([0x38, 0x29, 0x01, 0xF9, 0x14, 0x05, 0xFE, 0x14, 0xFF, 0x14, 0x1E, 0x1F], writer.ToArray());
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.Opening(255));
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.Unsigned(1, -1));
        }

        [Theory]
        [InlineData(4, new byte[] { 0x64 })]
        [InlineData(5, new byte[] { 0x65, 5 })]
        [InlineData(253, new byte[] { 0x65, 253 })]
        [InlineData(254, new byte[] { 0x65, 254, 0x00, 0xFE })]
        [InlineData(300, new byte[] { 0x65, 254, 0x01, 0x2C })]
        [InlineData(70000, new byte[] { 0x65, 255, 0x00, 0x01, 0x11, 0x70 })]
        public void Long_values_carry_their_length_in_extended_length_octets(int length, byte[] header)
        {
            byte[] content = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
            BACnetWriter writer = new();
            writer.OctetString(content);
            byte[] encoded = writer.ToArray();

            Assert.Equal(header, encoded[..header.Length]);
            BACnetReader reader = new(encoded);
            Assert.Equal(content, reader.ReadApplication(out BACnetTag tag));
            Assert.Equal(BACnetApplicationTag.OctetString, tag.Number);
            Assert.Equal(length, tag.Length);
            Assert.Equal(header.Length, tag.HeaderLength);
            Assert.True(reader.AtEnd);
        }

        [Fact]
        public void The_unsigned_and_signed_encodings_use_the_fewest_octets()
        {
            Assert.Equal([0x00], BACnetCodec.UnsignedBytes(0));
            Assert.Equal([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], BACnetCodec.UnsignedBytes(ulong.MaxValue));
            Assert.Equal([0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], BACnetCodec.SignedBytes(long.MinValue));
            Assert.Equal(ulong.MaxValue, BACnetCodec.DecodeUnsigned(BACnetCodec.UnsignedBytes(ulong.MaxValue)));
            Assert.Equal(long.MinValue, BACnetCodec.DecodeSigned(BACnetCodec.SignedBytes(long.MinValue)));
            Assert.Equal(-129L, BACnetCodec.DecodeSigned([0xFF, 0x7F]));
            Assert.Equal(127L, BACnetCodec.DecodeSigned([0x7F]));
        }

        [Fact]
        public void Primitive_contents_of_invalid_length_are_rejected()
        {
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeUnsigned([]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeUnsigned(new byte[9]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeSigned([]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeSigned(new byte[9]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeReal(new byte[3]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeDouble(new byte[4]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeObjectId(new byte[3]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeCharacterString([]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeCharacterString([1, 0x41]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeBitString([]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeBitString([8, 0]));
            Assert.Throws<FormatException>(() => BACnetCodec.DecodeBitString([1]));
            Assert.Throws<FormatException>(() => BACnetCodec.FormatDate(new byte[3]));
            Assert.Throws<FormatException>(() => BACnetCodec.FormatTime(new byte[5]));
            Assert.Throws<FormatException>(() => BACnetCodec.FormatWeekNDay(new byte[4]));
        }

        [Fact]
        public void Character_strings_decode_the_character_sets_of_the_standard()
        {
            Assert.Equal("Grüße", BACnetCodec.DecodeCharacterString([0, .. Encoding.UTF8.GetBytes("Grüße")]));
            Assert.Equal("Grüße", BACnetCodec.DecodeCharacterString([3, .. new UTF32Encoding(true, false).GetBytes("Grüße")]));
            Assert.Equal("Grüße", BACnetCodec.DecodeCharacterString([4, .. Encoding.BigEndianUnicode.GetBytes("Grüße")]));
            Assert.Equal("Grüße", BACnetCodec.DecodeCharacterString([5, .. Encoding.Latin1.GetBytes("Grüße")]));
        }

        [Fact]
        public void Bit_strings_round_trip_with_their_unused_bits()
        {
            bool[] bits = [true, false, false, false, false, false, false, false, true, true];

            byte[] content = BACnetCodec.BitStringBytes(bits);

            Assert.Equal([6, 0x80, 0xC0], content);
            Assert.Equal(bits, BACnetCodec.DecodeBitString(content));
            Assert.Equal([0], BACnetCodec.BitStringBytes(null));
            Assert.Empty(BACnetCodec.DecodeBitString([0]));
        }

        [Fact]
        public void The_reader_rejects_offsets_beyond_the_data()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new BACnetReader([1, 2], 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => new BACnetReader([1, 2], 1, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => new BACnetReader([1, 2], -1));
            Assert.True(new BACnetReader(null).AtEnd);
        }

        [Fact]
        public void The_reader_reads_within_the_given_window()
        {
            BACnetReader reader = new([0xFF, 0x21, 0x07, 0x21, 0x08], 1, 2);

            Assert.Equal(1, reader.Position);
            Assert.Equal([0x07], reader.ReadApplication(out BACnetTag tag));
            Assert.Equal(BACnetApplicationTag.Unsigned, tag.Number);
            Assert.True(reader.AtEnd);
            Assert.Throws<FormatException>(() => reader.Peek());
        }

        [Fact]
        public void The_reader_rejects_truncated_data()
        {
            Assert.Throws<FormatException>(() => new BACnetReader([0x62, 0x01]).Peek());
            Assert.Throws<FormatException>(() => new BACnetReader([0xF9]).Peek());
            Assert.Throws<FormatException>(() => new BACnetReader([0x65]).Peek());
            Assert.Throws<FormatException>(() => new BACnetReader([0x65, 254, 0x01]).Peek());
            Assert.Throws<FormatException>(() => new BACnetReader([0x65, 255, 0xFF, 0xFF, 0xFF, 0xFF]).Peek());
        }

        [Fact]
        public void The_reader_tells_opening_closing_and_context_tags_apart()
        {
            BACnetWriter writer = new();
            writer.Opening(3);
            writer.Unsigned(7, 0);
            writer.Boolean(true);
            writer.Closing(3);
            writer.Unsigned(9, 30);
            BACnetReader reader = new(writer.ToArray());

            Assert.True(reader.IsOpening(3));
            Assert.False(reader.IsOpening(4));
            Assert.True(reader.IsContext(3));
            Assert.False(reader.IsClosingAny);
            Assert.Throws<FormatException>(() => reader.ExpectClosing(3));
            Assert.Throws<FormatException>(() => reader.ExpectOpening(4));
            reader.ExpectOpening(3);
            Assert.Throws<FormatException>(() => reader.ReadContext(1));
            Assert.Equal(7ul, reader.ReadContextUnsigned(0));
            Assert.Throws<FormatException>(() => reader.ReadContext(0));
            BACnetTag boolean = reader.Peek();
            Assert.Equal(0, boolean.Length);
            Assert.Equal(1, boolean.Lvt);
            Assert.Empty(reader.ReadApplication(out _));
            Assert.True(reader.IsClosingAny);
            Assert.True(reader.IsClosing(3));
            Assert.False(reader.IsContext(3));
            reader.ExpectClosing(3);
            Assert.True(reader.IsContext(30));
            Assert.Throws<FormatException>(() => reader.ReadApplication(out _));

            BACnetReader empty = new([]);
            Assert.True(empty.AtEnd);
            Assert.False(empty.IsOpening(3));
            Assert.False(empty.IsClosing(3));
            Assert.False(empty.IsClosingAny);
            Assert.False(empty.IsContext(30));
            Assert.Throws<FormatException>(() => new BACnetReader([0x3F]).ReadRawElement());
        }

        [Fact]
        public void A_raw_element_holds_everything_its_opening_tag_encloses()
        {
            BACnetWriter writer = new();
            writer.Opening(2);
            writer.Opening(0);
            writer.Real(1f);
            writer.Closing(0);
            writer.Unsigned(1, 1);
            writer.Closing(2);
            writer.Null();
            byte[] data = writer.ToArray();
            BACnetReader reader = new(data);

            Assert.Equal(data[..^1], reader.ReadRawElement());
            Assert.Equal([0x00], reader.ReadRawElement());
            Assert.True(reader.AtEnd);
        }

        [Theory]
        [InlineData(BACnetTypeKind.Null, BACnetApplicationTag.Null)]
        [InlineData(BACnetTypeKind.Boolean, BACnetApplicationTag.Boolean)]
        [InlineData(BACnetTypeKind.Unsigned, BACnetApplicationTag.Unsigned)]
        [InlineData(BACnetTypeKind.Signed, BACnetApplicationTag.Signed)]
        [InlineData(BACnetTypeKind.Real, BACnetApplicationTag.Real)]
        [InlineData(BACnetTypeKind.Double, BACnetApplicationTag.Double)]
        [InlineData(BACnetTypeKind.OctetString, BACnetApplicationTag.OctetString)]
        [InlineData(BACnetTypeKind.String, BACnetApplicationTag.CharacterString)]
        [InlineData(BACnetTypeKind.BitString, BACnetApplicationTag.BitString)]
        [InlineData(BACnetTypeKind.Enumerated, BACnetApplicationTag.Enumerated)]
        [InlineData(BACnetTypeKind.Date, BACnetApplicationTag.Date)]
        [InlineData(BACnetTypeKind.Time, BACnetApplicationTag.Time)]
        [InlineData(BACnetTypeKind.ObjectIdentifier, BACnetApplicationTag.ObjectIdentifier)]
        public void Each_primitive_type_has_its_application_tag(BACnetTypeKind kind, int tag)
        {
            Assert.Equal(tag, BACnetCodec.ApplicationTagOf(kind));
            Assert.Equal(kind, BACnetCodec.KindOf(tag));
        }

        [Fact]
        public void Constructed_types_and_unknown_tags_have_no_counterpart()
        {
            Assert.Equal(BACnetApplicationTag.OctetString, BACnetCodec.ApplicationTagOf(BACnetTypeKind.WeekNDay));
            Assert.Null(BACnetCodec.ApplicationTagOf(BACnetTypeKind.Sequence));
            Assert.Null(BACnetCodec.ApplicationTagOf(BACnetTypeKind.Any));
            Assert.Null(BACnetCodec.KindOf(13));
        }

        [Fact]
        public void Primitive_types_round_trip_through_the_codec()
        {
            AssertRoundTrip(BACnetTypeKind.Null, null, [0x00]);
            AssertRoundTrip(BACnetTypeKind.Boolean, true, [0x11]);
            AssertRoundTrip(BACnetTypeKind.Unsigned, 300ul, [0x22, 0x01, 0x2C]);
            AssertRoundTrip(BACnetTypeKind.Unsigned, ulong.MaxValue, [0x25, 0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
            AssertRoundTrip(BACnetTypeKind.Enumerated, 2ul, [0x91, 0x02]);
            AssertRoundTrip(BACnetTypeKind.Signed, -5L, [0x31, 0xFB]);
            AssertRoundTrip(BACnetTypeKind.Real, 1.5f, [0x44, 0x3F, 0xC0, 0x00, 0x00]);
            AssertRoundTrip(BACnetTypeKind.Double, -2.0, [0x55, 0x08, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
            AssertRoundTrip(BACnetTypeKind.OctetString, "0A0B", [0x62, 0x0A, 0x0B]);
            AssertRoundTrip(BACnetTypeKind.String, "Fan", [0x74, 0x00, 0x46, 0x61, 0x6E]);
            AssertRoundTrip(BACnetTypeKind.Date, "2024-05-01", [0xA4, 124, 5, 1, 3]);
            AssertRoundTrip(BACnetTypeKind.Time, "10:20:30.40", [0xB4, 10, 20, 30, 40]);
            AssertRoundTrip(BACnetTypeKind.ObjectIdentifier, "bacnet://1005/2,1", [0xC4, 0x00, 0x80, 0x00, 0x01]);
            AssertRoundTrip(BACnetTypeKind.WeekNDay, "05-08-3", [0x63, 5, 2, 3]);
        }

        [Fact]
        public void Octet_strings_use_their_binary_representation()
        {
            BACnetDataType dotted = new() { Kind = BACnetTypeKind.OctetString, BinaryRepresentation = "dotted-decimal" };
            BACnetDataType base64 = new() { Kind = BACnetTypeKind.OctetString, BinaryRepresentation = "base64" };
            BACnetDataType hex = BACnetDataType.Of(BACnetTypeKind.OctetString);

            Assert.Equal([0x64, 10, 0, 0, 1], BACnetCodec.Encode("10.0.0.1", dotted, Device));
            Assert.Equal("10.0.0.1", BACnetCodec.Decode([0x64, 10, 0, 0, 1], dotted, Device));
            Assert.Equal([0x62, 1, 2], BACnetCodec.Encode("AQI=", base64, Device));
            Assert.Equal("AQI=", BACnetCodec.Decode([0x62, 1, 2], base64, Device));
            Assert.Equal([0x63, 1, 2, 3], BACnetCodec.Encode("01-02 03", hex, Device));
            Assert.Equal([0x62, 7, 8], BACnetCodec.Encode(new byte[] { 7, 8 }, hex, Device));
            Assert.Equal([0x60], BACnetCodec.Encode(string.Empty, dotted, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("XYZ", hex, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("10.0.0.300", dotted, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("!!", base64, Device));
            Assert.Empty(BACnetCodec.ParseOctets(null, null));
        }

        [Fact]
        public void Booleans_accept_numbers_text_and_mapped_values()
        {
            BACnetDataType boolean = BACnetDataType.Of(BACnetTypeKind.Boolean);
            BACnetDataType mapped = new()
            {
                Kind = BACnetTypeKind.Boolean,
                ValueMap = [new() { Protocol = 0, Logical = "off" }, new() { Protocol = 1, Logical = "on" }]
            };

            Assert.Equal([0x11], BACnetCodec.Encode(1, boolean, Device));
            Assert.Equal([0x10], BACnetCodec.Encode(0.0, boolean, Device));
            Assert.Equal([0x11], BACnetCodec.Encode("true", boolean, Device));
            Assert.Equal([0x11], BACnetCodec.Encode("on", mapped, Device));
            Assert.Equal("off", BACnetCodec.Decode([0x10], mapped, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(2, boolean, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(0.5, boolean, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("maybe", boolean, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(null, boolean, Device));
        }

        [Fact]
        public void A_context_tagged_boolean_has_one_content_octet()
        {
            BACnetDataType type = BACnetDataType.TaggedSequence(("on", BACnetDataType.Of(BACnetTypeKind.Boolean)));

            Assert.Equal([0x09, 0x01], BACnetCodec.Encode(new Dictionary<string, object> { ["on"] = true }, type, Device));
            Dictionary<string, object> decoded = Assert.IsType<Dictionary<string, object>>(BACnetCodec.Decode([0x09, 0x00], type, Device));
            Assert.Equal(false, decoded["on"]);
        }

        [Fact]
        public void Unsigned_and_enumerated_values_accept_mapped_and_numeric_values()
        {
            BACnetDataType unsigned = BACnetDataType.Of(BACnetTypeKind.Unsigned);
            BACnetDataType mode = new()
            {
                Kind = BACnetTypeKind.Enumerated,
                ValueMap = [new() { Protocol = 1, Logical = "Off" }, new() { Protocol = 2, Logical = "Auto" }]
            };

            Assert.Equal([0x21, 0x07], BACnetCodec.Encode(7.0, unsigned, Device));
            Assert.Equal([0x21, 0x07], BACnetCodec.Encode("7", unsigned, Device));
            Assert.Equal([0x25, 0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFE], BACnetCodec.Encode(ulong.MaxValue - 1, unsigned, Device));
            Assert.Equal([0x91, 0x02], BACnetCodec.Encode("Auto", mode, Device));
            Assert.Equal([0x91, 0x01], BACnetCodec.Encode(1.0, mode, Device));
            Assert.Equal("Off", BACnetCodec.Decode([0x91, 0x01], mode, Device));
            Assert.Equal(9ul, BACnetCodec.Decode([0x91, 0x09], mode, Device));

            ArgumentException negative = Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(-1, unsigned, Device));
            Assert.Contains("non-negative integer", negative.Message, StringComparison.Ordinal);
            ArgumentException unmapped = Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("On", mode, Device));
            Assert.Contains("value map", unmapped.Message, StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(1.5, unsigned, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(true, unsigned, Device));
        }

        [Fact]
        public void Signed_values_accept_integral_numbers_and_text()
        {
            BACnetDataType signed = BACnetDataType.Of(BACnetTypeKind.Signed);

            Assert.Equal([0x31, 0xFE], BACnetCodec.Encode(-2.0, signed, Device));
            Assert.Equal([0x31, 0xFD], BACnetCodec.Encode("-3", signed, Device));
            Assert.Equal([0x31, 0x04], BACnetCodec.Encode(4, signed, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(ulong.MaxValue, signed, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(1.5, signed, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("x", signed, Device));
        }

        [Fact]
        public void Reals_and_doubles_accept_numbers_and_text()
        {
            BACnetDataType real = BACnetDataType.Of(BACnetTypeKind.Real);
            BACnetDataType @double = BACnetDataType.Of(BACnetTypeKind.Double);

            Assert.Equal([0x44, 0x3F, 0xC0, 0x00, 0x00], BACnetCodec.Encode("1.5", real, Device));
            Assert.Equal([0x44, 0x40, 0x00, 0x00, 0x00], BACnetCodec.Encode(2, real, Device));
            Assert.True(float.IsNaN(BACnetCodec.DecodeReal(BACnetCodec.Encode(double.NaN, real, Device)[1..])));
            Assert.Equal(BACnetCodec.Encode(1.0, @double, Device), BACnetCodec.Encode("1", @double, Device));
            Assert.Contains("range of a Real", Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(1e39, real, Device)).Message, StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("warm", real, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(true, @double, Device));
        }

        [Fact]
        public void Null_and_text_values_are_checked()
        {
            BACnetDataType @null = BACnetDataType.Of(BACnetTypeKind.Null);
            BACnetDataType text = BACnetDataType.Of(BACnetTypeKind.String);

            Assert.Equal([0x00], BACnetCodec.Encode(JValue.CreateNull(), @null, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(0, @null, Device));
            Assert.Equal([0x72, 0x00, 0x35], BACnetCodec.Encode(5, text, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(null, text, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(new JObject(), text, Device));
        }

        [Fact]
        public void Bit_strings_are_sets_of_bit_numbers_or_mapped_names()
        {
            BACnetDataType bits = BACnetDataType.Of(BACnetTypeKind.BitString);
            BACnetDataType flags = new()
            {
                Kind = BACnetTypeKind.BitString,
                ValueMap =
                [
                    new() { Protocol = 0, Logical = "inAlarm" },
                    new() { Protocol = 1, Logical = "fault" },
                    new() { Protocol = 2, Logical = "overridden" },
                    new() { Protocol = 3, Logical = "outOfService" }
                ]
            };
            BACnetDataType array = new() { Kind = BACnetTypeKind.BitString, FlagArray = true };

            Assert.Equal([0x82, 0x05, 0xA0], BACnetCodec.Encode(new[] { 0, 2 }, bits, Device));
            Assert.Equal([0x82, 0x05, 0xA0], BACnetCodec.Encode("[0, 2]", bits, Device));
            Assert.Equal([0x81, 0x00], BACnetCodec.Encode(Array.Empty<int>(), bits, Device));
            Assert.Equal([0x82, 0x04, 0x50], BACnetCodec.Encode(new[] { "fault", "outOfService" }, flags, Device));
            Assert.Equal(["fault", "outOfService"], AsList(BACnetCodec.Decode([0x82, 0x04, 0x50], flags, Device)));
            Assert.Equal([0, 2], AsList(BACnetCodec.Decode([0x82, 0x05, 0xA0], bits, Device)));
            Assert.Equal([1, 0, 1], AsList(BACnetCodec.Decode([0x82, 0x05, 0xA0], array, Device)));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(3, bits, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(new[] { 4096 }, bits, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(new[] { "alarm" }, flags, Device));
        }

        [Fact]
        public void Object_identifiers_are_object_iris()
        {
            BACnetDataType type = BACnetDataType.Of(BACnetTypeKind.ObjectIdentifier);

            Assert.Equal([0xC4, 0x00, 0x80, 0x00, 0x05], BACnetCodec.Encode("analog-value,5", type, Device));
            Assert.Equal([0xC4, 0x02, 0x00, 0x03, 0xED], BACnetCodec.Encode("bacnet://.this/8,1005", type, Device));
            Assert.Equal("bacnet://1005/8,1005", BACnetCodec.Decode([0xC4, 0x02, 0x00, 0x03, 0xED], type, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("bacnet://1005/2,1/85", type, Device));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("pump", type, Device));
        }

        [Theory]
        [InlineData(new byte[] { 124, 5, 1, 3 }, "2024-05-01")]
        [InlineData(new byte[] { 124, 5, 1, 4 }, "2024-05-01 (4)")]
        [InlineData(new byte[] { 255, 255, 255, 255 }, "*-*-*")]
        [InlineData(new byte[] { 255, 13, 32, 255 }, "*-O-L")]
        [InlineData(new byte[] { 124, 14, 33, 1 }, "2024-E-O (1)")]
        [InlineData(new byte[] { 124, 2, 34, 255 }, "2024-02-E")]
        [InlineData(new byte[] { 123, 2, 30, 5 }, "2023-02-30 (5)")]
        public void Dates_format_wildcards_and_special_values(byte[] content, string text)
        {
            Assert.Equal(text, BACnetCodec.FormatDate(content));
        }

        [Theory]
        [InlineData("2024-05-01", new byte[] { 124, 5, 1, 3 })]
        [InlineData(" 2024-05-01 (4) ", new byte[] { 124, 5, 1, 4 })]
        [InlineData("2024-05-01 (*)", new byte[] { 124, 5, 1, 255 })]
        [InlineData("*-*-*", new byte[] { 255, 255, 255, 255 })]
        [InlineData("2024-O-L", new byte[] { 124, 13, 32, 255 })]
        [InlineData("2024-E-O", new byte[] { 124, 14, 33, 255 })]
        [InlineData("*-12-E (7)", new byte[] { 255, 12, 34, 7 })]
        public void Dates_parse_wildcards_and_special_values(string text, byte[] content)
        {
            Assert.Equal(content, BACnetCodec.ParseDate(text));
        }

        [Theory]
        [InlineData("01.05.2024", "form YYYY-MM-DD")]
        [InlineData("1899-05-01", "1900 to 2154")]
        [InlineData("2024-13-01", "01 to 12")]
        [InlineData("2024-05-32", "01 to 31")]
        [InlineData("2023-02-30", "does not exist")]
        [InlineData(null, "form YYYY-MM-DD")]
        public void Invalid_dates_are_rejected(string text, string problem)
        {
            Assert.Contains(problem, Assert.Throws<ArgumentException>(() => BACnetCodec.ParseDate(text)).Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(new byte[] { 10, 20, 30, 0 }, "10:20:30")]
        [InlineData(new byte[] { 10, 20, 30, 5 }, "10:20:30.05")]
        [InlineData(new byte[] { 255, 255, 255, 255 }, "*:*:*")]
        public void Times_format_hundredths_and_wildcards(byte[] content, string text)
        {
            Assert.Equal(text, BACnetCodec.FormatTime(content));
        }

        [Theory]
        [InlineData("10:20:30", new byte[] { 10, 20, 30, 0 })]
        [InlineData("10:20:30.5", new byte[] { 10, 20, 30, 50 })]
        [InlineData("10:20:30.123", new byte[] { 10, 20, 30, 12 })]
        [InlineData("10:20:30.*", new byte[] { 10, 20, 30, 255 })]
        [InlineData("10:20:30Z", new byte[] { 10, 20, 30, 0 })]
        [InlineData("10:20:30+01:00", new byte[] { 10, 20, 30, 0 })]
        [InlineData("*:*:*", new byte[] { 255, 255, 255, 255 })]
        public void Times_parse_fractions_and_wildcards(string text, byte[] content)
        {
            Assert.Equal(content, BACnetCodec.ParseTime(text));
        }

        [Theory]
        [InlineData("10:20", "form HH:MM:SS")]
        [InlineData("24:00:00", "hour")]
        [InlineData("10:60:00", "minute")]
        [InlineData("10:00:60", "second")]
        public void Invalid_times_are_rejected(string text, string problem)
        {
            Assert.Contains(problem, Assert.Throws<ArgumentException>(() => BACnetCodec.ParseTime(text)).Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(new byte[] { 5, 2, 3 }, "05-08-3")]
        [InlineData(new byte[] { 255, 255, 255 }, "*-*-*")]
        [InlineData(new byte[] { 13, 6, 7 }, "O-L7-7")]
        [InlineData(new byte[] { 14, 9, 1 }, "E-B21-1")]
        public void Week_n_days_round_trip(byte[] content, string text)
        {
            Assert.Equal(text, BACnetCodec.FormatWeekNDay(content));
            Assert.Equal(content, BACnetCodec.ParseWeekNDay(text));
        }

        [Fact]
        public void Week_n_days_outside_the_standard_are_formatted_as_numbers_and_invalid_text_is_rejected()
        {
            Assert.Equal("01-10-1", BACnetCodec.FormatWeekNDay([1, 10, 1]));
            Assert.Throws<ArgumentException>(() => BACnetCodec.ParseWeekNDay("13-01-1"));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("x", BACnetDataType.Of(BACnetTypeKind.WeekNDay), Device));
        }

        [Fact]
        public void A_sequence_is_an_object_of_its_named_members()
        {
            BACnetDataType inner = BACnetDataType.TaggedSequence(("low", BACnetDataType.Of(BACnetTypeKind.Real)), ("high", BACnetDataType.Of(BACnetTypeKind.Real)));
            BACnetDataType type = new()
            {
                Kind = BACnetTypeKind.Sequence,
                NamedMembers =
                [
                    new() { FieldName = "id", ContextTag = 0, DataType = BACnetDataType.Of(BACnetTypeKind.Unsigned) },
                    new() { FieldName = "limits", ContextTag = 1, DataType = inner },
                    new() { FieldName = "name", DataType = BACnetDataType.Of(BACnetTypeKind.String) },
                    new() { FieldName = "extra", ContextTag = 2 }
                ]
            };

            byte[] encoded = BACnetCodec.Encode("""{"id":5,"limits":{"low":1,"high":2},"name":"x"}""", type, Device);

            Assert.Equal(
                [0x09, 0x05, 0x1E, 0x0C, 0x3F, 0x80, 0x00, 0x00, 0x1C, 0x40, 0x00, 0x00, 0x00, 0x1F, 0x72, 0x00, 0x78],
                encoded);
            Dictionary<string, object> decoded = Assert.IsType<Dictionary<string, object>>(BACnetCodec.Decode(encoded, type, Device));
            Assert.Equal(5ul, decoded["id"]);
            Assert.Equal("x", decoded["name"]);
            Assert.False(decoded.ContainsKey("extra"));
            Dictionary<string, object> limits = Assert.IsType<Dictionary<string, object>>(decoded["limits"]);
            Assert.Equal(1f, limits["low"]);
            Assert.Equal(2f, limits["high"]);

            Assert.Equal([0x2E, 0x21, 0x07, 0x2F], BACnetCodec.Encode(new Dictionary<string, object> { ["extra"] = 7 }, type, Device));
            Dictionary<string, object> optional = Assert.IsType<Dictionary<string, object>>(BACnetCodec.Decode([0x09, 0x05], type, Device));
            Assert.Equal(["id"], optional.Keys);
        }

        [Fact]
        public void A_sequence_rejects_values_that_are_no_objects_of_its_members()
        {
            BACnetDataType type = BACnetDataType.TaggedSequence(("id", BACnetDataType.Of(BACnetTypeKind.Unsigned)));

            Assert.Contains("not an object", Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(5, type, Device)).Message, StringComparison.Ordinal);
            Assert.Contains("not an object", Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("{oops", type, Device)).Message, StringComparison.Ordinal);
            Assert.Contains("not a member", Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("""{"other":1}""", type, Device)).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_sequence_rejects_data_that_does_not_fit_its_members()
        {
            BACnetDataType type = BACnetDataType.TaggedSequence(("id", BACnetDataType.Of(BACnetTypeKind.Unsigned)));
            BACnetDataType nested = BACnetDataType.TaggedSequence(("inner", type));

            // a primitive member where an opening tag is
            Assert.Throws<FormatException>(() => BACnetCodec.Decode([0x0E, 0x21, 0x01, 0x0F], type, Device));

            // a constructed member without its closing tag
            Assert.Throws<FormatException>(() => BACnetCodec.Decode([0x0E, 0x09, 0x01], nested, Device));
        }

        [Fact]
        public void An_iso_8601_sequence_is_one_date_time_string()
        {
            Assert.Null(BACnetDataType.TryParse(JToken.Parse("""{"@type":"bacv:Sequence","bacv:isISO8601":true}"""), out BACnetDataType type));
            byte[] expected = [0xA4, 124, 5, 1, 3, 0xB4, 10, 0, 0, 0];

            Assert.Equal(expected, BACnetCodec.Encode("2024-05-01T10:00:00", type, Device));
            Assert.Equal("2024-05-01T10:00:00", BACnetCodec.Decode(expected, type, Device));
            Assert.Equal("2024-05-01", BACnetCodec.Decode([0xA4, 124, 5, 1, 3], type, Device));
            Assert.Contains("no T", Assert.Throws<ArgumentException>(() => BACnetCodec.Encode("2024-05-01", type, Device)).Message, StringComparison.Ordinal);
            Assert.Contains("not a string", Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(5, type, Device)).Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(BACnetTypeKind.SequenceOf)]
        [InlineData(BACnetTypeKind.List)]
        public void Sequences_of_and_lists_are_arrays_of_their_member_type(BACnetTypeKind kind)
        {
            BACnetDataType type = new() { Kind = kind, Member = BACnetDataType.Of(BACnetTypeKind.Unsigned) };

            Assert.Equal([0x21, 0x01, 0x21, 0x02], BACnetCodec.Encode(new[] { 1, 2 }, type, Device));
            Assert.Equal([0x21, 0x01, 0x21, 0x02], BACnetCodec.Encode("[1,2]", type, Device));
            Assert.Equal([1ul, 2ul], AsList(BACnetCodec.Decode([0x21, 0x01, 0x21, 0x02], type, Device)));
            Assert.Empty(AsList(BACnetCodec.Decode([], type, Device)));
            Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(1, type, Device));
        }

        [Fact]
        public void A_choice_decodes_the_alternative_its_tag_selects()
        {
            BACnetDataType type = Choice();

            Assert.Equal(7ul, BACnetCodec.Decode([0x09, 0x07], type, Device));
            Assert.Equal(1.5f, BACnetCodec.Decode([0x1C, 0x3F, 0xC0, 0x00, 0x00], type, Device));
            Assert.Equal("x", BACnetCodec.Decode([0x72, 0x00, 0x78], type, Device));
            Assert.Equal(true, BACnetCodec.Decode([0x11], type, Device));
            Assert.Contains("no alternative", Assert.Throws<FormatException>(() => BACnetCodec.Decode([0x59, 0x01], type, Device)).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_choice_encodes_the_named_alternative_or_the_first_that_fits()
        {
            BACnetDataType type = Choice();

            Assert.Equal([0x1C, 0x3F, 0xC0, 0x00, 0x00], BACnetCodec.Encode("""{"b":1.5}""", type, Device));
            Assert.Equal([0x09, 0x07], BACnetCodec.Encode(7, type, Device));
            Assert.Equal([0x1C, 0x3F, 0xC0, 0x00, 0x00], BACnetCodec.Encode(1.5, type, Device));
            Assert.Equal([0x72, 0x00, 0x78], BACnetCodec.Encode("x", type, Device));
            ArgumentException ex = Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(new JObject { ["z"] = 1 }, type, Device));
            Assert.Contains("fits no alternative", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_primitive_type_rejects_a_context_tag_and_takes_another_application_tag_as_it_is()
        {
            BACnetDataType real = BACnetDataType.Of(BACnetTypeKind.Real);

            Assert.Contains("application tag", Assert.Throws<FormatException>(() => BACnetCodec.Decode([0x09, 0x01], real, Device)).Message, StringComparison.Ordinal);
            Assert.Equal(5ul, BACnetCodec.Decode([0x21, 0x05], real, Device));
            Assert.Equal([1f, 2f], AsList(BACnetCodec.Decode([0x44, 0x3F, 0x80, 0x00, 0x00, 0x44, 0x40, 0x00, 0x00, 0x00], real, Device)));
        }

        [Fact]
        public void Without_a_data_type_the_elements_decode_by_their_tags()
        {
            Assert.Null(BACnetCodec.Decode([], null, Device));
            Assert.Equal([1ul, -1L], AsList(BACnetCodec.Decode([0x21, 0x01, 0x31, 0xFF], null, Device)));
            Assert.Equal("AB", BACnetCodec.Decode([0xD1, 0xAB], null, Device));

            Dictionary<string, object> context = Assert.IsType<Dictionary<string, object>>(BACnetCodec.Decode([0x19, 0x05], null, Device));
            Assert.Equal("05", context["1"]);

            Dictionary<string, object> single = Assert.IsType<Dictionary<string, object>>(BACnetCodec.Decode([0x0E, 0x21, 0x05, 0x0F], null, Device));
            Assert.Equal(5ul, single["0"]);

            Dictionary<string, object> several = Assert.IsType<Dictionary<string, object>>(BACnetCodec.Decode([0x2E, 0x21, 0x05, 0x10, 0x2F], null, Device));
            Assert.Equal([5ul, false], AsList(several["2"]));

            Assert.Throws<FormatException>(() => BACnetCodec.Decode([0x0E, 0x1F, 0x0F], null, Device));
        }

        [Fact]
        public void Without_a_data_type_the_json_type_decides_the_application_tag()
        {
            Assert.Equal([0x00], BACnetCodec.Encode(null, null, Device));
            Assert.Equal([0x11], BACnetCodec.Encode(true, null, Device));
            Assert.Equal([0x21, 0x05], BACnetCodec.Encode(5, null, Device));
            Assert.Equal([0x31, 0xFB], BACnetCodec.Encode(-5, null, Device));
            Assert.Equal([0x44, 0x3F, 0xC0, 0x00, 0x00], BACnetCodec.Encode(1.5, null, Device));
            Assert.Equal([0x72, 0x00, 0x78], BACnetCodec.Encode("x", null, Device));
            Assert.Equal([0x61, 0x09], BACnetCodec.Encode(new byte[] { 9 }, null, Device));
            Assert.Equal([0x21, 0x01, 0x10], BACnetCodec.Encode(new object[] { 1, false }, null, Device));
            Assert.Equal([0x00], BACnetCodec.Encode(new JValue((object)null), null, Device));
            Assert.Contains("hasDataType", Assert.Throws<ArgumentException>(() => BACnetCodec.Encode(new JObject(), null, Device)).Message, StringComparison.Ordinal);

            BACnetWriter writer = new();
            BACnetCodec.Encode(writer, null, 5, 3, Device);
            Assert.Equal([0x3E, 0x21, 0x05, 0x3F], writer.ToArray());
            Assert.Equal(5ul, BACnetCodec.Decode(new BACnetReader([0x3E, 0x21, 0x05, 0x3F]), null, 3, Device));
        }

        [Fact]
        public void Host_values_convert_to_json()
        {
            Assert.Equal(JTokenType.Null, BACnetCodec.ToToken(null).Type);
            JObject token = new();
            Assert.Same(token, BACnetCodec.ToToken(token));
            Assert.Equal("x", (string)BACnetCodec.ToToken("x"));
            Assert.Equal(JTokenType.Bytes, BACnetCodec.ToToken(new byte[] { 1 }).Type);
            Assert.Equal(1, (int)BACnetCodec.ToToken(new Dictionary<string, object> { ["a"] = 1 })["a"]);
            Assert.Equal("v", (string)BACnetCodec.ToToken(new Hashtable { [2] = "v" })["2"]);
            Assert.True(JToken.DeepEquals(new JArray(1, 2), BACnetCodec.ToToken(new List<int> { 1, 2 })));
            Assert.Equal(JTokenType.Integer, BACnetCodec.ToToken(7u).Type);
            Assert.Equal(JTokenType.Float, BACnetCodec.ToToken(1.5m).Type);
            Assert.Equal("2024-05-01T10:00:00.0000000Z", (string)BACnetCodec.ToToken(new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc)));
            Assert.Equal("00000000-0000-0000-0000-000000000000", (string)BACnetCodec.ToToken(Guid.Empty));
            Assert.Equal(1, (int)BACnetCodec.ToToken(new { a = 1 })["a"]);
        }

        [Fact]
        public void Logical_values_convert_to_the_values_of_opc_ua_variables()
        {
            Dictionary<string, object> fields = new(StringComparer.Ordinal) { ["a"] = 5ul, ["b"] = -5L };

            Assert.Null(BACnetCodec.ToHost(null, true));
            Dictionary<string, object> structured = Assert.IsType<Dictionary<string, object>>(BACnetCodec.ToHost(fields, true));
            Assert.Equal(5u, structured["a"]);
            Assert.Equal(-5, structured["b"]);
            Assert.Equal("""{"a":5,"b":-5}""", BACnetCodec.ToHost(fields, false));
            Assert.Single(Assert.IsType<IDictionary<string, object>[]>(BACnetCodec.ToHost(new List<object> { fields }, true)));
            Assert.Equal(["""{"a":5,"b":-5}"""], Assert.IsType<string[]>(BACnetCodec.ToHost(new List<object> { fields }, false)));
            Assert.Equal("[1,null]", BACnetCodec.ToHost(new List<object> { 1ul, null }, false));
            Assert.Equal([1u, 2u], Assert.IsType<uint[]>(BACnetCodec.ToHost(new List<object> { 1ul, 2ul }, false)));
            Assert.Equal([1.0, 2.5], Assert.IsType<double[]>(BACnetCodec.ToHost(new List<object> { 1ul, 2.5f }, false)));
            Assert.Equal("[\"a\",1]", BACnetCodec.ToHost(new List<object> { "a", 1ul }, false));
            Assert.Empty(Assert.IsType<string[]>(BACnetCodec.ToHost(new List<object>(), false)));
            Assert.Equal(ulong.MaxValue, BACnetCodec.ToHost(ulong.MaxValue, false));
            Assert.Equal(long.MinValue, BACnetCodec.ToHost(long.MinValue, false));
            Assert.Equal(1.5f, BACnetCodec.ToHost(1.5f, false));
        }

        [Fact]
        public void Json_texts_keep_dates_as_strings_and_must_be_complete()
        {
            JObject parsed = BACnetCodec.ParseJsonObject("""{"t":"2024-05-01T10:00:00Z"}""");

            Assert.Equal(JTokenType.String, parsed["t"].Type);
            Assert.Throws<JsonReaderException>(() => BACnetCodec.ParseJson("1 2"));
            Assert.Throws<JsonReaderException>(() => BACnetCodec.ParseJsonObject("[1]"));
        }

        [Theory]
        [InlineData(2024, 5, 6, 1)]
        [InlineData(2024, 5, 12, 7)]
        public void The_day_of_week_counts_from_monday(int year, int month, int day, int dayOfWeek)
        {
            Assert.Equal(dayOfWeek, BACnetCodec.DayOfWeek(new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified)));
        }

        private static BACnetDataType Choice() => new()
        {
            Kind = BACnetTypeKind.Choice,
            NamedMembers =
            [
                new() { FieldName = "a", ContextTag = 0, DataType = BACnetDataType.Of(BACnetTypeKind.Unsigned) },
                new() { FieldName = "b", ContextTag = 1, DataType = BACnetDataType.Of(BACnetTypeKind.Real) },
                new() { FieldName = "c", DataType = BACnetDataType.Of(BACnetTypeKind.String) }
            ]
        };

        private static List<object> AsList(object value) => Assert.IsType<List<object>>(value);

        private static void AssertRoundTrip(BACnetTypeKind kind, object logical, byte[] encoded)
        {
            BACnetDataType type = BACnetDataType.Of(kind);

            Assert.Equal(encoded, BACnetCodec.Encode(logical, type, Device));
            Assert.Equal(logical, BACnetCodec.Decode(encoded, type, Device));
        }
    }
}
