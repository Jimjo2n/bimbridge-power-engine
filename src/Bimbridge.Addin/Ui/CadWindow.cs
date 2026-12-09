// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Ui
{
    /// <summary>
    /// 1.1 "From AutoCAD" (CAD → Revit panel): which AutoCADs are connected, how many blocks the person marked there, and the
    /// four-step flow. Same window language as AutoCAD's control center, so both programs read as one product.
    /// </summary>
    internal static class CadWindow
    {
        public static void Show(IntPtr owner)
        {
            var win = Theme.NewWindow("BIMBRIDGE · CAD → Revit", 600, 600);
            try { new WindowInteropHelper(win) { Owner = owner }; } catch (Exception) { }
            var root = new DockPanel();
            var acads = InstanceDescriptor.ReadAll(true, "acad");
            var header = Theme.Header("CAD → Revit", "Blocks from AutoCAD become Revit families, symbols and details, with a preview first.", out _, out var pill, out var pillText);
            Theme.SetPill(pill, pillText, acads.Count > 0 ? Theme.Green : Theme.Slate, acads.Count > 0 ? "AutoCAD connected" : "No AutoCAD", true);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var body = new StackPanel { Margin = new Thickness(20) };
            var stats = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
            stats.Children.Add(Theme.Stat(acads.Count.ToString(), "AutoCAD", acads.Count == 1 ? "open with BIMBRIDGE" : "instances"));
            stats.Children.Add(Theme.Stat(Marked().ToString(), "blocks", "marked to send"));
            stats.Children.Add(Theme.Stat(acads.FirstOrDefault()?.RevitVersion?.Replace("AutoCAD ", "") ?? "—", "version", "AutoCAD"));
            body.Children.Add(Theme.Card(stats));

            body.Children.Add(Section(Icons.CadToRevit(32), "Blocks → families and details",
                "In AutoCAD, select blocks and press BIMBRIDGE › Send to Revit. Then ask the AI: \"transfer the marked blocks with the lighting map\". " +
                "Revit shows the preview (counts, unmapped blocks, units, alignment) before anything is created; one Ctrl+Z undoes it."));
            body.Children.Add(Section(Icons.BlockToFamily(32), "Block → family symbol",
                "Mark one block and ask: \"make it the plan symbol of family X\". The visible geometry (dynamic state included) becomes symbolic lines " +
                "shown in Coarse only; the family's 3D stays for Medium and Fine. The preview gives the printed size and the insertion point first."));
            body.Children.Add(Section(Icons.SheetQc(32), "Check after transfer",
                "Ask for chk xfer_diff (missing, extra, displaced) and chk sheet_print (overlaps at print scale) before issuing."));
            body.Children.Add(Theme.FooterNote("Pause stops the AI in Revit and AutoCAD at the same time."));
            root.Children.Add(Theme.Scroll(body));
            win.Content = root;
            win.Show();
        }

        private static UIElement Section(System.Windows.Media.ImageSource icon, string title, string text)
        {
            var g = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var img = new Image { Source = icon, Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Top };
            g.Children.Add(img);
            var s = new StackPanel();
            s.Children.Add(Theme.Label(title, 14, true));
            s.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Theme.B(Theme.Muted), Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetColumn(s, 1);
            g.Children.Add(s);
            return Theme.Card(g);
        }

        private static int Marked()
        {
            try
            {
                var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimbridge", "acad-marked.json");
                return File.Exists(f) ? Arg.GetStringList(Json.ParseObject(File.ReadAllText(f)), "handles").Count : 0;
            }
            catch (Exception) { return 0; }
        }
    }
}
