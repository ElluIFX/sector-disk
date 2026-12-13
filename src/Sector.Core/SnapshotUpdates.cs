namespace Sector.Core;

public readonly record struct VolumeSpace(long CapacityBytes, long FreeBytes);

public static class SnapshotUpdates
{
    private readonly record struct Totals(Int128 Logical, Int128 Allocated, Int128 Files, Int128 Directories)
    {
        public static Totals operator +(Totals a, Totals b)
            => new(a.Logical + b.Logical, a.Allocated + b.Allocated, a.Files + b.Files, a.Directories + b.Directories);
        public static Totals operator -(Totals a, Totals b)
            => new(a.Logical - b.Logical, a.Allocated - b.Allocated, a.Files - b.Files, a.Directories - b.Directories);
        internal static Totals Node(DiskNode node) => new(node.LogicalBytes, node.AllocatedBytes, node.FileCount, node.DirectoryCount);
        internal static Totals Edge(DiskNode node) => Node(node) + new Totals(0, 0, 0, node.IsDirectory ? 1 : 0);
        internal static Totals Own(NodeOwnSize own, bool directory) => new(own.Logical, own.Allocated, directory ? 0 : 1, 0);
    }

    public static ScanSnapshot RemoveSubtrees(ScanSnapshot source, IEnumerable<ulong> removedRootIds,
        VolumeSpace? space = null, CancellationToken cancellationToken = default)
        => ApplyChanges(source, [], removedRootIds, space, cancellationToken);

    public static ScanSnapshot ApplyChanges(ScanSnapshot source, IEnumerable<DiskEntry> upserts,
        IEnumerable<ulong> removedRootIds, VolumeSpace? space = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(removedRootIds);
        cancellationToken.ThrowIfCancellationRequested();
        if (space is { } volume && (volume.CapacityBytes < 0 || volume.FreeBytes < 0 || volume.FreeBytes > volume.CapacityBytes))
            throw new ArgumentOutOfRangeException(nameof(space));

        var entries = new Dictionary<ulong, DiskEntry>();
        foreach (var entry in upserts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Id == 0 || entry.Id > ScanSnapshot.VirtualRootId)
                throw new ArgumentException("An update cannot replace a reserved space node.", nameof(upserts));
            if (entry.Id == source.RootId && (!entry.IsDirectory || entry.ParentId != 0))
                throw new ArgumentException("An update cannot move or replace the scan root.", nameof(upserts));
            entries[entry.Id] = entry with
            {
                Name = entry.Name ?? string.Empty,
                LogicalBytes = Math.Max(0, entry.LogicalBytes),
                AllocatedBytes = Math.Max(0, entry.AllocatedBytes)
            };
        }

        var removed = new HashSet<ulong>();
        var pending = new Stack<ulong>();
        foreach (var id in removedRootIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (id == source.RootId || id >= ScanSnapshot.VirtualRootId)
                throw new ArgumentException("The scan root and synthetic space nodes cannot be removed.", nameof(removedRootIds));
            pending.Push(id);
        }
        foreach (var entry in entries.Values)
            if (source.TryGetNode(entry.Id, out var old) && old.IsDirectory != entry.IsDirectory)
                foreach (var child in old.Children) pending.Push(child);
        while (pending.TryPop(out var id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entries.ContainsKey(id) || !source.TryGetNode(id, out var node) || node.IsSynthetic || !removed.Add(id)) continue;
            foreach (var child in node.Children) pending.Push(child);
        }

        if (entries.Count == 0 && removed.Count == 0 && space is null) return source;
        var changes = new Dictionary<ulong, DiskNode?>();
        var ownChanges = new Dictionary<ulong, NodeOwnSize>();
        foreach (var id in removed) changes[id] = null;
        foreach (var entry in entries.Values)
        {
            var exists = source.TryGetNode(entry.Id, out var old);
            var children = exists && old.IsDirectory && entry.IsDirectory ? old.Children : Array.Empty<ulong>();
            changes[entry.Id] = new(entry.Id, entry.ParentId, entry.Name,
                exists ? old.LogicalBytes : entry.LogicalBytes,
                exists ? old.AllocatedBytes : entry.AllocatedBytes, entry.IsDirectory, children,
                exists ? old.FileCount : entry.IsDirectory ? 0 : 1, exists ? old.DirectoryCount : 0,
                entry.ModifiedUtc, entry.IsReparsePoint, entry.IsMetadata, IsIncomplete: entry.IsIncomplete);
            ownChanges[entry.Id] = new(entry.LogicalBytes, entry.AllocatedBytes);
        }

