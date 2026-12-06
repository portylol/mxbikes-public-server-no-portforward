// Race statistics: imports the game's results export (server.ini [results] export=xml) and keeps
// per-player lap times, bikes, finishing positions and wins in stats.json.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;

namespace MxbManager
{
    public class RaceEntry
    {
        public long T; public string Track; public string Session; public string File;
        public int Pos; public int Num; public string Name; public string Guid; public string Bike;
        public long BestLapMs; public int Laps; public long TotalMs; public string Gap; public string Status;
        public int Entrants;
    }

    public class StatsDb
    {
        public List<string> Imported = new List<string>();       // "file|lastWriteTicks"
        public List<RaceEntry> Entries = new List<RaceEntry>();
    }

    public static class Stats
    {
        static readonly object lk = new object();
        static StatsDb db = new StatsDb();
        static string path;
        static long lastScan;
        public static string LastError;
        public static event Action<string, string, List<RaceEntry>> Imported;   // track, session, entries (Discord)

        public static void Init(string managerDir)
        {
            path = Path.Combine(managerDir, "stats.json");
            try { if (System.IO.File.Exists(path)) db = U.Json().Deserialize<StatsDb>(System.IO.File.ReadAllText(path)) ?? new StatsDb(); } catch (Exception e) { Events.Add("error", "races", "stats.json could not be read: " + e.Message); }
            if (db.Imported == null) db.Imported = new List<string>();
            if (db.Entries == null) db.Entries = new List<RaceEntry>();
        }

        static void Save()
        {
            try { lock (lk) System.IO.File.WriteAllText(path, U.ToJson(db)); } catch (Exception e) { Events.Add("error", "races", "stats.json could not be saved: " + e.Message); }
        }

        public static string Clear()
        {
            lock (lk) { db.Entries.Clear(); }   // keep the "imported" list so old files aren't imported again
            Save();
            return "ok";
        }

