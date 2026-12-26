namespace Sesame.Services.Mii;

// Format adapters produce a fresh database for every edit. Retain the verified
// states and selection together, so deleting a record is reversible as well.
public sealed class MiiHistory
{
    private readonly List<(MiiTargetState State, int? Slot)> _undo = [];
    private readonly List<(MiiTargetState State, int? Slot)> _redo = [];
    public int Count => _undo.Count;
    public bool CanRedo => _redo.Count != 0;

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }

    public MiiTargetState Change(MiiTargetState current, int? slot, MiiTargetState next)
    {
        if (current.Target != next.Target || !current.CanExport || !next.CanExport ||
            current.SourceSha256 != next.SourceSha256)
            throw new InvalidOperationException("The selected Mii database has changed.");
        if (current.Database.AsSpan().SequenceEqual(next.Database)) return current;
        _undo.Add((current, slot));
        if (_undo.Count > 64) _undo.RemoveAt(0);
        _redo.Clear();
        return next;
    }

    public (MiiTargetState State, int? Slot) Move(MiiTargetState current, int? slot, bool redo)
    {
        var from = redo ? _redo : _undo;
        if (from.Count == 0) return (current, slot);
        var previous = from[^1];
        if (previous.State.Target != current.Target || previous.State.SourceSha256 != current.SourceSha256)
        {
            Clear();
            return (current, slot);
        }
        (redo ? _undo : _redo).Add((current, slot));
        from.RemoveAt(from.Count - 1);
        return previous;
    }

    public static string NextName(IEnumerable<MiiSlot> slots)
    {
        var names = slots.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var i = 1;
        while (names.Contains("Mii " + i)) i++;
        return "Mii " + i;
    }
}
