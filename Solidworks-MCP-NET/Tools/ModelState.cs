using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tools;

/// <summary>
/// Reads the editable state of a part: its features, their driving dimensions, suppression and rebuild errors.
/// Shared by the modify tools and by checkpoints, which record and restore the same values.
/// </summary>
internal static class ModelState
{
    /// <summary>A feature in error, as tool replies report it.</summary>
    public sealed record FeatureError(string feature, int error_code, string error);

    public sealed record Feat(int Id, string Name, string Type, dynamic Feature);

    /// <summary>
    /// One dimension, attributed to the feature that owns it. A feature also lists the dimensions of the sketch it
    /// absorbed (Boss-Extrude1 shows D1@Sketch1), so ownership comes from the dimension's full name, not from the
    /// feature it was found under.
    /// </summary>
    public sealed record Dim(string Name, string ShortName, string FullName, int OwnerId, string Owner, string OwnerType,
        string Kind, bool Angular, bool Driving, bool ReadOnly, double SystemValue, dynamic Dimension);

    // swInConfigurationOpts_e.swThisConfiguration / swSetValueInConfiguration_e.swSetValue_InThisConfiguration
    public const int ThisConfiguration = 1;
    private const int Driving = 2;   // swDimensionDrivenState_e.swDimensionDriving

    public static List<Feat> Features(dynamic doc)
    {
        var list = new List<Feat>();
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
            list.Add(new Feat((int)f.GetID(), (string)f.Name, (string)f.GetTypeName2(), f));
        return list;
    }

