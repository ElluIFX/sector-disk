using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sector.Core;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Sector.App.Controls;

internal sealed partial class TreemapView : Grid, IDisposable
{
    private static readonly Color[] DepthBorderColors =
    [
        Color.FromArgb(220, 90, 98, 104),
        Color.FromArgb(220, 58, 62, 66),
        Color.FromArgb(220, 42, 44, 46),
        Color.FromArgb(220, 34, 35, 36),
        Color.FromArgb(220, 29, 29, 30),
        Color.FromArgb(220, 27, 27, 27),
        Color.FromArgb(220, 25, 25, 25),
        Color.FromArgb(220, 24, 24, 24)
    ];
    private static readonly byte[][] DepthTextBrightness =
    [
        [237, 229, 222, 216, 211, 207, 204, 202, 200, 198, 197, 196, 195, 194, 193, 192],
        [237, 222, 209, 198, 190, 184, 180, 177, 174, 172, 170, 169, 168, 167, 166, 165],
        [237, 214, 195, 180, 169, 161, 155, 151, 148, 146, 144, 143, 142, 141, 140, 139]
    ];
    private enum CaptionKind { FileName, FolderName, Size }
    private sealed class DepthTextStyle : IDisposable
    {
        public int Index { get; }
        public CanvasTextFormat NameFormat { get; }
        public CanvasTextFormat FolderFormat { get; }
        public CanvasTextFormat SizeFormat { get; }
        public double NameHeight { get; private set; }
        public double FolderHeight { get; private set; }
        public double SizeHeight { get; private set; }

        public DepthTextStyle(int index)
        {
            Index = index;
            var scale = (float)Math.Pow(0.8, index);
            NameFormat = CreateFormat(9 + 3 * scale, false, true);
            FolderFormat = CreateFormat(9 + 3 * scale, true, true);
            SizeFormat = CreateFormat(8 + 2 * scale, false, false);
        }

        private static CanvasTextFormat CreateFormat(float size, bool bold, bool trim) => new()
        {
            FontFamily = "Segoe UI", FontSize = size,
            FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = trim ? CanvasTextTrimmingGranularity.Character : CanvasTextTrimmingGranularity.None,
            TrimmingSign = trim ? CanvasTrimmingSign.Ellipsis : CanvasTrimmingSign.None,
            Options = CanvasDrawTextOptions.Clip
        };

        public CanvasTextFormat Format(CaptionKind kind) => kind switch
        {
            CaptionKind.FolderName => FolderFormat,
            CaptionKind.Size => SizeFormat,
            _ => NameFormat
        };

        public void EnsureMetrics(CanvasControl canvas)
        {
            if (NameHeight > 0) return;
            using var name = new CanvasTextLayout(canvas, "Ag国", NameFormat, 200, 100);
            using var folder = new CanvasTextLayout(canvas, "Ag国", FolderFormat, 200, 100);
            using var size = new CanvasTextLayout(canvas, "Ag0", SizeFormat, 200, 100);
            NameHeight = Math.Ceiling(name.LayoutBounds.Height);
            FolderHeight = Math.Ceiling(folder.LayoutBounds.Height);
            SizeHeight = Math.Ceiling(size.LayoutBounds.Height);
        }

        public void ResetMetrics() => NameHeight = FolderHeight = SizeHeight = 0;
        public void Dispose() { NameFormat.Dispose(); FolderFormat.Dispose(); SizeFormat.Dispose(); }
    }
    private sealed record Tile(ulong Id, Rect Target, Rect From, float OpacityFrom, float OpacityTo, int Depth, DiskNode Node, Color FillColor,
        string NameText, string MinimumNameText, string LogicalSizeText, string AllocatedSizeText, string LogicalHeaderText, string AllocatedHeaderText);
    private readonly CanvasControl _canvas;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DepthTextStyle[] _textStyles = Enumerable.Range(0, 16).Select(index => new DepthTextStyle(index)).ToArray();
    private readonly Dictionary<(int Style, CaptionKind Kind, string Text), double> _textWidths = [];
    private readonly CanvasTextRenderingParameters _textRendering = new(CanvasTextRenderingMode.NaturalSymmetric, CanvasTextGridFit.Enable);
    private readonly DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _transitionTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private CanvasTextFormat? _hoverFormat;
    private CanvasTextFormat? _hoverSuffixFormat;
    private CanvasTextLayout? _hoverLayout;
    private CanvasTextLayout? _hoverSuffixLayout;
    private CanvasGeometry? _hoverShape;
    private string? _hoverName;
    private string? _cachedHoverName;
    private string? _hoverSuffix;
    private string? _cachedHoverSuffix;
    private long _hoverBytes = -1;
    private double _hoverSuffixOffset;
    private Point _hoverPoint;
    private Rect? _hoverNameBounds;
    private ulong _hoverCandidate;
    private int _hoverNameScale = 100;
    private int _cachedHoverScale;
    private double _cachedHoverWidth = -1;
    private double _cachedHoverHeight = -1;
    private double _hoverCardWidth;
    private double _hoverCardHeight;
    private bool _showHoverNames = true;
    private bool _boldFolderTitles = true;
    private int _depthDimming = 2;
    private int _animationSpeed = 1;
    private bool _hoverNameVisible;
    private bool _hoverInvalidatePending;
    private bool _useAllocatedBytes = true;
    private List<Tile> _tiles = [];
    private double _animationStarted;
    private double _duration = 0.3;
    private double _baseDuration = 0.3;
    private bool _animating;
    private bool _disposed;
    private ulong _hovered;
    private ulong _selected;
    private double _lastWheelAt = -1;
    private bool _pinchHandled;
    private ScanSnapshot? _snapshot;
    private ulong _root;
    private List<TreemapTile> _targets = [];
    private Dictionary<ulong, TreemapTile> _aggregates = [];
    private TreemapColorScheme _colorScheme = TreemapColorSchemes.Resolve("mineral");

