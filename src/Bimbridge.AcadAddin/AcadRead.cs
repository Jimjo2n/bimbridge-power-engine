// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Bimbridge.Engine.Cad;
using Bimbridge.Protocol;

namespace Bimbridge.AcadAddin
{
    /// <summary>Reads of the active drawing: context, layers, block definitions, entities, scales, layouts, styles, xrefs, symbols.</summary>
    internal static class AcadRead
    {
        public static string UnitName(Database db) => CadUnits.FromInsunits((long)db.Insunits) ?? "unitless";

        public static Dictionary<string, object> Context(Document doc)
        {
            var db = doc.Database;
            return new Dictionary<string, object>
            {
                ["drawing"] = doc.Name, ["units"] = UnitName(db), ["insunits"] = (long)db.Insunits,
                ["extents"] = new List<object> { R(db.Extmin.X), R(db.Extmin.Y), R(db.Extmax.X), R(db.Extmax.Y) },
                ["layout"] = LayoutManager.Current.CurrentLayout,
                ["open_drawings"] = Autodesk.AutoCAD.ApplicationServices.Core.Application.DocumentManager.Cast<Document>().Select(d => (object)d.Name).ToList(),
            };
        }

        internal static double R(double v) => Math.Round(v, 6);

        internal static string BlockName(Transaction tr, BlockReference br) =>
            br.IsDynamicBlock ? ((BlockTableRecord)tr.GetObject(br.DynamicBlockTableRecord, OpenMode.ForRead)).Name : br.Name;

