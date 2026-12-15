// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Bimbridge.Protocol;

namespace Bimbridge.AcadAddin
{
    /// <summary>2.0 Volta: the acad.* verbs (read only, except the files that ole_extract/vector_export write outside the drawing).</summary>
    internal static class AcadVolta
    {
        private static double R(double v) => AcadRead.R(v);
        private static List<object> Pt(Point3d p) => new List<object> { R(p.X), R(p.Y) };

        public static Dictionary<string, object> Run(Document doc, IDictionary<string, object> a)
        {
            var verb = (Arg.GetString(a, "name") ?? "").ToLowerInvariant();
            switch (verb)
            {
                case "acad.documents":
                    return new Dictionary<string, object> { ["documents"] = Application.DocumentManager.Cast<Document>().Select(d => (object)new Dictionary<string, object> { ["name"] = d.Name, ["active"] = d == doc, ["read_only"] = d.IsReadOnly }).ToList() };
                case "acad.layouts": { var q = new Dictionary<string, object>(a) { ["kind"] = "layouts" }; return AcadRead.Query(doc, q); }
                case "acad.modelspace": { var q = new Dictionary<string, object>(a) { ["kind"] = "entities" }; return AcadRead.Query(doc, q); }
                case "acad.paperspace": return PaperSpace(doc, Arg.GetString(a, "layout"), (int)(Arg.GetLong(a, "max") ?? 2000));
                case "acad.selection":
                {
                    var sel = doc.Editor.SelectImplied();
                    var hs = sel.Status == Autodesk.AutoCAD.EditorInput.PromptStatus.OK && sel.Value != null ? sel.Value.GetObjectIds().Select(i => (object)i.Handle.ToString()).ToList() : new List<object>();
                    return new Dictionary<string, object> { ["handles"] = hs, ["count"] = (long)hs.Count };
                }
                case "acad.block_geometry": { var q = new Dictionary<string, object>(a) { ["geometry"] = true }; return AcadRead.Symbols(doc, q); }
                case "acad.dynamic_properties": return PerBlock(doc, a, (tr, br) => br.IsDynamicBlock ? br.DynamicBlockReferencePropertyCollection.Cast<DynamicBlockReferenceProperty>().Where(p => p.PropertyName != "Origin").ToDictionary(p => p.PropertyName, p => (object)Convert.ToString(p.Value, CultureInfo.InvariantCulture)) : new Dictionary<string, object>());
                case "acad.attributes": return PerBlock(doc, a, (tr, br) => br.AttributeCollection.Cast<ObjectId>().Select(id => (AttributeReference)tr.GetObject(id, OpenMode.ForRead)).GroupBy(x => x.Tag).ToDictionary(g => g.Key, g => (object)g.First().TextString));
                case "acad.ole_extract": return Ole(doc, a);
                case "acad.vector_export":
                {
                    var outp = Arg.GetString(a, "out") ?? Path.Combine(Path.GetTempPath(), "volta-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".dwg");
                    var q = new Dictionary<string, object>(a) { ["path"] = Path.ChangeExtension(outp, ".dwg") };
                    var r = AcadWrite.Wblock(doc, q);
                    r["note"] = "vectors written as DWG (DXF/DWG both readable by Revit import and the bridge DXF reader)";
                    return r;
                }
                default: throw new ArgumentException("acad verbs: documents, layouts, modelspace, paperspace, selection, block_geometry, dynamic_properties, attributes, ole_extract, vector_export");
            }
        }

        private static Dictionary<string, object> PaperSpace(Document doc, string layout, int max)
        {
            var db = doc.Database; var rows = new List<object>();
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
                foreach (DBDictionaryEntry de in dict)
                {
                    var lay = (Layout)tr.GetObject(de.Value, OpenMode.ForRead);
                    if (lay.ModelType || layout != null && !string.Equals(lay.LayoutName, layout, StringComparison.OrdinalIgnoreCase)) continue;
                    var btr = (BlockTableRecord)tr.GetObject(lay.BlockTableRecordId, OpenMode.ForRead);
                    foreach (ObjectId id in btr)
                    {
                        if (rows.Count >= max) break;
                        var e = tr.GetObject(id, OpenMode.ForRead) as Entity; if (e == null) continue;
                        var row = new Dictionary<string, object> { ["layout"] = lay.LayoutName, ["handle"] = e.Handle.ToString(), ["type"] = e.GetType().Name, ["layer"] = e.Layer };
                        try { var ex = e.GeometricExtents; row["box"] = new List<object> { R(ex.MinPoint.X), R(ex.MinPoint.Y), R(ex.MaxPoint.X), R(ex.MaxPoint.Y) }; } catch (Exception) { }
                        if (e is DBText t) row["text"] = t.TextString; if (e is MText m) row["text"] = m.Text;
                        if (e is Viewport vp) row["scale"] = vp.CustomScale;
                        rows.Add(row);
                    }
                }
            }
            return new Dictionary<string, object> { ["count"] = (long)rows.Count, ["rows"] = rows, ["truncated"] = rows.Count >= max };
        }

        private static Dictionary<string, object> PerBlock(Document doc, IDictionary<string, object> a, Func<Transaction, BlockReference, Dictionary<string, object>> f)
        {
            var hs = new HashSet<string>(Arg.GetStringList(a, "handles"), StringComparer.OrdinalIgnoreCase);
            if (hs.Count == 0) throw new ArgumentException("handles= required");
            var db = doc.Database; var rows = new List<object>();
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                foreach (var br in AcadRead.ModelEntities(tr, db).OfType<BlockReference>().Where(b => hs.Contains(b.Handle.ToString())))
                    rows.Add(new Dictionary<string, object> { ["handle"] = br.Handle.ToString(), ["block"] = AcadRead.BlockName(tr, br), ["values"] = f(tr, br) });
            return new Dictionary<string, object> { ["rows"] = rows };
        }

        /// <summary>OLE objects (embedded tables/images): position, size and type; the payload cannot be read through the managed API, so the
        /// verb returns their frames for cad.ole_to_vector (which asks the person to paste-special or re-export when no vector source exists).</summary>
        private static Dictionary<string, object> Ole(Document doc, IDictionary<string, object> a)
        {
            var hs = new HashSet<string>(Arg.GetStringList(a, "handles"), StringComparer.OrdinalIgnoreCase);
            var db = doc.Database; var rows = new List<object>();
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                foreach (var o in AcadRead.ModelEntities(tr, db).OfType<Ole2Frame>().Where(x => hs.Count == 0 || hs.Contains(x.Handle.ToString())))
                {
                    var row = new Dictionary<string, object> { ["handle"] = o.Handle.ToString(), ["layer"] = o.Layer, ["user_type"] = o.UserType, ["linked"] = o.IsLinked, ["link_path"] = o.LinkPath };
                    try { var ex = o.GeometricExtents; row["box"] = new List<object> { R(ex.MinPoint.X), R(ex.MinPoint.Y), R(ex.MaxPoint.X), R(ex.MaxPoint.Y) }; } catch (Exception) { }
                    rows.Add(row);
                }
            return new Dictionary<string, object> { ["ole"] = rows, ["count"] = (long)rows.Count, ["note"] = "linked OLE: read the source file (link_path). Embedded OLE: no vector payload via the API; cad.ole_to_vector uses the source or a vector re-export" };
        }
    }
}
