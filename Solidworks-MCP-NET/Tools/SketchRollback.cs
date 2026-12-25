using System.Runtime.InteropServices;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Makes one drawing call all-or-nothing inside the open sketch: record the sketch segment and point IDs before drawing,
/// and if the call fails, delete everything that was added since (dimensions and relations on those entities go with them).
/// Parameters are object (not dynamic) so calls stay statically bound and return typed results.
/// </summary>
internal sealed class SketchRollback
{
    private readonly HashSet<string> _segments;
    private readonly HashSet<string> _points;

    private SketchRollback(HashSet<string> segments, HashSet<string> points) { _segments = segments; _points = points; }

    /// <summary>Result of <see cref="Undo"/>: entities the failed call had added, and how many of them are still there (-1 if unknown).</summary>
    internal sealed record Outcome(int Added, int Remaining)
    {
        public string Describe() => Remaining switch
        {
            0 when Added == 0 => " Nothing had been added to the sketch.",
            0 => $" The {Added} sketch entity(ies) this call had added were removed, so the sketch is as it was before the call.",
            < 0 => " Could not check whether the entities this call added were removed; check the sketch with get_sketch_status.",
            _ => $" Removing what this call had added left {Remaining} of {Added} entity(ies) in the sketch; check it with get_sketch_status.",
        };
    }

    private static string Id(object entity)
    {
        object? raw = ((dynamic)entity).GetID();
        return raw is Array a ? string.Join(",", a.Cast<object>()) : raw?.ToString() ?? "";
    }

    /// <summary>
    /// Segment IDs are unique only within a segment type: on SolidWorks 2026 a circle and a line in the same sketch
    /// both reported ID 0,1. So a segment is keyed by its swSketchSegments_e type as well. Point IDs did not collide.
    /// </summary>
    private static string SegmentKey(object segment)
        => (segment is ComDispatch d ? d.Com("GetType")?.ToString() : "?") + ":" + Id(segment);

    private static List<object> Segments(object sketch) => ((dynamic)sketch).GetSketchSegments() is object[] s ? [.. s] : [];
    private static List<object> Points(object sketch) => ((dynamic)sketch).GetSketchPoints2() is object[] p ? [.. p] : [];

    internal static SketchRollback Take(object sketch)
        => new(Segments(sketch).Select(SegmentKey).ToHashSet(), Points(sketch).Select(Id).ToHashSet());

    private List<object> AddedSegments(object sketch) => Segments(sketch).Where(s => !_segments.Contains(SegmentKey(s))).ToList();
    private List<object> AddedPoints(object sketch) => Points(sketch).Where(p => !_points.Contains(Id(p))).ToList();

    /// <summary>Deletes the segments, then any points left over (a line takes its end points with it), added since <see cref="Take"/>.</summary>
    internal Outcome Undo(object doc, object sketch)
    {
        int added;
        try { added = AddedSegments(sketch).Count + AddedPoints(sketch).Count; }
        catch { return new Outcome(0, -1); }
        try
        {
            DeleteAll(doc, AddedSegments(sketch));
            DeleteAll(doc, AddedPoints(sketch));
        }
        catch { /* counted below */ }
        try { return new Outcome(added, AddedSegments(sketch).Count + AddedPoints(sketch).Count); }
        catch { return new Outcome(added, -1); }
    }

    private static void DeleteAll(object doc, List<object> entities)
    {
        if (entities.Count == 0) return;
        dynamic d = doc;
        d.ClearSelection2(true);
        int selected = 0;
        foreach (dynamic e in entities)
            if ((bool)e.Select4(true, new DispatchWrapper(null))) selected++;
        if (selected > 0) d.EditDelete();
        d.ClearSelection2(true);
    }
}
