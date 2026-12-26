# Contributing

Thanks for your interest in improving SolidWorks MCP for .NET.

## Before you start

- Use Windows; the server uses SolidWorks COM and is not portable to Linux or macOS.
- Install a licensed SolidWorks 2021 SP4 or newer release and the .NET 11 SDK.
- Do not commit `bin/`, `obj/`, `.vs/`, `publish/`, generated packages, or local Visual Studio settings.

## Development

```powershell
dotnet restore Solidworks-MCP-NET/Solidworks-MCP-NET.csproj
dotnet build Solidworks-MCP-NET/Solidworks-MCP-NET.csproj
dotnet run --project Solidworks-MCP-NET/Solidworks-MCP-NET.csproj --no-build
```

The server communicates over MCP stdio. Do not write normal output to `stdout`; use `Console.Error` for diagnostics or the MCP reply mechanism.

## Adding or changing MCP tools

1. Add the tool to the appropriate class under `Solidworks-MCP-NET/Tools/`.
2. Apply `[McpServerTool(Name = "...", ...)]` and `[Description(...)]` attributes.
3. Wrap SolidWorks operations in `Reply.Do(...)` or return a structured `CallToolResult` for file/image tools.
4. Use `SolidWorksSession.Run(...)` so COM access remains serialised.
5. Use `Units.Meters(...)` for every user-facing length before passing it to SolidWorks.
6. Update `extension/manifest.json` so the tool is listed in the public MCP bundle manifest.
7. Update `README.md` and the test checklist for user-visible behavior.

## COM guidance

- Prefer `ComDispatch` over the built-in C# `dynamic` COM binder for SolidWorks calls.
- Do not assume an API signature is stable across SolidWorks releases. Document argument counts and known fallbacks.
- Keep COM calls on the session lock. Do not introduce parallel COM access.
- Use absolute, validated file paths for file operations.

## Validation

Changes that affect modeling should be tested against a real SolidWorks installation when available. At minimum:

- Run the Debug build and Release build.
- Run `dotnet test tests/Solidworks-MCP-NET.Tests/Solidworks-MCP-NET.Tests.csproj` (no SolidWorks needed; CI runs it too).
- With SolidWorks running and no documents open, run `dotnet test tests/Solidworks-MCP-NET.LiveTests/Solidworks-MCP-NET.LiveTests.csproj`.
- Start the server and verify MCP tool discovery.
- Exercise the smallest relevant workflow from the README test checklist.
- Verify the generated packages with `dotnet publish ... -c Release` without setting `SkipPackageBundles=true`.

Do not submit machine-specific paths, generated CAD files, credentials, license data, or personal information.
