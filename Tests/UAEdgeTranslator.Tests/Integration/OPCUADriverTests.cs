namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua;
    using Opc.Ua.Client;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Reflection;
    using System.Runtime.ExceptionServices;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// One translator server shared by all <see cref="OPCUADriverTests"/>, with an
    /// unsecured session to it that tests hand to the driver.
    /// </summary>
    public sealed class OPCUADriverServer : IAsyncLifetime
    {
        public OpcUaServerFixture Server { get; private set; }

        public ISession Session { get; private set; }

        /// <summary>The server as the driver expects it: opc.tcp://host:port, without a path.</summary>
        public string HostEndpoint { get; private set; }

        public async Task InitializeAsync()
        {
            Server = new OpcUaServerFixture();
            Uri endpoint = new(Server.EndpointUrl);
            HostEndpoint = $"opc.tcp://{endpoint.Host}:{endpoint.Port}";
            Session = await OpenSessionAsync().ConfigureAwait(false);
        }

        public async Task DisposeAsync()
        {
            if (Session != null)
            {
                await CloseAsync(Session).ConfigureAwait(false);
                Session = null;
            }

            if (Server != null)
            {
                await Server.DisposeAsync().ConfigureAwait(false);
                Server = null;
            }
        }

        /// <summary>
        /// The driver selects a secured endpoint, while the server only offers
        /// SecurityPolicy#None, so tests open their sessions themselves.
        /// </summary>
        public async Task<ISession> OpenSessionAsync()
        {
            EndpointDescription endpoint = await CoreClientUtils.SelectEndpointAsync(
                Server.App.ApplicationConfiguration, Server.EndpointUrl, useSecurity: false, Server.Telemetry).ConfigureAwait(false);
            ConfiguredEndpoint configured = new(null, endpoint, EndpointConfiguration.Create(Server.App.ApplicationConfiguration));
            return await new DefaultSessionFactory(Server.Telemetry).CreateAsync(
                Server.App.ApplicationConfiguration, configured, true, false, "OPC UA driver tests", 30_000, new UserIdentity(), default).ConfigureAwait(false);
        }

        public static async Task CloseAsync(ISession session)
        {
            try
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // already closed by the test
            }

            session.Dispose();
        }
    }

    /// <summary>
    /// The OPC UA driver against a real translator server, and against server responses
    /// injected through <see cref="OPCUAFakeSession"/> where a real server cannot be made
    /// to produce them.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed partial class OPCUADriverTests : IClassFixture<OPCUADriverServer>
    {
        private const string GdsEndpointVariable = "OPC_UA_GDS_ENDPOINT_URL";
        private const string UsernameVariable = "OPCUA_CLIENT_USERNAME";
        private const string PasswordVariable = "OPCUA_CLIENT_PASSWORD";
        private const string LicenseKeyVariable = "LICENSE_KEY";
        private const string LicensePath = "WoTAssetConnectionManagement.Configuration.License";
        private const string CreateAssetPath = "WoTAssetConnectionManagement.CreateAsset";
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private readonly OPCUADriverServer _server;

        public OPCUADriverTests(OPCUADriverServer server)
        {
            _server = server;
        }

        // ---------------------------------------------------------------- driver

        [Fact]
        public async Task Discovery_without_a_global_discovery_server_finds_no_servers()
        {
            string previous = Environment.GetEnvironmentVariable(GdsEndpointVariable);
            Environment.SetEnvironmentVariable(GdsEndpointVariable, null);
            try
            {
                Assert.Empty(await new OPCUAProtocolDriver().DiscoverAsync().ConfigureAwait(false));
            }
            finally
            {
                Environment.SetEnvironmentVariable(GdsEndpointVariable, previous);
            }
        }

        [Fact]
        public async Task Discovery_through_a_global_discovery_server_lists_the_discovery_urls_of_its_servers()
        {
            string previous = Environment.GetEnvironmentVariable(GdsEndpointVariable);
            Environment.SetEnvironmentVariable(GdsEndpointVariable, _server.Server.EndpointUrl);
            try
            {
                IReadOnlyList<string> servers = await new OPCUAProtocolDriver().DiscoverAsync().ConfigureAwait(false);

                Assert.NotEmpty(servers);
                Assert.All(servers, url => Assert.StartsWith("opc.tcp://", url, StringComparison.Ordinal));
            }
            finally
            {
                Environment.SetEnvironmentVariable(GdsEndpointVariable, previous);
            }
        }

        [Theory]
        [InlineData("http://127.0.0.1:4840")]
        [InlineData("opc.tcp://127.0.0.1:")]
        [InlineData("opc.tcp://:4840")]
        [InlineData("opc.tcp://127.0.0.1:4840/UA/Server")]
        public async Task Browsing_an_endpoint_that_is_not_opc_tcp_host_and_port_is_rejected(string endpoint)
        {
            Exception ex = await Assert.ThrowsAsync<Exception>(
                () => new OPCUAProtocolDriver().BrowseAndGenerateTDAsync("asset", endpoint)).ConfigureAwait(false);

            Assert.Contains("opc.tcp://ipaddress[:port]", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("http://127.0.0.1:4840")]
        [InlineData("opc.tcp://127.0.0.1:")]
        [InlineData("opc.tcp://:4840")]
        [InlineData("opc.tcp://127.0.0.1:4840/UA/Server")]
        public async Task Connecting_an_asset_whose_base_is_not_opc_tcp_host_and_port_is_rejected(string endpoint)
        {
            ThingDescription td = new() { Base = endpoint };

            Exception ex = await Assert.ThrowsAsync<Exception>(
                () => new OPCUAProtocolDriver().CreateAndConnectAssetAsync(td)).ConfigureAwait(false);

            Assert.Contains("opc.tcp://ipaddress[:port]", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("opc.tcp://127.0.0.1", "127.0.0.1", 4840)]
        [InlineData("opc.tcp://plc/", "plc", 4840)]
        [InlineData("opc.tcp://plc:4841", "plc", 4841)]
        [InlineData("opc.tcp://plc:4841/", "plc", 4841)]
        public void An_endpoint_without_a_port_uses_the_default_opc_ua_port(string endpoint, string host, int port)
        {
            Assert.True(OPCUAProtocolDriver.TryParseEndpoint(endpoint, out string parsedHost, out int parsedPort));

            Assert.Equal((host, port), (parsedHost, parsedPort));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("opc.tcp://")]
        [InlineData("opc.tcp://plc:")]
        [InlineData("opc.tcp://plc:0")]
        [InlineData("opc.tcp://plc:65536")]
        [InlineData("opc.tcp://plc:-1")]
        [InlineData("opc.tcp:plc:4840")]
        [InlineData("opc.tcp://plc:4840/UA/Server")]
        [InlineData("http://plc:4840")]
        public void An_endpoint_in_another_format_is_not_parsed(string endpoint)
        {
            Assert.False(OPCUAProtocolDriver.TryParseEndpoint(endpoint, out string host, out int port));

            Assert.Equal((null, 0), (host, port));
        }

        [Fact]
        public async Task The_identity_of_an_endpoint_in_another_format_is_rejected()
        {
            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(
                () => new OPCUAProtocolDriver().GetAssetIdentityAsync("opc.tcp://plc:4840/UA/Server")).ConfigureAwait(false);

            Assert.Contains("default port 4840", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Browsing_a_server_without_a_secured_endpoint_generates_an_empty_td_by_default()
        {
            await WithEnvironmentAsync(async () =>
            {
                ThingDescription td = await new OPCUAProtocolDriver().BrowseAndGenerateTDAsync("browsed", _server.HostEndpoint).ConfigureAwait(false);

                Assert.Equal(_server.HostEndpoint, td.Base);
                Assert.Equal("browsed", td.Name);
                Assert.Empty(td.Properties);
                Assert.Empty(td.Actions);
            }, (OPCUAAsset.AllowUnsecureVariable, null)).ConfigureAwait(false);
        }

        [Fact]
        public void The_driver_handles_opc_tcp_assets_described_with_the_ua_binding()
        {
            OPCUAProtocolDriver driver = new();

            Assert.Equal("opc.tcp", driver.Scheme);
            Assert.False(string.IsNullOrEmpty(driver.WoTBindingUri));
        }

        [Fact]
        public async Task Browsing_a_server_that_is_not_running_generates_an_empty_td()
        {
            string endpoint = $"opc.tcp://127.0.0.1:{UnusedPort()}";

            ThingDescription td = await new OPCUAProtocolDriver().BrowseAndGenerateTDAsync("offline", endpoint).ConfigureAwait(false);

            Assert.Equal(endpoint, td.Base);
            Assert.Empty(td.Properties);
            Assert.Empty(td.Actions);
        }

        [Fact]
        public async Task Connecting_an_asset_to_a_server_without_a_secured_endpoint_is_rejected_with_a_clear_status_by_default()
        {
            await WithEnvironmentAsync(async () =>
            {
                ThingDescription td = new() { Base = _server.HostEndpoint };

                ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                    () => new OPCUAProtocolDriver().CreateAndConnectAssetAsync(td)).ConfigureAwait(false);

                Assert.Equal((StatusCode)StatusCodes.BadSecurityPolicyRejected, ex.StatusCode);
                Assert.Contains("no secured endpoint", ex.Message, StringComparison.Ordinal);
                Assert.Contains(OPCUAAsset.AllowUnsecureVariable, ex.Message, StringComparison.Ordinal);
            }, (OPCUAAsset.AllowUnsecureVariable, null)).ConfigureAwait(false);
        }

        [Fact]
        public void A_tag_is_created_from_a_generic_form()
        {
            JObject form = new() { ["href"] = "nsu=urn:asset;s=Temperature", ["type"] = "xsd:float", ["pollingTime"] = 500 };

            AssetTag tag = new OPCUAProtocolDriver().CreateTag(new ThingDescription(), form, "asset", 3, "temperature", "nsu=urn:mapped;i=5", "Value");

            Assert.Equal("temperature", tag.Name);
            Assert.Equal("nsu=urn:asset;s=Temperature", tag.Address);
            Assert.Equal(3, tag.UnitID);
            Assert.Equal("Float", tag.Type);
            Assert.Equal(500, tag.PollingInterval);
            Assert.Equal("nsu=urn:mapped;i=5", tag.MappedUAExpandedNodeID);
            Assert.Equal("Value", tag.MappedUAFieldPath);
        }

        // ---------------------------------------------------------------- connect

        [Fact]
        public async Task Connecting_again_to_the_endpoint_of_the_open_session_keeps_that_session_until_disposed()
        {
            ISession session = await _server.OpenSessionAsync().ConfigureAwait(false);
            OPCUAAsset asset = AssetWith(session);
            try
            {
                await asset.ConnectAsync(session.Endpoint.EndpointUrl, 0).ConfigureAwait(false);

                Assert.Same(session, GetField<ISession>(asset, "_session"));
                Assert.True(asset.IsConnected);

                await asset.DisposeAsync().ConfigureAwait(false);

                Assert.Null(GetField<ISession>(asset, "_session"));
                Assert.False(asset.IsConnected);
                Assert.False(session.Connected);
            }
            finally
            {
                await OPCUADriverServer.CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Fact]
        public async Task Connecting_with_client_credentials_from_the_environment_still_requires_a_secured_endpoint_by_default()
        {
            await WithEnvironmentAsync(async () =>
            {
                OPCUAAsset asset = new();
                try
                {
                    Uri endpoint = new(_server.Server.EndpointUrl);
                    ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                        () => asset.ConnectAsync(endpoint.Host, endpoint.Port)).ConfigureAwait(false);

                    Assert.Equal((StatusCode)StatusCodes.BadSecurityPolicyRejected, ex.StatusCode);
                    Assert.Equal($"{endpoint.Host}:{endpoint.Port}", asset.GetRemoteEndpoint());
                    Assert.False(asset.IsConnected);
                }
                finally
                {
                    await asset.DisconnectAsync().ConfigureAwait(false);
                }
            },
            (UsernameVariable, _server.Server.Username),
            (PasswordVariable, _server.Server.Password),
            (OPCUAAsset.AllowUnsecureVariable, null)).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- unsecured connections

        [Fact]
        public async Task Browsing_a_server_without_a_secured_endpoint_generates_its_td_when_unsecure_connections_are_allowed()
        {
            await WithEnvironmentAsync(async () =>
            {
                ThingDescription td = await new OPCUAProtocolDriver().BrowseAndGenerateTDAsync("browsed", _server.HostEndpoint).ConfigureAwait(false);

                Assert.Equal(_server.HostEndpoint, td.Base);
                Assert.DoesNotContain(td.Properties.Keys, path => path.StartsWith("Server.", StringComparison.Ordinal));

                Property license = td.Properties[LicensePath];
                Assert.Equal(TypeEnum.String, license.Type);
                Assert.False(license.ReadOnly);
                UAForm licenseForm = Assert.IsType<UAForm>(Assert.Single(license.Forms));
                Assert.Equal(TypeString.String, licenseForm.Type);
                Assert.Equal([Op.Readproperty, Op.Observeproperty, Op.Writeproperty], licenseForm.Op);
                Assert.StartsWith("nsu=", licenseForm.Href, StringComparison.Ordinal);

                TDAction createAsset = td.Actions[CreateAssetPath];
                UAForm actionForm = Assert.IsType<UAForm>(Assert.Single(createAsset.Forms));
                Assert.Equal([Op.Invokeaction], actionForm.Op);
                Assert.False(string.IsNullOrEmpty(actionForm.Href));
                Assert.False(string.IsNullOrEmpty(actionForm.ObjectId));
                Assert.NotEmpty(createAsset.Input.Properties);
            }, (OPCUAAsset.AllowUnsecureVariable, "1")).ConfigureAwait(false);
        }

        [Fact]
        public async Task A_property_of_a_browsed_td_is_written_and_read_back_over_an_unsecured_connection()
        {
            const string licenseKey = "opcua-driver-test-key";

            await WithEnvironmentAsync(async () =>
            {
                OPCUAProtocolDriver driver = new();

                // TDs are stored as JSON, so the tag is created from a JSON form as when onboarding.
                ThingDescription browsed = await driver.BrowseAndGenerateTDAsync("browsed", _server.HostEndpoint).ConfigureAwait(false);
                ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(JsonConvert.SerializeObject(browsed));

                AssetConnection connection = await driver.CreateAndConnectAssetAsync(td).ConfigureAwait(false);
                OPCUAAsset asset = Assert.IsType<OPCUAAsset>(connection.Asset);
                try
                {
                    Assert.True(asset.IsConnected);
                    Assert.Same(td, asset.ThingDescription);

                    AssetTag license = driver.CreateTag(td, td.Properties[LicensePath].Forms[0], "browsed", connection.UnitId, "License", "nsu=urn:mapped;i=1", null);
                    Assert.Equal("String", license.Type);

                    await asset.WriteAsync(license, licenseKey).ConfigureAwait(false);

                    Assert.Equal(licenseKey, await asset.ReadAsync(license).ConfigureAwait(false));
                }
                finally
                {
                    await asset.DisposeAsync().ConfigureAwait(false);
                }

                Assert.False(asset.IsConnected);
            },
            (OPCUAAsset.AllowUnsecureVariable, "1"),
            (LicenseKeyVariable, licenseKey)).ConfigureAwait(false);
        }

        [Fact]
        public async Task A_write_the_server_rejects_over_an_unsecured_connection_fails_with_its_status()
        {
            await WithEnvironmentAsync(async () =>
            {
                OPCUAAsset asset = new();
                try
                {
                    Uri endpoint = new(_server.Server.EndpointUrl);
                    await asset.ConnectAsync(endpoint.Host, endpoint.Port).ConfigureAwait(false);
                    List<BrowsedNode> nodes = await asset.BrowseObjectsFolderAsync().ConfigureAwait(false);
                    string license = nodes.Single(n => n.BrowsePath == LicensePath).ExpandedNodeId;

                    ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                        () => asset.WriteAsync(Tag(license, "String"), "not-the-key")).ConfigureAwait(false);

                    Assert.Equal((StatusCode)StatusCodes.BadInvalidArgument, ex.StatusCode);
                }
                finally
                {
                    await asset.DisposeAsync().ConfigureAwait(false);
                }
            },
            (OPCUAAsset.AllowUnsecureVariable, "1"),
            (LicenseKeyVariable, "the-real-key")).ConfigureAwait(false);
        }

        [Fact]
        public async Task Client_credentials_are_not_sent_in_plain_text_over_an_unsecured_connection()
        {
            await WithEnvironmentAsync(async () =>
            {
                OPCUAAsset asset = new();
                try
                {
                    // The test server's UserName token policy does not encrypt the token, so
                    // over SecurityPolicy#None the password would travel in plain text.
                    Uri endpoint = new(_server.Server.EndpointUrl);
                    ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                        () => asset.ConnectAsync(endpoint.Host, endpoint.Port)).ConfigureAwait(false);

                    Assert.Contains("SignAndEncrypt", ex.Message, StringComparison.Ordinal);
                    Assert.False(asset.IsConnected);
                }
                finally
                {
                    await asset.DisposeAsync().ConfigureAwait(false);
                }
            },
            (OPCUAAsset.AllowUnsecureVariable, "1"),
            (UsernameVariable, _server.Server.Username),
            (PasswordVariable, _server.Server.Password)).ConfigureAwait(false);
        }

        [Fact]
        public async Task An_anonymous_session_is_opened_over_an_unsecured_connection()
        {
            await WithEnvironmentAsync(async () =>
            {
                OPCUAAsset asset = new();
                try
                {
                    Uri endpoint = new(_server.Server.EndpointUrl);
                    await asset.ConnectAsync(endpoint.Host, endpoint.Port).ConfigureAwait(false);

                    Assert.True(asset.IsConnected);
                    ISession session = GetField<ISession>(asset, "_session");
                    Assert.Equal(MessageSecurityMode.None, session.Endpoint.SecurityMode);
                    Assert.Equal(UserTokenType.Anonymous, session.Identity.TokenType);

                    object value = await asset.ReadAsync(Tag(VariableIds.Server_ServerStatus_State, "Integer")).ConfigureAwait(false);
                    Assert.Equal((int)ServerState.Running, value);
                }
                finally
                {
                    await asset.DisposeAsync().ConfigureAwait(false);
                }

                Assert.False(asset.IsConnected);
            },
            (OPCUAAsset.AllowUnsecureVariable, "1"),
            (UsernameVariable, null),
            (PasswordVariable, null)).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- user identity endpoint selection

        [Fact]
        public void The_endpoint_selected_by_security_is_kept_when_it_accepts_the_identity()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.Anonymous, UserTokenType.UserName);
            EndpointDescription sign = Endpoint(MessageSecurityMode.Sign, UserTokenType.UserName);

            (EndpointDescription endpoint, UserTokenType tokenType) = SelectIdentityEndpoint(selected, [selected, sign], UserTokenType.UserName, allowUnsecure: false);

            Assert.Same(selected, endpoint);
            Assert.Equal(UserTokenType.UserName, tokenType);
        }

        [Fact]
        public void A_secured_endpoint_accepting_the_user_name_is_preferred_to_an_unsecured_one()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.Anonymous);
            EndpointDescription sign = Endpoint(MessageSecurityMode.Sign, UserTokenType.UserName);
            EndpointDescription none = Endpoint(MessageSecurityMode.None, UserTokenType.UserName);

            (EndpointDescription endpoint, UserTokenType tokenType) = SelectIdentityEndpoint(selected, [none, selected, sign], UserTokenType.UserName, allowUnsecure: true);

            Assert.Same(sign, endpoint);
            Assert.Equal(UserTokenType.UserName, tokenType);
        }

        [Fact]
        public void An_unsecured_endpoint_accepting_the_identity_is_used_when_unsecure_connections_are_allowed()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.UserName);
            EndpointDescription none = Endpoint(MessageSecurityMode.None, UserTokenType.Anonymous);

            (EndpointDescription endpoint, UserTokenType tokenType) = SelectIdentityEndpoint(selected, [selected, none], UserTokenType.Anonymous, allowUnsecure: true);

            Assert.Same(none, endpoint);
            Assert.Equal(UserTokenType.Anonymous, tokenType);
        }

        [Fact]
        public void An_anonymous_session_to_a_server_requiring_a_user_name_is_rejected_with_a_clear_status()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.UserName);
            EndpointDescription sign = Endpoint(MessageSecurityMode.Sign, UserTokenType.UserName, UserTokenType.Certificate);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => SelectIdentityEndpoint(selected, [selected, sign], UserTokenType.Anonymous, allowUnsecure: true));

            Assert.Equal((StatusCode)StatusCodes.BadIdentityTokenRejected, ex.StatusCode);
            Assert.Contains("accepts no Anonymous user identity on its endpoints (offered: SignAndEncrypt: UserName; Sign: UserName/Certificate)", ex.Message, StringComparison.Ordinal);
            Assert.Contains(OPCUAAsset.UsernameVariable, ex.Message, StringComparison.Ordinal);
            Assert.Contains(OPCUAAsset.PasswordVariable, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_rejected_identity_on_the_translators_own_server_hints_at_a_wrong_address()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.UserName);
            selected.Server = new ApplicationDescription { ApplicationUri = _server.Server.App.ApplicationConfiguration.ApplicationUri };

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => SelectIdentityEndpoint(selected, [selected], UserTokenType.Anonymous, allowUnsecure: true));

            Assert.Equal((StatusCode)StatusCodes.BadIdentityTokenRejected, ex.StatusCode);
            Assert.Contains($"is a UA Edge Translator ({_server.Server.App.ApplicationConfiguration.ApplicationUri}), possibly this one", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_rejected_identity_on_another_server_gives_no_wrong_address_hint()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.UserName);
            selected.Server = new ApplicationDescription { ApplicationUri = "urn:plc" };

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => SelectIdentityEndpoint(selected, [selected], UserTokenType.Anonymous, allowUnsecure: true));

            Assert.DoesNotContain("UA Edge Translator", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void An_anonymous_session_a_server_accepts_only_without_security_names_the_variable_allowing_it()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.UserName);
            EndpointDescription none = Endpoint(MessageSecurityMode.None, UserTokenType.Anonymous);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => SelectIdentityEndpoint(selected, [selected, none], UserTokenType.Anonymous, allowUnsecure: false));

            Assert.Equal((StatusCode)StatusCodes.BadIdentityTokenRejected, ex.StatusCode);
            Assert.Contains("accepts the Anonymous user identity only without security (offered: SignAndEncrypt: UserName; None: Anonymous)", ex.Message, StringComparison.Ordinal);
            Assert.Contains(OPCUAAsset.AllowUnsecureVariable, ex.Message, StringComparison.Ordinal);
            Assert.Contains(OPCUAAsset.UsernameVariable, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_configured_user_name_falls_back_to_anonymous_when_the_server_accepts_no_user_name()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.Anonymous);

            (EndpointDescription endpoint, UserTokenType tokenType) = SelectIdentityEndpoint(selected, [selected], UserTokenType.UserName, allowUnsecure: false);

            Assert.Same(selected, endpoint);
            Assert.Equal(UserTokenType.Anonymous, tokenType);
        }

        [Fact]
        public void A_configured_user_name_the_server_accepts_only_without_security_is_not_replaced_by_anonymous()
        {
            EndpointDescription selected = Endpoint(MessageSecurityMode.SignAndEncrypt, UserTokenType.Anonymous);
            EndpointDescription none = Endpoint(MessageSecurityMode.None, UserTokenType.UserName);

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => SelectIdentityEndpoint(selected, [selected, none], UserTokenType.UserName, allowUnsecure: false));

            Assert.Equal((StatusCode)StatusCodes.BadIdentityTokenRejected, ex.StatusCode);
            Assert.Contains("accepts the UserName user identity only without security (offered: SignAndEncrypt: Anonymous; None: UserName)", ex.Message, StringComparison.Ordinal);
            Assert.Contains(OPCUAAsset.AllowUnsecureVariable, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(OPCUAAsset.PasswordVariable, ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Updating_the_description_of_a_configured_endpoint_keeps_its_discovered_endpoints()
        {
            // The driver relies on this to switch to an endpoint accepting the identity while
            // the session still compares the discovered endpoints with those of CreateSession.
            ApplicationConfiguration configuration = _server.Server.App.ApplicationConfiguration;
            EndpointDescription selected = await CoreClientUtils.SelectEndpointAsync(configuration, _server.Server.EndpointUrl, false, _server.Server.Telemetry).ConfigureAwait(false);
            ConfiguredEndpoint configured = new(null, selected, EndpointConfiguration.Create(configuration));
            EndpointDescription[] discovered = configured.DiscoveryEndpoints.ToArray();
            Assert.NotEmpty(discovered);

            EndpointDescription other = Endpoint(MessageSecurityMode.None, UserTokenType.Anonymous);
            configured.Update(other);

            Assert.Equal(other.EndpointUrl, configured.Description.EndpointUrl);
            Assert.Equal(discovered, configured.DiscoveryEndpoints.ToArray());
        }

        [Fact]
        public async Task Connecting_to_a_port_without_a_server_fails()
        {
            OPCUAAsset asset = new();

            await Assert.ThrowsAnyAsync<Exception>(() => asset.ConnectAsync("127.0.0.1", UnusedPort())).ConfigureAwait(false);

            Assert.False(asset.IsConnected);
        }

        [Theory]
        [InlineData("opc.tcp://host:4840/UA/Server", 0, "", "opc.tcp://host:4840/UA/Server")]
        [InlineData("host", 4840, "", "opc.tcp://host:4840")]
        [InlineData("host", 0, "", "opc.tcp://host")]
        [InlineData("opc.tcp", 4840, "opc.tcp://known:4841", "opc.tcp://known:4841")]
        [InlineData(" ", 4840, "opc.tcp://known:4841", "opc.tcp://known:4841")]
        public void The_endpoint_url_is_built_from_host_and_port(string host, int port, string lastEndpoint, string expected)
        {
            OPCUAAsset asset = new();
            typeof(OPCUAAsset).GetField("_endpoint", PrivateInstance)!.SetValue(asset, lastEndpoint);

            string url = (string)Invoke(asset, "BuildEndpointUrl", host, port);

            Assert.Equal(expected, url);
        }

        // ---------------------------------------------------------------- read

        [Theory]
        [InlineData(2259u, "Integer", typeof(int))]
        [InlineData(2267u, "Byte", typeof(byte))]
        [InlineData(2994u, "Boolean", typeof(bool))]
        [InlineData(2735u, "UInt16", typeof(ushort))]
        [InlineData(11702u, "UInt32", typeof(uint))]
        [InlineData(2272u, "Double", typeof(double))]
        [InlineData(2261u, "String", typeof(string))]
        public async Task A_read_of_a_server_variable_returns_a_value_of_the_tag_type(uint id, string type, Type expected)
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            object value = await asset.ReadAsync(Tag(new NodeId(id), type)).ConfigureAwait(false);

            Assert.IsType(expected, value);
        }

        [Fact]
        public async Task A_read_of_a_date_time_variable_returns_its_text()
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            object value = await asset.ReadAsync(Tag(VariableIds.Server_ServerStatus_CurrentTime, "String")).ConfigureAwait(false);

            Assert.True(DateTime.TryParse(Assert.IsType<string>(value), System.Globalization.CultureInfo.CurrentCulture, out _));
        }

        [Fact]
        public async Task A_read_of_an_unknown_node_returns_no_value()
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            Assert.Null(await asset.ReadAsync(Tag("ns=1;s=DoesNotExist", "Integer")).ConfigureAwait(false));
        }

        [Fact]
        public async Task A_read_without_a_session_returns_no_value()
        {
            Assert.Null(await new OPCUAAsset().ReadAsync(Tag(VariableIds.Server_ServerStatus_State, "Integer")).ConfigureAwait(false));
        }

        [Fact]
        public async Task A_read_as_an_unsupported_type_is_rejected()
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            await Assert.ThrowsAsync<ArgumentException>(
                () => asset.ReadAsync(Tag(VariableIds.Server_ServerStatus_State, "Decimal"))).ConfigureAwait(false);
        }

        [Theory]
        [InlineData(1.5f, "Float", 1.5f)]
        [InlineData(2.5d, "Double", 2.5d)]
        [InlineData(true, "Boolean", true)]
        [InlineData(-7, "Integer", -7)]
        [InlineData(7u, "UInteger", 7u)]
        [InlineData(8u, "UInt32", 8u)]
        [InlineData((short)-3, "Short", (short)-3)]
        [InlineData((short)-4, "Int16", (short)-4)]
        [InlineData((ushort)3, "UShort", (ushort)3)]
        [InlineData((ushort)4, "UInt16", (ushort)4)]
        [InlineData(-9L, "Long", -9L)]
        [InlineData(-10L, "Int64", -10L)]
        [InlineData(9UL, "ULong", 9UL)]
        [InlineData(10UL, "UInt64", 10UL)]
        [InlineData((byte)200, "Byte", (byte)200)]
        [InlineData(new byte[] { 0xFE }, "SByte", (sbyte)-2)]
        [InlineData((sbyte)-29, "SByte", (sbyte)-29)]
        [InlineData((sbyte)-29, "Short", (short)-29)]
        [InlineData((sbyte)-29, "Integer", -29)]
        [InlineData("text", "String", "text")]
        public async Task A_read_value_is_converted_to_the_tag_type(object served, string type, object expected)
        {
            OPCUAAsset asset = AssetWith(ServingValue(new DataValue(ToVariant(served))));

            object value = await asset.ReadAsync(Tag("ns=1;s=Value", type)).ConfigureAwait(false);

            Assert.Equal(expected, value);
        }

        [Fact]
        public async Task A_read_of_a_node_without_a_value_returns_no_value()
        {
            OPCUAAsset asset = AssetWith(ServingValue(new DataValue(Variant.Null)));

            Assert.Null(await asset.ReadAsync(Tag("ns=1;s=Value", "Integer")).ConfigureAwait(false));
        }

        // ---------------------------------------------------------------- write

        [Theory]
        [InlineData("Float", "1.5")]
        [InlineData("Boolean", "true")]
        [InlineData("Integer", "-1")]
        [InlineData("String", "text")]
        [InlineData("Byte", "1")]
        [InlineData("SByte", "-1")]
        [InlineData("Short", "-1")]
        [InlineData("Int16", "-1")]
        [InlineData("UShort", "1")]
        [InlineData("UInt16", "1")]
        [InlineData("UInteger", "1")]
        [InlineData("UInt32", "1")]
        [InlineData("Long", "-1")]
        [InlineData("Int64", "-1")]
        [InlineData("ULong", "1")]
        [InlineData("UInt64", "1")]
        [InlineData("Double", "1.5")]
        public async Task A_write_without_a_session_is_ignored(string type, string value)
        {
            Exception ex = await Record.ExceptionAsync(() => new OPCUAAsset().WriteAsync(Tag("ns=1;s=Value", type), value)).ConfigureAwait(false);

            Assert.Null(ex);
        }

        [Fact]
        public async Task A_write_as_an_unsupported_type_is_rejected()
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => new OPCUAAsset().WriteAsync(Tag("ns=1;s=Value", "Decimal"), 1)).ConfigureAwait(false);
        }

        [Fact]
        public async Task A_write_to_a_read_only_server_variable_fails_with_the_server_status()
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                () => asset.WriteAsync(Tag(VariableIds.Server_ServiceLevel, "Byte"), 1)).ConfigureAwait(false);

            Assert.True(StatusCode.IsBad(ex.StatusCode));
        }

        [Fact]
        public async Task A_write_sends_the_value_converted_to_the_tag_type()
        {
            WriteValue written = null;
            OPCUAAsset asset = AssetWith(OPCUAFakeSession.Wrap(_server.Session, (name, args) =>
            {
                if (name == "WriteAsync" && args.Length == 3 && args[1] is ArrayOf<WriteValue> nodes)
                {
                    written = nodes[0];
                    return new WriteResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = new ArrayOf<StatusCode>(new[] { (StatusCode)StatusCodes.Good })
                    };
                }

                return OPCUAFakeSession.PassThrough;
            }));

            await asset.WriteAsync(Tag("ns=1;s=Setpoint", "Float"), "2.5").ConfigureAwait(false);

            Assert.NotNull(written);
            Assert.Equal(new NodeId("Setpoint", 1), written.NodeId);
            Assert.Equal(Attributes.Value, written.AttributeId);
            Assert.Equal(2.5f, VariantConversion.ToClrValue(written.Value.WrappedValue));
        }

        [Fact]
        public async Task A_write_is_sent_as_the_numeric_type_of_the_variable()
        {
            List<WriteValue> written = new();
            int dataTypeReads = 0;
            OPCUAAsset asset = AssetWith(OPCUAFakeSession.Wrap(_server.Session, (name, args) =>
            {
                if (name == "ReadAsync" && args.Length == 5 && args[3] is ArrayOf<ReadValueId> toRead && toRead[0].AttributeId == Attributes.DataType)
                {
                    dataTypeReads++;
                    return new ReadResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<DataValue>(new[] { new DataValue(Variant.From(DataTypeIds.SByte)) }) };
                }

                if (name == "WriteAsync" && args.Length == 3 && args[1] is ArrayOf<WriteValue> nodes)
                {
                    written.Add(nodes[0]);
                    return new WriteResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<StatusCode>(new[] { (StatusCode)StatusCodes.Good }) };
                }

                return OPCUAFakeSession.PassThrough;
            }));
            AssetTag tag = Tag("ns=1;s=Offset", "Short");

            await asset.WriteAsync(tag, "-29").ConfigureAwait(false);
            await asset.WriteAsync(tag, "127").ConfigureAwait(false);

            Assert.Equal(new object[] { (sbyte)-29, (sbyte)127 }, written.Select(w => VariantConversion.ToClrValue(w.Value.WrappedValue)));
            Assert.Equal(1, dataTypeReads);

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => asset.WriteAsync(tag, "200")).ConfigureAwait(false);
            Assert.Contains("SByte", ex.Message, StringComparison.Ordinal);
            Assert.Equal(2, written.Count);
        }

        // ---------------------------------------------------------------- browse

        [Fact]
        public async Task Browsing_without_a_session_finds_nothing()
        {
            Assert.Empty(await new OPCUAAsset().BrowseObjectsFolderAsync().ConfigureAwait(false));
        }

        [Fact]
        public async Task Browsing_follows_continuation_points_and_skips_unusable_nodes()
        {
            OPCUAAsset asset = AssetWith(OPCUAFakeSession.Wrap(_server.Session, new FakeAddressSpace().Handle));

            List<BrowsedNode> nodes = await asset.BrowseObjectsFolderAsync().ConfigureAwait(false);

            Assert.Equal(["Run", "Temp"], nodes.Select(n => n.BrowsePath).OrderBy(p => p, StringComparer.Ordinal));

            BrowsedNode temp = nodes.Single(n => n.BrowsePath == "Temp");
            Assert.False(temp.IsMethod);
            Assert.False(temp.ReadOnly);
            Assert.Equal(TypeEnum.Number, temp.WoTType);
            Assert.Equal(TypeString.Float, temp.XsdType);

            BrowsedNode run = nodes.Single(n => n.BrowsePath == "Run");
            Assert.True(run.IsMethod);
            Assert.Equal(NodeId.ToExpandedNodeId(ObjectIds.ObjectsFolder, _server.Session.NamespaceUris).ToString(), run.ObjectExpandedNodeId);
            Assert.Equal(["Samples", "Setpoint"], run.InputArguments.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal(TypeEnum.Number, run.InputArguments["Setpoint"].Type);
            Assert.Equal(TypeEnum.Object, run.InputArguments["Samples"].Type);
            Assert.Null(run.OutputArguments);
        }

        [Theory]
        [InlineData(BuiltInType.Boolean, TypeEnum.Boolean, TypeString.Boolean)]
        [InlineData(BuiltInType.SByte, TypeEnum.Integer, TypeString.Short)]
        [InlineData(BuiltInType.Byte, TypeEnum.Integer, TypeString.Byte)]
        [InlineData(BuiltInType.Int16, TypeEnum.Integer, TypeString.Short)]
        [InlineData(BuiltInType.UInt16, TypeEnum.Integer, TypeString.UnsignedShort)]
        [InlineData(BuiltInType.Int32, TypeEnum.Integer, TypeString.Integer)]
        [InlineData(BuiltInType.UInt32, TypeEnum.Integer, TypeString.UnsignedInt)]
        [InlineData(BuiltInType.Int64, TypeEnum.Integer, TypeString.Long)]
        [InlineData(BuiltInType.UInt64, TypeEnum.Integer, TypeString.UnsignedLong)]
        [InlineData(BuiltInType.Float, TypeEnum.Number, TypeString.Float)]
        [InlineData(BuiltInType.Double, TypeEnum.Number, TypeString.Double)]
        [InlineData(BuiltInType.String, TypeEnum.String, TypeString.String)]
        [InlineData(BuiltInType.DateTime, TypeEnum.String, TypeString.String)]
        [InlineData(BuiltInType.LocalizedText, TypeEnum.String, TypeString.String)]
        [InlineData(BuiltInType.ExtensionObject, TypeEnum.Object, TypeString.String)]
        public void Built_in_types_map_to_wot_and_xsd_types(BuiltInType builtInType, TypeEnum wotType, TypeString xsdType)
        {
            object[] args = [builtInType, null, null];

            typeof(OPCUAAsset).GetMethod("MapTypes", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);

            Assert.Equal(wotType, args[1]);
            Assert.Equal(xsdType, args[2]);
        }

        [Theory]
        [InlineData(TypeEnum.Integer, TypeString.UnsignedLong, true)]
        [InlineData(TypeEnum.Array, TypeString.UnsignedLong, true)]
        [InlineData(TypeEnum.Integer, TypeString.Long, false)]
        public void A_browsed_unsigned_64_bit_node_is_mapped_to_UInt64(TypeEnum wotType, TypeString xsdType, bool mapped)
        {
            Property property = OPCUAProtocolDriver.CreateProperty(new BrowsedNode { BrowsePath = "Counter", WoTType = wotType, XsdType = xsdType });

            Assert.Equal(mapped ? Property.UInt64MapToType : null, property.OpcUaType);
        }

        // ---------------------------------------------------------------- actions

        [Fact]
        public async Task An_action_is_called_with_its_inputs_and_returns_the_outputs()
        {
            CallMethodRequest called = null;
            OPCUAAsset asset = ActionAsset(Calling(request =>
            {
                called = request;
                return new CallMethodResult
                {
                    StatusCode = (StatusCode)StatusCodes.Good,
                    OutputArguments = new ArrayOf<Variant>(new[] { Variant.From(42), Variant.From("done") })
                };
            }));

            AssetActionResult result = await asset.ExecuteActionAsync(LocalMethod("Run"), new List<object> { 1.5, "fast" }).ConfigureAwait(false);

            Assert.True(result.IsSuccess, result.Status);
            Assert.Equal(new object[] { 42, "done" }, result.Outputs);
            Assert.Equal(new NodeId("Run", 1), called.MethodId);
            Assert.Equal(new NodeId("Machine", 1), called.ObjectId);
            Assert.Equal(new object[] { 1.5, "fast" }, called.InputArguments.ToList().Select(VariantConversion.ToClrValue));
        }

        [Fact]
        public async Task An_action_without_inputs_or_outputs_succeeds()
        {
            OPCUAAsset asset = ActionAsset(Calling(_ => new CallMethodResult { StatusCode = (StatusCode)StatusCodes.Good }));

            AssetActionResult result = await asset.ExecuteActionAsync(LocalMethod("Run"), null).ConfigureAwait(false);

            Assert.True(result.IsSuccess, result.Status);
            Assert.Null(result.Outputs);
        }

        [Fact]
        public async Task A_bad_call_result_with_a_diagnostic_string_returns_that_string()
        {
            OPCUAAsset asset = ActionAsset(Calling(
                _ => new CallMethodResult { StatusCode = (StatusCode)StatusCodes.BadInvalidArgument },
                "the setpoint is out of range"));

            AssetActionResult result = await asset.ExecuteActionAsync(LocalMethod("Run"), new List<object>()).ConfigureAwait(false);

            Assert.False(result.IsSuccess);
            Assert.Equal("the setpoint is out of range", result.Status);
        }

        [Fact]
        public async Task A_bad_call_result_without_a_diagnostic_string_returns_the_status()
        {
            OPCUAAsset asset = ActionAsset(Calling(_ => new CallMethodResult { StatusCode = (StatusCode)StatusCodes.BadInvalidArgument }));

            AssetActionResult result = await asset.ExecuteActionAsync(LocalMethod("Run"), new List<object>()).ConfigureAwait(false);

            Assert.False(result.IsSuccess);
            Assert.Contains("BadInvalidArgument", result.Status, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Action_forms_that_do_not_name_a_resolvable_method_and_object_are_skipped()
        {
            bool called = false;
            OPCUAAsset asset = AssetWith(Calling(_ =>
            {
                called = true;
                return new CallMethodResult { StatusCode = (StatusCode)StatusCodes.Good };
            }));
            asset.ThingDescription = new ThingDescription
            {
                Actions = new Dictionary<string, TDAction>
                {
                    ["Run"] = new TDAction
                    {
                        Forms =
                        [
                            null,
                            new UAForm { Href = "ns=1;s=Run" },
                            new JObject { ["href"] = "i=not-a-number", ["uav:objectId"] = "ns=1;s=Machine" },
                            new UAForm { Href = "nsu=urn:unknown;s=Run", ObjectId = "nsu=urn:unknown;s=Machine" }
                        ]
                    }
                }
            };

            AssetActionResult result = await asset.ExecuteActionAsync(LocalMethod("Run"), new List<object>()).ConfigureAwait(false);

            Assert.False(result.IsSuccess);
            Assert.False(called);
        }

        [Fact]
        public async Task An_action_form_read_from_json_names_the_method_to_call()
        {
            CallMethodRequest called = null;
            OPCUAAsset asset = AssetWith(Calling(request =>
            {
                called = request;
                return new CallMethodResult { StatusCode = (StatusCode)StatusCodes.Good };
            }));
            asset.ThingDescription = new ThingDescription
            {
                Actions = new Dictionary<string, TDAction>
                {
                    ["Run"] = new TDAction { Forms = [new JObject { ["href"] = "ns=1;s=Run", ["uav:objectId"] = "ns=1;s=Machine" }] }
                }
            };

            AssetActionResult result = await asset.ExecuteActionAsync(LocalMethod("Run"), new List<object>()).ConfigureAwait(false);

            Assert.True(result.IsSuccess, result.Status);
            Assert.Equal(new NodeId("Run", 1), called.MethodId);
        }

        // ---------------------------------------------------------------- keep alive

        [Fact]
        public async Task Three_missed_keep_alives_start_one_reconnect_that_hands_back_the_session()
        {
            ISession session = await _server.OpenSessionAsync().ConfigureAwait(false);
            OPCUAAsset asset = AssetWith(session);
            List<SessionReconnectHandler> handlers = GetField<List<SessionReconnectHandler>>(asset, "_reconnectHandlers");
            try
            {
                KeepAlive(asset, session, StatusCodes.BadConnectionClosed);
                KeepAlive(asset, session, StatusCodes.BadConnectionClosed);
                Assert.Empty(handlers);

                KeepAlive(asset, session, StatusCodes.BadConnectionClosed);
                SessionReconnectHandler handler = Assert.Single(handlers);

                // a reconnect is already in progress for this session
                KeepAlive(asset, session, StatusCodes.BadConnectionClosed);
                Assert.Same(handler, Assert.Single(handlers));

                // callbacks from handlers the asset does not know are ignored
                Invoke(asset, "ReconnectCompleteHandler", new object(), EventArgs.Empty);
                Assert.Single(handlers);

                Invoke(asset, "ReconnectCompleteHandler", handler, EventArgs.Empty);
                Assert.Empty(handlers);
                Assert.Same(session, GetField<ISession>(asset, "_session"));

                // a good keep alive resets the count of missed ones
                KeepAlive(asset, session, StatusCodes.Good);
                Assert.Equal(0u, Assert.Single(GetField<Dictionary<string, uint>>(asset, "_missedKeepAlives")).Value);
            }
            finally
            {
                foreach (SessionReconnectHandler handler in handlers.ToList())
                {
                    handler.Dispose();
                }

                await OPCUADriverServer.CloseAsync(session).ConfigureAwait(false);
            }
        }

        // ---------------------------------------------------------------- connection loss

        [Theory]
        [InlineData("BadSecureChannelClosed")]
        [InlineData("BadSecurityChecksFailed")]
        [InlineData("BadCertificateUntrusted")]
        [InlineData("BadSessionIdInvalid")]
        public async Task A_read_over_a_lost_connection_fails_so_that_the_translator_reconnects(string status)
        {
            StatusCode code = (StatusCode)typeof(StatusCodes).GetField(status)!.GetValue(null)!;
            OPCUAAsset asset = AssetWith(FailingReads(new ServiceResultException(code)));

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                () => asset.ReadAsync(Tag(VariableIds.Server_ServerStatus_State, "Integer"))).ConfigureAwait(false);

            Assert.Equal(code, ex.StatusCode);
        }

        [Fact]
        public async Task A_slow_read_only_counts_as_a_lost_connection_while_the_session_reconnects()
        {
            TimeoutException slow = new("too slow");
            Assert.Null(await AssetWith(FailingReads(slow)).ReadAsync(Tag(VariableIds.Server_ServerStatus_State, "Integer")).ConfigureAwait(false));

            // the SDK reconnects its own sessions only, not a wrapped one
            ISession session = await _server.OpenSessionAsync().ConfigureAwait(false);
            OPCUAAsset asset = AssetWith(session);
            try
            {
                Assert.Equal(false, Invoke(asset, "IsConnectionLost", session, slow));

                MissKeepAlives(asset, session);
                Assert.Equal(true, Invoke(asset, "IsConnectionLost", session, slow));

                Invoke(asset, "StopReconnecting");
                Assert.Equal(false, Invoke(asset, "IsConnectionLost", session, slow));
            }
            finally
            {
                Invoke(asset, "StopReconnecting");
                await OPCUADriverServer.CloseAsync(session).ConfigureAwait(false);
            }
        }

        [Fact]
        public async Task Disconnecting_gives_up_a_session_that_cannot_be_closed_and_its_reconnect()
        {
            ISession session = OPCUAFakeSession.Wrap(_server.Session, (name, args) =>
                name == "CloseAsync" ? throw new ServiceResultException(StatusCodes.BadSecureChannelClosed) : OPCUAFakeSession.PassThrough);
            OPCUAAsset asset = AssetWith(session);
            MissKeepAlives(asset, session);

            await asset.DisconnectAsync().ConfigureAwait(false);

            Assert.False(asset.IsConnected);
            Assert.Null(GetField<ISession>(asset, "_session"));
            Assert.Empty(GetField<List<SessionReconnectHandler>>(asset, "_reconnectHandlers"));
            Assert.Empty(GetField<Dictionary<string, uint>>(asset, "_missedKeepAlives"));
        }

        [Fact]
        public async Task An_action_opens_a_new_session_when_the_old_one_is_lost()
        {
            await WithEnvironmentAsync(async () =>
            {
                OPCUAAsset asset = ActionAsset(null);
                try
                {
                    Uri endpoint = new(_server.Server.EndpointUrl);
                    await asset.ConnectAsync(endpoint.Host, endpoint.Port).ConfigureAwait(false);
                    ISession lost = GetField<ISession>(asset, "_session");
                    MissKeepAlives(asset, lost);

                    // the server has no such method, but it answers
                    AssetActionResult result = await asset.ExecuteActionAsync(LocalMethod("Run"), new List<object>()).ConfigureAwait(false);

                    Assert.False(result.IsSuccess);
                    Assert.NotSame(lost, GetField<ISession>(asset, "_session"));
                    Assert.True(asset.IsConnected);
                    Assert.False(lost.Connected);
                    Assert.Empty(GetField<List<SessionReconnectHandler>>(asset, "_reconnectHandlers"));
                }
                finally
                {
                    await asset.DisposeAsync().ConfigureAwait(false);
                }
            },
            (OPCUAAsset.AllowUnsecureVariable, "1")).ConfigureAwait(false);
        }

        private ISession FailingReads(Exception error)
        {
            return OPCUAFakeSession.Wrap(_server.Session, (name, args) =>
                name.StartsWith("Read", StringComparison.Ordinal) ? throw error : OPCUAFakeSession.PassThrough);
        }

        private static void MissKeepAlives(OPCUAAsset asset, ISession session)
        {
            for (int i = 0; i < 3; i++)
            {
                KeepAlive(asset, session, StatusCodes.BadConnectionClosed);
            }

            Assert.Single(GetField<List<SessionReconnectHandler>>(asset, "_reconnectHandlers"));
        }

        [Fact]
        public void A_missed_keep_alive_of_a_disconnected_session_is_not_counted()
        {
            ISession disconnected = OPCUAFakeSession.Wrap(_server.Session, (name, args) => name == "get_Connected" ? false : OPCUAFakeSession.PassThrough);
            OPCUAAsset asset = AssetWith(disconnected);

            KeepAlive(asset, disconnected, StatusCodes.BadConnectionClosed);

            Assert.Empty(GetField<Dictionary<string, uint>>(asset, "_missedKeepAlives"));
            Assert.Empty(GetField<List<SessionReconnectHandler>>(asset, "_reconnectHandlers"));
        }

        [Fact]
        public void A_keep_alive_without_event_args_is_ignored()
        {
            OPCUAAsset asset = AssetWith(_server.Session);

            Invoke(asset, "KeepAliveHandler", _server.Session, null);

            Assert.Empty(GetField<Dictionary<string, uint>>(asset, "_missedKeepAlives"));
        }

        // ---------------------------------------------------------------- helpers

        private static async Task WithEnvironmentAsync(Func<Task> test, params (string Name, string Value)[] variables)
        {
            string[] previous = variables.Select(v => Environment.GetEnvironmentVariable(v.Name)).ToArray();
            foreach ((string name, string value) in variables)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            try
            {
                await test().ConfigureAwait(false);
            }
            finally
            {
                for (int i = 0; i < variables.Length; i++)
                {
                    Environment.SetEnvironmentVariable(variables[i].Name, previous[i]);
                }
            }
        }

        private static AssetTag Tag(NodeId nodeId, string type) => Tag(nodeId.ToString(), type);

        private static AssetTag Tag(string address, string type) => new() { Name = "tag", Address = address, Type = type };

        private static OPCUAAsset AssetWith(ISession session)
        {
            OPCUAAsset asset = new();
            typeof(OPCUAAsset).GetField("_session", PrivateInstance)!.SetValue(asset, session);
            return asset;
        }

        private static T GetField<T>(OPCUAAsset asset, string name) => (T)typeof(OPCUAAsset).GetField(name, PrivateInstance)!.GetValue(asset);

        private (EndpointDescription Endpoint, UserTokenType TokenType) SelectIdentityEndpoint(
            EndpointDescription selected,
            EndpointDescription[] endpoints,
            UserTokenType tokenType,
            bool allowUnsecure)
        {
            MethodInfo select = typeof(OPCUAAsset).GetMethod("SelectEndpoint", BindingFlags.Static | BindingFlags.NonPublic)!;
            try
            {
                return ((EndpointDescription, UserTokenType))select.Invoke(null, [
                    _server.Server.App.ApplicationConfiguration, "opc.tcp://plc:4840", selected, (ArrayOf<EndpointDescription>)endpoints, tokenType, allowUnsecure])!;
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
        }

        private static EndpointDescription Endpoint(MessageSecurityMode mode, params UserTokenType[] tokenTypes)
        {
            return new EndpointDescription
            {
                EndpointUrl = "opc.tcp://plc:4840",
                SecurityMode = mode,
                SecurityPolicyUri = mode == MessageSecurityMode.None ? SecurityPolicies.None : SecurityPolicies.Basic256Sha256,
                SecurityLevel = (byte)mode,
                TransportProfileUri = Profiles.UaTcpTransport,
                UserIdentityTokens = tokenTypes.Select(t => new UserTokenPolicy(t)).ToArray()
            };
        }

        private static object Invoke(OPCUAAsset asset, string name, params object[] args)
        {
            return typeof(OPCUAAsset).GetMethod(name, PrivateInstance)!.Invoke(asset, args);
        }

        private static void KeepAlive(OPCUAAsset asset, ISession session, StatusCode status)
        {
            Invoke(asset, "KeepAliveHandler", session, new KeepAliveEventArgs(new ServiceResult(status), ServerState.Running, DateTime.UtcNow));
        }

        private static int UnusedPort()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        private static Variant ToVariant(object value) => value switch
        {
            float f => Variant.From(f),
            double d => Variant.From(d),
            bool b => Variant.From(b),
            int i => Variant.From(i),
            uint u => Variant.From(u),
            short s => Variant.From(s),
            ushort us => Variant.From(us),
            long l => Variant.From(l),
            ulong ul => Variant.From(ul),
            byte by => Variant.From(by),
            sbyte sb => Variant.From(sb),
            byte[] bytes => Variant.From((ByteString)bytes),
            string text => Variant.From(text),
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        };

        // A session whose reads of any node return the given value.
        private ISession ServingValue(DataValue value)
        {
            return OPCUAFakeSession.Wrap(_server.Session, (name, args) =>
                name == "ReadAsync" && args.Length == 5 && args[3] is ArrayOf<ReadValueId>
                    ? new ReadResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<DataValue>(new[] { value }) }
                    : OPCUAFakeSession.PassThrough);
        }

        // A session whose method calls are answered by the given function.
        private ISession Calling(Func<CallMethodRequest, CallMethodResult> call, string diagnostic = null)
        {
            return OPCUAFakeSession.Wrap(_server.Session, (name, args) =>
            {
                if (name == "CallAsync" && args.Length == 3 && args[1] is ArrayOf<CallMethodRequest> requests)
                {
                    return new CallResponse
                    {
                        ResponseHeader = new ResponseHeader
                        {
                            StringTable = diagnostic == null ? default : new ArrayOf<string>(new[] { diagnostic })
                        },
                        Results = new ArrayOf<CallMethodResult>(new[] { call(requests[0]) })
                    };
                }

                return OPCUAFakeSession.PassThrough;
            });
        }

        // An asset whose TD action "Run" names method ns=1;s=Run on object ns=1;s=Machine.
        private static OPCUAAsset ActionAsset(ISession session)
        {
            OPCUAAsset asset = AssetWith(session);
            asset.ThingDescription = new ThingDescription
            {
                Actions = new Dictionary<string, TDAction>
                {
                    ["Run"] = new TDAction { Forms = [new UAForm { Href = "ns=1;s=Run", ObjectId = "ns=1;s=Machine", Op = [Op.Invokeaction] }] }
                }
            };
            return asset;
        }

        // A method of the translator's own address space, whose ids the remote server does not know.
        private static MethodState LocalMethod(string name)
        {
            BaseObjectState parent = new(null) { NodeId = new NodeId("local-asset", 42), BrowseName = new QualifiedName("asset") };
            return new MethodState(parent) { NodeId = new NodeId("local-method", 42), BrowseName = new QualifiedName(name) };
        }

        /// <summary>
        /// A small address space below the Objects folder that exercises every browse
        /// outcome: continuation points, bad statuses, failing services, nodes that must
        /// be skipped, unreadable variables, and a method with argument properties.
        /// </summary>
        private sealed class FakeAddressSpace
        {
            private static readonly NodeId s_temp = new("Temp", 1);
            private static readonly NodeId s_unit = new("Temp.Unit", 1);
            private static readonly NodeId s_range = new("Temp.Range", 1);
            private static readonly NodeId s_broken = new("Broken", 1);
            private static readonly NodeId s_badStatus = new("BadStatus", 1);
            private static readonly NodeId s_paged = new("Paged", 1);
            private static readonly NodeId s_run = new("Run", 1);
            private static readonly NodeId s_runInputs = new("Run.InputArguments", 1);
            private static readonly NodeId s_runOutputs = new("Run.OutputArguments", 1);
            private static readonly NodeId s_faulty = new("Faulty", 1);

            public object Handle(string name, object[] args)
            {
                if (name == "BrowseAsync" && args.Length == 5 && args[3] is ArrayOf<BrowseDescription> toBrowse)
                {
                    return Browse(toBrowse[0].NodeId);
                }

                if (name == "BrowseNextAsync" && args.Length == 4 && args[2] is ArrayOf<ByteString> continuationPoints)
                {
                    BrowseResult next = continuationPoints[0].ToArray()[0] == 1
                        ? Result(default, Reference(s_range, "Range", NodeClass.Variable))
                        : new BrowseResult { StatusCode = (StatusCode)StatusCodes.BadContinuationPointInvalid };
                    return new BrowseNextResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<BrowseResult>(new[] { next }) };
                }

                if (name == "ReadAsync" && args.Length == 5 && args[3] is ArrayOf<ReadValueId> toRead)
                {
                    return Read(toRead[0].NodeId);
                }

                return OPCUAFakeSession.PassThrough;
            }

            private static BrowseResponse Browse(NodeId nodeId)
            {
                if (nodeId == s_broken || nodeId == s_faulty)
                {
                    throw new InvalidOperationException("The browse failed.");
                }

                BrowseResult result;
                if (nodeId == ObjectIds.ObjectsFolder)
                {
                    result = Result(
                        default,
                        new ReferenceDescription { NodeClass = NodeClass.Object },
                        new ReferenceDescription { NodeId = new ExpandedNodeId(new NodeId("Nameless", 1)), NodeClass = NodeClass.Object },
                        new ReferenceDescription { NodeId = new ExpandedNodeId(new NodeId("Shown", 1)), DisplayName = new LocalizedText("Shown"), NodeClass = NodeClass.Object },
                        Reference(ObjectIds.Server, "Server", NodeClass.Object),
                        Reference(ExpandedNodeId.Parse("nsu=http://opcfoundation.org/UA/Diagnostics;s=Sessions"), "Sessions", NodeClass.Object),
                        Reference(new NodeId("MemoryBuffers", 1), "MemoryBuffers", NodeClass.Object),
                        Reference(ExpandedNodeId.Parse("nsu=urn:unknown;s=Elsewhere"), "Elsewhere", NodeClass.Object),
                        Reference(ObjectIds.ObjectsFolder, "Objects", NodeClass.Object),
                        Reference(s_run, "Run", NodeClass.Method),
                        Reference(s_faulty, "Faulty", NodeClass.Method),
                        Reference(s_temp, "Temp", NodeClass.Variable),
                        Reference(s_broken, "Broken", NodeClass.Variable),
                        Reference(s_badStatus, "BadStatus", NodeClass.Object),
                        Reference(s_paged, "Paged", NodeClass.Object));
                }
                else if (nodeId == s_temp)
                {
                    result = Result(new ByteString(new byte[] { 1 }), Reference(s_unit, "Unit", NodeClass.Variable));
                }
                else if (nodeId == s_paged)
                {
                    result = Result(new ByteString(new byte[] { 2 }));
                }
                else if (nodeId == s_badStatus)
                {
                    result = new BrowseResult { StatusCode = (StatusCode)StatusCodes.BadNodeIdUnknown };
                }
                else if (nodeId == s_run)
                {
                    result = Result(
                        default,
                        Reference(s_runInputs, BrowseNames.InputArguments, NodeClass.Variable),
                        Reference(s_runOutputs, BrowseNames.OutputArguments, NodeClass.Variable),
                        Reference(new NodeId("Run.Other", 1), "Other", NodeClass.Variable));
                }
                else
                {
                    return new BrowseResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<BrowseResult>(Array.Empty<BrowseResult>()) };
                }

                return new BrowseResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<BrowseResult>(new[] { result }) };
            }

            private static ReadResponse Read(NodeId nodeId)
            {
                if (nodeId == s_broken)
                {
                    throw new InvalidOperationException("The read failed.");
                }

                DataValue[] values;
                if (nodeId == s_temp)
                {
                    values = Attributes(DataTypeIds.Float, (byte)(AccessLevels.CurrentRead | AccessLevels.CurrentWrite));
                }
                else if (nodeId == s_unit)
                {
                    values = Attributes(DataTypeIds.String, AccessLevels.None);
                }
                else if (nodeId == s_range)
                {
                    values = Attributes(DataTypeIds.Double, AccessLevels.CurrentRead).Take(2).ToArray();
                }
                else if (nodeId == s_runInputs)
                {
                    ExtensionObject[] arguments =
                    [
                        new ExtensionObject(new Argument { Name = "Setpoint", DataType = DataTypeIds.Double, ValueRank = ValueRanks.Scalar }),
                        new ExtensionObject(new Argument { Name = "Samples", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.OneDimension }),
                        new ExtensionObject(new Argument { Name = string.Empty, DataType = DataTypeIds.Int32 }),
                        new ExtensionObject(new Argument { Name = "Setpoint", DataType = DataTypeIds.Int32 }),
                        new ExtensionObject(new EUInformation())
                    ];
                    values = [new DataValue(Variant.From(new ArrayOf<ExtensionObject>(arguments)))];
                }
                else if (nodeId == s_runOutputs)
                {
                    values = [new DataValue(Variant.From(5))];
                }
                else
                {
                    values = [];
                }

                return new ReadResponse { ResponseHeader = new ResponseHeader(), Results = new ArrayOf<DataValue>(values) };
            }

            private static DataValue[] Attributes(NodeId dataType, byte accessLevel)
            {
                return
                [
                    new DataValue(Variant.From(dataType)),
                    new DataValue(Variant.From(ValueRanks.Scalar)),
                    new DataValue(Variant.From(accessLevel))
                ];
            }

            private static BrowseResult Result(ByteString continuationPoint, params ReferenceDescription[] references)
            {
                return new BrowseResult
                {
                    StatusCode = (StatusCode)StatusCodes.Good,
                    ContinuationPoint = continuationPoint,
                    References = new ArrayOf<ReferenceDescription>(references)
                };
            }

            private static ReferenceDescription Reference(NodeId nodeId, string name, NodeClass nodeClass)
            {
                return Reference(new ExpandedNodeId(nodeId), name, nodeClass);
            }

            private static ReferenceDescription Reference(ExpandedNodeId nodeId, string name, NodeClass nodeClass)
            {
                return new ReferenceDescription
                {
                    NodeId = nodeId,
                    BrowseName = new QualifiedName(name),
                    DisplayName = new LocalizedText(name),
                    NodeClass = nodeClass
                };
            }
        }
    }
}
