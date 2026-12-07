// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Qa
{
    /// <summary>
    /// 1.0: lumen-method illuminance study per room: E = Σflux × UF × MF / A. Average maintained illuminance, not point-by-point.
    /// shortcut: lumen method with one utilization factor for every room, upgrade to point-by-point (IES files) if a project needs uniformity.
    /// </summary>
    public static class LightingStudy
    {
        public const double SquareFeetToSquareMeters = 0.09290304;

        public sealed class Room { public long Id; public string Name; public string Number; public double AreaFt2; }

        public static Dictionary<string, object> Report(IList<Room> rooms, IDictionary<long, List<double>> fluxByRoom, double uf, double mf, double? targetLux, int unassigned, int withoutFlux)
        {
            if (!(uf > 0 && uf <= 1) || !(mf > 0 && mf <= 1)) throw new ArgumentException("uf and mf must be in (0, 1]");
            var rows = new List<object>();
            var below = 0;
            foreach (var r in rooms.OrderBy(x => x.Number ?? "", StringComparer.Ordinal))
            {
                fluxByRoom.TryGetValue(r.Id, out var fl);
                var n = fl?.Count ?? 0;
                var flux = fl?.Sum() ?? 0;
                var row = new Dictionary<string, object> { ["room"] = r.Id, ["number"] = r.Number ?? "", ["name"] = r.Name ?? "", ["area_m2"] = Math.Round(r.AreaFt2 * SquareFeetToSquareMeters, 2), ["fixtures"] = (long)n, ["lumens"] = Math.Round(flux) };
                if (r.AreaFt2 > 0)
                {
                    var fc = flux * uf * mf / r.AreaFt2;
                    var lux = fc / SquareFeetToSquareMeters;
                    row["lux"] = Math.Round(lux, 1);
                    row["fc"] = Math.Round(fc, 1);
                    if (targetLux.HasValue)
                    {
                        var ok = lux >= targetLux.Value;
                        row["meets_target"] = ok;
                        if (!ok) below++;
                    }
                }
                else row["lux"] = "room not bounded (area 0)";
                rows.Add(row);
            }
            var d = new Dictionary<string, object>
            {
                ["method"] = "lumen method: E = sum(flux) x UF x MF / area", ["uf"] = uf, ["mf"] = mf, ["rooms"] = rows,
                ["fixtures_outside_rooms"] = (long)unassigned, ["fixtures_without_flux"] = (long)withoutFlux,
            };
            if (targetLux.HasValue) { d["target_lux"] = targetLux.Value; d["rooms_below_target"] = (long)below; }
            return d;
        }
    }
}
