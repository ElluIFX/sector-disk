using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private static ScrollViewer BuildFilterHelp()
    {
        var content = new StackPanel { Width = 392, Spacing = 10 };
        var title = Theme.Text("筛选说明", 18, bold: true); title.Name = "FilterHelpTitle"; content.Children.Add(title);
        var combination = Theme.Text("多个条件用空格分隔，并同时生效；名称匹配忽略大小写。", 12, Theme.Secondary);
        combination.TextWrapping = TextWrapping.Wrap; content.Children.Add(combination);
        AddHelpExamples(content, "常用写法",
            ("cache", "名称包含 cache"),
            ("*.zip", "* 任意字符；? 单个字符"),
            ("\"Program Files\"", "双引号保留名称中的空格"),
            (@"\Downloads\", "包含反斜杠时匹配完整路径"),
            (">=100MB <2GB", "文件大小处于指定范围"));
        AddHelpExamples(content, "正则表达式",
            (@"r'^report$'", "匹配不含扩展名的文件名"),
            (@"re'\.(zip|7z)$'", "匹配含扩展名的完整文件名"),
            (@"rp'\\Downloads\\.*\.zip$'", "匹配含扩展名的完整路径"),
            (@"r'\d{4}' >1GiB", "文件名含四位数字，且大小超过 1 GiB"));
        var note = Theme.Text("正则支持单引号、双引号和中文弯引号；引号内保留空格，反斜杠按正则解释。使用 ^ 和 $ 限定匹配的起止位置。文件夹名称保留完整内容。\n\n大小使用当前计量模式，单位按 1024 计算；支持 B、KB、MB、GB、TB 及 KiB 等写法。\n\n匹配文件夹时包含内部内容，其中的文件继续受大小条件约束。\n\nCtrl + F 聚焦筛选；Esc 清空筛选。", 12, Theme.Secondary);
        note.TextWrapping = TextWrapping.Wrap; content.Children.Add(note);
        return new ScrollViewer { Content = content, MaxHeight = 520, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static void AddHelpExamples(StackPanel content, string heading, params (string Expression, string Meaning)[] examples)
    {
        content.Children.Add(Theme.Text(heading, 13, bold: true));
        var table = new Grid { RowSpacing = 7, ColumnSpacing = 14 };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) }); table.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var (expression, meaning) in examples)
        {
            var row = table.RowDefinitions.Count; table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var code = Theme.Text(expression, 12); code.FontFamily = new FontFamily("Consolas"); code.TextWrapping = TextWrapping.Wrap;
            var description = Theme.Text(meaning, 12, Theme.Secondary); description.TextWrapping = TextWrapping.Wrap;
            Grid.SetRow(code, row); Grid.SetRow(description, row); Grid.SetColumn(description, 1); table.Children.Add(code); table.Children.Add(description);
        }
        content.Children.Add(table);
    }
}
