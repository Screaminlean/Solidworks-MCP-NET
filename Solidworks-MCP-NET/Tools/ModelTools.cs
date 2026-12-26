using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>Cheap ways to check what was built: numbers (model summary) and a picture (get_view).</summary>
[McpServerToolType]
public sealed class ModelTools(SolidWorksSession sw)
{
    // swStandardViews_e
    private static readonly Dictionary<string, (string Name, int Id)> Views = new(StringComparer.OrdinalIgnoreCase)
    {
        ["front"] = ("*Front", 1), ["back"] = ("*Back", 2), ["left"] = ("*Left", 3), ["right"] = ("*Right", 4),
        ["top"] = ("*Top", 5), ["bottom"] = ("*Bottom", 6), ["isometric"] = ("*Isometric", 7),
        ["trimetric"] = ("*Trimetric", 8), ["dimetric"] = ("*Dimetric", 9),
    };

    private static double[] D(object? o) => ((Array)o!).Cast<object>().Select(Convert.ToDouble).ToArray();

    [McpServerTool(Name = "get_model_summary"), Description(
        "One-call check of the active part: for each solid body its bounding box and size, volume, surface area, mass and centre of mass, " +
        "face and edge counts; plus the total volume, the feature count and any features in error. Far cheaper than get_view plus guessing. " +
        "Use it after building to compare volume and size with the drawing. Lengths use the unit given (default unit), volumes are unit cubed, mass is kg.")]
    public string Summary([Description("Length unit for the numbers. Defaults to the current default unit.")] string? unit = null)
        => Reply.Do(() => sw.Run(app =>
    {
        dynamic doc = sw.ActiveDoc(app);
        int type = (int)doc.Com("GetType")!;
        string title = doc.GetTitle();
        if (type != 1)
            return (type == 2 ? "Active document is an assembly: use check_assembly for its components, mates, interferences, volume and mass."
                : "Active document is not a part; no body summary.", (object?)new { title, type = type == 2 ? "Assembly" : "Drawing" });

        double k = Units.Meters(1, unit);
        double L(double v) => Math.Round(v / k, 3);
        double[] P(double[] p) => [L(p[0]), L(p[1]), L(p[2])];

        // features: count, and any that report an error code
        int features = 0;
        var inError = new List<object>();
        var notDefined = new List<object>();
        // every sketch, including those held as sub-features (a Hole Wizard's placement sketch)
        foreach (dynamic s in SketchConstraints.AllSketchFeatures(doc))
            try
            {
                string def = SketchConstraints.StatusName(SketchConstraints.Status(s.GetSpecificFeature2()));
                if (def != "fully_defined") notDefined.Add(new { name = (string)s.Name, definition = def });
            }
            catch { /* sketch status unavailable */ }
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            features++;
            try
            {
                int code = (int)f.GetErrorCode();
                if (code != 0) inError.Add(new { name = (string)f.Name, error_code = code });
            }
            catch { /* GetErrorCode is not available on every feature type */ }
        }

        var bodies = new List<object>();
        double totalVolume = 0;
        if (doc.GetBodies2(0, false) is object[] bs)   // swSolidBody
        {
            foreach (dynamic b in bs)
            {
                double[] box = D(b.GetBodyBox());
                double[] mp = D(b.GetMassProperties(1.0));   // [cx,cy,cz, volume, area, mass(density 1), moments...]
                totalVolume += mp[3];
                bodies.Add(new
                {
                    name = (string)b.Name,
                    bbox_min = P(box[..3]), bbox_max = P(box[3..]),
                    size = new[] { L(box[3] - box[0]), L(box[4] - box[1]), L(box[5] - box[2]) },
                    volume = Math.Round(mp[3] / (k * k * k), 3),
                    surface_area = Math.Round(mp[4] / (k * k), 3),
                    center_of_mass = P(mp[..3]),
                    face_count = (int)b.GetFaceCount(),
                    edge_count = (int)b.GetEdgeCount(),
                });
            }
        }

        // mass uses the part's assigned material (0 or tiny if none is set)
        object? mass = null;
        try { dynamic mpx = doc.Extension.CreateMassProperty(); mass = Math.Round((double)mpx.Mass, 6); } catch { }

        string? materialName = null;
        try
        {
            string db = "";
            string name = (string)doc.GetMaterialPropertyName2((string)doc.ConfigurationManager.ActiveConfiguration.Name, db);
            materialName = string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch { /* material name unavailable */ }

        var data = new
        {
            title, unit = Units.Label(unit),
            material = materialName,
            body_count = bodies.Count,
            total_volume = Math.Round(totalVolume / (k * k * k), 3),
            mass_kg = mass,
            feature_count = features,
            features_in_error = inError,
            sketches_not_fully_defined = notDefined,
            bodies,
        };
        return ($"{bodies.Count} body(ies), {features} feature(s), {inError.Count} in error. Lengths in {Units.Label(unit)}.", (object?)data);
    }));

    [McpServerTool(Name = "get_view"), Description(
        "Screenshot of the active model in SolidWorks as a PNG, from a standard view. Use it for a visual check once the model is built " +
        "(for example Top, then Isometric) and compare it with the drawing. For numeric checks use get_model_summary instead.")]
    public CallToolResult View(
        [Description("Isometric (default) | Front | Back | Left | Right | Top | Bottom | Trimetric | Dimetric")] string view_name = "Isometric",
        [Description("Image width in pixels, 200-2000 (default 900)")] int width = 900,
        [Description("Image height in pixels, 200-2000 (default 650)")] int height = 650)
    {
        string? tmp = null;
        try
        {
            if (!Views.TryGetValue(view_name.Trim(), out var view))
                return Error($"Unknown view '{view_name}'. Use {string.Join(", ", Views.Keys)}.");
            width = Math.Clamp(width, 200, 2000);
            height = Math.Clamp(height, 200, 2000);
            tmp = Path.Combine(Path.GetTempPath(), $"swmcp-view-{Guid.NewGuid():N}.bmp");

            string title = sw.Run(app =>
            {
                dynamic doc = sw.ActiveDoc(app);
                doc.ClearSelection2(true);   // a selected sketch/feature is drawn highlighted in the picture
                doc.ShowNamedView2(view.Name, view.Id);
                doc.ViewZoomtofit2();
                if (!(bool)doc.SaveBMP(tmp, width, height)) throw new SwException("SolidWorks could not capture the view.");
                return (string)doc.GetTitle();
            });

            using var bmp = SKBitmap.Decode(tmp) ?? throw new SwException("The captured view could not be read.");
            using var data = SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Png, 100);
            return new CallToolResult
            {
                Content =
                [
                    new TextContentBlock { Text = $"[SUCCESS] {title}, {view.Name.TrimStart('*')} view, {bmp.Width}x{bmp.Height}." },
                    new ImageContentBlock { Data = Encoding.ASCII.GetBytes(Convert.ToBase64String(data.ToArray())), MimeType = "image/png" },
                ],
            };
        }
        catch (SwException e) { return Error(Reply.Err(e.Message)); }
        catch (Exception e) { return Error(Reply.Err($"{e.GetType().Name}: {e.Message}")); }
        finally { if (tmp is not null) try { File.Delete(tmp); } catch { } }
    }

    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