    public event Action<ulong>? SelectionChanged;
    public event Action<ulong>? NavigateRequested;
    public event Action<ulong>? FileOpenRequested;
    public event Action? ParentRequested;
    public event Action<int>? DetailRequested;
    public event Action<ulong, Point>? TileContextRequested;
    public event Action<ulong>? HoverChanged;
    public int VisibleTileCount => _targets.Count;
    public IReadOnlyList<TreemapTile> Targets => _targets;
    public bool IsAnimating => _animating;
    public ulong SelectedId { get => _selected; set { _selected = value; _canvas.Invalidate(); } }
    public double LastDrawMilliseconds { get; private set; }
    public double MaximumDrawMilliseconds { get; private set; }
    public bool UseAllocatedBytes
    {
        get => _useAllocatedBytes;
        set
        {
            if (_useAllocatedBytes == value) return;
            _useAllocatedBytes = value;
            InvalidateCachedDrawing();
            if (_hoverNameVisible && RefreshHoverText(_hovered)) RequestHoverRedraw();
        }
    }
    public bool AnimationsEnabled
    {
        get => _animationsEnabled;
        set
        {
            if (_animationsEnabled == value) return;
            _animationsEnabled = value;
            if (value) return;
            StopAnimation(); DisposeTransitionImage();
            if (!_disposed) _canvas.Invalidate();
        }
    }
    public int AnimationSpeed
    {
        get => _animationSpeed;
        set
        {
            var speed = Math.Clamp(value, 0, 2);
            if (_animationSpeed == speed) return;
            var now = _clock.Elapsed.TotalSeconds;
            var progress = Math.Clamp((now - _animationStarted) / _duration, 0, 1);
            _animationSpeed = speed;
            _duration = _baseDuration * AnimationDurationScale;
            if (_animating) _animationStarted = now - progress * _duration;
        }
    }
    private double AnimationDurationScale => _animationSpeed switch { 0 => 1.7, 2 => 0.6, _ => 1 };
    public bool BoldFolderTitles
    {
        get => _boldFolderTitles;
        set
        {
            if (_boldFolderTitles == value) return;
            _boldFolderTitles = value;
            InvalidateCachedDrawing();
            if (!_disposed) _canvas.Invalidate();
        }
    }
    public int DepthDimming
    {
        get => _depthDimming;
        set
        {
            var level = Math.Clamp(value, 0, 2);
            if (_depthDimming == level) return;
            _depthDimming = level;
            InvalidateCachedDrawing();
            if (!_disposed) _canvas.Invalidate();
        }
    }
    public bool ShowHoverNames
    {
        get => _showHoverNames;
        set
        {
            if (_showHoverNames == value) return;
            _showHoverNames = value;
            if (!value) DismissHoverName();
        }
    }
    public int HoverNameScale
    {
        get => _hoverNameScale;
        set
        {
            var scale = Math.Clamp(value, 75, 175);
            if (_hoverNameScale == scale) return;
            _hoverNameScale = scale;
            _hoverNameBounds = null;
            if (_hoverNameVisible) RequestHoverRedraw();
        }
    }
    public Rect? HoverNameBounds => _hoverNameBounds;
    public bool HoverNameVisible => !_disposed && _showHoverNames && _hoverNameVisible && _hoverNameBounds is not null;
    public string ColorScheme
    {
        get => _colorScheme.Id;
        set
        {
            var resolved = TreemapColorSchemes.Resolve(value);
            if (ReferenceEquals(_colorScheme, resolved)) return;
            _colorScheme = resolved;
            for (var i = 0; i < _tiles.Count; i++)
            {
                var tile = _tiles[i];
                _tiles[i] = tile with { FillColor = resolved.GetColor(tile.Node, tile.Depth) };
            }
            InvalidateCachedDrawing();
            if (!_disposed) _canvas.Invalidate();
        }
    }

