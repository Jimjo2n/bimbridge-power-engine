// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// field report: a DWG declared millimetres while its floor-plan geometry was in metres. The declared unit (INSUNITS) is checked
    /// against the size of what is drawn; a building floor is expected to measure between 3 m and 1500 m across.
    /// </summary>
    public static class CadUnits
    {
        /// <summary>Feet per drawing unit, by name.</summary>
        public static readonly Dictionary<string, double> FeetPer = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["in"] = 1.0 / 12, ["ft"] = 1.0, ["mm"] = 1.0 / 304.8, ["cm"] = 1.0 / 30.48, ["m"] = 1.0 / 0.3048,
        };

        /// <summary>AutoCAD INSUNITS code → unit name (0 = unitless).</summary>
        public static string FromInsunits(long code)
        {
            switch (code)
            {
                case 1: return "in";
                case 2: return "ft";
                case 4: return "mm";
                case 5: return "cm";
                case 6: return "m";
                default: return null;
            }
        }

        // shortcut: judges by the overall extents only (3 m – 1.5 km), upgrade with door/grid sizes if a site plan or a detail sheet is misjudged.
        /// <param name="declared">unit declared by the file (null = unitless)</param>
        /// <param name="extents">overall size of the drawn geometry in drawing units (the larger side)</param>
        public static Dictionary<string, object> Check(string declared, double extents)
        {
            const double minM = 3, maxM = 1500;
            double Meters(string u) => extents * FeetPer[u] * 0.3048;
            bool Fits(string u) => Meters(u) >= minM && Meters(u) <= maxM;
            var order = new[] { "mm", "cm", "m", "in", "ft" };
            string suggested;
            string confidence;
            if (declared != null && FeetPer.ContainsKey(declared) && Fits(declared)) { suggested = declared; confidence = "high"; }
            else
            {
                // the candidate whose result is closest (in log scale) to a 50 m floor
                suggested = order.OrderBy(u => Math.Abs(Math.Log10(Math.Max(Meters(u), 1e-9) / 50))).First();
                confidence = Fits(suggested) ? (declared == null ? "medium" : "medium") : "low";
            }
            var mismatch = declared != null && !string.Equals(declared, suggested, StringComparison.OrdinalIgnoreCase);
            var o = new Dictionary<string, object>
            {
                ["declared"] = declared ?? "unitless",
                ["suggested"] = suggested,
                ["feet_per_unit"] = FeetPer[suggested],
                ["extents_m_if_declared"] = declared != null && FeetPer.ContainsKey(declared) ? Math.Round(Meters(declared), 3) : (object)null,
                ["extents_m_if_suggested"] = Math.Round(Meters(suggested), 3),
                ["mismatch"] = mismatch,
                ["confidence"] = confidence,
            };
            if (mismatch) o["warning"] = "the file declares " + declared + " but the geometry measures like " + suggested + " (" + Math.Round(Meters(declared), 2) + " m vs " + Math.Round(Meters(suggested), 2) + " m across); confirm with a control-point distance before transferring";
            return o;
        }
    }
}
