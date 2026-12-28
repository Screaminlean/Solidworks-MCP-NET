using System.ComponentModel;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

[McpServerToolType]
public sealed class FeatureTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft). Defaults to the current default unit.";

    // swEndConditions_e
    private const int Blind = 0, ThroughAll = 1, MidPlane = 6;

    /// <summary>Exits sketch mode if needed and selects the most recent sketch, ready for a feature command.</summary>
    internal static string SelectLastSketch(dynamic doc) => SelectLastSketch((object)doc, out _);

    /// <summary>As <see cref="SelectLastSketch(dynamic)"/>, and gives the sketch's feature, to name it after the feature built from it.</summary>
    internal static string SelectLastSketch(dynamic doc, out object? sketchFeature)
    {
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        doc.ClearSelection2(true);
        string? last = null;
        dynamic? lastFeature = null;
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
            if ((string)f.GetTypeName2() == "ProfileFeature") { last = f.Name; lastFeature = f; }
        if (last is null) throw new SwException("No sketch found in the feature tree.");
        sketchFeature = (object?)lastFeature;
        string definition = "unknown";
        try { definition = SketchConstraints.StatusName(SketchConstraints.Status(lastFeature!.GetSpecificFeature2())); } catch { /* reported as unknown */ }
        // Mark 0; features use the selection set (profile) directly.
        if (!SketchTools.Select(doc, last, "SKETCH")) throw new SwException($"Could not select sketch '{last}'.");
        return definition;
    }

    /// <summary>Reminder appended to a feature reply when the sketch behind it is not fully defined.</summary>
    internal static string DefinitionNote(string definition)
        => definition == "fully_defined" ? "" : $" Note: the sketch is {definition.Replace('_', ' ')}; use fully_define_sketch before extruding so the part stays editable.";

    [McpServerTool(Name = "extrude_sketch"), Description("Extrude the active sketch (Boss-Extrude).")]
    public string Extrude(double depth = 10, bool both_directions = false, [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        string? wanted = FeatureNames.Check(doc, name);
        string definition = SelectLastSketch((object)doc, out object? sketch);
        double d = Units.Meters(depth, unit);
        dynamic? feat = doc.FeatureManager.FeatureExtrusion2(
            true, false, false,                      // Sd, Flip, Dir
            both_directions ? MidPlane : Blind, 0,   // T1, T2
            d, d,                                    // D1, D2
            false, false, false, false,              // Dchk1/2, Ddir1/2
            0.0, 0.0,                                // Dang1/2
            false, false, false, false,              // OffsetReverse1/2, TranslateSurface1/2
            true, true, true,                        // Merge, UseFeatScope, UseAutoSelect
            0, 0.0, false);                          // T0, StartOffset, FlipStartOffset
        if (feat is null) throw new SwException("Extrude failed. Is the sketch a closed profile?");
        var notes = new List<string>();
        string named = FeatureNames.Apply(doc, feat, wanted, $"Extrude {FeatureNames.Len(depth, unit)}{(both_directions ? " Mid-Plane" : "")}", notes);
        FeatureNames.NameSketch(doc, sketch, wanted, "Sketch", notes);
        return ($"Extruded {depth}{Units.Label(unit)}{(both_directions ? " (mid-plane)" : "")}: {named}.{DefinitionNote(definition)}{FeatureNames.Text(notes)}", (object?)new { feature = named, sketch_definition = definition });
    }));

    [McpServerTool(Name = "cut_extrude"), Description("Cut extrude to remove material.")]
    public string Cut(double depth = 10, bool through_all = false, bool both_directions = false, [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        string? wanted = FeatureNames.Check(doc, name);
        string definition = SelectLastSketch((object)doc, out object? sketch);
        // Through all in both directions is two directions that are each through all: SolidWorks refuses
        // swEndCondThroughAllBoth (9) as a single-direction end condition.
        bool twoWay = through_all && both_directions;
        int end = through_all ? ThroughAll : (both_directions ? MidPlane : Blind);
        int end2 = twoWay ? ThroughAll : 0;
        double d = through_all ? 0.0 : Units.Meters(depth, unit);
        dynamic fm = doc.FeatureManager;
        dynamic? feat = fm.FeatureCut3(
            !twoWay, false, false, end, end2, d, 0.0,
            false, false, false, false, 0.0, 0.0,
            false, false, false, false,
            false, false, false, false, false, false,   // NormalCut, UseFeatScope, UseAutoSelect, AssemblyFeatureScope, AutoSelectComponents, PropagateFeatureToParts
            0, 0.0, false);
        feat ??= fm.FeatureCut4(
            !twoWay, false, false, end, end2, d, 0.0,
            false, false, false, false, 0.0, 0.0,
            false, false, false, false,
            false, false, false, false, false, false,
            0, 0.0, false, false);                      // + OptimizeGeometry
        if (feat is null) throw new SwException("Cut failed. Does the sketch overlap existing material?");
        var notes = new List<string>();
        string fallback = through_all
            ? $"Cut Through All{(both_directions ? " Both Ways" : "")}"
            : $"Cut {FeatureNames.Len(depth, unit)}{(both_directions ? " Mid-Plane" : "")}";
        string named = FeatureNames.Apply(doc, feat, wanted, fallback, notes);
        FeatureNames.NameSketch(doc, sketch, wanted, "Sketch", notes);
        return ($"Cut created: {named}.{DefinitionNote(definition)}{FeatureNames.Text(notes)}", (object?)new { feature = named, sketch_definition = definition });
    }));

    [McpServerTool(Name = "select_edge"), Description("Select an edge by a 3D point on it (needed before fillet_edges/chamfer_edges). Set append=true to add to the current selection.")]
    public string SelectEdge(double x, double y, double z, bool append = false, [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        if (!append) doc.ClearSelection2(true);
        return SketchTools.SelectEntity(doc, true, Units.Meters(x, unit), Units.Meters(y, unit), Units.Meters(z, unit), append)
            ? ("Edge selected.", (object?)null)
            : throw new SwException("No edge found at that point.");
    }));

    [McpServerTool(Name = "fillet_edges"), Description("Add fillet to the currently selected edges (use select_edge first).")]
    public string Fillet(double radius = 2, [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        string? wanted = FeatureNames.Check(doc, name);
        double r = Units.Meters(radius, unit);
        dynamic? feat = doc.FeatureManager.FeatureFillet3(
            195, r, 0.0, 0.0,        // Options, R1, R2, Rho
            0, 0, 0,                 // Ftyp (simple), OverflowType, ConicRhoType
            null, null, null, null, null, null, null); // Radii, Dist2Arr, RhoArr, SetBackDistances, PointRadiusArray, PointDist2Array, PointRhoArray
        if (feat is null) throw new SwException("Fillet failed. Select edges first with select_edge.");
        var notes = new List<string>();
        string named = FeatureNames.Apply(doc, feat, wanted, $"Fillet R{FeatureNames.Len(radius, unit)}", notes);
        return ($"Fillet {radius}{Units.Label(unit)} added: {named}.{FeatureNames.Text(notes)}", (object?)new { feature = named });
    }));

    [McpServerTool(Name = "chamfer_edges"), Description("Add angle-distance chamfer to the currently selected edges (use select_edge first). Tangent edges at fillet boundaries may not support a chamfer; select a suitable sharp edge instead.")]
    public string Chamfer(double distance = 2, double angle = 45, [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        string? wanted = FeatureNames.Check(doc, name);
        if ((int)doc.SelectionManager.GetSelectedObjectCount2(-1) == 0)
            throw new SwException("No selection. Select edges first with select_edge.");
        double dist = Units.Meters(distance, unit);
        // InsertFeatureChamfer(Options, ChamferType, Width, Angle, OtherDist, VertexChamDist1..3); type 1 = angle-distance
        dynamic? feat = doc.FeatureManager.InsertFeatureChamfer(0, 1, dist, angle * Math.PI / 180, dist, 0.0, 0.0, 0.0);
        if (feat is null) throw new SwException("Chamfer failed on the current selection. Ensure the selection contains suitable edges and the distance and angle fit the geometry; tangent edges at fillet boundaries may not be chamferable.");
        var notes = new List<string>();
        string named = FeatureNames.Apply(doc, feat, wanted, $"Chamfer {FeatureNames.Len(distance, unit)} x {FeatureNames.Deg(angle)}", notes);
        return ($"Chamfer {distance}{Units.Label(unit)} x {angle}° added: {named}.{FeatureNames.Text(notes)}", (object?)new { feature = named });
    }));

    [McpServerTool(Name = "list_features"), Description("List all features in the model.")]
    public string List() => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        var list = new List<object>();
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            bool suppressed = false;
            try { suppressed = (bool)f.IsSuppressed(); } catch { }
            list.Add(new { name = (string)f.Name, type = (string)f.GetTypeName2(), suppressed });
        }
        return ($"{list.Count} feature(s).", (object?)new { count = list.Count, features = list });
    }));
}
