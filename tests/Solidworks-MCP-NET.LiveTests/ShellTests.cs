using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

/// <summary>Shell on a 60 x 40 x 10 block (x -30..30, y -20..20, z 0..10) with a 2 mm wall.</summary>
[Collection(SolidWorksCollection.Name)]
public class ShellTests(LiveServer sw)
{
    private const double Block = 60 * 40 * 10;

    private async Task BuildBlock()
    {
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rectangle", new { x1 = -30, y1 = -20, x2 = 30, y2 = 20 });
        await sw.Ok("extrude_sketch", new { depth = 10 });
    }

    [LiveFact]
    public async Task An_open_top_box_keeps_its_walls_and_floor()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();

        var r = await sw.Ok("shell", new { thickness = 2, faces = new[] { "0,0,10" }, name = "Box Walls" });
        Assert.Equal("Box Walls", r.GetProperty("feature").GetString());
        Near(-(56 * 36 * 8), Num(r, "volume_change"));
        Near(Block - 56 * 36 * 8, await sw.Volume());
    }

    [LiveFact]
    public async Task A_closed_shell_and_an_outward_shell_have_the_expected_volume()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();
        await sw.Ok("create_checkpoint", new { name = "block" });

        var closed = await sw.Ok("shell", new { thickness = 2 });
        Assert.Equal("Shell 2mm", closed.GetProperty("feature").GetString());
        Near(Block - 56 * 36 * 6, await sw.Volume());

        await sw.Ok("rollback_to_checkpoint", new { name = "block" });
        await sw.Ok("shell", new { thickness = 2, faces = new[] { "0,0,10" }, outward = true });
        Near(64 * 44 * 12 - Block, await sw.Volume());
        var summary = await sw.Ok("get_model_summary");
        Near([64, 44, 12], Arr(summary.GetProperty("bodies")[0].GetProperty("size")));
    }

    [LiveFact]
    public async Task Two_open_faces_are_both_removed()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();

        // top and front (y = -20) open: the cavity runs out through the front wall
        await sw.Ok("shell", new { thickness = 2, faces = new[] { "0,0,10", "0,-20,5" } });
        Near(Block - 56 * 38 * 8, await sw.Volume());
    }

    [LiveFact]
    public async Task Bad_shells_are_refused_and_leave_the_part_as_it_was()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();

        await sw.Fails("shell", new { thickness = 0 });
        await sw.Fails("shell", new { thickness = 2, faces = new[] { "0,0,50" } });
        await sw.Fails("shell", new { thickness = 2, faces = new[] { "0,0,10", "5,5,10" } });   // one face twice
        await sw.Fails("shell", new { thickness = 2, faces = new[] { "0,0" } });
        await sw.Fails("shell", new { thickness = 25, faces = new[] { "0,0,10" } });   // thicker than half the 40 mm width
        Near(Block, await sw.Volume());
        var features = await sw.Ok("list_features");
        Assert.DoesNotContain(features.GetProperty("features").EnumerateArray(), f => f.GetProperty("type").GetString() == "Shell");
    }
}
