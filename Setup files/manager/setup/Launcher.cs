// "MXB Manager.exe": the one thing people double-click.
// Starts the manager (which opens the control panel in the browser). It never starts the game server:
// click Start in the panel for that. If the manager is already running it just opens the panel again.
using System;
using System.Diagnostics;
using System.IO;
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
            foreach (var p in Process.GetProcessesByName("MxbManager"))
            {
                bool same = false;
                try { same = string.Equals(Path.GetFullPath(p.MainModule.FileName), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase); } catch { same = true; }
                if (!same) continue;
                // already running: just bring the control panel up again
                try { Process.Start(new ProcessStartInfo("http://127.0.0.1:" + WebPort(dir) + "/") { UseShellExecute = true }); } catch { }
                return;
            }
            try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = true }); }
            catch (Exception e) { MessageBox.Show("Couldn't start the manager: " + e.Message, "MXB Server Manager", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        static int WebPort(string dir)
        {
            try
            {
                var m = Regex.Match(File.ReadAllText(Path.Combine(dir, "config.json")), "\"WebPort\"\\s*:\\s*(\\d+)");
                if (m.Success) return int.Parse(m.Groups[1].Value);
            }
            catch { }
            return 8770;
        }
    }
}
