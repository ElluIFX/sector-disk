namespace Sector.Core;

public enum ScanMode { Unknown, Mft, Directory }
public enum ScanPhase { Starting, Scanning, Complete, Cancelled, Failed }
public enum SyntheticKind { None, FreeSpace, UnaccountedSpace, SmallItems }

public readonly record struct DiskEntry(
    ulong Id, ulong ParentId, string Name, long LogicalBytes, long AllocatedBytes,
    bool IsDirectory, DateTimeOffset? ModifiedUtc = null, bool IsReparsePoint = false,
    bool IsMetadata = false, bool IsIncomplete = false);

public readonly record struct DiskNode(
    ulong Id, ulong ParentId, string Name, long LogicalBytes, long AllocatedBytes,
    bool IsDirectory, IReadOnlyList<ulong> Children, long FileCount, long DirectoryCount,
    DateTimeOffset? ModifiedUtc, bool IsReparsePoint = false, bool IsMetadata = false,
    SyntheticKind SyntheticKind = SyntheticKind.None, bool IsIncomplete = false)
{
    public bool IsSynthetic => SyntheticKind != SyntheticKind.None;
}

public sealed record ScanProgress
{
    public long ProcessedEntries { get; init; }
    public long TotalEntries { get; init; }
    public long Files { get; init; }
    public long Directories { get; init; }
    public long BytesRead { get; init; }
    public long Skipped { get; init; }
    public TimeSpan Elapsed { get; init; }
    public ScanMode Mode { get; init; }
    public ScanPhase Phase { get; init; }
    public bool IsComplete => Phase == ScanPhase.Complete;
    public bool IsCancelled => Phase == ScanPhase.Cancelled;
    public double? Fraction => TotalEntries > 0 ? Math.Clamp((double)ProcessedEntries / TotalEntries, 0, 1) : null;
}

public sealed record ScanStatistics
{
    public long ProcessedEntries { get; init; }
    public long TotalEntries { get; init; }
    public long Files { get; init; }
    public long Directories { get; init; }
    public long BytesRead { get; init; }
    public long Skipped { get; init; }
    public long IncompleteEntries { get; init; }
    public long CapacityBytes { get; init; }
    public long FreeBytes { get; init; }
    public long UsedBytes => Math.Max(0, CapacityBytes - FreeBytes);
    public TimeSpan Elapsed { get; init; }
    public ScanMode Mode { get; init; }
    public ScanPhase Phase { get; init; }
    public string? Error { get; init; }
    public bool IsComplete => Phase == ScanPhase.Complete;
    public bool IsCancelled => Phase == ScanPhase.Cancelled;
}

public sealed class ScanSnapshot
{
    public const ulong VirtualRootId = ulong.MaxValue - 3;
    public const ulong FreeSpaceId = ulong.MaxValue - 2;
    public const ulong UnaccountedSpaceId = ulong.MaxValue - 1;
    internal SnapshotStorage Storage { get; }

    internal ScanSnapshot(string rootPath, ulong rootId, DiskNode[] nodes,
        Dictionary<ulong, int> indices, ScanStatistics stats, bool isVolumeRoot, bool isFiltered = false,
        Dictionary<ulong, NodeOwnSize>? ownSizes = null)
        : this(rootPath, rootId, new SnapshotStorage(nodes, indices, ownSizes), stats, isVolumeRoot, isFiltered) { }

    internal ScanSnapshot(string rootPath, ulong rootId, SnapshotStorage storage,
        ScanStatistics stats, bool isVolumeRoot, bool isFiltered = false)
    {
        RootPath = rootPath;
        RootId = rootId;
        Storage = storage;
        Stats = stats;
        IsVolumeRoot = isVolumeRoot;
        IsFiltered = isFiltered;
    }

    public string RootPath { get; }
    public ulong RootId { get; }
    public IReadOnlyList<DiskNode> Nodes => Storage.Nodes;
    public ScanStatistics Stats { get; }
    public bool IsVolumeRoot { get; }
    public bool IsFiltered { get; }
    public DiskNode Root => GetNode(RootId);
    public IReadOnlyDictionary<ulong, int> ById => Storage.Indices;

    public DiskNode GetNode(ulong id) => TryGetNode(id, out var node)
        ? node : throw new KeyNotFoundException($"Node {id} does not exist in this snapshot.");

    public bool TryGetNode(ulong id, out DiskNode node)
    {
        return Storage.TryGet(id, out node);
    }

    public bool TryGetEntry(ulong id, out DiskEntry entry)
    {
        if (!TryGetNode(id, out var node) || node.IsSynthetic) { entry = default; return false; }
        var own = Storage.OwnSize(node);
        entry = new(node.Id, node.ParentId, node.Name, own.Logical, own.Allocated, node.IsDirectory,
            node.ModifiedUtc, node.IsReparsePoint, node.IsMetadata, node.IsIncomplete);
        return true;
    }

    internal ScanSnapshot AsFiltered(bool isVolumeRoot) => new(RootPath, RootId, Storage, Stats, isVolumeRoot, true);
    internal ScanSnapshot WithStatistics(ScanStatistics stats) => new(RootPath, RootId, Storage, stats, IsVolumeRoot, IsFiltered);

    public string BuildPath(ulong id)
    {
        if (!TryGetNode(id, out var node)) return RootPath;
        if (id == RootId || node.IsSynthetic) return RootPath;
        var names = new List<string>();
        for (var remaining = Nodes.Count; remaining > 0 && node.Id != RootId; remaining--)
        {
            names.Add(node.Name);
            if (!TryGetNode(node.ParentId, out node)) break;
        }
        names.Reverse();
        var separator = RootPath.Contains('\\') || RootPath.Contains(':') ? '\\' : Path.DirectorySeparatorChar;
        return RootPath.TrimEnd('\\', '/') + separator + string.Join(separator, names);
    }

    public static ScanSnapshot Create(string rootPath, IEnumerable<DiskEntry> entries,
        ScanStatistics? stats = null, bool isVolumeRoot = false)
    {
        var builder = new SnapshotBuilder(rootPath, isVolumeRoot);
        foreach (var entry in entries) builder.Add(entry);
        return builder.Build(stats ?? new ScanStatistics { Phase = ScanPhase.Complete });
    }
}
