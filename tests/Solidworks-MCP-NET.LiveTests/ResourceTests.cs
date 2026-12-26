namespace Solidworks_MCP_NET.LiveTests;

[Collection(SolidWorksCollection.Name)]
public class ResourceTests(LiveServer sw)
{
    [LiveFact]
    public async Task SolidWorks_resource_use_is_reported()
    {
        foreach (var tool in new[] { "connect_solidworks", "get_solidworks_info" })
        {
            var r = await sw.Ok(tool);
            var res = r.GetProperty("resources");
            Assert.True(res.GetProperty("threads").GetInt32() > 0, $"{tool}: threads");
            Assert.True(res.GetProperty("handles").GetInt32() > 0, $"{tool}: handles");
            Assert.True(res.GetProperty("private_memory_mb").GetInt64() > 0, $"{tool}: memory");
        }
    }
}
