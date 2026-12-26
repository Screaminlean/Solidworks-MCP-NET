using System.Globalization;
using Solidworks_MCP_NET.Services;
using Solidworks_MCP_NET.Tools;

namespace Solidworks_MCP_NET.Tests;

public class DxfParserTests
{
    private const double Tol = 1e-9;

    [Fact]
    public void Reads_version_and_units_from_the_header()
    {
        var m = new DxfBuilder().Version("AC1015").Units(1).Line(0, 0, 1, 1).Parse();

        Assert.Equal("R2000 (AC1015)", m.Version);
        Assert.Equal("inches", m.UnitsName);
        Assert.Equal(25.4, m.UnitsToMm);
    }

    [Theory]
    [InlineData(4, "millimetres", 1.0)]
    [InlineData(5, "centimetres", 10.0)]
    [InlineData(6, "metres", 1000.0)]
    [InlineData(2, "feet", 304.8)]
    public void Maps_insunits_codes(int code, string name, double toMm)
    {
        var m = new DxfBuilder().Units(code).Line(0, 0, 1, 1).Parse();

        Assert.Equal(name, m.UnitsName);
        Assert.Equal(toMm, m.UnitsToMm);
    }

    [Fact]
    public void Without_a_header_the_drawing_is_unitless()
    {
        var m = new DxfBuilder().Line(0, 0, 1, 1).Parse();

        Assert.Equal("unknown", m.Version);
        Assert.Equal("unitless", m.UnitsName);
        Assert.Null(m.UnitsToMm);
    }

    [Fact]
    public void An_unknown_version_is_reported_as_written()
    {
        Assert.Equal("AC9999", new DxfBuilder().Version("AC9999").Line(0, 0, 1, 1).Parse().Version);
    }

    [Fact]
    public void Lists_layers_from_the_tables_section()
    {
        var m = new DxfBuilder().Layer("0").Layer("Outline").Layer("Holes").Line(0, 0, 1, 1).Parse();

        Assert.Equal(["0", "Outline", "Holes"], m.Layers);
    }

    [Fact]
    public void A_line_becomes_an_entity_and_a_segment()
    {
        var m = new DxfBuilder().Line(10, 20, -5, 40, "Cut").Parse();

        var e = Assert.Single(m.Entities);
        Assert.Equal("LINE", e.Kind);
        Assert.Equal("Cut", e.Layer);
        var s = Assert.Single(m.Segments);
        Assert.False(s.IsArc);
        Assert.Equal((-5.0, 20.0, 10.0, 40.0), (m.MinX, m.MinY, m.MaxX, m.MaxY));
    }

    [Fact]
    public void A_circle_extends_the_box_but_is_not_a_contour_segment()
    {
        var m = new DxfBuilder().Circle(5, 5, 2).Parse();

        Assert.Equal("CIRCLE", Assert.Single(m.Entities).Kind);
        Assert.Empty(m.Segments);
        Assert.Equal((3.0, 3.0, 7.0, 7.0), (m.MinX, m.MinY, m.MaxX, m.MaxY));
    }

    [Fact]
    public void An_arc_box_includes_the_quadrant_points_it_passes()
    {
        // 45 to 135 degrees passes through 90: the top of the circle
        var m = new DxfBuilder().Arc(0, 0, 10, 45, 135).Parse();

        double c = 10 * Math.Cos(Math.PI / 4);
        Assert.Equal(-c, m.MinX, Tol);
        Assert.Equal(c, m.MaxX, Tol);
        Assert.Equal(c, m.MinY, Tol);
        Assert.Equal(10, m.MaxY, Tol);
    }

    [Fact]
    public void An_arc_across_zero_degrees_wraps_round()
    {
        var m = new DxfBuilder().Arc(0, 0, 10, 350, 10).Parse();

        var s = Assert.Single(m.Segments);
        Assert.True(s.IsArc);
        Assert.Equal(20, s.A1 - s.A0, 1e-6);
        Assert.Equal(10, m.MaxX, Tol);   // passes through 0 degrees
    }

    [Fact]
    public void A_closed_lwpolyline_closes_back_to_its_first_point()
    {
        var m = new DxfBuilder().LwPolyline(true, (0, 0, 0), (60, 0, 0), (60, 40, 0), (0, 40, 0)).Parse();

        Assert.Equal(4, m.Segments.Count);
        var last = m.Segments[^1];
        Assert.Equal((0.0, 40.0, 0.0, 0.0), (last.X1, last.Y1, last.X2, last.Y2));
        Assert.Equal((0.0, 0.0, 60.0, 40.0), (m.MinX, m.MinY, m.MaxX, m.MaxY));
    }

    [Fact]
    public void A_positive_bulge_is_a_counter_clockwise_arc()
    {
        // bulge 1 is a half circle; counter-clockwise from (0,0) to (10,0) goes below the chord
        var m = new DxfBuilder().LwPolyline(false, (0, 0, 1), (10, 0, 0)).Parse();

        var s = Assert.Single(m.Segments);
        Assert.True(s.IsArc);
        Assert.Equal((5.0, 0.0, 5.0), (Math.Round(s.Cx, 9), Math.Round(s.Cy, 9), Math.Round(s.R, 9)));
        Assert.Equal(-5, m.MinY, Tol);
        Assert.Equal(0, m.MaxY, Tol);
    }

    [Fact]
    public void A_negative_bulge_is_a_clockwise_arc()
    {
        var m = new DxfBuilder().LwPolyline(false, (0, 0, -1), (10, 0, 0)).Parse();

        Assert.Equal(0, m.MinY, Tol);
        Assert.Equal(5, m.MaxY, Tol);
    }

    [Fact]
    public void An_old_style_polyline_reads_its_vertices_and_the_entities_after_it()
    {
        var m = new DxfBuilder()
            .Polyline(true, (0, 0, 0), (20, 0, 0), (20, 10, 0), (0, 10, 0))
            .Line(100, 100, 110, 100)
            .Parse();

        Assert.Equal(["POLYLINE", "LINE"], m.Entities.Select(e => e.Kind));
        Assert.Equal(5, m.Segments.Count);
        Assert.Equal(110, m.MaxX);
    }

    [Fact]
    public void Other_entities_are_counted_by_kind()
    {
        var m = new DxfBuilder().Other("TEXT").Other("SPLINE").Other("TEXT").Line(0, 0, 1, 0).Parse();

        Assert.Equal(2, m.OtherCounts["TEXT"]);
        Assert.Equal(1, m.OtherCounts["SPLINE"]);
        Assert.Single(m.Entities);
    }

    [Fact]
    public void Numbers_parse_the_same_under_a_comma_decimal_culture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var m = new DxfBuilder().Line(0.5, 1.25, 2.75, 3).Parse();
            Assert.Equal((0.5, 1.25, 2.75, 3.0), (m.MinX, m.MinY, m.MaxX, m.MaxY));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void A_binary_dxf_is_refused()
    {
        using var f = TempFile.Write("AutoCAD Binary DXF\r\n\u001a\0");

        var e = Assert.Throws<SwException>(() => DxfParser.Parse(f.Path));
        Assert.Contains("binary", e.Message);
    }

    [Fact]
    public void A_file_that_is_not_dxf_is_refused()
    {
        using var f = TempFile.Write("hello\nworld\n");

        Assert.Throws<SwException>(() => DxfParser.Parse(f.Path));
    }

    [Fact]
    public void An_empty_drawing_has_no_box()
    {
        Assert.False(new DxfBuilder().Other("TEXT").Parse().HasBox);
    }
}
