using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

// README step 18
[Collection(SolidWorksCollection.Name)]
public class SheetMetalTests(LiveServer sw)
{
    [LiveFact]
    public async Task An_L_bracket_has_the_expected_volume_flat_size_and_flange()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_line", new { x1 = 0, y1 = 0, x2 = 40, y2 = 0 });
        await sw.Ok("draw_line", new { x1 = 0, y1 = 0, x2 = 0, y2 = 30 });

        var r = await sw.Ok("sheet_metal_base_flange", new { thickness = 2, bend_radius = 1, depth = 50, reverse_thickness = true });   // material outside the sketched L

        // 50 * (2*39 + 2*29 + pi/4 * (3^2 - 1^2)), flat 39 + 29 + pi/2 * (1 + 2*0.5)
        Near(50 * (2 * 39 + 2 * 29 + Math.PI / 4 * 8), Num(r, "volume"), 0.05);   // SolidWorks reports 7114.173
        var sm = r.GetProperty("sheet_metal");
        Assert.True(sm.GetProperty("k_factor_assumed").GetBoolean());
        Near([71.142, 50], [.. Arr(sm.GetProperty("flat_size")).OrderDescending()], 0.01, "flat size");

        // the free end of the 40 leg: the straight edges along z (the depth) furthest along x
        var edges = Edges(await sw.Ok("get_geometry", new { include_faces = false }));
        var end = edges.Where(e => e.Type == "line" && Math.Abs(e.Length - 50) < 0.01 && Math.Abs(e.Start![2] - e.End![2]) > 49)
            .MaxBy(e => e.Point[0])!;
        var flange = await sw.Ok("sheet_metal_edge_flange", new { edges = new[] { Pt(end.Point) }, length = 20 });
        // material inside: the leg loses R+T = 3, the flange adds 20 - 3 straight and a bend of pi/2 * (1 + 2*0.5)
        double added = 20 - 3 + Math.PI - 3;
        Near(50 * 2 * added, Num(flange, "volume_change"), 0.05);
        Near(39 + 29 + Math.PI + added, Arr(flange.GetProperty("sheet_metal").GetProperty("flat_size")).Max(), 0.01, "flat length");

        await sw.Fails("sheet_metal_edge_flange", new { edges = new[] { "500,500,500" }, length = 10 });

        var flat = await sw.Ok("sheet_metal_flat_pattern", new { flatten = true });
        Assert.Equal("flattened", flat.GetProperty("state").GetString());
        await sw.Fails("sheet_metal_edge_flange", new { edges = new[] { Pt(end.Point) }, length = 10 });
        Assert.Equal("folded", (await sw.Ok("sheet_metal_flat_pattern", new { flatten = false })).GetProperty("state").GetString());
    }

    [LiveFact]
    public async Task Two_flanges_in_one_call_make_a_U_channel()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rectangle", new { x1 = 0, y1 = 0, x2 = 60, y2 = 40 });
        var plate = await sw.Ok("sheet_metal_base_flange", new { thickness = 2, bend_radius = 1, k_factor = 0.42 });
        Near(4800, Num(plate, "volume"));
        await sw.Ok("create_checkpoint", new { name = "plate" });

        // the two 60 mm edges of one face of the plate
        var edges = Edges(await sw.Ok("get_geometry", new { include_faces = false }));
        var top = edges.Where(e => e.Type == "line" && Math.Abs(e.Length - 60) < 0.01).ToList();
        double z = top.Max(e => e.Point[2]);
        var sides = top.Where(e => Math.Abs(e.Point[2] - z) < 0.01).Select(e => Pt(e.Point)).ToArray();
        Assert.Equal(2, sides.Length);

        var r = await sw.Ok("sheet_metal_edge_flange", new { edges = sides, length = 15 });

        Assert.Equal(2, r.GetProperty("features").GetArrayLength());
        // material inside: 40 - 2*(R+T) = 34 between the bends, 15 - (R+T) = 12 per flange, and two bends of pi/2 * (R + K*T)
        var sm = r.GetProperty("sheet_metal");
        Near(0.42, Num(sm, "k_factor"), 1e-6, "K-factor");
        Near([34 + 2 * 12 + 2 * Math.PI / 2 * (1 + 0.42 * 2), 60], [.. Arr(sm.GetProperty("flat_size")).OrderDescending()], 0.01, "flat size");

        var back = await sw.Ok("rollback_to_checkpoint", new { name = "plate" });
        Assert.True(back.GetProperty("matches_checkpoint").GetBoolean());
        Near(4800, await sw.Volume());
    }

    [LiveFact]
    public async Task A_second_body_and_a_bad_k_factor_are_refused()
    {
        await using var part = await sw.NewPart();
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rectangle", new { x1 = 0, y1 = 0, x2 = 60, y2 = 40 });
        await sw.Fails("sheet_metal_base_flange", new { thickness = 2, bend_radius = 1, k_factor = 1.5 });

        await sw.Ok("extrude_sketch", new { depth = 5 });
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rectangle", new { x1 = 0, y1 = 0, x2 = 10, y2 = 10 });
        await sw.Fails("sheet_metal_base_flange", new { thickness = 2, bend_radius = 1 });
    }
}
