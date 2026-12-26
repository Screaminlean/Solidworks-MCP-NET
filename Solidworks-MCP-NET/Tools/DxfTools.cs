using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>Read DXF files as exact geometry, and export parts/drawings from SolidWorks to DXF or DWG.</summary>
[McpServerToolType]
public sealed class DxfTools(SolidWorksSession sw)
{
    private const int MaxFileBytes = 50 * 1024 * 1024;

    [McpServerTool(Name = "read_dxf"), Description(
        "Read a DXF file and return its exact geometry: DXF version and units, layers, bounding box, entity counts, the closed contours it forms, and each entity with coordinates " +
        "(LINE, ARC, CIRCLE, LWPOLYLINE/POLYLINE; other types are only counted). Use it to rebuild a part from a DXF: far more exact than reading a drawing image. " +
        "Needs no SolidWorks. DWG files cannot be read directly: save them as DXF first (or open them in SolidWorks and use export_dxf). ASCII DXF only.")]
    public string Read(
        [Description("Absolute path to a .dxf file on this machine")] string path,
        [Description("Length unit for the numbers. Defaults to the current default unit.")] string? unit = null,
        [Description("Maximum entities to list (default 300; counts, loops and bounding box always cover everything)")] int max_entities = 300)
        => Reply.Do(() =>
    {
        if (string.IsNullOrWhiteSpace(path)) throw new SwException("Give the absolute path of a .dxf file.");
        if (path.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
            throw new SwException("DWG is a binary format this tool cannot read. Save it as DXF (from SolidWorks, AutoCAD or similar) and pass the .dxf.");
        if (!path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase)) throw new SwException("The file must be a .dxf.");
        if (!File.Exists(path)) throw new SwException($"File not found: {path}");
        if (new FileInfo(path).Length > MaxFileBytes) throw new SwException("The DXF is larger than 50 MB.");

        DxfModel m = DxfParser.Parse(path);
        double toMm = m.UnitsToMm ?? 1.0;                       // unitless files are taken as millimetres
        double k = toMm / (Units.Meters(1, unit) * 1000.0);     // DXF unit -> requested unit
        double R(double v) => Math.Round(v * k, 4) + 0.0;
        double[] P(double x, double y) => [R(x), R(y)];

        var counts = m.Entities.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count());
        foreach (var kv in m.OtherCounts) counts[kv.Key] = counts.GetValueOrDefault(kv.Key) + kv.Value;

        var listed = m.Entities.Take(Math.Clamp(max_entities, 0, 5000)).Select(e =>
        {
            var d = new Dictionary<string, object?> { ["type"] = e.Kind, ["layer"] = e.Layer };
            switch (e.Kind)
            {
                case "LINE": d["start"] = P(e.X1, e.Y1); d["end"] = P(e.X2, e.Y2); break;
                case "CIRCLE": d["center"] = P(e.X1, e.Y1); d["radius"] = R(e.Radius); break;
                case "ARC": d["center"] = P(e.X1, e.Y1); d["radius"] = R(e.Radius); d["start_angle"] = Math.Round(e.A0, 4); d["end_angle"] = Math.Round(e.A1, 4); break;
                default: d["first_point"] = P(e.X1, e.Y1); d["last_point"] = P(e.X2, e.Y2); break;
            }
            return d;
        }).ToList();

        var contourList = DxfParser.Loops(m.Segments).ToList();
        contourList.AddRange(m.Entities.Where(e => e.Kind == "CIRCLE").Select(e => new DxfLoop(true, 1, e.X1 - e.Radius, e.Y1 - e.Radius, e.X1 + e.Radius, e.Y1 + e.Radius)));
        var loops = contourList.Select(l => new
        {
            closed = l.Closed, segments = l.Count,
            min = P(l.MinX, l.MinY), max = P(l.MaxX, l.MaxY),
            size = new[] { R(l.MaxX - l.MinX), R(l.MaxY - l.MinY) },
        }).ToList();
        var data = new
        {
            file = Path.GetFileName(path),
            dxf_version = m.Version, dxf_units = m.UnitsName, unit = Units.Label(unit),
            units_note = m.UnitsToMm is null ? "The file has no units set; values are taken as millimetres." : null,
            layers = m.Layers,
            entity_counts = counts,
            bbox_min = m.HasBox ? P(m.MinX, m.MinY) : null,
            bbox_max = m.HasBox ? P(m.MaxX, m.MaxY) : null,
            size = m.HasBox ? new[] { R(m.MaxX - m.MinX), R(m.MaxY - m.MinY) } : null,
            contours = loops,
            entities_listed = listed.Count, entities_total = m.Entities.Count,
            entities = listed,
            angles = "ARC start/end are degrees counter-clockwise from +X",
        };
        return ($"{Path.GetFileName(path)}: {m.Entities.Count} geometry entit(ies), {loops.Count} contour(s), DXF {m.Version}, units {m.UnitsName}.", (object?)data);
    });

    [McpServerTool(Name = "export_dxf"), Description(
        "Export the active SolidWorks document to a .dxf or .dwg file. Part: exports the outline of one planar face (the largest planar face by default, or the face at x,y,z) as flat 2D geometry, " +
        "aligned to that face; good for laser cutting or CAM. Drawing: exports the sheet(s). The result is read back and summarised so you can check it. " +
        "Never overwrites an existing file unless overwrite=true. Give an explicit absolute path.")]
    public string Export(
        [Description("Absolute output path ending in .dxf or .dwg")] string filepath,
        [Description("Part only: x of a point on the face to export (omit x, y and z to use the largest planar face)")] double? x = null,
        [Description("Part only: y of a point on the face")] double? y = null,
        [Description("Part only: z of a point on the face")] double? z = null,
        [Description("Length unit for x, y, z. Defaults to the current default unit.")] string? unit = null,
        [Description("Replace the file if it already exists (default false)")] bool overwrite = false)
        => Reply.Do(() => sw.Run(app =>
    {
        if (string.IsNullOrWhiteSpace(filepath)) throw new SwException("Give an absolute output path ending in .dxf or .dwg.");
        string ext = Path.GetExtension(filepath).ToLowerInvariant();
        if (ext is not ".dxf" and not ".dwg") throw new SwException("The output file must end in .dxf or .dwg.");
        string? dir = Path.GetDirectoryName(filepath);
        if (string.IsNullOrEmpty(dir) || !Path.IsPathRooted(filepath)) throw new SwException("Give an absolute path.");
        if (!Directory.Exists(dir)) throw new SwException($"Folder not found: {dir}");
        if (File.Exists(filepath) && !overwrite) throw new SwException($"{Path.GetFileName(filepath)} already exists. Choose another name or pass overwrite=true.");

        dynamic doc = sw.ActiveDoc(app);
        int type = (int)doc.Com("GetType")!;
        string what;
        bool ok;
        if (type == 1)
        {
            dynamic face = FindFace(doc, x, y, z, unit, out double[] n, out double area);
            doc.ClearSelection2(true);
            if (!(bool)face.Select4(false, new DispatchWrapper(null))) throw new SwException("Could not select the face to export.");
            // Alignment: origin, x axis, y axis, z axis (model space) of the face frame the DXF is drawn in.
            double[] zAx = n, xAx = Math.Abs(n[2]) > 0.9 ? [1, 0, 0] : Cross([0, 0, 1], n);
            xAx = Normalize(xAx);
            double[] yAx = Cross(zAx, xAx);
            double[] align = [0, 0, 0, .. xAx, .. yAx, .. zAx];
            string title = (string)doc.GetTitle();
            ok = (bool)doc.ExportToDWG2(filepath, title, 2 /* swExportToDWG_ExportSelectedFacesOrLoops */, true, align, false, false, 0, new DispatchWrapper(null));
            doc.ClearSelection2(true);
            what = $"planar face (normal {string.Join(", ", n.Select(v => Math.Round(v, 3)))}, area {Math.Round(area * 1e6, 1)} mm2)";
        }
        else if (type == 3)
        {
            int errors = 0, warnings = 0;
            ok = (bool)doc.Extension.SaveAs(filepath, 0, 1 /* silent */, new DispatchWrapper(null), ref errors, ref warnings);
            what = "drawing sheet(s)";
            if (!ok) throw new SwException($"SolidWorks could not export the drawing (errors {errors}, warnings {warnings}).");
        }
        else throw new SwException("Export works on a part or a drawing; the active document is an assembly.");

        if (!ok || !File.Exists(filepath)) throw new SwException("SolidWorks did not write the file. For a part, check the face is planar and the model is not empty.");

        object? check = null;
        if (ext == ".dxf")
        {
            try
            {
                DxfModel m = DxfParser.Parse(filepath);
                var counts = m.Entities.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count());
                check = new { dxf_version = m.Version, dxf_units = m.UnitsName, entity_counts = counts, contours = DxfParser.Loops(m.Segments).Count,
                    size_mm = m.HasBox ? new[] { Math.Round((m.MaxX - m.MinX) * (m.UnitsToMm ?? 1), 3), Math.Round((m.MaxY - m.MinY) * (m.UnitsToMm ?? 1), 3) } : null };
            }
            catch { /* the file was written; the read-back is a bonus */ }
        }
        return ($"Exported {what} to {filepath}.", (object?)new { file = filepath, bytes = new FileInfo(filepath).Length, exported = what, readback = check });
    }));

    private static dynamic FindFace(dynamic doc, double? x, double? y, double? z, string? unit, out double[] normal, out double area)
    {
        double[] D(object? o) => ((Array)o!).Cast<object>().Select(Convert.ToDouble).ToArray();
        bool byPoint = x is not null || y is not null || z is not null;
        double px = Units.Meters(x ?? 0, unit), py = Units.Meters(y ?? 0, unit), pz = Units.Meters(z ?? 0, unit);
        dynamic? best = null; double bestScore = double.MaxValue; double[] bestN = [0, 0, 1]; double bestArea = 0;
        if (doc.GetBodies2(0, false) is not object[] bodies || bodies.Length == 0) throw new SwException("The part has no solid body to export.");
        foreach (dynamic b in bodies)
        {
            if (b.GetFaces() is not object[] faces) continue;
            foreach (dynamic f in faces)
            {
                bool planar;
                try { planar = (bool)f.GetSurface().IsPlane(); } catch { continue; }
                if (!planar) continue;
                double a = (double)f.GetArea();
                double score;
                if (byPoint)
                {
                    double[] c = D(f.GetClosestPointOn(px, py, pz));
                    score = Math.Sqrt(Math.Pow(c[0] - px, 2) + Math.Pow(c[1] - py, 2) + Math.Pow(c[2] - pz, 2));
                    if (score > 0.0005) continue;
                }
                else score = -a;   // largest area wins
                if (score < bestScore) { bestScore = score; best = f; bestN = D(f.Normal); bestArea = a; }
            }
        }
        if (best is null) throw new SwException(byPoint ? "No planar face found at that point." : "The part has no planar face to export.");
        normal = Normalize(bestN); area = bestArea;
        return best;
    }

    private static double[] Cross(double[] a, double[] b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
    private static double[] Normalize(double[] v) { double l = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]); return l < 1e-12 ? v : [v[0] / l, v[1] / l, v[2] / l]; }
}

