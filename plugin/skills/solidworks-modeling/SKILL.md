---
name: solidworks-modeling
description: Model parts in a running SolidWorks through the solidworks MCP tools. Use when the user asks to create, sketch, extrude, cut, revolve, sweep, loft, fillet or chamfer a part (a pipe, bent tube, handle, spring, coil, nozzle or transition between shapes), to make a sheet metal part (a bent or folded bracket, enclosure, cover or channel, a flat pattern or blank to laser cut), to put parts together in an assembly (insert components, mate them, check for interference), to rebuild a part from a PDF drawing, or to inspect an open SolidWorks model.
---

# SolidWorks modeling

Drives SolidWorks 2021 SP4 or newer on the same Windows machine through the `solidworks` MCP server. This guide is also served by the server itself as the `modeling_strategy` prompt, so it applies with or without the plugin.

## Workflow

1. `connect_solidworks`, then `create_new_part` (or `open_document`). If the connect reply has a `warning` (SolidWorks keeps resources from every document window it has shown, and after a long session it slows down and can crash), tell the user to save their work and restart SolidWorks before continuing. Close documents you no longer need, and do not create throwaway documents. Before editing an existing model, `list_open_documents` and `get_model_summary` to see what is there.
2. Decide how the part is made before the first sketch. If it is bent or folded from sheet or plate (see "Sheet metal" below for the signs), follow the sheet metal workflow instead of this one. Otherwise build feature by feature, the way a SolidWorks user would: a simple base profile (usually `draw_rectangle` or `draw_circle`) on a reference plane, `extrude_sketch`, then fillets and chamfers on the edges, then a sketch on a face for holes and slots and `cut_extrude`. Each feature stays small, editable and named in the tree. Extrude closes the sketch itself.
3. For cuts on a face: `get_geometry`, then `create_sketch_on_face` with a face `point`, draw, `cut_extrude`.
4. For fillets and chamfers: `get_geometry`, `select_edge` with an edge `point` (use `append=true` for more edges), then `fillet_edges` or `chamfer_edges`. An edge's `point` lies halfway along it; take a hole's rim from the edges of type `circle`, whose `center` and `radius` say which hole it is.
5. For an enclosure, case, cup or housing: build the solid outside first (base, extrudes, outside fillets), then `shell` with the wall `thickness` and a point on each face to open from `get_geometry` (the top face for an open box; none for a closed hollow body), then the holes and cuts through the walls. Check `volume_change`: an open-top box w x d x h with wall t keeps w*d*h - (w-2t)*(d-2t)*(h-t). A shell fails when the wall is thicker than half the thinnest section or than an inside fillet radius; use thinner walls or fillet after.
6. Assign the material if the user names one or the drawing specifies it: `list_materials` (filter, for example "6061") then `set_material` with the exact name. Mass in `get_model_summary` is only meaningful after this.
7. Confirm the sketches are fully defined (`check_sketches`), verify the geometry (see below), then `save_document` with a full path to keep the result.

## Naming sketches and features

- Name what you build, so the feature tree reads like the part: pass `name` to `create_sketch`, `create_sketch_on_face`, `create_3d_sketch` and to every tool that makes a feature (`extrude_sketch`, `cut_extrude`, `fillet_edges`, `chamfer_edges`, `shell`, `revolve_sketch`, `sweep`, `loft`, `linear_pattern`, `circular_pattern`, `mirror_features`, `hole_wizard`, `helix`, `create_plane` and the `sheet_metal_*` tools). Say what the feature is for, not how it was made: `Base Plate`, `Mounting Holes`, `Cable Slot`, `Side Wall`.
- A feature given a name also names the sketch it is built from, if that sketch still has SolidWorks' name: `Vent` absorbs `Vent Sketch`, a sweep `Handle` names `Handle Path` and `Handle Profile`. A sketch you named yourself keeps its name.
- A name that is already used, or contains `@`, is refused before anything is built. With no name a feature gets one from its values (`Extrude 10mm`, `Cut Through All`, `Fillet R2mm`, `Linear Pattern 4 x 20mm`), made unique with `(2)`, `(3)`; tools without such a name keep SolidWorks' own. These names do not follow later edits, so name the feature when its purpose matters.
- Use the `feature` (or `sketch`) name from each reply in later calls. Do not assume SolidWorks' default names such as `Boss-Extrude1`.

## Drawing the profile

