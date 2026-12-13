namespace Sector.Core;

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);
    public bool Contains(double x, double y) => x >= X && y >= Y && x < Right && y < Bottom;
    public RectD Inset(double padding, double header = 0) => new(X + padding, Y + padding + header,
        Math.Max(0, Width - padding * 2), Math.Max(0, Height - padding * 2 - header));
}

public sealed record TreemapOptions
{
    public int MaxDepth { get; init; } = 4;
    public double MinimumArea { get; init; } = 72;
    public bool UseAllocatedBytes { get; init; } = true;
    public bool ShowFreeSpace { get; init; }
    public bool ShowUnaccountedSpace { get; init; } = true;
    public double Padding { get; init; } = 2;
    public double HeaderHeight { get; init; } = 18;
    public ulong? ExpandedNodeId { get; init; }
}

public readonly record struct TreemapTile(ulong NodeId, ulong ParentId, RectD Bounds, RectD ContentBounds,
    int Depth, bool IsDirectory, SyntheticKind SyntheticKind, long Bytes, int AggregateCount = 0, string? Label = null,
    long AggregateLogicalBytes = 0, long AggregateAllocatedBytes = 0, long AggregateFileCount = 0, long AggregateDirectoryCount = 0)
{
    public bool IsSynthetic => SyntheticKind != SyntheticKind.None;
}

public static class TreemapLayout
{
    private readonly record struct Item(ulong Id, double Area, long Bytes, int AggregateCount = 0, string? Label = null,
        long AggregateLogicalBytes = 0, long AggregateAllocatedBytes = 0, long AggregateFileCount = 0, long AggregateDirectoryCount = 0);

    public static IReadOnlyList<TreemapTile> Build(ScanSnapshot snapshot, ulong rootId, RectD bounds, TreemapOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var result = new List<TreemapTile>();
        foreach (var batch in BuildBatches(snapshot, rootId, bounds, options, cancellationToken: cancellationToken))
            result.AddRange(batch);
        return result;
    }

