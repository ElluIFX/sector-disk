using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private InputNonClientPointerSource? _highlightNonClientInput;
    private Task _highlightResetTask = Task.CompletedTask;

    private void ConfigureHighlightInput()
    {
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnHighlightPointerPressed), true);
        _highlightNonClientInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _highlightNonClientInput.PointerPressed += OnNonClientHighlightPointerPressed;
    }

    private void OnHighlightPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (IsOutsideAnalysisMap(source) && !IsInspectorInteractionSource(source)) ClearAnalysisHighlight();
    }

    private bool IsOutsideAnalysisMap(DependencyObject? source)
    {
        for (var element = source; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, _map)) return false;
        return true;
    }

    private void OnNonClientHighlightPointerPressed(InputNonClientPointerSource sender, NonClientPointerEventArgs e) => ClearAnalysisHighlight();

    private bool IsInspectorInteractionSource(DependencyObject? source)
    {
        for (var element = source; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, _inspector)) return true;
        return false;
    }

    private static InspectorRow? InspectorRowFromSource(DependencyObject? source)
    {
        for (var element = source; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is Microsoft.UI.Xaml.Controls.ListViewItem { Content: InspectorRow row }) return row;
        return null;
    }

    private void ClearAnalysisHighlight()
    {
        if (_closing) return;
        var changed = _highlightSelection || _selection != _viewRoot || _expandedDirectory != 0;
        _highlightSelection = false;
        _expandedDirectory = 0;
        _selection = _snapshot?.TryGetNode(_viewRoot, out _) == true ? _viewRoot : 0;
        _map.ClearHighlight();
        _itemList.SelectedIndex = -1;
        if (!changed) return;
        _filterTimer.Stop();
        InvalidateSceneWork();
        UpdateSelection(); UpdateCommands();
        _highlightResetTask = RestoreUnselectedViewAsync();
    }

    private async Task RestoreUnselectedViewAsync()
    {
        await RebuildSceneAsync(allowLastValidFilter: true);
        await RefreshInspectorListAsync();
    }

    private void DisposeHighlightInput()
    {
        if (_highlightNonClientInput is not null) _highlightNonClientInput.PointerPressed -= OnNonClientHighlightPointerPressed;
        _highlightNonClientInput = null;
    }
}
