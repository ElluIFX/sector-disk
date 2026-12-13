using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Sector.App.Controls;
using Sector.Core;
using Windows.Foundation;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private readonly record struct DeletedViewTarget(ulong Id, string Name, int PathLength);
    private sealed record DeletedViewRestore(string RootPath, string ViewPath, DeletedViewTarget[] Ancestors, bool UseMftIds);
    private readonly record struct DeletedViewResolution(ulong NodeId, bool ReachedTarget, int Depth);

    private DeletedViewRestore? _pendingDeletedViewRestore;
    private CancellationTokenSource? _deletedViewRestoreCancellation;
    private Task? _deletedViewRestoreTask;
    private long _deletedViewRestoreGeneration;
    private bool _restoringDeletedView;
    private bool _confirmingDeleteDialog;
    private readonly HashSet<string> _activeDeletePaths = new(StringComparer.OrdinalIgnoreCase);

    private int ActiveDeletionCount => _activeDeletePaths.Count;

    private static string NormalizeDeletePath(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private bool IsPathBeingDeleted(string path) => _activeDeletePaths.Contains(NormalizeDeletePath(path));

    private async Task DeleteItemAsync(ScanSnapshot source, ulong id, string capturedPath, bool permanent,
        long? capturedOperation = null, FrameworkElement? anchorElement = null, Point? anchorPoint = null)
    {
        if (_closing || _confirmingDeleteDialog || (capturedOperation is null && !ReferenceEquals(source, _snapshot))) return;
        var operation = capturedOperation ?? _contentOperationVersion;
        if (!IsDeletionDatasetCurrent(source, operation)) return;
        if (!IsDeletionTargetCurrent(source, id, capturedPath)) return;
        var relative = Path.GetRelativePath(source.RootPath, capturedPath);
        if (relative is "." or ".." || relative.StartsWith("..\\", StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return;
        var normalized = NormalizeDeletePath(capturedPath);
        if (_activeDeletePaths.Contains(normalized)) return;

        var node = source.GetNode(id);
        var confirmed = await ConfirmDeleteFlyoutAsync(node, capturedPath, permanent, anchorElement ?? _deleteItemButton, anchorPoint);
        if (!confirmed || _closing) return;
        if (!IsDeletionDatasetCurrent(source, operation) || _snapshot is not { } current
            || !IsDeletionTargetCurrent(current, id, capturedPath)) return;
        if (!_activeDeletePaths.Add(normalized)) return;

        CancelViewRestoration();
        UpdateCommands();
        UpdateStatus();
        DetachedDeleteHandle handle;
        try
        {
            handle = ShellItemActions.StartDetachedDelete(capturedPath, permanent);
        }
        catch (Exception exception)
        {
            _activeDeletePaths.Remove(normalized);
            if (!_closing)
            {
                UpdateCommands();
                ShowError("无法启动后台删除", exception);
            }
            return;
        }
        var displayName = Path.GetFileName(normalized);
        ShowNotice($"已转入后台删除 / {(string.IsNullOrEmpty(displayName) ? normalized : displayName)}");
        _ = ObserveDetachedDeletionAsync(handle, source, normalized, capturedPath, displayName, operation);
    }

    private async Task<bool> ConfirmDeleteFlyoutAsync(DiskNode node, string path, bool permanent,
        FrameworkElement anchorElement, Point? anchorPoint)
    {
        if (_closing || _root.XamlRoot is null) return false;
        _confirmingDeleteDialog = true;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var stack = new StackPanel { Spacing = 10, Width = 310 };
            var header = new StackPanel { Spacing = 2 };
            header.Children.Add(Theme.Label(permanent ? "// PERMANENT DELETE" : "// RECYCLE BIN"));
            header.Children.Add(Theme.Text(
                permanent ? (node.IsDirectory ? "彻底删除文件夹" : "彻底删除文件") : (node.IsDirectory ? "删除文件夹到回收站" : "删除文件到回收站"),
                16, Theme.Ink, bold: true));
            stack.Children.Add(header);

            var warning = Theme.Text(
                permanent ? "此操作不可撤销，项目将直接从磁盘移除。" : "确定要将此项目移至回收站吗？",
                12,
                permanent ? Windows.UI.Color.FromArgb(255, 236, 129, 121) : Theme.Secondary);
            warning.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(warning);

            var card = new Border
            {
                Background = Theme.Brush(Windows.UI.Color.FromArgb(255, 26, 27, 30)),
                BorderBrush = Theme.Brush(permanent ? Windows.UI.Color.FromArgb(180, 178, 78, 74) : Theme.Rule),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8)
            };
            var cardContent = new StackPanel { Spacing = 4 };
            var nameText = Theme.Text(node.Name, 13, Theme.Ink, bold: true);
            nameText.TextWrapping = TextWrapping.Wrap;
            nameText.MaxLines = 2;
            cardContent.Children.Add(nameText);

            var pathText = Theme.Text(path, 11, Theme.Secondary);
            pathText.TextWrapping = TextWrapping.Wrap;
            pathText.MaxLines = 2;
            cardContent.Children.Add(pathText);

            var allocated = _sizeMode.SelectedIndex == 0;
            var sizeLabel = Theme.Size(allocated ? node.AllocatedBytes : node.LogicalBytes);
            var meta = node.IsDirectory
                ? $"{sizeLabel}  /  {node.FileCount:N0} 个文件 / {node.DirectoryCount:N0} 个文件夹"
                : $"{sizeLabel}  /  {TreemapView.Category(node.Name)}";
            cardContent.Children.Add(Theme.Text(meta, 11, Theme.Ink));
            card.Child = cardContent;
            stack.Children.Add(card);

            var actions = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 0) };
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            var confirmButton = new CutButton(permanent ? "彻底删除" : "移至回收站", "\uE74D", highlighted: !permanent)
            {
                Danger = permanent,
                MinHeight = 34,
                Padding = new Thickness(10, 6, 12, 6)
            };
            var cancelButton = new CutButton("取消")
            {
                MinHeight = 34,
                Padding = new Thickness(10, 6, 12, 6)
            };
            Grid.SetColumn(confirmButton, 0);
            Grid.SetColumn(cancelButton, 1);
            actions.Children.Add(confirmButton);
            actions.Children.Add(cancelButton);
            stack.Children.Add(actions);

            var flyout = new Flyout
            {
                Content = stack,
                ShouldConstrainToRootBounds = true,
                Placement = anchorPoint.HasValue ? FlyoutPlacementMode.BottomEdgeAlignedLeft : FlyoutPlacementMode.TopEdgeAlignedRight
            };
            confirmButton.Click += (_, _) => { completion.TrySetResult(true); flyout.Hide(); };
            cancelButton.Click += (_, _) => { completion.TrySetResult(false); flyout.Hide(); };
            flyout.Closed += (_, _) => completion.TrySetResult(false);
            flyout.Opened += (_, _) => (permanent ? cancelButton : confirmButton).Focus(FocusState.Programmatic);

            var options = new FlyoutShowOptions
            {
                Placement = anchorPoint.HasValue ? FlyoutPlacementMode.BottomEdgeAlignedLeft : FlyoutPlacementMode.TopEdgeAlignedRight,
                ShowMode = FlyoutShowMode.Standard
            };
            if (anchorPoint is { } point) options.Position = point;
            flyout.ShowAt(anchorElement, options);
            return await completion.Task;
        }
        catch (Exception exception)
        {
            AppLog.Write("Delete confirmation flyout failed", exception);
            return false;
        }
        finally
        {
            _confirmingDeleteDialog = false;
        }
    }

    private async Task ObserveDetachedDeletionAsync(DetachedDeleteHandle handle, ScanSnapshot source,
        string normalizedPath, string capturedPath, string displayName, long operation)
    {
        using (handle)
        {
            try
            {
                await handle.Process.WaitForExitAsync();
            }
            catch (Exception exception)
            {
                AppLog.Write("Detached delete process observation failed", exception);
            }
            if (_closing) return;
            var outcome = ShellItemActions.TryReadDetachedOutcome(handle.ResultPath);
            _activeDeletePaths.Remove(normalizedPath);
            UpdateCommands();
            var cancellation = _contentOperationCancellation?.Token ?? CancellationToken.None;
            if (IsDeletionDatasetCurrent(source, operation))
            {
                var shouldRefresh = outcome is null || outcome.Completed || outcome.MayHaveChanged;
                if (shouldRefresh)
                {
                    try
                    {
                        await PrepareIncrementalDeletionAsync(operation);
                        if (IsDeletionDatasetCurrent(source, operation))
                            await RefreshIncrementalAsync(FileChangeBatch.FromPaths((string[])[capturedPath, ..(outcome?.RecycledPaths ?? [])]), operation, cancellation);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception refreshError)
                    {
                        AppLog.Write("Could not refresh after detached deletion", refreshError);
                    }
                }
            }
            if (_closing) return;
            if (!string.IsNullOrWhiteSpace(outcome?.ErrorMessage))
                ShowError("无法完成删除", new IOException(outcome.ErrorMessage));
            else if (outcome?.Completed == true)
                ShowNotice($"已完成删除 / {(string.IsNullOrEmpty(displayName) ? normalizedPath : displayName)}");
            else
                UpdateStatus();
        }
    }

    private async Task RefreshAfterShellChangeAsync(ScanSnapshot source, string affectedPath, long? capturedOperation = null)
    {
        if (_closing || (capturedOperation is null && !ReferenceEquals(source, _snapshot))) return;
        var operation = capturedOperation ?? _contentOperationVersion;
        if (!IsDeletionDatasetCurrent(source, operation)) return;
        var cancellation = _contentOperationCancellation?.Token ?? CancellationToken.None;
        try
        {
            await PrepareIncrementalDeletionAsync(operation);
            if (IsDeletionDatasetCurrent(source, operation))
                await RefreshIncrementalAsync(FileChangeBatch.FromPaths((string[])[affectedPath], recursive: false), operation, cancellation);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (IsDeletionDatasetCurrent(source, operation)) ShowError("无法刷新分析结果", exception);
        }
    }

    private bool IsDeletionDatasetCurrent(ScanSnapshot source, long operation) => IsCurrentOperation(operation)
        && _snapshot is { } current && SameRestorePath(current.RootPath, source.RootPath);

    private static bool IsDeletionTargetCurrent(ScanSnapshot current, ulong id, string capturedPath)
        => current.TryGetNode(id, out var node) && !node.IsSynthetic && !node.IsMetadata && id != current.RootId
            && SameRestorePath(current.BuildPath(id), capturedPath);

    private void CancelViewRestoration()
    {
        _deletedViewRestoreGeneration++;
        _pendingDeletedViewRestore = null;
        _deletedViewRestoreCancellation?.Cancel();
        _deletedViewRestoreCancellation = null;
    }

    private void TryRestoreViewAfterSnapshot(ScanSnapshot snapshot)
    {
        if (_closing || _pendingDeletedViewRestore is not { } restore) return;
        _deletedViewRestoreCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _deletedViewRestoreCancellation = cancellation;
        _deletedViewRestoreTask = ApplyDeletedViewRestoreAsync(snapshot, restore, _deletedViewRestoreGeneration, cancellation);
    }

    private async Task ApplyDeletedViewRestoreAsync(ScanSnapshot snapshot, DeletedViewRestore restore, long generation,
        CancellationTokenSource cancellation)
    {
        try
        {
            var resolved = await Task.Run(() => ResolveDeletedView(snapshot, restore, cancellation.Token), cancellation.Token);
            if (_closing || cancellation.IsCancellationRequested || generation != _deletedViewRestoreGeneration
                || !ReferenceEquals(snapshot, _snapshot) || !ReferenceEquals(restore, _pendingDeletedViewRestore)) return;
            if (resolved.NodeId != 0 && _viewRoot != resolved.NodeId)
            {
                _restoringDeletedView = true;
                try
                {
                    Navigate(resolved.NodeId, false);
                    _history.Clear(); _history.Add(snapshot.RootId);
                    if (resolved.NodeId != snapshot.RootId) _history.Add(resolved.NodeId);
                    _historyIndex = _history.Count - 1;
                    UpdateCommands();
                }
                finally { _restoringDeletedView = false; }
            }
            if (resolved.ReachedTarget || snapshot.Stats.Phase is ScanPhase.Complete or ScanPhase.Cancelled or ScanPhase.Failed)
                _pendingDeletedViewRestore = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { AppLog.Write("Could not restore the previous directory view", exception); }
        finally
        {
            if (ReferenceEquals(_deletedViewRestoreCancellation, cancellation)) _deletedViewRestoreCancellation = null;
            cancellation.Dispose();
        }
    }

    private static DeletedViewRestore CaptureDeletedViewRestore(ScanSnapshot snapshot, ulong viewRoot,
        CancellationToken cancellationToken = default)
    {
        if (!snapshot.TryGetNode(viewRoot, out var viewed) || !viewed.IsDirectory || viewed.IsSynthetic) viewRoot = snapshot.RootId;
        var ancestors = new List<DiskNode>();
        var visited = new HashSet<ulong>();
        for (var current = viewRoot; current != snapshot.RootId;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(current) || !snapshot.TryGetNode(current, out var node) || !node.IsDirectory || node.IsSynthetic)
                throw new InvalidDataException("The directory ancestry does not reach the scan root.");
            if (string.IsNullOrEmpty(node.Name) || node.Name is "." or ".." || node.Name.AsSpan().IndexOfAny('\\', '/') >= 0 || Path.IsPathRooted(node.Name))
                throw new InvalidDataException("The directory name is not a single path component.");
            ancestors.Add(node); current = node.ParentId;
        }
        ancestors.Reverse();
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.RootPath));
        var path = new StringBuilder(rootPath);
        var targets = new List<DeletedViewTarget> { new(snapshot.RootId, "", path.Length) };
        foreach (var ancestor in ancestors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (path.Length > 0 && path[^1] is not ('\\' or '/')) path.Append(Path.DirectorySeparatorChar);
            path.Append(ancestor.Name);
            if (path.Length > 32768) throw new PathTooLongException();
            targets.Add(new(ancestor.Id, ancestor.Name, path.Length));
        }
        return new(rootPath, path.ToString(), targets.ToArray(), snapshot.IsVolumeRoot && snapshot.Stats.Mode == ScanMode.Mft);
    }

    private static DeletedViewResolution ResolveDeletedView(ScanSnapshot snapshot, DeletedViewRestore restore,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SameRestorePath(snapshot.RootPath, restore.RootPath)) return default;
        var best = new DeletedViewResolution(snapshot.RootId, restore.Ancestors.Length == 1, 0);
        if (restore.UseMftIds && snapshot.IsVolumeRoot && snapshot.Stats.Mode == ScanMode.Mft)
        {
            for (var depth = restore.Ancestors.Length - 1; depth > 0; depth--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = restore.Ancestors[depth];
                if (!snapshot.TryGetNode(target.Id, out var node) || !node.IsDirectory || node.IsSynthetic
                    || !SameRestorePath(snapshot.BuildPath(node.Id), restore.ViewPath[..target.PathLength])) continue;
                best = new(node.Id, depth == restore.Ancestors.Length - 1, depth);
                if (best.ReachedTarget) return best;
                break;
            }
        }
        var current = snapshot.Root;
        for (var depth = 1; depth < restore.Ancestors.Length; depth++)
        {
            var target = restore.Ancestors[depth];
            DiskNode? match = null;
            var foldedMatches = 0;
            for (var index = 0; index < current.Children.Count; index++)
            {
                if ((index & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!snapshot.TryGetNode(current.Children[index], out var child) || !child.IsDirectory || child.IsSynthetic) continue;
                if (child.Name.Equals(target.Name, StringComparison.Ordinal)) { match = child; foldedMatches = 1; break; }
                if (!child.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase)) continue;
                match = child; foldedMatches++;
            }
            if (match is not { } found || foldedMatches != 1) break;
            current = found;
            if (depth > best.Depth) best = new(found.Id, depth == restore.Ancestors.Length - 1, depth);
        }
        return best;
    }

    private static bool SameRestorePath(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);
}
