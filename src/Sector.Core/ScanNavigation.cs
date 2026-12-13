namespace Sector.Core;

public sealed class ScanNavigation
{
    private readonly List<ulong> _back = [];
    private readonly List<ulong> _forward = [];
    public ulong CurrentId { get; private set; }
    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;

    public void Reset(ulong rootId) { CurrentId = rootId; _back.Clear(); _forward.Clear(); }
    public bool Navigate(ScanSnapshot snapshot, ulong id)
    {
        if (id == CurrentId || !snapshot.TryGetNode(id, out var node) || !node.IsDirectory) return false;
        if (CurrentId != 0) _back.Add(CurrentId);
        CurrentId = id; _forward.Clear(); return true;
    }
    public bool Back(ScanSnapshot snapshot) => Move(snapshot, _back, _forward);
    public bool Forward(ScanSnapshot snapshot) => Move(snapshot, _forward, _back);
    public bool Up(ScanSnapshot snapshot) => snapshot.TryGetNode(CurrentId, out var node) && node.ParentId != 0 && Navigate(snapshot, node.ParentId);
    public void Reconcile(ScanSnapshot snapshot)
    {
        if (!snapshot.TryGetNode(CurrentId, out var node) || !node.IsDirectory) CurrentId = snapshot.RootId;
        _back.RemoveAll(id => !snapshot.TryGetNode(id, out var item) || !item.IsDirectory);
        _forward.RemoveAll(id => !snapshot.TryGetNode(id, out var item) || !item.IsDirectory);
    }
    private bool Move(ScanSnapshot snapshot, List<ulong> source, List<ulong> destination)
    {
        while (source.Count > 0)
        {
            var id = source[^1]; source.RemoveAt(source.Count - 1);
            if (!snapshot.TryGetNode(id, out var node) || !node.IsDirectory) continue;
            destination.Add(CurrentId); CurrentId = id; return true;
        }
        return false;
    }
}
