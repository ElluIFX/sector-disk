using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sector.Core;

namespace Sector.App;

internal readonly record struct FileChangeReference(ulong Id, ulong ParentId, string Name, uint Reason, bool IsDirectory);
internal readonly record struct FileChangeMove(string OldPath, string NewPath);

internal sealed record FileChangeBatch(string[] Paths, FileChangeReference[] References,
    bool RequiresResync = false, bool IsIncomplete = false, bool Recursive = false, FileChangeMove[]? Moves = null,
    string[]? RecursivePaths = null)
{
    public static FileChangeBatch FromPaths(IEnumerable<string> paths, bool recursive = true) =>
        new(paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), [], Recursive: recursive);

    public static FileChangeBatch Combine(IEnumerable<FileChangeBatch> batches)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recursive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var references = new Dictionary<ulong, FileChangeReference>();
        var moves = new HashSet<FileChangeMove>();
        var resync = false; var incomplete = false;
        foreach (var batch in batches)
        {
            resync |= batch.RequiresResync; incomplete |= batch.IsIncomplete;
            foreach (var path in batch.Paths)
            {
                paths.Add(path);
                if (batch.Recursive) recursive.Add(path);
            }
            foreach (var path in batch.RecursivePaths ?? []) recursive.Add(path);
            foreach (var reference in batch.References)
            {
                references[reference.Id] = references.TryGetValue(reference.Id, out var prior)
                    ? reference with { Reason = prior.Reason | reference.Reason } : reference;
            }
            foreach (var move in batch.Moves ?? []) moves.Add(move);
        }
        return new(paths.ToArray(), references.Values.ToArray(), resync, incomplete, Moves: moves.ToArray(), RecursivePaths: recursive.ToArray());
    }
}

internal sealed class FileChangeMonitor(string rootPath, ScanMode mode) : IAsyncDisposable, IDisposable
{
    private const int MaximumPendingPaths = 16384;
    private const int MaximumReferencesPerBatch = 4096;
    private const uint ObservedJournalReasons = 0x0037B377;
    private readonly string _rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileChangeMove> _moves = [];
    private FileSystemWatcher? _watcher;
    private Task? _worker;
    private bool _overflow;
    private bool _disposed;
    private bool _usesJournal;
    private bool _isReady;

