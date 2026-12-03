namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.Net;

    /// <summary>KNXnet/IP service type identifiers (KNX Standard Volume 3, Part 8).</summary>
    public static class KnxServices
    {
        public const ushort SearchRequest = 0x0201;
        public const ushort SearchResponse = 0x0202;
        public const ushort ConnectRequest = 0x0205;
        public const ushort ConnectResponse = 0x0206;
        public const ushort ConnectionStateRequest = 0x0207;
        public const ushort ConnectionStateResponse = 0x0208;
        public const ushort DisconnectRequest = 0x0209;
        public const ushort DisconnectResponse = 0x020A;
        public const ushort TunnellingRequest = 0x0420;
        public const ushort TunnellingAck = 0x0421;
        public const ushort RoutingIndication = 0x0530;
        public const ushort RoutingLostMessage = 0x0531;
        public const ushort RoutingBusy = 0x0532;
    }

    /// <summary>cEMI message codes and APCI services of group communication.</summary>
    public static class KnxCemi
    {
        public const byte LDataReq = 0x11;
        public const byte LDataCon = 0x2E;
        public const byte LDataInd = 0x29;

        public const int GroupValueRead = 0x000;
        public const int GroupValueResponse = 0x040;
        public const int GroupValueWrite = 0x080;
    }

    /// <summary>A group telegram carried by a cEMI L_Data frame.</summary>
    public sealed record KnxGroupTelegram(byte MessageCode, ushort Source, KnxGroupAddress Destination, int Service, KnxGroupData Value, bool ConfirmationError);

    /// <summary>A KNXnet/IP server found by a search request.</summary>
    public sealed record KnxSearchResult(IPEndPoint ControlEndpoint, string FriendlyName);

    /// <summary>Builds and parses KNXnet/IP frames and the cEMI frames they carry.</summary>
    public static class KnxFrames
    {
        public const byte HeaderLength = 0x06;
        public const byte ProtocolVersion = 0x10;

        private const byte HpaiLength = 0x08;
        private const byte Ipv4Udp = 0x01;
        private const byte TunnelConnection = 0x04;
        private const byte TunnelLinkLayer = 0x02;

        /// <summary>Reads the service type of a KNXnet/IP frame; returns false when the frame is not a valid KNXnet/IP frame.</summary>
        public static bool TryReadHeader(ReadOnlySpan<byte> frame, out ushort service)
        {
            service = 0;
            if ((frame.Length < HeaderLength) || (frame[0] != HeaderLength) || (frame[1] != ProtocolVersion))
            {
                return false;
            }

            ushort total = BinaryPrimitives.ReadUInt16BigEndian(frame[4..]);
            if (total != frame.Length)
            {
                return false;
            }

            service = BinaryPrimitives.ReadUInt16BigEndian(frame[2..]);
            return true;
        }

        public static byte[] SearchRequest(IPEndPoint discoveryEndpoint)
        {
            return Frame(KnxServices.SearchRequest, Hpai(discoveryEndpoint));
        }

        public static byte[] ConnectRequest(IPEndPoint controlEndpoint, IPEndPoint dataEndpoint)
        {
            return Frame(KnxServices.ConnectRequest, [.. Hpai(controlEndpoint), .. Hpai(dataEndpoint), 0x04, TunnelConnection, TunnelLinkLayer, 0x00]);
        }

        public static byte[] ConnectionStateRequest(byte channel, IPEndPoint controlEndpoint)
        {
            return Frame(KnxServices.ConnectionStateRequest, [channel, 0x00, .. Hpai(controlEndpoint)]);
        }

        public static byte[] DisconnectRequest(byte channel, IPEndPoint controlEndpoint)
        {
            return Frame(KnxServices.DisconnectRequest, [channel, 0x00, .. Hpai(controlEndpoint)]);
        }

        public static byte[] DisconnectResponse(byte channel, byte status)
        {
            return Frame(KnxServices.DisconnectResponse, [channel, status]);
        }

        public static byte[] TunnellingRequest(byte channel, byte sequence, byte[] cemi)
        {
            return Frame(KnxServices.TunnellingRequest, [0x04, channel, sequence, 0x00, .. cemi]);
        }

        public static byte[] TunnellingAck(byte channel, byte sequence, byte status)
        {
            return Frame(KnxServices.TunnellingAck, [0x04, channel, sequence, status]);
        }

        public static byte[] RoutingIndication(byte[] cemi)
        {
            return Frame(KnxServices.RoutingIndication, cemi);
        }

        /// <summary>
        /// Builds a cEMI L_Data frame of a group service: standard frame, low priority, hop count 6.
        /// A tunnelling server fills in a source address of 0.0.0 with its own.
        /// </summary>
        public static byte[] GroupData(byte messageCode, ushort source, KnxGroupAddress destination, int service, KnxGroupData value)
        {
            byte[] data = value?.Data ?? [];
            bool isShort = (value == null) || value.IsShort;
            byte apci = (byte)((service & 0xC0) | (isShort && (value != null) ? data[0] & 0x3F : 0));
            List<byte> frame =
            [
                messageCode,
                0x00,
                0xBC,
                0xE0,
                (byte)(source >> 8),
                (byte)source,
                (byte)(destination.Value >> 8),
                (byte)destination.Value,
                (byte)(isShort ? 1 : 1 + data.Length),
                (byte)((service >> 8) & 0x03),
                apci
            ];

            if (!isShort)
            {
                frame.AddRange(data);
            }

            return [.. frame];
        }

        /// <summary>Parses a cEMI L_Data frame addressed to a group; returns null for other frames.</summary>
        public static KnxGroupTelegram ParseGroupTelegram(ReadOnlySpan<byte> cemi)
        {
            if (cemi.Length < 2)
            {
                return null;
            }

            byte messageCode = cemi[0];
            if (messageCode is not (KnxCemi.LDataInd or KnxCemi.LDataCon or KnxCemi.LDataReq))
            {
                return null;
            }

            int offset = 2 + cemi[1];
            if (cemi.Length < offset + 8)
            {
                return null;
            }

            byte control1 = cemi[offset];
            byte control2 = cemi[offset + 1];
            if ((control2 & 0x80) == 0)
            {
                // individually addressed
                return null;
            }

            ushort source = BinaryPrimitives.ReadUInt16BigEndian(cemi[(offset + 2)..]);
            ushort destination = BinaryPrimitives.ReadUInt16BigEndian(cemi[(offset + 4)..]);
            int length = cemi[offset + 6];
            if ((length < 1) || (cemi.Length < offset + 8 + length))
            {
                return null;
            }

            int apci = ((cemi[offset + 7] & 0x03) << 8) | cemi[offset + 8];
            int service = apci & 0x3C0;
            KnxGroupData value = (length == 1)
                ? KnxGroupData.Short(apci & 0x3F)
                : new KnxGroupData(cemi.Slice(offset + 9, length - 1).ToArray(), false);

            return new KnxGroupTelegram(messageCode, source, new KnxGroupAddress(destination), service, value, (control1 & 0x01) != 0);
        }

        /// <summary>Parses a search response; returns null when the frame is not one.</summary>
        public static KnxSearchResult ParseSearchResponse(ReadOnlySpan<byte> frame, IPEndPoint sender)
        {
            if (!TryReadHeader(frame, out ushort service) || (service != KnxServices.SearchResponse) || (frame.Length < HeaderLength + HpaiLength))
            {
                return null;
            }

            IPEndPoint control = ReadHpai(frame[HeaderLength..]);
            if (control == null)
            {
                return null;
            }

            if (control.Address.Equals(IPAddress.Any) && (sender != null))
            {
                // a server behind NAT answers with route back; it is reached at the sender address
                control = new IPEndPoint(sender.Address, control.Port == 0 ? sender.Port : control.Port);
            }

            // the device information DIB holds the friendly name in its last 30 octets
            string name = null;
            int dib = HeaderLength + HpaiLength;
            if ((frame.Length >= dib + 54) && (frame[dib] >= 54) && (frame[dib + 1] == 0x01))
            {
                ReadOnlySpan<byte> raw = frame.Slice(dib + 24, 30);
                int end = raw.IndexOf((byte)0);
                name = System.Text.Encoding.Latin1.GetString(end >= 0 ? raw[..end] : raw).Trim();
            }

            return new KnxSearchResult(control, name);
        }

        /// <summary>Reads a host protocol address information structure for IPv4 over UDP.</summary>
        public static IPEndPoint ReadHpai(ReadOnlySpan<byte> hpai)
        {
            if ((hpai.Length < HpaiLength) || (hpai[0] != HpaiLength) || (hpai[1] != Ipv4Udp))
            {
                return null;
            }

            return new IPEndPoint(new IPAddress(hpai.Slice(2, 4)), BinaryPrimitives.ReadUInt16BigEndian(hpai[6..]));
        }

        private static byte[] Hpai(IPEndPoint endpoint)
        {
            byte[] address = (endpoint?.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                ? endpoint.Address.GetAddressBytes()
                : [0, 0, 0, 0];
            int port = (address[0] == 0 && address[1] == 0 && address[2] == 0 && address[3] == 0) ? 0 : endpoint.Port;
            return [HpaiLength, Ipv4Udp, .. address, (byte)(port >> 8), (byte)port];
        }

        private static byte[] Frame(ushort service, byte[] body)
        {
            int total = HeaderLength + body.Length;
            byte[] frame = new byte[total];
            frame[0] = HeaderLength;
            frame[1] = ProtocolVersion;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), service);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)total);
            body.CopyTo(frame, HeaderLength);
            return frame;
        }
    }
}
