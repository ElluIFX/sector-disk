using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace Sector.App.Controls;

internal sealed partial class TreemapView
{
    private readonly record struct FadingHoverTile(ulong Id, Rect Bounds, float Opacity);

    private bool _scanningVisual;
    private double? _scanningFraction;
    private long _scanningFiles;
    private string _scanningPhaseLabel = "正在分析磁盘";
    private DispatcherTimer? _scanAnimTimer;
    private bool _hoverMotionSubscribed;
    private double _lastMotionTick;

    private int _hoverHighlightStyle = 1;
    private ulong _hoverVisualId;
    private Rect _hoverVisualBounds;
    private bool _hoverVisualActive;
    private float _hoverVisualOpacity;
    private readonly List<FadingHoverTile> _fadingHoverTiles = [];

    private CanvasTextFormat? _scanTitleFormat;
    private CanvasTextFormat? _scanMetaFormat;
    private CanvasGeometry? _scanCardShape;
    private float _cachedScanCardWidth;
    private float _cachedScanCardHeight;

    public bool IsScanningVisual => _scanningVisual;

    public int HoverHighlightStyle
    {
        get => _hoverHighlightStyle;
        set
        {
            var style = Math.Clamp(value, 0, 2);
            if (_hoverHighlightStyle == style) return;
            _hoverHighlightStyle = style;
            ResetHoverMotionState();
            if (_hovered != 0) NotifyHoverTargetChanged(_hovered);
            if (!_disposed) _canvas.Invalidate();
        }
    }

    private void ResetHoverMotionState()
    {
        _hoverVisualId = 0;
        _hoverVisualActive = false;
        _hoverVisualOpacity = 0;
        _fadingHoverTiles.Clear();
        UpdateHoverMotionSubscription();
    }

    public void SetScanningVisual(bool active, double? fraction = null, long files = 0, string? label = null)
    {
        if (_disposed) return;
        _scanningFraction = fraction;
        _scanningFiles = files;
        if (!string.IsNullOrWhiteSpace(label)) _scanningPhaseLabel = label;
        if (_scanningVisual == active) return;
        _scanningVisual = active;
        if (active)
        {
            DismissHoverName();
            _hovered = 0;
            _hoverVisualActive = false;
            _hoverVisualOpacity = 0;
            StopAnimation();
            DisposeTransitionImage();
            UpdateHoverMotionSubscription();
            if (_scanAnimTimer is null)
            {
                _scanAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                _scanAnimTimer.Tick += OnScanAnimTick;
            }
            _scanAnimTimer.Start();
        }
        else
        {
            _scanAnimTimer?.Stop();
        }
        _canvas.Invalidate();
    }

    public void UpdateScanningProgress(double? fraction, long files, string? label = null)
    {
        if (_disposed || !_scanningVisual) return;
        _scanningFraction = fraction;
        _scanningFiles = files;
        if (!string.IsNullOrWhiteSpace(label)) _scanningPhaseLabel = label;
    }

    private void OnScanAnimTick(object? sender, object args)
    {
        if (_disposed || !_scanningVisual)
        {
            _scanAnimTimer?.Stop();
            return;
        }
        _canvas.Invalidate();
    }

