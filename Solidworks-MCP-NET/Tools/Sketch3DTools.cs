using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// 3D sketches and helixes: paths and guide curves that do not lie in one plane, for sweep and loft.
/// A 3D sketch takes model-space coordinates (x, y, z from the part origin), so no sketch orientation is involved.
/// SolidWorks' Fully Define Sketch does not work in a 3D sketch (it returns an error), so draw_3d_shapes adds the
/// relations and dimensions itself: found by testing, a polyline is fully defined by tying its start to the origin
/// (or fixing it), giving each segment that runs along an axis an along-X/Y/Z relation and a length dimension, and
/// fixing the end point of each segment that does not. A spline is fixed in place.
/// </summary>
[McpServerToolType]
public sealed class Sketch3DTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft). Defaults to the current default unit.";
    private const string ConstrainDoc = "Add relations and dimensions so the sketch is fully defined (default true): segments along an axis get an along relation and a length dimension, other points are fixed in place.";
    private static readonly DispatchWrapper NoData = new(null);
    private const double Eps = 1e-9;

    private static bool Is3D(dynamic? sketch)
    {
        if (sketch is null) return false;
        try { return (bool)sketch.Is3D(); } catch { return false; }
    }

    [McpServerTool(Name = "create_3d_sketch"), Description(
        "Open a new 3D sketch, for a path or guide curve that does not lie in one plane: a pipe that turns in several directions, a " +
        "wire, a frame. Points are model coordinates from the part origin (x, y, z), so no plane is picked. Draw in it with " +
        "draw_3d_shapes, then close_sketch, then use it as the path of sweep (circle_diameter for a round section). For a spring or " +
        "thread use helix instead.")]
    public string Create3DSketch([Description("Optional name for the new 3D sketch, e.g. 'Pipe Route' (default: SolidWorks names it 3DSketch1, 3DSketch2...)")] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = PatternTools.Part(sw, app);
        dynamic sm = doc.SketchManager;
        if (sm.ActiveSketch is not null) throw new SwException($"{(string)sm.ActiveSketch.Name} is open. Close it with close_sketch first.");
        string? wanted = FeatureNames.Check((object)doc, name);
        doc.ClearSelection2(true);
        sm.Insert3DSketch(true);
        dynamic? sketch = sm.ActiveSketch;
        if (!Is3D(sketch)) throw new SwException("SolidWorks opened no 3D sketch.");
        string named = SketchTools.NameOpenSketch((object)doc, wanted, out string note);
        return ($"3D sketch {named} opened.{note} Draw with draw_3d_shapes (model coordinates), then close_sketch.", (object?)new { sketch = named });
    }));

    [McpServerTool(Name = "draw_3d_shapes"), Description(
        "Draw in the open 3D sketch (create_3d_sketch), in model coordinates from the part origin. Shapes: 'polyline' (straight " +
        "segments through points, optional fillet_radius to round its corners, closed to join the last point to the first), 'line' " +
        "(two points) and 'spline' (a smooth curve through points). Each shape lists points as [x, y, z]. With constrain (default) " +
        "the sketch ends up fully defined. Shapes are drawn in order; if one fails, everything this call drew is removed. A path for " +
        "sweep must be one chain end to end: draw it as one polyline, or as a polyline and a spline that starts where it ends.")]
    public string Draw3DShapes(
        [Description("The shapes to draw, 1-50")] List<Shape3DSpec> shapes,
        [Description(UnitDoc)] string? unit = null,
        [Description(ConstrainDoc)] bool constrain = true) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = PatternTools.Part(sw, app);
        dynamic sm = doc.SketchManager;
        dynamic? sketch = sm.ActiveSketch;
        if (sketch is null) throw new SwException("No active sketch. Call create_3d_sketch first.");
        if (!Is3D(sketch)) throw new SwException($"{(string)sketch.Name} is a 2D sketch. Use draw_shapes in it, or close it and call create_3d_sketch.");
        if (shapes is null || shapes.Count == 0) throw new SwException("shapes is empty.");
        if (shapes.Count > 50) throw new SwException("At most 50 shapes per call.");
        // check every shape before drawing anything
        var parsed = shapes.Select((s, i) => s.Parse(i + 1, v => Units.Meters(v, unit))).ToList();

        var ctx = new DrawCtx(app, doc, sm, constrain);
        var undo = SketchRollback.Take((object)sketch);
        int done = 0;
        sm.AddToDB = true;
        try
        {
            SketchConstraints.WithoutDimensionPrompt((object)app, () =>
            {
                foreach (var s in parsed)
                {
                    try { s.Draw(ctx); }
                    catch (Exception e) { throw new SwException($"Shape {done + 1} ('{s.Type}'): {(e is SwException ? e.Message : $"{e.GetType().Name}: {e.Message}")}"); }
                    done++;
                }
                return true;
            });
        }
        catch (Exception e)
        {
            string undone = sm.ActiveSketch is null ? " The sketch is no longer open." : ((SketchRollback.Outcome)undo.Undo((object)doc, (object)sm.ActiveSketch)).Describe();
            throw new SwException($"{e.Message}{undone} None of the {shapes.Count} shape(s) were kept.");
        }
        finally { sm.AddToDB = false; doc.ClearSelection2(true); }

        dynamic active = sm.ActiveSketch;
        string def = SketchConstraints.StatusName(SketchConstraints.Status(active));
        int dims = SketchConstraints.DimensionCount((dynamic?)SketchConstraints.LastSketchFeature(doc));
        string msg = $"Drew {done} shape(s) in {(string)active.Name}; it is {def.Replace('_', ' ')}.";
        if (constrain && def != "fully_defined")
            msg += " A shape that starts on an earlier one can over or under define it: check it with get_sketch_status.";
        return (msg, (object?)new
        {
            shapes_drawn = done, sketch = (string)active.Name, sketch_definition = def, dimensions = dims,
            fixed_points = ctx.Notes.Count(n => n.StartsWith("fixed")),
            notes = ctx.Notes.Where(n => !n.StartsWith("fixed")).ToList() is { Count: > 0 } notes ? notes : null,
        });
    }));

    // swHelixDefinedBy_e
    private const int ByPitchAndRevolution = 0, ByHeightAndRevolution = 1, ByHeightAndPitch = 2;

    [McpServerTool(Name = "helix"), Description(
        "Make a helix (a reference curve) from a sketch holding one circle: the circle sets the radius and where the helix starts. " +
        "Give any two of pitch, revolutions and height. Then sweep along it for a spring or coil: sweep(path = the helix name, " +
        "circle_diameter = the wire diameter), or a cut sweep for a thread. The helix rises along the sketch plane's normal (reverse " +
        "for the other way). Draw the circle on a plane (Top for a vertical spring) with draw_shapes. Verify with get_model_summary: a " +
        "round wire of diameter d along a helix of radius r, pitch p and n revolutions has volume about pi*d^2/4 * n*sqrt((2*pi*r)^2 + p^2).")]
    public string Helix(
        [Description("The sketch holding one circle, from list_features. Default: the newest sketch not used by a feature")] string? sketch = null,
        [Description("Distance between turns")] double? pitch = null,
        [Description("Number of turns (may be fractional)")] double? revolutions = null,
        [Description("Overall height")] double? height = null,
        [Description("Turn clockwise, seen looking along the rise (default false: counter-clockwise)")] bool clockwise = false,
        [Description("Rise the other way from the sketch plane (default false)")] bool reverse = false,
        [Description("Where the helix starts on the circle, degrees (default 0)")] double start_angle = 0,
        [Description("Taper angle in degrees, 0 for a straight helix (default 0)")] double taper_angle = 0,
        [Description("With a taper, widen as it rises instead of narrowing (default false)")] bool taper_outward = false,
        [Description(UnitDoc)] string? unit = null,
        [Description("Optional name for the helix as it shows in the feature tree, e.g. 'Spring Path'; its sketch is then named after it. Default: a name from the values, such as 'Helix 5 Turns 10mm Pitch'")] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = PatternTools.Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        doc.ClearSelection2(true);

        int given = (pitch is null ? 0 : 1) + (revolutions is null ? 0 : 1) + (height is null ? 0 : 1);
        if (given != 2) throw new SwException("Give exactly two of pitch, revolutions and height.");
        foreach (var (v, label) in new[] { (pitch, "pitch"), (revolutions, "revolutions"), (height, "height") })
            if (v is { } d && !(d > 0 && double.IsFinite(d))) throw new SwException($"{label} must be more than 0.");
        if (!double.IsFinite(start_angle)) throw new SwException("start_angle must be a number of degrees.");
        if (!double.IsFinite(taper_angle) || Math.Abs(taper_angle) >= 89) throw new SwException("taper_angle must be between -89 and 89 degrees.");
        double p = pitch is { } pv ? Units.Meters(pv, unit) : Units.Meters(height!.Value, unit) / revolutions!.Value;
        double n = revolutions ?? Units.Meters(height!.Value, unit) / p;
        double h = height is { } hv ? Units.Meters(hv, unit) : p * n;
        if (n > 1000) throw new SwException($"That is {n:G4} revolutions; at most 1000.");
        int defType = pitch is null ? ByHeightAndRevolution : revolutions is null ? ByHeightAndPitch : ByPitchAndRevolution;

        var feats = ModelState.Features((object)doc);
        ModelState.Feat f;
        if (string.IsNullOrWhiteSpace(sketch))
            f = feats.LastOrDefault(x => x.Type == "ProfileFeature" && ((dynamic)x.Feature).GetChildren() is not object[] { Length: > 0 })
                ?? throw new SwException("No unused sketch found. Draw a circle in a new sketch (create_sketch, draw_shapes), close it, then call helix.");
        else
        {
            f = ModelState.Find(feats, sketch) ?? throw new SwException($"No sketch named '{sketch}'.");
            if (f.Type != "ProfileFeature") throw new SwException($"'{f.Name}' is a {f.Type}, not a 2D sketch.");
            if (((dynamic)f.Feature).GetChildren() is object[] { Length: > 0 } users)
                throw new SwException($"{f.Name} is already used by {string.Join(", ", users.Select(u => (string)((dynamic)u).Name))}. Draw a new sketch with one circle.");
        }
        dynamic sk = ((dynamic)f.Feature).GetSpecificFeature2();
        object[] segs = sk.GetSketchSegments() is object[] s ? s : [];
        // ConstructionGeometry and IsCircle come back as short, not bool
        var real = segs.Where(x => !Convert.ToBoolean((object)((dynamic)x).ConstructionGeometry)).ToList();
        dynamic? circle = real.Count == 1 && Convert.ToInt32(((ComDispatch)real[0]).Com("GetType")) == 1 && Convert.ToBoolean((object)((dynamic)real[0]).IsCircle()) ? real[0] : null;
        if (circle is null) throw new SwException($"{f.Name} must hold exactly one circle (construction geometry aside); it has {real.Count} sketch segment(s).");
        double r = (double)circle.GetRadius();
        string def = SketchConstraints.StatusName(SketchConstraints.Status(sk));

        var names = feats.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!(bool)((dynamic)f.Feature).Select2(false, 0)) throw new SwException($"Could not select {f.Name}.");
        // (Reversed, Clockwise, Tapered, Outward, HelixDef, Height, Pitch, Revolution, TaperAngle, StartAngle). Returns null
        // even when it works, so the new feature is looked up instead.
        doc.InsertHelix(reverse, clockwise, taper_angle != 0, taper_outward, defType, h, p, n, Math.Abs(taper_angle) * Math.PI / 180, start_angle * Math.PI / 180);
        doc.ClearSelection2(true);
        var made = ModelState.Features((object)doc).FirstOrDefault(x => x.Type == "Helix" && !names.Contains(x.Name))
            ?? throw new SwException($"SolidWorks made no helix from {f.Name}. Check that it holds one circle and is closed.");
        int code = 0;
        try { code = (int)((dynamic)made.Feature).GetErrorCode(); } catch { /* not reported */ }
        if (code != 0)
        {
            bool removed = PatternTools.Delete((object)doc, (object)made.Feature);
            throw new SwException($"{made.Name} came out in error ({ModelState.ErrorText(code)}){(removed ? ", so it was removed" : "")}.");
        }

        double k = Units.Meters(1, unit);
        var notes = new List<string>();
        string sketchWas = f.Name;
        string helixName = FeatureNames.Apply(doc, made.Feature, wanted, $"Helix {FeatureNames.Num(n)} Turns {FeatureNames.Len(p / Units.Meters(1, unit), unit)} Pitch", notes);
        FeatureNames.NameSketch(doc, (object)f.Feature, wanted, "Sketch", notes);
        made = made with { Name = helixName };
        double? length = taper_angle == 0 ? n * Math.Sqrt(Math.Pow(2 * Math.PI * r, 2) + p * p) : null;
        string msg = $"Helix {made.Name}: {Math.Round(n, 4)} turn(s), pitch {Math.Round(p / k, 4)}, height {Math.Round(h / k, 4)} {Units.Label(unit)}, radius {Math.Round(r / k, 4)}. Sweep along it with sweep(path = \"{made.Name}\", circle_diameter = ...).";
        string sketchNow = ((dynamic)f.Feature).Name;
        if (def != "fully_defined") msg += $" Note: {sketchNow} is {def.Replace('_', ' ')}; use edit_sketch and fully_define_sketch on it so the part stays editable.";
        msg += FeatureNames.Text(notes);
        return (msg, (object?)new
        {
            feature = made.Name, sketch = sketchNow, sketch_definition = def,
            radius = Math.Round(r / k, 6), pitch = Math.Round(p / k, 6), revolutions = Math.Round(n, 6), height = Math.Round(h / k, 6),
            length = length is null ? (double?)null : Math.Round(length.Value / k, 4),
            clockwise, reverse, start_angle, taper_angle, unit = Units.Label(unit),
        });
    }));

    /// <summary>A shape for draw_3d_shapes, checked and converted to metres.</summary>
    internal sealed record Parsed3D(string Type, List<double[]> Points, bool Closed, double Fillet)
    {
        internal void Draw(DrawCtx c)
        {
            if (Type == "spline") { Spline(c); return; }
            Polyline(c);
        }

        private static bool AtOrigin(double[] p) => Math.Abs(p[0]) < Eps && Math.Abs(p[1]) < Eps && Math.Abs(p[2]) < Eps;

        /// <summary>The axis a segment runs along (0 x, 1 y, 2 z), or -1 when it is not along one.</summary>
        private static int Axis(double[] a, double[] b)
        {
            int moving = -1;
            for (int i = 0; i < 3; i++)
            {
                if (Math.Abs(b[i] - a[i]) < Eps) continue;
                if (moving >= 0) return -1;
                moving = i;
            }
            return moving;
        }

        private static void Fix(DrawCtx c, object entity, string what)
        {
            if (SketchConstraints.Relate(c, "sgFIXED", entity)) c.Notes.Add($"fixed {what}");
        }

        private void Polyline(DrawCtx c)
        {
            var pts = Closed ? Points.Append(Points[0]).ToList() : Points;
            var segs = new List<dynamic>();
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double[] a = pts[i], b = pts[i + 1];
                dynamic? seg = c.Sm.CreateLine(a[0], a[1], a[2], b[0], b[1], b[2]);
                if (seg is null) throw new SwException($"SolidWorks refused segment {i + 1}.");
                segs.Add(seg);
            }
            c.Sm.ActiveSketch.MergePoints(1e-6);

            if (c.Constrain)
            {
                if (AtOrigin(pts[0])) SketchConstraints.Relate(c, "sgCOINCIDENT", (object)segs[0].GetStartPoint2(), SketchConstraints.Origin_);
                else Fix(c, (object)segs[0].GetStartPoint2(), "start point");
                for (int i = 0; i < segs.Count; i++)
                {
                    // the closing segment's ends are both set already: anything more would over define it
                    if (Closed && i == segs.Count - 1) break;
                    double[] a = pts[i], b = pts[i + 1];
                    int axis = Axis(a, b);
                    if (axis < 0) { Fix(c, (object)segs[i].GetEndPoint2(), $"point {i + 2}"); continue; }
                    SketchConstraints.Relate(c, axis switch { 0 => "sgALONGX3D", 1 => "sgALONGY3D", _ => "sgALONGZ3D" }, (object)segs[i]);
                    Length(c, segs[i], a, b);
                }
            }

            if (Fillet > 0)
            {
                int corners = 0;
                for (int i = Closed ? 0 : 1; i < segs.Count; i++)
                {
                    dynamic corner = segs[i].GetStartPoint2();
                    c.Doc.ClearSelection2(true);
                    if ((bool)corner.Select4(false, NoData) && c.Sm.CreateFillet(Fillet, 1) is not null) corners++;
                    else c.Notes.Add($"could not round the corner at point {i + 1}");
                }
                c.Doc.ClearSelection2(true);
                if (corners == 0 && segs.Count > 1) throw new SwException($"No corner could be rounded with fillet_radius {Fillet * 1000:G4} mm: it may be too big for the segments.");
            }
        }

        private static void Length(DrawCtx c, dynamic seg, double[] a, double[] b)
        {
            c.Doc.ClearSelection2(true);
            object? d = null;
            if ((bool)seg.Select4(false, NoData))
                d = c.Doc.AddDimension2((a[0] + b[0]) / 2 + 0.005, (a[1] + b[1]) / 2 + 0.005, (a[2] + b[2]) / 2 + 0.005);
            c.Doc.ClearSelection2(true);
            if (d is null) c.Notes.Add("could not add a length dimension");
        }

        private void Spline(DrawCtx c)
        {
            double[] flat = Points.SelectMany(p => p).ToArray();
            dynamic? spline = c.Sm.CreateSpline2(flat, true);
            if (spline is null) throw new SwException("SolidWorks refused the spline. Check that its points are not repeated.");
            c.Sm.ActiveSketch.MergePoints(1e-6);
            if (c.Constrain) Fix(c, (object)spline, "spline");
        }
    }
}