        public static Dictionary<string, object> Query(Document doc, IDictionary<string, object> a)
        {
            var db = doc.Database;
            var kind = (Arg.GetString(a, "kind") ?? "layers").ToLowerInvariant();
            var max = (int)(Arg.GetLong(a, "max") ?? 500);
            var rows = new List<object>();
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                switch (kind)
                {
                    case "layers":
                    {
                        var counts = CountByLayer(tr, db);
                        foreach (ObjectId id in (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead))
                        {
                            var l = (LayerTableRecord)tr.GetObject(id, OpenMode.ForRead);
                            var lt = (LinetypeTableRecord)tr.GetObject(l.LinetypeObjectId, OpenMode.ForRead);
                            rows.Add(new Dictionary<string, object>
                            {
                                ["name"] = l.Name, ["on"] = !l.IsOff, ["frozen"] = l.IsFrozen, ["locked"] = l.IsLocked,
                                ["color"] = l.Color.ColorNameForDisplay, ["linetype"] = lt.Name, ["lineweight"] = l.LineWeight.ToString(),
                                ["plot"] = l.IsPlottable, ["objects"] = counts.TryGetValue(l.Name, out var n) ? n : 0L,
                            });
                        }
                        break;
                    }
                    case "blocks":
                    {
                        var used = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                        foreach (var br in ModelEntities(tr, db).OfType<BlockReference>()) { var n = BlockName(tr, br); used[n] = used.TryGetValue(n, out var c) ? c + 1 : 1; }
                        foreach (ObjectId id in (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead))
                        {
                            var b = (BlockTableRecord)tr.GetObject(id, OpenMode.ForRead);
                            if (b.IsLayout || b.IsAnonymous || b.IsFromExternalReference) continue;
                            var attrs = b.Cast<ObjectId>().Select(x => tr.GetObject(x, OpenMode.ForRead)).OfType<AttributeDefinition>().Where(x => !x.Constant).Select(x => (object)x.Tag).ToList();
                            rows.Add(new Dictionary<string, object>
                            {
                                ["name"] = b.Name, ["dynamic"] = b.IsDynamicBlock, ["annotative"] = b.Annotative == AnnotativeStates.True,
                                ["attributes"] = attrs, ["instances"] = used.TryGetValue(b.Name, out var u) ? u : 0L,
                                ["units"] = b.Units.ToString(),
                            });
                        }
                        break;
                    }
                    case "entities":
                    {
                        var layers = Arg.GetStringList(a, "layers");
                        var types = Arg.GetStringList(a, "types");
                        foreach (var e in ModelEntities(tr, db))
                        {
                            if (layers.Count > 0 && !layers.Any(l => SymbolMap.Glob(l, e.Layer))) continue;
                            var t = e.GetType().Name;
                            if (types.Count > 0 && !types.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase))) continue;
                            if (rows.Count >= max) break;
                            var row = new Dictionary<string, object> { ["handle"] = e.Handle.ToString(), ["type"] = t, ["layer"] = e.Layer };
                            try { var ex = e.GeometricExtents; row["box"] = new List<object> { R(ex.MinPoint.X), R(ex.MinPoint.Y), R(ex.MaxPoint.X), R(ex.MaxPoint.Y) }; } catch (Exception) { }
                            if (e is DBText dt) row["text"] = dt.TextString;
                            if (e is MText mt) row["text"] = mt.Text;
                            if (e is BlockReference br) row["block"] = BlockName(tr, br);
                            rows.Add(row);
                        }
                        break;
                    }
                    case "scales":
                    {
                        var ocm = db.ObjectContextManager;
                        var cc = ocm.GetContextCollection("ACDB_ANNOTATIONSCALES");
                        foreach (ObjectContext c in cc)
                        {
                            var s = c as AnnotationScale;
                            if (s == null) continue;
                            rows.Add(new Dictionary<string, object> { ["name"] = s.Name, ["paper"] = s.PaperUnits, ["drawing"] = s.DrawingUnits, ["current"] = db.Cannoscale.Name == s.Name });
                        }
                        break;
                    }
                    case "layouts":
                    {
                        var dict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
                        foreach (DBDictionaryEntry de in dict)
                        {
                            var lay = (Layout)tr.GetObject(de.Value, OpenMode.ForRead);
                            var vps = new List<object>();
                            foreach (ObjectId vid in lay.GetViewports())
                            {
                                var vp = (Viewport)tr.GetObject(vid, OpenMode.ForRead);
                                if (vp.Number == 1) continue;   // the paper-space viewport itself
                                vps.Add(new Dictionary<string, object> { ["handle"] = vp.Handle.ToString(), ["scale"] = vp.CustomScale > 0 ? "1:" + R(1 / vp.CustomScale).ToString(CultureInfo.InvariantCulture) : "?", ["locked"] = vp.Locked });
                            }
                            rows.Add(new Dictionary<string, object> { ["name"] = lay.LayoutName, ["paper_mm"] = new List<object> { R(lay.PlotPaperSize.X), R(lay.PlotPaperSize.Y) }, ["viewports"] = vps });
                        }
                        break;
                    }
                    case "styles":
                    {
                        foreach (ObjectId id in (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead))
                        { var t = (TextStyleTableRecord)tr.GetObject(id, OpenMode.ForRead); rows.Add(new Dictionary<string, object> { ["kind"] = "text", ["name"] = t.Name, ["font"] = t.FileName, ["height"] = R(t.TextSize), ["annotative"] = t.Annotative == AnnotativeStates.True }); }
                        foreach (ObjectId id in (DimStyleTable)tr.GetObject(db.DimStyleTableId, OpenMode.ForRead))
                        { var d = (DimStyleTableRecord)tr.GetObject(id, OpenMode.ForRead); rows.Add(new Dictionary<string, object> { ["kind"] = "dimension", ["name"] = d.Name, ["scale"] = R(d.Dimscale), ["annotative"] = d.Annotative == AnnotativeStates.True }); }
                        foreach (DBDictionaryEntry de in (DBDictionary)tr.GetObject(db.MLeaderStyleDictionaryId, OpenMode.ForRead))
                            rows.Add(new Dictionary<string, object> { ["kind"] = "multileader", ["name"] = de.Key });
                        break;
                    }
                    case "xrefs":
                    {
                        var g = db.GetHostDwgXrefGraph(true);
                        for (var i = 1; i < g.NumNodes; i++)
                        {
                            var n = g.GetXrefNode(i);
                            rows.Add(new Dictionary<string, object> { ["name"] = n.Name, ["status"] = n.XrefStatus.ToString(), ["nested"] = n.IsNested });
                        }
                        break;
                    }
                    default: throw new ArgumentException("query kind=layers|blocks|entities|scales|layouts|styles|xrefs");
                }
                tr.Commit();
            }
            return new Dictionary<string, object> { ["kind"] = kind, ["count"] = (long)rows.Count, ["rows"] = rows, ["truncated"] = rows.Count >= max && kind == "entities" };
        }

        internal static IEnumerable<Entity> ModelEntities(Transaction tr, Database db)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId id in ms) if (tr.GetObject(id, OpenMode.ForRead) is Entity e) yield return e;
        }

        private static Dictionary<string, long> CountByLayer(Transaction tr, Database db)
        {
            var d = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in ModelEntities(tr, db)) d[e.Layer] = d.TryGetValue(e.Layer, out var n) ? n + 1 : 1;
            return d;
        }

        /// <summary>
        /// Field report 1: the visible state of each block — exploded through its current dynamic state, keeping only entities that are
        /// visible (Visible flag, layer on and thawed), as block-local curves plus extents, attributes and dynamic properties.
        /// </summary>
        public static Dictionary<string, object> Symbols(Document doc, IDictionary<string, object> a)
        {
            var db = doc.Database;
            var max = (int)(Arg.GetLong(a, "max") ?? 2000);
            var geometry = Arg.GetBool(a, "geometry") ?? true;
            var layers = Arg.GetStringList(a, "layers");
            var blocks = Arg.GetStringList(a, "blocks");
            var handles = new HashSet<string>(Arg.GetStringList(a, "handles"), StringComparer.OrdinalIgnoreCase);
            var window = a.TryGetValue("window", out var w) && w is List<object> wl && wl.Count == 4 ? wl.Select(Convert.ToDouble).ToArray() : null;
            if (Arg.GetBool(a, "marked") == true)
            {
                var marked = AcadMarks.Load(doc.Name);
                if (marked.Count == 0) throw new ArgumentException("marked=true but no block is marked in this drawing: ask the person to use BIMBRIDGE › Send to Revit (BIMBRIDGE_MARCAR)");
                foreach (var h in marked) handles.Add(h);
            }
            if (Arg.GetBool(a, "selected") == true)
            {
                var sel = doc.Editor.SelectImplied();
                if (sel.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK || sel.Value == null)
                    throw new ArgumentException("selected=true but nothing is selected in AutoCAD: select the block(s) first (without a running command)");
                foreach (var id in sel.Value.GetObjectIds()) handles.Add(id.Handle.ToString());
            }
            var list = new List<CadSymbol>();
            var skipped = new Dictionary<string, long>();
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var hidden = HiddenLayers(tr, db);
                foreach (var br in ModelEntities(tr, db).OfType<BlockReference>())
                {
                    if (list.Count >= max) break;
                    if (handles.Count > 0 && !handles.Contains(br.Handle.ToString())) continue;
                    var name = BlockName(tr, br);
                    if (blocks.Count > 0 && !blocks.Any(b => SymbolMap.Glob(b, name))) continue;
                    if (layers.Count > 0 && !layers.Any(l => SymbolMap.Glob(l, br.Layer))) continue;
                    if (hidden.Contains(br.Layer) || !br.Visible) { Bump(skipped, "hidden layer or invisible"); continue; }
                    var s = new CadSymbol
                    {
                        Handle = br.Handle.ToString(), Block = name, Layer = br.Layer, X = br.Position.X, Y = br.Position.Y,
                        Rotation = br.Rotation * 180 / Math.PI, ScaleX = br.ScaleFactors.X, ScaleY = br.ScaleFactors.Y, Source = "acad:" + doc.Name,
                    };
                    foreach (ObjectId aid in br.AttributeCollection)
                        if (tr.GetObject(aid, OpenMode.ForRead) is AttributeReference ar && !ar.Invisible) s.Attributes[ar.Tag] = ar.TextString;
                    if (br.IsDynamicBlock)
                        foreach (DynamicBlockReferenceProperty p in br.DynamicBlockReferencePropertyCollection)
                            if (p.PropertyName != "Origin") s.Dynamic[p.PropertyName] = Convert.ToString(p.Value, CultureInfo.InvariantCulture);
                    var inv = br.BlockTransform.Inverse();
                    var ext = new Extents3d(); var any = false;
                    foreach (var e in VisibleParts(tr, br, hidden))
                    {
                        try { ext.AddExtents(e.GeometricExtents); any = true; } catch (Exception) { }
                        if (geometry)
                        {
                            using (var local = e.GetTransformedCopy(inv)) AddGeometry(local, s);
                        }
                        e.Dispose();
                    }
                    if (any) s.Box = new[] { ext.MinPoint.X, ext.MinPoint.Y, ext.MaxPoint.X, ext.MaxPoint.Y };
                    if (window != null && s.Box != null && (s.Box[2] < window[0] || s.Box[0] > window[2] || s.Box[3] < window[1] || s.Box[1] > window[3])) continue;
                    list.Add(s);
                }
                tr.Commit();
            }
            var units = UnitName(db);
            return new Dictionary<string, object>
            {
                ["drawing"] = doc.Name, ["units"] = units, ["count"] = (long)list.Count, ["truncated"] = list.Count >= max,
                ["by_block"] = list.GroupBy(s => s.Block).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => (object)(long)g.Count()),
                ["insert_far_from_symbol"] = list.Where(s => s.Box != null && s.InsertOffset > Math.Max(s.VisibleSize, 1e-9)).Select(s => (object)new Dictionary<string, object> { ["handle"] = s.Handle, ["block"] = s.Block, ["offset"] = R(s.InsertOffset) }).Take(100).ToList(),
                ["units_check"] = CadUnits.Check(units == "unitless" ? null : units, R(db.Extmax.X - db.Extmin.X) > R(db.Extmax.Y - db.Extmin.Y) ? db.Extmax.X - db.Extmin.X : db.Extmax.Y - db.Extmin.Y),
                ["skipped"] = skipped.ToDictionary(k => k.Key, k => (object)k.Value),
                ["symbols"] = list.Select(s => (object)s.ToJson(geometry)).ToList(),
                ["next"] = "xfer to_revit (the bridge passes these symbols to Revit with your map), or chk xfer symbols=… in Revit",
            };
        }

        private static HashSet<string> HiddenLayers(Transaction tr, Database db)
        {
            var h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ObjectId id in (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead))
            {
                var l = (LayerTableRecord)tr.GetObject(id, OpenMode.ForRead);
                if (l.IsOff || l.IsFrozen) h.Add(l.Name);
            }
            return h;
        }

        /// <summary>Exploded parts in the current dynamic state, nested blocks flattened, invisible parts dropped. Caller disposes.</summary>
        private static IEnumerable<Entity> VisibleParts(Transaction tr, BlockReference br, HashSet<string> hidden, int depth = 0)
        {
            var parts = new DBObjectCollection();
            try { br.Explode(parts); } catch (Exception) { yield break; }
            foreach (DBObject o in parts)
            {
                if (!(o is Entity e)) { o.Dispose(); continue; }
                // layer "0" inside a block takes the block's layer
                var layer = e.Layer == "0" ? br.Layer : e.Layer;
                if (!e.Visible || hidden.Contains(layer) || e is AttributeDefinition) { e.Dispose(); continue; }
                if (e is BlockReference nested && depth < 8)
                {
                    foreach (var x in VisibleParts(tr, nested, hidden, depth + 1)) yield return x;
                    e.Dispose();
                    continue;
                }
                yield return e;
            }
        }

        private static void AddGeometry(Entity e, CadSymbol s)
        {
            switch (e)
            {
                case Line l: s.Curves.Add(new CadCurve { Kind = "line", Points = new[] { l.StartPoint.X, l.StartPoint.Y, l.EndPoint.X, l.EndPoint.Y }, Layer = l.Layer }); break;
                case Arc a:
                {
                    var ccw = a.Normal.Z >= 0;
                    var a0 = a.StartAngle * 180 / Math.PI; var a1 = a.EndAngle * 180 / Math.PI;
                    s.Curves.Add(ccw ? new CadCurve { Kind = "arc", Center = new[] { a.Center.X, a.Center.Y }, Radius = a.Radius, Start = a0, End = a1, Layer = a.Layer }
                                     : new CadCurve { Kind = "arc", Center = new[] { a.Center.X, a.Center.Y }, Radius = a.Radius, Start = 180 - a1, End = 180 - a0, Layer = a.Layer });
                    break;
                }
                case Circle c: s.Curves.Add(new CadCurve { Kind = "circle", Center = new[] { c.Center.X, c.Center.Y }, Radius = c.Radius, Layer = c.Layer }); break;
                case Polyline p: s.Curves.Add(new CadCurve { Kind = "pline", Points = PolyPoints(p), Closed = p.Closed, Layer = p.Layer }); break;
                case Hatch h when h.IsSolidFill:
                    for (var i = 0; i < h.NumberOfLoops; i++)
                    {
                        var loop = h.GetLoopAt(i);
                        if (!loop.IsPolyline) continue;   // shortcut: only polyline loops become fills, edge loops are skipped
                        var pts = loop.Polyline.Cast<BulgeVertex>().SelectMany(v => new[] { v.Vertex.X, v.Vertex.Y }).ToArray();
                        s.Curves.Add(new CadCurve { Kind = "fill", Points = pts, Closed = true, Layer = h.Layer });
                    }
                    break;
                case DBText t: s.Texts.Add(new CadText { Text = t.TextString, X = t.Position.X, Y = t.Position.Y, Height = t.Height, Rotation = t.Rotation * 180 / Math.PI, Justify = t.Justify.ToString() }); break;
                case MText m: s.Texts.Add(new CadText { Text = m.Text, X = m.Location.X, Y = m.Location.Y, Height = m.TextHeight, Rotation = m.Rotation * 180 / Math.PI, Justify = m.Attachment.ToString() }); break;
                case Curve cv:
                {
                    // ellipses, splines, 2D/3D polylines: sampled
                    var pts = new List<double>();
                    try
                    {
                        var n = 32;
                        for (var i = 0; i <= n; i++)
                        {
                            var p = cv.GetPointAtParameter(cv.StartParam + (cv.EndParam - cv.StartParam) * i / n);
                            pts.Add(p.X); pts.Add(p.Y);
                        }
                    }
                    catch (Exception) { }
                    if (pts.Count >= 4) s.Curves.Add(new CadCurve { Kind = "pline", Points = pts.ToArray(), Closed = cv.Closed, Layer = cv.Layer });
                    break;
                }
            }
        }

        /// <summary>Lightweight polyline vertices, with bulge arcs sampled every 15°.</summary>
        internal static double[] PolyPoints(Polyline p)
        {
            var pts = new List<double>();
            var n = p.NumberOfVertices;
            for (var i = 0; i < n; i++)
            {
                var a = p.GetPoint2dAt(i);
                pts.Add(a.X); pts.Add(a.Y);
                var bulge = p.GetBulgeAt(i);
                if (Math.Abs(bulge) < 1e-9 || (!p.Closed && i == n - 1)) continue;
                var b = p.GetPoint2dAt((i + 1) % n);
                var theta = 4 * Math.Atan(bulge);
                var chord = a.GetDistanceTo(b);
                var r = chord / (2 * Math.Sin(Math.Abs(theta) / 2));
                var mid = new Point2d((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                var h = Math.Sqrt(Math.Max(0, r * r - chord * chord / 4)) * Math.Sign(bulge) * (Math.Abs(theta) > Math.PI ? -1 : 1);
                var dir = (b - a).GetNormal();
                var c = new Point2d(mid.X - dir.Y * h, mid.Y + dir.X * h);
                var start = Math.Atan2(a.Y - c.Y, a.X - c.X);
                var steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(theta) / (Math.PI / 12)));
                for (var k = 1; k < steps; k++)
                {
                    var ang = start + theta * k / steps;
                    pts.Add(c.X + r * Math.Cos(ang)); pts.Add(c.Y + r * Math.Sin(ang));
                }
            }
            return pts.ToArray();
        }

        private static void Bump(Dictionary<string, long> d, string k) => d[k] = d.TryGetValue(k, out var v) ? v + 1 : 1;
    }
}
