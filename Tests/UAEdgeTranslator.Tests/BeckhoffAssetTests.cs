namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Viscon.Communication.Ads;
    using Viscon.Communication.Ads.Common;
    using Xunit;

    /// <summary>
    /// The Beckhoff driver's symbol access, run against a simulated TwinCAT ADS device (issue #173).
    /// </summary>
    public class BeckhoffAssetTests
    {
        [Fact]
        public async Task Write_resolves_the_symbol_handle_and_writes_the_value()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.someReal"] = new byte[4];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await asset.WriteAsync(Tag("MAIN.someReal?4", "Float"), 12.5f);

            Assert.Equal(12.5f, BitConverter.ToSingle(plc.Symbols["MAIN.someReal"]));
            Assert.Equal("MAIN.someReal", Assert.Single(plc.HandleRequests));
        }

        [Fact]
        public async Task Write_without_a_byte_count_uses_the_symbol_name()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.counter"] = new byte[4];
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await asset.WriteAsync(Tag("MAIN.counter", "Integer"), 42);

            Assert.Equal(42, BitConverter.ToInt32(plc.Symbols["MAIN.counter"]));
        }

        [Fact]
        public async Task Reads_and_writes_reuse_one_handle_per_symbol()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.sine"] = BitConverter.GetBytes(1.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = Tag("MAIN.sine?4", "Float");

            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            await asset.WriteAsync(tag, 3.25f);
            Assert.Equal(3.25f, await asset.ReadAsync(tag));

            Assert.Single(plc.HandleRequests);
            Assert.Single(plc.ActiveHandles);
        }

        [Fact]
        public async Task Write_surfaces_ads_errors_from_the_plc()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.readOnly"] = new byte[4];
            plc.WriteError = (uint)AdsError.ReadWriteNotPermitted;
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            AdsException error = await Assert.ThrowsAsync<AdsException>(() => asset.WriteAsync(Tag("MAIN.readOnly?4", "Float"), 1.0f));

            Assert.Equal(AdsError.ReadWriteNotPermitted, error.ErrorCode);
            Assert.Equal(new byte[4], plc.Symbols["MAIN.readOnly"]);
        }

        [Fact]
        public async Task Write_to_an_unknown_symbol_fails()
        {
            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            AdsException error = await Assert.ThrowsAsync<AdsException>(() => asset.WriteAsync(Tag("MAIN.missing?4", "Float"), 1.0f));

            Assert.Equal(AdsError.SymbolNotFound, error.ErrorCode);
        }

        [Fact]
        public async Task Stale_handles_are_released_and_refreshed_after_a_program_download()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.sine"] = BitConverter.GetBytes(1.5f);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = Tag("MAIN.sine?4", "Float");

            Assert.Equal(1.5f, await asset.ReadAsync(tag));
            uint staleHandle = plc.ActiveHandles.Keys.Single();

            plc.DownloadProgram();
            await asset.WriteAsync(tag, 2.5f);

            Assert.Equal(2.5f, BitConverter.ToSingle(plc.Symbols["MAIN.sine"]));
            Assert.Contains(staleHandle, plc.ReleasedHandles);
            Assert.Equal(2, plc.HandleRequests.Count);
            Assert.Equal(2.5f, await asset.ReadAsync(tag));
        }

        [Fact]
        public async Task Disconnect_releases_the_symbol_handles()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.a"] = new byte[4];
            plc.Symbols["MAIN.b"] = new byte[4];
            BeckhoffAsset asset = await ConnectAsync(plc);

            await asset.ReadAsync(Tag("MAIN.a?4", "Integer"));
            await asset.WriteAsync(Tag("MAIN.b?4", "Integer"), 7);
            Assert.Equal(2, plc.ActiveHandles.Count);

            await asset.DisconnectAsync();

            Assert.Empty(plc.ActiveHandles);
            Assert.Equal(2, plc.ReleasedHandles.Count);
            Assert.False(asset.IsConnected);
            Assert.False(plc.Connected);
        }

        [Fact]
        public async Task Write_rejects_an_empty_symbol()
        {
            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);

            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("?4", "Float"), 1.0f));
            Assert.Empty(plc.HandleRequests);
        }

        [Fact]
        public async Task Read_and_write_fail_when_not_connected()
        {
            BeckhoffAsset asset = new();

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(Tag("MAIN.sine?4", "Float")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(Tag("MAIN.sine?4", "Float"), 1.0f));
        }

        [Fact]
        public async Task A_16_bit_INT_is_read_and_written_as_two_bytes()
        {
            FakeAdsDevice plc = new();
            plc.Symbols["MAIN.myCounter"] = BitConverter.GetBytes((short)-3);
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            AssetTag tag = Tag("MAIN.myCounter?2", "Integer");

            Assert.Equal(-3, await asset.ReadAsync(tag));

            await asset.WriteAsync(tag, 1234);

            Assert.Equal(BitConverter.GetBytes((short)1234), plc.Symbols["MAIN.myCounter"]);
            Assert.Equal(1234, await asset.ReadAsync(tag));
            await Assert.ThrowsAsync<OverflowException>(() => asset.WriteAsync(tag, 40000));
        }

        [Theory]
        [InlineData("cx-257846.td.jsonld")]
        [InlineData("Simple PLC.tm.jsonld")]
        public async Task The_samples_are_served_by_the_driver(string fileName)
        {
            // a Thing Model gets its placeholders filled in on onboarding
            string json = File.ReadAllText(FindRepositoryFile(Path.Combine("Samples", fileName)))
                .Replace("{{name}}", "plc")
                .Replace("{{localAddress}}", "192.168.0.1")
                .Replace("{{address}}", "192.168.0.2")
                .Replace("{{port}}", "851");
            Assert.DoesNotContain("{{", json);

            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(json);
            BeckhoffProtocolDriver driver = new();

            // the same base check as CreateAndConnectAssetAsync: ads://localipaddress:plcipaddress:port
            string[] address = td.Base.Split([':', '/']);
            Assert.Equal(6, address.Length);
            Assert.Equal(driver.Scheme, address[0]);
            Assert.True(int.TryParse(address[5], out _));

            FakeAdsDevice plc = new();
            await using BeckhoffAsset asset = await ConnectAsync(plc);
            Assert.NotEmpty(td.Properties);

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                foreach (object form in property.Value.Forms)
                {
                    AssetTag tag = driver.CreateTag(td, form, td.Name, 1, property.Key, null, null);
                    string[] href = tag.Address.Split('?');
                    Assert.Equal(2, href.Length);
                    int size = int.Parse(href[1]);

                    // the byte count must fit the type the driver decodes
                    switch (tag.Type)
                    {
                        case "Float": Assert.Equal(4, size); break;
                        case "Integer": Assert.Contains(size, new[] { 2, 4 }); break;
                        case "Boolean": Assert.Equal(1, size); break;
                        case "String": Assert.True(size > 0); break;
                        default: Assert.Fail($"'{property.Key}' has the unsupported type '{tag.Type}'."); break;
                    }

                    plc.Symbols[href[0]] = new byte[size];
                    Assert.NotNull(await asset.ReadAsync(tag));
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

        private static async Task<BeckhoffAsset> ConnectAsync(FakeAdsDevice plc)
        {
            AdsClient client = new("10.0.0.1.1.1", plc, "10.0.0.2.1.1", 851);
            await client.Ams.ConnectAsync();
            return new BeckhoffAsset(client);
        }

        /// <summary>
        /// Answers ADS symbol handle, read, write and release requests like a TwinCAT runtime.
        /// </summary>
        private sealed class FakeAdsDevice : IAmsSocket
        {
            private const uint SymbolHandleByName = 0xF003;
            private const uint SymbolValueByHandle = 0xF005;
            private const uint SymbolReleaseHandle = 0xF006;

            private const ushort ReadCommand = 2;
            private const ushort WriteCommand = 3;
            private const ushort ReadWriteCommand = 9;

            private readonly object _gate = new();
            private IIncomingMessageHandler _handler;
            private uint _nextHandle = 0x10;

            public Dictionary<string, byte[]> Symbols { get; } = [];

            public ConcurrentDictionary<uint, string> ActiveHandles { get; } = new();

            public List<uint> ReleasedHandles { get; } = [];

            public List<string> HandleRequests { get; } = [];

            public uint WriteError { get; set; }

            public bool Connected { get; private set; }

            /// <summary>Invalidates all handles, as TwinCAT does when a new PLC program is downloaded.</summary>
            public void DownloadProgram()
            {
                ActiveHandles.Clear();
            }

            public void Close()
            {
                Connected = false;
            }

            public Task ConnectAsync(IIncomingMessageHandler messageHandler, CancellationToken cancellationToken = default)
            {
                _handler = messageHandler;
                Connected = true;
                return Task.CompletedTask;
            }

            public Task SendAsync(byte[] message)
            {
                return SendAsync(new ArraySegment<byte>(message));
            }

            public Task SendAsync(ArraySegment<byte> buffer)
            {
                // the client returns the buffer to a pool after sending, so copy it first
                byte[] request = buffer.ToArray();
                byte[] response = Respond(request);
                Task.Run(() => _handler.HandleMessage(response));
                return Task.CompletedTask;
            }

            private byte[] Respond(byte[] request)
            {
                const int AmsHeader = 6;
                const int Data = 38;

                ushort command = BitConverter.ToUInt16(request, AmsHeader + 16);
                uint indexGroup = BitConverter.ToUInt32(request, Data);
                uint indexOffset = BitConverter.ToUInt32(request, Data + 4);
                uint length = BitConverter.ToUInt32(request, Data + 8);

                uint result = 0;
                byte[] payload = null;

                lock (_gate)
                {
                    switch (command)
                    {
                        case ReadWriteCommand when indexGroup == SymbolHandleByName:
                            uint nameLength = BitConverter.ToUInt32(request, Data + 12);
                            string name = Encoding.ASCII.GetString(request, Data + 16, (int)nameLength).TrimEnd('\0');
                            HandleRequests.Add(name);
                            if (Symbols.ContainsKey(name))
                            {
                                uint handle = _nextHandle++;
                                ActiveHandles[handle] = name;
                                payload = BitConverter.GetBytes(handle);
                            }
                            else
                            {
                                result = (uint)AdsError.SymbolNotFound;
                            }

                            break;

                        case ReadCommand when indexGroup == SymbolValueByHandle:
                            if (ActiveHandles.TryGetValue(indexOffset, out string readSymbol))
                            {
                                payload = Symbols[readSymbol].Take((int)length).ToArray();
                            }
                            else
                            {
                                result = (uint)AdsError.SymbolVersionInvalid;
                            }

                            break;

                        case WriteCommand when indexGroup == SymbolValueByHandle:
                            if (!ActiveHandles.TryGetValue(indexOffset, out string writeSymbol))
                            {
                                result = (uint)AdsError.SymbolVersionInvalid;
                            }
                            else if (WriteError != 0)
                            {
                                result = WriteError;
                            }
                            else
                            {
                                Symbols[writeSymbol] = request.Skip(Data + 12).Take((int)length).ToArray();
                            }

                            break;

                        case WriteCommand when indexGroup == SymbolReleaseHandle:
                            uint released = BitConverter.ToUInt32(request, Data + 12);
                            ReleasedHandles.Add(released);
                            if (!ActiveHandles.TryRemove(released, out _))
                            {
                                result = (uint)AdsError.SymbolVersionInvalid;
                            }

                            break;

                        default:
                            result = (uint)AdsError.ServiceNotSupported;
                            break;
                    }
                }

                List<byte> data = [.. BitConverter.GetBytes(result)];
                if ((command != WriteCommand) && (result == 0))
                {
                    data.AddRange(BitConverter.GetBytes((uint)payload.Length));
                    data.AddRange(payload);
                }

                // the reply goes from the PLC (request target) back to the client (request source)
                List<byte> reply = [];
                reply.AddRange(request.Skip(AmsHeader + 8).Take(8));
                reply.AddRange(request.Skip(AmsHeader).Take(8));
                reply.AddRange(BitConverter.GetBytes(command));
                reply.AddRange(BitConverter.GetBytes((ushort)5));
                reply.AddRange(BitConverter.GetBytes((uint)data.Count));
                reply.AddRange(BitConverter.GetBytes(0u));
                reply.AddRange(request.Skip(AmsHeader + 28).Take(4));
                reply.AddRange(data);
                return reply.ToArray();
            }
        }
    }
}
