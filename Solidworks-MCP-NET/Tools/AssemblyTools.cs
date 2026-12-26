using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Assemblies: insert parts and subassemblies, place them, mate them and check the result.
/// Found by testing on SolidWorks 2026:
/// - AddComponent5 only inserts a file that is loaded in memory, so a file that is not open is opened silently first and its
///   window closed again after the insert (the assembly keeps it loaded). Closing the window before the insert unloads it.
/// - AddComponent5 puts the centre of the part's bounding box at the given point, not its origin, so the component's
///   transform is set afterwards to put its origin where asked. The first component is fixed by SolidWorks.
/// - A transform's ArrayData is [x axis, y axis, z axis, origin, scale, 0, 0, 0]: row i is where the component's own
///   axis i points in the assembly.
/// - Faces from Component2.GetBody().GetFaces() can be selected for a mate with Select4(append, null data), but their
///   geometry (normals, surface parameters, boxes) is in the part's own coordinates.
/// - AddMate5 reports 1 for no error. An over-defining mate is still added (error 5) and puts the component into
///   over-defined (status 4), so a mate that is not clean is deleted again.
/// - Component2.GetConstrainedStatus: 2 under defined, 3 fully defined (or fixed), 4 over defined.
/// - Deleting a component deletes its mates too.
/// </summary>
[McpServerToolType]
public sealed class AssemblyTools(SolidWorksSession sw)
{
    private const string UnitDoc = "Length unit (mm, cm, m, inch, ft). Defaults to the current default unit.";
    private static readonly DispatchWrapper NoData = new(null);

