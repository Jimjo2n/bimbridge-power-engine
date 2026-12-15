# BIMBRIDGE Volta (2.0.0)

Volta is the 2.0 line of BIMBRIDGE. It adds one MCP tool, `volta`, with about a hundred verbs grouped by
discipline (the in-Revit Assistant was removed in 2.3; use an MCP client). Everything else from 1.x keeps working unchanged
(`revit`, `plan`, `commit`, `exec`, `act`, `power`, `acad`).

```
volta c="visual.audit view=\"L2 RCP\" scale=75"
volta c="electrical.panel_audit panel=LP-1"
volta c="visual.resolve view=592438 apply=true"
volta c="help"
```

Rules shared by all verbs:

- A verb that can change the model only writes with `apply=true`. Without it, it returns a preview and
  the state `previewed`. One verb = one transaction = one Undo.
- Every write returns a verified receipt: `validated`, `previewed`, `queued`, `executing`, `committed`,
  `rolled_back`, `saved`, `synced`, `published` or `unknown`. A rollback always wins over what the
  verb claimed.
- `$name` refers to a saved selection (`selection.save name=…`). It is tied to the document and the
  model revision; a stale selection is reported, never silently reused.
- Results are compact: totals, the first 200 issues and counts by issue type.

## Where each verb runs

| Group | Runs in | Main verbs |
| --- | --- | --- |
| visual | Revit | audit, resolve, snapshot, compare |
| electrical | Revit | wire_audit, wire_fit, home_run, panel_audit, circuit_create/reassign/reconnect, panel_reorder, panel_balance, load_report, switch_assign, switch_audit |
| cad | bridge + AutoCAD | inventory, align, map_family, electrical_graph, compare_revision, table_to_revit, ole_to_vector, layout_to_sheet |
| family / library | Revit / bridge | family.create (+ geometry, connector, parameter, representation, symbol), validate_representation, enrich · library.index, library.find |
| project | Revit | transfer (preview, then apply), diff |
| sheet / dimension / section / legend | Revit | sheet.layout, dimension.auto, section.generate, legend.generate, legend.check |
| cache / batch / selection | Revit | cache.status/refresh, batch.create/update/connect/annotate/validate, selection.save/list |
| recipe | bridge (+ Revit exec) | save (draft), review, list, run (latest reviewed version, hash checked) |
| ui / checkpoint | bridge / Revit | ui.status, ui.dialogs (read without touching the Revit thread), ui.active_command, ui.resolve_dialog · checkpoint.create/compare/restore |
| acad | AutoCAD | documents, layouts, modelspace, paperspace, selection, block_geometry, dynamic_properties, attributes, ole_extract, vector_export |
| standards | bridge + Revit | create, import, list, compare, update (versioned YAML) · audit, apply |
| geometry / clash | Revit | host_audit, orientation_audit, clearance, embedding, inspect, clash · clash.show |
| metrics | bridge | begin, note, end (acceptance runs written to `acceptance_runs.jsonl`) |

## Revit and AutoCAD channels

Each running application announces itself as `BIMBRIDGE.Revit.<PID>` or `BIMBRIDGE.AutoCAD.<PID>` with
the list of capabilities it serves. The bridge only connects to the application it asked for, so an
AutoCAD pipe is no longer rejected as "not Revit" and a Revit request never reaches AutoCAD.

## Claude Desktop and ChatGPT

- **Claude Desktop:** `bimbridge-volta.mcpb` is a one-click extension that runs the same local bridge
  over stdio.
- **ChatGPT (web):** ChatGPT only reaches remote MCP servers. Use Codex (desktop or CLI) through MCP instead. Never publish the Revit pipe or a local port to the internet.

## Scope traceability

