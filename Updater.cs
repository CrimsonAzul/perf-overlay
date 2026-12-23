// Updater - the same file in Wi-Fi Overlay, Perf Overlay and TuneDeck.
// Once a day the program starts a second copy of itself that asks GitHub for the newest release, shows a small window if there is one, and closes again.
// Nothing is downloaded before the user says yes, and nothing about the PC or the user is sent.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

static class Updater
{
    static string name, title, repo, quitEvent; static System.Threading.Timer timer;
#if UPDATETEST
    static readonly string Api = Environment.GetEnvironmentVariable("UPDATE_API"), Site = Api, Answer = Environment.GetEnvironmentVariable("UPDATE_ANSWER");       // only in test builds
#else
    const string Api = "https://api.github.com", Site = "https://github.com"; static readonly string Answer = null;
#endif
    static string Exe { get { return Assembly.GetExecutingAssembly().Location; } }
    static string Ini { get { return Path.Combine(Path.GetDirectoryName(Exe), "updates.ini"); } }
    public static Version Current { get { return Three(Assembly.GetExecutingAssembly().GetName().Version); } }
    static Version Three(Version v) { return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }

    // ---------- in the program itself ----------
    // programName: the .exe without its ending; shownName: how the user knows it; quitEventName: the named event that makes the running program close properly
    public static void Setup(string programName, string shownName, string repository, string quitEventName) { name = programName; title = shownName; repo = repository; quitEvent = quitEventName; }
    public static bool Enabled { get { return Get("check") != "0"; } set { Set("check", value ? "1" : "0"); } }

