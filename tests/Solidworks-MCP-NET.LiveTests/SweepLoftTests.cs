using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

// README step 20
[Collection(SolidWorksCollection.Name)]
public class SweepLoftTests(LiveServer sw)
{
    /// <summary>A sketch on a plane holding the given shapes, closed again.</summary>
    private async Task Sketch(string plane, params object[] shapes)
    {
        await sw.Ok("create_sketch", new { plane });
        await sw.Ok("draw_shapes", new { shapes });
        await sw.Ok("close_sketch");
    }

    private static object Line(double x1, double y1, double x2, double y2) => new { type = "line", x1, y1, x2, y2 };

    [LiveFact]
    public async Task A_circle_swept_up_a_line_is_a_cylinder()
    {
        await using var part = await sw.NewPart();
        await Sketch("Front Plane", Line(0, 0, 0, 50));                                // Sketch1: the path, up y
        await Sketch("Top Plane", new { type = "circle", x = 0, y = 0, radius = 5 });  // Sketch2: the profile, across the path's start
        var r = await sw.Ok("sweep", new { path = "Sketch1", profile = "Sketch2" });
        Near(Math.PI * 25 * 50, r.GetProperty("volume_change").GetDouble(), 0.05, "pi r^2 L");

        await sw.Fails("sweep", new { path = "Sketch1", circle_diameter = 4 });         // used by the sweep now
    }

    [LiveFact]
    public async Task A_round_profile_follows_a_bent_path()
    {
        await using var part = await sw.NewPart();
        // up 40, a quarter turn of radius 10, then along x for 40
        await Sketch("Front Plane", Line(0, 0, 0, 40),
            new { type = "arc", cx = 10, cy = 40, radius = 10, start_angle = 90, end_angle = 180 },
            Line(10, 50, 50, 50));
        var r = await sw.Ok("sweep", new { path = "Sketch1", circle_diameter = 6 });
        double length = 40 + Math.PI * 10 / 2 + 40;
        Near(Math.PI * 9 * length, r.GetProperty("volume_change").GetDouble(), 0.05, "pi r^2 times the path length");
    }

    [LiveFact]
    public async Task A_round_sweep_cut_drills_along_its_path()
    {
        await using var part = await sw.NewPart();
        await Sketch("Top Plane", new { type = "rectangle", x1 = -20, y1 = -15, x2 = 20, y2 = 15 });
        await sw.Ok("extrude_sketch", new { depth = 20 });                             // x -20..20, y 0..20
        await Sketch("Front Plane", Line(-20, 10, 20, 10));                             // Sketch2, through the middle
        var r = await sw.Ok("sweep", new { path = "Sketch2", circle_diameter = 6, cut = true });
        Near(-Math.PI * 9 * 40, r.GetProperty("volume_change").GetDouble(), 0.05, "a 6 mm bore 40 long");
    }

    [LiveFact]
    public async Task A_loft_between_two_squares_is_a_frustum()
    {
        await using var part = await sw.NewPart();
        await Sketch("Top Plane", new { type = "rectangle", x1 = -10, y1 = -10, x2 = 10, y2 = 10 });  // Sketch1: 20 x 20 at y 0
        await sw.Ok("create_plane", new { method = "offset", reference = "Top", distance = 30, name = "Upper" });
        await Sketch("Upper", new { type = "rectangle", x1 = -5, y1 = -5, x2 = 5, y2 = 5 });           // Sketch2: 10 x 10 at y 30
        var r = await sw.Ok("loft", new { profiles = new[] { "Sketch1", "Sketch2" } });
        Near(30.0 / 3 * (400 + 100 + Math.Sqrt(400 * 100)), r.GetProperty("volume_change").GetDouble(), 0.05, "h/3 (A1 + A2 + sqrt(A1 A2))");
        Assert.Equal("fully_defined", r.GetProperty("details").GetProperty("sketch_definitions").GetProperty("Sketch1").GetString());
    }

    [LiveFact]
    public async Task A_twisted_square_keeps_its_volume()
    {
        await using var part = await sw.NewPart();
        await Sketch("Front Plane", Line(0, 0, 0, 40));
        await Sketch("Top Plane", new { type = "rectangle", x1 = -5, y1 = -5, x2 = 5, y2 = 5 });
        var r = await sw.Ok("sweep", new { path = "Sketch1", profile = "Sketch2", twist = 90 });
        // the twisted sides are spline approximations: SolidWorks gives 3999.895
        Near(100 * 40, r.GetProperty("volume_change").GetDouble(), 0.5, "a twist moves material round, it adds none");
        // a straight prism would have its corners at x = +-5 all the way up; twisted 90, the top square is turned 45 degrees halfway
        var size = Arr((await sw.Ok("get_model_summary")).GetProperty("bodies")[0].GetProperty("size"));
        Assert.True(size[0] > 10.5, $"twisted bounding box {size[0]} should be wider than the 10 mm square");
    }

    [LiveFact]
    public async Task A_loft_cut_removes_a_frustum()
    {
        await using var part = await sw.NewPart();
        await Sketch("Top Plane", new { type = "rectangle", x1 = -20, y1 = -20, x2 = 20, y2 = 20 });
        await sw.Ok("extrude_sketch", new { depth = 30 });                                           // 40 x 30 x 40, y 0..30
        await sw.Ok("create_plane", new { method = "offset", reference = "Top", distance = 30, name = "Upper" });
        await Sketch("Top Plane", new { type = "rectangle", x1 = -5, y1 = -5, x2 = 5, y2 = 5 });       // Sketch2: 10 x 10 at the bottom
        await Sketch("Upper", new { type = "rectangle", x1 = -10, y1 = -10, x2 = 10, y2 = 10 });       // Sketch3: 20 x 20 at the top
        var r = await sw.Ok("loft", new { profiles = new[] { "Sketch2", "Sketch3" }, cut = true });
        Near(-30.0 / 3 * (100 + 400 + Math.Sqrt(100 * 400)), r.GetProperty("volume_change").GetDouble(), 0.05, "a tapered hole through");
    }

