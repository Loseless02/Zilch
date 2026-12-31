using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;

namespace Zilch.Core
{
    public enum Verdict { Remove, YourCall, Keep }

    /// <summary>"What is this thing, who does it belong to, and can I delete it?"</summary>
    public sealed class Explanation
    {
        public string Title, Path;
        public string KeepKey;   // what "important" marks, when it isn't the path (a Store app's folder is renamed by every update)
        public readonly List<KeyValuePair<string, string>> Facts = new List<KeyValuePair<string, string>>();
        public Verdict Verdict = Verdict.YourCall;
        public string Conclusion = "";

        /// <summary>Why it can go (true) and why to be careful (false).</summary>
        public readonly List<KeyValuePair<bool, string>> Reasons = new List<KeyValuePair<bool, string>>();
        public void For(string why) => Reasons.Add(new KeyValuePair<bool, string>(true, why));
        public void Against(string why) => Reasons.Add(new KeyValuePair<bool, string>(false, why));

        public void Add(string head, string text) { if (!string.IsNullOrWhiteSpace(text)) Facts.Add(new KeyValuePair<string, string>(head, text)); }

        public static string VerdictLabel(Verdict v) =>
            v == Verdict.Remove ? "You can remove it" : v == Verdict.Keep ? "You should not remove it" : "Your call";
    }

    public static partial class Explain
    {
        // ======================= Windows (Store) apps =======================

        sealed class Known { public string Pattern, What; public Verdict V; public string Why; }

