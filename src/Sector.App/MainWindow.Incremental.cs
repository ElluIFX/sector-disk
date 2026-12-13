using System.Threading.Channels;
using Sector.Core;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private readonly SemaphoreSlim _incrementalGate = new(1, 1);
    private Channel<FileChangeBatch>? _monitorBatches;
    private readonly List<Task> _monitorShutdownTasks = [];
    private FileChangeMonitor? _fileMonitor;
    private CancellationTokenSource? _monitorCancellation;
    private Task _monitorDrainTask = Task.CompletedTask;
    private string? _monitorRoot;
    private ScanMode _monitorMode;
    private long _monitorGeneration;
    private bool _monitorIncomplete;
    private long _monitorLastDiagnosticTicks;

    private void ApplyMonitoringPreferences()
    {
        if (_closing || !_preferences.MonitorChanges || _snapshot is not { Stats.IsComplete: true } source
            || _scanTask is { IsCompleted: false })
        {
            StopMonitoring();
            if (!_closing) UpdateStatus();
            return;
        }
        if (_fileMonitor is not null && _monitorMode == source.Stats.Mode && SameRestorePath(source.RootPath, _monitorRoot!)) return;
        StopMonitoring();
        var monitor = new FileChangeMonitor(source.RootPath, source.Stats.Mode);
        var generation = _monitorGeneration;
        var operation = _contentOperationVersion;
        _monitorRoot = source.RootPath;
        _monitorMode = source.Stats.Mode;
        _monitorCancellation = new();
        var token = _monitorCancellation.Token;
        var batches = Channel.CreateBounded<FileChangeBatch>(new BoundedChannelOptions(4)
        {
            SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _monitorBatches = batches;
        monitor.Changed += batch => QueueMonitorChanges(batches.Writer, batch, token);
        _fileMonitor = monitor;
        _monitorDrainTask = DrainMonitorChangesAsync(batches.Reader, operation, generation, token);
        monitor.Start();
        _ = ObserveMonitorReadyAsync(monitor, operation, generation);
        UpdateStatus();
    }

    private async Task ObserveMonitorReadyAsync(FileChangeMonitor monitor, long operation, long generation)
    {
        try { await monitor.Ready; }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) { AppLog.Write("Filesystem monitor startup", exception); }
        if (!IsCurrentOperation(operation) || generation != _monitorGeneration || !ReferenceEquals(_fileMonitor, monitor)) return;
        if (!monitor.IsReady) _monitorIncomplete = true;
        UpdateStatus();
    }

    private void StopMonitoring()
    {
        _monitorGeneration++;
        _monitorCancellation?.Cancel();
        _monitorCancellation?.Dispose();
        _monitorCancellation = null;
        _monitorBatches?.Writer.TryComplete();
        _monitorBatches = null;
        _monitorIncomplete = false;
        _monitorLastDiagnosticTicks = 0;
        _monitorRoot = null;
        var monitor = _fileMonitor;
        _fileMonitor = null;
        _monitorShutdownTasks.RemoveAll(task => task.IsCompleted);
        if (!_monitorDrainTask.IsCompleted) _monitorShutdownTasks.Add(_monitorDrainTask);
        _monitorDrainTask = Task.CompletedTask;
        if (monitor is not null)
        {
            _monitorShutdownTasks.Add(DisposeMonitorAsync(monitor));
        }
    }

    private static async Task DisposeMonitorAsync(FileChangeMonitor monitor)
    {
        try { await monitor.DisposeAsync(); }
        catch (Exception exception) { AppLog.Write("Filesystem monitor shutdown", exception); }
    }

    private static void QueueMonitorChanges(ChannelWriter<FileChangeBatch> writer, FileChangeBatch batch, CancellationToken token)
    {
        try { writer.WriteAsync(batch, token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
    }

    private async Task DrainMonitorChangesAsync(ChannelReader<FileChangeBatch> reader, long operation, long generation, CancellationToken token)
    {
        try
        {
            await foreach (var batch in reader.ReadAllAsync(token))
            {
                if (!IsCurrentOperation(operation) || generation != _monitorGeneration) return;
                var pending = new List<FileChangeBatch> { batch };
                while (pending.Count < 4 && reader.TryRead(out var next)) pending.Add(next);
                var combined = pending.Count == 1 ? batch : FileChangeBatch.Combine(pending);
                try { await RefreshIncrementalAsync(combined, operation, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception exception)
                {
                    if (!IsCurrentOperation(operation) || generation != _monitorGeneration) return;
                    ReportMonitorIncomplete("Could not apply filesystem changes", exception);
                    UpdateStatus();
                }
                await YieldSceneInputAsync(token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (IsCurrentOperation(operation) && generation == _monitorGeneration)
            {
                ReportMonitorIncomplete("Filesystem change delivery failed", exception);
                UpdateStatus();
            }
        }
    }

    private void ReportMonitorIncomplete(string message, Exception? exception = null)
    {
        var first = !_monitorIncomplete;
        _monitorIncomplete = true;
        var now = Environment.TickCount64;
        if (!first && (exception is null || now - _monitorLastDiagnosticTicks < 30000)) return;
        _monitorLastDiagnosticTicks = now;
        AppLog.Write(message, exception);
    }

    private async Task RefreshIncrementalAsync(FileChangeBatch batch, long operation, CancellationToken token)
    {
        await _incrementalGate.WaitAsync(token);
        try
        {
            while (IsCurrentOperation(operation) && _snapshot is { } source)
            {
                token.ThrowIfCancellationRequested();
                var changes = await FileChangeReader.ReadAsync(source, batch, token);
                token.ThrowIfCancellationRequested();
                if (!IsCurrentOperation(operation)) return;
                if (!ReferenceEquals(source, _snapshot)) continue;
                if (changes.IsIncomplete)
                    ReportMonitorIncomplete($"Filesystem update incomplete; unknownPaths={changes.UnknownPaths.Length}");
                var updated = await Task.Run(() => HasEffectiveChanges(source, changes, token)
                    ? SnapshotUpdates.ApplyChanges(source, changes.Upserts, changes.RemovedRootIds, changes.Space, token) : source, token);
                token.ThrowIfCancellationRequested();
                if (!IsCurrentOperation(operation)) return;
                if (!ReferenceEquals(source, _snapshot)) continue;
                if (await CommitIncrementalSnapshotAsync(source, updated, operation, token)) return;
            }
        }
        finally { _incrementalGate.Release(); }
    }

    private static bool HasEffectiveChanges(ScanSnapshot source, FileChangeSet changes, CancellationToken token)
    {
        foreach (var entry in changes.Upserts)
        {
            token.ThrowIfCancellationRequested();
            if (!source.TryGetEntry(entry.Id, out var current) || current != entry) return true;
        }
        foreach (var id in changes.RemovedRootIds)
        {
            token.ThrowIfCancellationRequested();
            if (source.TryGetNode(id, out _)) return true;
        }
        return changes.Space is { } space && (space.CapacityBytes != source.Stats.CapacityBytes || space.FreeBytes != source.Stats.FreeBytes);
    }

    private async Task<bool> CommitIncrementalSnapshotAsync(ScanSnapshot source, ScanSnapshot updated, long operation, CancellationToken token = default)
    {
        if (!IsCurrentOperation(operation) || !ReferenceEquals(source, _snapshot)) return false;
        if (ReferenceEquals(source, updated)) { UpdateStatus(); return true; }
        while (!_sceneRebuildTask.IsCompleted)
        {
            await _sceneRebuildTask.WaitAsync(token);
            if (!IsCurrentOperation(operation) || !ReferenceEquals(source, _snapshot)) return false;
        }
        token.ThrowIfCancellationRequested();
        InvalidateSceneWork();
        var view = _viewRoot;
        for (var remaining = source.Nodes.Count; !updated.TryGetNode(view, out _) && remaining > 0; remaining--)
        {
            if (!source.TryGetNode(view, out var removed) || removed.ParentId == view) { view = updated.RootId; break; }
            view = removed.ParentId;
        }
        if (!updated.TryGetNode(view, out _)) view = updated.RootId;
        if (view != _viewRoot)
        {
            _viewRoot = view;
            _selection = view; _highlightSelection = false; _expandedDirectory = 0;
            _map.ClearHighlight();
            if (_historyIndex >= 0 && _historyIndex < _history.Count) _history[_historyIndex] = view;
        }
        _filterFailure = null;
        _latestProgress = null;
        AcceptSnapshot(updated, rebuildScene: false);
        await RebuildSceneAsync(allowLastValidFilter: true);
        await RefreshInspectorListAsync();
        RefreshProgress();
        return true;
    }

    private async Task PrepareIncrementalDeletionAsync(long operation)
    {
        await _contentGate.WaitAsync();
        try
        {
            if (!IsCurrentOperation(operation) || _scanTask is not { IsCompleted: false } running) return;
            await RetireScanAsync();
            Interlocked.Exchange(ref _incomingSnapshot, null);
            if (!IsCurrentOperation(operation)) return;
            if (running.Status == TaskStatus.RanToCompletion && _snapshot is { } source && SameRestorePath(source.RootPath, running.Result.RootPath))
            {
                _latestProgress = null;
                AcceptSnapshot(running.Result);
            }
            UpdateCommands(); RefreshProgress();
        }
        finally { _contentGate.Release(); }
    }
}
