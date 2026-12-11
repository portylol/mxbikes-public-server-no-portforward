// MXB Server Manager - monitors and manages an MX Bikes dedicated server.
// Compile with build.bat (uses the .NET Framework 4 C# compiler that ships with Windows).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace MxbManager
{
    // ------------------------------------------------------------------ config
    public class FwRule { public string Ip; public string Note; public long Added; }

    public class Config
    {
        public string ServerDir;
        public string ServerExe = "mxbikes.exe";
        public int PublicPort = 54211;          // port playit.gg forwards to
        public bool RelayEnabled = true;        // run the traffic relay on PublicPort
        public int InternalPort = 54212;        // game listens here when relay is on
        public int WebPort = 8770;
        public bool OpenBrowser = true;          // open the control panel when the manager starts
        public bool CheckUpdates = true;         // ask GitHub for the latest version when the control panel opens (off = only when you click)
        public bool AppWindow = true;            // control panel in its own app window (WebView2) instead of the browser
        public bool HideManagerConsole = false;  // run the manager's console window in the background (tray icon)
        public bool HideServerWindow = false;    // run the dedicated server's window in the background
        public bool AutoStartServer = false;
        public bool AutoPortMap = true;   // open the UDP ports on the router automatically (UPnP / NAT-PMP)
        public string JoinName = "";       // what players call the server (used in the join file / message)
        public string PlayitAddress = "";  // e.g. name.gl.at.ply.gg:12345 - players' direct-connect address
        public string JoinNote = "";       // extra lines for players (mod downloads, Discord link, ...)
        public bool AutoRestart = true;
        public int ScheduledRestartHours = 0;   // 0 = off; restarts only when server is empty
        // Confirmed live on beta21g: commands take the player's NAME. "!kick" = Eject (Admin), "!eject" = Ban (Admin, until restart).
        public string KickCmd = "!kick {name}";
        public string BanCmd = "!eject {name}";
        // Chat templates: {name} {admin} {reason} {type} {length} {expires}. A "|" starts a new chat line.
        public string KickAnnounce = "{name} was kicked by {admin}|Reason: {reason}";
        public string BanAnnounce = "{name} was {type} by {admin}|Reason: {reason}|Expires: {expires}";
        public bool AlwaysAnnounceBans = true;   // show type, length and reason in chat for every ban of an online player
        public int PunishDelaySec = 5;           // seconds between the chat notice and the kick/ban, so the player can read it
        public string DefaultAdmin = "Admin";    // admin name used for console commands (!warn, !tempban, ...)
        // Banned players who try to join: let them in for a few seconds, show why in chat, then remove them.
        // Off = the game refuses them at the door with its own "Banned" screen (blacklist).
        public bool BanNoticeOnJoin = true;
        public string BanJoinMessage = "{name}, you are BANNED by {admin}|Reason: {reason}|Expires: {expires}";
        // Chat only shows on track (not while loading or in the pits), so: wait for loading, repeat the notice
        // so they see it once they ride out, and only remove them after loading is surely done (kicking mid-load hangs their game).
        public int BanNoticeDelaySec = 25;       // wait for their game to finish loading before the message
        public int BanNoticeSeconds = 5;         // time to read the message before they're removed (30 s after joining in total)
        public int BanNoticeRepeatSec = 0;       // 0 = send the message once
        public string PermExpiresText = "1/1/3000";
        public string WhitelistReloadCmd = "!whitelist update";
        public string BlacklistReloadCmd = "!blacklist update";
        public string WhitelistFile = "whitelist.txt";
        public string BlacklistFile = "blacklist.txt";
        public bool BanAlsoBlacklist = true;
        public bool WhitelistOnly = false;       // only players in the whitelist file can join
        public string ModsDir;
        public int FlowIdleSec = 30;
        public int FloodPps = 0;                // 0 = off
        public bool FloodAutoBlock = false;
        public int MaxFlowsPerIp = 0;           // 0 = unlimited
        public int MaxFlows = 0;                // 0 = unlimited
        public bool RelayLocked = false;        // refuse new connections
        public List<string> RelayBlocked = new List<string>();
        public bool RelayAllowOnly = false;
        public List<string> RelayAllowed = new List<string>();
        public List<FwRule> FirewallBlocks = new List<FwRule>();
        public List<string> AlertKeywords = new List<string>();
        public string PlayitLog = @"C:\ProgramData\playit_gg\logs\playitd.log";
        // Warning system (manager-side; the game has no warn command)
        public int WarnLimit = 3;
        public string WarnAction = "ban-temp";  // kick | ban-session | ban-temp | ban-perm
        public int WarnBanMinutes = 1440;
        public int WarnExpireHours = 0;          // 0 = warnings never expire
        public bool WarnResetAfterPunish = true;
        public bool WarnAnnounce = true;
        public string WarnMessage = "WARNING {count}/{limit} for {name} by {admin}: {reason}";
        public string WarnLimitMessage = "{name} reached {limit} warnings";
        public bool DebugLogging = false;
        public int LogRetentionDays = 30;       // 0 = keep forever
        public List<string> LogDisabled = new List<string>();   // log kinds not written to disk (see Log.Kinds)
        public bool TrackRaceStats = false;     // no longer used (race stats were removed); kept so old config files load
        public DiscordConfig Discord = new DiscordConfig();
    }

    public static class U
    {
        public static long Now() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds; }
        public static JavaScriptSerializer Json() { var j = new JavaScriptSerializer(); j.MaxJsonLength = int.MaxValue; j.RecursionLimit = 200; return j; }
        public static string ToJson(object o) { return Json().Serialize(o); }
        public static IPAddress Norm(IPAddress a) { if (a != null && a.IsIPv4MappedToIPv6) return a.MapToIPv4(); return a; }

        public static bool IpMatch(IPAddress ip, string rule)
        {
            if (ip == null || string.IsNullOrWhiteSpace(rule)) return false;
            ip = Norm(ip);
            rule = rule.Trim();
            int slash = rule.IndexOf('/');
            IPAddress net; int bits;
            if (slash < 0) { if (!IPAddress.TryParse(rule, out net)) return false; return Norm(net).Equals(ip); }
            if (!IPAddress.TryParse(rule.Substring(0, slash), out net)) return false;
            if (!int.TryParse(rule.Substring(slash + 1), out bits)) return false;
            net = Norm(net);
            byte[] a = ip.GetAddressBytes(), b = net.GetAddressBytes();
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length && bits > 0; i++, bits -= 8)
            {
                int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
                if ((a[i] & mask) != (b[i] & mask)) return false;
            }
            return true;
        }
        public static bool ValidIpRule(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (!Regex.IsMatch(s, @"^[0-9a-fA-F:.]+(/\d{1,3})?$")) return false;
            IPAddress t; return IPAddress.TryParse(s.Split('/')[0], out t);
        }
        public static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch { return false; }
        }
        public static string Run(string exe, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.CreateNoWindow = true;
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    return o.Trim();
                }
            }
            catch (Exception e) { return "ERROR: " + e.Message; }
        }
    }

    // ------------------------------------------------------------------ events feed
    public class Ev { public long Id; public long T; public string Level; public string Cat; public string Msg; }

    public static class Events
    {
        static readonly List<Ev> list = new List<Ev>();
        static long nextId = 1;
        public static void Add(string level, string cat, string msg)
        {
            Ev ev;
            lock (list)
            {
                ev = new Ev { Id = nextId++, T = U.Now(), Level = level, Cat = cat, Msg = msg };
                list.Add(ev);
                if (list.Count > 3000) list.RemoveRange(0, 500);
            }
            Log.Event(level, cat, msg);
            Raise(ev);
        }
        public static List<Ev> Since(long id) { lock (list) return list.Where(e => e.Id > id).ToList(); }
        public static void Clear() { lock (list) list.Clear(); }
        public static event Action<Ev> Added;   // Discord / webhooks
        internal static void Raise(Ev e) { var h = Added; if (h != null) try { h(e); } catch { } }
    }

    // ------------------------------------------------------------------ log files (also echoed to this console window)
    //   events-DATE.log   every manager event (server, players, relay, firewall, config, alerts)
    //   errors-DATE.log   errors, alerts and caught exceptions only
    //   network-DATE.log  relay connections opened/closed with traffic totals, blocks, drops, firewall, TCP closes
    //   debug-DATE.log    detailed internals, only when DebugLogging is on in Settings
    //   traffic-DATE.csv  one row per minute: traffic, connections, players, PC network, CPU
    //   console-DATE.log  the game server's own console (written by ServerLog)
    public static class Log
    {
        static readonly object lk = new object();
        public static string Dir;
        static readonly HashSet<string> netCats = new HashSet<string> { "relay", "flood", "firewall", "network" };

        public static void Init(string managerDir)
        {
            Dir = Path.Combine(managerDir, "logs");
            Directory.CreateDirectory(Dir);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Error("crash", "Unhandled exception: " + e.ExceptionObject);
        }

        // every log kind the manager writes, with a short description (used by Settings)
        public static readonly string[][] Kinds = {
            new[] { "events", "Everything the manager does (server, players, relay, config, alerts)" },
            new[] { "errors", "Errors and alerts only" },
            new[] { "network", "Connections opening/closing with traffic totals, blocks, drops, firewall" },
            new[] { "console", "The game server's own console" },
            new[] { "players", "Every join and leave with GUID and time" },
            new[] { "bans", "Every warn, kick, ban, unban and blocked rejoin" },
            new[] { "debug", "Detailed internals for troubleshooting" },
            new[] { "traffic", "One row per minute of traffic stats (CSV, opens in Excel)" },
        };
        public static bool Enabled(string kind)
        {
            var c = Program.Cfg;
            if (c == null) return true;
            if (kind == "debug" && !c.DebugLogging) return false;
            return c.LogDisabled == null || !c.LogDisabled.Contains(kind);
        }

        static string KindOf(string fileName) { int i = fileName.IndexOf('-'); return i > 0 ? fileName.Substring(0, i) : fileName; }

        public static List<object> KindStats()
        {
            var files = Dir != null && Directory.Exists(Dir) ? Directory.GetFiles(Dir).Select(f => new FileInfo(f)).ToList() : new List<FileInfo>();
            return Kinds.Select(k =>
            {
                var mine = files.Where(f => KindOf(f.Name) == k[0]).ToList();
                return (object)new { kind = k[0], about = k[1], enabled = Enabled(k[0]), files = mine.Count, bytes = mine.Sum(f => f.Length) };
            }).ToList();
        }

        // deletes all saved files of one kind ("all" = every kind). Returns how many were deleted.
        public static int Clear(string kind)
        {
            if (Dir == null || !Directory.Exists(Dir)) return 0;
            int n = 0;
            lock (lk)
                foreach (var f in Directory.GetFiles(Dir))
                    if (kind == "all" || KindOf(Path.GetFileName(f)) == kind) { try { File.Delete(f); n++; } catch { } }
            return n;
        }

        public static void Write(string file, string line)
        {
            if (Dir == null || !Enabled(file)) return;
            lock (lk)
            {
                try { File.AppendAllText(Path.Combine(Dir, file + "-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log"), line + Environment.NewLine); } catch { }
            }
        }

        static string Stamp() { return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"); }

        public static void Event(string level, string cat, string msg)
        {
            string line = Stamp() + " " + level.ToUpper().PadRight(5) + " [" + cat + "] " + msg;
            Con.Write(level == "error" || level == "alert" ? ConsoleColor.Red : level == "warn" ? ConsoleColor.Yellow : netCats.Contains(cat) ? ConsoleColor.Cyan : ConsoleColor.Gray, line.Substring(11));
            Write("events", line);
            if (level == "error" || level == "alert") Write("errors", line);
            if (netCats.Contains(cat)) Write("network", line);
        }

        public static void Error(string cat, string msg) { Events.Add("error", cat, msg); }

        public static void Debug(string cat, string msg)
        {
            if (Program.Cfg == null || !Program.Cfg.DebugLogging || !Enabled("debug")) return;
            string line = Stamp() + " DEBUG [" + cat + "] " + msg;
            Con.Write(ConsoleColor.DarkGray, line.Substring(11));
            Write("debug", line);
        }

        public static void TrafficRow(string row)
        {
            if (Dir == null || !Enabled("traffic")) return;
            lock (lk)
            {
                try
                {
                    string p = Path.Combine(Dir, "traffic-" + DateTime.Now.ToString("yyyy-MM-dd") + ".csv");
                    if (!File.Exists(p)) File.WriteAllText(p, "time,players_to_server_kbps_avg,server_to_players_kbps_avg,players_to_server_kbps_peak,server_to_players_kbps_peak,packets_in,packets_out,connections_avg,connections_max,players_online,pc_download_kbps_avg,pc_upload_kbps_avg,server_cpu_avg" + Environment.NewLine);
                    File.AppendAllText(p, row + Environment.NewLine);
                }
                catch { }
            }
        }

        public static void Cleanup(int days)
        {
            if (Dir == null || days <= 0) return;
            try
            {
                foreach (var f in Directory.GetFiles(Dir))
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-days)) { File.Delete(f); }
            }
            catch { }
        }

        public static List<object> Files()
        {
            if (Dir == null || !Directory.Exists(Dir)) return new List<object>();
            return Directory.GetFiles(Dir).Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => (object)new { name = f.Name, size = f.Length, modified = (long)(f.LastWriteTimeUtc - new DateTime(1970, 1, 1)).TotalMilliseconds }).ToList();
        }
    }

    // ------------------------------------------------------------------ win32 helpers
    public static class Win
    {
        [DllImport("user32.dll")] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
        [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);

        /// <summary>The process's top-level window that has an Edit box (the server console), visible or hidden.
        /// Process.MainWindowHandle can't be used: it is 0 while the window is hidden.</summary>
        public static IntPtr ConsoleWindowOf(int pid)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                uint p; GetWindowThreadProcessId(h, out p);
                if (p != pid || GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
                if (FindWindowEx(h, IntPtr.Zero, "Edit", null) == IntPtr.Zero) return true;
                found = h; return false;
            }, IntPtr.Zero);
            return found;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr h, int m, IntPtr w, StringBuilder l, int flags, int timeout, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr h, int m, IntPtr w, string l, int flags, int timeout, out IntPtr result);
        [DllImport("user32.dll")]
        static extern IntPtr SendMessageTimeout(IntPtr h, int m, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);

        const int WM_SETTEXT = 0x0C, WM_GETTEXT = 0x0D, WM_GETTEXTLENGTH = 0x0E, SMTO_ABORTIFHUNG = 2;

        public static string GetText(IntPtr h)
        {
            IntPtr r;
            if (SendMessageTimeout(h, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 2000, out r) == IntPtr.Zero) return null;
            int n = (int)r;
            if (n <= 0) return "";
            var sb = new StringBuilder(n + 2);
            if (SendMessageTimeout(h, WM_GETTEXT, (IntPtr)(n + 1), sb, SMTO_ABORTIFHUNG, 2000, out r) == IntPtr.Zero) return null;
            return sb.ToString();
        }
        public static bool SetText(IntPtr h, string s)
        {
            IntPtr r;
            return SendMessageTimeout(h, WM_SETTEXT, IntPtr.Zero, s, SMTO_ABORTIFHUNG, 2000, out r) != IntPtr.Zero;
        }
        public static void PressEnter(IntPtr h)
        {
            PostMessage(h, 0x0100, (IntPtr)13, (IntPtr)0x001C0001);
            PostMessage(h, 0x0102, (IntPtr)13, (IntPtr)0x001C0001);
            PostMessage(h, 0x0101, (IntPtr)13, unchecked((IntPtr)(int)0xC01C0001));
        }
    }

    // ------------------------------------------------------------------ console log & players
    public class LogLine { public long Id; public long T; public string Cat; public string Text; }

    public class OnlinePlayer
    {
        public int Num; public string Name; public string Guid; public string Addr; public long Joined; public bool Spectator;
    }

    public class PlayerRecord
    {
        public string Guid; public List<string> Names = new List<string>(); public long FirstSeen; public long LastSeen;
        public int Joins; public long TotalSeconds; public string LastAddr; public string Notes = "";
        public int Kicks; public int Bans; public string LastLeaveReason;
        public string BanReason; public long BannedAt;
        public string BanType;      // null, "session" (until restart), "temp", "perm"
        public long BanUntil;       // temp bans: epoch ms
        public string BanBy;        // admin who banned them
        public int BlockedJoins;    // times they tried to join while banned
        public string DiscordId; public string DiscordName; public long LinkedAt;
        public bool RoleWhitelisted;   // added to the whitelist because of a Discord role (removed again when the role goes)   // linked Discord account (/link)
        public List<Sanction> Sanctions = new List<Sanction>();
        public List<NameUse> NameHistory = new List<NameUse>();
        public List<SessionRec> Sessions = new List<SessionRec>();
    }

    public class NameUse { public string Name; public long First; public long Last; public int Count; }

    public class SessionRec
    {
        public long Join; public long Leave; public string Name; public int Num; public bool Spectator; public string Reason;
        public long BytesIn; public long BytesOut;
    }

    // Action: warn, kick, ban-session, ban-temp, ban-perm, unban, unwarn, game-kick, game-ban, cheat
    // Source: manager (UI/console), auto (warning limit / expiry), in-game admin, game (polls, ping, anti-cheat)
    public class Sanction
    {
        public string Id; public long T; public string Action; public string Reason; public string Name; public string Guid;
        public string Source; public long Minutes; public long Until; public bool Cleared;
        public string By; public long Seconds;   // admin name; exact temp-ban length
    }

    public static class ServerLog
    {
        static readonly List<LogLine> lines = new List<LogLine>();
        static long nextId = 1;
        static string logDir;
        public static readonly Dictionary<int, OnlinePlayer> Online = new Dictionary<int, OnlinePlayer>();
        public static Dictionary<string, PlayerRecord> History = new Dictionary<string, PlayerRecord>();
        public static string Session = "";
        public static string CurrentTrack;
        public static event Action<string, string> LineAdded;   // category, text (Discord logging)
        public static int ReportedClients = -1;
        static string historyFile;
        static bool historyDirty;

        static readonly Regex reConn = new Regex(@"^(Connection|Spectator Join): (\d+) (.*) GUID: (\S+) - (.*)$");
        static readonly Regex reSpec = new Regex(@"^Spectator: (.*) GUID: (\S+) - (.*)$");
        static readonly Regex reLeave = new Regex(@"^(Disconnection|Drop \([^)]*\)|Eject \([^)]*\)|Ban \([^)]*\)[^:]*): (?:(\d+) )?(.*) - (.*)$");
        static readonly Regex reClients = new Regex(@"^Clients: (\d+)");
        static readonly Regex reSession = new Regex(@"^(Waiting - |[A-Za-z0-9 -]+: (In Progress|Complete)|Red Flag)");
        static readonly Regex reInfo = new Regex(@"^(Session name|Password|Admin password|Max clients|Bandwidth|Max Ping|Location|Rating class|Name|Track|Category|Practice|Pre-Qualify|Qualify Practice|Qualify|Warmup|Race\d?|Quick Race|Conditions|Air Temperature|Results exported|Replay recorded)\b");

        public static void Init(string managerDir)
        {
            logDir = Path.Combine(managerDir, "logs");
            Directory.CreateDirectory(logDir);
            historyFile = Path.Combine(managerDir, "players.json");
            try { if (File.Exists(historyFile)) History = U.Json().Deserialize<Dictionary<string, PlayerRecord>>(File.ReadAllText(historyFile)) ?? new Dictionary<string, PlayerRecord>(); }
            catch (Exception e) { Events.Add("warn", "players", "Could not read players.json: " + e.Message); }
            // upgrade records saved by older versions
            foreach (var r in History.Values)
            {
                if (r.Names == null) r.Names = new List<string>();
                if (r.Sanctions == null) r.Sanctions = new List<Sanction>();
                if (r.Sessions == null) r.Sessions = new List<SessionRec>();
                if (r.NameHistory == null) r.NameHistory = new List<NameUse>();
                if (r.NameHistory.Count == 0) foreach (var n in r.Names) r.NameHistory.Add(new NameUse { Name = n, First = r.FirstSeen, Last = r.LastSeen, Count = 1 });
                foreach (var s in r.Sanctions) { if (s.Id == null) s.Id = System.Guid.NewGuid().ToString("N").Substring(0, 10); if (s.Guid == null) s.Guid = r.Guid; if (s.Source == null) s.Source = "manager"; if (s.Action == "ban") s.Action = "ban-perm"; if (s.Action == "ban (until restart)") s.Action = "ban-session"; }
                if (r.BannedAt > 0 && r.BanType == null) r.BanType = "perm";
            }
        }

        public static PlayerRecord GetRecord(string guid) { lock (lines) { PlayerRecord r; return guid != null && History.TryGetValue(guid, out r) ? r : null; } }
        public static void MarkDirty() { lock (lines) historyDirty = true; }
        public static object Sync { get { return lines; } }

        public static void AddSessionTraffic(string name, long bytesIn, long bytesOut)
        {
            if (name == null) return;
            lock (lines)
            {
                foreach (var r in History.Values)
                {
                    var s = r.Sessions.LastOrDefault(x => x.Name == name && (x.Leave == 0 || U.Now() - x.Leave < 180000));
                    if (s != null) { s.BytesIn += bytesIn; s.BytesOut += bytesOut; historyDirty = true; return; }
                }
            }
        }

        public static void SaveHistoryIfDirty()
        {
            string json = null;
            lock (lines) { if (!historyDirty) return; historyDirty = false; json = U.ToJson(History); }
            try { File.WriteAllText(historyFile + ".tmp", json); if (File.Exists(historyFile)) File.Delete(historyFile); File.Move(historyFile + ".tmp", historyFile); } catch { }
        }

        public static void ServerStopped()
        {
            lock (lines)
            {
                foreach (var p in Online.Values) CloseSession(p, "Server stopped");
                Online.Clear();
                ReportedClients = -1;
                Session = "";
                // "until restart" bans end when the server process ends
                foreach (var r in History.Values.Where(x => x.BanType == "session"))
                {
                    r.BanType = null; r.BanReason = null; r.BannedAt = 0;
                    var un = new Sanction { Id = NewId(), T = U.Now(), Action = "unban", Reason = "Ban lasted until server restart", Name = r.Names.LastOrDefault(), Guid = r.Guid, Source = "auto" };
                    r.Sanctions.Add(un);
                    historyDirty = true;
                    try { DiscordBot.OnSanction(un); } catch { }
                }
            }
        }

        public static string NewId() { return System.Guid.NewGuid().ToString("N").Substring(0, 10); }

        // True while re-reading the console text of a server that was already running when the manager started.
        // Those lines were handled by the previous manager run, so they only rebuild the online list.
        public static bool Replaying;
        public static void EndReplay()
        {
            lock (lines)
            {
                Replaying = false;
                var onlineGuids = new HashSet<string>(Online.Values.Select(p => p.Guid));
                foreach (var p in Online.Values.ToList())
                {
                    PlayerRecord r;
                    var last = p.Guid != null && History.TryGetValue(p.Guid, out r) ? r.Sessions.LastOrDefault() : null;
                    if (last != null && last.Leave == 0)
                    {
                        p.Joined = last.Join; if (last.Name != p.Name) last.Name = p.Name;
                        PlayerRecord br;
                        if (History.TryGetValue(p.Guid, out br) && br.BanType != null) { var pp = p; ThreadPool.QueueUserWorkItem(delegate { Punish.EnforceOnJoin(pp); }); }
                    }
                    else Remember(p);   // joined while the manager was closed
                }
                // players whose session was still open but who left while the manager was closed
                foreach (var r in History.Values)
                {
                    var last = r.Sessions.LastOrDefault();
                    if (last == null || last.Leave != 0 || onlineGuids.Contains(r.Guid)) continue;
                    last.Leave = Math.Max(last.Join, r.LastSeen); last.Reason = "left while the manager was closed";
                    historyDirty = true;
                }
            }
        }

        static void CloseSession(OnlinePlayer p, string reason)
        {
            PlayerRecord r;
            if (p.Guid != null && History.TryGetValue(p.Guid, out r))
            {
                r.TotalSeconds += Math.Max(0, (U.Now() - p.Joined) / 1000);
                r.LastSeen = U.Now();
                r.LastLeaveReason = reason;
                var s = r.Sessions.LastOrDefault(x => x.Leave == 0 && x.Name == p.Name);
                if (s != null) { s.Leave = U.Now(); s.Reason = reason; }
                if (Punish.WasEnforced(p.Guid))
                {
                    // removed by the manager because they're still banned - not a new kick
                    if (s != null) s.Reason = "Removed: still banned";
                    r.LastLeaveReason = "Removed: still banned";
                    historyDirty = true;
                    Log.Write("players", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " LEAVE #" + p.Num + " " + p.Name + " GUID " + p.Guid + ": removed, still banned");
                    return;
                }
                if (reason.StartsWith("Ban")) r.Bans++;
                if (reason.StartsWith("Eject")) r.Kicks++;
                // record removals the manager didn't cause (polls, ping, anti-cheat, an admin in game chat)
                if (reason.StartsWith("Ban") || reason.StartsWith("Eject") || reason.Contains("Cheat"))
                {
                    bool ours = r.Sanctions.Any(x => (x.Source == "manager" || x.Source == "auto" || x.Source == "discord" || x.Source == "in-game") && U.Now() - x.T < 15000 && x.Action != "warn");
                    if (!ours)
                    {
                        bool admin = reason.Contains("(Admin)");
                        string action = reason.Contains("Cheat") ? "cheat" : reason.StartsWith("Ban") ? (admin ? "ban-session" : "game-ban") : (admin ? "kick" : "game-kick");
                        r.Sanctions.Add(new Sanction { Id = NewId(), T = U.Now(), Action = action, Reason = reason, Name = p.Name, Guid = p.Guid, Source = admin ? "in-game admin" : "game" });
                        if (action == "ban-session" || action == "game-ban") { r.BanType = "session"; r.BanReason = reason; r.BannedAt = U.Now(); }
                        Log.Write("bans", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + action.ToUpper() + " " + p.Name + " (GUID " + p.Guid + ") by " + (admin ? "in-game admin" : "the game") + ": " + reason);
                    }
                }
                historyDirty = true;
            }
            Log.Write("players", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " LEAVE #" + p.Num + " " + p.Name + " GUID " + p.Guid + " after " + Math.Max(0, (U.Now() - p.Joined) / 1000) + "s: " + reason);
        }

        public static void Add(string text, string forcedCat)
        {
            text = text.TrimEnd('\r');
            if (text.Length == 0) return;
            string cat = forcedCat ?? Classify(text);
            var ln = new LogLine { T = U.Now(), Cat = cat, Text = text };
            lock (lines)
            {
                ln.Id = nextId++;
                lines.Add(ln);
                if (lines.Count > 20000) lines.RemoveRange(0, 2000);
                Track(text, cat);
            }
            Log.Write("console", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + cat + "] " + text);
            Con.Write(cat == "join" ? ConsoleColor.Green : cat == "ban" || cat == "kick" || cat == "cheat" ? ConsoleColor.Red : cat == "chat" ? ConsoleColor.Cyan : ConsoleColor.White, DateTime.Now.ToString("HH:mm:ss.fff") + " GAME  [" + cat + "] " + text);
            if (Replaying) return;   // old lines re-read after the manager restarted: already handled last time
            var lh = LineAdded; if (lh != null) try { lh(cat, text); } catch { }
            if (cat == "ban" || cat == "kick" || cat == "cheat") Events.Add("warn", "game", text);
            foreach (var k in Program.Cfg.AlertKeywords)
                if (!string.IsNullOrWhiteSpace(k) && text.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) { Events.Add("alert", "keyword", "\"" + k + "\" seen: " + text); break; }
        }

        static string Classify(string t)
        {
            if (t.StartsWith("!")) return "command";
            if (reConn.IsMatch(t) || reSpec.IsMatch(t)) return "join";
            if (t.StartsWith("GUID spoofing")) return "cheat";
            var m = reLeave.Match(t);
            if (m.Success)
            {
                string r = m.Groups[1].Value;
                if (r.Contains("Cheat")) return "cheat";
                if (r.StartsWith("Ban")) return "ban";
                if (r.StartsWith("Eject")) return "kick";
                return "leave";
            }
            if (reClients.IsMatch(t)) return "clients";
            if (reSession.IsMatch(t) || t.StartsWith("====") || t.EndsWith(" weather") || t == "Rainy conditions") return "session";
            if (reInfo.IsMatch(t)) return "system";
            if (Regex.IsMatch(t, @"^[^:]{1,40}: .+") && !t.StartsWith("Session name") && !t.Contains("password")) return "chat";
            return "system";
        }

        static void Track(string t, string cat)
        {
            Match m;
            if ((m = reConn.Match(t)).Success)
            {
                var p = new OnlinePlayer { Num = int.Parse(m.Groups[2].Value), Name = m.Groups[3].Value, Guid = m.Groups[4].Value, Addr = m.Groups[5].Value.Trim(), Joined = U.Now(), Spectator = m.Groups[1].Value.StartsWith("Spectator") };
                Online[p.Num] = p;
                if (!Replaying) Remember(p);
                return;
            }
            if ((m = reSpec.Match(t)).Success)
            {
                var p = new OnlinePlayer { Num = -1000 - Online.Count, Name = m.Groups[1].Value, Guid = m.Groups[2].Value, Addr = m.Groups[3].Value.Trim(), Joined = U.Now(), Spectator = true };
                Online[p.Num] = p;
                if (!Replaying) Remember(p);
                return;
            }
            if ((m = reLeave.Match(t)).Success)
            {
                OnlinePlayer found = null;
                int num;
                if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out num) && Online.ContainsKey(num)) found = Online[num];
                if (found == null) found = Online.Values.FirstOrDefault(x => x.Name == m.Groups[3].Value);
                if (found != null) { if (!Replaying) CloseSession(found, m.Groups[1].Value); Online.Remove(found.Num); }
                return;
            }
            if ((m = reClients.Match(t)).Success) { ReportedClients = int.Parse(m.Groups[1].Value); return; }
            if (t.StartsWith("Track: ")) { CurrentTrack = t.Substring(7).Trim(); return; }
            if (cat == "session" && reSession.IsMatch(t)) Session = t;
        }

        static void Remember(OnlinePlayer p)
        {
            PlayerRecord r;
            if (!History.TryGetValue(p.Guid, out r)) { r = new PlayerRecord { Guid = p.Guid, FirstSeen = U.Now() }; History[p.Guid] = r; Events.Add("info", "players", "New player: " + p.Name + " (GUID " + p.Guid + ")"); }
            bool renamed = r.Names.Count > 0 && !r.Names.Contains(p.Name);
            if (!r.Names.Contains(p.Name)) r.Names.Add(p.Name);
            else { r.Names.Remove(p.Name); r.Names.Add(p.Name); }   // latest name last
            var nu = r.NameHistory.FirstOrDefault(x => x.Name == p.Name);
            if (nu == null) { nu = new NameUse { Name = p.Name, First = U.Now() }; r.NameHistory.Add(nu); }
            nu.Last = U.Now(); nu.Count++;
            if (renamed) Events.Add("warn", "players", "Name change: GUID " + p.Guid + " joined as \"" + p.Name + "\" (previously " + string.Join(", ", r.Names.Where(n => n != p.Name)) + ")");
            r.LastSeen = U.Now(); r.Joins++; r.LastAddr = p.Addr;
            r.Sessions.Add(new SessionRec { Join = U.Now(), Name = p.Name, Num = p.Num, Spectator = p.Spectator });
            if (r.Sessions.Count > 500) r.Sessions.RemoveAt(0);
            historyDirty = true;
            Log.Write("players", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " JOIN  #" + p.Num + " " + p.Name + " GUID " + p.Guid + (p.Spectator ? " (spectator)" : ""));
            try { Links.OnJoin(p); } catch (Exception e) { Log.Error("links", e.Message); }   // finishes a waiting Discord /link
            if (r.BanType == null && (Program.Cfg.WhitelistOnly || (Program.Cfg.Discord != null && Program.Cfg.Discord.RequireLink))) { var wp = p; ThreadPool.QueueUserWorkItem(delegate { Punish.EnforceAccess(wp); }); }
            if (r.BanType != null)
            {
                if (Program.Cfg.BanNoticeOnJoin || r.BanType == "session") { var pp = p; ThreadPool.QueueUserWorkItem(delegate { Punish.EnforceOnJoin(pp); }); }
                else Events.Add("alert", "players", "Banned player " + p.Name + " (GUID " + p.Guid + ") got in - check that server.ini has blacklist=" + Program.Cfg.BlacklistFile + " under [connection]");
            }
        }

        public static List<LogLine> Since(long id, int max)
        {
            lock (lines)
            {
                var r = lines.Where(l => l.Id > id).ToList();
                if (r.Count > max) r = r.Skip(r.Count - max).ToList();
                return r;
            }
        }
        public static List<OnlinePlayer> OnlineList() { lock (lines) return Online.Values.OrderBy(p => p.Num).ToList(); }
        public static List<PlayerRecord> HistoryList() { lock (lines) return History.Values.OrderByDescending(p => p.LastSeen).ToList(); }
        public static void SetNote(string guid, string note)
        {
            lock (lines) { PlayerRecord r; if (History.TryGetValue(guid, out r)) { r.Notes = note ?? ""; historyDirty = true; } }
        }
        // seconds: exact temp-ban length (0 for everything else). by: admin name.
        public static Sanction RecordSanction(string guid, string name, string action, string reason, string source, long seconds, string by = null)
        {
            long minutes = seconds > 0 ? (seconds + 59) / 60 : 0;
            Sanction s = null;
            lock (lines)
            {
                PlayerRecord r;
                if (guid != null && !History.TryGetValue(guid, out r)) { r = new PlayerRecord { Guid = guid, FirstSeen = U.Now(), LastSeen = U.Now() }; if (name != null) { r.Names.Add(name); r.NameHistory.Add(new NameUse { Name = name, First = U.Now(), Last = U.Now(), Count = 0 }); } History[guid] = r; }
                if (guid != null && History.TryGetValue(guid, out r))
                {
                    s = new Sanction { Id = NewId(), T = U.Now(), Action = action, Reason = reason, Name = name ?? r.Names.LastOrDefault(), Guid = guid, Source = source ?? "manager", Minutes = minutes, Seconds = seconds, Until = seconds > 0 ? U.Now() + seconds * 1000 : 0, By = by };
                    r.Sanctions.Add(s);
                    if (action.StartsWith("ban-")) { r.BanReason = reason; r.BannedAt = U.Now(); r.BanType = action.Substring(4); r.BanUntil = s.Until; r.BanBy = by; }
                    if (action == "unban") { r.BanReason = null; r.BannedAt = 0; r.BanType = null; r.BanUntil = 0; r.BanBy = null; foreach (var x in r.Sanctions.Where(x => x.Action.StartsWith("ban-") && !x.Cleared)) x.Cleared = true; }
                    historyDirty = true;
                }
            }
            string label = action == "ban-temp" ? "TEMP BAN (" + Punish.FormatSeconds(seconds) + ")" : action == "ban-perm" ? "PERMANENT BAN" : action == "ban-session" ? "BAN (until restart)" : action.ToUpper();
            var lr = guid != null ? GetRecord(guid) : null;
            string msg = label + " " + (name ?? "?") + " (GUID " + (guid ?? "?") + (lr != null && !string.IsNullOrEmpty(lr.DiscordId) ? ", Discord " + lr.DiscordId : "") + ")" + (string.IsNullOrEmpty(reason) ? "" : " reason: " + reason) + (string.IsNullOrEmpty(by) ? "" : " by " + by) + (source != null && source != "manager" ? " [" + source + "]" : "");
            Events.Add(action == "unban" || action == "unwarn" ? "info" : "warn", "players", msg);
            Log.Write("bans", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg);
            try { DiscordBot.OnSanction(s); } catch { }   // linked players: Banned role + DM
            return s;
        }

        public static List<Sanction> AllSanctions() { lock (lines) return History.Values.SelectMany(r => r.Sanctions).OrderByDescending(s => s.T).ToList(); }
        public static List<PlayerRecord> BannedPlayers() { lock (lines) return History.Values.Where(r => r.BanType != null).ToList(); }

        public static void ForgetPlayer(string guid) { lock (lines) { if (History.Remove(guid)) historyDirty = true; } }

        // Settings -> Data: wipe one kind of stored data
        public static string ClearData(string what)
        {
            lock (lines)
            {
                switch (what)
                {
                    case "console": lines.Clear(); return "ok";
                    case "players":   // everyone except currently banned players (so bans keep working)
                        foreach (var k in History.Where(kv => kv.Value.BanType == null).Select(kv => kv.Key).ToList()) History.Remove(k);
                        historyDirty = true; return "ok";
                    case "sessions":
                        foreach (var r in History.Values) { r.Sessions.Clear(); r.NameHistory.RemoveAll(n => !r.Names.Contains(n.Name)); r.TotalSeconds = 0; r.Joins = 0; }
                        historyDirty = true; return "ok";
                    case "punishments":   // history only; active bans stay in force
                        foreach (var r in History.Values) { r.Sanctions.RemoveAll(s => !(r.BanType != null && s.Action == "ban-" + r.BanType && !s.Cleared)); r.Kicks = 0; r.Bans = 0; r.BlockedJoins = 0; }
                        historyDirty = true; return "ok";
                    case "notes":
                        foreach (var r in History.Values) r.Notes = "";
                        historyDirty = true; return "ok";
                }
            }
            return "Unknown data type.";
        }
    }

    // ------------------------------------------------------------------ punishments (warn / kick / bans / expiry)
    public static class Punish
    {
        public static string FormatMinutes(long m) { return FormatSeconds(m * 60); }

        public static string FormatSeconds(long s)
        {
            if (s <= 0) return "permanent";
            Func<long, string, string> u = (n, w) => n + " " + w + (n == 1 ? "" : "s");
            if (s % 604800 == 0) return u(s / 604800, "week");
            if (s % 86400 == 0) return u(s / 86400, "day");
            if (s % 3600 == 0) return u(s / 3600, "hour");
            if (s % 60 == 0) return u(s / 60, "minute");
            return u(s, "second");
        }

        // "45s", "30m", "2h", "7d", "1w", "90" (minutes) -> seconds
        public static long ParseDuration(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0;
            var m = Regex.Match(s.Trim().ToLower(), @"^(\d+)\s*(s|sec|secs|second|seconds|m|min|mins|minute|minutes|h|hr|hrs|hour|hours|d|day|days|w|week|weeks)?$");
            if (!m.Success) return -1;
            long n = long.Parse(m.Groups[1].Value);
            string un = m.Groups[2].Value;
            if (un.StartsWith("s")) return n;
            if (un.StartsWith("h")) return n * 3600;
            if (un.StartsWith("d")) return n * 86400;
            if (un.StartsWith("w")) return n * 604800;
            return n * 60;
        }

        static readonly System.Globalization.CultureInfo US = System.Globalization.CultureInfo.GetCultureInfo("en-US");

        // "1/1/3000" for permanent, the local date/time for temp bans, "next server restart" for session bans
        public static string ExpiresText(string banType, long untilMs)
        {
            if (banType == "perm") return Program.Cfg.PermExpiresText;
            if (banType == "session") return "next server restart";
            if (untilMs > 0) return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(untilMs).ToLocalTime().ToString("M/d/yyyy h:mm:ss tt", US);
            return "?";
        }

        public static string TypeText(string banType, long seconds)
        {
            if (banType == "temp") return "temp banned for " + FormatSeconds(seconds);
            if (banType == "perm") return "permanently banned";
            if (banType == "session") return "banned until the server restarts";
            return "banned";
        }

        // Fills a chat template and splits it on "|" into separate chat lines.
        static List<string> Chat(string template, string name, string admin, string reason, string banType, long seconds, long untilMs)
        {
            string t = (template ?? "").Replace("{name}", name ?? "").Replace("{admin}", string.IsNullOrEmpty(admin) ? "an admin" : admin)
                .Replace("{reason}", string.IsNullOrEmpty(reason) ? "no reason given" : reason)
                .Replace("{type}", TypeText(banType, seconds)).Replace("{length}", banType == "temp" ? FormatSeconds(seconds) : banType == "perm" ? "permanent" : "until restart")
                .Replace("{expires}", ExpiresText(banType, untilMs));
            return t.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }
        static void Say(List<string> lines, string cat) { foreach (var l in lines) Server.SendCommand(l, cat); }

        // ---- banned players who try to join: show them why, then remove them
        static readonly Dictionary<string, long> enforced = new Dictionary<string, long>();
        public static bool WasEnforced(string guid)
        {
            if (guid == null) return false;
            lock (enforced) { long t; return enforced.TryGetValue(guid, out t) && U.Now() - t < 120000; }
        }
        public static void EnforceOnJoin(OnlinePlayer p)
        {
            var c = Program.Cfg;
            lock (enforcing) { if (!enforcing.Add(p.Guid)) return; }   // already handling this player
            try { EnforceInner(p); }
            finally { lock (enforcing) enforcing.Remove(p.Guid); }
        }
        static readonly HashSet<string> enforcing = new HashSet<string>();
        static void EnforceInner(OnlinePlayer p)
        {
            var c = Program.Cfg;
            var r = ServerLog.GetRecord(p.Guid);
            if (r == null || r.BanType == null) return;
            if (r.BanType == "temp" && r.BanUntil > 0 && r.BanUntil <= U.Now())
            {
                Unban(p.Guid, "Temporary ban expired", "auto", "Auto");
                return;
            }
            lock (ServerLog.Sync) r.BlockedJoins++;
            ServerLog.MarkDirty();
            int wait = Math.Max(5, Math.Min(120, c.BanNoticeDelaySec)), read = Math.Max(5, Math.Min(120, c.BanNoticeSeconds));
            int total = wait + read;
            Events.Add("warn", "players", "Banned player " + p.Name + " (GUID " + p.Guid + ") tried to join - showing the ban notice, removing in " + total + " s");
            Log.Write("bans", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " REJOIN BLOCKED " + p.Name + " (GUID " + p.Guid + ") " + r.BanType + " ban, expires " + ExpiresText(r.BanType, r.BanUntil));
            long secs = r.BanType == "temp" ? Math.Max(0, (r.BanUntil - r.BannedAt) / 1000) : 0;
            var msg = Chat(c.BanJoinMessage, p.Name, r.BanBy, r.BanReason, r.BanType, secs, r.BanUntil);
            Func<bool> still = () => ServerLog.OnlineList().Any(x => x.Guid == p.Guid);
            long start = U.Now(), end = start + total * 1000L;
            long next = start + wait * 1000L;          // let their game finish loading
            int every = c.BanNoticeRepeatSec;          // 0 = once
            while (U.Now() < end)
            {
                Thread.Sleep(500);
                if (!still()) return;
                if (next > 0 && U.Now() >= next) { Say(msg, "ban"); next = every > 0 ? U.Now() + Math.Max(3, every) * 1000L : 0; }
            }
            var on = ServerLog.OnlineList().FirstOrDefault(x => x.Guid == p.Guid);
            if (on == null) return;
            lock (enforced) enforced[p.Guid] = U.Now();
            Server.SendCommand(c.KickCmd.Replace("{name}", on.Name).Replace("{num}", on.Num.ToString()).Replace("{guid}", on.Guid ?? ""), "ban");
        }

        // Who may stay on the server:
        //  - whitelist-only mode: on the whitelist (or a whitelisted Discord role)
        //  - "require Discord link": linked, and still in your Discord server
        // Players who fail are told why, then removed (same timing as banned players).
        static bool RequireLinkOn() { var d = Program.Cfg.Discord; return d != null && d.RequireLink && d.Enabled && !string.IsNullOrWhiteSpace(d.BotToken) && DiscordBot.Connected; }
        static string AccessProblem(OnlinePlayer p)
        {
            var c = Program.Cfg;
            var rec = ServerLog.GetRecord(p.Guid);
            if (c.WhitelistOnly)
            {
                bool listed = Api.ReadList(GameFiles.SafeServerPath(c.WhitelistFile)).Any(e => p.Guid.Equals(e.Guid, StringComparison.OrdinalIgnoreCase))
                              || Links.HasWhitelistRole(rec) == true;
                if (!listed) return "whitelist";
            }
            if (RequireLinkOn())
            {
                if (rec == null || string.IsNullOrEmpty(rec.DiscordId)) return "link";
                if (DiscordBot.InGuild(rec.DiscordId) == false) return "link";   // null (Discord unreachable) lets them play
            }
            return null;
        }
        public static void EnforceWhitelist(OnlinePlayer p) { EnforceAccess(p); }
        public static void EnforceAccess(OnlinePlayer p)
        {
            var c = Program.Cfg;
            if (p == null || p.Guid == null || (!c.WhitelistOnly && !RequireLinkOn())) return;
            string why = AccessProblem(p);
            if (why == null) { if (Links.RoleWhitelistOn()) ThreadPool.QueueUserWorkItem(delegate { try { Links.SyncRoleWhitelist(); } catch { } }); return; }
            lock (enforcing) { if (!enforcing.Add(p.Guid)) return; }
            try
            {
                int wait = Math.Max(5, Math.Min(120, c.BanNoticeDelaySec)), read = Math.Max(5, Math.Min(120, c.BanNoticeSeconds));
                Events.Add("warn", "players", p.Name + " (GUID " + p.Guid + ") " + (why == "link" ? "hasn't linked a Discord account in your server" : "is not on the whitelist") + " - removing in " + (wait + read) + " s");
                long start = U.Now(), limit = (wait + read) * 1000L, lastCheck = U.Now();
                bool told = false;
                while (U.Now() - start < limit)
                {
                    Thread.Sleep(500);
                    if (!ServerLog.OnlineList().Any(x => x.Guid == p.Guid)) return;
                    if (U.Now() - lastCheck >= 3000)
                    {   // they may finish /link (joining confirmed it) or be whitelisted meanwhile
                        lastCheck = U.Now();
                        string now = AccessProblem(p);
                        if (now == null) { if (Links.RoleWhitelistOn()) Links.SyncRoleWhitelist(); return; }
                        why = now;
                    }
                    if (!told && U.Now() - start >= wait * 1000L)
                    {
                        told = true;
                        var d = c.Discord ?? new DiscordConfig();
                        var T = d.Texts ?? new BotTexts();
                        bool unlinked = string.IsNullOrEmpty((ServerLog.GetRecord(p.Guid) ?? new PlayerRecord()).DiscordId);
                        string msg = why == "link" ? T.RequireLinkChat : Links.RoleWhitelistOn() && unlinked ? T.WhitelistLinkChat : T.WhitelistChat;
                        var v = new Dictionary<string, string> { { "name", p.Name }, { "invite", string.IsNullOrWhiteSpace(d.InviteUrl) ? "our Discord" : d.InviteUrl.Trim() } };
                        foreach (var l in Links.Fill(msg, v).Split('|').Select(x => x.Trim()).Where(x => x.Length > 0)) Server.SendCommand(l, "whitelist");
                    }
                }
                var on = ServerLog.OnlineList().FirstOrDefault(x => x.Guid == p.Guid);
                if (on == null) return;
                lock (enforced) enforced[p.Guid] = U.Now();
                Server.SendCommand(c.KickCmd.Replace("{name}", on.Name).Replace("{num}", on.Num.ToString()).Replace("{guid}", on.Guid ?? ""), "whitelist");
            }
            finally { lock (enforcing) enforcing.Remove(p.Guid); }
        }

        // Notice mode keeps our bans OUT of the game's blacklist (otherwise the game refuses them before we can say why).
        // When the manager closes, they're written back in so banned players stay out while it isn't running.
        public static void SyncBlacklist(bool forceAll)
        {
            var c = Program.Cfg;
            bool include = forceAll || !c.BanNoticeOnJoin;
            bool changed = false;
            var p = GameFiles.SafeServerPath(c.BlacklistFile);
            var current = new HashSet<string>(Api.ReadList(p).Select(e => e.Guid ?? ""), StringComparer.OrdinalIgnoreCase);
            bool any = false;
            foreach (var r in ServerLog.BannedPlayers().Where(x => x.BanType == "temp" || x.BanType == "perm"))
            {
                bool has = current.Contains(r.Guid);
                bool inc = include || DiscordBot.LinkedBanApplies(r.Guid);   // linked players are refused at the door and told on Discord
                if (inc) any = true;
                if (inc && !has) { if (Api.AddToList(c.BlacklistFile, r.Guid, r.Names.LastOrDefault()) == "ok") changed = true; }
                if (!inc && has) { if (Api.RemoveFromList(c.BlacklistFile, r.Guid) == "ok") changed = true; }
            }
            if (include || any) GameFiles.EnsureIniKey("connection", "blacklist", c.BlacklistFile);
            if (Api.RefreshListNames(c.BlacklistFile)) changed = true;
            if (changed && Server.Running) Server.SendCommand(c.BlacklistReloadCmd, "manager");
        }

        // Finds an online player by race number or name (exact, then case-insensitive, then unique partial match).
        public static OnlinePlayer Find(string who, out string error)
        {
            error = null;
            var online = ServerLog.OnlineList();
            who = (who ?? "").Trim().TrimStart('#');
            int num;
            if (int.TryParse(who, out num)) { var byNum = online.FirstOrDefault(p => p.Num == num); if (byNum != null) return byNum; }
            var exact = online.FirstOrDefault(p => p.Name == who); if (exact != null) return exact;
            var ci = online.Where(p => p.Name.Equals(who, StringComparison.OrdinalIgnoreCase)).ToList(); if (ci.Count == 1) return ci[0];
            var part = online.Where(p => p.Name.IndexOf(who, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (part.Count == 1) return part[0];
            error = part.Count > 1 ? "\"" + who + "\" matches several players: " + string.Join(", ", part.Select(p => "#" + p.Num + " " + p.Name)) : "No online player matches \"" + who + "\".";
            return null;
        }

        static List<string> Fill(string t, string name, string reason, int count, string admin)
        {
            var c = Program.Cfg;
            return (t ?? "").Replace("{name}", name ?? "").Replace("{reason}", string.IsNullOrEmpty(reason) ? "no reason given" : reason)
                .Replace("{admin}", string.IsNullOrEmpty(admin) ? "an admin" : admin)
                .Replace("{count}", count.ToString()).Replace("{limit}", c.WarnLimit.ToString()).Replace("{action}", ActionLabel(c.WarnAction, c.WarnBanMinutes))
                .Split('|').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }

        public static string ActionLabel(string action, long minutes)
        {
            switch (action) { case "kick": return "kicked"; case "ban-session": return "banned until the server restarts"; case "ban-temp": return "banned for " + FormatMinutes(minutes); case "ban-perm": return "banned permanently"; }
            return action;
        }

        public static int ActiveWarnings(PlayerRecord r)
        {
            if (r == null) return 0;
            var c = Program.Cfg;
            long cutoff = c.WarnExpireHours > 0 ? U.Now() - c.WarnExpireHours * 3600000L : 0;
            lock (ServerLog.Sync) return r.Sanctions.Count(s => s.Action == "warn" && !s.Cleared && s.T >= cutoff);
        }

        public static string Warn(string guid, string name, string reason, string source, string by)
        {
            var c = Program.Cfg;
            if (string.IsNullOrEmpty(guid)) return "No GUID for that player.";
            ServerLog.RecordSanction(guid, name, "warn", reason, source, 0, by);
            var rec = ServerLog.GetRecord(guid);
            int count = ActiveWarnings(rec);
            bool online = ServerLog.OnlineList().Any(p => p.Guid == guid);
            if (c.WarnAnnounce && online) Say(Fill(c.WarnMessage, name, reason, count, by), "warn");
            if (c.WarnLimit > 0 && count >= c.WarnLimit)
            {
                if (c.WarnAnnounce && online) Say(Fill(c.WarnLimitMessage, name, reason, count, by), "warn");
                string why = c.WarnLimit + " warnings (latest: " + (string.IsNullOrEmpty(reason) ? "no reason" : reason) + ")";
                string autoBy = "Auto (" + c.WarnLimit + " warnings" + (string.IsNullOrEmpty(by) ? "" : ", last from " + by) + ")";
                string r = c.WarnAction == "kick" ? Kick(guid, name, why, online, "auto", autoBy) : Ban(guid, name, c.WarnAction, c.WarnAction == "ban-temp" ? c.WarnBanMinutes * 60L : 0, why, false, "auto", autoBy);
                if (c.WarnResetAfterPunish && rec != null)
                {
                    lock (ServerLog.Sync) foreach (var s in rec.Sanctions.Where(s => s.Action == "warn")) s.Cleared = true;
                    ServerLog.MarkDirty();
                }
                if (r != "ok") return "Warning saved, but the automatic punishment failed: " + r;
                return "ok:limit";
            }
            return "ok";
        }

        public static string ClearWarnings(string guid, string reason, string by)
        {
            var rec = ServerLog.GetRecord(guid);
            if (rec == null) return "Unknown player.";
            lock (ServerLog.Sync) foreach (var s in rec.Sanctions.Where(s => s.Action == "warn")) s.Cleared = true;
            ServerLog.RecordSanction(guid, rec.Names.LastOrDefault(), "unwarn", reason ?? "Warnings cleared", "manager", 0, by);
            return "ok";
        }

        // Gives the player time to read the chat notice before they're removed.
        static void NoticeDelay()
        {
            int s = Program.Cfg.PunishDelaySec;
            if (s > 0) Thread.Sleep(Math.Min(s, 30) * 1000);
        }

        public static string Kick(string guid, string name, string reason, bool announce, string source, string by)
        {
            var c = Program.Cfg;
            var p = ServerLog.OnlineList().FirstOrDefault(x => x.Guid == guid || (guid == null && x.Name == name));
            if (p == null) return "That player isn't online.";
            ServerLog.RecordSanction(p.Guid, p.Name, "kick", reason, source, 0, by);
            if (announce)
            {
                Say(Chat(c.KickAnnounce, p.Name, by, reason, null, 0, 0), "kick");
                NoticeDelay();
            }
            return Server.SendCommand(c.KickCmd.Replace("{name}", p.Name).Replace("{num}", p.Num.ToString()).Replace("{guid}", p.Guid ?? ""), source);
        }

        // kind: ban-session (until restart), ban-temp (seconds), ban-perm
        public static string Ban(string guid, string name, string kind, long seconds, string reason, bool announce, string source, string by)
        {
            var c = Program.Cfg;
            if (string.IsNullOrEmpty(guid)) return "No GUID for that player.";
            if (kind == "ban-temp" && seconds <= 0) return "A temporary ban needs a duration.";
            var p = ServerLog.OnlineList().FirstOrDefault(x => x.Guid == guid);
            if (p != null) name = p.Name;
            var sanc = ServerLog.RecordSanction(guid, name, kind, reason, source, kind == "ban-temp" ? seconds : 0, by);
            string banType = kind.Substring(4);
            // 1) tell them in chat (type, admin, reason, expiry) and give them a few seconds to read it -
            //    the game's own disconnect screen only ever says "Banned / By admin"
            if (p != null && (announce || c.AlwaysAnnounceBans))
            {
                Say(Chat(c.BanAnnounce, p.Name, by, reason, banType, seconds, sanc != null ? sanc.Until : 0), "ban");
                NoticeDelay();
            }
            // 2) blacklist (so it survives restarts) - unless the manager shows banned players why when they rejoin.
            //    Players with a linked Discord account are always refused at the door: they are told on Discord instead.
            bool viaDiscord = DiscordBot.LinkedBanApplies(guid);
            if (kind != "ban-session" && (!c.BanNoticeOnJoin || viaDiscord))
            {
                if (GameFiles.EnsureIniKey("connection", "blacklist", c.BlacklistFile))
                    Events.Add("info", "config", "Added blacklist=" + c.BlacklistFile + " to server.ini [connection] so the game loads the blacklist on start");
                string r = Api.AddToList(c.BlacklistFile, guid, name);
                if (r != "ok") return r;
                if (Server.Running) Server.SendCommand(c.BlacklistReloadCmd, source);
            }
            if (p != null)
            {
                // Temp/perm bans: the blacklist keeps them out, so just kick - that way an unban works instantly.
                // The game's own ban (!eject) lives in memory until the server process restarts and can't be lifted,
                // so it's only used for "until restart" bans.
                // In notice mode the manager enforces every ban type itself (so even "until restart" bans can show why).
                string cmd = kind == "ban-session" && (!c.BanNoticeOnJoin || viaDiscord) ? c.BanCmd : c.KickCmd;
                string r2 = Server.SendCommand(cmd.Replace("{name}", p.Name).Replace("{num}", p.Num.ToString()).Replace("{guid}", guid), source);
                if (r2 != "ok") return "Recorded, but the in-game ban failed: " + r2;
            }
            return "ok";
        }

        public static string Unban(string guid, string reason, string source, string by)
        {
            var c = Program.Cfg;
            var rec = ServerLog.GetRecord(guid);
            bool listed = Api.ReadList(GameFiles.SafeServerPath(c.BlacklistFile)).Any(e => guid != null && guid.Equals(e.Guid, StringComparison.OrdinalIgnoreCase));
            if (listed)
            {
                string r = Api.RemoveFromList(c.BlacklistFile, guid);
                if (r != "ok") return r;
                if (Server.Running) Server.SendCommand(c.BlacklistReloadCmd, source);
            }
            ServerLog.RecordSanction(guid, rec != null ? rec.Names.LastOrDefault() : null, "unban", reason, source, 0, by);
            return "ok";
        }

        // every few seconds: lift expired temp bans
        public static void Tick()
        {
            foreach (var r in ServerLog.BannedPlayers().Where(x => x.BanType == "temp" && x.BanUntil > 0 && x.BanUntil <= U.Now()))
                Unban(r.Guid, "Temporary ban expired", "auto", "Auto");
        }

        // Manager-side console commands. Returns null if the text isn't one of ours.
        //   !warn <#num|name> [reason]       !unwarn <#num|name>
        //   !tempban <#num|name> <30m|2h|7d> [reason]      !permban <#num|name> [reason]
        public static string HandleCommand(string text)
        {
            var m = Regex.Match(text.Trim(), @"^!(warn|unwarn|tempban|permban)\s+(.+)$", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                if (Regex.IsMatch(text.Trim(), @"^!(warn|unwarn|tempban|permban)\s*$", RegexOptions.IgnoreCase)) return "Usage: !warn <number or name> <reason>, !unwarn <number or name>, !tempban <number or name> <45s|30m|2h|7d> <reason>, !permban <number or name> <reason>";
                return null;
            }
            string cmd = m.Groups[1].Value.ToLower(), rest = m.Groups[2].Value.Trim();
            // target is the first word, or a quoted name
            string who, after;
            var q = Regex.Match(rest, "^\"([^\"]+)\"\\s*(.*)$");
            if (q.Success) { who = q.Groups[1].Value; after = q.Groups[2].Value; }
            else { int sp = rest.IndexOf(' '); who = sp < 0 ? rest : rest.Substring(0, sp); after = sp < 0 ? "" : rest.Substring(sp + 1).Trim(); }
            string err;
            var p = Find(who, out err);
            if (p == null)
            {
                // allow multi-word names: try progressively longer prefixes
                var words = rest.Split(' ');
                for (int i = words.Length; i >= 2 && p == null; i--) { var tryName = string.Join(" ", words.Take(i)); string e2; var pp = Find(tryName, out e2); if (pp != null && pp.Name.Equals(tryName, StringComparison.OrdinalIgnoreCase)) { p = pp; after = string.Join(" ", words.Skip(i)); } }
                if (p == null) return err;
            }
            Events.Add("info", "command", "console: " + text.Trim());
            string by = Program.Cfg.DefaultAdmin;
            switch (cmd)
            {
                case "warn":
                    {
                        if (after.Length == 0) return "A reason is required: !warn " + p.Name + " <reason>";
                        var r = Warn(p.Guid, p.Name, after, "manager", by); return r.StartsWith("ok") ? "ok" : r;
                    }
                case "unwarn": return ClearWarnings(p.Guid, after.Length > 0 ? after : "Warnings cleared", by);
                case "permban":
                    if (after.Length == 0) return "A reason is required: !permban " + p.Name + " <reason>";
                    return Ban(p.Guid, p.Name, "ban-perm", 0, after, true, "manager", by);
                case "tempban":
                    {
                        int sp = after.IndexOf(' ');
                        string dur = sp < 0 ? after : after.Substring(0, sp);
                        long secs = ParseDuration(dur);
                        if (secs <= 0) return "Give a duration like 45s, 30m, 2h or 7d: !tempban " + p.Name + " 2h <reason>";
                        string why = sp < 0 ? "" : after.Substring(sp + 1).Trim();
                        if (why.Length == 0) return "A reason is required: !tempban " + p.Name + " " + dur + " <reason>";
                        return Ban(p.Guid, p.Name, "ban-temp", secs, why, true, "manager", by);
                    }
            }
            return null;
        }
    }

    // ------------------------------------------------------------------ server process control
    public static class Server
    {
        static Process proc;
        static readonly object lk = new object();
        public static bool WantRunning;
        public static int CrashCount;
        public static long StartedAt;
        public static int RunningPort;
        public static double Cpu;
        static TimeSpan lastCpu; static DateTime lastCpuAt;
        static IntPtr outEdit, inEdit;
        static string prevText = "", pending = "";
        static bool replayNext;   // first console read after attaching to an already-running server
        public static bool Hung;
        static long hungSince;
        static long lastScheduledCheck;
        public static string LastError = "";

        public static Process Proc { get { lock (lk) return proc; } }
        public static bool Running { get { var p = Proc; try { return p != null && !p.HasExited; } catch { return false; } } }

        public static void TryAttach()
        {
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT ProcessId, CommandLine, ExecutablePath FROM Win32_Process WHERE Name = '" + Program.Cfg.ServerExe.Replace("'", "") + "'"))
                    foreach (ManagementObject mo in s.Get())
                    {
                        string cl = (mo["CommandLine"] as string) ?? "";
                        var m = Regex.Match(cl, @"-dedicated\s+(\d+)");
                        if (!m.Success) continue;
                        var p = Process.GetProcessById(Convert.ToInt32(mo["ProcessId"]));
                        lock (lk) { proc = p; }
                        RunningPort = int.Parse(m.Groups[1].Value);
                        try { StartedAt = (long)(p.StartTime.ToUniversalTime() - new DateTime(1970, 1, 1)).TotalMilliseconds; } catch { StartedAt = U.Now(); }
                        WantRunning = true;
                        replayNext = true;
                        Events.Add("info", "server", "Attached to running dedicated server (pid " + p.Id + ", port " + RunningPort + ")");
                        if (Program.Cfg.RelayEnabled && RunningPort == Program.Cfg.PublicPort)
                            Events.Add("warn", "server", "Server is running directly on the public port " + RunningPort + ", so the relay cannot start. Restart the server from the manager to enable traffic monitoring.");
                        return;
                    }
            }
            catch (Exception e) { Events.Add("warn", "server", "Attach check failed: " + e.Message); }
        }

        public static string Start()
        {
            lock (lk)
            {
                if (Running) return "Server is already running.";
                var c = Program.Cfg;
                string exe = Path.Combine(c.ServerDir, c.ServerExe);
                if (!File.Exists(exe)) return "Server exe not found: " + exe;
                int port = c.RelayEnabled ? c.InternalPort : c.PublicPort;
                var psi = new ProcessStartInfo(exe, "-dedicated " + port);
                psi.WorkingDirectory = c.ServerDir;
                // ShellExecute so the game does NOT inherit the manager's sockets (web UI + relay ports);
                // otherwise they stay held by mxbikes.exe after the manager closes.
                psi.UseShellExecute = true;
                // start it hidden straight away instead of flashing up first (Tick() keeps it in line with the setting)
                if (c.HideServerWindow) psi.WindowStyle = ProcessWindowStyle.Hidden;
                try { proc = Process.Start(psi); }
                catch (Exception e) { return "Failed to start: " + e.Message; }
                RunningPort = port; StartedAt = U.Now(); WantRunning = true;
                outEdit = inEdit = IntPtr.Zero; prevText = ""; pending = ""; replayNext = false;
                Hung = false;
                ServerLog.ServerStopped();
                Events.Add("info", "server", "Server started (pid " + proc.Id + ", game port " + port + (c.RelayEnabled ? ", public port " + c.PublicPort + " via relay" : "") + ")");
                return "ok";
            }
        }

        public static string Stop(string why)
        {
            Process p;
            lock (lk) { WantRunning = false; p = proc; }
            if (p == null) return "Server is not running.";
            // Kick everyone first: a kick sends the game's own disconnect, so players return to the menu
            // instead of being left on a "ghost" connection to a server that no longer knows them.
            try
            {
                var online = ServerLog.OnlineList().Where(x => !string.IsNullOrEmpty(x.Name)).ToList();
                if (online.Count > 0 && !p.HasExited)
                {
                    SendCommand("Server is " + (why == "restart" || (why ?? "").Contains("restart") ? "restarting" : "shutting down") + " - please rejoin in a minute", "manager");
                    Thread.Sleep(1500);
                    foreach (var pl in online) SendCommand(Program.Cfg.KickCmd.Replace("{name}", pl.Name).Replace("{num}", pl.Num.ToString()).Replace("{guid}", pl.Guid ?? ""), "manager");
                    Thread.Sleep(1500);
                    Events.Add("info", "server", "Kicked " + online.Count + " player(s) before stopping so they are disconnected cleanly");
                }
            }
            catch (Exception e) { Log.Debug("server", "Pre-stop kick failed: " + e.Message); }
            try
            {
                if (!p.HasExited)
                {
                    // 1) the server window's own Quit button (lets the game disconnect players properly)
                    string how = null;
                    try
                    {
                        var quit = Win.FindWindowEx(Window(p), IntPtr.Zero, "Button", "Quit");
                        if (quit != IntPtr.Zero)
                        {
                            Win.PostMessage(quit, 0x00F5 /*BM_CLICK*/, IntPtr.Zero, IntPtr.Zero);
                            if (p.WaitForExit(10000)) how = "Quit button";
                        }
                        else Log.Debug("server", "Quit button not found");
                    }
                    catch (Exception e) { Log.Debug("server", "Quit click failed: " + e.Message); }
                    // 2) close the window, 3) force kill
                    if (how == null) { var w = Window(p); if (w != IntPtr.Zero) Win.PostMessage(w, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero); else p.CloseMainWindow(); if (p.WaitForExit(5000)) how = "window close"; }
                    if (how == null) { p.Kill(); p.WaitForExit(5000); how = "forced kill (players were not notified)"; }
                    Log.Debug("server", "Server process ended via " + how);
                    if (how.StartsWith("forced")) Events.Add("warn", "server", "Server didn't close by itself and was force-killed; connected players may hang until they time out.");
                }
            }
            catch (Exception e) { return "Stop failed: " + e.Message; }
            lock (lk) { proc = null; }
            ServerLog.ServerStopped();
            Events.Add("info", "server", "Server stopped" + (why != null ? " (" + why + ")" : ""));
            return "ok";
        }

        public static string Restart(string why)
        {
            Stop("restart: " + why);
            Thread.Sleep(1500);
            return Start();
        }

        static IntPtr wnd; static int wndPid;
        /// <summary>The server's console window, found once per process (works while it's hidden).</summary>
        static IntPtr Window(Process p)
        {
            if (p == null) return IntPtr.Zero;
            try
            {
                if (wnd != IntPtr.Zero && wndPid == p.Id && Win.IsWindow(wnd)) return wnd;
                var h = Win.ConsoleWindowOf(p.Id);
                if (h != IntPtr.Zero) { wnd = h; wndPid = p.Id; }
                return h;
            }
            catch { return IntPtr.Zero; }
        }

        static void ApplyWindowSetting(Process p, bool hide)
        {
            var h = Window(p);
            if (h == IntPtr.Zero) return;
            bool vis = Win.IsWindowVisible(h);
            if (hide && vis) { Win.ShowWindow(h, 0 /*SW_HIDE*/); Log.Debug("server", "Server window hidden (runs in the background)"); }
            else if (!hide && !vis) { Win.ShowWindow(h, 4 /*SW_SHOWNOACTIVATE*/); Log.Debug("server", "Server window shown"); }
        }

        /// <summary>Called when the manager closes: a hidden server window would otherwise be impossible to reach.</summary>
        public static void ShowWindowOnExit()
        {
            try { var p = Proc; if (p != null && !p.HasExited) ApplyWindowSetting(p, false); } catch { }
        }

        static bool FindEdits()
        {
            var p = Proc;
            if (p == null) return false;
            IntPtr h = Window(p);
            if (h == IntPtr.Zero) return false;
            var e1 = Win.FindWindowEx(h, IntPtr.Zero, "Edit", null);
            if (e1 == IntPtr.Zero) return false;
            var e2 = Win.FindWindowEx(h, e1, "Edit", null);
            outEdit = e1; inEdit = e2;
            Log.Debug("console", "Found server console window " + h + " (output box " + e1 + ", input box " + e2 + ")");
            return true;
        }

        public static string SendCommand(string text, string source)
        {
            if (string.IsNullOrWhiteSpace(text)) return "Empty command.";
            if (!Running) return "Server is not running.";
            text = text.Replace("\r", " ").Replace("\n", " ");
            string err = null;
            lock (lk)
            {
                if ((inEdit == IntPtr.Zero || !Win.IsWindow(inEdit)) && !FindEdits()) err = "Could not find the server console window.";
                else if (inEdit == IntPtr.Zero) err = "Server console has no input box.";
                else if (!Win.SetText(inEdit, text)) err = "Server console is not responding.";
                else
                {
                    // The game sometimes ignores the first Enter; keep pressing until the input box empties.
                    bool sent = false;
                    for (int attempt = 1; attempt <= 4 && !sent; attempt++)
                    {
                        Win.PressEnter(inEdit);
                        for (int w = 0; w < 10 && !sent; w++) { Thread.Sleep(100); string left = Win.GetText(inEdit); sent = left != null && left.Length == 0; }
                        Log.Debug("console", "Enter attempt " + attempt + " for \"" + text + "\": " + (sent ? "accepted" : "still in input box"));
                    }
                    if (!sent) { Win.SetText(inEdit, ""); err = "The server didn't accept the command (it stayed in the input box)."; }
                }
            }
            if (err != null) { Events.Add("error", "command", "Could not send \"" + text + "\": " + err); return err; }
            Events.Add("info", "command", (source ?? "manager") + ": " + text);
            return "ok";
        }

        // called every ~400 ms
        public static void Tick()
        {
            var c = Program.Cfg;
            Process p = Proc;
            bool alive = false;
            try { alive = p != null && !p.HasExited; } catch { }

            if (!alive)
            {
                if (p != null)
                {
                    int code = 0; try { code = p.ExitCode; } catch { }
                    lock (lk) { proc = null; }
                    ServerLog.ServerStopped();
                    if (WantRunning)
                    {
                        CrashCount++;
                        Events.Add("error", "server", "Server process exited unexpectedly (exit code " + code + ")" + (c.AutoRestart ? ", restarting in 5 s" : ""));
                        if (c.AutoRestart) { ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(5000); if (WantRunning && !Running) { lock (lk) { WantRunning = false; } Start(); } }); }
                        else WantRunning = false;
                    }
                }
                return;
            }

            // CPU
            try
            {
                var now = DateTime.UtcNow; var tot = p.TotalProcessorTime;
                if (lastCpuAt != DateTime.MinValue && (now - lastCpuAt).TotalMilliseconds > 900)
                {
                    Cpu = (tot - lastCpu).TotalMilliseconds / (now - lastCpuAt).TotalMilliseconds / Environment.ProcessorCount * 100.0;
                    lastCpu = tot; lastCpuAt = now;
                }
                else if (lastCpuAt == DateTime.MinValue) { lastCpu = tot; lastCpuAt = now; }
            }
            catch { }

            // Show / hide the server window to match the setting
            ApplyWindowSetting(p, c.HideServerWindow);

            // Hang detection (IsHungAppWindow also works while the window is hidden; Process.Responding doesn't)
            try
            {
                var hw = Window(p);
                bool resp = hw == IntPtr.Zero || !Win.IsHungAppWindow(hw);
                if (!resp) { if (hungSince == 0) hungSince = U.Now(); if (!Hung && U.Now() - hungSince > 30000) { Hung = true; Events.Add("error", "server", "Server window has not responded for 30 s"); } }
                else { if (Hung) Events.Add("info", "server", "Server is responding again"); hungSince = 0; Hung = false; }
            }
            catch { }

            // Console text
            if (outEdit == IntPtr.Zero || !Win.IsWindow(outEdit)) { lock (lk) FindEdits(); }
            if (outEdit != IntPtr.Zero)
            {
                string t = Win.GetText(outEdit);
                // The game may be writing while we read, which gives a torn/garbled snapshot.
                // Only use the text once two reads in a row agree.
                if (t != null && t != prevText)
                {
                    Thread.Sleep(30);
                    string t2 = Win.GetText(outEdit);
                    if (t2 != t) t = null;
                }
                if (t != null && t != prevText)
                {
                    string add;
                    bool lost = false;
                    if (t.StartsWith(prevText, StringComparison.Ordinal)) add = t.Substring(prevText.Length);
                    else
                    {
                        // text was trimmed at the top (or changed) - find where we left off using the last complete lines we saw
                        add = null;
                        int lastNl = prevText.LastIndexOf('\n');
                        string done = lastNl >= 0 ? prevText.Substring(0, lastNl + 1) : "";
                        foreach (int len in new[] { 400, 120, 40 })
                        {
                            if (done.Length == 0) break;
                            string tail = done.Length > len ? done.Substring(done.Length - len) : done;
                            int idx = t.LastIndexOf(tail, StringComparison.Ordinal);
                            if (idx >= 0) { add = t.Substring(idx + tail.Length); pending = ""; break; }
                        }
                        if (add == null) { add = t; pending = ""; lost = prevText.Length > 0; }
                    }
                    if (lost) Events.Add("warn", "server", "Lost track of the game console text; re-reading it without re-counting joins or bans");
                    bool replay = (replayNext && prevText.Length == 0) || lost;
                    prevText = t;
                    pending += add;
                    int nl;
                    if (replay) ServerLog.Replaying = true;
                    try
                    {
                        while ((nl = pending.IndexOf('\n')) >= 0)
                        {
                            ServerLog.Add(pending.Substring(0, nl), null);
                            pending = pending.Substring(nl + 1);
                        }
                    }
                    finally
                    {
                        if (replay) { replayNext = false; ServerLog.EndReplay(); }
                    }
                }
            }

            // Scheduled restart (only when empty)
            if (c.ScheduledRestartHours > 0 && U.Now() - lastScheduledCheck > 60000)
            {
                lastScheduledCheck = U.Now();
                if (U.Now() - StartedAt > c.ScheduledRestartHours * 3600000L && ServerLog.OnlineList().Count == 0)
                {
                    Events.Add("info", "server", "Scheduled restart (uptime over " + c.ScheduledRestartHours + " h, server empty)");
                    ThreadPool.QueueUserWorkItem(delegate { Restart("scheduled"); });
                }
            }
        }

        public static object Stats()
        {
            var p = Proc;
            bool alive = false; try { alive = p != null && !p.HasExited; } catch { }
            if (!alive) return new { running = false, wantRunning = WantRunning, crashes = CrashCount };
            long ws = 0, priv = 0; int threads = 0, handles = 0; string title = "";
            try { p.Refresh(); ws = p.WorkingSet64; priv = p.PrivateMemorySize64; threads = p.Threads.Count; handles = p.HandleCount; title = p.MainWindowTitle; } catch { }
            return new
            {
                running = true, wantRunning = WantRunning, pid = p.Id, port = RunningPort, startedAt = StartedAt, uptimeSec = (U.Now() - StartedAt) / 1000,
                cpu = Math.Round(Cpu, 1), workingSet = ws, privateBytes = priv, threads = threads, handles = handles, title = title,
                hung = Hung, crashes = CrashCount, consoleFound = outEdit != IntPtr.Zero
            };
        }
    }

    // ------------------------------------------------------------------ UDP relay (playit -> relay -> game)
    public class Flow
    {
        public string Key; public IPEndPoint Client; public string Ip; public int Port;
        public Socket Up; public int UpPort;
        public long First, Last;
        public long PktIn, PktOut, BytesIn, BytesOut;      // In = player -> server
        public long SecPktIn, SecPktOut, SecBytesIn, SecBytesOut;
        public double BpsIn, BpsOut, PpsIn, PpsOut, PeakBpsIn, PeakBpsOut;
        public volatile bool Closed; public bool Blocked; public string CloseReason;
        public bool Loopback;
        public string PlayerName;
    }

    public class SeriesPoint { public long T; public double InBps, OutBps, InPps, OutPps; public int Flows; public double NetRx, NetTx; public double Cpu; }

    public static class Relay
    {
        static Socket listen;
        static Thread rx;
        static readonly Dictionary<string, Flow> flows = new Dictionary<string, Flow>();
        static readonly List<Flow> closed = new List<Flow>();
        static readonly Dictionary<string, long> blockedEndpoints = new Dictionary<string, long>();
        public static string Error = "";
        public static bool Active;
        public static int Port;
        public static long DropBlocked, DropLocked, DropLimit, DropFlood, DropAllow, TotalFlows;
        public static readonly List<SeriesPoint> Series = new List<SeriesPoint>();
        static volatile bool stopping;
        const int SIO_UDP_CONNRESET = -1744830452;

        public static void Start()
        {
            Stop();
            var c = Program.Cfg;
            if (!c.RelayEnabled) { Error = ""; return; }
            try
            {
                var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                s.DualMode = true;
                try { s.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); } catch { }
                s.ReceiveBufferSize = 4 * 1024 * 1024; s.SendBufferSize = 4 * 1024 * 1024;
                s.Bind(new IPEndPoint(IPAddress.IPv6Any, c.PublicPort));
                listen = s; Port = c.PublicPort; stopping = false; Active = true; Error = "";
                rx = new Thread(RxLoop); rx.IsBackground = true; rx.Name = "relay-rx"; rx.Start();
                Events.Add("info", "relay", "Relay listening on UDP " + c.PublicPort + " -> game port " + c.InternalPort);
            }
            catch (Exception e)
            {
                Active = false;
                Error = "Relay could not bind UDP port " + c.PublicPort + ": " + e.Message + " (is the game or another program already using it?)";
                Events.Add("error", "relay", Error);
            }
        }

        public static void Stop()
        {
            stopping = true;
            Active = false;
            try { if (listen != null) listen.Close(); } catch { }
            listen = null;
            lock (flows) { foreach (var f in flows.Values.ToList()) CloseFlow(f, "relay stopped"); }
        }

        static void CloseFlow(Flow f, string reason)
        {
            if (f.Closed) return;
            f.Closed = true; f.CloseReason = reason;
            try { f.Up.Close(); } catch { }
            flows.Remove(f.Key);
            closed.Add(f);
            if (closed.Count > 300) closed.RemoveAt(0);
            long secs = Math.Max(0, (U.Now() - f.First) / 1000);
            if (f.PlayerName != null) { var pn = f.PlayerName; long bi = f.BytesIn, bo = f.BytesOut; ThreadPool.QueueUserWorkItem(delegate { ServerLog.AddSessionTraffic(pn, bi, bo); }); }
            Events.Add(reason == "idle" || reason == "relay stopped" ? "info" : "warn", "relay",
                "Connection closed: " + f.Key + (f.PlayerName != null ? " (player " + f.PlayerName + ")" : "") + " reason=" + reason +
                " duration=" + secs + "s in=" + f.BytesIn + "B/" + f.PktIn + "pkts out=" + f.BytesOut + "B/" + f.PktOut + "pkts" +
                " peak_in=" + Math.Round(f.PeakBpsIn / 1000, 1) + "kbps peak_out=" + Math.Round(f.PeakBpsOut / 1000, 1) + "kbps");
        }

        static long lastDropLog;
        static void Dropped(string why, string key)
        {
            if (U.Now() - lastDropLog > 2000) { lastDropLog = U.Now(); Log.Debug("relay", "Dropped packet from " + key + " (" + why + ")"); }
        }

        // per-minute aggregation for traffic-DATE.csv
        static int aggN; static double aggIn, aggOut, aggPeakIn, aggPeakOut, aggPktIn, aggPktOut, aggFlows, aggFlowsMax, aggRx, aggTx, aggCpu;
        static long lastDropTotal; static long aggMinute = -1;

        static void RxLoop()
        {
            var buf = new byte[65536];
            var s = listen;
            while (!stopping)
            {
                EndPoint ep = new IPEndPoint(IPAddress.IPv6Any, 0);
                int n;
                try { n = s.ReceiveFrom(buf, ref ep); }
                catch (SocketException) { if (stopping) break; continue; }
                catch (ObjectDisposedException) { break; }
                var iep = (IPEndPoint)ep;
                var ip = U.Norm(iep.Address);
                string key = ip + ":" + iep.Port;
                Flow f;
                lock (flows)
                {
                    if (!flows.TryGetValue(key, out f))
                    {
                        var c = Program.Cfg;
                        long until;
                        if (blockedEndpoints.TryGetValue(key, out until) && until > U.Now()) { DropBlocked++; Dropped("blocked connection", key); continue; }
                        if (c.RelayBlocked.Any(r => U.IpMatch(ip, r))) { DropBlocked++; Dropped("blocked IP", key); continue; }
                        if (c.RelayAllowOnly && !c.RelayAllowed.Any(r => U.IpMatch(ip, r))) { DropAllow++; Dropped("not on allow list", key); continue; }
                        if (c.RelayLocked) { DropLocked++; Dropped("server locked", key); continue; }
                        if (c.MaxFlows > 0 && flows.Count >= c.MaxFlows) { DropLimit++; Dropped("max connections", key); continue; }
                        if (c.MaxFlowsPerIp > 0 && flows.Values.Count(x => x.Ip == ip.ToString()) >= c.MaxFlowsPerIp && !IPAddress.IsLoopback(ip)) { DropLimit++; Dropped("max per IP", key); continue; }
                        try
                        {
                            var up = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                            try { up.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); } catch { }
                            up.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                            up.Connect(new IPEndPoint(IPAddress.Loopback, c.InternalPort));
                            f = new Flow { Key = key, Client = new IPEndPoint(iep.Address, iep.Port), Ip = ip.ToString(), Port = iep.Port, Up = up, UpPort = ((IPEndPoint)up.LocalEndPoint).Port, First = U.Now(), Loopback = IPAddress.IsLoopback(ip) };
                            flows[key] = f; TotalFlows++;
                            var t = new Thread(UpLoop); t.IsBackground = true; t.Name = "relay-up-" + key; t.Start(f);
                            Events.Add("info", "relay", "New connection " + key + (f.Loopback ? " (via playit tunnel)" : "") + " -> local port " + f.UpPort);
                        }
                        catch (Exception e) { Events.Add("error", "relay", "Could not open upstream for " + key + ": " + e.Message); continue; }
                    }
                }
                if (f.Blocked) { DropFlood++; Dropped("blocked connection", key); continue; }
                f.Last = U.Now();
                Interlocked.Increment(ref f.PktIn); Interlocked.Add(ref f.BytesIn, n);
                Interlocked.Increment(ref f.SecPktIn); Interlocked.Add(ref f.SecBytesIn, n);
                try { f.Up.Send(buf, 0, n, SocketFlags.None); } catch (Exception e) { Log.Debug("relay", "Forward to game failed for " + key + ": " + e.Message); }
            }
        }

        static void UpLoop(object o)
        {
            var f = (Flow)o;
            var buf = new byte[65536];
            while (!f.Closed)
            {
                int n;
                try { n = f.Up.Receive(buf); }
                catch (SocketException) { if (f.Closed) break; continue; }
                catch (ObjectDisposedException) { break; }
                if (f.Blocked) continue;
                Interlocked.Increment(ref f.PktOut); Interlocked.Add(ref f.BytesOut, n);
                Interlocked.Increment(ref f.SecPktOut); Interlocked.Add(ref f.SecBytesOut, n);
                f.Last = U.Now();
                var s = listen;
                try { if (s != null) s.SendTo(buf, 0, n, SocketFlags.None, f.Client); } catch (Exception e) { Log.Debug("relay", "Send to player failed for " + f.Key + ": " + e.Message); }
            }
        }

        // called once per second
        public static void Sample(double netRx, double netTx)
        {
            var c = Program.Cfg;
            double inB = 0, outB = 0, inP = 0, outP = 0; int count;
            var players = ServerLog.OnlineList();
            lock (flows)
            {
                foreach (var f in flows.Values.ToList())
                {
                    var pl = players.FirstOrDefault(p => p.Addr != null && p.Addr.EndsWith(":" + f.UpPort));
                    if (pl != null && f.PlayerName != pl.Name) { f.PlayerName = pl.Name; Events.Add("info", "relay", "Connection " + f.Key + " is player " + pl.Name + " (#" + pl.Num + ", GUID " + pl.Guid + ")"); }
                    f.BpsIn = Interlocked.Exchange(ref f.SecBytesIn, 0) * 8;
                    f.BpsOut = Interlocked.Exchange(ref f.SecBytesOut, 0) * 8;
                    f.PpsIn = Interlocked.Exchange(ref f.SecPktIn, 0);
                    f.PpsOut = Interlocked.Exchange(ref f.SecPktOut, 0);
                    f.PeakBpsIn = Math.Max(f.PeakBpsIn, f.BpsIn); f.PeakBpsOut = Math.Max(f.PeakBpsOut, f.BpsOut);
                    inB += f.BpsIn; outB += f.BpsOut; inP += f.PpsIn; outP += f.PpsOut;
                    if (c.FloodPps > 0 && f.PpsIn > c.FloodPps && !f.Blocked)
                    {
                        Events.Add("alert", "flood", "Connection " + f.Key + " sent " + f.PpsIn + " packets/s (limit " + c.FloodPps + ")" + (c.FloodAutoBlock ? " - blocked for 10 min" : ""));
                        if (c.FloodAutoBlock) { f.Blocked = true; blockedEndpoints[f.Key] = U.Now() + 600000; CloseFlow(f, "flood"); }
                    }
                    if (U.Now() - Math.Max(f.Last, f.First) > c.FlowIdleSec * 1000L) CloseFlow(f, "idle");
                }
                count = flows.Count;
                foreach (var k in blockedEndpoints.Where(kv => kv.Value < U.Now()).Select(kv => kv.Key).ToList()) blockedEndpoints.Remove(k);
            }
            lock (Series)
            {
                Series.Add(new SeriesPoint { T = U.Now(), InBps = inB, OutBps = outB, InPps = inP, OutPps = outP, Flows = count, NetRx = netRx, NetTx = netTx, Cpu = Math.Round(Server.Cpu, 1) });
                if (Series.Count > 3600) Series.RemoveAt(0);
            }

            // per-minute CSV row + drop summary
            long minute = U.Now() / 60000;
            if (aggMinute < 0) aggMinute = minute;
            if (minute != aggMinute && aggN > 0)
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                Func<double, string> k = v => (v / 1000).ToString("0.0", inv);
                Log.TrafficRow(DateTime.Now.AddMinutes(-1).ToString("yyyy-MM-dd HH:mm") + "," + k(aggIn / aggN) + "," + k(aggOut / aggN) + "," + k(aggPeakIn) + "," + k(aggPeakOut) + "," +
                    aggPktIn.ToString("0", inv) + "," + aggPktOut.ToString("0", inv) + "," + (aggFlows / aggN).ToString("0.0", inv) + "," + aggFlowsMax.ToString("0", inv) + "," + players.Count + "," +
                    k(aggRx / aggN) + "," + k(aggTx / aggN) + "," + (aggCpu / aggN).ToString("0.0", inv));
                long drops = DropBlocked + DropLocked + DropLimit + DropFlood + DropAllow;
                if (drops > lastDropTotal) Events.Add("warn", "relay", (drops - lastDropTotal) + " packets dropped in the last minute (totals: blocked " + DropBlocked + ", locked " + DropLocked + ", limits " + DropLimit + ", flood " + DropFlood + ", not allowed " + DropAllow + ")");
                lastDropTotal = drops;
                aggN = 0; aggIn = aggOut = aggPeakIn = aggPeakOut = aggPktIn = aggPktOut = aggFlows = aggFlowsMax = aggRx = aggTx = aggCpu = 0;
            }
            aggMinute = minute;
            aggN++; aggIn += inB; aggOut += outB; aggPeakIn = Math.Max(aggPeakIn, inB); aggPeakOut = Math.Max(aggPeakOut, outB);
            aggPktIn += inP; aggPktOut += outP; aggFlows += count; aggFlowsMax = Math.Max(aggFlowsMax, count); aggRx += netRx; aggTx += netTx; aggCpu += Server.Cpu;
        }

        public static object Snapshot()
        {
            var players = ServerLog.OnlineList();
            lock (flows)
            {
                Func<Flow, object> map = f =>
                {
                    var pl = players.FirstOrDefault(p => p.Addr != null && p.Addr.EndsWith(":" + f.UpPort));
                    return new
                    {
                        key = f.Key, ip = f.Ip, port = f.Port, upPort = f.UpPort, first = f.First, last = f.Last, loopback = f.Loopback,
                        pktIn = f.PktIn, pktOut = f.PktOut, bytesIn = f.BytesIn, bytesOut = f.BytesOut,
                        bpsIn = f.BpsIn, bpsOut = f.BpsOut, ppsIn = f.PpsIn, ppsOut = f.PpsOut, peakIn = f.PeakBpsIn, peakOut = f.PeakBpsOut,
                        blocked = f.Blocked, closed = f.Closed, reason = f.CloseReason,
                        player = pl == null ? f.PlayerName : pl.Name, playerNum = pl == null ? (int?)null : pl.Num
                    };
                };
                return new
                {
                    active = Active, port = Port, error = Error,
                    flows = flows.Values.Select(map).ToList(),
                    recent = closed.AsEnumerable().Reverse().Take(100).Select(map).ToList(),
                    blockedEndpoints = blockedEndpoints.Select(kv => new { key = kv.Key, until = kv.Value }).ToList(),
                    drops = new { blocked = DropBlocked, locked = DropLocked, limit = DropLimit, flood = DropFlood, notAllowed = DropAllow },
                    totalFlows = TotalFlows
                };
            }
        }

        public static string Action(string action, string key, int minutes)
        {
            lock (flows)
            {
                Flow f; flows.TryGetValue(key ?? "", out f);
                switch (action)
                {
                    case "drop":
                        if (f == null) return "Connection not found.";
                        CloseFlow(f, "dropped by admin"); Events.Add("info", "relay", "Dropped connection " + key); return "ok";
                    case "block":
                        if (minutes <= 0) minutes = 60 * 24 * 365;
                        blockedEndpoints[key] = U.Now() + minutes * 60000L;
                        if (f != null) { f.Blocked = true; CloseFlow(f, "blocked by admin"); }
                        Events.Add("warn", "relay", "Blocked connection " + key + " for " + minutes + " min"); return "ok";
                    case "unblock":
                        blockedEndpoints.Remove(key); Events.Add("info", "relay", "Unblocked " + key); return "ok";
                    case "dropall":
                        foreach (var x in flows.Values.ToList()) CloseFlow(x, "dropped by admin");
                        Events.Add("warn", "relay", "Dropped all connections"); return "ok";
                }
            }
            return "Unknown action.";
        }

        public static List<SeriesPoint> GetSeries(int seconds) { lock (Series) return Series.Skip(Math.Max(0, Series.Count - seconds)).ToList(); }
    }

    // ------------------------------------------------------------------ system network monitor
    public static class NetMon
    {
        [DllImport("iphlpapi.dll", SetLastError = true)] static extern uint GetExtendedTcpTable(IntPtr p, ref int size, bool sort, int af, int cls, uint res);
        [DllImport("iphlpapi.dll", SetLastError = true)] static extern uint GetExtendedUdpTable(IntPtr p, ref int size, bool sort, int af, int cls, uint res);
        [StructLayout(LayoutKind.Sequential)] struct MIB_TCPROW { public uint state, localAddr, localPort, remoteAddr, remotePort; }
        [DllImport("iphlpapi.dll")] static extern uint SetTcpEntry(ref MIB_TCPROW row);

        static readonly string[] states = { "?", "CLOSED", "LISTEN", "SYN_SENT", "SYN_RCVD", "ESTABLISHED", "FIN_WAIT1", "FIN_WAIT2", "CLOSE_WAIT", "CLOSING", "LAST_ACK", "TIME_WAIT", "DELETE_TCB" };
        static Dictionary<int, string> procNames = new Dictionary<int, string>();
        static long procNamesAt;
        static Dictionary<string, long[]> lastIf = new Dictionary<string, long[]>();
        static DateTime lastIfAt = DateTime.MinValue;
        public static double Rx, Tx;
        public static List<object> Adapters = new List<object>();

        static int Port(uint p) { return (int)(((p & 0xFF) << 8) | ((p >> 8) & 0xFF)); }

        static string PName(int pid)
        {
            if (U.Now() - procNamesAt > 5000)
            {
                var d = new Dictionary<int, string>();
                foreach (var p in Process.GetProcesses()) { try { d[p.Id] = p.ProcessName; } catch { } finally { p.Dispose(); } }
                procNames = d; procNamesAt = U.Now();
            }
            string n; return procNames.TryGetValue(pid, out n) ? n : (pid == 0 ? "Idle" : pid == 4 ? "System" : "?");
        }

        static IntPtr GetTable(bool tcp, int af, out int size)
        {
            size = 0;
            int cls = tcp ? 5 : 1;
            if (tcp) GetExtendedTcpTable(IntPtr.Zero, ref size, true, af, cls, 0); else GetExtendedUdpTable(IntPtr.Zero, ref size, true, af, cls, 0);
            for (int i = 0; i < 5; i++)
            {
                size += 4096;
                IntPtr p = Marshal.AllocHGlobal(size);
                uint r = tcp ? GetExtendedTcpTable(p, ref size, true, af, cls, 0) : GetExtendedUdpTable(p, ref size, true, af, cls, 0);
                if (r == 0) return p;
                Marshal.FreeHGlobal(p);
                if (r != 122) break;
            }
            return IntPtr.Zero;
        }

        static string Ip6(IntPtr p, int off) { var b = new byte[16]; Marshal.Copy(p + off, b, 0, 16); return new IPAddress(b).ToString(); }

        public static List<Dictionary<string, object>> Connections()
        {
            var res = new List<Dictionary<string, object>>();
            int size; IntPtr t;
            // TCP v4
            t = GetTable(true, 2, out size);
            if (t != IntPtr.Zero)
            {
                try
                {
                    int n = Marshal.ReadInt32(t);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr r = t + 4 + i * 24;
                        uint st = (uint)Marshal.ReadInt32(r), la = (uint)Marshal.ReadInt32(r + 4), lp = (uint)Marshal.ReadInt32(r + 8), ra = (uint)Marshal.ReadInt32(r + 12), rp = (uint)Marshal.ReadInt32(r + 16);
                        int pid = Marshal.ReadInt32(r + 20);
                        res.Add(Row("TCP", new IPAddress(la).ToString(), Port(lp), new IPAddress(ra).ToString(), Port(rp), st < states.Length ? states[st] : st.ToString(), pid));
                    }
                }
                finally { Marshal.FreeHGlobal(t); }
            }
            // TCP v6
            t = GetTable(true, 23, out size);
            if (t != IntPtr.Zero)
            {
                try
                {
                    int n = Marshal.ReadInt32(t);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr r = t + 4 + i * 56;
                        uint lp = (uint)Marshal.ReadInt32(r + 20), rp = (uint)Marshal.ReadInt32(r + 44), st = (uint)Marshal.ReadInt32(r + 48);
                        int pid = Marshal.ReadInt32(r + 52);
                        res.Add(Row("TCPv6", Ip6(r, 0), Port(lp), Ip6(r, 24), Port(rp), st < states.Length ? states[st] : st.ToString(), pid));
                    }
                }
                finally { Marshal.FreeHGlobal(t); }
            }
            // UDP v4
            t = GetTable(false, 2, out size);
            if (t != IntPtr.Zero)
            {
                try
                {
                    int n = Marshal.ReadInt32(t);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr r = t + 4 + i * 12;
                        uint la = (uint)Marshal.ReadInt32(r), lp = (uint)Marshal.ReadInt32(r + 4); int pid = Marshal.ReadInt32(r + 8);
                        res.Add(Row("UDP", new IPAddress(la).ToString(), Port(lp), "", 0, "", pid));
                    }
                }
                finally { Marshal.FreeHGlobal(t); }
            }
            // UDP v6
            t = GetTable(false, 23, out size);
            if (t != IntPtr.Zero)
            {
                try
                {
                    int n = Marshal.ReadInt32(t);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr r = t + 4 + i * 28;
                        uint lp = (uint)Marshal.ReadInt32(r + 20); int pid = Marshal.ReadInt32(r + 24);
                        res.Add(Row("UDPv6", Ip6(r, 0), Port(lp), "", 0, "", pid));
                    }
                }
                finally { Marshal.FreeHGlobal(t); }
            }
            return res;
        }

        static Dictionary<string, object> Row(string proto, string la, int lp, string ra, int rp, string st, int pid)
        {
            return new Dictionary<string, object> { { "proto", proto }, { "local", la }, { "lport", lp }, { "remote", ra }, { "rport", rp }, { "state", st }, { "pid", pid }, { "proc", PName(pid) } };
        }

        public static string CloseTcp(string la, int lp, string ra, int rp)
        {
            if (!U.IsAdmin()) return "Closing connections needs the manager to run as administrator.";
            IPAddress a, b;
            if (!IPAddress.TryParse(la, out a) || !IPAddress.TryParse(ra, out b) || a.AddressFamily != AddressFamily.InterNetwork) return "Only IPv4 TCP connections can be closed.";
            var row = new MIB_TCPROW
            {
                state = 12,
                localAddr = BitConverter.ToUInt32(a.GetAddressBytes(), 0), localPort = (uint)(((lp & 0xFF) << 8) | ((lp >> 8) & 0xFF)),
                remoteAddr = BitConverter.ToUInt32(b.GetAddressBytes(), 0), remotePort = (uint)(((rp & 0xFF) << 8) | ((rp >> 8) & 0xFF))
            };
            uint r = SetTcpEntry(ref row);
            if (r == 0) { Events.Add("warn", "network", "Closed TCP " + la + ":" + lp + " -> " + ra + ":" + rp); return "ok"; }
            return "Close failed (error " + r + ").";
        }

        // once per second
        public static void SampleAdapters()
        {
            var now = DateTime.UtcNow;
            double sec = lastIfAt == DateTime.MinValue ? 0 : (now - lastIfAt).TotalSeconds;
            double rx = 0, tx = 0;
            var list = new List<object>();
            var seen = new Dictionary<string, long[]>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceStatistics s; try { s = ni.GetIPStatistics(); } catch { continue; }
                    long r = s.BytesReceived, t = s.BytesSent;
                    seen[ni.Id] = new[] { r, t };
                    double rr = 0, tt = 0;
                    long[] prev;
                    if (sec > 0 && lastIf.TryGetValue(ni.Id, out prev)) { rr = Math.Max(0, (r - prev[0]) * 8 / sec); tt = Math.Max(0, (t - prev[1]) * 8 / sec); }
                    rx += rr; tx += tt;
                    var addrs = ni.GetIPProperties().UnicastAddresses.Select(u => u.Address.ToString()).ToList();
                    list.Add(new { name = ni.Name, desc = ni.Description, type = ni.NetworkInterfaceType.ToString(), speed = ni.Speed, rxBps = rr, txBps = tt, rxTotal = r, txTotal = t, addrs = addrs, errorsIn = s.IncomingPacketsWithErrors, discardsIn = s.IncomingPacketsDiscarded, errorsOut = s.OutgoingPacketsWithErrors });
                }
            }
            catch { }
            lastIf = seen; lastIfAt = now; Rx = rx; Tx = tx; Adapters = list;
        }
    }

    // ------------------------------------------------------------------ playit status
    public static class Playit
    {
        public static object Status()
        {
            var procs = new List<object>();
            foreach (var n in new[] { "playitd", "playit", "playit-gui", "playitd-tray" })
                foreach (var p in Process.GetProcessesByName(n))
                {
                    long ws = 0; try { ws = p.WorkingSet64; } catch { }
                    procs.Add(new { name = n, pid = p.Id, mem = ws });
                    p.Dispose();
                }
            string svc = U.Run("sc.exe", "query playitd");
            var m = Regex.Match(svc, @"STATE\s*:\s*\d+\s+(\w+)");
            var tail = Tail(200);
            string connected = null, lastError = null, tunnels = null; long offset = 0;
            foreach (var l in tail)
            {
                if (l.Contains("playit connected") || l.Contains("tunnel state updated")) { connected = l; var tm = Regex.Match(l, @"tunnel_count=(\d+)"); if (tm.Success) tunnels = tm.Groups[1].Value; }
                if (l.Contains(" ERROR ")) lastError = l;
                var om = Regex.Match(l, @"timestamp.*offset=(-?\d+)"); if (om.Success) offset = long.Parse(om.Groups[1].Value);
            }
            return new { processes = procs, service = m.Success ? m.Groups[1].Value : "not found", lastConnected = connected, tunnels = tunnels, lastError = lastError, clockOffsetMs = offset, logPath = Program.Cfg.PlayitLog };
        }

        public static List<string> Tail(int max)
        {
            var res = new List<string>();
            try
            {
                using (var fs = new FileStream(Program.Cfg.PlayitLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, fs.Length - 256 * 1024);
                    fs.Seek(start, SeekOrigin.Begin);
                    var txt = new StreamReader(fs).ReadToEnd();
                    var lines = txt.Split('\n').Select(x => x.TrimEnd('\r')).Where(x => x.Length > 0).ToList();
                    if (start > 0 && lines.Count > 0) lines.RemoveAt(0);
                    res = lines.Skip(Math.Max(0, lines.Count - max)).ToList();
                }
            }
            catch (Exception e) { res.Add("Could not read playit log: " + e.Message); }
            return res;
        }
    }

    // ------------------------------------------------------------------ uninstall: undo what the manager and its setup changed outside this folder
    public static class Uninstall
    {
        static readonly string[] SetupRules = { "MXB Server (UDP ports)", "MXB Server (game)", "MXB Server (manager)" };
        static string Desktop { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "MXB Server Manager.lnk"); } }
        static string MenuDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "MXB Server Manager"); } }

        static string ShortcutTarget(string lnk, string setTo = null)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object sc = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                var st = sc.GetType();
                string cur = (string)st.InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, sc, null);
                if (setTo != null)
                {
                    st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { setTo });
                    st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                }
                return cur;
            }
            catch { return null; }
        }

        /// <summary>1.2.1 and older started through a small "MXB Manager.exe" launcher. It's gone: point its shortcuts at
        /// MxbManager.exe (which now brings up a running manager by itself) and delete it.</summary>
        public static void RetireLauncher()
        {
            try
            {
                string l = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MXB Manager.exe");
                if (!File.Exists(l)) return;
                string me = Process.GetCurrentProcess().MainModule.FileName;
                foreach (var lnk in new[] { Desktop, Path.Combine(MenuDir, "MXB Server Manager.lnk") })
                    if (File.Exists(lnk) && string.Equals(ShortcutTarget(lnk), l, StringComparison.OrdinalIgnoreCase)) ShortcutTarget(lnk, me);
                File.Delete(l);
                Events.Add("info", "manager", "Removed the old launcher (MXB Manager.exe): the shortcuts open MxbManager.exe now");
            }
            catch (Exception e) { Log.Debug("manager", "launcher: " + e.Message); }
        }

        /// <summary>Elevated helper (MxbManager.exe --remove-firewall-rules): deletes every firewall rule the manager or its setup made.</summary>
        public static int RemoveFirewallRules()
        {
            foreach (var r in SetupRules) U.Run("netsh.exe", "advfirewall firewall delete rule name=\"" + r + "\"");
            string cfg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            try
            {
                var c = U.Json().Deserialize<Config>(File.ReadAllText(cfg));
                foreach (var b in c.FirewallBlocks ?? new List<FwRule>()) U.Run("netsh.exe", "advfirewall firewall delete rule name=\"MXBMGR Block " + b.Ip + "\"");
            }
            catch { }
            return 0;
        }

        /// <summary>Settings → Updates & About → Uninstall: removes the firewall rules (one administrator prompt), router port
        /// openings and shortcuts, puts bans back in the game's blacklist, closes the manager and shows its folder to delete.
        /// The game server, its files and the manager folder (with your settings and player data) are left for you to delete.</summary>
        public static object Run()
        {
            var done = new List<string>();
            try
            {
                var p = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--remove-firewall-rules") { Verb = U.IsAdmin() ? "" : "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                p.WaitForExit(30000);
                done.Add("Removed the Windows Firewall rules the manager and its setup added");
            }
            catch { done.Add("Firewall rules were NOT removed (the administrator prompt was declined): remove the rules named \"MXB Server…\" and \"MXBMGR Block…\" in Windows Defender Firewall"); }
            foreach (var lnk in new[] { Desktop }) try { if (File.Exists(lnk)) { File.Delete(lnk); done.Add("Removed the desktop shortcut"); } } catch { }
            try { if (Directory.Exists(MenuDir)) { Directory.Delete(MenuDir, true); done.Add("Removed the Start menu shortcuts"); } } catch { }
            done.Add("Router port openings (UPnP) are removed and bans written back to the game's blacklist as the manager closes");
            Events.Add("warn", "manager", "Uninstalling: " + string.Join("; ", done));
            string dir = Program.ManagerDir;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(1500);
                try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + dir + "\"") { UseShellExecute = true }); } catch { }
                Program.CleanupOnExit(); Program.Shutdown();
            });
            return new { ok = true, done, folder = dir };
        }
    }

    // ------------------------------------------------------------------ firewall (Windows Defender Firewall)
    public static class Firewall
    {
        static string RuleName(string ip) { return "MXBMGR Block " + ip; }
        public static string Add(string ip, string note)
        {
            if (!U.ValidIpRule(ip)) return "Not a valid IP address or CIDR range.";
            if (!U.IsAdmin()) return "Firewall rules need the manager to run as administrator.";
            ip = ip.Trim();
            string o1 = U.Run("netsh.exe", "advfirewall firewall add rule name=\"" + RuleName(ip) + "\" dir=in action=block remoteip=" + ip);
            string o2 = U.Run("netsh.exe", "advfirewall firewall add rule name=\"" + RuleName(ip) + "\" dir=out action=block remoteip=" + ip);
            if (!o1.Contains("Ok")) return "netsh: " + o1;
            lock (Program.Cfg) { Program.Cfg.FirewallBlocks.RemoveAll(r => r.Ip == ip); Program.Cfg.FirewallBlocks.Add(new FwRule { Ip = ip, Note = note ?? "", Added = U.Now() }); }
            Program.SaveConfig();
            Events.Add("warn", "firewall", "Blocked " + ip + " in Windows Firewall" + (string.IsNullOrEmpty(note) ? "" : " (" + note + ")"));
            return "ok";
        }
        public static string Remove(string ip)
        {
            if (!U.ValidIpRule(ip)) return "Not a valid IP address or CIDR range.";
            if (!U.IsAdmin()) return "Firewall rules need the manager to run as administrator.";
            ip = ip.Trim();
            string o = U.Run("netsh.exe", "advfirewall firewall delete rule name=\"" + RuleName(ip) + "\"");
            lock (Program.Cfg) Program.Cfg.FirewallBlocks.RemoveAll(r => r.Ip == ip);
            Program.SaveConfig();
            Events.Add("info", "firewall", "Removed firewall block for " + ip);
            return o.Contains("Ok") || o.Contains("No rules") ? "ok" : "netsh: " + o;
        }
        public static string Verify()
        {
            return U.Run("netsh.exe", "advfirewall firewall show rule name=all dir=in | findstr /C:\"MXBMGR\"");
        }
    }

    // ------------------------------------------------------------------ tracks / files
    public static class GameFiles
    {
        static List<object> trackCache; static long trackCacheAt;

        public static List<object> Tracks(bool refresh)
        {
            if (!refresh && trackCache != null && U.Now() - trackCacheAt < 600000) return trackCache;
            var res = new List<object>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<KeyValuePair<string, string>>();
            files.Add(new KeyValuePair<string, string>(Path.Combine(Program.Cfg.ServerDir, "tracks.pkz"), "base"));
            string mods = Path.Combine(Program.Cfg.ModsDir ?? "", "tracks");
            if (Directory.Exists(mods))
                foreach (var f in Directory.GetFiles(mods, "*.pkz", SearchOption.AllDirectories)) files.Add(new KeyValuePair<string, string>(f, "mod"));
            var re = new Regex(@"(?:^|/)(?:tracks/([^/]+)/)?([^/]+)/\2\.ini$", RegexOptions.IgnoreCase);
            foreach (var kv in files)
            {
                // Encrypted/packed mods aren't zip files and .NET can hang scanning them: check the signature first
                // and fall back to the file name, which is normally the track's folder name.
                bool isZip = false;
                try { using (var fs = File.OpenRead(kv.Key)) { var sig = new byte[4]; isZip = fs.Read(sig, 0, 4) == 4 && sig[0] == 'P' && sig[1] == 'K' && sig[2] == 3 && sig[3] == 4; } } catch { }
                if (!isZip)
                {
                    string id = Path.GetFileNameWithoutExtension(kv.Key);
                    if (seen.Add(id))
                    {
                        string type = "";
                        var dir = Path.GetFileName(Path.GetDirectoryName(kv.Key));
                        if (kv.Value == "mod" && !dir.Equals("tracks", StringComparison.OrdinalIgnoreCase)) type = dir;
                        res.Add(new { id = id, name = id, source = kv.Value, type = type, file = Path.GetFileName(kv.Key), guessed = true });
                    }
                    continue;
                }
                try
                {
                    using (var z = ZipFile.OpenRead(kv.Key))
                        foreach (var e in z.Entries)
                        {
                            var m = re.Match(e.FullName.Replace('\\', '/'));
                            if (!m.Success) continue;
                            string id = m.Groups[2].Value;
                            if (!seen.Add(id)) continue;
                            string name = id;
                            try
                            {
                                using (var sr = new StreamReader(e.Open()))
                                {
                                    string txt = sr.ReadToEnd();
                                    var nm = Regex.Match(txt, @"^\s*name\s*=\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                                    if (nm.Success) name = nm.Groups[1].Value;
                                }
                            }
                            catch { }
                            string type = m.Groups[1].Success ? m.Groups[1].Value : "";
                            if (type == "" && kv.Value == "mod") { var dir = Path.GetFileName(Path.GetDirectoryName(kv.Key)); if (!dir.Equals("tracks", StringComparison.OrdinalIgnoreCase)) type = dir; }
                            res.Add(new { id = id, name = name, source = kv.Value, type = type, file = Path.GetFileName(kv.Key), guessed = false });
                        }
                }
                catch { }
            }
            // unpacked track folders
            if (Directory.Exists(mods))
                foreach (var ini in Directory.GetFiles(mods, "*.ini", SearchOption.AllDirectories))
                {
                    string id = Path.GetFileNameWithoutExtension(ini);
                    if (!Path.GetFileName(Path.GetDirectoryName(ini)).Equals(id, StringComparison.OrdinalIgnoreCase) || !seen.Add(id)) continue;
                    string name = id;
                    try { var nm = Regex.Match(File.ReadAllText(ini), @"^\s*name\s*=\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase); if (nm.Success) name = nm.Groups[1].Value; } catch { }
                    res.Add(new { id = id, name = name, source = "mod folder", type = "", file = "", guessed = false });
                }
            trackCache = res; trackCacheAt = U.Now();
            return res;
        }

        // Adds key=value under [section] of server.ini if the key is missing. Returns true if the file changed.
        public static bool EnsureIniKey(string section, string key, string value)
        {
            string p = Path.Combine(Program.Cfg.ServerDir, "server.ini");
            var lines = File.Exists(p) ? File.ReadAllLines(p).ToList() : new List<string>();
            string cur = null; int secEnd = -1, secStart = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                var m = Regex.Match(lines[i].Trim(), @"^\[(.+)\]$");
                if (m.Success) { cur = m.Groups[1].Value.Trim().ToLower(); if (cur == section) { secStart = i; secEnd = i + 1; } continue; }
                if (cur == section)
                {
                    if (Regex.IsMatch(lines[i], @"^\s*" + Regex.Escape(key) + @"\s*=", RegexOptions.IgnoreCase)) return false;
                    if (lines[i].Trim().Length > 0) secEnd = i + 1;
                }
            }
            if (secStart < 0) { if (lines.Count > 0 && lines[lines.Count - 1].Trim() != "") lines.Add(""); lines.Add("[" + section + "]"); lines.Add(key + "=" + value); }
            else lines.Insert(secEnd, key + "=" + value);
            return WriteWithBackup(p, string.Join("\n", lines) + "\n") == "ok";
        }

        // Removes key= from [section] of server.ini. Returns true if the file changed.
        public static bool RemoveIniKey(string section, string key)
        {
            string p = Path.Combine(Program.Cfg.ServerDir, "server.ini");
            if (!File.Exists(p)) return false;
            var lines = File.ReadAllLines(p).ToList();
            string cur = null; bool changed = false;
            for (int i = 0; i < lines.Count; i++)
            {
                var m = Regex.Match(lines[i].Trim(), @"^\[(.+)\]$");
                if (m.Success) { cur = m.Groups[1].Value.Trim().ToLower(); continue; }
                if (cur == section && Regex.IsMatch(lines[i], @"^\s*" + Regex.Escape(key) + @"\s*=", RegexOptions.IgnoreCase)) { lines.RemoveAt(i); i--; changed = true; }
            }
            return changed && WriteWithBackup(p, string.Join("\n", lines) + "\n") == "ok";
        }

        public static string SafeServerPath(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("..")) return null;
            return Path.Combine(Program.Cfg.ServerDir, name);
        }

        public static string WriteWithBackup(string path, string text)
        {
            try
            {
                if (File.Exists(path))
                {
                    string bdir = Path.Combine(Program.ManagerDir, "backups");
                    Directory.CreateDirectory(bdir);
                    File.Copy(path, Path.Combine(bdir, Path.GetFileNameWithoutExtension(path) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + Path.GetExtension(path)), true);
                }
                File.WriteAllText(path, text.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
                return "ok";
            }
            catch (Exception e) { return "Write failed: " + e.Message; }
        }
    }

    // ------------------------------------------------------------------ HTTP server
    public static class Http
    {
        public static string Token = Guid.NewGuid().ToString("N");
        static TcpListener listener;

        public static void Start(int port)
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var t = new Thread(() =>
            {
                while (true)
                {
                    try { var c = listener.AcceptTcpClient(); ThreadPool.QueueUserWorkItem(Handle, c); }
                    catch { Thread.Sleep(100); }
                }
            });
            t.IsBackground = true; t.Start();
        }

        static void Handle(object o)
        {
            var client = (TcpClient)o;
            try
            {
                client.ReceiveTimeout = 10000; client.SendTimeout = 10000;
                var ns = client.GetStream();
                var head = new MemoryStream();
                int b, state = 0;
                while (state < 4 && (b = ns.ReadByte()) >= 0)
                {
                    head.WriteByte((byte)b);
                    if (head.Length > 65536) return;
                    state = (b == '\r' && (state == 0 || state == 2)) ? state + 1 : (b == '\n' && (state == 1 || state == 3)) ? state + 1 : 0;
                }
                var lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
                var req = lines[0].Split(' ');
                if (req.Length < 2) return;
                string method = req[0], url = req[1];
                var hdr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var l in lines.Skip(1)) { int i = l.IndexOf(':'); if (i > 0) hdr[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim(); }
                string body = "";
                string cl;
                if (hdr.TryGetValue("Content-Length", out cl))
                {
                    int len = int.Parse(cl);
                    if (len > 10 * 1024 * 1024) return;
                    var buf = new byte[len]; int read = 0;
                    while (read < len) { int r = ns.Read(buf, read, len - read); if (r <= 0) break; read += r; }
                    body = Encoding.UTF8.GetString(buf, 0, read);
                }
                int status = 200; string ctype = "application/json; charset=utf-8"; byte[] payload;
                string host; hdr.TryGetValue("Host", out host);
                string path = url.Split('?')[0];
                var query = ParseQuery(url.Contains("?") ? url.Substring(url.IndexOf('?') + 1) : "");
                if (host == null || !(host.StartsWith("127.0.0.1:") || host.StartsWith("localhost:")))
                { status = 403; payload = Encoding.UTF8.GetBytes("Forbidden"); ctype = "text/plain"; }
                else if (method == "POST" && (!hdr.ContainsKey("X-Token") || hdr["X-Token"] != Token))
                { status = 403; payload = Encoding.UTF8.GetBytes("{\"error\":\"bad token - reload the page\"}"); }
                else
                {
                    try
                    {
                        if (path == "/" || path == "/index.html")
                        {
                            ctype = "text/html; charset=utf-8";
                            string html = File.ReadAllText(Path.Combine(Program.ManagerDir, "www", "index.html"));
                            payload = Encoding.UTF8.GetBytes(html.Replace("__TOKEN__", Token));
                        }
                        else if (path == "/favicon.ico" || path == "/app.ico")
                        {
                            string ico = Path.Combine(Program.ManagerDir, "app.ico");
                            if (File.Exists(ico)) { payload = File.ReadAllBytes(ico); ctype = "image/x-icon"; }
                            else { status = 404; payload = new byte[0]; }
                        }
                        else if (path.StartsWith("/logs/"))
                        {
                            string name = Uri.UnescapeDataString(path.Substring(6));
                            string full = Path.GetFullPath(Path.Combine(Log.Dir, name));
                            if (!full.StartsWith(Path.GetFullPath(Log.Dir) + "\\") || !File.Exists(full)) { status = 404; payload = new byte[0]; }
                            else
                            {
                                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                                { payload = new byte[fs.Length]; int off = 0; while (off < payload.Length) { int r = fs.Read(payload, off, payload.Length - off); if (r <= 0) break; off += r; } }
                                ctype = "text/plain; charset=utf-8";
                            }
                        }
                        else
                        {
                            object res = Api.Route(method, path, query, body);
                            payload = Encoding.UTF8.GetBytes(U.ToJson(res));
                        }
                    }
                    catch (Exception e) { status = 500; payload = Encoding.UTF8.GetBytes(U.ToJson(new { error = e.Message })); Log.Error("web", method + " " + path + " failed: " + e); }
                }
                if (method == "POST" || status != 200) Log.Debug("web", method + " " + path + " -> " + status + (method == "POST" && body.Length < 400 && !body.Contains("assword") ? " " + body : ""));
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 " + status + " " + (status == 200 ? "OK" : "Error") + "\r\n");
                sb.Append("Content-Type: " + ctype + "\r\nContent-Length: " + payload.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\nX-Content-Type-Options: nosniff\r\n\r\n");
                var hb = Encoding.ASCII.GetBytes(sb.ToString());
                ns.Write(hb, 0, hb.Length); ns.Write(payload, 0, payload.Length); ns.Flush();
            }
            catch { }
            finally { try { client.Close(); } catch { } }
        }

        static Dictionary<string, string> ParseQuery(string q)
        {
            var d = new Dictionary<string, string>();
            foreach (var p in q.Split('&'))
            {
                if (p.Length == 0) continue;
                int i = p.IndexOf('=');
                if (i < 0) d[Uri.UnescapeDataString(p)] = ""; else d[Uri.UnescapeDataString(p.Substring(0, i))] = Uri.UnescapeDataString(p.Substring(i + 1).Replace('+', ' '));
            }
            return d;
        }
    }

    // ------------------------------------------------------------------ API
    public static class Api
    {
        static object Ok() { return new { ok = true }; }
        static object R(string s) { return s == "ok" ? (object)new { ok = true } : new { ok = false, error = s }; }
        static string S(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : null; }
        static int I(Dictionary<string, object> d, string k) { int v; return int.TryParse(S(d, k), out v) ? v : 0; }
        static long L(Dictionary<string, string> q, string k) { string v; long r; return q.TryGetValue(k, out v) && long.TryParse(v, out r) ? r : 0; }

        public static object Route(string method, string path, Dictionary<string, string> q, string body)
        {
            var b = string.IsNullOrEmpty(body) ? new Dictionary<string, object>() : U.Json().Deserialize<Dictionary<string, object>>(body);
            var c = Program.Cfg;
            switch (path)
            {
                case "/api/state":
                    return new
                    {
                        server = Server.Stats(), players = ServerLog.OnlineList(), session = ServerLog.Session, reportedClients = ServerLog.ReportedClients,
                        relay = new { enabled = c.RelayEnabled, active = Relay.Active, error = Relay.Error, port = c.PublicPort, internalPort = c.InternalPort, locked = c.RelayLocked },
                        net = new { rx = NetMon.Rx, tx = NetMon.Tx },
                        admin = U.IsAdmin(), now = U.Now(), manager = Program.ManagerDir
                    };
                case "/api/console":
                    return ServerLog.Since(L(q, "since"), 5000);
                case "/api/console/send":
                    {
                        string mine = Punish.HandleCommand(S(b, "text") ?? "");
                        if (mine != null) return R(mine);
                        return R(Server.SendCommand(S(b, "text"), "console"));
                    }
                case "/api/logs/kinds": return Log.KindStats();
                case "/api/discord/status": return DiscordBot.Status();
                case "/api/discord/tickets/post": return R(DiscordBot.PostTicketPanels());
                case "/api/discord/lockbanned": return R(DiscordBot.LockBannedRole());
                case "/api/discord/import": { string sum; string res = DiscordBot.ImportSetupCode(S(b, "code"), out sum); if (res != "ok") return R(res); return new { ok = true, summary = sum, hasToken = !string.IsNullOrWhiteSpace(c.Discord.BotToken) }; }
                case "/api/discord/member-unban": return R(DiscordBot.UnbanMember(S(b, "id") ?? "", c.DefaultAdmin));
                case "/api/portmap/status": return PortMap.Status();
                case "/api/portmap/retry": PortMap.Retry(); return Ok();
                case "/api/join/resolve":
                    {
                        // MX Bikes' -directconnect takes an IP address, so look the playit host name up for the players
                        string a = (Program.Cfg.PlayitAddress ?? "").Trim(); int ci = a.LastIndexOf(':');
                        if (ci <= 0) return new { ok = false, error = "No playit address saved yet." };
                        string host = a.Substring(0, ci), port = a.Substring(ci + 1);
                        try
                        {
                            var ip = Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                            return new { ok = ip != null, host = host, port = port, ip = ip != null ? ip.ToString() : null, error = ip == null ? "No IPv4 address found for " + host : null };
                        }
                        catch (Exception e) { return new { ok = false, host = host, port = port, ip = (string)null, error = "Couldn't look up " + host + ": " + e.Message }; }
                    }
                case "/api/discord/test":
                    {
                        string target = S(b, "target") ?? "";
                        return R(DiscordBot.Test(target));
                    }
                case "/api/discord/restart": DiscordBot.Restart(); return Ok();
                case "/api/logs/clear":
                    {
                        string k = S(b, "kind") ?? "";
                        if (k != "all" && !Log.Kinds.Any(x => x[0] == k)) return R("Unknown log type.");
                        int n = Log.Clear(k);
                        Events.Add("info", "config", "Deleted " + n + " saved " + (k == "all" ? "" : k + " ") + "log file(s)");
                        return new { ok = true, deleted = n };
                    }
                case "/api/data/clear":
                    {
                        string what = S(b, "what") ?? "";
                        string r;
                        if (what == "events") { Events.Clear(); r = "ok"; }
                        else r = ServerLog.ClearData(what);
                        if (r == "ok") Events.Add("info", "config", "Cleared stored data: " + what);
                        return R(r);
                    }
                case "/api/punishments":
                    {
                        var banned = ServerLog.BannedPlayers().Select(r => new { guid = r.Guid, name = r.Names.LastOrDefault(), type = r.BanType, reason = r.BanReason, since = r.BannedAt, until = r.BanUntil, by = r.BanBy, expires = Punish.ExpiresText(r.BanType, r.BanUntil), blockedJoins = r.BlockedJoins }).ToList();
                        var warned = ServerLog.HistoryList().Select(r => new { guid = r.Guid, name = r.Names.LastOrDefault(), count = Punish.ActiveWarnings(r) }).Where(x => x.count > 0).ToList();
                        return new { banned = banned, warned = warned, history = ServerLog.AllSanctions(), warnLimit = c.WarnLimit, warnAction = Punish.ActionLabel(c.WarnAction, c.WarnBanMinutes), discordBans = DiscordBot.DiscordBans(), reports = DiscordBot.ReportList() };
                    }
                case "/api/player":
                    {
                        string guid = q.ContainsKey("guid") ? q["guid"] : null;
                        var r = ServerLog.GetRecord(guid);
                        if (r == null) return new { ok = false, error = "Unknown player." };
                        var on = ServerLog.OnlineList().FirstOrDefault(p => p.Guid == guid);
                        string steam = null;
                        // GUID = "FF" + Steam64 as 16 hex digits (Steam64 itself starts 01100001...)
                        if (guid.Length == 18 && guid.StartsWith("FF", StringComparison.OrdinalIgnoreCase)) { try { ulong v = Convert.ToUInt64(guid.Substring(2), 16); if (v >= 76561197960265728UL) steam = v.ToString(); } catch { } }
                        bool bl = ReadList(GameFiles.SafeServerPath(c.BlacklistFile)).Any(e => e.Guid == guid.ToUpper());
                        bool wl = ReadList(GameFiles.SafeServerPath(c.WhitelistFile)).Any(e => e.Guid == guid.ToUpper());
                        lock (ServerLog.Sync)
                            return new { ok = true, record = r, online = on, steamId = steam, blacklisted = bl, whitelisted = wl, activeWarnings = Punish.ActiveWarnings(r), warnLimit = c.WarnLimit };
                    }
                case "/api/server/start": return R(Server.Start());
                case "/api/server/stop": return R(Server.Stop("from manager"));
                case "/api/server/restart": { string r = null; ThreadPool.QueueUserWorkItem(delegate { Server.Restart("from manager"); }); return R(r ?? "ok"); }
                case "/api/players/history": return ServerLog.HistoryList();
                case "/api/players/action": return PlayerAction(b);
                case "/api/relay": return Relay.Snapshot();
                case "/api/relay/action": return R(Relay.Action(S(b, "action"), S(b, "key"), I(b, "minutes")));
                case "/api/series": { int s = (int)L(q, "seconds"); return Relay.GetSeries(s <= 0 ? 600 : s); }
                case "/api/net/adapters": return NetMon.Adapters;
                case "/api/net/connections": return NetMon.Connections();
                case "/api/net/closetcp": return R(NetMon.CloseTcp(S(b, "local"), I(b, "lport"), S(b, "remote"), I(b, "rport")));
                case "/api/playit": return Playit.Status();
                case "/api/playit/log": return Playit.Tail(1000);
                case "/api/firewall": return new { admin = U.IsAdmin(), rules = c.FirewallBlocks };
                case "/api/firewall/add": return R(Firewall.Add(S(b, "ip"), S(b, "note")));
                case "/api/firewall/remove": return R(Firewall.Remove(S(b, "ip")));
                case "/api/firewall/verify": return new { output = Firewall.Verify() };
                case "/api/events": return Events.Since(L(q, "since"));
                case "/api/tracks": return GameFiles.Tracks(q.ContainsKey("refresh"));
                case "/api/ini":
                    {
                        string p = Path.Combine(c.ServerDir, "server.ini");
                        if (method == "POST")
                        {
                            string r = GameFiles.WriteWithBackup(p, S(b, "text") ?? "");
                            if (r == "ok") Events.Add("info", "config", "server.ini saved");
                            return R(r);
                        }
                        return new { exists = File.Exists(p), text = File.Exists(p) ? File.ReadAllText(p) : "", path = p };
                    }
                case "/api/lists":
                    {
                        string which = q.ContainsKey("name") ? q["name"] : S(b, "name");
                        string fname = which == "whitelist" ? c.WhitelistFile : which == "blacklist" ? c.BlacklistFile : null;
                        string p = GameFiles.SafeServerPath(fname);
                        if (p == null) return new { ok = false, error = "Unknown list." };
                        if (method == "POST")
                        {
                            string r = GameFiles.WriteWithBackup(p, S(b, "text") ?? "");
                            if (r == "ok")
                            {
                                Events.Add("info", "config", fname + " saved");
                                if (Server.Running) Server.SendCommand(which == "whitelist" ? c.WhitelistReloadCmd : c.BlacklistReloadCmd, "manager");
                            }
                            return R(r);
                        }
                        return new { exists = File.Exists(p), text = File.Exists(p) ? File.ReadAllText(p) : "", path = p, guids = ReadList(p).Select(e => e.Guid).ToList() };
                    }
                case "/api/logs": return new { dir = Log.Dir, files = Log.Files() };
                case "/api/about": return AppInfo.About();
                case "/api/update/check": return Updates.Check(method == "POST");
                case "/api/update/install": if (method != "POST") return new { ok = false, error = "Use POST" }; return Updates.Install();
                case "/api/update/status": return Updates.Status();
                case "/api/manager/uninstall":
                    if (method != "POST") return new { ok = false, error = "Use POST" };
                    return Uninstall.Run();
                case "/api/ui/show":   // used when MxbManager.exe is started while it's already running
                    Program.OpenUi(Program.UiUrl ?? "http://127.0.0.1:" + c.WebPort + "/");
                    return Ok();
                case "/api/config":
                    if (method == "POST") return SaveConfig(body);
                    {
                        // never send the bot token to the page - only whether one is set
                        var copy = U.Json().Deserialize<Config>(U.ToJson(c));
                        if (copy.Discord == null) copy.Discord = new DiscordConfig();
                        copy.Discord.BotToken = string.IsNullOrEmpty(c.Discord != null ? c.Discord.BotToken : null) ? "" : "•••• saved ••••";
                        return copy;
                    }
                case "/api/manager/elevate":
                    {
                        if (U.IsAdmin()) return new { ok = false, error = "Already running as administrator." };
                        try
                        {
                            var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--no-browser --wait-port") { Verb = "runas", UseShellExecute = true };
                            Process.Start(psi);
                            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(800); Program.Shutdown(); });
                            return Ok();
                        }
                        catch (Exception e) { return new { ok = false, error = "Elevation cancelled: " + e.Message }; }
                    }
            }
            return new { ok = false, error = "Unknown endpoint " + path };
        }

        static object SaveConfig(string body)
        {
            var n = U.Json().Deserialize<Config>(body);
            var c = Program.Cfg;
            bool relayChanged = n.RelayEnabled != c.RelayEnabled || n.PublicPort != c.PublicPort || n.InternalPort != c.InternalPort;
            if (n.PublicPort <= 0 || n.PublicPort > 65535 || n.InternalPort <= 0 || n.InternalPort > 65535 || (n.RelayEnabled && n.PublicPort == n.InternalPort))
                return new { ok = false, error = "Invalid ports (public and internal port must differ)." };
            foreach (var r in (n.RelayBlocked ?? new List<string>()).Concat(n.RelayAllowed ?? new List<string>()))
                if (!U.ValidIpRule(r)) return new { ok = false, error = "Invalid IP rule: " + r };
            if (n.FirewallBlocks == null || n.FirewallBlocks.Count == 0) n.FirewallBlocks = c.FirewallBlocks;
            if (n.RelayBlocked == null) n.RelayBlocked = new List<string>();
            if (n.RelayAllowed == null) n.RelayAllowed = new List<string>();
            if (n.AlertKeywords == null) n.AlertKeywords = new List<string>();
            if (n.LogDisabled == null) n.LogDisabled = new List<string>();
            if (n.Discord == null) n.Discord = new DiscordConfig();
            // the UI only ever sees a masked token; keep the stored one unless a new one was typed
            string oldToken = c.Discord != null ? (c.Discord.BotToken ?? "") : "";
            if (n.Discord.BotToken == null || n.Discord.BotToken.StartsWith("••••")) n.Discord.BotToken = oldToken;
            n.Discord.BotToken = n.Discord.BotToken.Trim();
            // a new token was pasted: power the bot on automatically - no separate "turn it on" step
            if (n.Discord.BotToken.Length > 0 && n.Discord.BotToken != oldToken) n.Discord.Enabled = true;
            var discordBefore = c.Discord;
            n.WebPort = c.WebPort;
            if (string.IsNullOrWhiteSpace(n.DefaultAdmin)) n.DefaultAdmin = "Admin";
            if (string.IsNullOrWhiteSpace(n.PermExpiresText)) n.PermExpiresText = "1/1/3000";
            bool noticeChanged = n.BanNoticeOnJoin != c.BanNoticeOnJoin;
            if (n.Discord.CommandRoleIds == null) n.Discord.CommandRoleIds = new List<string>();
            foreach (var id in n.Discord.CommandRoleIds.Concat(n.Discord.AdminRoleIds ?? new List<string>()).Concat(n.Discord.ModRoleIds ?? new List<string>()))
                if (!Regex.IsMatch(id ?? "", @"^\d{15,22}$")) return new { ok = false, error = "\"" + id + "\" isn't a Discord role ID. Right-click the role (Developer Mode on) → Copy Role ID." };
            var d = n.Discord;
            if (d.Commands == null) d.Commands = new List<CommandRule>();
            d.Commands = d.Commands.Where(x => x != null && !string.IsNullOrWhiteSpace(x.Name)).GroupBy(x => x.Name.Trim().ToLower()).Select(g => g.Last()).ToList();
            foreach (var rule in d.Commands)
            {
                rule.Name = rule.Name.Trim().ToLower();
                rule.RoleIds = (rule.RoleIds ?? new List<string>()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
                foreach (var id in rule.RoleIds)
                    if (!Regex.IsMatch(id, @"^\d{15,22}$")) return new { ok = false, error = "/" + rule.Name + ": \"" + id + "\" isn't a Discord role ID." };
            }
            foreach (var kv in new[] { new[] { "Linked role", d.LinkedRoleId }, new[] { "Banned role", d.BannedRoleId }, new[] { "Ban notice channel", d.BanNoticeChannelId } })
            {
                string v = (kv[1] ?? "").Trim();
                if (v.Length > 0 && !Regex.IsMatch(v, @"^\d{15,22}$")) return new { ok = false, error = kv[0] + ": \"" + v + "\" isn't a Discord ID (right-click → Copy ID with Developer Mode on)." };
            }
foreach (var kv in new[] { new[] { "Ticket category", d.TicketCategoryId }, new[] { "Appeal channel", d.AppealChannelId }, new[] { "Support channel", d.SupportChannelId }, new[] { "Report channel", d.ReportChannelId } })
            {
                string v = (kv[1] ?? "").Trim();
                if (v.Length > 0 && !Regex.IsMatch(v, @"^\d{15,22}$")) return new { ok = false, error = kv[0] + ": \"" + v + "\" isn't a Discord ID (right-click → Copy ID with Developer Mode on)." };
            }
            d.InviteUrl = (d.InviteUrl ?? "").Trim();
            if (d.InviteUrl.Length > 0 && !Regex.IsMatch(d.InviteUrl, @"^(https?://)?(discord\.gg|discord\.com/invite)/[\w-]+$", RegexOptions.IgnoreCase)) return new { ok = false, error = "The Discord invite should look like https://discord.gg/abc123" };
            if (d.Texts != null && d.Texts.RequireLinkChat == null) d.Texts.RequireLinkChat = new BotTexts().RequireLinkChat;
            d.LinkedRoleId = (d.LinkedRoleId ?? "").Trim(); d.BannedRoleId = (d.BannedRoleId ?? "").Trim(); d.BanNoticeChannelId = (d.BanNoticeChannelId ?? "").Trim();
            if (d.Texts == null) d.Texts = new BotTexts();
            if (d.Card == null) d.Card = new CardLayout();
            d.WhitelistRoleIds = (d.WhitelistRoleIds ?? new List<string>()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
            foreach (var id in d.WhitelistRoleIds) if (!Regex.IsMatch(id, @"^\d{15,22}$")) return new { ok = false, error = "Whitelisted role: \"" + id + "\" isn't a Discord role ID." };
            if (d.Texts.WhitelistLinkChat == null) d.Texts.WhitelistLinkChat = new BotTexts().WhitelistLinkChat;
            bool whitelistChanged = n.WhitelistOnly != c.WhitelistOnly || (n.WhitelistOnly && string.Join(",", d.WhitelistRoleIds) != string.Join(",", (discordBefore != null ? discordBefore.WhitelistRoleIds : null) ?? new List<string>()));
            bool linkedChanged = discordBefore == null || d.LinkedBans != discordBefore.LinkedBans || d.Enabled != discordBefore.Enabled || d.BotToken != discordBefore.BotToken;
            Program.Cfg = n;
            Program.SaveConfig();
            Events.Add("info", "config", "Manager settings saved");
            if (n.HideManagerConsole != c.HideManagerConsole) AppWindow.ApplyConsole();   // shows or removes the console window
            if (relayChanged || n.AutoPortMap != c.AutoPortMap) PortMap.Retry();
            try { DiscordBot.OnConfigSaved(discordBefore); } catch (Exception e) { Events.Add("error", "discord", "Discord restart failed: " + e.Message); }
            if (whitelistChanged)
            {
                try
                {
                    if (n.WhitelistOnly && !Links.RoleWhitelistOn()) GameFiles.EnsureIniKey("connection", "whitelist", n.WhitelistFile);
                    else GameFiles.RemoveIniKey("connection", "whitelist");
                }
                catch (Exception e) { Events.Add("error", "config", "Couldn't update server.ini whitelist setting: " + e.Message); }
                Events.Add("info", "config", "Whitelist-only mode " + (n.WhitelistOnly ? "ON - players not on the whitelist are removed" : "off"));
                ThreadPool.QueueUserWorkItem(delegate { try { Links.SyncRoleWhitelist(); } catch (Exception e) { Log.Debug("links", "role whitelist: " + e.Message); } });
                if (n.WhitelistOnly) foreach (var op in ServerLog.OnlineList()) { var wp = op; ThreadPool.QueueUserWorkItem(delegate { Punish.EnforceWhitelist(wp); }); }
            }
            if (noticeChanged || linkedChanged) ThreadPool.QueueUserWorkItem(delegate { try { Punish.SyncBlacklist(false); } catch (Exception e) { Events.Add("error", "config", "Blacklist sync failed: " + e.Message); } });
            if (relayChanged)
            {
                Relay.Start();
                if (Server.Running) Events.Add("warn", "config", "Relay/port settings changed - restart the server so it uses the new game port.");
            }
            return new { ok = true, restartServer = relayChanged && Server.Running };
        }

        static object PlayerAction(Dictionary<string, object> b)
        {
            var c = Program.Cfg;
            string action = S(b, "action"), guid = S(b, "guid"), name = S(b, "name");
            int num = I(b, "num");
            string reason = (S(b, "reason") ?? "").Trim();
            bool announce = S(b, "announce") == "True" || S(b, "announce") == "true";
            var online = ServerLog.OnlineList().FirstOrDefault(p => (guid != null && p.Guid == guid) || (guid == null && num != 0 && p.Num == num));
            if (online != null) { name = online.Name; num = online.Num; guid = guid ?? online.Guid; }
            string by = (S(b, "by") ?? "").Trim();
            if (by.Length > 40) by = by.Substring(0, 40);
            if ((action == "warn" || action == "kick" || action == "ban") && (reason.Length == 0 || by.Length == 0))
                return R("A reason and the admin's name are both required.");
            if (by.Length == 0) by = c.DefaultAdmin;
            switch (action)
            {
                case "warn":
                    {
                        string r = Punish.Warn(guid, name, reason, "manager", by);
                        if (r == "ok:limit") return new { ok = true, limit = true };
                        return R(r);
                    }
                case "unwarn": return R(Punish.ClearWarnings(guid, reason.Length > 0 ? reason : "Warnings cleared", by));
                case "kick": return R(Punish.Kick(guid, name, reason, announce, "manager", by));
                case "ban":
                    {
                        string kind = S(b, "kind") ?? "ban-perm";
                        if (kind != "ban-session" && kind != "ban-temp" && kind != "ban-perm") return R("Unknown ban type.");
                        long secs = I(b, "seconds");
                        if (secs <= 0) secs = I(b, "minutes") * 60L;
                        return R(Punish.Ban(guid, name, kind, secs, reason, announce, "manager", by));
                    }
                case "unban": return R(Punish.Unban(guid, reason, "manager", by));
                case "whitelist":
                    {
                        string r = AddToList(c.WhitelistFile, guid, name);
                        if (r == "ok" && Server.Running) Server.SendCommand(c.WhitelistReloadCmd, "players");
                        return R(r);
                    }
                case "unwhitelist":
                    {
                        string r = RemoveFromList(c.WhitelistFile, guid);
                        if (r == "ok" && Server.Running) Server.SendCommand(c.WhitelistReloadCmd, "players");
                        return R(r);
                    }
                case "message":
                    return R(Server.SendCommand(S(b, "text"), "players"));
                case "note":
                    ServerLog.SetNote(guid, S(b, "text")); return Ok();
                case "forget":
                    ServerLog.ForgetPlayer(guid); return Ok();
                case "unlink":
                    return R(Links.Unlink(ServerLog.GetRecord(guid), by));
                case "link":
                    return R(Links.Link(ServerLog.GetRecord(guid), S(b, "discordId"), null, by));
            }
            return R("Unknown action.");
        }

        // White/blacklist files use the game's entry format (seen in mxbikes.exe: entry%d / guid / steamid):
        //   ; name
        //   [entry0]
        //   guid=FF011000010XXXXXXX
        // Bare GUID lines from older files are read too and rewritten in entry format.
        public class ListEntry { public string Guid; public string SteamId; public string Name; }

        public static List<ListEntry> ReadList(string p)
        {
            var res = new List<ListEntry>();
            if (p == null || !File.Exists(p)) return res;
            ListEntry cur = null; string pendingName = null;
            foreach (var raw in File.ReadAllLines(p))
            {
                string l = raw.Trim();
                if (l.Length == 0) continue;
                if (l.StartsWith(";")) { pendingName = l.TrimStart(';').Trim(); continue; }
                if (Regex.IsMatch(l, @"^\[entry\d+\]$", RegexOptions.IgnoreCase)) { cur = new ListEntry { Name = pendingName }; res.Add(cur); pendingName = null; continue; }
                var kv = Regex.Match(l, @"^(guid|steamid)\s*=\s*(\S+)", RegexOptions.IgnoreCase);
                if (kv.Success && cur != null) { if (kv.Groups[1].Value.ToLower() == "guid") cur.Guid = kv.Groups[2].Value.ToUpper(); else cur.SteamId = kv.Groups[2].Value; continue; }
                if (Regex.IsMatch(l, @"^[0-9A-Fa-f]{18}$")) { res.Add(new ListEntry { Guid = l.ToUpper(), Name = pendingName }); pendingName = null; cur = null; }
            }
            foreach (var e in res) if (e.Guid == null && e.SteamId != null) { ulong sid; if (ulong.TryParse(e.SteamId, out sid)) e.Guid = "FF01" + sid.ToString("X14"); }
            return res.Where(e => e.Guid != null).ToList();
        }

        static string WriteList(string p, List<ListEntry> entries)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < entries.Count; i++)
            {
                if (!string.IsNullOrEmpty(entries[i].Name)) sb.Append("; " + entries[i].Name.Replace("\r", "").Replace("\n", "") + "\n");
                sb.Append("[entry" + i + "]\nguid=" + entries[i].Guid + "\n\n");
            }
            return GameFiles.WriteWithBackup(p, sb.ToString());
        }

        public static string AddToList(string file, string guid, string name)
        {
            if (string.IsNullOrWhiteSpace(guid) || !Regex.IsMatch(guid, @"^[A-Za-z0-9]+$")) return "Invalid GUID.";
            string p = GameFiles.SafeServerPath(file);
            if (p == null) return "Bad list file name.";
            var list = ReadList(p);
            if (list.Any(e => e.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase))) return "ok";
            list.Add(new ListEntry { Guid = guid.ToUpper(), Name = ListName(guid, name) });
            return WriteList(p, list);
        }

        // "; Name | Discord 1234 (user)" above each entry, so the file shows who a GUID belongs to
        static string ListName(string guid, string name)
        {
            var r = ServerLog.GetRecord((guid ?? "").ToUpper());
            string n = (name ?? (r != null ? r.Names.LastOrDefault() : null) ?? "");
            int bar = n.IndexOf(" | Discord "); if (bar >= 0) n = n.Substring(0, bar);
            if (r != null && !string.IsNullOrEmpty(r.DiscordId)) n += " | Discord " + r.DiscordId + (string.IsNullOrEmpty(r.DiscordName) ? "" : " (" + r.DiscordName + ")");
            return n.Length == 0 ? null : n;
        }
        /// <summary>Updates the comment names in a list file (adds/removes Discord IDs). True if it changed.</summary>
        public static bool RefreshListNames(string file)
        {
            string p = GameFiles.SafeServerPath(file);
            if (p == null || !File.Exists(p)) return false;
            var list = ReadList(p); bool changed = false;
            foreach (var e in list) { string n = ListName(e.Guid, e.Name); if (n != e.Name) { e.Name = n; changed = true; } }
            return changed && WriteList(p, list) == "ok";
        }

        public static string RemoveFromList(string file, string guid)
        {
            string p = GameFiles.SafeServerPath(file);
            if (p == null || string.IsNullOrWhiteSpace(guid)) return "Bad request.";
            if (!File.Exists(p)) return "ok";
            var list = ReadList(p).Where(e => !e.Guid.Equals(guid.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            return WriteList(p, list);
        }
    }

    // ------------------------------------------------------------------ main
    public static class Program
    {
        public const string Version = "1.2.8";
        public static Config Cfg;
        public static string ManagerDir;
        static string cfgPath;
        static volatile bool quit;

        public static void SaveConfig()
        {
            try { lock (cfgPath) File.WriteAllText(cfgPath, Pretty(U.ToJson(Cfg))); } catch (Exception e) { Events.Add("error", "config", "Could not save config: " + e.Message); }
        }

        static string Pretty(string json)
        {
            var sb = new StringBuilder(); int ind = 0; bool q = false;
            for (int i = 0; i < json.Length; i++)
            {
                char ch = json[i];
                if (ch == '"' && (i == 0 || json[i - 1] != '\\')) q = !q;
                if (q) { sb.Append(ch); continue; }
                if (ch == '{' || ch == '[') { sb.Append(ch).Append("\r\n").Append(new string(' ', ++ind * 2)); }
                else if (ch == '}' || ch == ']') { sb.Append("\r\n").Append(new string(' ', --ind * 2)).Append(ch); }
                else if (ch == ',') { sb.Append(ch).Append("\r\n").Append(new string(' ', ind * 2)); }
                else if (ch == ':') sb.Append(": ");
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        public static void Shutdown() { quit = true; }

        delegate bool CtrlHandler(int ev);
        static CtrlHandler ctrlHandler;   // kept in a field so it isn't garbage-collected
        [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(CtrlHandler h, bool add);

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--apply-update") return Updates.Apply(args);         // the new version copying itself in (Update now)
            if (args.Length >= 1 && args[0] == "--remove-firewall-rules") return Uninstall.RemoveFirewallRules();   // elevated helper for Uninstall
            string exeDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
            ManagerDir = Directory.Exists(Path.Combine(exeDir, "www")) ? exeDir : Path.GetDirectoryName(exeDir);
            cfgPath = Path.Combine(ManagerDir, "config.json");
            try { Cfg = File.Exists(cfgPath) ? U.Json().Deserialize<Config>(File.ReadAllText(cfgPath)) : new Config(); }
            catch (Exception e) { Cfg = new Config(); Con.Show(); Console.WriteLine("config.json is invalid (" + e.Message + "), using defaults."); }
            // The manager is a window-less program: its console exists only while "run in the background" is off
            // (Windows Terminal ignores requests to hide a console, so it is created and removed instead).
            if (!args.Contains("--wait-port") && ShowRunning()) return 0;   // already running: bring its window up instead
            if (!Cfg.HideManagerConsole) Con.Show();
            if (string.IsNullOrEmpty(Cfg.ServerDir)) Cfg.ServerDir = Path.GetDirectoryName(ManagerDir);
            if (string.IsNullOrEmpty(Cfg.ModsDir)) Cfg.ModsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), @"PiBoSo\MX Bikes\mods");
            if (Cfg.RelayBlocked == null) Cfg.RelayBlocked = new List<string>();
            if (Cfg.RelayAllowed == null) Cfg.RelayAllowed = new List<string>();
            if (Cfg.FirewallBlocks == null) Cfg.FirewallBlocks = new List<FwRule>();
            if (Cfg.AlertKeywords == null) Cfg.AlertKeywords = new List<string>();
            if (Cfg.LogDisabled == null) Cfg.LogDisabled = new List<string>();
            // migrate the old number-based guesses to the commands confirmed in the live test
            if (Cfg.KickCmd == "!kick {num}") Cfg.KickCmd = "!kick {name}";
            if (Cfg.BanCmd == "!ban {num}") Cfg.BanCmd = "!eject {name}";
            if (Cfg.KickAnnounce == null || Cfg.KickAnnounce == "{name} was kicked: {reason}") Cfg.KickAnnounce = new Config().KickAnnounce;
            if (Cfg.BanAnnounce == null || Cfg.BanAnnounce == "{name} was banned: {reason}" || Cfg.BanAnnounce == "{name} {type}. Reason: {reason}") Cfg.BanAnnounce = new Config().BanAnnounce;
            if (Cfg.WarnMessage == "WARNING {count}/{limit} for {name}: {reason}") Cfg.WarnMessage = new Config().WarnMessage;
            if (string.IsNullOrWhiteSpace(Cfg.DefaultAdmin)) Cfg.DefaultAdmin = "Admin";
            if (string.IsNullOrWhiteSpace(Cfg.PermExpiresText)) Cfg.PermExpiresText = "1/1/3000";
            // earlier test defaults: notice repeated / kicked mid-load
            if (Cfg.BanNoticeSeconds == 12 || Cfg.BanNoticeSeconds == 60) Cfg.BanNoticeSeconds = 15;
            if (Cfg.BanNoticeRepeatSec == 8) Cfg.BanNoticeRepeatSec = 0;
            if (Cfg.BanNoticeDelaySec == 15) Cfg.BanNoticeDelaySec = 20;
            // old defaults (20 s wait + 15 s to read) -> message 25 s after joining, removed 5 s later
            if (Cfg.Discord != null && Cfg.Discord.Texts != null)
            {
                // 1.1.0 test builds pointed players at !link / !unlink in game chat, which the game never reports
                var dt = Cfg.Discord.Texts; var def = new BotTexts();
                if (dt.LinkedChat == null || dt.LinkedChat.Contains("!unlink")) dt.LinkedChat = def.LinkedChat;
                if (dt.WhitelistLinkChat == null || dt.WhitelistLinkChat.Contains("!link")) dt.WhitelistLinkChat = def.WhitelistLinkChat;
            }
            if (Cfg.BanNoticeDelaySec == 20 && Cfg.BanNoticeSeconds == 15) { Cfg.BanNoticeDelaySec = 25; Cfg.BanNoticeSeconds = 5; }
            if (Cfg.WarnLimitMessage == "{name} reached {limit} warnings - {action}") Cfg.WarnLimitMessage = "{name} reached {limit} warnings";
            SaveConfig();

            Log.Init(ManagerDir);
            Log.Cleanup(Cfg.LogRetentionDays);
            Uninstall.RetireLauncher();

            ServerLog.Init(ManagerDir);
            if (Cfg.Discord == null) Cfg.Discord = new DiscordConfig();
            Events.Add("info", "manager", "MXB Server Manager " + Version + " starting" + (U.IsAdmin() ? " (administrator)" : " (not administrator - firewall features disabled)"));
            if (!File.Exists(Path.Combine(Cfg.ServerDir ?? "", Cfg.ServerExe ?? "")))
                Events.Add("warn", "config", "Setup needed: couldn't find " + Cfg.ServerExe + " in " + Cfg.ServerDir + ". Put the manager folder inside your MX Bikes dedicated server folder, or open Settings and set the server folder and exe.");

            bool waitPort = args.Contains("--wait-port");
            for (int i = 0; ; i++)
            {
                try { Http.Start(Cfg.WebPort); break; }
                catch (Exception e)
                {
                    if (waitPort && i < 20) { Thread.Sleep(500); continue; }
                    Con.Show();   // it may be running in the background
                    Console.WriteLine("Could not open web UI port " + Cfg.WebPort + ": " + e.Message + "\r\nIs the manager already running? Press Enter to exit.");
                    Console.ReadLine(); return 1;
                }
            }

            Server.TryAttach();
            DiscordBot.Start();
            try { Punish.SyncBlacklist(false); } catch (Exception e) { Events.Add("error", "config", "Blacklist sync failed: " + e.Message); }
            // When this window closes, put bans back in the game's blacklist so banned players stay out while the manager isn't running.
            ctrlHandler = ev => { if (ev == 0) Events.Add("info", "manager", "Manager closed with Ctrl+C"); CleanupOnExit(); AppWindow.Close(); return false; };
            SetConsoleCtrlHandler(ctrlHandler, true);
            Con.Attached += () => { SetConsoleCtrlHandler(ctrlHandler, false); SetConsoleCtrlHandler(ctrlHandler, true); };
            // the setup wizard signals this to close the manager cleanly before updating it
            quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "MxbManager.Quit");
            ThreadPool.RegisterWaitForSingleObject(quitSignal, (s, t) => { Events.Add("info", "manager", "Closing for an update"); CleanupOnExit(); Shutdown(); }, null, -1, true);
            Relay.Start();
            PortMap.Start();
            ThreadPool.QueueUserWorkItem(delegate { try { GameFiles.Tracks(true); } catch { } });
            if (Cfg.AutoStartServer && !Server.Running) Server.Start();

            string url = "http://127.0.0.1:" + Cfg.WebPort + "/";
            UiUrl = url;
            try { AppWindow.Init(url); } catch (Exception e) { Con.Show(); Events.Add("warn", "manager", "Tray icon unavailable: " + e.Message); }
            Con.Banner = "  Web UI: " + url + "\r\n  Closing this window quits the manager and stops the traffic relay (players would lose connection).\r\n  To keep it running without this window: Settings > Windows & Background, or the tray icon.";
            Con.Write(ConsoleColor.Gray, "\r\n" + Con.Banner + "\r\n");
            if (Cfg.OpenBrowser && !args.Contains("--no-browser")) OpenUi(url);
            else if (args.Contains("--wait-port")) OpenUi(url);

            var sampler = new Thread(() =>
            {
                while (!quit)
                {
                    try { NetMon.SampleAdapters(); Relay.Sample(NetMon.Rx, NetMon.Tx); ServerLog.SaveHistoryIfDirty(); } catch (Exception e) { LoopError("sampler", e); }
                    if (U.Now() - lastCleanup > 3600000) { lastCleanup = U.Now(); Log.Cleanup(Cfg.LogRetentionDays); }
                    if (U.Now() - lastPunishTick > 5000) { lastPunishTick = U.Now(); try { Punish.Tick(); } catch (Exception e) { LoopError("punishments", e); } }
                    Thread.Sleep(1000);
                }
            });
            sampler.IsBackground = true; sampler.Start();

            while (!quit)
            {
                try { Server.Tick(); } catch (Exception e) { LoopError("server-monitor", e); }
                Thread.Sleep(400);
            }
            Events.Add("info", "manager", "Manager shutting down");
            CleanupOnExit();
            Relay.Stop();
            AppWindow.Close();
            return 0;
        }

        public static string UiUrl;
        static EventWaitHandle quitSignal;   // kept in a field so it isn't garbage-collected
        static int cleanedUp;
        /// <summary>Runs once when the manager closes (console X, tray Quit, or a restart as administrator).</summary>
        /// <summary>If this manager is already running, asks it to show its window (or opens the panel in the browser) and returns true.</summary>
        static bool ShowRunning()
        {
            var me = Process.GetCurrentProcess();
            string exe = me.MainModule.FileName;
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                if (p.Id == me.Id) continue;
                bool same; try { same = string.Equals(Path.GetFullPath(p.MainModule.FileName), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase); } catch { same = true; }
                if (!same) continue;
                string ui = "http://127.0.0.1:" + Cfg.WebPort + "/";
                try { var req = (HttpWebRequest)WebRequest.Create(ui + "api/ui/show"); req.Timeout = 4000; req.Proxy = null; using (req.GetResponse()) { } }
                catch { try { Process.Start(new ProcessStartInfo(ui) { UseShellExecute = true }); } catch { } }
                return true;
            }
            return false;
        }

        public static void CleanupOnExit()
        {
            if (Interlocked.Exchange(ref cleanedUp, 1) == 1) return;
            try { PortMap.Remove(); } catch { }
            try { if (Cfg.BanNoticeOnJoin) { Punish.SyncBlacklist(true); Events.Add("info", "manager", "Manager closing - bans written to the blacklist"); } } catch { }
            try { ServerLog.SaveHistoryIfDirty(); } catch { }
            Server.ShowWindowOnExit();
        }

        static long lastCleanup, lastPunishTick;
        static readonly Dictionary<string, long> loopErrAt = new Dictionary<string, long>();
        static void LoopError(string where, Exception e)
        {
            string key = where + e.Message;
            lock (loopErrAt)
            {
                long t;
                if (loopErrAt.TryGetValue(key, out t) && U.Now() - t < 60000) { Log.Debug(where, e.ToString()); return; }
                loopErrAt[key] = U.Now();
            }
            Log.Error(where, e.GetType().Name + ": " + e.Message + " | " + e.StackTrace.Replace("\r\n", " / "));
        }

        public static void OpenUi(string url)
        {
            if (Cfg.AppWindow && AppWindow.Show()) return;
            OpenInBrowser(url);
        }

        public static void OpenInBrowser(string url)
        {
            string[] edges = { @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files\Microsoft\Edge\Application\msedge.exe" };
            foreach (var e in edges)
                if (File.Exists(e)) { try { Process.Start(e, "--app=" + url + " --window-size=1500,950"); return; } catch { } }
            try { Process.Start(url); } catch { }
        }
    }
}