        // Only things we are sure about. Everything else is explained from its own manifest.
        static readonly Known[] KnownApps =
        {
            new Known { Pattern = "Microsoft.HEVCVideoExtension", What = "Video codec: lets Windows' own apps (Photos, Media Player, Explorer thumbnails) play HEVC/H.265 video.", V = Verdict.YourCall, Why = "Remove if you watch video in VLC or a browser instead. Getting it back from the Store may cost money." },
            new Known { Pattern = "Microsoft.AV1VideoExtension", What = "Video codec: AV1 video in Windows' own apps.", V = Verdict.YourCall, Why = "Remove if you don't play AV1 files in Windows' own apps." },
            new Known { Pattern = "Microsoft.VP9VideoExtensions", What = "Video codec: VP9 video in Windows' own apps.", V = Verdict.YourCall, Why = "Small. Remove if you don't need it." },
            new Known { Pattern = "Microsoft.MPEG2VideoExtension", What = "Video codec: MPEG-2 (DVD-style) video in Windows' own apps.", V = Verdict.YourCall, Why = "Small. Remove if you don't need it." },
            new Known { Pattern = "Microsoft.AVCEncoderVideoExtension", What = "Video encoder: lets Windows apps (Clipchamp, Photos video editor, camera) save H.264 video.", V = Verdict.YourCall, Why = "Remove if you never record or export video with Windows' own apps." },
            new Known { Pattern = "Microsoft.HEIFImageExtension", What = "Image codec: opens iPhone photos (.heic) in Photos and Explorer.", V = Verdict.YourCall, Why = "Keep if you copy photos from an iPhone." },
            new Known { Pattern = "Microsoft.WebpImageExtension", What = "Image codec: .webp pictures in Photos and Explorer thumbnails.", V = Verdict.YourCall, Why = "Small. Keep if you save pictures from the web." },
            new Known { Pattern = "Microsoft.RawImageExtension", What = "Image codec: camera RAW photos in Photos and Explorer.", V = Verdict.YourCall, Why = "Keep if you shoot RAW photos." },
            new Known { Pattern = "Microsoft.WebMediaExtensions", What = "Codecs for web formats (Ogg, Vorbis, Theora) in Windows' own apps.", V = Verdict.YourCall, Why = "Small. Remove if you don't need it." },
            new Known { Pattern = "Microsoft.GamingServices", What = "Installs and runs Xbox PC Game Pass and many Microsoft Store games.", V = Verdict.Keep, Why = "Keep if you play Game Pass or Store games. Otherwise safe to remove." },
            new Known { Pattern = "NVIDIACorp.NVIDIAControlPanel", What = "NVIDIA graphics settings (resolution, G-Sync, 3D settings).", V = Verdict.Keep, Why = "Keep it on a PC with an NVIDIA graphics card." },
            new Known { Pattern = "AppUp.IntelGraphicsExperience", What = "Intel Graphics Command Center: settings for Intel graphics.", V = Verdict.YourCall, Why = "Optional. The Intel driver works without it." },
            new Known { Pattern = "B9ECED6F.ArmouryCrate", What = "ASUS Armoury Crate: fan, performance and RGB control for ASUS hardware.", V = Verdict.YourCall, Why = "Keep if you use it to control fans or lighting on an ASUS PC." },
            new Known { Pattern = "DTSInc.DTSXUltra", What = "DTS:X Ultra audio enhancement for your speakers/headphones.", V = Verdict.YourCall, Why = "Optional. Sound works without it, just without the effects." },
            new Known { Pattern = "Microsoft.Paint", What = "Paint.", V = Verdict.YourCall, Why = "Built-in app. Remove if you don't use it; the Store gives it back anytime." },
            new Known { Pattern = "Microsoft.Windows.Photos", What = "Photos: the default picture viewer.", V = Verdict.YourCall, Why = "Keep unless you have another picture viewer set as default." },
            new Known { Pattern = "Microsoft.MicrosoftStickyNotes", What = "Sticky Notes.", V = Verdict.YourCall, Why = "Built-in app. Remove if you don't use it." },
            new Known { Pattern = "Microsoft.WindowsCalculator", What = "Calculator.", V = Verdict.YourCall, Why = "Built-in app, tiny." },
            new Known { Pattern = "Microsoft.WindowsNotepad", What = "Notepad.", V = Verdict.Keep, Why = "Tiny and plenty of things open text files with it." },
            new Known { Pattern = "Microsoft.WindowsTerminal", What = "Windows Terminal.", V = Verdict.YourCall, Why = "Keep if you use the command line." },
            new Known { Pattern = "Microsoft.ScreenSketch", What = "Snipping Tool (Win+Shift+S screenshots).", V = Verdict.Keep, Why = "Win+Shift+S stops working without it." },
            new Known { Pattern = "Microsoft.WindowsCamera", What = "Camera app.", V = Verdict.YourCall, Why = "Other apps use the webcam without it." },
            new Known { Pattern = "Microsoft.WindowsSoundRecorder", What = "Sound Recorder.", V = Verdict.YourCall, Why = "Built-in app. Remove if you don't use it." },
            new Known { Pattern = "Microsoft.WindowsAlarms", What = "Clock: alarms, timers, focus sessions.", V = Verdict.YourCall, Why = "Built-in app. Remove if you don't use it." },
            new Known { Pattern = "Microsoft.Office.ActionsServer", What = "Part of Microsoft Office (installed with it).", V = Verdict.Keep, Why = "Keep while you use Office." },
            new Known { Pattern = "Microsoft.OfficePushNotificationUtility", What = "Part of Microsoft Office: Office notifications.", V = Verdict.Keep, Why = "Keep while you use Office." },
            new Known { Pattern = "Microsoft.Office.OneNoteVirtualPrinter", What = "\"Send to OneNote\" printer, installed with Office.", V = Verdict.YourCall, Why = "Remove if you never print to OneNote." },
            new Known { Pattern = "MicrosoftCorporationII.WinAppRuntime", What = "Windows App Runtime: a framework other apps are built on.", V = Verdict.Keep, Why = "Apps that need it stop starting without it." },
            new Known { Pattern = "Microsoft.WindowsAppRuntime", What = "Windows App Runtime: a framework other apps are built on.", V = Verdict.Keep, Why = "Apps that need it stop starting without it." },
        };

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        static extern int SHLoadIndirectString(string source, StringBuilder outBuf, int cch, IntPtr reserved);

