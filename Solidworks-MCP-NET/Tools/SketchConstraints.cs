using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Sketch relations/dimensions. The draw tools place exact geometry (sketch inference off), so the relations and
/// driving dimensions SolidWorks derives from it describe the intended design. A sketch that is fully defined can be
/// edited by changing dimensions and its dimensions can be imported into a drawing.
/// </summary>
internal static class SketchConstraints
{
    // FullyDefineSketch relation mask: Horizontal | Vertical | Tangent | Concentric | Coincident. Equal, Perpendicular and
    // Collinear are left out so unrelated features are not tied to each other by coincidence. Bit values found by testing
    // on SolidWorks 2026, one bit at a time: 1 equal, 2 horizontal, 4 vertical, 8 tangent, 16 perpendicular, 32 collinear,
    // 64 concentric, 512 coincident (128 and 256 added nothing). 1.12.0 and earlier passed 1 as if it were horizontal,
    // so two steps of a profile with the same height were tied by an equal relation instead of each getting a dimension.
    internal const int RelationMask = 2 | 4 | 8 | 64 | 512;

    public static string StatusName(int code) => code switch
    {
        3 => "fully_defined",
        2 => "under_defined",
        4 => "over_defined",
        5 => "no_solution",
        6 => "invalid_solution",
        7 => "autosolve_off",
        _ => "unknown",
    };

    public static int Status(dynamic sketch)
    {
        try { return Convert.ToInt32(sketch.GetConstrainedStatus()); }
        catch { return 1; }
    }

