using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Sector.Core;
using Windows.Foundation;

namespace Sector.App.Controls;

internal sealed partial class TreemapView
{
    private const int CacheBatchSize = 512;
    private const int MaxDepthLayers = 16;
    private const double HitCellSize = 64;

    private sealed class ProgressiveScene(long generation, ScanSnapshot snapshot, ulong root, bool navigation, PreparedScene? prepared, bool animateAll)
    {
        public readonly long Generation = generation;
        public readonly ScanSnapshot Snapshot = snapshot;
        public readonly ulong Root = root;
        public readonly bool Navigation = navigation;
        public readonly PreparedScene? Prepared = prepared;
        public readonly bool AnimateAll = animateAll;
        public readonly List<TreemapTile> Targets = [];
        public bool Started;
        public bool Installed;
    }

    private sealed class PreparedScene(long styleVersion, double width, double height) : IDisposable
    {
        public readonly long StyleVersion = styleVersion;
        public readonly double Width = width;
        public readonly double Height = height;
        public readonly List<Tile> Tiles = [];
        public readonly Dictionary<ulong, Tile> TileById = [];
        public readonly Dictionary<ulong, TreemapTile> TargetById = [];
        public readonly Dictionary<long, List<Tile>> HitCells = [];
        public readonly Dictionary<ulong, TreemapTile> Aggregates = [];
        public readonly CanvasRenderTarget?[] DepthCaches = new CanvasRenderTarget?[MaxDepthLayers + 1];

        public bool HasAnyCache
        {
            get
            {
                for (var depth = 1; depth <= MaxDepthLayers; depth++)
                    if (DepthCaches[depth] is not null) return true;
                return false;
            }
        }

        public void Dispose()
        {
            for (var depth = 0; depth < DepthCaches.Length; depth++)
            {
                DepthCaches[depth]?.Dispose();
                DepthCaches[depth] = null;
            }
        }
    }

    private long _presentationGeneration;
    private ProgressiveScene? _progressive;
    private bool _progressiveScene;
    private Dictionary<ulong, Tile> _tileById = [];
    private Dictionary<ulong, TreemapTile> _targetById = [];
    private Dictionary<long, List<Tile>> _hitCells = [];
    private readonly Dictionary<ulong, DiskNode> _retainedAggregates = [];
    private readonly CanvasRenderTarget?[] _depthCaches = new CanvasRenderTarget?[MaxDepthLayers + 1];
    private readonly List<CanvasRenderTarget> _fadeOutLayers = [];
    private CanvasRenderTarget? _transitionImage;
    private Rect _transitionSource;
    private Rect _transitionDestination;
    private Rect _targetTransitionFrom;
    private bool _bitmapTransition;
    private int _zoomDirection;
    private bool _depthFadeTransition;
    private int _fadeInFromDepth;
    private Rect? _localTransitionBounds;
    private int _cacheDrawnCount;
    private long _cacheVersion;
    private long _drawingStyleVersion;
    private bool _cacheQueued;
    private TaskCompletionSource<bool>? _transitionCompletion;
    private long _transitionGeneration;
    private bool _animationsEnabled = true;

    public bool CanAnimateTransition => !_disposed && AnimationsEnabled
        && _canvas.ReadyToDraw && VisibleTileCount > 0 && ActualWidth > 0 && ActualHeight > 0;

    public void ClearScene()
    {
        if (_disposed) return;
        _presentationGeneration++;
        ReleaseTransitionWaiters(false);
        DiscardProgressive();
        StopAnimation();
        DisposeTransitionImage();
        _cacheVersion++;
        DisposeDrawingCaches();
        _snapshot = null;
        _root = 0;
        _tiles = [];
        _targets = [];
        _tileById = [];
        _targetById = [];
        _hitCells = [];
        _aggregates = [];
        _retainedAggregates.Clear();
        _selected = 0;
        _hovered = 0;
        ResetHoverMotionState();
        _cacheDrawnCount = 0;
        _progressiveScene = false;
        DismissHoverName();
        _canvas.Invalidate();
    }

    public bool CanApplyDepthDelta(ScanSnapshot snapshot, ulong root)
        => !_disposed && _canvas.ReadyToDraw && _progressive is null
            && ReferenceEquals(_snapshot, snapshot) && _root == root && _tiles.Count > 0;

