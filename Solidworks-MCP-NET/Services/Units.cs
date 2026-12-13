namespace Solidworks_MCP_NET.Services;

/// <summary>Converts user-facing lengths to metres (the SolidWorks API's native unit).</summary>
public static class Units
{
    private static readonly Dictionary<string, double> ToMeters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["m"] = 1.0, ["mm"] = 0.001, ["cm"] = 0.01,
        ["inch"] = 0.0254, ["in"] = 0.0254, ["inches"] = 0.0254, ["\""] = 0.0254,
        ["ft"] = 0.3048, ["feet"] = 0.3048, ["'"] = 0.3048,
    };

    public static string Default { get; private set; } = "mm";

    public static bool IsValid(string unit) => ToMeters.ContainsKey(unit);

    public static void SetDefault(string unit)
    {
        if (!IsValid(unit)) throw new ArgumentException($"Unknown unit '{unit}'. Use mm, cm, m, inch or ft.");
        Default = unit;
    }

    /// <summary>Value in the given unit (or the default unit) converted to metres. Unknown units fall back to mm.</summary>
    public static double Meters(double value, string? unit = null)
        => value * (ToMeters.TryGetValue(unit ?? Default, out var f) ? f : 0.001);

    public static string Label(string? unit) => unit ?? Default;
}
