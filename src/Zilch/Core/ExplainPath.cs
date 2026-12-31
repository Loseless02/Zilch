using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zilch.Core
{
    /// <summary>Files and folders: what is it, whose is it, and should it go? One set of rules for Track, the lists and the Unused tab.</summary>
    public static partial class Explain
    {
        static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";

        static readonly Dictionary<Cat, string> CatWhat = new Dictionary<Cat, string>
        {
            [Cat.Cache] = "Cache or temporary data. Programs rebuild it on their own when they need it again.",
            [Cat.Windows] = "Part of Windows itself.",
            [Cat.Programs] = "Installed program files.",
            [Cat.Games] = "Game files.",
            [Cat.AppData] = "Settings and data a program keeps for you (AppData / ProgramData).",
            [Cat.Dev] = "Developer tool data: downloaded packages, SDKs, build output.",
            [Cat.Video] = "Video file(s).", [Cat.Picture] = "Picture(s).", [Cat.Audio] = "Music or audio.", [Cat.Document] = "Document(s).",
            [Cat.Archive] = "Archive or installer. Very often a leftover download.",
            [Cat.DiskImage] = "Disk image or virtual machine disk (WSL, Docker, Hyper-V, VirtualBox, an ISO...).",
            [Cat.RecycleBin] = "Deleted files waiting in the Recycle Bin.",
            [Cat.Unknown] = "Zilch can't tell what kind of data this is from its name or type.",
        };

        /// <summary>Well-known names, with the real consequences. Only things we are sure about.</summary>
        sealed class Place { public string Name, What, Short, After, Back; public Verdict V; }

        static readonly Dictionary<string, Place> Places = new[]
        {
            new Place { Name = ".git", V = Verdict.Keep, Short = "a project's whole history", What = "The complete history of a Git project: every commit and branch.", After = "The files stay, but all history, branches and unpushed work are gone.", Back = "Only by cloning again, and only what was pushed." },
            new Place { Name = "Package Cache", V = Verdict.Keep, Short = "needed to repair and uninstall programs", What = "Installers Windows keeps so programs like Visual Studio, .NET and Visual C++ can be repaired, updated or uninstalled.", After = "Those programs can no longer be repaired or cleanly uninstalled.", Back = "Download each installer again by hand." },
            new Place { Name = "LocalCache", V = Verdict.YourCall, Short = "a Store app's settings and data, despite the name", What = "Data of a Windows Store app. Despite its name it often holds settings, logins and history, not just cache.", After = "The app may start as if new: signed out, settings and history gone.", Back = "Not possible, unless the app syncs its data." },
            new Place { Name = "node_modules", V = Verdict.Remove, Short = "packages, 'npm install' brings them back", What = "Packages downloaded for a JavaScript project.", After = "The project doesn't run until the packages are installed again.", Back = "Run 'npm install' (or pnpm / yarn) in the project." },
            new Place { Name = ".venv", V = Verdict.YourCall, Short = "a Python project's packages", What = "Packages installed for one Python project.", After = "The project doesn't run until the environment is made again.", Back = "Recreate it with 'pip install' if the project has a requirements file. Without one, note the packages first." },
            new Place { Name = "venv", V = Verdict.YourCall, Short = "a Python project's packages", What = "Packages installed for one Python project.", After = "The project doesn't run until the environment is made again.", Back = "Recreate it with 'pip install' if the project has a requirements file. Without one, note the packages first." },
            new Place { Name = "npm-cache", V = Verdict.Remove, Short = "npm's download cache", What = "Packages npm keeps so it doesn't download them twice.", After = "The next 'npm install' downloads them again and takes longer.", Back = "Fills up by itself." },
new Place { Name = "go-build", V = Verdict.Remove, Short = "Go's build cache", What = "Compiled pieces the Go language keeps so builds are faster.", After = "The next Go build takes longer.", Back = "Comes back with the next build." },
            new Place { Name = "electron", V = Verdict.Remove, Short = "Electron's download cache", What = "Electron versions downloaded to build desktop apps.", After = "The next build of an Electron app downloads it again.", Back = "Comes back with the next build." },
            new Place { Name = "electron-builder", V = Verdict.Remove, Short = "electron-builder's download cache", What = "Tools downloaded to package Electron apps.", After = "The next packaging run downloads them again.", Back = "Comes back with the next build." },
            new Place { Name = "node-gyp", V = Verdict.Remove, Short = "node-gyp's download cache", What = "Node.js headers downloaded to build native packages.", After = "The next native build downloads them again.", Back = "Comes back with the next build." },
            new Place { Name = "ms-playwright", V = Verdict.Remove, Short = "test browsers, one command brings them back", What = "Browsers downloaded for Playwright tests.", After = "Playwright tests don't run until the browsers are downloaded again.", Back = "Run 'npx playwright install'." },
            new Place { Name = "DXCache", V = Verdict.Remove, Short = "shader cache, games rebuild it", What = "Shaders your NVIDIA graphics driver compiled for games.", After = "Games may stutter or load slower the first time you start them.", Back = "Games rebuild it while you play." },
            new Place { Name = "D3DSCache", V = Verdict.Remove, Short = "shader cache, games rebuild it", What = "Shaders DirectX compiled for games and apps.", After = "Games may stutter or load slower the first time you start them.", Back = "Games rebuild it while you play." },
            new Place { Name = "CrashDumps", V = Verdict.Remove, Short = "crash reports nobody reads", What = "Memory snapshots of programs that crashed.", After = "Nothing changes. Only a developer looking into a crash would miss them.", Back = "Not needed." },
            new Place { Name = ".vscode", V = Verdict.YourCall, Short = "your VS Code extensions", What = "The extensions installed in Visual Studio Code.", After = "All extensions are gone.", Back = "Settings Sync, or install them again one by one." },
            new Place { Name = ".ollama", V = Verdict.YourCall, Short = "downloaded AI models", What = "AI models downloaded for Ollama.", After = "The models stop working.", Back = "'ollama pull' downloads them again (gigabytes each)." },
            new Place { Name = ".rustup", V = Verdict.YourCall, Short = "the installed Rust compiler", What = "Installed Rust compilers.", After = "Rust stops working.", Back = "Run rustup again." },
            new Place { Name = "anaconda3", V = Verdict.YourCall, Short = "an installed Python", What = "Anaconda: a Python installation with all its environments.", After = "Python projects using it stop working.", Back = "Install Anaconda again and rebuild the environments." },
            new Place { Name = "miniconda3", V = Verdict.YourCall, Short = "an installed Python", What = "Miniconda: a Python installation with all its environments.", After = "Python projects using it stop working.", Back = "Install Miniconda again and rebuild the environments." },
            new Place { Name = "Arduino15", V = Verdict.YourCall, Short = "Arduino board packages", What = "Board packages and compilers for the Arduino IDE.", After = "You can't upload to those boards until they are installed again.", Back = "Arduino IDE > Boards Manager." },
            new Place { Name = ".platformio", V = Verdict.YourCall, Short = "PlatformIO board packages", What = "Compilers and board packages of PlatformIO.", After = "The next build downloads them again.", Back = "Comes back with the next build." },
            new Place { Name = ".android", V = Verdict.YourCall, Short = "Android emulators and keys", What = "Android emulators and the debug signing key.", After = "Emulators and everything saved in them are gone.", Back = "Create the emulators again in Android Studio." },
            new Place { Name = ".gradle", V = Verdict.Remove, Short = "Gradle downloads, come back with a build", What = "Libraries and Gradle versions downloaded for Java/Android builds.", After = "The next build downloads them again and takes longer.", Back = "Comes back with the next build." },
            new Place { Name = ".m2", V = Verdict.YourCall, Short = "Maven libraries", What = "Libraries downloaded for Java builds.", After = "The next build downloads them again.", Back = "Comes back with the next build, except libraries you built yourself." },
            new Place { Name = ".nuget", V = Verdict.Remove, Short = ".NET packages, come back with a build", What = "Packages downloaded for .NET projects.", After = "The next build downloads them again.", Back = "Comes back with the next build." },
            new Place { Name = ".minecraft", V = Verdict.Keep, Short = "your Minecraft worlds are in here", What = "Minecraft Java Edition, including your worlds, screenshots and mods.", After = "Single-player worlds are gone for good.", Back = "Only from your own backup. Copy the 'saves' folder first." },
            new Place { Name = "hiberfil.sys", V = Verdict.YourCall, Short = "hibernation; turn it off in Junk", What = "Where Windows saves memory when it hibernates or uses fast startup.", After = "Deleting the file doesn't work: turn hibernation off in the Junk tab. Windows then starts a little slower.", Back = "'powercfg /h on' brings it back." },
            new Place { Name = "pagefile.sys", V = Verdict.Keep, Short = "extra memory for Windows", What = "Extra memory Windows uses when RAM is full.", After = "Programs can crash when memory runs out.", Back = "Windows makes it again after a restart." },
            new Place { Name = "swapfile.sys", V = Verdict.Keep, Short = "extra memory for Store apps", What = "Extra memory for Windows Store apps.", After = "Nothing gained: it is small and Windows makes it again.", Back = "Windows makes it again after a restart." },
            new Place { Name = "Windows.old", V = Verdict.YourCall, Short = "your previous Windows; clean it in Junk", What = "The previous Windows version, kept after a big update.", After = "You can't go back to the previous version anymore.", Back = "Not possible. Windows removes it by itself after about 10 days." },
        }.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

        static readonly HashSet<string> SharedAppData = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft", "Packages", "Temp", "Programs", "Publishers", "Comms", "ConnectedDevicesPlatform", "D3DSCache", "CrashDumps",
            "PeerDistRepub", "VirtualStore", "Package Cache", "Application Data", "History", "Microsoft_Corporation", "IsolatedStorage",
        };

        // ---------------- owner ----------------

        /// <summary>Which program a path belongs to.</summary>
        public sealed class Owner { public string Name; public bool Installed, InstallDir, Orphan; }

        /// <summary>Installed programs and their folders, read once and reused for a couple of minutes.</summary>
        sealed class AppIndex
        {
            public List<InstalledApp> Apps = new List<InstalledApp>();
            public List<KeyValuePair<string, InstalledApp>> Folders = new List<KeyValuePair<string, InstalledApp>>();
            public List<string> ProgramNames = new List<string>(); // folders of programs that never registered themselves (portable, Steam, some installers)
            public Dictionary<string, Owner> BySegment = new Dictionary<string, Owner>(StringComparer.OrdinalIgnoreCase);
            public DateTime At;
        }
        static AppIndex _index;
        static readonly object IndexLock = new object();

        static bool _renewing;

        /// <summary>Building it takes seconds, and lists ask for it while drawing: an old one is used until the new one is ready.</summary>
        static AppIndex Index()
        {
            lock (IndexLock)
            {
                if (_index == null) return _index = Build();
                if ((DateTime.Now - _index.At).TotalMinutes > 2 && !_renewing)
                {
                    _renewing = true;
                    Task.Run(() => { try { var fresh = Build(); lock (IndexLock) _index = fresh; } finally { _renewing = false; } });
                }
                return _index;
            }
        }

        static AppIndex Build()
        {
            var ix = new AppIndex { At = DateTime.Now };
            try { ix.Apps = InstalledApps.Load(); } catch { }
            foreach (var a in ix.Apps)
            {
                var d = InstalledApps.GuessFolder(a);
                if (d != null && !Guard.IsSharedContainer(d)) ix.Folders.Add(new KeyValuePair<string, InstalledApp>(Guard.Norm(d) + "\\", a));
            }
            foreach (var root in new[] { Env("ProgramFiles"), Env("ProgramFiles(x86)"), Path.Combine(Env("LOCALAPPDATA") ?? "", "Programs") }.Concat(SteamLibraries().Select(l => Path.Combine(l, @"steamapps\common"))))
                try { ix.ProgramNames.AddRange(Directory.GetDirectories(root).Select(Path.GetFileName)); } catch { }
            foreach (var exe in Usage.Current.Programs)
                if (File.Exists(exe)) { ix.ProgramNames.Add(Path.GetFileNameWithoutExtension(exe)); ix.ProgramNames.Add(Path.GetFileName(Path.GetDirectoryName(exe))); }
            return ix;
        }

        static string Env(string n) => Environment.GetEnvironmentVariable(n);

        /// <summary>Steam's own folder and every library folder on other drives.</summary>
        public static List<string> SteamLibraries()
        {
            var libs = new List<string>();
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (!(k?.GetValue("SteamPath") is string steam)) return libs;
                    libs.Add(Path.GetFullPath(steam));
                    foreach (Match m in Regex.Matches(File.ReadAllText(Path.Combine(steam, @"steamapps\libraryfolders.vdf")), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                }
            }
            catch { }
            return libs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Call after an uninstall so the next verdict knows about it.</summary>
        public static void ForgetApps() { lock (IndexLock) if (_index != null) _index.At = DateTime.MinValue; }

        /// <summary>Do the slow part now, off the UI thread.</summary>
        public static void WarmUp() { try { Index(); } catch (Exception ex) { Crash.Log(ex, "Explain"); } }

        public static Owner OwnerOf(string path)
        {
            if ((path + "\\").StartsWith(Win, StringComparison.OrdinalIgnoreCase)) return new Owner { Name = "Windows" };
            var ix = Index();
            var slashed = path + "\\";
            foreach (var f in ix.Folders)
                if (slashed.StartsWith(f.Key, StringComparison.OrdinalIgnoreCase))
                    return new Owner { Name = Named(f.Value), Installed = true, InstallDir = true };

            var seg = DataSegment(path, out bool packages);
            if (seg == null) return new Owner();
            if (packages) return new Owner { Name = "Windows Store app " + seg.Split('_')[0], Installed = true };
            if (SharedAppData.Contains(seg)) return new Owner { Name = "Shared by Windows and many programs" };
            lock (ix.BySegment) if (ix.BySegment.TryGetValue(seg, out var known)) return known;

            var o = new Owner { Installed = true };
            var hits = ix.Apps.Where(a => NameMatch(a.Name, seg) || NameMatch(a.Publisher, seg)).ToList();
            var pub = hits.Where(a => !string.IsNullOrEmpty(a.Publisher)).GroupBy(a => a.Publisher, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (hits.Count > 1 && pub != null && pub.Count() > 1) o.Name = $"{pub.Key} ({pub.Count()} of its programs are installed, e.g. {pub.First().Name})";
            else if (hits.Count > 0) o.Name = Named(hits[0]);
            else if (ix.ProgramNames.FirstOrDefault(n => NameMatch(n, seg)) is string found) o.Name = found;
            else o = new Owner { Name = $"\"{seg}\", which doesn't match any installed program", Orphan = true };
            lock (ix.BySegment) ix.BySegment[seg] = o;
            return o;
        }

        static string Named(InstalledApp a) => a.Name + (string.IsNullOrEmpty(a.Publisher) ? "" : $" ({a.Publisher})");

        // ---------------- the rules ----------------

        /// <summary>After = what happens if it goes, Back = how it comes back.</summary>
        public struct Decision { public Verdict V; public string Short, Long, What, After, Back; }

        /// <summary>
        /// Remove, keep or your call, and why. Fast: only looks at the path, its kind and the installed programs,
        /// so the lists can ask it for every row. newest = date of the newest file inside, if known (FILETIME).
        /// </summary>
        public static Decision Decide(string path, bool isDir, Cat cat, Risk risk, long newest = 0)
        {
            path = Guard.Norm(path);
            var leaf = Path.GetFileName(path);
            Decision D(Verdict v, string s, string l, string after = null, string back = null, string what = null) =>
                new Decision { V = v, Short = s, Long = l, What = what, After = after, Back = back };

            if (Kept.Covers(path))
                return D(Verdict.Keep, "you marked it important", "You marked this as important, so Zilch never suggests removing it. You can still delete it yourself.");
            if (path.IndexOf(@"\.git\", StringComparison.OrdinalIgnoreCase) >= 0)
                return D(Verdict.Keep, "part of a project's history", "It belongs to a Git project's history. Deleting parts of it breaks the project's history.", "The Git project is damaged.", "Only by cloning it again.");
            // "electron" in AppData is a download cache; "electron" among your own folders is your project
            if (leaf.Length > 0 && Places.TryGetValue(leaf, out var pl) && (pl.V != Verdict.Remove || (risk != Risk.Protected && InProgramArea(path))))
                return D(pl.V, pl.Short, Sentence(pl.Short) + " " + (pl.V == Verdict.Keep ? pl.After : pl.Back), pl.After, pl.Back, pl.What);
            if (risk == Risk.Protected)
                return D(Verdict.Keep, "Windows or your profile needs it", "Windows or your user profile needs it. Deleting it can break Windows or lose your data.",
                         "Windows, programs or your account can stop working.", "Often only by repairing or reinstalling Windows.");

            var o = OwnerOf(path);
            bool temp = leaf.Equals("Temp", StringComparison.OrdinalIgnoreCase);
            if (cat == Cat.RecycleBin) return D(Verdict.Remove, "you already deleted it", "You already threw this away. Emptying the Recycle Bin frees the space.", "It's gone for good.", "Not possible after this.");
            if (cat == Cat.Cache && (risk != Risk.Caution || temp))
            {
                if (o.Name != null || InProgramArea(path))
                    return D(Verdict.Remove, "cache, rebuilds itself", "Safe to empty. It rebuilds by itself; the program may be a little slower the first time.",
                             "The program starts or loads a little slower once.", "Comes back by itself.");
                return D(Verdict.YourCall, "named like a cache, but in your own folder", "It is named like a cache, but it sits in one of your own folders. Look inside before you delete it.",
                         "Whatever is inside is gone.", "Only if the program that made it creates it again.");
            }
            if (o.InstallDir)
                return D(Verdict.Keep, $"installed program: uninstall it instead", $"Don't delete the files of an installed program: it breaks it and leaves traces. Uninstall {o.Name} in the Apps tab instead.",
                         "The program breaks, but Windows still lists it as installed.", "Install the program again.");
            if (risk == Risk.Caution)
                return D(Verdict.Keep, "shared folder: clean inside it, not the folder", "Shared by many programs, or a whole personal folder. Delete what's inside selectively, not the folder.",
                         "Several programs, or all your files in it, are affected at once.", "Only from a backup.");
            if (o.Orphan && newest > 0 && DateTime.FromFileTime(newest) > DateTime.Now.AddDays(-60))
                return D(Verdict.YourCall, "no installed program claims it, but it is in use", "No installed program matches it, yet something wrote to it in the last two months: a portable app or a tool you still use.",
                         "Whatever uses it starts as if new.", "Not possible.");
            if (o.Orphan && (cat == Cat.AppData || cat == Cat.Programs || cat == Cat.Unknown))
                return D(Verdict.Remove, "leftover, its program is not installed", "Probably left behind by a program you uninstalled (or a portable app). If nothing you use is called that, remove it.",
                         "Nothing, if the program is really gone. Old settings and saved games in it are gone too.", "Not possible.");
            if (o.Installed && !o.InstallDir && cat != Cat.Games)
                return D(Verdict.YourCall, "data of an installed program", "Deleting it resets that program: settings, logins, saved data. To get rid of the program for good, uninstall it in the Apps tab.",
                         "The program starts as if new: settings, logins and saved data are gone.", "Not possible, unless the program syncs its data.");
            switch (cat)
            {
                case Cat.Games when !Regex.IsMatch(path, @"\\(steamapps|Epic Games|XboxGames|Riot Games|GOG Galaxy|EA Games|Ubisoft Game Launcher)(\\|$)", RegexOptions.IgnoreCase):
                    return D(Verdict.YourCall, "game no launcher knows about", "No launcher knows this game, so deleting the folder removes it completely.",
                             "The game no longer starts. Saves are usually in Documents or AppData and stay, but some games keep them in this folder.", "Only from its installer or your own copy.");
                case Cat.Games:
                    return D(Verdict.YourCall, "game: uninstall it from its launcher", "If you don't play it anymore, uninstall it from its launcher (Steam, Epic, Xbox) so the launcher knows.",
                             "The game no longer starts. Saves kept in this folder are gone too.", "Download it again from its launcher.");
                case Cat.Programs:
                    return D(Verdict.YourCall, "program files nothing claims", "Looks like a program, but no installed program claims this folder. It may be portable or a leftover.", "That program no longer starts.", "Download or install it again.");
                case Cat.Windows: return D(Verdict.Keep, "part of Windows", "Part of Windows. Use the Junk tab for what can safely go.", "Windows may misbehave.", "Repair Windows.");
                case Cat.Dev:
                    return D(Verdict.YourCall, "developer files, tools download them again", "Safe to delete if you're not working on those projects right now. The tools download it again when needed.",
                             "Projects using it don't build until it is downloaded again.", "Comes back with the next build or install.");
                case Cat.Archive:
                    return D(Verdict.YourCall, "download, fine to delete once installed", "Usually safe to delete if you already installed or unpacked it.", "Installed programs keep working: they don't need their installer.", "Download it again.");
                case Cat.DiskImage:
                    return D(Verdict.YourCall, "virtual disk: remove it in its own app", "If it belongs to WSL, Docker or a VM, remove the distro/VM with its own tool instead of deleting the file.",
                             "Everything inside the virtual disk is gone.", "Not possible, except an ISO you can download again.");
                case Cat.Video: case Cat.Picture: case Cat.Audio: case Cat.Document:
                    return D(Verdict.YourCall, "your own files", "Your own files. Only you know if you still need them.", "They are gone for good, unless you have a copy.", "Only from your own backup, or the Recycle Bin if you turned it on in Zilch.");
                default:
                    return D(Verdict.YourCall, "unknown, look inside first", "Zilch doesn't know enough about it to say. Check the reasons above.", "Unknown.", "Only from a backup.");
            }
        }

        static string Sentence(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1) + ".";

        /// <summary>Places where programs, not people, put files.</summary>
        static bool InProgramArea(string path) =>
            Regex.IsMatch(path, @"\\(AppData|ProgramData|Program Files|Program Files \(x86\)|steamapps|node_modules|__pycache__|\.[^\\]+)(\\|$)", RegexOptions.IgnoreCase);

        /// <summary>
        /// A folder is judged by what's inside only when it is almost all one kind. "Almost all cache" is not a cache
        /// though: the rest may be saved games or settings. Tool folders (.fly) full of .exe files are not downloads.
        /// </summary>
        public static Cat CatOf(DirNode n)
        {
            var (dom, share) = Categories.Dominant(n);
            if (share < 0.9 || (dom == Cat.Cache && n.Cat != Cat.Cache)) return n.Cat;
            return dom == Cat.Archive && Path.GetFileName(n.Name).StartsWith(".") ? Cat.Dev : dom;
        }

        // ---------------- Track ----------------

        /// <summary>The full story of one file or folder. Takes a second or two (it looks inside folders).</summary>
        public static Explanation ForPath(string path, bool isDir, Cat cat, long size)
        {
            path = Guard.Norm(path);
            var e = new Explanation { Title = Path.GetFileName(path.TrimEnd('\\')), Path = path };
            if (string.IsNullOrEmpty(e.Title)) e.Title = path;
            var risk = Guard.Classify(path);
            var o = OwnerOf(path);

            // look inside, at most a few seconds
            DirNode inside = null; Scanner sc = null; var partial = false; var changed = DateTime.MinValue;
            if (isDir)
                using (var cts = new CancellationTokenSource(4000))
                {
                    sc = new Scanner(cts.Token, 3);
                    inside = sc.Scan(path);
                    partial = cts.IsCancellationRequested;
                    if (inside.Newest > 0) changed = DateTime.FromFileTime(inside.Newest);
                }
            else try { changed = File.GetLastWriteTime(path); } catch { }

            var d = Decide(path, isDir, cat, risk, inside?.Newest ?? 0);
            e.Verdict = d.V; e.Conclusion = d.Long;

            e.Add("What it is", (isDir ? "Folder. " : "File. ") + (d.What ?? CatWhat[cat]));
            string product = null;
            if (!isDir)
                try
                {
                    var v = FileVersionInfo.GetVersionInfo(path);
                    product = v.ProductName?.Trim();
                    e.Add("File says", string.Join(", ", new[] { v.FileDescription, v.ProductName, v.CompanyName }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct()));
                }
                catch { }
            if (o.Name != null) e.Add("Belongs to", o.Name + (o.Installed && !o.InstallDir && cat != Cat.Cache ? " (installed)" : ""));

            if (inside != null)
            {
                var t = Categories.Totals(inside);
                e.Add("Inside", (partial ? "At least " : "") + $"{inside.FileCount:N0} files: " + string.Join(", ",
                    Enumerable.Range(0, Categories.N).Where(i => t[i] > 0).OrderByDescending(i => t[i]).Take(4).Select(i => $"{Categories.Names[i]} {Fmt.Size(t[i])}")));
                e.Add("Biggest inside", string.Join("\n", sc.TopFiles().Where(f => f.Size > 0).Take(3).Select(f => $"{Fmt.Size(f.Size)}  {f.Path.Substring(path.TrimEnd('\\').Length + 1)}")));
            }

            var running = RunningFrom(isDir ? path : null, isDir ? null : path);
            e.Add("Doing right now", running.Count > 0 ? "In use by " + string.Join(", ", running.Distinct().Take(6)) : "Nothing running from here.");
            var opened = Usage.Current.Last(path, isDir, out var how);
            e.Add("Last opened", opened.HasValue ? Ago(opened.Value) + (how == "running now" ? ", running" : "") : $"No record. Windows' history on this PC starts {Usage.Current.Since:yyyy-MM-dd}.");
            if (changed != DateTime.MinValue) e.Add("Last changed", Ago(changed));
            e.Add("Size", Fmt.Size(size));

            // reasons on both sides
            var idle = Months(Later(opened, changed));
            if (Kept.Covers(path)) e.Against("You marked it as important.");
            if (d.V == Verdict.Remove) e.For(Sentence(d.Short));
            if (d.V == Verdict.Keep) e.Against(Sentence(d.Short));
            if (running.Count > 0) e.Against($"It is in use right now by {running[0]}.");
            else if (opened == null && changed != DateTime.MinValue && idle >= 6) e.For($"Nothing in it changed for {Span(idle)}, and Windows has no record of it being opened.");
            else if (opened != null && idle >= 6) e.For($"Not opened or changed for {Span(idle)}.");
            else if (changed != DateTime.MinValue && idle < 1) e.Against(opened > changed ? "It was opened in the last month." : "Something in it changed in the last month, so a program or you still use it.");
            if (size >= 1L << 30) e.For($"It takes a lot of space: {Fmt.Size(size)}.");
            else if (size < 10L << 20) e.Against("It is small, so deleting it gains almost nothing.");
            if (o.InstallDir) e.Against("It belongs to an installed program.");
            if (InCloud(path)) e.Against("It is in your OneDrive folder: deleting it here deletes it in the cloud and on your other devices too.");
            if (inside != null)
            {
                var t = Categories.Totals(inside);
                long own = t[(int)Cat.Document] + t[(int)Cat.Picture] + t[(int)Cat.Video] + t[(int)Cat.Audio];
                if (own > 1 << 20 && cat != Cat.Cache && cat != Cat.Programs && cat != Cat.Games && cat != Cat.Windows)
                    e.Against($"It holds {Fmt.Size(own)} of documents, pictures, videos or music that may be yours.");
                if (File.Exists(Path.Combine(path, ".git", "config"))) e.Reasons.Add(GitReason(path));
            }
            else
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".zip" || ext == ".rar" || ext == ".7z")
                    if (Directory.Exists(Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path)))) e.For("A folder with the same name is next to it, so it is probably already unpacked.");
                if (ext == ".crdownload" || ext == ".part") e.For("An unfinished download.");
                if (cat == Cat.Archive && !string.IsNullOrEmpty(product) && product.Length >= 4 && Index().Apps.FirstOrDefault(a => a.Name.IndexOf(product, StringComparison.OrdinalIgnoreCase) >= 0) is InstalledApp ia)
                    e.For($"{ia.Name} is already installed, so its installer is no longer needed.");
            }

            e.Add("If you delete it", d.After);
            e.Add("Getting it back", d.Back);
            if (running.Count > 0 && e.Verdict != Verdict.Keep) e.Conclusion += " Close " + running[0] + " first.";
            return e;
        }

        static KeyValuePair<bool, string> GitReason(string path)
        {
            bool remote = false;
            try { remote = File.ReadAllText(Path.Combine(path, ".git", "config")).Contains("[remote "); } catch { }
            return remote ? new KeyValuePair<bool, string>(true, "It is a Git project with an online copy: what you pushed can be cloned again. Work you didn't push can't.")
                          : new KeyValuePair<bool, string>(false, "It is a Git project without an online copy: this is the only one.");
        }

        static bool InCloud(string path) =>
            new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable)
                .Any(r => !string.IsNullOrEmpty(r) && (path + "\\").StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

        static DateTime Later(DateTime? a, DateTime b) => a.HasValue && a.Value > b ? a.Value : b;
        public static int Months(DateTime t) => t == DateTime.MinValue ? 0 : Math.Max(0, (int)((DateTime.Now - t).TotalDays / 30.4));
        public static string Span(int months) => months < 24 ? $"{months} month{(months == 1 ? "" : "s")}" : $"{months / 12} years";

        /// <summary>The first folder name after AppData\Local|Roaming|LocalLow or ProgramData.</summary>
        static string DataSegment(string path, out bool packages)
        {
            packages = false;
            var parts = path.Split('\\');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                bool appData = parts[i].Equals("AppData", StringComparison.OrdinalIgnoreCase) && i + 2 < parts.Length;
                if (appData)
                {
                    var seg = parts[i + 2];
                    if (seg.Equals("Packages", StringComparison.OrdinalIgnoreCase) && i + 3 < parts.Length) { packages = true; return parts[i + 3]; }
                    if (seg.Equals("Programs", StringComparison.OrdinalIgnoreCase) && i + 3 < parts.Length) return parts[i + 3];
                    return seg;
                }
                if (i == 0 && parts.Length > 2 && parts[1].Equals("ProgramData", StringComparison.OrdinalIgnoreCase)) return parts[2];
            }
            return null;
        }

        static bool NameMatch(string name, string seg)
        {
            if (string.IsNullOrWhiteSpace(name) || seg.Length < 3) return false;
            string Bare(string x) => x.Replace(" ", "").Replace("_", "").Replace("-", "");
            var n = Bare(name); var s = Bare(seg);
            if (n.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            var first = name.Split(' ', ',', '.')[0];
            return first.Length >= 4 && s.IndexOf(first, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Names of running processes whose exe is inside the folder (or is the file).</summary>
        public static List<string> RunningFrom(string folder, string file)
        {
            var list = new List<string>();
            folder = folder == null ? null : folder.TrimEnd('\\') + "\\";
            try
            {
                foreach (var p in Process.GetProcesses())
                    using (p)
                    {
                        if (p.Id <= 4) continue;
                        var img = ProcSampler.ImagePath(p.Id);
                        if (img == null) continue;
                        if ((folder != null && img.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) ||
                            (file != null && img.Equals(file, StringComparison.OrdinalIgnoreCase)))
                            list.Add(Path.GetFileName(img));
                    }
            }
            catch { }
            return list;
        }

        static string Ago(DateTime t)
        {
            var d = DateTime.Now - t;
            string rel = d.TotalMinutes < 2 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} minutes ago" :
                         d.TotalDays < 1 ? $"{(int)d.TotalHours} hours ago" : d.TotalDays < 62 ? $"{(int)d.TotalDays} days ago" : $"{Months(t)} months ago";
            return $"{t:yyyy-MM-dd HH:mm} ({rel})";
        }
    }
}
