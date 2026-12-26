using System.ComponentModel;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>Turns the contours of a DXF into a fully dimensioned sketch, recognising rectangles, rounded rectangles, slots and holes.</summary>
[McpServerToolType]
public sealed class DxfToSketchTools(SolidWorksSession sw)
{
    private const int MaxContours = 500;

    internal abstract record Shape;
    internal sealed record RoundedRect(double X1, double Y1, double X2, double Y2, double Rbl, double Rbr, double Rtr, double Rtl) : Shape;
    internal sealed record SlotShape(double Cx, double Cy, double Pitch, double R, bool Vertical) : Shape;

    [McpServerTool(Name = "dxf_to_sketch"), Description(
        "Draw the geometry of a .dxf file into the ACTIVE sketch (call create_sketch or create_sketch_on_face first), fully dimensioned and constrained. " +
        "Recognises rectangles, rounded rectangles, slots and circles and draws them with the same dimensions as draw_rectangle / draw_rounded_rectangle / draw_slot / draw_circle; " +
        "other lines and arcs are drawn as they are and defined with fully_define_sketch. Then extrude_sketch for the outline (holes inside it become holes) or cut_extrude. " +
        "Use read_dxf first to see what is in the file. The sketch is 2D: DXF x/y become sketch x/y.")]
    public string Run(
        [Description("Absolute path to an ASCII .dxf file")] string path,
        [Description("Where the sketch origin goes: corner (default: the lower-left of the drawing, so dimensions read from a corner), center (centre of the drawing) or dxf (the DXF's own origin)")] string origin = "corner",
        [Description("Add relations and dimensions (default true)")] bool constrain = true)
        => Reply.Do(() => sw.Run(app =>
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
            throw new SwException(path is not null && path.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)
                ? "DWG cannot be read directly. Save it as DXF first." : "Give the absolute path of a .dxf file.");
        if (!File.Exists(path)) throw new SwException($"File not found: {path}");

        dynamic doc = sw.ActiveDoc(app);
        dynamic sm = doc.SketchManager;
        if (sm.ActiveSketch is null) throw new SwException("No active sketch. Call create_sketch or create_sketch_on_face first.");

        DxfModel m = DxfParser.Parse(path);
        if (!m.HasBox) throw new SwException("The DXF has no lines, arcs or circles to draw.");
        var circles = m.Entities.Where(e => e.Kind == "CIRCLE").ToList();
        var loops = DxfParser.Loops(m.Segments);
        if (loops.Count + circles.Count > MaxContours) throw new SwException($"The DXF has more than {MaxContours} contours; split it first.");

        double toMm = m.UnitsToMm ?? 1.0;
        double f = toMm / 1000.0;                       // DXF unit -> metres
        double tol = 0.001 / toMm;                      // 1 micrometre in DXF units
        (double ox, double oy) = (origin ?? "corner").Trim().ToLowerInvariant() switch
        {
            "dxf" => (0.0, 0.0),
            "center" or "centre" => ((m.MinX + m.MaxX) / 2, (m.MinY + m.MaxY) / 2),
            "corner" => (m.MinX, m.MinY),
            _ => throw new SwException("origin must be corner, center or dxf."),
        };
        double X(double v) => (v - ox) * f;
        double Y(double v) => (v - oy) * f;

        var ctx = new DrawCtx(app, doc, sm, constrain);
        int rects = 0, rrects = 0, slots = 0, holes = 0, loose = 0;
        bool needsFallback = false;
        sm.AddToDB = true;
        try
        {
            SketchConstraints.WithoutDimensionPrompt((object)app, () =>
            {
                foreach (var loop in loops)
                {
                    Shape? s = loop.Closed && loop.Members is not null ? Recognise(loop, tol) : null;
                    switch (s)
                    {
                        case RoundedRect r:
                            bool plain = r.Rbl + r.Rbr + r.Rtr + r.Rtl < tol;
                            if (plain) { Need(SketchShapes.Rectangle(ctx, X(r.X1), Y(r.Y1), X(r.X2), Y(r.Y2)), "rectangle"); rects++; }
                            else { Need(SketchShapes.RoundedRectangle(ctx, X(r.X1), Y(r.Y1), X(r.X2), Y(r.Y2), r.Rbl * f, r.Rbr * f, r.Rtr * f, r.Rtl * f), "rounded rectangle"); rrects++; }
                            break;
                        case SlotShape sl:
                            Need(SketchShapes.Slot(ctx, X(sl.Cx), Y(sl.Cy), sl.Pitch * f, sl.R * f, sl.Vertical), "slot"); slots++;
                            break;
                        default:
                            foreach (var seg in loop.Members!)
                            {
                                bool ok = seg.IsArc
                                    ? SketchShapes.Arc(ctx, X(seg.Cx), Y(seg.Cy), seg.R * f, seg.A0, seg.A1)
                                    : SketchShapes.Line(ctx, X(seg.X1), Y(seg.Y1), X(seg.X2), Y(seg.Y2));
                                Need(ok, seg.IsArc ? "arc" : "line");
                                loose++;
                            }
                            needsFallback = true;
                            break;
                    }
                }
                foreach (var c in circles) { Need(SketchShapes.Circle(ctx, X(c.X1), Y(c.Y1), c.Radius * f), "circle"); holes++; }

                if (constrain && needsFallback)
                    try { SketchConstraints.FullyDefine(app, doc, sm, true); }
                    catch (Exception e) { ctx.Notes.Add($"fully define: {e.Message}"); }
                return true;
            });
        }
        finally { sm.AddToDB = false; }

        var found = new Dictionary<string, int>();
        if (rects > 0) found["rectangle"] = rects;
        if (rrects > 0) found["rounded_rectangle"] = rrects;
        if (slots > 0) found["slot"] = slots;
        if (holes > 0) found["circle"] = holes;
        if (loose > 0) found["lines_and_arcs"] = loose;
        return ($"Drew {found.Sum(kv => kv.Value)} item(s) from {Path.GetFileName(path)} into the sketch (origin: {origin}).",
            (object?)new
            {
                file = Path.GetFileName(path), dxf_units = m.UnitsName, origin, drawn = found,
                definition = SketchTools.Definition(ctx),
                size_mm = new[] { Math.Round((m.MaxX - m.MinX) * toMm, 3), Math.Round((m.MaxY - m.MinY) * toMm, 3) },
            });

        static void Need(bool ok, string what) { if (!ok) throw new SwException($"SolidWorks failed to draw a {what} from the DXF."); }
    }));

    private static bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;

    private static double Sweep(DxfSegment a) => a.A1 - a.A0;

    private static double Mod360(double a) { a %= 360; return a < 0 ? a + 360 : a; }

    private static bool AngleIs(double a, double target) { double d = Math.Abs(Mod360(a) - target); return Math.Min(d, 360 - d) < 0.01; }

    /// <summary>A closed contour as a rectangle (corner radii 0 when plain), a rounded rectangle or a slot; null for anything else.</summary>
    internal static Shape? Recognise(DxfLoop loop, double tol)
    {
        var segs = loop.Members!;
        var lines = segs.Where(s => !s.IsArc).ToList();
        var arcs = segs.Where(s => s.IsArc).ToList();
        bool Axis(DxfSegment l) => Near(l.X1, l.X2, tol) || Near(l.Y1, l.Y2, tol);
        double minX = loop.MinX, minY = loop.MinY, maxX = loop.MaxX, maxY = loop.MaxY;

        // rectangle, optionally with quarter-circle corners
        if (lines.Count >= 2 && lines.All(Axis) && arcs.All(a => Math.Abs(Sweep(a) - 90) < 0.01 && a.R > tol) && arcs.Count <= 4)
        {
            double rbl = 0, rbr = 0, rtr = 0, rtl = 0;
            var used = new HashSet<string>();
            foreach (var a in arcs)
            {
                string? corner = null;
                if (Near(a.Cx, minX + a.R, tol) && Near(a.Cy, minY + a.R, tol) && AngleIs(a.A0, 180)) { corner = "bl"; rbl = a.R; }
                else if (Near(a.Cx, maxX - a.R, tol) && Near(a.Cy, minY + a.R, tol) && AngleIs(a.A0, 270)) { corner = "br"; rbr = a.R; }
                else if (Near(a.Cx, maxX - a.R, tol) && Near(a.Cy, maxY - a.R, tol) && AngleIs(a.A0, 0)) { corner = "tr"; rtr = a.R; }
                else if (Near(a.Cx, minX + a.R, tol) && Near(a.Cy, maxY - a.R, tol) && AngleIs(a.A0, 90)) { corner = "tl"; rtl = a.R; }
                if (corner is null || !used.Add(corner)) return null;
            }
            double w = maxX - minX, h = maxY - minY;
            int sides = (w - rbl - rbr > tol ? 1 : 0) + (w - rtl - rtr > tol ? 1 : 0) + (h - rbr - rtr > tol ? 1 : 0) + (h - rbl - rtl > tol ? 1 : 0);
            if (sides == lines.Count && w > tol && h > tol
                && rbl + rbr <= w + tol && rtl + rtr <= w + tol && rbl + rtl <= h + tol && rbr + rtr <= h + tol)
                return new RoundedRect(minX, minY, maxX, maxY, rbl, rbr, rtr, rtl);
            return null;
        }

        // slot: two parallel lines closed by two semicircles
        if (lines.Count == 2 && arcs.Count == 2 && arcs.All(a => Math.Abs(Sweep(a) - 180) < 0.01) && Near(arcs[0].R, arcs[1].R, tol))
        {
            double r = arcs[0].R;
            bool horiz = lines.All(l => Near(l.Y1, l.Y2, tol)), vert = lines.All(l => Near(l.X1, l.X2, tol));
            if (!horiz && !vert) return null;
            double cx = (arcs[0].Cx + arcs[1].Cx) / 2, cy = (arcs[0].Cy + arcs[1].Cy) / 2;
            if (horiz)
            {
                double sep = Math.Abs(lines[0].Y1 - lines[1].Y1);
                if (!Near(sep, 2 * r, tol) || !Near(arcs[0].Cy, arcs[1].Cy, tol) || !Near((lines[0].Y1 + lines[1].Y1) / 2, cy, tol)) return null;
                double pitch = Math.Abs(arcs[0].Cx - arcs[1].Cx);
                return pitch > tol ? new SlotShape(cx, cy, pitch, r, false) : null;
            }
            else
            {
                double sep = Math.Abs(lines[0].X1 - lines[1].X1);
                if (!Near(sep, 2 * r, tol) || !Near(arcs[0].Cx, arcs[1].Cx, tol) || !Near((lines[0].X1 + lines[1].X1) / 2, cx, tol)) return null;
                double pitch = Math.Abs(arcs[0].Cy - arcs[1].Cy);
                return pitch > tol ? new SlotShape(cx, cy, pitch, r, true) : null;
            }
        }
        return null;
    }
}
