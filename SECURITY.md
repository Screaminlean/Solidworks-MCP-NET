# Security Policy

## Supported versions

Security fixes are applied to the latest project version. Older published packages may not receive fixes.

## Reporting a vulnerability

Do not publish a suspected vulnerability in a public issue. Open a private security advisory in the repository's GitHub Security tab and include:

- The affected version or commit.
- A concise description and impact.
- Reproduction steps or a minimal example.
- Relevant logs, with credentials and machine-specific paths removed.

Please allow reasonable time for a fix and coordinated disclosure before public discussion.

## Security boundaries

The MCP server is a local desktop integration, not an authenticated network service. An MCP client with access to this server can ask it to:

- Launch or control the locally installed SolidWorks process.
- Create, modify, save, open, and export local CAD documents.
- Read absolute PDF and DXF paths available to the Windows account running the server.

Only expose this server to MCP clients you trust. Review model changes in SolidWorks before saving or releasing them, especially for automated/agent-driven workflows.

For details on data sent to MCP clients, possible AI-provider access, and local files and logs, see [PRIVACY.md](PRIVACY.md).
