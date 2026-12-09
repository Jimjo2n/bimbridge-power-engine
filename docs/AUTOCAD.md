# BIMBRIDGE 1.1: AutoCAD → Revit

Status: compiled offline (AutoCAD 2022–2027, Revit 2022–2027). Not yet run inside AutoCAD or Revit.

## Pieces

| Piece | Where | What it does |
|---|---|---|
| `Bimbridge.AcadAddin` | `%APPDATA%\Autodesk\ApplicationPlugins\Bimbridge.bundle` | Pipe `Bimbridge.acad.<user>.<pid>`, instance file with `host: acad`, BIMBRIDGE ribbon tab and control center |
| `acad` MCP tool | bridge | AutoCAD commands and the CAD → Revit orchestration |
| Revit checks / doc actions | Revit add-in | `chk xfer*`, `chk cad_symbols`, doc `import_cad`, doc `block_to_family` |

The bridge keeps two connections: Revit (default) and AutoCAD (`host=acad`). Each only ever picks instances of its own program.
Pause (`paused.on` in `%LOCALAPPDATA%\Bimbridge`) is shared: one click stops the AI in both.

## Flow

1. In AutoCAD, select blocks and press **Send to Revit** (`BIMBRIDGE_MARCAR`). Handles are saved per drawing.
2. The AI calls `acad "to_revit map=lighting view=\"L2 RCP\""`. The bridge reads the marked blocks (visible geometry, attributes,
   dynamic state, units) and calls Revit `chk xfer`, then `plan`. Answer: preview (counts, unmapped blocks, units check, alignment) and `plan_id`.
3. The person approves; `commit plan_id=…` applies it as one Undo. `chk xfer_diff` verifies afterwards.

Block → family symbol: `acad "to_family family=\"LT-06\" insertion=visible_center"` returns real size, printed size at the view scale,
insertion shift and warnings. `apply=true` writes symbolic lines in the `BIMBRIDGE Symbol` subcategory (Coarse only), sets the
family's model forms to Medium/Fine, saves (only inside an authorized library from `%APPDATA%\Bimbridge\libraries.json`) and loads it.
Updating replaces only that subcategory's curves.

## Maps

`%APPDATA%\Bimbridge\maps\<name>.json`:

```json
{"rules":[
  {"block":"LUM-*","layer":"E-LITE*","to":"family","type":"LTG_DOWNLIGHT: G","level":"LEVEL 02","mounting":"ceiling","tag":true,"params":{"Mark":"{TYPE}"}},
  {"block":"*DETAIL*","to":"detail_group"},
  {"block":"*","to":"skip"}]}
```

## Not covered yet

Revit → AutoCAD (not required for 1.1), elevation symbols in families, block texts (use family labels), AutoCAD LT (no .NET).
