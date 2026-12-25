using System.ComponentModel;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;
using Feat = Solidworks_MCP_NET.Tools.ModelState.Feat;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Checkpoints and rollback for multi-step work on a part. SolidWorks' own undo (EditUndo2) is not used: its depth is a
/// user setting, API calls do not map one-to-one onto undo steps, and the stack cannot be inspected, so it is impossible
/// to know what an undo reverted. A checkpoint instead records which features exist (by feature ID), the material, every
/// dimension value and which features are suppressed. Rollback deletes every feature that is not in that record, newest
/// first, puts suppression and dimension values back, then re-reads the part to prove the result.
/// </summary>
[McpServerToolType]
public sealed class CheckpointTools(SolidWorksSession sw, CheckpointStore store)
{
    private const int DeleteAbsorbed = 1;   // swDeleteSelectionOptions_e.swDelete_Absorbed: an extrude takes its sketch with it
    private const double Tolerance = 1e-9;  // metres or radians

    private static List<Feat> Features(dynamic doc) => ModelState.Features(doc);

    private static (string Title, string Path) DocKey(dynamic doc) => ((string)doc.GetTitle(), (string?)doc.GetPathName() ?? "");

    private static dynamic ActivePart(SolidWorksSession sw, dynamic app)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("Checkpoints work on parts only. The active document is not a part.");
        return doc;
    }

    private static (string Config, string Name, string Database) Material(dynamic doc)
    {
        string config = (string)doc.ConfigurationManager.ActiveConfiguration.Name;
        string db = "";
        string name = "";
        try { name = (string?)doc.GetMaterialPropertyName2(config, ref db) ?? ""; } catch { /* no material API on this document */ }
        return (config, name, db ?? "");
    }

    /// <summary>Segment count of every sketch, by feature ID.</summary>
    private static Dictionary<int, int> SketchSegments(List<Feat> feats)
    {
        var counts = new Dictionary<int, int>();
        foreach (var f in feats.Where(f => f.Type is "ProfileFeature" or "3DProfileFeature"))
        {
            try { counts[f.Id] = f.Feature.GetSpecificFeature2().GetSketchSegments() is object[] s ? s.Length : 0; }
            catch { /* sketch not readable */ }
        }
        return counts;
    }

    /// <summary>The edit_extrude / edit_fillet_edges settings of every feature they can change, by feature ID.</summary>
    private static Dictionary<int, string> Settings(object doc, List<Feat> feats)
    {
        var map = new Dictionary<int, string>();
        foreach (var f in feats)
            if (FeatureEditTools.SettingsSignature(doc, f) is string s) map[f.Id] = s;
        return map;
    }

    private static List<DimensionValue> DimensionValues(object doc, List<Feat> feats)
        => ModelState.Dimensions(doc, feats).Select(d => new DimensionValue(d.OwnerId, d.Name, d.ShortName, d.SystemValue)).ToList();

    [McpServerTool(Name = "create_checkpoint"), Description(
        "Record the active part's current state (its features, dimension values, suppressed features and material) under a name, so " +
        "rollback_to_checkpoint can return to it if later steps go wrong. Take one before a multi-step change (sketch, extrude, cut, " +
        "fillet, set_dimensions, suppress_features...). Close the sketch first: edits inside an open sketch cannot be rolled back. " +
        "Reusing a name replaces that checkpoint. Checkpoints are kept in memory until the server stops.")]
    public string Create([Description("Checkpoint name, e.g. 'before-holes'")] string name = "checkpoint") => Reply.Do(() => sw.Run(app =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new SwException("Give the checkpoint a name.");
        dynamic doc = ActivePart(sw, app);
        if (doc.SketchManager.ActiveSketch is not null)
            throw new SwException("A sketch is open. Close it (close_sketch) or finish the feature first: a checkpoint inside an open sketch could not undo edits to that sketch.");
        var (title, path) = DocKey((object)doc);
        var feats = Features((object)doc);
        var (config, material, db) = Material((object)doc);
        var dims = DimensionValues((object)doc, feats);
        var suppressed = ModelState.Suppressed(feats);
        var cp = new Checkpoint(name.Trim(), title, path, DateTime.Now, store.NextSequence(),
            feats.Select(f => f.Id).ToList(), feats.Select(f => f.Name).ToList(), config, material, db,
            dims, suppressed, SketchSegments(feats), Settings((object)doc, feats));
        store.Save(cp);
        return ($"Checkpoint '{cp.Name}' saved for {title}: {feats.Count} feature(s), {dims.Count} dimension(s).", (object?)new
        {
            checkpoint = cp.Name, document = title, feature_count = feats.Count, dimension_count = dims.Count,
            suppressed_count = suppressed.Count,
            last_feature = feats.Count == 0 ? null : feats[^1].Name,
            material = material.Length == 0 ? null : material,
        });
    }));

    [McpServerTool(Name = "list_checkpoints"), Description("List the checkpoints saved for the active part, oldest first, with how many features each recorded, how many features have been added since and how many dimensions have changed since.")]
    public string List() => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = ActivePart(sw, app);
        var (title, path) = DocKey((object)doc);
        var feats = Features((object)doc);
        var current = feats.Select(f => f.Id).ToHashSet();
        var dimsNow = DimensionValues((object)doc, feats).ToDictionary(d => (d.OwnerId, d.Name), d => d.Value);
        var list = store.ForDoc(title, path).Select(c => new
        {
            name = c.Name, created = c.Created.ToString("HH:mm:ss"), feature_count = c.FeatureIds.Count,
            features_added_since = current.Count(id => !c.FeatureIds.Contains(id)),
            dimensions_changed_since = c.Dimensions.Count(d => dimsNow.TryGetValue((d.OwnerId, d.Name), out var v) && Math.Abs(v - d.Value) > Tolerance),
            material = c.Material.Length == 0 ? null : c.Material,
        }).ToList();
        return ($"{list.Count} checkpoint(s) for {title}.", (object?)new { document = title, checkpoints = list });
    }));

    [McpServerTool(Name = "rollback_to_checkpoint"), Description(
        "Return the active part to a checkpoint from create_checkpoint: closes any open sketch, deletes every feature added since the checkpoint " +
        "(newest first, sketches included), puts back which features are suppressed, every dimension value and the material, rebuilds, then " +
        "re-reads the part and reports whether it matches. It cannot restore geometry added to or removed from a sketch that already existed " +
        "(edit_sketch), feature settings changed with edit_extrude or edit_fillet_edges, other feature settings, or features the checkpoint " +
        "had that were deleted since; the reply names any of these except other feature settings. " +
        "Checkpoints made after this one are discarded.")]
    public string Rollback([Description("Name of the checkpoint to return to")] string name = "checkpoint") => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = ActivePart(sw, app);
        var (title, path) = DocKey((object)doc);
        Checkpoint cp = store.Find(title, path, name.Trim()) ?? throw new SwException(
            $"No checkpoint named '{name}' for {title}." + (store.ForDoc(title, path) is { Count: > 0 } l ? $" Saved: {string.Join(", ", l.Select(c => c.Name))}." : " None are saved for this document."));
        var keep = cp.FeatureIds.ToHashSet();

        bool closedSketch = false;
        if (doc.SketchManager.ActiveSketch is not null) { doc.SketchManager.InsertSketch(true); closedSketch = true; }

        var deleted = new List<object>();
        var failed = new List<object>();
        var failedIds = new HashSet<int>();
        // Delete the newest added feature, re-read the tree (an extrude takes its absorbed sketch with it), repeat.
        for (int guard = 0; guard < 1000; guard++)
        {
            Feat? target = Features((object)doc).LastOrDefault(f => !keep.Contains(f.Id) && !failedIds.Contains(f.Id));
            if (target is null) break;
            doc.ClearSelection2(true);
            bool ok = false;
            try { ok = (bool)target.Feature.Select2(false, 0) && (bool)doc.Extension.DeleteSelection2(DeleteAbsorbed); }
            catch { /* reported below */ }
            if (ok) deleted.Add(new { name = target.Name, type = target.Type });
            else { failed.Add(new { name = target.Name, type = target.Type }); failedIds.Add(target.Id); }
        }
        doc.ClearSelection2(true);

        // Suppression: unsuppress first (which also brings back dependents), then suppress what the checkpoint had suppressed.
        var feats = Features((object)doc);
        var suppressedNow = ModelState.Suppressed(feats);
        var resuppressed = new List<string>();
        var unsuppressed = new List<string>();
        foreach (var f in feats.Where(f => keep.Contains(f.Id) && suppressedNow.Contains(f.Id) && !cp.SuppressedIds.Contains(f.Id)))
            try { if (ModelState.Suppress(f.Feature, false)) unsuppressed.Add(f.Name); } catch { /* verified below */ }
        suppressedNow = ModelState.Suppressed(feats);
        foreach (var f in feats.Where(f => keep.Contains(f.Id) && !suppressedNow.Contains(f.Id) && cp.SuppressedIds.Contains(f.Id)))
            try { if (ModelState.Suppress(f.Feature, true)) resuppressed.Add(f.Name); } catch { /* verified below */ }
        if (unsuppressed.Count + resuppressed.Count > 0) doc.EditRebuild3();

        // Dimensions: set back every value that changed.
        var restoredDims = new List<string>();
        var dimsNow = ModelState.Dimensions((object)doc, Features((object)doc)).ToDictionary(d => (d.OwnerId, d.Name));
        foreach (var rec in cp.Dimensions)
        {
            if (!dimsNow.TryGetValue((rec.OwnerId, rec.Name), out var d) || Math.Abs(d.SystemValue - rec.Value) <= Tolerance) continue;
            try { if (ModelState.Set(d.Dimension, rec.Value) == 0) restoredDims.Add(d.ShortName); } catch { /* verified below */ }
        }

        // Material: put back what the checkpoint had, if it changed.
        var (_, matNow, dbNow) = Material((object)doc);
        bool materialChanged = !string.Equals(matNow, cp.Material, StringComparison.OrdinalIgnoreCase);
        bool? materialRestored = null;
        if (materialChanged)
        {
            try { doc.SetMaterialPropertyName2(cp.Configuration, cp.MaterialDatabase, cp.Material); } catch { /* checked below */ }
            materialRestored = string.Equals(Material((object)doc).Name, cp.Material, StringComparison.OrdinalIgnoreCase);
        }

        doc.ForceRebuild3(false);

        // Verify against the part as SolidWorks now reports it.
        var after = Features((object)doc);
        var afterIds = after.Select(f => f.Id).ToHashSet();
        var leftOver = after.Where(f => !keep.Contains(f.Id)).Select(f => f.Name).ToList();
        var missing = cp.FeatureIds.Select((id, i) => (id, name: cp.FeatureNames[i])).Where(x => !afterIds.Contains(x.id)).Select(x => x.name).ToList();
        var suppressedAfter = ModelState.Suppressed(after);
        var suppressionWrong = after.Where(f => keep.Contains(f.Id) && suppressedAfter.Contains(f.Id) != cp.SuppressedIds.Contains(f.Id)).Select(f => f.Name).ToList();
        var dimsAfter = DimensionValues((object)doc, after).ToDictionary(d => (d.OwnerId, d.Name));
        var dimsWrong = cp.Dimensions.Where(r => dimsAfter.TryGetValue((r.OwnerId, r.Name), out var d) && Math.Abs(d.Value - r.Value) > Tolerance)
                                     .Select(r => dimsAfter[(r.OwnerId, r.Name)].ShortName).ToList();
        var segmentsAfter = SketchSegments(after);
        var sketchesEdited = cp.SketchSegments.Where(s => segmentsAfter.TryGetValue(s.Key, out var n) && n != s.Value)
                                              .Select(s => after.First(f => f.Id == s.Key).Name).ToList();
        var settingsAfter = Settings((object)doc, after);
        var settingsChanged = cp.Settings.Where(s => settingsAfter.TryGetValue(s.Key, out var now) && now != s.Value)
                                         .Select(s => after.First(f => f.Id == s.Key).Name).ToList();
        var errors = ModelState.Errors((object)doc).Values.Select(e => new ModelState.FeatureError(e.Name, e.Code, ModelState.ErrorText(e.Code))).ToList();
        bool matches = leftOver.Count == 0 && missing.Count == 0 && materialRestored != false
                       && suppressionWrong.Count == 0 && dimsWrong.Count == 0 && sketchesEdited.Count == 0 && settingsChanged.Count == 0;
        var dropped = store.DropNewerThan(cp);

        var problems = new List<string>();
        if (leftOver.Count > 0) problems.Add($"could not delete {string.Join(", ", leftOver)}");
        if (missing.Count > 0) problems.Add($"deleted since the checkpoint: {string.Join(", ", missing)}");
        if (suppressionWrong.Count > 0) problems.Add($"suppression differs: {string.Join(", ", suppressionWrong)}");
        if (dimsWrong.Count > 0) problems.Add($"dimensions differ: {string.Join(", ", dimsWrong)}");
        if (sketchesEdited.Count > 0) problems.Add($"geometry was added to or removed from {string.Join(", ", sketchesEdited)} since the checkpoint, which rollback cannot undo");
        if (settingsChanged.Count > 0) problems.Add($"the settings of {string.Join(", ", settingsChanged)} (end conditions, direction or edges) were changed since the checkpoint, which rollback cannot undo; change them back with edit_extrude or edit_fillet_edges");
        if (materialRestored == false) problems.Add($"material could not be set back to '{cp.Material}'");
        string msg = $"Rolled back to '{cp.Name}'{(matches ? "" : " only partly")}: removed {deleted.Count} feature(s), restored {restoredDims.Count} dimension(s)"
                     + (matches ? "; the part matches the checkpoint." : $"; {string.Join("; ", problems)}.");
        if (errors.Count > 0) msg += $" Features in error: {ModelState.Describe(errors)}.";
        return (msg, (object?)new
        {
            checkpoint = cp.Name, matches_checkpoint = matches, closed_open_sketch = closedSketch,
            deleted, could_not_delete = failed, still_extra = leftOver,
            missing_since_checkpoint = missing,
            restored_dimensions = restoredDims, unsuppressed, suppressed = resuppressed,
            suppression_differs = suppressionWrong.Count > 0 ? suppressionWrong : null,
            dimensions_differ = dimsWrong.Count > 0 ? dimsWrong : null,
            sketches_edited = sketchesEdited.Count > 0 ? sketchesEdited : null,
            settings_changed = settingsChanged.Count > 0 ? settingsChanged : null,
            material_before_rollback = matNow.Length == 0 ? null : matNow,
            material_restored = materialRestored, material = cp.Material.Length == 0 ? null : cp.Material,
            features_in_error = errors.Count > 0 ? errors : null,
            feature_count = after.Count, discarded_newer_checkpoints = dropped,
        });
    }));

    [McpServerTool(Name = "delete_checkpoint"), Description("Forget a checkpoint saved for the active part. The model is not changed.")]
    public string Delete([Description("Name of the checkpoint to forget")] string name) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = ActivePart(sw, app);
        var (title, path) = DocKey((object)doc);
        return store.Remove(title, path, name.Trim())
            ? ($"Checkpoint '{name}' deleted.", (object?)null)
            : throw new SwException($"No checkpoint named '{name}' for {title}.");
    }));
}
