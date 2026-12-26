using System.ComponentModel;
using System.Text.Json.Serialization;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Sketch geometry builders shared by the draw_* tools and draw_shapes. All values are metres. Each returns false when
/// SolidWorks refused any of the pieces. Compound shapes (slot, rounded rectangle) are plain lines and arcs that meet
/// end to end, which SolidWorks treats as one closed contour.
/// When <see cref="DrawCtx.Constrain"/> is set, each shape also gets its relations (horizontal, vertical, tangent) and
/// driving dimensions (size, and position from the sketch origin), so the sketch is fully defined and editable.
/// </summary>
internal static class SketchShapes
{
    private const double Eps = 1e-9;
    private static double Rad(double deg) => deg * Math.PI / 180;

    /// <summary>Runs constraint work; a failure is recorded as a note and never throws away the geometry already drawn.</summary>
    private static void Try(DrawCtx c, string what, Action work)
    {
        try { work(); }
        catch (Exception e) { c.Notes.Add($"{what}: {e.Message}"); }
    }

    private static void Join(DrawCtx c) => c.Sm.ActiveSketch.MergePoints(1e-6);

    private static dynamic? Seg(dynamic sm, double x1, double y1, double x2, double y2)
        => sm.CreateLine(x1, y1, 0.0, x2, y2, 0.0);

    /// <summary>Counter-clockwise arc from a0 to a1 (degrees).</summary>
    private static dynamic? ArcSeg(dynamic sm, double cx, double cy, double r, double a0, double a1)
        => sm.CreateArc(cx, cy, 0.0,
            cx + r * Math.Cos(Rad(a0)), cy + r * Math.Sin(Rad(a0)), 0.0,
            cx + r * Math.Cos(Rad(a1)), cy + r * Math.Sin(Rad(a1)), 0.0, (short)1);

    public static bool Line(DrawCtx c, double x1, double y1, double x2, double y2)
        => Seg(c.Sm, x1, y1, x2, y2) is not null;

    /// <summary>A construction line, used as the axis of revolve_sketch.</summary>
    public static bool Centerline(DrawCtx c, double x1, double y1, double x2, double y2)
    {
        if (Math.Abs(x2 - x1) + Math.Abs(y2 - y1) < Eps) throw new SwException("The centerline has zero length.");
        return c.Sm.CreateCenterLine(x1, y1, 0.0, x2, y2, 0.0) is not null;
    }

    public static bool Circle(DrawCtx c, double x, double y, double r)
    {
        dynamic? s = c.Sm.CreateCircle(x, y, 0.0, x + r, y, 0.0);
        if (s is null) return false;
        if (c.Constrain)
            Try(c, "circle", () =>
            {
                SketchConstraints.Dim(c, "", x + r + 0.004, y + r + 0.004, s);
                SketchConstraints.Position(c, s.GetCenterPoint2(), x, y);
            });
        return true;
    }

    public static bool Rectangle(DrawCtx c, double x1, double y1, double x2, double y2)
    {
        if (!c.Constrain) return c.Sm.CreateCornerRectangle(x1, y1, 0.0, x2, y2, 0.0) is not null;
        (x1, x2) = (Math.Min(x1, x2), Math.Max(x1, x2));
        (y1, y2) = (Math.Min(y1, y2), Math.Max(y1, y2));
        if (x2 - x1 < Eps || y2 - y1 < Eps) throw new SwException("The rectangle has zero width or height.");
        dynamic? b = Seg(c.Sm, x1, y1, x2, y1), r = Seg(c.Sm, x2, y1, x2, y2), t = Seg(c.Sm, x2, y2, x1, y2), l = Seg(c.Sm, x1, y2, x1, y1);
        if (b is null || r is null || t is null || l is null) return false;
        Try(c, "rectangle", () =>
        {
            Join(c);
            SketchConstraints.Relate(c, "sgHORIZONTAL2D", b);
            SketchConstraints.Relate(c, "sgHORIZONTAL2D", t);
            SketchConstraints.Relate(c, "sgVERTICAL2D", r);
            SketchConstraints.Relate(c, "sgVERTICAL2D", l);
            SketchConstraints.Dim(c, "", (x1 + x2) / 2, y2 + 0.008, b);                       // width
            SketchConstraints.Dim(c, "", x2 + 0.008, (y1 + y2) / 2, r);                       // height
            SketchConstraints.Position(c, b.GetStartPoint2(), x1, y1);
        });
        return true;
    }

    /// <summary>Counter-clockwise arc from <paramref name="a0"/> to <paramref name="a1"/> (degrees).</summary>
    public static bool Arc(DrawCtx c, double cx, double cy, double r, double a0, double a1)
        => ArcSeg(c.Sm, cx, cy, r, a0, a1) is not null;

