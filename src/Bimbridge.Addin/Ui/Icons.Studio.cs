// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Bimbridge.Addin.Ui
{
    /// <summary>
    /// 1.2 ribbon identity: every BIMBRIDGE button is a black tile (#141012, 27 % radius) with a 2 px colored glyph,
    /// the same glyph and color the Studio panel uses for that area. The Studio launcher is the isometric brand mark
    /// (three red plates) with a state dot. Glyphs are 24-unit stroke paths, drawn inside the 32 px canvas.
    /// </summary>
    internal static partial class Icons
    {
        /// <summary>Studio tile and brand colors (shared with <see cref="StudioTheme"/>).</summary>
        internal static readonly Color TileFill = Color.FromRgb(0x14, 0x10, 0x12);
        internal static readonly Color BrandRed = Color.FromRgb(0xFF, 0x20, 0x3C);
        internal static readonly Color BrandPink = Color.FromRgb(0xFF, 0x66, 0x76);

        internal enum Glyph { Tools, Queue, Cad, Activity, Agents, Pause, Resume, Copy, Engine, Settings, Update, Help, Mode, Authorize, Lights, Sheets }

        private sealed class GlyphDef { public string Path; public string Fill; public Color Color; }

        // Stroke paths on a 24×24 grid; Fill = optional solid parts.
        private static readonly Dictionary<Glyph, GlyphDef> Glyphs = new Dictionary<Glyph, GlyphDef>
        {
            [Glyph.Tools] = new GlyphDef { Path = "M4,4 H11 V11 H4 Z M13,4 H20 V11 H13 Z M4,13 H11 V20 H4 Z", Fill = "M13,13 H20 V20 H13 Z", Color = Color.FromRgb(0xC9, 0xA7, 0xFF) },
            [Glyph.Queue] = new GlyphDef { Path = "M4,6 H20 M4,12 H20 M4,18 H11 M14.5,17.5 L16.8,19.8 L20.5,15.5", Color = Color.FromRgb(0xFF, 0x66, 0x76) },
            [Glyph.Cad] = new GlyphDef { Path = "M3,4 H10 V11 H3 Z M12,7.5 H17 M15,5.5 L17,7.5 L15,9.5", Fill = "M13,20 L17,12 L21,20 Z", Color = Color.FromRgb(0xF5, 0xC7, 0x6A) },
            [Glyph.Activity] = new GlyphDef { Path = "M3,12 H7 L10,5 L14,19 L17,12 H21", Color = Color.FromRgb(0x7F, 0xB0, 0xE8) },
            [Glyph.Agents] = new GlyphDef { Path = "M6,9 A3,3 0 1 1 12,9 A3,3 0 1 1 6,9 M14.6,10 A2.4,2.4 0 1 1 19.4,10 A2.4,2.4 0 1 1 14.6,10 M3.5,20 C4.3,16.4 6.5,15 9,15 C11.5,15 13.7,16.4 14.5,20 M15,19.5 C15.4,17.7 16.7,16.7 18.5,16.7", Color = Color.FromRgb(0x5E, 0xE0, 0xA8) },
            [Glyph.Pause] = new GlyphDef { Path = "", Fill = "M7,5 H10.5 V19 H7 Z M13.5,5 H17 V19 H13.5 Z", Color = Color.FromRgb(0xF7, 0xF2, 0xF3) },
            [Glyph.Resume] = new GlyphDef { Path = "", Fill = "M8,5 L19,12 L8,19 Z", Color = Color.FromRgb(0xF5, 0xC7, 0x6A) },
            [Glyph.Copy] = new GlyphDef { Path = "M8,8 H20 V20 H8 Z M16,8 V4 H4 V16 H8", Color = Color.FromRgb(0xFF, 0xB7, 0xC0) },
            [Glyph.Engine] = new GlyphDef { Path = "", Fill = "M13,3 L5,13 H11 L10,21 L18,11 H12 Z", Color = Color.FromRgb(0xFF, 0x20, 0x3C) },
            [Glyph.Settings] = new GlyphDef { Path = "M9,12 A3,3 0 1 1 15,12 A3,3 0 1 1 9,12 M12,3 V5.5 M12,18.5 V21 M3,12 H5.5 M18.5,12 H21 M5.6,5.6 L7.4,7.4 M16.6,16.6 L18.4,18.4 M5.6,18.4 L7.4,16.6 M16.6,7.4 L18.4,5.6", Color = Color.FromRgb(0xC3, 0xB7, 0xBA) },
            [Glyph.Update] = new GlyphDef { Path = "M20,12 A8,8 0 1 1 17.7,6.3 M20,4 V9 H15", Color = Color.FromRgb(0x7F, 0xB0, 0xE8) },
            [Glyph.Help] = new GlyphDef { Path = "M3,12 A9,9 0 1 1 21,12 A9,9 0 1 1 3,12 M9.5,9.5 A2.5,2.5 0 1 1 13,11.8 C12.3,12.1 12,12.7 12,13.5 M12,17 V17.2", Color = Color.FromRgb(0xC3, 0xB7, 0xBA) },
            [Glyph.Mode] = new GlyphDef { Path = "M4,8 H20 M4,16 H20", Fill = "M13,5.5 A2.5,2.5 0 1 1 13,10.5 A2.5,2.5 0 1 1 13,5.5 Z M8,13.5 A2.5,2.5 0 1 1 8,18.5 A2.5,2.5 0 1 1 8,13.5 Z", Color = Color.FromRgb(0x2B, 0xD6, 0x7B) },
            [Glyph.Authorize] = new GlyphDef { Path = "M12,3 L19,6 V11 C19,15.5 16,19 12,21 C8,19 5,15.5 5,11 V6 Z M9,12 L11,14 L15,10", Color = Color.FromRgb(0xFF, 0x9F, 0x5C) },
            [Glyph.Lights] = new GlyphDef { Path = "M12,3 A6,6 0 0 0 9,14 V16 H15 V14 A6,6 0 0 0 12,3 Z M9.5,20 H14.5", Color = Color.FromRgb(0xFF, 0x9F, 0x5C) },
            [Glyph.Sheets] = new GlyphDef { Path = "M5,3 H19 V21 H5 Z M9,12 L11,14 L15,10", Color = Color.FromRgb(0x2B, 0xD6, 0x7B) },
        };

        private static readonly Dictionary<string, Geometry> _parsed = new Dictionary<string, Geometry>();
        private static Geometry G(string data)
        {
            if (string.IsNullOrEmpty(data)) return null;
            if (_parsed.TryGetValue(data, out var g)) return g;
            g = Geometry.Parse(data);
            g.Freeze();
            return _parsed[data] = g;
        }

        internal static Color GlyphColor(Glyph k) => Glyphs[k].Color;

        /// <summary>Glyph geometry on the 24 grid (stroke part, fill part), for Studio's own vector icons.</summary>
        internal static (Geometry Stroke, Geometry Fill) GlyphGeometry(Glyph k) => (G(Glyphs[k].Path), G(Glyphs[k].Fill));

        /// <summary>
        /// A ribbon tile. <paramref name="badge"/> &gt; 0 draws a red count badge; <paramref name="dot"/> draws a state dot
        /// (top right, ringed). <paramref name="ring"/> in (0,1] draws the fading ring of a state change (RibbonMotion frame).
        /// </summary>
        public static ImageSource Tile(Glyph k, int size, int badge = 0, Color? dot = null, double ring = 0) => Render(size, dc =>
        {
            var def = Glyphs[k];
            // Small icons keep a bit more margin and a thicker stroke so they stay readable at 16 px.
            var small = size <= 16;
            Fill(dc, TileFill, Rounded(0, 0, 32, 32, 8.5));
            var inset = small ? 5.0 : 6.0;
            var scale = (32 - 2 * inset) / 24.0;
            dc.PushTransform(new TranslateTransform(inset, inset));
            dc.PushTransform(new ScaleTransform(scale, scale));
            var brush = Theme.B(def.Color);
            var fill = G(def.Fill);
            if (fill != null) dc.DrawGeometry(brush, null, fill);
            var stroke = G(def.Path);
            if (stroke != null)
                dc.DrawGeometry(null, new Pen(brush, small ? 3.0 : 2.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, stroke);
            dc.Pop();
            dc.Pop();
            if (badge > 0) Badge(dc, badge, small);
            else if (dot.HasValue) StateDot(dc, dot.Value, ring);
        });

        private static void Badge(DrawingContext dc, int n, bool small)
        {
            var text = n > 99 ? "99+" : n.ToString(CultureInfo.InvariantCulture);
            var r = small ? 9.0 : 7.5;
            var w = Math.Max(2 * r, text.Length * (small ? 9.0 : 7.0) + 6);
            var rect = new Rect(32 - w + 1, -1, w, 2 * r);
            dc.DrawRoundedRectangle(Theme.B(BrandRed), new Pen(Theme.B(Colors.White), 1.5), rect, r, r);
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Theme.Font, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), small ? 14 : 11, Theme.B(Colors.White), 1.0);
            dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
        }

        private static void StateDot(DrawingContext dc, Color c, double ring)
        {
            var center = new Point(26, 6);
            dc.DrawEllipse(Theme.B(Colors.White), null, center, 6.5, 6.5);
            dc.DrawEllipse(Theme.B(c), null, center, 4.5, 4.5);
            if (ring > 0 && ring < 1)
            {
                var a = (byte)(0x99 * (1 - ring));
                dc.DrawEllipse(null, new Pen(Theme.B(Color.FromArgb(a, c.R, c.G, c.B)), 1.5), center, 6.5 + 3 * ring, 6.5 + 3 * ring);
            }
        }

        /// <summary>The brand mark: three isometric plates (dark to light red) with node points, on a 40×36 grid.</summary>
        internal static void BrandMark(DrawingContext dc, double x, double y, double scale, bool dim = false)
        {
            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new ScaleTransform(scale, scale));
            var edge = new Pen(Theme.B(dim ? Color.FromRgb(0x8E, 0x82, 0x86) : BrandRed), 1.4) { LineJoin = PenLineJoin.Round };
            Color[] fills = dim
                ? new[] { Color.FromRgb(0x2A, 0x24, 0x26), Color.FromRgb(0x35, 0x2E, 0x30), Color.FromRgb(0x44, 0x3B, 0x3E) }
                : new[] { Color.FromRgb(0x3A, 0x1A, 0x21), Color.FromRgb(0x5A, 0x20, 0x29), Color.FromRgb(0x8C, 0x1E, 0x30) };
            double[] tops = { 17, 11, 5 };
            for (var i = 0; i < 3; i++)
            {
                var t = tops[i];
                dc.DrawGeometry(Theme.B(fills[i]), edge, G(string.Format(CultureInfo.InvariantCulture, "M4,{0} L20,{1} L36,{0} L20,{2} Z", t + 7, t, t + 14)));
            }
            var node = Theme.B(dim ? Color.FromRgb(0xC3, 0xB7, 0xBA) : BrandPink);
            dc.DrawEllipse(node, null, new Point(4, 12), 1.8, 1.8);
            dc.DrawEllipse(node, null, new Point(36, 12), 1.8, 1.8);
            dc.DrawEllipse(node, null, new Point(20, 19), 1.8, 1.8);
            dc.Pop();
            dc.Pop();
        }

        /// <summary>
        /// Studio launcher: black tile with a red edge, the brand mark and the state dot
        /// (green ready, red waiting for you, amber paused, grey no AI). <paramref name="ring"/> = transition frame.
        /// </summary>
        public static ImageSource Launcher(Color state, int size, double ring = 0) => Render(size, dc =>
        {
            var none = state == Theme.Slate;
            Fill(dc, TileFill, Rounded(0, 0, 32, 32, 8.5));
            dc.DrawRoundedRectangle(null, new Pen(Theme.B(none ? Color.FromRgb(0x5E, 0x55, 0x58) : BrandRed), 1.2), new Rect(0.6, 0.6, 30.8, 30.8), 8, 8);
            BrandMark(dc, 3, 4.5, 0.65, none);
            StateDot(dc, state, ring);
        });

        // ---- states: the launcher color comes from one place so the ribbon and Studio always agree ----

        public static readonly Color StateReady = Color.FromRgb(0x2B, 0xD6, 0x7B);
        public static readonly Color StateWaiting = BrandRed;
        public static readonly Color StatePaused = Color.FromRgb(0xF5, 0xA5, 0x24);

        /// <summary>Paused wins; then something waiting for the person (queue or authorization); then connected; else no AI.</summary>
        internal static Color LauncherState(bool paused, int waiting, int sessions)
            => paused ? StatePaused : waiting > 0 ? StateWaiting : sessions > 0 ? StateReady : Theme.Slate;
    }
}
