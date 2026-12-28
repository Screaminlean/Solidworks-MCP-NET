using System.ComponentModel;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

[McpServerToolType]
public sealed class SketchTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft). Defaults to the current default unit.";

    internal static bool Select(dynamic doc, string name, string type, double x = 0, double y = 0, double z = 0, bool append = false, int mark = 0)
        => (bool)doc.Extension.SelectByID2(name, type, x, y, z, append, mark, new DispatchWrapper(null), 0);

    /// <summary>
    /// Selects the edge/face a model-space point (metres) lies on. Walks the body topology first and selects the closest
    /// entity within 0.5 mm, which works regardless of the current view. Only when nothing is that close does it fall back
    /// to SelectByID2, which picks along the view direction and can return a face or edge in front of the point.
    /// </summary>
    internal static bool SelectEntity(dynamic doc, bool edge, double x, double y, double z, bool append)
    {
        dynamic? best = Nearest(doc, edge, x, y, z);
        if (best is not null && (bool)best.Select4(append, new DispatchWrapper(null))) return true;
        return Select(doc, "", edge ? "EDGE" : "FACE", x, y, z, append);
    }

    /// <summary>
    /// The edge or face of the part's bodies closest to a model-space point (metres), if one lies within 0.5 mm.
    /// Unlike SelectByID2, which picks along the view direction and can return a face in front of the point, this
    /// finds the entity the point is actually on.
    /// </summary>
    internal static dynamic? Nearest(dynamic doc, bool edge, double x, double y, double z)
    {
        const double Tolerance = 0.0005;
        if (doc.GetBodies2(0, false) is not object[] bodies) return null;
        dynamic? best = null;
        double bestDist = Tolerance;
        foreach (dynamic body in bodies)
        {
            object? items = edge ? body.GetEdges() : body.GetFaces();
            if (items is not object[] list) continue;
            foreach (dynamic item in list)
            {
                double[] p = ((Array)item.GetClosestPointOn(x, y, z)).Cast<object>().Select(Convert.ToDouble).ToArray();
                double dist = Math.Sqrt(Math.Pow(p[0] - x, 2) + Math.Pow(p[1] - y, 2) + Math.Pow(p[2] - z, 2));
                if (dist <= bestDist) { bestDist = dist; best = item; }
            }
        }
        return best;
    }

    /// <summary>Adds an edge or face to the selection with a selection mark, which feature commands use to tell their inputs apart.</summary>
    internal static bool SelectWithMark(dynamic doc, dynamic entity, int mark)
    {
        dynamic data = doc.SelectionManager.CreateSelectData();
        data.Mark = mark;
        return (bool)entity.Select4(true, data);
    }

    /// <summary>
    /// The feature name of the Front, Top or Right plane, or null when <paramref name="key"/> is not one of them.
    /// Falls back to the template's first three reference planes (always Front, Top, Right) if they were renamed or localized.
    /// </summary>
    internal static string? StandardPlane(dynamic doc, string key)
    {
        string k = key.Trim().ToLowerInvariant();
        if (k.EndsWith(" plane")) k = k[..^6];
        int idx = k switch { "front" => 0, "top" => 1, "right" => 2, _ => -1 };
        if (idx < 0) return null;
        var planes = new List<string>();
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            if ((string)f.GetTypeName2() != "RefPlane") continue;
            string n = f.Name;
            if (string.Equals(n, new[] { "Front Plane", "Top Plane", "Right Plane" }[idx], StringComparison.OrdinalIgnoreCase)) return n;
            if (planes.Count < 3) planes.Add(n);
        }
        return idx < planes.Count ? planes[idx] : null;
    }

    /// <summary>
    /// Names the sketch that was just opened, if a name was asked for (already checked with <see cref="FeatureNames.Check"/>).
    /// Returns the sketch's name; <paramref name="note"/> says so if SolidWorks refused the name.
    /// </summary>
    internal static string NameOpenSketch(dynamic doc, string? wanted, out string note)
    {
        note = "";
        dynamic? f = SketchConstraints.LastSketchFeature(doc);
        if (f is null) return doc.SketchManager.ActiveSketch is { } open ? (string)open.Name : "";
        var notes = new List<string>();
        string named = FeatureNames.Apply(doc, f, wanted, null, notes);
        note = FeatureNames.Text(notes);
        return named;
    }

    private const string ConstrainDoc = "Add relations and driving dimensions (size, and position from the sketch origin) so the shape is fully defined (default true).";

    /// <summary>How well defined the active sketch is, for tool replies.</summary>
    internal static object Definition(DrawCtx c)
    {
        dynamic? sketch = c.Sm.ActiveSketch;
        return new
        {
            sketch_definition = sketch is null ? null : SketchConstraints.StatusName(SketchConstraints.Status(sketch)),
            dimensions = sketch is null ? 0 : SketchConstraints.DimensionCount((dynamic?)SketchConstraints.LastSketchFeature(c.Doc)),
            notes = c.Notes.Count == 0 ? null : c.Notes,
        };
    }

    private (string, object?) Draw(string what, bool constrain, Func<DrawCtx, bool> create) => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        dynamic sm = doc.SketchManager;
        if (sm.ActiveSketch is null) throw new SwException("No active sketch. Call create_sketch first.");
        No3D(sm.ActiveSketch);
        var ctx = new DrawCtx(app, doc, sm, constrain);
        // AddToDB bypasses sketch inference/snapping. Without it SolidWorks moves new points onto existing geometry
        // (e.g. an arc centre snaps to a hole's x position), which distorts radii and leaves profiles open.
        sm.AddToDB = true;
        // A shape is several entities plus relations and dimensions: if any step fails, remove the ones already added.
        var undo = SketchRollback.Take((object)sm.ActiveSketch);
        try
        {
            bool ok = SketchConstraints.WithoutDimensionPrompt((object)app, () => create(ctx));
            if (!ok) throw new SwException($"Failed to draw {what}.");
            return ($"Drew {what}.", (object?)Definition(ctx));
        }
        catch (Exception e)
        {
            throw new SwException(FailureText(e) + Undo(doc, sm, undo));
        }
        finally { sm.AddToDB = false; }
    });

    /// <summary>The 2D draw tools take sketch x/y and would put everything at z = 0 in a 3D sketch.</summary>
    private static void No3D(dynamic sketch)
    {
        bool is3D = false;
        try { is3D = (bool)sketch.Is3D(); } catch { /* treated as 2D */ }
        if (is3D) throw new SwException($"{(string)sketch.Name} is a 3D sketch: draw in it with draw_3d_shapes (model x, y, z).");
    }

    private static string FailureText(Exception e) => e is SwException or ShapeFailure ? e.Message : $"{e.GetType().Name}: {e.Message}";

    /// <summary>Removes what a failed drawing call added, and says what happened.</summary>
    private static string Undo(dynamic doc, dynamic sm, SketchRollback undo)
    {
        dynamic? sketch = sm.ActiveSketch;
        if (sketch is null) return " The sketch is no longer open, so what this call drew could not be removed.";
        return ((SketchRollback.Outcome)undo.Undo((object)doc, (object)sketch)).Describe();
    }

    [McpServerTool(Name = "create_sketch"), Description("Create a new sketch on a plane: Front, Top, Right, or a plane made with create_plane, by its name. Falls back to the template's first three reference planes (Front, Top, Right order) if the plane names were renamed or localized.")]
    public string CreateSketch([Description("Front | Top | Right, or the name of another plane (e.g. 'Plane1')")] string plane = "Front",
        [Description(FeatureNames.SketchNameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        string? wanted = FeatureNames.Check((object)doc, name);
        string key = plane.Trim().ToLowerInvariant();
        if (key is "front plane" or "top plane" or "right plane") key = key[..^6];
        if (SketchTools.StandardPlane(doc, key) is null && key is not ("front" or "top" or "right" or ""))
        {
            // Any other reference plane, by its feature name.
            var feats = ModelState.Features((object)doc);
            var f = ModelState.Find(feats, plane);
            if (f is null || f.Type != "RefPlane")
                throw new SwException($"No plane named '{plane.Trim()}'. Planes: {string.Join(", ", feats.Where(x => x.Type == "RefPlane").Select(x => x.Name))}. Make one with create_plane.");
            doc.ClearSelection2(true);
            if (!(bool)f.Feature.Select2(false, 0)) throw new SwException($"Could not select '{f.Name}'.");
            doc.SketchManager.InsertSketch(true);
            if (doc.SketchManager.ActiveSketch is null) throw new SwException($"SolidWorks opened no sketch on '{f.Name}'.");
            string onPlane = NameOpenSketch((object)doc, wanted, out string planeNote);
            return ($"Sketch {onPlane} opened on {f.Name}.{planeNote}", (object?)new { sketch = onPlane });
        }
        string planeName = key switch { "top" => "Top Plane", "right" => "Right Plane", _ => "Front Plane" };
        doc.ClearSelection2(true);
        if (!Select(doc, planeName, "PLANE"))
        {
            // Renamed/localized planes: the default templates always order them Front, Top, Right.
            var planes = new List<string>();
            for (dynamic? f = doc.FirstFeature(); f is not null && planes.Count < 3; f = f.GetNextFeature())
                if ((string)f.GetTypeName2() == "RefPlane") planes.Add((string)f.Name);
            int idx = key switch { "top" => 1, "right" => 2, _ => 0 };
            if (idx >= planes.Count || !Select(doc, planes[idx], "PLANE")) throw new SwException($"Could not select '{planeName}'.");
            planeName = planes[idx];
        }
        doc.SketchManager.InsertSketch(true);
        string named = NameOpenSketch((object)doc, wanted, out string note);
        return ($"Sketch {named} opened on {planeName}.{note}", (object?)new { sketch = named });
    }));

    [McpServerTool(Name = "create_sketch_on_face"), Description("Create a new sketch on an existing body face, picked by a 3D point on it. Use for cut-extrude on faces instead of reference planes.")]
    public string CreateSketchOnFace(double x = 0, double y = 0, double z = 0, [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.SketchNameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        string? wanted = FeatureNames.Check((object)doc, name);
        doc.ClearSelection2(true);
        if (!SelectEntity(doc, false, Units.Meters(x, unit), Units.Meters(y, unit), Units.Meters(z, unit), false))
            throw new SwException("No face found at that point.");
        doc.SketchManager.InsertSketch(true);
        // SolidWorks opens no sketch on a face it cannot sketch on (a cylinder, a cone, ...) and reports nothing.
        if (doc.SketchManager.ActiveSketch is null)
        {
            doc.ClearSelection2(true);
            throw new SwException("SolidWorks opened no sketch on the face at that point. Sketches need a flat face: pick a point on one.");
        }
        string named = NameOpenSketch((object)doc, wanted, out string note);
        return ($"Sketch {named} opened on face.{note}", (object?)new { sketch = named });
    }));

    [McpServerTool(Name = "close_sketch"), Description("Close/exit the active sketch. Call this before extrude if sketch is still open. After edit_sketch, closing rebuilds the features built from the sketch; the reply lists any feature in error.")]
    public string CloseSketch() => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        bool had = doc.SketchManager.ActiveSketch is not null;
        if (had) doc.SketchManager.InsertSketch(true);
        var errors = had ? ModelState.Errors((object)doc).Values.Select(e => new ModelState.FeatureError(e.Name, e.Code, ModelState.ErrorText(e.Code))).ToList() : [];
        string msg = !had ? "No active sketch." : errors.Count == 0 ? "Sketch closed." : $"Sketch closed. Features in error: {ModelState.Describe(errors)}.";
        return (msg, (object?)new { had_active_sketch = had, features_in_error = errors.Count > 0 ? errors : null });
    }));

    [McpServerTool(Name = "get_sketch_status"), Description("Get diagnostic info: active sketch state, sketch count, sketch names in feature tree.")]
    public string Status() => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        dynamic? active = doc.SketchManager.ActiveSketch;
        var sketches = new List<string>();
        int extrusions = 0, total = 0;
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            total++;
            if ((string)f.GetTypeName2() == "Extrusion") extrusions++;
        }
        foreach (dynamic f in SketchConstraints.AllSketchFeatures(doc)) sketches.Add((string)f.Name);
        string? constrained = null;
        int dims = 0;
        if (active is not null)
        {
            constrained = SketchConstraints.StatusName(SketchConstraints.Status(active));
            dims = SketchConstraints.DimensionCount((dynamic?)SketchConstraints.LastSketchFeature(doc));
        }
        return ("Sketch status.", (object?)new
        {
            has_active_sketch = active is not null,
            active_sketch_definition = constrained, active_sketch_dimensions = active is null ? (int?)null : dims,
            sketch_count = sketches.Count, sketches, extrusion_count = extrusions, feature_count = total,
        });
    }));

    [McpServerTool(Name = "fully_define_sketch"), Description("Add relations and driving dimensions to the active sketch until it is fully defined (SolidWorks' Fully Define Sketch, dimensioned from the origin). Call after drawing and before extrude/cut so the part is editable and its dimensions can be shown on a drawing.")]
    public string FullyDefine([Description("Add driving dimensions (default true). False adds relations only.")] bool dimensions = true) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        bool is3D = false;
        try { is3D = doc.SketchManager.ActiveSketch is { } open && (bool)open.Is3D(); } catch { /* treated as 2D */ }
        // Found by testing: FullyDefineSketch returns an error in a 3D sketch and adds nothing.
        if (is3D) throw new SwException("SolidWorks cannot fully define a 3D sketch. draw_3d_shapes (constrain=true) adds the relations and dimensions itself.");
        FullyDefineResult r = SketchConstraints.FullyDefine(app, doc, doc.SketchManager, dimensions);
        return ($"Sketch is {SketchConstraints.StatusName(r.After).Replace('_', ' ')}.",
            (object?)new { before = SketchConstraints.StatusName(r.Before), after = SketchConstraints.StatusName(r.After), dimensions = SketchConstraints.DimensionCount((dynamic?)SketchConstraints.LastSketchFeature(doc)) });
    }));


    [McpServerTool(Name = "get_sketch_orientation"), Description("Report how the active sketch's 2D axes lie in the 3D model: the sketch x axis, y axis and normal as model-space unit vectors, and the sketch origin in model space. Use it after create_sketch_on_face (or on any plane) to convert a model position into sketch x/y: x = dot(point - origin, x_axis), y = dot(point - origin, y_axis).")]
    public string SketchOrientation([Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        dynamic sketch = doc.SketchManager.ActiveSketch ?? throw new SwException("No active sketch. Call create_sketch or create_sketch_on_face first.");
        dynamic xf = sketch.ModelToSketchTransform;
        double[] a = ((Array)xf.ArrayData).Cast<object>().Select(Convert.ToDouble).ToArray();
        // ArrayData is the row-vector form (sketch = model * M + t): the COLUMNS of M are the sketch axes in model space.
        double[] xAxis = [a[0], a[3], a[6]], yAxis = [a[1], a[4], a[7]], normal = [a[2], a[5], a[8]];
        double[] t = [a[9], a[10], a[11]];
        // The sketch origin satisfies 0 = origin * M + t, so origin = -(M * t).
        double[] origin = [-(a[0] * t[0] + a[1] * t[1] + a[2] * t[2]), -(a[3] * t[0] + a[4] * t[1] + a[5] * t[2]), -(a[6] * t[0] + a[7] * t[1] + a[8] * t[2])];        double k = Units.Meters(1, unit);
        double[] R(double[] v) => v.Select(d => Math.Round(d, 6) + 0.0).ToArray();
        double[] Len(double[] v) => v.Select(d => Math.Round(d / k, 6) + 0.0).ToArray();
        return ("Sketch orientation in model space.", (object?)new
        {
            sketch_x_axis = R(xAxis), sketch_y_axis = R(yAxis), sketch_normal = R(normal),
            sketch_origin = Len(origin), unit = Units.Label(unit),
            note = "A sketch point (x, y) is at model origin + x * sketch_x_axis + y * sketch_y_axis.",
        });
    }));

    [McpServerTool(Name = "check_sketches"), Description("List every sketch in the part with how well defined it is (fully_defined, under_defined, over_defined) and how many driving dimensions it has. Use it to confirm the model is fully dimensioned and constrained before finishing.")]
    public string CheckSketches() => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        var sketches = new List<object>();
        int notDefined = 0;
        // includes sketches held as sub-features, such as a Hole Wizard's placement sketch
        foreach (dynamic f in SketchConstraints.AllSketchFeatures(doc))
        {
            string def = "unknown";
            try { def = SketchConstraints.StatusName(SketchConstraints.Status(f.GetSpecificFeature2())); } catch { /* unavailable */ }
            if (def != "fully_defined") notDefined++;
            sketches.Add(new { name = (string)f.Name, definition = def, dimensions = SketchConstraints.DimensionCount(f) });
        }
        return (notDefined == 0 ? $"All {sketches.Count} sketch(es) are fully defined." : $"{notDefined} of {sketches.Count} sketch(es) are not fully defined.",
            (object?)new { sketch_count = sketches.Count, not_fully_defined = notDefined, sketches });
    }));
    [McpServerTool(Name = "draw_line"), Description("Draw a line in the active sketch. Lines are not auto-dimensioned; call fully_define_sketch when the sketch is complete.")]
    public string Line(double x1 = 0, double y1 = 0, double x2 = 100, double y2 = 0, [Description(UnitDoc)] string? unit = null)
        => Reply.Do(() => Draw("line", false, c => SketchShapes.Line(c, Units.Meters(x1, unit), Units.Meters(y1, unit), Units.Meters(x2, unit), Units.Meters(y2, unit))));

    [McpServerTool(Name = "draw_circle"), Description("Draw a circle in the active sketch, dimensioned by diameter and by its centre position from the origin.")]
    public string Circle(double x = 0, double y = 0, double radius = 25, [Description(UnitDoc)] string? unit = null, [Description(ConstrainDoc)] bool constrain = true)
        => Reply.Do(() => Draw("circle", constrain, c => SketchShapes.Circle(c, Units.Meters(x, unit), Units.Meters(y, unit), Units.Meters(radius, unit))));

    [McpServerTool(Name = "draw_rectangle"), Description("Draw a rectangle in the active sketch, dimensioned by width, height and its corner position from the origin.")]
    public string Rectangle(double x1 = -50, double y1 = -25, double x2 = 50, double y2 = 25, [Description(UnitDoc)] string? unit = null, [Description(ConstrainDoc)] bool constrain = true)
        => Reply.Do(() => Draw("rectangle", constrain, c => SketchShapes.Rectangle(c, Units.Meters(x1, unit), Units.Meters(y1, unit), Units.Meters(x2, unit), Units.Meters(y2, unit))));

    [McpServerTool(Name = "draw_arc"), Description("Draw a counter-clockwise arc by center, radius and start/end angles (degrees). Arcs are not auto-dimensioned; call fully_define_sketch when the sketch is complete.")]
    public string Arc(double cx = 0, double cy = 0, double radius = 25, double start_angle = 0, double end_angle = 90, [Description(UnitDoc)] string? unit = null)
        => Reply.Do(() => Draw("arc", false, c => SketchShapes.Arc(c, Units.Meters(cx, unit), Units.Meters(cy, unit), Units.Meters(radius, unit), start_angle, end_angle)));

    [McpServerTool(Name = "draw_polygon"), Description("Draw a regular polygon (3-100 sides). Not auto-dimensioned; call fully_define_sketch when the sketch is complete.")]
    public string Polygon(double cx = 0, double cy = 0, double radius = 25, int sides = 6, [Description(UnitDoc)] string? unit = null)
        => Reply.Do(() =>
        {
            if (sides is < 3 or > 100) throw new SwException("sides must be between 3 and 100.");
            return Draw("polygon", false, c => SketchShapes.Polygon(c, Units.Meters(cx, unit), Units.Meters(cy, unit), Units.Meters(radius, unit), sides));
        });

    [McpServerTool(Name = "draw_slot"), Description("Draw a slot (two parallel lines closed by two semicircular ends) in the active sketch, centred on (cx, cy). pitch is the distance between the end-arc centres, so the overall length is pitch + 2 * radius and the width is 2 * radius. Dimensioned by radius, pitch and position from the origin.")]
    public string Slot(double cx, double cy, double pitch, double radius,
        [Description("horizontal (default) | vertical")] string orientation = "horizontal", [Description(UnitDoc)] string? unit = null, [Description(ConstrainDoc)] bool constrain = true)
        => Reply.Do(() => Draw("slot", constrain, c => SketchShapes.Slot(c, Units.Meters(cx, unit), Units.Meters(cy, unit), Units.Meters(pitch, unit), Units.Meters(radius, unit),
            string.Equals(orientation, "vertical", StringComparison.OrdinalIgnoreCase))));

    [McpServerTool(Name = "draw_rounded_rectangle"), Description("Draw a rectangle between two opposite corners with rounded corners in the active sketch. radius applies to all four corners; radius_bl/br/tr/tl override a single corner (bottom-left, bottom-right, top-right, top-left). 0 keeps a corner square. Dimensioned by width, height, corner radii and position from the origin.")]
    public string RoundedRectangle(double x1, double y1, double x2, double y2, double radius = 0,
        double? radius_bl = null, double? radius_br = null, double? radius_tr = null, double? radius_tl = null, [Description(UnitDoc)] string? unit = null, [Description(ConstrainDoc)] bool constrain = true)
        => Reply.Do(() => Draw("rounded rectangle", constrain, c => SketchShapes.RoundedRectangle(c,
            Units.Meters(x1, unit), Units.Meters(y1, unit), Units.Meters(x2, unit), Units.Meters(y2, unit),
            Units.Meters(radius_bl ?? radius, unit), Units.Meters(radius_br ?? radius, unit), Units.Meters(radius_tr ?? radius, unit), Units.Meters(radius_tl ?? radius, unit))));

    [McpServerTool(Name = "draw_shapes"), Description("Draw many shapes in the active sketch in ONE call (much faster than repeated draw_* calls). Each shape has a type (line, centerline, circle, rectangle, arc, polygon, slot, rounded_rectangle, spline) and that type's fields, using the same names as the draw_* tools; a centerline (x1, y1, x2, y2) is construction geometry, used as the axis for revolve_sketch; a spline is a smooth curve through points [[x, y], ...], dimensioned point by point from the origin. For a 3D sketch use draw_3d_shapes. Shapes are drawn in order; if one fails, everything this call drew is removed so the sketch is as it was before (keep_partial=true keeps the shapes before the failing one instead). With constrain (default) the sketch ends up fully defined: relations plus dimensions from the origin.")]
    public string Shapes([Description("The shapes to draw, 1-200")] List<ShapeSpec> shapes, [Description(UnitDoc)] string? unit = null, [Description(ConstrainDoc)] bool constrain = true,
        [Description("On a failure, keep the shapes drawn before the failing one instead of removing everything this call drew (default false)")] bool keep_partial = false)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        dynamic sm = doc.SketchManager;
        if (sm.ActiveSketch is null) throw new SwException("No active sketch. Call create_sketch first.");
        No3D(sm.ActiveSketch);
        if (shapes is null || shapes.Count == 0) throw new SwException("shapes is empty.");
        if (shapes.Count > 200) throw new SwException("At most 200 shapes per call.");
        int done = 0;
        Func<double, double> toMeters = v => Units.Meters(v, unit);
        var ctx = new DrawCtx(app, doc, sm, constrain);
        sm.AddToDB = true; // bypass sketch inference, see Draw
        var undo = SketchRollback.Take((object)sm.ActiveSketch);
        try
        {
            SketchConstraints.WithoutDimensionPrompt((object)app, () =>
            {
                foreach (var s in shapes)
                {
                    bool ok;
                    try { ok = s.Draw(ctx, toMeters); }
                    catch (Exception e) { throw new ShapeFailure($"Shape {done + 1} ('{s.Type}'): {FailureText(e)}"); }
                    if (!ok) throw new ShapeFailure($"Shape {done + 1} ('{s.Type}') failed in SolidWorks.");
                    done++;
                }
                // Lines, arcs and polygons have no per-shape recipe: let SolidWorks' Fully Define Sketch settle them. It is not run
                // for the other shapes because the sketch has not been re-solved yet and would still report under defined.
                bool needsFallback = shapes.Any(s => s.Type.Trim().ToLowerInvariant() is "line" or "centerline" or "arc" or "polygon");
                if (constrain && needsFallback)
                    try { SketchConstraints.FullyDefine(app, doc, sm, true); }
                    catch (Exception e) { ctx.Notes.Add($"fully define: {e.Message}"); }
                return true;
            });
        }
        catch (ShapeFailure e) when (keep_partial)
        {
            throw new SwException($"{e.Message} keep_partial is set, so the {done} shape(s) before it remain.");
        }
        catch (Exception e)
        {
            throw new SwException($"{FailureText(e)}{Undo(doc, sm, undo)} None of the {shapes.Count} shape(s) were kept.");
        }
        finally { sm.AddToDB = false; }
        return ($"Drew {done} shape(s).", (object?)new { shapes_drawn = done, definition = Definition(ctx) });
    }));

    /// <summary>One shape in draw_shapes failed (as opposed to an unexpected error around the loop).</summary>
    private sealed class ShapeFailure(string message) : Exception(message);
}