    public static bool Polygon(DrawCtx c, double cx, double cy, double r, int sides)
        => c.Sm.CreatePolygon(cx, cy, 0.0, cx + r, cy, 0.0, sides, false) is not null;

    /// <summary>Slot centred on (cx, cy): <paramref name="pitch"/> is the distance between the end-arc centres, so the overall length is pitch + 2r.</summary>
    public static bool Slot(DrawCtx c, double cx, double cy, double pitch, double r, bool vertical)
    {
        if (pitch <= 0 || r <= 0) throw new SwException("A slot needs pitch > 0 and radius > 0.");
        double h = pitch / 2;
        dynamic? l1, l2, a1, a2;      // two straight sides, then the arc at the low end and the arc at the high end
        if (!vertical)
        {
            l1 = Seg(c.Sm, cx - h, cy + r, cx + h, cy + r); l2 = Seg(c.Sm, cx - h, cy - r, cx + h, cy - r);
            a1 = ArcSeg(c.Sm, cx - h, cy, r, 90, 270); a2 = ArcSeg(c.Sm, cx + h, cy, r, 270, 90);
        }
        else
        {
            l1 = Seg(c.Sm, cx - r, cy - h, cx - r, cy + h); l2 = Seg(c.Sm, cx + r, cy - h, cx + r, cy + h);
            a1 = ArcSeg(c.Sm, cx, cy - h, r, 180, 360); a2 = ArcSeg(c.Sm, cx, cy + h, r, 0, 180);
        }
        if (l1 is null || l2 is null || a1 is null || a2 is null) return false;
        if (c.Constrain)
            Try(c, "slot", () =>
            {
                Join(c);
                string axis = vertical ? "sgVERTICAL2D" : "sgHORIZONTAL2D";
                SketchConstraints.Relate(c, axis, l1);
                SketchConstraints.Relate(c, axis, l2);
                foreach (var arc in new[] { a1, a2 })
                    foreach (var line in new[] { l1, l2 })
                        SketchConstraints.Relate(c, "sgTANGENT", arc, line);
                // Tangent to two parallel lines forces equal radii, so one radius dimension is enough.
                SketchConstraints.Dim(c, "", cx + (vertical ? r + 0.004 : -h - r - 0.004), cy + (vertical ? 0 : r + 0.004), a1);
                SketchConstraints.Dim(c, vertical ? "v" : "h", cx, cy + (vertical ? 0 : -r - 0.004), a1.GetCenterPoint2(), a2.GetCenterPoint2());
                SketchConstraints.Position(c, a1.GetCenterPoint2(), vertical ? cx : cx - h, vertical ? cy - h : cy);
            });
        return true;
    }

    /// <summary>
    /// A spline through the points. Constrained, each of its points gets a horizontal and a vertical dimension from the
    /// origin, which (found by testing) leaves it fully defined and editable point by point.
    /// </summary>
    public static bool Spline(DrawCtx c, List<(double X, double Y)> points)
    {
        double[] flat = points.SelectMany(p => new[] { p.X, p.Y, 0.0 }).ToArray();
        dynamic? s = c.Sm.CreateSpline2(flat, true);
        if (s is null) return false;
        if (c.Constrain)
            Try(c, "spline", () =>
            {
                if (s.GetPoints2() is not object[] pts) return;
                foreach (dynamic p in pts) SketchConstraints.Position(c, p, (double)p.X, (double)p.Y);
            });
        return true;
    }