internal sealed class DxfEntity
{
    public string Kind = "", Layer = "0";
    public double X1, Y1, X2, Y2, Radius, A0, A1;
}

internal sealed record DxfSegment(bool IsArc, double X1, double Y1, double X2, double Y2, double Cx, double Cy, double R, double A0, double A1, double MinX, double MinY, double MaxX, double MaxY);

internal sealed record DxfLoop(bool Closed, int Count, double MinX, double MinY, double MaxX, double MaxY, List<DxfSegment>? Members = null);

internal sealed class DxfModel
{
    public string Version = "unknown", UnitsName = "unitless";
    public double? UnitsToMm;
    public List<string> Layers = [];
    public List<DxfEntity> Entities = [];
    public Dictionary<string, int> OtherCounts = [];
    public List<DxfSegment> Segments = [];
    public double MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue;
    public bool HasBox => MinX <= MaxX;
    public void Extend(double x, double y) { MinX = Math.Min(MinX, x); MaxX = Math.Max(MaxX, x); MinY = Math.Min(MinY, y); MaxY = Math.Max(MaxY, y); }
}

/// <summary>Minimal ASCII DXF reader for 2D geometry: LINE, ARC, CIRCLE, LWPOLYLINE and POLYLINE (bulges become arcs).</summary>
internal static class DxfParser
{
    private static readonly Dictionary<int, (string Name, double Mm)> UnitTable = new()
    {
        [1] = ("inches", 25.4), [2] = ("feet", 304.8), [4] = ("millimetres", 1), [5] = ("centimetres", 10), [6] = ("metres", 1000),
        [10] = ("yards", 914.4), [13] = ("microns", 0.001), [14] = ("decimetres", 100),
    };

