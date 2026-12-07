// Linking Discord accounts to in-game GUIDs.
//
// The MX Bikes dedicated server never prints players' chat, so nothing typed in game can reach the manager.
// Linking is therefore proven by connecting:
//   1. In Discord the player types  /link player:<name, race number or GUID>
//   2. They (re)join the server within 5 minutes. Only the owner of that GUID can make it connect,
//      so the first connection after the request completes the link.
//   3. Game chat says "Bob is now linked to Discord user X". If that wasn't them, staff can unlink.
// Staff can also link anyone by hand from the player card in the manager.
//
// Players with the MXB In-game Plugin are linked automatically: the plugin puts "mxb:<GUID>" in their Discord status
// (Rich Presence party id) while they're on a server. The bot reads members' statuses (Presence Intent). When a GUID
// connects here and a member's status started claiming that GUID around the same time, that member is linked.
// If that didn't work (Discord closed, status turned off, intent off), the plugin's link code does it:
//   /link code:MXB-XXXX-...  (the GUID in base32 with a check), then join to confirm, like /link player:.
// Only admins can remove a link (Discord /unlink, the ticket button, or the manager).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace MxbManager
{
    public static class Links
    {
        class Pending { public string Guid; public string Name; public string DiscordId; public string DiscordName; public long At; public long Expires; }
        static readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>();   // by GUID
        static readonly Dictionary<string, List<long>> tries = new Dictionary<string, List<long>>();
        const long Window = 5 * 60000;
        static DiscordConfig C { get { return Program.Cfg.Discord ?? (Program.Cfg.Discord = new DiscordConfig()); } }
        static BotTexts T { get { return C.Texts ?? (C.Texts = new BotTexts()); } }

        public static string ServerName()
        {
            if (!string.IsNullOrWhiteSpace(T.ServerName)) return T.ServerName.Trim();
            return DiscordBot.GuildName ?? "the MX Bikes server";
        }

        /// <summary>Fills {placeholders}. Unknown ones are left as they are.</summary>
        public static string Fill(string template, Dictionary<string, string> v)
        {
            string s = template ?? "";
            if (!v.ContainsKey("server")) s = s.Replace("{server}", ServerName());
            foreach (var kv in v) s = s.Replace("{" + kv.Key + "}", kv.Value ?? "");
            return s;
        }

        static void Say(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !Server.Running) return;
            foreach (var line in text.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0)) Server.SendCommand(line, "discord");
        }

        public static PlayerRecord ByDiscord(string discordId)
        {
            if (string.IsNullOrEmpty(discordId)) return null;
            return ServerLog.HistoryList().FirstOrDefault(r => r.DiscordId == discordId);
        }

        public static bool HasPendingLink(string guid)
        {
            lock (pending) { Pending p; return guid != null && pending.TryGetValue(guid, out p) && p.Expires > U.Now(); }
        }

        // ------------------------------------------------------------ automatic linking (MXB In-game Plugin)
        class Claim { public string DiscordId, DiscordName, Guid; public long Since; }
        static readonly Dictionary<string, Claim> claims = new Dictionary<string, Claim>();   // by Discord user id
        static readonly HashSet<string> autoBusy = new HashSet<string>();
        static readonly Dictionary<string, long> autoWarned = new Dictionary<string, long>();
        const long AutoBefore = 90000, AutoAfter = 180000;   // the status may appear up to 1.5 min before or 3 min after the join

        /// <summary>A member's Discord status changed. guid = the GUID their MXB In-game Plugin claims, or null.</summary>
        public static void OnPresence(string discordId, string discordName, string guid)
        {
            if (!Valid(discordId)) return;
            lock (claims)
            {
                Claim c;
                if (guid == null) { claims.Remove(discordId); return; }
                if (claims.TryGetValue(discordId, out c) && c.Guid == guid) { if (discordName != null) c.DiscordName = discordName; return; }
                claims[discordId] = new Claim { DiscordId = discordId, DiscordName = discordName, Guid = guid, Since = U.Now() };
            }
            TryAuto(guid);
        }

        public static int ClaimCount() { lock (claims) return claims.Count; }

        /// <summary>Links a GUID that just connected to the one member whose status claims it, if the timing fits.</summary>
        public static void TryAuto(string guid)
        {
            if (guid == null || !C.LinkEnabled || !C.AutoLink) return;
            var on = ServerLog.OnlineList().FirstOrDefault(p => guid.Equals(p.Guid, StringComparison.OrdinalIgnoreCase));
            if (on == null) return;
            var rec = ServerLog.GetRecord(on.Guid);
            if (rec == null || !string.IsNullOrEmpty(rec.DiscordId)) return;
            List<Claim> mine;
            lock (claims) mine = claims.Values.Where(c => guid.Equals(c.Guid, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count == 0) return;
            if (mine.Count > 1) { WarnOnce(guid, "Automatic link skipped: " + mine.Count + " Discord accounts claim " + on.Name + " (GUID " + on.Guid + "). Link them by hand or with /link."); return; }
            var cl = mine[0];
            long d = cl.Since - on.Joined;
            if (d < -AutoBefore || d > AutoAfter) return;   // an old status, not this join
            var other = ByDiscord(cl.DiscordId);
            if (other != null) { WarnOnce(guid, "Automatic link skipped: Discord user " + (cl.DiscordName ?? cl.DiscordId) + " is already linked to " + other.Names.LastOrDefault() + ", not " + on.Name + ". An admin can change it."); return; }
            if (HasPendingLink(on.Guid)) return;   // a /link is waiting for this join: let it finish
            lock (autoBusy) { if (!autoBusy.Add(on.Guid)) return; }
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep((int)Math.Max(0, Math.Min(12000, 12000 - (U.Now() - on.Joined))));   // let their game load so they see the chat message
                    var now = ServerLog.GetRecord(on.Guid);
                    if (now == null || !string.IsNullOrEmpty(now.DiscordId) || ByDiscord(cl.DiscordId) != null) return;
                    if (!ServerLog.OnlineList().Any(p => p.Guid == on.Guid)) return;
                    lock (claims) { Claim c2; if (!claims.TryGetValue(cl.DiscordId, out c2) || c2.Guid != cl.Guid) return; }
                    Events.Add("info", "players", "Automatic link (MXB In-game Plugin): " + on.Name + " is Discord user " + (cl.DiscordName ?? cl.DiscordId));
                    Link(now, cl.DiscordId, cl.DiscordName, null, on.Name);
                }
                catch (Exception e) { Log.Error("links", "automatic link failed: " + e.Message); }
                finally { lock (autoBusy) autoBusy.Remove(on.Guid); }
            });
        }

        static void WarnOnce(string guid, string msg)
        {
            lock (autoWarned) { long t; if (autoWarned.TryGetValue(guid, out t) && U.Now() - t < 3600000) return; autoWarned[guid] = U.Now(); }
            Events.Add("warn", "players", msg);
        }

        // ------------------------------------------------------------ link codes (from the plugin's settings window)
        const string B32 = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        /// <summary>MXB-XXXX-... back to a GUID, or null if it isn't a valid code. Same format as the plugin's LinkCode.</summary>
        public static string FromCode(string code)
        {
            string t = Regex.Replace((code ?? "").ToUpperInvariant(), "[^0-9A-Z]", "");
            if (t.StartsWith("MXB")) t = t.Substring(3);
            t = t.Replace('O', '0').Replace('I', '1').Replace('L', '1');
            if (t.Length < 15 || t.Length > 70) return null;
            string body = t.Substring(0, t.Length - 2);
            var bytes = new List<byte>();
            int acc = 0, bits = 0;
            foreach (char ch in body)
            {
                int v = B32.IndexOf(ch); if (v < 0) return null;
                acc = (acc << 5) | v; bits += 5;
                if (bits >= 8) { bytes.Add((byte)((acc >> (bits - 8)) & 255)); bits -= 8; acc &= (1 << bits) - 1; }
            }
            string guid = System.Text.Encoding.ASCII.GetString(bytes.ToArray());
            if (!Regex.IsMatch(guid, "^[0-9A-F]{8,40}$")) return null;
            int c = 0; foreach (byte x in bytes) c = (c * 31 + x) % 1021;
            if (t.Substring(t.Length - 2) != "" + B32[c >> 5] + B32[c & 31]) return null;
            return guid;
        }

        /// <summary>/link code: - the code names the GUID; joining the server proves it's theirs.</summary>
        public static string RequestCode(string code, string discordId, string discordName)
        {
            string guid = FromCode(code);
            if (guid == null) return "❌ That isn't a valid link code. Copy it again from the MXB Plugin Settings window (it starts with MXB-).";
            if (ServerLog.GetRecord(guid) == null) return "❌ That rider hasn't been on this server yet. Join the server once, then use /link again.";
            return Request(guid, discordId, discordName);
        }

        // ------------------------------------------------------------ Discord /link
        /// <summary>/link player: starts a link. It completes when that GUID next connects. Returns the reply for Discord.</summary>
        public static string Request(string who, string discordId, string discordName)
        {
            if (!C.LinkEnabled) return "⛔ Account linking is turned off on this server.";
            if (string.IsNullOrWhiteSpace(who)) return "Tell me which rider is yours: your in-game name, race number, or GUID.";
            lock (tries)
            {
                List<long> l; if (!tries.TryGetValue(discordId, out l)) tries[discordId] = l = new List<long>();
                l.RemoveAll(t => U.Now() - t > 600000);
                if (l.Count >= 5) return "⏳ Too many tries. Wait a few minutes and try again.";
                l.Add(U.Now());
            }
            OnlinePlayer on; string err;
            var rec = DiscordBot.Resolve(who, out on, out err);
            if (rec == null) return "❌ " + (err ?? "No player found.") + " Join the server once first, then try again. Your GUID works too.";
            string name = on != null ? on.Name : rec.Names.LastOrDefault();
            if (rec.DiscordId == discordId) return "✅ You're already linked to **" + DiscordBot.Esc(name) + "**.";
            if (!string.IsNullOrEmpty(rec.DiscordId)) return "❌ **" + DiscordBot.Esc(name) + "** is already linked to another Discord account. Ask a staff member if that's wrong.";
            lock (pending)
            {
                foreach (var k in pending.Where(kv => kv.Value.Expires < U.Now() || kv.Value.DiscordId == discordId).Select(kv => kv.Key).ToList()) pending.Remove(k);
                Pending other;
                if (pending.TryGetValue(rec.Guid, out other)) return "⏳ Someone else is already linking **" + DiscordBot.Esc(name) + "**. Try again in a few minutes.";
                pending[rec.Guid] = new Pending { Guid = rec.Guid, Name = name, DiscordId = discordId, DiscordName = discordName, At = U.Now(), Expires = U.Now() + Window };
            }
            Events.Add("info", "players", "Link requested: " + name + " (GUID " + rec.Guid + ") by Discord user " + discordName + " - waiting for them to join");
            return "🔗 Almost done! To prove **" + DiscordBot.Esc(name) + "** is you, " + (on != null ? "**leave the server and join again**" : "**join the server**") +
                   " within 5 minutes. The link finishes as soon as you connect.\n-# GUID `" + rec.Guid + "`. Wrong rider? Run /link again with your GUID.";
        }

        /// <summary>Called for every player that connects: finishes a waiting /link.</summary>
        public static void OnJoin(OnlinePlayer p)
        {
            if (p == null || p.Guid == null) return;
            Pending w;
            lock (pending)
            {
                if (!pending.TryGetValue(p.Guid, out w)) w = null;
                else pending.Remove(p.Guid);
            }
            if (w == null) { TryAuto(p.Guid); return; }   // no /link waiting: maybe their plugin's Discord status links them
            if (w.Expires < U.Now() || !C.LinkEnabled) return;
            var rec = ServerLog.GetRecord(p.Guid);
            if (rec == null || !string.IsNullOrEmpty(rec.DiscordId)) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep(15000);   // let their game load so they see the chat message
                    Link(rec, w.DiscordId, w.DiscordName, null, p.Name);
                }
                catch (Exception e) { Log.Error("links", "finishing link failed: " + e.Message); }
            });
        }

        /// <summary>Links a GUID to a Discord account (from a confirmed /link, or by staff). Returns "ok" or an error.</summary>
        public static string Link(PlayerRecord rec, string discordId, string discordName, string by, string nameNow = null)
        {
            if (rec == null) return "Unknown player.";
            discordId = (discordId ?? "").Trim();
            if (!Valid(discordId)) return "That isn't a Discord user ID. Turn on Developer Mode in Discord, then right-click the user → Copy User ID.";
            if (string.IsNullOrWhiteSpace(discordName)) discordName = DiscordBot.UserName(discordId) ?? discordId;
            string name = nameNow ?? rec.Names.LastOrDefault();
            var old = ByDiscord(discordId);
            if (old == rec) return "ok";
            string replaced = rec.DiscordId;
            lock (ServerLog.Sync)
            {
                if (old != null) { old.DiscordId = null; old.DiscordName = null; old.LinkedAt = 0; }
                rec.DiscordId = discordId; rec.DiscordName = discordName; rec.LinkedAt = U.Now();
            }
            ServerLog.MarkDirty();
            Events.Add("info", "players", "LINK " + name + " (GUID " + rec.Guid + ") linked to Discord user " + discordName + (by != null ? " by " + by : "") +
                (old != null ? " (moved from " + old.Names.LastOrDefault() + ")" : "") + (replaced != null && replaced != discordId ? " (replaced an older link)" : ""));
            var v = new Dictionary<string, string> { { "name", name }, { "discord", discordName } };
            if (by == null) Say(Fill(T.LinkedChat, v));
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (replaced != null && replaced != discordId)
                    {
                        if (Valid(C.LinkedRoleId)) DiscordBot.SetRole(replaced, C.LinkedRoleId, false);
                        if (Valid(C.BannedRoleId)) DiscordBot.SetRole(replaced, C.BannedRoleId, false);
                    }
                    if (Valid(C.LinkedRoleId)) DiscordBot.SetRole(discordId, C.LinkedRoleId, true);
                    DiscordBot.OnLinked(rec, discordId);   // a Discord ban bans the rider; a rider ban restricts the member
                    DiscordBot.Dm(discordId, null, "🔗 " + Fill(T.LinkedDm, v), 0x5865F2);
                    Punish.SyncBlacklist(false);   // a linked player's ban now also goes in the blacklist
                    SyncRoleWhitelist();           // and a whitelisted role now lets them in
                }
                catch (Exception e) { Log.Debug("links", "after link: " + e.Message); }
            });
            return "ok";
        }

        /// <summary>Removes a link (from Discord /unlink or the manager).</summary>
        public static string Unlink(PlayerRecord rec, string by)
        {
            if (rec == null || string.IsNullOrEmpty(rec.DiscordId)) return "That player isn't linked.";
            string id = rec.DiscordId, dn = rec.DiscordName;
            lock (ServerLog.Sync) { rec.DiscordId = null; rec.DiscordName = null; rec.LinkedAt = 0; }
            ServerLog.MarkDirty();
            Events.Add("info", "players", "UNLINK " + rec.Names.LastOrDefault() + " (GUID " + rec.Guid + ") from Discord user " + dn + (by != null ? " by " + by : ""));
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (Valid(C.LinkedRoleId)) DiscordBot.SetRole(id, C.LinkedRoleId, false);
                    if (Valid(C.BannedRoleId)) DiscordBot.SetRole(id, C.BannedRoleId, false);
                    Punish.SyncBlacklist(false);
                    SyncRoleWhitelist();
                }
                catch (Exception e) { Log.Debug("links", "after unlink: " + e.Message); }
            });
            return "ok";
        }

        // ------------------------------------------------------------ whitelist by Discord role
        // In whitelist-only mode, linked members who have one of the whitelisted roles (or are mods/admins) may join.
        // They are added to the whitelist file (and taken off again if they lose the role, leave the Discord or unlink),
        // so the game's own whitelist agrees. Players someone whitelisted by hand are never removed.
        static Timer wlTimer;
        static readonly object wlLock = new object();
        public static void StartRoleWhitelist()
        {
            if (wlTimer != null) return;
            wlTimer = new Timer(delegate { try { SyncRoleWhitelist(); } catch (Exception e) { Log.Debug("links", "role whitelist: " + e.Message); } }, null, 30000, 300000);
        }
        static List<string> WlRoles() { return (C.WhitelistRoleIds ?? new List<string>()).Where(Valid).Select(x => x.Trim()).ToList(); }
        public static bool RoleWhitelistOn() { return Program.Cfg.WhitelistOnly && C.Enabled && WlRoles().Count > 0; }

        /// <summary>true = linked and has a whitelisted role (or is staff); false = no; null = Discord couldn't be asked.</summary>
        public static bool? HasWhitelistRole(PlayerRecord rec)
        {
            if (rec == null || string.IsNullOrEmpty(rec.DiscordId) || !RoleWhitelistOn()) return false;
            DiscordBot.Level lv; List<string> roles;
            if (!DiscordBot.MemberAccess(rec.DiscordId, out lv, out roles)) return null;
            var wl = WlRoles();
            return lv != DiscordBot.Level.Public || roles.Any(wl.Contains);
        }

        public static void SyncRoleWhitelist()
        {
            lock (wlLock)
            {
                var c = Program.Cfg;
                bool changed = false;
                foreach (var rec in ServerLog.HistoryList().Where(r => !string.IsNullOrEmpty(r.DiscordId) || r.RoleWhitelisted))
                {
                    bool? has = HasWhitelistRole(rec);
                    if (has == null) continue;   // Discord unreachable: change nothing
                    string name = rec.Names.LastOrDefault();
                    if (has.Value && !rec.RoleWhitelisted)
                    {
                        bool listed = Api.ReadList(GameFiles.SafeServerPath(c.WhitelistFile)).Any(e => rec.Guid.Equals(e.Guid, StringComparison.OrdinalIgnoreCase));
                        if (listed) continue;   // already whitelisted by hand: leave it that way
                        if (Api.AddToList(c.WhitelistFile, rec.Guid, name) != "ok") continue;
                        lock (ServerLog.Sync) rec.RoleWhitelisted = true;
                        changed = true;
                        Events.Add("info", "players", "WHITELIST " + name + " (GUID " + rec.Guid + ") added: has a whitelisted role in Discord (" + rec.DiscordName + ")");
                    }
                    else if (!has.Value && rec.RoleWhitelisted)
                    {
                        Api.RemoveFromList(c.WhitelistFile, rec.Guid);
                        lock (ServerLog.Sync) rec.RoleWhitelisted = false;
                        changed = true;
                        Events.Add("info", "players", "WHITELIST " + name + " (GUID " + rec.Guid + ") removed: no longer has a whitelisted Discord role");
                    }
                }
                if (changed)
                {
                    ServerLog.MarkDirty();
                    if (Server.Running && !string.IsNullOrWhiteSpace(c.WhitelistReloadCmd)) Server.SendCommand(c.WhitelistReloadCmd, "whitelist");
                }
            }
        }

        public static bool Valid(string id) { return !string.IsNullOrWhiteSpace(id) && Regex.IsMatch(id.Trim(), @"^\d{15,22}$"); }
    }
}
