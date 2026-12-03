namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;
    using libplctag;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// Batched reads and writes of the Rockwell driver: one transfer per controller tag,
    /// unrelated controller tags concurrently so libplctag can pack them.
    /// </summary>
    public class RockwellBatchTests
    {
        private static AssetTag Tag(string href) => new() { Name = href, Address = href };

        private static async Task<T> Connected<T>(T asset)
            where T : RockwellAsset
        {
            Assert.True(EipEndpoint.TryParse("eip://127.0.0.1/1,0", out EipEndpoint endpoint));
            await asset.ConnectAsync(endpoint, EIPController.Micro800);
            Assert.True(asset.IsConnected);
            return asset;
        }

        [Fact]
        public async Task Tags_of_one_controller_tag_share_a_read_and_groups_run_concurrently()
        {
            RecordingAsset asset = await Connected(new RecordingAsset { ExpectedConcurrentGroups = 3 });

            AssetTag[] tags = [Tag("Speed"), Tag("Recipe?offset=0"), Tag("Cxn:1:Main"), Tag("recipe?offset=4"), Tag("Level")];
            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync(tags);

            Assert.Equal(new[] { "Speed", "Recipe?offset=0", null, "recipe?offset=4", "Level" }, results.Select(r => (string)r.Value));
            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(
                new[] { "Level", "Recipe?offset=0|recipe?offset=4", "Speed" },
                asset.ReadGroups.Select(g => string.Join('|', g)).Order(StringComparer.Ordinal));
            Assert.Equal(3, asset.MaxConcurrency);
        }

        [Fact]
        public async Task A_failing_controller_tag_fails_only_its_tags()
        {
            RecordingAsset asset = await Connected(new RecordingAsset { Fail = path => path == "Missing" ? new LibPlcTagException(Status.ErrorNotFound) : null });

            IReadOnlyList<AssetTagResult> results = await asset.ReadManyAsync([Tag("Speed"), Tag("Missing"), Tag("Missing?offset=2")]);

            Assert.True(results[0].IsSuccess);
            Assert.IsType<LibPlcTagException>(results[1].Error);
            Assert.IsType<LibPlcTagException>(results[2].Error);
            Assert.True(asset.IsConnected);
        }

        [Fact]
        public async Task An_unreachable_controller_fails_the_whole_batch()
        {
            RecordingAsset asset = await Connected(new RecordingAsset { Fail = _ => new LibPlcTagException(Status.ErrorTimeout) });

            IOException error = await Assert.ThrowsAsync<IOException>(() => asset.ReadManyAsync([Tag("Speed"), Tag("Level")]));

            Assert.IsType<LibPlcTagException>(error.InnerException);
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task Writes_to_one_base_tag_run_in_order_and_unrelated_tags_concurrently()
        {
            RecordingAsset asset = await Connected(new RecordingAsset());
            asset.BlockWritesOf = "Recipe.Speed";

            AssetTag[] tags = [Tag("Recipe.Speed"), Tag("Level"), Tag("Recipe.Speed"), Tag("Recipe%5B2%5D"), Tag("Cxn:1:Main")];
            Task<IReadOnlyList<AssetTagResult>> pending = asset.WriteManyAsync(tags, [1, 2, 3, 4, 5]);

            // Level is written while the Recipe lane is still busy with Recipe.Speed.
            await asset.LevelWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain(asset.WriteGroups, g => g.Path == "Recipe[2]");
            asset.ReleaseWrites.SetResult();

            IReadOnlyList<AssetTagResult> results = await pending;

            Assert.All(results.Take(4), r => Assert.True(r.IsSuccess));
            Assert.IsType<NotSupportedException>(results[4].Error);

            (string Path, object[] Values)[] recipe = asset.WriteGroups.Where(g => g.Path.StartsWith("Recipe", StringComparison.Ordinal)).ToArray();
            Assert.Equal("Recipe.Speed", recipe[0].Path);
            Assert.Equal(new object[] { 1, 3 }, recipe[0].Values);
            Assert.Equal("Recipe[2]", recipe[1].Path);
            Assert.Equal(new object[] { 4 }, recipe[1].Values);
        }

        [Fact]
        public async Task A_disconnected_asset_throws()
        {
            RockwellAsset asset = new();
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadManyAsync([Tag("Speed")]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteManyAsync([Tag("Speed")], [1]));
        }

        [Fact]
        public async Task A_controller_that_does_not_answer_fails_the_batch_through_libplctag()
        {
            // A listener that accepts connections but never answers the EtherNet/IP session request.
            TcpListener silent = new(IPAddress.Loopback, 0);
            silent.Start();
            ConcurrentBag<TcpClient> accepted = new();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        accepted.Add(await silent.AcceptTcpClientAsync());
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                {
                }
            });

            RockwellAsset asset = new();
            try
            {
                int port = ((IPEndPoint)silent.LocalEndpoint).Port;
                Assert.True(EipEndpoint.TryParse($"eip://127.0.0.1:{port}/1,0", out EipEndpoint endpoint));
                await asset.ConnectAsync(endpoint, EIPController.Micro800);
                asset.RegisterForm("Speed", new EIPForm { Href = "Speed", Type = EIPTypeString.DINT, Timeout = 500 });
                asset.RegisterForm("Level", new EIPForm { Href = "Level", Type = EIPTypeString.REAL, Timeout = 500 });

                IOException error = await Assert.ThrowsAsync<IOException>(() => asset.ReadManyAsync([Tag("Speed"), Tag("Level")]));

                Assert.IsType<LibPlcTagException>(error.InnerException);
                Assert.False(asset.IsConnected);
            }
            finally
            {
                await asset.DisconnectAsync();
                silent.Stop();
                foreach (TcpClient client in accepted)
                {
                    client.Dispose();
                }
            }
        }

        /// <summary>Records the groups the batch hands out instead of talking to a controller.</summary>
        private sealed class RecordingAsset : RockwellAsset
        {
            private readonly TaskCompletionSource _allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _active;
            private int _started;

            public int ExpectedConcurrentGroups { get; init; }

            public Func<string, Exception> Fail { get; init; } = _ => null;

            public string BlockWritesOf { get; set; }

            public TaskCompletionSource ReleaseWrites { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource LevelWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ConcurrentQueue<string[]> ReadGroups { get; } = new();

            public List<(string Path, object[] Values)> WriteGroups { get; } = new();

            public int MaxConcurrency { get; private set; }

            protected override async Task<IReadOnlyList<AssetTagResult>> ReadGroupAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken)
            {
                ReadGroups.Enqueue(tags.Select(t => t.Address).ToArray());
                int active = Interlocked.Increment(ref _active);
                lock (ReadGroups)
                {
                    MaxConcurrency = Math.Max(MaxConcurrency, active);
                }

                try
                {
                    // Every group waits until all have started, which only happens when they run concurrently.
                    if (Interlocked.Increment(ref _started) == ExpectedConcurrentGroups)
                    {
                        _allStarted.SetResult();
                    }

                    if (ExpectedConcurrentGroups > 0)
                    {
                        await _allStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    }

                    Exception error = Fail(EipTagReference.Parse(tags[0].Address).TagPath);
                    if (error != null)
                    {
                        throw error;
                    }

                    return tags.Select(t => AssetTagResult.Success(t.Address)).ToArray();
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
            }

            protected override async Task<IReadOnlyList<AssetTagResult>> WriteGroupAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken)
            {
                string path = EipTagReference.Parse(tags[0].Address).TagPath;
                lock (WriteGroups)
                {
                    WriteGroups.Add((path, values.ToArray()));
                }

                if (path == "Level")
                {
                    LevelWritten.SetResult();
                }

                if (path == BlockWritesOf)
                {
                    await ReleaseWrites.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }

                return tags.Select(_ => AssetTagResult.Success()).ToArray();
            }
        }
    }
}