    private static readonly Dictionary<string, string> Versions = new()
    {
        ["AC1006"] = "R10", ["AC1009"] = "R12", ["AC1012"] = "R13", ["AC1014"] = "R14", ["AC1015"] = "R2000", ["AC1018"] = "R2004",
        ["AC1021"] = "R2007", ["AC1024"] = "R2010", ["AC1027"] = "R2013", ["AC1032"] = "R2018",
    };

    private static double Num(string s) => double.Parse(s.Trim(), CultureInfo.InvariantCulture);

    public static DxfModel Parse(string path)
    {
        string[] lines = File.ReadAllLines(path);
        if (lines.Length > 0 && lines[0].StartsWith("AutoCAD Binary DXF", StringComparison.Ordinal)) throw new SwException("This is a binary DXF; only ASCII DXF is supported.");
        var pairs = new List<(int Code, string Value)>(lines.Length / 2);
        for (int i = 0; i + 1 < lines.Length; i += 2)
            if (int.TryParse(lines[i].Trim(), out int code)) pairs.Add((code, lines[i + 1].Trim()));
        if (pairs.Count == 0) throw new SwException("This does not look like an ASCII DXF file.");

        var m = new DxfModel();
        string section = "";
        for (int i = 0; i < pairs.Count; i++)
        {
            var (code, val) = pairs[i];
            if (code == 0 && val == "SECTION" && i + 1 < pairs.Count) { section = pairs[i + 1].Value; i++; continue; }
            if (code == 0 && val == "ENDSEC") { section = ""; continue; }

            if (section == "HEADER" && code == 9)
            {
                string? v = i + 1 < pairs.Count ? pairs[i + 1].Value : null;
                if (val == "$ACADVER" && v is not null) m.Version = Versions.TryGetValue(v, out var n) ? $"{n} ({v})" : v;
                else if (val == "$INSUNITS" && int.TryParse(v, out int u) && UnitTable.TryGetValue(u, out var ut)) { m.UnitsName = ut.Name; m.UnitsToMm = ut.Mm; }
            }
            else if (section == "TABLES" && code == 0 && val == "LAYER")
            {
                for (int j = i + 1; j < pairs.Count && pairs[j].Code != 0; j++)
                    if (pairs[j].Code == 2 && !m.Layers.Contains(pairs[j].Value)) m.Layers.Add(pairs[j].Value);
            }
            else if (section == "ENTITIES" && code == 0)
            {
                int end = i + 1;
                while (end < pairs.Count && pairs[end].Code != 0) end++;
                ReadEntity(m, val, pairs, i + 1, end, ref i, pairs);
                if (val != "POLYLINE") i = end - 1;
            }
        }
        return m;
    }

