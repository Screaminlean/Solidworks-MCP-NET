using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Sheet metal parts: a base flange from a sketch, edge flanges on its edges, the flat pattern and its DXF/DWG export.
/// Found by probing on SolidWorks 2026:
/// - InsertSheetMetalBaseFlange2 (19 arguments) returns null with Merge = true when there is no body to merge into.
/// - The bend allowance must be a CustomBendAllowance of type K-factor (2). One made with CreateCustomBendAllowance starts as
///   type 3 (a direct bend allowance of 0): the part then builds but its flat pattern fails with error 1.
/// - An edge flange needs a profile sketch: InsertSketchForEdgeFlange makes it (empty). Edge and sketch must both be passed
///   as DispatchWrapper[]; anything else reads as "edge not specified". Only one edge works per feature: with two or more
///   (one sketch each, one shared, or the same twice) the call returns null. A sketch drawn into the profile made the call fail. The length argument is ignored at creation (the flange comes out 3 mm, R + T), so the length is
///   set afterwards through the definition (OffsetDistance) and ModifyDefinition.
/// - Unsuppressing the Flat-Pattern feature flattens the part, suppressing it folds it again (SetBendState does neither).
///   ExportToDWG2 with action 1 writes the flat pattern even while the part is folded; option 1 is the outline, 4 adds bend lines.
/// </summary>
[McpServerToolType]
public sealed partial class SheetMetalTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft). Defaults to the current default unit.";
    private const string KDoc = "K-factor of the bends, 0-1: where the neutral axis lies in the thickness. Ask the user (it depends on the material, thickness, " +
                                "radius and the fabricator's tooling). If omitted, 0.5 (the SolidWorks default) is used and the reply says it was assumed.";
    private const double DefaultK = 0.5;
    private const int KFactorAllowance = 2;           // swBendAllowanceTypes_e.swBendAllowanceKFactor
    private const int ThisConfiguration = 1;

    private static readonly Dictionary<string, int> Positions = new(StringComparer.OrdinalIgnoreCase)
    { ["material_inside"] = 1, ["material_outside"] = 2, ["bend_outside"] = 3 };     // swFlangePositionTypes_e

    private static readonly Dictionary<string, int> Measured = new(StringComparer.OrdinalIgnoreCase)
    { ["outer_virtual_sharp"] = 1, ["inner_virtual_sharp"] = 2, ["tangent"] = 3 };     // swFlangeDimTypes_e

    private static double[] D(object a) => ((Array)a).Cast<object>().Select(Convert.ToDouble).ToArray();

    private static dynamic Part(SolidWorksSession sw, dynamic app)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("The active document is not a part.");
        return doc;
    }

    private static dynamic? FirstOfType(object docObj, string type)
    {
        dynamic doc = docObj;
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
            if ((string)f.GetTypeName2() == type) return f;
        return null;
    }

    private static bool Suppressed(dynamic feature) { try { return (bool)feature.IsSuppressed(); } catch { return false; } }

    private static bool HasBody(object docObj) => ((dynamic)docObj).GetBodies2(0, true) is object[] { Length: > 0 };

    private static double[] Box(object docObj)
    {
        dynamic doc = docObj;
        if (doc.GetBodies2(0, true) is not object[] bodies || bodies.Length == 0) return [];
        double[] box = [double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue];
        foreach (dynamic b in bodies)
        {
            double[] bb = D((object)b.GetBodyBox());
            for (int i = 0; i < 3; i++) { box[i] = Math.Min(box[i], bb[i]); box[i + 3] = Math.Max(box[i + 3], bb[i + 3]); }
        }
        return box;
    }

    /// <summary>The flat size of a sheet metal part [length, width] (metres, largest first): the part is flattened, measured and folded back.</summary>
    private static double[]? FlatSize(object docObj, dynamic flat)
    {
        bool wasSuppressed = Suppressed(flat);
        try
        {
            if (wasSuppressed && !(bool)flat.SetSuppression2(1, ThisConfiguration, null)) return null;   // swUnSuppressFeature
            if (Suppressed(flat) || (int)flat.GetErrorCode() != 0) return null;
            double[] b = Box(docObj);
            if (b.Length == 0) return null;
            return new[] { b[3] - b[0], b[4] - b[1], b[5] - b[2] }.OrderByDescending(v => v).Take(2).ToArray();
        }
        catch { return null; }
        finally { if (wasSuppressed && !Suppressed(flat)) flat.SetSuppression2(0, ThisConfiguration, null); }
    }

    /// <summary>The sheet metal settings of the part (from its Sheet-Metal feature), or null when it is not sheet metal.</summary>
    private static (double Thickness, double Radius, double K, int AllowanceType)? Settings(object docObj)
    {
        dynamic? smf = FirstOfType(docObj, "SheetMetal");
        if (smf is null) return null;
        dynamic d = smf.GetDefinition();
        return ((double)d.Thickness, (double)d.BendRadius, (double)d.KFactor, Convert.ToInt32(d.BendAllowanceType));
    }

    private static double L(double v, string? unit) => Math.Round(v / Units.Meters(1, unit), 4) + 0.0;

    /// <summary>The sheet metal summary for replies.</summary>
    private static object Info(object docObj, string? unit, bool kAssumed)
    {
        var s = Settings(docObj);
        dynamic? flat = FirstOfType(docObj, "FlatPattern");
        double[]? size = flat is null ? null : FlatSize(docObj, flat);
        int bends = 0;
        dynamic doc = docObj;
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
            for (dynamic? sf = f.GetFirstSubFeature(); sf is not null; sf = sf.GetNextSubFeature())
                if ((string)sf.GetTypeName2() is "OneBend" or "SketchBend" or "SM3dBend") bends++;
        return new
        {
            thickness = s is { } a ? L(a.Thickness, unit) : (double?)null,
            bend_radius = s is { } b ? L(b.Radius, unit) : (double?)null,
            k_factor = s is { } c && c.AllowanceType == KFactorAllowance ? Math.Round(c.K, 4) : (double?)null,
            bend_allowance = s is { } e && e.AllowanceType != KFactorAllowance ? $"type {e.AllowanceType} (not a K-factor)" : null,
            k_factor_assumed = kAssumed ? true : (bool?)null,
            bends,
            flat_size = size?.Select(v => L(v, unit)).ToArray(),
            flattened = flat is not null && !Suppressed(flat),
            unit = Units.Label(unit),
        };
    }

    private static string KNote(bool assumed) => assumed
        ? " K-factor 0.5 (the SolidWorks default) was assumed: confirm it with the fabricator before cutting, as the flat pattern depends on it."
        : "";

    private static object BendAllowance(dynamic fm, double k)
    {
        dynamic cba = fm.CreateCustomBendAllowance() ?? throw new SwException("SolidWorks would not create a bend allowance.");
        cba.Type = KFactorAllowance;
        cba.KFactor = k;
        return ComDispatch.Unwrap((object)cba)!;
    }

    /// <summary>True when the sketch's segments do not form closed loops (an end point used by only one segment).</summary>
    private static bool IsOpen(dynamic sketch, out int segments)
    {
        var ends = new Dictionary<(long, long), int>();
        segments = 0;
        if (sketch.GetSketchSegments() is not object[] segs) return false;
        foreach (dynamic s in segs)
        {
            if ((bool)s.ConstructionGeometry) continue;
            segments++;
            dynamic? a = s.GetStartPoint2(), b = s.GetEndPoint2();
            if (a is null || b is null) continue;    // a full circle or ellipse
            foreach (dynamic p in new[] { a, b })
            {
                var key = ((long)Math.Round((double)p.X * 1e7), (long)Math.Round((double)p.Y * 1e7));
                ends[key] = ends.GetValueOrDefault(key) + 1;
            }
        }
        return ends.Values.Any(n => n == 1);
    }

    private static void Delete(object docObj, dynamic? feature)
    {
        if (feature is null) return;
        dynamic doc = docObj;
        try
        {
            doc.ClearSelection2(true);
            if ((bool)feature.Select2(false, 0)) doc.Extension.DeleteSelection2(1);   // swDelete_Absorbed: with its sketches
        }
        catch { /* reported by the caller's verification */ }
        finally { doc.ClearSelection2(true); }
    }

    private static double[] ParsePoint(string text, string? unit)
    {
        var parts = (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            throw new SwException($"Edge point '{text}' must be three numbers 'x,y,z' (model space), e.g. '10,5,20'.");
        return parts.Select(p => Units.Meters(double.Parse(p, CultureInfo.InvariantCulture), unit)).ToArray();
    }

    private static void CheckUnit(string? unit)
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
    }

    private static void Positive(double v, string name)
    {
        if (!double.IsFinite(v) || v <= 0) throw new SwException($"{name} must be a positive number.");
    }

    [McpServerTool(Name = "sheet_metal_base_flange"), Description(
        "Start a sheet metal part from the most recent sketch: a closed profile makes a flat plate (a tab), an open profile of lines and " +
        "arcs makes a bent flange extruded by depth, with a bend of bend_radius at every corner. thickness and bend_radius are required: " +
        "ask the user for them, and for the material and K-factor, if they were not given. The sketch lines are one face of the sheet; " +
        "reverse_thickness puts the material on the other side. The part must not have a body yet. The reply has the thickness, radius, " +
        "K-factor, the number of bends and the flat size, and the features made (Sheet-Metal, Base-Flange, Flat-Pattern).")]
    public string BaseFlange(
        [Description("Sheet thickness")] double thickness,
        [Description("Inside bend radius")] double bend_radius,
        [Description("For an open profile: how far to extrude it. Not used for a closed profile.")] double? depth = null,
        [Description(KDoc)] double? k_factor = null,
        [Description("Put the thickness on the other side of the sketch (default false)")] bool reverse_thickness = false,
        [Description("Extrude an open profile the other way (default false)")] bool reverse_direction = false,
        [Description(UnitDoc)] string? unit = null,
        [Description("Optional name for the base flange as it shows in the feature tree, e.g. 'Bracket Body'; its sketch is then named after it. Default: SolidWorks' name (Base-Flange1)")] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        CheckUnit(unit);
        Positive(thickness, "thickness");
        Positive(bend_radius, "bend_radius");
        if (depth is double dp) Positive(dp, "depth");
        if (k_factor is double kv && (!double.IsFinite(kv) || kv <= 0 || kv > 1)) throw new SwException("k_factor must be between 0 and 1 (typically 0.3-0.5).");
        dynamic doc = Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (HasBody((object)doc)) throw new SwException("The part already has a body. sheet_metal_base_flange starts a sheet metal part: use a new part (create_new_part), or sheet_metal_edge_flange to add to this one.");

        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        var sketches = ModelState.Features((object)doc).Where(f => f.Type == "ProfileFeature").ToList();
        if (sketches.Count == 0) throw new SwException("No sketch found. Draw the profile first (create_sketch, draw_shapes).");
        var sk = sketches[^1];
        bool open = IsOpen(sk.Feature.GetSpecificFeature2(), out int segs);
        if (segs == 0) throw new SwException($"{sk.Name} is empty.");
        if (open && depth is null) throw new SwException($"{sk.Name} is an open profile, which is extruded into a bent flange: give depth.");
        if (!open && depth is not null) throw new SwException($"{sk.Name} is a closed profile, which makes a flat plate of the profile's shape: depth does not apply.");

        double t = Units.Meters(thickness, unit), r = Units.Meters(bend_radius, unit), dist = depth is double dd ? Units.Meters(dd, unit) : 0.01;
        double k = k_factor ?? DefaultK;
        dynamic fm = doc.FeatureManager;
        object cba = BendAllowance(fm, k);
        doc.ClearSelection2(true);
        if (!SketchTools.Select(doc, sk.Name, "SKETCH")) throw new SwException($"Could not select {sk.Name}.");
        // (Thickness, ThickenDir, Radius, Dist1, Dist2, FlipExtrude, End1, End2, DirToUse, BendAllowance, UseDefaultRelief,
        //  ReliefType, ReliefWidth, ReliefDepth, ReliefRatio, UseReliefRatio, Merge, UseFeatScope, UseAutoSelect)
        dynamic? feat = fm.InsertSheetMetalBaseFlange2(t, reverse_thickness, r, dist, 0.0, reverse_direction, 0, 0, 0, cba,
            true, 1, 0.0005, 0.0005, 0.5, true, false, true, true);
        doc.ClearSelection2(true);
        if (feat is null) throw new SwException($"SolidWorks could not make a base flange from {sk.Name}. An open profile must be one chain of lines and arcs; a closed profile must not cross itself.");

        var errors = ModelState.Errors((object)doc).Values.ToList();
        if (errors.Count > 0)
        {
            string what = string.Join("; ", errors.Select(e => $"{e.Name}: {ModelState.ErrorText(e.Code)}"));
            Delete((object)doc, FirstOfType((object)doc, "FlatPattern"));
            Delete((object)doc, feat);
            Delete((object)doc, FirstOfType((object)doc, "SheetMetal"));
            throw new SwException($"The base flange went into error ({what}), so it was removed. Check the bend radius against the profile's shortest segment.");
        }
        double k3 = Math.Pow(Units.Meters(1, unit), 3);
        bool assumed = k_factor is null;
        var notes = new List<string>();
        string sketchWas = sk.Name;
        string named = FeatureNames.Apply(doc, feat, wanted, null, notes);
        FeatureNames.NameSketch(doc, (object)sk.Feature, wanted, "Sketch", notes);
        return ($"{named} made from {sketchWas} ({(open ? "open profile, bent flange" : "closed profile, flat plate")}).{KNote(assumed)}{FeatureNames.Text(notes)}", (object?)new
        {
            feature = named, sketch = (string)((dynamic)sk.Feature).Name, profile = open ? "open" : "closed",
            features = ModelState.Features((object)doc).Where(f => f.Type is "SheetMetal" or "SMBaseFlange" or "FlatPattern").Select(f => f.Name).ToList(),
            sheet_metal = Info((object)doc, unit, assumed),
            volume = Math.Round(ModelState.Volume((object)doc) / k3, 3), volume_unit = $"{Units.Label(unit)}^3",
        });
    }));

    [McpServerTool(Name = "sheet_metal_edge_flange"), Description(
        "Add an edge flange to a sheet metal part: a wall bent up from one or more straight edges of the sheet, each named by a point " +
        "'x,y,z' on it (take the points from get_geometry); each edge gets its own Edge-Flange feature with the same settings, and if " +
        "one fails they are all removed. length is measured as length_measured says (outer_virtual_sharp by default: " +
        "to where the outer faces would meet without the bend). position says where the flange sits against the edge: material_inside " +
        "(default: within the part's outline), material_outside or bend_outside. flip bends it to the other side of the sheet. The bend " +
        "radius is the part's unless bend_radius is given. A flange that comes out in error is removed again. The part must be folded " +
        "(see sheet_metal_flat_pattern). The reply has the volume change and the new flat size.")]
    public string EdgeFlange(
        [Description("Points 'x,y,z' on the straight edges to flange, 1-20")] List<string> edges,
        [Description("Flange length")] double length,
        [Description("Bend angle in degrees, 0-180 (default 90)")] double angle = 90,
        [Description("material_inside (default) | material_outside | bend_outside")] string position = "material_inside",
        [Description("outer_virtual_sharp (default) | inner_virtual_sharp | tangent")] string length_measured = "outer_virtual_sharp",
        [Description("Bend the flange to the other side of the sheet (default false)")] bool flip = false,
        [Description("Bend radius for this flange; omit to use the part's")] double? bend_radius = null,
        [Description(UnitDoc)] string? unit = null,
        [Description("Optional name for the flange as it shows in the feature tree, e.g. 'Side Wall'; with several edges the others get 'Side Wall (2)', 'Side Wall (3)'... Default: a name from the values, such as 'Edge Flange 25mm 90°'")] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        CheckUnit(unit);
        Positive(length, "length");
        if (!double.IsFinite(angle) || angle <= 0 || angle >= 180) throw new SwException("angle must be between 0 and 180 degrees.");
        if (bend_radius is double br) Positive(br, "bend_radius");
        if (edges is null || edges.Count is < 1 or > 20) throw new SwException("Give 1-20 edge points.");
        int pos = Positions.TryGetValue(position?.Trim() ?? "", out int pv) ? pv : throw new SwException($"Unknown position '{position}'. Use material_inside, material_outside or bend_outside.");
        int dim = Measured.TryGetValue(length_measured?.Trim() ?? "", out int mv) ? mv : throw new SwException($"Unknown length_measured '{length_measured}'. Use outer_virtual_sharp, inner_virtual_sharp or tangent.");
        var points = edges.Select(p => ParsePoint(p, unit)).ToList();

        dynamic doc = Part(sw, app);
        if (doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        string? wanted = FeatureNames.Check((object)doc, name);
        dynamic smf = FirstOfType((object)doc, "SheetMetal") ?? throw new SwException("The part is not sheet metal. Start it with sheet_metal_base_flange.");
        dynamic? flat = FirstOfType((object)doc, "FlatPattern");
        if (flat is not null && !Suppressed(flat)) throw new SwException("The part is flattened. Fold it first with sheet_metal_flat_pattern flatten=false.");

        var found = new List<object>();
        foreach (var p in points)
        {
            dynamic e = SketchTools.Nearest(doc, true, p[0], p[1], p[2])
                ?? throw new SwException($"No edge at {string.Join(",", p.Select(v => L(v, unit)))}. Take edge points from get_geometry.");
            bool line = false;
            try { line = (bool)e.GetCurve().IsLine(); } catch { /* not a curve */ }
            if (!line) throw new SwException($"The edge at {string.Join(",", p.Select(v => L(v, unit)))} is not straight; edge flanges need straight edges.");
            object raw = ComDispatch.Unwrap((object)e)!;
            if (found.Any(x => ReferenceEquals(x, raw) || x.Equals(raw))) throw new SwException("The same edge is named twice.");
            found.Add(raw);
        }

        double rad = angle * Math.PI / 180;
        double r = bend_radius is double rv ? Units.Meters(rv, unit) : (double)smf.GetDefinition().BendRadius;
        double len = Units.Meters(length, unit);
        double v0 = ModelState.Volume((object)doc);
        var errorsBefore = ModelState.Errors((object)doc);
        object cba = ComDispatch.Unwrap((object)smf.GetDefinition().GetCustomBendAllowance()) ?? new DispatchWrapper(null);
        int options = (bend_radius is null ? 1 : 0) | 128;    // swInsertEdgeFlangeUseDefaultRadius | swInsertEdgeFlangeUseDefaultRelief

        // One Edge-Flange feature per edge: InsertSheetMetalEdgeFlange2 returns null for two or more edges, whatever the
        // sketches passed with them. Each edge is found again just before its flange, as an earlier flange rebuilds the body.
        var made = new List<object>();
        var profiles = new List<object>();
        try
        {
            for (int i = 0; i < points.Count; i++)
            {
                var p = points[i];
                string at = string.Join(",", p.Select(v => L(v, unit)));
                dynamic e = i == 0 ? found[0] : SketchTools.Nearest(doc, true, p[0], p[1], p[2])
                    ?? throw new SwException($"The edge at {at} is gone after the earlier flange(s): flange it in a separate call, with a point from get_geometry.");
                doc.ClearSelection2(true);
                dynamic? sk = doc.InsertSketchForEdgeFlange(e, rad, flip);
                if (sk is null) throw new SwException($"SolidWorks could not make the flange profile on the edge at {at}. Is it an outer edge of the sheet?");
                profiles.Add(ComDispatch.Unwrap((object)sk)!);
                if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
                doc.ClearSelection2(true);
                dynamic? feat = doc.FeatureManager.InsertSheetMetalEdgeFlange2(
                    new[] { new DispatchWrapper(ComDispatch.Unwrap((object)e)) }, new[] { new DispatchWrapper(profiles[^1]) },
                    options, rad, r, pos, len, 1, 0.5, 0.0005, 0.0005, dim, cba);
                if (feat is null) throw new SwException($"SolidWorks could not make the edge flange at {at}. The edge must be an outer edge of the sheet, on one of its faces (not across the thickness), and the flange must not run into other geometry.");
                made.Add(feat);

                // The length given at creation is not used: set length, angle, radius and position through the definition.
                dynamic def = feat.GetDefinition();
                if (!(bool)def.AccessSelections(doc, new DispatchWrapper(null))) throw new SwException("SolidWorks would not open the edge flange to set its length.");
                def.OffsetDistance = len;
                def.BendAngle = rad;
                def.PositionType = pos;
                def.OffsetDimType = dim;
                if (bend_radius is not null) { def.UseDefaultBendRadius = false; def.BendRadius = r; }
                if (!(bool)feat.ModifyDefinition(def, doc, new DispatchWrapper(null)))
                {
                    try { def.ReleaseSelectionAccess(); } catch { /* already released */ }
                    throw new SwException($"SolidWorks refused the length or angle of the flange at {at}. Try a shorter flange, or another position.");
                }
                var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors((object)doc));
                if (errors.Count > 0) throw new SwException($"The flange at {at} put features into error: {ModelState.Describe(errors)}.");
                double got = (double)feat.GetDefinition().OffsetDistance;
                if (Math.Abs(got - len) > 1e-9) throw new SwException($"The flange at {at} came out {L(got, unit)}{Units.Label(unit)} long instead of {length}.");
            }
        }
        catch
        {
            for (int i = made.Count - 1; i >= 0; i--) Delete((object)doc, made[i]);
            foreach (object s in profiles) { try { Delete((object)doc, s); } catch { /* deleted with its feature */ } }
            throw;
        }
        // The first flange takes the name as given; the rest, and every default name, are made unique.
        var notes = new List<string>();
        string fallback = $"Edge Flange {FeatureNames.Len(length, unit)} {FeatureNames.Deg(angle)}";
        var names = made.Select((f, i) => FeatureNames.Apply(doc, f, i == 0 ? wanted : null, wanted ?? fallback, notes)).ToList();
        double v1 = ModelState.Volume((object)doc);
        double k3 = Math.Pow(Units.Meters(1, unit), 3);
        string msg = $"{string.Join(", ", names)}: {found.Count} flange(s), {length}{Units.Label(unit)} at {angle}°.{FeatureNames.Text(notes)}";
        if (Math.Abs(v1 - v0) < 1e-12) msg += " Note: the volume did not change; check with get_view.";
        return (msg, (object?)new
        {
            features = names, edges = found.Count, length, angle, position = position!.Trim().ToLowerInvariant(),
            length_measured = length_measured!.Trim().ToLowerInvariant(), flip, bend_radius = L(r, unit),
            volume_before = Math.Round(v0 / k3, 3), volume_after = Math.Round(v1 / k3, 3), volume_change = Math.Round((v1 - v0) / k3, 3),
            volume_unit = $"{Units.Label(unit)}^3",
            sheet_metal = Info((object)doc, unit, false),
        });
    }));

    [McpServerTool(Name = "sheet_metal_flat_pattern"), Description(
        "Flatten a sheet metal part (flatten=true) or fold it back (false), and report its sheet metal settings: thickness, bend radius, " +
        "K-factor, number of bends and the flat size. Omit flatten to only read them. Fold the part again before adding features: " +
        "features added while it is flat go after the flat pattern.")]
    public string FlatPattern(
        [Description("true to flatten, false to fold; omit to only report")] bool? flatten = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        CheckUnit(unit);
        dynamic doc = Part(sw, app);
        dynamic flat = FirstOfType((object)doc, "FlatPattern") ?? throw new SwException("The part has no flat pattern: it is not sheet metal. Start it with sheet_metal_base_flange.");
        if (flatten is bool want && Suppressed((object)flat) == want)
        {
            if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
            doc.ClearSelection2(true);
            if (!(bool)flat.SetSuppression2(want ? 1 : 0, ThisConfiguration, null)) throw new SwException($"SolidWorks would not {(want ? "flatten" : "fold")} the part.");
            if (want && (int)flat.GetErrorCode() is int code && code != 0)
            {
                flat.SetSuppression2(0, ThisConfiguration, null);
                throw new SwException($"The part could not be flattened ({ModelState.ErrorText(code)}); it is folded again. Check the bend allowance (get its K-factor) and the bends.");
            }
        }
        bool isFlat = !Suppressed(flat);
        object info = Info((object)doc, unit, false);
        string state = isFlat ? "flattened" : "folded";
        return ($"The part is {state}.", (object?)new { state, sheet_metal = info });
    }));

    [McpServerTool(Name = "export_flat_pattern"), Description(
        "Export the flat pattern of the active sheet metal part to a .dxf or .dwg file for laser, punch or waterjet cutting: the outline " +
        "and holes, plus the bend lines unless bend_lines is false. Works whether the part is folded or flat. The DXF is read back and " +
        "its size reported, together with the thickness and K-factor it was unfolded with. Never overwrites a file unless overwrite=true.")]
    public string ExportFlat(
        [Description("Absolute output path ending in .dxf or .dwg")] string filepath,
        [Description("Include the bend lines (default true)")] bool bend_lines = true,
        [Description("Replace the file if it already exists (default false)")] bool overwrite = false) => Reply.Do(() => sw.Run(app =>
    {
        if (string.IsNullOrWhiteSpace(filepath) || !Path.IsPathRooted(filepath)) throw new SwException("Give an absolute output path ending in .dxf or .dwg.");
        string ext = Path.GetExtension(filepath).ToLowerInvariant();
        if (ext is not ".dxf" and not ".dwg") throw new SwException("The output file must end in .dxf or .dwg.");
        string dir = Path.GetDirectoryName(filepath)!;
        if (!Directory.Exists(dir)) throw new SwException($"Folder not found: {dir}");
        if (File.Exists(filepath) && !overwrite) throw new SwException($"{Path.GetFileName(filepath)} already exists. Choose another name or pass overwrite=true.");

        dynamic doc = Part(sw, app);
        if (FirstOfType((object)doc, "FlatPattern") is null) throw new SwException("The part is not sheet metal, so it has no flat pattern. For the outline of a face use export_dxf.");
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        if (File.Exists(filepath)) File.Delete(filepath);
        int options = 1 | (bend_lines ? 4 : 0);   // flat pattern geometry, bend lines
        bool ok = (bool)doc.ExportToDWG2(filepath, (string)doc.GetTitle(), 1 /* swExportToDWG_ExportSheetMetal */, true, null, false, false, options, null);
        if (!ok || !File.Exists(filepath)) throw new SwException("SolidWorks did not write the flat pattern. Check that the part flattens (sheet_metal_flat_pattern flatten=true).");

        object? check = null;
        if (ext == ".dxf")
        {
            try
            {
                DxfModel m = DxfParser.Parse(filepath);
                var counts = m.Entities.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count());
                check = new
                {
                    dxf_units = m.UnitsName, entity_counts = counts, contours = DxfParser.Loops(m.Segments).Count,
                    size_mm = m.HasBox ? new[] { Math.Round((m.MaxX - m.MinX) * (m.UnitsToMm ?? 1), 3), Math.Round((m.MaxY - m.MinY) * (m.UnitsToMm ?? 1), 3) } : null,
                };
            }
            catch { /* the file was written; the read-back is a bonus */ }
        }
        var s = Settings((object)doc);
        string kText = s is { AllowanceType: KFactorAllowance } a ? $"K-factor {Math.Round(a.K, 4)}" : "a bend allowance that is not a K-factor";
        return ($"Exported the flat pattern to {filepath} (unfolded with {kText}).", (object?)new
        {
            file = filepath, bytes = new FileInfo(filepath).Length, bend_lines,
            thickness_mm = s is { } t ? Math.Round(t.Thickness * 1000, 4) : (double?)null,
            k_factor = s is { AllowanceType: KFactorAllowance } b ? Math.Round(b.K, 4) : (double?)null,
            readback = check,
        });
    }));
}
