// Perf Overlay - a very small always-on-top readout of FPS, CPU and GPU (usage and temperature).
//   FPS      : frames of the program in front, counted by Intel's shared PresentMon service (no admin, nothing injected into games)
//   CPU use  : Windows itself          CPU temp : the ASUS control device on ASUS laptops, otherwise the sensor Windows reports
//   GPU      : NVIDIA's own library (nvml.dll)
// Build with build.ps1 (uses the C# compiler that ships with Windows, so C# 5 syntax only).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("Perf Overlay")]
[assembly: AssemblyProduct("Perf Overlay")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]      // never load a library from the program's own folder

namespace PerfOverlay
{
    sealed class Stats { public double Fps = -1; public int CpuUse = -1, CpuTemp = -1, GpuUse = -1, GpuTemp = -1; public bool GpuAsleep; }

    // ---------- FPS ----------
    sealed class FrameCounter
    {
        [StructLayout(LayoutKind.Sequential)] struct Element { public int Metric, Stat; public uint Device, Index; public ulong Offset, Size; }
        const string Dll = "PresentMonAPI2.dll";
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string file, IntPtr h, uint flags);
        [DllImport(Dll)] static extern int pmGetApiVersion(byte[] version);
        [DllImport(Dll)] static extern int pmOpenSession(out IntPtr session);
        [DllImport(Dll)] static extern int pmCloseSession(IntPtr session);
        [DllImport(Dll)] static extern int pmStartTrackingProcess(IntPtr session, uint pid);
        [DllImport(Dll)] static extern int pmStopTrackingProcess(IntPtr session, uint pid);
        [DllImport(Dll)] static extern int pmRegisterFrameQuery(IntPtr session, out IntPtr query, [In, Out] Element[] elements, ulong count, out uint blobSize);
        [DllImport(Dll)] static extern int pmConsumeFrames(IntPtr query, uint pid, byte[] blobs, ref uint count);
        [DllImport(Dll)] static extern int pmFreeFrameQuery(IntPtr query);

        const int SwapChain = 1, PresentStartQpc = 77, ApiMajor = 3;     // from PresentMonAPI.h, API version 3
        const uint Batch = 256;
        IntPtr session, query; Element[] parts; uint blob; byte[] buffer; uint tracked; int quiet;
        double last = -1; DateTime retry = DateTime.MinValue; bool loaded;
        readonly Dictionary<ulong, long> newest = new Dictionary<ulong, long>();
        public string Problem = "";

        bool Open()
        {
            if (session != IntPtr.Zero) return true;
            if (DateTime.UtcNow < retry) return false;
            retry = DateTime.UtcNow.AddSeconds(15);
            try
            {
                if (!loaded)
                {
                    string path = null;
                    using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\INTEL\PresentMon\Service")) if (k != null) path = k.GetValue("sharedMiddlewarePath") as string;
                    if (path == null || !File.Exists(path)) { Problem = "The PresentMon service isn't installed"; return false; }
                    if (LoadLibraryEx(path, IntPtr.Zero, 8) == IntPtr.Zero) { Problem = "PresentMon could not be loaded"; return false; }
                    var v = new byte[64];
                    if (pmGetApiVersion(v) != 0 || BitConverter.ToUInt16(v, 0) != ApiMajor) { Problem = "This PresentMon version isn't supported"; retry = DateTime.MaxValue; return false; }
                    loaded = true;
                }
                if (pmOpenSession(out session) != 0) { session = IntPtr.Zero; Problem = "The PresentMon service isn't answering"; return false; }
                parts = new[] { new Element { Metric = SwapChain }, new Element { Metric = PresentStartQpc } };
                if (pmRegisterFrameQuery(session, out query, parts, 2, out blob) != 0 || blob == 0) { query = IntPtr.Zero; Close(); Problem = "PresentMon refused the frame query"; return false; }
                buffer = new byte[blob * Batch];
                Problem = ""; return true;
            }
            catch (Exception e) { Problem = e.GetType().Name; session = IntPtr.Zero; return false; }
        }

