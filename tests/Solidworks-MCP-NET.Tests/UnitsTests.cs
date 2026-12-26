using Solidworks_MCP_NET.Services;
using Solidworks_MCP_NET.Tools;

namespace Solidworks_MCP_NET.Tests;

// Units.Default is process-wide state, so these tests do not run alongside the others (see AssemblyInfo.cs)
public class UnitsTests
{
    [Theory]
    [InlineData("mm", 0.001)]
    [InlineData("cm", 0.01)]
    [InlineData("m", 1.0)]
    [InlineData("inch", 0.0254)]
    [InlineData("in", 0.0254)]
    [InlineData("inches", 0.0254)]
    [InlineData("\"", 0.0254)]
    [InlineData("ft", 0.3048)]
    [InlineData("feet", 0.3048)]
    [InlineData("'", 0.3048)]
    [InlineData("MM", 0.001)]
    [InlineData("Inch", 0.0254)]
    public void One_unit_in_metres(string unit, double metres)
    {
        Assert.True(Units.IsValid(unit));
        Assert.Equal(metres, Units.Meters(1, unit), 12);
    }

    [Fact]
    public void Converts_a_value()
    {
        Assert.Equal(0.0635, Units.Meters(2.5, "inch"), 12);
        Assert.Equal(-0.012, Units.Meters(-12, "mm"), 12);
    }

    [Fact]
    public void An_unknown_unit_falls_back_to_millimetres()
    {
        Assert.False(Units.IsValid("furlong"));
        Assert.Equal(0.005, Units.Meters(5, "furlong"), 12);
    }

    [Fact]
    public void The_default_unit_applies_when_none_is_given()
    {
        string before = Units.Default;
        try
        {
            Units.SetDefault("inch");
            Assert.Equal("inch", Units.Default);
            Assert.Equal(0.0254, Units.Meters(1), 12);
            Assert.Equal("inch", Units.Label(null));
            Assert.Equal("cm", Units.Label("cm"));
        }
        finally { Units.SetDefault(before); }
    }

    [Fact]
    public void Setting_an_unknown_default_is_refused_and_changes_nothing()
    {
        string before = Units.Default;

        var e = Assert.Throws<ArgumentException>(() => Units.SetDefault("parsec"));
        Assert.Contains("parsec", e.Message);
        Assert.Equal(before, Units.Default);
    }

    [Fact]
    public void Dimension_values_convert_to_system_units()
    {
        Assert.Equal(Math.PI / 4, ModelState.SystemValue(true, 45, "inch"), 12);   // angles are degrees whatever the unit
        Assert.Equal(0.0254, ModelState.SystemValue(false, 1, "inch"), 12);
    }
}
