using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

// README step 22
[Collection(SolidWorksCollection.Name)]
public class Sketch3DTests(LiveServer sw)
{
    private static object Polyline(double[][] points, double? fillet_radius = null, bool? closed = null)
        => new { type = "polyline", points, fillet_radius, closed };

    private async Task<System.Text.Json.JsonElement> Draw3D(params object[] shapes)
    {
        await sw.Ok("create_3d_sketch");
        var r = await sw.Ok("draw_3d_shapes", new { shapes });
        await sw.Ok("close_sketch");
        return r;
    }

    [LiveFact]
    public async Task A_pipe_bent_in_three_directions_sweeps_along_a_3D_sketch()
    {
        await using var part = await sw.NewPart();
        // up z 100, along x 80, along y 60, corners rounded r 15
        var d = await Draw3D(Polyline([[0, 0, 0], [0, 0, 100], [80, 0, 100], [80, 60, 100]], fillet_radius: 15));
        Assert.Equal("fully_defined", d.GetProperty("sketch_definition").GetString());
        Assert.Equal(5, d.GetProperty("dimensions").GetInt32());                        // 3 lengths, 2 fillet radii

        var r = await sw.Ok("sweep", new { path = "3DSketch1", circle_diameter = 10 });
        double length = (100 - 15) + (80 - 30) + (60 - 15) + 2 * (Math.PI / 2 * 15);
        Near(Math.PI * 25 * length, r.GetProperty("volume_change").GetDouble(), 0.5, "pi r^2 times the path length");

        var check = await sw.Ok("check_sketches");
        Assert.Equal(0, check.GetProperty("not_fully_defined").GetInt32());
    }

    [LiveFact]
    public async Task A_segment_off_the_axes_is_fixed_and_still_sweeps()
    {
        await using var part = await sw.NewPart();
        var d = await Draw3D(Polyline([[0, 0, 0], [30, 40, 50], [30, 40, 120]]));
        Assert.Equal("fully_defined", d.GetProperty("sketch_definition").GetString());
        Assert.Equal(1, d.GetProperty("fixed_points").GetInt32());

        var r = await sw.Ok("sweep", new { path = "3DSketch1", circle_diameter = 6 });
        double length = Math.Sqrt(30 * 30 + 40 * 40 + 50 * 50) + 70;
        // a sharp corner: the round section is mitred there, SolidWorks gives about 0.3 mm^3 more than the straight runs
        Near(Math.PI * 9 * length, r.GetProperty("volume_change").GetDouble(), 2, "pi r^2 times the two runs");
    }

    [LiveFact]
    public async Task A_closed_loop_and_a_spline_are_fully_defined()
    {
        await using var part = await sw.NewPart();
        var d = await Draw3D(
            Polyline([[0, 0, 0], [40, 0, 0], [40, 30, 0], [40, 30, 20]], closed: true),
            new { type = "spline", points = new double[][] { [100, 0, 0], [110, 10, 5], [120, 0, 15], [130, 10, 30] } });
        Assert.Equal("fully_defined", d.GetProperty("sketch_definition").GetString());
        Assert.Equal(2, d.GetProperty("shapes_drawn").GetInt32());
    }

    [LiveFact]
    public async Task A_round_wire_along_a_helix_is_a_spring()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Top Plane" });
        await sw.Ok("draw_shapes", new { shapes = new[] { new { type = "circle", x = 0, y = 0, radius = 20 } } });
        await sw.Ok("close_sketch");

        var h = await sw.Ok("helix", new { pitch = 10, revolutions = 5 });
        Near(50, Num(h, "height"), 1e-6, "pitch times revolutions");
        double length = 5 * Math.Sqrt(Math.Pow(2 * Math.PI * 20, 2) + 100);
        Near(length, Num(h, "length"), 0.01, "helix length");
        Assert.Equal("fully_defined", h.GetProperty("sketch_definition").GetString());

        var r = await sw.Ok("sweep", new { path = h.GetProperty("feature").GetString(), circle_diameter = 4 });
        double v = Math.PI * 4 * length;
        Near(v, r.GetProperty("volume_change").GetDouble(), v * 0.005, "pi r^2 times the helix length");
        var size = Arr((await sw.Ok("get_model_summary")).GetProperty("bodies")[0].GetProperty("size"));
        Near(50 + 4, size.Max(), 0.5, "the spring's height is the helix height plus the wire");
    }

    [LiveFact]
    public async Task A_helix_by_height_and_revolutions_works_out_its_pitch()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Top Plane" });
        await sw.Ok("draw_shapes", new { shapes = new[] { new { type = "circle", x = 0, y = 0, radius = 20 } } });
        await sw.Ok("close_sketch");

        var h = await sw.Ok("helix", new { height = 30, revolutions = 3, clockwise = true });
        Near(10, Num(h, "pitch"), 1e-6, "height / revolutions");
        var r = await sw.Ok("sweep", new { path = h.GetProperty("feature").GetString(), circle_diameter = 4 });
        double v = Math.PI * 4 * 3 * Math.Sqrt(Math.Pow(2 * Math.PI * 20, 2) + 100);
        Near(v, r.GetProperty("volume_change").GetDouble(), v * 0.005, "3 turns of pitch 10");
    }

    [LiveFact]
    public async Task A_2D_spline_is_dimensioned_point_by_point()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Front Plane" });
        var d = await sw.Ok("draw_shapes", new { shapes = new[] { new { type = "spline", points = new double[][] { [10, 10], [30, 30], [50, 10], [70, 40] } } } });
        Assert.Equal("fully_defined", d.GetProperty("definition").GetProperty("sketch_definition").GetString());
        Assert.Equal(8, d.GetProperty("definition").GetProperty("dimensions").GetInt32());
        await sw.Ok("close_sketch");
    }

    [LiveFact]
    public async Task Wrong_sketch_kinds_and_inputs_are_refused()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_3d_sketch");
        Assert.Contains("draw_3d_shapes", await sw.Fails("draw_shapes", new { shapes = new[] { new { type = "circle", x = 0, y = 0, radius = 5 } } }));
        Assert.Contains("3D sketch", await sw.Fails("fully_define_sketch"));
        await sw.Fails("create_3d_sketch");                                                    // one is open already
        await sw.Fails("draw_3d_shapes", new { shapes = new[] { new { type = "line", points = new double[][] { [0, 0, 0], [0, 0, 0] } } } });
        await sw.Ok("close_sketch");

        await sw.Ok("create_sketch", new { plane = "Top Plane" });
        Assert.Contains("2D sketch", await sw.Fails("draw_3d_shapes", new { shapes = new[] { new { type = "line", points = new double[][] { [0, 0, 0], [0, 0, 10] } } } }));
        await sw.Ok("draw_shapes", new { shapes = new[] { new { type = "rectangle", x1 = -5, y1 = -5, x2 = 5, y2 = 5 } } });
        await sw.Ok("close_sketch");
        Assert.Contains("exactly two", await sw.Fails("helix", new { pitch = 5, revolutions = 2, height = 10 }));
        Assert.Contains("one circle", await sw.Fails("helix", new { pitch = 5, revolutions = 2 }));
    }
}
