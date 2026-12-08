// Discord-side moderation and tickets.
//
// - Bans (from the game or from Discord) never really ban anyone from the Discord server: the member's roles are
//   removed and remembered, they get the Banned role, and they're DMed why. Unbanning gives the roles back.
// - /member warn|unwarn|tempban|ban|unban works on Discord users. If they've linked an MX Bikes rider, the rider gets
//   the same punishment (a ban puts the GUID in the game's blacklist).
// - Tickets: a "Someone linked my MX Bikes account" button and a "Appeal my ban" button open private ticket channels
//   for the member and your staff, with buttons to unlink / unban / close.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace MxbManager
{
    public class MemberSanction { public long T; public string Action; public string Reason; public string By; public long Seconds; public bool Cleared; }
    public class MemberRecord
    {
        public string Id; public string Name;
        public bool Restricted; public List<string> SavedRoles = new List<string>();
        public string BanType; public string BanReason; public string BanBy; public long BannedAt; public long BanUntil;
        public List<MemberSanction> Sanctions = new List<MemberSanction>();
    }
    public class Ticket { public string ChannelId; public string UserId; public string UserName; public string Type; public string Guid; public long OpenedAt; }
    public class MemberStore { public Dictionary<string, MemberRecord> Members = new Dictionary<string, MemberRecord>(); public List<Ticket> Tickets = new List<Ticket>(); public List<PlayerReport> Reports = new List<PlayerReport>(); }

    public static partial class DiscordBot
    {
        // ------------------------------------------------------------ store (members.json)
        static MemberStore store;
        static readonly object storeLk = new object();
        static string StoreFile { get { return Path.Combine(Program.ManagerDir ?? ".", "members.json"); } }
        static MemberStore Store
        {
            get
            {
                lock (storeLk)
                {
                    if (store == null)
                    {
                        try { if (File.Exists(StoreFile)) store = U.Json().Deserialize<MemberStore>(File.ReadAllText(StoreFile)); } catch (Exception e) { Events.Add("warn", "discord", "Couldn't read members.json: " + e.Message); }
                        if (store == null) store = new MemberStore();
                        if (store.Members == null) store.Members = new Dictionary<string, MemberRecord>();
                        if (store.Tickets == null) store.Tickets = new List<Ticket>();
                    }
                    return store;
                }
            }
        }
        static void SaveStore()
        {
            lock (storeLk)
            {
                try { string tmp = StoreFile + ".tmp"; File.WriteAllText(tmp, U.ToJson(store)); if (File.Exists(StoreFile)) File.Delete(StoreFile); File.Move(tmp, StoreFile); }
                catch (Exception e) { Log.Error("discord", "Couldn't save members.json: " + e.Message); }
            }
        }
        static MemberRecord Mem(string id, bool create)
        {
            lock (storeLk)
            {
                MemberRecord m;
                if (!Store.Members.TryGetValue(id, out m) && create) Store.Members[id] = m = new MemberRecord { Id = id };
                return m;
            }
        }
        static bool BanActive(MemberRecord m) { return m != null && m.BanType != null && (m.BanType != "temp" || m.BanUntil > U.Now()); }

        /// <summary>Discord-only bans for the manager''s Punishments tab.</summary>
        public static object DiscordBans()
        {
            lock (storeLk) return Store.Members.Values.Where(BanActive).Select(m => new
            {
                id = m.Id, name = m.Name, type = m.BanType, reason = m.BanReason, by = m.BanBy, since = m.BannedAt, until = m.BanUntil,
                rider = (Links.ByDiscord(m.Id) ?? new PlayerRecord()).Names.LastOrDefault()
            }).ToList();
        }

        // ------------------------------------------------------------ roles
        class RoleInfo { public string Id; public int Position; public bool Managed; }
        static Dictionary<string, RoleInfo> roleInfo; static long roleInfoAt;
        static Dictionary<string, RoleInfo> Roles()
        {
            if (roleInfo != null && U.Now() - roleInfoAt < 300000) return roleInfo;
            var arr = HttpAny("GET", Api + "/guilds/" + G + "/roles", null, true) as object[];
            if (arr == null) return roleInfo;
            var d = new Dictionary<string, RoleInfo>();
            foreach (Dictionary<string, object> r in arr)
                d[(string)r["id"]] = new RoleInfo { Id = (string)r["id"], Position = Convert.ToInt32(r["position"]), Managed = r.ContainsKey("managed") && r["managed"] is bool && (bool)r["managed"] };
            roleInfo = d; roleInfoAt = U.Now();
            return d;
        }
        static int BotTop()
        {
            var roles = Roles(); if (roles == null || botUserId == null) return 0;
            var me = Http("GET", Api + "/guilds/" + G + "/members/" + botUserId, null, true);
            if (me == null) return 0;
            return MemberRoles(me).Where(roles.ContainsKey).Select(r => roles[r].Position).DefaultIfEmpty(0).Max();
        }

        /// <summary>Banned: take every role the bot can manage (kept for later), give the Banned role.</summary>
        public static bool Restrict(string uid, string reason)
        {
            if (!Links.Valid(uid) || G.Length == 0 || !C.Enabled) return false;
            if (!C.StripRolesOnBan) return SetRole(uid, C.BannedRoleId, true);
            var m = Http("GET", Api + "/guilds/" + G + "/members/" + uid, null, true);
            if (m == null) return false;   // not in the Discord server (yet)
            var roles = Roles(); int top = BotTop();
            string banned = Links.Valid(C.BannedRoleId) ? C.BannedRoleId.Trim() : null;
            var have = MemberRoles(m);
            Func<string, bool> manageable = r => roles != null && roles.ContainsKey(r) && !roles[r].Managed && roles[r].Position < top;
            var remove = have.Where(r => r != banned && manageable(r)).ToList();
            var keep = have.Where(r => r != banned && !manageable(r)).ToList();
            if (banned != null) keep.Add(banned);
            var rec = Mem(uid, true);
            lock (storeLk)
            {
                rec.SavedRoles = (rec.Restricted ? rec.SavedRoles : new List<string>()).Union(remove).ToList();
                rec.Restricted = true;
                if (rec.Name == null) rec.Name = Who(m);
            }
            SaveStore();
            var ok = HttpAny("PATCH", Api + "/guilds/" + G + "/members/" + uid, new Dictionary<string, object> { { "roles", keep.ToArray() } }, true, reason) != null;
            if (!ok) Events.Add("warn", "discord", "Couldn't change a banned member's roles (" + lastHttpError + "). The bot needs Manage Roles and its role must be above the roles it removes.");
            Forget(uid);
            return ok;
        }

        /// <summary>Unbanned: give back the saved roles and remove the Banned role.</summary>
        public static bool Unrestrict(string uid)
        {
            if (!Links.Valid(uid) || G.Length == 0 || !C.Enabled) return false;
            var rec = Mem(uid, false);
            string banned = Links.Valid(C.BannedRoleId) ? C.BannedRoleId.Trim() : null;
            if (rec == null || !rec.Restricted) return banned == null || SetRole(uid, banned, false);
            var m = Http("GET", Api + "/guilds/" + G + "/members/" + uid, null, true);
            if (m == null) return false;   // left the server: keep the saved roles for when they're back
            var roles = Roles();
            var now = MemberRoles(m).Where(r => r != banned).ToList();
            var back = rec.SavedRoles.Where(r => roles == null || roles.ContainsKey(r)).ToList();
            var ok = HttpAny("PATCH", Api + "/guilds/" + G + "/members/" + uid, new Dictionary<string, object> { { "roles", now.Union(back).ToArray() } }, true, "Unbanned") != null;
            if (ok) { lock (storeLk) { rec.Restricted = false; rec.SavedRoles.Clear(); } SaveStore(); }
            else Events.Add("warn", "discord", "Couldn't give an unbanned member their roles back (" + lastHttpError + ").");
            Forget(uid);
            return ok;
        }

        static string AppealHint()
        {
            return Links.Valid(C.AppealChannelId) ? "\n\nYou can appeal in <#" + C.AppealChannelId.Trim() + ">." : "";
        }

        static void ClearDiscordBan(string uid)
        {
            var m = Mem(uid, false);
            if (m == null || m.BanType == null) return;
            lock (storeLk) { m.BanType = null; m.BanReason = null; m.BanBy = null; m.BannedAt = 0; m.BanUntil = 0; }
            SaveStore();
        }

        /// <summary>Banned in game or on Discord?</summary>
        static bool IsBanned(string uid, out string text)
        {
            var m = Mem(uid, false); var rec = Links.ByDiscord(uid);
            text = null;
            if (BanActive(m)) text = (m.BanType == "temp" ? "Temporary ban until " + Punish.ExpiresText("temp", m.BanUntil) : "Permanent ban") + " by " + (m.BanBy ?? "staff") + "\nReason: " + (m.BanReason ?? "none given");
            else if (rec != null && rec.BanType != null) text = "In-game ban (" + rec.BanType + ") on **" + Esc(rec.Names.LastOrDefault()) + "** by " + (rec.BanBy ?? "staff") + "\nReason: " + (rec.BanReason ?? "none given") + "\nExpires: " + Punish.ExpiresText(rec.BanType, rec.BanUntil);
            return text != null;
        }

        // ------------------------------------------------------------ /member
        static object MemberCmdDef()
        {
            const int S = 3, USER = 6;
            Func<string, string, object[], object> SubCmd = (n, desc, o) => new Dictionary<string, object> { { "name", n }, { "description", desc }, { "type", 1 }, { "options", o } };
            var subs = new List<object>();
            if (On("warn")) subs.Add(SubCmd("warn", "Warn a Discord member (and their linked rider)", new[] { Opt("user", "Member", USER, true), Opt("reason", "Why", S, true) }));
            if (On("unwarn")) subs.Add(SubCmd("unwarn", "Clear a member's warnings", new[] { Opt("user", "Member", USER, true) }));
            if (On("tempban")) subs.Add(SubCmd("tempban", "Temporarily ban a member (roles removed, linked rider banned too)", new[] { Opt("user", "Member", USER, true), Opt("duration", "e.g. 30m, 2h, 7d, 1w", S, true), Opt("reason", "Why", S, true) }));
            if (On("ban")) subs.Add(SubCmd("ban", "Ban a member (roles removed, linked rider banned too)", new[] { Opt("user", "Member", USER, true), Opt("reason", "Why", S, true) }));
            if (On("unban")) subs.Add(SubCmd("unban", "Lift a member's ban and give their roles back", new[] { Opt("user", "Member", USER, true), Opt("note", "Optional note", S, false) }));
            if (subs.Count == 0) subs.Add(SubCmd("warn", "Warn a Discord member", new[] { Opt("user", "Member", USER, true), Opt("reason", "Why", S, true) }));
            return new Dictionary<string, object> { { "name", "member" }, { "description", "Moderate a Discord member (also applies to their linked rider)" }, { "type", 1 }, { "options", subs.ToArray() }, { "dm_permission", false } };
        }
        static bool On(string cmd) { var r = Rule(cmd); return r == null || r.Enabled; }

        static string ActorId(Dictionary<string, object> member)
        {
            try { return (string)((Dictionary<string, object>)member["user"])["id"]; } catch { return null; }
        }
        static string ResolvedName(Dictionary<string, object> data, string uid)
        {
            try
            {
                var res = (Dictionary<string, object>)data["resolved"];
                var u = (Dictionary<string, object>)((Dictionary<string, object>)res["users"])[uid];
                object g; return u.TryGetValue("global_name", out g) && g != null ? (string)g : (string)u["username"];
            }
            catch { return uid; }
        }

        static string MemberCommand(string sub, Dictionary<string, string> o, string uname, string by, string actorId)
        {
            Func<string, string> get = k => o.ContainsKey(k) ? o[k] : null;
            string uid = get("user");
            if (!Links.Valid(uid)) return "Pick a member.";
            if (uid == botUserId) return "That's me.";
            if (uid == actorId && sub != "unwarn") return "You can't do that to yourself.";
            var rec = Links.ByDiscord(uid);
            string rider = rec != null ? rec.Names.LastOrDefault() : null;
            string also = rider != null ? " (and their rider **" + Esc(rider) + "**)" : "";
            var m = Mem(uid, true);
            lock (storeLk) m.Name = uname;
            var T = C.Texts ?? new BotTexts();
            switch (sub)
            {
                case "warn":
                    {
                        string reason = get("reason");
                        lock (storeLk) m.Sanctions.Add(new MemberSanction { T = U.Now(), Action = "warn", Reason = reason, By = by });
                        SaveStore();
                        Events.Add("warn", "players", "DISCORD WARN " + uname + " (Discord " + uid + ")" + (rider != null ? " rider " + rider : "") + " reason: " + reason + " by " + by);
                        if (rec != null) { Punish.Warn(rec.Guid, rider, reason, "discord", by); return "⚠️ Warned <@" + uid + ">" + also + ": " + Esc(reason); }
                        int n = m.Sanctions.Count(s => s.Action == "warn" && !s.Cleared);
                        Dm(uid, "⚠️ Warning", Links.Fill(T.WarnDm, new Dictionary<string, string> { { "name", uname }, { "admin", by }, { "reason", reason }, { "count", n.ToString() }, { "limit", Program.Cfg.WarnLimit.ToString() } }), 0xF1C40F);
                        return "⚠️ Warned <@" + uid + "> (" + n + " Discord warning" + (n == 1 ? "" : "s") + "): " + Esc(reason) + "\n-# Not linked to a rider, so only on Discord.";
                    }
                case "unwarn":
                    lock (storeLk) foreach (var s in m.Sanctions.Where(s => s.Action == "warn")) s.Cleared = true;
                    SaveStore();
                    Events.Add("info", "players", "DISCORD UNWARN " + uname + " (Discord " + uid + ") by " + by);
                    if (rec != null) Punish.ClearWarnings(rec.Guid, "Cleared from Discord", by);
                    return "✅ Cleared warnings for <@" + uid + ">" + also + ".";
                case "tempban":
                case "ban":
                    {
                        string reason = get("reason");
                        long secs = 0;
                        if (sub == "tempban") { secs = Punish.ParseDuration(get("duration")); if (secs <= 0) return "Give a duration like 30m, 2h, 7d or 1w."; }
                        lock (storeLk)
                        {
                            m.BanType = secs > 0 ? "temp" : "perm"; m.BanReason = reason; m.BanBy = by; m.BannedAt = U.Now(); m.BanUntil = secs > 0 ? U.Now() + secs * 1000 : 0;
                            m.Sanctions.Add(new MemberSanction { T = U.Now(), Action = secs > 0 ? "tempban" : "ban", Reason = reason, By = by, Seconds = secs });
                        }
                        SaveStore();
                        string len = secs > 0 ? Punish.FormatSeconds(secs) : "permanent";
                        Events.Add("warn", "players", "DISCORD " + (secs > 0 ? "TEMP BAN" : "BAN") + " " + uname + " (Discord " + uid + ")" + (rider != null ? " rider " + rider + " GUID " + rec.Guid : "") + " for " + len + " reason: " + reason + " by " + by);
                        if (rec != null)
                        {
                            // the game ban does the rest: blacklist, Banned role, roles removed, DM
                            string r = Punish.Ban(rec.Guid, rider, secs > 0 ? "ban-temp" : "ban-perm", secs, reason, true, "discord", by);
                            if (!r.StartsWith("ok")) return "❌ Discord ban saved, but the rider ban failed: " + r;
                        }
                        else
                        {
                            Restrict(uid, "Banned by " + by + ": " + reason);
                            var v = new Dictionary<string, string> { { "name", uname }, { "admin", by }, { "reason", reason }, { "type", secs > 0 ? "Temporary ban" : "Permanent ban" }, { "length", len }, { "expires", secs > 0 ? Punish.ExpiresText("temp", m.BanUntil) : (Program.Cfg.PermExpiresText ?? "never") } };
                            Dm(uid, Links.Fill(T.BanDmTitle, v), Links.Fill(T.BanDm, v) + AppealHint(), 0xE74C3C);
                        }
                        return "🔨 " + (secs > 0 ? "Temp banned" : "Banned") + " <@" + uid + ">" + also + (secs > 0 ? " for " + len : "") + ": " + Esc(reason) +
                               (rec == null ? "\n-# Not linked to a rider yet. If they link one later, it's banned too." : "");
                    }
                case "unban":
                    {
                        string note = get("note") ?? "Unbanned from Discord";
                        bool wasDiscord = BanActive(m);
                        bool wasGame = rec != null && rec.BanType != null;
                        if (!wasDiscord && !wasGame && !m.Restricted) return "<@" + uid + "> isn't banned.";
                        Events.Add("info", "players", "DISCORD UNBAN " + uname + " (Discord " + uid + ") by " + by + ": " + note);
                        if (wasGame) Punish.Unban(rec.Guid, note, "discord", by);   // also lifts the Discord ban, gives roles back and DMs
                        else
                        {
                            ClearDiscordBan(uid);
                            Unrestrict(uid);
                            Dm(uid, "✅ Unbanned", Links.Fill(T.UnbanDm, new Dictionary<string, string> { { "name", uname } }), 0x2ECC71);
                        }
                        lock (storeLk) m.Sanctions.Add(new MemberSanction { T = U.Now(), Action = "unban", Reason = note, By = by });
                        SaveStore();
                        return "✅ Unbanned <@" + uid + ">" + also + ". Their roles are back.";
                    }
            }
            return "Unknown command.";
        }

        /// <summary>From the manager: lift a Discord-only ban.</summary>
        public static string UnbanMember(string uid, string by)
        {
            var m = Mem(uid, false);
            if (m == null) return "Unknown member.";
            return MemberCommand("unban", new Dictionary<string, string> { { "user", uid }, { "note", "Unbanned from the manager" } }, m.Name ?? uid, by, null).StartsWith("✅") ? "ok" : "Not banned.";
        }

        /// <summary>A rider was just linked: carry a Discord ban over to the game, and a game ban over to Discord.</summary>
        public static void OnLinked(PlayerRecord rec, string uid)
        {
            var m = Mem(uid, false);
            if (BanActive(m) && rec.BanType == null)
            {
                long secs = m.BanType == "temp" ? Math.Max(60, (m.BanUntil - U.Now()) / 1000) : 0;
                Punish.Ban(rec.Guid, rec.Names.LastOrDefault(), secs > 0 ? "ban-temp" : "ban-perm", secs, "Banned on Discord: " + (m.BanReason ?? ""), true, "discord", m.BanBy);
            }
            else if (rec.BanType != null && C.LinkedBans) Restrict(uid, "Linked rider is banned");
        }

        // ------------------------------------------------------------ timers: Discord temp bans expire, Banned role kept on
        static Timer modTimer;
        public static void StartModTimer()
        {
            if (modTimer != null) return;
            modTimer = new Timer(delegate
            {
                try
                {
                    if (!connected) return;
                    List<MemberRecord> due;
                    lock (storeLk) due = Store.Members.Values.Where(m => m.BanType == "temp" && m.BanUntil <= U.Now()).ToList();
                    foreach (var m in due)
                    {
                        var rec = Links.ByDiscord(m.Id);
                        Events.Add("info", "players", "DISCORD UNBAN " + (m.Name ?? m.Id) + " (Discord " + m.Id + "): temporary ban ended");
                        ClearDiscordBan(m.Id);
                        if (rec == null || rec.BanType == null) { Unrestrict(m.Id); Dm(m.Id, "✅ Unbanned", Links.Fill((C.Texts ?? new BotTexts()).UnbanDm, new Dictionary<string, string> { { "name", m.Name ?? "" } }), 0x2ECC71); }
                    }
                }
                catch (Exception e) { Log.Debug("discord", "mod timer: " + e.Message); }
            }, null, 60000, 60000);
        }

        // ------------------------------------------------------------ tickets
        /// <summary>Posts the two ticket buttons in their channels.</summary>
        public static string PostTicketPanels()
        {
            if (!connected) return "The bot isn't connected.";
            if (!Links.Valid(C.TicketCategoryId)) return "Set the ticket category ID first.";
            var done = new List<string>();
            if (Links.Valid(C.AppealChannelId))
            {
                var r = Http("POST", Api + "/channels/" + C.AppealChannelId.Trim() + "/messages", new Dictionary<string, object> {
                    { "embeds", new object[] { new Dictionary<string, object> { { "title", "🔨 Ban appeals" }, { "color", 0xE74C3C }, { "description", "Banned from the server or from our MX Bikes server? Click below to open a private appeal. Staff will read it and reply there." } } } },
                    { "components", new object[] { Buttons(Btn("mxb:appeal", "Appeal my ban", 1, "📝")) } } }, true);
                if (r == null) return "Couldn't post in the appeal channel: " + lastHttpError;
                done.Add("appeal");
            }
            if (Links.Valid(C.SupportChannelId))
            {
                var r = Http("POST", Api + "/channels/" + C.SupportChannelId.Trim() + "/messages", new Dictionary<string, object> {
                    { "embeds", new object[] { new Dictionary<string, object> { { "title", "🔗 Problem with your MX Bikes link?" }, { "color", 0x5865F2 }, { "description", "Someone linked **your** MX Bikes rider to **their** Discord account? Click below and tell staff which rider is yours. They can check and remove the wrong link." } } } },
                    { "components", new object[] { Buttons(Btn("mxb:account", "Someone linked my MX Bikes account", 2, "🚩")) } } }, true);
                if (r == null) return "Couldn't post in the support channel: " + lastHttpError;
                done.Add("account");
                r = Http("POST", Api + "/channels/" + C.SupportChannelId.Trim() + "/messages", new Dictionary<string, object> {
                    { "embeds", new object[] { new Dictionary<string, object> { { "title", "🚨 Report a player" }, { "color", 0xE67E22 }, { "description", "Someone cheating, wrecking on purpose or being toxic on our MX Bikes server? Click below to open a private ticket with staff. Add a Medal or YouTube clip if you have one.\n\nQuick report instead: use `/reportplayer`." } } } },
                    { "components", new object[] { Buttons(Btn("mxb:report", "Report a player", 4, "🚨")) } } }, true);
                if (r != null) done.Add("report");
            }
            if (done.Count == 0) return "Set the appeal channel and/or the support channel ID first.";
            Events.Add("info", "discord", "Ticket buttons posted (" + string.Join(", ", done) + ")");
            return "ok";
        }

        /// <summary>Hides every channel from the Banned role except the appeal channel (and tickets).</summary>
        public static string LockBannedRole()
        {
            if (!connected) return "The bot isn't connected.";
            if (!Links.Valid(C.BannedRoleId)) return "Set the Banned role ID first (Settings → Account Linking).";
            var chans = HttpAny("GET", Api + "/guilds/" + G + "/channels", null, true) as object[];
            if (chans == null) return "Couldn't list your channels: " + lastHttpError;
            string role = C.BannedRoleId.Trim(), appeal = (C.AppealChannelId ?? "").Trim(), cat = (C.TicketCategoryId ?? "").Trim();
            int ok = 0, bad = 0;
            foreach (Dictionary<string, object> ch in chans)
            {
                string id = (string)ch["id"]; object par; string parent = ch.TryGetValue("parent_id", out par) && par != null ? (string)par : null;
                if (id == cat || parent == cat) continue;   // ticket channels manage themselves
                bool isAppeal = id == appeal;
                var body = new Dictionary<string, object> { { "type", 0 }, { "allow", isAppeal ? "66560" : "0" }, { "deny", isAppeal ? "2048" : "1024" } };   // appeal: view+history, no typing
                if (Http("PUT", Api + "/channels/" + id + "/permissions/" + role, body, true) != null) ok++; else bad++;
                Thread.Sleep(150);
            }
            Events.Add("info", "discord", "Banned role: hidden from " + ok + " channel(s)" + (bad > 0 ? ", " + bad + " failed" : ""));
            return bad == 0 ? "ok" : "Done for " + ok + " channels, " + bad + " failed (" + lastHttpError + "). The bot needs Manage Roles and access to those channels.";
        }

        static Dictionary<string, object> Btn(string id, string label, int style, string emoji = null)
        {
            var b = new Dictionary<string, object> { { "type", 2 }, { "custom_id", id }, { "label", label }, { "style", style } };
            if (emoji != null) b["emoji"] = new Dictionary<string, object> { { "name", emoji } };
            return b;
        }
        static Dictionary<string, object> Buttons(params object[] b) { return new Dictionary<string, object> { { "type", 1 }, { "components", b } }; }
        static Dictionary<string, object> TextBox(string id, string label, bool para, bool required, int max)
        {
            return Buttons(new Dictionary<string, object> { { "type", 4 }, { "custom_id", id }, { "label", label }, { "style", para ? 2 : 1 }, { "required", required }, { "max_length", max } });
        }
        static void Ephemeral(string id, string token, string text)
        {
            Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 4 }, { "data", new Dictionary<string, object> { { "content", text }, { "flags", 64 }, { "allowed_mentions", new Dictionary<string, object> { { "parse", new string[0] } } } } } }, false);
        }
        static Ticket OpenTicket(string uid, string type) { lock (storeLk) return Store.Tickets.FirstOrDefault(t => t.UserId == uid && t.Type == type); }

        static void TicketButton(string id, string token, string cid, Dictionary<string, object> member, Dictionary<string, object> d)
        {
            string uid = ActorId(member), by = Who(member);
            if (uid == null) return;
            if (cid.StartsWith("mxb:rep:")) { ReportButton(id, token, cid, member); return; }
            Level lvl = LevelOf(member); var roles = MemberRoles(member); string why;
            if (cid == "mxb:appeal" || cid == "mxb:account" || cid == "mxb:report")
            {
                string type = cid.Substring(4);
                var open = OpenTicket(uid, type);
                if (open != null) { Ephemeral(id, token, "You already have one open: <#" + open.ChannelId + ">"); return; }
                string banText;
                if (type == "appeal" && !IsBanned(uid, out banText)) { Ephemeral(id, token, "You're not banned. 🙂"); return; }
                var comps = type == "appeal"
                    ? new object[] { TextBox("why", "Why should we lift your ban?", true, true, 1500) }
                    : type == "report"
                    ? new object[] { TextBox("rider", "Their in-game name, race number or GUID", false, true, 80), TextBox("what", "What did they do?", true, true, 1000), TextBox("clip", "Medal / YouTube clip link (optional)", false, false, 300) }
                    : new object[] { TextBox("rider", "Your in-game name, race number or GUID", false, true, 80), TextBox("what", "What happened?", true, false, 1000) };
                Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 9 }, { "data", new Dictionary<string, object> {
                    { "custom_id", "mxb:form:" + type }, { "title", type == "appeal" ? "Appeal your ban" : type == "report" ? "Report a player" : "Someone linked my account" }, { "components", comps } } } }, false);
                return;
            }
            var parts = cid.Split(':');   // mxb:close:<channel>  mxb:unlink:<guid>  mxb:unban:<user>
            if (parts.Length < 3) return;
            string chan = (string)d["channel_id"];
            Ticket tk; lock (storeLk) tk = Store.Tickets.FirstOrDefault(t => t.ChannelId == chan);
            switch (parts[1])
            {
                case "close":
                    if (lvl < Level.Mod && (tk == null || tk.UserId != uid)) { Ephemeral(id, token, "Only staff or the person who opened it can close this."); return; }
                    Ephemeral(id, token, "Closing…");
                    Events.Add("info", "players", "TICKET " + (tk != null ? tk.Type + " from " + tk.UserName : "") + " closed by " + by);
                    lock (storeLk) Store.Tickets.RemoveAll(t => t.ChannelId == chan);
                    SaveStore();
                    Thread.Sleep(1500);
                    HttpAny("DELETE", Api + "/channels/" + chan, null, true, "Ticket closed by " + by);
                    return;
                case "unlink":
                    {
                        if (!Allowed("unban", lvl, roles, out why) && lvl < Level.Mod) { Ephemeral(id, token, "Only staff can do that."); return; }
                        var rec = ServerLog.GetRecord(parts[2]);
                        string r = Links.Unlink(rec, by + " (ticket)");
                        Ephemeral(id, token, r == "ok" ? "✅ Unlinked." : r);
                        if (r == "ok") Http("POST", Api + "/channels/" + chan + "/messages", new Dictionary<string, object> { { "content", "✅ **" + Esc(rec.Names.LastOrDefault()) + "** was unlinked by " + Esc(by) + ". The rightful owner can now use `/link`." } }, true);
                        return;
                    }
                case "unban":
                    {
                        if (!Allowed("unban", lvl, roles, out why)) { Ephemeral(id, token, why ?? "Only staff can do that."); return; }
                        string target = parts[2];
                        var m = Mem(target, false);
                        string ans = MemberCommand("unban", new Dictionary<string, string> { { "user", target }, { "note", "Appeal accepted" } }, m != null && m.Name != null ? m.Name : (tk != null ? tk.UserName : target), by, uid);
                        Ephemeral(id, token, ans);
                        if (ans.StartsWith("✅")) Http("POST", Api + "/channels/" + chan + "/messages", new Dictionary<string, object> { { "content", "✅ Appeal accepted by " + Esc(by) + ". <@" + target + ">, your roles are back." }, { "allowed_mentions", new Dictionary<string, object> { { "users", new[] { target } } } } }, true);
                        return;
                    }
            }
        }

        static void TicketForm(string id, string token, string cid, Dictionary<string, object> data, Dictionary<string, object> member)
        {
            string uid = ActorId(member), uname = Who(member);
            if (uid == null) return;
            var vals = new Dictionary<string, string>();
            foreach (Dictionary<string, object> row in (object[])data["components"])
                foreach (Dictionary<string, object> c in (object[])row["components"]) vals[(string)c["custom_id"]] = Convert.ToString(c["value"]);
            Func<string, string> v = k => vals.ContainsKey(k) ? vals[k].Trim() : "";
            if (cid.StartsWith("mxb:repform:")) { ReportDecision(id, token, cid, vals, member); return; }
            if (!cid.StartsWith("mxb:form:")) return;
            string type = cid.Substring(9);
            PlayerRecord reported = null; string clip = null;
            if (type == "report")
            {   // check before the ticket is made
                string cerr; clip = CleanClip(v("clip"), out cerr);
                if (cerr != null) { Ephemeral(id, token, "❌ " + cerr); return; }
                string problem = CheckReport(uid, v("rider"), out reported);
                if (problem != null) { Ephemeral(id, token, problem); return; }
            }
            if (!Links.Valid(C.TicketCategoryId)) { Ephemeral(id, token, "Tickets aren't set up yet. Ask a staff member."); return; }
            if (OpenTicket(uid, type) != null) { Ephemeral(id, token, "You already have one open."); return; }
            Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 5 }, { "data", new Dictionary<string, object> { { "flags", 64 } } } }, false);
            Action<string> answer = s => Http("PATCH", Api + "/webhooks/" + appId + "/" + token + "/messages/@original", new Dictionary<string, object> { { "content", s } }, false);

            // who is the ticket about?
            var fields = new List<object>();
            var buttons = new List<object> { Btn("mxb:close:x", "Close ticket", 4, "🔒") };
            string guid = null, title;
            PlayerReport rep = null;
            if (type == "report")
            {
                title = "🚨 Report on " + reported.Names.LastOrDefault() + " from " + uname;
                guid = reported.Guid;
            }
            else if (type == "appeal")
            {
                string banText; IsBanned(uid, out banText);
                title = "📝 Ban appeal from " + uname;
                fields.Add(Field("Ban", banText ?? "not banned any more", false));
                fields.Add(Field("Their appeal", v("why"), false));
                buttons.Insert(0, Btn("mxb:unban:" + uid, "Accept & unban", 3, "✅"));
            }
            else
            {
                title = "🚩 Account link problem from " + uname;
                OnlinePlayer on; string err;
                var rec = Resolve(v("rider"), out on, out err);
                fields.Add(Field("Rider they say is theirs", Esc(v("rider")), true));
                if (rec != null)
                {
                    guid = rec.Guid;
                    fields.Add(Field("Rider found", "**" + Esc(rec.Names.LastOrDefault()) + "**\nGUID `" + rec.Guid + "`", true));
                    fields.Add(Field("Currently linked to", string.IsNullOrEmpty(rec.DiscordId) ? "nobody" : "<@" + rec.DiscordId + "> (" + Esc(rec.DiscordName) + ")" + (rec.LinkedAt > 0 ? "\nsince " + DateTimeOffset.FromUnixTimeMilliseconds(rec.LinkedAt).ToLocalTime().ToString("MMM d HH:mm") : ""), false));
                    if (!string.IsNullOrEmpty(rec.DiscordId)) buttons.Insert(0, Btn("mxb:unlink:" + rec.Guid, "Remove that link", 4, "✂️"));
                }
                else fields.Add(Field("Rider found", err ?? "no match", true));
                if (v("what").Length > 0) fields.Add(Field("What happened", v("what"), false));
            }

            // the channel: only the member, your staff roles and the bot can see it
            var over = new List<object> {
                new Dictionary<string, object> { { "id", G }, { "type", 0 }, { "deny", "1024" } },
                new Dictionary<string, object> { { "id", uid }, { "type", 1 }, { "allow", (1024 + 2048 + 16384 + 32768 + 65536).ToString() } } };
            if (botUserId != null) over.Add(new Dictionary<string, object> { { "id", botUserId }, { "type", 1 }, { "allow", (1024 + 2048 + 16384 + 65536).ToString() } });
            foreach (var r in Clean(C.AdminRoleIds).Concat(Clean(C.ModRoleIds)).Distinct())
                over.Add(new Dictionary<string, object> { { "id", r }, { "type", 0 }, { "allow", (1024 + 2048 + 16384 + 32768 + 65536).ToString() } });
            string chanName = (type == "appeal" ? "appeal-" : type == "report" ? "report-" : "link-") + Regex.Replace(uname.ToLower(), @"[^a-z0-9]+", "-").Trim('-');
            if (chanName.Length > 90) chanName = chanName.Substring(0, 90);
            var ch = (Dictionary<string, object>)HttpAny("POST", Api + "/guilds/" + G + "/channels", new Dictionary<string, object> {
                { "name", chanName }, { "type", 0 }, { "parent_id", C.TicketCategoryId.Trim() }, { "topic", title }, { "permission_overwrites", over.ToArray() } }, true, "Ticket for " + uname);
            if (ch == null || !ch.ContainsKey("id")) { answer("❌ Couldn't create the ticket (" + lastHttpError + "). Ask a staff member."); return; }
            string chan = (string)ch["id"];
            lock (storeLk) Store.Tickets.Add(new Ticket { ChannelId = chan, UserId = uid, UserName = uname, Type = type, Guid = guid, OpenedAt = U.Now() });
            SaveStore();
            string staff = string.Join(" ", Clean(C.ModRoleIds).Concat(Clean(C.AdminRoleIds)).Distinct().Select(r => "<@&" + r + ">"));
            if (type == "report")
            {
                rep = NewReport(uid, uname, reported, v("what"), clip, true);
                rep.ChannelId = chan;
                var msg = ReportMessage(rep, "<@" + uid + "> " + staff);
                msg["allowed_mentions"] = new Dictionary<string, object> { { "users", new[] { uid } }, { "roles", Clean(C.ModRoleIds).Concat(Clean(C.AdminRoleIds)).Distinct().ToArray() } };
                var sent = Http("POST", Api + "/channels/" + chan + "/messages", msg, true);
                if (sent != null && sent.ContainsKey("id")) rep.MessageId = (string)sent["id"];
                SaveStore();
                answer("✅ Report ticket opened: <#" + chan + ">");
                return;
            }
            Http("POST", Api + "/channels/" + chan + "/messages", new Dictionary<string, object> {
                { "content", "<@" + uid + "> " + staff },
                { "embeds", new object[] { new Dictionary<string, object> { { "title", title }, { "color", type == "appeal" ? 0xE74C3C : 0x5865F2 }, { "fields", fields.ToArray() } } } },
                { "components", new object[] { Buttons(buttons.ToArray()) } },
                { "allowed_mentions", new Dictionary<string, object> { { "users", new[] { uid } }, { "roles", Clean(C.ModRoleIds).Concat(Clean(C.AdminRoleIds)).Distinct().ToArray() } } } }, true);
            Events.Add("info", "players", "TICKET " + type + " opened by " + uname + " (Discord " + uid + ")" + (guid != null ? " about GUID " + guid : ""));
            answer("✅ Ticket opened: <#" + chan + ">");
        }
    }
}