    // swMateType_e
    private static readonly Dictionary<string, int> MateTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["coincident"] = 0, ["concentric"] = 1, ["perpendicular"] = 2, ["parallel"] = 3,
        ["tangent"] = 4, ["distance"] = 5, ["angle"] = 6,
    };
    // swMateAlign_e
    private static readonly Dictionary<string, int> Alignments = new(StringComparer.OrdinalIgnoreCase)
    {
        ["aligned"] = 0, ["anti_aligned"] = 1, ["closest"] = 2,
    };
    // swAddMateError_e
    private static string MateError(int code) => code switch
    {
        2 => "that mate type does not suit the selected faces or planes",
        3 => "the alignment does not suit the selection",
        4 => "the selection does not suit that mate type",
        5 => "it would over define the assembly (it conflicts with the existing mates or a fixed component)",
        _ => "SolidWorks refused the mate (check the faces or planes suit the mate type)",
    };

    internal static dynamic Asm(SolidWorksSession sw, dynamic app)
    {
        dynamic doc = sw.ActiveDoc(app);
        if ((int)doc.Com("GetType")! != 2)
            throw new SwException("The active document is not an assembly. Use create_new_assembly, or open_document on a .sldasm.");
        return doc;
    }

    /// <summary>Top-level components (GetComponents(true)).</summary>
    private static List<dynamic> Components(dynamic asm)
    {
        var list = new List<dynamic>();
        if (asm.GetComponents(true) is object[] cs) foreach (object c in cs) list.Add(c);
        return list;
    }

    private static dynamic Component(dynamic asm, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new SwException("Name the component (from list_components), e.g. 'pin-1'.");
        var names = new List<string>();
        foreach (dynamic c in Components(asm))
        {
            string n = c.Name2;
            if (string.Equals(n, name.Trim(), StringComparison.OrdinalIgnoreCase)) return c;
            names.Add(n);
        }
        throw new SwException($"No component '{name}'. The assembly has: {(names.Count == 0 ? "no components" : string.Join(", ", names))}.");
    }

    internal static string Definition(dynamic comp)
    {
        try
        {
            return (int)comp.GetConstrainedStatus() switch { 2 => "under_defined", 3 => "fully_defined", 4 => "over_defined", _ => "unknown" };
        }
        catch { return "unknown"; }
    }

    private static bool IsFixed(dynamic comp) { try { return (bool)comp.IsFixed(); } catch { return false; } }

    // ---- transforms ----

    private static double[] Xform(dynamic comp) => (double[])comp.Transform2.ArrayData;

    /// <summary>Transform data for a component placed with its origin at (x, y, z), turned about the assembly X, then Y, then Z axis (degrees).</summary>
    private static double[] Placement(double x, double y, double z, double rx, double ry, double rz)
    {
        static double[,] Rot(int axis, double deg)
        {
            double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            return axis switch
            {
                0 => new[,] { { 1, 0, 0 }, { 0, c, -s }, { 0, s, c } },
                1 => new[,] { { c, 0, s }, { 0, 1, 0 }, { -s, 0, c } },
                _ => new[,] { { c, -s, 0 }, { s, c, 0 }, { 0, 0, 1 } },
            };
        }
        static double[,] Mul(double[,] a, double[,] b)
        {
            var r = new double[3, 3];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) for (int k = 0; k < 3; k++) r[i, j] += a[i, k] * b[k, j];
            return r;
        }
        var m = Mul(Rot(2, rz), Mul(Rot(1, ry), Rot(0, rx)));   // X first, then Y, then Z, about fixed axes
        var d = new double[16];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) d[3 * i + j] = Math.Abs(m[j, i]) < 1e-12 ? 0 : m[j, i]; // row i = image of axis i
        d[9] = x; d[10] = y; d[11] = z; d[12] = 1;
        return d;
    }

    /// <summary>Rotation angles (degrees, X then Y then Z about fixed axes) of a transform, the inverse of Placement.</summary>
    private static double[] Angles(double[] t)
    {
        // R[j][i] = t[3i + j]; R = Rz Ry Rx
        double r20 = t[2], r21 = t[5], r22 = t[8], r10 = t[1], r00 = t[0];
        double ry = Math.Asin(Math.Clamp(-r20, -1, 1));
        double rx, rz;
        if (Math.Abs(Math.Cos(ry)) > 1e-9) { rx = Math.Atan2(r21, r22); rz = Math.Atan2(r10, r00); }
        else { rx = Math.Atan2(-t[7], t[4]); rz = 0; }
        return [rx * 180 / Math.PI, ry * 180 / Math.PI, rz * 180 / Math.PI];
    }

    private static object Pose(dynamic comp, double k)
    {
        double[] t = Xform(comp);
        double[] a = Angles(t);
        return new
        {
            origin = new[] { R(t[9] / k), R(t[10] / k), R(t[11] / k) },
            rotation = new[] { R(a[0]), R(a[1]), R(a[2]) },
        };
    }

    private static double R(double v) { double r = Math.Round(v, 3); return r == 0 ? 0 : r; }   // no -0

    private static void SetPose(dynamic app, dynamic comp, double[] data) => comp.Transform2 = app.GetMathUtility().CreateTransform(data);

    private static void SetFixed(dynamic asm, dynamic comp, bool fix)
    {
        if (IsFixed(comp) == fix) return;
        asm.ClearSelection2(true);
        comp.Select4(false, NoData, false);
        if (fix) asm.FixComponent(); else asm.UnfixComponent();
        asm.ClearSelection2(true);
    }

    // ---- tools ----

    [McpServerTool(Name = "insert_component"), Description(
        "Insert a saved part (.sldprt) or subassembly (.sldasm) into the active assembly, with its origin at (x, y, z) in the assembly " +
        "and optionally turned (rotate_x, then rotate_y, then rotate_z, degrees about the assembly axes). The same file can be inserted " +
        "several times (pin-1, pin-2...). The first component is fixed by SolidWorks; later ones float until mated. Save a new part " +
        "with save_document before inserting it. Then position it with add_mate (preferred) or move_component, and check with check_assembly.")]
    public string InsertComponent(
        [Description("Absolute path of the .sldprt or .sldasm file")] string filepath,
        double x = 0, double y = 0, double z = 0,
        [Description("Turn about the assembly X axis, degrees (applied first)")] double rotate_x = 0,
        [Description("Turn about the assembly Y axis, degrees (applied second)")] double rotate_y = 0,
        [Description("Turn about the assembly Z axis, degrees (applied last)")] double rotate_z = 0,
        [Description("true to fix it in place, false to let it float. Default: SolidWorks' choice (the first component is fixed)")] bool? fixed_in_place = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        dynamic asm = Asm(sw, app);
        if (string.IsNullOrWhiteSpace(filepath)) throw new SwException("Give the file path of the part or subassembly.");
        string path = Path.GetFullPath(filepath.Trim());
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not ".sldprt" and not ".sldasm") throw new SwException("insert_component takes a .sldprt or .sldasm file.");
        if (!File.Exists(path)) throw new SwException($"File not found: {path}. A new part must be saved (save_document) before it can be inserted.");
        string asmPath = asm.GetPathName();
        if (!string.IsNullOrEmpty(asmPath) && string.Equals(Path.GetFullPath(asmPath), path, StringComparison.OrdinalIgnoreCase))
            throw new SwException("An assembly cannot be inserted into itself.");

        // AddComponent5 needs the file in memory: open it silently and hidden if it is not, and close it after the insert.
        // Hidden, because SolidWorks 2026 never gives back what a document window took (about 12 threads and 110 handles
        // each), so a visible open per insert would wear SolidWorks down over a session.
        string? openedTitle = null;
        if (app.GetOpenDocumentByName(path) is null)
        {
            int docType = ext == ".sldasm" ? 2 : 1;
            int errors = 0, warnings = 0;
            dynamic? opened;
            app.DocumentVisible(false, docType);
            try { opened = app.OpenDoc6(path, docType, 1, "", ref errors, ref warnings); }   // 1 = silent
            finally { app.DocumentVisible(true, docType); }
            if (opened is null) throw new SwException($"SolidWorks could not open {path} (errors={errors}).");
            openedTitle = opened.GetTitle();
        }
        dynamic? comp;
        try
        {
            comp = asm.AddComponent5(path, 0, "", false, "", 0.0, 0.0, 0.0);
        }
        finally
        {
            if (openedTitle is not null) app.CloseDoc(openedTitle);
        }
        if (comp is null) throw new SwException($"SolidWorks did not insert {Path.GetFileName(path)}.");

        double k = Units.Meters(1, unit);
        SetPose(app, comp, Placement(x * k, y * k, z * k, rotate_x, rotate_y, rotate_z));
        if (fixed_in_place is bool f) SetFixed(asm, comp, f);
        asm.EditRebuild3();
        asm.ClearSelection2(true);

        string name = comp.Name2;
        bool isFixed = IsFixed(comp);
        string msg = $"Inserted {name}{(isFixed ? ", fixed in place" : ", floating (mate it with add_mate)")}.";
        return (msg, (object?)new
        {
            component = name, file = path, @fixed = isFixed, definition = Definition(comp),
            pose = Pose(comp, k), unit = Units.Label(unit), components = Components(asm).Count,
        });
    }));

    [McpServerTool(Name = "move_component"), Description(
        "Move or turn a component of the active assembly: its origin goes to (x, y, z) and it is turned rotate_x, then rotate_y, then " +
        "rotate_z degrees about the assembly axes (omitted values keep the current ones). Also fixes or frees it (fixed_in_place). " +
        "Mates win over a move: a mated component goes back where its mates hold it, so remove the mate or use add_mate to place it.")]
    public string MoveComponent(
        [Description("Component name from list_components, e.g. pin-1")] string component,
        double? x = null, double? y = null, double? z = null,
        [Description("Turn about the assembly X axis, degrees (applied first)")] double? rotate_x = null,
        [Description("Turn about the assembly Y axis, degrees (applied second)")] double? rotate_y = null,
        [Description("Turn about the assembly Z axis, degrees (applied last)")] double? rotate_z = null,
        [Description("true to fix it in place, false to let it float")] bool? fixed_in_place = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        dynamic asm = Asm(sw, app);
        dynamic comp = Component(asm, component);
        double k = Units.Meters(1, unit);
        bool moves = x is not null || y is not null || z is not null || rotate_x is not null || rotate_y is not null || rotate_z is not null;
        if (!moves && fixed_in_place is null) throw new SwException("Give a new position (x, y, z), a rotation, or fixed_in_place.");

        double[] want = [];
        if (moves)
        {
            double[] t = Xform(comp);
            double[] a = Angles(t);
            want = Placement(x is double vx ? vx * k : t[9], y is double vy ? vy * k : t[10], z is double vz ? vz * k : t[11],
                rotate_x ?? a[0], rotate_y ?? a[1], rotate_z ?? a[2]);
            bool wasFixed = IsFixed(comp);
            SetPose(app, comp, want);
            asm.EditRebuild3();
            if (wasFixed && fixed_in_place is null) SetFixed(asm, comp, true);
        }
        if (fixed_in_place is bool f) SetFixed(asm, comp, f);
        asm.EditRebuild3();

        string name = comp.Name2;
        string msg = $"{name} {(moves ? "moved" : "updated")}{(IsFixed(comp) ? ", fixed in place" : "")}.";
        if (moves)
        {
            double[] got = Xform(comp);
            double off = 0;
            for (int i = 0; i < 12; i++) off = Math.Max(off, Math.Abs(got[i] - want[i]));
            if (off > 1e-6) msg += " Its mates hold it elsewhere, so it went back: remove or edit those mates to move it.";
        }
        return (msg, (object?)new { component = name, @fixed = IsFixed(comp), definition = Definition(comp), pose = Pose(comp, k), unit = Units.Label(unit) });
    }));

    [McpServerTool(Name = "list_components"), Description(
        "List the components of the active assembly (top level): name (use it in add_mate and the other assembly tools), file, part or " +
        "assembly, fixed, definition (under_defined: can still move; fully_defined; over_defined: conflicting mates), suppressed, and " +
        "pose: origin in the assembly and rotation (degrees about X, then Y, then Z).")]
    public string ListComponents([Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic asm = Asm(sw, app);
        double k = Units.Meters(1, unit);
        var list = new List<object>();
        foreach (dynamic c in Components(asm))
        {
            string path = "";
            try { path = c.GetPathName(); } catch { }
            bool suppressed = false;
            try { suppressed = (bool)c.IsSuppressed(); } catch { }
            list.Add(new
            {
                name = (string)c.Name2, file = path,
                kind = path.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) ? "assembly" : "part",
                @fixed = IsFixed(c), definition = Definition(c), suppressed, pose = Pose(c, k),
            });
        }
        return ($"{list.Count} component(s). Lengths in {Units.Label(unit)}.", (object?)new { count = list.Count, unit = Units.Label(unit), components = list });
    }));

    /// <summary>The faces of a part component, in a fixed order (body by body), as GetFaces gives them.</summary>
    private static List<dynamic> Faces(dynamic comp)
    {
        var faces = new List<dynamic>();
        object[]? bodies = null;
        try { bodies = comp.GetBodies2(0) as object[]; } catch { }   // swSolidBody
        if (bodies is null && comp.GetBody() is { } single) bodies = [single];
        if (bodies is null) return faces;
        foreach (dynamic b in bodies)
            if (b.GetFaces() is object[] fs) foreach (object f in fs) faces.Add(f);
        return faces;
    }

    private static List<string> Planes(dynamic comp)
    {
        var planes = new List<string>();
        try
        {
            for (dynamic? f = comp.FirstFeature(); f is not null; f = f.GetNextFeature())
                if ((string)f.GetTypeName2() == "RefPlane") planes.Add((string)f.Name);
        }
        catch { /* a suppressed or lightweight component has no features to read */ }
        return planes;
    }

    // IFace2.GetSurface().Identity(): swSurfaceTypes_e
    private static string SurfaceName(int id) => id switch
    {
        4001 => "plane", 4002 => "cylinder", 4003 => "cone", 4004 => "sphere", 4005 => "torus", 4006 => "spline", _ => "other",
    };

    [McpServerTool(Name = "get_component_faces"), Description(
        "List the faces of a part component in the active assembly, numbered for add_mate (face: n), in assembly coordinates: type " +
        "(plane, cylinder, cone, sphere, torus, spline), area, a point on the face, the outward normal of a plane, the axis and " +
        "radius of a cylinder. Also lists the component's reference planes (Front Plane...), which add_mate takes by name. Use it to " +
        "pick, for example, the hole of one part and the shaft of another for a concentric mate.")]
    public string ComponentFaces(
        [Description("Component name from list_components, e.g. pin-1")] string component,
        [Description("Only faces of this type: plane | cylinder | cone | sphere | torus | spline. Omit for all")] string? face_type = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic asm = Asm(sw, app);
        dynamic comp = Component(asm, component);
        double k = Units.Meters(1, unit);
        dynamic mu = app.GetMathUtility();
        dynamic xf = comp.Transform2;
        double[] Pt(double[] p) { var r = (double[])mu.CreatePoint(new[] { p[0], p[1], p[2] }).MultiplyTransform(xf).ArrayData; return [R(r[0] / k), R(r[1] / k), R(r[2] / k)]; }
        double[] Dir(double[] v) { var r = (double[])mu.CreateVector(new[] { v[0], v[1], v[2] }).MultiplyTransform(xf).ArrayData; return [R(r[0]), R(r[1]), R(r[2])]; }

        var faces = Faces(comp);
        if (faces.Count == 0)
            throw new SwException($"{(string)comp.Name2} has no faces to list: it is a subassembly or suppressed. Mate a subassembly by its planes ({string.Join(", ", Planes(comp))}).");
        var list = new List<object>();
        for (int i = 0; i < faces.Count; i++)
        {
            dynamic f = faces[i];
            dynamic s = f.GetSurface();
            string type = SurfaceName((int)s.Identity());
            if (face_type is not null && !string.Equals(type, face_type.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            var box = (double[])f.GetBox();
            var on = (double[])f.GetClosestPointOn((box[0] + box[3]) / 2, (box[1] + box[4]) / 2, (box[2] + box[5]) / 2);
            double[]? normal = null, axis = null, axisPoint = null;
            double? radius = null;
            if (type == "plane") normal = Dir((double[])f.Normal);
            if (type == "cylinder")
            {
                var cp = (double[])s.CylinderParams;   // origin xyz, axis xyz, radius
                axisPoint = Pt(cp[..3]); axis = Dir(cp[3..6]); radius = R(cp[6] / k);
            }
            list.Add(new
            {
                face = i + 1, type, area = Math.Round((double)f.GetArea() / (k * k), 3), point = Pt(on),
                normal, axis, axis_point = axisPoint, radius,
            });
        }
        return ($"{(string)comp.Name2}: {list.Count} face(s){(face_type is null ? "" : $" of type {face_type}")} of {faces.Count}. Lengths in {Units.Label(unit)}.",
            (object?)new { component = (string)comp.Name2, unit = Units.Label(unit), planes = Planes(comp), faces = list });
    }));

    /// <summary>Mate features in tree order.</summary>
    private static List<dynamic> Mates(dynamic asm)
    {
        var mates = new List<dynamic>();
        for (dynamic? f = asm.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            if ((string)f.GetTypeName2() != "MateGroup") continue;
            for (dynamic? m = f.GetFirstSubFeature(); m is not null; m = m.GetNextSubFeature()) mates.Add(m);
        }
        return mates;
    }

    private static (object Info, bool InError) MateInfo(dynamic m)
    {
        string type = m.GetTypeName2();
        int? mt = null;
        var comps = new List<string>();
        try
        {
            dynamic mate = m.GetSpecificFeature2();
            mt = (int)mate.Type;
            for (int i = 0; i < (int)mate.GetMateEntityCount(); i++)
            {
                dynamic? rc = mate.MateEntity(i).ReferenceComponent;
                comps.Add(rc is null ? "(assembly)" : (string)rc.Name2);
            }
        }
        catch { /* not a standard mate */ }
        int error = 0;
        try { error = (int)m.GetErrorCode(); } catch { }
        bool suppressed = false;
        try { suppressed = (bool)m.IsSuppressed(); } catch { }
        string kind = mt is int t && MateTypes.FirstOrDefault(p => p.Value == t).Key is { } key ? key : type;
        return (new { name = (string)m.Name, type = kind, components = comps, in_error = error != 0, error_code = error, suppressed }, error != 0);
    }

    private static void DeleteFeature(dynamic asm, dynamic feature)
    {
        asm.ClearSelection2(true);
        feature.Select2(false, 0);
        asm.EditDelete();
        asm.ClearSelection2(true);
    }

    [McpServerTool(Name = "add_mate"), Description(
        "Mate two components of the active assembly. Each side is a face of a component (component + face number from " +
        "get_component_faces) or a reference plane (plane, with component for that component's plane, or alone for the assembly's own " +
        "Front/Top/Right Plane). Types: coincident (faces or planes flush), concentric (two cylinders on one axis: a shaft in a hole), " +
        "parallel, perpendicular, tangent, distance (needs distance), angle (needs angle, degrees). flip puts a distance on the other " +
        "side; alignment is aligned, anti_aligned (normals opposed: two parts face to face) or closest (default). A mate that fails or " +
        "over defines the assembly is removed again and the call fails. A part is fully placed once it reports fully_defined: for a " +
        "pin in a hole, concentric + coincident, and a third mate (planes parallel or an angle) to stop it turning.")]
    public string AddMate(
        [Description("coincident | concentric | parallel | perpendicular | tangent | distance | angle")] string type,
        [Description("The first side")] MateRef first,
        [Description("The second side")] MateRef second,
        [Description("distance: the gap between the two sides")] double? distance = null,
        [Description("angle: degrees between the two sides, 0-180")] double? angle = null,
        [Description("distance and angle: measure to the other side")] bool flip = false,
        [Description("aligned | anti_aligned | closest (default)")] string alignment = "closest",
        [Description("concentric: also stop the rotation about the shared axis")] bool lock_rotation = false,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        if (!MateTypes.TryGetValue(type?.Trim() ?? "", out int mateType)) throw new SwException($"Unknown mate type '{type}'. Use {string.Join(", ", MateTypes.Keys)}.");
        if (!Alignments.TryGetValue(alignment?.Trim() ?? "", out int align)) throw new SwException($"Unknown alignment '{alignment}'. Use aligned, anti_aligned or closest.");
        double dist = 0, ang = 0;
        if (mateType == 5)
        {
            if (distance is not double d || d < 0) throw new SwException("A distance mate needs distance (0 or more).");
            dist = Units.Meters(d, unit);
        }
        else if (distance is not null) throw new SwException("distance is only for a distance mate.");
        if (mateType == 6)
        {
            if (angle is not double a || a < 0 || a > 180) throw new SwException("An angle mate needs angle, 0-180 degrees.");
            ang = a * Math.PI / 180;
        }
        else if (angle is not null) throw new SwException("angle is only for an angle mate.");
        if (first is null || second is null) throw new SwException("Give both sides: first and second.");

        dynamic asm = Asm(sw, app);
        first.Check("first"); second.Check("second");
        if (first.Component is not null && second.Component is not null &&
            string.Equals(first.Component.Trim(), second.Component.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new SwException("Both sides are on the same component: a mate joins two different components (or a component and the assembly).");
        if (first.Component is null && second.Component is null) throw new SwException("Both sides are assembly planes: at least one side must be on a component.");

        var before = new HashSet<string>();
        foreach (dynamic m in Mates(asm)) before.Add((string)m.Name);
        var overBefore = new HashSet<string>();
        foreach (dynamic c in Components(asm)) if (Definition(c) == "over_defined") overBefore.Add((string)c.Name2);

        asm.ClearSelection2(true);
        Select(asm, first, false);
        Select(asm, second, true);
        int err = 0;
        dynamic? mate = asm.AddMate5(mateType, align, flip, dist, 0.0, 0.0, 1.0, 1.0, ang, 0.0, 0.0, false, lock_rotation, 0, ref err);
        asm.ClearSelection2(true);
        asm.EditRebuild3();

        dynamic? added = null;
        foreach (dynamic m in Mates(asm)) if (!before.Contains((string)m.Name)) added = m;
        string? problem = null;
        if (mate is null || added is null) problem = MateError(err);
        else if (err != 1) problem = MateError(err);
        else
        {
            int code = 0;
            try { code = (int)added.GetErrorCode(); } catch { }
            if (code != 0) problem = $"the mate is in error after the rebuild (code {code})";
            else
                foreach (dynamic c in Components(asm))
                    if (Definition(c) == "over_defined" && !overBefore.Contains((string)c.Name2)) { problem = MateError(5); break; }
        }
        if (problem is not null)
        {
            if (added is not null) { DeleteFeature(asm, added); asm.EditRebuild3(); }
            throw new SwException($"The {type} mate was not added: {problem}. The assembly is as it was.");
        }

        double k = Units.Meters(1, unit);
        var sides = new List<object>();
        foreach (var r in new[] { first, second })
            if (r.Component is not null)
            {
                dynamic c = Component(asm, r.Component);
                sides.Add(new { component = (string)c.Name2, definition = Definition(c), pose = Pose(c, k) });
            }
        string name = added!.Name;
        return ($"Added {name}.", (object?)new { mate = name, type = type!.Trim().ToLowerInvariant(), components = sides, unit = Units.Label(unit) });
    }));

    private static void Select(dynamic asm, MateRef r, bool append)
    {
        string what = r.Describe();
        if (r.Face is int n)
        {
            dynamic comp = Component(asm, r.Component);
            var faces = Faces(comp);
            if (faces.Count == 0) throw new SwException($"{what}: {(string)comp.Name2} has no faces (a subassembly is mated by its planes).");
            if (n < 1 || n > faces.Count) throw new SwException($"{what}: {(string)comp.Name2} has faces 1-{faces.Count}.");
            if (!(bool)faces[n - 1].Select4(append, NoData)) throw new SwException($"{what}: the face could not be selected.");
            return;
        }
        string plane = r.Plane!.Trim();
        if (r.Component is null)
        {
            if (!(bool)asm.Extension.SelectByID2(plane, "PLANE", 0.0, 0.0, 0.0, append, 0, NoData, 0))
                throw new SwException($"{what}: the assembly has no plane '{plane}'.");
            return;
        }
        dynamic c2 = Component(asm, r.Component);
        dynamic? feat = null;
        try { feat = c2.FeatureByName(plane); } catch { }
        if (feat is null || (string)feat.GetTypeName2() != "RefPlane")
            throw new SwException($"{what}: {(string)c2.Name2} has no plane '{plane}'. Its planes: {string.Join(", ", Planes(c2))}.");
        if (!(bool)feat.Select2(append, 0))
        {
            string asmName = Path.GetFileNameWithoutExtension((string)asm.GetTitle());
            if (!(bool)asm.Extension.SelectByID2($"{plane}@{(string)c2.Name2}@{asmName}", "PLANE", 0.0, 0.0, 0.0, append, 0, NoData, 0))
                throw new SwException($"{what}: the plane could not be selected.");
        }
    }

    [McpServerTool(Name = "edit_mate"), Description(
        "Change the distance of a distance mate or the angle of an angle mate in the active assembly (names from check_assembly). If the " +
        "new value puts a mate into error, the old value is put back and the call fails. To change the type, the faces or the side, " +
        "remove the mate (remove_from_assembly) and add it again.")]
    public string EditMate(
        [Description("Mate name, e.g. Distance1 or Angle1")] string name,
        [Description("distance mate: the new distance")] double? distance = null,
        [Description("angle mate: the new angle, degrees 0-180")] double? angle = null,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        if (unit is not null && !Units.IsValid(unit)) throw new SwException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        if ((distance is null) == (angle is null)) throw new SwException("Give the new distance or the new angle.");
        dynamic asm = Asm(sw, app);
        dynamic? feat = null;
        foreach (dynamic m in Mates(asm)) if (string.Equals((string)m.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase)) feat = m;
        if (feat is null) throw new SwException($"No mate '{name}'. Use check_assembly to list the mates.");
        int type = -1;
        try { type = (int)feat.GetSpecificFeature2().Type; } catch { }
        double value;
        if (distance is double d)
        {
            if (type != 5) throw new SwException($"{(string)feat.Name} is not a distance mate.");
            if (d < 0) throw new SwException("The distance must be 0 or more.");
            value = Units.Meters(d, unit);
        }
        else
        {
            if (type != 6) throw new SwException($"{(string)feat.Name} is not an angle mate.");
            if (angle is < 0 or > 180) throw new SwException("The angle must be 0-180 degrees.");
            value = angle!.Value * Math.PI / 180;
        }
        dynamic? dim = asm.Parameter($"D1@{(string)feat.Name}");
        if (dim is null) throw new SwException($"{(string)feat.Name} has no dimension to change.");
        double old = dim.SystemValue;
        dim.SystemValue = value;
        asm.EditRebuild3();
        var bad = new List<string>();
        foreach (dynamic m in Mates(asm)) { int c = 0; try { c = (int)m.GetErrorCode(); } catch { } if (c != 0) bad.Add((string)m.Name); }
        if (bad.Count > 0)
        {
            dim.SystemValue = old;
            asm.EditRebuild3();
            throw new SwException($"That value puts {string.Join(", ", bad)} into error, so the old value was put back.");
        }
        string shown = distance is not null ? $"{distance}{Units.Label(unit)}" : $"{angle}°";
        return ($"{(string)feat.Name} set to {shown}.", (object?)new { mate = (string)feat.Name, distance, angle, unit = Units.Label(unit) });
    }));

    [McpServerTool(Name = "remove_from_assembly"), Description(
        "Remove components or mates from the active assembly by name (from list_components and check_assembly). Removing a component " +
        "also removes its mates; the files on disk are not touched.")]
    public string Remove([Description("Component names (pin-1) and mate names (Concentric1)")] List<string> names) => Reply.Do(() => sw.Run(app =>
    {
        if (names is null || names.Count == 0) throw new SwException("Name at least one component or mate.");
        dynamic asm = Asm(sw, app);
        var comps = new List<dynamic>();
        var mates = new List<dynamic>();
        var missing = new List<string>();
        foreach (string raw in names)
        {
            string n = raw?.Trim() ?? "";
            dynamic? hit = null;
            foreach (dynamic c in Components(asm)) if (string.Equals((string)c.Name2, n, StringComparison.OrdinalIgnoreCase)) hit = c;
            if (hit is not null) { comps.Add(hit); continue; }
            foreach (dynamic m in Mates(asm)) if (string.Equals((string)m.Name, n, StringComparison.OrdinalIgnoreCase)) hit = m;
            if (hit is not null) mates.Add(hit); else missing.Add(n);
        }
        if (missing.Count > 0) throw new SwException($"Not found: {string.Join(", ", missing)}. Nothing was removed.");

        int matesBefore = Mates(asm).Count;
        var removedMates = new List<string>();
        foreach (dynamic m in mates) { removedMates.Add((string)m.Name); DeleteFeature(asm, m); }
        var removedComps = new List<string>();
        foreach (dynamic c in comps)
        {
            string cn = c.Name2;
            asm.ClearSelection2(true);
            c.Select4(false, NoData, false);
            if (!(bool)asm.Extension.DeleteSelection2(0)) throw new SwException($"SolidWorks did not remove {cn}.");
            removedComps.Add(cn);
        }
        asm.ClearSelection2(true);
        asm.EditRebuild3();
        int alsoRemoved = matesBefore - removedMates.Count - Mates(asm).Count;
        return ($"Removed {removedComps.Count} component(s) and {removedMates.Count} mate(s){(alsoRemoved > 0 ? $"; {alsoRemoved} mate(s) of the removed components went with them" : "")}.",
            (object?)new { components = removedComps, mates = removedMates, mates_removed_with_components = Math.Max(0, alsoRemoved), components_left = Components(asm).Count });
    }));

    [McpServerTool(Name = "check_assembly"), Description(
        "One-call check of the active assembly: each component's definition (under_defined, fully_defined, over_defined) and whether " +
        "it is fixed; every mate with its components and whether it is in error; interferences (pairs of components whose solids " +
        "overlap, with the overlap volume); total volume, mass and bounding box. A finished assembly has no mates in error, no " +
        "over-defined components and no interferences unless they are intended (a press fit).")]
    public string CheckAssembly(
        [Description("Run interference detection (default true; slower on large assemblies)")] bool interference = true,
        [Description(UnitDoc)] string? unit = null) => Reply.Do(() => sw.Run(app =>
    {
        dynamic asm = Asm(sw, app);
        asm.EditRebuild3();
        double k = Units.Meters(1, unit);
        var comps = new List<object>();
        int under = 0, full = 0, over = 0;
        foreach (dynamic c in Components(asm))
        {
            string def = Definition(c);
            if (def == "under_defined") under++; else if (def == "fully_defined") full++; else if (def == "over_defined") over++;
            comps.Add(new { name = (string)c.Name2, @fixed = IsFixed(c), definition = def });
        }
        var mates = new List<object>();
        int inError = 0;
        foreach (dynamic m in Mates(asm)) { (object info, bool bad) = MateInfo((object)m); mates.Add(info); if (bad) inError++; }

        List<object>? clashes = null;
        if (interference && comps.Count > 1)
        {
            clashes = [];
            dynamic idm = asm.InterferenceDetectionManager;
            try
            {
                if ((int)idm.GetInterferenceCount() > 0 && idm.GetInterferences() is object[] list)
                    foreach (dynamic it in list)
                    {
                        var names = new List<string>();
                        if (it.Components is object[] cs) foreach (dynamic c in cs) names.Add((string)c.Name2);
                        clashes.Add(new { components = names, volume = Math.Round((double)it.Volume / (k * k * k), 3) });
                    }
            }
            finally { idm.Done(); }
        }

        double? volume = null, mass = null;
        try { dynamic mp = asm.Extension.CreateMassProperty(); volume = Math.Round((double)mp.Volume / (k * k * k), 3); mass = Math.Round((double)mp.Mass, 6); } catch { }
        object? box = null;
        try
        {
            var b = ((Array)asm.GetBox(0)).Cast<object>().Select(Convert.ToDouble).ToArray();
            box = new { min = new[] { R(b[0] / k), R(b[1] / k), R(b[2] / k) }, max = new[] { R(b[3] / k), R(b[4] / k), R(b[5] / k) },
                size = new[] { R((b[3] - b[0]) / k), R((b[4] - b[1]) / k), R((b[5] - b[2]) / k) } };
        }
        catch { }

        string msg = $"{comps.Count} component(s): {full} fully defined, {under} under defined, {over} over defined; {mates.Count} mate(s), {inError} in error";
        msg += clashes is null ? "." : $"; {clashes.Count} interference(s).";
        return (msg, (object?)new
        {
            title = (string)asm.GetTitle(), unit = Units.Label(unit),
            component_count = comps.Count, fully_defined = full, under_defined = under, over_defined = over,
            mates_in_error = inError, interference_count = clashes?.Count,
            volume, mass_kg = mass, bounding_box = box,
            components = comps, mates, interferences = clashes,
        });
    }));
}

/// <summary>One side of a mate: a face of a component, a plane of a component, or a plane of the assembly.</summary>
public sealed class MateRef
{
    [JsonPropertyName("component"), Description("Component name, e.g. pin-1. Omit for an assembly plane")]
    public string? Component { get; set; }

    [JsonPropertyName("face"), Description("Face number from get_component_faces (needs component)")]
    public int? Face { get; set; }

    [JsonPropertyName("plane"), Description("Reference plane name, e.g. Front Plane: the component's, or the assembly's when component is omitted")]
    public string? Plane { get; set; }

    internal string Describe() => Face is int f ? $"face {f} of {Component}" : Component is null ? $"assembly plane '{Plane}'" : $"plane '{Plane}' of {Component}";

    internal void Check(string side)
    {
        if (Component is not null && string.IsNullOrWhiteSpace(Component)) Component = null;
        if (Plane is not null && string.IsNullOrWhiteSpace(Plane)) Plane = null;
        if ((Face is null) == (Plane is null)) throw new SwException($"{side}: give a face (with component) or a plane.");
        if (Face is not null && Component is null) throw new SwException($"{side}: a face needs its component.");
    }
}
