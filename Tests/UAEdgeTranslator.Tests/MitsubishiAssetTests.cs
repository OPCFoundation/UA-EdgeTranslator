namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;
    using static MCProtocol.Mitsubishi;

    /// <summary>
    /// Mitsubishi MC protocol device addressing (issue #174).
    /// </summary>
    public class MitsubishiAssetTests
    {
        [Theory]
        [InlineData("D100?4", PlcDeviceType.D, 100, 4)]
        [InlineData("d100", PlcDeviceType.D, 100, null)]
        [InlineData("/D100?2", PlcDeviceType.D, 100, 2)]
        [InlineData("M0", PlcDeviceType.M, 0, null)]
        [InlineData("SM400", PlcDeviceType.SM, 400, null)]
        [InlineData("ZR100?4", PlcDeviceType.ZR, 100, 4)]
        [InlineData("R10", PlcDeviceType.R, 10, null)]
        [InlineData("SD100", PlcDeviceType.SD, 100, null)]
        [InlineData("TN5", PlcDeviceType.TN, 5, null)]
        [InlineData("CN5", PlcDeviceType.CN, 5, null)]
        [InlineData("X1F", PlcDeviceType.X, 0x1F, null)]
        [InlineData("XA0", PlcDeviceType.X, 0xA0, null)]
        [InlineData("Y10", PlcDeviceType.Y, 0x10, null)]
        [InlineData("B0F", PlcDeviceType.B, 0x0F, null)]
        [InlineData("BA", PlcDeviceType.B, 0x0A, null)]
        [InlineData("W1A0?4", PlcDeviceType.W, 0x1A0, 4)]
        [InlineData("SB10", PlcDeviceType.SB, 0x10, null)]
        [InlineData("SW1F", PlcDeviceType.SW, 0x1F, null)]
        [InlineData("DX10", PlcDeviceType.DX, 0x10, null)]
        [InlineData("DY1F", PlcDeviceType.DY, 0x1F, null)]
        [InlineData("S10", PlcDeviceType.S, 10, null)]
        [InlineData("D16777215", PlcDeviceType.D, 0xFFFFFF, null)]
        public void Href_selects_the_device_and_number(string href, PlcDeviceType device, int number, int? byteCount)
        {
            McAddress address = McAddress.Parse(href);

            Assert.Equal(device, address.Device);
            Assert.Equal(number, address.Number);
            Assert.Equal(byteCount, address.ByteCount);
        }

        [Theory]
        [InlineData("100?4")]
        [InlineData("100")]
        [InlineData("Q100")]
        [InlineData("D1F")]
        [InlineData("D")]
        [InlineData("SB")]
        [InlineData("D-1")]
        [InlineData("D 100")]
        [InlineData("D100:REAL")]
        [InlineData("D100?0")]
        [InlineData("D100?-2")]
        [InlineData("D100?abc")]
        [InlineData("D100?1921")]
        [InlineData("D16777216")]
        [InlineData("X1000000")]
        [InlineData("XFFFFFFFF")]
        [InlineData("TT1")]
        [InlineData("A1")]
        [InlineData("Max1")]
        [InlineData("168100")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void Unknown_devices_and_malformed_hrefs_are_rejected(string href)
        {
            Assert.False(McAddress.TryParse(href, out _));
            Assert.Throws<ArgumentException>(() => McAddress.Parse(href));
        }

        [Fact]
        public void Address_round_trips_in_the_device_radix()
        {
            Assert.Equal("D100?4", McAddress.Parse("d100?4").ToString());
            Assert.Equal("X1F", McAddress.Parse("x1f").ToString());
            Assert.Equal("W1A0", McAddress.Parse("W1a0").ToString());
        }

        [Theory]
        [InlineData("M0", true)]
        [InlineData("X1", true)]
        [InlineData("SB1", true)]
        [InlineData("D0", false)]
        [InlineData("W0", false)]
        [InlineData("ZR0", false)]
        public void Bit_devices_are_recognized(string href, bool isBitDevice)
        {
            Assert.Equal(isBitDevice, McAddress.Parse(href).IsBitDevice);
        }

        [Fact]
        public async Task Float_is_read_from_two_data_registers()
        {
            FakePlc plc = new();
            plc.SetWords(PlcDeviceType.D, 100, BitConverter.GetBytes(21.5f));
            await using MitsubishiAsset asset = new(plc);

            object value = await asset.ReadAsync(Tag("D100?4", "Float"));

            Assert.Equal(21.5f, value);
            Assert.Equal((PlcDeviceType.D, 100, 2), plc.WordReads.Single());
        }

        [Fact]
        public async Task Float_is_written_to_two_data_registers()
        {
            FakePlc plc = new();
            await using MitsubishiAsset asset = new(plc);

            await asset.WriteAsync(Tag("D100?4", "Float"), 21.5f);

            Assert.Equal((PlcDeviceType.D, 100, 2), plc.WordWrites.Single());
            Assert.Equal(21.5f, BitConverter.ToSingle(plc.GetWords(PlcDeviceType.D, 100, 2)));
        }

        [Fact]
        public async Task Hexadecimal_link_register_number_is_sent_to_the_plc()
        {
            FakePlc plc = new();
            plc.SetWords(PlcDeviceType.W, 0x1A0, BitConverter.GetBytes(-123456));
            await using MitsubishiAsset asset = new(plc);

            Assert.Equal(-123456, await asset.ReadAsync(Tag("W1A0?4", "Integer")));
            Assert.Equal((PlcDeviceType.W, 0x1A0, 2), plc.WordReads.Single());
        }

        [Fact]
        public async Task Single_word_integer_is_a_16_bit_value()
        {
            FakePlc plc = new();
            await using MitsubishiAsset asset = new(plc);
            AssetTag tag = Tag("D200?2", "Integer");

            await asset.WriteAsync(tag, -5);

            Assert.Equal((PlcDeviceType.D, 200, 1), plc.WordWrites.Single());
            Assert.Equal(-5, await asset.ReadAsync(tag));
            Assert.Equal(new byte[] { 0xFB, 0xFF }, plc.GetWords(PlcDeviceType.D, 200, 1));
        }

        [Fact]
        public async Task Byte_count_defaults_to_the_size_of_the_type()
        {
            FakePlc plc = new();
            plc.SetWords(PlcDeviceType.D, 10, BitConverter.GetBytes(7));
            await using MitsubishiAsset asset = new(plc);

            Assert.Equal(7, await asset.ReadAsync(Tag("D10", "Integer")));
            Assert.Equal((PlcDeviceType.D, 10, 2), plc.WordReads.Single());
        }

        [Fact]
        public async Task Boolean_on_a_bit_device_is_accessed_in_bit_units()
        {
            FakePlc plc = new();
            await using MitsubishiAsset asset = new(plc);

            await asset.WriteAsync(Tag("Y1F", "Boolean"), true);
            Assert.True(plc.Bits[(PlcDeviceType.Y, 0x1F)]);
            Assert.Equal(true, await asset.ReadAsync(Tag("Y1F", "Boolean")));

            await asset.WriteAsync(Tag("Y1F", "Boolean"), false);
            Assert.Equal(false, await asset.ReadAsync(Tag("Y1F", "Boolean")));

            Assert.Empty(plc.WordReads);
            Assert.Empty(plc.WordWrites);
        }

        [Fact]
        public async Task Boolean_on_a_word_device_is_the_whole_word()
        {
            FakePlc plc = new();
            plc.SetWords(PlcDeviceType.D, 5, [0x00, 0x01]);
            await using MitsubishiAsset asset = new(plc);

            Assert.Equal(true, await asset.ReadAsync(Tag("D5", "Boolean")));

            await asset.WriteAsync(Tag("D5", "Boolean"), false);
            Assert.Equal(new byte[2], plc.GetWords(PlcDeviceType.D, 5, 1));
        }

        [Fact]
        public async Task String_is_padded_to_its_byte_count()
        {
            FakePlc plc = new();
            await using MitsubishiAsset asset = new(plc);
            AssetTag tag = Tag("D300?6", "String");

            await asset.WriteAsync(tag, "abc");

            Assert.Equal((PlcDeviceType.D, 300, 3), plc.WordWrites.Single());
            Assert.Equal("abc", await asset.ReadAsync(tag));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, "too long"));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(Tag("D300", "String")));
        }

        [Fact]
        public async Task Odd_byte_count_reads_whole_words()
        {
            FakePlc plc = new();
            plc.SetWords(PlcDeviceType.D, 0, [(byte)'a', (byte)'b', (byte)'c', 0]);
            await using MitsubishiAsset asset = new(plc);

            Assert.Equal("abc", await asset.ReadAsync(Tag("D0?3", "String")));
            Assert.Equal((PlcDeviceType.D, 0, 2), plc.WordReads.Single());
        }

        [Fact]
        public async Task Plc_end_codes_are_reported()
        {
            FakePlc plc = new() { EndCode = 0xC051 };
            await using MitsubishiAsset asset = new(plc);

            InvalidOperationException write = await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag("D100?4", "Float"), 1.0f));
            Assert.Contains("0xC051", write.Message, StringComparison.Ordinal);
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag("M0", "Boolean"), true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(Tag("M0", "Boolean")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(Tag("D100?4", "Float")));
        }

        [Theory]
        [InlineData("100?4")]
        [InlineData("Q100?4")]
        public async Task Unknown_devices_never_reach_the_plc(string href)
        {
            FakePlc plc = new();
            await using MitsubishiAsset asset = new(plc);

            await Assert.ThrowsAsync<ArgumentException>(() => asset.ReadAsync(Tag(href, "Float")));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag(href, "Float"), 1.0f));

            Assert.Equal(0, plc.RequestCount);
        }

        [Fact]
        public async Task Read_and_write_fail_when_not_connected()
        {
            MitsubishiAsset asset = new();

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(Tag("D100?4", "Float")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag("D100?4", "Float"), 1.0f));
        }

        [Fact]
        public async Task Assets_do_not_share_a_plc_connection()
        {
            FakePlc first = new();
            FakePlc second = new();
            first.SetWords(PlcDeviceType.D, 0, BitConverter.GetBytes(1));
            second.SetWords(PlcDeviceType.D, 0, BitConverter.GetBytes(2));
            await using MitsubishiAsset a = new(first);
            await using MitsubishiAsset b = new(second);

            Assert.Equal(1, await a.ReadAsync(Tag("D0?4", "Integer")));
            Assert.Equal(2, await b.ReadAsync(Tag("D0?4", "Integer")));
        }

        [Fact]
        public void CreateTag_keeps_the_href_and_honors_the_polling_time()
        {
            AssetTag tag = new MitsubishiProtocolDriver().CreateTag(
                new ThingDescription(),
                """{"href":"D100?4","op":["readproperty","observeproperty"],"type":"xsd:float","pollingTime":500}""",
                "plc",
                1,
                "temperature",
                null,
                null);

            Assert.Equal("D100?4", tag.Address);
            Assert.Equal("Float", tag.Type);
            Assert.Equal(500, tag.PollingInterval);
        }

        [Theory]
        [InlineData("100?4", "xsd:float")]
        [InlineData("Q100?4", "xsd:float")]
        [InlineData("D100", "xsd:string")]
        public void CreateTag_rejects_forms_the_plc_cannot_serve(string href, string type)
        {
            string form = $$"""{"href":"{{href}}","op":["readproperty"],"type":"{{type}}","pollingTime":1000}""";

            Assert.Throws<ArgumentException>(() => new MitsubishiProtocolDriver().CreateTag(new ThingDescription(), form, "plc", 1, "value", null, null));
        }

        [Fact]
        public async Task The_sample_thing_description_is_served_by_the_driver()
        {
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(
                File.ReadAllText(FindRepositoryFile(Path.Combine("Samples", "Mitsubishi_MC_PLC.td.jsonld"))));
            MitsubishiProtocolDriver driver = new();

            // the same base check as CreateAndConnectAssetAsync: mcp://ipaddress:port
            string[] address = td.Base.Split([':', '/']);
            Assert.Equal(5, address.Length);
            Assert.Equal(driver.Scheme, address[0]);
            Assert.True(int.TryParse(address[4], out _));

            FakePlc plc = new();
            await using MitsubishiAsset asset = new(plc);
            Assert.NotEmpty(td.Properties);

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value.Forms)
                {
                    AssetTag tag = driver.CreateTag(td, form, td.Name, 1, property.Key, null, null);
                    Assert.NotNull(await asset.ReadAsync(tag));

                    if (!property.Value.ReadOnly)
                    {
                        object value = tag.Type switch
                        {
                            "Float" => 21.5f,
                            "Integer" => 42,
                            "Boolean" => true,
                            _ => "Recipe A"
                        };

                        await asset.WriteAsync(tag, value);
                        Assert.Equal(value, await asset.ReadAsync(tag));
                    }
                }
            }
        }

        private static string FindRepositoryFile(string relativePath)
        {
            for (DirectoryInfo dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException(relativePath);
        }

        private static AssetTag Tag(string href, string type) => new()
        {
            Name = "tag",
            Address = href,
            Type = type
        };

        /// <summary>
        /// In-memory MELSEC device memory answering the MC protocol requests the driver uses.
        /// </summary>
        private sealed class FakePlc : Plc
        {
            private readonly Dictionary<(PlcDeviceType, int), byte[]> _words = [];

            public Dictionary<(PlcDeviceType, int), bool> Bits { get; } = [];

            public List<(PlcDeviceType Device, int Number, int Points)> WordReads { get; } = [];

            public List<(PlcDeviceType Device, int Number, int Points)> WordWrites { get; } = [];

            public int RequestCount { get; private set; }

            public int EndCode { get; set; }

            public bool Connected => true;

            public void SetWords(PlcDeviceType device, int number, byte[] bytes)
            {
                for (int i = 0; i < bytes.Length; i += 2)
                {
                    _words[(device, number + (i / 2))] = [bytes[i], (i + 1 < bytes.Length) ? bytes[i + 1] : (byte)0];
                }
            }

            public byte[] GetWords(PlcDeviceType device, int number, int points)
            {
                return Enumerable.Range(number, points)
                    .SelectMany(n => _words.TryGetValue((device, n), out byte[] word) ? word : new byte[2])
                    .ToArray();
            }

            public Task<byte[]> ReadDeviceBlock(PlcDeviceType iType, int iAddress, int iSize)
            {
                RequestCount++;
                WordReads.Add((iType, iAddress, iSize));

                // an MC 3E error response carries 9 bytes of error information instead of the data
                return Task.FromResult(EndCode != 0 ? new byte[9] : GetWords(iType, iAddress, iSize));
            }

            public Task<int> WriteDeviceBlock(PlcDeviceType iType, int iAddress, int iSize, byte[] bData)
            {
                RequestCount++;
                WordWrites.Add((iType, iAddress, iSize));
                Assert.Equal(iSize * 2, bData.Length);
                if (EndCode == 0)
                {
                    SetWords(iType, iAddress, bData);
                }

                return Task.FromResult(EndCode);
            }

            public Task<int> GetBitDevice(PlcDeviceType iType, int iAddress, int iSize, int[] oData)
            {
                RequestCount++;
                for (int i = 0; i < iSize; i++)
                {
                    oData[i] = (EndCode == 0) && Bits.TryGetValue((iType, iAddress + i), out bool bit) && bit ? 1 : 0;
                }

                return Task.FromResult(EndCode);
            }

            public Task<int> SetBitDevice(PlcDeviceType iType, int iAddress, int iSize, int[] iData)
            {
                RequestCount++;
                if (EndCode == 0)
                {
                    for (int i = 0; i < iSize; i++)
                    {
                        Bits[(iType, iAddress + i)] = iData[i] != 0;
                    }
                }

                return Task.FromResult(EndCode);
            }

            public Task<int> Open() => Task.FromResult(0);

            public int Close() => 0;

            public void Dispose()
            {
            }

            public Task<int> SetBitDevice(string iDeviceName, int iSize, int[] iData) => throw new NotSupportedException();

            public Task<int> GetBitDevice(string iDeviceName, int iSize, int[] oData) => throw new NotSupportedException();

            public Task<int> WriteDeviceBlock(string iDeviceName, int iSize, int[] iData) => throw new NotSupportedException();

            public Task<int> WriteDeviceBlock(PlcDeviceType iType, int iAddress, int iSize, int[] iData) => throw new NotSupportedException();

            public Task<byte[]> ReadDeviceBlock(string iDeviceName, int iSize, int[] oData) => throw new NotSupportedException();

            public Task<byte[]> ReadDeviceBlock(PlcDeviceType iType, int iAddress, int iSize, int[] oData) => throw new NotSupportedException();

            public Task<int> SetDevice(string iDeviceName, int iData) => throw new NotSupportedException();

            public Task<int> SetDevice(PlcDeviceType iType, int iAddress, int iData) => throw new NotSupportedException();

            public Task<int> GetDevice(string iDeviceName) => throw new NotSupportedException();

            public Task<int> GetDevice(PlcDeviceType iType, int iAddress) => throw new NotSupportedException();
        }
    }
}
