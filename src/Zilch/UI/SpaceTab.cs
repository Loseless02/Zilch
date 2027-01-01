using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Zilch.Core;

namespace Zilch.UI
{
    /// <summary>A file or folder shown in the Space or Inspector list.</summary>
    public sealed class SpaceItem
    {
        public string Path; public long Size; public bool IsDir; public DirNode Node; public uint Attr; public Risk Risk; public Cat Cat; public string KindText;
        /// <summary>Search result: letters of the name to highlight. The row then shows "name   folder it is in".</summary>
        public bool[] Marks;
    }

    /// <summary>"What is eating my disk?" Scan a drive, drill into folders, delete.</summary>
    public sealed class SpaceTab : UserControl, IRefreshable
    {
        readonly ComboBox _drives = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, DrawMode = DrawMode.OwnerDrawFixed };
        readonly Button _scan = new Button { Text = "Scan", Width = 80 };
        readonly Button _folder = new Button { Text = "Scan a folder…", Width = 110 };
        readonly Button _stop = new Button { Text = "Stop", Width = 60, Enabled = false };
        readonly Button _refresh = new Button { Text = "Refresh", Width = 80 };
        readonly Button _up = new Button { Text = "↑ Up", Width = 60, Enabled = false };
        readonly RadioButton _viewFolders = new RadioButton { Text = "Browse folders", Checked = true, AutoSize = true };
        readonly RadioButton _viewFiles = new RadioButton { Text = "Biggest files", AutoSize = true };
        readonly Label _path = new Label { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = Theme.Bold };
        readonly Label _summary = new Label { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.Muted, AutoEllipsis = true };
        readonly TextBox _search = new TextBox { Dock = DockStyle.Fill, Font = new Font(Theme.Text.FontFamily, Theme.Text.Size * 1.3f), Margin = new Padding(0, 2, 8, 2) };
        readonly CheckBox _relatives = new CheckBox { Text = "Show relatives (similar names, typos)", AutoSize = true, Margin = new Padding(0, 7, 8, 0) };
        readonly Button _clear = new Button { Text = "Clear", Width = 70, Height = 28, Margin = new Padding(0, 2, 0, 0), Enabled = false };
        readonly CategoryBar _bar = new CategoryBar();
        readonly FastListView _list = new FastListView { Dock = DockStyle.Fill, OwnerDraw = true };
        readonly Button _delete = new Button { Text = "Delete selected", Width = 130 };
        readonly Button _empty = new Button { Text = "Free up this folder", Width = 140 };
        readonly Button _selectAll = new Button { Text = "Select all", Width = 90 };
        readonly Button _explore = new Button { Text = "Show in Explorer", Width = 130 };
        readonly Button _track = new Button { Text = "Track (what is this?)", Width = 150 };
        readonly System.Windows.Forms.Timer _progress = new System.Windows.Forms.Timer { Interval = 150 };
        readonly System.Windows.Forms.Timer _debounce = new System.Windows.Forms.Timer { Interval = 200 };
        readonly System.Windows.Forms.Timer _live = new System.Windows.Forms.Timer { Interval = 1000 };

        DirNode _root, _current;
        Scanner _scanner;
        List<FileEntry> _topFiles = new List<FileEntry>();
        CancellationTokenSource _cts, _searchCts;
        DriveInfo _drive;
        long[] _catTotals;
        DateTime _scannedAt;
        string _afterScanSelect;
        bool _stale, _selfChange;

        /// <summary>The Inspector tab, set by MainForm.</summary>
        public InspectorTab Inspector;

        /// <summary>A new scan (another drive or folder) replaced the old one.</summary>
        public event Action ScanReplaced;

