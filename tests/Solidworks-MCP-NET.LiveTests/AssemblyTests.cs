using System.Text.Json;
using static Solidworks_MCP_NET.LiveTests.Geo;

namespace Solidworks_MCP_NET.LiveTests;

// README step 23
[Collection(SolidWorksCollection.Name)]
public class AssemblyTests(LiveServer sw) : IAsyncLifetime
{
    // plate 100 x 60 x 10 on the Top plane (y 0..10) with a 20 mm hole through its centre; pin 20 mm diameter, 40 long (y 0..40)
    private const double PlateVolume = 100 * 60 * 10 - Math.PI * 100 * 10, PinVolume = Math.PI * 100 * 40;
    // The two parts are built once per test run and shared: SolidWorks keeps about 12 threads and 110 handles for every
    // document window it has shown, so each test building its own parts wore it down (see SolidWorksResources).
    private static readonly string Dir = Path.Combine(Path.GetTempPath(), $"swmcp-asm-test-{Guid.NewGuid():N}");
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _built;
    private readonly string _dir = Dir;
    private static string Plate => Path.Combine(Dir, "plate.sldprt");
    private static string Pin => Path.Combine(Dir, "pin.sldprt");

    static AssemblyTests() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { /* SolidWorks may still hold a file */ }
    };

    public async Task InitializeAsync()
    {
        if (!LiveServer.SolidWorksRunning) return;
        await Gate.WaitAsync();
        try
        {
            if (_built && File.Exists(Plate) && File.Exists(Pin)) return;
            Directory.CreateDirectory(Dir);
            await MakePart(Plate, 10, new { type = "rectangle", x1 = -50, y1 = -30, x2 = 50, y2 = 30 }, new { type = "circle", x = 0, y = 0, radius = 10 });
            await MakePart(Pin, 40, new { type = "circle", x = 0, y = 0, radius = 10 });
            _built = true;
        }
        finally { Gate.Release(); }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MakePart(string path, double depth, params object[] shapes)
    {
        await sw.Ok("create_new_part");
        await sw.Ok("create_sketch", new { plane = "Top" });
        await sw.Ok("draw_shapes", new { shapes });
        await sw.Ok("extrude_sketch", new { depth });
        await sw.Ok("save_document", new { filepath = path });
        await sw.Ok("close_document", new { save = false });
    }

    private async Task<JsonElement> Insert(string file, double x = 0, double y = 0, double z = 0, double rotate_x = 0)
        => await sw.Ok("insert_component", new { filepath = file, x, y, z, rotate_x });

    private async Task<JsonElement> Component(string name)
    {
        foreach (var c in (await sw.Ok("list_components")).GetProperty("components").EnumerateArray())
            if (c.GetProperty("name").GetString() == name) return c;
        throw new Xunit.Sdk.XunitException($"no component {name}");
    }

    private static double[] Origin(JsonElement c) => Arr(c.GetProperty("pose").GetProperty("origin"));

    /// <summary>The number of the first face that matches.</summary>
    private async Task<int> Face(string component, string type, Func<JsonElement, bool> match)
    {
        var r = await sw.Ok("get_component_faces", new { component, face_type = type });
        foreach (var f in r.GetProperty("faces").EnumerateArray())
            if (match(f)) return f.GetProperty("face").GetInt32();
        throw new Xunit.Sdk.XunitException($"no {type} face of {component} matches");
    }

    private Task<int> Cylinder(string component) => Face(component, "cylinder", _ => true);

    private Task<int> PlaneFacing(string component, double ny) => Face(component, "plane", f => Math.Abs(Arr(f.GetProperty("normal"))[1] - ny) < 1e-6);

    private static object FaceRef(string component, int face) => new { component, face };

    [LiveFact]
    public async Task A_pin_in_a_plate_hole_is_fully_defined_by_three_mates()
    {
        await using var asm = await sw.NewAssembly();
        var plate = await Insert(Plate);
        Assert.True(plate.GetProperty("fixed").GetBoolean());
        var pin = await Insert(Pin, 100, 50, 0);
        Assert.False(pin.GetProperty("fixed").GetBoolean());
        Near([0, 0, 0], Origin(await Component("plate-1")), 1e-6, "the plate's origin is where it was put, not its box centre");
        Near([100, 50, 0], Origin(await Component("pin-1")), 1e-6, "pin origin");

        var hole = await sw.Ok("get_component_faces", new { component = "plate-1", face_type = "cylinder" });
        Assert.Equal(1, hole.GetProperty("faces").GetArrayLength());
        Near(10, Num(hole.GetProperty("faces")[0], "radius"), 1e-6, "hole radius");
        Assert.Contains("Front Plane", hole.GetProperty("planes").EnumerateArray().Select(p => p.GetString()));

        await sw.Ok("add_mate", new { type = "concentric", first = FaceRef("plate-1", await Cylinder("plate-1")), second = FaceRef("pin-1", await Cylinder("pin-1")) });
        var m = await sw.Ok("add_mate", new
        {
            type = "coincident", alignment = "anti_aligned",
            first = FaceRef("plate-1", await PlaneFacing("plate-1", 1)), second = FaceRef("pin-1", await PlaneFacing("pin-1", -1)),
        });
        Near([0, 10, 0], Origin(await Component("pin-1")), 1e-6, "the pin stands on the plate, in the hole");
        Assert.Equal("under_defined", (await Component("pin-1")).GetProperty("definition").GetString());

        m = await sw.Ok("add_mate", new { type = "parallel", first = new { component = "pin-1", plane = "Front Plane" }, second = new { plane = "Front Plane" } });
        Assert.Equal("fully_defined", m.GetProperty("components")[0].GetProperty("definition").GetString());

        var check = await sw.Ok("check_assembly");
        Assert.Equal(2, check.GetProperty("fully_defined").GetInt32());
        Assert.Equal(3, check.GetProperty("mates").GetArrayLength());
        Assert.Equal(0, check.GetProperty("mates_in_error").GetInt32());
        Assert.Equal(0, check.GetProperty("interference_count").GetInt32());
        Near(PlateVolume + PinVolume, Num(check, "volume"), 0.01, "plate plus pin");
        Near([100, 50, 60], Arr(check.GetProperty("bounding_box").GetProperty("size")), 0.01, "plate 10 high plus 40 of pin above it");
    }

    [LiveFact]
    public async Task A_concentric_mate_with_locked_rotation_needs_only_one_more_mate()
    {
        await using var asm = await sw.NewAssembly();
        await Insert(Plate);
        await Insert(Pin, 0, 60, 0);
        await sw.Ok("add_mate", new { type = "concentric", lock_rotation = true, first = FaceRef("plate-1", await Cylinder("plate-1")), second = FaceRef("pin-1", await Cylinder("pin-1")) });
        var m = await sw.Ok("add_mate", new
        {
            type = "coincident", alignment = "anti_aligned",
            first = FaceRef("plate-1", await PlaneFacing("plate-1", 1)), second = FaceRef("pin-1", await PlaneFacing("pin-1", -1)),
        });
        Assert.Equal("fully_defined", m.GetProperty("components")[0].GetProperty("definition").GetString());

        // a mated pin cannot be moved away: it goes back and the reply says so
        string msg = await sw.Message("move_component", new { component = "pin-1", x = 50 });
        Assert.Contains("mates hold it", msg);
        Near([0, 10, 0], Origin(await Component("pin-1")), 1e-6, "the pin stays in the hole");
    }

    [LiveFact]
    public async Task A_distance_mate_can_be_edited_and_an_over_defining_mate_is_refused()
    {
        await using var asm = await sw.NewAssembly();
        await Insert(Plate);
        await Insert(Pin, 0, 80, 0);
        await sw.Ok("add_mate", new { type = "concentric", first = FaceRef("plate-1", await Cylinder("plate-1")), second = FaceRef("pin-1", await Cylinder("pin-1")) });
        int top = await PlaneFacing("plate-1", 1), bottom = await PlaneFacing("pin-1", -1);
        var d = await sw.Ok("add_mate", new { type = "distance", distance = 8, first = FaceRef("plate-1", top), second = FaceRef("pin-1", bottom) });
        string dist = d.GetProperty("mate").GetString()!;
        Near(18, Origin(await Component("pin-1"))[1], 1e-6, "8 above the plate's top");

        await sw.Ok("edit_mate", new { name = dist, distance = 20 });
        Near(30, Origin(await Component("pin-1"))[1], 1e-6, "20 above the plate's top");

        string err = await sw.Fails("add_mate", new { type = "coincident", first = FaceRef("plate-1", top), second = FaceRef("pin-1", bottom) });
        Assert.Contains("over define", err);
        var check = await sw.Ok("check_assembly");
        Assert.Equal(2, check.GetProperty("mates").GetArrayLength());
        Assert.Equal(0, check.GetProperty("mates_in_error").GetInt32());
        Assert.Equal(0, check.GetProperty("over_defined").GetInt32());

        await sw.Ok("remove_from_assembly", new { names = new[] { dist } });
        Assert.Single((await sw.Ok("check_assembly")).GetProperty("mates").EnumerateArray());
        var r = await sw.Ok("remove_from_assembly", new { names = new[] { "pin-1" } });
        Assert.Equal(1, r.GetProperty("mates_removed_with_components").GetInt32());
        Assert.Equal(1, r.GetProperty("components_left").GetInt32());
    }

    [LiveFact]
    public async Task Interference_is_found_and_a_turned_pin_is_placed_by_its_origin()
    {
        await using var asm = await sw.NewAssembly();
        await Insert(Plate);
        // upright pin through the solid plate at x = 30: overlaps a 10 mm length of it
        await Insert(Pin, 30, -10, 0);
        var check = await sw.Ok("check_assembly");
        Assert.Equal(1, check.GetProperty("interference_count").GetInt32());
        Near(Math.PI * 100 * 10, Num(check.GetProperty("interferences")[0], "volume"), 0.5, "pin section times plate thickness");

        // turned 90 about X the pin runs along +Z from its origin; centred in the plate's thickness it overlaps z 0..30
        var mv = await sw.Ok("move_component", new { component = "pin-1", x = 30, y = 5, z = 0, rotate_x = 90 });
        Near([90, 0, 0], Arr(mv.GetProperty("pose").GetProperty("rotation")), 1e-6, "rotation");
        var faces = await sw.Ok("get_component_faces", new { component = "pin-1", face_type = "cylinder" });
        Near([0, 0, 1], Arr(faces.GetProperty("faces")[0].GetProperty("axis")).Select(Math.Abs).ToArray(), 1e-6, "the pin's axis is along Z");

        double half = 5, r = 10;   // a circle of radius 10 cut by the slab |y| <= 5
        double section = 2 * (half * Math.Sqrt(r * r - half * half) + r * r * Math.Asin(half / r));
        check = await sw.Ok("check_assembly");
        Near(section * 30, Num(check.GetProperty("interferences")[0], "volume"), 0.5, "strip of the pin's section times 30");

        var fix = await sw.Ok("move_component", new { component = "pin-1", fixed_in_place = true });
        Assert.True(fix.GetProperty("fixed").GetBoolean());
    }

    [LiveFact]
    public async Task A_saved_assembly_goes_in_as_a_subassembly()
    {
        string sub = Path.Combine(_dir, "sub.sldasm");
        // saving renames the document, so it is closed here rather than by a TestPart
        await sw.NewAssembly();
        await Insert(Plate);
        await Insert(Pin, 0, 10, 0);
        await sw.Ok("save_document", new { filepath = sub });
        await sw.Ok("close_document", new { save = false });
        await using var asm = await sw.NewAssembly();
        var ins = await Insert(sub, 0, 0, 100);
        Assert.Equal("sub-1", ins.GetProperty("component").GetString());
        Assert.Equal("assembly", (await Component("sub-1")).GetProperty("kind").GetString());
        Near([0, 0, 100], Origin(await Component("sub-1")), 1e-6, "subassembly origin");
        Assert.Contains("planes", await sw.Fails("get_component_faces", new { component = "sub-1" }));
        Near(PlateVolume + PinVolume, Num(await sw.Ok("check_assembly"), "volume"), 0.01, "the subassembly's volume");
    }

    [LiveFact]
    public async Task Bad_assembly_requests_are_refused()
    {
        await using (var part = await sw.NewPart())
            Assert.Contains("not an assembly", await sw.Fails("insert_component", new { filepath = Pin }));

        await using var asm = await sw.NewAssembly();
        Assert.Contains("not found", await sw.Fails("insert_component", new { filepath = Path.Combine(_dir, "missing.sldprt") }));
        await Insert(Plate);
        await Insert(Pin, 0, 50, 0);
        Assert.Contains("same component", await sw.Fails("add_mate", new { type = "coincident", first = FaceRef("pin-1", 1), second = FaceRef("pin-1", 2) }));
        Assert.Contains("Unknown mate type", await sw.Fails("add_mate", new { type = "glue", first = FaceRef("plate-1", 1), second = FaceRef("pin-1", 1) }));
        Assert.Contains("faces 1-", await sw.Fails("add_mate", new { type = "coincident", first = FaceRef("plate-1", 99), second = FaceRef("pin-1", 1) }));
        Assert.Contains("needs distance", await sw.Fails("add_mate", new { type = "distance", first = FaceRef("plate-1", 1), second = FaceRef("pin-1", 1) }));
        Assert.Contains("No component", await sw.Fails("get_component_faces", new { component = "bolt-1" }));
        Assert.Contains("was not added", await sw.Fails("add_mate", new { type = "concentric", first = FaceRef("plate-1", await PlaneFacing("plate-1", 1)), second = FaceRef("pin-1", await PlaneFacing("pin-1", -1)) }));
        Assert.Empty((await sw.Ok("check_assembly")).GetProperty("mates").EnumerateArray());
    }

    // GitHub issue #17
    [LiveFact]
    public async Task Open_document_activates_a_part_that_is_already_open()
    {
        string asmPath = Path.Combine(_dir, $"open-{Guid.NewGuid():N}.sldasm");
        var first = await sw.Ok("open_document", new { filepath = Pin });
        Assert.False(first.GetProperty("already_open").GetBoolean());
        try
        {
            await sw.Ok("create_new_assembly");
            await Insert(Pin);
            await sw.Ok("save_document", new { filepath = asmPath });
            string asmTitle = (await sw.Ok("get_document_info")).GetProperty("title").GetString()!;

            // the pin is open in its own window and in the assembly, which is active: opening it again must bring it to the front
            var r = await sw.Ok("open_document", new { filepath = Pin });
            Assert.True(r.GetProperty("already_open").GetBoolean());
            var info = await sw.Ok("get_document_info");
            Assert.Equal("Part", info.GetProperty("type").GetString());
            Assert.Equal(r.GetProperty("active_document").GetString(), info.GetProperty("title").GetString());

            // and back to the assembly
            var back = await sw.Ok("open_document", new { filepath = asmPath });
            Assert.True(back.GetProperty("already_open").GetBoolean());
            Assert.Equal(asmTitle, (await sw.Ok("get_document_info")).GetProperty("title").GetString());
        }
        finally
        {
            // close the assembly, then the pin's own window, whatever the test got to (open_document now activates each)
            foreach (string path in new[] { asmPath, Pin })
                if (File.Exists(path))
                    try
                    {
                        await sw.Ok("open_document", new { filepath = path });
                        await sw.Ok("close_document", new { save = false });
                    }
                    catch (Exception) { /* cleanup only */ }
        }
    }
}