    public static void Begin(string restartArguments)
    {
        again = restartArguments; timer = new System.Threading.Timer(delegate
        {
            try { File.Delete(Exe + ".old"); } catch (IOException) { } catch (UnauthorizedAccessException) { }       // the version before the last update
            DateTime last; if (Enabled && !(DateTime.TryParse(Get("last"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out last) && (DateTime.UtcNow - last).TotalHours < 20)) Look(false);
        }, null, 30000, 3600000);
    }
    static string again = "";
    public static void Look(bool asked) { try { Process.Start(new ProcessStartInfo(Exe, "--check-updates " + Process.GetCurrentProcess().Id + (asked ? " --asked" : "") + " --again \"" + again.Replace("\"", "'") + "\"") { UseShellExecute = false }).Dispose(); } catch (Exception) { } }

    static Dictionary<string, string> Read() { var d = new Dictionary<string, string>(); try { foreach (var l in File.ReadAllLines(Ini)) { int i = l.IndexOf('='); if (i > 0) d[l.Substring(0, i)] = l.Substring(i + 1); } } catch (IOException) { } catch (UnauthorizedAccessException) { } return d; }
    static string Get(string k) { string v; return Read().TryGetValue(k, out v) ? v : ""; }
    static void Set(string k, string v) { var d = Read(); d[k] = v; try { File.WriteAllLines(Ini, d.Select(p => p.Key + "=" + p.Value)); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    // ---------- the second copy ----------
    public static bool Handle(string[] args)              // true = this was the second copy, and it is done
    {
        int i = Array.IndexOf(args, "--check-updates"); if (i < 0) return false;
        int pid; int.TryParse(i + 1 < args.Length ? args[i + 1] : "", out pid); bool asked = args.Contains("--asked"); int a = Array.IndexOf(args, "--again"); if (a >= 0 && a + 1 < args.Length) again = args[a + 1].Replace("'", "\"");
        bool first; using (new Mutex(true, @"Local\" + name + "Update", out first)) if (first) Check(pid, asked);
        return true;
    }

    public sealed class Release { public Version Version; public string Notes = "", Url, Digest = ""; public int Size; }

    // The newest release that has our program in it. Anything that doesn't look right is ignored.
    public static Release Newest(string json, string repository, string file, string site)
    {
        Release best = null; var all = new JavaScriptSerializer { MaxJsonLength = 4000000 }.DeserializeObject(json) as object[]; if (all == null) return null;
        foreach (var r in all.OfType<Dictionary<string, object>>())
        {
            Version v; object x; if (r.TryGetValue("draft", out x) && Equals(x, true)) continue;
            if (!r.TryGetValue("tag_name", out x) || !Version.TryParse(Convert.ToString(x).TrimStart('v', 'V'), out v) || !r.TryGetValue("assets", out x) || !(x is object[])) continue;
            v = Three(v); if (best != null && v <= best.Version) continue;
            foreach (var f in ((object[])x).OfType<Dictionary<string, object>>())
            {
                object n, u, s, d; if (!f.TryGetValue("name", out n) || !file.Equals(n as string, StringComparison.OrdinalIgnoreCase) || !f.TryGetValue("browser_download_url", out u) || !f.TryGetValue("size", out s) || !(s is int)) continue;
                if (!Convert.ToString(u).StartsWith(site + "/CrimsonAzul/" + repository + "/releases/download/", StringComparison.OrdinalIgnoreCase) || (int)s < 1000 || (int)s > 50000000) continue;
                object body; r.TryGetValue("body", out body); f.TryGetValue("digest", out d);
                best = new Release { Version = v, Url = (string)u, Size = (int)s, Digest = d as string ?? "", Notes = Plain(body as string) }; break;
            }
        }
        return best;
    }
    static string Plain(string s) { s = Regex.Replace(s ?? "", @"(?m)^#+\s*|\*\*|`", "").Replace("\r", "").Trim(); if (s.Length > 1500) s = s.Substring(0, 1500) + "..."; return s.Replace("\n", "\r\n"); }

    static HttpWebRequest Ask(string url)
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;        // TLS 1.2
        var r = (HttpWebRequest)WebRequest.Create(url); r.UserAgent = name + " updater"; r.Timeout = r.ReadWriteTimeout = 20000; return r;
    }
    static byte[] Fetch(string url, int most, Action<int> progress)
    {
        using (var a = Ask(url).GetResponse()) using (var s = a.GetResponseStream()) using (var m = new MemoryStream())
        {
            var b = new byte[65536]; int n; while ((n = s.Read(b, 0, b.Length)) > 0) { m.Write(b, 0, n); if (m.Length > most) throw new InvalidDataException("The download is larger than it should be."); if (progress != null) progress((int)m.Length); }
            return m.ToArray();
        }
    }

    [DllImport("shell32")] static extern int SHQueryUserNotificationState(out int state);
    static bool Busy() { int s; return SHQueryUserNotificationState(out s) == 0 && s >= 1 && s <= 4; }      // a full-screen game, a presentation, or nobody at the PC
    static bool Alive(int pid) { try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; } catch (Exception) { return false; } }

    static void Check(int pid, bool asked)
    {
        Release r;
        try { r = Newest(Encoding.UTF8.GetString(Fetch(Api + "/repos/CrimsonAzul/" + repo + "/releases?per_page=10", 4000000, null)), repo, name + ".exe", Site); }
        catch (Exception e) { if (asked) Say("GitHub couldn't be reached, so there's no telling whether a new version is out.\n\n" + e.Message); return; }
        Set("last", DateTime.UtcNow.ToString("s", CultureInfo.InvariantCulture));
        if (r == null || r.Version <= Current) { if (asked) Say("You have the newest version, " + Current + "."); return; }
        if (!asked) { if (Get("skip") == r.Version.ToString()) return; while (Busy()) { Thread.Sleep(30000); if (!Alive(pid)) return; } }
        Application.EnableVisualStyles(); Application.Run(new Popup(r, pid));
    }
    static void Say(string text) { if (Answer == null) MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.None, MessageBoxDefaultButton.Button1, MessageBoxOptions.DefaultDesktopOnly); else File.WriteAllText(Exe + ".said.txt", text); }

    // Downloads and checks the new version, closes the running one, swaps the files and starts the new one. The old one stays usable whatever goes wrong.
    static void Install(Release r, int pid, Action<string> tell)
    {
        string fresh = Exe + ".new", old = Exe + ".old";
        try
        {
            tell("Downloading..."); var data = Fetch(r.Url, r.Size, n => tell("Downloading... " + n * 100L / r.Size + "%"));
            string hash; using (var sha = SHA256.Create()) hash = "sha256:" + string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
            if (data.Length != r.Size || r.Digest != "" && !hash.Equals(r.Digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The download is damaged.");
            using (var f = new FileStream(fresh, FileMode.Create, FileAccess.Write)) { f.Write(data, 0, data.Length); f.Flush(true); }
            var mine = FileVersionInfo.GetVersionInfo(Exe); var its = FileVersionInfo.GetVersionInfo(fresh); Version v;
            if (its.FileDescription != mine.FileDescription || !Version.TryParse(its.FileVersion, out v) || Three(v) != r.Version) throw new InvalidDataException("The download isn't " + title + " " + r.Version + ".");

            tell("Closing " + title + "...");
            EventWaitHandle bye; if (Alive(pid) && EventWaitHandle.TryOpenExisting(quitEvent, out bye)) using (bye) bye.Set();
            for (int i = 0; i < 80 && Alive(pid); i++) Thread.Sleep(250);
            if (Alive(pid)) throw new InvalidOperationException(title + " didn't close. Close it yourself, then try again.");
            File.Delete(old); Swap(Exe, old); try { Swap(fresh, Exe); } catch (Exception) { File.Move(old, Exe); throw; }
        }
        catch (Exception) { try { File.Delete(fresh); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; }
        finally { if (!Alive(pid) && File.Exists(Exe)) Process.Start(new ProcessStartInfo(Exe, again) { UseShellExecute = false }).Dispose(); }
    }
    static void Swap(string from, string to) { for (int i = 0; ; i++) try { File.Move(from, to); return; } catch (IOException) { if (i >= 20) throw; Thread.Sleep(250); } }      // virus scanners can hold a new file for a moment

    // ---------- the popup ----------
    sealed class Popup : Form
    {
        readonly Label status = new Label(); readonly Button yes, later, skip; bool working;
        [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr h, int what, ref int value, int size);
        static Color C(int rgb) { return Color.FromArgb(255, rgb >> 16 & 255, rgb >> 8 & 255, rgb & 255); }

        public Popup(Release r, int pid)
        {
            SuspendLayout(); AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi; Font = new Font("Segoe UI", 9.5f); BackColor = C(0x191919); ForeColor = C(0xEFEFEF);
            Text = title + " update"; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; StartPosition = FormStartPosition.CenterScreen; TopMost = true; Icon = Icon.ExtractAssociatedIcon(Exe); ClientSize = new Size(440, 300);
            Controls.Add(new Label { Text = title + " " + r.Version + " is available", Font = new Font("Segoe UI Semibold", 13f), Location = new Point(18, 16), Size = new Size(404, 28) });
            status.Text = "You have " + Current + ". Do you want to update?"; status.ForeColor = C(0xB4B4B4); status.Location = new Point(20, 48); status.Size = new Size(402, 38); Controls.Add(status);
            Controls.Add(new TextBox { Text = r.Notes == "" ? "No notes for this version." : r.Notes, Multiline = true, ReadOnly = true, ScrollBars = r.Notes.Length > 350 ? ScrollBars.Vertical : ScrollBars.None, BorderStyle = BorderStyle.None, BackColor = C(0x242424), ForeColor = C(0xEFEFEF), Location = new Point(20, 90), Size = new Size(400, 146), TabStop = false, AccessibleName = "What's new" });
            yes = Add("Update now", 20, 120, C(0xEFEFEF), C(0x121212)); later = Add("Later", 148, 84, C(0x333333), C(0xEFEFEF)); skip = Add("Skip this version", 280, 140, C(0x191919), C(0xB4B4B4));
            yes.Click += delegate { Begin(r, pid); }; later.Click += delegate { Close(); }; skip.Click += delegate { Set("skip", r.Version.ToString()); Close(); };
            AcceptButton = yes; CancelButton = later; ActiveControl = yes; ResumeLayout(false); PerformLayout();
            FormClosing += delegate(object s, FormClosingEventArgs e) { if (working && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
#if UPDATETEST
            Shown += delegate { using (var b = new Bitmap(Width, Height)) { DrawToBitmap(b, new Rectangle(0, 0, Width, Height)); b.Save(Exe + ".popup.png"); } (Answer == "yes" ? yes : Answer == "skip" ? skip : later).PerformClick(); };
#endif
        }
        Button Add(string text, int x, int width, Color back, Color fore)
        {
            var b = new Button { Text = text, Location = new Point(x, 252), Size = new Size(width, 32), FlatStyle = FlatStyle.Flat, BackColor = back, ForeColor = fore, UseVisualStyleBackColor = false }; b.FlatAppearance.BorderSize = 0; Controls.Add(b); return b;
        }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); }       // dark title bar

        void Begin(Release r, int pid)
        {
            working = true; yes.Enabled = later.Enabled = skip.Enabled = false;
            Task.Run(delegate { Install(r, pid, t => BeginInvoke(new Action(delegate { status.Text = t; }))); }).ContinueWith(t => BeginInvoke(new Action(delegate
            {
                working = false; if (t.Exception == null) { Close(); return; }
                var e = t.Exception.GetBaseException(); status.Text = "The update didn't work, so you still have " + Current + ". " + e.Message; yes.Enabled = later.Enabled = skip.Enabled = true; yes.Text = "Try again"; later.Text = "Close";
#if UPDATETEST
                File.WriteAllText(Exe + ".said.txt", status.Text); Close();
#endif
            })));
        }
    }
}
