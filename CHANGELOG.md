# Changelog

## 2.5.1: handoff fix

- **Hand off now includes BIMBRIDGE tasks and queued plans.** The brief lists the model's unfinished tasks (and those updated in the last 3 days) with their compact continuation line, and the plans waiting in the Queue with their summaries. Before, it showed only notes and changes, so it looked empty while an agent had a task in progress.
- **Automatic notes.** Every applied plan leaves a note with its summary, so the next agent knows what was done even if the previous one never wrote `note`.
- `continue BB-XXXX` also reads the open model's tasks when that model is the one asked for.

## 2.5.0: Agent, Log, handoff and change clouds

- **Agent panel.** *Go to changes* opens the sheet that holds the view with the latest AI change and selects those elements (if the view is not on a sheet, it opens the view and zooms to them); pressing again within a minute steps back through earlier changes. *Copy project ID* copies `[BIMBRIDGE project BB-XXXX · model · dN]` to cite the model in the AI chat. The ID comes from the Project Information UniqueId, so it survives Save As and sync.
- **Log panel.** *AI changes*, *Manual changes* and *All changes* each ask where to save and write a timestamped Markdown file meant to be attached to an AI agent: header with the project ID, how to read it, a summary per source and the timeline newest first.
- **Durable change history.** Every transaction (AI or user) is recorded per project in `%LOCALAPPDATA%\Bimbridge\changes\BB-XXXX.jsonl`, from the moment 2.5 is installed. It is built to cost almost nothing: `DocumentChanged` only appends to a memory buffer and a background timer writes to disk every 5 s; only names, element ids (capped) and categories of the first 200 elements are kept, never geometry or parameter values; identical repeats a few seconds apart merge into one line (×N); Ctrl+Z and redo are one short line that points to the transaction they revert, which the report strikes through.
- **Change Lens draws revision clouds.** *Paint changes* reads the AI history and draws one magenta cloud per element the AI created or modified, net of deletes and undos, however many times it changed. Each cloud carries the id of its element, so pressing Paint again only adds missing clouds, refits the ones whose element moved and removes the ones whose element is gone. *Unpaint* deletes only BIMBRIDGE clouds in the active view; the history stays, so Paint can redraw them. Clouds use the revision "BIMBRIDGE - AI changes", which is deleted when no BIMBRIDGE cloud is left. 3D views keep the 2.4 colors.
- **Handoff between agents.** If an agent runs out of tokens, another one continues its work from a short brief instead of the whole conversation. Agents leave one-line notes with the goal and next step (`note <goal; next step>`, in the `revit` tool; the workflow guide asks for it). *Hand off* (Agent panel) copies a brief with those notes, the latest AI changes with their ids and the plans waiting in the queue; the new agent can also get it alone with `continue BB-XXXX` or `handoff`, read straight from the files the add-in keeps (`%LOCALAPPDATA%\Bimbridge\handoff`), with no Revit round trip beyond one `ctx`.
- Not run inside Revit. Native checks pending: cloud placement in plans, sections and rotated views; revision schedules on title blocks while clouds exist; Undo/Redo lines on transaction groups.

## 2.4.0: Change Lens

- **Paint changes / Unpaint** (new *Changes* panel on the ribbon). The add-in records on its own which elements each AI execution created or modified (only BIMBRIDGE transactions, through `DocumentChanged`; the agent does nothing and spends no tokens). *Paint changes* colors the next unpainted execution in the active view: green for created, amber for modified. In Hold mode every applied plan is one execution, so they paint one by one in the order they were applied. *Unpaint* restores the previous overrides of the last painted execution. No views, worksets or parameters are created, and trial runs and rolled-back plans are not recorded. The record lasts for the Revit session.
- Native checks pending: whether `DocumentChanged` arrives inside the plan's `TransactionGroup` (if not, the plan still paints, but as an automatic group of changes made within 3 s), and overrides in workshared views owned by another user.

## 2.3.0

Leaner build: everything that is not needed was removed. The ribbon is the only interface inside Revit; Claude and Codex connect through MCP as before.