/// <summary>One shape for draw_3d_shapes.</summary>
public sealed class Shape3DSpec
{
    [JsonPropertyName("type"), Description("polyline | line | spline")]
    public string Type { get; set; } = "";

    [JsonPropertyName("points"), Description("Points as [x, y, z] in model coordinates: at least 2 (line: exactly 2; spline: 2-200)")]
    public List<List<double>>? Points { get; set; }

    [JsonPropertyName("closed"), Description("polyline: join the last point back to the first (needs 3 points)")]
    public bool? Closed { get; set; }

    [JsonPropertyName("fillet_radius"), Description("polyline: round every corner with this radius (sweeps need it when the profile is wider than a sharp corner allows)")]
    public double? FilletRadius { get; set; }

    internal Sketch3DTools.Parsed3D Parse(int index, Func<double, double> m)
    {
        string type = Type.Trim().ToLowerInvariant();
        string at = $"Shape {index} ('{Type}')";
        if (type is not ("polyline" or "line" or "spline")) throw new SwException($"{at}: unknown type. Use polyline, line or spline.");
        if (Points is null || Points.Count < 2) throw new SwException($"{at}: needs at least 2 points.");
        if (type == "line" && Points.Count != 2) throw new SwException($"{at}: a line has exactly 2 points; use polyline for more.");
        if (Points.Count > 200) throw new SwException($"{at}: at most 200 points.");
        var pts = new List<double[]>();
        for (int i = 0; i < Points.Count; i++)
        {
            var p = Points[i];
            if (p is null || p.Count != 3 || p.Any(v => !double.IsFinite(v))) throw new SwException($"{at}: point {i + 1} must be [x, y, z].");
            pts.Add([m(p[0]), m(p[1]), m(p[2])]);
            if (i > 0 && Dist(pts[i], pts[i - 1]) < 1e-7) throw new SwException($"{at}: points {i} and {i + 1} are the same.");
        }
        bool closed = Closed ?? false;
        if (closed && type == "spline") throw new SwException($"{at}: closed is for polylines.");
        if (closed && pts.Count < 3) throw new SwException($"{at}: a closed polyline needs at least 3 points.");
        if (closed && Dist(pts[0], pts[^1]) < 1e-7) throw new SwException($"{at}: with closed, do not repeat the first point at the end.");
        double fillet = FilletRadius ?? 0;
        if (fillet != 0 && type == "spline") throw new SwException($"{at}: fillet_radius is for polylines.");
        if (fillet < 0 || !double.IsFinite(fillet)) throw new SwException($"{at}: fillet_radius must be 0 or more.");
        return new Sketch3DTools.Parsed3D(type == "spline" ? "spline" : "polyline", pts, closed, m(fillet));
    }

    private static double Dist(double[] a, double[] b) => Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2) + Math.Pow(a[2] - b[2], 2));
}
