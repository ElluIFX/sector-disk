using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Sector.App.Controls;
using Sector.Core;
using Windows.Foundation;

namespace Sector.App;

internal sealed partial class MainWindow : Window
{
    private readonly string[] _arguments;
    private readonly Grid _root = new() { RequestedTheme = ElementTheme.Dark, Background = Theme.Brush(Windows.UI.Color.FromArgb(80, 25, 26, 28)) };
    private readonly TreemapView _map = new();
    private readonly ComboBox _drives = new() { Width = 250, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CutButton _scanButton = new("开始分析", "\uE768", true);
    private readonly CutButton _pauseButton = new("暂停", "\uE769");
    private readonly CutButton _stopButton = new("停止", "\uE71A");
    private readonly CutButton _backButton = new("返回", "\uE72B");
    private readonly CutButton _forwardButton = new("前进", "\uE72A");
    private readonly CutButton _upButton = new("上一级", "\uE74A");
    private readonly CutButton _homeButton = new("根目录", "\uE80F");
    private readonly CutButton _exportButton = new("导出", "\uE898");
    private readonly TextBlock _usedValue = Theme.Text("—", 29, bold: true);
    private readonly TextBlock _freeValue = Theme.Text("—", 29, bold: true);
    private readonly TextBlock _filesValue = Theme.Text("—", 29, bold: true);
    private readonly TextBlock _status = Theme.Text("就绪", 12, Theme.Secondary);
    private readonly TextBlock _engineLabel = Theme.Label("READY");
    private string _analysisTiming = "";
    private readonly ProgressBar _progress = new() { Height = 2, Minimum = 0, Maximum = 100, Value = 0, IsIndeterminate = false };
    private readonly StackPanel _breadcrumbs = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly FilterTextBox _filter = new() { PlaceholderText = "筛选分析结果", MinHeight = 34, Padding = new Thickness(10, 6, 38, 6), MaxLength = 4096 };
    private readonly Grid _filterHost = new() { Width = 234, Height = 34, VerticalAlignment = VerticalAlignment.Center };
    private readonly CutButton _filterHelp = new("筛选说明", "\uE897");
    private readonly Flyout _filterHelpFlyout = new() { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
    private readonly CheckBox _showFree = new() { Content = "空闲空间", MinWidth = 0, MinHeight = 34, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _sizeMode = new() { Width = 112, MinHeight = 34 };
    private readonly CutButton _detailDecrease = new("减少显示层级", "\uE738");
    private readonly CutButton _detailIncrease = new("增加显示层级", "\uE710");
    private readonly TextBlock _detailValue = Theme.Text("3", 13, bold: true);
    private int _detailLevel = 3;
    private int _smallFileThreshold = 32;
    private readonly List<(Border Swatch, string Extension)> _legendSwatches = [];
    private Grid? _navigationBar;
    private ScrollViewer? _pathScroll;
    private readonly TextBlock _selectionName = Theme.Text("选择文件或文件夹", 20, bold: true);
    private readonly TextBlock _selectionPath = Theme.Text("", 12, Theme.Secondary);
    private readonly TextBlock _selectionAllocated = Theme.Text("—", 22, bold: true);
    private readonly TextBlock _selectionMetricLabel = Theme.Text("占用空间", 11, Theme.Secondary);
    private readonly TextBlock _selectionLogical = Theme.Text("—", 22, bold: true);
    private readonly TextBlock _selectionCounts = Theme.Text("", 12, Theme.Secondary);
    private readonly TextBlock _selectionModified = Theme.Text("", 12, Theme.Secondary);
    private readonly Border _folderGuideCard = new()
    {
        Visibility = Visibility.Collapsed,
        Background = Theme.Brush(Windows.UI.Color.FromArgb(255, 28, 29, 32)),
        BorderBrush = Theme.Brush(Theme.Rule),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(10, 8, 10, 8),
        Margin = new Thickness(0, 4, 0, 0)
    };
    private readonly TextBlock _folderGuideTitle = Theme.Label("");
    private readonly TextBlock _folderGuideBody = Theme.Text("", 11.5, Theme.Secondary);
    private readonly Border _fileGuideCard = new()
    {
        Visibility = Visibility.Collapsed,
        Background = Theme.Brush(Windows.UI.Color.FromArgb(255, 28, 29, 32)),
        BorderBrush = Theme.Brush(Theme.Rule),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(10, 8, 10, 8),
        Margin = new Thickness(0, 4, 0, 0)
    };
    private readonly TextBlock _fileGuideTitle = Theme.Label("");
    private readonly TextBlock _fileGuideBody = Theme.Text("", 11.5, Theme.Secondary);
    private readonly CutButton _revealButton = new("定位文件", "\uED25");
    private readonly CutButton _copyButton = new("复制路径", "\uE8C8");
    private readonly ComboBox _inspectorMode = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 34 };
    private readonly ListView _itemList = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, Padding = new Thickness(0, 0, 24, 0), Background = new SolidColorBrush(Colors.Transparent), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ObservableCollection<InspectorRow> _inspectorRows = [];
    private readonly TextBlock _listSummary = Theme.Text("", 11, Theme.Secondary);
    private readonly Border _inspector = new();
    private readonly Grid _content = new() { ColumnSpacing = 18 };
    private readonly Border _emptyState;
    private readonly DispatcherTimer _filterTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(75) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly AppPreferences _preferences = AppPreferences.Load();
    private ScanSession? _session;
    private Task<ScanSnapshot>? _scanTask;
    private ScanSnapshot? _snapshot;
    private ScanSnapshot? _viewSnapshot;
    private ScanProgress? _latestProgress;
    private readonly List<ulong> _history = [];
    private int _historyIndex = -1;
    private ulong _viewRoot;
    private ulong _selection;
    private bool _highlightSelection;
    private ulong _expandedDirectory;
    private ulong _hoveredNode;
    private ScanSnapshot? _inspectorCacheSnapshot;
    private long _inspectorCacheOperation = -1;
    private Task _inspectorRefreshTask = Task.CompletedTask;
    private (ScanSnapshot Source, ulong Root, int Mode, bool Allocated, long Operation)? _inspectorRequest;
    private ulong _inspectorCacheRoot;
    private int _inspectorCacheMode;
    private bool _inspectorCacheAllocated;
    private ScanSnapshot? _filterCacheSource;
    private ScanSnapshot? _filterCacheResult;
    private string? _filterCacheQuery;
    private bool _filterCacheAllocated;
    private long _sceneVersion;
    private long _inspectorVersion;
    private int _pendingSnapshot;
    private PendingSnapshot? _incomingSnapshot;
    private long _contentOperationVersion;
    private CancellationTokenSource? _contentOperationCancellation;
    private CancellationTokenSource? _inspectorCancellation;
    private CancellationTokenSource? _sceneCancellation;
    private readonly SemaphoreSlim _contentGate = new(1, 1);
    private bool _closing;
    private bool _building;
    private bool _listUpdating;
    private bool _paused;
    private Grid? _statisticsBar;
    private Grid? _toolbarHost;
    private bool _statisticsStacked;
    private Grid? _titleDragRegion;
    private readonly CutButton _folderButton = new("选择文件夹", "\uE8B7");
    private readonly CutButton _importButton = new("打开快照", "\uE896");
    private readonly CutButton _settingsButton = new("设置", "\uE713");
    private readonly CutButton[] _inspectorTabs = [new("内容"), new("大文件"), new("类型")];
    private Grid? _inspectorTabsHost;
    private StackPanel? _aggregateInspectorHeader;
    private Grid? _folderInspectorHost;
    private ScrollViewer? _fileInspectorHost;
    private TextBlock? _fileInspectorHeading;
    private StackPanel? _fileInfoRows;
    private readonly CutButton _openParentFolderButton = new("进入所在目录", "\uE8B7");
    private ulong _fileParentDirectoryId;
    private readonly TextBlock _filterResult = Theme.Text("", 11, Theme.Secondary);
    private readonly SemaphoreSlim _layoutGate = new(1, 1);
    private readonly SemaphoreSlim _inspectorGate = new(1, 1);
    private string? _lastError;
    private string? _folderPath;

    public MainWindow(string[] arguments)
    {
        _arguments = arguments;
        Title = "SECTOR — 磁盘空间";
        SystemBackdrop = new DesktopAcrylicBackdrop();
        ExtendsContentIntoTitleBar = true;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var scale = NativeDpi.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1360 * scale), (int)(880 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter) { presenter.PreferredMinimumWidth = (int)(900 * scale); presenter.PreferredMinimumHeight = (int)(620 * scale); }
        NativeDpi.UseDarkFrame(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (display is not null)
        {
            var width = Math.Min((int)(1360 * scale), display.WorkArea.Width - 40); var height = Math.Min((int)(880 * scale), display.WorkArea.Height - 40);
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(display.WorkArea.X + (display.WorkArea.Width - width) / 2, display.WorkArea.Y + (display.WorkArea.Height - height) / 2, width, height));
        }
        RestoreHandoffBounds();
        Content = _root;
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(54) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
        var strip = new Grid();
        foreach (var color in new[] { Windows.UI.Color.FromArgb(255, 217, 80, 188), Theme.Accent, Windows.UI.Color.FromArgb(255, 102, 197, 179) })
        {
            strip.ColumnDefinitions.Add(new ColumnDefinition()); var block = new Border { Background = Theme.Brush(color) }; Grid.SetColumn(block, strip.Children.Count); strip.Children.Add(block);
        }
        _root.Children.Add(strip);
        var header = BuildTitleBar(); AddRoot(header, 1); SetTitleBar(_titleDragRegion!); ConfigureCaptionChrome();
        AddRoot(BuildToolbar(), 2);
        AddRoot(BuildNavigation(), 4);
        _content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
        var mapHost = new Grid { Background = Theme.Brush(Theme.Ground) };
        mapHost.RowDefinitions.Add(new RowDefinition());
        mapHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
        mapHost.Children.Add(_map);
        _emptyState = BuildEmptyState(); mapHost.Children.Add(_emptyState);
        var legend = BuildLegend(); Grid.SetRow(legend, 1); mapHost.Children.Add(legend);
        _content.Children.Add(mapHost);
        BuildInspector(); Grid.SetColumn(_inspector, 1); _content.Children.Add(_inspector);
        AddRoot(_content, 5, new Thickness(22, 0, 22, 0));
        AddRoot(BuildStatusBar(), 6);
        _progress.VerticalAlignment = VerticalAlignment.Bottom; Grid.SetRow(_progress, 4); _root.Children.Add(_progress);
        ConfigureInteractions();
        _root.SizeChanged += (_, _) => AdaptWidth();
        _building = true;
        _showFree.IsChecked = _preferences.ShowFreeSpace;
        _sizeMode.Items.Add("占用空间"); _sizeMode.Items.Add("文件大小"); _sizeMode.SelectedIndex = _preferences.UseAllocatedBytes ? 0 : 1;
        _inspectorMode.Items.Add("当前目录"); _inspectorMode.Items.Add("最大文件"); _inspectorMode.Items.Add("文件类型"); _inspectorMode.SelectedIndex = 0;
        _detailLevel = Math.Clamp(_preferences.Detail, 1, 8); UpdateDetailControls();
        _smallFileThreshold = Math.Clamp(_preferences.SmallFileThreshold, 12, 160);
        ApplyColorScheme(_preferences.ColorScheme);
        ApplyHoverPreferences();
        ApplyAppearancePreferences();
        ApplyMonitoringPreferences();
        RefreshDrives(); _building = false; UpdateCommands();
        _root.Loaded += (_, _) => { _statusTimer.Start(); };
        Closed += OnClosed;
    }

    private void AddRoot(FrameworkElement element, int row, Thickness? margin = null)
    {
        Grid.SetRow(element, row);
        if (margin.HasValue && element is FrameworkElement framework) framework.Margin = margin.Value;
        _root.Children.Add(element);
    }

    private Grid BuildTitleBar()
    {
        var header = new Grid { Margin = new Thickness(20, 0, 12, 0), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        for (var index = 0; index < 3; index++) header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _titleDragRegion = new Grid { Background = new SolidColorBrush(Colors.Transparent), ColumnSpacing = 11 };
        _titleDragRegion.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(31) });
        _titleDragRegion.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _titleDragRegion.ColumnDefinitions.Add(new ColumnDefinition());
        var mark = new Border { Width = 29, Height = 29, Background = Theme.Brush(Theme.Accent), Child = Theme.Icon("\uEDA2", 19, Theme.Ground), VerticalAlignment = VerticalAlignment.Center };
        _titleDragRegion.Children.Add(mark);
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 13, VerticalAlignment = VerticalAlignment.Center };
        var name = Theme.Text("SECTOR", 22, bold: true); name.FontFamily = Theme.Latin; name.CharacterSpacing = 140;
        brand.Children.Add(name); brand.Children.Add(Theme.Text("磁盘空间", 12, Theme.Secondary)); Grid.SetColumn(brand, 1); _titleDragRegion.Children.Add(brand);
        header.Children.Add(_titleDragRegion);
        var utilities = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var button in new[] { _importButton, _exportButton, _settingsButton })
        {
            button.IconOnly = true; button.Quiet = true; button.Width = 37; button.Height = 34; utilities.Children.Add(button);
        }
        _importButton.Click += async (_, _) => await ImportAsync(); _exportButton.Click += (_, _) => ShowExportMenu(); _settingsButton.Click += async (_, _) => await ShowSettingsAsync();
        Grid.SetColumn(utilities, 1); header.Children.Add(utilities);
        var separator = new Border { Width = 1, Height = 20, Background = Theme.Brush(Theme.Rule), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(separator, 2); header.Children.Add(separator);
        var captionButtons = BuildCaptionButtons(); Grid.SetColumn(captionButtons, 3); header.Children.Add(captionButtons);
        return header;
    }

    private Grid BuildToolbar()
    {
        var grid = new Grid { Margin = new Thickness(20, 0, 20, 9), ColumnSpacing = 16, MinHeight = 64 };
        _toolbarHost = grid;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _drives.DisplayMemberPath = nameof(DriveChoice.Label);
        _drives.Height = 40; _drives.Width = 258;
        left.Children.Add(_drives);
        _folderButton.IconOnly = true; _folderButton.Width = 40; _folderButton.Height = 40; _folderButton.Click += async (_, _) => await ChooseFolderAsync(); left.Children.Add(_folderButton);
        _scanButton.Height = 40; _scanButton.MinWidth = 110; _scanButton.Margin = new Thickness(5, 0, 0, 0);
        _pauseButton.IconOnly = true; _stopButton.IconOnly = true; _pauseButton.Width = 38; _stopButton.Width = 38; _pauseButton.Height = 40; _stopButton.Height = 40;
        left.Children.Add(_scanButton); left.Children.Add(_pauseButton); left.Children.Add(_stopButton); grid.Children.Add(left);
        _statisticsBar = BuildStatistics(); Grid.SetColumn(_statisticsBar, 2); grid.Children.Add(_statisticsBar); return grid;
    }

    private Grid BuildStatistics()
    {
        var grid = new Grid { Width = 515, ColumnSpacing = 20, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        var cards = new[] { Metric("已统计", _usedValue), Metric("空闲空间", _freeValue), Metric("文件", _filesValue) };
        for (var i = 0; i < cards.Length; i++) { Grid.SetColumn(cards[i], i); grid.Children.Add(cards[i]); }
        return grid;
    }

    private static Grid Metric(string label, TextBlock value)
    {
        var grid = new Grid { RowSpacing = 0, Padding = new Thickness(15, 0, 0, 0), BorderBrush = Theme.Brush(Theme.Rule), BorderThickness = new Thickness(1, 0, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(Theme.Text(label, 11, Theme.Secondary));
        value.FontFamily = Theme.Latin; value.FontSize = 26; value.TextTrimming = TextTrimming.None;
        var fit = new Viewbox { Child = value, Height = 31, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
        Grid.SetRow(fit, 1); grid.Children.Add(fit);
        return grid;
    }

    private Grid BuildNavigation()
    {
        var grid = new Grid { Margin = new Thickness(20, 0, 20, 10), Padding = new Thickness(0, 5, 0, 0), ColumnSpacing = 12, MinHeight = 44, BorderBrush = Theme.Brush(Theme.Rule), BorderThickness = new Thickness(0, 1, 0, 0) };
        _navigationBar = grid;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        foreach (var button in new[] { _backButton, _forwardButton, _upButton }) { button.IconOnly = true; button.Quiet = true; button.Width = 33; button.Height = 32; button.MinHeight = 32; buttons.Children.Add(button); }
        grid.Children.Add(buttons);
        _pathScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _breadcrumbs, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_pathScroll, 1); grid.Children.Add(_pathScroll);
        var controls = BuildViewControls(); Grid.SetColumn(controls, 2); grid.Children.Add(controls);
        return grid;
    }

    private StackPanel BuildViewControls()
    {
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        _filter.PlaceholderText = "筛选分析结果"; _filter.MinHeight = 32; _filter.Height = 34;
        _filterHelp.IconOnly = true; _filterHelp.Quiet = true; _filterHelp.Width = 28; _filterHelp.Height = 28; _filterHelp.MinHeight = 28;
        _filterHelp.Padding = new Thickness(6, 4, 6, 4); _filterHelp.HorizontalAlignment = HorizontalAlignment.Right; _filterHelp.VerticalAlignment = VerticalAlignment.Center; _filterHelp.Margin = new Thickness(0, 0, 3, 0);
        _filterHelpFlyout.Content = BuildFilterHelp(); _filterHelp.Flyout = _filterHelpFlyout;
        _filterHost.Children.Add(_filter); _filterHost.Children.Add(_filterHelp); controls.Children.Add(_filterHost);
        var detail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var label = Theme.Text("层级", 12, Theme.Secondary); label.Margin = new Thickness(0, 0, 4, 0); detail.Children.Add(label);
        foreach (var button in new[] { _detailDecrease, _detailIncrease }) { button.IconOnly = true; button.Width = 33; button.Height = 32; button.MinHeight = 32; }
        _detailValue.Width = 18; _detailValue.TextAlignment = TextAlignment.Center; _detailValue.FontFamily = Theme.Latin;
        detail.Children.Add(_detailDecrease); detail.Children.Add(_detailValue); detail.Children.Add(_detailIncrease);
        controls.Children.Add(detail); controls.Children.Add(_showFree); controls.Children.Add(_sizeMode);
        Theme.Name(_detailValue, "当前显示层级"); Theme.Name(_filter, "筛选文件"); Theme.Name(_sizeMode, "空间统计方式");
        return controls;
    }

    private static Border BuildEmptyState()
    {
        var stack = new StackPanel { Spacing = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420 };
        stack.Children.Add(Theme.Icon("\uEDA2", 48, Theme.Secondary));
        var title = Theme.Text("选择磁盘开始分析", 25, bold: true); title.HorizontalAlignment = HorizontalAlignment.Center; stack.Children.Add(title);
        var hint = Theme.Text("文件和文件夹会按占用空间绘制为矩形", 13, Theme.Secondary); hint.HorizontalAlignment = HorizontalAlignment.Center; stack.Children.Add(hint);
        return new Border { Child = stack, Background = Theme.Brush(Windows.UI.Color.FromArgb(80, 25, 26, 28)), IsHitTestVisible = false };
    }

    private void BuildInspector()
    {
        var grid = new Grid { RowSpacing = 11, Padding = new Thickness(16, 14, 14, 0) };
        for (var i = 0; i < 9; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 7 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var title = Theme.Label("// DETAILS"); grid.Children.Add(title);
        _selectionName.TextWrapping = TextWrapping.Wrap; _selectionName.MaxLines = 2; Grid.SetRow(_selectionName, 1); grid.Children.Add(_selectionName);
        _selectionPath.TextWrapping = TextWrapping.Wrap; _selectionPath.MaxLines = 3; _selectionPath.IsTextSelectionEnabled = true; Grid.SetRow(_selectionPath, 2); grid.Children.Add(_selectionPath);
        var measures = new StackPanel { Spacing = 3, Padding = new Thickness(0, 10, 0, 10), BorderBrush = Theme.Brush(Theme.Rule), BorderThickness = new Thickness(0, 1, 0, 1) };
        measures.Children.Add(_selectionMetricLabel);
        _selectionAllocated.FontFamily = Theme.Latin; _selectionAllocated.FontSize = 30; _selectionAllocated.TextTrimming = TextTrimming.None;
        measures.Children.Add(new Viewbox { Child = _selectionAllocated, Height = 36, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left });
        var logical = new Grid { ColumnSpacing = 10 }; logical.ColumnDefinitions.Add(new ColumnDefinition()); logical.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        logical.Children.Add(Theme.Text("文件大小", 11, Theme.Secondary)); _selectionLogical.FontSize = 12; _selectionLogical.Foreground = Theme.Brush(Theme.Secondary); Grid.SetColumn(_selectionLogical, 1); logical.Children.Add(_selectionLogical); measures.Children.Add(logical);
        Grid.SetRow(measures, 3); grid.Children.Add(measures);
        var info = new StackPanel { Spacing = 5 }; info.Children.Add(_selectionCounts); info.Children.Add(_selectionModified);
        _folderGuideBody.TextWrapping = TextWrapping.Wrap;
        var folderGuideStack = new StackPanel { Spacing = 4 };
        folderGuideStack.Children.Add(_folderGuideTitle);
        folderGuideStack.Children.Add(_folderGuideBody);
        _folderGuideCard.Child = folderGuideStack;
        info.Children.Add(_folderGuideCard);
        Grid.SetRow(info, 4); grid.Children.Add(info);
        var buttons = BuildInspectorActions(); Grid.SetRow(buttons, 5); grid.Children.Add(buttons);
        var tabs = new Grid { ColumnSpacing = 3 };
        for (var i = 0; i < _inspectorTabs.Length; i++)
        {
            tabs.ColumnDefinitions.Add(new ColumnDefinition()); var index = i; var tab = _inspectorTabs[i];
            tab.Height = 32; tab.MinHeight = 32; tab.Padding = new Thickness(7, 4, 9, 4); tab.Click += (_, _) => _inspectorMode.SelectedIndex = index;
            Grid.SetColumn(tab, i); tabs.Children.Add(tab);
        }
        _inspectorTabsHost = tabs;
        _aggregateInspectorHeader = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        _aggregateInspectorHeader.Children.Add(Theme.Divider());
        _aggregateInspectorHeader.Children.Add(Theme.Label("// AGGREGATED ITEMS"));
        _itemList.ItemsSource = _inspectorRows;
        _itemList.ItemTemplate = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Grid Padding="0,9,0,9" ColumnSpacing="9" BorderBrush="#343639" BorderThickness="0,0,0,1">
                <Grid.ColumnDefinitions><ColumnDefinition Width="18"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                <FontIcon Glyph="{Binding Icon}" FontFamily="Segoe Fluent Icons" FontSize="14" Foreground="#ADB0B5" VerticalAlignment="Top" Margin="0,3,0,0"/>
                <StackPanel Grid.Column="1" Spacing="3"><TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis" FontSize="12"/><TextBlock Text="{Binding Detail}" TextTrimming="CharacterEllipsis" FontSize="10" Foreground="#A3A6AD"/></StackPanel>
                <TextBlock Grid.Column="2" Text="{Binding Size}" FontSize="11" Foreground="#EDEDED" VerticalAlignment="Top" Margin="0,2,0,0"/>
              </Grid>
            </DataTemplate>
            """);
        _itemList.ItemContainerStyle = (Style)XamlReader.Load("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ListViewItem">
              <Setter Property="Padding" Value="0"/><Setter Property="Margin" Value="0"/>
              <Setter Property="HorizontalContentAlignment" Value="Stretch"/><Setter Property="MinHeight" Value="48"/>
            </Style>
            """);
        _folderInspectorHost = new Grid { RowSpacing = 10 };
        _folderInspectorHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _folderInspectorHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _folderInspectorHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _folderInspectorHost.Children.Add(tabs);
        _folderInspectorHost.Children.Add(_aggregateInspectorHeader);
        Grid.SetRow(_itemList, 1); _folderInspectorHost.Children.Add(_itemList);
        _listSummary.Margin = new Thickness(0, 0, 0, 10); Grid.SetRow(_listSummary, 2); _folderInspectorHost.Children.Add(_listSummary);
        Grid.SetRow(_folderInspectorHost, 6); Grid.SetRowSpan(_folderInspectorHost, 3); grid.Children.Add(_folderInspectorHost);

        _fileInspectorHeading = Theme.Label("// FILE INFO");
        _fileInfoRows = new StackPanel { Spacing = 0 };
        _fileGuideBody.TextWrapping = TextWrapping.Wrap;
        var fileGuideStack = new StackPanel { Spacing = 4 };
        fileGuideStack.Children.Add(_fileGuideTitle);
        fileGuideStack.Children.Add(_fileGuideBody);
        _fileGuideCard.Child = fileGuideStack;
        _openParentFolderButton.Padding = new Thickness(10, 7, 12, 7);
        _openParentFolderButton.Click += (_, _) => { if (_fileParentDirectoryId != 0) Navigate(_fileParentDirectoryId); };
        var filePanel = new StackPanel { Spacing = 10, Padding = new Thickness(0, 4, 6, 12) };
        filePanel.Children.Add(Theme.Divider());
        filePanel.Children.Add(_fileInspectorHeading);
        filePanel.Children.Add(_fileInfoRows);
        filePanel.Children.Add(_fileGuideCard);
        filePanel.Children.Add(_openParentFolderButton);
        _fileInspectorHost = new ScrollViewer
        {
            Content = filePanel,
            Visibility = Visibility.Collapsed,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(_fileInspectorHost, 6); Grid.SetRowSpan(_fileInspectorHost, 3); grid.Children.Add(_fileInspectorHost);

        _inspector.Background = Theme.Brush(Windows.UI.Color.FromArgb(100, 31, 32, 35)); _inspector.BorderBrush = Theme.Brush(Theme.Rule); _inspector.BorderThickness = new Thickness(1, 0, 0, 0); _inspector.Child = grid;
    }

    private Grid BuildStatusBar()
    {
        var grid = new Grid { Margin = new Thickness(20, 0, 10, 0), ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < 2; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _engineLabel.VerticalAlignment = VerticalAlignment.Center; _engineLabel.Margin = new Thickness(0, 2, 0, 0);
        grid.Children.Add(_status); Grid.SetColumn(_filterResult, 1); grid.Children.Add(_filterResult);
        Grid.SetColumn(_engineLabel, 2); grid.Children.Add(_engineLabel); return grid;
    }

    private void ConfigureInteractions()
    {
        ConfigureNavigationInput();
        ConfigureHighlightInput();
        _scanButton.Click += async (_, _) => await StartScanAsync(CurrentPath);
        _pauseButton.Click += (_, _) => { if (_session?.IsRunning == true) { _paused = !_paused; _session.Pause(_paused); UpdateCommands(); } };
        _stopButton.Click += (_, _) => { _session?.Cancel(); _paused = false; UpdateCommands(); };
        _backButton.Click += (_, _) => GoHistory(-1); _forwardButton.Click += (_, _) => GoHistory(1); _upButton.Click += (_, _) => GoParent(); _homeButton.Click += (_, _) => { if (_snapshot is not null) Navigate(_snapshot.RootId); };
        _filter.TextChanged += (_, _) => { _filterTimer.Stop(); _filterTimer.Start(); };
        _filterTimer.Tick += async (_, _) => { _filterTimer.Stop(); await RebuildSceneAsync(); };
        _resizeTimer.Tick += async (_, _) => { _resizeTimer.Stop(); await RebuildSceneAsync(allowLastValidFilter: true); };
        _map.SizeChanged += (_, _) => { _resizeTimer.Stop(); _resizeTimer.Start(); };
        _detailDecrease.Click += async (_, _) => await SetDetailAsync(_detailLevel - 1);
        _detailIncrease.Click += async (_, _) => await SetDetailAsync(_detailLevel + 1);
        _showFree.Checked += async (_, _) => await ViewOptionChangedAsync(); _showFree.Unchecked += async (_, _) => await ViewOptionChangedAsync();
        _sizeMode.SelectionChanged += async (_, _) => await ViewOptionChangedAsync();
        _map.SelectionChanged += Select;
        _map.NavigateRequested += id => Navigate(id);
        _map.FileOpenRequested += OpenFileFromDoubleClick;
        _map.ParentRequested += GoParent;
        _map.DetailRequested += async delta => await SetDetailAsync(_detailLevel + delta);
        _map.HoverChanged += id => { _hoveredNode = id; UpdateStatus(); };
        _map.TileContextRequested += ShowMapContext;
        _inspectorMode.SelectionChanged += async (_, _) => { for (var i = 0; i < _inspectorTabs.Length; i++) _inspectorTabs[i].Highlighted = i == _inspectorMode.SelectedIndex; if (!_building) await RefreshInspectorListAsync(); };
        _itemList.ItemClick += (_, e) => { if (!_listUpdating && e.ClickedItem is InspectorRow { Id: not 0 } row) Select(row.Id); };
        _itemList.DoubleTapped += (_, e) =>
        {
            if (InspectorRowFromSource(e.OriginalSource as DependencyObject) is not { } row) return;
            if (row.Id != 0 && _snapshot?.TryGetNode(row.Id, out var node) == true && node.IsDirectory) Navigate(row.Id);
            else if (row.Filter is not null) _filter.Text = row.Filter;
            else if (row.Id != 0) { if (_preferences.OpenFilesOnDoubleClick) OpenFileFromDoubleClick(row.Id); else Reveal(row.Id); }
        };
        _itemList.RightTapped += (_, e) =>
        {
            for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            {
                if (element is not ListViewItem { Content: InspectorRow row }) continue;
                if (_snapshot?.TryGetNode(row.Id, out var node) != true || node.IsSynthetic) break;
                var source = _snapshot; Select(row.Id); _map.DismissHoverName();
                ShowItemContext(source, row.Id, _itemList, e.GetPosition(_itemList)); e.Handled = true; break;
            }
        };
        _statusTimer.Tick += (_, _) => RefreshProgress();
        _root.KeyDown += OnKeyDown;
        _drives.SelectionChanged += (_, _) => { if (!_building) _folderPath = null; };
    }

    private string CurrentPath => _folderPath ?? (_drives.SelectedItem as DriveChoice)?.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public void Start()
    {
        _ = RefreshDriveMetadataAsync();
        _ = StartAfterHandoffAsync();
    }

    private void RefreshDrives()
    {
        var last = string.IsNullOrWhiteSpace(_preferences.LastPath) ? "C:\\" : _preferences.LastPath;
        var choice = new DriveChoice(last, last);
        _drives.ItemsSource = new[] { choice }; _drives.SelectedItem = choice;
    }

    private async Task RefreshDriveMetadataAsync()
    {
        try
        {
            var roots = await Task.Run(DriveInfo.GetDrives);
            var reads = roots.Select(async drive =>
            {
                try
                {
                    return await Task.Run(() => !drive.IsReady || drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory ? null
                        : new DriveChoice(drive.Name, $"{drive.Name.TrimEnd('\\')}  {(string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel)}  /  {Theme.Size(drive.TotalSize)}")).WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException) { return null; }
            });
            var choices = (await Task.WhenAll(reads)).OfType<DriveChoice>().ToList();
            if (_closing) return;
            var path = CurrentPath;
            if (!choices.Any(choice => choice.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) choices.Add(new(path, path));
            _building = true; _drives.ItemsSource = choices;
            _drives.SelectedItem = choices.FirstOrDefault(choice => choice.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) ?? choices.FirstOrDefault();
            _building = false;
        }
        catch (Exception exception) { AppLog.Write("Drive discovery failed", exception); }
    }

    private async Task ViewOptionChangedAsync()
    {
        if (_building) return;
        _preferences.ShowFreeSpace = _showFree.IsChecked == true; _preferences.UseAllocatedBytes = _sizeMode.SelectedIndex == 0;
        SavePreferences(); UpdateStatistics(); await RebuildSceneAsync(allowLastValidFilter: true);
    }

    private async Task SetDetailAsync(int level)
    {
        level = Math.Clamp(level, 1, 8);
        if (_detailLevel == level) { UpdateDetailControls(); return; }
        _detailLevel = level; UpdateDetailControls();
        if (_building) return;
        _preferences.Detail = level; SavePreferences(); await RebuildSceneAsync(allowLastValidFilter: true);
    }

    private void UpdateDetailControls()
    {
        _detailValue.Text = _detailLevel.ToString();
        _detailDecrease.IsEnabled = _detailLevel > 1; _detailIncrease.IsEnabled = _detailLevel < 8;
    }

    private void ApplyColorScheme(string colorScheme)
    {
        var scheme = TreemapColorSchemes.Resolve(colorScheme);
        _map.ColorScheme = scheme.Id;
        foreach (var (swatch, extension) in _legendSwatches)
        {
            var node = new DiskNode(0, 0, extension, 0, 0, false, [], 0, 0, null);
            swatch.Background = Theme.Brush(TreemapView.TileColor(node, 1, scheme.Id));
        }
    }

    private void ApplyHoverPreferences()
    {
        _map.ShowHoverNames = _preferences.ShowHoverNames;
        _map.HoverNameScale = 100;
    }

    private void ApplyAppearancePreferences()
    {
        _map.BoldFolderTitles = _preferences.BoldFolderTitles;
        _map.DepthDimming = _preferences.DepthDimming;
        _map.AnimationSpeed = _preferences.AnimationSpeed;
        _map.HoverHighlightStyle = _preferences.HoverHighlightStyle;
    }

    private void SavePreferences()
    {
        if (!_handoffCompleted) _preferences.Save();
    }

    private void UpdateCommands()
    {
        var running = _scanTask is { IsCompleted: false };
        _scanButton.Label = running ? "重新分析" : "开始分析";
        _pauseButton.IsEnabled = running; _stopButton.IsEnabled = running;
        _pauseButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed; _stopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _pauseButton.Label = _paused ? "继续" : "暂停"; _pauseButton.Highlighted = _paused;
        _backButton.IsEnabled = _historyIndex > 0; _forwardButton.IsEnabled = _historyIndex >= 0 && _historyIndex < _history.Count - 1;
        _upButton.IsEnabled = _snapshot is not null && _viewRoot != _snapshot.RootId;
        _homeButton.IsEnabled = _snapshot is not null && _viewRoot != _snapshot.RootId;
        _exportButton.IsEnabled = _snapshot is not null;
        UpdateInspectorActions();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (TryHandleNavigationKey(e.Key)) { e.Handled = true; return; }
        var control = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (control && e.Key == Windows.System.VirtualKey.F) { _filter.Focus(FocusState.Keyboard); _filter.SelectAll(); e.Handled = true; }
        else if (control && e.Key == Windows.System.VirtualKey.O) { _ = ChooseFolderAsync(); e.Handled = true; }
        else if (control && e.Key == Windows.System.VirtualKey.R) { _ = StartScanAsync(_snapshot?.RootPath ?? CurrentPath); e.Handled = true; }
        else if (alt && e.Key == Windows.System.VirtualKey.Left) { GoHistory(-1); e.Handled = true; }
        else if (alt && e.Key == Windows.System.VirtualKey.Right) { GoHistory(1); e.Handled = true; }
        else if (alt && e.Key == Windows.System.VirtualKey.Up) { GoParent(); e.Handled = true; }
        else if (e.Key == Windows.System.VirtualKey.Escape && _filter.Text.Length > 0) { _filter.Text = ""; e.Handled = true; }
    }

    private async void OnClosed(object sender, WindowEventArgs e)
    {
        if (_closing) return;
        CancelViewRestoration();
        _closing = true; _contentOperationCancellation?.Cancel(); InvalidateSceneWork();
        StopMonitoring();
        DisposeHighlightInput();
        _filterTimer.Stop(); _resizeTimer.Stop(); _statusTimer.Stop();
        _session?.Cancel(); _map.Dispose(); SavePreferences();
        if (_scanTask is not null) { try { await _scanTask; } catch (Exception exception) { AppLog.Write("Scan shutdown", exception); } }
        await Task.WhenAll(_monitorShutdownTasks);
        await _monitorDrainTask;
        _session?.Dispose(); Application.Current.Exit();
    }

    private sealed record DriveChoice(string Path, string Label);
    private sealed record InspectorRow(ulong Id, string Name, string Size, string Detail, string Icon, string? Filter = null);

    private void AdaptWidth()
    {
        var compact = _root.ActualWidth < 1230;
        _filterHost.Width = compact ? 180 : 234;
        _drives.Width = compact ? 218 : 258;
        _content.ColumnDefinitions[1].Width = new GridLength(_root.ActualWidth < 1100 ? 252 : 280);
        if (_statisticsBar is not null && _toolbarHost is not null)
        {
            var stacked = _root.ActualWidth < 1020;
            if (stacked != _statisticsStacked)
            {
                if (_statisticsBar.Parent is Panel current) current.Children.Remove(_statisticsBar);
                if (stacked) { Grid.SetColumn(_statisticsBar, 0); AddRoot(_statisticsBar, 3, new Thickness(20, 0, 20, 10)); }
                else { Grid.SetColumn(_statisticsBar, 2); Grid.SetRow(_statisticsBar, 0); _statisticsBar.Margin = new Thickness(0); _toolbarHost.Children.Add(_statisticsBar); }
                _statisticsStacked = stacked;
            }
            _statisticsBar.Width = stacked ? Math.Max(100, _root.ActualWidth - 40) : compact ? 410 : 515;
            _statisticsBar.ColumnSpacing = compact ? 12 : 20;
        }
    }

    private StackPanel BuildLegend()
    {
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        foreach (var (name, extension) in new[] { ("文档", ".pdf"), ("图片", ".png"), ("视频", ".mp4"), ("音频", ".flac"), ("压缩包", ".zip"), ("程序", ".exe"), ("其他", ".dat") })
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            var node = new DiskNode(0, 0, extension, 0, 0, false, [], 0, 0, null);
            var swatch = new Border { Width = 7, Height = 7, Background = Theme.Brush(TreemapView.TileColor(node, 1)), VerticalAlignment = VerticalAlignment.Center };
            _legendSwatches.Add((swatch, extension)); row.Children.Add(swatch); row.Children.Add(Theme.Text(name, 11, Theme.Secondary)); legend.Children.Add(row);
        }
        return legend;
    }
}

internal static class NativeDpi
{
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(nint window);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, in uint value, uint size);
    public static void UseDarkFrame(nint window)
    {
        uint enabled = 1; DwmSetWindowAttribute(window, 20, in enabled, 4);
        uint border = 0x003A3835; DwmSetWindowAttribute(window, 34, in border, 4);
    }
}
