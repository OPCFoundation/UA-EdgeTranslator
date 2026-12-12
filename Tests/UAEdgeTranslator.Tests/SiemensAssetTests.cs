namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The Siemens asset against an in-process S7 CPU: single reads and writes of every
    /// data type and memory area, error paths, connection handling and the batch edge cases.
    /// </summary>
    public class SiemensAssetTests
    {
        private static readonly SiemensProtocolDriver Driver = new();

        private static AssetTag Tag(string address, Action<S7Form> configure = null)
        {
            Assert.Null(S7Address.TryParse(address, out S7Address parsed));
            S7Form form = new() { Href = S7Address.ToHref(address), Op = [Op.Readproperty, Op.Writeproperty], Type = parsed.Type };
            configure?.Invoke(form);
            ThingDescription td = new() { Name = "plc", Base = "s7://127.0.0.1/0,1/" };
            return Driver.CreateTag(td, JsonConvert.SerializeObject(form), "plc", 1, address, null, null);
        }

        internal static SiemensAsset Connect(S7FakeCpu cpu, S7ConnectionTerms terms = null)
        {
            // Sharp7 pings the CPU with BeginConnect and gives up after its connect timeout;
            // a busy test run may starve that completion, so retry while the pool grows.
            SiemensAsset asset = new();
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            do
            {
                asset.Connect(new S7Endpoint("127.0.0.1", cpu.Port, 0, 1), terms ?? new S7ConnectionTerms());
            }
            while (!asset.IsConnected && DateTime.UtcNow < deadline);

            Assert.True(asset.IsConnected);
            return asset;
        }

        public static TheoryData<string, object, object> DataTypes => new()
        {
            { "%DB1.DBX0.5:BOOL", true, true },
            { "%DB1.DBB2:BYTE", (byte)200, (byte)200 },
            { "%DB1.DBB3:SINT", -5, (sbyte)-5 },
            { "%DB1.DBB4:USINT", 7, (byte)7 },
            { "%DB1.DBB5:CHAR", "Z", "Z" },
            { "%DB1.DBW6:WORD", 0xBEEF, (ushort)0xBEEF },
            { "%DB1.DBW8:UINT", 65000, (ushort)65000 },
            { "%DB1.DBW10:INT", -1234, (short)-1234 },
            { "%DB1.DBW12:WCHAR", "\u0416", "\u0416" },
            { "%DB1.DBD14:DWORD", 0xDEADBEEFu, 0xDEADBEEFu },
            { "%DB1.DBD18:UDINT", 4000000000u, 4000000000u },
            { "%DB1.DBD22:DINT", -123456, -123456 },
            { "%DB1.DBD26:REAL", 2.5f, 2.5f },
            { "%DB1:30:LWORD", 0x0102030405060708UL, 0x0102030405060708UL },
            { "%DB1:38:ULINT", ulong.MaxValue - 1, ulong.MaxValue - 1 },
            { "%DB1:46:LINT", -9_000_000_000L, -9_000_000_000L },
            { "%DB1:54:LREAL", 3.25, 3.25 },
            { "%DB1.DBB62:STRING(10)", "hello", "hello" },
            { "%DB1.DBW74:WSTRING(4)", "h\u00e9!", "h\u00e9!" },
            { "%DB1.DBW86:DATE", "2024-03-15", "2024-03-15" },
            { "%DB1.DBD88:TIME", "PT1.5S", "PT1.5S" },
            { "%DB1:92:LTIME", "PT2M", "PT2M" },
            { "%DB1.DBW100:S5TIME", "PT20S", "PT20S" },
            { "%DB1.DBD102:TOD", "12:34:56.789", "12:34:56.789" },
            { "%DB1:106:LTOD", "01:02:03.5", "01:02:03.5000000" },
            { "%DB1.DBB114:DT", "2024-03-15T10:20:30.450", "2024-03-15T10:20:30.4500000" },
            { "%DB1:122:LDT", "2024-03-15T10:20:30Z", "2024-03-15T10:20:30.0000000Z" },
            { "%DB1.DBB130:DTL", "2024-03-15T10:20:30.123", "2024-03-15T10:20:30.1230000" }
        };

        [Fact]
        public async Task Every_data_type_round_trips_through_single_reads_and_writes()
        {
            using S7FakeCpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            try
            {
                foreach (object[] row in DataTypes)
                {
                    AssetTag tag = Tag((string)row[0]);
                    await asset.WriteAsync(tag, row[1]);
                    object read = await asset.ReadAsync(tag);
                    Assert.True(Equals(row[2], read), $"{row[0]}: expected {row[2]} ({row[2].GetType().Name}), read {read} ({read?.GetType().Name})");
                }

                byte[] db = cpu.Memory(S7FakeCpu.AreaDb, 1);
                Assert.Equal(0x20, db[0]);
                Assert.Equal(new byte[] { 0xBE, 0xEF }, db[6..8]);
                Assert.Equal(new byte[] { 10, 5, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' }, db[62..69]);
                Assert.Equal(new byte[] { 0x00, 0x04, 0x00, 0x03, 0x00, (byte)'h', 0x00, 0xE9, 0x00, (byte)'!' }, db[74..84]);
                Assert.Equal(new byte[] { 0x24, 0x03, 0x15, 0x10, 0x20, 0x30, 0x45, 0x06 }, db[114..122]);
                Assert.Equal(new byte[] { 0x07, 0xE8, 3, 15, 6, 10, 20, 30 }, db[130..138]);
                Assert.Equal(123_000_000u, BinaryPrimitives.ReadUInt32BigEndian(db.AsSpan(138)));
                Assert.All(cpu.Requests, r => Assert.Equal(1, r.Items));
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task Every_memory_area_is_addressed_with_its_s7comm_area_code()
        {
            using S7FakeCpu cpu = new();
            cpu.Memory(S7FakeCpu.AreaInputs)[4] = 0x11;
            BinaryPrimitives.WriteInt16BigEndian(cpu.Memory(S7FakeCpu.AreaOutputs).AsSpan(2), -2);
            BinaryPrimitives.WriteInt32BigEndian(cpu.Memory(S7FakeCpu.AreaMerker).AsSpan(8), 100000);
            cpu.Memory(S7FakeCpu.AreaMerker)[12] = 0b0000_1000;
            BinaryPrimitives.WriteInt16BigEndian(cpu.Memory(S7FakeCpu.AreaPeripheral).AsSpan(10), 321);
            BinaryPrimitives.WriteInt32BigEndian(cpu.Memory(S7FakeCpu.AreaLocalData).AsSpan(4), -7);
            BinaryPrimitives.WriteUInt16BigEndian(cpu.Memory(S7FakeCpu.AreaCounter).AsSpan(10), 0x0042);
            BinaryPrimitives.WriteUInt16BigEndian(cpu.Memory(S7FakeCpu.AreaTimer).AsSpan(4), 0x2012);

            SiemensAsset asset = Connect(cpu);
            try
            {
                Assert.Equal((byte)0x11, await asset.ReadAsync(Tag("%I4:BYTE")));
                Assert.Equal((short)-2, await asset.ReadAsync(Tag("%QW2:INT")));
                Assert.Equal(100000, await asset.ReadAsync(Tag("%MD8:DINT")));
                Assert.Equal(true, await asset.ReadAsync(Tag("%M12.3:BOOL")));
                Assert.Equal(false, await asset.ReadAsync(Tag("%M12.2:BOOL")));
                Assert.Equal((short)321, await asset.ReadAsync(Tag("%D10:INT")));
                Assert.Equal(-7, await asset.ReadAsync(Tag("%LD4:DINT")));
                Assert.Equal((ushort)0x42, await asset.ReadAsync(Tag("%C5:WORD")));

                // Time base 2 (1 s) and BCD 012: twelve seconds.
                Assert.Equal("PT12S", await asset.ReadAsync(Tag("%T2:S5TIME")));

                await asset.WriteAsync(Tag("%Q1.0:BOOL"), "true");
                await asset.WriteAsync(Tag("%Q1.1:BOOL"), 1);
                await asset.WriteAsync(Tag("%C6:WORD"), 0x99);
                Assert.Equal(0b0000_0011, cpu.Memory(S7FakeCpu.AreaOutputs)[1]);
                Assert.Equal(0x99, BinaryPrimitives.ReadUInt16BigEndian(cpu.Memory(S7FakeCpu.AreaCounter).AsSpan(12)));
            }
            finally
            {
                await asset.DisposeAsync();
            }

            Assert.False(asset.IsConnected);
            Assert.Null(asset.S7);
        }

        [Fact]
        public void Area_codes_follow_s7comm()
        {
            static int Code(S7MemoryArea area) => SiemensAsset.AreaCode(new S7Address { Area = area, Type = S7DataType.BYTE });

            Assert.Equal(S7FakeCpu.AreaInputs, Code(S7MemoryArea.I));
            Assert.Equal(S7FakeCpu.AreaOutputs, Code(S7MemoryArea.Q));
            Assert.Equal(S7FakeCpu.AreaMerker, Code(S7MemoryArea.M));
            Assert.Equal(S7FakeCpu.AreaDb, Code(S7MemoryArea.DB));
            Assert.Equal(S7FakeCpu.AreaCounter, Code(S7MemoryArea.C));
            Assert.Equal(S7FakeCpu.AreaTimer, Code(S7MemoryArea.T));
            Assert.Equal(S7FakeCpu.AreaPeripheral, Code(S7MemoryArea.D));
            Assert.Equal(S7FakeCpu.AreaLocalData, Code(S7MemoryArea.LD));
            Assert.Throws<NotSupportedException>(() => Code((S7MemoryArea)99));
        }

        [Fact]
        public async Task Rejected_items_and_invalid_forms_read_null_and_write_nothing()
        {
            using S7FakeCpu cpu = new();
            cpu.RejectItem = (area, db, _) => area == S7FakeCpu.AreaDb && db == 9;
            SiemensAsset asset = Connect(cpu, new S7ConnectionTerms { Controller = S7Controller.S7_1500 });
            try
            {
                Assert.Null(await asset.ReadAsync(Tag("%DB9.DBW0:INT")));
                await asset.WriteAsync(Tag("%DB9.DBW0:INT"), 5);
                Assert.Equal(new[] { (S7FakeCpu.ReadVar, 1), (S7FakeCpu.WriteVar, 1) }, cpu.Requests);
                Assert.True(asset.IsConnected);

                cpu.ClearRequests();
                Assert.Null(await asset.ReadAsync(new AssetTag { Name = "empty" }));
                Assert.Null(await asset.ReadAsync(new AssetTag { Name = "broken", Address = "not a form" }));
                await asset.WriteAsync(new AssetTag { Name = "broken", Address = "not a form" }, 1);
                await asset.WriteAsync(Tag("%DB1.DBW0:INT"), null);

                // The S7-1500 family has no counters, so the form is rejected before any request.
                Assert.Null(await asset.ReadAsync(Tag("%C0:WORD")));
                await asset.WriteAsync(Tag("%C0:WORD"), 1);
                Assert.Empty(cpu.Requests);
                Assert.Equal(S7Controller.S7_1500, asset.Terms.Controller);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task Value_conversion_and_timeouts_apply_to_single_transfers()
        {
            using S7FakeCpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag tag = Tag("%DB2.DBW4:INT", form =>
                {
                    form.Scale = 0.1;
                    form.Offset = -10;
                    form.Timeout = 750;
                });

                await asset.WriteAsync(tag, 2.3);
                Assert.Equal(123, BinaryPrimitives.ReadInt16BigEndian(cpu.Memory(S7FakeCpu.AreaDb, 2).AsSpan(4)));
                Assert.Equal(750, asset.S7.RecvTimeout);
                Assert.Equal(750, asset.S7.SendTimeout);
                Assert.Equal(2.3, Convert.ToDouble(await asset.ReadAsync(tag)), 6);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_reconnect_keeps_the_endpoint_and_a_disconnect_clears_the_client()
        {
            Assert.Equal(string.Empty, new SiemensAsset().GetRemoteEndpoint());

            using S7FakeCpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            Assert.Equal("127.0.0.1:" + cpu.Port, asset.GetRemoteEndpoint());

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);
            Assert.Null(asset.S7);
            await asset.DisconnectAsync();

            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            do
            {
                await asset.ConnectAsync("127.0.0.1", cpu.Port);
            }
            while (!asset.IsConnected && DateTime.UtcNow < deadline);

            try
            {
                Assert.True(asset.IsConnected);
                Assert.Equal("127.0.0.1:" + cpu.Port, asset.GetRemoteEndpoint());
                Assert.Equal((ushort)0x0101, cpu.RemoteTsap);
            }
            finally
            {
                await asset.DisposeAsync();
            }
        }

        [Fact]
        public async Task A_refused_connection_leaves_the_asset_disconnected()
        {
            using S7FakeCpu cpu = new() { RefuseConnection = true };
            SiemensAsset asset = new();
            asset.Connect(new S7Endpoint("127.0.0.1", cpu.Port, 0, 1), null);

            Assert.False(asset.IsConnected);
            Assert.NotNull(asset.Terms);
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadManyAsync([Tag("%DB1.DBW0:INT")]));
            Assert.Throws<ArgumentNullException>(() => asset.Connect(null, new S7ConnectionTerms()));
            await asset.DisconnectAsync();
        }

        [Fact]
        public async Task Actions_are_not_supported_and_return_an_empty_result()
        {
            SiemensAsset asset = new();
            AssetActionResult result = await asset.ExecuteActionAsync(null, new List<object>());
            Assert.Null(result.Status);
            Assert.Null(result.Outputs);
            Assert.False(result.IsSuccess);
        }

        [Fact]
        public async Task A_write_refused_as_a_multi_variable_request_is_retried_item_by_item()
        {
            using S7FakeCpu cpu = new() { RejectMultiVariable = true };
            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags = [Tag("%DB1.DBW0:INT"), Tag("%DB1.DBW2:INT")];

                cpu.ClearRequests();
                IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync(tags, [(short)3, (short)4]);

                Assert.All(written, r => Assert.True(r.IsSuccess, r.Error?.Message));
                Assert.Equal(3, BinaryPrimitives.ReadInt16BigEndian(cpu.Memory(S7FakeCpu.AreaDb, 1).AsSpan(0)));
                Assert.Equal(4, BinaryPrimitives.ReadInt16BigEndian(cpu.Memory(S7FakeCpu.AreaDb, 1).AsSpan(2)));

                IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync(tags);
                Assert.Equal(new[] { 3, 4 }, read.Select(r => Convert.ToInt32(r.Value)));
                Assert.Equal(
                    new[] { (S7FakeCpu.WriteVar, 2), (S7FakeCpu.WriteVar, 1), (S7FakeCpu.WriteVar, 1), (S7FakeCpu.ReadVar, 1), (S7FakeCpu.ReadVar, 1) },
                    cpu.Requests);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task Items_larger_than_the_pdu_travel_alone()
        {
            using S7FakeCpu cpu = new() { PduSize = 240 };
            SiemensAsset asset = Connect(cpu);
            try
            {
                string text = new('x', 254);
                AssetTag[] tags = [Tag("%DB4.DBB0:STRING"), Tag("%DB4.DBW300:INT")];

                cpu.ClearRequests();
                IReadOnlyList<AssetTagResult> written = await asset.WriteManyAsync(tags, [text, (short)-9]);
                Assert.All(written, r => Assert.True(r.IsSuccess, r.Error?.Message));

                IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync(tags);
                Assert.Equal(text, read[0].Value);
                Assert.Equal((short)-9, read[1].Value);

                // A 256-byte STRING exceeds a 240-byte PDU: Sharp7 splits it, and the INT travels alone.
                Assert.All(cpu.Requests, r => Assert.Equal(1, r.Items));
                Assert.Equal(6, cpu.Requests.Count);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_rejected_single_item_fails_only_its_tag()
        {
            using S7FakeCpu cpu = new();
            cpu.RejectItem = (area, db, _) => area == S7FakeCpu.AreaDb && db == 9;
            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags = [Tag("%DB9.DBW0:INT")];

                AssetTagResult read = Assert.Single(await asset.ReadManyAsync(tags));
                Assert.IsType<IOException>(read.Error);

                AssetTagResult written = Assert.Single(await asset.WriteManyAsync(tags, [(short)1]));
                Assert.IsType<IOException>(written.Error);
                Assert.True(asset.IsConnected);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task Missing_or_mismatched_values_are_rejected_and_the_longest_timeout_applies()
        {
            using S7FakeCpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            try
            {
                AssetTag[] tags =
                [
                    Tag("%DB1.DBW0:INT", form => form.Timeout = 300),
                    Tag("%DB1.DBW2:INT", form => form.Timeout = 900),
                    Tag("%DB1.DBW4:INT")
                ];

                await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteManyAsync(tags, [(short)1]));
                await Assert.ThrowsAsync<ArgumentNullException>(() => asset.WriteManyAsync(null, []));
                await Assert.ThrowsAsync<ArgumentNullException>(() => asset.WriteManyAsync(tags, null));
                await Assert.ThrowsAsync<ArgumentNullException>(() => asset.ReadManyAsync(null));

                IReadOnlyList<AssetTagResult> results = await asset.WriteManyAsync(tags, [(short)1, null, (short)3]);
                Assert.True(results[0].IsSuccess);
                Assert.IsType<ArgumentNullException>(results[1].Error);
                Assert.True(results[2].IsSuccess);
                Assert.Equal(300, asset.S7.RecvTimeout);

                IReadOnlyList<AssetTagResult> read = await asset.ReadManyAsync(tags);
                Assert.Equal(new[] { 1, 0, 3 }, read.Select(r => Convert.ToInt32(r.Value)));
                Assert.Equal(900, asset.S7.RecvTimeout);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_lost_connection_fails_a_single_item_read()
        {
            using S7FakeCpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            try
            {
                cpu.DropConnections();
                await Assert.ThrowsAsync<IOException>(() => asset.ReadManyAsync([Tag("%DB1.DBW0:INT", form => form.Timeout = 300)]));
                Assert.False(asset.IsConnected);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_lost_connection_fails_a_single_item_write()
        {
            using S7FakeCpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            try
            {
                cpu.DropConnections();
                await Assert.ThrowsAsync<IOException>(() => asset.WriteManyAsync([Tag("%DB1.DBW0:INT", form => form.Timeout = 300)], [(short)1]));
                Assert.False(asset.IsConnected);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_lost_connection_fails_a_multi_variable_write()
        {
            using S7FakeCpu cpu = new();
            SiemensAsset asset = Connect(cpu);
            try
            {
                cpu.DropConnections();
                AssetTag[] tags = [Tag("%DB1.DBW0:INT", form => form.Timeout = 300), Tag("%DB1.DBW2:INT")];
                await Assert.ThrowsAsync<IOException>(() => asset.WriteManyAsync(tags, [(short)1, (short)2]));
                Assert.False(asset.IsConnected);
            }
            finally
            {
                await asset.DisconnectAsync();
            }
        }
    }
}
