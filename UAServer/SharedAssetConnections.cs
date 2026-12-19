namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Shares one connected <see cref="IAsset"/> between everything that onboards the
    /// same device: the WoT v1.02 asset management and the WoT Connectivity registry.
    /// </summary>
    /// <remarks>
    /// Many devices accept only a few connections (a MELSEC open port accepts one), so
    /// a second connection to the same device would be refused. Connections are shared
    /// per driver, TD base and connection settings, the TD-level terms other than the
    /// descriptive ones. Affordances, names and the registry's own annotations do not
    /// count, so the registry's normalized copy of a WoT file shares the connection of
    /// the asset onboarded from that file. The last lease to be released closes the asset.
    /// </remarks>
    public sealed class SharedAssetConnections
    {
        // TD-level members that do not change how a driver connects.
        private static readonly HashSet<string> s_ignoredMembers = new(StringComparer.Ordinal)
        {
            "@context", "@type", "id", "name", "title", "titles", "description", "descriptions",
            "properties", "actions", "events", "links", "forms", "version", "created", "modified", "support"
        };

        private readonly Dictionary<Key, Entry> _entries = new();

        private readonly object _gate = new();

        public static SharedAssetConnections Instance { get; } = new();

        /// <summary>
        /// Returns a lease on the connection of <paramref name="td"/>, connecting it unless a
        /// matching connection exists. A connection whose connect failed is replaced, so a
        /// later caller retries instead of getting the cached failure.
        /// </summary>
        public Lease Acquire(IProtocolDriver driver, ThingDescription td)
        {
            ArgumentNullException.ThrowIfNull(driver);
            ArgumentNullException.ThrowIfNull(td);

            Key key = new(driver, td.Base ?? string.Empty, ConnectionFingerprint(td));
            lock (_gate)
            {
                if (!_entries.TryGetValue(key, out Entry entry)
                    || entry.Connect.IsFaulted || entry.Connect.IsCanceled)
                {
                    // Connect without a caller's cancellation token: the connection is
                    // shared, so one caller cancelling must not fail the others.
                    entry = new Entry(key, driver.CreateAndConnectAssetAsync(td, CancellationToken.None));
                    _entries[key] = entry;
                }

                entry.References++;
                return new Lease(this, entry);
            }
        }

        /// <summary>The number of connections currently shared; for diagnostics and tests.</summary>
        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        /// <summary>
        /// The TD-level terms that determine how a driver connects, as canonical JSON with
        /// sorted member names.
        /// </summary>
        public static string ConnectionFingerprint(ThingDescription td)
        {
            ArgumentNullException.ThrowIfNull(td);

            JObject json = JObject.FromObject(td);
            JObject relevant = new();
            foreach (JProperty member in json.Properties()
                .Where(p => !s_ignoredMembers.Contains(p.Name)
                    && !p.Name.StartsWith("uav:", StringComparison.Ordinal)
                    && p.Value.Type != JTokenType.Null)
                .OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                relevant.Add(member.Name, Canonical(member.Value));
            }

            return relevant.ToString(Formatting.None);
        }

        private static JToken Canonical(JToken token)
        {
            switch (token)
            {
                case JObject obj:
                    JObject sorted = new();
                    foreach (JProperty member in obj.Properties()
                        .Where(p => p.Value.Type != JTokenType.Null)
                        .OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        sorted.Add(member.Name, Canonical(member.Value));
                    }

                    return sorted;
                case JArray array:
                    return new JArray(array.Select(Canonical));
                default:
                    return token.DeepClone();
            }
        }

        private async ValueTask ReleaseAsync(Entry entry, Func<IAsset, ValueTask> close)
        {
            lock (_gate)
            {
                entry.References--;
                if (entry.References > 0)
                {
                    return;
                }

                if (_entries.TryGetValue(entry.Key, out Entry current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(entry.Key);
                }
            }

            AssetConnection connection;
            try
            {
                connection = await entry.Connect.ConfigureAwait(false);
            }
            catch
            {
                // A failed connect has nothing to close.
                return;
            }

            if (close != null && connection?.Asset != null)
            {
                await close(connection.Asset).ConfigureAwait(false);
            }
        }

        /// <summary>A hold on a shared connection.</summary>
        public sealed class Lease
        {
            private readonly SharedAssetConnections _owner;

            private readonly Entry _entry;

            private int _released;

            internal Lease(SharedAssetConnections owner, Entry entry)
            {
                _owner = owner;
                _entry = entry;
            }

            /// <summary>Completes with the connected asset, or faults if the connect failed.</summary>
            public Task<AssetConnection> Connect => _entry.Connect;

            /// <summary>
            /// Drops the lease; only the first call counts. When it was the last lease on the
            /// connection, <paramref name="close"/> runs on the asset once its connect completes.
            /// </summary>
            public ValueTask ReleaseAsync(Func<IAsset, ValueTask> close)
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                {
                    return ValueTask.CompletedTask;
                }

                return _owner.ReleaseAsync(_entry, close);
            }
        }

        internal sealed class Entry
        {
            public Entry(Key key, Task<AssetConnection> connect)
            {
                Key = key;
                Connect = connect;
            }

            public Key Key { get; }

            public Task<AssetConnection> Connect { get; }

            // Guarded by the owner's gate.
            public int References;
        }

        internal readonly struct Key : IEquatable<Key>
        {
            public Key(IProtocolDriver driver, string baseUri, string fingerprint)
            {
                Driver = driver;
                BaseUri = baseUri;
                Fingerprint = fingerprint;
            }

            public IProtocolDriver Driver { get; }

            public string BaseUri { get; }

            public string Fingerprint { get; }

            public bool Equals(Key other)
            {
                return ReferenceEquals(Driver, other.Driver)
                    && string.Equals(BaseUri, other.BaseUri, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Fingerprint, other.Fingerprint, StringComparison.Ordinal);
            }

            public override bool Equals(object obj) => obj is Key other && Equals(other);

            public override int GetHashCode()
            {
                return HashCode.Combine(
                    System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Driver),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(BaseUri),
                    StringComparer.Ordinal.GetHashCode(Fingerprint));
            }
        }
    }
}
