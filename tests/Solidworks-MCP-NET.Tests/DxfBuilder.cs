using System.Globalization;
using System.Text;
using Solidworks_MCP_NET.Tools;

namespace Solidworks_MCP_NET.Tests;

/// <summary>Writes small ASCII DXF files for the parser tests: group code and value on alternate lines.</summary>
internal sealed class DxfBuilder
{
    private readonly StringBuilder _header = new(), _tables = new(), _entities = new();

    private static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static void Pair(StringBuilder sb, int code, string value) => sb.Append(code).Append('\n').Append(value).Append('\n');

    public DxfBuilder Version(string acadver) { Pair(_header, 9, "$ACADVER"); Pair(_header, 1, acadver); return this; }

    public DxfBuilder Units(int insunits) { Pair(_header, 9, "$INSUNITS"); Pair(_header, 70, insunits.ToString(CultureInfo.InvariantCulture)); return this; }

    public DxfBuilder Layer(string name) { Pair(_tables, 0, "LAYER"); Pair(_tables, 2, name); Pair(_tables, 70, "0"); return this; }

    public DxfBuilder Line(double x1, double y1, double x2, double y2, string layer = "0")
    {
        Pair(_entities, 0, "LINE"); Pair(_entities, 8, layer);
        Pair(_entities, 10, N(x1)); Pair(_entities, 20, N(y1)); Pair(_entities, 11, N(x2)); Pair(_entities, 21, N(y2));
        return this;
    }

    public DxfBuilder Circle(double cx, double cy, double r, string layer = "0")
    {
        Pair(_entities, 0, "CIRCLE"); Pair(_entities, 8, layer);
        Pair(_entities, 10, N(cx)); Pair(_entities, 20, N(cy)); Pair(_entities, 40, N(r));
        return this;
    }

    /// <summary>A counter-clockwise arc from <paramref name="a0"/> to <paramref name="a1"/> degrees.</summary>
    public DxfBuilder Arc(double cx, double cy, double r, double a0, double a1, string layer = "0")
    {
        Pair(_entities, 0, "ARC"); Pair(_entities, 8, layer);
        Pair(_entities, 10, N(cx)); Pair(_entities, 20, N(cy)); Pair(_entities, 40, N(r));
        Pair(_entities, 50, N(a0)); Pair(_entities, 51, N(a1));
        return this;
    }

    public DxfBuilder LwPolyline(bool closed, params (double X, double Y, double Bulge)[] pts)
    {
        Pair(_entities, 0, "LWPOLYLINE"); Pair(_entities, 8, "0");
        Pair(_entities, 90, pts.Length.ToString(CultureInfo.InvariantCulture)); Pair(_entities, 70, closed ? "1" : "0");
        foreach (var (x, y, b) in pts)
        {
            Pair(_entities, 10, N(x)); Pair(_entities, 20, N(y));
            if (b != 0) Pair(_entities, 42, N(b));
        }
        return this;
    }

    /// <summary>An old-style POLYLINE: a header entity, one VERTEX entity per point, then SEQEND.</summary>
    public DxfBuilder Polyline(bool closed, params (double X, double Y, double Bulge)[] pts)
    {
        Pair(_entities, 0, "POLYLINE"); Pair(_entities, 8, "0"); Pair(_entities, 66, "1"); Pair(_entities, 70, closed ? "1" : "0");
        foreach (var (x, y, b) in pts)
        {
            Pair(_entities, 0, "VERTEX"); Pair(_entities, 8, "0");
            Pair(_entities, 10, N(x)); Pair(_entities, 20, N(y));
            if (b != 0) Pair(_entities, 42, N(b));
        }
        Pair(_entities, 0, "SEQEND");
        return this;
    }

    /// <summary>An entity the parser only counts, such as TEXT or SPLINE.</summary>
    public DxfBuilder Other(string kind) { Pair(_entities, 0, kind); Pair(_entities, 8, "0"); Pair(_entities, 10, "0"); Pair(_entities, 20, "0"); return this; }

    public string Text()
    {
        var sb = new StringBuilder();
        if (_header.Length > 0) { Pair(sb, 0, "SECTION"); Pair(sb, 2, "HEADER"); sb.Append(_header); Pair(sb, 0, "ENDSEC"); }
        if (_tables.Length > 0)
        {
            Pair(sb, 0, "SECTION"); Pair(sb, 2, "TABLES"); Pair(sb, 0, "TABLE"); Pair(sb, 2, "LAYER");
            sb.Append(_tables);
            Pair(sb, 0, "ENDTAB"); Pair(sb, 0, "ENDSEC");
        }
        Pair(sb, 0, "SECTION"); Pair(sb, 2, "ENTITIES"); sb.Append(_entities); Pair(sb, 0, "ENDSEC");
        Pair(sb, 0, "EOF");
        return sb.ToString();
    }

    /// <summary>Writes the file to a temporary path; delete it with <see cref="TempFile.Dispose"/>.</summary>
    public TempFile Save() => TempFile.Write(Text());

    public DxfModel Parse()
    {
        using var f = Save();
        return DxfParser.Parse(f.Path);
    }
}

internal sealed class TempFile : IDisposable
{
    public string Path { get; }

    private TempFile(string path) => Path = path;

    public static TempFile Write(string text, string extension = ".dxf")
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "swmcp-test-" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllText(path, text);
        return new TempFile(path);
    }

    public void Dispose()
    {
        try { File.Delete(Path); } catch (IOException) { }
    }
}
