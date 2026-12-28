using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

/// <summary>
/// The README test checklist as code. Each test builds its own part and closes it without saving.
/// Blocks are sketched on the Front Plane (extruded along +z) unless a test says otherwise.
/// </summary>
[Collection(SolidWorksCollection.Name)]
public class ModelingTests(LiveServer sw)
{
    private const double Block = 60 * 40 * 10;

    /// <summary>A 60 x 40 x 10 block centred on the origin: x -30..30, y -20..20, z 0..10.</summary>
    private async Task BuildBlock()
    {
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rectangle", new { x1 = -30, y1 = -20, x2 = 30, y2 = 20 });
        await sw.Ok("extrude_sketch", new { depth = 10 });
    }

    /// <summary>A round hole down from the top face; returns the cut's feature name.</summary>
    private async Task<string> HoleOnTop(double x, double y, double radius, double? depth = null)
    {
        await sw.Ok("create_sketch_on_face", new { x, y, z = 10 });
        await sw.Ok("draw_circle", new { x, y, radius });
        var r = await sw.Ok("cut_extrude", depth is null ? new { through_all = true } : (object)new { depth });
        return r.GetProperty("feature").GetString()!;
    }

    // README step 5 and 7
    [LiveFact]
    public async Task A_block_and_a_hole_have_the_expected_volume()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();

        var summary = await sw.Ok("get_model_summary");
        Near(Block, Num(summary, "total_volume"));
        Near([60, 40, 10], Arr(summary.GetProperty("bodies")[0].GetProperty("size")));
        Assert.Empty(summary.GetProperty("sketches_not_fully_defined").EnumerateArray());

