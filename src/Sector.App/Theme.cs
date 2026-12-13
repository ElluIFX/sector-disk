using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Sector.App;

internal static class Theme
{
    public static readonly Color Accent = Color.FromArgb(255, 255, 250, 0);
    public static readonly Color Ink = Color.FromArgb(255, 237, 237, 237);
    public static readonly Color Secondary = Color.FromArgb(255, 174, 176, 180);
    public static readonly Color Ground = Color.FromArgb(255, 25, 26, 28);
    public static readonly Color Panel = Color.FromArgb(220, 35, 36, 38);
    public static readonly Color Rule = Color.FromArgb(255, 62, 63, 66);
    public static readonly FontFamily Latin = new("ms-appx:///Assets/Fonts/SairaLabel.ttf#Saira SemiBold");
    public static readonly FontFamily Numbers = new("ms-appx:///Assets/Fonts/Saira.ttf#Saira");
    private static readonly Dictionary<uint, SolidColorBrush> BrushCache = [];
    public static SolidColorBrush Brush(Color color)
    {
        var key = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        if (!BrushCache.TryGetValue(key, out var brush))
        {
            brush = new SolidColorBrush(color);
            if (BrushCache.Count < 256) BrushCache[key] = brush;
        }
        return brush;
    }
    public static TextBlock Text(string text, double size = 13, Color? color = null, bool bold = false) => new()
    {
        Text = text, FontSize = size, Foreground = Brush(color ?? Ink),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
    };
    public static TextBlock Label(string text) => new()
    {
        Text = text, FontSize = 11, FontFamily = Latin, CharacterSpacing = 100,
        Foreground = Brush(Secondary), TextTrimming = TextTrimming.CharacterEllipsis
    };
    public static FontIcon Icon(string glyph, double size = 16, Color? color = null) => new()
    {
        Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = size,
        Foreground = Brush(color ?? Ink), IsHitTestVisible = false
    };
    public static Border Divider() => new() { Height = 1, Background = Brush(Rule), HorizontalAlignment = HorizontalAlignment.Stretch };
    public static StackPanel Heading(string english, string chinese)
    {
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(Label("// " + english));
        stack.Children.Add(Text(chinese, 20, bold: true));
        return stack;
    }
    public static void Name(DependencyObject element, string name) => AutomationProperties.SetName(element, name);
    public static string Size(ulong bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        double value = bytes; var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "N0" : "0.##") + " " + units[unit];
    }
    public static string Size(long bytes) => Size((ulong)Math.Max(0, bytes));
}
