namespace Opc.Ua.Edge.Translator.Tests
{
    using Lextm.SharpSnmpLib;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>The SNMP binding: endpoints, OIDs, forms, settings and the value codec.</summary>
    public class SnmpBindingTests
    {
        [Theory]
        [InlineData("snmp://192.168.1.20", "192.168.1.20", 161, null)]
        [InlineData("snmp://agent.local:1161", "agent.local", 1161, null)]
        [InlineData("SNMP://10.0.0.1:161/1.3.6.1.4.1.9999", "10.0.0.1", 161, "1.3.6.1.4.1.9999")]
        [InlineData("snmp://10.0.0.1/.1.3.6.1.2.1.1", "10.0.0.1", 161, "1.3.6.1.2.1.1")]
        public void An_endpoint_names_the_agent_and_optionally_a_subtree(string text, string host, int port, string root)
        {
            Assert.Null(SnmpEndpoint.TryParse(text, out SnmpEndpoint endpoint));
            Assert.Equal(host, endpoint.Host);
            Assert.Equal(port, endpoint.Port);
            Assert.Equal(root, endpoint.RootOid);
        }

        [Theory]
        [InlineData("")]
        [InlineData("http://10.0.0.1")]
        [InlineData("snmp://user:secret@10.0.0.1")]
        [InlineData("snmp://10.0.0.1/not-an-oid")]
        [InlineData("snmp://10.0.0.1?community=public")]
        public void An_invalid_endpoint_is_rejected(string text)
        {
            Assert.NotNull(SnmpEndpoint.TryParse(text, out _));
            Assert.Throws<ArgumentException>(() => SnmpProtocolDriver.ParseEndpoint(text));
        }

        [Theory]
        [InlineData("1.3.6.1.2.1.1.5.0", "1.3.6.1.2.1.1.5.0")]
        [InlineData(".1.3.6.1.2.1.1.5.0", "1.3.6.1.2.1.1.5.0")]
        [InlineData("./1.3.6.1.2.1.1.5.0", "1.3.6.1.2.1.1.5.0")]
        [InlineData(" /1.3.06.1 ", "1.3.6.1")]
        public void An_oid_is_normalized(string text, string expected)
        {
            Assert.Null(SnmpOid.TryNormalize(text, out string oid));
            Assert.Equal(expected, oid);
        }

        [Theory]
        [InlineData("")]
        [InlineData("1")]
        [InlineData("1.3.x.1")]
        [InlineData("3.1.2")]
        [InlineData("1..3")]
        [InlineData("1.3.-6")]
        public void An_invalid_oid_is_rejected(string text)
        {
            Assert.NotNull(SnmpOid.TryNormalize(text, out _));
        }

        [Fact]
        public void A_form_resolves_to_the_oid_and_the_syntax()
        {
            SnmpForm form = Form(new JObject { ["href"] = "1.3.6.1.2.1.1.3.0", ["type"] = "xsd:duration", ["snmpv:type"] = "TimeTicks" });

            Assert.Null(form.Resolve(SnmpEndpoint.Parse("snmp://10.0.0.1"), out SnmpTagAddress address));
            Assert.Equal("1.3.6.1.2.1.1.3.0;TimeTicks", address.ToString());
            Assert.Equal(TypeString.Duration, form.EffectiveType);

            SnmpTagAddress parsed = SnmpTagAddress.Parse(address.ToString());
            Assert.Equal("1.3.6.1.2.1.1.3.0", parsed.Oid);
            Assert.Equal(SnmpType.TimeTicks, parsed.Syntax);
        }

        [Fact]
        public void The_type_of_a_form_defaults_from_its_syntax()
        {
            Assert.Equal(TypeString.UnsignedInt, Form(new JObject { ["href"] = "1.3.6.1.2.1.2.2.1.10.1", ["snmpv:type"] = "Counter32" }).EffectiveType);
            Assert.Equal(TypeString.UnsignedLong, Form(new JObject { ["href"] = "1.3.6.1.2.1.31.1.1.1.6.1", ["snmpv:type"] = "Counter64" }).EffectiveType);
            Assert.Equal(TypeString.Integer, Form(new JObject { ["href"] = "1.3.6.1.2.1.1.7.0", ["snmpv:type"] = "INTEGER" }).EffectiveType);
            Assert.Equal(TypeString.String, Form(new JObject { ["href"] = "1.3.6.1.2.1.1.5.0" }).EffectiveType);
        }

