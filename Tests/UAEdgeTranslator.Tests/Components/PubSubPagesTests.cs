namespace Opc.Ua.Edge.Translator.Tests.Components
{
    using AngleSharp.Dom;
    using Bunit;
    using Microsoft.AspNetCore.Components.Forms;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Opc.Ua.Edge.Translator.Components.Layout;
    using Opc.Ua.Edge.Translator.Components.Pages;
    using Opc.Ua.Edge.Translator.PubSub;
    using Opc.Ua.Edge.Translator.Tests.PubSub;
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Xunit;
    using static Opc.Ua.Edge.Translator.Tests.PubSub.PubSubTest;

    /// <summary>The Publishing and Control tabs, with a running service and fake brokers.</summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class PubSubPagesTests : BunitContext, IAsyncLifetime
    {
        private readonly PubSubEnvironment _environment = new(("PUBLISHING_DIAGNOSTICS_MESSAGES", "0"), ("PUBLISHING_SEND_INTERVAL", "0"));
        private readonly string _ignoreProvisioning = Environment.GetEnvironmentVariable("IGNORE_PROVISIONING_MODE");
        private readonly string _previousDirectory = Directory.GetCurrentDirectory();
        private readonly TemporaryFolder _folder = new();
        private readonly FakeDataSource _source = new();
        private readonly ConcurrentQueue<FakeBrokerClient> _clients = new();
        private TranslatorSettings _settings;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(_folder.Path);
            Directory.SetCurrentDirectory(_folder.Path);
            await ProvisioningAsync(false);
            _settings = new TranslatorSettings(Path.Combine(_folder.Path, TranslatorSettings.FileName));
            _settings.Load();
            Services.AddSingleton(_settings);
        }

        async Task IAsyncLifetime.DisposeAsync()
        {
            await PubSubService.StopCurrentAsync();
            await ProvisioningAsync(true, _ignoreProvisioning);
            Directory.SetCurrentDirectory(_previousDirectory);
            _folder.Dispose();
            _environment.Dispose();
        }

        // The gate caches its answer for a moment.
        private static async Task ProvisioningAsync(bool isActive, string value = null)
        {
            Environment.SetEnvironmentVariable("IGNORE_PROVISIONING_MODE", isActive ? value : "1");
            await Task.Delay(1100);
        }

        private async Task StartAsync()
        {
            PubSubService.Current = new PubSubService(() => _source, (options, name, _) =>
            {
                var client = new FakeBrokerClient(options, name);
                _clients.Enqueue(client);
                return client;
            });
            await PubSubService.Current.RestartAsync();
        }

        private static string Stat(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> page, string label) =>
            page.FindAll(".stat").Single(s => s.QuerySelector(".stat-label").TextContent == label).QuerySelector(".stat-value").TextContent;

        private static IElement Button(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> page, string text) =>
            page.FindAll("button").First(b => b.TextContent.Trim() == text);

        [Fact]
        public async Task Publishing_is_turned_on_with_its_settings()
        {
            await StartAsync();
            IRenderedComponent<Publishing> page = Render<Publishing>();
            Assert.Contains("Publishing is off.", page.Markup, StringComparison.Ordinal);
            Assert.All(PubSubSettings.PublishingCategories, c => Assert.Contains(page.FindAll("h2"), h => h.TextContent == c));

            page.Find("form").Submit();
            page.WaitForAssertion(() => Assert.Contains("Nothing was changed.", page.Find(".banner-success").TextContent, StringComparison.Ordinal));

            page.Find("#PUBLISHING_ENABLED").Change(true);
            page.Find("form").Submit();
            page.WaitForAssertion(() => Assert.Contains("Not running", page.Markup, StringComparison.Ordinal));

            page.Find("#PUBSUB_DATA_BROKER_URL").Input("broker.local");
            page.Find("#PUBSUB_DATA_PASSWORD").Input("secret");
            page.Find("#PUBSUB_DATA_PROTOCOL").Change("Kafka");
            page.Find("form").Submit();
            page.WaitForAssertion(() => Assert.DoesNotContain("Not running", page.Markup, StringComparison.Ordinal));
            Assert.Equal("broker.local", Environment.GetEnvironmentVariable("PUBSUB_DATA_BROKER_URL"));
            Assert.Equal(string.Empty, page.Find("#PUBSUB_DATA_PASSWORD").GetAttribute("value") ?? string.Empty);
            Assert.DoesNotContain("secret", page.Markup, StringComparison.Ordinal);
            Assert.Equal("unchanged", page.Find("#PUBSUB_DATA_PASSWORD").GetAttribute("placeholder"));

            PubSubService.Current.Publisher.Publish(DataSet("temperature", 1.5), PublishReason.Always);
            await WaitForAsync(() => _clients.Any(c => c.Sent.Any()), "the message");
            page.WaitForAssertion(() =>
            {
                Button(page, "Refresh").Click();
                Assert.NotEqual("0", Stat(page, "Messages sent"));
            });
            Assert.Contains(page.FindAll("tbody tr"), r => r.TextContent.Contains("Connected", StringComparison.Ordinal) && r.TextContent.Contains("broker.local", StringComparison.Ordinal));

            page.FindAll("button.btn-clear")[0].Click();
            Assert.Equal("not set", page.Find("#PUBSUB_DATA_PASSWORD").GetAttribute("placeholder"));
            page.Find("form").Submit();
            page.WaitForAssertion(() => Assert.False(_settings.Get("PUBSUB_DATA_PASSWORD").HasValue));

            page.WaitForAssertion(() => Assert.False(Button(page, "Save and apply").HasAttribute("disabled")));
            page.Find("#PUBLISHING_SEND_INTERVAL").Input("soon");
            page.Find("form").Submit();
            page.WaitForAssertion(() => Assert.Contains("PUBLISHING_SEND_INTERVAL", page.Find("form").ParentElement.QuerySelector(".banner-warning").TextContent, StringComparison.Ordinal));

            page.FindAll("tr").Single(r => r.QuerySelector("#PUBLISHING_ENABLED") != null).QuerySelectorAll("button").Single(b => b.TextContent == "Reset").Click();
            page.WaitForAssertion(() => Assert.Contains("Publishing is off.", page.Markup, StringComparison.Ordinal));
        }

        [Fact]
        public void Publishing_settings_are_saved_from_the_page_header() => AssertSavedFromHeader(Render<Publishing>());

        [Fact]
        public void Control_settings_are_saved_from_the_page_header() => AssertSavedFromHeader(Render<Control>());

        private static void AssertSavedFromHeader(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> page)
        {
            IElement save = Assert.Single(page.FindAll("button[type=submit]"));
            Assert.Equal("Save and apply", save.TextContent.Trim());
            Assert.NotNull(save.Closest(".page-header .page-actions"));
            Assert.Equal(page.Find("form").Id, save.GetAttribute("form"));

            page.Find("form").Submit();
            page.WaitForAssertion(() => Assert.Contains("Nothing was changed.", page.Find(".page-header + .banner").TextContent, StringComparison.Ordinal));
        }

        [Fact]
        public async Task Publishing_shows_what_keeps_values_back()
        {
            Environment.SetEnvironmentVariable("PUBLISHING_ENABLED", "true");
            Environment.SetEnvironmentVariable("PUBSUB_DATA_BROKER_URL", "broker.local");
            _settings.Load();
            await StartAsync();
            PubSubService.Current.Paused.Pause([_source.GetPublishableNodes()[0]]);
            FakeBrokerClient client = _clients.First();
            client.IsConnected = false;
            client.LastError = "refused";
            await ProvisioningAsync(true);

            IRenderedComponent<Publishing> page = Render<Publishing>();

            Assert.Contains(page.FindAll(".banner-warning"), b => b.TextContent.Contains("Provisioning mode", StringComparison.Ordinal));
            Assert.Contains("refused", page.Markup, StringComparison.Ordinal);
            Assert.Contains("Disconnected", page.Markup, StringComparison.Ordinal);
            Assert.True(page.Find("#PUBLISHING_ENABLED").HasAttribute("checked"));
            Assert.True(page.Find("#PUBSUB_DATA_USE_TLS").HasAttribute("checked"));
            Assert.False(page.Find("#PUBLISHING_METADATA").HasAttribute("checked"));

            Button(page, "Resume all").Click();
            Assert.Equal(0, PubSubService.Current.PausedNodeCount);
            Assert.DoesNotContain("Resume all", page.Markup, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Control_shows_the_commands_it_executed()
        {
            IRenderedComponent<Control> page = Render<Control>();
            Assert.Contains("Control is off.", page.Markup, StringComparison.Ordinal);

            Environment.SetEnvironmentVariable("CONTROL_ENABLED", "1");
            await StartAsync();
            Button(page, "Refresh").Click();
            Assert.Contains("Not running", page.Markup, StringComparison.Ordinal);

            Environment.SetEnvironmentVariable("PUBSUB_COMMANDS_BROKER_URL", "broker.local");
            await StartAsync();
            Button(page, "Refresh").Click();
            Assert.Contains("No command was executed yet.", page.Markup, StringComparison.Ordinal);

            FakeBrokerClient client = _clients.Last();
            string node = _source.GetPublishableNodes()[0];
            client.Receive("commands", $$$"""{"MessageType":"ua-action-request","Messages":[{"ActionTargetId":1,"Payload":{"NodeId":"{{{node}}}"}}]}""");
            client.Receive("commands", """{"MessageType":"ua-action-request","Messages":[{"ActionTargetId":9,"Payload":{}}]}""");
            await WaitForAsync(() => PubSubService.Current.ControlDiagnostics.Recent.Count == 2, "the commands");
            await ProvisioningAsync(true);
            Button(page, "Refresh").Click();

            Assert.Equal("1", Stat(page, "Succeeded"));
            Assert.Equal("1", Stat(page, "Failed"));
            Assert.Single(page.FindAll(".pill-red"));
            Assert.Contains(page.FindAll("td"), td => td.TextContent == node);
            Assert.Contains("Provisioning mode", page.Markup, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Responses_that_cannot_be_sent_are_shown()
        {
            Environment.SetEnvironmentVariable("CONTROL_ENABLED", "1");
            Environment.SetEnvironmentVariable("PUBSUB_COMMANDS_BROKER_URL", "broker.local");
            await StartAsync();
            FakeBrokerClient client = _clients.Last();
            client.Failure = new IOException("refused");
            client.Receive("commands", """{"MessageType":"ua-action-request","Messages":[{"ActionTargetId":9,"Payload":{}}]}""");
            await WaitForAsync(() => PubSubService.Current.ControlDiagnostics.ResponseFailures > 0, "the failure");

            Assert.Contains("1 responses could not be sent.", Render<Control>().Markup, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_client_certificate_is_uploaded()
        {
            await StartAsync();
            IRenderedComponent<Publishing> page = Render<Publishing>();
            Assert.Contains("Current certificate: ", page.Markup, StringComparison.Ordinal);
            byte[] file = BrokerClientCertificateTests.CreatePkcs12("secret");

            page.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary(file, "client.pfx"));
            page.WaitForAssertion(() => Assert.Contains("client.pfx could not be used", page.Markup, StringComparison.Ordinal));

            page.Find("input[aria-label='Password of the certificate file']").Input("secret");
            page.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary(file, "client.pfx"));
            page.WaitForAssertion(() => Assert.Contains("client.pfx was saved.", page.Markup, StringComparison.Ordinal));
            Assert.Contains("CN=broker client", page.Markup, StringComparison.Ordinal);
        }

        [Fact]
        public void The_tabs_are_in_the_menu()
        {
            IRenderedComponent<MainLayout> layout = Render<MainLayout>();

            Assert.Contains("Publishing", layout.Find("a[href=publishing]").TextContent, StringComparison.Ordinal);
            Assert.Contains("Control", layout.Find("a[href=control]").TextContent, StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_service_starts_and_stops_with_the_server()
        {
            var services = new ServiceCollection();
            var application = new HostedOpcUaApplication(Program.Telemetry);
            services.AddPubSub(application);
            await using ServiceProvider provider = services.BuildServiceProvider();
            IHostedService hosted = Assert.Single(provider.GetServices<IHostedService>());
            await hosted.StartAsync(default);

            await Assert.Single(application.StartupTasks)(null);
            Assert.NotNull(PubSubService.Current);
            Assert.Null(PubSubService.Current.ConfigurationError);

            await hosted.StopAsync(default);
            Assert.Null(PubSubService.Current);
        }
    }
}
