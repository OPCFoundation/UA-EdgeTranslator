namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Historian;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Server.Historian;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The mapping of the OPC UA history services onto <see cref="IHistoricalAsset"/>,
    /// including the continuation of reads the historian or the page limit cut short.
    /// </summary>
    public sealed class AssetHistorianProviderTests
    {
        private static readonly NodeId s_node = new("tag", 2);
        private static readonly DateTime s_t0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly FakeHistorian _historian = new();
        private readonly AssetTag _tag = new() { Name = "tag" };
        private readonly AssetHistorianProvider _provider;

        public AssetHistorianProviderTests()
        {
            _provider = new AssetHistorianProvider(id => id == s_node ? (_historian, _tag) : null);
            for (int i = 0; i < 5; i++)
            {
                _historian.Values.Add(new AssetValue((double)i, 0, s_t0.AddSeconds(i)));
            }
        }

        [Fact]
        public async Task Capabilities_map_the_history_of_the_tag()
        {
            _historian.Capabilities = new AssetHistoryCapabilities
            {
                Historizing = true,
                ReadAtTime = true,
                Aggregates = new[] { "Average" },
                InsertReplace = true,
                MaxReturnValues = 100,
                Stepped = true
            };

            HistorianNodeCapabilities capabilities = await _provider.GetCapabilitiesAsync(s_node, default);

            Assert.True(capabilities.ReadRawData);
            Assert.True(capabilities.ReadAtTime);
            Assert.True(capabilities.ReadProcessedData);
            Assert.False(capabilities.ReadModifiedData);
            Assert.True(capabilities.UpdateData);
            Assert.False(capabilities.InsertData);
            Assert.Equal(100u, capabilities.MaxReturnDataValues);
            Assert.True(capabilities.Stepped);
            Assert.True(await _provider.IsHistorizingAsync(s_node, default));
            Assert.False(await _provider.IsHistorizingAsync(new NodeId("other", 2), default));
        }

        [Fact]
        public async Task A_bounded_raw_read_continues_from_the_last_returned_value()
        {
            var request = new HistorianRawReadRequest
            {
                NodeId = s_node,
                StartTime = s_t0,
                EndTime = s_t0.AddMinutes(1),
                MaxValues = 2,
                IsForward = true
            };

            List<double> read = new();
            HistorianResumeToken token = default;
            int pages = 0;
            do
            {
                HistorianPage<HistoricalDataValue> page = await _provider.ReadRawAsync(null, request, token, default);
                read.AddRange(page.Values.ToArray().Select(v => (double)v.Value.WrappedValue.AsBoxedObject()));
                token = page.NextToken;
                pages++;
            }
            while (!token.IsEmpty && pages < 10);

            Assert.Equal(new[] { 0d, 1d, 2d, 3d, 4d }, read);
            Assert.Equal(3, pages);
            Assert.Equal(s_t0.AddSeconds(1), _historian.Calls[1].Start);
            Assert.Equal(3u, _historian.Calls[1].Max);
        }

        [Fact]
        public async Task A_raw_read_with_only_an_end_time_reads_backward_and_stops_at_numValuesPerNode()
        {
            var request = new HistorianRawReadRequest
            {
                NodeId = s_node,
                StartTime = DateTimeUtc.MinValue,
                EndTime = s_t0.AddSeconds(4),
                MaxValues = 3,
                PageLimit = 2,
                IsForward = false
            };

            HistorianPage<HistoricalDataValue> first = await _provider.ReadRawAsync(null, request, default, default);
            Assert.Equal(new[] { 4d, 3d }, first.Values.ToArray().Select(v => (double)v.Value.WrappedValue.AsBoxedObject()));
            Assert.Null(_historian.Calls[0].Start);
            Assert.False(first.NextToken.IsEmpty);

            HistorianPage<HistoricalDataValue> second = await _provider.ReadRawAsync(null, request, first.NextToken, default);
            Assert.Equal(new[] { 2d }, second.Values.ToArray().Select(v => (double)v.Value.WrappedValue.AsBoxedObject()));
            Assert.Null(_historian.Calls[1].Start);
            Assert.Equal(s_t0.AddSeconds(3), _historian.Calls[1].End);
            Assert.True(second.NextToken.IsEmpty);
        }

        [Fact]
        public async Task A_reverse_raw_read_passes_the_later_time_as_start()
        {
            var request = new HistorianRawReadRequest
            {
                NodeId = s_node,
                StartTime = s_t0.AddSeconds(1),
                EndTime = s_t0.AddSeconds(3),
                IsForward = false
            };

            HistorianPage<HistoricalDataValue> page = await _provider.ReadRawAsync(null, request, default, default);

            Assert.Equal(s_t0.AddSeconds(3), _historian.Calls[0].Start);
            Assert.Equal(s_t0.AddSeconds(1), _historian.Calls[0].End);
            Assert.Equal(new[] { 3d, 2d, 1d }, page.Values.ToArray().Select(v => (double)v.Value.WrappedValue.AsBoxedObject()));
        }

        [Fact]
        public async Task Raw_values_keep_their_quality_and_source_timestamp()
        {
            _historian.Values.Clear();
            _historian.Values.Add(new AssetValue(7.5, StatusCodes.UncertainLastUsableValue.Code, s_t0));
            var request = new HistorianRawReadRequest { NodeId = s_node, StartTime = s_t0, EndTime = s_t0.AddSeconds(1), IsForward = true };

            HistorianPage<HistoricalDataValue> page = await _provider.ReadRawAsync(null, request, default, default);

            DataValue value = Assert.Single(page.Values.ToArray()).Value;
            Assert.Equal(StatusCodes.UncertainLastUsableValue.Code, value.StatusCode.Code);
            Assert.Equal(s_t0, (DateTime)value.SourceTimestamp);
        }

        [Fact]
        public async Task A_bad_read_status_of_the_historian_fails_the_operation()
        {
            _historian.ReadStatus = StatusCodes.BadNodeIdUnknown.Code;
            var request = new HistorianRawReadRequest { NodeId = s_node, StartTime = s_t0, EndTime = s_t0.AddSeconds(1), IsForward = true };

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(() => _provider.ReadRawAsync(null, request, default, default).AsTask());
            Assert.Equal(StatusCodes.BadNodeIdUnknown.Code, ex.StatusCode.Code);
        }

        [Fact]
        public async Task A_processed_read_passes_the_aggregate_browse_name()
        {
            _historian.Capabilities = new AssetHistoryCapabilities { Aggregates = new[] { "Average" } };
            var request = new HistorianProcessedReadRequest
            {
                NodeId = s_node,
                AggregateId = ObjectIds.AggregateFunction_Average,
                StartTime = s_t0,
                EndTime = s_t0.AddMinutes(1),
                ProcessingInterval = 10000,
                Configuration = new AggregateConfiguration()
            };

            await _provider.ReadProcessedAsync(null, request, default, default);
            Assert.Equal("Average", _historian.Aggregate);
            Assert.Equal(TimeSpan.FromSeconds(10), _historian.Interval);

            HistorianProcessedReadRequest maximum = request with { AggregateId = ObjectIds.AggregateFunction_Maximum };
            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(() => _provider.ReadProcessedAsync(null, maximum, default, default).AsTask());
            Assert.Equal(StatusCodes.BadAggregateNotSupported.Code, ex.StatusCode.Code);
        }

        [Fact]
        public void Aggregate_names_map_to_their_function_nodes()
        {
            Assert.Equal("Average", AssetHistorianProvider.GetAggregateName(ObjectIds.AggregateFunction_Average));
            Assert.Equal("TimeAverage", AssetHistorianProvider.GetAggregateName(ObjectIds.AggregateFunction_TimeAverage));
            Assert.Equal(ObjectIds.AggregateFunction_Count, AssetHistorianProvider.GetAggregateId("Count"));
            Assert.Null(AssetHistorianProvider.GetAggregateName(new NodeId(12345, 3)));
        }

        [Fact]
        public async Task Updates_map_to_the_historian_update_type_and_return_its_results()
        {
            _historian.UpdateResults = new[] { 0u, StatusCodes.BadEntryExists.Code };
            DataValue[] values =
            {
                new DataValue(Variant.From(1.5), StatusCodes.Good, s_t0),
                new DataValue(Variant.From(2.5), StatusCodes.Good, s_t0.AddSeconds(1))
            };

            HistorianUpdateOutcome<DataValue> outcome = await _provider.InsertAsync(null, s_node, values.ToArrayOf(), default);

            Assert.Equal(AssetHistoryUpdateType.Insert, _historian.UpdateType);
            Assert.Equal(1.5, _historian.Updated[0].Value);
            Assert.Equal(s_t0.AddSeconds(1), _historian.Updated[1].SourceTimestamp);
            Assert.Equal(new[] { 0u, StatusCodes.BadEntryExists.Code }, outcome.OperationResults.ToArray().Select(s => s.Code));

            await _provider.UpdateAsync(null, s_node, values.ToArrayOf(), default);
            Assert.Equal(AssetHistoryUpdateType.InsertReplace, _historian.UpdateType);
        }

        [Fact]
        public async Task Read_at_time_returns_one_value_per_requested_time()
        {
            var request = new HistorianAtTimeReadRequest
            {
                NodeId = s_node,
                RequestedTimes = new DateTimeUtc[] { s_t0, s_t0.AddSeconds(2) }.ToArrayOf()
            };

            ArrayOf<DataValue> values = await _provider.ReadAtTimeAsync(null, request, default);

            Assert.Equal(new[] { 0d, 2d }, values.ToArray().Select(v => (double)v.WrappedValue.AsBoxedObject()));
        }

        [Fact]
        public async Task Modified_values_carry_who_changed_them_and_continue_page_by_page()
        {
            _historian.Capabilities = new AssetHistoryCapabilities { ReadModified = true, MaxReturnValues = 2 };
            AssetHistoryEditType[] edits = [AssetHistoryEditType.Insert, AssetHistoryEditType.Replace, AssetHistoryEditType.Update, AssetHistoryEditType.Delete];
            for (int i = 0; i < edits.Length; i++)
            {
                _historian.Modified.Add(new AssetModifiedValue(_historian.Values[i], s_t0.AddHours(i), edits[i], "operator" + i));
            }

            var request = new HistorianModifiedReadRequest { NodeId = s_node, StartTime = s_t0, EndTime = s_t0.AddMinutes(1), IsForward = true };

            List<ModifiedDataValue> read = new();
            HistorianResumeToken token = default;
            int pages = 0;
            do
            {
                HistorianPage<ModifiedDataValue> page = await _provider.ReadModifiedAsync(null, request, token, default);
                read.AddRange(page.Values.ToArray());
                token = page.NextToken;
                pages++;
            }
            while (!token.IsEmpty && pages < 10);

            Assert.Equal(2, pages);
            Assert.Equal([0d, 1d, 2d, 3d], read.Select(v => (double)v.Value.WrappedValue.AsBoxedObject()));
            Assert.Equal(
                [HistoryUpdateType.Insert, HistoryUpdateType.Replace, HistoryUpdateType.Update, HistoryUpdateType.Delete],
                read.Select(v => v.Info.UpdateType));
            Assert.Equal("operator3", read[3].Info.UserName);
            Assert.Equal(s_t0.AddHours(3), (DateTime)read[3].Info.ModificationTime);
        }

        [Fact]
        public async Task A_processed_read_the_historian_cut_short_continues_with_the_next_interval()
        {
            _historian.Capabilities = new AssetHistoryCapabilities { Aggregates = new[] { "Average" } };
            _historian.MoreProcessedData = true;
            var request = new HistorianProcessedReadRequest
            {
                NodeId = s_node,
                AggregateId = ObjectIds.AggregateFunction_Average,
                StartTime = s_t0,
                EndTime = s_t0.AddSeconds(20),
                ProcessingInterval = 10000,
                Configuration = new AggregateConfiguration()
            };

            HistorianPage<DataValue> first = await _provider.ReadProcessedAsync(null, request, default, default);
            Assert.False(first.NextToken.IsEmpty);
            HistorianPage<DataValue> second = await _provider.ReadProcessedAsync(null, request, first.NextToken, default);

            Assert.Equal(s_t0.AddSeconds(10), (DateTime)Assert.Single(second.Values.ToArray()).SourceTimestamp);
            Assert.True(second.NextToken.IsEmpty);
        }

        [Fact]
        public async Task Replace_and_delete_reach_the_historian()
        {
            DataValue[] values = { new DataValue(Variant.From(1.5), StatusCodes.Good, s_t0) };
            await _provider.ReplaceAsync(null, s_node, values.ToArrayOf(), default);
            Assert.Equal(AssetHistoryUpdateType.Replace, _historian.UpdateType);

            _historian.DeleteStatus = StatusCodes.BadNoData.Code;
            HistorianUpdateOutcome<DataValue> deleted = await _provider.DeleteRawAsync(null, s_node, s_t0, DateTimeUtc.MinValue, false, default);
            Assert.Equal((s_t0, (DateTime?)null), _historian.Deleted);
            Assert.Equal(StatusCodes.BadNoData.Code, Assert.Single(deleted.OperationResults.ToArray()).Code);

            HistorianUpdateOutcome<DataValue> modified = await _provider.DeleteRawAsync(null, s_node, s_t0, s_t0.AddSeconds(1), true, default);
            Assert.Equal(StatusCodes.BadHistoryOperationUnsupported.Code, Assert.Single(modified.OperationResults.ToArray()).Code);

            HistorianUpdateOutcome<DataValue> atTime = await _provider.DeleteAtTimeAsync(null, s_node, new DateTimeUtc[] { s_t0, s_t0.AddSeconds(2) }.ToArrayOf(), default);
            Assert.Equal([s_t0, s_t0.AddSeconds(2)], _historian.DeletedTimes);
            Assert.Equal([0u, 0u], atTime.OperationResults.ToArray().Select(s => s.Code));
        }

        internal sealed class FakeHistorian : IHistoricalAsset
        {
            public List<AssetValue> Values { get; } = new();

            public List<(DateTime? Start, DateTime? End, uint Max)> Calls { get; } = new();

            public AssetHistoryCapabilities Capabilities { get; set; } = new() { Historizing = true };

            public uint ReadStatus { get; set; }

            public List<AssetModifiedValue> Modified { get; } = new();

            public bool MoreProcessedData { get; set; }

            public uint DeleteStatus { get; set; }

            public (DateTime? Start, DateTime? End) Deleted { get; private set; }

            public IReadOnlyList<DateTime> DeletedTimes { get; private set; }

            public string Aggregate { get; private set; }

            public TimeSpan Interval { get; private set; }

            public AssetHistoryUpdateType UpdateType { get; private set; }

            public IReadOnlyList<AssetValue> Updated { get; private set; }

            public IReadOnlyList<uint> UpdateResults { get; set; }

            public bool IsConnected => true;

            public Task<AssetHistoryCapabilities> GetHistoryCapabilitiesAsync(AssetTag tag, CancellationToken cancellationToken = default)
                => Task.FromResult(Capabilities);

            public Task<AssetHistoryReadResult<AssetValue>> ReadRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, bool returnBounds, CancellationToken cancellationToken = default)
            {
                Calls.Add((startTime, endTime, maxValues));
                if (ReadStatus != 0)
                {
                    return Task.FromResult(new AssetHistoryReadResult<AssetValue>(ReadStatus, null));
                }

                IEnumerable<AssetValue> range;
                if (startTime.HasValue && (!endTime.HasValue || startTime <= endTime))
                {
                    range = Values.Where(v => v.SourceTimestamp >= startTime && (!endTime.HasValue || v.SourceTimestamp <= endTime)).OrderBy(v => v.SourceTimestamp);
                }
                else
                {
                    DateTime from = startTime ?? endTime.Value;
                    range = Values.Where(v => v.SourceTimestamp <= from && (!startTime.HasValue || v.SourceTimestamp >= endTime)).OrderByDescending(v => v.SourceTimestamp);
                }

                List<AssetValue> all = range.ToList();
                bool more = maxValues != 0 && all.Count > maxValues;
                return Task.FromResult(new AssetHistoryReadResult<AssetValue>(0, more ? all.Take((int)maxValues).ToList() : all, more));
            }

            public Task<AssetHistoryReadResult<AssetModifiedValue>> ReadModifiedAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, CancellationToken cancellationToken = default)
            {
                List<AssetModifiedValue> all = Modified.Where(v => !startTime.HasValue || v.Value.SourceTimestamp >= startTime).ToList();
                bool more = maxValues != 0 && all.Count > maxValues;
                return Task.FromResult(new AssetHistoryReadResult<AssetModifiedValue>(0, more ? all.Take((int)maxValues).ToList() : all, more));
            }

            public Task<AssetHistoryReadResult<AssetValue>> ReadProcessedAsync(AssetTag tag, DateTime startTime, DateTime endTime, TimeSpan processingInterval, string aggregate, CancellationToken cancellationToken = default)
            {
                Aggregate = aggregate;
                Interval = processingInterval;
                return Task.FromResult(new AssetHistoryReadResult<AssetValue>(0, new[] { new AssetValue(2.0, 0, startTime) }, MoreProcessedData));
            }

            public Task<AssetHistoryReadResult<AssetValue>> ReadAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default)
                => Task.FromResult(new AssetHistoryReadResult<AssetValue>(0, timestamps.Select(t => Values.First(v => v.SourceTimestamp == t)).ToList()));

            public Task<IReadOnlyList<uint>> UpdateAsync(AssetTag tag, AssetHistoryUpdateType updateType, IReadOnlyList<AssetValue> values, CancellationToken cancellationToken = default)
            {
                UpdateType = updateType;
                Updated = values;
                return Task.FromResult(UpdateResults ?? (IReadOnlyList<uint>)values.Select(_ => 0u).ToList());
            }

            public Task<uint> DeleteRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, CancellationToken cancellationToken = default)
            {
                Deleted = (startTime, endTime);
                return Task.FromResult(DeleteStatus);
            }

            public Task<IReadOnlyList<uint>> DeleteAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default)
            {
                DeletedTimes = timestamps;
                return Task.FromResult<IReadOnlyList<uint>>(timestamps.Select(_ => 0u).ToList());
            }

            public string GetRemoteEndpoint() => "fake";

            public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default) => Task.FromResult<object>(null);

            public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
                => Task.FromResult<AssetActionResult>(null);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}