        await HoleOnTop(0, 0, 5);
        Near(Block - Math.PI * 25 * 10, await sw.Volume());
    }

    [LiveFact]
    public async Task Drawing_without_an_open_sketch_is_refused()
    {
        await using var part = await sw.NewPart();

        await sw.Fails("draw_circle", new { x = 0, y = 0, radius = 5 });
    }

    // README step 11
    [LiveFact]
    public async Task Rollback_removes_a_cut_and_a_fillet()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();
        await sw.Ok("create_checkpoint", new { name = "block" });

        await HoleOnTop(10, 0, 4);
        await sw.Ok("select_edge", new { x = 30, y = 20, z = 5 });
        await sw.Ok("fillet_edges", new { radius = 2 });
        Assert.True(await sw.Volume() < Block - 400);

        var r = await sw.Ok("rollback_to_checkpoint", new { name = "block" });
        Assert.True(r.GetProperty("matches_checkpoint").GetBoolean());
        Near(Block, await sw.Volume());
    }

    // README step 17
    [LiveFact]
    public async Task Edit_extrude_changes_a_cut_and_refuses_what_does_not_fit()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();
        string cut = await HoleOnTop(0, 0, 5, depth: 5);
        double blind = Block - Math.PI * 25 * 5;
        Near(blind, await sw.Volume());

        await sw.Ok("edit_extrude", new { feature = cut, end_condition = "through_all" });
        Near(Block - Math.PI * 25 * 10, await sw.Volume());

        await sw.Fails("edit_extrude", new { feature = cut, depth = 3 });
        await sw.Fails("edit_extrude", new { feature = cut, end_condition = "sideways" });
        Near(Block - Math.PI * 25 * 10, await sw.Volume());

        await sw.Ok("edit_extrude", new { feature = cut, end_condition = "blind", depth = 5 });
        Near(blind, await sw.Volume());
    }

    [LiveFact]
    public async Task Features_and_sketches_take_the_names_they_are_given()
    {
        await using var part = await sw.NewPart();
        var sketch = await sw.Ok("create_sketch", new { plane = "Front", name = "Base Outline" });
        Assert.Equal("Base Outline", sketch.GetProperty("sketch").GetString());
        await sw.Ok("draw_rectangle", new { x1 = -30, y1 = -20, x2 = 30, y2 = 20 });
        var block = await sw.Ok("extrude_sketch", new { depth = 10, name = "Base Plate" });
        Assert.Equal("Base Plate", block.GetProperty("feature").GetString());

        // no name: a descriptive default, made unique when it is taken; the sketch keeps SolidWorks' name
        Assert.Equal("Cut 4mm", await HoleOnTop(10, 0, 3, depth: 4));
        Assert.Equal("Cut 4mm (2)", await HoleOnTop(-10, 0, 3, depth: 4));
        await sw.Ok("select_edge", new { x = 30, y = 20, z = 5 });
        Assert.Equal("Fillet R2mm", (await sw.Ok("fillet_edges", new { radius = 2 })).GetProperty("feature").GetString());

        // a named feature names the sketch it absorbs, if that sketch still has SolidWorks' name
        await sw.Ok("create_sketch_on_face", new { x = 0, y = 10, z = 10 });
        await sw.Ok("draw_circle", new { x = 0, y = 10, radius = 2 });
        await sw.Ok("cut_extrude", new { through_all = true, name = "Vent" });

        var names = (await sw.Ok("list_features")).GetProperty("features").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.Contains("Base Outline", names);
        Assert.Contains("Vent Sketch", names);
        Assert.Equal(1, names.Count(n => n == "Base Plate"));

        // a name already used, or one SolidWorks would refuse, is refused before anything is built
        double before = await sw.Volume();
        await sw.Ok("create_sketch_on_face", new { x = 0, y = -10, z = 10 });
        await sw.Ok("draw_circle", new { x = 0, y = -10, radius = 2 });
        await sw.Fails("cut_extrude", new { through_all = true, name = "Base Plate" });
        await sw.Fails("cut_extrude", new { through_all = true, name = "D1@Vent" });
        Near(before, await sw.Volume());
    }

    // README step 15
    [LiveFact]
    public async Task Hole_wizard_clearance_holes_remove_the_drill_volume()
    {
        await using var part = await sw.NewPart();
        await BuildBlock();

        var r = await sw.Ok("hole_wizard", new { positions = new[] { "-15,0,10", "0,0,10", "15,0,10" }, type = "clearance", size = "M6", through_all = true });

        Assert.Equal(3, r.GetProperty("holes").GetInt32());
        Near(-3 * Math.PI * 3.3 * 3.3 * 10, Num(r, "volume_change"), 0.05);
        await sw.Fails("hole_wizard", new { positions = new[] { "0,0,10" }, type = "clearance", size = "M6", depth = 5, through_all = true });
        await sw.Fails("hole_wizard", new { positions = new[] { "0,0,11" }, type = "clearance", size = "M6", through_all = true });
    }

    // README step 19, second half
    [LiveFact]
    public async Task Get_geometry_gives_arcs_and_rims_a_point_on_them()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rounded_rectangle", new { x1 = -30, y1 = -20, x2 = 30, y2 = 20, radius = 5 });
        await sw.Ok("extrude_sketch", new { depth = 10 });
        await HoleOnTop(10, 0, 4, depth: 6);

        var edges = Edges(await sw.Ok("get_geometry", new { include_faces = false }));

        var arcs = edges.Where(e => e.Type == "arc").ToList();
        Assert.Equal(8, arcs.Count);   // four corners, top and bottom
        Assert.All(arcs, a =>
        {
            Near(5, a.Radius!.Value);
            Near(5, Dist(a.Point, a.Center!), 0.01, "corner point from its centre");
            Assert.True(Dist(a.Point, a.Start!) > 1 && Dist(a.Point, a.End!) > 1, "an arc's point is halfway round, not a shared corner");
        });

        var rims = edges.Where(e => e.Type == "circle").ToList();
        Assert.Equal(2, rims.Count);   // the hole's top rim and its floor
        Assert.All(rims, c => { Near(4, c.Radius!.Value); Near(4, Dist(c.Point, c.Center!), 0.01, "rim point from its centre"); });

        var top = rims.Single(c => Math.Abs(c.Point[2] - 10) < 0.01);
        double before = await sw.Volume();
        await sw.Ok("select_edge", new { x = top.Point[0], y = top.Point[1], z = top.Point[2] });
        await sw.Ok("fillet_edges", new { radius = 1 });
        Near(-2 * Math.PI * 4.223 * (1 - Math.PI / 4), await sw.Volume() - before, 0.01, "R1 fillet on the R4 rim");
    }
}