        public void Close()
        {
            if (session == IntPtr.Zero) return;
            Track(0);
            if (query != IntPtr.Zero) pmFreeFrameQuery(query);
            pmCloseSession(session); session = query = IntPtr.Zero;
        }

        bool Track(uint pid)
        {
            if (pid == tracked) return tracked != 0;
            if (tracked != 0) pmStopTrackingProcess(session, tracked);
            tracked = 0; newest.Clear(); last = -1; quiet = 0;
            if (pid != 0 && pmStartTrackingProcess(session, pid) == 0) tracked = pid;
            return tracked != 0;
        }

        // FPS since the previous call, or -1 when that program isn't drawing frames
        public double Read(uint pid)
        {
            if (!Open() || !Track(pid)) return -1;
            var count = new Dictionary<ulong, int>(); var first = new Dictionary<ulong, long>(); var end = new Dictionary<ulong, long>();
            for (int round = 0; round < 8; round++)
            {
                uint n = Batch; int status = pmConsumeFrames(query, pid, buffer, ref n);
                if (status != 0) { if (status == 4 || status == 12 || status == 13) { tracked = 0; Close(); } else Track(0); return -1; }   // service gone / program gone
                for (int i = 0; i < n; i++)
                {
                    ulong chain = BitConverter.ToUInt64(buffer, (int)(i * blob + (long)parts[0].Offset)); long t = BitConverter.ToInt64(buffer, (int)(i * blob + (long)parts[1].Offset));
                    int c; count.TryGetValue(chain, out c); count[chain] = c + 1;
                    if (c == 0) first[chain] = t;
                    end[chain] = t;
                }
                if (n < Batch) break;
            }
            if (count.Count == 0) { if (++quiet >= 2) last = -1; return last; }      // one empty second can just be late delivery
            quiet = 0;
            ulong best = count.OrderByDescending(p => p.Value).First().Key;             // a program can have several surfaces: use the busiest
            long from; int frames = count[best];
            bool known = newest.TryGetValue(best, out from) && end[best] - from < 3 * Stopwatch.Frequency;
            if (!known) { from = first[best]; frames--; }
            newest.Clear(); foreach (var p in end) newest[p.Key] = p.Value;
            double span = (end[best] - from) / (double)Stopwatch.Frequency;
            if (frames > 0 && span > 0) last = frames / span;
            return last;
        }
    }

    // ---------- CPU ----------
    sealed class Cpu
    {
        [DllImport("kernel32")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        long i0, k0, u0;
        public int Use()
        {
            long i, k, u; if (!GetSystemTimes(out i, out k, out u)) return -1;
            long total = (k - k0) + (u - u0), idle = i - i0; bool ready = k0 != 0; i0 = i; k0 = k; u0 = u;    // kernel time includes idle time
            return !ready || total <= 0 ? -1 : (int)Math.Round(100.0 * Math.Max(0, total - idle) / total);
        }
    }

    // The control device of ASUS laptops. Only reads; "DSTS" is its read-a-value command.
    sealed class AsusSensors
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32", SetLastError = true)] static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inLen, byte[] output, int outLen, out int got, IntPtr overlapped);
        public const uint CpuTemp = 0x00120094, GpuTemp = 0x00120097;
        SafeFileHandle h; bool missing;
        public int Read(uint what)
        {
            if (missing) return -1;
            if (h == null) { h = CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero); if (h.IsInvalid) { missing = true; return -1; } }
            var a = new byte[16]; var b = new byte[16]; int got;
            BitConverter.GetBytes(0x53545344u).CopyTo(a, 0); BitConverter.GetBytes(8).CopyTo(a, 4); BitConverter.GetBytes(what).CopyTo(a, 8);
            if (!DeviceIoControl(h, 0x0022240C, a, 16, b, 16, out got, IntPtr.Zero)) return -1;
            int t = BitConverter.ToInt32(b, 0) - 65536;
            return t > 0 && t < 125 ? t : -1;
        }
    }

    // The temperature Windows itself knows, for PCs without the ASUS device: the hottest "thermal zone"
    sealed class ZoneSensor
    {
        [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr query);
        [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh")] static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr items);
        IntPtr query, counter; bool tried;
        public int Read()
        {
            if (!tried) { tried = true; if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0 || PdhAddEnglishCounterW(query, @"\Thermal Zone Information(*)\High Precision Temperature", IntPtr.Zero, out counter) != 0) counter = IntPtr.Zero; }
            if (counter == IntPtr.Zero || PdhCollectQueryData(query) != 0) return -1;
            uint size = 0, n; PdhGetFormattedCounterArrayW(counter, 0x200, ref size, out n, IntPtr.Zero); if (size == 0 || size > 100000) return -1;
            int best = -1; IntPtr m = Marshal.AllocHGlobal((int)size);
            try { if (PdhGetFormattedCounterArrayW(counter, 0x200, ref size, out n, m) == 0) for (int i = 0; i < n; i++) if (Marshal.ReadInt32(m, i * 24 + 8) <= 1) { double t = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(m, i * 24 + 16)) / 10 - 273.15; if (t > 0 && t < 125) best = Math.Max(best, (int)Math.Round(t)); } }
            finally { Marshal.FreeHGlobal(m); }
            return best;
        }
    }

    // ---------- GPU ----------
    sealed class Nvidia
    {
        [StructLayout(LayoutKind.Sequential)] struct Util { public uint Gpu, Memory; }
        [StructLayout(LayoutKind.Sequential)] struct Key { public Guid Id; public uint Pid; }
        [DllImport("nvml", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
        [DllImport("nvml", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlShutdown();
        [DllImport("nvml", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
        [DllImport("nvml", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out Util u);
        [DllImport("nvml", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint t);
        [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint inst, string id, uint flags);
        [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_PropertyW(uint inst, ref Key key, out uint type, byte[] data, ref uint size, uint flags);
        [DllImport("kernel32")] static extern bool GetSystemPowerStatus(byte[] s);

        IntPtr dev; bool open, missing; uint node; DateTime pauseUntil = DateTime.MinValue; int idle, use = -1, temp = -1;

        public Nvidia()
        {
            try
            {
                using (var pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI"))
                    foreach (var d in pci.GetSubKeyNames().Where(n => n.StartsWith("VEN_10DE", StringComparison.OrdinalIgnoreCase)))
                        using (var k = pci.OpenSubKey(d))
                            foreach (var i in k.GetSubKeyNames())
                                using (var e = k.OpenSubKey(i))
                                    if (node == 0 && string.Equals(e.GetValue("ClassGUID") as string, "{4d36e968-e325-11ce-bfc1-08002be10318}", StringComparison.OrdinalIgnoreCase))
                                    { uint found; if (CM_Locate_DevNodeW(out found, @"PCI\" + d + @"\" + i, 0) == 0) node = found; }
            }
            catch (Exception) { }
        }

        // asking Windows for the power state doesn't wake the chip up; asking NVIDIA would
        public bool Asleep()
        {
            if (node == 0) return false;
            var key = new Key { Id = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 32 }; uint type, size = 64; var b = new byte[64];
            return CM_Get_DevNode_PropertyW(node, ref key, out type, b, ref size, 0) == 0 && size >= 8 && BitConverter.ToInt32(b, 4) == 4;    // 4 = D3
        }

        static bool OnBattery() { var s = new byte[12]; return GetSystemPowerStatus(s) && s[0] == 0; }

        public void Read(Stats r, bool playing)
        {
            if (missing) return;
            r.GpuAsleep = Asleep();
            if (r.GpuAsleep) { Close(); return; }
            // on battery with nothing going on, look only every 30 s so the chip gets a chance to sleep
            if (DateTime.UtcNow < pauseUntil && !playing) { r.GpuUse = use; r.GpuTemp = temp; return; }
            try
            {
                if (!open) { if (nvmlInit_v2() != 0) return; open = true; if (nvmlDeviceGetHandleByIndex_v2(0, out dev) != 0) { Close(); return; } }
                Util u; uint t;
                use = nvmlDeviceGetUtilizationRates(dev, out u) == 0 ? (int)u.Gpu : -1;
                temp = nvmlDeviceGetTemperature(dev, 0, out t) == 0 ? (int)t : -1;
                if (use < 0 && temp < 0) Close();      // driver restarted: start again next time
            }
            catch (Exception e) { if (e is DllNotFoundException || e is EntryPointNotFoundException) missing = true; use = temp = -1; }
            r.GpuUse = use; r.GpuTemp = temp;
            idle = use <= 1 && !playing ? idle + 1 : 0;
            if (idle >= 10 && OnBattery()) { pauseUntil = DateTime.UtcNow.AddSeconds(30); Close(); }
        }

        public void Close() { if (open) { try { nvmlShutdown(); } catch (Exception) { } open = false; } }
    }

    sealed class Settings
    {
        readonly string file; readonly Dictionary<string, string> d = new Dictionary<string, string>();
        public Settings(string path) { file = path; try { foreach (var l in File.ReadAllLines(path)) { int i = l.IndexOf('='); if (i > 0) d[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim(); } } catch (Exception) { } }
        public string Get(string k, params string[] allowed) { string v; return d.TryGetValue(k, out v) && allowed.Contains(v) ? v : allowed[0]; }
        public void Set(string k, string v)
        {
            d[k] = v;
            try
            {
                // written fully to disk first and swapped in afterwards, so a power cut can't leave an empty file
                var b = System.Text.Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, d.OrderBy(p => p.Key).Select(p => p.Key + "=" + p.Value)) + Environment.NewLine); string tmp = file + ".new";
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write)) { f.Write(b, 0, b.Length); f.Flush(true); }
                if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
            }
            catch (Exception) { }
        }
    }

    // ---------- the picture ----------
    static class Painter
    {
        static readonly Color Text = Color.FromArgb(242, 244, 247), Label = Color.FromArgb(169, 178, 189), Warm = Color.FromArgb(236, 185, 63), Hot = Color.FromArgb(255, 93, 84);

        static string Pct(int v) { return v < 0 ? "\u2013" : v + "%"; }
        static string Deg(int v) { return v < 0 ? "\u2013" : v + "\u00B0C"; }
        static Color Heat(int v, int warm, int hot) { return v >= hot ? Hot : v >= warm ? Warm : Text; }

        // everything that is on screen, so an unchanged picture isn't drawn again
        public static string Key(Stats s) { return Fps(s) + "|" + s.CpuUse + "|" + s.CpuTemp + "|" + s.GpuUse + "|" + s.GpuTemp + "|" + s.GpuAsleep; }
        static string Fps(Stats s) { return s.Fps < 0 ? "\u2013" : Math.Round(s.Fps).ToString(CultureInfo.InvariantCulture); }

        public static Bitmap Draw(Stats s, bool line, float k, int alpha)
        {
            var rows = new[]
            {
                new object[] { "FPS", Fps(s), Text, "", Text },
                new object[] { "CPU", Pct(s.CpuUse), Text, Deg(s.CpuTemp), Heat(s.CpuTemp, 88, 95) },
                new object[] { "GPU", s.GpuAsleep ? "off" : Pct(s.GpuUse), Text, s.GpuAsleep ? "" : Deg(s.GpuTemp), Heat(s.GpuTemp, 80, 87) }
            };
            float pad = 9 * k, rowH = 17 * k, a = 31 * k, b = 41 * k, c = 43 * k;        // label, first number, second number
            float w = line ? pad * 2 + (a + b) + 2 * (22 * k + a + b + c) : pad * 2 + a + b + c, h = line ? rowH + 8 * k : rowH * 3 + 11 * k;
            var bmp = new Bitmap((int)Math.Ceiling(w), (int)Math.Ceiling(h), PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var f = new Font("Segoe UI Semibold", 12.5f * k, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var right = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var left = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                if (alpha > 0)
                    using (var p = Round(new RectangleF(0.5f, 0.5f, bmp.Width - 1, bmp.Height - 1), 7 * k)) using (var back = new SolidBrush(Color.FromArgb(alpha, 23, 27, 33))) using (var pen = new Pen(Color.FromArgb(alpha * 45 / 100, 138, 148, 160)))
                    { g.FillPath(back, p); g.DrawPath(pen, p); }
                float x = pad, y = line ? 4 * k : 5.5f * k;
                foreach (var r in rows)
                {
                    Put(g, (string)r[0], f, Label, new RectangleF(x, y, a, rowH), left, alpha, k);
                    Put(g, (string)r[1], f, (Color)r[2], new RectangleF(x + a - 4 * k, y, b + 4 * k, rowH), right, alpha, k);
                    if ((string)r[3] != "") Put(g, (string)r[3], f, (Color)r[4], new RectangleF(x + a + b, y, c, rowH), right, alpha, k);
                    if (line) x += a + b + (r == rows[0] ? 0 : c) + 22 * k; else y += rowH;
                }
            }
            return bmp;
        }

        static void Put(Graphics g, string s, Font f, Color c, RectangleF box, StringFormat how, int alpha, float k)
        {
            if (alpha < 120) using (var sh = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))      // a shadow keeps it readable without a background
                foreach (var o in new[] { new PointF(1, 1), new PointF(-1, 0), new PointF(0, -1) }) g.DrawString(s, f, sh, new RectangleF(box.X + o.X * k, box.Y + o.Y * k, box.Width, box.Height), how);
            using (var b = new SolidBrush(c)) g.DrawString(s, f, b, box, how);
        }

        static GraphicsPath Round(RectangleF r, float d)
        {
            d *= 2; var p = new GraphicsPath(); p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
        }
    }

    sealed partial class Overlay : Form
    {
        [StructLayout(LayoutKind.Sequential)] struct Pt { public int X, Y; }
        [DllImport("user32")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr screen, ref Pt pos, ref Pt size, IntPtr src, ref Pt from, int key, ref int blend, int flags);
        [DllImport("user32")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
        [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint key);
        [DllImport("user32")] static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
#if SELFTEST
        const string RunName = "PerfOverlaySelfTest";       // so the test can't switch off the real one
#else
        const string RunName = "PerfOverlay";
#endif
        readonly Settings cfg; readonly NotifyIcon tray = new NotifyIcon(); readonly ContextMenu menu = new ContextMenu(); readonly List<Action> refresh = new List<Action>();
        readonly float dpi; readonly uint own = (uint)Process.GetCurrentProcess().Id; readonly ManualResetEvent stop = new ManualResetEvent(false);
        Thread worker; Stats now = new Stats(); string drawn = ""; bool hidden, hotkey, shown; public string FpsProblem = "";

        public Overlay(string folder)
        {
            cfg = new Settings(Path.Combine(folder, "settings.ini"));
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Text = "Perf Overlay";
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f;
            BuildMenu();
        }

        protected override CreateParams CreateParams
        {
            // layered + click-through + no taskbar button + never takes focus + top-most
            get { var p = base.CreateParams; p.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000 | 0x8; return p; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); hotkey = RegisterHotKey(Handle, 1, 0x4003, 0x46); }      // Ctrl+Alt+F
        protected override void WndProc(ref Message m) { if (m.Msg == 0x312) { ToggleHidden(); return; } base.WndProc(ref m); if (m.Msg == 0x7E) { drawn = ""; Render(); } }   // 0x7E = screen changed

        public void Begin()
        {
            tray.Visible = true; Render();
            worker = new Thread(Work) { IsBackground = true, Name = "sensors", Priority = ThreadPriority.BelowNormal }; worker.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            stop.Set(); if (worker != null) worker.Join(3000);
            if (hotkey) UnregisterHotKey(Handle, 1);
            tray.Visible = false; tray.Dispose(); base.OnFormClosing(e);
        }

        void Work()
        {
            var fps = new FrameCounter(); var cpu = new Cpu(); var asus = new AsusSensors(); var zone = new ZoneSensor(); var gpu = new Nvidia();
            int n = 0, cpuTemp = -1; cpu.Use(); var clock = Stopwatch.StartNew(); long due = 1000;
            while (!stop.WaitOne((int)Math.Max(50, due - clock.ElapsedMilliseconds)))
            {
                due = clock.ElapsedMilliseconds + 1000;
                var s = new Stats();
                try
                {
                    uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid);
                    s.Fps = hidden || pid == own ? -1 : fps.Read(pid);
                    FpsProblem = fps.Problem;
                    s.CpuUse = cpu.Use();
                    if (!hidden)
                    {
                        if (n++ % 2 == 0) { cpuTemp = asus.Read(AsusSensors.CpuTemp); if (cpuTemp < 0) cpuTemp = zone.Read(); }      // the slowest sensor, so every other second
                        s.CpuTemp = cpuTemp;
                        gpu.Read(s, s.Fps > 0);
                        if (!s.GpuAsleep && s.GpuTemp < 0) s.GpuTemp = asus.Read(AsusSensors.GpuTemp);
                    }
                }
                catch (Exception) { }
                try { BeginInvoke(new Action(delegate { now = s; Render(); })); } catch (InvalidOperationException) { }
            }
            fps.Close(); gpu.Close();
        }

        // ---------- drawing ----------
        void Render()
        {
            bool show = !hidden && !(cfg.Get("quiet", "0", "1") == "1" && now.Fps < 0);
            if (show != shown) { shown = show; if (show) { drawn = ""; } else SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x97); }       // hide, keep place and focus
            if (!show) return;
            bool line = cfg.Get("layout", "block", "line") == "line"; float k = dpi * float.Parse(cfg.Get("text", "1", "0.85", "1.25", "1.5"), CultureInfo.InvariantCulture);
            int alpha = int.Parse(cfg.Get("back", "215", "255", "130", "0"));
            string key = Painter.Key(now);
            if (key != drawn) using (var b = Painter.Draw(now, line, k, alpha)) { Push(b); drawn = key; }
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x53);      // stay above other top-most windows; no move, size or focus
        }

        void Push(Bitmap b)
        {
            var a = Screen.PrimaryScreen.WorkingArea; int gap = (int)(8 * dpi); string c = cfg.Get("corner", "tl", "tr", "bl", "br");
            var pos = new Pt { X = c[1] == 'l' ? a.Left + gap : a.Right - b.Width - gap, Y = c[0] == 't' ? a.Top + gap : a.Bottom - b.Height - gap };
            var size = new Pt { X = b.Width, Y = b.Height }; var zero = new Pt(); int blend = 0x01FF0000;       // per-pixel alpha
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hb = b.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hb);
            UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref zero, 0, ref blend, 2);
            SelectObject(mem, old); DeleteObject(hb); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        }

        // ---------- the tray menu ----------
        void BuildMenu()
        {
            Choice("Layout", "layout", "block", "Three lines", "line", "One line");
            Choice("Corner", "corner", "tl", "Top left", "tr", "Top right", "bl", "Bottom left", "br", "Bottom right");
            Choice("Text size", "text", "0.85", "Small", "1", "Medium", "1.25", "Large", "1.5", "Extra large");
            Choice("Background", "back", "255", "Solid", "215", "Slightly see-through", "130", "See-through", "0", "None");
            menu.MenuItems.Add("-");
            var q = Item(menu.MenuItems, "Hide when there's no FPS to show", delegate { cfg.Set("quiet", cfg.Get("quiet", "0", "1") == "1" ? "0" : "1"); });
            refresh.Add(delegate { q.Checked = cfg.Get("quiet", "0", "1") == "1"; });
            var s = Item(menu.MenuItems, "Start with Windows", delegate { SetAutoStart(!AutoStart()); });
            refresh.Add(delegate { s.Checked = AutoStart(); });
            var u = Item(menu.MenuItems, "Tell me about new versions", delegate { Updater.Enabled = !Updater.Enabled; });
            refresh.Add(delegate { u.Checked = Updater.Enabled; });
            Item(menu.MenuItems, "Check for updates now", delegate { Updater.Look(true); });
            menu.MenuItems.Add("-");
            var h = Item(menu.MenuItems, "Hide", ToggleHidden);
            refresh.Add(delegate { h.Text = (hidden ? "Show" : "Hide") + (hotkey ? "\tCtrl+Alt+F" : ""); });
            Item(menu.MenuItems, "Quit", Close);
            menu.Popup += delegate { foreach (var a in refresh) a(); };
            tray.ContextMenu = menu; tray.Text = "Perf Overlay"; tray.Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            tray.MouseUp += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ToggleHidden(); };
        }

        MenuItem Item(Menu.MenuItemCollection to, string text, Action act) { var m = new MenuItem(text); m.Click += delegate { act(); drawn = ""; if (!IsDisposed && !stop.WaitOne(0)) Render(); }; to.Add(m); return m; }

        void Choice(string text, string key, params string[] pairs)
        {
            var top = new MenuItem(text); menu.MenuItems.Add(top);
            var values = new List<string>(); for (int i = 0; i < pairs.Length; i += 2) values.Add(pairs[i]);
            string def = key == "text" ? "1" : key == "back" ? "215" : values[0]; var allowed = new[] { def }.Concat(values).ToArray();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                string v = pairs[i]; var m = Item(top.MenuItems, pairs[i + 1], delegate { cfg.Set(key, v); }); m.RadioCheck = true;
                refresh.Add(delegate { m.Checked = cfg.Get(key, allowed) == v; });
            }
        }

        public void ToggleHidden() { hidden = !hidden; Render(); }
        static bool AutoStart() { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null; }
        static void SetAutoStart(bool on)
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) if (on) k.SetValue(RunName, "\"" + Assembly.GetExecutingAssembly().Location + "\""); else k.DeleteValue(RunName, false); } catch (Exception) { }
        }
    }

    static class Program
    {
        [DllImport("user32")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            SetProcessDPIAware();
#if SELFTEST
            return Test.Run(args);
#else
            Updater.Setup("PerfOverlay", "Perf Overlay", "perf-overlay", @"Local\PerfOverlayQuit"); if (Updater.Handle(args)) return 0;
            bool first;
            using (var bye = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PerfOverlayQuit"))
            using (var again = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PerfOverlayToggle"))
            using (var one = new Mutex(true, @"Local\PerfOverlay", out first))
            {
                if (!first) { again.Set(); return 0; }      // already running, so opening it again (the desktop shortcut) shows or hides it
                var w = new Overlay(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location));
                w.Show(); w.Begin();
                ThreadPool.RegisterWaitForSingleObject(again, delegate { w.BeginInvoke(new Action(w.ToggleHidden)); }, null, -1, false);
                ThreadPool.RegisterWaitForSingleObject(bye, delegate { w.BeginInvoke(new Action(w.Close)); }, null, -1, true);        // an update is about to replace this version
                Updater.Begin(delegate { return ""; });
                Application.Run(w);
                return 0;
            }
#endif
        }
    }
}
