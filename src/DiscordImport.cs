// Setup codes from the "MXB Server Setup" Discord bot. The bot builds the roles and channels in a fresh Discord
// server and prints a code (MXB1:<base64 json>). Pasting it here fills in every ID and the log channels at once.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace MxbManager
{
    public static partial class DiscordBot
    {
        public static readonly string[] SetupLogNames = { "joins", "chat", "punishments", "server", "alerts", "commands", "config" };

        public static string ImportSetupCode(string code, out string summary)
        {
            summary = null;
            code = (code ?? "").Trim();
            int at = code.IndexOf("MXB1:", StringComparison.Ordinal);
            if (at < 0) return "That isn't a setup code. It starts with MXB1: (copy the whole line from the setup bot's message).";
            string b64 = new string(code.Substring(at + 5).TakeWhile(x => !char.IsWhiteSpace(x) && x != '`').ToArray());
            Dictionary<string, object> d;
            try { d = U.Json().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Convert.FromBase64String(b64))); }
            catch { return "The setup code is damaged. Copy it again (the whole line)."; }
            Func<Dictionary<string, object>, string, string> S = (o, k) => { object v; return o != null && o.TryGetValue(k, out v) && v != null ? Convert.ToString(v).Trim() : ""; };
            Func<string, Dictionary<string, object>> Obj = k => { object v; return d.TryGetValue(k, out v) ? v as Dictionary<string, object> : null; };
            string guild = S(d, "guild");
            if (!Links.Valid(guild)) return "The setup code has no server ID.";
            var roles = Obj("roles"); var ch = Obj("channels"); var logs = Obj("logs");
            Func<string, string> R = k => { string v = S(roles, k); return Links.Valid(v) ? v : ""; };
            Func<string, string> Ch = k => { string v = S(ch, k); return Links.Valid(v) ? v : ""; };

            var c = C;
            var lines = new List<string>();
            c.GuildId = guild;
            if (R("admin") != "") { c.AdminRoleIds = new List<string> { R("admin") }; lines.Add("Admin role"); }
            if (R("mod") != "") { c.ModRoleIds = new List<string> { R("mod") }; lines.Add("Moderator role"); }
            if (R("banned") != "") { c.BannedRoleId = R("banned"); lines.Add("Banned role"); }
            if (R("linked") != "") { c.LinkedRoleId = R("linked"); lines.Add("Linked role"); }
            if (R("whitelisted") != "") { c.WhitelistRoleIds = new List<string> { R("whitelisted") }; lines.Add("Whitelisted role"); }
            if (Ch("tickets") != "") { c.TicketCategoryId = Ch("tickets"); lines.Add("ticket category"); }
            if (Ch("appeal") != "") { c.AppealChannelId = Ch("appeal"); lines.Add("appeal channel"); }
            if (Ch("support") != "") { c.SupportChannelId = Ch("support"); lines.Add("support channel"); }
            if (Ch("reports") != "") { c.ReportChannelId = Ch("reports"); lines.Add("report log channel"); }
            string invite = S(d, "invite");
            if (invite.StartsWith("https://discord.gg/") || invite.StartsWith("https://discord.com/invite/")) { c.InviteUrl = invite; lines.Add("invite link"); }

            if (logs != null)
            {
                var targets = SetupLogNames.Select(nm => S(logs, nm)).Where(Links.Valid).Distinct().ToList();
                if (c.Channels == null) c.Channels = new List<LogRoute>();
                c.Channels.RemoveAll(r => r != null && (targets.Contains((r.Target ?? "").Trim()) || (r.Name ?? "").StartsWith("Setup - ")));
                int n = 0;
                foreach (var cat in SetupLogNames)
                {
                    string id = S(logs, cat);
                    if (!Links.Valid(id)) continue;
                    var route = c.Channels.FirstOrDefault(r => r.Target == id);
                    if (route == null) c.Channels.Add(route = new LogRoute { Name = "Setup - " + cat, Target = id, Enabled = true, Categories = new List<string>() });
                    if (!route.Categories.Contains(cat)) route.Categories.Add(cat);
                    n++;
                }
                if (n > 0) lines.Add(n + " log channel" + (n == 1 ? "" : "s"));
            }
            c.Enabled = true;
            Program.SaveConfig();
            Events.Add("info", "config", "Discord setup code imported for server " + (S(d, "name") != "" ? S(d, "name") : guild) + ": " + string.Join(", ", lines));
            summary = string.Join(", ", lines);

            if (!string.IsNullOrWhiteSpace(c.BotToken))
            {
                Restart();
                // once connected: post the ticket / report / appeal buttons in their channels
                ThreadPool.QueueUserWorkItem(delegate
                {
                    for (int i = 0; i < 60 && !(connected && appId != null); i++) Thread.Sleep(1000);
                    Thread.Sleep(3000);
                    if (!connected) return;
                    string r = PostTicketPanels();
                    if (r != "ok") Events.Add("warn", "discord", "Setup: couldn't post the ticket buttons yet: " + r + " (Settings → Tickets & Reports → Post the ticket buttons)");
                });
            }
            return "ok";
        }
    }
}