        // ---------------------------------------------------------------- server.ini
        public static string IniGet(string section, string key)
        {
            string p = Path.Combine(Program.Cfg.ServerDir, "server.ini");
            if (!System.IO.File.Exists(p)) return null;
            string cur = null;
            foreach (var raw in System.IO.File.ReadAllLines(p))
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

        public static string ResultsDir()
        {
            string d = IniGet("results", "directory");
            if (string.IsNullOrWhiteSpace(d)) d = "results";
            return Path.IsPathRooted(d) ? d : Path.Combine(Program.Cfg.ServerDir, d);
        }

        // Makes sure the game writes XML results after every session. Returns a message if server.ini was changed.
        public static string EnsureExport()
        {
            if (!Program.Cfg.TrackRaceStats) return null;
            string exp = (IniGet("results", "export") ?? "").ToLower();
            bool changed = false;
            if (exp == "") changed |= GameFiles.EnsureIniKey("results", "export", "xml");
            else if (exp == "html") { SetIni("results", "export", "both"); changed = true; }
            changed |= GameFiles.EnsureIniKey("results", "incremental", "1");
            return changed ? "Turned on the game's results export in server.ini so lap times and race results can be tracked. It takes effect the next time the server starts." : null;
        }

        static void SetIni(string section, string key, string value)
        {
            string p = Path.Combine(Program.Cfg.ServerDir, "server.ini");
            var lines = System.IO.File.ReadAllLines(p).ToList();
            string cur = null;
            for (int i = 0; i < lines.Count; i++)
            {
                var m = Regex.Match(lines[i].Trim(), @"^\[(.+)\]$");
                if (m.Success) { cur = m.Groups[1].Value.Trim().ToLower(); continue; }
                if (cur == section && Regex.IsMatch(lines[i], @"^\s*" + Regex.Escape(key) + @"\s*=", RegexOptions.IgnoreCase)) lines[i] = key + "=" + value;
            }
            GameFiles.WriteWithBackup(p, string.Join("\n", lines) + "\n");
        }

        // ---------------------------------------------------------------- import
        public static void Tick(bool force)
        {
            if (!Program.Cfg.TrackRaceStats) return;
            if (!force && U.Now() - lastScan < 15000) return;
            lastScan = U.Now();
            string dir = ResultsDir();
            if (!Directory.Exists(dir)) return;
            var files = Directory.GetFiles(dir, "*.xml", SearchOption.AllDirectories).Select(f => new FileInfo(f)).OrderBy(f => f.LastWriteTimeUtc).ToList();
            foreach (var f in files)
            {
                string key = f.FullName.Substring(dir.Length).TrimStart('\\') + "|" + f.LastWriteTimeUtc.Ticks;
                lock (lk) if (db.Imported.Contains(key)) continue;
                if ((DateTime.UtcNow - f.LastWriteTimeUtc).TotalSeconds < 3) continue;   // still being written
                try { Import(f); }
                catch (Exception e) { LastError = f.Name + ": " + e.Message; Events.Add("warn", "races", "Couldn't read results file " + f.Name + ": " + e.Message); }
                lock (lk) db.Imported.Add(key);
                Save();
            }
        }

        class Ctx { public string Track; public string Session; public long T; }

        static void Import(FileInfo f)
        {
            var doc = new XmlDocument();
            doc.XmlResolver = null;
            using (var rd = XmlReader.Create(f.FullName, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }))
                doc.Load(rd);
            var rows = new List<KeyValuePair<Ctx, XmlElement>>();
            var root = new Ctx { T = new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds() };
            Walk(doc.DocumentElement, root, rows);
            if (rows.Count == 0) { Events.Add("warn", "races", "Results file " + f.Name + " has no rider rows the manager understands - lap times from it weren't recorded."); return; }

            var entries = new List<RaceEntry>();
            foreach (var kv in rows)
            {
                var d = Fields(kv.Value);
                var e = new RaceEntry
                {
                    T = kv.Key.T, File = f.Name,
                    Track = kv.Key.Track ?? ServerLog.CurrentTrack ?? Path.GetFileNameWithoutExtension(f.Name),
                    Session = kv.Key.Session ?? GuessSession(f.Name),
                    Name = Pick(d, "name", "rider", "ridername", "driver", "player", "nick"),
                    Guid = Pick(d, "guid", "id", "uid", "playerid"),
                    Bike = Pick(d, "bike", "bikename", "model", "vehicle", "category"),
                    Pos = ToInt(Pick(d, "pos", "position", "place", "rank", "classification")),
                    Num = ToInt(Pick(d, "num", "number", "racenumber", "race_number", "bib")),
                    Laps = ToInt(Pick(d, "laps", "lapcount", "numlaps", "completedlaps")),
                    BestLapMs = ParseTime(Pick(d, "bestlap", "best", "best_lap", "fastestlap", "bestlaptime", "besttime")),
                    TotalMs = ParseTime(Pick(d, "time", "totaltime", "racetime", "total")),
                    Gap = Pick(d, "gap", "diff", "interval"),
                    Status = Pick(d, "status", "state", "result")
                };
                if (string.IsNullOrWhiteSpace(e.Name)) continue;
                if (e.Guid != null && !Regex.IsMatch(e.Guid, "^[0-9A-Fa-f]{10,}$")) e.Guid = null;
                if (e.Guid == null) e.Guid = GuidForName(e.Name);
                if (e.Guid != null) e.Guid = e.Guid.ToUpper();
                // laps listed one by one
                var lapTimes = kv.Value.ChildNodes.OfType<XmlElement>().Where(x => Regex.IsMatch(x.Name, "lap", RegexOptions.IgnoreCase))
                    .Select(x => ParseTime(Pick(Fields(x), "time", "laptime", "value") ?? x.InnerText)).Where(t => t > 0).ToList();
                if (lapTimes.Count > 0) { if (e.BestLapMs <= 0) e.BestLapMs = lapTimes.Min(); if (e.Laps <= 0) e.Laps = lapTimes.Count; }
                entries.Add(e);
            }
            // one file can hold several sessions; number positions inside each if the file didn't
            foreach (var g in entries.GroupBy(x => x.Track + "|" + x.Session))
            {
                var list = g.ToList();
                foreach (var x in list) x.Entrants = list.Count;
                if (list.All(x => x.Pos <= 0))
                {
                    var ordered = IsRace(g.First().Session)
                        ? list.OrderByDescending(x => x.Laps).ThenBy(x => x.TotalMs > 0 ? x.TotalMs : long.MaxValue).ToList()
                        : list.OrderBy(x => x.BestLapMs > 0 ? x.BestLapMs : long.MaxValue).ToList();
                    for (int i = 0; i < ordered.Count; i++) ordered[i].Pos = i + 1;
                }
            }
            lock (lk) db.Entries.AddRange(entries);
            Log.Write("races", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " IMPORTED " + f.Name + ": " + entries.Count + " entries");
            foreach (var g in entries.GroupBy(x => x.Track + "|" + x.Session))
            {
                var list = g.OrderBy(x => x.Pos).ToList();
                var top = list.First();
                Events.Add("info", "races", g.First().Session + " at " + g.First().Track + ": " + string.Join(", ", list.Take(3).Select(x => x.Pos + ". " + x.Name + (x.BestLapMs > 0 ? " (" + FmtTime(x.BestLapMs) + ")" : ""))));
                var h = Imported; if (h != null) try { h(g.First().Track, g.First().Session, list); } catch { }
            }
        }

