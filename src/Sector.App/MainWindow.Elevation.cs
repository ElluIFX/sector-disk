using Microsoft.UI.Windowing;

namespace Sector.App;

internal sealed partial class MainWindow
{
    private bool _automaticElevationAttempted;
    private bool _handoffCompleted;

    internal void SuppressAutomaticElevation() => _automaticElevationAttempted = true;

    private async Task<bool> TryElevateForScanAsync(string path, bool force = false)
    {
        if (ShellAccess.IsAdministrator || !force && (_automaticElevationAttempted || !_preferences.PreferMft)) return false;
        var token = _contentOperationCancellation?.Token ?? CancellationToken.None;
        if (!force && !await ElevationCoordinator.IsNtfsVolumeRootAsync(path, token)) return false;
        _automaticElevationAttempted = true;
        SetStatusMessage("正在请求 MFT 读取权限");
        AppLog.Write($"Administrator handoff requested; process={Environment.ProcessId}");
        _preferences.LastPath = path;
        SavePreferences();
        var position = AppWindow.Position; var size = AppWindow.Size;
        var outcome = await ElevationCoordinator.TryRelaunchAsync(Environment.ProcessPath!, path,
            new(position.X, position.Y, size.Width, size.Height), force: true, cancellationToken: token);
        AppLog.Write($"Administrator handoff result={outcome.Outcome}; process={Environment.ProcessId}");
        if (outcome.Outcome == ElevationOutcome.Started)
        {
            _handoffCompleted = true;
            Close();
            return true;
        }
        if (outcome.Outcome == ElevationOutcome.Failed) AppLog.Write(outcome.Message ?? "Administrator handoff failed", outcome.Error);
        UpdateStatus();
        return false;
    }

    private async Task StartAfterHandoffAsync()
    {
        try
        {
            if (_arguments.Any(argument => argument.StartsWith("--elevated-handoff=", StringComparison.Ordinal)))
            {
                if (!ElevationCoordinator.TryReadHandoffId(_arguments, out var handoff)) { Close(); return; }
                for (var i = 0; i < 200 && _root.XamlRoot is null; i++) await Task.Delay(20);
                if (_root.XamlRoot is null || !await Task.Run(() => ElevationCoordinator.SignalReady(handoff))) { Close(); return; }
                AppLog.Write($"Administrator window accepted; process={Environment.ProcessId}");
            }
            var path = _arguments.FirstOrDefault(argument => argument.StartsWith("--path=", StringComparison.Ordinal))?[7..];
            if (path is not null) await StartScanAsync(path);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowError("无法开始分析", exception); }
    }

    private void RestoreHandoffBounds()
    {
        if (!ElevationCoordinator.TryReadWindowBounds(_arguments, out var bounds)) return;
        var rectangle = new Windows.Graphics.RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        var display = DisplayArea.GetFromRect(rectangle, DisplayAreaFallback.Nearest);
        if (display is not null)
        {
            var area = display.WorkArea;
            rectangle.Width = Math.Min(rectangle.Width, area.Width); rectangle.Height = Math.Min(rectangle.Height, area.Height);
            rectangle.X = Math.Clamp(rectangle.X, area.X, area.X + area.Width - rectangle.Width);
            rectangle.Y = Math.Clamp(rectangle.Y, area.Y, area.Y + area.Height - rectangle.Height);
        }
        AppWindow.MoveAndResize(rectangle);
    }
}
