namespace UAEdgeTranslator.Tests
{
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    public sealed class SharedAssetConnectionsTests
    {
        // A WoT file as it is onboarded by the v1.02 asset management.
        private const string WotFile = """
            {
              "@context": [ "https://www.w3.org/2022/wot/td/v1.1", { "mcv": "https://www.w3.org/2026/wot/mc" } ],
              "id": "urn:plc-1",
              "name": "plc-1",
              "title": "PLC 1",
              "@type": [ "Thing" ],
              "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
              "security": [ "nosec_sc" ],
              "base": "mock://device-1:1502/1",
              "mcv:series": "iQ-R",
              "mcv:frame": "3E",
              "properties": {
                "counter": { "type": "number", "forms": [ { "href": "/counter", "op": [ "readproperty" ] } ] }
              }
            }
            """;

        // The same file as the WoT Connectivity registry stores it: normalized, with its own annotations.
        private const string RegistryCopy = """
            {
              "@context": [
                "https://www.w3.org/2022/wot/td/v1.1",
                { "mcv": "https://www.w3.org/2026/wot/mc", "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
              ],
              "id": "urn:plc-1",
              "name": "plc-1",
              "title": "PLC 1",
              "@type": [ "Thing", "uav:object" ],
              "security": [ "nosec_sc" ],
              "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
              "base": "mock://device-1:1502/1",
              "mcv:frame": "3E",
              "mcv:series": "iQ-R",
              "properties": {
                "counter": {
                  "type": "number",
                  "uav:mapToNodeId": "nsu=urn:plc-1;s=counter",
                  "forms": [ { "href": "/counter", "op": [ "readproperty" ] } ]
                }
              }
            }
            """;

        private static ThingDescription Parse(string json) => JsonConvert.DeserializeObject<ThingDescription>(json);

        [Fact]
        public void The_registry_copy_of_a_wot_file_has_the_connection_settings_of_the_file()
        {
            Assert.Equal(
                SharedAssetConnections.ConnectionFingerprint(Parse(WotFile)),
                SharedAssetConnections.ConnectionFingerprint(Parse(RegistryCopy)));
        }

        [Fact]
        public void Different_connection_settings_do_not_share_a_connection()
        {
            string otherFrame = WotFile.Replace("\"3E\"", "\"4E\"", StringComparison.Ordinal);

            Assert.NotEqual(
                SharedAssetConnections.ConnectionFingerprint(Parse(WotFile)),
                SharedAssetConnections.ConnectionFingerprint(Parse(otherFrame)));
        }

        [Fact]
        public async Task Equivalent_things_share_one_connection_until_the_last_lease_is_released()
        {
            SharedAssetConnections pool = new();
            ConnectCountingDriver driver = new();

            SharedAssetConnections.Lease legacy = pool.Acquire(driver, Parse(WotFile));
            SharedAssetConnections.Lease registry = pool.Acquire(driver, Parse(RegistryCopy));

            AssetConnection first = await legacy.Connect;
            AssetConnection second = await registry.Connect;
            Assert.Same(first.Asset, second.Asset);
            Assert.Equal(1, driver.Connects);

            int closes = 0;
            ValueTask Close(IAsset asset)
            {
                closes++;
                return ValueTask.CompletedTask;
            }

            await legacy.ReleaseAsync(Close);
            await legacy.ReleaseAsync(Close);
            Assert.Equal(0, closes);
            Assert.Equal(1, pool.Count);

            await registry.ReleaseAsync(Close);
            Assert.Equal(1, closes);
            Assert.Equal(0, pool.Count);
        }

        [Fact]
        public async Task Things_on_different_devices_get_their_own_connections()
        {
            SharedAssetConnections pool = new();
            ConnectCountingDriver driver = new();

            SharedAssetConnections.Lease first = pool.Acquire(driver, Parse(WotFile));
            SharedAssetConnections.Lease second = pool.Acquire(driver, Parse(WotFile.Replace("device-1", "device-2", StringComparison.Ordinal)));

            Assert.NotSame((await first.Connect).Asset, (await second.Connect).Asset);
            Assert.Equal(2, driver.Connects);

            await first.ReleaseAsync(null);
            await second.ReleaseAsync(null);
        }

        [Fact]
        public async Task A_failed_connect_is_retried_by_the_next_lease()
        {
            SharedAssetConnections pool = new();
            ConnectCountingDriver driver = new() { FailNextConnect = true };

            SharedAssetConnections.Lease failed = pool.Acquire(driver, Parse(WotFile));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.Connect);

            SharedAssetConnections.Lease retried = pool.Acquire(driver, Parse(WotFile));
            Assert.NotNull((await retried.Connect).Asset);
            Assert.Equal(2, driver.Connects);

            await failed.ReleaseAsync(null);
            Assert.Equal(1, pool.Count);
            await retried.ReleaseAsync(null);
            Assert.Equal(0, pool.Count);
        }

        private sealed class ConnectCountingDriver : IProtocolDriver
        {
            private readonly MockProtocolDriver _inner = new();

            public int Connects;

            public bool FailNextConnect { get; set; }

            public string Scheme => _inner.Scheme;

            public string WoTBindingUri => _inner.WoTBindingUri;

            public Task<System.Collections.Generic.IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default) => _inner.DiscoverAsync(cancellationToken);

            public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default) =>
                _inner.BrowseAndGenerateTDAsync(assetName, assetEndpoint, cancellationToken);

            public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref Connects);
                if (FailNextConnect)
                {
                    FailNextConnect = false;
                    await Task.Yield();
                    throw new InvalidOperationException("device unreachable");
                }

                return await _inner.CreateAndConnectAssetAsync(td, cancellationToken);
            }

            public AssetTag CreateTag(ThingDescription td, object form, string assetId, byte unitId, string variableId, string mappedUAExpandedNodeId, string mappedUAFieldPath) =>
                _inner.CreateTag(td, form, assetId, unitId, variableId, mappedUAExpandedNodeId, mappedUAFieldPath);
        }
    }
}
