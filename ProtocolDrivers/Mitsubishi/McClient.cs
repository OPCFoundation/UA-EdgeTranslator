namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Globalization;
    using System.IO;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>The MC protocol commands the binding uses.</summary>
    public static class McCommands
    {
        /// <summary>Batch Read in word or bit units.</summary>
        public const ushort BatchRead = 0x0401;

        /// <summary>Batch Write in word or bit units.</summary>
        public const ushort BatchWrite = 0x1401;

        /// <summary>The subcommand of the Q/L format in word units.</summary>
        public const ushort WordUnits = 0x0000;

        /// <summary>The subcommand of the Q/L format in bit units.</summary>
        public const ushort BitUnits = 0x0001;
    }

    /// <summary>A request the controller answered with an end code other than zero.</summary>
    public sealed class McProtocolException : Exception
    {
        public McProtocolException(ushort endCode, string message)
            : base(message)
        {
            EndCode = endCode;
        }

        /// <summary>The end code of the response, such as 0xC056 for a device number out of range.</summary>
        public ushort EndCode { get; }
    }

    /// <summary>
    /// Encodes the requests and decodes the responses of the 3E and 4E frames of the MC protocol,
    /// in binary and in ASCII code, with the Q/L format of the device commands.
    /// </summary>
    public static class McFrames
    {
        /// <summary>The header of a binary 3E response up to and including the response data length.</summary>
        public const int BinaryHeader3E = 9;

        /// <summary>The header of a binary 4E response up to and including the response data length.</summary>
        public const int BinaryHeader4E = 13;

        /// <summary>The header of an ASCII 3E response up to and including the response data length.</summary>
        public const int AsciiHeader3E = 18;

        /// <summary>The header of an ASCII 4E response up to and including the response data length.</summary>
        public const int AsciiHeader4E = 26;

        /// <summary>
        /// Builds a Batch Read or Batch Write request. <paramref name="words"/> carries the data of a write in
        /// word units and <paramref name="bits"/> the data of a write in bit units; both are null for a read.
        /// </summary>
        public static byte[] BuildRequest(
            McSettings settings,
            McEndpoint route,
            ushort serial,
            ushort timer,
            ushort command,
            ushort subcommand,
            McDevice device,
            uint number,
            int points,
            ushort[] words = null,
            bool[] bits = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(route);
            ArgumentNullException.ThrowIfNull(device);

            if (settings.DataCode == McDataCode.Ascii)
            {
                return BuildAsciiRequest(settings, route, serial, timer, command, subcommand, device, number, points, words, bits);
            }

            using MemoryStream body = new();
            WriteUInt16(body, command);
            WriteUInt16(body, subcommand);
            body.WriteByte((byte)number);
            body.WriteByte((byte)(number >> 8));
            body.WriteByte((byte)(number >> 16));
            body.WriteByte(device.Code);
            WriteUInt16(body, (ushort)points);

            if (words != null)
            {
                foreach (ushort word in words)
                {
                    WriteUInt16(body, word);
                }
            }
            else if (bits != null)
            {
                // two points per byte, the first in the upper four bits
                for (int i = 0; i < bits.Length; i += 2)
                {
                    int value = (bits[i] ? 0x10 : 0x00) | ((i + 1 < bits.Length) && bits[i + 1] ? 0x01 : 0x00);
                    body.WriteByte((byte)value);
                }
            }

            using MemoryStream frame = new();
            if (settings.Frame == McFrameFormat.Frame4E)
            {
                frame.WriteByte(0x54);
                frame.WriteByte(0x00);
                WriteUInt16(frame, serial);
                WriteUInt16(frame, 0);
            }
            else
            {
                frame.WriteByte(0x50);
                frame.WriteByte(0x00);
            }

            frame.WriteByte(route.Network);
            frame.WriteByte(route.Station);
            WriteUInt16(frame, settings.IoNumber);
            frame.WriteByte(settings.ModuleStation);
            WriteUInt16(frame, (ushort)(2 + body.Length));
            WriteUInt16(frame, timer);
            body.WriteTo(frame);
            return frame.ToArray();
        }

        private static byte[] BuildAsciiRequest(
            McSettings settings,
            McEndpoint route,
            ushort serial,
            ushort timer,
            ushort command,
            ushort subcommand,
            McDevice device,
            uint number,
            int points,
            ushort[] words,
            bool[] bits)
        {
            StringBuilder body = new();
            body.Append(Hex(command, 4)).Append(Hex(subcommand, 4)).Append(device.AsciiCode);

            string digits = device.FormatNumber(number, settings.Series);
            if (digits.Length > 6)
            {
                throw new ArgumentOutOfRangeException(nameof(number), $"The device number {digits} of {device.Name} does not fit in the six characters of ASCII code.");
            }

            body.Append(digits.PadLeft(6, '0')).Append(Hex((uint)points, 4));

            if (words != null)
            {
                foreach (ushort word in words)
                {
                    body.Append(Hex(word, 4));
                }
            }
            else if (bits != null)
            {
                foreach (bool bit in bits)
                {
                    body.Append(bit ? '1' : '0');
                }
            }

            StringBuilder frame = new();
            frame.Append(settings.Frame == McFrameFormat.Frame4E ? "5400" + Hex(serial, 4) + "0000" : "5000");
            frame.Append(Hex(route.Network, 2))
                .Append(Hex(route.Station, 2))
                .Append(Hex(settings.IoNumber, 4))
                .Append(Hex(settings.ModuleStation, 2))
                .Append(Hex((uint)(4 + body.Length), 4))
                .Append(Hex(timer, 4))
                .Append(body);
            return Encoding.ASCII.GetBytes(frame.ToString());
        }

        /// <summary>The length of the response header up to and including the response data length.</summary>
        public static int ResponseHeaderLength(McSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            bool fourE = settings.Frame == McFrameFormat.Frame4E;
            if (settings.DataCode == McDataCode.Ascii)
            {
                return fourE ? AsciiHeader4E : AsciiHeader3E;
            }

            return fourE ? BinaryHeader4E : BinaryHeader3E;
        }

        /// <summary>
        /// Checks the subheader of a response header, and the serial number of a 4E frame, and returns the length of the
        /// rest of the response, which starts with the end code.
        /// </summary>
        public static int ParseResponseHeader(McSettings settings, ushort serial, ReadOnlySpan<byte> header)
        {
            ArgumentNullException.ThrowIfNull(settings);
            if (header.Length != ResponseHeaderLength(settings))
            {
                throw new InvalidDataException("The MC protocol response header is truncated.");
            }

            bool fourE = settings.Frame == McFrameFormat.Frame4E;
            if (settings.DataCode == McDataCode.Ascii)
            {
                string text = Encoding.ASCII.GetString(header);
                if (!text.StartsWith(fourE ? "D400" : "D000", StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"The response starts with {text.Substring(0, 4)}, which is not the subheader of an MC protocol {(fourE ? "4E" : "3E")} response.");
                }

                if (fourE && (ParseHex(text.AsSpan(4, 4)) != serial))
                {
                    throw new InvalidDataException("The serial number of the MC protocol response does not match the request.");
                }

                int length = (int)ParseHex(text.AsSpan(text.Length - 4, 4));
                if (length < 4)
                {
                    throw new InvalidDataException("The MC protocol response has no end code.");
                }

                return length;
            }

            if ((header[0] != (fourE ? 0xD4 : 0xD0)) || (header[1] != 0x00))
            {
                throw new InvalidDataException($"The response starts with {header[0]:X2}{header[1]:X2}, which is not the subheader of an MC protocol {(fourE ? "4E" : "3E")} response.");
            }

            if (fourE && ((header[2] | (header[3] << 8)) != serial))
            {
                throw new InvalidDataException("The serial number of the MC protocol response does not match the request.");
            }

            int binaryLength = header[header.Length - 2] | (header[header.Length - 1] << 8);
            if (binaryLength < 2)
            {
                throw new InvalidDataException("The MC protocol response has no end code.");
            }

            return binaryLength;
        }

        /// <summary>Reads the end code at the start of the rest of a response; the data follows it.</summary>
        public static ushort ParseEndCode(McSettings settings, ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> data)
        {
            ArgumentNullException.ThrowIfNull(settings);
            if (settings.DataCode == McDataCode.Ascii)
            {
                data = rest.Slice(4);
                return (ushort)ParseHex(Encoding.ASCII.GetString(rest.Slice(0, 4)).AsSpan());
            }

            data = rest.Slice(2);
            return (ushort)(rest[0] | (rest[1] << 8));
        }

        /// <summary>Decodes the response data of a Batch Read in word units.</summary>
        public static ushort[] DecodeWords(McSettings settings, ReadOnlySpan<byte> data, int count)
        {
            ArgumentNullException.ThrowIfNull(settings);
            int size = settings.DataCode == McDataCode.Ascii ? 4 : 2;
            if (data.Length != count * size)
            {
                throw new InvalidDataException($"The controller returned {data.Length / size} words instead of {count}.");
            }

            ushort[] words = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                words[i] = settings.DataCode == McDataCode.Ascii
                    ? (ushort)ParseHex(Encoding.ASCII.GetString(data.Slice(i * 4, 4)).AsSpan())
                    : (ushort)(data[i * 2] | (data[(i * 2) + 1] << 8));
            }

            return words;
        }

        /// <summary>Decodes the response data of a Batch Read in bit units.</summary>
        public static bool[] DecodeBits(McSettings settings, ReadOnlySpan<byte> data, int count)
        {
            ArgumentNullException.ThrowIfNull(settings);
            bool[] bits = new bool[count];
            if (settings.DataCode == McDataCode.Ascii)
            {
                if (data.Length != count)
                {
                    throw new InvalidDataException($"The controller returned {data.Length} bits instead of {count}.");
                }

                for (int i = 0; i < count; i++)
                {
                    bits[i] = data[i] switch
                    {
                        (byte)'0' => false,
                        (byte)'1' => true,
                        _ => throw new InvalidDataException("The controller returned a bit that is neither 0 nor 1.")
                    };
                }

                return bits;
            }

            if (data.Length != (count + 1) / 2)
            {
                throw new InvalidDataException($"The controller returned {data.Length * 2} bits instead of {count}.");
            }

            for (int i = 0; i < count; i++)
            {
                int value = data[i / 2];
                bits[i] = ((i % 2 == 0) ? (value >> 4) : value & 0x0F) != 0;
            }

            return bits;
        }

        private static void WriteUInt16(Stream stream, ushort value)
        {
            stream.WriteByte((byte)value);
            stream.WriteByte((byte)(value >> 8));
        }

        private static string Hex(uint value, int digits)
        {
            return value.ToString("X" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }

        private static uint ParseHex(ReadOnlySpan<char> text)
        {
            if (!uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value))
            {
                throw new InvalidDataException($"{text.ToString()} in the MC protocol response is not a hexadecimal number.");
            }

            return value;
        }
    }

    /// <summary>
    /// An MC protocol client: sends Batch Read and Batch Write requests in the frame and data code of
    /// <see cref="McSettings"/> over a connection to an Ethernet module or the built-in Ethernet port
    /// of a MELSEC controller, one request at a time.
    /// </summary>
    public sealed class McClient : IAsyncDisposable
    {
        private readonly Func<CancellationToken, Task<Stream>> _connect;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private Stream _stream;
        private ushort _serial;

        public McClient(McSettings settings, McEndpoint endpoint, Func<CancellationToken, Task<Stream>> connect)
        {
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        }

        public McSettings Settings { get; }

        public McEndpoint Endpoint { get; }

        /// <summary>True while the connection to the controller is open.</summary>
        public bool IsOpen => Volatile.Read(ref _stream) != null;

        /// <summary>Opens a TCP connection to the host and port of an endpoint.</summary>
        public static Func<CancellationToken, Task<Stream>> TcpConnector(string host, int port)
        {
            return async cancellationToken =>
            {
                Socket socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        /// <summary>Opens the connection unless it is open.</summary>
        public async Task OpenAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>Closes the connection; the next request opens it again.</summary>
        public void Close()
        {
            Stream stream = Interlocked.Exchange(ref _stream, null);
            stream?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Close();
            return ValueTask.CompletedTask;
        }

        /// <summary>Reads <paramref name="count"/> words with Batch Read in word units.</summary>
        public async Task<ushort[]> ReadWordsAsync(McDevice device, uint number, int count, ushort timer, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            byte[] data = await RequestAsync(McCommands.BatchRead, McCommands.WordUnits, device, number, count, null, null, timer, timeout, "read", cancellationToken).ConfigureAwait(false);
            return McFrames.DecodeWords(Settings, data, count);
        }

        /// <summary>Writes words with Batch Write in word units.</summary>
        public async Task WriteWordsAsync(McDevice device, uint number, ushort[] words, ushort timer, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(words);
            byte[] data = await RequestAsync(McCommands.BatchWrite, McCommands.WordUnits, device, number, words.Length, words, null, timer, timeout, "write", cancellationToken).ConfigureAwait(false);
            ExpectNoData(data);
        }

        /// <summary>Reads <paramref name="count"/> bits with Batch Read in bit units.</summary>
        public async Task<bool[]> ReadBitsAsync(McDevice device, uint number, int count, ushort timer, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            byte[] data = await RequestAsync(McCommands.BatchRead, McCommands.BitUnits, device, number, count, null, null, timer, timeout, "read", cancellationToken).ConfigureAwait(false);
            return McFrames.DecodeBits(Settings, data, count);
        }

        /// <summary>Writes bits with Batch Write in bit units.</summary>
        public async Task WriteBitsAsync(McDevice device, uint number, bool[] bits, ushort timer, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(bits);
            byte[] data = await RequestAsync(McCommands.BatchWrite, McCommands.BitUnits, device, number, bits.Length, null, bits, timer, timeout, "write", cancellationToken).ConfigureAwait(false);
            ExpectNoData(data);
        }

        private static void ExpectNoData(byte[] data)
        {
            if (data.Length != 0)
            {
                throw new InvalidDataException("The controller answered a Batch Write with data.");
            }
        }

        private async Task EnsureOpenAsync(CancellationToken cancellationToken)
        {
            if (_stream == null)
            {
                Stream stream = await _connect(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _stream, stream ?? throw new IOException("The connection to the controller could not be opened."));
            }
        }

        private async Task<byte[]> RequestAsync(
            ushort command,
            ushort subcommand,
            McDevice device,
            uint number,
            int points,
            ushort[] words,
            bool[] bits,
            ushort timer,
            TimeSpan timeout,
            string operation,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(device);
            string target = device.Name + device.FormatNumber(number, Settings.Series);

            using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            CancellationToken token = timeoutSource.Token;

            try
            {
                await _lock.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The {operation} of {target} timed out after {timeout.TotalMilliseconds} ms while waiting for an earlier request.");
            }

            try
            {
                await EnsureOpenAsync(token).ConfigureAwait(false);
                Stream stream = _stream;

                ushort serial = unchecked(++_serial);
                byte[] request = McFrames.BuildRequest(Settings, Endpoint, serial, timer, command, subcommand, device, number, points, words, bits);
                await stream.WriteAsync(request, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);

                byte[] header = new byte[McFrames.ResponseHeaderLength(Settings)];
                await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                int length = McFrames.ParseResponseHeader(Settings, serial, header);

                byte[] rest = new byte[length];
                await stream.ReadExactlyAsync(rest, token).ConfigureAwait(false);

                ushort endCode = McFrames.ParseEndCode(Settings, rest, out ReadOnlySpan<byte> data);
                if (endCode != 0)
                {
                    throw new McProtocolException(endCode, $"The controller rejected the {operation} of {target} with end code 0x{endCode:X4}.");
                }

                return data.ToArray();
            }
            catch (McProtocolException)
            {
                // the response was read completely, so the connection stays usable
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Close();
                throw new TimeoutException($"The controller did not answer the {operation} of {target} within {timeout.TotalMilliseconds} ms.");
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is SocketException || ex is ObjectDisposedException || ex is OperationCanceledException)
            {
                // the position in the byte stream is unknown, so the next request starts on a new connection
                Close();
                throw;
            }
            finally
            {
                _lock.Release();
            }
        }
    }
}
