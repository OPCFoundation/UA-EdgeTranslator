namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Viscon.Communication.Ads;
    using Viscon.Communication.Ads.CommandResponse;
    using Viscon.Communication.Ads.Commands;
    using Viscon.Communication.Ads.Common;

    /// <summary>
    /// The ADS sum commands, which carry many sub-requests in one ADS ReadWrite request:
    /// ADSIGRP_SUMUP_READ (0xF080), ADSIGRP_SUMUP_WRITE (0xF081) and ADSIGRP_SUMUP_READWRITE (0xF082).
    /// The index offset of the request is the number of sub-requests, and the response carries
    /// an ADS error code for every sub-request.
    /// </summary>
    internal static class AdsSumCommands
    {
        public const uint SumRead = 0xF080;

        public const uint SumWrite = 0xF081;

        public const uint SumReadWrite = 0xF082;

        /// <summary>TwinCAT runs at most 500 sub-requests in one sum command.</summary>
        public const int MaxSubRequests = 500;

        /// <summary>
        /// The most data one sum command transfers in either direction: the ADS library decodes the
        /// length of a ReadWrite response as 16 bits, so a larger response would be truncated.
        /// </summary>
        public const int MaxData = ushort.MaxValue;

        public readonly record struct SubRead(uint IndexGroup, uint IndexOffset, uint Length);

        public readonly record struct SubWrite(uint IndexGroup, uint IndexOffset, byte[] Data);

        public readonly record struct SubReadWrite(uint IndexGroup, uint IndexOffset, uint ReadLength, byte[] Data);

        /// <summary>
        /// The ADS error code of a sub-request and, for reads, its data; the data is null when the
        /// response ends before it.
        /// </summary>
        public readonly record struct SubResult(uint Error, byte[] Data);

        /// <summary>The bytes the sum read of one sub-request adds to the response.</summary>
        public static long ReadCost(uint length) => 4L + length;

        /// <summary>The bytes the sum write of one sub-request adds to the request.</summary>
        public static long WriteCost(int length) => 12L + length;

        /// <summary>The bytes the sum read/write of one sub-request adds to the larger of request and response.</summary>
        public static long ReadWriteCost(uint readLength, int writeLength) => Math.Max(16L + writeLength, 8L + readLength);

        /// <summary>The request of ADSIGRP_SUMUP_READ: index group, index offset and length of every sub-request.</summary>
        public static byte[] EncodeRead(IReadOnlyList<SubRead> reads)
        {
            byte[] request = new byte[reads.Count * 12];
            for (int i = 0; i < reads.Count; i++)
            {
                Span<byte> entry = request.AsSpan(i * 12, 12);
                BinaryPrimitives.WriteUInt32LittleEndian(entry, reads[i].IndexGroup);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], reads[i].IndexOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], reads[i].Length);
            }

            return request;
        }

        /// <summary>
        /// The response of ADSIGRP_SUMUP_READ: the error codes of all sub-requests, then the data of all
        /// sub-requests, each as long as requested.
        /// </summary>
        public static SubResult[] DecodeRead(IReadOnlyList<SubRead> reads, byte[] response)
        {
            response ??= [];
            SubResult[] results = new SubResult[reads.Count];
            long offset = reads.Count * 4L;
            for (int i = 0; i < reads.Count; i++)
            {
                uint error = ReadError(response, i * 4);
                byte[] data = null;
                if (offset + reads[i].Length <= response.Length)
                {
                    data = response.AsSpan((int)offset, (int)reads[i].Length).ToArray();
                }

                offset += reads[i].Length;
                results[i] = new SubResult(error, data);
            }

            return results;
        }

        /// <summary>The request of ADSIGRP_SUMUP_WRITE: index group, index offset and length of every sub-request, then all data.</summary>
        public static byte[] EncodeWrite(IReadOnlyList<SubWrite> writes)
        {
            int length = writes.Count * 12;
            foreach (SubWrite write in writes)
            {
                length += write.Data.Length;
            }

            byte[] request = new byte[length];
            int offset = writes.Count * 12;
            for (int i = 0; i < writes.Count; i++)
            {
                Span<byte> entry = request.AsSpan(i * 12, 12);
                BinaryPrimitives.WriteUInt32LittleEndian(entry, writes[i].IndexGroup);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], writes[i].IndexOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)writes[i].Data.Length);
                writes[i].Data.CopyTo(request, offset);
                offset += writes[i].Data.Length;
            }

            return request;
        }

        /// <summary>The response of ADSIGRP_SUMUP_WRITE: the error code of every sub-request.</summary>
        public static SubResult[] DecodeWrite(int count, byte[] response)
        {
            response ??= [];
            SubResult[] results = new SubResult[count];
            for (int i = 0; i < count; i++)
            {
                results[i] = new SubResult(ReadError(response, i * 4), null);
            }

            return results;
        }

        /// <summary>
        /// The request of ADSIGRP_SUMUP_READWRITE: index group, index offset, read length and write length of
        /// every sub-request, then all write data.
        /// </summary>
        public static byte[] EncodeReadWrite(IReadOnlyList<SubReadWrite> requests)
        {
            int length = requests.Count * 16;
            foreach (SubReadWrite request in requests)
            {
                length += request.Data.Length;
            }

            byte[] bytes = new byte[length];
            int offset = requests.Count * 16;
            for (int i = 0; i < requests.Count; i++)
            {
                Span<byte> entry = bytes.AsSpan(i * 16, 16);
                BinaryPrimitives.WriteUInt32LittleEndian(entry, requests[i].IndexGroup);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], requests[i].IndexOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], requests[i].ReadLength);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], (uint)requests[i].Data.Length);
                requests[i].Data.CopyTo(bytes, offset);
                offset += requests[i].Data.Length;
            }

            return bytes;
        }

        /// <summary>
        /// The response of ADSIGRP_SUMUP_READWRITE: the error code and the length of the returned data of every
        /// sub-request, then the returned data of all sub-requests.
        /// </summary>
        public static SubResult[] DecodeReadWrite(int count, byte[] response)
        {
            response ??= [];
            SubResult[] results = new SubResult[count];
            long offset = count * 8L;
            for (int i = 0; i < count; i++)
            {
                uint error = ReadError(response, i * 8);
                uint length = (i * 8) + 8 <= response.Length ? BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan((i * 8) + 4, 4)) : 0;
                byte[] data = null;
                if (offset + length <= response.Length)
                {
                    data = response.AsSpan((int)offset, (int)length).ToArray();
                }

                offset += length;
                results[i] = new SubResult(error, data);
            }

            return results;
        }

        public static async Task<SubResult[]> ReadAsync(AdsClient client, IReadOnlyList<SubRead> reads, CancellationToken cancellationToken)
        {
            uint responseLength = (uint)(reads.Count * 4);
            foreach (SubRead read in reads)
            {
                responseLength += read.Length;
            }

            byte[] response = await RunAsync(client, SumRead, reads.Count, EncodeRead(reads), responseLength, cancellationToken).ConfigureAwait(false);
            return DecodeRead(reads, response);
        }

        public static async Task<SubResult[]> WriteAsync(AdsClient client, IReadOnlyList<SubWrite> writes, CancellationToken cancellationToken)
        {
            byte[] response = await RunAsync(client, SumWrite, writes.Count, EncodeWrite(writes), (uint)(writes.Count * 4), cancellationToken).ConfigureAwait(false);
            return DecodeWrite(writes.Count, response);
        }

        public static async Task<SubResult[]> ReadWriteAsync(AdsClient client, IReadOnlyList<SubReadWrite> requests, CancellationToken cancellationToken)
        {
            uint responseLength = (uint)(requests.Count * 8);
            foreach (SubReadWrite request in requests)
            {
                responseLength += request.ReadLength;
            }

            byte[] response = await RunAsync(client, SumReadWrite, requests.Count, EncodeReadWrite(requests), responseLength, cancellationToken).ConfigureAwait(false);
            return DecodeReadWrite(requests.Count, response);
        }

        /// <summary>
        /// Splits <paramref name="items"/> into the chunks one sum command each carries: at most
        /// <see cref="MaxSubRequests"/> sub-requests and <see cref="MaxData"/> bytes.
        /// </summary>
        public static List<List<T>> Chunk<T>(IEnumerable<T> items, Func<T, long> cost)
        {
            List<List<T>> chunks = [];
            List<T> chunk = [];
            long size = 0;
            foreach (T item in items)
            {
                long itemCost = cost(item);
                if ((chunk.Count == MaxSubRequests) || ((chunk.Count > 0) && (size + itemCost > MaxData)))
                {
                    chunks.Add(chunk);
                    chunk = [];
                    size = 0;
                }

                chunk.Add(item);
                size += itemCost;
            }

            if (chunk.Count > 0)
            {
                chunks.Add(chunk);
            }

            return chunks;
        }

        private static async Task<byte[]> RunAsync(AdsClient client, uint indexGroup, int count, byte[] request, uint responseLength, CancellationToken cancellationToken)
        {
            AdsWriteReadCommandResponse response = await new AdsWriteReadCommand(indexGroup, (uint)count, request, responseLength)
                .RunAsync(client.Ams, cancellationToken)
                .ConfigureAwait(false);
            return response.Data;
        }

        private static uint ReadError(byte[] response, int offset)
        {
            // a response that ends before the error code of a sub-request is reported as an invalid response
            return offset + 4 <= response.Length
                ? BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(offset, 4))
                : (uint)AdsError.InvalidResponseReceived;
        }
    }
}
