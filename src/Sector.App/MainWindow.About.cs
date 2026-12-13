using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private static readonly Uri AuthorProfileUri = new("https://github.com/ElluIFX");

    private StackPanel BuildAboutSection()
    {
        var section = new StackPanel { Name = "AboutSection", Spacing = 12 };
        section.Children.Add(Theme.Heading("ABOUT", "关于"));
        var profile = new Grid { ColumnSpacing = 14 };
        profile.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        profile.ColumnDefinitions.Add(new ColumnDefinition());
        var avatar = new Image
        {
            Name = "AuthorAvatar", Width = 56, Height = 56, Stretch = Stretch.UniformToFill,
            Source = new BitmapImage(new Uri("ms-appx:///Assets/Profile/ElluIFX.jpg")) { DecodePixelWidth = 128 }
        };
        Theme.Name(avatar, "ElluIFX");
        profile.Children.Add(new Border
        {
            Child = avatar, BorderBrush = Theme.Brush(Theme.Rule), BorderThickness = new Thickness(1),
            Background = Theme.Brush(Theme.Ground), VerticalAlignment = VerticalAlignment.Center
        });
        var identity = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var id = Theme.Text("ElluIFX", 18, bold: true); id.Name = "AuthorId";
        identity.Children.Add(id);
        var link = new HyperlinkButton
        {
            Name = "AuthorGitHubLink", Content = "github.com/ElluIFX", Tag = AuthorProfileUri,
            Padding = new Thickness(0), MinHeight = 28, FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Left
        };
        Theme.Name(link, "GitHub / ElluIFX");
        link.Click += async (_, _) => await OpenAuthorProfileAsync();
        identity.Children.Add(link);
        Grid.SetColumn(identity, 1); profile.Children.Add(identity);
        section.Children.Add(profile);
        return section;
    }

    private async Task OpenAuthorProfileAsync()
    {
        if (_closing) return;
        var owner = Handle;
        try { await ShellFileLauncher.OpenUriAsync(AuthorProfileUri, owner); }
        catch (Exception exception) { if (!_closing) ShowError("无法打开 GitHub 链接", exception); }
    }
}
