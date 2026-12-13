using System.Text.Json;
using Microsoft.UI.Xaml;
using Sector.Core;

namespace Sector.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => AppLog.Write("Unhandled UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("Fatal exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Write("Unobserved task", e.Exception); e.SetObserved(); };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        try
        {
            var deleteWorker = arguments.FirstOrDefault(a => a.StartsWith("--delete-worker=", StringComparison.Ordinal));
            if (deleteWorker is not null)
            {
                await ShellItemActions.RunDetachedDeleteWorkerAsync(deleteWorker[16..]);
                Exit();
                return;
            }
            var scan = arguments.FirstOrDefault(a => a.StartsWith("--scan=", StringComparison.Ordinal));
            if (scan is not null)
            {
                await RunScanCommandAsync(scan[7..], arguments);
                Exit();
                return;
            }
            var startupElevation = await TryElevateAtStartupAsync(arguments);
            if (startupElevation.Started)
            {
                Exit();
                return;
            }
            _window = new MainWindow(arguments);
            if (startupElevation.Attempted) _window.SuppressAutomaticElevation();
            _window.Activate();
            _window.Start();
        }
        catch (Exception exception)
        {
            AppLog.Write("Application startup failed", exception);
            Exit();
        }
    }

    private static async Task<(bool Started, bool Attempted)> TryElevateAtStartupAsync(string[] arguments)
    {
        if (ShellAccess.IsAdministrator
            || arguments.Any(argument => argument.StartsWith("--elevated-handoff=", StringComparison.Ordinal))) return (false, false);
        var preferences = AppPreferences.Load();
        if (!preferences.PreferMft) return (false, false);
        var explicitPath = arguments.FirstOrDefault(argument => argument.StartsWith("--path=", StringComparison.Ordinal))?[7..];
        var candidate = explicitPath ?? preferences.LastPath;
        if (!await ElevationCoordinator.IsNtfsVolumeRootAsync(candidate)) return (false, false);
        AppLog.Write($"Startup administrator handoff requested; process={Environment.ProcessId}");
        ElevationResult outcome;
        try { outcome = await ElevationCoordinator.TryRelaunchAsync(Environment.ProcessPath!, explicitPath, force: true); }
        catch (Exception exception)
        {
            AppLog.Write("Startup administrator handoff failed", exception);
            return (false, true);
        }
        AppLog.Write($"Startup administrator handoff result={outcome.Outcome}; process={Environment.ProcessId}");
        if (outcome.Outcome == ElevationOutcome.Failed)
            AppLog.Write(outcome.Message ?? "Startup administrator handoff failed", outcome.Error);
        return (outcome.Outcome == ElevationOutcome.Started, true);
    }

    private static async Task RunScanCommandAsync(string path, string[] arguments)
    {
        var output = arguments.FirstOrDefault(a => a.StartsWith("--output=", StringComparison.Ordinal))?[9..]
            ?? Path.Combine(AppLog.DirectoryPath, "scan-result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var publications = 0;
        using var session = new ScanSession();
        session.SnapshotChanged += _ => Interlocked.Increment(ref publications);
        try
        {
            var snapshot = await session.StartAsync(path, !arguments.Contains("--enumerate"));
            await SnapshotStore.ExportAsync(snapshot, output + ".sector");
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                Success = snapshot.Stats.IsComplete, ElapsedSeconds = watch.Elapsed.TotalSeconds, Publications = publications,
                NodeCount = snapshot.Nodes.Count, Statistics = snapshot.Stats,
                RootLogicalBytes = snapshot.Root.LogicalBytes, RootAllocatedBytes = snapshot.Root.AllocatedBytes
            }, new JsonSerializerOptions { WriteIndented = true, MaxDepth = 64 }));
        }
        catch (Exception exception)
        {
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Success = false, Error = exception.ToString() }));
        }
    }
}

internal static class AppLog
{
    private static readonly object Gate = new();
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sector");
    public static void Write(string message, Exception? exception = null)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                File.AppendAllText(Path.Combine(DirectoryPath, "app.log"), $"{DateTimeOffset.Now:O} {message}{(exception is null ? "" : "\n" + exception)}\n");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
