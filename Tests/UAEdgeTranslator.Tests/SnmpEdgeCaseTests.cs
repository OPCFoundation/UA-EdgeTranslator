namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Net;
    using System.Threading.Tasks;
    using Lextm.SharpSnmpLib;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>The identity an SNMP agent reports, and the values, forms and settings the driver converts or refuses.</summary>
    public partial class SnmpAssetTests
    {
        private const string Entity = "1.3.6.1.2.1.47.1.1.1.1";
        private const string UpsIdent = "1.3.6.1.2.1.33.1.1";

        [Fact]
        public async Task The_identity_comes_from_the_chassis_else_from_the_ups_ident_group()
        {
            using SnmpTestAgent agent = new();
            using EnvScope user = new(SnmpSettings.UserNameVariable, SnmpTestAgent.UserName);
            using EnvScope auth = new(SnmpSettings.AuthProtocolVariable, "SHA256");
            using EnvScope authPassword = new(SnmpSettings.AuthPasswordVariable, SnmpTestAgent.AuthPassword);
            using EnvScope priv = new(SnmpSettings.PrivProtocolVariable, "AES");
            using EnvScope privPassword = new(SnmpSettings.PrivPasswordVariable, SnmpTestAgent.PrivPassword);
            SnmpProtocolDriver driver = new();

            Assert.Null(await driver.GetAssetIdentityAsync(agent.BaseUri));

            agent.Set(UpsIdent + ".1.0", new OctetString("PowerCo"));
            agent.Set(UpsIdent + ".2.0", new OctetString("UPS 3000"));
            agent.Set(UpsIdent + ".4.0", new OctetString("agent 1.2"));
            Assert.Equal(new AssetIdentity("PowerCo", "UPS 3000", "agent 1.2"), await driver.GetAssetIdentityAsync(agent.BaseUri));

            // entity 1 is a container, entity 7 the chassis
            agent.Set(Entity + ".5.1", new Integer32(5));
            agent.Set(Entity + ".5.7", new Integer32(3));
            Assert.Equal("PowerCo", (await driver.GetAssetIdentityAsync(agent.BaseUri)).Manufacturer);

            agent.Set(Entity + ".12.7", new OctetString("SwitchCo"));
            agent.Set(Entity + ".13.7", new OctetString("S-48"));
            agent.Set(Entity + ".10.7", new OctetString("15.2"));
            agent.Set(Entity + ".9.7", new OctetString("boot 1"));
            Assert.Equal(new AssetIdentity("SwitchCo", "S-48", "15.2"), await driver.GetAssetIdentityAsync(agent.BaseUri));
        }

        [Fact]
        public async Task A_description_names_no_variable_twice_and_skips_valueless_ones()
        {
            SnmpEndpoint endpoint = SnmpProtocolDriver.ParseEndpoint("snmp://127.0.0.1");
            ThingDescription td = SnmpProtocolDriver.GenerateThingDescription("agent", endpoint, null,
            [
                new Variable(new ObjectIdentifier("1.3.6.1.2.1.1.5.0"), new OctetString("first")),
                new Variable(new ObjectIdentifier("1.3.6.1.2.1.1.5.0"), new OctetString("second")),
                new Variable(new ObjectIdentifier("1.3.6.1.2.1.1.6.0"), new NoSuchInstance()),
                new Variable(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.99.1"), new Integer32(1))
            ]);

            Assert.Equal(["sysName", "oid_1_3_6_1_2_1_2_2_1_99_1"], td.Properties.Keys);
            Assert.Empty(td.AdditionalData);
            Assert.Null(SnmpProtocolDriver.SelectEntity([]));
            await Assert.ThrowsAsync<ArgumentException>(() => new SnmpProtocolDriver().BrowseAndGenerateTDAsync("agent", "snmp:///"));
        }

        [Fact]
        public async Task A_write_learns_the_syntax_of_the_variable_once()
        {
            using SnmpTestAgent agent = new();
            agent.Set("1.3.6.1.4.1.9999.1.0", new Gauge32(1), writable: true);
            await using SnmpAsset asset = await ConnectAsync(agent);
            int before = agent.RequestCount;

            await asset.WriteAsync(Tag("1.3.6.1.4.1.9999.1.0", "UnsignedInt"), new JValue(5));
            await asset.WriteAsync(Tag("1.3.6.1.4.1.9999.1.0", "UnsignedInt"), 6);

            Assert.Equal(new Gauge32(6), agent.Get("1.3.6.1.4.1.9999.1.0"));
            Assert.Equal(before + 3, agent.RequestCount);

            SnmpVariableException missing = await Assert.ThrowsAsync<SnmpVariableException>(() => asset.WriteAsync(Tag("1.3.6.1.4.1.9999.2.0", "String"), "x"));
            Assert.Equal("The agent has no such object (noSuchObject).", missing.Message);
            await Assert.ThrowsAsync<ArgumentNullException>(() => asset.WriteAsync(Tag("1.3.6.1.4.1.9999.1.0", "String"), null));
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag(" ", "String"), "x"));
            ArgumentException unknown = await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(Tag("1.3.6.1.4.1.9999.1.0;Bits", "String"), "x"));
            Assert.Equal("Unknown SNMP syntax 'Bits'.", unknown.Message);
        }

        [Fact]
        public async Task A_batch_of_one_reports_the_error_status_and_a_count_mismatch_is_refused()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            AssetTagResult result = Assert.Single(await asset.WriteManyAsync([Tag("1.3.6.1.2.1.1.7.0;Integer32", "Integer")], [1]));

            Assert.NotNull(result.Error);
            Assert.Equal(1, agent.SetCount);
            await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteManyAsync([Tag("1.3.6.1.2.1.1.7.0", "Integer")], []));

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task An_asset_needs_valid_settings_and_a_host()
        {
            Assert.Throws<ArgumentException>(() => new SnmpAsset(new SnmpSettings()));
            Assert.Throws<ArgumentException>(() => new SnmpV3Client(new IPEndPoint(IPAddress.Loopback, 161), new SnmpSettings()));
            Assert.IsType<Lextm.SharpSnmpLib.Security.DefaultPrivacyProvider>(new SnmpSettings().CreatePrivacyProvider());

            await using SnmpAsset asset = new(SnmpTestAgent.Settings());
            Assert.Equal(string.Empty, asset.GetRemoteEndpoint());
            await Assert.ThrowsAsync<ArgumentException>(() => asset.ConnectAsync(" ", 161));
            await asset.ConnectAsync("no-such-host.invalid", 0);
            Assert.False(asset.IsConnected);
            Assert.NotNull(asset.LastError);
            Assert.StartsWith("snmp://no-such-host.invalid", asset.GetRemoteEndpoint(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task An_action_without_a_value_or_that_the_agent_refuses_fails()
        {
            using SnmpTestAgent agent = new();
            ThingDescription td = TdWithActions("""
                {
                  "Rename": { "forms": [ { "href": "1.3.6.1.2.1.1.5.0", "op": ["invokeaction"], "type": "xsd:string", "snmpv:type": "OctetString" } ] },
                  "Services": { "forms": [ { "href": "1.3.6.1.2.1.1.7.0", "type": "xsd:integer", "snmpv:type": "Integer32", "snmpv:value": 1 } ] },
                  "Nothing": { }
                }
                """);
            IReadOnlyDictionary<string, SnmpAction> actions = SnmpProtocolDriver.CreateActions(td, null);
            Assert.Equal(["Rename", "Services"], actions.Keys);
            await using SnmpAsset asset = new(SnmpTestAgent.Settings(), actions);
            await asset.ConnectAsync("127.0.0.1", agent.Endpoint.Port);

            AssetActionResult result = await asset.ExecuteActionAsync(Method("Rename"), []);
            Assert.False(result.IsSuccess);
            Assert.Equal("The action Rename needs an input or a snmpv:value in its form.", result.Status);

            Assert.True((await asset.ExecuteActionAsync(Method("Rename"), ["agent-2"])).IsSuccess);
            Assert.Equal("agent-2", agent.Get("1.3.6.1.2.1.1.5.0").ToString());

            Assert.False((await asset.ExecuteActionAsync(Method("Services"), [])).IsSuccess);
            Assert.Equal(new Integer32(72), agent.Get("1.3.6.1.2.1.1.7.0"));
        }

        [Theory]
        [InlineData("""{"href":"1.3.6","type":"xsd:unsignedInt","snmpv:type":"Counter32"}""", "Action A: a Counter32 cannot be set.")]
        [InlineData("""{"href":"1.3.6","type":"xsd:string","snmpv:type":"Opaque"}""", "Action A: a Opaque cannot be set.")]
        [InlineData("""{"op":["invokeaction"]}""", "Action A: The form has no href.")]
        public void An_action_form_that_cannot_be_set_is_refused(string form, string expected)
        {
            ThingDescription td = TdWithActions("{ \"A\": { \"forms\": [ " + form + " ] } }");

            Assert.Equal(expected, Assert.Throws<ArgumentException>(() => SnmpProtocolDriver.CreateActions(td, null)).Message);
        }

        [Theory]
        [InlineData("agent", "is not an absolute URI.")]
        [InlineData("snmp:///1.3", "The host is missing.")]
        public void An_endpoint_without_a_host_is_refused(string text, string expected)
        {
            Assert.Contains(expected, SnmpEndpoint.TryParse(text, out _), StringComparison.Ordinal);
            ArgumentException ex = Assert.Throws<ArgumentException>(() => SnmpEndpoint.Parse(text));
            Assert.StartsWith("Expected an SNMP endpoint in the format snmp://host[:port]", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("""{"href":5,"op":7}""", "Invalid SNMP form: ")]
        [InlineData("""{"href":"1.x"}""", "Form 1.x: ")]
        [InlineData("""{"href":"snmp://h/1.x"}""", "Form snmp://h/1.x: ")]
        public void A_tag_of_an_unreadable_form_is_refused_with_the_reason(string form, string expected)
        {
            ThingDescription td = new() { Name = "agent", Base = "snmp://127.0.0.1" };

            ArgumentException ex = Assert.Throws<ArgumentException>(() => new SnmpProtocolDriver().CreateTag(td, form, "a", 1, "v", null, null));

            Assert.StartsWith(expected, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_tag_needs_no_property_but_respects_the_one_its_href_belongs_to()
        {
            SnmpProtocolDriver driver = new();
            ThingDescription td = JObject.Parse("""
                { "name": "agent", "base": "snmp://127.0.0.1", "properties": {
                    "none": { },
                    "sysName": { "readOnly": true, "forms": [ { "href": "1.3.6.1.2.1.1.5.0" } ] } } }
                """).ToObject<ThingDescription>();

            Assert.Equal("1.3.6.1", driver.CreateTag(new ThingDescription(), """{"href":"1.3.6.1","op":["writeproperty"]}""", "a", 1, "v", null, null).Address);
            Assert.Equal("1.3.6.1", driver.CreateTag(td, new { href = "1.3.6.1" }, "a", 1, "v", null, null).Address);

            ArgumentException ex = Assert.Throws<ArgumentException>(() => driver.CreateTag(td, """{"href":"1.3.6.1.2.1.1.5.0","op":["writeproperty"]}""", "a", 1, "other", null, null));
            Assert.Equal("Form 1.3.6.1.2.1.1.5.0: A readOnly property must not have a form with writeproperty.", ex.Message);
        }

        [Theory]
        [InlineData("SHA-384", SnmpAuthProtocol.SHA384)]
        [InlineData("usmHMAC384SHA512AuthProtocol", SnmpAuthProtocol.SHA512)]
        public void The_long_names_of_the_authentication_protocols_are_read(string text, SnmpAuthProtocol expected)
        {
            Assert.Equal(expected, SnmpSettings.ParseAuthProtocol(text));
        }

        [Theory]
        [InlineData("noPriv", SnmpPrivProtocol.None)]
        [InlineData("AES-192", SnmpPrivProtocol.AES192)]
        [InlineData("usmAesCfb128Protocol", SnmpPrivProtocol.AES128)]
        public void The_long_names_of_the_privacy_protocols_are_read(string text, SnmpPrivProtocol expected)
        {
            Assert.Equal(expected, SnmpSettings.ParsePrivProtocol(text));
        }

        public static TheoryData<ISnmpData, string, object> DecodedValues => new()
        {
            { new Gauge32(5), "Double", 5.0 },
            { new Counter64(6), "Double", 6.0 },
            { new Gauge32(200), "Byte", (byte)200 },
            { new Integer32(-7), "Short", (short)-7 },
            { new Gauge32(60000), "UnsignedShort", (ushort)60000 },
            { new Counter64(8), "Long", 8L },
            { new Counter64(8), "Integer", 8 },
            { new Integer32(-8), "Long", -8L },
            { new Integer32(-3), "String", "-3" },
            { new Counter32(3), "String", "3" },
            { new Gauge32(4), "String", "4" },
            { new TimeTicks(5), "String", "5" },
            { new Counter64(ulong.MaxValue), "String", "18446744073709551615" },
            { new OctetString(Array.Empty<byte>()), "String", string.Empty },
            { new OctetString(new byte[] { 7, 0xE8, 1, 2, 3, 4, 5, 0 }), "DateTime", new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc) }
        };

        [Theory]
        [MemberData(nameof(DecodedValues), DisableDiscoveryEnumeration = true)]
        public void Every_syntax_is_decoded_to_the_requested_type(ISnmpData data, string type, object expected)
        {
            object value = SnmpValueCodec.Decode(data, type);

            Assert.Equal(expected, value);
            Assert.IsType(expected.GetType(), value);
        }

        [Fact]
        public void Values_that_do_not_fit_the_requested_type_are_refused()
        {
            Assert.Equal("A Integer32 value cannot be read as xsd:duration.", Assert.Throws<FormatException>(() => SnmpValueCodec.Decode(new Integer32(1), "Duration")).Message);
            Assert.Equal("A Integer32 value cannot be read as xsd:dateTime.", Assert.Throws<FormatException>(() => SnmpValueCodec.Decode(new Integer32(1), "DateTime")).Message);
            Assert.Equal("A ObjectIdentifier value is not a number.", Assert.Throws<FormatException>(() => SnmpValueCodec.Decode(new ObjectIdentifier("1.3.6"), "Integer")).Message);
            Assert.Throws<FormatException>(() => SnmpValueCodec.Decode(new OctetString(new byte[] { 7, 0xE8, 1, 2, 3, 4, 5, 0, (byte)'x', 1, 0 }), "DateTime"));
            Assert.Throws<OverflowException>(() => SnmpValueCodec.Decode(new Counter64(ulong.MaxValue), "Long"));
            Assert.Throws<NotSupportedException>(() => SnmpValueCodec.Decode(new Integer32(1), "TimedCommand"));
            Assert.Equal("The OID is beyond the end of the MIB view (endOfMibView).", Assert.Throws<SnmpVariableException>(() => SnmpValueCodec.Decode(new EndOfMibView(), "String")).Message);
        }

        [Fact]
        public void Clr_values_are_encoded_in_every_writable_syntax()
        {
            Assert.Equal(new Counter64(9), SnmpValueCodec.Encode("9", SnmpType.Counter64, "UnsignedLong"));
            Assert.Equal(new TimeTicks(150), SnmpValueCodec.Encode(TimeSpan.FromSeconds(1.5), SnmpType.TimeTicks, "Duration"));
            Assert.Equal(new TimeTicks(7), SnmpValueCodec.Encode(7, SnmpType.TimeTicks, "UnsignedInt"));
            Assert.Equal(new byte[] { 1, 0xFF }, ((OctetString)SnmpValueCodec.Encode(new byte[] { 1, 0xFF }, SnmpType.OctetString, "String")).GetRaw());
            Assert.Throws<FormatException>(() => SnmpValueCodec.Encode("1.x", SnmpType.ObjectIdentifier, "String"));
            Assert.Throws<NotSupportedException>(() => SnmpValueCodec.Encode("00", SnmpType.Opaque, "String"));
            Assert.Equal("IpAddress", SnmpSyntax.ToName(SnmpType.IPAddress));
            Assert.Equal("NoSuchObject", SnmpSyntax.ToName(SnmpType.NoSuchObject));
        }

        private static ThingDescription TdWithActions(string actions)
        {
            return new JObject { ["name"] = "agent", ["actions"] = JObject.Parse(actions) }.ToObject<ThingDescription>();
        }
    }
}
