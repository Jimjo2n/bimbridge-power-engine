// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Bimbridge.Engine.Cad;
using Bimbridge.Protocol;

namespace Bimbridge.AcadAddin
{
    /// <summary>
    /// Typed writes in one transaction (all or nothing): insert_block, set_attrs, set_dynamic, layer_create, layer_set, set_layer,
    /// move, erase, add_scale. preview=true (default) validates and describes without changing the drawing.
    /// </summary>
    internal static class AcadWrite
    {
        public static Dictionary<string, object> Apply(Document doc, IDictionary<string, object> a)
        {
            if (!(a.TryGetValue("ops", out var raw) && raw is List<object> ops) || ops.Count == 0)
                throw new ArgumentException("write: ops=[{\"op\":\"insert_block\",…}] (insert_block, set_attrs, set_dynamic, layer_create, layer_set, set_layer, move, erase, add_scale)");
            var preview = Arg.GetBool(a, "preview") ?? true;
            var db = doc.Database;
            var lines = new List<object>();
            var created = new List<object>();
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var i = 0;
                foreach (var o in ops)
                {
                    i++;
                    if (!(o is Dictionary<string, object> op)) throw new ArgumentException("write: op " + i + " is not an object");
                    var kind = Arg.GetString(op, "op") ?? "";
                    try { lines.Add("@" + i + " " + One(tr, db, kind, op, created)); }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { throw new ArgumentException("write @" + i + " " + kind + ": " + ex.Message + ". Nothing was changed.", ex); }
                }
                if (preview) tr.Abort(); else tr.Commit();
            }
            return new Dictionary<string, object>
            {
                ["applied"] = !preview, ["changes"] = lines, ["created_handles"] = preview ? new List<object>() : created,
                ["next"] = preview ? "the same ops with preview=false apply them in one transaction (AutoCAD UNDO reverts them as one step)" : "done",
            };
        }

        private static ObjectId ByHandle(Database db, string h)
        {
            if (!long.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) throw new ArgumentException("bad handle '" + h + "'");
            if (!db.TryGetObjectId(new Handle(v), out var id) || id.IsErased) throw new ArgumentException("handle " + h + " does not exist");
            return id;
        }

        private static IEnumerable<ObjectId> Handles(Database db, Dictionary<string, object> op) => Arg.GetStringList(op, "handles").Select(h => ByHandle(db, h));

        private static Point3d Pt(object v)
        {
            var l = ((List<object>)v).Select(Convert.ToDouble).ToList();
            return new Point3d(l[0], l[1], l.Count > 2 ? l[2] : 0);
        }

