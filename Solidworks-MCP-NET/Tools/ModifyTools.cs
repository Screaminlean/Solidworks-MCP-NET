using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>A dimension change for set_dimensions.</summary>
public sealed class DimensionChange
{
    [JsonPropertyName("name"), Description("Dimension name from list_dimensions, e.g. D1@Sketch1 or D1@Boss-Extrude1")]
    public string Name { get; set; } = "";

    [JsonPropertyName("value"), Description("New value: a length in the call's unit, or degrees for an angular dimension")]
    public double Value { get; set; }
}

/// <summary>
/// Changes to a part that already exists: its driving dimensions, which features are suppressed, and its sketches.
/// Every change is followed by a rebuild and a check for features that went into error, so a bad value is caught
/// at once rather than found later.
/// </summary>
[McpServerToolType]
public sealed class ModifyTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft). Defaults to the current default unit. Angles are always degrees.";

    private static dynamic EditablePart(SolidWorksSession sw, dynamic app, bool allowOpenSketch = false)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("The active document is not a part.");
        if (!allowOpenSketch && doc.SketchManager.ActiveSketch is not null)
            throw new SwException("A sketch is open. Close it with close_sketch first, so the part can rebuild.");
        return doc;
    }

    private static object Row(ModelState.Dim d, string? unit) => new
    {
        name = d.ShortName,
        value = ModelState.UserValue(d, unit),
        unit = d.Angular ? "deg" : Units.Label(unit),
        kind = d.Kind,
        feature = d.Owner,
        feature_type = d.OwnerType,
        driving = d.Driving,
        read_only = d.ReadOnly ? true : (bool?)null,
    };

    [McpServerTool(Name = "list_dimensions"), Description(
        "List the dimensions of the active part, or of one feature: name (pass it to set_dimensions), value, kind (linear, horizontal, " +
        "vertical, diameter, radius, angular...), the feature that owns it and whether it is driving. Sketch dimensions belong to the " +
        "sketch (D1@Sketch1); feature dimensions such as an extrude depth or fillet radius belong to the feature (D1@Boss-Extrude1). " +
        "Only driving dimensions can be changed.")]
    public string ListDimensions(
        [Description("Only this feature's dimensions, e.g. Sketch1 or Fillet1. A feature built from a sketch also lists that sketch's dimensions. Omit for all.")] string? feature = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = EditablePart(sw, app, allowOpenSketch: true);
        var feats = ModelState.Features((object)doc);
        var dims = ModelState.Dimensions((object)doc, feats);
        if (!string.IsNullOrWhiteSpace(feature))
        {
            var f = ModelState.Find(feats, feature) ?? throw new SwException($"No feature named '{feature}'. Use list_features for the names.");
            // the feature's own dimensions plus those of the sketches it absorbed (an extrude's profile)
            var absorbed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { f.Name };
            try
            {

                if (f.Feature.GetParents() is object[] parents)
                    foreach (dynamic p in parents)
                        if ((string)p.GetTypeName2() is "ProfileFeature" or "3DProfileFeature") absorbed.Add((string)p.Name);
            }
            catch { /* no parent information */ }
            dims = dims.Where(d => absorbed.Contains(d.Owner)).ToList();
        }
        var rows = dims.Select(d => Row(d, unit)).ToList();
        return ($"{rows.Count} dimension(s){(string.IsNullOrWhiteSpace(feature) ? "" : $" for {feature}")}.", (object?)new { count = rows.Count, dimensions = rows });
    }));

    [McpServerTool(Name = "set_dimensions"), Description(
        "Change one or more driving dimensions of the active part (names from list_dimensions), then rebuild once. A value of 0, or one " +
        "that changes the sign of the dimension, is refused: a sign change mirrors the geometry and setting the value back does not undo it. " +
        "If the rebuild puts any feature into error (e.g. a hole moved off the part, a fillet too big), every change of the call is " +
        "reverted and the call fails, naming the feature and the error, unless revert_on_error is false. Changes apply to the active configuration.")]
    public string SetDimensions(
        [Description("The changes, 1-100: each a dimension name and its new value")] List<DimensionChange> changes,
        [Description(UnitDoc)] string? unit = null,
        [Description("On a rebuild error, put every value of this call back (default true)")] bool revert_on_error = true) => Reply.Do(() => sw.Run(app =>
    {
        if (changes is null || changes.Count is < 1 or > 100) throw new SwException("Give 1-100 changes.");
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        dynamic doc = EditablePart(sw, app);
        var dims = ModelState.Dimensions((object)doc);

        // Resolve and check every change before touching the model.
        var plan = new List<(ModelState.Dim Dim, double Old, double New, double Requested)>();
        foreach (var c in changes)
        {
            string name = (c.Name ?? "").Trim();
            var d = dims.FirstOrDefault(x => string.Equals(x.ShortName, name, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(x.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (d is null)
            {
                string owner = name.Contains('@') ? name[(name.IndexOf('@') + 1)..].Split('@')[0] : "";
                var near = dims.Where(x => owner.Length > 0 && string.Equals(x.Owner, owner, StringComparison.OrdinalIgnoreCase)).Select(x => x.ShortName).ToList();
                throw new SwException($"No dimension named '{name}'." + (near.Count > 0 ? $" {owner} has: {string.Join(", ", near)}." : " Use list_dimensions for the names."));
            }
            if (plan.Any(p => p.Dim.FullName == d.FullName)) throw new SwException($"{d.ShortName} is listed twice.");
            if (!d.Driving) throw new SwException($"{d.ShortName} is a driven (reference) dimension; change the dimension that drives it instead.");
            if (d.ReadOnly) throw new SwException($"{d.ShortName} is read-only.");
            if (!double.IsFinite(c.Value) || c.Value == 0) throw new SwException($"{d.ShortName}: the value must be a non-zero number.");
            if (Math.Sign(c.Value) != Math.Sign(d.SystemValue) && d.SystemValue != 0)
                throw new SwException($"{d.ShortName}: {c.Value} has the opposite sign of the current value ({ModelState.UserValue(d, unit)}). A sign change mirrors the geometry and is refused.");
            plan.Add((d, d.SystemValue, ModelState.SystemValue(d.Angular, c.Value, unit), c.Value));
        }

        var before = ModelState.Errors((object)doc);
        var applied = new List<(ModelState.Dim Dim, double Old, double New, double Requested)>();
        foreach (var p in plan)
        {
            int status = ModelState.Set(p.Dim.Dimension, p.New);
            if (status != 0)
            {
                string undo = Revert((object)doc, applied, before);
                throw new SwException($"{p.Dim.ShortName} = {p.Requested}: {ModelState.SetStatusText(status)}.{undo}");
            }
            applied.Add(p);
        }
        doc.EditRebuild3();
        var errors = ModelState.NewErrors(before, ModelState.Errors((object)doc));

        object Changed(bool kept) => applied.Select(p => (object)new
        {
            name = p.Dim.ShortName,
            old_value = ModelState.UserValue(p.Dim with { SystemValue = p.Old }, unit),
            new_value = p.Requested,
            unit = p.Dim.Angular ? "deg" : Units.Label(unit),
            kept,
        }).ToList();

        if (errors.Count > 0)
        {
            if (!revert_on_error)
                throw new SwException($"The values were set, but the rebuild put features into error: {ModelState.Describe(errors)}. They were kept because revert_on_error is false; set them back with set_dimensions or use rollback_to_checkpoint.");
            string undo = Revert((object)doc, applied, before);
            throw new SwException($"The rebuild put features into error: {ModelState.Describe(errors)}. No change was kept.{undo}");
        }

        var after = ModelState.Dimensions((object)doc);
        var off = applied.Where(p => after.FirstOrDefault(x => x.FullName == p.Dim.FullName) is not { } a || Math.Abs(a.SystemValue - p.New) > 1e-9)
                         .Select(p => p.Dim.ShortName).ToList();
        string msg = $"Set {applied.Count} dimension(s); the part rebuilt without new errors."
                     + (off.Count > 0 ? $" These read back a different value: {string.Join(", ", off)}." : "");
        return (msg, (object?)new { changes = Changed(true), rebuilt = true, values_differ = off.Count > 0 ? off : null });
    }));

    /// <summary>
    /// Puts applied values back, newest first, rebuilds, and says whether the part is as it was: every value back and no
    /// feature in error that was not already in error before the call. A value is not always enough (see set_dimensions).
    /// </summary>
    private static string Revert(object docObj, List<(ModelState.Dim Dim, double Old, double New, double Requested)> applied,
        Dictionary<int, (string Name, int Code)> baseline)
    {
        if (applied.Count == 0) return "";
        dynamic doc = docObj;
        var failed = new List<string>();
        foreach (var p in Enumerable.Reverse(applied))
            if (ModelState.Set(p.Dim.Dimension, p.Old) != 0) failed.Add(p.Dim.ShortName);
        doc.EditRebuild3();
        List<ModelState.FeatureError> left = ModelState.NewErrors(baseline, ModelState.Errors(docObj));
        List<string> mismatched = ModelState.Dimensions(docObj)
            .Where(d => applied.Any(p => p.Dim.FullName == d.FullName && Math.Abs(p.Old - d.SystemValue) > 1e-9))
            .Select(d => d.ShortName).ToList();
        if (failed.Count == 0 && mismatched.Count == 0 && left.Count == 0)
            return $" Reverted {applied.Count} value(s); the part rebuilt as before.";
        return $" Reverting {applied.Count} value(s) did not fully restore the part"
               + (failed.Count + mismatched.Count > 0 ? $" (not restored: {string.Join(", ", failed.Concat(mismatched).Distinct())})" : "")
               + (left.Count > 0 ? $"; still in error: {ModelState.Describe(left)}" : "")
               + ". Use rollback_to_checkpoint if you took one.";
    }


    [McpServerTool(Name = "suppress_features"), Description(
        "Suppress or unsuppress features of the active part by name (from list_features), then rebuild. Suppressing a feature also " +
        "suppresses the features that depend on it; unsuppressing brings them back too, including any that were suppressed on their own " +
        "(suppress those again afterwards). Applies to the active configuration. The reply " +
        "lists every feature whose state changed and any feature that went into error.")]
    public string Suppress(
        [Description("Feature names, e.g. [\"Fillet1\", \"Cut-Extrude1\"]")] List<string> features,
        [Description("true to suppress (default), false to unsuppress")] bool suppress = true) => Reply.Do(() => sw.Run(app =>
    {
        if (features is null || features.Count == 0) throw new SwException("Name at least one feature.");
        dynamic doc = EditablePart(sw, app);
        var feats = ModelState.Features((object)doc);
        var targets = new List<ModelState.Feat>();
        var unknown = new List<string>();
        foreach (var n in features)
        {
            var f = ModelState.Find(feats, n ?? "");
            if (f is null) unknown.Add(n ?? "");
            else if (!targets.Contains(f)) targets.Add(f);
        }
        if (unknown.Count > 0) throw new SwException($"No feature named {string.Join(", ", unknown.Select(u => $"'{u}'"))}. Use list_features for the names.");

        var stateBefore = ModelState.Suppressed(feats);
        var errorsBefore = ModelState.Errors((object)doc);
        var refused = new List<string>();
        foreach (var f in targets)
        {
            if (stateBefore.Contains(f.Id) == suppress) continue;
            bool ok = false;
            try { ok = ModelState.Suppress(f.Feature, suppress); } catch { /* reported below */ }
            if (!ok) refused.Add(f.Name);
        }
        doc.ClearSelection2(true);
        doc.EditRebuild3();

        var featsAfter = ModelState.Features((object)doc);
        var stateAfter = ModelState.Suppressed(featsAfter);
        var nowSuppressed = featsAfter.Where(f => stateAfter.Contains(f.Id) && !stateBefore.Contains(f.Id)).Select(f => f.Name).ToList();
        var nowActive = featsAfter.Where(f => !stateAfter.Contains(f.Id) && stateBefore.Contains(f.Id)).Select(f => f.Name).ToList();
        var notChanged = targets.Where(f => stateAfter.Contains(f.Id) != suppress).Select(f => f.Name).ToList();
        var errors = ModelState.NewErrors(errorsBefore, ModelState.Errors((object)doc));

        if (notChanged.Count == targets.Count && nowSuppressed.Count + nowActive.Count == 0 && targets.All(f => stateBefore.Contains(f.Id) != suppress))
            throw new SwException($"SolidWorks would not {(suppress ? "suppress" : "unsuppress")} {string.Join(", ", notChanged)}.");

        string verb = suppress ? "Suppressed" : "Unsuppressed";
        string msg = $"{verb} {(suppress ? nowSuppressed.Count : nowActive.Count)} feature(s)."
                     + (notChanged.Count > 0 ? $" Not changed: {string.Join(", ", notChanged)}." : "")
                     + (errors.Count > 0 ? $" Features in error after the rebuild: {ModelState.Describe(errors)}." : "");
        return (msg, (object?)new
        {
            suppressed = nowSuppressed, unsuppressed = nowActive,
            not_changed = notChanged.Count > 0 ? notChanged : null,
            refused = refused.Count > 0 ? refused : null,
            features_in_error = errors.Count > 0 ? errors : null,
        });
    }));

    [McpServerTool(Name = "edit_sketch"), Description(
        "Open an existing sketch of the active part for editing (e.g. Sketch2 behind Cut-Extrude1). Then add geometry with draw_* / " +
        "draw_shapes, or change its dimensions with set_dimensions after closing it. Call close_sketch when done: the features built " +
        "from the sketch rebuild and close_sketch reports any that went into error. Take a checkpoint first: rollback_to_checkpoint " +
        "cannot undo geometry added to or removed from an existing sketch.")]
    public string EditSketch([Description("Sketch name from list_features, e.g. Sketch2")] string sketch) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = EditablePart(sw, app, allowOpenSketch: true);
        dynamic sm = doc.SketchManager;
        var feats = ModelState.Features((object)doc);
        var f = ModelState.Find(feats, sketch ?? "") ?? throw new SwException($"No feature named '{sketch}'. Use list_features for the names.");
        if (f.Type is not ("ProfileFeature" or "3DProfileFeature")) throw new SwException($"{f.Name} is a {f.Type}, not a sketch.");

        dynamic? open = sm.ActiveSketch;
        if (open is not null)
        {
            string openName = (string)open.Name;
            if (!string.Equals(openName, f.Name, StringComparison.OrdinalIgnoreCase))
                throw new SwException($"{openName} is open. Close it with close_sketch first.");
        }
        else
        {
            doc.ClearSelection2(true);
            if (!(bool)f.Feature.Select2(false, 0)) throw new SwException($"Could not select {f.Name}.");
            doc.EditSketch();
            doc.ClearSelection2(true);
            dynamic? now = sm.ActiveSketch;
            if (now is null || !string.Equals((string)now.Name, f.Name, StringComparison.OrdinalIgnoreCase))
                throw new SwException($"SolidWorks did not open {f.Name} for editing.");
        }

        dynamic active = sm.ActiveSketch;
        int segments = active.GetSketchSegments() is object[] segs ? segs.Length : 0;
        var usedBy = new List<string>();
        try
        {
            if (f.Feature.GetChildren() is object[] children)
                foreach (dynamic c in children) usedBy.Add((string)c.Name);
        }
        catch { /* no child information */ }
        var dims = ModelState.Dimensions((object)doc, feats).Where(d => d.Owner == f.Name).Select(d => Row(d, null)).ToList();
        return ($"Editing {f.Name}{(open is null ? "" : " (it was already open)")}: {segments} segment(s), {dims.Count} dimension(s).", (object?)new
        {
            sketch = f.Name,
            sketch_definition = SketchConstraints.StatusName(SketchConstraints.Status(active)),
            segments, dimensions = dims,
            used_by = usedBy.Count > 0 ? usedBy : null,
        });
    }));
}
