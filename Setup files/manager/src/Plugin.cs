// The in-game plugin (MX Bikes .dlo) as seen from the manager: find the game, install / update / enable /
// disable / remove the plugin, keep its settings file up to date and hold the in-game admin password.
// The plugin itself is a separate project; it reads the settings file written here and talks to this manager.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace MxbManager
{
    public class PluginConfig
    {
        public bool Enabled = true;                 // the plugin file is active in the game's plugins folder
        public bool Wanted;                         // chosen in setup: install it as soon as it's released
        public string GameDir = "";                 // MX Bikes (Steam) folder; empty = find it automatically
        public string MenuKey = "F8";               // opens the in-game menu
        public bool MenuForEveryone = true;         // players on your server can open the menu (admin parts need the password)
        public bool AutoRoute = true;               // joining your server from the server list goes through playit
        public string ListAddress = "";             // address the server list shows for your server; empty = automatic
        public bool KickBanNotices = true;          // full-screen notice before a kick or ban
        public bool BlockControls = true;           // controls are locked while the notice shows
        public int KickNoticeSeconds = 5;
        public int BanNoticeSeconds = 10;
        public bool AutoUpdate = true;              // install new plugin versions when the manager finds them
        public string AdminPasswordHash = "";       // PBKDF2; never sent to the page
        public string AdminPasswordSalt = "";
        public string AdminPasswordNew;             // write-only from the page: a new password to set
        public bool AdminPasswordClear;             // write-only from the page: remove the password
        // forced on players who join your server (Settings → Player Settings on Your Server): "" = their choice, "on", "off"
        public string ForceNotices = "";
        public string ForcePlayitFromList = "";
        public string ForceJoinHint = "";
        public string ForceMessage = "";            // shown in the players' pop-up under the list
        public List<string> AdminReasons = new List<string> { "Wrong-way riding", "Crashing into others on purpose", "Offensive name or chat", "Cutting the track", "Blocking the track" };
    }

    public static class Plugin
    {
        public const string Repo = "portylol/mxb-ingame-plugin";
        public const string FileName = "mxbmanager.dlo";
        const string SteamAppId = "655500";
        static readonly object gate = new object();

        static PluginConfig P { get { var c = Program.Cfg; if (c.Plugin == null) c.Plugin = new PluginConfig(); return c.Plugin; } }

        // ---------- where things are
        public static string GameDir()
        {
            string set = (P.GameDir ?? "").Trim();
            if (set.Length > 0) return set;
            return FindSteamGame();
        }

        static string cachedGame; static long cachedAt;
        static string FindSteamGame()
        {
            if (cachedGame != null && U.Now() - cachedAt < 60000) return cachedGame;
            string found = null;
            try
            {
                string steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                    ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
                if (steam != null)
                {
                    steam = steam.Replace('/', '\\');
                    var libs = new List<string> { steam };
                    string vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
                    if (File.Exists(vdf))
                        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                            libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                    foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        string acf = Path.Combine(lib, @"steamapps\appmanifest_" + SteamAppId + ".acf");
                        if (!File.Exists(acf)) continue;
                        var m = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]+)\"");
                        found = Path.Combine(lib, @"steamapps\common\" + (m.Success ? m.Groups[1].Value : "MX Bikes"));
                        break;
                    }
                }
            }
            catch { }
            cachedGame = found; cachedAt = U.Now();
            return found;
        }

        public static string PluginsDir() { string g = GameDir(); return g == null ? null : Path.Combine(g, "plugins"); }
        static string OnPath() { string d = PluginsDir(); return d == null ? null : Path.Combine(d, FileName); }
        static string OffPath() { string d = PluginsDir(); return d == null ? null : Path.Combine(d, FileName + ".disabled"); }

        /// <summary>The plugin's own folder: Documents\PiBoSo\MX Bikes\mxbmanager (the game gives plugins this save path).</summary>
        public static string SettingsDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), @"PiBoSo\MX Bikes\mxbmanager");
        }
        public static string SettingsFile() { return Path.Combine(SettingsDir(), "plugin.ini"); }

        /// <summary>True when the Steam game (not the dedicated server) is running from the game folder.</summary>
        public static bool GameRunning()
        {
            string g = GameDir(); if (g == null) return false;
            foreach (var p in Process.GetProcessesByName("mxbikes"))
            {
                try { if (p.MainModule.FileName.StartsWith(g.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true; }
                catch { }
            }
            return false;
        }

        static string InstalledVersion(string file)
        {
            try
            {
                var v = FileVersionInfo.GetVersionInfo(file);
                string s = v.ProductVersion ?? v.FileVersion;
                return string.IsNullOrEmpty(s) ? "unknown" : s.Trim();
            }
            catch { return "unknown"; }
        }

        // ---------- GitHub releases of the plugin
        static object lastRelease; static long releaseAt; static string releaseVer, releaseUrl, releaseNotes;
        static bool released;

        public static object CheckRelease(bool force)
        {
            if (!force && lastRelease != null && U.Now() - releaseAt < 10 * 60 * 1000) return lastRelease;
            object r;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
                req.UserAgent = "MXB-Server-Manager/" + Program.Version; req.Accept = "application/vnd.github+json"; req.Timeout = 10000;
                string json;
                using (var resp = (HttpWebResponse)req.GetResponse()) using (var sr = new StreamReader(resp.GetResponseStream())) json = sr.ReadToEnd();
                var d = U.Json().Deserialize<Dictionary<string, object>>(json);
                releaseVer = Convert.ToString(d["tag_name"]).TrimStart('v', 'V');
                releaseNotes = d.ContainsKey("body") && d["body"] != null ? Convert.ToString(d["body"]) : "";
                releaseUrl = null;
                if (d.ContainsKey("assets") && d["assets"] is System.Collections.ArrayList)
                    foreach (var a in (System.Collections.ArrayList)d["assets"])
                    {
                        var ad = a as Dictionary<string, object>; if (ad == null) continue;
                        string an = Convert.ToString(ad["name"]);
                        // a zip (plugin + its data folder) wins over a bare .dlo
                        if (an.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || (releaseUrl == null && an.EndsWith(".dlo", StringComparison.OrdinalIgnoreCase)))
                            releaseUrl = Convert.ToString(ad["browser_download_url"]);
                    }
                released = releaseUrl != null;
                r = new { ok = true, released, latest = releaseVer, notes = releaseNotes.Length > 1500 ? releaseNotes.Substring(0, 1500) + "…" : releaseNotes };
            }
            catch (Exception e)
            {
                var we = e as WebException;
                bool missing = we != null && we.Response is HttpWebResponse && ((HttpWebResponse)we.Response).StatusCode == HttpStatusCode.NotFound;
                released = false; releaseVer = null; releaseUrl = null;
                r = missing ? (object)new { ok = true, released = false, latest = (string)null, notes = "" }
                            : new { ok = false, released = false, error = "Couldn't reach GitHub: " + e.Message };
            }
            lastRelease = r; releaseAt = U.Now();
            return r;
        }

        // ---------- status for the page
        static volatile string job = "", jobError = "";

        public static object Status()
        {
            string game = GameDir(), on = OnPath(), off = OffPath();
            bool hasOn = on != null && File.Exists(on), hasOff = off != null && File.Exists(off);
            string ver = hasOn ? InstalledVersion(on) : hasOff ? InstalledVersion(off) : null;
            var rel = CheckRelease(false);
            bool newer = ver != null && releaseVer != null && ver != "unknown" && Updates.Compare(releaseVer, ver) > 0;
            WriteSettings();
            return new
            {
                game, gameFound = game != null && Directory.Exists(game), pluginsDir = PluginsDir(),
                installed = hasOn || hasOff, active = hasOn, version = ver,
                wantEnabled = P.Enabled, release = rel, newer, latest = releaseVer, canInstall = releaseUrl != null,
                gameRunning = GameRunning(), settingsFile = SettingsFile(),
                passwordSet = !string.IsNullOrEmpty(P.AdminPasswordHash),
                route = RouteInfo(), job, jobError, repo = "https://github.com/" + Repo
            };
        }

        // ---------- enable / disable / install / remove
        /// <summary>Makes the plugin file match the Enabled setting: the game only loads *.dlo, so off = *.dlo.disabled.</summary>
        public static string ApplyEnabled()
        {
            lock (gate)
            {
                string on = OnPath(), off = OffPath();
                if (on == null) return null;
                try
                {
                    if (P.Enabled && !File.Exists(on) && File.Exists(off)) { File.Move(off, on); Events.Add("info", "plugin", "In-game plugin turned on (takes effect next time MX Bikes starts)"); }
                    else if (!P.Enabled && File.Exists(on)) { if (File.Exists(off)) File.Delete(off); File.Move(on, off); Events.Add("info", "plugin", "In-game plugin turned off (takes effect next time MX Bikes starts)"); }
                    return null;
                }
                catch (Exception e)
                {
                    string msg = "Couldn't " + (P.Enabled ? "turn on" : "turn off") + " the in-game plugin: " + e.Message + (GameRunning() ? " Close MX Bikes and try again." : "");
                    Events.Add("error", "plugin", msg);
                    return msg;
                }
            }
        }

        public static object Install()
        {
            if (job == "installing") return new { ok = true, already = true };
            string dir = PluginsDir();
            if (dir == null || !Directory.Exists(GameDir())) return new { ok = false, error = "MX Bikes wasn't found. Set the MX Bikes folder in Settings → In-game Plugin." };
            CheckRelease(true);
            if (releaseUrl == null) return new { ok = false, error = "The in-game plugin hasn't been released yet. Check back later." };
            if (GameRunning()) return new { ok = false, error = "Close MX Bikes first: the game keeps the plugin file in use while it runs." };
            string url = releaseUrl, ver = releaseVer;
            if (!P.Wanted) { P.Wanted = true; Program.SaveConfig(); }
            job = "installing"; jobError = "";
            new Thread(() =>
            {
                try { DoInstall(url, ver, dir); job = ""; }
                catch (Exception e) { job = "failed"; jobError = e.Message; Events.Add("error", "plugin", "Installing the in-game plugin failed: " + e.Message); }
            }) { IsBackground = true }.Start();
            return new { ok = true, version = ver };
        }

        static void DoInstall(string url, string ver, string dir)
        {
            lock (gate)
            {
                string work = Path.Combine(Path.GetTempPath(), "MxbPluginInstall");
                try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
                Directory.CreateDirectory(work);
                string file = Path.Combine(work, url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "plugin.zip" : FileName);
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var wc = new WebClient()) { wc.Headers["User-Agent"] = "MXB-Server-Manager/" + Program.Version; wc.DownloadFile(url, file); }
                Directory.CreateDirectory(dir);
                if (file.EndsWith(".zip"))
                {
                    // the zip holds the plugins-folder contents: mxbmanager.dlo (+ an optional mxbmanager_data folder),
                    // possibly inside a "plugins" folder
                    using (var z = ZipFile.OpenRead(file))
                    {
                        if (!z.Entries.Any(e => e.Name.Equals(FileName, StringComparison.OrdinalIgnoreCase))) throw new Exception("the download doesn't contain " + FileName);
                        string root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
                        foreach (var e in z.Entries)
                        {
                            if (string.IsNullOrEmpty(e.Name)) continue;
                            string rel = e.FullName.Replace('/', '\\');
                            if (rel.StartsWith("plugins\\", StringComparison.OrdinalIgnoreCase)) rel = rel.Substring(8);
                            string dest = Path.GetFullPath(Path.Combine(dir, rel));
                            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;   // no writing outside the plugins folder
                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            e.ExtractToFile(dest, true);
                        }
                    }
                }
                else File.Copy(file, Path.Combine(dir, FileName), true);
                // the download is the active file: switch it off again if the plugin is turned off
                string off = OffPath(); if (File.Exists(off)) File.Delete(off);
                try { Directory.Delete(work, true); } catch { }
                Events.Add("info", "plugin", "In-game plugin " + ver + " installed in " + dir);
            }
            ApplyEnabled();
            WriteSettings(true);
        }

        public static object Remove()
        {
            if (GameRunning()) return new { ok = false, error = "Close MX Bikes first: the game keeps the plugin file in use while it runs." };
            lock (gate)
            {
                try
                {
                    foreach (var f in new[] { OnPath(), OffPath() }) if (f != null && File.Exists(f)) File.Delete(f);
                    string data = PluginsDir() == null ? null : Path.Combine(PluginsDir(), "mxbmanager_data");
                    if (data != null && Directory.Exists(data)) Directory.Delete(data, true);
                }
                catch (Exception e) { return new { ok = false, error = "Couldn't remove the plugin: " + e.Message }; }
            }
            if (P.Wanted) { P.Wanted = false; Program.SaveConfig(); }
            Events.Add("info", "plugin", "In-game plugin removed");
            return new { ok = true };
        }

        /// <summary>Background: installs a newer plugin release when AutoUpdate is on and the game is closed.</summary>
        public static void AutoUpdateTick()
        {
            try
            {
                if (!P.AutoUpdate || job == "installing") return;
                string on = OnPath(), off = OffPath();
                string file = on != null && File.Exists(on) ? on : off != null && File.Exists(off) ? off : null;
                CheckRelease(true);
                if (file == null)
                {
                    // not installed: only when "manager and plugin" was picked in setup (or Install was clicked)
                    if (P.Wanted && P.Enabled && releaseUrl != null && !GameRunning()) { Events.Add("info", "plugin", "Installing the in-game plugin " + releaseVer); Install(); }
                    return;
                }
                string ver = InstalledVersion(file);
                if (releaseUrl == null || ver == "unknown" || Updates.Compare(releaseVer, ver) <= 0 || GameRunning()) return;
                Events.Add("info", "plugin", "Updating the in-game plugin " + ver + " → " + releaseVer);
                Install();
            }
            catch (Exception e) { Log.Debug("plugin", "auto-update: " + e.Message); }
        }

        // ---------- server-list → playit routing info
        public static string ListAddress()
        {
            string a = (P.ListAddress ?? "").Trim();
            if (a.Length > 0) return a;
            var c = Program.Cfg;
            if (string.IsNullOrEmpty(PortMap.ExternalIp)) return null;
            return PortMap.ExternalIp + ":" + (c.RelayEnabled ? c.InternalPort : c.PublicPort);
        }

        static object RouteInfo()
        {
            string from = ListAddress(), to = (Program.Cfg.PlayitAddress ?? "").Trim();
            string problem = !P.AutoRoute ? null
                : to.Length == 0 ? "Add your playit address in Dashboard → Player join kit."
                : from == null ? "Your server-list address isn't known yet. Set it below if this doesn't clear up."
                : null;
            return new { from, to, ready = P.AutoRoute && problem == null, problem };
        }

        // ---------- the settings file the plugin reads
        static string lastWritten;

        public static void WriteSettings(bool force = false)
        {
            try
            {
                var c = Program.Cfg; var p = P;
                string from = ListAddress(), to = (c.PlayitAddress ?? "").Trim();
                var sb = new StringBuilder();
                sb.AppendLine("; Written by MXB Server Manager " + Program.Version + ". Change these in the manager: Settings > In-game Plugin.");
                sb.AppendLine("; Edits here are overwritten.");
                sb.AppendLine("[manager]");
                sb.AppendLine("version=" + Program.Version);
                sb.AppendLine("api=http://127.0.0.1:" + c.WebPort);
                sb.AppendLine("server_name=" + Clean(c.JoinName));
                sb.AppendLine("admin_password=" + (string.IsNullOrEmpty(p.AdminPasswordHash) ? "0" : "1"));
                sb.AppendLine("[menu]");
                sb.AppendLine("key=" + Clean(p.MenuKey));
                sb.AppendLine("everyone=" + (p.MenuForEveryone ? 1 : 0));
                sb.AppendLine("[routing]");
                sb.AppendLine("enabled=" + (p.AutoRoute ? 1 : 0));
                sb.AppendLine("; server-list address > playit address");
                if (p.AutoRoute && !string.IsNullOrEmpty(from) && to.Length > 0) sb.AppendLine("route1=" + Clean(from) + " > " + Clean(to));
                sb.AppendLine("[notices]");
                sb.AppendLine("enabled=" + (p.KickBanNotices ? 1 : 0));
                sb.AppendLine("block_controls=" + (p.BlockControls ? 1 : 0));
                sb.AppendLine("kick_seconds=" + Math.Max(0, p.KickNoticeSeconds));
                sb.AppendLine("ban_seconds=" + Math.Max(0, p.BanNoticeSeconds));
                string text = sb.ToString();
                if (!force && text == lastWritten) return;
                Directory.CreateDirectory(SettingsDir());
                string f = SettingsFile();
                if (!force && File.Exists(f) && File.ReadAllText(f) == text) { lastWritten = text; return; }
                File.WriteAllText(f + ".tmp", text, new UTF8Encoding(false));
                if (File.Exists(f)) File.Delete(f);
                File.Move(f + ".tmp", f);
                lastWritten = text;
            }
            catch (Exception e) { Log.Debug("plugin", "settings file: " + e.Message); }
        }

        static string Clean(string s) { return Regex.Replace(s ?? "", @"[\r\n]", " ").Trim(); }

        // ---------- in-game admin password
        public static void SetPassword(PluginConfig n, PluginConfig old)
        {
            string pw = n.AdminPasswordNew; bool clear = n.AdminPasswordClear; n.AdminPasswordNew = null; n.AdminPasswordClear = false;
            if (clear) { n.AdminPasswordHash = ""; n.AdminPasswordSalt = ""; Events.Add("info", "plugin", "In-game admin password removed"); return; }
            if (pw == null || pw.Length == 0)
            {
                n.AdminPasswordHash = old != null ? old.AdminPasswordHash : ""; n.AdminPasswordSalt = old != null ? old.AdminPasswordSalt : "";
                return;
            }
            var salt = new byte[16]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            n.AdminPasswordSalt = Convert.ToBase64String(salt);
            n.AdminPasswordHash = Hash(pw, salt);
            Events.Add("info", "plugin", "In-game admin password changed");
        }

        static string Hash(string pw, byte[] salt)
        {
            using (var k = new Rfc2898DeriveBytes(pw, salt, 100000, HashAlgorithmName.SHA256)) return Convert.ToBase64String(k.GetBytes(32));
        }

        /// <summary>For the plugin's admin login (later): constant-time check against the stored hash.</summary>
        public static bool CheckPassword(string pw)
        {
            var p = P;
            if (string.IsNullOrEmpty(p.AdminPasswordHash) || string.IsNullOrEmpty(pw)) return false;
            byte[] a = Convert.FromBase64String(Hash(pw, Convert.FromBase64String(p.AdminPasswordSalt))), b = Convert.FromBase64String(p.AdminPasswordHash);
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
