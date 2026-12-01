namespace Opc.Ua.Edge.Translator.Tests
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using Xunit;

    /// <summary>
    /// Resolves every Form of the OPC DA, OPC A&amp;E and OPC HDA samples as the drivers do, so the samples stay
    /// valid Thing Descriptions of their bindings.
    /// </summary>
    public sealed class OpcClassicSampleTests
    {
        private static ThingDescription Load(string fileName)
        {
            string path = Path.Combine(FindRepoFolder("Samples"), fileName);
            return JsonConvert.DeserializeObject<ThingDescription>(File.ReadAllText(path));
        }

        private static OpcClassicServer Server(ThingDescription td, string scheme)
        {
            Assert.Null(OpcClassicUri.TryParseServer(td.Base, scheme, null, out OpcClassicServer server));
            Assert.False(server.IsLegacy);
            return server;
        }

        [Fact]
        public void Every_form_of_the_OPC_DA_sample_resolves()
        {
            ThingDescription td = Load("Matrikon OPC DA Simulation Server.td.jsonld");
            OpcClassicServer server = Server(td, "opcda");
            List<OpcDaTagConfig> configs = new();

            foreach ((string name, Property property) in td.Properties)
            {
                Assert.NotEmpty(property.Forms);
                foreach (object form in property.Forms)
                {
                    string problem = OpcClassicOps.ReadForm<OpcDaForm>(form).Resolve(server, property, out OpcDaTagConfig config);
                    Assert.True(problem == null, $"{name}: {problem}");
                    configs.Add(config);
                }
            }

            Assert.Single(configs, config => config.IsServer);
            Assert.Contains(configs, config => config.IsArray);
            Assert.Contains(configs, config => config.Write && !config.Read);
            Assert.Contains(configs, config => config.ItemId?.Contains(' ', StringComparison.Ordinal) == true);
        }

        [Fact]
        public void Every_form_of_the_OPC_AE_sample_resolves()
        {
            ThingDescription td = Load("Matrikon OPC A&E Simulation Server.td.jsonld");
            OpcClassicServer server = Server(td, "opcae");

            foreach ((string name, Property property) in td.Properties)
            {
                foreach (object form in property.Forms)
                {
                    string problem = OpcClassicOps.ReadForm<OpcAeForm>(form).ResolveProperty(server, property, out _);
                    Assert.True(problem == null, $"{name}: {problem}");
                }
            }

            TDEvent alarms = Assert.Single(td.Events).Value;
            OpcAeForm eventForm = OpcClassicOps.ReadForm<OpcAeForm>(Assert.Single(alarms.Forms));
            Assert.Null(eventForm.ResolveEvent(server, out OpcAeSubscriptionConfig subscription));
            Assert.Equal(7, subscription.EventTypes);
            Assert.True(subscription.Refresh);
            Assert.Equal(0, subscription.RequiredFilters());
        }

        [Fact]
        public void Every_form_of_the_OPC_HDA_sample_resolves()
        {
            ThingDescription td = Load("OPC HDA Historian.td.jsonld");
            OpcClassicServer server = Server(td, "opchda");
            List<OpcHdaTagConfig> configs = new();

            foreach ((string name, Property property) in td.Properties)
            {
                Assert.True(property.ReadOnly, name);
                foreach (object form in property.Forms)
                {
                    string problem = OpcClassicOps.ReadForm<OpcHdaForm>(form).Resolve(server, property, out OpcHdaTagConfig config);
                    Assert.True(problem == null, $"{name}: {problem}");
                    configs.Add(config);
                }
            }

            Assert.Single(configs, config => config.IsServer);
            Assert.Contains(configs, config => config.ItemId == "Plant1.Unit3.Reactor/Temperature" && config.Observe);
            Assert.Equal("m3/h", td.Properties["FlowRate"].Unit);
            Assert.True(configs.Where(config => config.Observe).All(config => OpcHdaMapping.PollingInterval(config) >= 1000));
        }

        private static string FindRepoFolder(string folderName)
        {
            DirectoryInfo directory = new(AppContext.BaseDirectory);

            while (directory is not null)
            {
                string candidate = Path.Combine(directory.FullName, folderName);

                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new DirectoryNotFoundException($"Could not locate the '{folderName}' folder.");
        }
    }
}
