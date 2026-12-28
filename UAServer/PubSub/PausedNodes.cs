namespace Opc.Ua.Edge.Translator.PubSub
{
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;

    /// <summary>
    /// The nodes that are not published although a WoT file describes them. Kept in a file, so
    /// they stay paused across restarts.
    /// </summary>
    internal sealed class PausedNodes
    {
        private readonly string _file;
        private readonly Lock _lock = new();
        private volatile HashSet<string> _nodes = new(StringComparer.Ordinal);

        public PausedNodes(string file)
        {
            _file = file;
            if (!File.Exists(file))
            {
                return;
            }

            try
            {
                _nodes = new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)) ?? [], StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Logger.Error(ex, "The list of paused nodes could not be read from {File}; all nodes are published.", file);
            }
        }

        public static string DefaultFile => Path.Combine(Directory.GetCurrentDirectory(), "settings", "paused-nodes.json");

        public int Count => _nodes.Count;

        // Read for every value, hence without a lock: the set is replaced, never changed.
        public bool Contains(string nodeId) => _nodes.Contains(nodeId);

        public void Pause(IEnumerable<string> nodeIds) => Change(nodes => nodes.UnionWith(nodeIds));

        public void Resume(IEnumerable<string> nodeIds) => Change(nodes => nodes.ExceptWith(nodeIds));

        public void ResumeAll() => Change(nodes => nodes.Clear());

        private void Change(Action<HashSet<string>> change)
        {
            lock (_lock)
            {
                var nodes = new HashSet<string>(_nodes, StringComparer.Ordinal);
                change(nodes);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file)));
                File.WriteAllText(_file, JsonSerializer.Serialize(nodes.Order(StringComparer.Ordinal)));
                _nodes = nodes;
            }
        }
    }
}
