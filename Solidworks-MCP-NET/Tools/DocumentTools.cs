using System.ComponentModel;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

[McpServerToolType]
public sealed class DocumentTools(SolidWorksSession sw)
{
    private static readonly Dictionary<int, string> TypeNames = new() { [0] = "None", [1] = "Part", [2] = "Assembly", [3] = "Drawing" };

    [McpServerTool(Name = "connect_solidworks"), Description(
        "Connect to SolidWorks. Launches if not running. Reports SolidWorks' memory, thread and handle use, with a warning to save " +
        "and restart SolidWorks when it is high: pass that warning on to the user.")]
    public string Connect() => Reply.Do(() =>
    {
        sw.Connect();
        var (usage, warning) = SolidWorksResources.Check();
        return ($"Connected to SolidWorks (revision {sw.Revision()}).{(warning is null ? "" : " Warning: " + warning)}",
            (object?)new { resources = usage, warning });
    });

    [McpServerTool(Name = "get_solidworks_info"), Description(
        "Get SolidWorks installation information, and how much memory, threads and handles a running SolidWorks uses, with a " +
        "warning to save and restart it when that is high (SolidWorks keeps resources from every document window it has shown).")]
    public string Info() => Reply.Do(() =>
    {
        var type = Type.GetTypeFromProgID("SldWorks.Application");
        if (type is null) throw new SwException("SolidWorks not found (COM class not registered).");
        var exe = (Microsoft.Win32.Registry.ClassesRoot
            .OpenSubKey(@"SldWorks.Application\CLSID")?.GetValue(null) as string) is { } clsid
            ? Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\LocalServer32")?.GetValue(null) as string
            : null;
        var (usage, warning) = SolidWorksResources.Check();
        return ($"SolidWorks is installed{(usage is null ? " (not running)" : "")}.{(warning is null ? "" : " Warning: " + warning)}",
            new { exe_path = exe, clsid = type.GUID.ToString(), running = usage is not null, resources = usage, warning });
    });

    [McpServerTool(Name = "create_new_part"), Description("Create a new part document.")]
    public string NewPart() => NewDoc("Part.prtdot", "part");

    [McpServerTool(Name = "create_new_assembly"), Description("Create a new assembly document.")]
    public string NewAssembly() => NewDoc("Assembly.asmdot", "assembly");

    private string NewDoc(string templateName, string kind) => Reply.Do(() => sw.Run(app =>
    {
        string template = FindTemplate(app, templateName);
        dynamic? doc = app.NewDocument(template, 0, 0.0, 0.0);
        if (doc is null) throw new SwException($"SolidWorks failed to create a new {kind} (template: '{template}').");
        doc.ShowNamedView2("*Isometric", 7);
        doc.ViewZoomtofit2();
        return ($"Created new {kind}: {(string)doc.GetTitle()}", (object?)null);
    }));

    /// <summary>Asks SolidWorks for its configured template, falling back to its default search paths.</summary>
    private static string FindTemplate(dynamic app, string templateName)
    {
        // swUserPreferenceStringValue_e: 8 = DefaultTemplatePart, 9 = DefaultTemplateAssembly, 10 = DefaultTemplateDrawing
        int pref = templateName.EndsWith(".prtdot") ? 8 : templateName.EndsWith(".asmdot") ? 9 : 10;
        try
        {
            string configured = (string)app.GetUserPreferenceStringValue(pref);
            if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;
        }
        catch { /* fall through */ }

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string root = Path.Combine(programData, "SOLIDWORKS");
        if (Directory.Exists(root))
        {
            foreach (var dir in Directory.GetDirectories(root, "SOLIDWORKS 20*").OrderDescending())
            {
                string tdir = Path.Combine(dir, "templates");
                if (!Directory.Exists(tdir)) continue;
                var hit = Directory.EnumerateFiles(tdir, templateName, SearchOption.AllDirectories).FirstOrDefault();
                if (hit is not null) return hit;
            }
        }
        return ""; // let SolidWorks use its default
    }

    private const int AlreadyOpen = 128;   // swFileLoadWarning_AlreadyOpen