        bool TryCurrent(ulong id, out DiskNode node)
        {
            if (changes.TryGetValue(id, out var changed)) { node = changed.GetValueOrDefault(); return changed.HasValue; }
            return source.TryGetNode(id, out node);
        }

        foreach (var id in entries.Keys)
        {
            var node = changes[id]!.Value;
            if (id != source.RootId && (!TryCurrent(node.ParentId, out var parent) || !parent.IsDirectory || parent.IsSynthetic))
                changes[id] = node with { ParentId = source.RootId };
        }
        var validated = new HashSet<ulong> { source.RootId };
        foreach (var id in entries.Keys)
        {
            var path = new HashSet<ulong>();
            var cursor = id;
            while (!validated.Contains(cursor) && TryCurrent(cursor, out var node))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!path.Add(cursor)) throw new ArgumentException("The update would create a directory cycle.", nameof(upserts));
                cursor = node.ParentId;
            }
            validated.UnionWith(path);
        }

        var dirty = new HashSet<ulong>();
        var deltas = new Dictionary<ulong, Totals>();
        void MarkDirty(ulong id)
        {
            while (id != 0 && TryCurrent(id, out var node) && !node.IsSynthetic && dirty.Add(id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                id = node.ParentId;
            }
        }
        void AddDelta(ulong id, Totals delta)
        {
            if (!TryCurrent(id, out _)) return;
            deltas[id] = deltas.GetValueOrDefault(id) + delta;
            MarkDirty(id);
        }
        void SetChild(ulong parentId, ulong id, bool present)
        {
            if (!TryCurrent(parentId, out var parent)) return;
            var children = source.Storage.Children(parent.Children).Set(id, present);
            changes[parentId] = parent with { Children = children };
            MarkDirty(parentId);
        }

        foreach (var id in removed)
        {
            var old = source.GetNode(id);
            if (TryCurrent(old.ParentId, out _))
            {
                SetChild(old.ParentId, id, false);
                AddDelta(old.ParentId, default(Totals) - Totals.Edge(old));
            }
        }
        foreach (var id in entries.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = changes[id]!.Value;
            var exists = source.TryGetNode(id, out var old);
            if (exists)
            {
                var before = source.Storage.OwnSize(old);
                AddDelta(id, Totals.Own(ownChanges[id], current.IsDirectory) - Totals.Own(before, old.IsDirectory));
                if (old.ParentId != current.ParentId)
                {
                    SetChild(old.ParentId, id, false);
                    AddDelta(old.ParentId, default(Totals) - Totals.Edge(old));
                }
            }
            if ((!exists || old.ParentId != current.ParentId) && id != source.RootId)
                SetChild(current.ParentId, id, true);
            MarkDirty(id);
        }

        var dependencies = new Dictionary<ulong, int>();
        foreach (var id in dirty)
        {
            var parent = TryCurrent(id, out var node) ? node.ParentId : 0;
            if (dirty.Contains(parent)) dependencies[parent] = dependencies.GetValueOrDefault(parent) + 1;
        }
        var ready = new Queue<ulong>(dirty.Where(id => dependencies.GetValueOrDefault(id) == 0));
        var processed = 0;
        while (ready.TryDequeue(out var id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = TryCurrent(id, out var found) ? found : throw new InvalidOperationException("A dirty node disappeared.");
            var exists = source.TryGetNode(id, out var old);
            var total = Totals.Node(node) + deltas.GetValueOrDefault(id);
            if (exists && (old.LogicalBytes == long.MaxValue || old.AllocatedBytes == long.MaxValue
                || old.FileCount == long.MaxValue || old.DirectoryCount == long.MaxValue))
            {
                var own = ownChanges.TryGetValue(id, out var replacement) ? replacement : source.Storage.OwnSize(old);
                total = Totals.Own(own, node.IsDirectory);
                foreach (var childId in node.Children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryCurrent(childId, out var child) && !child.IsSynthetic) total += Totals.Edge(child);
                }
            }
            node = node with
            {
                LogicalBytes = Clamp(total.Logical), AllocatedBytes = Clamp(total.Allocated),
                FileCount = Clamp(total.Files), DirectoryCount = Clamp(total.Directories)
            };
            changes[id] = node;
            processed++;
            if (node.ParentId != 0 && TryCurrent(node.ParentId, out _))
            {
                var contribution = Totals.Edge(node);
                if (exists && old.ParentId == node.ParentId) contribution -= Totals.Edge(old);
                deltas[node.ParentId] = deltas.GetValueOrDefault(node.ParentId) + contribution;
                if (dependencies.TryGetValue(node.ParentId, out var remaining))
                {
                    dependencies[node.ParentId] = remaining - 1;
                    if (remaining == 1) ready.Enqueue(node.ParentId);
                }
            }
        }
        if (processed != dirty.Count) throw new InvalidOperationException("The updated hierarchy contains a cycle.");

        var root = TryCurrent(source.RootId, out var currentRoot) ? currentRoot : source.Root;
        var incomplete = source.Stats.IncompleteEntries;
        foreach (var id in removed) if (source.GetNode(id).IsIncomplete) incomplete--;
        foreach (var entry in entries.Values)
        {
            if (source.TryGetNode(entry.Id, out var old) && old.IsIncomplete) incomplete--;
            if (entry.IsIncomplete) incomplete++;
        }
        var stats = source.Stats with
        {
            Files = root.FileCount, Directories = root.DirectoryCount, IncompleteEntries = Math.Max(0, incomplete),
            CapacityBytes = space?.CapacityBytes ?? source.Stats.CapacityBytes,
            FreeBytes = space?.FreeBytes ?? source.Stats.FreeBytes
        };
        if (source.IsVolumeRoot && !source.IsFiltered)
        {
            var children = source.Storage.Children(root.Children);
            if (stats.CapacityBytes > 0)
            {
                changes[ScanSnapshot.FreeSpaceId] = new(ScanSnapshot.FreeSpaceId, root.Id, "空闲空间", stats.FreeBytes, stats.FreeBytes,
                    false, Array.Empty<ulong>(), 0, 0, null, SyntheticKind: SyntheticKind.FreeSpace);
                children = children.Set(ScanSnapshot.FreeSpaceId, true);
                var unaccounted = Math.Max(0, stats.UsedBytes - root.AllocatedBytes);
                if (unaccounted > 0)
                {
                    changes[ScanSnapshot.UnaccountedSpaceId] = new(ScanSnapshot.UnaccountedSpaceId, root.Id, "系统及未归属空间", unaccounted, unaccounted,
                        false, Array.Empty<ulong>(), 0, 0, null, SyntheticKind: SyntheticKind.UnaccountedSpace);
                    children = children.Set(ScanSnapshot.UnaccountedSpaceId, true);
                }
                else
                {
                    changes[ScanSnapshot.UnaccountedSpaceId] = null;
                    children = children.Set(ScanSnapshot.UnaccountedSpaceId, false);
                }
            }
            else
            {
                changes[ScanSnapshot.FreeSpaceId] = null; changes[ScanSnapshot.UnaccountedSpaceId] = null;
                children = children.Set(ScanSnapshot.FreeSpaceId, false).Set(ScanSnapshot.UnaccountedSpaceId, false);
            }
            changes[root.Id] = root with { Children = children };
        }
        return new(source.RootPath, source.RootId, source.Storage.Apply(changes, ownChanges, cancellationToken),
            stats, source.IsVolumeRoot, source.IsFiltered);
    }

    private static long Clamp(Int128 value) => value <= 0 ? 0 : value >= long.MaxValue ? long.MaxValue : (long)value;
}
