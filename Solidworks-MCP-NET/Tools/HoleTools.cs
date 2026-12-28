using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Hole Wizard holes: drilled, clearance, counterbored, countersunk and tapped, sized from the standard's tables. The
/// hole is created on a planar face, then its placement sketch is edited so the holes sit exactly at the given
/// positions and the sketch is fully defined. A hole that fails or comes out in error is removed again.
/// </summary>
[McpServerToolType]
public sealed class HoleTools(SolidWorksSession sw)
{
    private enum Kind { Hole, Clearance, Counterbore, Countersink, Tapped }

    /// <summary>A Hole Wizard standard: its swWzdHoleStandards_e index and swWzdHoleStandardFastenerTypes_e per kind.</summary>
    private sealed record Standard(string Name, int Index, bool Metric, Dictionary<Kind, int> Fastener, Dictionary<Kind, string> Examples);

    private static readonly Standard[] Standards =
    [
        new("ISO", 8, true,
            new() { [Kind.Hole] = 143, [Kind.Clearance] = 144, [Kind.Counterbore] = 139, [Kind.Countersink] = 140, [Kind.Tapped] = 147 },
            new() { [Kind.Hole] = "'6' or 'Ø6.0'", [Kind.Clearance] = "'M6'", [Kind.Counterbore] = "'M6'", [Kind.Countersink] = "'M6'", [Kind.Tapped] = "'M6'" }),
        new("ANSI Metric", 1, true,
            new() { [Kind.Hole] = 39, [Kind.Clearance] = 40, [Kind.Counterbore] = 33, [Kind.Countersink] = 35, [Kind.Tapped] = 43 },
            new() { [Kind.Hole] = "'6' or 'Ø6.0'", [Kind.Clearance] = "'M6'", [Kind.Counterbore] = "'M6'", [Kind.Countersink] = "'M6'", [Kind.Tapped] = "'M6x1.0'" }),
        new("ANSI Inch", 0, false,
            new() { [Kind.Hole] = 19, [Kind.Clearance] = 22, [Kind.Counterbore] = 9, [Kind.Countersink] = 13, [Kind.Tapped] = 27 },
            new() { [Kind.Hole] = "'1/4' (fractional drill sizes)", [Kind.Clearance] = "'#10' or '1/4'", [Kind.Counterbore] = "'#10' or '1/4'", [Kind.Countersink] = "'#10' or '1/4'", [Kind.Tapped] = "'1/4-20' or '#10-32'" }),
    ];

    // swWzdGeneralHoleTypes_e
    private static int GenericType(Kind k) => k switch { Kind.Counterbore => 0, Kind.Countersink => 1, Kind.Tapped => 4, _ => 2 };

    private static readonly string[] Fits = ["close", "normal", "loose"];   // HoleFit 0, 1, 2
    private const double DrillAngle = 118 * Math.PI / 180;
    private const double OnFace = 1e-5;   // a position must lie within 0.01 mm of the face
    private const int MaxPositions = 200;
    private const double ThreadShare = 0.8;   // default thread depth as a share of a blind tapped hole's depth, when the standard's is too deep