    public bool AppendDepthTiles(IReadOnlyList<TreemapTile> additionalTiles, int fromDepth)
    {
        if (_disposed || _snapshot is null || !_canvas.ReadyToDraw) return false;
        StopAnimation();
        DisposeTransitionImage();
        if (additionalTiles.Count == 0)
        {
            _canvas.Invalidate();
            return true;
        }
        var startIndex = _tiles.Count;
        foreach (var target in additionalTiles)
        {
            if (_targetById.ContainsKey(target.NodeId)) continue;
            if (!_snapshot.TryGetNode(target.NodeId, out var node))
            {
                if (target.AggregateCount <= 0) continue;
                _aggregates[target.NodeId] = target;
                node = AggregateNode(target);
            }
            var tile = CreateTile(node, target, ToRect(target.Bounds), 1);
            _tiles.Add(tile);
            _targets.Add(target);
            _tileById[tile.Id] = tile;
            _targetById[tile.Id] = target;
            IndexTile(tile);
        }
        if (_tiles.Count == startIndex)
        {
            _canvas.Invalidate();
            return true;
        }
        try
        {
            DrawRangeIntoDepthCaches(_depthCaches, _tiles, startIndex, _tiles.Count);
            if (_cacheDrawnCount == startIndex) _cacheDrawnCount = _tiles.Count;
        }
        catch (Exception exception) when (_canvas.Device.IsDeviceLost(exception.HResult))
        {
            DisposeDrawingCaches();
            _cacheDrawnCount = 0;
            _canvas.Device.RaiseDeviceLost();
            return false;
        }
        if (AnimationsEnabled)
        {
            _fadeInFromDepth = Math.Clamp(fromDepth, 1, MaxDepthLayers);
            _depthFadeTransition = true;
            _baseDuration = 0.17;
            _duration = _baseDuration * AnimationDurationScale;
            _animationStarted = _clock.Elapsed.TotalSeconds;
            StartAnimation();
        }
        _hovered = 0;
        DismissHoverName();
        HoverChanged?.Invoke(0);
        ResetHoverMotionState();
        QueueCachePopulation();
        _canvas.Invalidate();
        return true;
    }

    public bool TrimToDepth(int maxDepth)
    {
        if (_disposed || _snapshot is null) return false;
        maxDepth = Math.Clamp(maxDepth, 1, MaxDepthLayers);
        StopAnimation();
        DisposeTransitionImage();
        var animate = AnimationsEnabled && _canvas.ReadyToDraw;
        for (var depth = maxDepth + 1; depth <= MaxDepthLayers; depth++)
        {
            var layer = _depthCaches[depth];
            if (layer is null) continue;
            _depthCaches[depth] = null;
            if (animate) _fadeOutLayers.Add(layer);
            else layer.Dispose();
        }
        var keptTiles = 0;
        for (var i = 0; i < _tiles.Count; i++)
        {
            if (_tiles[i].Depth <= maxDepth) _tiles[keptTiles++] = _tiles[i];
        }
        if (keptTiles < _tiles.Count) _tiles.RemoveRange(keptTiles, _tiles.Count - keptTiles);
        var keptTargets = 0;
        for (var i = 0; i < _targets.Count; i++)
        {
            if (_targets[i].Depth <= maxDepth) _targets[keptTargets++] = _targets[i];
        }
        if (keptTargets < _targets.Count) _targets.RemoveRange(keptTargets, _targets.Count - keptTargets);
        _aggregates.Clear();
        foreach (var target in _targets)
            if (target.AggregateCount > 0) _aggregates[target.NodeId] = target;
        RebuildTileIndexes();
        _cacheDrawnCount = Math.Min(_cacheDrawnCount, _tiles.Count);
        _hovered = 0;
        DismissHoverName();
        HoverChanged?.Invoke(0);
        ResetHoverMotionState();
        if (animate && _fadeOutLayers.Count > 0)
        {
            _fadeInFromDepth = 0;
            _depthFadeTransition = true;
            _baseDuration = 0.15;
            _duration = _baseDuration * AnimationDurationScale;
            _animationStarted = _clock.Elapsed.TotalSeconds;
            StartAnimation();
        }
        QueueCachePopulation();
        _canvas.Invalidate();
        return true;
    }

