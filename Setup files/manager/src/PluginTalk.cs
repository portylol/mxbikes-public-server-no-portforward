// Talking to the MXB In-game Plugin of players on this server.
//
// The plugin sends small UDP packets to the same address the game is connected to (the playit address, or the
// public port). The relay sees them before the game would, answers them here, and never passes them on.
// Nothing else is needed: no extra port or tunnel.
//
// Every packet is text:  "MXBQ1\n" then key=value lines (plugin → manager)
//                        "MXBA1\n" then key=value lines (manager → plugin)
// t= says what it is, id= ties an answer to its question. Requests:
//   hello   guid name ver           → server, manager, message, force.<setting>=on|off, notices, block, admin, menu,
//                                      reasons, route (server-list address > playit address)
//   poll    guid [ack=<notice id>]  → any kick / ban / warning notice waiting for this player (sent every 2 s)
//   login1  guid                    → salt, iter, nonce            (in-game admin password, step 1)
//   login2  guid nonce proof        → ok, token                    proof = HMAC-SHA256(PBKDF2(password, salt), nonce)
//   players guid token              → p=<num>|<name> per player online
//   act     guid token action num name reason → ok, msg            action: warn kick ban1h ban1d ban7d banperm
// The manager can also send a notice straight away ("t=notice") to the address the player last polled from.
// The password itself never travels: only a one-time proof of it.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MxbManager
{
    public static class PluginTalk
    {
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("MXBQ1\n");
        class Client { public string Guid, Name, Ver, Key; public EndPoint Ep; public long LastSeen; }
        class Notice { public int Id; public List<KeyValuePair<string, string>> F = new List<KeyValuePair<string, string>>(); public long Until; }
        class Session { public string Guid, Name; public long Expires; }

        static readonly object lk = new object();
        static readonly Dictionary<string, Client> clients = new Dictionary<string, Client>();      // by GUID
        static readonly Dictionary<string, Notice> notices = new Dictionary<string, Notice>();      // by GUID
        static readonly Dictionary<string, KeyValuePair<string, long>> nonces = new Dictionary<string, KeyValuePair<string, long>>();   // GUID → nonce, expiry
        static readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();   // token → session
        static readonly Dictionary<string, List<long>> loginFails = new Dictionary<string, List<long>>();
        static readonly Dictionary<string, List<long>> rate = new Dictionary<string, List<long>>();
        static readonly Dictionary<string, long> logged = new Dictionary<string, long>();
        static Socket sock;
        static int noticeSeq;
        static long windowStart; static int windowCount;
        public static long Answered;

        static PluginConfig P { get { return Program.Cfg.Plugin ?? (Program.Cfg.Plugin = new PluginConfig()); } }

        public static bool IsQuery(byte[] buf, int n)
        {
            if (n < Magic.Length || n > 2048) return false;
            for (int i = 0; i < Magic.Length; i++) if (buf[i] != Magic[i]) return false;
            return true;
        }

        /// <summary>The forced settings as the plugin names them: key → "on"/"off".</summary>
        public static Dictionary<string, string> Forced()
        {
            var p = P;
            var d = new Dictionary<string, string>();
            Action<string, string> add = (k, v) => { v = (v ?? "").Trim().ToLower(); if (v == "on" || v == "off") d[k] = v; };
            add("notices", p.ForceNotices);
            add("playit_from_list", p.ForcePlayitFromList);
            add("join_hint", p.ForceJoinHint);
            return d;
        }

        static string One(string s, int max) { s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim(); return s.Length > max ? s.Substring(0, max) : s; }

        /// <summary>Has this player's plugin been in touch in the last few seconds?</summary>
        public static bool HasPlugin(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return false;
            lock (lk) { Client c; return clients.TryGetValue(guid, out c) && U.Now() - c.LastSeen < 10000; }
        }

        public static int PluginPlayers() { lock (lk) return clients.Values.Count(c => U.Now() - c.LastSeen < 10000); }

        /// <summary>
        /// Shows a full-screen notice in the player's game (kick, ban, banned, warn). Returns how many seconds to wait
        /// before removing them, or 0 if they don't have the plugin (or notices are off).
        /// </summary>
        public static int NoticeFor(string guid, string kind, string by, string reason, string expires, int seconds)
        {
            var p = P;
            if (!HasPlugin(guid)) return 0;
            if (kind != "warn" && !p.KickBanNotices) return 0;
            int secs = kind == "warn" ? 0 : Math.Max(0, Math.Min(60, seconds));
            var n = new Notice { Id = Interlocked.Increment(ref noticeSeq), Until = U.Now() + Math.Max(secs, 8) * 1000L + 20000 };
            Action<string, string> f = (k, v) => n.F.Add(new KeyValuePair<string, string>(k, One(v, 160)));
            f("notice", n.Id.ToString()); f("kind", kind); f("by", by); f("reason", reason); f("expires", expires); f("secs", secs.ToString());
            f("server", Program.Cfg.JoinName);
            Client c;
            lock (lk) { notices[guid] = n; clients.TryGetValue(guid, out c); }
            if (c != null && c.Ep != null && sock != null)
            {
                try { var b = Build("notice", null, n.F); sock.SendTo(b, c.Ep); } catch (Exception e) { Log.Debug("plugin", "notice push failed: " + e.Message); }
            }
            Events.Add("info", "plugin", "Showing a " + kind + " notice in " + (c != null ? c.Name : guid) + "'s game" + (secs > 0 ? " for " + secs + " s" : ""));
            return secs;
        }

        static byte[] Build(string t, string id, IEnumerable<KeyValuePair<string, string>> f)
        {
            var sb = new StringBuilder("MXBA1\n");
            sb.Append("t=").Append(t).Append('\n');
            if (id != null) sb.Append("id=").Append(id).Append('\n');
            foreach (var kv in f) sb.Append(kv.Key).Append('=').Append(One(kv.Value, 300)).Append('\n');
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        static bool Limited(string key, int perSecond)
        {
            long now = U.Now();
            lock (rate)
            {
                if (now - windowStart > 1000) { windowStart = now; windowCount = 0; }
                if (++windowCount > 300) return true;
                List<long> l; if (!rate.TryGetValue(key, out l)) rate[key] = l = new List<long>();
                l.RemoveAll(x => now - x > 1000);
                if (l.Count >= perSecond) return true;
                l.Add(now);
                if (rate.Count > 3000) rate.Clear();
                return false;
            }
        }

        /// <summary>Called by the relay for every plugin packet.</summary>
        public static void Handle(Socket s, byte[] buf, int n, EndPoint from, string key)
        {
            sock = s;
            if (Limited(key, 20)) return;
            var q = new Dictionary<string, string>();
            foreach (var line in Encoding.UTF8.GetString(buf, Magic.Length, n - Magic.Length).Split('\n'))
            {
                int i = line.IndexOf('=');
                if (i > 0) { string k = line.Substring(0, i).Trim(); if (!q.ContainsKey(k)) q[k] = line.Substring(i + 1).Trim(); }
            }
            Func<string, string> g = k => q.ContainsKey(k) ? q[k] : "";
            string t = g("t"); if (t == "") t = "hello";
            string id = g("id"), guid = One(g("guid"), 40).ToUpperInvariant();
            var a = new List<KeyValuePair<string, string>>();
            Action<string, string> f = (k, v) => a.Add(new KeyValuePair<string, string>(k, v ?? ""));
            try
            {
                switch (t)
                {
                    case "hello": Hello(guid, One(g("name"), 60), One(g("ver"), 20), from, key, f); break;
                    case "poll": Poll(guid, g("ack"), from, key, f); break;
                    case "login1": Login1(guid, key, f); break;
                    case "login2": Login2(guid, g("nonce"), g("proof"), key, f); break;
                    case "players": Players(f); break;
                    case "info": Info(f); break;
                    case "card": Card(guid, g("token"), g("num"), g("name"), f); break;
                    case "act": { var ses = Auth(g("token"), guid, f); if (ses != null) Act(ses, g("action"), g("num"), g("name"), One(g("reason"), 120), f); break; }
                    case "say": { var ses = Auth(g("token"), guid, f); if (ses != null) Say(ses, One(g("text"), 200), f); break; }
                    case "report": Report(guid, g("num"), g("name"), One(g("reason"), 120), f); break;
                    default: f("ok", "0"); f("error", "unknown request"); break;
                }
            }
            catch (Exception e) { a.Clear(); f("ok", "0"); f("error", "manager error: " + e.Message); Log.Error("plugin", t + ": " + e.Message); }
            try { s.SendTo(Build(t, id, a), from); Interlocked.Increment(ref Answered); }
            catch (Exception e) { Log.Debug("plugin", "Couldn't answer the plugin at " + key + ": " + e.Message); }
        }

        static void Seen(string guid, string name, string ver, EndPoint from, string key)
        {
            if (guid.Length == 0) return;
            lock (lk)
            {
                Client c; if (!clients.TryGetValue(guid, out c)) clients[guid] = c = new Client { Guid = guid };
                if (!string.IsNullOrEmpty(name)) c.Name = name;
                if (!string.IsNullOrEmpty(ver)) c.Ver = ver;
                c.Ep = from; c.Key = key; c.LastSeen = U.Now();
                if (clients.Count > 2000) foreach (var old in clients.Values.Where(x => U.Now() - x.LastSeen > 3600000).Select(x => x.Guid).ToList()) clients.Remove(old);
            }
        }

        static void Hello(string guid, string name, string ver, EndPoint from, string key, Action<string, string> f)
        {
            Seen(guid, name, ver, from, key);
            var p = P;
            f("server", Program.Cfg.JoinName);
            f("manager", Program.Version);
            if (!string.IsNullOrWhiteSpace(p.ForceMessage)) f("message", p.ForceMessage);
            var forced = Forced();
            foreach (var kv in forced) f("force." + kv.Key, kv.Value);
            f("notices", p.KickBanNotices ? "1" : "0");
            f("block", p.BlockControls ? "1" : "0");
            f("admin", string.IsNullOrEmpty(p.AdminPasswordHash) ? "0" : "1");
            f("menu", p.MenuForEveryone ? "all" : "admins");
            f("reasons", string.Join(";", (p.AdminReasons ?? new List<string>()).Select(x => (x ?? "").Replace(";", ",").Trim()).Where(x => x.Length > 0).Take(12)));
            string from1 = Plugin.ListAddress(), to = (Program.Cfg.PlayitAddress ?? "").Trim();
            if (p.AutoRoute && !string.IsNullOrEmpty(from1) && to.Length > 0) f("route", from1 + ">" + to);
            bool first;
            lock (logged) { long tm; first = !logged.TryGetValue(guid, out tm) || U.Now() - tm > 600000; if (first) logged[guid] = U.Now(); }
            if (first)
                Events.Add("info", "plugin", (name.Length > 0 ? name : "?") + (guid.Length > 0 ? " (GUID " + guid + ")" : "") + " joined with the MXB In-game Plugin " + ver +
                    (forced.Count > 0 ? " - sent your forced settings: " + string.Join(", ", forced.Select(kv => kv.Key + " " + kv.Value)) : ""));
        }

        static void Poll(string guid, string ack, EndPoint from, string key, Action<string, string> f)
        {
            Seen(guid, null, null, from, key);
            Notice n;
            lock (lk)
            {
                if (!notices.TryGetValue(guid, out n)) return;
                if (n.Until < U.Now() || n.Id.ToString() == ack) { notices.Remove(guid); return; }
            }
            foreach (var kv in n.F) f(kv.Key, kv.Value);
        }

        // ---------- admin login: the password never travels, only an HMAC of a one-time nonce keyed with its PBKDF2 hash
        static void Login1(string guid, string key, Action<string, string> f)
        {
            var p = P;
            if (string.IsNullOrEmpty(p.AdminPasswordHash)) { f("ok", "0"); f("error", "This server has no in-game admin password. Set one in the MXB Server Manager: Settings → In-game Plugin."); return; }
            if (TooManyFails(key)) { f("ok", "0"); f("error", "Too many wrong passwords. Try again in 10 minutes."); return; }
            var nb = new byte[16]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nb);
            string nonce = BitConverter.ToString(nb).Replace("-", "").ToLower();
            lock (lk) nonces[guid + "|" + key] = new KeyValuePair<string, long>(nonce, U.Now() + 60000);
            f("ok", "1"); f("salt", p.AdminPasswordSalt); f("iter", "100000"); f("nonce", nonce);
        }

        static bool TooManyFails(string key)
        {
            string ip = key.Contains(":") ? key.Substring(0, key.LastIndexOf(':')) : key;
            lock (loginFails) { List<long> l; if (!loginFails.TryGetValue(ip, out l)) return false; l.RemoveAll(x => U.Now() - x > 600000); return l.Count >= 5; }
        }
        static void Fail(string key)
        {
            string ip = key.Contains(":") ? key.Substring(0, key.LastIndexOf(':')) : key;
            lock (loginFails) { List<long> l; if (!loginFails.TryGetValue(ip, out l)) loginFails[ip] = l = new List<long>(); l.Add(U.Now()); }
        }

        static void Login2(string guid, string nonce, string proof, string key, Action<string, string> f)
        {
            var p = P;
            KeyValuePair<string, long> want;
            bool have;
            lock (lk) { have = nonces.TryGetValue(guid + "|" + key, out want); if (have) nonces.Remove(guid + "|" + key); }
            if (!have || want.Value < U.Now() || want.Key != nonce || string.IsNullOrEmpty(p.AdminPasswordHash)) { f("ok", "0"); f("error", "Login expired. Try again."); return; }
            if (TooManyFails(key)) { f("ok", "0"); f("error", "Too many wrong passwords. Try again in 10 minutes."); return; }
            byte[] expect;
            using (var h = new HMACSHA256(Convert.FromBase64String(p.AdminPasswordHash))) expect = h.ComputeHash(Encoding.ASCII.GetBytes(nonce));
            byte[] got;
            try { got = Hex(proof); } catch { got = new byte[0]; }
            int diff = expect.Length ^ got.Length;
            for (int i = 0; i < Math.Min(expect.Length, got.Length); i++) diff |= expect[i] ^ got[i];
            string name; lock (lk) { Client c; name = clients.TryGetValue(guid, out c) ? c.Name : guid; }
            if (diff != 0)
            {
                Fail(key);
                Events.Add("warn", "plugin", "Wrong in-game admin password from " + (name ?? guid) + " (GUID " + guid + ")");
                f("ok", "0"); f("error", "Wrong password."); return;
            }
            var tb = new byte[16]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(tb);
            string token = BitConverter.ToString(tb).Replace("-", "").ToLower();
            lock (lk) { sessions[token] = new Session { Guid = guid, Name = name ?? guid, Expires = U.Now() + 12 * 3600000L }; }
            Events.Add("info", "plugin", (name ?? guid) + " (GUID " + guid + ") logged in as an in-game admin");
            f("ok", "1"); f("token", token);
        }

        static byte[] Hex(string s)
        {
            s = (s ?? "").Trim();
            var b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
            return b;
        }

        static Session Auth(string token, string guid, Action<string, string> f)
        {
            Session s;
            lock (lk) { if (!sessions.TryGetValue(token ?? "", out s) || s.Expires < U.Now() || s.Guid != guid) s = null; }
            if (s == null) { f("ok", "0"); f("error", "login"); }
            return s;
        }

        static string Dur(long sec) { var s = TimeSpan.FromSeconds(Math.Max(0, sec)); return s.TotalDays >= 1 ? (int)s.TotalDays + "d " + s.Hours + "h" : s.TotalHours >= 1 ? (int)s.TotalHours + "h " + s.Minutes + "m" : s.Minutes + "m"; }
        static string Ago(long t) { if (t <= 0) return "never"; var s = TimeSpan.FromMilliseconds(U.Now() - t); return s.TotalDays >= 1 ? (int)s.TotalDays + "d ago" : s.TotalHours >= 1 ? (int)s.TotalHours + "h ago" : Math.Max(1, (int)s.TotalMinutes) + "m ago"; }

        // the server at a glance, for the menu's Server page and the on-track widget
        static void Info(Action<string, string> f)
        {
            var c = Program.Cfg;
            var online = ServerLog.OnlineList();
            f("ok", "1");
            f("server", c.JoinName);
            f("running", Server.Running ? "1" : "0");
            f("players", online.Count(x => !x.Spectator).ToString());
            f("spectators", online.Count(x => x.Spectator).ToString());
            f("max", Stats.IniGet("connection", "maxclient") ?? "");
            f("track", ServerLog.CurrentTrack ?? Stats.IniGet("event", "track") ?? "");
            f("session", string.IsNullOrEmpty(ServerLog.Session) ? "" : System.Text.RegularExpressions.Regex.Replace(ServerLog.Session, @"\s+-\s+\[.*$", ""));
            if (Server.Running) f("uptime", Dur((U.Now() - Server.StartedAt) / 1000));
            string rm = Stats.IniGet("race", "race_minutes"), pr = Stats.IniGet("race", "practice_length"), wu = Stats.IniGet("race", "warmup_length");
            if (!string.IsNullOrEmpty(rm)) f("race", rm + " min");
            if (!string.IsNullOrEmpty(pr)) f("practice", pr + " min");
            if (!string.IsNullOrEmpty(wu)) f("warmup", wu + " min");
            string cond = Stats.IniGet("weather", "conditions");
            f("weather", cond == "1" ? "Cloudy" : cond == "2" ? "Rainy" : "Clear");
            var d = c.Discord;
            if (d != null && !string.IsNullOrWhiteSpace(d.InviteUrl)) f("discord", d.InviteUrl.Trim());
            if (!string.IsNullOrWhiteSpace(c.PlayitAddress)) f("address", c.PlayitAddress.Trim());
            if (c.WarnLimit > 0) f("warn_limit", c.WarnLimit.ToString());
            f("manager", Program.Version);
            f("plugin_players", PluginPlayers().ToString());
        }

        // a player card, like the Discord one: what everyone may see, plus staff fields for logged-in admins (and your own card)
        static void Card(string guid, string token, string num, string name, Action<string, string> f)
        {
            var online = ServerLog.OnlineList();
            OnlinePlayer on = null;
            if (num == "me") on = online.FirstOrDefault(x => x.Guid == guid);
            else on = FindListed(num, name);
            if (on == null) { f("ok", "0"); f("error", "That player isn't on the server any more."); return; }
            PlayerRecord r = null;
            try { r = ServerLog.GetRecord(on.Guid); } catch (Exception e) { Log.Debug("plugin", "card: no record: " + e.Message); }
            bool admin; lock (lk) { Session ses; admin = token != "" && sessions.TryGetValue(token, out ses) && ses.Expires > U.Now() && ses.Guid == guid; }
            bool staff = admin || on.Guid == guid;
            var L = (Program.Cfg.Discord ?? new DiscordConfig()).Card ?? new CardLayout();
            Func<string, bool> show = vis => vis == "all" || vis == null || (vis == "staff" && staff);
            Action<string, string> row = (k, v) => f("f", k + "|" + One(string.IsNullOrEmpty(v) ? "-" : v, 120).Replace("|", "/"));
            Action<Action> safe = a => { try { a(); } catch (Exception e) { Log.Debug("plugin", "card field skipped: " + e.Message); } };
            f("ok", "1");
            f("name", on.Name); f("num", on.Num.ToString()); f("you", on.Guid == guid ? "1" : "0"); f("admin", admin ? "1" : "0");
            f("plugin", HasPlugin(on.Guid) ? "1" : "0");
            if (show(L.Status)) row("Status", "Online now, #" + on.Num + (on.Spectator ? " (spectating)" : "") + " for " + Dur((U.Now() - on.Joined) / 1000));
            if (r != null)
            {
                if (show(L.PlayTime)) safe(() => row("Play time", Dur(r.TotalSeconds) + " over " + r.Joins + " join" + (r.Joins == 1 ? "" : "s")));
                if (show(L.FirstSeen)) safe(() => row("First seen", r.FirstSeen > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(r.FirstSeen).ToLocalTime().ToString("MMM d, yyyy") + " (" + Ago(r.FirstSeen) + ")" : "-"));
                if (show(L.Names)) safe(() => { var names = r.Names ?? new List<string>(); if (names.Count > 1) row("Also known as", string.Join(", ", names.Take(names.Count - 1).Reverse().Take(5))); });
                if (show(L.Discord)) safe(() => row("Discord", string.IsNullOrEmpty(r.DiscordId) ? "not linked" : (string.IsNullOrEmpty(r.DiscordName) ? "linked" : "@" + r.DiscordName)));
                if (show(L.Guid)) safe(() => row("GUID", r.Guid));
                if (show(L.Warnings)) safe(() => row("Warnings", Punish.ActiveWarnings(r) + (Program.Cfg.WarnLimit > 0 ? " of " + Program.Cfg.WarnLimit : "")));
                if (show(L.Punishments)) safe(() =>
                {
                    row("Kicks / bans", r.Kicks + " / " + r.Bans);
                    List<Sanction> recent; lock (ServerLog.Sync) recent = (r.Sanctions ?? new List<Sanction>()).OrderByDescending(x => x.T).Take(4).ToList();
                    foreach (var x in recent) f("h", new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(x.T).ToLocalTime().ToString("MM/dd") + "|" + x.Action + "|" + One(x.Reason, 60).Replace("|", "/") + "|" + One(x.By, 30).Replace("|", "/"));
                });
                if (admin) safe(() => { if (!string.IsNullOrWhiteSpace(r.Notes)) row("Notes", r.Notes); });
            }
        }

        static void Players(Action<string, string> f)
        {
            f("ok", "1");
            int size = 40;
            foreach (var p in ServerLog.OnlineList().Take(60))
            {
                string v = p.Num + "|" + One(p.Name, 40).Replace("|", "/") + "|" + (p.Spectator ? 1 : 0) + "|" + Math.Max(0, (U.Now() - p.Joined) / 60000) + "|" + (HasPlugin(p.Guid) ? 1 : 0);
                size += v.Length + 3;
                if (size > 1350) break;
                f("p", v);
            }
        }

        static string ListName(string n) { return One(n, 40).Replace("|", "/"); }

        // the player the plugin means: its race number, and the name as the plugin's list showed it
        static OnlinePlayer FindListed(string num, string name)
        {
            int n; if (!int.TryParse(num, out n)) return null;
            var online = ServerLog.OnlineList();
            name = (name ?? "").Trim();
            return online.FirstOrDefault(x => x.Num == n && (name == "" || ListName(x.Name) == name || x.Name == name))
                ?? online.FirstOrDefault(x => x.Num == n && ListName(x.Name).Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        static readonly Dictionary<string, long> reported = new Dictionary<string, long>();
        static void Report(string guid, string num, string name, string reason, Action<string, string> f)
        {
            lock (reported) { long t; if (reported.TryGetValue(guid, out t) && U.Now() - t < 60000) { f("ok", "0"); f("error", "You can report again in a minute."); return; } reported[guid] = U.Now(); }
            var p = FindListed(num, name);
            if (p == null) { f("ok", "0"); f("error", "That player isn't on the server any more."); return; }
            var me = ServerLog.OnlineList().FirstOrDefault(x => x.Guid == guid);
            string who = me != null ? me.Name : guid;
            Events.Add("warn", "alerts", "In-game report from " + who + ": #" + p.Num + " " + p.Name + " (GUID " + p.Guid + ") - " + (string.IsNullOrWhiteSpace(reason) ? "no reason given" : reason));
            f("ok", "1"); f("msg", "Reported " + p.Name + " to the server's admins.");
        }

        static void Say(Session s, string text, Action<string, string> f)
        {
            if (string.IsNullOrWhiteSpace(text)) { f("ok", "0"); f("error", "Type a message first."); return; }
            if (text.StartsWith("/") || text.StartsWith("!")) { f("ok", "0"); f("error", "Server commands can't be sent from the game."); return; }
            string r = Server.SendCommand(text, "plugin");
            Events.Add("info", "plugin", s.Name + " in game: server message \"" + text + "\"" + (r == "ok" ? "" : " - failed: " + r));
            if (r != "ok") { f("ok", "0"); f("error", r); return; }
            f("ok", "1"); f("msg", "Sent to the server chat.");
        }

        static void Act(Session s, string action, string num, string name, string reason, Action<string, string> f)
        {
            var p = FindListed(num, name);
            if (p == null) { f("ok", "0"); f("error", name + " isn't on the server any more."); return; }
            if (string.IsNullOrWhiteSpace(reason)) reason = "No reason given";
            string by = s.Name + " (in game)";
            long secs = action == "ban1h" ? 3600 : action == "ban1d" ? 86400 : action == "ban7d" ? 7 * 86400 : 0;
            string what;
            switch (action)
            {
                case "warn": what = "Warning " + p.Name; break;
                case "kick": what = "Kicking " + p.Name; break;
                case "ban1h": case "ban1d": case "ban7d": what = "Banning " + p.Name + " for " + (secs == 3600 ? "1 hour" : secs == 86400 ? "1 day" : "7 days"); break;
                case "banperm": what = "Banning " + p.Name + " permanently"; break;
                default: f("ok", "0"); f("error", "Unknown action."); return;
            }
            Events.Add("info", "plugin", s.Name + " in game: " + what + " - " + reason);
            var pp = p; string act = action, rsn = reason;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string r = act == "warn" ? Punish.Warn(pp.Guid, pp.Name, rsn, "plugin", by)
                             : act == "kick" ? Punish.Kick(pp.Guid, pp.Name, rsn, true, "plugin", by)
                             : Punish.Ban(pp.Guid, pp.Name, act == "banperm" ? "ban-perm" : "ban-temp", secs, rsn, true, "plugin", by);
                    if (r != "ok") Events.Add("warn", "plugin", what + " from the game failed: " + r);
                }
                catch (Exception e) { Log.Error("plugin", "in-game action failed: " + e.Message); }
            });
            f("ok", "1"); f("msg", what + "…");
        }
    }
}
