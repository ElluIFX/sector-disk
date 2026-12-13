using Sector.Core;
using Windows.UI;

namespace Sector.App.Controls;

internal sealed class TreemapColorScheme
{
    private readonly Color[] _directoryColors;
    private readonly Color[] _categoryColors;
    private readonly Color _syntheticColor;

    public string Id { get; }
    public string Name { get; }

    internal TreemapColorScheme(string id, string name, Color directoryBase, Color directoryStep,
        Color directoryLimit, Color syntheticColor, params Color[] categoryColors)
    {
        if (categoryColors.Length != 7) throw new ArgumentException("A treemap palette requires seven file category colors.", nameof(categoryColors));
        Id = id;
        Name = name;
        _categoryColors = categoryColors;
        _syntheticColor = syntheticColor;
        _directoryColors = new Color[16];
        for (var depth = 0; depth < _directoryColors.Length; depth++)
        {
            _directoryColors[depth] = Color.FromArgb(255,
                (byte)Math.Min(directoryLimit.R, directoryBase.R + directoryStep.R * depth),
                (byte)Math.Min(directoryLimit.G, directoryBase.G + directoryStep.G * depth),
                (byte)Math.Min(directoryLimit.B, directoryBase.B + directoryStep.B * depth));
        }
    }

    public Color GetColor(DiskNode node, int depth)
    {
        if (node.IsSynthetic) return _syntheticColor;
        if (node.IsDirectory) return _directoryColors[Math.Clamp(depth, 0, _directoryColors.Length - 1)];
        return _categoryColors[TreemapColorSchemes.CategoryIndex(node.Name)];
    }
}

internal static class TreemapColorSchemes
{
    public static IReadOnlyList<TreemapColorScheme> Presets { get; } = Array.AsReadOnly<TreemapColorScheme>(
    [
        new("mineral", "矿物", Rgb(52, 62, 74), Rgb(5, 4, 4), Rgb(90, 100, 114), Rgb(47, 50, 54),
            Rgb(72, 106, 126), Rgb(109, 88, 125), Rgb(66, 103, 114), Rgb(119, 100, 67),
            Rgb(106, 93, 68), Rgb(77, 85, 113), Rgb(77, 83, 90)),
        new("ocean", "深海", Rgb(28, 53, 66), Rgb(3, 5, 5), Rgb(65, 100, 115), Rgb(25, 43, 51),
            Rgb(55, 96, 126), Rgb(88, 91, 135), Rgb(40, 111, 122), Rgb(91, 105, 77),
            Rgb(115, 95, 78), Rgb(60, 83, 132), Rgb(64, 83, 98)),
        new("forest", "森林", Rgb(39, 55, 47), Rgb(4, 5, 4), Rgb(80, 104, 88), Rgb(29, 43, 36),
            Rgb(86, 111, 78), Rgb(107, 89, 116), Rgb(51, 107, 103), Rgb(108, 102, 63),
            Rgb(125, 96, 68), Rgb(70, 91, 112), Rgb(77, 91, 79)),
        new("sand", "暖砂", Rgb(60, 53, 43), Rgb(5, 4, 3), Rgb(108, 92, 73), Rgb(48, 42, 33),
            Rgb(106, 101, 78), Rgb(126, 93, 105), Rgb(70, 105, 112), Rgb(122, 99, 59),
            Rgb(132, 88, 62), Rgb(92, 94, 119), Rgb(97, 91, 80)),
        new("glacier", "冰川", Rgb(34, 55, 67), Rgb(3, 5, 5), Rgb(65, 102, 119), Rgb(27, 43, 52),
            Rgb(62, 107, 124), Rgb(91, 101, 131), Rgb(46, 109, 118), Rgb(92, 108, 102),
            Rgb(101, 100, 84), Rgb(63, 85, 125), Rgb(74, 91, 102)),
        new("violet", "暮紫", Rgb(51, 43, 66), Rgb(5, 4, 5), Rgb(101, 82, 122), Rgb(40, 33, 51),
            Rgb(91, 79, 128), Rgb(126, 76, 114), Rgb(72, 97, 132), Rgb(114, 95, 127),
            Rgb(125, 91, 76), Rgb(81, 80, 117), Rgb(96, 88, 109)),
        new("ember", "余烬", Rgb(62, 43, 39), Rgb(5, 4, 3), Rgb(112, 81, 66), Rgb(49, 33, 29),
            Rgb(121, 88, 63), Rgb(125, 73, 86), Rgb(77, 96, 111), Rgb(128, 102, 62),
            Rgb(133, 78, 53), Rgb(96, 80, 109), Rgb(98, 79, 72)),
        new("graphite", "石墨", Rgb(47, 49, 53), Rgb(4, 4, 4), Rgb(95, 99, 106), Rgb(35, 37, 40),
            Rgb(88, 98, 109), Rgb(109, 95, 110), Rgb(81, 104, 103), Rgb(111, 104, 84),
            Rgb(113, 97, 84), Rgb(93, 94, 117), Rgb(85, 86, 91))
    ]);