- **Removed the Volta Assistant** (`Bimbridge.Assistant.exe`, the Assistant page, its policy file and tests). The installer deletes the old `bin\assistant` folder on upgrade. The `index.snapshot` and `ui.show` verbs stay: any MCP client can use them.
- **Removed BIMBRIDGE Studio** (the dockable panel and its Studio, Tools and Activity ribbon buttons). CAD → Revit now opens its window straight from the ribbon; agents and activity are in the Agents button.
- **Removed obsolete files:** release records and reports for 0.5–0.7 (still in the git history), the pyRevit comparison script, and unused icons.
- Fixed a broken link in `examples/README.md`.

## 2.1.0: BIMBRIDGE: Volta

First public release of Volta (2.0.0 was never published, so its changes ship here). Compiled offline for Revit 2022–2027 and AutoCAD; nothing new has run inside Revit or AutoCAD yet. See [docs/VOLTA.md](docs/VOLTA.md).

- **Volta Assistant, rebuilt:** it reads a live index of the open model (levels, sheets, views, families, panels and circuits, worksets, links; cached by revision), looks at the canvas through view captures with highlighted elements, selects and zooms to what it talks about, and keeps company and project rules in memory (rules it proposes arrive disabled).
- **Every request is a task:** steps, findings and changes are tracked; a checkpoint is created before the first write; tasks can be paused, resumed, cancelled, undone in one click, exported as a report, or queued to run tonight.
- **Seven discipline flows:** `/audit`, `/lights`, `/panel`, `/cad`, `/qc`, `/sheets`, `/health`.
- **New interface with six screens:** Chat (step cards, inline images, clickable element ids, branch/edit/regenerate, @Selection, @View, attachments, drag and drop, dictation, command palette), Review (apply or discard each change with counts), Tasks, Findings (filter, show, fix, fix all like this), Library (conversations, flows, memory) and Settings (providers, spend, text size, reduced motion, notifications, keyboard help, diagnostics). First-run welcome.
- **New verbs:** `index.snapshot` and `ui.show`.
- **Brand:** BIMBRIDGE: Volta across the add-in, Studio, extension and repository art.

### Included from 2.0.0 (unreleased)

