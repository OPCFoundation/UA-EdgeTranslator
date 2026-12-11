namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Generation;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Tests.TestDrivers;
    using System;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// An asset whose driver cannot browse it is not created with an empty Thing Description:
    /// CreateAssetForEndpoint reports BadNotImplemented, and the asset is created from the Thing
    /// Description generated (and reviewed) for it instead.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class UnbrowsableAssetTests : IAsyncLifetime
    {
        public const string Endpoint = "nobrowse://10.0.0.7:1502/1";

        private OpcUaServerFixture _fixture;
        private DiagnosticsService _diagnostics;

        public Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();
            Program.Drivers.Register(new NoBrowseProtocolDriver());
            _diagnostics = new DiagnosticsService();
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_fixture != null)
            {
                await _fixture.DisposeAsync().ConfigureAwait(false);
                _fixture = null;
            }
        }

        public static string ThingDescription(string name, string endpoint = Endpoint, string href = "/temperature") => $$"""
            {
              "@context": ["https://www.w3.org/2022/wot/td/v1.1"],
              "id": "urn:{{name}}",
              "securityDefinitions": {"nosec_sc": {"scheme": "nosec"} },
              "security": ["nosec_sc"],
              "@type": ["Thing"],
              "name": "{{name}}",
              "base": "{{endpoint}}",
              "title": "Acme Sensor",
              "properties": {
                "temperature": {"type": "number", "readOnly": true, "forms": [{"href": "{{href}}", "type": "xsd:float", "pollingTime": 1000}]}
              }
            }
            """;

        [Fact]
        public async Task Creating_an_unbrowsable_asset_reports_that_browsing_is_not_supported_and_creates_nothing()
        {
            CreateAssetOutcome outcome = await _diagnostics.CreateAssetForEndpointAsync("nb0", Endpoint);

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.BrowseNotSupported);
            Assert.Equal(NoBrowseProtocolDriver.Reason, outcome.Error);
            Assert.DoesNotContain(_diagnostics.GetConnectedDevices(), d => d.Name == "nb0");
            Assert.False(File.Exists(Path.Combine("settings", "nb0.jsonld")));
        }

        [Fact]
        public async Task Other_create_failures_are_not_reported_as_browse_not_supported()
        {
            CreateAssetOutcome outcome = await _diagnostics.CreateAssetForEndpointAsync("nb0", "nosuchprotocol://10.0.0.7/");

            Assert.False(outcome.Succeeded);
            Assert.False(outcome.BrowseNotSupported);
        }

        [Fact]
        public async Task An_unbrowsable_asset_is_created_from_its_thing_description()
        {
            string error = await _diagnostics.CreateAssetFromThingDescriptionAsync(ThingDescription("nb1"));

            Assert.Null(error);

            // The fixture disables the asset connection test, so the asset shows up by its WoT file.
            Assert.True(File.Exists(Path.Combine("settings", "nb1.jsonld")));
            Assert.Contains(_diagnostics.GetWoTFiles(), f => f.Name == "nb1");

            string duplicate = await _diagnostics.CreateAssetFromThingDescriptionAsync(ThingDescription("nb1"));
            Assert.Contains("already exists", duplicate, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("{ not json", "not valid JSON")]
        [InlineData("bad name", "needs a name")]
        [InlineData("no driver", "No driver installed")]
        [InlineData("blocked host", "blocked")]
        [InlineData("bad form", "has no href")]
        public async Task A_thing_description_that_cannot_be_onboarded_is_rejected(string kind, string reason)
        {
            string td = kind switch
            {
                "bad name" => ThingDescription("bad name"),
                "no driver" => ThingDescription("nb2", "nosuchprotocol://10.0.0.7/"),
                "blocked host" => ThingDescription("nb2", "nobrowse://169.254.169.254:1502/1"),
                "bad form" => ThingDescription("nb2", href: ""),
                _ => kind
            };

            string error = await _diagnostics.CreateAssetFromThingDescriptionAsync(td);

            Assert.NotNull(error);
            Assert.Contains(reason, error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_diagnostics.GetWoTFiles(), f => f.Name == "nb2" || f.Name == "bad name");
        }

        [Fact]
        public async Task Generation_uses_the_driver_of_the_endpoint_and_reports_failures()
        {
            FakeThingDescriptionGenerator generator = new() { Json = ThingDescription("nb3") };
            _diagnostics.ThingDescriptionGenerator = generator;

            ThingDescriptionGenerationResult result = await _diagnostics.GenerateThingDescriptionAsync(new ThingDescriptionRequest("nb3", Endpoint, "Acme", "Sensor"), null, CancellationToken.None);
            ThingDescriptionGenerationResult noDriver = await _diagnostics.GenerateThingDescriptionAsync(new ThingDescriptionRequest("nb3", "nosuchprotocol://10.0.0.7/", "Acme", "Sensor"), null, CancellationToken.None);
            generator.Throw = new InvalidOperationException("boom");
            ThingDescriptionGenerationResult thrown = await _diagnostics.GenerateThingDescriptionAsync(new ThingDescriptionRequest("nb3", Endpoint, "Acme", "Sensor"), null, CancellationToken.None);
            generator.Reason = "No token.";
            ThingDescriptionGenerationResult unavailable = await _diagnostics.GenerateThingDescriptionAsync(new ThingDescriptionRequest("nb3", Endpoint, "Acme", "Sensor"), null, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(NoBrowseProtocolDriver.NoBrowseScheme, generator.LastDriver.Scheme);
            Assert.Contains("No driver installed", noDriver.Error, StringComparison.Ordinal);
            Assert.Contains("boom", thrown.Error, StringComparison.Ordinal);
            Assert.Equal("No token.", unavailable.Error);
            Assert.False(_diagnostics.CanGenerateThingDescription(out string reason));
            Assert.Equal("No token.", reason);
        }

        [Fact]
        public async Task Stopping_generation_cancels_it()
        {
            _diagnostics.ThingDescriptionGenerator = new FakeThingDescriptionGenerator { Throw = new OperationCanceledException() };
            using CancellationTokenSource cts = new();
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _diagnostics.GenerateThingDescriptionAsync(new ThingDescriptionRequest("nb4", Endpoint, "Acme", "Sensor"), null, cts.Token));
        }
    }

    /// <summary>Stands in for GitHub Copilot: returns a fixed Thing Description.</summary>
    public sealed class FakeThingDescriptionGenerator : IThingDescriptionGenerator
    {
        public string Json { get; set; }

        public string Reason { get; set; }

        public Exception Throw { get; set; }

        public IProtocolDriver LastDriver { get; private set; }

        public string Model { get; set; } = "fake-model";

        public bool IsAvailable(out string reason)
        {
            reason = Reason;
            return Reason == null;
        }

        public Task<ThingDescriptionGenerationResult> GenerateAsync(ThingDescriptionRequest request, IProtocolDriver driver, IProgress<string> progress, CancellationToken cancellationToken)
        {
            LastDriver = driver;
            if (Throw != null)
            {
                throw Throw;
            }

            progress?.Report("Generating\u2026");
            return Task.FromResult(new ThingDescriptionGenerationResult(true, Json, 1, "Acme Sensor from its manual.", null, Model));
        }
    }
}
