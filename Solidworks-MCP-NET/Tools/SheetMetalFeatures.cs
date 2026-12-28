using System.ComponentModel;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// More sheet metal: the part's settings (thickness, bend radius, K-factor), hems, tabs and sketched bends. Each feature tool
/// checks that the part is sheet metal and folded, builds the feature, removes it again if it is null or puts anything into
/// error, and reports the change in volume and the new flat size.
/// </summary>
public sealed partial class SheetMetalTools
{
    private static readonly Dictionary<string, int> HemTypes = new(StringComparer.OrdinalIgnoreCase)
    { ["open"] = 0, ["closed"] = 1, ["teardrop"] = 2, ["rolled"] = 3 };                 // swHemTypes_e

    private static readonly Dictionary<string, int> BendPositions = new(StringComparer.OrdinalIgnoreCase)
    { ["bend_centerline"] = 4, ["material_inside"] = 1, ["material_outside"] = 2, ["bend_outside"] = 3 };  // swFlangePositionTypes_e

    /// <summary>The active part, checked to be sheet metal, folded and with no sketch open (unless <paramref name="sketchOk"/>).</summary>
    private static (dynamic Doc, dynamic Smf) FoldedSheet(SolidWorksSession sw, object app, bool sketchOk = false)
    {
        dynamic doc = Part(sw, app);
        if (!sketchOk && doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        dynamic smf = FirstOfType((object)doc, "SheetMetal") ?? throw new SwException("The part is not sheet metal. Start it with sheet_metal_base_flange, or convert a solid with sheet_metal_convert.");
        dynamic? flat = FirstOfType((object)doc, "FlatPattern");
        if (flat is not null && !Suppressed(flat)) throw new SwException("The part is flattened. Fold it first with sheet_metal_flat_pattern flatten=false.");
        return (doc, smf);
    }

    /// <summary>
    /// Builds a sheet metal feature (selection already made) and checks it: null, or any new feature in error, deletes it and
    /// throws. Returns the reply with the volume change and the sheet metal summary.
    /// </summary>
    private static (string, object?) BuildSheet(object docObj, string what, string hint, string? unit, Func<object?> create, object details,
        string? wanted = null, string? fallback = null, object? sketch = null)
    {
        dynamic doc = docObj;
        var errorsBefore = ModelState.Errors(docObj);
        double v0 = ModelState.Volume(docObj);
        object? featObj;
        try { featObj = create(); }
        finally { doc.ClearSelection2(true); }
        if (featObj is null) throw new SwException($"SolidWorks could not make the {what}. {hint}");
        dynamic feat = featObj;
        string name = feat.Name;
        var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors(docObj));
        if (errors.Count > 0)
        {
            Delete(docObj, feat);
            throw new SwException($"The {what} {name} put features into error ({ModelState.Describe(errors)}), so it was removed. {hint}");
        }
        var notes = new List<string>();
        name = FeatureNames.Apply(doc, feat, wanted, fallback, notes);
        FeatureNames.NameSketch(doc, sketch, wanted, "Sketch", notes);
        double v1 = ModelState.Volume(docObj);
        double k3 = Math.Pow(Units.Meters(1, unit), 3);
        string msg = $"{name} made.{FeatureNames.Text(notes)}";
        if (Math.Abs(v1 - v0) < 1e-12) msg += " Note: the volume did not change; check with get_view.";
        return (msg, (object?)new
        {
            feature = name, feature_type = (string)feat.GetTypeName2(), details,
            volume_before = Math.Round(v0 / k3, 3), volume_after = Math.Round(v1 / k3, 3), volume_change = Math.Round((v1 - v0) / k3, 3),
            volume_unit = $"{Units.Label(unit)}^3",
            sheet_metal = Info(docObj, unit, false),
        });
    }

