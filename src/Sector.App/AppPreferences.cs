using System.Security;
using System.Text.Json;
using Microsoft.Win32;

namespace Sector.App;

internal sealed class AppPreferences
{
    internal const string RegistrySubKey = @"Software\SectorDisk";
    private const int SchemaVersion = 1;
    private const int MaximumLegacyBytes = 262144;
    private static readonly JsonSerializerOptions LegacyOptions = new() { PropertyNameCaseInsensitive = true, MaxDepth = 16 };

    public int Detail { get; set; } = 8;
    public int SmallFileThreshold { get; set; } = 32;
    public bool ShowFreeSpace { get; set; }
    public bool UseAllocatedBytes { get; set; } = true;
    public bool PreferMft { get; set; } = true;
    public bool MonitorChanges { get; set; } = true;
    public bool Animate { get; set; } = true;
    public int AnimationSpeed { get; set; } = 1;
    public int HoverHighlightStyle { get; set; } = 1;
    public bool ShowHoverNames { get; set; } = true;
    public bool BoldFolderTitles { get; set; } = true;
    public int DepthDimming { get; set; } = 1;
    public bool UseSystemContextMenu { get; set; }
    public bool OpenFilesOnDoubleClick { get; set; }
    public int Workers { get; set; } = 16;
    public string LastPath { get; set; } = "C:\\";
    public string ColorScheme { get; set; } = "mineral";

