using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace Zilch.Core
{
    /// <summary>
    /// When was something last opened? Read from the records Windows keeps anyway: Explorer's run history (UserAssist),
    /// recently opened files, what is running now, and as admin also Prefetch and the background activity log.
    /// File "last access" dates are NOT used: antivirus scans touch every file, so they always say "yesterday".
    /// </summary>
    public sealed class Usage
    {
        struct Rec { public string Path; public DateTime When; public string How; }

        readonly List<Rec> _paths = new List<Rec>();
        readonly Dictionary<string, DateTime> _exeNames = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase); // Prefetch knows names only
        readonly Dictionary<string, DateTime> _storeApps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase); // package family
        readonly Dictionary<string, DateTime> _steam = new Dictionary<string, DateTime>();

        /// <summary>The oldest program start on record. Before this date Windows can't tell.</summary>
        public DateTime Since { get; private set; } = DateTime.Now;

        static Usage _current; static DateTime _loadedAt;
        static readonly object Lock = new object();

        /// <summary>Loaded once and reused for a few minutes.</summary>
        public static Usage Current
        {
            get
            {
                lock (Lock)
                {
                    if (_current == null || (DateTime.Now - _loadedAt).TotalMinutes > 5) { _current = Load(); _loadedAt = DateTime.Now; }
                    return _current;
                }
            }
        }

        /// <summary>Read it again now.</summary>
        public static Usage Reload()
        {
            lock (Lock) _current = null;
            return Current;
        }

        static Usage Load()
        {
            var u = new Usage();
            // on an STA thread: shortcuts are read through COM, which is many times slower from a thread pool thread
            var t = new Thread(() =>
            {
                foreach (var step in new Action[] { u.ReadUserAssist, u.ReadRecent, u.ReadRunning, u.ReadPrefetch, u.ReadBam })
                    try { step(); } catch { } // each source is optional
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            return u;
        }

        void Add(string path, DateTime when, string how)
        {
            if (string.IsNullOrEmpty(path) || !Sane(when)) return;
            _paths.Add(new Rec { Path = Guard.Norm(path), When = when, How = how });
        }

        static bool Sane(DateTime t) => t.Year >= 2005 && t < DateTime.Now.AddDays(1);

        static DateTime Time(long fileTime)
        {
            try { return fileTime <= 0 ? DateTime.MinValue : DateTime.FromFileTime(fileTime); } catch { return DateTime.MinValue; }
        }

        /// <summary>Last time anything in a folder (or one file) was opened, or null if there is no record.</summary>
        public DateTime? Last(string path, bool isDir, out string how)
        {
            how = null;
            if (string.IsNullOrEmpty(path)) return null;
            var p = Guard.Norm(path);
            var under = p.TrimEnd('\\') + "\\";
            DateTime? best = null;
            foreach (var r in _paths)
                if ((best == null || r.When > best) && (r.Path.Equals(p, StringComparison.OrdinalIgnoreCase) || (isDir && r.Path.StartsWith(under, StringComparison.OrdinalIgnoreCase))))
                { best = r.When; how = r.How; }
            return best;
        }

        public DateTime? LastExe(string exeName) => _exeNames.TryGetValue(exeName, out var t) ? t : (DateTime?)null;
        public DateTime? LastStoreApp(string family) => family != null && _storeApps.TryGetValue(family, out var t) ? t : (DateTime?)null;
        public DateTime? LastSteam(string appId) => _steam.TryGetValue(appId, out var t) ? t : (DateTime?)null;

        /// <summary>Every program on record.</summary>
        public IEnumerable<string> Programs => _paths.Where(r => r.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Select(r => r.Path).Distinct(StringComparer.OrdinalIgnoreCase);

        /// <summary>Folders holding a program that was started after a date.</summary>
        public IEnumerable<string> ProgramFoldersSince(DateTime cutoff) =>
            _paths.Where(r => r.When >= cutoff && r.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Select(r => Path.GetDirectoryName(r.Path)).Distinct(StringComparer.OrdinalIgnoreCase);

        // ---------------- sources ----------------

        void ReadUserAssist()
        {
            using (var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist"))
            {
                if (root == null) return;
                foreach (var g in root.GetSubKeyNames())
                    using (var k = root.OpenSubKey(g + @"\Count"))
                    {
                        if (k == null) continue;
                        foreach (var name in k.GetValueNames())
                        {
                            if (!(k.GetValue(name) is byte[] v) || v.Length < 68) continue;
                            var t = Time(BitConverter.ToInt64(v, 60));
                            var n = Rot13(name);
                            if (!Sane(t) || n.StartsWith("UEME_", StringComparison.Ordinal)) continue;
                            AddStart(n, t);
                            if (t < Since) Since = t;
                        }
                    }
            }
        }

        void AddStart(string n, DateTime t)
        {
            const string how = "started";
            if (n.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase)) { Max(_steam, n.Substring(18), t); return; }
            int bang = n.IndexOf('!');
            if (bang > 0 && n.IndexOf('\\') < 0) { Max(_storeApps, n.Substring(0, bang), t); return; }
            if (n.StartsWith("{") && n.IndexOf('}') is int e && e > 0 && Guid.TryParse(n.Substring(0, e + 1), out var id))
            {
                var folder = KnownFolder(id);
                if (folder == null) return;
                n = folder + n.Substring(e + 1);
            }
            if (n.Length < 3 || n[1] != ':') return;
            Add(n, t, how);
            if (n.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(n)) Add(Native.ResolveShortcut(n), t, how);
        }

        void ReadRecent()
        {
            foreach (var f in Directory.GetFiles(Environment.GetFolderPath(Environment.SpecialFolder.Recent), "*.lnk"))
                Add(Native.ResolveShortcut(f), File.GetLastWriteTime(f), "opened");
        }

        void ReadRunning()
        {
            foreach (var p in Process.GetProcesses())
                using (p) if (p.Id > 4) Add(ProcSampler.ImagePath(p.Id), DateTime.Now, "running now");
        }

        void ReadPrefetch() // admin only
        {
            foreach (var f in new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Prefetch")).GetFiles("*.pf"))
            {
                int dash = f.Name.LastIndexOf('-');
                if (dash > 0) Max(_exeNames, f.Name.Substring(0, dash), f.LastWriteTime);
            }
        }

        void ReadBam() // admin only: \Device\HarddiskVolume3\... -> last run
        {
            var drives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in DriveInfo.GetDrives())
            {
                var sb = new StringBuilder(260);
                var letter = d.Name.TrimEnd('\\');
                if (QueryDosDevice(letter, sb, sb.Capacity) > 0) drives[sb.ToString()] = letter;
            }
            using (var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings"))
            {
                if (root == null) return;
                foreach (var sid in root.GetSubKeyNames())
                    using (var k = root.OpenSubKey(sid))
                        foreach (var n in k?.GetValueNames() ?? new string[0])
                            if (k.GetValue(n) is byte[] v && v.Length >= 8)
                                foreach (var d in drives)
                                    if (n.StartsWith(d.Key + "\\", StringComparison.OrdinalIgnoreCase))
                                        Add(d.Value + n.Substring(d.Key.Length), Time(BitConverter.ToInt64(v, 0)), "started");
            }
        }

        static void Max(Dictionary<string, DateTime> d, string key, DateTime t)
        {
            if (Sane(t) && (!d.TryGetValue(key, out var old) || t > old)) d[key] = t;
        }

        static string Rot13(string s)
        {
            var c = s.ToCharArray();
            for (int i = 0; i < c.Length; i++)
            {
                if (c[i] >= 'a' && c[i] <= 'z') c[i] = (char)((c[i] - 'a' + 13) % 26 + 'a');
                else if (c[i] >= 'A' && c[i] <= 'Z') c[i] = (char)((c[i] - 'A' + 13) % 26 + 'A');
            }
            return new string(c);
        }

        static readonly Dictionary<Guid, string> Folders = new Dictionary<Guid, string>();
        static string KnownFolder(Guid id)
        {
            if (Folders.TryGetValue(id, out var s)) return s;
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) == 0) s = Marshal.PtrToStringUni(p);
            Marshal.FreeCoTaskMem(p);
            return Folders[id] = s;
        }

        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int QueryDosDevice(string name, StringBuilder target, int max);
    }
}
