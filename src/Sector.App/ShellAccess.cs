using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Sector.App;

internal static class ShellAccess
{
    public static bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static string? PickFolder(nint owner) => Pick(owner, true, false, "选择分析文件夹", null, null);
    public static string? OpenSnapshot(nint owner) => Pick(owner, false, false, "打开分析快照", "Sector 分析快照", "*.sector");
    public static string? SaveFile(nint owner, string title, string name, string description, string pattern) => Pick(owner, false, true, title, description, pattern, name);

    private static string? Pick(nint owner, bool folder, bool save, string title, string? description, string? pattern, string? name = null)
    {
        var classId = save ? new Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B") : new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
        var dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(classId)!)!;
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | 0x40u | 0x800u | (folder ? 0x20u : 0) | (save ? 0x2u : 0x1000u));
            dialog.SetTitle(title);
            if (description is not null && pattern is not null)
            {
                dialog.SetFileTypes(1, [new FilterSpec { Name = description, Pattern = pattern }]);
                dialog.SetDefaultExtension(pattern.TrimStart('*', '.'));
            }
            if (name is not null) dialog.SetFileName(name);
            if (dialog.Show(owner) < 0) return null;
            dialog.GetResult(out var result);
            try
            {
                result.GetDisplayName(0x80058000, out var pointer);
                try { return Marshal.PtrToStringUni(pointer); }
                finally { Marshal.FreeCoTaskMem(pointer); }
            }
            finally { Marshal.ReleaseComObject(result); }
        }
        finally { Marshal.ReleaseComObject(dialog); }
    }

    public static void Reveal(string path, bool directory)
    {
        if (directory && Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        else if (File.Exists(path))
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add("/select," + path); Process.Start(start);
        }
        else throw new FileNotFoundException("文件或文件夹已不存在", path);
    }

    public static void Properties(string path, nint owner)
    {
        var info = new ShellExecuteInfo { Size = Marshal.SizeOf<ShellExecuteInfo>(), Mask = 0x0000000C, Window = owner, Verb = "properties", File = path, Show = 1 };
        if (!ShellExecuteExW(ref info)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public static void CopyTextToClipboard(string text, nint owner)
    {
        ArgumentNullException.ThrowIfNull(text);
        const uint cfUnicodeText = 13;
        const uint gmemMoveable = 0x0002;
        var opened = false;
        var lastError = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (OpenClipboard(owner)) { opened = true; break; }
            lastError = Marshal.GetLastWin32Error();
            Thread.Sleep(15);
        }
        if (!opened) throw new System.ComponentModel.Win32Exception(lastError);
        try
        {
            if (!EmptyClipboard()) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var bytes = (nuint)((text.Length + 1) * sizeof(char));
            var memory = GlobalAlloc(gmemMoveable, bytes);
            if (memory == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var ownedByClipboard = false;
            try
            {
                var pointer = GlobalLock(memory);
                if (pointer == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var chars = text.ToCharArray();
                    Marshal.Copy(chars, 0, pointer, chars.Length);
                    Marshal.WriteInt16(pointer, chars.Length * sizeof(char), 0);
                }
                finally { GlobalUnlock(memory); }
                if (SetClipboardData(cfUnicodeText, memory) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                ownedByClipboard = true;
            }
            finally
            {
                if (!ownedByClipboard) GlobalFree(memory);
            }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(nint newOwner);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint memory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size; public uint Mask; public nint Window;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Verb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Parameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Directory;
        public int Show; public nint Instance; public nint IdList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
        public nint ClassKey; public uint HotKey; public nint Icon; public nint Process;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Pattern;
    }

    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint owner);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FilterSpec[] filters);
        void SetFileTypeIndex(uint index); void GetFileTypeIndex(out uint index);
        void Advise(nint events, out uint cookie); void Unadvise(uint cookie);
        void SetOptions(uint options); void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem item); void SetFolder(IShellItem item); void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name); void GetFileName(out nint name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item); void AddPlace(IShellItem item, uint placement);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(int result); void SetClientGuid(in Guid guid); void ClearClientData(); void SetFilter(nint filter);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out nint result);
        void GetParent(out IShellItem parent); void GetDisplayName(uint type, out nint name);
        void GetAttributes(uint mask, out uint attributes); void Compare(IShellItem other, uint hint, out int order);
    }
}
