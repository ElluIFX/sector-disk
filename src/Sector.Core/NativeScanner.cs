using System.Runtime.InteropServices;

namespace Sector.Core;

internal static unsafe class NativeScanner
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Entry
    {
        public ulong Id, Parent, Logical, Allocated, Modified;
        public uint Attributes, Flags;
        public nint Name;
        public uint NameLength, Links;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Progress
    {
        public ulong Processed, Total, Files, Directories, BytesRead;
        public uint Mode, Phase, Skipped, Reserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void Callback(Entry* entries, uint count, Progress* progress, nint user);

    [DllImport("Sector.Native.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sector_scan_create")]
    internal static extern nint Create();
    [DllImport("Sector.Native.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, EntryPoint = "sector_scan_run")]
    internal static extern int Run(nint context, string path, int preferMft, uint threads, Callback callback, nint user);
    [DllImport("Sector.Native.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sector_scan_pause")]
    internal static extern void Pause(nint context, int paused);
    [DllImport("Sector.Native.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sector_scan_cancel")]
    internal static extern void Cancel(nint context);
    [DllImport("Sector.Native.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sector_scan_destroy")]
    internal static extern void Destroy(nint context);
    [DllImport("Sector.Native.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sector_scan_error")]
    internal static extern nint Error(nint context);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, out ulong capacity, out ulong free);

    internal static (long Capacity, long Free, bool VolumeRoot) ReadSpace(string path)
    {
        if (!OperatingSystem.IsWindows()) return default;
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root)) return default;
        var isRoot = string.Equals(path.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        return GetDiskFreeSpaceExW(root, out _, out var capacity, out var free)
            ? (ToLong(capacity), ToLong(free), isRoot) : (0, 0, isRoot);
    }

    internal static long ToLong(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;
    internal static DateTimeOffset? FileTime(ulong value)
    {
        if (value == 0 || value > long.MaxValue) return null;
        try { return DateTimeOffset.FromFileTime((long)value); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
