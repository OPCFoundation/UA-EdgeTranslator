namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua.Edge.Translator.WotCon;
    using Opc.Ua.Server;
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Reflection;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The WoT Connectivity registry loads the companion models of its target mappings into
    /// the server before the legacy asset node is (re)onboarded, for example when a projection
    /// is applied. The legacy onboarding then imported the companion model's types but did not
    /// consider it loaded, because the server already knew its namespace, and created every
    /// mapped property as a plain Float named after its mapping target.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class LegacyCompanionModelAfterRegistryTests
    {
        private const string Pnem = "http://opcfoundation.org/UA/PNEM/";

        private const string Td = """
            {
              "@context": ["https://www.w3.org/2022/wot/td/v1.1", { "uav": "http://opcfoundation.org/UA/PNEM/" }],
              "@type": ["Thing"],
              "id": "urn:pnem-legacy",
              "name": "pnem-legacy",
              "title": "PNEM Legacy Meter",
              "base": "mock://127.0.0.1:1234/1",
              "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
              "security": ["nosec_sc"],
              "properties": {
                "VoltageL1-N": {
                  "type": "number",
                  "readOnly": true,
                  "uav:mapToNodeId": "s=VoltageL-N",
                  "uav:mapToType": "nsu=http://opcfoundation.org/UA/PNEM/;i=3005",
                  "uav:mapByFieldPath": "A",
                  "forms": [ { "href": "/l1", "op": ["readproperty"], "type": "xsd:float" } ]
                },
                "VoltageL2-N": {
                  "type": "number",
                  "readOnly": true,
                  "uav:mapToNodeId": "s=VoltageL-N",
                  "uav:mapToType": "nsu=http://opcfoundation.org/UA/PNEM/;i=3005",
                  "uav:mapByFieldPath": "B",
                  "forms": [ { "href": "/l2", "op": ["readproperty"], "type": "xsd:float" } ]
                },
                "VoltageL1-L2": {
                  "type": "number",
                  "readOnly": true,
                  "uav:mapToNodeId": "s=VoltageL1-L2",
                  "uav:mapToType": "nsu=http://opcfoundation.org/UA/PNEM/;i=1006",
                  "uav:mapByFieldPath": "<MeasurementValue>",
                  "forms": [ { "href": "/l12", "op": ["readproperty"], "type": "xsd:float" } ]
                }
              }
            }
            """;

        [Fact]
        public async Task A_legacy_asset_maps_onto_a_companion_model_the_registry_loaded_first()
        {
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;

            foreach (string name in new[] { "opcfoundation.org.UA.DI.nodeset2.xml", "opcfoundation.org.UA.PNEM.nodeset2.xml" })
            {
                File.Copy(FindRepositoryFile(Path.Combine("Tests", "UAEdgeTranslator.Tests", "TestData", "nodesets", name)), Path.Combine(fixture.WorkingDirectory, "nodesets", name), overwrite: true);
            }

            string storage = Path.Combine(fixture.WorkingDirectory, "wot-registry-" + Guid.NewGuid().ToString("N"));
            await using WotRegistryHost host = await WotRegistryHost.StartAsync(server, Program.Drivers, storage);
            Assert.True(await host.AddCompanionModelAsync(Pnem));

            await UANodeManager.Instance.ImportWoTFileAsync("pnem-legacy.jsonld", Td);

            ushort pnem = (ushort)server.CurrentInstance.NamespaceUris.GetIndex(Pnem);
            ConcurrentDictionary<string, BaseDataVariableState> variables = (ConcurrentDictionary<string, BaseDataVariableState>)typeof(UANodeManager)
                .GetField("_uaVariables", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(UANodeManager.Instance);

            // The three phases share one AcPeDataType structure instead of one Float.
            BaseDataVariableState phases = variables["pnem-legacy:s=VoltageL-N"];
            Assert.Equal(new NodeId(3005u, pnem), phases.DataType);
            Assert.True(phases.WrappedValue.TryGetValue(out ExtensionObject _), phases.WrappedValue.ToString());

            // The object type mapping instantiates the PNEM ObjectType with its child.
            BaseDataVariableState measurement = Assert.Single(variables, v => v.Key.StartsWith("pnem-legacy:s=VoltageL1-L2", StringComparison.Ordinal)).Value;
            Assert.Equal("MeasurementValue", measurement.BrowseName.Name);
            Assert.Equal("VoltageL1-L2", measurement.Parent.DisplayName.Text);

            Assert.True(await UANodeManager.Instance.AddCompanionModelAsync(Pnem));
        }

        private static string FindRepositoryFile(string relativePath)
        {
            for (DirectoryInfo dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException(relativePath);
        }
    }
}
