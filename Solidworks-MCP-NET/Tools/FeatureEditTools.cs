using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Settings of existing features that are not dimensions: extrude and cut end conditions, direction and second direction,
/// and the edges of fillets and chamfers. A change goes through the feature's definition: GetDefinition, AccessSelections
/// (which rolls the model back to just before the feature, so faces and edges are found as they were then), the change,
/// then ModifyDefinition, which rebuilds. Found by probing on SolidWorks 2026:
/// - Every AccessSelections must end in ModifyDefinition or ReleaseSelectionAccess. One left open keeps the model rolled
///   back: the part then reads as it was before the feature, with no error reported anywhere.
/// - Edges must be set as an array of DispatchWrapper. A plain object array crashes the SolidWorks COM server
///   (RPC_E_SERVERFAULT) and leaves the fillet with no edges and radius 0.
/// - When ModifyDefinition returns false the feature keeps its old definition; an undo then would undo the step before.
///   When it returns true but features go into error, EditUndo2(1) puts the previous definition back. The result is
///   checked by reading the settings again.
/// </summary>
[McpServerToolType]
public sealed class FeatureEditTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft). Defaults to the current default unit.";
    private const double PickTolerance = 0.0005; // metres: how far a given point may be from the edge or face it names

    // swEndConditions_e
    private const int Blind = 0, ThroughAll = 1, UpToNext = 2, UpToSurface = 4, MidPlane = 6;

    private static readonly Dictionary<int, string> EndNames = new()
    {
        [0] = "blind", [1] = "through_all", [2] = "up_to_next", [3] = "up_to_vertex", [4] = "up_to_surface",
        [5] = "offset_from_surface", [6] = "mid_plane", [7] = "up_to_body", [9] = "through_all_both",
    };

    private static readonly Dictionary<string, int> Direction1Ends = new(StringComparer.OrdinalIgnoreCase)
    { ["blind"] = Blind, ["through_all"] = ThroughAll, ["up_to_next"] = UpToNext, ["up_to_surface"] = UpToSurface, ["mid_plane"] = MidPlane };

    private static string EndName(int code) => EndNames.TryGetValue(code, out var n) ? n : $"end condition {code}";

    internal enum Kind { Boss, Cut, Fillet, Chamfer }

    internal static Kind? KindOf(string type) => type switch
    {
        "Extrusion" => Kind.Boss,
        "ICE" => Kind.Cut,
        "Fillet" => Kind.Fillet,
        "Chamfer" => Kind.Chamfer,
        _ => null,
    };

    private static string KindName(Kind k) => k switch
    {
        Kind.Boss => "boss_extrude",
        Kind.Cut => "cut_extrude",
        Kind.Fillet => "fillet",
        _ => "chamfer",
    };

    private const string Supported = "boss and cut extrudes (Extrusion, ICE), constant-radius fillets (Fillet) and chamfers (Chamfer)";

    private static dynamic EditablePart(SolidWorksSession sw, dynamic app)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("The active document is not a part.");
        if (doc.SketchManager.ActiveSketch is not null)
            throw new SwException("A sketch is open. Close it with close_sketch first, so the part can rebuild.");
        return doc;
    }

    private static (ModelState.Feat Feat, Kind Kind) Target(object doc, string feature)
    {
        var feats = ModelState.Features(doc);
        var f = ModelState.Find(feats, feature ?? "") ?? throw new SwException($"No feature named '{feature}'. Use list_features for the names.");
        Kind kind = KindOf(f.Type) ?? throw new SwException($"{f.Name} is a {f.Type}. Supported: {Supported}.");
        return (f, kind);
    }

    // ---- reading -------------------------------------------------------------------------------------------------

    private static double[] D(object a) => ((Array)a).Cast<object>().Select(Convert.ToDouble).ToArray();
    private static double Dist(double[] a, double[] b) => Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2) + Math.Pow(a[2] - b[2], 2));
    private static double[] Closest(dynamic entity, double[] p) { double[] r = D((object)entity.GetClosestPointOn(p[0], p[1], p[2])); return r.Take(3).ToArray(); }

    /// <summary>A point on an edge, preferably its middle, to name the edge by in replies (and to pass back as a point).</summary>
    internal static double[] PointOnEdge(dynamic edge)
    {
        try
        {
            dynamic cp = edge.GetCurveParams3();
            double t = ((double)cp.UMinValue + (double)cp.UMaxValue) / 2;
            double[] p = D((object)edge.GetCurve().Evaluate2(t, 0)); p = p.Take(3).ToArray();
            if (Dist(p, Closest((object)edge, p)) < 1e-7) return p;
        }
        catch { /* fall back below */ }
        dynamic? s = edge.GetStartVertex(), e = edge.GetEndVertex();
        if (s is not null && e is not null)
        {
            double[] a = D((object)s.GetPoint()), b = D((object)e.GetPoint());
            return Closest((object)edge, [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2, (a[2] + b[2]) / 2]);
        }
        if (s is not null) { double[] sp = D((object)s.GetPoint()); return sp.Take(3).ToArray(); }
        return Closest((object)edge, [0, 0, 0]);
    }

    /// <summary>A point on a face, near the middle of its bounding box.</summary>
    private static double[] PointOnFace(dynamic face)
    {
        double[] b = D((object)face.GetBox());
        return Closest((object)face, [(b[0] + b[3]) / 2, (b[1] + b[4]) / 2, (b[2] + b[5]) / 2]);
    }

    private static double[] UserPoint(double[] p, string? unit)
    {
        double k = Units.Meters(1, unit);
        return p.Select(v => Math.Round(v / k, 4) + 0.0).ToArray();
    }

    private static double UserLength(double v, string? unit) => Math.Round(v / Units.Meters(1, unit), 6) + 0.0;

    private static List<object> Edges(dynamic def) => def.Edges is object[] a ? [.. a] : [];

    /// <summary>
    /// Runs <paramref name="read"/> on the feature's definition with its selections accessed (the model rolled back to
    /// just before the feature), and always releases the access.
    /// </summary>
    private static T WithAccess<T>(object featureObj, object doc, Func<dynamic, T> read)
    {
        dynamic feature = featureObj;
        dynamic def = feature.GetDefinition() ?? throw new SwException($"Could not read the definition of {(string)feature.Name}.");
        if (!(bool)def.AccessSelections(doc, new DispatchWrapper(null)))
            throw new SwException($"SolidWorks would not open the definition of {(string)feature.Name}.");
        try { return read(def); }
        finally { def.ReleaseSelectionAccess(); }
    }

    private static int End(dynamic def, bool forward) => Convert.ToInt32(def.GetEndCondition(forward));

    private static bool Flag(Func<object?> read)
    {
        try { return Convert.ToBoolean(read()); }
        catch { return false; }
    }

    /// <summary>The feature's settings in user terms, for replies. Call inside WithAccess.</summary>
    private static object Describe(Kind kind, dynamic def, string? unit)
    {
        if (kind is Kind.Boss or Kind.Cut)
        {
            object Dir(bool forward)
            {
                int e = End(def, forward);
                double[]? face = null;
                if (e == UpToSurface) { dynamic? f = def.GetFace(forward); if (f is not null) face = UserPoint(PointOnFace(f), unit); }
                return new
                {
                    end_condition = EndName(e),
                    depth = e is Blind or MidPlane ? UserLength((double)def.GetDepth(forward), unit) : (double?)null,
                    up_to_face = face,
                };
            }
            bool both = (bool)def.BothDirections;
            return new
            {
                type = KindName(kind),
                direction1 = Dir(true),
                direction2 = both ? Dir(false) : null,
                reverse = (bool)def.ReverseDirection,
                flip_side_to_cut = kind == Kind.Cut ? Flag(() => def.FlipSideToCut) : (bool?)null,
                merge = kind == Kind.Boss ? Flag(() => def.Merge) : (bool?)null,
                draft = Flag(() => def.GetDraftWhileExtruding(true)) || Flag(() => def.GetDraftWhileExtruding(false)) ? true : (bool?)null,
                unit = Units.Label(unit),
            };
        }
        List<object> raw = Edges(def);
        var edges = raw.Select(e => UserPoint(PointOnEdge(e), unit)).ToList();
        if (kind == Kind.Fillet)
            return new
            {
                type = KindName(kind),
                radius = UserLength((double)def.DefaultRadius, unit),
                fillet_type = Convert.ToInt32(def.Type) == 0 ? "constant_radius" : $"type {def.Type}",
                multiple_radius = Flag(() => def.IsMultipleRadius) ? true : (bool?)null,
                edge_count = edges.Count, edges, unit = Units.Label(unit),
            };
        int ct = Convert.ToInt32(def.Type);
        bool angleDistance = ct == 1;
        return new
        {
            type = KindName(kind),
            chamfer_type = angleDistance ? "angle_distance" : $"type {ct}",
            distance = angleDistance ? UserLength((double)def.GetEdgeChamferDistance(0), unit) : (double?)null,
            angle = angleDistance ? Math.Round((double)def.EdgeChamferAngle * 180 / Math.PI, 4) : (double?)null,
            edge_count = edges.Count, edges, unit = Units.Label(unit),
        };
    }

    /// <summary>
    /// The settings that edit_extrude and edit_fillet_edges change, as one comparable string (SolidWorks units): end
    /// conditions, depths, flags and faces of an extrude; the edges of a fillet or chamfer. Call inside WithAccess.
    /// </summary>
    private static string Signature(Kind kind, dynamic def)
    {
        static string P(double[] p) => string.Join(",", p.Select(v => Math.Round(v, 7).ToString("R", CultureInfo.InvariantCulture)));
        if (kind is Kind.Boss or Kind.Cut)
        {
            string Dir(bool forward)
            {
                int e = End(def, forward);
                string face = "";
                if (e == UpToSurface) { dynamic? f = def.GetFace(forward); if (f is not null) face = P(PointOnFace(f)); }
                return $"{e}:{Math.Round((double)def.GetDepth(forward), 9).ToString("R", CultureInfo.InvariantCulture)}:{face}";
            }
            bool both = (bool)def.BothDirections;
            return $"{Dir(true)}|{(both ? Dir(false) : "-")}|{(bool)def.ReverseDirection}|{Flag(() => def.FlipSideToCut)}";
        }
        List<object> edges = Edges(def);
        return string.Join(";", edges.Select(e => P(PointOnEdge(e))).OrderBy(s => s, StringComparer.Ordinal));
    }

    /// <summary>The settings signature of a feature these tools can edit, or null for any other feature. Used by checkpoints.</summary>
    internal static string? SettingsSignature(dynamic doc, ModelState.Feat f)
    {
        if (KindOf(f.Type) is not Kind kind) return null;
        try { return WithAccess((object)f.Feature, (object)doc, (Func<dynamic, string>)(d => Signature(kind, d))); }
        catch { return null; }
    }

    // ---- changing ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Applies a change to a feature's definition and checks the rebuild. A change SolidWorks refuses leaves the feature as it
    /// was. A change that puts any feature into error is undone (EditUndo2) and the call fails. Both are verified by reading
    /// the settings again.
    /// </summary>
    private static (string, object?) Apply(object docObj, ModelState.Feat f, Kind kind, string? unit, string what, Action<dynamic> change)
    {
        dynamic doc = docObj;
        var errorsBefore = ModelState.Errors((object)doc);
        double v0 = ModelState.Volume((object)doc);
        double[] box0 = Box(docObj);
        string sig0 = WithAccess((object)f.Feature, (object)doc, (Func<dynamic, string>)(d => Signature(kind, d)));
        object before = WithAccess((object)f.Feature, (object)doc, (Func<dynamic, object>)(d => Describe(kind, d, unit)));

        dynamic def = f.Feature.GetDefinition() ?? throw new SwException($"Could not read the definition of {f.Name}.");
        if (!(bool)def.AccessSelections(doc, new DispatchWrapper(null))) throw new SwException($"SolidWorks would not open the definition of {f.Name}.");
        try { change(def); }
        catch
        {
            def.ReleaseSelectionAccess();
            throw;
        }
        bool ok;
        string? fault = null;
        try { ok = (bool)f.Feature.ModifyDefinition(def, doc, new DispatchWrapper(null)); }
        catch (Exception e) { ok = false; fault = e.Message; }
        if (!ok) { try { def.ReleaseSelectionAccess(); } catch { /* already released */ } }

        string Now() => WithAccess((object)f.Feature, (object)doc, (Func<dynamic, string>)(d => Signature(kind, d)));
        if (!ok)
        {
            bool same = Now() == sig0;
            throw new SwException($"SolidWorks refused to {what}{(fault is null ? "" : $" ({fault})")}. "
                + (same ? $"{f.Name} is unchanged." : $"{f.Name} now reads differently than before; check it with get_feature_parameters, or use rollback_to_checkpoint if you took one."));
        }

        string sig1 = Now();
        var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors((object)doc));
        if (errors.Count > 0)
        {
            string undo = "";
            if (sig1 != sig0)
            {
                doc.EditUndo2(1);
                bool restored = Now() == sig0 && ModelState.NewErrors(errorsBefore, ModelState.Errors((object)doc)).Count == 0;
                undo = restored ? $" The change was undone; {f.Name} is as it was."
                                : $" Undoing it did not fully restore the part; check {f.Name} with get_feature_parameters, or use rollback_to_checkpoint if you took one.";
            }
            throw new SwException($"The rebuild put features into error: {ModelState.Describe(errors)}.{undo}");
        }

        double v1 = ModelState.Volume((object)doc);
        object after = WithAccess((object)f.Feature, (object)doc, (Func<dynamic, object>)(d => Describe(kind, d, unit)));
        double k3 = Math.Pow(Units.Meters(1, unit), 3);
        bool changed = sig1 != sig0;
        string msg = changed ? $"{f.Name}: {what} done; the part rebuilt without new errors." : $"{f.Name} already had these settings; nothing changed.";
        // A feature that only moves (mid plane, reverse) keeps the volume but not the size; only both unchanged is suspicious.
        double[] box1 = Box(docObj);
        bool sameBox = box0.Length == box1.Length && box0.Zip(box1).All(x => Math.Abs(x.First - x.Second) < 1e-9);
        if (changed && Math.Abs(v1 - v0) < 1e-12 && sameBox) msg += " Note: neither the part's volume nor its size changed; check with get_view.";
        return (msg, (object?)new
        {
            feature = f.Name, changed, before, after,
            volume_before = Math.Round(v0 / k3, 3), volume_after = Math.Round(v1 / k3, 3), volume_change = Math.Round((v1 - v0) / k3, 3),
            volume_unit = $"{Units.Label(unit)}^3",
        });
    }

    /// <summary>The bounding box of the visible solid bodies, [xmin, ymin, zmin, xmax, ymax, zmax] in metres, or empty without bodies.</summary>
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

    private static double[] ParsePoint(string text, string what, string? unit)
    {
        var parts = (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            throw new SwException($"{what} '{text}' must be three numbers 'x,y,z' (model space), e.g. '10,5,20'.");
        return parts.Select(p => Units.Meters(double.Parse(p, CultureInfo.InvariantCulture), unit)).ToArray();
    }

    private static string Show(double[] p, string? unit) => string.Join(",", UserPoint(p, unit).Select(v => v.ToString(CultureInfo.InvariantCulture)));

    // ---- tools ---------------------------------------------------------------------------------------------------

    [McpServerTool(Name = "get_feature_parameters"), Description(
        "Read the settings of an existing feature that are not dimensions. Boss and cut extrudes: the end condition of each direction " +
        "(blind, through_all, up_to_next, up_to_surface, mid_plane, ...), depth, the face an up_to_surface ends at, reverse, and " +
        "whether there is a second direction. Fillets and chamfers: radius or distance and angle, and their edges, each as a point on " +
        "the edge, in the part as it is before the feature (pass these points to edit_fillet_edges remove). Use edit_extrude and " +
        "edit_fillet_edges to change them; dimensions (depth, radius) can also be changed with set_dimensions.")]
    public string GetParameters(
        [Description("Feature name from list_features, e.g. Cut 5mm or Fillet R2mm")] string feature,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        dynamic doc = EditablePart(sw, app);
        var (f, kind) = Target((object)doc, feature);
        object p = WithAccess((object)f.Feature, (object)doc, (Func<dynamic, object>)(d => Describe(kind, d, unit)));
        return ($"{f.Name} ({KindName(kind).Replace('_', ' ')}).", (object?)new { feature = f.Name, parameters = p });
    }));

    [McpServerTool(Name = "edit_extrude"), Description(
        "Change the end conditions of an existing boss or cut extrude: end_condition (blind, through_all, up_to_next, up_to_surface, " +
        "mid_plane) with depth for blind and mid_plane (mid_plane depth is the total) and up_to_face for up_to_surface; reverse to flip " +
        "the direction; direction2 to add or change a second direction (blind, through_all, up_to_next, up_to_surface) or 'none' to " +
        "remove it. Only what you pass changes. Faces are found in the part as it is before the feature. SolidWorks refuses a " +
        "change it cannot build (e.g. a cut reversed into empty space, up_to_next with nothing beyond): the feature is then unchanged. " +
        "A change that puts any feature into error is undone and the call fails. The reply has the settings before and after and the " +
        "volume change. rollback_to_checkpoint cannot undo this: it only reports it.")]
    public string EditExtrude(
        [Description("Feature name from list_features, e.g. Extrude 10mm or Cut Through All")] string feature,
        [Description("Direction 1: blind | through_all | up_to_next | up_to_surface | mid_plane")] string? end_condition = null,
        [Description("Direction 1 depth, for blind or mid_plane (required when switching to them from an end condition without a depth)")] double? depth = null,
        [Description("For up_to_surface: a point 'x,y,z' on the face to end at")] string? up_to_face = null,
        [Description("true to extrude or cut the other way, false for the original way")] bool? reverse = null,
        [Description("Direction 2: blind | through_all | up_to_next | up_to_surface, or 'none' to remove it")] string? direction2 = null,
        [Description("Direction 2 depth, for blind")] double? direction2_depth = null,
        [Description("Direction 2, for up_to_surface: a point 'x,y,z' on the face to end at")] string? direction2_up_to_face = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        dynamic doc = EditablePart(sw, app);
        var (f, kind) = Target((object)doc, feature);
        if (kind is not (Kind.Boss or Kind.Cut)) throw new SwException($"{f.Name} is a {KindName(kind).Replace('_', ' ')}, not an extrude. Use edit_fillet_edges for fillets and chamfers.");
        if (end_condition is null && depth is null && up_to_face is null && reverse is null && direction2 is null && direction2_depth is null && direction2_up_to_face is null)
            throw new SwException("Nothing to change: pass end_condition, depth, up_to_face, reverse or direction2.");

        int? end1 = null;
        if (end_condition is not null)
            end1 = Direction1Ends.TryGetValue(end_condition.Trim(), out int e) ? e
                : throw new SwException($"Unknown end_condition '{end_condition}'. Use blind, through_all, up_to_next, up_to_surface or mid_plane.");
        bool removeDir2 = string.Equals(direction2?.Trim(), "none", StringComparison.OrdinalIgnoreCase);
        int? end2 = null;
        if (direction2 is not null && !removeDir2)
            end2 = Direction1Ends.TryGetValue(direction2.Trim(), out int e) && e != MidPlane ? e
                : throw new SwException($"Unknown direction2 '{direction2}'. Use blind, through_all, up_to_next, up_to_surface, or none.");

        var (cur1, cur2, curBoth, curDepth1, curDepth2) = WithAccess((object)f.Feature, (object)doc,
            (Func<dynamic, (int, int, bool, double, double)>)(d => (End(d, true), End(d, false), (bool)d.BothDirections, (double)d.GetDepth(true), (double)d.GetDepth(false))));
        int eff1 = end1 ?? cur1;
        int? eff2 = removeDir2 ? null : end2 ?? (curBoth ? cur2 : null);

        if (depth is double dv && (!double.IsFinite(dv) || dv <= 0)) throw new SwException("depth must be a positive number.");
        if (direction2_depth is double dv2 && (!double.IsFinite(dv2) || dv2 <= 0)) throw new SwException("direction2_depth must be a positive number.");
        if (depth is not null && eff1 is not (Blind or MidPlane)) throw new SwException($"depth applies to blind or mid_plane; direction 1 is {EndName(eff1)}.");
        if (direction2_depth is not null && eff2 != Blind) throw new SwException($"direction2_depth applies to a blind direction 2; direction 2 is {(eff2 is int x ? EndName(x) : "not used")}.");
        if (end1 is int n1 && n1 is Blind or MidPlane && cur1 is not (Blind or MidPlane) && depth is null && curDepth1 <= 0)
            throw new SwException($"Give depth: {f.Name} had no depth while it was {EndName(cur1)}.");
        if (end2 == Blind && !(curBoth && cur2 == Blind) && direction2_depth is null && curDepth2 <= 0)
            throw new SwException("Give direction2_depth for a blind direction 2.");
        if (up_to_face is not null && eff1 != UpToSurface) throw new SwException($"up_to_face applies to up_to_surface; direction 1 is {EndName(eff1)}.");
        if (direction2_up_to_face is not null && eff2 != UpToSurface) throw new SwException("direction2_up_to_face applies to an up_to_surface direction 2.");
        if (end1 == UpToSurface && up_to_face is null) throw new SwException("up_to_surface needs up_to_face: a point 'x,y,z' on the face to end at.");
        if (end2 == UpToSurface && direction2_up_to_face is null) throw new SwException("An up_to_surface direction 2 needs direction2_up_to_face.");
        if (eff1 == MidPlane && eff2 is not null)
            throw new SwException("mid_plane has no second direction. Pass direction2 = 'none' together with mid_plane, or use another end condition.");
        double[]? face1 = up_to_face is null ? null : ParsePoint(up_to_face, "up_to_face", unit);
        double[]? face2 = direction2_up_to_face is null ? null : ParsePoint(direction2_up_to_face, "direction2_up_to_face", unit);

        var parts = new List<string>();
        if (end1 is int a) parts.Add($"direction 1 {EndName(a)}");
        if (depth is not null) parts.Add($"depth {depth}{Units.Label(unit)}");
        if (reverse is bool r) parts.Add(r ? "reverse" : "original direction");
        if (removeDir2) parts.Add("remove direction 2");
        else if (end2 is int b) parts.Add($"direction 2 {EndName(b)}");
        if (direction2_depth is not null) parts.Add($"direction 2 depth {direction2_depth}{Units.Label(unit)}");
        string what = "set " + string.Join(", ", parts.DefaultIfEmpty("the faces"));

        return Apply((object)doc, f, kind, unit, what, d =>
        {
            dynamic Face(double[] p, string name) => SketchTools.Nearest(doc, false, p[0], p[1], p[2])
                ?? throw new SwException($"No face at {name} ({Show(p, unit)}) in the part as it is before {f.Name}.");
            if (end1 is int e1) d.SetEndCondition(true, e1);
            if (depth is double v1) d.SetDepth(true, Units.Meters(v1, unit));
            if (face1 is not null) d.SetFace(true, Face(face1, "up_to_face"));
            if (reverse is bool rev) d.ReverseDirection = rev;
            if (removeDir2) d.BothDirections = false;
            else if (end2 is int e2) { d.BothDirections = true; d.SetEndCondition(false, e2); }
            if (direction2_depth is double v2) d.SetDepth(false, Units.Meters(v2, unit));
            if (face2 is not null) d.SetFace(false, Face(face2, "direction2_up_to_face"));
        });
    }));

    [McpServerTool(Name = "edit_fillet_edges"), Description(
        "Add edges to or remove edges from an existing constant-radius fillet or a chamfer, each named by a point 'x,y,z' on the edge. " +
        "Edges are found in the part as it is before the feature, so an edge the fillet already rounds is still named by a point on the " +
        "original sharp edge: get_feature_parameters lists the current edges that way. A change that leaves no edge is refused. " +
        "A change SolidWorks cannot build leaves the feature unchanged; one that puts any feature into error is undone and the call " +
        "fails. Change the radius or distance with set_dimensions. rollback_to_checkpoint cannot undo this: it only reports it.")]
    public string EditFilletEdges(
        [Description("Feature name from list_features, e.g. Fillet R2mm or Chamfer 2mm x 45°")] string feature,
        [Description("Points 'x,y,z' on edges to add")] List<string>? add = null,
        [Description("Points 'x,y,z' on edges to remove (e.g. from get_feature_parameters)")] List<string>? remove = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        dynamic doc = EditablePart(sw, app);
        var (f, kind) = Target((object)doc, feature);
        if (kind is not (Kind.Fillet or Kind.Chamfer)) throw new SwException($"{f.Name} is a {KindName(kind).Replace('_', ' ')}. Use edit_extrude for extrudes.");
        var adds = (add ?? []).Select(p => ParsePoint(p, "Edge point", unit)).ToList();
        var removes = (remove ?? []).Select(p => ParsePoint(p, "Edge point", unit)).ToList();
        if (adds.Count + removes.Count == 0) throw new SwException("Nothing to change: pass add or remove.");
        if (adds.Count + removes.Count > 200) throw new SwException("At most 200 edges per call.");

        if (kind == Kind.Fillet)
        {
            var (type, multi) = WithAccess((object)f.Feature, (object)doc, (Func<dynamic, (int, bool)>)(d => (Convert.ToInt32(d.Type), Flag(() => d.IsMultipleRadius))));
            if (type != 0) throw new SwException($"{f.Name} is not a constant-radius fillet (type {type}); only those can be edited here.");
            if (multi) throw new SwException($"{f.Name} has a radius per edge; only fillets with one radius can be edited here.");
        }

        string what = string.Join(" and ", new[] { adds.Count > 0 ? $"add {adds.Count} edge(s)" : null, removes.Count > 0 ? $"remove {removes.Count} edge(s)" : null }.Where(s => s is not null));
        return Apply((object)doc, f, kind, unit, what, d =>
        {
            List<object> edges = Edges(d);
            if (edges.Count == 0) throw new SwException($"{f.Name} is not built on edges (faces or a vertex), so its edges cannot be edited.");
            double DistTo(object e, double[] p) => Dist(p, Closest(e, p));
            var removed = new HashSet<int>();
            foreach (var p in removes)
            {
                int best = -1; double bestD = PickTolerance;
                for (int i = 0; i < edges.Count; i++) { double dd = DistTo(edges[i], p); if (dd <= bestD) { bestD = dd; best = i; } }
                if (best < 0)
                    throw new SwException($"No edge of {f.Name} at {Show(p, unit)}. Its edges: {string.Join("; ", edges.Select(e => Show(PointOnEdge(e), unit)))}.");
                if (!removed.Add(best)) throw new SwException($"The edge at {Show(p, unit)} is named twice.");
            }
            var added = new List<object>();
            foreach (var p in adds)
            {
                if (edges.Where((_, i) => !removed.Contains(i)).Any(e => DistTo(e, p) <= PickTolerance))
                    throw new SwException($"The edge at {Show(p, unit)} is already in {f.Name}.");
                object e = SketchTools.Nearest(doc, true, p[0], p[1], p[2])
                    ?? throw new SwException($"No edge at {Show(p, unit)} in the part as it is before {f.Name}.");
                if (added.Any(x => DistTo(x, p) <= PickTolerance)) throw new SwException($"The edge at {Show(p, unit)} is named twice.");
                added.Add(e);
            }
            var result = edges.Where((_, i) => !removed.Contains(i)).Concat(added).ToList();
            if (result.Count == 0) throw new SwException($"That would leave {f.Name} with no edges. Delete or suppress the feature instead (suppress_features).");
            // A plain object[] here crashes the SolidWorks COM server; it must be DispatchWrapper[].
            d.Edges = result.Select(e => new DispatchWrapper(ComDispatch.Unwrap(e))).ToArray();
        });
    }));
}
