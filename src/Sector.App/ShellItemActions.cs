using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Sector.App;

internal readonly record struct ShellDeleteResult(bool Completed, bool Cancelled, bool MayHaveChanged = false,
    string[]? RecycledPaths = null, Exception? Error = null);

internal sealed record DetachedDeleteRequest(string Path, bool Permanent, string ResultPath, bool Confirmed = true);
internal sealed record DetachedDeleteOutcome(bool Completed, bool Cancelled, bool MayHaveChanged,
    string[]? RecycledPaths, string? ErrorMessage);

internal sealed class DetachedDeleteHandle(Process process, string requestPath, string resultPath, string targetPath) : IDisposable
{
    public Process Process { get; } = process;
    public string RequestPath { get; } = requestPath;
    public string ResultPath { get; } = resultPath;
    public string TargetPath { get; } = targetPath;
    public void Dispose() => Process.Dispose();
}

internal static class ShellItemActions
{
    private const int CancelledHResult = unchecked((int)0x800704C7);
    private const int AbortHResult = unchecked((int)0x80004004);
    private static readonly Guid ShellItemId = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private static readonly Guid ShellFolderId = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid ContextMenuId = new("000214E4-0000-0000-C000-000000000046");
    private static readonly JsonSerializerOptions JobJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static long _nextSubclassId;

    private static string DeleteJobsDirectory => Path.Combine(AppLog.DirectoryPath, "delete-jobs");