    public static TreemapColorScheme Resolve(string? id)
    {
        var candidate = id.AsSpan().Trim();
        foreach (var preset in Presets)
        {
            if (candidate.Equals(preset.Id.AsSpan(), StringComparison.OrdinalIgnoreCase)) return preset;
        }
        return Presets[0];
    }

    public static int CategoryIndex(string name)
    {
        var extension = Path.GetExtension(name.AsSpan());
        if (Matches(extension, ".pdf") || Matches(extension, ".doc") || Matches(extension, ".docx") ||
            Matches(extension, ".xls") || Matches(extension, ".xlsx") || Matches(extension, ".ppt") ||
            Matches(extension, ".pptx") || Matches(extension, ".txt") || Matches(extension, ".md") ||
            Matches(extension, ".csv") || Matches(extension, ".json") || Matches(extension, ".xml") ||
            Matches(extension, ".yaml") || Matches(extension, ".yml") || Matches(extension, ".log") ||
            Matches(extension, ".cs") || Matches(extension, ".cpp") || Matches(extension, ".c") ||
            Matches(extension, ".h") || Matches(extension, ".hpp") || Matches(extension, ".py") ||
            Matches(extension, ".js") || Matches(extension, ".ts") || Matches(extension, ".html") ||
            Matches(extension, ".css")) return 0;
        if (Matches(extension, ".jpg") || Matches(extension, ".jpeg") || Matches(extension, ".png") ||
            Matches(extension, ".heic") || Matches(extension, ".raw") || Matches(extension, ".cr3") ||
            Matches(extension, ".nef") || Matches(extension, ".arw") || Matches(extension, ".webp") ||
            Matches(extension, ".gif") || Matches(extension, ".svg") || Matches(extension, ".bmp") ||
            Matches(extension, ".ico") || Matches(extension, ".psd") || Matches(extension, ".tif") ||
            Matches(extension, ".tiff") || Matches(extension, ".avif")) return 1;
        if (Matches(extension, ".mp4") || Matches(extension, ".mkv") || Matches(extension, ".mov") ||
            Matches(extension, ".avi") || Matches(extension, ".webm") || Matches(extension, ".insv") ||
            Matches(extension, ".wmv") || Matches(extension, ".flv") || Matches(extension, ".m4v") ||
            Matches(extension, ".mpg") || Matches(extension, ".mpeg")) return 2;
        if (Matches(extension, ".mp3") || Matches(extension, ".flac") || Matches(extension, ".wav") ||
            Matches(extension, ".aac") || Matches(extension, ".ogg") || Matches(extension, ".m4a") ||
            Matches(extension, ".wma") || Matches(extension, ".opus") || Matches(extension, ".aiff")) return 3;
        if (Matches(extension, ".zip") || Matches(extension, ".7z") || Matches(extension, ".rar") ||
            Matches(extension, ".tar") || Matches(extension, ".gz") || Matches(extension, ".iso") ||
            Matches(extension, ".xz") || Matches(extension, ".bz2") || Matches(extension, ".zst") ||
            Matches(extension, ".tgz") || Matches(extension, ".cab") || Matches(extension, ".wim") ||
            Matches(extension, ".vhd") || Matches(extension, ".vhdx")) return 4;
        if (Matches(extension, ".exe") || Matches(extension, ".dll") || Matches(extension, ".sys") ||
            Matches(extension, ".pdb") || Matches(extension, ".msi") || Matches(extension, ".obj") ||
            Matches(extension, ".lib") || Matches(extension, ".so") || Matches(extension, ".bin") ||
            Matches(extension, ".wasm") || Matches(extension, ".apk") || Matches(extension, ".jar")) return 5;
        return 6;
    }

    private static bool Matches(ReadOnlySpan<char> extension, string candidate) =>
        extension.Equals(candidate.AsSpan(), StringComparison.OrdinalIgnoreCase);

    private static Color Rgb(byte red, byte green, byte blue) => Color.FromArgb(255, red, green, blue);
}
