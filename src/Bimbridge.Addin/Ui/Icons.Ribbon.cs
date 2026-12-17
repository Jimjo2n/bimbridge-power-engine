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
    /// one glyph and color per area. Glyphs are 24-unit stroke paths, drawn inside the 32 px canvas.
    /// </summary>
    internal static partial class Icons
    {
        /// <summary>Tile and brand colors.</summary>
        internal static readonly Color TileFill = Color.FromRgb(0x14, 0x10, 0x12);
        internal static readonly Color BrandRed = Color.FromRgb(0xFF, 0x20, 0x3C);

        internal enum Glyph { Queue, Cad, Agents, Pause, Resume, Copy, Settings, Update, Help, Mode, Authorize, Paint, Unpaint, GoTo, ProjectId, LogAi, LogUser, LogAll, Handoff }

        private sealed class GlyphDef { public string Path; public string Fill; public Color Color; }

        // Stroke paths on a 24×24 grid; Fill = optional solid parts.
        private static readonly Dictionary<Glyph, GlyphDef> Glyphs = new Dictionary<Glyph, GlyphDef>
        {
            [Glyph.Queue] = new GlyphDef { Path = "M4,6 H20 M4,12 H20 M4,18 H11 M14.5,17.5 L16.8,19.8 L20.5,15.5", Color = Color.FromRgb(0xFF, 0x66, 0x76) },
            [Glyph.Cad] = new GlyphDef { Path = "M3,4 H10 V11 H3 Z M12,7.5 H17 M15,5.5 L17,7.5 L15,9.5", Fill = "M13,20 L17,12 L21,20 Z", Color = Color.FromRgb(0xF5, 0xC7, 0x6A) },
            [Glyph.Agents] = new GlyphDef { Path = "M6,9 A3,3 0 1 1 12,9 A3,3 0 1 1 6,9 M14.6,10 A2.4,2.4 0 1 1 19.4,10 A2.4,2.4 0 1 1 14.6,10 M3.5,20 C4.3,16.4 6.5,15 9,15 C11.5,15 13.7,16.4 14.5,20 M15,19.5 C15.4,17.7 16.7,16.7 18.5,16.7", Color = Color.FromRgb(0x5E, 0xE0, 0xA8) },
            [Glyph.Pause] = new GlyphDef { Path = "", Fill = "M7,5 H10.5 V19 H7 Z M13.5,5 H17 V19 H13.5 Z", Color = Color.FromRgb(0xF7, 0xF2, 0xF3) },
            [Glyph.Resume] = new GlyphDef { Path = "", Fill = "M8,5 L19,12 L8,19 Z", Color = Color.FromRgb(0xF5, 0xC7, 0x6A) },
            [Glyph.Copy] = new GlyphDef { Path = "M8,8 H20 V20 H8 Z M16,8 V4 H4 V16 H8", Color = Color.FromRgb(0xFF, 0xB7, 0xC0) },
            [Glyph.Settings] = new GlyphDef { Path = "M9,12 A3,3 0 1 1 15,12 A3,3 0 1 1 9,12 M12,3 V5.5 M12,18.5 V21 M3,12 H5.5 M18.5,12 H21 M5.6,5.6 L7.4,7.4 M16.6,16.6 L18.4,18.4 M5.6,18.4 L7.4,16.6 M16.6,7.4 L18.4,5.6", Color = Color.FromRgb(0xC3, 0xB7, 0xBA) },
            [Glyph.Update] = new GlyphDef { Path = "M20,12 A8,8 0 1 1 17.7,6.3 M20,4 V9 H15", Color = Color.FromRgb(0x7F, 0xB0, 0xE8) },
            [Glyph.Help] = new GlyphDef { Path = "M3,12 A9,9 0 1 1 21,12 A9,9 0 1 1 3,12 M9.5,9.5 A2.5,2.5 0 1 1 13,11.8 C12.3,12.1 12,12.7 12,13.5 M12,17 V17.2", Color = Color.FromRgb(0xC3, 0xB7, 0xBA) },
            [Glyph.Mode] = new GlyphDef { Path = "M4,8 H20 M4,16 H20", Fill = "M13,5.5 A2.5,2.5 0 1 1 13,10.5 A2.5,2.5 0 1 1 13,5.5 Z M8,13.5 A2.5,2.5 0 1 1 8,18.5 A2.5,2.5 0 1 1 8,13.5 Z", Color = Color.FromRgb(0x2B, 0xD6, 0x7B) },
            // 2.5: Paint draws revision clouds (magenta, like the clouds themselves).
            [Glyph.Paint] = new GlyphDef { Path = "M7,18 C4,18 3,15.5 4.5,13.8 C3.6,11.4 5.6,9.4 7.8,10.2 C8.5,7.6 12,6.8 13.6,9 C15.6,7.8 18.4,9.2 18,11.8 C20.6,12.6 20.6,17.4 17.5,18 Z", Color = Color.FromRgb(0xE0, 0x00, 0xFF) },
            [Glyph.Unpaint] = new GlyphDef { Path = "M7,18 C4,18 3,15.5 4.5,13.8 C3.6,11.4 5.6,9.4 7.8,10.2 C8.5,7.6 12,6.8 13.6,9 C15.6,7.8 18.4,9.2 18,11.8 C20.6,12.6 20.6,17.4 17.5,18 Z M9.5,11.5 L14.5,16.5 M14.5,11.5 L9.5,16.5", Color = Color.FromRgb(0xC3, 0xB7, 0xBA) },
            [Glyph.GoTo] = new GlyphDef { Path = "M4,4 H20 V20 H4 Z M8,12 H16 M12.5,8.5 L16,12 L12.5,15.5", Color = Color.FromRgb(0x5E, 0xE0, 0xA8) },
            [Glyph.ProjectId] = new GlyphDef { Path = "M4,7 H20 V17 H4 Z M8,10 V14 M11,10 H13 C14.5,10 14.5,14 13,14 H11 Z M16.5,10 V14", Color = Color.FromRgb(0xFF, 0xB7, 0xC0) },
            [Glyph.Handoff] = new GlyphDef { Path = "M3,8 H15 M11,4 L15,8 L11,12 M21,16 H9 M13,12 L9,16 L13,20", Color = Color.FromRgb(0xF5, 0xC7, 0x6A) },
            [Glyph.LogAi] = new GlyphDef { Path = "M6,3 H14 L18,7 V21 H6 Z M14,3 V7 H18 M9,14 L11,16 L15,12", Color = Color.FromRgb(0x5E, 0xE0, 0xA8) },
            [Glyph.LogUser] = new GlyphDef { Path = "M6,3 H14 L18,7 V21 H6 Z M14,3 V7 H18 M9,12 H15 M9,16 H13", Color = Color.FromRgb(0xF5, 0xC7, 0x6A) },
            [Glyph.LogAll] = new GlyphDef { Path = "M6,3 H14 L18,7 V21 H6 Z M14,3 V7 H18 M9,11 H15 M9,14 H15 M9,17 H15", Color = Color.FromRgb(0x7F, 0xB0, 0xE8) },
            [Glyph.Authorize] = new GlyphDef { Path = "M12,3 L19,6 V11 C19,15.5 16,19 12,21 C8,19 5,15.5 5,11 V6 Z M9,12 L11,14 L15,10", Color = Color.FromRgb(0xFF, 0x9F, 0x5C) },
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

        // ---- state colors shared by the ribbon tiles ----

        public static readonly Color StateReady = Color.FromRgb(0x2B, 0xD6, 0x7B);
        public static readonly Color StatePaused = Color.FromRgb(0xF5, 0xA5, 0x24);
    }
}
