using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Sector.Core;

public sealed class ScanSession : IDisposable
{
    private sealed record Batch(DiskEntry[] Entries, ScanProgress Progress);
    private readonly object _nativeGate = new();
    private nint _context;
    private int _running;
    private int _disposed;
    private int _cancelled;
    private volatile bool _paused;
    private ScanProgress _progress = new();
    private ScanSnapshot? _latest;

    public event Action<ScanSnapshot>? SnapshotChanged;
    public event Action<ScanProgress>? ProgressChanged;
    public ScanProgress Progress => Volatile.Read(ref _progress);
    public ScanSnapshot? LatestSnapshot => Volatile.Read(ref _latest);
    public bool IsRunning => Volatile.Read(ref _running) != 0;
    public bool IsPaused => _paused;
    public TimeSpan SnapshotInterval { get; set; } = TimeSpan.FromMilliseconds(500);
    public bool SkipIntermediateForMft { get; set; } = true;
    public uint WorkerCount { get; set; } = (uint)Math.Clamp(Environment.ProcessorCount, 2, 16);

    public Task<ScanSnapshot> StartAsync(string path, bool preferMft = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native disk scanning requires Windows.");
        var fullPath = Path.GetFullPath(path);
        lock (_nativeGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) throw new InvalidOperationException("A scan is already running.");
            Interlocked.Exchange(ref _cancelled, cancellationToken.IsCancellationRequested ? 1 : 0);
            _paused = false;
            Volatile.Write(ref _progress, new());
            Volatile.Write(ref _latest, null);
        }
        return Task.Run(() => RunAsync(fullPath, preferMft, cancellationToken));
    }

    private async Task<ScanSnapshot> RunAsync(string path, bool preferMft, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(SnapshotInterval.TotalMilliseconds, 100, 5000));
        var space = NativeScanner.ReadSpace(path);
        var builder = new SnapshotBuilder(path, space.VolumeRoot);
        var channel = Channel.CreateBounded<Batch>(new BoundedChannelOptions(8)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        Exception? nativeError = null;
        var result = -1;
        var consumer = Task.Run(async () =>
        {
            var lastPublish = -interval;
            var minimumInterval = interval;
            var lastProgress = new ScanProgress();
            try
            {
                await foreach (var batch in channel.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    foreach (var entry in batch.Entries) builder.Add(entry);
                    lastProgress = batch.Progress with
                    {
                        Elapsed = timer.Elapsed,
                        Phase = batch.Progress.Phase is ScanPhase.Complete or ScanPhase.Cancelled ? ScanPhase.Scanning : batch.Progress.Phase
                    };
                    Volatile.Write(ref _progress, lastProgress);
                    Notify(ProgressChanged, lastProgress);
                    var terminal = batch.Progress.Phase is ScanPhase.Complete or ScanPhase.Cancelled;
                    var publishIntermediate = !(SkipIntermediateForMft && preferMft && lastProgress.Mode != ScanMode.Directory);
                    if (publishIntermediate && !terminal && timer.Elapsed - lastPublish >= minimumInterval)
                    {
                        var buildStart = timer.Elapsed;
                        Publish(builder.Build(ToStatistics(lastProgress, space.Capacity, space.Free)));
                        lastPublish = timer.Elapsed;
                        minimumInterval = TimeSpan.FromMilliseconds(Math.Max(interval.TotalMilliseconds, (lastPublish - buildStart).TotalMilliseconds * 3));
                    }
                }
            }
            catch (Exception error)
            {
                nativeError ??= error;
                channel.Writer.TryComplete(error);
                Cancel();
            }
            var final = lastProgress with
            {
                Phase = nativeError is not null ? ScanPhase.Failed
                    : result == 0 ? ScanPhase.Complete
                    : result == 1 || Volatile.Read(ref _cancelled) != 0 ? ScanPhase.Cancelled : ScanPhase.Failed,
                Elapsed = timer.Elapsed
            };
            var snapshot = builder.Build(ToStatistics(final, space.Capacity, space.Free) with { Error = nativeError?.Message });
            builder.ReleaseBuffers();
            final = final with { Elapsed = timer.Elapsed };
            snapshot = snapshot.WithStatistics(snapshot.Stats with { Elapsed = final.Elapsed });
            Volatile.Write(ref _progress, final);
            Publish(snapshot);
            Notify(ProgressChanged, final);
            return snapshot;
        });

        using var registration = cancellationToken.Register(Cancel);
        try
        {
            await Task.Factory.StartNew(() =>
            {
                NativeScanner.Callback callback;
                unsafe { callback = Receive; }
                nint context = 0;
                try
                {
                    context = NativeScanner.Create();
                    if (context == 0) throw new InvalidOperationException("The native scanner could not be created.");
                    lock (_nativeGate)
                    {
                        _context = context;
                        if (Volatile.Read(ref _cancelled) != 0) NativeScanner.Cancel(context);
                        if (_paused) NativeScanner.Pause(context, 1);
                    }
                    result = NativeScanner.Run(context, path, preferMft ? 1 : 0, Math.Clamp(WorkerCount, 1u, 64u), callback, 0);
                    if (result < 0) nativeError ??= new IOException(Marshal.PtrToStringUni(NativeScanner.Error(context)) ?? "Disk scanning failed.");
                }
                catch (Exception error) { nativeError = error; }
                finally
                {
                    lock (_nativeGate) _context = 0;
                    if (context != 0) NativeScanner.Destroy(context);
                    GC.KeepAlive(callback);
                    channel.Writer.TryComplete();
                }

                unsafe void Receive(NativeScanner.Entry* entries, uint count, NativeScanner.Progress* nativeProgress, nint user)
                {
                    try
                    {
                        var copied = new DiskEntry[checked((int)count)];
                        for (var i = 0; i < copied.Length; i++)
                        {
                            var entry = entries[i];
                            var name = entry.Name != 0 && entry.NameLength > 0
                                ? new string((char*)entry.Name, 0, checked((int)Math.Min(entry.NameLength, 32768u))) : string.Empty;
                            copied[i] = new(entry.Id, entry.Parent, name, NativeScanner.ToLong(entry.Logical),
                                NativeScanner.ToLong(entry.Allocated), (entry.Flags & 1) != 0,
                                NativeScanner.FileTime(entry.Modified), (entry.Flags & 2) != 0, (entry.Flags & 4) != 0, (entry.Flags & 16) != 0);
                        }
                        var value = nativeProgress == null ? default : *nativeProgress;
                        var progress = new ScanProgress
                        {
                            ProcessedEntries = NativeScanner.ToLong(value.Processed), TotalEntries = NativeScanner.ToLong(value.Total),
                            Files = NativeScanner.ToLong(value.Files), Directories = NativeScanner.ToLong(value.Directories),
                            BytesRead = NativeScanner.ToLong(value.BytesRead), Skipped = value.Skipped,
                            Mode = value.Mode switch { 1 => ScanMode.Mft, 2 => ScanMode.Directory, _ => ScanMode.Unknown },
                            Phase = value.Phase switch { 0 => ScanPhase.Starting, 2 => ScanPhase.Complete, 3 => ScanPhase.Cancelled, _ => ScanPhase.Scanning },
                            Elapsed = timer.Elapsed
                        };
                        channel.Writer.WriteAsync(new(copied, progress)).AsTask().GetAwaiter().GetResult();
                    }
                    catch (Exception error)
                    {
                        nativeError ??= error;
                        Cancel();
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            return await consumer.ConfigureAwait(false);
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }

    private static ScanStatistics ToStatistics(ScanProgress progress, long capacity, long free) => new()
    {
        ProcessedEntries = progress.ProcessedEntries, TotalEntries = progress.TotalEntries, Files = progress.Files,
        Directories = progress.Directories, BytesRead = progress.BytesRead, Skipped = progress.Skipped,
        Elapsed = progress.Elapsed, Mode = progress.Mode, Phase = progress.Phase, CapacityBytes = capacity, FreeBytes = free
    };

    private void Publish(ScanSnapshot snapshot)
    {
        Volatile.Write(ref _latest, snapshot);
        Notify(SnapshotChanged, snapshot);
    }

    private static void Notify<T>(Action<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (Action<T> handler in handlers.GetInvocationList())
        {
            try { handler(value); }
            catch (Exception error) { Trace.TraceError(error.ToString()); }
        }
    }

    public void Pause(bool paused)
    {
        _paused = paused;
        lock (_nativeGate) if (_context != 0) NativeScanner.Pause(_context, paused ? 1 : 0);
    }

    public void Cancel()
    {
        Interlocked.Exchange(ref _cancelled, 1);
        lock (_nativeGate) if (_context != 0) NativeScanner.Cancel(_context);
    }

    public void Dispose()
    {
        lock (_nativeGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Cancel();
        }
    }
}
