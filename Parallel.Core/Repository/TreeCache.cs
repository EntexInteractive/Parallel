// Copyright 2026 Entex Interactive

namespace Parallel.Core.Repository
{
    /// <summary>
    /// A size-bounded, least-recently-used cache of verified tree blobs. Tree IDs are content hashes, so an entry never goes stale. Thread-safe.
    /// </summary>
    internal sealed class TreeCache(long maxBytes)
    {
        private readonly Dictionary<string, LinkedListNode<(string Id, byte[] Data)>> _map = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Id, byte[] Data)> _order = new();
        private readonly object _lock = new();
        private long _bytes;

        public bool TryGet(string id, out byte[]? data)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(id, out var node))
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    data = node.Value.Data;
                    return true;
                }
            }

            data = null;
            return false;
        }

        public void Add(string id, byte[] data)
        {
            if (data.Length > maxBytes / 4) return;
            lock (_lock)
            {
                if (_map.ContainsKey(id)) return;
                _map[id] = _order.AddFirst((id, data));
                _bytes += data.Length;
                while (_bytes > maxBytes && _order.Last is { } last)
                {
                    _order.RemoveLast();
                    _map.Remove(last.Value.Id);
                    _bytes -= last.Value.Data.Length;
                }
            }
        }
    }
}
