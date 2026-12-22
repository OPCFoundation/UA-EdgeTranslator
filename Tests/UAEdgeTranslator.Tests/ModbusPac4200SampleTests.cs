namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using Xunit;

    /// <summary>
    /// The SENTRON PAC4200 samples declare <c>modv:mostSignificantByte: true</c> without
    /// <c>modv:mostSignificantWord</c>. Before the W3C defaults (both true) a missing word term
    /// followed the byte order, which gave the same big-endian (ABCD) order, so every form of the
    /// shipped samples must still decode a real PAC4200 reading through its driver.
    /// </summary>
    public class ModbusPac4200SampleTests
    {
        // 236.698 V, exactly as read from a PAC4200 (0x436CB2B1).
        private static readonly byte[] s_wire = [0x43, 0x6C, 0xB2, 0xB1];
        private static readonly float s_voltage = BitConverter.Int32BitsToSingle(0x436CB2B1);

        public static TheoryData<string> Samples => new()
        {
            "pac4200.td.jsonld",
            "pac4200.tm.jsonld",
            "modbus-pac4200-sn123rtu.td.jsonld"
        };

        [Theory]
        [MemberData(nameof(Samples))]
        public void Every_form_of_the_sample_reads_big_endian_floats(string fileName)
        {
            JObject document = JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", fileName)));
            string scheme = new Uri(((string)document["base"]).Replace("{{address}}", "127.0.0.1", StringComparison.Ordinal).Replace("{{port}}", "502", StringComparison.Ordinal)).Scheme;
            ThingDescription td = new() { Name = "pac", Base = (string)document["base"] };

            List<AssetTag> tags = [];
            foreach (JProperty property in ((JObject)document["properties"]).Properties().Where(p => p.Value["forms"] != null))
            {
                JToken form = property.Value["forms"][0];
                tags.Add(scheme == "modbus+tcp"
                    ? new ModbusTCPProtocolDriver().CreateTag(td, form.ToString(), "pac", 1, property.Name, null, null)
                    : new ModbusRTUProtocolDriver().CreateTag(td, form.ToString(), "pac", 1, property.Name, null, null));
            }

            Assert.Equal(16, tags.Count);
            Assert.All(tags, tag =>
            {
                Assert.Equal("Float", tag.Type);
                Assert.True(tag.IsBigEndian, tag.Name);
                Assert.False(tag.SwapPerWord, tag.Name);
                Assert.True(tag.IsReadOnly, tag.Name);
                Assert.Equal(1.0f, tag.Multiplier);
                Assert.Equal(s_voltage, Assert.IsType<float>(ModbusValueCodec.Decode(tag, s_wire)), 3);
            });
        }
    }
}