    private static void ReadEntity(DxfModel m, string kind, List<(int Code, string Value)> p, int from, int to, ref int cursor, List<(int Code, string Value)> all)
    {
        double D(int code, double def = 0) { for (int i = from; i < to; i++) if (p[i].Code == code) return Num(p[i].Value); return def; }
        string layer = "0";
        for (int i = from; i < to; i++) if (p[i].Code == 8) { layer = p[i].Value; break; }

        switch (kind)
        {
            case "LINE":
                AddLine(m, layer, D(10), D(20), D(11), D(21));
                break;
            case "CIRCLE":
                {
                    double cx = D(10), cy = D(20), r = D(40);
                    m.Entities.Add(new DxfEntity { Kind = kind, Layer = layer, X1 = cx, Y1 = cy, Radius = r });
                    m.Extend(cx - r, cy - r); m.Extend(cx + r, cy + r);
                    break;
                }
            case "ARC":
                {
                    double cx = D(10), cy = D(20), r = D(40), a0 = D(50), a1 = D(51);
                    m.Entities.Add(new DxfEntity { Kind = kind, Layer = layer, X1 = cx, Y1 = cy, Radius = r, A0 = a0, A1 = a1 });
                    AddArcSegment(m, cx, cy, r, a0, a1);
                    break;
                }
            case "LWPOLYLINE":
                {
                    var pts = new List<(double X, double Y, double Bulge)>();
                    bool closed = false;
                    for (int i = from; i < to; i++)
                    {
                        if (p[i].Code == 70) closed = (int)Num(p[i].Value) % 2 == 1;
                        else if (p[i].Code == 10) pts.Add((Num(p[i].Value), 0, 0));
                        else if (p[i].Code == 20 && pts.Count > 0) pts[^1] = (pts[^1].X, Num(p[i].Value), pts[^1].Bulge);
                        else if (p[i].Code == 42 && pts.Count > 0) pts[^1] = (pts[^1].X, pts[^1].Y, Num(p[i].Value));
                    }
                    AddPolyline(m, layer, "LWPOLYLINE", pts, closed);
                    break;
                }
            case "POLYLINE":
                {
                    // old-style: POLYLINE header, then VERTEX entities, then SEQEND
                    bool closed = false;
                    for (int i = from; i < to; i++) if (p[i].Code == 70) closed = ((int)Num(p[i].Value) & 1) == 1;
                    var pts = new List<(double X, double Y, double Bulge)>();
                    int j = to;
                    while (j < all.Count)
                    {
                        if (all[j].Code == 0 && all[j].Value == "SEQEND") { j++; break; }
                        if (all[j].Code == 0 && all[j].Value == "VERTEX")
                        {
                            double x = 0, y = 0, b = 0; j++;
                            for (; j < all.Count && all[j].Code != 0; j++)
                            {
                                if (all[j].Code == 10) x = Num(all[j].Value); else if (all[j].Code == 20) y = Num(all[j].Value); else if (all[j].Code == 42) b = Num(all[j].Value);
                            }
                            pts.Add((x, y, b));
                        }
                        else j++;
                    }
                    AddPolyline(m, layer, "POLYLINE", pts, closed);
                    cursor = j - 1;
                    break;
                }
            case "VERTEX": case "SEQEND": break;
            default:
                m.OtherCounts[kind] = m.OtherCounts.GetValueOrDefault(kind) + 1;
                break;
        }
    }