        private static string One(Transaction tr, Database db, string kind, Dictionary<string, object> op, List<object> created)
        {
            switch (kind)
            {
                case "insert_block":
                {
                    var name = Arg.GetString(op, "block") ?? throw new ArgumentException("block=");
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    if (!bt.Has(name)) throw new ArgumentException("block '" + name + "' is not defined in this drawing");
                    var def = (BlockTableRecord)tr.GetObject(bt[name], OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                    var scale = op.ContainsKey("scale") ? Convert.ToDouble(op["scale"]) : 1;
                    var br = new BlockReference(Pt(op["at"]), def.ObjectId) { Rotation = (op.ContainsKey("rot") ? Convert.ToDouble(op["rot"]) : 0) * Math.PI / 180, ScaleFactors = new Scale3d(scale) };
                    if (Arg.GetString(op, "layer") is string layer) br.Layer = RequireLayer(tr, db, layer);
                    ms.AppendEntity(br); tr.AddNewlyCreatedDBObject(br, true);
                    var values = op.TryGetValue("attrs", out var av) && av is Dictionary<string, object> ad ? ad : new Dictionary<string, object>();
                    foreach (ObjectId id in def)
                        if (tr.GetObject(id, OpenMode.ForRead) is AttributeDefinition d && !d.Constant)
                        {
                            var ar = new AttributeReference();
                            ar.SetAttributeFromBlock(d, br.BlockTransform);
                            if (values.TryGetValue(d.Tag, out var val)) ar.TextString = Convert.ToString(val, CultureInfo.InvariantCulture);
                            br.AttributeCollection.AppendAttribute(ar); tr.AddNewlyCreatedDBObject(ar, true);
                        }
                    created.Add(br.Handle.ToString());
                    return "insert " + name + " at " + br.Position;
                }
                case "set_attrs":
                {
                    var values = (Dictionary<string, object>)op["attrs"];
                    var n = 0;
                    foreach (var id in Handles(db, op))
                    {
                        var br = tr.GetObject(id, OpenMode.ForRead) as BlockReference ?? throw new ArgumentException(id.Handle + " is not a block");
                        foreach (ObjectId aid in br.AttributeCollection)
                        {
                            var ar = (AttributeReference)tr.GetObject(aid, OpenMode.ForRead);
                            if (!values.TryGetValue(ar.Tag, out var v)) continue;
                            ar.UpgradeOpen(); ar.TextString = Convert.ToString(v, CultureInfo.InvariantCulture); n++;
                        }
                    }
                    return "attributes changed: " + n;
                }
                case "set_dynamic":
                {
                    var props = (Dictionary<string, object>)op["props"];
                    var n = 0;
                    foreach (var id in Handles(db, op))
                    {
                        var br = tr.GetObject(id, OpenMode.ForWrite) as BlockReference;
                        if (br == null || !br.IsDynamicBlock) throw new ArgumentException(id.Handle + " is not a dynamic block");
                        foreach (DynamicBlockReferenceProperty p in br.DynamicBlockReferencePropertyCollection)
                        {
                            if (!props.TryGetValue(p.PropertyName, out var v)) continue;
                            if (p.ReadOnly) throw new ArgumentException("property " + p.PropertyName + " is read-only");
                            var allowed = p.GetAllowedValues();
                            var value = Convert.ChangeType(v, p.Value.GetType(), CultureInfo.InvariantCulture);
                            if (allowed.Length > 0 && !allowed.Any(x => Equals(x, value)))
                                throw new ArgumentException(p.PropertyName + " allows: " + string.Join(", ", allowed.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture))));
                            p.Value = value; n++;
                        }
                    }
                    return "dynamic properties changed: " + n;
                }
                case "layer_create":
                {
                    var name = Arg.GetString(op, "name");
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    if (lt.Has(name)) throw new ArgumentException("layer '" + name + "' already exists");
                    var l = new LayerTableRecord { Name = name };
                    Style(tr, db, l, op);
                    lt.UpgradeOpen(); lt.Add(l); tr.AddNewlyCreatedDBObject(l, true);
                    return "layer " + name;
                }
                case "layer_set":
                {
                    var name = Arg.GetString(op, "name");
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    if (!lt.Has(name)) throw new ArgumentException("layer '" + name + "' does not exist");
                    var l = (LayerTableRecord)tr.GetObject(lt[name], OpenMode.ForWrite);
                    if (Arg.GetBool(op, "on") is bool on) l.IsOff = !on;
                    if (Arg.GetBool(op, "frozen") is bool fr) l.IsFrozen = fr;
                    if (Arg.GetBool(op, "locked") is bool lk) l.IsLocked = lk;
                    Style(tr, db, l, op);
                    return "layer " + name + " updated";
                }
                case "set_layer":
                {
                    var layer = RequireLayer(tr, db, Arg.GetString(op, "layer"));
                    var n = 0;
                    foreach (var id in Handles(db, op)) { ((Entity)tr.GetObject(id, OpenMode.ForWrite)).Layer = layer; n++; }
                    return n + " objects to layer " + layer;
                }
                case "move":
                {
                    var by = Pt(op["by"]);
                    var m = Matrix3d.Displacement(by.GetAsVector());
                    var n = 0;
                    foreach (var id in Handles(db, op)) { ((Entity)tr.GetObject(id, OpenMode.ForWrite)).TransformBy(m); n++; }
                    return "moved " + n;
                }
                case "erase":
                {
                    var n = 0;
                    foreach (var id in Handles(db, op)) { tr.GetObject(id, OpenMode.ForWrite).Erase(); n++; }
                    return "erased " + n;
                }
                case "add_scale":
                {
                    var name = Arg.GetString(op, "scale");
                    var cc = db.ObjectContextManager.GetContextCollection("ACDB_ANNOTATIONSCALES");
                    if (!cc.HasContext(name)) throw new ArgumentException("annotation scale '" + name + "' does not exist (query kind=scales)");
                    var sc = cc.GetContext(name);
                    var n = 0;
                    foreach (var id in Handles(db, op))
                    {
                        var e = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                        if (e.Annotative != AnnotativeStates.True) throw new ArgumentException(id.Handle + " is not annotative");
                        if (!e.HasContext(sc)) { e.AddContext(sc); n++; }
                    }
                    return "scale " + name + " added to " + n;
                }
                default: throw new ArgumentException("unknown op (insert_block, set_attrs, set_dynamic, layer_create, layer_set, set_layer, move, erase, add_scale)");
            }
        }

        private static string RequireLayer(Transaction tr, Database db, string name)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (name == null || !lt.Has(name)) throw new ArgumentException("layer '" + name + "' does not exist (layer_create first)");
            return name;
        }

        private static void Style(Transaction tr, Database db, LayerTableRecord l, Dictionary<string, object> op)
        {
            if (Arg.GetLong(op, "color") is long aci) l.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)aci);
            if (Arg.GetString(op, "linetype") is string lt)
            {
                var t = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
                if (!t.Has(lt)) throw new ArgumentException("linetype '" + lt + "' is not loaded");
                l.LinetypeObjectId = t[lt];
            }
            if (Arg.GetString(op, "lineweight") is string lw)
                l.LineWeight = (LineWeight)Enum.Parse(typeof(LineWeight), lw.StartsWith("LineWeight", StringComparison.Ordinal) ? lw : "LineWeight" + lw.PadLeft(3, '0'));
        }

        /// <summary>
        /// Field report 5: extract a detail (by window, layers or handles) to its own DWG with a base point, so Revit imports it as one
        /// vector unit. Reports what could not go (proxies, OLE, images).
        /// </summary>
        public static Dictionary<string, object> Wblock(Document doc, IDictionary<string, object> a)
        {
            var db = doc.Database;
            var path = Arg.GetString(a, "path") ?? Path.Combine(Path.GetTempPath(), "Bimbridge-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".dwg");
            if (!path.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("wblock: path must end in .dwg");
            var layers = Arg.GetStringList(a, "layers");
            var handles = new HashSet<string>(Arg.GetStringList(a, "handles"), StringComparer.OrdinalIgnoreCase);
            var window = a.TryGetValue("window", out var w) && w is List<object> wl && wl.Count == 4 ? wl.Select(Convert.ToDouble).ToArray() : null;
            if (layers.Count == 0 && handles.Count == 0 && window == null) throw new ArgumentException("wblock: give window=[x0,y0,x1,y1], layers= or handles=");
            var ids = new ObjectIdCollection();
            var skipped = new Dictionary<string, long>();
            Point3d basePt;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                foreach (var e in AcadRead.ModelEntities(tr, db))
                {
                    if (handles.Count > 0 && !handles.Contains(e.Handle.ToString())) continue;
                    if (layers.Count > 0 && !layers.Any(l => SymbolMap.Glob(l, e.Layer))) continue;
                    if (window != null)
                    {
                        Extents3d ex;
                        try { ex = e.GeometricExtents; } catch (Exception) { continue; }
                        if (ex.MinPoint.X < window[0] || ex.MinPoint.Y < window[1] || ex.MaxPoint.X > window[2] || ex.MaxPoint.Y > window[3]) continue;   // fully inside
                    }
                    if (e is ProxyEntity || e is Ole2Frame || e is RasterImage) { var k = e.GetType().Name; skipped[k] = skipped.TryGetValue(k, out var c) ? c + 1 : 1; continue; }
                    ids.Add(e.ObjectId);
                }
                basePt = a.ContainsKey("base") ? Pt(a["base"]) : window != null ? new Point3d(window[0], window[1], 0) : Point3d.Origin;
                tr.Commit();
            }
            if (ids.Count == 0) throw new ArgumentException("wblock: nothing matched (window must contain the objects completely)");
            using (doc.LockDocument())
            using (var outDb = db.Wblock(ids, basePt))
            {
                outDb.Insunits = db.Insunits;
                outDb.SaveAs(path, DwgVersion.Current);
            }
            return new Dictionary<string, object>
            {
                ["path"] = path, ["objects"] = (long)ids.Count, ["base"] = new List<object> { basePt.X, basePt.Y }, ["units"] = AcadRead.UnitName(db),
                ["left_out"] = skipped.ToDictionary(k => k.Key, k => (object)k.Value),
                ["next"] = "in Revit: act import_cad path=\"" + path + "\" view=<drafting or plan view> units=" + AcadRead.UnitName(db),
            };
        }
    }
}