        [Fact]
        public void An_absolute_href_must_address_the_agent_of_the_thing()
        {
            SnmpEndpoint agent = SnmpEndpoint.Parse("snmp://10.0.0.1:161");

            Assert.Null(Form(new JObject { ["href"] = "snmp://10.0.0.1/1.3.6.1.2.1.1.5.0" }).Resolve(agent, out SnmpTagAddress address));
            Assert.Equal("1.3.6.1.2.1.1.5.0", address.Oid);

            Assert.Contains("10.0.0.2", Form(new JObject { ["href"] = "snmp://10.0.0.2/1.3.6.1.2.1.1.5.0" }).Resolve(agent, out _), StringComparison.Ordinal);
            Assert.NotNull(Form(new JObject { ["href"] = "snmp://10.0.0.1" }).Resolve(agent, out _));
        }

        [Theory]
        [InlineData("{ \"href\": \"1.3.6.1.2.1.2.2.1.10.1\", \"op\": [\"writeproperty\"], \"snmpv:type\": \"Counter32\" }", "read-only")]
        [InlineData("{ \"href\": \"1.3.6.1.2.1.1.5.0\", \"type\": \"xsd:boolean\", \"snmpv:type\": \"OctetString\" }", "xsd:boolean")]
        [InlineData("{ \"href\": \"1.3.6.1.2.1.1.3.0\", \"type\": \"xsd:dateTime\", \"snmpv:type\": \"TimeTicks\" }", "xsd:dateTime")]
        [InlineData("{ \"href\": \"1.3.6.1.2.1.1.5.0\", \"snmpv:type\": \"Bits\" }", "Unknown")]
        [InlineData("{ \"href\": \"1.3.6.1.2.1.1.5.0\", \"type\": \"xsd:timedCommand\" }", "timedCommand")]
        [InlineData("{ \"href\": \"1.3.6.1.4.1.1.1.0\", \"op\": [\"writeproperty\"], \"snmpv:type\": \"Opaque\" }", "Opaque")]
        [InlineData("{ \"href\": \"1.3.6.1.2.1.1.5.0\", \"pollingTime\": -1 }", "pollingTime")]
        [InlineData("{ \"op\": [\"readproperty\"] }", "href")]
        public void A_form_that_breaks_a_rule_of_the_binding_is_rejected(string json, string problem)
        {
            Assert.Contains(problem, Form(JObject.Parse(json)).Resolve(null, out _), StringComparison.Ordinal);
        }

        [Fact]
        public void Settings_need_a_user_and_passphrases_of_eight_characters()
        {
            Assert.Contains("SNMP_USERNAME", new SnmpSettings().Validate(), StringComparison.Ordinal);
            Assert.Null(new SnmpSettings { UserName = "u" }.Validate());
            Assert.Contains("SNMP_AUTH_PASSWORD", new SnmpSettings { UserName = "u", AuthProtocol = SnmpAuthProtocol.SHA256, AuthPassword = "short" }.Validate(), StringComparison.Ordinal);
            Assert.Contains("SNMP_PRIV_PASSWORD", new SnmpSettings { UserName = "u", AuthProtocol = SnmpAuthProtocol.SHA256, AuthPassword = "long enough", PrivProtocol = SnmpPrivProtocol.AES128 }.Validate(), StringComparison.Ordinal);
            Assert.Contains("requires authentication", new SnmpSettings { UserName = "u", PrivProtocol = SnmpPrivProtocol.AES128, PrivPassword = "long enough" }.Validate(), StringComparison.Ordinal);
            Assert.Equal("authPriv", SnmpTestAgent.Settings().SecurityLevel);
        }

        [Theory]
        [InlineData("SHA-256", SnmpAuthProtocol.SHA256)]
        [InlineData("usmHMAC192SHA256", SnmpAuthProtocol.SHA256)]
        [InlineData("sha", SnmpAuthProtocol.SHA1)]
        [InlineData("MD5", SnmpAuthProtocol.MD5)]
        [InlineData("none", SnmpAuthProtocol.None)]
        public void Authentication_protocols_have_their_common_names(string text, SnmpAuthProtocol expected)
        {
            Assert.Equal(expected, SnmpSettings.ParseAuthProtocol(text));
        }

        [Theory]
        [InlineData("AES", SnmpPrivProtocol.AES128)]
        [InlineData("aes-256", SnmpPrivProtocol.AES256)]
        [InlineData("3DES", SnmpPrivProtocol.TripleDES)]
        [InlineData("DES", SnmpPrivProtocol.DES)]
        public void Privacy_protocols_have_their_common_names(string text, SnmpPrivProtocol expected)
        {
            Assert.Equal(expected, SnmpSettings.ParsePrivProtocol(text));
        }

