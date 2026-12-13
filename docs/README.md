# <img src="icon.png" alt="SolidWorks MCP icon" width="48" align="absmiddle"> SolidWorks MCP server - add to Claude Desktop

Version __VERSION__. Lets Claude create and edit parts in a running SolidWorks (2021 SP4 or newer) on this PC.

## What is in this folder

- `__NAME__-x.x.x.mcpb` - the Claude Desktop extension (recommended)
- `__NAME__-plugin-x.x.x.zip` - the Claude skill (recommended, see step 2)
- `__NAME__-x.x.x.exe` - the same server on its own, only needed for the manual install (see the end)
- `icon.png` - the picture shown at the top of this file

## 1. Install the extension

1. In Claude Desktop, click the burger menu at the top left → **File** → **Settings** → **Desktop app**.
2. Scroll down to **Extensions** and select it.
3. Drag and drop `__NAME__-__VERSION__.mcpb` into that window and follow the prompts to install it.

If you set the server up earlier through `claude_desktop_config.json`, remove that `solidworks` entry first, otherwise Claude will see two servers.

## 2. Install the skill (recommended)

The skill helps Claude pick the right tools and avoid guessing coordinates. In Claude Desktop:

1. Click the burger menu at the top left → **File** → **Settings**.
2. Click **Plugins** on the left.
3. At the top right, click the **Add** drop-down and select **Upload plugin**.
4. Drag and drop `__NAME__-plugin-__VERSION__.zip`, or browse to it.

The plugin appears as "__NAME__" with a generic icon.

## 3. Restart and try it

Fully quit Claude Desktop (system tray → Quit) and start it again, then start a new chat. Try:

> Create a new part with a 100 x 50 mm rectangle extruded 20 mm, then fillet the top edges by 2 mm.

SolidWorks starts automatically if it is not already running.

To rebuild a part from a drawing, give Claude the full path to the PDF (for example `C:\Drawings\bracket.pdf`) and ask it to model the part. Claude reads the file from this PC and can zoom in on parts of a large sheet to read the dimensions. A PDF attached to the chat is not enough on its own: Claude needs the file path.

## Troubleshooting

- **First start is slow** (a few seconds): the server is a large single file that Windows checks the first time; later starts are quick.
- **Server missing or showing an error:** open the extension in Settings and check it is enabled; the MCP log is in `%APPDATA%\Claude\logs`.
- **"SolidWorks is not installed" or it cannot connect:** SolidWorks 2021 SP4 or newer must be installed and licensed on this PC. Start SolidWorks yourself and try again.
- **A step fails on an edge or face:** ask Claude to read the model geometry first, so it uses points that really lie on the part.
- **Updating:** install the new `.mcpb` over the old one and upload the new plugin zip.

## Manual install (without the extension)

Use this only if the extension cannot be installed.

1. Copy `__NAME__-__VERSION__.exe` somewhere permanent, e.g. `C:\Tools\SolidWorks-MCP\`.
2. In Claude Desktop, click the burger menu at the top left → **File** → **Settings** → **Desktop app**.
3. Scroll down to **Extensions** and click **Manage**, then click **Edit Config**. This opens the folder in Explorer.
4. Right-click `claude_desktop_config.json` → **Edit in Notepad**.
5. Add the entry below (double backslashes in the path), save and restart Claude Desktop. If the file already has an `mcpServers` section, add only the `"solidworks": { ... }` entry to it.

```json
{
  "mcpServers": {
    "solidworks": {
      "command": "C:\\Tools\\SolidWorks-MCP\\__NAME__-__VERSION__.exe",
      "args": []
    }
  }
}
```