    public TreemapView()
    {
        Background = Theme.Brush(Theme.Ground);
        IsTabStop = true;
        Theme.Name(this, "磁盘空间图，双击进入文件夹，滚轮缩放，Control 加滚轮调整显示层级");
        _canvas = new CanvasControl { ClearColor = Theme.Ground };
        _canvas.Draw += OnDraw;
        _canvas.CreateResources += (_, _) =>
        {
            _drawingStyleVersion++;
            DiscardPrepared();
            StopAnimation();
            DisposeTransitionImage();
            ResetHoverResources();
            _scanCardShape?.Dispose(); _scanCardShape = null;
            foreach (var style in _textStyles) style.ResetMetrics();
            _textWidths.Clear();
            ResetDrawingCaches();
        };
        _hoverTimer.Tick += OnHoverDelay;
        _transitionTimer.Tick += OnTransitionTick;
        Children.Add(_canvas);
        PointerMoved += (_, e) =>
        {
            if (_scanningVisual) return;
            var point = e.GetCurrentPoint(this);
            if (point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse || point.IsInContact)
            {
                DismissHoverName();
                return;
            }
            UpdateMouseHover(point.Position);
        };
        PointerExited += (_, _) =>
        {
            DismissHoverName(); _hovered = 0; NotifyHoverTargetChanged(0); HoverChanged?.Invoke(0); _canvas.Invalidate();
        };
        SizeChanged += (_, _) =>
        {
            _drawingStyleVersion++;
            DiscardPrepared();
            if (_hoverNameVisible) RequestHoverRedraw();
            if (!_disposed) _canvas.Invalidate();
        };
        Tapped += (_, e) =>
        {
            SelectAt(e.GetPosition(this));
            Focus(FocusState.Pointer);
        };
        DoubleTapped += (_, e) =>
        {
            DismissHoverName();
            var id = Hit(e.GetPosition(this));
            if (_aggregates.TryGetValue(id, out var aggregate))
            {
                if (aggregate.ParentId != _root) NavigateRequested?.Invoke(aggregate.ParentId);
                else DetailRequested?.Invoke(1);
            }
            else if (IsDirectory(id)) NavigateRequested?.Invoke(id);
            else if (_snapshot?.TryGetNode(id, out var node) == true && !node.IsSynthetic) FileOpenRequested?.Invoke(id);
            e.Handled = true;
        };
        RightTapped += (_, e) =>
        {
            DismissHoverName();
            var point = e.GetPosition(this); var id = Hit(point);
            if (id != 0) { SelectedId = id; SelectionChanged?.Invoke(id); TileContextRequested?.Invoke(id, point); }
            e.Handled = true;
        };
        PointerWheelChanged += OnWheel;
        PointerPressed += (_, _) => DismissHoverName();
        ManipulationMode = ManipulationModes.Scale;
        ManipulationStarted += (_, _) => { DismissHoverName(); _pinchHandled = false; };
        ManipulationDelta += (_, e) =>
        {
            if (_pinchHandled) return;
            if (e.Cumulative.Scale > 1.25)
            {
                var id = Hit(e.Position); if (IsDirectory(id)) { _pinchHandled = true; NavigateRequested?.Invoke(id); }
            }
            else if (e.Cumulative.Scale < 0.8) { _pinchHandled = true; ParentRequested?.Invoke(); }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter && IsDirectory(_selected)) { DismissHoverName(); NavigateRequested?.Invoke(_selected); e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Back) { DismissHoverName(); ParentRequested?.Invoke(); e.Handled = true; }
        };
        Unloaded += (_, _) => { DismissHoverName(); StopAnimation(); SetScanningVisual(false); };
    }

    public void Present(ScanSnapshot snapshot, ulong root, IReadOnlyList<TreemapTile> targets, bool navigation)
    {
        if (_disposed) return;
        _presentationGeneration++;
        ReleaseTransitionWaiters(false);
        DiscardProgressive();
        _progressiveScene = false;
        _retainedAggregates.Clear();
        if (navigation || _root != root || _snapshot is not null && !string.Equals(_snapshot.RootPath, snapshot.RootPath, StringComparison.OrdinalIgnoreCase))
            ClearHighlight();
        var progress = Progress;
        var current = _tiles.ToDictionary(tile => tile.Id, tile => (Bounds: VisibleTileBounds(tile, progress), Opacity: Lerp(tile.OpacityFrom, tile.OpacityTo, progress), Tile: tile));
        DisposeTransitionImage();
        var zoomingIn = navigation && current.TryGetValue(root, out var zoom);
        var oldRootTarget = targets.FirstOrDefault(tile => tile.NodeId == _root);
        var zoomingOut = navigation && oldRootTarget.NodeId != 0;
        var zoomAnchor = zoomingIn ? current[root].Bounds : zoomingOut ? ToRect(oldRootTarget.Bounds) : new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));
        var newTiles = new List<Tile>(Math.Min(8000, targets.Count + current.Count));
        var targetIds = new HashSet<ulong>();
        _aggregates = [];
        foreach (var target in targets)
        {
            if (!snapshot.TryGetNode(target.NodeId, out var node))
            {
                if (target.AggregateCount <= 0) continue;
                _aggregates.Add(target.NodeId, target);
                TryGetAggregate(target.NodeId, out node);
            }
            var bounds = ToRect(target.Bounds); targetIds.Add(target.NodeId);
            var previous = current.TryGetValue(target.NodeId, out var old);
            var from = previous ? old.Bounds : zoomingIn ? ScaleInto(bounds, zoomAnchor) : zoomingOut ? ScaleOut(bounds, zoomAnchor) : Shrink(bounds);
            newTiles.Add(CreateTile(node, target, from, previous ? old.Opacity : zoomingOut && target.NodeId == _root ? 1 : 0));
        }
        var departing = new List<Tile>();
        foreach (var old in current.Values)
        {
            if (targetIds.Contains(old.Tile.Id) || old.Opacity < 0.015f) continue;
            var destination = zoomingIn ? ScaleOut(old.Bounds, zoomAnchor) : zoomingOut ? ScaleInto(old.Bounds, zoomAnchor) : old.Bounds;
            departing.Add(old.Tile with { From = old.Bounds, Target = destination, OpacityFrom = old.Opacity, OpacityTo = 0 });
        }
        departing.AddRange(newTiles);
        _snapshot = snapshot; _root = root; _targets = [..targets]; _tiles = departing;
        RebuildTileIndexes();
        ResetDrawingCaches();
        if (_hovered != 0 && !targetIds.Contains(_hovered)) { DismissHoverName(); _hovered = 0; HoverChanged?.Invoke(0); }
        else if (_hoverNameVisible && !RefreshHoverText(_hovered)) DismissHoverName();
        _baseDuration = navigation ? 0.32 : 0.22;
        _duration = _baseDuration * AnimationDurationScale;
        _animationStarted = _clock.Elapsed.TotalSeconds;
        if (AnimationsEnabled && current.Count > 0) StartAnimation();
        else { StopAnimation(); _tiles.RemoveAll(tile => tile.OpacityTo == 0); }
        _canvas.Invalidate();
    }

    private Rect ScaleInto(Rect bounds, Rect anchor)
    {
        var width = Math.Max(1, ActualWidth); var height = Math.Max(1, ActualHeight);
        return new(anchor.X + bounds.X / width * anchor.Width, anchor.Y + bounds.Y / height * anchor.Height,
            Math.Max(0.01, bounds.Width / width * anchor.Width), Math.Max(0.01, bounds.Height / height * anchor.Height));
    }

    private Rect ScaleOut(Rect bounds, Rect anchor)
    {
        var sx = Math.Max(1, ActualWidth) / Math.Max(1, anchor.Width);
        var sy = Math.Max(1, ActualHeight) / Math.Max(1, anchor.Height);
        return new((bounds.X - anchor.X) * sx, (bounds.Y - anchor.Y) * sy, Math.Max(0.01, bounds.Width * sx), Math.Max(0.01, bounds.Height * sy));
    }

    private double Progress => !_animating ? 1 : Motion.Ease(Math.Clamp((_clock.Elapsed.TotalSeconds - _animationStarted) / _duration, 0, 1));

    private void StartAnimation()
    {
        ReleaseTransitionWaiters(false);
        _transitionCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _transitionGeneration = _presentationGeneration;
        _transitionTimer.Start();
        if (_animating) return;
        _animating = true; CompositionTarget.Rendering += OnFrame;
    }

    private void StopAnimation()
    {
        _transitionTimer.Stop();
        if (_animating) CompositionTarget.Rendering -= OnFrame;
        _animating = false;
        _bitmapTransition = false;
        _depthFadeTransition = false;
        _fadeInFromDepth = 0;
        _localTransitionBounds = null;
        DisposeFadeOutLayers();
        ReleaseTransitionWaiters(true);
    }

    private void OnFrame(object? sender, object args)
    {
        if (_disposed) return;
        TryFinishAnimation();
        _canvas.Invalidate();
    }

    private void OnTransitionTick(object? sender, object args)
    {
        if (!_disposed && TryFinishAnimation()) _canvas.Invalidate();
    }

    private bool TryFinishAnimation()
    {
        if (!_animating || AnimationsEnabled
            && _clock.Elapsed.TotalSeconds - _animationStarted < _duration) return false;
        var bitmapTransition = _bitmapTransition;
        var depthFade = _depthFadeTransition;
        StopAnimation();
        if (!bitmapTransition && !depthFade) _tiles.RemoveAll(tile => tile.OpacityTo == 0);
        DisposeTransitionImage();
        if (!_progressiveScene && !depthFade) ResetDrawingCaches();
        return true;
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var started = Stopwatch.GetTimestamp();
        Draw(args.DrawingSession, Progress, true);
        LastDrawMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        MaximumDrawMilliseconds = Math.Max(MaximumDrawMilliseconds, LastDrawMilliseconds);
    }

    private void Draw(CanvasDrawingSession drawing, double progress, bool includeHighlights = false)
    {
        if (_scanningVisual)
        {
            DrawScanningVisual(drawing);
            return;
        }
        DrawSceneContent(drawing, progress);
        if (!includeHighlights) return;
        DrawAncestorOutlines(drawing, _hovered != 0 ? _hovered : _selected, progress);
        DrawSmoothHoverHighlight(drawing, progress);
        if (_selected != 0) DrawHighlight(drawing, _selected, progress);
        DrawHoverName(drawing);
    }

    private void DrawAncestorOutlines(CanvasDrawingSession drawing, ulong id, double progress)
    {
        if (id == 0 || _snapshot is null) return;
        ulong cursor;
        if (_aggregates.TryGetValue(id, out var aggregate)) cursor = aggregate.ParentId;
        else if (_snapshot.TryGetNode(id, out var current)) cursor = current.ParentId;
        else return;
        var level = 0;
        for (var remaining = 12; remaining > 0 && cursor != 0 && cursor != _root; remaining--)
        {
            if (_tileById.TryGetValue(cursor, out var parentTile))
            {
                var bounds = VisibleTileBounds(parentTile, progress);
                if (bounds.Width >= 4 && bounds.Height >= 4)
                {
                    var alpha = (byte)Math.Max(36, 110 - level * 22);
                    var color = Color.FromArgb(alpha, 224, 226, 230);
                    drawing.DrawRectangle(new Rect(bounds.X + 0.75, bounds.Y + 0.75, Math.Max(0, bounds.Width - 1.5), Math.Max(0, bounds.Height - 1.5)), color, level == 0 ? 1.5f : 1.1f);
                }
                level++;
            }
            if (!_snapshot.TryGetNode(cursor, out var parentNode) || parentNode.ParentId == cursor) break;
            cursor = parentNode.ParentId;
        }
    }

    private void DrawTiles(CanvasDrawingSession drawing, int start, int end, double progress)
        => DrawTiles(drawing, _tiles, start, end, progress);

    private void DrawTiles(CanvasDrawingSession drawing, IReadOnlyList<Tile> tiles, int start, int end, double progress)
    {
        drawing.TextRenderingParameters = _textRendering;
        drawing.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
        for (var tileIndex = start; tileIndex < Math.Min(end, tiles.Count); tileIndex++)
        {
            var tile = tiles[tileIndex];
            var opacity = Lerp(tile.OpacityFrom, tile.OpacityTo, progress);
            if (opacity < 0.015) continue;
            var bounds = Interpolate(tile.From, tile.Target, progress);
            if (bounds.Width < 1 || bounds.Height < 1 || bounds.Right < 0 || bounds.Bottom < 0 || bounds.Left > ActualWidth || bounds.Top > ActualHeight) continue;
            var color = tile.FillColor;
            color.A = (byte)(255 * opacity);
            drawing.FillRectangle(bounds, color);
            var depthIndex = Math.Clamp(tile.Depth - 1, 0, DepthBorderColors.Length - 1);
            var stroke = DepthBorderColors[depthIndex];
            stroke.A = (byte)(stroke.A * opacity);
            drawing.DrawRectangle(bounds, stroke, 1.5f);
            if (tile.Node.IsSynthetic)
            {
                var hatchColor = Color.FromArgb((byte)(52 * opacity), 178, 182, 188);
                var left = bounds.Left; var right = bounds.Right; var top = bounds.Top; var bottom = bounds.Bottom;
                var height = bounds.Height;
                for (var x = left - height; x < right; x += 13)
                {
                    var x0 = x; var y0 = bottom;
                    var x1 = x + height; var y1 = top;
                    if (x0 < left) { y0 -= left - x0; x0 = left; }
                    if (x1 > right) { y1 += x1 - right; x1 = right; }
                    if (x1 > x0 && y0 > y1)
                        drawing.DrawLine(new Vector2((float)x0, (float)y0), new Vector2((float)x1, (float)y1), hatchColor, 1f);
                }
            }
            if (bounds.Width < 18 || bounds.Height < 14) continue;
            var depthBrightness = DepthTextBrightness[_depthDimming];
            var textBrightness = depthBrightness[Math.Clamp(tile.Depth - 1, 0, depthBrightness.Length - 1)];
            var ink = Color.FromArgb((byte)(255 * opacity), textBrightness, textBrightness, textBrightness);
            var secondary = Color.FromArgb((byte)(212 * opacity), textBrightness, textBrightness, textBrightness);
            var textStyle = _textStyles[Math.Clamp(tile.Depth - 1, 0, _textStyles.Length - 1)];
            textStyle.EnsureMetrics(_canvas);
            var folderStyle = tile.Node.IsDirectory && _boldFolderTitles;
            var nameKind = folderStyle ? CaptionKind.FolderName : CaptionKind.FileName;
            var lineHeight = folderStyle ? textStyle.FolderHeight : textStyle.NameHeight;
            var insetX = Math.Clamp(bounds.Width * 0.075, 2, 6);
            var textWidth = bounds.Width - insetX * 2;
            var textHeight = bounds.Height - 4;
            var nameHeight = tile.Node.IsDirectory ? Math.Min(22, textHeight) : textHeight;
            var showName = textWidth > 0 && nameHeight >= lineHeight && textWidth >= GetTextWidth(tile.MinimumNameText, textStyle, nameKind);
            if (showName)
            {
                var nameText = tile.NameText;
                if (tile.Node.IsDirectory)
                {
                    var header = new Rect(bounds.X + 1, bounds.Y + 1, Math.Max(0, bounds.Width - 2), Math.Min(24, bounds.Height - 2));
                    drawing.FillRectangle(header, Color.FromArgb((byte)(145 * opacity), 30, 33, 37));
                    var headerText = UseAllocatedBytes ? tile.AllocatedHeaderText : tile.LogicalHeaderText;
                    if (GetTextWidth(headerText, textStyle, nameKind) + 1 <= textWidth) nameText = headerText;
                }
                drawing.DrawText(nameText, new Rect(bounds.X + insetX, bounds.Y + 2, textWidth, lineHeight), ink, textStyle.Format(nameKind));
            }
            if (!tile.Node.IsDirectory && textWidth > 0)
            {
                var sizeOffset = showName ? lineHeight + 1 : 0;
                if (textHeight - sizeOffset >= textStyle.SizeHeight)
                {
                    var sizeText = UseAllocatedBytes ? tile.AllocatedSizeText : tile.LogicalSizeText;
                    if (GetTextWidth(sizeText, textStyle, CaptionKind.Size) + 1 <= textWidth)
                        drawing.DrawText(sizeText, new Rect(bounds.X + insetX, bounds.Y + 2 + sizeOffset, textWidth, textStyle.SizeHeight), secondary, textStyle.SizeFormat);
                }
            }
        }
    }

    private void DrawHighlight(CanvasDrawingSession drawing, ulong id, double progress)
    {
        if (id == 0 || !_tileById.TryGetValue(id, out var tile)) return;
        var bounds = VisibleTileBounds(tile, progress);
        var selected = id == _selected;
        drawing.DrawRectangle(new Rect(bounds.X + 1, bounds.Y + 1, Math.Max(0, bounds.Width - 2), Math.Max(0, bounds.Height - 2)), selected ? Theme.Accent : Theme.Ink, selected ? 2.5f : 1.5f);
    }

    private static string MinimumNameText(string name, string displayText)
    {
        var length = 0;
        for (var count = 0; count < 2 && length < name.Length; count++)
            length += StringInfo.GetNextTextElementLength(name.AsSpan(length));
        return length < displayText.Length ? string.Concat(name.AsSpan(0, length), "…") : displayText;
    }

    private double GetTextWidth(string text, DepthTextStyle style, CaptionKind kind)
    {
        var key = (style.Index, kind, text);
        if (_textWidths.TryGetValue(key, out var width)) return width;
        using var layout = new CanvasTextLayout(_canvas, text, style.Format(kind), 1_000_000, 100);
        width = Math.Ceiling(layout.LayoutBoundsIncludingTrailingWhitespace.Width);
        if (_textWidths.Count >= 32768) _textWidths.Clear();
        _textWidths.Add(key, width);
        return width;
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (_scanningVisual) return;
        DismissHoverName();
        var point = e.GetCurrentPoint(this);
        var now = _clock.Elapsed.TotalSeconds;
        if (now - _lastWheelAt < 0.10) { e.Handled = true; return; }
        _lastWheelAt = now;
        var control = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        HandleWheel(point.Position, point.Properties.MouseWheelDelta, control);
        e.Handled = true;
    }

    private void HandleWheel(Point point, int delta, bool control)
    {
        DismissHoverName();
        if (delta == 0) return;
        if (control) DetailRequested?.Invoke(delta > 0 ? 1 : -1);
        else if (delta < 0) ParentRequested?.Invoke();
        else
        {
            var id = Hit(point);
            if (_aggregates.TryGetValue(id, out var aggregate))
            {
                if (aggregate.ParentId == _root) { DetailRequested?.Invoke(1); return; }
                id = aggregate.ParentId;
            }
            while (id != 0 && _snapshot is not null && _snapshot.TryGetNode(id, out var node) && !node.IsDirectory) id = node.ParentId;
            if (_snapshot is null || id == _root || !IsDirectory(id)) return;
            var remaining = _snapshot.Nodes.Count;
            while (remaining-- > 0 && _snapshot.TryGetNode(id, out var directory))
            {
                if (directory.ParentId == _root) { NavigateRequested?.Invoke(id); return; }
                if (directory.ParentId == 0 || directory.ParentId == id) return;
                id = directory.ParentId;
            }
        }
    }

    private void SelectAt(Point point)
    {
        DismissHoverName();
        var id = Hit(point);
        if (id != 0) { SelectedId = id; SelectionChanged?.Invoke(id); }
    }

    internal bool TryGetAggregate(ulong id, out DiskNode node)
    {
        if (_aggregates.TryGetValue(id, out var aggregate))
        {
            node = AggregateNode(aggregate);
            return true;
        }
        if (_retainedAggregates.TryGetValue(id, out node)) return true;
        node = default;
        return false;
    }

    private static DiskNode AggregateNode(TreemapTile aggregate)
        => new(aggregate.NodeId, aggregate.ParentId, aggregate.Label?.StartsWith("小项目", StringComparison.Ordinal) == true ? "小项目" : "小文件",
            aggregate.AggregateLogicalBytes, aggregate.AggregateAllocatedBytes, false, [],
            aggregate.AggregateFileCount, aggregate.AggregateDirectoryCount, null, SyntheticKind: SyntheticKind.SmallItems);

    public ulong Hit(Point point)
    {
        if (point.X < 0 || point.Y < 0 || point.X >= ActualWidth || point.Y >= ActualHeight) return 0;
        var progress = Progress;
        if (!TryInverseBitmapPoint(ref point, progress)) return 0;
        if (!_hitCells.TryGetValue(HitCell(point.X, point.Y), out var candidates)) return 0;
        for (var i = candidates.Count - 1; i >= 0; i--)
        {
            var tile = candidates[i];
            if (tile.OpacityTo == 0) continue;
            if (Interpolate(tile.From, tile.Target, progress).Contains(point)) return tile.Id;
        }
        return 0;
    }

    public Rect? BoundsFor(ulong id) => _targetById.TryGetValue(id, out var tile) ? TransformBitmapBounds(ToRect(tile.Bounds), Progress) : null;
    private bool IsDirectory(ulong id) => _snapshot is not null && _snapshot.TryGetNode(id, out var node) && node.IsDirectory && !node.IsSynthetic;
    public static Color TileColor(DiskNode node, int depth, string colorScheme = "mineral") =>
        TreemapColorSchemes.Resolve(colorScheme).GetColor(node, depth);

    public static string Category(string name) => TreemapColorSchemes.CategoryIndex(name) switch
    {
        0 => "文档",
        1 => "图片",
        2 => "视频",
        3 => "音频",
        4 => "压缩包",
        5 => "程序",
        _ => "其他"
    };

    public async Task ExportPngAsync(string path, bool includeHover = false, float dpi = 144)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var generation = _presentationGeneration;
        var styleVersion = _drawingStyleVersion;
        var width = ActualWidth;
        var height = ActualHeight;
        var tiles = _tiles.ToArray();
        using var target = new CanvasRenderTarget(_canvas, (float)Math.Max(1, width), (float)Math.Max(1, height), dpi);
        using (var drawing = target.CreateDrawingSession()) drawing.Clear(Theme.Ground);
        for (var start = 0; start < tiles.Length; start += CacheBatchSize)
        {
            if (_disposed || includeHover && generation != _presentationGeneration || styleVersion != _drawingStyleVersion
                || width != ActualWidth || height != ActualHeight)
                throw new OperationCanceledException();
            using (var drawing = target.CreateDrawingSession()) DrawTiles(drawing, tiles, start, start + CacheBatchSize, 1);
            if (start + CacheBatchSize < tiles.Length) await YieldDrawingAsync();
        }
        if (_disposed || includeHover && generation != _presentationGeneration || styleVersion != _drawingStyleVersion
            || width != ActualWidth || height != ActualHeight)
            throw new OperationCanceledException();
        if (includeHover)
        {
            using var drawing = target.CreateDrawingSession();
            DrawHighlight(drawing, _hovered, 1);
            if (_selected != _hovered) DrawHighlight(drawing, _selected, 1);
            DrawHoverName(drawing);
        }
        await target.SaveAsync(path, CanvasBitmapFileFormat.Png);
    }

    private void UpdateMouseHover(Point point)
    {
        if (_disposed) return;
        _hoverPoint = point;
        var hit = Hit(point);
        if (hit != _hovered)
        {
            DismissHoverName();
            _hovered = hit;
            NotifyHoverTargetChanged(hit);
            HoverChanged?.Invoke(hit);
            RequestHoverRedraw();
        }
        if (!_showHoverNames || !TryGetHoverName(hit, out _)) return;
        if (_hoverNameVisible)
        {
            UpdateHoverBounds();
            RequestHoverRedraw();
        }
        else if (!_hoverTimer.IsEnabled)
        {
            _hoverCandidate = hit;
            _hoverTimer.Start();
        }
    }

    private bool TryGetHoverName(ulong id, out string name)
    {
        if (TryGetHoverNode(id, out var node))
        {
            name = node.Name;
            return true;
        }
        name = "";
        return false;
    }

    private bool RefreshHoverText(ulong id)
    {
        if (!TryGetHoverNode(id, out var node)) return false;
        var name = node.SyntheticKind == SyntheticKind.SmallItems
            ? node.Name + $" · {node.FileCount:N0} 个文件" + (node.DirectoryCount > 0 ? $" / {node.DirectoryCount:N0} 个文件夹" : "")
            : node.Name;
        var bytes = UseAllocatedBytes ? node.AllocatedBytes : node.LogicalBytes;
        if (_hoverName != name || _hoverBytes != bytes || _hoverSuffix is null)
        {
            _hoverName = name;
            _hoverBytes = bytes;
            _hoverSuffix = " / " + Theme.Size(bytes);
        }
        return true;
    }

    private bool TryGetHoverNode(ulong id, out DiskNode node)
    {
        if (TryGetAggregate(id, out node)) return true;
        return _snapshot?.TryGetNode(id, out node) == true && !node.IsSynthetic && node.Name.Length > 0;
    }

    private void OnHoverDelay(object? sender, object args)
    {
        _hoverTimer.Stop();
        if (_disposed || !_showHoverNames || _hoverCandidate == 0 || _hoverCandidate != _hovered) return;
        if (Hit(_hoverPoint) != _hovered) { UpdateMouseHover(_hoverPoint); return; }
        if (!RefreshHoverText(_hovered)) return;
        _hoverNameVisible = true;
        RequestHoverRedraw();
    }

    public void DismissHoverName()
    {
        _hoverTimer.Stop();
        _hoverCandidate = 0;
        var redraw = _hoverNameVisible;
        _hoverNameVisible = false;
        _hoverNameBounds = null;
        if (redraw) RequestHoverRedraw();
    }

    public void ClearHighlight()
    {
        _selected = 0;
        _hovered = 0;
        ResetHoverMotionState();
        DismissHoverName();
        HoverChanged?.Invoke(0);
        if (!_disposed) _canvas.Invalidate();
    }

    private void RequestHoverRedraw()
    {
        if (_disposed || _hoverInvalidatePending) return;
        _hoverInvalidatePending = true;
        if (!DispatcherQueue.TryEnqueue(FlushHoverRedraw)) _hoverInvalidatePending = false;
    }

    private void FlushHoverRedraw()
    {
        _hoverInvalidatePending = false;
        if (!_disposed) _canvas.Invalidate();
    }

    private void DrawHoverName(CanvasDrawingSession drawing)
    {
        if (!_showHoverNames || !_hoverNameVisible || _hoverName is null || !EnsureHoverLayout()) return;
        UpdateHoverBounds();
        if (_hoverNameBounds is not { } bounds || _hoverShape is null || _hoverLayout is null || _hoverSuffixLayout is null) return;
        var scale = _hoverNameScale / 100f;
        var offset = new Vector2((float)bounds.X, (float)bounds.Y);
        using (drawing.CreateLayer(1, new Rect(0, 0, ActualWidth, ActualHeight)))
        {
            drawing.FillGeometry(_hoverShape, offset, Color.FromArgb(225, 25, 27, 30));
            drawing.DrawGeometry(_hoverShape, offset, Color.FromArgb(190, 109, 112, 116), 1);
            drawing.FillRectangle(new Rect(bounds.X + 1, bounds.Y + 6 * scale, 2 * scale, bounds.Height - 12 * scale), Theme.Accent);
            drawing.DrawTextLayout(_hoverLayout, new Vector2((float)bounds.X + 13 * scale, (float)bounds.Y + 6 * scale), Theme.Ink);
            drawing.DrawTextLayout(_hoverSuffixLayout, new Vector2((float)(bounds.X + 13 * scale + _hoverSuffixOffset), (float)bounds.Y + 6 * scale), Theme.Ink);
        }
    }

    private bool EnsureHoverLayout()
    {
        var scale = _hoverNameScale / 100d;
        var availableWidth = Math.Floor(ActualWidth - 12);
        var availableHeight = Math.Floor(ActualHeight - 12);
        if (_hoverName is null || _hoverSuffix is null || availableWidth < 40 * scale || availableHeight < 26 * scale)
        {
            _hoverNameBounds = null;
            return false;
        }
        var width = Math.Min(460 * scale, availableWidth);
        var height = Math.Min(Math.Ceiling(32 * scale), availableHeight);
        if (_hoverLayout is not null && _hoverSuffixLayout is not null && _cachedHoverName == _hoverName && _cachedHoverSuffix == _hoverSuffix
            && _cachedHoverScale == _hoverNameScale && _cachedHoverWidth == width && _cachedHoverHeight == height) return true;
        _hoverLayout?.Dispose(); _hoverLayout = null;
        _hoverSuffixLayout?.Dispose(); _hoverSuffixLayout = null;
        _hoverShape?.Dispose(); _hoverShape = null;
        if (_hoverFormat is null || _hoverSuffixFormat is null || _cachedHoverScale != _hoverNameScale)
        {
            _hoverFormat?.Dispose();
            _hoverSuffixFormat?.Dispose();
            _hoverFormat = new CanvasTextFormat
            {
                FontFamily = "Segoe UI", FontSize = (float)(13 * scale),
                WordWrapping = CanvasWordWrapping.NoWrap,
                TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
                TrimmingSign = CanvasTrimmingSign.Ellipsis,
                VerticalAlignment = CanvasVerticalAlignment.Center
            };
            _hoverSuffixFormat = new CanvasTextFormat
            {
                FontFamily = "Segoe UI", FontSize = (float)(13 * scale),
                WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.None,
                TrimmingSign = CanvasTrimmingSign.None, VerticalAlignment = CanvasVerticalAlignment.Center
            };
        }
        var text = _hoverName.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');
        var textWidth = Math.Max(1, width - 26 * scale);
        var textHeight = (float)Math.Max(1, height - 12 * scale);
        _hoverSuffixLayout = new CanvasTextLayout(_canvas, _hoverSuffix, _hoverSuffixFormat, (float)textWidth, textHeight);
        var suffixWidth = Math.Ceiling(_hoverSuffixLayout.LayoutBoundsIncludingTrailingWhitespace.Width);
        var nameWidth = textWidth - suffixWidth;
        if (nameWidth < 13 * scale) { _hoverNameBounds = null; return false; }
        _hoverLayout = new CanvasTextLayout(_canvas, text, _hoverFormat, (float)nameWidth, textHeight);
        _hoverSuffixOffset = Math.Min(nameWidth, Math.Ceiling(_hoverLayout.LayoutBounds.Width));
        _hoverCardWidth = Math.Min(width, Math.Ceiling(_hoverSuffixOffset + suffixWidth + 26 * scale));
        _hoverCardHeight = height;
        var cardWidth = (float)_hoverCardWidth;
        var cardHeight = (float)_hoverCardHeight;
        var cut = (float)(6 * scale);
        _hoverShape = CanvasGeometry.CreatePolygon(_canvas,
        [
            new Vector2(0, 0), new Vector2(cardWidth, 0), new Vector2(cardWidth, cardHeight - cut),
            new Vector2(cardWidth - cut, cardHeight), new Vector2(0, cardHeight)
        ]);
        _cachedHoverName = _hoverName; _cachedHoverScale = _hoverNameScale;
        _cachedHoverSuffix = _hoverSuffix;
        _cachedHoverWidth = width; _cachedHoverHeight = height;
        return true;
    }

    private void UpdateHoverBounds()
    {
        if (!_hoverNameVisible || _hoverLayout is null || _hoverCardWidth <= 0 || _hoverCardHeight <= 0) return;
        const double margin = 6;
        var scale = _hoverNameScale / 100d;
        var x = _hoverPoint.X + 16 * scale;
        var y = _hoverPoint.Y + 18 * scale;
        if (x + _hoverCardWidth > ActualWidth - margin) x = _hoverPoint.X - 16 * scale - _hoverCardWidth;
        if (y + _hoverCardHeight > ActualHeight - margin) y = _hoverPoint.Y - 18 * scale - _hoverCardHeight;
        x = Math.Clamp(x, margin, Math.Max(margin, ActualWidth - margin - _hoverCardWidth));
        y = Math.Clamp(y, margin, Math.Max(margin, ActualHeight - margin - _hoverCardHeight));
        _hoverNameBounds = new Rect(x, y, _hoverCardWidth, _hoverCardHeight);
    }

    private void ResetHoverResources()
    {
        _hoverLayout?.Dispose(); _hoverLayout = null;
        _hoverSuffixLayout?.Dispose(); _hoverSuffixLayout = null;
        _hoverFormat?.Dispose(); _hoverFormat = null;
        _hoverSuffixFormat?.Dispose(); _hoverSuffixFormat = null;
        _hoverShape?.Dispose(); _hoverShape = null;
        _cachedHoverName = null; _cachedHoverSuffix = null; _cachedHoverScale = 0;
        _cachedHoverWidth = -1; _cachedHoverHeight = -1;
        _hoverNameBounds = null;
    }

    private static Rect ToRect(RectD value) => new(value.X, value.Y, value.Width, value.Height);
    private static Rect Shrink(Rect rect) => new(rect.X + rect.Width * 0.025, rect.Y + rect.Height * 0.025, rect.Width * 0.95, rect.Height * 0.95);
    private static Rect Interpolate(Rect from, Rect to, double t) => new(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t, Math.Max(0, from.Width + (to.Width - from.Width) * t), Math.Max(0, from.Height + (to.Height - from.Height) * t));
    private static float Lerp(float from, float to, double t) => (float)(from + (to - from) * t);
    public void Dispose()
    {
        if (_disposed) return;
        DismissHoverName(); _hoverTimer.Tick -= OnHoverDelay;
        _disposed = true; StopAnimation(); DisposeMotionResources(); _canvas.Draw -= OnDraw; _canvas.RemoveFromVisualTree();
        _transitionTimer.Tick -= OnTransitionTick;
        ResetHoverResources();
        DiscardProgressive(); _retainedAggregates.Clear();
        DisposeDrawingCaches(); DisposeTransitionImage();
        _tileById.Clear(); _targetById.Clear(); _hitCells.Clear(); _aggregates.Clear(); _targets = []; _snapshot = null;
        foreach (var style in _textStyles) style.Dispose();
        _textWidths.Clear(); _tiles.Clear();
    }
}

internal static class Motion
{
    public static double Ease(double progress)
    {
        // Invert the cubic Bezier x coordinate before evaluating its y coordinate.
        var low = 0d; var high = 1d;
        for (var i = 0; i < 14; i++)
        {
            var t = (low + high) * 0.5;
            var inverse = 1 - t;
            var x = 3 * inverse * inverse * t * 0.2 + 3 * inverse * t * t * 0.12 + t * t * t;
            if (x < progress) low = t; else high = t;
        }
        var parameter = (low + high) * 0.5;
        return 3 * (1 - parameter) * parameter * parameter + parameter * parameter * parameter;
    }
}