    private static void AddLine(DxfModel m, string layer, double x1, double y1, double x2, double y2)
    {
        m.Entities.Add(new DxfEntity { Kind = "LINE", Layer = layer, X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 });
        m.Extend(x1, y1); m.Extend(x2, y2);
        m.Segments.Add(new DxfSegment(false, x1, y1, x2, y2, 0, 0, 0, 0, 0, Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2)));
    }

    private static void AddArcSegment(DxfModel m, double cx, double cy, double r, double a0, double a1)
    {
        double s = a0 * Math.PI / 180, e = a1 * Math.PI / 180;
        while (e <= s) e += 2 * Math.PI;
        double x1 = cx + r * Math.Cos(s), y1 = cy + r * Math.Sin(s), x2 = cx + r * Math.Cos(e), y2 = cy + r * Math.Sin(e);
        double minX = Math.Min(x1, x2), maxX = Math.Max(x1, x2), minY = Math.Min(y1, y2), maxY = Math.Max(y1, y2);
        for (int q = 0; q < 4; q++)   // include the quadrant extremes the arc passes through
        {
            double a = q * Math.PI / 2;
            double aa = a + Math.Ceiling((s - a) / (2 * Math.PI)) * 2 * Math.PI;   // the first turn of a at or after s, also when s is negative (bulge arcs start at -180..180)
            if (aa <= e)
            {
                double px = cx + r * Math.Cos(a), py = cy + r * Math.Sin(a);
                minX = Math.Min(minX, px); maxX = Math.Max(maxX, px); minY = Math.Min(minY, py); maxY = Math.Max(maxY, py);
            }
        }
        m.Extend(minX, minY); m.Extend(maxX, maxY);
        m.Segments.Add(new DxfSegment(true, x1, y1, x2, y2, cx, cy, r, s * 180 / Math.PI, e * 180 / Math.PI, minX, minY, maxX, maxY));
    }

    private static void AddPolyline(DxfModel m, string layer, string kind, List<(double X, double Y, double Bulge)> pts, bool closed)
    {
        if (pts.Count == 0) return;
        m.Entities.Add(new DxfEntity { Kind = kind, Layer = layer, X1 = pts[0].X, Y1 = pts[0].Y, X2 = pts[^1].X, Y2 = pts[^1].Y });
        int n = closed ? pts.Count : pts.Count - 1;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Count];
            if (Math.Abs(a.Bulge) < 1e-12) { m.Extend(a.X, a.Y); m.Extend(b.X, b.Y); m.Segments.Add(new DxfSegment(false, a.X, a.Y, b.X, b.Y, 0, 0, 0, 0, 0, Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y))); continue; }
            // bulge = tan(sweep/4); positive = counter-clockwise
            double chord = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
            if (chord < 1e-12) continue;
            double sweep = 4 * Math.Atan(a.Bulge);
            double r = chord / (2 * Math.Sin(Math.Abs(sweep) / 2));
            double mx = (a.X + b.X) / 2, my = (a.Y + b.Y) / 2;
            double h = r * Math.Cos(Math.Abs(sweep) / 2) * Math.Sign(a.Bulge) * (Math.Abs(sweep) > Math.PI ? -1 : 1);
            double dx = (b.X - a.X) / chord, dy = (b.Y - a.Y) / chord;
            double cx = mx - dy * h, cy = my + dx * h;
            double a0 = Math.Atan2(a.Y - cy, a.X - cx) * 180 / Math.PI, a1 = Math.Atan2(b.Y - cy, b.X - cx) * 180 / Math.PI;
            if (a.Bulge < 0) (a0, a1) = (a1, a0);
            AddArcSegment(m, cx, cy, r, a0, a1);
        }
    }

    /// <summary>Groups line/arc segments that share end points into contours (a contour is closed when every end point is shared).</summary>
    public static List<DxfLoop> Loops(List<DxfSegment> segs)
    {
        var parent = Enumerable.Range(0, segs.Count).ToArray();
        int Find(int a) { while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; } return a; }
        var nodes = new Dictionary<(long, long), List<int>>();
        (long, long) Key(double x, double y) => ((long)Math.Round(x * 1000), (long)Math.Round(y * 1000));
        for (int i = 0; i < segs.Count; i++)
            foreach (var key in new[] { Key(segs[i].X1, segs[i].Y1), Key(segs[i].X2, segs[i].Y2) })
            {
                if (!nodes.TryGetValue(key, out var l)) nodes[key] = l = [];
                l.Add(i);
                if (l.Count > 1) parent[Find(i)] = Find(l[0]);
            }
        var result = new List<DxfLoop>();
        foreach (var grp in Enumerable.Range(0, segs.Count).GroupBy(Find))
        {
            var members = grp.ToList();
            var set = members.ToHashSet();
            bool closed = nodes.Values.Where(l => set.Contains(l[0])).All(l => l.Count % 2 == 0);
            result.Add(new DxfLoop(closed, members.Count, members.Min(i => segs[i].MinX), members.Min(i => segs[i].MinY), members.Max(i => segs[i].MaxX), members.Max(i => segs[i].MaxY), members.Select(i => segs[i]).ToList()));
        }
        return result;
    }
}
