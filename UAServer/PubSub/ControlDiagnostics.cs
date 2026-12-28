namespace Opc.Ua.Edge.Translator.PubSub
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    /// <summary>One command shown on the Control page.</summary>
    public sealed record CommandRecord(DateTime Time, string Command, string Target, string Result, bool Succeeded);

    /// <summary>What Control counts about the commands it received.</summary>
    public sealed class ControlDiagnostics
    {
        private const int RecentCount = 50;

        private readonly Lock _lock = new();
        private readonly Queue<CommandRecord> _recent = new();
        private long _received;
        private long _succeeded;
        private long _failed;
        private long _discarded;
        private long _responseFailures;

        /// <summary>Messages received on the command topic.</summary>
        public long Received => Interlocked.Read(ref _received);

        public long Succeeded => Interlocked.Read(ref _succeeded);

        public long Failed => Interlocked.Read(ref _failed);

        /// <summary>Messages that were not executed: outdated, not a command, or too many at once.</summary>
        public long Discarded => Interlocked.Read(ref _discarded);

        public long ResponseFailures => Interlocked.Read(ref _responseFailures);

        /// <summary>The last commands, newest first.</summary>
        public IReadOnlyList<CommandRecord> Recent
        {
            get
            {
                lock (_lock)
                {
                    CommandRecord[] recent = _recent.ToArray();
                    Array.Reverse(recent);
                    return recent;
                }
            }
        }

        internal void CountReceived() => Interlocked.Increment(ref _received);

        internal void CountDiscarded() => Interlocked.Increment(ref _discarded);

        internal void CountResponseFailure() => Interlocked.Increment(ref _responseFailures);

        internal void Record(string command, string target, string result, bool succeeded)
        {
            Interlocked.Increment(ref succeeded ? ref _succeeded : ref _failed);
            lock (_lock)
            {
                _recent.Enqueue(new CommandRecord(DateTime.UtcNow, command, target, result, succeeded));
                if (_recent.Count > RecentCount)
                {
                    _recent.Dequeue();
                }
            }
        }
    }
}
