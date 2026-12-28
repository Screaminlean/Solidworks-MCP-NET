using System.ComponentModel;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Sweeps and lofts. Both take their sketches by name, check them first (they exist, are sketches, are not already used
/// by a feature), select them with the marks the SolidWorks command reads, and build through <see cref="PatternTools.Build"/>:
/// a feature in error is removed again, and the reply gives the change in volume.
/// </summary>
[McpServerToolType]
public sealed class SweepLoftTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft) for circle_diameter. Defaults to the current default unit.";

    // Selection marks the sweep and loft commands read their inputs by.
    private const int MarkProfile = 1, MarkGuide = 2, MarkPath = 4;

    // swTwistControlType_e, swSweepDirection_e
    private const int TwistFollowPath = 0, TwistConstant = 8;
    private const int SweepDirection1 = 0, SweepBidirectional = 1;

    private sealed record Sk(string Name, string Definition, dynamic Feature);

    /// <summary>
    /// A sketch by name: it exists, is a 2D sketch (or, if allowed, a 3D sketch or a helix), is listed once and no feature
    /// uses it yet. A helix reports the definition of the sketch it was made from.
    /// </summary>
    private static Sk Sketch(List<ModelState.Feat> feats, string? name, string param, bool allow3D, HashSet<int> taken)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new SwException($"{param} is required: the name of a sketch, from list_features.");
        var f = ModelState.Find(feats, name);
        if (f is null)
        {
            var sketches = feats.Where(x => x.Type is "ProfileFeature" or "3DProfileFeature" || (allow3D && x.Type == "Helix")).Select(x => x.Name).ToList();
            throw new SwException($"No sketch named '{name}'. {(allow3D ? "Sketches and helixes" : "Sketches")}: {(sketches.Count > 0 ? string.Join(", ", sketches) : "none")}.");
        }
        bool ok = f.Type == "ProfileFeature" || (allow3D && f.Type is "3DProfileFeature" or "Helix");
        if (!ok) throw new SwException($"'{f.Name}' is a {f.Type}, not a {(allow3D ? "sketch or helix" : "2D sketch")}.");
        if (!taken.Add(f.Id)) throw new SwException($"'{f.Name}' is named twice. Each input needs its own sketch.");
        if (((dynamic)f.Feature).GetChildren() is object[] { Length: > 0 } users)
            throw new SwException($"{f.Name} is already used by {string.Join(", ", users.Select(u => (string)((dynamic)u).Name))}. Draw a new {(f.Type == "Helix" ? "helix" : "sketch")}.");
        string definition = "unknown";
        try
        {
            dynamic source = f.Feature;
            if (f.Type == "Helix" && source.GetParents() is object[] parents)
                source = parents.Cast<dynamic>().First(p => (string)p.GetTypeName2() == "ProfileFeature");
            definition = SketchConstraints.StatusName(SketchConstraints.Status(source.GetSpecificFeature2()));
        }
        catch { /* reported as unknown */ }
        return new Sk(f.Name, definition, f.Feature);
    }

    /// <summary>
    /// Selects through the feature: found by testing, SelectByID2 with type "3DSKETCH" does not select a 3D sketch, while
    /// Feature.Select2 selects any sketch or helix, with the mark.
    /// </summary>
    private static void SelectSketch(dynamic doc, Sk s, int mark, string role)
    {
        if (!(bool)s.Feature.Select2(true, mark)) throw new SwException($"Could not select the {role} {s.Name}.");
    }

    /// <summary>A note for the reply naming the sketches that are not fully defined.</summary>
    private static string DefinitionNote(IEnumerable<Sk> sketches)
    {
        var loose = sketches.Where(s => s.Definition != "fully_defined").Select(s => $"{s.Name} is {s.Definition.Replace('_', ' ')}").ToList();
        return loose.Count == 0 ? "" : $" Note: {string.Join(", ", loose)}; use fully_define_sketch on it so the part stays editable.";
    }

    /// <summary>
    /// The new feature, after checking that it took every guide curve: SolidWorks can build a sweep or loft that leaves a
    /// guide out without any error. One that did is deleted.
    /// </summary>
    private static object? CheckGuides(object docObj, object? featObj, int expected)
    {
        if (featObj is null || expected == 0) return featObj;
        dynamic feat = featObj;
        int taken = -1;
        try { taken = (int)feat.GetDefinition().GetGuideCurvesCount(); } catch { /* reported below */ }
        if (taken == expected) return featObj;
        bool removed = PatternTools.Delete(docObj, featObj);
        throw new SwException($"SolidWorks built the feature with {(taken < 0 ? "an unknown number" : taken.ToString())} of the {expected} guide curve(s), so it was{(removed ? "" : " not")} removed. " +
            "Each guide curve must meet every profile: end it exactly on a profile edge or corner.");
    }

    /// <summary>The sketches of a sweep with the role each is named for, after a sweep given a name.</summary>
    private static List<(object? Sketch, string Role)> Named(Sk path, Sk? profile, List<Sk> guides)
    {
        var list = new List<(object? Sketch, string Role)> { ((object)path.Feature, "Path") };   // a helix keeps its name: it is not a default sketch name
        if (profile is not null) list.Add(((object)profile.Feature, "Profile"));
        for (int i = 0; i < guides.Count; i++) list.Add(((object)guides[i].Feature, guides.Count == 1 ? "Guide" : $"Guide {i + 1}"));
        return list;
    }

    private static void CloseSketch(dynamic doc)
    {
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        doc.ClearSelection2(true);
    }

    [McpServerTool(Name = "sweep"), Description(
        "Sweep a profile along a path, as a boss or a cut: a pipe, handle, rail, spring or groove. The path is its own sketch: open " +
        "(lines and arcs end to end, e.g. draw_shapes lines plus a tangent arc) or closed, on any plane, or a 3D sketch (create_3d_sketch) " +
        "or a helix (the helix tool, for a spring or thread). The profile is " +
        "a closed sketch on a plane that crosses the path, normally at the path's start and normal to it (create_plane with " +
        "normal_to_edge or an offset plane), or leave profile empty and give circle_diameter for a round profile centred on the path, " +
        "which needs no profile sketch at all. The path must not make the profile cut into itself (bend radius more than the profile's " +
        "half-width). Verify with get_model_summary: a circle of diameter d swept along a path of length L has volume pi*d^2/4*L.")]
    public string Sweep(
        [Description("The path: a sketch, 3D sketch or helix name, from list_features")] string path,
        [Description("The profile sketch's name. Leave empty and give circle_diameter for a round profile")] string? profile = null,
        [Description("Diameter of a round profile centred on the path, instead of a profile sketch")] double? circle_diameter = null,
        [Description("Cut material instead of adding it (default false)")] bool cut = false,
        [Description("Twist the profile by this many degrees along the path (default 0)")] double twist = 0,
        [Description("Optional: sketches of guide curves that change the profile's size along the path. Each must touch the profile, and the profile must be drawn with constrain=false so its size is free")] List<string>? guide_curves = null,
        [Description("Sweep both ways from a profile in the middle of the path (default false)")] bool both_directions = false,
        [Description(UnitDoc)] string? unit = null,
        [Description("Optional name for the sweep as it shows in the feature tree, e.g. 'Handle'. Its path and profile sketches are then named after it ('Handle Path', 'Handle Profile') if they still have SolidWorks' names. Default: 'Sweep Ø6mm' for a round profile, else SolidWorks' name")] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = PatternTools.Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        CloseSketch(doc);
        bool round = circle_diameter is not null;
        if (round == !string.IsNullOrWhiteSpace(profile))
            throw new SwException(round ? "Give either profile or circle_diameter, not both." : "Give profile (a sketch name) or circle_diameter (a round profile).");
        if (round && !(circle_diameter > 0 && double.IsFinite(circle_diameter.Value))) throw new SwException("circle_diameter must be more than 0.");
        if (!double.IsFinite(twist) || Math.Abs(twist) > 36000) throw new SwException("twist must be a number of degrees, at most 36000 either way.");
        if (round && (guide_curves?.Count ?? 0) > 0) throw new SwException("A round profile (circle_diameter) cannot follow guide curves; draw a profile sketch instead.");
        if ((guide_curves?.Count ?? 0) > 0 && twist != 0) throw new SwException("twist and guide_curves cannot be combined.");

        var feats = ModelState.Features((object)doc);
        var taken = new HashSet<int>();
        var pathSk = Sketch(feats, path, "path", true, taken);
        var profileSk = round ? null : Sketch(feats, profile, "profile", false, taken);
        var guides = (guide_curves ?? []).Select((g, i) => Sketch(feats, g, $"guide_curves[{i}]", true, taken)).ToList();
        // Found by testing: a fully defined profile (a circle with its diameter dimension) ignores the guide without any error.
        if (guides.Count > 0 && profileSk!.Definition is "fully_defined" or "over_defined")
            throw new SwException($"{profileSk.Name} is {profileSk.Definition.Replace('_', ' ')}, so its size is fixed and the guide curves would have no effect. " +
                "Draw the profile with constrain=false (no size dimensions), touching each guide curve, so the guides can change its size along the path.");

        doc.ClearSelection2(true);
        if (profileSk is not null) SelectSketch(doc, profileSk, MarkProfile, "profile");
        SelectSketch(doc, pathSk, MarkPath, "path");
        foreach (var g in guides) SelectSketch(doc, g, MarkGuide, "guide curve");

        int twistType = twist != 0 ? TwistConstant : TwistFollowPath;
        double twistRad = twist * Math.PI / 180, diameter = round ? Units.Meters(circle_diameter!.Value, unit) : 0;
        int direction = both_directions ? SweepBidirectional : SweepDirection1;
        string what = cut ? "Sweep cut" : "Sweep";
        var used = new List<Sk> { pathSk }.Concat(profileSk is null ? [] : [profileSk]).Concat(guides).ToList();
        var (msg, data) = PatternTools.Build((object)doc, what, unit, [],
            "Check that the profile is closed and crosses the path (at its start, unless both_directions), that the path is one chain of " +
            "segments end to end, and that the path's bends are wider than the profile so it does not cut into itself" + (cut ? ", and that the sweep overlaps the part." : "."),
            cut ? "the sweep cut nothing: it may lie outside the part" : null,
            () => CheckGuides((object)doc, cut
                ? doc.FeatureManager.InsertCutSwept5(
                    false, true, twistType, false, false,  // Propagate, Alignment, TwistCtrlOption, KeepTangency, AdvancedSmoothing
                    0, 0, false, 0.0, 0.0, 0, 0,           // Start/EndMatchingType, IsThinBody, Thickness1/2, ThinType, PathAlign
                    true, true, twistRad, false,           // UseFeatScope, UseAutoSelect, TwistAngle, MergeSmoothFaces
                    false, false, false,                   // AssemblyFeatureScope, AutoSelectComponents, PropagateFeatureToParts
                    round, diameter, direction)            // CircularProfile, CircularProfileDiameter, Direction
                : doc.FeatureManager.InsertProtrusionSwept4(
                    false, true, twistType, false, false,
                    0, 0, false, 0.0, 0.0, 0, 0,
                    true, true, true, twistRad, false,     // Merge, UseFeatScope, UseAutoSelect, TwistAngle, MergeSmoothFaces
                    round, diameter, direction), guides.Count),
            new
            {
                path = pathSk.Name, profile = profileSk?.Name, circle_diameter, twist, both_directions,
                guide_curves = guides.Count > 0 ? guides.Select(g => g.Name) : null,
                sketch_definitions = used.ToDictionary(s => s.Name, s => s.Definition),
            },
            wanted, round ? $"{what} Ø{FeatureNames.Len(circle_diameter!.Value, unit)}" : null,
            Named(pathSk, profileSk, guides));
        // a guided profile is meant to be free in size: the guides define it
        return (msg + DefinitionNote(guides.Count > 0 ? used.Where(s => s != profileSk) : used), data);
    }));

    [McpServerTool(Name = "loft"), Description(
        "Loft between two or more profiles, as a boss or a cut: a transition from a square to a circle, a tapered nozzle, a hull. " +
        "Each profile is its own closed sketch, on its own plane (make the planes with create_plane, e.g. offsets of Top), listed in " +
        "order from one end to the other. Profiles with matching corners loft without a twist; give guide_curves (sketches touching " +
        "every profile) to control the sides. closed joins the last profile back to the first, for a ring. Verify with " +
        "get_model_summary: a loft between parallel similar profiles of areas A1 and A2 a distance h apart has volume " +
        "h/3*(A1 + A2 + sqrt(A1*A2)) (a frustum).")]
    public string Loft(
        [Description("The profile sketches' names in order, at least 2, from list_features")] List<string> profiles,
        [Description("Cut material instead of adding it (default false)")] bool cut = false,
        [Description("Optional: sketches of guide curves, each touching every profile")] List<string>? guide_curves = null,
        [Description("Join the last profile back to the first (at least 3 profiles; default false)")] bool closed = false,
        [Description("Optional name for the loft as it shows in the feature tree, e.g. 'Nozzle'. Its profile sketches are then named after it ('Nozzle Profile 1', ...) if they still have SolidWorks' names. Default: SolidWorks' name")] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = PatternTools.Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        CloseSketch(doc);
        if (profiles is null || profiles.Count < 2) throw new SwException("profiles needs at least 2 sketch names, in order.");
        if (profiles.Count > 50) throw new SwException("At most 50 profiles.");
        if (closed && profiles.Count < 3) throw new SwException("closed needs at least 3 profiles.");

        var feats = ModelState.Features((object)doc);
        var taken = new HashSet<int>();
        var sections = profiles.Select((p, i) => Sketch(feats, p, $"profiles[{i}]", false, taken)).ToList();
        var guides = (guide_curves ?? []).Select((g, i) => Sketch(feats, g, $"guide_curves[{i}]", true, taken)).ToList();

        doc.ClearSelection2(true);
        foreach (var s in sections) SelectSketch(doc, s, MarkProfile, "profile");
        foreach (var g in guides) SelectSketch(doc, g, MarkGuide, "guide curve");

        string what = cut ? "Loft cut" : "Loft";
        var used = sections.Concat(guides).ToList();
        var (msg, data) = PatternTools.Build((object)doc, what, null, [],
            "Check that every profile is a closed sketch on its own plane, listed in order, and that guide curves touch every profile" + (cut ? "; the loft must overlap the part." : "."),
            cut ? "the loft cut nothing: it may lie outside the part" : null,
            () => CheckGuides((object)doc, cut
                ? doc.FeatureManager.InsertCutBlend(
                    closed, true, false, 1.0,              // Closed, KeepTangency, ForceNonRational, TessToleranceFactor
                    0, 0, false, 0.0, 0.0, 0,              // Start/EndMatchingType, IsThinBody, Thickness1/2, ThinType
                    true, true)                            // UseFeatScope, UseAutoSelect
                : doc.FeatureManager.InsertProtrusionBlend2(
                    closed, true, false, 1.0,
                    0, 0, 1.0, 1.0, false, false,          // Start/EndMatchingType, Start/EndTangentLength, Start/EndTangentDir
                    false, 0.0, 0.0, 0,                    // IsThinBody, Thickness1/2, ThinType
                    true, true, true, 0), guides.Count),   // Merge, UseFeatScope, UseAutoSelect, GuideCurveInfluence
            new
            {
                profiles = sections.Select(s => s.Name), guide_curves = guides.Count > 0 ? guides.Select(g => g.Name) : null, closed,
                sketch_definitions = used.ToDictionary(s => s.Name, s => s.Definition),
            },
            wanted, null,
            sections.Select((s, i) => ((object?)s.Feature, $"Profile {i + 1}"))
                .Concat(guides.Select((g, i) => ((object?)g.Feature, guides.Count == 1 ? "Guide" : $"Guide {i + 1}"))));
        return (msg + DefinitionNote(used), data);
    }));
}
