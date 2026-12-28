using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

// README step 19
[Collection(SolidWorksCollection.Name)]
public class PlaneTests(LiveServer sw)
{
    private const double Block = 40 * 30 * 20;

    /// <summary>A 40 x 30 x 20 block sketched on the Top Plane, so y is up: x -20..20, y 0..20, z -15..15.</summary>
    private async Task BuildBlock()
    {
        await sw.Ok("create_sketch", new { plane = "Top Plane" });   // written out in full: once opened on Front
        await sw.Ok("draw_rectangle", new { x1 = -20, y1 = -15, x2 = 20, y2 = 15 });
        await sw.Ok("extrude_sketch", new { depth = 20 });
        Near([40, 20, 30], Arr((await sw.Ok("get_model_summary")).GetProperty("bodies")[0].GetProperty("size")), 0.01, "block size (Top Plane sketch, y up)");
    }

    private static void Normal(double[] expected, System.Text.Json.JsonElement plane)
    {
        // a plane's normal may point either way
        double[] n = Arr(plane.GetProperty("normal"));
        if (n.Zip(expected, (a, b) => a * b).Sum() < 0) n = [.. n.Select(v => -v)];
        Near(expected, n, 0.001, "normal");
    }

    [LiveFact]
    public async Task Offset_mid_and_angle_planes_land_where_expected()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();

        var offset = await sw.Ok("create_plane", new { method = "offset", reference = "Top", distance = 15 });
        Normal([0, 1, 0], offset);
        Near(15, Arr(offset.GetProperty("point_on_plane"))[1]);

        var mid = await sw.Ok("create_plane", new { method = "mid", reference = "face:-20,10,0", second = "face:20,10,0", name = "Middle" });
        Assert.Equal("Middle", mid.GetProperty("plane").GetString());
        Normal([1, 0, 0], mid);
        Near(0, Arr(mid.GetProperty("point_on_plane"))[0]);

        // 30 degrees from the top face about its front edge (z = 15)
        var tilted = await sw.Ok("create_plane", new { method = "angle", reference = "face:0,20,0", edge = "0,20,15", angle = 30 });
        double[] n = Arr(tilted.GetProperty("normal"));
        Near(Math.Cos(Math.PI / 6), Math.Abs(n[1]), 0.001, "tilted normal y");
        Near(0.5, Math.Abs(n[2]), 0.001, "tilted normal z");

        await sw.Fails("create_plane", new { method = "offset", reference = "Top", distance = 5, angle = 30 });
        await sw.Fails("create_plane", new { method = "angle", reference = "Top", edge = "0,20,15", angle = 180 });
        await sw.Fails("create_plane", new { method = "mid", reference = "face:-20,10,0", second = "face:20,10,0", name = "Middle" });
        await sw.Fails("create_plane", new { method = "sideways", reference = "Top" });
    }

    [LiveFact]
    public async Task A_cut_from_a_tilted_plane_leaves_a_wedge_and_follows_its_angle()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();
        var plane = await sw.Ok("create_plane", new { method = "angle", reference = "face:0,20,0", edge = "0,20,15", angle = 30, flip = true, name = "Tilted" });   // flipped: tilted down into the block

        await sw.Ok("create_sketch", new { plane = "Tilted" });
        await sw.Ok("draw_rectangle", new { x1 = -100, y1 = -100, x2 = 100, y2 = 100 });
        string cut = (await sw.Ok("cut_extrude", new { through_all = true })).GetProperty("feature").GetString()!;
        double first = await sw.Volume();
        await sw.Ok("edit_extrude", new { feature = cut, reverse = true });
        double second = await sw.Volume();

        // through the top front edge at 30 degrees: a wedge 30 deep, dropping 30 * tan 30 = 17.32 at the back, 40 wide (10392.3)
        double wedge = 0.5 * 30 * 30 * Math.Tan(Math.PI / 6) * 40;
        Near(Block, first + second, 0.05, "the two sides add up to the block");
        Near(wedge, Math.Min(first, second), 0.05, "the smaller side");
    }

    [LiveFact]
    public async Task A_plane_normal_to_an_edge_needs_a_corner_on_that_edge()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();

        // the edge along x at the top front, its corner at x = 20
        var r = await sw.Ok("create_plane", new { method = "normal_to_edge", edge = "0,20,15", points = new[] { "20,20,15" } });
        Normal([1, 0, 0], r);
        Near(20, Arr(r.GetProperty("point_on_plane"))[0]);

        await sw.Fails("create_plane", new { method = "normal_to_edge", edge = "0,20,15", points = new[] { "20,0,-15" } });
    }
}
