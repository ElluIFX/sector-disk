using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Sector.App;

internal static class ShellFileLauncher
{
    private const int Cancelled = unchecked((int)0x800704C7);
    private const int Aborted = unchecked((int)0x80004004);

    public static Task OpenAsync(string path, nint owner, bool chooseApplication)
        => RunOnStaAsync(() => OpenOnSta(ValidateFile(path), owner, chooseApplication));

    public static Task OpenUriAsync(Uri uri, nint owner)
        => RunOnStaAsync(() => OpenUriOnSta(ValidateUri(uri), owner));

    internal static Task RunOnStaAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var thread = new Thread(() =>
            {
                try { action(); completion.TrySetResult(); }
                catch (Exception exception) { completion.TrySetException(exception); }
            }) { Name = "Sector file activation", IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch (Exception exception) { completion.TrySetException(exception); }
        return completion.Task;
    }

    private static string ValidateFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || path.Length > 32767)
            throw new ArgumentException("A fully qualified file path is required.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The file does not exist or cannot be accessed.", fullPath);
        return fullPath;
    }

    private static string ValidateUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("An absolute HTTP or HTTPS URI is required.", nameof(uri));
        return uri.AbsoluteUri;
    }

    private static void OpenOnSta(string path, nint owner, bool chooseApplication)
    {
        var initialized = CoInitializeEx(0, 0x6);
        Marshal.ThrowExceptionForHR(initialized);
        try
        {
            if (ShellAccess.IsAdministrator)
            {
                ExecuteFromExplorer(path, chooseApplication ? "openas" : "");
                return;
            }
            if (chooseApplication)
            {
                var info = new OpenAsInfo { File = path, Class = null, Flags = 0x4 };
                ThrowUnlessCancelled(SHOpenWithDialog(owner, in info));
                return;
            }
            var execute = new ShellExecuteInfo
            {
                Size = Marshal.SizeOf<ShellExecuteInfo>(), Mask = 0x00000100 | 0x00000400 | 0x04000000,
                Owner = owner, File = path, Verb = null, Directory = Path.GetDirectoryName(path), Show = 1
            };
            if (ShellExecuteExW(ref execute)) return;
            var error = Marshal.GetLastWin32Error();
            if (error != 1223) throw new Win32Exception(error);
        }
        catch (COMException exception) when (exception.HResult is Cancelled or Aborted) { }
        finally { CoUninitialize(); }
    }

    private static void ExecuteFromExplorer(string path, string verb)
        => ExecuteFromExplorer(path, verb, Path.GetDirectoryName(path) ?? "");

    private static void OpenUriOnSta(string uri, nint owner)
    {
        var initialized = CoInitializeEx(0, 0x6);
        Marshal.ThrowExceptionForHR(initialized);
        try
        {
            if (ShellAccess.IsAdministrator)
            {
                ExecuteFromExplorer(uri, "", "");
                return;
            }
            var execute = new ShellExecuteInfo
            {
                Size = Marshal.SizeOf<ShellExecuteInfo>(), Mask = 0x00000100 | 0x00000400 | 0x04000000,
                Owner = owner, File = uri, Verb = null, Directory = null, Show = 1
            };
            if (ShellExecuteExW(ref execute)) return;
            var error = Marshal.GetLastWin32Error();
            if (error != 1223) throw new Win32Exception(error);
        }
        catch (COMException exception) when (exception.HResult is Cancelled or Aborted) { }
        finally { CoUninitialize(); }
    }

    private static void ExecuteFromExplorer(string target, string verb, string directory)
    {
        using var dispatcher = GetExplorerDispatcher();
        ((dynamic)dispatcher.Application).ShellExecute(target, "", directory, verb, 1);
    }

    private static ExplorerDispatcher GetExplorerDispatcher()
    {
        object? windows = null, desktop = null, browserObject = null, viewObject = null, folder = null, application = null;
        try
        {
            windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!)!;
            object location = 0, locationRoot = null!;
            desktop = ((dynamic)windows).FindWindowSW(ref location, ref locationRoot, 8, out int _, 1);
            if (desktop is null) throw new InvalidOperationException("The current user's desktop Explorer is unavailable.");
            var service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
            var browserId = typeof(IShellBrowser).GUID;
            Marshal.ThrowExceptionForHR(((IServiceProvider)desktop).QueryService(in service, in browserId, out browserObject));
            if (browserObject is not IShellBrowser browser) throw new InvalidOperationException("Explorer did not expose its desktop browser.");
            Marshal.ThrowExceptionForHR(browser.QueryActiveShellView(out var view));
            viewObject = view;
            if (view is null) throw new InvalidOperationException("Explorer did not expose its desktop view.");
            var dispatch = new Guid("00020400-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(view.GetItemObject(0, in dispatch, out folder));
            if (folder is null) throw new InvalidOperationException("Explorer did not expose desktop automation.");
            application = ((dynamic)folder).Application;
            if (application is null) throw new InvalidOperationException("Explorer did not expose its Shell dispatcher.");
            return new(application, [application, folder, viewObject, browserObject, desktop, windows]);
        }
        catch
        {
            ReleaseComReferences([application, folder, viewObject, browserObject, desktop, windows]);
            throw;
        }
    }

    private sealed class ExplorerDispatcher(object application, object?[] references) : IDisposable
    {
        public object Application { get; } = application;
        public void Dispose() => ReleaseComReferences(references);
    }

    private static void ReleaseComReferences(object?[] references)
    {
        var released = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var value in references)
            if (value is not null && Marshal.IsComObject(value) && released.Add(value)) Marshal.ReleaseComObject(value);
    }

    private static void ThrowUnlessCancelled(int result)
    {
        if (result is Cancelled or Aborted) return;
        Marshal.ThrowExceptionForHR(result);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size; public uint Mask; public nint Owner;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Verb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Parameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Directory;
        public int Show; public nint Instance; public nint IdList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
        public nint ClassKey; public uint HotKey; public nint IconOrMonitor; public nint Process;
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(in Guid service, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out nint window);
        [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
        [PreserveSig] int InsertMenus(nint menu, nint widths);
        [PreserveSig] int SetMenu(nint menu, nint resource, nint activeWindow);
        [PreserveSig] int RemoveMenus(nint menu);
        [PreserveSig] int SetStatusText([MarshalAs(UnmanagedType.LPWStr)] string? text);
        [PreserveSig] int EnableModeless([MarshalAs(UnmanagedType.Bool)] bool enabled);
        [PreserveSig] int TranslateAccelerator(nint message, ushort id);
        [PreserveSig] int BrowseObject(nint item, uint flags);
        [PreserveSig] int GetViewStateStream(uint mode, out nint stream);
        [PreserveSig] int GetControlWindow(uint id, out nint window);
        [PreserveSig] int SendControlMessage(uint id, uint message, nuint wParam, nint lParam, out nint result);
        [PreserveSig] int QueryActiveShellView(out IShellView? view);
        [PreserveSig] int OnViewWindowActive(IShellView view);
        [PreserveSig] int SetToolbarItems(nint buttons, uint count, uint flags);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig] int GetWindow(out nint window);
        [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
        [PreserveSig] int TranslateAccelerator(nint message);
        [PreserveSig] int EnableModeless([MarshalAs(UnmanagedType.Bool)] bool enabled);
        [PreserveSig] int Activate(uint state);
        [PreserveSig] int Refresh();
        [PreserveSig] int CreateViewWindow(nint previous, nint settings, nint browser, nint bounds, out nint window);
        [PreserveSig] int DestroyViewWindow();
        [PreserveSig] int GetCurrentInfo(nint settings);
        [PreserveSig] int AddPropertySheetPages(uint reserved, nint callback, nint parameter);
        [PreserveSig] int SaveViewState();
        [PreserveSig] int SelectItem(nint item, uint flags);
        [PreserveSig] int GetItemObject(uint item, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? result);
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHOpenWithDialog(nint owner, in OpenAsInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);
}
