using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Sector.App.Controls;

internal sealed class CutButton : Button
{
    private readonly Grid _face;
    private readonly TextBlock _text;
    private readonly FontIcon? _icon;
    private bool _highlighted;
    private bool _hovered;
    private Polygon? _background;
    private Polygon? _focus;
    private bool _iconOnly;
    private bool _quiet;
    private bool _danger;
    private static readonly ControlTemplate CutTemplate = (ControlTemplate)XamlReader.Load("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Grid Background="Transparent">
            <Polygon x:Name="Face" IsHitTestVisible="False" HorizontalAlignment="Left" VerticalAlignment="Top" />
            <ContentPresenter Content="{TemplateBinding Content}" Padding="{TemplateBinding Padding}"
                HorizontalContentAlignment="Center" VerticalContentAlignment="Center" />
            <Polygon x:Name="Focus" IsHitTestVisible="False" HorizontalAlignment="Left" VerticalAlignment="Top"
                Fill="Transparent" StrokeThickness="1" Visibility="Collapsed" />
          </Grid>
        </ControlTemplate>
        """);

    public CutButton(string text, string? glyph = null, bool highlighted = false)
    {
        MinHeight = 36;
        Padding = new Thickness(13, 7, 17, 7);
        BorderThickness = new Thickness(0);
        CornerRadius = new CornerRadius(0);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Template = CutTemplate;
        UseSystemFocusVisuals = false;
        _face = new Grid { ColumnSpacing = 8 };
        if (glyph is not null)
        {
            _face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _icon = Theme.Icon(glyph, 15);
            _face.Children.Add(_icon);
        }
        _text = Theme.Text(text, 13, bold: highlighted);
        if (glyph is not null) Grid.SetColumn(_text, 1);
        _face.Children.Add(_text);
        Content = _face;
        _highlighted = highlighted;
        Theme.Name(this, text);
        PointerEntered += (_, _) => { _hovered = true; Paint(); };
        PointerExited += (_, _) => { _hovered = false; Paint(); };
        SizeChanged += (_, _) => UpdateClip();
        Loaded += (_, _) => { UpdateClip(); Paint(); };
        RegisterPropertyChangedCallback(IsEnabledProperty, (_, _) => Paint());
        RegisterPropertyChangedCallback(IsPressedProperty, (_, _) => Paint());
        GotFocus += (_, _) => Paint(); LostFocus += (_, _) => Paint();
        Paint();
    }

    public bool Highlighted { get => _highlighted; set { _highlighted = value; Paint(); } }
    public string Label { get => _text.Text; set { _text.Text = value; Theme.Name(this, value); } }
    public bool IconOnly
    {
        get => _iconOnly;
        set
        {
            _iconOnly = value && _icon is not null;
            _text.Visibility = _iconOnly ? Visibility.Collapsed : Visibility.Visible;
            _face.ColumnSpacing = _iconOnly ? 0 : 8;
            Padding = _iconOnly ? new Thickness(8, 7, 9, 7) : new Thickness(13, 7, 17, 7);
        }
    }
    public bool Quiet { get => _quiet; set { _quiet = value; Paint(); } }
    public bool Danger { get => _danger; set { _danger = value; Paint(); } }
    public bool ContentFits => _icon is null || _icon.DesiredSize.Width + Padding.Left + Padding.Right
        + (_iconOnly ? 0 : _text.DesiredSize.Width + _face.ColumnSpacing) <= ActualWidth + 0.5;

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _background = GetTemplateChild("Face") as Polygon;
        _focus = GetTemplateChild("Focus") as Polygon;
        UpdateClip(); Paint();
    }

    private void Paint()
    {
        Background = Theme.Brush(_highlighted ? Theme.Accent : _danger && _hovered
            ? Windows.UI.Color.FromArgb(255, 72, 43, 44)
            : Windows.UI.Color.FromArgb(_quiet && !_hovered ? (byte)0 : (byte)255, _hovered ? (byte)65 : (byte)47, _hovered ? (byte)65 : (byte)48, _hovered ? (byte)64 : (byte)50));
        if (_background is not null) _background.Fill = Background;
        var dangerInk = Windows.UI.Color.FromArgb(255, 236, 129, 121);
        var foreground = Theme.Brush(_highlighted ? Theme.Ground : _danger ? dangerInk : Theme.Ink);
        Foreground = foreground;
        _text.Foreground = foreground;
        if (_icon is not null) _icon.Foreground = foreground;
        if (_focus is not null)
        {
            _focus.Stroke = Theme.Brush(_highlighted ? Theme.Ground : _danger ? dangerInk : Theme.Accent);
            _focus.Visibility = FocusState == FocusState.Keyboard ? Visibility.Visible : Visibility.Collapsed;
        }
        _face.RenderTransform = IsPressed ? new TranslateTransform { Y = 1 } : null;
        Opacity = IsEnabled ? 1 : 0.4;
    }

    private void UpdateClip()
    {
        var width = ActualWidth; var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var points = new PointCollection { new(0, 0), new(width, 0), new(width, height - 7), new(width - 7, height), new(0, height) };
        if (_background is not null) _background.Points = points;
        if (_focus is not null) _focus.Points = new PointCollection { new(1, 1), new(width - 1, 1), new(width - 1, height - 7), new(width - 7, height - 1), new(1, height - 1) };
    }
}