        [Fact]
        public void Unknown_protocols_are_rejected()
        {
            Assert.Throws<ArgumentException>(() => SnmpSettings.ParseAuthProtocol("rot13"));
            Assert.Throws<ArgumentException>(() => SnmpSettings.ParsePrivProtocol("rot13"));
        }

        [Theory]
        [InlineData(SnmpAuthProtocol.MD5, SnmpPrivProtocol.DES)]
        [InlineData(SnmpAuthProtocol.SHA1, SnmpPrivProtocol.TripleDES)]
        [InlineData(SnmpAuthProtocol.SHA384, SnmpPrivProtocol.AES192)]
        [InlineData(SnmpAuthProtocol.SHA512, SnmpPrivProtocol.AES256)]
        [InlineData(SnmpAuthProtocol.SHA256, SnmpPrivProtocol.None)]
        [InlineData(SnmpAuthProtocol.None, SnmpPrivProtocol.None)]
        public void Every_protocol_combination_has_a_privacy_provider(SnmpAuthProtocol auth, SnmpPrivProtocol priv)
        {
            SnmpSettings settings = new() { UserName = "u", AuthProtocol = auth, AuthPassword = "password1", PrivProtocol = priv, PrivPassword = "password2" };

            Assert.NotNull(settings.CreatePrivacyProvider());
        }

        [Fact]
        public void Values_are_decoded_to_the_type_of_the_form()
        {
            Assert.Equal("eth0", SnmpValueCodec.Decode(new OctetString("eth0"), "String"));
            Assert.Equal("00 1A FF", SnmpValueCodec.Decode(new OctetString(new byte[] { 0x00, 0x1A, 0xFF }), "String"));
            Assert.Equal(true, SnmpValueCodec.Decode(new Integer32(1), "Boolean"));
            Assert.Equal(false, SnmpValueCodec.Decode(new Integer32(2), "Boolean"));
            Assert.Throws<FormatException>(() => SnmpValueCodec.Decode(new Integer32(3), "Boolean"));
            Assert.Equal("PT20M34.56S", SnmpValueCodec.Decode(new TimeTicks(123456), "Duration"));
            Assert.Equal(123456u, SnmpValueCodec.Decode(new TimeTicks(123456), "UnsignedInt"));
            Assert.Equal(4000000000u, SnmpValueCodec.Decode(new Counter32(4000000000), "UnsignedInt"));
            Assert.Equal(ulong.MaxValue, SnmpValueCodec.Decode(new Counter64(ulong.MaxValue), "UnsignedLong"));
            Assert.Equal(42.5f, SnmpValueCodec.Decode(new OctetString("42.5"), "Float"));
            Assert.Equal(-7, SnmpValueCodec.Decode(new Integer32(-7), "Integer"));
            Assert.Equal("1.3.6.1.4.1.8072", SnmpValueCodec.Decode(new ObjectIdentifier("1.3.6.1.4.1.8072"), "String"));
            Assert.Equal("10.0.0.1", SnmpValueCodec.Decode(new IP("10.0.0.1"), "String"));
            Assert.Throws<OverflowException>(() => SnmpValueCodec.Decode(new Integer32(-1), "UnsignedInt"));
            Assert.Throws<SnmpVariableException>(() => SnmpValueCodec.Decode(new NoSuchObject(), "String"));
            Assert.Throws<SnmpVariableException>(() => SnmpValueCodec.Decode(new NoSuchInstance(), "String"));
            Assert.Null(SnmpValueCodec.Decode(new Null(), "String"));
        }

        [Fact]
        public void Date_and_time_values_round_trip_in_utc()
        {
            DateTime when = new(2024, 5, 17, 13, 45, 12, 300, DateTimeKind.Utc);
            byte[] raw = SnmpValueCodec.EncodeDateAndTime(when);

            Assert.Equal(11, raw.Length);
            Assert.Equal(when, SnmpValueCodec.Decode(new OctetString(raw), "DateTime"));

            // 2024-05-17 15:45:12.3 +02:00 is 13:45:12.3 UTC
            byte[] local = [0x07, 0xE8, 5, 17, 15, 45, 12, 3, (byte)'+', 2, 0];
            Assert.Equal(when, SnmpValueCodec.DecodeDateAndTime(local));
            Assert.Throws<FormatException>(() => SnmpValueCodec.DecodeDateAndTime([1, 2, 3]));
        }