        /// <summary>Real display names, publishers, dependencies and hooks, from each package's AppxManifest.xml.</summary>
        public static void ReadManifests(List<AppxApp> apps)
        {
            foreach (var a in apps)
            {
                try { ReadManifest(a); } catch { }
                if (a.Category != AppxCategory.Bloat && !string.IsNullOrWhiteSpace(a.DisplayName)) a.Friendly = a.DisplayName;
            }
            var byName = apps.ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var a in apps)
                foreach (var d in a.Dependencies)
                    if (byName.TryGetValue(d, out var dep) && dep != a && !dep.UsedBy.Contains(a.Friendly)) dep.UsedBy.Add(a.Friendly);
        }

        static void ReadManifest(AppxApp a)
        {
            if (string.IsNullOrEmpty(a.InstallLocation)) return;
            var file = System.IO.Path.Combine(a.InstallLocation, "AppxManifest.xml");
            if (!File.Exists(file)) return;
            var doc = new XmlDocument();
            doc.Load(file);
            string Node(string xpath) => doc.SelectSingleNode(xpath)?.InnerText?.Trim();
            string Attr(string xpath) => doc.SelectSingleNode(xpath)?.Value?.Trim();
            var full = a.FullNames.FirstOrDefault();

            var dn = Resolve(Node("//*[local-name()='Properties']/*[local-name()='DisplayName']"), a.Name, full);
            var ve = Resolve(Attr("//*[local-name()='VisualElements']/@DisplayName"), a.Name, full);
            a.DisplayName = Useful(dn) ? dn : Useful(ve) ? ve : null;
            var pub = Resolve(Node("//*[local-name()='Properties']/*[local-name()='PublisherDisplayName']"), a.Name, full);
            if (Useful(pub)) a.PublisherName = pub;
            var desc = Resolve(Node("//*[local-name()='Properties']/*[local-name()='Description']"), a.Name, full);
            var vdesc = Resolve(Attr("//*[local-name()='VisualElements']/@Description"), a.Name, full);
            a.Description = Useful(vdesc) && vdesc != a.DisplayName ? vdesc : Useful(desc) && desc != a.DisplayName ? desc : null;

            foreach (XmlNode d in doc.SelectNodes("//*[local-name()='PackageDependency']/@Name")) a.Dependencies.Add(d.Value);

            var does = new List<string>();
            foreach (XmlNode ext in doc.SelectNodes("//*[@Category]"))
            {
                var c = ext.Attributes["Category"].Value;
                switch (c)
                {
                    case "windows.startupTask": a.StartsWithWindows = true; does.Add("starts when you sign in"); break;
                    case "windows.backgroundTasks": does.Add("runs tasks in the background"); break;
                    case "windows.fileTypeAssociation":
                        var types = ext.SelectNodes(".//*[local-name()='FileType']").Cast<XmlNode>().Select(x => x.InnerText.Trim()).Take(6).ToList();
                        does.Add("opens files" + (types.Count > 0 ? " (" + string.Join(" ", types) + ")" : "")); break;
                    case "windows.protocol":
                        var pn = ext.SelectSingleNode(".//*[local-name()='Protocol']/@Name")?.Value;
                        does.Add("handles links" + (pn != null ? " (" + pn + ":)" : "")); break;
                    case "windows.appExecutionAlias": does.Add("adds a command you can type in a terminal"); break;
                    case "windows.service": does.Add("installs a Windows service"); break;
                    case "windows.comServer": case "windows.comInterface": does.Add("plugs into other programs (COM)"); break;
                    case "windows.shareTarget": does.Add("appears in the Share menu"); break;
                    case "windows.toastNotificationActivation": does.Add("shows notifications"); break;
                    case "windows.updateTask": does.Add("runs a task after updates"); break;
                    case "windows.appService": does.Add("offers a service to other apps"); break;
                    case "windows.fileExplorerContextMenus": does.Add("adds right-click menu entries in Explorer"); break;
                }
            }
            a.Does = does.Distinct().ToList();

            var caps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["broadFileSystemAccess"] = "all your files", ["webcam"] = "camera", ["microphone"] = "microphone", ["location"] = "location",
                ["contacts"] = "contacts", ["appointments"] = "calendar", ["userAccountInformation"] = "your account info",
                ["runFullTrust"] = "full desktop-program rights", ["picturesLibrary"] = "Pictures", ["videosLibrary"] = "Videos",
                ["musicLibrary"] = "Music", ["documentsLibrary"] = "Documents", ["bluetooth"] = "Bluetooth", ["phoneCall"] = "phone calls",
            };
            foreach (XmlNode cap in doc.SelectNodes("//*[local-name()='Capabilities']/*/@Name"))
                if (caps.TryGetValue(cap.Value, out var plain) && !a.Access.Contains(plain)) a.Access.Add(plain);
        }

        static bool Useful(string s) => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("@");

        static string Resolve(string s, string pkgName, string fullName)
        {
            if (string.IsNullOrWhiteSpace(s) || !s.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) || fullName == null) return s;
            var r = s.Substring("ms-resource:".Length);
            var tries = new List<string>();
            if (r.StartsWith("//")) tries.Add("ms-resource:" + r);
            else if (r.StartsWith("/")) tries.Add("ms-resource://" + pkgName + r);
            else
            {
                tries.Add("ms-resource://" + pkgName + "/Resources/" + r);
                tries.Add("ms-resource://" + pkgName + "/" + r);
            }
            foreach (var t in tries)
            {
                var sb = new StringBuilder(1024);
                if (SHLoadIndirectString("@{" + fullName + "?" + t + "}", sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0) return sb.ToString();
            }
            return s;
        }

        /// <summary>One line for the list: what it is. Plus a verdict.</summary>
        public static (string what, Verdict v, string why) Summarize(AppxApp a)
        {
            var known = KnownApps.FirstOrDefault(k => a.Name.Equals(k.Pattern, StringComparison.OrdinalIgnoreCase) || a.Name.StartsWith(k.Pattern + ".", StringComparison.OrdinalIgnoreCase));
            var lang = Lang(a.Name);
            if (Kept.Covers(KeyOf(a))) return (a.Description ?? known?.What ?? a.Friendly, Verdict.Keep, "You marked it important.");
            if (a.Category == AppxCategory.System)
                return (a.Description ?? (a.IsFramework ? "Framework other apps are built on." : "Part of Windows."), Verdict.Keep,
                        a.IsFramework ? "Other apps are built on it." : "Windows needs it. Removing it can break Start, Settings, the Store or sign-in.");
            if (a.UsedBy.Count > 0)
                return (a.Description ?? known?.What ?? "Shared component.", Verdict.Keep, $"{a.UsedBy.Count} app(s) need it: {string.Join(", ", a.UsedBy.Take(4))}.");
            if (a.Category == AppxCategory.Bloat)
                return (a.Description ?? known?.What ?? "Preinstalled extra.", Verdict.Remove, "Preinstalled extra. Nothing depends on it; you can usually get it back from the Store.");
            if (known != null) return (known.What, known.V, known.Why);
            if (lang != null)
            {
                bool current = CultureInfo.CurrentUICulture.Name.Equals(lang.Name, StringComparison.OrdinalIgnoreCase);
                bool listed = UserLanguages().Any(l => l.Equals(lang.Name, StringComparison.OrdinalIgnoreCase) ||
                                                       l.Equals(lang.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase));
                var kind = a.Name.IndexOf("LanguageExperiencePack", StringComparison.OrdinalIgnoreCase) >= 0 ? "Windows display language" :
                           a.Name.IndexOf("Voice", StringComparison.OrdinalIgnoreCase) >= 0 ? "Text-to-speech voice" : "Speech recognition";
                if (current) return ($"{kind}: {lang.DisplayName}.", Verdict.Keep, "This is the language Windows is using right now.");
                if (listed) return ($"{kind}: {lang.DisplayName}.", Verdict.YourCall,
                    $"{lang.DisplayName} is in your language list (Settings > Language), so apps may use it. Remove it only if you never use Windows in that language.");
                return ($"{kind}: {lang.DisplayName}.", Verdict.Remove, $"{lang.DisplayName} isn't in your language list. Nothing uses it.");
            }
            var what = a.Description ?? (a.DisplayName != null ? a.DisplayName + (a.PublisherName != null ? " by " + a.PublisherName : "") : "No description in its manifest.");
            return (what, Verdict.YourCall,
                    "Not part of Windows and nothing else needs it. Remove it if you don't use " + (a.DisplayName ?? a.Friendly) + "; you can usually get it back from the Store.");
        }

        /// <summary>The languages in Settings > Time & language > Language (tr, de-DE, en-GB...).</summary>
        static string[] UserLanguages()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\International\User Profile"))
                    if (k?.GetValue("Languages") is string[] l) return l;
            }
            catch { }
            return new string[0];
        }

        static CultureInfo Lang(string name)
        {
            foreach (var part in name.Split('.'))
            {
                var p = part.StartsWith("LanguageExperiencePack", StringComparison.OrdinalIgnoreCase) ? part.Substring("LanguageExperiencePack".Length) : part;
                if (p.Length == 5 && p[2] == '-')
                    try { return new CultureInfo(p); } catch { }
            }
            return null;
        }

        public static string KeyOf(AppxApp a) => "app:" + a.Name;

        public static Explanation ForAppx(AppxApp a)
        {
            var (what, v, why) = Summarize(a);
            var e = new Explanation { Title = a.Friendly, Path = a.InstallLocation, KeepKey = KeyOf(a), Verdict = v, Conclusion = why };
            e.Add("What it is", what);
            e.Add("Package", a.Name + (a.Version != null ? "  " + a.Version : ""));
            e.Add("Made by", a.PublisherName ?? (a.Signature == "System" ? "Microsoft (part of Windows)" : a.Signature == "Store" ? "a Microsoft Store publisher" : null));
            e.Add("Hooks into Windows", a.Does.Count > 0 ? string.Join("; ", a.Does) : "Nothing special: it only runs when you open it.");
            if (a.Access.Count > 0) e.Add("Allowed to use", string.Join(", ", a.Access));
            e.Add("Needs", a.Dependencies.Count > 0 ? string.Join(", ", a.Dependencies.Take(8)) : null);
            e.Add("Needed by", a.UsedBy.Count > 0 ? string.Join(", ", a.UsedBy) : "No other app.");
            var running = string.IsNullOrEmpty(a.InstallLocation) ? new List<string>() : RunningFrom(a.InstallLocation, null);
            e.Add("Doing right now", running.Count > 0 ? "Running: " + string.Join(", ", running.Distinct()) : "Not running.");
            var flags = new List<string>();
            if (a.Provisioned) flags.Add("installs itself for every new user");
            if (a.NonRemovable) flags.Add("Windows marks it non-removable");
            if (a.IsFramework) flags.Add("framework");
            e.Add("Notes", string.Join("; ", flags));
            long size = string.IsNullOrEmpty(a.InstallLocation) ? 0 : Scanner.SizeOf(a.InstallLocation);
            var data = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", a.FamilyName ?? "-");
            long dataSize = Directory.Exists(data) ? Scanner.SizeOf(data) : 0;
            e.Add("Size", $"{Fmt.Size(size)} program" + (dataSize > 0 ? $" + {Fmt.Size(dataSize)} of your data in {data}" : ""));
            e.Add("Lives in", a.InstallLocation);
            return e;
        }
    }
}
