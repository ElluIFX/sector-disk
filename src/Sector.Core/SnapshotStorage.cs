using System.Collections;
using System.Collections.Immutable;

namespace Sector.Core;

internal readonly record struct NodeOwnSize(long Logical, long Allocated);

internal sealed class SnapshotBasis(DiskNode[] nodes, Dictionary<ulong, int> indices,
    Dictionary<ulong, NodeOwnSize> ownSizes)
{
    internal readonly DiskNode[] Nodes = nodes;
    internal readonly Dictionary<ulong, int> Indices = indices;
    internal readonly Dictionary<ulong, NodeOwnSize> OwnSizes = ownSizes;

    internal int CompareOriginal(ulong left, ulong right)
    {
        var a = Nodes[Indices[left]];
        var b = Nodes[Indices[right]];
        var order = b.AllocatedBytes.CompareTo(a.AllocatedBytes);
        if (order == 0) order = b.LogicalBytes.CompareTo(a.LogicalBytes);
        return order != 0 ? order : left.CompareTo(right);
    }
}

// Sparse immutable AVL nodes carry deletion ranks as well as replacements.
internal sealed class SnapshotIndex<T>(int key, T value, bool removed,
    SnapshotIndex<T>? left = null, SnapshotIndex<T>? right = null)
{
    internal readonly int Key = key;
    internal readonly T Value = value;
    internal readonly bool Removed = removed;
    internal readonly SnapshotIndex<T>? Left = left, Right = right;
    private readonly int _height = 1 + Math.Max(Height(left), Height(right));
    internal readonly int Deleted = (removed ? 1 : 0) + DeletedCount(left) + DeletedCount(right);
    internal readonly int Entries = 1 + (left?.Entries ?? 0) + (right?.Entries ?? 0);

    private static int Height(SnapshotIndex<T>? node) => node?._height ?? 0;
    internal static int DeletedCount(SnapshotIndex<T>? node) => node?.Deleted ?? 0;

    internal static SnapshotIndex<T> Set(SnapshotIndex<T>? node, int key, T value, bool removed)
    {
        if (node is null) return new(key, value, removed);
        if (key == node.Key) return new(key, value, removed, node.Left, node.Right);
        node = key < node.Key
            ? new(node.Key, node.Value, node.Removed, Set(node.Left, key, value, removed), node.Right)
            : new(node.Key, node.Value, node.Removed, node.Left, Set(node.Right, key, value, removed));
        var balance = Height(node.Left) - Height(node.Right);
        if (balance > 1)
        {
            if (Height(node.Left!.Left) < Height(node.Left.Right))
                node = new(node.Key, node.Value, node.Removed, RotateLeft(node.Left), node.Right);
            return RotateRight(node);
        }
        if (balance < -1)
        {
            if (Height(node.Right!.Right) < Height(node.Right.Left))
                node = new(node.Key, node.Value, node.Removed, node.Left, RotateRight(node.Right));
            return RotateLeft(node);
        }
        return node;
    }

    private static SnapshotIndex<T> RotateLeft(SnapshotIndex<T> node)
    {
        var next = node.Right!;
        return new(next.Key, next.Value, next.Removed,
            new(node.Key, node.Value, node.Removed, node.Left, next.Left), next.Right);
    }

    private static SnapshotIndex<T> RotateRight(SnapshotIndex<T> node)
    {
        var next = node.Left!;
        return new(next.Key, next.Value, next.Removed, next.Left,
            new(node.Key, node.Value, node.Removed, next.Right, node.Right));
    }

    internal static SnapshotIndex<T>? Find(SnapshotIndex<T>? node, int key)
    {
        while (node is not null)
        {
            if (key == node.Key) return node;
            node = key < node.Key ? node.Left : node.Right;
        }
        return null;
    }

    internal static int DeletedBefore(SnapshotIndex<T>? node, int key)
    {
        var count = 0;
        while (node is not null)
        {
            if (key <= node.Key) node = node.Left;
            else
            {
                count += DeletedCount(node.Left) + (node.Removed ? 1 : 0);
                node = node.Right;
            }
        }
        return count;
    }

    internal static int PhysicalIndex(SnapshotIndex<T>? node, int rank)
    {
        var lower = 0;
        while (node is not null)
        {
            var before = node.Key - lower - DeletedCount(node.Left);
            if (rank < before) node = node.Left;
            else if (rank == before && !node.Removed) return node.Key;
            else
            {
                rank -= before + (node.Removed ? 0 : 1);
                lower = node.Key + 1;
                node = node.Right;
            }
        }
        return lower + rank;
    }

    internal static IEnumerable<SnapshotIndex<T>> Ordered(SnapshotIndex<T>? node)
    {
        var pending = new Stack<SnapshotIndex<T>>();
        while (node is not null || pending.Count != 0)
        {
            while (node is not null) { pending.Push(node); node = node.Left; }
            node = pending.Pop();
            yield return node;
            node = node.Right;
        }
    }

    internal static SnapshotIndex<T>? SetMany(SnapshotIndex<T>? original,
        List<(int Key, T Value, bool Removed)> updates, CancellationToken cancellationToken)
    {
        if (updates.Count <= 64 || updates.Count * 4L < (original?.Entries ?? 0))
        {
            foreach (var update in updates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                original = Set(original, update.Key, update.Value, update.Removed);
            }
            return original;
        }
        updates.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        var combined = new List<(int Key, T Value, bool Removed)>(updates.Count + (original?.Entries ?? 0));
        using var existing = Ordered(original).GetEnumerator();
        var hasExisting = existing.MoveNext();
        foreach (var update in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (hasExisting && existing.Current.Key < update.Key)
            {
                var previous = existing.Current;
                combined.Add((previous.Key, previous.Value, previous.Removed));
                hasExisting = existing.MoveNext();
            }
            if (hasExisting && existing.Current.Key == update.Key) hasExisting = existing.MoveNext();
            combined.Add(update);
        }
        while (hasExisting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = existing.Current;
            combined.Add((previous.Key, previous.Value, previous.Removed));
            hasExisting = existing.MoveNext();
        }
        return Build(0, combined.Count);

        SnapshotIndex<T>? Build(int start, int count)
        {
            if (count == 0) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var middle = start + count / 2;
            var item = combined[middle];
            return new(item.Key, item.Value, item.Removed,
                Build(start, middle - start), Build(middle + 1, start + count - middle - 1));
        }
    }
}

