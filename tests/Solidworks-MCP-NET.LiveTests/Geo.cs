using System.Text.Json;

namespace Solidworks_MCP_NET.LiveTests;

/// <summary>Reading numbers and edges out of tool replies.</summary>
internal static class Geo
{
    public static double[] Arr(JsonElement e) => [.. e.EnumerateArray().Select(v => v.GetDouble())];

    public static double Num(JsonElement e, string name) => e.GetProperty(name).GetDouble();

    public static string Pt(double[] p) => FormattableString.Invariant($"{p[0]},{p[1]},{p[2]}");

    public static double Dist(double[] a, double[] b) => Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());

    public static void Near(double expected, double actual, double tol = 0.01, string? what = null)
        => Assert.True(Math.Abs(expected - actual) <= tol, $"{what ?? "value"}: expected {expected} ± {tol}, got {actual}");

    public static void Near(double[] expected, double[] actual, double tol = 0.01, string? what = null)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++) Near(expected[i], actual[i], tol, $"{what ?? "vector"}[{i}] of [{string.Join(", ", actual)}]");
    }

    public sealed record Edge(string Type, double[] Point, double[]? Start, double[]? End, double[]? Center, double? Radius)
    {
        public double Length => Start is null || End is null ? 0 : Dist(Start, End);
    }

    public static List<Edge> Edges(JsonElement geometry)
    {
        static double[]? A(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array ? Arr(v) : null;
        var edges = new List<Edge>();
        foreach (var body in geometry.GetProperty("bodies").EnumerateArray())
            foreach (var e in body.GetProperty("edges").EnumerateArray())
                edges.Add(new Edge(e.GetProperty("type").GetString()!, A(e, "point")!, A(e, "start"), A(e, "end"), A(e, "center"),
                    e.TryGetProperty("radius", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : null));
        return edges;
    }
}
