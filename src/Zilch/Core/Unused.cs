using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zilch.Core
{
    public enum UnusedKind { Game, Program, StoreApp, Folder, File }

    /// <summary>Something that sits on the disk and hasn't been opened for a long time.</summary>
    public sealed class UnusedItem
    {
        public UnusedKind Kind;
        public string Name, Path;
        public long Size;
        public DateTime? LastOpened;     // null = Windows has no record of it being opened
        public DateTime IdleSince;       // not opened since at least this date
        public Cat Cat;
        public Verdict Verdict;
        public string Why;
        public InstalledApp App;         // uninstall it with its own uninstaller
        public AppxApp Appx;
        public string SteamId;
        public bool Epic;
        public string MarkedKey;         // set for a bare "important" mark that no search result belongs to
        public string Key => MarkedKey ?? (Appx != null ? Explain.KeyOf(Appx) : Path);
        public bool IsDir => Kind != UnusedKind.File;
        public bool IsKept => Kept.Covers(Key);
    }

    /// <summary>
    /// Finds games, programs, Store apps, folders and big files nobody opened for months.
    /// Collect() reads the disk once; Suggest() then answers for any time span without reading it again.
    /// When in doubt it says nothing: a wrong "you never use this" is worse than a missed one.
    /// </summary>
    public sealed class UnusedFinder
    {
        sealed class Candidate
        {
            public UnusedKind Kind; public string Name, Folder; public long Size, Newest; public DateTime Installed;
            public DateTime? LastPlayed; public List<string> Exes = new List<string>();
            public InstalledApp App; public AppxApp Appx; public string SteamId; public bool Epic;
        }

        readonly List<Candidate> _programs = new List<Candidate>();
        readonly List<DirNode> _roots = new List<DirNode>();      // your folders and other drives
        readonly List<DirNode> _appData = new List<DirNode>();    // AppData and ProgramData
        readonly HashSet<string> _background = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // folders of services and startup programs
        readonly HashSet<string> _programFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Usage _usage;

        public DateTime HistoryStart => _usage.Since;

        // parts of other programs, not things you open
        static readonly Regex NotOpened = new Regex(@"redistributable|runtime|\bsdk\b|\bdrivers?\b|\.net\b|visual c\+\+|\bupdate[rs]?\b|\bservice\b|framework|firmware|chipset|anti-?cheat|vanguard|codec|language pack|windows kits|build tools|targeting pack|\bplugin\b|add-?in\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Store packages that do their job without being opened
        static readonly Regex StoreParts = new Regex(@"Extension|LanguageExperiencePack|Speech|Voice|Graphics|Audio|DTS|Dolby|Sandbox|ControlPanel|HAL", RegexOptions.Compiled);

        // ---------------- reading ----------------

        public static UnusedFinder Collect(Action<string, double> report, CancellationToken ct = default(CancellationToken))
        {
            var f = new UnusedFinder();
            report("Reading Windows' run history…", 0.02);
            f._usage = Usage.Reload();
            f.ReadBackground();
            report("Games and programs…", 0.05);
            f.ReadSteam(); f.ReadEpic(); f.ReadInstalled(); f.ReadStore();
            f.Measure(report, ct);
            f.ReadFolders(report, ct);
            return f;
        }

        /// <summary>For the self-tests: only these folders, no programs.</summary>
        public static UnusedFinder ForFolders(Usage usage, params string[] folders)
        {
            var f = new UnusedFinder { _usage = usage };
            foreach (var d in folders) f._roots.Add(new Scanner(CancellationToken.None, 1).Scan(d));
            return f;
        }

        void ReadBackground()
        {
            try
            {
                foreach (var s in Startup.Load(true, false))
                    if (s.Enabled && !string.IsNullOrEmpty(s.Exe) && Path.IsPathRooted(s.Exe)) _background.Add(Guard.Norm(Path.GetDirectoryName(s.Exe)));
            }
            catch { }
        }

        void Add(Candidate p)
        {
            if (string.IsNullOrEmpty(p.Folder) || !Directory.Exists(p.Folder)) return;
            p.Folder = Guard.Norm(p.Folder);
            if (p.Kind != UnusedKind.StoreApp && Guard.IsSharedContainer(p.Folder)) return;
            if (_programFolders.Add(p.Folder)) _programs.Add(p);
        }

        void ReadSteam()
        {
            foreach (var lib in Explain.SteamLibraries())
            {
                var apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var file in Directory.GetFiles(apps, "appmanifest_*.acf"))
                    try
                    {
                        var text = File.ReadAllText(file);
                        string V(string key) => Regex.Match(text, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                        var id = V("appid"); var name = V("name");
                        if (id == "228980" || name.Length == 0 || V("installdir").Length == 0) continue; // 228980 = shared redistributables
                        long.TryParse(V("LastPlayed"), out var played);
                        var p = new Candidate
                        {
                            Kind = UnusedKind.Game, Name = name, Folder = Path.Combine(apps, "common", V("installdir")), SteamId = id,
                            Installed = File.GetCreationTime(file),
                            LastPlayed = played > 0 ? DateTimeOffset.FromUnixTimeSeconds(played).LocalDateTime : (DateTime?)null,
                        };
                        Add(p);
                    }
                    catch { }
            }
        }

        void ReadEpic()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir, "*.item"))
                try
                {
                    var text = File.ReadAllText(file);
                    string V(string key) => Regex.Unescape(Regex.Match(text, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"").Groups[1].Value);
                    Add(new Candidate { Kind = UnusedKind.Game, Name = V("DisplayName"), Folder = V("InstallLocation"), Epic = true, Installed = File.GetCreationTime(file) });
                }
                catch { }
        }

        void ReadInstalled()
        {
            foreach (var a in InstalledApps.Load().OrderBy(a => a.SystemComponent).ThenByDescending(a => a.EstimatedBytes))
            {
                if (a.SystemComponent || a.KeyName.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) || NotOpened.IsMatch(a.Name)) continue;
                var folder = InstalledApps.GuessFolder(a);
                if (folder == null) continue;
                DateTime.TryParseExact(a.InstallDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var installed);
                if (installed == DateTime.MinValue) try { installed = Directory.GetCreationTime(folder); } catch { }
                Add(new Candidate { Kind = Categories.ForPath(folder) == Cat.Games ? UnusedKind.Game : UnusedKind.Program, Name = a.Name, Folder = folder, App = a, Installed = installed });
            }
        }

        void ReadStore()
        {
            foreach (var a in Debloat.LoadAppx())
            {
                if (a.Category == AppxCategory.System || a.IsFramework || a.NonRemovable || a.UsedBy.Count > 0 || NotOpened.IsMatch(a.Name) || StoreParts.IsMatch(a.Name)) continue;
                if (Explain.Summarize(a).v == Verdict.Keep || string.IsNullOrEmpty(a.InstallLocation)) continue;
                DateTime at = DateTime.MinValue;
                try { at = Directory.GetCreationTime(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", a.FamilyName)); } catch { }
                Add(new Candidate { Kind = UnusedKind.StoreApp, Name = a.Friendly, Folder = a.InstallLocation, Appx = a, Installed = at });
            }
        }

        void Measure(Action<string, double> report, CancellationToken ct)
        {
            int done = 0;
            Parallel.ForEach(_programs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, p =>
            {
                if (ct.IsCancellationRequested) return;
                var n = new Scanner(ct, 1).Scan(p.Folder);
                p.Size = n.Size; p.Newest = n.Newest;
                var stack = new Stack<DirNode>(); stack.Push(n);
                while (stack.Count > 0)
                {
                    var d = stack.Pop();
                    if (d.HasProgram && d.FileNames != null) p.Exes.AddRange(d.FileNames.Split('\0').Where(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)));
                    foreach (var c in d.Children) stack.Push(c);
                }
                if (p.Appx != null) p.Size += Scanner.SizeOf(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", p.Appx.FamilyName ?? "-"), ct);
                report(p.Name, 0.1 + 0.4 * Interlocked.Increment(ref done) / _programs.Count);
            });
        }

        void ReadFolders(Action<string, double> report, CancellationToken ct)
        {
            string Sf(Environment.SpecialFolder x) => Guard.Norm(Environment.GetFolderPath(x));
            var profile = Sf(Environment.SpecialFolder.UserProfile);
            var sys = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            var jobs = new List<KeyValuePair<string, bool>>(); // path, is app data
            void Job(string p, bool data) { if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && !InCloud(p) && !jobs.Any(j => j.Key.Equals(p, StringComparison.OrdinalIgnoreCase))) jobs.Add(new KeyValuePair<string, bool>(p, data)); }

            foreach (var d in SafeDirs(profile)) if (!Path.GetFileName(d).Equals("AppData", StringComparison.OrdinalIgnoreCase)) Job(Guard.Norm(d), false);
            foreach (var s in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic })
                if (!(Sf(s) + "\\").StartsWith(profile + "\\", StringComparison.OrdinalIgnoreCase)) Job(Sf(s), false);
            foreach (var d in SafeDirs(sys)) if (Guard.Classify(d) == Risk.Normal) Job(Guard.Norm(d), false);
            foreach (var d in DriveInfo.GetDrives())
                try { if (d.IsReady && d.DriveType == DriveType.Fixed && !d.Name.Equals(sys, StringComparison.OrdinalIgnoreCase)) Job(d.Name, false); } catch { }
            Job(Sf(Environment.SpecialFolder.LocalApplicationData), true);
            Job(Sf(Environment.SpecialFolder.ApplicationData), true);
            Job(Path.Combine(profile, @"AppData\LocalLow"), true);
            Job(Sf(Environment.SpecialFolder.CommonApplicationData), true);

            int done = 0;
            Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, j =>
            {
                if (ct.IsCancellationRequested) return;
                var n = new Scanner(ct, 1) { KeepNames = false }.Scan(j.Key);
                lock (_roots) (j.Value ? _appData : _roots).Add(n);
                report(j.Key, 0.5 + 0.5 * Interlocked.Increment(ref done) / jobs.Count);
            });
        }

        static IEnumerable<string> SafeDirs(string p)
        {
            try { return Directory.GetDirectories(p).Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0).ToList(); } catch { return new string[0]; }
        }

        static bool InCloud(string p) =>
            new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable)
                .Any(r => !string.IsNullOrEmpty(r) && (p.TrimEnd('\\') + "\\").StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

        // ---------------- deciding ----------------

        public List<UnusedItem> Suggest(DateTime cutoff, long minBytes)
        {
            var result = new List<UnusedItem>();
            foreach (var p in _programs) { var i = Judge(p, cutoff, minBytes); if (i != null) result.Add(i); }

            var active = new HashSet<string>(_usage.ProgramFoldersSince(cutoff).Where(d => !IsShelf(d)).Select(ProgramRoot), StringComparer.OrdinalIgnoreCase);
            active.UnionWith(_background);
            foreach (var r in _roots)
            {
                // a root is a place (Downloads, D:\), but a folder like C:\OldTool can be the unused thing itself
                bool place = r.Parent == null && (Guard.Classify(r.FullPath) != Risk.Normal || Guard.Norm(r.FullPath).Length <= 3);
                Walk(r, 0, place, cutoff, minBytes, active, result);
            }
            foreach (var r in _appData)
                foreach (var c in r.Children)
                {
                    if (Guard.Classify(c.FullPath) != Risk.Normal) continue;
                    if (c.Name.Equals("Programs", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Explain.OwnerOf(Guard.Norm(c.FullPath)).Orphan) Walk(c, 9, false, cutoff, minBytes, active, result);
                }
            return result.GroupBy(i => i.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderByDescending(i => i.Size).ToList();
        }

        UnusedItem Judge(Candidate p, DateTime cutoff, long minBytes)
        {
            if (p.Size < minBytes || p.Installed >= cutoff) return null;                        // small, or new here
            if (Contains(p.Folder, _background)) return null;                                    // works in the background without being opened
            var last = Later(_usage.Last(p.Folder, true, out _), p.LastPlayed);
            foreach (var e in p.Exes) if (!Generic.Contains(e)) last = Later(last, _usage.LastExe(e));
            if (p.SteamId != null) last = Later(last, _usage.LastSteam(p.SteamId));
            if (p.Appx != null) last = Later(last, _usage.LastStoreApp(p.Appx.FamilyName));
            if (last >= cutoff) return null;

            var since = last ?? (p.Installed > _usage.Since ? p.Installed : _usage.Since);
            if (since >= cutoff) return null;                                                    // the history doesn't reach back far enough to say
            if (last == null && OnPath(p.Folder)) return null;                                   // a command-line tool; those leave no record
            bool fresh = p.Newest > 0 && DateTime.FromFileTime(p.Newest) >= cutoff;
            if (last == null && fresh && p.SteamId == null && p.Appx == null) return null;       // no record, but something still writes there
            var data = last == null || p.SteamId != null ? null : DataTouched(p.Name, cutoff);

            var i = new UnusedItem
            {
                Kind = p.Kind, Name = p.Name, Path = p.Folder, Size = p.Size, LastOpened = last, IdleSince = since, App = p.App, Appx = p.Appx, SteamId = p.SteamId, Epic = p.Epic,
                Cat = p.Kind == UnusedKind.Game ? Cat.Games : Cat.Programs,
            };
            var span = Explain.Span(Explain.Months(since));
            var verb = p.Kind == UnusedKind.Game ? "played" : "opened";
            var again = p.SteamId != null || p.Epic ? "you can download it again from your library" : p.Appx != null ? "the Store has it if you want it back" : "you can install it again later";
            if (i.IsKept) { i.Verdict = Verdict.Keep; i.Why = "You marked it important."; }
            else if (last == null) { i.Verdict = Verdict.YourCall; i.Why = $"No sign of it being {verb} in the last {span}. Programs that other apps start don't always leave one."; }
            else if (data != null) { i.Verdict = Verdict.YourCall; i.Why = $"Not {verb} for {span}, but its data folder changed on {data:yyyy-MM-dd}, so something may still use it."; }
            else { i.Verdict = Verdict.Remove; i.Why = $"Not {verb} for {span}; {again}."; }
            return i;
        }

        void Walk(DirNode n, int depth, bool place, DateTime cutoff, long minBytes, HashSet<string> active, List<UnusedItem> result)
        {
            if (n.Size < minBytes || n.Cat == Cat.Windows || n.Cat == Cat.RecycleBin || n.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) return;
            var path = Guard.Norm(n.FullPath);
            if (InCloud(path) || active.Contains(path) || _programFolders.Contains(path)) return;

            if (!place && Guard.Classify(path) == Risk.Normal && (n.Newest == 0 || DateTime.FromFileTime(n.Newest) < cutoff) && !Kept.Inside(path) &&
                !Contains(path, active) && !Contains(path, _programFolders))
            {
                var opened = _usage.Last(path, true, out _);
                if (opened == null || opened < cutoff) { result.Add(Item(path, true, Explain.CatOf(n), n.Size, n.Newest, opened)); return; }
            }
            // go deeper only through plain folders: half of a program or a project is never "unused"
            var withProgram = n.Children.Where(c => HoldsProgram(c, 3)).ToList();
            bool isProgram = withProgram.Any(c => IsProgramPart(c.Name)) || (n.HasProgram && (n.HasDll || withProgram.Count == 0 || n.Children.Any(c => IsProgramPart(c.Name))));
            if (depth > 6 || (!place && (isProgram || n.IsProject || Path.GetFileName(path).StartsWith(".")))) return;
            foreach (var c in n.Children)
            {
                int before = result.Count;
                Walk(c, depth + 1, false, cutoff, minBytes, active, result);
                // C:\Games\{SomeGame, somegame-data}: say so when a folder without a program lies between programs
                if (!place && withProgram.Count > 0 && !withProgram.Contains(c) && result.Count == before + 1 && result[before].Path.Equals(Guard.Norm(c.FullPath), StringComparison.OrdinalIgnoreCase) && result[before].Verdict != Verdict.Keep)
                { result[before].Verdict = Verdict.YourCall; result[before].Why += " There is no program in it: check that it isn't data for something next to it."; }
            }
            if (n.OwnFilesSize < minBytes) return;
            foreach (var f in Scanner.ListFiles(path))
            {
                if (f.Size < minBytes || f.Hidden || DateTime.FromFileTime(f.Newest) >= cutoff || Guard.Classify(f.Path) != Risk.Normal) continue;
                var opened = _usage.Last(f.Path, false, out _);
                if (opened == null || opened < cutoff) result.Add(Item(f.Path, false, Categories.ForFile(Path.GetFileName(f.Path), n.Cat), f.Size, f.Newest, opened));
            }
        }

        /// <summary>
        /// Folders that sit next to a program's .exe. Without one (and without a .dll) a folder with an .exe in it
        /// is a shelf holding other things, like a games folder with a loose installer.
        /// </summary>
        static bool IsProgramPart(string name) => BinFolders.Contains(name) || ProgramParts.Contains(name) || name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase);
        static readonly HashSet<string> ProgramParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Engine", "Content", "data", "lib", "resources", "locales", "plugins", "assets", "share", "config" };

        static UnusedItem Item(string path, bool isDir, Cat cat, long size, long newest, DateTime? opened)
        {
            var d = Explain.Decide(path, isDir, cat, Guard.Classify(path), newest);
            var since = Later(opened, newest > 0 ? DateTime.FromFileTime(newest) : (DateTime?)null) ?? DateTime.MinValue;
            // a game nobody's launcher knows about: it is just this folder
            if (isDir && cat == Cat.Games && opened != null && d.V == Verdict.YourCall)
                return new UnusedItem
                {
                    Kind = UnusedKind.Game, Name = Path.GetFileName(path), Path = path, Size = size, Cat = cat, LastOpened = opened, IdleSince = opened.Value, Verdict = Verdict.Remove,
                    Why = $"Not played for {Explain.Span(Explain.Months(opened.Value))}. No launcher knows it: deleting the folder removes it, so keep its installer if you want it back.",
                };
            return new UnusedItem
            {
                Kind = isDir ? (cat == Cat.Games ? UnusedKind.Game : UnusedKind.Folder) : UnusedKind.File, Name = Path.GetFileName(path), Path = path, Size = size, Cat = cat, LastOpened = opened, IdleSince = since,
                Verdict = d.V, Why = (since > DateTime.MinValue ? $"Not touched for {Explain.Span(Explain.Months(since))}; " : "") + d.Short + ".",
            };
        }

        static DateTime? Later(DateTime? a, DateTime? b) => a == null ? b : b == null || a > b ? a : b;

        /// <summary>Is one of these folders this folder, or inside it?</summary>
        static bool Contains(string folder, IEnumerable<string> others) =>
            others.Any(o => (o + "\\").StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

        static bool OnPath(string folder) =>
            Contains(folder, (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(x => x.Trim().Length > 3).Select(x => x.Trim().TrimEnd('\\')));

        static bool HoldsProgram(DirNode n, int depth) => n.HasProgram || (depth > 0 && n.Children.Any(c => HoldsProgram(c, depth - 1)));

        // names too many programs share to prove anything
        static readonly HashSet<string> Generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "setup.exe", "install.exe", "installer.exe", "uninstall.exe", "unins000.exe", "launcher.exe", "update.exe", "updater.exe", "helper.exe", "crashpad_handler.exe", "UnityCrashHandler64.exe", "python.exe", "node.exe", "java.exe", "javaw.exe", "7z.exe", "ffmpeg.exe", "git.exe" };

        static readonly HashSet<string> BinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "bin", "binaries", "win64", "win32", "x64", "x86", "win_x64", "release", "retail", "system", "app", "dist", "build", "current" };

        /// <summary>A place with loose programs in it (Downloads, a games folder), not one program: running one says nothing about the rest.</summary>
        static bool IsShelf(string dir)
        {
            if (Guard.Classify(dir) != Risk.Normal) return true;
            try
            {
                if (Directory.EnumerateFiles(dir, "*.dll").Any()) return false;
                var subs = Directory.GetDirectories(dir);
                return !subs.Any(d => IsProgramPart(Path.GetFileName(d))) && subs.Any(d => HoldsExe(d, 3));
            }
            catch { return false; }
        }

        static bool HoldsExe(string dir, int depth)
        {
            try { return Directory.EnumerateFiles(dir, "*.exe").Any() || (depth > 0 && Directory.EnumerateDirectories(dir).Any(d => HoldsExe(d, depth - 1))); } catch { return false; }
        }

        /// <summary>D:\Game\Binaries\Win64 -> D:\Game: the folder that is the whole program.</summary>
        static string ProgramRoot(string dir)
        {
            for (int i = 0; i < 6 && dir != null; i++)
            {
                var parent = Path.GetDirectoryName(dir);
                if (parent == null || parent.Length <= 3 || Guard.Classify(parent) != Risk.Normal) break;
                bool up = BinFolders.Contains(Path.GetFileName(dir));
                if (!up)
                    try
                    {
                        up = Directory.EnumerateFiles(parent, "*.dll").Any() ||
                             (Directory.EnumerateFiles(parent, "*.exe").Any() && Directory.EnumerateDirectories(parent).Any(d => IsProgramPart(Path.GetFileName(d))));
                    }
                    catch { }
                if (!up) break;
                dir = parent;
            }
            return Guard.Norm(dir);
        }

        /// <summary>Did a program write to its own AppData folder after a date? Then it ran, however it was started.</summary>
        static DateTime? DataTouched(string name, DateTime cutoff)
        {
            var clean = Regex.Replace(name, @"[^\p{L}]+", "");
            foreach (var root in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.MyDocuments })
                foreach (var d in SafeDirs(Environment.GetFolderPath(root)))
                {
                    var leaf = Regex.Replace(Path.GetFileName(d), @"[^\p{L}]+", "");
                    if (leaf.Length < 4 || !clean.StartsWith(leaf, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var t = new DirectoryInfo(d).EnumerateFileSystemInfos().Take(500).Select(x => x.LastWriteTime).DefaultIfEmpty(DateTime.MinValue).Max();
                        if (t >= cutoff && t < DateTime.Now.AddDays(1)) return t;
                    }
                    catch { }
                }
            return null;
        }
    }
}
