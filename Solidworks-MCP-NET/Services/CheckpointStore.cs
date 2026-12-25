namespace Solidworks_MCP_NET.Services;

/// <summary>
/// A saved state of a part, for rollback_to_checkpoint: the features that existed (by feature ID, which survives a
/// rename), the material of the active configuration, every dimension value, which features were suppressed, and the
/// segment count of each sketch (to detect sketch edits, which cannot be undone), and the settings of each extrude, fillet
/// and chamfer that edit_extrude and edit_fillet_edges change (to detect those edits, which cannot be undone either).
/// Held in memory only, so checkpoints end with the server.
/// </summary>
public sealed record Checkpoint(
    string Name,
    string DocTitle,
    string DocPath,
    DateTime Created,
    long Sequence,
    IReadOnlyList<int> FeatureIds,
    IReadOnlyList<string> FeatureNames,
    string Configuration,
    string Material,
    string MaterialDatabase,
    IReadOnlyList<DimensionValue> Dimensions,
    IReadOnlySet<int> SuppressedIds,
    IReadOnlyDictionary<int, int> SketchSegments,
    IReadOnlyDictionary<int, string> Settings);

/// <summary>A dimension's value (SolidWorks units: metres or radians), keyed by the owning feature's ID and the dimension's own name (D1).</summary>
public sealed record DimensionValue(int OwnerId, string Name, string ShortName, double Value);

/// <summary>Checkpoints per document, keyed by the document's path when saved, else its title.</summary>
public sealed class CheckpointStore
{
    private readonly object _gate = new();
    private readonly List<Checkpoint> _items = [];
    private long _sequence;

    /// <summary>A checkpoint belongs to a document if the saved path matches, or, for an unsaved one, the title.</summary>
    private static bool SameDoc(Checkpoint c, string title, string path)
        => path.Length > 0 ? string.Equals(c.DocPath, path, StringComparison.OrdinalIgnoreCase)
                           : c.DocPath.Length == 0 && string.Equals(c.DocTitle, title, StringComparison.OrdinalIgnoreCase);

    public long NextSequence() { lock (_gate) return ++_sequence; }

    /// <summary>Adds the checkpoint, replacing any of the same name on the same document.</summary>
    public void Save(Checkpoint c)
    {
        lock (_gate)
        {
            _items.RemoveAll(x => SameDoc(x, c.DocTitle, c.DocPath) && string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase));
            _items.Add(c);
        }
    }

    public Checkpoint? Find(string title, string path, string name)
    {
        lock (_gate) return _items.LastOrDefault(x => SameDoc(x, title, path) && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public List<Checkpoint> ForDoc(string title, string path)
    {
        lock (_gate) return _items.Where(x => SameDoc(x, title, path)).OrderBy(x => x.Sequence).ToList();
    }

    /// <summary>Drops the document's checkpoints made after the given one: they describe features that a rollback removed.</summary>
    public List<string> DropNewerThan(Checkpoint c)
    {
        lock (_gate)
        {
            var newer = _items.Where(x => SameDoc(x, c.DocTitle, c.DocPath) && x.Sequence > c.Sequence).ToList();
            foreach (var x in newer) _items.Remove(x);
            return newer.Select(x => x.Name).ToList();
        }
    }

    public bool Remove(string title, string path, string name)
    {
        lock (_gate) return _items.RemoveAll(x => SameDoc(x, title, path) && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
    }
}