| Scope section | Implementation | Offline tests | Native check |
| --- | --- | --- | --- |
| 2 Visual QC | `Engine/Volta/VisualQc.cs`, `Addin/Revit/Volta/VisualRevit.cs` | VoltaEngineTests (visual) | N-01, N-02 |
| 3 Electrical | `Engine/Volta/Electrical.cs`, `Addin/Revit/Volta/ElectricalRevit.cs` | VoltaEngineTests (electrical) | N-03 – N-05 |
| 4 CAD → Revit | `Engine/Volta/CadVolta.cs`, `Bridge/VoltaTools.cs` | VoltaEngineTests (CAD) | N-06, N-07 |
| 5 Families | `Engine/Volta/FamilyVolta.cs`, `Addin/Revit/Volta/FamilyRevit.cs` | VoltaEngineTests (family) | N-08 |
| 6 Transfer / diff | `Engine/Volta/TransferDocs.cs`, `Addin/Revit/Volta/TransferRevit.cs` | VoltaEngineTests (transfer) | N-09 |
| 7 Sheets, dims, sections, legends | `TransferDocs.cs`, `Addin/Revit/Volta/DocsRevit.cs` | VoltaEngineTests (docs) | N-10 |
| 8 Cache, batch, jobs | `Engine/Volta/Runtime.cs`, `RuntimeRevit.cs` | VoltaEngineTests (runtime) | N-11 |
| 9 Selections, recipes | `Runtime.cs`, `VoltaTools.cs` | VoltaEngineTests (runtime) | N-11 |
| 10 States, dialogs, checkpoints | `Runtime.cs`, `RuntimeRevit.cs`, `App.cs` (dialog monitor) | VoltaEngineTests (runtime) | N-12, N-13 |
| 11 AutoCAD channels | `PipeServerCheck.cs`, `InstanceDescriptor.cs`, `AcadAddin/AcadVolta.cs` | VoltaVerbTests | N-14 |
| 12 Standards | `Engine/Volta/StandardsGeo.cs`, `StandardsGeometryRevit.cs` | VoltaEngineTests (standards) | N-15 |
| 13 3D QC | `StandardsGeo.cs`, `StandardsGeometryRevit.cs` | VoltaEngineTests (3D) | N-16 |
| 15 Acceptance metrics | `RunMetrics`, `metrics.*` | VoltaEngineTests | N-17 |
| 19–20 Deployment | `packaging/mcpb`, build scripts | builds | N-21 |

## Native checks still pending

Nothing in Volta has run inside Revit or AutoCAD yet. Use a disposable copy of a test model, one check
at a time.

| Id | Check |
| --- | --- |
| N-01 | `visual.audit` on a crowded RCP at 1:75 finds overlaps you can see; `visual.resolve apply=true` moves only tags/notes, one Undo reverts it |
| N-02 | `visual.snapshot` + change + `visual.compare apply=true` creates the overlay view with the right colors |
| N-03 | `electrical.wire_audit` / `wire_fit apply=true` on a plan with wires ending inside symbols |
| N-04 | `electrical.panel_audit`, `panel_balance`, `load_report` on a real panel; `panel_reorder` (uses reflection on the panel schedule API) |
| N-05 | `electrical.home_run apply=true`, `switch_audit`, `switch_assign` |
| N-06 | AutoCAD + Revit open together: `acad.documents` and `revit ctx` both answer (no "pipe server is not Revit") |
| N-07 | `cad.inventory`, `cad.align` with 3 points, `cad.electrical_graph`, `cad.table_to_revit` on a sample DWG |
| N-08 | `family.create` lighting fixture with connector and symbolic lines; `family.validate_representation` |
| N-09 | `project.transfer` preview then apply between two copies; `project.diff` |
| N-10 | `sheet.layout`, `dimension.auto`, `section.generate`, `legend.generate` |
| N-11 | `cache.status` after edits; `batch.update` 500 items; `recipe.save` → `review` → `run` |
| N-12 | A Revit dialog open: `ui.status` reports blocked with its title without freezing |
| N-13 | `checkpoint.create` → edits → `checkpoint.compare` → `checkpoint.restore apply=true` |
| N-14 | AutoCAD `acad.*` verbs on a drawing with dynamic blocks and attributes |
| N-15 | `standards.import` of a YAML profile, `standards.audit`, `standards.apply apply=true` |
| N-16 | `geometry.inspect` on fixtures hosted on ceilings and walls; `clash.show apply=true` |
| N-17 | `metrics.begin` … `metrics.end` writes `acceptance_runs.jsonl` |
| N-21 | Installer: `.mcpb` installs in Claude Desktop; uninstall removes BIMBRIDGE entries only |
| N-22 | `index.snapshot` on a real model returns sheets, panels and circuits in under 3 s; repeated call with no change uses the cache |
| N-23 | `look` capture shows highlighted ids; `ui.show` selects and zooms |