- Default: simple base profile, extrude, fillet the edges (rounded corners are Fillet features, not sketch arcs), then holes and slots as a Cut-Extrude from a sketch on the face (`create_sketch_on_face`, then `cut_extrude` with `through_all=true` for through holes). Fillet corners of different radii in separate `select_edge`/`fillet_edges` passes.
- Only when the outline cannot be made from a rectangle plus fillets/chamfers (for example a profile with slots or arcs along its edge), put the whole profile in one sketch with `draw_shapes`; a single `extrude_sketch` turns nested contours into holes.
- Prefer the shape tools to hand-built lines and arcs: `draw_rounded_rectangle` (one radius, or `radius_bl/_br/_tr/_tl` per corner), `draw_slot` (`pitch` is the distance between the end-arc centres, so the length is `pitch + 2 * radius`), `draw_circle`, `draw_rectangle`, `draw_polygon`.
- Use `draw_shapes` to draw many shapes in ONE call: a list of `{type, ...fields}` using the same field names as the `draw_*` tools. A plate with a rounded outline, two holes and two slots is one call.
- `draw_arc` runs counter-clockwise from `start_angle` to `end_angle` (degrees).
- Put the sketch origin at a corner of the part (x and y of 0) unless the drawing says otherwise, so the drawing's dimensions can be used as given.
- Choose the sketch plane so the extrude goes the way you want. In a Z-up template "Top" gives a flat plate with thickness along Z; check the bounding box from `get_geometry`.

## Dimensions and constraints

Every sketch should be fully defined: all geometry has relations and driving dimensions, so the part can be edited by changing a dimension and its dimensions can be shown on a drawing. The shape tools do this for you.

- `draw_circle`, `draw_rectangle`, `draw_slot`, `draw_rounded_rectangle` and `draw_shapes` add relations (horizontal, vertical, tangent, equal radii) and driving dimensions (size, radius or diameter, and position from the sketch origin) by default. Pass `constrain=false` only for scratch geometry.
- `draw_line`, `draw_arc` and `draw_polygon` are not dimensioned on their own. `draw_shapes` settles them automatically; after separate `draw_line`/`draw_arc`/`draw_polygon` calls, call `fully_define_sketch` before extruding.
- Every draw reply and every `extrude_sketch`/`cut_extrude` reply reports `sketch_definition` (`fully_defined`, `under_defined` or `over_defined`). Fix anything that is not `fully_defined` before moving on. Do not extrude an under-defined sketch unless it is deliberate.
- `check_sketches` lists every sketch with its definition and dimension count; `get_model_summary` lists `sketches_not_fully_defined`. Use them as the final check.
- Dimensions are measured from the sketch origin, so put the origin at a datum the drawing dimensions from (usually a corner of the part, or its centre if the drawing is symmetric). Coordinates that are exactly 0 become relations (coincident with the origin, or aligned to an axis) instead of zero-length dimensions.

## Verify

- `get_model_summary` after building: it returns the material, size, volume, surface area, mass, face and edge counts, any feature in error and any sketch that is not fully defined. Compare the size and volume with the drawing (for example plate area minus corner, hole and slot areas, times thickness). This is far cheaper than a picture.
- `get_view` for one visual check at the end, normally Top then Isometric, compared with the drawing. Skip intermediate pictures to save tokens.
- Failed calls come back as errors (`isError`). Read the message, fix the cause, and call `get_sketch_status` or `list_features` if the state is unclear.

## Checkpoints and recovery

- Before a multi-step change to a part that already has work in it (for example a sketch, a cut and fillets), close any open sketch and `create_checkpoint` with a name such as `before-holes`.
- If the steps go wrong (wrong face, failed feature, bad geometry), `rollback_to_checkpoint` with that name. It deletes every feature added since the checkpoint, newest first, puts back dimension values, suppression and the material, and reports `matches_checkpoint`. If that is false, the message names what differs (for example `sketches_edited`); tell the user.
- Rollback cannot undo geometry added to or removed from a sketch that already existed (`edit_sketch`), changes made with `edit_extrude` or `edit_fillet_edges` (it names them in `settings_changed`), or other settings of existing features. Checkpoints live in server memory only, and saving an unsaved part under a new name loses them; take a new one after the first `save_document`.
- Do not use SolidWorks' Undo instead: it is not exposed, because what it reverts after API calls cannot be checked.
- A failed `draw_*` or `draw_shapes` call removes whatever it had drawn, so the sketch is as it was before the call. Fix the failing shape and send the call again.