    public async Task<bool> WaitForTransitionAsync(long generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || generation != _presentationGeneration || _progressive?.Generation != generation) return false;
        if (!AnimationsEnabled)
        {
            StopAnimation(); DisposeTransitionImage(); _canvas.Invalidate();
            return true;
        }
        if (!_animating || _transitionGeneration != generation) return true;
        var completion = _transitionCompletion;
        if (completion is null) return true;
        var finished = await completion.Task.WaitAsync(token);
        return finished && !_disposed && generation == _presentationGeneration && _progressive?.Generation == generation;
    }

    private void ReleaseTransitionWaiters(bool completed) => _transitionCompletion?.TrySetResult(completed);

    public long BeginProgressive(ScanSnapshot snapshot, ulong root, bool navigation = false, bool staged = false, bool animateAll = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var generation = ++_presentationGeneration;
        ReleaseTransitionWaiters(false);
        if (_disposed) return generation;
        if (_localTransitionBounds is not null || _depthFadeTransition) { StopAnimation(); DisposeTransitionImage(); }
        DiscardProgressive();
        var selectedAggregate = TryGetAggregate(_selected, out var selectedNode);
        var hoveredAggregate = TryGetAggregate(_hovered, out var hoveredNode);
        _retainedAggregates.Clear();
        if (selectedAggregate) _retainedAggregates[_selected] = selectedNode;
        if (hoveredAggregate) _retainedAggregates[_hovered] = hoveredNode;
        animateAll &= !staged;
        _progressive = new(generation, snapshot, root, navigation,
            staged || animateAll ? new PreparedScene(_drawingStyleVersion, ActualWidth, ActualHeight) : null, animateAll);
        return generation;
    }

    public bool AppendProgressive(long generation, IReadOnlyList<TreemapTile> batch)
    {
        if (_disposed || _progressive is not { } scene || scene.Generation != generation) return false;
        if (scene.Installed) return false;
        if (scene.Prepared is { } prepared) return AppendPrepared(scene, prepared, batch);
        if (batch.Count == 0) return true;
        var first = !scene.Started;
        var oldTiles = _tileById;
        var oldProgress = Progress;
        var oldRoot = _root;
        var zoomingIn = first && scene.Navigation && oldTiles.ContainsKey(scene.Root);
        var oldRootTarget = first ? batch.FirstOrDefault(tile => tile.NodeId == oldRoot) : default;
        var zoomingOut = first && scene.Navigation && oldRootTarget.NodeId != 0;
        var viewport = new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));
        var anchor = zoomingIn ? VisibleTileBounds(oldTiles[scene.Root], oldProgress)
            : zoomingOut ? ToRect(oldRootTarget.Bounds) : viewport;
        var animate = first && AnimationsEnabled && oldTiles.Count > 0;
        if (first)
        {
            var previousImage = animate ? CaptureSceneImage() : null;
            if (scene.Navigation || _root != scene.Root || _snapshot is not null
                && !string.Equals(_snapshot.RootPath, scene.Snapshot.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                ClearHighlight();
                _retainedAggregates.Clear();
            }
            StopAnimation(); DisposeTransitionImage();
            _transitionImage = previousImage;
            _transitionSource = viewport;
            _transitionDestination = zoomingIn ? ScaleOut(viewport, anchor) : zoomingOut ? anchor : viewport;
            _snapshot = scene.Snapshot; _root = scene.Root; _tiles = [];
            _tileById = []; _targetById = []; _hitCells = []; _aggregates = [];
            _targets = scene.Targets;
            _progressiveScene = true;
            ResetDrawingCaches();
            scene.Started = true;
        }
        foreach (var target in batch)
        {
            if (_targetById.ContainsKey(target.NodeId)) continue;
            if (!scene.Snapshot.TryGetNode(target.NodeId, out var node))
            {
                if (target.AggregateCount <= 0) continue;
                _aggregates.Add(target.NodeId, target);
                TryGetAggregate(target.NodeId, out node);
            }
            var bounds = ToRect(target.Bounds);
            var from = bounds;
            var opacity = 1f;
            if (first && animate)
            {
                if (oldTiles.TryGetValue(target.NodeId, out var previous))
                {
                    from = VisibleTileBounds(previous, oldProgress);
                    opacity = Lerp(previous.OpacityFrom, previous.OpacityTo, oldProgress);
                }
                else
                {
                    from = zoomingIn ? ScaleInto(bounds, anchor) : zoomingOut ? ScaleOut(bounds, anchor) : Shrink(bounds);
                    opacity = zoomingOut && target.NodeId == oldRoot ? 1 : 0;
                }
            }
            var tile = CreateTile(node, target, from, opacity);
            _tiles.Add(tile); scene.Targets.Add(target);
            _tileById.Add(tile.Id, tile); _targetById.Add(tile.Id, target);
            IndexTile(tile);
        }
        if (first)
        {
            _baseDuration = scene.Navigation ? 0.25 : 0.19;
            _duration = _baseDuration * AnimationDurationScale;
            _animationStarted = _clock.Elapsed.TotalSeconds;
            if (animate) StartAnimation();
        }
        if (_hoverNameVisible && !RefreshHoverText(_hovered)) DismissHoverName();
        PopulateCacheSlice(CacheBatchSize);
        QueueCachePopulation();
        _canvas.Invalidate();
        return true;
    }

    public bool CompleteProgressive(long generation)
    {
        if (_disposed || _progressive is not { } scene || scene.Generation != generation) return false;
        if (scene.Prepared is { } prepared && !scene.Installed) return InstallPrepared(scene, prepared, false);
        if (scene.Installed) { StopAnimation(); DisposeTransitionImage(); }
        if (!scene.Started)
        {
            if (scene.Navigation || _root != scene.Root || _snapshot is not null
                && !string.Equals(_snapshot.RootPath, scene.Snapshot.RootPath, StringComparison.OrdinalIgnoreCase)) ClearHighlight();
            _snapshot = scene.Snapshot; _root = scene.Root; _tiles = [];
            _tileById = []; _targetById = []; _hitCells = []; _aggregates = [];
            _targets = scene.Targets; _progressiveScene = true;
            StopAnimation(); DisposeTransitionImage(); ResetDrawingCaches();
        }
        DiscardProgressive();
        _retainedAggregates.Clear();
        ReconcileCompletedHover();
        QueueCachePopulation(); _canvas.Invalidate();
        return true;
    }

    public void CancelProgressive(long generation)
    {
        if (_disposed || _progressive is not { } scene || scene.Generation != generation) return;
        ReleaseTransitionWaiters(false);
        if (scene.Installed)
        {
            StopAnimation(); DisposeTransitionImage(); _canvas.Invalidate();
        }
        DiscardProgressive();
        _retainedAggregates.Clear();
        ReconcileCompletedHover();
    }

    private bool IsPreparedCurrent(PreparedScene prepared)
        => prepared.StyleVersion == _drawingStyleVersion && prepared.Width == ActualWidth && prepared.Height == ActualHeight
            && _canvas.ReadyToDraw;

    private bool AppendPrepared(ProgressiveScene scene, PreparedScene prepared, IReadOnlyList<TreemapTile> batch)
    {
        if (!IsPreparedCurrent(prepared)) { DiscardProgressive(); return false; }
        var start = prepared.Tiles.Count;
        foreach (var target in batch)
        {
            if (prepared.TargetById.ContainsKey(target.NodeId)) continue;
            if (!scene.Snapshot.TryGetNode(target.NodeId, out var node))
            {
                if (target.AggregateCount <= 0) continue;
                prepared.Aggregates.Add(target.NodeId, target);
                node = AggregateNode(target);
            }
            var tile = CreateTile(node, target, ToRect(target.Bounds), 1);
            prepared.Tiles.Add(tile); scene.Targets.Add(target);
            prepared.TileById.Add(tile.Id, tile); prepared.TargetById.Add(tile.Id, target);
            IndexTile(tile, prepared.HitCells);
        }
        if (prepared.Tiles.Count == start) return true;
        try
        {
            DrawRangeIntoDepthCaches(prepared.DepthCaches, prepared.Tiles, start, prepared.Tiles.Count);
            return true;
        }
        catch (Exception exception)
        {
            DiscardProgressive();
            if (!_canvas.Device.IsDeviceLost(exception.HResult)) throw;
            _canvas.Device.RaiseDeviceLost();
            return false;
        }
    }

    public bool StartPreparedTransition(long generation, RectD? localBounds = null, bool localPreview = false)
    {
        if (_disposed || _progressive is not { } scene || scene.Generation != generation || !scene.AnimateAll
            || scene.Prepared is not { } prepared) return false;
        if (scene.Installed) return true;
        if (!IsPreparedCurrent(prepared)) { DiscardProgressive(); return false; }
        var viewport = new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));
        var oldRoot = _root;
        Rect zoomInAnchor = default;
        Rect zoomOutAnchor = default;
        var zoomingIn = scene.Navigation && TryFindVisibleAnchor(scene.Snapshot, scene.Root, _tileById, Progress, out zoomInAnchor);
        var zoomingOut = scene.Navigation && !zoomingIn && TryFindPreparedAnchor(scene.Snapshot, oldRoot, prepared.TargetById, out zoomOutAnchor);
        var anchor = zoomingIn ? zoomInAnchor : zoomingOut ? zoomOutAnchor : viewport;
        Rect? localClip = null;
        if (localPreview && localBounds is { } local && local.Width > 0 && local.Height > 0
            && double.IsFinite(local.X) && double.IsFinite(local.Y)
            && double.IsFinite(local.X + local.Width) && double.IsFinite(local.Y + local.Height))
        {
            var left = Math.Max(0, local.X - 2); var top = Math.Max(0, local.Y - 2);
            var right = Math.Min(viewport.Right, local.X + local.Width + 2);
            var bottom = Math.Min(viewport.Bottom, local.Y + local.Height + 2);
            if (right > left && bottom > top) localClip = new Rect(left, top, right - left, bottom - top);
        }
        var animate = CanAnimateTransition && (!localPreview || localClip is not null && prepared.HasAnyCache);
        var previousImage = animate ? CaptureSceneImage() : null;
        if (!IsPreparedCurrent(prepared)) { previousImage?.Dispose(); DiscardProgressive(); return false; }
        if (!InstallPrepared(scene, prepared, true)) { previousImage?.Dispose(); return false; }
        if (animate && previousImage is not null)
        {
            _transitionImage = previousImage;
            _transitionSource = viewport;
            _transitionDestination = localPreview ? viewport : zoomingIn ? ScaleOut(viewport, anchor) : zoomingOut ? anchor : viewport;
            _targetTransitionFrom = localPreview || !scene.Navigation ? viewport : zoomingIn ? anchor : zoomingOut ? ScaleOut(viewport, anchor) : viewport;
            _zoomDirection = localPreview ? 0 : zoomingIn ? 1 : zoomingOut ? -1 : 0;
            _localTransitionBounds = localClip;
            _bitmapTransition = true;
            _baseDuration = _zoomDirection != 0 ? 0.34 : 0.19;
            _duration = _baseDuration * AnimationDurationScale;
            _animationStarted = _clock.Elapsed.TotalSeconds;
            StartAnimation();
        }
        else previousImage?.Dispose();
        _canvas.Invalidate();
        return true;
    }

    private bool TryFindVisibleAnchor(ScanSnapshot snapshot, ulong nodeId, Dictionary<ulong, Tile> tiles, double progress, out Rect anchor)
    {
        var cursor = nodeId;
        for (var remaining = 16; remaining > 0 && cursor != 0 && cursor != _root; remaining--)
        {
            if (tiles.TryGetValue(cursor, out var tile))
            {
                var rect = VisibleTileBounds(tile, progress);
                if (rect.Width >= 2 && rect.Height >= 2)
                {
                    anchor = rect;
                    return true;
                }
            }
            if (!snapshot.TryGetNode(cursor, out var node) || node.ParentId == cursor) break;
            cursor = node.ParentId;
        }
        anchor = default;
        return false;
    }

    private static bool TryFindPreparedAnchor(ScanSnapshot snapshot, ulong nodeId, Dictionary<ulong, TreemapTile> targets, out Rect anchor)
    {
        var cursor = nodeId;
        for (var remaining = 16; remaining > 0 && cursor != 0; remaining--)
        {
            if (targets.TryGetValue(cursor, out var tile))
            {
                var rect = ToRect(tile.Bounds);
                if (rect.Width >= 2 && rect.Height >= 2)
                {
                    anchor = rect;
                    return true;
                }
            }
            if (!snapshot.TryGetNode(cursor, out var node) || node.ParentId == cursor) break;
            cursor = node.ParentId;
        }
        anchor = default;
        return false;
    }

    private bool InstallPrepared(ProgressiveScene scene, PreparedScene prepared, bool keepProgressive)
    {
        if (!IsPreparedCurrent(prepared)) { DiscardProgressive(); return false; }
        if (scene.Navigation || _root != scene.Root || _snapshot is not null
            && !string.Equals(_snapshot.RootPath, scene.Snapshot.RootPath, StringComparison.OrdinalIgnoreCase)) ClearHighlight();
        StopAnimation(); DisposeTransitionImage();
        _cacheVersion++; DisposeDrawingCaches();
        _snapshot = scene.Snapshot; _root = scene.Root;
        _tiles = prepared.Tiles; _targets = scene.Targets;
        _tileById = prepared.TileById; _targetById = prepared.TargetById;
        _hitCells = prepared.HitCells; _aggregates = prepared.Aggregates;
        for (var depth = 0; depth <= MaxDepthLayers; depth++)
        {
            _depthCaches[depth] = prepared.DepthCaches[depth];
            prepared.DepthCaches[depth] = null;
        }
        _cacheDrawnCount = _tiles.Count;
        _progressiveScene = true;
        scene.Started = scene.Installed = true;
        _progressive = keepProgressive ? scene : null;
        _retainedAggregates.Clear();
        ReconcileCompletedHover();
        _canvas.Invalidate();
        return true;
    }

    private void DiscardProgressive()
    {
        _progressive?.Prepared?.Dispose();
        _progressive = null;
    }

    private void DiscardPrepared()
    {
        if (_progressive?.Prepared is null) return;
        if (_progressive.Installed) { StopAnimation(); DisposeTransitionImage(); return; }
        DiscardProgressive();
    }

    private void ReconcileCompletedHover()
    {
        if (_hovered == 0) { ResetHoverMotionState(); return; }
        if (!_targetById.ContainsKey(_hovered)) { _hovered = 0; ResetHoverMotionState(); DismissHoverName(); HoverChanged?.Invoke(0); }
        else if (_hoverNameVisible && !RefreshHoverText(_hovered)) DismissHoverName();
    }

    private Tile CreateTile(DiskNode node, TreemapTile target, Rect from, float opacity)
    {
        var name = target.AggregateCount > 0 ? target.Label ?? node.Name : node.IsDirectory && !node.IsSynthetic ? node.Name + " /" : node.Name;
        var logical = Theme.Size(node.LogicalBytes);
        var allocated = node.AllocatedBytes == node.LogicalBytes ? logical : Theme.Size(node.AllocatedBytes);
        var logicalHeader = node.IsDirectory ? name + " " + logical : name;
        var allocatedHeader = node.AllocatedBytes == node.LogicalBytes ? logicalHeader : node.IsDirectory ? name + " " + allocated : name;
        return new(target.NodeId, ToRect(target.Bounds), from, opacity, 1, target.Depth, node, _colorScheme.GetColor(node, target.Depth),
            name, MinimumNameText(node.Name, name), logical, allocated, logicalHeader, allocatedHeader);
    }

    private static long HitCell(double x, double y) => ((long)(int)Math.Floor(y / HitCellSize) << 32) | (uint)(int)Math.Floor(x / HitCellSize);

    private void IndexTile(Tile tile) => IndexTile(tile, _hitCells);

    private void IndexTile(Tile tile, Dictionary<long, List<Tile>> hitCells)
    {
        if (tile.OpacityTo == 0) return;
        var left = Math.Max(0, Math.Min(tile.Target.Left, tile.From.Left));
        var top = Math.Max(0, Math.Min(tile.Target.Top, tile.From.Top));
        var right = Math.Min(ActualWidth, Math.Max(tile.Target.Right, tile.From.Right));
        var bottom = Math.Min(ActualHeight, Math.Max(tile.Target.Bottom, tile.From.Bottom));
        if (right <= left || bottom <= top) return;
        var firstX = (int)Math.Floor(left / HitCellSize); var lastX = (int)Math.Floor(right / HitCellSize);
        var firstY = (int)Math.Floor(top / HitCellSize); var lastY = (int)Math.Floor(bottom / HitCellSize);
        for (var y = firstY; y <= lastY; y++)
            for (var x = firstX; x <= lastX; x++)
            {
                var key = ((long)y << 32) | (uint)x;
                if (!hitCells.TryGetValue(key, out var cell)) hitCells.Add(key, cell = []);
                cell.Add(tile);
            }
    }

    private void RebuildTileIndexes()
    {
        _tileById = []; _targetById = []; _hitCells = [];
        foreach (var target in _targets) _targetById[target.NodeId] = target;
        foreach (var tile in _tiles)
        {
            if (tile.OpacityTo == 0) continue;
            _tileById[tile.Id] = tile; IndexTile(tile);
        }
    }

    private void DrawDepthLayers(CanvasDrawingSession drawing, Rect destination, float opacity = 1f,
        int fadeFromDepth = 0, float fadeOpacity = 1f, Rect? fadeDestination = null)
    {
        for (var depth = 1; depth <= MaxDepthLayers; depth++)
        {
            var layer = _depthCaches[depth];
            if (layer is null) continue;
            var isFading = fadeFromDepth > 0 && depth >= fadeFromDepth;
            var layerOpacity = isFading ? opacity * fadeOpacity : opacity;
            if (layerOpacity <= 0.005f) continue;
            var targetRect = isFading && fadeDestination is { } custom ? custom : destination;
            if (layerOpacity >= 0.999f) drawing.DrawImage(layer, targetRect);
            else drawing.DrawImage(layer, targetRect, new Rect(0, 0, layer.Size.Width, layer.Size.Height), layerOpacity);
        }
    }

    private void DrawSceneContent(CanvasDrawingSession drawing, double progress)
    {
        if (!HasAnyDepthCache && _tiles.Count > 0) PopulateCacheSlice(CacheBatchSize);
        var dest = new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));
        if (_animating && progress < 1)
        {
            if (_depthFadeTransition)
            {
                var inDest = _fadeInFromDepth > 0 ? ScaleCentered(dest, 0.972 + 0.028 * progress) : dest;
                DrawDepthLayers(drawing, dest, 1f, _fadeInFromDepth, (float)progress, inDest);
                var fadeOutOpacity = (float)(1 - progress);
                if (fadeOutOpacity > 0.005f && _fadeOutLayers.Count > 0)
                {
                    var outDest = ScaleCentered(dest, 1.0 - 0.026 * progress);
                    foreach (var layer in _fadeOutLayers)
                        drawing.DrawImage(layer, outDest, new Rect(0, 0, layer.Size.Width, layer.Size.Height), fadeOutOpacity);
                }
            }
            else if (_bitmapTransition)
            {
                if (_localTransitionBounds is { } local)
                {
                    DrawDepthLayers(drawing, dest);
                    using var layer = drawing.CreateLayer(1, local);
                    if (_transitionImage is not null) drawing.DrawImage(_transitionImage);
                    DrawDepthLayers(drawing, dest, (float)progress);
                }
                else if (_zoomDirection == 1)
                {
                    var oldDest = Interpolate(_transitionSource, _transitionDestination, progress);
                    var newDest = Interpolate(_targetTransitionFrom, _transitionSource, progress);
                    if (_transitionImage is not null)
                        drawing.DrawImage(_transitionImage, oldDest, _transitionSource, (float)Math.Pow(1 - progress, 1.35));
                    DrawDepthLayers(drawing, newDest, (float)Math.Min(1, progress * 1.55));
                    var frameAlpha = (byte)(210 * Math.Sin(progress * Math.PI));
                    if (frameAlpha > 4 && newDest.Width >= 2 && newDest.Height >= 2)
                        drawing.DrawRectangle(newDest, Windows.UI.Color.FromArgb(frameAlpha, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B), 2f);
                }
                else if (_zoomDirection == -1)
                {
                    var oldDest = Interpolate(_transitionSource, _transitionDestination, progress);
                    var newDest = Interpolate(_targetTransitionFrom, _transitionSource, progress);
                    DrawDepthLayers(drawing, newDest, (float)Math.Min(1, progress * 1.45));
                    if (_transitionImage is not null)
                        drawing.DrawImage(_transitionImage, oldDest, _transitionSource, (float)Math.Pow(1 - progress, 1.15));
                    var frameAlpha = (byte)(210 * Math.Sin(progress * Math.PI));
                    if (frameAlpha > 4 && oldDest.Width >= 2 && oldDest.Height >= 2)
                        drawing.DrawRectangle(oldDest, Windows.UI.Color.FromArgb(frameAlpha, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B), 2f);
                }
                else
                {
                    if (_transitionImage is not null)
                        drawing.DrawImage(_transitionImage, Interpolate(_transitionSource, _transitionDestination, progress), _transitionSource, (float)(1 - progress));
                    DrawDepthLayers(drawing, Interpolate(_targetTransitionFrom, _transitionSource, progress), (float)progress);
                }
            }
            else if (_progressiveScene)
            {
                if (_transitionImage is not null)
                    drawing.DrawImage(_transitionImage, Interpolate(_transitionSource, _transitionDestination, progress), _transitionSource, (float)(1 - progress));
                DrawTiles(drawing, 0, _tiles.Count, progress);
            }
            else DrawTiles(drawing, 0, _tiles.Count, progress);
        }
        else
        {
            DrawDepthLayers(drawing, dest);
        }
        QueueCachePopulation();
    }

    private bool HasAnyDepthCache
    {
        get
        {
            for (var depth = 1; depth <= MaxDepthLayers; depth++)
                if (_depthCaches[depth] is not null) return true;
            return false;
        }
    }

    private CanvasRenderTarget? CaptureSceneImage()
    {
        if (!_canvas.ReadyToDraw || _tiles.Count == 0) return null;
        CanvasRenderTarget? image = null;
        try
        {
            image = CreateDrawingCache();
            using var drawing = image.CreateDrawingSession();
            drawing.Clear(Theme.Ground); DrawSceneContent(drawing, Progress);
            return image;
        }
        catch (Exception exception)
        {
            image?.Dispose();
            if (!_canvas.Device.IsDeviceLost(exception.HResult)) throw;
            _canvas.Device.RaiseDeviceLost(); return null;
        }
    }

    private CanvasRenderTarget CreateDrawingCache()
        => new(_canvas, (float)Math.Max(1, ActualWidth), (float)Math.Max(1, ActualHeight), (float)(96 * (XamlRoot?.RasterizationScale ?? 1)));

    private void InvalidateCachedDrawing()
    {
        if (_disposed) return;
        _drawingStyleVersion++;
        DiscardPrepared();
        ResetDrawingCaches();
        PopulateCacheSlice(CacheBatchSize);
        QueueCachePopulation();
        _canvas.Invalidate();
    }

    private void ResetDrawingCaches()
    {
        _cacheVersion++;
        DisposeDrawingCaches();
        _cacheDrawnCount = 0;
        QueueCachePopulation();
    }

    private void DisposeDrawingCaches()
    {
        for (var depth = 0; depth < _depthCaches.Length; depth++)
        {
            _depthCaches[depth]?.Dispose();
            _depthCaches[depth] = null;
        }
        DisposeFadeOutLayers();
    }

    private void DisposeFadeOutLayers()
    {
        foreach (var layer in _fadeOutLayers) layer.Dispose();
        _fadeOutLayers.Clear();
    }

    private void DisposeTransitionImage()
    {
        _transitionImage?.Dispose(); _transitionImage = null;
        _bitmapTransition = false;
        _zoomDirection = 0;
        _depthFadeTransition = false;
        _fadeInFromDepth = 0;
        _localTransitionBounds = null;
        DisposeFadeOutLayers();
    }

    private Rect VisibleTileBounds(Tile tile, double progress)
        => TransformBitmapBounds(Interpolate(tile.From, tile.Target, progress), progress);

    private Rect TransformBitmapBounds(Rect bounds, double progress)
    {
        if (!_bitmapTransition || !_animating || _localTransitionBounds is not null) return bounds;
        var destination = Interpolate(_targetTransitionFrom, _transitionSource, progress);
        return new(destination.X + bounds.X * destination.Width / _transitionSource.Width,
            destination.Y + bounds.Y * destination.Height / _transitionSource.Height,
            bounds.Width * destination.Width / _transitionSource.Width, bounds.Height * destination.Height / _transitionSource.Height);
    }

    private bool TryInverseBitmapPoint(ref Point point, double progress)
    {
        if (!_bitmapTransition || !_animating || _localTransitionBounds is not null) return true;
        var destination = Interpolate(_targetTransitionFrom, _transitionSource, progress);
        point = new((point.X - destination.X) * _transitionSource.Width / destination.Width,
            (point.Y - destination.Y) * _transitionSource.Height / destination.Height);
        return point.X >= 0 && point.Y >= 0 && point.X < _transitionSource.Width && point.Y < _transitionSource.Height;
    }

    private bool CachePending => _cacheDrawnCount < _tiles.Count;

    private void DrawRangeIntoDepthCaches(CanvasRenderTarget?[] caches, IReadOnlyList<Tile> tiles, int start, int end)
    {
        var cursor = start;
        var limit = Math.Min(end, tiles.Count);
        while (cursor < limit)
        {
            var depth = Math.Clamp(tiles[cursor].Depth, 1, MaxDepthLayers);
            var runEnd = cursor + 1;
            while (runEnd < limit && Math.Clamp(tiles[runEnd].Depth, 1, MaxDepthLayers) == depth) runEnd++;
            var target = caches[depth];
            if (target is null)
            {
                target = CreateDrawingCache();
                using var clear = target.CreateDrawingSession();
                clear.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0));
                caches[depth] = target;
            }
            using (var drawing = target.CreateDrawingSession())
                DrawTiles(drawing, tiles, cursor, runEnd, 1);
            cursor = runEnd;
        }
    }

    private void PopulateCacheSlice(int budget)
    {
        if (_disposed || !_canvas.ReadyToDraw || _tiles.Count == 0 || _cacheDrawnCount >= _tiles.Count) return;
        try
        {
            var end = Math.Min(_tiles.Count, _cacheDrawnCount + budget);
            DrawRangeIntoDepthCaches(_depthCaches, _tiles, _cacheDrawnCount, end);
            _cacheDrawnCount = end;
        }
        catch (Exception exception) when (_canvas.Device.IsDeviceLost(exception.HResult))
        {
            DisposeDrawingCaches(); _cacheDrawnCount = 0;
            _canvas.Device.RaiseDeviceLost();
        }
    }

    private void QueueCachePopulation()
    {
        if (_disposed || _cacheQueued || !CachePending || !_canvas.ReadyToDraw) return;
        _cacheQueued = true;
        var version = _cacheVersion;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _cacheQueued = false;
            if (_disposed) return;
            if (version == _cacheVersion) PopulateCacheSlice(CacheBatchSize);
            _canvas.Invalidate(); QueueCachePopulation();
        })) _cacheQueued = false;
    }

    private async Task YieldDrawingAsync()
    {
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => yielded.TrySetResult()))
            throw new OperationCanceledException();
        await yielded.Task;
    }
}
