namespace Opc.Ua.Edge.Translator.PubSub
{
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Keeps the messages the broker could not take on disk, oldest first, until it can.
    /// </summary>
    internal sealed class MessageStore
    {
        // A message the connected broker refuses this often (one that is too large for it, say)
        // would otherwise keep every message after it from being sent.
        private const int MaxAttempts = 10;

        private const string Extension = ".json";

        private readonly string _folder;
        private readonly long _limit;
        private readonly Lock _lock = new();
        private readonly SortedDictionary<string, long> _files = new(StringComparer.Ordinal);
        private long _size;
        private long _sequence;
        private long _dropped;
        private int _forwarding;
        private string _failing;
        private int _attempts;

        public MessageStore(string folder, long limitBytes)
        {
            _folder = folder;
            _limit = limitBytes;
            if (limitBytes <= 0 || !Directory.Exists(folder))
            {
                return;
            }

            foreach (FileInfo file in new DirectoryInfo(folder).EnumerateFiles())
            {
                // Anything else is a file whose writing was interrupted.
                if (file.Extension != Extension)
                {
                    file.Delete();
                    continue;
                }

                _files[file.Name] = file.Length;
                _size += file.Length;
            }
        }

        public static string DefaultFolder => Path.Combine(Directory.GetCurrentDirectory(), "settings", "unsent-messages");

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _files.Count;
                }
            }
        }

        /// <summary>Messages that were given up on: the store was full, turned off or not writable, or the broker refused them.</summary>
        public long Dropped => Interlocked.Read(ref _dropped);

        public void Add(byte[] payload)
        {
            if (payload.Length > _limit)
            {
                CountDropped("the store is turned off or too small");
                return;
            }

            // Sorts by time, also across restarts.
            string name = $"{DateTime.UtcNow.Ticks.ToString("D19", CultureInfo.InvariantCulture)}-{(Interlocked.Increment(ref _sequence) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture)}{Extension}";
            lock (_lock)
            {
                while (_size + payload.Length > _limit && _files.Count > 0)
                {
                    Remove(_files.First().Key);
                    CountDropped("the store is full");
                }

                try
                {
                    Directory.CreateDirectory(_folder);
                    string path = Path.Combine(_folder, name);
                    File.WriteAllBytes(path + ".tmp", payload);
                    File.Move(path + ".tmp", path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    CountDropped(ex.Message);
                    return;
                }

                _files[name] = payload.Length;
                _size += payload.Length;
            }
        }

        /// <summary>
        /// Sends stored messages until none is left or one fails. Does nothing while a previous call is still at it.
        /// </summary>
        /// <returns>The number of messages sent.</returns>
        public async Task<int> ForwardAsync(Func<byte[], Task> send, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _forwarding, 1) != 0)
            {
                return 0;
            }

            int sent = 0;
            try
            {
                while (!cancellationToken.IsCancellationRequested && Oldest() is string name)
                {
                    byte[] payload;
                    try
                    {
                        payload = await File.ReadAllBytesAsync(Path.Combine(_folder, name), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        lock (_lock)
                        {
                            Remove(name);
                        }

                        CountDropped(ex.Message);
                        continue;
                    }

                    try
                    {
                        await send(payload).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        GiveUpAfterRepeatedFailure(name, ex);
                        break;
                    }

                    lock (_lock)
                    {
                        Remove(name);
                    }

                    sent++;
                }
            }
            finally
            {
                Volatile.Write(ref _forwarding, 0);
            }

            return sent;
        }

        private void GiveUpAfterRepeatedFailure(string name, Exception ex)
        {
            if (ex is BrokerNotConnectedException)
            {
                return;
            }

            _attempts = _failing == name ? _attempts + 1 : 1;
            _failing = name;
            if (_attempts >= MaxAttempts)
            {
                lock (_lock)
                {
                    Remove(name);
                }

                CountDropped(ex.Message);
            }
        }

        private string Oldest()
        {
            lock (_lock)
            {
                return _files.Count == 0 ? null : _files.First().Key;
            }
        }

        // Call with _lock held.
        private void Remove(string name)
        {
            if (!_files.Remove(name, out long length))
            {
                return;
            }

            _size -= length;
            try
            {
                File.Delete(Path.Combine(_folder, name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Logger.Warning(ex, "Stored message {File} could not be deleted.", name);
            }
        }

        private void CountDropped(string reason)
        {
            long dropped = Interlocked.Increment(ref _dropped);
            if (dropped == 1 || dropped % 1000 == 0)
            {
                Log.Logger.Warning("An unsent message was dropped, {Count} since the start: {Reason}", dropped, reason);
            }
        }
    }
}
