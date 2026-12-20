namespace Opc.Ua.Edge.Translator.Tests.Components
{
    using Bunit;
    using Microsoft.Extensions.DependencyInjection;
    using Opc.Ua.Edge.Translator.Components.Pages;
    using Opc.Ua.Edge.Translator.Components.Shared;
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.Tests.Integration;
    using Opc.Ua.Edge.Translator.Tests.TestDrivers;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Component tests for the diagnostics dashboard pages.
    /// <para>
    /// They render against the real <see cref="DiagnosticsService"/> backed by a
    /// live server, so a page that mis-binds a model property fails here rather
    /// than only being noticed in a browser. Each page is also rendered twice
    /// where it has a refresh path, since the auto-refresh timers re-render
    /// continuously in production.
    /// </para>
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class DashboardPageTests : BunitContext, IAsyncLifetime
    {
        private OpcUaServerFixture _fixture;

        public Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();

            Services.AddSingleton<DiagnosticsService>();
            Services.AddSingleton<AddressSpaceService>();

            return Task.CompletedTask;
        }

        async Task IAsyncLifetime.DisposeAsync()
        {
            if (_fixture != null)
            {
                await _fixture.DisposeAsync().ConfigureAwait(false);
                _fixture = null;
            }
        }

        [Fact]
        public void Overview_renders_the_application_identity_and_counters()
        {
            IRenderedComponent<Overview> page = Render<Overview>();

            Assert.Contains("UAEdgeTranslatorTest", page.Markup, System.StringComparison.Ordinal);
            Assert.Contains("Overview", page.Markup, System.StringComparison.Ordinal);

            // The endpoint list is one of the page's headline sections.
            Assert.Contains("opc.tcp://", page.Markup, System.StringComparison.Ordinal);
        }

		[Fact]
		public void Overview_renders_the_version_and_build_number()
		{
			IRenderedComponent<Overview> page = Render<Overview>();

			// major.minor.patch.build, whose last part is the build number shown below it.
			Assert.Matches(@"<span class=""kv-key"">Version</span><span class=""kv-value"">\d+\.\d+\.\d+\.\d+</span>", page.Markup);
			Assert.Contains($"<span class=\"kv-key\">Version</span><span class=\"kv-value\">{AppVersion.Version}</span>", page.Markup, System.StringComparison.Ordinal);
			Assert.Matches(@"<span class=""kv-key"">Build</span><span class=""kv-value mono"">\d+( \([0-9a-f]+\))?</span>", page.Markup);
			Assert.Contains($"<span class=\"kv-key\">Build</span><span class=\"kv-value mono\">{AppVersion.BuildNumber}", page.Markup, System.StringComparison.Ordinal);
		}
        [Fact]
        public void OpcUaSettings_renders_security_policies_and_limits()
        {
            IRenderedComponent<OpcUaSettings> page = Render<OpcUaSettings>();

            Assert.Contains("OPC UA Settings", page.Markup, System.StringComparison.Ordinal);

            // Policies come straight from the running configuration.
            Assert.Contains("None", page.Markup, System.StringComparison.Ordinal);
        }

        [Fact]
        public void Drivers_page_lists_the_registered_driver()
        {
            IRenderedComponent<Drivers> page = Render<Drivers>();

            Assert.Contains("Protocol Drivers", page.Markup, System.StringComparison.Ordinal);

            // The fixture registers MockProtocolDriver, scheme "mock".
            Assert.Contains("mock", page.Markup, System.StringComparison.Ordinal);
        }

        [Fact]
        public void Devices_page_renders_without_any_onboarded_asset()
        {
            // The empty state is the first thing a new operator sees.
            IRenderedComponent<Devices> page = Render<Devices>();

            Assert.Contains("Connected Assets", page.Markup, System.StringComparison.Ordinal);
        }

        private const string AddButton = "button[title^='Create an asset for an endpoint']";

        [Fact]
        public void Devices_add_dialog_suggests_a_name_from_the_endpoint()
        {
            IRenderedComponent<Devices> page = Render<Devices>();

            Assert.Empty(page.FindAll("form.dialog"));
            page.Find(AddButton).Click();

            var inputs = page.FindAll("form.dialog input");
            inputs[0].Input("modbus://192.168.1.10:502");

            Assert.Equal("modbus-192.168.1.10", page.FindAll("form.dialog input")[1].GetAttribute("value"));
        }

        [Fact]
        public void Devices_add_dialog_keeps_a_name_the_user_typed()
        {
            IRenderedComponent<Devices> page = Render<Devices>();
            page.Find(AddButton).Click();

            page.FindAll("form.dialog input")[1].Input("my-plc");
            page.FindAll("form.dialog input")[0].Input("modbus://192.168.1.10:502");

            Assert.Equal("my-plc", page.FindAll("form.dialog input")[1].GetAttribute("value"));
        }

        [Fact]
        public void Devices_add_dialog_closes_on_cancel()
        {
            IRenderedComponent<Devices> page = Render<Devices>();
            page.Find(AddButton).Click();

            page.Find("form.dialog button[type='button']").Click();

            Assert.Empty(page.FindAll("form.dialog"));
        }

        [Fact]
        public void Devices_add_dialog_stays_open_and_reports_why_creating_failed()
        {
            // No driver serves this scheme, so CreateAssetForEndpoint must reject it
            // and the dialog keeps the endpoint for correction.
            IRenderedComponent<Devices> page = Render<Devices>();
            page.Find(AddButton).Click();
            page.FindAll("form.dialog input")[0].Input("nosuchprotocol://10.0.0.1/");

            page.Find("form.dialog").Submit();

            page.WaitForAssertion(() =>
            {
                Assert.Single(page.FindAll("form.dialog"));
                Assert.Contains("failed", page.Find("form.dialog .banner-warning").TextContent, System.StringComparison.Ordinal);
            }, System.TimeSpan.FromSeconds(10));
        }

        private IRenderedComponent<Devices> AddUnbrowsableAsset(FakeThingDescriptionGenerator generator, NoBrowseProtocolDriver driver = null)
        {
            Program.Drivers.Register(driver ?? new NoBrowseProtocolDriver());
            Services.GetRequiredService<DiagnosticsService>().ThingDescriptionGenerator = generator;

            IRenderedComponent<Devices> page = Render<Devices>();
            page.Find(AddButton).Click();
            page.FindAll("form.dialog input")[0].Input(UnbrowsableAssetTests.Endpoint);
            page.FindAll("form.dialog input")[1].Input("nb-dialog");
            page.Find("form.dialog").Submit();

            page.WaitForAssertion(() => Assert.Single(page.FindAll("form.dialog .browse-not-supported")), System.TimeSpan.FromSeconds(10));
            return page;
        }

        [Fact]
        public void Devices_add_dialog_asks_for_make_and_model_when_the_driver_cannot_browse_the_asset()
        {
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(new FakeThingDescriptionGenerator());

            Assert.Equal(NoBrowseProtocolDriver.Reason, page.Find("form.dialog .browse-not-supported").TextContent);
            Assert.Contains("Generate Thing Description", page.Find("form.dialog").TextContent, System.StringComparison.Ordinal);
            Assert.Empty(page.FindAll("form.dialog .copilot-unavailable"));

            // Generate needs both the manufacturer and the model.
            var generate = page.Find("form.dialog button[type='submit']");
            Assert.True(generate.HasAttribute("disabled"));
            page.FindAll("form.dialog input")[0].Input("Acme");
            page.FindAll("form.dialog input")[1].Input("Sensor 9000");
            Assert.False(page.Find("form.dialog button[type='submit']").HasAttribute("disabled"));

            page.Find("form.dialog button[type='button']").Click();
            Assert.Empty(page.FindAll("form.dialog"));
        }

        [Fact]
        public void Devices_add_dialog_explains_when_github_copilot_is_not_configured()
        {
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(new FakeThingDescriptionGenerator { Reason = "COPILOT_GITHUB_TOKEN is not set." });

            page.FindAll("form.dialog input")[0].Input("Acme");
            page.FindAll("form.dialog input")[1].Input("Sensor 9000");

            var unavailable = page.Find("form.dialog .copilot-unavailable");
            Assert.Contains("COPILOT_GITHUB_TOKEN is not set.", unavailable.TextContent, System.StringComparison.Ordinal);
            Assert.Equal("settings", unavailable.QuerySelector("a").GetAttribute("href"));
            Assert.True(page.Find("form.dialog button[type='submit']").HasAttribute("disabled"));
        }

        [Fact]
        public void Devices_add_dialog_creates_the_asset_from_the_reviewed_thing_description()
        {
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(new FakeThingDescriptionGenerator { Json = UnbrowsableAssetTests.ThingDescription("nb-dialog") });

            page.FindAll("form.dialog input")[0].Input("Acme");
            page.FindAll("form.dialog input")[1].Input("Sensor 9000");
            page.Find("form.dialog").Submit();

            page.WaitForAssertion(() => Assert.Single(page.FindAll("form.dialog textarea.dialog-json")), System.TimeSpan.FromSeconds(10));
            Assert.Contains("Acme Sensor 9000", page.Find("form.dialog").TextContent, System.StringComparison.Ordinal);
            Assert.Contains("Acme Sensor from its manual.", page.Find("form.dialog .banner-info").TextContent, System.StringComparison.Ordinal);
            Assert.Contains("fake-model", page.Find("form.dialog .copilot-model").TextContent, System.StringComparison.Ordinal);

            page.Find("form.dialog").Submit();

            page.WaitForAssertion(() =>
            {
                Assert.Empty(page.FindAll("form.dialog"));
                Assert.Contains("Created asset nb-dialog", page.Find(".banner-success").TextContent, System.StringComparison.Ordinal);
            }, System.TimeSpan.FromSeconds(10));
            Assert.Contains(Services.GetRequiredService<DiagnosticsService>().GetWoTFiles(), f => f.Name == "nb-dialog");
        }

        [Fact]
        public void Devices_add_dialog_shows_why_generation_failed_and_can_go_back_from_the_review()
        {
            FakeThingDescriptionGenerator generator = new() { Throw = new System.InvalidOperationException("Copilot is down.") };
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(generator);

            page.FindAll("form.dialog input")[0].Input("Acme");
            page.FindAll("form.dialog input")[1].Input("Sensor 9000");
            page.Find("form.dialog").Submit();

            page.WaitForAssertion(() => Assert.Contains("Copilot is down.", page.Find("form.dialog .banner-warning").TextContent, System.StringComparison.Ordinal), System.TimeSpan.FromSeconds(10));

            generator.Throw = null;
            generator.Json = UnbrowsableAssetTests.ThingDescription("nb-dialog", href: "");
            page.Find("form.dialog").Submit();
            page.WaitForAssertion(() => Assert.Single(page.FindAll("form.dialog textarea.dialog-json")), System.TimeSpan.FromSeconds(10));

            // The driver rejects the edited form, so the review stays open with the reason.
            page.Find("form.dialog").Submit();
            page.WaitForAssertion(() => Assert.Contains("has no href", page.Find("form.dialog .banner-warning").TextContent, System.StringComparison.Ordinal), System.TimeSpan.FromSeconds(10));

            page.FindAll("form.dialog button[type='button']")[0].Click();
            Assert.Single(page.FindAll("form.dialog .browse-not-supported"));
            Assert.Equal("Acme", page.FindAll("form.dialog input")[0].GetAttribute("value"));
        }

        [Fact]
        public void Devices_add_dialog_prefills_the_make_and_model_the_asset_reports()
        {
            NoBrowseProtocolDriver driver = new() { Identity = (_, _) => Task.FromResult(new AssetIdentity("Acme", "Sensor 9000", "1.2.3")) };
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(new FakeThingDescriptionGenerator(), driver);

            page.WaitForAssertion(() => Assert.Equal("Acme", page.FindAll("form.dialog input")[0].GetAttribute("value")), System.TimeSpan.FromSeconds(10));
            Assert.Equal("Sensor 9000", page.FindAll("form.dialog input")[1].GetAttribute("value"));
            Assert.Equal("1.2.3", page.FindAll("form.dialog input")[2].GetAttribute("value"));
            Assert.Contains("The asset reported its make and model", page.Find("form.dialog .asset-identity").TextContent, System.StringComparison.Ordinal);
            Assert.False(page.Find("form.dialog button[type='submit']").HasAttribute("disabled"));
        }

        [Fact]
        public void Devices_add_dialog_keeps_what_the_user_typed_while_the_asset_is_queried()
        {
            TaskCompletionSource<AssetIdentity> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            NoBrowseProtocolDriver driver = new() { Identity = (_, _) => answer.Task };
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(new FakeThingDescriptionGenerator(), driver);

            Assert.Contains("Reading the make and model", page.Find("form.dialog .dialog-progress.asset-identity").TextContent, System.StringComparison.Ordinal);
            page.FindAll("form.dialog input")[0].Input("My Vendor");

            answer.SetResult(new AssetIdentity("Acme", "Sensor 9000", null));

            page.WaitForAssertion(() => Assert.Equal("Sensor 9000", page.FindAll("form.dialog input")[1].GetAttribute("value")), System.TimeSpan.FromSeconds(10));
            Assert.Equal("My Vendor", page.FindAll("form.dialog input")[0].GetAttribute("value"));
            Assert.Empty(page.FindAll("form.dialog .dialog-progress.asset-identity"));
        }

        [Fact]
        public void Devices_add_dialog_says_when_the_asset_does_not_report_its_make_and_model()
        {
            NoBrowseProtocolDriver driver = new() { Identity = (_, _) => Task.FromException<AssetIdentity>(new System.IO.IOException("Connection refused.")) };
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(new FakeThingDescriptionGenerator(), driver);

            page.WaitForAssertion(() => Assert.Contains("did not report its make and model", page.Find("form.dialog .asset-identity").TextContent, System.StringComparison.Ordinal), System.TimeSpan.FromSeconds(10));
            Assert.Null(page.FindAll("form.dialog input")[0].GetAttribute("value"));
            Assert.True(page.Find("form.dialog button[type='submit']").HasAttribute("disabled"));
        }

        [Fact]
        public void Devices_add_dialog_cancels_the_identity_query_when_it_is_closed()
        {
            TaskCompletionSource<AssetIdentity> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observed = default;
            NoBrowseProtocolDriver driver = new() { Identity = (_, ct) => { observed = ct; return answer.Task; } };
            IRenderedComponent<Devices> page = AddUnbrowsableAsset(new FakeThingDescriptionGenerator(), driver);

            page.Find("form.dialog button[type='button']").Click();

            Assert.Empty(page.FindAll("form.dialog"));
            Assert.True(observed.IsCancellationRequested);
            answer.SetResult(new AssetIdentity("Acme", "Sensor 9000", null));
        }

        [Fact]
        public void Certificates_page_renders_the_application_certificate()
        {
            IRenderedComponent<Certificates> page = Render<Certificates>();

            Assert.Contains("Certificates", page.Markup, System.StringComparison.Ordinal);

            // The server generates its own certificate at fixture startup.
            Assert.Contains("UAEdgeTranslatorTest", page.Markup, System.StringComparison.Ordinal);
        }

        [Fact]
        public void WotFiles_page_renders_its_empty_state()
        {
            IRenderedComponent<WotFiles> page = Render<WotFiles>();

            Assert.Contains("WoT Files", page.Markup, System.StringComparison.Ordinal);
        }

        private const string ExportTd = "{ \"@context\": [\"https://www.w3.org/2022/wot/td/v1.1\"], \"@type\": [\"Thing\"], \"name\": \"export-me\", \"title\": \"Export me\", \"base\": \"mock://127.0.0.1:1234/1\", \"securityDefinitions\": { \"nosec_sc\": { \"scheme\": \"nosec\" } }, \"security\": [\"nosec_sc\"], \"properties\": {} }";

        [Fact]
        public void WotFiles_page_offers_an_export_link_for_the_selected_file()
        {
            // A name with a space, as WoT files exported from TIA Portal have.
            System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "settings", "Export me.jsonld"), ExportTd);

            IRenderedComponent<WotFiles> page = Render<WotFiles>();

            var link = page.Find("a[download]");
            Assert.Equal("wot/download/Export%20me.jsonld", link.GetAttribute("href"));
            Assert.Equal("Export me.jsonld", link.GetAttribute("download"));
        }

        [Fact]
        public void A_wot_file_is_served_for_export()
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "settings", "Export me.jsonld"), ExportTd);

            WoTFileDownload file = Services.GetRequiredService<DiagnosticsService>().GetWoTFileDownload("Export me.jsonld");

            Assert.NotNull(file);
            Assert.Equal("Export me.jsonld", file.FileName);
            Assert.Equal("application/td+json", file.ContentType);
            Assert.Equal(ExportTd, System.Text.Encoding.UTF8.GetString(file.Content));
        }

        [Theory]
        [InlineData("missing.jsonld")]
        [InlineData("../Ua.Edge.Translator.Config.xml")]
        [InlineData("../settings/Export me.jsonld")]
        [InlineData("Export me.json")]
        [InlineData("")]
        public void Only_wot_files_in_the_settings_folder_are_served_for_export(string fileName)
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "settings", "Export me.jsonld"), ExportTd);

            Assert.Null(Services.GetRequiredService<DiagnosticsService>().GetWoTFileDownload(fileName));
        }

        [Fact]
        public void Pages_can_be_re_rendered_without_throwing()
        {
            // The dashboard re-renders on a timer; a page that only survives its
            // first render would fail seconds after being opened.
            IRenderedComponent<Overview> overview = Render<Overview>();
            overview.Render();

            IRenderedComponent<Drivers> drivers = Render<Drivers>();
            drivers.Render();

            Assert.NotEmpty(overview.Markup);
            Assert.NotEmpty(drivers.Markup);
        }

        [Fact]
        public void Disposable_pages_release_their_timers()
        {
            // Overview / Devices / Certificates own a PeriodicTimer; disposing
            // must not throw or the circuit teardown breaks.
            IRenderedComponent<Overview> overview = Render<Overview>();
            IRenderedComponent<Devices> devices = Render<Devices>();
            IRenderedComponent<Certificates> certificates = Render<Certificates>();

            overview.Instance.Dispose();
            devices.Instance.Dispose();
            certificates.Instance.Dispose();
        }

        [Theory]
        [InlineData("connected", "Connected")]
        [InlineData("disconnected", "Disconnected")]
        [InlineData("", "")]
        public void StatusPill_renders_its_label(string status, string label)
        {
            IRenderedComponent<StatusPill> pill = Render<StatusPill>(p => p
                .Add(c => c.Status, status)
                .Add(c => c.Label, label));

            Assert.NotNull(pill.Markup);

            if (!string.IsNullOrEmpty(label))
            {
                Assert.Contains(label, pill.Markup, System.StringComparison.Ordinal);
            }
        }

        [Fact]
        public void PageHeader_renders_title_subtitle_and_refresh_button()
        {
            IRenderedComponent<PageHeader> header = Render<PageHeader>(p => p
                .Add(c => c.Title, "A Title")
                .Add(c => c.Subtitle, "A subtitle")
                .Add(c => c.OnRefresh, () => { }));

            Assert.Contains("A Title", header.Markup, System.StringComparison.Ordinal);
            Assert.Contains("A subtitle", header.Markup, System.StringComparison.Ordinal);
            Assert.Contains("btn-refresh", header.Markup, System.StringComparison.Ordinal);
        }

        [Fact]
        public void PageHeader_omits_the_refresh_button_when_no_handler_is_supplied()
        {
            IRenderedComponent<PageHeader> header = Render<PageHeader>(p => p
                .Add(c => c.Title, "No Refresh"));

            Assert.Contains("No Refresh", header.Markup, System.StringComparison.Ordinal);
            Assert.DoesNotContain("btn-refresh", header.Markup, System.StringComparison.Ordinal);
        }
    }
}
