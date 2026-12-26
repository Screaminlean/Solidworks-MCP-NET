using System.Text.Json;
using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

// README step 21
[Collection(SolidWorksCollection.Name)]
public class SheetMetalFeatureTests(LiveServer sw)
{
    private static double[] Flat(JsonElement r) => FlatOf(r.GetProperty("sheet_metal"));

    /// <summary>The flat size from a sheet metal summary, largest first.</summary>
    private static double[] FlatOf(JsonElement info) => [.. Arr(info.GetProperty("flat_size")).OrderDescending()];

    /// <summary>A 60 x 40 plate, 2 thick with radius 1, sketched on the Front Plane.</summary>
    private async Task Plate(double k)
    {
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rectangle", new { x1 = 0, y1 = 0, x2 = 60, y2 = 40 });
        await sw.Ok("sheet_metal_base_flange", new { thickness = 2, bend_radius = 1, k_factor = k });
    }

    /// <summary>Points on the four outer edges of one face of the plate (60 and 40 long).</summary>
    private async Task<string[]> TopEdges()
    {
        var edges = Edges(await sw.Ok("get_geometry", new { include_faces = false }))
            .Where(e => e.Type == "line" && (Math.Abs(e.Length - 60) < 0.01 || Math.Abs(e.Length - 40) < 0.01)).ToList();
        double z = edges.Max(e => e.Point[2]);
        return [.. edges.Where(e => Math.Abs(e.Point[2] - z) < 0.01).Select(e => Pt(e.Point))];
    }

    [LiveFact]
    public async Task A_tray_at_K_0_42_unfolds_smaller_than_at_0_5_and_settings_change_it()
    {
        await using var part = await sw.NewPart();
        await Plate(0.42);
        var sides = await TopEdges();
        Assert.Equal(4, sides.Length);
        var tray = await sw.Ok("sheet_metal_edge_flange", new { edges = sides, length = 10 });

        // material inside: each side loses R+T = 3, each flange adds 10 - 3 straight and a bend of pi/2 * (R + K*T)
        double Side(double len, double k) => len - 6 + 2 * 7 + 2 * Math.PI / 2 * (1 + k * 2);
        Near([Side(60, 0.42), Side(40, 0.42)], Flat(tray), 0.01, "flat at K 0.42");          // 73.78 x 53.78

        var r = await sw.Ok("sheet_metal_settings", new { k_factor = 0.5 });
        Near([Side(60, 0.5), Side(40, 0.5)], FlatOf(r.GetProperty("after")), 0.01, "flat at K 0.5");   // 74.28 x 54.28
        Near(0.5, Num(r.GetProperty("after"), "k_factor"), 1e-6);
        // the four Edge-Flange features carried the old K-factor and follow the new one
        Assert.True(r.GetProperty("followed").GetArrayLength() >= 4, $"followed: {r.GetProperty("followed")}");
    }

    [LiveFact]
    public async Task Settings_change_thickness_and_radius_and_refuse_nonsense()
    {
        await using var part = await sw.NewPart();
        await Plate(0.5);
        Near(4800, await sw.Volume());
        var r = await sw.Ok("sheet_metal_settings", new { thickness = 3 });
        Near(7200, await sw.Volume(), 0.05, "60 x 40 x 3");
        Near(3, Num(r.GetProperty("after"), "thickness"), 1e-6);
        await sw.Ok("sheet_metal_settings", new { bend_radius = 2 });

        await sw.Fails("sheet_metal_settings", new { });
        await sw.Fails("sheet_metal_settings", new { k_factor = 1.5 });
        await sw.Fails("sheet_metal_settings", new { thickness = -1 });
    }

    [LiveFact]
    public async Task Hems_add_their_length_and_bad_parameters_are_refused()
    {
        await using var part = await sw.NewPart();
        await Plate(0.5);
        var sides = await TopEdges();
        var r = await sw.Ok("sheet_metal_hem", new { edges = new[] { sides[0] }, type = "closed", length = 10 });
        // the folded-back part, about its length (less the fold) along the 60 mm edge, 2 thick: SolidWorks gives 1103.841
        double added = Num(r, "volume_change");
        Assert.True(added > 60 * 2 * 8 && added < 60 * 2 * 10, $"a 10 mm closed hem on a 60 mm edge added {added}");

        await sw.Fails("sheet_metal_hem", new { edges = new[] { sides[1] }, type = "closed" });                       // no length
        await sw.Fails("sheet_metal_hem", new { edges = new[] { sides[1] }, type = "open", length = 10 });            // no gap
        await sw.Fails("sheet_metal_hem", new { edges = new[] { sides[1] }, type = "teardrop", angle = 90, radius = 2 }); // under 180
        await sw.Fails("sheet_metal_hem", new { edges = new[] { sides[1] }, type = "sideways", length = 10 });
        await sw.Fails("sheet_metal_hem", new { edges = new[] { "500,500,500" }, length = 10 });

        var open = await sw.Ok("sheet_metal_hem", new { edges = new[] { sides[1] }, type = "open", length = 8, gap = 1 });
        Assert.True(Num(open, "volume_change") > 400, "an open hem adds material too");   // 568.877 for 8 long with a gap of 1 on a 40 mm edge
        var roll = await sw.Ok("sheet_metal_hem", new { edges = new[] { sides[2] }, type = "rolled", angle = 270, radius = 3 });
        Assert.True(Num(roll, "volume_change") > 0, "so does a rolled hem");
    }

    [LiveFact]
    public async Task A_tab_adds_its_area_times_the_thickness()
    {
        await using var part = await sw.NewPart();
        await Plate(0.5);
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_rectangle", new { x1 = 60, y1 = 10, x2 = 80, y2 = 30 });   // on the right-hand edge
        var r = await sw.Ok("sheet_metal_tab");
        Near(20 * 20 * 2, Num(r, "volume_change"), 0.05, "20 x 20 x 2");
        Near([80, 40], Flat(r), 0.01, "flat size");

        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_line", new { x1 = 0, y1 = 50, x2 = 10, y2 = 50 });
        await sw.Fails("sheet_metal_tab");                                              // open
    }

    [LiveTheory, MemberData(nameof(FixedSides))]
    public async Task A_sketched_bend_folds_the_side_away_from_the_fixed_face(string fixedFace, double standing)
    {
        await using var part = await sw.NewPart();
        await Plate(0.5);
        await sw.Ok("create_sketch", new { plane = "Front" });
        await sw.Ok("draw_line", new { x1 = 40, y1 = 0, x2 = 40, y2 = 40 });          // across the plate, 40 from the left end, 20 from the right
        var r = await sw.Ok("sheet_metal_sketched_bend", new { fixed_face = fixedFace });
        var box = (await sw.Ok("get_model_summary")).GetProperty("bodies")[0].GetProperty("size");
        // the moving side stands up 90 degrees: its length, less half the bend, plus the thickness (19.43 + 2 or 39.43 + 2)
        Near(standing + 2 - 0.57, Arr(box)[2], 0.05, "how far the moved side stands out of the plate");
        Near(60, Flat(r)[0], 0.5, "the flat length stays about 60");
        Assert.Equal(1, Num(r.GetProperty("sheet_metal"), "bends"));
    }

    public static TheoryData<string, double> FixedSides => new() { { "20,20,0", 20 }, { "50,20,0", 40 } };
}
