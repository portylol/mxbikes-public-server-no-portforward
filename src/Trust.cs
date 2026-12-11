// Checks a download before it is used: its SHA-256 against the release's SHA256SUMS.txt, and its Windows
// code signature (Authenticode). Shared by the manager (Update now) and the setup (playit installer).
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MxbShared
{
    public static class Trust
    {
        /// <summary>SHA-256 of a file, lower-case hex.</summary>
        public static string Sha256(string file)
        {
            using (var s = File.OpenRead(file)) using (var h = SHA256.Create())
            {
                var sb = new StringBuilder();
                foreach (byte b in h.ComputeHash(s)) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>The hash a SHA256SUMS.txt lists for a file name ("hash  name" or "hash *name" lines), or null.</summary>
        public static string HashFromSums(string sums, string name)
        {
            foreach (var raw in (sums ?? "").Split('\n'))
            {
                string l = raw.Trim(); if (l.Length < 66) continue;
                int sp = l.IndexOf(' '); if (sp != 64) continue;
                string n = l.Substring(sp).Trim().TrimStart('*');
                if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return l.Substring(0, 64).ToLowerInvariant();
            }
            return null;
        }

        // ---- Authenticode, through Windows' own WinVerifyTrust (the same check Explorer's "Digital Signatures" tab does)
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FileInfo { public uint cbStruct; public string path; public IntPtr hFile; public IntPtr known; }
        [StructLayout(LayoutKind.Sequential)]
        struct TrustData
        {
            public uint cbStruct; public IntPtr policy, sip; public uint ui, revocation, unionChoice; public IntPtr file;
            public uint stateAction; public IntPtr state, url; public uint provFlags, uiContext; public IntPtr settings;
        }
        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);
        static Guid GenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        /// <summary>True when the file carries a valid code signature that Windows trusts.</summary>
        public static bool Signed(string file)
        {
            if (!File.Exists(file)) return false;
            var fi = new FileInfo { cbStruct = (uint)Marshal.SizeOf(typeof(FileInfo)), path = file };
            IntPtr pfi = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(FileInfo)));
            try
            {
                Marshal.StructureToPtr(fi, pfi, false);
                var d = new TrustData { cbStruct = (uint)Marshal.SizeOf(typeof(TrustData)), ui = 2 /* no UI */, revocation = 0, unionChoice = 1 /* file */, file = pfi, stateAction = 0 };
                return WinVerifyTrust(IntPtr.Zero, ref GenericVerifyV2, ref d) == 0;
            }
            catch { return false; }
            finally { Marshal.DestroyStructure(pfi, typeof(FileInfo)); Marshal.FreeHGlobal(pfi); }
        }

        /// <summary>The name the file is signed with (the certificate's subject), or null.</summary>
        public static string Signer(string file)
        {
            try { return new X509Certificate2(X509Certificate.CreateFromSignedFile(file)).GetNameInfo(X509NameType.SimpleName, false); }
            catch { return null; }
        }
    }
}
