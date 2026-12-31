using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Zilch.Core;

namespace Zilch.UI
{
    /// <summary>Installed or saved, but not opened for months: games, programs, Store apps, folders and big files.</summary>
    public sealed class UnusedTab : UserControl, IRefreshable
    {
        readonly Button _find = new Button { Text = "Find unused things", Width = 150, Font = Theme.Bold };
        readonly Button _stop = new Button { Text = "Stop", Width = 60, Enabled = false };
        readonly ComboBox _age = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
        readonly ComboBox _kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
        readonly ComboBox _min = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
        readonly CheckBox _showKept = new CheckBox { Text = "Show what I marked important", AutoSize = true, Margin = new Padding(12, 5, 0, 0) };
        readonly Label _info = new Label { Dock = DockStyle.Fill, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.Muted, UseMnemonic = false };
        readonly FastListView _list = new FastListView { Dock = DockStyle.Fill, ShowItemToolTips = true };
        readonly Button _remove = new Button { Text = "Remove…", Width = 100, Font = Theme.Bold };
        readonly Button _keep = new Button { Text = "Important: don't suggest again", Width = 210 };
        readonly Button _track = new Button { Text = "Track (what is this?)", Width = 150 };
        readonly Button _explore = new Button { Text = "Show in Explorer", Width = 130 };
        readonly Button _zilch = new Button { Text = "Show in Zilch", Width = 110 };
        readonly Label _selected = new Label { AutoSize = true, Font = Theme.Bold, Padding = new Padding(0, 6, 8, 0) };

        static readonly int[] Ages = { 3, 6, 12, 24 };
        static readonly int[] MinMB = { 50, 100, 500, 1024 };
        static readonly string[] KindName = { "Game", "Program", "Store app", "Folder", "File" };

        readonly SpaceTab _space;
        readonly AppsTab _apps;
        UnusedFinder _finder;
        List<UnusedItem> _items = new List<UnusedItem>();
        CancellationTokenSource _cts;

        public UnusedTab(SpaceTab space, AppsTab apps)
        {
            _space = space; _apps = apps;
            Dock = DockStyle.Fill;
            Padding = new Padding(8);

            _age.Items.AddRange(new object[] { "3 months", "6 months", "1 year", "2 years" }); _age.SelectedIndex = 1;
            _kind.Items.AddRange(new object[] { "Everything", "Games", "Programs", "Store apps", "Folders and files" }); _kind.SelectedIndex = 0;
            _min.Items.AddRange(new object[] { "50 MB", "100 MB", "500 MB", "1 GB" }); _min.SelectedIndex = 1;

            Label Text_(string t) => new Label { Text = t, AutoSize = true, Margin = new Padding(10, 7, 2, 0) };
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
            top.Controls.AddRange(new Control[] { _find, _stop, Text_("Not opened for at least"), _age, Text_("Show"), _kind, Text_("Bigger than"), _min, _showKept });
            var line = new Panel { Dock = DockStyle.Top, Height = 26 };
            line.Controls.Add(_info);

            _list.Columns.Add("Name", 260);
            _list.Columns.Add("Size", 85, HorizontalAlignment.Right);
            _list.Columns.Add("Last opened", 110);
            _list.Columns.Add("Kind", 80);
            _list.Columns.Add("Should you remove it?", 170);
            _list.Columns.Add("Why", 520);
            _list.Columns.Add("Where", 420);
            _list.NumericColumns.UnionWith(new[] { 1, 2 });
            _list.DoubleClick += (s, e) => Track();
            _list.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) RemoveSelected(); else if (e.KeyCode == Keys.Enter) Track(); };
            _list.SelectedIndexChanged += (s, e) => ShowSelection();

