using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Zilch.Core;

namespace Zilch.UI
{
    public static class Theme
    {
        public static readonly Color Danger = Color.FromArgb(196, 43, 28);
        public static readonly Color DangerBg = Color.FromArgb(255, 235, 232);
        public static readonly Color Muted = Color.FromArgb(120, 120, 120);
        public static readonly Color Accent = Color.FromArgb(0, 103, 192);
        public static readonly Color Warn = Color.FromArgb(157, 93, 0);
        public static readonly Color Bar = Color.FromArgb(0, 120, 215);
        public static readonly Color Good = Color.FromArgb(16, 124, 16);
        public static readonly Color Purple = Color.FromArgb(128, 57, 196);
        public static readonly Color Slate = Color.FromArgb(84, 96, 110);
        /// <summary>Windows' UI font. ZILCH_TEXT_SCALE multiplies it; the self-tests use that to fake a 200% screen.</summary>
        public static readonly Font Text = TextFont();
        public static readonly Font Bold = new Font(Text, FontStyle.Bold);

        static Font TextFont()
        {
            var f = SystemFonts.MessageBoxFont;
            float k;
            var s = Environment.GetEnvironmentVariable("ZILCH_TEXT_SCALE");
            return !string.IsNullOrEmpty(s) && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out k) && k > 0
                ? new Font(f.FontFamily, f.Size * k, f.Style) : f;
        }

        /// <summary>
        /// Every window's pixel sizes are written for Segoe UI 9 at 100% (7x15 per character). WinForms then scales them to the
        /// real font, so 150-200% display scaling and Windows' "Text size" setting grow the buttons along with their text.
        /// </summary>
        public static void ScaleWithText(Form f)
        {
            // Same order as designer code: with layout running, setting AutoScaleMode/Dimensions scales right away
            // (an empty window) and forgets the 7x15. Suspended, everything added in the constructor is scaled.
            f.SuspendLayout();
            f.Font = Text;
            f.AutoScaleMode = AutoScaleMode.Font;
            f.AutoScaleDimensions = new SizeF(7F, 15F);
            f.Load += (s, e) =>
            {
                f.ResumeLayout(true);
                var area = Screen.FromControl(f).WorkingArea;
                if (f.Width > area.Width || f.Height > area.Height)
                    f.Size = new Size(Math.Min(f.Width, area.Width), Math.Min(f.Height, area.Height));
                // it was centred at its unscaled size; centre it again
                var parent = Form.ActiveForm;
                var around = f.StartPosition == FormStartPosition.CenterParent && parent != null && parent != f ? parent.Bounds
                           : f.StartPosition == FormStartPosition.CenterScreen ? area : Rectangle.Empty;
                if (around.IsEmpty) return;
                int x = around.X + (around.Width - f.Width) / 2, y = around.Y + (around.Height - f.Height) / 2;
                f.Location = new Point(Math.Max(area.X, Math.Min(x, area.Right - f.Width)), Math.Max(area.Y, Math.Min(y, area.Bottom - f.Height)));
            };
        }

