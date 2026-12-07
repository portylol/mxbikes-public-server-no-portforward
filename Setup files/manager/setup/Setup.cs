// MXB Server Manager - Setup wizard.
// A step-by-step installer for people who aren't comfortable with computers:
// checks the Steam game, installs the MX Bikes beta used for hosting, copies the manager,
// helps with playit.gg / port forwarding, opens the firewall and makes shortcuts.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MxbSetup
{
    static class Program
    {
        public const string Version = "1.2.7";
        public const string DiscordUrl = "https://discord.gg/vu7sV8kNUc";
        public const string GitHubUrl = "https://github.com/portylol/mxbikes-server-no-portforward";
        public const string Email = "hvhh121411@gmail.com";
        public static readonly string[][] Links = {
            new[] { "Discord server", DiscordUrl },
            new[] { "GitHub", GitHubUrl },
            new[] { Email, "mailto:" + Email } };
        [STAThread]
        static void Main()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Wizard());
        }
    }

    class Page
    {
        public string Nav, Title, Sub;
        public Control Body;
        public Func<bool> CanLeave;
        public Action OnShow;
        public string NextText;
        public Func<bool> When;      // null = always shown; false = skipped for the chosen install
    }

    class Wizard : Form
    {
        const string SteamAppId = "655500";
        const string GameDownloadsPage = "https://www.mx-bikes.com/?page=downloads";
        const string GameFallbackUrl = "https://www.mx-bikes.com/downloads/mxbikes-beta21g.exe";
        const string PlayitMsiUrl = "https://github.com/playit-cloud/playit-agent/releases/latest/download/playit-windows-x86_64-signed.msi";

        static readonly Color Accent = Color.FromArgb(232, 93, 4);
        static readonly Color Side = Color.FromArgb(28, 32, 40);
        static readonly Color Good = Color.FromArgb(22, 140, 60);
        static readonly Color Bad = Color.FromArgb(200, 40, 40);
        static readonly Color Muted = Color.FromArgb(95, 100, 110);

        readonly string payload;   // folder holding the manager files to install
        readonly List<Page> pages = new List<Page>();
        readonly List<Label> navLabels = new List<Label>();
        int cur = -1;
        bool busy, installed;
        volatile bool cancelDownload;

        Label hTitle, hSub;
        Panel content;
        Button bBack, bNext, bCancel;

        // inputs
        TextBox tServer, tManager, tAdmin, tPublic, tGame, tWeb;
        CheckBox cDesktop, cStartMenu, cFirewall, cDeleteDl, cRunNow;
        RadioButton rBoth, rManager, rPluginOnly;
        Label lPlugin, lDoneTitle;
        Control doneServer, donePlugin;
        bool pluginInstalled;
        bool ManagerMode { get { return rPluginOnly == null || !rPluginOnly.Checked; } }
        bool WithPlugin { get { return rManager == null || !rManager.Checked; } }
        const string PluginRepo = "portylol/mxb-ingame-plugin";
        const string PluginFile = "mxbmanager.dlo";
        bool managerEdited;
        Label lSteam, lFolderInfo, lGame, lGameProgress, lPlayit, lLan, lSummary;
        ProgressBar pGame;
        Button bDownload, bHaveFile, bElsewhere;
        TextBox log;

        public Wizard()
        {
            payload = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "manager");
            Text = "MXB Server Manager Setup " + Program.Version;
            Font = new Font("Segoe UI", 9.75f);
            ClientSize = new Size(860, 600);
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildChrome();
            pages.Add(WelcomePage());
            pages.Add(ChoosePage());
            pages.Add(SteamPage());
            foreach (var mp in new[] { FoldersPage(), GamePage(), SettingsPage(), PlayitPage(), InstallPage() }) { mp.When = () => ManagerMode; pages.Add(mp); }
            var pp = PluginPage(); pp.When = () => !ManagerMode; pages.Add(pp);
            pages.Add(DonePage());
            for (int i = 0; i < pages.Count; i++)
            {
                var l = new Label { Text = pages[i].Nav, ForeColor = Color.FromArgb(170, 176, 188), AutoSize = false, Width = 190, Height = 30, Left = 18, Top = 92 + i * 34, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 10f) };
                navLabels.Add(l); sidebar.Controls.Add(l);
            }
            if (!Directory.Exists(payload) || !File.Exists(Path.Combine(payload, "MxbManager.exe")))
            {
                Shown += delegate
                {
                    MessageBox.Show(this, "The setup files are missing.\n\nMake sure you extracted the WHOLE zip file first (right-click the zip → Extract All…), then run Install.bat from the extracted folder.", "Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Close();
                };
            }
            FormClosing += (s, e) =>
            {
                if (installed || cur == pages.Count - 1) return;
                if (busy && MessageBox.Show(this, "Setup is still working. Stop and close anyway?", "Setup", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) { e.Cancel = true; return; }
                cancelDownload = true;
            };
            Go(0);
            // developer check: Setup.exe --screenshots <folder> renders every page to a PNG and exits (installs nothing)
            var args = Environment.GetCommandLineArgs();
            int si = Array.IndexOf(args, "--screenshots");
            if (si > 0 && si + 1 < args.Length)
            {
                string outDir = args[si + 1];
                Shown += delegate
                {
                    Directory.CreateDirectory(outDir);
                    for (int i = 0; i < pages.Count; i++)
                    {
                        Go(i); Application.DoEvents(); Thread.Sleep(150); Application.DoEvents();
                        using (var bmp = new Bitmap(Width, Height)) { DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height)); bmp.Save(Path.Combine(outDir, "page" + i + ".png")); }
                    }
                    installed = true; Close();
                };
            }
        }

        Panel sidebar;
        void BuildChrome()
        {
            sidebar = new Panel { Dock = DockStyle.Left, Width = 220, BackColor = Side };
            var logo = new Label { Text = "MXB Server\nManager", ForeColor = Color.White, Font = new Font("Segoe UI", 15f, FontStyle.Bold), AutoSize = false, Left = 18, Top = 18, Width = 190, Height = 60 };
            sidebar.Controls.Add(logo);
            var ver = new Label { Text = "Setup " + Program.Version, ForeColor = Color.FromArgb(120, 126, 138), AutoSize = true, Left = 20, Top = 560 };
            sidebar.Controls.Add(ver);
            // credits and help links
            var by = new Label { Text = "Made by Aidyn", ForeColor = Color.FromArgb(200, 204, 212), Font = new Font("Segoe UI", 9f, FontStyle.Bold), AutoSize = true, Left = 20, Top = 448 };
            sidebar.Controls.Add(by);
            int y = 470;
            foreach (var l in Program.Links)
            {
                string url = l[1];
                var ll = new LinkLabel { Text = l[0], AutoSize = true, Left = 20, Top = y, LinkColor = Color.FromArgb(140, 160, 255), ActiveLinkColor = Color.White, VisitedLinkColor = Color.FromArgb(140, 160, 255), LinkBehavior = LinkBehavior.HoverUnderline, Font = new Font("Segoe UI", 9f) };
                ll.LinkClicked += delegate { Open(url); };
                sidebar.Controls.Add(ll); y += 21;
            }

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 58, BackColor = Color.FromArgb(244, 245, 247) };
            bCancel = new Button { Text = "Cancel", Width = 96, Height = 34, Top = 12, Left = 860 - 220 - 96 - 16 };
            bNext = new Button { Text = "Next  ›", Width = 120, Height = 34, Top = 12, Left = bCancel.Left - 128, BackColor = Accent, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
            bNext.FlatAppearance.BorderSize = 0;
            bBack = new Button { Text = "‹  Back", Width = 96, Height = 34, Top = 12, Left = bNext.Left - 104 };
            bottom.Controls.AddRange(new Control[] { bBack, bNext, bCancel });
            bBack.Click += delegate { if (!busy && cur > 0) { int b = cur - 1; while (b > 0 && !Showing(b)) b--; Go(b); } };
            bNext.Click += delegate { NextClicked(); };
            bCancel.Click += delegate { Close(); };

            var header = new Panel { Dock = DockStyle.Top, Height = 86, BackColor = Color.White };
            hTitle = new Label { Left = 28, Top = 16, AutoSize = true, Font = new Font("Segoe UI", 17f, FontStyle.Bold), ForeColor = Color.FromArgb(25, 28, 35) };
            hSub = new Label { Left = 30, Top = 54, AutoSize = true, ForeColor = Muted, Font = new Font("Segoe UI", 10f) };
            header.Controls.Add(hTitle); header.Controls.Add(hSub);
            var line = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Color.FromArgb(225, 228, 232) };

            content = new Panel { Dock = DockStyle.Fill, Padding = new Padding(28, 14, 20, 10), AutoScroll = true };
            Controls.Add(content); Controls.Add(line); Controls.Add(header); Controls.Add(bottom); Controls.Add(sidebar);
        }

        void Go(int i)
        {
            cur = i;
            var p = pages[i];
            hTitle.Text = p.Title; hSub.Text = p.Sub ?? "";
            content.SuspendLayout();
            content.Controls.Clear();
            p.Body.Dock = DockStyle.Top;
            content.Controls.Add(p.Body);
            content.ResumeLayout();
            int row = 0;
            for (int n = 0; n < navLabels.Count; n++)
            {
                navLabels[n].Visible = Showing(n);
                if (navLabels[n].Visible) navLabels[n].Top = 92 + (row++) * 34;
                navLabels[n].ForeColor = n == i ? Color.White : n < i ? Color.FromArgb(140, 200, 150) : Color.FromArgb(150, 156, 168);
                navLabels[n].Font = new Font("Segoe UI", 10f, n == i ? FontStyle.Bold : FontStyle.Regular);
                navLabels[n].Text = (n < i ? "✓  " : n == i ? "›  " : "    ") + pages[n].Nav;
            }
            bBack.Enabled = i > 0 && i < pages.Count - 1 && !installed;
            bNext.Text = p.NextText ?? "Next  ›";
            bCancel.Visible = i < pages.Count - 1;
            if (p.OnShow != null) p.OnShow();
        }

        void NextClicked()
        {
            if (busy) return;
            var p = pages[cur];
            if (p.CanLeave != null && !p.CanLeave()) return;
            if (cur == pages.Count - 1) { Finish(); return; }
            int n = cur + 1; while (n < pages.Count - 1 && !Showing(n)) n++;
            if (n < pages.Count) Go(n);
        }

        bool Showing(int i) { return pages[i].When == null || pages[i].When(); }

        void SetBusy(bool b) { busy = b; bNext.Enabled = !b; bBack.Enabled = !b && cur > 0 && !installed; }
        void UI(Action a) { if (IsDisposed || !IsHandleCreated) return; try { BeginInvoke(a); } catch { } }

        // ------------------------------------------------------------------ layout helpers
        const int W = 570;
        FlowLayoutPanel Flow()
        {
            return new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = W };
        }
        Label P(string text, float size = 10f, FontStyle style = FontStyle.Regular, Color? color = null, int bottom = 8)
        {
            return new Label { Text = text, AutoSize = true, MaximumSize = new Size(W, 0), Font = new Font("Segoe UI", size, style), ForeColor = color ?? Color.FromArgb(40, 44, 52), Margin = new Padding(0, 0, 0, bottom) };
        }
        Label H(string text) { var l = P(text, 11f, FontStyle.Bold, null, 4); l.Margin = new Padding(0, 8, 0, 4); return l; }
        Button Btn(string text, EventHandler click, bool primary = false)
        {
            var b = new Button { Text = text, AutoSize = true, Height = 32, Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 0, 8, 8) };
            if (primary) { b.BackColor = Accent; b.ForeColor = Color.White; b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0; b.Font = new Font("Segoe UI", 9.75f, FontStyle.Bold); }
            b.Click += click; return b;
        }
        FlowLayoutPanel Row(params Control[] cs)
        {
            var r = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MaximumSize = new Size(W, 0), Margin = new Padding(0, 0, 0, 4) };
            r.Controls.AddRange(cs); return r;
        }
        Control Box(Control inner, Color back)
        {
            var p = new Panel { BackColor = back, Padding = new Padding(12, 10, 12, 4), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 4, 0, 10), MinimumSize = new Size(W, 0), MaximumSize = new Size(W, 0) };
            if (inner is Label) inner.MaximumSize = new Size(W - 24, 0);
            inner.Dock = DockStyle.Top; p.Controls.Add(inner); return p;
        }
        Control PathRow(TextBox tb, string what)
        {
            tb.Width = 440; tb.Margin = new Padding(0, 4, 6, 0);
            var b = Btn("Browse…", delegate
            {
                using (var d = new FolderBrowserDialog { Description = what, ShowNewFolderButton = true })
                {
                    try { if (Directory.Exists(tb.Text)) d.SelectedPath = tb.Text; } catch { }
                    if (d.ShowDialog(this) == DialogResult.OK) tb.Text = d.SelectedPath;
                }
            });
            return Row(tb, b);
        }
        Control Field(string label, TextBox tb, string hint)
        {
            var f = Flow(); f.Margin = new Padding(0, 0, 0, 6);
            f.Controls.Add(P(label, 10f, FontStyle.Bold, null, 2));
            tb.Width = 160; tb.Margin = new Padding(0, 0, 0, 2); f.Controls.Add(tb);
            if (hint != null) f.Controls.Add(P(hint, 9f, FontStyle.Regular, Muted, 4));
            return f;
        }
        static void Open(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } }

        // ------------------------------------------------------------------ pages
        Page WelcomePage()
        {
            var f = Flow();
            f.Controls.Add(P("This setup gets your own MX Bikes server running, with a control panel to manage it. It walks you through everything, one step at a time.", 11f));
            f.Controls.Add(H("What happens next"));
            f.Controls.Add(P("1.  Check that you have MX Bikes on Steam (that's what you play with).\n2.  Pick where to put the server.\n3.  Download and install the MX Bikes beta used to run the server (from the official mx-bikes.com website).\n4.  Choose a few simple settings.\n5.  Set up playit.gg so other players can join you.\n6.  Install the manager and make a desktop shortcut."));
            f.Controls.Add(H("Before you start"));
            f.Controls.Add(P("•  You need about 7 GB of free disk space and an internet connection.\n•  The download is about 2.2 GB, so it can take a while on slow internet.\n•  Nothing here changes your Steam game."));
            f.Controls.Add(H("Help and updates"));
            f.Controls.Add(P("MXB Server Manager is made by Aidyn. Questions, bugs or ideas? Join the Discord server, or email " + Program.Email + ".", 9.75f));
            f.Controls.Add(Row(Btn("Join the Discord", delegate { Open(Program.DiscordUrl); }), Btn("GitHub", delegate { Open(Program.GitHubUrl); })));
            f.Controls.Add(P("Click Next to begin. You can go Back at any time.", 10f, FontStyle.Italic, Muted));
            return new Page { Nav = "Welcome", Title = "Welcome", Sub = "Set up an MX Bikes server in a few easy steps", Body = f, NextText = "Let's go  ›" };
        }

        Page ChoosePage()
        {
            var f = Flow();
            f.Controls.Add(P("What do you want to set up on this PC?", 10.5f));
            Func<string, string, bool, RadioButton> opt = (title, sub, on) =>
            {
                var r = new RadioButton { Text = title, Checked = on, AutoSize = true, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), Margin = new Padding(0, 10, 0, 0) };
                f.Controls.Add(r);
                var d = P(sub, 9.5f, FontStyle.Regular, Muted, 2); d.Margin = new Padding(20, 0, 0, 2); f.Controls.Add(d);
                return r;
            };
            rBoth = opt("Server manager and in-game plugin (recommended)", "Host your server with the manager, and get the in-game menu, kick and ban notices, and joining through playit from the server list in your own game. The manager controls the plugin's settings.", true);
            rManager = opt("Server manager only", "Host a server. You can add the plugin later from the manager: Settings → In-game Plugin.", false);
            rPluginOnly = opt("In-game plugin only (for players)", "You don't host: you just play on servers that use the manager. Adds the plugin to your Steam MX Bikes.", false);
            f.Controls.Add(Box(P("The in-game plugin goes in your Steam MX Bikes plugins folder. MX Bikes loads it when the game starts. You can turn it off or remove it any time.", 9.5f, FontStyle.Regular, Muted, 4), Color.FromArgb(246, 247, 249)));
            return new Page { Nav = "What to install", Title = "What to install", Sub = "The server manager, the in-game plugin, or both", Body = f };
        }

        Page PluginPage()
        {
            var f = Flow();
            f.Controls.Add(P("The plugin is downloaded from GitHub and put in your Steam MX Bikes plugins folder.", 10.5f));
            lPlugin = P("Checking…", 10.5f, FontStyle.Bold);
            f.Controls.Add(Box(lPlugin, Color.FromArgb(246, 247, 249)));
            f.Controls.Add(P("Close MX Bikes before you install: the game keeps the plugin file in use while it runs.", 9.5f, FontStyle.Regular, Muted));
            return new Page
            {
                Nav = "Install plugin", Title = "Install the in-game plugin", Sub = "For playing on servers that use the manager", Body = f, NextText = "Install",
                OnShow = () => { if (pluginInstalled) { Go(pages.Count - 1); return; } string g = SteamGameOrNull(); lPlugin.Text = g == null ? "MX Bikes from Steam wasn't found on this PC. Install it first." : "Will install into:\n" + Path.Combine(g, "plugins"); lPlugin.ForeColor = g == null ? Bad : Color.FromArgb(40, 44, 52); },
                CanLeave = () =>
                {
                    if (pluginInstalled) return true;
                    if (SteamGameOrNull() == null) { Warn("MX Bikes from Steam wasn't found on this PC. Install it from Steam, then try again."); return false; }
                    SetBusy(true); bNext.Text = "Installing…"; lPlugin.Text = "Downloading the plugin …"; lPlugin.ForeColor = Color.FromArgb(40, 44, 52);
                    new Thread(() =>
                    {
                        string msg; bool ok = InstallPlugin(out msg);
                        UI(() =>
                        {
                            SetBusy(false); bNext.Text = "Install";
                            lPlugin.Text = msg; lPlugin.ForeColor = ok ? Good : Bad;
                            if (ok) { pluginInstalled = true; installed = true; Go(pages.Count - 1); }
                        });
                    }) { IsBackground = true }.Start();
                    return false;
                }
            };
        }

        static string SteamGameOrNull() { string s; string g = FindSteamGame(out s); return g != null && Directory.Exists(g) ? g : null; }

        static bool GameRunning(string game)
        {
            foreach (var p in Process.GetProcessesByName("mxbikes"))
                try { if (p.MainModule.FileName.StartsWith(game.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true; } catch { }
            return false;
        }

        /// <summary>Downloads the latest plugin release from GitHub into Steam MX Bikes\plugins.</summary>
        static bool InstallPlugin(out string message)
        {
            string game = SteamGameOrNull();
            if (game == null) { message = "MX Bikes from Steam wasn't found, so the plugin wasn't installed."; return false; }
            if (GameRunning(game)) { message = "MX Bikes is running. Close it, then click Install again."; return false; }
            string url = null, ver = null;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + PluginRepo + "/releases/latest");
                req.UserAgent = "MXB-Server-Setup/" + Program.Version; req.Accept = "application/vnd.github+json"; req.Timeout = 15000;
                string json;
                using (var resp = (HttpWebResponse)req.GetResponse()) using (var sr = new StreamReader(resp.GetResponseStream())) json = sr.ReadToEnd();
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                ver = Convert.ToString(d["tag_name"]);
                if (d.ContainsKey("assets") && d["assets"] is System.Collections.ArrayList)
                    foreach (var a in (System.Collections.ArrayList)d["assets"])
                    {
                        var ad = a as Dictionary<string, object>; if (ad == null) continue;
                        string an = Convert.ToString(ad["name"]);
                        if (an.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || (url == null && an.EndsWith(".dlo", StringComparison.OrdinalIgnoreCase))) url = Convert.ToString(ad["browser_download_url"]);
                    }
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r != null && r.StatusCode == HttpStatusCode.NotFound) { message = "The in-game plugin hasn't been released yet. Nothing was installed. When it's out, install it from the manager (Settings → In-game Plugin) or run this setup again."; return false; }
                message = "Couldn't reach GitHub: " + e.Message; return false;
            }
            catch (Exception e) { message = "Couldn't check for the plugin: " + e.Message; return false; }
            if (url == null) { message = "The in-game plugin hasn't been released yet. Nothing was installed."; return false; }
            try
            {
                string dir = Path.Combine(game, "plugins"); Directory.CreateDirectory(dir);
                string tmp = Path.Combine(Path.GetTempPath(), "MxbPluginSetup"); Directory.CreateDirectory(tmp);
                string file = Path.Combine(tmp, url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "plugin.zip" : PluginFile);
                using (var wc = new WebClient()) { wc.Headers["User-Agent"] = "MXB-Server-Setup/" + Program.Version; wc.DownloadFile(url, file); }
                if (file.EndsWith(".zip"))
                {
                    string root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
                    using (var z = System.IO.Compression.ZipFile.OpenRead(file))
                    {
                        if (!z.Entries.Any(x => x.Name.Equals(PluginFile, StringComparison.OrdinalIgnoreCase))) throw new Exception("the download doesn't contain " + PluginFile);
                        foreach (var x in z.Entries)
                        {
                            if (string.IsNullOrEmpty(x.Name)) continue;
                            string rel = x.FullName.Replace('/', '\\');
                            if (rel.StartsWith("plugins\\", StringComparison.OrdinalIgnoreCase)) rel = rel.Substring(8);
                            string dest = Path.GetFullPath(Path.Combine(dir, rel));
                            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            System.IO.Compression.ZipFileExtensions.ExtractToFile(x, dest, true);
                        }
                    }
                }
                else File.Copy(file, Path.Combine(dir, PluginFile), true);
                string off = Path.Combine(dir, PluginFile + ".disabled"); if (File.Exists(off)) File.Delete(off);
                try { Directory.Delete(tmp, true); } catch { }
                message = "✓  In-game plugin " + ver + " installed in\n" + dir;
                return true;
            }
            catch (Exception e) { message = "Installing the plugin failed: " + e.Message; return false; }
        }

        Page SteamPage()
        {
            var f = Flow();
            f.Controls.Add(P("You play on your server with MX Bikes from Steam, like normal. Let's check it's on this PC.", 10.5f));
            lSteam = P("Checking…", 11f, FontStyle.Bold);
            f.Controls.Add(Box(lSteam, Color.FromArgb(246, 247, 249)));
            f.Controls.Add(Row(Btn("Check again", delegate { CheckSteam(); }), Btn("Get MX Bikes on Steam", delegate { Open("steam://store/" + SteamAppId); }), Btn("Open the Steam store page", delegate { Open("https://store.steampowered.com/app/" + SteamAppId + "/"); })));
            f.Controls.Add(H("Two copies of the game: why?"));
            f.Controls.Add(P("•  Steam version: for PLAYING. You and your friends join the server with it.\n•  mx-bikes.com beta: for HOSTING. The server runs from a separate copy downloaded from the official website (next steps). It sits in its own folder and doesn't touch your Steam game."));
            f.Controls.Add(Box(P("Important: the server and the players' game must be the same version (for example beta21g). If Steam updates MX Bikes, run this setup again to update the server copy too.", 9.75f, FontStyle.Regular, Color.FromArgb(120, 70, 0), 6), Color.FromArgb(255, 246, 230)));
            return new Page
            {
                Nav = "Steam game", Title = "MX Bikes on Steam", Sub = "The game you play with", Body = f, OnShow = CheckSteam,
                CanLeave = () => steamFound || (!ManagerMode && Warn2("The in-game plugin goes into MX Bikes from Steam, which wasn't found on this PC. Install it from Steam, then click Check again.")) || ManagerMode && MessageBox.Show(this, "MX Bikes from Steam wasn't found on this PC.\n\nThat's OK if this PC only HOSTS the server and you play from another PC.\n\nContinue anyway?", "MX Bikes not found", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes
            };
        }

        bool steamFound;
        void CheckSteam()
        {
            string steam; string game = FindSteamGame(out steam);
            steamFound = game != null;
            if (game != null) { lSteam.Text = "✓  MX Bikes is installed on Steam\n" + game; lSteam.ForeColor = Good; }
            else if (steam != null) { lSteam.Text = "✗  Steam is installed, but MX Bikes isn't.\nGet it on Steam, install it, then click Check again."; lSteam.ForeColor = Bad; }
            else { lSteam.Text = "✗  Steam wasn't found on this PC.\nInstall Steam and MX Bikes, then click Check again."; lSteam.ForeColor = Bad; }
        }

        static string FindSteamGame(out string steamPath)
        {
            steamPath = null;
            try
            {
                steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                    ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
                if (steamPath == null) return null;
                steamPath = steamPath.Replace('/', '\\');
                var libs = new List<string> { steamPath };
                string vdf = Path.Combine(steamPath, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string acf = Path.Combine(lib, @"steamapps\appmanifest_" + SteamAppId + ".acf");
                    if (!File.Exists(acf)) continue;
                    var m = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]+)\"");
                    return Path.Combine(lib, @"steamapps\common\" + (m.Success ? m.Groups[1].Value : "MX Bikes"));
                }
            }
            catch { }
            return null;
        }

        Page FoldersPage()
        {
            var f = Flow();
            tServer = new TextBox { Text = @"C:\MXB Server" };
            tManager = new TextBox { Text = Path.Combine(tServer.Text, "manager") };
            // pick up an existing install (re-running setup to update)
            string existing = FindExistingInstall();
            if (existing != null) { tManager.Text = existing; managerEdited = true; string sd = ReadConfigValue(existing, "ServerDir"); if (!string.IsNullOrEmpty(sd)) tServer.Text = sd; }
            tServer.TextChanged += delegate { if (!managerEdited) { try { SetManager(Path.Combine(tServer.Text.Trim(), "manager")); } catch { } } UpdateFolderInfo(); };
            tManager.TextChanged += delegate { if (!settingManager) managerEdited = true; };

            f.Controls.Add(H("Server folder"));
            f.Controls.Add(P("The MX Bikes server files go here (about 4.5 GB). Pick a simple place like C:\\MXB Server. Avoid \"Program Files\" and OneDrive folders.", 9.75f, FontStyle.Regular, Muted, 2));
            f.Controls.Add(PathRow(tServer, "Choose the folder for the MX Bikes server"));
            lFolderInfo = P("", 9.75f, FontStyle.Bold, Muted, 4);
            f.Controls.Add(lFolderInfo);
            f.Controls.Add(H("Manager folder"));
            f.Controls.Add(P("The control panel goes here. Leaving it inside the server folder is easiest.", 9.75f, FontStyle.Regular, Muted, 2));
            f.Controls.Add(PathRow(tManager, "Choose the folder for the MXB Server Manager"));
            cDesktop = new CheckBox { Text = "Put a shortcut on my desktop", Checked = true, AutoSize = true, Margin = new Padding(0, 10, 0, 2) };
            cStartMenu = new CheckBox { Text = "Add it to the Start menu", Checked = true, AutoSize = true };
            f.Controls.Add(cDesktop); f.Controls.Add(cStartMenu);
            if (existing != null) f.Controls.Add(Box(P("Found an existing MXB Server Manager here, so this will update it. Your settings, players, bans and stats are kept.", 9.75f, FontStyle.Regular, Good, 6), Color.FromArgb(234, 247, 238)));
            return new Page { Nav = "Folders", Title = "Where should it go?", Sub = "Pick folders for the server and the manager", Body = f, OnShow = UpdateFolderInfo, CanLeave = CheckFolders };
        }

        bool settingManager;
        void SetManager(string path) { settingManager = true; try { tManager.Text = path; } finally { settingManager = false; } }

        string ServerDir { get { return tServer.Text.Trim().TrimEnd('\\'); } }
        string ManagerDir { get { return tManager.Text.Trim().TrimEnd('\\'); } }
        bool GameInstalled { get { try { return File.Exists(Path.Combine(ServerDir, "mxbikes.exe")); } catch { return false; } } }

        void UpdateFolderInfo()
        {
            if (lFolderInfo == null) return;
            if (GameInstalled) { lFolderInfo.Text = "✓  MX Bikes is already in this folder, so no download is needed."; lFolderInfo.ForeColor = Good; }
            else { lFolderInfo.Text = "The MX Bikes beta will be installed here in the next step."; lFolderInfo.ForeColor = Muted; }
        }

        bool CheckFolders()
        {
            string s = ServerDir, m = ManagerDir;
            if (s.Length < 3 || m.Length < 3 || !Path.IsPathRooted(s) || !Path.IsPathRooted(m)) { Warn("Please choose full folder paths, like C:\\MXB Server."); return false; }
            if (s.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || m.IndexOfAny(Path.GetInvalidPathChars()) >= 0) { Warn("A folder name has characters Windows doesn't allow."); return false; }
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            foreach (var d in new[] { s, m })
                if (d.StartsWith(pf, StringComparison.OrdinalIgnoreCase) || (pf86.Length > 0 && d.StartsWith(pf86, StringComparison.OrdinalIgnoreCase)))
                { Warn("Please don't use \"Program Files\". Windows blocks programs from saving files there, and the server needs to save logs and settings.\n\nTry C:\\MXB Server instead."); return false; }
            if (s.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0 &&
                MessageBox.Show(this, "That folder is inside OneDrive, which can lock or upload the server's files while it runs. Use it anyway?", "OneDrive folder", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;
            try { Directory.CreateDirectory(s); Directory.CreateDirectory(m); string t = Path.Combine(m, ".write-test"); File.WriteAllText(t, "ok"); File.Delete(t); }
            catch (Exception e) { Warn("Can't use that folder: " + e.Message); return false; }
            if (!GameInstalled)
            {
                try
                {
                    long free = new DriveInfo(Path.GetPathRoot(s)).AvailableFreeSpace;
                    if (free < 7L * 1024 * 1024 * 1024 && MessageBox.Show(this, "Drive " + Path.GetPathRoot(s) + " only has " + (free / 1024 / 1024 / 1024.0).ToString("0.0") + " GB free. The server needs about 7 GB while installing.\n\nContinue anyway?", "Low disk space", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;
                }
                catch { }
            }
            return true;
        }

        void Warn(string msg) { MessageBox.Show(this, msg, "Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        bool Warn2(string msg) { Warn(msg); return false; }

        static string FindExistingInstall()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("MxbManager"))
                    try { string d = Path.GetDirectoryName(p.MainModule.FileName); if (File.Exists(Path.Combine(d, "config.json"))) return d; } catch { }
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "MXB Server Manager.lnk");
                if (File.Exists(lnk))
                {
                    string target = ShortcutTarget(lnk);
                    if (target != null) { string d = Path.GetDirectoryName(target); if (File.Exists(Path.Combine(d, "config.json"))) return d; }
                }
            }
            catch { }
            return null;
        }

        static string ReadConfigValue(string managerDir, string key)
        {
            try
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(managerDir, "config.json")));
                object v; return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : null;
            }
            catch { return null; }
        }

        // ------------------------------------------------------------------ game (beta) install
        Page GamePage()
        {
            var f = Flow();
            f.Controls.Add(P("The server runs from the MX Bikes beta, downloaded from the official website mx-bikes.com. This setup can download it and open its installer for you.", 10.5f));
            lGame = P("", 11f, FontStyle.Bold);
            f.Controls.Add(Box(lGame, Color.FromArgb(246, 247, 249)));
            bDownload = Btn("Download and install it for me (2.2 GB)", delegate { StartGameDownload(); }, true);
            bHaveFile = Btn("I already downloaded the installer…", delegate { PickInstaller(); });
            bElsewhere = Btn("It's already installed in another folder…", delegate { PickExistingGame(); });
            f.Controls.Add(Row(bDownload));
            f.Controls.Add(Row(bHaveFile, bElsewhere));
            pGame = new ProgressBar { Width = W, Height = 18, Visible = false, Margin = new Padding(0, 6, 0, 4) };
            lGameProgress = P("", 9.75f, FontStyle.Regular, Muted, 4);
            f.Controls.Add(pGame); f.Controls.Add(lGameProgress);
            cDeleteDl = new CheckBox { Text = "Delete the downloaded installer when it's done (saves 2.2 GB)", Checked = true, AutoSize = true };
            f.Controls.Add(cDeleteDl);
            f.Controls.Add(H("What you'll do in the MX Bikes installer"));
            f.Controls.Add(P("When its window opens: where it says Destination folder, paste the server folder (this setup copies it for you, so just press Ctrl+V), click Install, and wait for it to finish. Then close it and come back here."));
            return new Page
            {
                Nav = "Server game", Title = "Install the server game", Sub = "The MX Bikes beta from mx-bikes.com", Body = f, OnShow = RefreshGame,
                CanLeave = () => GameInstalled || MessageBox.Show(this, "MX Bikes isn't installed in " + ServerDir + " yet, so the server can't start.\n\nYou can finish this later and set the folder in the manager's Settings. Skip for now?", "Server game missing", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes
            };
        }

        void RefreshGame()
        {
            bool ok = GameInstalled;
            lGame.Text = ok ? "✓  MX Bikes is installed in " + ServerDir + "\nNothing to do here. Click Next." : "MX Bikes isn't in " + ServerDir + " yet.";
            lGame.ForeColor = ok ? Good : Color.FromArgb(40, 44, 52);
            bDownload.Enabled = bHaveFile.Enabled = bElsewhere.Enabled = !busy;
            bDownload.Text = ok ? "Download and reinstall / update it (2.2 GB)" : "Download and install it for me (2.2 GB)";
        }

        void StartGameDownload()
        {
            SetBusy(true); cancelDownload = false; RefreshGame();
            pGame.Visible = true; pGame.Value = 0; lGameProgress.Text = "Finding the latest version on mx-bikes.com…";
            new Thread(() =>
            {
                string file = null, err = null;
                try
                {
                    string url = LatestGameUrl();
                    string dir = Path.Combine(Path.GetTempPath(), "mxb-setup"); Directory.CreateDirectory(dir);
                    file = Path.Combine(dir, Path.GetFileName(new Uri(url).LocalPath));
                    string name = Path.GetFileNameWithoutExtension(file);
                    var sw = Stopwatch.StartNew();
                    Download(url, file, (got, total) => UI(() =>
                    {
                        if (total > 0) pGame.Value = (int)Math.Min(1000, got * 1000 / total);
                        pGame.Maximum = 1000;
                        double mbps = got / 1048576.0 / Math.Max(1, sw.Elapsed.TotalSeconds);
                        string left = total > 0 && mbps > 0 ? " · about " + Mins((total - got) / 1048576.0 / mbps) + " left" : "";
                        lGameProgress.Text = "Downloading " + name + ": " + (got / 1048576) + " MB of " + (total > 0 ? (total / 1048576).ToString() : "?") + " MB (" + mbps.ToString("0.0") + " MB/s)" + left;
                    }));
                }
                catch (OperationCanceledException) { err = "Download stopped."; }
                catch (Exception e) { err = e.Message; }
                UI(() =>
                {
                    if (err != null) { SetBusy(false); RefreshGame(); lGameProgress.Text = "Download failed: " + err; Warn("The download didn't finish:\n" + err + "\n\nCheck your internet and try again. Or download it yourself from mx-bikes.com (Downloads page) and use \"I already downloaded the installer\"."); return; }
                    RunGameInstaller(file, true);
                });
            }) { IsBackground = true }.Start();
        }

        static string Mins(double secs) { return secs < 90 ? (int)secs + " sec" : (int)(secs / 60) + " min"; }

        static string LatestGameUrl()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(GameDownloadsPage); req.UserAgent = "Mozilla/5.0 MXB-Server-Manager-Setup"; req.Timeout = 20000;
                using (var resp = req.GetResponse()) using (var rd = new StreamReader(resp.GetResponseStream()))
                {
                    var m = Regex.Match(rd.ReadToEnd(), "href=\"(downloads/mxbikes-[^\"]+\\.exe)\"", RegexOptions.IgnoreCase);
                    if (m.Success) return new Uri(new Uri(GameDownloadsPage), m.Groups[1].Value).ToString();
                }
            }
            catch { }
            return GameFallbackUrl;
        }

        void Download(string url, string dest, Action<long, long> progress)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "Mozilla/5.0 MXB-Server-Manager-Setup"; req.Timeout = 30000; req.ReadWriteTimeout = 60000; req.AllowAutoRedirect = true;
            using (var resp = req.GetResponse())
            {
                long total = resp.ContentLength;
                if (total > 0 && File.Exists(dest) && new FileInfo(dest).Length == total) { progress(total, total); return; }   // already downloaded
                string tmp = dest + ".part";
                using (var s = resp.GetResponseStream())
                using (var fs = File.Create(tmp))
                {
                    var buf = new byte[1 << 17]; long got = 0; int n; var last = DateTime.MinValue;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (cancelDownload) throw new OperationCanceledException();
                        fs.Write(buf, 0, n); got += n;
                        if ((DateTime.Now - last).TotalMilliseconds > 250) { progress(got, total); last = DateTime.Now; }
                    }
                    if (total > 0 && got != total) throw new IOException("the download was cut off (" + got + " of " + total + " bytes)");
                }
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
                progress(total, total);
            }
        }

        void PickInstaller()
        {
            using (var d = new OpenFileDialog { Title = "Find the MX Bikes installer you downloaded (mxbikes-beta….exe)", Filter = "MX Bikes installer (mxbikes*.exe)|mxbikes*.exe|Programs (*.exe)|*.exe", InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") })
                if (d.ShowDialog(this) == DialogResult.OK) { SetBusy(true); RunGameInstaller(d.FileName, false); }
        }

        void PickExistingGame()
        {
            using (var d = new FolderBrowserDialog { Description = "Choose the folder that has mxbikes.exe in it (the beta from mx-bikes.com, NOT the Steam folder)" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (!File.Exists(Path.Combine(d.SelectedPath, "mxbikes.exe"))) { Warn("There's no mxbikes.exe in that folder."); return; }
                string steam; string sg = FindSteamGame(out steam);
                if (sg != null && string.Equals(Path.GetFullPath(sg).TrimEnd('\\'), Path.GetFullPath(d.SelectedPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                    && MessageBox.Show(this, "That's your Steam game folder. Running the server from it can break Steam updates, so it's better to use a separate copy from mx-bikes.com.\n\nUse it anyway?", "Steam folder", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                string oldManager = Path.Combine(ServerDir, "manager");
                tServer.Text = d.SelectedPath;
                if (!managerEdited || string.Equals(ManagerDir, oldManager, StringComparison.OrdinalIgnoreCase)) { managerEdited = false; SetManager(Path.Combine(d.SelectedPath, "manager")); }
                RefreshGame();
            }
        }

        void RunGameInstaller(string file, bool downloaded)
        {
            try { Directory.CreateDirectory(ServerDir); Clipboard.SetText(ServerDir); } catch { }
            lGameProgress.Text = "The MX Bikes installer is open. Finish it, then close it.";
            MessageBox.Show(this,
                "The MX Bikes installer will open now.\n\n" +
                "1.  Where it says \"Destination folder\", delete what's there and paste this folder (press Ctrl+V, it's already copied):\n\n      " + ServerDir + "\n\n" +
                "2.  Click Install and wait until it's done.\n" +
                "3.  Close the MX Bikes installer. Don't start the game from it.\n\n" +
                "This setup will continue by itself afterwards.", "Install MX Bikes", MessageBoxButtons.OK, MessageBoxIcon.Information);
            new Thread(() =>
            {
                string err = null;
                try
                {
                    var p = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(file) });
                    if (p != null) p.WaitForExit();
                    Thread.Sleep(1500);
                }
                catch (Win32Exception) { err = "The installer was cancelled."; }
                catch (Exception e) { err = e.Message; }
                UI(() => AfterGameInstaller(file, downloaded, err));
            }) { IsBackground = true }.Start();
        }

        void AfterGameInstaller(string file, bool downloaded, string err)
        {
            SetBusy(false); pGame.Visible = false;
            if (!GameInstalled)
            {
                // maybe it went into a sub folder (e.g. "...\MX Bikes")
                try
                {
                    var hit = Directory.GetDirectories(ServerDir).FirstOrDefault(d => File.Exists(Path.Combine(d, "mxbikes.exe")));
                    if (hit != null && MessageBox.Show(this, "MX Bikes was installed in:\n" + hit + "\n\nUse that as the server folder?", "Found it", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    { tServer.Text = hit; }
                }
                catch { }
            }
            RefreshGame();
            if (GameInstalled)
            {
                lGameProgress.Text = "✓  Done.";
                if (downloaded && cDeleteDl.Checked) try { File.Delete(file); } catch { }
            }
            else
            {
                lGameProgress.Text = err ?? "MX Bikes wasn't found in the server folder.";
                if (MessageBox.Show(this, "MX Bikes wasn't found in " + ServerDir + ".\n\nDid you install it into a different folder? Click Yes to pick that folder, or No to try the installer again.", "Not found", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    PickExistingGame();
            }
        }

        // ------------------------------------------------------------------ settings
        Page SettingsPage()
        {
            var f = Flow();
            tAdmin = new TextBox { Text = ReadConfigOr("DefaultAdmin", "Admin") };
            tPublic = new TextBox { Text = ReadConfigOr("PublicPort", "54211") };
            tGame = new TextBox { Text = ReadConfigOr("InternalPort", "54212") };
            tWeb = new TextBox { Text = ReadConfigOr("WebPort", "8770") };
            f.Controls.Add(Field("Your admin name", tAdmin, "Shown in chat when you kick or ban someone, e.g. \"was kicked by Admin\". You can change it any time."));
            f.Controls.Add(H("Ports"));
            f.Controls.Add(P("You can leave these as they are. Only change them if something else on your PC already uses them.", 9.75f, FontStyle.Regular, Muted, 6));
            f.Controls.Add(Row(Field("Public port (UDP)", tPublic, "Players and playit.gg connect here"), Field("Game port (UDP)", tGame, "Used inside this PC"), Field("Control panel port", tWeb, "Web page on this PC only")));
            cFirewall = new CheckBox { Text = "Allow the server through Windows Firewall (Windows will ask for permission)", Checked = true, AutoSize = true, Margin = new Padding(0, 10, 0, 4) };
            f.Controls.Add(cFirewall);
            return new Page { Nav = "Settings", Title = "A few settings", Sub = "The defaults work for almost everyone", Body = f, CanLeave = CheckSettings };
        }

        string ReadConfigOr(string key, string def)
        {
            string v = null;
            try { if (tManager != null && File.Exists(Path.Combine(ManagerDir, "config.json"))) v = ReadConfigValue(ManagerDir, key); } catch { }
            return string.IsNullOrEmpty(v) ? def : v;
        }

        int Port(TextBox t) { int v; return int.TryParse(t.Text.Trim(), out v) && v >= 1024 && v <= 65535 ? v : -1; }

        bool CheckSettings()
        {
            if (tAdmin.Text.Trim().Length == 0) tAdmin.Text = "Admin";
            int a = Port(tPublic), b = Port(tGame), c = Port(tWeb);
            if (a < 0 || b < 0 || c < 0) { Warn("Ports must be numbers between 1024 and 65535."); return false; }
            if (a == b) { Warn("The public port and the game port must be different."); return false; }
            return true;
        }

        // ------------------------------------------------------------------ playit / connecting
        Page PlayitPage()
        {
            var f = Flow();
            f.Controls.Add(P("Your internet router blocks other people from reaching your PC. Set up playit (always works), and the manager also tries to open your router automatically.", 10.5f));

            var a = Flow(); a.Width = W - 24;
            a.Controls.Add(P("Option A: playit.gg (easiest, free, no router changes)", 11f, FontStyle.Bold, Accent, 4));
            lPlayit = P("", 10f, FontStyle.Bold, null, 6);
            a.Controls.Add(lPlayit);
            a.Controls.Add(Row(Btn("1. Install playit", delegate { InstallPlayit(); }, true), Btn("2. Open playit.gg", delegate { Open("https://playit.gg/account/tunnels"); }), Btn("Check again", delegate { CheckPlayit(); })));
            a.Controls.Add(P("After installing, playit opens a web page. Sign up or log in and link (\"claim\") this PC. Then on playit.gg:", 9.75f, FontStyle.Regular, null, 4));
            playitSteps = P("", 9.75f, FontStyle.Regular, null, 6);
            a.Controls.Add(playitSteps);
            f.Controls.Add(Box(a, Color.FromArgb(255, 246, 236)));

            var b = Flow(); b.Width = W - 24;
            b.Controls.Add(P("Option B: the in-game server list (automatic on most routers)", 11f, FontStyle.Bold, null, 4));
            b.Controls.Add(P("The manager opens the ports on your router by itself (UPnP), so players can also click your server in the in-game list. Most home routers allow this. The manager's Dashboard tells you if yours did. Only if it says it couldn't:", 9.75f, FontStyle.Regular, null, 4));
            lLan = P("", 9.75f, FontStyle.Regular, null, 6);
            b.Controls.Add(lLan);
            b.Controls.Add(Row(Btn("How do I port forward?", delegate { Open("https://portforward.com/router.htm"); })));
            f.Controls.Add(Box(b, Color.FromArgb(240, 244, 250)));

            f.Controls.Add(P("Good to know: the in-game server list always shows your home internet address. Players who click your server there only get in with Option B. With only playit, players have to connect with the playit address instead.", 9.5f, FontStyle.Italic, Muted, 6));
            return new Page { Nav = "Let players join", Title = "Let players join", Sub = "playit.gg or port forwarding", Body = f, OnShow = () => { CheckPlayit(); FillConnectText(); } };
        }
        Label playitSteps;

        void FillConnectText()
        {
            int pub = Port(tPublic), game = Port(tGame);
            playitSteps.Text = "1.  Click \"Add Tunnel\".\n2.  Tunnel type: UDP.  Local address: 127.0.0.1.  Local port: " + pub + ".\n3.  Click Add. playit shows your address, something like  name.gl.at.ply.gg:12345.\n4.  Paste that address into the manager (Dashboard → Player join kit). It makes a join file and a message to send your players.";
            string ip = LanIp();
            lLan.Text = "turn on UPnP in your router's settings, or forward UDP ports " + pub + " to " + game + " to this PC" + (ip != null ? " (" + ip + ")" : "") + ".\nSome internet providers don't allow any of this (called CG-NAT). Then players just use the playit address.";
        }

        static string LanIp()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var ip = ni.GetIPProperties();
                    if (!ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                    var a = ip.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                    if (a != null) return a.Address.ToString();
                }
            }
            catch { }
            return null;
        }

        static bool PlayitInstalled()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (File.Exists(Path.Combine(pf, @"playit_gg\bin\playit.exe")) || File.Exists(Path.Combine(pf, @"playit_gg\bin\playitd.exe"))) return true;
            try { using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\playitd")) if (k != null) return true; } catch { }
            return false;
        }

        void CheckPlayit()
        {
            bool ok = PlayitInstalled();
            lPlayit.Text = ok ? "✓  playit is installed on this PC. Make sure you've added the UDP tunnel below." : "playit isn't installed yet.";
            lPlayit.ForeColor = ok ? Good : Color.FromArgb(40, 44, 52);
        }

        void InstallPlayit()
        {
            if (PlayitInstalled() && MessageBox.Show(this, "playit is already installed. Install it again?", "playit", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            SetBusy(true); lPlayit.Text = "Downloading playit…"; lPlayit.ForeColor = Muted;
            new Thread(() =>
            {
                string err = null;
                try
                {
                    string dir = Path.Combine(Path.GetTempPath(), "mxb-setup"); Directory.CreateDirectory(dir);
                    string msi = Path.Combine(dir, "playit-windows-x86_64-signed.msi");
                    Download(PlayitMsiUrl, msi, (g, t) => UI(() => lPlayit.Text = "Downloading playit… " + (t > 0 ? (g * 100 / t) + "%" : (g / 1024) + " KB")));
                    UI(() => lPlayit.Text = "Installing playit. Follow its window…");
                    var p = Process.Start(new ProcessStartInfo("msiexec.exe", "/i \"" + msi + "\"") { UseShellExecute = true });
                    if (p != null) p.WaitForExit();
                }
                catch (Win32Exception) { err = "The playit install was cancelled."; }
                catch (Exception e) { err = e.Message; }
                UI(() =>
                {
                    SetBusy(false); CheckPlayit();
                    if (err != null) { Warn("Couldn't install playit: " + err + "\n\nYou can get it from playit.gg/download instead."); Open("https://playit.gg/download"); }
                    else if (PlayitInstalled()) MessageBox.Show(this, "playit is installed.\n\nIf a playit web page opened, log in and link this PC. Then click \"2. Open playit.gg\" and add the UDP tunnel as shown.", "playit", MessageBoxButtons.OK, MessageBoxIcon.Information);
                });
            }) { IsBackground = true }.Start();
        }

        // ------------------------------------------------------------------ install
        Page InstallPage()
        {
            var f = Flow();
            lSummary = P("", 10f);
            f.Controls.Add(lSummary);
            log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = W, Height = 190, BackColor = Color.FromArgb(248, 249, 250), Font = new Font("Consolas", 9f), Margin = new Padding(0, 6, 0, 0) };
            f.Controls.Add(log);
            return new Page
            {
                Nav = "Install", Title = "Ready to install", Sub = "Click Install to finish", Body = f, NextText = "Install",
                OnShow = () =>
                {
                    log.Clear();
                    lSummary.Text = "Server folder:\n    " + ServerDir + (GameInstalled ? "   ✓ MX Bikes found" : "   (MX Bikes not installed yet)") +
                        "\nManager folder:\n    " + ManagerDir +
                        "\nAdmin name: " + tAdmin.Text.Trim() + "     Ports: " + Port(tPublic) + " / " + Port(tGame) + "     Panel: http://127.0.0.1:" + Port(tWeb) +
                        "\n" + (cFirewall.Checked ? "Will open the Windows Firewall for the server." : "Won't change the Windows Firewall.") +
                        (cDesktop.Checked ? "\nWill add a desktop shortcut." : "");
                    if (installed) Go(pages.Count - 1);
                },
                CanLeave = () => { if (installed) return true; RunInstall(); return false; }
            };
        }

        void Log(string s) { UI(() => { log.AppendText(s + Environment.NewLine); }); }

        void RunInstall()
        {
            if (!CloseRunningManager()) return;
            SetBusy(true); bNext.Text = "Installing…";
            string server = ServerDir, mgr = ManagerDir, admin = tAdmin.Text.Trim();
            int pub = Port(tPublic), game = Port(tGame), web = Port(tWeb);
            bool fw = cFirewall.Checked, desk = cDesktop.Checked, start = cStartMenu.Checked, withPlugin = WithPlugin;
            new Thread(() =>
            {
                string err = null;
                try
                {
                    Log("Copying the manager files to " + mgr + " …");
                    int n = CopyTree(payload, mgr);
                    Log("  " + n + " files copied.");

                    Log("Saving settings (config.json) …");
                    WriteConfig(mgr, server, admin, pub, game, web, withPlugin);

                    if (withPlugin)
                    {
                        Log("Installing the in-game plugin …");
                        string pm; bool pok = InstallPlugin(out pm);
                        Log("  " + pm.Replace("\n", " "));
                        if (!pok) Log("  The manager installs it by itself once it's available (Settings → In-game Plugin).");
                    }

                    string launcher = Path.Combine(mgr, "MXB Manager.exe");
                    if (desk || start) Log("Making shortcuts …");
                    if (desk) MakeShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "MXB Server Manager.lnk"), launcher, mgr, "Open the MX Bikes server manager");
                    if (start)
                    {
                        string sm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "MXB Server Manager");
                        Directory.CreateDirectory(sm);
                        MakeShortcut(Path.Combine(sm, "MXB Server Manager.lnk"), launcher, mgr, "Open the MX Bikes server manager");
                        MakeShortcut(Path.Combine(sm, "Server folder.lnk"), server, server, "The MX Bikes server files");
                    }

                    if (fw)
                    {
                        Log("Opening the Windows Firewall for UDP " + pub + "-" + game + " (click Yes when Windows asks) …");
                        Log(Firewall(Path.Combine(server, "mxbikes.exe"), Path.Combine(mgr, "MxbManager.exe"), pub, game));
                    }
                    Log("");
                    Log("All done!");
                }
                catch (Exception e) { err = e.Message; Log("ERROR: " + e.Message); }
                UI(() =>
                {
                    SetBusy(false);
                    if (err != null) { bNext.Text = "Try again"; Warn("Something went wrong:\n" + err + "\n\nIf a file is in use, close the MXB Server Manager window and click Try again."); return; }
                    installed = true; Go(cur + 1);
                });
            }) { IsBackground = true }.Start();
        }

        bool CloseRunningManager()
        {
            var ps = Process.GetProcessesByName("MxbManager");
            if (ps.Length == 0) return true;
            if (MessageBox.Show(this, "The MXB Server Manager is running. It has to close so it can be updated.\n\nThe game server keeps running. Close the manager now?", "Close the manager", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return false;
            // ask it to quit properly (bans are written to the blacklist, router ports closed); older versions: close its window
            try { using (var ev = EventWaitHandle.OpenExisting("MxbManager.Quit")) ev.Set(); } catch { }
            foreach (var p in ps)
            {
                try { if (!p.WaitForExit(8000)) { p.CloseMainWindow(); if (!p.WaitForExit(4000)) { p.Kill(); p.WaitForExit(3000); } } } catch { }
            }
            Thread.Sleep(500);
            return true;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool DeleteFile(string path);

        static readonly string[] KeepFiles = { "config.json", "players.json", "stats.json" };
        static int CopyTree(string from, string to)
        {
            int n = 0;
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from))
            {
                string name = Path.GetFileName(f);
                if (KeepFiles.Contains(name, StringComparer.OrdinalIgnoreCase) && File.Exists(Path.Combine(to, name))) continue;
                string dest = Path.Combine(to, name);
                for (int i = 0; ; i++)
                {
                    try { File.Copy(f, dest, true); break; }
                    catch (IOException) { if (i >= 10) throw; Thread.Sleep(500); }
                }
                DeleteFile(dest + ":Zone.Identifier");   // installed files shouldn't keep the zip's "downloaded from the internet" mark
                n++;
            }
            foreach (var d in Directory.GetDirectories(from)) n += CopyTree(d, Path.Combine(to, Path.GetFileName(d)));
            return n;
        }

        static void WriteConfig(string mgr, string server, string admin, int pub, int game, int web, bool withPlugin)
        {
            string path = Path.Combine(mgr, "config.json");
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, object> c = null;
            if (File.Exists(path)) { try { c = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(path)); File.Copy(path, path + ".bak", true); } catch { } }
            if (c == null) c = new Dictionary<string, object>();
            c["ServerDir"] = server;
            c["ServerExe"] = "mxbikes.exe";
            c["PublicPort"] = pub;
            c["InternalPort"] = game;
            c["WebPort"] = web;
            c["DefaultAdmin"] = admin;
            c["AutoStartServer"] = false;    // the manager never starts the server by itself; click Start
            if (!c.ContainsKey("OpenBrowser")) c["OpenBrowser"] = true;
            // the in-game plugin: "Wanted" makes the manager install it once it's released
            var pl = c.ContainsKey("Plugin") ? c["Plugin"] as Dictionary<string, object> : null;
            if (pl == null) pl = new Dictionary<string, object>();
            pl["Wanted"] = withPlugin;
            if (withPlugin) pl["Enabled"] = true;
            c["Plugin"] = pl;
            File.WriteAllText(path, js.Serialize(c));
        }

        static void MakeShortcut(string lnk, string target, string workDir, string desc)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object sh = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
            Type st = sc.GetType();
            st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
            st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
            st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { desc });
            if (File.Exists(target)) st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
            st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }

        static string ShortcutTarget(string lnk)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                return (string)sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null);
            }
            catch { return null; }
        }

        static string Firewall(string gameExe, string managerExe, int pub, int game)
        {
            string cmd = Path.Combine(Path.GetTempPath(), "mxb-setup-firewall.cmd");
            File.WriteAllText(cmd,
                "@echo off\r\n" +
                "netsh advfirewall firewall delete rule name=\"MXB Server (UDP ports)\" >nul 2>&1\r\n" +
                "netsh advfirewall firewall add rule name=\"MXB Server (UDP ports)\" dir=in action=allow protocol=UDP localport=" + pub + "," + game + " >nul\r\n" +
                "netsh advfirewall firewall delete rule name=\"MXB Server (game)\" >nul 2>&1\r\n" +
                "netsh advfirewall firewall add rule name=\"MXB Server (game)\" dir=in action=allow program=\"" + gameExe + "\" >nul\r\n" +
                "netsh advfirewall firewall delete rule name=\"MXB Server (manager)\" >nul 2>&1\r\n" +
                "netsh advfirewall firewall add rule name=\"MXB Server (manager)\" dir=in action=allow program=\"" + managerExe + "\" >nul\r\n");
            try
            {
                var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + cmd + "\"") { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                p.WaitForExit();
                return p.ExitCode == 0 ? "  Firewall rules added." : "  The firewall command finished with code " + p.ExitCode + ". Windows may ask to allow the server the first time it starts.";
            }
            catch (Win32Exception) { return "  Skipped (permission was not given). Windows will ask to allow the server the first time it starts. Click Allow."; }
            finally { try { File.Delete(cmd); } catch { } }
        }

        // ------------------------------------------------------------------ done
        Page DonePage()
        {
            var f = Flow();
            lDoneTitle = P("Your MX Bikes server is set up.", 12f, FontStyle.Bold, Good);
            f.Controls.Add(lDoneTitle);
            var pf = Flow(); donePlugin = pf; pf.Visible = false;
            pf.Controls.Add(P("Start MX Bikes from Steam like normal. On servers that use the MXB Server Manager, press F8 for the in-game menu. Kick and ban notices, and joining through playit from the server list, work by themselves.\n\nTo remove the plugin, delete " + PluginFile + " from your Steam MX Bikes plugins folder."));
            f.Controls.Add(pf);
            var sf = Flow(); doneServer = sf; f.Controls.Add(sf);
            f = sf;
            f.Controls.Add(H("How to run your server"));
            f.Controls.Add(P("1.  Open \"MXB Server Manager\" (desktop or Start menu). The control panel opens in its own window.\n2.  Click Start in the panel. The MX Bikes server window opens: choose your track and event settings there and start the event.\n3.  Keep the manager running while people play. Closing the panel window keeps it running in the tray (by the clock).\n4.  Tell your players how to join: on the Dashboard, open \"Player join kit\", paste your playit address, then send players the join file and the message it makes."));
            f.Controls.Add(H("What your players need"));
            f.Controls.Add(P("•  MX Bikes on Steam, up to date (same version as your server).\n•  Any custom tracks or bikes your server uses.\n•  To join with the playit address: the join file from the manager (one double-click). MX Bikes has no \"join by address\" button.\n•  If the Dashboard says the in-game server list works, players can also just click your server there."));
            f.Controls.Add(H("Joining your own server"));
            f.Controls.Add(P("Start MX Bikes from Steam like normal and join your server (from the server list if you port forwarded, or with your playit address)."));
            f.Controls.Add(H("Updating later"));
            f.Controls.Add(P("Run this setup again any time. Your settings, players, bans and stats are kept. The manager can check for new versions: Settings → Updates & About."));
            f.Controls.Add(H("Need help?"));
            f.Controls.Add(P("Made by Aidyn. Join the Discord server for help, updates and to share your server, or email " + Program.Email + "."));
            f.Controls.Add(Row(Btn("Join the Discord", delegate { Open(Program.DiscordUrl); }), Btn("GitHub", delegate { Open(Program.GitHubUrl); }), Btn("Email", delegate { Open("mailto:" + Program.Email); })));
            cRunNow = new CheckBox { Text = "Open the MXB Server Manager now", Checked = true, AutoSize = true, Margin = new Padding(0, 10, 0, 0), Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
            f.Controls.Add(cRunNow);
            return new Page
            {
                Nav = "Done", Title = "All done!", Sub = "Enjoy your server", Body = (Control)doneServer.Parent, NextText = "Finish",
                OnShow = () =>
                {
                    bool m = ManagerMode;
                    doneServer.Visible = m; donePlugin.Visible = !m; cRunNow.Visible = m;
                    if (!m) cRunNow.Checked = false;
                    lDoneTitle.Text = m ? "Your MX Bikes server is set up." : pluginInstalled ? "The in-game plugin is installed." : "Nothing was installed.";
                    lDoneTitle.ForeColor = !m && !pluginInstalled ? Bad : Good;
                }
            };
        }

        void Finish()
        {
            if (cRunNow.Checked && ManagerMode)
            {
                string l = Path.Combine(ManagerDir, "MXB Manager.exe");
                try { Process.Start(new ProcessStartInfo(File.Exists(l) ? l : Path.Combine(ManagerDir, "MxbManager.exe")) { WorkingDirectory = ManagerDir, UseShellExecute = true }); }
                catch (Exception e) { Warn("Couldn't open the manager: " + e.Message); }
            }
            Close();
        }
    }
}