            var menu = new ContextMenuStrip();
            menu.Items.Add("Track (what is this? can I remove it?)", null, (s, e) => Track());
            menu.Items.Add("Show in Explorer", null, (s, e) => { var i = Sel().FirstOrDefault(); if (i != null) Dialogs.ShowInExplorer(i.Path); });
            menu.Items.Add("Show in Zilch", null, (s, e) => { var i = Sel().FirstOrDefault(); if (i != null) Nav.OpenPath(i.Path); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Important: don't suggest it again", null, (s, e) => MarkSelected(true));
            menu.Items.Add("Not important anymore: suggest it again", null, (s, e) => MarkSelected(false));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Remove…", null, (s, e) => RemoveSelected());
            _list.ContextMenuStrip = menu;

            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            bottom.Controls.AddRange(new Control[] { _remove, _keep, _track, _explore, _zilch, _selected });

            Controls.Add(_list);
            Controls.Add(bottom);
            Controls.Add(line);
            Controls.Add(top);

            _find.Click += (s, e) => Find();
            _stop.Click += (s, e) => _cts?.Cancel();
            _age.SelectedIndexChanged += (s, e) => Suggest();
            _min.SelectedIndexChanged += (s, e) => Suggest();
            _kind.SelectedIndexChanged += (s, e) => Fill();
            _showKept.CheckedChanged += (s, e) => Fill();
            _remove.Click += (s, e) => RemoveSelected();
            _keep.Click += (s, e) => MarkSelected(!Sel().All(i => i.IsKept));
            _track.Click += (s, e) => Track();
            _explore.Click += (s, e) => { var i = Sel().FirstOrDefault(); if (i != null) Dialogs.ShowInExplorer(i.Path); };
            _zilch.Click += (s, e) => { var i = Sel().FirstOrDefault(); if (i != null) Nav.OpenPath(i.Path); };
            Kept.Changed += () => { if (IsHandleCreated) BeginInvoke((Action)Suggest); };

            _info.Text = "Lists games, programs, apps, folders and big files you haven't opened for a long time. Looking takes a minute or two and deletes nothing.";
            ShowSelection();
        }

        public void RefreshNow() => Find();

        async void Find()
        {
            if (_stop.Enabled) return; // already looking
            var cts = _cts = new CancellationTokenSource();
            _find.Enabled = false; _stop.Enabled = true;
            var sw = Stopwatch.StartNew();
            UnusedFinder found = null;
            var progress = new Progress<string>(t => { if (_stop.Enabled) _info.Text = t; });
            try
            {
                found = await Task.Run(() =>
                {
                    Explain.WarmUp();
                    return UnusedFinder.Collect((what, part) => ((IProgress<string>)progress).Report($"Looking… {part * 100:0}%   {what}"), cts.Token);
                });
            }
            catch (Exception ex) { Crash.Log(ex, "Unused"); _info.Text = "That didn't work: " + ex.GetBaseException().Message; }
            _find.Enabled = true; _stop.Enabled = false;
            if (IsDisposed) return;
            // half a look would call things unused that aren't
            if (cts.IsCancellationRequested) { _info.Text = "Stopped. " + (_finder == null ? "Nothing to show yet." : "The list below is from the last full look."); return; }
            if (found == null) return;
            _finder = found;
            _find.Text = "Look again";
            Suggest();
        }

        void Suggest()
        {
            if (_finder != null) _items = _finder.Suggest(DateTime.Now.AddMonths(-Ages[_age.SelectedIndex]), MinMB[_min.SelectedIndex] * 1048576L);
            Fill();
        }

        void Fill()
        {
            if (_finder == null && !_showKept.Checked) return;
            var keepSel = new HashSet<string>(Sel().Select(i => i.Key), StringComparer.OrdinalIgnoreCase);
            IEnumerable<UnusedItem> show;
            if (_showKept.Checked)
                show = Kept.All().Select(k => _items.FirstOrDefault(i => i.Key.Equals(k, StringComparison.OrdinalIgnoreCase)) ?? new UnusedItem
                {
                    Kind = k.StartsWith("app:") ? UnusedKind.StoreApp : File.Exists(k) ? UnusedKind.File : UnusedKind.Folder, Name = k.StartsWith("app:") ? k.Substring(4) : Path.GetFileName(k), Path = k.StartsWith("app:") ? "" : k, MarkedKey = k, Size = -1, Cat = k.StartsWith("app:") ? Cat.Programs : Categories.ForPath(k), Verdict = Verdict.Keep, Why = "You marked it important.",
                });
            else show = _items.Where(i => !i.IsKept && Exists(i) && KindShown(i.Kind));

            _list.BeginUpdate();
            _list.Items.Clear();
            _list.ListViewItemSorter = null;
            foreach (var i in show)
            {
                // "assets" says nothing; "MyGame\\assets" does
                var it = new ListViewItem(i.Kind >= UnusedKind.Folder ? Path.Combine(Path.GetFileName(Path.GetDirectoryName(i.Path) ?? ""), i.Name) : i.Name) { Tag = i, UseItemStyleForSubItems = false, ToolTipText = i.Name + "\n" + i.Path + "\n\n" + i.Why };
                it.SubItems.Add(FastListView.SizeCell(it, i.Size));
                it.SubItems.Add(new ListViewItem.ListViewSubItem(it, i.LastOpened?.ToString("yyyy-MM-dd") ?? "no record") { Tag = i.LastOpened?.Ticks ?? 0L, ForeColor = i.LastOpened == null ? Theme.Muted : SystemColors.ControlText });
                it.SubItems.Add(KindName[(int)i.Kind]);
                var v = it.SubItems.Add(i.Size < 0 || i.IsKept ? "You marked it important" : Explanation.VerdictLabel(i.Verdict));
                v.ForeColor = i.IsKept ? Theme.Accent : TrackDialog.ColorOf(i.Verdict); v.Font = Theme.Bold;
                it.SubItems.Add(i.Why);
                it.SubItems.Add(i.Path).ForeColor = Theme.Muted;
                if (keepSel.Contains(i.Key)) it.Selected = true;
                _list.Items.Add(it);
            }
            _list.EndUpdate();

            var rows = _list.Items.Cast<ListViewItem>().Select(x => (UnusedItem)x.Tag).ToList();
            int kept = _items.Count(i => i.IsKept);
            _info.Text = _showKept.Checked
                ? (rows.Count == 0 ? "You haven't marked anything as important yet. Select something and press \"Important: don't suggest again\"." : $"{rows.Count} thing(s) you marked important. Select one and press \"Suggest it again\" to undo.")
                : rows.Count == 0 ? $"Nothing here hasn't been opened for {_age.Text}. Try a shorter time or a smaller size."
                : $"{rows.Count} thing(s), {Fmt.Size(rows.Sum(i => Math.Max(0, i.Size)))}, not opened for at least {_age.Text}." + (kept > 0 ? $"  {kept} marked important, not shown." : "") +
                  $"  Windows' run history here starts {_finder.HistoryStart:yyyy-MM-dd}." + (Elevation.IsAdmin ? "" : "  As admin Zilch can read more of it.");
            ShowSelection();
        }

        static bool Exists(UnusedItem i) => string.IsNullOrEmpty(i.Path) || Directory.Exists(i.Path) || File.Exists(i.Path);

        bool KindShown(UnusedKind k) =>
            _kind.SelectedIndex == 0 || (_kind.SelectedIndex == 4 ? k >= UnusedKind.Folder : (int)k == _kind.SelectedIndex - 1);

        IEnumerable<UnusedItem> Sel() => _list.SelectedItems.Cast<ListViewItem>().Select(i => (UnusedItem)i.Tag);

        void ShowSelection()
        {
            var s = Sel().ToList();
            _remove.Enabled = _keep.Enabled = s.Count > 0;
            _track.Enabled = _explore.Enabled = _zilch.Enabled = s.Count == 1 && s[0].Path.Length > 0;
            if (s.Any(i => i.Path.Length == 0)) _remove.Enabled = false; // only a mark, nothing looked up yet
            _keep.Text = s.Count > 0 && s.All(i => i.IsKept) ? "Suggest it again" : "Important: don't suggest again";
            _selected.Text = s.Count == 0 ? "" : $"{s.Count} selected, {Fmt.Size(s.Sum(i => Math.Max(0, i.Size)))}";
        }

        void MarkSelected(bool important)
        {
            var s = Sel().ToList();
            if (s.Count == 0) return;
            if (important) Kept.Mark(s.Select(i => i.Key)); else Kept.Unmark(s.Select(i => i.Key));
            History.Add(important ? "Marked important" : "Unmarked", $"{s.Count} item(s)", s.Select(i => "- " + i.Key));
        }

        void Track()
        {
            var i = Sel().FirstOrDefault();
            if (i == null || i.Path.Length == 0) return;
            TrackDialog.Open(this, i.Name, () =>
            {
                var e = i.Appx != null ? Explain.ForAppx(i.Appx) : Explain.ForPath(i.Path, i.IsDir, i.Cat, i.Size < 0 ? Scanner.SizeOf(i.Path) : i.Size);
                // here "not opened for months" is the point: an installed program may go, with its own uninstaller
                if (!i.IsKept && i.Kind <= UnusedKind.StoreApp)
                {
                    e.Title = i.Name; e.Verdict = i.Verdict;
                    e.Conclusion = i.Why + (i.App != null || i.Appx != null ? " Use Remove in the Unused tab: it runs the real uninstaller and then looks for leftovers." : "");
                }
                return e;
            }, () => Nav.OpenPath(i.Path));
        }

        void RemoveSelected()
        {
            var s = Sel().Where(i => i.Path.Length > 0).ToList();
            if (s.Count == 0) return;
            // plain files and folders in one go, everything installed one by one with its own uninstaller
            var plain = s.Where(i => i.App == null && i.Appx == null && i.SteamId == null && !i.Epic).ToList();
            if (plain.Count > 0)
                _space.DeleteItems(plain.Select(i => new SpaceItem { Path = i.Path, Size = i.Size < 0 ? Scanner.SizeOf(i.Path) : i.Size, IsDir = i.IsDir, Cat = i.Cat }).ToList(), false);
            foreach (var i in s.Except(plain))
            {
                if (i.SteamId != null) Launch(i, "Steam", InstalledApps.SteamUninstallLink(i.SteamId), "Steam opens and asks you to confirm.");
                else if (i.Epic) Launch(i, "Epic Games Launcher", "com.epicgames.launcher://", "The Epic Games Launcher opens. In your library, click the three dots next to the game, then Uninstall.");
                else if (i.App != null) _apps.Uninstall(i.App, false);
                else RemoveStoreApp(i);
            }
            Fill();
        }

        void Launch(UnusedItem i, string launcher, string link, string what)
        {
            if (MessageBox.Show(this, $"Uninstall {i.Name} ({Fmt.Size(i.Size)})?\n\n{what}\n\nPress \"Look again\" here when it's done.", launcher, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try { Process.Start(link); History.Add("Opened " + launcher, "to uninstall " + i.Name); }
            catch (Exception ex) { MessageBox.Show(this, $"{launcher} didn't open: {ex.Message}", "Zilch", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void RemoveStoreApp(UnusedItem i)
        {
            if (MessageBox.Show(this, $"Remove {i.Name} ({Fmt.Size(i.Size)})?\n\nThe app and its data on this PC are deleted.", "Zilch", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            var res = Busy.Run(this, $"Removing {i.Name}…", f => { var (ok, failed) = Debloat.RemoveAppx(new[] { i.Appx }, false); return Tuple.Create(ok, failed); });
            if (res == null) return;
            History.Add("Removed Windows apps", $"{res.Item1} removed, {res.Item2.Count} failed", new[] { "- " + i.Appx.Name });
            if (res.Item2.Count > 0) { MessageBox.Show(this, $"Windows didn't let {i.Name} go." + (Elevation.IsAdmin ? "" : " Restart Zilch as admin and try again."), "Zilch", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            _items.Remove(i);
        }
    }
}
