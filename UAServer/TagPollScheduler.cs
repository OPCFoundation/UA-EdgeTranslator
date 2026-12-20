namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    /// <summary>
    /// Decides which tags of an asset are due for a poll. Every tag keeps its own deadline,
    /// so a tag is polled at its configured interval (sub-second intervals included) rather
    /// than on a fixed one-second tick. Tags with the same interval that are first seen
    /// together stay aligned, so a batch-capable asset still reads them with one request.
    /// </summary>
    public sealed class TagPollScheduler
    {
        /// <summary>The environment variable that overrides <see cref="DefaultMinPollingIntervalMs"/>.</summary>
        public const string MinPollingIntervalVariable = "MIN_POLLING_INTERVAL_MS";

        /// <summary>The polling interval of a tag whose interval is not set (zero or negative).</summary>
        public const int DefaultPollingIntervalMs = 1000;

        /// <summary>The shortest polling interval, guarding the asset and the host against a busy loop.</summary>
        public const int DefaultMinPollingIntervalMs = 10;

        /// <summary>The longest wait between two checks, so tags added later and deleted assets are noticed.</summary>
        public const int MaxWaitMs = 1000;

        private readonly Dictionary<AssetTag, long> _nextDueMs = new(ReferenceEqualityComparer.Instance);

        public TagPollScheduler(int minPollingIntervalMs = DefaultMinPollingIntervalMs)
        {
            MinPollingIntervalMs = Math.Max(1, minPollingIntervalMs);
        }

        public int MinPollingIntervalMs { get; }

        /// <summary>Reads <see cref="MinPollingIntervalVariable"/>; a missing or invalid value gives the default.</summary>
        public static int MinPollingIntervalFromEnvironment()
        {
            string value = Environment.GetEnvironmentVariable(MinPollingIntervalVariable);
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int interval) && interval > 0
                ? interval
                : DefaultMinPollingIntervalMs;
        }

        /// <summary>The interval a tag is polled at.</summary>
        public int IntervalOf(AssetTag tag)
        {
            ArgumentNullException.ThrowIfNull(tag);
            return EffectiveIntervalMs(tag.PollingInterval, MinPollingIntervalMs);
        }

        /// <summary>A configured polling interval, defaulted when not set and raised to the minimum.</summary>
        public static int EffectiveIntervalMs(int pollingIntervalMs, int minPollingIntervalMs) =>
            Math.Max(Math.Max(1, minPollingIntervalMs), pollingIntervalMs <= 0 ? DefaultPollingIntervalMs : pollingIntervalMs);

        /// <summary>
        /// Returns the tags due at <paramref name="nowMs"/> and schedules their next poll. A tag seen
        /// for the first time is due at once. A tag that fell behind (a slow read) is polled once and
        /// rescheduled from now instead of catching up with a burst of polls.
        /// </summary>
        public List<AssetTag> TakeDue(IReadOnlyCollection<AssetTag> tags, long nowMs)
        {
            ArgumentNullException.ThrowIfNull(tags);
            List<AssetTag> due = new();
            HashSet<AssetTag> current = new(tags.Count, ReferenceEqualityComparer.Instance);
            foreach (AssetTag tag in tags)
            {
                if (tag == null || !current.Add(tag))
                {
                    continue;
                }

                if (!_nextDueMs.TryGetValue(tag, out long dueMs))
                {
                    dueMs = nowMs;
                }

                if (dueMs > nowMs)
                {
                    _nextDueMs[tag] = dueMs;
                    continue;
                }

                due.Add(tag);
                int interval = IntervalOf(tag);
                long nextMs = dueMs + interval;
                _nextDueMs[tag] = nextMs > nowMs ? nextMs : nowMs + interval;
            }

            if (_nextDueMs.Count > current.Count)
            {
                // forget tags that were removed
                List<AssetTag> removed = new();
                foreach (AssetTag tag in _nextDueMs.Keys)
                {
                    if (!current.Contains(tag))
                    {
                        removed.Add(tag);
                    }
                }

                foreach (AssetTag tag in removed)
                {
                    _nextDueMs.Remove(tag);
                }
            }

            return due;
        }

        /// <summary>How long to wait at <paramref name="nowMs"/> until the next tag is due, at most <see cref="MaxWaitMs"/>.</summary>
        public int DelayUntilNextDueMs(long nowMs)
        {
            long earliest = long.MaxValue;
            foreach (long dueMs in _nextDueMs.Values)
            {
                earliest = Math.Min(earliest, dueMs);
            }

            return earliest == long.MaxValue ? MaxWaitMs : (int)Math.Clamp(earliest - nowMs, 0, MaxWaitMs);
        }
    }
}
