using Microsoft.UI.Xaml.Controls;
using Sector.Core;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private bool ShouldOpenFileOnDoubleClick(ScanSnapshot source, ulong id) => _preferences.OpenFilesOnDoubleClick
        && source.TryGetNode(id, out var node) && !node.IsDirectory && !node.IsSynthetic;

    private void OpenFileFromDoubleClick(ulong id)
    {
        if (_snapshot is not { } source || !ShouldOpenFileOnDoubleClick(source, id)) return;
        _ = OpenFileAsync(source.BuildPath(id), false);
    }

    private async Task OpenFileFromContextAsync(MenuFlyout menu, string path, bool chooseApplication)
    {
        try { await HideItemMenuAsync(menu); await OpenFileAsync(path, chooseApplication); }
        catch (Exception exception) { ShowError(chooseApplication ? "无法选择打开方式" : "无法打开文件", exception); }
    }

    private async Task OpenFileAsync(string path, bool chooseApplication)
    {
        if (_closing) return;
        _map.DismissHoverName();
        var owner = Handle;
        try { await ShellFileLauncher.OpenAsync(path, owner, chooseApplication); }
        catch (Exception exception) { if (!_closing) ShowError(chooseApplication ? "无法选择打开方式" : "无法打开文件", exception); }
    }
}
