using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Server;
using Solidworks_MCP_NET.Services;

namespace Solidworks_MCP_NET.Tests;

/// <summary>Paths in the repository and the tools the server assembly declares.</summary>
internal static class Repo
{
    public static string Root { get; } = FindRoot();

    public static string File(params string[] parts) => Path.Combine([Root, .. parts]);

    public static string Read(params string[] parts) => System.IO.File.ReadAllText(File(parts));

    private static string FindRoot()
    {
        string? built = typeof(Repo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "RepoRoot")?.Value;
        if (built is not null && System.IO.File.Exists(Path.Combine(built, "Solidworks-MCP-NET.slnx"))) return built;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (System.IO.File.Exists(Path.Combine(dir.FullName, "Solidworks-MCP-NET.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Could not find the repository root (Solidworks-MCP-NET.slnx) above " + AppContext.BaseDirectory);
    }

    /// <summary>Every [McpServerTool] method in the server assembly: name and description.</summary>
    public static IReadOnlyDictionary<string, string> DeclaredTools { get; } = typeof(Units).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
        .Select(m => (Tool: m.GetCustomAttribute<McpServerToolAttribute>(), Desc: m.GetCustomAttribute<DescriptionAttribute>()?.Description))
        .Where(x => x.Tool is not null)
        .ToDictionary(x => x.Tool!.Name!, x => x.Desc ?? "");
}
