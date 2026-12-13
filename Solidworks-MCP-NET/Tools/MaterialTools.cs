using System.ComponentModel;
using System.Xml.Linq;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>Assign a material to a part. SolidWorks materials live in XML .sldmat databases next to the install.</summary>
[McpServerToolType]
public sealed class MaterialTools(SolidWorksSession sw)
{
    private const string DefaultDatabase = "solidworks materials.sldmat";

    private sealed record Entry(string Classification, string Name, string Database);

    /// <summary>Folder holding the standard material databases (lang\english\sldmaterials under the install).</summary>
    private static string MaterialsDir(dynamic app)
    {
        string exe = (string)app.GetExecutablePath();
        string dir = Directory.Exists(exe) ? exe : Path.GetDirectoryName(exe) ?? exe;
        foreach (var lang in new[] { "english", "English" })
        {
            string d = Path.Combine(dir, "lang", lang, "sldmaterials");
            if (Directory.Exists(d)) return d;
        }
        throw new SwException($"Could not find the SolidWorks material databases under '{dir}'.");
    }

    private static List<Entry> Read(string file)
    {
        var list = new List<Entry>();
        var doc = XDocument.Load(file);
        foreach (var m in doc.Descendants().Where(e => e.Name.LocalName == "material"))
        {
            string? name = (string?)m.Attribute("name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            string cls = (string?)m.Parent?.Attribute("name") ?? "";
            list.Add(new Entry(cls, name, file));
        }
        return list;
    }

    /// <summary>Databases to search: the one named (a path, or a file name in the install folder), else all standard ones with the default first.</summary>
    private static List<string> Databases(dynamic app, string? database)
    {
        string dir = MaterialsDir(app);
        if (!string.IsNullOrWhiteSpace(database))
        {
            string p = File.Exists(database) ? database : Path.Combine(dir, database);
            if (!File.Exists(p)) throw new SwException($"Material database '{database}' not found. Standard ones are in {dir}.");
            return [p];
        }
        return Directory.GetFiles(dir, "*.sldmat")
            .OrderBy(f => !Path.GetFileName(f).Equals(DefaultDatabase, StringComparison.OrdinalIgnoreCase)).ThenBy(f => f).ToList();
    }

    [McpServerTool(Name = "list_materials"), Description("List materials available in the SolidWorks material databases (name, class such as Steel or Aluminum Alloys, database file). Use filter (case-insensitive text matched against the name and class) to narrow it, then pass an exact name to set_material.")]
    public string List([Description("Text to match, e.g. 'aluminum', '6061', 'stainless'")] string? filter = null,
        [Description("Maximum results (default 50, max 300)")] int limit = 50,
        [Description("Optional .sldmat file name or full path; default searches all standard databases")] string? database = null)
        => Reply.Do(() => sw.Run(app =>
    {
        limit = Math.Clamp(limit, 1, 300);
        var all = Databases((object)app, database).SelectMany(Read);
        if (!string.IsNullOrWhiteSpace(filter))
            all = all.Where(e => e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || e.Classification.Contains(filter, StringComparison.OrdinalIgnoreCase));
        var found = all.ToList();
        var shown = found.Take(limit).Select(e => new { name = e.Name, @class = e.Classification, database = Path.GetFileName(e.Database) }).ToList();
        return ($"{found.Count} material(s) found" + (found.Count > shown.Count ? $", showing {shown.Count}" : "") + ".", (object?)new { total = found.Count, materials = shown });
    }));

    [McpServerTool(Name = "set_material"), Description("Assign a material to the active part (sets density, so mass in get_model_summary becomes meaningful, and the appearance). Use an exact name from list_materials, e.g. '6061 Alloy', '1060 Alloy', 'Plain Carbon Steel', 'AISI 304'. Parts only.")]
    public string Set([Description("Exact material name from list_materials")] string material,
        [Description("Optional .sldmat file name or full path; default searches all standard databases")] string? database = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 1) throw new SwException("set_material works on parts only. The active document is not a part.");
        if (string.IsNullOrWhiteSpace(material)) throw new SwException("Give a material name; use list_materials to find one.");

        var entries = Databases((object)app, database).SelectMany(Read).ToList();
        var hit = entries.FirstOrDefault(e => e.Name.Equals(material.Trim(), StringComparison.OrdinalIgnoreCase));
        if (hit is null)
        {
            string[] words = material.Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
            // Rank by how many of the typed words appear in the name or class, best first.
            int Score(Entry e) => words.Count(w => w.Length > 1 && (e.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || e.Classification.Contains(w, StringComparison.OrdinalIgnoreCase)));
            var close = entries.Select(e => (e.Name, Score: Score(e))).Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score).Select(x => x.Name).Distinct().Take(12).ToList();
            throw new SwException($"No material named '{material}'." + (close.Count > 0 ? $" Close matches: {string.Join("; ", close)}. Use list_materials to search." : " Use list_materials to search."));
        }

        string config = (string)doc.ConfigurationManager.ActiveConfiguration.Name;
        doc.SetMaterialPropertyName2(config, hit.Database, hit.Name);
        // Rebuild so the density change reaches the mass properties.
        doc.ForceRebuild3(false);

        object? mass = null;
        try { dynamic mp = doc.Extension.CreateMassProperty(); mass = Math.Round((double)mp.Mass, 6); } catch { /* mass unavailable */ }
        return ($"Material set to {hit.Name}.", (object?)new { material = hit.Name, @class = hit.Classification, database = Path.GetFileName(hit.Database), configuration = config, mass_kg = mass });
    }));
}
