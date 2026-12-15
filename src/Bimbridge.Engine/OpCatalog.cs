// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Bimbridge.Protocol;

namespace Bimbridge.Engine
{
    /// <summary>
    /// Catalog of write operations (plan). A single source for validation, for the guide the AI reads
    /// (guide tema=escritura) and for the names the operator sees in the Queue. Each operation covers API calls
    /// that the 60 pyRevit "modify" scripts on the test machine actually used (counts from the 10/15/2026 analysis).
    /// </summary>
    public static class OpCatalog
    {
        public sealed class Info
        {
            public string Kind;
            public string Name;        // how it is shown in the Queue
            public bool NeedsIds;
            public bool Creates;
            public string[] Required;
            public string[] Optional;
            public string Help;          // one line for the guide
            public string Example;       // example JSON
        }

        public static readonly List<Info> All = new List<Info>
        {
            I("set_param", "Parameter", true, false, new[] { "name", "value" }, new string[0],
              "instance parameter (or view/sheet parameter). value: number in internal units, text with units (\"9' - 3\\\"\", \"2820 mm\"), true/false, or a name for parameters that point to an element (level, phase, scope box, template).",
              "{\"op\":\"set_param\",\"ids\":\"$untagged\",\"name\":\"Comments\",\"value\":\"REVIEW\"}"),
            I("set_values", "Values per element", false, false, new[] { "name", "values" }, new string[0],
              "a different value per element: values {\"id\": value}. name: parameter, or elev / ws / type.",
              "{\"op\":\"set_values\",\"name\":\"Mark\",\"values\":{\"17855001\":\"L-01\",\"17855002\":\"L-02\"}}"),
            I("change_type", "Type", true, false, new[] { "type" }, new string[0],
              "change type: \"Family: Type\" (also tags, groups and viewports).", "{\"op\":\"change_type\",\"ids\":\"1,2\",\"type\":\"LTG_STRIP LIGHT: L5\"}"),
            I("set_elevation", "Height", true, false, new string[0], new[] { "ft", "value" },
              "Elevation from Level: ft (feet) or value with units (\"9' - 3\\\"\", \"2820 mm\").", "{\"op\":\"set_elevation\",\"ids\":\"$l5\",\"value\":\"10' - 9\\\"\"}"),
            I("set_workset", "Workset", true, false, new[] { "ws" }, new string[0], "move to another workset by name.", "{\"op\":\"set_workset\",\"ids\":\"$l5\",\"ws\":\"LIGHTING - DIST\"}"),
            I("delete", "Delete", true, false, new string[0], new string[0], "delete the listed elements (Revit also deletes their dependents, e.g. their tags).", "{\"op\":\"delete\",\"ids\":\"$duplicados\"}"),
            I("set_type_param", "Type parameter", false, false, new[] { "name", "value" }, new[] { "type", "ids" },
              "TYPE parameter (affects all its instances): type \"Family: Type\" or instance ids.", "{\"op\":\"set_type_param\",\"type\":\"LTG_STRIP LIGHT: L5\",\"name\":\"Description\",\"value\":\"...\"}"),
            I("set_level", "Level", true, false, new[] { "level" }, new[] { "keep" },
              "change the assigned level. keep=position (default: adjusts the offset so it does not move) or offset (moves with the level).",
              "{\"op\":\"set_level\",\"ids\":\"$nivel_distinto\",\"level\":\"LEVEL 02\"}"),
            I("snap_to_surface", "Snap to slab", true, false, new string[0], new[] { "side", "clearance", "against", "points", "max", "links" },
              "uses the geometry to compute the height so the top face touches the bottom face of what is above (side=down: base on the floor). On a slope the nearest corner rules: it never ends up embedded. clearance (default 0), points 1/5/9 (9), against (slabs, beams, ramps, stairs, ceilings).",
              "{\"op\":\"snap_to_surface\",\"ids\":\"$flotando\",\"clearance\":\"0\"}"),
            I("move", "Move", true, false, new string[0], new[] { "dx", "dy", "dz", "to" },
              "move: dx, dy, dz (lengths) or absolute to [x,y,z] (a single element).", "{\"op\":\"move\",\"ids\":\"123\",\"dx\":\"6 in\"}"),
            I("rotate", "Rotate", true, false, new[] { "deg" }, new[] { "center" },
              "rotate in plan by deg degrees (counterclockwise). center=propio (default, each one about its own point) or [x,y].", "{\"op\":\"rotate\",\"ids\":\"$l5\",\"deg\":90}"),
            I("mirror", "Mirror", true, false, new[] { "axis" }, new[] { "copy" },
              "mirror about the axis [[x1,y1],[x2,y2]] in plan; copy=true keeps the original.", "{\"op\":\"mirror\",\"ids\":\"123\",\"axis\":[[0,0],[0,10]],\"copy\":true}"),
            I("copy", "Copy", true, true, new string[0], new[] { "dx", "dy", "dz", "level" },
              "copy with a dx/dy/dz offset, or to another level (level=\"LEVEL 03\": same plan position and same height above its level).",
              "{\"op\":\"copy\",\"ids\":\"$l5_type\",\"level\":\"LEVEL 06\"}"),
            I("place", "Place", false, true, new[] { "type", "level", "points" }, new[] { "elev", "mounting", "clearance", "against", "rot", "ws", "params", "origin", "host", "source_items" },
              "place a family: points [[x,y],…] in feet, elev (offset above the level) or mounting=slab (top face at the bottom face of what is above), rot degrees, ws, params {name: value}. Max. 500 points. origin: token set by source workflows (PDF); do not write it by hand: it makes the commit idempotent per batch.",
              "{\"op\":\"place\",\"type\":\"LTG_DOWNLIGHT-SURFACE - ROUND: G\",\"level\":\"LEVEL 09\",\"points\":[[10.5,22]],\"mounting\":\"slab\",\"ws\":\"LIGHTING - DIST\"}"),
            I("tag", "Tag", true, true, new[] { "view" }, new[] { "tag_type", "leader", "orientation", "offset", "style" },
              "one tag per element in the view (skips those already tagged there). Copies the offset and leader of existing tags of the same type in that view; if there are none, offset [dx,dy] in paper inches.",
              "{\"op\":\"tag\",\"ids\":\"$untagged\",\"view\":17732282}"),
            I("tag_move", "Move tag", true, false, new string[0], new[] { "head", "dx", "dy", "dxp", "dyp", "leader", "end", "elbow", "orientation" },
              "move tag heads: absolute head [x,y], dx/dy (feet) or dxp/dyp (paper inches); leader true/false; end/elbow [x,y]; orientation horizontal|vertical.",
              "{\"op\":\"tag_move\",\"ids\":\"$tags_l5\",\"dxp\":0.25}"),
            I("group_create", "Create group", true, true, new string[0], new[] { "name" },
              "group elements into a model group (optional group type name).", "{\"op\":\"group_create\",\"ids\":\"$unit_a\",\"name\":\"UNIT A - LIGHTING\"}"),
            I("ungroup", "Ungroup", true, false, new string[0], new string[0], "ungroup groups (the members are left loose).", "{\"op\":\"ungroup\",\"ids\":\"555\"}"),
            I("group_place", "Place group", false, true, new[] { "type", "points" }, new[] { "level", "rot", "ws", "prototype", "reuse" },
              "place copies of a group type (name or @n of a group_create in the same plan) at points [[x,y,z]].",
              "{\"op\":\"group_place\",\"type\":\"UNIT A - LIGHTING\",\"points\":[[100,40,30]]}"),
            I("group_variant", "Create fixture variant of a group", true, true, new[] { "name", "rules" }, Array.Empty<string>(),
              "rebuilds a model group with explicit substitutions by family and type. Checks the position, host and orientation of each member before consolidating.",
              "{\"op\":\"group_variant\",\"ids\":[555],\"name\":\"UNIT A - DOWNLIGHTS\",\"rules\":{\"Old: Round\":\"New: Round\",\"Old: Square\":\"New: Square\"}}"),
            I("view_create", "Create view", false, true, new[] { "type" }, new[] { "level", "name", "template", "source", "option", "box", "view_type", "depth", "scale" },
              "type: plan | rcp | section | callout | 3d | duplicate | drafting (drafting view, optional scale). level (plan/rcp), origin (view to duplicate or callout parent), option duplicate|with_detailing|dependent. box [[x0,y0,z0],[x1,y1,z1]]: section = cut line from (x0,y0) to (x1,y1) between z0 and z1, looking to the left of the line, depth (6' by default); callout = rectangle in plan; 3d = section box.",
              "{\"op\":\"view_create\",\"type\":\"rcp\",\"level\":\"LEVEL 09\",\"name\":\"LEVEL 09 - NON-UNIT LIGHTING\",\"template\":\"10-PRECONSTRUCTION\"}"),
            I("view_set", "Configure view", true, false, new string[0], new[] { "template", "range", "scale", "detail", "name", "crop", "scope_box", "section_box" },
              "template (name or \"none\"), range {top,cut,bottom,depth: [\"LEVEL\", offset]}, scale (96 = 1/8\"), detail fine|medium|coarse, name, crop true/false, scope_box, section_box (3D). View ids or @n.",
              "{\"op\":\"view_set\",\"ids\":\"@1\",\"range\":{\"top\":[\"LEVEL 10\",5],\"cut\":[\"LEVEL 09\",0]}}"),
            I("view_hide", "Hide in view", false, false, new[] { "view" }, new[] { "ids", "cats", "hide" },
              "hide (or show with hide=false) elements or categories in a view.", "{\"op\":\"view_hide\",\"view\":123,\"cats\":\"LightingDevices\"}"),
            I("view_override", "Graphics in view", false, false, new[] { "view" }, new[] { "ids", "cats", "color", "halftone", "transparency", "line_weight", "reset" },
              "override graphics of elements or categories: color #RRGGBB, halftone (halftone), transparency 0-100, line_weight (line weight) 1-16; reset=true removes them.",
              "{\"op\":\"view_override\",\"view\":123,\"ids\":\"$flotando\",\"color\":\"#D27300\"}"),
            I("sheet_create", "Create sheet", false, true, new[] { "number", "name" }, new[] { "titleblock" },
              "create a sheet with number, name and titleblock \"Family: Type\" (the model's first one by default).", "{\"op\":\"sheet_create\",\"number\":\"10E.09.NUL\",\"name\":\"LEVEL 09 - NON-UNIT LIGHTING\",\"titleblock\":\"BIMBRIDGE_TITLEBLOCK: 30x42\"}"),
            I("sheet_place", "Place view on sheet", false, true, new[] { "sheet", "view" }, new[] { "point", "viewport_type" },
              "put a view on a sheet (sheet/view: id, number/name or @n). Centered on the titleblock by default. Checks that the view is not already on another sheet.",
              "{\"op\":\"sheet_place\",\"sheet\":\"@2\",\"view\":\"@1\",\"viewport_type\":\"No Title\"}"),
            I("sheet_set", "Sheet set", false, true, new[] { "name", "sheets" }, new[] { "replace", "pdf_preset" },
              "save a sheet set (ViewSheetSet) with those sheets (number, name or id; no @n). The PDF export uses the saved order and an optional pdf_preset (paper, color, zoom, combine, raster, hide unreferenced tags).",
              "{\"op\":\"sheet_set\",\"name\":\"NON-UNIT LIGHTING\",\"sheets\":[\"10E.01.NUL\",\"10E.02.NUL\"]}"),
            I("text_note", "Text note", false, true, new[] { "view", "point" }, new[] { "text", "type", "bold", "underline", "fixture", "code_param", "height_param", "subtract_type_param" }, "static note or callout bound to a lighting fixture with code and height.",
              "{\"op\":\"text_note\",\"view\":123,\"point\":[10,20],\"text\":\"DOUBLE HIGH AREA\"}"),
            I("text_note_refresh", "Regenerate fixture callouts", true, true, Array.Empty<string>(), Array.Empty<string>(),
              "updates the selected managed callouts after re-reading their fixture; keeps the location relative to the origin.",
              "{\"op\":\"text_note_refresh\",\"ids\":[123]}"),
            I("annotation_rebind", "Repair annotation reference", true, true, Array.Empty<string>(), new[] { "target", "stable_refs" },
              "recreates the chosen tag or dimension in its view; target is the ID of a tag's new element. A dimension requires the complete ordered list of stable_refs.",
              "{\"op\":\"annotation_rebind\",\"ids\":[101],\"target\":202}"),
            I("filled_region", "Filled region", false, true, new[] { "view", "points" }, new[] { "type" }, "filled region (polygon [[x,y],…]) in a view.",
              "{\"op\":\"filled_region\",\"view\":123,\"type\":\"Hatch - Double Height\",\"points\":[[0,0],[20,0],[20,10],[0,10]]}"),
            // 0.8.0 (Package C): general 2D drawing. VIEW coordinates in feet (plan: model x,y; section/elevation: right/up).
            I("detail_line", "Detail lines", false, true, new[] { "view", "points" }, new[] { "closed", "style" },
              "polyline of detail lines [[x,y],…] (2–2000 vertices); closed=true closes it; style = line style (subcategory of Lines).",
              "{\"op\":\"detail_line\",\"view\":\"@1\",\"points\":[[0,0],[10,0],[10,5]],\"style\":\"Lines - Magenta\"}"),
            I("detail_arc", "Detail arc", false, true, new[] { "view", "center", "radius", "start", "end" }, new[] { "style" },
              "detail arc: center [x,y], radius (feet or with units), start/end in degrees (counterclockwise, sweep < 360).",
              "{\"op\":\"detail_arc\",\"view\":123,\"center\":[5,5],\"radius\":\"6 in\",\"start\":0,\"end\":180}"),
            I("detail_rect", "Detail rectangle", false, true, new[] { "view", "corners" }, new[] { "style" },
              "rectangle of detail lines from two opposite corners [[x0,y0],[x1,y1]].",
              "{\"op\":\"detail_rect\",\"view\":123,\"corners\":[[0,0],[4,2]]}"),
            I("detail_polygon", "Detail polygon", false, true, new[] { "view", "center", "radius", "sides" }, new[] { "rot", "style" },
              "closed regular polygon (simple symbols): center, radius, sides 3–64, rot in degrees.",
              "{\"op\":\"detail_polygon\",\"view\":123,\"center\":[2,2],\"radius\":0.5,\"sides\":6}"),
            I("detail_component", "Detail component", false, true, new[] { "view", "type", "point" }, new[] { "rot" },
              "place a detail component or symbol \"Family: Type\" (loaded) at a point of the view, rot in degrees.",
              "{\"op\":\"detail_component\",\"view\":\"@1\",\"type\":\"Panel: 42 CKT\",\"point\":[3,12]}"),
            I("dimension", "Dimension", false, true, new[] { "view", "refs", "line" }, new[] { "type" },
              "linear dimension between 2+ existing parallel detail lines (refs: ids), drawn along line [[x0,y0],[x1,y1]].",
              "{\"op\":\"dimension\",\"view\":123,\"refs\":\"171001,171002\",\"line\":[[0,-1],[10,-1]]}"),

            // ---- 0.9.1 (Block C/D): typed modeling with verification of what is created ----
            I("level_create", "Create level", false, true, new[] { "elev" }, new[] { "name", "plan_view", "rcp_view" },
              "level at the requested elevation (length with units). Unique name; plan_view / rcp_view true create its views.",
              "{\"op\":\"level_create\",\"elev\":\"12' - 0\\\"\",\"name\":\"LEVEL 02\",\"plan_view\":true}"),
            I("grid_create", "Create grid", false, true, new[] { "points" }, new[] { "name" },
              "straight grid from points[0] to points[1] (feet or with units). Unique name.",
              "{\"op\":\"grid_create\",\"points\":[[0,0],[0,60]],\"name\":\"A\"}"),
            I("wall_create", "Create walls", false, true, new[] { "points", "level" }, new[] { "type", "height", "top_level", "offset", "closed", "structural" },
              "one wall per segment of the points polyline (closed=true joins the last one to the first). height (10' by default) or top_level; offset (offset) above the level.",
              "{\"op\":\"wall_create\",\"points\":[[0,0],[30,0],[30,20]],\"level\":\"LEVEL 01\",\"type\":\"Basic Wall: Generic - 8\\\"\",\"height\":\"10'\"}"),
            I("floor_create", "Create floor", false, true, new[] { "points", "level" }, new[] { "type", "offset", "structural" },
              "floor with closed boundary points (without repeating the first one) on the level; offset (offset) above the level.",
              "{\"op\":\"floor_create\",\"points\":[[0,0],[30,0],[30,20],[0,20]],\"level\":\"LEVEL 01\"}"),
            I("ceiling_create", "Create ceiling", false, true, new[] { "points", "level" }, new[] { "type", "height" },
              "ceiling with closed boundary points at the requested height above the level (8' by default).",
              "{\"op\":\"ceiling_create\",\"points\":[[0,0],[30,0],[30,20],[0,20]],\"level\":\"LEVEL 01\",\"height\":\"9'\"}"),
            I("room_create", "Create room", false, true, new[] { "level", "point" }, new[] { "name", "number" },
              "room at point [x,y] of the level (must be inside a closed enclosure). Verification requires area > 0 (bounded).",
              "{\"op\":\"room_create\",\"level\":\"LEVEL 01\",\"point\":[15,10],\"name\":\"OFFICE\",\"number\":\"101\"}"),
            I("duct_create", "Create duct", false, true, new[] { "start", "end", "level", "system" }, new[] { "type", "width", "height", "diameter" },
              "straight duct from start [x,y,z] to end [x,y,z]; system = mechanical system type name; optional size.",
              "{\"op\":\"duct_create\",\"start\":[0,0,9],\"end\":[20,0,9],\"level\":\"LEVEL 01\",\"system\":\"Supply Air\",\"width\":\"12 in\",\"height\":\"8 in\"}"),
            I("pipe_create", "Create pipe", false, true, new[] { "start", "end", "level", "system" }, new[] { "type", "diameter" },
              "straight pipe from start [x,y,z] to end [x,y,z]; system = piping system type name; optional diameter.",
              "{\"op\":\"pipe_create\",\"start\":[0,0,9],\"end\":[20,0,9],\"level\":\"LEVEL 01\",\"system\":\"Domestic Cold Water\",\"diameter\":\"1 in\"}"),
            I("conduit_create", "Create conduit", false, true, new[] { "start", "end", "level", "type", "diameter" }, new[] { "ws" },
              "straight conduit from start [x,y,z] to end [x,y,z]; requires type, level and diameter. ws assigns the workset.",
              "{\"op\":\"conduit_create\",\"start\":[0,0,9],\"end\":[20,0,9],\"level\":\"LEVEL 01\",\"type\":\"EMT\",\"diameter\":\"1.25 in\"}"),
            I("conduit_route", "Create or replace a conduit run", false, true, new[] { "points", "level", "type", "diameter" }, new[] { "ws", "replace_ids", "start_terminal", "end_terminal" },
              "open run with straight segments and elbows between XYZ vertices. It can join free terminal connectors or replace the IDs of a run while keeping its ends and connections.",
              "{\"op\":\"conduit_route\",\"points\":[[0,0,9],[20,0,9],[20,10,9]],\"level\":\"LEVEL 01\",\"type\":\"EMT\",\"diameter\":\"1.25 in\"}"),
            I("circuit_create", "Create electrical circuit", true, true, new string[0], new[] { "panel" },
              "power circuit with the ids (devices with a free electrical connector and of the same system type). panel: name or id of the panel that feeds it. Verifies members and panel (BaseEquipment); does NOT verify voltage, poles or phases: if Revit rejects them, the plan is rolled back.",
              "{\"op\":\"circuit_create\",\"ids\":\"$receptacles_101\",\"panel\":\"LP-1\"}"),
            I("schedule_create", "Create schedule", false, true, new[] { "category", "fields" }, new[] { "name" },
              "schedule for the category (e.g. LightingFixtures) with the fields in order (names as Revit shows them). If a field does not exist in the category, the schedule is not created (the plan is rolled back) and the possible fields are listed.",
              "{\"op\":\"schedule_create\",\"category\":\"LightingFixtures\",\"fields\":[\"Level\",\"Type\",\"Count\"],\"name\":\"LIGHTING FIXTURE SCHEDULE\"}"),

            // ---- 1.0: project management, collaboration and coverage parity (pyRevit / Horizun) ----
            I("workset_create", "Create workset", false, true, new[] { "name" }, new string[0],
              "user workset with a unique name. Only in workshared models (doc enable_worksharing first).",
              "{\"op\":\"workset_create\",\"name\":\"LIGHTING - DIST\"}"),
            I("view_template_create", "Create view template", false, true, new[] { "view" }, new[] { "name" },
              "view template from an existing view (or @n). Configure it afterwards with view_set / view_hide / view_override on its id (@n).",
              "{\"op\":\"view_template_create\",\"view\":\"LEVEL 02 - NON-UNIT LIGHTING\",\"name\":\"10-PRECONSTRUCTION RCP\"}"),
            I("view_filter_create", "Create view filter", false, true, new[] { "name", "cats", "param", "rule" }, new[] { "value", "views", "color", "hide" },
              "rule-based filter: param <rule> value on the categories; rule = equals|not_equals|contains|begins|greater|less|has_value|no_value. views (optional) adds it to those views or templates with color or hide.",
              "{\"op\":\"view_filter_create\",\"name\":\"EMERGENCY\",\"cats\":[\"Lighting Fixtures\"],\"param\":\"Comments\",\"rule\":\"contains\",\"value\":\"EM\",\"views\":[\"LEVEL 02 - NON-UNIT LIGHTING\"],\"color\":\"#00FF00\"}"),
            I("revision_create", "Create revision", false, true, new[] { "description" }, new[] { "date", "issued_by", "issued_to" },
              "new revision (sequence at the end) with description and optional date/issued by/issued to.",
              "{\"op\":\"revision_create\",\"description\":\"Issued for Review\",\"date\":\"12/07/26\"}"),
            I("purge", "Purge unused", false, false, new string[0], new[] { "cats" },
              "deletes the elements Revit reports as unused (Revit 2024+), optionally only those categories. The diff lists every element before deleting.",
              "{\"op\":\"purge\",\"cats\":[\"Line Patterns\",\"Materials\"]}"),
            I("color_by_param", "Color by parameter", false, false, new[] { "view", "cats", "param" }, new[] { "palette" },
              "overrides each element of the categories visible in the view with one color per distinct value of the parameter (like pyRevit's color splasher). palette: list of #RRGGBB.",
              "{\"op\":\"color_by_param\",\"view\":\"LEVEL 02 - NON-UNIT LIGHTING\",\"cats\":[\"Lighting Fixtures\"],\"param\":\"Type Mark\"}"),
            I("shared_param_bind", "Bind shared parameter", false, true, new[] { "name", "data_type", "cats" }, new[] { "instance", "group" },
              "creates (or reuses) a shared parameter and binds it to the categories. data_type = text|integer|number|length|area|volume|angle|yesno. instance=true by default. group = definition group in the shared parameter file (BIMBRIDGE by default).",
              "{\"op\":\"shared_param_bind\",\"name\":\"CIRCUIT_ID\",\"data_type\":\"text\",\"cats\":[\"Lighting Fixtures\"]}"),
            I("sheet_duplicate", "Duplicate sheet", true, true, new string[0], new[] { "views", "suffix" },
              "duplicates sheets (Revit 2023+). views = none|duplicate|detailing (duplicates the placed views too). The new number is the original + suffix (\"-1\" by default).",
              "{\"op\":\"sheet_duplicate\",\"ids\":[123],\"views\":\"duplicate\",\"suffix\":\"-COPY\"}"),
            I("viewport_align", "Align viewports", true, false, new[] { "reference" }, new string[0],
              "moves the single viewport of each sheet in ids to the center of the reference sheet's single viewport (pyRevit align viewports).",
              "{\"op\":\"viewport_align\",\"ids\":[124,125],\"reference\":\"10E.02.NUL\"}"),
            // ---- 1.0: discipline parity (structure, architecture, MEP, cross-document) ----
            I("structural_create", "Create structural element", false, true, new[] { "kind", "type", "level", "points" }, new[] { "top_level" },
              "kind = beam|brace (points = [start,end] [x,y,z]) or column|footing (points = [[x,y]] one or more). type = \"Family: Type\" of a loaded structural family. Columns may reach top_level.",
              "{\"op\":\"structural_create\",\"kind\":\"beam\",\"type\":\"W Shapes: W12X26\",\"level\":\"LEVEL 02\",\"points\":[[0,0,12],[30,0,12]]}"),
            I("railing_create", "Create railing", false, true, new[] { "points", "level" }, new[] { "type" },
              "railing along an open polyline [[x,y],…] on the level (default railing type if omitted).",
              "{\"op\":\"railing_create\",\"points\":[[0,0],[20,0],[20,8]],\"level\":\"LEVEL 02\"}"),
            I("roof_create", "Create footprint roof", false, true, new[] { "points", "level" }, new[] { "type", "slope" },
              "footprint roof from a closed boundary [[x,y],…] on the level; slope (rise/run, e.g. 0.25) on every edge, flat if omitted.",
              "{\"op\":\"roof_create\",\"points\":[[0,0],[40,0],[40,30],[0,30]],\"level\":\"ROOF\",\"slope\":0.25}"),
            I("cable_tray_create", "Create cable tray", false, true, new[] { "start", "end", "level" }, new[] { "type", "width", "height" },
              "straight cable tray from start [x,y,z] to end [x,y,z]; optional type and size.",
              "{\"op\":\"cable_tray_create\",\"start\":[0,0,10],\"end\":[40,0,10],\"level\":\"LEVEL 02\",\"width\":\"12 in\",\"height\":\"4 in\"}"),
            I("mep_connect", "Connect MEP elements", false, true, new[] { "a", "b" }, new[] { "c" },
              "connects free connectors {id,connector}: with c, a tee between a, b and c; otherwise an elbow fitting when both are pipes/ducts/conduits/trays meeting at an angle, otherwise a direct connection. Connector indexes: check terminals_audit or fam info.",
              "{\"op\":\"mep_connect\",\"a\":{\"id\":101,\"connector\":1},\"b\":{\"id\":102,\"connector\":0}}"),
            I("copy_from_doc", "Copy from another document", true, true, new[] { "source" }, new[] { "offset" },
              "copies the ids from another open document (source = dN handle from docs) into this one, with an optional offset [x,y,z]; types come along as Revit decides (duplicate types renamed).",
              "{\"op\":\"copy_from_doc\",\"source\":\"d2\",\"ids\":[2001,2002],\"offset\":[0,0,0]}"),
            // ---- 1.0 (block 2): remaining Horizun / pyRevit parity ----
            I("material_create", "Create material", false, true, new[] { "name" }, new[] { "color", "transparency" },
              "new material with optional shading color #RRGGBB and transparency 0–100.",
              "{\"op\":\"material_create\",\"name\":\"Concrete - Exposed\",\"color\":\"#B4B4B4\"}"),
            I("type_duplicate", "Duplicate type", false, true, new[] { "type", "name" }, new string[0],
              "duplicates any type (\"Family: Type\": walls, floors, pipe/duct system types, families…) with a new name; edit it afterwards with set_type_param ids=@n.",
              "{\"op\":\"type_duplicate\",\"type\":\"Basic Wall: Generic - 8\\\"\",\"name\":\"Generic - 10\\\"\"}"),
            I("assembly_create", "Create assembly", true, true, new string[0], new[] { "name" },
              "assembly from the ids (same naming category as the first element).",
              "{\"op\":\"assembly_create\",\"ids\":[101,102,103],\"name\":\"PRECAST PANEL A\"}"),
            I("parts_create", "Create parts", true, true, new string[0], new string[0],
              "divides walls, floors or roofs into parts (PartUtils.CreateParts).",
              "{\"op\":\"parts_create\",\"ids\":[201]}"),
            I("curtain_grid_add", "Add curtain grid lines", true, false, new[] { "direction", "offsets" }, new string[0],
              "adds grid lines to curtain walls: direction=u (horizontal, offsets = heights above the wall base) or v (vertical, offsets = distances along the wall from its start), in feet or with units.",
              "{\"op\":\"curtain_grid_add\",\"ids\":[301],\"direction\":\"v\",\"offsets\":[\"5'\",\"10'\",\"15'\"]}"),
            I("wall_sweep_create", "Create wall sweep or reveal", true, true, new[] { "type" }, new[] { "kind", "vertical", "offset" },
              "wall sweep (kind=sweep, default) or reveal (kind=reveal) of the given type on each wall; offset = distance from the base (or from the start if vertical=true).",
              "{\"op\":\"wall_sweep_create\",\"ids\":[401],\"type\":\"Cornice\",\"offset\":\"9'\"}"),
            I("floor_from_room", "Floor finish from room", true, true, new[] { "type" }, new[] { "offset" },
              "one floor of the type per room, following the room's outer boundary (room finishes).",
              "{\"op\":\"floor_from_room\",\"ids\":[501,502],\"type\":\"Floor: Tile 1/2\\\"\"}"),
            I("toposolid_create", "Create toposolid", false, true, new[] { "points", "level" }, new[] { "type" },
              "toposolid from survey points [[x,y,z],…] (at least 3) on the level (Revit 2024+).",
              "{\"op\":\"toposolid_create\",\"points\":[[0,0,0],[100,0,2],[100,80,3],[0,80,1]],\"level\":\"LEVEL 01\"}"),
            I("text_replace", "Find and replace text", false, false, new[] { "find", "replace" }, new[] { "views", "case" },
              "replaces text in text notes (all, or only in views). case=true matches case.",
              "{\"op\":\"text_replace\",\"find\":\"ISSUED FOR REVIEW\",\"replace\":\"ISSUED FOR CONSTRUCTION\"}"),
            I("sheet_layout", "Lay out views on a sheet", false, true, new[] { "sheet", "views" }, new[] { "gap", "viewport_type" },
              "places the views on the sheet in rows, left to right and top to bottom inside the titleblock, sized by each view's crop and scale; gap in paper inches (0.5 by default).",
              "{\"op\":\"sheet_layout\",\"sheet\":\"10E.10.NUL\",\"views\":[\"DETAIL 1\",\"DETAIL 2\",\"DETAIL 3\"]}"),
            I("units_set", "Project units", false, false, new[] { "spec", "unit" }, new[] { "accuracy" },
              "spec = length|area|volume|angle; unit = feet_inches|feet|inches|millimeters|centimeters|meters (length), square_feet|square_meters, cubic_feet|cubic_meters, degrees; accuracy = rounding (e.g. 0.01).",
              "{\"op\":\"units_set\",\"spec\":\"length\",\"unit\":\"millimeters\",\"accuracy\":1}"),
            I("line_style_create", "Create line style", false, true, new[] { "name" }, new[] { "color", "weight" },
              "new line style (subcategory of Lines) with color #RRGGBB and projection weight 1–16.",
              "{\"op\":\"line_style_create\",\"name\":\"BB - Coordination\",\"color\":\"#D27300\",\"weight\":5}"),
            I("mep_route", "Route pipe or duct between connectors", false, true, new[] { "from", "to" }, new[] { "type", "level" },
              "orthogonal pipe or duct run (X, then Y, then Z) between two free connectors {id,connector}, with elbows, connected at both ends. Type and system come from the from element unless type is given.",
              "{\"op\":\"mep_route\",\"from\":{\"id\":601,\"connector\":1},\"to\":{\"id\":602,\"connector\":0}}"),
            I("place_grid", "Place on a grid inside rooms", true, true, new[] { "type", "spacing" }, new[] { "margin", "elev", "ws" },
              "places the family on a regular grid inside each room in ids (sprinklers, ceiling fixtures, plumbing fixtures…): spacing between points, margin from the walls (half the spacing by default), elev above the room level.",
              "{\"op\":\"place_grid\",\"ids\":[501],\"type\":\"Sprinkler - Pendent: 1/2\\\" Standard\",\"spacing\":\"12'\",\"elev\":\"9'\"}"),
            I("rebar_create", "Create rebar", false, true, new[] { "host", "bar_type", "points", "normal" }, new string[0],
              "standard rebar along a polyline [[x,y,z],…] inside a concrete host, in the plane with the given normal [x,y,z].",
              "{\"op\":\"rebar_create\",\"host\":701,\"bar_type\":\"#5\",\"points\":[[0,0,0.25],[20,0,0.25]],\"normal\":[0,1,0]}"),
            I("steel_connection", "Create structural connection", true, true, new[] { "type" }, new string[0],
              "structural connection of the given type joining the ids (beams, columns, plates).",
              "{\"op\":\"steel_connection\",\"ids\":[801,802],\"type\":\"Shear plate\"}"),

            // ---- 1.1: CAD → Revit (field report) ----
            I("group_edit", "Edit group members safely", true, true, new[] { "edits" }, new[] { "scope" },
              "edit members of one group without rebuilding it by hand: edits=[{id,move:[dx,dy]}|{id,delete:true}|{id,text}|{id,style}]. scope=type (default: every instance, each keeps its insertion point) or instance (only this one, as a new type). If Revit refuses to regroup, nothing changes and the members that block it are named.",
              "{\"op\":\"group_edit\",\"ids\":\"8100\",\"edits\":[{\"id\":9001,\"move\":[0.5,0]},{\"id\":9002,\"delete\":true}]}"),
            I("legend_create", "Create legend view", false, true, new[] { "name" }, new[] { "seed", "scale" },
              "empty legend view (Revit's API can only duplicate an existing legend: seed = a legend view, or the first one in the model).",
              "{\"op\":\"legend_create\",\"name\":\"E06 - ACCESS CONTROL LEGEND\",\"scale\":48}"),
            I("legend_component", "Legend component", false, true, new[] { "view", "type", "point" }, new string[0],
              "legend component of the type \"Family: Type\" centred at point [x,y] (copies an existing legend component: the model needs one). Use chk legend_plan to get the ops for a whole legend.",
              "{\"op\":\"legend_component\",\"view\":\"@1\",\"type\":\"Security: Card Reader\",\"point\":[0,0]}"),
        };