        [Fact]
        public void Values_are_encoded_in_the_syntax_of_the_variable()
        {
            Assert.Equal(new Integer32(1), SnmpValueCodec.Encode(true, SnmpType.Integer32, "Boolean"));
            Assert.Equal(new Integer32(2), SnmpValueCodec.Encode("false", SnmpType.Integer32, "Boolean"));
            Assert.Equal(new Integer32(5), SnmpValueCodec.Encode(5.0, SnmpType.Integer32, "Integer"));
            Assert.Equal(new Gauge32(7), SnmpValueCodec.Encode("7", SnmpType.Gauge32, "UnsignedInt"));
            Assert.Equal(new TimeTicks(6000), SnmpValueCodec.Encode("PT1M", SnmpType.TimeTicks, "Duration"));
            Assert.Equal(new OctetString("Lab"), SnmpValueCodec.Encode("Lab", SnmpType.OctetString, "String"));
            Assert.Equal(new ObjectIdentifier("1.3.6.1"), SnmpValueCodec.Encode(".1.3.6.1", SnmpType.ObjectIdentifier, "String"));
            Assert.Equal(new byte[] { 10, 0, 0, 2 }, Assert.IsType<IP>(SnmpValueCodec.Encode("10.0.0.2", SnmpType.IPAddress, "String")).GetRaw());
            Assert.Equal(11, ((OctetString)SnmpValueCodec.Encode("2024-05-17T13:45:12Z", SnmpType.OctetString, "DateTime")).GetRaw().Length);
            Assert.Throws<NotSupportedException>(() => SnmpValueCodec.Encode("00", SnmpType.Opaque, "String"));
            Assert.Throws<OverflowException>(() => SnmpValueCodec.Encode(-1, SnmpType.Counter32, "UnsignedInt"));
        }

        private static SnmpForm Form(JObject json) => SnmpForm.FromObject(json);
    }

    /// <summary>The SNMP asset and driver against an in-process SNMPv3 agent.</summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public partial class SnmpAssetTests
    {
        [Fact]
        public async Task Engine_id_is_available_after_discovery()
        {
            using SnmpTestAgent agent = new();
            using SnmpV3Client client = new(agent.Endpoint, SnmpTestAgent.Settings());

            Assert.Null(client.EngineId);
            await client.DiscoverAsync();
            Assert.False(string.IsNullOrEmpty(client.EngineId));
        }

        [Fact]
        public async Task Connecting_discovers_the_engine_and_checks_the_credentials()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            Assert.True(asset.IsConnected);
            Assert.Equal(agent.BaseUri, asset.GetRemoteEndpoint());
            Assert.Equal(1, agent.DiscoveryCount);
            Assert.Equal(1, agent.RequestCount);
        }

