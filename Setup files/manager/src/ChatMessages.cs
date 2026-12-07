// Timed chat messages (Settings → Chat Messages): every few minutes the manager sends one of your messages to game chat,
// e.g. rules, your Discord invite or tips. Random or in order, and optionally only while someone is on the server.
using System;
using System.Collections.Generic;
using System.Linq;

namespace MxbManager
{
    public static class ChatMessages
    {
        static long last;
        static int lastIdx = -1;
        static readonly Random rnd = new Random();
        static readonly object lk = new object();

        static List<string> List()
        {
            return (Program.Cfg.ChatMessages ?? new List<string>()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
        }

        /// <summary>Called every second.</summary>
        public static void Tick()
        {
            var c = Program.Cfg;
            lock (lk)
            {
                var list = List();
                // nothing to send right now: restart the wait, so the first message comes a full interval after it can
                if (!c.ChatMessagesOn || list.Count == 0 || !Server.Running || (c.ChatMessagesNeedPlayers && ServerLog.OnlineList().Count == 0)) { last = U.Now(); return; }
                long every = Math.Max(1, Math.Min(1440, c.ChatMessageMinutes)) * 60000L;
                if (last == 0) last = U.Now();
                if (U.Now() - last < every) return;
                last = U.Now();
                SendNext(list, "timed");
            }
        }

        /// <summary>"Send one now" in the manager. Returns "ok" or why not.</summary>
        public static string SendNow()
        {
            lock (lk)
            {
                var list = List();
                if (list.Count == 0) return "Add at least one message first (and save).";
                if (!Server.Running) return "The server isn't running.";
                last = U.Now();
                return SendNext(list, "sent now");
            }
        }

        static string SendNext(List<string> list, string how)
        {
            int i;
            if (Program.Cfg.ChatMessagesRandom && list.Count > 1) { do i = rnd.Next(list.Count); while (i == lastIdx); }
            else i = (lastIdx + 1) % list.Count;
            lastIdx = i;
            var lines = Fill(list[i]).Split('|').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            var skipped = lines.Where(x => x.StartsWith("!")).ToList();
            foreach (var l in lines.Where(x => !x.StartsWith("!"))) Server.SendCommand(l, "chat-messages");
            if (skipped.Count > 0) Events.Add("warn", "manager", "Chat message line skipped: lines starting with ! are server commands, not chat (\"" + skipped[0] + "\")");
            Events.Add("info", "manager", "Chat message (" + how + "): " + string.Join(" | ", lines.Where(x => !x.StartsWith("!"))));
            return "ok";
        }

        /// <summary>{players} {track} {server} {time}</summary>
        public static string Fill(string t)
        {
            int n = ServerLog.OnlineList().Count;
            return (t ?? "")
                .Replace("{players}", n.ToString())
                .Replace("{track}", ServerLog.CurrentTrack ?? "")
                .Replace("{server}", Program.Cfg.JoinName ?? "")
                .Replace("{time}", DateTime.Now.ToString("HH:mm"));
        }
    }
}
