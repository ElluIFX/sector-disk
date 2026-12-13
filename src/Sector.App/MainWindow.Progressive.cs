using System.Threading.Channels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Sector.Core;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private sealed record SceneCycle(long Operation, string RootPath, ulong Root, int Detail, ulong Expanded);
    private sealed record ScenePresentation(SceneCycle Cycle, ScanSnapshot Snapshot, RectD Bounds, TreemapOptions Options);
    private SceneCycle? _sceneCycle;
    private bool _sceneCycleCompleted;
    private bool _sceneStaged;
    private ScenePresentation? _scenePresentation;
    private Task _sceneRebuildTask = Task.CompletedTask;
    private bool _sceneLoading;
    private int _sceneLoadedTiles;
    private long _sceneLoadVersion;

    private SceneCycle SelectSceneCycle(long operation, string rootPath, ulong root, int detail, ulong expanded)
    {
        var cycle = new SceneCycle(operation, rootPath, root, detail, expanded);
        if (_sceneCycle != cycle)
        {
            _sceneCycle = cycle;
            _sceneCycleCompleted = false;
        }
        return cycle;
    }

    private bool IsCurrentScene(ScanSnapshot source, long version, long operation, CancellationToken token)
        => !token.IsCancellationRequested && IsCurrentOperation(operation) && version == _sceneVersion
            && ReferenceEquals(source, _snapshot);

    private async Task<bool> LoadProgressiveSceneAsync(ScanSnapshot source, ScanSnapshot filtered, ulong root,
        RectD bounds, TreemapOptions options, bool navigation, long version, long operation, CancellationToken token)
    {
        if (!IsCurrentScene(source, version, operation, token)) return false;
        var cycle = SelectSceneCycle(operation, source.RootPath, root, options.MaxDepth, options.ExpandedNodeId ?? 0);
        var staged = _sceneCycleCompleted;
        var displayed = _scenePresentation;
        var animateAll = !staged && displayed?.Cycle.Operation == operation && _map.CanAnimateTransition;
        var localPreview = !navigation && displayed is not null && displayed.Cycle.Operation == operation
            && displayed.Cycle.Root == root && displayed.Cycle.Detail == options.MaxDepth
            && string.Equals(displayed.Cycle.RootPath, source.RootPath, StringComparison.OrdinalIgnoreCase);
        var localBounds = localPreview && displayed is not null && displayed.Cycle.Expanded != cycle.Expanded
            && ReferenceEquals(displayed.Snapshot, filtered) && displayed.Bounds == bounds
            && (displayed.Options with { ExpandedNodeId = options.ExpandedNodeId }) == options
            ? PreviewTransitionBounds(displayed.Cycle.Expanded, cycle.Expanded) : null;
        if (localPreview && !animateAll) staged = true;
        var presentation = new ScenePresentation(cycle, filtered, bounds, options);
        if (!navigation && displayed is not null
            && displayed.Cycle.Operation == operation
            && displayed.Cycle.Root == root
            && displayed.Cycle.Expanded == 0 && cycle.Expanded == 0
            && displayed.Cycle.Detail != options.MaxDepth
            && ReferenceEquals(displayed.Snapshot, filtered)
            && displayed.Bounds == bounds
            && displayed.Options.MinimumArea == options.MinimumArea
            && displayed.Options.UseAllocatedBytes == options.UseAllocatedBytes
            && displayed.Options.ShowFreeSpace == options.ShowFreeSpace
            && displayed.Options.ShowUnaccountedSpace == options.ShowUnaccountedSpace
            && _map.CanApplyDepthDelta(filtered, root))
        {
            var applied = false;
            if (options.MaxDepth < displayed.Cycle.Detail)
            {
                applied = _map.TrimToDepth(options.MaxDepth);
            }
            else
            {
                var existing = _map.Targets.ToArray();
                var additional = await Task.Run(
                    () => TreemapLayout.BuildAdditionalDepths(filtered, root, existing, displayed.Cycle.Detail, options, token),
                    token);
                if (!IsCurrentScene(source, version, operation, token)) return false;
                if (_map.CanApplyDepthDelta(filtered, root))
                    applied = _map.AppendDepthTiles(additional, displayed.Cycle.Detail + 1);
            }
            if (applied)
            {
                _scenePresentation = presentation;
                if (_sceneCycle == cycle) _sceneCycleCompleted = true;
                return true;
            }
        }
        using var delivery = CancellationTokenSource.CreateLinkedTokenSource(token);
        var batches = Channel.CreateBounded<TreemapTile[]>(new BoundedChannelOptions(2)
        {
            SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false
        });
        var producer = Task.Run(async () =>
        {
            try
            {
                foreach (var batch in TreemapLayout.BuildBatches(filtered, root, bounds, options, 512, delivery.Token))
                    await batches.Writer.WriteAsync(batch, delivery.Token).ConfigureAwait(false);
                batches.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                batches.Writer.TryComplete(exception);
                throw;
            }
        }, delivery.Token);
        long generation = 0;
        var began = false;
        var completed = false;
        var invalidated = false;
        var firstBatch = true;
        try
        {
            generation = _map.BeginProgressive(filtered, root, navigation, staged, animateAll);
            began = true;
            _sceneStaged = staged;
            _sceneLoading = true; _sceneLoadedTiles = 0; _sceneLoadVersion = version;
            UpdateStatus();
            await foreach (var batch in batches.Reader.ReadAllAsync(token))
            {
                if (!IsCurrentScene(source, version, operation, token)) return false;
                if (!_map.AppendProgressive(generation, batch))
                {
                    invalidated = true;
                    return false;
                }
                if (firstBatch && !staged && !animateAll) _scenePresentation = presentation;
                _sceneLoadedTiles += batch.Length;
                if (!staged) _emptyState.Visibility = Visibility.Collapsed;
                UpdateStatus();
                if (firstBatch && !staged && !animateAll)
                {
                    if (!await _map.WaitForTransitionAsync(generation, token)
                        || !IsCurrentScene(source, version, operation, token)) return false;
                }
                firstBatch = false;
                await YieldSceneInputAsync(token);
            }
            if (!IsCurrentScene(source, version, operation, token)) return false;
            if (animateAll)
            {
                if (!_map.StartPreparedTransition(generation, localBounds, localPreview))
                {
                    invalidated = true;
                    return false;
                }
                _scenePresentation = presentation;
                if (!await _map.WaitForTransitionAsync(generation, token)
                    || !IsCurrentScene(source, version, operation, token)) return false;
            }
            completed = _map.CompleteProgressive(generation);
            invalidated = !completed;
            if (completed)
            {
                _scenePresentation = presentation;
                if (_sceneCycle == cycle) _sceneCycleCompleted = true;
            }
            return completed;
        }
        finally
        {
            delivery.Cancel();
            try
            {
                try { await producer; }
                catch (OperationCanceledException) when (delivery.IsCancellationRequested) { }
            }
            finally
            {
                if (began && !completed) _map.CancelProgressive(generation);
                if (invalidated && (staged || animateAll) && IsCurrentScene(source, version, operation, token))
                {
                    _resizeTimer.Stop();
                    _resizeTimer.Start();
                }
                if (_sceneLoadVersion == version)
                {
                    _sceneLoading = false;
                    _sceneStaged = false;
                    if (!_closing) UpdateStatus();
                }
            }
        }
    }

    private RectD? PreviewTransitionBounds(ulong previous, ulong current)
    {
        RectD? region = null;
        Include(previous);
        if (current != previous) Include(current);
        return region;

        void Include(ulong id)
        {
            if (id == 0 || _map.BoundsFor(id) is not { Width: > 0, Height: > 0 } rect) return;
            if (region is not { } existing) { region = new(rect.X, rect.Y, rect.Width, rect.Height); return; }
            var left = Math.Min(existing.X, rect.X); var top = Math.Min(existing.Y, rect.Y);
            region = new(left, top, Math.Max(existing.Right, rect.Right) - left, Math.Max(existing.Bottom, rect.Bottom) - top);
        }
    }

    private async Task YieldSceneInputAsync(CancellationToken token)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => completion.TrySetCanceled(token));
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => completion.TrySetResult()))
            completion.TrySetCanceled();
        await completion.Task;
    }
}