    [McpServerTool(Name = "open_document"), Description(
        "Open an existing SolidWorks document and make it the active one. A document that is already open " +
        "(for example a part placed in an open assembly) is brought to the front instead. The reply names the active document.")]
    public string Open([Description("Full path to a .sldprt, .sldasm or .slddrw file")] string filepath) => Reply.Do(() => sw.Run(app =>
    {
        if (!File.Exists(filepath)) throw new SwException($"File not found: {filepath}");
        filepath = Path.GetFullPath(filepath);
        int type = Path.GetExtension(filepath).ToLowerInvariant() switch { ".sldasm" => 2, ".slddrw" => 3, _ => 1 };
        int errors = 0, warnings = 0;
        dynamic? doc = app.OpenDoc6(filepath, type, 0, "", ref errors, ref warnings);
        if (doc is null || errors != 0) throw new SwException($"Failed to open '{filepath}' (errors={errors}, warnings={warnings}).");
        string title = doc.GetTitle();
        bool alreadyOpen = (warnings & AlreadyOpen) != 0;

        // OpenDoc6 on a document that is already loaded returns it but leaves the current document active (issue #17)
        if (!IsActive(app, filepath))
        {
            int err = 0;
            app.ActivateDoc3(title, false, 2, ref err);   // 2 = swDontRebuildActiveDoc
            if (!IsActive(app, filepath))
            {
                dynamic? active = app.ActiveDoc;
                throw new SwException($"'{title}' is open but SolidWorks did not make it the active document (error {err}); " +
                    $"the active document is still {(active is null ? "none" : (string)active.GetTitle())}.");
            }
        }
        return ($"{(alreadyOpen ? "Activated" : "Opened")} {title}; it is the active document.",
            (object?)new { type = TypeNames[type], active_document = title, already_open = alreadyOpen, warnings });
    }));

    private static bool IsActive(dynamic app, string path)
    {
        dynamic? active = app.ActiveDoc;
        if (active is null) return false;
        string p = active.GetPathName();   // empty for a document never saved
        return p.Length > 0 && string.Equals(Path.GetFullPath(p), path, StringComparison.OrdinalIgnoreCase);
    }

    [McpServerTool(Name = "save_document"), Description("Save the active document.")]
    public string Save([Description("Optional path to save as; omit to save in place")] string? filepath = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        if (!string.IsNullOrEmpty(filepath))
        {
            filepath = Path.GetFullPath(filepath);
            Directory.CreateDirectory(Path.GetDirectoryName(filepath)!);
            int errors = 0, warnings = 0;
            bool ok = (bool)doc.Extension.SaveAs(filepath, 0, 1, new System.Runtime.InteropServices.DispatchWrapper(null), ref errors, ref warnings); // options 1 = silent
            if (!ok || errors != 0) throw new SwException($"SaveAs failed (errors={errors}).");
            return ($"Saved to {filepath}", (object?)null);
        }
        int e2 = 0, w2 = 0;
        bool saved = (bool)doc.Save3(1, ref e2, ref w2); // 1 = swSaveAsOptions_Silent
        if (!saved || e2 != 0) throw new SwException($"Save failed (errors={e2}).");
        return ("Saved document.", (object?)null);
    }));

    [McpServerTool(Name = "close_document"), Description("Close the active document.")]
    public string Close([Description("Save before closing")] bool save = false) => Reply.Do(() => sw.Run(app =>
    {
        dynamic? doc = app.ActiveDoc;
        if (doc is null) return ("No document to close.", (object?)null);
        string title = doc.GetTitle();
        if (save) { int e = 0, w = 0; doc.Save3(1, ref e, ref w); }
        app.CloseDoc(title);
        return ($"Closed {title}", (object?)null);
    }));

    [McpServerTool(Name = "get_document_info"), Description("Get information about the active document.")]
    public string DocInfo() => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        int type = (int)doc.Com("GetType")!;
        return ("Active document info.", (object?)new
        {
            title = (string)doc.GetTitle(),
            path = (string)doc.GetPathName(),
            type = TypeNames.GetValueOrDefault(type, type.ToString()),
        });
    }));

    [McpServerTool(Name = "list_open_documents"), Description("List all open documents.")]
    public string ListOpen() => Reply.Do(() => sw.Run(app =>
    {
        var docs = new List<object>();
        dynamic? d = app.GetFirstDocument();
        while (d is not null)
        {
            int type = (int)d.Com("GetType")!;
            docs.Add(new { title = (string)d.GetTitle(), type = TypeNames.GetValueOrDefault(type, type.ToString()) });
            d = d.GetNext();
        }
        return ($"{docs.Count} open document(s).", (object?)new { count = docs.Count, documents = docs });
    }));

    [McpServerTool(Name = "set_units"), Description("Set default unit for dimensions (mm, inch, m, cm, ft).")]
    public string SetUnits([Description("mm | inch | m | cm | ft")] string unit) => Reply.Do(() =>
    {
        Units.SetDefault(unit);
        return ($"Default unit set to {unit}.", null);
    });
}
