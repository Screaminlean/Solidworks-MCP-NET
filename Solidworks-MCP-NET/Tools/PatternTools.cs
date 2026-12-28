using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Revolve, linear and circular patterns, and mirror. Each tool resolves its references first, selects them with the
/// marks the SolidWorks command expects, creates the feature and checks the result: a feature that comes out in error
/// is removed again, and the reply gives the change in volume so a pattern that ran off the part is visible.
/// </summary>
[McpServerToolType]
public sealed class PatternTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft) for spacings and points. Defaults to the current default unit. Angles are always degrees.";
    private const string FeaturesDoc = "Names of the features to copy, from list_features, e.g. [\"Cut 5mm\"]";
    private const string RefDoc = "'Front', 'Top' or 'Right' (a standard plane), the name of a reference plane or axis, " +
        "'edge:x,y,z' (the model edge through that point) or 'face:x,y,z' (the face through that point), in the call's unit. " +
        "Take points from get_geometry; never guess them.";

    // Selection marks the feature commands read their inputs by.
    private const int MarkDirection1 = 1, MarkDirection2 = 2, MarkPatternSeed = 4;   // linear and circular patterns (axis = 1)
    private const int MarkMirrorSeed = 1, MarkMirrorPlane = 2;
    private const int MarkRevolveAxis = 16;
    private const int MaxInstances = 2000;

    private static readonly HashSet<string> NotPatternable = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProfileFeature", "3DProfileFeature", "RefPlane", "RefAxis", "RefPoint", "OriginProfileFeature", "CoordSys",
        "DetailCabinet", "MaterialFolder",
    };

    private enum Role { Direction, Axis, Plane }

    /// <summary>A resolved reference: a feature (plane or axis) or a model edge or face.</summary>
    private sealed record Picked(string Description, object Entity, bool IsFeature);

    internal static dynamic Part(SolidWorksSession sw, dynamic app)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("The active document is not a part.");
        return doc;
    }

    /// <summary>The features to copy, checked: they exist, appear once, are solid features and are not suppressed.</summary>
    private static List<ModelState.Feat> Seeds(object docObj, List<string>? names)
    {
        if (names is null || names.Count == 0) throw new SwException("features is empty. Name the features to copy, from list_features.");
        if (names.Count > 50) throw new SwException("At most 50 features per call.");
        var feats = ModelState.Features(docObj);
        var suppressed = ModelState.Suppressed(feats);
        var seeds = new List<ModelState.Feat>();
        foreach (string n in names)
        {
            var f = ModelState.Find(feats, n ?? "") ?? throw new SwException($"No feature named '{n}'. Use list_features for the names.");
            if (seeds.Any(s => s.Id == f.Id)) throw new SwException($"'{f.Name}' is listed twice.");
            if (NotPatternable.Contains(f.Type) || f.Type.EndsWith("Folder", StringComparison.Ordinal))
                throw new SwException($"'{f.Name}' is a {f.Type}, not a solid feature. Name the extrude, cut, revolve, fillet or pattern instead; a sketch is copied by copying the feature built from it.");
            if (suppressed.Contains(f.Id)) throw new SwException($"'{f.Name}' is suppressed. Unsuppress it first with suppress_features.");
            seeds.Add(f);
        }
        return seeds;
    }

    private static double[] ParsePoint(string text, string spec, string? unit)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            throw new SwException($"'{spec}' needs three numbers after the colon, e.g. 'edge:0,-20,0'.");
        return parts.Select(p => Units.Meters(double.Parse(p, CultureInfo.InvariantCulture), unit)).ToArray();
    }

    /// <summary>
    /// Resolves a reference for the given role. For an axis, a standard plane name means the axis through the origin
    /// normal to that plane, which is created as a reference axis (added to <paramref name="createdAxes"/>).
    /// </summary>
    private static Picked Resolve(object docObj, string? spec, string? unit, Role role, string param, List<string> createdAxes)
    {
        dynamic doc = docObj;
        if (string.IsNullOrWhiteSpace(spec)) throw new SwException($"{param} is required: {RefDoc}");
        string s = spec.Trim();
        string what = role switch { Role.Direction => "a direction", Role.Axis => "an axis", _ => "a mirror plane" };

        foreach (var (prefix, edge) in new[] { ("edge:", true), ("face:", false) })
        {
            if (!s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            double[] p = ParsePoint(s[prefix.Length..], s, unit);
            dynamic? entity = SketchTools.Nearest(doc, edge, p[0], p[1], p[2]);
            if (entity is null) throw new SwException($"No {(edge ? "edge" : "face")} within 0.5 mm of {s[prefix.Length..].Trim()}. Use get_geometry for points on the part.");
            string kind;
            if (edge)
            {
                dynamic curve = entity.GetCurve();
                kind = (bool)curve.IsLine() ? "straight" : (bool)curve.IsCircle() ? "circular" : "curved";
                bool ok = role switch { Role.Direction => kind == "straight", Role.Axis => kind is "straight" or "circular", _ => false };
                if (!ok) throw new SwException(role == Role.Plane
                    ? "A mirror plane must be a plane or a planar face, not an edge."
                    : $"The edge at {s[prefix.Length..].Trim()} is {kind}; {what} needs a straight edge{(role == Role.Axis ? " or a circular edge" : "")}.");
            }
            else
            {
                dynamic surface = entity.GetSurface();
                kind = (bool)surface.IsPlane() ? "planar" : (bool)surface.IsCylinder() ? "cylindrical" : (bool)surface.IsCone() ? "conical" : "curved";
                bool ok = role switch { Role.Axis => kind is "cylindrical" or "conical", _ => kind == "planar" };
                if (!ok) throw new SwException($"The face at {s[prefix.Length..].Trim()} is {kind}; {what} needs {(role == Role.Axis ? "a cylindrical or conical face" : "a planar face")}.");
            }
            return new Picked($"{kind} {(edge ? "edge" : "face")} at {s[prefix.Length..].Trim()}", (object)entity, false);
        }

        var feats = ModelState.Features(docObj);
        string? standard = SketchTools.StandardPlane(docObj, s);
        if (standard is not null && role == Role.Axis)
            return new Picked($"axis normal to {standard} through the origin", CreateOriginAxis(docObj, standard, feats, createdAxes), true);
        var f = ModelState.Find(feats, standard ?? s);
        if (f is null)
        {
            var refs = feats.Where(x => x.Type is "RefPlane" or "RefAxis").Select(x => x.Name);
            throw new SwException($"No plane or axis named '{s}'. Available: {string.Join(", ", refs)}. Or use 'edge:x,y,z' or 'face:x,y,z'.");
        }
        bool valid = role switch
        {
            Role.Direction => f.Type is "RefPlane" or "RefAxis",
            Role.Axis => f.Type == "RefAxis",
            _ => f.Type == "RefPlane",
        };
        if (!valid) throw new SwException($"'{f.Name}' is a {f.Type}; {what} needs {role switch { Role.Direction => "a plane (its normal) or an axis", Role.Axis => "an axis", _ => "a plane" }}.");
        return new Picked(role == Role.Direction && f.Type == "RefPlane" ? $"normal to {f.Name}" : f.Name, (object)f.Feature, true);
    }

    /// <summary>Creates the reference axis through the origin normal to a standard plane, where the other two meet.</summary>
    private static object CreateOriginAxis(object docObj, string plane, List<ModelState.Feat> feats, List<string> createdAxes)
    {
        dynamic doc = docObj;
        var others = new[] { "Front", "Top", "Right" }.Select(k => (string?)SketchTools.StandardPlane(docObj, k)).Where(n => n is not null && n != plane).Cast<string>().ToList();
        if (others.Count != 2) throw new SwException("Could not find the standard planes to build an axis from.");
        var before = feats.Select(f => f.Id).ToHashSet();
        doc.ClearSelection2(true);
        bool ok = (bool)ModelState.Find(feats, others[0])!.Feature.Select2(false, 0) && (bool)ModelState.Find(feats, others[1])!.Feature.Select2(true, 0)
            && (bool)doc.InsertAxis2(true);
        doc.ClearSelection2(true);
        var axis = ok ? ModelState.Features(docObj).FirstOrDefault(f => f.Type == "RefAxis" && !before.Contains(f.Id)) : null;
        if (axis is null) throw new SwException($"Could not create an axis normal to {plane}.");
        createdAxes.Add(axis.Name);
        return axis.Feature;
    }

    private static bool Select(object docObj, Picked p, int mark)
    {
        dynamic entity = p.Entity;
        return p.IsFeature ? (bool)entity.Select2(true, mark) : SketchTools.SelectWithMark(docObj, entity, mark);
    }

    internal static bool Delete(object docObj, object featObj)
    {
        dynamic doc = docObj;
        dynamic feat = featObj;
        doc.ClearSelection2(true);
        try { return (bool)feat.Select2(false, 0) && (bool)doc.Extension.DeleteSelection2(0); }
        catch { return false; }
        finally { doc.ClearSelection2(true); }
    }

    /// <summary>Removes the reference axes this call created; returns a sentence for the error message.</summary>
    private static string RemoveAxes(object docObj, List<string> createdAxes)
    {
        var left = new List<string>();
        foreach (string name in createdAxes)
        {
            var f = ModelState.Find(ModelState.Features(docObj), name);
            if (f is not null && !Delete(docObj, (object)f.Feature)) left.Add(name);
        }
        return left.Count == 0 ? "" : $" The reference axis {string.Join(", ", left)} it created could not be removed.";
    }

    /// <summary>
    /// Creates the feature (selection already made), then checks it. A null result or a feature in error is an
    /// error, after removing what the call added. Otherwise reports the change in volume.
    /// </summary>
    /// <param name="wanted">The name asked for, already checked with <see cref="FeatureNames.Check"/>; null for none.</param>
    /// <param name="fallback">The descriptive name to use when none was asked for; null keeps SolidWorks' name.</param>
    /// <param name="sketches">Sketches the feature was built from, named after it (with their role) when it was given a name.</param>
    internal static (string, object?) Build(object docObj, string what, string? unit, List<string> createdAxes, string hint,
        string? unknownErrorText, Func<object?> create, object? details,
        string? wanted = null, string? fallback = null, IEnumerable<(object? Sketch, string Role)>? sketches = null)
    {
        dynamic doc = docObj;
        var errorsBefore = ModelState.Errors(docObj);
        double v0 = ModelState.Volume(docObj);
        object? featObj;
        try { featObj = create(); }
        catch { doc.ClearSelection2(true); RemoveAxes(docObj, createdAxes); throw; }
        doc.ClearSelection2(true);
        if (featObj is null) throw new SwException($"{what} failed. {hint}{RemoveAxes(docObj, createdAxes)}");

        dynamic feat = featObj;
        string name = feat.Name, type = feat.GetTypeName2();
        int code = 0;
        try { code = (int)feat.GetErrorCode(); } catch { /* not reported for this type */ }
        if (code != 0)
        {
            string text = code == 1 && unknownErrorText is not null ? unknownErrorText : ModelState.ErrorText(code);
            bool removed = Delete(docObj, featObj);
            throw new SwException($"{what} {name} came out in error ({text}){(removed ? ", so it was removed" : "; it could not be removed: delete it, or use rollback_to_checkpoint")}. {hint}{RemoveAxes(docObj, createdAxes)}");
        }

        var notes = new List<string>();
        name = FeatureNames.Apply(doc, feat, wanted, fallback, notes);
        foreach (var (sketch, role) in sketches ?? []) FeatureNames.NameSketch(doc, sketch, wanted, role, notes);

        var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors(docObj));
        double v1 = ModelState.Volume(docObj);
        double k = Units.Meters(1, unit), k3 = k * k * k;
        bool unchanged = Math.Abs(v1 - v0) < 1e-12;
        string msg = $"{what}: {name}.{FeatureNames.Text(notes)}";
        if (createdAxes.Count > 0) msg += $" Created reference axis {string.Join(", ", createdAxes)}.";
        if (unchanged) msg += " Note: the part's volume did not change, so the new geometry may lie outside the part or on top of existing geometry; check with get_view.";
        if (errors.Count > 0) msg += $" Features in error: {ModelState.Describe(errors)}.";
        return (msg, (object?)new
        {
            feature = name, feature_type = type,
            volume_before = Math.Round(v0 / k3, 3), volume_after = Math.Round(v1 / k3, 3), volume_change = Math.Round((v1 - v0) / k3, 3),
            volume_unit = $"{Units.Label(unit)}^3",
            created_axes = createdAxes.Count > 0 ? createdAxes : null,
            features_in_error = errors.Count > 0 ? errors : null,
            details,
        });
    }

    private const string PatternUnknown = "its copies changed nothing: they may lie outside the part, on top of one another, or on geometry already removed or added";

    [McpServerTool(Name = "revolve_sketch"), Description(
        "Revolve the active (or most recent) sketch around an axis, as a boss or a cut. Default axis: the one centerline in the sketch " +
        "(draw it with draw_shapes type 'centerline'). The profile must be closed and lie on one side of the axis; it may touch it. " +
        "Verify with get_model_summary: a full revolve of a rectangle of width w (from the axis) and height h has volume pi*w^2*h.")]
    public string Revolve(
        [Description("Angle in degrees, 0 < angle <= 360 (default 360)")] double angle = 360,
        [Description("Cut material instead of adding it (default false)")] bool cut = false,
        [Description("Revolve the other way round (only matters below 360)")] bool reverse = false,
        [Description("Revolve angle/2 to each side of the sketch plane (default false)")] bool both_directions = false,
        [Description("Optional: the name of a reference axis to revolve around instead of the sketch's centerline")] string? axis = null,
        [Description(FeatureNames.NameDoc)] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (!double.IsFinite(angle) || angle <= 0 || angle > 360) throw new SwException("angle must be more than 0 and at most 360 degrees.");
        // Close the sketch and find it: the axis is checked before anything is selected.
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);
        ModelState.Feat? sketch = ModelState.Features((object)doc).LastOrDefault(f => f.Type == "ProfileFeature");
        if (sketch is null) throw new SwException("No sketch found. Draw the profile and a centerline first.");
        if (((dynamic)sketch.Feature).GetChildren() is object[] { Length: > 0 } users)
            throw new SwException($"{sketch.Name} is already used by {string.Join(", ", users.Select(u => (string)((dynamic)u).Name))}. Create a new sketch for the revolve.");

        Picked? axisRef = null;
        string? centerline = null;
        if (!string.IsNullOrWhiteSpace(axis))
        {
            var f = ModelState.Find(ModelState.Features((object)doc), axis) ?? throw new SwException($"No feature named '{axis}'.");
            if (f.Type != "RefAxis") throw new SwException($"'{f.Name}' is a {f.Type}, not a reference axis. Leave axis empty to use the sketch's centerline.");
            axisRef = new Picked(f.Name, (object)f.Feature, true);
        }
        else
        {
            var lines = new List<string>();
            if (((dynamic)sketch.Feature).GetSpecificFeature2().GetSketchSegments() is object[] segs)
                foreach (dynamic seg in segs)
                    if ((bool)seg.ConstructionGeometry && Convert.ToInt32(seg.Com("GetType")) == 0) lines.Add((string)seg.GetName()); // swSketchLINE
            if (lines.Count == 0) throw new SwException($"{sketch.Name} has no centerline. Add one with draw_shapes (type 'centerline') through the axis, or pass axis.");
            if (lines.Count > 1) throw new SwException($"{sketch.Name} has {lines.Count} centerlines ({string.Join(", ", lines)}); keep exactly one, or pass a reference axis as axis.");
            centerline = lines[0];
        }

        string definition = FeatureTools.SelectLastSketch(doc);
        bool selected = axisRef is not null
            ? Select((object)doc, axisRef, MarkRevolveAxis)
            : SketchTools.Select(doc, $"{centerline}@{sketch.Name}", "EXTSKETCHSEGMENT", append: true, mark: MarkRevolveAxis);
        if (!selected) throw new SwException("Could not select the revolve axis.");

        bool full = angle >= 360 - 1e-9;
        double radians = angle * Math.PI / 180;
        int endType = both_directions && !full ? 6 : 0;   // swEndConditions_e: mid-plane, blind
        string what = cut ? "Revolve cut" : "Revolve";
        var (msg, data) = Build((object)doc, what, null, [],
            "Check that the profile is closed and lies on one side of the axis (touching it is fine)" + (cut ? ", and that it overlaps the part." : "."),
            null,
            () => doc.FeatureManager.FeatureRevolve2(
                true, true, false, cut,               // SingleDir, IsSolid, IsThin, IsCut
                reverse, false,                       // ReverseDir, BothDirectionUpToSameEntity
                endType, 0, radians, 0.0,             // Dir1Type, Dir2Type, Dir1Angle, Dir2Angle
                false, false, 0.0, 0.0,               // OffsetReverse1/2, OffsetDistance1/2
                0, 0.0, 0.0,                          // ThinType, ThinThickness1/2
                true, true, true),                    // Merge, UseFeatScope, UseAutoSelect
            new { angle, both_directions = endType == 6, axis = axisRef?.Description ?? $"centerline {centerline}@{sketch.Name}", sketch = sketch.Name, sketch_definition = definition },
            wanted, $"{what} {FeatureNames.Deg(angle)}", [((object)sketch.Feature, "Sketch")]);
        return (msg + FeatureTools.DefinitionNote(definition), data);
    }));

    [McpServerTool(Name = "linear_pattern"), Description(
        "Copy features in a line (direction 1) or a grid (directions 1 and 2), e.g. a row of holes. count includes the original; spacing is " +
        "the distance between neighbouring copies. A direction is a plane (copies go along its normal), an axis or a straight edge. " +
        "If the copies go the wrong way the volume change shows it (copies off the part remove nothing): use reverse. Copies that would " +
        "change nothing at all make it an error. " + "References: " + RefDoc)]
    public string LinearPattern(
        [Description(FeaturesDoc)] List<string> features,
        [Description("Direction 1: " + RefDoc)] string direction,
        [Description("Number of instances along direction 1, including the original (1-1000)")] int count,
        [Description("Distance between instances along direction 1")] double spacing,
        [Description("Reverse direction 1")] bool reverse = false,
        [Description("Optional direction 2 for a grid, same forms as direction")] string? direction2 = null,
        [Description("Instances along direction 2, including the original (default 1)")] int count2 = 1,
        [Description("Distance between instances along direction 2")] double spacing2 = 0,
        [Description("Reverse direction 2")] bool reverse2 = false,
        [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        if (count is < 1 or > 1000 || count2 is < 1 or > 1000) throw new SwException("count and count2 must be between 1 and 1000.");
        if (count2 > 1 && string.IsNullOrWhiteSpace(direction2)) throw new SwException("count2 > 1 needs direction2.");
        if (count * count2 < 2) throw new SwException("The pattern needs at least 2 instances: count, or count2 with direction2, must be at least 2.");
        if (count * count2 > MaxInstances) throw new SwException($"At most {MaxInstances} instances.");
        if (count > 1 && !(spacing > 0 && double.IsFinite(spacing))) throw new SwException("spacing must be more than 0.");
        bool two = !string.IsNullOrWhiteSpace(direction2) && count2 > 1;
        if (two && !(spacing2 > 0 && double.IsFinite(spacing2))) throw new SwException("spacing2 must be more than 0.");

        var seeds = Seeds((object)doc, features);
        var axes = new List<string>();
        var d1 = Resolve((object)doc, direction, unit, Role.Direction, "direction", axes);
        var d2 = two ? Resolve((object)doc, direction2, unit, Role.Direction, "direction2", axes) : null;
        doc.ClearSelection2(true);
        foreach (var f in seeds)
            if (!(bool)((dynamic)f.Feature).Select2(true, MarkPatternSeed)) throw new SwException($"Could not select {f.Name}.");
        if (!Select((object)doc, d1, MarkDirection1)) throw new SwException($"Could not select direction 1 ({d1.Description}).");
        if (d2 is not null && !Select((object)doc, d2, MarkDirection2)) throw new SwException($"Could not select direction 2 ({d2.Description}).");

        double s1 = Units.Meters(count > 1 ? spacing : 0.001, unit), s2 = Units.Meters(two ? spacing2 : 0.001, unit);
        return Build((object)doc, "Linear pattern", unit, axes,
            "Check the direction, count and spacing: the copies must reach the part, and must not land on each other.", PatternUnknown,
            () => doc.FeatureManager.FeatureLinearPattern5(
                count, s1, two ? count2 : 1, s2, reverse, reverse2, "NULL", "NULL",
                false, false,                         // GeometryPattern, VaryInstance
                false, false, false, false,           // HasOffset1/2, CtrlByNum1/2
                false, false, false, false,           // FromCentroid1/2, RevOffset1/2
                0.0, 0.0, false, false),              // Offset1/2, D2PatternSeedOnly, SyncSubAssemblies
            new
            {
                seeds = seeds.Select(f => f.Name), instances = count * (two ? count2 : 1),
                direction1 = new { reference = d1.Description, count, spacing, reverse },
                direction2 = two ? new { reference = d2!.Description, count = count2, spacing = spacing2, reverse = reverse2 } : null,
                unit = Units.Label(unit),
            },
            wanted, two
                ? $"Linear Pattern {count} x {FeatureNames.Len(spacing, unit)} by {count2} x {FeatureNames.Len(spacing2, unit)}"
                : $"Linear Pattern {count} x {FeatureNames.Len(spacing, unit)}");
    }));

    [McpServerTool(Name = "circular_pattern"), Description(
        "Copy features around an axis, e.g. a bolt circle. count includes the original; the copies are spaced equally over angle " +
        "(360 = all the way round). The axis is a reference axis, a cylindrical or conical face ('face:x,y,z', e.g. a bore), a circular " +
        "or straight edge ('edge:x,y,z'), or 'Front', 'Top' or 'Right' for the axis through the origin normal to that plane (created " +
        "as a reference axis). Copies that would change nothing make it an error. References: " + RefDoc)]
    public string CircularPattern(
        [Description(FeaturesDoc)] List<string> features,
        [Description("The axis to copy around (see the tool description)")] string axis,
        [Description("Number of instances including the original (2-1000)")] int count,
        [Description("Total angle the instances are spread over, in degrees (default 360)")] double angle = 360,
        [Description("Go round the other way (only matters below 360)")] bool reverse = false,
        [Description(UnitDoc)] string? unit = null,
        [Description(FeatureNames.NameDoc)] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        if (count is < 2 or > 1000) throw new SwException("count must be between 2 and 1000.");
        if (!double.IsFinite(angle) || angle <= 0 || angle > 360) throw new SwException("angle must be more than 0 and at most 360 degrees.");

        var seeds = Seeds((object)doc, features);
        var axes = new List<string>();
        var a = Resolve((object)doc, axis, unit, Role.Axis, "axis", axes);
        doc.ClearSelection2(true);
        foreach (var f in seeds)
            if (!(bool)((dynamic)f.Feature).Select2(true, MarkPatternSeed)) { RemoveAxes((object)doc, axes); throw new SwException($"Could not select {f.Name}."); }
        if (!Select((object)doc, a, MarkDirection1)) { RemoveAxes((object)doc, axes); throw new SwException($"Could not select the axis ({a.Description})."); }

        double radians = Math.Min(angle, 360) * Math.PI / 180;
        return Build((object)doc, "Circular pattern", unit, axes,
            "Check the axis, count and angle: the copies must reach the part, and must not land on each other.", PatternUnknown,
            () => doc.FeatureManager.FeatureCircularPattern5(
                count, radians, reverse, "NULL",
                false, true, false, false,            // GeometryPattern, EqualSpacing, VaryInstance, SyncSubAssemblies
                false, false, 1, 0.0, "NULL", false), // BDir2, BSymmetric, Number2, Spacing2, DName2, EqualSpacing2
            new
            {
                seeds = seeds.Select(f => f.Name), instances = count, axis = a.Description, angle,
                angle_between = Math.Round(angle >= 360 ? 360.0 / count : angle / (count - 1), 6), reverse,
            },
            wanted, $"Circular Pattern {count} over {FeatureNames.Deg(angle)}");
    }));

    [McpServerTool(Name = "mirror_features"), Description(
        "Mirror features across a plane or a planar face, e.g. a boss onto the other side of a symmetric part. The plane is 'Front', " +
        "'Top' or 'Right', a reference plane name, or 'face:x,y,z' for a planar face of the part. A mirror that comes out in error " +
        "(for example a copy that misses the part) is removed and reported.")]
    public string Mirror(
        [Description(FeaturesDoc)] List<string> features,
        [Description("The mirror plane: 'Front', 'Top', 'Right', a reference plane name, or 'face:x,y,z'")] string plane,
        [Description(UnitDoc)] string? unit = null,
        [Description("Optional name for the mirror as it shows in the feature tree. Default: 'Mirror of <feature>' for one feature, else SolidWorks' name")] string? name = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = Part(sw, app);
        string? wanted = FeatureNames.Check((object)doc, name);
        if (doc.SketchManager.ActiveSketch is not null) throw new SwException("A sketch is open. Close it with close_sketch first.");
        var seeds = Seeds((object)doc, features);
        var p = Resolve((object)doc, plane, unit, Role.Plane, "plane", []);
        doc.ClearSelection2(true);
        foreach (var f in seeds)
            if (!(bool)((dynamic)f.Feature).Select2(true, MarkMirrorSeed)) throw new SwException($"Could not select {f.Name}.");
        if (!Select((object)doc, p, MarkMirrorPlane)) throw new SwException($"Could not select the mirror plane ({p.Description}).");
        return Build((object)doc, "Mirror", unit, [],
            "Check the plane: the mirrored copy must meet the part.", "the mirrored copy changed nothing: it may lie outside the part",
            () => doc.FeatureManager.InsertMirrorFeature2(false, false, false, false, 0), // MirrorBody, GeometryPattern, Merge, Knit, ScopeOptions
            new { seeds = seeds.Select(f => f.Name), plane = p.Description },
            wanted, seeds.Count == 1 ? $"Mirror of {seeds[0].Name}" : null);
    }));
}
