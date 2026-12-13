using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sector.App.Controls;

internal sealed class FilterTextBox : TextBox
{
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("DeleteButton") is Button clear)
        {
            clear.Width = 0; clear.MinWidth = 0; clear.MaxWidth = 0;
            clear.Padding = new Thickness(0); clear.Margin = new Thickness(0);
            clear.IsHitTestVisible = false; clear.IsTabStop = false;
        }
    }
}