    /// <summary>The feature with this name (case-insensitive), or null.</summary>
    public static Feat? Find(IEnumerable<Feat> feats, string name)
        => feats.FirstOrDefault(f => string.Equals(f.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string KindName(int type) => type switch
    {
        2 or 11 or 12 or 14 or 15 => type switch { 11 => "horizontal", 12 => "vertical", _ => "linear" },
        1 or 7 or 8 => "ordinate",
        3 or 16 => "angular",
        4 => "arc_length",
        5 => "radius",
        6 => "diameter",
        10 => "chamfer",
        _ => "other",
    };

    /// <summary>Every dimension in the part, once each, in feature-tree order.</summary>
    public static List<Dim> Dimensions(dynamic doc) => Dimensions((object)doc, Features(doc));

    public static List<Dim> Dimensions(object docObj, List<Feat> feats)
    {
        var byName = new Dictionary<string, Feat>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in feats) byName.TryAdd(f.Name, f);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<Dim>();
        foreach (var f in feats)
        {
            dynamic feat = f.Feature;
            dynamic? dd;
            try { dd = feat.GetFirstDisplayDimension(); } catch { continue; }
            for (; dd is not null; dd = feat.GetNextDisplayDimension(dd))
            {
                dynamic? d = dd.GetDimension2(0);
                if (d is null) continue;
                string full = (string)d.FullName;
                if (!seen.Add(full)) continue;
                string[] parts = full.Split('@');
                string ownerName = parts.Length > 1 ? parts[1] : f.Name;
                Feat owner = byName.TryGetValue(ownerName, out var o) ? o : f;
                int type = 0;
                try { type = (int)dd.Type2; } catch { /* unknown kind */ }
                string kind = KindName(type);
                list.Add(new Dim((string)d.Name, $"{parts[0]}@{ownerName}", full, owner.Id, owner.Name, owner.Type, kind,
                    kind == "angular", Convert.ToInt32(d.DrivenState) == Driving, Convert.ToBoolean(d.ReadOnly),
                    (double)d.SystemValue, d));
            }
        }
        return list;
    }

    /// <summary>A dimension value in user terms: degrees for angles, else the length unit.</summary>
    public static double UserValue(Dim d, string? unit)
        => Math.Round(d.Angular ? d.SystemValue * 180 / Math.PI : d.SystemValue / Units.Meters(1, unit), 6) + 0.0;

    public static double SystemValue(bool angular, double value, string? unit)
        => angular ? value * Math.PI / 180 : Units.Meters(value, unit);

    /// <summary>Features that report a rebuild error, by feature ID: name and error code.</summary>
    public static Dictionary<int, (string Name, int Code)> Errors(dynamic doc)
    {
        var errs = new Dictionary<int, (string, int)>();
        for (dynamic? f = doc.FirstFeature(); f is not null; f = f.GetNextFeature())
        {
            try
            {
                int code = (int)f.GetErrorCode();
                if (code != 0) errs[(int)f.GetID()] = ((string)f.Name, code);
            }
            catch { /* GetErrorCode is not available on every feature type */ }
        }
        return errs;
    }

    /// <summary>Errors in <paramref name="after"/> that were not already there in <paramref name="before"/>.</summary>
    public static List<FeatureError> NewErrors(Dictionary<int, (string Name, int Code)> before, Dictionary<int, (string Name, int Code)> after)
        => after.Where(e => !before.TryGetValue(e.Key, out var b) || b.Code != e.Value.Code)
                .Select(e => new FeatureError(e.Value.Name, e.Value.Code, ErrorText(e.Value.Code))).ToList();

    public static string Describe(List<FeatureError> errors) => string.Join("; ", errors.Select(e => $"{e.feature}: {e.error}"));

    /// <summary>swFeatureError_e, in words, for the codes a dimension change typically causes.</summary>
    public static string ErrorText(int code) => code switch
    {
        1 => "unknown error",
        10 or 11 or 13 => "fillet lost its edges or faces",
        12 => "invalid fillet radius",
        14 => "fillet failed on the model geometry",
        15 => "fillet radius too small",
        16 => "fillet cannot be extended",
        17 => "fillet radius would eliminate a face or edge",
        18 or 19 => "fillet radius too big",
        30 => "extrusion would make disjoint bodies",
        31 => "extrusion end not found",
        32 => "extrusion has bad geometric conditions",
        33 or 34 or 35 => "cut contour is invalid",
        36 or 37 => "extrusion contour is invalid",
        51 => "sketch lost an external reference",
        71 => "cut does not intersect the model",
        72 => "sketch contains a self-intersecting contour",
        _ => $"error code {code} (swFeatureError_e)",
    };

    /// <summary>Total volume of the part's visible solid bodies, in cubic metres.</summary>
    public static double Volume(dynamic doc)
    {
        double total = 0;
        if (doc.GetBodies2(0, true) is not object[] bodies) return 0;
        foreach (dynamic b in bodies)
            total += ((Array)b.GetMassProperties(1.0)).Cast<object>().Select(Convert.ToDouble).ElementAt(3);
        return total;
    }

    /// <summary>IDs of the features that are suppressed in the active configuration.</summary>
    public static HashSet<int> Suppressed(List<Feat> feats)
    {
        var ids = new HashSet<int>();
        foreach (var f in feats)
        {
            try { if ((bool)f.Feature.IsSuppressed()) ids.Add(f.Id); }
            catch { /* not suppressible */ }
        }
        return ids;
    }

    /// <summary>swSetValueReturnStatus_e, in words.</summary>
    public static string SetStatusText(int status) => status switch
    {
        0 => "ok",
        1 => "SolidWorks refused the value",
        2 => "invalid value",
        3 => "the dimension is driven (a reference dimension), not driving",
        4 => "the model is not loaded",
        5 => "the feature that owns it is frozen",
        _ => $"status {status}",
    };

    /// <summary>Sets a dimension in the active configuration. Returns the swSetValueReturnStatus_e code.</summary>
    public static int Set(dynamic dimension, double systemValue)
        => Convert.ToInt32(dimension.SetSystemValue3(systemValue, ThisConfiguration, null));

    /// <summary>Sets a feature's suppression in the active configuration. Unsuppress also brings back the features that depend on it.</summary>
    public static bool Suppress(dynamic feature, bool suppress)
        => (bool)feature.SetSuppression2(suppress ? 0 : 2, ThisConfiguration, null); // swSuppressFeature / swUnSuppressDependent
}
