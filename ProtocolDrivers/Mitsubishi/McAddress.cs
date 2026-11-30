namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using static MCProtocol.Mitsubishi;

    /// <summary>
    /// The MELSEC device addressed by a Mitsubishi Form href, written as
    /// <c>{device}{number}[?{byteCount}]</c>, for example <c>D100?4</c>, <c>M0</c> or <c>X1F</c>.
    /// Device numbers of X, Y, B, W, SB, SW, DX and DY are hexadecimal, all others are decimal.
    /// </summary>
    public readonly record struct McAddress(PlcDeviceType Device, int Number, int? ByteCount)
    {
        /// <summary>The highest device number the 3-byte MC protocol device field can carry.</summary>
        public const int MaxNumber = 0xFFFFFF;

        /// <summary>The largest batch read or write in word units (960 words).</summary>
        public const int MaxByteCount = 1920;

        private static readonly HashSet<PlcDeviceType> s_bitDevices =
        [
            PlcDeviceType.X, PlcDeviceType.Y, PlcDeviceType.M, PlcDeviceType.L, PlcDeviceType.F, PlcDeviceType.V,
            PlcDeviceType.B, PlcDeviceType.SM, PlcDeviceType.SB, PlcDeviceType.S, PlcDeviceType.DX, PlcDeviceType.DY,
            PlcDeviceType.TS, PlcDeviceType.TC, PlcDeviceType.SS, PlcDeviceType.SC, PlcDeviceType.CS, PlcDeviceType.CC
        ];

        private static readonly HashSet<PlcDeviceType> s_wordDevices =
        [
            PlcDeviceType.D, PlcDeviceType.W, PlcDeviceType.R, PlcDeviceType.ZR, PlcDeviceType.SD, PlcDeviceType.SW,
            PlcDeviceType.TN, PlcDeviceType.SN, PlcDeviceType.CN, PlcDeviceType.Z
        ];

        private static readonly HashSet<PlcDeviceType> s_hexDevices =
        [
            PlcDeviceType.X, PlcDeviceType.Y, PlcDeviceType.B, PlcDeviceType.W,
            PlcDeviceType.SB, PlcDeviceType.SW, PlcDeviceType.DX, PlcDeviceType.DY
        ];

        /// <summary>True for bit devices such as M, X or Y, which can also be accessed one bit at a time.</summary>
        public bool IsBitDevice => s_bitDevices.Contains(Device);

        /// <summary>The devices a Form href may address.</summary>
        public static IEnumerable<PlcDeviceType> SupportedDevices => s_bitDevices.Concat(s_wordDevices);

        public static bool IsSupported(PlcDeviceType device)
        {
            return s_bitDevices.Contains(device) || s_wordDevices.Contains(device);
        }

        public static bool IsHexadecimal(PlcDeviceType device)
        {
            return s_hexDevices.Contains(device);
        }

        public static McAddress Parse(string href)
        {
            if (!TryParse(href, out McAddress address, out string error))
            {
                throw new ArgumentException(error, nameof(href));
            }

            return address;
        }

        public static bool TryParse(string href, out McAddress address)
        {
            return TryParse(href, out address, out _);
        }

        public static bool TryParse(string href, out McAddress address, out string error)
        {
            address = default;
            error = null;

            if (string.IsNullOrWhiteSpace(href))
            {
                error = "The Mitsubishi href is empty. Expected a device address such as D100?4.";
                return false;
            }

            string text = href.Trim().TrimStart('/');
            int? byteCount = null;

            int query = text.IndexOf('?');
            if (query >= 0)
            {
                string count = text[(query + 1)..];
                if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedCount)
                    || (parsedCount < 1)
                    || (parsedCount > MaxByteCount))
                {
                    error = $"The byte count in Mitsubishi href '{href}' must be a whole number from 1 to {MaxByteCount}.";
                    return false;
                }

                byteCount = parsedCount;
                text = text[..query];
            }

            text = text.ToUpperInvariant();

            // Two-letter devices first, so SB10 is SB 0x10 rather than S followed by B10.
            foreach (int prefixLength in new[] { 2, 1 })
            {
                if ((text.Length <= prefixLength) || !text[..prefixLength].All(char.IsAsciiLetter))
                {
                    continue;
                }

                if (!Enum.TryParse(text[..prefixLength], ignoreCase: false, out PlcDeviceType device) || !IsSupported(device))
                {
                    continue;
                }

                NumberStyles style = IsHexadecimal(device) ? NumberStyles.AllowHexSpecifier : NumberStyles.None;
                if (int.TryParse(text[prefixLength..], style, CultureInfo.InvariantCulture, out int number)
                    && (number >= 0)
                    && (number <= MaxNumber))
                {
                    address = new McAddress(device, number, byteCount);
                    return true;
                }
            }

            error = $"'{href}' is not a supported Mitsubishi device address. Expected {{device}}{{number}}[?{{byteCount}}], "
                + "for example D100?4, M0 or X1F (X, Y, B, W, SB, SW, DX and DY numbers are hexadecimal). Supported devices: "
                + string.Join(", ", SupportedDevices) + ".";
            return false;
        }

        public override string ToString()
        {
            string number = IsHexadecimal(Device)
                ? Number.ToString("X", CultureInfo.InvariantCulture)
                : Number.ToString(CultureInfo.InvariantCulture);

            return ByteCount.HasValue
                ? $"{Device}{number}?{ByteCount.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"{Device}{number}";
        }
    }
}
