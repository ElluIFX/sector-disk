using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Sector.App.Controls;
using Sector.Core;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private sealed record InspectorActionTarget(ScanSnapshot Source, ulong Id, string Path, bool IsDirectory, long ContentVersion);
    private enum InspectorAction { Open, Reveal, Copy, Delete }
    private readonly CutButton _openItemButton = new("打开文件", "\uE8A7");
    private readonly CutButton _deleteItemButton = new("删除文件", "\uE74D");
    private Grid? _inspectorActions;
    private bool _inspectorDeletePermanently;

    private Grid BuildInspectorActions()
    {
        if (_inspectorActions is not null) return _inspectorActions;
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        CutButton[] buttons = [_openItemButton, _revealButton, _copyButton, _deleteItemButton];
        for (var index = 0; index < buttons.Length; index++)
        {
            buttons[index].Padding = new Thickness(8, 7, 10, 7);
            Grid.SetRow(buttons[index], index / 2); Grid.SetColumn(buttons[index], index % 2);
            grid.Children.Add(buttons[index]);
        }
        _openItemButton.Click += async (_, _) => await ExecuteInspectorActionAsync(InspectorAction.Open);
        _revealButton.Click += async (_, _) => await ExecuteInspectorActionAsync(InspectorAction.Reveal);
        _copyButton.Click += async (_, _) => await ExecuteInspectorActionAsync(InspectorAction.Copy);
        _deleteItemButton.Click += async (_, _) => await ExecuteInspectorActionAsync(InspectorAction.Delete);
        _root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnInspectorModifierKeyChanged), true);
        _root.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(OnInspectorModifierKeyChanged), true);
        _deleteItemButton.PointerEntered += (_, _) => SetInspectorDeleteModifier(IsInspectorShiftPressed());
        _root.Loaded += (_, _) => SetInspectorDeleteModifier(IsInspectorShiftPressed());
        Activated += (_, e) => SetInspectorDeleteModifier(e.WindowActivationState != WindowActivationState.Deactivated && IsInspectorShiftPressed());
        _inspectorActions = grid;
        return grid;
    }

    private static InspectorActionTarget? CaptureInspectorActionTarget(ScanSnapshot? source, ulong id, long version)
        => source?.TryGetNode(id, out var node) == true && !node.IsSynthetic
            ? new(source, id, source.BuildPath(id), node.IsDirectory, version) : null;

    private bool IsInspectorActionTargetCurrent(InspectorActionTarget target)
        => IsCurrentOperation(target.ContentVersion) && _snapshot?.TryGetNode(target.Id, out var node) == true
            && !node.IsSynthetic && node.IsDirectory == target.IsDirectory
            && string.Equals(_snapshot.BuildPath(target.Id), target.Path, StringComparison.OrdinalIgnoreCase);

    private bool CanDeleteInspectorTarget(InspectorActionTarget target)
        => !IsPathBeingDeleted(target.Path) && target.Id != target.Source.RootId && !target.Source.GetNode(target.Id).IsMetadata && !IsVolumePath(target.Path);

    private static bool IsInspectorShiftPressed() => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnInspectorModifierKeyChanged(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Shift or Windows.System.VirtualKey.LeftShift or Windows.System.VirtualKey.RightShift)
            SetInspectorDeleteModifier(IsInspectorShiftPressed());
    }

    private void SetInspectorDeleteModifier(bool pressed)
    {
        if (_closing) return;
        _inspectorDeletePermanently = pressed;
        UpdateInspectorActions();
    }

    private void UpdateInspectorActions()
    {
        var target = CaptureInspectorActionTarget(_snapshot, _selection, _contentOperationVersion);
        var valid = !_closing && target is not null;
        var directory = target?.IsDirectory == true;
        _openItemButton.Label = directory ? "进入文件夹" : "打开文件";
        _revealButton.Label = directory ? "定位文件夹" : "定位文件";
        _deleteItemButton.Label = _inspectorDeletePermanently ? "永久删除" : directory ? "删除文件夹" : "删除文件";
        _deleteItemButton.Danger = _inspectorDeletePermanently;
        _openItemButton.IsEnabled = valid && (!directory || target!.Id != _viewRoot);
        _revealButton.IsEnabled = valid; _copyButton.IsEnabled = valid;
        _deleteItemButton.IsEnabled = valid && CanDeleteInspectorTarget(target!);
    }

    private async Task ExecuteInspectorActionAsync(InspectorAction action)
    {
        if (_closing) return;
        var permanent = action == InspectorAction.Delete && IsInspectorShiftPressed();
        if (action == InspectorAction.Delete) SetInspectorDeleteModifier(permanent);
        try
        {
            var target = CaptureInspectorActionTarget(_snapshot, _selection, _contentOperationVersion);
            if (target is null || action == InspectorAction.Open && target.IsDirectory && target.Id == _viewRoot
                || action == InspectorAction.Delete && !CanDeleteInspectorTarget(target)) return;
            if (_closing) return;
            switch (action)
            {
                case InspectorAction.Open:
                    if (target.IsDirectory) { if (IsInspectorActionTargetCurrent(target)) Navigate(target.Id); }
                    else await OpenFileAsync(target.Path, false);
                    break;
                case InspectorAction.Reveal:
                    ShellAccess.Reveal(target.Path, target.IsDirectory);
                    break;
                case InspectorAction.Copy:
                    ShellAccess.CopyTextToClipboard(target.Path, Handle);
                    ShowNotice("已复制路径");
                    break;
                case InspectorAction.Delete:
                    var deletion = DeleteItemAsync(target.Source, target.Id, target.Path, permanent, target.ContentVersion, _deleteItemButton, null);
                    UpdateInspectorActions();
                    try { await deletion; }
                    finally { if (!_closing) UpdateInspectorActions(); }
                    break;
            }
        }
        catch (Exception exception)
        {
            if (!_closing) ShowError(action switch
            {
                InspectorAction.Open => "无法打开此项目",
                InspectorAction.Reveal => "无法定位文件",
                InspectorAction.Copy => "无法复制路径",
                _ => "无法删除此项目"
            }, exception);
        }
    }
}