    public static IEnumerable<TreemapTile[]> BuildBatches(ScanSnapshot snapshot, ulong rootId, RectD bounds,
        TreemapOptions? options = null, int batchSize = 512, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        cancellationToken.ThrowIfCancellationRequested();
        return Enumerate();

        IEnumerable<TreemapTile[]> Enumerate()
        {
            var batch = new TreemapTile[batchSize];
            var count = 0;
            foreach (var tile in GenerateTiles(snapshot, rootId, bounds, options ?? new(), cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                batch[count++] = tile;
                if (count != batch.Length) continue;
                yield return batch;
                cancellationToken.ThrowIfCancellationRequested();
                batch = new TreemapTile[batchSize];
                count = 0;
            }
            if (count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return batch[..count];
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    public static IReadOnlyList<TreemapTile> BuildAdditionalDepths(ScanSnapshot snapshot, ulong rootId,
        IReadOnlyList<TreemapTile> existingTiles, int previousMaxDepth, TreemapOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(existingTiles);
        cancellationToken.ThrowIfCancellationRequested();
        var effective = options ?? new();
        var maxDepth = Math.Clamp(effective.MaxDepth, 1, 16);
        if (maxDepth <= previousMaxDepth) return [];
        var minArea = Math.Max(1, effective.MinimumArea);
        var aggregateIds = new HashSet<ulong>();
        var seeds = new Queue<(DiskNode Node, RectD Region, int Depth, int Limit)>();
        foreach (var tile in existingTiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tile.AggregateCount > 0) aggregateIds.Add(tile.NodeId);
            if (!tile.IsDirectory || tile.IsSynthetic || tile.Depth != previousMaxDepth) continue;
            if (tile.ContentBounds.Area < minArea) continue;
            if (!snapshot.TryGetNode(tile.NodeId, out var node) || !node.IsDirectory) continue;
            seeds.Enqueue((node, tile.ContentBounds, previousMaxDepth + 1, maxDepth));
        }
        if (seeds.Count == 0) return [];
        var result = new List<TreemapTile>();
        foreach (var tile in GenerateFromSeeds(snapshot, rootId, seeds, effective, aggregateIds, cancellationToken))
            result.Add(tile);
        return result;
    }

    private static IEnumerable<TreemapTile> GenerateTiles(ScanSnapshot snapshot, ulong rootId, RectD bounds,
        TreemapOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!snapshot.TryGetNode(rootId, out var root) || !root.IsDirectory || bounds.Area <= 0)
            yield break;
        var maxDepth = Math.Clamp(options.MaxDepth, 1, 16);
        var pending = new Queue<(DiskNode Node, RectD Region, int Depth, int Limit)>();
        pending.Enqueue((root, bounds, 1, maxDepth));
        foreach (var tile in GenerateFromSeeds(snapshot, rootId, pending, options, [], cancellationToken))
            yield return tile;
    }

    private static IEnumerable<TreemapTile> GenerateFromSeeds(ScanSnapshot snapshot, ulong rootId,
        Queue<(DiskNode Node, RectD Region, int Depth, int Limit)> pending, TreemapOptions options,
        HashSet<ulong> aggregateIds, CancellationToken cancellationToken)
    {
        var minArea = Math.Max(1, options.MinimumArea);
        var expansionPath = new HashSet<ulong>();
        if (options.ExpandedNodeId is { } expanded && snapshot.TryGetNode(expanded, out var expandedNode)
            && expandedNode.IsDirectory && !expandedNode.IsSynthetic)
        {
            var cursor = expanded;
            while (cursor != rootId && snapshot.TryGetNode(cursor, out var ancestor) && expansionPath.Add(cursor))
            {
                cancellationToken.ThrowIfCancellationRequested();
                cursor = ancestor.ParentId;
            }
            if (cursor != rootId) expansionPath.Clear();
        }
        while (pending.TryDequeue(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var tile in Visit(directory.Node, directory.Region, directory.Depth, directory.Limit))
                yield return tile;
        }

        IEnumerable<TreemapTile> Visit(DiskNode parent, RectD region, int depth, int depthLimit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (region.Area <= 0 || depth > depthLimit) yield break;
            double total = 0;
            var processed = 0;
            foreach (var childId in parent.Children)
            {
                if ((processed++ & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var child = snapshot.GetNode(childId);
                if (Visible(child)) total += Weight(child);
            }
            if (total <= 0) yield break;
            var scale = region.Area / total;
            var candidates = new List<Item>();
            double omittedArea = 0;
            long omittedBytes = 0;
            long omittedLogical = 0;
            long omittedAllocated = 0;
            long omittedFiles = 0;
            long omittedDirectories = 0;
            var omittedCount = 0;
            var omittedNonFiles = false;
            foreach (var childId in parent.Children)
            {
                if ((processed++ & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var child = snapshot.GetNode(childId);
                if (!Visible(child)) continue;
                var size = Weight(child);
                var area = size * scale;
                if (area >= minArea) candidates.Add(new(child.Id, area, size));
                else if (size > 0) Omit(child, area, size);
            }
            if (omittedCount > 0)
            {
                var id = AggregateId(parent.Id);
                var label = $"{(omittedNonFiles ? "小项目" : "小文件")} · {omittedCount:N0} 项";
                candidates.Add(new(id, omittedArea, omittedBytes, omittedCount, label,
                    omittedLogical, omittedAllocated, omittedFiles, omittedDirectories));
            }
            SortCandidates(candidates, cancellationToken);
            if (candidates.Count == 0) yield break;
            var remaining = region;
            var cursor = 0;
            while (cursor < candidates.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rowStart = cursor;
                var sum = candidates[cursor].Area;
                var min = sum;
                var max = sum;
                cursor++;
                var shortest = Math.Min(remaining.Width, remaining.Height);
                if (shortest <= 0) break;
                var score = Worst(sum, min, max, shortest);
                while (cursor < candidates.Count)
                {
                    if ((cursor & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var next = candidates[cursor].Area;
                    var nextScore = Worst(sum + next, Math.Min(min, next), Math.Max(max, next), shortest);
                    if (nextScore > score) break;
                    sum += next; min = Math.Min(min, next); max = Math.Max(max, next);
                    score = nextScore; cursor++;
                }
                var vertical = remaining.Width >= remaining.Height;
                var thickness = vertical ? sum / remaining.Height : sum / remaining.Width;
                thickness = Math.Min(thickness, vertical ? remaining.Width : remaining.Height);
                var position = vertical ? remaining.Y : remaining.X;
                for (var i = rowStart; i < cursor; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = candidates[i];
                    var length = thickness > 0 ? item.Area / thickness : 0;
                    var rect = vertical ? new RectD(remaining.X, position, thickness, Math.Min(length, remaining.Bottom - position))
                        : new RectD(position, remaining.Y, Math.Min(length, remaining.Right - position), thickness);
                    position += length;
                    if (item.AggregateCount > 0)
                    {
                        yield return new(item.Id, parent.Id, rect, rect, depth, false, SyntheticKind.SmallItems,
                            item.Bytes, item.AggregateCount, item.Label, item.AggregateLogicalBytes, item.AggregateAllocatedBytes,
                            item.AggregateFileCount, item.AggregateDirectoryCount);
                        continue;
                    }
                    var node = snapshot.GetNode(item.Id);
                    var content = rect.Inset(Math.Max(0, options.Padding), node.IsDirectory ? Math.Max(0, options.HeaderHeight) : 0);
                    var childLimit = expansionPath.Contains(node.Id) ? Math.Min(16, Math.Max(depthLimit, depth + 1)) : depthLimit;
                    if (node.IsDirectory && content.Area >= minArea && depth < childLimit)
                        pending.Enqueue((node, content, depth + 1, childLimit));
                    yield return new(node.Id, parent.Id, rect, content, depth, node.IsDirectory, node.SyntheticKind, item.Bytes);
                }
                remaining = vertical ? new(remaining.X + thickness, remaining.Y, Math.Max(0, remaining.Width - thickness), remaining.Height)
                    : new(remaining.X, remaining.Y + thickness, remaining.Width, Math.Max(0, remaining.Height - thickness));
            }
            void Omit(DiskNode node, double area, long bytes)
            {
                omittedArea += area;
                omittedBytes = SnapshotBuilder.SaturatingAdd(omittedBytes, bytes);
                omittedLogical = SnapshotBuilder.SaturatingAdd(omittedLogical, node.LogicalBytes);
                omittedAllocated = SnapshotBuilder.SaturatingAdd(omittedAllocated, node.AllocatedBytes);
                if (!node.IsSynthetic)
                {
                    omittedFiles = SnapshotBuilder.SaturatingAdd(omittedFiles, node.IsDirectory ? node.FileCount : 1);
                    if (node.IsDirectory)
                        omittedDirectories = SnapshotBuilder.SaturatingAdd(omittedDirectories,
                            SnapshotBuilder.SaturatingAdd(node.DirectoryCount, 1));
                }
                omittedCount++;
                omittedNonFiles |= node.IsDirectory || node.IsSynthetic;
            }
        }

        bool Visible(DiskNode node) => node.SyntheticKind switch
        {
            SyntheticKind.FreeSpace => options.ShowFreeSpace && !snapshot.IsFiltered,
            SyntheticKind.UnaccountedSpace => options.ShowUnaccountedSpace && !snapshot.IsFiltered,
            _ => true
        };
        long Weight(DiskNode node) => options.UseAllocatedBytes ? node.AllocatedBytes : node.LogicalBytes;
        ulong AggregateId(ulong parentId)
        {
            var hash = parentId + 0x9E3779B97F4A7C15UL;
            hash = (hash ^ (hash >> 30)) * 0xBF58476D1CE4E5B9UL;
            hash = (hash ^ (hash >> 27)) * 0x94D049BB133111EBUL;
            hash ^= hash >> 31;
            var candidate = 0xFFFF000000000000UL | (hash & 0x0000FFFFFFFFFFFFUL);
            while (candidate >= ScanSnapshot.VirtualRootId || snapshot.ById.ContainsKey(candidate) || !aggregateIds.Add(candidate)) candidate--;
            return candidate;
        }
    }

    private static void SortCandidates(List<Item> candidates, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var comparisons = 0;
        try
        {
            candidates.Sort((a, b) =>
            {
                if ((comparisons++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var size = b.Bytes.CompareTo(a.Bytes);
                return size != 0 ? size : a.Id.CompareTo(b.Id);
            });
        }
        catch (InvalidOperationException exception) when (exception.InnerException is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    public static TreemapTile? HitTest(IReadOnlyList<TreemapTile> tiles, double x, double y)
    {
        for (var i = tiles.Count - 1; i >= 0; i--) if (tiles[i].Bounds.Contains(x, y)) return tiles[i];
        return null;
    }

    private static double Worst(double sum, double min, double max, double side)
    {
        if (min <= 0 || sum <= 0 || side <= 0) return double.PositiveInfinity;
        var square = side * side;
        return Math.Max(square * max / (sum * sum), sum * sum / (square * min));
    }
}