    /// <summary>"closed" as "Closed", for a feature name.</summary>
    private static string Title(string word) { string w = word.Trim().ToLowerInvariant(); return w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]; }

    /// <summary>The part's bend allowance, for a new feature to use the same K-factor.</summary>
    private static object PartAllowance(dynamic smf) => ComDispatch.Unwrap((object)smf.GetDefinition().GetCustomBendAllowance()) ?? new DispatchWrapper(null);

    private static dynamic EdgeAt(dynamic doc, string point, string? unit, out string at)
    {
        double[] p = ParsePoint(point, unit);
        at = string.Join(",", p.Select(v => L(v, unit)));
        dynamic e = SketchTools.Nearest(doc, true, p[0], p[1], p[2]) ?? throw new SwException($"No edge at {at}. Take edge points from get_geometry.");
        bool line = false;
        try { line = (bool)e.GetCurve().IsLine(); } catch { /* not a curve */ }
        if (!line) throw new SwException($"The edge at {at} is not straight.");
        return e;
    }

    [McpServerTool(Name = "sheet_metal_settings"), Description(
        "Change the thickness, bend radius or K-factor of an existing sheet metal part, for example when the fabricator gives a " +
        "different K-factor or the gauge changes. Every bend that uses the part's settings follows; a flange given its own " +
        "bend_radius keeps it. Give at least one value. A change that puts a feature into error is undone. The reply has the settings " +
        "and the flat size before and after.")]
    public string ChangeSettings(
        [Description("New sheet thickness")] double? thickness = null,
        [Description("New inside bend radius")] double? bend_radius = null,
        [Description("New K-factor, 0-1")] double? k_factor = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        CheckUnit(unit);
        if (thickness is null && bend_radius is null && k_factor is null) throw new SwException("Give thickness, bend_radius or k_factor.");
        if (thickness is double tv) Positive(tv, "thickness");
        if (bend_radius is double rv) Positive(rv, "bend_radius");
        if (k_factor is double kv && (!double.IsFinite(kv) || kv <= 0 || kv > 1)) throw new SwException("k_factor must be between 0 and 1 (typically 0.3-0.5).");
        var (doc, smf) = FoldedSheet(sw, (object)app);

        object before = Info((object)doc, unit, false);
        var old = Settings((object)doc)!.Value;
        var errorsBefore = ModelState.Errors((object)doc);

        // Found by probing on 2026: ModifyDefinition on the Sheet-Metal feature returns true and changes nothing, unless
        // its bend allowance is overridden first (SetOverrideDefaultParameter2(BendAllowance)); thickness and radius only
        // change through the Base-Flange feature, and the Sheet-Metal feature follows.
        dynamic? baseFlange = FirstOfType((object)doc, "SMBaseFlange");
        if ((thickness is not null || bend_radius is not null) && baseFlange is null)
            throw new SwException("This part has no Base-Flange feature, so its thickness and radius cannot be changed here; k_factor can.");

        var followed = new List<string>();

        bool Modify(dynamic feature, Action<dynamic> change)
        {
            dynamic def = feature.GetDefinition();
            if (!(bool)def.AccessSelections(doc, new DispatchWrapper(null))) throw new SwException($"SolidWorks would not open {(string)feature.Name}.");
            change(def);
            bool ok = (bool)feature.ModifyDefinition(def, doc, new DispatchWrapper(null));
            if (!ok) { try { def.ReleaseSelectionAccess(); } catch { /* released */ } }
            return ok;
        }

        bool Apply(double t, double r, double? k)
        {
            bool ok = true;
            var cur = Settings((object)doc)!.Value;
            if (baseFlange is not null && (Math.Abs(t - cur.Thickness) > 1e-12 || Math.Abs(r - cur.Radius) > 1e-12))
                ok = Modify(baseFlange, d => { d.Thickness = t; d.BendRadius = r; });
            if (ok && k is double kk)
            {
                double was = Settings((object)doc)!.Value.K;
                ok = Modify(smf, d => { d.SetOverrideDefaultParameter2(1, true); d.BendAllowanceType = KFactorAllowance; d.KFactor = kk; });   // swSheetMetalOverrideDefaultParameters_BendAllowance
                if (ok) FollowK(was, kk);
            }
            return ok;
        }

        // Flanges, hems and bends made with the part's K-factor as their own bend allowance (as the tools pass it) keep a copy
        // of it and do not follow the part. Those whose copy equals the old K-factor are moved along with it; a bend given a
        // different K-factor on purpose keeps it.
        void FollowK(double was, double now)
        {
            foreach (var f in ModelState.Features((object)doc))
            {
                var items = new List<dynamic> { f.Feature };
                for (dynamic? s = f.Feature.GetFirstSubFeature(); s is not null; s = s.GetNextSubFeature()) items.Add(s);
                foreach (dynamic item in items)
                {
                    if ((string)item.GetTypeName2() is "SheetMetal" or "ProfileFeature" or "FlatPattern") continue;
                    try
                    {
                        dynamic? d = item.GetDefinition();
                        if (d is null || (bool)d.UseDefaultBendAllowance) continue;
                        dynamic a = d.GetCustomBendAllowance();
                        if (Convert.ToInt32(a.Type) != KFactorAllowance || Math.Abs((double)a.KFactor - was) > 1e-9) continue;
                        if (Modify(item, x => { dynamic c = x.GetCustomBendAllowance(); c.KFactor = now; x.SetCustomBendAllowance(c); })) followed.Add((string)item.Name);
                    }
                    catch { /* not a bend feature */ }
                }
            }
        }

        double t = thickness is double a ? Units.Meters(a, unit) : old.Thickness;
        double r = bend_radius is double b ? Units.Meters(b, unit) : old.Radius;
        if (!Apply(t, r, k_factor)) throw new SwException("SolidWorks refused the new settings.");
        var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors((object)doc));
        if (errors.Count > 0)
        {
            bool undone = Apply(old.Thickness, old.Radius, k_factor is null || old.AllowanceType != KFactorAllowance ? null : old.K);
            throw new SwException($"The new settings put features into error ({ModelState.Describe(errors)}){(undone ? ", so they were put back" : " and could not be put back: use rollback_to_checkpoint")}. A thicker sheet or a larger radius may not fit the flanges and holes.");
        }
        var now = Settings((object)doc)!.Value;
        if (Math.Abs(now.Thickness - t) > 1e-9 || Math.Abs(now.Radius - r) > 1e-9 || (k_factor is double want && Math.Abs(now.K - want) > 1e-9))
            throw new SwException($"SolidWorks accepted the change but the part reads thickness {L(now.Thickness, unit)}, radius {L(now.Radius, unit)}, K {Math.Round(now.K, 4)}.");
        string note = followed.Count > 0 ? $" {followed.Count} flange(s) and bend(s) that carried the old K-factor follow the new one ({string.Join(", ", followed.Distinct())})." : "";
        return ($"Sheet metal settings changed.{note}", (object?)new { before, after = Info((object)doc, unit, false), followed = followed.Count > 0 ? followed.Distinct().ToList() : null });
    }));

    [McpServerTool(Name = "sheet_metal_hem"), Description(
        "Fold the edge of a sheet back on itself (a hem), to stiffen it or take off a sharp edge. Edges are points 'x,y,z' on straight " +
        "outer edges of the sheet's faces, from get_geometry. type: closed (flat against the sheet, length), open (length and gap), " +
        "teardrop or rolled (angle and radius). position inside (default) puts the hem within the sheet's outline, outside beyond the " +
        "edge. reverse folds it to the other side. A hem that fails is removed again.")]
    public string Hem(
        [Description("Points 'x,y,z' on the edges to hem, 1-20")] List<string> edges,
        [Description("closed (default) | open | teardrop | rolled")] string type = "closed",
        [Description("closed and open: length of the folded-back part")] double? length = null,
        [Description("open: gap between the hem and the sheet")] double? gap = null,
        [Description("teardrop and rolled: angle in degrees (teardrop 180-360, rolled 0-360)")] double? angle = null,
        [Description("teardrop and rolled: inside radius")] double? radius = null,
        [Description("inside (default) | outside")] string position = "inside",
        [Description("Fold to the other side of the sheet (default false)")] bool reverse = false,
        [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        CheckUnit(unit);
        string? wanted = FeatureNames.Clean(name);
        int hemType = HemTypes.TryGetValue(type?.Trim() ?? "", out int ht) ? ht : throw new SwException($"Unknown type '{type}'. Use closed, open, teardrop or rolled.");
        int pos = (position?.Trim().ToLowerInvariant()) switch { "inside" => 0, "outside" => 1, _ => throw new SwException($"Unknown position '{position}'. Use inside or outside.") };
        bool flat = hemType is 0 or 1;
        if (flat)
        {
            if (length is not double lv) throw new SwException($"A {type} hem needs length.");
            Positive(lv, "length");
            if (hemType == 0) { if (gap is not double gv) throw new SwException("An open hem needs gap."); Positive(gv, "gap"); }
            else if (gap is not null) throw new SwException("A closed hem lies flat against the sheet: gap does not apply (use type open).");
            if (angle is not null || radius is not null) throw new SwException($"angle and radius are for teardrop and rolled hems, not {type}.");
        }
        else
        {
            if (angle is not double av || radius is not double rv) throw new SwException($"A {type} hem needs angle and radius.");
            Positive(rv, "radius");
            bool okAngle = hemType == 2 ? av is > 180 and < 360 : av is > 0 and < 360;
            if (!double.IsFinite(av) || !okAngle) throw new SwException(hemType == 2 ? "A teardrop hem's angle is between 180 and 360 degrees." : "A rolled hem's angle is between 0 and 360 degrees.");
            if (length is not null || gap is not null) throw new SwException($"length and gap are for closed and open hems, not {type}.");
        }
        if (edges is null || edges.Count is < 1 or > 20) throw new SwException("Give 1-20 edge points.");
        var (doc, smf) = FoldedSheet(sw, (object)app);
        FeatureNames.Check((object)doc, wanted);

        doc.ClearSelection2(true);
        var named = new List<string>();
        foreach (string p in edges)
        {
            dynamic e = EdgeAt(doc, p, unit, out string at);
            if (named.Contains(at)) throw new SwException($"The edge at {at} is named twice.");
            named.Add(at);
            if (!(bool)e.Select4(true, new DispatchWrapper(null))) throw new SwException($"Could not select the edge at {at}.");
        }
        double len = length is double l ? Units.Meters(l, unit) : 0, g = gap is double gg ? Units.Meters(gg, unit) : 0;
        double ang = (angle ?? 0) * Math.PI / 180, rad = radius is double rr ? Units.Meters(rr, unit) : 0;
        object cba = PartAllowance(smf);
        return BuildSheet((object)doc, "hem",
            "Hem the straight outer edges of the sheet's faces (not edges across the thickness, not bend edges), and check that the hem does not run into other flanges.",
            unit,
            () => doc.FeatureManager.InsertSheetMetalHem2(hemType, pos, reverse, len, g, ang, rad, 0.0, cba,
                true, 1, 0, true, 0.5, 0.0005, 0.0005),   // UseDefaultRelief, ReliefType, ReliefTearTypes, UseReliefRatio, ReliefRatio, ReliefWidth, ReliefDepth
            new { edges = named, type = type!.Trim().ToLowerInvariant(), length, gap, angle, radius, position = position!.Trim().ToLowerInvariant(), reverse },
            wanted, flat
                ? $"Hem {Title(type!)} {FeatureNames.Len(length!.Value, unit)}"
                : $"Hem {Title(type!)} {FeatureNames.Deg(angle!.Value)} R{FeatureNames.Len(radius!.Value, unit)}");
    }));

    [McpServerTool(Name = "sheet_metal_tab"), Description(
        "Add a tab to a sheet metal part: a flat piece of sheet, the shape of the most recent sketch, joined to the part. Sketch a " +
        "closed profile on a flat face of the sheet (create_sketch_on_face) that overlaps or touches the sheet's edge, then call this. " +
        "The tab takes the part's thickness and lies in the sheet; edge flanges and hems can be added to it afterwards.")]
    public string Tab([Description(UnitDoc)] string? unit = null,
        [Description("Optional name for the tab as it shows in the feature tree, e.g. 'Mounting Tab'; its sketch is then named after it. Default: SolidWorks' name")] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        CheckUnit(unit);
        var (doc, smf) = FoldedSheet(sw, (object)app, sketchOk: true);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        var sk = ModelState.Features((object)doc).LastOrDefault(f => f.Type == "ProfileFeature") ?? throw new SwException("No sketch found. Sketch the tab on a face of the sheet first.");
        if (((dynamic)sk.Feature).GetChildren() is object[] { Length: > 0 }) throw new SwException($"{sk.Name} is already used by a feature. Sketch the tab in a new sketch.");
        bool open = IsOpen(sk.Feature.GetSpecificFeature2(), out int segs);
        if (segs == 0) throw new SwException($"{sk.Name} is empty.");
        if (open) throw new SwException($"{sk.Name} is open. A tab is a closed profile; an open profile on the sheet's edge is an edge flange or a sketched bend.");

        var s = Settings((object)doc)!.Value;
        object cba = PartAllowance(smf);
        doc.ClearSelection2(true);
        if (!SketchTools.Select(doc, sk.Name, "SKETCH")) throw new SwException($"Could not select {sk.Name}.");
        return BuildSheet((object)doc, "tab",
            "Sketch the tab on a flat face of the sheet, as a closed profile that touches or overlaps the sheet's outline.", unit,
            () => doc.FeatureManager.InsertSheetMetalBaseFlange2(s.Thickness, false, s.Radius, 0.01, 0.0, false, 0, 0, 0, cba,
                true, 1, 0.0005, 0.0005, 0.5, true, true, true, true),   // ..., Merge = true
            new { sketch = sk.Name }, wanted, null, (object)sk.Feature);
    }));

    [McpServerTool(Name = "sheet_metal_sketched_bend"), Description(
        "Bend a sheet metal part along a line: sketch one or more lines across a flat face of the sheet (create_sketch_on_face, " +
        "draw_line or draw_shapes, edge to edge), then call this with a point on the side of the face that stays put (fixed_face). " +
        "position says where the bend sits relative to the line: bend_centerline (default), material_inside, material_outside or " +
        "bend_outside. flip bends the other way. The bend radius is the part's unless bend_radius is given.")]
    public string SketchedBend(
        [Description("A point 'x,y,z' on the face, on the side of the bend line that does not move (from get_geometry)")] string fixed_face,
        [Description("Bend angle in degrees, 0-180 (default 90)")] double angle = 90,
        [Description("bend_centerline (default) | material_inside | material_outside | bend_outside")] string position = "bend_centerline",
        [Description("Bend the other way (default false)")] bool flip = false,
        [Description("Bend radius for this bend; omit to use the part's")] double? bend_radius = null,
        [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        CheckUnit(unit);
        if (!double.IsFinite(angle) || angle <= 0 || angle >= 180) throw new SwException("angle must be between 0 and 180 degrees.");
        if (bend_radius is double br) Positive(br, "bend_radius");
        int pos = BendPositions.TryGetValue(position?.Trim() ?? "", out int pv) ? pv : throw new SwException($"Unknown position '{position}'. Use bend_centerline, material_inside, material_outside or bend_outside.");
        double[] p = ParsePoint(fixed_face, unit);
        var (doc, smf) = FoldedSheet(sw, (object)app, sketchOk: true);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        var sk = ModelState.Features((object)doc).LastOrDefault(f => f.Type == "ProfileFeature") ?? throw new SwException("No sketch found. Sketch the bend line on a face of the sheet first.");
        if (((dynamic)sk.Feature).GetChildren() is object[] { Length: > 0 }) throw new SwException($"{sk.Name} is already used by a feature. Sketch the bend line in a new sketch.");
        dynamic sketch = sk.Feature.GetSpecificFeature2();
        int lines = 0, others = 0;
        if (sketch.GetSketchSegments() is object[] segs)
            foreach (dynamic seg in segs)
                if (!(bool)seg.ConstructionGeometry) { if (Convert.ToInt32(seg.Com("GetType")) == 0) lines++; else others++; }
        if (lines == 0 || others > 0) throw new SwException($"{sk.Name} must hold only straight bend lines ({lines} line(s), {others} other segment(s)).");

        string at = string.Join(",", p.Select(v => L(v, unit)));
        dynamic face = SketchTools.Nearest(doc, false, p[0], p[1], p[2]) ?? throw new SwException($"No face at {at}. Take a point on the sheet's face from get_geometry.");
        if (!(bool)face.GetSurface().IsPlane()) throw new SwException($"The face at {at} is not flat.");

        double r = bend_radius is double rv ? Units.Meters(rv, unit) : (double)smf.GetDefinition().BendRadius;
        const string Hint = "The bend lines must lie on one flat face of the sheet and run edge to edge, and fixed_face must be a point on that face.";
        return BuildSheet((object)doc, "sketched bend", Hint, unit, () =>
        {
            // Found by probing on 2026: InsertSheetMetal3dBend returns null whatever is selected. CreateDefinition(swFmSketchBend)
            // and CreateFeature work, with the sketch and a face of the sheet selected at CreateFeature (with only the sketch it
            // returns null). The fixed side is SolidWorks' choice: a fixed face given before CreateFeature is ignored, and
            // setting it afterwards (AccessSelections, SetFixedFace(x, y, z, face), ModifyDefinition) moves the bend.
            dynamic data = doc.FeatureManager.CreateDefinition(35);   // swFmSketchBend
            data.BendAngle = angle * Math.PI / 180;
            data.UseDefaultBendRadius = bend_radius is null;
            if (bend_radius is not null) data.BendRadius = r;
            data.PositionType = pos;
            if (flip) data.ReverseDirection = true;   // set only when wanted: a probe that left it alone built the bend
            doc.ClearSelection2(true);
            if (!SketchTools.Select(doc, sk.Name, "SKETCH")) throw new SwException($"Could not select {sk.Name}.");
            // the face must be selected too when the feature is created, or CreateFeature returns null
            if (!(bool)face.Select4(true, new DispatchWrapper(null))) throw new SwException($"Could not select the face at {at}.");
            dynamic? feat = doc.FeatureManager.CreateFeature(data);
            if (feat is null) return null;
            try
            {
                dynamic def = feat.GetDefinition();
                if (!(bool)def.AccessSelections(doc, new DispatchWrapper(null))) throw new SwException("SolidWorks would not open the bend to set its fixed face.");
                dynamic? before = SketchTools.Nearest(doc, false, p[0], p[1], p[2]);   // the face as it was before the bend
                if (before is null) { def.ReleaseSelectionAccess(); throw new SwException($"No face at {at} before the bend. {Hint}"); }
                def.SetFixedFace(p[0], p[1], p[2], before);
                if (!(bool)feat.ModifyDefinition(def, doc, new DispatchWrapper(null))) throw new SwException($"SolidWorks refused {at} as the fixed face. {Hint}");
                if (SketchTools.Nearest(doc, false, p[0], p[1], p[2]) is null)
                    throw new SwException($"The point {at} moved with the bend instead of staying fixed. {Hint}");
                return feat;
            }
            catch { Delete((object)doc, feat); throw; }
        },
        new { sketch = sk.Name, bend_lines = lines, fixed_face = at, angle, position = position!.Trim().ToLowerInvariant(), flip },
        wanted, $"Sketched Bend {FeatureNames.Deg(angle)}", (object)sk.Feature);
    }));
}