    /// <summary>Rectangle with an independent radius on each corner (0 = square corner).</summary>
    public static bool RoundedRectangle(DrawCtx c, double x1, double y1, double x2, double y2, double rbl, double rbr, double rtr, double rtl)
    {
        (x1, x2) = (Math.Min(x1, x2), Math.Max(x1, x2));
        (y1, y2) = (Math.Min(y1, y2), Math.Max(y1, y2));
        double w = x2 - x1, h = y2 - y1;
        if (w < Eps || h < Eps) throw new SwException("The rectangle has zero width or height.");
        if (rbl < 0 || rbr < 0 || rtr < 0 || rtl < 0) throw new SwException("Corner radii cannot be negative.");
        if (rbl + rbr > w + Eps || rtl + rtr > w + Eps || rbl + rtl > h + Eps || rbr + rtr > h + Eps)
            throw new SwException("The corner radii do not fit: two radii along one side add up to more than that side.");

        bool ok = true;
        dynamic? L(double ax, double ay, double bx, double by)
        {
            if (Math.Abs(ax - bx) + Math.Abs(ay - by) <= Eps) return null;
            dynamic? s = Seg(c.Sm, ax, ay, bx, by); ok &= s is not null; return s;
        }
        dynamic? A(double cx, double cy, double r, double a0, double a1)
        {
            if (r <= Eps) return null;
            dynamic? s = ArcSeg(c.Sm, cx, cy, r, a0, a1); ok &= s is not null; return s;
        }
        dynamic? bottom = L(x1 + rbl, y1, x2 - rbr, y1);   // bottom
        dynamic? right = L(x2, y1 + rbr, x2, y2 - rtr);    // right
        dynamic? top = L(x2 - rtr, y2, x1 + rtl, y2);      // top
        dynamic? left = L(x1, y2 - rtl, x1, y1 + rbl);     // left
        dynamic? abr = A(x2 - rbr, y1 + rbr, rbr, 270, 360);
        dynamic? atr = A(x2 - rtr, y2 - rtr, rtr, 0, 90);
        dynamic? atl = A(x1 + rtl, y2 - rtl, rtl, 90, 180);
        dynamic? abl = A(x1 + rbl, y1 + rbl, rbl, 180, 270);
        if (!ok || !c.Constrain) return ok;

        Try(c, "rounded rectangle", () =>
        {
            Join(c);
            if (bottom is not null) SketchConstraints.Relate(c, "sgHORIZONTAL2D", bottom);
            if (top is not null) SketchConstraints.Relate(c, "sgHORIZONTAL2D", top);
            if (right is not null) SketchConstraints.Relate(c, "sgVERTICAL2D", right);
            if (left is not null) SketchConstraints.Relate(c, "sgVERTICAL2D", left);
            void T(dynamic? arc, dynamic? line) { if (arc is not null && line is not null) SketchConstraints.Relate(c, "sgTANGENT", arc, line); }
            T(abr, bottom); T(abr, right); T(atr, right); T(atr, top); T(atl, top); T(atl, left); T(abl, left); T(abl, bottom);

            // Overall size and position. Opposite sides when both exist; the position is taken from the left and bottom sides.
            if (left is not null && right is not null) SketchConstraints.Dim(c, "", (x1 + x2) / 2, y2 + 0.008, left, right);
            if (bottom is not null && top is not null) SketchConstraints.Dim(c, "", x2 + 0.008, (y1 + y2) / 2, bottom, top);
            if (left is not null) SketchConstraints.LineFromOrigin(c, left, false, x1, y1);
            if (bottom is not null) SketchConstraints.LineFromOrigin(c, bottom, true, y1, x1);

            // Radii: dimension the first arc of each size, make the others equal to it.
            var done = new List<(double R, dynamic Arc)>();
            foreach (var (arc, r) in new (dynamic?, double)[] { (abr, rbr), (atr, rtr), (atl, rtl), (abl, rbl) })
            {
                if (arc is null) continue;
                var same = done.FindIndex(d => Math.Abs(d.R - r) < Eps);
                if (same >= 0) SketchConstraints.Relate(c, "sgSAMELENGTH", done[same].Arc, arc);
                else { done.Add((r, arc)); SketchConstraints.Dim(c, "", x1 - 0.008 - done.Count * 0.006, y2 + 0.004, arc); }
            }
        });
        return ok;
    }
}

/// <summary>One shape for draw_shapes. Which fields are required depends on <see cref="Type"/>.</summary>
public sealed class ShapeSpec
{
    [JsonPropertyName("type"), Description("line | centerline | circle | rectangle | arc | polygon | slot | rounded_rectangle | spline")]
    public string Type { get; set; } = "";

    [JsonPropertyName("x1"), Description("line, centerline, rectangle, rounded_rectangle: first corner/start x")] public double? X1 { get; set; }
    [JsonPropertyName("y1"), Description("line, centerline, rectangle, rounded_rectangle: first corner/start y")] public double? Y1 { get; set; }
    [JsonPropertyName("x2"), Description("line, centerline, rectangle, rounded_rectangle: opposite corner/end x")] public double? X2 { get; set; }
    [JsonPropertyName("y2"), Description("line, centerline, rectangle, rounded_rectangle: opposite corner/end y")] public double? Y2 { get; set; }
    [JsonPropertyName("x"), Description("circle: centre x")] public double? X { get; set; }
    [JsonPropertyName("y"), Description("circle: centre y")] public double? Y { get; set; }
    [JsonPropertyName("cx"), Description("arc, polygon, slot: centre x")] public double? Cx { get; set; }
    [JsonPropertyName("cy"), Description("arc, polygon, slot: centre y")] public double? Cy { get; set; }
    [JsonPropertyName("radius"), Description("circle, arc, polygon, slot end-radius; rounded_rectangle: all corners")] public double? Radius { get; set; }
    [JsonPropertyName("start_angle"), Description("arc: degrees, counter-clockwise")] public double? StartAngle { get; set; }
    [JsonPropertyName("end_angle"), Description("arc: degrees, counter-clockwise")] public double? EndAngle { get; set; }
    [JsonPropertyName("sides"), Description("polygon: 3-100")] public int? Sides { get; set; }
    [JsonPropertyName("pitch"), Description("slot: distance between the end-arc centres")] public double? Pitch { get; set; }
    [JsonPropertyName("orientation"), Description("slot: horizontal (default) | vertical")] public string? Orientation { get; set; }
    [JsonPropertyName("radius_bl"), Description("rounded_rectangle: bottom-left radius (overrides radius)")] public double? RadiusBl { get; set; }
    [JsonPropertyName("radius_br"), Description("rounded_rectangle: bottom-right radius (overrides radius)")] public double? RadiusBr { get; set; }
    [JsonPropertyName("radius_tr"), Description("rounded_rectangle: top-right radius (overrides radius)")] public double? RadiusTr { get; set; }
    [JsonPropertyName("radius_tl"), Description("rounded_rectangle: top-left radius (overrides radius)")] public double? RadiusTl { get; set; }
    [JsonPropertyName("points"), Description("spline: the points it passes through, as [x, y], 2-200")] public List<List<double>>? Points { get; set; }

