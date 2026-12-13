namespace Sector.Core;

internal sealed class SnapshotBuilder(string rootPath, bool isVolumeRoot)
{
    private Dictionary<ulong, int> _indices = [];
    private List<DiskEntry> _entries = [];

    public int Count => _entries.Count;
    public void ReleaseBuffers()
    {
        _indices = [];
        _entries = [];
    }
    public void Add(DiskEntry entry)
    {
        if (entry.Id == 0 || entry.Id > ScanSnapshot.VirtualRootId) return;
        entry = entry with
        {
            Name = entry.Name ?? string.Empty,
            LogicalBytes = Math.Max(0, entry.LogicalBytes),
            AllocatedBytes = Math.Max(0, entry.AllocatedBytes)
        };
        if (_indices.TryGetValue(entry.Id, out var index)) _entries[index] = entry;
        else { _indices.Add(entry.Id, _entries.Count); _entries.Add(entry); }
    }

    public ScanSnapshot Build(ScanStatistics stats, CancellationToken cancellationToken = default)
    {
        var count = _entries.Count;
        var rootIndex = -1;
        for (var i = 0; i < count; i++)
            if (_entries[i].ParentId == 0 && _entries[i].IsDirectory) { rootIndex = i; break; }
        var virtualRoot = rootIndex < 0;
        var treeCount = count + (virtualRoot ? 1 : 0);
        if (virtualRoot) rootIndex = count;
        var rootId = virtualRoot ? ScanSnapshot.VirtualRootId : _entries[rootIndex].Id;
        var parents = new int[treeCount];
        var childCounts = new int[treeCount];
        for (var i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var entry = _entries[i];
            parents[i] = i == rootIndex ? -1
                : _indices.TryGetValue(entry.ParentId, out var parent) && parent != i && _entries[parent].IsDirectory
                    ? parent : rootIndex;
        }
        parents[rootIndex] = -1;

        // Break invalid functional-parent cycles before constructing adjacency arrays.
        var colors = new byte[treeCount];
        var walk = new List<int>();
        for (var i = 0; i < treeCount; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (colors[i] != 0) continue;
            walk.Clear();
            var cursor = i;
            while (cursor >= 0 && colors[cursor] == 0)
            {
                colors[cursor] = 1;
                walk.Add(cursor);
                cursor = parents[cursor];
            }
            if (cursor >= 0 && colors[cursor] == 1) parents[cursor] = rootIndex;
            foreach (var visited in walk) colors[visited] = 2;
        }
        for (var i = 0; i < treeCount; i++) if (parents[i] >= 0) childCounts[parents[i]]++;
        var starts = new int[treeCount + 1];
        for (var i = 0; i < treeCount; i++) starts[i + 1] = starts[i] + childCounts[i];
        var childIndices = new int[Math.Max(0, treeCount - 1)];
        var positions = (int[])starts.Clone();
        for (var i = 0; i < treeCount; i++) if (parents[i] >= 0) childIndices[positions[parents[i]]++] = i;

        // Reverse breadth-first order gives bottom-up totals without recursive depth limits.
        var traversal = new int[treeCount];
        traversal[0] = rootIndex;
        var visitedCount = 1;
        for (var cursor = 0; cursor < visitedCount; cursor++)
        {
            if ((cursor & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var node = traversal[cursor];
            for (var c = starts[node]; c < starts[node + 1]; c++) traversal[visitedCount++] = childIndices[c];
        }
        var logical = new long[treeCount];
        var allocated = new long[treeCount];
        var files = new long[treeCount];
        var directories = new long[treeCount];
        for (var offset = visitedCount - 1; offset >= 0; offset--)
        {
            if ((offset & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var i = traversal[offset];
            if (i < count)
            {
                logical[i] = SaturatingAdd(logical[i], _entries[i].LogicalBytes);
                allocated[i] = SaturatingAdd(allocated[i], _entries[i].AllocatedBytes);
                if (!_entries[i].IsDirectory) files[i]++;
            }
            var parent = parents[i];
            if (parent < 0) continue;
            logical[parent] = SaturatingAdd(logical[parent], logical[i]);
            allocated[parent] = SaturatingAdd(allocated[parent], allocated[i]);
            files[parent] += files[i];
            directories[parent] += directories[i] + (i < count && _entries[i].IsDirectory ? 1 : 0);
        }

        var includeFree = isVolumeRoot && stats.CapacityBytes > 0;
        var unaccounted = includeFree ? Math.Max(0, stats.UsedBytes - allocated[rootIndex]) : 0;
        var nodes = new DiskNode[treeCount + (includeFree ? 1 : 0) + (unaccounted > 0 ? 1 : 0)];
        var indices = new Dictionary<ulong, int>(nodes.Length);
        var ownSizes = new Dictionary<ulong, NodeOwnSize>();
        long incomplete = 0;
        var sizeOrder = Comparer<int>.Create((a, b) =>
        {
            var size = allocated[b].CompareTo(allocated[a]);
            if (size == 0) size = logical[b].CompareTo(logical[a]);
            return size != 0 ? size : _entries[a].Id.CompareTo(_entries[b].Id);
        });
        for (var i = 0; i < treeCount; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var entry = i < count ? _entries[i]
                : new DiskEntry(rootId, 0, rootPath.TrimEnd('\\', '/'), 0, 0, true);
            if (entry.IsIncomplete) incomplete++;
            if (entry.IsDirectory && (entry.LogicalBytes != 0 || entry.AllocatedBytes != 0))
                ownSizes.Add(entry.Id, new(entry.LogicalBytes, entry.AllocatedBytes));
            var extra = i == rootIndex && includeFree ? 1 + (unaccounted > 0 ? 1 : 0) : 0;
            var children = childCounts[i] + extra == 0 ? Array.Empty<ulong>() : new ulong[childCounts[i] + extra];
            if (childCounts[i] > 0)
            {
                Array.Sort(childIndices, starts[i], childCounts[i], sizeOrder);
                for (var c = 0; c < childCounts[i]; c++) children[c] = _entries[childIndices[starts[i] + c]].Id;
            }
            if (extra > 0)
            {
                children[childCounts[i]] = ScanSnapshot.FreeSpaceId;
                if (unaccounted > 0) children[childCounts[i] + 1] = ScanSnapshot.UnaccountedSpaceId;
            }
            nodes[i] = new(entry.Id, parents[i] < 0 ? 0 : parents[i] == rootIndex ? rootId : _entries[parents[i]].Id,
                entry.Name, logical[i], allocated[i], entry.IsDirectory, children.Length == 0 ? children : Array.AsReadOnly(children), files[i], directories[i],
                entry.ModifiedUtc, entry.IsReparsePoint, entry.IsMetadata, IsIncomplete: entry.IsIncomplete);
            indices.Add(entry.Id, i);
        }
        if (includeFree)
        {
            var next = treeCount;
            nodes[next] = new(ScanSnapshot.FreeSpaceId, rootId, "空闲空间", stats.FreeBytes, stats.FreeBytes,
                false, Array.Empty<ulong>(), 0, 0, null, SyntheticKind: SyntheticKind.FreeSpace);
            indices.Add(ScanSnapshot.FreeSpaceId, next++);
            if (unaccounted > 0)
            {
                nodes[next] = new(ScanSnapshot.UnaccountedSpaceId, rootId, "系统及未归属空间", unaccounted, unaccounted,
                    false, Array.Empty<ulong>(), 0, 0, null, SyntheticKind: SyntheticKind.UnaccountedSpace);
                indices.Add(ScanSnapshot.UnaccountedSpaceId, next);
            }
        }
        return new(rootPath, rootId, nodes, indices, stats with
        {
            Files = files[rootIndex], Directories = directories[rootIndex], IncompleteEntries = incomplete
        }, isVolumeRoot, ownSizes: ownSizes);
    }

    internal static long SaturatingAdd(long left, long right) => long.MaxValue - left < right ? long.MaxValue : left + right;
}
