using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Reference planes, for sketches that do not lie on a standard plane or a face: an offset or angled plane, a mid plane,
/// a plane through three vertices, normal to an edge, or parallel to a plane through a vertex.
/// Found by probing on SolidWorks 2026: InsertRefPlane reads its references by selection mark (0, 1, 2), each with its
/// constraint (swRefPlaneReferenceConstraints_e); the first reference must have mark 0, or the call returns null.
/// Offset = Distance (8) on one plane or face, plus OptionFlip (256) for the other side; angle = Angle (16) on the plane
/// plus Coincident (4) on the edge it turns about; mid plane = MidPlane (128) on both; three points = Coincident on each
/// vertex; normal to an edge = Perpendicular (2) on the edge plus Coincident on the vertex; parallel through a point =
/// Parallel (1) plus Coincident. RefPlane.Transform gives the plane's axes (its normal is the third row) and a point on it.
/// </summary>
[McpServerToolType]
public sealed class PlaneTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft) for distances and points. Defaults to the current default unit. Angles are always degrees.";
    private const string RefDoc = "'Front', 'Top' or 'Right', the name of another plane (e.g. 'Plane1'), or 'face:x,y,z' (the flat face through " +
                                  "that point, from get_geometry)";

    private const int Parallel = 1, Perpendicular = 2, Coincident = 4, Distance = 8, Angle = 16, MidPlane = 128, Flip = 256;   // swRefPlaneReferenceConstraints_e

    private static readonly string[] Methods = ["offset", "angle", "mid", "three_points", "normal_to_edge", "parallel_through_point"];

    /// <summary>A resolved reference and how to select it with a mark.</summary>
    private sealed record Ref(string Description, Func<int, bool> Select, object? Entity = null);

    private static dynamic Part(SolidWorksSession sw, dynamic app)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("The active document is not a part.");
        return doc;
    }

    private static double[] D(object a) => ((Array)a).Cast<object>().Select(Convert.ToDouble).ToArray();

    private static double L(double v, string? unit) => Math.Round(v / Units.Meters(1, unit), 4) + 0.0;

    /// <summary>A point 'x,y,z', with or without a 'face:', 'edge:' or 'vertex:' prefix, in metres.</summary>
    private static double[] Point(string spec, string? unit, string param)
    {
        string s = spec.Trim();
        int colon = s.IndexOf(':');
        if (colon >= 0) s = s[(colon + 1)..];
        var parts = s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            throw new SwException($"{param} '{spec}' must be a point 'x,y,z', e.g. '0,20,15'.");
        return parts.Select(p => Units.Meters(double.Parse(p, CultureInfo.InvariantCulture), unit)).ToArray();
    }

    private static string Show(double[] p, string? unit) => string.Join(",", p.Select(v => L(v, unit)));

    /// <summary>A plane (by name) or a flat face (by a point on it).</summary>
    private static Ref PlaneOrFace(object docObj, string? spec, string? unit, string param)
    {
        dynamic doc = docObj;
        if (string.IsNullOrWhiteSpace(spec)) throw new SwException($"{param} is required: {RefDoc}.");
        string s = spec.Trim();
        if (s.StartsWith("face:", StringComparison.OrdinalIgnoreCase) || char.IsDigit(s[0]) || s[0] is '-' or '.')
        {
            double[] p = Point(s, unit, param);
            dynamic face = SketchTools.Nearest(doc, false, p[0], p[1], p[2])
                ?? throw new SwException($"No face within 0.5 mm of {Show(p, unit)}. Use get_geometry for points on the part.");
            if (!(bool)face.GetSurface().IsPlane()) throw new SwException($"The face at {Show(p, unit)} is not flat; {param} needs a plane or a flat face.");
            return new Ref($"face at {Show(p, unit)}", mark => SketchTools.SelectWithMark(doc, face, mark));
        }
        var feats = ModelState.Features((object)doc);
        string name = SketchTools.StandardPlane(doc, s) ?? s;
        var f = ModelState.Find(feats, name);
        if (f is null || f.Type != "RefPlane")
        {
            var planes = feats.Where(x => x.Type == "RefPlane").Select(x => x.Name);
            throw new SwException($"No plane named '{s}'. Planes: {string.Join(", ", planes)}. Or give 'face:x,y,z' for a flat face.");
        }
        dynamic feature = f.Feature;
        return new Ref(f.Name, mark => (bool)feature.Select2(true, mark));
    }

    private static Ref Edge(object docObj, string? spec, string? unit, bool straight)
    {
        dynamic doc = docObj;
        if (string.IsNullOrWhiteSpace(spec)) throw new SwException("edge is required: a point 'x,y,z' on the edge, from get_geometry.");
        double[] p = Point(spec, unit, "edge");
        dynamic edge = SketchTools.Nearest(doc, true, p[0], p[1], p[2])
            ?? throw new SwException($"No edge within 0.5 mm of {Show(p, unit)}. Use get_geometry for edge points.");
        if (straight && !(bool)edge.GetCurve().IsLine()) throw new SwException($"The edge at {Show(p, unit)} is not straight; a plane can only turn about a straight edge.");
        return new Ref($"edge at {Show(p, unit)}", mark => SketchTools.SelectWithMark(doc, edge, mark), ComDispatch.Unwrap((object)edge));
    }

    /// <summary>The vertex (corner) of the part at a point: the start or end of an edge in get_geometry.</summary>
    private static Ref Vertex(object docObj, string spec, string? unit)
    {
        dynamic doc = docObj;
        double[] p = Point(spec, unit, "points");
        dynamic? best = null;
        double bestDist = 0.0005;
        if (doc.GetBodies2(0, false) is object[] bodies)
            foreach (dynamic body in bodies)
                if (body.GetVertices() is object[] vs)
                    foreach (dynamic v in vs)
                    {
                        double[] q = D(v.GetPoint());
                        double d = Math.Sqrt(Math.Pow(q[0] - p[0], 2) + Math.Pow(q[1] - p[1], 2) + Math.Pow(q[2] - p[2], 2));
                        if (d <= bestDist) { bestDist = d; best = v; }
                    }
        if (best is null) throw new SwException($"No corner (vertex) within 0.5 mm of {Show(p, unit)}. Use the start or end point of an edge from get_geometry.");
        dynamic vertex = best;
        return new Ref($"vertex at {Show(p, unit)}", mark => SketchTools.SelectWithMark(doc, vertex, mark), ComDispatch.Unwrap((object)vertex));
    }

    [McpServerTool(Name = "create_plane"), Description(
        "Create a reference plane, to sketch on where there is no standard plane or flat face: for angled features, sweep profiles " +
        "and loft sections. method: offset (parallel to reference at distance), angle (reference turned by angle about a straight " +
        "edge that lies in the new plane), mid (halfway between reference and second), three_points (through three corners of the " +
        "part), normal_to_edge (perpendicular to an edge at a corner on it: the profile plane for a sweep along that edge), " +
        "parallel_through_point (parallel to reference through a corner). flip puts an offset on the other side, or turns an " +
        "angle the other way. Edge and corner points come from get_geometry (corners are edge start/end points). The reply gives " +
        "the plane's name, normal and a point on it; sketch on it with create_sketch(plane=<name>).")]
    public string CreatePlane(
        [Description("offset | angle | mid | three_points | normal_to_edge | parallel_through_point")] string method,
        [Description("The plane or face it is built from (offset, angle, mid, parallel_through_point): " + RefDoc)] string? reference = null,
        [Description("offset: distance from the reference (along its normal; for a face, away from the part)")] double? distance = null,
        [Description("angle: degrees between the reference and the new plane, 0-180 exclusive")] double? angle = null,
        [Description("angle: a point 'x,y,z' on the straight edge to turn about; normal_to_edge: a point on the edge")] string? edge = null,
        [Description("three_points: three corner points 'x,y,z'; normal_to_edge and parallel_through_point: one corner point")] List<string>? points = null,
        [Description("mid: the other plane or face: " + RefDoc)] string? second = null,
        [Description("Offset to the other side of the reference, or turn the angle the other way (default false)")] bool flip = false,
        [Description("Name for the new plane, e.g. 'Profile Plane' (default: SolidWorks names it Plane1, Plane2...)")] string? name = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        string m = method?.Trim().ToLowerInvariant() ?? "";
        if (!Methods.Contains(m)) throw new SwException($"Unknown method '{method}'. Use {string.Join(", ", Methods)}.");
        _ = Units.Meters(1, unit);   // validates the unit
        int np = points?.Count ?? 0;
        void Unused(bool given, string param) { if (given) throw new SwException($"{param} does not apply to method {m}."); }
        Unused(distance is not null && m != "offset", "distance");
        Unused(angle is not null && m != "angle", "angle");
        Unused(edge is not null && m is not ("angle" or "normal_to_edge"), "edge");
        Unused(np > 0 && m is not ("three_points" or "normal_to_edge" or "parallel_through_point"), "points");
        Unused(second is not null && m != "mid", "second");
        Unused(reference is not null && m is "three_points" or "normal_to_edge", "reference");
        Unused(flip && m is not ("offset" or "angle"), "flip");

        dynamic doc = Part(sw, app);
        if (doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        var feats = ModelState.Features((object)doc);
        string? newName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (newName is not null && ModelState.Find(feats, newName) is not null) throw new SwException($"A feature named '{newName}' already exists.");

        var refs = new List<(Ref R, int Constraint)>();
        double v1 = 0;
        string what;
        switch (m)
        {
            case "offset":
            {
                if (distance is not double dv || !double.IsFinite(dv) || dv <= 0) throw new SwException("offset needs a distance greater than 0 (use flip for the other side).");
                v1 = Units.Meters(dv, unit);
                var r = PlaneOrFace((object)doc, reference, unit, "reference");
                refs.Add((r, Distance | (flip ? Flip : 0)));
                what = $"{dv}{Units.Label(unit)} from {r.Description}{(flip ? " (flipped)" : "")}";
                break;
            }
            case "angle":
            {
                if (angle is not double av || !double.IsFinite(av) || av <= 0 || av >= 180) throw new SwException("angle needs an angle between 0 and 180 degrees (use flip to turn the other way).");
                v1 = av * Math.PI / 180;
                var r = PlaneOrFace((object)doc, reference, unit, "reference");
                var e = Edge((object)doc, edge, unit, true);
                refs.Add((r, Angle | (flip ? Flip : 0)));
                refs.Add((e, Coincident));
                what = $"{av}° from {r.Description} about the {e.Description}{(flip ? " (flipped)" : "")}";
                break;
            }
            case "mid":
            {
                var a = PlaneOrFace((object)doc, reference, unit, "reference");
                var b = PlaneOrFace((object)doc, second, unit, "second");
                if (a.Description == b.Description) throw new SwException("reference and second are the same; a mid plane needs two different planes or faces.");
                refs.Add((a, MidPlane));
                refs.Add((b, MidPlane));
                what = $"midway between {a.Description} and {b.Description}";
                break;
            }
            case "three_points":
            {
                if (np != 3) throw new SwException("three_points needs exactly three corner points in points.");
                var vs = points!.Select(p => Vertex((object)doc, p, unit)).ToList();
                if (vs.Select(v => v.Description).Distinct().Count() < 3) throw new SwException("The three points must be three different corners.");
                refs.AddRange(vs.Select(v => (v, Coincident)));
                what = $"through the {string.Join(", ", vs.Select(v => v.Description))}";
                break;
            }
            case "normal_to_edge":
            {
                if (np != 1) throw new SwException("normal_to_edge needs one corner point in points: the end of the edge where the plane goes.");
                var e = Edge((object)doc, edge, unit, false);
                var v = Vertex((object)doc, points![0], unit);
                // SolidWorks takes a corner off the edge too, and puts the plane through it normal to the nearest point of
                // the curve: not what was asked for.
                dynamic ve = new ComDispatch(v.Entity!), ee = new ComDispatch(e.Entity!);
                double[] q = D(ve.GetPoint()), c = D(ee.GetClosestPointOn(q[0], q[1], q[2]));
                if (Math.Sqrt(Math.Pow(q[0] - c[0], 2) + Math.Pow(q[1] - c[1], 2) + Math.Pow(q[2] - c[2], 2)) > 1e-6)
                    throw new SwException($"The {v.Description} is not on the {e.Description}. Use one of the edge's end points (its start or end in get_geometry).");
                refs.Add((e, Perpendicular));
                refs.Add((v, Coincident));
                what = $"normal to the {e.Description} at the {v.Description}";
                break;
            }
            default:   // parallel_through_point
            {
                if (np != 1) throw new SwException("parallel_through_point needs one corner point in points.");
                var r = PlaneOrFace((object)doc, reference, unit, "reference");
                var v = Vertex((object)doc, points![0], unit);
                refs.Add((r, Parallel));
                refs.Add((v, Coincident));
                what = $"parallel to {r.Description} through the {v.Description}";
                break;
            }
        }

        var errorsBefore = ModelState.Errors((object)doc);
        doc.ClearSelection2(true);
        for (int i = 0; i < refs.Count; i++)
            if (!refs[i].R.Select(i)) { doc.ClearSelection2(true); throw new SwException($"Could not select the {refs[i].R.Description}."); }
        int C(int i) => i < refs.Count ? refs[i].Constraint : 0;
        dynamic? feat = doc.FeatureManager.InsertRefPlane(C(0), v1, C(1), 0.0, C(2), 0.0);
        doc.ClearSelection2(true);
        if (feat is null) throw new SwException(m switch
        {
            "three_points" => "SolidWorks could not make a plane through those corners. Are they in a line?",
            "normal_to_edge" => "SolidWorks could not make the plane. The corner must be on the edge (one of its end points).",
            "mid" => "SolidWorks could not make a mid plane between those two references.",
            _ => "SolidWorks could not make the plane from those references.",
        });
        var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors((object)doc));
        if (errors.Count > 0)
        {
            doc.ClearSelection2(true);
            if ((bool)feat.Select2(false, 0)) doc.EditDelete();
            throw new SwException($"The plane came out in error and was removed: {ModelState.Describe(errors)}.");
        }
        if (newName is not null) feat.Name = newName;

        double[] tf = D(feat.GetSpecificFeature2().Transform.ArrayData);
        double[] normal = [tf[6], tf[7], tf[8]];
        double[] origin = [tf[9], tf[10], tf[11]];
        string planeName = feat.Name;
        return ($"{planeName}: {what}. Sketch on it with create_sketch(plane=\"{planeName}\").", (object?)new
        {
            plane = planeName,
            method = m,
            references = refs.Select(r => r.R.Description).ToArray(),
            distance = m == "offset" ? distance : null,
            angle = m == "angle" ? angle : null,
            flip,
            normal = normal.Select(v => Math.Round(v, 6) + 0.0).ToArray(),
            point_on_plane = origin.Select(v => L(v, unit)).ToArray(),
            unit = Units.Label(unit),
        });
    }));
}
