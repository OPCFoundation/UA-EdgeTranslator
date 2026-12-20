namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The node manager reads all due tags of an <see cref="IBatchAsset"/> with one call and passes the values
    /// one client Write sends to such an asset with one call.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public class UANodeManagerBatchAssetTests
    {
        private static readonly Type _sut = typeof(UANodeManager);

        [Fact]
        public async Task A_batch_read_updates_each_tag_with_its_own_outcome()
        {
            UANodeManager nm = NewBareInstance();
            BaseDataVariableState good = AddVariable(nm, "good");
            BaseDataVariableState bad = AddVariable(nm, "bad");
            BatchAsset asset = new()
            {
                Read = tags => [AssetTagResult.Success(42), AssetTagResult.Failure(new InvalidDataException("short read"))]
            };

            bool running = await ReadTagBatchAsync(nm, asset, [new AssetTag { Name = "good" }, new AssetTag { Name = "bad" }]);

            Assert.True(running);
            Assert.Equal(1, asset.ReadCalls);
            Assert.Equal(42, good.Value);
            Assert.Equal(StatusCodes.Good, good.StatusCode.Code);
            Assert.Equal(StatusCodes.BadDataUnavailable, bad.StatusCode.Code);
            Assert.Equal(0, asset.Connects);
        }

        [Fact]
        public async Task A_failed_batch_read_marks_all_tags_bad_and_reconnects()
        {
            UANodeManager nm = NewBareInstance();
            BaseDataVariableState first = AddVariable(nm, "first");
            BaseDataVariableState second = AddVariable(nm, "second");
            BatchAsset asset = new() { Read = tags => throw new TimeoutException("silent device") };

            bool running = await ReadTagBatchAsync(nm, asset, [new AssetTag { Name = "first" }, new AssetTag { Name = "second" }]);

            Assert.True(running);
            Assert.Equal(StatusCodes.BadDataUnavailable, first.StatusCode.Code);
            Assert.Equal(StatusCodes.BadDataUnavailable, second.StatusCode.Code);
            IDictionary reconnectStates = (IDictionary)_sut.GetField("_reconnectStates", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(nm);
            Assert.True(reconnectStates.Contains("plc"));
        }

        [Fact]
        public async Task A_batch_write_reports_the_outcome_of_each_node()
        {
            BatchAsset asset = new()
            {
                Write = (tags, values) => [AssetTagResult.Success(), AssetTagResult.Failure(new InvalidDataException("refused"))]
            };
            NodeId okNode = new("ok", 2);
            NodeId failedNode = new("failed", 2);

            IDictionary outcomes = await WriteBatchAsync(asset, [(okNode, new AssetTag { Name = "ok" }, new Variant(5)), (failedNode, new AssetTag { Name = "failed" }, new Variant(6.5))]);

            Assert.Equal(new object[] { 5, 6.5 }, asset.WrittenValues);
            Assert.Null(ErrorOf(outcomes[okNode]));
            Assert.Equal(StatusCodes.BadDataUnavailable, ErrorOf(outcomes[failedNode]).StatusCode.Code);
        }

        [Fact]
        public async Task A_batch_write_that_fails_as_a_whole_fails_every_node()
        {
            BatchAsset asset = new() { Write = (tags, values) => throw new TimeoutException("silent device") };
            NodeId a = new("a", 2);
            NodeId b = new("b", 2);

            IDictionary outcomes = await WriteBatchAsync(asset, [(a, new AssetTag { Name = "a" }, new Variant(1)), (b, new AssetTag { Name = "b" }, new Variant(2))]);

            Assert.Equal(StatusCodes.BadDataUnavailable, ErrorOf(outcomes[a]).StatusCode.Code);
            Assert.Equal(StatusCodes.BadDataUnavailable, ErrorOf(outcomes[b]).StatusCode.Code);
        }

        private static async Task<bool> ReadTagBatchAsync(UANodeManager nm, IBatchAsset asset, List<AssetTag> tags)
        {
            MethodInfo method = _sut.GetMethod("ReadTagBatchAsync", BindingFlags.NonPublic | BindingFlags.Instance);
            return await (Task<bool>)method.Invoke(nm, ["plc", asset, tags, CancellationToken.None]);
        }

        private static async Task<IDictionary> WriteBatchAsync(IBatchAsset asset, List<(NodeId NodeId, AssetTag Tag, Variant Value)> writes)
        {
            EnsureProgramTelemetry();
            MethodInfo method = _sut.GetMethod("WriteBatchToDriverAsync", BindingFlags.NonPublic | BindingFlags.Static);
            IDictionary outcomes = (IDictionary)Activator.CreateInstance(method.GetParameters()[2].ParameterType);
            await (ValueTask)method.Invoke(null, [asset, writes, outcomes, CancellationToken.None]);
            return outcomes;
        }

        private static ServiceResult ErrorOf(object outcome)
        {
            return (ServiceResult)outcome.GetType().GetProperty("Error").GetValue(outcome);
        }

        private static UANodeManager NewBareInstance()
        {
            EnsureProgramTelemetry();
            UANodeManager nm = (UANodeManager)RuntimeHelpers.GetUninitializedObject(_sut);
            foreach (string name in new[] { "_reconnectStates", "_uaVariables", "_uaProperties", "_assets", "_tags", "_tagIndex", "_tagUpdateGates" })
            {
                FieldInfo field = _sut.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
                field.SetValue(nm, Activator.CreateInstance(field.FieldType));
            }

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

            object dict = _sut.GetField("_uaVariables", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(nm);
            dict.GetType().GetMethod("set_Item").Invoke(dict, [name, variable]);
            return variable;
        }

        private static void EnsureProgramTelemetry()
        {
            PropertyInfo prop = typeof(Program).GetProperty(nameof(Program.Telemetry), BindingFlags.Public | BindingFlags.Static);
            prop.SetValue(null, new Opc.Ua.Cloud.ConsoleTelemetry());
        }

        private sealed class BatchAsset : IBatchAsset
        {
            public Func<IReadOnlyList<AssetTag>, IReadOnlyList<AssetTagResult>> Read { get; set; }

            public Func<IReadOnlyList<AssetTag>, IReadOnlyList<object>, IReadOnlyList<AssetTagResult>> Write { get; set; }

            public int ReadCalls { get; private set; }

            public int Connects { get; private set; }

            public List<object> WrittenValues { get; } = [];

            public bool IsConnected { get; set; } = true;

            public string GetRemoteEndpoint() => string.Empty;

            public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
            {
                Connects++;
                return Task.CompletedTask;
            }

            public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default)
            {
                ReadCalls++;
                return Task.FromResult(Read(tags));
            }

            public Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default)
            {
                WrittenValues.AddRange(values);
                return Task.FromResult(Write(tags, values));
            }

            public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public ValueTask DisposeAsync() => default;
        }
    }
}
