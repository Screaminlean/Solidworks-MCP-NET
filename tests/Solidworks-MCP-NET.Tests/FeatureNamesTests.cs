using Solidworks_MCP_NET.Services;
using Solidworks_MCP_NET.Tools;

namespace Solidworks_MCP_NET.Tests;

public class FeatureNamesTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("  Mounting Flange ", "Mounting Flange")]
    [InlineData("Ø6 Bore", "Ø6 Bore")]
    public void A_name_is_trimmed_and_blank_means_none(string? given, string? expected)
        => Assert.Equal(expected, FeatureNames.Clean(given));

    [Theory]
    [InlineData("D1@Sketch1")]
    [InlineData("Line\nbreak")]
    public void A_name_SolidWorks_would_refuse_is_an_error(string name)
        => Assert.Throws<SwException>(() => FeatureNames.Clean(name));

    [Fact]
    public void A_very_long_name_is_an_error()
        => Assert.Throws<SwException>(() => FeatureNames.Clean(new string('x', 201)));

    [Fact]
    public void A_taken_name_gets_the_next_free_number()
    {
        Assert.Equal("Cut 5mm", FeatureNames.Unique("Cut 5mm", ["Boss-Extrude1"]));
        Assert.Equal("Cut 5mm (2)", FeatureNames.Unique("Cut 5mm", ["cut 5MM"]));
        Assert.Equal("Cut 5mm (4)", FeatureNames.Unique("Cut 5mm", ["Cut 5mm", "Cut 5mm (2)", "Cut 5mm (3)"]));
    }

    [Theory]
    [InlineData(20, "mm", "20mm")]
    [InlineData(2.5, "mm", "2.5mm")]
    [InlineData(0.123456, "m", "0.1235m")]
    [InlineData(0.25, "inch", "0.25in")]
    [InlineData(1, "\"", "1in")]
    [InlineData(3, "feet", "3ft")]
    [InlineData(-0.0, "mm", "0mm")]
    public void A_length_reads_short(double value, string unit, string expected)
        => Assert.Equal(expected, FeatureNames.Len(value, unit));

    [Fact]
    public void An_angle_has_a_degree_sign() => Assert.Equal("22.5°", FeatureNames.Deg(22.5));

    [Theory]
    [InlineData("Sketch1", true)]
    [InlineData("sketch12", true)]
    [InlineData("3DSketch2", true)]
    [InlineData("Base Outline", false)]
    [InlineData("Sketch1 copy", false)]
    [InlineData("Helix1", false)]
    public void Only_SolidWorks_own_sketch_names_count_as_default(string name, bool expected)
        => Assert.Equal(expected, FeatureNames.HasDefaultName(name));
}
