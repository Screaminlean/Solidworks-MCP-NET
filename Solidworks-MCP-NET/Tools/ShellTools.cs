using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Shell: hollows a solid part to a wall thickness, removing the faces named by a point on each to open it. The faces
/// are found and checked before anything is built; the feature is checked like a pattern (removed again if it fails or
/// comes out in error) and the reply gives the change in volume.
/// </summary>
[McpServerToolType]
public sealed class ShellTools(SolidWorksSession sw)
{
    private const int MaxFaces = 50;

    private static double[] ParsePoint(string text, string? unit)
    {
        var parts = (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            throw new SwException($"Face point '{text}' must be three numbers 'x,y,z' (model space), e.g. '0,0,10'.");
        return parts.Select(p => Units.Meters(double.Parse(p, CultureInfo.InvariantCulture), unit)).ToArray();
    }

    [McpServerTool(Name = "shell"), Description(
        "Hollow the part to a wall thickness (Shell), for enclosures, cases, cups and housings. Name each face to remove by a model-space " +
        "point on it, from get_geometry: the open top of a box is its top face. With no faces the part becomes a closed hollow body. " +
        "Walls grow inward from the outside faces unless outward=true, which keeps the inside at the old size and grows the part. " +
        "Shell after the features that shape the outside (fillets included) and before holes and cuts that go through the walls. " +
        "Verify with the reply's volume_change: an open-top box of w x d x h with wall t keeps w*d*h - (w-2t)*(d-2t)*(h-t).")]
    public string Shell(
        [Description("Wall thickness, more than 0")] double thickness,
        [Description("Faces to remove, each as a model-space point 'x,y,z' on the face, e.g. [\"0,0,10\"]. Leave out for a closed hollow body.")] List<string>? faces = null,
        [Description("Grow the walls outward instead of inward (default false)")] bool outward = false,
        [Description("Length unit (mm, cm, m, inch, ft) for thickness and points. Defaults to the current default unit.")] string? unit = null,
        [Description("Optional name for the shell feature as it shows in the feature tree, e.g. 'Enclosure Walls'. Default: a name from the values, such as 'Shell 2mm'.")] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = PatternTools.Part(sw, app);
        if (doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        string? wanted = FeatureNames.Check((object)doc, name);
        double t = Units.Meters(thickness, unit);
        if (!(t > 0 && double.IsFinite(t))) throw new SwException("thickness must be more than 0.");
        if (doc.GetBodies2(0, false) is not object[] { Length: > 0 }) throw new SwException("The part has no solid body to shell.");

        var points = faces ?? [];
        if (points.Count > MaxFaces) throw new SwException($"At most {MaxFaces} faces per call.");
        var picked = new List<object>();
        var pts = new List<double[]>();
        for (int i = 0; i < points.Count; i++)
        {
            double[] p = ParsePoint(points[i], unit);
            dynamic? face = SketchTools.Nearest(doc, false, p[0], p[1], p[2]);
            if (face is null) throw new SwException($"No face within 0.5 mm of {points[i].Trim()}. Use get_geometry for points on the part.");
            for (int j = 0; j < picked.Count; j++)
                if (SameFace(picked[j], face, pts[j], p))
                    throw new SwException($"Face points {j + 1} and {i + 1} are on the same face.");
            picked.Add((object)face);
            pts.Add(p);
        }

        var before = ModelState.Features((object)doc).Select(f => f.Id).ToHashSet();
        string dir = outward ? " Outward" : "";
        string fallback = $"Shell {FeatureNames.Len(thickness, unit)}{dir}";
        string hint = points.Count == 0
            ? "Check that the thickness is less than half the part's thinnest section."
            : "Check that the thickness is less than half the part's thinnest section and less than the smallest fillet radius on the inside, and that the faces can be removed (a face that is the whole side of a revolved or curved body may not open).";
        return PatternTools.Build((object)doc, "Shell", unit, [], hint, "the shell changed nothing", () =>
        {
            doc.ClearSelection2(true);
            foreach (dynamic f in picked)
                if (!(bool)f.Select4(true, new System.Runtime.InteropServices.DispatchWrapper(null))) throw new SwException("Could not select a face to remove.");
            object? feat = null;
            try { feat = doc.FeatureManager.InsertFeatureShell(t, outward); }
            catch (System.Runtime.InteropServices.COMException) { /* older form below */ }
            // Some releases return nothing: take the new Shell feature from the tree.
            feat ??= NewShell((object)doc, before);
            if (feat is null)
            {
                try { doc.InsertFeatureShell(t, outward); } catch { /* reported as failed */ }
                feat = NewShell((object)doc, before);
            }
            return feat;
        }, new
        {
            thickness = Math.Round(t / Units.Meters(1, unit), 4), unit = Units.Label(unit), outward, faces_removed = picked.Count,
        }, wanted, fallback);
    }));

    /// <summary>Two picked faces are one face when each holds the other's point and their areas match (COM gives each pick its own wrapper).</summary>
    private static bool SameFace(object a, dynamic b, double[] pa, double[] pb)
    {
        static double Off(dynamic f, double[] p)
        {
            double[] c = ((Array)f.GetClosestPointOn(p[0], p[1], p[2])).Cast<object>().Select(Convert.ToDouble).ToArray();
            return Math.Sqrt(Math.Pow(c[0] - p[0], 2) + Math.Pow(c[1] - p[1], 2) + Math.Pow(c[2] - p[2], 2));
        }
        dynamic fa = a;
        try
        {
            return Off(fa, pb) < 1e-7 && Off(b, pa) < 1e-7 && Math.Abs((double)fa.GetArea() - (double)b.GetArea()) < 1e-12;
        }
        catch { return false; }
    }

    private static object? NewShell(object docObj, HashSet<int> before)
        => ModelState.Features(docObj).LastOrDefault(f => !before.Contains(f.Id) && f.Type == "Shell")?.Feature;
}
