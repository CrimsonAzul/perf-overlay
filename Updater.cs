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

    // restartArguments: asked for at the moment of each check, for example to come back with or without a window
    public static void Begin(Func<string> restartArguments)
    {
        restart = restartArguments; timer = new System.Threading.Timer(delegate
        {
            try { File.Delete(Exe + ".old"); } catch (IOException) { } catch (UnauthorizedAccessException) { }       // the version before the last update
            DateTime last; if (Enabled && !(DateTime.TryParse(Get("last"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out last) && (DateTime.UtcNow - last).TotalHours < 20)) Look(false);
        }, null, 30000, 3600000);
    }
    static string again = ""; static Func<string> restart = delegate { return ""; };
    public static void Look(bool asked) { try { Process.Start(new ProcessStartInfo(Exe, "--check-updates " + Process.GetCurrentProcess().Id + (asked ? " --asked" : "") + " --again \"" + restart().Replace("\"", "'") + "\"") { UseShellExecute = false }).Dispose(); } catch (Exception) { } }

    static Dictionary<string, string> Read() { var d = new Dictionary<string, string>(); try { foreach (var l in File.ReadAllLines(Ini)) { int i = l.IndexOf('='); if (i > 0) d[l.Substring(0, i)] = l.Substring(i + 1); } } catch (IOException) { } catch (UnauthorizedAccessException) { } return d; }
    static string Get(string k) { string v; return Read().TryGetValue(k, out v) ? v : ""; }
    static void Set(string k, string v) { var d = Read(); d[k] = v; 
        try
        {
            string tmp = Ini + ".new"; var b = Encoding.UTF8.GetBytes(string.Concat(d.Select(p => p.Key + "=" + p.Value + "\r\n"))); using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write)) { f.Write(b, 0, b.Length); f.Flush(true); }
            if (File.Exists(Ini)) File.Replace(tmp, Ini, null); else File.Move(tmp, Ini);        // so a power cut can't leave half a file
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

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

    [DllImport("user32")] static extern bool SetProcessDPIAware();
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
        SetProcessDPIAware(); Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        float scale; using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96; Application.Run(new Popup(r, pid, scale, asked));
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
    // Everything is placed by hand from the size of the text, so it fits at any screen scaling. Windows' own scaling of old-style windows made the text box cover the buttons at 125%.
    sealed class Popup : Form
    {
        readonly Label head = new Label(), status = new Label(); readonly TextBox notes = new TextBox(); readonly Button yes, later, skip; readonly float k; readonly bool asked; bool working;
        [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr h, int what, ref int value, int size);
#if UPDATETEST
        [DllImport("user32")] static extern IntPtr GetForegroundWindow();
#endif
        static Color C(int rgb) { return Color.FromArgb(255, rgb >> 16 & 255, rgb >> 8 & 255, rgb & 255); }
        int S(double v) { return (int)Math.Round(v * k); }
        static int Tall(string text, Font f, int width) { return TextRenderer.MeasureText(text, f, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height; }

        // A popup nobody asked for must not take the keyboard: the next Enter, meant for a chat or a document, would start the update
        protected override bool ShowWithoutActivation { get { return !asked; } }
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 8; return p; } }          // on top. The TopMost property would take the keyboard too

        public Popup(Release r, int pid, float scale, bool asked)
        {
            this.asked = asked; k = scale; AutoScaleMode = AutoScaleMode.None; Font = new Font("Segoe UI", 13 * k, GraphicsUnit.Pixel); BackColor = C(0x191919); ForeColor = C(0xEFEFEF);
            Text = title + " update"; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; StartPosition = asked ? FormStartPosition.CenterScreen : FormStartPosition.Manual; Icon = Icon.ExtractAssociatedIcon(Exe);
            head.Text = title + " " + r.Version + " is available"; head.Font = new Font("Segoe UI Semibold", 18 * k, GraphicsUnit.Pixel); head.UseMnemonic = status.UseMnemonic = false; status.ForeColor = C(0xB4B4B4);
            notes.Multiline = true; notes.ReadOnly = true; notes.BorderStyle = BorderStyle.None; notes.BackColor = C(0x242424); notes.ForeColor = C(0xEFEFEF); notes.TabStop = false; notes.AccessibleName = "What's new"; notes.Text = r.Notes == "" ? "No notes for this version." : r.Notes;
            Controls.Add(head); Controls.Add(status); Controls.Add(notes);
            yes = Add("Update now", C(0xEFEFEF), C(0x121212)); later = Add("Later", C(0x333333), C(0xEFEFEF)); skip = Add("Skip this version", C(0x191919), C(0xB4B4B4));
            yes.Click += delegate { Begin(r, pid); }; later.Click += delegate { Close(); }; skip.Click += delegate { Set("skip", r.Version.ToString()); Close(); };
            AcceptButton = yes; CancelButton = later; ActiveControl = yes; Tell("You have " + Current + ". Do you want to update?");
            if (!asked) { var a = Screen.PrimaryScreen.WorkingArea; Location = new Point(a.Right - Width - S(12), a.Bottom - Height - S(12)); }      // out of the way, above the clock
            FormClosing += delegate(object s, FormClosingEventArgs e) { if (working && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
#if UPDATETEST
            Shown += delegate { using (var b = new Bitmap(Width, Height)) { DrawToBitmap(b, new Rectangle(0, 0, Width, Height)); b.Save(Exe + ".popup.png"); } File.WriteAllText(Exe + ".focus.txt", GetForegroundWindow() == Handle ? "took the keyboard" : "left the keyboard alone"); (Answer == "yes" ? yes : Answer == "skip" ? skip : later).PerformClick(); };
#endif
        }
        Button Add(string text, Color back, Color fore)
        {
            var b = new Button { Text = text, FlatStyle = FlatStyle.Flat, BackColor = back, ForeColor = fore, UseVisualStyleBackColor = false }; b.FlatAppearance.BorderSize = 0; Controls.Add(b); return b;
        }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); }       // dark title bar

        void Tell(string text) { status.Text = text; Arrange(); }
        void Arrange()
        {
            int left = S(20), wide = S(400), y = S(16);
            head.SetBounds(left, y, wide, Tall(head.Text, head.Font, wide)); y = head.Bottom + S(4);
            status.SetBounds(left, y, wide, Tall(status.Text, Font, wide)); y = status.Bottom + S(12);
            int need = Tall(notes.Text, Font, wide - S(24)) + S(8), most = S(220); notes.ScrollBars = need > most ? ScrollBars.Vertical : ScrollBars.None;
            notes.SetBounds(left, y, wide, Math.Max(S(60), Math.Min(most, need))); y = notes.Bottom + S(16);
            int x = left; foreach (var b in new[] { yes, later, skip }) { var t = TextRenderer.MeasureText(b.Text, Font); b.SetBounds(x, y, t.Width + S(28), t.Height + S(14)); x = b.Right + S(8); }
            skip.Left = left + wide - skip.Width; ClientSize = new Size(wide + left * 2, yes.Bottom + S(18));
        }

        void Begin(Release r, int pid)
        {
            working = true; yes.Enabled = later.Enabled = skip.Enabled = false;
            Task.Run(delegate { Install(r, pid, t => BeginInvoke(new Action(delegate { Tell(t); }))); }).ContinueWith(t => BeginInvoke(new Action(delegate
            {
                working = false; if (t.Exception == null) { Close(); return; }
                var e = t.Exception.GetBaseException(); yes.Enabled = later.Enabled = skip.Enabled = true; yes.Text = "Try again"; later.Text = "Close"; Tell("The update didn't work, so you still have " + Current + ". " + e.Message);
#if UPDATETEST
                File.WriteAllText(Exe + ".said.txt", status.Text); Close();
#endif
            })));
        }

#if SELFTEST
        // Draws the popup at a screen scaling and looks for anything that is cut off or covered. "" = fine
        public string Problems(string message, string picture)
        {
            CreateControl(); if (message != null) Tell(message); var bad = new List<string>(); var all = Controls.Cast<Control>().ToArray();
            foreach (var c in all)
            {
                if (!ClientRectangle.Contains(c.Bounds)) bad.Add(c.Text + " is outside the window"); foreach (var o in all) if (o != c && o.Bounds.IntersectsWith(c.Bounds)) bad.Add("'" + c.Text + "' covers '" + o.Text + "'");
                var need = c == notes ? Size.Empty : TextRenderer.MeasureText(c.Text, c.Font, new Size(c.Width, int.MaxValue), c is Button ? TextFormatFlags.Default : TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix); if (need.Height > c.Height || need.Width > c.Width) bad.Add("'" + c.Text + "' is cut off");
            }
            int lines = Tall(notes.Text, Font, notes.ClientSize.Width - S(6)); if (notes.ScrollBars == ScrollBars.None && lines > notes.Height) bad.Add("the notes are cut off");
            if (picture != null) { StartPosition = FormStartPosition.Manual; Location = new Point(-9000, 0); ShowInTaskbar = false; Show(); Application.DoEvents(); }      // Windows only draws what has been shown
            if (picture != null) using (var b = new Bitmap(Width, Height)) { DrawToBitmap(b, new Rectangle(0, 0, Width, Height)); b.Save(picture); }
            return string.Join("; ", bad);
        }
#endif
    }
#if SELFTEST
    [DllImport("user32")] static extern IntPtr GetActiveWindow();
    // Does the popup take the keyboard from a window that is being typed in?
    public static bool PopupTakesKeyboard(bool asked)
    {
        using (var typing = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-9000, 0) }) using (var p = new Popup(new Release { Version = new Version(9, 9, 9) }, 0, 1, asked))
        {
            typing.Show(); typing.Activate(); Application.DoEvents(); p.StartPosition = FormStartPosition.Manual; p.Location = new Point(-9000, 0); p.ShowInTaskbar = false; p.Show(); Application.DoEvents(); return GetActiveWindow() != typing.Handle;
        }
    }
    public static string PopupProblems(float scale, string notes, string message, string picture) { using (var p = new Popup(new Release { Version = new Version(9, 9, 9), Notes = notes }, 0, scale, false)) return p.Problems(message, picture); }
#endif
}