    /// <summary>Draws this shape into the active sketch; <paramref name="m"/> converts a length in the caller's unit to metres.</summary>
    internal bool Draw(DrawCtx c, Func<double, double> m)
    {
        double Req(double? v, string name) => v is { } d ? d : throw new SwException($"'{Type}' needs '{name}'.");
        switch (Type.Trim().ToLowerInvariant())
        {
            case "line":
                return SketchShapes.Line(c, m(Req(X1, "x1")), m(Req(Y1, "y1")), m(Req(X2, "x2")), m(Req(Y2, "y2")));
            case "centerline":
                return SketchShapes.Centerline(c, m(Req(X1, "x1")), m(Req(Y1, "y1")), m(Req(X2, "x2")), m(Req(Y2, "y2")));
            case "circle":
                return SketchShapes.Circle(c, m(Req(X, "x")), m(Req(Y, "y")), m(Req(Radius, "radius")));
            case "rectangle":
                return SketchShapes.Rectangle(c, m(Req(X1, "x1")), m(Req(Y1, "y1")), m(Req(X2, "x2")), m(Req(Y2, "y2")));
            case "arc":
                return SketchShapes.Arc(c, m(Req(Cx, "cx")), m(Req(Cy, "cy")), m(Req(Radius, "radius")), Req(StartAngle, "start_angle"), Req(EndAngle, "end_angle"));
            case "polygon":
                int sides = Sides ?? throw new SwException("'polygon' needs 'sides'.");
                if (sides is < 3 or > 100) throw new SwException("sides must be between 3 and 100.");
                return SketchShapes.Polygon(c, m(Req(Cx, "cx")), m(Req(Cy, "cy")), m(Req(Radius, "radius")), sides);
            case "slot":
                bool vertical = string.Equals(Orientation, "vertical", StringComparison.OrdinalIgnoreCase);
                return SketchShapes.Slot(c, m(Req(Cx, "cx")), m(Req(Cy, "cy")), m(Req(Pitch, "pitch")), m(Req(Radius, "radius")), vertical);
            case "rounded_rectangle":
                double all = Radius ?? 0;
                return SketchShapes.RoundedRectangle(c, m(Req(X1, "x1")), m(Req(Y1, "y1")), m(Req(X2, "x2")), m(Req(Y2, "y2")),
                    m(RadiusBl ?? all), m(RadiusBr ?? all), m(RadiusTr ?? all), m(RadiusTl ?? all));
            case "spline":
                if (Points is null || Points.Count < 2) throw new SwException("'spline' needs 'points': at least 2, as [x, y].");
                if (Points.Count > 200) throw new SwException("'spline' takes at most 200 points.");
                var pts = new List<(double X, double Y)>();
                foreach (var p in Points)
                {
                    if (p is null || p.Count != 2 || p.Any(v => !double.IsFinite(v))) throw new SwException($"'spline' point {pts.Count + 1} must be [x, y].");
                    pts.Add((m(p[0]), m(p[1])));
                    if (pts.Count > 1 && Math.Abs(pts[^1].X - pts[^2].X) + Math.Abs(pts[^1].Y - pts[^2].Y) < 1e-7)
                        throw new SwException($"'spline' points {pts.Count - 1} and {pts.Count} are the same.");
                }
                return SketchShapes.Spline(c, pts);
            default:
                throw new SwException($"Unknown shape type '{Type}'. Use line, centerline, circle, rectangle, arc, polygon, slot, rounded_rectangle or spline.");
        }
    }
}