        public SpaceTab()
        {
            Dock = DockStyle.Fill;
            Padding = new Padding(8);

            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
            top.Controls.AddRange(new Control[] { _drives, _scan, _folder, _stop, _refresh });

            var nav = new TableLayoutPanel { Dock = DockStyle.Top, Height = 32, ColumnCount = 4 };
            nav.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            nav.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            nav.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            nav.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            nav.Controls.Add(_up, 0, 0); nav.Controls.Add(_path, 1, 0);
            nav.Controls.Add(_viewFolders, 2, 0); nav.Controls.Add(_viewFiles, 3, 0);

            var find = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 4, 0, 2) };
            find.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            find.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            find.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            find.Controls.Add(_search, 0, 0); find.Controls.Add(_relatives, 1, 0); find.Controls.Add(_clear, 2, 0);

            var sum = new Panel { Dock = DockStyle.Top, Height = 24 };
            sum.Controls.Add(_summary);

            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            bottom.Controls.AddRange(new Control[] { _delete, _empty, _selectAll, _explore, _track });

            _list.Columns.Add("Name", 360);
            _list.Columns.Add("Size", 90, HorizontalAlignment.Right);
            _list.Columns.Add("Share", 160);
            _list.Columns.Add("Files", 80, HorizontalAlignment.Right);
            _list.Columns.Add("Kind", 130);
            _list.Columns.Add("Note", 300);
            AddVerdictColumn(_list);
            _list.NumericColumns.UnionWith(new[] { 1, 2, 3 });
            _list.DrawColumnHeader += (s, e) => e.DrawDefault = true;
            _list.DrawItem += (s, e) => { };
            _list.DrawSubItem += DrawSubItem;
            _list.DoubleClick += (s, e) => OpenSelected();
            _list.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) OpenSelected();
                else if (e.KeyCode == Keys.Back) GoUp();
                else if (e.KeyCode == Keys.Delete) DeleteSelected();
            };

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, (s, e) => OpenSelected());
            menu.Items.Add("Show in Explorer", null, (s, e) => Explore());
            menu.Items.Add("Track (what is this? can I remove it?)", null, (s, e) => TrackSelected());
            menu.Items.Add("Important: never suggest removing it (or undo)", null, (s, e) => SpaceTab.ToggleKept(Selected()));
            menu.Items.Add("Copy path", null, (s, e) => { var r = Selected().FirstOrDefault(); if (r != null) try { Clipboard.SetText(r.Path); } catch { } });
            menu.Items.Add("Select all", null, (s, e) => _list.SelectAll());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Free up this folder (keep folder, delete what's inside)", null, (s, e) => FreeUpSelected());
            menu.Items.Add("Delete", null, (s, e) => DeleteSelected());
            _list.ContextMenuStrip = menu;

            Controls.Add(_list);
            Controls.Add(bottom);
            Controls.Add(sum);
            Controls.Add(nav);
            Controls.Add(find);
            Controls.Add(_bar);
            Controls.Add(top);

            _drives.DrawItem += (s, e) =>
            {
                e.DrawBackground();
                if (e.Index >= 0) TextRenderer.DrawText(e.Graphics, _drives.Items[e.Index].ToString(), e.Font, e.Bounds, e.ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            };
            _drives.DropDown += (s, e) => _drives.Invalidate();
            _drives.SelectedIndexChanged += (s, e) => { if (_root == null) UpdateBar(); };
            _scan.Click += (s, e) => { if (_drives.SelectedItem is DriveItem d) StartScan(d.Drive.RootDirectory.FullName, d.Drive); };
            _folder.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog { Description = "Pick a folder to scan" })
                    if (dlg.ShowDialog(this) == DialogResult.OK) StartScan(dlg.SelectedPath, null);
            };
            _stop.Click += (s, e) => _cts?.Cancel();
            _refresh.Click += (s, e) => Refresh_();
            _up.Click += (s, e) => GoUp();
            _viewFolders.CheckedChanged += (s, e) => Fill();
            // clicking a view leaves the search (MouseClick: a radio button also "clicks" when it merely gets the focus)
            _viewFolders.MouseClick += (s, e) => LeaveSearch();
            _viewFiles.MouseClick += (s, e) => LeaveSearch();
            _search.HandleCreated += (s, e) => Cue();
            _search.TextChanged += (s, e) => { _clear.Enabled = _search.TextLength > 0; _debounce.Stop(); _debounce.Start(); };
            _search.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape) LeaveSearch();
                else if (e.KeyCode == Keys.Enter && _root == null) _scan.PerformClick(); // nothing scanned yet: scan, then search
                else if (e.KeyCode == Keys.Enter) { _debounce.Stop(); Fill(); }
                else if (e.KeyCode == Keys.Down && _list.Items.Count > 0) { _list.Focus(); _list.Items[0].Selected = _list.Items[0].Focused = true; }
                else return;
                e.Handled = e.SuppressKeyPress = true;
            };
            _relatives.CheckedChanged += (s, e) => { if (Searching) Fill(); };
            _clear.Click += (s, e) => { LeaveSearch(); _search.Focus(); };
            _debounce.Tick += (s, e) =>
            {
                _debounce.Stop();
                if (_root != null) Fill();
                else if (Searching && !_stop.Enabled) _summary.Text = "Nothing is scanned yet. Press Enter (or Scan) to scan the drive, then the matches show up here.";
            };
            _delete.Click += (s, e) => DeleteSelected();
            _empty.Click += (s, e) => FreeUpSelected();
            _selectAll.Click += (s, e) => { _list.Focus(); _list.SelectAll(); };
            _explore.Click += (s, e) => Explore();
            _track.Click += (s, e) => TrackSelected();
            _bar.SegmentClicked += OnSegment;
            _progress.Tick += (s, e) =>
            {
                if (_scanner == null) return;
                _summary.Text = $"Scanning… {_scanner.FilesSeen:N0} files, {Fmt.Size(_scanner.BytesSeen)}   {_scanner.CurrentPath}";
            };
            // every second: free space, the bar, the drive list. Cheap: no disk scanning here.
            _live.Tick += (s, e) => { if (Visible) { _drives.Invalidate(); UpdateBar(); } };
            VisibleChanged += (s, e) => { if (Visible) { _drives.Invalidate(); UpdateBar(); } };

            AppState.Changed += () => { if (IsHandleCreated) BeginInvoke((Action)Fill); };
            Prefs.Changed += ApplyPrefs;
            Kept.Changed += () => { if (IsHandleCreated) BeginInvoke((Action)Fill); };
            // anything another tab deletes (Junk clean, uninstall...) makes this scan out of date
            History.Added += h =>
            {
                if (_selfChange || _root == null) return;
                if ((h.Summary ?? "").Contains(" freed") || h.Action.StartsWith("Remove") || h.Action.StartsWith("Uninstall") || h.Action.StartsWith("Force"))
                {
                    _stale = true;
                    try { if (IsHandleCreated) BeginInvoke((Action)UpdateBar); } catch { }
                }
            };
            ApplyPrefs();
            LoadDrives();
            HandleCreated += (s, e) => { UpdateBar(); _live.Start(); };
        }

        sealed class DriveItem
        {
            public DriveInfo Drive;
            public override string ToString()
            {
                try { return $"{Drive.Name}  {Drive.VolumeLabel}   {Fmt.Size(Drive.AvailableFreeSpace)} free of {Fmt.Size(Drive.TotalSize)}"; }
                catch { return Drive.Name; }
            }
        }

        void LoadDrives()
        {
            _drives.Items.Clear();
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                    if (d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
                        _drives.Items.Add(new DriveItem { Drive = d });
            }
            catch { }
            if (_drives.Items.Count > 0) _drives.SelectedIndex = 0;
            _summary.Text = "Pick a drive and press Scan. Nothing is deleted without asking you first.";
        }

        DriveInfo BarDrive => _root != null ? _drive : (_drives.SelectedItem as DriveItem)?.Drive;

        /// <summary>Redraw the colored disk bar from cached numbers plus live free space.</summary>
        void UpdateBar()
        {
            var segs = new List<CategoryBar.Seg>();
            long total;
            string caption, hint;
            var d = BarDrive;
            long free = 0, size = 0;
            if (d != null) { try { free = d.AvailableFreeSpace; size = d.TotalSize; } catch { d = null; } }

            if (_root != null && _catTotals != null)
            {
                for (int i = 0; i < Categories.N; i++)
                    if (_catTotals[i] > 0) segs.Add(new CategoryBar.Seg { Name = Categories.Names[i], Color = Theme.CatColors[i], Bytes = _catTotals[i], Key = (Cat)i });
                segs.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
                // Unknown always last, like Steam's "other"
                var unk = segs.FirstOrDefault(s => (Cat)s.Key == Cat.Unknown);
                if (unk != null) { segs.Remove(unk); segs.Add(unk); }
                if (d != null)
                {
                    long unseen = (size - free) - _root.Size;
                    if (unseen > 0 && Prefs.BarHidden) segs.Add(new CategoryBar.Seg { Name = "Hidden from apps", Color = Theme.Hidden, Bytes = unseen, Key = "hidden" });
                    if (Prefs.BarFree) segs.Add(new CategoryBar.Seg { Name = "Free", Color = Theme.Free, Bytes = free, Key = "free" });
                    // hard links (WinSxS) and cloud placeholders can make the scan bigger than the used space
                    total = Math.Max(size, segs.Sum(x => x.Bytes));
                    caption = $"{d.Name.TrimEnd('\\')}   {Fmt.Size(free)} free of {Fmt.Size(size)}";
                }
                else
                {
                    total = _root.Size;
                    caption = $"{_root.FullPath}   {Fmt.Size(_root.Size)}";
                }
                hint = _stale ? "Files changed since this scan (cleanup / uninstall). Press Refresh (F5) to update."
                              : $"scanned {Ago(_scannedAt)}. Click a color to see what's in it.";
            }
            else if (d != null)
            {
                segs.Add(new CategoryBar.Seg { Name = "Used", Color = Theme.Bar, Bytes = size - free, Key = "used" });
                segs.Add(new CategoryBar.Seg { Name = "Free", Color = Theme.Free, Bytes = free, Key = "free" });
                total = size;
                caption = $"{d.Name.TrimEnd('\\')}   {Fmt.Size(free)} free of {Fmt.Size(size)}";
                hint = "Scan to break it down by type.";
            }
            else { _bar.SetData("", "", segs, 1); return; }
            _bar.SetData(caption, hint, segs, total);
        }

        static string Ago(DateTime t)
        {
            var s = (DateTime.Now - t).TotalSeconds;
            if (s < 60) return "just now";
            if (s < 3600) return $"{(int)(s / 60)} min ago";
            return t.ToString("HH:mm");
        }

        void OnSegment(CategoryBar.Seg s)
        {
            if (s.Key is Cat c)
            {
                if (_root == null || Inspector == null) return;
                Inspector.Show(c, CategoryItems(c), _catTotals[(int)c]);
                Nav.Show(Inspector);
            }
            else if (s.Key as string == "hidden")
                Dialogs.Info(this, $"{Fmt.Size(s.Bytes)} is used on this drive but no app is allowed to read it: restore points, " +
                                   "System Volume Information, the NTFS file table, other users' folders and locked Windows folders." +
                                   (Elevation.IsAdmin ? "" : "\n\nRestart Zilch as admin and scan again to see more of it."));
        }

        static SpaceItem Item(string path, long size, bool isDir, DirNode node, uint attr) =>
            new SpaceItem { Path = path, Size = size, IsDir = isDir, Node = node, Attr = attr };

        void StartScan(string root, DriveInfo drive) => StartScanAsync(root, drive);

        async void StartScanAsync(string root, DriveInfo drive)
        {
            if (_stop.Enabled) return; // already scanning
            _cts = new CancellationTokenSource();
            _scanner = new Scanner(_cts.Token);
            _scan.Enabled = _folder.Enabled = _refresh.Enabled = false; _stop.Enabled = true;
            _list.Items.Clear();
            _path.Text = root;
            _progress.Start();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var sc = _scanner;
            DirNode node = null;
            long[] totals = null;
            try
            {
                var warm = Task.Run(() => Explain.WarmUp());
                node = await Task.Run(() => sc.Scan(root));
                await warm;
                totals = await Task.Run(() => Categories.Totals(node));
            }
            catch (Exception ex) { Crash.Log(ex, "Scan"); MessageBox.Show(this, ex.Message, "Scan failed"); node = null; }
            _progress.Stop();
            _scan.Enabled = _folder.Enabled = _refresh.Enabled = true; _stop.Enabled = false;
            if (node == null) return;
            _drive = drive;
            _root = _current = node;
            _catTotals = totals;
            _treeVersion++;
            _scannedAt = DateTime.Now;
            _stale = false;
            _topFiles = sc.TopFiles();
            var took = sw.Elapsed.TotalSeconds;
            _summary.Text = $"{Fmt.Size(node.Size)} in {node.FileCount:N0} files, scanned in {took:0.0}s. {sc.DeniedCount:N0} folder(s) not readable." +
                            (drive != null && !Elevation.IsAdmin ? "   Run as admin to see more." : "");
            if (_cts.IsCancellationRequested) _summary.Text = "Stopped. Sizes below are partial.   " + _summary.Text;
            _viewFolders.Checked = true;
            if (_afterScanSelect != null) { var p = _afterScanSelect; _afterScanSelect = null; OpenPath(p); }
            else Fill();
            UpdateBar();
            try { if (InvokeRequired) BeginInvoke((Action)(() => ScanReplaced?.Invoke())); else ScanReplaced?.Invoke(); }
            catch (Exception ex) { Crash.Log(ex, "Inspector update"); }
        }

        /// <summary>Everything in one category of the current scan, biggest first.</summary>
        public List<SpaceItem> CategoryItems(Cat c)
        {
            if (_root == null) return new List<SpaceItem>();
            var items = Categories.Find(_root, c).Select(ci => Item(ci.Path, ci.Size, ci.IsDir, ci.Node, ci.Attr)).ToList();
            foreach (var i in items) i.Cat = c;
            return items;
        }

        /// <summary>Rescan the folder you're looking at (or everything) without starting over.</summary>
        void Refresh_()
        {
            LoadDrivesKeepSelection();
            if (_root == null) { UpdateBar(); return; }
            var node = _viewFolders.Checked && !Searching ? _current : _root; // a search covers the whole scan
            if (node == _root && _drive != null &&
                MessageBox.Show(this, "Refresh rescans the whole drive. Continue?\n\n(Tip: open a folder first to refresh just that folder.)",
                    "Zilch", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            Busy.Run(this, "Refreshing " + node.FullPath, f =>
            {
                f.Report(node.FullPath);
                Scanner.Rescan(node);
                _catTotals = Categories.Totals(_root); _treeVersion++;
                lock (_topFiles) _topFiles.RemoveAll(t => !File.Exists(t.Path));
            });
            _scannedAt = DateTime.Now;
            if (node == _root) _stale = false;
            Fill();
            UpdateBar();
            ShowTotals("refreshed");
        }

        void ShowTotals(string why)
        {
            if (_root != null) _summary.Text = $"{Fmt.Size(_root.Size)} in {_root.FileCount:N0} files ({why}, {DateTime.Now:HH:mm:ss}).";
        }

        void LoadDrivesKeepSelection()
        {
            var sel = (_drives.SelectedItem as DriveItem)?.Drive.Name;
            LoadDrives();
            for (int i = 0; i < _drives.Items.Count; i++)
                if (((DriveItem)_drives.Items[i]).Drive.Name == sel) _drives.SelectedIndex = i;
        }

        /// <summary>Show a file or folder in the Space tab ("Show in Zilch"). Scans the folder if it isn't scanned yet.</summary>
        public void OpenPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            path = Guard.Norm(path);
            bool isFile = File.Exists(path);
            var folder = isFile ? System.IO.Path.GetDirectoryName(path) : path;
            Nav.Show(this);
            var node = FindNode(folder);
            if (node == null)
            {
                if (!Directory.Exists(folder)) return;
                if (!_scan.Enabled) return; // a scan is running
                ClearSearch();
                _afterScanSelect = path;
                StartScan(folder, null);
                return;
            }
            ClearSearch();
            _viewFolders.Checked = true;
            _current = node;
            Fill();
            if (isFile)
                foreach (ListViewItem it in _list.Items)
                    if (it.Tag is SpaceItem r && string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase))
                    { it.Selected = true; it.EnsureVisible(); _list.Focus(); break; }
        }

        bool ShowHidden => AppState.IsAdvancedOrMore;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
        void Cue() { try { SendMessage(_search.Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, "Search every file and folder in this scan…"); } catch { } }

        /// <summary>Text in the search box: the list shows matches from the whole scan, not the open folder.</summary>
        bool Searching => _search.Text.Trim().Length > 0;

        const int MaxHits = 5000; // rows; more than this freezes the list and nobody scrolls that far

        /// <summary>Empty the search box without redrawing the list.</summary>
        void ClearSearch()
        {
            _searchCts?.Cancel();
            _search.Text = "";
            _debounce.Stop();
        }

        /// <summary>Back to the folder (or biggest files) you were looking at.</summary>
        void LeaveSearch()
        {
            if (_search.TextLength == 0) return;
            ClearSearch();
            Fill();
            if (_root != null && !_stop.Enabled) ShowTotals("search closed");
        }

        /// <summary>Find the typed text in every file and folder name of the scan, in the background.</summary>
        void RunSearch()
        {
            if (_stop.Enabled) return; // scanning: the search runs when the scan is done
            var q = _search.Text.Trim();
            bool rel = _relatives.Checked, showHidden = ShowHidden;
            var nodes = Flat();
            var root = _root;
            var cts = _searchCts = new CancellationTokenSource();
            _path.Text = $"Search \"{q}\" in {root.FullPath}";
            _up.Enabled = false;
            _summary.Text = "Searching…";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int hidden = 0, filtered = 0, total = 0;
            Task.Run(() =>
            {
                // filter first, cut the list after: hidden matches must not use up the rows
                var show = new List<SearchHit>();
                foreach (var h in Search.Run(nodes, q, rel, cts.Token, int.MaxValue))
                {
                    if (h.IsDir && h.Node == root) continue;
                    if (h.Hidden && !showHidden) { hidden++; continue; }
                    if (!Prefs.Pass(h.IsDir, h.Size)) { filtered++; continue; }
                    total++;
                    if (show.Count < MaxHits) show.Add(h);
                }
                return show;
            }).ContinueWith(t =>
            {
                try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => ShowHits(t))); } catch (Exception ex) { Crash.Log(ex, "Search"); }
            });

            void ShowHits(Task<List<SearchHit>> t)
            {
                if (cts.IsCancellationRequested || IsDisposed) return;
                if (t.IsFaulted) { Crash.Log(t.Exception, "Search"); _list.Items.Clear(); _summary.Text = "Search failed: " + t.Exception.GetBaseException().Message; return; }
                var keep = new HashSet<string>(Selected().Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
                var rows = new List<ListViewItem>(t.Result.Count);
                foreach (var h in t.Result)
                {
                    var r = new SpaceItem
                    {
                        Path = h.Path, Size = h.Size, IsDir = h.IsDir, Node = h.IsDir ? h.Node : null,
                        Attr = h.Hidden ? Native.FILE_ATTRIBUTE_HIDDEN : 0u,
                        Cat = h.IsDir ? h.Node.Cat : Categories.ForFile(h.Name, h.Node.Cat),
                        Marks = Search.Marks(h.Name, q, rel),
                    };
                    r.Risk = Guard.Classify(r.Path);
                    var it = MakeRow(r, true, Math.Max(1, root.Size), h.Hidden);
                    if (keep.Contains(r.Path)) it.Selected = true;
                    rows.Add(it);
                }
                _list.BeginUpdate();
                _list.Items.Clear();
                _list.ListViewItemSorter = null;
                _list.Items.AddRange(rows.ToArray());
                _list.EndUpdate();
                _summary.Text = (total == 0 ? "Nothing found." : $"{total:N0} match(es) in {sw.Elapsed.TotalSeconds:0.0}s.") +
                                (total > rows.Count ? $" Showing the closest {rows.Count:N0}; type more to narrow it down." : "") +
                                (hidden > 0 ? $"  {hidden:N0} hidden: Advanced shows them." : "") +
                                (filtered > 0 ? $"  {filtered:N0} left out by your filter ({Prefs.FilterText()})." : "") +
                                (total == 0 && !rel ? "  Try \"Show relatives\" for similar names." : "");
            }
        }

        void Fill()
        {
            if (_root == null) return;
            _searchCts?.Cancel();
            if (Searching) { RunSearch(); return; }
            var keep = new HashSet<string>(Selected().Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
            _list.BeginUpdate();
            _list.Items.Clear();
            _list.ListViewItemSorter = null;
            var rows = new List<SpaceItem>();
            long hiddenBytes = 0, filteredBytes = 0; int hiddenCount = 0, filtered = 0;

            if (_viewFolders.Checked)
            {
                _path.Text = _current.FullPath;
                _up.Enabled = _current.Parent != null;
                foreach (var c in _current.Children)
                {
                    // color a folder by what is actually inside it (AppData\NVIDIA is mostly shader cache)
                    var (dom, share) = Categories.Dominant(c);
                    rows.Add(new SpaceItem
                    {
                        Path = c.FullPath, Size = c.Size, IsDir = true, Node = c, Attr = c.Attributes, Cat = dom,
                        KindText = share >= 0.6 ? Categories.Name(dom) : $"Mixed, mostly {Categories.Name(dom)}",
                    });
                }
                foreach (var f in Scanner.ListFiles(_current.FullPath))
                    rows.Add(new SpaceItem { Path = f.Path, Size = f.Size, IsDir = false, Attr = f.Attributes, Cat = Categories.ForFile(System.IO.Path.GetFileName(f.Path), _current.Cat) });
            }
            else
            {
                _path.Text = $"Biggest files in {_root.FullPath}";
                _up.Enabled = false;
                List<FileEntry> top;
                lock (_topFiles) top = _topFiles.ToList();
                foreach (var f in top)
                    if (File.Exists(f.Path))
                    {
                        var dir = System.IO.Path.GetDirectoryName(f.Path);
                        var owner = FindNode(dir);
                        rows.Add(new SpaceItem { Path = f.Path, Size = f.Size, Attr = f.Attributes, Cat = Categories.ForFile(System.IO.Path.GetFileName(f.Path), owner?.Cat ?? Categories.ForPath(dir)) });
                    }
            }

            long parentSize = _viewFolders.Checked ? Math.Max(1, _current.Size) : Math.Max(1, _root.Size);
            foreach (var r in rows.OrderByDescending(r => r.Size))
            {
                bool hidden = (r.Attr & (Native.FILE_ATTRIBUTE_HIDDEN | Native.FILE_ATTRIBUTE_SYSTEM)) != 0;
                if (hidden && !ShowHidden) { hiddenBytes += r.Size; hiddenCount++; continue; }
                if (!Prefs.Pass(r.IsDir, r.Size)) { filtered++; filteredBytes += r.Size; continue; }
                r.Risk = Guard.Classify(r.Path);
                var it = MakeRow(r, _viewFolders.Checked, parentSize, hidden);
                if (keep.Contains(r.Path)) it.Selected = true;
                _list.Items.Add(it);
            }
            if (hiddenCount > 0)
            {
                var it = new ListViewItem($"    + {hiddenCount} hidden/system item(s). Switch to Advanced to see them.") { ForeColor = Theme.Muted };
                it.SubItems.Add(FastListView.SizeCell(it, hiddenBytes));
                _list.Items.Add(it);
            }
            if (filtered > 0)
            {
                var it = new ListViewItem($"    + {filtered} item(s) hidden by your filter ({Prefs.FilterText()}). Change it in Settings.") { ForeColor = Theme.Muted };
                it.SubItems.Add(FastListView.SizeCell(it, filteredBytes));
                _list.Items.Add(it);
            }
            _list.EndUpdate();
        }

        /// <summary>One list row with the colors Zilch uses everywhere (also used by the Inspector).</summary>
        internal static ListViewItem MakeRow(SpaceItem r, bool shortName, long parentSize, bool hidden)
        {
            var name = shortName ? System.IO.Path.GetFileName(r.Path) : r.Path;
            var it = new ListViewItem(r.IsDir && shortName ? name + "\\" : name) { Tag = r };
            if (r.IsDir && Prefs.BoldFolders) it.Font = Theme.Bold;
            it.SubItems.Add(FastListView.SizeCell(it, r.Size));
            it.SubItems.Add(new ListViewItem.ListViewSubItem(it, "") { Tag = (long)(r.Size * 1000 / Math.Max(1, parentSize)) });
            it.SubItems.Add(new ListViewItem.ListViewSubItem(it, r.IsDir && r.Node != null ? r.Node.FileCount.ToString("N0") : "") { Tag = r.IsDir && r.Node != null ? r.Node.FileCount : 0L });
            it.SubItems.Add(r.KindText ?? Categories.Name(r.Cat));

            var notes = new List<string>();
            if (r.IsDir && r.Node != null && r.Node.Denied) notes.Add("not readable");
            if (hidden) notes.Add("hidden by Windows");
            if (r.Risk == Risk.Protected) notes.Add(AppState.IsSudo ? "SYSTEM: deleting may break Windows" : "locked: system (Sudo only)");
            else if (r.Risk == Risk.Caution) notes.Add(AppState.IsAdvancedOrMore ? "shared / whole app" : "locked: Advanced only");
            it.SubItems.Add(string.Join(", ", notes));
            var d = Explain.Decide(r.Path, r.IsDir, r.Node != null ? Explain.CatOf(r.Node) : r.Cat, r.Risk, r.Node?.Newest ?? 0);
            it.SubItems.Add(new ListViewItem.ListViewSubItem(it, (d.V == Verdict.Remove ? "Yes: " : d.V == Verdict.Keep ? "No: " : "Your call: ") + d.Short) { Tag = d.V });

            if (!Prefs.ColorRisk) { if (hidden) it.ForeColor = Theme.Muted; return it; }
            if (r.Risk == Risk.Protected) it.ForeColor = AppState.IsSudo ? Theme.Danger : Theme.Muted;
            else if (r.Risk == Risk.Caution) it.ForeColor = Theme.Warn;
            else if (hidden) it.ForeColor = Theme.Muted;
            return it;
        }

        void DrawSubItem(object sender, DrawListViewSubItemEventArgs e) => DrawCell((ListView)sender, e);

        /// <summary>Name gets a category color chip, Share gets a bar in the category color.</summary>
        internal static void DrawCell(ListView list, DrawListViewSubItemEventArgs e)
        {
            var r = e.Item.Tag as SpaceItem;
            if (e.ColumnIndex == 0 && r != null && (Prefs.ColorChips || r.Marks != null))
            {
                e.DrawBackground();
                bool sel = e.Item.Selected;
                if (sel) e.Graphics.FillRectangle(SystemBrushes.Highlight, e.Bounds);
                int x = e.Bounds.X + 4;
                if (Prefs.ColorChips)
                {
                    int h = Math.Max(8, e.Bounds.Height - 10);
                    var chip = new Rectangle(x, e.Bounds.Y + (e.Bounds.Height - h) / 2, h, h);
                    using (var b = new SolidBrush(Theme.Of(r.Cat))) e.Graphics.FillRectangle(b, chip);
                    x = chip.Right + 5;
                }
                var font = e.Item.Font ?? list.Font;
                var fore = sel ? SystemColors.HighlightText : e.Item.ForeColor;
                const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
                if (r.Marks == null)
                {
                    TextRenderer.DrawText(e.Graphics, e.Item.Text, font, new Rectangle(x, e.Bounds.Y, e.Bounds.Right - x, e.Bounds.Height), fore, flags | TextFormatFlags.EndEllipsis);
                    return;
                }
                // search row: the name with the matching letters in green, then the folder it lives in
                var name = System.IO.Path.GetFileName(r.Path.TrimEnd('\\'));
                if (string.IsNullOrEmpty(name)) name = r.Path;
                var clip = e.Graphics.Clip;
                e.Graphics.SetClip(e.Bounds);
                int i = 0;
                while (i < name.Length)
                {
                    bool hl = i < r.Marks.Length && r.Marks[i];
                    int j = i;
                    while (j < name.Length && (j < r.Marks.Length && r.Marks[j]) == hl) j++;
                    var run = name.Substring(i, j - i);
                    int rw = TextRenderer.MeasureText(e.Graphics, run, font, new Size(int.MaxValue, e.Bounds.Height), flags | TextFormatFlags.NoPadding).Width;
                    if (hl) using (var bg = new SolidBrush(Color.FromArgb(190, 240, 190))) e.Graphics.FillRectangle(bg, x, e.Bounds.Y + 2, rw, e.Bounds.Height - 4);
                    TextRenderer.DrawText(e.Graphics, run, font, new Rectangle(x, e.Bounds.Y, rw + 4, e.Bounds.Height), hl ? Color.FromArgb(0, 100, 0) : fore, flags | TextFormatFlags.NoPadding);
                    x += rw;
                    i = j;
                }
                if (r.IsDir) { TextRenderer.DrawText(e.Graphics, "\\", font, new Rectangle(x, e.Bounds.Y, 12, e.Bounds.Height), fore, flags | TextFormatFlags.NoPadding); x += TextRenderer.MeasureText("\\", font, Size.Empty, TextFormatFlags.NoPadding).Width; }
                var parent = System.IO.Path.GetDirectoryName(r.Path.TrimEnd('\\')) ?? "";
                if (x < e.Bounds.Right - 20)
                    TextRenderer.DrawText(e.Graphics, "   in " + parent, list.Font, new Rectangle(x, e.Bounds.Y, e.Bounds.Right - x, e.Bounds.Height),
                        sel ? SystemColors.HighlightText : Theme.Muted, flags | TextFormatFlags.EndEllipsis);
                e.Graphics.Clip = clip;
                return;
            }
            if (e.SubItem.Tag is Verdict v)
            {
                e.DrawBackground();
                if (e.Item.Selected) e.Graphics.FillRectangle(SystemBrushes.Highlight, e.Bounds);
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, list.Font, new Rectangle(e.Bounds.X + 3, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height), e.Item.Selected ? SystemColors.HighlightText : TrackDialog.ColorOf(v),
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                return;
            }
            if (e.ColumnIndex != 2 || !(e.SubItem.Tag is long permille)) { e.DrawDefault = true; return; }
            e.DrawBackground();
            if (e.Item.Selected) e.Graphics.FillRectangle(SystemBrushes.Highlight, e.Bounds);
            var rr = new Rectangle(e.Bounds.X + 4, e.Bounds.Y + 4, e.Bounds.Width - 50, e.Bounds.Height - 8);
            e.Graphics.FillRectangle(Brushes.Gainsboro, rr);
            var w = (int)(rr.Width * Math.Min(1000, permille) / 1000);
            var color = e.Item.ForeColor == Theme.Danger ? Theme.Danger : r != null && Prefs.ColorShareBars ? Theme.Of(r.Cat) : Theme.Bar;
            using (var b = new SolidBrush(color)) e.Graphics.FillRectangle(b, rr.X, rr.Y, w, rr.Height);
            TextRenderer.DrawText(e.Graphics, $"{permille / 10.0:0.0}%", list.Font,
                new Point(rr.Right + 4, e.Bounds.Y + 2), e.Item.Selected ? SystemColors.HighlightText : SystemColors.ControlText);
        }

        IEnumerable<SpaceItem> Selected() => _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag as SpaceItem).Where(r => r != null);

        void OpenSelected()
        {
            var r = Selected().FirstOrDefault();
            if (r == null) return;
            if (r.IsDir && r.Node != null && _viewFolders.Checked && !Searching) { _current = r.Node; Fill(); }
            else if (r.IsDir) OpenPath(r.Path);
            else Dialogs.ShowInExplorer(r.Path);
        }

        void GoUp() { if (Searching) LeaveSearch(); else if (_current?.Parent != null && _viewFolders.Checked) { _current = _current.Parent; Fill(); } }

        void Explore() { var r = Selected().FirstOrDefault(); if (r != null) Dialogs.ShowInExplorer(r.Path); else if (_current != null && !Searching) Dialogs.ShowInExplorer(_current.FullPath); }

        void DeleteSelected() => DeleteItems(Selected().ToList(), false);

        void FreeUpSelected()
        {
            var rows = Selected().Where(r => r.IsDir).ToList();
            if (rows.Count == 0 && _current != null && _viewFolders.Checked && !Searching && !Selected().Any())
                rows.Add(new SpaceItem { Path = _current.FullPath, Size = _current.Size, IsDir = true, Node = _current, Attr = _current.Attributes, Cat = _current.Cat, Risk = Guard.Classify(_current.FullPath) });
            if (rows.Count == 0) { Dialogs.Info(this, "Select one or more folders first. Their contents get deleted, the folders themselves stay."); return; }
            DeleteItems(rows, true);
        }

        /// <summary>
        /// Delete files/folders (or, with emptyOnly, everything inside folders) behind the busy window,
        /// then fix the scanned tree, the bar and the list. Used by Space and Inspector.
        /// </summary>
        public bool DeleteItems(List<SpaceItem> rows, bool emptyOnly)
        {
            if (rows.Count == 0) return false;
            foreach (var r in rows) r.Risk = Guard.Classify(r.Path);

            var blocked = rows.Where(r => !Guard.Allowed(r.Risk)).ToList();
            if (blocked.Count > 0)
            {
                var need = blocked.Any(b => b.Risk == Risk.Protected) ? "Sudo" : "Advanced";
                MessageBox.Show(this, $"{blocked.Count} selected item(s) are Windows or shared folders.\nSwitch to {need} mode to {(emptyOnly ? "empty" : "delete")} them.\n\n" +
                    string.Join("\n", blocked.Take(10).Select(b => b.Path)), "Locked", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            bool anyProtected = rows.Any(r => r.Risk == Risk.Protected);
            var verb = emptyOnly ? (AppState.UseRecycleBin ? "Empty into the Recycle Bin" : "Empty (folders stay, everything inside is deleted)") : null;
            int kept = rows.Count(r => Kept.Covers(r.Path) || Kept.Inside(r.Path));
            if (!Dialogs.ConfirmDelete(this, rows.Select(r => r.Path).ToList(), rows.Sum(r => r.Size), anyProtected, verb,
                    kept > 0 ? $"CAREFUL: you marked {kept} of these (or something inside) as important." : null)) return false;

            bool recycle = AppState.UseRecycleBin, force = AppState.IsSudo;
            var res = Busy.Run(this, emptyOnly ? "Freeing up folders…" : "Removing…", f =>
            {
                var r = new DeleteResult();
                for (int i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    f.Report(row.Path, (double)i / rows.Count);
                    if (!emptyOnly) { Deleter.DeletePath(row.Path, recycle, force, r); continue; }
                    List<string> inside;
                    try { inside = Directory.EnumerateFileSystemEntries(row.Path).ToList(); } catch { r.Failed.Add(row.Path); continue; }
                    for (int j = 0; j < inside.Count; j++)
                    {
                        f.Report(inside[j], (i + (double)j / Math.Max(1, inside.Count)) / rows.Count);
                        Deleter.DeletePath(inside[j], recycle, force, r);
                    }
                }
                f.Report("Updating sizes…");
                UpdateTree(rows, emptyOnly);
                return r;
            });
            if (res == null) { Fill(); UpdateBar(); return false; }

            var action = (emptyOnly ? "Emptied" : recycle ? "Recycled" : force ? "Force-deleted" : "Deleted");
            _selfChange = true;
            try { History.Add(action, res, rows.Select(r => $"{r.Path}  ({Fmt.Size(r.Size)})")); }
            finally { _selfChange = false; }
            Fill();
            UpdateBar();
            ShowTotals("after your last change");
            MessageBox.Show(this, res.Summary(), "Done", MessageBoxButtons.OK, res.Failed.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            return true;
        }

        /// <summary>Runs on the busy thread (the UI is locked meanwhile).</summary>
        void UpdateTree(List<SpaceItem> rows, bool emptyOnly)
        {
            if (_root == null) return;
            foreach (var row in rows)
            {
                bool gone = !File.Exists(row.Path) && !Directory.Exists(row.Path);
                var node = row.IsDir ? (row.Node ?? FindNode(row.Path)) : null;
                if (row.IsDir)
                {
                    if (node == null) continue;
                    if (gone && !emptyOnly)
                    {
                        var parent = node.Parent;
                        if (parent == null) continue;
                        parent.Children.Remove(node);
                        for (var n = parent; n != null; n = n.Parent) { n.Size -= node.Size; n.FileCount -= node.FileCount; }
                        if (IsUnder(_current, node)) _current = parent;
                    }
                    else Scanner.Rescan(node);
                }
                else if (gone)
                {
                    var owner = FindNode(System.IO.Path.GetDirectoryName(row.Path));
                    if (owner == null) continue;
                    if (Directory.Exists(owner.FullPath)) Scanner.RescanFiles(owner); // sizes, categories and the search index in one go
                }
            }
            lock (_topFiles)
                _topFiles.RemoveAll(t => rows.Any(r => t.Path.StartsWith(r.Path, StringComparison.OrdinalIgnoreCase)) && !File.Exists(t.Path));
            _catTotals = Categories.Totals(_root); _treeVersion++;
        }

        static bool IsUnder(DirNode n, DirNode ancestor)
        {
            for (; n != null; n = n.Parent) if (n == ancestor) return true;
            return false;
        }

        public void RefreshNow() => Refresh_();

        void ApplyPrefs()
        {
            _bar.Visible = Prefs.BarVisible;
            if (Prefs.BarPosition == BarPlace.Bottom) { _bar.Dock = DockStyle.Bottom; Controls.SetChildIndex(_bar, 1); }
            else { _bar.Dock = DockStyle.Top; Controls.SetChildIndex(_bar, Controls.Count - 2); }
            ApplyColumns(_list);
            UpdateBar();
            Fill();
        }

        /// <summary>"Remove it?" sits right after the size, where you look when deciding.</summary>
        internal static void AddVerdictColumn(ListView l) => l.Columns.Add("Remove it?", 290).DisplayIndex = 2;

        /// <summary>Mark things as important, or take the mark off again.</summary>
        internal static void ToggleKept(IEnumerable<SpaceItem> items)
        {
            var paths = items.Select(i => i.Path).ToList();
            if (paths.Count == 0) return;
            if (paths.All(Kept.Covers)) Kept.Unmark(paths); else Kept.Mark(paths);
        }

        /// <summary>Show/hide the columns after Size (Settings → Details).</summary>
        internal static void ApplyColumns(ListView l)
        {
            bool[] on = { true, true, Prefs.ColShare, Prefs.ColFiles, Prefs.ColKind, Prefs.ColNote, Prefs.ColVerdict };
            for (int i = 2; i < l.Columns.Count && i < on.Length; i++)
            {
                var c = l.Columns[i];
                if (c.Tag == null) c.Tag = c.Width;
                if (!on[i]) { if (c.Width > 0) c.Tag = c.Width; c.Width = 0; }
                else if (c.Width == 0) c.Width = (int)c.Tag;
            }
        }

        void TrackSelected()
        {
            var r = Selected().FirstOrDefault();
            if (r == null && _current != null && _viewFolders.Checked && !Searching)
                r = new SpaceItem { Path = _current.FullPath, IsDir = true, Size = _current.Size, Node = _current, Cat = _current.Cat };
            if (r == null) { Dialogs.Info(this, "Select a file or folder first."); return; }
            TrackItem(this, r);
        }

        /// <summary>"What is this, can I remove it?" for a file or folder.</summary>
        internal static void TrackItem(IWin32Window owner, SpaceItem r)
        {
            var cat = r.Node != null ? Explain.CatOf(r.Node) : r.Cat;
            TrackDialog.Open(owner, System.IO.Path.GetFileName(r.Path.TrimEnd('\\')),
                () => Explain.ForPath(r.Path, r.IsDir, cat, r.Size), () => Nav.OpenPath(r.Path));
        }

        /// <summary>
        /// Inspector's Refresh: rescan every folder in the list (and the folders holding listed files),
        /// then list the category again. Returns null if there is no scan.
        /// </summary>
        public List<SpaceItem> RecheckCategory(Cat c, List<SpaceItem> items)
        {
            if (_root == null) return null;
            var result = Busy.Run(this, "Refreshing " + Categories.Name(c), f =>
            {
                var nodes = items.Where(i => i.IsDir && i.Node != null).Select(i => i.Node).Distinct().ToList();
                var set = new HashSet<DirNode>(nodes);
                nodes = nodes.Where(n => { for (var p = n.Parent; p != null; p = p.Parent) if (set.Contains(p)) return false; return true; }).ToList();
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    f.Report(n.FullPath, (double)i / Math.Max(1, nodes.Count));
                    if (n.Parent != null && !n.Parent.Children.Contains(n)) continue; // already gone from the tree
                    if (!Directory.Exists(n.FullPath)) DropNode(n); else Scanner.Rescan(n);
                }
                f.Report("Checking single files…");
                foreach (var o in items.Where(i => !i.IsDir).Select(i => FindNode(System.IO.Path.GetDirectoryName(i.Path))).Where(n => n != null).Distinct().ToList())
                    if (Directory.Exists(o.FullPath)) Scanner.RescanFiles(o);
                _catTotals = Categories.Totals(_root); _treeVersion++;
                lock (_topFiles) _topFiles.RemoveAll(t => !File.Exists(t.Path));
                return Categories.Find(_root, c).Select(ci => new SpaceItem { Path = ci.Path, Size = ci.Size, IsDir = ci.IsDir, Node = ci.Node, Attr = ci.Attr, Cat = c }).ToList();
            });
            Fill();
            UpdateBar();
            return result;
        }

        int _treeVersion, _flatVersion = -1;
        DirNode[] _flat;

        /// <summary>The scanned tree (null before the first scan).</summary>
        public DirNode Root => _root;

        /// <summary>Every folder of the scan in one array, for searching. Rebuilt after any change to the tree.</summary>
        public DirNode[] Flat()
        {
            if (_root == null) return new DirNode[0];
            if (_flat != null && _flatVersion == _treeVersion) return _flat;
            var list = new List<DirNode>();
            var stack = new Stack<DirNode>();
            stack.Push(_root);
            while (stack.Count > 0) { var n = stack.Pop(); list.Add(n); foreach (var c in n.Children) stack.Push(c); }
            _flat = list.ToArray(); _flatVersion = _treeVersion;
            return _flat;
        }

        public long CategoryTotal(Cat c) => _catTotals == null ? 0 : _catTotals[(int)c];

        static void DropNode(DirNode n)
        {
            var parent = n.Parent;
            if (parent == null) return;
            parent.Children.Remove(n);
            for (var p = parent; p != null; p = p.Parent) { p.Size -= n.Size; p.FileCount -= n.FileCount; }
        }

        DirNode FindNode(string path)
        {
            if (_root == null || path == null) return null;
            var rootPath = _root.FullPath.TrimEnd('\\');
            path = path.TrimEnd('\\');
            if (!path.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase)) return null;
            if (path.Length > rootPath.Length && path[rootPath.Length] != '\\') return null;
            var n = _root;
            foreach (var part in path.Substring(rootPath.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                n = n.Children.FirstOrDefault(c => c.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
                if (n == null) return null;
            }
            return n;
        }
    }
}
