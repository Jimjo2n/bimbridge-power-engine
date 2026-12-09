# Capability matrix — BIMBRIDGE 1.2.1

Generated from `src/Bimbridge.Engine/Capabilities.cs` (a test checks that it matches). *Evidence* column: what was actually checked. What is new in 0.6.0 has not yet run inside Revit: it is compiled for 2022–2027 and tested without Revit; the native test is `tools/acceptance/PROCEDURE_0.6.0.md`.

| Command | What it does | Project | Family | Level | Since | Evidence | Notes |
|---|---|---|---|---|---|---|---|
| ctx / docs | context, open documents with handle dN, capabilities | yes | yes | R | 2022 | tested in Revit 2026 (read, 0.5.0, one sample) | lists RVT and RFA, type, path, modified, read-only, active |
| cat | catalog (levels, views, types, families…) | yes | partial | R | 2022 | tested in Revit 2024 (read, 0.2.x) | in families only types/families/views |
| q / get | queries by category, level, type, set | yes | yes | R | 2022 | tested in Revit 2024 (read, 0.2.x) | document pinned across all pages since 0.5.0 |
| chk lighting_audit | QC of fixtures and tags per view | yes | no | R | 2022 | tested in Revit 2024 (read, 0.2.x) | per-task tag profile: tags=one|none|ignore |
| geo | geometry: mounting, clashes, view ranges, rooms | yes | no | R | 2022 | tested in Revit 2024 (read, 0.2.x) | links whose transform fails are excluded and reported |
| show / cap | point at and capture views | yes | yes | R | 2022 | tested in Revit 2024 (read, 0.2.x) | only on the active document (needs the UI) |
| chk model_health | model health: grouped warnings, duplicates, empty required parameters, free MEP connectors, empty sheets and views not on a sheet | yes | no | R | 2022 | compiles 2022–2027 | read-only, paged; does not reproduce Revit's structural checks |
| chk history | history of long operations with filters, progress of running ones and retry advice | yes | yes | R | 2022 | compiles 2022–2027 | persisted in %LOCALAPPDATA%; never advises repeating anything uncertain |
| chk coverage | on-demand discovery of the F01–F37 catalog: compact paged rows and full contract by id | yes | yes | R | 2022 | compiles 2022–2027 | immutable in-memory index; does not enter the Revit thread or read assemblies |
| chk copy_monitor | Copy/Monitor: link preflight and inventory, truthful manual handoff and later verification (read-only) | yes | no | R | 2022 | compiles 2022–2027 | there is no public batch Copy API: never declares 'copied'; source→copy correspondence inferred by type and position |
| plan / commit | 80 typed operations with diff and a single Undo (1.0: materials, type duplicate, assemblies, parts, curtain grids, wall sweeps, room floor finishes, toposolids, text replace, sheet layout, units, line styles, MEP routes and tees, grid placement, rebar, steel connections, worksets, view templates, filters, revisions, purge, color by parameter, shared parameters, sheet duplicate, viewport align, structure, railings, roofs, cable trays, MEP connect, copy between documents; 0.8.0: 2D drawing, dimensions, detail components, sheet set; 0.9.1: levels, grids, walls, floors, ceilings, rooms, ducts, pipes, circuits and schedules; also straight conduit and runs with elbows) | yes | partial | P/W | 2022 | compiles 2022–2027 | in families: set, values, move, rotate, mirror, copy, delete; the 0.9.1 modeling operations only in projects |
| exec query | general C# over the API; everything is rolled back at the end | yes | yes | R | 2022 | compiles + tested without Revit | Roslyn 4.8 compiler; compilation tested against each year's API without Revit |
| exec run | general C# with automatic transaction, group or no transaction | yes | yes | W | 2022 | compiles + tested without Revit | tx=auto|group|none; warnings classified by FailureDefinitionId |
| fam info / faces | types, parameters, formulas, GUID, connectors, planar faces | yes | yes | R | 2022 | tested in Revit 2026 (read, 0.5.0, one sample) | in a project: per loaded family (connectors of one instance) |
| fam search / load_file | 0.8.0: RFA index only in family_folders; load an indexed, unchanged RFA (sha-256) | yes | no | R / W | 2022 | compiles + tested without Revit | never scans disks; load_file permission |
| fam open | EditFamily from the project → RFA handle (reused only if this project opened it for this family) | yes | no | W | 2022 | compiles 2022–2027 | 0.6.0: provenance by project + family UniqueId |
| fam connector | create or reconcile a connector by semantic key and verify | no | yes | W | 2022 | compiles 2022–2027 | pipe, duct, electrical, conduit, cable tray; explicit radius or diameter |
| fam param | value, formula, create and associate family parameters | no | yes | W | 2022 | compiles 2022–2027 |  |
| fam load | load the RFA into the project with IFamilyLoadOptions and revalidate | no | yes | W | 2022 | compiles 2022–2027 | overwrite=values|no |
| doc save / save_as | Save / SaveAs with file and hash verification | yes | yes | D or W | 2022 | compiles 2022–2027 |  |
| doc sync | synchronize with central and verify | yes | no | D or W | 2022 | compiles 2022–2027 | only workshared models |
| doc pdf | export sheets or a set to PDF and verify the files | yes | no | D or W | 2022 | compiles 2022–2027 | Document.Export(PDFExportOptions), available since 2022 |
| doc ifc | export IFC (2x3, 4 RV, 4 DTV; model or view) and verify the file | yes | no | D or W | 2022 | compiles 2022–2027 | the transaction Revit requires is always rolled back: the model does not change |
| doc schedule_csv | export a schedule to CSV and compare rows | yes | no | D or W | 2022 | compiles 2022–2027 | ViewSchedule.Export with comma and double quotes |
| doc dwg / nwc / fbx / image | 1.0: export views or sheets to DWG (optional export setup), NWC (Navisworks exporter required), FBX (3D view) or PNG images, verified on disk | yes | no | D or W | 2022 | compiles 2022–2027 | files outside the model; NWC needs Autodesk's Navisworks NWC Export Utility |
| doc enable_worksharing / relinquish / reload_latest | 1.0: collaboration outside transactions; state re-read afterwards | yes | no | D or W | 2022 | compiles 2022–2027 | relinquish frees everything this user owns |
| chk ownership | 1.0: checkout status, owner, last changed by and update status per element | yes | no | R | 2022 | compiles 2022–2027 | only workshared models; up to 500 ids |
| chk lighting_calc | 1.0: lumen-method illuminance study per room (average lux, fixtures, flux), optional target compliance | yes | no | R | 2022 | compiles + tested without Revit | lumen method, not point-by-point; flux from a fixture parameter |
| chk model_diff | 1.0: added, removed and changed elements against another open document (by UniqueId), per category | yes | no | R | 2022 | compiles + tested without Revit | model categories; 'changed' = type or location |
| chk cad_lines | 1.0: lines of an imported/linked DWG per layer in model feet, to drive wall_create or detail_line (CAD → BIM) | yes | no | R | 2022 | compiles 2022–2027 | lines and polylines; arcs are not returned; up to 5000 |
| chk cad_symbols / xfer / xfer_units / xfer_diff | 1.1: CAD blocks as symbols (from a DWG in Revit or from AutoCAD), mapped to families, detail components or detail groups with a preview; unit check; verification after commit | yes | no | R | 2022 | compiles + tested without Revit | the transfer itself is a normal plan (one Undo) |
| doc import_cad | 1.1: DWG/DXF import or link with automatic retries and a full attempt record when Revit returns false | yes | no | D or W | 2022 | compiles 2022–2027 |  |
| doc block_to_family | 1.1: one AutoCAD block's visible geometry → family plan symbol (Coarse only), model forms Medium/Fine; preview with printed size and insertion point | yes | no | D or W | 2022 | compiles + tested without Revit | plan symbol only; texts not copied |
| plan group_edit / legend_create / legend_component | 1.1: edit a detail group safely (bisect diagnosis on failure), legends built from used types | yes | no | W | 2022 | compiles 2022–2027 |  |
| chk group_diagnose / legend_plan / sheet_print / pdf / delivery / test_begin / test_end / library | 1.1: group failure diagnosis, legend layout, print-scale sheet QC, PDF verification, delivery status, test mode, authorized libraries | yes | no | R | 2022 | compiles + tested without Revit | sheet_print projection needs 2023+ |
| acad ctx / q / symbols / write / exec / command / wblock | 1.1: AutoCAD through the same bridge (separate add-in, host acad) | no | no | R or W | 2022 | compiles 2022–2027 | AutoCAD 2022–2027 full (not LT) |
| acad to_revit / to_family | 1.1: bridge orchestration AutoCAD → Revit: reads marked blocks, returns Revit preview and plan_id (or the block_to_family preview) | yes | no | R then W | 2022 | compiles 2022–2027 | nothing is created until commit / apply=true |
| doc link_reload / link_unload | 1.0: reload or unload a Revit link by name, state re-read | yes | no | D or W | 2022 | compiles 2022–2027 |  |
| chk similar / clash_resolve | 1.0: select similar (type or category, optional view); shortest separating move for a clash with a ready plan op | yes | no | R | 2022 | compiles + tested without Revit | clash_resolve uses bounding boxes |
| doc open_ifc / link_pointcloud / family_create | 1.0: IFC opened with Revit's importer (then copy_from_doc); link .rcp/.rcs; RFA from a template with extrusions, optional load | yes | no | D or W | 2022 | compiles 2022–2027 | family_create: extrusions only |
| chk quantities | 1.0: count, length, area and volume per category and type (selection or whole model) | yes | no | R | 2022 | compiles 2022–2027 | uses Revit's computed parameters |
| doc close | close a document that is not the active one | yes | yes | D or W | 2022 | compiles 2022–2027 | Revit does not allow closing the active one through the API |
| res | read long results stored by handle | yes | yes | R | 2022 | compiles + tested without Revit | 7 days on disk |
| key= / task= | idempotency and durable operation journal | yes | yes | — | 2022 | compiles + tested without Revit | commit, exec run, fam and doc |
| task start / resume | long tasks split into units, resumable, with save/sync/pdf barriers (0.6.0) | yes | yes | W | 2022 | compiles + tested with simulated Revit (engine/transport) | engine tested with injected faults; Revit backend only compiled |
| task status / summary / wait | task memory across clients: compact summary, units, decisions | yes | yes | R | 2022 | compiles + tested with simulated Revit (engine/transport) | both profiles (compact and full) |
| task reconcile / cancel | explicit decision on unverifiable units; cancellation between units | yes | yes | W | 2022 | compiles + tested with simulated Revit (engine/transport) |  |
| built-in recipes | tag_lights, batch_parameter, qc_manifest, mount_supports, export_sheets | yes | no | R/W | 2022 | compiles 2022–2027 | compiled against each year's API by a test |
| Bim.* (scripts) | groups, mounting with real support (rays, links), view range, why it is not visible, manifest | yes | partial | R/W | 2022 | compiles 2022–2027 | the QC logic (manifest, transforms, visibility) does have tests without Revit |
| metrics | characters per call and client to measure consumption (not tokens) | yes | yes | — | 2022 | compiles + tested without Revit | local to the bridge |
| permissions | 0.8.0: 10 classes (read, modify project/family, load file, save, sync, export, publish, dynamic code, UI) | yes | yes | — | 2022 | compiles + tested without Revit | config permissions; empty = derived from the levels; publish always denied |
| Update online (GitHub) | 0.9.1: latest public Release of the repository, no account; verifies published SHA-256, size and version before installing | yes | yes | — | 2022 | compiles + tested without Revit | only from the ribbon and only on click; needs a published Release; online_update=no disables it |
| Update from ZIP | 0.8.0: manifest, RSA signature, hashes, compatibility; applied when Revit closes, with rollback | yes | yes | — | 2022 | compiles + tested without Revit | only from the ribbon; never closes Revit |
| Setup /diagnostics | installed version, loaded in each Revit, bridge, hashes and pending restart | yes | yes | — | 2022 | compiles + tested without Revit | the installer verifies manifest.json before and after copying |

## By version

| Revit | Add-in runtime | Runner compiler | Reference API used for compiling |
|---|---|---|---|
| 2022 | .NET Framework 4.8 | Roslyn 4.8 (in roslyn folder) | Nice3point 2022.1.80 |
| 2023 | .NET Framework 4.8 | Roslyn 4.8 (in roslyn folder) | Nice3point 2023.1.90 |
| 2024 | .NET Framework 4.8 | Roslyn 4.8 (in roslyn folder) | Nice3point 2024.3.60 |
| 2025 | .NET 8 | Roslyn 4.8 (own load context) | Nice3point 2025.4.60 |
| 2026 | .NET 8 | Roslyn 4.8 (own load context) | Nice3point 2026.4.10 |
| 2027 | .NET 10 | Roslyn 4.8 (own load context) | Nice3point 2027.0.0 |

The real minimum build for each year is not verified: compiling against the reference API does not prove that a method exists in an earlier build. ctx reports the exact build and the runner reports the concrete error (MissingMethodException) if a method does not exist.
