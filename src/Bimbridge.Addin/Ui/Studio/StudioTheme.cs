// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Bimbridge.Addin.Ui.Studio
{
    /// <summary>
    /// Studio's visual system: the BIMBRIDGE brand palette from docs/assets (warm black, brand red #FF203C, pink),
    /// one accent color per area (the same as its ribbon tile), mono numerals for every figure. Code only, no XAML.
    /// </summary>
    internal static class StudioTheme
    {
        public static readonly Color Ground = Color.FromRgb(0x12, 0x10, 0x12);
        public static readonly Color Rail = Color.FromRgb(0x0E, 0x0D, 0x0F);
        public static readonly Color Card = Color.FromRgb(0x19, 0x17, 0x19);
        public static readonly Color CardHover = Color.FromRgb(0x21, 0x1A, 0x1C);
        public static readonly Color Edge = Color.FromRgb(0x2E, 0x24, 0x27);
        public static readonly Color EdgeStrong = Color.FromRgb(0x4C, 0x34, 0x39);
        public static readonly Color Text = Color.FromRgb(0xF7, 0xF2, 0xF3);
        public static readonly Color Muted = Color.FromRgb(0xC3, 0xB7, 0xBA);
        public static readonly Color Faint = Color.FromRgb(0x8E, 0x82, 0x86);
        public static readonly Color Red = Icons.BrandRed;
        public static readonly Color Pink = Color.FromRgb(0xFF, 0xB7, 0xC0);
        public static readonly Color RedSoft = Color.FromRgb(0x2B, 0x19, 0x1F);
        public static readonly Color Green = Icons.StateReady;
        public static readonly Color Amber = Icons.StatePaused;
        public static readonly Color Claude = Color.FromRgb(0xE8, 0x8A, 0x5C);
        public static readonly Color Codex = Color.FromRgb(0x5E, 0xE0, 0xA8);
        public static readonly Color RevitBlue = Color.FromRgb(0x2F, 0x6F, 0xB5);

        public static readonly FontFamily Font = Theme.Font;
        public static readonly FontFamily Mono = Theme.Mono;

        public static SolidColorBrush B(Color c) => Theme.B(c);
        public static SolidColorBrush Tint(Color c, byte a) => Theme.B(Color.FromArgb(a, c.R, c.G, c.B));

        public static Color AgentColor(string raw)
        {
            var n = Theme.ClientName(raw);
            return n == "Claude" ? Claude : n == "Codex" ? Codex : Muted;
        }

        public static TextBlock T(string text, double size = 13, Color? color = null, bool bold = false, bool mono = false) => new TextBlock
        {
            Text = text ?? "",
            FontSize = size,
            FontFamily = mono ? Mono : Font,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = B(color ?? Text),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        /// <summary>Small uppercase mono label above a block.</summary>
        public static TextBlock Label(string text, Color? color = null)
        {
            var t = T(text.ToUpperInvariant(), 10.5, color ?? Muted, mono: true);
            t.Margin = new Thickness(0, 0, 0, 8);
            return t;
        }

        public static Border CardBox(UIElement child, Thickness? pad = null) => new Border
        {
            Background = B(Card),
            BorderBrush = B(Edge),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = pad ?? new Thickness(14),
            Child = child,
        };

        /// <summary>A Studio button: primary = brand red, else dark outline. Press feedback from Theme (honors reduced motion).</summary>
        public static Button Btn(string text, Action click, bool primary = false, string automation = null)
        {
            var label = T(text, 12.5, primary ? Colors.White : Text, bold: true);
            label.TextWrapping = TextWrapping.NoWrap;
            var border = new Border
            {
                Background = B(primary ? Red : Card),
                BorderBrush = B(primary ? Red : EdgeStrong),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(14, 8, 14, 8),
                Child = label,
            };
            var b = new Button { Content = border, Cursor = System.Windows.Input.Cursors.Hand, FocusVisualStyle = Theme.FocusRingFor(9) };
            b.Template = Bare();
            b.Click += (_, __) => { try { click?.Invoke(); } catch (Exception ex) { Runtime.Log("Studio: " + ex.Message); } };
            System.Windows.Automation.AutomationProperties.SetName(b, automation ?? text);
            Theme.Pressable(b);
            return b;
        }

        /// <summary>A template that draws only the content (the content draws its own surface).</summary>
        public static ControlTemplate Bare()
        {
            var t = new ControlTemplate(typeof(Button));
            t.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
            return t;
        }

        /// <summary>A vector glyph tile (same drawing as the ribbon tile), at any size.</summary>
        public static FrameworkElement GlyphTile(Icons.Glyph k, double size, Color? accent = null, bool filledTile = true)
        {
            var c = accent ?? Icons.GlyphColor(k);
            var (stroke, fill) = Icons.GlyphGeometry(k);
            var canvas = new Canvas { Width = 24, Height = 24 };
            if (fill != null) canvas.Children.Add(new Path { Data = fill, Fill = B(c) });
            if (stroke != null) canvas.Children.Add(new Path { Data = stroke, Stroke = B(c), StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round });
            var box = new Viewbox { Width = size * 0.6, Height = size * 0.6, Child = canvas };
            return new Border
            {
                Width = size, Height = size,
                CornerRadius = new CornerRadius(size * 0.27),
                Background = filledTile ? Tint(c, 0x26) : B(Icons.TileFill),
                Child = box,
            };
        }

        /// <summary>The brand mark as a WPF element (for the rail and headers).</summary>
        public static FrameworkElement Mark(double size, bool dim = false)
        {
            var img = new Image { Width = size, Height = size * 0.9 };
            var group = new DrawingGroup();
            using (var dc = group.Open()) Icons.BrandMark(dc, 0, 0, 1, dim);
            group.Freeze();
            img.Source = new DrawingImage(group);
            return img;
        }

        public static Border Dot(Color c, double size = 8) => new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = B(c), VerticalAlignment = VerticalAlignment.Center };

        /// <summary>A thin progress/share bar.</summary>
        public static Grid Bar(double fraction, Color c, double height = 5)
        {
            fraction = Math.Max(0, Math.Min(1, fraction));
            var g = new Grid { Height = height };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fraction, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - fraction, GridUnitType.Star) });
            var track = new Border { Background = B(Edge), CornerRadius = new CornerRadius(height / 2) };
            Grid.SetColumnSpan(track, 2);
            g.Children.Add(track);
            if (fraction > 0) g.Children.Add(new Border { Background = B(c), CornerRadius = new CornerRadius(height / 2) });
            return g;
        }
    }
}
