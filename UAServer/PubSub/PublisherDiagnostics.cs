namespace Opc.Ua.Edge.Translator.PubSub
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;

    /// <summary>
    /// What the publisher counts about its work, shown on the dashboard and published itself.
    /// </summary>
    public sealed class PublisherDiagnostics
    {
        private const int AverageOver = 100;

        private readonly Lock _lock = new();
        private readonly Queue<double> _latencies = new();
        private readonly Queue<int> _notifications = new();
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private long _enqueued;
        private long _enqueueFailures;
        private long _events;
        private long _sentMessages;
        private long _sentBytes;
        private long _sentValues;
        private long _sendFailures;
        private long _tooLarge;
        private long _missedSendIntervals;
        private long _lastSentTicks;

        // The previous sample the rates are calculated from.
        private DateTime _sampledAt = DateTime.UtcNow;
        private long _sampledMessages;
        private long _sampledValues;
        private double _messagesPerSecond;
        private double _valuesPerSecond;

        public DateTime StartedAt => _startedAt;

        public long Enqueued => Interlocked.Read(ref _enqueued);

        public long EnqueueFailures => Interlocked.Read(ref _enqueueFailures);

        public long Events => Interlocked.Read(ref _events);

        public long SentMessages => Interlocked.Read(ref _sentMessages);

        public long SentBytes => Interlocked.Read(ref _sentBytes);

        public long SendFailures => Interlocked.Read(ref _sendFailures);

        public long TooLarge => Interlocked.Read(ref _tooLarge);

        public long MissedSendIntervals => Interlocked.Read(ref _missedSendIntervals);

        public DateTime? LastSentAt
        {
            get
            {
                long ticks = Interlocked.Read(ref _lastSentTicks);
                return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        /// <summary>Average milliseconds the broker took to accept the last messages.</summary>
        public double AverageLatency
        {
            get
            {
                lock (_lock)
                {
                    return _latencies.Count == 0 ? 0 : _latencies.Average();
                }
            }
        }

        public double AverageValuesPerMessage
        {
            get
            {
                lock (_lock)
                {
                    return _notifications.Count == 0 ? 0 : _notifications.Average();
                }
            }
        }

        public double MessagesPerSecond
        {
            get
            {
                lock (_lock)
                {
                    return _messagesPerSecond;
                }
            }
        }

        public double ValuesPerSecond
        {
            get
            {
                lock (_lock)
                {
                    return _valuesPerSecond;
                }
            }
        }

        internal void CountEnqueued(bool isEvent)
        {
            Interlocked.Increment(ref _enqueued);
            if (isEvent)
            {
                Interlocked.Increment(ref _events);
            }
        }

        internal long CountEnqueueFailure() => Interlocked.Increment(ref _enqueueFailures);

        internal long CountTooLarge() => Interlocked.Increment(ref _tooLarge);

        internal void CountMissedSendInterval() => Interlocked.Increment(ref _missedSendIntervals);

        internal void CountSendFailure() => Interlocked.Increment(ref _sendFailures);

        /// <param name="values">The number of values in the message, or 0 when it is not known (a stored message).</param>
        internal void CountSent(int bytes, int values, TimeSpan latency)
        {
            Interlocked.Increment(ref _sentMessages);
            Interlocked.Add(ref _sentBytes, bytes);
            Interlocked.Add(ref _sentValues, values);
            Interlocked.Exchange(ref _lastSentTicks, DateTime.UtcNow.Ticks);
            lock (_lock)
            {
                Add(_latencies, latency.TotalMilliseconds);
                if (values > 0)
                {
                    Add(_notifications, values);
                }
            }
        }

        /// <summary>Calculates the rates since the previous call.</summary>
        internal void Sample(DateTime now)
        {
            lock (_lock)
            {
                double seconds = (now - _sampledAt).TotalSeconds;
                if (seconds <= 0)
                {
                    return;
                }

                long messages = SentMessages;
                long values = Interlocked.Read(ref _sentValues);
                _messagesPerSecond = (messages - _sampledMessages) / seconds;
                _valuesPerSecond = (values - _sampledValues) / seconds;
                _sampledAt = now;
                _sampledMessages = messages;
                _sampledValues = values;
            }
        }

        private static void Add<T>(Queue<T> queue, T value)
        {
            queue.Enqueue(value);
            if (queue.Count > AverageOver)
            {
                queue.Dequeue();
            }
        }
    }
}
