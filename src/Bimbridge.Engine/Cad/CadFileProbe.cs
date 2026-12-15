// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// R1 (field report): Revit returned only "false" when importing a DXF. Before and after every import the file itself is described
    /// (format, version, declared units, extents, hash) so a rejected import can be reproduced and the likely cause named.
    /// </summary>
    public static class CadFileProbe
    {
        private static readonly Dictionary<string, string> Versions = new Dictionary<string, string>
        {
            ["AC1009"] = "R12", ["AC1012"] = "R13", ["AC1014"] = "R14", ["AC1015"] = "2000", ["AC1018"] = "2004",
            ["AC1021"] = "2007", ["AC1024"] = "2010", ["AC1027"] = "2013", ["AC1032"] = "2018",
        };

        public static Dictionary<string, object> Inspect(string path)
        {
            var o = new Dictionary<string, object> { ["file"] = path };
            if (!File.Exists(path)) { o["exists"] = false; o["likely_causes"] = new List<object> { "the file does not exist or is not reachable from this PC" }; return o; }
            var info = new FileInfo(path);
            o["exists"] = true;
            o["bytes"] = info.Length;
            o["format"] = info.Extension.TrimStart('.').ToLowerInvariant();
            using (var f = File.OpenRead(path)) o["sha256"] = BitConverter.ToString(SHA256.Create().ComputeHash(f)).Replace("-", "");
            var causes = new List<object>();
            var head = new byte[Math.Min(22, (int)info.Length)];
            using (var f = File.OpenRead(path)) f.Read(head, 0, head.Length);
            var fmt = (string)o["format"];
            if (fmt == "dwg")
            {
                var ver = Encoding.ASCII.GetString(head, 0, Math.Min(6, head.Length));
                o["version_code"] = ver;
                o["version"] = Versions.TryGetValue(ver, out var v) ? v : "unknown";
                if (!ver.StartsWith("AC", StringComparison.Ordinal)) causes.Add("the file does not start like a DWG (damaged or not a DWG)");
            }
            else if (fmt == "dxf")
            {
                var binary = head.Length >= 18 && Encoding.ASCII.GetString(head, 0, 18) == "AutoCAD Binary DXF";
                o["dxf_kind"] = binary ? "binary" : "ascii";
                if (!binary) ReadDxfHeader(path, o, causes);
            }
            else causes.Add("Revit imports .dwg, .dxf, .dgn, .sat and .skp; '" + fmt + "' is not a CAD format it reads");
            if (info.Length == 0) causes.Add("the file is empty");
            o["likely_causes"] = causes;
            return o;
        }

        // shortcut: reads only the HEADER section of ASCII DXF (version, units, extents); entity-level problems are not detected.
        private static void ReadDxfHeader(string path, Dictionary<string, object> o, List<object> causes)
        {
            var vars = new Dictionary<string, List<string>>();
            string current = null;
            var sawHeader = false;
            using (var r = new StreamReader(path, Encoding.ASCII))
            {
                string code;
                var lines = 0;
                while ((code = r.ReadLine()) != null && lines++ < 400000)
                {
                    var value = r.ReadLine(); if (value == null) break;
                    code = code.Trim(); value = value.Trim();
                    if (code == "2" && value == "HEADER") { sawHeader = true; continue; }
                    if (code == "0" && value == "ENDSEC" && sawHeader) break;
                    if (!sawHeader) continue;
                    if (code == "9") { current = value; vars[current] = new List<string>(); }
                    else if (current != null) vars[current].Add(value);
                }
            }
            if (!sawHeader) { causes.Add("the DXF has no HEADER section (minimal DXF): Revit may reject it; re-save it from AutoCAD as DWG"); return; }
            string V(string k, int i = 0) => vars.TryGetValue(k, out var l) && l.Count > i ? l[i] : null;
            var ver = V("$ACADVER");
            o["version_code"] = ver;
            o["version"] = ver != null && Versions.TryGetValue(ver, out var vv) ? vv : "unknown";
            if (long.TryParse(V("$INSUNITS"), out var iu)) { o["insunits"] = iu; o["declared_units"] = CadUnits.FromInsunits(iu) ?? "unitless"; }
            double D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
            var min = new[] { D(V("$EXTMIN", 0)), D(V("$EXTMIN", 1)) };
            var max = new[] { D(V("$EXTMAX", 0)), D(V("$EXTMAX", 1)) };
            if (!min.Concat(max).Any(double.IsNaN))
            {
                o["extents"] = new List<object> { min[0], min[1], max[0], max[1] };
                var far = new[] { min[0], min[1], max[0], max[1] }.Select(Math.Abs).Max();
                var unit = o.TryGetValue("declared_units", out var du) && CadUnits.FeetPer.ContainsKey((string)du) ? (string)du : "ft";
                // Revit refuses geometry farther than ~20 miles (105,600 ft) from the origin
                if (far * CadUnits.FeetPer[unit] > 105600) causes.Add("geometry is more than 20 miles from the origin: import with placement=center or move the drawing near 0,0");
                if (min[0] > max[0] || min[1] > max[1]) causes.Add("the header extents are invalid (EXTMIN > EXTMAX): open in AutoCAD, ZOOM EXTENTS and save, or extract with WBLOCK");
            }
            if (ver != null && string.CompareOrdinal(ver, "AC1032") > 0) causes.Add("DXF version " + ver + " is newer than what Revit reads: save as AutoCAD 2018 DXF/DWG");
        }
    }
}
