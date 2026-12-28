using System.Globalization;
using System.Text.RegularExpressions;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Names for the sketches and features the tools make. A tool that is given a name uses it, and checks it before it
/// builds anything. A tool given no name uses a descriptive name built from its values (such as "Extrude 20mm"), where
/// it has one, in place of SolidWorks' "Boss-Extrude3". Otherwise SolidWorks' own name stays.
/// </summary>
internal static partial class FeatureNames
{
    public const string NameDoc = "Optional name for the new feature as it shows in the feature tree, e.g. 'Mounting Flange'. Default: a name built from the values, such as 'Extrude 20mm'.";
    public const string SketchNameDoc = "Optional name for the new sketch, e.g. 'Flange Profile' (default: SolidWorks names it Sketch1, Sketch2...).";

    /// <summary>The name to use, trimmed, or null for none. Throws if SolidWorks would not accept it.</summary>
    public static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string n = name.Trim();
        // '@' separates a dimension from its feature (D1@Sketch1), so SolidWorks refuses it in a feature name.
        if (n.Contains('@')) throw new SwException($"'{n}' contains '@', which SolidWorks does not allow in a feature name.");
        if (n.Any(char.IsControl)) throw new SwException("A feature name cannot contain control characters such as line breaks.");
        if (n.Length > 200) throw new SwException("A feature name can be at most 200 characters.");
        return n;
    }

    /// <summary>Checks an explicit name before anything is built: valid, and not already used in the part.</summary>
    public static string? Check(dynamic doc, string? name)
    {
        string? n = Clean(name);
        if (n is not null && Taken(doc).Contains(n)) throw new SwException($"A feature named '{n}' already exists. Choose another name.");
        return n;
    }

    /// <summary>Every feature name in the part, sub-features (such as absorbed sketches) included.</summary>
    public static HashSet<string> Taken(dynamic doc)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            names.Add((string)f.Name);
            try { for (dynamic? s = f.GetFirstSubFeature(); s is not null; s = s.GetNextSubFeature()) names.Add((string)s.Name); }
            catch { /* no sub-features */ }
        }
        return names;
    }

    /// <summary><paramref name="wanted"/>, or "wanted (2)", "wanted (3)"... if that is taken.</summary>
    public static string Unique(string wanted, ICollection<string> taken)
    {
        bool Free(string n) => !taken.Any(t => string.Equals(t, n, StringComparison.OrdinalIgnoreCase));
        if (Free(wanted)) return wanted;
        for (int i = 2; ; i++)
            if (Free($"{wanted} ({i})")) return $"{wanted} ({i})";
    }

    /// <summary>A number for a name: at most 4 decimals, no trailing zeros, invariant culture.</summary>
    public static string Num(double v) => (Math.Round(v, 4) + 0.0).ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>A length for a name, such as 20mm or 0.25in.</summary>
    public static string Len(double v, string? unit) => Num(v) + ShortUnit(unit);

    public static string Deg(double v) => Num(v) + "°";

    private static string ShortUnit(string? unit) => Units.Label(unit).ToLowerInvariant() switch
    {
        "inch" or "inches" or "in" or "\"" => "in",
        "ft" or "feet" or "'" => "ft",
        var u => u,
    };

    /// <summary>
    /// Gives a feature that was just made its name: <paramref name="name"/> (already checked), else <paramref name="fallback"/>
    /// made unique, else leaves SolidWorks' name. Returns the name it ends up with; a name SolidWorks refused adds a note.
    /// </summary>
    public static string Apply(dynamic doc, dynamic feature, string? name, string? fallback, List<string>? notes = null)
    {
        string current = feature.Name;
        string? wanted = name ?? fallback;
        if (wanted is null || string.Equals(current, wanted, StringComparison.Ordinal)) return current;
        if (name is null)
        {
            var taken = Taken(doc);
            taken.Remove(current);
            wanted = Unique(wanted, taken);
        }
        try { feature.Name = wanted; } catch { /* read back below */ }
        string now = feature.Name;
        if (!string.Equals(now, wanted, StringComparison.Ordinal))
            notes?.Add($"SolidWorks did not accept the name '{wanted}', so the feature keeps the name {now}.");
        return now;
    }

    /// <summary>A sketch that still has the name SolidWorks gave it (Sketch3, 3DSketch1).</summary>
    public static bool HasDefaultName(string sketchName) => DefaultSketchName().IsMatch(sketchName);

    /// <summary>
    /// After a feature given a name was built from a sketch that still has SolidWorks' name, names the sketch after it, such as
    /// "Mounting Flange Sketch", so the two read together in the feature tree. A sketch that was already named keeps its name.
    /// </summary>
    public static void NameSketch(dynamic doc, object? sketchFeature, string? featureName, string role, List<string> notes)
    {
        if (featureName is null || sketchFeature is null) return;
        dynamic sk = sketchFeature;
        string was = sk.Name;
        if (!HasDefaultName(was)) return;
        var taken = Taken(doc);
        taken.Remove(was);
        string wanted = Unique($"{featureName} {role}", taken);
        try { sk.Name = wanted; } catch { /* read back below */ }
        if (string.Equals((string)sk.Name, wanted, StringComparison.Ordinal)) notes.Add($"{was} renamed to '{wanted}'.");
    }

    /// <summary>Notes as a sentence to append to a reply.</summary>
    public static string Text(List<string> notes) => notes.Count == 0 ? "" : " " + string.Join(" ", notes);

    [GeneratedRegex(@"^(3D)?Sketch\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultSketchName();
}
