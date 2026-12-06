// "MXB Manager.exe": the one thing people double-click.
// Starts the manager (which opens the control panel in its own window). It never starts the game server:
// click Start in the panel for that. If the manager is already running it just brings the control panel up again.
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace MxbLauncher
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string exe = Path.Combine(dir, "MxbManager.exe");
            if (!File.Exists(exe))
            {
                MessageBox.Show("MxbManager.exe wasn't found next to this launcher:\n" + dir + "\n\nRun the setup again to repair it.", "MXB Server Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            string cfg = "";
            try { cfg = File.ReadAllText(Path.Combine(dir, "config.json")); } catch { }
            int port = 8770;
            var m = Regex.Match(cfg, "\"WebPort\"\\s*:\\s*(\\d+)");
            if (m.Success) port = int.Parse(m.Groups[1].Value);

            foreach (var p in Process.GetProcessesByName("MxbManager"))
            {
                bool same = false;
                try { same = string.Equals(Path.GetFullPath(p.MainModule.FileName), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase); } catch { same = true; }
                if (!same) continue;
                // already running: ask it to bring its window up; fall back to the browser
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/ui/show");
                    req.Timeout = 4000; req.Proxy = null;
                    using (req.GetResponse()) { }
                }
                catch { try { Process.Start(new ProcessStartInfo("http://127.0.0.1:" + port + "/") { UseShellExecute = true }); } catch { } }
                return;
            }
            try
            {
                // the manager opens its own console window unless "run in the background" is on
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = true });
            }
            catch (Exception e) { MessageBox.Show("Couldn't start the manager: " + e.Message, "MXB Server Manager", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }
}
