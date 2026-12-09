// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Bimbridge.Protocol;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// One visible block instance read from a DWG, in a neutral form shared by the AutoCAD add-in (exact dynamic state),
    /// the Revit reader of linked/imported DWGs (block name and geometry only) and the transfer planner.
    /// Coordinates are in DRAWING units; curves are block-local (relative to the insertion point, before rotation and scale)
    /// and contain only what is visible in the current dynamic state.
    /// </summary>
    public sealed class CadSymbol
    {
        public string Handle, Block, Layer, Source;
        public double X, Y, Rotation, ScaleX = 1, ScaleY = 1;
        /// <summary>Visible extents in drawing coordinates (after insertion transform): minx, miny, maxx, maxy. Null when unknown.</summary>
        public double[] Box;
        public Dictionary<string, string> Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Dynamic = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<CadCurve> Curves = new List<CadCurve>();
        public List<CadText> Texts = new List<CadText>();

        /// <summary>Centre of the visible geometry, or the insertion point when it is unknown.</summary>
        public double[] VisibleCenter => Box == null ? new[] { X, Y } : new[] { (Box[0] + Box[2]) / 2, (Box[1] + Box[3]) / 2 };

        /// <summary>Distance between the insertion point and the visible centre (drawing units).</summary>
        public double InsertOffset { get { var c = VisibleCenter; return Math.Sqrt((c[0] - X) * (c[0] - X) + (c[1] - Y) * (c[1] - Y)); } }

        public double VisibleSize => Box == null ? 0 : Math.Max(Box[2] - Box[0], Box[3] - Box[1]);

        public static CadSymbol FromJson(Dictionary<string, object> o)
        {
            var s = new CadSymbol
            {
                Handle = Arg.GetString(o, "handle"), Block = Arg.GetString(o, "block") ?? "?", Layer = Arg.GetString(o, "layer") ?? "0",
                Source = Arg.GetString(o, "source"),
                X = D(o, "x"), Y = D(o, "y"), Rotation = D(o, "rot"),
                ScaleX = o.ContainsKey("sx") ? D(o, "sx") : 1, ScaleY = o.ContainsKey("sy") ? D(o, "sy") : 1,
                Box = o.TryGetValue("box", out var b) && b is List<object> bl && bl.Count == 4 ? bl.Select(Num).ToArray() : null,
            };
            Strings(o, "attrs", s.Attributes);
            Strings(o, "dyn", s.Dynamic);
            if (o.TryGetValue("curves", out var cv) && cv is List<object> cl)
                foreach (var c in cl.OfType<Dictionary<string, object>>()) s.Curves.Add(CadCurve.FromJson(c));
            if (o.TryGetValue("text", out var tv) && tv is List<object> tl)
                foreach (var t in tl.OfType<Dictionary<string, object>>()) s.Texts.Add(CadText.FromJson(t));
            return s;
        }

        public Dictionary<string, object> ToJson(bool withGeometry = true)
        {
            var o = new Dictionary<string, object>
            {
                ["block"] = Block, ["layer"] = Layer, ["x"] = R(X), ["y"] = R(Y), ["rot"] = R(Rotation),
            };
            if (Handle != null) o["handle"] = Handle;
            if (Source != null) o["source"] = Source;
            if (ScaleX != 1 || ScaleY != 1) { o["sx"] = R(ScaleX); o["sy"] = R(ScaleY); }
            if (Box != null) o["box"] = Box.Select(v => (object)R(v)).ToList();
            if (Attributes.Count > 0) o["attrs"] = Attributes.ToDictionary(k => k.Key, k => (object)k.Value);
            if (Dynamic.Count > 0) o["dyn"] = Dynamic.ToDictionary(k => k.Key, k => (object)k.Value);
            if (withGeometry && Curves.Count > 0) o["curves"] = Curves.Select(c => (object)c.ToJson()).ToList();
            if (withGeometry && Texts.Count > 0) o["text"] = Texts.Select(t => (object)t.ToJson()).ToList();
            return o;
        }

        internal static double R(double v) => Math.Round(v, 6);
        internal static double D(Dictionary<string, object> o, string k) => o.TryGetValue(k, out var v) ? Num(v) : 0;
        internal static double Num(object v) => v is double d ? d : v is long l ? l : v is int i ? i : v is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0;
        internal static double[] Nums(Dictionary<string, object> o, string k) => o.TryGetValue(k, out var v) && v is List<object> l ? l.Select(Num).ToArray() : new double[0];
        private static void Strings(Dictionary<string, object> o, string k, Dictionary<string, string> into)
        {
            if (o.TryGetValue(k, out var v) && v is Dictionary<string, object> d)
                foreach (var kv in d) into[kv.Key] = kv.Value == null ? "" : Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>line [x1,y1,x2,y2] · pline [x,y,…] (+closed) · arc c,r,a0,a1 (degrees, counter-clockwise) · circle c,r · fill [x,y,…] (solid hatch boundary).</summary>
    public sealed class CadCurve
    {
        public string Kind;
        public double[] Points = new double[0];
        public double[] Center;
        public double Radius, Start, End;
        public bool Closed;
        public string Layer;

        public static CadCurve FromJson(Dictionary<string, object> o) => new CadCurve
        {
            Kind = Arg.GetString(o, "t") ?? "line", Points = CadSymbol.Nums(o, "p"),
            Center = o.ContainsKey("c") ? CadSymbol.Nums(o, "c") : null, Radius = CadSymbol.D(o, "r"),
            Start = CadSymbol.D(o, "a0"), End = CadSymbol.D(o, "a1"), Closed = Arg.GetBool(o, "closed") ?? false, Layer = Arg.GetString(o, "layer"),
        };

        public Dictionary<string, object> ToJson()
        {
            var o = new Dictionary<string, object> { ["t"] = Kind };
            if (Points.Length > 0) o["p"] = Points.Select(v => (object)CadSymbol.R(v)).ToList();
            if (Center != null) { o["c"] = Center.Select(v => (object)CadSymbol.R(v)).ToList(); o["r"] = CadSymbol.R(Radius); }
            if (Kind == "arc") { o["a0"] = CadSymbol.R(Start); o["a1"] = CadSymbol.R(End); }
            if (Closed) o["closed"] = true;
            if (Layer != null) o["layer"] = Layer;
            return o;
        }

        /// <summary>Every point the curve passes through (arcs sampled), block-local.</summary>
        public IEnumerable<double[]> Samples()
        {
            if (Kind == "arc" || Kind == "circle")
            {
                var a0 = Kind == "circle" ? 0 : Start; var a1 = Kind == "circle" ? 360 : End;
                if (a1 < a0) a1 += 360;
                var n = Math.Max(4, (int)Math.Ceiling((a1 - a0) / 15));
                for (var i = 0; i <= n; i++)
                {
                    var a = (a0 + (a1 - a0) * i / n) * Math.PI / 180;
                    yield return new[] { Center[0] + Radius * Math.Cos(a), Center[1] + Radius * Math.Sin(a) };
                }
                yield break;
            }
            for (var i = 0; i + 1 < Points.Length; i += 2) yield return new[] { Points[i], Points[i + 1] };
        }
    }

    public sealed class CadText
    {
        public string Text, Justify;
        public double X, Y, Height, Rotation;
        public static CadText FromJson(Dictionary<string, object> o) => new CadText
        {
            Text = Arg.GetString(o, "s") ?? "", Justify = Arg.GetString(o, "just") ?? "BL",
            X = CadSymbol.D(o, "x"), Y = CadSymbol.D(o, "y"), Height = CadSymbol.D(o, "h"), Rotation = CadSymbol.D(o, "rot"),
        };
        public Dictionary<string, object> ToJson() => new Dictionary<string, object>
        {
            ["s"] = Text, ["x"] = CadSymbol.R(X), ["y"] = CadSymbol.R(Y), ["h"] = CadSymbol.R(Height), ["rot"] = CadSymbol.R(Rotation), ["just"] = Justify,
        };
    }
}
