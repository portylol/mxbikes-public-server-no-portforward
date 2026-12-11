// The control panel's own app window (WebView2, the Edge engine built into Windows 10/11), the tray icon,
// the "run the manager console in the background" option, the about links and the GitHub update check.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MxbManager
{
    public static class AppInfo
    {
        public const string Author = "Aidyn";
        public const string GitHubRepo = "portylol/mxbikes-server-no-portforward";
        public const string GitHub = "https://github.com/" + GitHubRepo;
        public const string Releases = GitHub + "/releases";
        public const string Discord = "https://discord.gg/vu7sV8kNUc";
        public const string Email = "hvhh121411@gmail.com";

        public static object About()
        {
            return new { version = Program.Version, author = Author, github = GitHub, releases = Releases, discord = Discord, email = Email, appWindow = AppWindow.Available };
        }
    }

    public static class Updates
    {
        static object last; static long lastAt;
        static string zipUrl, zipVer, sumsUrl;
        static volatile string state = "idle", detail = "";
        static volatile int percent;

        public static object Status() { return new { state, detail, percent }; }

        /// <summary>One-click upgrade (only when you click Update now): downloads the latest release zip, checks it against
        /// the release's SHA256SUMS.txt (and, once releases are code-signed, that the new manager is signed by the same publisher),
        /// then quits while the new version copies itself over this folder and starts. No setup wizard, no scripts.
        /// Personal files (config, players, members, stats, logs, backups) are never touched.</summary>
        public static object Install()
        {
            if (state == "downloading" || state == "installing") return new { ok = true, already = true };
            Check(true);
            if (zipUrl == null) return new { ok = false, error = "There's no newer version with a download to install." };
            if (Compare(zipVer, Program.Version) <= 0) return new { ok = false, error = "You already have the latest version." };
            string url = zipUrl, ver = zipVer, sums = sumsUrl;
            state = "downloading"; detail = "Downloading version " + ver + " …"; percent = 0;
            new Thread(() =>
            {
                try { Run(url, ver, sums); }
                catch (Exception e)
                {
                    state = "failed"; detail = "Update failed: " + e.Message;
                    Events.Add("error", "manager", "Update to " + ver + " failed: " + e.Message);
                }
            }) { IsBackground = true }.Start();
            return new { ok = true, version = ver };
        }

        static readonly string[] Keep = { "config.json", "config.json.bak", "players.json", "members.json", "stats.json" };

        static string Fetch(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "MXB-Server-Manager/" + Program.Version; req.Timeout = 20000;
            using (var resp = req.GetResponse()) using (var sr = new StreamReader(resp.GetResponseStream())) return sr.ReadToEnd();
        }

        static void Run(string url, string ver, string sums)
        {
            string here = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string work = Path.Combine(Path.GetTempPath(), "MxbManagerUpdate");
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
            Directory.CreateDirectory(work);
            string zip = Path.Combine(work, "update.zip"), unz = Path.Combine(work, "files");
            if (sums == null) throw new Exception("this release has no SHA256SUMS.txt, so the download can't be checked. Download it from GitHub and run its Setup.exe instead");

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "MXB-Server-Manager/" + Program.Version; req.Timeout = 30000;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var src = resp.GetResponseStream())
            using (var dst = File.Create(zip))
            {
                long total = resp.ContentLength, got = 0; var buf = new byte[65536]; int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, n); got += n;
                    if (total > 0) percent = (int)(got * 100 / total);
                }
            }

            state = "installing"; detail = "Checking the download …"; percent = 100;
            string name = Uri.UnescapeDataString(Path.GetFileName(new Uri(url).LocalPath));
            string want = MxbShared.Trust.HashFromSums(Fetch(sums), name);
            if (want == null) throw new Exception("SHA256SUMS.txt doesn't list " + name + ". Nothing was changed");
            string got2 = MxbShared.Trust.Sha256(zip);
            if (got2 != want) throw new Exception("the download doesn't match the release's checksum (SHA-256 " + got2 + ", expected " + want + "). Nothing was changed");

            detail = "Unpacking version " + ver + " …";
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, unz);
            // the release zip holds "Setup files\manager\..." - find the folder with the new manager in it
            string staged = Directory.GetFiles(unz, "MxbManager.exe", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName).OrderBy(x => x.Length).FirstOrDefault();
            if (staged == null || !Directory.Exists(Path.Combine(staged, "www"))) throw new Exception("the download doesn't look like an MXB Server Manager release");
            string newExe = Path.Combine(staged, "MxbManager.exe"), mine = Process.GetCurrentProcess().MainModule.FileName;
            if (MxbShared.Trust.Signed(mine))
            {   // a signed manager only replaces itself with one signed by the same publisher
                string a = MxbShared.Trust.Signer(mine), b = MxbShared.Trust.Signed(newExe) ? MxbShared.Trust.Signer(newExe) : null;
                if (b == null || a != b) throw new Exception("the new version isn't signed by " + a + ". Nothing was changed");
            }
            foreach (var k in Keep) { string f = Path.Combine(staged, k); if (File.Exists(f)) File.Delete(f); }

            Events.Add("info", "manager", "Updating to " + ver + " (download checked: SHA-256 " + want.Substring(0, 12) + "…): the manager restarts by itself in a few seconds");
            detail = "Restarting into version " + ver + " …";
            Process.Start(new ProcessStartInfo(newExe, "--apply-update \"" + here + "\" " + Process.GetCurrentProcess().Id) { UseShellExecute = false, WorkingDirectory = staged });
            Thread.Sleep(1500); // lets the panel show "restarting"
            Program.CleanupOnExit(); Program.Shutdown();
        }

        /// <summary>Runs in the NEW version, from the unpacked download: waits for the old manager to close, copies the new
        /// files over its folder (never config, players, members, stats, logs or backups), then starts it.</summary>
        public static int Apply(string[] args)
        {
            string staged = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), here = args[1];
            int pid; int.TryParse(args.Length > 2 ? args[2] : "", out pid);
            var log = new StringBuilder("Update from " + staged + " to " + here + "\r\n");
            try { if (pid > 0) Process.GetProcessById(pid).WaitForExit(60000); } catch { }
            Thread.Sleep(500);
            int failed = 0;
            foreach (var f in Directory.GetFiles(staged, "*", SearchOption.AllDirectories))
            {
                string rel = f.Substring(staged.Length + 1);
                string top = rel.Split(Path.DirectorySeparatorChar)[0];
                if (Keep.Contains(rel, StringComparer.OrdinalIgnoreCase) || top.Equals("logs", StringComparison.OrdinalIgnoreCase) || top.Equals("backups", StringComparison.OrdinalIgnoreCase)) continue;
                string dst = Path.Combine(here, rel);
                bool ok = false;
                for (int i = 0; i < 20 && !ok; i++)
                {
                    try { Directory.CreateDirectory(Path.GetDirectoryName(dst)); File.Copy(f, dst, true); ok = true; }
                    catch (Exception e) { if (i == 19) log.AppendLine("FAILED " + rel + ": " + e.Message); else Thread.Sleep(500); }
                }
                if (ok) log.AppendLine("copied " + rel); else failed++;
            }
            try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(staged.TrimEnd(Path.DirectorySeparatorChar)) ?? staged, "update.log"), log.ToString()); } catch { }
            try { Process.Start(new ProcessStartInfo(Path.Combine(here, "MxbManager.exe")) { WorkingDirectory = here, UseShellExecute = true }); } catch { }
            return failed == 0 ? 0 : 1;
        }

        /// <summary>Asks GitHub for the latest release and compares it with this version.</summary>
        public static object Check(bool force)
        {
            if (!force && !Program.Cfg.CheckUpdates) return new { ok = true, off = true, current = Program.Version };   // Settings: only when you click
            if (!force && last != null && U.Now() - lastAt < 10 * 60 * 1000) return last;
            object r;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + AppInfo.GitHubRepo + "/releases/latest");
                req.UserAgent = "MXB-Server-Manager/" + Program.Version; req.Accept = "application/vnd.github+json"; req.Timeout = 10000;
                string json;
                using (var resp = (HttpWebResponse)req.GetResponse()) using (var sr = new StreamReader(resp.GetResponseStream())) json = sr.ReadToEnd();
                var d = U.Json().Deserialize<Dictionary<string, object>>(json);
                string tag = Convert.ToString(d["tag_name"]), url = Convert.ToString(d["html_url"]);
                string notes = d.ContainsKey("body") && d["body"] != null ? Convert.ToString(d["body"]) : "";
                bool newer = Compare(tag, Program.Version) > 0;
                zipUrl = null; sumsUrl = null; zipVer = tag.TrimStart('v', 'V');
                if (d.ContainsKey("assets") && d["assets"] is System.Collections.ArrayList)
                    foreach (var a in (System.Collections.ArrayList)d["assets"])
                    {
                        var ad = a as Dictionary<string, object>; if (ad == null) continue;
                        string an = Convert.ToString(ad["name"]), au = Convert.ToString(ad["browser_download_url"]);
                        if (an.StartsWith("MXB-Server-Manager", StringComparison.OrdinalIgnoreCase) && an.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) zipUrl = au;
                        if (an.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sumsUrl = au;
                    }
                r = new { ok = true, current = Program.Version, latest = tag.TrimStart('v', 'V'), newer, url, canInstall = newer && zipUrl != null && sumsUrl != null, notes = notes.Length > 1500 ? notes.Substring(0, 1500) + "…" : notes, name = d.ContainsKey("name") ? Convert.ToString(d["name"]) : tag };
                Events.Add("info", "manager", newer ? "Update available: " + tag + " (you have " + Program.Version + ")" : "Update check: you have the latest version (" + Program.Version + ")");
            }
            catch (Exception e)
            {
                var we = e as WebException;
                if (we != null && we.Response is HttpWebResponse && ((HttpWebResponse)we.Response).StatusCode == HttpStatusCode.NotFound)
                    r = new { ok = true, current = Program.Version, latest = Program.Version, newer = false, url = AppInfo.Releases, notes = "", name = "", none = true };
                else r = new { ok = false, error = "Couldn't reach GitHub: " + e.Message, url = AppInfo.Releases };
            }
            last = r; lastAt = U.Now();
            return r;
        }

        /// <summary>Compares "1.2.10" style versions (a leading v is ignored).</summary>
        public static int Compare(string a, string b)
        {
            Func<string, int[]> parts = s => (s ?? "").Trim().TrimStart('v', 'V').Split('-')[0].Split('.').Select(x => { int n; return int.TryParse(x, out n) ? n : 0; }).ToArray();
            int[] x1 = parts(a), x2 = parts(b);
            for (int i = 0; i < Math.Max(x1.Length, x2.Length); i++)
            {
                int p = i < x1.Length ? x1[i] : 0, q = i < x2.Length ? x2[i] : 0;
                if (p != q) return p.CompareTo(q);
            }
            return 0;
        }
    }

    public static class AppWindow
    {
        static Thread ui;
        static Control invoker;      // created on the UI thread, used to run things there
        static NotifyIcon tray;
        static Form form;
        static string url;
        static bool trayTipShown;
        static readonly ManualResetEvent started = new ManualResetEvent(false);

        static string ExeDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }

        /// <summary>True when the WebView2 files are next to the exe and the WebView2 runtime is installed.</summary>
        public static bool Available
        {
            get
            {
                if (!File.Exists(Path.Combine(ExeDir, "WebView2Loader.dll")) || !File.Exists(Path.Combine(ExeDir, "Microsoft.Web.WebView2.Core.dll"))) return false;
                try { return RuntimeVersion() != null; } catch { return false; }
            }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string RuntimeVersion() { return Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString(); }

        /// <summary>Starts the UI thread with the tray icon. Safe to call once at startup.</summary>
        public static void Init(string uiUrl)
        {
            url = uiUrl;
            ui = new Thread(() =>
            {
                Application.EnableVisualStyles();
                invoker = new Control(); invoker.CreateControl();
                tray = new NotifyIcon { Icon = AppIcon(), Text = "MXB Server Manager", Visible = true };
                var menu = new ContextMenuStrip();
                menu.Items.Add("Open control panel", null, (s, e) => Show());
                var consoleItem = new ToolStripMenuItem("Show manager console", null, (s, e) => { Program.Cfg.HideManagerConsole = !Program.Cfg.HideManagerConsole; Program.SaveConfig(); ApplyConsole(); });
                menu.Items.Add(consoleItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Quit manager", null, (s, e) => Quit());
                menu.Opening += (s, e) => consoleItem.Checked = !Program.Cfg.HideManagerConsole;
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += (s, e) => Show();
                started.Set();
                Application.Run();
                tray.Visible = false;
            });
            ui.SetApartmentState(ApartmentState.STA);
            ui.IsBackground = true;
            ui.Name = "ui";
            ui.Start();
            started.WaitOne(5000);
        }

        static Icon AppIcon()
        {
            try { return Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName); } catch { return SystemIcons.Application; }
        }

        static void OnUi(Action a)
        {
            if (invoker == null || !invoker.IsHandleCreated) return;
            try { invoker.BeginInvoke(a); } catch { }
        }

        /// <summary>Shows or removes the manager's console window to match the setting.</summary>
        public static void ApplyConsole()
        {
            if (!Program.Cfg.HideManagerConsole) { Con.Show(); return; }
            Con.Hide();
            if (!trayTipShown && tray != null) { trayTipShown = true; OnUi(() => tray.ShowBalloonTip(5000, "MXB Server Manager", "The manager is running in the background. Right-click this icon to open the control panel or quit.", ToolTipIcon.Info)); }
        }
        /// <summary>Opens (or brings to the front) the app window. Returns false if the app window can't be used.</summary>
        public static bool Show()
        {
            if (invoker == null || !Program.Cfg.AppWindow || !Available) return false;
            OnUi(() =>
            {
                try
                {
                    if (form == null || form.IsDisposed) form = CreateForm();
                    if (!form.Visible) form.Show();
                    if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
                    form.Activate(); form.BringToFront();
                }
                catch (Exception e)
                {
                    Events.Add("warn", "manager", "App window failed (" + e.Message + "), opening the browser instead");
                    Program.OpenInBrowser(url);
                }
            });
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static Form CreateForm()
        {
            var f = new Form
            {
                Text = "MXB Server Manager " + Program.Version,
                Icon = AppIcon(),
                StartPosition = FormStartPosition.CenterScreen,
                BackColor = Color.FromArgb(15, 17, 21),
                MinimumSize = new Size(900, 600),
            };
            var wa = Screen.PrimaryScreen.WorkingArea;
            f.Size = new Size(Math.Min(1500, wa.Width - 40), Math.Min(950, wa.Height - 40));
            var web = new Microsoft.Web.WebView2.WinForms.WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(15, 17, 21) };
            f.Controls.Add(web);
            string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MXB Server Manager", "WebView2");
            web.CreationProperties = new Microsoft.Web.WebView2.WinForms.CoreWebView2CreationProperties { UserDataFolder = dataDir };
            web.CoreWebView2InitializationCompleted += (s, e) =>
            {
                if (!e.IsSuccess) { Events.Add("warn", "manager", "App window couldn't start (" + e.InitializationException.Message + "), opening the browser instead"); f.Close(); Program.OpenInBrowser(url); return; }
                var core = web.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDevToolsEnabled = Program.Cfg.DebugLogging;
                // links to other sites (GitHub, Discord, playit...) open in the normal browser
                core.NewWindowRequested += (s2, e2) => { e2.Handled = true; OpenExternal(e2.Uri); };
                core.NavigationStarting += (s2, e2) => { if (!IsLocal(e2.Uri)) { e2.Cancel = true; OpenExternal(e2.Uri); } };
                core.DocumentTitleChanged += (s2, e2) => { };
            };
            web.Source = new Uri(url);
            f.FormClosing += (s, e) =>
            {
                // closing the window doesn't stop the manager: players stay connected and it keeps running in the tray
                if (e.CloseReason == CloseReason.UserClosing && !quitting)
                {
                    if (!trayTipShown && tray != null) { trayTipShown = true; tray.ShowBalloonTip(5000, "Still running", "The manager keeps running so players stay connected. Double-click the tray icon to reopen it, or right-click → Quit.", ToolTipIcon.Info); }
                }
            };
            return f;
        }

        static bool IsLocal(string u)
        {
            Uri x; if (!Uri.TryCreate(u, UriKind.Absolute, out x)) return true;
            return x.Scheme == "about" || x.Scheme == "data" || x.Scheme == "blob" || ((x.Host == "127.0.0.1" || x.Host == "localhost") && x.Port == Program.Cfg.WebPort);
        }

        static void OpenExternal(string u)
        {
            Uri x;
            if (!Uri.TryCreate(u, UriKind.Absolute, out x) || !(x.Scheme == "http" || x.Scheme == "https" || x.Scheme == "mailto")) return;
            try { Process.Start(new ProcessStartInfo(x.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }

        static volatile bool quitting;
        /// <summary>Tray → Quit: same clean-up as closing the console window.</summary>
        static void Quit()
        {
            if (Server.Running && MessageBox.Show("Quit the manager?\n\nThe game server keeps running, but the relay stops, so players connected through playit lose their connection until you open the manager again.",
                "MXB Server Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            quitting = true;
            Events.Add("info", "manager", "Manager closed from the tray icon");
            Program.CleanupOnExit();
            try { if (form != null && !form.IsDisposed) form.Close(); } catch { }
            tray.Visible = false;
            Program.Shutdown();
        }

        /// <summary>Removes the tray icon (called when the manager exits any other way).</summary>
        public static void Close()
        {
            quitting = true;
            try { if (tray != null) tray.Visible = false; } catch { }
            OnUi(() => Application.ExitThread());
        }
    }

    /// <summary>The manager's console window, created and removed on demand.</summary>
    public static class Con
    {
        [DllImport("kernel32.dll")] static extern bool AllocConsole();
        [DllImport("kernel32.dll")] static extern bool FreeConsole();
        static readonly object lk = new object();
        static bool attached;
        static readonly LinkedList<KeyValuePair<ConsoleColor, string>> recent = new LinkedList<KeyValuePair<ConsoleColor, string>>();
        public static string Banner;
        public static event Action Attached;
        public static bool Visible { get { return attached; } }

        /// <summary>Writes a coloured line (kept in a short history so a newly opened console isn't empty).</summary>
        public static void Write(ConsoleColor color, string text)
        {
            lock (lk)
            {
                recent.AddLast(new KeyValuePair<ConsoleColor, string>(color, text));
                while (recent.Count > 300) recent.RemoveFirst();
                if (attached) Put(color, text);
            }
        }

        static void Put(ConsoleColor color, string text)
        {
            try { Console.ForegroundColor = color; Console.WriteLine(text); Console.ForegroundColor = ConsoleColor.Gray; } catch { }
        }

        public static void Show()
        {
            Action cb = null;
            lock (lk)
            {
                if (attached) return;
                if (!AllocConsole()) return;
                attached = true;
                // .NET caches the old console handles: drop them so colours and output go to the new window
                foreach (var f in new[] { "_consoleOutputHandle", "_consoleInputHandle" })
                    try { var fi = typeof(Console).GetField(f, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic); if (fi != null) fi.SetValue(null, IntPtr.Zero); } catch { }
                Encoding enc; try { enc = Console.OutputEncoding; } catch { enc = Encoding.Default; }
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), enc) { AutoFlush = true });
                Console.SetIn(new StreamReader(Console.OpenStandardInput()));
                try { Console.Title = "MXB Server Manager"; } catch { }
                foreach (var l in recent) Put(l.Key, l.Value);
                if (Banner != null && recent.Count > 0) Put(ConsoleColor.Gray, "\r\n" + Banner + "\r\n");
                cb = Attached;
            }
            if (cb != null) try { cb(); } catch { }
        }

        public static void Hide()
        {
            lock (lk)
            {
                if (!attached) return;
                Console.SetOut(TextWriter.Null);
                FreeConsole();
                attached = false;
            }
        }
    }
}