## Turned parts, patterns and mirrors

- Turned parts (shafts, bushings, pulleys, washers): sketch the half profile on one side of the axis, with a `centerline` shape in the same `draw_shapes` call along the axis, then `revolve_sketch`. The profile must be closed and may touch the axis but not cross it. Grooves and bores are a second sketch with its own centerline and `revolve_sketch` with `cut=true`. Check: a full revolve of a rectangle of width w from the axis and height h has volume pi*w^2*h.
- Repeated features: model one (the seed), then copy it. Do not sketch every copy. `linear_pattern` for rows and grids: `count` includes the seed, `spacing` is the distance between neighbours, and a direction such as `Right` means along that plane's normal. `circular_pattern` for bolt circles: around a bore (`face:x,y,z` on its cylindrical face), a circular edge, a reference axis, or `Front`/`Top`/`Right` for the axis through the origin normal to that plane. `mirror_features` across `Front`/`Top`/`Right`, a reference plane or a planar face, for symmetric features.
- Take `edge:` and `face:` points from `get_geometry`. Never guess them.
- Check `volume_change` in the reply: it should be the seed's effect times the number of new copies. Less means some copies went off the part or onto each other, often because the direction is the wrong way round. Roll back to a checkpoint taken before the pattern and repeat with `reverse`. Copies that would change nothing at all are an error, and nothing is left behind.
- For a through hole, sketch on the face and cut one way (`through_all=true`). `both_directions` with `through_all` is for a sketch plane inside the part.

## Reference planes

- A sketch goes on a standard plane (`create_sketch`) or a flat face of the part (`create_sketch_on_face`) whenever one is where the sketch belongs. Make a plane with `create_plane` only when neither is: an angled boss, cut or hole; a feature that starts at a distance from a face; a profile at the end of an edge; a symmetry plane that is not Front, Top or Right.
- Methods: `offset` (a `distance` from `reference`; from a face it goes away from the part, `flip` goes the other way), `angle` (`reference` turned by `angle` degrees about a straight `edge` that lies in the new plane; `flip` turns it the other way), `mid` (halfway between `reference` and `second`, for `mirror_features` across the middle of a part), `three_points` (three corners), `normal_to_edge` (across an `edge` at a corner on it), `parallel_through_point` (parallel to `reference` through a corner).
- `reference` and `second` are `Front`, `Top`, `Right`, another plane's name, or `face:x,y,z`; `edge` and `points` are points from `get_geometry` (corners are edge start and end points). Never guess them.
- Give the plane a `name` that says what it is for, such as `Bracket Angle`. Then `create_sketch` with `plane` set to that name, and `get_sketch_orientation` before drawing, because the sketch axes of a new plane are not the model axes. Check that the `normal` and `point_on_plane` in the reply are where you meant; if not, roll back to a checkpoint taken before it and make it again with `flip`.
- Planes are features: `rollback_to_checkpoint` removes them, and their distance or angle can be changed with `list_dimensions` and `set_dimensions`.

## Sweeps and lofts

- Use `sweep` for a constant cross-section along a path (pipes, tubes, handles, rails, wire, grooves along a curve) and `loft` for a shape that changes between cross-sections (a square-to-round transition, a tapered nozzle, a hull). Use extrude or revolve instead when they can make the shape: a straight constant prism is an extrude, a shape turned about an axis is a revolve.
- Every input is its own sketch, closed with `close_sketch`, and named in the call (`Sketch1`, from `list_features`). A sketch can feed only one feature.
- Sweep path: one chain of lines and arcs end to end in one sketch (`draw_shapes` with `line` and `arc` shapes), open or closed. Make each bend radius larger than half the profile's width, or the sweep cuts into itself and fails. Round profile (pipe, wire, bore along a path): pass `circle_diameter` and no profile sketch. Any other profile: a closed sketch on a plane across the start of the path, normally `create_plane` with `normal_to_edge` or a standard plane the path starts square to, with the profile centred on the path's start point. `twist` turns the profile along the path; `cut=true` removes material (a groove or a curved bore). To change the profile's size along the path (a horn, a tapered handle), add `guide_curves`: sketches that start on the profile's edge or a corner. Draw such a profile with `constrain=false`, because a profile whose size is dimensioned cannot follow a guide (the tool refuses it). `both_directions` sweeps both ways from a profile in the middle of the path.
- Loft: each profile is a closed sketch on its own plane (`create_plane` offsets, e.g. `offset` 30 from `Top`), listed in order from one end to the other. Draw the profiles with the same number of corners in matching places, so the loft does not twist; a circle lofts to any shape. `guide_curves` shape the sides between profiles: each guide must pass through a corner or edge of every profile. `cut=true` makes a tapered or shaped hole; `closed=true` joins the last profile back to the first.
- Check `volume_change`: a round profile of diameter d along a path of length L gives pi*d^2/4*L (the length of an arc of radius r over a quarter turn is pi*r/2); a loft between two similar parallel profiles of areas A1 and A2 at a distance h gives h/3*(A1 + A2 + sqrt(A1*A2)). A sweep or loft that comes out in error is removed again; read the message, fix the sketches and repeat.