    [LiveFact]
    public async Task A_profile_in_the_middle_sweeps_both_ways_with_both_directions()
    {
        await using var part = await sw.NewPart();
        await Sketch("Front Plane", Line(0, -25, 0, 25));                              // Sketch1: the path, crossing the origin
        await Sketch("Top Plane", new { type = "circle", x = 0, y = 0, radius = 5 });  // Sketch2: the profile, halfway along it
        var r = await sw.Ok("sweep", new { path = "Sketch1", profile = "Sketch2", both_directions = true });
        Near(Math.PI * 25 * 50, r.GetProperty("volume_change").GetDouble(), 0.05, "the whole path, both halves");
        var size = Arr((await sw.Ok("get_model_summary")).GetProperty("bodies")[0].GetProperty("size"));
        Near(50, size[1], 0.01, "length along the path");
    }

    [LiveFact]
    public async Task A_guide_curve_grows_a_swept_circle_into_a_cone()
    {
        await using var part = await sw.NewPart();
        await Sketch("Front Plane", Line(0, 0, 0, 40));                                // Sketch1: the path
        await Sketch("Front Plane", Line(5, 0, 10, 40));                               // Sketch2: the guide, from the profile out to radius 10
        // a fully defined profile has its size fixed, and the guide would change nothing
        await Sketch("Top Plane", new { type = "circle", x = 0, y = 0, radius = 5 });  // Sketch3: dimensioned
        Assert.Contains("constrain=false", await sw.Fails("sweep", new { path = "Sketch1", profile = "Sketch3", guide_curves = new[] { "Sketch2" } }));

        await sw.Ok("create_sketch", new { plane = "Top Plane" });                     // Sketch4: the same circle, size left free
        await sw.Ok("draw_shapes", new { shapes = new[] { new { type = "circle", x = 0, y = 0, radius = 5 } }, constrain = false });
        await sw.Ok("close_sketch");
        var r = await sw.Ok("sweep", new { path = "Sketch1", profile = "Sketch4", guide_curves = new[] { "Sketch2" } });
        Near(Math.PI * 40 / 3 * (25 + 100 + 50), r.GetProperty("volume_change").GetDouble(), 0.05, "a frustum of radii 5 and 10, 40 long");
    }

    [LiveFact]
    public async Task A_guide_curve_bows_out_the_side_of_a_loft()
    {
        await using var part = await sw.NewPart();
        // diamonds with corners on the x and z axes, so a corner of each lies on the Front Plane at x = 10
        object[] diamond = [Line(10, 0, 0, 10), Line(0, 10, -10, 0), Line(-10, 0, 0, -10), Line(0, -10, 10, 0)];
        await Sketch("Top Plane", diamond);                                                          // Sketch1 at y 0
        await sw.Ok("create_plane", new { method = "offset", reference = "Top", distance = 30, name = "Upper" });
        await Sketch("Upper", diamond);                                                              // Sketch2 at y 30
        // Sketch3: an arc through those corners (10,0 and 10,30), bulging out to x = 15
        double half = Math.Atan2(15, 20) * 180 / Math.PI;
        await Sketch("Front Plane", new { type = "arc", cx = -10, cy = 15, radius = 25, start_angle = -half, end_angle = half });
        await sw.Ok("loft", new { profiles = new[] { "Sketch1", "Sketch2" }, guide_curves = new[] { "Sketch3" } });
        // the side follows the guide out past the diamonds' x = 10 (to 16.7: the loft's surface overshoots the arc's 15 a little);
        // the volume hardly changes (6000.06), so it is no check here
        var size = Arr((await sw.Ok("get_model_summary")).GetProperty("bodies")[0].GetProperty("size"));
        Assert.True(size[0] > 25, $"the loft should reach out to the guide, but it is only {size[0]} wide (20 without the guide)");
    }

    [LiveFact]
    public async Task Bad_inputs_are_refused_before_anything_is_built()
    {
        await using var part = await sw.NewPart();
        await Sketch("Front Plane", Line(0, 0, 0, 50));
        await Sketch("Top Plane", new { type = "circle", x = 0, y = 0, radius = 5 });

        await sw.Fails("sweep", new { path = "Sketch1" });                                          // no profile
        await sw.Fails("sweep", new { path = "Sketch1", profile = "Sketch2", circle_diameter = 4 }); // both
        await sw.Fails("sweep", new { path = "Sketch1", profile = "Sketch1" });                     // the same sketch twice
        await sw.Fails("sweep", new { path = "Sketch9", circle_diameter = 4 });                     // no such sketch
        await sw.Fails("sweep", new { path = "Front Plane", circle_diameter = 4 });                 // not a sketch
        await sw.Fails("loft", new { profiles = new[] { "Sketch2" } });                              // one profile
        await sw.Fails("loft", new { profiles = new[] { "Sketch1", "Sketch2" }, closed = true });    // closed needs 3
        Assert.Equal(0, await sw.Volume());
    }
}
