using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Server;

namespace Solidworks_MCP_NET.Prompts;

/// <summary>
/// The <c>modeling_strategy</c> MCP prompt. Its text is plugin/skills/solidworks-modeling/SKILL.md, embedded into the
/// exe at build time (see the csproj), so the plugin skill and the server prompt can never drift apart.
/// </summary>
[McpServerPromptType]
public static class ModelingPrompt
{
    /// <summary>Short pointer sent to every client in the MCP initialize reply.</summary>
    public const string Instructions =
        "SolidWorks modeling tools. Call get_prompt modeling_strategy for the full workflow. Key rules: never guess " +
        "model-space coordinates (use get_geometry points: axis orientation depends on the template); draw the whole " +
        "profile in one sketch with draw_shapes, which also dimensions and constrains it; every sketch must report " +
        "fully_defined (check_sketches) before you finish; assign the named material with list_materials then set_material; verify with get_model_summary and one get_view; to rebuild from a DXF use read_dxf / dxf_to_sketch, from a PDF " +
        "drawing use read_pdf with the absolute file path and zoom into regions to read dimensions; a part bent or folded from " +
        "sheet (bracket, enclosure, cover, channel, flat pattern, gauge) is built with the sheet_metal_* tools, never extrude plus " +
        "shell, after asking for the material, thickness, bend radius and K-factor; in an assembly, place saved parts with " +
        "insert_component and add_mate on faces from get_component_faces until each is fully_defined, then check_assembly.";

    private static readonly Lazy<string> Guide = new(Load);

    [McpServerPrompt(Name = "modeling_strategy"), Description("Recommended workflow for building and checking SolidWorks models with these tools, including rebuilding a part from a PDF drawing.")]
    public static string ModelingStrategy() => Guide.Value;

    private static string Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("modeling-guide.md")
            ?? throw new InvalidOperationException("The embedded modeling guide is missing from the exe.");
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd().Replace("\r\n", "\n");
        // drop the YAML front matter (--- ... ---) that Claude plugins need but a prompt does not
        if (text.StartsWith("---\n") && text.IndexOf("\n---\n", 4, StringComparison.Ordinal) is var end and > 0)
            text = text[(end + 5)..];
        return text.Trim();
    }
}
