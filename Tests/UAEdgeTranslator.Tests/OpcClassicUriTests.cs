namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using System;
    using Xunit;

    /// <summary>
    /// The server URIs and Form targets of the W3C WoT OPC DA, OPC A&amp;E and OPC HDA bindings: the host is
    /// localhost, the server URI ends with '/', and the item ID is the single percent-decoded segment after it.
    /// </summary>
    public sealed class OpcClassicUriTests
    {
        private static OpcClassicServer Parse(string uri, string scheme = "opcda", string legacyScheme = null)
        {
            string problem = OpcClassicUri.TryParseServer(uri, scheme, legacyScheme, out OpcClassicServer server);
            Assert.True(problem == null, problem);
            return server;
        }

        [Theory]
        [InlineData("opcda://localhost/Matrikon.OPC.Simulation.1/", "opcda")]
        [InlineData("opcae://localhost/Matrikon.OPC.Simulation.1/", "opcae")]
        [InlineData("opchda://localhost/Vendor.OPCHDAServer.1/", "opchda")]
        [InlineData("OPCHDA://LOCALHOST/Vendor.OPCHDAServer.1/", "opchda")]
        public void A_server_uri_of_each_binding_names_the_server_by_ProgID(string uri, string scheme)
        {
            OpcClassicServer server = Parse(uri, scheme);

            Assert.False(server.IsLegacy);
            Assert.Null(server.Clsid);
            Assert.Equal(scheme, server.Scheme);
            Assert.Equal(uri.Substring(uri.IndexOf("//localhost/", StringComparison.OrdinalIgnoreCase) + 12).TrimEnd('/'), server.ServerId);
            Assert.Equal($"{scheme}://localhost/{server.ServerId}/", server.Uri);
            Assert.Equal($"{scheme}://localhost/{server.ServerId}", server.ClassicUrl);
        }

        [Theory]
        [InlineData("opchda://localhost/{6b29fc40-ca47-1067-b31d-00dd010662da}/")]
        [InlineData("opchda://localhost/6B29FC40-CA47-1067-B31D-00DD010662DA/")]
        public void A_server_uri_may_name_the_server_by_CLSID_which_is_normalized(string uri)
        {
            OpcClassicServer server = Parse(uri, "opchda");

            Assert.Equal(new Guid("6b29fc40-ca47-1067-b31d-00dd010662da"), server.Clsid);
            Assert.Equal("opchda://localhost/6B29FC40-CA47-1067-B31D-00DD010662DA/", server.Uri);
        }

        [Theory]
        [InlineData("opcda://localhost/Matrikon.OPC.Simulation.1", "must end with '/'")]
        [InlineData("opcda://127.0.0.1/Matrikon.OPC.Simulation.1/", "must be localhost")]
        [InlineData("opcda://plant-pc/Matrikon.OPC.Simulation.1/", "must be localhost")]
        [InlineData("opcda://user@localhost/Matrikon.OPC.Simulation.1/", "user information")]
        [InlineData("opcda://localhost/Matrikon.OPC.Simulation.1/?x=1", "query or fragment")]
        [InlineData("opcda://localhost/Matrikon.OPC.Simulation.1/Random.Int4", "without an item ID")]
        [InlineData("opcda://localhost/", "does not name a server")]
        [InlineData("opcda://localhost/1Bad.ProgID/", "neither a ProgID")]
        [InlineData("opcae://localhost/Matrikon.OPC.Simulation.1/", "does not use the opcda scheme")]
        [InlineData("localhost/Matrikon.OPC.Simulation.1/", "not an absolute")]
        public void A_server_uri_that_breaks_a_rule_of_the_binding_is_rejected(string uri, string reason)
        {
            string problem = OpcClassicUri.TryParseServer(uri, "opcda", "opc.da", out OpcClassicServer server);

            Assert.Null(server);
            Assert.NotNull(problem);
            Assert.Contains(reason, problem, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("opc.da://localhost/Matrikon.OPC.Simulation.1", "opcda", "opc.da")]
        [InlineData("opc.da://127.0.0.1/Matrikon.OPC.Simulation.1", "opcda", "opc.da")]
        [InlineData("opc.ae://localhost/Matrikon.OPC.Simulation.1/", "opcae", "opc.ae")]
        public void A_legacy_uri_written_before_the_binding_is_still_accepted(string uri, string scheme, string legacyScheme)
        {
            OpcClassicServer server = Parse(uri, scheme, legacyScheme);

            Assert.True(server.IsLegacy);
            Assert.Equal($"{scheme}://localhost/Matrikon.OPC.Simulation.1/", server.Uri);
        }

        [Fact]
        public void The_HDA_binding_has_no_legacy_scheme()
        {
            Assert.NotNull(OpcClassicUri.TryParseServer("opc.hda://localhost/Vendor.OPCHDAServer.1/", "opchda", null, out _));
        }

        [Theory]
        [InlineData("Plant1.Unit3.FlowRate", "Plant1.Unit3.FlowRate")]
        [InlineData("./Plant1.Unit3.FlowRate", "Plant1.Unit3.FlowRate")]
        [InlineData("Write%20Only.Int4", "Write Only.Int4")]
        [InlineData("Reactor%2FTemperature", "Reactor/Temperature")]
        [InlineData("./ns=2:Tank", "ns=2:Tank")]
        [InlineData("ns=2%3ATank", "ns=2:Tank")]
        [InlineData("%23MonitorACLFile", "#MonitorACLFile")]
        [InlineData("%2E%2E", "..")]
        [InlineData("opchda://localhost/Vendor.OPCHDAServer.1/Plant1.Unit3.FlowRate", "Plant1.Unit3.FlowRate")]
        [InlineData("/Vendor.OPCHDAServer.1/Plant1.Unit3.FlowRate", "Plant1.Unit3.FlowRate")]
        [InlineData("./", null)]
        [InlineData("", null)]
        [InlineData("opchda://localhost/Vendor.OPCHDAServer.1/", null)]
        public void A_form_target_resolves_to_the_percent_decoded_item_id(string href, string itemId)
        {
            OpcClassicServer server = Parse("opchda://localhost/Vendor.OPCHDAServer.1/", "opchda");

            string problem = OpcClassicUri.TryResolveItem(server, href, out string resolved);

            Assert.True(problem == null, problem);
            Assert.Equal(itemId, resolved);
        }

        [Theory]
        [InlineData("Plant1/Unit3", "single path segment")]
        [InlineData("../Other.Server/x", "leaves the server URI")]
        [InlineData("//plant-pc/Vendor.OPCHDAServer.1/x", "replaces the host")]
        [InlineData("x?y", "query or fragment")]
        [InlineData("Tank:Level", "absolute URI")]
        [InlineData("opchda://localhost/Other.Server.1/x", "another server")]
        [InlineData("/Other.Server.1/x", "another server")]
        [InlineData("%ZZ", "")]
        public void A_form_target_outside_the_server_uri_is_rejected(string href, string reason)
        {
            OpcClassicServer server = Parse("opchda://localhost/Vendor.OPCHDAServer.1/", "opchda");

            string problem = OpcClassicUri.TryResolveItem(server, href, out _);

            Assert.NotNull(problem);
            Assert.Contains(reason, problem, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("Random.Int4")]
        [InlineData("Write Only.Int4")]
        [InlineData("#MonitorACLFile")]
        [InlineData("a/b?c#d%e")]
        [InlineData("ns=2:Tank:Level")]
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("Wärme.Zähler")]
        public void An_encoded_item_href_resolves_back_to_its_item_id(string itemId)
        {
            OpcClassicServer server = Parse("opcda://localhost/Matrikon.OPC.Simulation.1/");

            string href = OpcClassicUri.EncodeItemHref(itemId);
            string problem = OpcClassicUri.TryResolveItem(server, href, out string resolved);

            Assert.True(problem == null, problem);
            Assert.Equal(itemId, resolved);
        }

        [Theory]
        [InlineData("Random.Int4")]
        [InlineData("Write Only.Int4")]
        [InlineData("opc.da://localhost/Matrikon.OPC.Simulation.1/Random.Int4")]
        [InlineData("opcda://localhost/Matrikon.OPC.Simulation.1/Random.Int4")]
        public void A_legacy_href_is_the_verbatim_item_id_or_the_server_uri_followed_by_it(string href)
        {
            OpcClassicServer server = Parse("opc.da://localhost/Matrikon.OPC.Simulation.1", "opcda", "opc.da");

            Assert.Null(OpcClassicUri.TryResolveItem(server, href, out string itemId));
            Assert.EndsWith(".Int4", itemId, StringComparison.Ordinal);
        }

        [Fact]
        public void A_legacy_href_of_the_server_uri_addresses_the_server_object()
        {
            OpcClassicServer server = Parse("opc.ae://localhost/Matrikon.OPC.Simulation.1", "opcae", "opc.ae");

            Assert.Null(OpcClassicUri.TryResolveItem(server, "opc.ae://localhost/Matrikon.OPC.Simulation.1", out string itemId));
            Assert.Null(itemId);
        }

        [Fact]
        public void A_discovered_server_is_named_by_ProgID_or_else_by_CLSID()
        {
            Guid clsid = new("85584d02-ccad-4190-9584-1a72228f331b");

            Assert.Equal("opchda://localhost/SiemensOPC.CmnHDAServer.1/", OpcClassicUri.DiscoveredServerUri("opchda", "SiemensOPC.CmnHDAServer.1", clsid));
            Assert.Equal("opchda://localhost/85584D02-CCAD-4190-9584-1A72228F331B/", OpcClassicUri.DiscoveredServerUri("opchda", "Siemens OPC HDA", clsid));
            Assert.Equal("opchda://localhost/85584D02-CCAD-4190-9584-1A72228F331B/", OpcClassicUri.DiscoveredServerUri("opchda", null, clsid));
        }

        [Theory]
        [InlineData("SiemensOPC.CmnHDAServer.1/{85584D02-CCAD-4190-9584-1A72228F331B}", "opchda://localhost/SiemensOPC.CmnHDAServer.1/")]
        [InlineData("Siemens OPC HDA/{85584D02-CCAD-4190-9584-1A72228F331B}", "opchda://localhost/85584D02-CCAD-4190-9584-1A72228F331B/")]
        [InlineData("SiemensOPC.CmnHDAServer.1", "opchda://localhost/SiemensOPC.CmnHDAServer.1/")]
        [InlineData("Siemens OPC HDA", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void An_enumerated_server_path_becomes_a_server_uri(string path, string uri)
        {
            Assert.Equal(uri, OpcClassicUri.EnumeratedServerUri("opchda", path));
        }
    }
}