    /// <summary>
    /// Every sketch feature of the part: the ones in the feature list, plus sketches held only as sub-features (a Hole
    /// Wizard's placement and profile sketches are not in the FirstFeature/GetNextFeature list), each once, in tree order.
    /// </summary>
    public static List<dynamic> AllSketchFeatures(dynamic doc)
    {
        var list = new List<dynamic>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(dynamic f)
        {
            if ((string)f.GetTypeName2() is not ("ProfileFeature" or "3DProfileFeature")) return;
            if (seen.Add((string)f.Name)) list.Add(f);
        }
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            Add(f);
            try { for (dynamic? sf = f.GetFirstSubFeature(); sf is not null; sf = sf.GetNextSubFeature()) Add(sf); }
            catch { /* a feature type without sub-features */ }
        }
        return list;
    }

    /// <summary>
    /// Ties each point of a points-only sketch that lies on a sketch axis to the origin: coincident at the origin, a
    /// vertical-points relation when x is 0, a horizontal-points relation when y is 0. FullyDefineSketch cannot dimension a
    /// distance of 0 and leaves such a point free along the axis (a Hole Wizard position at z = 0 stayed under defined, #16).
    /// Only for sketches that hold nothing but points, where these relations cannot conflict with others.
    /// </summary>
    public static int TiePointsToOriginAxes(dynamic doc, dynamic sketch)
    {
        int tied = 0;
        if (sketch.GetSketchPoints2() is not object[] points) return 0;
        foreach (dynamic p in points)
        {
            bool onX = Math.Abs((double)p.X) < Eps, onY = Math.Abs((double)p.Y) < Eps;
            if (!onX && !onY) continue;
            string relation = onX && onY ? "sgCOINCIDENT" : onX ? "sgVERTICALPOINTS2D" : "sgHORIZONTALPOINTS2D";
            doc.ClearSelection2(true);
            if (!(bool)p.Select4(false, NoData)) continue;
            if (!SketchTools.Select(doc, "Point1@Origin", "EXTSKETCHPOINT", append: true)) continue;
            doc.SketchAddConstraints(relation);
            tied++;
        }
        doc.ClearSelection2(true);
        return tied;
    }

    /// <summary>The open sketch's feature (which edit_sketch may have opened anywhere in the tree), else the newest sketch feature.</summary>
    public static object? LastSketchFeature(dynamic doc)
    {
        string? open = null;
        try { dynamic? active = doc.SketchManager.ActiveSketch; if (active is not null) open = (string)active.Name; }
        catch { /* fall back to the newest sketch */ }
        object? last = null;
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            if ((string)f.GetTypeName2() is not ("ProfileFeature" or "3DProfileFeature")) continue;
            if (open is not null && string.Equals((string)f.Name, open, StringComparison.OrdinalIgnoreCase)) return f;
            last = f;
        }
        return last;
    }

    /// <summary>Number of driving dimensions on a sketch feature.</summary>
    public static int DimensionCount(dynamic? sketchFeature)
    {
        if (sketchFeature is null) return 0;
        int n = 0;
        for (dynamic? d = sketchFeature.GetFirstDisplayDimension(); d is not null; d = sketchFeature.GetNextDisplayDimension(d)) n++;
        return n;
    }

    private static readonly System.Runtime.InteropServices.DispatchWrapper NoData = new(null);
    public const string Origin_ = "origin";

    private static bool SelectEntity(DrawCtx c, object ent, bool append)
        => ent is string s && s == Origin_
            ? SketchTools.Select(c.Doc, "Point1@Origin", "EXTSKETCHPOINT", append: append)
            : (bool)((dynamic)ent).Select4(append, NoData);

    /// <summary>Adds a relation (sgHORIZONTAL2D, sgTANGENT, ...) between the given sketch segments/points. Returns false if it could not be added.</summary>
    public static bool Relate(DrawCtx c, string relation, params object[] ents)
    {
        c.Doc.ClearSelection2(true);
        bool ok = true;
        for (int i = 0; i < ents.Length && ok; i++) ok = SelectEntity(c, ents[i], i > 0);
        if (ok) { c.Doc.SketchAddConstraints(relation); }
        else c.Notes.Add($"could not select entities for {relation}");
        c.Doc.ClearSelection2(true);
        return ok;
    }

    /// <summary>Adds a driving dimension. kind: "h" horizontal, "v" vertical, anything else = SolidWorks' choice (length, radius, diameter, distance).</summary>
    public static bool Dim(DrawCtx c, string kind, double tx, double ty, params object[] ents)
    {
        c.Doc.ClearSelection2(true);
        bool ok = true;
        for (int i = 0; i < ents.Length && ok; i++) ok = SelectEntity(c, ents[i], i > 0);
        object? d = null;
        if (ok)
            d = kind switch
            {
                "h" => c.Doc.AddHorizontalDimension2(tx, ty, 0.0),
                "v" => c.Doc.AddVerticalDimension2(tx, ty, 0.0),
                _ => c.Doc.AddDimension2(tx, ty, 0.0),
            };
        c.Doc.ClearSelection2(true);
        if (d is null) c.Notes.Add($"could not add a '{kind}' dimension");
        return d is not null;
    }

    private const double Eps = 1e-9;
    private const double Off = 0.008; // dimension text offset from the geometry, metres

    /// <summary>
    /// Fixes a sketch point at (x, y): a coincident relation with the origin when it is the origin, otherwise one
    /// horizontal and one vertical dimension from the origin (or an alignment relation when it lies on an axis).
    /// </summary>
    public static void Position(DrawCtx c, object pt, double x, double y)
    {
        bool onX = Math.Abs(x) < Eps, onY = Math.Abs(y) < Eps;
        if (onX && onY) { Relate(c, "sgCOINCIDENT", pt, Origin_); return; }
        if (onX) Relate(c, "sgVERTICALPOINTS2D", pt, Origin_);
        else Dim(c, "h", x / 2, (onY ? 0 : Math.Min(y, 0)) - Off, pt, Origin_);
        if (onY) Relate(c, "sgHORIZONTALPOINTS2D", pt, Origin_);
        else Dim(c, "v", (onX ? 0 : Math.Min(x, 0)) - Off, y / 2, pt, Origin_);
    }

    /// <summary>Fixes a straight sketch line's distance from an axis: coincident with the origin when it passes through it, else a dimension.</summary>
    public static void LineFromOrigin(DrawCtx c, object line, bool horizontalLine, double offset, double along)
    {
        if (Math.Abs(offset) < Eps) { Relate(c, "sgCOINCIDENT", line, Origin_); return; }
        if (horizontalLine) Dim(c, "v", -Off, offset / 2, line, Origin_);
        else Dim(c, "h", offset / 2, -Off, line, Origin_);
    }

    /// <summary>Runs <paramref name="work"/> with SolidWorks' "Modify" box suppressed for new dimensions.</summary>
    public static T WithoutDimensionPrompt<T>(object appObj, Func<T> work)
    {
        dynamic app = appObj;
        bool prompt = (bool)app.GetUserPreferenceToggle(10); // swInputDimValOnCreate
        if (prompt) app.SetUserPreferenceToggle(10, false);
        try { return work(); }
        finally { if (prompt) app.SetUserPreferenceToggle(10, true); }
    }

    /// <summary>The sketch origin as a COM object (used as the baseline datum), or null if it cannot be picked.</summary>
    private static object? Origin(dynamic doc)
    {
        doc.ClearSelection2(true);
        try
        {
            if (!SketchTools.Select(doc, "Point1@Origin", "EXTSKETCHPOINT")) return null;
            return doc.SelectionManager.GetSelectedObject6(1, -1);
        }
        finally { doc.ClearSelection2(true); }
    }

    /// <summary>
    /// Ties every sketch point that sits exactly on the origin (e.g. the corner of a rectangle drawn from 0,0) to it with a
    /// coincident relation. Fully Define Sketch will not do this on its own, and cannot dimension a 0 distance.
    /// </summary>
    public static int PinToOrigin(dynamic doc, dynamic sketch)
    {
        int pinned = 0;
        if (sketch.GetSketchPoints2() is not object[] points) return 0;
        foreach (dynamic p in points)
        {
            if (Math.Abs((double)p.X) > 1e-9 || Math.Abs((double)p.Y) > 1e-9) continue;
            doc.ClearSelection2(true);
            if (!(bool)p.Select4(false, new System.Runtime.InteropServices.DispatchWrapper(null))) continue;
            if (!SketchTools.Select(doc, "Point1@Origin", "EXTSKETCHPOINT", append: true)) continue;
            doc.SketchAddConstraints("sgCOINCIDENT");
            pinned++;
        }
        doc.ClearSelection2(true);
        return pinned;
    }

    /// <summary>Runs SolidWorks' Fully Define Sketch on every entity of the active sketch, dimensioned from the origin.</summary>
    public static FullyDefineResult FullyDefine(dynamic app, dynamic doc, dynamic sm, bool dimensions)
    {
        dynamic sketch = sm.ActiveSketch ?? throw new SwException("No active sketch. Call create_sketch first.");
        // No shortcut when the status already reads fully defined: right after geometry is added to a sketch reopened with
        // edit_sketch, SolidWorks still reports the status it had before (3) until the sketch is solved, so skipping
        // here left new centerlines under defined. On a sketch that really is fully defined this adds nothing.
        int before = Status(sketch);
        object? origin = Origin(doc);
        if (dimensions && origin is null) throw new SwException("Could not find the sketch origin to dimension from.");

        // swInputDimValOnCreate = 10: do not let SolidWorks open its "Modify" box for every dimension it adds.
        bool prompt = (bool)app.GetUserPreferenceToggle(10);
        if (prompt) app.SetUserPreferenceToggle(10, false);
        int result;
        try
        {
            sketch.MergePoints(1e-6); // join end points that coincide (drawn with inference off, they are separate points)
            PinToOrigin(doc, sketch);
            // (entities: all, relations, mask, dimensions, H scheme baseline, H datum, V scheme baseline, V datum, above, right)
            result = Convert.ToInt32(sm.FullyDefineSketch(true, true, RelationMask, dimensions, 1, origin, 1, origin, 1, 1));
        }
        finally { if (prompt) app.SetUserPreferenceToggle(10, true); }
        RefreshDisplay(doc, sm);
        return new FullyDefineResult(before, Status(sm.ActiveSketch), result);
    }

    /// <summary>
    /// Makes SolidWorks redraw the open sketch in its real colours. Found by testing on 2026: after FullyDefineSketch the
    /// open sketch stays blue (under defined) on screen, in the status bar and in the tree, although GetConstrainedStatus
    /// and the closed sketch say fully defined; GraphicsRedraw2 and WindowRedraw do not change that. Adding a sketch point
    /// (with AddToDB off, so the sketch is solved) and deleting it again does, and leaves the sketch as it was.
    /// </summary>
    public static void RefreshDisplay(dynamic doc, dynamic sm)
    {
        bool db = false;
        try { db = (bool)sm.AddToDB; } catch { /* treated as off */ }
        try
        {
            sm.AddToDB = false;
            // far outside any real sketch, so inference has nothing to snap it to
            dynamic? p = sm.CreatePoint(9.871, 9.871, 0.0);
            if (p is not null)
            {
                doc.ClearSelection2(true);
                if ((bool)p.Select4(false, NoData)) doc.EditDelete();
            }
        }
        catch { /* only the display is affected */ }
        finally { sm.AddToDB = db; doc.ClearSelection2(true); }
    }
}

internal readonly record struct FullyDefineResult(int Before, int After, int Result);

/// <summary>Everything a shape builder needs to draw into, and optionally constrain, the active sketch.</summary>
internal sealed class DrawCtx(dynamic app, dynamic doc, dynamic sm, bool constrain)
{
    public dynamic App { get; } = app;
    public dynamic Doc { get; } = doc;
    public dynamic Sm { get; } = sm;
    public bool Constrain { get; } = constrain;
    public List<string> Notes { get; } = [];
}