    private static dynamic Part(SolidWorksSession sw, dynamic app)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("The active document is not a part.");
        return doc;
    }

    private static Kind ParseKind(string? type) => (type ?? "").Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ') switch
    {
        "hole" or "drill" or "simple" or "plain" => Kind.Hole,
        "clearance" or "clearance hole" => Kind.Clearance,
        "counterbore" or "cbore" or "counter bore" => Kind.Counterbore,
        "countersink" or "csk" or "counter sink" => Kind.Countersink,
        "tapped" or "tap" or "threaded" or "tapped hole" => Kind.Tapped,
        _ => throw new SwException($"Unknown type '{type}'. Use hole, clearance, counterbore, countersink or tapped."),
    };

    private static Standard ParseStandard(string? name)
    {
        string k = (name ?? "ISO").Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        return k switch
        {
            "iso" => Standards[0],
            "ansi metric" or "ansimetric" or "ansi mm" => Standards[1],
            "ansi inch" or "ansiinch" or "ansi" or "inch" => Standards[2],
            _ => throw new SwException($"Unknown standard '{name}'. Use ISO, ANSI Metric or ANSI Inch."),
        };
    }

    /// <summary>The size as the standard's table spells it: a bare metric drill diameter such as 6 becomes "Ø6.0".</summary>
    private static string SizeName(string size, Kind kind, Standard std)
    {
        string s = size.Trim();
        if (kind == Kind.Hole && std.Metric && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            return "Ø" + d.ToString("0.0##", CultureInfo.InvariantCulture);
        return s;
    }

    private static double[] ParsePoint(string text, string? unit)
    {
        var parts = (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            throw new SwException($"Position '{text}' must be three numbers 'x,y,z' (model space), e.g. '10,5,20'.");
        return parts.Select(p => Units.Meters(double.Parse(p, CultureInfo.InvariantCulture), unit)).ToArray();
    }

    private static double Distance(double[] a, double[] b) => Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2) + Math.Pow(a[2] - b[2], 2));

    private static double[] ClosestOn(dynamic face, double[] p)
        => ((Array)face.GetClosestPointOn(p[0], p[1], p[2])).Cast<object>().Select(Convert.ToDouble).Take(3).ToArray();

    /// <summary>The 12 Value arguments of HoleWizard5, which mean different things per hole type (found by probing).</summary>
    private static double[] Values(Kind kind, bool blind, int fit, double? threadDepth,
        double? cboreDia, double? cboreDepth, double? cskDia, double? cskAngle)
    {
        switch (kind)
        {
            case Kind.Hole:
            case Kind.Clearance:
            {
                // Zeros: any -1 here makes through-all fail. V1 = fit, V2 = drill-point angle (0 would cut an endless cone).
                var v = new double[12];
                v[0] = kind == Kind.Clearance ? fit : 0;
                v[1] = blind ? DrillAngle : 0;
                return v;
            }
            default:
            {
                // -1 takes the standard's value. Counterbore: V1 diameter, V2 depth, V4 fit. Countersink: V1 diameter,
                // V2 angle, V4 fit. Tapped: V1 thread depth.
                var v = Enumerable.Repeat(-1.0, 12).ToArray();
                if (kind == Kind.Counterbore) { v[0] = cboreDia ?? -1; v[1] = cboreDepth ?? -1; v[3] = fit; }
                if (kind == Kind.Countersink) { v[0] = cskDia ?? -1; v[1] = cskAngle ?? -1; v[3] = fit; }
                if (kind == Kind.Tapped) v[0] = threadDepth ?? -1;
                return v;
            }
        }
    }

    private static object? Create(dynamic doc, dynamic face, Kind kind, Standard std, string size, bool blind, double depth, double[] v)
    {
        doc.ClearSelection2(true);
        if (!(bool)face.Select4(false, new DispatchWrapper(null))) throw new SwException("Could not select the face for the hole.");
        try
        {
            return doc.FeatureManager.HoleWizard5(
                GenericType(kind), std.Index, std.Fastener[kind], size, (short)(blind ? 0 : 1), // swEndCondBlind / ThroughAll
                -1.0, blind ? depth : -1.0, -1.0,                                               // Diameter, Depth, Length
                v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11],
                "", false, true, true, true, true, false);   // ThreadClass, RevDir, FeatureScope, AutoSelect, AsmScope, AutoSelectComponents, Propagate
        }
        finally { doc.ClearSelection2(true); }
    }

    private static bool Delete(dynamic doc, dynamic feat)
    {
        doc.ClearSelection2(true);
        try { return (bool)feat.Select2(false, 0) && (bool)doc.Extension.DeleteSelection2(0); }
        catch { return false; }
        finally { doc.ClearSelection2(true); }
    }

    /// <summary>The hole's placement sketch: the sub-sketch that holds only points (the other one is the hole profile).</summary>
    private static dynamic? PlacementSketch(dynamic feat)
    {
        for (dynamic? sf = feat.GetFirstSubFeature(); sf is not null; sf = sf.GetNextSubFeature())
        {
            if ((string)sf.GetTypeName2() != "ProfileFeature") continue;
            dynamic sketch = sf.GetSpecificFeature2();
            if (sketch.GetSketchSegments() is not object[] { Length: > 0 }) return sf;
        }
        return null;
    }

    /// <summary>
    /// Moves the hole's placement point to the first position, adds a point per further position and fully defines
    /// the sketch from the origin. Returns the sketch's definition status.
    /// </summary>
    private static string Place(dynamic app, dynamic doc, dynamic feat, List<double[]> positions)
    {
        dynamic placement = PlacementSketch(feat) ?? throw new SwException("Could not find the hole's placement sketch.");
        string name = placement.Name;
        dynamic sm = doc.SketchManager;
        doc.ClearSelection2(true);
        if (!(bool)placement.Select2(false, 0)) throw new SwException($"Could not select the placement sketch {name}.");
        doc.EditSketch();
        doc.ClearSelection2(true);
        dynamic sketch = sm.ActiveSketch ?? throw new SwException($"Could not open the placement sketch {name}.");
        try
        {
            // ArrayData is the row-vector form: sketch = model * M + t, M row-major in a[0..8], t in a[9..11].
            double[] a = ((Array)sketch.ModelToSketchTransform.ArrayData).Cast<object>().Select(Convert.ToDouble).ToArray();
            double[] ToSketch(double[] p) =>
            [
                p[0] * a[0] + p[1] * a[3] + p[2] * a[6] + a[9],
                p[0] * a[1] + p[1] * a[4] + p[2] * a[7] + a[10],
                p[0] * a[2] + p[1] * a[5] + p[2] * a[8] + a[11],
            ];
            if (sketch.GetSketchPoints2() is not object[] { Length: 1 } existing)
                throw new SwException($"The placement sketch {name} does not hold exactly one point.");
            double[] first = ToSketch(positions[0]);
            if (!(bool)((dynamic)existing[0]).SetCoords(first[0], first[1], first[2])) throw new SwException("Could not move the hole to the first position.");
            sm.AddToDB = true;
            try
            {
                foreach (double[] p in positions.Skip(1))
                {
                    double[] s = ToSketch(p);
                    if (sm.CreatePoint(s[0], s[1], s[2]) is null) throw new SwException("Could not add a hole position.");
                }
            }
            finally { sm.AddToDB = false; }
            // a position on a sketch axis (a coordinate of 0) cannot be dimensioned: tie it to the origin's axis first
            SketchConstraints.TiePointsToOriginAxes(doc, sm.ActiveSketch);
            SketchConstraints.FullyDefine(app, doc, sm, true);
            return SketchConstraints.StatusName(SketchConstraints.Status(sm.ActiveSketch));
        }
        finally
        {
            if (sm.ActiveSketch is not null) sm.InsertSketch(true);
            doc.ForceRebuild3(false);
        }
    }

    [McpServerTool(Name = "hole_wizard"), Description(
        "Add standard holes with the Hole Wizard: a drilled hole, a screw clearance hole, a counterbore or countersink for a screw, or a " +
        "tapped hole, sized from the standard's tables. All positions must lie on one planar face of the part (model-space points from " +
        "get_geometry); the holes go into the part, normal to the face, and form one feature with a fully defined placement sketch. " +
        "Sizes: ISO hole '6' (any drill size, mm), clearance/counterbore/countersink/tapped 'M6'; ANSI Metric as ISO but tapped 'M6x1.0'; " +
        "ANSI Inch hole '1/4', clearance/counterbore/countersink '#10' or '1/4', tapped '1/4-20'. The feature can be patterned or mirrored " +
        "like any other. Verify with the reply's volume_change: a through hole of diameter d in a plate of thickness t removes pi*d^2/4*t each.")]
    public string HoleWizard(
        [Description("Hole positions as model-space points 'x,y,z' on one planar face, e.g. [\"10,5,20\", \"-10,5,20\"] (1-200)")] List<string> positions,
        [Description("hole, clearance, counterbore, countersink or tapped")] string type,
        [Description("Size from the standard's table, e.g. 'M6' (see the tool description)")] string size,
        [Description("Hole depth for a blind hole (the drill depth for a tapped hole). Leave out with through_all.")] double? depth = null,
        [Description("Go through the whole part (default false)")] bool through_all = false,
        [Description("ISO (default), ANSI Metric or ANSI Inch")] string standard = "ISO",
        [Description("Clearance, counterbore and countersink only: close, normal (default) or loose")] string? fit = null,
        [Description("Tapped, blind only: thread depth, less than depth. Default: the standard's (twice the diameter), or 80% of depth if that is not less")] double? thread_depth = null,
        [Description("Counterbore only: override the counterbore diameter")] double? counterbore_diameter = null,
        [Description("Counterbore only: override the counterbore depth")] double? counterbore_depth = null,
        [Description("Countersink only: override the countersink diameter")] double? countersink_diameter = null,
        [Description("Countersink only: override the countersink angle in degrees (e.g. 82 or 90)")] double? countersink_angle = null,
        [Description("Length unit (mm, cm, m, inch, ft) for positions and depths. Defaults to the current default unit. Angles are degrees.")] string? unit = null,
        [Description("Optional name for the hole feature as it shows in the feature tree, e.g. 'Mounting Holes'; its placement sketch is then named after it. Default: SolidWorks' name, such as 'M6 Tapped Hole1'")] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = Part(sw, app);
        if (doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        string? wanted = FeatureNames.Check((object)doc, name);
        Kind kind = ParseKind(type);
        Standard std = ParseStandard(standard);
        if (string.IsNullOrWhiteSpace(size)) throw new SwException($"size is required, e.g. {std.Examples[kind]}.");
        string sizeName = SizeName(size, kind, std);

        // Depth and options.
        if (through_all && depth is not null) throw new SwException("Give depth or through_all, not both.");
        if (!through_all && depth is null) throw new SwException("Give depth for a blind hole, or through_all=true.");
        bool blind = !through_all;
        double depthM = blind ? Units.Meters(depth!.Value, unit) : 0;
        if (blind && !(depthM > 0 && double.IsFinite(depthM))) throw new SwException("depth must be more than 0.");

        int fitCode = 1;
        if (fit is not null)
        {
            if (kind is not (Kind.Clearance or Kind.Counterbore or Kind.Countersink)) throw new SwException("fit applies to clearance, counterbore and countersink holes only.");
            fitCode = Array.IndexOf(Fits, fit.Trim().ToLowerInvariant());
            if (fitCode < 0) throw new SwException($"Unknown fit '{fit}'. Use close, normal or loose.");
        }
        double? Len(double? v, string param, bool allowed, string forWhat)
        {
            if (v is null) return null;
            if (!allowed) throw new SwException($"{param} applies to {forWhat} only.");
            double m = Units.Meters(v.Value, unit);
            if (!(m > 0 && double.IsFinite(m))) throw new SwException($"{param} must be more than 0.");
            return m;
        }
        double? threadM = Len(thread_depth, "thread_depth", kind == Kind.Tapped && blind, "blind tapped holes");
        if (threadM >= depthM - 1e-9) throw new SwException("thread_depth must be less than depth (the tap drill depth): a thread as deep as the drill puts the hole in error.");
        double? cbDia = Len(counterbore_diameter, "counterbore_diameter", kind == Kind.Counterbore, "counterbore holes");
        double? cbDepth = Len(counterbore_depth, "counterbore_depth", kind == Kind.Counterbore, "counterbore holes");
        double? csDia = Len(countersink_diameter, "countersink_diameter", kind == Kind.Countersink, "countersink holes");
        double? csAngle = null;
        if (countersink_angle is not null)
        {
            if (kind != Kind.Countersink) throw new SwException("countersink_angle applies to countersink holes only.");
            if (!(countersink_angle > 0 && countersink_angle < 180)) throw new SwException("countersink_angle must be between 0 and 180 degrees.");
            csAngle = countersink_angle.Value * Math.PI / 180;
        }

        // Positions: all on one planar face.
        if (positions is null || positions.Count == 0) throw new SwException("positions is empty. Give at least one 'x,y,z' point on the face.");
        if (positions.Count > MaxPositions) throw new SwException($"At most {MaxPositions} positions per call.");
        var pts = positions.Select(p => ParsePoint(p, unit)).ToList();
        for (int i = 0; i < pts.Count; i++)
            for (int j = 0; j < i; j++)
                if (Distance(pts[i], pts[j]) < 1e-6) throw new SwException($"Positions {j + 1} and {i + 1} are the same point.");
        dynamic? face = SketchTools.Nearest(doc, false, pts[0][0], pts[0][1], pts[0][2]);
        if (face is null) throw new SwException($"No face within 0.5 mm of {positions[0].Trim()}. Use get_geometry for points on the part.");
        if (!(bool)face.GetSurface().IsPlane()) throw new SwException($"The face at {positions[0].Trim()} is not planar; the Hole Wizard needs a planar face.");
        for (int i = 0; i < pts.Count; i++)
            if (Distance(ClosestOn(face, pts[i]), pts[i]) > OnFace)
                throw new SwException(i == 0
                    ? $"{positions[0].Trim()} is near a planar face but not on it. Use a point on the face, from get_geometry."
                    : $"Position {i + 1} ({positions[i].Trim()}) is not on the face through position 1. All holes of one call go into the same planar face; use a separate call for another face.");

        var errorsBefore = ModelState.Errors((object)doc);
        double v0 = ModelState.Volume((object)doc);
        string note = "";

        object? featObj = Create(doc, face, kind, std, sizeName, blind, depthM, Values(kind, blind, fitCode, threadM, cbDia, cbDepth, csDia, csAngle));
        if (featObj is null)
            throw new SwException($"The Hole Wizard refused a {kind.ToString().ToLowerInvariant()} hole of size '{sizeName}' in {std.Name}" +
                $"{(blind ? "" : " through all")}. Check the size name against the standard, e.g. {std.Examples[kind]}; sizes are case-sensitive.");
        dynamic feat = featObj;

        // A tapped hole's default thread (twice the diameter) can be as deep as a blind drill or deeper, which puts the hole in
        // error or cuts a wrong shape: the thread must stay shallower than the drill, so it is cut to 80% of the depth.
        if (kind == Kind.Tapped && blind && threadM is null && (double)feat.GetDefinition().ThreadDepth >= depthM - 1e-9)
        {
            double was = feat.GetDefinition().ThreadDepth;
            if (!Delete(doc, feat)) throw new SwException($"The standard thread depth is not less than depth and the hole {(string)feat.Name} could not be replaced; delete it, or pass thread_depth.");
            // The face object does not survive the hole and its deletion (RPC_E_DISCONNECTED): find it again.
            face = SketchTools.Nearest(doc, false, pts[0][0], pts[0][1], pts[0][2]) ?? throw new SwException("Could not find the face again to recreate the tapped hole. Pass thread_depth.");
            featObj = Create(doc, face, kind, std, sizeName, blind, depthM, Values(kind, blind, fitCode, ThreadShare * depthM, cbDia, cbDepth, csDia, csAngle));
            if (featObj is null) throw new SwException("Could not create the tapped hole with the thread cut to 80% of depth. Pass thread_depth.");
            feat = featObj;
            double k0 = Units.Meters(1, unit);
            note = $" The standard thread depth ({Math.Round(was / k0, 4)} {Units.Label(unit)}) is not less than depth, so the thread was cut to {Math.Round(ThreadShare * depthM / k0, 4)} {Units.Label(unit)} (80% of depth); pass thread_depth to choose it.";
        }

        string hole = feat.Name;
        string placement;
        try { placement = Place(app, doc, feat, pts); }
        catch (Exception e)
        {
            bool removed = Delete(doc, feat);
            throw new SwException($"The hole {hole} was created but could not be moved to the positions ({(e is SwException ? e.Message : e.GetType().Name + ": " + e.Message)}){(removed ? "; it was removed" : "; it could not be removed: delete it, or use rollback_to_checkpoint")}.");
        }

        int code = 0;
        try { code = (int)feat.GetErrorCode(); } catch { /* not reported */ }
        dynamic def = feat.GetDefinition();
        int count = 0;
        try { count = (int)def.GetSketchPointCount(); } catch { /* not reported */ }
        if (code != 0 || count != pts.Count)
        {
            bool removed = Delete(doc, feat);
            string why = code != 0 ? $"came out in error ({ModelState.ErrorText(code)})" : $"has {count} positions instead of {pts.Count}";
            throw new SwException($"The hole {hole} {why}{(removed ? ", so it was removed" : "; it could not be removed: delete it, or use rollback_to_checkpoint")}. Check that every position is inside the face.");
        }

        var notes = new List<string>();
        hole = FeatureNames.Apply(doc, feat, wanted, null, notes);
        FeatureNames.NameSketch(doc, (object?)PlacementSketch(feat), wanted, "Placement", notes);
        var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors((object)doc));
        double v1 = ModelState.Volume((object)doc);
        double k = Units.Meters(1, unit), k3 = k * k * k;
        var dims = new Dictionary<string, double>();
        foreach (var (prop, key) in new[]
        {
            ("HoleDiameter", "hole_diameter"), ("ThruHoleDiameter", "thru_hole_diameter"), ("HoleDepth", "hole_depth"),
            ("CounterBoreDiameter", "counterbore_diameter"), ("CounterBoreDepth", "counterbore_depth"),
            ("CounterSinkDiameter", "countersink_diameter"), ("CounterSinkAngle", "countersink_angle"),
            ("TapDrillDiameter", "tap_drill_diameter"), ("TapDrillDepth", "tap_drill_depth"),
            ("ThreadDiameter", "thread_diameter"), ("ThreadDepth", "thread_depth"),
        })
        {
            try
            {
                double val = Convert.ToDouble(def.Com(prop));
                if (val > 0) dims[key] = Math.Round(prop.EndsWith("Angle") ? val * 180 / Math.PI : val / k, 4);
            }
            catch { /* not on this hole type */ }
        }
        bool unchanged = Math.Abs(v1 - v0) < 1e-12;
        string msg = $"Hole Wizard: {hole}, {pts.Count} hole(s).{note}{FeatureNames.Text(notes)}";
        if (unchanged) msg += " Note: the part's volume did not change; check with get_view.";
        if (placement != "fully_defined") msg += $" The placement sketch is {placement.Replace('_', ' ')}.";
        if (errors.Count > 0) msg += $" Features in error: {ModelState.Describe(errors)}.";
        string fastener = "";
        try { fastener = (string)def.FastenerType; } catch { /* not reported */ }
        return (msg, (object?)new
        {
            feature = hole, holes = pts.Count, type = kind.ToString().ToLowerInvariant(), standard = std.Name, size = sizeName,
            fastener_type = fastener, end_condition = blind ? "blind" : "through_all",
            fit = kind is Kind.Clearance or Kind.Counterbore or Kind.Countersink ? Fits[fitCode] : null,
            dimensions = dims, dimension_unit = Units.Label(unit), angle_unit = "deg",
            placement_sketch = (string?)PlacementSketch(feat)?.Name, placement_definition = placement,
            volume_before = Math.Round(v0 / k3, 3), volume_after = Math.Round(v1 / k3, 3), volume_change = Math.Round((v1 - v0) / k3, 3),
            volume_unit = $"{Units.Label(unit)}^3",
            features_in_error = errors.Count > 0 ? errors : null,
        });
    }));
}
