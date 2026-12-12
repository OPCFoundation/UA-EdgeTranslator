namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The Siemens protocol driver against an in-process S7 CPU: browse, controller
    /// detection, connection terms and tag creation.
    /// </summary>
    public class SiemensDriverTests
    {
        private readonly SiemensProtocolDriver _driver = new();

        private async Task<ThingDescription> BrowseAsync(S7FakeCpu cpu)
        {
            // Sharp7 may miss its connect timeout on a busy machine, so browse until the CPU answers.
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            ThingDescription td;
            do
            {
                td = await _driver.BrowseAndGenerateTDAsync("press", $"s7://127.0.0.1:{cpu.Port}/0,1/");
            }
            while (td.Properties.Count == 0 && DateTime.UtcNow < deadline);

            return td;
        }

        private static async Task<AssetConnection> CreateAndConnectAsync(SiemensProtocolDriver driver, ThingDescription td)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                AssetConnection connection = await driver.CreateAndConnectAssetAsync(td);
                if (((SiemensAsset)connection.Asset).IsConnected || DateTime.UtcNow > deadline)
                {
                    return connection;
                }
            }
        }

        [Fact]
        public async Task The_driver_declares_the_s7_scheme_and_does_not_discover()
        {
            Assert.Equal("s7", _driver.Scheme);
            Assert.Equal(S7Form.BindingNamespace, _driver.WoTBindingUri);
            Assert.Empty(await _driver.DiscoverAsync());
        }

        [Fact]
        public async Task Browsing_an_s7_1500_names_the_family_and_skips_counters_and_timers()
        {
            using S7FakeCpu cpu = new() { OrderCode = "6ES7 516-3AN01-0AB0" };

            ThingDescription td = await BrowseAsync(cpu);

            Assert.Equal($"s7://127.0.0.1:{cpu.Port}/0,1/", td.Base);
            Assert.Equal("press", td.Name);
            Assert.Equal("S7_1500", td.AdditionalData[S7Controllers.ControllerTerm]);
            Assert.Equal(new[] { "I0", "M0", "Q0" }, td.Properties.Keys.Order());
            Assert.True(cpu.SzlRequests > 0);

            Property m0 = td.Properties["M0"];
            Assert.False(m0.ReadOnly);
            Assert.Equal(0L, m0.Minimum);
            Assert.Equal(255L, m0.Maximum);
            S7Form form = Assert.IsType<S7Form>(Assert.Single(m0.Forms));
            Assert.Equal(S7DataType.BYTE, form.Type);
            Assert.Equal(1000, form.PollingTime);
            Assert.Contains(Op.Writeproperty, form.Op);
            Assert.Null(form.TryResolveAddress(out S7Address address));
            Assert.Equal(S7MemoryArea.M, address.Area);
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("6ES7 516-3AN01-0AB0", true)]
        public async Task Browsing_without_a_readable_order_code_adds_counters_and_timers(string orderCode, bool truncated)
        {
            using S7FakeCpu cpu = new() { OrderCode = orderCode, TruncatedOrderCode = truncated };

            ThingDescription td = await BrowseAsync(cpu);

            Assert.Null(td.AdditionalData);
            Assert.Equal(new[] { "C0", "I0", "M0", "Q0", "T0" }, td.Properties.Keys.Order());
            Property c0 = td.Properties["C0"];
            Assert.Equal(S7DataType.WORD, Assert.IsType<S7Form>(Assert.Single(c0.Forms)).Type);
            Assert.Equal(65535L, c0.Maximum);
        }

        [Fact]
        public async Task Browsing_a_cpu_that_refuses_the_connection_returns_an_empty_description()
        {
            using S7FakeCpu cpu = new() { RefuseConnection = true };

            ThingDescription td = await _driver.BrowseAndGenerateTDAsync("press", $"s7://127.0.0.1:{cpu.Port}/0,1/");

            Assert.Empty(td.Properties);
            Assert.Null(td.AdditionalData);
            Assert.Equal("nosec_sc", Assert.Single(td.Security));
        }

        [Fact]
        public async Task Browsing_an_invalid_endpoint_throws()
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _driver.BrowseAndGenerateTDAsync("press", "http://127.0.0.1/"));
        }

        [Fact]
        public async Task Rack_slot_and_pdu_size_reach_the_cpu()
        {
            using S7FakeCpu cpu = new();
            ThingDescription td = new()
            {
                Name = "press",
                Base = $"s7://127.0.0.1:{cpu.Port}/0,2/",
                AdditionalData = new Dictionary<string, object> { [S7Controllers.PduSizeTerm] = 240 }
            };

            AssetConnection connection = await CreateAndConnectAsync(_driver, td);
            try
            {
                Assert.Equal(1, connection.UnitId);
                Assert.True(((SiemensAsset)connection.Asset).IsConnected);
                Assert.Equal(0x0102, cpu.RemoteTsap);
                Assert.Equal(0x0100, cpu.LocalTsap);
                Assert.Equal(240, cpu.RequestedPdu);
            }
            finally
            {
                await ((SiemensAsset)connection.Asset).DisconnectAsync();
            }
        }

        [Fact]
        public async Task Declared_tsaps_replace_rack_and_slot()
        {
            using S7FakeCpu cpu = new();
            ThingDescription td = new()
            {
                Name = "logo",
                Base = $"s7://127.0.0.1:{cpu.Port}/",
                AdditionalData = new Dictionary<string, object>
                {
                    [S7Controllers.ControllerTerm] = "LOGO",
                    [S7Controllers.LocalTsapTerm] = "0x0200",
                    [S7Controllers.RemoteTsapTerm] = "0x0300"
                }
            };

            AssetConnection connection = await CreateAndConnectAsync(_driver, td);
            try
            {
                Assert.True(((SiemensAsset)connection.Asset).IsConnected);
                Assert.Equal(0x0200, cpu.LocalTsap);
                Assert.Equal(0x0300, cpu.RemoteTsap);
            }
            finally
            {
                await ((SiemensAsset)connection.Asset).DisconnectAsync();
            }
        }

        [Fact]
        public async Task A_family_without_its_tsaps_is_rejected()
        {
            ThingDescription td = new()
            {
                Name = "logo",
                Base = "s7://127.0.0.1:1/",
                AdditionalData = new Dictionary<string, object> { [S7Controllers.ControllerTerm] = "LOGO" }
            };

            await Assert.ThrowsAsync<ArgumentException>(() => _driver.CreateAndConnectAssetAsync(td));
        }

        [Fact]
        public void Tags_take_the_form_as_an_object_and_its_polling_time()
        {
            ThingDescription td = new() { Name = "press", Base = "s7://127.0.0.1/0,1/" };
            S7Form form = new() { Href = "./%25DB3.DBD4:REAL", Op = [Op.Readproperty], Type = S7DataType.REAL, PollingTime = 250 };

            AssetTag tag = _driver.CreateTag(td, form, "press", 7, "Speed", "nsu=urn:x;i=1", "Value");

            Assert.Equal("Speed", tag.Name);
            Assert.Equal(7, tag.UnitID);
            Assert.Equal("REAL", tag.Type);
            Assert.Equal(250, tag.PollingInterval);
            Assert.Equal("nsu=urn:x;i=1", tag.MappedUAExpandedNodeID);
            Assert.Equal("Value", tag.MappedUAFieldPath);
            Assert.Contains("%25DB3.DBD4:REAL", tag.Address, StringComparison.Ordinal);
        }

        [Fact]
        public void Tags_the_declared_family_cannot_address_are_rejected()
        {
            ThingDescription td = new()
            {
                Name = "press",
                Base = "s7://127.0.0.1/0,1/",
                AdditionalData = new Dictionary<string, object> { [S7Controllers.ControllerTerm] = "S7_1500" }
            };
            S7Form form = new() { Href = "./%25C0:WORD", Op = [Op.Readproperty], Type = S7DataType.WORD };

            ArgumentException error = Assert.Throws<ArgumentException>(() => _driver.CreateTag(td, form, "press", 1, "C0", null, null));
            Assert.Contains("%25C0:WORD", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void Ipv6_endpoints_are_rejected_with_a_dedicated_message()
        {
            ArgumentException error = Assert.Throws<ArgumentException>(() => SiemensProtocolDriver.ParseEndpoint("s7://[::1]/0,1/"));
            Assert.Contains("IPv6", error.Message, StringComparison.Ordinal);

            error = Assert.Throws<ArgumentException>(() => SiemensProtocolDriver.ParseEndpoint(null));
            Assert.Contains("s7://host", error.Message, StringComparison.Ordinal);
        }
    }
}