        [Fact]
        public async Task An_unknown_user_leaves_the_asset_disconnected()
        {
            using SnmpTestAgent agent = new();
            SnmpSettings settings = SnmpTestAgent.Settings();
            settings.UserName = "intruder";
            await using SnmpAsset asset = new(settings);

            await asset.ConnectAsync("127.0.0.1", agent.Endpoint.Port);

            Assert.False(asset.IsConnected);
            Assert.Contains("intruder", asset.LastError, StringComparison.Ordinal);
            Assert.Contains("unknown", asset.LastError, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task A_wrong_privacy_passphrase_leaves_the_asset_disconnected()
        {
            using SnmpTestAgent agent = new();
            SnmpSettings settings = SnmpTestAgent.Settings();
            settings.PrivPassword = "wrongpassword";
            await using SnmpAsset asset = new(settings);

            await asset.ConnectAsync("127.0.0.1", agent.Endpoint.Port);

            Assert.False(asset.IsConnected);
            Assert.NotNull(asset.LastError);
        }

        [Fact]
        public async Task A_silent_agent_times_out()
        {
            using SnmpTestAgent agent = new() { Silent = true };
            await using SnmpAsset asset = new(SnmpTestAgent.Settings(timeout: 200, retries: 1));

            await asset.ConnectAsync("127.0.0.1", agent.Endpoint.Port);

            Assert.False(asset.IsConnected);
            Assert.Contains("did not answer", asset.LastError, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_read_converts_the_value_to_the_type_of_the_tag()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            Assert.Equal("Test SNMPv3 agent", await asset.ReadAsync(Tag("1.3.6.1.2.1.1.1.0", "String")));
            Assert.Equal("PT20M34.56S", await asset.ReadAsync(Tag("1.3.6.1.2.1.1.3.0;TimeTicks", "Duration")));
            Assert.Equal(72, await asset.ReadAsync(Tag("1.3.6.1.2.1.1.7.0", "Integer")));
            Assert.Equal(1000u, await asset.ReadAsync(Tag("1.3.6.1.2.1.2.2.1.10.1;Counter32", "UnsignedInt")));
            Assert.Equal(2000f, await asset.ReadAsync(Tag("1.3.6.1.2.1.2.2.1.16.1", "Float")));
            Assert.Equal(true, await asset.ReadAsync(Tag("1.3.6.1.2.1.2.2.1.8.1", "Boolean")));
        }

        [Fact]
        public async Task Reading_a_missing_variable_fails()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            SnmpVariableException ex = await Assert.ThrowsAsync<SnmpVariableException>(() => asset.ReadAsync(Tag("1.3.6.1.2.1.1.99.0", "String")));

            Assert.Equal(SnmpType.NoSuchObject, ex.Exception);
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task A_batch_read_sends_up_to_max_var_binds_per_request_and_reports_each_tag()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent, SnmpTestAgent.Settings(maxVarBinds: 2));
            int before = agent.RequestCount;

            IReadOnlyList<AssetTagResult> results = await ((IBatchAsset)asset).ReadManyAsync(
            [
                Tag("1.3.6.1.2.1.1.5.0", "String"),
                Tag("1.3.6.1.2.1.1.99.0", "String"),
                Tag("not an oid", "String"),
                Tag("1.3.6.1.2.1.1.7.0", "Integer"),
                Tag("1.3.6.1.2.1.1.1.0", "Boolean"),
                Tag("1.3.6.1.2.1.2.2.1.10.1", "UnsignedInt")
            ]);

            Assert.Equal(3, agent.RequestCount - before);
            Assert.Equal("agent-1", results[0].Value);
            Assert.IsType<SnmpVariableException>(results[1].Error);
            Assert.IsType<ArgumentException>(results[2].Error);
            Assert.Equal(72, results[3].Value);
            Assert.IsType<FormatException>(results[4].Error);
            Assert.Equal(1000u, results[5].Value);
        }

        [Fact]
        public async Task A_batch_read_the_agent_finds_too_big_is_read_variable_by_variable()
        {
            using SnmpTestAgent agent = new() { MaxVarBinds = 1 };
            await using SnmpAsset asset = await ConnectAsync(agent);

            IReadOnlyList<AssetTagResult> results = await ((IBatchAsset)asset).ReadManyAsync(
            [
                Tag("1.3.6.1.2.1.1.5.0", "String"),
                Tag("1.3.6.1.2.1.1.6.0", "String")
            ]);

            Assert.Equal(["agent-1", "Lab"], results.Select(r => r.Value));
        }

        [Fact]
        public async Task A_write_uses_the_syntax_of_the_variable()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            await asset.WriteAsync(Tag("1.3.6.1.2.1.1.5.0", "String"), "renamed");
            await asset.WriteAsync(Tag("1.3.6.1.2.1.2.2.1.7.1;Integer32", "Integer"), 2);

            Assert.Equal(new OctetString("renamed"), agent.Get("1.3.6.1.2.1.1.5.0"));
            Assert.Equal(new Integer32(2), agent.Get("1.3.6.1.2.1.2.2.1.7.1"));
        }

        [Fact]
        public async Task Writing_a_read_only_variable_fails_with_its_error_status()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            SnmpErrorStatusException ex = await Assert.ThrowsAsync<SnmpErrorStatusException>(() => asset.WriteAsync(Tag("1.3.6.1.2.1.1.1.0;OctetString", "String"), "x"));

