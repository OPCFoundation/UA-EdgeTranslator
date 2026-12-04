namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.WotCon;
    using Opc.Ua.Server;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// An asset onboarded while the WoT Connectivity registry runs gets a namespace at
    /// runtime. Without NamespaceMetadata for it, the server could not check that
    /// namespace's default permissions without awaiting, so every browse of the asset
    /// failed with BadWouldBlock and the Explorer showed the asset without any children.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class RegistryAssetBrowseTests
    {
        private const string Td = """
            {
              "@context": ["https://www.w3.org/2022/wot/td/v1.1"],
              "id": "urn:browse-1",
              "name": "browse-1",
              "title": "browse-1",
              "base": "mock://127.0.0.1:1234/1",
              "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
              "security": ["nosec_sc"],
              "properties": {
                "setpoint": {
                  "type": "number",
                  "forms": [ { "href": "/setpoint", "op": ["readproperty"], "type": "xsd:float" } ]
                }
              }
            }
            """;

        [Fact]
        public async Task An_asset_onboarded_while_the_registry_runs_can_be_browsed()
        {
            await using OpcUaServerFixture fixture = new();
            StandardServer server = (StandardServer)fixture.App.Server;

            string storage = Path.Combine(fixture.WorkingDirectory, "wot-registry-" + Guid.NewGuid().ToString("N"));
            await using WotRegistryHost host = await WotRegistryHost.StartAsync(server, Program.Drivers, storage);

            await UANodeManager.Instance.ImportWoTFileAsync("browse-1.jsonld", Td);

            AddressSpaceService service = new();
            IReadOnlyList<AddressSpaceNode> objects = await service.BrowseChildrenAsync(ObjectIds.ObjectsFolder.ToString());
            AddressSpaceNode management = Assert.Single(objects, n => n.Text == "WoTAssetConnectionManagement");
            IReadOnlyList<AddressSpaceNode> assets = await service.BrowseChildrenAsync(management.Id);
            AddressSpaceNode asset = Assert.Single(assets, n => n.Text == "browse-1");

            using OperationContext context = new(new RequestHeader(), null, RequestType.Browse, RequestLifetime.None);
            (ArrayOf<BrowseResult> results, _) = await server.CurrentInstance.NodeManager.BrowseAsync(
                context,
                null,
                1000,
                new ArrayOf<BrowseDescription>(new[]
                {
                    new BrowseDescription
                    {
                        NodeId = NodeId.Parse(asset.Id),
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }));

            Assert.Equal(StatusCodes.Good, results[0].StatusCode.Code);

            IReadOnlyList<AddressSpaceNode> children = await service.BrowseChildrenAsync(asset.Id);
            Assert.Equal(new[] { "setpoint", "WoTFile" }, children.Select(c => c.Text).ToArray());
        }
    }
}