    public static DetachedDeleteHandle StartDetachedDelete(string path, bool permanent)
    {
        var fullPath = ValidatePath(path);
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            throw new FileNotFoundException("找不到程序文件以启动后台删除任务");
        Directory.CreateDirectory(DeleteJobsDirectory);
        CleanupStaleDeleteJobs();
        var jobId = Guid.NewGuid().ToString("N");
        var requestPath = Path.Combine(DeleteJobsDirectory, $"req-{jobId}.json");
        var resultPath = Path.Combine(DeleteJobsDirectory, $"res-{jobId}.json");
        var request = new DetachedDeleteRequest(fullPath, permanent, resultPath, true);
        File.WriteAllText(requestPath, JsonSerializer.Serialize(request, JobJsonOptions));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add("--delete-worker=" + requestPath);
        Process? process = null;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("无法启动后台删除进程");
            return new DetachedDeleteHandle(process, requestPath, resultPath, fullPath);
        }
        catch
        {
            process?.Dispose();
            TryDeleteFile(requestPath);
            TryDeleteFile(resultPath);
            throw;
        }
    }

    public static Task RunDetachedDeleteWorkerAsync(string requestPath)
    {
        return Task.Run(async () =>
        {
            DetachedDeleteRequest? request = null;
            try
            {
                if (!File.Exists(requestPath)) return;
                request = JsonSerializer.Deserialize<DetachedDeleteRequest>(await File.ReadAllTextAsync(requestPath), JobJsonOptions);
                if (request is null || string.IsNullOrWhiteSpace(request.Path)) return;
                var result = await DeleteAsync(request.Path, request.Permanent, 0, request.Confirmed);
                var outcome = new DetachedDeleteOutcome(result.Completed, result.Cancelled, result.MayHaveChanged,
                    result.RecycledPaths, result.Error?.Message);
                WriteOutcome(request.ResultPath, outcome);
            }
            catch (Exception exception)
            {
                AppLog.Write("Detached delete worker failed", exception);
                if (!string.IsNullOrWhiteSpace(request?.ResultPath))
                    WriteOutcome(request.ResultPath, new DetachedDeleteOutcome(false, false, false, null, exception.Message));
            }
            finally
            {
                TryDeleteFile(requestPath);
            }
        });
    }

    public static DetachedDeleteOutcome? TryReadDetachedOutcome(string resultPath)
    {
        try
        {
            if (!File.Exists(resultPath)) return null;
            return JsonSerializer.Deserialize<DetachedDeleteOutcome>(File.ReadAllText(resultPath), JobJsonOptions);
        }
        catch (Exception exception)
        {
            AppLog.Write("Could not read detached delete outcome", exception);
            return null;
        }
        finally
        {
            TryDeleteFile(resultPath);
        }
    }

    private static void WriteOutcome(string resultPath, DetachedDeleteOutcome outcome)
    {
        try
        {
            var directory = Path.GetDirectoryName(resultPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var temp = resultPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(outcome, JobJsonOptions));
            File.Move(temp, resultPath, true);
        }
        catch (Exception exception) { AppLog.Write("Could not write detached delete outcome", exception); }
    }

    private static void CleanupStaleDeleteJobs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-12);
            foreach (var file in Directory.EnumerateFiles(DeleteJobsDirectory, "*.json"))
            {
                try { if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file); }
                catch { }
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    public static Task<ShellDeleteResult> DeleteAsync(string path, bool permanent, nint owner, bool skipConfirmation = false)
    {
        var fullPath = ValidatePath(path);
        var completion = new TaskCompletionSource<ShellDeleteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var initialized = false;
            try
            {
                Marshal.ThrowExceptionForHR(OleInitialize(0));
                initialized = true;
                completion.SetResult(Delete(fullPath, permanent, owner, skipConfirmation));
            }
            catch (Exception error) { completion.SetException(error); }
            finally { if (initialized) OleUninitialize(); }
        }) { IsBackground = true, Name = "Sector shell deletion" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static ShellDeleteResult Delete(string path, bool permanent, nint owner, bool skipConfirmation)
    {
        IShellItem? item = null;
        IFileOperation? operation = null;
        var sink = new DeleteProgressSink(permanent);
        var started = false;
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, in ShellItemId, out item));
            if (!permanent && !skipConfirmation && !ConfirmRecycle(path, owner)) return new(false, true);
            operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"))!)!;
            if (owner != 0) operation.SetOwnerWindow(owner);
            const uint wantPermanentWarning = 0x4000;
            const uint allowUndo = 0x0040;
            const uint recycleOnDelete = 0x00080000;
            const uint addUndoRecord = 0x20000000;
            const uint noConfirmation = 0x0010;
            const uint noConnectedElements = 0x2000;
            var flags = noConnectedElements
                | (skipConfirmation ? noConfirmation : 0)
                | (permanent ? (skipConfirmation ? 0u : wantPermanentWarning)
                    : wantPermanentWarning | allowUndo | recycleOnDelete | addUndoRecord | noConfirmation);
            operation.SetOperationFlags(flags);
            operation.DeleteItem(item, sink);
            started = true;
            var result = operation.PerformOperations();
            operation.GetAnyOperationsAborted(out var aborted);
            if (sink.RecycleRejected)
                return new(false, true, sink.MayHaveChanged, sink.RecycledPaths.ToArray(), new IOException("此位置无法移入回收站，操作已取消"));
            if (sink.Failure < 0 && !IsCancellation(sink.Failure))
                return new(false, false, sink.MayHaveChanged, sink.RecycledPaths.ToArray(), Marshal.GetExceptionForHR(sink.Failure));
            if (result < 0 && !IsCancellation(result))
                return new(false, false, sink.MayHaveChanged, sink.RecycledPaths.ToArray(), Marshal.GetExceptionForHR(result));
            if (aborted || IsCancellation(result) || IsCancellation(sink.Failure))
                return new(false, true, sink.MayHaveChanged, sink.RecycledPaths.ToArray());
            if (!IsMissing(path)) return new(false, false, true, sink.RecycledPaths.ToArray(), new IOException("Windows 未完成删除操作"));
            return new(true, false, true, sink.RecycledPaths.ToArray());
        }
        catch (Exception exception) when (started)
        {
            return new(false, false, true, sink.RecycledPaths.ToArray(), exception);
        }
        finally
        {
            if (operation is not null) Marshal.ReleaseComObject(operation);
            if (item is not null) Marshal.ReleaseComObject(item);
            GC.KeepAlive(sink);
        }
    }

    private static bool ConfirmRecycle(string path, nint owner)
    {
        var attributes = GetFileAttributesW(path);
        if (attributes == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        var config = new TaskDialogConfiguration
        {
            Size = (uint)Marshal.SizeOf<TaskDialogConfiguration>(),
            Owner = owner,
            Flags = 0x0008 | 0x1000,
            CommonButtons = 0x0002 | 0x0004,
            Title = (attributes & 0x10) != 0 ? "删除文件夹" : "删除文件",
            MainIcon = (nint)0xFFFF,
            MainInstruction = "确定要将此项移到回收站吗？",
            Content = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) + "\n" + Path.GetDirectoryName(path),
            DefaultButton = 7
        };
        Marshal.ThrowExceptionForHR(TaskDialogIndirect(in config, out var button, 0, 0));
        return button == 6;
    }

    public static bool ShowContextMenu(string path, nint owner, int screenX, int screenY)
    {
        var fullPath = ValidatePath(path);
        if (!IsWindow(owner) || GetWindowThreadProcessId(owner, out _) != GetCurrentThreadId())
            throw new InvalidOperationException("文件菜单必须在窗口所属的界面线程打开");
        nint absolute = 0;
        nint menu = 0;
        IShellFolder? parent = null;
        object? contextObject = null;
        MenuMessageRouter? router = null;
        try
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(fullPath, 0, out absolute, 0, out _));
            Marshal.ThrowExceptionForHR(SHBindToParent(absolute, in ShellFolderId, out parent, out var child));
            parent.GetUIObjectOf(owner, 1, [child], in ContextMenuId, 0, out var unknown);
            try { contextObject = Marshal.GetObjectForIUnknown(unknown); }
            finally { Marshal.Release(unknown); }
            var context = (IContextMenu)contextObject;
            menu = CreatePopupMenu();
            if (menu == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            router = new MenuMessageRouter(owner, contextObject);
            const uint firstCommand = 1;
            var menuFlags = IsKeyDown(0x10) ? 0x100u : 0;
            Marshal.ThrowExceptionForHR(context.QueryContextMenu(menu, 0, firstCommand, 0x7FFF, menuFlags));
            SetForegroundWindow(owner);
            Marshal.SetLastPInvokeError(0);
            var command = TrackPopupMenuEx(menu, 0x0102, screenX, screenY, owner, 0);
            if (command == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != 0) throw new Win32Exception(error);
                return false;
            }
            var verb = (nint)(command - firstCommand);
            var invoke = new InvokeCommandInfo
            {
                Size = Marshal.SizeOf<InvokeCommandInfo>(),
                Mask = 0x00004000 | 0x20000000 | 0x00000100 |
                    (IsKeyDown(0x10) ? 0x10000000u : 0) | (IsKeyDown(0x11) ? 0x40000000u : 0),
                Owner = owner, Verb = verb, VerbUnicode = verb, Show = 1,
                Point = new NativePoint { X = screenX, Y = screenY }
            };
            var result = context.InvokeCommand(ref invoke);
            if (IsCancellation(result)) return false;
            Marshal.ThrowExceptionForHR(result);
            return true;
        }
        finally
        {
            router?.Dispose();
            if (menu != 0) DestroyMenu(menu);
            if (contextObject is not null) Marshal.ReleaseComObject(contextObject);
            if (parent is not null) Marshal.ReleaseComObject(parent);
            if (absolute != 0) Marshal.FreeCoTaskMem(absolute);
            PostMessageW(owner, 0, 0, 0);
        }
    }

    private static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.IndexOf('\0') >= 0 || !Path.IsPathFullyQualified(path)) throw new ArgumentException("需要完整的文件路径", nameof(path));
        var fullPath = Path.GetFullPath(path);
        if (string.Equals(Path.TrimEndingDirectorySeparator(fullPath), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(fullPath)!), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("无法对此磁盘根目录执行文件操作");
        return fullPath;
    }

    private static bool IsMissing(string path)
    {
        if (GetFileAttributesW(path) != uint.MaxValue) return false;
        var error = Marshal.GetLastPInvokeError();
        if (error is 2 or 3) return true;
        throw new Win32Exception(error);
    }

    private static bool IsCancellation(int result) => result is CancelledHResult or AbortHResult or unchecked((int)0x80270000);
    private static bool IsKeyDown(int key) => (GetKeyState(key) & 0x8000) != 0;

    private sealed class MenuMessageRouter : IDisposable
    {
        private readonly nint _window;
        private readonly nuint _id;
        private readonly SubclassProcedure _procedure;
        private readonly IContextMenu2? _menu2;
        private readonly IContextMenu3? _menu3;
        private bool _installed;

        public MenuMessageRouter(nint window, object context)
        {
            _window = window;
            _id = (nuint)Interlocked.Increment(ref _nextSubclassId);
            _menu3 = context as IContextMenu3;
            _menu2 = _menu3 is null ? context as IContextMenu2 : null;
            _procedure = Handle;
            if (!SetWindowSubclass(window, _procedure, _id, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            _installed = true;
        }

        private nint Handle(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            try
            {
                var menuMessage = message is 0x0117 or 0x0120 || (message is 0x002B or 0x002C && wParam == 0);
                if (menuMessage)
                {
                    if (_menu3 is not null && _menu3.HandleMenuMsg2(message, wParam, lParam, out var result) == 0) return result;
                    if (_menu2 is not null && message != 0x0120 && _menu2.HandleMenuMsg(message, wParam, lParam) == 0) return 0;
                }
                if (message == 0x0082) Dispose();
            }
            catch { }
            return DefSubclassProc(window, message, wParam, lParam);
        }

        public void Dispose()
        {
            if (!_installed) return;
            RemoveWindowSubclass(_window, _procedure, _id);
            _installed = false;
            GC.KeepAlive(_procedure);
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class DeleteProgressSink(bool permanent) : IFileOperationProgressSink
    {
        public HashSet<string> RecycledPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool MayHaveChanged { get; private set; }
        public bool RecycleRejected { get; private set; }
        public int Failure { get; private set; }
        public int StartOperations() => 0;
        public int FinishOperations(int result) { RememberFailure(result); return 0; }
        public int PreDeleteItem(uint flags, nint item)
        {
            if (!permanent && (flags & 0x80) == 0)
            {
                RecycleRejected = true;
                return AbortHResult;
            }
            MayHaveChanged = true;
            return 0;
        }
        public int PostDeleteItem(uint flags, nint item, int result, nint newlyCreated)
        {
            RememberFailure(result);
            if (result == 0) MayHaveChanged = true;
            if (!permanent && result >= 0 && newlyCreated != 0)
            {
                object? recycled = null;
                nint path = 0;
                try
                {
                    recycled = Marshal.GetObjectForIUnknown(newlyCreated);
                    ((IShellItem)recycled).GetDisplayName(0x80058000, out path);
                    if (Marshal.PtrToStringUni(path) is { Length: > 0 } name) RecycledPaths.Add(name);
                }
                catch (Exception exception) { AppLog.Write("Could not identify recycled item", exception); }
                finally
                {
                    if (path != 0) Marshal.FreeCoTaskMem(path);
                    if (recycled is not null) Marshal.ReleaseComObject(recycled);
                }
            }
            return 0;
        }
        private void RememberFailure(int result) { if (result < 0 && Failure == 0) Failure = result; }
        public int PreRenameItem(uint flags, nint item, nint name) => 0;
        public int PostRenameItem(uint flags, nint item, nint name, int result, nint created) => 0;
        public int PreMoveItem(uint flags, nint item, nint destination, nint name) => 0;
        public int PostMoveItem(uint flags, nint item, nint destination, nint name, int result, nint created) => 0;
        public int PreCopyItem(uint flags, nint item, nint destination, nint name) => 0;
        public int PostCopyItem(uint flags, nint item, nint destination, nint name, int result, nint created) => 0;
        public int PreNewItem(uint flags, nint destination, nint name) => 0;
        public int PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int result, nint created) => 0;
        public int UpdateProgress(uint total, uint current) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct InvokeCommandInfo
    {
        public int Size; public uint Mask; public nint Owner;
        public nint Verb; public nint Parameters; public nint Directory;
        public int Show; public uint HotKey; public nint Icon; public nint Title;
        public nint VerbUnicode; public nint ParametersUnicode; public nint DirectoryUnicode; public nint TitleUnicode;
        public NativePoint Point;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct TaskDialogConfiguration
    {
        public uint Size; public nint Owner; public nint Instance; public uint Flags; public uint CommonButtons;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Title;
        public nint MainIcon;
        [MarshalAs(UnmanagedType.LPWStr)] public string? MainInstruction;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Content;
        public uint ButtonCount; public nint Buttons; public int DefaultButton;
        public uint RadioCount; public nint RadioButtons; public int DefaultRadio;
        public nint VerificationText; public nint ExpandedInformation; public nint ExpandedControlText; public nint CollapsedControlText;
        public nint FooterIcon; public nint Footer; public nint Callback; public nint CallbackData; public uint Width;
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out nint result);
        void GetParent(out IShellItem parent); void GetDisplayName(uint type, out nint name);
        void GetAttributes(uint mask, out uint attributes); void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie); void Unadvise(uint cookie);
        void SetOperationFlags(uint flags); void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(nint dialog); void SetProperties(nint changes); void SetOwnerWindow(nint owner);
        void ApplyPropertiesToItem(IShellItem item); void ApplyPropertiesToItems(nint items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink);
        void RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem destination, nint name, nint sink); void MoveItems(nint items, IShellItem destination);
        void CopyItem(IShellItem item, IShellItem destination, nint name, nint sink); void CopyItems(nint items, IShellItem destination);
        void DeleteItem(IShellItem item, IFileOperationProgressSink sink); void DeleteItems(nint items);
        void NewItem(IShellItem destination, uint attributes, nint name, nint template, nint sink);
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations(); [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
        [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint created);
        [PreserveSig] int PreMoveItem(uint flags, nint item, nint destination, nint name);
        [PreserveSig] int PostMoveItem(uint flags, nint item, nint destination, nint name, int result, nint created);
        [PreserveSig] int PreCopyItem(uint flags, nint item, nint destination, nint name);
        [PreserveSig] int PostCopyItem(uint flags, nint item, nint destination, nint name, int result, nint created);
        [PreserveSig] int PreDeleteItem(uint flags, nint item);
        [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint created);
        [PreserveSig] int PreNewItem(uint flags, nint destination, nint name);
        [PreserveSig] int PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int result, nint created);
        [PreserveSig] int UpdateProgress(uint total, uint current);
        [PreserveSig] int ResetTimer(); [PreserveSig] int PauseTimer(); [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName(nint owner, nint context, nint name, nint eaten, out nint pidl, nint attributes);
        void EnumObjects(nint owner, uint flags, out nint enumerator);
        void BindToObject(nint pidl, nint context, in Guid iid, out nint result);
        void BindToStorage(nint pidl, nint context, in Guid iid, out nint result);
        [PreserveSig] int CompareIDs(nint parameter, nint first, nint second);
        void CreateViewObject(nint owner, in Guid iid, out nint result);
        void GetAttributesOf(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] items, ref uint attributes);
        void GetUIObjectOf(nint owner, uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] items, in Guid iid, nint reserved, out nint result);
        void GetDisplayNameOf(nint item, uint flags, nint name);
        void SetNameOf(nint owner, nint item, nint name, uint flags, out nint result);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeCommandInfo command);
        [PreserveSig] int GetCommandString(nuint command, uint type, nint reserved, nint name, uint characters);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeCommandInfo command);
        [PreserveSig] int GetCommandString(nuint command, uint type, nint reserved, nint name, uint characters);
        [PreserveSig] int HandleMenuMsg(uint message, nuint wParam, nint lParam);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeCommandInfo command);
        [PreserveSig] int GetCommandString(nuint command, uint type, nint reserved, nint name, uint characters);
        [PreserveSig] int HandleMenuMsg(uint message, nuint wParam, nint lParam);
        [PreserveSig] int HandleMenuMsg2(uint message, nuint wParam, nint lParam, out nint result);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("comctl32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int TaskDialogIndirect(in TaskDialogConfiguration configuration, out int button, nint radioButton, nint verificationChecked);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid iid, out IShellItem item);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHParseDisplayName(string path, nint context, out nint pidl, uint requestedAttributes, out uint attributes);
    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHBindToParent(nint pidl, in Guid iid, out IShellFolder parent, out nint child);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFileAttributesW(string path);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("comctl32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProcedure procedure, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProcedure procedure, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
