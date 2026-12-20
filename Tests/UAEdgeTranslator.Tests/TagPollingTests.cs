namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// Every tag is polled at its own interval, sub-second intervals included, and values an
    /// <see cref="IObservableAsset"/> pushes reach the OPC UA nodes at once instead of at the next poll.
    /// </summary>
    public class TagPollSchedulerTests
    {
        [Fact]
        public void A_new_tag_is_due_at_once_and_then_every_interval()
        {
            TagPollScheduler scheduler = new();
            AssetTag fast = new() { Name = "fast", PollingInterval = 200 };
            AssetTag slow = new() { Name = "slow", PollingInterval = 1000 };
            AssetTag[] tags = [fast, slow];

            Assert.Equal(new[] { fast, slow }, scheduler.TakeDue(tags, 0));
            Assert.Equal(200, scheduler.DelayUntilNextDueMs(0));

            Assert.Empty(scheduler.TakeDue(tags, 199));
            Assert.Equal(new[] { fast }, scheduler.TakeDue(tags, 200));
            Assert.Equal(new[] { fast }, scheduler.TakeDue(tags, 415));

            // the next poll keeps the phase: 600, not 615
            Assert.Equal(185, scheduler.DelayUntilNextDueMs(415));
            Assert.Equal(new[] { fast }, scheduler.TakeDue(tags, 600));
            Assert.Equal(new[] { fast }, scheduler.TakeDue(tags, 800));
            Assert.Equal(new[] { fast, slow }, scheduler.TakeDue(tags, 1000));
        }

        [Fact]
        public void An_interval_that_is_not_a_multiple_of_a_second_is_kept()
        {
            TagPollScheduler scheduler = new();
            AssetTag tag = new() { Name = "t", PollingInterval = 233 };
            AssetTag[] tags = [tag];
            List<long> polls = [];

            for (long now = 0; now <= 1000; now++)
            {
                if (scheduler.TakeDue(tags, now).Count > 0)
                {
                    polls.Add(now);
                }
            }

            Assert.Equal(new long[] { 0, 233, 466, 699, 932 }, polls);
        }

        [Fact]
        public void A_tag_that_fell_behind_is_polled_once_and_not_in_a_burst()
        {
            TagPollScheduler scheduler = new();
            AssetTag tag = new() { Name = "t", PollingInterval = 100 };
            AssetTag[] tags = [tag];
            scheduler.TakeDue(tags, 0);

            // a slow read held the loop up for several intervals
            Assert.Single(scheduler.TakeDue(tags, 550));
            Assert.Empty(scheduler.TakeDue(tags, 551));
            Assert.Equal(100, scheduler.DelayUntilNextDueMs(550));
        }

        [Theory]
        [InlineData(0, 1000)]
        [InlineData(-1, 1000)]
        [InlineData(1, 10)]
        [InlineData(50, 50)]
        [InlineData(250, 250)]
        public void The_interval_defaults_to_a_second_and_is_raised_to_the_minimum(int configured, int expected)
        {
            Assert.Equal(expected, new TagPollScheduler().IntervalOf(new AssetTag { PollingInterval = configured }));
        }

        [Fact]
        public void The_minimum_can_be_raised()
        {
            Assert.Equal(100, new TagPollScheduler(100).IntervalOf(new AssetTag { PollingInterval = 20 }));
            Assert.Equal(100, TagPollScheduler.EffectiveIntervalMs(20, 100));
            Assert.Equal(1000, TagPollScheduler.EffectiveIntervalMs(0, 100));
        }

        [Fact]
        public void Removed_tags_are_forgotten_and_without_tags_the_wait_is_capped()
        {
            TagPollScheduler scheduler = new();
            AssetTag tag = new() { Name = "t", PollingInterval = 5000 };
            scheduler.TakeDue([tag], 0);
            Assert.Equal(TagPollScheduler.MaxWaitMs, scheduler.DelayUntilNextDueMs(0));

            scheduler.TakeDue([], 10);

            Assert.Equal(TagPollScheduler.MaxWaitMs, scheduler.DelayUntilNextDueMs(10));

            // a tag added again is due at once
            Assert.Single(scheduler.TakeDue([tag], 20));
        }
    }

    [Collection(WorkingDirectoryCollection.Name)]
    public class UANodeManagerPollingTests
    {
        private static readonly Type _sut = typeof(UANodeManager);

        [Fact]
        public async Task A_tag_with_a_sub_second_interval_is_polled_at_that_interval()
        {
            UANodeManager nm = NewBareInstance(out CancellationTokenSource shutdown);
            AddVariable(nm, "fast");
            AddVariable(nm, "slow");
            AssetTag fast = new() { Name = "fast", PollingInterval = 100 };
            AssetTag slow = new() { Name = "slow", PollingInterval = 1000 };
            ObservableAsset asset = new();
            Register(nm, asset, fast, slow);

            Task loop = (Task)_sut.GetMethod("ReadAssetTagsAsync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(nm, ["plc"]);
            await Task.Delay(1050);
            await shutdown.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(5));

            // the one-second tick used to poll each tag at most once in this time
            Assert.InRange(asset.ReadsOf(fast), 5, 12);
            Assert.InRange(asset.ReadsOf(slow), 1, 2);
        }

        [Fact]
        public void A_pushed_value_updates_the_node_at_once()
        {
            UANodeManager nm = NewBareInstance(out _);
            BaseDataVariableState variable = AddVariable(nm, "temperature");
            AssetTag tag = new() { Name = "temperature" };
            ObservableAsset asset = new();
            Register(nm, asset, tag);
            Invoke(nm, "AttachObservableAsset", "plc");

            asset.Push(tag, new AssetValue(7, StatusCodes.GoodLocalOverride.Code, DateTime.UtcNow));

            Assert.Equal(7, variable.Value);
            Assert.Equal(StatusCodes.GoodLocalOverride, variable.StatusCode.Code);

            // a tag of another user of a shared connection is not this asset's
            asset.Push(new AssetTag { Name = "temperature" }, 8);
            Assert.Equal(7, variable.Value);

            Invoke(nm, "DetachObservableAsset", "plc");
            Assert.Equal(0, asset.Listeners);
            asset.Push(tag, 9);
            Assert.Equal(7, variable.Value);
        }

        private static void Register(UANodeManager nm, IAsset asset, params AssetTag[] tags)
        {
            ((ConcurrentDictionary<string, List<AssetTag>>)Field(nm, "_tags"))["plc"] = tags.ToList();
            ((ConcurrentDictionary<string, IAsset>)Field(nm, "_assets"))["plc"] = asset;
        }

        private static void Invoke(UANodeManager nm, string method, params object[] args) =>
            _sut.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(nm, args);

        private static object Field(UANodeManager nm, string name) =>
            _sut.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(nm);

        private static UANodeManager NewBareInstance(out CancellationTokenSource shutdown)
        {
            PropertyInfo telemetry = typeof(Program).GetProperty(nameof(Program.Telemetry), BindingFlags.Public | BindingFlags.Static);
            telemetry.SetValue(null, new Opc.Ua.Cloud.ConsoleTelemetry());

            UANodeManager nm = (UANodeManager)RuntimeHelpers.GetUninitializedObject(_sut);
            foreach (string name in new[] { "_reconnectStates", "_uaVariables", "_uaProperties", "_assets", "_tags", "_tagIndex", "_tagUpdateGates", "_valueSubscriptions" })
            {
                FieldInfo field = _sut.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
                field.SetValue(nm, Activator.CreateInstance(field.FieldType));
            }

            shutdown = new CancellationTokenSource();
            _sut.GetField("_shutdownCts", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(nm, shutdown);
            return nm;
        }

        private static BaseDataVariableState AddVariable(UANodeManager nm, string name)
        {
            BaseDataVariableState variable = new(null)
            {
                NodeId = new NodeId(name, 1),
                BrowseName = new QualifiedName(name, 1),
                DisplayName = new LocalizedText("en", name),
                DataType = new NodeId((uint)DataTypes.Int32, 0),
                Value = 0
            };

            ((ConcurrentDictionary<string, BaseDataVariableState>)Field(nm, "_uaVariables"))[name] = variable;
            return variable;
        }

        private sealed class ObservableAsset : IObservableAsset
        {
            private readonly ConcurrentDictionary<AssetTag, int> _reads = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);

            private EventHandler<AssetTagValueChangedEventArgs> _tagValueChanged;

            public int Listeners { get; private set; }

            public event EventHandler<AssetTagValueChangedEventArgs> TagValueChanged
            {
                add
                {
                    _tagValueChanged += value;
                    Listeners++;
                }

                remove
                {
                    _tagValueChanged -= value;
                    Listeners--;
                }
            }

            public int ReadsOf(AssetTag tag) => _reads.TryGetValue(tag, out int reads) ? reads : 0;

            public void Push(AssetTag tag, object value) => _tagValueChanged?.Invoke(this, new AssetTagValueChangedEventArgs(tag, value));

            public bool IsConnected => true;

            public string GetRemoteEndpoint() => string.Empty;

            public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
            {
                _reads.AddOrUpdate(tag, 1, (_, reads) => reads + 1);
                return Task.FromResult<object>(1);
            }

            public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public ValueTask DisposeAsync() => default;
        }
    }
}
