namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua.Edge.Translator;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using Serilog.Core;
    using Serilog.Events;
    using System;
    using System.Collections.Concurrent;
    using System.Linq;
    using System.Threading.Channels;
    using Xunit;

    /// <summary>
    /// The queue between an asset that reports alarms and their projection to the OPC UA server.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class AlarmQueueTests : IDisposable
    {
        private readonly ILogger _previous = Log.Logger;
        private readonly Warnings _warnings = new();
        private readonly Logger _logger;

        public AlarmQueueTests()
        {
            _logger = new LoggerConfiguration().WriteTo.Sink(_warnings).CreateLogger();
            Log.Logger = _logger;
        }

        public void Dispose()
        {
            Log.Logger = _previous;
            _logger.Dispose();
        }

        [Fact]
        public void Alarms_beyond_the_capacity_are_dropped_with_a_warning()
        {
            Channel<AlarmEvent> queue = UANodeManager.CreateAlarmChannel("alarm-queue-test");

            Write(queue, UANodeManager.AlarmQueueCapacity);
            Assert.Empty(_warnings.Dropped);

            Write(queue, 1);
            Assert.Equal([1], _warnings.Dropped);

            Write(queue, 199);
            Assert.Equal([1, 100, 200], _warnings.Dropped);
            Assert.Equal(UANodeManager.AlarmQueueCapacity, queue.Reader.Count);

            // once there is room again, alarms are queued without a warning
            Assert.True(queue.Reader.TryRead(out _));
            Write(queue, 1);
            Assert.Equal(3, _warnings.Dropped.Length);
        }

        private static void Write(Channel<AlarmEvent> queue, int count)
        {
            for (int i = 0; i < count; i++)
            {
                queue.Writer.TryWrite(new AlarmEvent());
            }
        }

        private sealed class Warnings : ILogEventSink
        {
            private readonly ConcurrentQueue<int> _dropped = new();

            public int[] Dropped => [.. _dropped];

            public void Emit(LogEvent logEvent)
            {
                if ((logEvent.Level == LogEventLevel.Warning)
                    && logEvent.Properties.TryGetValue("AssetId", out LogEventPropertyValue asset)
                    && asset is ScalarValue { Value: "alarm-queue-test" }
                    && logEvent.Properties["DroppedCount"] is ScalarValue { Value: int count })
                {
                    _dropped.Enqueue(count);
                }
            }
        }
    }
}
