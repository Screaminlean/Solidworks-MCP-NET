using System.Text.Json;
using ModelContextProtocol;

namespace Solidworks_MCP_NET.Services;

/// <summary>
/// Formats tool output in the same [SUCCESS]/[ERROR] text style as the original server. Failures are thrown as
/// <see cref="McpException"/> so the MCP reply carries <c>isError: true</c> (the SDK shows an McpException's message
/// to the client); returning "[ERROR] ..." as plain text would look like a success to the client.
/// </summary>
public static class Reply
{
    public static string Do(Func<(string Message, object? Data)> action)
    {
        try
        {
            var (msg, data) = action();
            return Ok(msg, data);
        }
        catch (McpException) { throw; }
        // isError already marks the failure, so the text carries no "[ERROR]" prefix
        catch (SwException e) { throw new McpException(e.Message); }
        catch (Exception e) { throw new McpException($"{e.GetType().Name}: {e.Message}"); }
    }

    public static string Ok(string message, object? data = null)
        => "[SUCCESS] " + message + (data is null ? "" : "\nDetails: " + JsonSerializer.Serialize(data));

    public static string Err(string message) => "[ERROR] " + message;
}
