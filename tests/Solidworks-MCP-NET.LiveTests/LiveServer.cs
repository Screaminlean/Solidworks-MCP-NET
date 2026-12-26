using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// One SolidWorks: the live tests run one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Solidworks_MCP_NET.LiveTests;

/// <summary>A test that needs a running SolidWorks. It is skipped otherwise, so the tests never launch SolidWorks themselves.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (!LiveServer.SolidWorksRunning) Skip = "SolidWorks is not running. Start it to run the live tests.";
    }
}

/// <summary>A theory that needs a running SolidWorks, skipped otherwise like <see cref="LiveFactAttribute"/>.</summary>
public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute()
    {
        if (!LiveServer.SolidWorksRunning) Skip = "SolidWorks is not running. Start it to run the live tests.";
    }
}

[CollectionDefinition(Name)]
public sealed class SolidWorksCollection : ICollectionFixture<LiveServer>
{
    public const string Name = "SolidWorks";
}

/// <summary>The built server, started over stdio as an MCP client would, and connected to the running SolidWorks.</summary>
public sealed class LiveServer : IAsyncLifetime
{
    public static bool SolidWorksRunning => Process.GetProcessesByName("SLDWORKS").Length > 0;

    private McpClient? _client;

    public McpClient Client => _client ?? throw new InvalidOperationException("SolidWorks is not running.");

    public async Task InitializeAsync()
    {
        if (!SolidWorksRunning) return;
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "solidworks-live-test",
            Command = Path.Combine(AppContext.BaseDirectory, "Solidworks-MCP-NET.exe"),
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        _client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
        await Ok("connect_solidworks");
        await Ok("set_units", new { unit = "mm" });
    }

    public async Task DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync();
    }

    /// <summary>Calls a tool that must succeed and returns the reply's Details (an empty object when it has none).</summary>
    public async Task<JsonElement> Ok(string tool, object? args = null)
    {
        var (error, text) = await Call(tool, args);
        Assert.False(error, $"{tool} failed: {text}");
        int at = text.IndexOf("\nDetails: ", StringComparison.Ordinal);
        return at < 0 ? JsonDocument.Parse("{}").RootElement : JsonDocument.Parse(text[(at + 10)..]).RootElement;
    }

    /// <summary>Calls a tool that must fail and returns its error message.</summary>
    public async Task<string> Fails(string tool, object? args = null)
    {
        var (error, text) = await Call(tool, args);
        Assert.True(error, $"{tool} should have failed but replied: {text}");
        return text;
    }

    /// <summary>The message line of a successful reply.</summary>
    public async Task<string> Message(string tool, object? args = null)
    {
        var (error, text) = await Call(tool, args);
        Assert.False(error, $"{tool} failed: {text}");
        return text.Split('\n')[0];
    }

    private async Task<(bool Error, string Text)> Call(string tool, object? args)
    {
        var dict = new Dictionary<string, object?>();
        if (args is not null)
            foreach (var p in JsonSerializer.SerializeToElement(args).EnumerateObject()) dict[p.Name] = p.Value;
        CallToolResult r = await Client.CallToolAsync(tool, dict);
        return (r.IsError == true, string.Concat(r.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }

    /// <summary>A new part, closed without saving when the test ends.</summary>
    public async Task<TestPart> NewPart()
    {
        string msg = await Message("create_new_part");
        return new TestPart(this, msg[(msg.LastIndexOf(':') + 1)..].Trim());
    }

    /// <summary>A new assembly, closed without saving when the test ends.</summary>
    public async Task<TestPart> NewAssembly()
    {
        string msg = await Message("create_new_assembly");
        return new TestPart(this, msg[(msg.LastIndexOf(':') + 1)..].Trim());
    }

    public async Task<double> Volume() => (await Ok("get_model_summary")).GetProperty("total_volume").GetDouble();
}

public sealed class TestPart(LiveServer server, string title) : IAsyncDisposable
{
    public string Title { get; } = title;

    public async ValueTask DisposeAsync()
    {
        // close_document closes the active document: only close it while it is still this test's part
        var info = await server.Ok("get_document_info");
        if (info.GetProperty("title").GetString() == Title) await server.Ok("close_document", new { save = false });
    }
}
