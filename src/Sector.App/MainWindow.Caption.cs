using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sector.App.Controls;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private readonly CutButton _captionMinimize = new("最小化", "\uE921");
    private readonly CutButton _captionMaximize = new("最大化", "\uE922");
    private readonly CutButton _captionRestore = new("还原", "\uE923");
    private readonly CutButton _captionClose = new("关闭", "\uE8BB");
    private StackPanel? _captionControls;

    private StackPanel BuildCaptionButtons()
    {
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        _captionControls = controls;
        foreach (var button in new[] { _captionMinimize, _captionMaximize, _captionRestore, _captionClose })
        {
            button.IconOnly = true; button.Quiet = true; button.Width = 42; button.Height = 36; button.MinHeight = 36;
        }
        _captionMinimize.Name = "CaptionMinimize"; _captionMaximize.Name = "CaptionMaximize";
        _captionRestore.Name = "CaptionRestore"; _captionClose.Name = "CaptionClose";
        controls.Children.Add(_captionMinimize);
        var maximizeSlot = new Grid { Width = 42, Height = 36 };
        maximizeSlot.Children.Add(_captionMaximize); maximizeSlot.Children.Add(_captionRestore);
        controls.Children.Add(maximizeSlot); controls.Children.Add(_captionClose);
        _captionMinimize.Click += (_, _) => MinimizeCaptionWindow();
        _captionMaximize.Click += (_, _) => ToggleCaptionMaximize();
        _captionRestore.Click += (_, _) => ToggleCaptionMaximize();
        _captionClose.Click += (_, _) => Close();
        UpdateCaptionState();
        return controls;
    }

    private void ConfigureCaptionChrome()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(true, false);
        AppWindow.Changed += (_, _) => UpdateCaptionState();
        Activated += (_, e) =>
        {
            if (_captionControls is not null) _captionControls.Opacity = e.WindowActivationState == WindowActivationState.Deactivated ? 0.6 : 1;
        };
        _root.Loaded += (_, _) => UpdateCaptionState();
        UpdateCaptionState();
    }

    private void MinimizeCaptionWindow()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.IsMinimizable) presenter.Minimize();
    }

    private void ToggleCaptionMaximize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
        else if (presenter.IsMaximizable) presenter.Maximize();
        UpdateCaptionState();
    }

    private void UpdateCaptionState()
    {
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        var maximized = presenter?.State == OverlappedPresenterState.Maximized;
        _captionMinimize.IsEnabled = presenter?.IsMinimizable == true;
        _captionMaximize.IsEnabled = presenter?.IsMaximizable == true;
        _captionMaximize.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        _captionRestore.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool CaptionButtonsFit() => _captionControls is { } controls && controls.ActualWidth > 0
        && _captionMinimize.ContentFits && _captionClose.ContentFits
        && (_captionMaximize.Visibility == Visibility.Visible ? _captionMaximize.ContentFits : _captionRestore.ContentFits)
        && controls.TransformToVisual(_root).TransformPoint(new()).X + controls.ActualWidth <= _root.ActualWidth + 0.5;
}
