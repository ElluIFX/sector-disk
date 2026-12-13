using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace Sector.App;

internal enum ElevationOutcome { NotRequired, Started, Cancelled, Failed }

internal readonly record struct ElevationResult(ElevationOutcome Outcome, string? Message = null, Exception? Error = null);

internal readonly record struct ElevationWindowBounds(int X, int Y, int Width, int Height)
{
    public override string ToString() => FormattableString.Invariant($"{X},{Y},{Width},{Height}");
}

internal static class ElevationCoordinator
{
    private const string HandoffPrefix = "--elevated-handoff=";
    private const string BoundsPrefix = "--window-bounds=";
    private const string ReadyPrefix = @"Local\Sector.ElevatedReady.";
    private const string AcceptedPrefix = @"Local\Sector.ElevatedAccepted.";
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AcceptanceTimeout = TimeSpan.FromSeconds(4);

    public static async Task<ElevationResult> TryRelaunchAsync(string executable, string? path,
        ElevationWindowBounds? bounds = null, bool preferMft = true, bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || IsAdministrator()) return new(ElevationOutcome.NotRequired);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!force && (!preferMft || string.IsNullOrWhiteSpace(path) ||
                !await IsNtfsVolumeRootAsync(path, cancellationToken).ConfigureAwait(false)))
                return new(ElevationOutcome.NotRequired);
            var fullExecutable = Path.GetFullPath(executable);
            var scanPath = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
            if (!await Task.Run(() => File.Exists(fullExecutable), cancellationToken).ConfigureAwait(false))
                return new(ElevationOutcome.Failed, "找不到程序文件");
            return await LaunchAndAwaitReadyAsync(fullExecutable, scanPath, bounds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(ElevationOutcome.Cancelled); }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return new(ElevationOutcome.Cancelled); }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return new(ElevationOutcome.Failed, "未能启动管理员进程", error);
        }
    }

    public static async Task<bool> IsNtfsVolumeRootAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) &&
                !fullPath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) &&
                !fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)) return false;
            return await Task.Run(() => OperatingSystem.IsWindows() && ProbeNtfsVolumeRoot(fullPath), cancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ProbeNtfsVolumeRoot(string path)
    {
        var volumePath = new StringBuilder(32768);
        if (!GetVolumePathNameW(path, volumePath, (uint)volumePath.Capacity)) return false;
        if (!string.Equals(path.TrimEnd('\\', '/'), volumePath.ToString().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return false;
        var filesystem = new StringBuilder(64);
        return GetVolumeInformationW(volumePath.ToString(), null, 0, out _, out _, out _, filesystem, (uint)filesystem.Capacity)
            && string.Equals(filesystem.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<ElevationResult> LaunchAndAwaitReadyAsync(string executable, string? path,
        ElevationWindowBounds? bounds, CancellationToken cancellationToken)
    {
        var handoff = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyPrefix + handoff, out var readyCreated);
        using var accepted = new EventWaitHandle(false, EventResetMode.ManualReset, AcceptedPrefix + handoff, out var acceptedCreated);
        if (!readyCreated || !acceptedCreated) return new(ElevationOutcome.Failed, "无法建立管理员进程连接");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        if (path is not null) start.ArgumentList.Add("--path=" + path);
        start.ArgumentList.Add(HandoffPrefix + handoff);
        if (bounds is { } value) start.ArgumentList.Add(BoundsPrefix + value);
        var launch = Task.Run(() => Process.Start(start), CancellationToken.None);
        Process? child;
        try { child = await launch.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            _ = launch.ContinueWith(static completed =>
            {
                if (completed.Status == TaskStatus.RanToCompletion) completed.Result?.Dispose();
                else if (completed.IsFaulted) _ = completed.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
        if (child is null) return new(ElevationOutcome.Failed, "未能启动管理员进程");
        using (child)
        using (var exited = new ManualResetEvent(false))
        {
            EventHandler onExited = (_, _) =>
            {
                try { exited.Set(); }
                catch (ObjectDisposedException) { }
            };
            child.Exited += onExited;
            try
            {
                child.EnableRaisingEvents = true;
                if (child.HasExited) exited.Set();
                var outcome = await Task.Run(() => WaitHandle.WaitAny([ready, exited, cancellationToken.WaitHandle], ReadyTimeout), CancellationToken.None).ConfigureAwait(false);
                if (outcome == 0)
                {
                    accepted.Set();
                    return new(ElevationOutcome.Started);
                }
                if (outcome == 2) return new(ElevationOutcome.Cancelled);
                return new(ElevationOutcome.Failed, outcome == 1 ? "管理员进程未能完成启动" : "管理员进程启动超时");
            }
            finally { child.Exited -= onExited; }
        }
    }

    public static bool SignalReady(string handoffId)
    {
        if (!OperatingSystem.IsWindows() || !IsAdministrator() || !TryNormalizeHandoffId(handoffId, out var normalized)) return false;
        try
        {
            using var ready = EventWaitHandle.OpenExisting(ReadyPrefix + normalized);
            using var accepted = EventWaitHandle.OpenExisting(AcceptedPrefix + normalized);
            if (!ready.Set()) return false;
            return accepted.WaitOne(AcceptanceTimeout);
        }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static bool TryReadHandoffId(IReadOnlyList<string> arguments, out string handoffId)
    {
        handoffId = string.Empty;
        var matches = arguments.Where(argument => argument.StartsWith(HandoffPrefix, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 && TryNormalizeHandoffId(matches[0][HandoffPrefix.Length..], out handoffId);
    }

    public static bool TryReadWindowBounds(IReadOnlyList<string> arguments, out ElevationWindowBounds bounds)
    {
        bounds = default;
        var matches = arguments.Where(argument => argument.StartsWith(BoundsPrefix, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 && TryParseWindowBounds(matches[0][BoundsPrefix.Length..], out bounds);
    }

    internal static bool TryNormalizeHandoffId(string? value, out string handoffId)
    {
        handoffId = string.Empty;
        if (value is not { Length: 32 } || !Guid.TryParseExact(value, "N", out var parsed) || parsed == Guid.Empty) return false;
        handoffId = parsed.ToString("N");
        return true;
    }

    internal static bool TryParseWindowBounds(string? value, out ElevationWindowBounds bounds)
    {
        bounds = default;
        var parts = value?.Split(',');
        if (parts is not { Length: 4 } ||
            !int.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x) ||
            !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
            x is < -131072 or > 131072 || y is < -131072 or > 131072 ||
            width is < 320 or > 32768 || height is < 240 or > 32768) return false;
        bounds = new(x, y, width, height);
        return true;
    }

    private static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volumePath, uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string rootPath, StringBuilder? label, uint labelLength,
        out uint serialNumber, out uint maximumComponentLength, out uint flags, StringBuilder filesystem, uint filesystemLength);
}
