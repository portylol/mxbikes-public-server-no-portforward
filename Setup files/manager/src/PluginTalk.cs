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
                    case "players": if (Auth(g("token"), guid, f) != null) Players(f); break;
                    case "act": { var ses = Auth(g("token"), guid, f); if (ses != null) Act(ses, g("action"), g("num"), g("name"), One(g("reason"), 120), f); break; }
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

        static void Players(Action<string, string> f)
        {
            f("ok", "1");
            int size = 40;
            foreach (var p in ServerLog.OnlineList().Take(60))
            {
                string v = p.Num + "|" + One(p.Name, 40).Replace("|", "/");
                size += v.Length + 3;
                if (size > 1300) break;
                f("p", v);
            }
        }

        static void Act(Session s, string action, string num, string name, string reason, Action<string, string> f)
        {
            int n; int.TryParse(num, out n);
            var p = ServerLog.OnlineList().FirstOrDefault(x => x.Num == n && x.Name == name);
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
