// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Protocol
{
    /// <summary>
    /// 2.0 "Volta": the verbs of the scope (visual.audit, electrical.panel_audit, cad.align …). One registry shared by the bridge,
    /// the Revit add-in and the bridge so classification (read/write), permission and where a verb runs never disagree.
    /// A verb that can write only writes with apply=true; without it every verb is a preview.
    /// </summary>
    public static class VoltaVerbs
    {
        public enum Where { Revit, Bridge, Acad }
        public sealed class Verb
        {
            public string Name, Group, Summary, Args;
            public Where Runs;
            public bool CanWrite;          // writes only with apply=true
            public bool AlwaysWrite;       // writes on every call (no preview form)
            public string Permission = Permissions.ModifyProject;
        }

        private static readonly List<Verb> List = new List<Verb>();
        private static void R(string name, Where w, bool canWrite, string args, string summary, string perm = Permissions.ModifyProject, bool always = false)
            => List.Add(new Verb { Name = name, Group = name.Split('.')[0], Runs = w, CanWrite = canWrite, AlwaysWrite = always, Args = args, Summary = summary, Permission = perm });

        static VoltaVerbs()
        {
            // §2 visual QC
            R("visual.audit", Where.Revit, false, "view= scale= print_mode=true checks=overlap,visibility,lineweights,labels,wires,crop expect=<categories> exported_texts=", "print-scale audit of a view");
            R("visual.resolve", Where.Revit, true, "view= preserve_model=true move=annotations minimum_clearance=1.5mm apply=", "move annotations to free positions");
            R("visual.snapshot", Where.Revit, false, "view=|sheet= name=", "store a revision snapshot of a view/sheet");
            R("visual.compare", Where.Revit, true, "a=<snapshot> b=<snapshot|now> view= overlay=true expected=$sel apply=", "overlay two revisions (green/red/amber/grey)");
            // §3 electrical
            R("electrical.wire_audit", Where.Revit, false, "view= tolerance=1mm", "logical/physical/circuit/visible wire checks");
            R("electrical.wire_fit", Where.Revit, true, "view= target=visible_geometry preserve_connectors=true preserve_topology=true apply=", "put wire ends on the visible symbol contour");
            R("electrical.home_run", Where.Revit, true, "circuit= direction=panel routing=arc tag=automatic avoid_collisions=true view= apply=", "home-run arrow toward the panel");
            R("electrical.panel_audit", Where.Revit, false, "panel=", "numbering, duplicates, 0 VA, voltage/poles, spaces, balance");
            R("electrical.circuit_create", Where.Revit, true, "ids=|$sel panel= apply=", "create a power circuit");
            R("electrical.circuit_reassign", Where.Revit, true, "circuit= panel= apply=", "move a circuit to another panel");
            R("electrical.circuit_reconnect", Where.Revit, true, "circuit= add=ids remove=ids apply=", "add/remove loads of a circuit");
            R("electrical.panel_reorder", Where.Revit, true, "panel= moves=[{circuit,to_slot}] apply=", "move circuits to slots (panel schedule)");
            R("electrical.panel_balance", Where.Revit, false, "panel= target=10", "phase-balance proposal (review before reorder)");
            R("electrical.load_report", Where.Revit, false, "panels=", "load per panel and phase");
            R("electrical.switch_assign", Where.Revit, true, "switch=<mark|id> ids=|$sel mode=parameter|native apply=", "relate fixtures to a switch");
            R("electrical.switch_audit", Where.Revit, false, "view=", "native / parameter / graphic / pending relations");
            // §4 CAD → Revit (data from AutoCAD or from the linked DWG)
            R("cad.inventory", Where.Bridge, false, "drawing=active|link=<name> layers=", "blocks with effective names and signatures");
            R("cad.align", Where.Bridge, false, "drawing= view= method=control_points points=[[cad],[revit]]… save=true", "transform with residuals and confidence");
            R("cad.map_family", Where.Bridge, true, "block= family= type= height= host=wall apply=", "map a block to a family type (plan + commit)");
            R("cad.electrical_graph", Where.Bridge, false, "drawing=active tolerance=100mm layers=", "circuits from lines/arcs/polylines");
            R("cad.compare_revision", Where.Bridge, false, "previous= current= link_map=", "added/removed/moved/retyped with Revit ids");
            R("cad.ole_to_vector", Where.Acad, false, "handles= out=", "OLE table/detail → vector DXF");
            R("cad.table_to_revit", Where.Bridge, true, "source=<dxf|handles> view= apply=", "table cells → Revit drafting view");
            R("cad.layout_to_sheet", Where.Bridge, true, "layout= sheet= apply=", "AutoCAD layout → Revit sheet with vector content");
            // §5 families
            R("family.create", Where.Revit, true, "category= hosting=face|wall|ceiling|level name= template= apply=", "start a parametric family spec", Permissions.ModifyFamily);
            R("family.geometry", Where.Revit, true, "shape=box|tube|… diameter= depth= width= height= material=", "add geometry to the spec", Permissions.ModifyFamily);
            R("family.connector", Where.Revit, true, "domain=Electrical system=PowerBalanced voltage_parameter= load_parameter=", "add a connector to the spec", Permissions.ModifyFamily);
            R("family.parameter", Where.Revit, true, "name= kind=type|instance data_type= value= formula=", "add a parameter to the spec", Permissions.ModifyFamily);
            R("family.symbol", Where.Revit, true, "shape=circle|line|text|region … view=plan|rcp", "symbolic line/region/text in the spec", Permissions.ModifyFamily);
            R("family.representation", Where.Revit, true, "coarse=symbol medium=symbol fine=geometry plan= rcp= elevation= section= 3d=", "visibility per detail and view", Permissions.ModifyFamily);
            R("family.build", Where.Revit, true, "spec=<name> save_as= load=true apply=", "build the RFA from the spec", Permissions.LoadFile);
            R("family.validate_representation", Where.Revit, false, "id=|type= scales=10,20,25,50,75,100 detail=all orientation=all", "symbol vs solid per scale/detail");
            R("library.index", Where.Bridge, false, "path= recursive=true", "index RFAs without opening them");
            R("library.find", Where.Bridge, false, "q= category= manufacturer= hosting= connectors= revit=", "select content from the index");
            R("library.enrich", Where.Revit, false, "max=20", "background pass: connectors, hosting, detail levels");
            // §6 transfer
            R("project.transfer", Where.Revit, true, "source=dN target=dN sheets= categories= preserve_target_changes=true duplicate_types=use_destination apply=", "copy between models with dependencies");
            R("project.diff", Where.Revit, false, "source=dN target=dN categories=", "geometry/parameters/systems/views/sheets differences");
            // §7 sheets and documentation
            R("sheet.layout", Where.Revit, true, "sheet= preserve_titleblock=true optimize=true margin=10mm titleblock_zone= apply=", "arrange viewports in the usable area");
            R("dimension.auto", Where.Revit, true, "view= category= reference=instance_center baseline=finished_wall|grid mode=continuous|baseline|independent color=#FF0000 links=true apply=", "dimensions to instance centres");
            R("section.generate", Where.Revit, true, "ids=|$sel orientation=host_face include_linked_architecture=true tag=true dimension=true apply=", "elevations from hosted elements");
            R("legend.generate", Where.Revit, true, "source_view= used_types_only=true style= fields= apply=", "live legend (drafting view) of used types");
            R("legend.check", Where.Revit, false, "source_view= legend_view=", "plan ↔ legend correspondence");
            // §8 performance
            R("cache.status", Where.Revit, false, "doc=", "cache state per document");
            R("cache.refresh", Where.Revit, false, "changed_only=true since=<rev>", "drop stale entries; changes since a revision");
            R("batch.create", Where.Revit, true, "items=[{type,at,level,rotation}] transaction=single|per_item|chunk:N regenerate=end failure_mode=rollback apply=", "place many instances");
            R("batch.update", Where.Revit, true, "items=[{id,params}] transaction= failure_mode= apply=", "set parameters in bulk");
            R("batch.connect", Where.Revit, true, "items=[{ids,panel}] transaction= apply=", "circuits in bulk");
            R("batch.annotate", Where.Revit, true, "items=[{id,view,tag_type}] transaction= apply=", "tags in bulk");
            R("batch.validate", Where.Revit, false, "ids= checks=", "validate a set without changes");
            // §9 tokens
            R("selection.save", Where.Revit, false, "name=$x ids=|query=", "named selection bound to the document");
            R("selection.list", Where.Revit, false, "", "named selections");
            R("recipe.save", Where.Bridge, false, "name= description= area= code=", "save a recipe version (draft)");
            R("recipe.review", Where.Bridge, false, "name= version= approve=true note=", "mark a version reviewed");
            R("recipe.list", Where.Bridge, false, "", "recipes and versions");
            R("recipe.run", Where.Bridge, true, "name= version= allow_draft=false args", "run the latest reviewed version");
            // §10 errors and recovery
            R("ui.status", Where.Bridge, false, "", "blocked/waiting/ok with the concrete cause");
            R("ui.dialogs", Where.Bridge, false, "", "open Revit dialogs (window titles and text)");
            R("ui.active_command", Where.Revit, false, "", "edit mode / active command / pending work");
            R("ui.resolve_dialog", Where.Revit, true, "dialog=<id> action=<available action> apply=", "answer a dialog by policy", Permissions.Ui);
            R("checkpoint.create", Where.Revit, false, "name= categories= backup=true", "restore point (fingerprints + backup copy when possible)");
            R("checkpoint.compare", Where.Revit, false, "name=", "what changed since the checkpoint");
            R("checkpoint.restore", Where.Revit, true, "name= delete_added=true revert_modified=true apply=", "revert to the checkpoint where possible");
            // §11 AutoCAD
            R("acad.documents", Where.Acad, false, "", "open drawings"); R("acad.layouts", Where.Acad, false, "", "layouts and viewports");
            R("acad.modelspace", Where.Acad, false, "types= layers= max=", "model space entities"); R("acad.paperspace", Where.Acad, false, "layout=", "paper space entities");
            R("acad.selection", Where.Acad, false, "", "current selection"); R("acad.block_geometry", Where.Acad, false, "handles=", "visible geometry of block references");
            R("acad.dynamic_properties", Where.Acad, false, "handles=", "dynamic block properties"); R("acad.attributes", Where.Acad, false, "handles=", "attributes");
            R("acad.ole_extract", Where.Acad, false, "handles= out=", "embedded OLE objects → files + metafile"); R("acad.vector_export", Where.Acad, false, "handles= out=", "entities → DXF");
            R("acad.revision_compare", Where.Bridge, false, "previous= current=", "compare two DWG revisions");
            // §12 standards
            R("standards.create", Where.Bridge, false, "yaml=|json=", "store a versioned profile");
            R("standards.import", Where.Bridge, false, "path=", "import a YAML profile");
            R("standards.apply", Where.Revit, true, "profile= version= apply=", "apply colours/worksets of a profile");
            R("standards.audit", Where.Revit, false, "profile= version=", "model vs profile");
            R("standards.compare", Where.Bridge, false, "a= b=", "two profiles or versions");
            R("standards.update", Where.Bridge, false, "profile= set.key=value", "new version with changes");
            // §13 3D QC
            R("geometry.host_audit", Where.Revit, false, "categories= ids=", "floating / unhosted"); R("geometry.orientation_audit", Where.Revit, false, "categories=", "wrong face / inverted");
            R("geometry.clearance", Where.Revit, false, "categories= against=", "maintenance space"); R("geometry.clash", Where.Revit, false, "categories= against= refine=true", "clashes (box + solid refine)");
            R("geometry.embedding", Where.Revit, false, "categories=", "buried in host");
            R("geometry.inspect", Where.Revit, false, "categories= against= checks=", "all 3D checks at once");
            R("clash.show", Where.Revit, true, "issue=<n> context=3ft capture=true", "cropped 3D view of an issue", Permissions.Ui);
            // §15 acceptance metrics
            R("metrics.begin", Where.Bridge, false, "run=", "start an acceptance run"); R("metrics.note", Where.Bridge, false, "run= manual=1 detected= corrected= difference=", "record events");
            // model index and on-screen pointing (any MCP client)
            R("index.snapshot", Where.Revit, false, "sections=views,sheets,families,levels,electrical,worksets,links,categories", "compact model index for the agent (incremental by revision)");
            R("ui.show", Where.Revit, false, "ids= zoom=true", "select and zoom to elements in the active view (no model change)", Permissions.Read);
            R("metrics.end", Where.Bridge, false, "run=", "finish and write acceptance_runs.jsonl");
        }

        public static IReadOnlyList<Verb> All => List;
        public static Verb Find(string name) => List.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

        public static bool IsWrite(string name, IDictionary<string, object> args)
        {
            var v = Find(name);
            if (v == null) return false;
            if (v.AlwaysWrite) return true;
            return v.CanWrite && Arg.GetBool(args, "apply") == true;
        }

        /// <summary>One line per group, for guides and the tool description.</summary>
        public static string Overview() => string.Join("\n", List.GroupBy(v => v.Group).Select(g => g.Key + ": " + string.Join(" | ", g.Select(v => v.Name.Substring(g.Key.Length + 1)))));
    }
}
