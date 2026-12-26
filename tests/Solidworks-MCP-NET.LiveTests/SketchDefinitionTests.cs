using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Solidworks_MCP_NET.LiveTests;

// GitHub issue #15 (README step 24)
[Collection(SolidWorksCollection.Name)]
public class SketchDefinitionTests(LiveServer sw)
{
    // a stepped revolve profile: disc 45 x 12 from r = 8, a boss up to y = 24 from r = 8 to 16, and an axis
    private static readonly object[] SteppedProfile =
    [
        new { type = "centerline", x1 = 0, y1 = 0, x2 = 0, y2 = 24 },
        new { type = "line", x1 = 8, y1 = 0, x2 = 45, y2 = 0 },
        new { type = "line", x1 = 45, y1 = 0, x2 = 45, y2 = 12 },
        new { type = "line", x1 = 45, y1 = 12, x2 = 16, y2 = 12 },
        new { type = "line", x1 = 16, y1 = 12, x2 = 16, y2 = 24 },
        new { type = "line", x1 = 16, y1 = 24, x2 = 8, y2 = 24 },
        new { type = "line", x1 = 8, y1 = 24, x2 = 8, y2 = 0 },
    ];

    [LiveFact]
    public async Task Steps_of_the_same_height_each_get_a_dimension_instead_of_an_equal_relation()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Front" });
        var d = await sw.Ok("draw_shapes", new { shapes = SteppedProfile });
        Assert.Equal("fully_defined", d.GetProperty("definition").GetProperty("sketch_definition").GetString());

        // the 12 high disc and the boss up to 24 must both be dimensioned: before the fix one 12 dimension and an equal
        // relation between the two 12 mm steps held the height
        var dims = (await sw.Ok("list_dimensions")).GetProperty("dimensions").EnumerateArray()
            .Where(x => x.GetProperty("kind").GetString() is "vertical" or "linear").Select(x => x.GetProperty("value").GetDouble()).ToList();
        Assert.True(dims.Count >= 2, $"vertical dimensions: {string.Join(", ", dims)}");

        // the open sketch is redrawn in its real colours (a temporary point is added and deleted for that)
        await SaveView("issue15-open-sketch.png");
        await sw.Ok("close_sketch");
        var check = await sw.Ok("check_sketches");
        Assert.Equal(0, check.GetProperty("not_fully_defined").GetInt32());
        var edit = await sw.Ok("edit_sketch", new { sketch = "Sketch1" });
        Assert.Equal(7, edit.GetProperty("segments").GetInt32());
        Assert.Equal("fully_defined", edit.GetProperty("sketch_definition").GetString());
        await sw.Ok("close_sketch");
    }

    /// <summary>Saves a Front view next to the tests, for a look at the sketch colours (blue: under defined).</summary>
    private async Task SaveView(string name)
    {
        var r = await sw.Client.CallToolAsync("get_view", new Dictionary<string, object?> { ["view_name"] = "Front", ["width"] = 600, ["height"] = 400 });
        var img = r.Content.OfType<ImageContentBlock>().FirstOrDefault();
        if (img is null) return;
        File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, name), Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(img.Data.ToArray())));
    }
}
