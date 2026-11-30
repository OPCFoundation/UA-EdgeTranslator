namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Text;
    using System.Threading.Tasks;
    using static MCProtocol.Mitsubishi;

    public class MitsubishiAsset : IAsset
    {
        private Plc _plc = null;

        // the MC protocol client keeps per-request state, so only one request may be in flight at a time
        private readonly SemaphoreSlim _requestLock = new(1, 1);

        private string _endpoint = string.Empty;

        public bool IsConnected { get; private set; } = false;

        public MitsubishiAsset()
        {
        }

        /// <summary>
        /// Uses an already opened MC protocol client.
        /// </summary>
        public MitsubishiAsset(Plc plc)
        {
            _plc = plc ?? throw new ArgumentNullException(nameof(plc));
            IsConnected = true;
        }

        private void ConnectCore(string ipAddress, int port)
        {
            try
            {
                DisconnectCore();

                _endpoint = ipAddress + ":" + port.ToString();

                _plc = new McProtocolTcp(ipAddress, port, McFrame.MC3E);
                var result = _plc.Open().GetAwaiter().GetResult();

                Log.Logger.Information("Connected to Mitsubishi PLC: " + result.ToString());

                IsConnected = true;
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex.Message, ex);
            }
        }

        private void DisconnectCore()
        {
            if (_plc != null)
            {
                _plc.Close();
                _plc = null;
            }

            IsConnected = false;
        }

        public string GetRemoteEndpoint()
        {
            return _endpoint;
        }

        private async Task<object> ReadCoreAsync(AssetTag tag, CancellationToken cancellationToken)
        {
            McAddress address = McAddress.Parse(tag.Address);

            if ((tag.Type == "Boolean") && address.IsBitDevice)
            {
                int[] bits = new int[1];
                int endCode = await RunAsync(plc => plc.GetBitDevice(address.Device, address.Number, 1, bits), cancellationToken).ConfigureAwait(false);
                ThrowOnEndCode(endCode, "read", address);
                return bits[0] != 0;
            }

            int byteCount = GetByteCount(tag, address);
            int points = (byteCount + 1) / 2;

            byte[] response = await RunAsync(plc => plc.ReadDeviceBlock(address.Device, address.Number, points), cancellationToken).ConfigureAwait(false);

            // a successful read returns exactly two bytes per word, an error returns the PLC's error information instead
            if ((response == null) || (response.Length != points * 2))
            {
                throw new InvalidOperationException($"The Mitsubishi PLC rejected the read of {address}.");
            }

            byte[] tagBytes = response[..byteCount];

            if (tag.Type == "Float")
            {
                return BitConverter.ToSingle(tagBytes);
            }
            else if (tag.Type == "Boolean")
            {
                return Array.Exists(tagBytes, b => b != 0);
            }
            else if (tag.Type == "Integer")
            {
                // Integer tags are exposed as Int32; a single-word value is sign-extended.
                return (tagBytes.Length >= 4) ? BitConverter.ToInt32(tagBytes) : (int)BitConverter.ToInt16(tagBytes);
            }
            else if (tag.Type == "String")
            {
                return Encoding.UTF8.GetString(tagBytes).TrimEnd('\0');
            }
            else
            {
                throw new ArgumentException("Type not supported by Mitsubishi.");
            }
        }

        private async Task WriteCoreAsync(AssetTag tag, object value, CancellationToken cancellationToken)
        {
            McAddress address = McAddress.Parse(tag.Address);

            if ((tag.Type == "Boolean") && address.IsBitDevice)
            {
                int[] bits = [bool.Parse(value.ToString()) ? 1 : 0];
                int bitEndCode = await RunAsync(plc => plc.SetBitDevice(address.Device, address.Number, 1, bits), cancellationToken).ConfigureAwait(false);
                ThrowOnEndCode(bitEndCode, "write", address);
                return;
            }

            int byteCount = GetByteCount(tag, address);
            byte[] tagBytes = null;

            if (tag.Type == "Float")
            {
                tagBytes = BitConverter.GetBytes(float.Parse(value.ToString()));
            }
            else if (tag.Type == "Boolean")
            {
                tagBytes = BitConverter.GetBytes((short)(bool.Parse(value.ToString()) ? 1 : 0));
            }
            else if (tag.Type == "Integer")
            {
                tagBytes = (byteCount >= 4)
                    ? BitConverter.GetBytes(int.Parse(value.ToString()))
                    : BitConverter.GetBytes(short.Parse(value.ToString()));
            }
            else if (tag.Type == "String")
            {
                tagBytes = Encoding.UTF8.GetBytes(value.ToString());
                if (tagBytes.Length > byteCount)
                {
                    throw new ArgumentException($"The string is {tagBytes.Length} bytes long, but {address} holds only {byteCount} bytes.");
                }

                Array.Resize(ref tagBytes, byteCount);
            }
            else
            {
                throw new ArgumentException("Type not supported by Mitsubishi.");
            }

            // devices are written in whole words
            if (tagBytes.Length % 2 != 0)
            {
                Array.Resize(ref tagBytes, tagBytes.Length + 1);
            }

            int points = tagBytes.Length / 2;
            int endCode = await RunAsync(plc => plc.WriteDeviceBlock(address.Device, address.Number, points, tagBytes), cancellationToken).ConfigureAwait(false);
            ThrowOnEndCode(endCode, "write", address);
        }

        /// <summary>
        /// The number of bytes a tag occupies: the href's byte count, or the size of the tag's type.
        /// </summary>
        public static int GetByteCount(AssetTag tag, McAddress address)
        {
            if (address.ByteCount.HasValue)
            {
                return address.ByteCount.Value;
            }

            return tag.Type switch
            {
                "Float" => 4,
                "Integer" => 4,
                "Boolean" => 2,
                "String" => throw new ArgumentException($"String tags need a byte count in the href, for example {address}?20."),
                _ => throw new ArgumentException("Type not supported by Mitsubishi.")
            };
        }

        private async Task<T> RunAsync<T>(Func<Plc, Task<T>> request, CancellationToken cancellationToken)
        {
            await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Plc plc = _plc ?? throw new InvalidOperationException("Not connected to the Mitsubishi PLC.");
                return await request(plc).ConfigureAwait(false);
            }
            finally
            {
                _requestLock.Release();
            }
        }

        private static void ThrowOnEndCode(int endCode, string operation, McAddress address)
        {
            if (endCode != 0)
            {
                throw new InvalidOperationException($"The Mitsubishi PLC rejected the {operation} of {address} with end code 0x{endCode:X4}.");
            }
        }

        private string ExecuteActionCore(MethodState method, IList<object> inputArgs, ref IList<object> outputArgs)
        {
            return null;
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            ConnectCore(ipAddress, port);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            DisconnectCore();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisconnectCore();
            return ValueTask.CompletedTask;
        }

        public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            return ReadCoreAsync(tag, cancellationToken);
        }

        public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            return WriteCoreAsync(tag, value, cancellationToken);
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            IList<object> outputArgs = null;
            string status = ExecuteActionCore(method, inputArgs, ref outputArgs);
            return Task.FromResult(AssetActionResult.FromOutputs(status, outputArgs));
        }
    }
}
