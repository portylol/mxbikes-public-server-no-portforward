// Player reports.
//
// - /reportplayer player:<rider> reason:<text> clip:<link> posts the report in the report channel (Settings → Tickets & Reports).
// - The "Report a player" button (posted with the ticket buttons) opens a private ticket instead, with the same report card.
// - Staff press No action / Warn / Kick / Temp ban / Ban on the card, give a reason, and the rider is punished.
//   The reporter is DMed what was decided and why.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MxbManager
{
    public class PlayerReport
    {
        public string Id; public long T; public string ReporterId; public string ReporterName;
        public string Guid; public string Rider; public string Reason; public string Clip;
        public string ChannelId; public string MessageId; public bool Ticket;
        public string Outcome; public string Action; public string Decision; public string HandledBy; public long HandledAt;
    }

    public static partial class DiscordBot
    {
        static readonly Dictionary<string, List<long>> reportTries = new Dictionary<string, List<long>>();
        static readonly string[] reportActions = { "none", "warn", "kick", "tempban", "ban" };

        static List<PlayerReport> Reports { get { lock (storeLk) { if (Store.Reports == null) Store.Reports = new List<PlayerReport>(); return Store.Reports; } } }
        static PlayerReport ReportById(string rid) { lock (storeLk) return Reports.FirstOrDefault(r => r.Id == rid); }

        static bool ReportRateOk(string uid)
        {
            lock (reportTries)
            {
                List<long> l;
                if (!reportTries.TryGetValue(uid, out l)) reportTries[uid] = l = new List<long>();
                l.RemoveAll(x => U.Now() - x > 600000);
                if (l.Count >= 3) return false;
                l.Add(U.Now());
                return true;
            }
        }

        static string CleanClip(string clip, out string err)
        {
            err = null;
            clip = (clip ?? "").Trim();
            if (clip.Length == 0) return null;
            if (clip.Length > 300 || !Regex.IsMatch(clip, @"^https?://[^\s<>]+\.[^\s<>]+$", RegexOptions.IgnoreCase)) { err = "The clip has to be a link, like https://medal.tv/... or https://youtu.be/..."; return null; }
            return clip;
        }

        /// <summary>Checks the rider and the reporter. Returns an error, or null when the report can be made.</summary>
        static string CheckReport(string uid, string who, out PlayerRecord rec)
        {
            OnlinePlayer on; string err;
            rec = Resolve(who, out on, out err);
            if (rec == null) return "❌ " + (err ?? "No player found.") + " Pick them from the list while typing.";
            var mine = Links.ByDiscord(uid);
            if (mine != null && mine.Guid == rec.Guid) return "You can't report yourself.";
            if (!ReportRateOk(uid)) return "You've sent a few reports already. Wait a few minutes and try again.";
            return null;
        }

        static PlayerReport NewReport(string uid, string uname, PlayerRecord rec, string reason, string clip, bool ticket)
        {
            var rep = new PlayerReport
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 6).ToUpper(), T = U.Now(), ReporterId = uid, ReporterName = uname,
                Guid = rec.Guid, Rider = rec.Names.LastOrDefault(), Reason = reason.Length > 1000 ? reason.Substring(0, 1000) : reason, Clip = clip, Ticket = ticket
            };
            lock (storeLk) { Reports.Add(rep); if (Reports.Count > 500) Reports.RemoveRange(0, Reports.Count - 500); }
            SaveStore();
            Events.Add("info", "players", "REPORT #" + rep.Id + " " + rep.Rider + " (GUID " + rep.Guid + ") reported by " + uname + " (Discord " + uid + "): " + rep.Reason + (clip != null ? " clip: " + clip : ""));
            return rep;
        }

        static Dictionary<string, object> ReportEmbed(PlayerReport rep)
        {
            var rec = ServerLog.GetRecord(rep.Guid);
            var on = ServerLog.OnlineList().FirstOrDefault(p => p.Guid == rep.Guid);
            var f = new List<object>();
            f.Add(Field("Reported rider", "**" + Esc(rep.Rider) + "**" + (on != null ? " · `#" + on.Num + "` online now" : " · offline") + "\nGUID `" + rep.Guid + "`", true));
            f.Add(Field("Reported by", "<@" + rep.ReporterId + ">\n" + Esc(rep.ReporterName), true));
            if (rec != null)
            {
                f.Add(Field("Discord", string.IsNullOrEmpty(rec.DiscordId) ? "not linked" : "<@" + rec.DiscordId + ">", true));
                List<Sanction> recent;
                lock (ServerLog.Sync) recent = rec.Sanctions.OrderByDescending(s => s.T).Take(4).ToList();
                string hist = recent.Count == 0 ? "clean" : string.Join("\n", recent.Select(s => s.Action + (s.Cleared ? " (cleared)" : "") + " · " + Ago(s.T) + (string.IsNullOrEmpty(s.Reason) ? "" : " · " + Esc(s.Reason.Length > 60 ? s.Reason.Substring(0, 60) + "…" : s.Reason))));
                f.Add(Field("History (" + Punish.ActiveWarnings(rec) + " active warning" + (Punish.ActiveWarnings(rec) == 1 ? "" : "s") + (rec.BanType != null ? ", banned now" : "") + ")", hist, false));
            }
            f.Add(Field("What happened", Esc(rep.Reason), false));
            if (rep.Clip != null) f.Add(Field("Clip", rep.Clip, false));
            if (rep.Outcome != null) f.Add(Field("✅ Decision", "**" + rep.Outcome + "** by " + Esc(rep.HandledBy) + " · " + DateTimeOffset.FromUnixTimeMilliseconds(rep.HandledAt).ToLocalTime().ToString("MMM d HH:mm") + "\nReason: " + Esc(rep.Decision), false));
            int color = rep.Outcome == null ? 0xE67E22 : rep.Action == "none" ? 0x95A5A6 : 0x2ECC71;
            return new Dictionary<string, object> { { "title", "🚨 Player report #" + rep.Id }, { "color", color }, { "fields", f.ToArray() },
                { "timestamp", DateTimeOffset.FromUnixTimeMilliseconds(rep.T).ToString("o") } };
        }

        static object[] ReportRows(PlayerReport rep)
        {
            var rows = new List<object>();
            if (rep.Outcome == null)
                rows.Add(Buttons(Btn("mxb:rep:none:" + rep.Id, "No action", 2, "🙅"), Btn("mxb:rep:warn:" + rep.Id, "Warn", 1, "⚠️"), Btn("mxb:rep:kick:" + rep.Id, "Kick", 1, "👢"),
                                 Btn("mxb:rep:tempban:" + rep.Id, "Temp ban", 4, "⏳"), Btn("mxb:rep:ban:" + rep.Id, "Ban", 4, "🔨")));
            if (rep.Ticket) rows.Add(Buttons(Btn("mxb:close:x", "Close ticket", 4, "🔒")));
            return rows.ToArray();
        }

        static Dictionary<string, object> ReportMessage(PlayerReport rep, string mention)
        {
            var m = new Dictionary<string, object> { { "embeds", new object[] { ReportEmbed(rep) } }, { "components", ReportRows(rep) } };
            if (mention != null || rep.Clip != null) m["content"] = ((mention ?? "") + (rep.Clip != null ? "\n🎬 " + rep.Clip : "")).Trim();
            return m;
        }

        // ------------------------------------------------------------ /reportplayer
        static void ReportPlayer(string id, string token, Dictionary<string, string> o, Dictionary<string, object> member)
        {
            string uid = ActorId(member), uname = Who(member);
            if (uid == null) return;
            if (!Links.Valid(C.ReportChannelId)) { Reply(id, token, "Reports aren't set up on this server yet. Ask a staff member.", true); return; }
            string err; string clip = CleanClip(o.ContainsKey("clip") ? o["clip"] : null, out err);
            if (err != null) { Reply(id, token, "❌ " + err, true); return; }
            string reason = (o.ContainsKey("reason") ? o["reason"] : "").Trim();
            if (reason.Length < 3) { Reply(id, token, "Tell staff what they did.", true); return; }
            PlayerRecord rec;
            string problem = CheckReport(uid, o.ContainsKey("player") ? o["player"] : "", out rec);
            if (problem != null) { Reply(id, token, problem, true); return; }
            Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 5 }, { "data", new Dictionary<string, object> { { "flags", 64 } } } }, false);
            var rep = NewReport(uid, uname, rec, reason, clip, false);
            rep.ChannelId = C.ReportChannelId.Trim();
            var msg = ReportMessage(rep, null);
            msg["allowed_mentions"] = new Dictionary<string, object> { { "parse", new string[0] } };
            var sent = Http("POST", Api + "/channels/" + rep.ChannelId + "/messages", msg, true);
            string ans;
            if (sent == null || !sent.ContainsKey("id")) ans = "❌ Couldn't send your report (" + lastHttpError + "). Ask a staff member.";
            else { rep.MessageId = (string)sent["id"]; SaveStore(); ans = "✅ Thanks! Your report on **" + Esc(rep.Rider) + "** went to staff (#" + rep.Id + "). You'll get a DM when they've looked at it."; }
            Http("PATCH", Api + "/webhooks/" + appId + "/" + token + "/messages/@original", new Dictionary<string, object> { { "content", ans } }, false);
        }

        // ------------------------------------------------------------ staff buttons on the report card
        static void ReportButton(string id, string token, string cid, Dictionary<string, object> member)
        {
            var parts = cid.Split(':');   // mxb:rep:<action>:<report>
            if (parts.Length < 4 || !reportActions.Contains(parts[2])) return;
            string action = parts[2];
            var rep = ReportById(parts[3]);
            if (rep == null) { Ephemeral(id, token, "That report isn't on file any more."); return; }
            if (rep.Outcome != null) { Ephemeral(id, token, "Already handled by " + Esc(rep.HandledBy) + ": " + rep.Outcome); return; }
            string why;
            if (!Allowed(action == "none" ? "warn" : action, LevelOf(member), MemberRoles(member), out why)) { Ephemeral(id, token, why ?? "Only staff can do that."); return; }
            var comps = new List<object>();
            if (action == "tempban") comps.Add(TextBox("duration", "How long? (e.g. 30m, 2h, 7d, 1w)", false, true, 20));
            comps.Add(TextBox("reason", action == "none" ? "Why no action? (sent to the reporter)" : "Reason (shown to the rider and the reporter)", true, true, 500));
            string title = action == "none" ? "No action" : action == "warn" ? "Warn " : action == "kick" ? "Kick " : action == "tempban" ? "Temp ban " : "Ban ";
            if (action != "none") title += rep.Rider;
            if (title.Length > 45) title = title.Substring(0, 45);
            Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 9 }, { "data", new Dictionary<string, object> {
                { "custom_id", "mxb:repform:" + action + ":" + rep.Id }, { "title", title }, { "components", comps.ToArray() } } } }, false);
        }

        static void ReportDecision(string id, string token, string cid, Dictionary<string, string> vals, Dictionary<string, object> member)
        {
            var parts = cid.Split(':');   // mxb:repform:<action>:<report>
            if (parts.Length < 4 || !reportActions.Contains(parts[2])) return;
            string action = parts[2], by = Who(member), why;
            if (!Allowed(action == "none" ? "warn" : action, LevelOf(member), MemberRoles(member), out why)) { Ephemeral(id, token, why ?? "Only staff can do that."); return; }
            var rep = ReportById(parts[3]);
            if (rep == null) { Ephemeral(id, token, "That report isn't on file any more."); return; }
            if (rep.Outcome != null) { Ephemeral(id, token, "Already handled by " + Esc(rep.HandledBy) + ": " + rep.Outcome); return; }
            string reason = vals.ContainsKey("reason") ? vals["reason"].Trim() : "";
            long secs = 0;
            if (action == "tempban") { secs = Punish.ParseDuration(vals.ContainsKey("duration") ? vals["duration"] : ""); if (secs <= 0) { Ephemeral(id, token, "Give a duration like 30m, 2h, 7d or 1w."); return; } }
            Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 5 }, { "data", new Dictionary<string, object> { { "flags", 64 } } } }, false);
            Action<string> answer = s => Http("PATCH", Api + "/webhooks/" + appId + "/" + token + "/messages/@original", new Dictionary<string, object> { { "content", s } }, false);

            string full = reason + " (report #" + rep.Id + ")", r = "ok", outcome;
            switch (action)
            {
                case "warn": r = Punish.Warn(rep.Guid, rep.Rider, full, "discord", by); outcome = "Warned"; break;
                case "kick": r = Punish.Kick(rep.Guid, rep.Rider, full, true, "discord", by); outcome = "Kicked from the server"; break;
                case "tempban": r = Punish.Ban(rep.Guid, rep.Rider, "ban-temp", secs, full, true, "discord", by); outcome = "Temporarily banned for " + Punish.FormatSeconds(secs); break;
                case "ban": r = Punish.Ban(rep.Guid, rep.Rider, "ban-perm", 0, full, true, "discord", by); outcome = "Permanently banned"; break;
                default: outcome = "No action taken"; break;
            }
            if (r != "ok" && !r.StartsWith("ok")) { answer("❌ " + r + (action == "kick" ? " You can warn or ban them instead." : "")); return; }
            lock (storeLk) { rep.Outcome = outcome; rep.Action = action; rep.Decision = reason; rep.HandledBy = by; rep.HandledAt = U.Now(); }
            SaveStore();
            Events.Add("info", "players", "REPORT #" + rep.Id + " on " + rep.Rider + " handled by " + by + ": " + outcome + " - " + reason);
            if (rep.ChannelId != null && rep.MessageId != null)
                Http("PATCH", Api + "/channels/" + rep.ChannelId + "/messages/" + rep.MessageId, new Dictionary<string, object> { { "embeds", new object[] { ReportEmbed(rep) } }, { "components", ReportRows(rep) } }, true);
            var T = C.Texts ?? new BotTexts();
            var v = new Dictionary<string, string> { { "name", rep.ReporterName }, { "rider", rep.Rider }, { "outcome", outcome }, { "reason", reason }, { "admin", by }, { "id", rep.Id } };
            bool dm = DmQuiet(rep.ReporterId, Links.Fill(T.ReportDmTitle, v), Links.Fill(T.ReportDm, v), action == "none" ? 0x95A5A6 : 0x2ECC71);
            if (rep.Ticket && rep.ChannelId != null)
                Http("POST", Api + "/channels/" + rep.ChannelId + "/messages", new Dictionary<string, object> { { "content", "<@" + rep.ReporterId + "> staff decided: **" + outcome + "**\nReason: " + Esc(reason) },
                    { "allowed_mentions", new Dictionary<string, object> { { "users", new[] { rep.ReporterId } } } } }, true);
            answer("✅ " + outcome + " (" + Esc(rep.Rider) + "). " + (dm ? "The reporter was DMed." : "Couldn't DM the reporter (their DMs are closed)."));
        }

        /// <summary>DM without the public fallback channel (reports are private).</summary>
        static bool DmQuiet(string userId, string title, string text, int color)
        {
            if (!Links.Valid(userId)) return false;
            var embed = new Dictionary<string, object> { { "title", title ?? "" }, { "description", text.Length > 4000 ? text.Substring(0, 4000) : text }, { "color", color }, { "footer", new Dictionary<string, object> { { "text", Links.ServerName() } } } };
            var ch = Http("POST", Api + "/users/@me/channels", new Dictionary<string, object> { { "recipient_id", userId } }, true);
            return ch != null && ch.ContainsKey("id") && Http("POST", Api + "/channels/" + ch["id"] + "/messages", new Dictionary<string, object> { { "embeds", new object[] { embed } } }, true) != null;
        }

        /// <summary>Report history for the manager.</summary>
        public static object ReportList()
        {
            lock (storeLk) return Reports.OrderByDescending(r => r.T).Take(200).Select(r => new
            {
                id = r.Id, t = r.T, reporter = r.ReporterName, reporterId = r.ReporterId, rider = r.Rider, guid = r.Guid, reason = r.Reason, clip = r.Clip,
                ticket = r.Ticket, outcome = r.Outcome, decision = r.Decision, by = r.HandledBy, handledAt = r.HandledAt
            }).ToList();
        }
    }
}
