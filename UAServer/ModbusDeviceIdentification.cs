namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>A Modbus exception response: the device rejected a request with an exception code.</summary>
    public sealed class ModbusExceptionResponseException : Exception
    {
        public ModbusExceptionResponseException(byte functionCode, byte exceptionCode)
            : base($"The Modbus device rejected function code 0x{functionCode:X2} with exception code {exceptionCode}.")
        {
            FunctionCode = functionCode;
            ExceptionCode = exceptionCode;
        }

        public byte FunctionCode { get; }

        public byte ExceptionCode { get; }
    }

    /// <summary>The objects of one Read Device Identification response.</summary>
    public sealed record ModbusDeviceIdentificationResponse(byte ReadDeviceIdCode, byte ConformityLevel, bool MoreFollows, byte NextObjectId, IReadOnlyDictionary<byte, string> Objects);

    /// <summary>
    /// Modbus function code 43 / MEI type 14, Read Device Identification, shared by the ModbusTCP and ModbusRTU
    /// drivers: builds and parses the PDUs, frames them for Modbus TCP (MBAP header) and Modbus RTU (CRC),
    /// and turns the identification objects into an <see cref="AssetIdentity"/>.
    /// </summary>
    public static class ModbusDeviceIdentification
    {
        public const byte FunctionCode = 0x2B;

        public const byte MeiType = 0x0E;

        /// <summary>Stream access to the basic objects 0 to 2.</summary>
        public const byte BasicCategory = 0x01;

        /// <summary>Stream access to the basic and regular objects 0 to 0x7F.</summary>
        public const byte RegularCategory = 0x02;

        public const byte VendorName = 0x00;
        public const byte ProductCode = 0x01;
        public const byte MajorMinorRevision = 0x02;
        public const byte ProductName = 0x04;
        public const byte ModelName = 0x05;

        private const byte IllegalFunction = 0x01;

        // a device that keeps answering "more follows" is not followed forever
        private const int MaxRequests = 16;

        public static byte[] BuildRequest(byte readDeviceIdCode, byte objectId)
        {
            return [FunctionCode, MeiType, readDeviceIdCode, objectId];
        }

        /// <summary>Parses a response PDU; throws <see cref="ModbusExceptionResponseException"/> for an exception response.</summary>
        public static ModbusDeviceIdentificationResponse ParseResponse(ReadOnlySpan<byte> pdu)
        {
            if ((pdu.Length == 2) && (pdu[0] == (FunctionCode | 0x80)))
            {
                throw new ModbusExceptionResponseException(FunctionCode, pdu[1]);
            }

            if ((pdu.Length < 7) || (pdu[0] != FunctionCode) || (pdu[1] != MeiType))
            {
                throw new InvalidDataException("The Modbus device sent no Read Device Identification response.");
            }

            Dictionary<byte, string> objects = new();
            int count = pdu[6];
            int position = 7;
            for (int i = 0; i < count; i++)
            {
                if (position + 2 > pdu.Length)
                {
                    throw new InvalidDataException("The Read Device Identification response is shorter than its objects.");
                }

                byte id = pdu[position];
                int length = pdu[position + 1];
                position += 2;
                if (position + length > pdu.Length)
                {
                    throw new InvalidDataException($"Object {id} of the Read Device Identification response is longer than the response.");
                }

                objects[id] = DecodeObject(pdu.Slice(position, length));
                position += length;
            }

            return new ModbusDeviceIdentificationResponse(pdu[2], pdu[3], pdu[4] == 0xFF, pdu[5], objects);
        }

        /// <summary>
        /// Decodes an identification object as Latin-1 text. Some devices embed binary numbers in the text, e.g. the
        /// Siemens SENTRON PAC4200 sends its revision as <c>"FW V" 02 03 04 " / BL V" 02 00 00 ...</c>: a run of
        /// control bytes is rendered as dotted decimals (<c>FW V2.3.4 / BL V2.0.0</c>), and a run of only NULs is
        /// padding and dropped.
        /// </summary>
        public static string DecodeObject(ReadOnlySpan<byte> value)
        {
            StringBuilder text = new(value.Length);
            int i = 0;
            while (i < value.Length)
            {
                if (!IsBinary(value[i]))
                {
                    text.Append((char)value[i++]);
                    continue;
                }

                int start = i;
                while ((i < value.Length) && IsBinary(value[i]))
                {
                    i++;
                }

                ReadOnlySpan<byte> run = value[start..i];
                if (run.ContainsAnyExcept((byte)0))
                {
                    for (int j = 0; j < run.Length; j++)
                    {
                        text.Append(j == 0 ? string.Empty : ".").Append(run[j].ToString(CultureInfo.InvariantCulture));
                    }
                }
            }

            return text.ToString();

            static bool IsBinary(byte b) => (b < 0x20) && (b is not ((byte)'\t' or (byte)'\r' or (byte)'\n'));
        }

        /// <summary>
        /// Reads the identification objects with <paramref name="transact"/>, which sends a request PDU and returns
        /// the response PDU: the regular category first and, when the device rejects it, the basic category.
        /// Returns null when the device does not support Read Device Identification.
        /// </summary>
        public static async Task<AssetIdentity> ReadAsync(Func<byte[], CancellationToken, Task<byte[]>> transact, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(transact);

            Dictionary<byte, string> objects;
            try
            {
                objects = await ReadObjectsAsync(transact, RegularCategory, cancellationToken).ConfigureAwait(false);
            }
            catch (ModbusExceptionResponseException ex) when (ex.ExceptionCode == IllegalFunction)
            {
                return null;
            }
            catch (ModbusExceptionResponseException)
            {
                objects = await ReadObjectsAsync(transact, BasicCategory, cancellationToken).ConfigureAwait(false);
            }

            return ToIdentity(objects);
        }

        private static async Task<Dictionary<byte, string>> ReadObjectsAsync(Func<byte[], CancellationToken, Task<byte[]>> transact, byte category, CancellationToken cancellationToken)
        {
            Dictionary<byte, string> objects = new();
            byte objectId = VendorName;
            for (int request = 0; request < MaxRequests; request++)
            {
                byte[] pdu = await transact(BuildRequest(category, objectId), cancellationToken).ConfigureAwait(false);
                ModbusDeviceIdentificationResponse response = ParseResponse(pdu);
                foreach (KeyValuePair<byte, string> item in response.Objects)
                {
                    objects[item.Key] = item.Value;
                }

                if (!response.MoreFollows || (response.NextObjectId <= objectId))
                {
                    break;
                }

                objectId = response.NextObjectId;
            }

            return objects;
        }

        /// <summary>The vendor name, the model name (else the product name or product code) and the revision.</summary>
        public static AssetIdentity ToIdentity(IReadOnlyDictionary<byte, string> objects)
        {
            ArgumentNullException.ThrowIfNull(objects);
            return AssetIdentity.Create(
                Get(objects, VendorName),
                Get(objects, ModelName) ?? Get(objects, ProductName) ?? Get(objects, ProductCode),
                Get(objects, MajorMinorRevision));
        }

        private static string Get(IReadOnlyDictionary<byte, string> objects, byte id)
        {
            return objects.TryGetValue(id, out string value) && !string.IsNullOrWhiteSpace(value.Trim('\0')) ? value : null;
        }

        /// <summary>Sends a PDU in a Modbus TCP frame and returns the response PDU.</summary>
        public static async Task<byte[]> TransactTcpAsync(Stream stream, ushort transactionId, byte unitId, byte[] pdu, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(pdu);

            byte[] frame = new byte[7 + pdu.Length];
            frame[0] = (byte)(transactionId >> 8);
            frame[1] = (byte)transactionId;
            frame[4] = (byte)((pdu.Length + 1) >> 8);
            frame[5] = (byte)(pdu.Length + 1);
            frame[6] = unitId;
            pdu.CopyTo(frame, 7);
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            byte[] header = new byte[7];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            int length = (header[4] << 8) | header[5];
            if ((((header[0] << 8) | header[1]) != transactionId) || (header[2] != 0) || (header[3] != 0) || (length < 2) || (header[6] != unitId))
            {
                throw new InvalidDataException("The Modbus TCP response does not answer the request.");
            }

            byte[] response = new byte[length - 1];
            await stream.ReadExactlyAsync(response, cancellationToken).ConfigureAwait(false);
            return response;
        }

        /// <summary>Sends a Read Device Identification PDU in a Modbus RTU frame and returns the response PDU.</summary>
        public static async Task<byte[]> TransactRtuAsync(Stream stream, byte unitId, byte[] pdu, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(pdu);

            byte[] frame = new byte[pdu.Length + 3];
            frame[0] = unitId;
            pdu.CopyTo(frame, 1);
            ushort crc = Crc16(frame.AsSpan(0, pdu.Length + 1));
            frame[^2] = (byte)crc;
            frame[^1] = (byte)(crc >> 8);
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            // an RTU frame has no length field, so the response is read along its structure
            using MemoryStream response = new();
            await ReadAsync(stream, response, 2, cancellationToken).ConfigureAwait(false);
            if ((response.GetBuffer()[1] & 0x80) != 0)
            {
                await ReadAsync(stream, response, 1, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ReadAsync(stream, response, 6, cancellationToken).ConfigureAwait(false);
                int count = response.GetBuffer()[7];
                for (int i = 0; i < count; i++)
                {
                    await ReadAsync(stream, response, 2, cancellationToken).ConfigureAwait(false);
                    int length = response.GetBuffer()[response.Length - 1];
                    await ReadAsync(stream, response, length, cancellationToken).ConfigureAwait(false);
                }
            }

            await ReadAsync(stream, response, 2, cancellationToken).ConfigureAwait(false);
            byte[] adu = response.ToArray();
            ushort expected = Crc16(adu.AsSpan(0, adu.Length - 2));
            if ((adu[^2] != (byte)expected) || (adu[^1] != (byte)(expected >> 8)))
            {
                throw new InvalidDataException("The CRC of the Modbus RTU response is wrong.");
            }

            if (adu[0] != unitId)
            {
                throw new InvalidDataException($"Modbus unit {adu[0]} answered a request to unit {unitId}.");
            }

            return adu[1..^2];
        }

        private static async Task ReadAsync(Stream stream, MemoryStream target, int count, CancellationToken cancellationToken)
        {
            if (count == 0)
            {
                return;
            }

            byte[] buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            target.Write(buffer);
        }

        /// <summary>The Modbus RTU CRC-16 (polynomial 0xA001, initial value 0xFFFF); its low byte is sent first.</summary>
        public static ushort Crc16(ReadOnlySpan<byte> data)
        {
            ushort crc = 0xFFFF;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
                }
            }

            return crc;
        }
    }
}
