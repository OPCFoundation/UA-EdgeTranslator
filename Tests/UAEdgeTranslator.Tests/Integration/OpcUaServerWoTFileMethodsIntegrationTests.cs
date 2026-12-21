namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua;
    using Opc.Ua.Client;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// WoT-Con §6.3.10: WoTAssetFileType is a subtype of 0:FileType, so each asset's
    /// WoTFile exposes the inherited FileType methods - including 0:Close, which
    /// discards an upload - plus a separate WoTCon:CloseAndUpdate, which applies it.
    /// A plain FileType (NodesetFileUpload) keeps only the standard 0:Close.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class OpcUaServerWoTFileMethodsIntegrationTests : IAsyncLifetime
    {
        private const string _wotConNamespace = "http://opcfoundation.org/UA/WoT-Con/";

        private OpcUaServerFixture _fixture;
        private ISession _session;

        public async Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();
            _session = await CreateClientSessionAsync().ConfigureAwait(false);
        }

        public async Task DisposeAsync()
        {
            if (_session != null)
            {
                try { await _session.CloseAsync().ConfigureAwait(false); } catch { }
                _session.Dispose();
                _session = null;
            }

            if (_fixture != null)
            {
                await _fixture.DisposeAsync().ConfigureAwait(false);
                _fixture = null;
            }
        }

        [Fact]
        public async Task WoTFile_exposes_every_FileType_method_and_a_separate_CloseAndUpdate()
        {
            (NodeId _, NodeId wotFile) = await CreateAssetAsync("wotfile-methods").ConfigureAwait(false);
            ushort wotCon = WoTConNamespaceIndex();

            List<ReferenceDescription> methods = (await BrowseChildrenAsync(wotFile).ConfigureAwait(false))
                .Where(r => r.NodeClass == NodeClass.Method)
                .ToList();

            string[] expected = ["Open", "Close", "Read", "Write", "GetPosition", "SetPosition"];
            foreach (string name in expected)
            {
                ReferenceDescription method = Assert.Single(methods, r => r.BrowseName.Name == name);
                Assert.Equal(0, method.BrowseName.NamespaceIndex);
            }

            ReferenceDescription closeAndUpdate = Assert.Single(methods, r => r.BrowseName.Name == "CloseAndUpdate");
            Assert.Equal(wotCon, closeAndUpdate.BrowseName.NamespaceIndex);
            Assert.Equal(expected.Length + 1, methods.Count);
        }

        [Fact]
        public async Task Both_close_methods_resolve_through_TranslateBrowsePathsToNodeIds()
        {
            (NodeId assetId, NodeId wotFile) = await CreateAssetAsync("wotfile-paths").ConfigureAwait(false);
            ushort wotCon = WoTConNamespaceIndex();

            NodeId close = await TranslateAsync(assetId, new QualifiedName("WoTFile", wotCon), new QualifiedName("Close")).ConfigureAwait(false);
            NodeId closeAndUpdate = await TranslateAsync(assetId, new QualifiedName("WoTFile", wotCon), new QualifiedName("CloseAndUpdate", wotCon)).ConfigureAwait(false);

            Assert.NotEqual(close, closeAndUpdate);
            Assert.Equal(await ChildAsync(wotFile, "Close").ConfigureAwait(false), close);
            Assert.Equal(await ChildAsync(wotFile, "CloseAndUpdate").ConfigureAwait(false), closeAndUpdate);
        }

        [Fact]
        public async Task Both_close_methods_can_be_called_through_their_type_declarations()
        {
            (NodeId _, NodeId wotFile) = await CreateAssetAsync("wotfile-declarations").ConfigureAwait(false);
            uint handle = await OpenAsync(wotFile, 1).ConfigureAwait(false);

            // WoTAssetFileType.CloseAndUpdate (ns=WoT-Con;i=111) rejects a read handle...
            CallMethodResult closeAndUpdate = await CallAsync(wotFile, new NodeId(111u, WoTConNamespaceIndex()), handle).ConfigureAwait(false);
            Assert.Equal(StatusCodes.BadInvalidState, closeAndUpdate.StatusCode.Code);

            // ...while FileType.Close (i=11583) releases it.
            CallMethodResult close = await CallAsync(wotFile, MethodIds.FileType_Close, handle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(close.StatusCode), $"Close (form 2) returned {close.StatusCode}.");
        }

        [Fact]
        public async Task Close_discards_an_upload_and_releases_the_write_lock()
        {
            string name = "wotfile-discard";
            (NodeId assetId, NodeId wotFile) = await CreateAssetAsync(name).ConfigureAwait(false);

            uint handle = await OpenAsync(wotFile, 6).ConfigureAwait(false);
            await WriteAsync(wotFile, handle, MockTd(name)).ConfigureAwait(false);

            CallMethodResult closed = await CallAsync(wotFile, await ChildAsync(wotFile, "Close").ConfigureAwait(false), handle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(closed.StatusCode), $"Close returned {closed.StatusCode}.");

            Assert.False(File.Exists(SettingsPath(name)), "Close must not save the uploaded Thing Description.");
            Assert.DoesNotContain(await BrowseChildrenAsync(assetId).ConfigureAwait(false), r => r.BrowseName.Name == "setpoint");

            // The write lock is released, so the asset can be written again.
            uint again = await OpenAsync(wotFile, 6).ConfigureAwait(false);
            Assert.NotEqual(handle, again);
        }

        [Fact]
        public async Task CloseAndUpdate_applies_an_upload()
        {
            string name = "wotfile-apply";
            (NodeId assetId, NodeId wotFile) = await CreateAssetAsync(name).ConfigureAwait(false);
            NodeId closeAndUpdate = await ChildAsync(wotFile, "CloseAndUpdate").ConfigureAwait(false);

            uint handle = await OpenAsync(wotFile, 6).ConfigureAwait(false);
            await WriteAsync(wotFile, handle, MockTd(name)).ConfigureAwait(false);

            CallMethodResult applied = await CallAsync(wotFile, closeAndUpdate, handle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(applied.StatusCode), $"CloseAndUpdate returned {applied.StatusCode}.");

            Assert.True(File.Exists(SettingsPath(name)), "CloseAndUpdate must save the uploaded Thing Description.");
            Assert.Contains(await BrowseChildrenAsync(assetId).ConfigureAwait(false), r => r.BrowseName.Name == "setpoint");

            CallMethodResult again = await CallAsync(wotFile, closeAndUpdate, handle).ConfigureAwait(false);
            Assert.Equal(StatusCodes.BadInvalidArgument, again.StatusCode.Code);
        }

        [Fact]
        public async Task CloseAndUpdate_rejects_a_read_handle()
        {
            (NodeId _, NodeId wotFile) = await CreateAssetAsync("wotfile-read").ConfigureAwait(false);

            uint handle = await OpenAsync(wotFile, 1).ConfigureAwait(false);

            CallMethodResult rejected = await CallAsync(wotFile, await ChildAsync(wotFile, "CloseAndUpdate").ConfigureAwait(false), handle).ConfigureAwait(false);
            Assert.Equal(StatusCodes.BadInvalidState, rejected.StatusCode.Code);

            CallMethodResult closed = await CallAsync(wotFile, await ChildAsync(wotFile, "Close").ConfigureAwait(false), handle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(closed.StatusCode), $"Close returned {closed.StatusCode}.");
        }

        [Fact]
        public async Task Read_mode_returns_the_applied_Thing_Description_and_Size_matches_it()
        {
            string name = "wotfile-readback";
            (NodeId _, NodeId wotFile) = await CreateAssetAsync(name).ConfigureAwait(false);
            string td = MockTd(name);

            uint writeHandle = await OpenAsync(wotFile, 6).ConfigureAwait(false);
            await WriteAsync(wotFile, writeHandle, td).ConfigureAwait(false);
            CallMethodResult applied = await CallAsync(wotFile, await ChildAsync(wotFile, "CloseAndUpdate").ConfigureAwait(false), writeHandle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(applied.StatusCode), $"CloseAndUpdate returned {applied.StatusCode}.");

            byte[] expected = Encoding.UTF8.GetBytes(td);
            Assert.Equal((ulong)expected.Length, await ReadSizeAsync(wotFile).ConfigureAwait(false));

            uint readHandle = await OpenAsync(wotFile, 1).ConfigureAwait(false);
            Assert.Equal(expected, await ReadToEndAsync(wotFile, readHandle, chunk: 100).ConfigureAwait(false));

            CallMethodResult closed = await CallAsync(wotFile, await ChildAsync(wotFile, "Close").ConfigureAwait(false), readHandle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(closed.StatusCode), $"Close returned {closed.StatusCode}.");
        }

        [Fact]
        public async Task Read_mode_returns_the_version_last_saved_when_the_saved_file_changes_at_runtime()
        {
            string name = "wotfile-saved";
            (NodeId _, NodeId wotFile) = await CreateAssetAsync(name).ConfigureAwait(false);

            uint writeHandle = await OpenAsync(wotFile, 6).ConfigureAwait(false);
            await WriteAsync(wotFile, writeHandle, MockTd(name)).ConfigureAwait(false);
            CallMethodResult applied = await CallAsync(wotFile, await ChildAsync(wotFile, "CloseAndUpdate").ConfigureAwait(false), writeHandle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(applied.StatusCode), $"CloseAndUpdate returned {applied.StatusCode}.");

            // The translator rewrites the saved Thing Description at runtime, for example
            // when OPC UA type mappings are added to it.
            string saved = MockTd(name).Replace("\"type\": \"number\",", "\"type\": \"number\", \"opcua:type\": \"Float\",", StringComparison.Ordinal);
            Assert.NotEqual(MockTd(name), saved);
            File.WriteAllText(SettingsPath(name), saved);
            File.SetLastWriteTimeUtc(SettingsPath(name), DateTime.UtcNow.AddSeconds(5));

            byte[] expected = Encoding.UTF8.GetBytes(saved);
            Assert.Equal((ulong)expected.Length, await ReadSizeAsync(wotFile).ConfigureAwait(false));

            uint readHandle = await OpenAsync(wotFile, 1).ConfigureAwait(false);
            Assert.Equal(expected, await ReadToEndAsync(wotFile, readHandle, chunk: 100).ConfigureAwait(false));

            CallMethodResult closed = await CallAsync(wotFile, await ChildAsync(wotFile, "Close").ConfigureAwait(false), readHandle).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(closed.StatusCode), $"Close returned {closed.StatusCode}.");
        }

        [Fact]
        public async Task Read_mode_on_an_asset_without_a_Thing_Description_is_an_empty_file()
        {
            (NodeId _, NodeId wotFile) = await CreateAssetAsync("wotfile-empty").ConfigureAwait(false);

            Assert.Equal(0ul, await ReadSizeAsync(wotFile).ConfigureAwait(false));

            uint handle = await OpenAsync(wotFile, 1).ConfigureAwait(false);
            Assert.Empty(await ReadToEndAsync(wotFile, handle, chunk: 100).ConfigureAwait(false));
        }

        [Fact]
        public async Task NodesetFileUpload_keeps_the_standard_Close_and_has_no_CloseAndUpdate()
        {
            NodeId management = await ManagementAsync().ConfigureAwait(false);
            NodeId upload = await ChildAsync(management, "NodesetFileUpload").ConfigureAwait(false);

            List<ReferenceDescription> children = await BrowseChildrenAsync(upload).ConfigureAwait(false);

            ReferenceDescription close = Assert.Single(children, r => r.BrowseName.Name == "Close");
            Assert.Equal(0, close.BrowseName.NamespaceIndex);
            Assert.DoesNotContain(children, r => r.BrowseName.Name == "CloseAndUpdate");
        }

        // --------- helpers ---------

        private static string MockTd(string name) => $$"""
            {
              "@context": ["https://www.w3.org/2022/wot/td/v1.1"],
              "id": "urn:{{name}}",
              "name": "{{name}}",
              "title": "{{name}}",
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

        private string SettingsPath(string assetName) => Path.Combine(_fixture.WorkingDirectory, "settings", assetName + ".jsonld");

        private ushort WoTConNamespaceIndex()
        {
            int index = _session.NamespaceUris.GetIndex(_wotConNamespace);
            Assert.True(index > 0, "WoT-Con namespace was not published by the server.");
            return (ushort)index;
        }

        private async Task<(NodeId AssetId, NodeId WoTFile)> CreateAssetAsync(string assetName)
        {
            NodeId management = await ManagementAsync().ConfigureAwait(false);
            NodeId createAsset = await ChildAsync(management, "CreateAsset").ConfigureAwait(false);

            CallMethodResult created = await CallAsync(management, createAsset, assetName).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(created.StatusCode), $"CreateAsset returned {created.StatusCode}.");
            NodeId assetId = (NodeId)created.OutputArguments[0].ClrValue();

            return (assetId, await ChildAsync(assetId, "WoTFile").ConfigureAwait(false));
        }

        private async Task<uint> OpenAsync(NodeId file, byte mode)
        {
            CallMethodResult opened = await CallAsync(file, await ChildAsync(file, "Open").ConfigureAwait(false), mode).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(opened.StatusCode), $"Open({mode}) returned {opened.StatusCode}.");
            return Convert.ToUInt32(opened.OutputArguments[0].ClrValue(), System.Globalization.CultureInfo.InvariantCulture);
        }

        private async Task WriteAsync(NodeId file, uint handle, string contents)
        {
            CallMethodResult written = await CallAsync(
                file,
                await ChildAsync(file, "Write").ConfigureAwait(false),
                handle,
                (ByteString)Encoding.UTF8.GetBytes(contents)).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(written.StatusCode), $"Write returned {written.StatusCode}.");
        }

        private async Task<ulong> ReadSizeAsync(NodeId file)
        {
            DataValue size = await _session.ReadValueAsync(await ChildAsync(file, "Size").ConfigureAwait(false), CancellationToken.None).ConfigureAwait(false);
            Assert.True(StatusCode.IsGood(size.StatusCode), $"Reading Size returned {size.StatusCode}.");
            return Convert.ToUInt64(size.WrappedValue.ClrValue(), System.Globalization.CultureInfo.InvariantCulture);
        }

        private async Task<byte[]> ReadToEndAsync(NodeId file, uint handle, int chunk)
        {
            NodeId read = await ChildAsync(file, "Read").ConfigureAwait(false);
            List<byte> contents = [];
            for (int i = 0; i < 10_000; i++)
            {
                CallMethodResult result = await CallAsync(file, read, handle, chunk).ConfigureAwait(false);
                Assert.True(StatusCode.IsGood(result.StatusCode), $"Read returned {result.StatusCode}.");
                byte[] data = result.OutputArguments[0].ClrValue() switch
                {
                    byte[] bytes => bytes,
                    ByteString byteString => byteString.ToArray(),
                    _ => []
                };

                if (data.Length == 0)
                {
                    return contents.ToArray();
                }

                contents.AddRange(data);
            }

            throw new InvalidOperationException("Read never reached the end of the file.");
        }

        private async Task<NodeId> ManagementAsync()
        {
            return await ChildAsync(ObjectIds.ObjectsFolder, "WoTAssetConnectionManagement").ConfigureAwait(false);
        }

        private async Task<NodeId> ChildAsync(NodeId parent, string browseName)
        {
            List<ReferenceDescription> children = await BrowseChildrenAsync(parent).ConfigureAwait(false);
            ReferenceDescription child = Assert.Single(children, r => string.Equals(r.BrowseName.Name, browseName, StringComparison.Ordinal));
            return ExpandedNodeId.ToNodeId(child.NodeId, _session.NamespaceUris);
        }

        private async Task<NodeId> TranslateAsync(NodeId start, params QualifiedName[] path)
        {
            BrowsePath browsePath = new()
            {
                StartingNode = start,
                RelativePath = new RelativePath
                {
                    Elements = new ArrayOf<RelativePathElement>(path.Select(name => new RelativePathElement
                    {
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IsInverse = false,
                        IncludeSubtypes = true,
                        TargetName = name
                    }).ToArray())
                }
            };

            TranslateBrowsePathsToNodeIdsResponse response = await _session.TranslateBrowsePathsToNodeIdsAsync(
                null,
                new ArrayOf<BrowsePath>(new[] { browsePath }),
                CancellationToken.None).ConfigureAwait(false);

            BrowsePathResult result = response.Results[0];
            Assert.True(StatusCode.IsGood(result.StatusCode), $"TranslateBrowsePathsToNodeIds returned {result.StatusCode}.");
            BrowsePathTarget target = Assert.Single(result.Targets.ToArray());
            return ExpandedNodeId.ToNodeId(target.TargetId, _session.NamespaceUris);
        }

        private async Task<List<ReferenceDescription>> BrowseChildrenAsync(NodeId parent)
        {
            BrowseDescription browse = new()
            {
                NodeId = parent,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            };

            BrowseResponse response = await _session.BrowseAsync(
                null,
                null,
                0,
                new ArrayOf<BrowseDescription>(new[] { browse }),
                CancellationToken.None).ConfigureAwait(false);

            Assert.True(StatusCode.IsGood(response.Results[0].StatusCode), $"Browse returned {response.Results[0].StatusCode}.");
            return response.Results[0].References.ToList();
        }

        private async Task<CallMethodResult> CallAsync(NodeId objectId, NodeId methodId, params object[] inputArgs)
        {
            CallMethodRequest request = new()
            {
                ObjectId = objectId,
                MethodId = methodId,
                InputArguments = ArrayOfTestExtensions.ToVariantArray(inputArgs)
            };

            CallResponse response = await _session.CallAsync(
                null,
                new ArrayOf<CallMethodRequest>(new[] { request }),
                CancellationToken.None).ConfigureAwait(false);

            return response.Results[0];
        }

        private async Task<ISession> CreateClientSessionAsync()
        {
            EndpointDescription selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(
                _fixture.App.ApplicationConfiguration,
                _fixture.EndpointUrl,
                useSecurity: false,
                _fixture.Telemetry).ConfigureAwait(false);

            ConfiguredEndpoint configuredEndpoint = new(
                null,
                selectedEndpoint,
                EndpointConfiguration.Create(_fixture.App.ApplicationConfiguration));

            return await new DefaultSessionFactory(_fixture.Telemetry).CreateAsync(
                _fixture.App.ApplicationConfiguration,
                configuredEndpoint,
                updateBeforeConnect: true,
                checkDomain: false,
                "UAEdgeTranslator WoTFile method tests",
                30_000,
                new UserIdentity(),
                default).ConfigureAwait(false);
        }
    }
}
