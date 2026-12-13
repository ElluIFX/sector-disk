using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sector.Core;

namespace Sector.App;

internal sealed record FileChangeSet(DiskEntry[] Upserts, ulong[] RemovedRootIds, VolumeSpace? Space,
    string[] UnknownPaths, bool IsIncomplete);

internal static class FileChangeReader
{
    private const uint InvalidAttributes = uint.MaxValue;
    private const int MaximumEntriesPerRead = 200000;
    private const int MaximumCachedChildNames = 500000;
    private const uint FileDeleted = 0x00000200;
    private const uint NamespaceChanged = 0x00013300;
    private const ulong UnresolvedId = ulong.MaxValue;
    private static long _nextDirectoryId;

    public static Task<FileChangeSet> ReadAsync(ScanSnapshot source, FileChangeBatch batch, CancellationToken token = default) =>
        Task.Run(() => new ReadContext(source, batch, token).Read(), token);

    internal static Task<FileChangeSet> ReadWithProbeFailureAsync(ScanSnapshot source, FileChangeBatch batch,
        Func<string, int> probeFailure, CancellationToken token = default) =>
        Task.Run(() => new ReadContext(source, batch, token, probeFailure).Read(), token);

    private sealed class ReadContext(ScanSnapshot source, FileChangeBatch batch, CancellationToken token,
        Func<string, int>? probeFailure = null)
    {
        private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.RootPath));
        private readonly bool _mft = source.Stats.Mode == ScanMode.Mft;
        private readonly Dictionary<ulong, DiskEntry> _upserts = [];
        private readonly HashSet<ulong> _removed = [];
        private readonly HashSet<string> _unknown = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _visited = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _recursivelyVisited = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _safeParents = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ulong> _pathIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ulong> _verifiedParentIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ulong> _renameIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _renameRoots = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ulong, Dictionary<string, ulong>> _childNames = [];
        private readonly HashSet<ulong> _unindexedParents = [];
        private int _cachedChildNames;
        private SafeFileHandle? _volume;
        private bool _incomplete = batch.IsIncomplete || batch.RequiresResync;

        public FileChangeSet Read()
        {
            try
            {
                _pathIds[_root] = source.RootId;
                _verifiedParentIds[_root] = source.RootId;
                _safeParents.Add(_root);
                if (_mft) _volume = OpenVolume(_root);
                if (batch.Moves is { } moves)
                {
                    foreach (var move in moves)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!TryNormalize(move.OldPath, out var oldPath) || !TryNormalize(move.NewPath, out var newPath)) continue;
                        var oldId = FindSnapshotId(oldPath);
                        if (oldId == UnresolvedId) { Unknown(oldPath); continue; }
                        if (oldId == 0 || oldId == source.RootId) continue;
                        _renameIds[newPath] = oldId;
                        _renameRoots[newPath] = oldPath;
                        Visit(newPath, false);
                    }
                }
                var references = new Dictionary<ulong, FileChangeReference>();
                foreach (var reference in batch.References)
                    references[reference.Id] = references.TryGetValue(reference.Id, out var prior)
                        ? reference with { Reason = prior.Reason | reference.Reason } : reference;
                foreach (var reference in references.Values)
                {
                    token.ThrowIfCancellationRequested();
                    var known = source.TryGetNode(reference.Id, out var existing);
                    if (known && existing.IsMetadata) continue;
                    if ((reference.Reason & FileDeleted) != 0)
                    {
                        if (known) AddRemoval(reference.Id);
                        continue;
                    }
                    if (known && (reference.Reason & NamespaceChanged) == 0)
                    {
                        Visit(source.BuildPath(reference.Id), false);
                        continue;
                    }
                    var current = CurrentPath(reference.Id, out var error);
                    if (current is not null && TryNormalize(current, out var path))
                    {
                        if (known && !SamePath(source.BuildPath(reference.Id), path))
                            AddRemoval(reference.Id);
                        var recursive = reference.IsDirectory && !known;
                        Visit(path, recursive);
                    }
                    else if (known)
                    {
                        if (current is not null || IsMissingError(error))
                            AddRemoval(reference.Id);
                        else Visit(source.BuildPath(reference.Id), false);
                    }
                    else if (source.TryGetNode(reference.ParentId, out var parent) && parent.IsDirectory && !parent.IsMetadata)
                    {
                        Visit(Path.Combine(source.BuildPath(reference.ParentId), reference.Name), reference.IsDirectory);
                    }
                }
                foreach (var rawPath in batch.Paths)
                {
                    token.ThrowIfCancellationRequested();
                    if (TryNormalize(rawPath, out var path)) Visit(path, batch.Recursive
                        || (batch.RecursivePaths?.Contains(rawPath, StringComparer.OrdinalIgnoreCase) ?? false));
                }
                FinalizeJournalDeletions(references.Values);
                _removed.ExceptWith(_upserts.Keys);
                return new(_upserts.Values.ToArray(), _removed.ToArray(), ReadSpace(_root), _unknown.ToArray(), _incomplete);
            }
            finally { _volume?.Dispose(); }
        }

        private void FinalizeJournalDeletions(IEnumerable<FileChangeReference> references)
        {
            var deleted = references.Where(reference => (reference.Reason & FileDeleted) != 0
                && reference.Id != source.RootId && reference.Id < ScanSnapshot.VirtualRootId)
                .Select(reference => reference.Id).ToHashSet();
            if (deleted.Count == 0) return;
            foreach (var id in deleted) AddRemoval(id);
            var classified = new Dictionary<ulong, bool>();
            foreach (var id in _upserts.Keys.ToArray())
            {
                token.ThrowIfCancellationRequested();
                var lineage = new List<ulong>();
                var seen = new HashSet<ulong>();
                var cursor = id;
                var removed = false;
                while (cursor != 0 && cursor != source.RootId)
                {
                    token.ThrowIfCancellationRequested();
                    if (deleted.Contains(cursor)) { removed = true; break; }
                    if (classified.TryGetValue(cursor, out removed)) break;
                    if (!seen.Add(cursor)) break;
                    lineage.Add(cursor);
                    cursor = _upserts.TryGetValue(cursor, out var entry) ? entry.ParentId
                        : source.TryGetNode(cursor, out var node) ? node.ParentId : 0;
                }
                foreach (var ancestor in lineage) classified[ancestor] = removed;
                if (removed) { _upserts.Remove(id); AddRemoval(id); }
            }
        }

        private void Visit(string path, bool recursive)
        {
            var pending = new Stack<(string Path, bool Recursive)>();
            pending.Push((path, recursive));
            while (pending.TryPop(out var job))
            {
                token.ThrowIfCancellationRequested();
                if (!_visited.Add(job.Path) && (!job.Recursive || _recursivelyVisited.Contains(job.Path))) continue;
                if (_visited.Count > MaximumEntriesPerRead) { Unknown(job.Path); break; }
                var existingId = FindSnapshotId(job.Path);
                if (existingId == UnresolvedId)
                {
                    var known = _mft ? ProbePath(job.Path) : default;
                    if (known.Id != 0 && source.TryGetNode(known.Id, out _)) existingId = known.Id;
                    else { Unknown(job.Path); continue; }
                }
                if (existingId != 0 && source.TryGetNode(existingId, out var protectedNode) && protectedNode.IsMetadata) continue;
                if (!ParentsAreSafe(job.Path))
                {
                    if (existingId != 0 && !TryGetAttributes(job.Path, out _, out var pathError) && IsMissingError(pathError))
                        HandleMissing(job.Path, existingId);
                    else Unknown(job.Path);
                    continue;
                }
                var probe = ProbePath(job.Path);
                if (probe.Error != 0)
                {
                    if (IsMissingError(probe.Error)) HandleMissing(job.Path, existingId);
                    else Unknown(job.Path);
                    continue;
                }
                var isRoot = SamePath(job.Path, _root);
                var id = isRoot ? source.RootId : _mft ? probe.Id : existingId;
                if (id == 0) id = AllocateDirectoryId();
                if (id >= ScanSnapshot.VirtualRootId) { Unknown(job.Path); continue; }
                if (_mft && existingId != 0 && existingId != id) HandleDisplaced(existingId);
                if (_mft && source.TryGetNode(id, out var oldNode) && !oldNode.IsDirectory && oldNode.ParentId != 0)
                {
                    var oldPath = source.BuildPath(id);
                    if (!SamePath(oldPath, job.Path) && TryGetAttributes(oldPath, out var oldAttributes, out _)
                        && (oldAttributes & 0x10) == 0)
                    {
                        var oldProbe = ProbePath(oldPath);
                        if (oldProbe.Error == 0 && oldProbe.Id == id) { Visit(oldPath, false); continue; }
                    }
                }
                var parentId = isRoot ? 0 : EnsureParent(Path.GetDirectoryName(job.Path)!);
                if (!isRoot && parentId == 0) { Unknown(job.Path); continue; }
                source.TryGetEntry(id, out var previous);
                var logical = probe.Logical;
                var allocated = probe.Allocated;
                var incomplete = !probe.SizesKnown;
                if (probe.IsDirectory)
                {
                    if (previous.Id != 0)
                    {
                        logical = previous.LogicalBytes; allocated = previous.AllocatedBytes;
                        incomplete = previous.IsIncomplete;
                    }
                    else { incomplete = _mft; }
                }
                else if (!probe.SizesKnown)
                {
                    if (previous.Id == 0) { Unknown(job.Path); continue; }
                    logical = previous.LogicalBytes; allocated = previous.AllocatedBytes;
                    Unknown(job.Path);
                }
                var name = isRoot ? source.Root.Name : Path.GetFileName(job.Path);
                var entry = new DiskEntry(id, parentId, name, logical, allocated, probe.IsDirectory,
                    probe.ModifiedUtc, probe.IsReparsePoint, IsIncomplete: incomplete);
                _upserts[id] = entry;
                _pathIds[job.Path] = id;
                if (!probe.IsDirectory || probe.IsReparsePoint) continue;
                _verifiedParentIds[job.Path] = id;
                _safeParents.Add(job.Path);
                if ((!job.Recursive && previous.Id != 0) || isRoot || !_recursivelyVisited.Add(job.Path)) continue;
                try
                {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var child in Directory.EnumerateFileSystemEntries(job.Path, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false
                    }))
                    {
                        token.ThrowIfCancellationRequested();
                        if (pending.Count + _visited.Count >= MaximumEntriesPerRead) { Unknown(job.Path); break; }
                        names.Add(Path.GetFileName(child)); pending.Push((child, true));
                    }
                    if (existingId != 0 && source.TryGetNode(existingId, out var oldDirectory))
                    {
                        foreach (var childId in oldDirectory.Children)
                        {
                            if (!source.TryGetNode(childId, out var child) || child.IsSynthetic || child.IsMetadata || names.Contains(child.Name)) continue;
                            if (pending.Count + _visited.Count >= MaximumEntriesPerRead) { Unknown(job.Path); break; }
                            pending.Push((Path.Combine(job.Path, child.Name), true));
                        }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Unknown(job.Path);
                }
            }
        }

        private void HandleMissing(string path, ulong id)
        {
            if (id == 0 || id == source.RootId) return;
            if (!_mft) { AddRemoval(id); return; }
            var current = CurrentPath(id, out var error);
            if (current is not null)
            {
                if (TryNormalize(current, out var movedPath))
                {
                    if (!SamePath(path, movedPath)) AddRemoval(id);
                    Visit(movedPath, false);
                }
                else AddRemoval(id);
            }
            else
            {
                AddRemoval(id);
                if (!IsMissingError(error)) Unknown(path);
            }
        }

        private void HandleDisplaced(ulong id)
        {
            AddRemoval(id);
            var current = CurrentPath(id, out var error);
            if (current is not null && TryNormalize(current, out var path)) Visit(path, false);
            else if (current is not null || IsMissingError(error)) AddRemoval(id);
            else Unknown(source.BuildPath(id));
        }

        private void AddRemoval(ulong id)
        {
            if (id != source.RootId && id < ScanSnapshot.VirtualRootId) _removed.Add(id);
        }

        private ulong EnsureParent(string path)
        {
            if (_mft)
            {
                if (!TryNormalize(path, out path) || !ParentsAreSafe(path)) return 0;
                if (_verifiedParentIds.TryGetValue(path, out var verified)) return verified;
                return VerifyMftParent(path);
            }
            if (_pathIds.TryGetValue(path, out var id)) return id;
            if (!TryNormalize(path, out path) || !ParentsAreSafe(path)) return 0;
            id = FindSnapshotId(path);
            if (id == UnresolvedId)
            {
                Unknown(path); return 0;
            }
            if (id != 0) { _pathIds[path] = id; return id; }
            var probe = ProbePath(path);
            if (probe.Error != 0 || !probe.IsDirectory || probe.IsReparsePoint) { Unknown(path); return 0; }
            var parentId = EnsureParent(Path.GetDirectoryName(path)!);
            if (parentId == 0) return 0;
            id = AllocateDirectoryId();
            if (id == 0 || id >= ScanSnapshot.VirtualRootId) return 0;
            source.TryGetEntry(id, out var previous);
            _upserts[id] = new(id, parentId, Path.GetFileName(path), previous.LogicalBytes, previous.AllocatedBytes,
                true, probe.ModifiedUtc, IsIncomplete: previous.IsIncomplete);
            _pathIds[path] = id; _safeParents.Add(path);
            return id;
        }

        private ulong VerifyMftParent(string path)
        {
            token.ThrowIfCancellationRequested();
            var existingId = FindSnapshotId(path);
            var probe = ProbePath(path);
            if (probe.Error != 0 || !probe.IsDirectory || probe.IsReparsePoint
                || probe.Id == 0 || probe.Id >= ScanSnapshot.VirtualRootId)
            {
                if (existingId != 0 && existingId != UnresolvedId && IsMissingError(probe.Error))
                    HandleMissing(path, existingId);
                else Unknown(path);
                return 0;
            }
            var parentId = EnsureParent(Path.GetDirectoryName(path)!);
            if (parentId == 0) { Unknown(path); return 0; }
            var id = probe.Id;
            if (!_upserts.TryGetValue(id, out var previous)) source.TryGetEntry(id, out previous);
            var name = Path.GetFileName(path);
            if (previous.Id == 0 || previous.ParentId != parentId || !string.Equals(previous.Name, name, StringComparison.Ordinal))
            {
                _upserts[id] = new(id, parentId, name, previous.LogicalBytes, previous.AllocatedBytes,
                    true, probe.ModifiedUtc, IsMetadata: previous.IsMetadata,
                    IsIncomplete: previous.Id == 0 || previous.IsIncomplete);
            }
            _pathIds[path] = id;
            _verifiedParentIds[path] = id;
            _safeParents.Add(path);
            if (existingId != 0 && existingId != UnresolvedId && existingId != id) HandleDisplaced(existingId);
            return id;
        }

        private ulong FindSnapshotId(string path)
        {
            if (_pathIds.TryGetValue(path, out var cached)) return cached;
            if (_renameIds.TryGetValue(path, out cached)) return cached;
            var lookup = path;
            for (var remaining = _renameRoots.Count; remaining > 0; remaining--)
            {
                var replaced = false;
                foreach (var move in _renameRoots)
                {
                    if (!FileChangeMonitor.IsWithinRoot(move.Key, lookup)) continue;
                    lookup = move.Value + lookup[move.Key.Length..]; replaced = true; break;
                }
                if (!replaced) break;
            }
            var relative = Path.GetRelativePath(_root, lookup);
            if (relative == ".") return source.RootId;
            if (relative == ".." || relative.StartsWith("..\\", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return 0;
            var id = source.RootId;
            foreach (var name in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!source.TryGetNode(id, out var parent) || !parent.IsDirectory) return 0;
                if (!_childNames.TryGetValue(id, out var names))
                {
                    if (_unindexedParents.Contains(id) || parent.Children.Count > MaximumCachedChildNames - _cachedChildNames)
                    { _unindexedParents.Add(id); return UnresolvedId; }
                    names = new(StringComparer.OrdinalIgnoreCase);
                    foreach (var childId in parent.Children)
                    {
                        token.ThrowIfCancellationRequested();
                        if (source.TryGetNode(childId, out var child) && !child.IsSynthetic) names.TryAdd(child.Name, childId);
                    }
                    _childNames[id] = names;
                    _cachedChildNames += names.Count;
                }
                if (!names.TryGetValue(name, out var next)) return 0;
                id = next;
            }
            _pathIds[path] = id;
            return id;
        }

        private bool ParentsAreSafe(string path)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null || SamePath(path, _root)) return true;
            var pending = new Stack<string>();
            while (FileChangeMonitor.IsWithinRoot(_root, parent) && !_safeParents.Contains(parent))
            {
                pending.Push(parent);
                var next = Path.GetDirectoryName(parent);
                if (next is null || SamePath(next, parent)) break;
                parent = next;
            }
            while (pending.TryPop(out var directory))
            {
                if (!TryGetAttributes(directory, out var attributes, out _) || (attributes & 0x400) != 0) return false;
                _safeParents.Add(directory);
            }
            return true;
        }

        private bool TryNormalize(string value, out string path)
        {
            path = "";
            try
            {
                if (!Path.IsPathFullyQualified(value) || value.IndexOf('\0') >= 0) return false;
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
                if (!FileChangeMonitor.IsWithinRoot(_root, full)) return false;
                path = full; return true;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        }

        private ulong AllocateDirectoryId()
        {
            ulong id;
            do { id = 0x8000000000000000UL | (ulong)Interlocked.Increment(ref _nextDirectoryId); }
            while (source.TryGetNode(id, out _) || _upserts.ContainsKey(id));
            return id;
        }

        private string? CurrentPath(ulong id, out int error)
        {
            error = 0;
            if (_volume is null || _volume.IsInvalid) { error = 5; return null; }
            var descriptor = new FileIdDescriptor { Size = (uint)Marshal.SizeOf<FileIdDescriptor>(), FileId = id };
            using var handle = OpenFileById(_volume, in descriptor, 0, 7, 0, 0x02200000);
            if (handle.IsInvalid) { error = Marshal.GetLastPInvokeError(); return null; }
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) { error = length == 0 ? Marshal.GetLastPInvokeError() : 206; return null; }
            var path = buffer.ToString();
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
            return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        }

        private void Unknown(string path) { _unknown.Add(path); _incomplete = true; }
        private FileProbe ProbePath(string path) => probeFailure?.Invoke(path) is > 0 and var error ? new(Error: error) : Probe(path);
    }

    private readonly record struct FileProbe(ulong Id = 0, bool IsDirectory = false, bool IsReparsePoint = false,
        long Logical = 0, long Allocated = 0, DateTimeOffset? ModifiedUtc = null, bool SizesKnown = false, int Error = 0);

    private static FileProbe Probe(string path)
    {
        if (!TryGetAttributes(path, out var attributes, out var error)) return new(Error: error);
        using var handle = CreateFileW(path, 0x80, 7, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid) return new(Error: Marshal.GetLastPInvokeError());
        if (!GetFileInformationByHandle(handle, out var information)) return new(Error: Marshal.GetLastPInvokeError());
        var id = ((ulong)information.IndexHigh << 32) | information.IndexLow;
        var directory = (attributes & 0x10) != 0;
        var reparse = (attributes & 0x400) != 0;
        DateTimeOffset? modified = null;
        try { modified = DateTimeOffset.FromFileTime(((long)information.WriteTime.High << 32) | information.WriteTime.Low); }
        catch (ArgumentOutOfRangeException) { }
        if (directory) return new(id, true, reparse, 0, 0, modified, true, 0);
        var known = ReadSizes(path, handle, attributes, out var logical, out var allocated);
        return new(id, false, reparse, logical, allocated, modified, known, 0);
    }

    private static bool ReadSizes(string path, SafeFileHandle handle, uint attributes, out long logical, out long allocated)
    {
        logical = allocated = 0;
        if (!GetFileInformationByHandleEx(handle, 1, out var standard, (uint)Marshal.SizeOf<FileStandardInformation>())) return false;
        if (standard.EndOfFile < 0 || standard.AllocationSize < 0) return false;
        logical = standard.EndOfFile;
        allocated = standard.AllocationSize;
        if ((attributes & 0x400) != 0) return true;
        if ((attributes & 0xA00) != 0 && !CompressedSize(path, out allocated)) return false;
        var find = FindFirstStreamW(path, 0, out var stream, 0);
        if (find == new nint(-1))
        {
            var error = Marshal.GetLastPInvokeError();
            return error is 38 or 50 or 87;
        }
        try
        {
            var count = 0;
            do
            {
                if (++count > 1024) return false;
                if (stream.Name == "::$DATA") continue;
                if (!stream.Name.EndsWith(":$DATA", StringComparison.Ordinal) || stream.Size < 0) return false;
                using var streamHandle = CreateFileW(path + stream.Name, 0x80, 7, 0, 3, 0x02200000, 0);
                if (streamHandle.IsInvalid || !GetFileInformationByHandleEx(streamHandle, 1, out var streamStandard,
                    (uint)Marshal.SizeOf<FileStandardInformation>()) || streamStandard.AllocationSize < 0) return false;
                var physical = streamStandard.AllocationSize;
                if ((attributes & 0xA00) != 0 && !CompressedSize(path + stream.Name, out physical)) return false;
                logical = SaturatingAdd(logical, stream.Size); allocated = SaturatingAdd(allocated, physical);
            } while (FindNextStreamW(find, out stream));
            return Marshal.GetLastPInvokeError() == 38;
        }
        finally { FindClose(find); }
    }

    private static bool CompressedSize(string path, out long size)
    {
        Marshal.SetLastPInvokeError(0);
        var low = GetCompressedFileSizeW(path, out var high);
        if (low == uint.MaxValue && Marshal.GetLastPInvokeError() != 0) { size = 0; return false; }
        var value = ((ulong)high << 32) | low;
        size = value <= long.MaxValue ? (long)value : long.MaxValue;
        return true;
    }

    private static bool TryGetAttributes(string path, out uint attributes, out int error)
    {
        attributes = GetFileAttributesW(path);
        error = attributes == InvalidAttributes ? Marshal.GetLastPInvokeError() : 0;
        return error == 0;
    }

    private static SafeFileHandle? OpenVolume(string root)
    {
        var drive = Path.GetPathRoot(root);
        if (drive is not { Length: 3 } || drive[1] != ':') return null;
        var handle = CreateFileW(@"\\.\" + drive[..2], 0, 7, 0, 3, 0, 0);
        if (!handle.IsInvalid) return handle;
        handle.Dispose(); return null;
    }

    private static VolumeSpace? ReadSpace(string path) => GetDiskFreeSpaceExW(path, out _, out var capacity, out var free)
        && capacity <= long.MaxValue && free <= capacity ? new((long)capacity, (long)free) : null;
    private static bool IsMissingError(int error) => error is 2 or 3 or 303;
    private static bool SamePath(string left, string right) => string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
    private static long SaturatingAdd(long left, long right) => long.MaxValue - left < right ? long.MaxValue : left + right;

    [StructLayout(LayoutKind.Sequential)] private struct NativeFileTime { public uint Low; public uint High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes; public NativeFileTime CreationTime; public NativeFileTime AccessTime; public NativeFileTime WriteTime;
        public uint VolumeSerial; public uint SizeHigh; public uint SizeLow; public uint Links; public uint IndexHigh; public uint IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInformation
    {
        public long AllocationSize; public long EndOfFile; public uint Links; public byte DeletePending; public byte Directory;
    }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileIdDescriptor { [FieldOffset(0)] public uint Size; [FieldOffset(4)] public uint Type; [FieldOffset(8)] public ulong FileId; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamInformation { public long Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out FileStandardInformation information, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstStreamW(string path, int level, out StreamInformation information, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStreamW(nint find, out StreamInformation information);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint find);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volume, in FileIdDescriptor descriptor, uint access, uint share, nint security, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, out ulong capacity, out ulong free);
}