    public event Action<FileChangeBatch>? Changed;
    public bool UsesJournal => Volatile.Read(ref _usesJournal);
    public Task Ready => _ready.Task;
    public bool IsReady => Volatile.Read(ref _isReady);

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _worker ??= Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            if (mode == ScanMode.Mft && TryOpenJournal(_rootPath, out var journal))
            {
                Volatile.Write(ref _usesJournal, true);
                Volatile.Write(ref _isReady, true);
                _ready.TrySetResult(true);
                using (journal)
                {
                    try { await ReadJournalAsync(journal, _cancellation.Token).ConfigureAwait(false); return; }
                    catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { return; }
                    catch (Exception error) when (error is IOException or Win32Exception or InvalidDataException)
                    {
                        Volatile.Write(ref _usesJournal, false);
                        Volatile.Write(ref _isReady, false);
                        Publish(new([], [], RequiresResync: true, IsIncomplete: true));
                        AppLog.Write("Change journal unavailable; continuing with filesystem notifications", error);
                    }
                }
            }
            await WatchPathsAsync(_cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            Volatile.Write(ref _isReady, false);
            _ready.TrySetResult(false);
            if (!_cancellation.IsCancellationRequested) Publish(new([], [], RequiresResync: true, IsIncomplete: true));
        }
    }

    private async Task ReadJournalAsync(Journal journal, CancellationToken token)
    {
        var buffer = new byte[256 * 1024];
        var references = new Dictionary<ulong, FileChangeReference>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            for (var page = 0; page < 32; page++)
            {
                var request = new ReadJournalData { StartUsn = journal.Cursor, ReasonMask = ObservedJournalReasons, JournalId = journal.Id };
                if (!ReadJournal(journal.Handle, 0x000900BB, in request, (uint)Marshal.SizeOf<ReadJournalData>(), buffer,
                    (uint)buffer.Length, out var returned, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (returned < 8 || returned > buffer.Length) throw new InvalidDataException("The change journal returned an invalid buffer.");
                var next = BinaryPrimitives.ReadInt64LittleEndian(buffer);
                if (next < journal.Cursor) throw new InvalidDataException("The change journal cursor moved backwards.");
                var offset = 8;
                while (offset < returned)
                {
                    if (returned - offset < 8) throw new InvalidDataException("The change journal record is truncated.");
                    var span = buffer.AsSpan(offset, (int)returned - offset);
                    var length = BinaryPrimitives.ReadUInt32LittleEndian(span);
                    var version = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
                    if (length < 8 || length > span.Length) throw new InvalidDataException("The change journal record has an invalid length.");
                    if (version != 2 || length < 60) throw new InvalidDataException("The change journal record version is unsupported.");
                    var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[56..]);
                    var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[58..]);
                    if ((nameLength & 1) != 0 || nameOffset < 60 || nameOffset + nameLength > length)
                        throw new InvalidDataException("The change journal filename is invalid.");
                    var reference = new FileChangeReference(BinaryPrimitives.ReadUInt64LittleEndian(span[8..]),
                        BinaryPrimitives.ReadUInt64LittleEndian(span[16..]), Encoding.Unicode.GetString(span.Slice(nameOffset, nameLength)),
                        BinaryPrimitives.ReadUInt32LittleEndian(span[40..]), (BinaryPrimitives.ReadUInt32LittleEndian(span[52..]) & 0x10) != 0);
                    references[reference.Id] = references.TryGetValue(reference.Id, out var prior)
                        ? reference with { Reason = prior.Reason | reference.Reason } : reference;
                    if (references.Count >= MaximumReferencesPerBatch)
                    {
                        Publish(new([], references.Values.ToArray()));
                        references.Clear();
                    }
                    offset += (int)length;
                }
                var advanced = next != journal.Cursor;
                journal.Cursor = next;
                if (!advanced || returned == 8) break;
            }
            if (references.Count > 0)
            {
                Publish(new([], references.Values.ToArray()));
                references.Clear();
            }
            await Task.Delay(500, token).ConfigureAwait(false);
        }
    }

    private async Task WatchPathsAsync(CancellationToken token)
    {
        var watcher = new FileSystemWatcher(_rootPath)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes
        };
        watcher.Created += OnPathChanged;
        watcher.Deleted += OnPathChanged;
        watcher.Changed += OnPathChanged;
        watcher.Renamed += OnRenamed;
        watcher.Error += OnWatcherError;
        lock (_gate)
        {
            if (_disposed) { watcher.Dispose(); return; }
            _watcher = watcher;
            watcher.EnableRaisingEvents = true;
            Volatile.Write(ref _isReady, true);
            _ready.TrySetResult(true);
        }
        try
        {
            while (true)
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                FileChangeBatch? batch = null;
                lock (_gate)
                {
                    if (_paths.Count > 0 || _overflow)
                    {
                        batch = new(_paths.ToArray(), [], RequiresResync: _overflow, IsIncomplete: _overflow, Moves: _moves.ToArray());
                        _paths.Clear(); _moves.Clear(); _overflow = false;
                    }
                }
                if (batch is not null) Publish(batch);
            }
        }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_watcher, watcher)) _watcher = null; }
            watcher.Dispose();
        }
    }

    private void OnPathChanged(object sender, FileSystemEventArgs args) => AddPath(args.FullPath);

    private void OnRenamed(object sender, RenamedEventArgs args)
    {
        lock (_gate)
        {
            AddPathLocked(args.OldFullPath); AddPathLocked(args.FullPath);
            if (_moves.Count < MaximumPendingPaths) _moves.Add(new(args.OldFullPath, args.FullPath)); else _overflow = true;
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs args)
    {
        lock (_gate) { if (!_disposed) _overflow = true; }
    }

    private void AddPath(string path) { lock (_gate) AddPathLocked(path); }

    private void AddPathLocked(string path)
    {
        if (_disposed || !IsWithinRoot(_rootPath, path)) return;
        if (_paths.Count < MaximumPendingPaths) _paths.Add(path); else _overflow = true;
    }

    private void Publish(FileChangeBatch batch)
    {
        if (_cancellation.IsCancellationRequested) return;
        try { Changed?.Invoke(batch); }
        catch (Exception error) { AppLog.Write("Filesystem monitor consumer failed", error); }
    }

    internal static bool IsWithinRoot(string root, string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(root);
        return string.Equals(prefix, Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(prefix.EndsWith(Path.DirectorySeparatorChar) ? prefix : prefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryOpenJournal(string root, out Journal journal)
    {
        journal = null!;
        var drive = Path.GetPathRoot(root);
        if (drive is not { Length: 3 } || drive[1] != ':') return false;
        var handle = CreateFileW(@"\\.\" + drive[..2], 0x80000000, 7, 0, 3, 0, 0);
        if (handle.IsInvalid) { handle.Dispose(); return false; }
        var buffer = new byte[128];
        if (!QueryJournal(handle, 0x000900F4, 0, 0, buffer, (uint)buffer.Length, out var returned, 0) || returned < 56)
        { handle.Dispose(); return false; }
        journal = new(handle, BinaryPrimitives.ReadUInt64LittleEndian(buffer), BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(16)));
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _cancellation.Cancel();
            Volatile.Write(ref _isReady, false);
            _ready.TrySetCanceled(_cancellation.Token);
            _watcher?.Dispose(); _watcher = null;
            _paths.Clear(); _moves.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_worker is not null) await _worker.ConfigureAwait(false);
        _cancellation.Dispose();
    }

    private sealed class Journal(SafeFileHandle handle, ulong id, long cursor) : IDisposable
    {
        public SafeFileHandle Handle { get; } = handle;
        public ulong Id { get; } = id;
        public long Cursor { get; set; } = cursor;
        public void Dispose() => Handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReadJournalData
    {
        public long StartUsn; public uint ReasonMask; public uint ReturnOnlyOnClose;
        public ulong Timeout; public ulong BytesToWaitFor; public ulong JournalId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryJournal(SafeFileHandle handle, uint code, nint input, uint inputSize, byte[] output, uint outputSize, out uint returned, nint overlapped);
    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadJournal(SafeFileHandle handle, uint code, in ReadJournalData input, uint inputSize, byte[] output, uint outputSize, out uint returned, nint overlapped);
}