internal sealed class SnapshotStorage
{
    private sealed class NodeValue(DiskNode node) { internal readonly DiskNode Node = node; }
    internal readonly SnapshotBasis Basis;
    private readonly SnapshotIndex<NodeValue?>? _patches;
    private readonly ImmutableDictionary<ulong, int> _added;
    private readonly ImmutableDictionary<ulong, NodeOwnSize> _ownChanges;
    private readonly int _slots;
    internal IReadOnlyList<DiskNode> Nodes { get; }
    internal IReadOnlyDictionary<ulong, int> Indices { get; }
    internal int Count => _slots - SnapshotIndex<NodeValue?>.DeletedCount(_patches);

    internal SnapshotStorage(DiskNode[] nodes, Dictionary<ulong, int> indices,
        Dictionary<ulong, NodeOwnSize>? ownSizes = null)
        : this(new(nodes, indices, ownSizes ?? []), null, ImmutableDictionary<ulong, int>.Empty,
            ImmutableDictionary<ulong, NodeOwnSize>.Empty, nodes.Length) { }

    private SnapshotStorage(SnapshotBasis basis, SnapshotIndex<NodeValue?>? patches,
        ImmutableDictionary<ulong, int> added, ImmutableDictionary<ulong, NodeOwnSize> ownChanges, int slots)
    {
        Basis = basis; _patches = patches; _added = added; _ownChanges = ownChanges; _slots = slots;
        Nodes = new NodeList(this); Indices = new IndexDictionary(this);
    }

    private bool TrySlot(ulong id, out int slot) => Basis.Indices.TryGetValue(id, out slot) || _added.TryGetValue(id, out slot);

    internal bool TryGet(ulong id, out DiskNode node)
    {
        if (TrySlot(id, out var slot))
        {
            var patch = SnapshotIndex<NodeValue?>.Find(_patches, slot);
            if (patch is not null) { node = patch.Value?.Node ?? default; return !patch.Removed; }
            node = Basis.Nodes[slot]; return true;
        }
        node = default; return false;
    }

    internal NodeOwnSize OwnSize(DiskNode node) => !node.IsDirectory
        ? new(node.LogicalBytes, node.AllocatedBytes)
        : _ownChanges.TryGetValue(node.Id, out var changed) ? changed
        : Basis.OwnSizes.TryGetValue(node.Id, out var original) ? original : default;

