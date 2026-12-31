using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Zilch.Core
{
    /// <summary>
    /// Things the user marked "important, never suggest this again". One path (or "app:Name") per line in
    /// %LOCALAPPDATA%\Zilch\kept.txt. Everything inside a marked folder counts as marked too.
    /// </summary>
    public static class Kept
    {
        static readonly string FilePath = Path.Combine(History.Folder, "kept.txt");
        static readonly object Lock = new object();
        static HashSet<string> _set;

        public static event Action Changed;

        static HashSet<string> Set
        {
            get
            {
                if (_set != null) return _set;
                var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try { if (File.Exists(FilePath)) foreach (var l in File.ReadAllLines(FilePath)) if (l.Trim().Length > 0 && l[0] != '#') s.Add(l.Trim()); } catch { }
                return _set = s;
            }
        }

        static string Key(string k) => k.StartsWith("app:", StringComparison.OrdinalIgnoreCase) ? k : Guard.Norm(k);

        /// <summary>Is this path, or a folder it is in, marked important?</summary>
        public static bool Covers(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            var k = Key(key);
            lock (Lock) return Set.Any(s => k.Equals(s, StringComparison.OrdinalIgnoreCase) || k.StartsWith(s.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Is something inside this folder marked important?</summary>
        public static bool Inside(string folder)
        {
            var f = Key(folder).TrimEnd('\\') + "\\";
            lock (Lock) return Set.Any(s => s.StartsWith(f, StringComparison.OrdinalIgnoreCase));
        }

        public static List<string> All() { lock (Lock) return Set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(); }

        public static void Mark(IEnumerable<string> keys) => Change(s => { foreach (var k in keys) s.Add(Key(k)); });

        /// <summary>Unmark a path. If it was only covered by a marked folder above it, that folder is unmarked.</summary>
        public static void Unmark(IEnumerable<string> keys) => Change(s =>
        {
            foreach (var k in keys.Select(Key).ToList())
                s.RemoveWhere(x => k.Equals(x, StringComparison.OrdinalIgnoreCase) || k.StartsWith(x.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        });

        static void Change(Action<HashSet<string>> edit)
        {
            lock (Lock)
            {
                edit(Set);
                Directory.CreateDirectory(History.Folder);
                File.WriteAllLines(FilePath, new[] { "# Marked important in Zilch: never suggested for removal." }.Concat(Set.OrderBy(x => x)));
            }
            try { Changed?.Invoke(); } catch (Exception ex) { Crash.Log(ex, "Kept"); }
        }
    }
}
