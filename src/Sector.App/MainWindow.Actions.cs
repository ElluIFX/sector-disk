using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sector.App.Controls;
using Sector.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private async Task ChooseFolderAsync()
    {
        try
        {
            var path = ShellAccess.PickFolder(Handle);
            if (path is not null) await StartScanAsync(path);
        }
        catch (Exception exception) { ShowError("无法打开文件夹", exception); }
    }

    private async Task ImportAsync()
    {
        if (_closing) return;
        long version = 0;
        try
        {
            var path = ShellAccess.OpenSnapshot(Handle);
            if (path is null) return;
            var operation = BeginContentOperation();
            version = operation.Version;
            await _contentGate.WaitAsync(operation.Token);
            try
            {
                if (!IsCurrentOperation(operation.Version)) return;
                await RetireScanAsync();
                if (!IsCurrentOperation(operation.Version)) return;
            }
            finally { _contentGate.Release(); }
            SetStatusMessage("正在打开快照");
            var snapshot = await SnapshotStore.ImportAsync(path, operation.Token);
            if (!IsCurrentOperation(operation.Version)) return;
            InvalidateSceneWork();
            _map.SetScanningVisual(false);
            _viewSnapshot = null;
            _history.Clear(); _historyIndex = -1; _viewRoot = 0; _selection = 0; _expandedDirectory = 0; _latestProgress = null; _filter.Text = ""; _lastError = null; _highlightSelection = false;
            AcceptSnapshot(snapshot); ShowNotice("已打开快照 / " + Path.GetFileName(path));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (version == 0 || IsCurrentOperation(version)) ShowError("无法打开快照", exception); }
        finally { if (version != 0 && IsCurrentOperation(version)) { _scanButton.IsEnabled = true; UpdateCommands(); } }
    }

    private void ShowExportMenu()
    {
        var menu = new MenuFlyout();
        AddMenu(menu, "分析快照 (.sector)", async () => await ExportAsync("snapshot"));
        AddMenu(menu, "当前空间图 (.png)", async () => await ExportAsync("png"));
        AddMenu(menu, "当前目录清单 (.csv)", async () => await ExportAsync("csv"));
        menu.ShowAt(_exportButton);
    }

    private async Task ExportAsync(string kind)
    {
        var snapshot = _snapshot; var view = _viewSnapshot ?? snapshot;
        if (snapshot is null || view is null) return;
        if (kind == "png")
        {
            ClearAnalysisHighlight();
            await _highlightResetTask;
        }
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var extension = kind == "snapshot" ? "sector" : kind;
            var description = kind switch { "snapshot" => "Sector 分析快照", "png" => "PNG 图像", _ => "CSV 清单" };
            var path = ShellAccess.SaveFile(Handle, "导出" + description, $"Sector-{stamp}.{extension}", description, "*." + extension);
            if (path is null) return;
            if (kind == "snapshot") await Task.Run(() => SnapshotStore.ExportAsync(snapshot, path));
            else if (kind == "png")
            {
                await RebuildSceneAsync(allowLastValidFilter: true);
                await _map.ExportPngAsync(path);
            }
            else
            {
                var root = _viewRoot; var allocated = _sizeMode.SelectedIndex == 0;
                await Task.Run(async () =>
                {
                    await using var writer = new StreamWriter(path, false, new UTF8Encoding(true));
                    await writer.WriteLineAsync("名称,路径,类型,占用字节,文件大小字节,文件数量,文件夹数量");
                    var children = view.TryGetNode(root, out var rootNode) ? rootNode.Children : [];
                    foreach (var item in children.Select(view.GetNode).Where(item => !item.IsSynthetic).OrderByDescending(item => allocated ? item.AllocatedBytes : item.LogicalBytes))
                        await writer.WriteLineAsync($"{Csv(item.Name)},{Csv(view.BuildPath(item.Id))},{(item.IsDirectory ? "文件夹" : "文件")},{item.AllocatedBytes},{item.LogicalBytes},{item.FileCount},{item.DirectoryCount}");
                });
            }
            ShowNotice("已导出 / " + Path.GetFileName(path));
        }
        catch (Exception exception) { ShowError("导出失败", exception); }
    }

    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private void Reveal(ulong id)
    {
        if (_snapshot?.TryGetNode(id, out var node) != true || node.IsSynthetic) return;
        try { ShellAccess.Reveal(_snapshot.BuildPath(id), node.IsDirectory); }
        catch (Exception exception) { ShowError("无法定位文件", exception); }
    }

    private void ShowMapContext(ulong id, Point point)
    {
        if (_snapshot?.TryGetNode(id, out var node) != true || node.IsSynthetic) return;
        ShowItemContext(_snapshot, id, _map, point);
    }

    private void ShowItemContext(ScanSnapshot source, ulong id, UIElement target, Point point)
    {
        if (_closing || !source.TryGetNode(id, out var node) || node.IsSynthetic) return;
        _map.DismissHoverName();
        try
        {
            var anchor = GetMenuScreenAnchor(target, point);
            if (UsesSystemContextMenu(source, id)) _ = ShowSystemMenuAsync(source, source.BuildPath(id), _contentOperationVersion, anchor);
            else BuildMapContext(source, id, target, point, anchor).ShowAt(target, point);
        }
        catch (Exception exception) { ShowError("无法打开文件菜单", exception); }
    }

    private bool UsesSystemContextMenu(ScanSnapshot source, ulong id) => _preferences.UseSystemContextMenu
        && source.TryGetNode(id, out var node) && !node.IsSynthetic;

    private MenuFlyout BuildMapContext(ScanSnapshot source, ulong id, UIElement target, Point point, ScreenPoint anchor)
    {
        var node = source.GetNode(id); var path = source.BuildPath(id); var sourceOperation = _contentOperationVersion;
        var menu = new MenuFlyout();
        if (!node.IsDirectory)
        {
            AddMenu(menu, "用默认方式打开", async () => await OpenFileFromContextAsync(menu, path, false));
            AddMenu(menu, "选择打开方式", async () => await OpenFileFromContextAsync(menu, path, true));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (node.IsDirectory) AddMenu(menu, "进入文件夹", () =>
        {
            if (IsCurrentOperation(sourceOperation) && _snapshot?.TryGetNode(id, out var current) == true
                && current.IsDirectory && string.Equals(_snapshot.BuildPath(id), path, StringComparison.OrdinalIgnoreCase)) Navigate(id);
        });
        AddMenu(menu, "在文件资源管理器中定位", () =>
        {
            try { ShellAccess.Reveal(path, node.IsDirectory); }
            catch (Exception exception) { ShowError("无法定位文件", exception); }
        });
        AddMenu(menu, "复制完整路径", () =>
        {
            if (_closing) return;
            try
            {
                ShellAccess.CopyTextToClipboard(path, Handle);
                ShowNotice("已复制路径");
            }
            catch (Exception exception) { ShowError("无法复制路径", exception); }
        });
        AddMenu(menu, "属性", () =>
        {
            try { ShellAccess.Properties(path, Handle); }
            catch (Exception exception) { ShowError("无法打开属性", exception); }
        });
        if (node.IsDirectory)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            AddMenu(menu, "单独分析此文件夹", async () => await StartScanAsync(path));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var deletable = id != source.RootId && !node.IsMetadata && !IsVolumePath(path) && !IsPathBeingDeleted(path);
        var recycle = new MenuFlyoutItem { Text = "删除到回收站", Icon = Theme.Icon("\uE74D"), IsEnabled = deletable };
        var permanently = new MenuFlyoutItem { Text = "彻底删除", Icon = Theme.Icon("\uE74D"), IsEnabled = deletable, Foreground = Theme.Brush(Windows.UI.Color.FromArgb(255, 236, 129, 121)) };
        recycle.Click += async (_, _) => await DeleteItemAsync(source, id, path, false, sourceOperation, target as FrameworkElement, point);
        permanently.Click += async (_, _) => await DeleteItemAsync(source, id, path, true, sourceOperation, target as FrameworkElement, point);
        menu.Items.Add(recycle); menu.Items.Add(permanently);
        menu.Items.Add(new MenuFlyoutSeparator());
        AddMenu(menu, "系统菜单", async () => await ShowSystemMenuAsync(menu, source, path, sourceOperation, anchor));
        return menu;
    }

    private static bool IsVolumePath(string path) => string.Equals(path.TrimEnd('\\', '/'), Path.GetPathRoot(path)?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private async Task ShowSystemMenuAsync(MenuFlyout menu, ScanSnapshot source, string path, long sourceOperation, ScreenPoint anchor)
    {
        if (_closing) return;
        try
        {
            await HideItemMenuAsync(menu);
            await ShowSystemMenuAsync(source, path, sourceOperation, anchor);
        }
        catch (Exception exception) { ShowError("无法打开系统菜单", exception); }
    }

    private static async Task HideItemMenuAsync(MenuFlyout menu)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<object> handler = (_, _) => closed.TrySetResult();
        menu.Closed += handler;
        try { menu.Hide(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
        finally { menu.Closed -= handler; }
    }

    private async Task ShowSystemMenuAsync(ScanSnapshot source, string path, long sourceOperation, ScreenPoint anchor)
    {
        if (_closing) return;
        try
        {
            var invoked = ShellItemActions.ShowContextMenu(path, Handle, anchor.X, anchor.Y);
            if (invoked) await RefreshAfterShellChangeAsync(source, path, sourceOperation);
        }
        catch (Exception exception) { ShowError("无法打开系统菜单", exception); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X; public int Y; }

    private ScreenPoint GetMenuScreenAnchor(UIElement target, Point point)
    {
        var clientPoint = target.TransformToVisual(_root).TransformPoint(point);
        var scale = _root.XamlRoot?.RasterizationScale ?? NativeDpi.GetDpiForWindow(Handle) / 96d;
        var anchor = new ScreenPoint { X = (int)Math.Round(clientPoint.X * scale), Y = (int)Math.Round(clientPoint.Y * scale) };
        if (!ClientToScreen(Handle, ref anchor)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return anchor;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref ScreenPoint point);

    private static void AddMenu(MenuFlyout menu, string label, Action action)
    {
        var item = new MenuFlyoutItem { Text = label }; item.Click += (_, _) => action(); menu.Items.Add(item);
    }

    private async Task ShowSettingsAsync()
    {
        var stack = new StackPanel { Spacing = 18, MinWidth = 400, MaxWidth = 470 };
        var performance = Theme.Heading("ANALYSIS", "分析"); stack.Children.Add(performance);
        var mft = new CheckBox { Content = "优先使用 MFT 加速（NTFS 磁盘）", IsChecked = _preferences.PreferMft };
        stack.Children.Add(mft);
        var monitorChanges = new CheckBox { Name = "MonitorChanges", Content = "实时监视文件变化", IsChecked = _preferences.MonitorChanges };
        stack.Children.Add(monitorChanges);
        var permission = new StackPanel { Spacing = 9 };
        var description = Theme.Text(ShellAccess.IsAdministrator ? "已具备 MFT 读取权限" : "以管理员权限运行后，可直接读取 MFT", 12, Theme.Secondary); description.TextWrapping = TextWrapping.Wrap; permission.Children.Add(description);
        var elevate = new CutButton("以管理员权限重新启动", "\uEA18") { Visibility = ShellAccess.IsAdministrator ? Visibility.Collapsed : Visibility.Visible };
        permission.Children.Add(elevate); stack.Children.Add(permission);
        stack.Children.Add(Theme.Divider());
        var workers = new Slider { Name = "AnalysisWorkers", Minimum = 1, Maximum = 16, StepFrequency = 1, Value = Math.Clamp(_preferences.Workers, 1, 16), IsThumbToolTipEnabled = false };
        var workersLabel = Theme.Text($"并行线程上限 / {(int)workers.Value}", 13); workers.ValueChanged += (_, _) => workersLabel.Text = $"并行线程上限 / {(int)workers.Value}";
        var workerGroup = new StackPanel { Spacing = 5 }; workerGroup.Children.Add(workersLabel); workerGroup.Children.Add(workers); stack.Children.Add(workerGroup);
        stack.Children.Add(Theme.Divider()); stack.Children.Add(Theme.Heading("APPEARANCE", "界面"));
        var schemeRow = new Grid { ColumnSpacing = 20 };
        schemeRow.ColumnDefinitions.Add(new ColumnDefinition()); schemeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        schemeRow.Children.Add(Theme.Text("分析区配色", 13));
        var schemes = new ComboBox { Name = "AnalysisColorScheme", Width = 244, MinHeight = 36 };
        foreach (var scheme in TreemapColorSchemes.Presets)
        {
            var face = new Grid { ColumnSpacing = 16, MinWidth = 194 };
            face.ColumnDefinitions.Add(new ColumnDefinition()); face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            face.Children.Add(Theme.Text(scheme.Name, 13));
            var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            foreach (var extension in new[] { ".pdf", ".png", ".mp4", ".flac", ".zip", ".exe" })
            {
                var node = new DiskNode(0, 0, extension, 0, 0, false, [], 0, 0, null);
                swatches.Children.Add(new Border { Width = 10, Height = 14, Background = Theme.Brush(TreemapView.TileColor(node, 1, scheme.Id)) });
            }
            Grid.SetColumn(swatches, 1); face.Children.Add(swatches);
            var item = new ComboBoxItem { Content = face, Tag = scheme.Id }; schemes.Items.Add(item);
            if (scheme.Id == _preferences.ColorScheme) schemes.SelectedItem = item;
        }
        if (schemes.SelectedIndex < 0) schemes.SelectedIndex = 0;
        schemes.SelectionChanged += (_, _) => { if (schemes.SelectedItem is ComboBoxItem { Tag: string id }) ApplyColorScheme(id); };
        Theme.Name(schemes, "分析区配色"); Grid.SetColumn(schemes, 1); schemeRow.Children.Add(schemes); stack.Children.Add(schemeRow);
        var dimmingRow = new Grid { ColumnSpacing = 20 };
        dimmingRow.ColumnDefinitions.Add(new ColumnDefinition()); dimmingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dimmingRow.Children.Add(Theme.Text("层级暗化", 13));
        var dimming = new ComboBox { Name = "DepthDimming", Width = 244, MinHeight = 36 };
        foreach (var label in new[] { "低", "中", "高" }) dimming.Items.Add(label);
        dimming.SelectedIndex = Math.Clamp(_preferences.DepthDimming, 0, 2);
        dimming.SelectionChanged += (_, _) => { if (dimming.SelectedIndex >= 0) _map.DepthDimming = dimming.SelectedIndex; };
        Theme.Name(dimming, "层级暗化"); Grid.SetColumn(dimming, 1); dimmingRow.Children.Add(dimming); stack.Children.Add(dimmingRow);
        var boldFolderTitles = new CheckBox { Name = "BoldFolderTitles", Content = "文件夹标题加粗", IsChecked = _preferences.BoldFolderTitles, MinHeight = 36 };
        boldFolderTitles.Checked += (_, _) => _map.BoldFolderTitles = true;
        boldFolderTitles.Unchecked += (_, _) => _map.BoldFolderTitles = false;
        stack.Children.Add(boldFolderTitles);
        var hoverNames = new CheckBox { Name = "ShowHoverNames", Content = "悬浮显示文件名", IsChecked = _preferences.ShowHoverNames, MinHeight = 36 };
        hoverNames.Checked += (_, _) => _map.ShowHoverNames = true;
        hoverNames.Unchecked += (_, _) => _map.ShowHoverNames = false;
        stack.Children.Add(hoverNames);
        var animate = new CheckBox { Name = "Animate", Content = "缩放与结果更新动画", IsChecked = _preferences.Animate }; stack.Children.Add(animate);
        var animationRow = new Grid { ColumnSpacing = 20 };
        animationRow.ColumnDefinitions.Add(new ColumnDefinition()); animationRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        animationRow.Children.Add(Theme.Text("动画速度", 13));
        var animationSpeed = new ComboBox { Name = "AnimationSpeed", Width = 244, MinHeight = 36, IsEnabled = animate.IsChecked == true };
        foreach (var label in new[] { "慢", "标准", "快" }) animationSpeed.Items.Add(label);
        animationSpeed.SelectedIndex = Math.Clamp(_preferences.AnimationSpeed, 0, 2);
        animationSpeed.SelectionChanged += (_, _) => { if (animate.IsChecked == true && animationSpeed.SelectedIndex >= 0) _map.AnimationSpeed = animationSpeed.SelectedIndex; };
        animate.Checked += (_, _) => { animationSpeed.IsEnabled = true; _map.AnimationSpeed = animationSpeed.SelectedIndex; };
        animate.Unchecked += (_, _) => animationSpeed.IsEnabled = false;
        Theme.Name(animationSpeed, "动画速度"); Grid.SetColumn(animationSpeed, 1); animationRow.Children.Add(animationSpeed); stack.Children.Add(animationRow);
        var hoverStyleRow = new Grid { ColumnSpacing = 20 };
        hoverStyleRow.ColumnDefinitions.Add(new ColumnDefinition()); hoverStyleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hoverStyleRow.Children.Add(Theme.Text("悬停框动画", 13));
        var hoverStyle = new ComboBox { Name = "HoverHighlightStyle", Width = 244, MinHeight = 36 };
        foreach (var label in new[] { "无动画", "淡入淡出", "跟随" }) hoverStyle.Items.Add(label);
        hoverStyle.SelectedIndex = Math.Clamp(_preferences.HoverHighlightStyle, 0, 2);
        hoverStyle.SelectionChanged += (_, _) => { if (hoverStyle.SelectedIndex >= 0) _map.HoverHighlightStyle = hoverStyle.SelectedIndex; };
        Theme.Name(hoverStyle, "悬停框动画"); Grid.SetColumn(hoverStyle, 1); hoverStyleRow.Children.Add(hoverStyle); stack.Children.Add(hoverStyleRow);
        var threshold = new Slider { Name = "SmallFileThreshold", Minimum = 12, Maximum = 160, StepFrequency = 4, Value = Math.Clamp(_preferences.SmallFileThreshold, 12, 160), IsThumbToolTipEnabled = false };
        var thresholdLabel = Theme.Text($"小文件聚合阈值 / {(int)threshold.Value} px²", 13);
        threshold.ValueChanged += (_, _) =>
        {
            var next = (int)threshold.Value;
            thresholdLabel.Text = $"小文件聚合阈值 / {next} px²";
            _smallFileThreshold = next;
            _ = RebuildSceneAsync(allowLastValidFilter: true);
        };
        var thresholdGroup = new StackPanel { Spacing = 5 }; thresholdGroup.Children.Add(thresholdLabel); thresholdGroup.Children.Add(threshold); stack.Children.Add(thresholdGroup);
        stack.Children.Add(Theme.Divider()); stack.Children.Add(Theme.Heading("INTERACTION", "交互"));
        var systemContextMenu = new CheckBox { Name = "UseSystemContextMenu", Content = "右键使用系统菜单", IsChecked = _preferences.UseSystemContextMenu };
        var openFilesOnDoubleClick = new CheckBox { Name = "OpenFilesOnDoubleClick", Content = "双击文件使用默认方式打开", IsChecked = _preferences.OpenFilesOnDoubleClick };
        stack.Children.Add(systemContextMenu); stack.Children.Add(openFilesOnDoubleClick);
        stack.Children.Add(Theme.Divider()); stack.Children.Add(BuildAboutSection());
        var settingsContent = new ScrollViewer { Name = "SettingsScroll", Content = stack, Padding = new Thickness(0, 0, 24, 0), MaxHeight = Math.Max(220, _root.ActualHeight - 210), HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var dialog = new ContentDialog { XamlRoot = _root.XamlRoot, RequestedTheme = ElementTheme.Dark, Title = "设置", Content = settingsContent, PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        elevate.Click += async (_, _) =>
        {
            dialog.Hide();
            await TryElevateForScanAsync(_snapshot?.RootPath ?? CurrentPath, true);
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            var thresholdChanged = _smallFileThreshold != _preferences.SmallFileThreshold;
            _smallFileThreshold = _preferences.SmallFileThreshold;
            ApplyColorScheme(_preferences.ColorScheme); ApplyHoverPreferences(); ApplyAppearancePreferences();
            if (thresholdChanged) _ = RebuildSceneAsync(allowLastValidFilter: true);
            return;
        }
        _preferences.PreferMft = mft.IsChecked == true; _preferences.Workers = (int)workers.Value;
        _preferences.SmallFileThreshold = Math.Clamp((int)threshold.Value, 12, 160);
        _smallFileThreshold = _preferences.SmallFileThreshold;
        _preferences.MonitorChanges = monitorChanges.IsChecked == true;
        _preferences.ColorScheme = schemes.SelectedItem is ComboBoxItem { Tag: string selectedScheme } ? selectedScheme : "mineral";
        ApplyColorScheme(_preferences.ColorScheme);
        _preferences.Animate = animate.IsChecked == true; _map.AnimationsEnabled = _preferences.Animate;
        _preferences.AnimationSpeed = Math.Clamp(animationSpeed.SelectedIndex, 0, 2);
        _preferences.HoverHighlightStyle = Math.Clamp(hoverStyle.SelectedIndex, 0, 2);
        _preferences.ShowHoverNames = hoverNames.IsChecked == true; ApplyHoverPreferences();
        _preferences.BoldFolderTitles = boldFolderTitles.IsChecked == true;
        _preferences.DepthDimming = Math.Clamp(dimming.SelectedIndex, 0, 2); ApplyAppearancePreferences();
        _preferences.UseSystemContextMenu = systemContextMenu.IsChecked == true;
        _preferences.OpenFilesOnDoubleClick = openFilesOnDoubleClick.IsChecked == true;
        SavePreferences();
        ApplyMonitoringPreferences();
    }
}
