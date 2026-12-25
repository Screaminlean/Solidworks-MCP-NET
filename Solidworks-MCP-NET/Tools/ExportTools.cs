using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// 3D export to STEP and STL through IModelDocExtension.SaveAs (the file extension picks the translator). The translator
/// options are SolidWorks user preferences, so they are set for the export and put back afterwards. The written file is
/// read back and checked against the model.
/// </summary>
[McpServerToolType]
public sealed partial class ExportTools(SolidWorksSession sw)
{
    // swUserPreferenceIntegerValue_e / swUserPreferenceToggle_e / swUserPreferenceDoubleValue_e (read from swconst, SolidWorks 2026)
    private const int StepAP = 75, StlQuality = 78, StlUnits = 211;
    private const int StlBinary = 69, StlShowInfo = 70, StlDontTranslate = 71, StlOneFile = 72, StlPreview = 191;
    private const int StlDeviation = 2, StlAngle = 3;
    private const int SaveSilentCopy = 1 | 2;   // swSaveAsOptions_Silent | swSaveAsOptions_Copy: export, the document keeps its own path

    private static readonly Dictionary<string, int> Schemas = new(StringComparer.OrdinalIgnoreCase) { ["AP203"] = 203, ["AP214"] = 214, ["AP242"] = 242 };
    private static readonly Dictionary<string, int> StlUnitIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mm"] = 0, ["cm"] = 1, ["m"] = 2, ["inch"] = 3, ["in"] = 3, ["inches"] = 3, ["ft"] = 4, ["feet"] = 4,
    };

    /// <summary>Sets SolidWorks user preferences and restores every changed one on dispose.</summary>
    private sealed class Preferences(object appObj) : IDisposable
    {
        private readonly dynamic app = appObj;
        private readonly List<Action> _restore = [];

        public void Int(int id, int value)
        {
            int old = (int)app.GetUserPreferenceIntegerValue(id);
            if (old == value) return;
            app.SetUserPreferenceIntegerValue(id, value);
            _restore.Add(() => app.SetUserPreferenceIntegerValue(id, old));
        }

        public void Toggle(int id, bool value)
        {
            bool old = (bool)app.GetUserPreferenceToggle(id);
            if (old == value) return;
            app.SetUserPreferenceToggle(id, value);
            _restore.Add(() => app.SetUserPreferenceToggle(id, old));
        }

        public void Double(int id, double value)
        {
            KeepDouble(id);
            app.SetUserPreferenceDoubleValue(id, value);
        }

        /// <summary>Records a value to restore without changing it: SolidWorks rewrites some settings as a side effect of others.</summary>
        public void KeepDouble(int id)
        {
            double old = (double)app.GetUserPreferenceDoubleValue(id);
            _restore.Add(() => app.SetUserPreferenceDoubleValue(id, old));
        }

        public void KeepInt(int id)
        {
            int old = (int)app.GetUserPreferenceIntegerValue(id);
            _restore.Add(() => app.SetUserPreferenceIntegerValue(id, old));
        }

        public int ReadInt(int id) => (int)app.GetUserPreferenceIntegerValue(id);

        public void Dispose()
        {
            for (int i = _restore.Count - 1; i >= 0; i--)
                try { _restore[i](); } catch { /* best effort: one failed restore must not block the others */ }
        }
    }

    [McpServerTool(Name = "export_model"), Description(
        "Export the active part or assembly as a 3D model: STEP (.step or .stp) for CAD exchange, or STL (.stl) for 3D printing. " +
        "The format comes from the file extension. STL keeps the model's own coordinates (it is not moved to positive space) and an assembly is written as one STL file. " +
        "Your SolidWorks export settings are restored afterwards. The file is read back: STEP reports its schema, unit and solid count; " +
        "STL reports its triangle count and bounding box, compared with the model's. Never overwrites an existing file unless overwrite=true. Give an explicit absolute path.")]
    public string Export(
        [Description("Absolute output path ending in .step, .stp or .stl")] string filepath,
        [Description("STEP schema: AP214 (default; keeps colours) or AP203. AP242 is accepted but SolidWorks 2026 writes AP203 for it, which the check rejects.")] string step_schema = "AP214",
        [Description("STL: binary (default true; smaller) or ASCII")] bool stl_binary = true,
        [Description("STL mesh quality: fine (default) or coarse. Ignored when stl_deviation is given.")] string stl_quality = "fine",
        [Description("STL: optional maximum chord deviation, in unit; gives a custom mesh")] double? stl_deviation = null,
        [Description("STL: angle tolerance in degrees for a custom mesh (default 10, used with stl_deviation)")] double stl_angle = 10,
        [Description("Length unit for the STL file and stl_deviation (mm, cm, m, inch, ft). Defaults to the current default unit. STEP uses the document's units.")] string? unit = null,
        [Description("Replace the file if it already exists (default false)")] bool overwrite = false)
        => Reply.Do(() => sw.Run(app =>
    {
        if (string.IsNullOrWhiteSpace(filepath) || !Path.IsPathRooted(filepath)) throw new SwException("Give an absolute output path ending in .step, .stp or .stl.");
        string ext = Path.GetExtension(filepath).ToLowerInvariant();
        bool stl = ext == ".stl";
        if (!stl && ext is not ".step" and not ".stp") throw new SwException("The output file must end in .step, .stp or .stl.");
        string? dir = Path.GetDirectoryName(filepath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) throw new SwException($"Folder not found: {dir}");
        if (File.Exists(filepath) && !overwrite) throw new SwException($"{Path.GetFileName(filepath)} already exists. Choose another name or pass overwrite=true.");

        dynamic doc = sw.ActiveDoc(app);
        int type = (int)doc.Com("GetType")!;
        if (type is not (1 or 2)) throw new SwException("export_model works on a part or an assembly. For a drawing or a flat outline use export_dxf.");
        if (doc.SketchManager.ActiveSketch is not null) doc.SketchManager.InsertSketch(true);   // an open sketch is not part of the solid

        string unitName = Units.Label(unit);
        if (stl && !StlUnitIds.ContainsKey(unitName)) throw new SwException($"Unknown unit '{unitName}'. Use mm, cm, m, inch or ft.");
        int schema = 0;
        if (!stl && !Schemas.TryGetValue(step_schema.Trim(), out schema)) throw new SwException($"Unknown STEP schema '{step_schema}'. Use AP214, AP203 or AP242.");
        string quality = stl_quality.Trim().ToLowerInvariant();
        if (stl && stl_deviation is null && quality is not ("fine" or "coarse")) throw new SwException("stl_quality must be fine or coarse (or give stl_deviation for a custom mesh).");
        if (stl_deviation is <= 0) throw new SwException("stl_deviation must be greater than 0.");

        string pathBefore = (string?)doc.GetPathName() ?? "";
        if (overwrite && File.Exists(filepath)) File.Delete(filepath);   // so a failed export cannot leave the old file looking like a new one

        int errors = 0, warnings = 0;
        bool ok;
        string? schemaSet = null;
        using (var prefs = new Preferences((object)app))
        {
            if (stl)
            {
                prefs.Toggle(StlShowInfo, false);       // the info dialog would block the server
                prefs.Toggle(StlPreview, false);
                prefs.Toggle(StlDontTranslate, true);   // keep model coordinates
                prefs.Toggle(StlOneFile, true);         // assembly: one file, not one per component
                prefs.Toggle(StlBinary, stl_binary);
                prefs.Int(StlUnits, StlUnitIds[unitName]);
                // Setting the quality makes SolidWorks rewrite the deviation and angle, and setting those can change the quality.
                // Restores run in reverse order: quality, then angle and deviation, then quality once more (recorded first) as the last step.
                prefs.KeepInt(StlQuality);
                prefs.KeepDouble(StlDeviation);
                prefs.KeepDouble(StlAngle);
                prefs.KeepInt(StlQuality);
                if (stl_deviation is double dev)
                {
                    prefs.Int(StlQuality, 3);           // swSTLQuality_Custom
                    prefs.Double(StlDeviation, Units.Meters(dev, unit));
                    prefs.Double(StlAngle, stl_angle * Math.PI / 180);
                }
                else prefs.Int(StlQuality, quality == "coarse" ? 1 : 2);
            }
            else
            {
                prefs.Int(StepAP, schema);
                int now = prefs.ReadInt(StepAP);
                if (now != schema) throw new SwException($"This SolidWorks did not accept STEP {step_schema} (schema setting is {now}). Try AP214 or AP203.");
                schemaSet = $"AP{schema}";
            }
            // With anything selected (even the feature just created) SolidWorks exports only the selection.
            doc.ClearSelection2(true);
            ok = (bool)doc.Extension.SaveAs(filepath, 0, SaveSilentCopy, new DispatchWrapper(null), ref errors, ref warnings);
        }

        string pathAfter = (string?)doc.GetPathName() ?? "";
        if (!ok || errors != 0 || !File.Exists(filepath))
            throw new SwException($"SolidWorks did not export the model (errors {errors}, warnings {warnings}). Check the model has a solid body and rebuilds without errors.");

        var file = new FileInfo(filepath);
        var (check, problem) = stl ? CheckStl(filepath, (object)doc, type, unit) : CheckStep(filepath, schema);
        if (problem is not null)
        {
            // A file that is not what was asked for must not look like a finished export.
            try { File.Delete(filepath); } catch { /* reported below */ }
            throw new SwException($"The exported file failed its check and was deleted: {problem}");
        }
        return ($"Exported {(string)doc.GetTitle()} to {file.Name} ({file.Length / 1024.0:F1} KB).", (object?)new
        {
            path = file.FullName, format = stl ? "STL" : "STEP", size_bytes = file.Length,
            step_schema_requested = schemaSet, warnings,
            document_path_unchanged = string.Equals(pathBefore, pathAfter, StringComparison.OrdinalIgnoreCase),
            check,
        });
    }));

    // ---------- read-back checks ----------

    [GeneratedRegex(@"FILE_SCHEMA\s*\(\s*\(\s*'([^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex FileSchema();

    [GeneratedRegex(@"LENGTH_UNIT\s*\(\s*\)\s*NAMED_UNIT\s*\(\s*\*\s*\)\s*SI_UNIT\s*\(\s*([.A-Z$]+)\s*,\s*\.METRE\.\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex SiLength();

    /// <summary>FILE_SCHEMA names each AP writes. SolidWorks 2026 accepted swStepAP = 242 but still wrote AP203, hence the check.</summary>
    private static bool SchemaIs(int ap, string? fileSchema) => fileSchema?.ToUpperInvariant() switch
    {
        null => false,
        var s when ap == 203 => s.StartsWith("CONFIG_CONTROL_DESIGN") || s.StartsWith("AP203"),
        var s when ap == 214 => s.StartsWith("AUTOMOTIVE_DESIGN") || s.StartsWith("AP214"),
        var s when ap == 242 => s.StartsWith("AP242"),
        _ => false,
    };

    private static (object Data, string? Problem) CheckStep(string path, int ap)
    {
        string text = File.ReadAllText(path, Encoding.Latin1);
        if (!text.StartsWith("ISO-10303-21", StringComparison.Ordinal)) return (new { valid_step = false }, "the file does not start with ISO-10303-21.");
        string? schema = FileSchema().Match(text) is { Success: true } m ? m.Groups[1].Value : null;
        int Count(string entity) => Regex.Matches(text, $@"=\s*{entity}\s*\(", RegexOptions.IgnoreCase).Count;
        string? unit = SiLength().Match(text) is { Success: true } u
            ? u.Groups[1].Value.ToUpperInvariant() switch { ".MILLI." => "mm", ".CENTI." => "cm", "$" => "m", var p => p.Trim('.').ToLowerInvariant() + "metre" }
            : Regex.IsMatch(text, @"CONVERSION_BASED_UNIT\s*\(\s*'INCH'", RegexOptions.IgnoreCase) ? "inch"
            : Regex.IsMatch(text, @"CONVERSION_BASED_UNIT\s*\(\s*'(FOOT|FEET)'", RegexOptions.IgnoreCase) ? "ft" : null;
        int solids = Count("MANIFOLD_SOLID_BREP");
        bool ends = text.TrimEnd().EndsWith("END-ISO-10303-21;", StringComparison.Ordinal);
        var data = new
        {
            valid_step = true, file_schema = schema, schema_matches_request = SchemaIs(ap, schema), length_unit = unit,
            solids, faces = Count("ADVANCED_FACE"), ends_correctly = ends,
            note = "STEP faces can outnumber the model's: SolidWorks splits periodic faces such as a full hole cylinder in two.",
        };
        string? problem = !SchemaIs(ap, schema) ? $"AP{ap} was requested but SolidWorks wrote '{schema}'. This SolidWorks does not export AP{ap}; use AP214 or AP203."
            : solids == 0 ? "the STEP file contains no solid (MANIFOLD_SOLID_BREP)."
            : !ends ? "the STEP file is truncated (no END-ISO-10303-21;)."
            : null;
        return (data, problem);
    }

    private static (object Data, string? Problem) CheckStl(string path, object doc, int type, string? unit)
    {
        var (triangles, min, max, binary) = ReadStl(path);
        double k = Units.Meters(1, unit);
        double R(double v) => Math.Round(v, 3);
        object? model = null;
        bool? matches = null;
        double[]? box = ModelBox(doc, type);
        if (box is not null && triangles > 0)
        {
            double[] mMin = [box[0] / k, box[1] / k, box[2] / k], mMax = [box[3] / k, box[4] / k, box[5] / k];
            // A mesh lies on or inside the true surface, so allow the chord deviation plus 1% of the size.
            double size = Enumerable.Range(0, 3).Max(i => mMax[i] - mMin[i]);
            double tol = Math.Max(0.01 * size, 0.5e-3 / k);
            matches = Enumerable.Range(0, 3).All(i => Math.Abs(mMin[i] - min[i]) <= tol && Math.Abs(mMax[i] - max[i]) <= tol);
            model = new { min = mMin.Select(R), max = mMax.Select(R) };
        }
        var data = new
        {
            encoding = binary ? "binary" : "ascii", triangles,
            file_bbox = triangles == 0 ? null : new { min = min.Select(R), max = max.Select(R) },
            model_bbox = model, bbox_matches_model = matches, unit = Units.Label(unit),
        };
        string? problem = triangles == 0 ? "the STL file has no triangles."
            : matches == false ? "the STL's bounding box does not match the model's, so it does not cover the whole model."
            : null;
        return (data, problem);
    }

    /// <summary>Bounding box in metres: the union of the solid bodies for a part, IAssemblyDoc.GetBox for an assembly.</summary>
    private static double[]? ModelBox(object docObj, int type)
    {
        dynamic doc = docObj;
        try
        {
            if (type == 2) return ((Array)doc.GetBox(0)).Cast<object>().Select(Convert.ToDouble).ToArray();
            if (doc.GetBodies2(0, false) is not object[] bodies || bodies.Length == 0) return null;
            double[] u = [double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue];
            foreach (dynamic b in bodies)
            {
                double[] bb = ((Array)b.GetBodyBox()).Cast<object>().Select(Convert.ToDouble).ToArray();
                for (int i = 0; i < 3; i++) { u[i] = Math.Min(u[i], bb[i]); u[i + 3] = Math.Max(u[i + 3], bb[i + 3]); }
            }
            return u;
        }
        catch { return null; }
    }

    private static (int Triangles, double[] Min, double[] Max, bool Binary) ReadStl(string path)
    {
        double[] min = [double.MaxValue, double.MaxValue, double.MaxValue], max = [double.MinValue, double.MinValue, double.MinValue];
        void Add(double x, double y, double z)
        {
            double[] p = [x, y, z];
            for (int i = 0; i < 3; i++) { min[i] = Math.Min(min[i], p[i]); max[i] = Math.Max(max[i], p[i]); }
        }

        byte[] data = File.ReadAllBytes(path);
        // Binary STL: 80-byte header, uint32 count, then 50 bytes per triangle. Check the size, not the header text:
        // binary headers may also begin with "solid".
        if (data.Length >= 84)
        {
            uint n = BitConverter.ToUInt32(data, 80);
            if (84 + 50L * n == data.Length)
            {
                for (int t = 0; t < n; t++)
                {
                    int o = 84 + 50 * t + 12;   // skip the normal
                    for (int v = 0; v < 3; v++, o += 12)
                        Add(BitConverter.ToSingle(data, o), BitConverter.ToSingle(data, o + 4), BitConverter.ToSingle(data, o + 8));
                }
                return ((int)n, min, max, true);
            }
        }

        int facets = 0;
        foreach (string raw in Encoding.ASCII.GetString(data).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("facet", StringComparison.OrdinalIgnoreCase)) facets++;
            else if (line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4)
                    Add(double.Parse(parts[1], CultureInfo.InvariantCulture), double.Parse(parts[2], CultureInfo.InvariantCulture), double.Parse(parts[3], CultureInfo.InvariantCulture));
            }
        }
        return (facets, min, max, false);
    }
}