        static void Walk(XmlElement el, Ctx ctx, List<KeyValuePair<Ctx, XmlElement>> rows)
        {
            var d = Fields(el);
            var here = new Ctx { Track = ctx.Track, Session = ctx.Session, T = ctx.T };
            string tr = Pick(d, "track", "trackname", "venue", "circuit");
            if (tr != null) here.Track = tr;
            string tag = el.Name;
            if (Regex.IsMatch(tag, "^(race|race\\d|practice|qualify|qualifying|warmup|session|prequalify|pre-qualify|quickrace)", RegexOptions.IgnoreCase))
                here.Session = Pick(d, "name", "type", "session") ?? tag;
            string ses = Pick(d, "session", "sessiontype");
            if (ses != null) here.Session = ses;
            string date = Pick(d, "date", "datetime", "time_stamp", "timestamp");
            DateTime dt;
            if (date != null && DateTime.TryParse(date, out dt)) here.T = new DateTimeOffset(dt).ToUnixTimeMilliseconds();

            bool isRow = Pick(d, "name", "rider", "ridername", "driver", "player", "nick") != null
                && (Pick(d, "pos", "position", "place", "rank", "bestlap", "best", "best_lap", "fastestlap", "guid", "laps", "bike") != null)
                && !Regex.IsMatch(tag, "^(race\\d*|practice|qualify|qualifying|warmup|session|event|header|track)$", RegexOptions.IgnoreCase);
            if (isRow) { rows.Add(new KeyValuePair<Ctx, XmlElement>(here, el)); return; }
            foreach (var c in el.ChildNodes.OfType<XmlElement>()) Walk(c, here, rows);
        }

        // attributes + leaf child elements, keys lower-case without spaces/underscores
        static Dictionary<string, string> Fields(XmlElement el)
        {
            var d = new Dictionary<string, string>();
            foreach (XmlAttribute a in el.Attributes) d[Key(a.Name)] = a.Value.Trim();
            foreach (var c in el.ChildNodes.OfType<XmlElement>())
                if (!c.ChildNodes.OfType<XmlElement>().Any() && !d.ContainsKey(Key(c.Name))) d[Key(c.Name)] = c.InnerText.Trim();
            return d;
        }
        static string Key(string s) { return s.ToLower().Replace("_", "").Replace("-", "").Replace(" ", ""); }
        static string Pick(Dictionary<string, string> d, params string[] keys)
        {
            foreach (var k in keys) { string v; if (d.TryGetValue(Key(k), out v) && !string.IsNullOrWhiteSpace(v)) return v; }
            return null;
        }
        static int ToInt(string s) { int n; return s != null && int.TryParse(Regex.Match(s, @"-?\d+").Value, out n) ? n : 0; }

        public static long ParseTime(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0;
            s = s.Trim().Replace("'", ":").Replace(",", ".");
            var m = Regex.Match(s, @"^(?:(\d+):)?(?:(\d+):)?(\d+)(?:\.(\d{1,3}))?$");
            if (!m.Success) return 0;
            if (!m.Groups[1].Success && !m.Groups[4].Success)
            {
                long n = long.Parse(m.Groups[3].Value);
                return n >= 10000 ? n : n * 1000;   // plain ms or plain seconds
            }
            long h = 0, mi = 0, sec = long.Parse(m.Groups[3].Value);
            if (m.Groups[2].Success) { h = long.Parse(m.Groups[1].Value); mi = long.Parse(m.Groups[2].Value); }
            else if (m.Groups[1].Success) mi = long.Parse(m.Groups[1].Value);
            long ms = m.Groups[4].Success ? long.Parse(m.Groups[4].Value.PadRight(3, '0')) : 0;
            return ((h * 60 + mi) * 60 + sec) * 1000 + ms;
        }
        public static string FmtTime(long ms)
        {
            if (ms <= 0) return "-";
            var t = TimeSpan.FromMilliseconds(ms);
            return (t.Hours > 0 ? t.Hours + ":" + t.Minutes.ToString("00") : t.Minutes.ToString()) + ":" + t.Seconds.ToString("00") + "." + t.Milliseconds.ToString("000");
        }
        static string GuessSession(string file)
        {
            var m = Regex.Match(file, "(race ?\\d|race|practice|pre-?qualify|qualify|warmup)", RegexOptions.IgnoreCase);
            return m.Success ? m.Value : "Session";
        }
        public static bool IsRace(string session) { return session != null && Regex.IsMatch(session, "race", RegexOptions.IgnoreCase); }
        static string GuidForName(string name)
        {
            var r = ServerLog.HistoryList().FirstOrDefault(x => x.Names.LastOrDefault() == name) ?? ServerLog.HistoryList().FirstOrDefault(x => x.Names.Contains(name));
            return r != null ? r.Guid : null;
        }

