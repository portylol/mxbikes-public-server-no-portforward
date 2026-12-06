// Linking Discord accounts to in-game GUIDs, and in-game "!" commands for linked staff.
//
// Linking (the code is shown in game and typed in Discord, never the other way round):
//   1. In game the player types  !link       -> chat shows "Bob: your link code is 482913 ..."
//   2. In Discord they type      /link 482913 -> their Discord account is linked to Bob's GUID
//   3. Game chat says "Bob is now linked to Discord user X. Not you? Type !unlink"
// Codes are shown in public chat, so the Discord side (which carries the staff roles) is the one that has to prove
// itself privately: someone copying a code can only attach THEIR Discord account to someone else's GUID, which gives
// them nothing (permissions come from the Discord account) and the GUID's owner sees it in chat and can !unlink.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace MxbManager
{
    public static class Links
    {
        class Pending { public string Guid; public string Name; public long Expires; }
        static readonly Dictionary<string, Pending> codes = new Dictionary<string, Pending>();
        static readonly Dictionary<string, List<long>> tries = new Dictionary<string, List<long>>();
        static readonly Dictionary<string, long> said = new Dictionary<string, long>();   // our own chat lines (not commands)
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
            foreach (var line in text.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                lock (said) said[line] = U.Now();
                Server.SendCommand(line, "discord");
            }
        }

        public static PlayerRecord ByDiscord(string discordId)
        {
            if (string.IsNullOrEmpty(discordId)) return null;
            return ServerLog.HistoryList().FirstOrDefault(r => r.DiscordId == discordId);
        }

        static string NewCode()
        {
            var b = new byte[4];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            return (BitConverter.ToUInt32(b, 0) % 900000 + 100000).ToString();
        }

        // ------------------------------------------------------------ Discord side
        /// <summary>/link code: finishes a link started in game. Returns the reply for Discord.</summary>
        public static string Complete(string code, string discordId, string discordName)
        {
            if (!C.LinkEnabled) return "⛔ Account linking is turned off on this server.";
            code = Regex.Replace(code ?? "", @"\D", "");
            lock (tries)
            {
                List<long> l; if (!tries.TryGetValue(discordId, out l)) tries[discordId] = l = new List<long>();
                l.RemoveAll(t => U.Now() - t > 600000);
                if (l.Count >= 5) return "⏳ Too many tries. Wait a few minutes and try again.";
                l.Add(U.Now());
            }
            Pending p;
            lock (codes)
            {
                foreach (var k in codes.Where(kv => kv.Value.Expires < U.Now()).Select(kv => kv.Key).ToList()) codes.Remove(k);
                if (!codes.TryGetValue(code, out p)) return "❌ That code isn't valid or has expired. In game, type **!link** in chat to get a new one.";
                codes.Remove(code);
            }
            var rec = ServerLog.GetRecord(p.Guid);
            if (rec == null) return "❌ That player isn't known to the server any more.";
            if (rec.DiscordId == discordId) return "✅ You're already linked to **" + DiscordBot.Esc(rec.Names.LastOrDefault()) + "**.";
            if (!string.IsNullOrEmpty(rec.DiscordId)) return "❌ **" + DiscordBot.Esc(p.Name) + "** is already linked to another Discord account. They can type **!unlink** in game first.";
            // one GUID per Discord account: move an older link
            var old = ByDiscord(discordId);
            lock (ServerLog.Sync)
            {
                if (old != null) { old.DiscordId = null; old.DiscordName = null; old.LinkedAt = 0; }
                rec.DiscordId = discordId; rec.DiscordName = discordName; rec.LinkedAt = U.Now();
            }
            ServerLog.MarkDirty();
            Events.Add("info", "players", "LINK " + p.Name + " (GUID " + p.Guid + ") linked to Discord user " + discordName + (old != null ? " (moved from " + old.Names.LastOrDefault() + ")" : ""));
            var v = new Dictionary<string, string> { { "name", p.Name }, { "discord", discordName } };
            Say(Fill(T.LinkedChat, v));
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (Valid(C.LinkedRoleId)) DiscordBot.SetRole(discordId, C.LinkedRoleId, true);
                    if (rec.BanType != null && C.LinkedBans && Valid(C.BannedRoleId)) DiscordBot.SetRole(discordId, C.BannedRoleId, true);
                    Punish.SyncBlacklist(false);   // a linked player's ban now also goes in the blacklist
                    SyncRoleWhitelist();           // and a whitelisted role now lets them in
                }
                catch (Exception e) { Log.Debug("links", "after link: " + e.Message); }
            });
            return "🔗 " + Fill(T.LinkedDm, v);
        }

        /// <summary>Removes a link (from Discord /unlink, game !unlink or the manager).</summary>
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

        public static bool HasPendingCode(string guid)
        {
            lock (codes) return codes.Values.Any(x => x.Guid == guid && x.Expires > U.Now());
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

        // ------------------------------------------------------------ game chat
        /// <summary>Handles one chat line ("Name: text"). Only lines starting with ! matter.</summary>
        public static void OnChat(string line)
        {
            lock (said)
            {
                foreach (var k in said.Where(kv => U.Now() - kv.Value > 15000).Select(kv => kv.Key).ToList()) said.Remove(k);
                if (said.Keys.Any(s => line.EndsWith(s, StringComparison.Ordinal))) return;   // our own message echoed back
            }
            // the speaker is the LONGEST online name that prefixes the line, so a player named "Bob: !ban x" can't pose as Bob
            var on = ServerLog.OnlineList().Where(p => !string.IsNullOrEmpty(p.Name) && line.StartsWith(p.Name + ": ", StringComparison.Ordinal))
                                           .OrderByDescending(p => p.Name.Length).ToList();
            if (on.Count == 0) return;
            var who = on[0];
            if (on.Count > 1 && on[1].Name == who.Name) return;   // two players with the same name: can't tell who said it
            string text = line.Substring(who.Name.Length + 2).Trim();
            if (!text.StartsWith("!")) return;
            var m = Regex.Match(text, @"^!(\w+)\s*(.*)$");
            if (!m.Success) return;
            string cmd = m.Groups[1].Value.ToLower(), rest = m.Groups[2].Value.Trim();
            var rec = ServerLog.GetRecord(who.Guid);
            if (rec == null) return;

            if (cmd == "link")
            {
                if (!C.LinkEnabled) return;
                if (!C.Enabled || !DiscordBot.Connected) { Say(who.Name + ": Discord linking is offline right now."); return; }
                if (!string.IsNullOrEmpty(rec.DiscordId)) { Say(who.Name + ": you're already linked to " + rec.DiscordName + ". Type !unlink to remove it."); return; }
                string code = NewCode();
                lock (codes)
                {
                    foreach (var k in codes.Where(kv => kv.Value.Guid == who.Guid).Select(kv => kv.Key).ToList()) codes.Remove(k);
                    codes[code] = new Pending { Guid = who.Guid, Name = who.Name, Expires = U.Now() + 5 * 60000 };
                }
                Events.Add("info", "players", who.Name + " asked for a Discord link code");
                Say(Fill(T.LinkCodeChat, new Dictionary<string, string> { { "name", who.Name }, { "code", code } }));
                return;
            }
            if (cmd == "unlink")
            {
                if (string.IsNullOrEmpty(rec.DiscordId)) { Say(who.Name + ": you're not linked to a Discord account."); return; }
                Unlink(rec, who.Name + " (in game)");
                Say(who.Name + " is no longer linked to Discord.");
                return;
            }
            InGameCommand(who, rec, cmd, rest);
        }

        static readonly Dictionary<string, string> gameCmds = new Dictionary<string, string> {
            { "warn", "warn" }, { "unwarn", "unwarn" }, { "kick", "kick" }, { "tempban", "tempban" }, { "ban", "ban" }, { "permban", "ban" }, { "unban", "unban" } };

        static void InGameCommand(OnlinePlayer who, PlayerRecord rec, string cmd, string rest)
        {
            if (!C.InGameCommands || !gameCmds.ContainsKey(cmd)) return;
            if (string.IsNullOrEmpty(rec.DiscordId)) return;   // not linked: probably the game's own admin commands
            string slash = gameCmds[cmd];
            DiscordBot.Level level; List<string> roles;
            if (!DiscordBot.MemberAccess(rec.DiscordId, out level, out roles)) { Say(who.Name + ": couldn't check your Discord roles right now."); return; }
            string why;
            if (!DiscordBot.Allowed(slash, level, roles, out why)) { Say(who.Name + ": you don't have permission for !" + cmd + "."); return; }
            string by = who.Name;
            Events.Add("info", "command", "in game: !" + cmd + " " + rest + " (by " + who.Name + ", Discord " + rec.DiscordName + ")");

            // target: a quoted name, or the longest run of words that names a player
            string target = null, after = rest;
            var q = Regex.Match(rest, "^\"([^\"]+)\"\\s*(.*)$");
            if (q.Success) { target = q.Groups[1].Value; after = q.Groups[2].Value.Trim(); }
            OnlinePlayer tOn = null; PlayerRecord tRec = null; string err = null;
            if (target != null) tRec = DiscordBot.Resolve(target, out tOn, out err);
            else
            {
                var words = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = words.Length; i >= 1 && tRec == null; i--)
                {
                    string tryName = string.Join(" ", words.Take(i)); string e;
                    var r = DiscordBot.Resolve(tryName, out tOn, out e);
                    if (r != null) { tRec = r; after = string.Join(" ", words.Skip(i)); } else if (i == 1) err = e;
                }
            }
            if (tRec == null) { Say(who.Name + ": " + (err ?? "usage: !" + cmd + " <player> ...")); return; }
            string tName = tOn != null ? tOn.Name : tRec.Names.LastOrDefault();
            string res;
            switch (slash)
            {
                case "warn":
                    if (after.Length == 0) { Say(who.Name + ": give a reason: !warn " + tName + " <reason>"); return; }
                    res = Punish.Warn(tRec.Guid, tName, after, "in-game", by); break;
                case "unwarn": res = Punish.ClearWarnings(tRec.Guid, after.Length > 0 ? after : "Cleared in game", by); break;
                case "kick":
                    if (tOn == null) { Say(who.Name + ": " + tName + " isn't online."); return; }
                    if (after.Length == 0) { Say(who.Name + ": give a reason: !kick " + tName + " <reason>"); return; }
                    res = Punish.Kick(tRec.Guid, tName, after, true, "in-game", by); break;
                case "tempban":
                    {
                        int sp = after.IndexOf(' ');
                        long secs = Punish.ParseDuration(sp < 0 ? after : after.Substring(0, sp));
                        string why2 = sp < 0 ? "" : after.Substring(sp + 1).Trim();
                        if (secs <= 0 || why2.Length == 0) { Say(who.Name + ": usage: !tempban " + tName + " 2h <reason>"); return; }
                        res = Punish.Ban(tRec.Guid, tName, "ban-temp", secs, why2, true, "in-game", by); break;
                    }
                case "ban":
                    if (after.Length == 0) { Say(who.Name + ": give a reason: !ban " + tName + " <reason>"); return; }
                    res = Punish.Ban(tRec.Guid, tName, "ban-perm", 0, after, true, "in-game", by); break;
                case "unban":
                    if (tRec.BanType == null) { Say(who.Name + ": " + tName + " isn't banned."); return; }
                    res = Punish.Unban(tRec.Guid, after.Length > 0 ? after : "Unbanned in game", "in-game", by); break;
                default: return;
            }
            if (!res.StartsWith("ok")) Say(who.Name + ": " + res);
            else if (slash == "unwarn" || slash == "unban") Say(who.Name + ": done (" + cmd + " " + tName + ").");
        }
    }
}
