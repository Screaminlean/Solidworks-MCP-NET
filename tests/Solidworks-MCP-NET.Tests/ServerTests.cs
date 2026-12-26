using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Solidworks_MCP_NET.Prompts;

namespace Solidworks_MCP_NET.Tests;

/// <summary>Starts the built server as an MCP client would (stdio) and talks to it. None of these calls needs SolidWorks.</summary>
public sealed class ServerFixture : IAsyncLifetime
{
    public McpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        // the server is a project reference, so its exe sits next to this test assembly
        string server = Path.Combine(AppContext.BaseDirectory, "Solidworks-MCP-NET.exe");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "solidworks-test",
            Command = server,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
    }

    public async Task DisposeAsync() => await Client.DisposeAsync();
}

public class ServerTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    private McpClient Client => server.Client;

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] args) => args.ToDictionary(a => a.Key, a => a.Value);

    private static string Text(CallToolResult r) => string.Concat(r.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task Lists_every_declared_tool()
    {
        var tools = await Client.ListToolsAsync();

        Assert.Equal(new SortedSet<string>(Repo.DeclaredTools.Keys), new SortedSet<string>(tools.Select(t => t.Name)));
    }

    [Fact]
    public void Sends_the_modeling_instructions_on_initialize()
    {
        Assert.Equal(ModelingPrompt.Instructions, Client.ServerInstructions);
        Assert.Equal("Solidworks-MCP-NET", Client.ServerInfo?.Name);
    }

    [Fact]
    public async Task Serves_the_modeling_strategy_prompt()
    {
        var prompts = await Client.ListPromptsAsync();
        Assert.Contains(prompts, p => p.Name == "modeling_strategy");

        var result = await Client.GetPromptAsync("modeling_strategy");
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Messages).Content).Text;
        Assert.Equal(ModelingPrompt.ModelingStrategy(), text);
    }

    [Fact]
    public async Task Read_dxf_returns_the_geometry()
    {
        using var f = new DxfBuilder().Units(4)
            .LwPolyline(true, (0, 0, 0), (60, 0, 0), (60, 40, 0), (0, 40, 0))
            .Circle(30, 20, 5)
            .Save();

        var r = await Client.CallToolAsync("read_dxf", Args(("path", f.Path), ("unit", "mm")));

        string text = Text(r);
        Assert.NotEqual(true, r.IsError);
        Assert.StartsWith("[SUCCESS]", text);
        Assert.Contains("millimetres", text);
        Assert.Contains("\"closed\":true", text.Replace(" ", ""));
    }

    [Fact]
    public async Task A_failing_tool_reply_is_marked_as_an_error()
    {
        var r = await Client.CallToolAsync("read_dxf", Args(("path", @"C:\nowhere\drawing.dwg")));

        Assert.True(r.IsError);
        Assert.Contains("DWG", Text(r));
        Assert.DoesNotContain("[SUCCESS]", Text(r));
    }

    [Fact]
    public async Task Set_units_refuses_an_unknown_unit()
    {
        var r = await Client.CallToolAsync("set_units", Args(("unit", "parsec")));

        Assert.True(r.IsError);
        Assert.Contains("parsec", Text(r));
    }
}