        // ---------------------------------------------------------------- queries
        public static List<RaceEntry> For(string guid, IEnumerable<string> names)
        {
            var ns = new HashSet<string>(names ?? new string[0]);
            lock (lk) return db.Entries.Where(e => (guid != null && guid.Equals(e.Guid, StringComparison.OrdinalIgnoreCase)) || (e.Guid == null && ns.Contains(e.Name))).OrderByDescending(e => e.T).ToList();
        }

        public static object PlayerStats(PlayerRecord r)
        {
            var all = For(r.Guid, r.Names);
            var races = all.Where(e => IsRace(e.Session)).ToList();
            var fin = races.Where(e => e.Pos > 0).ToList();
            return new
            {
                sessions = all.Count,
                races = races.Count,
                wins = fin.Count(e => e.Pos == 1),
                podiums = fin.Count(e => e.Pos <= 3),
                bestFinish = fin.Count > 0 ? fin.Min(e => e.Pos) : 0,
                avgFinish = fin.Count > 0 ? Math.Round(fin.Average(e => e.Pos), 1) : 0,
                totalLaps = all.Sum(e => e.Laps),
                bestLaps = all.Where(e => e.BestLapMs > 0).GroupBy(e => e.Track).Select(g => { var b = g.OrderBy(e => e.BestLapMs).First(); return new { track = g.Key, ms = b.BestLapMs, time = FmtTime(b.BestLapMs), bike = b.Bike, session = b.Session, t = b.T, rank = TrackRank(g.Key, r.Guid, b.BestLapMs) }; }).OrderBy(x => x.track).ToList(),
                bikes = all.Where(e => !string.IsNullOrEmpty(e.Bike)).GroupBy(e => e.Bike).Select(g => new { bike = g.Key, sessions = g.Count(), races = g.Count(e => IsRace(e.Session)), wins = g.Count(e => IsRace(e.Session) && e.Pos == 1), best = g.Where(e => e.BestLapMs > 0).Select(e => (long?)e.BestLapMs).Min() }).OrderByDescending(x => x.sessions).ToList(),
                tracks = all.GroupBy(e => e.Track).Select(g => new { track = g.Key, sessions = g.Count(), races = g.Count(e => IsRace(e.Session)), wins = g.Count(e => IsRace(e.Session) && e.Pos == 1) }).OrderByDescending(x => x.sessions).ToList(),
                results = all.Take(300).ToList()
            };
        }

        static int TrackRank(string track, string guid, long ms)
        {
            lock (lk)
            {
                var best = db.Entries.Where(e => e.Track == track && e.BestLapMs > 0).GroupBy(e => e.Guid ?? ("name:" + e.Name)).Select(g => g.Min(e => e.BestLapMs)).OrderBy(x => x).ToList();
                return best.IndexOf(ms) + 1;
            }
        }

        public static object Leaderboards(string track, int top)
        {
            lock (lk)
            {
                return db.Entries.Where(e => e.BestLapMs > 0 && (track == null || e.Track.IndexOf(track, StringComparison.OrdinalIgnoreCase) >= 0)).GroupBy(e => e.Track).OrderBy(g => g.Key).Select(g => new
                {
                    track = g.Key,
                    laps = g.GroupBy(e => e.Guid ?? ("name:" + e.Name)).Select(p => p.OrderBy(e => e.BestLapMs).First()).OrderBy(e => e.BestLapMs).Take(top)
                        .Select(e => new { name = e.Name, guid = e.Guid, ms = e.BestLapMs, time = FmtTime(e.BestLapMs), bike = e.Bike, t = e.T }).ToList()
                }).ToList();
            }
        }

        public static object Sessions(int max)
        {
            lock (lk)
            {
                return db.Entries.GroupBy(e => e.File + "|" + e.Track + "|" + e.Session).Select(g => new
                {
                    t = g.Max(e => e.T), track = g.First().Track, session = g.First().Session, file = g.First().File,
                    entries = g.OrderBy(e => e.Pos).Select(e => new { pos = e.Pos, name = e.Name, guid = e.Guid, bike = e.Bike, best = FmtTime(e.BestLapMs), bestMs = e.BestLapMs, laps = e.Laps, total = FmtTime(e.TotalMs), gap = e.Gap, status = e.Status }).ToList()
                }).OrderByDescending(x => x.t).Take(max).ToList();
            }
        }

        public static object Summary()
        {
            lock (lk) return new { entries = db.Entries.Count, files = db.Imported.Count, dir = ResultsDir(), export = IniGet("results", "export") ?? "", lastError = LastError, enabled = Program.Cfg.TrackRaceStats };
        }
    }
}
