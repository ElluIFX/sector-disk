using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private bool _navigationInputConfigured;

    private void ConfigureNavigationInput()
    {
        if (_navigationInputConfigured) return;
        _navigationInputConfigured = true;
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnNavigationPointerPressed), true);
    }

    private void OnNavigationPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (TryHandleNavigationPointer(e.GetCurrentPoint(_root).Properties.PointerUpdateKind)) e.Handled = true;
    }

    private bool TryHandleNavigationPointer(PointerUpdateKind updateKind) => TryNavigateHistoryFromInput(updateKind switch
    {
        PointerUpdateKind.XButton1Pressed => -1,
        PointerUpdateKind.XButton2Pressed => 1,
        _ => 0
    });

    private bool TryHandleNavigationKey(VirtualKey key) => TryNavigateHistoryFromInput(key switch
    {
        VirtualKey.GoBack => -1,
        VirtualKey.GoForward => 1,
        _ => 0
    });

    private bool TryNavigateHistoryFromInput(int direction)
    {
        if (direction == 0 || _closing || _root.XamlRoot is not { } xamlRoot) return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
            if (ContainsNavigationModal(popup.Child)) return false;
        _map.DismissHoverName();
        GoHistory(direction);
        return true;
    }

    private static bool ContainsNavigationModal(DependencyObject? element)
    {
        if (element is ContentDialog) return true;
        if (element is null) return false;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); ++index)
            if (ContainsNavigationModal(VisualTreeHelper.GetChild(element, index))) return true;
        return false;
    }
}