## 3D paths, splines and springs

- A path that turns in more than one plane (bent tube, a frame, wiring, a handle that bends sideways) is a 3D sketch: `create_3d_sketch`, then `draw_3d_shapes` with points as `[x, y, z]` in model coordinates from the part origin (use `get_geometry` points to place it on the part), then `close_sketch`, then `sweep` with `path` set to its name (`3DSketch1`) and `circle_diameter` for a round tube or wire. Draw the whole path as one `polyline` and give it `fillet_radius` (more than half the tube diameter), because a round sweep around a sharp 3D corner is mitred and rarely what a bent tube looks like. Segments along the x, y or z axis get a length dimension; points elsewhere are fixed, so the sketch still reports fully defined.
- A smooth freeform curve is a `spline` (in `draw_3d_shapes` with `[x, y, z]` points, or in `draw_shapes` on a plane with `[x, y]` points, where each point is dimensioned from the origin).
- A spring, coil or thread follows a helix: a sketch with one circle (radius = the coil's mean radius; Top Plane for a vertical spring), closed, then `helix` with two of `pitch`, `revolutions` and `height`, then `sweep(path = the helix name, circle_diameter = the wire diameter)`, or `cut=true` for a thread groove. Make the pitch larger than the wire diameter, or the coils overlap and the sweep fails. Check `volume_change` against pi*d^2/4 times the helix `length` the reply gives.
- In a 3D sketch only `draw_3d_shapes` draws; `draw_shapes` and `fully_define_sketch` are for 2D sketches.

## Standard holes

- For screw holes and threaded holes use `hole_wizard` rather than a sketched circle and a cut: it sizes the hole from the standard (clearance for the screw, counterbore or countersink for its head, tap drill and thread), and a drawing can call it out. Use a sketched cut for a hole of no standard size.
- `positions` are model-space points on one planar face, from `get_geometry`; all holes of one call go into that face, normal to it. Use one call per face. `type`: hole (a plain drill size), clearance, counterbore, countersink or tapped. `size` as the standard spells it: ISO 'M6' (or '6' for a 6 mm drill), ANSI Metric tapped 'M6x1.0', ANSI Inch '#10', '1/4' or tapped '1/4-20'.
- Give `depth` (for a tapped hole, the tap drill depth) or `through_all=true`. For a blind tapped hole, `thread_depth` must be less than `depth`; it defaults to the standard's (twice the diameter), or to 80% of `depth` when that is not less.
- Check `volume_change`: a through hole of diameter d in a plate of thickness t removes pi*d^2/4*t per hole; `dimensions` in the reply gives the diameters and depths the standard chose. The feature can be copied with `linear_pattern`, `circular_pattern` or `mirror_features`.
## Sheet metal

- Use the sheet metal tools for every part bent or folded from sheet or plate. Signs: the user says bent, folded, formed, bend, flange, gauge, K-factor, flat pattern, blank, or "laser cut and bent"; the part is an L or Z bracket, angle, channel, U, box, tray, enclosure, chassis, cover, panel or clip; it has one wall thickness everywhere with inside corner radii instead of sharp corners; a drawing shows a flat pattern view, bend lines or notes such as "BEND UP 90° R1", or a gauge or sheet thickness in the title block.
- Never imitate a bent part with `extrude_sketch` plus shell or fillets: it looks the same but has no bends, no flat pattern and no DXF for cutting. A part machined from a block, a casting or a turned part is not sheet metal. If you cannot tell (a "bracket" can be machined too), ask how it will be made before you start.
- Before building, ask the user for anything they have not given: the material, the thickness (or gauge), the inside bend radius and the K-factor or bend table their fabricator uses. Do not invent them. If they do not know the K-factor, say that 0.5 (the SolidWorks default) will be used and the flat pattern may need adjusting, because the flat length depends on it (about 0.5 mm per bend for 2 mm sheet between K 0.33 and 0.5). Set the material with `set_material` too.
- Start a new part. Sketch the profile, then `sheet_metal_base_flange`: a closed profile makes a flat plate; an open chain of lines (the cross-section of a bracket or channel) makes a bent flange extruded by `depth`, with a bend at every corner. The sketch lines are one face of the sheet; `reverse_thickness` puts the material on the other side.
- `sheet_metal_edge_flange` bends walls up from straight edges of the sheet: points on the edges from `get_geometry`, the `length` (outer virtual sharp by default), `angle`, `position` and `flip` for the other side. Several edges can go in one call: each gets its own Edge-Flange feature with the same settings, and if one fails they are all removed. The four sides of a tray or box can go in one call; the corners get the default relief. An edge that an earlier flange in the same call replaced (a corner edge across the thickness) is reported as gone: flange it in a separate call with a fresh point from `get_geometry`.
- `sheet_metal_hem` folds an edge back on itself (to stiffen it or remove a sharp edge): `closed` with a `length`, `open` with a `length` and a `gap`, `teardrop` or `rolled` with an `angle` and a `radius`. Edge points from `get_geometry`, on the sheet's face, not across its thickness.
- `sheet_metal_tab` adds a flat piece to the sheet: sketch a closed profile on the sheet's face (or its plane) that touches or overlaps the outline, then call it. It takes the part's thickness; flange or hem it afterwards.
- `sheet_metal_sketched_bend` bends the sheet along a line: sketch the line across a flat face, edge to edge, then call it with `fixed_face`, a point on the side that stays put. Check the part's size afterwards: the other side has moved.
- `sheet_metal_settings` changes the thickness, bend radius or K-factor of the whole part, for example when the fabricator's K-factor arrives after the model is built. Flanges and bends that carried the old K-factor follow it; one given its own on purpose keeps it. Check the new `flat_size` in the reply.
- Not available yet: converting a solid body to sheet metal and miter flanges. Build such parts from a base flange with edge flanges instead.
- Holes and cut-outs: sketch on the sheet face and `cut_extrude` with `through_all=true`, or `hole_wizard`.
- Check `flat_size` in the replies, and `sheet_metal_flat_pattern` to flatten and fold. Fold the part again before adding features.
- `export_flat_pattern` writes the DXF/DWG for cutting, with bend lines by default. Tell the user the K-factor it was unfolded with.
- Thickness, bend radius and flange lengths are dimensions: change them with `list_dimensions` and `set_dimensions`.
## Changing an existing part

- `list_dimensions` first (optionally `feature=` one feature) to get the names: sketch dimensions are `D1@Sketch1`, feature dimensions such as an extrude depth or fillet radius are `D1@` plus the feature's name, such as `D1@Base Plate`. Do not guess names.
- `set_dimensions` with every related change in one call (for example width and the hole position that depends on it), so the part rebuilds once. Values are lengths in `unit`, or degrees for angles. 0 and sign changes are refused: to move geometry to the other side, change the design instead.
- If a change breaks a feature, the call fails, names the feature and the error (for example "cut does not intersect the model"), and has already put every value back. Pick values that keep features on the part; do not retry with `revert_on_error=false` unless the user wants the broken state kept.
- `suppress_features` to take features out (or bring them back with `suppress=false`) without deleting them. Dependents follow; unsuppressing also brings back dependents that were suppressed on their own, so suppress those again if needed.
- `edit_sketch` to add or remove geometry in an existing sketch, then `draw_shapes` and `close_sketch`, which reports any feature in error. Take a checkpoint first: rollback cannot undo a sketch edit, but it does undo dimension and suppression changes.
- End conditions, direction and fillet or chamfer edges: `get_feature_parameters` first, then `edit_extrude` (`end_condition` blind, through_all, up_to_next, up_to_surface with `up_to_face`, or mid_plane, whose depth is the total; `reverse`; `direction2`, or `'none'` to remove it) or `edit_fillet_edges` (`add` and `remove` points on edges). Only what you pass changes. Points on faces and edges are in the part as it is before the feature: an edge a fillet already rounds is named by a point on the original sharp edge, as `get_feature_parameters` lists it. Take `up_to_face` and new edge points from `get_geometry`.
- A change SolidWorks cannot build is refused and the feature is unchanged; one that breaks a feature is undone. Either way the call fails and says which. Check `volume_change` in the reply: a through-all cut of a Ø10 hole in a 10 mm plate that was 5 deep removes pi*25*5 more. Change depths and radii with `set_dimensions` or `depth`, and take a checkpoint first: rollback cannot undo these changes.
- Verify with `get_model_summary` afterwards, as for a new part.

## Exporting 3D models (STEP, STL)

- `export_model` with an absolute path: `.step`/`.stp` for CAD exchange (`step_schema` AP214 by default, or AP203; SolidWorks 2026 writes AP203 when AP242 is asked for, so the tool rejects AP242 exports), `.stl` for 3D printing (binary, `stl_quality` fine or coarse, or `stl_deviation` for a custom mesh; `unit` sets the STL file unit).
- Check the reply: STEP reports `file_schema`, `length_unit` and `solids`; STL reports `triangles` and `bbox_matches_model`. An export whose file fails these checks (wrong schema, no solid, a mesh that does not cover the model) is deleted and returned as an error.
- It never overwrites a file unless `overwrite=true`; do not write to a shared drive without the user asking. The user's SolidWorks export settings are restored afterwards.

## Assemblies

1. Build and `save_document` each part first, with a full path: only saved files can be inserted. Then `create_new_assembly`.
2. `insert_component` with the file path. Insert the base part first: it is fixed, with its origin at the assembly origin (x, y, z = 0). Give later parts a position near where they belong, away from the others, and a rotation (degrees about the assembly X, then Y, then Z) if they go in turned. The same file inserted again becomes pin-2, pin-3.
3. Place parts with mates, not by moving them: `get_component_faces` lists a component's faces, numbered, with a point, the outward `normal` of a flat face and the `axis` and `radius` of a cylinder, in assembly coordinates, plus its planes. Pick the faces by those values (the plate's top is the plane face with normal [0, 1, 0] at the top; its hole is the cylinder with the hole's radius). Never guess face numbers, and read them again after a part changes.
4. `add_mate` with `first` and `second` as `{component, face}` or `{component, plane}` (or `{plane}` for the assembly's own Front, Top or Right Plane): `concentric` for a shaft or pin in a hole, `coincident` for faces flush (`alignment: anti_aligned` for two parts face to face), `distance` with a gap, `angle`, `parallel`, `perpendicular`, `tangent`. The reply gives each component's `definition` and position: check the part moved where it should.
5. A part is placed once it is `fully_defined`. A pin in a hole needs three mates: concentric, coincident on the shoulder, and one more to stop it turning (`parallel` between its Front Plane and the assembly's, or `lock_rotation` on the concentric mate). Leave a part under defined only if it is meant to move (a hinge, a wheel), and say so.
6. A mate that fails or would over define the assembly is removed again and the call says why: pick other faces or remove the mate it conflicts with. Change a distance or angle with `edit_mate`; to change faces, type or side, `remove_from_assembly` the mate and add it again. Removing a component removes its mates.
7. `move_component` moves, turns, fixes or frees a component; a mated component goes back where its mates hold it.
8. Finish with `check_assembly`: no mates in error, no over-defined components, every part fully defined (or meant to move), and `interference_count` 0 unless parts are meant to overlap (a press fit). Report the interferences and their volumes otherwise. Then `save_document` with a `.sldasm` path.
- Parts tools (sketches, features, `get_model_summary`, checkpoints) work on parts only: open the part with `open_document` to change it (it becomes the active document even when it is already open; the reply names `active_document`), save it, then return to the assembly with `open_document` on the .sldasm. `export_model` exports an assembly to STEP or STL.
- A subassembly (a saved .sldasm) is inserted like a part, but is mated by its planes, not its faces.

## Rebuilding a part from a PDF drawing

When the user gives a PDF drawing (or asks you to reverse engineer one), use `read_pdf` with its absolute path. Attached PDFs in the chat are not visible to the SolidWorks tools, so ask for the file path if you only have an attachment.

1. `read_pdf` page 1 first. Note the sheet size, the views (front, top, side, section, isometric), the units, the scale and the title block. The text layer gives exact numbers when present; scanned drawings have none, so rely on the image.
2. On a large sheet the image is downscaled and small text blurs. Call `read_pdf` again with `region` (for example `"0,0,0.5,0.5"` is the top-left quarter) to read dimensions, tolerances and notes at full sharpness. Cover every view before modelling.
3. Write down the feature plan before touching SolidWorks. First decide whether it is a sheet metal part (bend lines, a flat pattern view, a gauge or thickness note, one wall thickness with bend radii): then plan the base flange profile, the flanges and the cut-outs and use the sheet metal workflow. Otherwise plan the base profile and its plane, extrude depth, then each hole, pocket, fillet and chamfer with its dimensions and position. State any assumption (hidden lines, missing dimensions, symmetry, mirrored corners) to the user.
4. Model it with the workflow above.
5. Verify with `get_model_summary`, then one `get_view`, and report what matches and what was assumed.
6. Dimensions in inches or with tolerances: pass the right `unit`, and model to nominal size unless told otherwise.

## Rebuilding a part from a DXF, and exporting DXF/DWG

- `read_dxf` with the absolute path of a `.dxf` returns exact geometry (lines, arcs, circles, polylines with coordinates), units, layers, bounding box and the closed contours it forms (for example one outline plus the holes and slots inside it). Prefer it to `read_pdf` whenever a DXF exists: no dimensions to read off an image. It needs no SolidWorks. A `.dwg` cannot be read directly; ask for a DXF, or open it in SolidWorks and `export_dxf` it.
- To build straight from a DXF: `create_sketch` (or `create_sketch_on_face`), then `dxf_to_sketch` with the path. It draws the contours into the sketch fully dimensioned: rectangles, rounded rectangles, slots and circles get the same relations and dimensions as the `draw_*` tools, other lines and arcs are drawn as they are and defined with `fully_define_sketch`. `origin` is `corner` (default, lower-left of the drawing), `center` or `dxf`. Then `extrude_sketch` (the outline becomes the body, inner contours become holes). This gives a one-sketch part; if the user wants a feature-by-feature part (base, fillets, hole cuts), use `read_dxf` to plan it and build it with the normal workflow instead.
- A DXF that is a flat blank with bend lines (lines across the part, often on their own layer, such as BEND or BENDLINES) belongs to a sheet metal part: ask for the thickness, bend radius and K-factor and build it with the sheet metal tools, not as a flat extrude.
- Plan from the contours: the largest closed contour is the outline; a closed contour of one circle is a hole; 2 lines + 2 arcs with equal radii is a slot (`pitch` = centre distance of the end arcs); arcs in the outline corners are fillets. DXF positions are relative to the DXF origin, which is often the centre of the part; convert to the sketch origin you want. Then model it feature by feature as above and compare with `get_model_summary`.
- `export_dxf` writes the active part (largest planar face by default, or the face at `x,y,z`) or drawing to a `.dxf`/`.dwg` for laser cutting or CAM. It never overwrites unless `overwrite=true`, and it reads the DXF back and reports the entity counts and size. DXF coordinates are in the model's axes (the part origin), not centred; do not write to a shared drive without the user asking.

## Rules

- **Never guess model-space coordinates.** Axis orientation depends on the template: in a Z-up template "Front Plane" extrudes along X. Call `get_geometry` and use the returned `point` values for `create_sketch_on_face` and `select_edge`.
- Sketch coordinates for `draw_*` are 2D, on the active sketch plane, with the origin at the plane origin. The sketch axes do not always match the model axes (on the Top plane of a Z-up template sketch x is model Y and sketch y is model -X). After `create_sketch` or `create_sketch_on_face`, call `get_sketch_orientation` and convert model positions with `x = dot(point - origin, sketch_x_axis)` and `y = dot(point - origin, sketch_y_axis)`. A sketch on a top face (normal +Z) of this template has x = model X and y = model Y, origin at the face height.
- Lengths use the default unit (mm) unless `unit` is passed or `set_units` was called. Angles are in degrees.
- A sketch must be a closed profile to extrude. If extrude or cut fails, check with `get_sketch_status`.
- Only one SolidWorks operation runs at a time. Call tools one after another, not in parallel.
- `save_document` without a path fails on a never-saved document; give a full path the first time.
