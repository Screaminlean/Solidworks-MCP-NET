using System.ComponentModel;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Checkpoints and rollback for multi-step work on a part. SolidWorks' own undo (EditUndo2) is not used: its depth is a
/// user setting, API calls do not map one-to-one onto undo steps, and the stack cannot be inspected, so it is impossible
/// to know what an undo reverted. A checkpoint instead records which features exist (by feature ID) and the material;
/// rollback deletes every feature that is not in that record, newest first, then re-reads the tree to prove the result.
/// </summary>
[McpServerToolType]
public sealed class CheckpointTools(SolidWorksSession sw, CheckpointStore store)
{
    private const int DeleteAbsorbed = 1;   // swDeleteSelectionOptions_e.swDelete_Absorbed: an extrude takes its sketch with it

    private sealed record Feat(int Id, string Name, string Type, dynamic Feature);

    private static List<Feat> Features(dynamic doc)
    {
        var list = new List<Feat>();
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
            list.Add(new Feat((int)f.GetID(), (string)f.Name, (string)f.GetTypeName2(), f));
        return list;
    }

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

    [McpServerTool(Name = "create_checkpoint"), Description(
        "Record the active part's current state (its features and material) under a name, so rollback_to_checkpoint can return to it " +
        "if later steps go wrong. Take one before a multi-step change (sketch, extrude, cut, fillet...). Close the sketch first: edits inside " +
        "an open sketch cannot be rolled back. Reusing a name replaces that checkpoint. Checkpoints are kept in memory until the server stops.")]
    public string Create([Description("Checkpoint name, e.g. 'before-holes'")] string name = "checkpoint") => Reply.Do(() => sw.Run(app =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new SwException("Give the checkpoint a name.");
        dynamic doc = ActivePart(sw, app);
        if (doc.SketchManager.ActiveSketch is not null)
            throw new SwException("A sketch is open. Close it (close_sketch) or finish the feature first: a checkpoint inside an open sketch could not undo edits to that sketch.");
        var (title, path) = DocKey((object)doc);
        var feats = Features((object)doc);
        var (config, material, db) = Material((object)doc);
        var cp = new Checkpoint(name.Trim(), title, path, DateTime.Now, store.NextSequence(),
            feats.Select(f => f.Id).ToList(), feats.Select(f => f.Name).ToList(), config, material, db);
        store.Save(cp);
        return ($"Checkpoint '{cp.Name}' saved for {title}: {feats.Count} feature(s).", (object?)new
        {
            checkpoint = cp.Name, document = title, feature_count = feats.Count,
            last_feature = feats.Count == 0 ? null : feats[^1].Name,
            material = material.Length == 0 ? null : material,
        });
    }));

    [McpServerTool(Name = "list_checkpoints"), Description("List the checkpoints saved for the active part, oldest first, with how many features each recorded and how many features have been added since.")]
    public string List() => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = ActivePart(sw, app);
        var (title, path) = DocKey((object)doc);
        var current = Features((object)doc).Select(f => f.Id).ToHashSet();
        var list = store.ForDoc(title, path).Select(c => new
        {
            name = c.Name, created = c.Created.ToString("HH:mm:ss"), feature_count = c.FeatureIds.Count,
            features_added_since = current.Count(id => !c.FeatureIds.Contains(id)),
            material = c.Material.Length == 0 ? null : c.Material,
        }).ToList();
        return ($"{list.Count} checkpoint(s) for {title}.", (object?)new { document = title, checkpoints = list });
    }));

    [McpServerTool(Name = "rollback_to_checkpoint"), Description(
        "Return the active part to a checkpoint from create_checkpoint: closes any open sketch, deletes every feature added since the checkpoint " +
        "(newest first, sketches included), restores the material, rebuilds, then re-reads the feature tree and reports whether it matches. " +
        "It cannot restore changes made to features that already existed at the checkpoint, or features the checkpoint had that were deleted since. " +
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

        // Verify against the tree as SolidWorks now reports it.
        var after = Features((object)doc);
        var afterIds = after.Select(f => f.Id).ToHashSet();
        var leftOver = after.Where(f => !keep.Contains(f.Id)).Select(f => f.Name).ToList();
        var missing = cp.FeatureIds.Select((id, i) => (id, name: cp.FeatureNames[i])).Where(x => !afterIds.Contains(x.id)).Select(x => x.name).ToList();
        bool matches = leftOver.Count == 0 && missing.Count == 0 && materialRestored != false;
        var dropped = store.DropNewerThan(cp);

        string msg = matches
            ? $"Rolled back to '{cp.Name}': removed {deleted.Count} feature(s); the feature tree matches the checkpoint."
            : $"Rolled back to '{cp.Name}' only partly: removed {deleted.Count} feature(s); see could_not_delete, missing_since_checkpoint and material_restored.";
        return (msg, (object?)new
        {
            checkpoint = cp.Name, matches_checkpoint = matches, closed_open_sketch = closedSketch,
            deleted, could_not_delete = failed, still_extra = leftOver,
            missing_since_checkpoint = missing,
            material_before_rollback = matNow.Length == 0 ? null : matNow,
            material_restored = materialRestored, material = cp.Material.Length == 0 ? null : cp.Material,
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
