using System.Text.Json;
using System.Text.RegularExpressions;
using Solidworks_MCP_NET.Prompts;

namespace Solidworks_MCP_NET.Tests;

/// <summary>The extension manifest, README and skill describe the tools the server really has.</summary>
public partial class DocsConsistencyTests
{
    private static readonly SortedSet<string> Declared = [.. Repo.DeclaredTools.Keys];

    // snake_case words in the docs that are not tools: reply fields and the MCP prompt
    private static readonly HashSet<string> NotTools = ["fully_defined", "get_prompt", "modeling_strategy", "fillet_radius"];

    [Fact]
    public void Every_tool_has_a_description()
    {
        Assert.NotEmpty(Declared);
        Assert.All(Repo.DeclaredTools, t => Assert.False(string.IsNullOrWhiteSpace(t.Value), $"{t.Key} has no [Description]"));
    }

    [Fact]
    public void The_extension_manifest_lists_every_tool_once()
    {
        using var doc = JsonDocument.Parse(Repo.Read("extension", "manifest.json"));
        var tools = doc.RootElement.GetProperty("tools").EnumerateArray().ToList();
        var names = tools.Select(t => t.GetProperty("name").GetString()!).ToList();

        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Equal(Declared, new SortedSet<string>(names));
        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.GetProperty("description").GetString()), $"{t.GetProperty("name")} has no description in the manifest"));
    }

    [Fact]
    public void The_readme_tool_table_lists_every_tool()
    {
        string readme = Repo.Read("README.md");
        var section = ToolsSection().Match(readme);
        Assert.True(section.Success, "README has no '## Tools (N)' section");

        // a row may name more than one tool: | `create_new_part` / `create_new_assembly` |
        var rows = new SortedSet<string>(TableFirstCell().Matches(section.Groups["body"].Value)
            .SelectMany(m => Backticked().Matches(m.Groups[1].Value).Select(b => b.Groups[1].Value)));

        Assert.True(Declared.SetEquals(rows),
            $"Missing from the README table: [{string.Join(", ", Declared.Except(rows))}]; not tools: [{string.Join(", ", rows.Except(Declared))}]");
        Assert.Equal(Declared.Count, int.Parse(section.Groups["count"].Value));
    }

    [Fact]
    public void Every_tool_count_in_the_readme_matches()
    {
        var counts = ToolCount().Matches(Repo.Read("README.md")).Select(m => int.Parse(m.Groups[1].Value)).ToList();

        Assert.NotEmpty(counts);
        Assert.All(counts, c => Assert.Equal(Declared.Count, c));
    }

    [Fact]
    public void The_skill_names_only_tools_that_exist()
    {
        // `verb_noun` words in backticks whose verb starts a real tool name, such as `create_plane` or `draw_shapes`
        var verbs = Declared.Select(n => n.Split('_')[0]).ToHashSet();   // a one-word tool such as `sweep` is its own verb
        var unknown = BacktickWord().Matches(Repo.Read("plugin", "skills", "solidworks-modeling", "SKILL.md"))
            .Select(m => m.Groups[1].Value)
            .Where(w => verbs.Contains(w[..w.IndexOf('_')]) && !Declared.Contains(w) && !NotTools.Contains(w))
            .Distinct()
            .ToList();

        Assert.Empty(unknown);
    }

    [Fact]
    public void The_modeling_prompt_is_the_skill_without_its_front_matter()
    {
        string prompt = ModelingPrompt.ModelingStrategy();
        string skill = Repo.Read("plugin", "skills", "solidworks-modeling", "SKILL.md").Replace("\r\n", "\n");

        Assert.StartsWith("# SolidWorks modeling", prompt);
        Assert.DoesNotContain("description:", prompt[..200]);
        Assert.EndsWith(prompt, skill.TrimEnd());
    }

    [Fact]
    public void The_server_instructions_name_only_tools_that_exist()
    {
        var named = SnakeWord().Matches(ModelingPrompt.Instructions).Select(m => m.Value)
            .Where(w => !NotTools.Contains(w));

        // sheet_metal_* stands for every tool that starts with sheet_metal_
        Assert.All(named, w => Assert.True(w.EndsWith('*') ? Declared.Any(d => d.StartsWith(w.TrimEnd('*'))) : Declared.Contains(w), $"'{w}' in the server instructions is not a tool"));
    }

    [GeneratedRegex(@"^## Tools \((?<count>\d+)\)\s*$(?<body>.*?)^## ", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex ToolsSection();

    [GeneratedRegex(@"^\| (`[a-z0-9_]+`(?: / `[a-z0-9_]+`)*) \|", RegexOptions.Multiline)]
    private static partial Regex TableFirstCell();

    [GeneratedRegex(@"`([a-z0-9_]+)`")]
    private static partial Regex Backticked();

    [GeneratedRegex(@"\b(?:all |Tools \()(\d+)(?: tools|\))")]
    private static partial Regex ToolCount();

    [GeneratedRegex(@"`([a-z]+_[a-z0-9_]+)`")]
    private static partial Regex BacktickWord();

    [GeneratedRegex(@"\b[a-z]+(?:_[a-z0-9*]+)+")]
    private static partial Regex SnakeWord();
}