- **One new MCP tool, `volta`,** with verbs for print-scale visual QC, electrical wiring and panels, CAD analysis (effective block names, alignment with residuals, circuits from lines, revision compare), family creation and library indexing, project transfer and diff, sheet layout, automatic dimensions, host sections and legends, caches and batches, named selections, versioned reviewed recipes, verified execution states, dialog handling by policy, checkpoints, AutoCAD reads, standards profiles in YAML and 3D QC with clash views. Writes only with `apply=true`.
- **Separate channels for Revit and AutoCAD** (`BIMBRIDGE.Revit.<PID>`, `BIMBRIDGE.AutoCAD.<PID>`) with announced capabilities; AutoCAD is no longer rejected as "not Revit".
- **Assistant inside Revit:** Studio › Assistant with Claude (company-managed API key) or ChatGPT (the person's own sign-in through Codex), modes, separate edit/delete/sync/publish permissions, conversations per provider and model, corporate policy with spend limits. Runs in its own process.
- **Claude Desktop extension** (`bimbridge-volta.mcpb`).
- Includes 1.2.1 (no warning dialogs while the AI builds families).

## 1.2.1: no warning dialogs while the AI builds families

- Revit no longer stops BIMBRIDGE work with warning dialogs such as "Highlighted lines overlap. Lines may not form closed loops." While BIMBRIDGE work runs, warnings from transactions without BIMBRIDGE's failure log (family documents, `exec tx=none`, EditFamily/LoadFamily) are deleted and returned in the response as `warnings_silenced`. Errors are never silenced. Outside BIMBRIDGE work Revit behaves as before.
- `block_to_family` merges collinear overlapping segments and drops repeated arcs and circles before drawing, so the symbol does not create overlapping lines in the first place.

## 1.2.0: BIMBRIDGE Studio and a branded ribbon

Compiled offline for Revit 2022–2027; nothing new has run inside Revit yet.

- **BIMBRIDGE Studio:** a dockable pane inside Revit (right side by default; it can float or move to another monitor). Home shows the state, an animated flow of every request (agents → bridge → C# / Rust / Python → Revit), figures, agents and quick actions. Tools lists all typed operations by category with search and a ready request to copy. Queue shows the expected impact (new, modified, deleted) and opens the review. CAD → Revit explains the four steps and opens the transfer window. Activity shows recent operations by agent, success, average time and Power Engine figures. Studio reads memory state only and runs Revit actions through one ExternalEvent.
- **Branded ribbon:** one BIMBRIDGE tab with five panels (BIMBRIDGE, Live, Actions, Model, System) and one icon language: black tiles with a colored glyph, the isometric brand mark as the Studio launcher. The launcher dot shows the state: green ready, red something waits for you, amber paused, grey no AI. Queue and Authorize show count badges; Update from ZIP moved to the System slide-out.
- **English everywhere:** help rewritten for the new ribbon; AgentHost commands and options now have English names (`--output`, `--model`, `--pipe`, `update-package`, `generate-key`, `kernel-bench`…). The old Spanish names stay accepted as aliases.

## 1.1.1: update from the ribbon while Revit is open

- Installer: updating with Revit 2025+ open no longer fails. Revit 2025–2027 run on .NET 8, which locks loaded add-in DLLs against both replacing and renaming (the old rename-aside only worked on Revit 2022–2024). A busy add-in folder is now never touched: the new version goes to a side folder (`Bimbridge.<version>`) and only the `Bimbridge.addin` manifest is pointed at it; Revit loads it on the next start, and the next install moves back to `Bimbridge\` and removes old side folders. Same for the AutoCAD bundle (`Contents.<version>`).
- Rollback only rewrites files that differ from the backup, so an untouched DLL that Revit holds no longer makes the rollback fail ("could not go back to the backup").

## 1.1.0: AutoCAD → Revit

Compiled offline for Revit 2022–2027 and AutoCAD 2022–2027; nothing new has run inside Revit or AutoCAD yet.

- **AutoCAD add-in** (`Bimbridge.AcadAddin`, autoloader bundle): its own pipe (host `acad`) on the same bridge; read layers, blocks, entities, scales, layouts, styles and xrefs; visible dynamic-block geometry as symbols; typed writes with preview (insert, attributes, dynamic properties, layers, move, erase, scales); C# against the AutoCAD API (query rolls back, run commits); WBLOCK with a report of what was left out. Pause is shared with Revit.
- **`acad` MCP tool:** AutoCAD commands plus `to_revit` (marked blocks → Revit preview + plan_id) and `to_family` (one block → family plan symbol preview, `apply=true` to write).
- **CAD → Revit in Revit:** `chk cad_symbols`, `xfer`, `xfer_units`, `xfer_diff`; saved symbol maps in `%APPDATA%\Bimbridge\maps`; alignment by point pairs or link transform; doc `import_cad` with retries and a reproducible record (R1); doc `block_to_family` (symbolic lines Coarse only, model forms Medium/Fine, replaces only its own subcategory).
- **Groups, legends and delivery:** plan `group_edit` with bisect diagnosis (R2), `legend_create`, `legend_component`; checks `group_diagnose`, `legend_plan`, `sheet_print`, `overrides`, `pdf`, `delivery`, `test_begin`/`test_end` (test mode refuses sync), `library`.
- **Receipts (R3):** every exec answer carries a plain receipt: rolled back complete/partial/no, whether a retry is safe, per document.
- **Unified ribbon:** Revit gets a "CAD → Revit" panel and window; AutoCAD gets the same tab look, icons and control center (Status, Activity, Help); new drawn icons for CAD → Revit, block → family and sheet QC.
- **Installer:** detects Claude Desktop (classic and Store) and registers the bridge there (the old installer only offered Codex when only Claude Desktop was present); detects AutoCAD and installs the bundle; both are backed up and restored like the other units. Flags `/claude-desktop`, `/autocad`.

## 1.0.0: coverage (pyRevit and Horizun parity)

Compiled for Revit 2022–2027 and validated offline; nothing new has run inside Revit (1.0 ships without a native campaign, by the owner's decision).

- **Block 2 typed operations (80 in total):** `material_create`, `type_duplicate`, `assembly_create`, `parts_create`, `curtain_grid_add`, `wall_sweep_create`, `floor_from_room`, `toposolid_create` (2024+), `text_replace`, `sheet_layout`, `units_set`, `line_style_create`, `mep_route` (orthogonal pipe/duct run with elbows), `place_grid` (sprinklers and fixtures on a grid inside rooms), `rebar_create`, `steel_connection`; `mep_connect` adds tees.
- **More document verbs:** `open_ifc` (IFC → BIM with Revit's importer, then `copy_from_doc`), `link_pointcloud`, `family_create` (RFA from a template with extrusions, optional load).
- **More read checks:** `similar` (select similar), `clash_resolve` (shortest separating move as a ready plan op).
- Not in 1.0: Excel and Power BI (deferred by the owner), wall split (no public API), phase creation (no public API; assign phases with `set_param`), ACC/cloud publishing (publishing stays denied by the permission model).
- **Typed plan operations (block 1):** `workset_create`, `view_template_create`, `view_filter_create` (rule + optional color/hide on views or templates), `revision_create`, `purge` (Revit 2024+), `color_by_param`, `shared_param_bind`, `sheet_duplicate` (2023+), `viewport_align`, `structural_create` (beam, brace, column, footing), `railing_create`, `roof_create`, `cable_tray_create`, `mep_connect` (elbow or direct connection), `copy_from_doc`. Each creation is re-read after commit like the 0.9.1 modeling operations.
- **Document verbs:** `dwg`, `nwc`, `fbx`, `image` exports verified on disk; collaboration `enable_worksharing`, `relinquish`, `reload_latest`, `link_reload`, `link_unload`.
- **Read checks:** `ownership` (checkout status, owner, last changed by), `lighting_calc` (lumen-method lux per room with optional target), `quantities`, `model_diff` (against another open document), `cad_lines` (DWG lines per layer for CAD → BIM).
- Coverage catalog: 17 F-entries moved from dynamic C# or missing to typed, plus new entries for the lighting study, sheet duplicate, viewport align and copy between documents.

## 0.9.7 experimental

- Updater (patch for 0.9.6): the update now installs immediately and loads on the next Revit start, as the Update button promises. It no longer waits for every Revit process to exit, which never finished when a windowless Revit stayed alive.

## 0.9.6 experimental

- Installer: fixed the endless "file in use" dialog at the end of an update. The installer no longer tries to recycle itself when it runs from Downloads or Desktop.

## 0.9.5 experimental

- feat(ui): **Copy selection ID** ribbon button. Select elements in Revit, press it and paste into Claude or Codex: the text names the document, the categories and the ids, and gives a `$sel-xxxxxxxxxxxx` reference that every BIMBRIDGE command accepts (queries, plans, geo, audits, tools) from any conversation while Revit is open. An expired reference tells the AI to ask you to copy it again.
- feat(ui): brand palette red, black and white (black actions, red mark and destructive actions, neutral grays); the product is shown as just "BIMBRIDGE" in Revit, the installer and the MCP server.
- feat(ui): "Authorize tasks" shows how many requests are waiting; the duplicate "Block C# injection" ribbon button is removed (the control stays in Settings, with confirmation).
- chore(i18n)!: **everything is now English** — MCP commands and arguments, operation names and keys, enum values, statuses, response keys (`status`, `data`, `warning`), guides, errors, persisted keys and data folders (`tasks\`, `recipes\`, `operations\`…).
  - **Spanish input is still accepted until 0.9.5** (one version, `LegacyAliases`): old commands, argument names and enum values are read as their English equivalents. Outputs are English only. User values (parameter values, names, text) are never translated: `set value=Sí` writes `Sí`.
  - Data written by 0.9.3/0.9.4 stays readable in place (journals, tasks, receipts, Copy/Monitor baselines, grants, manifests, config.json); the installer moves the old folders to the English names. Hash-chained audit records are never rewritten and retries of keys recorded before the update are recognized as the same operation.
  - Recipes renamed: `etiquetar_luces` → `tag_lights`, `parametro_por_lote` → `batch_parameter`, `qc_manifiesto` → `qc_manifest`, `montaje_soportes` → `mount_supports`, `exportar_laminas` → `export_sheets`. The old names and the old `args.*` input names of these installed recipes (`vista`, `parametro`, `valor`, `guardar=si`…) are accepted until 0.9.5.
  - Scripting API renamed: `Receta` → `Recipe`, `PoliticaTx.PorUnidad/Ninguna/Lectura` → `TxPolicy.PerUnit/None/ReadOnly`, `Unidad` → `Unit`, `Verificacion` → `Verification`, `ctx.Omitir` → `ctx.Skip`, `ctx.Artefacto` → `ctx.Artifact`, `ctx.Excepcion` → `ctx.Exception`, `OmitirUnidad` → `SkipUnit`, overrides `Ejecutar/Preparar/Unidades/Verificar/Postcondicion` → `Run/Prepare/Units/Verify/Postcondition`, `Bim.Montaje` → `Bim.Mounting`, `Bim.Grupos` → `Bim.Groups`, `Bim.Vistas` → `Bim.Views`, `Bim.Manifiesto` → `Bim.Manifest`. Setup rewrites saved scripts and recipes in the migrated `recipes\` and `scripts\` folders.
  - Installer switches are English (`/update`, `/uninstall`, `/replace`, `/removedata`, `/restore[=folder]`, `/levels=`, `/diagnostics`, `/allow-older`, `/apply-pending`); the old `/actualizar`, `/desinstalar`, `/reemplazar`, `/borrardatos`, `/restaurar`, `/niveles=`, `/diagnostico`, `/permitir-anterior`, `/aplicar-pendiente` still work until 0.9.5.
  - Delivery confirmations take `origin=user:…` (`usuario:…` still accepted). Geo `against=techos` keeps meaning roofs; use `roofs` or `ceilings`.
  - **What still breaks:** C# code sent inline by an agent (`code=`, `exec`) or loaded with `file=` from a folder the installer did not migrate must use the English scripting API. **Finish or cancel paused tasks before updating**: their saved recipe copy is bound to a hash and is not rewritten. **Finish in-flight AgentHost plans before updating** (alpha): `plan.json`/`model.json` written by 0.9.4 are not migrated.

## 0.9.4 experimental

- chore(rename)!: the product, projects, namespaces, MCP server (`bimbridge`), environment variables (`BIMBRIDGE_*`) and data folders (`%LOCALAPPDATA%\Bimbridge`, `%APPDATA%\Bimbridge`) now use the BIMBRIDGE name. Environment variables also have English names: `BIMBRIDGE_PROFILE`, `BIMBRIDGE_AGENT`, `BIMBRIDGE_CONVERSATION`, `BIMBRIDGE_MODEL`, `BIMBRIDGE_REVIT_NATIVE`, `BIMBRIDGE_UPDATE_KEY` and the AgentHost test hooks `BIMBRIDGE_AH_FAULT`, `_FAULT_MODE`, `_FAULT_MARK`, `_DELAY`, `_LEASE_MS`, `_EVIDENCE`.
  - **Updating a 0.9.x install is a one-time manual step:** close Revit and double-click `Bimbridge.Setup.exe`. The ribbon Update button and update ZIPs of 0.9.x cannot find the renamed installer.
  - **Before updating, finish or cancel paused tasks** (`tarea`): their saved recipe copy is bound to a hash and is not rewritten.
  - Setup moves data, configuration, the grant key, the Codex section, user-level environment variables and the Claude Code registration (with its env block) to the new names, and updates namespaces in saved scripts and recipes (`recetas\`, `scripts\`). The old add-in and bridge are removed only after the new install succeeds. If the old bridge is still in use, restart open Claude/Codex conversations.
  - Claude Code permission rules written for the previous MCP tool prefix must be re-created for `mcp__bimbridge__*`. Revit keyboard shortcuts and Quick Access Toolbar buttons for the add-in must be assigned again.
  - The protocol compatibility tool (`tools/aceptacion/compat-protocolo2`) was removed: bridges before and after the rename use different pipe names.
- feat(ui): redesigned installer and add-in windows on a shared design system (`Theme.cs`): calm surfaces, white header with brand mark, selectable option cards, consistent buttons with press feedback and keyboard focus rings, recolorable notices, stats, segmented filters and disclosures. Status and Queue windows answer the main question at a glance and keep details one click away (auto-opened only when something needs attention). Ribbon buttons animate briefly only when their state changes (5 frames / 180 ms, never looping). New Settings window (pause, apply mode, dynamic C# with a single confirmation shared with the ribbon, motion: automatic/reduced). All motion respects Windows "reduce animations" and the new setting. No engine or permission semantics changed; on the uninstall screen Enter now cancels.
- perf(geometry): merge duplicate points as the Rust grid finds them, avoiding temporary neighbor lists.
- feat(diagnostics): `plan timing=true` and `commit timing=true` report the Revit dispatch breakdown (monotonic queue wait, Revit thread time, `ExternalEvent.Raise` result, visits before start) and the commit phases (load, write intent, apply/verify, finish), plus bridge IPC time. `revit_ocupado` responses from the add-in always include the dispatch data (the bridge's own read timeout does not). `revit_ms` keeps its previous boundary. Execution policy is unchanged.
- fix(tasks): `tarea cancelar/anotar/reconciliar/olvidar` refuse with `documento_ocupado` when another Revit holds the task lease instead of reporting success while that Revit keeps writing; save-as and persist evidence no longer rewrite tasks held elsewhere.
- fix(tasks): a runner that lost its lease no longer overwrites the new owner's `tarea.json`; the final checkpoint now happens before the lease is released.
- fix(power-engine): the worker memory limit is enforced while the job runs (Windows has no RLIMIT_AS), and a lifetime peak over the limit always restarts the worker so the next job is not discarded.

## 0.9.3 experimental

- Added Revit 2027 build and installer support with .NET 10.
- Closed the 39 parity checks under the offline validation criteria.
- Improved lighting placement, linked geometry, annotations, view and connector checks, print sets, and PDF and workbook handling.
- Added the illustrated bilingual repository landing and documented the Windows installer and update ZIP.

## Unreleased — 0.9.1 functional coverage candidate (0.9.0+commit)
Branch `feat/revit-functional-coverage-0.9.1`. Status and decisions D54–D66 in [DELIVERY_STATUS](docs/0.9.1/DELIVERY_STATUS.md). No native campaign yet: nothing is NATIVE_VERIFIED.
- fix(audit) AUD-01/01B: batch-aware head recovery, durable claims, tail repair into fragments; crash-point tests for batches of 1–64.
- fix(query) AUD-02/03: snapshot revalidation after LiveRev; incremental projection within budget.
- fix(agenthost) AUD-04 #28: deterministic reproduction; crash injection separated from lease expiry.
- fix(scripting) AUD-05: ref-counted compile gates, exact entry limit, per-agent accounting.
- feat(coverage): offline Revit API inventory 2022–2026 and capability catalog F01–F37 with registry.
- feat(write): typed level/grid/wall/floor/ceiling/room/duct/pipe/circuit/schedule creation with offline validation and `verificacion_creacion` (44 ops).
- feat(workflows) #23–#25: evidence-driven receipts, idempotent attempt keys, reconciliation, native capability descriptors, `check copy_monitor` (read-only preflight, manual handoff, verification), stable multi-Revit targeting, connection diagnostics.
- feat(export): `doc ifc` (transaction always rolled back) and `doc tabla_csv`.
- fix AUD-06…AUD-11: non-finite verification values, cross-process receipts with privileged evidence, Copy/Monitor dimensions and manual-handoff continuity, commit vs postconditions, durable tail-repair fragment, full link transforms.
- feat(inventory): every public RevitAPI/RevitAPIUI symbol with full signatures per version, deterministic gzip listings with SHA-256 traceability and version diffs.
- feat(coverage): immutable capability index, `check name=cobertura` paged discovery, offline benchmarks up to 10,000 entries; 223 capabilities; all 596 PostableCommands linked (189 UNKNOWN with recorded pending research, 48 NOT_APPLICABLE).
- feat(qa): `check name=model_health` (warnings, duplicates, required parameters, free MEP connectors, documentation).
- fix AUD-18…AUD-21: final job state decided before notification (`con_diferencias` survives to history); PDF-sourced batches carry an origin witness and the commit applies the content-derived idempotency key on the operation journal; Copy/Monitor preflight freezes the full objective and verification conflicts on change; delivery documents regenerated from source.
- perf: per-query type/target/data-class caches (`ElementFields.NameCache`), per-probe type and level caches in `model_health` and lighting audit, O(1) membership in duplicate detection (9x on a 20,000-element coincident cluster, offline); `WorkflowMetrics` with declared provenance; offline workflow benchmark harness. Measured offline only; no Revit run.
- ci: push-triggered runs only on `main`, per-PR concurrency cancellation, path-filtered worker suites (the Windows build still runs them).
- feat(ops): persistent operation history with filters, cancellation and safe-retry advice (`check name=historial`).

## Unreleased — consolidated engineering delivery (0.9.0+commit)
Branch `feat/power-engine-consolidation-0.9.0`. Decisions D45–D53 in [ARCHITECTURE_DECISIONS](docs/0.9.0/ARCHITECTURE_DECISIONS.md).
- fix(engine) #21: grant-key reads tolerate transient Windows sharing violations within a bounded window; other I/O errors fail closed without the secret; key creation errors are typed.
- fix(engine) #1: the idle threshold no longer closes sessions with in-flight requests; idle and broken connections are still cleaned up (reason `inactividad`).
- perf(query) #2: full paginated reads materialize once; later pages are served from a revision-bound snapshot via `cursor=` (session- and document-bound, TTL, stale cursors rejected).
- fix(engine) #7: background jobs are explicitly supervised (`JobStore.Run` returns void); CS4014 is a build error.
- feat(agents) #3/#4: with `identidad_obligatoria=true` an unnamed session may only send hello, ping and the registration (`ctx agente=…`); reads and writes require a named agent; duplicate aliases rejected; `ctx desregistrar=true`; legacy mode marks anonymous operations; correlation ids (agent_id, session_id, request_id, trace_id, job_id, transaction_id) on every journal line.
- fix(engine): session ids are unique per session instance (64-bit random suffix, never reissued), so request ids cannot repeat after a reconnect with the same pid.
- fix(query): snapshot memory budget in estimated bytes over a compact projection (64 MB global, 32 MB per document, 4 per session, 5 min TTL); oversized results and evicted cursors are reported to the agent, never dropped silently. The figure is an estimate, not a heap measurement.
- fix(audit) #27: cross-process group commit for the audit journal. Root cause confirmed from the failing Windows run: one of eight writers exhausted the 10 s lock wait. Pending entries are written in one append, one fsync and one head update, and each writer is confirmed only after persistence. The 10 s limit is unchanged. Local measurement (same harness): 8×50 appends 21.7 s → 9.3 s, lock-wait p95 1.3–1.8 s → 0.14–0.26 s; 8×1500 438.8 s → 274.9 s.
- test(concurrency) #27: the eight-process audit test supervises children with a single deadline, bounded stream reads, tree kill and disposal, verifies the chain even when a child fails, and checks exactly 50 lines per process; deterministic group-commit fault tests added.

## Unreleased — repository foundation
- Adopt GPL-3.0-only for original code.
- Document the existing architecture, contribution process and repository provenance.
- Add offline CI, dependency updates and manually requested draft releases.
- Keep product version 0.9.0 and native acceptance pending.

Earlier development: [0.9.0 changelog](docs/0.9.0/CHANGELOG.md) and versioned documents under `docs/`.
