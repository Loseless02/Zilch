using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;
using Zilch.Core;

// Self-tests for Zilch's core. Everything that gets deleted here is a dummy
// "ZilchTest*" file, folder or registry key this program created itself.
// Run:  dotnet run --project tests/Zilch.Tests          (add --scan-c for a timed full C: scan)
internal static class Program
{
    static int _pass, _fail;

    static void Check(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
        Console.Write(ok ? "  PASS " : "  FAIL ");
        Console.ResetColor();
        Console.WriteLine(what);
    }

    static void Section(string s) { Console.WriteLine(); Console.WriteLine("== " + s); }

    static int Main(string[] args)
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "ZilchTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(sandbox);
        // Zilch's own files (history, wiped counter, settings) go into the sandbox, never your real ones
        Environment.SetEnvironmentVariable("ZILCH_HOME", Path.Combine(sandbox, "home"));
        // fake a 200% screen for the window tests (read once, before any window code runs)
        Environment.SetEnvironmentVariable("ZILCH_TEXT_SCALE", "2");
        try
        {
            Check(History.Folder.StartsWith(sandbox), "history, counter and settings go to the test sandbox");
            GuardTests(sandbox);
            ScannerTests(sandbox);
            CategoryTests(sandbox);
            SearchTests(sandbox);
            VerdictTests(sandbox);
            UnusedTests(sandbox);
            DeleterTests(sandbox);
            LeftoverTests(sandbox);
            ReadOnlyTests(args.Contains("--scan-c"));
            ProcessTests();
            StartupTests();
            PowerShellTests();
            HistoryTests();
            ScalingTests();
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine("CRASH: " + ex);
        }
        finally
        {
            var cleanup = new DeleteResult();
            Deleter.DeletePath(sandbox, false, false, cleanup);
            Check(!Directory.Exists(sandbox), "test sandbox cleaned up");
        }
        Console.WriteLine();
        Console.WriteLine($"{_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------
    static void GuardTests(string sandbox)
    {
        Section("Guard: what may be deleted");
        string Sf(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var win = Sf(Environment.SpecialFolder.Windows);
        Check(Guard.Classify(Path.GetPathRoot(win)) == Risk.Protected, "drive root is protected");
        Check(Guard.Classify(win) == Risk.Protected, @"C:\Windows is protected");
        Check(Guard.Classify(Path.Combine(win, @"System32\drivers\etc\hosts")) == Risk.Protected, "files under System32 are protected");
        Check(Guard.Classify(Sf(Environment.SpecialFolder.UserProfile)) == Risk.Protected, "your user folder is protected");
        Check(Guard.Classify(Environment.GetEnvironmentVariable("ProgramFiles")) == Risk.Protected, "Program Files itself is protected");
        Check(Guard.Classify(Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles"), "SomeApp")) == Risk.Caution, "a Program Files app folder needs Advanced");
        Check(Guard.Classify(Path.Combine(Sf(Environment.SpecialFolder.LocalApplicationData), "Microsoft")) == Risk.Caution, @"AppData\Local\Microsoft is shared (Caution)");
        Check(Guard.IsSharedContainer(Path.Combine(Sf(Environment.SpecialFolder.ApplicationData), "Microsoft")), @"AppData\Roaming\Microsoft never counts as one app's leftover");
        Check(Guard.Classify(Path.Combine(sandbox, "x.txt")) == Risk.Normal, "a temp file is normal");

        AppState.Mode = Mode.Simple;
        Check(!Guard.Allowed(Risk.Caution) && !Guard.Allowed(Risk.Protected), "Simple: Caution and Protected locked");
        AppState.Mode = Mode.Advanced;
        Check(Guard.Allowed(Risk.Caution) && !Guard.Allowed(Risk.Protected), "Advanced: Caution allowed, Protected locked");
        AppState.Mode = Mode.Sudo;
        Check(Guard.Allowed(Risk.Protected), "Sudo: everything allowed");
        AppState.Mode = Mode.Simple;
    }

    // ------------------------------------------------------------------
    static void ScannerTests(string sandbox)
    {
        Section("Scanner: sizes are right");
        var root = Path.Combine(sandbox, "scan");
        Directory.CreateDirectory(Path.Combine(root, @"a\b"));
        Directory.CreateDirectory(Path.Combine(root, "c"));
        File.WriteAllBytes(Path.Combine(root, "top.bin"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(root, @"a\one.bin"), new byte[2000]);
        File.WriteAllBytes(Path.Combine(root, @"a\b\big.bin"), new byte[50000]);
        File.WriteAllBytes(Path.Combine(root, @"c\small.bin"), new byte[10]);
        var hidden = Path.Combine(root, @"c\hidden.bin");
        File.WriteAllBytes(hidden, new byte[90]);
        File.SetAttributes(hidden, FileAttributes.Hidden);
        // a junction back to "a" must not be counted twice
        RunQuiet("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "loop")}\" \"{Path.Combine(root, "a")}\"");

        var s = new Scanner(default);
        var n = s.Scan(root);
        Check(n.Size == 53100, $"total = 53100 bytes (got {n.Size})");
        Check(n.FileCount == 5, $"5 files (got {n.FileCount})");
        Check(n.Children.All(c => c.Name != "loop"), "junction skipped");
        var a = n.Children.First(c => c.Name == "a");
        Check(a.Size == 52000, $"folder a = 52000 (got {a.Size})");
        var top = s.TopFiles();
        Check(top.Count == 5 && top[0].Path.EndsWith("big.bin"), "biggest file first");
        Check(top.Any(f => f.Path.EndsWith("hidden.bin") && f.Hidden), "hidden file seen and flagged");
        Check(Scanner.SizeOf(root) == 53100, "SizeOf matches");
    }

    // ------------------------------------------------------------------
    static void CategoryTests(string sandbox)
    {
        Section("Categories: the colored disk bar");
        string Sf(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var win = Sf(Environment.SpecialFolder.Windows);
        var pf = Environment.GetEnvironmentVariable("ProgramFiles");
        var pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        var local = Sf(Environment.SpecialFolder.LocalApplicationData);
        var home = Sf(Environment.SpecialFolder.UserProfile);
        Check(Categories.ForPath(win) == Cat.Windows && Categories.ForPath(Path.Combine(win, "System32")) == Cat.Windows, @"C:\Windows = Windows");
        Check(Categories.ForPath(pf) == Cat.Programs, "Program Files = Programs");
        Check(Categories.ForPath(pf86 + @"\Steam\steamapps\common\SomeGame") == Cat.Games, "steamapps inside Program Files = Games");
        Check(Categories.ForPath(pf86 + @"\Steam\steamapps\shadercache") == Cat.Cache, "Steam shader cache = Caches");
        Check(Categories.ForPath(local + @"\NVIDIA\DXCache") == Cat.Cache, "NVIDIA DXCache = Caches");
        Check(Categories.ForPath(local + @"\Discord") == Cat.AppData, "AppData app folder = App data");
        Check(Categories.ForPath(local + @"\Programs\SomeApp") == Cat.Programs, @"AppData\Local\Programs = Programs");
        Check(Categories.ForPath(home + @"\code\site\node_modules") == Cat.Dev, "node_modules = Developer");
        Check(Categories.ForPath(@"D:\$Recycle.Bin\S-1-5-21") == Cat.RecycleBin, "$Recycle.Bin = Recycle Bin");
        Check(Categories.ForPath(home + @"\Videos") == Cat.Unknown, "user folders sort by file type");
        Check(Categories.ForFile("clip.MP4", Cat.Unknown) == Cat.Video && Categories.ForFile("x.mkv", Cat.AppData) == Cat.Video, "videos by extension");
        Check(Categories.ForFile("setup.exe", Cat.Unknown) == Cat.Archive && Categories.ForFile("app.exe", Cat.AppData) == Cat.AppData, "installers vs app files");
        Check(Categories.ForFile("pagefile.sys", Cat.Unknown) == Cat.Windows, "pagefile.sys = Windows");
        Check(Categories.ForFile("README", Cat.Unknown) == Cat.Unknown, "no extension = Unknown");
        Check(Categories.ForFile("intro.mp4", Cat.Games) == Cat.Games, "a game's own videos stay Games");

        var n = new DirNode { Name = "x", Cat = Cat.Unknown, OwnFilesSize = 105, OwnCats = new[] { (byte)Cat.Video, (byte)Cat.Unknown }, OwnCatBytes = new long[] { 100, 5 } };
        var t = Categories.Totals(n);
        Check(t[(int)Cat.Video] == 100 && t[(int)Cat.Unknown] == 5, "totals per category");
        Categories.RemoveFile(n, "gone.mp4", 100);
        Check(Categories.Totals(n)[(int)Cat.Video] == 0, "deleted file leaves its category");

        // the sandbox lives in %TEMP%, so all of it is "Caches & temp"
        var root = Path.Combine(sandbox, "scan");
        var s = new Scanner(default);
        var tree = s.Scan(root);
        var tt = Categories.Totals(tree);
        Check(tree.Cat == Cat.Cache && tt[(int)Cat.Cache] == tree.Size, $"everything under Temp counts as Caches ({Fmt.Size(tt[(int)Cat.Cache])})");
        var found = Categories.Find(tree, Cat.Cache);
        Check(found.Sum(f => f.Size) == tree.Size, $"Inspector list adds up to the category total ({found.Count} items)");

        // delete a file, rescan its folder: sizes above it follow
        File.Delete(Path.Combine(root, @"a\b\big.bin"));
        var a = tree.Children.First(c => c.Name == "a");
        Scanner.Rescan(a);
        Check(a.Size == 2000 && tree.Size == 3100 && tree.FileCount == 4, $"rescan fixes parent sizes (root {tree.Size}, files {tree.FileCount})");
        File.Delete(Path.Combine(root, "top.bin"));
        Scanner.RescanFiles(tree);
        Check(tree.Size == 2100 && tree.FileCount == 3 && tree.OwnFilesSize == 0, $"files-only rescan (root {tree.Size}, files {tree.FileCount})");

        Section("Track: what is this, can I remove it?");
        var ex = Explain.ForPath(Path.Combine(root, "c"), true, Cat.Cache, 100);
        Check(ex.Verdict == Verdict.Remove, "a cache folder: you can remove it (" + ex.Conclusion + ")");
        var sys = Explain.ForPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32"), true, Cat.Windows, 1);
        Check(sys.Verdict == Verdict.Keep && sys.Facts.Any(f => f.Value == "Windows"), "System32: keep, belongs to Windows");
        var self = Explain.ForPath(Process.GetCurrentProcess().MainModule.FileName, false, Cat.Unknown, 1);
        Check(self.Facts.Any(f => f.Key == "Doing right now" && f.Value.Contains("Zilch.Tests")), "sees that a file is running");
        foreach (var fct in ex.Facts) Console.WriteLine($"       {fct.Key}: {fct.Value}");

        Section("Settings filters");
        Zilch.UI.Prefs.Show = Zilch.UI.ShowKind.FoldersOnly; Zilch.UI.Prefs.MinBytes = 1000;
        Check(Zilch.UI.Prefs.Pass(true, 5000) && !Zilch.UI.Prefs.Pass(false, 5000) && !Zilch.UI.Prefs.Pass(true, 10), "folders only, at least 1000 bytes");
        Zilch.UI.Prefs.Show = Zilch.UI.ShowKind.All; Zilch.UI.Prefs.MinBytes = 0;
        Check(Zilch.UI.Prefs.Pass(false, 0), "no filter passes everything");
    }

    // ------------------------------------------------------------------
    static void SearchTests(string sandbox)
    {
        Section("Inspector search (whole disk, exact and relatives)");
        var root = Path.Combine(sandbox, "search");
        Directory.CreateDirectory(Path.Combine(root, @"Microsoft Office\root"));
        Directory.CreateDirectory(Path.Combine(root, "Photos"));
        File.WriteAllBytes(Path.Combine(root, @"Microsoft Office\root\WINWORD.EXE"), new byte[300]);
        File.WriteAllBytes(Path.Combine(root, @"Photos\holiday.jpg"), new byte[200]);
        File.WriteAllBytes(Path.Combine(root, "notes.txt"), new byte[10]);
        var tree = new Scanner(default).Scan(root);
        var nodes = new List<DirNode>();
        var st = new Stack<DirNode>(); st.Push(tree);
        while (st.Count > 0) { var n = st.Pop(); nodes.Add(n); foreach (var c in n.Children) st.Push(c); }
        var arr = nodes.ToArray();
        List<SearchHit> S(string q, bool rel) => Search.Run(arr, q, rel, default);

        var fice = S("fice", false);
        Check(fice.Count == 1 && fice[0].IsDir && fice[0].Name == "Microsoft Office", "\"fice\" finds the Microsoft Office folder");
        Check(S("winword", false).Any(h => !h.IsDir && h.Name == "WINWORD.EXE" && h.Size == 300), "file names are searchable, any case, with sizes");
        Check(S("mivcrosoft", false).Count == 0, "a typo finds nothing when relatives are off");
        var rel = S("mivcrosoft", true);
        Check(rel.Count == 1 && rel[0].Name == "Microsoft Office" && rel[0].Distance == 1, "relatives on: \"mivcrosoft\" finds Microsoft (1 typo)");
        Check(S("holyday", true).Any(h => h.Name == "holiday.jpg"), "relatives on: \"holyday\" finds holiday.jpg");
        Check(S("xyzzyq", true).Count == 0, "nonsense finds nothing even with relatives");

        var m = Search.Marks("Microsoft Office", "fice", false);
        Check(string.Concat(m.Select(b => b ? '1' : '0')) == "0000000000001111", "highlight marks exactly the matching letters");
        var mf = Search.Marks("Microsoft Office", "mivcrosoft", true);
        Check(mf.Take(9).All(b => b) && mf.Skip(9).All(b => !b), "near match highlights the letters that line up");

        File.Delete(Path.Combine(root, "notes.txt"));
        Scanner.RescanFiles(tree);
        Check(Search.Run(new[] { tree }, "notes", false, default).Count == 0, "deleted file drops out of the search");
    }
    // ------------------------------------------------------------------
    static void VerdictTests(string sandbox)
    {
        Section("Remove it? The rules behind every verdict");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), data = Environment.GetEnvironmentVariable("ProgramData"), home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Verdict V(string p) => Explain.Decide(p, true, Categories.ForPath(p), Guard.Classify(p)).V;
        Check(V(local + @"\NVIDIA\DXCache") == Verdict.Remove, "shader cache: remove");
        Check(V(home + @"\code\site\node_modules") == Verdict.Remove, "node_modules: remove");
        Check(V(data + @"\Package Cache") == Verdict.Keep, "Package Cache is not a cache: keep (repairs and uninstalls need it)");
        Check(Categories.ForPath(local + @"\Packages\Some.App_1234\LocalCache") == Cat.AppData && V(local + @"\Packages\Some.App_1234\LocalCache") == Verdict.YourCall, "a Store app's LocalCache holds its data: your call");
        Check(V(home + @"\code\site\.git") == Verdict.Keep && V(home + @"\code\site\.git\objects") == Verdict.Keep, ".git and everything in it: keep");
        Check(V(home + @"\code\electron") != Verdict.Remove && V(local + @"\electron") == Verdict.Remove, "'electron' is a cache in AppData, but your own folder elsewhere");
        Check(InstalledApps.SteamUninstallLink("440\" --x") == "steam://uninstall/440", "a Steam link only ever holds the game's number");
        Check(V(home + @"\code\site\src\cache") == Verdict.YourCall, "a folder of yours that is only named 'cache': your call");
        Check(V(local + @"\QxvNobodysToolkit") == Verdict.Remove, "AppData of a program that isn't installed: remove");
        Check(Explain.Decide(local + @"\QxvNobodysToolkit", true, Cat.AppData, Risk.Normal, DateTime.Now.AddDays(-3).ToFileTime()).V == Verdict.YourCall, "...unless something wrote to it days ago: your call");
        Check(V(Environment.GetFolderPath(Environment.SpecialFolder.System)) == Verdict.Keep, "System32: keep");
        Check(V(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)) == Verdict.Keep, "the whole Documents folder: keep");

        var keep = Path.Combine(sandbox, "keep"); Directory.CreateDirectory(Path.Combine(keep, "in", "side"));
        Kept.Mark(new[] { Path.Combine(keep, "in") });
        Check(Kept.Covers(Path.Combine(keep, "in", "side")) && !Kept.Covers(keep) && Kept.Inside(keep), "marking a folder important covers what's inside it, not the folder above");
        Check(!Kept.Covers(Path.Combine(keep, "inner")), "a folder whose name starts the same isn't covered");
        Check(V(Path.Combine(keep, "in", "side")) == Verdict.Keep, "important things are never suggested");
        Check(File.ReadAllText(Path.Combine(History.Folder, "kept.txt")).Contains(@"keep\in"), "the mark is saved");
        Kept.Unmark(new[] { Path.Combine(keep, "in") });
        Check(!Kept.Covers(Path.Combine(keep, "in")), "and can be taken off again");

        var git = Path.Combine(sandbox, "proj"); Directory.CreateDirectory(Path.Combine(git, ".git"));
        File.WriteAllText(Path.Combine(git, ".git", "config"), "[core]");
        Check(Explain.ForPath(git, true, Cat.Unknown, 1).Reasons.Any(r => !r.Key && r.Value.Contains("without an online copy")), "a Git project without a remote: warns that this is the only copy");
        File.WriteAllText(Path.Combine(git, ".git", "config"), "[remote \"origin\"]");
        Check(Explain.ForPath(git, true, Cat.Unknown, 1).Reasons.Any(r => r.Key && r.Value.Contains("cloned again")), "with a remote: says it can be cloned again");
        var zip = Path.Combine(sandbox, "pack.zip"); File.WriteAllBytes(zip, new byte[10]); Directory.CreateDirectory(Path.Combine(sandbox, "pack"));
        Check(Explain.ForPath(zip, false, Cat.Archive, 10).Reasons.Any(r => r.Key && r.Value.Contains("already unpacked")), "a zip with its unpacked folder next to it: says so");
    }

    // ------------------------------------------------------------------
    static void UnusedTests(string sandbox)
    {
        Section("Unused: finds the old, leaves the used alone");
        var root = Path.Combine(sandbox, "shelf");
        var old = DateTime.Now.AddMonths(-14);
        void Make(string rel, int kb, DateTime when)
        {
            var f = Path.Combine(root, rel); Directory.CreateDirectory(Path.GetDirectoryName(f));
            File.WriteAllBytes(f, new byte[kb * 1024]); File.SetCreationTime(f, when); File.SetLastWriteTime(f, when);
        }
        Make(@"OldGame\game.exe", 10, old); Make(@"OldGame\big.pak", 900, old);
        Make(@"UsedGame\game.exe", 10, old); Make(@"UsedGame\assets\big.pak", 900, old); Make(@"UsedGame\save.dat", 1, DateTime.Now);
        Make(@"Project\package.json", 1, DateTime.Now); Make(@"Project\art\old.psd", 900, old);
        Make(@"Copied\film.mkv", 900, old); File.SetCreationTime(Path.Combine(root, @"Copied\film.mkv"), DateTime.Now); // old file, copied here today
        Make(@"Mixed\old.iso", 900, old); Make(@"Mixed\new.txt", 1, DateTime.Now);
        Make("setup.exe", 5, DateTime.Now); // a loose installer must not make the whole shelf "one program"
        Make(@"Tiny\t.bin", 5, old);
        List<string> Names(int months, long min) => UnusedFinder.ForFolders(new Usage(), root).Suggest(DateTime.Now.AddMonths(-months), min).Select(i => i.Path.Substring(root.Length + 1)).OrderBy(x => x).ToList();
        var got = Names(6, 500 * 1024);
        Check(got.Contains("OldGame"), "a game folder untouched for 14 months is found");
        Check(got.Contains(@"Mixed\old.iso") && !got.Contains("Mixed"), "an old big file between new ones is found alone");
        Check(!got.Any(g => g.StartsWith("UsedGame")), "a game with a fresh save is left alone, old parts of it too");
        Check(!got.Any(g => g.StartsWith("Project")), "old files inside a project you work on are left alone");
        Check(!got.Any(g => g.StartsWith("Copied")), "an old file copied here today is not 'unused'");
        Check(!got.Contains("Tiny"), "small things are left out");
        Check(got.Count == 2, $"nothing else is listed ({string.Join(", ", got)})");
        Check(Names(24, 500 * 1024).Count == 0, "with '2 years' nothing qualifies");
        Kept.Mark(new[] { Path.Combine(root, "OldGame") });
        var again = UnusedFinder.ForFolders(new Usage(), root).Suggest(DateTime.Now.AddMonths(-6), 500 * 1024).First(i => i.Name == "OldGame");
        Check(again.IsKept && again.Verdict == Verdict.Keep, "marked important: not suggested anymore");
        Kept.Unmark(new[] { Path.Combine(root, "OldGame") });
        var u = Usage.Reload();
        Check(u.Last(Process.GetCurrentProcess().MainModule.FileName, false, out var how).HasValue && how == "running now", "run history knows this program is running");
    }

    // ------------------------------------------------------------------
    static void DeleterTests(string sandbox)
    {
        Section("Deleter: only what was asked");
        var root = Path.Combine(sandbox, "del");
        var keep = Path.Combine(sandbox, "keep");
        Directory.CreateDirectory(Path.Combine(root, @"deep\deeper"));
        Directory.CreateDirectory(keep);
        File.WriteAllText(Path.Combine(keep, "precious.txt"), "do not delete");
        var ro = Path.Combine(root, @"deep\deeper\readonly.txt");
        File.WriteAllText(ro, "x");
        File.SetAttributes(ro, FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System);
        // junction inside the delete target that points at "keep": deleting must NOT follow it
        RunQuiet("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "link_to_keep")}\" \"{keep}\"");

        var r = new DeleteResult();
        Deleter.DeletePath(root, recycle: false, force: false, r);
        Check(!Directory.Exists(root), "folder tree with read-only/hidden/system file deleted");
        Check(File.Exists(Path.Combine(keep, "precious.txt")), "junction target untouched");
        Check(r.Failed.Count == 0, "no failures");

        var f = Path.Combine(sandbox, "single.bin");
        File.WriteAllBytes(f, new byte[4096]);
        r = new DeleteResult();
        Deleter.DeletePath(f, false, false, r);
        Check(!File.Exists(f) && r.BytesFreed == 4096, "single file deleted, 4096 bytes counted");

        var junk = Path.Combine(sandbox, "junkdir");
        Directory.CreateDirectory(Path.Combine(junk, "sub"));
        File.WriteAllText(Path.Combine(junk, "a.tmp"), "1");
        File.WriteAllText(Path.Combine(junk, @"sub\b.tmp"), "2");
        var locked = Path.Combine(junk, "locked.tmp");
        using (var fs = new FileStream(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            r = new DeleteResult();
            Deleter.EmptyFolder(junk, r);
        }
        Check(Directory.Exists(junk), "EmptyFolder keeps the folder itself");
        Check(!File.Exists(Path.Combine(junk, "a.tmp")) && !Directory.Exists(Path.Combine(junk, "sub")), "EmptyFolder removed contents");
        Check(File.Exists(locked), "file in use skipped, no crash");

        // registry
        const string key = @"HKCU\Software\ZilchTestRegistry\Sub";
        Deleter.SetDword(key, "v", 1);
        Check(Deleter.RegistryKeyExists(key), "registry test key created");
        Check(Deleter.DeleteRegistryKey(@"HKCU\Software\ZilchTestRegistry") && !Deleter.RegistryKeyExists(key), "registry key tree deleted");
    }

    // ------------------------------------------------------------------
    static void LeftoverTests(string sandbox)
    {
        Section("Leftover finder: fake app 'ZilchTestApp Pro 2.1' by 'ZilchTestCorp Inc.'");
        string Sf(Environment.SpecialFolder x) => Environment.GetFolderPath(x);
        var roaming = Sf(Environment.SpecialFolder.ApplicationData);
        var local = Sf(Environment.SpecialFolder.LocalApplicationData);
        var docs = Sf(Environment.SpecialFolder.MyDocuments);
        var startMenu = Path.Combine(roaming, @"Microsoft\Windows\Start Menu\Programs");

        var install = Path.Combine(sandbox, @"Programs\ZilchTestApp");
        var made = new List<string>
        {
            install,
            Path.Combine(roaming, "ZilchTestApp"),
            Path.Combine(local, @"ZilchTestCorp\ZilchTestApp"),
            Path.Combine(docs, "ZilchTestApp"),
        };
        var lookalike = Path.Combine(local, "ZilchTestAppHelperCache");   // similar name: "maybe" only
        var sibling = Path.Combine(local, @"ZilchTestCorp\OtherProduct"); // same publisher, different app: never
        var shortcut = Path.Combine(startMenu, "ZilchTestApp.lnk");
        const string regKey = @"HKCU\Software\ZilchTestCorp\ZilchTestApp";
        const string uninstallKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\ZilchTestApp_is1";

        try
        {
            foreach (var d in made.Concat(new[] { lookalike, sibling }))
            {
                Directory.CreateDirectory(d);
                File.WriteAllBytes(Path.Combine(d, "data.bin"), new byte[1234]);
            }
            File.WriteAllBytes(Path.Combine(install, "ZilchTestApp.exe"), new byte[100]);
            File.WriteAllText(shortcut, "");
            Deleter.SetDword(regKey, "Setting", 1);
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\ZilchTestApp_is1"))
            {
                k.SetValue("DisplayName", "ZilchTestApp Pro 2.1");
                k.SetValue("Publisher", "ZilchTestCorp Inc.");
                k.SetValue("DisplayVersion", "2.1");
                k.SetValue("InstallLocation", install);
                k.SetValue("UninstallString", "\"" + Path.Combine(install, "unins000.exe") + "\"");
            }

            var app = InstalledApps.Load().FirstOrDefault(a => a.Name == "ZilchTestApp Pro 2.1");
            Check(app != null && app.Scope == "Current user", "fake app shows up in installed list");
            Check(app != null && InstalledApps.GuessFolder(app) == install, "install folder detected");

            var sw = Stopwatch.StartNew();
            var simple = new LeftoverFinder(app.Name, app.Publisher, install, app.RegistryKey).Find(includeMedium: false);
            Console.WriteLine($"     (search took {sw.ElapsedMilliseconds} ms, {simple.Count} sure hits)");
            foreach (var l in simple) Console.WriteLine($"       [{l.Kind}] {l.Path}");

            bool Has(IEnumerable<Leftover> ls, string p) => ls.Any(l => string.Equals(l.Path, p, StringComparison.OrdinalIgnoreCase));
            foreach (var d in made) Check(Has(simple, d), "found " + d);
            Check(Has(simple, shortcut), "found Start Menu shortcut");
            Check(Has(simple, regKey), "found registry key");
            Check(Has(simple, uninstallKey), "found Installed Apps entry");
            Check(!Has(simple, sibling), "same publisher's OTHER product not touched");
            Check(!Has(simple, lookalike), "similar-name folder not in Simple results");
            Check(simple.All(l => l.Path.IndexOf("ZilchTest", StringComparison.OrdinalIgnoreCase) >= 0),
                  "every hit is test data (nothing real on this PC matched)");

            var adv = new LeftoverFinder(app.Name, app.Publisher, install, app.RegistryKey).Find(includeMedium: true);
            Check(adv.Any(l => l.Path.Equals(lookalike, StringComparison.OrdinalIgnoreCase) && l.Confidence == Confidence.Medium),
                  "Advanced shows similar-name folder as 'maybe'");
            var advForeign = adv.Where(l => l.Path.IndexOf("ZilchTest", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            Check(advForeign.Count == 0, "Advanced also matched nothing real" + (advForeign.Count > 0 ? ": " + string.Join(", ", advForeign.Select(x => x.Path)) : ""));

            // a folder holding another program must be downgraded
            var guarded = new LeftoverFinder(app.Name, app.Publisher, install, app.RegistryKey) { OtherInstallDirs = { Path.Combine(install, "plugins") } }.Find(false);
            Check(!Has(guarded, install), "install folder containing another program is not a sure hit");

            var r = LeftoverFinder.Remove(simple, recycle: false, force: false);
            Check(r.Failed.Count == 0, "removal had no failures" + (r.Failed.Count > 0 ? ": " + string.Join(", ", r.Failed) : ""));
            Check(made.All(d => !Directory.Exists(d)), "all app folders gone");
            Check(!File.Exists(shortcut), "shortcut gone");
            Check(!Deleter.RegistryKeyExists(regKey) && !Deleter.RegistryKeyExists(uninstallKey), "registry traces gone");
            Check(Directory.Exists(sibling), "other product of same publisher still there");
            Check(Directory.Exists(lookalike), "unchecked 'maybe' folder still there");
        }
        finally
        {
            // clean up every dummy we made, whatever happened
            foreach (var d in made.Concat(new[] { lookalike, sibling, Path.Combine(local, "ZilchTestCorp") }))
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            try { File.Delete(shortcut); } catch { }
            Deleter.DeleteRegistryKey(@"HKCU\Software\ZilchTestCorp");
            Deleter.DeleteRegistryKey(uninstallKey);
        }
    }

    // ------------------------------------------------------------------
    static void ReadOnlyTests(bool scanC)
    {
        Section("Read-only checks on this PC (nothing is changed)");
        var sw = Stopwatch.StartNew();
        var apps = InstalledApps.Load();
        Check(apps.Count > 0, $"{apps.Count} installed programs read in {sw.ElapsedMilliseconds} ms");

        sw.Restart();
        var junk = Junk.All();
        long total = 0;
        foreach (var j in junk)
        {
            try { var s = j.Measure(); if (s > 0) total += s; Console.WriteLine($"       {j.Name,-32} {(s < 0 ? "-" : Fmt.Size(s))}"); }
            catch (Exception ex) { Check(false, j.Name + " measure threw " + ex.Message); }
        }
        Check(true, $"junk measured: {Fmt.Size(total)} in {sw.ElapsedMilliseconds} ms");

        sw.Restart();
        var appx = Debloat.LoadAppx();
        // Windows Server (CI runners) may have no Store apps at all; that's fine.
        Check(appx.Count >= 0, $"{appx.Count} Windows apps read in {sw.ElapsedMilliseconds} ms " +
              $"({appx.Count(a => a.Category == AppxCategory.Bloat)} bloat, {appx.Count(a => a.Category == AppxCategory.Optional)} optional, {appx.Count(a => a.Category == AppxCategory.System)} system)");
        Console.WriteLine("       bloat: " + string.Join(", ", appx.Where(a => a.Category == AppxCategory.Bloat).Select(a => a.Friendly)));
        Check(appx.Where(a => a.Category == AppxCategory.Bloat).All(a => !a.Name.StartsWith("Microsoft.WindowsStore") && !a.Name.StartsWith("Microsoft.VCLibs")),
              "Store and frameworks are never marked as bloat");
        Console.WriteLine($"       Edge installed: {Debloat.EdgeInstalled}, WebView2: {Debloat.WebViewInstalled}, OneDrive: {Debloat.OneDriveUninstaller() != null}");
        int named = appx.Count(a => a.DisplayName != null);
        Check(appx.Count == 0 || named > appx.Count / 2, $"real names read from manifests for {named} of {appx.Count} apps");
        var explained = appx.Select(a => (a, s: Explain.Summarize(a))).ToList();
        Check(explained.All(e => !string.IsNullOrWhiteSpace(e.s.what) && !string.IsNullOrWhiteSpace(e.s.why)), "every Windows app gets a what-it-is and a verdict");
        Check(explained.Where(e => e.a.Category == AppxCategory.System).All(e => e.s.v == Verdict.Keep), "system apps are always 'keep'");
        Check(explained.Where(e => e.a.UsedBy.Count > 0).All(e => e.s.v == Verdict.Keep), "apps other apps need are 'keep'");
        foreach (var e in explained.Where(e => e.a.Category == AppxCategory.Optional).Take(12))
            Console.WriteLine($"       {e.a.Name,-45} {e.a.Friendly,-32} {Explanation.VerdictLabel(e.s.v),-24} {e.s.what}");

        if (scanC)
        {
            sw.Restart();
            var s = new Scanner(default);
            var root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            var n = s.Scan(root);
            Check(n.Size > 0, $"full scan of {root}: {Fmt.Size(n.Size)}, {n.FileCount:N0} files in {sw.Elapsed.TotalSeconds:0.0}s, {s.DeniedCount} unreadable folders");
            foreach (var c in n.Children.OrderByDescending(c => c.Size).Take(8))
                Console.WriteLine($"       {Fmt.Size(c.Size),10}  {c.Name}");
        }
    }

    // ------------------------------------------------------------------
    static void ProcessTests()
    {
        Section("Processes tab (reads only, ends only a process the test starts)");
        var sampler = new ProcSampler();
        var sw = Stopwatch.StartNew();
        sampler.Sample();
        var first = sw.ElapsedMilliseconds;
        System.Threading.Thread.Sleep(700);
        sw.Restart();
        var list = sampler.Sample();
        Check(list.Count > 20, $"{list.Count} processes, first sample {first} ms, next {sw.ElapsedMilliseconds} ms");
        var me = list.FirstOrDefault(p => p.Pid == Process.GetCurrentProcess().Id);
        var exe = Process.GetCurrentProcess().MainModule.FileName;
        Check(me != null && string.Equals(me.Path, exe, StringComparison.OrdinalIgnoreCase), "finds itself with the right path");
        Check(me != null && me.PrivateMem > 1 << 20 && me.Threads > 0, $"memory {Fmt.Size(me?.PrivateMem ?? 0)}, {me?.Threads} threads");
        Check(list.All(p => p.Cpu >= 0 && p.Cpu <= 100), "CPU % in range");
        var u = sampler.Usage;
        Check(u.RamTotal > 0 && u.RamUsed > 0 && u.Cpu >= 0 && u.Cpu <= 100, $"system: CPU {u.Cpu:0}%, RAM {Fmt.Size(u.RamUsed)} / {Fmt.Size(u.RamTotal)}");
        Console.WriteLine($"       GPU {(u.Gpu < 0 ? "n/a" : u.Gpu.ToString("0") + "%")}, VRAM {(u.VramUsed < 0 ? "n/a" : Fmt.Size(u.VramUsed))} of {(u.VramTotal < 0 ? "?" : Fmt.Size(u.VramTotal))}");
        Console.WriteLine("       kinds: " + string.Join(", ", list.GroupBy(p => p.Kind).Select(g => $"{g.Key} {g.Count()}")));
        Check(list.Where(p => p.Name.Equals("csrss.exe", StringComparison.OrdinalIgnoreCase)).All(p => p.Kind == ProcKind.Windows), "csrss is Windows");

        // start cmd -> ping, end the tree
        var parent = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true });
        System.Threading.Thread.Sleep(800);
        list = sampler.Sample();
        var root = list.FirstOrDefault(p => p.Pid == parent.Id);
        var tree = root == null ? new List<ProcInfo>() : ProcSampler.Tree(root, list);
        Check(tree.Count >= 2 && tree.Any(p => p.Name.Equals("PING.EXE", StringComparison.OrdinalIgnoreCase)), "process tree includes the child");
        foreach (var p in tree) ProcSampler.Kill(p);
        Check(parent.WaitForExit(3000), "test process tree ended");
        list = sampler.Sample();
        Check(!tree.Any(t => list.Any(p => p.Key == t.Key)), "no part of it still running");
    }

    // ------------------------------------------------------------------
    static void StartupTests()
    {
        Section("Startup tab (one dummy HKCU Run entry, removed again)");
        var sw = Stopwatch.StartNew();
        var all = Startup.Load(true, false);
        Check(true, $"{all.Count} startup items read in {sw.ElapsedMilliseconds} ms: " +
                    string.Join(", ", all.GroupBy(i => i.Source).Select(g => $"{g.Key} {g.Count()}")));
        const string name = "ZilchTestStartup";
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(run)) k.SetValue(name, "\"C:\\ZilchTest\\does-not-exist.exe\" --test");
            StartupItem Get() => Startup.Load(false, false).FirstOrDefault(i => i.Name == name);
            var it = Get();
            Check(it != null && it.Enabled && it.Source == StartupSource.RunUser, "dummy entry listed, enabled");
            Check(it != null && Startup.SetEnabled(it, false) == null && !Get().Enabled, "disabled (StartupApproved switch)");
            Check(Startup.SetEnabled(Get(), true) == null && Get().Enabled, "enabled again");
            Check(Startup.Remove(Get()) == null && Get() == null, "entry removed");
            using (var k = Registry.CurrentUser.OpenSubKey(approved)) Check(k?.GetValue(name) == null, "its on/off switch removed too");
        }
        finally
        {
            using (var k = Registry.CurrentUser.OpenSubKey(run, true)) k?.DeleteValue(name, false);
            using (var k = Registry.CurrentUser.OpenSubKey(approved, true)) k?.DeleteValue(name, false);
        }
    }

    // ------------------------------------------------------------------
    static void PowerShellTests()
    {
        Section("PowerShell runner");
        var (code, output) = PS.Run("function Hi($n) { \"hi $n\" }\n$t = @'\nzilch-ok ü ı\n'@\nHi 'there'\nWrite-Output $t");
        Check(code == 0 && output.Contains("hi there") && output.Contains("zilch-ok ü ı"), "multi-line script with non-English text runs" + (code != 0 ? $" (code {code}: {output.Trim()})" : ""));
    }

    // ------------------------------------------------------------------
    static void HistoryTests()
    {
        Section("History (Logs tab)");
        bool existed = File.Exists(History.FilePath);
        var backup = existed ? File.ReadAllText(History.FilePath) : null;
        try
        {
            History.Clear();
            History.Add("Test", "first", new[] { "- C:\\a", "- C:\\b" });
            History.Add("Test", "second");
            var h = History.Load();
            Check(h.Count == 2 && h[0].Summary == "second", "newest entry first");
            Check(h[1].Details == "- C:\\a\n- C:\\b", "details round-trip");
        }
        finally
        {
            if (existed) File.WriteAllText(History.FilePath, backup); else History.Clear();
        }
    }

    // ------------------------------------------------------------------
    static void ScalingTests()
    {
        Section("200% screens / big Windows text: nothing is cut off");
        var done = new System.Threading.ManualResetEventSlim();
        var t = new System.Threading.Thread(() =>
        {
            // like Application.Run does: without it the tabs' background loads come back on the wrong thread
            WindowsFormsSynchronizationContext.AutoInstall = false;
            System.Threading.SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            try { ScalingChecks(); SpaceSearchChecks(); } finally { done.Set(); }
            // the tabs keep loading in the background; keep their UI thread alive until the test run ends
            Application.Run();
        }) { IsBackground = true };
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.Start();
        done.Wait();
    }

    static void ScalingChecks()
    {
        Check(Math.Abs(Zilch.UI.Theme.Text.Size - 2 * SystemFonts.MessageBoxFont.Size) < 0.1f, "text is twice the normal size for this test");
        var main = new Zilch.MainForm(false); // not disposed: its tabs are still loading (see above)
        main.Show();
        Application.DoEvents();
        var area = Screen.FromControl(main).WorkingArea; // a small screen (CI: 1024x768) caps the window
        Check(main.Width >= Math.Min(1180 * 1.5, area.Width) && main.Height >= Math.Min(760 * 1.5, area.Height),
              $"main window grew with the text, up to the screen ({main.Width}x{main.Height}, screen {area.Width}x{area.Height})");
        var tabs = All(main).OfType<TabControl>().First();
        var clipped = new List<string>();
        foreach (TabPage page in tabs.TabPages)
        {
            tabs.SelectedTab = page;
            Application.DoEvents();
            clipped.AddRange(Clipped(main).Select(c => page.Text + ": " + c));
        }
        clipped = clipped.Distinct().ToList();
        Check(clipped.Count == 0, "no button or label in the main window is cut off" + (clipped.Count > 0 ? ": " + string.Join(", ", clipped) : ""));
        var list = All(main).OfType<Zilch.UI.FastListView>().First();
        Check(list.Columns[0].Width > 360, $"list columns widened too (Name = {list.Columns[0].Width})");
        main.Hide();

        using (var busy = new Zilch.UI.BusyForm("Scanning drive C"))
        {
            busy.Show();
            Application.DoEvents();
            var bad = Clipped(busy).ToList();
            Check(bad.Count == 0, "the busy window fits its text" + (bad.Count > 0 ? ": " + string.Join(", ", bad) : ""));
        }
    }

    /// <summary>The search box in the Space tab, driven like a user would: scan a folder, type, clear.</summary>
    static void SpaceSearchChecks()
    {
        Section("Space tab: search box");
        var root = Path.Combine(Path.GetTempPath(), "ZilchTestSpaceSearch" + Process.GetCurrentProcess().Id);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, @"Games\Needle World\saves"));
            File.WriteAllBytes(Path.Combine(root, @"Games\Needle World\saves\my needle.sav"), new byte[300]);
            File.WriteAllBytes(Path.Combine(root, @"Games\other.dat"), new byte[900]);
            File.WriteAllBytes(Path.Combine(root, "NEEDLE.txt"), new byte[10]);
            var hid = Path.Combine(root, "needle-hidden.txt");
            File.WriteAllBytes(hid, new byte[10]);
            File.SetAttributes(hid, FileAttributes.Hidden);

            var space = new Zilch.UI.SpaceTab();
            var form = new Form { Width = 1180, Height = 760 };
            form.Controls.Add(space);
            form.Show();
            bool Wait(Func<bool> ok) { var sw = Stopwatch.StartNew(); while (!ok()) { if (sw.ElapsedMilliseconds > 30000) return false; Application.DoEvents(); System.Threading.Thread.Sleep(10); } return true; }
            var list = All(space).OfType<Zilch.UI.FastListView>().First();
            var box = All(space).OfType<TextBox>().First();
            string[] Names() => list.Items.Cast<ListViewItem>().Select(i => i.Tag as Zilch.UI.SpaceItem).Where(i => i != null).Select(i => i.Path.Substring(root.Length + 1)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            bool Shows(params string[] want) => Wait(() => Names().SequenceEqual(want.OrderBy(n => n, StringComparer.Ordinal)));

            space.OpenPath(root);
            Check(Shows("Games", "NEEDLE.txt"), "the scanned folder is listed: " + string.Join(", ", Names()));
            box.Text = "needle";
            Check(Shows("NEEDLE.txt", @"Games\Needle World", @"Games\Needle World\saves\my needle.sav"), "typing lists every match, however deep, without hidden ones: " + string.Join(", ", Names()));
            box.Text = "neddle";
            Check(Shows(), "a typo finds nothing by itself");
            All(space).OfType<CheckBox>().First().Checked = true;
            Check(Shows("NEEDLE.txt", @"Games\Needle World", @"Games\Needle World\saves\my needle.sav"), "Show relatives finds it anyway");
            box.Text = "";
            Check(Shows("Games", "NEEDLE.txt"), "emptying the box goes back to the folder");
            box.Text = "needle";
            Wait(() => Names().Length == 3);
            space.OpenPath(Path.Combine(root, "Games"));
            Check(box.Text == "" && Shows(@"Games\Needle World", @"Games\other.dat"), "opening a folder leaves the search");
            form.Hide();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => new[] { x }.Concat(All(x)));

    /// <summary>Visible fixed-size buttons and labels whose text needs more room than they have.</summary>
    static IEnumerable<string> Clipped(Control root)
    {
        foreach (var c in All(root))
        {
            if (!c.Visible || c.AutoSize || string.IsNullOrEmpty(c.Text) || c.Width == 0) continue;
            if (c is ButtonBase || (c is Label l && !l.AutoEllipsis))
            {
                var need = c.GetPreferredSize(Size.Empty);
                if (c is CheckBox || c is RadioButton && ((RadioButton)c).Appearance != Appearance.Button) need = c.GetPreferredSize(new Size(c.Width, 0));
                if (need.Width > c.Width + 2 || need.Height > c.Height + 2) yield return $"'{c.Text}' {c.Width}x{c.Height} needs {need.Width}x{need.Height}";
            }
        }
    }

    static void RunQuiet(string exe, string args)
    {
        using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
        { p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
    }
}
