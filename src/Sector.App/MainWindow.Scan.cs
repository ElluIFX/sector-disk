using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sector.App.Controls;
using Sector.Core;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private sealed record PendingSnapshot(ScanSession Session, ScanSnapshot Snapshot, long Operation);
    private (ScanSnapshot Source, string Query, bool Allocated, Exception Error)? _filterFailure;

    private (long Version, CancellationToken Token) BeginContentOperation()
    {
        StopMonitoring();
        CancelViewRestoration();
        _contentOperationCancellation?.Cancel();
        _contentOperationCancellation?.Dispose();
        _contentOperationCancellation = new();
        var version = ++_contentOperationVersion;
        _filterFailure = null;
        InvalidateSceneWork();
        Interlocked.Exchange(ref _incomingSnapshot, null);
        _scanButton.IsEnabled = false;
        return (version, _contentOperationCancellation.Token);
    }

    private void InvalidateSceneWork()
    {
        _sceneVersion++;
        _inspectorVersion++;
        _sceneCancellation?.Cancel();
        _inspectorCancellation?.Cancel();
    }

    private bool IsCurrentOperation(long version) => !_closing && version == _contentOperationVersion;

    private async Task RetireScanAsync()
    {
        var previous = _session;
        var task = _scanTask;
        _session = null;
        previous?.Cancel();
        try { if (task is not null) await task; }
        catch (Exception exception) { AppLog.Write("Previous scan shutdown", exception); }
        finally
        {
            previous?.Dispose();
            if (ReferenceEquals(_scanTask, task)) _scanTask = null;
        }
    }

    private void QueueSnapshot(ScanSession session, ScanSnapshot snapshot, long operation)
    {
        if (_closing || _session != session) return;
        Interlocked.Exchange(ref _incomingSnapshot, new(session, snapshot, Volatile.Read(ref _contentOperationVersion)));
        ScheduleSnapshotDrain();
    }

    private void ScheduleSnapshotDrain()
    {
        if (Interlocked.CompareExchange(ref _pendingSnapshot, 1, 0) != 0) return;
        if (!DispatcherQueue.TryEnqueue(DrainSnapshot)) Interlocked.Exchange(ref _pendingSnapshot, 0);
    }

    private void DrainSnapshot()
    {
        var incoming = Interlocked.Exchange(ref _incomingSnapshot, null);
        Interlocked.Exchange(ref _pendingSnapshot, 0);
        if (incoming is not null && IsCurrentOperation(incoming.Operation) && _session == incoming.Session)
            AcceptSnapshot(incoming.Snapshot);
        if (Volatile.Read(ref _incomingSnapshot) is not null) ScheduleSnapshotDrain();
    }

    private async Task StartScanAsync(string path, DeletedViewRestore? restore = null)
    {
        if (_closing) return;
        var operation = BeginContentOperation();
        ScanSession? active = null;
        Task<ScanSnapshot>? task = null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var exists = await Task.Run(() => Directory.Exists(fullPath), operation.Token);
            if (!IsCurrentOperation(operation.Version)) return;
            if (!exists) { ShowError("无法访问此文件夹"); return; }
            await _contentGate.WaitAsync(operation.Token);
            try
            {
                if (!IsCurrentOperation(operation.Version)) return;
                await RetireScanAsync();
                if (!IsCurrentOperation(operation.Version)) return;
                if (await TryElevateForScanAsync(fullPath)) return;
                if (!IsCurrentOperation(operation.Version)) return;
                var expectMft = _preferences.PreferMft && ShellAccess.IsAdministrator
                    && await ElevationCoordinator.IsNtfsVolumeRootAsync(fullPath, operation.Token);
                if (!IsCurrentOperation(operation.Version)) return;
                InvalidateSceneWork();
                ReleasePreviousSnapshotReferences();
                _selection = 0; _viewRoot = 0; _expandedDirectory = 0; _highlightSelection = false;
                _pendingDeletedViewRestore = restore;
                _history.Clear(); _historyIndex = -1; _lastError = null; _paused = false;
                _filter.Text = ""; _latestProgress = null;
                _inspectorRows.Clear(); _listSummary.Text = "";
                if (expectMft)
                {
                    _emptyState.Visibility = Visibility.Collapsed;
                    _map.SetScanningVisual(true, null, 0, "正在读取 MFT 索引");
                }
                else
                {
                    _map.SetScanningVisual(false);
                    _emptyState.Visibility = Visibility.Visible;
                    SetEmptyText("正在扫描目录", "扫描过程中将实时显示并扩增目录结构");
                }
                _preferences.LastPath = fullPath; SavePreferences();
                _folderPath = fullPath;
                var choice = new DriveChoice(fullPath, fullPath.Length <= 3 ? (_drives.ItemsSource as IEnumerable<DriveChoice>)?.FirstOrDefault(item => item.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase))?.Label ?? fullPath : fullPath);
                if (_drives.ItemsSource is IEnumerable<DriveChoice> options && !options.Any(item => item.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase)))
                    _drives.ItemsSource = options.Append(choice).ToArray();
                _building = true;
                _drives.SelectedItem = (_drives.ItemsSource as IEnumerable<DriveChoice>)?.FirstOrDefault(item => item.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
                _building = false;
                active = new ScanSession { WorkerCount = (uint)Math.Clamp(_preferences.Workers, 1, 16), SkipIntermediateForMft = true };
                var session = active;
                _session = session;
                session.SnapshotChanged += snapshot => QueueSnapshot(session, snapshot, operation.Version);
                session.ProgressChanged += progress =>
                {
                    if (!_closing && _session == session)
                        Volatile.Write(ref _latestProgress, progress);
                };
                task = session.StartAsync(fullPath, _preferences.PreferMft);
                _scanTask = task;
            }
            finally { _contentGate.Release(); }
        }
        catch (OperationCanceledException) { if (IsCurrentOperation(operation.Version)) _map.SetScanningVisual(false); }
        catch (Exception exception) { if (IsCurrentOperation(operation.Version)) { _map.SetScanningVisual(false); ShowError("无法开始分析", exception); } }
        finally
        {
            if (IsCurrentOperation(operation.Version)) { _scanButton.IsEnabled = true; UpdateCommands(); }
        }
        if (task is null || active is null) return;
        try
        {
            var result = await task;
            if (_closing || _session != active) return;
            _map.SetScanningVisual(false);
            AcceptSnapshot(result); _paused = false;
            ApplyMonitoringPreferences();
            AppLog.Write($"Scan completed; process={Environment.ProcessId}; mode={result.Stats.Mode}; phase={result.Stats.Phase}; nodes={result.Nodes.Count}; elapsed={result.Stats.Elapsed.TotalSeconds:0.000}; skipped={result.Stats.Skipped}; incomplete={result.Stats.IncompleteEntries}");
            if (result.Stats.Phase == ScanPhase.Failed) ShowError("分析未能完成", result.Stats.Error is { } error ? new IOException(error) : null);
            else if (result.Stats.Mode == ScanMode.Directory && result.IsVolumeRoot && _preferences.PreferMft && !ShellAccess.IsAdministrator)
                SetStatusMessage("分析完成 / 以管理员权限重新分析可启用 MFT 加速");
        }
        catch (Exception exception) { if (!_closing && _session == active) { _map.SetScanningVisual(false); ShowError("分析未能完成", exception); } }
        finally { if (!_closing && _session == active) { UpdateCommands(); RefreshProgress(); } }
    }

    private void ReleasePreviousSnapshotReferences()
    {
        var hadSnapshot = _snapshot is not null || _viewSnapshot is not null;
        _snapshot = null;
        _viewSnapshot = null;
        _inspectorCacheSnapshot = null;
        _inspectorRequest = null;
        _filterCacheSource = null;
        _filterCacheResult = null;
        _filterFailure = null;
        _cachedHoverPathSnapshot = null;
        _cachedHoverPathText = null;
        _cachedHoverPathNode = 0;
        _scenePresentation = null;
        _sceneCycle = null;
        _sceneCycleCompleted = false;
        _map.ClearScene();
        if (hadSnapshot) GC.Collect(2, GCCollectionMode.Optimized, false);
    }

    private void AcceptSnapshot(ScanSnapshot snapshot, bool rebuildScene = true)
    {
        if (_closing) return;
        if (_map.IsScanningVisual) _map.SetScanningVisual(false);
        if (ReferenceEquals(_snapshot, snapshot)) { UpdateCommands(); RefreshProgress(); return; }
        var retainAggregate = _highlightSelection && _snapshot is { } previous
            && string.Equals(previous.RootPath, snapshot.RootPath, StringComparison.OrdinalIgnoreCase)
            && _map.TryGetAggregate(_selection, out var aggregate)
            && snapshot.TryGetNode(aggregate.ParentId, out var aggregateParent) && aggregateParent.IsDirectory;
        _snapshot = snapshot;
        _filterFailure = null;
        if (_viewRoot == 0 || !snapshot.TryGetNode(_viewRoot, out _))
        {
            _viewRoot = snapshot.RootId;
            _highlightSelection = false; _expandedDirectory = 0;
            _history.Clear(); _history.Add(_viewRoot); _historyIndex = 0;
        }
        if (!_highlightSelection || _selection == 0 || !snapshot.TryGetNode(_selection, out _) && !retainAggregate)
        {
            _selection = _viewRoot; _highlightSelection = false; _expandedDirectory = 0;
        }
        if (_expandedDirectory != 0 && !snapshot.TryGetNode(_expandedDirectory, out _)) _expandedDirectory = 0;
        _map.SelectedId = _highlightSelection ? _selection : 0;
        UpdateStatistics(); UpdateBreadcrumbs(); UpdateCommands(); UpdateSelection();
        if (rebuildScene) _ = RebuildSceneAsync();
        TryRestoreViewAfterSnapshot(snapshot);
    }

    private Task RebuildSceneAsync(bool navigation = false, bool allowLastValidFilter = false)
        => _sceneRebuildTask = RebuildSceneCoreAsync(navigation, allowLastValidFilter);

    private async Task RebuildSceneCoreAsync(bool navigation, bool allowLastValidFilter)
    {
        if (_snapshot is null || _map.ActualWidth < 2 || _map.ActualHeight < 2 || _closing) return;
        var version = ++_sceneVersion; var snapshot = _snapshot; var root = _viewRoot;
        var operation = _contentOperationVersion;
        var resumePartialView = _sceneLoading;
        _sceneCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _sceneCancellation = cancellation;
        var width = _map.ActualWidth; var height = _map.ActualHeight;
        var query = _filter.Text; var allocated = _sizeMode.SelectedIndex == 0;
        var detail = _detailLevel; var free = _showFree.IsChecked == true;
        var selected = _expandedDirectory;
        SelectSceneCycle(operation, snapshot.RootPath, root, detail, selected);
        var highlighted = _highlightSelection ? _selection : 0;
        var aggregateSelected = highlighted != 0 && _map.TryGetAggregate(highlighted, out _);
        var previousQuery = _filterCacheQuery;
        var previousFilterSource = _filterCacheSource;
        var previousFilterAllocated = _filterCacheAllocated;
        var lastValidView = (allowLastValidFilter || resumePartialView) && _viewSnapshot?.TryGetNode(root, out _) == true
            && string.Equals(_viewSnapshot.RootPath, snapshot.RootPath, StringComparison.OrdinalIgnoreCase) ? _viewSnapshot : null;
        var cachedFilter = ReferenceEquals(snapshot, _filterCacheSource) && query == _filterCacheQuery && allocated == _filterCacheAllocated ? _filterCacheResult : null;
        var previousFailure = _filterFailure is { } failure && ReferenceEquals(failure.Source, snapshot)
            && failure.Query == query && failure.Allocated == allocated ? failure.Error : null;
        var entered = false;
        var refreshInspector = false;
        try
        {
            await _layoutGate.WaitAsync(cancellation.Token);
            entered = true;
            if (_closing || version != _sceneVersion || operation != _contentOperationVersion) return;
            var scene = await Task.Run(() =>
            {
                ScanSnapshot filtered;
                Exception? filterError = null;
                ScanSnapshot ResolveLastValidView()
                {
                    if (ReferenceEquals(previousFilterSource, snapshot) && previousFilterAllocated == allocated)
                        return lastValidView!;
                    try { return SnapshotFilter.Apply(snapshot, previousQuery ?? "", allocated, cancellation.Token); }
                    catch (Exception exception) when (exception is FormatException or TimeoutException) { return snapshot; }
                }
                try
                {
                    if (previousFailure is not null)
                    {
                        if (lastValidView is null) throw previousFailure;
                        filtered = ResolveLastValidView(); filterError = previousFailure;
                    }
                    else filtered = cachedFilter ?? SnapshotFilter.Apply(snapshot, query, allocated, cancellation.Token);
                }
                catch (Exception exception) when (lastValidView is not null && exception is FormatException or TimeoutException)
                {
                    filtered = ResolveLastValidView(); filterError = exception;
                }
                var realSelectionMissing = highlighted != 0 && !aggregateSelected && !filtered.TryGetNode(highlighted, out _);
                var aggregateFilterChanged = aggregateSelected && filterError is null && previousQuery != query;
                return (Snapshot: filtered, FilterError: filterError, SelectionMissing: realSelectionMissing || aggregateFilterChanged);
            }, cancellation.Token);
            if (_closing || version != _sceneVersion || operation != _contentOperationVersion || !ReferenceEquals(snapshot, _snapshot)) return;
            _viewSnapshot = scene.Snapshot;
            if (scene.SelectionMissing)
            {
                _selection = _viewRoot; _highlightSelection = false; _expandedDirectory = 0;
                _map.ClearHighlight(); _itemList.SelectedIndex = -1;
                UpdateCommands();
            }
            if (scene.FilterError is null)
            {
                _filterFailure = null;
                _filterCacheSource = snapshot; _filterCacheResult = scene.Snapshot; _filterCacheQuery = query; _filterCacheAllocated = allocated;
                if (_lastError is "无法生成空间图" or "筛选表达式无效，请检查正则和引号" or "筛选耗时过长，请简化正则表达式") _lastError = null;
                _filterResult.Text = query.Length > 0 ? "筛选后 " + Theme.Size(scene.Snapshot.TryGetNode(root, out var filteredRoot) ? allocated ? filteredRoot.AllocatedBytes : filteredRoot.LogicalBytes : 0) : "";
            }
            else
            {
                _filterCacheSource = snapshot; _filterCacheResult = scene.Snapshot; _filterCacheAllocated = allocated;
                _filterFailure = (snapshot, query, allocated, scene.FilterError);
                _filterResult.Text = "";
                ShowError(scene.FilterError is FormatException ? "筛选表达式无效，请检查正则和引号" : "筛选耗时过长，请简化正则表达式", scene.FilterError);
            }
            _map.UseAllocatedBytes = allocated; _map.AnimationsEnabled = _preferences.Animate;
            var options = new TreemapOptions
            {
                MaxDepth = detail, MinimumArea = _smallFileThreshold,
                UseAllocatedBytes = allocated, ShowFreeSpace = free && query.Length == 0,
                ShowUnaccountedSpace = free && query.Length == 0, Padding = 3, HeaderHeight = 24,
                ExpandedNodeId = scene.SelectionMissing ? 0 : selected
            };
            var bounds = new RectD(0, 0, width, height);
            _ = RefreshInspectorListAsync();
            if (!await LoadProgressiveSceneAsync(snapshot, scene.Snapshot, root, bounds, options,
                navigation, version, operation, cancellation.Token)
                || !IsCurrentScene(snapshot, version, operation, cancellation.Token)) return;
            if (highlighted != 0 && _highlightSelection && !scene.Snapshot.TryGetNode(highlighted, out _)
                && !_map.Targets.Any(tile => tile.NodeId == highlighted && tile.SyntheticKind == SyntheticKind.SmallItems))
            {
                _selection = _viewRoot; _highlightSelection = false; _expandedDirectory = 0;
                _map.ClearHighlight(); _itemList.SelectedIndex = -1;
                if (selected != 0 && !scene.SelectionMissing
                    && !await LoadProgressiveSceneAsync(snapshot, scene.Snapshot, root, bounds, options with { ExpandedNodeId = 0 },
                        false, version, operation, cancellation.Token)) return;
            }
            if (!IsCurrentScene(snapshot, version, operation, cancellation.Token)) return;
            _map.SelectedId = _highlightSelection ? _selection : 0;
            UpdateSelection(); UpdateCommands(); UpdateStatus();
            _emptyState.Visibility = _map.VisibleTileCount == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_map.VisibleTileCount == 0)
            {
                if (query.Length > 0) SetEmptyText("没有匹配的项目", "调整名称、扩展名或大小条件后重试");
                else if (snapshot.Stats.Phase is ScanPhase.Starting or ScanPhase.Scanning) SetEmptyText("正在分析磁盘", "结果将在扫描过程中逐步显示");
                else SetEmptyText("此目录没有可显示的文件", "空文件和空文件夹可在右侧列表查看");
            }
            refreshInspector = true;
        }
        catch (OperationCanceledException) { }
        catch (FormatException exception) { if (version == _sceneVersion) { _filterFailure = (snapshot, query, allocated, exception); _filterResult.Text = ""; ShowError("筛选表达式无效，请检查正则和引号", exception); } }
        catch (TimeoutException exception) { if (version == _sceneVersion) { _filterFailure = (snapshot, query, allocated, exception); _filterResult.Text = ""; ShowError("筛选耗时过长，请简化正则表达式", exception); } }
        catch (Exception exception) { if (version == _sceneVersion) ShowError("无法生成空间图", exception); }
        finally
        {
            if (entered) _layoutGate.Release();
            if (ReferenceEquals(_sceneCancellation, cancellation)) _sceneCancellation = null;
            cancellation.Dispose();
        }
        if (refreshInspector && !_closing && version == _sceneVersion) _ = RefreshInspectorListAsync();
    }

    private void Navigate(ulong id, bool addHistory = true)
    {
        if (_snapshot is null || !_snapshot.TryGetNode(id, out var node) || !node.IsDirectory || node.IsSynthetic) return;
        if (!_restoringDeletedView) CancelViewRestoration();
        if (id == _viewRoot) { ClearAnalysisHighlight(); return; }
        _map.ClearHighlight();
        _viewRoot = id; _selection = id; _expandedDirectory = 0; _highlightSelection = false; _map.SelectedId = 0;
        if (addHistory)
        {
            if (_historyIndex + 1 < _history.Count) _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
            _history.Add(id); _historyIndex = _history.Count - 1;
        }
        UpdateBreadcrumbs(); UpdateSelection(); UpdateCommands(); _ = RebuildSceneAsync(true);
    }

    private void GoParent()
    {
        if (_snapshot is not null && _snapshot.TryGetNode(_viewRoot, out var node) && _viewRoot != _snapshot.RootId) Navigate(node.ParentId);
    }

    private void GoHistory(int direction)
    {
        var target = _historyIndex + direction;
        while (target >= 0 && target < _history.Count)
        {
            var id = _history[target];
            if (_snapshot?.TryGetNode(id, out _) == true) { _historyIndex = target; Navigate(id, false); UpdateCommands(); return; }
            target += direction;
        }
    }

    private void UpdateBreadcrumbs()
    {
        _breadcrumbs.Children.Clear();
        if (_snapshot is null) { _breadcrumbs.Children.Add(Theme.Text("选择分析位置", 12, Theme.Secondary)); return; }
        var nodes = new List<DiskNode>();
        var id = _viewRoot;
        for (var i = 0; i < 128 && _snapshot.TryGetNode(id, out var node); i++)
        {
            nodes.Add(node); if (id == _snapshot.RootId) break; id = node.ParentId;
        }
        nodes.Reverse();
        if (nodes.Count > 5) { var first = nodes[0]; nodes = [first, ..nodes.TakeLast(4)]; }
        foreach (var node in nodes)
        {
            if (_breadcrumbs.Children.Count > 0) _breadcrumbs.Children.Add(Theme.Text("/", 13, Theme.Secondary));
            var button = new Button
            {
                Content = Theme.Text(node.Id == _snapshot.RootId ? _snapshot.RootPath.TrimEnd('\\') : node.Name, 12, node.Id == _viewRoot ? Theme.Ink : Theme.Secondary, node.Id == _viewRoot),
                Padding = new Thickness(7, 5, 7, 5), Background = Theme.Brush(Windows.UI.Color.FromArgb(0, 0, 0, 0)), BorderThickness = new Thickness(0), MinHeight = 34
            };
            var target = node.Id; button.Click += (_, _) => Navigate(target); _breadcrumbs.Children.Add(button);
        }
    }

    private void Select(ulong id)
    {
        if (!TryGetAnalysisNode(id, out var node)) return;
        if (id == _viewRoot) { ClearAnalysisHighlight(); return; }
        if (node.SyntheticKind != SyntheticKind.SmallItems && _viewSnapshot is { IsFiltered: true } filtered && !filtered.TryGetNode(id, out _))
        {
            ClearAnalysisHighlight(); return;
        }
        if (!_restoringDeletedView) CancelViewRestoration();
        var previousExpansion = _expandedDirectory;
        if (node.IsDirectory) _expandedDirectory = id;
        else if (_expandedDirectory != 0 && !IsInsideExpandedDirectory(id)) _expandedDirectory = 0;
        _selection = id; _highlightSelection = true; _map.SelectedId = id; UpdateSelection(); UpdateCommands(); _ = RefreshInspectorListAsync();
        if (previousExpansion != _expandedDirectory || _sceneCancellation is not null) _ = RebuildSceneAsync(allowLastValidFilter: true);
    }

    private bool IsInsideExpandedDirectory(ulong id)
    {
        if (_snapshot is null) return false;
        if (_map.TryGetAggregate(id, out var aggregate)) id = aggregate.ParentId;
        for (var remaining = _snapshot.Nodes.Count; remaining > 0 && _snapshot.TryGetNode(id, out var node); remaining--)
        {
            if (id == _expandedDirectory) return true;
            if (id == _snapshot.RootId || node.ParentId == id) break;
            id = node.ParentId;
        }
        return false;
    }

    private bool TryGetAnalysisNode(ulong id, out DiskNode node)
    {
        if (_snapshot?.TryGetNode(id, out node) == true) return true;
        return _map.TryGetAggregate(id, out node);
    }

    private static string AggregateCounts(DiskNode node) => node.DirectoryCount > 0
        ? $"{node.FileCount:N0} 个文件 / {node.DirectoryCount:N0} 个文件夹" : $"{node.FileCount:N0} 个文件";

    private void UpdateSelection()
    {
        if (_snapshot is null || !TryGetAnalysisNode(_selection, out var node))
        {
            _selectionName.Text = "选择文件或文件夹"; _selectionPath.Text = "";
            _selectionMetricLabel.Text = "占用空间"; _selectionAllocated.Text = "—"; _selectionLogical.Text = "—";
            _selectionCounts.Text = ""; _selectionModified.Text = "";
            _folderGuideCard.Visibility = Visibility.Collapsed;
            _fileGuideCard.Visibility = Visibility.Collapsed;
            if (_folderInspectorHost is not null) _folderInspectorHost.Visibility = Visibility.Visible;
            if (_inspectorTabsHost is not null) _inspectorTabsHost.Visibility = Visibility.Visible;
            if (_aggregateInspectorHeader is not null) _aggregateInspectorHeader.Visibility = Visibility.Collapsed;
            if (_fileInspectorHost is not null) _fileInspectorHost.Visibility = Visibility.Collapsed;
            _fileParentDirectoryId = 0;
            return;
        }
        var filtered = _viewSnapshot?.IsFiltered == true;
        if (filtered && node.SyntheticKind != SyntheticKind.SmallItems)
            node = _viewSnapshot?.TryGetNode(_selection, out var filteredNode) == true ? filteredNode
                : node with { LogicalBytes = 0, AllocatedBytes = 0, FileCount = 0, DirectoryCount = 0 };
        _selectionMetricLabel.Text = filtered ? "筛选后占用空间" : "占用空间";
        _selectionName.Text = node.Id == _snapshot.RootId ? _snapshot.RootPath : node.Name;
        _selectionPath.Text = node.SyntheticKind switch
        {
            SyntheticKind.SmallItems => $"面积小于 {_smallFileThreshold} px² 的合并项目，点击下方列表可直接操作，或在设置中调整聚合阈值",
            SyntheticKind.FreeSpace => "当前卷上尚未分配给任何文件的可用剩余空间",
            SyntheticKind.UnaccountedSpace => "卷已用空间与已统计文件总占用之间的差值",
            _ => node.IsSynthetic ? "" : _snapshot.BuildPath(node.Id)
        };
        _selectionAllocated.Text = Theme.Size(node.AllocatedBytes); _selectionLogical.Text = Theme.Size(node.LogicalBytes);
        _selectionCounts.Text = node.IsDirectory ? $"{node.FileCount:N0} 个文件 / {node.DirectoryCount:N0} 个文件夹"
            : node.SyntheticKind == SyntheticKind.SmallItems ? AggregateCounts(node)
            : node.IsSynthetic ? "" : TreemapView.Category(node.Name) + (node.IsReparsePoint ? " / 重解析点" : "");
        _selectionModified.Text = node.ModifiedUtc is { } modified ? $"修改于 {modified.LocalDateTime:yyyy/MM/dd HH:mm}" : "";
        var fullPath = node.IsSynthetic ? "" : _snapshot.BuildPath(node.Id);
        var guide = node.IsSynthetic ? null : SystemItemGuide.Match(node, fullPath);
        if (node.IsDirectory && !node.IsSynthetic && guide is not null)
        {
            _folderGuideTitle.Text = guide.InheritedFrom is not null
                ? $"{guide.Heading} · {guide.Category} (继承自 {guide.InheritedFrom})"
                : $"{guide.Heading} · {guide.Category}";
            _folderGuideBody.Text = $"{guide.Summary}\n{guide.Advice}";
            _folderGuideCard.Visibility = Visibility.Visible;
        }
        else
        {
            _folderGuideCard.Visibility = Visibility.Collapsed;
        }
        UpdateInspectorDetailMode(node, guide);
    }

    private void UpdateInspectorDetailMode(DiskNode node, SystemItemInfo? guide)
    {
        if (_folderInspectorHost is null || _fileInspectorHost is null || _fileInfoRows is null
            || _fileInspectorHeading is null) return;
        var isAggregate = _snapshot is not null && node.SyntheticKind == SyntheticKind.SmallItems;
        var showDetailPanel = _snapshot is not null && !isAggregate && (!node.IsDirectory || node.IsSynthetic);
        _folderInspectorHost.Visibility = showDetailPanel ? Visibility.Collapsed : Visibility.Visible;
        _fileInspectorHost.Visibility = showDetailPanel ? Visibility.Visible : Visibility.Collapsed;
        if (_inspectorTabsHost is not null) _inspectorTabsHost.Visibility = isAggregate ? Visibility.Collapsed : Visibility.Visible;
        if (_aggregateInspectorHeader is not null) _aggregateInspectorHeader.Visibility = isAggregate ? Visibility.Visible : Visibility.Collapsed;
        if (!showDetailPanel || _snapshot is null)
        {
            _fileGuideCard.Visibility = Visibility.Collapsed;
            _fileParentDirectoryId = 0;
            return;
        }
        _fileInfoRows.Children.Clear();
        _fileGuideCard.Visibility = Visibility.Collapsed;
        _fileParentDirectoryId = 0;

        var allocated = _sizeMode.SelectedIndex == 0;
        var nodeBytes = allocated ? node.AllocatedBytes : node.LogicalBytes;
        var source = _viewSnapshot ?? _snapshot;

        if (node.IsSynthetic)
        {
            switch (node.SyntheticKind)
            {
                case SyntheticKind.FreeSpace:
                    _fileInspectorHeading.Text = "// FREE SPACE";
                    if (_snapshot.Stats.CapacityBytes > 0)
                    {
                        AddFileInfoRow("占磁盘容量", $"{(double)nodeBytes / _snapshot.Stats.CapacityBytes:P1}");
                        AddFileInfoRow("卷总容量", Theme.Size(_snapshot.Stats.CapacityBytes));
                        AddFileInfoRow("已用空间", Theme.Size(_snapshot.Stats.UsedBytes));
                    }
                    ShowFileGuideCard("// FREE SPACE · 空闲空间", "此项为虚拟统计区块，表示当前卷上尚未分配给任何文件的剩余可用空间。");
                    break;
                case SyntheticKind.UnaccountedSpace:
                    _fileInspectorHeading.Text = "// SYSTEM & UNACCOUNTED";
                    if (_snapshot.Stats.CapacityBytes > 0)
                    {
                        AddFileInfoRow("占磁盘容量", $"{(double)nodeBytes / _snapshot.Stats.CapacityBytes:P1}");
                        AddFileInfoRow("卷已用空间", Theme.Size(_snapshot.Stats.UsedBytes));
                    }
                    ShowFileGuideCard("// SYSTEM & UNACCOUNTED · 未归属空间", "常见来源包括卷影副本（VSS）、NTFS 保留元数据、硬链接差额、无权读取的目录或扫描期间产生的磁盘写入。");
                    break;
            }
            _openParentFolderButton.Visibility = _fileParentDirectoryId != 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        _fileInspectorHeading.Text = guide?.Heading ?? (node.IsMetadata ? "// SYSTEM METADATA" : "// FILE INFO");
        var extension = Path.GetExtension(node.Name);
        AddFileInfoRow("扩展名", string.IsNullOrEmpty(extension) ? "无扩展名" : extension.ToLowerInvariant());
        AddFileInfoRow("类别", guide?.Category ?? (node.IsMetadata ? "NTFS 元数据" : TreemapView.Category(node.Name)));

        if (source.TryGetNode(node.ParentId, out var parent) && parent.IsDirectory)
        {
            var parentBytes = Math.Max(1, allocated ? parent.AllocatedBytes : parent.LogicalBytes);
            AddFileInfoRow("占所在目录", $"{(double)nodeBytes / parentBytes:P1}");
            var parentLabel = parent.Id == _snapshot.RootId ? _snapshot.RootPath.TrimEnd('\\') : parent.Name;
            AddFileInfoRow("所在目录", parentLabel);
            _fileParentDirectoryId = parent.Id != _viewRoot && !parent.IsSynthetic ? parent.Id : 0;
        }

        if (source.TryGetNode(_viewRoot, out var viewNode) && viewNode.Id != node.ParentId)
        {
            var viewBytes = Math.Max(1, allocated ? viewNode.AllocatedBytes : viewNode.LogicalBytes);
            AddFileInfoRow("占当前视图", $"{(double)nodeBytes / viewBytes:P1}");
        }

        var delta = node.AllocatedBytes - node.LogicalBytes;
        var efficiency = delta == 0 ? "无额外开销"
            : delta > 0 ? $"簇对齐 +{Theme.Size(delta)}"
            : $"压缩/稀疏 -{Theme.Size(-delta)}";
        AddFileInfoRow("空间占用", efficiency);

        if (node.IsReparsePoint) AddFileInfoRow("特性", "重解析点 / 符号链接");
        if (guide is not null)
        {
            var title = guide.InheritedFrom is not null
                ? $"{guide.Heading} · {guide.Category} (继承自 {guide.InheritedFrom})"
                : $"{guide.Heading} · {guide.Category}";
            ShowFileGuideCard(title, $"{guide.Summary}\n{guide.Advice}");
        }
        _openParentFolderButton.Visibility = _fileParentDirectoryId != 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowFileGuideCard(string title, string body)
    {
        _fileGuideTitle.Text = title;
        _fileGuideBody.Text = body;
        _fileGuideCard.Visibility = Visibility.Visible;
    }

    private void AddFileInfoRow(string label, string value)
    {
        if (_fileInfoRows is null) return;
        var row = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(0, 8, 0, 8),
            BorderBrush = Theme.Brush(Windows.UI.Color.FromArgb(255, 52, 54, 57)),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(Theme.Text(label, 11, Theme.Secondary));
        var val = Theme.Text(value, 12, Theme.Ink);
        val.HorizontalAlignment = HorizontalAlignment.Right;
        val.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(val, 1);
        row.Children.Add(val);
        _fileInfoRows.Children.Add(row);
    }

    private Task RefreshInspectorListAsync()
    {
        var source = _viewSnapshot ?? _snapshot;
        if (source is null || _closing) return Task.CompletedTask;
        var selected = _selection;
        var mode = _inspectorMode.SelectedIndex; var allocated = _sizeMode.SelectedIndex == 0;
        var root = source.TryGetNode(selected, out var node) && node.IsDirectory && !node.IsSynthetic ? selected : _viewRoot;
        HashSet<ulong>? excludedIds = null;
        if (_map.TryGetAggregate(selected, out var aggregate) && source.TryGetNode(aggregate.ParentId, out var parent) && parent.IsDirectory)
        {
            root = parent.Id;
            mode = 3;
            excludedIds = [];
            foreach (var tile in _map.Targets)
                if (tile.ParentId == parent.Id && !tile.IsSynthetic) excludedIds.Add(tile.NodeId);
        }
        var operation = _contentOperationVersion;
        if (!_inspectorRefreshTask.IsCompleted && _inspectorRequest is { } pending && ReferenceEquals(pending.Source, source)
            && pending.Root == root && pending.Mode == mode && pending.Allocated == allocated && pending.Operation == operation)
            return _inspectorRefreshTask;
        _inspectorRequest = (source, root, mode, allocated, operation);
        _inspectorRefreshTask = RefreshInspectorListCoreAsync(source, root, mode, allocated, operation, excludedIds);
        return _inspectorRefreshTask;
    }

    private async Task RefreshInspectorListCoreAsync(ScanSnapshot source, ulong root, int mode, bool allocated, long operation,
        HashSet<ulong>? excludedIds = null)
    {
        if (mode != 3 && ReferenceEquals(source, _inspectorCacheSnapshot) && root == _inspectorCacheRoot && mode == _inspectorCacheMode && allocated == _inspectorCacheAllocated)
        {
            _inspectorVersion++; _inspectorCancellation?.Cancel();
            return;
        }
        var version = ++_inspectorVersion;
        var dataset = _snapshot;
        if (_inspectorCacheOperation != operation || _inspectorCacheRoot != root || _inspectorCacheMode != mode
            || _inspectorCacheSnapshot is { } previous && !SameRestorePath(previous.RootPath, source.RootPath))
        {
            _listUpdating = true;
            try { _inspectorRows.Clear(); _itemList.SelectedIndex = -1; _listSummary.Text = ""; _inspectorCacheSnapshot = null; }
            finally { _listUpdating = false; }
        }
        _inspectorCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _inspectorCancellation = cancellation;
        var entered = false;
        try
        {
            await _inspectorGate.WaitAsync(cancellation.Token);
            entered = true;
            if (_closing || version != _inspectorVersion || operation != _contentOperationVersion) return;
            var rows = source.TryGetNode(root, out _)
                ? await Task.Run(() => BuildInspectorRows(source, root, mode, allocated, cancellation.Token, excludedIds), cancellation.Token)
                : (Rows: Array.Empty<InspectorRow>(), Total: 0);
            if (_closing || version != _inspectorVersion || operation != _contentOperationVersion || !ReferenceEquals(dataset, _snapshot)) return;
            _listUpdating = true;
            try { ReconcileInspectorRows(rows.Rows); }
            finally { _listUpdating = false; }
            _inspectorCacheSnapshot = source; _inspectorCacheRoot = root; _inspectorCacheMode = mode; _inspectorCacheAllocated = allocated;
            _inspectorCacheOperation = operation;
            _listSummary.Text = rows.Total > rows.Rows.Length ? $"显示前 {rows.Rows.Length:N0} 项 / 共 {rows.Total:N0} 项" : $"{rows.Total:N0} 项";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { AppLog.Write("Inspector list failed", exception); }
        finally
        {
            if (entered) _inspectorGate.Release();
            if (ReferenceEquals(_inspectorCancellation, cancellation)) _inspectorCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ReconcileInspectorRows(InspectorRow[] rows)
    {
        static bool Same(InspectorRow a, InspectorRow b) => a.Id != 0 ? a.Id == b.Id : b.Id == 0 && a.Name == b.Name;
        for (var index = 0; index < rows.Length; index++)
        {
            if (index < _inspectorRows.Count && Same(_inspectorRows[index], rows[index]))
            {
                if (_inspectorRows[index] != rows[index]) _inspectorRows[index] = rows[index];
                continue;
            }
            var existing = -1;
            for (var next = index + 1; next < _inspectorRows.Count; next++)
                if (Same(_inspectorRows[next], rows[index])) { existing = next; break; }
            if (existing >= 0) { _inspectorRows.Move(existing, index); if (_inspectorRows[index] != rows[index]) _inspectorRows[index] = rows[index]; }
            else _inspectorRows.Insert(index, rows[index]);
        }
        while (_inspectorRows.Count > rows.Length) _inspectorRows.RemoveAt(_inspectorRows.Count - 1);
    }

    private static (InspectorRow[] Rows, int Total) BuildInspectorRows(ScanSnapshot snapshot, ulong root, int mode, bool allocated,
        CancellationToken cancellationToken = default, HashSet<ulong>? excludedIds = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!snapshot.TryGetNode(root, out var directory)) return ([], 0);
        long Size(DiskNode entry) => allocated ? entry.AllocatedBytes : entry.LogicalBytes;
        var priority = Comparer<DiskNode>.Create((a, b) =>
        {
            var order = Size(a).CompareTo(Size(b));
            if (order != 0) return order;
            order = StringComparer.OrdinalIgnoreCase.Compare(b.Name, a.Name);
            return order != 0 ? order : b.Id.CompareTo(a.Id);
        });
        var largest = new PriorityQueue<DiskNode, DiskNode>(priority);
        void KeepLargest(DiskNode item, int limit)
        {
            if (largest.Count < limit) largest.Enqueue(item, item);
            else if (priority.Compare(item, largest.Peek()) > 0) largest.EnqueueDequeue(item, item);
        }
        if (mode is 0 or 3)
        {
            var count = 0;
            long aggregatedTotal = 0;
            foreach (var childId in directory.Children)
            {
                if ((count & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var child = snapshot.GetNode(childId);
                if (child.IsSynthetic) continue;
                if (excludedIds is not null && (excludedIds.Contains(childId) || Size(child) <= 0)) continue;
                count++;
                aggregatedTotal += Size(child);
                KeepLargest(child, 500);
            }
            var total = Math.Max(1, mode == 3 ? aggregatedTotal : Size(directory));
            return (largest.UnorderedItems.Select(item => item.Element).OrderByDescending(Size).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id)
                .Select(item => new InspectorRow(item.Id, item.Name, Theme.Size(Size(item)),
                    item.IsDirectory ? $"{item.FileCount:N0} 个文件 / {(double)Size(item) / total:P1}" : $"{TreemapView.Category(item.Name)} / {(double)Size(item) / total:P1}", item.IsDirectory ? "\uE8B7" : "\uE7C3")).ToArray(), count);
        }
        var stack = new Stack<ulong>(); stack.Push(root);
        var types = new Dictionary<string, (long Bytes, long Count)>(StringComparer.OrdinalIgnoreCase);
        var fileCount = 0;
        var processed = 0;
        while (stack.TryPop(out var id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = snapshot.GetNode(id);
            if (item.IsSynthetic) continue;
            if (item.IsDirectory)
            {
                foreach (var childId in item.Children)
                {
                    if ((processed++ & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var child = snapshot.GetNode(childId);
                    if (child.IsSynthetic) continue;
                    if (child.IsDirectory) stack.Push(child.Id);
                    else ProcessFile(child);
                }
            }
            else ProcessFile(item);
        }
        if (mode == 1)
            return (largest.UnorderedItems.Select(item => item.Element).OrderByDescending(Size).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id)
                .Select(item => new InspectorRow(item.Id, item.Name, Theme.Size(Size(item)), snapshot.BuildPath(item.Id), "\uE7C3")).ToArray(), fileCount);
        return (types.OrderByDescending(pair => pair.Value.Bytes).Take(500).Select(pair => new InspectorRow(0, pair.Key, Theme.Size(pair.Value.Bytes), $"{pair.Value.Count:N0} 个文件", "\uE8A5", pair.Key == "无扩展名" ? null : "*" + pair.Key)).ToArray(), types.Count);

        void ProcessFile(DiskNode item)
        {
            fileCount++;
            var size = Size(item);
            if (mode == 1)
                KeepLargest(item, 200);
            else
            {
                var extension = Path.GetExtension(item.Name).ToLowerInvariant(); if (extension.Length == 0) extension = "无扩展名";
                types.TryGetValue(extension, out var value); types[extension] = (value.Bytes > long.MaxValue - size ? long.MaxValue : value.Bytes + size, value.Count + 1);
            }
        }
    }

    private void UpdateStatistics()
    {
        if (_snapshot is null) return;
        var stats = _snapshot.Stats; var allocated = _sizeMode.SelectedIndex == 0;
        _usedValue.Text = Theme.Size(allocated ? _snapshot.Root.AllocatedBytes : _snapshot.Root.LogicalBytes);
        _freeValue.Text = stats.CapacityBytes > 0 ? Theme.Size(stats.FreeBytes) : "—";
        _filesValue.Text = stats.Files.ToString("N0");
        RefreshProgress();
    }

    private void RefreshProgress()
    {
        if (_closing) return;
        var progress = Volatile.Read(ref _latestProgress);
        var stats = _snapshot?.Stats;
        var phase = progress?.Phase ?? stats?.Phase;
        var mode = progress?.Mode ?? stats?.Mode ?? ScanMode.Unknown;
        var elapsed = progress?.Elapsed ?? stats?.Elapsed ?? TimeSpan.Zero;
        var processed = progress?.ProcessedEntries ?? stats?.ProcessedEntries ?? 0;
        _engineLabel.Text = mode switch { ScanMode.Mft => "MFT / NATIVE", ScanMode.Directory => "DIRECTORY / NATIVE", _ => "READY" };
        _analysisTiming = elapsed.TotalSeconds > 0 ? $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}" + (processed > 0 ? $" / {(processed / elapsed.TotalSeconds):N0} 项/s" : "") : "";
        var running = _scanTask is { IsCompleted: false };
        var fraction = progress?.Fraction;
        _progress.IsIndeterminate = running && !_paused && fraction is null;
        _progress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _progress.Value = running ? (fraction ?? 0) * 100 : phase == ScanPhase.Complete ? 100 : 0;
        if (running && _map.IsScanningVisual)
        {
            var files = progress?.Files ?? 0;
            if (files > 0) _filesValue.Text = files.ToString("N0");
            var label = _paused ? "分析已暂停"
                : phase == ScanPhase.Complete ? "正在构建空间视图"
                : mode == ScanMode.Mft ? "正在读取 MFT 索引" : "正在扫描目录结构";
            _map.UpdateScanningProgress(fraction, files, label);
        }
        UpdateStatus();
    }

    private const long ErrorNoticeDurationMs = 5000;
    private const long InfoNoticeDurationMs = 3500;
    private string? _statusNotice;
    private long _statusNoticeExpiresAt;
    private long _lastErrorExpiresAt;
    private string? _cachedHoverPathText;
    private ulong _cachedHoverPathNode;
    private ScanSnapshot? _cachedHoverPathSnapshot;

    private void UpdateStatus()
    {
        var now = Environment.TickCount64;
        if (_lastError is not null && _lastErrorExpiresAt > 0 && now >= _lastErrorExpiresAt)
        {
            _lastError = null;
            _lastErrorExpiresAt = 0;
        }
        if (_statusNotice is not null && now >= _statusNoticeExpiresAt)
        {
            _statusNotice = null;
            _statusNoticeExpiresAt = 0;
        }
        if (_lastError is not null)
        {
            SetStatusDisplay(_lastError, Theme.Accent);
            return;
        }
        if (_statusNotice is not null)
        {
            SetStatusDisplay(_statusNotice, Theme.Ink);
            return;
        }
        if (_hoveredNode != 0 && _map.TryGetAggregate(_hoveredNode, out var aggregate))
        {
            SetStatusDisplay($"{aggregate.Name} / {AggregateCounts(aggregate)} / {Theme.Size(_sizeMode.SelectedIndex == 0 ? aggregate.AllocatedBytes : aggregate.LogicalBytes)}", Theme.Secondary);
            return;
        }
        if (_hoveredNode != 0 && _snapshot?.TryGetNode(_hoveredNode, out var hovered) == true)
        {
            string hoverText;
            if (hovered.IsSynthetic) hoverText = hovered.Name;
            else if (_cachedHoverPathNode == _hoveredNode && ReferenceEquals(_cachedHoverPathSnapshot, _snapshot) && _cachedHoverPathText is not null)
                hoverText = _cachedHoverPathText;
            else
            {
                hoverText = _snapshot.BuildPath(_hoveredNode);
                _cachedHoverPathNode = _hoveredNode;
                _cachedHoverPathSnapshot = _snapshot;
                _cachedHoverPathText = hoverText;
            }
            SetStatusDisplay(hoverText, Theme.Secondary);
            return;
        }
        var running = _scanTask is { IsCompleted: false };
        string message;
        if (running) message = _paused ? "已暂停 / 仍可浏览扫描结果" : _latestProgress?.Phase == ScanPhase.Complete ? "正在整理结果" : $"正在分析 / {(_latestProgress?.Files ?? 0):N0} 个文件";
        else if (_snapshot is { } snapshot)
        {
            message = snapshot.Stats.IsCancelled ? "分析已停止 / 保留已扫描结果" : snapshot.Stats.IsComplete ? "分析完成" : "正在整理结果";
            if (snapshot.Stats.Skipped > 0) message += $" / {snapshot.Stats.Skipped:N0} 项未能读取";
        }
        else message = "就绪";
        var activeDeletions = ActiveDeletionCount;
        if (activeDeletions > 0) message += $" / 后台删除中 ({activeDeletions})";
        if (_monitorIncomplete) message += " / 实时监视有遗漏，可重新分析";
        else if (_fileMonitor is { IsReady: true }) message += " / 实时监视中";
        else if (_fileMonitor is not null) message += " / 正在启动监视";
        if (_sceneLoading && !_sceneStaged) message += $" / 正在加载空间图 / {_sceneLoadedTiles:N0} 项";
        SetStatusDisplay(message, Theme.Secondary);
    }

    private void SetStatusDisplay(string message, Windows.UI.Color color)
    {
        var text = _analysisTiming.Length > 0 ? message + " / " + _analysisTiming : message;
        if (_status.Text != text) _status.Text = text;
        var brush = Theme.Brush(color);
        if (!ReferenceEquals(_status.Foreground, brush)) _status.Foreground = brush;
    }

    private void SetStatusMessage(string message) => SetStatusDisplay(message, Theme.Secondary);

    private void ShowNotice(string message, long durationMs = InfoNoticeDurationMs)
    {
        _statusNotice = message;
        _statusNoticeExpiresAt = Environment.TickCount64 + durationMs;
        if (_lastError is null) SetStatusDisplay(message, Theme.Ink);
    }

    private void ShowError(string message, Exception? exception = null, bool autoDismiss = true)
    {
        AppLog.Write(message, exception);
        _lastError = message;
        _lastErrorExpiresAt = autoDismiss ? Environment.TickCount64 + ErrorNoticeDurationMs : 0;
        SetStatusDisplay(_lastError, Theme.Accent);
    }

    private void SetEmptyText(string title, string hint)
    {
        if (_emptyState.Child is StackPanel { Children.Count: >= 3 } stack)
        {
            ((TextBlock)stack.Children[1]).Text = title; ((TextBlock)stack.Children[2]).Text = hint;
        }
    }
}