    private void NotifyHoverTargetChanged(ulong newHovered)
    {
        if (_disposed || _scanningVisual) return;
        if (!AnimationsEnabled || _hoverHighlightStyle == 0)
        {
            _fadingHoverTiles.Clear();
            if (newHovered != 0 && _tileById.TryGetValue(newHovered, out var immediateTile))
            {
                _hoverVisualId = newHovered;
                _hoverVisualBounds = VisibleTileBounds(immediateTile, Progress);
                _hoverVisualOpacity = 1f;
                _hoverVisualActive = true;
            }
            else
            {
                _hoverVisualId = 0;
                _hoverVisualActive = false;
                _hoverVisualOpacity = 0f;
            }
            UpdateHoverMotionSubscription();
            return;
        }
        if (_hoverHighlightStyle == 1)
        {
            if (_hoverVisualActive && _hoverVisualId != 0 && _hoverVisualId != newHovered && _hoverVisualOpacity > 0.02f)
            {
                _fadingHoverTiles.RemoveAll(item => item.Id == _hoverVisualId);
                if (_fadingHoverTiles.Count >= 8) _fadingHoverTiles.RemoveAt(0);
                _fadingHoverTiles.Add(new FadingHoverTile(_hoverVisualId, _hoverVisualBounds, _hoverVisualOpacity));
            }
            if (newHovered != 0 && _tileById.TryGetValue(newHovered, out var fadeTile))
            {
                var startOpacity = 0f;
                for (var i = _fadingHoverTiles.Count - 1; i >= 0; i--)
                {
                    if (_fadingHoverTiles[i].Id == newHovered)
                    {
                        startOpacity = _fadingHoverTiles[i].Opacity;
                        _fadingHoverTiles.RemoveAt(i);
                        break;
                    }
                }
                _hoverVisualId = newHovered;
                _hoverVisualBounds = VisibleTileBounds(fadeTile, Progress);
                _hoverVisualOpacity = startOpacity;
                _hoverVisualActive = true;
            }
            else
            {
                _hoverVisualId = 0;
                _hoverVisualActive = false;
                _hoverVisualOpacity = 0f;
            }
            UpdateHoverMotionSubscription();
            return;
        }
        if (newHovered != 0 && _tileById.TryGetValue(newHovered, out var tile))
        {
            var target = VisibleTileBounds(tile, Progress);
            _hoverVisualId = newHovered;
            if (!_hoverVisualActive || _hoverVisualOpacity < 0.08f)
            {
                _hoverVisualBounds = target;
                _hoverVisualOpacity = 0.25f;
                _hoverVisualActive = true;
            }
        }
        UpdateHoverMotionSubscription();
    }

    private void UpdateHoverMotionSubscription()
    {
        var need = !_disposed && !_scanningVisual && ShouldAnimateHover();
        if (need == _hoverMotionSubscribed) return;
        _hoverMotionSubscribed = need;
        if (need)
        {
            _lastMotionTick = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnHoverMotionFrame;
        }
        else
        {
            CompositionTarget.Rendering -= OnHoverMotionFrame;
        }
    }

    private bool ShouldAnimateHover()
    {
        if (!AnimationsEnabled || _hoverHighlightStyle == 0) return false;
        if (_hoverHighlightStyle == 1)
            return _fadingHoverTiles.Count > 0 || (_hoverVisualActive && _hoverVisualOpacity < 0.99f);
        if (_hovered != 0 && _tileById.TryGetValue(_hovered, out var tile))
        {
            if (!_hoverVisualActive || _hoverVisualOpacity < 0.99f) return true;
            var target = VisibleTileBounds(tile, Progress);
            return Math.Abs(_hoverVisualBounds.X - target.X) > 0.35
                || Math.Abs(_hoverVisualBounds.Y - target.Y) > 0.35
                || Math.Abs(_hoverVisualBounds.Width - target.Width) > 0.35
                || Math.Abs(_hoverVisualBounds.Height - target.Height) > 0.35;
        }
        return _hoverVisualActive && _hoverVisualOpacity > 0.01f;
    }

    private void OnHoverMotionFrame(object? sender, object args)
    {
        if (_disposed || _scanningVisual) { UpdateHoverMotionSubscription(); return; }
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _lastMotionTick, 0.001, 0.05);
        _lastMotionTick = now;