        public static readonly Color[] CatColors =
        {
            Color.FromArgb(185, 185, 185), // Unknown
            Color.FromArgb(52, 73, 94),    // Windows & system
            Color.FromArgb(47, 128, 237),  // Programs
            Color.FromArgb(39, 174, 96),   // Games
            Color.FromArgb(155, 81, 224),  // App data
            Color.FromArgb(242, 153, 74),  // Caches & temp
            Color.FromArgb(0, 150, 160),   // Developer
            Color.FromArgb(235, 87, 87),   // Videos
            Color.FromArgb(230, 190, 50),  // Pictures
            Color.FromArgb(224, 86, 160),  // Audio
            Color.FromArgb(141, 110, 99),  // Documents
            Color.FromArgb(150, 150, 40),  // Archives & installers
            Color.FromArgb(61, 90, 254),   // Disk images
            Color.FromArgb(120, 144, 156), // Recycle Bin
        };
        public static Color Of(Cat c) => CatColors[(int)c];
        public static readonly Color Hidden = Color.FromArgb(95, 95, 95);
        public static readonly Color Free = Color.FromArgb(232, 232, 232);
    }

    /// <summary>Lets one tab bring another to the front (Space, Inspector...).</summary>
    public static class Nav
    {
        public static Action<Control> Show = c => { };
        /// <summary>Open a path in the Space tab ("Show in Zilch").</summary>
        public static Action<string> OpenPath = p => { };
    }

    /// <summary>Tabs that know how to reload themselves (the Refresh button / F5).</summary>
    public interface IRefreshable
    {
        void RefreshNow();
    }

    /// <summary>ListView without flicker, with click-to-sort columns.</summary>
    public class FastListView : ListView
    {
        public FastListView()
        {
            DoubleBuffered = true;
            View = View.Details;
            FullRowSelect = true;
            HideSelection = false;
            ColumnClick += (s, e) =>
            {
                var cur = ListViewItemSorter as Sorter;
                bool desc = cur != null && cur.Column == e.Column ? !cur.Desc : NumericColumns.Contains(e.Column);
                ListViewItemSorter = new Sorter { Column = e.Column, Desc = desc, Numeric = NumericColumns.Contains(e.Column) };
            };
        }

        /// <summary>Column widths are not controls, so the window's auto-scaling skips them; scale them here.</summary>
        protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
        {
            base.ScaleControl(factor, specified);
            if (factor.Width == 1f) return;
            foreach (ColumnHeader c in Columns)
            {
                c.Width = (int)Math.Round(c.Width * factor.Width);
                if (c.Tag is int w) c.Tag = (int)Math.Round(w * factor.Width); // width of a hidden column, kept for when it is shown again
            }
        }

        /// <summary>Columns sorted by the long stored in SubItem.Tag (sizes).</summary>
        public HashSet<int> NumericColumns = new HashSet<int>();

        public void SortBy(int column, bool desc) =>
            ListViewItemSorter = new Sorter { Column = column, Desc = desc, Numeric = NumericColumns.Contains(column) };

        public void SelectAll()
        {
            BeginUpdate();
            foreach (ListViewItem i in Items) if (i.Tag != null) i.Selected = true;
            EndUpdate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.A && MultiSelect) { SelectAll(); e.Handled = true; }
            base.OnKeyDown(e);
        }

        class Sorter : IComparer
        {
            public int Column; public bool Desc, Numeric;
            public int Compare(object x, object y)
            {
                var a = (ListViewItem)x; var b = (ListViewItem)y;
                int r;
                if (Numeric)
                {
                    long va = a.SubItems.Count > Column && a.SubItems[Column].Tag is long la ? la : -1;
                    long vb = b.SubItems.Count > Column && b.SubItems[Column].Tag is long lb ? lb : -1;
                    r = va.CompareTo(vb);
                }
                else r = string.Compare(a.SubItems.Count > Column ? a.SubItems[Column].Text : "", b.SubItems.Count > Column ? b.SubItems[Column].Text : "", StringComparison.OrdinalIgnoreCase);
                return Desc ? -r : r;
            }
        }

        public static ListViewItem.ListViewSubItem SizeCell(ListViewItem item, long size)
        {
            var s = new ListViewItem.ListViewSubItem(item, size < 0 ? "…" : Fmt.Size(size)) { Tag = size };
            return s;
        }
    }

    public static class Dialogs
    {
        /// <summary>
        /// Asks before deleting. If anything is Protected (Sudo only) the user must type DELETE.
        /// </summary>
        public static bool ConfirmDelete(IWin32Window owner, IList<string> paths, long totalBytes, bool anyProtected, string verb = null, string warning = null)
        {
            verb = verb ?? (AppState.UseRecycleBin ? "Move to Recycle Bin" : "Permanently delete");
            var preview = string.Join("\n", paths.Take(15)) + (paths.Count > 15 ? $"\n…and {paths.Count - 15} more" : "");
            var msg = $"{verb} {paths.Count} item(s)" + (totalBytes > 0 ? $" ({Fmt.Size(totalBytes)})" : "") + "?\n\n" + preview;
            if (warning != null) msg += "\n\n" + warning;
            if (!AppState.UseRecycleBin) msg += "\n\nThis cannot be undone.";
            if (!anyProtected)
                return MessageBox.Show(owner, msg, "Zilch", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK;

            return TypeToConfirm(owner, "Delete protected items",
                "Some of these are WINDOWS SYSTEM or SHARED files. Deleting them can stop Windows from booting, " +
                "break other apps, or lose data. There is no safety net.\n\n" + msg, "DELETE");
        }

        /// <summary>A dialog that only says yes once the user types the magic word.</summary>
        public static bool TypeToConfirm(IWin32Window owner, string title, string text, string word)
        {
            using (var f = new Form
            {
                Text = title, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
                ClientSize = new Size(560, 360),
            })
            {
                Theme.ScaleWithText(f);
                var lbl = new TextBox
                {
                    Text = text.Replace("\n", "\r\n"), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                    BorderStyle = BorderStyle.None, BackColor = Theme.DangerBg, ForeColor = Theme.Danger,
                    Location = new Point(12, 12), Size = new Size(536, 240), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                };
                var hint = new Label { Text = $"Type {word} to continue:", AutoSize = true, Location = new Point(12, 264) };
                var box = new TextBox { Location = new Point(12, 286), Width = 200 };
                var ok = new Button { Text = "Do it", Enabled = false, DialogResult = DialogResult.OK, Location = new Point(392, 320), Width = 75 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(473, 320), Width = 75 };
                box.TextChanged += (s, e) => ok.Enabled = box.Text.Trim() == word;
                f.Controls.AddRange(new Control[] { lbl, hint, box, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Shown += (s, e) => box.Focus();
                return f.ShowDialog(owner) == DialogResult.OK;
            }
        }

        public static void ShowInExplorer(string path)
        {
            try
            {
                if (System.IO.File.Exists(path) || System.IO.Directory.Exists(path))
                    Process.Start("explorer.exe", "/select,\"" + path + "\"");
            }
            catch { }
        }

        public static void Info(IWin32Window owner, string text, string title = "Zilch") =>
            MessageBox.Show(owner, text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
