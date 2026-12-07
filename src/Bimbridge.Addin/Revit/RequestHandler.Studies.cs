// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Bimbridge.Addin.Revit.Families;
using Bimbridge.Engine;
using Bimbridge.Engine.Qa;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit
{
    /// <summary>1.0: read-only checks ownership (worksharing), lighting_calc (lumen-method study) and quantities.</summary>
    public sealed partial class RequestHandler
    {
        /// <summary>Runs a read on the Revit thread against the target document; OpFail/QueryException become an invalid response.</summary>
        private async Task<Response> ReadCheck(Request request, CancellationToken ct, Func<Document, Dictionary<string, object>> read)
        {
            Dictionary<string, object> data = null;
            string error = null;
            var work = await RunMain((app, watch, budget) =>
            {
                var doc = DocTarget.Resolve(app, out error);
                if (doc == null) return true;
                try { data = read(doc); }
                catch (OpFail ex) { error = ex.Message; }
                catch (QueryException ex) { error = ex.Message; }
                catch (ArgumentException ex) { error = ex.Message; }
                return true;
            }, highPriority: true, busyAfter: TimeSpan.FromMilliseconds(_config.BusyAfterMs), ct: ct).ConfigureAwait(false);
            if (!work.Ok) return FromWork(request.Id, work);
            if (error != null) return Response.Fail(request.Id, Status.Invalid, error);
            return new Response { Id = request.Id, Data = data };
        }

        private static List<long> IdArgs(Request request) =>
            Arg.GetStringList(request.Args, "ids").Select(s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1).Where(v => v > 0).ToList();

        private Task<Response> OwnershipCheck(Request request, CancellationToken ct)
        {
            var ids = IdArgs(request);
            if (ids.Count == 0) return Task.FromResult(Response.Fail(request.Id, Status.Invalid, "ownership: give ids= (or a $set)"));
            return ReadCheck(request, ct, doc => CollabOps.Ownership(doc, ids));
        }

        private Task<Response> LightingCalcCheck(Request request, CancellationToken ct)
        {
            var a = request.Args;
            var uf = OpCatalog.Number(a, "uf", "lighting_calc") ?? 0.6;
            var mf = OpCatalog.Number(a, "mf", "lighting_calc") ?? 0.8;
            var target = OpCatalog.Number(a, "target_lux", "lighting_calc");
            var fluxParam = Arg.GetString(a, "flux_param");
            var levels = Arg.GetStringList(a, "lvl");
            return ReadCheck(request, ct, doc =>
            {
                var rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).Cast<SpatialElement>()
                    .Where(r => r.Location != null && (levels.Count == 0 || levels.Any(l => string.Equals(l, r.Level?.Name, StringComparison.OrdinalIgnoreCase))))
                    .Select(r => new LightingStudy.Room { Id = Ids.ToLong(r.Id), Name = r.Name, Number = r.Number, AreaFt2 = r.Area }).ToList();
                var wanted = new HashSet<long>(rooms.Select(r => r.Id));
                var flux = new Dictionary<long, List<double>>();
                int outside = 0, noFlux = 0;
                foreach (var fi in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_LightingFixtures).WhereElementIsNotElementType().OfType<FamilyInstance>())
                {
                    var lm = Flux(doc, fi, fluxParam);
                    if (lm == null) { noFlux++; continue; }
                    var room = RoomOf(doc, fi);
                    if (room == null) { outside++; continue; }
                    var rid = Ids.ToLong(room.Id);
                    if (!wanted.Contains(rid)) continue;
                    if (!flux.TryGetValue(rid, out var l)) flux[rid] = l = new List<double>();
                    l.Add(lm.Value);
                }
                return LightingStudy.Report(rooms, flux, uf, mf, target, outside, noFlux);
            });
        }

        /// <summary>Lumens of a fixture: the named parameter (instance, then type), else Revit's photometric luminous flux.</summary>
        private static double? Flux(Document doc, FamilyInstance fi, string name)
        {
            Parameter Find(Element e) => e == null ? null : name != null ? e.LookupParameter(name) : e.get_Parameter(BuiltInParameter.FBX_LIGHT_LIMUNOUS_FLUX);
            var p = Find(fi) ?? Find(doc.GetElement(fi.GetTypeId()));
            if (p == null || !p.HasValue) return null;
            var v = p.StorageType == StorageType.Double ? p.AsDouble() : p.StorageType == StorageType.Integer ? p.AsInteger() : (double?)null;
            return v > 0 ? v : null;
        }

        /// <summary>Room of a fixture; ceiling fixtures sit above the room volume, so the point is also tried 1 ft above its level.</summary>
        private static Room RoomOf(Document doc, FamilyInstance fi)
        {
            if (fi.Room != null) return fi.Room;
            var p = WriteKitLocation(fi);
            if (p == null) return null;
            var lvl = doc.GetElement(fi.LevelId) as Level;
            return doc.GetRoomAtPoint(p) ?? (lvl == null ? null : doc.GetRoomAtPoint(new XYZ(p.X, p.Y, lvl.Elevation + 1)));
        }

        private static XYZ WriteKitLocation(Element e) => Writes.WriteKit.LocationOf(e);

        private Task<Response> QuantitiesCheck(Request request, CancellationToken ct)
        {
            var ids = IdArgs(request);
            var cats = Arg.GetStringList(request.Args, "cats");
            return ReadCheck(request, ct, doc =>
            {
                IEnumerable<Element> elems;
                if (ids.Count > 0) elems = ids.Select(i => doc.GetElement(Ids.ToId(i))).Where(e => e != null);
                else
                {
                    if (cats.Count == 0) throw new QueryException("quantities: give ids= or cats=");
                    var catIds = cats.Select(n => Writes.WriteKit.CategoryByName(doc, n)?.Id ?? throw new QueryException("quantities: unknown category '" + n + "'")).ToList();
                    elems = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(catIds)).WhereElementIsNotElementType();
                }
                var rows = new Dictionary<string, double[]>(StringComparer.Ordinal);
                foreach (var e in elems)
                {
                    var key = (e.Category?.Name ?? "?") + " | " + Writes.WriteKit.TypeName(doc, e);
                    if (!rows.TryGetValue(key, out var q)) rows[key] = q = new double[4];
                    q[0]++;
                    q[1] += Sum(e, BuiltInParameter.CURVE_ELEM_LENGTH, BuiltInParameter.INSTANCE_LENGTH_PARAM);
                    q[2] += Sum(e, BuiltInParameter.HOST_AREA_COMPUTED);
                    q[3] += Sum(e, BuiltInParameter.HOST_VOLUME_COMPUTED);
                }
                return new Dictionary<string, object>
                {
                    ["units"] = "length ft, area ft2, volume ft3",
                    ["rows"] = rows.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (object)new Dictionary<string, object>
                    {
                        ["category_type"] = k.Key, ["count"] = (long)k.Value[0], ["length"] = Math.Round(k.Value[1], 3), ["area"] = Math.Round(k.Value[2], 3), ["volume"] = Math.Round(k.Value[3], 3),
                    }).ToList(),
                };
            });
        }

        private static double Sum(Element e, params BuiltInParameter[] bips)
        {
            foreach (var b in bips)
            {
                var p = e.get_Parameter(b);
                if (p != null && p.HasValue && p.StorageType == StorageType.Double) return p.AsDouble();
            }
            return 0;
        }

        /// <summary>Elements added, removed and changed (type or location) between this document and another open one, matched by UniqueId.</summary>
        private Task<Response> ModelDiffCheck(Request request, CancellationToken ct)
        {
            var other = Arg.GetString(request.Args, "other");
            if (string.IsNullOrWhiteSpace(other)) return Task.FromResult(Response.Fail(request.Id, Status.Invalid, "model_diff: other=dN (see docs)"));
            var cats = Arg.GetStringList(request.Args, "cats");
            return ReadCheck(request, ct, doc =>
            {
                var od = Writes.PlanBuilder.SourceDoc(doc, other) ?? throw new QueryException("model_diff: '" + other + "' is not an open document");
                Dictionary<string, (string Cat, string Sig)> Snap(Document d)
                {
                    var r = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
                    foreach (var e in new FilteredElementCollector(d).WhereElementIsNotElementType())
                    {
                        if (e.Category == null || e.Category.CategoryType != CategoryType.Model) continue;
                        if (cats.Count > 0 && !cats.Any(c => string.Equals(c, e.Category.Name, StringComparison.OrdinalIgnoreCase))) continue;
                        r[e.UniqueId] = (e.Category.Name, Writes.WriteKit.TypeName(d, e) + "|" + Writes.WriteKit.Loc(e));
                    }
                    return r;
                }
                return ModelDiff.Compare(Snap(od), Snap(doc));
            });
        }

        // shortcut: lines and polylines only (no arcs or blocks' text), add arcs when a CAD → BIM job needs curved walls.
        /// <summary>Lines of an imported or linked DWG in model coordinates, by layer, ready for wall_create / detail_line (CAD → BIM).</summary>
        private Task<Response> CadLinesCheck(Request request, CancellationToken ct)
        {
            var ids = IdArgs(request);
            if (ids.Count != 1) return Task.FromResult(Response.Fail(request.Id, Status.Invalid, "cad_lines: ids= one CAD import or link instance"));
            var layers = new HashSet<string>(Arg.GetStringList(request.Args, "layers"), StringComparer.OrdinalIgnoreCase);
            return ReadCheck(request, ct, doc =>
            {
                if (!(doc.GetElement(Ids.ToId(ids[0])) is ImportInstance cad)) throw new QueryException("cad_lines: " + ids[0] + " is not a CAD import or link");
                var byLayer = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
                var n = 0;
                void Walk(GeometryElement g, Transform tr)
                {
                    foreach (var o in g)
                    {
                        if (o is GeometryInstance gi) { Walk(gi.GetSymbolGeometry(), tr.Multiply(gi.Transform)); continue; }
                        var layer = (doc.GetElement(o.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.Name ?? "?";
                        if (layers.Count > 0 && !layers.Contains(layer)) continue;
                        var pts = o is Line ln ? new[] { ln.GetEndPoint(0), ln.GetEndPoint(1) } : o is PolyLine pl ? pl.GetCoordinates().ToArray() : null;
                        if (pts == null || n >= 5000) continue;
                        if (!byLayer.TryGetValue(layer, out var l)) byLayer[layer] = l = new List<object>();
                        l.Add(pts.Select(p => (object)Writes.WriteKit.List(Math.Round(tr.OfPoint(p).X, 4), Math.Round(tr.OfPoint(p).Y, 4))).ToList());
                        n++;
                    }
                }
                Walk(cad.get_Geometry(new Options()), Transform.Identity);
                return new Dictionary<string, object>
                {
                    ["units"] = "model feet [x,y]", ["polylines"] = (long)n, ["truncated"] = n >= 5000,
                    ["layers"] = byLayer.ToDictionary(k => k.Key, k => (object)k.Value),
                    ["next"] = "plan wall_create points=<a polyline> level=…, or detail_line in a view",
                };
            });
        }

        /// <summary>Select similar (pyRevit): elements of the same type, or the same category with sameCategory, optionally only in a view.</summary>
        private Task<Response> SimilarCheck(Request request, CancellationToken ct)
        {
            var ids = IdArgs(request);
            if (ids.Count != 1) return Task.FromResult(Response.Fail(request.Id, Status.Invalid, "similar: ids= one element"));
            var viewArg = Arg.GetString(request.Args, "view");
            var byCat = Arg.GetString(request.Args, "by") == "category";
            return ReadCheck(request, ct, doc =>
            {
                var e = doc.GetElement(Ids.ToId(ids[0])) ?? throw new QueryException("similar: " + ids[0] + " does not exist");
                var col = viewArg == null ? new FilteredElementCollector(doc) : new FilteredElementCollector(doc, new Writes.ModelIndex(doc).FindView(viewArg, "similar").Id);
                var hits = col.WhereElementIsNotElementType().Where(x => byCat ? x.Category?.Id == e.Category?.Id : x.GetTypeId() == e.GetTypeId() && x.GetTypeId() != ElementId.InvalidElementId)
                    .Select(x => (object)Ids.ToLong(x.Id)).ToList();
                return new Dictionary<string, object> { ["by"] = byCat ? "category" : "type", ["count"] = (long)hits.Count, ["ids"] = hits.Take(5000).ToList(), ["truncated"] = hits.Count > 5000 };
            });
        }

        /// <summary>Clash resolution proposal for two elements: the smallest move of the first one that clears the overlap of their boxes (+ clearance).</summary>
        private Task<Response> ClashResolveCheck(Request request, CancellationToken ct)
        {
            var ids = IdArgs(request);
            if (ids.Count != 2) return Task.FromResult(Response.Fail(request.Id, Status.Invalid, "clash_resolve: ids= the element to move, then the one it clashes with"));
            var clearance = OpCatalog.Length(request.Args, "clearance", "clash_resolve") ?? 1.0 / 12;
            return ReadCheck(request, ct, doc =>
            {
                double[] Box(long id)
                {
                    var bb = doc.GetElement(Ids.ToId(id))?.get_BoundingBox(null) ?? throw new QueryException("clash_resolve: " + id + " has no geometry");
                    return new[] { bb.Min.X, bb.Min.Y, bb.Min.Z, bb.Max.X, bb.Max.Y, bb.Max.Z };
                }
                return ClashFix.Propose(Box(ids[0]), Box(ids[1]), clearance, ids[0]);
            });
        }
    }
}
