// Clicks through every option of Perf Overlay with made-up readings, and saves pictures of its different looks.
// "SelfTest.exe <folder> live <process id>" reads the real sensors and that program's FPS for a few seconds instead.
// Build: build.ps1 -Out SelfTest.exe -Extra SelfTest.cs     Run: SelfTest.exe <folder>
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PerfOverlay
{
    static class Test
    {
        static readonly List<string> log = new List<string>(); static int fails;
        public static void Check(string what, bool ok) { log.Add((ok ? "ok    " : "FAIL  ") + what); if (!ok) fails++; }

        static void Live(uint pid)
        {
            var fps = new FrameCounter(); var cpu = new Cpu(); var asus = new AsusSensors(); var zone = new ZoneSensor(); var gpu = new Nvidia(); cpu.Use(); fps.Read(pid);
            for (int i = 0; i < 12; i++) { Thread.Sleep(1000); var s = new Stats(); gpu.Read(s, true); log.Add(DateTime.Now.ToString("HH:mm:ss.f ") + string.Format("FPS {0:0.0} {1} | CPU {2}% ASUS sensor {3} C, Windows sensor {4} C | GPU {5}% {6} C", fps.Read(pid), fps.Problem, cpu.Use(), asus.Read(AsusSensors.CpuTemp), zone.Read(), s.GpuUse, s.GpuTemp)); }
            fps.Close(); gpu.Close();
        }

        public static int Run(string[] args)
        {
            string dir = Path.GetFullPath(args[0]); Directory.CreateDirectory(dir); if (args.Length > 2 && args[1] == "live") { Live(uint.Parse(args[2])); File.WriteAllLines(Path.Combine(dir, "live.txt"), log); return 0; }
            File.Delete(Path.Combine(dir, "settings.ini"));
            var looks = new Dictionary<string, Stats>
            {
                { "game", new Stats { Fps = 143.6, CpuUse = 42, CpuTemp = 78, GpuUse = 97, GpuTemp = 71 } },
                { "desktop", new Stats { CpuUse = 7, CpuTemp = 55, GpuUse = 3, GpuTemp = 49 } },
                { "hot", new Stats { Fps = 58, CpuUse = 100, CpuTemp = 97, GpuUse = 100, GpuTemp = 82 } },
                { "asleep", new Stats { CpuUse = 4, CpuTemp = 48, GpuAsleep = true } }
            };
            foreach (var s in looks)
                foreach (var line in new[] { false, true })
                    using (var b = Painter.Draw(s.Value, line, 2, 215)) b.Save(Path.Combine(dir, s.Key + (line ? "-line" : "") + ".png"));
            try { Overlay.Options(dir); } catch (Exception e) { Check("no exception: " + e, false); }
            File.WriteAllLines(Path.Combine(dir, "result.txt"), log);
            return fails;
        }
    }

    sealed partial class Overlay
    {
        [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out Rectangle r);      // right and bottom land in Width and Height
        [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32")] static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32")] static extern int GetGuiResources(IntPtr p, int f);

        static void Pump(int ms) { var s = Stopwatch.StartNew(); while (s.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(5); } }
        void Hit(string top, string sub)
        {
            var m = menu.MenuItems.Cast<MenuItem>().First(x => x.Text.StartsWith(top));
            if (sub != null) m = m.MenuItems.Cast<MenuItem>().First(x => x.Text.StartsWith(sub));
            m.PerformClick(); Pump(60);
        }
        bool At(string c)
        {
            Rectangle r; GetWindowRect(Handle, out r); var a = Screen.PrimaryScreen.WorkingArea; int g = (int)(8 * dpi);
            return (c[1] == 'l' ? r.X - a.Left : a.Right - r.Width) == g && (c[0] == 't' ? r.Y - a.Top : a.Bottom - r.Height) == g;
        }
        int Tall() { Rectangle r; GetWindowRect(Handle, out r); return r.Height - r.Y; }

        public static void Options(string dir)
        {
            var before = GetForegroundWindow(); var w = new Overlay(dir); w.Show();
            w.now = new Stats { Fps = 143.6, CpuUse = 42, CpuTemp = 78, GpuUse = 97, GpuTemp = 71 }; w.Render(); Pump(200);
            Test.Check("starts top left", IsWindowVisible(w.Handle) && w.At("tl"));
            Test.Check("does not take focus", GetForegroundWindow() == before && before != w.Handle);
            Rectangle r; GetWindowRect(w.Handle, out r); Test.Check("clicks go through it", WindowFromPoint(new Point(r.X + 20, r.Y + 20)) != w.Handle);
            foreach (var c in new[] { "Top right", "Bottom left", "Bottom right", "Top left" }) { w.Hit("Corner", c); var p = c.ToLower().Split(' '); Test.Check("corner " + c, w.At("" + p[0][0] + p[1][0])); }

            int h0 = w.Tall(); w.Hit("Layout", "One line"); Test.Check("one line", w.Tall() < h0 / 1.8 && w.At("tl")); w.Hit("Layout", "Three");
            w.Hit("Text size", "Extra"); Test.Check("extra large", w.Tall() > h0 * 1.4); w.Hit("Text size", "Medium"); Test.Check("medium again", w.Tall() == h0);
            w.Hit("Background", "None"); w.Hit("Background", "Slightly"); Test.Check("background setting", w.cfg.Get("back", "215", "255", "130", "0") == "215");

            w.Hit("Hide when", null); Test.Check("still shown with an FPS", IsWindowVisible(w.Handle));
            w.now = new Stats { CpuUse = 5 }; w.Render(); Test.Check("hidden without an FPS", !IsWindowVisible(w.Handle));
            w.Hit("Hide when", null); Test.Check("shown again", IsWindowVisible(w.Handle));
            w.ToggleHidden(); Test.Check("hide", !IsWindowVisible(w.Handle)); w.ToggleHidden(); Test.Check("show", IsWindowVisible(w.Handle));
            Test.Check("Ctrl+Alt+F is free", w.hotkey); Test.Check("top-most", (GetWindowLong(w.Handle, -20) & 8) != 0);

            SetAutoStart(true); bool on = AutoStart(); SetAutoStart(false); Test.Check("start with Windows on and off", on && !AutoStart());
            for (int i = 0; i < 400; i++) { w.now = new Stats { Fps = i, CpuUse = i % 100 }; w.Render(); }
            GC.Collect(); GC.WaitForPendingFinalizers(); int left = GetGuiResources(Process.GetCurrentProcess().Handle, 0); Test.Check("no leak over 400 redraws (" + left + " drawing objects)", left < 120);
            w.Hit("Corner", "Bottom left"); w.Close(); var again = new Overlay(dir); again.Show(); again.Render(); Pump(100); Test.Check("remembers settings", again.At("bl")); again.Close();
        }
    }
}