        private static Info I(string kind, string name, bool needsIds, bool creates, string[] req, string[] opt, string help, string example) =>
            new Info { Kind = kind, Name = name, NeedsIds = needsIds, Creates = creates, Required = req, Optional = opt, Help = help, Example = example };

        public static readonly Dictionary<string, Info> ByKind = All.ToDictionary(i => i.Kind, StringComparer.OrdinalIgnoreCase);

        public static string NameOf(string kind) => kind != null && ByKind.TryGetValue(kind, out var i) ? i.Name : kind;

        public static string KindList => string.Join(", ", All.Select(i => i.Kind));

        /// <summary>Write guide text (guide tool). Generated from the catalog: never out of sync.</summary>
        public static string Guide() => Guide(null);

        /// <summary>Write guide; with <paramref name="only"/> (e.g. "tag,place") only those operations: ~10 times less text.</summary>
        public static string Guide(string only)
        {
            var sb = new StringBuilder();
            var filter = string.IsNullOrWhiteSpace(only) ? null
                : new HashSet<string>(only.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
            if (filter != null)
            {
                var unknown = filter.Where(k => All.All(i => !string.Equals(i.Kind, k, StringComparison.OrdinalIgnoreCase))).ToList();
                if (unknown.Count > 0) sb.Append("Does not exist: ").Append(string.Join(", ", unknown)).Append(". Operations: ").AppendLine(KindList);
                foreach (var i in All.Where(x => filter.Contains(x.Kind))) AppendOne(sb, i);
                return sb.ToString();
            }
            sb.AppendLine("WRITING: plan → show the diff to the user → commit. One plan = a single Undo entry. Max. 50 ops per plan.");
            sb.AppendLine("ids: list, \"1,2,3\", $set or @n (elements created by op n of the same plan, counting from 1).");
            sb.AppendLine("Lengths: decimal feet or text with units (10'-9\", 1/2\", 3277 mm, 3.2 m). Points [x,y] or [x,y,z] in model feet.");
            sb.AppendLine("Validation before applying: read-only parameter, element in a group or borrowed by another user, nonexistent type or view, view already on another sheet. What is skipped appears in 'warnings'.");
            sb.AppendLine("After applying, the touched elements are re-read ('verification') and the created ones are saved in $creados.");
            sb.AppendLine();
            foreach (var i in All) AppendOne(sb, i);
            return sb.ToString();
        }

        private static void AppendOne(StringBuilder sb, Info i)
        {
            sb.Append("- ").Append(i.Kind).Append(" (").Append(i.Name).Append("): ");
            if (i.NeedsIds) sb.Append("ids, ");
            if (i.Required.Length > 0) sb.Append(string.Join(", ", i.Required));
            if (i.Optional.Length > 0) sb.Append(" [").Append(string.Join(", ", i.Optional)).Append("]");
            sb.Append(". ").Append(i.Help).AppendLine();
            sb.Append("  e.g.: ").AppendLine(i.Example);
        }

        /// <summary>Validates required keys and basic shapes. Values against the model are validated in Revit when planning.</summary>
        public static void Validate(Info info, IDictionary<string, object> o, bool hasIds)
        {
            if (info.NeedsIds && !hasIds) throw new QueryException(info.Kind + ": ids is missing");
            foreach (var r in info.Required)
                if (!o.TryGetValue(r, out var v) || v == null || (v is string s && s.Trim().Length == 0))
                    throw new QueryException(info.Kind + ": " + r + " is missing. Usage: " + info.Help + " E.g.: " + info.Example);
            var known = new HashSet<string>(info.Required.Concat(info.Optional).Concat(new[] { "op", "ids" }), StringComparer.OrdinalIgnoreCase);
            var unknown = o.Keys.Where(k => !known.Contains(k)).ToList();
            if (unknown.Count > 0)
                throw new QueryException(info.Kind + ": unknown " + string.Join(", ", unknown) + ". Keys: " + string.Join(", ", known.Where(k => k != "op")));
        }

        // ---------- tolerant readers for operation arguments ----------

        /// <summary>[x,y] or [x,y,z] in feet (accepts text with units in each coordinate).</summary>
        public static double[] Point(object v, string what, bool allow3 = true)
        {
            if (!(v is List<object> l) || l.Count < 2 || l.Count > 3 || (!allow3 && l.Count == 3))
                throw new QueryException(what + ": use [x,y]" + (allow3 ? " or [x,y,z]" : "") + " in feet");
            var r = new double[l.Count];
            for (var i = 0; i < l.Count; i++)
            {
                if (!Lengths.TryFeet(l[i], out r[i], out var err)) throw new QueryException(what + ": " + err);
            }
            return r;
        }

        public static List<double[]> Points(object v, string what, int min, int max, bool allow3 = true)
        {
            if (!(v is List<object> l) || l.Count < min) throw new QueryException(what + ": list of at least " + min + " points [[x,y],…]");
            if (l.Count > max) throw new QueryException(what + ": maximum " + max + " points per operation");
            return l.Select((p, i) => Point(p, what + "[" + i + "]", allow3)).ToList();
        }

        public static double? Length(IDictionary<string, object> o, string key, string kind)
        {
            if (!o.TryGetValue(key, out var v) || v == null) return null;
            if (!Lengths.TryFeet(v, out var ft, out var err)) throw new QueryException(kind + " " + key + ": " + err);
            return ft;
        }

        public static double? Number(IDictionary<string, object> o, string key, string kind)
        {
            if (!o.TryGetValue(key, out var v) || v == null) return null;
            if (v is double d) return d;
            if (v is long l) return l;
            if (v is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
            throw new QueryException(kind + " " + key + ": must be a number");
        }
    }
}