    private static string LegacyFilePath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "Sector.settings.json");

    public static AppPreferences Load() => LoadFrom(RegistrySubKey, LegacyFilePath);

    internal static AppPreferences LoadFrom(string registrySubKey, string? legacyJsonPath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(registrySubKey);
            if (key is not null && key.ValueCount > 0)
            {
                var defaults = new AppPreferences();
                var preferences = new AppPreferences
                {
                    Detail = ReadInteger(key, nameof(Detail), defaults.Detail),
                    SmallFileThreshold = ReadInteger(key, nameof(SmallFileThreshold), defaults.SmallFileThreshold),
                    Workers = ReadInteger(key, nameof(Workers), defaults.Workers),
                    ShowFreeSpace = ReadBoolean(key, nameof(ShowFreeSpace), defaults.ShowFreeSpace),
                    UseAllocatedBytes = ReadBoolean(key, nameof(UseAllocatedBytes), defaults.UseAllocatedBytes),
                    PreferMft = ReadBoolean(key, nameof(PreferMft), defaults.PreferMft),
                    MonitorChanges = ReadBoolean(key, nameof(MonitorChanges), defaults.MonitorChanges),
                    Animate = ReadBoolean(key, nameof(Animate), defaults.Animate),
                    AnimationSpeed = ReadInteger(key, nameof(AnimationSpeed), defaults.AnimationSpeed),
                    HoverHighlightStyle = ReadInteger(key, nameof(HoverHighlightStyle), defaults.HoverHighlightStyle),
                    ShowHoverNames = ReadBoolean(key, nameof(ShowHoverNames), defaults.ShowHoverNames),
                    BoldFolderTitles = ReadBoolean(key, nameof(BoldFolderTitles), defaults.BoldFolderTitles),
                    DepthDimming = ReadInteger(key, nameof(DepthDimming), defaults.DepthDimming),
                    UseSystemContextMenu = ReadBoolean(key, nameof(UseSystemContextMenu), defaults.UseSystemContextMenu),
                    OpenFilesOnDoubleClick = ReadBoolean(key, nameof(OpenFilesOnDoubleClick), defaults.OpenFilesOnDoubleClick),
                    LastPath = ReadString(key, nameof(LastPath), defaults.LastPath),
                    ColorScheme = ReadString(key, nameof(ColorScheme), defaults.ColorScheme)
                };
                preferences.Normalize();
                return preferences;
            }
        }
        catch (Exception exception) when (IsSettingsError(exception))
        {
            AppLog.Write("Could not read registry preferences", exception);
            return new();
        }

        if (string.IsNullOrWhiteSpace(legacyJsonPath) || !File.Exists(legacyJsonPath)) return new();
        var migrated = new AppPreferences();
        try
        {
            if (new FileInfo(legacyJsonPath).Length > MaximumLegacyBytes) throw new InvalidDataException("The legacy preferences file exceeds its supported size.");
            migrated = JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(legacyJsonPath), LegacyOptions) ?? new();
            migrated.UseSystemContextMenu = false;
            migrated.OpenFilesOnDoubleClick = false;
            migrated.Normalize();
        }
        catch (Exception exception) when (IsSettingsError(exception) || exception is JsonException)
        {
            AppLog.Write("Could not migrate legacy preferences", exception);
        }
        migrated.SaveTo(registrySubKey);
        return migrated;
    }

    public void Save() => SaveTo(RegistrySubKey);

    internal void SaveTo(string registrySubKey)
    {
        Normalize();
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(registrySubKey, true);
            key.SetValue(nameof(Detail), Detail, RegistryValueKind.DWord);
            key.SetValue(nameof(SmallFileThreshold), SmallFileThreshold, RegistryValueKind.DWord);
            key.SetValue(nameof(Workers), Workers, RegistryValueKind.DWord);
            key.SetValue(nameof(ShowFreeSpace), ShowFreeSpace ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(UseAllocatedBytes), UseAllocatedBytes ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(PreferMft), PreferMft ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(MonitorChanges), MonitorChanges ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(Animate), Animate ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(AnimationSpeed), AnimationSpeed, RegistryValueKind.DWord);
            key.SetValue(nameof(HoverHighlightStyle), HoverHighlightStyle, RegistryValueKind.DWord);
            key.SetValue(nameof(ShowHoverNames), ShowHoverNames ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(BoldFolderTitles), BoldFolderTitles ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(DepthDimming), DepthDimming, RegistryValueKind.DWord);
            key.SetValue(nameof(UseSystemContextMenu), UseSystemContextMenu ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(OpenFilesOnDoubleClick), OpenFilesOnDoubleClick ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue(nameof(LastPath), LastPath, RegistryValueKind.String);
            key.SetValue(nameof(ColorScheme), ColorScheme, RegistryValueKind.String);
            key.SetValue(nameof(SchemaVersion), SchemaVersion, RegistryValueKind.DWord);
        }
        catch (Exception exception) when (IsSettingsError(exception))
        {
            AppLog.Write("Could not save registry preferences", exception);
        }
    }

    private void Normalize()
    {
        Detail = Math.Clamp(Detail, 1, 8);
        SmallFileThreshold = Math.Clamp(SmallFileThreshold, 12, 160);
        Workers = Math.Clamp(Workers, 1, 16);
        DepthDimming = Math.Clamp(DepthDimming, 0, 2);
        AnimationSpeed = Math.Clamp(AnimationSpeed, 0, 2);
        HoverHighlightStyle = Math.Clamp(HoverHighlightStyle, 0, 2);
        if (string.IsNullOrWhiteSpace(LastPath) || LastPath.Length > 32768 || LastPath.Contains('\0') || !Path.IsPathFullyQualified(LastPath))
            LastPath = "C:\\";
        if (ColorScheme is not ("mineral" or "ocean" or "forest" or "sand" or "glacier" or "violet" or "ember" or "graphite")) ColorScheme = "mineral";
    }

    private static int ReadInteger(RegistryKey key, string name, int fallback)
        => ReadValue(key, name, RegistryValueKind.DWord) is int value ? value : fallback;

    private static bool ReadBoolean(RegistryKey key, string name, bool fallback)
        => ReadValue(key, name, RegistryValueKind.DWord) is int value && value is 0 or 1 ? value == 1 : fallback;

    private static string ReadString(RegistryKey key, string name, string fallback)
        => ReadValue(key, name, RegistryValueKind.String) is string value ? value : fallback;

    private static object? ReadValue(RegistryKey key, string name, RegistryValueKind expected)
    {
        try
        {
            return key.GetValueKind(name) == expected ? key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null;
        }
        catch (IOException) { return null; }
    }

    private static bool IsSettingsError(Exception exception)
        => exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException;
}
