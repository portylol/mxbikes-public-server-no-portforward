// Discord integration: a bot (slash commands + logging to channels) and plain webhooks (logging only).
// Everything is configured in the manager's Discord tab - nothing here is tied to one server or person.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MxbManager
{
    public class DiscordConfig
    {
        public bool Enabled = false;                 // run the bot
        public string BotToken = "";
        public string GuildId = "";                  // server the slash commands are registered in
        public List<string> AdminRoleIds = new List<string>();   // full control (ban, unban, restart, console)
        public List<string> ModRoleIds = new List<string>();     // warn, kick, temp ban, say, punishments
        public bool PublicCommands = true;           // /status /players /player for everyone
        public List<string> CommandRoleIds = new List<string>(); // if set: only these roles (plus mods/admins) can use any command
        public List<CommandRule> Commands = new List<CommandRule>();   // per-command on/off and role lock
        public bool ShowPresence = true;             // "Watching 3/20 riders" status on the bot
        public List<LogRoute> Channels = new List<LogRoute>();   // bot posts to these channel IDs
        public List<LogRoute> Webhooks = new List<LogRoute>();   // webhook URLs (no bot needed)

        // ---- linking Discord accounts to in-game GUIDs
        public bool LinkEnabled = true;              // /link and !link
        public bool AutoLink = true;                 // MXB In-game Plugin players are linked when they join (reads Discord statuses: needs the Presence Intent)
        public string LinkedRoleId = "";             // optional role given to linked members
        public List<string> WhitelistRoleIds = new List<string>();
        public bool StripRolesOnBan = true;          // banned (game or Discord): all roles removed and kept, Banned role given; restored on unban
        public bool RequireLink = false;             // players must be in the Discord server with a linked account to play
        public string InviteUrl = "";                // shown to players who need to join the Discord
        public string TicketCategoryId = "";         // ticket channels are created in this category
        public string AppealChannelId = "";          // the one channel banned members can see; has the "Appeal" button
        public string SupportChannelId = "";         // has the "Someone linked my account" and "Report a player" buttons
        public string ReportChannelId = "";          // /reportplayer reports go here (staff only), with action buttons
        public string BannedRoleId = "";             // role given to linked members while they're banned
        public bool LinkedBans = true;               // linked players: refused at the door + Discord role/DM instead of the in-game notice
        public bool DmPunishments = true;            // DM linked players about warnings, kicks, bans and unbans
        public string BanNoticeChannelId = "";       // if a DM can't be delivered, mention them here instead (optional)
        public BotTexts Texts = new BotTexts();
        public CardLayout Card = new CardLayout();
    }

    public class CommandRule { public string Name = ""; public bool Enabled = true; public List<string> RoleIds = new List<string>(); }

    /// <summary>Editable wording. Placeholders: {server} {name} {admin} {reason} {type} {length} {expires} {count} {limit} {code} {discord}</summary>
    public class BotTexts
    {
        public string ServerName = "";   // empty = the Discord server's name
        public string BanDmTitle = "🔨 You were banned from {server}";
        public string BanDm = "**Player:** {name}\n**Ban:** {type}\n**Banned by:** {admin}\n**Reason:** {reason}\n**Expires:** {expires}";
        public string UnbanDm = "✅ Your ban on **{server}** was lifted. You can join again.";
        public string WarnDm = "⚠️ You were warned on **{server}** by {admin} ({count}/{limit}).\n**Reason:** {reason}";
        public string KickDm = "👢 You were kicked from **{server}** by {admin}.\n**Reason:** {reason}";
        public string LinkedChat = "{name} is now linked to Discord user {discord}. Not you? Tell a staff member.";
        public string LinkedDm = "🔗 Your Discord account is now linked to **{name}** on **{server}**.";
        public string WhitelistChat = "{name}, this server is whitelist only. You'll be removed in a few seconds.";
        public string RequireLinkChat = "{name}, to play here you need to be in our Discord with your account linked. Join {invite} and type /link {name}, then join again.";
        public string ReportDmTitle = "📣 Your report was reviewed";
        public string ReportDm = "Thanks for reporting **{rider}** on **{server}**. Our staff took a look and decided: **{outcome}**.\n**Reason:** {reason}";
        public string WhitelistLinkChat = "{name}, this server is whitelist only. Have the whitelisted role in our Discord? Type /link {name} there, then join again.";
    }

    /// <summary>Who sees each part of /player: "all", "staff" or "off".</summary>
    public class CardLayout
    {
        public string Status = "all", PlayTime = "all", FirstSeen = "all", Racing = "all", BestLaps = "all", Names = "all";
        public string Discord = "staff", Guid = "staff", Warnings = "staff", Ban = "staff", Punishments = "staff";
    }

    public class LogRoute
    {
        public string Name = ""; public string Target = ""; public bool Enabled = true;
        public List<string> Categories = new List<string>();
    }

    public static partial class DiscordBot
    {
        public static readonly string[][] Categories = {
            new[] { "joins", "Players joining and leaving, new players, name changes" },
            new[] { "chat", "In-game chat" },
            new[] { "punishments", "Warnings, kicks, bans, unbans, blocked rejoins" },
            new[] { "server", "Server start, stop, restart, crashes, session changes" },
            new[] { "alerts", "Errors, alerts, floods, keyword alerts" },
            new[] { "commands", "Commands run from the manager, console or Discord" },
            new[] { "config", "Settings changes" },
        };
        const string Api = "https://discord.com/api/v10";

        static DiscordConfig C { get { return Program.Cfg.Discord ?? (Program.Cfg.Discord = new DiscordConfig()); } }

        // ------------------------------------------------------------ state
        static CancellationTokenSource cts;
        static volatile bool connected;
        static string botName, appId, lastError, guildName, botUserId;
        static long connectedAt, commandsAt;
        static int commandsCount;
        static bool hooked;
        static readonly object qlk = new object();
        static readonly Dictionary<string, List<object>> queue = new Dictionary<string, List<object>>();   // key "c:<id>" or "w:<url>"
        static Thread sender;

        public static object Status()
        {
            return new
            {
                enabled = C.Enabled, hasToken = !string.IsNullOrEmpty(C.BotToken), connected = connected, bot = botName, appId = appId,
                guild = guildName, error = lastError, since = connectedAt, commands = commandsCount, commandsAt = commandsAt,
                lastHeard = lastRecvAt, lastHeartbeatAck = lastAckAt, lastCommand = lastInteractionAt,
                invite = appId == null ? null : "https://discord.com/oauth2/authorize?client_id=" + appId + "&scope=bot%20applications.commands&permissions=" + (16 + 1024 + 2048 + 16384 + 32768 + 65536 + 268435456),
                categories = Categories.Select(c => new { id = c[0], about = c[1] }).ToList(),
                commandList = CommandInfo(),
                linked = ServerLog.HistoryList().Count(r => !string.IsNullOrEmpty(r.DiscordId))
            };
        }

        public static void Start()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (!hooked)
            {
                hooked = true;
                Links.StartRoleWhitelist();
                StartModTimer();
                Events.Added += OnEvent;
                ServerLog.LineAdded += OnConsoleLine;
                sender = new Thread(SendLoop) { IsBackground = true, Name = "discord-send" }; sender.Start();
            }
            if (C.Enabled && !string.IsNullOrWhiteSpace(C.BotToken))
            {
                cts = new CancellationTokenSource();
                var ct = cts.Token;
                gateway = new Thread(() => GatewayLoop(ct)) { IsBackground = true, Name = "discord-gateway" };
                gateway.Start();
            }
            else { connected = false; lastError = C.Enabled ? "No bot token set" : null; }
        }

        static Thread gateway;
        static readonly object restartLk = new object();
        public static void Restart()
        {
            lock (restartLk)
            {
                try { if (cts != null) cts.Cancel(); } catch { }
                try { var s = ws; if (s != null) s.Abort(); } catch { }
                if (gateway != null && gateway.IsAlive) gateway.Join(5000);   // let the old connection finish before the new one starts
                connected = false; botName = null; lastError = null; seq = -1;
                PresencesRefused = false;   // try the Presence Intent again (it may have been turned on since)
                Start();
            }
        }

        // Called after settings are saved: (re)connect the bot only when something that matters to the connection changed.
        public static void OnConfigSaved(DiscordConfig before)
        {
            var n = C;
            bool changed = before == null || before.Enabled != n.Enabled || (before.BotToken ?? "") != (n.BotToken ?? "") || (before.GuildId ?? "") != (n.GuildId ?? "") ||
                before.AutoLink != n.AutoLink || before.LinkEnabled != n.LinkEnabled;   // these change the bot's intents
            bool dead = n.Enabled && !connected;
            if (changed || dead) ThreadPool.QueueUserWorkItem(delegate { Restart(); });
            else if (connected && ((before.ShowPresence != n.ShowPresence))) Send(new Dictionary<string, object> { { "op", 3 }, { "d", Presence() } }, CancellationToken.None);
            // command switched on/off: update the slash command list in Discord
            Func<DiscordConfig, string> sig = x => x == null ? "" : x.LinkEnabled + "|" + string.Join(",", (x.Commands ?? new List<CommandRule>()).Where(r => r != null && !r.Enabled).Select(r => r.Name).OrderBy(s => s));
            if (!changed && connected && sig(before) != sig(n)) ThreadPool.QueueUserWorkItem(delegate { string r = RegisterCommands(); if (r != "ok") Events.Add("warn", "discord", r); });
        }

        // ------------------------------------------------------------ logging (bot channels + webhooks)
        static string CategoryOf(Ev e)
        {
            if (e.Cat == "discord") return null;   // never echo our own messages
            if (e.Level == "error" || e.Level == "alert" || e.Cat == "flood" || e.Cat == "keyword") return "alerts";
            if (e.Cat == "players")
                return Regex.IsMatch(e.Msg, @"^(WARN|UNWARN|KICK|TEMP BAN|PERMANENT BAN|BAN|UNBAN|GAME|CHEAT|DISCORD|TICKET|REPORT|LINK|UNLINK)\b") || e.Msg.Contains("tried to join") ? "punishments" : "joins";
            if (e.Cat == "server" || e.Cat == "manager") return "server";
            if (e.Cat == "command") return "commands";
            if (e.Cat == "config") return "config";
            if (e.Cat == "game") return "punishments";
            return null;
        }

        static string Icon(string cat, string msg)
        {
            switch (cat)
            {
                case "punishments":
                    if (msg.StartsWith("WARN")) return "⚠️";
                    if (msg.StartsWith("UNBAN") || msg.StartsWith("UNWARN")) return "✅";
                    if (msg.StartsWith("KICK")) return "👢";
                    if (msg.Contains("tried to join")) return "⛔";
                    return "🔨";
                case "joins": return "👤";
                case "server": return "🖥️";
                case "alerts": return "🚨";
                case "commands": return "⌨️";
                case "config": return "⚙️";
            }
            return "•";
        }

        static void OnEvent(Ev e)
        {
            string cat = CategoryOf(e);
            if (cat == null) return;
            Route(cat, Icon(cat, e.Msg) + " " + Esc(e.Msg));
        }

        static readonly Regex reJoin = new Regex(@"^(?:Spectator )?[Cc]onnection: (\d+) (.+?) GUID: (\w+)");
        static void OnConsoleLine(string cat, string text)
        {
            string clean = Regex.Replace(text, @"\s+-\s+\[[^\]]*\]\s*$", "");
            if (cat == "chat") { Route("chat", "💬 " + Esc(clean)); return; }
            var m = reJoin.Match(text);
            if (m.Success) { Route("joins", "➡️ **" + Esc(m.Groups[2].Value) + "** joined (#" + m.Groups[1].Value + " · `" + m.Groups[3].Value + "`)"); return; }
            if (cat == "leave") { Route("joins", "⬅️ " + Esc(clean)); return; }
            if (cat == "session" && !clean.StartsWith("====")) Route("server", "🏁 " + Esc(clean));
        }

        public static string Esc(string s)
        {
            if (s == null) return "";
            return Regex.Replace(s, @"([\\*_~`|>])", @"\$1").Replace("@", "@​");
        }

        static IEnumerable<string> TargetsFor(string cat)
        {
            foreach (var r in C.Channels.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Target) && (r.Categories.Contains(cat) || r.Categories.Contains("all"))))
                if (connected) yield return "c:" + r.Target.Trim();
            foreach (var r in C.Webhooks.Where(r => r.Enabled && IsWebhook(r.Target) && (r.Categories.Contains(cat) || r.Categories.Contains("all"))))
                yield return "w:" + r.Target.Trim();
        }

        public static bool IsWebhook(string url)
        {
            return url != null && Regex.IsMatch(url.Trim(), @"^https://(?:ptb\.|canary\.)?(?:discord|discordapp)\.com/api/webhooks/\d+/[\w-]+$");
        }

        static void Route(string cat, string line)
        {
            line = (line.Length > 1800 ? line.Substring(0, 1800) + "…" : line);
            lock (qlk)
                foreach (var t in TargetsFor(cat))
                {
                    List<object> l; if (!queue.TryGetValue(t, out l)) queue[t] = l = new List<object>();
                    if (l.Count < 500) l.Add(line);
                }
        }
        static void RouteEmbed(string cat, Dictionary<string, object> embed)
        {
            lock (qlk)
                foreach (var t in TargetsFor(cat))
                {
                    List<object> l; if (!queue.TryGetValue(t, out l)) queue[t] = l = new List<object>();
                    if (l.Count < 500) l.Add(embed);
                }
        }

        // batches lines every 2 s so a busy server doesn't hit Discord's rate limits
        static void SendLoop()
        {
            while (true)
            {
                Thread.Sleep(2000);
                Dictionary<string, List<object>> batch;
                lock (qlk) { if (queue.Count == 0) continue; batch = new Dictionary<string, List<object>>(queue); queue.Clear(); }
                foreach (var kv in batch)
                {
                    var text = new StringBuilder();
                    Action flush = () => { if (text.Length > 0) { Post(kv.Key, new Dictionary<string, object> { { "content", text.ToString() } }); text.Clear(); } };
                    foreach (var item in kv.Value)
                    {
                        var embed = item as Dictionary<string, object>;
                        if (embed != null) { flush(); Post(kv.Key, new Dictionary<string, object> { { "embeds", new[] { embed } } }); continue; }
                        string s = (string)item;
                        if (text.Length + s.Length + 1 > 1900) flush();
                        text.Append(s).Append('\n');
                    }
                    flush();
                }
            }
        }

        static void Post(string key, Dictionary<string, object> payload)
        {
            payload["allowed_mentions"] = new Dictionary<string, object> { { "parse", new string[0] } };
            if (key.StartsWith("w:"))
            {
                payload["username"] = "MX Bikes Server";
                Http("POST", key.Substring(2), payload, false);
            }
            else Http("POST", Api + "/channels/" + key.Substring(2) + "/messages", payload, true);
        }

        public static string Test(string target)
        {
            if (target == "webhooks")
            {
                var hooks = C.Webhooks.Where(w => w.Enabled && IsWebhook(w.Target)).ToList();
                if (hooks.Count == 0) return "No enabled webhooks with a valid URL.";
                foreach (var w in hooks) { var r = Http("POST", w.Target.Trim(), new Dictionary<string, object> { { "content", "✅ Test from MXB Server Manager (" + Esc(w.Name) + ": " + string.Join(", ", w.Categories) + ")" }, { "username", "MX Bikes Server" } }, false); if (r == null) return "Webhook \"" + w.Name + "\" failed: " + lastHttpError; }
                return "ok";
            }
            if (target == "channels")
            {
                if (!connected) return "The bot isn't connected.";
                var chans = C.Channels.Where(w => w.Enabled && !string.IsNullOrWhiteSpace(w.Target)).ToList();
                if (chans.Count == 0) return "No log channels set.";
                foreach (var ch in chans) { var r = Http("POST", Api + "/channels/" + ch.Target.Trim() + "/messages", new Dictionary<string, object> { { "content", "✅ Test from MXB Server Manager (" + string.Join(", ", ch.Categories) + ")" } }, true); if (r == null) return "Channel " + ch.Target + " failed: " + lastHttpError; }
                return "ok";
            }
            if (target == "commands") { if (!connected) return "The bot isn't connected."; return RegisterCommands(); }
            return "Unknown test.";
        }

        // ------------------------------------------------------------ REST
        static string lastHttpError;
        static Dictionary<string, object> Http(string method, string url, object body, bool bot)
        {
            var o = HttpAny(method, url, body, bot);
            if (o == null) return null;
            return o as Dictionary<string, object> ?? new Dictionary<string, object>();
        }
        /// <summary>Like Http, but returns arrays too (object[]). Null on failure.</summary>
        static object HttpAny(string method, string url, object body, bool bot, string auditReason = null)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = method; req.Timeout = 15000; req.UserAgent = "DiscordBot (https://github.com, " + Program.Version + ") MXB-Server-Manager";
                    if (bot) req.Headers["Authorization"] = "Bot " + C.BotToken;
                    if (auditReason != null) req.Headers["X-Audit-Log-Reason"] = Uri.EscapeDataString(auditReason.Length > 400 ? auditReason.Substring(0, 400) : auditReason);
                    if (body != null)
                    {
                        var bytes = Encoding.UTF8.GetBytes(U.ToJson(body));
                        req.ContentType = "application/json"; req.ContentLength = bytes.Length;
                        using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                    }
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var rd = new StreamReader(resp.GetResponseStream()))
                    {
                        string t = rd.ReadToEnd();
                        return t.Length > 0 && (t[0] == '{' || t[0] == '[') ? U.Json().DeserializeObject(t) : new Dictionary<string, object>();
                    }
                }
                catch (WebException we)
                {
                    var resp = we.Response as HttpWebResponse;
                    string t = "";
                    if (resp != null) try { using (var rd = new StreamReader(resp.GetResponseStream())) t = rd.ReadToEnd(); } catch { }
                    if (resp != null && (int)resp.StatusCode == 429)
                    {
                        double wait = 1;
                        try { var d = (Dictionary<string, object>)U.Json().DeserializeObject(t); wait = Convert.ToDouble(d["retry_after"]); } catch { }
                        Thread.Sleep((int)Math.Min(30000, wait * 1000 + 250));
                        continue;
                    }
                    lastHttpError = (resp != null ? (int)resp.StatusCode + " " : "") + (t.Length > 0 ? t : we.Message);
                    if (lastHttpError.Length > 300) lastHttpError = lastHttpError.Substring(0, 300);
                    Log.Debug("discord", method + " " + Regex.Replace(url, @"webhooks/\d+/[\w-]+", "webhooks/…") + " failed: " + lastHttpError);
                    return null;
                }
                catch (Exception e) { lastHttpError = e.Message; return null; }
            }
            return null;
        }

        // ------------------------------------------------------------ gateway
        static ClientWebSocket ws;   // the current connection only (each connection keeps its own reference too)
        static readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        static long seq = -1;
        static bool fatal;
        static long lastRecvAt, lastAckAt, lastInteractionAt;

        static void GatewayLoop(CancellationToken ct)
        {
            int backoff = 5; fatal = false;
            while (!ct.IsCancellationRequested && !fatal)
            {
                bool wasUp = false;
                try { RunGateway(ct, () => wasUp = true).Wait(); }
                catch (Exception e) { var ie = e is AggregateException ? e.InnerException : e; if (!ct.IsCancellationRequested) { lastError = ie.Message; Log.Debug("discord", "gateway: " + ie); } }
                if (ct.IsCancellationRequested) break;
                if (wasUp) { Events.Add("warn", "discord", "Discord bot disconnected" + (lastError != null ? " (" + lastError + ")" : "") + " - reconnecting"); backoff = 2; }
                else Events.Add("warn", "discord", "Discord bot couldn't connect" + (lastError != null ? ": " + lastError : "") + " - retrying in " + backoff + "s");
                connected = false;
                if (fatal) break;
                if (ct.WaitHandle.WaitOne(backoff * 1000)) break; backoff = Math.Min(Math.Max(backoff, 5) * 2, 120);
            }
            connected = false;
        }

        static async Task Send(ClientWebSocket sock, object payload, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(U.ToJson(payload));
            await sendLock.WaitAsync(ct);
            try { await sock.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct); }
            finally { sendLock.Release(); }
        }
        static Task Send(object payload, CancellationToken ct) { var s = ws; return s == null ? Task.FromResult(0) : Send(s, payload, ct); }

        static async Task RunGateway(CancellationToken ct, Action onReady)
        {
            var ws = new ClientWebSocket();   // local: this connection only
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            DiscordBot.ws = ws;
            await ws.ConnectAsync(new Uri("wss://gateway.discord.gg/?v=10&encoding=json"), ct);
            var buf = new byte[65536];
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lastRecvAt = U.Now(); lastAckAt = U.Now();
            readyCallback = onReady;
            try
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var ms = new MemoryStream();
                    WebSocketReceiveResult res;
                    do { res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct); ms.Write(buf, 0, res.Count); } while (!res.EndOfMessage);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        int code = ws.CloseStatus.HasValue ? (int)ws.CloseStatus.Value : 0;
                        if (code == 4004) { fatal = true; lastError = "Discord rejected the bot token (check it in the Discord tab)"; Events.Add("error", "discord", lastError); }
                        else if (code == 4014 && askedPresences)
                        {   // the Presence Intent isn't switched on for this bot: carry on without automatic linking
                            PresencesRefused = true;
                            lastError = "Discord refused the Presence Intent";
                            Events.Add("warn", "discord", "Automatic linking for MXB In-game Plugin players is off: turn on the Presence Intent for your bot (discord.com/developers → your app → Bot → Privileged Gateway Intents → Presence Intent), then reconnect the bot. /link still works.");
                        }
                        else if (code == 4014 || code == 4013) { fatal = true; lastError = "Discord refused the bot's intents (" + code + ")"; Events.Add("error", "discord", lastError); }
                        else lastError = "Gateway closed (" + code + " " + ws.CloseStatusDescription + ")";
                        return;
                    }
                    lastRecvAt = U.Now();
                    Dictionary<string, object> msg;
                    try { msg = (Dictionary<string, object>)U.Json().DeserializeObject(Encoding.UTF8.GetString(ms.ToArray())); }
                    catch (Exception e) { Log.Debug("discord", "bad gateway message: " + e.Message); continue; }
                    int op = Convert.ToInt32(msg["op"]);
                    if (msg.ContainsKey("s") && msg["s"] != null) seq = Convert.ToInt64(msg["s"]);
                    switch (op)
                    {
                        case 10:   // hello: start heartbeating, then identify
                            {
                                int interval = Convert.ToInt32(((Dictionary<string, object>)msg["d"])["heartbeat_interval"]);
                                var hbToken = linked.Token;
                                Task.Run(async () =>
                                {
                                    try
                                    {
                                        await Task.Delay(new Random().Next(interval), hbToken);
                                        while (!hbToken.IsCancellationRequested && ws.State == WebSocketState.Open)
                                        {
                                            long sentAt = U.Now();
                                            await Send(ws, new Dictionary<string, object> { { "op", 1 }, { "d", seq < 0 ? null : (object)seq } }, hbToken);
                                            await Task.Delay(interval, hbToken);
                                            // watchdog: Discord must acknowledge every heartbeat. No ACK = dead connection
                                            // (Discord already shows the bot offline), so drop it and reconnect.
                                            if (lastAckAt < sentAt) { lastError = "Discord stopped answering heartbeats"; ws.Abort(); return; }
                                        }
                                    }
                                    catch (OperationCanceledException) { }
                                    catch (Exception e) { if (!hbToken.IsCancellationRequested) { lastError = "heartbeat failed: " + e.Message; try { ws.Abort(); } catch { } } }
                                });
                                await Send(ws, new Dictionary<string, object> { { "op", 2 }, { "d", new Dictionary<string, object> {
                                    { "token", C.BotToken.Trim() }, { "intents", Intents() },
                                    { "properties", new Dictionary<string, object> { { "os", "windows" }, { "browser", "mxb-server-manager" }, { "device", "mxb-server-manager" } } },
                                    { "presence", Presence() } } } }, ct);
                                break;
                            }
                        case 11: lastAckAt = U.Now(); break;   // heartbeat ACK
                        case 1: await Send(ws, new Dictionary<string, object> { { "op", 1 }, { "d", seq < 0 ? null : (object)seq } }, ct); break;
                        case 7: lastError = "Discord asked the bot to reconnect"; return;
                        case 9: lastError = "Discord session invalidated"; await Task.Delay(3000, ct); return;
                        case 0:
                            try { await Dispatch((string)msg["t"], msg["d"] as Dictionary<string, object>, ct); }
                            catch (Exception e) { Events.Add("warn", "discord", "Discord event " + msg["t"] + " failed: " + e.Message); }
                            break;
                    }
                }
                if (lastError == null) lastError = "connection closed (" + ws.State + ")";
            }
            finally
            {
                linked.Cancel();
                if (DiscordBot.ws == ws) connected = false;
                try { if (ws.State == WebSocketState.Open) ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(3000); else ws.Abort(); } catch { }
                try { ws.Dispose(); } catch { }
            }
        }
        static Action readyCallback;

        // Guilds (1), plus guild presences (256) for automatic linking: members' Discord statuses carry their GUID
        // when they play with the MXB In-game Plugin. Presences is a privileged intent; if Discord refuses it, the bot
        // reconnects without it.
        public static bool PresencesRefused;
        static bool askedPresences;
        static int Intents()
        {
            askedPresences = C.LinkEnabled && C.AutoLink && !PresencesRefused;
            return 1 | (askedPresences ? 256 : 0);
        }
        public static bool PresencesOn { get { return connected && askedPresences; } }

        // A member's status: any activity whose party id is "mxb:<GUID>" (set by the MXB In-game Plugin) claims that GUID.
        static void OnPresence(Dictionary<string, object> p)
        {
            if (p == null) return;
            var user = p.ContainsKey("user") ? p["user"] as Dictionary<string, object> : null;
            if (user == null || !user.ContainsKey("id")) return;
            string uid = Convert.ToString(user["id"]);
            string uname = user.ContainsKey("global_name") && user["global_name"] != null ? Convert.ToString(user["global_name"]) :
                           user.ContainsKey("username") && user["username"] != null ? Convert.ToString(user["username"]) : null;
            string guid = null;
            var acts = p.ContainsKey("activities") ? p["activities"] as object[] : null;
            if (acts == null && p.ContainsKey("activities") && p["activities"] is System.Collections.ArrayList) acts = ((System.Collections.ArrayList)p["activities"]).ToArray();
            foreach (var o in acts ?? new object[0])
            {
                var a = o as Dictionary<string, object>;
                var party = a != null && a.ContainsKey("party") ? a["party"] as Dictionary<string, object> : null;
                string pid = party != null && party.ContainsKey("id") ? Convert.ToString(party["id"]) : null;
                var m = pid == null ? null : Regex.Match(pid, @"^mxb:([0-9A-Fa-f]{8,40})$");
                if (m != null && m.Success) { guid = m.Groups[1].Value.ToUpperInvariant(); break; }
            }
            Links.OnPresence(uid, uname, guid);
        }

        static string lastPresence;
        static Dictionary<string, object> Presence()
        {
            string text = (Server.Running ? ServerLog.OnlineList().Count + " rider" + (ServerLog.OnlineList().Count == 1 ? "" : "s") : "server offline") + (ServerLog.CurrentTrack != null && Server.Running ? " · " + ServerLog.CurrentTrack : "");
            lastPresence = text;
            return new Dictionary<string, object> { { "since", null }, { "status", Server.Running ? "online" : "idle" }, { "afk", false },
                { "activities", C.ShowPresence ? new object[] { new Dictionary<string, object> { { "name", text }, { "type", 3 } } } : new object[0] } };
        }

        static async Task Dispatch(string t, Dictionary<string, object> d, CancellationToken ct)
        {
            if (t == "READY")
            {
                var user = (Dictionary<string, object>)d["user"];
                botName = (string)user["username"]; botUserId = (string)user["id"];
                appId = (string)((Dictionary<string, object>)d["application"])["id"];
                connected = true; connectedAt = U.Now(); lastError = null;
                var rc = readyCallback; if (rc != null) rc();
                Events.Add("info", "discord", "Discord bot connected as " + botName);
                ThreadPool.QueueUserWorkItem(delegate { string r = RegisterCommands(); if (r != "ok") Events.Add("warn", "discord", r); });
                // keep the "Watching N riders" status current
                var tok = ct;
                Task.Run(async () =>
                {
                    while (!tok.IsCancellationRequested && connected)
                    {
                        await Task.Delay(30000, tok);
                        var p = Presence();
                        if (C.ShowPresence) await Send(new Dictionary<string, object> { { "op", 3 }, { "d", p } }, tok);
                    }
                });
            }
            else if (t == "GUILD_CREATE" && d != null && (string)d["id"] == C.GuildId)
            {
                guildName = d.ContainsKey("name") ? (string)d["name"] : null;
                var ps = d.ContainsKey("presences") ? d["presences"] as object[] : null;
                if (ps == null && d.ContainsKey("presences") && d["presences"] is System.Collections.ArrayList) ps = ((System.Collections.ArrayList)d["presences"]).ToArray();
                foreach (var o in ps ?? new object[0]) { try { OnPresence(o as Dictionary<string, object>); } catch { } }
            }
            else if (t == "PRESENCE_UPDATE" && d != null && Convert.ToString(d.ContainsKey("guild_id") ? d["guild_id"] : "") == C.GuildId) OnPresence(d);
            else if (t == "INTERACTION_CREATE") { lastInteractionAt = U.Now(); var dd = d; ThreadPool.QueueUserWorkItem(delegate { try { Interaction(dd); } catch (Exception e) { Log.Error("discord", "Command failed: " + e.Message); } }); }
            await Task.FromResult(0);
        }

        // ------------------------------------------------------------ slash commands
        static object Opt(string name, string desc, int type, bool required, bool auto = false)
        {
            var o = new Dictionary<string, object> { { "name", name }, { "description", desc }, { "type", type }, { "required", required } };
            if (auto) o["autocomplete"] = true;
            return o;
        }
        static object Cmd(string name, string desc, params object[] opts)
        {
            return new Dictionary<string, object> { { "name", name }, { "description", desc }, { "type", 1 }, { "options", opts }, { "dm_permission", false } };
        }

        static string RegisterCommands()
        {
            if (appId == null) return "The bot isn't connected yet.";
            if (string.IsNullOrWhiteSpace(C.GuildId) || !Regex.IsMatch(C.GuildId.Trim(), @"^\d{15,22}$")) return "Set your Discord server (guild) ID in the Discord tab so the slash commands can be added.";
            const int S = 3, I = 4;
            var cmds = new object[]
            {
                Cmd("status", "Server status: players, track, session"),
                Cmd("players", "Who is online right now"),
                Cmd("player", "A player's card: play time, Discord link, warnings", Opt("name", "Player name or GUID", S, true, true)),
                Cmd("warn", "Warn a player", Opt("player", "Player number, name or GUID", S, true, true), Opt("reason", "Why", S, true)),
                Cmd("unwarn", "Clear a player's warnings", Opt("player", "Player name or GUID", S, true, true)),
                Cmd("kick", "Kick an online player", Opt("player", "Player number or name", S, true, true), Opt("reason", "Why", S, true)),
                Cmd("tempban", "Temporarily ban a player", Opt("player", "Player number, name or GUID", S, true, true), Opt("duration", "e.g. 30s, 15m, 2h, 7d, 1w", S, true), Opt("reason", "Why", S, true)),
                Cmd("ban", "Permanently ban a player", Opt("player", "Player number, name or GUID", S, true, true), Opt("reason", "Why", S, true)),
                Cmd("unban", "Lift a player's ban", Opt("player", "Player name or GUID", S, true, true), Opt("note", "Optional note", S, false)),
                Cmd("punishments", "Recent warnings, kicks and bans", Opt("player", "Only this player", S, false, true), Opt("count", "How many (max 25)", I, false)),
                Cmd("say", "Send a chat message to the game", Opt("message", "Message", S, true)),
                Cmd("restart", "Restart the event or the whole server", new Dictionary<string, object> { { "name", "what" }, { "description", "What to restart" }, { "type", S }, { "required", true },
                    { "choices", new object[] { new Dictionary<string, object> { { "name", "event (keeps players connected)" }, { "value", "event" } }, new Dictionary<string, object> { { "name", "server (everyone is disconnected)" }, { "value", "server" } } } } }),
                Cmd("console", "Run a server console command", Opt("command", "e.g. !restart", S, true)),
                Cmd("link", "Link your Discord account to your MX Bikes rider (then join the server to confirm)", Opt("code", "Your link code from the MXB In-game Plugin (MXB-...)", S, false), Opt("player", "Or your in-game name, race number or GUID", S, false, true)),
                Cmd("unlink", "Admins: remove a player's Discord link", Opt("player", "The player's in-game name, race number or GUID", S, true, true)),
                Cmd("reportplayer", "Report a player to staff", Opt("player", "Their in-game name, race number or GUID", S, true, true), Opt("reason", "What did they do?", S, true), Opt("clip", "Medal, YouTube or other clip link (optional)", S, false)),
                MemberCmdDef(),
            };
            cmds = cmds.Where(x => { var rule = Rule((string)((Dictionary<string, object>)x)["name"]); return rule == null || rule.Enabled; }).ToArray();
            if (!C.LinkEnabled) cmds = cmds.Where(x => { var n = (string)((Dictionary<string, object>)x)["name"]; return n != "link" && n != "unlink"; }).ToArray();
            var r = Http("PUT", Api + "/applications/" + appId + "/guilds/" + C.GuildId.Trim() + "/commands", cmds, true);
            if (r == null) return "Couldn't add the slash commands to your Discord server: " + lastHttpError + " (is the bot invited with the applications.commands scope?)";
            commandsCount = cmds.Length; commandsAt = U.Now();
            Events.Add("info", "discord", "Discord slash commands registered (" + cmds.Length + ")");
            return "ok";
        }

        public enum Level { Public, Mod, Admin }
        static readonly Dictionary<string, Level> needs = new Dictionary<string, Level> {
            { "status", Level.Public }, { "players", Level.Public }, { "player", Level.Public },
            { "warn", Level.Mod }, { "unwarn", Level.Mod }, { "kick", Level.Mod }, { "tempban", Level.Mod }, { "punishments", Level.Mod }, { "say", Level.Mod },
            { "ban", Level.Admin }, { "unban", Level.Admin }, { "restart", Level.Admin }, { "console", Level.Admin },
            { "link", Level.Public }, { "unlink", Level.Admin }, { "reportplayer", Level.Public },
        };
        static readonly string[][] about = {
            new[] { "status", "Server status: players, track, session" }, new[] { "players", "Who is online right now" }, new[] { "player", "A player's card" },
            new[] { "link", "Link Discord to an in-game rider" }, new[] { "unlink", "Admins: remove a player's link" }, new[] { "reportplayer", "Report a player to staff" },
            new[] { "warn", "Warn a player" }, new[] { "unwarn", "Clear warnings" }, new[] { "kick", "Kick an online player" }, new[] { "tempban", "Temporary ban" },
            new[] { "punishments", "Recent warnings, kicks and bans" }, new[] { "say", "Chat message to the game" },
            new[] { "ban", "Permanent ban" }, new[] { "unban", "Lift a ban" }, new[] { "restart", "Restart the event or server" }, new[] { "console", "Run a console command" } };

        /// <summary>Every command with its default level, for the per-command settings.</summary>
        public static object CommandInfo()
        {
            return about.Select(a => new { name = a[0], about = a[1], level = needs[a[0]].ToString().ToLower(), ingame = false }).ToList();
        }

        static CommandRule Rule(string name) { return (C.Commands ?? new List<CommandRule>()).FirstOrDefault(r => r != null && r.Name == name); }
        static List<string> Clean(IEnumerable<string> ids) { return (ids ?? new List<string>()).Select(r => (r ?? "").Trim()).Where(r => r.Length > 0).ToList(); }
        static string Mentions(List<string> ids) { return string.Join(" / ", ids.Select(r => "<@&" + r + ">")); }

        /// <summary>Can someone with this level and these roles use the command? Used for slash commands and in-game ! commands.</summary>
        public static bool Allowed(string name, Level have, List<string> roles, out string why)
        {
            why = null;
            var rule = Rule(name);
            if (rule != null && !rule.Enabled) { why = "⛔ /" + name + " is turned off on this server."; return false; }
            if (have == Level.Admin) return true;
            var all = Clean(C.CommandRoleIds);
            if (all.Count > 0 && have == Level.Public && name != "link" && name != "reportplayer" && !roles.Any(all.Contains)) { why = "⛔ The bot's commands are locked to " + Mentions(all) + " on this server."; return false; }
            var only = rule == null ? new List<string>() : Clean(rule.RoleIds);
            if (only.Count > 0)
            {
                if (roles.Any(only.Contains)) return true;
                why = "⛔ /" + name + " is locked to " + Mentions(only) + "."; return false;
            }
            Level need; if (!needs.TryGetValue(name, out need)) need = Level.Admin;
            if (need == Level.Public && !C.PublicCommands && name != "link" && name != "reportplayer") need = Level.Mod;
            if (have < need) { why = "⛔ You need the " + (need == Level.Admin ? "admin" : "moderator") + " role for /" + name + "."; return false; }
            return true;
        }

        static Level LevelOf(Dictionary<string, object> member)
        {
            if (member == null) return Level.Public;
            try { ulong perms = ulong.Parse((string)member["permissions"]); if ((perms & 0x8) != 0) return Level.Admin; } catch { }
            var roles = ((object[])member["roles"]).Select(x => (string)x).ToList();
            if (roles.Any(r => C.AdminRoleIds.Contains(r))) return Level.Admin;
            if (roles.Any(r => C.ModRoleIds.Contains(r))) return Level.Mod;
            return Level.Public;
        }

        static List<string> MemberRoles(Dictionary<string, object> member)
        {
            try { return ((object[])member["roles"]).Select(x => (string)x).ToList(); } catch { return new List<string>(); }
        }

        static string Who(Dictionary<string, object> member)
        {
            try
            {
                var u = (Dictionary<string, object>)member["user"];
                string n = member.ContainsKey("nick") && member["nick"] != null ? (string)member["nick"] : u.ContainsKey("global_name") && u["global_name"] != null ? (string)u["global_name"] : (string)u["username"];
                return n.Length > 32 ? n.Substring(0, 32) : n;
            }
            catch { return "Discord admin"; }
        }

        static void Interaction(Dictionary<string, object> d)
        {
            int type = Convert.ToInt32(d["type"]);
            string id = (string)d["id"], token = (string)d["token"];
            if (d.ContainsKey("guild_id") && (string)d["guild_id"] != C.GuildId.Trim()) return;
            var data = (Dictionary<string, object>)d["data"];
            var member = d.ContainsKey("member") ? (Dictionary<string, object>)d["member"] : null;
            if (type == 3) { TicketButton(id, token, (string)data["custom_id"], member, d); return; }
            if (type == 5) { TicketForm(id, token, (string)data["custom_id"], data, member); return; }
            string name = (string)data["name"];
            var opts = new Dictionary<string, string>();
            string focused = null, sub = null;
            object[] optList = data.ContainsKey("options") && data["options"] != null ? (object[])data["options"] : new object[0];
            if (optList.Length == 1 && Convert.ToInt32(((Dictionary<string, object>)optList[0])["type"]) == 1)
            {   // subcommand (/member warn ...)
                var so = (Dictionary<string, object>)optList[0];
                sub = (string)so["name"];
                optList = so.ContainsKey("options") && so["options"] != null ? (object[])so["options"] : new object[0];
            }
            foreach (Dictionary<string, object> o in optList)
            {
                opts[(string)o["name"]] = Convert.ToString(o["value"]);
                if (o.ContainsKey("focused") && (bool)o["focused"]) focused = (string)o["name"];
            }

            if (type == 4) { Autocomplete(id, token, name, focused, focused != null && opts.ContainsKey(focused) ? opts[focused] : ""); return; }
            if (type != 2) return;

            Level have = LevelOf(member);
            string why = null;
            if (name == "member")
            {   // moderation of Discord users: uses the same permissions as the game commands of the same name
                if (sub == null || !Allowed(sub, have, MemberRoles(member), out why)) { Reply(id, token, why ?? "Unknown command.", true); return; }
                string mby = Who(member);
                Events.Add("info", "command", "discord: /member " + sub + " " + string.Join(" ", opts.Select(kv => kv.Key + ":" + (kv.Key == "user" ? "<@" + kv.Value + ">" : kv.Value))) + " (by " + mby + ")");
                Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 5 } }, false);
                string mans;
                try { mans = MemberCommand(sub, opts, ResolvedName(data, opts.ContainsKey("user") ? opts["user"] : null), mby, ActorId(member)); }
                catch (Exception e) { mans = "❌ " + e.Message; }
                Http("PATCH", Api + "/webhooks/" + appId + "/" + token + "/messages/@original", new Dictionary<string, object> { { "content", mans }, { "allowed_mentions", new Dictionary<string, object> { { "parse", new string[0] } } } }, false);
                return;
            }
            if (!Allowed(name, have, MemberRoles(member), out why)) { Reply(id, token, why, true); return; }
            string by = Who(member);
            if (name == "reportplayer") { ReportPlayer(id, token, opts, member); return; }
            if (name == "link" || name == "unlink")
            {
                string uid = null, uname = by;
                try { var u = (Dictionary<string, object>)member["user"]; uid = (string)u["id"]; uname = (string)u["username"]; } catch { }
                if (uid == null) return;
                string ans;
                Events.Add("info", "command", "discord: /" + name + " " + string.Join(" ", opts.Select(kv => kv.Key + ":" + kv.Value)) + " (by " + by + ")");
                if (name == "link") ans = opts.ContainsKey("code") && !string.IsNullOrWhiteSpace(opts["code"]) ? Links.RequestCode(opts["code"], uid, uname)
                                                                                                         : Links.Request(opts.ContainsKey("player") ? opts["player"] : "", uid, uname);
                // only admins remove links (a player can't unlink themselves, so a link can't be dropped to dodge a ban)
                else if (have < Level.Admin) ans = "⛔ Only admins can remove a Discord link. Linked to the wrong rider? Ask an admin.";
                else if (!opts.ContainsKey("player") || string.IsNullOrWhiteSpace(opts["player"])) ans = "Tell me which player to unlink: their in-game name, race number or GUID.";
                else { OnlinePlayer o2; string e2; var r2 = Resolve(opts["player"], out o2, out e2); ans = r2 == null ? e2 : Links.Unlink(r2, by) == "ok" ? "✅ Unlinked **" + Esc(r2.Names.LastOrDefault()) + "**." : "That player isn't linked."; }
                Reply(id, token, ans, true);
                return;
            }
            Events.Add("info", "command", "discord: /" + name + " " + string.Join(" ", opts.Select(kv => kv.Key + ":" + kv.Value)) + " (by " + by + ")");

            // slow commands: acknowledge first, answer when done
            bool slow = name == "warn" || name == "kick" || name == "tempban" || name == "ban" || name == "restart";
            if (slow) Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 5 } }, false);
            object answer;
            try { answer = Run(name, opts, by, have); }
            catch (Exception e) { answer = "❌ " + e.Message; }
            var payload = answer as Dictionary<string, object> ?? new Dictionary<string, object> { { "content", (string)answer } };
            payload["allowed_mentions"] = new Dictionary<string, object> { { "parse", new string[0] } };
            var sent = slow ? Http("PATCH", Api + "/webhooks/" + appId + "/" + token + "/messages/@original", payload, false)
                            : Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 4 }, { "data", payload } }, false);
            if (sent == null) Events.Add("warn", "discord", "Couldn't send the answer to /" + name + " back to Discord: " + lastHttpError);
        }

        static void Reply(string id, string token, string text, bool ephemeral)
        {
            Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 4 }, { "data", new Dictionary<string, object> { { "content", text }, { "flags", ephemeral ? 64 : 0 } } } }, false);
        }

        static void Autocomplete(string id, string token, string cmd, string option, string typed)
        {
            typed = (typed ?? "").Trim();
            List<KeyValuePair<string, string>> choices;
            {
                var online = ServerLog.OnlineList();
                var list = online.Where(p => typed == "" || p.Name.IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0 || p.Num.ToString() == typed)
                    .Select(p => new KeyValuePair<string, string>("#" + p.Num + " " + p.Name + " (online)", p.Guid)).ToList();
                var hist = ServerLog.HistoryList().Where(r => !online.Any(p => p.Guid == r.Guid) && (cmd != "unban" || r.BanType != null) && (typed == "" || r.Names.Any(n => n.IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0) || r.Guid.StartsWith(typed, StringComparison.OrdinalIgnoreCase)))
                    .Select(r => new KeyValuePair<string, string>(r.Names.LastOrDefault() + (r.BanType != null ? " (banned)" : "") + " · last seen " + Ago(r.LastSeen), r.Guid));
                if (cmd == "unban") list.Clear();
                choices = list.Concat(hist).Take(25).ToList();
            }
            Http("POST", Api + "/interactions/" + id + "/" + token + "/callback", new Dictionary<string, object> { { "type", 8 }, { "data", new Dictionary<string, object> {
                { "choices", choices.Select(c => new Dictionary<string, object> { { "name", c.Key.Length > 100 ? c.Key.Substring(0, 100) : c.Key }, { "value", c.Value.Length > 100 ? c.Value.Substring(0, 100) : c.Value } }).ToArray() } } } }, false);
        }

        // finds a player by GUID, online number/name, or a name from history
        public static PlayerRecord Resolve(string who, out OnlinePlayer online, out string error)
        {
            error = null; online = null;
            who = (who ?? "").Trim();
            var byGuid = ServerLog.GetRecord(who.ToUpper());
            if (byGuid != null) { online = ServerLog.OnlineList().FirstOrDefault(p => p.Guid == byGuid.Guid); return byGuid; }
            string err;
            online = Punish.Find(who, out err);
            if (online != null) return ServerLog.GetRecord(online.Guid);
            var hist = ServerLog.HistoryList();
            var exact = hist.Where(r => r.Names.Any(n => n.Equals(who, StringComparison.OrdinalIgnoreCase))).ToList();
            if (exact.Count == 1) return exact[0];
            var part = hist.Where(r => r.Names.Any(n => n.IndexOf(who, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            if (part.Count == 1) return part[0];
            error = part.Count > 1 ? "\"" + who + "\" matches " + part.Count + " players - pick one from the list or use their GUID." : "No player found for \"" + who + "\".";
            return null;
        }

        static string Ago(long t) { if (t <= 0) return "never"; var s = TimeSpan.FromMilliseconds(U.Now() - t); return s.TotalDays >= 1 ? (int)s.TotalDays + "d ago" : s.TotalHours >= 1 ? (int)s.TotalHours + "h ago" : (int)s.TotalMinutes + "m ago"; }
        static string Dur(long sec) { var s = TimeSpan.FromSeconds(sec); return s.TotalDays >= 1 ? (int)s.TotalDays + "d " + s.Hours + "h" : s.TotalHours >= 1 ? (int)s.TotalHours + "h " + s.Minutes + "m" : s.Minutes + "m"; }
        static string Ok(string r, string good) { return r == "ok" || r.StartsWith("ok") ? good : "❌ " + r; }

        static object Run(string name, Dictionary<string, string> o, string by, Level lvl)
        {
            Func<string, string> get = k => o.ContainsKey(k) ? o[k] : null;
            OnlinePlayer on; string err; PlayerRecord rec;
            switch (name)
            {
                case "status":
                    {
                        var online = ServerLog.OnlineList();
                        string max = Stats.IniGet("connection", "maxclient") ?? "?";
                        var f = new List<object>
                        {
                            Field("Server", Server.Running ? "🟢 Online" : "🔴 Offline", true),
                            Field("Players", online.Count + " / " + max, true),
                            Field("Track", ServerLog.CurrentTrack ?? "-", true),
                            Field("Session", string.IsNullOrEmpty(ServerLog.Session) ? "-" : Regex.Replace(ServerLog.Session, @"\s+-\s+\[.*$", ""), true),
                        };
                        if (Server.Running) f.Add(Field("Uptime", Dur((U.Now() - Server.StartedAt) / 1000), true));
                        return Embed("MX Bikes server", null, f, 0x2ECC71);
                    }
                case "players":
                    {
                        var online = ServerLog.OnlineList();
                        if (online.Count == 0) return "Nobody is online right now.";
                        return Embed("Online now (" + online.Count + ")", string.Join("\n", online.Select(p => (p.Num > 0 ? "`#" + p.Num + "` " : "") + "**" + Esc(p.Name) + "**" + (p.Spectator ? " (spectating)" : "") + " · " + Dur((U.Now() - p.Joined) / 1000))), null, 0x3498DB);
                    }
                case "player":
                    {
                        rec = Resolve(get("name"), out on, out err); if (rec == null) return err;
                        return PlayerEmbed(rec, on, lvl >= Level.Mod);
                    }
                case "warn":
                    rec = Resolve(get("player"), out on, out err); if (rec == null) return err;
                    return Ok(Punish.Warn(rec.Guid, on != null ? on.Name : rec.Names.LastOrDefault(), get("reason"), "discord", by), "⚠️ Warned **" + Esc(rec.Names.LastOrDefault()) + "** (" + Punish.ActiveWarnings(ServerLog.GetRecord(rec.Guid)) + "/" + Program.Cfg.WarnLimit + "): " + Esc(get("reason")));
                case "unwarn":
                    rec = Resolve(get("player"), out on, out err); if (rec == null) return err;
                    return Ok(Punish.ClearWarnings(rec.Guid, "Cleared from Discord", by), "✅ Cleared warnings for **" + Esc(rec.Names.LastOrDefault()) + "**");
                case "kick":
                    rec = Resolve(get("player"), out on, out err); if (rec == null) return err;
                    if (on == null) return "**" + Esc(rec.Names.LastOrDefault()) + "** isn't online.";
                    return Ok(Punish.Kick(rec.Guid, on.Name, get("reason"), true, "discord", by), "👢 Kicked **" + Esc(on.Name) + "**: " + Esc(get("reason")));
                case "tempban":
                    {
                        rec = Resolve(get("player"), out on, out err); if (rec == null) return err;
                        long secs = Punish.ParseDuration(get("duration"));
                        if (secs <= 0) return "Give a duration like 30s, 15m, 2h, 7d or 1w.";
                        string r = Punish.Ban(rec.Guid, rec.Names.LastOrDefault(), "ban-temp", secs, get("reason"), true, "discord", by);
                        return Ok(r, "🔨 Temp banned **" + Esc(rec.Names.LastOrDefault()) + "** for " + Punish.FormatSeconds(secs) + " (until " + Punish.ExpiresText("temp", U.Now() + secs * 1000) + "): " + Esc(get("reason")));
                    }
                case "ban":
                    rec = Resolve(get("player"), out on, out err); if (rec == null) return err;
                    return Ok(Punish.Ban(rec.Guid, rec.Names.LastOrDefault(), "ban-perm", 0, get("reason"), true, "discord", by), "🔨 Permanently banned **" + Esc(rec.Names.LastOrDefault()) + "**: " + Esc(get("reason")));
                case "unban":
                    rec = Resolve(get("player"), out on, out err); if (rec == null) return err;
                    if (rec.BanType == null) return "**" + Esc(rec.Names.LastOrDefault()) + "** isn't banned.";
                    return Ok(Punish.Unban(rec.Guid, get("note") ?? "Unbanned from Discord", "discord", by), "✅ Unbanned **" + Esc(rec.Names.LastOrDefault()) + "**");
                case "punishments":
                    {
                        int n = 10; int.TryParse(get("count") ?? "10", out n); n = Math.Max(1, Math.Min(25, n));
                        IEnumerable<Sanction> list = ServerLog.AllSanctions();
                        string title = "Recent punishments";
                        if (get("player") != null) { rec = Resolve(get("player"), out on, out err); if (rec == null) return err; list = list.Where(s => s.Guid == rec.Guid); title = "Punishments · " + rec.Names.LastOrDefault(); }
                        var l = list.Take(n).ToList();
                        if (l.Count == 0) return "Nothing recorded.";
                        return Embed(title, string.Join("\n", l.Select(s => "`" + DateTimeOffset.FromUnixTimeMilliseconds(s.T).ToLocalTime().ToString("MM/dd HH:mm") + "` **" + s.Action + "** " + Esc(s.Name) + (string.IsNullOrEmpty(s.Reason) ? "" : " - " + Esc(s.Reason)) + (s.By != null ? " · by " + Esc(s.By) : ""))), null, 0xE74C3C);
                    }
                case "say":
                    {
                        string m = (get("message") ?? "").Trim();
                        if (m.Length == 0) return "Empty message.";
                        if (m.StartsWith("!") && lvl < Level.Admin) return "Only admins can send ! commands (use /console).";
                        return Ok(Server.SendCommand(m, "discord"), "💬 Sent: " + Esc(m));
                    }
                case "restart":
                    if (get("what") == "server") { ThreadPool.QueueUserWorkItem(delegate { Server.Restart("from Discord by " + by); }); return "🔄 Restarting the server…"; }
                    return Ok(Server.SendCommand("!restart", "discord"), "🔄 Event restarted.");
                case "console":
                    {
                        string cmd = (get("command") ?? "").Trim();
                        string mine = Punish.HandleCommand(cmd);
                        return Ok(mine ?? Server.SendCommand(cmd, "discord"), "⌨️ Sent `" + cmd.Replace("`", "'") + "`");
                    }
            }
            return "Unknown command.";
        }

        // ------------------------------------------------------------ linked accounts: roles, DMs, permissions
        public static bool Connected { get { return connected; } }
        public static string GuildName { get { return guildName; } }
        static string G { get { return (C.GuildId ?? "").Trim(); } }

        /// <summary>True when this player's bans are handled through Discord (refused at the door + role + DM).</summary>
        public static bool LinkedBanApplies(string guid)
        {
            if (!C.Enabled || string.IsNullOrWhiteSpace(C.BotToken) || !C.LinkedBans) return false;
            var r = ServerLog.GetRecord(guid);
            return r != null && !string.IsNullOrEmpty(r.DiscordId);
        }

        public static bool SetRole(string userId, string roleId, bool add)
        {
            if (!Links.Valid(roleId) || string.IsNullOrEmpty(userId) || G.Length == 0) return false;
            var r = Http(add ? "PUT" : "DELETE", Api + "/guilds/" + G + "/members/" + userId + "/roles/" + roleId.Trim(), null, true);
            if (r == null && !(lastHttpError ?? "").StartsWith("404"))
                Events.Add("warn", "discord", "Couldn't " + (add ? "give" : "remove") + " a role (" + lastHttpError + "). The bot needs the Manage Roles permission and its role must be above that role.");
            return r != null;
        }

        /// <summary>A Discord user's display name (null if the bot can't look it up).</summary>
        public static string UserName(string userId)
        {
            if (!Links.Valid(userId) || !C.Enabled || string.IsNullOrWhiteSpace(C.BotToken)) return null;
            var u = Http("GET", Api + "/users/" + userId.Trim(), null, true);
            if (u == null) return null;
            object g; string gn = u.TryGetValue("global_name", out g) && g != null ? Convert.ToString(g) : null;
            string un = u.ContainsKey("username") ? Convert.ToString(u["username"]) : null;
            return !string.IsNullOrEmpty(gn) ? gn + (un != null ? " (@" + un + ")" : "") : un;
        }

        /// <summary>DMs a member an embed. If their DMs are closed, mentions them in the ban-notice channel (if set).</summary>
        public static bool Dm(string userId, string title, string text, int color)
        {
            if (string.IsNullOrEmpty(userId) || !C.Enabled || string.IsNullOrWhiteSpace(C.BotToken)) return false;
            var embed = new Dictionary<string, object> { { "title", title ?? "" }, { "description", text.Length > 4000 ? text.Substring(0, 4000) : text }, { "color", color }, { "footer", new Dictionary<string, object> { { "text", Links.ServerName() } } } };
            var ch = Http("POST", Api + "/users/@me/channels", new Dictionary<string, object> { { "recipient_id", userId } }, true);
            if (ch != null && ch.ContainsKey("id"))
            {
                var sent = Http("POST", Api + "/channels/" + ch["id"] + "/messages", new Dictionary<string, object> { { "embeds", new object[] { embed } } }, true);
                if (sent != null) return true;
            }
            if (Links.Valid(C.BanNoticeChannelId))
            {
                var sent = Http("POST", Api + "/channels/" + C.BanNoticeChannelId.Trim() + "/messages", new Dictionary<string, object> {
                    { "content", "<@" + userId + ">" }, { "embeds", new object[] { embed } }, { "allowed_mentions", new Dictionary<string, object> { { "users", new[] { userId } } } } }, true);
                if (sent != null) return true;
            }
            Events.Add("warn", "discord", "Couldn't DM a linked player (their DMs may be closed): " + lastHttpError);
            return false;
        }

        class Access { public Level Level; public List<string> Roles; public long At; public bool Member = true; }
        static readonly Dictionary<string, Access> access = new Dictionary<string, Access>();
        static Dictionary<string, ulong> rolePerms; static string ownerId; static long rolesAt;

        /// <summary>A linked member's level and roles in your Discord server (cached for a minute).</summary>
        public static bool MemberAccess(string userId, out Level level, out List<string> roles)
        {
            level = Level.Public; roles = new List<string>();
            if (G.Length == 0 || !C.Enabled) return false;
            lock (access) { Access a; if (access.TryGetValue(userId, out a) && U.Now() - a.At < 60000) { level = a.Level; roles = a.Roles; return true; } }
            if (rolePerms == null || U.Now() - rolesAt > 300000)
            {
                var g = Http("GET", Api + "/guilds/" + G, null, true);
                if (g == null) return false;
                ownerId = g.ContainsKey("owner_id") ? (string)g["owner_id"] : null;
                var rp = new Dictionary<string, ulong>();
                if (g.ContainsKey("roles") && g["roles"] is object[])
                    foreach (Dictionary<string, object> r in (object[])g["roles"]) { ulong v; ulong.TryParse(Convert.ToString(r["permissions"]), out v); rp[(string)r["id"]] = v; }
                rolePerms = rp; rolesAt = U.Now();
            }
            var m = Http("GET", Api + "/guilds/" + G + "/members/" + userId, null, true);
            if (m == null)
            {
                if ((lastHttpError ?? "").StartsWith("404")) { level = Level.Public; lock (access) access[userId] = new Access { Level = level, Roles = roles, At = U.Now(), Member = false }; return true; }
                return false;
            }
            roles = MemberRoles(m);
            ulong perms; rolePerms.TryGetValue(G, out perms);   // @everyone
            foreach (var r in roles) { ulong v; if (rolePerms.TryGetValue(r, out v)) perms |= v; }
            if (userId == ownerId || (perms & 0x8) != 0 || roles.Any(r => C.AdminRoleIds.Contains(r))) level = Level.Admin;
            else if (roles.Any(r => C.ModRoleIds.Contains(r))) level = Level.Mod;
            lock (access) access[userId] = new Access { Level = level, Roles = roles, At = U.Now() };
            return true;
        }

        /// <summary>Is this user in your Discord server? null = couldn't check (bot offline).</summary>
        public static bool? InGuild(string userId)
        {
            if (!Links.Valid(userId) || !connected) return null;
            Level l; List<string> r;
            if (!MemberAccess(userId, out l, out r)) return null;
            lock (access) { Access a; return access.TryGetValue(userId, out a) ? a.Member : (bool?)null; }
        }
        static void Forget(string userId) { lock (access) access.Remove(userId); }

        /// <summary>Called for every recorded warning / kick / ban / unban: tells linked players on Discord.</summary>
        public static void OnSanction(Sanction s)
        {
            if (s == null || s.Guid == null || !C.Enabled || string.IsNullOrWhiteSpace(C.BotToken)) return;
            var r = ServerLog.GetRecord(s.Guid);
            if (r == null || string.IsNullOrEmpty(r.DiscordId)) return;
            string uid = r.DiscordId;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var T = C.Texts ?? new BotTexts();
                    string banType = s.Action.StartsWith("ban-") ? s.Action.Substring(4) : null;
                    var v = new Dictionary<string, string> {
                        { "name", s.Name ?? r.Names.LastOrDefault() }, { "admin", string.IsNullOrEmpty(s.By) ? "an admin" : s.By }, { "reason", string.IsNullOrEmpty(s.Reason) ? "no reason given" : s.Reason },
                        { "type", banType != null ? Punish.TypeText(banType, s.Seconds) : s.Action }, { "length", banType == "temp" ? Punish.FormatSeconds(s.Seconds) : banType == "perm" ? "permanent" : "until the server restarts" },
                        { "expires", banType != null ? Punish.ExpiresText(banType, s.Until) : "" }, { "count", Punish.ActiveWarnings(r).ToString() }, { "limit", Program.Cfg.WarnLimit.ToString() }, { "discord", r.DiscordName } };
                    if (banType != null)
                    {
                        if (C.LinkedBans) Restrict(uid, "Banned in game: " + (s.Reason ?? ""));
                        if (C.DmPunishments || C.LinkedBans) Dm(uid, Links.Fill(T.BanDmTitle, v), Links.Fill(T.BanDm, v) + AppealHint(), 0xE74C3C);
                    }
                    else if (s.Action == "unban")
                    {
                        ClearDiscordBan(uid);     // one unban lifts both
                        Unrestrict(uid);
                        if (C.DmPunishments || C.LinkedBans) Dm(uid, "✅ Unbanned", Links.Fill(T.UnbanDm, v), 0x2ECC71);
                    }
                    else if (s.Action == "warn" && C.DmPunishments) Dm(uid, "⚠️ Warning", Links.Fill(T.WarnDm, v), 0xF1C40F);
                    else if (s.Action == "kick" && C.DmPunishments) Dm(uid, "👢 Kicked", Links.Fill(T.KickDm, v), 0xE67E22);
                }
                catch (Exception e) { Log.Debug("discord", "linked notice failed: " + e.Message); }
            });
        }

        static bool Show(string vis, bool staff) { return vis == "all" || (vis == "staff" && staff) || (vis == null); }

        static object P(object o, string prop) { var p = o.GetType().GetProperty(prop); return p == null ? null : p.GetValue(o, null); }
        static Dictionary<string, object> Field(string n, string v, bool inline) { return new Dictionary<string, object> { { "name", n }, { "value", string.IsNullOrEmpty(v) ? "-" : (v.Length > 1000 ? v.Substring(0, 1000) + "…" : v) }, { "inline", inline } }; }
        static Dictionary<string, object> Embed(string title, string desc, List<object> fields, int color)
        {
            var e = new Dictionary<string, object> { { "title", title }, { "color", color } };
            if (desc != null) e["description"] = desc.Length > 4000 ? desc.Substring(0, 4000) + "…" : desc;
            if (fields != null) e["fields"] = fields.ToArray();
            return new Dictionary<string, object> { { "embeds", new object[] { e } } };
        }

        static object PlayerEmbed(PlayerRecord r, OnlinePlayer on, bool staff)
        {
            var L = C.Card ?? new CardLayout();
            var f = new List<object>();
            if (Show(L.Status, staff)) f.Add(Field("Status", on != null ? "🟢 Online (#" + on.Num + ", " + Dur((U.Now() - on.Joined) / 1000) + ")" : "Last seen " + Ago(r.LastSeen), true));
            if (Show(L.PlayTime, staff)) f.Add(Field("Play time", Dur(r.TotalSeconds) + " · " + r.Joins + " joins", true));
            if (Show(L.FirstSeen, staff)) f.Add(Field("First seen", DateTimeOffset.FromUnixTimeMilliseconds(r.FirstSeen).ToLocalTime().ToString("MMM d, yyyy"), true));
            if (r.Names.Count > 1 && Show(L.Names, staff)) f.Add(Field("Also known as", Esc(string.Join(", ", r.Names.Take(r.Names.Count - 1))), false));
            if (Show(L.Discord, staff)) f.Add(Field("Discord", string.IsNullOrEmpty(r.DiscordId) ? "not linked" : "<@" + r.DiscordId + ">", true));
            if (Show(L.Guid, staff)) f.Add(Field("GUID", "`" + r.Guid + "`", true));
            if (Show(L.Warnings, staff)) f.Add(Field("Warnings", Punish.ActiveWarnings(r) + " / " + Program.Cfg.WarnLimit, true));
            if (r.BanType != null && Show(L.Ban, staff)) f.Add(Field("Banned", (r.BanType == "temp" ? "Temporary" : r.BanType == "perm" ? "Permanent" : "Until restart") + " by " + Esc(r.BanBy ?? "?") + "\nReason: " + Esc(r.BanReason) + "\nExpires: " + Punish.ExpiresText(r.BanType, r.BanUntil), false));
            if (Show(L.Punishments, staff))
            {
                var recent = r.Sanctions.OrderByDescending(s => s.T).Take(5).ToList();
                if (recent.Count > 0) f.Add(Field("Recent punishments", string.Join("\n", recent.Select(s => "`" + DateTimeOffset.FromUnixTimeMilliseconds(s.T).ToLocalTime().ToString("MM/dd") + "` " + s.Action + (string.IsNullOrEmpty(s.Reason) ? "" : " - " + Esc(s.Reason)))), false));
            }
            return Embed(r.Names.LastOrDefault(), null, f, on != null ? 0x2ECC71 : 0x95A5A6);
        }
    }
}