    internal SnapshotStorage Apply(Dictionary<ulong, DiskNode?> changes, Dictionary<ulong, NodeOwnSize> ownChanges,
        CancellationToken cancellationToken)
    {
        var patches = _patches;
        var added = _added;
        var own = _ownChanges;
        var slots = _slots;
        var updates = new List<(int Key, NodeValue? Value, bool Removed)>(changes.Count);
        foreach (var (id, value) in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TrySlot(id, out var slot))
            {
                if (value is null) continue;
                slot = slots++; added = added.SetItem(id, slot);
            }
            updates.Add((slot, value is { } node ? new(node) : null, value is null));
            if (value is null) own = own.Remove(id);
        }
        patches = SnapshotIndex<NodeValue?>.SetMany(patches, updates, cancellationToken);
        foreach (var (id, value) in ownChanges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            own = changes.TryGetValue(id, out var node) && node is { IsDirectory: true }
                ? own.SetItem(id, value) : own.Remove(id);
        }
        return new(Basis, patches, added, own, slots);
    }

    internal SnapshotChildren Children(IReadOnlyList<ulong> children)
        => children as SnapshotChildren ?? new(Basis, children);

    private sealed class NodeList(SnapshotStorage store) : IReadOnlyList<DiskNode>
    {
        public int Count => store.Count;
        public DiskNode this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                var slot = SnapshotIndex<NodeValue?>.PhysicalIndex(store._patches, index);
                return SnapshotIndex<NodeValue?>.Find(store._patches, slot)?.Value?.Node ?? store.Basis.Nodes[slot];
            }
        }
        public IEnumerator<DiskNode> GetEnumerator()
        {
            using var patches = SnapshotIndex<NodeValue?>.Ordered(store._patches).GetEnumerator();
            var hasPatch = patches.MoveNext();
            for (var i = 0; i < store._slots; i++)
            {
                if (hasPatch && patches.Current.Key == i)
                {
                    if (!patches.Current.Removed) yield return patches.Current.Value!.Node;
                    hasPatch = patches.MoveNext();
                }
                else yield return store.Basis.Nodes[i];
            }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class IndexDictionary(SnapshotStorage store) : IReadOnlyDictionary<ulong, int>
    {
        public int Count => store.Count;
        public IEnumerable<ulong> Keys => store.Nodes.Select(node => node.Id);
        public IEnumerable<int> Values => Enumerable.Range(0, Count);
        public int this[ulong key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        public bool ContainsKey(ulong key) => store.TryGet(key, out _);
        public bool TryGetValue(ulong key, out int value)
        {
            if (store.TrySlot(key, out var slot) && SnapshotIndex<NodeValue?>.Find(store._patches, slot)?.Removed != true)
            {
                value = slot - SnapshotIndex<NodeValue?>.DeletedBefore(store._patches, slot); return true;
            }
            value = default; return false;
        }
        public IEnumerator<KeyValuePair<ulong, int>> GetEnumerator()
        {
            var index = 0;
            foreach (var node in store.Nodes) yield return new(node.Id, index++);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

internal sealed class SnapshotChildren : IReadOnlyList<ulong>
{
    private readonly SnapshotBasis _basis;
    private readonly IReadOnlyList<ulong> _original;
    private readonly SnapshotIndex<ulong>? _patches;
    private readonly ImmutableDictionary<ulong, int> _added;
    private readonly int _slots;
    public int Count => _slots - SnapshotIndex<ulong>.DeletedCount(_patches);

    internal SnapshotChildren(SnapshotBasis basis, IReadOnlyList<ulong> original)
        : this(basis, original, null, ImmutableDictionary<ulong, int>.Empty, original.Count) { }

    private SnapshotChildren(SnapshotBasis basis, IReadOnlyList<ulong> original, SnapshotIndex<ulong>? patches,
        ImmutableDictionary<ulong, int> added, int slots)
    { _basis = basis; _original = original; _patches = patches; _added = added; _slots = slots; }

    private int Find(ulong id)
    {
        if (_added.TryGetValue(id, out var index)) return index;
        var high = _original.Count - 1;
        while (high >= 0 && _original[high] >= ScanSnapshot.FreeSpaceId)
        {
            if (_original[high] == id) return high;
            high--;
        }
        if (!_basis.Indices.ContainsKey(id) || id >= ScanSnapshot.FreeSpaceId) return -1;
        var low = 0;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var order = _basis.CompareOriginal(_original[middle], id);
            if (order == 0) return middle;
            if (order < 0) low = middle + 1;
            else high = middle - 1;
        }
        return -1;
    }

    internal SnapshotChildren Set(ulong id, bool present)
    {
        var slot = Find(id);
        if (slot >= 0)
        {
            var removed = SnapshotIndex<ulong>.Find(_patches, slot)?.Removed ?? false;
            if (removed == !present) return this;
            return new(_basis, _original, SnapshotIndex<ulong>.Set(_patches, slot, id, !present), _added, _slots);
        }
        return !present ? this : new(_basis, _original,
            SnapshotIndex<ulong>.Set(_patches, _slots, id, false), _added.Add(id, _slots), _slots + 1);
    }

    public ulong this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            var slot = SnapshotIndex<ulong>.PhysicalIndex(_patches, index);
            return SnapshotIndex<ulong>.Find(_patches, slot)?.Value ?? _original[slot];
        }
    }

    public IEnumerator<ulong> GetEnumerator()
    {
        using var patches = SnapshotIndex<ulong>.Ordered(_patches).GetEnumerator();
        var hasPatch = patches.MoveNext();
        for (var i = 0; i < _slots; i++)
        {
            if (hasPatch && patches.Current.Key == i)
            {
                if (!patches.Current.Removed) yield return patches.Current.Value;
                hasPatch = patches.MoveNext();
            }
            else yield return _original[i];
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