            Assert.Equal(ErrorCode.NotWritable, ex.Status);
            Assert.Equal(1, ex.Index);
        }

        [Fact]
        public async Task A_batch_write_that_fails_is_retried_variable_by_variable()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            IReadOnlyList<AssetTagResult> results = await ((IBatchAsset)asset).WriteManyAsync(
                [Tag("1.3.6.1.2.1.1.5.0;OctetString", "String"), Tag("1.3.6.1.2.1.1.1.0;OctetString", "String"), Tag("1.3.6.1.2.1.1.6.0;OctetString", "String")],
                ["n", "d", "l"]);

            Assert.True(results[0].IsSuccess);
            Assert.IsType<SnmpErrorStatusException>(results[1].Error);
            Assert.True(results[2].IsSuccess);
            Assert.Equal(new OctetString("n"), agent.Get("1.3.6.1.2.1.1.5.0"));
            Assert.Equal(new OctetString("Test SNMPv3 agent"), agent.Get("1.3.6.1.2.1.1.1.0"));
            Assert.Equal(new OctetString("l"), agent.Get("1.3.6.1.2.1.1.6.0"));
        }

        [Fact]
        public async Task A_batch_write_sends_one_set_when_it_succeeds()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);

            IReadOnlyList<AssetTagResult> results = await ((IBatchAsset)asset).WriteManyAsync(
                [Tag("1.3.6.1.2.1.1.5.0;OctetString", "String"), Tag("1.3.6.1.2.1.1.6.0;OctetString", "String"), Tag("1.3.6.1.2.1.1.4.0;OctetString", "String")],
                ["n", "l", null]);

            Assert.True(results[0].IsSuccess);
            Assert.True(results[1].IsSuccess);
            Assert.IsType<ArgumentNullException>(results[2].Error);
            Assert.Equal(1, agent.SetCount);
        }

        [Fact]
        public async Task A_not_in_time_window_report_rediscovers_the_engine_and_retries()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);
            agent.ReportNotInTimeWindow(1);

            Assert.Equal("agent-1", await asset.ReadAsync(Tag("1.3.6.1.2.1.1.5.0", "String")));
            Assert.Equal(2, agent.DiscoveryCount);
        }

        [Fact]
        public async Task Repeated_not_in_time_window_reports_fail_and_disconnect()
        {
            using SnmpTestAgent agent = new();
            await using SnmpAsset asset = await ConnectAsync(agent);
            agent.ReportNotInTimeWindow(2);

            await Assert.ThrowsAsync<SnmpSecurityException>(() => asset.ReadAsync(Tag("1.3.6.1.2.1.1.5.0", "String")));
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task An_action_sets_its_variable_to_the_input_or_its_value()
        {
            using SnmpTestAgent agent = new();
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(File.ReadAllText(FindSample()));
            td.Base = agent.BaseUri;
            td.AdditionalData.Clear();

            using EnvScope user = new(SnmpSettings.UserNameVariable, SnmpTestAgent.UserName);
            using EnvScope auth = new(SnmpSettings.AuthProtocolVariable, "SHA256");
            using EnvScope authPassword = new(SnmpSettings.AuthPasswordVariable, SnmpTestAgent.AuthPassword);
            using EnvScope priv = new(SnmpSettings.PrivProtocolVariable, null);
            using EnvScope privPassword = new(SnmpSettings.PrivPasswordVariable, SnmpTestAgent.PrivPassword);

            AssetConnection connection = await new SnmpProtocolDriver().CreateAndConnectAssetAsync(td);
            await using IAsset asset = connection.Asset;
            Assert.True(asset.IsConnected);

            AssetActionResult result = await asset.ExecuteActionAsync(Method("DisableInterface1"), []);
            Assert.True(result.IsSuccess, result.Status);
            Assert.Equal(new Integer32(2), agent.Get("1.3.6.1.2.1.2.2.1.7.1"));

            result = await asset.ExecuteActionAsync(Method("DisableInterface1"), [3]);
            Assert.True(result.IsSuccess, result.Status);
            Assert.Equal(new Integer32(3), agent.Get("1.3.6.1.2.1.2.2.1.7.1"));

            Assert.False((await asset.ExecuteActionAsync(Method("Missing"), [])).IsSuccess);
        }

        [Fact]
        public async Task Browsing_generates_a_thing_description_the_driver_accepts()
        {
            using SnmpTestAgent agent = new();
            using EnvScope user = new(SnmpSettings.UserNameVariable, SnmpTestAgent.UserName);
            using EnvScope auth = new(SnmpSettings.AuthProtocolVariable, "SHA256");
            using EnvScope authPassword = new(SnmpSettings.AuthPasswordVariable, SnmpTestAgent.AuthPassword);
            using EnvScope priv = new(SnmpSettings.PrivProtocolVariable, "AES");
            using EnvScope privPassword = new(SnmpSettings.PrivPasswordVariable, SnmpTestAgent.PrivPassword);
            SnmpProtocolDriver driver = new();

            ThingDescription td = await driver.BrowseAndGenerateTDAsync("agent-1", agent.BaseUri);

            Assert.Equal(agent.BaseUri, td.Base);
            Assert.Equal(["sysDescr", "sysObjectID", "sysUpTime", "sysContact", "sysName", "sysLocation", "sysServices", "ifDescr_1", "ifOperStatus_1", "ifInOctets_1", "ifOutOctets_1"], td.Properties.Keys);
            Assert.False(td.Properties["sysName"].ReadOnly);
            Assert.True(td.Properties["ifInOctets_1"].ReadOnly);
            Assert.Equal(TypeEnum.Integer, td.Properties["ifInOctets_1"].Type);
            Assert.Equal(SnmpTestAgent.UserName, td.AdditionalData[SnmpBinding.UserNameTerm]);
            Assert.DoesNotContain(td.AdditionalData.Keys, k => k.Contains("password", StringComparison.OrdinalIgnoreCase));

            // the generated Thing Description survives serialization and every form is valid
            ThingDescription reloaded = JsonConvert.DeserializeObject<ThingDescription>(JsonConvert.SerializeObject(td));
            AssetTag upTime = driver.CreateTag(reloaded, reloaded.Properties["sysUpTime"].Forms[0], "a", 1, "sysUpTime", null, null);
            Assert.Equal("1.3.6.1.2.1.1.3.0;TimeTicks", upTime.Address);
            Assert.Equal("Duration", upTime.Type);

            AssetConnection connection = await driver.CreateAndConnectAssetAsync(reloaded);
            await using IAsset asset = connection.Asset;
            foreach (KeyValuePair<string, Property> property in reloaded.Properties)
            {
                AssetTag tag = driver.CreateTag(reloaded, property.Value.Forms[0], "a", 1, property.Key, null, null);
                Assert.NotNull(await asset.ReadAsync(tag));
            }
        }

        [Fact]
        public async Task Browsing_an_endpoint_with_an_oid_walks_its_subtree()
        {
            using SnmpTestAgent agent = new();
            agent.Set("1.3.6.1.4.1.9999.1.0", new Gauge32(5));
            agent.Set("1.3.6.1.4.1.9999.2.0", new Counter64(6));
            agent.Set("1.3.6.1.4.1.9998.1.0", new Gauge32(7));
            using EnvScope user = new(SnmpSettings.UserNameVariable, SnmpTestAgent.UserName);
            using EnvScope auth = new(SnmpSettings.AuthProtocolVariable, "SHA256");
            using EnvScope authPassword = new(SnmpSettings.AuthPasswordVariable, SnmpTestAgent.AuthPassword);
            using EnvScope priv = new(SnmpSettings.PrivProtocolVariable, "AES");
            using EnvScope privPassword = new(SnmpSettings.PrivPasswordVariable, SnmpTestAgent.PrivPassword);

            ThingDescription td = await new SnmpProtocolDriver().BrowseAndGenerateTDAsync("agent-1", agent.BaseUri + "/1.3.6.1.4.1.9999");

            Assert.Equal(["oid_1_3_6_1_4_1_9999_1_0", "oid_1_3_6_1_4_1_9999_2_0"], td.Properties.Keys);
            Assert.Null(td.Properties["oid_1_3_6_1_4_1_9999_1_0"].OpcUaType);
            Assert.Equal(Property.UInt64MapToType, td.Properties["oid_1_3_6_1_4_1_9999_2_0"].OpcUaType);
            Assert.Equal(agent.BaseUri, td.Base);
        }

        [Fact]
        public async Task Discovery_finds_the_agents_that_answer_an_engine_discovery()
        {
            using SnmpTestAgent agent = new();

            IReadOnlyList<string> agents = await SnmpProtocolDriver.DiscoverAsync([agent.Endpoint], TimeSpan.FromSeconds(1), default);

            Assert.Equal([agent.BaseUri], agents);
        }

        [Fact]
        public void Credentials_come_from_the_environment_and_never_from_the_thing_description()
        {
            using EnvScope user = new(SnmpSettings.UserNameVariable, "envuser");
            using EnvScope auth = new(SnmpSettings.AuthProtocolVariable, null);
            using EnvScope authPassword = new(SnmpSettings.AuthPasswordVariable, "authpassword");
            using EnvScope priv = new(SnmpSettings.PrivProtocolVariable, null);
            using EnvScope privPassword = new(SnmpSettings.PrivPasswordVariable, "privpassword");
            using EnvScope context = new(SnmpSettings.ContextNameVariable, null);

            SnmpSettings fromEnvironment = SnmpSettings.FromEnvironment();
            Assert.Equal("envuser", fromEnvironment.UserName);
            Assert.Equal(SnmpAuthProtocol.SHA1, fromEnvironment.AuthProtocol);
            Assert.Equal(SnmpPrivProtocol.AES128, fromEnvironment.PrivProtocol);

            ThingDescription td = new()
            {
                AdditionalData = new Dictionary<string, object>
                {
                    [SnmpBinding.UserNameTerm] = "tduser",
                    [SnmpBinding.AuthProtocolTerm] = "SHA512",
                    [SnmpBinding.PrivProtocolTerm] = "AES256",
                    [SnmpBinding.ContextNameTerm] = "bridge1",
                    [SnmpBinding.TimeoutTerm] = 1500L,
                    [SnmpBinding.MaxVarBindsTerm] = "10"
                }
            };
            SnmpSettings fromTd = SnmpSettings.FromThingDescription(td);
            Assert.Equal("tduser", fromTd.UserName);
            Assert.Equal(SnmpAuthProtocol.SHA512, fromTd.AuthProtocol);
            Assert.Equal(SnmpPrivProtocol.AES256, fromTd.PrivProtocol);
            Assert.Equal("bridge1", fromTd.ContextName);
            Assert.Equal(1500, fromTd.Timeout);
            Assert.Equal(10, fromTd.MaxVarBinds);
            Assert.Equal("authpassword", fromTd.AuthPassword);

            td.AdditionalData["snmpv:authPassword"] = "leaked!!";
            Assert.Contains("must not contain", Assert.Throws<ArgumentException>(() => SnmpSettings.FromThingDescription(td)).Message, StringComparison.Ordinal);

            td.AdditionalData.Remove("snmpv:authPassword");
            td.AdditionalData[SnmpBinding.RetriesTerm] = "eleven";
            Assert.Throws<ArgumentException>(() => SnmpSettings.FromThingDescription(td));
        }

        [Fact]
        public void The_sample_thing_description_is_valid()
        {
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(File.ReadAllText(FindSample()));
            SnmpProtocolDriver driver = new();

            foreach (KeyValuePair<string, Property> property in td.Properties)
            {
                AssetTag tag = driver.CreateTag(td, property.Value.Forms[0], "a", 1, property.Key, null, null);
                Assert.StartsWith("1.3.6.1.2.1.", tag.Address, StringComparison.Ordinal);
            }

            IReadOnlyDictionary<string, SnmpAction> actions = SnmpProtocolDriver.CreateActions(td, SnmpEndpoint.Parse(td.Base));
            Assert.Equal(2L, ((JValue)actions["DisableInterface1"].Value).Value);
        }

        [Fact]
        public void A_tag_rejects_writeproperty_on_a_read_only_property()
        {
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(File.ReadAllText(FindSample()));
            JObject form = JObject.FromObject(td.Properties["sysDescr"].Forms[0]);
            form["op"] = new JArray("readproperty", "writeproperty");

            ArgumentException ex = Assert.Throws<ArgumentException>(() => new SnmpProtocolDriver().CreateTag(td, form, "a", 1, "sysDescr", null, null));

            Assert.Contains("readOnly", ex.Message, StringComparison.Ordinal);
        }

        private static async Task<SnmpAsset> ConnectAsync(SnmpTestAgent agent, SnmpSettings settings = null)
        {
            SnmpAsset asset = new(settings ?? SnmpTestAgent.Settings());
            await asset.ConnectAsync("127.0.0.1", agent.Endpoint.Port);
            Assert.True(asset.IsConnected, asset.LastError);
            return asset;
        }

        private static AssetTag Tag(string address, string type) => new() { Name = "tag", Address = address, Type = type };

        private static MethodState Method(string name) => new(null) { BrowseName = new QualifiedName(name) };

        private static string FindSample()
        {
            DirectoryInfo directory = new(AppContext.BaseDirectory);
            while (directory != null)
            {
                string candidate = Path.Combine(directory.FullName, "Samples", "SNMPv3_Device.td.jsonld");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new FileNotFoundException("Could not locate Samples/SNMPv3_Device.td.jsonld.");
        }

        private sealed class EnvScope : IDisposable
        {
            private readonly string _name;
            private readonly string _previous;

            public EnvScope(string name, string value)
            {
                _name = name;
                _previous = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }

            public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
        }
    }
}
