# Privacy

This page describes the data handling of the Solidworks-MCP-NET server. It does not cover the separate MCP client, AI provider, SolidWorks, Windows, or other software used with it. Review their privacy terms and settings before using confidential or regulated data.

## Where processing happens

The server runs on the Windows machine where it is launched. It communicates with its MCP client over standard input and output and controls SolidWorks through local COM calls. Its PDF and DXF processing also runs on that machine; files must be accessible to the server's Windows account, including files on any accessible network or synchronized drives.

The project source does not include a dedicated telemetry feature or application-level network upload of CAD data. This is not a guarantee about the behavior of dependencies, SolidWorks, the operating system, the MCP client, or an AI provider.

## Information sent to the MCP client

The server returns tool results to the connected client. Depending on the tools used, these may include:

- Document names and paths, feature names, material names, geometry, coordinates, dimensions, and other model properties.
- Text and rendered images extracted from PDF drawings.
- DXF entities, layers, units, and contours.
- Images of the active SolidWorks model, as well as error messages that may contain paths or other details.

A client can display, store, or forward prompts, tool arguments, and tool results to an AI service or other connected systems. Whether that information leaves the machine, how long it is retained, and whether it is used for model training depend on the client and provider configuration and policies. The server cannot control those practices. Local processing does **not** mean that CAD information stays on the machine.

## Local files and logs

- Document and export tools can open, create, modify, save, or export files at paths accessible to the server account. Saved models and exports remain at their chosen destinations until managed or removed by the user.
- `get_view` writes a temporary BMP of the model to the system temporary directory, converts it to a PNG response, and attempts to delete the BMP. It may remain if deletion fails or the process is interrupted.
- The published single-file executable extracts bundled native libraries for use at runtime. SolidWorks, Windows, the MCP client, or an AI provider may also create their own caches, temporary files, backups, or logs.
- The server writes diagnostic logs to standard error. PDF processing failures can include exception details, potentially including file paths. The MCP client or its host may capture and retain these logs and tool results.

## Reducing exposure

- Use only trusted MCP clients and review the AI provider's data handling, retention, and training settings. Do not assume a cloud-connected assistant is private or offline.
- Share only the drawings and models necessary for the task; inspect tool approvals, output paths, and responses before proceeding. Use copies for sensitive or important files.
- Limit the server's Windows account permissions and access to folders, network shares, and synchronized drives as appropriate. Review and manage local exports, logs, temporary files, and backups according to your organization's policies.
- For sensitive work, confirm that your chosen client, model, infrastructure, and configuration meet your confidentiality and compliance requirements before using them.

For the server's security boundaries and vulnerability reporting instructions, see [SECURITY.md](SECURITY.md).
