namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using NModbus;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Modbus TCP implementation of IAsset using NModbus.
    /// Connect(ipAddress, port): ipAddress = host, port = TCP port.
    /// </summary>
    public class ModbusTCPAsset : IBatchAsset
    {
        public enum FunctionCode : byte
        {
            ReadCoilStatus = 1,
            ReadInputStatus = 2,
            ReadHoldingRegisters = 3,
            ReadInputRegisters = 4,
            ForceSingleCoil = 5,
            PresetSingleRegister = 6,
            ReadExceptionStatus = 7,
            ForceMultipleCoils = 15,
            PresetMultipleRegisters = 16
        }

        private readonly object _lock = new object();

        private TcpClient _tcpClient;
        private IModbusMaster _master;

        // WoT action name -> the Modbus write tag it maps to (populated at asset creation).
        private Dictionary<string, AssetTag> _actionTags;

        private string _endpoint = string.Empty;

        // Modbus uses long timeouts (10 seconds minimum)
        private const int _timeout = 10000;

        // Deliberately throttle writes so a small / single-threaded Modbus server
        // (such as the OpenModSim demo) is not overwhelmed by back-to-back writes.
        private const int _writeThrottleMilliseconds = 1000;

        public bool IsConnected { get; private set; } = false;

        public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            // Tear down any previous connection first (no I/O wait involved).
            DisconnectCore();

            TcpClient client = new TcpClient();
            await client.ConnectAsync(ipAddress, port, cancellationToken).ConfigureAwait(false);

            client.GetStream().ReadTimeout = _timeout;
            client.GetStream().WriteTimeout = _timeout;

            ModbusFactory factory = new ModbusFactory();
            IModbusMaster master = factory.CreateMaster(client);
            master.Transport.ReadTimeout = _timeout;
            master.Transport.WriteTimeout = _timeout;

            lock (_lock)
            {
                _tcpClient = client;
                _master = master;
                _endpoint = ipAddress + ":" + port.ToString();

                IsConnected = true;
            }
        }

        public string GetRemoteEndpoint()
        {
            return _endpoint;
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

        private void DisconnectCore()
        {
            lock (_lock)
            {
                try { _master?.Dispose(); } catch { /* ignore */ }
                _master = null;

                if (_tcpClient != null)
                {
                    try { _tcpClient.Close(); } catch { /* ignore */ }
                    _tcpClient = null;
                }

                IsConnected = false;
            }
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            object value = null;

            FunctionCode functionCode = tag.Entity switch
            {
                "HoldingRegister" => FunctionCode.ReadHoldingRegisters,
                "InputRegister" => FunctionCode.ReadInputRegisters,
                "Coil" => FunctionCode.ReadCoilStatus,
                "DiscreteInput" => FunctionCode.ReadInputStatus,
                _ => throw UnsupportedEntity(tag.Entity)
            };

            string[] addressParts = tag.Address.Split(['?', '&', '=']);

            if ((addressParts.Length == 3) && (addressParts[1] == "quantity"))
            {
                ushort quantity = ushort.Parse(addressParts[2]);
                byte[] tagBytes = await Read(addressParts[0], tag.UnitID, functionCode.ToString(), quantity).ConfigureAwait(false);

                if ((tagBytes != null) && (tagBytes.Length > 0))
                {
                    value = ModbusValueCodec.Decode(tag, tagBytes);
                }
            }

            return value;
        }

        private static Exception UnsupportedEntity(string entity)
        {
            string message = $"Unsupported Modbus entity '{entity ?? "(null)"}'. Expected one of: HoldingRegister, InputRegister, Coil, DiscreteInput.";
            Log.Logger.Error(message);
            return new ArgumentException(message);
        }

        private static Exception ReadOnlyEntity(string entity)
        {
            string message = $"Modbus entity '{entity ?? "(null)"}' is read-only and cannot be written.";
            Log.Logger.Error(message);
            return new InvalidOperationException(message);
        }

        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            bool writeCoil = tag.Entity switch
            {
                "HoldingRegister" => false,
                "Coil" => true,
                "InputRegister" => throw ReadOnlyEntity(tag.Entity),
                "DiscreteInput" => throw ReadOnlyEntity(tag.Entity),
                _ => throw UnsupportedEntity(tag.Entity)
            };

            string[] addressParts = tag.Address.Split(['?', '&', '=']);

            if (writeCoil && tag.ElementCount.HasValue)
            {
                await WriteCoils(addressParts[0], tag.UnitID, ModbusStructureCodec.EncodeCoils(tag, value)).ConfigureAwait(false);
                return;
            }

            byte[] tagBytes;
            if (ModbusStructureCodec.NeedsCurrentValue(tag))
            {
                // The fields a structure value omits keep their current bytes, so read them first.
                byte[] current = await Read(addressParts[0], tag.UnitID, FunctionCode.ReadHoldingRegisters.ToString(), (ushort)ModbusStructureCodec.Quantity(tag)).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Modbus asset " + _endpoint + " is not connected.");
                tagBytes = ModbusStructureCodec.Encode(tag, value, current);
            }
            else
            {
                tagBytes = ModbusValueCodec.Encode(tag, value);
            }

            await Write(addressParts[0], tag.UnitID, tagBytes, writeCoil, ModbusValueCodec.EncodesWireOrder(tag)).ConfigureAwait(false);
        }

        /// <summary>
        /// Registers the Modbus write tags that back this asset's WoT actions, keyed by
        /// action name. Called once by the protocol driver at asset-creation time.
        /// </summary>
        public void SetActionTags(Dictionary<string, AssetTag> actionTags)
        {
            _actionTags = actionTags;
        }

        public async Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            string actionName = method?.BrowseName.Name;
            if (string.IsNullOrEmpty(actionName) || (_actionTags == null) || !_actionTags.TryGetValue(actionName, out AssetTag tag))
            {
                return AssetActionResult.FromStatus($"No Modbus form found for action '{actionName}'.");
            }

            if (string.IsNullOrEmpty(tag.Address))
            {
                return AssetActionResult.FromStatus($"Modbus action '{actionName}' has no target address.");
            }

            try
            {
                // An action invocation is a Modbus write: reuse the property write path
                // (entity dispatch, encoding, read-only rejection and function-code choice).
                await WriteAsync(tag, ResolveActionValue(tag, inputArgs), cancellationToken).ConfigureAwait(false);
                return AssetActionResult.FromStatus("ok");
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "Failed to execute Modbus action '{Action}'.", actionName);
                return AssetActionResult.FromStatus(ex.Message);
            }
        }

        private static object ResolveActionValue(AssetTag tag, IList<object> inputArgs)
        {
            if ((inputArgs != null) && (inputArgs.Count > 0) && (inputArgs[0] != null))
            {
                return inputArgs[0];
            }

            // Nullary action (typical for a coil pulse / "button"): default a Coil to "true".
            if (tag.Entity == "Coil")
            {
                return true;
            }

            throw new ArgumentException($"Action for entity '{tag.Entity}' requires an input value.");
        }

        private Task<byte[]> Read(string addressWithinAsset, byte unitID, string function, ushort count)
        {
            lock (_lock)
            {
                // Not connected (never, or torn down for a reconnect): report it rather
                // than dereference a missing master, so callers take the reconnect path.
                if (_master == null)
                {
                    IsConnected = false;
                    return Task.FromResult<byte[]>(null);
                }

                try
                {
                    return ReadCore(addressWithinAsset, unitID, function, count);
                }
                catch (Exception ex) when (IsConnectionLost(ex))
                {
                    // The server closed or broke the connection: drop it once, so the other
                    // tags stop reading a dead socket until the connection is re-established.
                    Log.Logger.Warning("Modbus connection to {Endpoint} lost: {Reason}", _endpoint, ex.Message);
                    DisconnectCore();
                    return Task.FromResult<byte[]>(null);
                }
            }
        }

        /// <summary>
        /// Reads several tags with as few Modbus requests as possible: tags of the same unit
        /// and table whose ranges touch or overlap are read with one request (up to 125
        /// registers or 2000 bits). A Modbus exception for a coalesced request (for example
        /// an illegal address between two tags) makes its tags read one by one.
        /// </summary>
        public Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
        {
            return ModbusBatch.ReadManyAsync(tags, ReadBlockAsync, ReadAsync, _ => !IsConnected, ex => ex is SlaveException, cancellationToken);
        }

        /// <summary>
        /// Writes several tags with as few Modbus requests as possible: adjacent holding
        /// registers (or coils) of the same unit are written with one request. The write
        /// throttle applies once per request instead of once per tag.
        /// </summary>
        public Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
        {
            return ModbusBatch.WriteManyAsync(tags, values, WriteBlockAsync, WriteAsync, _ => !IsConnected, ex => ex is SlaveException, cancellationToken);
        }

        private Task<byte[]> ReadBlockAsync(ModbusReadBlock block, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                IModbusMaster master = RequireMaster();
                try
                {
                    byte[] data = block.Table switch
                    {
                        ModbusTable.HoldingRegister => ModbusValueCodec.RegistersToWireBytes(master.ReadHoldingRegisters(block.UnitId, block.Start, block.Quantity)),
                        ModbusTable.InputRegister => ModbusValueCodec.RegistersToWireBytes(master.ReadInputRegisters(block.UnitId, block.Start, block.Quantity)),
                        ModbusTable.Coil => ModbusValueCodec.CoilsToWireBytes(master.ReadCoils(block.UnitId, block.Start, block.Quantity)),
                        _ => ModbusValueCodec.CoilsToWireBytes(master.ReadInputs(block.UnitId, block.Start, block.Quantity))
                    };

                    return Task.FromResult(data);
                }
                catch (Exception ex) when (IsConnectionLost(ex))
                {
                    Log.Logger.Warning("Modbus connection to {Endpoint} lost: {Reason}", _endpoint, ex.Message);
                    DisconnectCore();
                    throw;
                }
            }
        }

        private async Task WriteBlockAsync(ModbusWriteBlock block, CancellationToken cancellationToken)
        {
            await Task.Delay(_writeThrottleMilliseconds, cancellationToken).ConfigureAwait(false);

            lock (_lock)
            {
                IModbusMaster master = RequireMaster();
                try
                {
                    if (block.IsCoil)
                    {
                        if (block.Coils.Length == 1)
                        {
                            master.WriteSingleCoil(block.UnitId, block.Start, block.Coils[0]);
                        }
                        else
                        {
                            master.WriteMultipleCoils(block.UnitId, block.Start, block.Coils);
                        }
                    }
                    else if (block.Registers.Length == 1)
                    {
                        master.WriteSingleRegister(block.UnitId, block.Start, block.Registers[0]);
                    }
                    else
                    {
                        master.WriteMultipleRegisters(block.UnitId, block.Start, block.Registers);
                    }
                }
                catch (Exception ex) when (IsConnectionLost(ex))
                {
                    Log.Logger.Warning("Modbus connection to {Endpoint} lost: {Reason}", _endpoint, ex.Message);
                    DisconnectCore();
                    throw;
                }
            }
        }

        private IModbusMaster RequireMaster()
        {
            if (_master == null)
            {
                IsConnected = false;
                throw new InvalidOperationException("Modbus asset " + _endpoint + " is not connected.");
            }

            return _master;
        }

        private static bool IsConnectionLost(Exception ex)
        {
            return ex is System.IO.IOException or SocketException or ObjectDisposedException or InvalidOperationException;
        }

        private Task<byte[]> ReadCore(string addressWithinAsset, byte unitID, string function, ushort count)
        {
            {
                ushort startAddress = ushort.Parse(addressWithinAsset);

                switch (function)
                {
                    case "ReadHoldingRegisters":
                        {
                            ushort[] regs = _master!.ReadHoldingRegisters(unitID, startAddress, count);
                            return Task.FromResult(ModbusValueCodec.RegistersToWireBytes(regs));
                        }

                    case "ReadInputRegisters":
                        {
                            ushort[] regs = _master!.ReadInputRegisters(unitID, startAddress, count);
                            return Task.FromResult(ModbusValueCodec.RegistersToWireBytes(regs));
                        }

                    case "ReadCoilStatus":
                        {
                            // Coil reads return bool[]; pack into Modbus response format bytes (LSB-first).
                            bool[] coils = _master!.ReadCoils(unitID, startAddress, count);
                            return Task.FromResult(ModbusValueCodec.CoilsToWireBytes(coils));
                        }

                    case "ReadInputStatus":
                        {
                            // Discrete input reads return bool[]; pack into Modbus response format bytes (LSB-first).
                            bool[] inputs = _master!.ReadInputs(unitID, startAddress, count);
                            return Task.FromResult(ModbusValueCodec.CoilsToWireBytes(inputs));
                        }

                    default:
                        return Task.FromResult(Array.Empty<byte>());
                }
            }
        }

        private async Task WriteCoils(string addressWithinAsset, byte unitID, bool[] coils)
        {
            await Task.Delay(_writeThrottleMilliseconds).ConfigureAwait(false);

            lock (_lock)
            {
                if (_master == null)
                {
                    IsConnected = false;
                    throw new InvalidOperationException("Modbus asset " + _endpoint + " is not connected.");
                }

                _master.WriteMultipleCoils(unitID, ushort.Parse(addressWithinAsset), coils);
            }
        }

        private async Task Write(string addressWithinAsset, byte unitID, byte[] values, bool singleBitOnly, bool valuesAreWireOrder)
        {
            // Deliberately throttle writes so a small / single-threaded Modbus server
            // is not overwhelmed by back-to-back writes.
            await Task.Delay(_writeThrottleMilliseconds).ConfigureAwait(false);

            lock (_lock)
            {
                if (_master == null)
                {
                    IsConnected = false;
                    throw new InvalidOperationException("Modbus asset " + _endpoint + " is not connected.");
                }

                ushort startAddress = ushort.Parse(addressWithinAsset);

                if (singleBitOnly)
                {
                    bool set = values != null && values.Length > 0 && values[0] != 0;
                    _master!.WriteSingleCoil(unitID, startAddress, set);
                    return;
                }

                if (values == null)
                {
                    values = Array.Empty<byte>();
                }

                if ((values.Length % 2) != 0)
                {
                    throw new ArgumentException("Register write values must be an even number of bytes.");
                }

                ushort[] regs = new ushort[values.Length / 2];
                for (int i = 0; i < regs.Length; i++)
                {
                    int offset = i * 2;
                    regs[i] = valuesAreWireOrder
                        ? (ushort)((values[offset] << 8) | values[offset + 1])
                        : BitConverter.ToUInt16(values, offset);
                }

                if (regs.Length == 1)
                {
                    // Single-register writes use PresetSingleRegister (FC 6) instead of
                    // promoting the write to PresetMultipleRegisters (FC 16).
                    _master!.WriteSingleRegister(unitID, startAddress, regs[0]);
                }
                else
                {
                    _master!.WriteMultipleRegisters(unitID, startAddress, regs);
                }
            }
        }
    }
}
