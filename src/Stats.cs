// Reads values from the game's server.ini. (Race stats / lap times were removed: the game's results export
// isn't reliable on a dedicated server.)
using System;
using System.IO;
using System.Text.RegularExpressions;

namespace MxbManager
{
    public static class Stats
    {
        public static string IniGet(string section, string key)
        {
            string p = Path.Combine(Program.Cfg.ServerDir, "server.ini");
            if (!File.Exists(p)) return null;
            string cur = null;
            foreach (var raw in File.ReadAllLines(p))
            {
                string l = raw.Trim();
                var m = Regex.Match(l, @"^\[(.+)\]$");
                if (m.Success) { cur = m.Groups[1].Value.Trim().ToLower(); continue; }
                if (cur != section) continue;
                var kv = Regex.Match(l, @"^([^=;]+?)\s*=\s*(.*)$");
                if (kv.Success && kv.Groups[1].Value.Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return kv.Groups[2].Value.Trim();
            }
            return null;
        }
    }
}