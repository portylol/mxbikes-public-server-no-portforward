// Talking to the MXB In-game Plugin of players who join this server.
//
// When a player with the plugin joins a server, the plugin sends one small UDP packet to the same address the game is
// connected to (the playit address, or the public port). The relay sees it before the game would, answers it, and never
// passes it on. Nothing else is needed: no extra port or tunnel.
//
//   query  (plugin → relay):  "MXBQ1\n" then key=value lines: guid, name, ver
//   answer (relay → plugin):  "MXBA1\n" then key=value lines:
//       server=<name>  manager=<version>  message=<pop-up text>
//       force.<setting>=on|off   for each player setting this server forces (Settings → Player Settings on Your Server)
//
// The plugin applies forced settings while the player is on this server and shows a pop-up listing them.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MxbManager
{
    public static class PluginTalk
    {
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("MXBQ1\n");
        static readonly Dictionary<string, long> lastFrom = new Dictionary<string, long>();
        static readonly Dictionary<string, long> logged = new Dictionary<string, long>();
        static long windowStart; static int windowCount;
        public static long Answered;

        public static bool IsQuery(byte[] buf, int n)
        {
            if (n < Magic.Length || n > 1024) return false;
            for (int i = 0; i < Magic.Length; i++) if (buf[i] != Magic[i]) return false;
            return true;
        }

        /// <summary>The forced settings as the plugin names them: key → "on"/"off".</summary>
        public static Dictionary<string, string> Forced()
        {
            var p = Program.Cfg.Plugin ?? new PluginConfig();
            var d = new Dictionary<string, string>();
            Action<string, string> add = (k, v) => { v = (v ?? "").Trim().ToLower(); if (v == "on" || v == "off") d[k] = v; };
            add("notices", p.ForceNotices);
            add("playit_from_list", p.ForcePlayitFromList);
            return d;
        }

        static string One(string s, int max) { s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim(); return s.Length > max ? s.Substring(0, max) : s; }

        public static byte[] Answer()
        {
            var p = Program.Cfg.Plugin ?? new PluginConfig();
            var sb = new StringBuilder("MXBA1\n");
            sb.Append("server=").Append(One(Program.Cfg.JoinName, 100)).Append('\n');
            sb.Append("manager=").Append(Program.Version).Append('\n');
            if (!string.IsNullOrWhiteSpace(p.ForceMessage)) sb.Append("message=").Append(One(p.ForceMessage, 200)).Append('\n');
            foreach (var kv in Forced()) sb.Append("force.").Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        /// <summary>Called by the relay for a query packet. Rate limited per sender and overall.</summary>
        public static void Handle(Socket s, byte[] buf, int n, EndPoint from, string key)
        {
            long now = U.Now();
            lock (lastFrom)
            {
                if (now - windowStart > 1000) { windowStart = now; windowCount = 0; }
                if (++windowCount > 50) return;
                long t; if (lastFrom.TryGetValue(key, out t) && now - t < 300) return;
                lastFrom[key] = now;
                if (lastFrom.Count > 2000) lastFrom.Clear();
            }
            var q = new Dictionary<string, string>();
            foreach (var line in Encoding.UTF8.GetString(buf, Magic.Length, n - Magic.Length).Split('\n'))
            {
                int i = line.IndexOf('=');
                if (i > 0) q[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
            }
            try { s.SendTo(Answer(), from); Answered++; }
            catch (Exception e) { Log.Debug("plugin", "Couldn't answer the plugin at " + key + ": " + e.Message); return; }
            string guid = q.ContainsKey("guid") ? One(q["guid"], 40) : "", name = q.ContainsKey("name") ? One(q["name"], 60) : "?", ver = q.ContainsKey("ver") ? One(q["ver"], 20) : "?";
            lock (logged)
            {
                long t; string lk = guid.Length > 0 ? guid : key;
                if (logged.TryGetValue(lk, out t) && now - t < 600000) return;
                logged[lk] = now;
            }
            var f = Forced();
            Events.Add("info", "plugin", name + (guid.Length > 0 ? " (GUID " + guid + ")" : "") + " joined with the MXB In-game Plugin " + ver +
                (f.Count > 0 ? " - sent your forced settings: " + string.Join(", ", f.Select(kv => kv.Key + " " + kv.Value)) : ""));
        }
    }
}
