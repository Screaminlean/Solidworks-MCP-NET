using Solidworks_MCP_NET.Tools;
using static Solidworks_MCP_NET.Tools.DxfToSketchTools;

namespace Solidworks_MCP_NET.Tests;

/// <summary>Contour grouping (<see cref="DxfParser.Loops"/>) and the shapes dxf_to_sketch recognises in them.</summary>
public class DxfContourTests
{
    private const double Tol = 0.001;

    private static List<DxfLoop> Loops(DxfBuilder b) => DxfParser.Loops(b.Parse().Segments);

    private static Shape? Recognise(DxfBuilder b) => DxfToSketchTools.Recognise(Assert.Single(Loops(b)), Tol);

    [Fact]
    public void Separate_rectangles_are_separate_closed_contours()
    {
        var loops = Loops(new DxfBuilder()
            .LwPolyline(true, (0, 0, 0), (10, 0, 0), (10, 10, 0), (0, 10, 0))
            .LwPolyline(true, (20, 0, 0), (30, 0, 0), (30, 5, 0), (20, 5, 0)));

        Assert.Equal(2, loops.Count);
        Assert.All(loops, l => { Assert.True(l.Closed); Assert.Equal(4, l.Count); });
        Assert.Contains(loops, l => l.MinX == 20 && l.MaxX == 30 && l.MaxY == 5);
    }

    [Fact]
    public void Separate_lines_that_share_end_points_form_one_contour()
    {
        var loop = Assert.Single(Loops(new DxfBuilder().Line(0, 0, 10, 0).Line(10, 0, 10, 10).Line(10, 10, 0, 0)));

        Assert.True(loop.Closed);
        Assert.Equal(3, loop.Count);
    }

    [Fact]
    public void An_open_chain_is_not_closed()
    {
        var loop = Assert.Single(Loops(new DxfBuilder().Line(0, 0, 40, 0).Line(40, 0, 40, 30)));

        Assert.False(loop.Closed);
    }

    [Fact]
    public void End_points_within_a_micrometre_join()
    {
        var loop = Assert.Single(Loops(new DxfBuilder().Line(0, 0, 10, 0).Line(10.0001, 0, 10, 10).Line(10, 10, 0, 0.0002)));

        Assert.True(loop.Closed);
    }

    [Fact]
    public void A_branch_leaves_the_contour_open()
    {
        var loop = Assert.Single(Loops(new DxfBuilder()
            .LwPolyline(true, (0, 0, 0), (10, 0, 0), (10, 10, 0), (0, 10, 0))
            .Line(10, 10, 20, 20)));

        Assert.False(loop.Closed);
    }

    [Fact]
    public void A_plain_rectangle_has_no_corner_radii()
    {
        var r = Assert.IsType<RoundedRect>(Recognise(new DxfBuilder().LwPolyline(true, (0, 0, 0), (60, 0, 0), (60, 40, 0), (0, 40, 0))));

        Assert.Equal(new RoundedRect(0, 0, 60, 40, 0, 0, 0, 0), r);
    }

    [Fact]
    public void A_rounded_rectangle_reports_each_corner_radius()
    {
        var r = Assert.IsType<RoundedRect>(Recognise(new DxfBuilder()
            .Line(5, 0, 52, 0).Arc(52, 8, 8, 270, 360)
            .Line(60, 8, 60, 37).Arc(57, 37, 3, 0, 90)
            .Line(57, 40, 5, 40).Arc(5, 35, 5, 90, 180)
            .Line(0, 35, 0, 5).Arc(5, 5, 5, 180, 270)));

        Assert.Equal(new RoundedRect(0, 0, 60, 40, Rbl: 5, Rbr: 8, Rtr: 3, Rtl: 5), r);
    }

    [Fact]
    public void One_rounded_corner_is_a_rounded_rectangle()
    {
        var r = Assert.IsType<RoundedRect>(Recognise(new DxfBuilder()
            .Line(5, 0, 60, 0).Line(60, 0, 60, 40).Line(60, 40, 0, 40).Line(0, 40, 0, 5).Arc(5, 5, 5, 180, 270)));

        Assert.Equal(new RoundedRect(0, 0, 60, 40, 5, 0, 0, 0), r);
    }

    [Fact]
    public void A_horizontal_slot_reports_centre_pitch_and_radius()
    {
        var s = Assert.IsType<SlotShape>(Recognise(new DxfBuilder()
            .Line(10, -5, 30, -5).Arc(30, 0, 5, 270, 90)
            .Line(30, 5, 10, 5).Arc(10, 0, 5, 90, 270)));

        Assert.Equal(new SlotShape(20, 0, 20, 5, false), s);
    }

    [Fact]
    public void A_vertical_slot_is_recognised()
    {
        var s = Assert.IsType<SlotShape>(Recognise(new DxfBuilder()
            .Line(3, 10, 3, 40).Arc(0, 40, 3, 0, 180)
            .Line(-3, 40, -3, 10).Arc(0, 10, 3, 180, 360)));

        Assert.Equal(new SlotShape(0, 25, 30, 3, true), s);
    }

    [Fact]
    public void A_triangle_is_not_a_known_shape()
    {
        Assert.Null(Recognise(new DxfBuilder().LwPolyline(true, (0, 0, 0), (10, 0, 0), (5, 8, 0))));
    }

    [Fact]
    public void A_rectangle_with_a_notch_is_not_a_rectangle()
    {
        Assert.Null(Recognise(new DxfBuilder().LwPolyline(true, (0, 0, 0), (60, 0, 0), (60, 40, 0), (30, 40, 0), (30, 30, 0), (20, 30, 0), (20, 40, 0), (0, 40, 0))));
    }

    [Fact]
    public void A_diagonal_slot_is_left_as_lines_and_arcs()
    {
        // ends at (0,0) and (10,10), radius sqrt 2: draw_slot only makes horizontal and vertical slots
        double r = Math.Sqrt(2);
        var loop = Assert.Single(Loops(new DxfBuilder()
            .Line(1, -1, 11, 9).Arc(10, 10, r, 315, 135)
            .Line(9, 11, -1, 1).Arc(0, 0, r, 135, 315)));

        Assert.True(loop.Closed);
        Assert.Null(DxfToSketchTools.Recognise(loop, Tol));
    }
}