        if (_hoverHighlightStyle == 1)
        {
            var speedScale = 1.0 / AnimationDurationScale;
            for (var i = _fadingHoverTiles.Count - 1; i >= 0; i--)
            {
                var item = _fadingHoverTiles[i];
                var nextOpacity = item.Opacity - (float)(dt * 9.5 * speedScale);
                if (nextOpacity <= 0.01f) _fadingHoverTiles.RemoveAt(i);
                else _fadingHoverTiles[i] = item with { Opacity = nextOpacity };
            }
            if (_hoverVisualActive && _hovered != 0 && _tileById.TryGetValue(_hovered, out var currentTile))
            {
                _hoverVisualBounds = VisibleTileBounds(currentTile, Progress);
                _hoverVisualOpacity = Math.Min(1f, _hoverVisualOpacity + (float)(dt * 12.5 * speedScale));
                if (_hoverVisualOpacity >= 0.99f) _hoverVisualOpacity = 1f;
            }
            else if (_hoverVisualActive)
            {
                _hoverVisualActive = false;
                _hoverVisualOpacity = 0f;
            }
        }
        else
        {
            var alpha = (float)(1.0 - Math.Exp(-dt * 28.0));
            if (_hovered != 0 && _tileById.TryGetValue(_hovered, out var tile))
            {
                var target = VisibleTileBounds(tile, Progress);
                if (!_hoverVisualActive)
                {
                    _hoverVisualBounds = target;
                    _hoverVisualActive = true;
                }
                else
                {
                    _hoverVisualBounds = new Rect(
                        _hoverVisualBounds.X + (target.X - _hoverVisualBounds.X) * alpha,
                        _hoverVisualBounds.Y + (target.Y - _hoverVisualBounds.Y) * alpha,
                        Math.Max(0, _hoverVisualBounds.Width + (target.Width - _hoverVisualBounds.Width) * alpha),
                        Math.Max(0, _hoverVisualBounds.Height + (target.Height - _hoverVisualBounds.Height) * alpha));
                }
                _hoverVisualOpacity = Math.Min(1f, _hoverVisualOpacity + (1f - _hoverVisualOpacity) * alpha);
                if (Math.Abs(_hoverVisualBounds.X - target.X) <= 0.35
                    && Math.Abs(_hoverVisualBounds.Y - target.Y) <= 0.35
                    && Math.Abs(_hoverVisualBounds.Width - target.Width) <= 0.35
                    && Math.Abs(_hoverVisualBounds.Height - target.Height) <= 0.35
                    && _hoverVisualOpacity >= 0.99f)
                {
                    _hoverVisualBounds = target;
                    _hoverVisualOpacity = 1f;
                }
            }
            else if (_hoverVisualActive)
            {
                _hoverVisualOpacity = Math.Max(0f, _hoverVisualOpacity - (float)(dt * 11.0));
                if (_hoverVisualOpacity <= 0.01f)
                {
                    _hoverVisualOpacity = 0f;
                    _hoverVisualActive = false;
                }
            }
        }

