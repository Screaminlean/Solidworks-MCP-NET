using Solidworks_MCP_NET.Tools;

namespace Solidworks_MCP_NET.Tests;

/// <summary>How set_dimensions, edit_extrude and the other edit tools decide that a change broke the part.</summary>
public class FeatureErrorTests
{
    [Fact]
    public void Only_new_or_changed_errors_count()
    {
        var before = new Dictionary<int, (string Name, int Code)> { [1] = ("Fillet1", 12), [2] = ("Cut-Extrude1", 71) };
        var after = new Dictionary<int, (string Name, int Code)> { [1] = ("Fillet1", 12), [2] = ("Cut-Extrude1", 33), [3] = ("Boss-Extrude2", 30) };

        var errors = ModelState.NewErrors(before, after);

        Assert.Equal(["Cut-Extrude1", "Boss-Extrude2"], errors.Select(e => e.feature));
        Assert.Equal("Cut-Extrude1: cut contour is invalid; Boss-Extrude2: extrusion would make disjoint bodies", ModelState.Describe(errors));
    }

    [Fact]
    public void An_error_that_goes_away_is_not_reported()
    {
        var before = new Dictionary<int, (string Name, int Code)> { [1] = ("Fillet1", 12) };

        Assert.Empty(ModelState.NewErrors(before, []));
    }

    [Theory]
    [InlineData(71, "cut does not intersect the model")]
    [InlineData(18, "fillet radius too big")]
    [InlineData(999, "error code 999 (swFeatureError_e)")]
    public void Error_codes_in_words(int code, string text) => Assert.Equal(text, ModelState.ErrorText(code));
}
