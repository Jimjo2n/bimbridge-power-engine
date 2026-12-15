// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Bimbridge.Engine;
using Bimbridge.Engine.Cad;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit
{
    /// <summary>
    /// 1.1 CAD → Revit (read-only): blocks of a linked/imported DWG as neutral symbols, unit check, alignment, the transfer
    /// plan (made of existing ops, to pass to "plan ops=…") and the post-transfer diff.
    /// </summary>
    public sealed partial class RequestHandler
    {
        // shortcut: Revit exposes the visible geometry and block names of an import, not attributes or dynamic properties;
        // with AutoCAD open, acad blocks gives those (the bridge passes them here as symbols=…).
        internal static List<CadSymbol> ReadImportSymbols(Document doc, ImportInstance cad, HashSet<string> layers, HashSet<string> blocks, int max)
        {
            var list = new List<CadSymbol>();
            string LayerOf(GeometryObject o) => (doc.GetElement(o.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.Name ?? "0";
            void AddCurves(GeometryElement g, Transform local, CadSymbol s)
            {
                foreach (var o in g)
                {
                    if (o is GeometryInstance nested) { AddCurves(nested.GetSymbolGeometry(), local.Multiply(nested.Transform), s); continue; }
                    var layer = LayerOf(o);
                    if (o is Arc arc && arc.IsBound)
                    {
                        var c = local.OfPoint(arc.Center);
                        var a0 = Angle(local.OfVector(arc.XDirection));
                        var p0 = arc.GetEndParameter(0) * 180 / Math.PI; var p1 = arc.GetEndParameter(1) * 180 / Math.PI;
                        var ccw = local.OfVector(arc.Normal).Z >= 0;   // a mirrored block flips the arc direction
                        var start = ccw ? a0 + p0 : a0 - p1; var sweep = p1 - p0;
                        s.Curves.Add(new CadCurve { Kind = "arc", Center = new[] { c.X, c.Y }, Radius = arc.Radius * local.BasisX.GetLength(), Start = start, End = start + sweep, Layer = layer });
                    }
                    else if (o is Arc full)
                    {
                        var c = local.OfPoint(full.Center);
                        s.Curves.Add(new CadCurve { Kind = "circle", Center = new[] { c.X, c.Y }, Radius = full.Radius * local.BasisX.GetLength(), Layer = layer });
                    }
                    else if (o is Line ln)
                    {
                        var p0 = local.OfPoint(ln.GetEndPoint(0)); var p1 = local.OfPoint(ln.GetEndPoint(1));
                        s.Curves.Add(new CadCurve { Kind = "line", Points = new[] { p0.X, p0.Y, p1.X, p1.Y }, Layer = layer });
                    }
                    else if (o is PolyLine pl)
                        s.Curves.Add(new CadCurve { Kind = "pline", Points = pl.GetCoordinates().Select(local.OfPoint).SelectMany(p => new[] { p.X, p.Y }).ToArray(), Layer = layer });
                    else if (o is Curve cv)
                        s.Curves.Add(new CadCurve { Kind = "pline", Points = cv.Tessellate().Select(local.OfPoint).SelectMany(p => new[] { p.X, p.Y }).ToArray(), Layer = layer });
                }
            }
            void Walk(GeometryElement g, Transform tr, int depth)
            {
                foreach (var o in g)
                {
                    if (!(o is GeometryInstance gi)) continue;
                    var total = tr.Multiply(gi.Transform);
                    if (depth == 0) { Walk(gi.GetSymbolGeometry(), total, 1); continue; }   // the import itself
                    var name = BlockName(doc, gi);
                    if (blocks.Count > 0 && !blocks.Any(b => SymbolMap.Glob(b, name))) continue;
                    var layer = LayerOf(gi);
                    if (layers.Count > 0 && !layers.Any(l => SymbolMap.Glob(l, layer))) continue;
                    if (list.Count >= max) return;
                    var det = total.BasisX.X * total.BasisY.Y - total.BasisX.Y * total.BasisY.X;
                    var s = new CadSymbol
                    {
                        Block = name, Layer = layer, X = total.Origin.X, Y = total.Origin.Y, Rotation = Angle(total.BasisX),
                        ScaleX = 1, ScaleY = det < 0 ? -1 : 1, Source = "revit:" + Ids.ToLong(cad.Id),
                        Handle = Ids.ToLong(cad.Id) + "#" + list.Count.ToString(CultureInfo.InvariantCulture),
                    };
                    // curves block-local, in model feet (Revit already applied the import units): ScaleX=1 keeps them as they are
                    var unrotate = Transform.CreateRotation(XYZ.BasisZ, -Angle(total.BasisX) * Math.PI / 180);
                    var toLocal = unrotate.Multiply(Transform.CreateTranslation(-total.Origin)).Multiply(total);
                    if (det < 0) toLocal = Transform.CreateReflection(Plane.CreateByNormalAndOrigin(XYZ.BasisY, XYZ.Zero)).Multiply(toLocal);
                    AddCurves(gi.GetSymbolGeometry(), toLocal, s);
                    var pts = s.Curves.SelectMany(c => c.Samples()).Select(p => total.Origin + RotateZ(p[0], p[1] * (det < 0 ? -1 : 1), Angle(total.BasisX))).ToList();
                    if (pts.Count > 0) s.Box = new[] { pts.Min(p => p.X), pts.Min(p => p.Y), pts.Max(p => p.X), pts.Max(p => p.Y) };
                    list.Add(s);
                }
            }
            Walk(cad.get_Geometry(new Options()), Transform.Identity, 0);
            return list;
        }

        private static string BlockName(Document doc, GeometryInstance gi)
        {
#if REVIT2023_OR_GREATER
            try { return doc.GetElement(gi.GetSymbolGeometryId().SymbolId)?.Name ?? "block"; } catch (Exception) { return "block"; }
#else
            return gi.Symbol?.Name ?? "block";
#endif
        }

        private static XYZ RotateZ(double x, double y, double deg)
        {
            var r = deg * Math.PI / 180;
            return new XYZ(x * Math.Cos(r) - y * Math.Sin(r), x * Math.Sin(r) + y * Math.Cos(r), 0);
        }

        private static double Angle(XYZ v) { var a = Math.Atan2(v.Y, v.X) * 180 / Math.PI; return a < 0 ? a + 360 : a; }

        private static ImportInstance OneImport(Document doc, Request request, string what)
        {
            var ids = IdArgs(request);
            if (ids.Count != 1) throw new QueryException(what + ": ids= one linked or imported DWG (cat links lists them)");
            return doc.GetElement(Ids.ToId(ids[0])) as ImportInstance ?? throw new QueryException(what + ": " + ids[0] + " is not a CAD link or import");
        }

        private static HashSet<string> Set(Request r, string key) => new HashSet<string>(Arg.GetStringList(r.Args, key), StringComparer.OrdinalIgnoreCase);

        /// <summary>chk cad_symbols ids=&lt;DWG&gt; [layers=…] [blocks=…] [geometry=false]: visible block instances of a linked/imported DWG.</summary>
        private Task<Response> CadSymbolsCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var cad = OneImport(doc, request, "cad_symbols");
            var max = (int)(Arg.GetLong(request.Args, "max") ?? 2000);
            var syms = ReadImportSymbols(doc, cad, Set(request, "layers"), Set(request, "blocks"), max);
            var geometry = Arg.GetBool(request.Args, "geometry") ?? true;
            var byBlock = syms.GroupBy(s => s.Block).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => (object)(long)g.Count());
            return new Dictionary<string, object>
            {
                ["source"] = "revit import " + Ids.ToLong(cad.Id), ["units"] = "model feet (Revit applied the import units)",
                ["count"] = (long)syms.Count, ["truncated"] = syms.Count >= max, ["by_block"] = byBlock,
                ["extents_ft"] = Math.Round(XferRequest.Extents(syms), 3),
                ["symbols"] = syms.Select(s => (object)s.ToJson(geometry)).ToList(),
                ["limits"] = "attributes, dynamic properties and texts are not visible through Revit: with AutoCAD open use acad blocks",
                ["next"] = "chk xfer ids=<same DWG> map=… view=… (or symbols=… from acad blocks)",
            };
        });

        private static List<CadSymbol> XferSymbols(Document doc, Request request, string what, out string declaredUnits, out CadAlignment link)
        {
            declaredUnits = Arg.GetString(request.Args, "declared_units");
            link = null;
            var given = XferRequest.Symbols(request.Args);
            if (Arg.GetString(request.Args, "link") is string linkId && long.TryParse(linkId, out var lid))
            {
                var li = doc.GetElement(Ids.ToId(lid)) as ImportInstance ?? throw new QueryException(what + ": link=" + lid + " is not a CAD link or import");
                var tr = li.GetTotalTransform();
                // drawing → model: DWG units become feet through units=, then the import's rotation and origin
                link = CadAlignment.FromLink(1, Angle(tr.BasisX), tr.Origin.X, tr.Origin.Y);
            }
            if (given != null) return given;
            var cad = OneImport(doc, request, what);
            declaredUnits = null; // already model feet
            return ReadImportSymbols(doc, cad, Set(request, "layers"), Set(request, "blocks"), (int)(Arg.GetLong(request.Args, "max") ?? 2000));
        }

        /// <summary>chk xfer_units: is the declared unit plausible for what is drawn? (field report: mm declared, metres drawn).</summary>
        private Task<Response> XferUnitsCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var syms = XferSymbols(doc, request, "xfer_units", out var declared, out _);
            var extents = XferRequest.Extents(syms);
            if (declared == null)
            {
                // symbols read through Revit are in feet, but the import may have used the wrong unit: give import_units= to check it
                var importUnits = Arg.GetString(request.Args, "import_units");
                if (importUnits != null && CadUnits.FeetPer.TryGetValue(importUnits, out var f))
                {
                    var r = CadUnits.Check(importUnits, extents / f);
                    r["fix"] = (bool)r["mismatch"] ? "reimport the DWG with units " + r["suggested"] + " (doc action=import_cad … units=" + r["suggested"] + ")" : "none";
                    return r;
                }
                var ft = CadUnits.Check("ft", extents);
                ft["note"] = "symbols come from a Revit import (already feet); pass import_units=<unit used when importing> to check the import itself";
                return ft;
            }
            return CadUnits.Check(declared, extents);
        });

        /// <summary>chk xfer: preview + existing ops for "plan ops=…". Nothing is created here.</summary>
        private Task<Response> XferCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var syms = XferSymbols(doc, request, "xfer", out var declared, out var link);
            SymbolMap map;
            try { map = XferRequest.Map(request.Args); } catch (ArgumentException ex) { throw new QueryException("xfer: " + ex.Message); }
            var fpu = XferRequest.FeetPerUnit(request.Args, declared);
            var t = XferRequest.Alignment(request.Args, fpu, link, out var alignReport);
            Dictionary<string, object> plan;
            try { plan = XferPlanner.Plan(syms, map, t, XferRequest.Options(request.Args)); }
            catch (ArgumentException ex) { throw new QueryException("xfer: " + ex.Message); }
            var preview = (Dictionary<string, object>)plan["preview"];
            preview["units"] = declared != null ? CadUnits.Check(declared, XferRequest.Extents(syms)) : (object)"model feet";
            if (alignReport != null) preview["alignment"] = alignReport;
            return plan;
        });

        /// <summary>chk xfer_diff: after the commit, what the DWG has vs what Revit has (missing / extra / wrong type / displaced).</summary>
        private Task<Response> XferDiffCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var syms = XferSymbols(doc, request, "xfer_diff", out var declared, out var link);
            var map = XferRequest.Map(request.Args);
            var t = XferRequest.Alignment(request.Args, XferRequest.FeetPerUnit(request.Args, declared), link, out _);
            var expected = new List<XferDiff.Item>();
            foreach (var s in syms)
            {
                var r = map.Find(s);
                if (r == null || r.To != "family" && r.To != "detail_component") continue;
                var off = s.InsertOffset * t.Scale;
                var a = r.Anchor == "visible_center" || r.Anchor == "auto" && s.Box != null && off > 0.5 ? s.VisibleCenter : new[] { s.X, s.Y };
                var p = t.Apply(a[0], a[1]);
                expected.Add(new XferDiff.Item { Id = s.Handle ?? s.Block, Type = r.Type, X = p[0], Y = p[1] });
            }
            var types = new HashSet<string>(expected.Select(e => e.Type), StringComparer.OrdinalIgnoreCase);
            var actual = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                .Select(fi => (fi, name: fi.Symbol.FamilyName + ": " + fi.Symbol.Name))
                .Where(x => types.Contains(x.name) && x.fi.Location is LocationPoint)
                .Select(x => { var lp = ((LocationPoint)x.fi.Location).Point; return new XferDiff.Item { Id = Ids.ToLong(x.fi.Id).ToString(CultureInfo.InvariantCulture), Type = x.name, X = lp.X, Y = lp.Y }; })
                .ToList();
            var tol = OpCatalog.Length(request.Args, "tolerance", "xfer_diff") ?? 0.1;
            var radius = OpCatalog.Length(request.Args, "radius", "xfer_diff") ?? 3;
            return XferDiff.Compare(expected, actual, tol, radius);
        });
    }
}
