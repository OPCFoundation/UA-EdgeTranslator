namespace Opc.Ua.Edge.Translator.Tests
{
    using NModbus;
    using NModbus.IO;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The Modbus RTU asset talks NModbus over a serial port. The tests swap the serial port
    /// for a stream that answers RTU frames like a slave, so every function code the asset
    /// issues is exercised on the wire.
    /// </summary>
    public class ModbusRTUAssetTests
    {
        [Fact]
        public async Task Registers_and_bits_of_every_table_are_read()
        {
            RtuSlaveStream slave = new();
            slave.HoldingRegisters[10] = 0x3FC0; // 1.5f, big-endian
            slave.HoldingRegisters[12] = 0xFFFE;
            slave.InputRegisters[3] = 42;
            slave.Coils[7] = true;
            slave.DiscreteInputs[2] = true;
            await using ModbusRTUAsset asset = Attach(slave);

            Assert.Equal(1.5f, await asset.ReadAsync(Register("float", 10, 2, "Float")));
            Assert.Equal((short)-2, await asset.ReadAsync(Register("short", 12, 1, "Short")));
            Assert.Equal((short)42, await asset.ReadAsync(Register("input", 3, 1, "Short", "InputRegister")));
            Assert.Equal(true, await asset.ReadAsync(Bit("coil", 7)));
            Assert.Equal(false, await asset.ReadAsync(Bit("coil", 6)));
            Assert.Equal(true, await asset.ReadAsync(Bit("input", 2, "DiscreteInput")));

            Assert.Equal(new[] { (3, 10, 2), (3, 12, 1), (4, 3, 1), (1, 7, 1), (1, 6, 1), (2, 2, 1) }, slave.Requests.ToArray());
        }

        [Fact]
        public async Task A_read_without_a_quantity_returns_nothing()
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);

            Assert.Null(await asset.ReadAsync(new AssetTag { Name = "x", Entity = "HoldingRegister", Type = "Short", Address = "10", UnitID = 1 }));
            Assert.Empty(slave.Requests);
        }

        [Fact]
        public async Task An_unknown_entity_is_rejected()
        {
            await using ModbusRTUAsset asset = Attach(new RtuSlaveStream());

            await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(Register("x", 0, 1, "Short", "Bogus")));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Register("x", 0, 1, "Short", "Bogus"), (short)1));
        }

        [Fact]
        public async Task A_slave_exception_surfaces_to_the_caller()
        {
            RtuSlaveStream slave = new() { Reject = (function, start, quantity) => true };
            await using ModbusRTUAsset asset = Attach(slave);

            await Assert.ThrowsAsync<SlaveException>(() => asset.ReadAsync(Register("x", 0, 1, "Short")));
        }

        [Fact]
        public async Task Single_and_multiple_registers_are_written_with_their_function_codes()
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);

            await asset.WriteAsync(Register("short", 20, 1, "Short"), (short)-2);
            await asset.WriteAsync(Register("float", 21, 2, "Float"), 1.5f);

            Assert.Equal(new[] { (6, 20, 1), (16, 21, 2) }, slave.Requests.ToArray());
            Assert.Equal(new ushort[] { 0xFFFE, 0x3FC0, 0x0000 }, slave.HoldingRegisters[20..23]);
        }

        [Fact]
        public async Task Coils_are_written_with_force_single_coil()
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);

            await asset.WriteAsync(Bit("coil", 5), true);
            Assert.True(slave.Coils[5]);

            await asset.WriteAsync(Bit("coil", 5), false);
            Assert.False(slave.Coils[5]);

            Assert.Equal(new[] { (5, 5, 1), (5, 5, 1) }, slave.Requests.ToArray());
        }

        [Theory]
        [InlineData("InputRegister")]
        [InlineData("DiscreteInput")]
        public async Task Read_only_tables_cannot_be_written(string entity)
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Register("x", 0, 1, "Short", entity), (short)1));
            Assert.Empty(slave.Requests);
        }

        [Fact]
        public async Task A_batch_read_coalesces_adjacent_tags_into_one_request_per_table()
        {
            RtuSlaveStream slave = new();
            slave.HoldingRegisters[0] = 1;
            slave.HoldingRegisters[1] = 2;
            slave.InputRegisters[5] = 3;
            slave.Coils[1] = true;
            slave.DiscreteInputs[4] = true;
            await using ModbusRTUAsset asset = Attach(slave);

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(
            [
                Register("a", 0, 1, "Short"),
                Register("b", 1, 1, "Short"),
                Register("c", 5, 1, "Short", "InputRegister"),
                Bit("d", 0),
                Bit("e", 1),
                Bit("f", 4, "DiscreteInput"),
            ]);

            Assert.Equal<object>([(short)1, (short)2, (short)3, false, true, true], results.Select(r => r.Value));
            Assert.Equal(new[] { (1, 0, 2), (2, 4, 1), (3, 0, 2), (4, 5, 1) }, slave.Requests.OrderBy(r => r).ToArray());
        }

        [Fact]
        public async Task A_rejected_batch_read_is_retried_tag_by_tag()
        {
            RtuSlaveStream slave = new() { Reject = (function, start, quantity) => quantity > 1 };
            slave.HoldingRegisters[0] = 1;
            slave.HoldingRegisters[1] = 2;
            await using ModbusRTUAsset asset = Attach(slave);

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync([Register("a", 0, 1, "Short"), Register("b", 1, 1, "Short")]);

            Assert.Equal<object>([(short)1, (short)2], results.Select(r => r.Value));
            Assert.Equal(new[] { (3, 0, 2), (3, 0, 1), (3, 1, 1) }, slave.Requests.ToArray());
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_batch_write_merges_adjacent_registers_and_coils()
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(
                [Register("a", 30, 1, "Short"), Register("b", 31, 2, "Float"), Bit("c", 5), Bit("d", 6), Bit("e", 9), Register("f", 40, 1, "Short")],
                [(short)7, 1.5f, true, true, true, (short)8]);

            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(new[] { (5, 9, 1), (6, 40, 1), (15, 5, 2), (16, 30, 3) }, slave.Requests.OrderBy(r => r).ToArray());
            Assert.Equal(new ushort[] { 7, 0x3FC0, 0x0000 }, slave.HoldingRegisters[30..33]);
            Assert.Equal((ushort)8, slave.HoldingRegisters[40]);
            Assert.True(slave.Coils[5] && slave.Coils[6] && slave.Coils[9]);
        }

        [Fact]
        public async Task A_rejected_batch_write_is_retried_tag_by_tag()
        {
            RtuSlaveStream slave = new() { Reject = (function, start, quantity) => function == 16 };
            await using ModbusRTUAsset asset = Attach(slave);

            IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync([Register("a", 60, 1, "Short"), Register("b", 61, 1, "Short")], [(short)1, (short)2]);

            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(new[] { (16, 60, 2), (6, 60, 1), (6, 61, 1) }, slave.Requests.ToArray());
            Assert.Equal(new ushort[] { 1, 2 }, slave.HoldingRegisters[60..62]);
        }

        [Fact]
        public async Task After_a_disconnect_batches_fail_as_a_whole()
        {
            ModbusRTUAsset asset = Attach(new RtuSlaveStream());
            Assert.True(asset.IsConnected);
            Assert.Equal(string.Empty, asset.GetRemoteEndpoint());

            await asset.DisconnectAsync();

            Assert.False(asset.IsConnected);
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadManyAsync([Register("a", 0, 1, "Short"), Register("b", 1, 1, "Short")]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteManyAsync([Register("a", 0, 1, "Short"), Register("b", 1, 1, "Short")], [(short)1, (short)2]));
            await asset.DisposeAsync();
        }

        [Fact]
        public async Task A_nullary_coil_action_pulses_the_coil_on()
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);
            asset.SetActionTags(new Dictionary<string, AssetTag> { ["Start"] = Bit("Start", 3) });

            AssetActionResult result = await asset.ExecuteActionAsync(Method("Start"), []);

            Assert.True(result.IsSuccess);
            Assert.Equal("ok", result.Status);
            Assert.True(slave.Coils[3]);
        }

        [Fact]
        public async Task A_register_action_writes_its_input_value()
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);
            asset.SetActionTags(new Dictionary<string, AssetTag> { ["SetSpeed"] = Register("SetSpeed", 8, 1, "Short") });

            AssetActionResult result = await asset.ExecuteActionAsync(Method("SetSpeed"), [(short)300]);

            Assert.True(result.IsSuccess);
            Assert.Equal((ushort)300, slave.HoldingRegisters[8]);
        }

        [Fact]
        public async Task A_register_action_without_input_reports_the_error()
        {
            RtuSlaveStream slave = new();
            await using ModbusRTUAsset asset = Attach(slave);
            asset.SetActionTags(new Dictionary<string, AssetTag> { ["SetSpeed"] = Register("SetSpeed", 8, 1, "Short") });

            AssetActionResult result = await asset.ExecuteActionAsync(Method("SetSpeed"), null);

            Assert.False(result.IsSuccess);
            Assert.Contains("requires an input value", result.Status);
            Assert.Empty(slave.Requests);
        }

        [Fact]
        public async Task Actions_without_a_matching_form_or_address_report_why()
        {
            await using ModbusRTUAsset asset = Attach(new RtuSlaveStream());

            Assert.Contains("No Modbus form", (await asset.ExecuteActionAsync(Method("Start"), [])).Status);

            asset.SetActionTags(new Dictionary<string, AssetTag> { ["Start"] = new AssetTag { Name = "Start", Entity = "Coil", Address = string.Empty } });

            Assert.Contains("No Modbus form", (await asset.ExecuteActionAsync(Method("Stop"), [])).Status);
            Assert.Contains("No Modbus form", (await asset.ExecuteActionAsync(null, [])).Status);
            Assert.Contains("has no target address", (await asset.ExecuteActionAsync(Method("Start"), [])).Status);
        }

        [Theory]
        [InlineData("N", "1")]
        [InlineData("E", "1.5")]
        [InlineData("O", "2")]
        [InlineData("M", "1")]
        [InlineData("S", "1")]
        [InlineData("X", "3")]
        public async Task Connecting_to_a_missing_serial_port_fails_and_stays_disconnected(string parity, string stopBits)
        {
            await using ModbusRTUAsset asset = new();

            await Assert.ThrowsAnyAsync<Exception>(() => asset.ConnectAsync($"modbus+rtu://ttyEdgeTranslatorMissing{Guid.NewGuid():N}/9600/8/{parity}/{stopBits}/1", 0));

            Assert.False(asset.IsConnected);
        }

        [Fact]
        public void The_driver_advertises_the_modbus_rtu_binding()
        {
            ModbusRTUProtocolDriver driver = new();

            Assert.Equal("modbus+rtu", driver.Scheme);
            Assert.Throws<NotImplementedException>(() => driver.BrowseAndGenerateTDAsync("x", "modbus+rtu://ttyUSB0/9600/8/E/1/1").GetAwaiter().GetResult());
        }

        [Theory]
        [InlineData("modbus+rtu://ttyUSB0/9600/8/E/1/1", 1)]
        [InlineData("modbus+rtu://COM3/19200/7/N/2/247", 247)]
        [InlineData("modbus+rtu://ttyUSB1/9600/8/E/1/1/", 1)]
        [InlineData("modbus+rtu://COM3/19200/8/E/1/17/", 17)]
        public void The_unit_id_is_the_last_path_segment(string baseAddress, int unitId)
        {
            Assert.Equal((byte)unitId, ParseUnitId(baseAddress));
        }

        [Theory]
        [InlineData("modbus://ttyUSB0/9600/8/E/1/1")]
        [InlineData("modbus+rtu://ttyUSB0/9600/8/E/1")]
        [InlineData("modbus+rtu://ttyUSB0/9600/8/E/1/1/2")]
        [InlineData("modbus+rtu://ttyUSB0/9600/8/E/1/1//")]
        [InlineData("modbus+rtu://ttyUSB0/9600/8/E/1/")]
        public async Task Other_addresses_are_rejected(string baseAddress)
        {
            Assert.IsType<Exception>(Assert.Throws<TargetInvocationException>(() => ParseUnitId(baseAddress)).InnerException);
            await Assert.ThrowsAsync<Exception>(() => new ModbusRTUProtocolDriver().CreateAndConnectAssetAsync(new ThingDescription { Base = baseAddress }));
        }

        [Fact]
        public void Actions_with_forms_become_write_tags_for_the_unit()
        {
            ThingDescription td = new()
            {
                Name = "pump",
                Actions = new Dictionary<string, TDAction>
                {
                    ["Start"] = new TDAction { Forms = [Form("5", "Coil", "boolean")] },
                    ["NoForms"] = new TDAction(),
                    ["EmptyForms"] = new TDAction { Forms = [] },
                    ["NullForm"] = new TDAction { Forms = [null] },
                },
            };
            MethodInfo build = typeof(ModbusRTUProtocolDriver).GetMethod("BuildActionTags", BindingFlags.Instance | BindingFlags.NonPublic);

            Dictionary<string, AssetTag> tags = (Dictionary<string, AssetTag>)build.Invoke(new ModbusRTUProtocolDriver(), [td, (byte)9]);

            AssetTag start = Assert.Single(tags.Values);
            Assert.Equal("Start", start.Name);
            Assert.Equal(9, start.UnitID);
            Assert.Equal("Coil", start.Entity);
            Assert.Equal("5", start.Address);
            Assert.Empty((Dictionary<string, AssetTag>)build.Invoke(new ModbusRTUProtocolDriver(), [new ThingDescription(), (byte)1]));
        }

        [Fact]
        public void Tags_default_to_an_unscaled_multiplier()
        {
            ModbusRTUProtocolDriver driver = new();

            AssetTag plain = driver.CreateTag(new ThingDescription(), Form("10?quantity=2", "HoldingRegister", "float"), "pump", 3, "Speed", "nsu=urn:x;i=1", "Value");
            AssetTag scaled = driver.CreateTag(new ThingDescription(), Form("12?quantity=1", "HoldingRegister", "short", ",\"modv:multiplier\":0.1"), "pump", 3, "Temp", null, null);

            Assert.Equal(1.0f, plain.Multiplier);
            Assert.Equal("HoldingRegister", plain.Entity);
            Assert.Equal("Float", plain.Type);
            Assert.Equal(1000, plain.PollingInterval);
            Assert.Equal(3, plain.UnitID);
            Assert.Equal("nsu=urn:x;i=1", plain.MappedUAExpandedNodeID);
            Assert.Equal(0.1f, scaled.Multiplier);
        }

        private static string Form(string href, string entity, string type, string extra = "") =>
            $"{{\"href\":\"{href}\",\"op\":[\"readproperty\"],\"modv:entity\":\"{entity}\",\"modv:type\":\"xsd:{type}\",\"modv:pollingTime\":1000{extra}}}";

        private static byte ParseUnitId(string baseAddress) =>
            (byte)typeof(ModbusRTUProtocolDriver).GetMethod("ParseUnitId", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, [baseAddress]);

        private static ModbusRTUAsset Attach(RtuSlaveStream slave)
        {
            ModbusFactory factory = new();
            IModbusSerialMaster master = factory.CreateMaster(factory.CreateRtuTransport(slave));
            master.Transport.Retries = 0;

            ModbusRTUAsset asset = new();
            typeof(ModbusRTUAsset).GetField("_master", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(asset, master);
            typeof(ModbusRTUAsset).GetProperty(nameof(ModbusRTUAsset.IsConnected)).SetValue(asset, true);
            return asset;
        }

        private static AssetTag Register(string name, int start, int quantity, string type, string entity = "HoldingRegister") => new()
        {
            Name = name,
            UnitID = 1,
            Entity = entity,
            Type = type,
            IsBigEndian = true,
            Multiplier = 0, // keep the natural type instead of a scaled float
            Address = $"{start}?quantity={quantity}"
        };

        private static AssetTag Bit(string name, int start, string entity = "Coil") => new()
        {
            Name = name,
            UnitID = 1,
            Entity = entity,
            Type = "Boolean",
            Address = $"{start}?quantity=1"
        };

        private static MethodState Method(string name) => new(null) { BrowseName = new QualifiedName(name) };

        /// <summary>
        /// A serial stream that answers Modbus RTU request frames like a slave with four
        /// in-memory tables. Requests are recorded as (function, start, quantity).
        /// </summary>
        private sealed class RtuSlaveStream : IStreamResource
        {
            private readonly Queue<byte> _response = new();

            public ushort[] HoldingRegisters { get; } = new ushort[256];

            public ushort[] InputRegisters { get; } = new ushort[256];

            public bool[] Coils { get; } = new bool[256];

            public bool[] DiscreteInputs { get; } = new bool[256];

            public ConcurrentQueue<(int Function, int Start, int Quantity)> Requests { get; } = new();

            public Func<int, int, int, bool> Reject { get; set; } = (function, start, quantity) => false;

            public int InfiniteTimeout => -1;

            public int ReadTimeout { get; set; }

            public int WriteTimeout { get; set; }

            public void DiscardInBuffer() => _response.Clear();

            public int Read(byte[] buffer, int offset, int count)
            {
                if (_response.Count == 0)
                {
                    throw new TimeoutException("The simulated slave has nothing to send.");
                }

                int read = 0;
                while ((read < count) && (_response.Count > 0))
                {
                    buffer[offset + read++] = _response.Dequeue();
                }

                return read;
            }

            public void Write(byte[] buffer, int offset, int count)
            {
                byte[] frame = buffer.AsSpan(offset, count).ToArray();
                byte unit = frame[0];
                byte function = frame[1];
                int start = (frame[2] << 8) | frame[3];
                int quantity = function is 5 or 6 ? 1 : (frame[4] << 8) | frame[5];
                Requests.Enqueue((function, start, quantity));

                List<byte> pdu = [unit];
                if (Reject(function, start, quantity))
                {
                    pdu.AddRange([(byte)(function | 0x80), 2]);
                }
                else
                {
                    switch (function)
                    {
                        case 1:
                        case 2:
                            bool[] bits = function == 1 ? Coils : DiscreteInputs;
                            byte[] packed = new byte[(quantity + 7) / 8];
                            for (int i = 0; i < quantity; i++)
                            {
                                if (bits[start + i])
                                {
                                    packed[i / 8] |= (byte)(1 << (i % 8));
                                }
                            }

                            pdu.AddRange([function, (byte)packed.Length]);
                            pdu.AddRange(packed);
                            break;

                        case 3:
                        case 4:
                            ushort[] registers = function == 3 ? HoldingRegisters : InputRegisters;
                            pdu.AddRange([function, (byte)(quantity * 2)]);
                            for (int i = 0; i < quantity; i++)
                            {
                                pdu.AddRange([(byte)(registers[start + i] >> 8), (byte)registers[start + i]]);
                            }

                            break;

                        case 5:
                            Coils[start] = frame[4] == 0xFF;
                            pdu.AddRange(frame[1..6]);
                            break;

                        case 6:
                            HoldingRegisters[start] = (ushort)((frame[4] << 8) | frame[5]);
                            pdu.AddRange(frame[1..6]);
                            break;

                        case 15:
                            for (int i = 0; i < quantity; i++)
                            {
                                Coils[start + i] = (frame[7 + (i / 8)] & (1 << (i % 8))) != 0;
                            }

                            pdu.AddRange(frame[1..6]);
                            break;

                        case 16:
                            for (int i = 0; i < quantity; i++)
                            {
                                HoldingRegisters[start + i] = (ushort)((frame[7 + (2 * i)] << 8) | frame[8 + (2 * i)]);
                            }

                            pdu.AddRange(frame[1..6]);
                            break;

                        default:
                            pdu.AddRange([(byte)(function | 0x80), 1]);
                            break;
                    }
                }

                ushort crc = Crc16(pdu);
                pdu.AddRange([(byte)crc, (byte)(crc >> 8)]);
                foreach (byte b in pdu)
                {
                    _response.Enqueue(b);
                }
            }

            public void Dispose()
            {
            }

            private static ushort Crc16(IEnumerable<byte> data)
            {
                ushort crc = 0xFFFF;
                foreach (byte b in data)
                {
                    crc ^= b;
                    for (int i = 0; i < 8; i++)
                    {
                        crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
                    }
                }

                return crc;
            }
        }
    }
}
