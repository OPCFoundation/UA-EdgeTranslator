namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Buffers.Binary;
    using System.Globalization;
    using System.IO;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>The identity item an EtherNet/IP device returns for the ListIdentity encapsulation command.</summary>
    public sealed record EipIdentity(ushort VendorId, ushort DeviceType, ushort ProductCode, byte MajorRevision, byte MinorRevision, uint SerialNumber, string ProductName)
    {
        /// <summary>The CIP vendor ID of Rockwell Automation/Allen-Bradley.</summary>
        public const ushort RockwellVendorId = 1;

        public string Revision => string.Create(CultureInfo.InvariantCulture, $"{MajorRevision}.{MinorRevision:D3}");

        public string VendorName => VendorId == RockwellVendorId ? "Rockwell Automation" : null;

        public AssetIdentity ToAssetIdentity() => AssetIdentity.Create(VendorName, ProductName, Revision);
    }

    /// <summary>
    /// The EtherNet/IP ListIdentity command (0x63), sent to one device over TCP, which every device must answer
    /// without a registered session.
    /// </summary>
    public static class EipListIdentity
    {
        public const ushort Command = 0x63;

        private const int HeaderLength = 24;
        private const ushort IdentityItemType = 0x0C;

        // Encapsulation version (2) and socket address (16) precede the identity in the item.
        private const int IdentityOffset = 18;

        private const int MaxResponseLength = 1024;

        public static byte[] BuildRequest()
        {
            byte[] request = new byte[HeaderLength];
            BinaryPrimitives.WriteUInt16LittleEndian(request, Command);
            return request;
        }

        /// <summary>Parses a ListIdentity reply; returns null when it carries no identity item.</summary>
        public static EipIdentity ParseResponse(ReadOnlySpan<byte> response)
        {
            if (response.Length < HeaderLength || BinaryPrimitives.ReadUInt16LittleEndian(response) != Command)
            {
                throw new InvalidDataException("The response is not a ListIdentity reply.");
            }

            uint status = BinaryPrimitives.ReadUInt32LittleEndian(response[8..]);
            if (status != 0)
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"The device rejected ListIdentity with encapsulation status 0x{status:X8}."));
            }

            int length = BinaryPrimitives.ReadUInt16LittleEndian(response[2..]);
            ReadOnlySpan<byte> data = response.Slice(HeaderLength, Math.Min(length, response.Length - HeaderLength));
            if (data.Length < 2)
            {
                return null;
            }

            int count = BinaryPrimitives.ReadUInt16LittleEndian(data);
            int offset = 2;
            for (int i = 0; i < count && offset + 4 <= data.Length; i++)
            {
                ushort type = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
                int itemLength = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 2)..]);
                offset += 4;
                if (offset + itemLength > data.Length)
                {
                    throw new InvalidDataException("The ListIdentity reply is truncated.");
                }

                if (type == IdentityItemType)
                {
                    return ParseIdentity(data.Slice(offset, itemLength));
                }

                offset += itemLength;
            }

            return null;
        }

        private static EipIdentity ParseIdentity(ReadOnlySpan<byte> item)
        {
            ReadOnlySpan<byte> identity = item[IdentityOffset..];

            // vendor (2), device type (2), product code (2), revision (2), status (2), serial number (4), SHORT_STRING name
            const int nameOffset = 14;
            if (identity.Length < nameOffset + 1)
            {
                throw new InvalidDataException("The ListIdentity identity item is truncated.");
            }

            int nameLength = Math.Min(identity[nameOffset], identity.Length - nameOffset - 1);
            return new EipIdentity(
                BinaryPrimitives.ReadUInt16LittleEndian(identity),
                BinaryPrimitives.ReadUInt16LittleEndian(identity[2..]),
                BinaryPrimitives.ReadUInt16LittleEndian(identity[4..]),
                identity[6],
                identity[7],
                BinaryPrimitives.ReadUInt32LittleEndian(identity[10..]),
                Encoding.ASCII.GetString(identity.Slice(nameOffset + 1, nameLength)));
        }

        /// <summary>Sends ListIdentity to the device at host:port over TCP and returns its identity.</summary>
        public static async Task<EipIdentity> QueryAsync(string host, int port, CancellationToken cancellationToken = default)
        {
            using TcpClient client = new();
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(BuildRequest(), cancellationToken).ConfigureAwait(false);

            byte[] header = new byte[HeaderLength];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
            if (length > MaxResponseLength)
            {
                throw new InvalidDataException("The ListIdentity reply is too long.");
            }

            byte[] response = new byte[HeaderLength + length];
            header.CopyTo(response, 0);
            await stream.ReadExactlyAsync(response.AsMemory(HeaderLength), cancellationToken).ConfigureAwait(false);
            return ParseResponse(response);
        }
    }
}
