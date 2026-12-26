using System.ComponentModel;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

[McpServerToolType]
public sealed class GeometryTools(SolidWorksSession sw)
{
    private const int MaxItems = 300;

    private static double[] D(object? o) => ((Array)o!).Cast<object>().Select(Convert.ToDouble).ToArray();

    [McpServerTool(Name = "get_geometry"), Description(
        "Report the active part's solid bodies: bounding box, faces and edges, in model-space coordinates. " +
        "Every face/edge has a 'point' that lies ON it (for an edge, halfway along it, so it names that edge alone): pass it to " +
        "create_sketch_on_face (faces) or select_edge (edges). Edge type is line, arc, circle (a full rim, e.g. of a hole) or curve; " +
        "arcs and circles also give center, axis and radius. " +
        "Use this instead of guessing coordinates, because axis orientation depends on the template (Y-up vs Z-up).")]
    public string Geometry(
        [Description("Include edges (default true)")] bool include_edges = true,
        [Description("Include faces (default true)")] bool include_faces = true,
        [Description("Length unit for returned coordinates. Defaults to the current default unit.")] string? unit = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("get_geometry needs an active part document.");

        double k = Units.Meters(1, unit);
        double R(double v) => Math.Round(v / k, 3);
        double[] P(double[] p) => [R(p[0]), R(p[1]), R(p[2])];

        object? bodiesObj = doc.GetBodies2(0, false); // swSolidBody, all
        if (bodiesObj is not object[] bodies || bodies.Length == 0)
            return ("No solid bodies in the active part.", (object?)new { body_count = 0 });

        var result = new List<object>();
        foreach (dynamic b in bodies)
        {
            double[] box = D(b.GetBodyBox());
            var faces = new List<object>();
            var edges = new List<object>();
            int faceTotal = 0, edgeTotal = 0;

            if (include_faces && b.GetFaces() is object[] fs)
            {
                faceTotal = fs.Length;
                foreach (dynamic f in fs.Take(MaxItems))
                {
                    double[] fb = D(f.GetBox());
                    double[] on = D(f.GetClosestPointOn((fb[0] + fb[3]) / 2, (fb[1] + fb[4]) / 2, (fb[2] + fb[5]) / 2));
                    bool planar = false; double[]? normal = null;
                    try
                    {
                        dynamic surf = f.GetSurface();
                        planar = (bool)surf.IsPlane();
                        if (planar) { var n = D(f.Normal); normal = [Math.Round(n[0], 4), Math.Round(n[1], 4), Math.Round(n[2], 4)]; }
                    }
                    catch { /* non-fatal: leave planar/normal unset */ }
                    faces.Add(new { point = P(on), planar, normal, area = Math.Round((double)f.GetArea() / (k * k), 3) });
                }
            }

            if (include_edges && b.GetEdges() is object[] es)
            {
                edgeTotal = es.Length;
                foreach (dynamic e in es.Take(MaxItems))
                {
                    dynamic? sv = e.GetStartVertex(), ev = e.GetEndVertex();
                    double[]? s = sv is null ? null : D(sv.GetPoint());
                    double[]? en = ev is null ? null : D(ev.GetPoint());
                    dynamic? curve = e.GetCurve();
                    bool line = curve is not null && (bool)curve.IsLine();
                    bool circle = curve is not null && (bool)curve.IsCircle();
                    double[]? on = line && s is not null && en is not null
                        ? [(s[0] + en[0]) / 2, (s[1] + en[1]) / 2, (s[2] + en[2]) / 2]
                        : MidPoint((object)e) ?? s ?? en;
                    double[]? cp = null;
                    if (circle) { try { cp = D(curve!.CircleParams); } catch { /* reported without centre */ } }
                    bool full = circle && sv is null && ev is null;   // a full circle (a hole's rim) has no vertices
                    edges.Add(new
                    {
                        type = line ? "line" : circle ? (full ? "circle" : "arc") : "curve",
                        point = on is null ? null : P(on),
                        start = s is null ? null : P(s),
                        end = en is null ? null : P(en),
                        center = cp is null ? null : P(cp[..3]),
                        axis = cp is null ? null : new[] { Math.Round(cp[3], 4) + 0.0, Math.Round(cp[4], 4) + 0.0, Math.Round(cp[5], 4) + 0.0 },
                        radius = cp is null ? (double?)null : R(cp[6]),
                    });
                }
            }

            result.Add(new
            {
                bbox_min = P(box[..3]), bbox_max = P(box[3..]),
                size = new[] { R(box[3] - box[0]), R(box[4] - box[1]), R(box[5] - box[2]) },
                face_count = faceTotal, edge_count = edgeTotal,
                truncated = faceTotal > MaxItems || edgeTotal > MaxItems,
                faces, edges,
            });
        }
        return ($"{result.Count} body(ies). Coordinates in {Units.Label(unit)}.", (object?)new { body_count = result.Count, bodies = result });
    }));

    /// <summary>
    /// A point halfway along the edge, from its own parameter range. Unlike a vertex, which the neighbouring edges share,
    /// it picks out this edge alone; and a full circle has no vertex at all. Edge.Evaluate2 follows the edge's direction:
    /// the curve's own Evaluate2 at the same parameter is the wrong point when the edge runs against its curve.
    /// </summary>
    private static double[]? MidPoint(dynamic edge)
    {
        try
        {
            double[] p = D(edge.GetCurveParams2());   // start xyz, end xyz, start parameter, end parameter, ...
            double[] at = D((object)edge.Evaluate2((p[6] + p[7]) / 2, 0));   // typed first: a range on a dynamic result fails at run time
            return at[..3];
        }
        catch { return null; }
    }
}
