namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Text;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The PI driver's authentication from the PIWEBAPI_* environment variables. The variables are
    /// process-wide, so these tests run in the non-parallel collection and restore them afterwards.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class PIAuthenticationTests : IDisposable
    {
        private const string BaseUrl = "http://pi.example.com/piwebapi";
        private const string WebId = "F1AbEfLbwwL8F6EiShvDV-QH70AAAAAAAAAAAAAAAAAAAAAA";
        private static readonly string[] s_variables = ["PIWEBAPI_AUTH", "PIWEBAPI_USERNAME", "PIWEBAPI_PASSWORD", "PIWEBAPI_BEARER_TOKEN"];

        private readonly Dictionary<string, string> _previous = s_variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

        public PIAuthenticationTests()
        {
            foreach (string variable in s_variables)
            {
                Environment.SetEnvironmentVariable(variable, null);
            }
        }

        public void Dispose()
        {
            foreach (KeyValuePair<string, string> variable in _previous)
            {
                Environment.SetEnvironmentVariable(variable.Key, variable.Value);
            }
        }

        private static void Set(string auth, string user = null, string password = null, string token = null)
        {
            Environment.SetEnvironmentVariable("PIWEBAPI_AUTH", auth);
            Environment.SetEnvironmentVariable("PIWEBAPI_USERNAME", user);
            Environment.SetEnvironmentVariable("PIWEBAPI_PASSWORD", password);
            Environment.SetEnvironmentVariable("PIWEBAPI_BEARER_TOKEN", token);
        }

        private static async Task<PIFakeHandler> ConnectAndReadAsync()
        {
            var server = new PIFakeHandler(r => (HttpStatusCode.OK, """{ "Timestamp": "2024-01-01T09:00:00Z", "Value": 1.5 }"""));
            var asset = new PIAsset(server);
            await asset.ConnectAsync(BaseUrl, 0);
            Assert.True(asset.IsConnected);
            Assert.Equal(1.5f, Assert.IsType<AssetValue>(await asset.ReadAsync(new AssetTag { Name = "t", Address = WebId, Type = "Float" })).Value);
            return server;
        }

        [Fact]
        public async Task Basic_authentication_sends_the_credentials_with_every_request()
        {
            Set(" Basic ", "operator", "s3cret:x");

            PIFakeHandler server = await ConnectAndReadAsync();

            string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("operator:s3cret:x"));
            Assert.Equal(2, server.Requests.Count);
            Assert.All(server.Requests, r => Assert.Equal(expected, r.Authorization));
        }

        [Fact]
        public async Task Bearer_authentication_sends_the_token_with_every_request()
        {
            Set("BEARER", token: "eyJ.token");

            PIFakeHandler server = await ConnectAndReadAsync();

            Assert.All(server.Requests, r => Assert.Equal("Bearer eyJ.token", r.Authorization));
        }

        [Fact]
        public async Task Without_an_authentication_mode_no_credentials_are_sent()
        {
            Set("kerberos", "operator", "secret", "token");

            PIFakeHandler server = await ConnectAndReadAsync();

            Assert.All(server.Requests, r => Assert.Null(r.Authorization));
        }

        [Theory]
        [InlineData("basic", null, "secret", null, "PIWEBAPI_USERNAME and PIWEBAPI_PASSWORD")]
        [InlineData("basic", " ", "secret", null, "PIWEBAPI_USERNAME and PIWEBAPI_PASSWORD")]
        [InlineData("basic", "operator", null, null, "PIWEBAPI_USERNAME and PIWEBAPI_PASSWORD")]
        [InlineData("bearer", null, null, null, "PIWEBAPI_BEARER_TOKEN")]
        [InlineData("bearer", null, null, " ", "PIWEBAPI_BEARER_TOKEN")]
        public async Task Missing_credentials_fail_the_connect(string auth, string user, string password, string token, string message)
        {
            Set(auth, user, password, token);
            var server = new PIFakeHandler(r => (HttpStatusCode.OK, null));
            var asset = new PIAsset(server);

            Exception error = await Assert.ThrowsAsync<Exception>(() => asset.ConnectAsync(BaseUrl, 0));

            Assert.Contains(message, error.Message, StringComparison.Ordinal);
            Assert.False(asset.IsConnected);
            Assert.Empty(server.Requests);
        }

        [Fact]
        public void Applying_the_environment_clears_previous_credentials()
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "stale");
            var asset = new PIAsset(new PIFakeHandler(r => (HttpStatusCode.OK, null)));

            asset.ApplyAuthFromEnvironment(client);

            Assert.Null(client.DefaultRequestHeaders.Authorization);
            Assert.Throws<ArgumentNullException>(() => asset.ApplyAuthFromEnvironment(null));
        }

        [Fact]
        public async Task Browsing_sends_the_credentials_from_the_environment()
        {
            Set("bearer", token: "browse-token");
            using var server = new RecordingHttpServer();
            server.Respond("GET", "/piwebapi/elements", """{ "WebId": "E0" }""")
                .Respond("GET", "/piwebapi/elements/E0", """{ "Name": "Plant" }""")
                .Respond("GET", "/piwebapi/elements/E0/attributes", """{ "Items": [ { "Name": "Temp", "WebId": "A1" } ] }""")
                .Respond("GET", "/piwebapi/elements/E0/elements", """{ "Items": [] }""");

            ThingDescription td = await new PIProtocolDriver().BrowseAndGenerateTDAsync("Plant", server.BaseUrl + @"/piwebapi#\\AF\Db\Plant");

            Assert.Equal(["Plant.Temp"], td.Properties.Keys);
            Assert.Equal(4, server.Requests.Count);
            Assert.All(server.Requests, r => Assert.Equal("Bearer browse-token", r.Authorization));
        }
    }
}
