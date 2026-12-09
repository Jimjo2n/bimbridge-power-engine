// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// Drawing → Revit transform from control points: scale is fixed by the unit (feet per unit), rotation and translation are
    /// solved by least squares (2D Procrustes). Residuals per point and the free scale are reported so a wrong unit is caught
    /// before anything is created.
    /// </summary>
    public sealed class CadAlignment
    {
        public double Scale = 1, Rotation, Tx, Ty;   // rotation in radians; Revit = R·(s·cad) + T

        public static CadAlignment Identity(double scale) => new CadAlignment { Scale = scale };

        /// <summary>Rotation (degrees) + translation in feet, for when the agent copies them from the link instance.</summary>
        public static CadAlignment FromLink(double scale, double rotationDeg, double tx, double ty) =>
            new CadAlignment { Scale = scale, Rotation = rotationDeg * Math.PI / 180, Tx = tx, Ty = ty };

        public double[] Apply(double x, double y)
        {
            var c = Math.Cos(Rotation); var s = Math.Sin(Rotation);
            return new[] { Scale * (c * x - s * y) + Tx, Scale * (s * x + c * y) + Ty };
        }

        public double RotationDeg => Rotation * 180 / Math.PI;

        /// <param name="cad">control points in drawing units</param>
        /// <param name="revit">the same points in Revit feet</param>
        public static CadAlignment Solve(IList<double[]> cad, IList<double[]> revit, double scale, out Dictionary<string, object> report)
        {
            if (cad.Count != revit.Count || cad.Count == 0) throw new ArgumentException("give the same number (≥ 1) of drawing and Revit control points");
            var n = cad.Count;
            var a = cad.Select(p => new[] { p[0] * scale, p[1] * scale }).ToList();
            double ax = a.Average(p => p[0]), ay = a.Average(p => p[1]), bx = revit.Average(p => p[0]), by = revit.Average(p => p[1]);
            double dot = 0, cross = 0, na = 0, nb = 0;
            for (var i = 0; i < n; i++)
            {
                double x1 = a[i][0] - ax, y1 = a[i][1] - ay, x2 = revit[i][0] - bx, y2 = revit[i][1] - by;
                dot += x1 * x2 + y1 * y2; cross += x1 * y2 - y1 * x2;
                na += x1 * x1 + y1 * y1; nb += x2 * x2 + y2 * y2;
            }
            var rot = n == 1 ? 0 : Math.Atan2(cross, dot);
            var c = Math.Cos(rot); var s = Math.Sin(rot);
            var t = new CadAlignment { Scale = scale, Rotation = rot, Tx = bx - (c * ax - s * ay), Ty = by - (s * ax + c * ay) };
            var residuals = new List<object>();
            double max = 0;
            for (var i = 0; i < n; i++)
            {
                var p = t.Apply(cad[i][0], cad[i][1]);
                var e = Math.Sqrt((p[0] - revit[i][0]) * (p[0] - revit[i][0]) + (p[1] - revit[i][1]) * (p[1] - revit[i][1]));
                max = Math.Max(max, e);
                residuals.Add(Math.Round(e, 4));
            }
            // free scale: how much the drawing would have to be stretched to fit; ≠ 1 means the unit is wrong
            var freeScale = n >= 2 && na > 1e-12 ? Math.Sqrt(nb / na) : 1;
            report = new Dictionary<string, object>
            {
                ["rotation_deg"] = Math.Round(t.RotationDeg, 6), ["translation_ft"] = new List<object> { Math.Round(t.Tx, 6), Math.Round(t.Ty, 6) },
                ["feet_per_unit"] = scale, ["residuals_ft"] = residuals, ["max_residual_ft"] = Math.Round(max, 4),
                ["scale_check"] = Math.Round(freeScale, 4),
            };
            if (n >= 2 && Math.Abs(freeScale - 1) > 0.01)
                report["warning"] = "the control points only fit with the drawing scaled ×" + Math.Round(freeScale, 4) + ": the unit is probably wrong (check xfer units)";
            else if (n == 1) report["warning"] = "one control point fixes the position but not the rotation (assumed 0°); give 2 or more";
            return t;
        }
    }
}