        _canvas.Invalidate();
        if (!ShouldAnimateHover()) UpdateHoverMotionSubscription();
    }

    private void DrawSmoothHoverHighlight(CanvasDrawingSession drawing, double progress)
    {
        if (!AnimationsEnabled || _hoverHighlightStyle == 0)
        {
            if (_hovered != _selected) DrawHighlight(drawing, _hovered, progress);
            return;
        }
        if (_hoverHighlightStyle == 1)
        {
            foreach (var fading in _fadingHoverTiles)
            {
                if (fading.Id == _selected || fading.Opacity <= 0.01f || fading.Bounds.Width < 2 || fading.Bounds.Height < 2) continue;
                var fadeStroke = Theme.Ink;
                fadeStroke.A = (byte)(255 * fading.Opacity);
                drawing.DrawRectangle(
                    new Rect(fading.Bounds.X + 1, fading.Bounds.Y + 1, Math.Max(0, fading.Bounds.Width - 2), Math.Max(0, fading.Bounds.Height - 2)),
                    fadeStroke, 1.5f);
            }
        }
        if (_hovered == 0 || _hovered == _selected || !_tileById.ContainsKey(_hovered)) return;
        if (!_hoverVisualActive || _hoverVisualOpacity <= 0.01f) return;
        var bounds = _hoverHighlightStyle == 1 && _tileById.TryGetValue(_hovered, out var current)
            ? VisibleTileBounds(current, progress) : _hoverVisualBounds;
        if (bounds.Width < 2 || bounds.Height < 2) return;
        var stroke = Theme.Ink;
        stroke.A = (byte)(255 * _hoverVisualOpacity);
        drawing.DrawRectangle(
            new Rect(bounds.X + 1, bounds.Y + 1, Math.Max(0, bounds.Width - 2), Math.Max(0, bounds.Height - 2)),
            stroke, 1.5f);
    }

    private void DrawScanningVisual(CanvasDrawingSession drawing)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 4 || height < 4) return;

        var t = _clock.Elapsed.TotalSeconds;
        var margin = 4.0;
        var rootRect = new Rect(margin, margin, Math.Max(1, width - margin * 2), Math.Max(1, height - margin * 2));
        var sweepX = ((t * 0.40) % 1.4 - 0.2) * width;

        DrawScanPartition(drawing, rootRect, 0, 1, t, sweepX);

        if (sweepX >= 0 && sweepX <= width)
        {
            var glowWidth = Math.Min(110.0, width * 0.13);
            var glowRect = new Rect(Math.Max(0, sweepX - glowWidth), 0, Math.Min(glowWidth, sweepX), height);
            if (glowRect.Width > 1)
                drawing.FillRectangle(glowRect, Color.FromArgb(14, 255, 250, 0));
            drawing.DrawLine(new Vector2((float)sweepX, 0), new Vector2((float)sweepX, (float)height), Color.FromArgb(95, 255, 250, 0), 1.5f);
        }

        DrawScanOverlayCard(drawing, width, height, t);
    }

    private void DrawScanPartition(CanvasDrawingSession drawing, Rect rect, int depth, int seed, double t, double sweepX)
    {
        if (rect.Width < 24 || rect.Height < 24) return;
        const int maxDepth = 3;
        var isLeaf = depth >= maxDepth || (depth >= 2 && (seed % 4 == 0 || rect.Width < 110 || rect.Height < 84));

        var pad = depth == 0 ? 3.0 : 2.0;
        var inner = new Rect(rect.X + pad, rect.Y + pad, Math.Max(0, rect.Width - pad * 2), Math.Max(0, rect.Height - pad * 2));
        if (inner.Width < 4 || inner.Height < 4) return;

        var centerX = inner.X + inner.Width * 0.5;
        var sweepDist = Math.Abs(centerX - sweepX);
        var sweepBoost = Math.Max(0, 1.0 - sweepDist / Math.Max(90.0, ActualWidth * 0.14));
        var pulse = 0.5 + 0.5 * Math.Sin(t * (1.05 + (seed % 4) * 0.22) + seed * 1.37);

        if (isLeaf)
        {
            var baseTone = (byte)(34 + (seed % 5) * 4 + (int)(pulse * 6) + (int)(sweepBoost * 16));
            drawing.FillRectangle(inner, Color.FromArgb(255, baseTone, (byte)(baseTone + 3), (byte)(baseTone + 7)));
            var borderColor = sweepBoost > 0.45
                ? Color.FromArgb((byte)(sweepBoost * 130), 255, 250, 0)
                : Color.FromArgb((byte)(120 + (int)(sweepBoost * 115)), 76, 82, 90);
            drawing.DrawRectangle(inner, borderColor, 1f);
            return;
        }

        var containerTone = (byte)(27 + depth * 3);
        drawing.FillRectangle(inner, Color.FromArgb(255, containerTone, (byte)(containerTone + 1), (byte)(containerTone + 3)));
        drawing.DrawRectangle(inner, Color.FromArgb(170, (byte)(56 + (3 - depth) * 10), (byte)(60 + (3 - depth) * 10), (byte)(66 + (3 - depth) * 10)), 1f);

        var splitVertical = inner.Width >= inner.Height;
        var ratio = Math.Clamp(0.5 + 0.16 * Math.Sin(t * (0.55 + (seed % 3) * 0.17) + seed * 2.13), 0.26, 0.74);

        if (splitVertical)
        {
            var leftWidth = inner.Width * ratio;
            DrawScanPartition(drawing, new Rect(inner.X, inner.Y, leftWidth, inner.Height), depth + 1, seed * 3 + 1, t, sweepX);
            DrawScanPartition(drawing, new Rect(inner.X + leftWidth, inner.Y, inner.Width - leftWidth, inner.Height), depth + 1, seed * 3 + 2, t, sweepX);
        }
        else
        {
            var topHeight = inner.Height * ratio;
            DrawScanPartition(drawing, new Rect(inner.X, inner.Y, inner.Width, topHeight), depth + 1, seed * 3 + 1, t, sweepX);
            DrawScanPartition(drawing, new Rect(inner.X, inner.Y + topHeight, inner.Width, inner.Height - topHeight), depth + 1, seed * 3 + 2, t, sweepX);
        }
    }

    private void DrawScanOverlayCard(CanvasDrawingSession drawing, double width, double height, double t)
    {
        EnsureScanTextFormats();
        var cardWidth = Math.Min(320.0, width - 32);
        var cardHeight = 76.0;
        if (cardWidth < 160 || height < 100) return;

        var cw = (float)cardWidth;
        var ch = (float)cardHeight;
        if (_scanCardShape is null || Math.Abs(_cachedScanCardWidth - cw) > 0.5f || Math.Abs(_cachedScanCardHeight - ch) > 0.5f)
        {
            _scanCardShape?.Dispose();
            const float cut = 8f;
            _scanCardShape = CanvasGeometry.CreatePolygon(_canvas,
            [
                new Vector2(0, 0), new Vector2(cw, 0), new Vector2(cw, ch - cut),
                new Vector2(cw - cut, ch), new Vector2(0, ch)
            ]);
            _cachedScanCardWidth = cw;
            _cachedScanCardHeight = ch;
        }

        var x = (width - cardWidth) * 0.5;
        var y = (height - cardHeight) * 0.5;
        var offset = new Vector2((float)x, (float)y);
        drawing.FillGeometry(_scanCardShape, offset, Color.FromArgb(232, 24, 25, 28));
        drawing.DrawGeometry(_scanCardShape, offset, Color.FromArgb(200, 74, 77, 82), 1f);
        drawing.FillRectangle(new Rect(x + 1, y + 10, 2.5, cardHeight - 20), Theme.Accent);

        var title = _scanningPhaseLabel;
        var meta = _scanningFraction is { } fraction
            ? $"{fraction * 100:0}%  /  {_scanningFiles:N0} 个文件"
            : _scanningFiles > 0 ? $"已扫描 {_scanningFiles:N0} 个文件" : "正在读取文件系统索引";

        drawing.TextRenderingParameters = _textRendering;
        drawing.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
        drawing.DrawText(title, new Rect(x + 16, y + 13, cardWidth - 32, 22), Theme.Ink, _scanTitleFormat);
        drawing.DrawText(meta, new Rect(x + 16, y + 36, cardWidth - 32, 18), Theme.Secondary, _scanMetaFormat);

        var barX = x + 16;
        var barY = y + cardHeight - 13;
        var barW = cardWidth - 32;
        drawing.FillRectangle(new Rect(barX, barY, barW, 2), Color.FromArgb(160, 56, 58, 62));
        if (_scanningFraction is { } progress && progress > 0)
        {
            drawing.FillRectangle(new Rect(barX, barY, barW * Math.Clamp(progress, 0, 1), 2), Theme.Accent);
        }
        else
        {
            var segW = barW * 0.28;
            var pos = ((t * 0.75) % 1.3 - 0.15) * barW;
            var start = Math.Clamp(pos, 0, barW);
            var end = Math.Clamp(pos + segW, 0, barW);
            if (end > start)
                drawing.FillRectangle(new Rect(barX + start, barY, end - start, 2), Theme.Accent);
        }
    }

    private void EnsureScanTextFormats()
    {
        _scanTitleFormat ??= new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
            TrimmingSign = CanvasTrimmingSign.Ellipsis
        };
        _scanMetaFormat ??= new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = 11.5f,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
            TrimmingSign = CanvasTrimmingSign.Ellipsis
        };
    }

    private static Rect ScaleCentered(Rect rect, double scale)
    {
        var width = rect.Width * scale;
        var height = rect.Height * scale;
        return new Rect(rect.X + (rect.Width - width) * 0.5, rect.Y + (rect.Height - height) * 0.5, width, height);
    }

    private void DisposeMotionResources()
    {
        if (_scanAnimTimer is not null)
        {
            _scanAnimTimer.Stop();
            _scanAnimTimer.Tick -= OnScanAnimTick;
            _scanAnimTimer = null;
        }
        if (_hoverMotionSubscribed)
        {
            CompositionTarget.Rendering -= OnHoverMotionFrame;
            _hoverMotionSubscribed = false;
        }
        _scanCardShape?.Dispose(); _scanCardShape = null;
        _cachedScanCardWidth = 0; _cachedScanCardHeight = 0;
        _scanTitleFormat?.Dispose(); _scanTitleFormat = null;
        _scanMetaFormat?.Dispose(); _scanMetaFormat = null;
    }
}
