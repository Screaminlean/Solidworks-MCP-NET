# Solidworks-MCP-NET

[![Build](https://github.com/Screaminlean/Solidworks-MCP-NET/actions/workflows/build.yml/badge.svg)](https://github.com/Screaminlean/Solidworks-MCP-NET/actions/workflows/build.yml)
[![Release](https://github.com/Screaminlean/Solidworks-MCP-NET/actions/workflows/release.yml/badge.svg)](https://github.com/Screaminlean/Solidworks-MCP-NET/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/Screaminlean/Solidworks-MCP-NET)](https://github.com/Screaminlean/Solidworks-MCP-NET/releases/latest)
[![License: MIT](https://img.shields.io/github/license/Screaminlean/Solidworks-MCP-NET)](LICENSE)
![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)
![Platform: Windows](https://img.shields.io/badge/platform-Windows-0078D6)
![SolidWorks 2021 SP4+](https://img.shields.io/badge/SolidWorks-2021%20SP4%2B-DA291C)

A C#/.NET MCP server that drives SolidWorks through COM over stdio. Create and inspect parts and assemblies, build sketches and features, and read engineering drawings.

The server uses MCP over standard input/output and is not tied to Claude. Other MCP clients can use it if they support stdio servers on Windows; the `.mcpb` extension and plugin zip are Claude-specific packages.

**Live-verified against SolidWorks 2026 revision 34.0.0.5070.** The server initialized over stdio and discovered all 68 tools; a temporary part was created and closed without saving; a 100 x 50 x 10 mm rectangle extrusion completed, and `get_model_summary` reported one body, the expected dimensions and volume, and no feature errors. This verifies a representative workflow, not every tool or parameter combination. Key SolidWorks integration findings: the built-in `dynamic` COM binder fails with `TYPE_E_ELEMENTNOTFOUND` on every call, so `Services/ComDispatch.cs` uses `InvokeMember`/IDispatch directly; `FeatureFillet3` requires 14 arguments; `SaveAs` `ExportData` is passed as `DispatchWrapper(null)`.

Note: `select_edge` / `create_sketch_on_face` take model-space points and select the edge or face the point lies on (within 0.5 mm), whatever the view. Templates differ in axis orientation (e.g. a Z-up template makes "Front Plane" extrude along X), so check `list_features`/geometry before choosing points.

## A note from the author

**Why releases come in bursts.** I work on this project in batches, when I have a block of time I can give it. During those stretches releases come quickly, sometimes several in a few days. At other times I may have no time for it at all, and nothing will happen for a while. That doesn't mean the project is abandoned. Issues and pull requests are welcome at any time, and I'll get to them when I'm next working on it.

**Why accessibility matters here.** CAD is usually driven by a mouse, a keyboard and a lot of small, precise clicks. For people with limited mobility or dexterity, repetitive strain injuries, low vision, or other disabilities, that can make SolidWorks hard or impossible to use, even when they know exactly what they want to design. Letting an assistant drive SolidWorks through MCP lets you describe a part in plain words, by typing, dictating or with a screen reader, and have it built, checked and changed for you. The replies report sizes, volumes and errors as text, so you can check the result without relying on the picture. If you use this server with assistive technology and something gets in your way, please open an issue: making it work well for you matters to me.

## Requirements

- Windows 10/11, SolidWorks 2021 SP4 or newer, installed and licensed (tested on 2026 SP4.1)
- .NET SDK 11 (`net11.0`)
- NuGet dependencies: `ModelContextProtocol` 2.4.1, `Microsoft.Extensions.Hosting` 11.0.0, `PdfPig` 0.1.16, and `PDFtoImage` 5.4.0
- No SolidWorks interop DLLs: all COM calls are late-bound via `dynamic`

## Build and register

```powershell
dotnet build Solidworks-MCP-NET/Solidworks-MCP-NET.csproj
```

Claude Desktop (`%APPDATA%\Claude\claude_desktop_config.json`):

```json
{
  "mcpServers": {
    "solidworks": {
      "command": "dotnet",
      "args": ["run", "--project", "C:\\path\\to\\Solidworks-MCP-NET\\Solidworks-MCP-NET\\Solidworks-MCP-NET.csproj"]
    }
  }
}
```

Claude Code: `claude mcp add solidworks -- dotnet run --project <path-to-csproj>`

### Example: Visual Studio Code with GitHub Copilot

VS Code's Copilot agent can launch this as a local stdio MCP server. Add this to a workspace-root `.mcp.json` (replace the project path with the absolute path on your machine):

```json
{
  "mcpServers": {
    "solidworks": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["run", "--project", "C:\\path\\to\\Solidworks-MCP-NET\\Solidworks-MCP-NET\\Solidworks-MCP-NET.csproj"],
      "tools": ["*"]
    }
  }
}
```

Open the workspace in VS Code, select the Copilot agent, then use **Chat: Open Customizations** → **MCP Servers** to configure or enable the workspace server. Review and approve the local server trust prompt. The source-run example requires the .NET SDK; alternatively, use the published Windows executable by setting `command` to its full path and `args` to `[]`. See the [VS Code MCP server guide](https://code.visualstudio.com/docs/agent-customization/mcp-servers) for configuration scope and current setup options.

Logs go to stderr (stdout is the MCP channel, so never `Console.WriteLine` in tools).

## Layout

```
Solidworks-MCP-NET/
  Program.cs                 host + stdio MCP transport, WithToolsFromAssembly()
  Services/
    SolidWorksSession.cs     singleton-style COM connection (Activator.CreateInstance on SldWorks.Application), lock-serialised
    Units.cs                 unit -> metres conversion, default unit
    Reply.cs                 "[SUCCESS] ..." / "[ERROR] ..." text output
  Tools/
    DocumentTools.cs         connect, new/open/save/close, info, list, set_units
    SketchTools.cs           sketch creation/closing/status, draw_*
    FeatureTools.cs          extrude, cut, select_edge, fillet, chamfer, list_features
```

`SolidWorksSession` is registered as a singleton in `Program.cs` and injected into each tool class.

## Packaging (.mcpb extension and plugin zip)

```powershell
dotnet publish Solidworks-MCP-NET/Solidworks-MCP-NET.csproj -c Release
```

Publish builds a self-contained win-x64 single-file exe (no .NET install needed on the target machine), then the `PackageBundles` target in the csproj runs `build-packages.ps1`, which writes to `publish/`:

- `solidworks-mcp-net-<version>.mcpb`: Claude Desktop extension (`extension/manifest.json`)
- `solidworks-mcp-net-plugin-<version>.zip`: Claude plugin, **skill only** (`plugin/.claude-plugin/plugin.json`, `plugin/skills/solidworks-modeling/SKILL.md`). It deliberately has no `.mcp.json`/server: the server comes from the extension, and a second copy would register two servers.
- `<name>-<version>.exe` (for example `solidworks-mcp-net-1.0.0.exe`) and `icon.png`: loose copies for the manual install
- `README.md` and `README.pdf`: the end-user install guide, generated from `docs/README.md` (the PDF is rendered with Edge or Chrome headless; a warning is printed if neither is installed)

**CI and releases.** Every branch push runs `.github/workflows/build.yml`: a Debug build and a Release publish (warnings are errors), with the `publish/` folder kept as a workflow artifact for 14 days. Pushing a tag `v<version>` (for example `v1.1.0`) runs `.github/workflows/release.yml`, which checks that the tag matches `Var-Version` in the csproj, publishes, and creates a GitHub release with the `.mcpb`, plugin zip, exe and `README.pdf` attached. To release: bump `Var-Version`, commit and push, then `git tag v<version>` and `git push origin v<version>`.

**Only the csproj needs editing for releases**: `Var-Version`, `Var-Title`, `Description` and `Authors` are stamped into the manifest, `plugin.json` and `docs/README.md` (placeholders `__VERSION__`, `__NAME__`, `__TITLE__`, `__DESCRIPTION__`, `__AUTHOR__`; do not hard-code them). The exe, icon and `server/` folder are added at pack time. Edit the end-user text in `docs/README.md`, never in `publish/` (git-ignored, overwritten on every publish). Skip packing with `-p:SkipPackageBundles=true`. When adding or renaming a tool, update the `tools` list in `extension/manifest.json`.

## Implemented features

The checklist below reflects the current implementation. Future work can be added here as unchecked items.

### SolidWorks and documents

- [x] Connect to or launch SolidWorks and report installation information (`connect_solidworks`, `get_solidworks_info`).
- [x] Create part and assembly documents; open, save, and close documents; inspect active-document details and list open documents (`create_new_part`, `create_new_assembly`, `open_document`, `save_document`, `close_document`, `get_document_info`, `list_open_documents`).
- [x] Set default length units (`set_units`).

### Sketches and constraints

- [x] Create sketches on standard planes or model faces, close sketches, and inspect sketch status and orientation (`create_sketch`, `create_sketch_on_face`, `close_sketch`, `get_sketch_status`, `get_sketch_orientation`).
- [x] Draw lines, centerlines, circles, rectangles, arcs, polygons, slots, rounded rectangles, or batches of shapes (`draw_line`, `draw_circle`, `draw_rectangle`, `draw_arc`, `draw_polygon`, `draw_slot`, `draw_rounded_rectangle`, `draw_shapes`).
- [x] Add driving dimensions and relations, fully define a sketch, and check definition status (`fully_define_sketch`, `check_sketches`).

### Features and model inspection

- [x] Extrude sketches, create blind or through-all cuts in one or both directions, and revolve sketches as bosses or cuts (`extrude_sketch`, `cut_extrude`, `revolve_sketch`).
- [x] Sweep a profile, or a round profile of a given diameter, along an open or closed path, with a twist or guide curves, and loft between two or more profiles on their own planes, as bosses or cuts (`sweep`, `loft`).
- [x] Copy features in linear (row or grid) and circular patterns, and mirror features across a plane or a face, with the change in volume reported (`linear_pattern`, `circular_pattern`, `mirror_features`).
- [x] Add standard holes with the Hole Wizard: drilled, screw clearance, counterbored, countersunk and tapped, in ISO, ANSI Metric or ANSI Inch sizes, at exact positions on a planar face with a fully defined placement sketch (`hole_wizard`).
- [x] Select edges by model-space point and apply fillets or chamfers (`select_edge`, `fillet_edges`, `chamfer_edges`).
- [x] List model features and retrieve body geometry, model summary, and a standard-view image (`list_features`, `get_geometry`, `get_model_summary`, `get_view`).
- [x] List SolidWorks materials and assign a material to a part (`list_materials`, `set_material`).
- [x] Modify existing parts: list and change driving dimensions with a rebuild check that reverts a change that breaks a feature, suppress or unsuppress features, and reopen an existing sketch for editing (`list_dimensions`, `set_dimensions`, `suppress_features`, `edit_sketch`).
- [x] Edit feature settings other than dimensions: the end conditions, depth, direction and second direction of extrudes and cuts, and the edges of fillets and chamfers, with a rebuild check that undoes a change that breaks a feature (`get_feature_parameters`, `edit_extrude`, `edit_fillet_edges`).
- [x] Checkpoint a part and roll back failed multi-step work: features added since are deleted, and dimension values, suppression and material are put back, with the result verified against the part (`create_checkpoint`, `list_checkpoints`, `rollback_to_checkpoint`, `delete_checkpoint`). A failed `draw_*` or `draw_shapes` call removes the sketch entities it had added.

- [x] Sheet metal: start a part from a sketch as a flat plate or a bent flange with thickness, bend radius and K-factor, add edge flanges on straight edges, flatten and fold it, and export the flat pattern to DXF/DWG with bend lines (`sheet_metal_base_flange`, `sheet_metal_edge_flange`, `sheet_metal_flat_pattern`, `export_flat_pattern`).
- [x] Reference planes for sketches off the standard planes and faces: offset, at an angle about an edge, midway between two planes or faces, through three corners, normal to an edge at a corner, or parallel to a plane through a corner, and sketches on them by name (`create_plane`, `create_sketch`).

### Drawing import and export

- [x] Parse ASCII DXF files and report entities, layers, units, bounds, and contours (`read_dxf`).
- [x] Convert DXF geometry to a sketch, recognizing common profile shapes (`dxf_to_sketch`).
- [x] Export a selected part outline or drawing to DXF/DWG (`export_dxf`).
- [x] Export a part or assembly to STEP (AP214, AP203) or STL (binary or ASCII; fine, coarse or custom mesh; any unit), with the written file checked against the model (`export_model`).
- [x] Read PDF drawings as extracted text and rendered page images, including zoomed regions (`read_pdf`).

### MCP guidance and packaging

- [x] Provide the `modeling_strategy` prompt and server instructions from the shared modeling guide.
- [x] Package a self-contained Windows executable as a Claude Desktop extension and a skill plugin.

### Planned features

- [ ] More sheet metal: convert a solid body to sheet metal, and miter flanges. Both were probed on SolidWorks 2026 without a working call yet (see Sheet metal under Tools).
- [ ] 3D sketches and splines: lines, arcs, splines and helices in space, and splines in 2D sketches, so `sweep` can follow springs, coils, wiring, bent tube and freeform paths (it already accepts a 3D sketch as its path).
- [ ] Create SolidWorks drawings from a model: drawing views, dimensions and title blocks, and other documentation elements; investigate automated layouts and drawing verification.
- [ ] Assemblies: insert and place components, add mates, and check the assembly (interference, mate errors). Today `create_new_assembly` only makes an empty assembly.
- [ ] Other areas of SolidWorks: surfaces, weldments, mold tools, configurations and design tables.

## Tools (68)

- **Failures are MCP errors.** Tool failures throw `McpException` (via `Reply.Do`), so the reply has `isError: true`. Plain "[ERROR] ..." text would look like a success to the client.
- **Shape tools.** `draw_slot` (centre, `pitch` = distance between end-arc centres, `radius`, `orientation`), `draw_rounded_rectangle` (`radius`, or `radius_bl/_br/_tr/_tl`) and `draw_shapes` (a list of `{type, ...}` shapes in ONE call, up to 200). The rebuilt Tote Crane plate is one `draw_shapes` call. Shapes are plain lines and arcs drawn with inference off (`AddToDB`).
- **Dimensions and constraints.** The shape tools (circle, rectangle, slot, rounded rectangle, and `draw_shapes`) add relations (horizontal, vertical, tangent, equal radii, coincident with the origin) and driving dimensions (size, and position from the sketch origin) by default (`constrain=false` turns it off), so sketches come out fully defined (`Tools/SketchConstraints.cs`, recipes in `Tools/SketchShapes.cs`). Lines, arcs and polygons are settled by `fully_define_sketch` (SolidWorks' `FullyDefineSketch`; `draw_shapes` calls it when needed). Draw, extrude and cut replies report `sketch_definition`; `check_sketches` and `get_model_summary` (`sketches_not_fully_defined`) report it for the whole part. Findings from testing on 2026: `FullyDefineSketch` alone does not dimension from the origin and will not tie a corner at 0,0 to it, the "equal" relation is `sgSAMELENGTH` (not `sgEQUAL`), the sketch status is only reliable on a later call (not straight after drawing in the same call), and `EditRebuild3` exits the sketch.
- **Checkpoints and rollback.** SolidWorks' `EditUndo2` is deliberately not exposed: its depth is a user setting, API calls do not map one-to-one onto undo steps, and the stack cannot be inspected, so what an undo reverted cannot be checked. `create_checkpoint` records feature IDs (`IFeature.GetID`) and the material instead; `rollback_to_checkpoint` deletes newer features newest first and re-reads the tree (`matches_checkpoint`). Dimension values and suppression are restored too (see Modifying existing parts). Limits: geometry added to or removed from an existing sketch, and other settings of existing features, are not restored (the reply names an edited sketch, and a feature whose end conditions, direction or edges were changed with `edit_extrude` or `edit_fillet_edges`); checkpoints are in memory only and are keyed by the document path (or title while unsaved), so saving an unsaved part under a new name loses them; parts only; refused while a sketch is open. A failed `draw_*`/`draw_shapes` call deletes the segments and points it added (`keep_partial=true` on `draw_shapes` keeps them). Findings from testing on 2026: deleting features through `DeleteSelection2` shows no dialog; `swDelete_Absorbed` did not take a cut's sketch with it (rollback deletes it on a later pass); `SetMaterialPropertyName2` with an empty name clears the material; sketch segment IDs are unique only per segment type (a circle and a line both had ID `0,1`), so segments are keyed by type and ID.
- **Modifying existing parts.** `list_dimensions` reads every feature's display dimensions (`GetFirstDisplayDimension`) once each: a feature also lists the dimensions of the sketch it absorbed (Boss-Extrude1 shows `D1@Sketch1`), so a dimension belongs to the feature named in its full name. `set_dimensions` checks every change before touching the model, sets the values with `SetSystemValue3` in the active configuration, rebuilds once and compares the features in error (`GetErrorCode`) with those before the call; on a new error it sets every value back, rebuilds and checks again that the values and the error list are as they were. Checkpoints record dimension values by owning feature ID and dimension name (`D1`), so a rename does not break them, plus suppression and each sketch's segment count, so `rollback_to_checkpoint` restores dimensions and suppression and names a sketch whose geometry was edited (which it cannot undo). Findings from testing on 2026: a value of 0 is refused by SolidWorks (`swSetValue_InvalidValue`); a negative value is accepted and mirrors the sketch to the other side of its reference, and setting the positive value back does **not** mirror it back (the dimension is a distance and the sketch keeps the mirrored solution), so the hole sketched on the block ended up off the part. Hence a sign change is refused. A failed rebuild returns `EditRebuild3 = false` and the broken feature reports `swFeatureError_e` (71: cut does not intersect the model); a 50 mm fillet on a 40 mm block was not an error (the fillet absorbed a face). `SetSuppression2` with `swUnSuppressDependent` also unsuppresses dependents that were suppressed on their own.
- **Revolve, patterns and mirror.** Each tool resolves its references before selecting anything, then selects with the marks the command reads: pattern seeds 4, direction 1 or axis 1, direction 2 2; mirror seeds 1, plane 2; revolve axis 16. A reference is a standard plane (for a linear pattern, its normal is the direction), a reference plane or axis, or `edge:x,y,z` / `face:x,y,z`. Points are resolved to the nearest edge or face of the bodies, not with `SelectByID2`, which picks along the view direction and returned a planar face in front of a bore. For `circular_pattern`, a standard plane name means the axis through the origin normal to it, made with `InsertAxis2` from the other two planes. A feature that comes out in error is deleted (`DeleteSelection2(0)`) together with any axis the call created. Findings from testing on 2026: `FeatureLinearPattern5` takes 22 arguments and `FeatureCircularPattern5` 14; with equal spacing the circular spacing is the total angle; `FeatureRevolve2` (20 arguments) uses a sketch's only centerline by itself, and an explicit axis needs mark 16; a profile crossing the axis returns null. A pattern whose copies change nothing (landing on existing copies, or moved along a through hole's own axis) is created with error code 1. Copies that land partly or wholly off the part are dropped without an error, so the reply gives `volume_change`. Mirroring a boss across its end face doubled the volume as one body. `cut_extrude` used 2 for "through all, both directions", which is `swEndCondThroughNext`, so that option always failed. `swEndCondThroughAllBoth` (9) is refused as a single-direction end condition; the cut is now two directions, each through all. Through all both ways from a sketch plane that lies on a face of the part gave a body 0.015 mm³ off whose patterns had zero volume. Sketch on the face and cut one way instead; a sketch plane inside the part is fine.
- **Sweeps and lofts (`sweep`, `loft`).** Every input is a sketch named in the call, checked before anything is selected: it exists, is a sketch (a 3D sketch is allowed for a path or a guide curve), is named once and is not used by a feature yet. Marks: profile 1, guide curves 2, sweep path 4; loft profiles 1 in order, guide curves 2. A sweep is `InsertProtrusionSwept4` (20 arguments) or `InsertCutSwept5` (22), with the profile following the path (`swTwistControlFollowPath`) or turned by a constant twist (`swTwistControlConstantTwistAlongPath`, 8); a round profile is the `CircularProfile` option with its diameter and needs only the path selected; `both_directions` is `swSweepBidirectional`. A loft is `InsertProtrusionBlend2` (18) or `InsertCutBlend` (12). The result goes through the same check as the patterns: a feature in error is deleted and the reply gives `volume_change`. Findings from testing on 2026: a circle of radius 5 swept 50 along a line gives pi*25*50 exactly; a 6 mm round profile along a line, a quarter arc of radius 10 and a line gives pi*9*(80 + 5*pi) to 0.05 mm^3; a 10 mm square twisted 90 degrees along 40 gives 3999.895 rather than 4000, because the twisted sides are spline surfaces; a loft between parallel squares (and a loft cut) gives the frustum volume. Guide curves: SolidWorks can build a sweep or loft that leaves a guide out, so the feature's `GetGuideCurvesCount` is checked and one that is short is deleted. A guide only resizes a sweep's profile when the profile's size is free: a circle with its diameter dimension swept with a guide that widens from radius 5 to 10 gave the plain cylinder, with no error, and the same circle drawn without dimensions gave the cone, pi*40/3*(25 + 100 + 50) exactly. No pierce relation is needed for that, so a guided sweep with a fully defined profile is refused. A loft guide through the corners of two diamond profiles bowed the side out (the body's width went from 20 to 26.7, as the surface overshoots the arc a little) while the volume hardly changed (6000.06 for a 6000 prism). `both_directions` with the profile halfway along a 50 mm path sweeps the whole path.
- **Hole Wizard (`hole_wizard`).** The face is the nearest face of the bodies to the first position, selected with `Select4`; every position must lie on it within 0.01 mm. `HoleWizard5` (27 arguments) makes one hole at the face centre. Its placement sketch (the sub-sketch that holds only points; the other is the hole profile) is then opened with `EditSketch`, the point moved with `SetCoords`, a point added for each further position (model to sketch through `ModelToSketchTransform`) and the sketch fully defined from the origin. A hole that is refused, comes out in error or ends up with the wrong number of positions is deleted, which removes its two sketches too. Standards and fastener types (`swWzdHoleStandards_e`, `swWzdHoleStandardFastenerTypes_e`): ISO 8, ANSI Metric 1, ANSI Inch 0; drill sizes 143/39/19 (inch: fractional), screw clearances 144/40/22, socket head cap counterbores 139/33/9, countersunk 140/35/13, tapped 147/43/27. Findings from testing on 2026: what Value1 to Value12 mean depends on the hole type (hole and clearance: V1 fit, V2 drill-point angle; counterbore: V1 diameter, V2 depth, V3 head clearance, V4 fit; countersink: V1 diameter, V2 angle, V3 head clearance, V4 fit; tapped: V1 thread depth). -1 takes the standard's value, but a simple or clearance hole through all with -1 in every value returns null, so those get zeros; a drill-point angle of 0 cuts an endless cone, and a tapped hole with zeros instead of -1 removed most of the block. The default thread depth (twice the diameter) can be deeper than a blind tap drill, which cut the thread diameter right through the part, and a thread exactly as deep as the drill puts the hole in error (code 1) and cut most of the block, so the thread must be shallower than the drill: a default that is not is cut to 80% of the depth, and a `thread_depth` that is not is refused. A blind tapped hole removes the thread diameter over the thread depth, not only the tap drill. Size names are the `SIZE` column of the `<standard>_DATA_HW_*` tables in `swbrowser.sldedb`: ISO and ANSI Metric drill sizes are `Ø6.0` (a bare number is turned into that), and ANSI Metric tapped sizes include the pitch (`M6x1.0`). With `SelectByID2` the Hole Wizard put the hole about 0.05 mm away from the pick point, another reason the positions are set afterwards.
- **Feature settings (`get_feature_parameters`, `edit_extrude`, `edit_fillet_edges`).** A change goes through the feature's definition: `GetDefinition`, `AccessSelections` (which rolls the model back to just before the feature, so faces and edges are found as they were then), the change, then `ModifyDefinition`, which rebuilds. Extrudes use `ExtrudeFeatureData2` (`SetEndCondition`, `SetDepth`, `SetFace`, `ReverseDirection`, `BothDirections`; end conditions blind 0, through all 1, up to next 2, up to surface 4, mid plane 6, whose depth is the total); fillets `SimpleFilletFeatureData2` and chamfers `ChamferFeatureData2`, both through `Edges`. Edges are named by a point on them: the middle of the edge (`GetCurveParams3`, `Evaluate2`) as it is before the feature. Findings from testing on 2026: every `AccessSelections` must end in `ModifyDefinition` or `ReleaseSelectionAccess`, or the model stays rolled back and reads as it was before the feature with no error anywhere; `Edges` must be set as an array of `DispatchWrapper`, as a plain object array crashes the SolidWorks COM server (`RPC_E_SERVERFAULT`) and leaves the fillet with no edges and radius 0; when `ModifyDefinition` returns false (a cut reversed into empty space, up to next with nothing beyond, up to surface on the sketch face) the feature keeps its old definition, and an undo would then undo the step before; when it returns true but a feature goes into error, `EditUndo2(1)` puts the previous definition back. Both outcomes are checked by reading the settings again. Persistent references (`GetPersistReference3`) cannot find an edge again once a fillet has rounded it, so they are not used. Checkpoints record these settings per feature, and rollback names a feature whose settings changed.
- **Sheet metal (`sheet_metal_base_flange`, `sheet_metal_edge_flange`, `sheet_metal_flat_pattern`, `export_flat_pattern`).** A base flange is `InsertSheetMetalBaseFlange2` (19 arguments) on the most recent sketch: a closed profile makes a flat plate, an open one a bent flange extruded by the depth; it adds the Sheet-Metal, Base-Flange and (suppressed) Flat-Pattern features. An edge flange is `InsertSketchForEdgeFlange` per edge (an empty profile sketch on the flange plane), then `InsertSheetMetalEdgeFlange2` with the edge and its sketch (one Edge-Flange feature per edge), then the length, angle, position and radius set through `EdgeFlangeFeatureData` and `ModifyDefinition`. Flattening unsuppresses the Flat-Pattern feature; the flat size is the two largest sides of the flattened body's box. The export is `ExportToDWG2` with action 1 (sheet metal), option 1 (geometry) plus 4 (bend lines). Findings from testing on 2026: `Merge` must be false for the first flange, or the call returns null; the bend allowance must be a `CustomBendAllowance` of type 2 (K-factor), as one made by `CreateCustomBendAllowance` starts as type 3 (a direct allowance of 0), and the part then builds but its flat pattern fails with error 1; edges and profile sketches for an edge flange must both be `DispatchWrapper[]`, anything else reads as "edge not specified" (`swEdgeFlangeError_e` 1) or "sketch not specified" (2); with two or more edges in one feature the call returns null whatever sketches go with them (one each, one shared, the same twice), so each edge gets its own feature and all are removed if one fails; a rectangle drawn into the profile sketch made the call fail, the empty one SolidWorks makes works; the length passed at creation is ignored (the flange comes out R + T long), hence the definition change; `SetBendState` returns 0 but neither flattens nor folds; the export writes the flat pattern while the part is folded. K-factors matter: in the test L bracket (legs 40 and 30, thickness 2, radius 1) the flat length is 39 + 29 + pi/2 * (1 + 2K), 71.14 at K 0.5 and 70.61 at K 0.33, so a tool that is not given a K-factor uses 0.5 and says it was assumed.
- **More sheet metal (`sheet_metal_settings`, `sheet_metal_hem`, `sheet_metal_tab`, `sheet_metal_sketched_bend`).** Each feature tool checks that the part is sheet metal, folded and has no open sketch, builds the feature, deletes it again if it is null or puts a feature into error, and reports the volume change and the new flat size. A hem is `InsertSheetMetalHem2` (16 arguments) on the selected edges (`swHemTypes_e`: open 0, closed 1, teardrop 2, rolled 3; inside 0, outside 1). A tab is `InsertSheetMetalBaseFlange2` with `Merge` true on a closed sketch, at the part's thickness. Findings from testing on 2026: `ModifyDefinition` on the Sheet-Metal feature returns true and changes nothing, neither thickness nor K-factor, unless its bend allowance is overridden first with `SetOverrideDefaultParameter2(swSheetMetalOverrideDefaultParameters_BendAllowance, true)`; thickness and bend radius change only through the Base-Flange feature's definition, which the Sheet-Metal feature then follows. Flanges and hems made with the part's bend allowance passed in keep their own copy of it, so a new part K-factor left the tray's flat size unchanged; `sheet_metal_settings` moves every feature and bend whose own K-factor equals the old one (`UseDefaultBendAllowance` false), and leaves one with a different K-factor alone. `InsertSheetMetal3dBend` returned null with every selection tried; a sketched bend is made with `CreateDefinition(swFmSketchBend)` and `CreateFeature`, with the sketch and a face of the sheet both selected at `CreateFeature` (with only the sketch it returns null). SolidWorks picks the fixed side itself and ignores a fixed face set before `CreateFeature`; `SetFixedFace(x, y, z, face)` (a point and the face, not the face alone, which is a type mismatch) after `AccessSelections` and `ModifyDefinition` moves the bend, and the tool then checks that the fixed point is still on the part. Converting a solid: `InsertConvertToSheetMetal2` returned false on a 60 x 40 x 30 block for every combination of selection marks 0, 1, 2 and 4 on the fixed face and 0 to 16 on the bend edges, and a `ConvertSolidFeatureData` from `CreateDefinition(swFmSolidToSheetMetal)` kept no bend edges or fixed face (its `AccessSelections` faulted the SolidWorks COM server), so it is not exposed yet; nor are miter flanges.
- **Reference planes (`create_plane`).** `InsertRefPlane` takes up to three references, read by selection mark (0, 1, 2), each with a constraint from `swRefPlaneReferenceConstraints_e`: an offset is Distance (8) on a plane or flat face, plus OptionFlip (256) for the other side; an angle is Angle (16) on the plane plus Coincident (4) on the straight edge it turns about; a mid plane is MidPlane (128) on both references; three points are Coincident on three vertices; normal to an edge is Perpendicular (2) on the edge plus Coincident on its end vertex; parallel through a point is Parallel (1) plus Coincident. Found by testing on 2026: the first reference must carry mark 0, or the call returns null. The reply reads the plane's normal and a point on it from `RefPlane.Transform` (third row and translation). `create_sketch` selects any plane by its feature name.
- **3D export (`export_model`).** STEP and STL go through `Extension.SaveAs` with `Silent | Copy`, so the document keeps its own path. The translator options are user preferences: they are set for the export and restored afterwards, including mesh quality, deviation and angle, which SolidWorks rewrites as a side effect of each other (so the quality is restored both first and last). The file is read back; a wrong schema, a STEP without a solid or an STL whose bounding box does not match the model deletes the file and returns an error. Findings from testing on 2026: `swStepAP` takes the plain number (203, 214); 242 is accepted as a setting but an AP203 file is written, so AP242 is rejected by the check; with anything selected (even the feature just created) SaveAs exports only the selection, hence `ClearSelection2`; `swSTLShowInfoOnSave` was on, which would open a dialog; `swSTLDontTranslateToPositive` was off, which would move the mesh away from the model coordinates; STEP has more faces than the model because periodic faces (a hole cylinder) are split in two; SolidWorks writes the STL extension in upper case.
- **Cheap verification.** `get_model_summary` (per-body size, volume, area, mass, centre of mass, face/edge counts, features in error) and `get_view` (PNG of a standard view, `SaveBMP` converted with SkiaSharp).
- **`modeling_strategy` MCP prompt and server instructions.** The text is `plugin/skills/solidworks-modeling/SKILL.md`, embedded in the exe, so the plugin skill and the prompt are one file. Edit only that file.

`read_pdf` (`path, pages="1", dpi=150, region?, include_images=true, include_text=true`) returns page text (PdfPig) and rendered PNG pages (PDFium via PDFtoImage) so Claude can read an engineering drawing and rebuild it. Absolute `.pdf` path on this machine, max 5 pages and 100 MB per call, images capped at 2000 px; `region="x,y,w,h"` (fractions of the page from top-left) zooms in so dimensions on large sheets stay legible. Native libraries are embedded in the published exe (`IncludeNativeLibrariesForSelfExtract`), so first start extracts them once.

`get_geometry` (`include_edges=true, include_faces=true, unit`) returns body bounding box, faces and edges with a `point` on each (for an edge, halfway along it from `Edge.Evaluate2` at the middle of its parameter range, so a shared corner never names the wrong edge, and a full circle, which has no vertices, still gets one); edges are `line`, `arc`, `circle` (a full rim) or `curve`, and arcs and circles also give `center`, `axis` and `radius` from `CircleParams`; use it before `create_sketch_on_face` / `select_edge`.

All lengths are converted to metres before COM calls. `unit` is optional everywhere (default `mm`, change with `set_units`).

| Tool | Parameters (defaults) | SolidWorks API |
|---|---|---|
| `connect_solidworks` | - | `CreateInstance(SldWorks.Application)`, `Visible=true` |
| `get_solidworks_info` | - | registry lookup of COM server path |
| `create_new_part` / `create_new_assembly` | - | `NewDocument(template,0,0,0)`, `ShowNamedView2("*Isometric",7)`, `ViewZoomtofit2` |
| `open_document` | `filepath` | `OpenDoc6` (type from extension) |
| `save_document` | `filepath?` | `Extension.SaveAs` or `Save3` |
| `close_document` | `save=false` | `Save3`, `CloseDoc(title)` |
| `get_document_info` | - | `GetTitle`, `GetPathName`, `GetType` |
| `list_open_documents` | - | `GetFirstDocument` / `GetNext` |
| `set_units` | `unit` (mm, cm, m, inch, ft) | in-memory only |
| `create_sketch` | `plane=Front` (Front/Top/Right, or a plane's name) | `SelectByID2(.. "PLANE")` or the plane feature's `Select2`, `SketchManager.InsertSketch(true)` |
| `create_plane` | `method` (offset, angle, mid, three_points, normal_to_edge, parallel_through_point), `reference?, distance?, angle?, edge?, points?, second?, flip=false, name?, unit` | references selected with marks 0-2, `FeatureManager.InsertRefPlane` with `swRefPlaneReferenceConstraints_e`; normal and a point from `RefPlane.Transform` |
| `create_sketch_on_face` | `x=0,y=0,z=0,unit` | nearest face (`GetClosestPointOn`, `Select4`), else `SelectByID2("", "FACE", x,y,z)`; `InsertSketch` |
| `close_sketch` | - | `InsertSketch(true)` if `ActiveSketch != null`; reports features in error (`GetErrorCode`) |
| `get_sketch_status` | - | walks feature tree for `ProfileFeature` / `Extrusion`; active sketch `GetConstrainedStatus` and dimension count |
| `get_sketch_orientation` | `unit` | `ISketch.ModelToSketchTransform` (columns of the rotation = sketch axes in model space) |
| `get_geometry` | `include_edges=true, include_faces=true, unit` | `GetBodies2`, faces with `GetBox` and a point on each, edges with `Evaluate2` at mid-parameter and `CircleParams` (see above) |
| `get_model_summary` | `unit` | per body `GetBodyBox`, `GetMassProperties`, `GetFaceCount`; material, features in error, sketches not fully defined |
| `get_view` | `view_name=Isometric, width=900, height=650` | `ShowNamedView2`, `ViewZoomtofit2`, `SaveBMP` converted to PNG with SkiaSharp |
| `list_materials` | `filter?, limit=50, database?` | reads the `.sldmat` XML files under `lang\english\sldmaterials` next to the install |
| `set_material` | `material, database?` | `IPartDoc.SetMaterialPropertyName2(config, database, name)` then `ForceRebuild3`; `get_model_summary` reads it back with `GetMaterialPropertyName2` |
| `read_dxf` | `path, unit, max_entities=300` | none: ASCII DXF parser (LINE, ARC, CIRCLE, LWPOLYLINE, POLYLINE with bulges); reports units from `$INSUNITS`, layers, bbox, closed contours (end-point chaining) |
| `read_pdf` | `path, pages="1", dpi=150, region?, include_images=true, include_text=true` | none: PdfPig text and PDFium page images (see above) |
| `dxf_to_sketch` | `path, origin=corner, constrain=true` | `read_dxf` parser, contours recognised as rectangle / rounded rectangle (quarter arcs at the bbox corners) / slot (2 parallel lines + 2 semicircles) / circle and drawn with the `SketchShapes` recipes; the rest as lines and arcs + `FullyDefineSketch` |
| `export_dxf` | `filepath, x?, y?, z?, unit, overwrite=false` | part: select largest planar face (or the one at x,y,z), `IPartDoc.ExportToDWG2(.., swExportToDWG_ExportSelectedFacesOrLoops, ..)`; drawing: `Extension.SaveAs`; reads the DXF back |
| `fully_define_sketch` | `dimensions=true` | `SketchManager.FullyDefineSketch` (origin baseline), `MergePoints`, origin coincident |
| `check_sketches` | - | `ISketch.GetConstrainedStatus` per `ProfileFeature` |
| `draw_line` | `x1=0,y1=0,x2=100,y2=0` | `CreateLine` |
| `draw_circle` | `x=0,y=0,radius=25` | `CreateCircle` |
| `draw_rectangle` | `x1=-50,y1=-25,x2=50,y2=25` | `CreateCornerRectangle` |
| `draw_arc` | `cx=0,cy=0,radius=25,start_angle=0,end_angle=90` (deg, CCW) | `CreateArc` |
| `draw_polygon` | `cx=0,cy=0,radius=25,sides=6` (3-100) | `CreatePolygon` |
| `draw_slot` | `cx, cy, pitch, radius, orientation=horizontal, unit, constrain=true` | two `CreateLine` + two `CreateArc` (`AddToDB`), relations and dimensions from `SketchShapes` |
| `draw_rounded_rectangle` | `x1, y1, x2, y2, radius=0, radius_bl?, radius_br?, radius_tr?, radius_tl?, unit, constrain=true` | lines and quarter arcs (`AddToDB`), relations and dimensions from `SketchShapes` |
| `draw_shapes` | `shapes` (1-200 `{type, ...}`), `unit, constrain=true, keep_partial=false` | the `SketchShapes` recipes in one call, `FullyDefineSketch` when needed; removes what it drew on a failure |
| `extrude_sketch` | `depth=10, both_directions=false` | `FeatureExtrusion2` (23 args) |
| `cut_extrude` | `depth=10, through_all=false, both_directions=false` | `FeatureCut3` (26 args), fallback `FeatureCut4` (27); through all both ways is two directions, each `ThroughAll` |
| `revolve_sketch` | `angle=360, cut=false, reverse=false, both_directions=false, axis?` | the sketch's one centerline (`EXTSKETCHSEGMENT`, mark 16) or a reference axis; `FeatureRevolve2` (20 args), mid-plane = `swEndCondMidPlane` |
| `sweep` | `path, profile?, circle_diameter?, cut=false, twist=0, guide_curves?, both_directions=false, unit` | profile mark 1, path mark 4, guides mark 2 (`SelectByID2(.. "SKETCH"/"3DSKETCH")`); `InsertProtrusionSwept4` (20 args) / `InsertCutSwept5` (22), `CircularProfile` for a round profile; removed again on an error |
| `loft` | `profiles` (2-50, in order), `cut=false, guide_curves?, closed=false` | profiles mark 1, guides mark 2; `InsertProtrusionBlend2` (18 args) / `InsertCutBlend` (12); removed again on an error |
| `linear_pattern` | `features, direction, count, spacing, reverse=false, direction2?, count2=1, spacing2, reverse2=false, unit` | seeds mark 4, directions marks 1 and 2; `FeatureLinearPattern5` (22 args) |
| `circular_pattern` | `features, axis, count, angle=360, reverse=false, unit` | seeds mark 4, axis mark 1 (`InsertAxis2` for a standard plane); `FeatureCircularPattern5` (14 args), equal spacing |
| `mirror_features` | `features, plane, unit` | seeds mark 1, plane mark 2; `InsertMirrorFeature2(false, false, false, false, 0)` |
| `hole_wizard` | `positions, type, size, depth?, through_all=false, standard=ISO, fit?, thread_depth?, counterbore_diameter?, counterbore_depth?, countersink_diameter?, countersink_angle?, unit` | nearest face, `Select4`; `HoleWizard5` (27 args); placement sketch: `EditSketch`, `SetCoords` / `CreatePoint`, `FullyDefineSketch`; deleted on error |
| `sheet_metal_base_flange` | `thickness, bend_radius, depth?, k_factor?, reverse_thickness=false, reverse_direction=false, unit` | `CreateCustomBendAllowance` (type 2, K), `InsertSheetMetalBaseFlange2`; removed again on an error |
| `sheet_metal_edge_flange` | `edges, length, angle=90, position=material_inside, length_measured=outer_virtual_sharp, flip=false, bend_radius?, unit` | `InsertSketchForEdgeFlange`, `InsertSheetMetalEdgeFlange2` (`DispatchWrapper[]`), `EdgeFlangeFeatureData.OffsetDistance` + `ModifyDefinition`; removed again on an error |
| `sheet_metal_settings` | `thickness?, bend_radius?, k_factor?, unit` | Base-Flange definition `Thickness`/`BendRadius`; Sheet-Metal `SetOverrideDefaultParameter2(1, true)`, `KFactor`; bends with their own K-factor equal to the old one: `SetCustomBendAllowance`; `ModifyDefinition`, undone on a new error |
| `sheet_metal_hem` | `edges, type=closed, length?, gap?, angle?, radius?, position=inside, reverse=false, unit` | edges `Select4`; `InsertSheetMetalHem2` (16 args) with the part's bend allowance; removed again on an error |
| `sheet_metal_tab` | `unit` | most recent closed sketch; `InsertSheetMetalBaseFlange2` with `Merge` true at the part's thickness and radius |
| `sheet_metal_sketched_bend` | `fixed_face, angle=90, position=bend_centerline, flip=false, bend_radius?, unit` | `CreateDefinition(swFmSketchBend)`, sketch and face selected, `CreateFeature`; then `AccessSelections`, `SetFixedFace(x, y, z, face)`, `ModifyDefinition` |
| `sheet_metal_flat_pattern` | `flatten?, unit` | Flat-Pattern `SetSuppression2`; Sheet-Metal `Thickness`/`BendRadius`/`KFactor`, bend count, flat size from the body box |
| `export_flat_pattern` | `filepath, bend_lines=true, overwrite=false` | `ExportToDWG2(path, title, 1, ..., 1 or 5)`, DXF read-back |
| `select_edge` | `x,y,z,append=false` | nearest edge (`GetClosestPointOn`, `Select4`), else `SelectByID2("", "EDGE", ...)` |
| `fillet_edges` | `radius=2` | `FeatureFillet3(195, r, 0 x13)` on current selection |
| `chamfer_edges` | `distance=2, angle=45` | `InsertFeatureChamfer` (8 args) on current selection |
| `list_features` | - | `FirstFeature` / `GetNextFeature`, `GetTypeName2`, `IsSuppressed` |
| `list_dimensions` | `feature?, unit` | `GetFirstDisplayDimension` / `GetNextDisplayDimension`, `GetDimension2(0)`: `FullName`, `SystemValue`, `DrivenState`, `ReadOnly`; kind from `IDisplayDimension.Type2`; angles in degrees |
| `set_dimensions` | `changes` (list of `{name, value}`), `unit, revert_on_error=true` | `IDimension.SetSystemValue3(v, swSetValue_InThisConfiguration)`, `EditRebuild3`, `GetErrorCode` per feature; reverts and re-checks on a new error |
| `suppress_features` | `features` (names), `suppress=true` | `IFeature.SetSuppression2(swSuppressFeature / swUnSuppressDependent, swThisConfiguration)`, `EditRebuild3`, `IsSuppressed` |
| `edit_sketch` | `sketch` | `Feature.Select2`, `EditSketch`; reports segments, dimensions and the features built from it (`GetChildren`) |
| `get_feature_parameters` | `feature, unit` | `GetDefinition`, `AccessSelections`; `ExtrudeFeatureData2.GetEndCondition`/`GetDepth`/`GetFace`, fillet and chamfer `Edges`; `ReleaseSelectionAccess` |
| `edit_extrude` | `feature, end_condition, depth, up_to_face, reverse, direction2, direction2_depth, direction2_up_to_face, unit` | `ExtrudeFeatureData2.SetEndCondition`/`SetDepth`/`SetFace`/`ReverseDirection`/`BothDirections`, `ModifyDefinition`; `EditUndo2(1)` on a new error |
| `edit_fillet_edges` | `feature, add, remove, unit` | `SimpleFilletFeatureData2` / `ChamferFeatureData2.Edges` (as `DispatchWrapper[]`), `ModifyDefinition`; `EditUndo2(1)` on a new error |
| `create_checkpoint` | `name=checkpoint` | records `IFeature.GetID` of every feature, `GetMaterialPropertyName2`, every dimension's `SystemValue`, `IsSuppressed` and each sketch's segment count; refused while a sketch is open; in-memory only |
| `list_checkpoints` | - | compares each checkpoint's feature IDs and dimension values with the current part |
| `rollback_to_checkpoint` | `name=checkpoint` | closes an open sketch, then repeatedly `Feature.Select2` + `Extension.DeleteSelection2(swDelete_Absorbed)` on the newest feature not in the checkpoint; `SetSuppression2` and `SetSystemValue3` for what changed; `SetMaterialPropertyName2`; `ForceRebuild3`; re-reads the part and reports `matches_checkpoint` |
| `delete_checkpoint` | `name` | in-memory only |
| `export_model` | `filepath` (.step/.stp/.stl), `step_schema=AP214, stl_binary=true, stl_quality=fine, stl_deviation?, stl_angle=10, unit, overwrite=false` | sets `swStepAP` (75) or the STL preferences (quality 78, units 211, deviation/angle 2/3, binary 69, info 70 off, preview 191 off, don't-translate 71 on, one file 72 on), `ClearSelection2`, `Extension.SaveAs(path, 0, Silent+Copy)`, restores every preference; reads the file back |

End-condition values used: Blind 0, ThroughAll 1, MidPlane 6. Through all in both directions is two directions, each ThroughAll: `swEndCondThroughAllBoth` (9) is refused as a single end condition.

Typical flow: `connect_solidworks` -> `create_new_part` -> `create_sketch` -> `draw_*` -> `extrude_sketch` (closes the sketch itself) -> `select_edge` -> `fillet_edges`.

## Implementation notes

Document templates are resolved from SolidWorks' `GetUserPreferenceStringValue` (part=8, assembly=9, drawing=10), then `%ProgramData%\SOLIDWORKS\SOLIDWORKS 20xx\templates`, then SolidWorks' default template. Feature calls use explicit API signatures; `cut_extrude` falls back from `FeatureCut3` to `FeatureCut4`.

**Threading.** MCP tool calls run on thread-pool (MTA) threads, and `SolidWorksSession.Run` serialises every COM call with one lock. A dedicated STA thread with a COM message filter was considered, because a message filter can retry calls that a busy SolidWorks rejects (`RPC_E_CALL_REJECTED`, `RPC_E_SERVERCALL_RETRYLATER`). It was tested and is not needed: against SolidWorks 2026 (revision 34.0.0), 683 calls made from an MTA thread while the Options and File Open dialogs were open and a 16-document assembly was loading all succeeded. None was rejected and the slowest took 520 ms. Revisit this if busy or rejected-call errors appear with other SolidWorks versions.

## Automated tests

There are two test projects under `tests/`:

- **`Solidworks-MCP-NET.Tests`** needs no SolidWorks and runs in CI on every push and before every release. It covers:
  - the DXF parser: header units, every entity type, polyline bulges, contours, and the rectangles and slots `dxf_to_sketch` recognises;
  - unit conversion and the feature error texts;
  - the extension manifest, the README tool table and counts, and the skill, checked against the tools the server declares;
  - a start of the built server over stdio: it lists the tools, serves the `modeling_strategy` prompt, and answers `read_dxf` and `set_units` calls, including failures.

  ```powershell
  dotnet test tests/Solidworks-MCP-NET.Tests/Solidworks-MCP-NET.Tests.csproj
  ```

- **`Solidworks-MCP-NET.LiveTests`** drives a running SolidWorks through the server, as an MCP client would. It covers parts of steps 5, 7, 11, 15, 17, 18 and 19 below and all of steps 20 and 21, with their expected volumes, flat sizes and plane positions, and checks that bad input is refused. Each test makes its own part and closes it without saving, and the tests run one at a time.
  - Every test is skipped when SolidWorks is not running, so the project never starts SolidWorks itself.
  - It is not part of CI.
  - Run it with no documents open in SolidWorks. A full run takes about four minutes.

  ```powershell
  dotnet test tests/Solidworks-MCP-NET.LiveTests/Solidworks-MCP-NET.LiveTests.csproj
  ```

  A server started by an MCP client from `bin\Debug` (for example Claude Code with this repo's `.mcp.json`) locks the exe, so the build fails. Stop that client's server first, or build somewhere else with `-o <folder>` and run `dotnet test <folder>\Solidworks-MCP-NET.LiveTests.dll`.

## Test checklist

Run on the SolidWorks machine, in order. Fix the first failure before continuing. The live tests above automate part of this list. The rest is still checked by hand.

1. **Starts and lists tools**: `dotnet run`, then confirm the client sees all 68 tools.
2. **`connect_solidworks`**: SolidWorks attaches/launches, returns revision. If `GetTypeFromProgID` returns null, the COM class isn't registered.
3. **`get_solidworks_info`**: returns an exe path.
4. **`create_new_part`**: new part opens in isometric view. Check template resolution if it fails.
5. **`create_sketch` (Front) -> `draw_rectangle` -> `extrude_sketch`**: the key path. If extrude throws, check the `FeatureExtrusion2` argument count and types against the SolidWorks API help for your release.
6. **`draw_circle`, `draw_line`, `draw_arc`, `draw_polygon`**: each returns success inside an open sketch; errors if none open.
7. **`create_sketch_on_face` -> `draw_circle` -> `cut_extrude`** (blind, then `through_all`). On a block extruded mid-plane, a hole sketched on the Front Plane with `through_all` and `both_directions` cuts all the way through.
8. **`select_edge` -> `fillet_edges`**, then **`select_edge` -> `chamfer_edges`**. Select a remaining sharp edge for the chamfer: tangent edges where the fillet meets the adjacent faces failed to chamfer in SolidWorks 2026 revision 34.0.0.5070. If a chamfer fails, check the selection, geometry, distance and angle.
9. **`save_document`** (with and without path), **`open_document`**, **`close_document`**, **`list_open_documents`**, **`get_document_info`**.
10. **`list_features`, `get_sketch_status`**: counts match the feature tree.
11. **`create_checkpoint` -> cut, fillet, `set_material`, leave a sketch open -> `rollback_to_checkpoint`**: `matches_checkpoint` is true and `get_model_summary` shows the original volume, faces and material. Then, in a sketch with one circle, a `draw_shapes` call whose last shape is invalid (a polygon with 2 sides) removes everything it drew and leaves the circle.
12. **`export_model`** on a part with a hole and a fillet, with the fillet still selected: STEP AP214 and AP203 report the matching `file_schema`, `length_unit` mm and 1 solid; AP242 fails and leaves no file; STL fine, coarse ASCII and custom in inches all report `bbox_matches_model`; a second export to the same name is refused; the STL and STEP preferences read back unchanged afterwards.
13. **`list_dimensions` -> `set_dimensions` -> `suppress_features` -> `edit_sketch`** on a block with a hole and a fillet: each dimension is listed once, under the feature that owns it; changing width, hole diameter and depth in one call gives the expected volume; 0, a sign change, an unknown name and a name given twice are refused before anything changes; moving the hole off the part together with a valid change fails with "cut does not intersect the model" and leaves both values and the volume as they were; suppressing the base extrude suppresses its dependents and unsuppressing brings them back; `edit_sketch` on an older sketch reports that sketch's dimensions, and a circle added to the hole sketch cuts a second hole after `close_sketch`. Then a checkpoint, dimension changes, a suppression and a new cut, and `rollback_to_checkpoint`: `matches_checkpoint` is true and the volume is back; after a circle is added to an existing sketch, rollback reports `sketches_edited`.
14. **`revolve_sketch`, `linear_pattern`, `circular_pattern`, `mirror_features`**: a centerline and a rectangle revolved 360° give the volume pi*w^2*h, and a revolve cut of a groove removes the expected ring; a sketch with no centerline or two centerlines, or a profile crossing the axis, is an error. On a block with a hole: a 3 x 2 grid along `Right` and `Top` removes exactly 5 more holes; 6 holes around `Front` or around a bore (`face:x,y,z`) remove 5 more; a hole mirrored across `Right` removes one more; a pattern of a sketch, a pattern whose copies all land on existing holes (removed, with nothing left behind) and a mirror whose copy misses the part are errors. Then `rollback_to_checkpoint` removes them all.
15. **`hole_wizard`** on a 60 x 40 x 10 block extruded from the Front Plane: an ISO M6 clearance hole through all at three points on the top face removes 3 x pi x 3.3^2 x 10; a counterbore, a countersink, a blind tapped hole 8 deep (thread cut to 6.4, with a note) and an ANSI Inch #10 clearance hole each remove the expected volume and report a fully defined placement sketch; a hole on a side face goes into the part; a position off the face, positions on two faces, an unknown size, `fit` on a tapped hole, and `depth` with `through_all` are refused; a linear pattern of the hole feature works; `rollback_to_checkpoint` removes it all.
16. **Face and edge picking, and sketches reopened with `edit_sketch`**: on a block with a Ø10 through hole, `create_sketch_on_face` and `select_edge` with points on the bore, on the back face and on a side face (all hidden or behind other faces in the default view) pick the face or edge the point is on, a point 1 mm off the part is refused, and `create_sketch_on_face` on the bore (not planar) is an error instead of reporting a sketch that never opened. A centerline added with `draw_shapes` to a fully defined sketch reopened with `edit_sketch` leaves it fully defined (`check_sketches` after `close_sketch`).
17. **`get_feature_parameters` -> `edit_extrude` -> `edit_fillet_edges`** on a 60 x 40 x 10 block with a Ø10 blind cut 5 deep, a 2 mm fillet on two vertical edges and a 1 mm chamfer: the parameters read back as built; the cut set to through all removes pi*25*5 more, to up to next or up to the back face the same, and back to blind 5 restores the volume; the boss set to mid plane 10 spans z -5..5 with the volume unchanged, and a blind 5 direction 2 adds 60*40*5 less the two filleted corners (11991.417) and spans z -5..10, and direction 2 `none` removes it again; reversing the cut into empty space, up to next on the boss, depth on a through all cut, mid plane with a direction 2 and an unknown end condition are refused with the feature unchanged. A fillet edge removed and another added moves the fillet (volume change -0.497, where it meets the chamfer); adding the chamfer's edge to the fillet puts the chamfer into error, so it is undone and the fillet reads as before; a chamfer edge added removes about 0.5*1*1*length more (29.007); removing every edge, an edge not in the feature (the reply lists its edges), an edge already in it, an extrude, and a point off the part are refused. A checkpoint taken before these changes reports `settings_changed` for the fillet and the chamfer on rollback, and `matches_checkpoint` once they are changed back by hand.
18. **Sheet metal** in a new part: an open L profile on the Front Plane (legs 40 and 30) with thickness 2, radius 1, depth 50 and no K-factor gives volume 50*(2*39 + 2*29 + pi/4*(3^2 - 1^2)) = 7114.17, a flat size of 71.14 x 50 and the note that K 0.5 was assumed; a depth on a closed profile, no depth on an open one, a K-factor above 1 and a part that already has a body are refused. A 20 mm edge flange on the free end of the 40 leg adds 50*2*17.14 = 1714.16 and grows the flat size to 88.28 x 50; a 15 mm flange flipped at 45 degrees on the other leg adds a third bend; a curved edge, a point off the part, the same edge twice and a flange while the part is flat are refused, and a flange SolidWorks cannot make leaves nothing behind. Flatten and fold report the state and the flat size; `export_flat_pattern` writes 8 outline lines plus a bend line per bend (12 for 4 bends, 8 without bend lines) at the flat size, and refuses a missing folder, an existing file and a part that is not sheet metal. A closed 60 x 40 rectangle with K 0.42 gives a 4800 mm^3 plate; 15 mm flanges on its two long edges in one call make a U channel (two Edge-Flange features, flat 63.78 x 60 = 34 + 2*12 + 2*pi/2*(1 + 2*0.42)); when the second of two edges fails, the first flange is removed too; 10 mm flanges on all four sides in one call make a tray, flat 73.78 x 53.78 at K 0.42 (74.28 x 54.28 at K 0.5), exported as 12 outline lines and 4 bend lines. `rollback_to_checkpoint` removes the flanges and their sketches and the part matches the checkpoint.
19. **`create_plane`** on a 40 x 30 x 20 block (Top Plane sketch, so Y is up): an offset of 15 from Top lands at y = 15 and one 10 from the top face with `flip` at y = 10; a 30 degree plane about the top front edge goes through that edge (normal 0, 0.866, 0.5) and `flip` tilts it into the block (0, 0.866, -0.5); a mid plane between the end faces lies at x = 0; three corners, normal to an edge at its end corner and parallel to Front through a corner give the expected normals and points, and `name` names the plane. `create_sketch` opens on a plane by name (and on "Top Plane" written out), and a rectangle on the tilted plane cut through all leaves the 10392.3 wedge; reversed with `edit_extrude` it leaves 24000 - 10392.3. The plane distance and angle are dimensions: `set_dimensions` to 45 degrees rebuilds the cut (8000 left). A parameter that does not fit the method, an angle outside 0-180, an unknown plane, a name in use, a point that is not a corner, an unknown method, a curved edge for an angle, a face that is not flat, an open sketch and, for normal_to_edge, a corner that is not on the edge are refused. `mirror_features` across a named mid plane copies a hole (-pi*4^2*5), and `rollback_to_checkpoint` removes the planes. `get_geometry` on a 40 x 30 x 20 block with R5 corners and holes of R4 and R3 reports the corner edges as `arc` with their centre and radius and a point halfway round (18.536, 20, 13.536 for the corner at 15, 20, 10), and the hole rims as `circle` with a point on the rim (10, 20, -4), centre and radius; an R1 fillet on the R4 rim picked by that point removes 2*pi*4.223*(1 - pi/4) = 5.695, and a plane normal to a corner arc at its end corner has normal (1, 0, 0).
20. **`sweep` and `loft`**: a circle of radius 5 on the Top Plane swept along a 50 mm line up from the origin on the Front Plane adds pi*25*50, and its sketches cannot be used again; a round profile of 6 along a line of 40, a quarter arc of radius 10 and a line of 40 adds pi*9*(80 + 5*pi); a 10 mm square twisted 90 degrees along 40 adds 4000 (3999.9) and is wider than 10; a round sweep cut of 6 through the middle of a 40 x 30 x 20 block removes pi*9*40; a loft from a 20 mm square on Top to a 10 mm square on a plane 30 above adds 7000, and a loft cut from 10 to 20 through a 40 x 30 x 40 block removes 7000. A profile halfway along a 50 mm path with `both_directions` sweeps all 50; a circle drawn with `constrain=false` and swept along a 40 mm line with a guide line from its edge out to radius 10 makes a cone of pi*40/3*175, and the same circle with its diameter dimension is refused; a loft between two diamonds with an arc guide through their corners is wider than 25. No profile, both a profile and a diameter, the same sketch twice, an unknown sketch, a plane instead of a sketch, a loft with one profile and `closed` with two are refused and leave the part empty.
21. **`sheet_metal_settings`, `sheet_metal_hem`, `sheet_metal_tab`, `sheet_metal_sketched_bend`** on a 60 x 40 plate, 2 thick, R1, sketched on the Front Plane: a tray of four 10 mm edge flanges at K 0.42 unfolds to 73.78 x 53.78, and `sheet_metal_settings` to K 0.5 makes it 74.28 x 54.28, with the four flanges reported as following; thickness 3 makes the plate 7200, radius 2 is accepted, and no value, K 1.5 and a negative thickness are refused. A 10 mm closed hem on a 60 mm edge adds between 960 and 1200 (1103.8), an 8 mm open hem with a gap of 1 on a 40 mm edge and a rolled hem of 270 degrees and radius 3 add material; a closed hem with no length, an open hem with no gap, a teardrop under 180 degrees, an unknown type and a point off the part are refused. A 20 x 20 tab on the right-hand edge adds 800 and makes the flat 80 x 40; an open sketch is refused. A line across the plate at x = 40 with the face at x = 20 fixed stands the right-hand 20 up (the part 21.43 deep), and with x = 50 fixed stands the left-hand 40 up (41.43), the flat length staying 60.

### Known risk areas

| Area | Risk | Fallback |
|---|---|---|
| `OpenDoc6`, `Extension.SaveAs`, `Save3` take `ref int` | `dynamic` by-ref over IDispatch may fail with a binder/type error | Switch these calls to typed interop (`SolidWorks.Interop.sldworks`) or call via `InvokeMember` with `ParameterModifier` |
| `SelectByID2` null `Callout` | passed as `new DispatchWrapper(null)`; may need `Type.Missing` or `null` | try the alternatives |
| Feature API signatures | argument count differs across SolidWorks versions | adjust arg lists; consider `FeatureExtrusion3` |
| Threading | MCP tool calls run on thread-pool (MTA) threads; SolidWorks is STA out-of-proc | tested with no rejected calls (see Implementation notes); if busy errors appear, run all COM on one dedicated STA thread with a message filter inside `SolidWorksSession.Run` |
| Returned `dynamic` null checks | `f is not null` on COM objects returning null | should work; if loops never end, check `GetNextFeature` result handling |
| `Save3` option value | passes `1` (silent) | use `0` if saves are rejected |

If typed interop is preferred long-term: reference `SolidWorks.Interop.sldworks.dll` and `SolidWorks.Interop.swconst.dll` from `<SW install>\api\redist` (set Embed Interop Types as needed) and replace `dynamic` with `SldWorks`, `ModelDoc2`, etc.

## Contributing, security and license

See [CONTRIBUTING.md](CONTRIBUTING.md) for build, validation and COM conventions. Report suspected vulnerabilities privately under [SECURITY.md](SECURITY.md).

This project is licensed under the MIT License. SolidWorks is a registered trademark of Dassault Systèmes; this project is independent and is not affiliated with or endorsed by Dassault Systèmes.
