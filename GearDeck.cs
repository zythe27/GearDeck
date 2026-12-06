// GearDeck - change, try and save your mouse, keyboard and controller settings.
// Build with build.ps1 (uses the C# compiler that ships with Windows).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("GearDeck")]
[assembly: AssemblyProduct("GearDeck")]
[assembly: AssemblyDescription("Change and save your Windows mouse settings")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace MouseSettingsApp
{
    // ------------------------------------------------------------------ Taskbar identity
    // GearDeck runs inside powershell.exe, so without its own app ID Windows puts it under the PowerShell
    // taskbar button and icon. The same ID goes on the process, the window and the shortcuts.
    static class AppId
    {
        public const string Id = "GearDeck.App";

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SetCurrentProcessExplicitAppUserModelID(string id);
        [DllImport("shell32.dll")]
        static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IPropertyStore store);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bc, int flags, ref Guid riid, out IPropertyStore store);
        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant pv);

        [StructLayout(LayoutKind.Sequential)]
        struct PropKey { public Guid fmtid; public int pid; public PropKey(Guid g, int p) { fmtid = g; pid = p; } }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        struct PropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr p;
            public static PropVariant Str(string v) { var r = new PropVariant(); r.vt = 31; r.p = Marshal.StringToCoTaskMemUni(v); return r; }
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            int GetCount(out uint count);
            int GetAt(uint i, out PropKey key);
            int GetValue(ref PropKey key, out PropVariant v);
            int SetValue(ref PropKey key, ref PropVariant v);
            int Commit();
        }

        static readonly Guid AumGroup = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        static PropKey KeyId { get { return new PropKey(AumGroup, 5); } }
        static PropKey KeyRelaunchCommand { get { return new PropKey(AumGroup, 2); } }
        static PropKey KeyRelaunchIcon { get { return new PropKey(AumGroup, 3); } }
        static PropKey KeyRelaunchName { get { return new PropKey(AumGroup, 4); } }
        static Guid StoreIid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

        static void Set(IPropertyStore st, PropKey key, string value)
        {
            var v = PropVariant.Str(value);
            try { st.SetValue(ref key, ref v); } finally { PropVariantClear(ref v); }
        }

        public static void ForProcess() { try { SetCurrentProcessExplicitAppUserModelID(Id); } catch { } }

        // The window: its ID, plus what a pinned taskbar button starts and shows.
        public static void ForWindow(IntPtr hwnd)
        {
            try
            {
                IPropertyStore st;
                if (SHGetPropertyStoreForWindow(hwnd, ref StoreIid, out st) != 0 || st == null) return;
                try
                {
                    Set(st, KeyRelaunchCommand, "\"" + Store.PowerShellExe + "\" " + Store.LauncherArgs(Store.InstalledLauncher, null));
                    Set(st, KeyRelaunchIcon, ThemeIcon.PathOrDefault + ",0");
                    Set(st, KeyRelaunchName, "GearDeck");
                    Set(st, KeyId, Id);
                }
                finally { Marshal.ReleaseComObject(st); }
            }
            catch { }
        }

        // A shortcut: give it the same ID so the Start menu, the taskbar and pins all match.
        public static void ForShortcut(string lnk)
        {
            try
            {
                if (!File.Exists(lnk)) return;
                IPropertyStore st;
                if (SHGetPropertyStoreFromParsingName(lnk, IntPtr.Zero, 2, ref StoreIid, out st) != 0 || st == null) return;
                try
                {
                    var key = KeyId; PropVariant cur;
                    if (st.GetValue(ref key, out cur) == 0)
                    {
                        bool same = cur.vt == 31 && Marshal.PtrToStringUni(cur.p) == Id;
                        PropVariantClear(ref cur);
                        if (same) return;
                    }
                    Set(st, KeyId, Id);
                    st.Commit();
                }
                finally { Marshal.ReleaseComObject(st); }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ Windows calls
    static class Native
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern void SHChangeNotify(int eventId, int flags, string item1, IntPtr item2);
        public static void ShellChanged(string path) { try { SHChangeNotify(0x2000, 0x0005, path, IntPtr.Zero); } catch { } } // SHCNE_UPDATEITEM, SHCNF_PATHW

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        public static extern bool SpiGetInt(uint action, uint param, ref int value, uint flags);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        public static extern bool SpiSet(uint action, uint param, IntPtr value, uint flags);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        public static extern bool SpiArr(uint action, uint param, int[] value, uint flags);
        [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

        // ---- Raw input (reads the mouse's own movement counts, before Windows speed/acceleration)
        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICE { public ushort UsagePage; public ushort Usage; public uint Flags; public IntPtr Target; }
        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICELIST { public IntPtr Device; public uint Type; }
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
        [DllImport("user32.dll")]
        public static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);
        [DllImport("user32.dll")]
        public static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[] list, ref uint count, uint size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, StringBuilder data, ref uint size);

        // ---- Reading a device's product name
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)]
        public static extern bool HidD_GetProductString(Microsoft.Win32.SafeHandles.SafeFileHandle device, StringBuilder buffer, int length);
    }

    // ------------------------------------------------------------------ Button tester
    class ButtonTester : Control
    {
        readonly HashSet<MouseButtons> down = new HashSet<MouseButtons>();
        readonly Dictionary<MouseButtons, int> counts = new Dictionary<MouseButtons, int>();
        readonly Dictionary<MouseButtons, long> lastDown = new Dictionary<MouseButtons, long>();
        readonly Stopwatch sw = Stopwatch.StartNew();
        int wheelUp, wheelDown, tiltLeft, tiltRight;
        public int Chatter;
        public string LastEvent = "";
        public event EventHandler Updated;

        static readonly MouseButtons[] All = { MouseButtons.Left, MouseButtons.Right, MouseButtons.Middle, MouseButtons.XButton1, MouseButtons.XButton2 };

        public ButtonTester()
        {
            SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Surface;
            Cursor = Cursors.Hand;
        }

        public static string NameOf(MouseButtons b)
        {
            switch (b)
            {
                case MouseButtons.Left: return "Left";
                case MouseButtons.Right: return "Right";
                case MouseButtons.Middle: return "Wheel click";
                case MouseButtons.XButton1: return "Back (side)";
                case MouseButtons.XButton2: return "Forward (side)";
            }
            return b.ToString();
        }

        public void Reset()
        {
            down.Clear(); counts.Clear(); lastDown.Clear();
            wheelUp = wheelDown = tiltLeft = tiltRight = Chatter = 0;
            LastEvent = "";
            Invalidate();
            Raise();
        }

        void Raise() { if (Updated != null) Updated(this, EventArgs.Empty); }

        protected override void OnMouseEnter(EventArgs e) { Focus(); base.OnMouseEnter(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            down.Add(e.Button);
            int c; counts.TryGetValue(e.Button, out c); counts[e.Button] = c + 1;
            long now = sw.ElapsedMilliseconds;
            long prev;
            if (lastDown.TryGetValue(e.Button, out prev) && now - prev < 50)
            {
                Chatter++;
                LastEvent = NameOf(e.Button) + " clicked twice in only " + (now - prev) + " ms. If you only clicked once, this button may be double-clicking by itself.";
            }
            else LastEvent = NameOf(e.Button) + " pressed.";
            lastDown[e.Button] = now;
            Invalidate(); Raise();
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            down.Remove(e.Button);
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (e.Delta > 0) wheelUp++; else wheelDown++;
            LastEvent = e.Delta > 0 ? "Wheel rolled up." : "Wheel rolled down.";
            Invalidate(); Raise();
            base.OnMouseWheel(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x020E) // WM_MOUSEHWHEEL (wheel tilt)
            {
                int delta = (short)(((long)m.WParam >> 16) & 0xFFFF);
                if (delta > 0) tiltRight++; else tiltLeft++;
                LastEvent = delta > 0 ? "Wheel tilted right." : "Wheel tilted left.";
                Invalidate(); Raise();
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        static System.Drawing.Drawing2D.GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new System.Drawing.Drawing2D.GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float s = Height / 320f;                 // scale with DPI
            float bx = 90 * s, by = 30 * s, bw = 150 * s, bh = 250 * s;
            var body = new RectangleF(bx, by, bw, bh);
            Color idle = Ui.Input, on = Ui.Accent, line = Ui.Border;

            using (var bodyPath = Round(body, 70 * s))
            {
                using (var ib = new SolidBrush(idle)) g.FillPath(ib, bodyPath);
                var old = g.Clip;
                g.SetClip(bodyPath);
                using (var b = new SolidBrush(down.Contains(MouseButtons.Left) ? on : Ui.ButtonBg))
                    g.FillRectangle(b, bx, by, bw / 2, 100 * s);
                using (var b = new SolidBrush(down.Contains(MouseButtons.Right) ? on : Ui.ButtonBg))
                    g.FillRectangle(b, bx + bw / 2, by, bw / 2, 100 * s);
                g.Clip = old;
                using (var pen = new Pen(line, 2 * s))
                {
                    g.DrawPath(pen, bodyPath);
                    g.DrawLine(pen, bx + bw / 2, by, bx + bw / 2, by + 100 * s);
                    g.DrawLine(pen, bx, by + 100 * s, bx + bw, by + 100 * s);
                }
            }
            using (var wheel = Round(new RectangleF(bx + bw / 2 - 10 * s, by + 26 * s, 20 * s, 46 * s), 9 * s))
            using (var b = new SolidBrush(down.Contains(MouseButtons.Middle) ? on : Color.FromArgb(148, 163, 184)))
                g.FillPath(b, wheel);
            // Side buttons on the left edge
            var fwd = new RectangleF(bx - 12 * s, by + 120 * s, 16 * s, 34 * s);
            var back = new RectangleF(bx - 12 * s, by + 160 * s, 16 * s, 34 * s);
            using (var p1 = Round(fwd, 6 * s))
            using (var b1 = new SolidBrush(down.Contains(MouseButtons.XButton2) ? on : Ui.ToggleOff))
                g.FillPath(b1, p1);
            using (var p2 = Round(back, 6 * s))
            using (var b2 = new SolidBrush(down.Contains(MouseButtons.XButton1) ? on : Ui.ToggleOff))
                g.FillPath(b2, p2);
            Ui.DrawText(g, "Forward", Ui.Zf(Ui.Small), new Rectangle(0, (int)(fwd.Y + 6 * s), (int)(bx - 16 * s), 24), Ui.Muted, TextFormatFlags.Right);
            Ui.DrawText(g, "Back", Ui.Zf(Ui.Small), new Rectangle(0, (int)(back.Y + 6 * s), (int)(bx - 16 * s), 24), Ui.Muted, TextFormatFlags.Right);

            // Counters on the right
            int x = (int)(bx + bw + 50 * s), y = (int)(30 * s), lh = Ui.Base.Height + 8;
            Ui.DrawText(g, "Presses", Ui.Zf(Ui.Bold), new Point(x, y), Ui.Text);
            y += lh;
            foreach (var btn in All)
            {
                int c; counts.TryGetValue(btn, out c);
                Ui.DrawText(g, NameOf(btn), Ui.Zf(Ui.Base), new Point(x, y), down.Contains(btn) ? Ui.Accent : Ui.BodyText);
                Ui.DrawText(g, c.ToString(), Ui.Zf(Ui.Bold), new Point(x + (int)(170 * s), y), c > 0 ? Ui.Green : Ui.Muted);
                y += lh;
            }
            y += 6;
            Ui.DrawText(g, "Wheel  ↑ " + wheelUp + "   ↓ " + wheelDown, Ui.Zf(Ui.Base), new Point(x, y), Ui.BodyText);
            y += lh;
            Ui.DrawText(g, "Tilt   ← " + tiltLeft + "   → " + tiltRight, Ui.Zf(Ui.Base), new Point(x, y), Ui.BodyText);
            using (var pen = new Pen(line) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    // ------------------------------------------------------------------ Key tester (any keyboard)
    class KeyTester : Control
    {
        class K { public int Id; public string Label; public float X, Y, W; }
        static readonly List<K> KeyMap = BuildLayout();
        readonly HashSet<int> down = new HashSet<int>();
        readonly HashSet<int> tested = new HashSet<int>();
        readonly Dictionary<int, long> lastUp = new Dictionary<int, long>();
        readonly Stopwatch sw = Stopwatch.StartNew();
        public int MaxTogether, Chatter, Presses;
        public string LastEvent = "";
        public event EventHandler Updated;

        static readonly Font Tiny = new Font("Segoe UI", 7F);

        public KeyTester()
        {
            SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Surface;
            Cursor = Cursors.Hand;
        }

        public int Total { get { return KeyMap.Count; } }
        public int Tested { get { return KeyMap.Count(k => tested.Contains(k.Id)); } }

        static List<K> BuildLayout()
        {
            var l = new List<K>();
            Action<int, string, float, float, float> add = (id, label, x, y, w) => l.Add(new K { Id = id, Label = label, X = x, Y = y, W = w });
            add(0x1B, "Esc", 0, 0, 1);
            for (int i = 0; i < 12; i++) add(0x70 + i, "F" + (i + 1), 2 + i + (i / 4) * 0.5f, 0, 1);
            add(0x2C, "PrtSc", 15.25f, 0, 1); add(0x91, "ScrLk", 16.25f, 0, 1); add(0x13, "Pause", 17.25f, 0, 1);
            int[] r1 = { 0xC0, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x30, 0xBD, 0xBB };
            string[] n1 = { "`", "1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "-", "=" };
            for (int i = 0; i < r1.Length; i++) add(r1[i], n1[i], i, 1.5f, 1);
            add(0x08, "Backspace", 13, 1.5f, 2);
            add(0x2D, "Ins", 15.25f, 1.5f, 1); add(0x24, "Home", 16.25f, 1.5f, 1); add(0x21, "PgUp", 17.25f, 1.5f, 1);
            add(0x09, "Tab", 0, 2.5f, 1.5f);
            string q = "QWERTYUIOP";
            for (int i = 0; i < q.Length; i++) add(q[i], q[i].ToString(), 1.5f + i, 2.5f, 1);
            add(0xDB, "[", 11.5f, 2.5f, 1); add(0xDD, "]", 12.5f, 2.5f, 1); add(0xDC, "\\", 13.5f, 2.5f, 1.5f);
            add(0x2E, "Del", 15.25f, 2.5f, 1); add(0x23, "End", 16.25f, 2.5f, 1); add(0x22, "PgDn", 17.25f, 2.5f, 1);
            add(0x14, "Caps", 0, 3.5f, 1.75f);
            string a = "ASDFGHJKL";
            for (int i = 0; i < a.Length; i++) add(a[i], a[i].ToString(), 1.75f + i, 3.5f, 1);
            add(0xBA, ";", 10.75f, 3.5f, 1); add(0xDE, "'", 11.75f, 3.5f, 1); add(0x0D, "Enter", 12.75f, 3.5f, 2.25f);
            add(0xA0, "Shift", 0, 4.5f, 2.25f);
            string z = "ZXCVBNM";
            for (int i = 0; i < z.Length; i++) add(z[i], z[i].ToString(), 2.25f + i, 4.5f, 1);
            add(0xBC, ",", 9.25f, 4.5f, 1); add(0xBE, ".", 10.25f, 4.5f, 1); add(0xBF, "/", 11.25f, 4.5f, 1);
            add(0xA1, "Shift", 12.25f, 4.5f, 2.75f);
            add(0x26, "↑", 16.25f, 4.5f, 1);
            add(0xA2, "Ctrl", 0, 5.5f, 1.25f); add(0x5B, "Win", 1.25f, 5.5f, 1.25f); add(0xA4, "Alt", 2.5f, 5.5f, 1.25f);
            add(0x20, "Space", 3.75f, 5.5f, 6.25f);
            add(0xA5, "Alt", 10, 5.5f, 1.25f); add(0x5C, "Win", 11.25f, 5.5f, 1.25f); add(0x5D, "Menu", 12.5f, 5.5f, 1.25f); add(0xA3, "Ctrl", 13.75f, 5.5f, 1.25f);
            add(0x25, "←", 15.25f, 5.5f, 1); add(0x28, "↓", 16.25f, 5.5f, 1); add(0x27, "→", 17.25f, 5.5f, 1);
            return l;
        }

        // Turns a key message into one id per physical key (left and right Shift/Ctrl/Alt apart, numpad apart).
        static int IdOf(Message m)
        {
            int vk = (int)((long)m.WParam & 0xFF);
            long lp = (long)m.LParam;
            int scan = (int)((lp >> 16) & 0xFF);
            bool ext = ((lp >> 24) & 1) != 0;
            if (vk == 0x10) return scan == 0x36 ? 0xA1 : 0xA0;
            if (vk == 0x11) return ext ? 0xA3 : 0xA2;
            if (vk == 0x12) return ext ? 0xA5 : 0xA4;
            if (vk == 0x0D && ext) return 0x100D;
            if (!ext && ((vk >= 0x21 && vk <= 0x28) || vk == 0x2D || vk == 0x2E)) return 0x1000 + vk;   // numpad with Num Lock off
            return vk;
        }

        public static string NameOf(int id)
        {
            foreach (var k in KeyMap) if (k.Id == id) return k.Id == 0xA0 || k.Id == 0xA2 || k.Id == 0xA4 ? "Left " + k.Label : k.Id == 0xA1 || k.Id == 0xA3 || k.Id == 0xA5 ? "Right " + k.Label : k.Label;
            if (id == 0x100D) return "Numpad Enter";
            if (id >= 0x60 && id <= 0x69) return "Numpad " + (id - 0x60);
            if (id > 0x1000) return "Numpad key";
            if (id >= 0x6A && id <= 0x6F) return "Numpad " + "*+ -./"[id - 0x6A];
            if (id == 0x90) return "Num Lock";
            if (id >= 0x7C && id <= 0x87) return "F" + (id - 0x6F);
            if (id >= 0xA6 && id <= 0xB7) return "Media key";
            return "Key " + id;
        }

        public void Reset()
        {
            down.Clear(); tested.Clear(); lastUp.Clear();
            MaxTogether = Chatter = Presses = 0;
            LastEvent = "";
            Invalidate(); Raise();
        }

        void Raise() { if (Updated != null) Updated(this, EventArgs.Empty); }

        protected override bool IsInputKey(Keys keyData) { return true; }
        protected override void OnMouseDown(MouseEventArgs e) { Focus(); base.OnMouseDown(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); Raise(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { down.Clear(); Invalidate(); Raise(); base.OnLostFocus(e); }

        void Press(int id)
        {
            long now = sw.ElapsedMilliseconds, up;
            Presses++;
            tested.Add(id);
            if (lastUp.TryGetValue(id, out up) && now - up < 30)
            {
                Chatter++;
                LastEvent = NameOf(id) + " pressed again only " + (now - up) + " ms after letting go. If you pressed it once, this key may be chattering.";
            }
            else LastEvent = NameOf(id) + " pressed.";
        }

        protected override void WndProc(ref Message m)
        {
            int msg = m.Msg;
            if (msg == 0x0100 || msg == 0x0104)          // WM_KEYDOWN, WM_SYSKEYDOWN
            {
                int id = IdOf(m);
                bool repeat = (((long)m.LParam >> 30) & 1) != 0;
                if (!repeat && !down.Contains(id))
                {
                    down.Add(id);
                    Press(id);
                    if (down.Count > MaxTogether) MaxTogether = down.Count;
                    Invalidate(); Raise();
                }
                m.Result = IntPtr.Zero;
                return;                                   // keeps Alt, F10 and Alt+F4 from acting on the window
            }
            if (msg == 0x0101 || msg == 0x0105)          // WM_KEYUP, WM_SYSKEYUP
            {
                int id = IdOf(m);
                if (!down.Remove(id)) Press(id);          // Print Screen only sends key-up
                lastUp[id] = sw.ElapsedMilliseconds;
                Invalidate(); Raise();
                m.Result = IntPtr.Zero;
                return;
            }
            if (msg == 0x0102 || msg == 0x0106) { m.Result = IntPtr.Zero; return; }   // WM_CHAR, WM_SYSCHAR
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float u = Math.Min((Width - 16) / 18.25f, (Height - 16) / 6.5f);
            float ox = (Width - u * 18.25f) / 2, oy = (Height - u * 6.5f) / 2;
            Color testedColor = Ui.Mix(Ui.Green, Ui.Input, 0.55);
            foreach (var k in KeyMap)
            {
                var r = new RectangleF(ox + k.X * u + 2, oy + k.Y * u + 2, k.W * u - 4, u - 4);
                bool on = down.Contains(k.Id), done = tested.Contains(k.Id);
                Color fill = on ? Ui.Accent : done ? testedColor : Ui.Input;
                using (var p = new System.Drawing.Drawing2D.GraphicsPath())
                {
                    float d = Math.Min(8, r.Height / 3);
                    p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                    p.CloseFigure();
                    using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                    using (var pen = new Pen(on ? Ui.Accent : Ui.Border)) g.DrawPath(pen, p);
                }
                Color tc = on ? Color.White : Ui.Text;
                var font = TextRenderer.MeasureText(k.Label, Ui.Zf(Ui.Small)).Width > r.Width - 2 ? Tiny : Ui.Small;
                Ui.DrawText(g, k.Label, Ui.Zf(font), Rectangle.Round(r), tc,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
       }
    }

    // Keychron and Lemokey keyboards with Keychron's own QMK firmware (the same commands Keychron Launcher sends).
    // Raw HID channel 0xFF60/0x61, 32-byte reports: [0xA7 misc group, sub-command, data...].
    // Misc 0x01 answers a feature mask at byte 5 (bit 0x20 = report rate); 0x0D gets and 0x0E sets the rate as
    // a divider 0..6: 8000 Hz >> divider. The answer has status at byte 2 (0 = ok).
    class KeychronKeyboard : IDisposable
    {
        public static readonly int[] AllRates = { 8000, 4000, 2000, 1000, 500, 250, 125 };
        internal static readonly string[] Vids = { "vid_3434&", "vid_362d&" };   // Keychron, Lemokey

        FileStream fs;
        int inLen, outLen;
        IAsyncResult pending;
        byte[] pendingBuf;
        public string Name;

        public static bool Present()
        {
            try { return Hid.Paths().Any(p => { var l = p.ToLowerInvariant(); return Vids.Any(v => l.Contains(v)); }); }
            catch { return false; }
        }

        // Opens the first Keychron or Lemokey keyboard that says it can change its polling rate.
        public static KeychronKeyboard Open()
        {
            foreach (var path in Hid.Paths())
            {
                string p = path.ToLowerInvariant();
                if (!Vids.Any(v => p.Contains(v))) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                if (caps.UsagePage != 0xFF60 || caps.Usage != 0x61 || caps.OutputReportByteLength < 33) continue;
                var h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                var k = new KeychronKeyboard { fs = new FileStream(h, FileAccess.ReadWrite, 1, true), inLen = caps.InputReportByteLength, outLen = caps.OutputReportByteLength };
                k.Name = (p.Contains("vid_362d&") ? "Lemokey" : "Keychron") + " keyboard";
                try
                {
                    var r = k.Ask(0x01, null);
                    if (r != null && r.Length > 5 && r[2] == 0 && (r[5] & 0x20) != 0) return k;
                }
                catch { }
                k.Dispose();
            }
            return null;
        }

        byte[] ReadOne(int timeoutMs)
        {
            if (pending == null)
            {
                pendingBuf = new byte[inLen];
                pending = fs.BeginRead(pendingBuf, 0, pendingBuf.Length, null, null);
            }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, timeoutMs))) return null;
            int n;
            try { n = fs.EndRead(pending); }
            finally { pending = null; }
            return n > 0 ? (byte[])pendingBuf.Clone() : null;
        }

        // Sends [0xA7, sub, args...] and returns the answer without the report id (or null).
        byte[] Ask(byte sub, byte[] args, int timeoutMs = 600)
        {
            while (ReadOne(0) != null) { }
            var msg = new byte[outLen];          // msg[0] = report id 0
            msg[1] = 0xA7; msg[2] = sub;
            if (args != null) Array.Copy(args, 0, msg, 3, Math.Min(args.Length, outLen - 3));
            var w = fs.BeginWrite(msg, 0, msg.Length, null, null);
            if (!w.AsyncWaitHandle.WaitOne(1000)) throw new TimeoutException("The keyboard did not accept the message.");
            fs.EndWrite(w);
            int deadline = Environment.TickCount + timeoutMs;
            while (true)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                var r = ReadOne(left);
                if (r == null) return null;
                if (r.Length < 4) continue;
                if (r[1] == 0xFF) return null;               // the keyboard doesn't know the command
                if (r[1] == 0xA7 && r[2] == sub) return r.Skip(1).ToArray();
            }
        }

        public List<int> Rates { get { return AllRates.ToList(); } }

        public int GetRate()
        {
            var r = Ask(0x0D, null);
            if (r != null && r.Length > 3 && r[2] == 0 && r[3] < AllRates.Length) return AllRates[r[3]];
            return 0;
        }

        public void SetRate(int hz)
        {
            int idx = Array.IndexOf(AllRates, hz);
            if (idx < 0) throw new ArgumentException("Unsupported rate");
            var r = Ask(0x0E, new byte[] { (byte)idx });
            if (r != null && r.Length > 2 && r[2] != 0) throw new Exception("The keyboard said no to " + hz + " Hz.");
        }

        public void Dispose()
        {
            try { if (fs != null) fs.Dispose(); } catch { }
            fs = null;
        }
    }

    // ------------------------------------------------------------------ Logitech polling rate (HID++ 2.0)
    static class Hid
    {
        [DllImport("hid.dll")] public static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll")] public static extern bool HidD_GetPreparsedData(Microsoft.Win32.SafeHandles.SafeFileHandle h, out IntPtr pp);
        [DllImport("hid.dll")] public static extern bool HidD_FreePreparsedData(IntPtr pp);
        [DllImport("hid.dll")] public static extern bool HidD_SetNumInputBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle h, int n);
        [DllImport("hid.dll")] public static extern int HidP_GetCaps(IntPtr pp, ref HIDP_CAPS caps);

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr hwnd, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, uint index, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int size, out int required, IntPtr devInfo);
        [DllImport("setupapi.dll")] public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        public static List<string> Paths()
        {
            var list = new List<string>();
            Guid g;
            HidD_GetHidGuid(out g);
            IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
            if (set == IntPtr.Zero || set == (IntPtr)(-1)) return list;
            try
            {
                var d = new SP_DEVICE_INTERFACE_DATA();
                d.cbSize = Marshal.SizeOf(d);
                for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d); i++)
                {
                    int req;
                    SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    if (req <= 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal(req);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero))
                            list.Add(Marshal.PtrToStringUni(buf + 4));
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return list;
        }

        public static bool GetCaps(string path, out HIDP_CAPS caps)
        {
            caps = new HIDP_CAPS();
            using (var h = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                IntPtr pp;
                if (!HidD_GetPreparsedData(h, out pp)) return false;
                try { return HidP_GetCaps(pp, ref caps) == 0x00110000; } // HIDP_STATUS_SUCCESS
                finally { HidD_FreePreparsedData(pp); }
            }
        }
    }

    // GameSir Tarantula CE, G7 Pro 8K and K2 8K: talks the same way GameSir Connect does.
    // Messages are 64-byte reports with id 15 on the 0xFFF0 channel: [15, command, ...].
    // Settings live in profiles (1-4, Shift = 5). Each profile is 1935 bytes:
    // 32-byte name, then 32 bytes of "function data" whose byte 14 is the polling rate gear.
    class GameSirPad : IDisposable
    {
        // GameSir models that use this exact protocol and profile layout (checked against GameSir Connect 1.14.5).
        internal static readonly Dictionary<string, string> Supported = new Dictionary<string, string>
        {
            { "103d", "GameSir Tarantula CE" }, { "090d", "GameSir Tarantula CE" },
            { "10b7", "GameSir G7 Pro 8K" }, { "10b9", "GameSir G7 Pro 8K" }, { "10cd", "GameSir G7 Pro 8K" }, { "10ce", "GameSir G7 Pro 8K" },
            { "10c5", "GameSir G7 Pro 8K" }, { "10c6", "GameSir G7 Pro 8K" }, { "10fd", "GameSir G7 Pro 8K" }, { "10fe", "GameSir G7 Pro 8K" },
            { "10c7", "GameSir G7 Pro 8K" }, { "10c8", "GameSir G7 Pro 8K" }, { "10c9", "GameSir G7 Pro 8K" }, { "10ca", "GameSir G7 Pro 8K" },
            { "10cb", "GameSir G7 Pro 8K" }, { "10cc", "GameSir G7 Pro 8K" }, { "1032", "GameSir G7 Pro 8K" }, { "1033", "GameSir G7 Pro 8K" },
            { "1034", "GameSir G7 Pro 8K" }, { "1035", "GameSir G7 Pro 8K" }, { "10fb", "GameSir G7 Pro 8K" }, { "10fc", "GameSir G7 Pro 8K" },
            { "108e", "GameSir K2 8K" }, { "109f", "GameSir K2 8K" },
        };
        // Other GameSir models: shown by name, but their settings are stored differently.
        internal static readonly Dictionary<string, string> OtherModels = new Dictionary<string, string>
        {
            { "100f", "GameSir Nova 2 Lite" }, { "1141", "GameSir Nova Vision" }, { "10bd", "GameSir Nova Vision" },
            { "101d", "GameSir Cyclone 2" }, { "102a", "GameSir Cyclone 2" }, { "1053", "GameSir Cyclone 2" }, { "100b", "GameSir Cyclone 2" },
            { "1050", "GameSir Tarantula Pro" }, { "103e", "GameSir Tarantula Pro / Nova Pro" }, { "100e", "GameSir Nova Pro" },
            { "1093", "GameSir Tegenaria Lite" }, { "105a", "GameSir T3XS" }, { "10be", "GameSir T3XS" },
        };
        internal static IEnumerable<string> Ids { get { return Supported.Keys.Select(p => "vid_3537&pid_" + p); } }

        // Name for a GameSir found in a device path, and whether its settings can be changed here.
        public static string ModelName(IEnumerable<string> lowerPaths, out bool supported)
        {
            supported = false;
            string other = null;
            foreach (var p in lowerPaths)
            {
                var m = Regex.Match(p, "vid_3537&pid_([0-9a-f]{4})");
                if (!m.Success) continue;
                string name;
                if (Supported.TryGetValue(m.Groups[1].Value, out name)) { supported = true; return name; }
                if (other == null && OtherModels.TryGetValue(m.Groups[1].Value, out name)) other = name;
            }
            return other;
        }
        public const int RateOffset = 32 + 14, ShiftProfile = 5;
        // Gear numbers used by GameSir: 0 = 250 Hz, 1 = 500 Hz, 2 = 1000 Hz (8K models add 3-5).
        public static readonly int[] GearHz = { 250, 500, 1000, 2000, 4000, 8000 };

        FileStream fs;
        int inLen, outLen;
        IAsyncResult pending;
        byte[] pendingBuf;
        bool beat;

        // Where things are in this model's profile (0 = not known, left alone). Name, settings and the 16 main
        // buttons are at the same places on every GameSir that answers here. Layouts as GameSir Connect and Stick Labs use them:
        // Tarantula CE: 1935 bytes, 9 extra buttons of 169 from 176, triggers at 1697, sticks at 1761.
        // G7 Pro 8K: 1070 bytes, 4 extra buttons of 169 from 176, triggers at 852, sticks at 916.
        public int BackAt { get; private set; }      // L4, then R4 169 bytes later
        public int TriggerAt { get; private set; }   // LT, then RT 32 bytes later
        public int StickAt { get; private set; }     // left stick, then right stick 36 bytes later
        public bool FullLayout { get { return BackAt > 0 && TriggerAt > 0; } }
        public bool IsG7Pro { get; private set; }
        // Tarantula CE: 7 more buttons after L4 and R4 (C1-C4, T1-T3), in the same 169-byte entries.
        public bool HasExtraButtons { get; private set; }
        static readonly string[] T3ceIds = { "103d", "10ff", "090d" };

        void SetLayout(string pid)
        {
            string name;
            if (T3ceIds.Contains(pid)) { BackAt = 176; TriggerAt = 1697; StickAt = 1761; HasExtraButtons = true; }
            else if (Supported.TryGetValue(pid, out name) && name.Contains("G7 Pro")) { BackAt = 176; TriggerAt = 852; StickAt = 916; IsG7Pro = true; }
        }

        public static GameSirPad Open() { return Open(false); }

        // anyModel: also other GameSir controllers that talk the same way (only the first part of their profile is used).
        public static GameSirPad Open(bool anyModel)
        {
            foreach (var path in Hid.Paths())
            {
                string p = path.ToLowerInvariant();
                bool known = Ids.Any(id => p.Contains(id));
                var pm = Regex.Match(p, "pid_([0-9a-f]{4})");
                if (!known && !(anyModel && p.Contains("vid_3537"))) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                if (caps.UsagePage != 0xFFF0 || caps.OutputReportByteLength < 16) continue;
                var h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                var pad = new GameSirPad { fs = new FileStream(h, FileAccess.ReadWrite, 1, true), inLen = caps.InputReportByteLength, outLen = caps.OutputReportByteLength };
                if (pm.Success) pad.SetLayout(pm.Groups[1].Value);
                return pad;
            }
            return null;
        }

        // Reads any length of a profile, 58 bytes at a time.
        public byte[] ReadProfileRange(int profile, int offset, int length)
        {
            var all = new byte[length];
            for (int done = 0; done < length; )
            {
                var part = ReadProfile(profile, offset + done, Math.Min(58, length - done));
                if (part == null || part.Length == 0) return null;
                Array.Copy(part, 0, all, done, Math.Min(part.Length, length - done));
                done += part.Length;
            }
            return all;
        }

        void Write(byte[] cmd)
        {
            var msg = new byte[outLen];
            Array.Copy(cmd, msg, Math.Min(cmd.Length, outLen));
            var w = fs.BeginWrite(msg, 0, msg.Length, null, null);
            if (!w.AsyncWaitHandle.WaitOne(1000)) throw new TimeoutException("The controller did not accept the message.");
            fs.EndWrite(w);
        }

        byte[] ReadOne(int timeoutMs)
        {
            if (pending == null)
            {
                pendingBuf = new byte[inLen];
                pending = fs.BeginRead(pendingBuf, 0, pendingBuf.Length, null, null);
            }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, timeoutMs))) return null;
            int n;
            try { n = fs.EndRead(pending); }
            finally { pending = null; }
            return n > 0 ? (byte[])pendingBuf.Clone() : null;
        }

        // Sends a command and waits for the answer that "match" accepts (gamepad state reports are skipped).
        byte[] Exchange(byte[] cmd, Func<byte[], bool> match, int timeoutMs = 800)
        {
            while (ReadOne(0) != null) { }
            if (!beat) { beat = true; HeartBeat(); Thread.Sleep(30); while (ReadOne(0) != null) { } }
            Write(cmd);
            int deadline = Environment.TickCount + timeoutMs;
            while (true)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                var r = ReadOne(left);
                if (r == null) return null;
                if (r.Length > 2 && r[0] == 16 && match(r)) return r;   // answers come back as report 16
            }
        }

        public string FirmwareVersion()
        {
            var r = Exchange(new byte[] { 15, 9 }, a => a[1] == 10);
            if (r == null || r.Length < 9) return null;
            var sb = new StringBuilder();
            for (int i = 2; i < Math.Min(r.Length, 16); i++) if (r[i] >= 32 && r[i] < 127) sb.Append((char)r[i]);
            string v = sb.ToString();
            if (v.Length == 4 && v[0] == '0') v = v[1] + "." + v[2] + "." + v[3];
            return v;
        }

        public int CurrentProfile()
        {
            var r = Exchange(new byte[] { 15, 11 }, a => a[1] == 12);
            return r == null ? -1 : r[2];
        }

        // Reads part of a profile (at most 58 bytes).
        public byte[] ReadProfile(int profile, int offset, int length)
        {
            length = Math.Min(58, length);
            var r = Exchange(new byte[] { 15, 4, (byte)profile, (byte)(offset >> 8), (byte)(offset & 255), (byte)length },
                a => a[1] == 5 && a[2] == profile && a[3] == (byte)(offset >> 8) && a[4] == (byte)(offset & 255));
            if (r == null || r.Length < 6 + r[5]) return null;
            var data = new byte[r[5]];
            Array.Copy(r, 6, data, 0, data.Length);
            return data;
        }

        // Writes bytes into a profile, the same way GameSir Connect saves a changed setting.
        public bool WriteProfile(int profile, int offset, byte[] data)
        {
            for (int tries = 0; tries < 5; tries++)
            {
                var cmd = new byte[6 + data.Length];
                cmd[0] = 15; cmd[1] = 3; cmd[2] = (byte)profile; cmd[3] = (byte)(offset >> 8); cmd[4] = (byte)(offset & 255); cmd[5] = (byte)data.Length;
                Array.Copy(data, 0, cmd, 6, data.Length);
                var r = Exchange(cmd, a => a[1] == 6, 1000);
                if (r == null) return false;
                if (r[2] != 1) return true;           // 1 = busy, try again
                Thread.Sleep(100);
            }
            return false;
        }

        public int GetRateGear(int profile)
        {
            var d = ReadProfile(profile, 0, 58);
            return d == null || d.Length <= RateOffset ? -1 : d[RateOffset];
        }

        // Sets the polling rate in every profile so it stays the same when you switch profiles.
        public bool SetRateGear(int gear)
        {
            bool ok = true;
            for (int p = 1; p <= ShiftProfile; p++)
                ok &= WriteProfile(p, RateOffset, new[] { (byte)gear });
            return ok;
        }

        public void HeartBeat() { Write(new byte[] { 15, 242, 0 }); }

        // Calibration, the same steps GameSir Connect uses. parts: 1 = left stick, 2 = right stick, 4 = LT, 8 = RT.
        public void CalibrationStart(int parts) { Write(new byte[] { 15, 254, 0, (byte)parts }); }
        public void CalibrationFinish() { Write(new byte[] { 15, 254, 1, 0 }); }
        public void CalibrationCancel() { Write(new byte[] { 15, 254, 2, 0 }); }

        // Reads the latest state report: which parts have passed calibration (same bits as above), or -1.
        public int CalibrationPassed(int timeoutMs)
        {
            int deadline = Environment.TickCount + timeoutMs, result = -1;
            while (true)
            {
                int left = deadline - Environment.TickCount;
                var r = ReadOne(Math.Max(0, left));
                if (r == null) return result;
                if (r[0] == 18 && r.Length > 26) { result = r[26] & 15; if (ReadOne(0) == null) return result; }
                if (left <= 0) return result;
            }
        }
        public static int GearToHz(int gear) { return gear >= 0 && gear < GearHz.Length ? GearHz[gear] : 0; }

        public void Dispose() { try { fs.Dispose(); } catch { } }
    }

    // Button and other settings in one GameSir profile, at the same places GameSir Connect keeps them:
    // 32-byte name, 32 bytes of settings (rumble, d-pad lock, ABXY swap...), 16 buttons of 7 bytes from byte 64,
    // then 9 extra buttons of 169 bytes (L4 and R4 first), then LT and RT (32 bytes each, the button part at byte 11).
    // Every button entry is [turbo, turbo speed, changed (0/1), does 1, does 2, does 3, toggle].
    class GsSettings
    {
        public static readonly string[] Slots = { "D-pad up", "D-pad down", "D-pad left", "D-pad right", "LB", "RB", "LS (press)", "RS (press)",
                                                  "A", "B", "X", "Y", "Home", "View", "Menu", "Capture", "L4", "R4", "LT", "RT",
                                                  "C1", "C2", "C3", "C4", "T1", "T2", "T3" };
        public const int Count = 27, L4 = 16, R4 = 17, LT = 18, RT = 19, C1 = 20, Nothing = 255;
        // Buttons with no job of their own (back and extra buttons): not set = they do nothing.
        public static bool IsExtra(int slot) { return slot == L4 || slot == R4 || slot >= C1; }
        // What each button can be set to, in menu order (GameSir's numbers: 1-16 the buttons above, 19 LT, 20 RT).
        public static readonly int[] Targets = { 9, 10, 11, 12, 5, 6, 19, 20, 7, 8, 1, 2, 3, 4, 14, 15, 13, 16 };

        public int[] Map = new int[Count];     // 0 = its normal job (L4/R4: not set), else the number of what it does now
        public bool[] Has = new bool[Count];   // false: this model's layout for it isn't known, so it is left alone
        public int Rumble = -1;                // 0-100
        public bool DpadLock, AbxySwap;
        public int Profile;

        public static int OwnCode(int slot) { return slot < C1 ? slot + 1 : slot + 11; }   // 17 L4, 18 R4, 19 LT, 20 RT, 31-37 C1-T3
        public static string CodeName(int code)
        {
            if (code == Nothing) return "Nothing";
            if (code >= 1 && code <= 20) return Slots[code - 1];
            if (code >= 31 && code <= 37) return Slots[code - 11];
            return "Other (" + code + ")";
        }
        public string Does(int slot)
        {
            int m = Map[slot];
            if (m == 0) return IsExtra(slot) ? "Nothing" : "normal";
            return CodeName(m);
        }
        public bool IsChanged(int slot) { return Map[slot] != 0; }

        int backAt, triggerAt;
        int MapAt(int slot)
        {
            if (slot < 16) return 64 + slot * 7 + 2;
            if (slot == L4) return backAt + 2;
            if (slot == R4) return backAt + 169 + 2;
            if (slot >= C1) return backAt + (slot - C1 + 2) * 169 + 2;
            return triggerAt + (slot == LT ? 0 : 32) + 11;
        }

        public GsSettings Clone()
        {
            var c = (GsSettings)MemberwiseClone();
            c.Map = (int[])Map.Clone(); c.Has = (bool[])Has.Clone();
            return c;
        }

        public bool SameAs(GsSettings o)
        {
            return o != null && Map.SequenceEqual(o.Map) && Rumble == o.Rumble && DpadLock == o.DpadLock && AbxySwap == o.AbxySwap;
        }

        // Reads one profile. Returns null if the controller doesn't answer; throws if the bytes don't look like GameSir's layout.
        public static GsSettings Read(GameSirPad k, int profile)
        {
            var fun = k.ReadProfileRange(profile, 32, 32);
            var keys = k.ReadProfileRange(profile, 64, 112);
            if (fun == null || keys == null) return null;
            var g = new GsSettings { Profile = profile, backAt = k.BackAt, triggerAt = k.TriggerAt };
            for (int i = 0; i < 16; i++)
            {
                int en = keys[i * 7 + 2], v = keys[i * 7 + 3];
                if (en > 1) throw new InvalidDataException("This controller keeps its buttons in a different way.");
                g.Map[i] = en == 1 && v != OwnCode(i) ? v : 0;
                g.Has[i] = true;
            }
            var more = new List<int> { L4, R4, LT, RT };
            if (k.HasExtraButtons && k.BackAt > 0) for (int s = C1; s < Count; s++) more.Add(s);
            foreach (int slot in more)
            {
                if (slot <= R4 || slot >= C1 ? k.BackAt <= 0 : k.TriggerAt <= 0) continue;
                {
                    var b = k.ReadProfileRange(profile, g.MapAt(slot), 2);
                    if (b == null || b[0] > 1) continue;
                    g.Map[slot] = b[0] == 1 && b[1] != 0 && !(slot >= LT && b[1] == OwnCode(slot)) ? b[1] : 0;   // own code = its normal job
                    g.Has[slot] = true;
                }
            }
            g.Rumble = Math.Min(100, (int)fun[0]);
            g.DpadLock = fun[11] == 1;
            g.AbxySwap = fun[12] == 1;
            return g;
        }

        // Saves what differs from "before". Returns null when everything was taken, else what went wrong.
        public string Write(GameSirPad k, GsSettings before)
        {
            if (backAt != k.BackAt || triggerAt != k.TriggerAt) return "A different controller is plugged in now. Click Read again.";
            for (int slot = 0; slot < Count; slot++)
            {
                if (!Has[slot] || Map[slot] == before.Map[slot]) continue;
                int m = Map[slot] == OwnCode(slot) ? 0 : Map[slot];
                var data = m == 0 ? new byte[] { 0, 0, 0, 0 } : new byte[] { 1, (byte)m, 0, 0 };
                if (!k.WriteProfile(Profile, MapAt(slot), data)) return "The controller didn't take the change to " + Slots[slot] + ".";
            }
            if (Rumble >= 0 && Rumble != before.Rumble && !k.WriteProfile(Profile, 32, new[] { (byte)Rumble, (byte)Rumble }))
                return "The controller didn't take the rumble change.";
            if (DpadLock != before.DpadLock && !k.WriteProfile(Profile, 32 + 11, new[] { (byte)(DpadLock ? 1 : 0) }))
                return "The controller didn't take the d-pad change.";
            if (AbxySwap != before.AbxySwap && !k.WriteProfile(Profile, 32 + 12, new[] { (byte)(AbxySwap ? 1 : 0) }))
                return "The controller didn't take the A/B X/Y change.";
            return null;
        }
    }

    // Stick and trigger deadzones in one GameSir profile. Values are in tenths of a percent (50 = 5%), big-endian,
    // as GameSir Connect and Stick Labs store them. Stick packet: [on, raw shape, deadzone on, start, end, anti start, anti end, ...];
    // trigger packet: [turbo, turbo speed, deadzone on, start, end, anti start, anti end, ...]. -1 = the controller's default (deadzone off).
    class GsDeadzones
    {
        public static readonly string[] Names = { "Left stick", "Right stick", "LT", "RT" };
        public int[] Start = { -1, -1, -1, -1 }, End = { -1, -1, -1, -1 };
        public int[] MinOut = { 0, 0, 0, 0 }, MaxOut = { 1000, 1000, 1000, 1000 };   // output range ("anti-deadzone"), tenths of a percent
        public bool[] Has = new bool[4];
        byte[][] raw = new byte[4][];
        public int Profile;
        int stickAt, triggerAt;

        int At(int i) { return i < 2 ? stickAt + i * 36 : triggerAt + (i - 2) * 32; }

        public static GsDeadzones Read(GameSirPad k, int profile)
        {
            var d = new GsDeadzones { Profile = profile, stickAt = k.StickAt, triggerAt = k.TriggerAt };
            for (int i = 0; i < 4; i++)
            {
                if ((i < 2 ? k.StickAt : k.TriggerAt) <= 0) continue;
                var b = k.ReadProfileRange(profile, d.At(i), 11);
                if (b == null || b[2] > 1) continue;
                d.raw[i] = b;
                d.Has[i] = true;
                if (b[2] == 1)
                {
                    d.Start[i] = b[3] << 8 | b[4]; d.End[i] = b[5] << 8 | b[6];
                    int lo = b[7] << 8 | b[8], hi = b[9] << 8 | b[10];
                    if (lo <= 1000 && hi <= 1000 && hi > lo) { d.MinOut[i] = lo; d.MaxOut[i] = hi; }
                }
            }
            return d;
        }

        public GsDeadzones Clone()
        {
            var c = (GsDeadzones)MemberwiseClone();
            c.Start = (int[])Start.Clone(); c.End = (int[])End.Clone();
            c.MinOut = (int[])MinOut.Clone(); c.MaxOut = (int[])MaxOut.Clone();
            return c;
        }

        public bool SameAs(GsDeadzones o)
        {
            return o != null && Start.SequenceEqual(o.Start) && End.SequenceEqual(o.End) && MinOut.SequenceEqual(o.MinOut) && MaxOut.SequenceEqual(o.MaxOut);
        }

        // What the game gets (0..1) for how far the stick or trigger is pushed (0..1).
        public double Output(int i, double input)
        {
            if (Start[i] < 0) return input;
            double st = Start[i] / 1000.0, en = Math.Max(st + 0.001, End[i] / 1000.0), lo = MinOut[i] / 1000.0, hi = MaxOut[i] / 1000.0;
            if (input <= st) return 0;
            if (input >= en) return hi;
            return lo + (input - st) / (en - st) * (hi - lo);
        }

        public string Write(GameSirPad k, GsDeadzones before)
        {
            if (stickAt != k.StickAt || triggerAt != k.TriggerAt) return "A different controller is plugged in now.";
            for (int i = 0; i < 4; i++)
            {
                if (!Has[i] || (Start[i] == before.Start[i] && End[i] == before.End[i] && MinOut[i] == before.MinOut[i] && MaxOut[i] == before.MaxOut[i])) continue;
                var b = raw[i];
                bool ok;
                if (Start[i] < 0 && End[i] < 0) ok = k.WriteProfile(Profile, At(i) + 2, new byte[] { 0 });
                else
                {
                    int st = Math.Max(0, Start[i] < 0 ? (i < 2 ? 50 : 0) : Start[i]), en = Math.Min(1000, End[i] < 0 ? 1000 : End[i]);
                    int antiStart = Math.Max(0, Math.Min(500, MinOut[i])), antiEnd = Math.Max(antiStart + 10, Math.Min(1000, MaxOut[i]));
                    var data = new byte[] { 1, (byte)(st >> 8), (byte)st, (byte)(en >> 8), (byte)en, (byte)(antiStart >> 8), (byte)antiStart, (byte)(antiEnd >> 8), (byte)antiEnd };
                    if (i < 2 && b[0] == 0)
                    {
                        // The stick settings were never turned on in this profile: turn them on the way GameSir Connect does,
                        // keeping the raw (square-ish) stick path the controller uses when they are off.
                        var all = new byte[11];
                        all[0] = 1; all[1] = 1; Array.Copy(data, 0, all, 2, 9);
                        ok = k.WriteProfile(Profile, At(i), all);
                    }
                    else ok = k.WriteProfile(Profile, At(i) + 2, data);
                }
                if (!ok) return "The controller didn't take the change to " + Names[i] + ".";
            }
            return null;
        }
    }

    // Razer keyboards and keypads: polling rate with the commands documented by the open-source OpenRazer driver.
    // Newer boards use the 8000 Hz command (00/C0, 00/40), older ones the 1000 Hz one (00/85, 00/05).
    // GearDeck reads the rate first and changes nothing if the keyboard doesn't answer.
    class RazerKeyboard : IDisposable
    {
        // Every Razer keyboard and keypad OpenRazer knows (not the Blade laptops): PID|name.
        const string ModelList = "010d|BlackWidow Ultimate 2012;010e|BlackWidow Stealth Edition;010f|Anansi;0111|Nostromo;0113|Orbweaver;0118|DeathStalker Essential;011a|BlackWidow Ultimate 2013;011b|BlackWidow Stealth;011c|BlackWidow Tournament Edition 2014;0201|Tartarus;0202|DeathStalker Expert;0203|BlackWidow Chroma;0204|DeathStalker Chroma;0207|Orbweaver Chroma;0208|Tartarus Chroma;0209|BlackWidow Chroma TE;0211|BlackWidow Overwatch;0214|BlackWidow Ultimate 2016;0216|BlackWidow X Chroma;0217|BlackWidow X Ultimate;021a|BlackWidow X Chroma TE;021e|Ornata Chroma;021f|Ornata;0221|BlackWidow Chroma V2;0226|Huntsman Elite;0227|Huntsman;0228|BlackWidow Elite;022a|Cynosa Chroma;022b|Tartarus V2;022c|Cynosa Chroma Pro;0235|BlackWidow Lite;0237|BlackWidow Essential;023f|Cynosa Lite;0241|BlackWidow 2019;0243|Huntsman TE;0244|Tartarus Pro;024e|BlackWidow V3;0257|Huntsman Mini;0258|BlackWidow V3 Mini HyperSpeed;025a|BlackWidow V3 Pro;025c|BlackWidow V3 Pro;025d|Ornata V2;025e|Cynosa V2;0266|Huntsman V2 Analog;0269|Huntsman Mini JP;026b|Huntsman V2 Tenkeyless;026c|Huntsman V2;0271|BlackWidow V3 Mini HyperSpeed;0282|Huntsman Mini Analog;0287|BlackWidow V4;028d|BlackWidow V4 Pro;028f|Ornata V3;0290|DeathStalker V2 Pro;0292|DeathStalker V2 Pro;0293|BlackWidow V4 X;0294|Ornata V3 X;0295|DeathStalker V2;0296|DeathStalker V2 Pro TKL;0298|DeathStalker V2 Pro TKL;02a1|Ornata V3;02a2|Ornata V3 X;02a3|Ornata V3 Tenkeyless;02a5|BlackWidow V4 75%;02a6|Huntsman V3 Pro;02a7|Huntsman V3 Pro TKL;02b0|Huntsman V3 Pro Mini;02b9|BlackWidow V4 Mini HyperSpeed;02ba|BlackWidow V4 Mini HyperSpeed;02cd|Joro;02cf|Huntsman V3 Pro 8KHz;02d2|BlackWidow V4 Low-profile TKL HyperSpeed;02d4|BlackWidow V4 Low-profile TKL HyperSpeed;02d5|BlackWidow V4 TKL HyperSpeed;02d7|BlackWidow V4 TKL HyperSpeed;02e3|Reclusa X Mini 65%;02ea|Huntsman V3 HE Magnetic TKL 8KHz;0a24|BlackWidow V3 TK";
        static Dictionary<string, string> names;
        public static Dictionary<string, string> Names
        {
            get
            {
                if (names == null)
                {
                    var d = new Dictionary<string, string>();
                    foreach (var e in ModelList.Split(';')) { var p = e.Split('|'); d[p[0]] = p[1]; }
                    names = d;
                }
                return names;
            }
        }
        // Tested by OpenRazer: PID -> (transaction id, USB interface the command report goes to, wait in ms)
        static readonly Dictionary<string, int[]> Known = new Dictionary<string, int[]>
        {
            { "026b", new[] { 0x1F, 3, 1 } },   // Huntsman V2 Tenkeyless
            { "026c", new[] { 0x1F, 3, 1 } },   // Huntsman V2
            { "0287", new[] { 0x1F, 3, 1 } },   // BlackWidow V4
            { "028d", new[] { 0x1F, 3, 1 } },   // BlackWidow V4 Pro
            { "02a5", new[] { 0x1F, 3, 1 } },   // BlackWidow V4 75%
            { "02d7", new[] { 0x1F, 3, 1 } },   // BlackWidow V4 TKL HyperSpeed (cable)
            { "02d4", new[] { 0x1F, 3, 1 } },   // BlackWidow V4 Low Profile TKL HyperSpeed (cable)
            { "02d5", new[] { 0x9F, 2, 5 } },   // BlackWidow V4 TKL HyperSpeed (wireless)
            { "02d2", new[] { 0x9F, 2, 5 } },   // BlackWidow V4 Low Profile TKL HyperSpeed (wireless)
        };
        // Wireless (HyperSpeed / Bluetooth dongle) PIDs: they want transaction id 0x9F and a longer wait.
        static readonly string[] Wireless = { "025c", "0271", "0290", "0296", "02ba", "02d5", "02d2" };
        // Ornata, Cynosa and BlackWidow Lite boards use transaction id 0x3F.
        static readonly string[] Tid3F = { "0235", "021f", "021e", "025d", "022a", "022c", "023f", "0227", "0226", "0243", "0257", "0269", "0237", "0241", "024e", "0a24" };

        public static readonly int[] AllRates = { 125, 250, 500, 1000, 2000, 4000, 8000 };
        static readonly int[] Codes = { 0x40, 0x20, 0x10, 0x08, 0x04, 0x02, 0x01 };   // same order as AllRates
        static readonly int[] OldRates = { 125, 500, 1000 };
        static readonly int[] OldCodes = { 0x08, 0x02, 0x01 };

        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);

        Microsoft.Win32.SafeHandles.SafeFileHandle h;
        byte tid;
        int wait;
        bool fast;          // the 8000 Hz command answers
        public string Name;

        static string PidOf(string lowerPath)
        {
            var m = Regex.Match(lowerPath, "vid_1532&pid_([0-9a-f]{4})");
            return m.Success ? m.Groups[1].Value : null;
        }

        public static bool Present()
        {
            return Hid.Paths().Any(p => { var pid = PidOf(p.ToLowerInvariant()); return pid != null && Names.ContainsKey(pid); });
        }

        public static RazerKeyboard Open()
        {
            // Every interface of a known keyboard that has the 90-byte settings report, the likely one first.
            var tries = new List<Tuple<string, string, int>>();
            foreach (var path in Hid.Paths())
            {
                string l = path.ToLowerInvariant();
                string pid = PidOf(l);
                if (pid == null || !Names.ContainsKey(pid)) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps) || caps.FeatureReportByteLength < 91) continue; } catch { continue; }
                var mi = Regex.Match(l, "&mi_0([0-9])");
                int iface = mi.Success ? mi.Groups[1].Value[0] - '0' : 0;
                int[] known;
                int rank = Known.TryGetValue(pid, out known) ? (iface == known[1] ? 0 : 9) : (iface == 0 ? 1 : iface == 3 ? 2 : iface == 2 ? 3 : 4);
                tries.Add(Tuple.Create(path, pid, rank));
            }
            foreach (var t in tries.OrderBy(x => x.Item3))
            {
                string pid = t.Item2;
                int[] known;
                bool isKnown = Known.TryGetValue(pid, out known);
                if (isKnown && t.Item3 == 9) continue;    // OpenRazer says which interface: only that one
                var tids = new List<byte>();
                if (isKnown) tids.Add((byte)known[0]);
                else
                {
                    if (Wireless.Contains(pid)) tids.Add(0x9F);
                    if (Tid3F.Contains(pid)) tids.Add(0x3F);
                    foreach (byte x in new byte[] { 0x1F, 0x3F, 0xFF, 0x9F }) if (!tids.Contains(x)) tids.Add(x);
                }
                int w = isKnown ? known[2] : (Wireless.Contains(pid) ? 5 : 2);
                var handle = Native.CreateFile(t.Item1, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); handle = Native.CreateFile(t.Item1, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }
                if (handle.IsInvalid) { handle.Dispose(); continue; }
                var k = new RazerKeyboard { h = handle, wait = w, Name = "Razer " + Names[pid] };
                foreach (var id in tids)
                {
                    k.tid = id;
                    k.fast = true;
                    if (k.GetRate(2) > 0) return k;
                    if (isKnown) break;                    // OpenRazer models use the 8000 Hz command only
                    k.fast = false;
                    if (k.GetRate(2) > 0) return k;
                }
                k.Dispose();
            }
            return null;
        }

        // Sends one 90-byte command (plus report id 0) and returns the answer, or null.
        byte[] Ask(byte cls, byte id, byte size, byte[] args, int attempts = 5)
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                var b = new byte[91];
                b[2] = tid; b[6] = size; b[7] = cls; b[8] = id;
                if (args != null) Array.Copy(args, 0, b, 9, Math.Min(args.Length, 80));
                byte crc = 0;
                for (int i = 3; i < 89; i++) crc ^= b[i];    // bytes 2..87 of the report
                b[89] = crc;
                if (!HidD_SetFeature(h, b, b.Length)) return null;
                Thread.Sleep(wait);
                var r = new byte[91];
                for (int poll = 0; poll < 20; poll++)
                {
                    if (!HidD_GetFeature(h, r, r.Length)) return null;
                    if (r[1] != 0x01 && r[1] != 0x00) break;   // 0 = not looked at yet, 1 = busy
                    Thread.Sleep(10);
                }
                if (r[7] == cls && r[8] == id && (r[1] == 0x02 || r[1] == 0x01)) return r;   // done (or still busy restarting)
                if (r[1] == 0x05 || r[1] == 0x03) return null;   // the keyboard doesn't know this command
                Thread.Sleep(10);
            }
            return null;
        }

        public List<int> Rates { get { return (fast ? AllRates : OldRates).ToList(); } }

        public int GetRate() { return GetRate(5); }

        int GetRate(int attempts)
        {
            if (fast)
            {
                var r = Ask(0x00, 0xC0, 1, null, attempts);
                if (r == null) return 0;
                int i = Array.IndexOf(Codes, (int)r[10]);    // arguments[1]
                return i < 0 ? 0 : AllRates[i];
            }
            else
            {
                var r = Ask(0x00, 0x85, 1, null, attempts);
                if (r == null) return 0;
                int i = Array.IndexOf(OldCodes, (int)r[9]);  // arguments[0]
                return i < 0 ? 0 : OldRates[i];
            }
        }

        public void SetRate(int hz)
        {
            bool ok;
            if (fast)
            {
                int i = Array.IndexOf(AllRates, hz);
                if (i < 0) throw new ArgumentException("This keyboard doesn't support " + hz + " Hz.");
                ok = Ask(0x00, 0x40, 2, new byte[] { 0x00, (byte)Codes[i] }) != null;
            }
            else
            {
                int i = Array.IndexOf(OldRates, hz);
                if (i < 0) throw new ArgumentException("This keyboard doesn't support " + hz + " Hz.");
                ok = Ask(0x00, 0x05, 1, new byte[] { (byte)OldCodes[i] }) != null;
            }
            if (!ok) throw new TimeoutException("The keyboard didn't accept " + hz + " Hz.");
        }

        public void Dispose() { if (h != null) h.Dispose(); }
    }

    // SteelSeries mice: DPI and polling rate with the commands from the open-source rivalcfg project.
    // SteelSeries mice can't be asked what they are set to, so GearDeck remembers what it last set.
    class SteelMouse : IMouseCtl, IDisposable, ISeedable
    {
        const string CoreHex = "04,06,08,0B,0D,0F,12,14,16,19,1B,1D,20,22,24,27,29,2B,2E,30,32,34,37,39,3B,3E,40,42,45,47,49,4C,4E,50,53,55,57,5A,5C,5E,61,63,65,68,6A,6C,6F,71,73,76,78,7A,7D,7F,81,84,86,88,8B,8D,8F,92,94,96,99,9B,9D,A0,A2,A4,A7,A9,AB,AD,B0,B2,B4,B7,B9,BC,BE,C0,C3,C5";     // TrueMove Core / PMW3326 sensors: 200..8500 DPI in steps of 100
        const string AirHex = "00,02,03,04,05,06,07,09,0A,0B,0C,0D,0E,10,11,12,13,14,16,17,18,19,1A,1B,1D,1E,1F,20,21,23,25,26,27,28,29,2A,2C,2D,2E,2F,30,32,33,34,35,36,38,39,3A,3B,3C,3E,3F,40,41,42,44,45,46,47,48,4A,4B,4C,4D,4E,50,51,52,53,54,56,57,58,59,5A,5C,5D,5E,5F,60,62,63,64,65,66,68,69,6A,6B,6C,6E,6F,70,71,72,74,75,76,77,78,7A,7B,7C,7D,7E,80,81,82,83,84,86,87,88,89,8A,8C,8D,8E,8F,90,92,93,94,95,96,98,99,9A,9B,9C,9E,9F,A0,A1,A2,A4,A5,A6,A7,A8,AA,AB,AC,AD,AE,B0,B1,B2,B3,B4,B5,B6,B7,B8,B9,BA,BB,BC,BD,BF,C0,C2,C3,C4,C5,C6,C7,C9,CA,CB,CC,CD,CF,D0,D1,D2,D3,D5,D6";       // TrueMove Air sensor: 100..18000 DPI in steps of 100
        enum K { None, Range, Choice, Table2, Multi, MultiTable, XyXy, XxYy }
        class Fam
        {
            public string Pids;          // "pid:name,pid:name"
            public int Ep;               // USB interface
            public K Kind;
            public string Sens, Sens2, Suffix = "", Poll, Save;
            public bool Shifted;         // polling codes 125->03 ... 1000->00 instead of 125->04 ... 1000->01
            public bool Wireless;        // 2.4 GHz: first command byte | 0x40
            public int Min, Max, Step, Div, Sub;   // Range / Multi: byte = dpi / Div - Sub
            public bool Air, Flag;       // table: Air (else Core); Multi: count as bit flags
            public int Len = 1, First;   // value bytes, first preset number
            public string Choices;       // Choice: "dpi:hex,..."
            public int Pad;              // pad the command to this many bytes
        }
        static readonly Fam[] Fams =
        {
            new Fam { Pids = "1824:Rival 3,184c:Rival 3", Ep = 3, Kind = K.MultiTable, Sens = "0B 00", Poll = "04 00", Save = "09 00", First = 1 },
            new Fam { Pids = "1870:Rival 3 Gen 2", Ep = 3, Kind = K.XyXy, Sens = "34", Poll = "2B", Save = "11 00", First = 0 },
            new Fam { Pids = "1830:Rival 3 Wireless", Ep = 3, Kind = K.None, Poll = "17", Shifted = true, Save = "09" },
            new Fam { Pids = "1872:Rival 3 Wireless Gen 2", Ep = 3, Kind = K.XxYy, Sens = "2C", Poll = "17", Shifted = true, Save = "09", Air = true, First = 1 },
            new Fam { Pids = "1724:Rival 600,172e:Rival 600,1700:Rival 700,1730:Rival 710,170e:Rival 500", Ep = 0, Kind = K.Range, Sens = "03 00 01", Sens2 = "03 00 02", Suffix = "00 42", Min = 100, Max = 12000, Step = 100, Div = 100, Sub = 1, Poll = "04 00", Save = "09 00" },
            new Fam { Pids = "172b:Rival 650 Wireless,1726:Rival 650 Wireless", Ep = 0, Kind = K.Range, Sens = "15 01", Sens2 = "15 02", Min = 100, Max = 12000, Step = 100, Div = 100, Sub = 1, Poll = "17", Save = "09" },
            new Fam { Pids = "1720:Rival 310,171e:Rival 310,1736:Rival 310,1722:Sensei 310", Ep = 0, Kind = K.Range, Sens = "53 00 01", Sens2 = "53 00 02", Suffix = "00 42", Min = 100, Max = 12000, Step = 100, Div = 100, Sub = 1, Poll = "54 00", Save = "59 00" },
            new Fam { Pids = "1384:Rival,1392:Rival,1710:Rival 300,1712:Rival 300,171c:Rival 300,1394:Rival 300,171a:Rival 300,1716:Rival 300,1714:Rival 300,1718:Rival 300", Ep = 0, Kind = K.Range, Sens = "03 01", Sens2 = "03 02", Min = 50, Max = 6500, Step = 50, Div = 50, Sub = 0, Poll = "04 00", Save = "09 00" },
            new Fam { Pids = "1810:Rival 300S,1729:Rival 110,1816:Rival 106", Ep = 0, Kind = K.Table2, Sens = "03 01", Sens2 = "03 02", Max = 7200, Poll = "04 00", Save = "09 00", Pad = 32 },
            new Fam { Pids = "1702:Rival 100,170a:Rival 100,170b:Rival 100,170c:Rival 100,1814:Rival 105,1706:Rival 95,1707:Rival 95,1704:Rival 95,1708:Rival 100", Ep = 0, Kind = K.Choice, Sens = "03 01", Sens2 = "03 02", Choices = "250:08,500:07,1000:06,1250:05,1500:04,1750:03,2000:02,4000:01", Poll = "04 00", Save = "09 00" },
            new Fam { Pids = "137a:Kana v2", Ep = 0, Kind = K.Choice, Sens = "03 01", Sens2 = "03 02", Choices = "400:08,800:07,1200:06,1600:05,2000:04,2400:03,3200:02,4000:01", Poll = "04 00", Save = "09 00" },
            new Fam { Pids = "1366:Kinzu v2,1378:Kinzu v2", Ep = 0, Kind = K.Choice, Sens = "03 01", Sens2 = "03 02", Choices = "400:04,800:03,1600:02,3200:01", Poll = "04 00", Save = "09 00" },
            new Fam { Pids = "1369:Sensei RAW,1362:Sensei RAW,136d:Sensei RAW,136f:Sensei RAW,1380:Sensei RAW,1390:Sensei RAW", Ep = 0, Kind = K.Range, Sens = "03 01", Sens2 = "03 02", Min = 90, Max = 5670, Step = 90, Div = 90, Sub = 0, Poll = "04 00", Save = "09 00" },
            new Fam { Pids = "1832:Sensei TEN,1834:Sensei TEN", Ep = 0, Kind = K.Multi, Sens = "55 00", Flag = true, First = 1, Min = 50, Max = 18000, Step = 50, Div = 50, Len = 2, Poll = "54 00", Save = "59 00" },
            new Fam { Pids = "182e:Prime,182a:Prime,1856:Prime,182c:Prime+", Ep = 0, Kind = K.Multi, Sens = "61", First = 0, Min = 50, Max = 18000, Step = 50, Div = 50, Len = 2, Poll = "5D", Save = "59" },
            new Fam { Pids = "184d:Prime Mini", Ep = 3, Kind = K.Multi, Sens = "2D", First = 0, Min = 50, Max = 18000, Step = 50, Div = 50, Len = 2, Poll = "2B", Save = "11 00" },
            new Fam { Pids = "1842:Prime Wireless,184a:Prime Mini Wireless,183a:Aerox 3 Wireless,187a:Aerox 3 Wireless,1854:Aerox 5 Wireless,185e:Aerox 5 Wireless,1862:Aerox 5 Wireless,185a:Aerox 9 Wireless,1876:Aerox 9 Wireless", Ep = 3, Kind = K.MultiTable, Air = true, Sens = "2D", First = 0, Poll = "2B", Shifted = true, Save = "11 00" },
            new Fam { Pids = "1840:Prime Wireless,1848:Prime Mini Wireless,1838:Aerox 3 Wireless,1878:Aerox 3 Wireless,1852:Aerox 5 Wireless,185c:Aerox 5 Wireless,1860:Aerox 5 Wireless,1858:Aerox 9 Wireless,1874:Aerox 9 Wireless", Ep = 3, Kind = K.MultiTable, Air = true, Sens = "2D", First = 0, Poll = "2B", Shifted = true, Save = "11 00", Wireless = true },
            new Fam { Pids = "1836:Aerox 3", Ep = 3, Kind = K.MultiTable, Sens = "2D", First = 1, Poll = "2B", Save = "11 00" },
            new Fam { Pids = "1850:Aerox 5", Ep = 3, Kind = K.MultiTable, Air = true, Sens = "2D", First = 0, Poll = "2B", Save = "11 00" },
            new Fam { Pids = "183c:Rival 5,183e:Rival 5", Ep = 0, Kind = K.MultiTable, Air = true, Sens = "2D", First = 0, Poll = "2B", Save = "11 00" },
        };
        static readonly int[] RateHz = { 125, 250, 500, 1000 };

        Fam fam;
        FileStream fs;
        int outLen;
        int lastRate, lastDpi;
        public string Name;
        readonly List<KeyValuePair<int, byte>> table = new List<KeyValuePair<int, byte>>();   // dpi -> byte, for table kinds

        public string Vendor { get { return "1038"; } }
        public List<int> Rates { get { return RateHz.ToList(); } }
        public bool HasDpi { get { return fam.Kind != K.None; } }
        public bool HasOnboardMemory { get { return false; } }
        public bool InOnboardMode { get { return false; } }
        public void UseOnboardMemory() { }
        public int DpiMin { get { return table.Count > 0 ? table[0].Key : fam.Min; } }
        public int DpiMax { get { return table.Count > 0 ? table[table.Count - 1].Key : fam.Max; } }

        public static bool Known(string pid) { return Fams.Any(f => f.Pids.Contains(pid + ":")); }

        // What GearDeck last set (or saved), since the mouse can't be asked.
        public void Seed(int rate, int dpi)
        {
            if (lastRate == 0 && RateHz.Contains(rate)) lastRate = rate;
            if (lastDpi == 0 && dpi > 0 && HasDpi) lastDpi = SnapDpi(dpi);
        }

        public static SteelMouse Open()
        {
            foreach (var path in Hid.Paths())
            {
                string l = path.ToLowerInvariant();
                var m = Regex.Match(l, "vid_1038&pid_([0-9a-f]{4})");
                if (!m.Success) continue;
                string pid = m.Groups[1].Value;
                var fam = Fams.FirstOrDefault(f => f.Pids.Contains(pid + ":"));
                if (fam == null) continue;
                var mi = Regex.Match(l, "&mi_0([0-9])");
                if ((mi.Success ? mi.Groups[1].Value[0] - '0' : 0) != fam.Ep) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                if (caps.OutputReportByteLength < 9) continue;      // the settings channel takes long output reports
                var h = Native.CreateFile(path, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);   // write only
                if (h.IsInvalid) { h.Dispose(); continue; }
                string name = fam.Pids.Split(',').First(x => x.StartsWith(pid + ":")).Substring(5);
                var s = new SteelMouse { fam = fam, fs = new FileStream(h, FileAccess.Write, 1, false), outLen = caps.OutputReportByteLength, Name = name };
                s.BuildTable();
                return s;
            }
            return null;
        }

        void BuildTable()
        {
            table.Clear();
            if (fam.Kind == K.Choice)
            {
                foreach (var e in fam.Choices.Split(','))
                {
                    var p = e.Split(':');
                    table.Add(new KeyValuePair<int, byte>(int.Parse(p[0]), Convert.ToByte(p[1], 16)));
                }
            }
            else if (fam.Kind == K.Table2 || fam.Kind == K.MultiTable || fam.Kind == K.XyXy || fam.Kind == K.XxYy)
            {
                var hex = (fam.Air ? AirHex : CoreHex).Split(',');
                int start = fam.Air ? 100 : 200;
                for (int i = 0; i < hex.Length; i++)
                {
                    int dpi = start + i * 100;
                    if (fam.Max > 0 && dpi > fam.Max) break;
                    table.Add(new KeyValuePair<int, byte>(dpi, Convert.ToByte(hex[i], 16)));
                }
            }
            table.Sort((a, b) => a.Key.CompareTo(b.Key));
        }

        static List<byte> Hex(string s)
        {
            return (s ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(x => Convert.ToByte(x, 16)).ToList();
        }

        void Send(string cmd, IEnumerable<byte> data, string suffix)
        {
            var payload = Hex(cmd);
            if (fam.Wireless && payload.Count > 0) payload[0] |= 0x40;
            if (data != null) payload.AddRange(data);
            payload.AddRange(Hex(suffix));
            while (payload.Count < fam.Pad) payload.Add(0);
            var buf = new byte[Math.Max(outLen, payload.Count + 1)];
            for (int i = 0; i < payload.Count; i++) buf[i + 1] = payload[i];   // byte 0 = report id 0
            fs.Write(buf, 0, buf.Length);
            fs.Flush();
            Thread.Sleep(60);
        }

        public int SnapDpi(int dpi)
        {
            if (table.Count > 0) return table.OrderBy(e => Math.Abs(e.Key - dpi)).First().Key;
            dpi = Math.Max(fam.Min, Math.Min(fam.Max, dpi));
            return fam.Min + (int)Math.Round((dpi - fam.Min) / (double)fam.Step) * fam.Step;
        }

        byte[] Value(int dpi)
        {
            int v = table.Count > 0 ? table.First(e => e.Key == dpi).Value : dpi / fam.Div - fam.Sub;
            var b = new byte[fam.Len];
            for (int i = 0; i < fam.Len; i++) b[i] = (byte)(v >> (8 * i));   // little-endian
            return b;
        }

        public int GetDpi() { return lastDpi; }
        public int GetRate() { return lastRate; }

        public void SetDpi(int dpi)
        {
            if (!HasDpi) throw new InvalidOperationException("GearDeck can't change the DPI of this SteelSeries mouse.");
            dpi = SnapDpi(dpi);
            var v = Value(dpi);
            switch (fam.Kind)
            {
                case K.Range:
                case K.Choice:
                case K.Table2:
                    // Two DPI presets (the button under the wheel switches them): set both, so it stays the same.
                    Send(fam.Sens, v, fam.Suffix);
                    Send(fam.Sens2, v, fam.Suffix);
                    break;
                case K.Multi:
                case K.MultiTable:
                    {
                        // One preset, selected.
                        var d = new List<byte> { (byte)(fam.Flag ? 0x01 : 1), (byte)fam.First };
                        d.AddRange(v);
                        Send(fam.Sens, d, fam.Suffix);
                        break;
                    }
                case K.XyXy:
                    {
                        var d = new List<byte> { 1, (byte)fam.First };
                        d.AddRange(v); d.AddRange(v);
                        Send(fam.Sens, d, fam.Suffix);
                        break;
                    }
                case K.XxYy:
                    {
                        var d = new List<byte> { 1, (byte)fam.First };
                        for (int axis = 0; axis < 2; axis++)
                        {
                            d.AddRange(v);
                            for (int i = 0; i < 4 * fam.Len; i++) d.Add(0);
                        }
                        Send(fam.Sens, d, fam.Suffix);
                        break;
                    }
            }
            Send(fam.Save, null, null);
            lastDpi = dpi;
        }

        public void SetRate(int hz)
        {
            int i = Array.IndexOf(RateHz, hz);
            if (i < 0) throw new ArgumentException("This mouse doesn't support " + hz + " Hz.");
            byte code = (byte)((fam.Shifted ? 3 : 4) - i);
            Send(fam.Poll, new[] { code }, null);
            Send(fam.Save, null, null);
            lastRate = hz;
        }

        public override string ToString() { return "SteelSeries " + Name; }

        public void Dispose() { try { fs.Dispose(); } catch { } }
    }

    // Mice that can't be asked for their settings: GearDeck shows what it last set.
    interface ISeedable { void Seed(int rate, int dpi); }

    // Corsair mice: DPI and polling rate with the commands documented by the open-source ckb-next project.
    // Older mice (NXP protocol) and newer ones (Bragi protocol, also through Slipstream receivers).
    // GearDeck only uses a mouse after it answered a read-only question the way ckb-next says it should.
    class CorsairMouse : IMouseCtl, IDisposable, ISeedable
    {
        // PID -> top DPI, protocol (N = NXP, B = Bragi, R = Bragi receiver), name
        const string ModelList =
            "1b70|12400|B|M55 RGB Pro;1b12|8200|N|M65;1b2e|12000|N|M65 Pro;1b5a|18000|N|M65 RGB Elite;" +
            "1b14|6400|N|Sabre;1b19|8200|N|Sabre;1b2f|10000|N|Sabre RGB;1b32|6400|N|Sabre;" +
            "1b1e|12000|N|Scimitar;1b3e|16000|N|Scimitar Pro;1b8b|18000|N|Scimitar Elite;1be3|26000|B|Scimitar Elite;" +
            "1b34|16000|N|Glaive;1b74|18000|N|Glaive Pro;1b3c|6000|N|Harpoon;1b75|12000|N|Harpoon Pro;" +
            "1b22|8000|N|Katar;1b93|12400|B|Katar Pro;1bac|18000|B|Katar Pro XT;1b5d|18000|N|Ironclaw;1b5c|18000|N|Nightsword;" +
            "1b35|16000|N|Dark Core;1b4b|16000|N|Dark Core SE;1b64|16000|N|Dark Core;1b51|16000|N|Dark Core SE;" +
            "1b4c|18000|B|Ironclaw Wireless;1b66|18000|R|Ironclaw Wireless;1b80|18000|B|Dark Core RGB Pro;1b81|18000|R|Dark Core RGB Pro;" +
            "1b7e|18000|B|Dark Core RGB Pro SE;1b7f|18000|R|Dark Core RGB Pro SE;1b5e|10000|B|Harpoon Wireless;1b65|10000|R|Harpoon Wireless;" +
            "1ba6|26000|R|wireless mouse;" +
            "1b3d|0|N|K55;1ba4|0|B|K55 Pro;1ba1|0|B|K55 Pro XT;1b62|0|R|K57 Wireless;1b6e|0|B|K57 Wireless;" +
            "1ba0|0|B|K60 Pro RGB;1bad|0|B|K60 Pro RGB Low Profile;1b8d|0|B|K60 Pro RGB SE;1b83|0|B|K60 Pro;1bc7|0|B|K60 Pro TKL;" +
            "1b40|0|N|K63;1b45|0|N|K63 Wireless;1b50|0|N|K63 Wireless;1b8c|0|N|K63 Wireless;1b8f|0|N|K63 Wireless;" +
            "1b17|0|N|K65;1b37|0|N|K65 Lux;1b39|0|N|K65 Rapidfire;1baf|0|B|K65 Mini;1b41|0|N|K66;1b4f|0|N|K68;1b3f|0|N|K68;" +
            "1b13|0|N|K70;1b33|0|N|K70 Lux;1b36|0|N|K70 Lux;1b38|0|N|K70 Rapidfire;1b3a|0|N|K70 Rapidfire;" +
            "1b49|0|N|K70 MK.2;1b6b|0|N|K70 MK.2 SE;1b55|0|N|K70 MK.2 Low Profile;1b73|0|B|K70 TKL;1bb9|0|B|K70 TKL Champion;" +
            "1bb3|0|B|K70 Pro;1bd4|0|B|K70 Pro Optical;2b0a|0|B|K70 Core;1bff|0|B|K70 Core;1bfd|0|B|K70 Core;" +
            "1b11|0|N|K95;1b2d|0|N|K95 Platinum;1b89|0|B|K95 Platinum XT;" +
            "1b20|0|N|Strafe;1b15|0|N|Strafe;1b44|0|N|Strafe;1b48|0|N|Strafe MK.2;" +
            "1b7c|0|B|K100;1b7d|0|B|K100;1bc5|0|B|K100";
        static Dictionary<string, string[]> models;
        static Dictionary<string, string[]> Models
        {
            get
            {
                if (models == null)
                {
                    var d = new Dictionary<string, string[]>();
                    foreach (var e in ModelList.Split(';')) { var p = e.Split('|'); d[p[0]] = p; }
                    models = d;
                }
                return models;
            }
        }

        FileStream fs;
        int inLen, outLen;
        IAsyncResult pending;
        byte[] pendingBuf;
        bool bragi;
        byte magic = 0x08;           // Bragi: 0x08, or 0x09.. for a mouse behind a receiver
        int lastRate, lastDpi, maxRate = 1000;
        public string Name;
        public int DpiMax { get; private set; }
        public int DpiMin { get { return 100; } }

        public string Vendor { get { return "1b1c"; } }
        public List<int> Rates { get { var l = new List<int>(); for (int hz = 125; hz <= maxRate; hz *= 2) l.Add(hz); return l; } }
        public bool HasDpi { get { return !IsKeyboard; } }
        public bool HasOnboardMemory { get { return false; } }
        public bool InOnboardMode { get { return false; } }
        public void UseOnboardMemory() { }

        public void Seed(int rate, int dpi)
        {
            if (lastRate == 0 && Rates.Contains(rate)) lastRate = rate;
            if (lastDpi == 0 && dpi > 0) lastDpi = SnapDpi(dpi);
        }

        public bool IsKeyboard { get { return DpiMax == 0; } }

        public static CorsairMouse Open(bool keyboards = false)
        {
            foreach (var path in Hid.Paths())
            {
                string l = path.ToLowerInvariant();
                var m = Regex.Match(l, "vid_1b1c&pid_([0-9a-f]{4})");
                string[] model;
                if (!m.Success || !Models.TryGetValue(m.Groups[1].Value, out model)) continue;
                if ((model[1] == "0") != keyboards) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                // The settings channel: a vendor collection with 64-byte (Scimitar Elite: 128-byte) reports.
                if (caps.UsagePage < 0xFF00 || caps.OutputReportByteLength < 65 || caps.InputReportByteLength < 65) continue;
                var h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                var c = new CorsairMouse
                {
                    fs = new FileStream(h, FileAccess.ReadWrite, 1, true),
                    inLen = caps.InputReportByteLength, outLen = caps.OutputReportByteLength,
                    bragi = model[2] != "N", DpiMax = int.Parse(model[1]), Name = model[3]
                };
                try { if (c.Check(model[2] == "R")) return c; } catch { }
                c.Dispose();
            }
            return null;
        }

        // Read-only questions: does it answer like a Corsair mouse?
        bool Check(bool receiver)
        {
            if (!bragi)
            {
                if (IsKeyboard)
                {
                    // Ident: echoes 0e 01, then the USB vendor id at bytes 12-13.
                    var id = Ask(new byte[] { 0x0e, 0x01, 0x00 }, 2);
                    int vid = id == null ? -1 : id[12] | (id[13] << 8);
                    return id != null && (vid == 0x1b1c || vid == 0);
                }
                var r = Ask(new byte[] { 0x0e, 0x13, 0x02, 0x01 }, 4);    // which DPI stage is on
                return r != null && r[4] <= 5;
            }
            // Bragi: the mouse itself, or (receiver) the first mouse connected to it.
            var tries = new List<byte> { 0x08 };
            if (receiver)
            {
                var sub = Ask(new byte[] { 0x08, 0x02, 0x36, 0x00 }, 2);
                if (sub != null && sub[2] == 0)
                    for (int i = 1; i < 8; i++) if ((sub[3] & (1 << i)) != 0) tries.Insert(0, (byte)(0x08 | i));
            }
            foreach (var mg in tries)
            {
                magic = mg;
                int rate = GetRate();
                if (rate == 0) continue;
                var max = Ask(new byte[] { magic, 0x02, 0x96, 0x00 }, 2);   // fastest rate it can do
                if (max != null && max[2] == 0 && max[3] >= 4 && max[3] <= 7) maxRate = 125 << (max[3] - 1);
                maxRate = Math.Max(maxRate, rate);
                return true;
            }
            return false;
        }

        byte[] ReadOne(int timeoutMs)
        {
            if (pending == null)
            {
                pendingBuf = new byte[inLen];
                pending = fs.BeginRead(pendingBuf, 0, pendingBuf.Length, null, null);
            }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, timeoutMs))) return null;
            int n;
            try { n = fs.EndRead(pending); }
            finally { pending = null; }
            if (n <= 1) return null;
            var data = new byte[n - 1];
            Array.Copy(pendingBuf, 1, data, 0, n - 1);   // drop the report id
            return data;
        }

        // Sends one command and returns the answer whose first `match` bytes fit (Bragi: byte 1 = the command), or null.
        byte[] Ask(byte[] cmd, int match, int timeoutMs = 600)
        {
            var buf = new byte[outLen];
            Array.Copy(cmd, 0, buf, 1, Math.Min(cmd.Length, outLen - 1));
            var w = fs.BeginWrite(buf, 0, buf.Length, null, null);
            if (!w.AsyncWaitHandle.WaitOne(1000)) return null;
            fs.EndWrite(w);
            int deadline = Environment.TickCount + timeoutMs;
            while (true)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                var r = ReadOne(left);
                if (r == null) return null;
                if (r.Length < 8) continue;
                if (bragi) { if (r[1] == cmd[1]) return r; continue; }
                bool ok = true;
                for (int i = 0; i < match && i < cmd.Length; i++) if (r[i] != cmd[i]) { ok = false; break; }
                if (ok) return r;
            }
        }

        bool SetProp(byte prop, int value)
        {
            var r = Ask(new byte[] { magic, 0x01, prop, 0x00, (byte)value, (byte)(value >> 8) }, 2);
            return r != null && r[2] == 0;
        }

        int GetProp(byte prop)
        {
            var r = Ask(new byte[] { magic, 0x02, prop, 0x00 }, 2);
            return r == null || r[2] != 0 ? -1 : r[3] | (r[4] << 8) | (r[5] << 16);
        }

        public int SnapDpi(int dpi)
        {
            dpi = Math.Max(DpiMin, Math.Min(DpiMax, dpi));
            return (int)Math.Round(dpi / 50.0) * 50;
        }

        public int GetRate()
        {
            if (!bragi)
            {
                // The ident answer carries the time between reports in ms (1, 2, 4 or 8).
                var id = Ask(new byte[] { 0x0e, 0x01, 0x00 }, 2);
                if (id != null && (id[16] == 1 || id[16] == 2 || id[16] == 4 || id[16] == 8)) return 1000 / id[16];
                return lastRate;
            }
            int v = GetProp(0x01);
            return v >= 1 && v <= 7 ? 125 << (v - 1) : 0;
        }

        public void SetRate(int hz)
        {
            if (!Rates.Contains(hz)) throw new ArgumentException("This mouse doesn't support " + hz + " Hz.");
            int idx = 0; while ((125 << idx) != hz) idx++;
            if (bragi)
            {
                if (!SetProp(0x01, idx + 1)) throw new TimeoutException("The mouse didn't take " + hz + " Hz.");
            }
            else
            {
                // 8, 4, 2, 1 ms between reports. Older mice may not answer a change, and the rate can't be read back.
                Ask(new byte[] { 0x07, 0x0a, 0x00, 0x00, (byte)(1000 / hz) }, 2, 300);
            }
            lastRate = hz;
        }

        int Stage()
        {
            var r = Ask(new byte[] { 0x0e, 0x13, 0x02, 0x01 }, 4);
            return r == null || r[4] > 5 ? -1 : r[4];
        }

        public int GetDpi()
        {
            if (bragi)
            {
                int v = GetProp(0x21);
                return v > 0 ? v : lastDpi;
            }
            int st = Stage();
            if (st < 0) return lastDpi;
            var r = Ask(new byte[] { 0x0e, 0x13, (byte)(0xd0 | st), 0x01 }, 4);
            if (r == null) return lastDpi;
            int x = r[5] | (r[6] << 8);
            return x > 0 ? x : lastDpi;
        }

        public void SetDpi(int dpi)
        {
            dpi = SnapDpi(dpi);
            byte lo = (byte)dpi, hi = (byte)(dpi >> 8);
            if (bragi)
            {
                bool ok = SetProp(0x21, dpi) & SetProp(0x22, dpi);
                if (!ok) throw new TimeoutException("The mouse didn't take " + dpi + " DPI.");
            }
            else
            {
                // The DPI stage that is on now gets the new value (same for X and Y).
                int st = Stage();
                if (st < 0) throw new TimeoutException("The mouse didn't answer.");
                Ask(new byte[] { 0x07, 0x13, (byte)(0xd0 | st), 0x00, 0x00, lo, hi, lo, hi }, 2, 300);
                Ask(new byte[] { 0x07, 0x13, 0x02, 0x00, (byte)st }, 2, 300);
                lastDpi = 0;
                int now = GetDpi();
                if (now != dpi) throw new InvalidOperationException("The mouse stayed at " + (now > 0 ? now + " DPI" : "its old DPI") + ". Close iCUE if it is open and try again.");
            }
            lastDpi = dpi;
        }

        public override string ToString() { return "Corsair " + Name; }

        public void Dispose() { try { fs.Dispose(); } catch { } }
    }

    // What the DPI & Hz page needs from a mouse, whatever the brand.
    interface IMouseCtl
    {
        List<int> Rates { get; }
        int DpiMin { get; }
        int DpiMax { get; }
        bool HasDpi { get; }
        bool HasOnboardMemory { get; }
        bool InOnboardMode { get; }
        string Vendor { get; }          // USB vendor id, lower case ("046d", "1532")
        void UseOnboardMemory();
        int SnapDpi(int dpi);
        int GetDpi();
        void SetDpi(int dpi);
        int GetRate();
        void SetRate(int hz);
    }

    // GravaStar mice (Mercury M1, M2, X, X Air, X Pro), by cable or through their receiver.
    // They keep every setting in a small memory: GearDeck reads and writes the polling rate and the DPI of the current
    // DPI step there, the same places GravaStar's own software uses. 16-byte messages as report 8 on the 0xFF02 channel.
    class GravaMouse : IMouseCtl, IDisposable
    {
        static readonly string[] Pids = { "f54b", "f575", "f548", "f577", "f576", "f549" };
        static readonly string[] ModelNames = { "", "Mercury M1", "Mercury M2", "Mercury X Pro", "Mercury X", "Mercury X Air" };
        static readonly int[] RateList = { 125, 250, 500, 1000, 2000, 4000, 8000 };
        static readonly int[] RateCodes = { 0x08, 0x04, 0x02, 0x01, 0x10, 0x20, 0x40 };

        FileStream fs;
        int inLen, outLen;
        IAsyncResult pending;
        byte[] pendingBuf;
        int model, dpiMax = 26000, dpiBase = 26000;
        List<int> rates = new List<int> { 125, 250, 500, 1000 };

        public static bool IsModel(string pid) { return pid != null && Pids.Contains(pid.ToLowerInvariant()); }

        public List<int> Rates { get { return rates; } }
        public int DpiMin { get { return 50; } }
        public int DpiMax { get { return dpiMax; } }
        public bool HasDpi { get { return true; } }
        public bool HasOnboardMemory { get { return false; } }
        public bool InOnboardMode { get { return false; } }
        public string Vendor { get { return "3554"; } }
        public void UseOnboardMemory() { }

        public static GravaMouse Open()
        {
            foreach (var path in Hid.Paths())
            {
                string l = path.ToLowerInvariant();
                if (!l.Contains("vid_3554") || !Pids.Any(p => l.Contains("pid_" + p))) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                if (caps.UsagePage != 0xFF02 || caps.OutputReportByteLength < 17 || caps.InputReportByteLength < 17) continue;
                var h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                var m = new GravaMouse { fs = new FileStream(h, FileAccess.ReadWrite, 1, true), inLen = caps.InputReportByteLength, outLen = caps.OutputReportByteLength };
                try { if (m.Setup()) return m; } catch { }
                m.Dispose();
            }
            return null;
        }

        // Asks which mouse it is. Only a GravaStar one (maker number 18) that is switched on is used.
        bool Setup()
        {
            var rnd = new Random();
            var id = Ask(0x01, 0, new byte[] { (byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256), 0, 0, 0, 0 });
            if (id == null || id[9] != 18) return false;
            model = id[10];
            int link = id[11];
            if (model >= 3 && model <= 5) { dpiMax = 32000; dpiBase = 30000; }
            int top = link == 1 ? 4000 : link == 4 ? 2000 : link == 5 || link == 3 ? 8000 : 1000;
            rates = RateList.Where(r => r <= top).ToList();
            var on = Ask(0x03, 0, null);
            return on != null && on[5] == 1;
        }

        byte[] ReadOne(int timeoutMs)
        {
            if (pending == null)
            {
                pendingBuf = new byte[inLen];
                pending = fs.BeginRead(pendingBuf, 0, pendingBuf.Length, null, null);
            }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, timeoutMs))) return null;
            int n;
            try { n = fs.EndRead(pending); }
            finally { pending = null; }
            return n > 0 ? (byte[])pendingBuf.Clone() : null;
        }

        // One request; returns the 16-byte answer (or null). Byte 1 of the answer is 0 when it worked.
        byte[] Ask(byte cmd, int addr, byte[] data)
        {
            var p = new byte[16];
            p[0] = cmd;
            p[2] = (byte)(addr >> 8); p[3] = (byte)(addr & 255);
            int len = data == null ? 0 : Math.Min(10, data.Length);
            p[4] = (byte)len;
            if (len > 0) Array.Copy(data, 0, p, 5, len);
            int sum = 0;
            for (int i = 0; i < 15; i++) sum += p[i];
            p[15] = (byte)((0x4D - sum) & 255);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                while (ReadOne(0) != null) { }
                var msg = new byte[outLen];
                msg[0] = 8;
                Array.Copy(p, 0, msg, 1, 16);
                var w = fs.BeginWrite(msg, 0, msg.Length, null, null);
                if (!w.AsyncWaitHandle.WaitOne(1000)) throw new TimeoutException("The mouse did not accept the message.");
                fs.EndWrite(w);
                int deadline = Environment.TickCount + 200;
                while (true)
                {
                    int left = deadline - Environment.TickCount;
                    if (left <= 0) break;
                    var r = ReadOne(left);
                    if (r == null) break;
                    if (r.Length < 17 || r[0] != 8 || r[1] != cmd) continue;     // skip status reports the mouse sends by itself
                    var a = new byte[16];
                    Array.Copy(r, 1, a, 0, 16);
                    if (cmd == 0x07 || cmd == 0x08) { if (a[2] != p[2] || a[3] != p[3]) continue; }
                    return a[1] == 0 ? a : null;
                }
            }
            return null;
        }

        byte[] Read(int addr, int len)
        {
            var a = Ask(0x08, addr, new byte[len]);
            if (a == null) return null;
            var d = new byte[len];
            Array.Copy(a, 5, d, 0, len);
            return d;
        }

        bool WriteAndCheck(int addr, byte[] data)
        {
            if (Ask(0x07, addr, data) == null) return false;
            var back = Read(addr, data.Length);
            return back != null && back.SequenceEqual(data);
        }

        public int GetRate()
        {
            var d = Read(0, 2);
            if (d == null || (d[0] + d[1]) % 256 != 0x55) return 0;
            int i = Array.IndexOf(RateCodes, (int)d[0]);
            return i < 0 ? 0 : RateList[i];
        }

        public void SetRate(int hz)
        {
            int i = Array.IndexOf(RateList, hz);
            if (i < 0 || !rates.Contains(hz)) throw new ArgumentException("This mouse doesn't do " + hz + " Hz.");
            if (!WriteAndCheck(0, new byte[] { (byte)RateCodes[i], (byte)(0x55 - RateCodes[i]) }))
                throw new TimeoutException("The mouse didn't take it. If GravaStar's software is open, close it and try again.");
        }

        public int SnapDpi(int dpi)
        {
            dpi = Math.Max(DpiMin, Math.Min(DpiMax, dpi));
            int step = dpi > dpiBase ? 100 : 50;
            return Math.Max(DpiMin, Math.Min(DpiMax, (dpi + step / 2) / step * step));
        }

        int Stage()
        {
            var s = Read(4, 2);
            if (s == null || (s[0] + s[1]) % 256 != 0x55 || s[0] > 7) return -1;
            return s[0];
        }

        public int GetDpi()
        {
            int st = Stage();
            if (st < 0) return 0;
            var d = Read(12 + 4 * st, 4);
            if (d == null || (d[0] + d[1] + d[2] + d[3]) % 256 != 0x55) return 0;
            int raw = d[0] | (d[2] >> 2 & 3) << 8;
            return (raw + 1) * ((d[2] & 1) != 0 ? 100 : 50);
        }

        public void SetDpi(int dpi)
        {
            dpi = SnapDpi(dpi);
            int st = Stage();
            if (st < 0) throw new TimeoutException("The mouse didn't answer.");
            bool twice = dpi > dpiBase;
            int raw = dpi / (twice ? 100 : 50) - 1;
            byte lo = (byte)(raw & 255);
            byte ext = (byte)((raw >> 8 & 3) << 2 | (raw >> 8 & 3) << 6 | (twice ? 0x11 : 0));
            byte chk = (byte)((0x55 - lo - lo - ext) & 255);
            if (!WriteAndCheck(12 + 4 * st, new byte[] { lo, lo, ext, chk }))
                throw new TimeoutException("The mouse didn't take it. If GravaStar's software is open, close it and try again.");
        }

        public override string ToString() { return "GravaStar " + (model > 0 && model < ModelNames.Length ? ModelNames[model] : "mouse"); }

        public void Dispose() { try { fs.Dispose(); } catch { } }
    }

    // GravaStar S1, S1 Pro and R1 mice, by cable or through their receiver. They use a different language from the
    // Mercury mice (the "Launcher" one in GravaStar's GS HUB web software): short commands go out as report 0xB5
    // (20 bytes) and come back as 0xB6; long ones go out as 0xB3 (63 bytes) and come back as 0xB4.
    //   0x02 protocol version, 0x03 receiver status, 0x49 / 0x48 read / write the DPI table,
    //   0x4B / 0x4A read / write the polling rate table, 0x06 mouse information.
    class KcMouse : IMouseCtl, IDisposable
    {
        // vid, pid, name, through a receiver
        static readonly object[][] Models =
        {
            new object[] { "362d", "ff1e", "S1", false },
            new object[] { "362d", "ff08", "S1 Pro", false }, new object[] { "362d", "ff1a", "S1 Pro", false },
            new object[] { "362d", "ff1c", "S1 Pro", true }, new object[] { "391d", "1a23", "S1 Pro", true },
            new object[] { "362d", "ff1b", "R1", false }, new object[] { "362d", "ff1d", "R1", true },
        };
        // the mouse's own polling-rate codes
        static readonly Dictionary<int, int> CodeHz = new Dictionary<int, int> { { 0, 125 }, { 6, 250 }, { 1, 500 }, { 2, 1000 }, { 3, 2000 }, { 4, 4000 }, { 5, 8000 } };

        FileStream fs;
        int inLen, outLen;
        IAsyncResult pending;
        byte[] pendingBuf;
        string vid, name = "mouse";
        bool receiver, needsDescriptor, descriptorReady;
        int dpiMax = 30000, dpiStep = 50;
        List<int> usbCodes = new List<int>(), rfCodes = new List<int>();
        int usbIdx, rfIdx;

        public static bool IsModel(string vid, string pid)
        {
            return vid != null && pid != null && Models.Any(m => (string)m[0] == vid.ToLowerInvariant() && (string)m[1] == pid.ToLowerInvariant());
        }

        public List<int> Rates { get { var t = receiver ? rfCodes : usbCodes; return t.Where(c => CodeHz.ContainsKey(c)).Select(c => CodeHz[c]).Distinct().OrderBy(h => h).ToList(); } }
        public int DpiMin { get { return 50; } }
        public int DpiMax { get { return dpiMax; } }
        public bool HasDpi { get { return true; } }
        public bool HasOnboardMemory { get { return false; } }
        public bool InOnboardMode { get { return false; } }
        public string Vendor { get { return vid; } }
        public void UseOnboardMemory() { }

        public static KcMouse Open()
        {
            foreach (var path in Hid.Paths())
            {
                string l = path.ToLowerInvariant();
                var model = Models.FirstOrDefault(m => l.Contains("vid_" + (string)m[0]) && l.Contains("pid_" + (string)m[1]));
                if (model == null) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                if (caps.UsagePage < 0xFF00 || caps.OutputReportByteLength < 21 || caps.InputReportByteLength < 17) continue;
                var h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                var k = new KcMouse
                {
                    fs = new FileStream(h, FileAccess.ReadWrite, 1, true), inLen = caps.InputReportByteLength, outLen = caps.OutputReportByteLength,
                    vid = (string)model[0], name = (string)model[2], receiver = (bool)model[3],
                    needsDescriptor = (string)model[0] == "362d" && (string)model[1] == "ff1c"
                };
                try { if (k.Setup()) return k; } catch { }
                k.Dispose();
            }
            return null;
        }

        byte[] ReadOne(int timeoutMs)
        {
            if (pending == null)
            {
                pendingBuf = new byte[inLen];
                pending = fs.BeginRead(pendingBuf, 0, pendingBuf.Length, null, null);
            }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, timeoutMs))) return null;
            int n;
            try { n = fs.EndRead(pending); }
            finally { pending = null; }
            return n > 0 ? (byte[])pendingBuf.Clone() : null;
        }

        void Send(byte reportId, byte[] data)
        {
            var msg = new byte[outLen];
            msg[0] = reportId;
            Array.Copy(data, 0, msg, 1, Math.Min(data.Length, outLen - 1));
            var w = fs.BeginWrite(msg, 0, msg.Length, null, null);
            if (!w.AsyncWaitHandle.WaitOne(1000)) throw new TimeoutException("The mouse did not accept the message.");
            fs.EndWrite(w);
        }

        // Sends a command and waits for the answer to it (the answer's bytes after the report id, or null).
        byte[] Ask(byte reportId, byte[] data, byte answerReport, byte cmd, int timeoutMs = 400, int tries = 2)
        {
            for (int attempt = 0; attempt < tries; attempt++)
            {
                while (ReadOne(0) != null) { }
                Send(reportId, data);
                int deadline = Environment.TickCount + timeoutMs;
                while (true)
                {
                    int left = deadline - Environment.TickCount;
                    if (left <= 0) break;
                    var r = ReadOne(left);
                    if (r == null) break;
                    if (r.Length < 2 || r[0] != answerReport || r[1] != cmd) continue;   // status reports the mouse sends by itself
                    var a = new byte[r.Length - 1];
                    Array.Copy(r, 1, a, 0, a.Length);
                    return a;
                }
                if (receiver) Thread.Sleep(60);
            }
            return null;
        }

        static byte[] Short(params int[] b) { var d = new byte[20]; for (int i = 0; i < b.Length; i++) d[i] = (byte)b[i]; return d; }
        static byte[] Long(params int[] b) { var d = new byte[63]; for (int i = 0; i < b.Length; i++) d[i] = (byte)b[i]; return d; }

        bool Setup()
        {
            var v = Ask(0xB5, Short(2, 0), 0xB6, 2);
            if (v == null || v.Length < 16 || v[14] == 51) return false;   // 51: the "Lite" protocol, not this one
            if ((v[9] & 7) == 1) receiver = true;
            if (receiver)
            {
                // a receiver with no mouse switched on answers, but the mouse can't
                var st = Ask(0xB5, Short(3), 0xB6, 3);
                if (st == null || st.Length < 17 || (st[6] == 0 && st[11] == 0 && st[16] == 0)) return false;
                Thread.Sleep(60);
            }
            ReadRates();
            try
            {
                var info = LongRead(Long(6), 6);
                if (info != null && info.Length >= 43)
                {
                    int max = info[40] | info[41] << 8, step = info[42];
                    if (max >= 1000 && max <= 100000) dpiMax = max;
                    if (step >= 1 && step <= 100) dpiStep = step;
                }
            }
            catch { }
            return usbCodes.Count > 0 || rfCodes.Count > 0 || GetDpi() > 0;
        }

        // Long answers through a receiver need it to have the mouse ready first.
        byte[] LongRead(byte[] cmd, byte want)
        {
            if (receiver && needsDescriptor && !descriptorReady)
            {
                if (Ask(0xB3, Long(4, 0), 0xB4, 4, 600) != null) descriptorReady = true;
                Thread.Sleep(60);
            }
            return Ask(0xB3, cmd, 0xB4, want, receiver ? 700 : 400);
        }

        void ReadRates()
        {
            var r = Ask(0xB5, Short(75), 0xB6, 75);
            if (r != null && r.Length >= 17)
            {
                int n = r[3], m = r[4];
                if (n >= 1 && n <= 7 && m >= 1 && m <= 7)
                {
                    usbCodes = Enumerable.Range(0, Math.Min(n, 6)).Select(i => (int)r[5 + i]).ToList();
                    if (n == 7 && r.Length > 17 && r[17] != 0) usbCodes.Add(r[17]);
                    rfCodes = Enumerable.Range(0, Math.Min(m, 6)).Select(i => (int)r[11 + i]).ToList();
                    if (m == 7 && r.Length > 18 && r[18] != 0) rfCodes.Add(r[18]);
                    usbIdx = r[1]; rfIdx = r[2];
                    return;
                }
            }
            // older firmware: the rate table is in the mouse information
            var info = LongRead(Long(6), 6);
            if (info == null || info.Length < 54) return;
            usbCodes = Enumerable.Range(43, 6).Select(i => (int)info[i]).ToList();
            if (info[53] <= 6) usbCodes.Add(info[53]);
            rfCodes = usbCodes.ToList();
            usbIdx = info[2] >> 4; rfIdx = info[3] >> 4;
        }

        public int GetRate()
        {
            ReadRates();
            var t = receiver ? rfCodes : usbCodes;
            int i = receiver ? rfIdx : usbIdx;
            int hz;
            return i >= 0 && i < t.Count && CodeHz.TryGetValue(t[i], out hz) ? hz : 0;
        }

        public void SetRate(int hz)
        {
            ReadRates();
            int code = CodeHz.Where(kv => kv.Value == hz).Select(kv => kv.Key).DefaultIfEmpty(-1).First();
            int a = usbCodes.IndexOf(code), o = rfCodes.IndexOf(code);
            if (code < 0 || (receiver ? o : a) < 0) throw new ArgumentException("This mouse doesn't do " + hz + " Hz.");
            if (a < 0) a = usbIdx;
            if (o < 0) o = rfIdx;
            var d = new byte[20];
            d[0] = 74; d[1] = (byte)a; d[2] = (byte)o; d[3] = (byte)usbCodes.Count; d[4] = (byte)rfCodes.Count;
            for (int i = 0; i < Math.Min(6, usbCodes.Count); i++) d[5 + i] = (byte)usbCodes[i];
            for (int i = 0; i < Math.Min(6, rfCodes.Count); i++) d[11 + i] = (byte)rfCodes[i];
            if (usbCodes.Count == 7) d[17] = (byte)usbCodes[6];
            if (rfCodes.Count == 7) d[18] = (byte)rfCodes[6];
            Send(0xB5, d);
            Thread.Sleep(receiver ? 250 : 120);
            if (GetRate() != hz) throw new TimeoutException("The mouse didn't take it. If GravaStar's software is open, close it and try again.");
        }

        public int SnapDpi(int dpi)
        {
            dpi = Math.Max(DpiMin, Math.Min(DpiMax, dpi));
            return Math.Max(DpiMin, Math.Min(DpiMax, (dpi + dpiStep / 2) / dpiStep * dpiStep));
        }

        // The DPI table: { usb stage, rf stage, bluetooth stage, count, x[8], y[8], linked }
        byte[] ReadDpiTable()
        {
            var d = LongRead(Long(73), 73);
            if (d == null && !receiver) { Thread.Sleep(80); d = LongRead(Long(73), 73); }   // an S1 Pro by cable can miss the first one
            return d != null && d.Length >= 38 && d[4] >= 1 && d[4] <= 8 ? d : null;
        }

        int Stage(byte[] t) { int s = receiver ? t[2] : t[1]; return s < t[4] ? s : 0; }

        public int GetDpi()
        {
            var t = ReadDpiTable();
            if (t == null) return 0;
            int s = Stage(t);
            return t[5 + s * 2] | t[6 + s * 2] << 8;
        }

        public void SetDpi(int dpi)
        {
            dpi = SnapDpi(dpi);
            var t = ReadDpiTable();
            if (t == null) throw new TimeoutException("The mouse didn't answer.");
            int s = Stage(t), count = t[4];
            var d = new byte[63];
            d[0] = 72; d[1] = t[1]; d[2] = t[2]; d[3] = t[3]; d[4] = t[4];
            Array.Copy(t, 5, d, 5, 32);
            for (int i = 0; i < count; i++)   // a stage set to 0 isn't allowed: 800, like GravaStar's software
            {
                if ((d[5 + i * 2] | d[6 + i * 2] << 8) == 0) { d[5 + i * 2] = 800 & 255; d[6 + i * 2] = 800 >> 8; }
                if ((d[21 + i * 2] | d[22 + i * 2] << 8) == 0) { d[21 + i * 2] = 800 & 255; d[22 + i * 2] = 800 >> 8; }
            }
            d[5 + s * 2] = (byte)(dpi & 255); d[6 + s * 2] = (byte)(dpi >> 8);
            d[21 + s * 2] = (byte)(dpi & 255); d[22 + s * 2] = (byte)(dpi >> 8);
            d[37] = (byte)(t[37] & ((1 << count) - 1));
            Send(0xB3, d);
            Thread.Sleep(receiver ? 250 : 120);
            if (GetDpi() != dpi) throw new TimeoutException("The mouse didn't take it. If GravaStar's software is open, close it and try again.");
        }

        public override string ToString() { return "GravaStar " + name; }

        public void Dispose() { try { fs.Dispose(); } catch { } }
    }

    // ------------------------------------------------------------------ Network adapters
    // Reads every real (physical) Ethernet and Wi-Fi adapter with Windows' own NetAdapter commands, picks the best
    // value for gaming from what that adapter's driver offers, and changes them with one Windows OK (admin).
    class NetProp
    {
        public string Display, Keyword, Value, Reg, DefReg = "", DefDisp = "";
        public string[] ValidDisp = new string[0], ValidReg = new string[0];
        public long Min = -1, Max = -1, Step = 1;
    }

    class NetAdapter
    {
        public string Name, Desc, Media, Status, Speed;
        public bool WiFi;
        public List<NetProp> Props = new List<NetProp>();
        public bool Up { get { return string.Equals(Status, "Up", StringComparison.OrdinalIgnoreCase); } }
        public string Kind { get { return WiFi ? "Wi-Fi" : "Ethernet"; } }
    }

    class NetChange
    {
        public NetAdapter Adapter;
        public NetProp Prop;
        public string ToDisp, ToReg, Why;
    }

    // Windows settings that make games run smoother, all per user (no admin, nothing to install), each one undoable.
    static class WinOpt
    {
        public class Item
        {
            public string Key, Name, Desc;
            public bool Best;                 // the setting's state that's best for games
            public Func<bool?> Get;           // null = not on this PC
            public Action<bool> Set;
            public Func<string> Raw;          // what it is now, to put back with Restore
            public Action<string> Restore;
        }

        const string GameBar = @"Software\Microsoft\GameBar", GameStore = @"System\GameConfigStore", Dvr = @"Software\Microsoft\Windows\CurrentVersion\GameDVR",
                     Dx = @"Software\Microsoft\DirectX\UserGpuPreferences", DxName = "DirectXUserGlobalSettings",
                     Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        const string HighPlan = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", BalancedPlan = "381b4222-f694-41f0-9685-ff5bb260df2e";
        static string BackupFile { get { return Path.Combine(Store.DataDir, "optimize_backup.txt"); } }

        static int? GetDword(string path, string name)
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path))
            {
                var v = k == null ? null : k.GetValue(name);
                return v is int ? (int?)(int)v : null;
            }
        }
        static void SetDword(string path, string name, int? v)
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path))
            {
                if (v == null) k.DeleteValue(name, false); else k.SetValue(name, v.Value, Microsoft.Win32.RegistryValueKind.DWord);
            }
        }
        static string DwordRaw(string path, string name) { var v = GetDword(path, name); return v == null ? "-" : v.Value.ToString(); }
        static void DwordRestore(string path, string name, string raw) { int n; SetDword(path, name, int.TryParse(raw, out n) ? (int?)n : null); }

        // Optimizations for windowed games / VRR live in one string: "SwapEffectUpgradeEnable=1;VRROptimizeEnable=0;"
        static List<KeyValuePair<string, string>> DxPairs()
        {
            var list = new List<KeyValuePair<string, string>>();
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Dx))
            {
                string s = k == null ? null : k.GetValue(DxName) as string;
                if (s != null)
                    foreach (var part in s.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq > 0) list.Add(new KeyValuePair<string, string>(part.Substring(0, eq).Trim(), part.Substring(eq + 1).Trim()));
                    }
            }
            return list;
        }
        static string DxGet(string key)
        {
            var kv = DxPairs().FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            return kv.Key == null ? null : kv.Value;
        }
        static void DxSet(string key, string value)
        {
            var list = DxPairs().Where(p => !string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (value != null) list.Add(new KeyValuePair<string, string>(key, value));
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Dx))
            {
                if (list.Count == 0) k.DeleteValue(DxName, false);
                else k.SetValue(DxName, string.Concat(list.Select(p => p.Key + "=" + p.Value + ";")));
            }
        }

        // Power plans, by powercfg (switching plans needs no admin).
        static string PowerCfg(string args)
        {
            var psi = new ProcessStartInfo("powercfg.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(10000);
                return o;
            }
        }
        static string ActivePlan()
        {
            var m = Regex.Match(PowerCfg("/getactivescheme"), "[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}");
            return m.Success ? m.Value.ToLowerInvariant() : null;
        }
        // The plans that count as fast: High performance, and any plan named Ultimate / High performance (added by tools).
        static List<string> FastPlans()
        {
            var fast = new List<string>();
            foreach (Match m in Regex.Matches(PowerCfg("/list"), @"([0-9a-fA-F]{8}-[0-9a-fA-F-]{27})\s+\(([^)]*)\)"))
            {
                string guid = m.Groups[1].Value.ToLowerInvariant(), name = m.Groups[2].Value;
                if (guid == HighPlan || name.IndexOf("Ultimate", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("High performance", StringComparison.OrdinalIgnoreCase) >= 0)
                    fast.Add(guid);
            }
            return fast;
        }
        // The one to switch to: Windows' own High performance first, else the first fast plan. Null if none.
        static string FastPlan(List<string> fast) { return fast.Contains(HighPlan) ? HighPlan : fast.FirstOrDefault(); }
        static readonly Regex PlanId = new Regex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");

        // One setting of the active power plan (Power Options > Advanced). Plugged-in (AC) value, null if this PC doesn't have it.
        const string UsbGroup = "2a737441-1930-4402-8d77-b2bebba308a3", UsbSuspend = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226",
                     PciGroup = "501a4d13-42af-4429-9fd1-a8218c268e20", PciLinkPower = "ee12f906-d277-404b-b6da-e5fa1a576df5";
        static int?[] PlanValues(string plan, string group, string setting)
        {
            string o = PowerCfg("/query " + plan + " " + group + " " + setting);
            var ac = Regex.Match(o, @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)");
            var dc = Regex.Match(o, @"Current DC Power Setting Index:\s*0x([0-9a-fA-F]+)");
            return new[] { ac.Success ? (int?)Convert.ToInt32(ac.Groups[1].Value, 16) : null, dc.Success ? (int?)Convert.ToInt32(dc.Groups[1].Value, 16) : null };
        }
        static void SetPlanValue(string plan, string group, string setting, int ac, int dc)
        {
            PowerCfg("/setacvalueindex " + plan + " " + group + " " + setting + " " + ac);
            PowerCfg("/setdcvalueindex " + plan + " " + group + " " + setting + " " + dc);
            if (plan == ActivePlan()) PowerCfg("/setactive " + plan);   // makes the change take effect now
        }
        static Item PlanItem(string key, string name, string desc, string group, string setting)
        {
            return new Item
            {
                Key = key, Name = name, Desc = desc, Best = false,
                Get = () => { int? v = PlanValues("SCHEME_CURRENT", group, setting)[0]; return v == null ? (bool?)null : v.Value != 0; },
                Set = on => { string plan = ActivePlan(); if (plan != null) SetPlanValue(plan, group, setting, on ? 1 : 0, on ? 1 : 0); },
                // Kept with the plan it belongs to, so Undo fixes that plan even after the plan was switched.
                Raw = () => { string plan = ActivePlan(); var v = PlanValues("SCHEME_CURRENT", group, setting); return plan == null || v[0] == null ? "-" : plan + "|" + v[0] + "|" + (v[1] ?? v[0]); },
                Restore = r =>
                {
                    var f = r.Split('|'); int ac, dc;
                    if (f.Length == 3 && PlanId.IsMatch(f[0]) && int.TryParse(f[1], out ac) && int.TryParse(f[2], out dc)) SetPlanValue(f[0], group, setting, ac, dc);
                }
            };
        }
        // Enhance pointer precision (mouse acceleration): SPI_GETMOUSE / SPI_SETMOUSE, Windows' own on values are 6, 10, 1.
        static int[] MouseAccel() { var a = new int[3]; Native.SpiArr(0x03, 0, a, 0); return a; }
        static void SetMouseAccel(int[] a) { Native.SpiArr(0x04, 0, a, 3); }
        // The Sticky / Filter / Toggle keys shortcuts (Shift five times, holding right Shift, holding Num Lock).
        static bool KeyShortcuts() { return MouseState.HotkeyOn(0x3A, 2) || MouseState.HotkeyOn(0x32, 6) || MouseState.HotkeyOn(0x34, 2); }
        static void SetKeyShortcuts(bool sticky, bool filter, bool toggle)
        {
            MouseState.SetHotkey(0x3A, 0x3B, 2, sticky, 3);
            MouseState.SetHotkey(0x32, 0x33, 6, filter, 3);
            MouseState.SetHotkey(0x34, 0x35, 2, toggle, 3);
        }
        const string Content = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";

        static bool Animations() { int v = 0; Native.SpiGetInt(0x1042, 0, ref v, 0); return v != 0; }   // SPI_GETCLIENTAREAANIMATION
        static void SetAnimations(bool on) { Native.SpiSet(0x1043, 0, (IntPtr)(on ? 1 : 0), 3); }      // SPI_SETCLIENTAREAANIMATION, save + tell apps

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, string lParam, int flags, int timeout, out IntPtr result);
        static void TellWindows(string area) { IntPtr r; SendMessageTimeout((IntPtr)0xFFFF, 0x1A, IntPtr.Zero, area, 2, 1000, out r); }

        public static readonly Item[] Items =
        {
            new Item
            {
                Key = "gamemode", Name = "Game Mode", Best = true,
                Desc = "Windows puts the game first: fewer background updates and tasks while you play.",
                Get = () => (GetDword(GameBar, "AutoGameModeEnabled") ?? 1) != 0,
                Set = on => SetDword(GameBar, "AutoGameModeEnabled", on ? 1 : 0),
                Raw = () => DwordRaw(GameBar, "AutoGameModeEnabled"),
                Restore = r => DwordRestore(GameBar, "AutoGameModeEnabled", r)
            },
            new Item
            {
                Key = "captures", Name = "Game Bar recording", Best = false,
                Desc = "Records your games in the background. Off stops the small stutters it can cause.",
                Get = () => (GetDword(GameStore, "GameDVR_Enabled") ?? 1) != 0 && (GetDword(Dvr, "AppCaptureEnabled") ?? 1) != 0,
                Set = on => { SetDword(GameStore, "GameDVR_Enabled", on ? 1 : 0); SetDword(Dvr, "AppCaptureEnabled", on ? 1 : 0); },
                Raw = () => DwordRaw(GameStore, "GameDVR_Enabled") + "|" + DwordRaw(Dvr, "AppCaptureEnabled"),
                Restore = r => { var f = (r + "|").Split('|'); DwordRestore(GameStore, "GameDVR_Enabled", f[0]); DwordRestore(Dvr, "AppCaptureEnabled", f[1]); }
            },
            new Item
            {
                Key = "gamebarbutton", Name = "Controller button opens Game Bar", Best = false,
                Desc = "The controller's home button pops Game Bar over your game. Off stops it opening by accident.",
                Get = () => (GetDword(GameBar, "UseNexusForGameBarEnabled") ?? 1) != 0,
                Set = on => SetDword(GameBar, "UseNexusForGameBarEnabled", on ? 1 : 0),
                Raw = () => DwordRaw(GameBar, "UseNexusForGameBarEnabled"),
                Restore = r => DwordRestore(GameBar, "UseNexusForGameBarEnabled", r)
            },
            new Item
            {
                Key = "windowed", Name = "Optimizations for windowed games", Best = true,
                Desc = "Borderless and windowed games get the same low delay as full screen.",
                Get = () => DxGet("SwapEffectUpgradeEnable") == "1",
                Set = on => DxSet("SwapEffectUpgradeEnable", on ? "1" : "0"),
                Raw = () => DxGet("SwapEffectUpgradeEnable") ?? "-",
                Restore = r => DxSet("SwapEffectUpgradeEnable", r == "-" ? null : r)
            },
            new Item
            {
                Key = "vrr", Name = "Variable refresh rate in windowed games", Best = true,
                Desc = "Lets G-Sync / FreeSync work in borderless games too, so there's less tearing and stutter.",
                Get = () => DxGet("VRROptimizeEnable") == "1",
                Set = on => DxSet("VRROptimizeEnable", on ? "1" : "0"),
                Raw = () => DxGet("VRROptimizeEnable") ?? "-",
                Restore = r => DxSet("VRROptimizeEnable", r == "-" ? null : r)
            },
            new Item
            {
                Key = "power", Name = "High performance power plan", Best = true,
                Desc = "Keeps the CPU at full speed instead of slowing down to save power. Uses a bit more power.",
                Get = () => { var fast = FastPlans(); if (fast.Count == 0) return null; return fast.Contains(ActivePlan() ?? ""); },
                Set = on =>
                {
                    var fast = FastPlans(); bool isFast = fast.Contains(ActivePlan() ?? "");
                    if (on && !isFast && FastPlan(fast) != null) PowerCfg("/setactive " + FastPlan(fast));
                    else if (!on && isFast) PowerCfg("/setactive " + BalancedPlan);
                },
                Raw = () => ActivePlan() ?? "-",
                Restore = r => { if (PlanId.IsMatch(r)) PowerCfg("/setactive " + r); }
            },
            PlanItem("usbsuspend", "USB selective suspend",
                "Lets Windows put idle USB devices to sleep. Off keeps your mouse and controller always awake.",
                UsbGroup, UsbSuspend),
            PlanItem("pcilink", "PCI Express power saving",
                "Lets the graphics card's link nap between frames. Off avoids the small wake-up delays.",
                PciGroup, PciLinkPower),
            new Item
            {
                Key = "precision", Name = "Enhance pointer precision", Best = false,
                Desc = "Mouse acceleration: quick moves go further. Off makes aim the same at every speed.",
                Get = () => MouseAccel()[2] != 0,
                Set = on => SetMouseAccel(on ? new[] { 6, 10, 1 } : new[] { 0, 0, 0 }),
                Raw = () => string.Join(",", MouseAccel().Select(v => v.ToString()).ToArray()),
                Restore = r =>
                {
                    var f = r.Split(','); int a, b, c;
                    if (f.Length == 3 && int.TryParse(f[0], out a) && int.TryParse(f[1], out b) && int.TryParse(f[2], out c)) SetMouseAccel(new[] { a, b, c });
                }
            },
            new Item
            {
                Key = "keyshortcuts", Name = "Sticky Keys and Filter Keys shortcuts", Best = false,
                Desc = "Pressing Shift 5 times or holding it opens a pop-up that pulls you out of the game.",
                Get = () => KeyShortcuts(),
                Set = on => SetKeyShortcuts(on, on, on),
                Raw = () => (MouseState.HotkeyOn(0x3A, 2) ? "1" : "0") + (MouseState.HotkeyOn(0x32, 6) ? "1" : "0") + (MouseState.HotkeyOn(0x34, 2) ? "1" : "0"),
                Restore = r => { if (r.Length == 3) SetKeyShortcuts(r[0] == '1', r[1] == '1', r[2] == '1'); }
            },
            new Item
            {
                Key = "tips", Name = "Windows tips and suggestions", Best = false,
                Desc = "Pop-ups with tips about Windows. Off means fewer notifications while you play.",
                Get = () => (GetDword(Content, "SubscribedContent-338389Enabled") ?? 1) != 0,
                Set = on => SetDword(Content, "SubscribedContent-338389Enabled", on ? 1 : 0),
                Raw = () => DwordRaw(Content, "SubscribedContent-338389Enabled"),
                Restore = r => DwordRestore(Content, "SubscribedContent-338389Enabled", r)
            },
            new Item
            {
                Key = "animations", Name = "Animation effects", Best = false,
                Desc = "Windows opening, closing and sliding. Off makes the desktop snappier.",
                Get = () => Animations(),
                Set = on => SetAnimations(on),
                Raw = () => Animations() ? "1" : "0",
                Restore = r => SetAnimations(r == "1")
            },
            new Item
            {
                Key = "transparency", Name = "Transparency effects", Best = false,
                Desc = "See-through taskbar and windows. Off takes a little work off the graphics card.",
                Get = () => (GetDword(Personalize, "EnableTransparency") ?? 1) != 0,
                Set = on => { SetDword(Personalize, "EnableTransparency", on ? 1 : 0); TellWindows("ImmersiveColorSet"); },
                Raw = () => DwordRaw(Personalize, "EnableTransparency"),
                Restore = r => { DwordRestore(Personalize, "EnableTransparency", r); TellWindows("ImmersiveColorSet"); }
            },
        };

        // Remembers how a setting was before GearDeck first changed it.
        public static Dictionary<string, string> LoadBackup()
        {
            var d = new Dictionary<string, string>();
            try
            {
                if (File.Exists(BackupFile))
                    foreach (var line in File.ReadAllLines(BackupFile))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0 && !d.ContainsKey(line.Substring(0, eq))) d[line.Substring(0, eq)] = line.Substring(eq + 1);
                    }
            }
            catch { }
            return d;
        }
        static void SaveBackup(Dictionary<string, string> d)
        {
            Directory.CreateDirectory(Store.DataDir);
            if (d.Count == 0) { if (File.Exists(BackupFile)) File.Delete(BackupFile); return; }
            File.WriteAllLines(BackupFile, d.Select(kv => kv.Key + "=" + kv.Value).ToArray());
        }

        // Changes one setting, keeping its first value for Undo.
        public static void Change(Item it, bool on)
        {
            var b = LoadBackup();
            if (!b.ContainsKey(it.Key)) { b[it.Key] = it.Raw(); SaveBackup(b); }
            it.Set(on);
        }

        // Puts back everything GearDeck changed. Returns how many settings went back.
        public static int Undo()
        {
            var b = LoadBackup();
            int n = 0;
            foreach (var it in Items)
            {
                string raw;
                if (!b.TryGetValue(it.Key, out raw)) continue;
                try { it.Restore(raw); n++; } catch { }
            }
            SaveBackup(new Dictionary<string, string>());
            return n;
        }
    }

    // Game network profiles: a Windows QoS policy per game marks its traffic high priority (DSCP 46, "expedited").
    // Windows keeps the policies, so they work from the moment the PC starts, with or without GearDeck open.
    static class GameNet
    {
        public class Game
        {
            public string Key, Name;
            public string[] Exes, Paths;   // Paths: where the game usually is, to show whether it's installed
        }

        const string Steam = @"%ProgramFiles(x86)%\Steam\steamapps\common\";
        public static readonly Game[] Games =
        {
            new Game { Key = "cod", Name = "Call of Duty (Modern Warfare 4, Warzone)", Exes = new[] { "cod.exe" },
                       Paths = new[] { @"%ProgramFiles(x86)%\Call of Duty\_retail_\cod.exe", Steam + @"Call of Duty HQ\cod.exe" } },
            new Game { Key = "bf6", Name = "Battlefield 6", Exes = new[] { "bf6.exe" }, Paths = new[] { Steam + @"Battlefield 6\bf6.exe", @"%ProgramFiles%\EA Games\Battlefield 6\bf6.exe" } },
            new Game { Key = "valorant", Name = "VALORANT", Exes = new[] { "VALORANT-Win64-Shipping.exe" }, Paths = new[] { @"C:\Riot Games\VALORANT" } },
            new Game { Key = "cs2", Name = "Counter-Strike 2", Exes = new[] { "cs2.exe" }, Paths = new[] { Steam + @"Counter-Strike Global Offensive\game\bin\win64\cs2.exe" } },
            new Game { Key = "r6", Name = "Rainbow Six Siege", Exes = new[] { "RainbowSix.exe", "RainbowSix_Vulkan.exe" },
                       Paths = new[] { Steam + @"Tom Clancy's Rainbow Six Siege", @"%ProgramFiles(x86)%\Ubisoft\Ubisoft Game Launcher\games\Tom Clancy's Rainbow Six Siege" } },
            new Game { Key = "arc", Name = "ARC Raiders", Exes = new[] { "PioneerGame.exe" }, Paths = new[] { Steam + @"Arc Raiders" } },
            new Game { Key = "deadlock", Name = "Deadlock", Exes = new[] { "deadlock.exe" }, Paths = new[] { Steam + @"Deadlock\game\bin\win64\deadlock.exe" } },
            new Game { Key = "rust", Name = "Rust", Exes = new[] { "RustClient.exe", "Rust.exe" }, Paths = new[] { Steam + @"Rust" } },
            new Game { Key = "wardogs", Name = "WARDOGS", Exes = new[] { "WardogsClient-Win64-Shipping.exe" }, Paths = new[] { Steam + @"Wardogs" } },
            new Game { Key = "overwatch", Name = "Overwatch", Exes = new[] { "Overwatch.exe" }, Paths = new[] { @"%ProgramFiles(x86)%\Overwatch", Steam + "Overwatch" } },
            new Game { Key = "league", Name = "League of Legends", Exes = new[] { "League of Legends.exe" }, Paths = new[] { @"C:\Riot Games\League of Legends" } },
            new Game { Key = "forza6", Name = "Forza Horizon 6", Exes = new[] { "forzahorizon6.exe" }, Paths = new[] { @"C:\XboxGames\Forza Horizon 6" } },
            new Game { Key = "roblox", Name = "Roblox", Exes = new[] { "RobloxPlayerBeta.exe" }, Paths = new[] { @"%LOCALAPPDATA%\Roblox\Versions" } },
            new Game { Key = "fortnite", Name = "Fortnite", Exes = new[] { "FortniteClient-Win64-Shipping.exe" }, Paths = new[] { @"%ProgramFiles%\Epic Games\Fortnite" } },
            new Game { Key = "apex", Name = "Apex Legends", Exes = new[] { "r5apex.exe", "r5apex_dx12.exe" }, Paths = new[] { Steam + "Apex Legends", @"%ProgramFiles%\EA Games\Apex" } },
        };

        const string QosKey = @"SOFTWARE\Policies\Microsoft\Windows\QoS", Prefix = "GearDeck ";
        static readonly Regex SafeExe = new Regex(@"^[A-Za-z0-9 ._\-]+\.exe$"), SafeKey = new Regex("^[a-z0-9]+$");

        // The name of a game that's open now, or null. GearDeck only looks at process names, never inside a game.
        public static string OpenGame()
        {
            foreach (var g in Games) { try { if (Running(g)) return g.Name; } catch { } }
            return null;
        }

        // True while the game is open (any of its exes is running).
        public static bool Running(Game g)
        {
            foreach (var exe in g.Exes)
            {
                var ps = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe));
                bool any = ps.Length > 0;
                foreach (var p in ps) p.Dispose();
                if (any) return true;
            }
            return false;
        }

        public static bool Installed(Game g)
        {
            foreach (var p in g.Paths)
            {
                string path = Environment.ExpandEnvironmentVariables(p);
                if (File.Exists(path) || Directory.Exists(path)) return true;
            }
            return false;
        }

        // The games that have a GearDeck QoS policy now (Windows keeps them under the QoS policy key).
        public static HashSet<string> Active()
        {
            var on = new HashSet<string>();
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(QosKey))
                if (k != null)
                    foreach (var name in k.GetSubKeyNames())
                        if (name.StartsWith(Prefix, StringComparison.Ordinal))
                        {
                            var parts = name.Substring(Prefix.Length).Split(' ');
                            if (parts.Length > 0) on.Add(parts[0]);
                        }
            return on;
        }

        // Replaces GearDeck's QoS policies with one per exe of the chosen games. Needs admin (Windows asks). Null = done.
        public static string Save(IList<Game> chosen)
        {
            if (chosen.Any(g => !SafeKey.IsMatch(g.Key) || g.Exes.Any(e => !SafeExe.IsMatch(e)))) return "A game name looks unusual, so nothing was changed.";
            string errFile = Path.Combine(Path.GetTempPath(), "geardeck_gamenet.txt");
            try { File.Delete(errFile); } catch { }
            var sb = new StringBuilder();
            sb.Append("$ErrorActionPreference = 'Stop'\r\ntry {\r\n");
            // Windows only uses DSCP marks on a PC outside a company domain when this is set.
            sb.Append("  $q = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\QoS'; if (-not (Test-Path $q)) { New-Item $q -Force | Out-Null }\r\n");
            sb.Append("  Set-ItemProperty $q -Name 'Do not use NLA' -Value '1' -Type String\r\n");
            sb.Append("  Get-NetQosPolicy -PolicyStore localhost -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '" + Prefix + "*' } | ForEach-Object { Remove-NetQosPolicy -Name $_.Name -PolicyStore localhost -Confirm:$false }\r\n");
            foreach (var g in chosen)
                foreach (var exe in g.Exes)
                    sb.Append("  New-NetQosPolicy -Name '" + Prefix + g.Key + " " + exe + "' -AppPathNameMatchCondition '" + exe + "' -DSCPAction 46 -NetworkProfile All -PolicyStore localhost | Out-Null\r\n");
            // The QoS Packet Scheduler does the marking: turn it back on where a "tweak" turned it off.
            sb.Append("  Get-NetAdapterBinding -ComponentID ms_pacer -ErrorAction SilentlyContinue | Where-Object { -not $_.Enabled } | ForEach-Object { Enable-NetAdapterBinding -Name $_.Name -ComponentID ms_pacer }\r\n");
            sb.Append("  gpupdate /target:computer /force | Out-Null\r\n  exit 0\r\n");
            sb.Append("} catch { [IO.File]::WriteAllText('" + errFile.Replace("'", "''") + "', $_.Exception.Message); exit 1 }\r\n");

            string psArgs = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(sb.ToString()));
            string conhost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
            bool headless = File.Exists(conhost) && Environment.OSVersion.Version.Build >= 17763;
            try
            {
                var psi = headless ? new ProcessStartInfo(conhost, "--headless \"" + Store.PowerShellExe + "\" " + psArgs)
                                   : new ProcessStartInfo(Store.PowerShellExe, psArgs);
                psi.Verb = "runas"; psi.UseShellExecute = true; psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (var p = Process.Start(psi))
                    if (!p.WaitForExit(120000)) return "Windows took too long. Try again in a minute.";
            }
            catch (System.ComponentModel.Win32Exception) { return "Cancelled. Windows needs your OK to change network priority."; }
            try { if (File.Exists(errFile)) { string e = File.ReadAllText(errFile).Trim(); File.Delete(errFile); if (e.Length > 0) return "Windows said: " + e; } } catch { }
            // Check it really happened.
            var now = Active();
            if (chosen.Any(g => !now.Contains(g.Key)) || now.Any(k => !chosen.Any(g => g.Key == k))) return "Windows didn't keep the change. Try again.";
            return null;
        }
    }

    static class NetTuner
    {
        static string BackupFile { get { return Path.Combine(Store.DataDir, "network_backup.txt"); } }

        // ---- reading
        public static List<NetAdapter> Read()
        {
            const string script =
                "$ErrorActionPreference = 'SilentlyContinue'\r\n" +
                "[Console]::OutputEncoding = [Text.Encoding]::UTF8\r\n" +
                "function C($s) { if ($s -eq $null) { '' } else { ([string]$s) -replace \"[`t`r`n|]\", ' ' } }\r\n" +
                "$all = @(Get-NetAdapterAdvancedProperty -AllProperties)\r\n" +
                "foreach ($a in Get-NetAdapter -Physical) {\r\n" +
                "  'A' + \"`t\" + (C $a.Name) + \"`t\" + (C $a.InterfaceDescription) + \"`t\" + (C $a.PhysicalMediaType) + \"`t\" + (C $a.Status) + \"`t\" + (C $a.LinkSpeed)\r\n" +
                "  foreach ($p in ($all | Where-Object { $_.Name -eq $a.Name -and $_.RegistryKeyword })) {\r\n" +
                "    'P' + \"`t\" + (C $p.DisplayName) + \"`t\" + (C $p.RegistryKeyword) + \"`t\" + (C $p.DisplayValue) + \"`t\" + (C (@($p.RegistryValue) -join ',')) + \"`t\" +\r\n" +
                "      ((@($p.ValidDisplayValues) | ForEach-Object { C $_ }) -join '|') + \"`t\" + ((@($p.ValidRegistryValues) | ForEach-Object { C $_ }) -join '|') + \"`t\" +\r\n" +
                "      (C $p.NumericParameterMinValue) + \"`t\" + (C $p.NumericParameterMaxValue) + \"`t\" + (C $p.NumericParameterStepValue) + \"`t\" +\r\n" +
                "      (C (@($p.DefaultRegistryValue) -join ',')) + \"`t\" + (C $p.DefaultDisplayValue)\r\n" +
                "  }\r\n" +
                "}\r\n";
            var list = new List<NetAdapter>();
            string output = RunHidden(script, 45000);
            if (output == null) return null;
            NetAdapter cur = null;
            foreach (var raw in output.Split('\n'))
            {
                var f = raw.TrimEnd('\r').Split('\t');
                if (f[0] == "A" && f.Length >= 6)
                {
                    string media = f[3];
                    bool wifi = Regex.IsMatch(media, "802\\.11|wireless", RegexOptions.IgnoreCase);
                    bool eth = Regex.IsMatch(media, "802\\.3", RegexOptions.IgnoreCase);
                    cur = wifi || eth ? new NetAdapter { Name = f[1], Desc = f[2], Media = media, Status = f[4], Speed = f[5], WiFi = wifi } : null;
                    if (cur != null) list.Add(cur);
                }
                else if (f[0] == "P" && f.Length >= 10 && cur != null)
                {
                    var p = new NetProp { Display = f[1], Keyword = f[2], Value = f[3], Reg = f[4] };
                    if (f[5].Length > 0) p.ValidDisp = f[5].Split('|');
                    if (f[6].Length > 0) p.ValidReg = f[6].Split('|');
                    long n;
                    if (long.TryParse(f[7], out n)) p.Min = n;
                    if (long.TryParse(f[8], out n)) p.Max = n;
                    if (long.TryParse(f[9], out n) && n > 0) p.Step = n;
                    if (f.Length >= 12) { p.DefReg = f[10]; p.DefDisp = f[11]; }
                    cur.Props.Add(p);
                }
            }
            return list;
        }

        // Runs a PowerShell script with no window and returns what it printed (null when it couldn't run).
        static string RunHidden(string script, int timeoutMs)
        {
            var psi = new ProcessStartInfo(Store.PowerShellExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using (var p = Process.Start(psi))
            {
                p.ErrorDataReceived += delegate { };
                p.BeginErrorReadLine();
                var read = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
                return read.Wait(5000) ? read.Result : null;
            }
        }

        // ---- choosing
        // keywords (Windows' standard names, then makers' own), or the name the driver shows; what to pick; why.
        class Rule
        {
            public string[] Keys; public Regex Name; public Regex Want; public bool Eth, Wifi, Biggest; public string Why;
        }
        static Rule R(string keys, string name, string want, bool eth, bool wifi, string why)
        {
            return new Rule
            {
                Keys = keys.Length == 0 ? new string[0] : keys.Split(','),
                Name = name == null ? null : new Regex(name, RegexOptions.IgnoreCase),
                Want = want == null ? null : new Regex(want, RegexOptions.IgnoreCase),
                Eth = eth, Wifi = wifi, Biggest = want == null, Why = why
            };
        }
        const string Off = @"^(\d+\.\s*)?(disabled?|off)$", On = @"^(\d+\.\s*)?(enabled?|on)$";
        static readonly Rule[] Rules =
        {
            // power saving: saves a little power, but slows the link down or wakes it up late
            R("*EEE,EEELinkAdvertisement", @"^energy[- ]efficient ethernet$", Off, true, false, "Energy saving that adds tiny delays when traffic starts."),
            R("AdvancedEEE", @"^advanced eee$", Off, true, false, "Extra energy saving that adds delay."),
            R("EnableGreenEthernet", @"^green ethernet$", Off, true, false, "Lowers power on short cables; can cause lag spikes."),
            R("GigaLite", @"^giga(bit)? lite$", Off, true, false, "Drops the link to a slower speed to save power."),
            R("PowerSavingMode,AutoPowerSaveModeEnabled", @"^power saving mode$", Off, true, false, "Puts the adapter to sleep between packets."),
            R("*SelectiveSuspend", @"^selective suspend$", Off, true, true, "Lets Windows suspend the adapter when idle."),
            R("ReduceSpeedOnPowerDown", @"^reduce speed on power down$", Off, true, false, "Slows the link when the PC idles."),
            R("ULPMode", @"^ultra low power mode$", Off, true, false, "Deep power saving that adds wake-up delay."),
            R("EnableConnectedPowerGating", @"power gating", Off, true, false, "Turns parts of the adapter off between packets."),
            R("LowPowerEnable", @"^power saving$", Off, false, true, "Wi-Fi power saving: the adapter naps between packets."),
            R("UAPSDSupport", @"u-?apsd", Off, false, true, "Wi-Fi power saving mode that delays packets."),
            R("MIMOPowerSaveMode", @"mimo power save", @"no smps", false, true, "Keeps every antenna on for the best signal."),
            // speed: send packets the moment they're ready
            R("*InterruptModeration", @"^interrupt moderation$", Off, true, true, "Holds packets to batch them; off means lower ping."),
            R("ITR", @"^interrupt moderation rate$", @"^off$", true, false, "Holds packets to batch them; off means lower ping."),
            R("*FlowControl", @"^flow control$", Off, true, false, "Can pause traffic when the network is busy."),
            R("*LsoV1IPv4,*LsoV2IPv4,*LsoV2IPv6", @"^large send offload", Off, true, true, "Bundles big sends; can add delay to game packets."),
            R("AdaptiveIFS", @"adaptive inter-?frame", Off, true, false, "Adds gaps between packets."),
            R("*PacketCoalescing", @"packet coalescing", Off, true, true, "Holds packets to batch them."),
            R("*RSS", @"^receive side scaling$", On, true, true, "Spreads network work over several CPU cores."),
            R("*IPChecksumOffloadIPv4,*TCPChecksumOffloadIPv4,*TCPChecksumOffloadIPv6,*UDPChecksumOffloadIPv4,*UDPChecksumOffloadIPv6", @"checksum offload", @"rx\s*&\s*tx enabled", true, true, "Lets the adapter check packets instead of the CPU."),
            R("*ReceiveBuffers", @"^receive buffers$", null, true, true, "More room for incoming packets, so none get dropped."),
            R("*TransmitBuffers", @"^transmit buffers$", null, true, true, "More room for outgoing packets, so none get dropped."),
            R("*SpeedDuplex", @"^speed (&|and) duplex$", @"^auto ?negotiation$|^auto$", true, false, "Connects at the fastest speed your router supports."),
            // Wi-Fi signal
            R("RoamAggressiveness,RoamIndicateTh", @"roam(ing)? (aggressiveness|sensitivity)", @"lowest", false, true, "Stops the adapter hunting for other access points mid-game."),
            R("ThroughputBoosterEnabled", @"throughput booster", On, false, true, "Sends Wi-Fi packets in bursts for more speed."),
            R("TxPowerLevel,TransmitPower", @"transmit power", @"highest|^(\d+\.\s*)?100", false, true, "Strongest signal to your router."),
        };

        static Rule RuleFor(NetAdapter a, NetProp p)
        {
            return Rules.FirstOrDefault(r => (a.WiFi ? r.Wifi : r.Eth) &&
                (r.Keys.Any(k => string.Equals(k, p.Keyword, StringComparison.OrdinalIgnoreCase)) || (r.Name != null && r.Name.IsMatch(p.Display))));
        }

        // The settings GearDeck tunes that aren't at the driver's own default (what Windows sets up out of the box).
        public static List<NetChange> Defaults(NetAdapter a)
        {
            var list = new List<NetChange>();
            foreach (var p in a.Props)
                if (RuleFor(a, p) != null && p.DefReg.Length > 0 && !string.Equals(p.Reg, p.DefReg, StringComparison.OrdinalIgnoreCase))
                    list.Add(new NetChange { Adapter = a, Prop = p, ToReg = p.DefReg, ToDisp = p.DefDisp.Length > 0 ? p.DefDisp : p.DefReg, Why = "Driver default" });
            return list;
        }

        // The changes for one adapter, picked from what its own driver offers. Settings already right aren't listed.
        public static List<NetChange> Plan(NetAdapter a, out int alreadyGood)
        {
            alreadyGood = 0;
            var changes = new List<NetChange>();
            foreach (var p in a.Props)
            {
                var rule = RuleFor(a, p);
                if (rule == null) continue;
                string toDisp = null, toReg = null;
                if (rule.Biggest)
                {
                    if (p.ValidReg.Length == 0 && p.Max > 0) { toReg = p.Max.ToString(); toDisp = toReg; }
                    else
                    {
                        long best = -1; int bi = -1, n = Math.Min(p.ValidDisp.Length, p.ValidReg.Length);
                        for (int i = 0; i < n; i++) { long v; if (long.TryParse(p.ValidReg[i], out v) && v > best) { best = v; bi = i; } }
                        if (bi >= 0) { toReg = p.ValidReg[bi]; toDisp = p.ValidDisp[bi]; }
                    }
                }
                else
                {
                    int n = Math.Min(p.ValidDisp.Length, p.ValidReg.Length);
                    for (int i = 0; i < n; i++)
                        if (rule.Want.IsMatch(p.ValidDisp[i].Trim())) { toReg = p.ValidReg[i]; toDisp = p.ValidDisp[i]; break; }
                }
                if (toReg == null) continue;                        // this driver has no such choice
                if (string.Equals(p.Reg, toReg, StringComparison.OrdinalIgnoreCase)) { alreadyGood++; continue; }
                changes.Add(new NetChange { Adapter = a, Prop = p, ToDisp = toDisp, ToReg = toReg, Why = rule.Why });
            }
            return changes;
        }

        // ---- changing
        static string Q(string s) { return "'" + (s ?? "").Replace("'", "''") + "'"; }

        // Sets the values (one Windows OK), then restarts each changed adapter once. Returns null when it ran, or why not.
        // Only these can be in a job: an adapter name, a setting's keyword and a value, all plain text.
        static readonly Regex SafeName = new Regex(@"^[\w\-. ()#]{1,80}$"), SafeKey = new Regex(@"^\*?[A-Za-z0-9_]{1,64}$"), SafeValue = new Regex(@"^[\w\-., ]{0,64}$");

        static string ScriptFor(List<string[]> sets)
        {
            var sb = new StringBuilder("$ErrorActionPreference = 'Continue'\r\n");
            var names = new List<string>();
            foreach (var s in sets)
            {
                sb.Append("Set-NetAdapterAdvancedProperty -Name " + Q(s[0]) + " -RegistryKeyword " + Q(s[1]) + " -RegistryValue " + Q(s[2]) + " -NoRestart\r\n");
                if (!names.Contains(s[0])) names.Add(s[0]);
            }
            foreach (var n in names) sb.Append("Restart-NetAdapter -Name " + Q(n) + " -Confirm:$false\r\n");
            sb.Append("exit 0\r\n");
            return sb.ToString();
        }

        static List<string[]> ParseJob(string job)
        {
            var sets = new List<string[]>();
            foreach (var line in job.Split('\n'))
            {
                if (line.Length == 0) continue;
                var f = line.Split('\t');
                if (f.Length != 3 || !SafeName.IsMatch(f[0]) || !SafeKey.IsMatch(f[1]) || !SafeValue.IsMatch(f[2])) return null;
                sets.Add(f);
            }
            return sets;
        }

        // Runs inside the admin copy of GearDeck: checks the job again, then changes the settings with no window.
        public static int RunAdminJob(string b64)
        {
            try
            {
                var sets = ParseJob(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
                if (sets == null || sets.Count == 0 || sets.Count > 200) return 2;
                var psi = new ProcessStartInfo(Store.PowerShellExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(ScriptFor(sets))))
                { UseShellExecute = false, CreateNoWindow = true };
                using (var p = Process.Start(psi)) return p.WaitForExit(85000) ? 0 : 3;
            }
            catch { return 1; }
        }

        public static string Apply(IEnumerable<KeyValuePair<NetAdapter, NetProp>> what, Func<NetProp, string> value)
        {
            var sets = what.Select(kv => new[] { kv.Key.Name, kv.Value.Keyword, value(kv.Value) }).ToList();
            if (sets.Count == 0) return null;
            var bad = sets.FirstOrDefault(s => !SafeName.IsMatch(s[0]) || !SafeKey.IsMatch(s[1]) || !SafeValue.IsMatch(s[2]));
            if (bad != null) return "GearDeck can't change \"" + bad[1] + "\" on \"" + bad[0] + "\" (unusual name).";
            // The installed GearDeck.exe asks Windows itself (the prompt says GearDeck) and works with no window.
            string self = AdminExe();
            if (self != null)
            {
                string job = Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join("\n", sets.Select(s => string.Join("\t", s)))));
                try
                {
                    var psi = new ProcessStartInfo(self, "--admin-net=" + job) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
                    using (var p = Process.Start(psi))
                        if (!p.WaitForExit(90000)) return "Windows took too long. Click Check again in a minute.";
                    return null;
                }
                catch (System.ComponentModel.Win32Exception ex) { if (ex.NativeErrorCode == 1223) return AdminError(ex); }   // otherwise: the way below
            }
            string psArgs = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(ScriptFor(sets)));
            string conhost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
            bool headless = File.Exists(conhost) && Environment.OSVersion.Version.Build >= 17763;
            try
            {
                var psi = headless ? new ProcessStartInfo(conhost, "--headless \"" + Store.PowerShellExe + "\" " + psArgs)
                                   : new ProcessStartInfo(Store.PowerShellExe, psArgs);
                psi.Verb = "runas"; psi.UseShellExecute = true; psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (var p = Process.Start(psi))
                    if (!p.WaitForExit(90000)) return "Windows took too long. Click Check again in a minute.";
            }
            catch (System.ComponentModel.Win32Exception) { return "Cancelled. Windows needs your OK to change network settings."; }
            return null;
        }

        // ---- undo: the values from before GearDeck first changed each setting
        public static Dictionary<string, string> LoadBackup()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(BackupFile))
                    foreach (var line in File.ReadAllLines(BackupFile))
                    {
                        var f = line.Split('\t');
                        if (f.Length == 3 && !d.ContainsKey(f[0] + "\t" + f[1])) d[f[0] + "\t" + f[1]] = f[2];
                    }
            }
            catch { }
            return d;
        }

        static string SkipFile { get { return Path.Combine(Store.DataDir, "network_skip.txt"); } }

        // Settings you unticked: Test settings leaves them alone, on every adapter, until you tick them again.
        public static HashSet<string> LoadSkips()
        {
            var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { if (File.Exists(SkipFile)) foreach (var l in File.ReadAllLines(SkipFile)) if (l.Trim().Length > 0) s.Add(l.Trim()); } catch { }
            return s;
        }

        public static void SaveSkips(HashSet<string> s)
        {
            Directory.CreateDirectory(Store.DataDir);
            File.WriteAllLines(SkipFile, s.OrderBy(x => x).ToArray());
        }

        public static void SaveBackup(Dictionary<string, string> d)
        {
            Directory.CreateDirectory(Store.DataDir);
            if (d.Count == 0) { if (File.Exists(BackupFile)) File.Delete(BackupFile); return; }
            File.WriteAllLines(BackupFile, d.Select(kv => kv.Key + "\t" + kv.Value).ToArray());
        }

        // ---- testing: try each value of the settings that change ping, measure, keep the fastest
        public static string TestFile { get { return Path.Combine(Store.DataDir, "network_test.txt"); } }
        public static string StopFile { get { return Path.Combine(Store.DataDir, "network_test_stop.txt"); } }

        // These change ping the most, so they're tested first (and kept if you press Stop part way).
        static readonly string[] TestFirst = { "*InterruptModeration", "ITR", "*FlowControl", "*RSS", "*PacketCoalescing" };

        // Settings that work together are tried together (one try per choice instead of one per setting), which keeps
        // the test short: all the power saving ones, all the checksum offloads, all the large send offloads.
        static readonly string[] PowerKeys = { "*EEE", "EEELinkAdvertisement", "AdvancedEEE", "EnableGreenEthernet", "GigaLite", "PowerSavingMode",
            "AutoPowerSaveModeEnabled", "*SelectiveSuspend", "ReduceSpeedOnPowerDown", "ULPMode", "EnableConnectedPowerGating", "LowPowerEnable", "UAPSDSupport" };

        static string GroupOf(string key)
        {
            if (PowerKeys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))) return "Power saving";
            if (key.IndexOf("ChecksumOffload", StringComparison.OrdinalIgnoreCase) >= 0) return "Checksum offload";
            if (key.IndexOf("Lso", StringComparison.OrdinalIgnoreCase) >= 0) return "Large send offload";
            return null;
        }

        // One try-out: one setting, or a group of settings that change together. Options[i] holds a registry value for each
        // of Props; Options[0] is how it is now, Options[Rec] is GearDeck's usual pick.
        public class TestItem
        {
            public string Name;
            public List<NetProp> Props = new List<NetProp>();
            public List<string[]> Options = new List<string[]>();
            public List<string> Labels = new List<string>();
            public int Rec;
        }

        class Cand { public NetProp Prop; public string Rec; public List<string> Values; }

        static bool SameValues(string[] a, string[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        // What to try on one adapter: every setting GearDeck tunes, its current value first, then GearDeck's pick, then the
        // other choices (at most 3 values each, so the test stays short).
        //  - Buffers: only the current size and the biggest (a quiet ping test can't see the dropped packets small ones cause).
        //  - Speed & Duplex: not tested, kept on Auto (a slower link speed only makes things worse).
        //  - Grouped settings: as now, GearDeck's pick, and the opposite of the pick.
        public static List<TestItem> TestPlan(NetAdapter a, HashSet<string> skip)
        {
            int ok;
            var plan = Plan(a, out ok);
            var cands = new List<Cand>();
            var props = a.Props.Where(p => RuleFor(a, p) != null)
                .OrderBy(p => { int i = Array.FindIndex(TestFirst, k => string.Equals(k, p.Keyword, StringComparison.OrdinalIgnoreCase)); return i < 0 ? 99 : i; })
                .ToList();
            foreach (var p in props)
            {
                if (skip.Contains(p.Keyword) || !SafeKey.IsMatch(p.Keyword) || !SafeValue.IsMatch(p.Reg) || p.Reg.Length == 0) continue;
                if (p.Keyword.IndexOf("SpeedDuplex", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var ch = plan.FirstOrDefault(c => c.Prop == p);
                var cand = new Cand { Prop = p, Rec = ch != null ? ch.ToReg : p.Reg };
                var vals = new List<string> { p.Reg, cand.Rec };
                if (p.Keyword.EndsWith("Buffers", StringComparison.OrdinalIgnoreCase)) { }
                else if (p.ValidReg.Length > 0)
                {
                    var all = p.ValidReg.Where(v => SafeValue.IsMatch(v) && v.Length > 0).ToList();
                    if (all.Count <= 4) vals.AddRange(all);
                    else if (all.Count > 0) { vals.Add(all[0]); vals.Add(all[all.Count - 1]); }
                }
                else if (p.Max > 0)
                {
                    long step = Math.Max(1, p.Step), mid = Math.Max(p.Min, p.Max / 2 / step * step);
                    vals.Add(mid.ToString()); vals.Add(p.Max.ToString());
                }
                cand.Values = vals.Where(v => v.Length > 0 && SafeValue.IsMatch(v)).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
                if (cand.Values.Count > 1) cands.Add(cand);
            }

            var items = new List<TestItem>();
            var done = new HashSet<string>();
            foreach (var c in cands)
            {
                string g = GroupOf(c.Prop.Keyword);
                var members = g == null ? null : cands.Where(x => GroupOf(x.Prop.Keyword) == g).ToList();
                if (members == null || members.Count < 2)
                {
                    var it = new TestItem { Name = c.Prop.Display };
                    it.Props.Add(c.Prop);
                    foreach (var v in c.Values) { it.Options.Add(new[] { v }); it.Labels.Add(Shown(c.Prop, v)); }
                    it.Rec = Math.Max(0, c.Values.FindIndex(v => string.Equals(v, c.Rec, StringComparison.OrdinalIgnoreCase)));
                    items.Add(it);
                    continue;
                }
                if (!done.Add(g)) continue;
                var gi = new TestItem { Name = g + " (" + members.Count + " settings)" };
                gi.Props.AddRange(members.Select(x => x.Prop));
                var now = members.Select(x => x.Prop.Reg).ToArray();
                var pick = members.Select(x => x.Rec).ToArray();
                // the opposite: not GearDeck's pick; off (0) when the pick is on, else not how it is now
                var other = members.Select(x => x.Values.Where(v => !string.Equals(v, x.Rec, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(v => v == "0" ? 0 : 1).ThenBy(v => string.Equals(v, x.Prop.Reg, StringComparison.OrdinalIgnoreCase) ? 1 : 0).FirstOrDefault() ?? x.Rec).ToArray();
                foreach (var opt in new[] { now, pick, other })
                    if (!gi.Options.Any(o => SameValues(o, opt))) gi.Options.Add(opt);
                if (gi.Options.Count < 2) continue;
                gi.Rec = Math.Max(0, gi.Options.FindIndex(o => SameValues(o, pick)));
                for (int i = 0; i < gi.Options.Count; i++)
                {
                    var opt = gi.Options[i];
                    var shown = members.Select((x, k) => Shown(x.Prop, opt[k])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    string name = i == 0 ? (i == gi.Rec ? "As now (GearDeck's pick)" : "As now") : i == gi.Rec ? "GearDeck's pick" : "Opposite";
                    gi.Labels.Add(shown.Count == 1 && shown[0].Length <= 20 ? name + ": " + shown[0] : name);
                }
                items.Add(gi);
            }
            return items;
        }
        public static string Shown(NetProp p, string reg)
        {
            int i = Array.FindIndex(p.ValidReg, v => string.Equals(v, reg, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i < p.ValidDisp.Length ? p.ValidDisp[i] : reg;
        }

        // Starts the admin copy of GearDeck that runs the test (one Windows OK). Returns null when it started.
        // The GearDeck.exe to run as admin: this one, or (when GearDeck is running inside PowerShell because Windows held the
        // new .exe back for a moment) the one in GearDeck's folder, if it was built from this same code. Null when there's none.
        public static string AdminExe()
        {
            try
            {
                string self = Process.GetCurrentProcess().MainModule.FileName;
                if (Path.GetFileName(self).Equals("GearDeck.exe", StringComparison.OrdinalIgnoreCase)) return self;
                string exe = Path.Combine(Store.AppDir, "GearDeck.exe"), stamp = exe + ".hash", code = Path.Combine(Store.AppDir, "GearDeck.cs");
                if (!File.Exists(exe) || !File.Exists(stamp) || !File.Exists(code)) return null;
                // the launcher's stamp: v1|code hash|icon hash (newest icon-*.ico, else app.ico)
                string ico = new DirectoryInfo(Store.AppDir).GetFiles("icon-*.ico").OrderByDescending(f => f.LastWriteTime).Select(f => f.FullName).FirstOrDefault();
                if (ico == null) ico = Path.Combine(Store.AppDir, "app.ico");
                Func<string, string> sha = p => { using (var h = System.Security.Cryptography.SHA256.Create()) return BitConverter.ToString(h.ComputeHash(File.ReadAllBytes(p))).Replace("-", ""); };
                string want = "v1|" + sha(code) + (File.Exists(ico) ? "|" + sha(ico) : "");
                return string.Equals(File.ReadAllText(stamp).Trim(), want, StringComparison.OrdinalIgnoreCase) ? exe : null;
            }
            catch { return null; }
        }

        static string AdminError(System.ComponentModel.Win32Exception ex)
        {
            return ex.NativeErrorCode == 1223 ? "Cancelled. Windows needs your OK to change network settings."
                : "Windows (Smart App Control) is blocking GearDeck.exe right now, so the testing can't run. Try again after reopening GearDeck later.";
        }

        // a: the adapter to test (null = only set); sets: values to set first on any adapter, without testing.
        public static string StartTest(NetAdapter a, List<TestItem> items, List<NetChange> sets, out Process proc, out bool blocked)
        {
            proc = null; blocked = false;
            if (a != null && !SafeName.IsMatch(a.Name)) return "GearDeck can't test \"" + a.Name + "\" (unusual name).";
            var bad = sets.FirstOrDefault(c => !SafeName.IsMatch(c.Adapter.Name) || !SafeKey.IsMatch(c.Prop.Keyword) || !SafeValue.IsMatch(c.ToReg));
            if (bad != null) return "GearDeck can't change \"" + bad.Prop.Keyword + "\" on \"" + bad.Adapter.Name + "\" (unusual name).";
            string self = AdminExe();
            if (self == null) { blocked = true; return "Testing needs GearDeck.exe, which isn't ready after the update yet. Close GearDeck, open it again from its shortcut, then test."; }
            var sb = new StringBuilder();
            if (a != null) sb.Append("A\t" + a.Name + "\n");
            foreach (var c in sets) sb.Append("V\t" + c.Adapter.Name + "\t" + c.Prop.Keyword + "\t" + c.ToReg + "\n");
            if (a != null) foreach (var it in items) sb.Append("C\t" + string.Join(";", it.Props.Select(p => p.Keyword)) + "\t" + it.Rec + "\t" + string.Join("|", it.Options.Select(o => string.Join(";", o))) + "\n");
            try { File.Delete(TestFile); File.Delete(StopFile); } catch { }
            try
            {
                proc = Process.Start(new ProcessStartInfo(self, "--admin-nettest=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString())))
                { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                return null;
            }
            catch (System.ComponentModel.Win32Exception ex) { blocked = ex.NativeErrorCode != 1223; return AdminError(ex); }
        }

        // Runs inside the admin copy: checks the job again, then tries each choice and keeps the fastest.
        public static int RunAdminTest(string b64)
        {
            string adapter = null;
            var items = new List<Tuple<string[], int, List<string[]>>>();   // keywords, GearDeck's pick, the choices
            var sets = new List<string[]>();    // adapter, keyword, value: set without testing
            try
            {
                foreach (var line in Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Split('\n'))
                {
                    if (line.Length == 0) continue;
                    var f = line.Split('\t');
                    if (f[0] == "A" && f.Length == 2 && SafeName.IsMatch(f[1])) adapter = f[1];
                    else if (f[0] == "V" && f.Length == 4 && SafeName.IsMatch(f[1]) && SafeKey.IsMatch(f[2]) && SafeValue.IsMatch(f[3])) sets.Add(new[] { f[1], f[2], f[3] });
                    else if (f[0] == "C" && f.Length == 4)
                    {
                        var keys = f[1].Split(';');
                        var opts = f[3].Split('|').Select(o => o.Split(';')).ToList();
                        int rec;
                        if (keys.Length > 20 || !keys.All(k => SafeKey.IsMatch(k)) || !int.TryParse(f[2], out rec) || opts.Count < 2 || opts.Count > 6 || rec < 0 || rec >= opts.Count
                            || opts.Any(o => o.Length != keys.Length || o.Any(v => v.Length == 0 || !SafeValue.IsMatch(v)))) return 2;
                        items.Add(Tuple.Create(keys, rec, opts));
                    }
                    else return 2;
                }
            }
            catch { return 2; }
            if (items.Count > 0 && adapter == null) return 2;
            if ((items.Count == 0 && sets.Count == 0) || items.Count > 60 || sets.Count > 200) return 2;
            Action<string> say = s => { try { Directory.CreateDirectory(Store.DataDir); File.AppendAllText(TestFile, s + "\n"); } catch { } };
            Func<bool> stopped = () => { try { return File.Exists(StopFile); } catch { return false; } };
            try
            {
                // First the settings a ping test can't judge, all at once (each adapter restarts once).
                if (sets.Count > 0)
                {
                    say("P\t" + sets.Count);
                    var psi = new ProcessStartInfo(Store.PowerShellExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(ScriptFor(sets))))
                    { UseShellExecute = false, CreateNoWindow = true };
                    using (var p = Process.Start(psi)) p.WaitForExit(85000);
                    say("Q\t" + sets.Count);
                }
                if (items.Count == 0) { say("D"); return 0; }
                // Each try starts where the last one ended, so "as it is now" is only measured once, at the very start.
                say("N\t" + (1 + items.Sum(t => t.Item3.Count - 1)));
                int n = 0;
                bool known = false;
                double kS = 0, kGw = 0, kNet = 0; int kLoss = 0;
                for (int gi = 0; gi < items.Count; gi++)
                {
                    var keys = items[gi].Item1; int rec = items[gi].Item2; var opts = items[gi].Item3;
                    int state = 0;
                    var score = new Dictionary<int, double[]>();   // choice -> score, router, internet, loss
                    for (int oi = 0; oi < opts.Count; oi++)
                    {
                        if (stopped()) break;
                        double s, gw, net; int loss;
                        if (oi == 0 && known) { s = kS; gw = kGw; net = kNet; loss = kLoss; }
                        else
                        {
                            say("R\t" + (++n) + "\t" + gi + "\t" + oi);
                            if (oi != state) { SetMany(adapter, keys, opts[oi], opts[state]); state = oi; }
                            s = Measure(adapter, out gw, out net, out loss);
                        }
                        score[oi] = new[] { s, gw, net, loss };
                        say("T\t" + gi + "\t" + oi + "\t" + Fmt(s) + "\t" + Fmt(gw) + "\t" + Fmt(net) + "\t" + loss);
                    }
                    // Keep the fastest; when GearDeck's usual pick is about as fast, keep that (small gaps are just noise).
                    int pick = state;
                    if (score.Count > 0)
                    {
                        var best = score.OrderBy(kv => kv.Value[0]).First();
                        double[] r;
                        pick = score.TryGetValue(rec, out r) && r[0] <= best.Value[0] + Math.Max(0.05, best.Value[0] * 0.10) ? rec : best.Key;
                    }
                    if (pick != state) SetMany(adapter, keys, opts[pick], opts[state]);
                    double[] ks;
                    known = score.TryGetValue(pick, out ks);
                    if (known) { kS = ks[0]; kGw = ks[1]; kNet = ks[2]; kLoss = (int)ks[3]; }
                    say("B\t" + gi + "\t" + pick);
                    if (stopped()) { say("S"); return 0; }
                }
                if (!known) kS = Measure(adapter, out kGw, out kNet, out kLoss);
                say("F\t" + Fmt(kS) + "\t" + Fmt(kGw) + "\t" + Fmt(kNet) + "\t" + kLoss);
                say("D");
                return 0;
            }
            catch (Exception ex) { say("E\t" + ex.Message.Replace('\t', ' ').Replace('\n', ' ')); return 1; }
        }

        static string Fmt(double v) { return v.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture); }

        // Sets the values that differ, then restarts the adapter once so they all take effect now.
        static void SetMany(string adapter, string[] keys, string[] to, string[] from)
        {
            var sb = new StringBuilder("$ErrorActionPreference = 'Continue'\r\n");
            int count = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                if (string.Equals(to[i], from[i], StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append("Set-NetAdapterAdvancedProperty -Name " + Q(adapter) + " -RegistryKeyword " + Q(keys[i]) + " -RegistryValue " + Q(to[i]) + " -NoRestart\r\n");
                count++;
            }
            if (count == 0) return;
            sb.Append("Restart-NetAdapter -Name " + Q(adapter) + " -Confirm:$false\r\nexit 0\r\n");
            var psi = new ProcessStartInfo(Store.PowerShellExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(sb.ToString())))
            { UseShellExecute = false, CreateNoWindow = true };
            using (var p = Process.Start(psi)) p.WaitForExit(60000);
        }

        // Waits for the link to come back, then pings the router and the internet. Lower score = faster.
        static double Measure(string adapter, out double gwMs, out double netMs, out int lossPct)
        {
            gwMs = netMs = -1; lossPct = 100;
            System.Net.IPAddress gw = null;
            var until = DateTime.Now.AddSeconds(30);
            using (var ping = new System.Net.NetworkInformation.Ping())
            {
                bool up = false;
                while (DateTime.Now < until)
                {
                    gw = GatewayOf(adapter);
                    if (gw != null) { try { if (ping.Send(gw, 300).Status == System.Net.NetworkInformation.IPStatus.Success) { up = true; break; } } catch { } }
                    Thread.Sleep(250);
                }
                if (!up) return 999;
                Thread.Sleep(1000);   // let the link settle
                // The adapter's settings only change the first hop, so the score is the router ping. The first replies after
                // a restart are slow while the link settles, so they're skipped; the typical (median) ping of the rest counts.
                // The internet ping is shown, not scored: the route out there moves by several ms on its own.
                var g = Times(ping, gw, 60, 400, 5);
                var t = Times(ping, System.Net.IPAddress.Parse("1.1.1.1"), 10, 1000, 30);
                int lost = 70 - g.Count - t.Count;
                lossPct = lost * 100 / 70;
                if (g.Count < 20) return 999;
                gwMs = Median(g.Skip(10).ToList());
                netMs = t.Count > 0 ? Median(t) : -1;
                return gwMs + (60 - g.Count) * 5;
            }
        }

        static List<double> Times(System.Net.NetworkInformation.Ping ping, System.Net.IPAddress ip, int count, int timeout, int gapMs)
        {
            var list = new List<double>();
            for (int i = 0; i < count; i++)
            {
                var sw = Stopwatch.StartNew();
                try { if (ping.Send(ip, timeout).Status == System.Net.NetworkInformation.IPStatus.Success) list.Add(sw.Elapsed.TotalMilliseconds); } catch { }
                Thread.Sleep(gapMs);
            }
            return list;
        }

        static double Median(List<double> v) { var s = v.OrderBy(x => x).ToList(); return s[s.Count / 2]; }

        static System.Net.IPAddress GatewayOf(string adapter)
        {
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (!string.Equals(ni.Name, adapter, StringComparison.OrdinalIgnoreCase) || ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (var g in ni.GetIPProperties().GatewayAddresses)
                        if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)) return g.Address;
                }
            }
            catch { }
            return null;
        }
    }

    // Razer mice, wired or wireless: the 90-byte command reports Razer Synapse uses (as documented by OpenRazer).
    // Works on any Razer mouse that answers them; the model list only adds its top DPI.
    class RazerMouse : IMouseCtl, IDisposable
    {
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);

        // Every Razer mouse by product id: top DPI and name. From OpenRazer's device list
        // (github.com/openrazer/openrazer, daemon/openrazer_daemon/hardware/mouse.py), 120 models.
        // A mouse that isn't listed still works, with a top of 30000 DPI (it refuses what it can't do).
        class Model { public int Dpi; public string Name; public Model(int dpi, string name) { Dpi = dpi; Name = name; } }
        // Used to tell a Razer mouse's keyboard part (for its macro buttons) from a real keyboard.
        public static bool IsModel(string pid) { return pid != null && Models.ContainsKey(pid.ToLowerInvariant()); }
        static readonly Dictionary<string, Model> Models = new Dictionary<string, Model>
        {
            { "008a", new Model(8500, "Viper Mini") },
            { "0070", new Model(16000, "Lancehead Wireless") },
            { "006f", new Model(16000, "Lancehead Wireless") },
            { "0059", new Model(16000, "Lancehead") },
            { "005a", new Model(16000, "Lancehead Wireless") },
            { "0071", new Model(6400, "DeathAdder Essential White Edition") },
            { "006a", new Model(7200, "Abyssus Elite D.Va Edition") },
            { "006b", new Model(7200, "Abyssus Essential") },
            { "0060", new Model(16000, "Lancehead Tournament Edition") },
            { "0045", new Model(16000, "Mamba Chroma Wireless") },
            { "0044", new Model(16000, "Mamba Chroma") },
            { "0046", new Model(16000, "Mamba Tournament Edition") },
            { "002f", new Model(6400, "Imperator") },
            { "0032", new Model(8200, "Ouroboros") },
            { "0039", new Model(6400, "Orochi 2013") },
            { "0048", new Model(8200, "Orochi") },
            { "0043", new Model(10000, "DeathAdder Chroma") },
            { "004f", new Model(2000, "DeathAdder 2000") },
            { "005f", new Model(2000, "DeathAdder 2000") },
            { "0037", new Model(6400, "DeathAdder 2013") },
            { "0050", new Model(16000, "Naga Hex V2") },
            { "0015", new Model(5600, "Naga") },
            { "002e", new Model(5600, "Naga 2012") },
            { "0053", new Model(16000, "Naga Chroma") },
            { "0067", new Model(16000, "Naga Trinity") },
            { "0041", new Model(5600, "Naga Hex") },
            { "0036", new Model(5600, "Naga Hex Red") },
            { "0034", new Model(8200, "Taipan") },
            { "005c", new Model(16000, "DeathAdder Elite") },
            { "004c", new Model(16000, "Diamondback Chroma") },
            { "0016", new Model(3500, "DeathAdder 3.5G") },
            { "0029", new Model(3500, "DeathAdder 3.5G Black") },
            { "0025", new Model(6400, "Mamba 2012 Wireless") },
            { "0024", new Model(6400, "Mamba 2012") },
            { "0073", new Model(16000, "Mamba Wireless") },
            { "0072", new Model(16000, "Mamba Wireless") },
            { "0040", new Model(8200, "Naga 2014") },
            { "0013", new Model(4000, "Orochi 2011") },
            { "005b", new Model(5000, "Abyssus V2") },
            { "0020", new Model(1800, "Abyssus 1800") },
            { "005e", new Model(2000, "Abyssus 2000") },
            { "0054", new Model(3500, "DeathAdder 3500") },
            { "007a", new Model(20000, "Viper Ultimate") },
            { "007b", new Model(20000, "Viper Ultimate Wireless") },
            { "0078", new Model(16000, "Viper") },
            { "006e", new Model(6400, "DeathAdder Essential") },
            { "0098", new Model(6400, "DeathAdder Essential 2021") },
            { "006c", new Model(16000, "Mamba Elite") },
            { "008d", new Model(20000, "Naga Left-Handed 2020") },
            { "008f", new Model(20000, "Naga Pro") },
            { "0090", new Model(20000, "Naga Pro Wireless") },
            { "00a7", new Model(30000, "Naga V2 Pro") },
            { "00a8", new Model(30000, "Naga V2 Pro Wireless") },
            { "0038", new Model(1800, "DeathAdder 1800") },
            { "0064", new Model(16000, "Basilisk") },
            { "0065", new Model(6400, "Basilisk Essential") },
            { "0086", new Model(20000, "Basilisk Ultimate") },
            { "0088", new Model(20000, "Basilisk Ultimate Wireless") },
            { "0085", new Model(20000, "Basilisk V2") },
            { "0099", new Model(26000, "Basilisk V3") },
            { "0084", new Model(20000, "DeathAdder V2") },
            { "007c", new Model(20000, "DeathAdder V2 Pro") },
            { "007d", new Model(20000, "DeathAdder V2 Pro Wireless") },
            { "0062", new Model(7200, "Atheris") },
            { "0083", new Model(16000, "Basilisk X HyperSpeed") },
            { "0094", new Model(18000, "Orochi V2") },
            { "0095", new Model(18000, "Orochi V2 Bluetooth") },
            { "00e0", new Model(18000, "Orochi V2 (2026)") },
            { "0096", new Model(18000, "Naga X") },
            { "008c", new Model(8500, "DeathAdder V2 Mini") },
            { "0091", new Model(20000, "Viper 8KHz") },
            { "009e", new Model(30000, "Viper Mini Signature Edition") },
            { "009f", new Model(30000, "Viper Mini Signature Edition Wireless") },
            { "003e", new Model(8200, "Naga Epic Chroma") },
            { "003f", new Model(8200, "Naga Epic Chroma Wireless") },
            { "0077", new Model(16000, "Pro Click Wireless") },
            { "0080", new Model(16000, "Pro Click") },
            { "009c", new Model(14000, "DeathAdder V2 X HyperSpeed") },
            { "001f", new Model(5600, "Naga Epic") },
            { "00a5", new Model(30000, "Viper V2 Pro") },
            { "00a6", new Model(30000, "Viper V2 Pro Wireless") },
            { "00af", new Model(30000, "Cobra Pro") },
            { "00b0", new Model(30000, "Cobra Pro Wireless") },
            { "00da", new Model(26000, "Cobra HyperSpeed") },
            { "00db", new Model(26000, "Cobra HyperSpeed Wireless") },
            { "00b2", new Model(30000, "DeathAdder V3") },
            { "00b6", new Model(35000, "DeathAdder V3 Pro") },
            { "00b7", new Model(35000, "DeathAdder V3 Pro Wireless") },
            { "00c2", new Model(35000, "DeathAdder V3 Pro") },
            { "00c3", new Model(35000, "DeathAdder V3 Pro Wireless") },
            { "00aa", new Model(30000, "Basilisk V3 Pro") },
            { "00ab", new Model(30000, "Basilisk V3 Pro Wireless") },
            { "00cc", new Model(35000, "Basilisk V3 Pro 35K") },
            { "00cd", new Model(35000, "Basilisk V3 Pro 35K Wireless") },
            { "00d6", new Model(35000, "Basilisk V3 Pro 35K Phantom Green") },
            { "00d7", new Model(35000, "Basilisk V3 Pro 35K Phantom Green Wireless") },
            { "00cb", new Model(35000, "Basilisk V3 35K") },
            { "00b3", new Model(30000, "HyperPolling Wireless Dongle") },
            { "009a", new Model(12000, "Pro Click Mini") },
            { "00a1", new Model(8500, "DeathAdder V2 Lite") },
            { "00a3", new Model(8500, "Cobra") },
            { "00b4", new Model(30000, "Naga V2 HyperSpeed") },
            { "00b8", new Model(30000, "Viper V3 HyperSpeed") },
            { "00b9", new Model(18000, "Basilisk V3 X HyperSpeed") },
            { "00d3", new Model(18000, "Basilisk Mobile") },
            { "00d4", new Model(18000, "Basilisk Mobile Wireless") },
            { "00be", new Model(45000, "DeathAdder V4 Pro") },
            { "00bf", new Model(45000, "DeathAdder V4 Pro Wireless") },
            { "00c0", new Model(35000, "Viper V3 Pro") },
            { "00c1", new Model(35000, "Viper V3 Pro Wireless") },
            { "00de", new Model(35000, "Viper V3 Pro SE") },
            { "00df", new Model(35000, "Viper V3 Pro SE Wireless") },
            { "00c4", new Model(26000, "DeathAdder V3 HyperSpeed") },
            { "00c5", new Model(26000, "DeathAdder V3 HyperSpeed Wireless") },
            { "00c7", new Model(30000, "Pro Click V2 Vertical Edition") },
            { "00c8", new Model(30000, "Pro Click V2 Vertical Edition Wireless") },
            { "00d0", new Model(30000, "Pro Click V2") },
            { "00d1", new Model(30000, "Pro Click V2 Wireless") },
            { "00e5", new Model(50000, "Viper V4 Pro") },
            { "00e6", new Model(50000, "Viper V4 Pro Wireless") },
        };
        static readonly int[] FastRates = { 125, 250, 500, 1000, 2000, 4000, 8000 };
        static readonly int[] FastCodes = { 0x40, 0x20, 0x10, 0x08, 0x04, 0x02, 0x01 };

        Microsoft.Win32.SafeHandles.SafeFileHandle h;
        byte tid;
        bool fast;              // HyperPolling style command (up to 8000 Hz)
        string name, pid;
        List<int> rates = new List<int>();
        int dpiMax = 30000;

        public List<int> Rates { get { return rates; } }
        public int DpiMin { get { return 100; } }
        public int DpiMax { get { return dpiMax; } }
        public bool HasDpi { get { return true; } }
        public bool HasOnboardMemory { get { return false; } }
        public bool InOnboardMode { get { return false; } }
        public string Vendor { get { return "1532"; } }
        public void UseOnboardMemory() { }

        public static bool Present() { return Hid.Paths().Any(p => p.ToLowerInvariant().Contains("vid_1532")); }

        // The first Razer mouse that answers (or the one at this device path, when given).
        public static RazerMouse Open(string onlyPath = null)
        {
            foreach (var path in Hid.Paths())
            {
                string l = path.ToLowerInvariant();
                if (!l.Contains("vid_1532")) continue;
                if (onlyPath != null && !SameDevice(l, onlyPath.ToLowerInvariant())) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps) || caps.FeatureReportByteLength < 91) continue; } catch { continue; }
                var handle = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); handle = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }
                if (handle.IsInvalid) { handle.Dispose(); continue; }
                var m = Regex.Match(l, "pid_([0-9a-f]{4})");
                var r = new RazerMouse { h = handle, pid = m.Success ? m.Groups[1].Value : "" };
                // Different Razer models listen on different transaction ids.
                foreach (byte t in new byte[] { 0x1F, 0x3F, 0xFF })
                {
                    r.tid = t;
                    if (r.GetDpi() > 0) { r.Setup(path); return r; }
                }
                r.Dispose();
            }
            return null;
        }

        // Same physical device: compare the vid/pid part of two device paths.
        static bool SameDevice(string a, string b)
        {
            var ma = Regex.Match(a, "vid_[0-9a-f]{4}&pid_[0-9a-f]{4}");
            var mb = Regex.Match(b, "vid_[0-9a-f]{4}&pid_[0-9a-f]{4}");
            return ma.Success && mb.Success && ma.Value == mb.Value;
        }

        void Setup(string path)
        {
            Model model;
            if (Models.TryGetValue(pid, out model)) dpiMax = model.Dpi;
            var r = Ask(0x00, 0xC0, 1, null);
            if (r != null && r[1] == 0x02 && Array.IndexOf(FastCodes, (int)r[10]) >= 0) { fast = true; rates = FastRates.ToList(); }
            else rates = new List<int> { 125, 500, 1000 };
            try
            {
                using (var hh = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    var sb = new StringBuilder(256);
                    if (!hh.IsInvalid && Native.HidD_GetProductString(hh, sb, 512)) name = sb.ToString().Trim();
                }
            }
            catch { }
            // Receivers and docks often call themselves "Receiver" / "Dongle": use the model name instead.
            if (model != null && (string.IsNullOrEmpty(name) || Regex.IsMatch(name, "receiver|dongle|dock", RegexOptions.IgnoreCase)))
                name = "Razer " + model.Name;
        }

        // One 90-byte command; returns the answer when the mouse says "done" (or busy), else null.
        byte[] Ask(byte cls, byte id, byte size, byte[] args)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var b = new byte[91];
                b[2] = tid; b[6] = size; b[7] = cls; b[8] = id;
                if (args != null) Array.Copy(args, 0, b, 9, Math.Min(args.Length, 80));
                byte crc = 0;
                for (int i = 3; i < 89; i++) crc ^= b[i];
                b[89] = crc;
                if (!HidD_SetFeature(h, b, b.Length)) return null;
                // Status: 0 = not looked at yet, 1 = busy, 2 = done, 3 = failed, 4 = no answer (asleep), 5 = not supported.
                for (int wait = 0; wait < 15; wait++)
                {
                    Thread.Sleep(wait == 0 ? 20 : 15);
                    var r = new byte[91];
                    if (!HidD_GetFeature(h, r, r.Length)) return null;
                    if (r[7] != cls || r[8] != id) continue;
                    if (r[1] == 0x02) return r;
                    if (r[1] == 0x00 || r[1] == 0x01) continue;
                    if (r[1] == 0x04) break;           // wireless mouse didn't answer: send again
                    return null;
                }
            }
            return null;
        }

        public int SnapDpi(int dpi) { return Math.Max(DpiMin, Math.Min(DpiMax, dpi)); }   // any value, like Synapse

        public int GetDpi()
        {
            var r = Ask(0x04, 0x85, 7, new byte[] { 0x01 });
            if (r == null) return 0;
            return (r[10] << 8) | r[11];
        }

        public void SetDpi(int dpi)
        {
            dpi = SnapDpi(dpi);
            byte hi = (byte)(dpi >> 8), lo = (byte)(dpi & 0xFF);
            if (Ask(0x04, 0x05, 7, new byte[] { 0x01, hi, lo, hi, lo, 0, 0 }) == null)
                throw new TimeoutException("The mouse didn't take it. If Razer Synapse is open, close it and try again.");
        }

        public int GetRate()
        {
            if (fast)
            {
                var r = Ask(0x00, 0xC0, 1, null);
                int i = r == null ? -1 : Array.IndexOf(FastCodes, (int)r[10]);
                return i < 0 ? 0 : FastRates[i];
            }
            var o = Ask(0x00, 0x85, 1, null);
            if (o == null) return 0;
            return o[9] == 1 ? 1000 : o[9] == 2 ? 500 : o[9] == 8 ? 125 : 0;
        }

        public void SetRate(int hz)
        {
            if (!rates.Contains(hz)) throw new ArgumentException("This mouse doesn't do " + hz + " Hz.");
            bool ok;
            if (fast)
            {
                byte code = (byte)FastCodes[Array.IndexOf(FastRates, hz)];
                // Wireless ones keep the rate in the receiver (0) and the mouse (1): set both.
                ok = Ask(0x00, 0x40, 2, new byte[] { 0x00, code }) != null;
                Ask(0x00, 0x40, 2, new byte[] { 0x01, code });
            }
            else ok = Ask(0x00, 0x05, 1, new byte[] { (byte)(hz == 1000 ? 1 : hz == 500 ? 2 : 8) }) != null;
            if (!ok) throw new TimeoutException("The mouse didn't take it. If Razer Synapse is open, close it and try again.");
        }

        public override string ToString() { return string.IsNullOrEmpty(name) ? "Razer mouse" : (name.StartsWith("Razer", StringComparison.OrdinalIgnoreCase) ? name : "Razer " + name); }
        public void Dispose() { if (h != null) h.Dispose(); }
    }

    // GravaStar magnetic keyboards (Mercury V60 / V75 / V75 Pro / V75 Lite and the rest of the HE range).
    // Two ways in, both from GravaStar's own web software:
    //  - the 0xFFA0 channel: [0x5C, length, 0, checksum, data...] padded to 64 bytes (V75 family)
    //  - the 0xFFB0 "v2" channel: [category, command, args...] in 64 bytes, answers echo the first bytes (V60 Pro and newer)
    class GravaKeyboard : IDisposable
    {
        public static readonly int[] Rates = { 8000, 4000, 2000, 1000, 500, 250, 125 };   // the keyboard's own numbering: 0..6 (both channels)
        // Product ids GravaStar's web software lists for its magnetic keyboards (the four first ones were found here before).
        static readonly int[] HePids = { 11272, 11273, 11282, 11275, 11276, 11288, 11289, 11296, 11297, 11290, 11291, 11292, 11293,
                                         11274, 11278, 11277, 4896, 11283, 11284, 11305, 11306, 11300, 11298 };
        internal static readonly string[] Ids = new[] { "vid_1ca2&pid_2201", "vid_1ca5&pid_2201", "vid_1ca5&pid_2202", "vid_31e3&pid_1320" }
            .Concat(new[] { "1ca2", "1ca5", "1ca6", "31e3" }.SelectMany(v => HePids.Select(p => "vid_" + v + "&pid_" + p.ToString("x4"))))
            .Distinct().ToArray();
        const byte RateCommand = 80;

        FileStream fs;
        int inLen, outLen;
        IAsyncResult pending;
        byte[] pendingBuf;
        bool v2;                 // talks on the 0xFFB0 channel
        int[,] v2Keys;           // v2: key codes by [row, col], read once

        public bool IsV2 { get { return v2; } }

        public static GravaKeyboard Open()
        {
            GravaKeyboard later = null;      // a v2 channel, used only when there is no 0xFFA0 one
            foreach (var path in Hid.Paths())
            {
                string p = path.ToLowerInvariant();
                if (!Ids.Any(id => p.Contains(id))) continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                bool old = caps.UsagePage == 0xFFA0 && caps.Usage == 1 && caps.OutputReportByteLength >= 33;
                bool two = caps.UsagePage == 0xFFB0 && caps.Usage == 1 && caps.OutputReportByteLength >= 33 && caps.InputReportByteLength >= 33;
                if (!old && (!two || later != null)) continue;
                var h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                var k = new GravaKeyboard { fs = new FileStream(h, FileAccess.ReadWrite, 1, true), inLen = caps.InputReportByteLength, outLen = caps.OutputReportByteLength, v2 = two && !old };
                if (old) { if (later != null) later.Dispose(); return k; }
                // Only keep a v2 channel that answers the "which protocol" question.
                byte[] r = null;
                try { r = k.Ask(new byte[] { 1, 1 }, 2, 600); } catch { }
                if (r != null) later = k; else k.Dispose();
            }
            return later;
        }

        // ---- v2 channel: one request, the answer whose first `match` bytes repeat it (64 bytes, without the report id).
        byte[] Ask(byte[] req, int match, int timeoutMs = 600)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                while (ReadOne(0) != null) { }
                var msg = new byte[outLen];
                Array.Copy(req, 0, msg, 1, Math.Min(req.Length, outLen - 1));
                var w = fs.BeginWrite(msg, 0, msg.Length, null, null);
                if (!w.AsyncWaitHandle.WaitOne(1000)) throw new TimeoutException("The keyboard did not accept the message.");
                fs.EndWrite(w);
                int deadline = Environment.TickCount + timeoutMs;
                while (true)
                {
                    int left = deadline - Environment.TickCount;
                    if (left <= 0) break;
                    var r = ReadOne(left);
                    if (r == null) break;
                    if (r.Length < 1 + Math.Max(match, 27)) continue;
                    bool same = true;
                    for (int i = 0; i < match && i < req.Length; i++) if (r[1 + i] != req[i]) { same = false; break; }
                    if (same) { var d = new byte[r.Length - 1]; Array.Copy(r, 1, d, 0, d.Length); return d; }
                }
            }
            return null;
        }

        static int U16(byte[] d, int i) { return d[i + 1] << 8 | d[i]; }

        // v2: where a key code sits, as (row, col); false when it isn't on the keyboard.
        bool V2Find(int key, out int row, out int col)
        {
            row = col = -1;
            if (v2Keys == null) v2Keys = KeyMatrix();
            if (v2Keys == null) return false;
            for (int r = 0; r < 6; r++)
                for (int c = 0; c < 21; c++)
                    if (v2Keys[r, c] == key) { row = r; col = c; return true; }
            return false;
        }

        // Layout slots for per-key values (GravaStar numbering)
        public const byte SlotActuation = 4, SlotMode = 8, SlotRtPress = 20, SlotRtRelease = 21;
        public const int ModeSingle = 1, ModeRapid = 2;   // 0 = global

        byte[] Packet(byte type, byte[] data)
        {
            var msg = new byte[outLen];          // msg[0] = report id 0
            int len = data.Length;
            int sum = 53 + 92 + len + type + (len > 0 && len <= 252 ? data[len - 1] : 0);
            msg[1] = 92; msg[2] = (byte)len; msg[3] = type; msg[4] = (byte)(sum & 255);
            Array.Copy(data, 0, msg, 5, Math.Min(len, outLen - 5));
            return msg;
        }

        void Write(byte type, byte[] data)
        {
            var msg = Packet(type, data);
            var w = fs.BeginWrite(msg, 0, msg.Length, null, null);
            if (!w.AsyncWaitHandle.WaitOne(1000)) throw new TimeoutException("The keyboard did not accept the message.");
            fs.EndWrite(w);
        }

        byte[] ReadOne(int timeoutMs)
        {
            if (pending == null)
            {
                pendingBuf = new byte[inLen];
                pending = fs.BeginRead(pendingBuf, 0, pendingBuf.Length, null, null);
            }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, timeoutMs))) return null;
            int n;
            try { n = fs.EndRead(pending); }
            finally { pending = null; }
            return n > 0 ? (byte[])pendingBuf.Clone() : null;
        }

        // Sends a command and returns the answer without its 4-byte header (or null).
        // Some answers span several reports; those are joined together.
        public byte[] Exchange(byte type, byte[] data, int reports = 1, int timeoutMs = 800)
        {
            while (ReadOne(0) != null) { }       // drop anything old
            Write(type, data);
            int deadline = Environment.TickCount + timeoutMs;
            var all = new List<byte>();
            int got = 0;
            while (got < reports)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                var r = ReadOne(left);
                if (r == null) return null;
                if (got == 0)
                {
                    if (r.Length < 6 || r[1] != 92 || r[3] != (byte)(type | 0x80)) continue;
                    if (r[3] == 0xFF) return null;
                }
                for (int i = 1; i < r.Length; i++) all.Add(r[i]);
                got++;
            }
            return all.Skip(4).ToArray();
        }

        // ---- polling rate
        public int GetRate()
        {
            if (v2)
            {
                var d = Ask(new byte[] { 2, 5, 1 }, 2);
                return d != null && d[3] < Rates.Length ? Rates[d[3]] : 0;
            }
            var p = Exchange(0, new byte[] { RateCommand, 255, 255 });
            if (p != null && p.Length > 2 && p[1] == RateCommand && p[2] < Rates.Length) return Rates[p[2]];
            return 0;
        }

        // Changes the polling rate. The keyboard restarts itself afterwards.
        public void SetRate(int hz)
        {
            int idx = Array.IndexOf(Rates, hz);
            if (idx < 0) throw new ArgumentException("Unsupported rate");
            if (v2)
            {
                // It may restart before it answers, so no answer is fine here.
                try { Ask(new byte[] { 2, 5, 2, (byte)idx }, 2, 800); } catch (IOException) { }
                return;
            }
            Write(0, new byte[] { RateCommand, (byte)idx, 255, 255 });
            ReadOne(300);
        }

        // ---- key response, by key code (the same on both channels for the pages that use it)
        // rapid: rapid trigger on; act: actuation point; rtp / rtr: rapid trigger press / release distance. All in micrometres.
        public bool ReadKeyResponse(int key, out bool rapid, out int act, out int rtp, out int rtr)
        {
            rapid = false; act = rtp = rtr = -1;
            if (!v2)
            {
                int mode = GetKeyValue(key, SlotMode);
                act = GetKeyValue(key, SlotActuation);
                rtp = GetKeyValue(key, SlotRtPress);
                rtr = GetKeyValue(key, SlotRtRelease);
                rapid = mode >= 0 && (mode >> 4 & 15) == ModeRapid;
                return mode >= 0 && act >= 0;
            }
            int row, col;
            if (!V2Find(key, out row, out col)) return false;
            var d = Ask(new byte[] { 4, 1, (byte)row, (byte)col }, 4);
            if (d == null) return false;
            rapid = d[4] == 1;
            act = rapid && U16(d, 9) > 0 ? U16(d, 9) : U16(d, 5);
            rtp = U16(d, 11); rtr = U16(d, 13);
            return true;
        }

        public bool WriteKeyResponse(int key, bool rapid, int act, int rtp, int rtr)
        {
            if (!v2)
            {
                int mode = GetKeyValue(key, SlotMode);
                if (mode < 0) return false;
                int newMode = ((rapid ? ModeRapid : ModeSingle) << 4) | (mode & 15);
                bool ok = SetKeyValue(key, SlotMode, newMode) && SetKeyValue(key, SlotActuation, act);
                if (ok && rapid) ok = SetKeyValue(key, SlotRtPress, rtp) && SetKeyValue(key, SlotRtRelease, rtr);
                return ok;
            }
            int row, col;
            if (!V2Find(key, out row, out col)) return false;
            var d = Ask(new byte[] { 4, 1, (byte)row, (byte)col }, 4);
            if (d == null) return false;
            // Keep everything the keyboard sent (dead zones, switch details) and change only these fields.
            var w = new byte[27];
            Array.Copy(d, 0, w, 0, 27);
            w[0] = 4; w[1] = 2; w[2] = (byte)row; w[3] = (byte)col;
            w[4] = (byte)(rapid ? 1 : 0);
            w[5] = (byte)(act & 255); w[6] = (byte)(act >> 8);
            if (rapid)
            {
                w[9] = (byte)(act & 255); w[10] = (byte)(act >> 8);
                w[11] = (byte)(rtp & 255); w[12] = (byte)(rtp >> 8);
                w[13] = (byte)(rtr & 255); w[14] = (byte)(rtr >> 8);
            }
            if (Ask(w, 4) == null) return false;
            var back = Ask(new byte[] { 4, 1, (byte)row, (byte)col }, 4);
            return back != null && back[4] == w[4] && U16(back, 5) == act && (!rapid || (U16(back, 11) == rtp && U16(back, 13) == rtr));
        }

        // ---- key travel
        // Smallest step and the actuation range, in micrometres (1000 = 1 mm).
        public bool GetTravelRange(out int stepUm, out int minUm, out int maxUm)
        {
            stepUm = 100; minUm = 100; maxUm = 4000;
            if (v2)
            {
                var g = Ask(new byte[] { 2, 12, 0 }, 2);
                if (g != null && g[3] > 0) { stepUm = g[3]; minUm = Math.Max((int)g[3], 100); }
                // GravaStar's UFO switch (id 13232) goes 3.5 mm, the others 3.4 mm; the W key tells which this one has.
                int row, col;
                maxUm = 3400;
                if (V2Find(26, out row, out col))
                {
                    var d = Ask(new byte[] { 4, 1, (byte)row, (byte)col }, 4);
                    if (d != null && U16(d, 21) == 13232) maxUm = 3500;
                }
                return g != null;
            }
            var p = Exchange(0, new byte[] { 37, 255, 255 });
            if (p == null || p.Length < 7 || p[1] != 37) return false;
            stepUm = Math.Max(1, (int)p[2]);
            minUm = p[4] << 8 | p[3];
            maxUm = p[6] << 8 | p[5];
            return maxUm > minUm;
        }

        // Key codes of every key, by position: [row, col], 0 = no key.
        public int[,] KeyMatrix()
        {
            var m = new int[6, 21];
            if (v2)
            {
                if (v2Keys != null) return (int[,])v2Keys.Clone();
                // Base layer, one row at a time: 21 codes from byte 4. 0x00xx = the key's usage code, 0xF101 = Fn.
                for (int r = 0; r < 6; r++)
                {
                    var d = Ask(new byte[] { 3, 1, 0, (byte)r }, 4);
                    if (d == null) return null;
                    for (int c = 0; c < 21; c++)
                    {
                        int code = U16(d, 4 + 2 * c);
                        m[r, c] = code == 0xF101 ? 1 : (code >> 8) == 0 && code > 3 ? code : 0;
                    }
                }
                v2Keys = (int[,])m.Clone();
                return m;
            }
            for (int pair = 0; pair < 3; pair++)
            {
                var p = Exchange(43, new byte[] { 0, (byte)(pair * 2), (byte)(pair * 2 + 1) });
                if (p == null || p.Length < 45) return null;
                int r1 = p[1], r2 = p[23];
                for (int c = 0; c < 21; c++)
                {
                    if (r1 < 6) m[r1, c] = p[2 + c];
                    if (r2 < 6) m[r2, c] = p[24 + c];
                }
            }
            return m;
        }

        public int GetKeyValue(int key, byte slot)
        {
            var p = Exchange(35, new byte[] { 0, (byte)key, slot, 0, 0 });
            if (p == null || p.Length < 5 || p[1] != key || p[2] != slot) return -1;
            return p[4] << 8 | p[3];
        }

        public bool SetKeyValue(int key, byte slot, int value)
        {
            var p = Exchange(35, new byte[] { 1, (byte)key, slot, (byte)(value & 255), (byte)(value >> 8 & 255) });
            return p != null && p.Length >= 5 && p[1] == key && p[2] == slot;
        }

        // Live key depth in micrometres, by position [row, col].
        public int[,] Travels()
        {
            var m = new int[6, 21];
            if (v2)
            {
                for (int r = 0; r < 6; r++)
                {
                    var d = Ask(new byte[] { 4, 3, 1, (byte)r }, 4, 300);
                    if (d == null) return null;
                    for (int c = 0; c < 21; c++) m[r, c] = U16(d, 4 + 2 * c);
                }
                return m;
            }
            for (int part = 1; part <= 2; part++)
            {
                var p = Exchange(18, new byte[] { 2, (byte)part, 255, 255 }, 3, 500);
                if (p == null || p.Length < 2 + 126 || p[1] != 2) return null;
                for (int r = 0; r < 3; r++)
                    for (int c = 0; c < 21; c++)
                    {
                        int o = 2 + 2 * r * 21 + 2 * c;
                        m[(part - 1) * 3 + r, c] = p[o + 1] << 8 | p[o];
                    }
            }
            return m;
        }

        // ---- lighting (key backlight = region 0)
        // Layout: [0]=read/write, [1]=region, [2..37]=9 colors as B,G,R,255, [38]=selected color,
        // [39]=flags (1 on, 2 direction), [40]=brightness 0-4, [41]=effect 0-15, [42]=speed 0-4, [43]=sleep
        // v2 keyboards keep 8 colors and 0-100 brightness / speed: they are shown in the same layout
        // (the 9th color is unused, brightness and speed in steps of 25).
        public byte[] GetLighting()
        {
            if (v2)
            {
                var b = Ask(new byte[] { 5, 1, 0, 0 }, 4);
                var c = Ask(new byte[] { 5, 1, 0, 1 }, 4);
                if (b == null || c == null) return null;
                var l = new byte[44];
                for (int i = 0; i < 9; i++)
                {
                    int o = 2 + i * 4;
                    if (i < 8) { l[o] = c[4 + 4 * i]; l[o + 1] = c[5 + 4 * i]; l[o + 2] = c[6 + 4 * i]; }
                    else l[o] = l[o + 1] = l[o + 2] = 255;
                    l[o + 3] = 255;
                }
                l[38] = (byte)Math.Min(7, (int)b[9]);
                l[39] = (byte)((b[4] != 0 ? 1 : 0) | (b[8] != 0 ? 2 : 0));
                l[40] = (byte)Math.Min(4, (b[6] + 12) / 25);
                l[41] = (byte)Math.Min(15, (int)b[5]);
                l[42] = (byte)Math.Min(4, (b[7] + 12) / 25);
                return l;
            }
            var p = Exchange(46, new byte[] { 0, 0 });
            if (p == null || p.Length < 44) return null;
            return p.Take(44).ToArray();
        }

        public bool SetLighting(byte[] light)
        {
            if (v2)
            {
                var pal = new byte[36];
                pal[0] = 5; pal[1] = 2; pal[2] = 0; pal[3] = 1;
                for (int i = 0; i < 8; i++)
                {
                    int o = 2 + i * 4;
                    pal[4 + 4 * i] = light[o]; pal[5 + 4 * i] = light[o + 1]; pal[6 + 4 * i] = light[o + 2]; pal[7 + 4 * i] = 0;
                }
                var eff = new byte[] { 5, 2, 0, 0, (byte)(light[39] & 1), light[41], (byte)(Math.Min(4, (int)light[40]) * 25),
                                       (byte)(Math.Min(4, (int)light[42]) * 25), (byte)((light[39] & 2) != 0 ? 1 : 0), (byte)Math.Min(7, (int)light[38]) };
                return Ask(pal, 4) != null && Ask(eff, 4) != null;
            }
            var d = (byte[])light.Clone();
            d[0] = 1; d[1] = 0;
            var p = Exchange(46, d);
            return p != null;
        }

        public void Dispose() { try { fs.Dispose(); } catch { } }
    }

    class HidppException : Exception
    {
        public readonly int Code;
        public HidppException(int code) : base("The mouse answered with error " + code) { Code = code; }
    }

    // One open connection to a Logitech receiver or wired mouse (the "long message" channel).
    class HidppPort : IDisposable
    {
        FileStream fs;
        int inLen, outLen;
        IAsyncResult pending;
        byte[] pendingBuf;
        public string Path;

        // Vendor and product id from a device path: "vid_046d&pid_c54d" (USB) or "VID&02046d_PID&b023" (Bluetooth).
        public static string Vid(string path)
        {
            var m = Regex.Match(path ?? "", "vid[_&]([0-9a-f]{4,8})", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Substring(m.Groups[1].Value.Length - 4).ToLowerInvariant() : null;
        }
        public static string Pid(string path)
        {
            var m = Regex.Match(path ?? "", "pid[_&]([0-9a-f]{4})", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
        }

        public static List<HidppPort> OpenAll()
        {
            var ports = new List<HidppPort>();
            foreach (var path in Hid.Paths())
            {
                if (Vid(path) != "046d") continue;
                Hid.HIDP_CAPS caps;
                try { if (!Hid.GetCaps(path, out caps)) continue; } catch { continue; }
                // Receivers and cables: page FF00 usage 2. Bluetooth mice: page FF43 usage 0202.
                bool usb = caps.UsagePage == 0xFF00 && caps.Usage == 0x0002;
                bool bt = caps.UsagePage == 0xFF43 && caps.Usage == 0x0202;
                if (!(usb || bt) || caps.OutputReportByteLength != 20) continue;
                var h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero); // read/write, overlapped
                if (h.IsInvalid) { h.Dispose(); continue; }
                ports.Add(new HidppPort { fs = new FileStream(h, FileAccess.ReadWrite, 1, true), inLen = caps.InputReportByteLength, outLen = caps.OutputReportByteLength, Path = path });
            }
            return ports;
        }

        byte[] ReadOne(int timeoutMs)
        {
            if (pending == null)
            {
                pendingBuf = new byte[inLen];
                pending = fs.BeginRead(pendingBuf, 0, pendingBuf.Length, null, null);
            }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, timeoutMs))) return null;
            int n;
            try { n = fs.EndRead(pending); }
            finally { pending = null; }
            return n > 0 ? pendingBuf : null;
        }

        // Sends one request and waits for its answer. Returns null when nothing answers in time.
        public byte[] Request(byte dev, byte feature, int func, byte[] args, int timeoutMs)
        {
            var msg = new byte[outLen];
            msg[0] = 0x11; msg[1] = dev; msg[2] = feature; msg[3] = (byte)((func << 4) | 0x0B);
            if (args != null) Array.Copy(args, 0, msg, 4, Math.Min(args.Length, outLen - 4));
            var w = fs.BeginWrite(msg, 0, msg.Length, null, null);
            if (!w.AsyncWaitHandle.WaitOne(1000)) throw new TimeoutException("The receiver did not accept the message.");
            fs.EndWrite(w);
            int deadline = Environment.TickCount + timeoutMs;
            while (true)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                var r = ReadOne(left);
                if (r == null) return null;
                if (r.Length < 7 || r[0] != 0x11 || r[1] != dev) continue;
                if (r[2] == 0xFF && r[3] == feature && r[4] == msg[3]) throw new HidppException(r[5]);
                if (r[2] == feature && r[3] == msg[3]) return r;
            }
        }

        public void Dispose()
        {
            try { fs.Dispose(); } catch { }
        }
    }

    // A Logitech mouse that lets us read and change its polling rate.
    class LogiMouse : IMouseCtl
    {
        List<int> IMouseCtl.Rates { get { return Rates; } }
        int IMouseCtl.DpiMin { get { return DpiMin; } }
        int IMouseCtl.DpiMax { get { return DpiMax; } }
        public string Vendor { get { return "046d"; } }
        public HidppPort Port;
        public byte Dev;
        public string Name;
        byte featIndex;
        bool extended;          // feature 0x8061 (up to 8000 Hz) instead of 0x8060
        byte onboardIndex;      // feature 0x8100 (onboard memory profiles), 0 if none
        public List<int> Rates = new List<int>();
        public int DeviceType = -1;   // 0 keyboard, 2 numpad, 3 mouse... (-1 = unknown)
        public bool IsKeyboard { get { return DeviceType == 0 || DeviceType == 2; } }

        // 0x8061 keeps a rate per connection: 0 = cable, 1 = wireless (through the receiver).
        byte ConnType { get { return (byte)(Dev == 0xFF ? 0 : 1); } }

        // True when the mouse uses its own saved profile (it then ignores rate changes from software).
        public bool InOnboardMode
        {
            get
            {
                if (onboardIndex == 0) return false;
                var r = Port.Request(Dev, onboardIndex, 2, null, 1000);
                return r != null && r[4] == 1;
            }
        }

        public void UseOnboardMemory()
        {
            if (onboardIndex == 0) return;
            Port.Request(Dev, onboardIndex, 1, new byte[] { 1 }, 1000);
        }

        public bool HasOnboardMemory { get { return onboardIndex != 0; } }

        // ---- DPI (feature 0x2202 "extended adjustable DPI", or older 0x2201)
        byte dpiIndex;
        bool dpiExtended;
        // Allowed DPI values: list of (from, step) segments; DpiMax is the top value.
        readonly List<int[]> dpiSegments = new List<int[]>();
        readonly List<int> dpiValues = new List<int>();   // when the mouse has a fixed list (no steps)
        public int DpiMin = 100, DpiMax = 25600;
        public bool HasDpi { get { return dpiIndex != 0; } }

        void ReadDpiRanges()
        {
            dpiSegments.Clear();
            dpiValues.Clear();
            var bytes = new List<byte>();
            if (!dpiExtended)
            {
                // 0x2201 (MX and office mice, older G mice): one list.
                var r = Port.Request(Dev, dpiIndex, 1, new byte[] { 0 }, 1000);
                if (r != null) for (int i = 5; i < r.Length; i++) bytes.Add(r[i]);
            }
            else for (byte page = 0; page < 8; page++)
            {
                var r = Port.Request(Dev, dpiIndex, 2, new byte[] { 0, 0, page }, 1000);
                if (r == null) break;
                for (int i = 7; i < r.Length; i++) bytes.Add(r[i]);
                bool end = false;
                for (int i = 0; i + 1 < bytes.Count; i += 2) if (bytes[i] == 0 && bytes[i + 1] == 0) { end = true; break; }
                if (end) break;
            }
            var values = new List<int>();
            for (int i = 0; i + 1 < bytes.Count; i += 2)
            {
                int v = (bytes[i] << 8) | bytes[i + 1];
                if (v == 0) break;
                values.Add(v);
            }
            // values look like: 100, step 1, 200, step 2, 500, ... , 44000
            int from = -1;
            bool steps = false;
            foreach (var v in values)
            {
                if ((v >> 13) == 7) { steps = true; if (from > 0) dpiSegments.Add(new[] { from, v & 0x1FFF }); }
                else from = v;
            }
            var plain = values.Where(v => (v >> 13) != 7).ToList();
            if (plain.Count > 0) { DpiMin = plain.Min(); DpiMax = plain.Max(); }
            else { DpiMin = 100; DpiMax = 25600; }
            if (!steps && plain.Count > 1) dpiValues.AddRange(plain.OrderBy(v => v));
            if (dpiSegments.Count == 0) dpiSegments.Add(new[] { DpiMin, 50 });
        }

        // Rounds to a value the sensor accepts.
        public int SnapDpi(int dpi)
        {
            dpi = Math.Max(DpiMin, Math.Min(DpiMax, dpi));
            if (dpiValues.Count > 0) { int want = dpi; return dpiValues.OrderBy(v => Math.Abs(v - want)).First(); }
            int step = 1, from = DpiMin;
            foreach (var s in dpiSegments) if (dpi >= s[0]) { from = s[0]; step = Math.Max(1, s[1]); }
            int snapped = from + (int)Math.Round((dpi - from) / (double)step) * step;
            return Math.Max(DpiMin, Math.Min(DpiMax, snapped));
        }

        public int GetDpi()
        {
            if (dpiIndex == 0) return 0;
            var r = Port.Request(Dev, dpiIndex, dpiExtended ? 5 : 2, new byte[] { 0 }, 1000);
            return r == null ? 0 : (r[5] << 8) | r[6];
        }

        public void SetDpi(int dpi)
        {
            if (dpiIndex == 0) throw new InvalidOperationException("This mouse doesn't let software change its DPI.");
            dpi = SnapDpi(dpi);
            if (InOnboardMode)
            {
                Port.Request(Dev, onboardIndex, 1, new byte[] { 2 }, 1000);
                Thread.Sleep(100);
            }
            byte hi = (byte)(dpi >> 8), lo = (byte)dpi;
            byte[] r;
            if (dpiExtended)
            {
                var cur = Port.Request(Dev, dpiIndex, 5, new byte[] { 0 }, 1000);
                byte lod = cur == null ? (byte)2 : cur[13];
                r = Port.Request(Dev, dpiIndex, 6, new byte[] { 0, hi, lo, hi, lo, lod }, 1500);
            }
            else r = Port.Request(Dev, dpiIndex, 3, new byte[] { 0, hi, lo }, 1500);
            if (r == null) throw new TimeoutException("The mouse didn't answer.");
        }

        static byte FeatureIndex(HidppPort port, byte dev, ushort feature)
        {
            var r = port.Request(dev, 0x00, 0, new[] { (byte)(feature >> 8), (byte)feature }, 1000);
            return r == null ? (byte)0 : r[4];
        }

        static string ReadName(HidppPort port, byte dev)
        {
            try
            {
                byte f = FeatureIndex(port, dev, 0x0005);
                if (f == 0) return null;
                var c = port.Request(dev, f, 0, null, 400);
                if (c == null) return null;
                int len = c[4];
                var sb = new StringBuilder();
                while (sb.Length < len)
                {
                    var part = port.Request(dev, f, 1, new[] { (byte)sb.Length }, 400);
                    if (part == null) break;
                    for (int i = 4; i < part.Length && sb.Length < len; i++) if (part[i] != 0) sb.Append((char)part[i]); else { len = sb.Length; break; }
                }
                return sb.Length > 0 ? sb.ToString() : null;
            }
            catch { return null; }
        }

        // Finds Logitech mice that support changing the polling rate. Slow-ish (asks each slot), so run it off the UI thread.
        public static List<LogiMouse> FindAll(List<HidppPort> ports, StringBuilder log, bool stopAtFirst = false, bool keyboards = false)
        {
            var found = new List<LogiMouse>();
            foreach (var port in ports)
            {
                foreach (byte dev in new byte[] { 1, 2, 3, 4, 5, 6, 0xFF })
                {
                    if (stopAtFirst && found.Count > 0) return found;
                    try
                    {
                        var ping = port.Request(dev, 0x00, 1, new byte[] { 0, 0, 0x5A }, dev == 1 ? 1000 : 400);
                        if (ping == null) continue;
                        if (log != null) log.AppendLine("Device slot " + dev + ": HID++ " + ping[4] + "." + ping[5]);
                        var m = new LogiMouse { Port = port, Dev = dev, Name = ReadName(port, dev) };
                        try
                        {
                            byte nf = FeatureIndex(port, dev, 0x0005);
                            var tr = nf == 0 ? null : port.Request(dev, nf, 2, null, 400);
                            if (tr != null) m.DeviceType = tr[4];
                        }
                        catch { }
                        if (keyboards != m.IsKeyboard) continue;   // the mouse page wants mice, the keyboard page keyboards
                        if (!keyboards && m.DeviceType > 5) continue;   // 3 mouse, 4 trackpad, 5 trackball; not headsets, wheels...
                        m.featIndex = FeatureIndex(port, dev, 0x8061);
                        m.extended = m.featIndex != 0;
                        if (!m.extended) m.featIndex = FeatureIndex(port, dev, 0x8060);
                        if (log != null) log.AppendLine("  name: " + m.Name + ", report-rate feature: " + (m.featIndex == 0 ? "none" : (m.extended ? "0x8061" : "0x8060") + " at index " + m.featIndex));
                        if (m.featIndex == 0 && keyboards) continue;
                        m.onboardIndex = FeatureIndex(port, dev, 0x8100);
                        m.dpiIndex = FeatureIndex(port, dev, 0x2202);
                        m.dpiExtended = m.dpiIndex != 0;
                        if (!m.dpiExtended) m.dpiIndex = FeatureIndex(port, dev, 0x2201);
                        if (log != null) log.AppendLine("  DPI feature: " + (m.dpiIndex == 0 ? "none" : (m.dpiExtended ? "0x2202" : "0x2201")));
                        if (m.dpiIndex != 0) { try { m.ReadDpiRanges(); } catch { } }
                        if (m.featIndex != 0) m.ReadRates(log);
                        if (m.Rates.Count > 0 || m.dpiIndex != 0) found.Add(m);
                    }
                    catch (HidppException ex) { if (log != null) log.AppendLine("Device slot " + dev + ": " + ex.Message); }
                    catch (Exception ex) { if (log != null) log.AppendLine("Device slot " + dev + ": " + ex.Message); }
                }
            }
            return found;
        }

        void ReadRates(StringBuilder log)
        {
            Rates.Clear();
            if (extended)
            {
                var r = Port.Request(Dev, featIndex, 1, new byte[] { ConnType }, 1000);
                if (r == null) return;
                if (log != null) log.AppendLine("  rate list raw: " + BitConverter.ToString(r, 4, 4));
                int mask = (r[4] << 8) | r[5];
                for (int i = 0; i < 7; i++) if ((mask & (1 << i)) != 0) Rates.Add(125 << i);
            }
            else
            {
                var r = Port.Request(Dev, featIndex, 0, null, 1000);
                if (r == null) return;
                if (log != null) log.AppendLine("  rate list raw: " + BitConverter.ToString(r, 4, 4));
                for (int i = 0; i < 8; i++)
                    if ((r[4] & (1 << i)) != 0 && 1000 % (i + 1) == 0) Rates.Add(1000 / (i + 1));
                Rates.Sort();
            }
        }

        // Current polling rate in Hz, or 0 when the mouse doesn't answer.
        public int GetRate()
        {
            if (featIndex == 0) return 0;
            if (extended)
            {
                var r = Port.Request(Dev, featIndex, 2, new byte[] { ConnType }, 1000);
                return r == null || r[4] > 6 ? 0 : 125 << r[4];
            }
            else
            {
                var r = Port.Request(Dev, featIndex, 1, null, 1000);
                return r == null || r[4] == 0 ? 0 : 1000 / r[4];
            }
        }

        public void SetRate(int hz)
        {
            if (!Rates.Contains(hz)) throw new ArgumentException("This mouse doesn't support " + hz + " Hz.");
            byte arg;
            if (extended) { arg = 0; while ((125 << arg) != hz) arg++; }
            else arg = (byte)(1000 / hz);
            // In onboard memory mode the mouse refuses changes: switch it to software (host) mode first.
            if (InOnboardMode)
            {
                Port.Request(Dev, onboardIndex, 1, new byte[] { 2 }, 1000);
                Thread.Sleep(100);
            }
            var r = Port.Request(Dev, featIndex, extended ? 3 : 2, new[] { arg }, 1500);
            if (r == null) throw new TimeoutException("The mouse didn't answer.");
        }

        public override string ToString() { return string.IsNullOrEmpty(Name) ? (IsKeyboard ? "Logitech keyboard" : "Logitech mouse") : "Logitech " + Name; }
    }

    // ------------------------------------------------------------------ Connected mice
    class MouseDevice
    {
        public string Brand, Product, Vid, Pid;

        // Mice and keyboards each also show up as the other kind (a mouse's macro buttons are a "keyboard", a keyboard's
        // media keys can be a "mouse"), so the sidebar picks by what the device really is: its own name first, then its model.
        static readonly Regex MouseWords = new Regex(@"\b(mouse|viper|deathadder|basilisk|naga|cobra|orochi|mamba|lancehead|pro x 2|superlight|g ?pro wireless|aerox|rival|prime|xm\d|op1|model [odi]|dark core|m65|harpe|ironclaw|scimitar|glaive|kone|burst|pulsefire)\b", RegexOptions.IgnoreCase);
        static readonly Regex KeyboardWords = new Regex(@"\b(keyboard|huntsman|blackwidow|ornata|cynosa|deathstalker|keychron|wooting|apex|alloy|k\d{2,3}\b|gravastar|mercury|vulcan|tartarus|g\d{3} ?(tkl|keyboard))", RegexOptions.IgnoreCase);
        static readonly Regex GravaMouseName = new Regex(@"\bmercury ?(m\d|x)\b", RegexOptions.IgnoreCase);
        bool GravaMouseHw { get { return (Vid == "3554" && GravaMouse.IsModel(Pid)) || KcMouse.IsModel(Vid, Pid) || (Product != null && GravaMouseName.IsMatch(Product)); } }
        public bool LooksLikeMouse { get { return GravaMouseHw || (Vid == "1532" && RazerMouse.IsModel(Pid)) || (Product != null && MouseWords.IsMatch(Product) && !KeyboardWords.IsMatch(Product)); } }
        public bool LooksLikeKeyboard { get { return !GravaMouseHw && ((Vid == "1532" && Pid != null && RazerKeyboard.Names.ContainsKey(Pid)) || (Product != null && KeyboardWords.IsMatch(Product))); } }

        static readonly Dictionary<string, string> Vendors = new Dictionary<string, string>
        {
            { "046D", "Logitech" }, { "1532", "Razer" }, { "1B1C", "Corsair" }, { "1038", "SteelSeries" },
            { "0951", "HyperX" }, { "03F0", "HP / HyperX" }, { "1E7D", "ROCCAT / Turtle Beach" }, { "0B05", "ASUS" },
            { "045E", "Microsoft" }, { "3367", "Endgame Gear" }, { "258A", "Glorious / other" }, { "31E3", "Wooting" }, { "3434", "Keychron" },
        };

        // type 0 = mice, 1 = keyboards
        public static List<MouseDevice> Find(uint type = 0)
        {
            var found = new List<MouseDevice>();
            try
            {
                uint count = 0;
                uint itemSize = (uint)Marshal.SizeOf(typeof(Native.RAWINPUTDEVICELIST));
                Native.GetRawInputDeviceList(null, ref count, itemSize);
                if (count == 0) return found;
                var list = new Native.RAWINPUTDEVICELIST[count];
                Native.GetRawInputDeviceList(list, ref count, itemSize);
                foreach (var d in list)
                {
                    if (d.Type != type) continue; // RIM_TYPEMOUSE / RIM_TYPEKEYBOARD
                    uint len = 0;
                    Native.GetRawInputDeviceInfo(d.Device, 0x20000007, null, ref len); // RIDI_DEVICENAME
                    if (len == 0) continue;
                    var sb = new StringBuilder((int)len + 1);
                    Native.GetRawInputDeviceInfo(d.Device, 0x20000007, sb, ref len);
                    var path = sb.ToString();
                    var m = Regex.Match(path, @"VID_([0-9A-Fa-f]{4})");
                    if (!m.Success) continue;
                    var vid = m.Groups[1].Value.ToUpperInvariant();
                    string v;
                    var dev = new MouseDevice { Brand = "Unknown brand", Vid = vid.ToLowerInvariant() };
                    var pm = Regex.Match(path, @"PID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
                    if (pm.Success) dev.Pid = pm.Groups[1].Value.ToLowerInvariant();
                    if (Vendors.TryGetValue(vid, out v)) dev.Brand = v;
                    if ((dev.Vid == "3554" && GravaMouse.IsModel(dev.Pid)) || KcMouse.IsModel(dev.Vid, dev.Pid)) dev.Brand = "GravaStar";
                    dev.Product = ProductName(path);
                    if (!found.Any(x => x.Brand == dev.Brand && x.Product == dev.Product)) found.Add(dev);
                }
            }
            catch { }
            return found;
        }

        public static MouseDevice FromPath(string path)
        {
            var dev = new MouseDevice { Brand = "Unknown brand" };
            var m = Regex.Match(path ?? "", @"VID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
            string v;
            if (m.Success && Vendors.TryGetValue(m.Groups[1].Value.ToUpperInvariant(), out v)) dev.Brand = v;
            var pm = Regex.Match(path ?? "", @"PID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
            if (m.Success && pm.Success && ((m.Groups[1].Value == "3554" && GravaMouse.IsModel(pm.Groups[1].Value)) || KcMouse.IsModel(m.Groups[1].Value, pm.Groups[1].Value))) dev.Brand = "GravaStar";
            dev.Product = ProductName(path);
            return dev;
        }

        // A short name for the sidebar: "Razer Viper V3 Pro", "Logitech mouse"...
        public string Short
        {
            get
            {
                string brand = Brand == "Unknown brand" ? "" : Brand;
                string p = Product;
                if (string.IsNullOrEmpty(p) || p.IndexOf("Receiver", StringComparison.OrdinalIgnoreCase) >= 0 || p.IndexOf("Controller", StringComparison.OrdinalIgnoreCase) >= 0)
                    return brand.Length > 0 ? brand + " mouse" : "Mouse";
                return brand.Length == 0 || p.IndexOf(brand, StringComparison.OrdinalIgnoreCase) >= 0 ? p : brand + " " + p;
            }
        }

        static string ProductName(string path)
        {
            try
            {
                using (var h = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return null;
                    var sb = new StringBuilder(256);
                    if (Native.HidD_GetProductString(h, sb, 512)) return sb.ToString().Trim();
                }
            }
            catch { }
            return null;
        }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Product) ? Brand : Product + "  (" + Brand + ")";
        }
    }

    // ------------------------------------------------------------------ PlayStation controllers
    // DualSense, DualSense Edge and DualShock 4 over USB: lights, rumble, triggers, live input,
    // stick calibration and firmware info. Calibration commands follow the open-source
    // dualshock-tools project (MIT licence, Copyright (c) dualshock-tools contributors).
    class PsPad : IDisposable
    {
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetOutputReport(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);

        public enum Kind { DualSense, Edge, DualShock4 }
        public Kind Model;
        public string Path;
        public bool Usb;
        public bool IsDualSense { get { return Model != Kind.DualShock4; } }
        public string Name { get { return Model == Kind.Edge ? "DualSense Edge" : Model == Kind.DualSense ? "DualSense" : "DualShock 4"; } }

        Microsoft.Win32.SafeHandles.SafeFileHandle hRead, hCmd;
        FileStream fs;
        Hid.HIDP_CAPS caps;
        Thread reader;
        volatile bool stop;
        readonly object gate = new object();
        Pad.State state;
        public volatile bool Alive;
        public volatile int Battery = -1;     // percent, -1 = unknown
        public volatile bool Charging;
        public DateTime LastInput;
        // Extra DualSense buttons: 0x01 PS, 0x02 touchpad, 0x04 mic mute, Edge only: 0x10 left Fn, 0x20 right Fn, 0x40 left back, 0x80 right back
        public volatile int Extra;

        // Live output state (sent together in one report).
        public Color Light = Color.FromArgb(0, 0, 64);
        public bool LightSet;
        public int PlayerLeds = -1, MicLed = -1, Trigger = -1;
        public byte RumbleL, RumbleR;
        bool fadeReleased;

        // Left = strong motor, right = gentle motor, 0..100 %.
        public bool Rumble(int left, int right)
        {
            RumbleL = (byte)(Math.Max(0, Math.Min(100, left)) * 255 / 100);
            RumbleR = (byte)(Math.Max(0, Math.Min(100, right)) * 255 / 100);
            return Send();
        }

        public static string FindPath(out Kind kind)
        {
            kind = Kind.DualSense;
            List<string> paths;
            try { paths = Hid.Paths(); } catch { return null; }
            foreach (var p in paths)
            {
                string lp = p.ToLowerInvariant();
                if (!lp.Contains("vid_054c")) continue;
                Kind k;
                if (lp.Contains("pid_0ce6")) k = Kind.DualSense;
                else if (lp.Contains("pid_0df2")) k = Kind.Edge;
                else if (lp.Contains("pid_05c4") || lp.Contains("pid_09cc")) k = Kind.DualShock4;
                else continue;
                Hid.HIDP_CAPS c;
                try { if (!Hid.GetCaps(p, out c) || c.UsagePage != 1 || (c.Usage != 4 && c.Usage != 5)) continue; } catch { continue; }
                kind = k;
                return p;
            }
            return null;
        }

        public static PsPad Open()
        {
            Kind k;
            string p = FindPath(out k);
            if (p == null) return null;
            var pad = new PsPad { Model = k, Path = p };
            if (!Hid.GetCaps(p, out pad.caps)) return null;
            pad.Usb = pad.caps.InputReportByteLength == 64;
            pad.hCmd = Native.CreateFile(p, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (pad.hCmd.IsInvalid) { pad.hCmd.Dispose(); return null; }
            return pad;
        }

        // Starts reading the controller's input in the background (for the test page and calibration).
        public void StartReading()
        {
            if (reader != null) return;
            hRead = Native.CreateFile(Path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (hRead.IsInvalid) return;
            try { Hid.HidD_SetNumInputBuffers(hRead, 8); } catch { }
            fs = new FileStream(hRead, FileAccess.Read, 1, true);
            Alive = true;
            reader = new Thread(ReadLoop) { IsBackground = true, Name = "PsPad" };
            reader.Start();
        }

        void ReadLoop()
        {
            var buf = new byte[caps.InputReportByteLength];
            uint packet = 0;
            try
            {
                while (!stop)
                {
                    var ar = fs.BeginRead(buf, 0, buf.Length, null, null);
                    while (!ar.AsyncWaitHandle.WaitOne(200)) if (stop) return;
                    int n = fs.EndRead(ar);
                    if (n < 11) continue;
                    var s = Parse(buf, n, ++packet);
                    lock (gate) { state = s; LastInput = DateTime.Now; }
                }
            }
            catch { Alive = false; }
        }

        static short Axis(byte v, bool flip)
        {
            int x = (v - 128) * 258;
            if (flip) x = -x - 1;
            return (short)Math.Max(-32768, Math.Min(32767, x));
        }

        Pad.State Parse(byte[] b, int n, uint packet)
        {
            var s = new Pad.State { Packet = packet };
            int o = Usb ? 1 : 1;   // USB reports start right after the report id
            if (!Usb && b[0] == 0x31) o = 2;   // DualSense over Bluetooth
            if (!Usb && b[0] == 0x11) o = 3;   // DualShock 4 over Bluetooth
            s.Pad.LX = Axis(b[o], false); s.Pad.LY = Axis(b[o + 1], true);
            s.Pad.RX = Axis(b[o + 2], false); s.Pad.RY = Axis(b[o + 3], true);
            int face, shoulder;
            if (IsDualSense) { s.Pad.LT = b[o + 4]; s.Pad.RT = b[o + 5]; face = b[o + 7]; shoulder = b[o + 8]; }
            else { face = b[o + 4]; shoulder = b[o + 5]; s.Pad.LT = b[o + 7]; s.Pad.RT = b[o + 8]; }
            int btn = 0;
            switch (face & 0x0F)
            {
                case 0: btn |= Pad.Up; break;
                case 1: btn |= Pad.Up | Pad.Right; break;
                case 2: btn |= Pad.Right; break;
                case 3: btn |= Pad.Down | Pad.Right; break;
                case 4: btn |= Pad.Down; break;
                case 5: btn |= Pad.Down | Pad.Left; break;
                case 6: btn |= Pad.Left; break;
                case 7: btn |= Pad.Up | Pad.Left; break;
            }
            if ((face & 0x10) != 0) btn |= Pad.X;
            if ((face & 0x20) != 0) btn |= Pad.A;
            if ((face & 0x40) != 0) btn |= Pad.B;
            if ((face & 0x80) != 0) btn |= Pad.Y;
            if ((shoulder & 0x01) != 0) btn |= Pad.LB;
            if ((shoulder & 0x02) != 0) btn |= Pad.RB;
            if ((shoulder & 0x10) != 0) btn |= Pad.Back;
            if ((shoulder & 0x20) != 0) btn |= Pad.Start;
            if ((shoulder & 0x40) != 0) btn |= Pad.LS;
            if ((shoulder & 0x80) != 0) btn |= Pad.RS;
            s.Pad.Buttons = (ushort)btn;
            Extra = IsDualSense && o + 9 < n ? b[o + 9] : 0;

            int at = IsDualSense ? o + 52 : o + 29;
            if (at < n)
            {
                int v = b[at];
                if (IsDualSense) { Battery = Math.Min(100, (v & 0x0F) * 10 + 5); Charging = ((v >> 4) & 0x0F) == 1; }
                else { bool cable = (v & 0x10) != 0; int lvl = v & 0x0F; Battery = Math.Min(100, cable ? lvl * 10 : lvl * 10 + 5); Charging = cable && lvl < 11; }
            }
            return s;
        }

        public Pad.State State { get { lock (gate) return state; } }

        // ---- feature reports
        byte[] Feature(byte id)
        {
            var b = new byte[Math.Max(64, (int)caps.FeatureReportByteLength)];
            b[0] = id;
            return HidD_GetFeature(hCmd, b, caps.FeatureReportByteLength) ? b : null;
        }

        bool SetFeature(byte id, params byte[] data)
        {
            var b = new byte[caps.FeatureReportByteLength];
            b[0] = id;
            Array.Copy(data, 0, b, 1, Math.Min(data.Length, b.Length - 1));
            return HidD_SetFeature(hCmd, b, b.Length);
        }

        static uint U32(byte[] b) { return b == null ? 0 : (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }

        // DualSense: command on 0x82, answer on 0x83.  DualShock 4: command on 0x90, answers on 0x91 and 0x92.
        bool Cal(byte a, byte b, byte c, uint want, uint want2)
        {
            if (IsDualSense)
            {
                if (!SetFeature(0x82, a, b, c)) return false;
                return U32(Feature(0x83)) == want;
            }
            if (!SetFeature(0x90, a, b, c)) return false;
            Thread.Sleep(200);
            uint r1 = U32(Feature(0x91)), r2 = U32(Feature(0x92));
            return r1 == want && r2 == want2;
        }

        public bool CenterBegin() { return IsDualSense ? Cal(1, 1, 1, 0x83010101, 0) : Cal(1, 1, 1, 0x91010101, 0x920101ff); }
        public bool CenterSample() { return IsDualSense ? Cal(3, 1, 1, 0x83010101, 0) : Cal(3, 1, 1, 0x91010101, 0x920101ff); }
        public bool CenterEnd()
        {
            if (Model == Kind.DualShock4) return Cal(2, 1, 1, 0x91010102, 0x92010101);
            if (Model == Kind.DualSense) return Cal(2, 1, 1, 0x83010102, 0);
            if (!SetFeature(0x82, 2, 1, 1)) return false;
            Feature(0x83);
            if (!SetFeature(0x82, 2, 1, 1)) return false;
            uint r = U32(Feature(0x83));
            return r == 0x83010103 || r == 0x83010312;
        }
        public bool RangeBegin() { return IsDualSense ? Cal(1, 1, 2, 0x83010201, 0) : Cal(1, 1, 2, 0x91010201, 0x920102ff); }
        public bool RangeEnd()
        {
            if (Model == Kind.DualShock4) return Cal(2, 1, 2, 0x91010202, 0x92010201);
            if (Model == Kind.DualSense) return Cal(2, 1, 2, 0x83010202, 0);
            if (!SetFeature(0x82, 2, 1, 2)) return false;
            Feature(0x83);
            if (!SetFeature(0x82, 2, 1, 2)) return false;
            uint r = U32(Feature(0x83));
            return r == 0x83010203 || r == 0x83010201 || r == 0x83010202;
        }

        // Stores the new calibration so it stays after the controller is unplugged.
        public bool SaveToController()
        {
            if (IsDualSense)
            {
                if (!SetFeature(0x80, 3, 2, 101, 50, 64, 12)) return false;
                Feature(0x81);
                Thread.Sleep(50);
                if (!SetFeature(0x80, 3, 1)) return false;
                Feature(0x81);
                return true;
            }
            if (!SetFeature(0xa0, 10, 2, 0x3e, 0x71, 0x7f, 0x89)) return false;
            Thread.Sleep(50);
            return SetFeature(0xa0, 10, 1, 0);
        }

        public string FirmwareInfo()
        {
            try
            {
                if (IsDualSense)
                {
                    var b = Feature(0x20);
                    if (b == null || b[0] != 0x20) return null;
                    string date = Encoding.ASCII.GetString(b, 1, 11).Trim('\0', ' ');
                    int upd = b[44] | b[45] << 8;
                    return "firmware " + (upd >> 8).ToString("X2") + "." + (upd & 0xFF).ToString("X2") + " (" + date + ")";
                }
                var d = Feature(0xa3);
                if (d == null || d[0] != 0xa3) return null;
                string k1 = Encoding.ASCII.GetString(d, 1, 15).Trim('\0', ' ');
                return "firmware from " + k1;
            }
            catch { return null; }
        }

        // ---- output: lights, rumble and trigger feel
        static readonly byte[] PlayerBits = { 0x00, 0x04, 0x0A, 0x15, 0x1B, 0x1F };

        static byte[] TriggerEffect(int level)
        {
            var e = new byte[11];
            if (level <= 0) { e[0] = 0x05; return e; }
            int[] force = { 0, 70, 150, 255 };
            e[0] = 0x01; e[1] = 40; e[2] = (byte)force[Math.Min(3, level)];
            return e;
        }

        public bool Send()
        {
            int len = Math.Max(caps.OutputReportByteLength, (ushort)(IsDualSense ? 48 : 32));
            var b = new byte[len];
            if (IsDualSense)
            {
                if (!Usb) return false;
                b[0] = 0x02;
                b[1] = 0x01 | 0x02;                     // rumble
                b[3] = RumbleR; b[4] = RumbleL;
                if (Trigger >= 0)
                {
                    b[1] |= 0x04 | 0x08;
                    Array.Copy(TriggerEffect(Trigger), 0, b, 11, 11);
                    Array.Copy(TriggerEffect(Trigger), 0, b, 22, 11);
                }
                if (MicLed >= 0) { b[2] |= 0x01; b[9] = (byte)MicLed; }
                if (LightSet) { b[2] |= 0x04; b[45] = Light.R; b[46] = Light.G; b[47] = Light.B; }
                if (PlayerLeds >= 0) { b[2] |= 0x10; b[44] = PlayerBits[Math.Min(5, PlayerLeds)]; }
                if (!fadeReleased) { b[39] |= 0x02; b[42] = 0x02; fadeReleased = true; }
            }
            else
            {
                if (!Usb) return false;
                b[0] = 0x05; b[1] = (byte)(LightSet ? 0x03 : 0x01); b[2] = 0x04;
                b[4] = RumbleR; b[5] = RumbleL;
                if (LightSet) { b[6] = Light.R; b[7] = Light.G; b[8] = Light.B; }
            }
            try
            {
                uint written;
                if (WriteFile(hCmd, b, (uint)caps.OutputReportByteLength, out written, IntPtr.Zero)) return true;
            }
            catch { }
            return HidD_SetOutputReport(hCmd, b, caps.OutputReportByteLength);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] buf, uint len, out uint written, IntPtr overlapped);

        public void Dispose()
        {
            stop = true;
            Alive = false;
            try { if (fs != null) fs.Dispose(); } catch { }
            try { if (hCmd != null) hCmd.Dispose(); } catch { }
        }
    }

    // Nintendo Switch Pro Controller and Joy-Cons, with the commands documented by the open-source
    // dekuNukem "Nintendo_Switch_Reverse_Engineering" notes and the Linux hid-nintendo driver.
    // Output 0x01 = [0x01, counter, 8 rumble bytes, sub-command, data...]; 0x10 = rumble only.
    // Input 0x30 = full state; 0x21 = full state plus the answer to a sub-command.
    class SwitchPad : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] buf, uint len, out uint written, IntPtr overlapped);

        internal static readonly Dictionary<string, string> Models = new Dictionary<string, string>
        {
            { "2009", "Switch Pro Controller" }, { "2006", "Joy-Con (L)" }, { "2007", "Joy-Con (R)" }, { "200e", "Joy-Con charging grip" },
        };

        public string Path, Name;
        public bool Usb;
        Microsoft.Win32.SafeHandles.SafeFileHandle hRead, hCmd;
        FileStream fs;
        Hid.HIDP_CAPS caps;
        Thread reader;
        volatile bool stop;
        readonly object gate = new object();
        Pad.State state;
        uint packet;
        int counter;
        public volatile bool Alive;
        public volatile int Battery = -1;
        public volatile bool Charging;
        public DateTime LastInput;
        public int PlayerLights = 1;      // bits 0..3
        public bool HomeLight;

        // Stick calibration (factory values from the controller's memory); defaults until read.
        int[] lc = { 2048, 2048, 1400, 1400, 1400, 1400 };   // x centre, y centre, x below, y below, x above, y above
        int[] rc = { 2048, 2048, 1400, 1400, 1400, 1400 };

        // Last answer to a sub-command.
        byte[] reply;
        readonly AutoResetEvent replied = new AutoResetEvent(false);

        public static string FindPath(out string name)
        {
            name = null;
            List<string> paths;
            try { paths = Hid.Paths(); } catch { return null; }
            foreach (var p in paths)
            {
                string lp = p.ToLowerInvariant();
                if (!lp.Contains("vid_057e&pid_")) continue;
                string pid = lp.Substring(lp.IndexOf("vid_057e&pid_") + 13, 4);
                if (!Models.ContainsKey(pid)) continue;
                Hid.HIDP_CAPS c;
                try { if (!Hid.GetCaps(p, out c) || c.UsagePage != 1 || (c.Usage != 4 && c.Usage != 5)) continue; } catch { continue; }
                name = Models[pid];
                return p;
            }
            return null;
        }

        public static SwitchPad Open()
        {
            string name;
            string p = FindPath(out name);
            if (p == null) return null;
            var pad = new SwitchPad { Path = p, Name = name };
            if (!Hid.GetCaps(p, out pad.caps) || pad.caps.OutputReportByteLength < 49) return null;
            pad.Usb = pad.caps.OutputReportByteLength == 64;
            pad.hCmd = Native.CreateFile(p, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (pad.hCmd.IsInvalid) { pad.hCmd.Dispose(); return null; }
            return pad;
        }

        bool Write(byte[] data)
        {
            var b = new byte[caps.OutputReportByteLength];
            Array.Copy(data, b, Math.Min(data.Length, b.Length));
            uint written;
            try { return WriteFile(hCmd, b, (uint)b.Length, out written, IntPtr.Zero); } catch { return false; }
        }

        // Starts reading, wakes the controller up and puts back the lights.
        public void Start()
        {
            if (reader != null) return;
            hRead = Native.CreateFile(Path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (hRead.IsInvalid) return;
            try { Hid.HidD_SetNumInputBuffers(hRead, 8); } catch { }
            fs = new FileStream(hRead, FileAccess.Read, 1, true);
            Alive = true;
            reader = new Thread(ReadLoop) { IsBackground = true, Name = "SwitchPad" };
            reader.Start();
            if (Usb)
            {
                // Over USB the Pro Controller first needs a handshake, then "USB only" so it keeps talking.
                foreach (byte c in new byte[] { 0x02, 0x03, 0x02, 0x04 }) { Write(new byte[] { 0x80, c }); Thread.Sleep(60); }
            }
            Sub(0x03, new byte[] { 0x30 });          // full input reports
            Sub(0x48, new byte[] { 0x01 });          // vibration on
            ReadCalibration();
            SetLights();
        }

        void ReadLoop()
        {
            var buf = new byte[Math.Max(64, (int)caps.InputReportByteLength)];
            try
            {
                while (!stop)
                {
                    var ar = fs.BeginRead(buf, 0, caps.InputReportByteLength, null, null);
                    while (!ar.AsyncWaitHandle.WaitOne(200)) if (stop) return;
                    int n = fs.EndRead(ar);
                    if (n < 12) continue;
                    if (buf[0] == 0x30 || buf[0] == 0x21)
                    {
                        var s = Parse(buf);
                        lock (gate) { state = s; LastInput = DateTime.Now; }
                        if (buf[0] == 0x21) { lock (gate) reply = (byte[])buf.Clone(); replied.Set(); }
                    }
                }
            }
            catch { Alive = false; }
        }

        // Sends a sub-command and waits for its answer (bytes from the answer's sub-command id on, or null).
        public byte[] Sub(byte id, byte[] data, int timeoutMs = 400)
        {
            var b = new byte[11 + (data == null ? 0 : data.Length)];
            b[0] = 0x01; b[1] = (byte)(counter++ & 0x0F);
            Array.Copy(Neutral, 0, b, 2, 8);
            b[10] = id;
            if (data != null) Array.Copy(data, 0, b, 11, data.Length);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                replied.Reset();
                if (!Write(b)) return null;
                int deadline = Environment.TickCount + timeoutMs;
                while (true)
                {
                    int left = deadline - Environment.TickCount;
                    if (left <= 0 || !replied.WaitOne(left)) break;
                    byte[] r;
                    lock (gate) r = reply;
                    if (r != null && r.Length > 15 && r[14] == id) return r.Skip(14).ToArray();
                }
            }
            return null;
        }

        void ReadCalibration()
        {
            try
            {
                var l = Sub(0x10, new byte[] { 0x3D, 0x60, 0, 0, 9 });
                if (l != null && l.Length >= 15) { var v = Unpack(l, 6); if (v[2] > 0) lc = new[] { v[2], v[3], v[4], v[5], v[0], v[1] }; }
                var r = Sub(0x10, new byte[] { 0x46, 0x60, 0, 0, 9 });
                if (r != null && r.Length >= 15) { var v = Unpack(r, 6); if (v[0] > 0) rc = new[] { v[0], v[1], v[2], v[3], v[4], v[5] }; }
            }
            catch { }
        }

        // Nine bytes of stick calibration -> six 12-bit numbers.
        static int[] Unpack(byte[] d, int o)
        {
            var v = new int[6];
            for (int i = 0; i < 3; i++)
            {
                byte a = d[o + i * 3], b = d[o + i * 3 + 1], c = d[o + i * 3 + 2];
                v[i * 2] = ((b << 8) & 0xF00) | a;
                v[i * 2 + 1] = (c << 4) | (b >> 4);
            }
            if (v.All(x => x == 0xFFF)) return new int[6];   // nothing stored
            return v;
        }

        static short Axis(int raw, int centre, int below, int above)
        {
            double d = raw - centre;
            double x = d >= 0 ? d / Math.Max(1, above) : d / Math.Max(1, below);
            return (short)Math.Max(-32768, Math.Min(32767, x * 32767));
        }

        Pad.State Parse(byte[] b)
        {
            var s = new Pad.State { Packet = ++packet };
            int right = b[3], mid = b[4], left = b[5];
            int lx = b[6] | ((b[7] & 0x0F) << 8), ly = (b[7] >> 4) | (b[8] << 4);
            int rx = b[9] | ((b[10] & 0x0F) << 8), ry = (b[10] >> 4) | (b[11] << 4);
            s.Pad.LX = Axis(lx, lc[0], lc[2], lc[4]); s.Pad.LY = Axis(ly, lc[1], lc[3], lc[5]);
            s.Pad.RX = Axis(rx, rc[0], rc[2], rc[4]); s.Pad.RY = Axis(ry, rc[1], rc[3], rc[5]);
            int btn = 0;
            // Buttons by position, so the picture matches: Nintendo B is the bottom one, A the right one.
            if ((right & 0x04) != 0) btn |= Pad.A;
            if ((right & 0x08) != 0) btn |= Pad.B;
            if ((right & 0x01) != 0) btn |= Pad.X;
            if ((right & 0x02) != 0) btn |= Pad.Y;
            if ((right & 0x40) != 0) btn |= Pad.RB;
            if ((left & 0x40) != 0) btn |= Pad.LB;
            if ((left & 0x01) != 0) btn |= Pad.Down;
            if ((left & 0x02) != 0) btn |= Pad.Up;
            if ((left & 0x04) != 0) btn |= Pad.Right;
            if ((left & 0x08) != 0) btn |= Pad.Left;
            if ((mid & 0x01) != 0) btn |= Pad.Back;
            if ((mid & 0x02) != 0) btn |= Pad.Start;
            if ((mid & 0x04) != 0) btn |= Pad.RS;
            if ((mid & 0x08) != 0) btn |= Pad.LS;
            s.Pad.Buttons = (ushort)btn;
            s.Pad.LT = (byte)((left & 0x80) != 0 ? 255 : 0);
            s.Pad.RT = (byte)((right & 0x80) != 0 ? 255 : 0);
            int lvl = b[2] >> 4;
            Charging = (lvl & 1) != 0;
            Battery = new[] { 0, 10, 30, 60, 100 }[Math.Min(4, lvl >> 1)];
            return s;
        }

        public Pad.State State { get { lock (gate) return state; } }

        // ---- lights
        public bool SetLights()
        {
            bool ok = Sub(0x30, new byte[] { (byte)(PlayerLights & 0x0F) }) != null;
            int br = HomeLight ? 0x0F : 0;
            Sub(0x38, new byte[] { 0x01, (byte)(br << 4), (byte)(br | (br << 4)), 0x11, 0x11 });
            return ok;
        }

        // ---- rumble: left = strong (low tone), right = gentle (high tone), 0..100 %.
        static readonly byte[] Neutral = { 0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40 };

        static int EncodeAmp(double amp)
        {
            if (amp <= 0) return 0;
            amp = Math.Min(1, amp);
            if (amp > 0.23) return (int)Math.Round(Math.Log(amp * 8.7, 2) * 32);
            if (amp > 0.12) return (int)Math.Round(Math.Log(amp * 17, 2) * 16);
            return (int)Math.Round(amp / 0.12 * 16.5);
        }

        // One motor's 4 bytes: 320 Hz high tone at hiAmp, 160 Hz low tone at loAmp.
        static void Encode(byte[] b, int o, double hiAmp, double loAmp)
        {
            const int hf = 0x0100, lf = 0x40;     // 320 Hz and 160 Hz
            int hfAmp = EncodeAmp(hiAmp) * 2;
            int lfAmp = EncodeAmp(loAmp) / 2 + 64;
            b[o] = (byte)(hf & 0xFF);
            b[o + 1] = (byte)(hfAmp + ((hf >> 8) & 0xFF));
            b[o + 2] = (byte)(lf + ((lfAmp >> 8) & 0xFF));
            b[o + 3] = (byte)(lfAmp & 0xFF);
        }

        public bool Rumble(int left, int right)
        {
            double strong = Math.Max(0, Math.Min(100, left)) / 100.0, gentle = Math.Max(0, Math.Min(100, right)) / 100.0;
            var b = new byte[10];
            b[0] = 0x10; b[1] = (byte)(counter++ & 0x0F);
            Encode(b, 2, gentle, strong);
            Encode(b, 6, gentle, strong);
            return Write(b);
        }

        public void Dispose()
        {
            try { if (Alive) Rumble(0, 0); } catch { }
            stop = true;
            Alive = false;
            try { if (Usb && hCmd != null && !hCmd.IsInvalid) Write(new byte[] { 0x80, 0x05 }); } catch { }
            try { if (fs != null) fs.Dispose(); } catch { }
            try { if (hCmd != null) hCmd.Dispose(); } catch { }
        }
    }

    // Polling rate for PlayStation controllers through the hidusbf driver (by SweetLow, signed by Battle Beaver).
    // GearDeck never installs the driver: the user does that with its own Setup.exe. Once the driver is set on
    // the controller ("Filter On Device"), GearDeck changes the rate the same way Setup does:
    //  - bInterval (DWORD) in the controller's driver key: 1 = 8000 Hz, 2 = 4000, 3 = 2000, 4 = 1000 (USB high speed)
    //  - PatchUSBXHCI (DWORD) in Services\hidusbf\Parameters: 1 = up to 1K, 2 = 2K-4K, 3 = 4K-8K
    // then restarts the controller. Writing these needs administrator rights, so Windows asks first.
    static class PsOverclock
    {
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint inst, string id, int flags);

        const string SvcKey = @"SYSTEM\CurrentControlSet\Services\hidusbf";
        public static readonly int[] Rates = { 1000, 2000, 4000, 8000 };

        public class Info
        {
            public bool DriverInstalled, FilterOn;
            public string InstanceId, DriverKey;
            public int Interval = -1, Patch = -1, SetHz;
        }

        public static int IntervalFor(int hz) { return hz >= 8000 ? 1 : hz >= 4000 ? 2 : hz >= 2000 ? 3 : 4; }
        public static int PatchFor(int hz) { return hz >= 4000 ? 3 : hz >= 2000 ? 2 : 1; }
        static int CapOf(int patch) { return patch >= 3 ? 8000 : patch == 2 ? 4000 : patch == 1 ? 1000 : 1000; }
        static int HzOf(int interval) { return interval == 1 ? 8000 : interval == 2 ? 4000 : interval == 3 ? 2000 : 1000; }

        public static Info Read()
        {
            var r = new Info();
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(SvcKey))
                    r.DriverInstalled = k != null && File.Exists(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\hidusbf.sys"));
                using (var usb = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
                {
                    if (usb == null) return r;
                    foreach (var dev in usb.GetSubKeyNames())
                    {
                        string u = dev.ToUpperInvariant();
                        if (!u.StartsWith("VID_054C&PID_") || u.Contains("&MI_")) continue;
                        if (!(u.Contains("PID_0CE6") || u.Contains("PID_0DF2"))) continue;
                        using (var dk = usb.OpenSubKey(dev))
                            foreach (var inst in dk.GetSubKeyNames())
                            {
                                string id = @"USB\" + dev + @"\" + inst;
                                uint h;
                                if (CM_Locate_DevNodeW(out h, id, 0) != 0) continue;   // not plugged in
                                using (var ik = dk.OpenSubKey(inst))
                                {
                                    r.InstanceId = id;
                                    r.DriverKey = ik.GetValue("Driver") as string;
                                    var lf = ik.GetValue("LowerFilters") as string[];
                                    r.FilterOn = lf != null && lf.Any(x => string.Equals(x, "hidusbf", StringComparison.OrdinalIgnoreCase));
                                }
                                break;
                            }
                        if (r.InstanceId != null) break;
                    }
                }
                if (r.DriverKey != null)
                    using (var ck = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + r.DriverKey))
                    {
                        var v = ck == null ? null : ck.GetValue("bInterval");
                        if (v is int) r.Interval = (int)v;
                    }
                using (var pk = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(SvcKey + @"\Parameters"))
                {
                    var v = pk == null ? null : pk.GetValue("PatchUSBXHCI");
                    if (v is int) r.Patch = (int)v;
                }
                if (r.Patch < 0 && r.DriverInstalled)
                {
                    // Not set: the driver file decides (1KHz / 2KHz-4KHz builds).
                    try
                    {
                        string desc = FileVersionInfo.GetVersionInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\hidusbf.sys")).FileDescription ?? "";
                        r.Patch = desc.Contains("4KHz-8KHz") ? 3 : desc.Contains("2KHz-4KHz") ? 2 : desc.Contains("No Patching") ? 0 : 1;
                    }
                    catch { r.Patch = 1; }
                }
                r.SetHz = r.FilterOn && r.Interval > 0 ? Math.Min(HzOf(r.Interval), CapOf(r.Patch)) : 0;
            }
            catch { }
            return r;
        }

        // Sets the rate and restarts the controller. Returns null when done, or what went wrong.
        public static string Apply(int hz)
        {
            var r = Read();
            if (!r.DriverInstalled) return "The overclock driver isn't installed.";
            if (r.InstanceId == null) return "Plug in your DualSense with the USB cable.";
            if (!r.FilterOn) return "The driver isn't set on this controller yet. Open its Setup.exe, tick \"Filter On Device\" for the controller, and click Restart once.";
            if (r.DriverKey == null || r.DriverKey.IndexOf('\'') >= 0 || r.InstanceId.IndexOf('\'') >= 0) return "Couldn't find the controller's settings.";
            string script =
                "$ErrorActionPreference = 'Stop'\r\n" +
                "Set-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Class\\" + r.DriverKey + "' -Name bInterval -Value " + IntervalFor(hz) + " -Type DWord\r\n" +
                "New-Item -Path 'HKLM:\\" + SvcKey + "\\Parameters' -Force | Out-Null\r\n" +
                "Set-ItemProperty -Path 'HKLM:\\" + SvcKey + "\\Parameters' -Name PatchUSBXHCI -Value " + PatchFor(hz) + " -Type DWord\r\n" +
                "& pnputil.exe /restart-device '" + r.InstanceId + "' | Out-Null\r\n" +
                "exit 0\r\n";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string psArgs = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encoded;
            // Windows' own "conhost --headless" runs PowerShell with no window at all (a hidden PowerShell
            // still flashes a window, and Windows Terminal can open one). Older Windows falls back to plain PowerShell.
            string conhost = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
            bool headless = File.Exists(conhost) && Environment.OSVersion.Version.Build >= 17763;
            try
            {
                var psi = headless
                    ? new ProcessStartInfo(conhost, "--headless \"" + Store.PowerShellExe + "\" " + psArgs)
                    : new ProcessStartInfo(Store.PowerShellExe, psArgs);
                psi.Verb = "runas"; psi.UseShellExecute = true; psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (var p = Process.Start(psi))
                {
                    if (!p.WaitForExit(30000)) return "Windows took too long. Unplug the controller and plug it back in.";
                }
            }
            catch (System.ComponentModel.Win32Exception) { return "Cancelled. Windows needs your OK to change the polling rate."; }
            // Check the setting really changed (conhost doesn't always pass PowerShell's exit code on).
            var after = Read();
            if (after.Interval != IntervalFor(hz) || after.Patch != PatchFor(hz)) return "Windows didn't accept the change. Try again.";
            return null;
        }
    }

    // DualSense Edge profiles stored in the controller (layout from DSEdge-Studio's PROTOCOL.md, checked on a real Edge).
    // Each profile is 3 feature reports of 64 bytes. Read: 0x70-72 default (Triangle), 0x73 Square, 0x76 Cross, 0x79 Circle.
    // Write: 0x60 Square, 0x61 Cross, 0x62 Circle, all 3 parts with the same id, part number in byte 1.
    // Button table: part 2 bytes 10..25, index = physical button, value = what it does.
    public static class EdgeProfiles
    {
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);
        [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] b, int len);

        public static readonly string[] SlotNames = { "Square", "Cross", "Circle" };
        static readonly byte[] ReadIds = { 0x73, 0x76, 0x79 }, WriteIds = { 0x60, 0x61, 0x62 };
        public const int DefaultRead = 0x70;
        // Physical buttons in table order, and the same names used for what a button does.
        public static readonly string[] Buttons = { "D-pad Up", "D-pad Right", "D-pad Down", "D-pad Left", "Circle", "Cross", "Square", "Triangle",
                                                    "R1", "R2", "R3", "L1", "L2", "L3", "Back L", "Back R" };

        public class Profile
        {
            public int Slot;          // 0 Square, 1 Cross, 2 Circle
            public bool Empty;
            public string Name;
            public byte[] Map = new byte[16];
            public byte[][] Raw;
        }

        static Microsoft.Win32.SafeHandles.SafeFileHandle Open()
        {
            foreach (var p in Hid.Paths())
            {
                if (!p.ToLowerInvariant().Contains("vid_054c&pid_0df2")) continue;
                Hid.HIDP_CAPS c;
                try { if (!Hid.GetCaps(p, out c) || c.UsagePage != 1 || c.FeatureReportByteLength < 64) continue; } catch { continue; }
                var h = Native.CreateFile(p, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (!h.IsInvalid) return h;
                h.Dispose();
            }
            return null;
        }

        public static bool Present() { using (var h = Open()) return h != null; }

        static byte[][] ReadParts(Microsoft.Win32.SafeHandles.SafeFileHandle h, int firstId)
        {
            var parts = new byte[3][];
            for (int k = 0; k < 3; k++)
            {
                parts[k] = new byte[64];
                parts[k][0] = (byte)(firstId + k);
                if (!HidD_GetFeature(h, parts[k], 64)) return null;
            }
            return parts;
        }

        static uint Crc(IEnumerable<byte> data)
        {
            uint c = 0xFFFFFFFF;
            foreach (byte b in data) { c ^= b; for (int j = 0; j < 8; j++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1; }
            return ~c;
        }

        static uint ProfileCrc(byte[][] p)
        {
            var d = new List<byte>(170);
            for (int k = 0; k < 3; k++) for (int i = 2; i < (k == 2 ? 56 : 60); i++) d.Add(p[k][i]);
            return Crc(d);
        }

        static string NameOf(byte[][] p)
        {
            var b = new byte[80];
            Array.Copy(p[0], 6, b, 0, 54); Array.Copy(p[1], 2, b, 54, 26);
            string s = Encoding.Unicode.GetString(b);
            int z = s.IndexOf('\0');
            return (z >= 0 ? s.Substring(0, z) : s).Trim();
        }

        static void SetName(byte[][] p, string name)
        {
            for (int i = 6; i < 60; i++) p[0][i] = 0;
            for (int i = 2; i < 28; i++) p[1][i] = 0;
            var b = Encoding.Unicode.GetBytes(name.Length > 40 ? name.Substring(0, 40) : name);
            for (int i = 0; i < b.Length; i++) { if (i < 54) p[0][6 + i] = b[i]; else p[1][2 + i - 54] = b[i]; }
        }

        public static Profile Read(int slot)
        {
            using (var h = Open())
            {
                if (h == null) return null;
                var parts = ReadParts(h, ReadIds[slot]);
                if (parts == null) return null;
                var pr = new Profile { Slot = slot, Raw = parts, Empty = parts[0][1] == 16 };
                if (pr.Empty) { for (int i = 0; i < 16; i++) pr.Map[i] = (byte)i; pr.Name = ""; return pr; }
                if (ProfileCrc(parts) != BitConverter.ToUInt32(parts[2], 56)) return null;   // not a layout we understand
                Array.Copy(parts[2], 10, pr.Map, 0, 16);
                pr.Name = NameOf(parts);
                return pr;
            }
        }

        // Saves the button table (and, for an empty slot, a new profile copied from the default one).
        // Returns null when it worked, or what went wrong.
        public static string Write(int slot, byte[] map, string newName)
        {
            if (map == null || map.Length != 16 || map.Any(v => v > 15)) return "Bad button list.";
            using (var h = Open())
            {
                if (h == null) return "Plug in your DualSense Edge with the USB cable.";
                var cur = ReadParts(h, ReadIds[slot]);
                if (cur == null) return "The controller didn't answer.";
                byte[][] p;
                if (cur[0][1] == 16)
                {
                    p = ReadParts(h, DefaultRead);                 // start from the default profile
                    if (p == null || ProfileCrc(p) != BitConverter.ToUInt32(p[2], 56)) return "Couldn't read the default profile.";
                    SetName(p, string.IsNullOrEmpty(newName) ? "GearDeck" : newName);
                    Array.Copy(Guid.NewGuid().ToByteArray(), 0, p[1], 28, 16);
                }
                else
                {
                    p = cur;
                    if (ProfileCrc(p) != BitConverter.ToUInt32(p[2], 56)) return "This profile's data looks different from what GearDeck knows, so it wasn't changed.";
                }
                Array.Copy(map, 0, p[2], 10, 16);
                for (int k = 0; k < 3; k++) { p[k][60] = p[k][61] = p[k][62] = p[k][63] = 0; }
                Array.Copy(BitConverter.GetBytes(ProfileCrc(p)), 0, p[2], 56, 4);
                for (int k = 0; k < 3; k++)
                {
                    var b = (byte[])p[k].Clone();
                    b[0] = WriteIds[slot]; b[1] = (byte)k;
                    b[60] = b[61] = b[62] = b[63] = 0;
                    var withSeed = new byte[65]; withSeed[0] = 0xA3; Array.Copy(b, 0, withSeed, 1, 64);
                    Array.Copy(BitConverter.GetBytes(Crc(withSeed)), 0, b, 60, 4);
                    if (!HidD_SetFeature(h, b, 64)) return "The controller didn't take the change.";
                    Thread.Sleep(30);
                }
                Thread.Sleep(200);
                var back = ReadParts(h, ReadIds[slot]);
                if (back == null || back[0][1] == 16) return "The controller didn't keep the change.";
                for (int i = 0; i < 16; i++) if (back[2][10 + i] != map[i]) return "The controller didn't keep the change.";
                return null;
            }
        }
    }

    // ------------------------------------------------------------------ App logo
    // A white gear on the accent colour; also used to write app.ico.
    public static class Logo
    {
        public static Bitmap Draw(int s) { return Draw(s, Ui.Accent); }
        public static Bitmap Draw(int s, Color back)
        {
            var bmp = new Bitmap(s, s, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var gr = Graphics.FromImage(bmp))
            {
                gr.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                gr.Clear(Color.Transparent);
                using (var bg = Ui.Round(new Rectangle(0, 0, s - 1, s - 1), Math.Max(2, s / 4)))
                using (var br = new SolidBrush(back)) gr.FillPath(br, bg);
                float c = (s - 1) / 2f, R = s * 0.37f, r = s * 0.28f, hole = s * 0.11f;
                int n = 8;
                double step = Math.PI * 2 / n, tip = step * 0.17, root = step * 0.25;
                var pts = new List<PointF>();
                for (int i = 0; i < n; i++)
                {
                    double a = i * step - Math.PI / 2;
                    double[] angs = { a - root, a - tip, a + tip, a + root, a + step / 2 };
                    float[] rads = { r, R, R, r, r };
                    for (int k = 0; k < 5; k++)
                        pts.Add(new PointF(c + (float)(Math.Cos(angs[k]) * rads[k]), c + (float)(Math.Sin(angs[k]) * rads[k])));
                }
                using (var gp = new System.Drawing.Drawing2D.GraphicsPath(System.Drawing.Drawing2D.FillMode.Alternate))
                {
                    gp.AddPolygon(pts.ToArray());
                    gp.AddEllipse(c - hole, c - hole, hole * 2, hole * 2);
                    using (var w = new SolidBrush(Color.White)) gr.FillPath(w, gp);
                }
            }
            return bmp;
        }

        // Writes a multi-size .ico (PNG images inside, Windows Vista and later).
        public static void SaveIco(string path) { SaveIco(path, Ui.Accent); }
        public static void SaveIco(string path, Color back)
        {
            int[] sizes = { 16, 24, 32, 48, 64, 256 };
            var pngs = new List<byte[]>();
            foreach (int sz in sizes)
                using (var b = Draw(sz, back))
                using (var ms = new MemoryStream()) { b.Save(ms, System.Drawing.Imaging.ImageFormat.Png); pngs.Add(ms.ToArray()); }
            using (var fs = new FileStream(path, FileMode.Create))
            using (var w = new BinaryWriter(fs))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                    w.Write(pngs[i].Length); w.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (var p in pngs) w.Write(p);
            }
        }
    }
    // ------------------------------------------------------------------ Icon in the Windows colour
    // The taskbar, tray, Start menu and desktop icon use the accent colour of the Windows user who runs GearDeck
    // (Settings > Personalization > Colors). Each user gets their own icon file in their own app folder.
    static class ThemeIcon
    {
        public static string Current { get; private set; }
        public static string PathOrDefault { get { return Current ?? Path.Combine(Store.AppDir, "app.ico"); } }

        // This user's Windows accent colour, made light enough to show on a dark taskbar.
        public static Color WindowsAccent()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent"))
                {
                    var b = k == null ? null : k.GetValue("AccentPalette") as byte[];
                    if (b != null && b.Length >= 32)
                    {
                        // 0-2 lighter shades, 3 the accent, 4-6 darker.
                        foreach (int i in new[] { 3, 2, 1, 0 })
                        {
                            var c = Color.FromArgb(b[i * 4], b[i * 4 + 1], b[i * 4 + 2]);
                            if (c.GetBrightness() >= 0.3f) return c;
                        }
                        return Color.FromArgb(b[0], b[1], b[2]);
                    }
                }
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                {
                    object v = k == null ? null : k.GetValue("AccentColor");
                    if (v is int) { int abgr = (int)v; return Color.FromArgb(abgr & 0xFF, (abgr >> 8) & 0xFF, (abgr >> 16) & 0xFF); }
                }
            }
            catch { }
            return Color.FromArgb(37, 99, 235);
        }

        // Makes the icon for the current colour (if not there yet) and returns its path, or null if it can't.
        // The colour is in the file name, so Windows doesn't show an old cached picture after a change.
        public static string Ensure()
        {
            try
            {
                var c = WindowsAccent();
                // Explorer won't show icons from the settings folder, so it goes next to the app (per user too).
                string dir = Installer.IsInstalled ? Store.InstallDir : Store.AppDir;
                string path = Path.Combine(dir, "icon-" + (c.ToArgb() & 0xFFFFFF).ToString("x6") + ".ico");
                if (!File.Exists(path))
                {
                    string tmp = path + ".tmp";
                    Logo.SaveIco(tmp, c);
                    File.Copy(tmp, path, true);
                    try { File.Delete(tmp); } catch { }
                }
                foreach (var old in Directory.GetFiles(dir, "icon-*.ico"))
                    if (!old.Equals(path, StringComparison.OrdinalIgnoreCase)) try { File.Delete(old); } catch { }
                Current = path;
                return path;
            }
            catch { return null; }
        }
    }

    // ------------------------------------------------------------------ What's plugged in
    // Looks at the connected mouse, keyboard and controller so the app can show only what fits them.
    class Devices
    {
        public string Mouse, Keyboard, Controller;   // names to show, null = nothing found
        public bool MouseLogitech, KeyboardGrava, PadXInput, PadGameSir, PadTarantula, PadOther, PadSony, PadSwitch;
        public string PadHidPath;

        public static Devices Detect()
        {
            var d = new Devices();
            List<string> paths;
            try { paths = Hid.Paths(); } catch { paths = new List<string>(); }
            var lower = paths.Select(x => x.ToLowerInvariant()).ToList();

            try
            {
                var all = MouseDevice.Find(0);
                var mice = all.Where(m => !m.LooksLikeKeyboard).ToList();
                if (mice.Count == 0) mice = all;
                mice = mice.OrderBy(m => m.LooksLikeMouse ? 0 : 1).ToList();
                d.MouseLogitech = mice.Any(m => m.Brand == "Logitech");
                var best = mice.FirstOrDefault(m => m.Brand != "Unknown brand" && m.Brand != "Microsoft") ??
                           mice.FirstOrDefault(m => m.Brand != "Unknown brand") ?? mice.FirstOrDefault();
                if (best != null)
                {
                    string brand = best.Brand == "Unknown brand" ? "" : best.Brand;
                    string p = best.Product;
                    if (string.IsNullOrEmpty(p) || p.IndexOf("Receiver", StringComparison.OrdinalIgnoreCase) >= 0 || p.IndexOf("Controller", StringComparison.OrdinalIgnoreCase) >= 0)
                        d.Mouse = brand.Length > 0 ? brand + " mouse" : "Mouse";
                    else
                        d.Mouse = brand.Length == 0 || p.IndexOf(brand, StringComparison.OrdinalIgnoreCase) >= 0 ? p : brand + " " + p;
                }
            }
            catch { }

            try
            {
                d.KeyboardGrava = lower.Any(p => GravaKeyboard.Ids.Any(id => p.Contains(id)));
                var kbs = MouseDevice.Find(1)
                    .Where(k => k.Product == null || (k.Product.IndexOf("Receiver", StringComparison.OrdinalIgnoreCase) < 0 &&
                                                      k.Product.IndexOf("Controller", StringComparison.OrdinalIgnoreCase) < 0 &&
                                                      k.Product.IndexOf("GameSir", StringComparison.OrdinalIgnoreCase) < 0))
                    .ToList();
                MouseDevice kb = null;
                if (d.KeyboardGrava) kb = kbs.FirstOrDefault(k => k.Product != null && k.Product.IndexOf("GravaStar", StringComparison.OrdinalIgnoreCase) >= 0);
                if (kb == null) kb = kbs.FirstOrDefault(k => k.LooksLikeKeyboard && !string.IsNullOrEmpty(k.Product));
                if (kb == null) kb = kbs.FirstOrDefault(k => !k.LooksLikeMouse && !string.IsNullOrEmpty(k.Product));
                if (kb == null) kb = kbs.FirstOrDefault(k => !k.LooksLikeMouse);
                if (kb != null) d.Keyboard = kb.Product ?? (kb.Brand == "Unknown brand" ? "Keyboard" : kb.Brand + " keyboard");
                if (d.KeyboardGrava && (d.Keyboard == null || d.Keyboard.IndexOf("GravaStar", StringComparison.OrdinalIgnoreCase) < 0)) d.Keyboard = "GravaStar keyboard";
            }
            catch { }

            bool supported;
            string gsName = GameSirPad.ModelName(lower, out supported);
            d.PadTarantula = supported;
            d.PadGameSir = supported || lower.Any(p => p.Contains("vid_3537"));
            try { for (int i = 0; i < 4 && !d.PadXInput; i++) { Pad.State s; if (Pad.GetState(i, out s) == 0) d.PadXInput = true; } } catch { }
            try
            {
                PsPad.Kind kind;
                string sp = PsPad.FindPath(out kind);
                if (sp != null)
                {
                    d.PadSony = true;
                    d.PadOther = true;
                    d.PadHidPath = sp;
                    d.Controller = kind == PsPad.Kind.Edge ? "DualSense Edge (PS5)" : kind == PsPad.Kind.DualSense ? "DualSense (PS5)" : "DualShock 4 (PS4)";
                }
            }
            catch { }
            if (!d.PadSony)
            {
                try
                {
                    string swName;
                    string swp = SwitchPad.FindPath(out swName);
                    if (swp != null) { d.PadSwitch = true; d.PadOther = true; d.PadHidPath = swp; d.Controller = swName; }
                }
                catch { }
            }
            if (d.PadSony || d.PadSwitch) { }
            else if (d.PadGameSir) d.Controller = gsName ?? "GameSir controller";
            else if (d.PadXInput) d.Controller = XInputName(paths) ?? "Xbox-style controller";
            if (d.Controller == null)
            {
                // Any other game controller (PlayStation, Switch and others) shows by name.
                foreach (var path in paths)
                {
                    Hid.HIDP_CAPS c;
                    try { if (!Hid.GetCaps(path, out c)) continue; } catch { continue; }
                    if (c.UsagePage != 1 || (c.Usage != 4 && c.Usage != 5)) continue;
                    string name = null;
                    try
                    {
                        using (var h = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                        {
                            var sb = new StringBuilder(256);
                            if (!h.IsInvalid && Native.HidD_GetProductString(h, sb, 512)) name = sb.ToString().Trim();
                        }
                    }
                    catch { }
                    string lp = path.ToLowerInvariant();
                    if (lp.Contains("vid_054c&pid_0ce6")) name = "DualSense (PS5)";
                    else if (lp.Contains("vid_054c&pid_0df2")) name = "DualSense Edge (PS5)";
                    else if (lp.Contains("vid_054c&pid_05c4") || lp.Contains("vid_054c&pid_09cc")) name = "DualShock 4 (PS4)";
                    else if (lp.Contains("vid_054c")) name = "PlayStation controller";
                    else if (lp.Contains("vid_057e")) name = "Nintendo Switch controller";
                    d.Controller = string.IsNullOrEmpty(name) ? "Game controller" : name;
                    d.PadOther = true;
                    d.PadHidPath = path;
                    break;
                }
            }
            return d;
        }

        // Product name of an Xbox-style (XInput) controller, for example "Razer Wolverine V3 Pro 8K PC".
        static string XInputName(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                string lp = path.ToLowerInvariant();
                if (!lp.Contains("ig_")) continue;           // XInput controllers show up with "IG_" in their path
                try
                {
                    using (var h = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                    {
                        var sb = new StringBuilder(256);
                        if (h.IsInvalid || !Native.HidD_GetProductString(h, sb, 512)) continue;
                        string name = sb.ToString().Trim();
                        if (name.Length == 0) continue;
                        if (lp.Contains("vid_1532") && name.IndexOf("Razer", StringComparison.OrdinalIgnoreCase) < 0) name = "Razer " + name;
                        return name;
                    }
                }
                catch { }
            }
            return null;
        }

        public bool SameAs(Devices o)
        {
            return o != null && Mouse == o.Mouse && Keyboard == o.Keyboard && Controller == o.Controller &&
                   MouseLogitech == o.MouseLogitech && KeyboardGrava == o.KeyboardGrava && PadXInput == o.PadXInput && PadTarantula == o.PadTarantula && PadSony == o.PadSony && PadSwitch == o.PadSwitch && PadHidPath == o.PadHidPath;
        }

        public override string ToString()
        {
            return "mouse=" + Mouse + " (logitech " + MouseLogitech + ")  keyboard=" + Keyboard + " (grava " + KeyboardGrava + ")  controller=" + Controller +
                   " (xinput " + PadXInput + ", tarantula " + PadTarantula + ")";
        }
    }

    // ------------------------------------------------------------------ Settings model
    class MouseState
    {
        public int Speed = 10, DoubleClick = 500, Wheel = 3, WheelChars = 3;
        public bool Precision = true, Trails, Swap, Vanish = true, Sonar, SnapToDefault, ClickLock;
        public int HoverTime = 400, DblClickArea = 4, DragDist = 4;
        public bool FocusFollows, Shadow = true, ScrollInactive = true;
        // Keyboard: repeat delay 0 (short) - 3 (long), repeat speed 0 (slow) - 31 (fast)
        public int KeyDelay = 1, KeyRate = 31;
        public bool StickyHotkey = true, FilterHotkey = true, ToggleHotkey = true;

        // Accessibility structs (STICKYKEYS / FILTERKEYS / TOGGLEKEYS): [size, flags, ...]
        static int[] GetStruct(uint action, int ints)
        {
            var a = new int[ints];
            a[0] = ints * 4;
            Native.SpiArr(action, (uint)(ints * 4), a, 0);
            return a;
        }
        public static bool HotkeyOn(uint getAction, int ints) { return (GetStruct(getAction, ints)[1] & 4) != 0; }
        public static void SetHotkey(uint getAction, uint setAction, int ints, bool on, uint f)
        {
            var a = GetStruct(getAction, ints);
            int flags = on ? (a[1] | 4) : (a[1] & ~4);
            if (flags == a[1]) return;
            a[1] = flags;
            Native.SpiArr(setAction, (uint)(ints * 4), a, f);
        }

        const string DesktopKey = @"Control Panel\Desktop";

        static bool ReadScrollInactive()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(DesktopKey))
                {
                    var v = k == null ? null : k.GetValue("MouseWheelRouting");
                    return v == null || Convert.ToInt32(v) != 0;
                }
            }
            catch { return true; }
        }

        static void WriteScrollInactive(bool on)
        {
            if (ReadScrollInactive() == on) return;
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(DesktopKey))
                    k.SetValue("MouseWheelRouting", on ? 2 : 0, RegistryValueKind.DWord);
                IntPtr res;
                Native.SendMessageTimeout((IntPtr)0xFFFF, 0x001A, IntPtr.Zero, "Control Panel\\Desktop", 2, 500, out res);
            }
            catch { }
        }

        // Windows pointer-speed multiplier for each notch of the speed slider.
        public static readonly double[] SpeedMultiplier =
            { 0, 0.03125, 0.0625, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.875, 1.0, 1.25, 1.5, 1.75, 2.0, 2.25, 2.5, 2.75, 3.0, 3.25, 3.5 };

        public MouseState Clone() { return (MouseState)MemberwiseClone(); }

        static int Get(uint action) { int v = 0; Native.SpiGetInt(action, 0, ref v, 0); return v; }
        static int Clamp(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }

        public static MouseState ReadFromWindows()
        {
            var s = new MouseState();
            s.Speed = Get(0x70);                       // SPI_GETMOUSESPEED
            s.Wheel = Get(0x68);                       // SPI_GETWHEELSCROLLLINES
            s.WheelChars = Get(0x6C);                  // SPI_GETWHEELSCROLLCHARS
            s.Trails = Get(0x5E) > 1;                  // SPI_GETMOUSETRAILS
            var acc = new int[3];
            Native.SpiArr(0x03, 0, acc, 0);            // SPI_GETMOUSE
            s.Precision = acc[2] != 0;
            s.Swap = Native.GetSystemMetrics(23) != 0; // SM_SWAPBUTTON
            s.DoubleClick = (int)Native.GetDoubleClickTime();
            s.SnapToDefault = Get(0x5F) != 0;          // SPI_GETSNAPTODEFBUTTON
            s.Vanish = Get(0x1020) != 0;               // SPI_GETMOUSEVANISH
            s.Sonar = Get(0x101C) != 0;                // SPI_GETMOUSESONAR
            s.ClickLock = Get(0x101E) != 0;            // SPI_GETMOUSECLICKLOCK
            s.HoverTime = Get(0x66);                   // SPI_GETMOUSEHOVERTIME
            s.DblClickArea = Native.GetSystemMetrics(36); // SM_CXDOUBLECLK
            s.DragDist = Native.GetSystemMetrics(68);  // SM_CXDRAG
            s.FocusFollows = Get(0x1000) != 0;         // SPI_GETACTIVEWINDOWTRACKING
            s.Shadow = Get(0x101A) != 0;               // SPI_GETCURSORSHADOW
            s.ScrollInactive = ReadScrollInactive();
            s.KeyDelay = Get(0x16);                    // SPI_GETKEYBOARDDELAY
            s.KeyRate = Get(0x0A);                     // SPI_GETKEYBOARDSPEED
            s.StickyHotkey = HotkeyOn(0x3A, 2);        // SPI_GETSTICKYKEYS
            s.FilterHotkey = HotkeyOn(0x32, 6);        // SPI_GETFILTERKEYS
            s.ToggleHotkey = HotkeyOn(0x34, 2);        // SPI_GETTOGGLEKEYS
            return s;
        }

        // Fit values to what the sliders can show.
        public MouseState Normalized()
        {
            var s = Clone();
            s.Speed = Clamp(s.Speed, 1, 20);
            int step = Clamp((int)Math.Round((950 - s.DoubleClick) / 50.0), 1, 15);
            s.DoubleClick = 950 - 50 * step;
            s.Wheel = Clamp(s.Wheel, 1, 20);
            s.WheelChars = Clamp(s.WheelChars, 1, 20);
            s.HoverTime = 50 * Clamp((int)Math.Round(s.HoverTime / 50.0), 2, 30);
            s.DblClickArea = Clamp(s.DblClickArea, 2, 30);
            s.DragDist = Clamp(s.DragDist, 2, 30);
            s.KeyDelay = Clamp(s.KeyDelay, 0, 3);
            s.KeyRate = Clamp(s.KeyRate, 0, 31);
            return s;
        }

        // persist = true saves it so it survives a restart; false only tries it out.
        public void ApplyToWindows(bool persist)
        {
            uint f = persist ? 3u : 2u; // SPIF_UPDATEINIFILE | SPIF_SENDCHANGE
            Native.SpiSet(0x71, 0, (IntPtr)Clamp(Speed, 1, 20), f);
            Native.SpiSet(0x20, (uint)DoubleClick, IntPtr.Zero, f);
            Native.SpiSet(0x69, (uint)Wheel, IntPtr.Zero, f);
            Native.SpiSet(0x6D, (uint)WheelChars, IntPtr.Zero, f);
            Native.SpiArr(0x04, 0, Precision ? new[] { 6, 10, 1 } : new[] { 0, 0, 0 }, f);
            Native.SpiSet(0x5D, (uint)(Trails ? 7 : 0), IntPtr.Zero, f);
            Native.SpiSet(0x21, (uint)(Swap ? 1 : 0), IntPtr.Zero, f);
            Native.SpiSet(0x60, (uint)(SnapToDefault ? 1 : 0), IntPtr.Zero, f);
            Native.SpiSet(0x1021, 0, (IntPtr)(Vanish ? 1 : 0), f);
            Native.SpiSet(0x101D, 0, (IntPtr)(Sonar ? 1 : 0), f);
            Native.SpiSet(0x101F, 0, (IntPtr)(ClickLock ? 1 : 0), f);
            Native.SpiSet(0x67, (uint)HoverTime, IntPtr.Zero, f);              // SPI_SETMOUSEHOVERTIME
            Native.SpiSet(0x1D, (uint)DblClickArea, IntPtr.Zero, f);           // SPI_SETDOUBLECLKWIDTH
            Native.SpiSet(0x1E, (uint)DblClickArea, IntPtr.Zero, f);           // SPI_SETDOUBLECLKHEIGHT
            Native.SpiSet(0x4C, (uint)DragDist, IntPtr.Zero, f);               // SPI_SETDRAGWIDTH
            Native.SpiSet(0x4D, (uint)DragDist, IntPtr.Zero, f);               // SPI_SETDRAGHEIGHT
            Native.SpiSet(0x1001, 0, (IntPtr)(FocusFollows ? 1 : 0), f);       // SPI_SETACTIVEWINDOWTRACKING
            Native.SpiSet(0x101B, 0, (IntPtr)(Shadow ? 1 : 0), f);             // SPI_SETCURSORSHADOW
            WriteScrollInactive(ScrollInactive);
            Native.SpiSet(0x17, (uint)KeyDelay, IntPtr.Zero, f);               // SPI_SETKEYBOARDDELAY
            Native.SpiSet(0x0B, (uint)KeyRate, IntPtr.Zero, f);                // SPI_SETKEYBOARDSPEED
            SetHotkey(0x3A, 0x3B, 2, StickyHotkey, f);
            SetHotkey(0x32, 0x33, 6, FilterHotkey, f);
            SetHotkey(0x34, 0x35, 2, ToggleHotkey, f);
        }

        static string B(bool b) { return b ? "1" : "0"; }

        public string ToLine()
        {
            return string.Format("speed={0};dbl={1};wheel={2};hwheel={3};precision={4};trails={5};swap={6};vanish={7};sonar={8};snap={9};clicklock={10}" +
                ";hover={11};dblarea={12};drag={13};focus={14};shadow={15};scrollinactive={16}" +
                ";kdelay={17};krate={18};sticky={19};filterk={20};togglek={21}",
                Speed, DoubleClick, Wheel, WheelChars, B(Precision), B(Trails), B(Swap), B(Vanish), B(Sonar), B(SnapToDefault), B(ClickLock),
                HoverTime, DblClickArea, DragDist, B(FocusFollows), B(Shadow), B(ScrollInactive),
                KeyDelay, KeyRate, B(StickyHotkey), B(FilterHotkey), B(ToggleHotkey));
        }

        public bool SameAs(MouseState o) { return o != null && ToLine() == o.ToLine(); }

    }

    // ------------------------------------------------------------------ Saving to disk
    static class Store
    {
        public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MouseSettingsApp");
        static string OptionsFile { get { return Path.Combine(DataDir, "options.txt"); } }
        public static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "GearDeck");
        public static string InstalledLauncher { get { return Path.Combine(InstallDir, LauncherName); } }
        public const string LauncherName = "GearDeck.ps1";
        // Before version 1.5 the files were called MouseSettings.* and lived in this folder.
        public static readonly string OldInstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Mouse Settings");
        public static readonly string[] AppFiles = { LauncherName, "GearDeck.cs", "app.ico" };
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        // Folder the app was started from (passed in by the launcher script).
        public static string AppDir = Application.StartupPath;

        public static string PowerShellExe
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"); }
        }
        public static string LauncherArgs(string launcher, string extra)
        {
            return "-NoProfile -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + launcher + "\"" + (extra == null ? "" : " " + extra);
        }

        public static bool IsRunningInstalled
        {
            get
            {
                return string.Equals(Path.GetFullPath(AppDir).TrimEnd('\\'), Path.GetFullPath(InstallDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            }
        }

        // Stick drift checks, newest last: "controller<TAB>date<TAB>left<TAB>right" (fractions 0..1).
        static string DriftFile { get { return Path.Combine(DataDir, "drift.txt"); } }
        public static void AddDrift(string pad, double l, double r)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                var lines = File.Exists(DriftFile) ? File.ReadAllLines(DriftFile).ToList() : new List<string>();
                lines.Add((pad ?? "Controller").Replace("\t", " ") + "\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + "\t" +
                          l.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "\t" + r.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
                if (lines.Count > 200) lines = lines.Skip(lines.Count - 200).ToList();
                File.WriteAllLines(DriftFile, lines.ToArray());
            }
            catch { }
        }
        // Earlier checks of one controller: (date, left, right), newest first.
        public static List<Tuple<DateTime, double, double>> DriftHistory(string pad)
        {
            var list = new List<Tuple<DateTime, double, double>>();
            try
            {
                if (!File.Exists(DriftFile)) return list;
                foreach (var line in File.ReadAllLines(DriftFile).Reverse())
                {
                    var p = line.Split('\t');
                    DateTime d; double l, r;
                    if (p.Length < 4 || p[0] != (pad ?? "Controller")) continue;
                    if (!DateTime.TryParseExact(p[1], "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d)) continue;
                    if (!double.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out l) || !double.TryParse(p[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out r)) continue;
                    list.Add(Tuple.Create(d, l, r));
                }
            }
            catch { }
            return list;
        }

        static Dictionary<string, string> ReadOptions()
        {
            var d = new Dictionary<string, string>();
            try
            {
                if (File.Exists(OptionsFile))
                    foreach (var line in File.ReadAllLines(OptionsFile))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0) d[line.Substring(0, eq)] = line.Substring(eq + 1);
                    }
            }
            catch { }
            return d;
        }
        static bool GetFlag(string key)
        {
            string v;
            return ReadOptions().TryGetValue(key, out v) && v == "1";
        }
        static void SetFlag(string key, bool on)
        {
            var d = ReadOptions();
            d[key] = on ? "1" : "0";
            Directory.CreateDirectory(DataDir);
            File.WriteAllLines(OptionsFile, d.Select(kv => kv.Key + "=" + kv.Value).ToArray());
        }

        public static bool TrayMode { get { return GetFlag("tray"); } set { SetFlag("tray", value); } }
        public static bool AskedInstall { get { return GetFlag("askedinstall"); } set { SetFlag("askedinstall", value); } }
        // One text file with every GearDeck setting, to keep or to move to another PC.
        const string BackupHeader = "GearDeck settings backup";
        static readonly string[] PcOnly = { "publishdir=", "seenversion=" };

        public static string MakeBackup()
        {
            var sb = new StringBuilder(BackupHeader + "\n");
            if (Directory.Exists(DataDir))
                foreach (var f in Directory.GetFiles(DataDir, "*.txt"))
                {
                    string name = Path.GetFileName(f);
                    var lines = File.ReadAllLines(f);
                    if (name == "options.txt") lines = lines.Where(l => !PcOnly.Any(p => l.StartsWith(p))).ToArray();
                    sb.Append("=== " + name + "\n");
                    foreach (var l in lines) sb.Append(l + "\n");
                }
            return sb.ToString();
        }

        // Returns how many settings files were restored.
        public static int RestoreBackup(string text)
        {
            var lines = text.Replace("\r\n", "\n").TrimStart((char)0xFEFF).Split('\n');
            if (lines.Length == 0 || lines[0].Trim() != BackupHeader) throw new InvalidDataException("This file isn't a GearDeck settings backup.");
            var files = new Dictionary<string, List<string>>();
            List<string> cur = null;
            foreach (var l in lines.Skip(1))
            {
                if (l.StartsWith("=== "))
                {
                    string n = Path.GetFileName(l.Substring(4).Trim());
                    cur = n.Length > 4 && n.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? new List<string>() : null;
                    if (cur != null) files[n] = cur;
                }
                else if (cur != null) cur.Add(l);
            }
            if (files.Count == 0) throw new InvalidDataException("The backup is empty.");
            var own = File.Exists(OptionsFile) ? File.ReadAllLines(OptionsFile).Where(l => PcOnly.Any(p => l.StartsWith(p))).ToList() : new List<string>();
            Directory.CreateDirectory(DataDir);
            foreach (var kv in files)
            {
                var content = kv.Value;
                while (content.Count > 0 && content[content.Count - 1].Length == 0) content.RemoveAt(content.Count - 1);
                if (kv.Key == "options.txt") content = content.Where(l => !PcOnly.Any(p => l.StartsWith(p))).Concat(own).ToList();
                File.WriteAllLines(Path.Combine(DataDir, kv.Key), content.ToArray());
            }
            return files.Count;
        }

        static int GetInt(string key)
        {
            string v; int n;
            return ReadOptions().TryGetValue(key, out v) && int.TryParse(v, out n) ? n : 0;
        }
        static void SetInt(string key, int value)
        {
            var d = ReadOptions();
            d[key] = value.ToString();
            Directory.CreateDirectory(DataDir);
            File.WriteAllLines(OptionsFile, d.Select(kv => kv.Key + "=" + kv.Value).ToArray());
        }

        // Saved separately for each mouse brand, so one mouse's choice isn't pushed onto another. "" = Logitech.
        public static string MouseKey = "";
        public static int PollRate { get { return GetInt("pollrate" + MouseKey); } set { SetInt("pollrate" + MouseKey, value); } }
        public static int MouseDpi { get { return GetInt("dpi" + MouseKey); } set { SetInt("dpi" + MouseKey, value); } }
        public static int Theme { get { return GetInt("theme"); } set { SetInt("theme", value); } }
        public static int Mode { get { return GetInt("mode"); } set { SetInt("mode", value); } }
        // Color picked on the color wheel, as RGB (0 = none yet).
        public static int CustomColor { get { return GetInt("customcolor"); } set { SetInt("customcolor", value); } }
        // PlayStation controller choices (0 = not set; otherwise value + 1, or RGB + 0x1000000 for the light).
        public static int LastPage { get { return GetInt("lastpage"); } set { SetInt("lastpage", value); } }
        public static bool AutoUpdate { get { return GetInt("noautoupdate") == 0; } set { SetInt("noautoupdate", value ? 0 : 1); } }
        public static string UpdateUrl
        {
            get { try { string v; return ReadOptions().TryGetValue("updateurl", out v) ? v.Trim() : null; } catch { return null; } }
        }
        // Folder with Publish-GearDeck.ps1 (only on the owner's PC): shows the Publish button.
        public static string PublishDir
        {
            get { string v; return ReadOptions().TryGetValue("publishdir", out v) ? v.Trim() : ""; }
            set { var d = ReadOptions(); d["publishdir"] = value; Directory.CreateDirectory(DataDir); File.WriteAllLines(OptionsFile, d.Select(kv => kv.Key + "=" + kv.Value).ToArray()); }
        }
        // The version whose "what's new" was already shown.
        public static string SeenVersion
        {
            get { string v; return ReadOptions().TryGetValue("seenversion", out v) ? v.Trim() : ""; }
            set { var d = ReadOptions(); d["seenversion"] = value; Directory.CreateDirectory(DataDir); File.WriteAllLines(OptionsFile, d.Select(kv => kv.Key + "=" + kv.Value).ToArray()); }
        }
        public static int PsLight { get { return GetInt("pslight"); } set { SetInt("pslight", value); } }
        // Window size the user picked (0 = the normal size) and whether it was maximized.
        public static int WinWidth { get { return GetInt("winw"); } set { SetInt("winw", value); } }
        public static int WinHeight { get { return GetInt("winh"); } set { SetInt("winh", value); } }
        public static bool WinMax { get { return GetInt("winmax") == 1; } set { SetInt("winmax", value ? 1 : 0); } }
        public static int PsLeds { get { return GetInt("psleds"); } set { SetInt("psleds", value); } }
        public static int PsMic { get { return GetInt("psmic"); } set { SetInt("psmic", value); } }
        public static int SwLeds { get { return GetInt("swleds"); } set { SetInt("swleds", value); } }
        public static int SwHome { get { return GetInt("swhome"); } set { SetInt("swhome", value); } }
        public static int PsTrigger { get { return GetInt("pstrig"); } set { SetInt("pstrig", value); } }
        // Layout: sidebar on the right, icons-only sidebar, sections hidden from it (bit per section), and where GearDeck opens
        // (0 = the last page used, 1-6 = Mouse, Keyboard, Controller, Monitor, Network, Input delay).
        public static bool NavRight { get { return GetInt("navright") == 1; } set { SetInt("navright", value ? 1 : 0); } }
        public static bool NavCompact { get { return GetInt("navcompact") == 1; } set { SetInt("navcompact", value ? 1 : 0); } }
        public static int NavHidden { get { return GetInt("navhide") & 63; } set { SetInt("navhide", value & 63); } }
        public static int StartGroup { get { int v = GetInt("startgroup"); return v >= 0 && v <= 6 ? v : 0; } set { SetInt("startgroup", value); } }
        // Input delay check switched on (it only listens while it's on).
        public static bool DelayCheck { get { return GetInt("delaycheck") == 1; } set { SetInt("delaycheck", value ? 1 : 0); } }

        // A GearDeck shortcut in the Startup folder, so Task Manager and Settings > Startup show GearDeck with its own
        // name and icon (a Run entry showed up as "Windows PowerShell"). Older versions used the Run entry: it's removed.
        public static string StartupLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "GearDeck.lnk"); } }
        public static bool StartWithWindows
        {
            get
            {
                if (File.Exists(StartupLink)) return true;
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && (k.GetValue("GearDeck") != null || k.GetValue("MouseSettings") != null);
            }
            set
            {
                if (value) Installer.MakeShortcut(StartupLink, "tray");
                else if (File.Exists(StartupLink)) File.Delete(StartupLink);
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    k.DeleteValue("GearDeck", false);
                    k.DeleteValue("MouseSettings", false);
                }
            }
        }
    }

    // ------------------------------------------------------------------ Install / remove
    static class Installer
    {
        static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "GearDeck.lnk"); } }
        static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "GearDeck.lnk"); } }
        // Shortcuts from before the app was renamed.
        static string[] OldLinks { get { return new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Mouse Settings.lnk"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Mouse Settings.lnk") }; } }

        public static bool IsInstalled { get { return File.Exists(Store.InstalledLauncher); } }

        public static void Install()
        {
            Directory.CreateDirectory(Store.InstallDir);
            if (!Store.IsRunningInstalled)
                foreach (var f in Store.AppFiles)
                    File.Copy(Path.Combine(Store.AppDir, f), Path.Combine(Store.InstallDir, f), true);
            MakeShortcut(StartMenuLink);
            MakeShortcut(DesktopLink);
            foreach (var old in OldLinks) try { File.Delete(old); } catch { }
            try { if (Store.StartWithWindows) Store.StartWithWindows = true; } catch { }
            try
            {
                if (Directory.Exists(Store.OldInstallDir) &&
                    !string.Equals(Path.GetFullPath(Store.AppDir).TrimEnd('\\'), Path.GetFullPath(Store.OldInstallDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(Store.OldInstallDir, true);
            }
            catch { }
        }

        // After the folder moved: point the shortcuts at the new place.
        public static void RefreshShortcuts()
        {
            try { MakeShortcut(StartMenuLink); } catch { }
            try { if (File.Exists(DesktopLink)) MakeShortcut(DesktopLink); } catch { }
            foreach (var old in OldLinks) try { File.Delete(old); } catch { }
        }

        static void MakeShortcut(string lnk) { MakeShortcut(lnk, null); }
        public static void MakeShortcut(string lnk, string extra)
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            var st = sc.GetType();
            st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { Store.PowerShellExe });
            st.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { Store.LauncherArgs(Store.InstalledLauncher, extra) });
            st.InvokeMember("WindowStyle", BindingFlags.SetProperty, null, sc, new object[] { 7 }); // minimized
            st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Store.InstallDir });
            st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "Change and save your mouse, keyboard and controller settings" });
            st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { ThemeIcon.PathOrDefault + ",0" });
            st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            Marshal.FinalReleaseComObject(sc);
            Marshal.FinalReleaseComObject(shell);
            AppId.ForShortcut(lnk);
        }

        // Shortcuts made by older versions have no app ID, and the icon follows the Windows colour:
        // fix both where needed (does nothing when they are right).
        public static void TagShortcuts()
        {
            foreach (var lnk in new[] { StartMenuLink, DesktopLink, Store.StartupLink })
            {
                try { SetShortcutIcon(lnk, ThemeIcon.PathOrDefault + ",0"); } catch { }
                AppId.ForShortcut(lnk);
            }
        }

        static void SetShortcutIcon(string lnk, string icon)
        {
            if (!File.Exists(lnk)) return;
            var t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            try
            {
                var st = sc.GetType();
                var have = st.InvokeMember("IconLocation", BindingFlags.GetProperty, null, sc, null) as string;
                if (string.Equals(have, icon, StringComparison.OrdinalIgnoreCase)) return;
                st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { icon });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                Native.ShellChanged(lnk);
            }
            finally { Marshal.FinalReleaseComObject(sc); Marshal.FinalReleaseComObject(shell); }
        }

        // Returns true when the program folder must be deleted after this app exits.
        public static bool Uninstall()
        {
            try { File.Delete(StartMenuLink); } catch { }
            try { File.Delete(DesktopLink); } catch { }
            foreach (var old in OldLinks) try { File.Delete(old); } catch { }
            try { Store.StartWithWindows = false; } catch { }
            if (!Directory.Exists(Store.InstallDir)) return false;
            if (Store.IsRunningInstalled) return true;
            Directory.Delete(Store.InstallDir, true);
            return false;
        }

        public static void DeleteFolderLater()
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 4 > nul & rmdir /s /q \"" + Store.InstallDir + "\"");
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            Process.Start(psi);
        }
    }

    // ------------------------------------------------------------------ Look and feel
    static class Ui
    {
        // How much bigger everything is drawn when the window is bigger than normal (1 = normal).
        public static float Zoom = 1f;
        static readonly Dictionary<string, Font> zoomed = new Dictionary<string, Font>();
        static readonly HashSet<Font> zoomMade = new HashSet<Font>();
        public static bool IsZoomed(Font f) { return f != null && zoomMade.Contains(f); }
        // The font at the current zoom (a font that is already zoomed comes back as it is).
        public static Font Zf(Font f)
        {
            if (f == null || Zoom == 1f || zoomMade.Contains(f)) return f;
            string key = f.FontFamily.Name + "|" + f.Size + "|" + (int)f.Style + "|" + (int)f.Unit + "|" + Zoom;
            Font z;
            if (!zoomed.TryGetValue(key, out z))
            {
                z = new Font(f.FontFamily, f.Size * Zoom, f.Style, f.Unit);
                zoomed[key] = z;
                zoomMade.Add(z);
            }
            return z;
        }
        // TextRenderer.DrawText that also follows a zoom the painting code set with g.ScaleTransform.
        public static void DrawText(Graphics g, string s, Font f, Rectangle r, Color c) { DrawText(g, s, f, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter); }
        public static void DrawText(Graphics g, string s, Font f, Point p, Color c) { DrawText(g, s, f, p, c, TextFormatFlags.Default); }
        public static void DrawText(Graphics g, string s, Font f, Point p, Color c, TextFormatFlags fl)
        {
            using (var m = g.Transform)
            {
                if (m.IsIdentity || Math.Abs(m.Elements[0] - 1f) < 0.001f) { TextRenderer.DrawText(g, s, Zf(f), p, c, fl); return; }
                var pts = new[] { p };
                m.TransformPoints(pts);
                g.ResetTransform();
                try { TextRenderer.DrawText(g, s, Zf(f), pts[0], c, fl); }
                finally { g.Transform = m; }
            }
        }
        public static void DrawText(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags fl)
        {
            using (var m = g.Transform)
            {
                if (m.IsIdentity || Math.Abs(m.Elements[0] - 1f) < 0.001f) { TextRenderer.DrawText(g, s, Zf(f), r, c, fl); return; }
                var pts = new[] { new Point(r.Left, r.Top), new Point(r.Right, r.Bottom) };
                m.TransformPoints(pts);
                g.ResetTransform();
                try { TextRenderer.DrawText(g, s, Zf(f), Rectangle.FromLTRB(pts[0].X, pts[0].Y, pts[1].X, pts[1].Y), c, fl); }
                finally { g.Transform = m; }
            }
        }
        public static Rectangle Zr(Rectangle r)
        {
            return new Rectangle((int)Math.Round(r.X * Zoom), (int)Math.Round(r.Y * Zoom), (int)Math.Round(r.Width * Zoom), (int)Math.Round(r.Height * Zoom));
        }
        public static readonly Font Base = new Font("Segoe UI", 11F);
        public static readonly Font Bold = new Font("Segoe UI", 11F, FontStyle.Bold);
        public static readonly Font Small = new Font("Segoe UI", 9.5F);
        public static readonly Font Title = new Font("Segoe UI", 18F, FontStyle.Bold);
        public static readonly Font PageTitle = new Font("Segoe UI", 15F, FontStyle.Bold);
        public static readonly Font Nav = new Font("Segoe UI", 12F, FontStyle.Bold);
        public static Color Accent = Color.FromArgb(37, 99, 235);
        public static Color AccentLight = Color.FromArgb(219, 234, 254);
        public static Color Muted = Color.FromArgb(95, 99, 110);
        public static readonly Color Green = Color.FromArgb(22, 163, 74);
        public static Color Gray = Color.FromArgb(229, 231, 235);
        public static Color Border = Color.FromArgb(200, 205, 215);

        public static Color Sidebar = Color.FromArgb(15, 23, 42);
        public static Color SidebarHover = Color.FromArgb(30, 41, 59);
        public static Color SidebarText = Color.FromArgb(203, 213, 225);
        public static Color SidebarTitle = Color.White;

        // App color themes: name, accent color, sidebar color.
        public static readonly string[] ThemeNames = { "Blue", "Purple", "Green", "Red", "Orange", "Pink", "Cyan", "Silver" };
        static readonly Color[] ThemeAccents =
        {
            Color.FromArgb(37, 99, 235), Color.FromArgb(124, 58, 237), Color.FromArgb(22, 170, 60), Color.FromArgb(220, 38, 38),
            Color.FromArgb(234, 88, 12), Color.FromArgb(219, 39, 119), Color.FromArgb(0, 145, 210), Color.FromArgb(37, 99, 235)
        };
        static readonly Color[] ThemeSidebars =
        {
            Color.FromArgb(8, 10, 16), Color.FromArgb(13, 8, 22), Color.FromArgb(6, 14, 10), Color.FromArgb(17, 7, 8),
            Color.FromArgb(17, 10, 6), Color.FromArgb(18, 7, 13), Color.FromArgb(5, 14, 16), Color.FromArgb(241, 245, 249)
        };
        public static int Theme;

        public static Color ThemeAccent(int i) { return ThemeAccents[i]; }
        public static Color ThemeSidebar(int i) { return ThemeSidebars[i]; }

        // Theme number for a color picked on the color wheel.
        public const int CustomTheme = 8;
        public static Color Custom = Color.FromArgb(37, 99, 235);

        // Keeps a picked color dark enough for white text on it.
        public static Color Readable(Color c)
        {
            for (int k = 0; k < 20 && (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0 > 0.62; k++) c = Shade(c, 0.06);
            return Color.FromArgb(255, c.R, c.G, c.B);
        }

        public static Color FromHsv(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;
            double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c, r = 0, g = 0, b = 0;
            if (h < 60) { r = c; g = x; } else if (h < 120) { r = x; g = c; } else if (h < 180) { g = c; b = x; }
            else if (h < 240) { g = x; b = c; } else if (h < 300) { r = x; b = c; } else { r = c; b = x; }
            return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
        }

        public static void ToHsv(Color c, out double h, out double s, out double v)
        {
            double max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0, min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255.0;
            h = c.GetHue(); v = max; s = max <= 0 ? 0 : (max - min) / max;
        }

        public static void ApplyTheme(int i)
        {
            if (i < 0 || i > CustomTheme) i = 0;
            Theme = i;
            Accent = i == CustomTheme ? Readable(Custom) : ThemeAccents[i];
            AccentLight = Mix(Accent, Page, Dark ? 0.72 : 0.85);
            Sidebar = i == CustomTheme ? Mix(Accent, Color.FromArgb(8, 8, 12), 0.9) : ThemeSidebars[i];
            bool light = Sidebar.GetBrightness() > 0.6f;
            SidebarHover = light ? Shade(Sidebar, 0.07) : Mix(Sidebar, Color.White, 0.08);
            SidebarText = light ? Color.FromArgb(51, 65, 85) : Color.FromArgb(203, 213, 225);
            SidebarTitle = light ? Color.FromArgb(15, 23, 42) : Color.White;
        }

        public static Color Mix(Color a, Color b, double amount)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * amount), (int)(a.G + (b.G - a.G) * amount), (int)(a.B + (b.B - a.B) * amount));
        }
        // Light / dark mode colors
        public static bool Dark;
        public static Color Page = Color.White, Text = Color.Black, ButtonBg = Color.FromArgb(241, 245, 249), ButtonText = Color.FromArgb(15, 23, 42);
        public static Color ButtonBorder = Color.FromArgb(226, 232, 240), Surface = Color.FromArgb(248, 250, 252), Input = Color.White;
        public static Color ToggleOff = Color.FromArgb(203, 213, 225), ToggleOffDisabled = Color.FromArgb(226, 232, 240);
        public static Color BodyText = Color.FromArgb(55, 65, 81), Danger = Color.FromArgb(185, 28, 28), GoodBg = Color.FromArgb(187, 247, 208);
        public static readonly string[] ModeNames = { "Light", "Dark", "Match Windows" };

        public static bool WindowsIsDark()
        {
            try
            {
                var v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                return v is int && (int)v == 0;
            }
            catch { return false; }
        }

        public static bool ModeIsDark(int mode) { return mode == 1 || (mode == 2 && WindowsIsDark()); }

        public static void ApplyMode(bool dark)
        {
            Dark = dark;
            if (dark)
            {
                Page = Color.FromArgb(14, 14, 17); Text = Color.FromArgb(244, 244, 246); Muted = Color.FromArgb(150, 152, 162);
                ButtonBg = Color.FromArgb(29, 29, 35); ButtonText = Color.FromArgb(240, 240, 244); ButtonBorder = Color.FromArgb(46, 46, 54);
                Gray = Color.FromArgb(36, 36, 43); Border = Color.FromArgb(62, 62, 72); Surface = Color.FromArgb(21, 21, 26); Input = Color.FromArgb(23, 23, 28);
                ToggleOff = Color.FromArgb(75, 85, 99); ToggleOffDisabled = Color.FromArgb(55, 60, 72);
                BodyText = Color.FromArgb(209, 213, 219); Danger = Color.FromArgb(248, 113, 113); GoodBg = Color.FromArgb(22, 101, 52);
            }
            else
            {
                Page = Color.White; Text = Color.Black; Muted = Color.FromArgb(95, 99, 110);
                ButtonBg = Color.FromArgb(241, 245, 249); ButtonText = Color.FromArgb(15, 23, 42); ButtonBorder = Color.FromArgb(226, 232, 240);
                Gray = Color.FromArgb(229, 231, 235); Border = Color.FromArgb(200, 205, 215); Surface = Color.FromArgb(248, 250, 252); Input = Color.White;
                ToggleOff = Color.FromArgb(203, 213, 225); ToggleOffDisabled = Color.FromArgb(226, 232, 240);
                BodyText = Color.FromArgb(55, 65, 81); Danger = Color.FromArgb(185, 28, 28); GoodBg = Color.FromArgb(187, 247, 208);
            }
            AccentLight = Mix(Accent, Page, dark ? 0.72 : 0.85);
        }

        // Colors in a fixed order, so a control's old color can be swapped for the same role's new color.
        public static Color[] BackSet() { return new[] { Page, Surface, ButtonBg, Gray, Border, Input, AccentLight, GoodBg, Accent }; }
        public static Color[] ForeSet() { return new[] { Text, Muted, ButtonText, BodyText, Danger, Accent }; }
        public static Color[] EdgeSet() { return new[] { ButtonBorder, Border, Gray, Accent }; }

        public static Button MakeButton(string text, Rectangle r, bool primary)
        {
            var b = new RoundButton
            {
                Text = text, Bounds = r, UseMnemonic = false,
                Font = primary ? Bold : Base, UseVisualStyleBackColor = false,
                BackColor = primary ? Accent : ButtonBg, ForeColor = primary ? Color.White : ButtonText
            };
            b.FlatAppearance.BorderColor = primary ? Accent : ButtonBorder;
            return b;
        }

        // Puts a list or text box inside a rounded box (Windows draws them with a hard square edge).
        public static Control Framed(Control c)
        {
            var f = new RoundFrame { Bounds = c.Bounds, BackColor = Page };
            var tb = c as TextBoxBase; if (tb != null) tb.BorderStyle = BorderStyle.None;
            var lb = c as ListBox; if (lb != null) lb.BorderStyle = BorderStyle.None;
            c.Bounds = new Rectangle(8, 8, f.Width - 16, f.Height - 16);
            f.Controls.Add(c);
            return f;
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        // Scroll bars in the app's light or dark look (Windows draws them light otherwise).
        public static void ThemeScrollBars(Control c)
        {
            if (c.Tag as string == "scrolltheme") { if (c.IsHandleCreated) try { SetWindowTheme(c.Handle, Dark ? "DarkMode_Explorer" : "Explorer", null); } catch { } return; }
            if (c.Tag == null) c.Tag = "scrolltheme";
            EventHandler apply = delegate { try { SetWindowTheme(c.Handle, Dark ? "DarkMode_Explorer" : "Explorer", null); } catch { } };
            c.HandleCreated += apply;
            if (c.IsHandleCreated) apply(c, EventArgs.Empty);
        }

        static Font iconFont;
        // Windows' own icon font (Segoe Fluent Icons on Windows 11, Segoe MDL2 Assets on Windows 10).
        public static Font IconFont
        {
            get
            {
                if (iconFont != null) return iconFont;
                string name = "Segoe MDL2 Assets";
                try { using (var ff = new FontFamily("Segoe Fluent Icons")) name = ff.Name; } catch { }
                iconFont = new Font(name, 13F);
                return iconFont;
            }
        }

        public static Color Shade(Color c, double amount)
        {
            return Color.FromArgb(c.A, (int)(c.R * (1 - amount)), (int)(c.G * (1 - amount)), (int)(c.B * (1 - amount)));
        }

        public static System.Drawing.Drawing2D.GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new System.Drawing.Drawing2D.GraphicsPath();
            float d = Math.Max(1f, rad * 2);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // Rounded button with a hover effect.
    class RoundButton : Button
    {
        bool hover, pressed;
        public RoundButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            var back = BackColor;
            if (Enabled && hover) back = Ui.Shade(back, pressed ? 0.16 : 0.07);
            if (!Enabled) back = Ui.Mix(back, Parent != null ? Parent.BackColor : Ui.Page, 0.45);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Ui.Round(rect, Math.Min(10f, Height / 2f)))
            {
                using (var b = new SolidBrush(back)) g.FillPath(b, path);
                var border = FlatAppearance.BorderColor;
                if (border.A > 0 && border.ToArgb() != BackColor.ToArgb())
                    using (var pen = new Pen(border)) g.DrawPath(pen, path);
            }
            Ui.DrawText(g, Text, Ui.Zf(Font), ClientRectangle, Enabled ? ForeColor : Ui.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
    }

    // A color choice on the App page: sidebar color with the accent color as a dot.
    class ThemeSwatch : Control
    {
        public int Index;
        bool selected, hover;
        public bool Selected { get { return selected; } set { selected = value; Invalidate(); } }
        public ThemeSwatch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            var accent = Ui.ThemeAccent(Index);
            var side = Ui.ThemeSidebar(Index);
            var box = new RectangleF(4, 4, Width - 9, Width - 9);
            if (selected || hover)
                using (var ring = Ui.Round(new RectangleF(1, 1, Width - 3, Width - 3), 14))
                using (var pen = new Pen(selected ? accent : Ui.Border, selected ? 3f : 1.5f)) g.DrawPath(pen, ring);
            using (var p = Ui.Round(box, 12))
            using (var b = new SolidBrush(side)) g.FillPath(b, p);
            if (side.GetBrightness() > 0.6f)
                using (var p = Ui.Round(box, 12))
                using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, p);
            float d = box.Width * 0.46f;
            g.FillEllipse(new SolidBrush(accent), box.X + (box.Width - d) / 2, box.Y + (box.Height - d) / 2, d, d);
            if (selected)
                using (var pen = new Pen(Color.White, 2.5f))
                {
                    float cx = box.X + box.Width / 2, cy = box.Y + box.Height / 2;
                    g.DrawLines(pen, new[] { new PointF(cx - 7, cy), new PointF(cx - 2, cy + 5), new PointF(cx + 7, cy - 5) });
                }
            if (Height > Width + 4)
                Ui.DrawText(g, Ui.ThemeNames[Index], Ui.Zf(selected ? Ui.Bold : Ui.Small), new Rectangle(0, Width, Width, Height - Width),
                    selected ? Ui.Text : Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
        }
    }

    // Color wheel: angle = hue, distance from the middle = how strong the color is.
    class ColorWheel : Control
    {
        public double Hue, Sat = 1, Val = 1;
        public event EventHandler Changing, Picked;
        Bitmap wheel;
        double wheelVal = -1;
        bool dragging;
        public ColorWheel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Cross;
        }
        public Color Value { get { return Ui.FromHsv(Hue, Sat, Val); } }
        public void SetColor(Color c) { Ui.ToHsv(c, out Hue, out Sat, out Val); Invalidate(); }

        void BuildWheel()
        {
            int d = Math.Min(Width, Height);
            if (wheel != null) wheel.Dispose();
            wheel = new Bitmap(d, d, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var data = wheel.LockBits(new Rectangle(0, 0, d, d), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var px = new int[d * d];
            double rad = d / 2.0 - 1, c = (d - 1) / 2.0;
            for (int y = 0; y < d; y++)
                for (int x = 0; x < d; x++)
                {
                    double dx = x - c, dy = y - c, dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist > rad + 1) continue;
                    double h = Math.Atan2(dy, dx) * 180 / Math.PI;
                    var col = Ui.FromHsv(h, Math.Min(1, dist / rad), Val);
                    int a = dist > rad ? (int)(255 * (rad + 1 - dist)) : 255;
                    px[y * d + x] = (a << 24) | (col.R << 16) | (col.G << 8) | col.B;
                }
            System.Runtime.InteropServices.Marshal.Copy(px, 0, data.Scan0, px.Length);
            wheel.UnlockBits(data);
            wheelVal = Val;
        }

        void Pick(Point p)
        {
            int d = Math.Min(Width, Height);
            double c = (d - 1) / 2.0, rad = d / 2.0 - 1, dx = p.X - c, dy = p.Y - c;
            Hue = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360;
            Sat = Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / rad);
            Invalidate();
            if (Changing != null) Changing(this, EventArgs.Empty);
        }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { dragging = true; Pick(e.Location); } base.OnMouseDown(e); }
        protected override void OnMouseMove(MouseEventArgs e) { if (dragging) Pick(e.Location); base.OnMouseMove(e); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging) { dragging = false; Pick(e.Location); if (Picked != null) Picked(this, EventArgs.Empty); }
            base.OnMouseUp(e);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (wheel == null || wheelVal != Val || wheel.Width != Math.Min(Width, Height)) BuildWheel();
            g.DrawImageUnscaled(wheel, 0, 0);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int d = wheel.Width;
            double c = (d - 1) / 2.0, rad = d / 2.0 - 1, a = Hue * Math.PI / 180;
            float mx = (float)(c + Math.Cos(a) * Sat * rad), my = (float)(c + Math.Sin(a) * Sat * rad);
            using (var b = new SolidBrush(Value)) g.FillEllipse(b, mx - 8, my - 8, 16, 16);
            using (var pen = new Pen(Color.White, 3f)) g.DrawEllipse(pen, mx - 8, my - 8, 16, 16);
            using (var pen = new Pen(Color.FromArgb(120, 0, 0, 0), 1f)) g.DrawEllipse(pen, mx - 9.5f, my - 9.5f, 19, 19);
        }
    }

    // Brightness bar for the color wheel: dark on the left, full color on the right.
    class BrightBar : Control
    {
        public ColorWheel Wheel;
        public event EventHandler Changing, Picked;
        public const double MinVal = 0.3;
        bool dragging;
        public BrightBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }
        void Pick(int x)
        {
            double f = Math.Max(0, Math.Min(1, (x - 10) / (double)(Width - 20)));
            Wheel.Val = MinVal + f * (1 - MinVal);
            Wheel.Invalidate(); Invalidate();
            if (Changing != null) Changing(this, EventArgs.Empty);
        }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { dragging = true; Pick(e.X); } base.OnMouseDown(e); }
        protected override void OnMouseMove(MouseEventArgs e) { if (dragging) Pick(e.X); base.OnMouseMove(e); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging) { dragging = false; Pick(e.X); if (Picked != null) Picked(this, EventArgs.Empty); }
            base.OnMouseUp(e);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (Wheel == null) return;
            var bar = new RectangleF(10, Height / 2f - 7, Width - 20, 14);
            using (var path = Ui.Round(bar, 7))
            using (var br = new System.Drawing.Drawing2D.LinearGradientBrush(new RectangleF(bar.X - 1, bar.Y, bar.Width + 2, bar.Height),
                       Ui.FromHsv(Wheel.Hue, Wheel.Sat, MinVal), Ui.FromHsv(Wheel.Hue, Wheel.Sat, 1), 0f))
            {
                g.FillPath(br, path);
                using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, path);
            }
            float x = (float)(10 + (Wheel.Val - MinVal) / (1 - MinVal) * (Width - 20)), cy = Height / 2f;
            using (var b = new SolidBrush(Wheel.Value)) g.FillEllipse(b, x - 9, cy - 9, 18, 18);
            using (var pen = new Pen(Color.White, 3f)) g.DrawEllipse(pen, x - 9, cy - 9, 18, 18);
            using (var pen = new Pen(Color.FromArgb(120, 0, 0, 0), 1f)) g.DrawEllipse(pen, x - 10.5f, cy - 10.5f, 21, 21);
        }
    }

    // Sidebar item: rounded highlight when selected.
    class NavButton : Button
    {
        bool hover, selected;
        public bool Selected { get { return selected; } set { selected = value; Invalidate(); } }
        public string Sub, Icon;
        public int Dot;            // 1 = connected (green), 2 = not connected (grey), 0 = none
        public bool Compact;       // icons-only sidebar
        public NavButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            Font = Ui.Nav;
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Ui.Sidebar);
            bool lightBar = Ui.Sidebar.GetBrightness() > 0.6f;
            var selBg = Ui.Mix(Ui.Sidebar, Ui.Accent, lightBar ? 0.14 : 0.2);
            if (selected || hover)
                using (var path = Ui.Round(new RectangleF(0, 0, Width - 1, Height - 1), 6))
                using (var b = new SolidBrush(selected ? selBg : Ui.SidebarHover))
                    g.FillPath(b, path);
            if (selected)
                using (var path = Ui.Round(new RectangleF(0, 10, 4, Height - 20), 2))
                using (var b = new SolidBrush(Ui.Accent))
                    g.FillPath(b, path);
            var fore = selected ? (lightBar ? Ui.SidebarTitle : Color.White) : Ui.SidebarText;
            if (Compact)
            {
                Ui.DrawText(g, string.IsNullOrEmpty(Icon) ? Text.Substring(0, 1) : Icon, Ui.Zf(string.IsNullOrEmpty(Icon) ? Font : Ui.IconFont), new Rectangle(0, 0, Width, Height),
                    selected ? (lightBar ? Ui.Accent : Ui.Mix(Ui.Accent, Color.White, 0.25)) : fore,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                if (Dot > 0)
                {
                    var cbg = selected ? selBg : hover ? Ui.SidebarHover : Ui.Sidebar;
                    var cdc = Dot == 1 ? Color.FromArgb(52, 211, 120) : Ui.Mix(Ui.SidebarText, cbg, 0.55);
                    using (var b = new SolidBrush(cdc)) g.FillEllipse(b, Width - 12, 7, 6, 6);
                }
                return;
            }
            int tx = 18;
            if (!string.IsNullOrEmpty(Icon))
            {
                Ui.DrawText(g, Icon, Ui.Zf(Ui.IconFont), new Rectangle(12, 0, 30, Height), selected ? (lightBar ? Ui.Accent : Ui.Mix(Ui.Accent, Color.White, 0.25)) : fore,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                tx = 48;
            }
            if (string.IsNullOrEmpty(Sub))
            {
                Ui.DrawText(g, Text, Ui.Zf(Font), new Rectangle(tx, 0, Width - tx - 2, Height), fore,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                return;
            }
            var bg = selected ? selBg : hover ? Ui.SidebarHover : Ui.Sidebar;
            if (Dot > 0)
            {
                var dc = Dot == 1 ? Color.FromArgb(52, 211, 120) : Ui.Mix(Ui.SidebarText, bg, 0.55);
                float dx = Width - 16, dy = Height / 2f - 9;
                if (Dot == 1) using (var glow = new SolidBrush(Color.FromArgb(70, dc))) g.FillEllipse(glow, dx - 4, dy - 4, 15, 15);
                using (var b = new SolidBrush(dc)) g.FillEllipse(b, dx, dy, 7, 7);
            }
            var subColor = Color.FromArgb((fore.R * 2 + bg.R) / 3, (fore.G * 2 + bg.G) / 3, (fore.B * 2 + bg.B) / 3);
            Ui.DrawText(g, Text, Ui.Zf(Font), new Rectangle(tx, 0, Width - tx - 6, Height / 2 + 2), fore,
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            Ui.DrawText(g, Sub, Ui.Zf(Ui.Small), new Rectangle(tx, Height / 2 + 2, Width - tx - 6, Height / 2 - 2), subColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    // A page tab inside one rounded bar, with an icon; the open tab is a tinted chip with a glowing edge.
    class TabButton : Button
    {
        bool hover, selected;
        public bool Selected { get { return selected; } set { selected = value; Invalidate(); } }
        public string Icon;
        public bool ShowIcon = true;
        public TabButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            Font = TabFont;
        }
        public static readonly Font TabFont = new Font("Segoe UI Semibold", 9F);
        static Font iconSmall;
        static Font IconSmall { get { return iconSmall ?? (iconSmall = new Font(Ui.IconFont.FontFamily, 9.5F)); } }
        public int WidthFor(bool icon) { return TextRenderer.MeasureText(Text, TabFont).Width + (icon && !string.IsNullOrEmpty(Icon) ? 40 : 22); }
        public static Color Track { get { return Ui.Mix(Ui.Page, Ui.ButtonBg, Ui.Dark ? 0.75 : 0.9); } }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var track = Track;
            g.Clear(track);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            if (selected || hover)
            {
                var r = new RectangleF(1, 1, Width - 2.5f, Height - 2.5f);
                using (var p = Ui.Round(r, Height / 2f - 1))
                {
                    var fill = selected ? Ui.Mix(track, Ui.Accent, Ui.Dark ? 0.3 : 0.18) : Ui.Mix(track, Ui.Text, 0.07);
                    using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                    if (selected) using (var pen = new Pen(Ui.Mix(track, Ui.Accent, 0.75), 1.2f)) g.DrawPath(pen, p);
                }
            }
            var fore = selected ? Ui.Text : hover ? Ui.Mix(Ui.Muted, Ui.Text, 0.6) : Ui.Muted;
            int tx = 0;
            if (ShowIcon && !string.IsNullOrEmpty(Icon))
            {
                var ic = selected ? Ui.Mix(Ui.Accent, Ui.Text, Ui.Dark ? 0.35 : 0.1) : fore;
                Ui.DrawText(g, Icon, Ui.Zf(IconSmall), new Rectangle(10, 0, 20, Height), ic,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                tx = 18;
            }
            Ui.DrawText(g, Text, Ui.Zf(Font), new Rectangle(tx, 0, Width - tx, Height), fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    // Drop-down list drawn to match the app (Windows draws the closed box with an old-style arrow).
    class FlatCombo : ComboBox
    {
        bool hover;
        public bool Changed { get; set; }   // shows the choice in the app color (used for remapped buttons)
        public FlatCombo()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            FlatStyle = FlatStyle.Flat;
            ItemHeight = 26;
            Cursor = Cursors.Hand;
            FontChanged += delegate { int h = (int)Math.Round(26 * Ui.Zoom); if (ItemHeight != h) ItemHeight = h; };
            BackColor = Ui.Input; ForeColor = Ui.Text;
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnSelectedIndexChanged(EventArgs e) { Invalidate(); base.OnSelectedIndexChanged(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnDropDownClosed(EventArgs e) { Invalidate(); base.OnDropDownClosed(e); }
        // Only the rounded box belongs to the control, so Windows' own square edge can't show around it.
        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); ClipToBox(); }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ClipToBox(); }
        void ClipToBox()
        {
            if (Width < 4 || Height < 4) return;
            using (var p = Ui.Round(new RectangleF(1, 1, Width - 2, Height - 2), 8)) Region = new Region(p);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || (e.State & DrawItemState.ComboBoxEdit) != 0) return;   // the closed box is drawn in WndProc
            bool sel = (e.State & DrawItemState.Selected) != 0;
            using (var b = new SolidBrush(sel ? Ui.Accent : Ui.Input)) e.Graphics.FillRectangle(b, e.Bounds);
            Ui.DrawText(e.Graphics, GetItemText(Items[e.Index]), Ui.Zf(Font), new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 10, e.Bounds.Height),
                sel ? Color.White : Ui.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            // WM_PAINT / WM_NCPAINT: draw our own box on top, over the whole window so no light Windows edge peeks out.
            if ((m.Msg == 0x000F || m.Msg == 0x0085) && IsHandleCreated)
            {
                IntPtr dc = GetWindowDC(Handle);
                if (dc == IntPtr.Zero) return;
                try { using (var g = Graphics.FromHdc(dc)) PaintBox(g); }
                finally { ReleaseDC(Handle, dc); }
            }
            // WM_PRINT / WM_PRINTCLIENT (DrawToBitmap, window previews): same box.
            else if ((m.Msg == 0x0317 || m.Msg == 0x0318) && m.WParam != IntPtr.Zero)
                using (var g = Graphics.FromHdc(m.WParam)) PaintBox(g);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetWindowDC(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        void PaintBox(Graphics g)
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Ui.Page)) g.FillRectangle(b, 0, 0, Width, Height);
            var fill = !Enabled ? Ui.Mix(Ui.Input, Ui.Page, 0.5) : hover || DroppedDown ? Ui.Mix(Ui.Input, Ui.Text, 0.06) : Ui.Input;
            var edge = Focused || DroppedDown ? Ui.Accent : Ui.Border;
            using (var p = Ui.Round(new RectangleF(1.5f, 1.5f, Width - 3.5f, Height - 3.5f), 8))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                using (var pen = new Pen(edge)) g.DrawPath(pen, p);
            }
            string text = SelectedIndex >= 0 ? GetItemText(SelectedItem) : "";
            var fore = !Enabled ? Ui.Muted : Changed ? Ui.Accent : Ui.Text;
            Ui.DrawText(g, text, Ui.Zf(Changed ? Ui.Bold : Font), new Rectangle(10, 0, Width - 38, Height), fore,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            float cx = Width - 17, cy = Height / 2f;
            using (var pen = new Pen(Enabled ? Ui.Muted : Ui.Border, 1.8f))
                g.DrawLines(pen, new[] { new PointF(cx - 5, cy - 2.5f), new PointF(cx, cy + 2.5f), new PointF(cx + 5, cy - 2.5f) });
        }
    }

    // A rounded card with a heading, to group settings.
    class CardPanel : Panel
    {
        public string Title { get; set; }
        public CardPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Surface;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            using (var p = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 12))
            {
                using (var b = new SolidBrush(BackColor)) g.FillPath(b, p);
                using (var pen = new Pen(Ui.ButtonBorder)) g.DrawPath(pen, p);
            }
            if (!string.IsNullOrEmpty(Title))
                Ui.DrawText(g, Title, Ui.Zf(Ui.Bold), new Point(14, 8), Ui.Text, TextFormatFlags.NoPrefix);
        }
    }

    // The rounded box Ui.Framed puts around a list or text box.
    class RoundFrame : Panel
    {
        public RoundFrame()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            using (var p = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 10))
            {
                using (var b = new SolidBrush(Ui.Input)) g.FillPath(b, p);
                using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, p);
            }
        }
    }

    // Picture of the connected controller for the Buttons tab. The look is picked from the controller's name
    // (StyleFor), with the body outline of its family: Xbox-shaped, DualSense-shaped or DualShock 4-shaped.
    // Buttons light up while pressed. On a DualSense Edge (Editable) clicking a button picks what it does.
    // Index 0-15 = the Edge's button table (see EdgeProfiles.Buttons); Map[i] = what button i does.
    // 16 Create/View, 17 Options/Menu, 18 home button, 19 touchpad or center button, 20 Fn L, 21 Fn R,
    // 22-23 the extra back buttons of controllers with four (shown, not changeable).
    class RemapPad : Control
    {
        public const int Xbox = 0, DualSense = 1, Edge = 2, DualShock4 = 3, Tarantula = 4, G7 = 5, Wolverine = 6;
        public int Style = Xbox;
        public string Caption;
        public bool Editable, Connected = true;
        public Pad.State State;
        public int Extra = -1;           // PsPad.Extra bits, -1 when unknown
        public byte[] Map = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        public event EventHandler MapChanged;
        int hover = -1;
        Rectangle[] spots;
        int spotsFor = -1;

        static readonly bool[] LeftSide = { true, true, true, true, false, false, false, false, false, false, false, true, true, true, true, false };
        static readonly Color[] SonyColors = { Color.FromArgb(225, 70, 80), Color.FromArgb(80, 130, 230), Color.FromArgb(215, 100, 170), Color.FromArgb(40, 170, 140) };
        static readonly Color[] XboxColors = { Color.FromArgb(220, 60, 60), Color.FromArgb(60, 170, 70), Color.FromArgb(40, 110, 230), Color.FromArgb(230, 180, 20) };

        // Body outlines, right half from the top middle round to the bottom middle (x from the middle, y down).
        static readonly int[] XboxBody = { 0, 72, 70, 68, 128, 64, 168, 80, 186, 112, 192, 160, 198, 220, 204, 282, 196, 322, 170, 342, 140, 336, 120, 302, 102, 276, 66, 262, 0, 264 };
        static readonly int[] SonyBody = { 0, 80, 76, 78, 140, 72, 174, 84, 188, 118, 196, 176, 208, 246, 216, 304, 202, 338, 172, 346, 148, 330, 130, 282, 110, 262, 60, 258, 0, 260 };
        static readonly int[] Ds4Body = { 0, 78, 84, 76, 150, 74, 176, 86, 186, 118, 188, 178, 192, 248, 192, 306, 174, 336, 148, 336, 130, 306, 118, 270, 92, 258, 0, 258 };

        // Which picture to use, from the name GearDeck shows for the controller.
        public static int StyleFor(string name, int fallback)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (n.Contains("edge")) return Edge;
            if (n.Contains("dualsense") || n.Contains("ps5")) return DualSense;
            if (n.Contains("dualshock") || n.Contains("ps4")) return DualShock4;
            if (n.Contains("tarantula")) return Tarantula;
            if (n.Contains("g7")) return G7;
            if (n.Contains("wolverine")) return Wolverine;
            if (n.Contains("gamesir")) return Tarantula;
            if (n.Contains("xbox")) return Xbox;
            return fallback;
        }

        public RemapPad()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetMap(byte[] map) { Map = (byte[])map.Clone(); Invalidate(); }

        bool SonyLabels { get { return Style == DualSense || Style == Edge || Style == DualShock4; } }
        bool Symmetric { get { return SonyLabels || Style == Tarantula; } }
        int[] Body { get { return Style == DualSense || Style == Edge ? SonyBody : Style == DualShock4 || Style == Tarantula ? Ds4Body : XboxBody; } }

        static Rectangle At(int cx, int cy, int w, int h) { return new Rectangle(cx - w / 2, cy - h / 2, w, h); }

        Rectangle[] Spots
        {
            get
            {
                if (spotsFor == Style) return spots;
                var s = new Rectangle[24];
                bool sym = Symmetric;
                // Symmetric (PlayStation-style): d-pad high on the left, both sticks low in the middle. Xbox-style: left stick high, d-pad low.
                int dx = sym ? 231 : 285, dy = sym ? 150 : 222;
                s[0] = At(dx, dy - 28, 24, 24); s[1] = At(dx + 28, dy, 24, 24); s[2] = At(dx, dy + 28, 24, 24); s[3] = At(dx - 28, dy, 24, 24);
                s[4] = At(463, 150, 28, 28); s[5] = At(430, 183, 28, 28); s[6] = At(397, 150, 28, 28); s[7] = At(430, 117, 28, 28);
                s[11] = new Rectangle(176, 44, 110, 22); s[12] = new Rectangle(176, 14, 110, 26);
                s[8] = new Rectangle(376, 44, 110, 22); s[9] = new Rectangle(376, 14, 110, 26);
                s[13] = sym ? At(285, 222, 48, 48) : At(231, 150, 48, 48);
                s[10] = At(377, 222, 48, 48);
                int bx = Body == SonyBody ? 174 : 160;      // middle of each grip
                if (Style == Wolverine)
                {
                    s[14] = At(331 - bx, 268, 52, 20); s[22] = At(331 - bx, 294, 52, 20);
                    s[15] = At(331 + bx, 268, 52, 20); s[23] = At(331 + bx, 294, 52, 20);
                }
                else if (Style == Edge || Style == Tarantula || Style == G7)
                {
                    s[14] = At(331 - bx, 282, 54, 22); s[15] = At(331 + bx, 282, 54, 22);
                }
                if (Style == Edge) { s[20] = At(311, 276, 34, 18); s[21] = At(351, 276, 34, 18); }
                if (sym)
                {
                    s[16] = At(266, 104, 20, 32); s[17] = At(396, 104, 20, 32); s[18] = At(331, 194, 24, 24);
                    s[19] = Style == Tarantula ? new Rectangle(295, 92, 72, 44) : new Rectangle(283, 86, 96, 62);
                }
                else { s[16] = At(300, 150, 38, 20); s[17] = At(362, 150, 38, 20); s[18] = At(331, 108, 32, 32); }
                spots = s; spotsFor = Style;
                return s;
            }
        }

        string Mark(int i)
        {
            bool ps = SonyLabels;
            switch (i)
            {
                case 0: return "\u25B2"; case 1: return "\u25B6"; case 2: return "\u25BC"; case 3: return "\u25C0";
                case 4: return ps ? "\u25CB" : "B"; case 5: return ps ? "\u2715" : "A"; case 6: return ps ? "\u25A1" : "X"; case 7: return ps ? "\u25B3" : "Y";
                case 8: return ps ? "R1" : "RB"; case 9: return ps ? "R2" : "RT"; case 10: return ps ? "R3" : "RS";
                case 11: return ps ? "L1" : "LB"; case 12: return ps ? "L2" : "LT"; case 13: return ps ? "L3" : "LS";
                case 14: return Style == Edge ? "Back L" : Style == Wolverine ? "Back 1" : "L4";
                case 15: return Style == Edge ? "Back R" : Style == Wolverine ? "Back 3" : "R4";
                case 22: return "Back 2"; case 23: return "Back 4";
                case 16: return ps ? (Style == DualShock4 ? "S" : "C") : Symmetric ? "\uE8A9" : "View";
                case 17: return ps ? "O" : Symmetric ? "\uE700" : "Menu";
                case 18: return ps ? "PS" : Symmetric ? "\uE80F" : "\uE7FC";
                case 20: return "Fn"; case 21: return "Fn";
            }
            return "";
        }

        bool IconMark(int i) { return !SonyLabels && (i == 18 || (Symmetric && (i == 16 || i == 17))); }

        bool Down(int i)
        {
            if (!Connected) return false;
            var p = State.Pad;
            int b = p.Buttons;
            switch (i)
            {
                case 0: return (b & Pad.Up) != 0; case 1: return (b & Pad.Right) != 0; case 2: return (b & Pad.Down) != 0; case 3: return (b & Pad.Left) != 0;
                case 4: return (b & Pad.B) != 0; case 5: return (b & Pad.A) != 0; case 6: return (b & Pad.X) != 0; case 7: return (b & Pad.Y) != 0;
                case 8: return (b & Pad.RB) != 0; case 9: return p.RT > 100; case 10: return (b & Pad.RS) != 0;
                case 11: return (b & Pad.LB) != 0; case 12: return p.LT > 100; case 13: return (b & Pad.LS) != 0;
                case 16: return (b & Pad.Back) != 0; case 17: return (b & Pad.Start) != 0;
            }
            if (Extra < 0) return false;
            switch (i)
            {
                case 14: return (Extra & 0x40) != 0; case 15: return (Extra & 0x80) != 0;
                case 18: return (Extra & 0x01) != 0; case 19: return (Extra & 0x02) != 0;
                case 20: return (Extra & 0x10) != 0; case 21: return (Extra & 0x20) != 0;
            }
            return false;
        }

        System.Drawing.Drawing2D.GraphicsPath BodyPath()
        {
            var b = Body;
            var pts = new List<PointF>();
            for (int k = 0; k < b.Length; k += 2) pts.Add(new PointF(331 + b[k], b[k + 1]));
            for (int k = b.Length - 4; k >= 2; k -= 2) pts.Add(new PointF(331 - b[k], b[k + 1]));   // mirror for the left half
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            path.AddClosedCurve(pts.ToArray(), 0.5f);
            return path;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (!Connected)
            {
                Ui.DrawText(g, "No controller found. Plug in your controller or turn it on.", Ui.Zf(Ui.Base), ClientRectangle, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            if (Ui.Zoom != 1f) g.ScaleTransform(Ui.Zoom, Ui.Zoom);
            using (var body = BodyPath())
            {
                using (var b = new SolidBrush(Ui.Surface)) g.FillPath(b, body);
                using (var pen = new Pen(Ui.Border, 1.6f)) g.DrawPath(pen, body);
            }
            var sp = Spots;
            if (Symmetric)
            {
                bool touch = Down(19);
                using (var p = Ui.Round(sp[19], 10))
                {
                    using (var b = new SolidBrush(touch ? Ui.Accent : Ui.Mix(Ui.Surface, Ui.Text, 0.05))) g.FillPath(b, p);
                    using (var pen = new Pen(Ui.ButtonBorder)) g.DrawPath(pen, p);
                }
                if (Style == DualShock4)      // light bar along the top of the touchpad
                    using (var b = new SolidBrush(Ui.Mix(Ui.Accent, Ui.Surface, 0.3))) g.FillRectangle(b, sp[19].X + 10, sp[19].Y - 6, sp[19].Width - 20, 3);
            }
            string name = !string.IsNullOrEmpty(Caption) ? Caption : Style == Edge ? "DualSense Edge" : Style == DualSense ? "DualSense" : Style == DualShock4 ? "DualShock 4" : "Xbox-style controller";
            Ui.DrawText(g, name, Ui.Zf(Ui.Small), new Rectangle(171, 302, 320, 22), Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            for (int i = 0; i < sp.Length; i++) if (i != 19 && sp[i].Width > 0) DrawSpot(g, i, sp[i]);
            if (Editable) { DrawTags(g, true); DrawTags(g, false); }
        }

        void DrawSpot(Graphics g, int i, Rectangle r)
        {
            bool down = Down(i), changed = Editable && i < 16 && Map[i] != i, hot = Editable && i < 16 && i == hover && Enabled;
            bool face = i >= 4 && i <= 7, stick = i == 10 || i == 13, round = face || stick || i == 18;
            Color faceColor = face ? (SonyLabels ? SonyColors[i - 4] : XboxColors[i - 4]) : Ui.ButtonText;
            Color edge = hot || changed ? Ui.Accent : face ? faceColor : Ui.Border;
            Color fill = down ? Ui.Accent : hot ? Ui.Mix(Ui.ButtonBg, Ui.Accent, 0.25) : changed ? Ui.AccentLight : Ui.ButtonBg;
            Color text = down ? Color.White : changed ? Ui.Accent : faceColor;
            if (!Enabled) { fill = Ui.Mix(fill, Ui.Surface, 0.5); text = Ui.Muted; }
            if (down) using (var glow = new SolidBrush(Ui.Mix(Ui.Accent, Ui.Surface, 0.6)))
                { var gr = r; gr.Inflate(4, 4); if (round) g.FillEllipse(glow, gr); else using (var p = Ui.Round(gr, Math.Min(10, gr.Height / 2f))) g.FillPath(glow, p); }
            using (var b = new SolidBrush(fill))
            using (var pen = new Pen(edge, hot || changed ? 2.2f : 1.4f))
            {
                if (round) { g.FillEllipse(b, r); g.DrawEllipse(pen, r); }
                else using (var p = Ui.Round(r, Math.Min(8, r.Height / 2f))) { g.FillPath(b, p); g.DrawPath(pen, p); }
            }
            if (stick)        // where the stick is pointing
            {
                var p = State.Pad;
                short sx = i == 13 ? p.LX : p.RX, sy = i == 13 ? p.LY : p.RY;
                float cx = r.X + r.Width / 2f + sx / 32767f * 13, cy = r.Y + r.Height / 2f - sy / 32767f * 13;
                using (var b = new SolidBrush(Ui.Mix(down ? Color.White : Ui.Accent, fill, 0.45))) g.FillEllipse(b, cx - 9, cy - 9, 18, 18);
            }
            // D-pad arrows and PlayStation shapes are drawn (font symbols come out uneven); letters stay text.
            if (i <= 3) { PadGlyph.Arrow(g, i, r, text); return; }
            if (face && SonyLabels) { PadGlyph.Shape(g, "oxst"[i - 4], r, text); return; }
            var font = IconMark(i) ? Ui.IconFont : face ? Ui.Bold : Ui.Small;
            Ui.DrawText(g, Mark(i), Ui.Zf(font), r, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        // Labels at the sides saying what each changed button now does.
        void DrawTags(Graphics g, bool left)
        {
            var sp = Spots;
            var list = Enumerable.Range(0, 16).Where(i => LeftSide[i] == left && Map[i] != i && sp[i].Width > 0).OrderBy(i => sp[i].Top + sp[i].Height / 2).ToList();
            int last = -100;
            foreach (int i in list)
            {
                var r = sp[i];
                int cy = r.Top + r.Height / 2, y = Math.Max(cy - 11, last + 26);
                last = y;
                var tag = new Rectangle(left ? 2 : 548, y, 112, 22);
                using (var pen = new Pen(Ui.Accent, 1.3f))
                    g.DrawLine(pen, left ? tag.Right : tag.Left, y + 11, left ? r.Left - 2 : r.Right + 2, cy);
                using (var p = Ui.Round(tag, 11))
                {
                    using (var b = new SolidBrush(Ui.AccentLight)) g.FillPath(b, p);
                    using (var pen = new Pen(Ui.Accent)) g.DrawPath(pen, p);
                }
                Ui.DrawText(g, "\u2192 " + EdgeProfiles.Buttons[Map[i]], Ui.Zf(Ui.Small), tag, Ui.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }

        int HitTest(Point p)
        {
            if (!Editable) return -1;
            p = new Point((int)(p.X / Ui.Zoom), (int)(p.Y / Ui.Zoom));
            var sp = Spots;
            for (int i = 0; i < 16; i++) { var r = sp[i]; if (r.Width == 0) continue; r.Inflate(3, 3); if (r.Contains(p)) return i; }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 && Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) { if (hover >= 0) { hover = -1; Invalidate(); } base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int i = HitTest(e.Location);
            if (i < 0 || !Enabled) return;
            var r = Ui.Zr(Spots[i]);
            ShowMapMenu(this, LeftSide[i] ? new Point(r.Right + 6, r.Top) : new Point(-(r.Left - 6), r.Top), Map, i, () => { Invalidate(); RaiseMapChanged(); });
        }

        public void RaiseMapChanged() { if (MapChanged != null) MapChanged(this, EventArgs.Empty); }

        // Names of the buttons held down right now, for example "A + LB".
        public string PressedText()
        {
            if (!Connected) return "Not connected";
            bool ps = SonyLabels;
            var names = new List<string>();
            for (int i = 0; i < 24; i++)
            {
                if (!Down(i)) continue;
                string n;
                switch (i)
                {
                    case 0: n = "Up"; break; case 1: n = "Right"; break; case 2: n = "Down"; break; case 3: n = "Left"; break;
                    case 4: n = ps ? "Circle" : "B"; break; case 5: n = ps ? "Cross" : "A"; break; case 6: n = ps ? "Square" : "X"; break; case 7: n = ps ? "Triangle" : "Y"; break;
                    case 16: n = ps ? (Style == DualShock4 ? "Share" : "Create") : "View"; break;
                    case 17: n = ps ? "Options" : "Menu"; break;
                    case 18: n = ps ? "PS" : "Home"; break;
                    case 19: n = "Touchpad"; break;
                    case 20: n = "Fn L"; break; case 21: n = "Fn R"; break;
                    default: n = Mark(i); break;
                }
                names.Add(n);
            }
            return names.Count == 0 ? "Press any button to test it" : "Pressed: " + string.Join(" + ", names);
        }

        // Menu of what button i can do. A negative at.X means "right edge here": the menu opens to the left.
        public static void ShowMapMenu(Control owner, Point at, byte[] map, int i, Action changed)
        {
            var menu = new ContextMenuStrip { Renderer = new MenuLook(), ShowImageMargin = false, ShowCheckMargin = true, Font = Ui.Base };
            menu.Items.Add(new ToolStripLabel(EdgeProfiles.Buttons[i] + " does:") { Font = Ui.Bold, ForeColor = Ui.Muted });
            var values = new List<int>();
            if (i >= 14) values.Add(i);
            for (int v = 0; v < 14; v++) values.Add(v);
            foreach (int v in values)
            {
                int val = v, idx = i;
                string name = i >= 14 && v == i ? "Nothing" : v == i ? EdgeProfiles.Buttons[v] + " (normal)" : EdgeProfiles.Buttons[v];
                var item = new ToolStripMenuItem(name) { Checked = map[i] == v };
                item.Click += delegate { map[idx] = (byte)val; changed(); };
                menu.Items.Add(item);
            }
            menu.Closed += delegate { owner.BeginInvoke(new Action(menu.Dispose)); };
            if (at.X < 0) at = new Point(Math.Max(0, -at.X - menu.PreferredSize.Width), at.Y);
            menu.Show(owner, at);
        }
    }

    // Real pictures of controllers, read from the makers' own apps when they are installed on this PC
    // (GameSir Connect, PlayStation Accessories). Nothing is copied into GearDeck; without those apps the drawing is used.
    static class PadPhotos
    {
        static readonly Dictionary<string, Image> cache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);

        public static Image For(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            Image img;
            if (cache.TryGetValue(name, out img)) return img;
            try { img = Load(name.ToLowerInvariant()); } catch { img = null; }
            cache[name] = img;
            return img;
        }

        static Image Load(string n)
        {
            if (n.Contains("edge"))
                return FromFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Sony\PlayStationAccessories\Assets\Images\Illustrations\pic_welcome_dualsense_edge.png"));
            string gs = null;
            if (n.Contains("tarantula")) gs = n.Contains("pro") ? "T3Pro.png" : n.Contains("lite") ? "T3Lite-White.png" : "T3CE.png";
            else if (n.Contains("g7")) gs = Regex.IsMatch(n, @"g7\s*se\b") ? "G7se.png" : n.Contains("pro") ? "G7ProCE.png" : "G7.png";
            else if (n.Contains("k2")) gs = "K2_8K.png";
            else if (n.Contains("k1")) gs = "K1.png";
            else if (n.Contains("t7")) gs = "T7.png";
            else if (n.Contains("x7")) gs = "X7.png";
            if (gs == null) return null;
            return FromAsar(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\GameSir Connect\resources\app.asar"), gs);
        }

        static Image FromFile(string path)
        {
            if (!File.Exists(path)) return null;
            using (var ms = new MemoryStream(File.ReadAllBytes(path)))
            using (var tmp = Image.FromStream(ms)) return new Bitmap(tmp);
        }

        // An .asar file is a header (JSON list of files with size and offset) followed by the files.
        static Image FromAsar(string asar, string file)
        {
            if (!File.Exists(asar)) return null;
            using (var fs = File.OpenRead(asar))
            using (var br = new BinaryReader(fs))
            {
                br.ReadUInt32(); uint headerSize = br.ReadUInt32(); br.ReadUInt32(); uint jsonLen = br.ReadUInt32();
                if (jsonLen > 50000000) return null;
                string json = Encoding.UTF8.GetString(br.ReadBytes((int)jsonLen));
                var m = Regex.Match(json, "\"" + Regex.Escape(file) + "\":\\{\"size\":(\\d+),\"offset\":\"(\\d+)\"");
                if (!m.Success) return null;
                int size = int.Parse(m.Groups[1].Value);
                if (size <= 0 || size > 20000000) return null;
                fs.Position = 8 + (long)headerSize + long.Parse(m.Groups[2].Value);
                using (var ms = new MemoryStream(br.ReadBytes(size)))
                using (var tmp = Image.FromStream(ms)) return new Bitmap(tmp);
            }
        }
    }

    // Card with a controller's picture, a soft glow in its own color, its name and a line of text.
    class PadCard : Control
    {
        static readonly Font TitleFont = new Font("Segoe UI", 15F, FontStyle.Bold);
        Image photo;
        Color glow = Color.Empty;
        public string Title, Sub;
        public Image Photo
        {
            get { return photo; }
            set { if (photo == value) return; photo = value; glow = Color.Empty; Invalidate(); }
        }
        public PadCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        // Average color of the picture, for the glow behind it.
        static Color MainColor(Image img)
        {
            var bmp = img as Bitmap;
            if (bmp == null) return Ui.Accent;
            long r = 0, g = 0, b = 0, n = 0;
            int step = Math.Max(1, Math.Min(bmp.Width, bmp.Height) / 40);
            for (int y = 0; y < bmp.Height; y += step)
                for (int x = 0; x < bmp.Width; x += step)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.A < 200) continue;
                    r += c.R; g += c.G; b += c.B; n++;
                }
            if (n == 0) return Ui.Accent;
            var avg = Color.FromArgb((int)(r / n), (int)(g / n), (int)(b / n));
            return avg.GetSaturation() < 0.2f ? Ui.Accent : avg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            using (var p = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 16))
            {
                using (var b = new SolidBrush(Ui.Surface)) g.FillPath(b, p);
                using (var pen = new Pen(Ui.ButtonBorder)) g.DrawPath(pen, p);
            }
            int textH = (int)(66 * Ui.Zoom), ph = Height - textH - 16;
            if (photo != null && ph > 20)
            {
                if (glow.IsEmpty) glow = MainColor(photo);
                float cx = Width / 2f, cy = 10 + ph / 2f, rad = ph * 0.62f;
                using (var path = new System.Drawing.Drawing2D.GraphicsPath())
                {
                    path.AddEllipse(cx - rad * 1.25f, cy - rad, rad * 2.5f, rad * 2);
                    using (var br = new System.Drawing.Drawing2D.PathGradientBrush(path)
                    {
                        CenterColor = Color.FromArgb(Ui.Dark ? 110 : 70, glow),
                        SurroundColors = new[] { Color.FromArgb(0, glow) }
                    })
                        g.FillPath(br, path);
                }
                using (var pen = new Pen(Color.FromArgb(60, glow), 1.2f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot })
                    g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2, rad * 2);
                float scale = Math.Min((Width - 80f) / photo.Width, (float)ph / photo.Height);
                float w = photo.Width * scale, h = photo.Height * scale;
                g.DrawImage(photo, cx - w / 2, cy - h / 2, w, h);
            }
            Ui.DrawText(g, Title ?? "", Ui.Zf(TitleFont), new Rectangle(10, Height - textH - 4, Width - 20, (int)(34 * Ui.Zoom)), Ui.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            Ui.DrawText(g, Sub ?? "", Ui.Zf(Ui.Small), new Rectangle(10, Height - (int)(34 * Ui.Zoom), Width - 20, (int)(24 * Ui.Zoom)), Ui.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    // DualSense Edge buttons as small tiles under the picture: each shows what the button does; click to change it.
    class RemapChips : Control
    {
        public RemapPad Pad;           // holds the button table
        int hover = -1;
        static readonly int[] Order = { 0, 1, 2, 3, 11, 12, 13, 14, 4, 5, 6, 7, 8, 9, 10, 15 };
        static readonly Font DoesFont = new Font("Segoe UI Semibold", 9.5F);
        public RemapChips()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        Rectangle Chip(int k)
        {
            int w = (Width - 3 * 10) / 4, h = (Height - 3 * 10) / 4;
            return new Rectangle((k % 4) * (w + 10), (k / 4) * (h + 10), w, h);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (Pad == null) return;
            for (int k = 0; k < 16; k++)
            {
                int i = Order[k];
                var r = Chip(k);
                bool changed = Pad.Map[i] != i, hot = k == hover && Enabled;
                using (var p = Ui.Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), 8))
                {
                    using (var b = new SolidBrush(changed ? Ui.AccentLight : hot ? Ui.Mix(Ui.ButtonBg, Ui.Accent, 0.2) : Ui.ButtonBg)) g.FillPath(b, p);
                    using (var pen = new Pen(changed || hot ? Ui.Accent : Ui.ButtonBorder, changed || hot ? 1.8f : 1f)) g.DrawPath(pen, p);
                }
                string does = !changed ? "normal" : i >= 14 && Pad.Map[i] == i ? "Nothing" : EdgeProfiles.Buttons[Pad.Map[i]];
                // Two lines of the same small size, so a long "-> D-pad Left" stays inside its tile.
                Ui.DrawText(g, EdgeProfiles.Buttons[i], Ui.Zf(Ui.Small), new Rectangle(r.X + 10, r.Y + 1, r.Width - 16, r.Height / 2), Enabled ? Ui.Muted : Ui.Border,
                    TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                Ui.DrawText(g, (changed ? "\u2192 " : "") + does, Ui.Zf(changed ? DoesFont : Ui.Small), new Rectangle(r.X + 10, r.Y + r.Height / 2, r.Width - 16, r.Height / 2 - 1),
                    !Enabled ? Ui.Muted : changed ? Ui.Accent : Ui.Text, TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }
        int Hit(Point p) { for (int k = 0; k < 16; k++) if (Chip(k).Contains(p)) return k; return -1; }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 && Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) { if (hover >= 0) { hover = -1; Invalidate(); } base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int k = Hit(e.Location);
            if (k < 0 || !Enabled || Pad == null) return;
            var r = Chip(k);
            RemapPad.ShowMapMenu(this, new Point(r.X, r.Bottom + 2), Pad.Map, Order[k], () => { Invalidate(); Pad.Invalidate(); Pad.RaiseMapChanged(); });
        }
    }

    // GameSir buttons as tiles (5 across): each shows what the button does; click to change it.
    class GsChips : Control
    {
        public GsSettings Settings;
        public event EventHandler Changed;
        int hover = -1;
        static readonly int[] Base = { 8, 9, 10, 11, 4, 5, 18, 19, 16, 17, 0, 1, 2, 3, 6, 7, 13, 14, 12, 15 };
        // With C1-C4 and T1-T3 (Tarantula CE): 7 across, so all 27 fit in the same space.
        static readonly int[] WithExtras = { 8, 9, 10, 11, 4, 5, 18, 19, 16, 17, 20, 21, 22, 23, 24, 25, 26, 0, 1, 2, 3, 6, 7, 13, 14, 12, 15 };
        bool Extras { get { return Settings != null && Settings.Has[GsSettings.C1]; } }
        int[] Order { get { return Extras ? WithExtras : Base; } }
        public GsChips()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        Rectangle Chip(int k)
        {
            int cols = Extras ? 7 : 5, gap = Extras ? 6 : 8;
            int w = (Width - (cols - 1) * gap) / cols, h = (Height - 3 * 6) / 4;
            return new Rectangle((k % cols) * (w + gap), (k / cols) * (h + 6), w, h);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (Settings == null) return;
            for (int k = 0; k < Order.Length; k++)
            {
                int i = Order[k];
                var r = Chip(k);
                bool has = Settings.Has[i], changed = has && Settings.IsChanged(i), hot = k == hover && Enabled && has;
                using (var p = Ui.Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), 8))
                {
                    using (var b = new SolidBrush(!has ? Ui.Mix(Ui.ButtonBg, Ui.Page, 0.5) : changed ? Ui.AccentLight : hot ? Ui.Mix(Ui.ButtonBg, Ui.Accent, 0.2) : Ui.ButtonBg)) g.FillPath(b, p);
                    using (var pen = new Pen(changed || hot ? Ui.Accent : Ui.ButtonBorder, changed || hot ? 1.8f : 1f)) g.DrawPath(pen, p);
                }
                string does = !has ? "not here" : Settings.Does(i);
                Ui.DrawText(g, GsSettings.Slots[i], Ui.Zf(Ui.Small), new Rectangle(r.X + 10, r.Y + 2, r.Width - 14, r.Height / 2), Enabled && has ? Ui.Muted : Ui.Border,
                    TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                Ui.DrawText(g, (changed ? "\u2192 " : "") + does, Ui.Zf(changed ? Ui.Bold : Ui.Small), new Rectangle(r.X + 10, r.Y + r.Height / 2, r.Width - 14, r.Height / 2 - 2),
                    !Enabled || !has ? Ui.Muted : changed ? Ui.Accent : Ui.Text, TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }
        int Hit(Point p) { for (int k = 0; k < Order.Length; k++) if (Chip(k).Contains(p)) return k; return -1; }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 && Enabled && Settings != null && Settings.Has[Order[h]] ? Cursors.Hand : Cursors.Default; Invalidate(); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) { if (hover >= 0) { hover = -1; Invalidate(); } base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int k = Hit(e.Location);
            if (k < 0 || !Enabled || Settings == null || !Settings.Has[Order[k]]) return;
            int slot = Order[k];
            var r = Chip(k);
            var menu = new ContextMenuStrip { Renderer = new MenuLook(), ShowImageMargin = false, ShowCheckMargin = true, Font = Ui.Base };
            menu.Items.Add(new ToolStripLabel(GsSettings.Slots[slot] + " does:") { Font = Ui.Bold, ForeColor = Ui.Muted });
            var values = new List<int> { 0 };
            foreach (int t in GsSettings.Targets) if (t != GsSettings.OwnCode(slot)) values.Add(t);
            if (!GsSettings.IsExtra(slot)) values.Add(GsSettings.Nothing);
            foreach (int v in values)
            {
                int val = v;
                string name = v == 0 ? (GsSettings.IsExtra(slot) ? "Nothing" : GsSettings.Slots[slot] + " (normal)") : GsSettings.CodeName(v);
                var item = new ToolStripMenuItem(name) { Checked = Settings.Map[slot] == v };
                item.Click += delegate { Settings.Map[slot] = val; Invalidate(); if (Changed != null) Changed(this, EventArgs.Empty); };
                menu.Items.Add(item);
            }
            menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
            menu.Show(this, new Point(r.X, r.Bottom + 2));
        }
    }

    // Menus in the app's colors.
    class MenuLook : ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { using (var b = new SolidBrush(Ui.Input)) e.Graphics.FillRectangle(b, e.AffectedBounds); }
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { using (var b = new SolidBrush(Ui.Input)) e.Graphics.FillRectangle(b, e.AffectedBounds); }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { using (var p = new Pen(Ui.Border)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1); }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            using (var b = new SolidBrush(e.Item.Selected && e.Item.Enabled ? Ui.Accent : Ui.Input)) e.Graphics.FillRectangle(b, 2, 0, e.Item.Width - 4, e.Item.Height);
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item is ToolStripMenuItem) e.TextColor = e.Item.Selected ? Color.White : Ui.Text;
            base.OnRenderItemText(e);
        }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float cx = e.ImageRectangle.X + e.ImageRectangle.Width / 2f, cy = e.ImageRectangle.Y + e.ImageRectangle.Height / 2f;
            using (var pen = new Pen(e.Item.Selected ? Color.White : Ui.Accent, 2f))
                g.DrawLines(pen, new[] { new PointF(cx - 5, cy), new PointF(cx - 1.5f, cy + 3.5f), new PointF(cx + 5, cy - 4) });
        }
    }

    // On/off switch that looks like the Windows 11 toggle.
    class ToggleSwitch : CheckBox
    {
        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AutoSize = false;
            Cursor = Cursors.Hand;
        }
        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            float h = Math.Min(Height - 4, Font.Height);
            float w = h * 2f;
            float y = (Height - h) / 2f;
            var track = new RectangleF(1, y, w, h);
            Color on = Enabled ? Ui.Accent : Ui.Mix(Ui.Accent, Ui.Page, 0.55);
            Color off = Enabled ? Ui.ToggleOff : Ui.ToggleOffDisabled;
            using (var p = Ui.Round(track, h / 2f))
            using (var b = new SolidBrush(Checked ? on : off))
                g.FillPath(b, p);
            float k = h - 6;
            float kx = Checked ? track.Right - k - 3 : track.X + 3;
            g.FillEllipse(Brushes.White, kx, y + 3, k, k);
            Ui.DrawText(g, Text, Ui.Zf(Font), new Rectangle((int)(w + 12), 0, Width - (int)w - 12, Height), Enabled ? ForeColor : Ui.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    // A label drawn off-screen first, so text that changes several times a second doesn't blink.
    class SmoothLabel : Label
    {
        public SmoothLabel() { DoubleBuffered = true; }
        // Setting the same text or color again does nothing (no repaint).
        public override string Text { get { return base.Text; } set { if (base.Text != (value ?? "")) base.Text = value; } }
        public override Color ForeColor { get { return base.ForeColor; } set { if (base.ForeColor != value) base.ForeColor = value; } }
    }

    // A big, easy-to-see checkbox drawn in the app's colors. It never takes focus, so a scrolling list doesn't jump when you click it.
    class TickBox : CheckBox
    {
        public TickBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            AutoSize = false;
            Cursor = Cursors.Hand;
        }
        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            float s = Math.Min(Height - 4, Font.Height + 2);
            var box = new RectangleF(2, (Height - s) / 2f, s, s);
            using (var p = Ui.Round(box, 4))
            {
                if (Checked) using (var b = new SolidBrush(Enabled ? Ui.Accent : Ui.Mix(Ui.Accent, Ui.Page, 0.55))) g.FillPath(b, p);
                else using (var pen = new Pen(Ui.Muted, 1.6f)) g.DrawPath(pen, p);
            }
            if (Checked)
                using (var pen = new Pen(Color.White, Math.Max(2f, s / 8f)) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                    g.DrawLines(pen, new[] { new PointF(box.X + s * 0.24f, box.Y + s * 0.52f), new PointF(box.X + s * 0.43f, box.Y + s * 0.70f), new PointF(box.X + s * 0.77f, box.Y + s * 0.32f) });
            Ui.DrawText(g, Text, Ui.Zf(Font), new Rectangle((int)(s + 12), 0, Width - (int)s - 12, Height), Enabled ? (Checked ? ForeColor : Ui.Muted) : Ui.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    // Number box with - and + buttons. Replaces NumericUpDown, which Windows always draws white.
    class NumberBox : Panel
    {
        readonly TextBox box;
        readonly RoundButton less, more;
        decimal min, max = 100, val, step = 1;
        public event EventHandler ValueChanged;

        public NumberBox()
        {
            Height = 32;
            BackColor = Ui.Input;
            box = new TextBox { BorderStyle = BorderStyle.None, Font = Ui.Base, BackColor = Ui.Input, ForeColor = Ui.Text, TextAlign = HorizontalAlignment.Left };
            less = new RoundButton { Text = "−", Font = Ui.Bold, BackColor = Ui.ButtonBg, ForeColor = Ui.ButtonText, TabStop = false };
            more = new RoundButton { Text = "+", Font = Ui.Bold, BackColor = Ui.ButtonBg, ForeColor = Ui.ButtonText, TabStop = false };
            less.FlatAppearance.BorderColor = Ui.ButtonBorder;
            more.FlatAppearance.BorderColor = Ui.ButtonBorder;
            Controls.AddRange(new Control[] { box, less, more });
            less.Click += delegate { Commit(); Value = val - step; };
            more.Click += delegate { Commit(); Value = val + step; };
            box.Leave += delegate { Commit(); };
            box.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { Commit(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Up) { Commit(); Value = val + step; e.Handled = true; }
                else if (e.KeyCode == Keys.Down) { Commit(); Value = val - step; e.Handled = true; }
            };
            box.MouseWheel += (s, e) => { Commit(); Value = val + (e.Delta > 0 ? step : -step); };
            ShowValue();
        }

        public decimal Minimum { get { return min; } set { min = value; if (max < min) max = min; Value = val; } }
        public decimal Maximum { get { return max; } set { max = value; if (min > max) min = max; Value = val; } }
        public decimal Increment { get { return step; } set { step = value; } }
        int decimals;
        string suffix = "";
        public int Decimals { get { return decimals; } set { decimals = value; ShowValue(); } }
        public string Suffix { get { return suffix; } set { suffix = value ?? ""; ShowValue(); } }
        public decimal Value
        {
            get { return val; }
            set
            {
                decimal v = Math.Max(min, Math.Min(max, value));
                bool changed = v != val;
                val = v;
                ShowValue();
                if (changed && ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        void Commit()
        {
            decimal v;
            string s = box.Text;
            if (suffix.Trim().Length > 0) s = s.Replace(suffix.Trim(), "");
            if (decimal.TryParse(s.Trim(), out v)) Value = Math.Round(v, decimals);
            else ShowValue();
        }

        void ShowValue() { if (box != null) box.Text = val.ToString(decimals > 0 ? "0." + new string('0', decimals) : "0") + suffix; }

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (box == null) return;
            int b = Height - 6;
            box.SetBounds(8, (Height - box.PreferredHeight) / 2, Math.Max(20, Width - 2 * b - 18), box.PreferredHeight);
            less.SetBounds(Width - 2 * b - 6, 3, b, b);
            more.SetBounds(Width - b - 3, 3, b, b);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Enabled ? Ui.Border : Ui.Gray))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        // Called when the light/dark colors change.
        public void Restyle()
        {
            BackColor = Ui.Input;
            box.BackColor = Ui.Input;
            box.ForeColor = Ui.Text;
            foreach (var btn in new[] { less, more })
            {
                btn.BackColor = Ui.ButtonBg; btn.ForeColor = Ui.ButtonText; btn.FlatAppearance.BorderColor = Ui.ButtonBorder;
            }
            Invalidate(true);
        }
    }
    // Controller symbols drawn as shapes, so they're even and centered at any size.
    static class PadGlyph
    {
        // A filled arrow in the middle of r. dir 0 up, 1 right, 2 down, 3 left.
        public static void Arrow(Graphics g, int dir, RectangleF r, Color c)
        {
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, s = Math.Min(r.Width, r.Height) * 0.2f;
            PointF[] t;
            switch (dir)
            {
                case 0: t = new[] { new PointF(cx, cy - s), new PointF(cx + s, cy + s * 0.7f), new PointF(cx - s, cy + s * 0.7f) }; break;
                case 1: t = new[] { new PointF(cx + s, cy), new PointF(cx - s * 0.7f, cy + s), new PointF(cx - s * 0.7f, cy - s) }; break;
                case 2: t = new[] { new PointF(cx, cy + s), new PointF(cx - s, cy - s * 0.7f), new PointF(cx + s, cy - s * 0.7f) }; break;
                default: t = new[] { new PointF(cx - s, cy), new PointF(cx + s * 0.7f, cy - s), new PointF(cx + s * 0.7f, cy + s) }; break;
            }
            var old = g.SmoothingMode; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(c)) g.FillPolygon(b, t);
            g.SmoothingMode = old;
        }

        // A PlayStation shape in the middle of r: t triangle, o circle, x cross, s square.
        public static void Shape(Graphics g, char sym, RectangleF r, Color c)
        {
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, k = Math.Min(r.Width, r.Height) * 0.22f;
            var old = g.SmoothingMode; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen = new Pen(c, Math.Max(1.6f, k * 0.34f)) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round, StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                switch (sym)
                {
                    case 't': g.DrawPolygon(pen, new[] { new PointF(cx, cy - k), new PointF(cx + k, cy + k * 0.75f), new PointF(cx - k, cy + k * 0.75f) }); break;
                    case 'o': g.DrawEllipse(pen, cx - k, cy - k, k * 2, k * 2); break;
                    case 'x': g.DrawLine(pen, cx - k * 0.85f, cy - k * 0.85f, cx + k * 0.85f, cy + k * 0.85f); g.DrawLine(pen, cx + k * 0.85f, cy - k * 0.85f, cx - k * 0.85f, cy + k * 0.85f); break;
                    case 's': g.DrawRectangle(pen, cx - k * 0.85f, cy - k * 0.85f, k * 1.7f, k * 1.7f); break;
                }
            g.SmoothingMode = old;
        }
    }

    // Xbox-style controllers (GameSir in PC / Xbox mode) through Windows' XInput.
    static class Pad
    {
        public const int Up = 0x1, Down = 0x2, Left = 0x4, Right = 0x8, Start = 0x10, Back = 0x20, LS = 0x40, RS = 0x80,
            LB = 0x100, RB = 0x200, A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000;
        [StructLayout(LayoutKind.Sequential)] public struct Gamepad { public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY; }
        [StructLayout(LayoutKind.Sequential)] public struct State { public uint Packet; public Gamepad Pad; }
        [StructLayout(LayoutKind.Sequential)] public struct Vibration { public ushort Left, Right; }
        [StructLayout(LayoutKind.Sequential)] public struct Battery { public byte Type, Level; }
        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")] public static extern int GetState(int index, out State s);
        [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")] public static extern int SetState(int index, ref Vibration v);
        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")] public static extern int GetBattery(int index, byte devType, out Battery b);

        // Reads the controller as fast as possible and counts new readings (packet numbers) per second.
        public static double MeasureChanges(int slot, int ms, List<double> windows, out int calls)
        {
            calls = 0;
            State s;
            if (GetState(slot, out s) != 0) return -1;
            uint last = s.Packet;
            long total = 0, win = 0;
            var sw = Stopwatch.StartNew();
            long winLen = Stopwatch.Frequency / 10, winEnd = winLen;
            while (sw.ElapsedMilliseconds < ms)
            {
                if (GetState(slot, out s) != 0) return -1;
                calls++;
                uint d = unchecked(s.Packet - last);
                if (d > 0 && d < 100000) { total += d; win += d; }
                last = s.Packet;
                long now = sw.ElapsedTicks;
                if (now >= winEnd) { windows.Add(win * 10.0); win = 0; winEnd += winLen; }
            }
            return total * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds);
        }
        // Is a GameSir controller (USB maker id 3537) plugged in?
        public static bool GameSirPresent()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
                    if (k != null) foreach (var n in k.GetSubKeyNames()) if (n.StartsWith("VID_3537", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }
    }

    // Bars for the controller polling rate test: one bar per tenth of a second, plus a line for the set rate.
    class RateChart : Control
    {
        public List<double> Values;
        public double Target;
        public RateChart()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            var area = new Rectangle(0, 0, Width - 1, Height - 20);
            using (var b = new SolidBrush(Ui.ButtonBg)) g.FillRectangle(b, area);
            using (var pen = new Pen(Ui.ButtonBorder)) g.DrawRectangle(pen, area);
            if (Values == null || Values.Count == 0)
            {
                Ui.DrawText(g, "Results show here", Ui.Zf(Ui.Base), area, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            double top = Math.Max(Target, Values.Max()) * 1.1;
            if (top <= 0) top = 1;
            float w = (area.Width - 8) / (float)Values.Count;
            using (var b = new SolidBrush(Ui.Accent))
                for (int i = 0; i < Values.Count; i++)
                {
                    float h = (float)(Values[i] / top * (area.Height - 8));
                    g.FillRectangle(b, area.X + 4 + i * w + 1, area.Bottom - 4 - h, Math.Max(1, w - 2), h);
                }
            if (Target > 0)
            {
                float y = (float)(area.Bottom - 4 - Target / top * (area.Height - 8));
                using (var pen = new Pen(Ui.Muted, 1.5f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash }) g.DrawLine(pen, area.X + 2, y, area.Right - 2, y);
                Ui.DrawText(g, "Set: " + Target + " Hz", Ui.Zf(Ui.Small), new Point(area.X + 6, (int)y - 18), Ui.Muted);
            }
            Ui.DrawText(g, "0 s", Ui.Zf(Ui.Small), new Point(0, Height - 18), Ui.Muted);
            Ui.DrawText(g, "3 s", Ui.Zf(Ui.Small), new Rectangle(0, Height - 18, Width, 18), Ui.Muted, TextFormatFlags.Right);
        }
    }

    // Counts the input reports any HID game controller sends (PlayStation, Switch and others).
    static class HidRate
    {
        public static double Measure(string path, int ms, List<double> windows)
        {
            Hid.HIDP_CAPS caps;
            if (!Hid.GetCaps(path, out caps) || caps.InputReportByteLength == 0) return -1;
            var h = Native.CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);   // read only, shared
            if (h.IsInvalid) { h.Dispose(); return -1; }
            try { Hid.HidD_SetNumInputBuffers(h, 512); } catch { }
            using (var fs = new FileStream(h, FileAccess.Read, 1, true))
            {
                var buf = new byte[caps.InputReportByteLength];
                var sw = Stopwatch.StartNew();
                long winLen = Stopwatch.Frequency / 10, winEnd = winLen;
                long first = -1, last = 0;
                int count = 0, win = 0;
                IAsyncResult pending = null;
                while (sw.ElapsedMilliseconds < ms)
                {
                    if (pending == null) pending = fs.BeginRead(buf, 0, buf.Length, null, null);
                    if (pending.AsyncWaitHandle.WaitOne(50))
                    {
                        int n;
                        try { n = fs.EndRead(pending); } catch { return -1; }
                        pending = null;
                        if (n <= 0) continue;
                        long now = sw.ElapsedTicks;
                        if (first < 0) first = now;
                        last = now;
                        count++; win++;
                    }
                    while (sw.ElapsedTicks >= winEnd) { windows.Add(win * 10.0); win = 0; winEnd += winLen; }
                }
                if (count < 2) return 0;
                return (count - 1) / ((last - first) / (double)Stopwatch.Frequency);
            }
        }
    }

    // Live picture of the controller: sticks, triggers and buttons light up as you use them.
    class PadView : Control
    {
        public Pad.State State;
        public bool Connected;
        public bool Sony;          // PlayStation controller: show its own button names
        public bool Edge;          // DualSense Edge: also show the Fn and back buttons
        public int Extra;          // PsPad.Extra bits
        public PadView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        bool On(int mask) { return (State.Pad.Buttons & mask) != 0; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (!Connected)
            {
                Ui.DrawText(g, "No controller found. Plug in your controller or turn it on.", Ui.Zf(Ui.Base), ClientRectangle, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            if (Ui.Zoom != 1f) g.ScaleTransform(Ui.Zoom, Ui.Zoom);
            var p = State.Pad;
            Trigger(g, Sony ? "L2" : "LT", p.LT, new Rectangle(40, 4, 140, 22));
            Trigger(g, Sony ? "R2" : "RT", p.RT, new Rectangle(462, 4, 140, 22));
            Pill(g, Sony ? "L1" : "LB", On(Pad.LB), new Rectangle(40, 34, 140, 26), Ui.Accent);
            Pill(g, Sony ? "R1" : "RB", On(Pad.RB), new Rectangle(462, 34, 140, 26), Ui.Accent);
            Stick(g, 104, 160, p.LX, p.LY, On(Pad.LS), "Left stick");
            Stick(g, 538, 160, p.RX, p.RY, On(Pad.RS), "Right stick");
            Pill(g, Sony ? "Create" : "View", On(Pad.Back), new Rectangle(252, 60, 66, 24), Ui.Accent);
            Pill(g, Sony ? "Options" : "Menu", On(Pad.Start), new Rectangle(342, 60, 66, 24), Ui.Accent);
            if (Sony && Extra >= 0)
            {
                Pill(g, "PS", (Extra & 0x01) != 0, new Rectangle(270, 94, 44, 22), Ui.Accent);
                Pill(g, "Touchpad", (Extra & 0x02) != 0, new Rectangle(322, 94, 72, 22), Ui.Accent);
            }
            if (Edge)
            {
                Pill(g, "Back L", (Extra & 0x40) != 0, new Rectangle(196, 228, 56, 22), Ui.Accent);
                Pill(g, "Fn L", (Extra & 0x10) != 0, new Rectangle(262, 228, 52, 22), Ui.Accent);
                Pill(g, "Fn R", (Extra & 0x20) != 0, new Rectangle(346, 228, 52, 22), Ui.Accent);
                Pill(g, "Back R", (Extra & 0x80) != 0, new Rectangle(408, 228, 56, 22), Ui.Accent);
            }
            // D-pad: drawn arrows (font arrows come out in uneven sizes)
            Arrow(g, 0, On(Pad.Up), new Rectangle(237, 122, 26, 26));
            Arrow(g, 2, On(Pad.Down), new Rectangle(237, 188, 26, 26));
            Arrow(g, 3, On(Pad.Left), new Rectangle(204, 155, 26, 26));
            Arrow(g, 1, On(Pad.Right), new Rectangle(270, 155, 26, 26));
            // Face buttons, in the diamond every controller uses
            if (Sony)
            {
                Face(g, 't', On(Pad.Y), 410, 135, Color.FromArgb(40, 175, 145));
                Face(g, 'x', On(Pad.A), 410, 201, Color.FromArgb(90, 140, 235));
                Face(g, 's', On(Pad.X), 377, 168, Color.FromArgb(220, 105, 175));
                Face(g, 'o', On(Pad.B), 443, 168, Color.FromArgb(230, 75, 85));
            }
            else
            {
                Face(g, 'Y', On(Pad.Y), 410, 135, Color.FromArgb(235, 185, 25));
                Face(g, 'A', On(Pad.A), 410, 201, Color.FromArgb(70, 180, 80));
                Face(g, 'X', On(Pad.X), 377, 168, Color.FromArgb(50, 120, 235));
                Face(g, 'B', On(Pad.B), 443, 168, Color.FromArgb(225, 65, 65));
            }
        }

        // One D-pad direction: a rounded key with a drawn arrow. dir 0 up, 1 right, 2 down, 3 left.
        void Arrow(Graphics g, int dir, bool on, Rectangle r)
        {
            using (var path = Ui.Round(r, 6))
            {
                using (var b = new SolidBrush(on ? Ui.Accent : Ui.ButtonBg)) g.FillPath(b, path);
                using (var pen = new Pen(on ? Ui.Accent : Ui.ButtonBorder)) g.DrawPath(pen, path);
            }
            PadGlyph.Arrow(g, dir, r, on ? Color.White : Ui.ButtonText);

        }

        // A face button: a round button with the PlayStation shape (t triangle, o circle, x cross, s square) drawn
        // as lines, or the Xbox letter centered, so all four look even.
        void Face(Graphics g, char sym, bool on, int cx, int cy, Color c)
        {
            const float R = 15f;
            var r = new RectangleF(cx - R, cy - R, R * 2, R * 2);
            using (var b = new SolidBrush(on ? c : Ui.ButtonBg)) g.FillEllipse(b, r);
            using (var pen = new Pen(c, 2f)) g.DrawEllipse(pen, r);
            Color ink = on ? Color.White : c;
            if ("txos".IndexOf(sym) >= 0) { PadGlyph.Shape(g, sym, r, ink); return; }

            using (var f = new Font(Ui.Bold.FontFamily, 15f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(ink))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(sym.ToString(), f, b, new RectangleF(r.X, r.Y + 0.5f, r.Width, r.Height), sf);
        }

        void Trigger(Graphics g, string name, byte v, Rectangle r)
        {
            using (var path = Ui.Round(r, 8))
            {
                using (var b = new SolidBrush(Ui.ButtonBg)) g.FillPath(b, path);
                if (v > 0)
                {
                    var old = g.Clip; g.SetClip(path);
                    using (var b = new SolidBrush(Ui.Accent)) g.FillRectangle(b, r.X, r.Y, r.Width * v / 255f, r.Height);
                    g.Clip = old;
                }
                using (var pen = new Pen(Ui.ButtonBorder)) g.DrawPath(pen, path);
            }
            Ui.DrawText(g, name + "  " + (v * 100 / 255) + "%", Ui.Zf(Ui.Small), r, v > 127 ? Color.White : Ui.ButtonText, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        void Pill(Graphics g, string text, bool on, Rectangle r, Color lit)
        {
            using (var path = Ui.Round(r, 6))
            {
                using (var b = new SolidBrush(on ? lit : Ui.ButtonBg)) g.FillPath(b, path);
                using (var pen = new Pen(on ? lit : Ui.ButtonBorder)) g.DrawPath(pen, path);
            }
            Ui.DrawText(g, text, Ui.Zf(Ui.Small), r, on ? Color.White : Ui.ButtonText, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        // Stick trails and the range test: where each stick has been lately, and how far it reached in each direction.
        const int Bins = 72, TrailLen = 28;
        readonly double[][] reach = { new double[Bins], new double[Bins] };
        readonly List<PointF>[] trail = { new List<PointF>(), new List<PointF>() };
        public bool ShowRange = true;

        public void ClearRange()
        {
            for (int s = 0; s < 2; s++) { Array.Clear(reach[s], 0, Bins); trail[s].Clear(); }
            Invalidate();
        }

        void Record(int s, short x, short y)
        {
            float fx = x / 32767f, fy = y / 32767f;
            var t = trail[s];
            if (t.Count == 0 || Math.Abs(t[t.Count - 1].X - fx) > 0.004f || Math.Abs(t[t.Count - 1].Y - fy) > 0.004f) t.Add(new PointF(fx, fy));
            else if (t.Count > 0) t.RemoveAt(0);           // fades out while the stick rests
            while (t.Count > TrailLen) t.RemoveAt(0);
            double r = Math.Sqrt(fx * fx + fy * fy);
            if (r < 0.5) return;                            // only the outer part counts for range
            int bin = (int)((Math.Atan2(fy, fx) + Math.PI) / (2 * Math.PI) * Bins) % Bins;
            if (r > reach[s][bin]) reach[s][bin] = r;
        }

        // Average of how far the stick reached at the edge (1.0 = all the way), 0 if not tested.
        public double AvgReach(int s)
        {
            var got = reach[s].Where(r => r > 0).ToList();
            return got.Count == 0 ? 0 : got.Average();
        }

        // Share of directions reached, and the average distance from a perfect circle (0.06 = 6%).
        public void RangeResult(int s, out double covered, out double error)
        {
            int n = 0; double sum = 0;
            foreach (var r in reach[s]) if (r > 0) { n++; sum += Math.Abs(Math.Min(r, 1.5) - 1); }
            covered = n / (double)Bins;
            error = n > 0 ? sum / n : 0;
        }

        void Stick(Graphics g, int cx, int cy, short x, short y, bool pressed, string label)
        {
            const int R = 70;
            int s = cx < Width / Ui.Zoom / 2 ? 0 : 1;
            Record(s, x, y);
            var outer = new Rectangle(cx - R, cy - R, R * 2, R * 2);
            using (var b = new SolidBrush(Ui.ButtonBg)) g.FillEllipse(b, outer);
            using (var pen = new Pen(Ui.Border)) { g.DrawLine(pen, cx - R, cy, cx + R, cy); g.DrawLine(pen, cx, cy - R, cx, cy + R); }
            int dz = (int)(R * 0.24);
            using (var pen = new Pen(Ui.Muted) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash }) g.DrawEllipse(pen, cx - dz, cy - dz, dz * 2, dz * 2);
            using (var pen = new Pen(pressed ? Ui.Accent : Ui.ButtonBorder, pressed ? 4f : 1f)) g.DrawEllipse(pen, outer);

            // How far the stick reached in each direction
            double covered, error;
            RangeResult(s, out covered, out error);
            if (ShowRange && covered > 0)
            {
                var pts = new List<PointF>();
                for (int i = 0; i < Bins; i++)
                {
                    double r = Math.Min(reach[s][i], 1.2);
                    if (r <= 0) continue;
                    double a = (i + 0.5) / Bins * 2 * Math.PI - Math.PI;
                    pts.Add(new PointF(cx + (float)(Math.Cos(a) * r * R), cy - (float)(Math.Sin(a) * r * R)));
                }
                var col = Ui.Mix(Ui.Accent, Color.White, 0.3f);
                if (covered >= 0.98 && pts.Count > 2)
                {
                    using (var b = new SolidBrush(Color.FromArgb(40, Ui.Accent))) g.FillPolygon(b, pts.ToArray());
                    using (var pen = new Pen(col, 1.6f)) g.DrawPolygon(pen, pts.ToArray());
                }
                else using (var b = new SolidBrush(col)) foreach (var pt in pts) g.FillEllipse(b, pt.X - 1.6f, pt.Y - 1.6f, 3.2f, 3.2f);
            }

            // Fading trail behind the dot
            var t = trail[s];
            for (int i = 1; i < t.Count; i++)
            {
                int alpha = 30 + 170 * i / t.Count;
                using (var pen = new Pen(Color.FromArgb(alpha, Ui.Accent), 1.5f + 3f * i / t.Count) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                    g.DrawLine(pen, cx + t[i - 1].X * R, cy - t[i - 1].Y * R, cx + t[i].X * R, cy - t[i].Y * R);
            }

            float dx = cx + x / 32767f * R, dy = cy - y / 32767f * R;
            using (var glow = new SolidBrush(Color.FromArgb(60, Ui.Accent))) g.FillEllipse(glow, dx - 14, dy - 14, 28, 28);
            using (var b = new SolidBrush(Ui.Accent)) g.FillEllipse(b, dx - 9, dy - 9, 18, 18);
            string range = !ShowRange ? "" : covered < 0.98 ? "  ·  range " + (int)(covered * 100) + "%" : "  ·  " + Math.Round(error * 100, 1) + "% off round";
            Ui.DrawText(g, label + (pressed ? " (pressed)" : "") + range, Ui.Zf(Ui.Small), new Rectangle(cx - 105, cy + R + 6, 210, 22), Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    // A row of small stat tiles: a label on top, a big value under it.
    class StatTiles : Control
    {
        public string[] Labels = new string[0], Values = new string[0];
        public Color[] ValueColors;
        public StatTiles()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        static readonly Font LabelFont = new Font("Segoe UI", 8.5F), ValueFont = new Font("Segoe UI Semibold", 11F);
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var bg = Parent != null ? Parent.BackColor : Ui.Page;
            g.Clear(bg);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int n = Math.Max(1, Labels.Length), gap = 8;
            float w = (Width - gap * (n - 1)) / (float)n;
            for (int i = 0; i < Labels.Length; i++)
            {
                var r = new RectangleF(i * (w + gap), 0.5f, w - 1, Height - 1.5f);
                using (var p = Ui.Round(r, 8))
                {
                    using (var b = new SolidBrush(Ui.Mix(bg, Ui.ButtonBg, 0.8))) g.FillPath(b, p);
                    using (var pen = new Pen(Ui.ButtonBorder)) g.DrawPath(pen, p);
                }
                var rr = Rectangle.Round(r);
                Ui.DrawText(g, Labels[i], Ui.Zf(LabelFont), new Rectangle(rr.X + 10, rr.Y + (int)(6 * Ui.Zoom), rr.Width - 14, (int)(18 * Ui.Zoom)), Ui.Muted,
                    TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                string v = i < Values.Length && !string.IsNullOrEmpty(Values[i]) ? Values[i] : "—";
                var vc = ValueColors != null && i < ValueColors.Length && ValueColors[i] != Color.Empty ? ValueColors[i] : Ui.Text;
                Ui.DrawText(g, v, Ui.Zf(ValueFont), new Rectangle(rr.X + 10, rr.Y + (int)(26 * Ui.Zoom), rr.Width - 14, rr.Height - (int)(30 * Ui.Zoom)), vc,
                    TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }
    }

    // Input -> output graph for GameSir deadzones and output range, one line per stick and trigger.
    class DzGraph : Control
    {
        public GsDeadzones Data;
        public int Highlight = -1;
        public bool Single;   // only the highlighted line
        public static readonly Color[] LineColors = { Color.FromArgb(244, 63, 94), Color.FromArgb(56, 189, 248), Color.FromArgb(250, 204, 21), Color.FromArgb(52, 211, 153) };
        public DzGraph() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var bg = Parent != null ? Parent.BackColor : Ui.Page;
            g.Clear(bg);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var box = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var p = Ui.Round(box, 10))
            {
                using (var b = new SolidBrush(Ui.Mix(bg, Ui.ButtonBg, 0.7))) g.FillPath(b, p);
                using (var pen = new Pen(Ui.ButtonBorder)) g.DrawPath(pen, p);
            }
            float zw = Width / Ui.Zoom, zh = Height / Ui.Zoom;
            if (Ui.Zoom != 1f) g.ScaleTransform(Ui.Zoom, Ui.Zoom);   // drawn at normal size, then zoomed
            var plot = new RectangleF(34, 14, zw - 50, zh - 44);
            using (var pen = new Pen(Ui.Mix(Ui.ButtonBorder, bg, 0.2)))
                for (int k = 0; k <= 4; k++)
                {
                    float x = plot.X + plot.Width * k / 4f, y = plot.Y + plot.Height * k / 4f;
                    g.DrawLine(pen, x, plot.Y, x, plot.Bottom);
                    g.DrawLine(pen, plot.X, y, plot.Right, y);
                }
            Ui.DrawText(g, "out", Ui.Zf(Ui.Small), new Rectangle(2, (int)plot.Y - 4, 32, 18), Ui.Muted, TextFormatFlags.Left);
            Ui.DrawText(g, "how far you push →", Ui.Zf(Ui.Small), new Rectangle((int)plot.X, (int)plot.Bottom + 6, (int)plot.Width, 18), Ui.Muted, TextFormatFlags.HorizontalCenter);
            for (int i = 0; i < 4; i++)
            {
                if (Data == null || !Data.Has[i]) continue;
                var pts = new PointF[61];
                for (int s = 0; s <= 60; s++)
                {
                    double inp = s / 60.0, outp = Data.Output(i, inp);
                    pts[s] = new PointF(plot.X + (float)inp * plot.Width, plot.Bottom - (float)outp * plot.Height);
                }
                bool hi = Highlight < 0 || Highlight == i;
                if (Single && !hi) continue;
                if (Single)
                {
                    using (var glow = new Pen(Color.FromArgb(55, LineColors[i]), 8f)) { glow.LineJoin = System.Drawing.Drawing2D.LineJoin.Round; g.DrawLines(glow, pts); }
                    using (var pen = new Pen(LineColors[i], 3f)) { pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round; g.DrawLines(pen, pts); }
                    double st = Data.Start[i] < 0 ? 0 : Data.Start[i] / 1000.0;
                    var dot = new PointF(plot.X + (float)st * plot.Width, plot.Bottom - (float)Data.Output(i, Math.Min(1, st + 0.0005)) * plot.Height);
                    using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, dot.X - 5, dot.Y - 5, 10, 10);
                    using (var pen = new Pen(LineColors[i], 2.4f)) g.DrawEllipse(pen, dot.X - 5, dot.Y - 5, 10, 10);
                    continue;
                }
                using (var pen = new Pen(Color.FromArgb(hi ? 255 : 70, LineColors[i]), hi ? 2.4f : 1.4f)) g.DrawLines(pen, pts);
            }
            if (Data == null)
                Ui.DrawText(g, "Read your controller to see its curves", Ui.Zf(Ui.Small), Rectangle.Round(plot), Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // Displays: what each one runs at, and changing resolution, refresh rate, orientation, main display and HDR
    // with Windows' own display APIs (ChangeDisplaySettingsEx and DisplayConfig).
    static class Displays
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields;
            public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string dev, int mode, ref DEVMODE dm);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string dev, int i, ref DISPLAY_DEVICE dd, int flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsEx(string dev, ref DEVMODE dm, IntPtr hwnd, int flags, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")] static extern int ApplyPending(string dev, IntPtr dm, IntPtr hwnd, int flags, IntPtr lParam);

        // DisplayConfig: monitor names and HDR
        [StructLayout(LayoutKind.Sequential)] internal struct LUID { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)] struct PATH_SOURCE { public LUID adapterId; public uint id, modeInfoIdx, statusFlags; }
        [StructLayout(LayoutKind.Sequential)] struct PATH_TARGET { public LUID adapterId; public uint id, modeInfoIdx; public int outputTechnology, rotation, scaling; public uint refreshNum, refreshDen; public int scanLineOrdering, targetAvailable; public uint statusFlags; }
        [StructLayout(LayoutKind.Sequential)] struct PATH_INFO { public PATH_SOURCE source; public PATH_TARGET target; public uint flags; }
        [StructLayout(LayoutKind.Sequential, Size = 64)] struct MODE_INFO { public int infoType; }
        [StructLayout(LayoutKind.Sequential)] struct HEADER { public int type, size; public LUID adapterId; public uint id; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SOURCE_NAME { public HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string name; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct TARGET_NAME
        {
            public HEADER header; public uint flags; public int outputTechnology; public ushort edidManufactureId, edidProductCodeId; public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string friendly;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string path;
        }
        [StructLayout(LayoutKind.Sequential)] struct COLOR_INFO { public HEADER header; public uint value; public int encoding; public uint bits; }
        [StructLayout(LayoutKind.Sequential)] struct COLOR_SET { public HEADER header; public uint value; }
        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH_INFO[] paths, ref uint numModes, [Out] MODE_INFO[] modes, IntPtr topo);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int GetSourceName(ref SOURCE_NAME r);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int GetTargetName(ref TARGET_NAME r);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int GetColorInfo(ref COLOR_INFO r);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")] static extern int SetColorState(ref COLOR_SET r);

        const int DM_POSITION = 0x20, DM_ORIENTATION = 0x80, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_FREQ = 0x400000;
        const int CDS_UPDATEREGISTRY = 0x01, CDS_TEST = 0x02, CDS_SET_PRIMARY = 0x10, CDS_NORESET = 0x10000000;

        public class Info
        {
            public Screen Screen;
            public string Device;
            public int Number, Width, Height, Hz, MaxHz, Bits, Orientation, PosX, PosY;
            public string Monitor;
            public bool HdrSupported, HdrOn;
            public List<int[]> Modes = new List<int[]>();     // width, height, Hz, in the screen's normal (landscape) way round
            internal LUID Adapter; internal uint TargetId; internal bool HasTarget;
            public int NativeW { get { return Orientation % 2 == 1 ? Height : Width; } }
            public int NativeH { get { return Orientation % 2 == 1 ? Width : Height; } }
            public List<int> Rates { get { return Modes.Where(m => m[0] == NativeW && m[1] == NativeH).Select(m => m[2]).Distinct().OrderBy(h => h).ToList(); } }
            public List<Size> Resolutions { get { return Modes.Select(m => new Size(m[0], m[1])).Distinct().OrderByDescending(s => s.Width * s.Height).ThenByDescending(s => s.Width).ToList(); } }
            public string Short { get { return Width + " × " + Height + (Hz > 0 ? "  ·  " + Hz + " Hz" : ""); } }
        }

        static DEVMODE NewMode() { return new DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)) }; }

        // Every mode a display offers (width, height, Hz, landscape way round). Asking Windows for all of them takes
        // about 0.1 s, so the list is kept per display and monitor, and asked for again only when the number of modes
        // changes (a different monitor, or its overclock turned on or off). Checking that takes two quick calls.
        static readonly Dictionary<string, KeyValuePair<int, List<int[]>>> modeCache = new Dictionary<string, KeyValuePair<int, List<int[]>>>();
        static List<int[]> ModeList(string dev, string monitorId)
        {
            string key = dev + "|" + monitorId;
            KeyValuePair<int, List<int[]>> kept;
            lock (modeCache)
            {
                if (modeCache.TryGetValue(key, out kept) && kept.Key > 0)
                {
                    var a = NewMode(); var b = NewMode();
                    if (EnumDisplaySettings(dev, kept.Key - 1, ref a) && !EnumDisplaySettings(dev, kept.Key, ref b))
                        return new List<int[]>(kept.Value);
                }
            }
            var list = new List<int[]>();
            var seen = new HashSet<long>();
            int count = 0;
            for (int i = 0; i < 3000; i++)
            {
                var mode = NewMode();
                if (!EnumDisplaySettings(dev, i, ref mode)) break;
                count = i + 1;
                if (mode.dmDisplayFrequency <= 1 || mode.dmBitsPerPel < 24) continue;
                int w = mode.dmPelsWidth, h = mode.dmPelsHeight;
                if (mode.dmDisplayOrientation % 2 == 1) { int t = w; w = h; h = t; }
                if (seen.Add(w * 1000000000L + h * 10000L + mode.dmDisplayFrequency)) list.Add(new[] { w, h, mode.dmDisplayFrequency });
            }
            lock (modeCache) modeCache[key] = new KeyValuePair<int, List<int[]>>(count, list);
            return new List<int[]>(list);
        }

        // Several displays changed together: each is set without switching yet, then Windows switches them all at once
        // (one screen flash instead of one per display). plan items: { device, width, height, Hz }.
        public static int SetModes(List<object[]> plan)
        {
            if (plan.Count == 1) return SetMode((string)plan[0][0], (int)plan[0][1], (int)plan[0][2], (int)plan[0][3]);
            var staged = new List<KeyValuePair<string, DEVMODE>>();
            foreach (var p in plan)
            {
                string dev = (string)p[0];
                var dm = NewMode();
                if (!EnumDisplaySettings(dev, -1, ref dm)) return -1;
                bool portrait = dm.dmDisplayOrientation % 2 == 1;
                dm.dmPelsWidth = portrait ? (int)p[2] : (int)p[1];
                dm.dmPelsHeight = portrait ? (int)p[1] : (int)p[2];
                dm.dmDisplayFrequency = (int)p[3];
                dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_FREQ;
                int t = ChangeDisplaySettingsEx(dev, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
                if (t != 0) return t;
                staged.Add(new KeyValuePair<string, DEVMODE>(dev, dm));
            }
            foreach (var kv in staged)
            {
                var dm = kv.Value;
                int r = ChangeDisplaySettingsEx(kv.Key, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
                if (r != 0) return r;
            }
            return ApplyPending(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        }

        public static List<Info> All()
        {
            var targets = ReadTargets();
            var list = new List<Info>();
            foreach (var s in Screen.AllScreens)
            {
                var info = new Info { Screen = s, Device = s.DeviceName, Width = s.Bounds.Width, Height = s.Bounds.Height, Bits = s.BitsPerPixel };
                var m = Regex.Match(s.DeviceName, @"(\d+)\s*$");
                info.Number = m.Success ? int.Parse(m.Groups[1].Value) : list.Count + 1;
                try
                {
                    var dm = NewMode();
                    if (EnumDisplaySettings(s.DeviceName, -1, ref dm))   // -1 = the current mode
                    {
                        info.Width = dm.dmPelsWidth; info.Height = dm.dmPelsHeight; info.Hz = dm.dmDisplayFrequency;
                        info.Orientation = dm.dmDisplayOrientation; info.PosX = dm.dmPositionX; info.PosY = dm.dmPositionY;
                        if (dm.dmBitsPerPel > 0) info.Bits = dm.dmBitsPerPel;
                    }
                    info.MaxHz = info.Hz;
                    var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
                    if (EnumDisplayDevices(s.DeviceName, 0, ref dd, 0) && !string.IsNullOrWhiteSpace(dd.DeviceString)) info.Monitor = dd.DeviceString.Trim();
                    info.Modes = ModeList(s.DeviceName, dd.DeviceID ?? "");
                    if (info.Hz > 1 && !info.Modes.Any(x => x[0] == info.NativeW && x[1] == info.NativeH && x[2] == info.Hz)) info.Modes.Add(new[] { info.NativeW, info.NativeH, info.Hz });
                    foreach (int r in info.Rates) if (r > info.MaxHz) info.MaxHz = r;
                }
                catch { }
                object[] t2;
                if (targets.TryGetValue(s.DeviceName, out t2))
                {
                    info.Adapter = (LUID)t2[0]; info.TargetId = (uint)t2[1]; info.HasTarget = true;
                    if (!string.IsNullOrWhiteSpace((string)t2[2])) info.Monitor = ((string)t2[2]).Trim();
                    info.HdrSupported = (bool)t2[3]; info.HdrOn = (bool)t2[4];
                }
                list.Add(info);
            }
            return list.OrderBy(i => i.Number).ToList();
        }

        // GDI name -> { adapter, target id, monitor name, HDR supported, HDR on }
        static Dictionary<string, object[]> ReadTargets()
        {
            var map = new Dictionary<string, object[]>(StringComparer.OrdinalIgnoreCase);
            try
            {
                uint np, nm;
                if (GetDisplayConfigBufferSizes(2, out np, out nm) != 0) return map;   // 2 = active paths only
                var paths = new PATH_INFO[np];
                var modes = new MODE_INFO[nm];
                if (QueryDisplayConfig(2, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;
                for (int i = 0; i < np; i++)
                {
                    var p = paths[i];
                    var sn = new SOURCE_NAME();
                    sn.header.type = 1; sn.header.size = Marshal.SizeOf(typeof(SOURCE_NAME)); sn.header.adapterId = p.source.adapterId; sn.header.id = p.source.id;
                    if (GetSourceName(ref sn) != 0 || string.IsNullOrEmpty(sn.name) || map.ContainsKey(sn.name)) continue;
                    var tn = new TARGET_NAME();
                    tn.header.type = 2; tn.header.size = Marshal.SizeOf(typeof(TARGET_NAME)); tn.header.adapterId = p.target.adapterId; tn.header.id = p.target.id;
                    string friendly = GetTargetName(ref tn) == 0 ? tn.friendly : null;
                    var ci = new COLOR_INFO();
                    ci.header.type = 9; ci.header.size = Marshal.SizeOf(typeof(COLOR_INFO)); ci.header.adapterId = p.target.adapterId; ci.header.id = p.target.id;
                    bool sup = false, on = false;
                    if (GetColorInfo(ref ci) == 0) { sup = (ci.value & 1) != 0 && (ci.value & 8) == 0; on = (ci.value & 2) != 0; }
                    map[sn.name] = new object[] { p.target.adapterId, p.target.id, friendly, sup, on };
                }
            }
            catch { }
            return map;
        }

        public static bool SetHdr(Info info, bool on)
        {
            if (!info.HasTarget) return false;
            var cs = new COLOR_SET();
            cs.header.type = 10; cs.header.size = Marshal.SizeOf(typeof(COLOR_SET)); cs.header.adapterId = info.Adapter; cs.header.id = info.TargetId;
            cs.value = on ? 1u : 0u;
            return SetColorState(ref cs) == 0;
        }

        // ---- everything Windows needs to put the displays back the way they were
        public class Snapshot { internal List<KeyValuePair<string, DEVMODE>> Items = new List<KeyValuePair<string, DEVMODE>>(); }

        public static Snapshot Save()
        {
            var s = new Snapshot();
            foreach (var scr in Screen.AllScreens)
            {
                var dm = NewMode();
                if (EnumDisplaySettings(scr.DeviceName, -1, ref dm)) s.Items.Add(new KeyValuePair<string, DEVMODE>(scr.DeviceName, dm));
            }
            return s;
        }

        public static int Restore(Snapshot s)
        {
            int res = 0;
            foreach (var kv in s.Items.OrderByDescending(k => k.Value.dmPositionX == 0 && k.Value.dmPositionY == 0))
            {
                var dm = kv.Value;
                dm.dmFields = DM_POSITION | DM_ORIENTATION | DM_PELSWIDTH | DM_PELSHEIGHT | DM_FREQ;
                bool primary = dm.dmPositionX == 0 && dm.dmPositionY == 0;
                int r = ChangeDisplaySettingsEx(kv.Key, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET | (primary ? CDS_SET_PRIMARY : 0), IntPtr.Zero);
                if (r != 0) res = r;
            }
            ApplyPending(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            return res;
        }

        static int Apply(string dev, DEVMODE dm)
        {
            int r = ChangeDisplaySettingsEx(dev, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
            if (r != 0) return r;
            return ChangeDisplaySettingsEx(dev, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        }

        // Resolution (given the normal, landscape way round) and refresh rate. 0 = done.
        public static int SetMode(string dev, int nativeW, int nativeH, int hz)
        {
            var dm = NewMode();
            if (!EnumDisplaySettings(dev, -1, ref dm)) return -1;
            bool portrait = dm.dmDisplayOrientation % 2 == 1;
            dm.dmPelsWidth = portrait ? nativeH : nativeW;
            dm.dmPelsHeight = portrait ? nativeW : nativeH;
            dm.dmDisplayFrequency = hz;
            dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_FREQ;
            return Apply(dev, dm);
        }

        // 0 landscape, 1 portrait, 2 landscape flipped, 3 portrait flipped
        public static int SetOrientation(string dev, int o)
        {
            var dm = NewMode();
            if (!EnumDisplaySettings(dev, -1, ref dm)) return -1;
            if (dm.dmDisplayOrientation % 2 != o % 2) { int t = dm.dmPelsWidth; dm.dmPelsWidth = dm.dmPelsHeight; dm.dmPelsHeight = t; }
            dm.dmDisplayOrientation = o;
            dm.dmFields = DM_ORIENTATION | DM_PELSWIDTH | DM_PELSHEIGHT;
            return Apply(dev, dm);
        }

        // Makes a display the main one: it moves to 0,0 and the others move with it.
        public static int SetPrimary(string dev)
        {
            var target = NewMode();
            if (!EnumDisplaySettings(dev, -1, ref target)) return -1;
            int dx = target.dmPositionX, dy = target.dmPositionY, res = 0;
            var order = Screen.AllScreens.Select(s => s.DeviceName).OrderByDescending(n => n == dev).ToList();
            foreach (var name in order)
            {
                var dm = NewMode();
                if (!EnumDisplaySettings(name, -1, ref dm)) continue;
                dm.dmPositionX -= dx; dm.dmPositionY -= dy;
                dm.dmFields = DM_POSITION;
                int r = ChangeDisplaySettingsEx(name, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET | (name == dev ? CDS_SET_PRIMARY : 0), IntPtr.Zero);
                if (r != 0) res = r;
            }
            int a = ApplyPending(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            return res != 0 ? res : a;
        }
    }

    // The monitor's own picture settings (brightness, contrast, ...) over DDC/CI, the way the monitor's buttons change them.
    static class Ddc
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PHYSICAL_MONITOR { public IntPtr h; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string desc; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hmon, out uint n);
        [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hmon, uint n, [Out] PHYSICAL_MONITOR[] arr);
        [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint n, PHYSICAL_MONITOR[] arr);
        [DllImport("dxva2.dll")] static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, IntPtr type, out uint cur, out uint max);
        [DllImport("dxva2.dll")] static extern bool SetVCPFeature(IntPtr h, byte code, uint value);
        [DllImport("dxva2.dll")] static extern bool SaveCurrentMonitorSettings(IntPtr h);

        // Asks the monitor to keep its current settings after it's turned off (most do anyway; this makes sure).
        public static bool Save(Rectangle bounds)
        {
            return With(bounds, h => SaveCurrentMonitorSettings(h), false);
        }

        public static readonly byte[] Codes = { 0x10, 0x12, 0x87, 0x62, 0x16, 0x18, 0x1A };
        public static readonly string[] Names = { "Brightness", "Contrast", "Sharpness", "Volume", "Red", "Green", "Blue" };

        // One request at a time: two threads talking to a monitor at once garble each other's answers.
        static readonly object Bus = new object();

        // Each monitor has its own wire (its own DDC/CI bus), so two monitors can be talked to at the same time;
        // only requests to the same monitor wait for each other.
        static readonly Dictionary<string, object> Buses = new Dictionary<string, object>();
        static object BusFor(Rectangle bounds)
        {
            string k = bounds.ToString();
            lock (Buses) { object o; if (!Buses.TryGetValue(k, out o)) { o = new object(); Buses[k] = o; } return o; }
        }

        static T With<T>(Rectangle bounds, Func<IntPtr, T> f, T fail)
        {
            lock (BusFor(bounds)) return WithNoLock(bounds, f, fail);
        }

        // Sends several values in one go (the monitor is opened once, not once per value).
        public static bool SetMany(Rectangle bounds, IList<KeyValuePair<byte, int>> vals)
        {
            return With(bounds, h =>
            {
                bool ok = true;
                foreach (var kv in vals) ok &= SetVCPFeature(h, kv.Key, (uint)Math.Max(0, kv.Value));
                return ok;
            }, false);
        }

        // After a reset: waits until the monitor answers again (at least minMs, at most maxMs) instead of a fixed wait.
        public static void WaitReady(Rectangle bounds, int minMs, int maxMs)
        {
            var sw = Stopwatch.StartNew();
            Thread.Sleep(minMs);
            int good = 0;
            while (sw.ElapsedMilliseconds < maxMs)
            {
                bool answered = With(bounds, h => { uint c, m; return GetVCPFeatureAndVCPFeatureReply(h, 0x10, IntPtr.Zero, out c, out m) && m > 0; }, false);
                if (answered && ++good >= 2) return;   // two good answers in a row: it's done resetting
                if (!answered) good = 0;
                Thread.Sleep(120);
            }
        }

        static T WithNoLock<T>(Rectangle bounds, Func<IntPtr, T> f, T fail)
        {
            var hmon = MonitorFromPoint(new POINT { X = bounds.X + bounds.Width / 2, Y = bounds.Y + bounds.Height / 2 }, 2);
            uint n;
            if (hmon == IntPtr.Zero || !GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out n) || n == 0) return fail;
            var arr = new PHYSICAL_MONITOR[n];
            if (!GetPhysicalMonitorsFromHMONITOR(hmon, n, arr)) return fail;
            try { return f(arr[0].h); }
            finally { DestroyPhysicalMonitors(n, arr); }
        }

        // For each setting: { current, max }, or null if the monitor doesn't have it.
        public static int[][] ReadAll(Rectangle bounds)
        {
            return With(bounds, h =>
            {
                var res = new int[Codes.Length][];
                for (int i = 0; i < Codes.Length; i++)
                {
                    uint cur, max;
                    if (GetVCPFeatureAndVCPFeatureReply(h, Codes[i], IntPtr.Zero, out cur, out max) && max > 0 && max <= 10000)
                        res[i] = new[] { (int)Math.Min(cur, max), (int)max };
                }
                return res;
            }, null);
        }

        public static bool Set(Rectangle bounds, byte code, int value)
        {
            return With(bounds, h => SetVCPFeature(h, code, (uint)Math.Max(0, value)), false);
        }

        // Sends a value and reads back what the monitor says. Monitors can take a while to report a new value,
        // so it asks again for up to 3 seconds before deciding the monitor kept the old one (-1 if it didn't answer).
        public static int SetAndCheck(Rectangle bounds, byte code, int value, bool list)
        {
            return With(bounds, h =>
            {
                if (!SetVCPFeature(h, code, (uint)Math.Max(0, value))) return -2;
                var sw = Stopwatch.StartNew();
                int last = -1;
                do
                {
                    Thread.Sleep(100);
                    uint cur, max;
                    if (!GetVCPFeatureAndVCPFeatureReply(h, code, IntPtr.Zero, out cur, out max)) continue;
                    last = (int)(list ? cur & 0xFF : cur);
                    if (last == value) return last;
                } while (sw.ElapsedMilliseconds < 3000);
                return last;
            }, -2);
        }
        // ---- the monitor's whole menu: which settings it says it has (its capabilities string), with names from the DDC/CI standard (MCCS)
        [DllImport("dxva2.dll")] static extern bool GetCapabilitiesStringLength(IntPtr h, out uint len);
        [DllImport("dxva2.dll", CharSet = CharSet.Ansi)] static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr h, StringBuilder s, uint len);

        public class Feature
        {
            public byte Code;
            public string Name;
            public bool Action;                 // a button (reset), not a value
            public List<int> Values;            // the choices, when the monitor lists them
            public int Cur = -1, Max = -1;
            public bool Maker;                  // a maker-specific setting (no standard name)
            public bool Risky;                  // asks first (input switch)
            public Dictionary<int, string> Labels;   // names for its values, from a saved name like "Overclock|0=On|1=Off"
            public string ValueName(int v)
            {
                string n;
                if (Labels != null && Labels.TryGetValue(v, out n)) return n;
                if (KnownValues.ContainsKey(Code) && KnownValues[Code].TryGetValue(v, out n)) return n;
                if (Maker && Values != null && Values.Count == 2 && Values.Contains(0) && Values.Contains(1)) return v == 0 ? "Off" : "On";
                return Maker ? v.ToString() : "Option " + v;
            }
        }

        static readonly Dictionary<byte, string> KnownNames = new Dictionary<byte, string>
        {
            { 0x10, "Brightness" }, { 0x12, "Contrast" }, { 0x87, "Sharpness" }, { 0x8A, "Saturation" }, { 0x90, "Hue" },
            { 0x6B, "Backlight" }, { 0x72, "Gamma" }, { 0xDC, "Picture mode" }, { 0x14, "Color temperature" },
            { 0x16, "Red" }, { 0x18, "Green" }, { 0x1A, "Blue" }, { 0x6C, "Red black level" }, { 0x6E, "Green black level" }, { 0x70, "Blue black level" },
            { 0x59, "Red saturation" }, { 0x5A, "Yellow saturation" }, { 0x5B, "Green saturation" }, { 0x5C, "Cyan saturation" }, { 0x5D, "Blue saturation" }, { 0x5E, "Magenta saturation" },
            { 0x9B, "Red hue" }, { 0x9C, "Yellow hue" }, { 0x9D, "Green hue" }, { 0x9E, "Cyan hue" }, { 0x9F, "Blue hue" }, { 0xA0, "Magenta hue" },
            { 0x62, "Volume" }, { 0x8D, "Sound" }, { 0x60, "Input" }, { 0x86, "Scaling" }, { 0xCC, "Menu language" },
            { 0x08, "Reset colors" }, { 0x05, "Reset brightness & contrast" }, { 0x04, "Factory reset" },
        };
        // Codes never shown: read-only information, power, and commands that aren't settings.
        static readonly byte[] Hidden = { 0x01, 0x02, 0x03, 0x06, 0x0A, 0x0B, 0x0C, 0x0E, 0x1E, 0x1F, 0x3E, 0x52, 0xAA, 0xAC, 0xAE, 0xB2, 0xB6, 0xC0, 0xC6, 0xC8, 0xC9, 0xCA, 0xD6, 0xDF, 0xFD, 0xFE, 0xFF };
        static readonly Dictionary<byte, Dictionary<int, string>> KnownValues = new Dictionary<byte, Dictionary<int, string>>
        {
            { 0x14, new Dictionary<int, string> { { 1, "sRGB" }, { 2, "Native" }, { 3, "4000 K" }, { 4, "5000 K" }, { 5, "6500 K" }, { 6, "7500 K" }, { 7, "8200 K" }, { 8, "9300 K" }, { 9, "10000 K" }, { 10, "11500 K" }, { 11, "User 1" }, { 12, "User 2" }, { 13, "User 3" } } },
            { 0x60, new Dictionary<int, string> { { 1, "VGA 1" }, { 2, "VGA 2" }, { 3, "DVI 1" }, { 4, "DVI 2" }, { 15, "DisplayPort 1" }, { 16, "DisplayPort 2" }, { 17, "HDMI 1" }, { 18, "HDMI 2" }, { 27, "USB-C" } } },
            { 0x8D, new Dictionary<int, string> { { 1, "Muted" }, { 2, "On" } } },
            { 0xDC, new Dictionary<int, string> { { 0, "Standard" }, { 1, "Productivity" }, { 2, "Mixed" }, { 3, "Movie" }, { 4, "User" }, { 5, "Games" }, { 6, "Sports" }, { 7, "Professional" }, { 8, "Standard 2" }, { 9, "Low power" }, { 10, "Demo" }, { 0xF0, "Dynamic contrast" } } },
            { 0x86, new Dictionary<int, string> { { 1, "No scaling" }, { 2, "Full screen" }, { 3, "Fit height" }, { 4, "Fit width" }, { 5, "Keep shape" } } },
            { 0xCC, new Dictionary<int, string> { { 1, "Chinese (Traditional)" }, { 2, "English" }, { 3, "French" }, { 4, "German" }, { 5, "Italian" }, { 6, "Japanese" }, { 7, "Korean" }, { 8, "Portuguese (Portugal)" }, { 9, "Russian" }, { 10, "Spanish" }, { 11, "Swedish" }, { 12, "Turkish" }, { 13, "Chinese (Simplified)" }, { 14, "Portuguese (Brazil)" }, { 15, "Arabic" }, { 16, "Bulgarian" }, { 17, "Croatian" }, { 18, "Czech" }, { 19, "Danish" }, { 20, "Dutch" }, { 21, "Estonian" }, { 22, "Finnish" }, { 23, "Greek" }, { 24, "Hebrew" }, { 25, "Hindi" }, { 26, "Hungarian" }, { 27, "Latvian" }, { 28, "Lithuanian" }, { 29, "Norwegian" }, { 30, "Polish" }, { 31, "Romanian" }, { 32, "Serbian" }, { 33, "Slovak" }, { 34, "Slovenian" }, { 35, "Thai" }, { 36, "Ukrainian" }, { 37, "Vietnamese" } } },
        };
        // The order rows are shown in.
        static readonly byte[] Order = { 0xDC, 0x10, 0x12, 0x87, 0x6B, 0x72, 0x8A, 0x90, 0x14, 0x16, 0x18, 0x1A, 0x6C, 0x6E, 0x70, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x9B, 0x9C, 0x9D, 0x9E, 0x9F, 0xA0, 0x62, 0x8D, 0x60, 0x86, 0xCC };

        // Reads the capabilities string and the current value of each setting in it. Slow (DDC/CI is), so call it in the background.
        static string CapsFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MouseSettingsApp", "monitor_caps.txt"); } }

        // The list of settings a monitor has doesn't change, so it's kept per monitor (asking for it takes seconds).
        static string CachedCaps(string key)
        {
            try
            {
                if (File.Exists(CapsFile))
                    foreach (var line in File.ReadAllLines(CapsFile))
                    {
                        int tab = line.IndexOf('\t');
                        if (tab > 0 && line.Substring(0, tab) == key) return line.Substring(tab + 1);
                    }
            }
            catch { }
            return null;
        }

        static void SaveCaps(string key, string caps)
        {
            try
            {
                var lines = File.Exists(CapsFile) ? File.ReadAllLines(CapsFile).Where(l => !l.StartsWith(key + "\t")).ToList() : new List<string>();
                lines.Add(key + "\t" + caps.Replace("\r", " ").Replace("\n", " "));
                File.WriteAllLines(CapsFile, lines.ToArray());
            }
            catch { }
        }

        // ASUS DisplayWidget Center keeps the same list for its monitors: used when the monitor doesn't answer.
        static string AsusCaps(string model)
        {
            try
            {
                string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"ASUS\DisplayWidgetCenter\UserConfig\CapabilityData.json");
                if (!File.Exists(p) || string.IsNullOrEmpty(model)) return null;
                foreach (Match x in Regex.Matches(File.ReadAllText(p), "\"ModelName\"\\s*:\\s*\"([^\"]*)\"[^{}]*?\"CapabilityString\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\""))
                    if (string.Equals(x.Groups[1].Value.Trim(), model.Trim(), StringComparison.OrdinalIgnoreCase) && x.Groups[2].Value.Contains("vcp("))
                        return Regex.Unescape(x.Groups[2].Value);
            }
            catch { }
            return null;
        }

        static string LiveCaps(Rectangle bounds)
        {
            return With(bounds, h =>
            {
                for (int tries = 0; tries < 3; tries++)
                {
                    if (tries > 0) Thread.Sleep(300);
                    uint len;
                    if (!GetCapabilitiesStringLength(h, out len) || len == 0 || len > 65536) continue;
                    var sb = new StringBuilder((int)len + 1);
                    if (CapabilitiesRequestAndCapabilitiesReply(h, sb, len) && sb.ToString().IndexOf("vcp(", StringComparison.OrdinalIgnoreCase) >= 0) return sb.ToString();
                }
                return null;
            }, null);
        }

        // key: which monitor (its name), so the list can be remembered. fresh: ask the monitor even if it's remembered.
        // Standard settings a monitor may answer without listing them. Maker-only codes aren't asked for:
        // an unknown one can be anything (on one ASUS it's the power mode), so it isn't safe to test.
        static readonly byte[] ProbeCodes = { 0x10, 0x12, 0x87, 0x8A, 0x90, 0x6C, 0x6E, 0x70, 0x62, 0x8D, 0xDC };

        // Whether an unlisted setting really changes when sent (tested once per monitor, then remembered).
        static string TestedFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MouseSettingsApp", "monitor_tested.txt"); } }
        static Dictionary<string, bool> ReadTested()
        {
            var d = new Dictionary<string, bool>();
            try
            {
                if (File.Exists(TestedFile))
                    foreach (var line in File.ReadAllLines(TestedFile))
                    {
                        var p = line.Split('\t');
                        if (p.Length == 3) d[p[0] + "\t" + p[1]] = p[2] == "1";
                    }
            }
            catch { }
            return d;
        }
        static void SaveTested(Dictionary<string, bool> d)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TestedFile));
                File.WriteAllLines(TestedFile, d.Select(kv => kv.Key + "\t" + (kv.Value ? "1" : "0")).ToArray());
            }
            catch { }
        }
        // Sends a nearby value, checks the monitor took it, then puts the old value back.
        static bool TryWrite(Rectangle bounds, Feature f)
        {
            int orig = f.Cur, v;
            bool list = f.Values != null;
            if (f.Code == 0x8D) v = orig == 1 ? 2 : 1;
            else if (list) { var others = f.Values.Where(x => x != orig).ToList(); if (others.Count == 0) return false; v = others.OrderBy(x => Math.Abs(x - orig)).First(); }
            else v = orig > 0 ? orig - 1 : orig + 1;
            bool took = SetAndCheck(bounds, f.Code, v, list) == v;
            for (int i = 0; i < 3; i++) { if (SetAndCheck(bounds, f.Code, orig, list) == orig) break; Thread.Sleep(300); }
            return took;
        }
        public static List<Feature> ReadMenu(Rectangle bounds, string key, bool fresh, out string model)
        {
            string caps = fresh || string.IsNullOrEmpty(key) ? null : CachedCaps(key);
            if (caps == null)
            {
                caps = LiveCaps(bounds);
                if (caps != null && !string.IsNullOrEmpty(key)) SaveCaps(key, caps);
            }
            if (caps == null && !string.IsNullOrEmpty(key)) caps = CachedCaps(key) ?? AsusCaps(key);
            model = null;
            var list = new List<Feature>();
            if (string.IsNullOrEmpty(caps)) return list;
            var mm = Regex.Match(caps, @"model\(([^)]*)\)", RegexOptions.IgnoreCase);
            if (mm.Success) model = mm.Groups[1].Value.Trim();

            // vcpname(E0(Overdrive) E1(...)): names some monitors give their own settings
            var makerNames = new Dictionary<int, string>();
            int vn = caps.IndexOf("vcpname(", StringComparison.OrdinalIgnoreCase);
            if (vn >= 0)
                foreach (Match x in Regex.Matches(Inner(caps, vn + 7), @"([0-9A-Fa-f]{2})\s*\(([^()]*)\)"))
                    makerNames[Convert.ToInt32(x.Groups[1].Value, 16)] = x.Groups[2].Value.Trim();

            int at = -1;
            foreach (Match x in Regex.Matches(caps, @"vcp\(", RegexOptions.IgnoreCase)) { at = x.Index; break; }
            if (at < 0) return list;
            string body = Inner(caps, at + 3);
            var codes = new List<KeyValuePair<int, List<int>>>();
            int i = 0;
            while (i < body.Length)
            {
                while (i < body.Length && !Uri.IsHexDigit(body[i])) i++;
                if (i + 1 >= body.Length) break;
                if (!Uri.IsHexDigit(body[i + 1])) { i++; continue; }   // a sloppy one-digit code: skip it
                int code = Convert.ToInt32(body.Substring(i, 2), 16);
                i += 2;
                List<int> vals = null;
                int j = i;
                while (j < body.Length && body[j] == ' ') j++;
                if (j < body.Length && body[j] == '(')
                {
                    string inner = Inner(body, j);
                    vals = Regex.Matches(inner, "[0-9A-Fa-f]{2}").Cast<Match>().Select(v => Convert.ToInt32(v.Value, 16)).Distinct().ToList();
                    i = j + inner.Length + 2;
                }
                codes.Add(new KeyValuePair<int, List<int>>(code, vals));
            }

            // Many monitors answer settings they leave out of their list (an MSI hides its picture mode, black
            // levels and resets): ask for the common ones too, and keep only the ones that answer.
            var listed = new HashSet<int>(codes.Select(kv => kv.Key));
            var probed = new HashSet<byte>();
            foreach (byte c in ProbeCodes)
                if (!listed.Contains(c)) { codes.Add(new KeyValuePair<int, List<int>>(c, null)); probed.Add(c); }

            var userNames = UserNames(key);
            var seen = new HashSet<int>();
            foreach (var kv in codes)
            {
                byte c = (byte)kv.Key;
                if (Hidden.Contains(c) || !seen.Add(c)) continue;
                string name;
                bool known = KnownNames.TryGetValue(c, out name);
                bool maker = !known && c >= 0xD0;
                if (!known && !maker) continue;
                string mn;
                if (maker) name = userNames.TryGetValue(c, out mn) ? mn : makerNames.TryGetValue(c, out mn) && mn.Length > 0 ? mn : "Monitor-only " + c.ToString("X2");
                Dictionary<int, string> labels = null;
                if (maker && name.Contains("|"))
                {
                    var parts = name.Split('|');
                    name = parts[0].Trim();
                    labels = new Dictionary<int, string>();
                    foreach (var p in parts.Skip(1))
                    {
                        int eq = p.IndexOf('='), lv;
                        if (eq > 0 && int.TryParse(p.Substring(0, eq).Trim(), out lv)) labels[lv] = p.Substring(eq + 1).Trim();
                    }
                }
                var f = new Feature { Code = c, Name = name, Values = kv.Value, Maker = maker, Action = c == 0x04 || c == 0x05 || c == 0x08, Risky = c == 0x60, Labels = labels };
                list.Add(f);
            }
            // current values
            With(bounds, h =>
            {
                foreach (var f in list)
                {
                    if (f.Action && !probed.Contains(f.Code)) continue;
                    uint cur, max;
                    // a setting the monitor didn't list gets one try (most don't answer); listed ones get a retry
                    int maxTries = probed.Contains(f.Code) ? 1 : 2;
                    for (int tries = 0; tries < maxTries; tries++)
                    {
                        if (tries > 0) Thread.Sleep(40);
                        if (GetVCPFeatureAndVCPFeatureReply(h, f.Code, IntPtr.Zero, out cur, out max)) { f.Cur = (int)(f.Values != null ? cur & 0xFF : cur); f.Max = (int)max; break; }
                    }
                }
                return true;
            }, false);
            // a monitor can report a choice it didn't list (an MSI reads 6 after being sent 4): show it rather than a blank box
            foreach (var f in list)
                if (f.Values != null && f.Cur >= 0 && !f.Values.Contains(f.Cur)) { f.Values = f.Values.Concat(new[] { f.Cur }).OrderBy(v => v).ToList(); }
            // a setting found by asking: drop it if the monitor didn't answer; give an unlisted picture mode its choices
            list = list.Where(f => !probed.Contains(f.Code) || f.Cur >= 0).ToList();
            foreach (var f in list)
            {
                if (!probed.Contains(f.Code) || f.Action) continue;
                if (f.Code == 0xDC && f.Max >= 1 && f.Max <= 40)
                {
                    f.Values = Enumerable.Range(0, f.Max + 1).ToList();
                    f.Labels = f.Values.ToDictionary(v => v, v => "Mode " + (v + 1));
                }
                else if (f.Code == 0x8D) { f.Values = new List<int> { 1, 2 }; f.Cur &= 0xFF; }
            }
            // keep an unlisted setting only if the monitor really changes it (an MSI answers its picture mode but ignores changes)
            if (probed.Count > 0 && !string.IsNullOrEmpty(key))
            lock (Bus)   // one test at a time: two reads testing the same monitor would undo each other
            {
                var tested = ReadTested();
                bool changed = false;
                foreach (var f in list.Where(x => probed.Contains(x.Code) && !x.Action && x.Cur >= 0).ToList())
                {
                    string tk = key + "\t" + f.Code.ToString("X2");
                    bool ok;
                    // a setting can be locked by the picture mode (an MSI in FPS mode), so Read again tests a failed one again
                    if (!tested.TryGetValue(tk, out ok) || (fresh && !ok)) { ok = TryWrite(bounds, f); tested[tk] = ok; changed = true; }
                    if (!ok) list.Remove(f);
                }
                if (changed)
                {
                    SaveTested(tested);
                    // the tests put every value back; read them again so the menu shows what the monitor has now
                    try
                    {
                        var rv = ReadValues(bounds, list.Where(x => !x.Action).ToList());
                        foreach (var f in list) { int v; if (!f.Action && rv.TryGetValue(f.Code, out v)) f.Cur = f.Values != null ? v & 0xFF : v; }
                    }
                    catch { }
                }
            }
            else list = list.Where(f => !probed.Contains(f.Code)).ToList();
            // keep: actions, lists with choices, and values the monitor answered with a usable range
            // (a monitor-only value with a big range is usually a counter or packed data, not a setting)
            list = list.Where(f => f.Action || (f.Values != null && f.Values.Count > 0 && f.Cur >= 0)
                || (f.Values == null && f.Cur >= 0 && f.Max > 0 && f.Max <= (f.Maker ? 100 : 10000) && f.Cur <= f.Max)).ToList();
            return list.OrderBy(f => f.Action ? 1000 : Array.IndexOf(Order, f.Code) >= 0 ? Array.IndexOf(Order, f.Code) : 500 + f.Code).ToList();
        }

        // Names the user gave a monitor's own settings ("Name settings"), per monitor.
        static string NamesFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MouseSettingsApp", "monitor_names.txt"); } }

        public static Dictionary<byte, string> UserNames(string key)
        {
            var d = new Dictionary<byte, string>();
            try
            {
                if (!string.IsNullOrEmpty(key) && File.Exists(NamesFile))
                    foreach (var line in File.ReadAllLines(NamesFile))
                    {
                        var p = line.Split('\t');
                        byte c;
                        if (p.Length == 3 && p[0] == key && byte.TryParse(p[1], System.Globalization.NumberStyles.HexNumber, null, out c) && p[2].Trim().Length > 0) d[c] = p[2].Trim();
                    }
            }
            catch { }
            return d;
        }

        public static void SaveName(string key, byte code, string name)
        {
            try
            {
                string pre = key + "\t" + code.ToString("X2") + "\t";
                var lines = File.Exists(NamesFile) ? File.ReadAllLines(NamesFile).Where(l => !l.StartsWith(pre)).ToList() : new List<string>();
                if (!string.IsNullOrWhiteSpace(name)) lines.Add(pre + name.Trim().Replace("\t", " "));
                File.WriteAllLines(NamesFile, lines.ToArray());
            }
            catch { }
        }

        // The current value of each setting (missing if it didn't answer).
        public static Dictionary<byte, int> ReadValues(Rectangle bounds, IList<Feature> fs)
        {
            return With(bounds, h =>
            {
                var d = new Dictionary<byte, int>();
                foreach (var f in fs)
                {
                    uint cur, max;
                    for (int tries = 0; tries < 2; tries++)
                    {
                        if (tries > 0) Thread.Sleep(50);
                        if (GetVCPFeatureAndVCPFeatureReply(h, f.Code, IntPtr.Zero, out cur, out max)) { d[f.Code] = (int)(f.Values != null ? cur & 0xFF : cur); break; }
                    }
                }
                return d;
            }, new Dictionary<byte, int>());
        }

        // What's inside the parentheses that start at s[open].
        static string Inner(string s, int open)
        {
            int depth = 0;
            for (int k = open; k < s.Length; k++)
            {
                if (s[k] == '(') depth++;
                else if (s[k] == ')') { depth--; if (depth == 0) return s.Substring(open + 1, k - open - 1); }
            }
            return s.Substring(Math.Min(s.Length, open + 1));
        }

    }

    // A full-screen test: a list of screens to step through. Click or Space for the next one, right-click or Left for
    // the one before, Esc to close.
    class ScreenTest : Form
    {
        readonly string[] names;
        readonly Action<Graphics, Rectangle>[] steps;
        int idx;
        DateTime hintUntil;
        readonly System.Windows.Forms.Timer hintTimer = new System.Windows.Forms.Timer { Interval = 250 };
        Point lastMouse;

        public ScreenTest(Rectangle bounds, string[] names, Action<Graphics, Rectangle>[] steps)
        {
            this.names = names; this.steps = steps;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;
            BackColor = Color.Black;
            Text = "GearDeck monitor test";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            hintTimer.Tick += delegate { if (DateTime.Now > hintUntil) { hintTimer.Stop(); Cursor.Hide(); cursorHidden = true; Invalidate(); } };
            ShowHint();
        }
        bool cursorHidden;

        void ShowHint()
        {
            hintUntil = DateTime.Now.AddSeconds(2.5);
            if (cursorHidden) { Cursor.Show(); cursorHidden = false; }
            hintTimer.Start();
            Invalidate();
        }

        void Go(int d)
        {
            int n = idx + d;
            if (n >= steps.Length) { Close(); return; }
            idx = Math.Max(0, n);
            ShowHint();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Right || e.KeyCode == Keys.Down || e.KeyCode == Keys.Enter || e.KeyCode == Keys.PageDown) Go(1);
            else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Up || e.KeyCode == Keys.Back || e.KeyCode == Keys.PageUp) Go(-1);
        }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button == MouseButtons.Left) Go(1);
            else if (e.Button == MouseButtons.Right) Go(-1);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Math.Abs(e.X - lastMouse.X) + Math.Abs(e.Y - lastMouse.Y) > 6) { lastMouse = e.Location; if (DateTime.Now > hintUntil) ShowHint(); }
        }
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            hintTimer.Stop();
            if (cursorHidden) { Cursor.Show(); cursorHidden = false; }
            base.OnFormClosed(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            try { steps[idx](g, ClientRectangle); } catch { g.Clear(Color.Black); }
            if (DateTime.Now <= hintUntil)
            {
                string text = names[idx] + "   " + (idx + 1) + " / " + steps.Length + "      Click or Space: next   ·   Right-click: back   ·   Esc: stop";
                var f = Ui.Small;
                var size = TextRenderer.MeasureText(text, f);
                var r = new Rectangle((Width - size.Width) / 2 - 18, Height - size.Height - 60, size.Width + 36, size.Height + 18);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var p = Ui.Round(r, r.Height / 2f))
                using (var b = new SolidBrush(Color.FromArgb(215, 20, 20, 24)))
                using (var pen = new Pen(Color.FromArgb(120, 255, 255, 255)))
                { g.FillPath(b, p); g.DrawPath(pen, p); }
                TextRenderer.DrawText(g, text, f, r, Color.FromArgb(240, 240, 244), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

        // ---- the screens
        public static Action<Graphics, Rectangle> Solid(Color c) { return (g, r) => g.Clear(c); }

        // A smooth gradient on top and 32 steps below: smooth should look smooth, and every step should be visible.
        public static Action<Graphics, Rectangle> Gradient(Color c)
        {
            return (g, r) =>
            {
                g.Clear(Color.Black);
                var top = new Rectangle(r.X, r.Y, r.Width, r.Height / 2);
                using (var b = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(r.X - 1, r.Y, r.Width + 2, top.Height), Color.Black, c, 0f))
                    g.FillRectangle(b, top);
                int steps = 32;
                for (int i = 0; i < steps; i++)
                {
                    double t = i / (double)(steps - 1);
                    var col = Color.FromArgb((int)(c.R * t), (int)(c.G * t), (int)(c.B * t));
                    int x0 = r.X + r.Width * i / steps, x1 = r.X + r.Width * (i + 1) / steps;
                    using (var b = new SolidBrush(col)) g.FillRectangle(b, x0, top.Bottom, x1 - x0, r.Height - top.Height);
                }
            };
        }

        // Boxes just above black (or just below white) with their level written on: count how many you can tell apart.
        public static Action<Graphics, Rectangle> Levels(bool dark)
        {
            return (g, r) =>
            {
                g.Clear(dark ? Color.Black : Color.White);
                int n = 20, cols = 10, w = r.Width / (cols + 2), h = r.Height / 5;
                for (int i = 0; i < n; i++)
                {
                    int lv = dark ? i + 1 : 254 - i;
                    int cx = r.X + w + (i % cols) * w, cy = r.Y + h + (i / cols) * (h + h / 2);
                    var box = new Rectangle(cx + 6, cy, w - 12, h);
                    using (var b = new SolidBrush(Color.FromArgb(lv, lv, lv))) g.FillRectangle(b, box);
                    TextRenderer.DrawText(g, lv.ToString(), Ui.Small, new Rectangle(box.X, box.Bottom + 4, box.Width, 24), dark ? Color.FromArgb(90, 90, 90) : Color.FromArgb(150, 150, 150), TextFormatFlags.HorizontalCenter);
                }
                TextRenderer.DrawText(g, dark ? "Black level: the more dark boxes you can see, the better your screen shows shadows." : "White level: the more light boxes you can see, the better your screen shows highlights.",
                    Ui.Base, new Rectangle(r.X, r.Bottom - h, r.Width, 40), dark ? Color.FromArgb(110, 110, 110) : Color.FromArgb(120, 120, 120), TextFormatFlags.HorizontalCenter);
            };
        }

        // One-pixel lines and checks, plus small text: they should look even and sharp, not blurry or striped.
        public static Action<Graphics, Rectangle> Sharpness()
        {
            return (g, r) =>
            {
                g.Clear(Color.White);
                using (var bmp = new Bitmap(2, 2))
                {
                    bmp.SetPixel(0, 0, Color.Black); bmp.SetPixel(1, 1, Color.Black); bmp.SetPixel(1, 0, Color.White); bmp.SetPixel(0, 1, Color.White);
                    using (var tb = new TextureBrush(bmp)) g.FillRectangle(tb, r.X, r.Y, r.Width / 3, r.Height / 2);
                }
                using (var bmp = new Bitmap(2, 1))
                {
                    bmp.SetPixel(0, 0, Color.Black); bmp.SetPixel(1, 0, Color.White);
                    using (var tb = new TextureBrush(bmp)) g.FillRectangle(tb, r.X + r.Width / 3, r.Y, r.Width / 3, r.Height / 2);
                }
                using (var bmp = new Bitmap(1, 2))
                {
                    bmp.SetPixel(0, 0, Color.Black); bmp.SetPixel(0, 1, Color.White);
                    using (var tb = new TextureBrush(bmp)) g.FillRectangle(tb, r.X + 2 * r.Width / 3, r.Y, r.Width - 2 * r.Width / 3, r.Height / 2);
                }
                int y = r.Y + r.Height / 2 + 24;
                foreach (float pt in new[] { 7f, 8f, 9f, 10f, 12f, 16f })
                    using (var f = new Font("Segoe UI", pt))
                    {
                        TextRenderer.DrawText(g, pt + " pt   The quick brown fox jumps over the lazy dog. 0123456789 ilI1| O0o", f, new Point(r.X + 40, y), Color.Black, TextFormatFlags.NoPrefix);
                        y += f.Height + 8;
                    }
            };
        }
    }

    // A small colored tag like "INPUT RANGE".
    class TagChip : Control
    {
        static readonly Font TagFont = new Font("Segoe UI Semibold", 7.5F);
        public TagChip(string text) { Text = text; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Size = new Size(TextRenderer.MeasureText(text, TagFont).Width + 14, 20); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var bg = Parent != null ? Parent.BackColor : Ui.Page;
            g.Clear(bg);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var p = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 5))
            {
                using (var b = new SolidBrush(Ui.Mix(bg, Ui.Accent, 0.18))) g.FillPath(b, p);
                using (var pen = new Pen(Ui.Mix(bg, Ui.Accent, 0.55))) g.DrawPath(pen, p);
            }
            Ui.DrawText(g, Text, Ui.Zf(TagFont), ClientRectangle, Ui.Mix(Ui.Accent, Ui.Text, Ui.Dark ? 0.45 : 0.1), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    // Keyboard picture for the travel test: each key fills up as it is pressed deeper.
    class TravelGrid : Control
    {
        public int[,] Keys, Depth;
        public int MaxUm = 3500;
        public static Func<int, string> NameOf;
        static Font tiny;   // for names that don't fit
        public TravelGrid()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (Keys == null)
            {
                Ui.DrawText(g, "Waiting for the keyboard...", Ui.Zf(Ui.Base), ClientRectangle, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            int cols = 0;
            for (int r = 0; r < 6; r++) for (int c = 0; c < 21; c++) if (Keys[r, c] != 0) cols = Math.Max(cols, c + 1);
            if (cols == 0) return;
            float w = (Width - 2) / (float)cols, h = (Height - 2) / 6f;
            for (int r = 0; r < 6; r++)
                for (int c = 0; c < cols; c++)
                {
                    int code = Keys[r, c];
                    if (code == 0) continue;
                    // Space spreads over the empty cells next to it (up to 3 each side), like a real space bar.
                    int c0 = c, c1 = c;
                    if (code == 44)
                    {
                        while (c0 > 0 && c - c0 < 3 && Keys[r, c0 - 1] == 0) c0--;
                        while (c1 < cols - 1 && c1 - c < 3 && Keys[r, c1 + 1] == 0) c1++;
                    }
                    var box = new RectangleF(1 + c0 * w + 2, 1 + r * h + 2, (c1 - c0 + 1) * w - 4, h - 4);
                    using (var path = Ui.Round(box, 6))
                    {
                        using (var b = new SolidBrush(Ui.ButtonBg)) g.FillPath(b, path);
                        int d = Depth == null ? 0 : Depth[r, c];
                        if (d > 20)
                        {
                            float frac = Math.Min(1f, d / (float)MaxUm);
                            var old = g.Clip;
                            g.SetClip(path);
                            using (var b = new SolidBrush(Ui.Accent)) g.FillRectangle(b, box.X, box.Bottom - box.Height * frac, box.Width, box.Height * frac);
                            g.Clip = old;
                        }
                        using (var pen = new Pen(Ui.ButtonBorder)) g.DrawPath(pen, path);
                        bool deep = d > MaxUm / 2;
                        string name = NameOf != null ? NameOf(code) : code.ToString();
                        var font = Ui.Small;
                        if (TextRenderer.MeasureText(name, Ui.Zf(font)).Width > box.Width - 2)
                        {
                            if (tiny == null || tiny.Size != font.Size * 0.8f) tiny = new Font(font.FontFamily, font.Size * 0.8f);
                            font = tiny;
                        }
                        Ui.DrawText(g, name, Ui.Zf(font), Rectangle.Round(box), deep ? Color.White : Ui.ButtonText,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                    }
                }
        }
    }

    // A round color sample that can be selected.
    class ColorDot : Control
    {
        public Color Dot = Color.White;
        public bool Selected;
        public ColorDot()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Ui.Page);
            if (Selected) using (var pen = new Pen(Ui.Accent, 3f)) g.DrawEllipse(pen, 2, 2, Width - 5, Height - 5);
            using (var b = new SolidBrush(Enabled ? Dot : Ui.Gray)) g.FillEllipse(b, 7, 7, Width - 15, Height - 15);
            using (var pen = new Pen(Ui.Border)) g.DrawEllipse(pen, 7, 7, Width - 15, Height - 15);
        }
    }

    // A titled slider with a value on the right and "slower / faster" hints under it.
    // A label that greys out flatly when turned off, instead of Windows' blurry etched look.
    class PlainLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled) { base.OnPaint(e); return; }
            var flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis;
            if (TextAlign == ContentAlignment.TopRight || TextAlign == ContentAlignment.MiddleRight || TextAlign == ContentAlignment.BottomRight) flags |= TextFormatFlags.Right;
            else if (TextAlign == ContentAlignment.TopCenter || TextAlign == ContentAlignment.MiddleCenter || TextAlign == ContentAlignment.BottomCenter) flags |= TextFormatFlags.HorizontalCenter;
            Ui.DrawText(e.Graphics, Text, Ui.Zf(Font), ClientRectangle, Ui.Mix(Ui.Muted, BackColor.A == 0 && Parent != null ? Parent.BackColor : BackColor, 0.35), flags);
        }
    }

    // A slider drawn in the app's own look: a thin track filled with the accent color up to a round thumb.
    class FlatSlider : Control
    {
        int min, max = 10, val;
        bool dragging, hover;
        public int TickFrequency = 1, SmallChange = 1, LargeChange = 1;
        public event EventHandler ValueChanged;

        public FlatSlider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
            TabStop = true;
        }

        public int Minimum { get { return min; } set { min = value; if (max < min) max = min; Value = val; Invalidate(); } }
        public int Maximum { get { return max; } set { max = value; if (min > max) min = max; Value = val; Invalidate(); } }
        public int Value
        {
            get { return val; }
            set
            {
                int v = Math.Max(min, Math.Min(max, value));
                if (v == val) return;
                val = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        const int Pad = 12;
        float XFor(int v) { return Pad + (Width - 2 * Pad) * (max == min ? 0f : (v - min) / (float)(max - min)); }
        int ValueAt(int x)
        {
            if (Width <= 2 * Pad || max == min) return min;
            double f = Math.Max(0, Math.Min(1, (x - Pad) / (double)(Width - 2 * Pad)));
            return min + (int)Math.Round(f * (max - min));
        }
        float TrackY { get { return Height / 2f - 2; } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            dragging = true;
            Capture = true;
            Value = ValueAt(e.X);
        }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (dragging) Value = ValueAt(e.X); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = false; Capture = false; Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (Focused) Value += e.Delta > 0 ? SmallChange : -SmallChange;
        }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnParentBackColorChanged(EventArgs e) { Invalidate(); base.OnParentBackColorChanged(e); }
        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) Value -= SmallChange;
            else if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) Value += SmallChange;
            else if (e.KeyCode == Keys.PageDown) Value -= LargeChange;
            else if (e.KeyCode == Keys.PageUp) Value += LargeChange;
            else if (e.KeyCode == Keys.Home) Value = min;
            else if (e.KeyCode == Keys.End) Value = max;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var bg = Parent != null ? Parent.BackColor : Ui.Page;
            g.Clear(bg);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float y = TrackY, x0 = Pad, x1 = Width - Pad, xv = XFor(val);
            var accent = Enabled ? Ui.Accent : Ui.Mix(Ui.Muted, bg, 0.45);
            var track = Ui.Mix(Ui.Border, bg, Ui.Dark ? 0.25 : 0.1);

            // tick dots under the track
            int step = Math.Max(1, TickFrequency);
            if ((max - min) / step <= 40)
                using (var tb = new SolidBrush(Ui.Mix(Ui.Muted, bg, 0.5)))
                    for (int v = min; v <= max; v += step)
                    {
                        float tx = XFor(v);
                        g.FillEllipse(tb, tx - 1.5f, y + 12, 3, 3);
                    }

            using (var p = Ui.Round(new RectangleF(x0, y, x1 - x0, 4), 2))
            using (var b = new SolidBrush(track)) g.FillPath(b, p);
            if (xv > x0 + 0.5f)
                using (var p = Ui.Round(new RectangleF(x0, y, xv - x0, 4), 2))
                using (var b = new SolidBrush(accent)) g.FillPath(b, p);

            float r = dragging ? 10f : hover || Focused ? 9.5f : 9f;
            float cy = y + 2;
            if (Enabled && (hover || dragging || Focused))
                using (var halo = new SolidBrush(Color.FromArgb(Ui.Dark ? 60 : 45, Ui.Accent)))
                    g.FillEllipse(halo, xv - r - 5, cy - r - 5, (r + 5) * 2, (r + 5) * 2);
            using (var b = new SolidBrush(Ui.Dark ? Color.FromArgb(245, 246, 248) : Color.White)) g.FillEllipse(b, xv - r, cy - r, r * 2, r * 2);
            using (var pen = new Pen(accent, 3f)) g.DrawEllipse(pen, xv - r + 1.5f, cy - r + 1.5f, r * 2 - 3, r * 2 - 3);
        }
    }

    class SliderRow : Panel
    {
        public readonly FlatSlider Bar;
        readonly Label valueLabel;
        readonly Func<int, string> format;
        public event EventHandler Changed;

        public SliderRow(string title, string left, string right, int min, int max, Func<int, string> fmt)
        {
            format = fmt;
            Size = new Size(640, 96);
            // Kept to the top 82 of the 96, so rows placed 96 apart have a clear gap between them.
            var t = new PlainLabel { Text = title, Font = Ui.Bold, Location = new Point(0, 0), Size = new Size(460, 26) };
            valueLabel = new PlainLabel { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(460, 0), Size = new Size(180, 26), TextAlign = ContentAlignment.TopRight };
            Bar = new FlatSlider { Location = new Point(0, 24), Size = new Size(640, 38), Cursor = Cursors.Hand };
            Bar.Maximum = max; Bar.Minimum = min;
            var l = new PlainLabel { Text = left, Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(6, 60), Size = new Size(200, 22) };
            var r = new PlainLabel { Text = right, Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(434, 60), Size = new Size(200, 22), TextAlign = ContentAlignment.TopRight };
            Controls.AddRange(new Control[] { t, valueLabel, Bar, l, r });
            Bar.ValueChanged += delegate
            {
                valueLabel.Text = format(Bar.Value);
                if (Changed != null) Changed(this, EventArgs.Empty);
            };
            valueLabel.Text = format(Bar.Value);
        }

        public int Value
        {
            get { return Bar.Value; }
            set { Bar.Value = Math.Max(Bar.Minimum, Math.Min(Bar.Maximum, value)); valueLabel.Text = format(Bar.Value); }
        }
    }

    // ------------------------------------------------------------------ Main window
    class MainForm : Form
    {
        MouseState baseline;          // what Windows has saved right now
        bool startHidden, loading, exiting, testOn, trayHintShown;
        public bool LaunchInstalledAfterExit, DeleteInstallAfterExit;

        NotifyIcon tray;
        Panel[] pages;
        NavButton[] navButtons;
        SliderRow speed, dbl, wheel, hwheel, hover, dblArea, drag;
        CheckBox chkPrecision, chkTrails, chkVanish, chkSonar, chkSnap, chkSwap, chkClickLock, chkStartup, chkTray;
        Label startupDesc;
        const string StartupText = "Runs quietly in the tray next to the clock, so it's ready when you need it.";
        CheckBox chkFocus, chkShadow, chkScrollInactive;

        // DPI & polling page
        const int PageHw = 3, PageDpi = 4, PageTest = 5, PageKb = 6, PageKr = 7, PageKt = 8, PageKl = 9, PageApp = 13, PageCt = 14, PageVib = 15, PageCs = 16, PagePt = 17, PageCal = 18, PagePs = 19, PageKeys = 20, PageBtns = 21, PageSticks = 22, PageMon = 23, PageMonTest = 24, PageMonOsd = 25, PageLayout = 26, PageNet = 27, PageDelay = 28, PageOpt = 29, PageGames = 30;

        // Polling rate + DPI control (Logitech mice)
        Label rateLabel, rateNow, dpiNow, kbLabel;
        Button[] dpiBtns;
        NumberBox dpiBox;
        Button dpiSetBtn;
        string kbName, kbBrand;
        SliderRow keyDelay, keyRate;
        CheckBox chkSticky, chkFilter, chkToggleKeys;
        Button[] rateBtns;
        IMouseCtl logi;              // the mouse the DPI & Hz page talks to (Logitech or Razer)
        string activeVid;            // vendor of the mouse you are moving ("046d", "1532", ...), null = not known yet
        string activeMouseName;      // its name, for the sidebar
        string activePid;            // its product id (a receiver's id for wireless mice)
        IntPtr activeHandle, otherHandle;
        int otherMoves, otherSince;
        readonly Dictionary<IntPtr, string> rawPaths = new Dictionary<IntPtr, string>();
        List<HidppPort> logiPorts;
        bool logiSearching, rateBusy;
        readonly object logiLock = new object();
        readonly List<int> dpiTries = new List<int>();

        // Test buttons page
        ButtonTester tester;
        Label testerInfo;


        Label mouseLabel, pollValue, dpiValue, effectiveLabel, calcResult;
        Button softwareBtn, useSpeedBtn;
        Panel testPad;
        NumberBox newDpiBox;
        Button[] distanceBtns;
        double distanceInches = 10 / 2.54;
        int measuredDpi, suggestedSpeed;
        bool measuring;
        long sumX, sumY;
        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastEventMs = -1;
        readonly List<double> intervals = new List<double>();
        double lastMoveMs = -1e9;
        System.Windows.Forms.Timer pollTimer;
        IntPtr rawBuffer = Marshal.AllocHGlobal(256);
        Label testBox, status, installInfo;
        Button keepBtn, undoBtn, defaultsBtn, installBtn, uninstallBtn;

        public MainForm(bool hidden)
        {
            current = this;
            startHidden = hidden;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "GearDeck";
            Font = Ui.Base;
            BackColor = Ui.Page;
            ForeColor = Ui.Text;
            ClientSize = new Size(920, 734);
            FormBorderStyle = FormBorderStyle.Sizable;      // drag the edges or maximize to make it bigger
            MaximizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = new Icon(ThemeIcon.PathOrDefault); } catch { try { Icon = new Icon(Path.Combine(Store.AppDir, "app.ico")); } catch { } }

            BuildHeader();
            BuildNav();
            BuildPages();
            BuildBottomBar();
            BuildTray();
            ResumeLayout(false);

            baseline = MouseState.ReadFromWindows().Normalized();
            ShowState(baseline);
            RebuildTrayMenu();
            RefreshAppPage();
            ApplyDevices(Devices.Detect(), false);
            StartUpdateTimer();
            int lastPage = Store.LastPage - 1, startGroup = Store.StartGroup;
            ApplyNavLayout(false);
            navButtons[4].Sub = "Network adapters";
            LoadNetwork();       // fills in the Network entry in the sidebar
            if (startGroup > 0) SelectPage(PageForGroup(startGroup - 1));
            else SelectPage(lastPage >= 0 && lastPage < pages.Length && PageAvailable(lastPage) ? lastPage : FirstShownPage());
            CheckDevicesSoon();
            StartLogiSearch();
            SetStatus(Store.IsRunningInstalled || Installer.IsInstalled
                ? "Move a slider or tick a box. It changes right away and is saved for next time."
                : "Tip: open the \"App\" page and click \"Install on this PC\" to add it to your Start menu.");

            try { if (File.Exists(Path.Combine(Store.AppDir, "Publish-GearDeck.ps1"))) Store.PublishDir = Store.AppDir; } catch { }
            CheckWhatsNew();
            Shown += delegate { BeginInvoke((Action)OfferInstall); };
            batteryTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            batteryTimer.Tick += delegate { CheckLowBattery(); };
            batteryTimer.Start();

            FixInputs(this);
            UpdateModeButtons();
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnWindowsThemeChanged;

            var rateTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            rateTimer.Tick += delegate { rateTimer.Interval = 30000; CheckSavedPollRate(); };
            rateTimer.Start();

            FormClosing += OnFormClosing;
            FormClosed += delegate
            {
                StopPad();
                CancelCalibration(false);
                PsDisconnect();
                SwDisconnect();
                if (monHooked) Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
                if (monRevert != null) { try { Displays.Restore(monRevert); } catch { } monRevert = null; }
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnWindowsThemeChanged;
                if (logiPorts != null) foreach (var port in logiPorts) port.Dispose();
                tray.Visible = false;
                tray.Dispose();
            };
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden)
            {
                startHidden = false;
                if (!IsHandleCreated) CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        // ---------------- building the window

        void BuildHeader()
        {
            // The app name sits at the top of the dark sidebar (built in BuildNav).
        }

        static Bitmap DrawLogo(int s) { return Logo.Draw(s); }
        void BuildNav()
        {
            var nav = new Panel { Bounds = new Rectangle(0, 0, 210, 734), BackColor = Ui.Sidebar };
            navPanel = nav;
            logo = new PictureBox { Bounds = new Rectangle(20, 22, 28, 28), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Ui.Sidebar };
            logo.Image = DrawLogo(56);
            nav.Controls.Add(logo);
            navTitle = new Label { Text = "GearDeck", Font = new Font("Segoe UI", 13F, FontStyle.Bold), ForeColor = Ui.SidebarTitle, Location = new Point(54, 22), Size = new Size(150, 30), BackColor = Ui.Sidebar };
            nav.Controls.Add(navTitle);
            string[] names = { "Mouse", "Keyboard", "Controller", "Monitor", "Network", "Input delay", "App" };
            string[] icons = { "\uE962", "\uE765", "\uE7FC", "\uE7F4", "\uE839", "\uE916", "\uE713" };
            navButtons = new NavButton[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                int idx = i;
                var b = new NavButton { Text = names[i], Icon = icons[i], Bounds = new Rectangle(12, 70 + i * 58, 186, 54) };
                b.Click += delegate { SelectPage(PageForGroup(idx)); };
                navButtons[i] = b;
                nav.Controls.Add(b);
            }
            Controls.Add(nav);
        }

        // Sidebar groups: pages in each group are reached with the tabs along the top.
        static readonly int[][] Groups = { new[] { 0, 1, 2, 3, 4, 5, 10 }, new[] { 6, 20, 7, 8, 9 }, new[] { 16, 22, 19, 14, 21, 17, 18, 15 }, new[] { 23, 25, 24 }, new[] { 27, 30 }, new[] { 28, 29 }, new[] { 13, 26 } };   // pages 11 and 12 were Profiles and Auto switch
        static readonly string[] TabNames = { "Pointer", "Clicking", "Scrolling", "DPI & Hz", "Measure", "Test buttons", "Settings", "Key response", "Travel test", "Lights", "More", null, null, "App", "Test", "Vibration", "Settings", "Polling test", "Calibrate", "Settings", "Key test", "Buttons", "Sticks", "Settings", "Screen test", "Monitor menu", "Layout", "Adapters", "Input delay", "Optimization", "Game profiles" };
        readonly int[] groupLast = { 0, 6, 16, 23, 27, 28, 13 };
        static readonly string[] TabIcons = { "\uE7C9", "\uE962", "\uE70D", "\uEC4A", "\uED5E", "\uE7FC", "\uE713", "\uE916", "\uE9D2", "\uEA80", "\uE712", null, null, "\uE713", "\uE7FC", "\uE877", "\uE713", "\uE9D9", "\uE7B7", "\uE713", "\uE765", "\uE8AF", "\uE9D2", "\uE713", "\uE790", "\uE8A1", "\uE80A", "\uE839", "\uE916", "\uE945", "\uE7FC" };
        Panel tabBar;
        int curPage = -1;
        Devices devs;
        System.Windows.Forms.Timer devTimer;
        bool devChecking;

        // Tabs that only make sense for some devices.
        bool PageAvailable(int page)
        {
            if (!Groups.Any(g => g.Contains(page))) return false;   // not in the sidebar (like the old Auto switch page)
            if (GroupHidden(GroupOf(page))) return false;            // its section is hidden on the Layout tab
            if (devs == null) return true;
            if (page == PageKr || page == PageKt || page == PageKl) return devs.KeyboardGrava;
            if (page == PageCs || page == PageSticks) return devs.PadTarantula && !devs.PadSony;
            if (page == PagePs) return devs.PadSony;
            if (page == PageCal) return devs.PadTarantula || devs.PadSony;
            if (page == PageVib) return devs.PadXInput || devs.PadSony || devs.PadSwitch;
            if (page == PagePt) return devs.PadXInput || devs.PadOther;
            return true;
        }

        int PageForGroup(int g)
        {
            if (PageAvailable(groupLast[g])) return groupLast[g];
            foreach (int pg in Groups[g]) if (PageAvailable(pg)) return pg;
            return Groups[g][0];
        }

        void ApplyDevices(Devices d, bool announce)
        {
            var old = devs;
            devs = d;
            navButtons[0].Sub = logi != null ? logi.ToString() : activeMouseName ?? d.Mouse ?? "No mouse found";
            navButtons[1].Sub = d.Keyboard ?? "No keyboard found";
            navButtons[2].Sub = d.Controller ?? "Not connected";
            navButtons[0].Dot = d.Mouse != null || logi != null ? 1 : 2;
            navButtons[1].Dot = d.Keyboard != null ? 1 : 2;
            navButtons[2].Dot = d.Controller != null ? 1 : 2;
            for (int i = 0; i < 3; i++) navButtons[i].Invalidate();
            ShowMonitorInfo();
            // Watch for display changes from the start, so the sidebar and Monitor page update right away.
            if (!monHooked) { monHooked = true; Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged; }
            PrefetchOsd();
            PsConnect();
            SwConnect();
            if (announce && old != null)
            {
                if (d.Controller != old.Controller) SetStatus(d.Controller != null ? "Controller connected: " + d.Controller : "Controller disconnected.");
                else if (d.Keyboard != old.Keyboard) SetStatus(d.Keyboard != null ? "Keyboard found: " + d.Keyboard : "Keyboard disconnected.");
                else if (d.Mouse != old.Mouse) SetStatus(d.Mouse != null ? "Mouse found: " + d.Mouse : "Mouse disconnected.");
            }
            if (curPage < 0) return;
            if (curPage == PageCal) UpdateCalChips();
            // Buttons tab opened before the controller was found (or it changed): read it now
            if (curPage == PageBtns && (old == null || old.Controller != d.Controller || old.PadGameSir != d.PadGameSir)) RefreshButtonsPage();
            if (!PageAvailable(curPage)) SelectPage(PageForGroup(GroupOf(curPage)));
            else UpdateTabBar(curPage);
        }

        void CheckDevicesSoon()
        {
            if (devTimer == null)
            {
                devTimer = new System.Windows.Forms.Timer { Interval = 1200 };
                devTimer.Tick += delegate { devTimer.Interval = 5000; CheckDevices(); };
            }
            devTimer.Stop();
            devTimer.Interval = 1200;
            devTimer.Start();
        }

        void CheckDevices()
        {
            if (devChecking) return;
            devChecking = true;
            Devices d = null;
            RunInBackground(() => { d = Devices.Detect(); }, () =>
            {
                devChecking = false;
                if (d != null && !d.SameAs(devs)) ApplyDevices(d, true);
            });
        }
        Button[] tabBtns;

        static int GroupOf(int page)
        {
            for (int g = 0; g < Groups.Length; g++) if (Array.IndexOf(Groups[g], page) >= 0) return g;
            return 0;
        }

        void BuildTabBar()
        {
            tabBar = new Panel { Bounds = new Rectangle(238, 30, 662, 42), BackColor = Ui.Page, Visible = false };
            // One rounded bar behind the visible tabs.
            tabBar.Paint += (s, e) =>
            {
                if (!(tabBar.Tag is Rectangle)) return;
                var r = Ui.Zr((Rectangle)tabBar.Tag);
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var p = Ui.Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), r.Height / 2f))
                {
                    using (var b = new SolidBrush(TabButton.Track)) g.FillPath(b, p);
                    using (var pen = new Pen(Ui.Mix(TabButton.Track, Ui.Border, 0.45))) g.DrawPath(pen, p);
                }
            };
            tabBtns = new Button[TabNames.Length];
            for (int i = 0; i < TabNames.Length; i++)
            {
                int idx = i;
                if (TabNames[i] == null) continue;
                var b = new TabButton { Text = TabNames[i], Icon = TabIcons[i], Bounds = new Rectangle(0, 5, 80, 32), UseMnemonic = false };
                b.Click += delegate { SelectPage(idx); };
                tabBtns[i] = b;
                tabBar.Controls.Add(b);
            }
            Controls.Add(tabBar);
        }

        void UpdateTabBar(int index)
        {
            var grp = Groups[GroupOf(index)];
            tabBar.Visible = grp.Count(pg => PageAvailable(pg)) > 1;
            int x = 0;
            for (int i = 0; i < tabBtns.Length; i++)
            {
                var b = tabBtns[i];
                if (b == null) continue;
                bool show = Array.IndexOf(grp, i) >= 0 && PageAvailable(i);
                b.Visible = show;
                if (!show) continue;
            }
            // Icons when they fit, centered in one rounded bar.
            var shown = grp.Where(pg => pg < tabBtns.Length && tabBtns[pg] != null && PageAvailable(pg)).Select(pg => (TabButton)tabBtns[pg]).ToList();
            const int barWidth = 662;   // normal size; zoomed below
            bool icons = shown.Sum(b => b.WidthFor(true) + 2) + 8 <= barWidth;
            int total = shown.Sum(b => b.WidthFor(icons) + 2) - 2 + 8;
            x = Math.Max(0, (barWidth - total) / 2) + 4;
            tabBar.Tag = new Rectangle(x - 4, 1, total, 40);
            foreach (var b in shown)
            {
                b.ShowIcon = icons;
                int w = b.WidthFor(icons);
                Place(b, new Rectangle(x, 5, w, 32));
                x += w + 2;
                b.Selected = Array.IndexOf(tabBtns, b) == index;
            }
            tabBar.Invalidate();
            tabBar.BringToFront();
        }

        void BuildPages()
        {
            BuildTabBar();
            pages = new Panel[31];
            for (int i = 0; i < pages.Length; i++)
            {
                pages[i] = new Panel { Bounds = new Rectangle(238, 56, 662, 582), Visible = false, BackColor = Ui.Page };
                Controls.Add(pages[i]);
            }
            BuildPointerPage(pages[0]);
            BuildClickingPage(pages[1]);
            BuildScrollingPage(pages[2]);
            BuildHardwarePage(pages[PageHw]);
            BuildDpiPage(pages[PageDpi]);
            BuildTestPage(pages[PageTest]);
            BuildKeyboardPage(pages[PageKb]);
            BuildKeyResponsePage(pages[PageKr]);
            BuildTravelPage(pages[PageKt]);
            BuildLightsPage(pages[PageKl]);
            BuildControllerPage(pages[PageCt]);
            BuildVibrationPage(pages[PageVib]);
            BuildPadSettingsPage(pages[PageCs]);
            BuildSticksPage(pages[PageSticks]);
            BuildPollTestPage(pages[PagePt]);
            BuildCalibratePage(pages[PageCal]);
            BuildPsSettingsPage(pages[PagePs]);
            BuildKeyTestPage(pages[PageKeys]);
            BuildButtonsPage(pages[PageBtns]);
            BuildMorePage(pages[10]);
            TravelGrid.NameOf = KeyName;
            BuildAppPage(pages[PageApp]);
            BuildLayoutPage(pages[PageLayout]);
            BuildNetworkPage(pages[PageNet]);
            BuildDelayPage(pages[PageDelay]);
            BuildOptPage(pages[PageOpt]);
            BuildGamesPage(pages[PageGames]);
            BuildMonitorPage(pages[PageMon]);
            BuildMonitorTestPage(pages[PageMonTest]);
            BuildMonitorOsdPage(pages[PageMonOsd]);
        }

        // ---------------- Mouse hardware page (polling rate + DPI stored in the mouse)

        void BuildHardwarePage(Panel p)
        {
            AddTitle(p, "Mouse DPI & polling rate");
            p.Controls.Add(new Label
            {
                Text = "These are stored inside your mouse. Works with Logitech, Razer, SteelSeries, Corsair and GravaStar mice: GearDeck uses the one you are moving.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 40)
            });

            mouseLabel = new Label { Font = Ui.Bold, Location = new Point(0, 92), Size = new Size(410, 28), AutoEllipsis = true };
            softwareBtn = Ui.MakeButton("Back to onboard memory", new Rectangle(420, 84, 222, 40), false);
            softwareBtn.Font = Ui.Small;
            softwareBtn.Visible = false;          // only for Logitech mice with onboard memory
            softwareBtn.Click += delegate { RestoreOnboard(); };
            p.Controls.Add(mouseLabel);
            p.Controls.Add(softwareBtn);

            rateLabel = new Label { Text = "Polling rate", Font = Ui.Bold, Location = new Point(0, 146), Size = new Size(300, 28) };
            rateNow = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(342, 146), Size = new Size(300, 28), TextAlign = ContentAlignment.TopRight };
            p.Controls.Add(rateLabel);
            p.Controls.Add(rateNow);
            int[] choices = { 125, 250, 500, 1000, 2000, 4000, 8000 };
            rateBtns = new Button[choices.Length];
            for (int i = 0; i < choices.Length; i++)
            {
                int hz = choices[i];
                var b = Ui.MakeButton(hz.ToString(), new Rectangle(i * 93, 178, 86, 42), false);
                b.Tag = hz;
                b.Enabled = false;
                b.Click += delegate { SetPollRate(hz); };
                rateBtns[i] = b;
                p.Controls.Add(b);
            }

            p.Controls.Add(new Label { Text = "DPI", Font = Ui.Bold, Location = new Point(0, 250), Size = new Size(300, 28) });
            dpiNow = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(342, 250), Size = new Size(300, 28), TextAlign = ContentAlignment.TopRight };
            p.Controls.Add(dpiNow);
            int[] dpis = { 400, 800, 1200, 1600, 2400, 3200, 6400 };
            dpiBtns = new Button[dpis.Length];
            for (int i = 0; i < dpis.Length; i++)
            {
                int d = dpis[i];
                var b = Ui.MakeButton(d.ToString(), new Rectangle(i * 93, 282, 86, 42), false);
                b.Tag = d;
                b.Enabled = false;
                b.Click += delegate { SetMouseDpi(d); };
                dpiBtns[i] = b;
                p.Controls.Add(b);
            }
            p.Controls.Add(new Label { Text = "Exact DPI:", Location = new Point(0, 348), Size = new Size(100, 28) });
            dpiBox = new NumberBox { Minimum = 100, Maximum = 44000, Increment = 50, Value = 800, Location = new Point(104, 342), Width = 150, Enabled = false };
            dpiSetBtn = Ui.MakeButton("Set DPI", new Rectangle(268, 337, 140, 42), true);
            dpiSetBtn.Enabled = false;
            dpiSetBtn.Click += delegate { SetMouseDpi((int)dpiBox.Value); };
            p.Controls.Add(dpiBox);
            p.Controls.Add(dpiSetBtn);

            p.Controls.Add(new Label
            {
                Text = "Logitech: changing these switches the mouse from its onboard memory to software mode, and \"Back to onboard memory\" (top right) undoes it. " +
                       "Razer: saved in the mouse. GearDeck puts your choices back if the mouse resets. Close G HUB, Synapse, GG or iCUE while changing them.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 404), Size = new Size(650, 64)
            });
            BuildBestCard(p);
        }

        // ---------------- Find best settings: polling rate, DPI and Windows pointer speed for this mouse
        Panel bestCard;
        Label bestInfo;
        Button bestBtn, bestUndoBtn;
        bool bestRunning, bestMeasuring;
        double bestStart;
        readonly int[] bestBuckets = new int[40];      // readings per tenth of a second while measuring
        System.Windows.Forms.Timer bestTimer;
        IEnumerator<int> bestSteps;
        IMouseCtl bestMouse;
        // What to put back with Undo
        int undoRate, undoDpi, undoSpeed, undoSavedRate, undoSavedDpi;
        bool undoPrecision, undoOnboard;
        string undoKey;

        void BuildBestCard(Panel p)
        {
            bestCard = new Panel { Bounds = new Rectangle(0, 472, 642, 104), BackColor = Ui.Surface };
            bestCard.Controls.Add(new Label { Text = "Find the best settings", Font = Ui.Bold, ForeColor = Ui.Text, BackColor = Ui.Surface, Location = new Point(14, 10), Size = new Size(420, 26) });
            bestInfo = new Label
            {
                Text = "Tests the fastest polling rate your PC keeps up with, then sets 1600 DPI and Windows speed 10 without acceleration. Works with any mouse.",
                Font = Ui.Small, ForeColor = Ui.Muted, BackColor = Ui.Surface, Location = new Point(14, 38), Size = new Size(424, 66), UseMnemonic = false
            };
            bestBtn = Ui.MakeButton("Find best settings", new Rectangle(452, 14, 176, 40), true);
            bestBtn.Click += delegate { if (bestRunning) StopBest("Stopped. Your mouse is back how it was."); else StartBest(); };
            bestUndoBtn = Ui.MakeButton("Undo", new Rectangle(452, 60, 176, 36), false);
            bestUndoBtn.Visible = false;
            bestUndoBtn.Click += delegate { UndoBest(); };
            bestCard.Controls.AddRange(new Control[] { bestInfo, bestBtn, bestUndoBtn });
            p.Controls.Add(bestCard);
        }

        void StartBest()
        {
            if (rateBusy || logiSearching) { SetStatus("Wait a moment: GearDeck is talking to your mouse."); return; }
            bestMouse = logi;
            undoSpeed = speed.Value; undoPrecision = chkPrecision.Checked;
            undoRate = 0; undoDpi = 0; undoOnboard = false;
            undoKey = Store.MouseKey; undoSavedRate = Store.PollRate; undoSavedDpi = Store.MouseDpi;
            bestRunning = true;
            rateBusy = true;                      // keeps the rate buttons and the "put it back" check out of the way
            bestBtn.Text = "Stop";
            bestUndoBtn.Visible = false;
            UpdateRateButtons(0); UpdateDpiButtons(0);
            if (bestTimer == null)
            {
                bestTimer = new System.Windows.Forms.Timer();
                bestTimer.Tick += delegate { bestTimer.Stop(); BestNext(); };
            }
            bestSteps = BestSteps();
            BestNext();
        }

        void BestNext()
        {
            if (!bestRunning) return;
            bool more;
            try { more = bestSteps.MoveNext(); }
            catch (Exception ex) { StopBest("Something went wrong: " + ex.Message); return; }
            if (!more) return;
            bestTimer.Interval = Math.Max(1, bestSteps.Current);
            bestTimer.Start();
        }

        // A measured rate shown as the nearest usual one (990 -> 1000).
        static int RoundHz(int hz)
        {
            int best = hz;
            foreach (int r in new[] { 125, 250, 500, 1000, 2000, 4000, 8000 }) if (Math.Abs(hz - r) <= r / 8) best = r;
            return best;
        }

        // Readings per second while you moved: the busiest tenths of a second (moving slowly sends fewer).
        int BestMeasuredHz()
        {
            var busy = bestBuckets.Where(c => c > 0).OrderBy(c => c).ToList();
            if (busy.Count < 8) return 0;           // the mouse hardly moved
            return busy[Math.Min(busy.Count - 1, (int)(busy.Count * 0.9))] * 10;
        }

        // The steps, one after another; each number is how long to wait (ms) before the next step.
        IEnumerator<int> BestSteps()
        {
            var m = bestMouse;
            int chosenRate = 0, chosenDpi = 0, topRate = 0, missedAt = 0, missedGot = 0, otherHz = 0;
            string problem = null;
            if (m == null)
            {
                // A brand GearDeck can't change: measure what it runs at, so the advice fits.
                bestInfo.ForeColor = Ui.Accent;
                bestInfo.Text = "Measuring your mouse: move it in fast circles and keep going...";
                for (int attempt = 0; attempt < 3 && otherHz == 0; attempt++)
                {
                    Array.Clear(bestBuckets, 0, bestBuckets.Length);
                    bestStart = clock.Elapsed.TotalMilliseconds;
                    bestMeasuring = true;
                    yield return 2500;
                    bestMeasuring = false;
                    otherHz = BestMeasuredHz();
                    if (otherHz == 0) bestInfo.Text = "Keep moving your mouse in fast circles...";
                }
            }
            if (m != null)
            {
                lock (logiLock)
                {
                    try { undoOnboard = m.HasOnboardMemory && m.InOnboardMode; } catch { }
                    try { undoRate = m.GetRate(); } catch { }
                    try { if (m.HasDpi) undoDpi = m.GetDpi(); } catch { }
                }
                // Fastest first; 1000 Hz and below every PC handles, so those aren't tested.
                var tries = m.Rates.Where(r => r >= 1000).OrderByDescending(r => r).ToList();
                if (tries.Count == 0 && m.Rates.Count > 0) tries.Add(m.Rates.Max());
                if (tries.Count > 0) topRate = tries[0];
                for (int i = 0; i < tries.Count && chosenRate == 0; i++)
                {
                    int hz = tries[i];
                    bool last = i == tries.Count - 1 || hz <= 1000;
                    string err = null;
                    lock (logiLock) { try { m.SetRate(hz); } catch (Exception ex) { err = ex.Message; } }
                    if (err != null) { problem = err; continue; }      // the mouse refused this one: try the next
                    if (last) { chosenRate = hz; break; }
                    bestInfo.ForeColor = Ui.Accent;
                    bestInfo.Text = "Testing " + hz + " Hz: move your mouse in fast circles and keep going...";
                    yield return 700;                                   // let the mouse settle on the new rate
                    int got = 0;
                    for (int attempt = 0; attempt < 3 && got == 0; attempt++)
                    {
                        Array.Clear(bestBuckets, 0, bestBuckets.Length);
                        bestStart = clock.Elapsed.TotalMilliseconds;
                        bestMeasuring = true;
                        yield return 2500;
                        bestMeasuring = false;
                        got = BestMeasuredHz();
                        if (got == 0) bestInfo.Text = "Testing " + hz + " Hz: keep moving your mouse in fast circles...";
                    }
                    if (got == 0)
                    {
                        StopBest("Your mouse wasn't moving, so nothing could be measured. Click the button again and move the mouse in fast circles until it finishes.");
                        yield break;
                    }
                    if (got >= hz * 3 / 4) chosenRate = hz;            // the PC got (nearly) every reading
                    else if (missedAt == 0) { missedAt = hz; missedGot = got; }
                }
                if (m.HasDpi)
                {
                    chosenDpi = m.SnapDpi(m.DpiMax >= 1600 ? 1600 : 800);
                    string err = null;
                    lock (logiLock) { try { m.SetDpi(chosenDpi); } catch (Exception ex) { err = ex.Message; } }
                    if (err != null) { problem = err; chosenDpi = 0; }
                }
            }

            // Windows: middle speed (one mouse count = one pixel), no acceleration.
            speed.Value = 10;
            chkPrecision.Checked = false;

            bestRunning = false;
            bestMeasuring = false;
            rateBusy = false;
            bestBtn.Text = "Find best settings";
            try { if (chosenRate > 0) Store.PollRate = chosenRate; if (chosenDpi > 0) Store.MouseDpi = chosenDpi; } catch { }
            int nowRate = 0, nowDpi = 0;
            if (m != null) lock (logiLock) { try { nowRate = m.GetRate(); } catch { } try { if (m.HasDpi) nowDpi = m.GetDpi(); } catch { } }
            UpdateRateButtons(nowRate);
            UpdateDpiButtons(nowDpi);
            if (m != null) UpdateOnboardButton(false);
            if (nowDpi > 0) { measuredDpi = nowDpi; dpiValue.Text = nowDpi + " DPI (set here)"; UpdateDpiInfo(); }

            var sb = new StringBuilder();
            if (m == null)
            {
                string who = activeMouseName ?? "this mouse";
                sb.Append("Windows pointer set to speed 10 with acceleration off. ");
                if (otherHz > 0) sb.Append("Your mouse sends about " + RoundHz(otherHz) + " readings a second. ");
                sb.Append("GearDeck can't change DPI or polling rate on " + who + " (only Logitech, Razer, SteelSeries, Corsair and GravaStar), so set them in its own app: ");
                sb.Append(otherHz > 0 && otherHz < 900 ? "raise the polling rate to 1000 Hz or more, " : "polling rate 1000 Hz or more, ");
                sb.Append("and 1600 DPI (or 800 if it can't do 1600).");
            }
            else
            {
                sb.Append("Done: ");
                if (chosenRate > 0)
                {
                    sb.Append(chosenRate + " Hz");
                    if (missedAt > 0) sb.Append(" (at " + missedAt + " Hz your PC only got about " + missedGot + " readings a second)");
                    else if (chosenRate == topRate && topRate > 1000) sb.Append(" (the fastest your mouse can do, and your PC keeps up)");
                }
                else sb.Append("polling rate unchanged");
                sb.Append(", " + (chosenDpi > 0 ? chosenDpi + " DPI" : "DPI unchanged") + ", Windows speed 10 with acceleration off.");
                if (problem != null && (chosenRate == 0 || chosenDpi == 0)) sb.Append(" The mouse said: " + problem);
                sb.Append(" Aim may feel different in games: set the game's sensitivity to taste.");
            }
            bestInfo.ForeColor = Ui.Text;
            bestInfo.Text = sb.ToString();
            bestUndoBtn.Visible = true;
            SetStatus(m == null ? "Windows pointer settings changed." : "Best settings found and saved. \"Undo\" puts back what you had.");
        }

        // Stopped (or failed) during the test: put the mouse back how it was.
        void StopBest(string message)
        {
            bool wasRunning = bestRunning;
            bestRunning = false;
            bestMeasuring = false;
            if (bestTimer != null) bestTimer.Stop();
            bestBtn.Text = "Find best settings";
            bestInfo.ForeColor = Ui.Text;
            bestInfo.Text = message;
            if (!wasRunning) { rateBusy = false; return; }
            RestoreMouse(false);
        }

        void UndoBest()
        {
            if (rateBusy) return;
            speed.Value = undoSpeed;
            chkPrecision.Checked = undoPrecision;
            bestUndoBtn.Visible = false;
            rateBusy = true;
            RestoreMouse(true);
        }

        // Puts back the rate and DPI from before the test (or the onboard memory, if the Logitech mouse was using it).
        void RestoreMouse(bool undo)
        {
            var m = bestMouse;
            if (m == null) { rateBusy = false; if (undo) { bestInfo.Text = "Undone: your Windows pointer settings are back."; SetStatus(bestInfo.Text); } return; }
            int rate = undoRate, dpi = undoDpi, nowRate = 0, nowDpi = 0;
            bool onboard = undoOnboard;
            RunInBackground(() =>
            {
                lock (logiLock)
                {
                    try
                    {
                        if (onboard) m.UseOnboardMemory();
                        else
                        {
                            if (rate > 0) m.SetRate(rate);
                            if (dpi > 0 && m.HasDpi) m.SetDpi(dpi);
                        }
                    }
                    catch { }
                    Thread.Sleep(150);
                    try { nowRate = m.GetRate(); } catch { }
                    try { if (m.HasDpi) nowDpi = m.GetDpi(); } catch { }
                }
            }, () =>
            {
                rateBusy = false;
                if (Store.MouseKey == undoKey) try { Store.PollRate = undoSavedRate; Store.MouseDpi = undoSavedDpi; } catch { }
                if (m == logi)
                {
                    UpdateRateButtons(nowRate);
                    UpdateDpiButtons(nowDpi);
                    UpdateOnboardButton(onboard);
                }
                if (undo) { bestInfo.Text = "Undone: your mouse and Windows pointer settings are back how they were."; SetStatus(bestInfo.Text); }
            });
        }

        // ---------------- Keyboard page

        void BuildKeyboardPage(Panel p)
        {
            AddTitle(p, "Keyboard");
            kbLabel = new Label { Font = Ui.Bold, Location = new Point(0, 50), Size = new Size(410, 28), AutoEllipsis = true };
            p.Controls.Add(kbLabel);
            p.Controls.Add(new Label { Text = "Polling rate:", Font = Ui.Bold, Location = new Point(0, 92), Size = new Size(200, 26) });
            kbRateNow = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(400, 92), Size = new Size(242, 26), TextAlign = ContentAlignment.TopRight };
            p.Controls.Add(kbRateNow);
            int[] kbChoices = { 125, 250, 500, 1000, 2000, 4000, 8000 };
            kbRateBtns = new Button[kbChoices.Length];
            for (int i = 0; i < kbChoices.Length; i++)
            {
                int hz = kbChoices[i];
                var b = Ui.MakeButton(hz >= 1000 ? (hz / 1000) + "K" : hz.ToString(), new Rectangle(i * 93, 120, 86, 40), false);
                b.Font = Ui.Small;
                b.Tag = hz;
                b.Enabled = false;
                b.Click += delegate { SetKeyboardRate(hz); };
                kbRateBtns[i] = b;
                p.Controls.Add(b);
            }

            string[] delays = { "250 ms", "500 ms", "750 ms", "1 second" };
            keyDelay = new SliderRow("Repeat delay (how long before a held key repeats)", "Longer", "Shorter", 0, 3, v => delays[3 - v]) { Location = new Point(0, 172) };
            keyRate = new SliderRow("Repeat speed (how fast a held key repeats)", "Slower", "Faster", 0, 31,
                v => "about " + Math.Round(2.5 + v * 27.5 / 31) + " per second") { Location = new Point(0, 264) };
            p.Controls.Add(keyDelay);
            p.Controls.Add(keyRate);

            var test = new TextBox { Location = new Point(0, 362), Width = 642, Text = "", Font = Ui.Base };
            var hint = new Label { Text = "Try it: click here and hold down a key.", Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(4, 392), Size = new Size(640, 22) };
            p.Controls.Add(test);
            p.Controls.Add(hint);

            chkSticky = MakeToggle(p, "Sticky Keys shortcut (press Shift 5 times)", "Turn off to stop the Sticky Keys pop-up appearing in games.", 418);
            chkFilter = MakeToggle(p, "Filter Keys shortcut (hold right Shift for 8 seconds)", "Turn off so holding Shift never turns on Filter Keys by accident.", 468);
            chkToggleKeys = MakeToggle(p, "Toggle Keys shortcut (hold Num Lock for 5 seconds)", "Turn off to stop the Toggle Keys pop-up.", 518);
        }

        Label kbRateNow;
        Button[] kbRateBtns;
        bool kbBusy, kbHasRate;

        void UpdateKeyboardRateButtons(int current)
        {
            int kx = 0;
            foreach (var b in kbRateBtns)
            {
                bool show = (kbHasRate || kbBusy) && (kbRates.Count == 0 || kbRates.Contains((int)b.Tag));
                b.Visible = show;
                if (show) { PlaceX(b, kx); kx += 93; }
            }
            foreach (var b in kbRateBtns)
            {
                int hz = (int)b.Tag;
                bool ok = kbHasRate && !kbBusy;
                bool on = hz == current;
                b.Enabled = ok;
                b.BackColor = on ? Ui.Accent : (ok ? Ui.ButtonBg : Ui.Gray);
                b.ForeColor = on ? Color.White : Ui.ButtonText;
                b.FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
                b.Font = on ? new Font("Segoe UI", 9.5F, FontStyle.Bold) : Ui.Small;
            }
            if (current > 0) kbRateNow.Text = "Now: " + (current >= 1000 ? (current / 1000) + "000" : current.ToString()) + " Hz";
        }

        // Which kind of keyboard GearDeck can set: 1 GravaStar, 2 Logitech, 3 Razer, 4 Corsair, 5 Keychron/Lemokey (0 = none).
        int kbKind;
        List<int> kbRates = new List<int>();

        // Reads the keyboard's polling rate. Tries a few times while it restarts.
        void RefreshKeyboardRate(int tries = 1, Action<int> done = null)
        {
            if (kbBusy && done == null) return;
            kbRateNow.Text = "Checking...";
            int rate = 0, kind = 0;
            bool found = false;
            var rates = new List<int>();
            RunInBackground(() =>
            {
                for (int i = 0; i < tries && rate == 0; i++)
                {
                    if (i > 0) Thread.Sleep(1000);
                    try
                    {
                        using (var k = GravaKeyboard.Open())
                            if (k != null) { found = true; kind = 1; rate = k.GetRate(); rates = GravaKeyboard.Rates.ToList(); continue; }
                    }
                    catch { }
                    try
                    {
                        if (RazerKeyboard.Present())
                            using (var k = RazerKeyboard.Open())
                                if (k != null) { found = true; kind = 3; rate = k.GetRate(); rates = k.Rates; continue; }
                    }
                    catch { }
                    try
                    {
                        using (var k = CorsairMouse.Open(true))
                            if (k != null) { found = true; kind = 4; rate = k.GetRate(); rates = k.Rates; continue; }
                    }
                    catch { }
                    try
                    {
                        if (KeychronKeyboard.Present())
                            using (var k = KeychronKeyboard.Open())
                                if (k != null) { found = true; kind = 5; rate = k.GetRate(); rates = k.Rates; continue; }
                    }
                    catch { }
                    try
                    {
                        if (MouseDevice.Find(1).Any(d => d.Brand == "Logitech"))
                            lock (logiLock)
                            {
                                var ports = HidppPort.OpenAll();
                                try
                                {
                                    var k = LogiMouse.FindAll(ports, null, true, true).FirstOrDefault();
                                    if (k != null) { found = true; kind = 2; rate = k.GetRate(); rates = k.Rates.ToList(); }
                                }
                                finally { foreach (var p in ports) p.Dispose(); }
                            }
                    }
                    catch { }
                }
            }, () =>
            {
                kbKind = found ? kind : 0;
                kbRates = rates;
                kbHasRate = found && rate > 0;
                kbReadHz = kbHasRate ? rate : 0;
                kbReadDone = true;
                if (!kbHasRate) kbRateNow.Text = found ? "No answer" : "Not available with your keyboard";
                UpdateKeyboardRateButtons(rate);
                if (done != null) done(rate);
            });
        }

        void SetKeyboardRate(int hz, bool confirmed = false)
        {
            if (kbBusy || !kbHasRate) return;
            if (!confirmed)
            {
                ShowConfirmBox("Change your keyboard's polling rate to " + hz + " Hz?",
                    "The keyboard restarts itself for a couple of seconds, so don't type until it's back.",
                    "Change to " + hz + " Hz", () => SetKeyboardRate(hz, true));
                return;
            }
            kbBusy = true;
            UpdateKeyboardRateButtons(0);
            kbRateNow.Text = "Changing...";
            SetStatus("Setting your keyboard to " + hz + " Hz. It will restart for a moment...");
            string error = null;
            RunInBackground(() =>
            {
                try
                {
                    if (kbKind == 3)
                        using (var k = RazerKeyboard.Open())
                        {
                            if (k == null) error = "The keyboard didn't answer.";
                            else k.SetRate(hz);
                        }
                    else if (kbKind == 4)
                        using (var k = CorsairMouse.Open(true))
                        {
                            if (k == null) error = "The keyboard didn't answer. Close iCUE if it is open.";
                            else k.SetRate(hz);
                        }
                    else if (kbKind == 5)
                        using (var k = KeychronKeyboard.Open())
                        {
                            if (k == null) error = "The keyboard didn't answer. Close Keychron Launcher if it is open.";
                            else k.SetRate(hz);
                        }
                    else if (kbKind == 2)
                        lock (logiLock)
                        {
                            var ports = HidppPort.OpenAll();
                            try
                            {
                                var k = LogiMouse.FindAll(ports, null, true, true).FirstOrDefault();
                                if (k == null) error = "The keyboard didn't answer.";
                                else k.SetRate(hz);
                            }
                            finally { foreach (var p in ports) p.Dispose(); }
                        }
                    else
                        using (var k = GravaKeyboard.Open())
                        {
                            if (k == null) error = "The keyboard's settings channel wasn't found.";
                            else k.SetRate(hz);
                        }
                }
                catch (Exception ex) { error = ex.Message; }
                Thread.Sleep(2500);
            }, () =>
            {
                if (error != null)
                {
                    kbBusy = false;
                    UpdateKeyboardRateButtons(0);
                    SetStatus("Could not change the keyboard polling rate: " + error);
                    return;
                }
                RefreshKeyboardRate(8, now =>
                {
                    kbBusy = false;
                    UpdateKeyboardRateButtons(now);
                    SetStatus(now == hz
                        ? "Your keyboard polling rate is now " + hz + " Hz. It's saved inside the keyboard."
                        : "The keyboard is at " + (now > 0 ? now + " Hz" : "an unknown rate") + ". Try again in a moment.");
                });
            });
        }

        void RefreshKeyboardInfo()
        {
            var kbs = MouseDevice.Find(1)
                .Where(k => k.Product == null || (k.Product.IndexOf("Receiver", StringComparison.OrdinalIgnoreCase) < 0 &&
                                                  k.Product.IndexOf("Controller", StringComparison.OrdinalIgnoreCase) < 0))
                .ToList();
            var named = kbs.FirstOrDefault(k => !string.IsNullOrEmpty(k.Product));
            if (named == null && kbs.Count == 0)
            {
                kbLabel.Text = "Your keyboard: not found";
                kbName = kbBrand = null;
                return;
            }
            var best = named ?? kbs[0];
            kbName = best.Product ?? best.Brand;
            kbBrand = best.Brand;
            kbLabel.Text = "Your keyboard: " + (best.Product ?? best.Brand);
        }

        // ---------------- Controller polling rate test

        RateChart rateChart;
        Label rateResult, rateDetail;
        Button rateStartBtn;
        bool rateRunning;

        void BuildPollTestPage(Panel p)
        {
            AddTitle(p, "Polling rate test");
            p.Controls.Add(new Label
            {
                Text = "Click Start, then spin both sticks in fast circles until it finishes. It counts how many new readings your PC gets each second, the same way games read the controller.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 40)
            });
            rateStartBtn = Ui.MakeButton("Start test (3 seconds)", new Rectangle(0, 86, 240, 44), true);
            rateStartBtn.Click += delegate { RunRateTest(); };
            p.Controls.Add(rateStartBtn);
            rateResult = new Label { Font = Ui.Title, ForeColor = Ui.Accent, Location = new Point(0, 144), Size = new Size(650, 44), UseMnemonic = false, Text = "— Hz" };
            p.Controls.Add(rateResult);
            rateDetail = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 190), Size = new Size(650, 44), UseMnemonic = false };
            p.Controls.Add(rateDetail);
            rateChart = new RateChart { Bounds = new Rectangle(0, 236, 642, 150) };
            p.Controls.Add(rateChart);
            p.Controls.Add(new Label
            {
                Text = "Each bar is a tenth of a second. The line is the rate that's set. Moving slowly gives lower numbers, because some controllers only send readings when something changes.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 390), Size = new Size(650, 40)
            });

            ocTitle = new Label { Text = "Polling rate", Font = Ui.Bold, Location = new Point(0, 436), Size = new Size(300, 26) };
            ocNow = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(342, 436), Size = new Size(300, 26), TextAlign = ContentAlignment.TopRight, UseMnemonic = false };
            p.Controls.Add(ocTitle); p.Controls.Add(ocNow);
            ocBtns = new Button[PsOverclock.Rates.Length];
            for (int i = 0; i < ocBtns.Length; i++)
            {
                int hz = PsOverclock.Rates[i];
                var b = Ui.MakeButton(hz == 1000 ? "1K Hz (Sony)" : (hz / 1000) + "K Hz", new Rectangle(i * 162, 466, 154, 42), false);
                b.Click += delegate { SetOverclock(hz); };
                ocBtns[i] = b;
                p.Controls.Add(b);
            }
            ocInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 514), Size = new Size(650, 62), UseMnemonic = false };
            p.Controls.Add(ocInfo);
        }

        // ---------------- PlayStation polling rate (through the hidusbf overclock driver)
        Label ocTitle, ocNow, ocInfo;
        Button[] ocBtns;
        bool ocBusy;
        int ocSetHz;

        void RefreshOverclock()
        {
            bool ps = devs != null && devs.PadSony;
            ocTitle.Visible = ocNow.Visible = ocInfo.Visible = ps;
            foreach (var b in ocBtns) b.Visible = ps;
            if (!ps) { ocSetHz = 0; return; }
            var r = PsOverclock.Read();
            ocSetHz = r.SetHz;
            bool ready = r.DriverInstalled && r.FilterOn && r.InstanceId != null;
            for (int i = 0; i < ocBtns.Length; i++)
            {
                bool on = ready && PsOverclock.Rates[i] == (r.SetHz > 0 ? r.SetHz : 1000);
                ocBtns[i].Enabled = ready && !ocBusy;
                ocBtns[i].BackColor = on ? Ui.Accent : Ui.ButtonBg;
                ocBtns[i].ForeColor = on ? Color.White : Ui.ButtonText;
                ocBtns[i].FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
            }
            ocNow.Text = ready ? "Set: " + (r.SetHz > 0 ? r.SetHz : 1000) + " Hz" : "";
            if (!r.DriverInstalled)
                ocInfo.Text = "Higher rates need the hidusbf overclock driver (signed by Battle Beaver). Install it with its own Setup.exe, then pick a rate here.";
            else if (r.InstanceId == null)
                ocInfo.Text = "Plug in your DualSense with the USB cable to change its rate.";
            else if (!r.FilterOn)
                ocInfo.Text = "The overclock driver is installed but not set on this controller. In its Setup.exe, tick \"Filter On Device\" for the controller and click Restart once.";
            else
                ocInfo.Text = "Uses the overclock driver you installed. Windows asks for your OK, then the controller reconnects for a second. Run the test above to check it. Plug straight into the PC (no hub) for 4K and 8K.";
        }

        // Things that would interrupt a match (network restarts, a controller reconnecting) wait until the game is closed.
        bool BlockedByGame(string why)
        {
            string g = GameNet.OpenGame();
            if (g == null) return false;
            SetStatus("Close " + g + " first: " + why);
            return true;
        }

        void SetOverclock(int hz, bool confirmed = false)
        {
            if (ocBusy) return;
            if (BlockedByGame("changing the polling rate makes the controller reconnect.")) return;
            if (!confirmed)
            {
                ShowConfirmBox("Set your controller's polling rate to " + hz + " Hz?",
                    "Windows will ask for your OK (it needs admin rights), then the controller reconnects for a second.",
                    "Set " + hz + " Hz", () => SetOverclock(hz, true));
                return;
            }
            ocBusy = true;
            foreach (var b in ocBtns) b.Enabled = false;
            ocInfo.Text = "Setting " + hz + " Hz... click Yes if Windows asks.";
            string err = null;
            RunInBackground(() => { try { err = PsOverclock.Apply(hz); } catch (Exception ex) { err = ex.Message; } }, () =>
            {
                ocBusy = false;
                RefreshOverclock();
                if (err != null) { ocInfo.Text = err; SetStatus("Polling rate not changed: " + err); }
                else { SetStatus("Controller polling rate set to " + hz + " Hz. Run the test to check it."); CheckDevicesSoon(); }
            });
        }

        void RunRateTest()
        {
            if (rateRunning) return;
            rateRunning = true;
            rateStartBtn.Enabled = false;
            var d = devs ?? Devices.Detect();
            bool tarantula = d.PadTarantula;
            string hidPath = !d.PadXInput && d.PadOther ? d.PadHidPath : null;
            string padName = d.Controller ?? "Controller";
            rateResult.Text = hidPath != null ? "Measuring..." : "Spin the sticks!";
            rateDetail.Text = "Measuring for 3 seconds...";
            var windows = new List<double>();
            double hz = -1;
            int calls = 0, setHz = 0;
            bool viaHid = false;
            RunInBackground(() =>
            {
                if (!tarantula && d.PadSony)
                {
                    try { var oc = PsOverclock.Read(); if (oc.SetHz > 0) setHz = oc.SetHz; } catch { }
                }
                if (tarantula)
                {
                    try
                    {
                        using (var k = GameSirPad.Open())
                        {
                            if (k != null) { int prof = k.CurrentProfile(); int g = k.GetRateGear(prof >= 1 && prof <= 4 ? prof : 1); setHz = GameSirPad.GearToHz(g); }
                        }
                    }
                    catch { }
                }
                var old = Thread.CurrentThread.Priority;
                Thread.CurrentThread.Priority = ThreadPriority.Highest;
                try
                {
                    int slot = -1;
                    try { for (int i = 0; i < 4 && slot < 0; i++) { Pad.State s; if (Pad.GetState(i, out s) == 0) slot = i; } } catch { }
                    if (slot >= 0) hz = Pad.MeasureChanges(slot, 3000, windows, out calls);
                    else if (hidPath != null) { viaHid = true; hz = HidRate.Measure(hidPath, 3000, windows); }
                }
                finally { Thread.CurrentThread.Priority = old; }
            }, () =>
            {
                rateRunning = false;
                rateStartBtn.Enabled = true;
                if (hz < 0)
                {
                    rateResult.Text = viaHid ? "Couldn't read the controller" : "No controller found";
                    rateDetail.Text = viaHid ? "Another app may be using it. If Steam or DS4Windows is open, close it and try again." : "Plug in a controller or turn it on.";
                    return;
                }
                double best = windows.Count > 0 ? windows.Max() : 0;
                rateChart.Values = windows;
                rateChart.Target = setHz;
                rateChart.Invalidate();
                if (hz < 50)
                {
                    rateResult.Text = viaHid ? "The controller sent almost nothing" : "Move the sticks during the test";
                    rateDetail.Text = viaHid ? "If Steam or DS4Windows is open, close it and try again." : "Hardly any new readings came in. Click Start and keep spinning both sticks until it finishes.";
                    return;
                }
                rateResult.Text = hz.ToString("N0") + " Hz average  ·  " + best.ToString("N0") + " Hz best";
                string how = viaHid ? "Counted every report the " + padName + " sent." : "The app checked the controller " + (calls / 3).ToString("N0") + " times a second.";
                string fixedNote = setHz > 0 ? (d.PadSony ? "Set with the overclock driver: " : "Set in the controller: ") + setHz + " Hz.  " : d.PadSony ? "Sony's normal rate.  " : padName + ": polling rate is built into the controller and can't be changed from Windows.  ";
                rateDetail.Text = fixedNote + how +
                    (setHz > 0 && best < setHz * 0.6 ? "  If the best is far below the setting, try a USB port on the back of the PC, without a hub." : "");
            });
        }

        // ---------------- Controller calibration (GameSir Tarantula CE)

        CheckBox calSticks, calTriggers;
        Button calStartBtn, calCancelBtn;
        Label calStepLabel, calHelp;
        Label[] calChips;
        PadView calView;
        System.Windows.Forms.Timer calTimer;
        GameSirPad calPad;
        PsPad calPs;
        ToggleSwitch calKeep;
        // PlayStation range calibration: edge directions reached in the current lap (16 per stick), laps done, last direction
        int[] calBins = new int[2], calLaps = new int[2], calLastBin = { -1, -1 };
        const int CalLapsNeeded = 3;
        bool calEdge;        // DualSense Edge: its stick calibration can't be stored (it lives in the stick modules)
        bool calBusy;
        int calStep, calMask, calPassed;
        DateTime calStepStarted, calLastBeat;

        void BuildCalibratePage(Panel p)
        {
            AddTitle(p, "Calibrate");
            p.Controls.Add(new Label
            {
                Text = "Use this if a stick drifts, doesn't reach the edges, or a trigger doesn't press all the way.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 40)
            });
            calSticks = new ToggleSwitch { Text = "Sticks", Font = Ui.Bold, Location = new Point(0, 84), Size = new Size(300, 28), Checked = true };
            calTriggers = new ToggleSwitch { Text = "Triggers", Font = Ui.Bold, Location = new Point(330, 84), Size = new Size(300, 28) };
            p.Controls.Add(calSticks); p.Controls.Add(calTriggers);
            calSticks.CheckedChanged += delegate { UpdateCalChips(); };
            calTriggers.CheckedChanged += delegate { UpdateCalChips(); };
            calStartBtn = Ui.MakeButton("Start calibration", new Rectangle(0, 126, 220, 42), true);
            calStartBtn.Click += delegate { StartCalibration(); };
            calCancelBtn = Ui.MakeButton("Cancel", new Rectangle(232, 126, 140, 42), false);
            calCancelBtn.Click += delegate { CancelCalibration(true); };
            calCancelBtn.Enabled = false;
            p.Controls.Add(calStartBtn); p.Controls.Add(calCancelBtn);
            calKeep = new ToggleSwitch { Text = "Keep it after unplugging", Font = Ui.Bold, Location = new Point(390, 133), Size = new Size(260, 28), Checked = true, Visible = false };
            p.Controls.Add(calKeep);
            calStepLabel = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(0, 182), Size = new Size(650, 26), UseMnemonic = false };
            calHelp = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 208), Size = new Size(650, 40), UseMnemonic = false,
                Text = "Pick what to calibrate, then click Start. Keep the controller plugged in with its cable." };
            p.Controls.Add(calStepLabel); p.Controls.Add(calHelp);
            string[] names = { "Left stick", "Right stick", "Left trigger", "Right trigger" };
            calChips = new Label[4];
            for (int i = 0; i < 4; i++)
            {
                calChips[i] = new Label { Font = Ui.Small, Location = new Point(i * 162, 250), Size = new Size(156, 26), UseMnemonic = false, Text = names[i] };
                p.Controls.Add(calChips[i]);
            }
            calView = new PadView { Bounds = new Rectangle(0, 282, 642, 270) };
            p.Controls.Add(calView);
            calTimer = new System.Windows.Forms.Timer { Interval = 100 };
            calTimer.Tick += delegate { CalibrationTick(); };
            UpdateCalChips();
        }

        void UpdateCalChips()
        {
            string[] names = { "Left stick", "Right stick", "Left trigger", "Right trigger" };
            bool ps = devs != null && devs.PadSony && !devs.PadTarantula;
            calKeep.Visible = ps && !(psLive != null && psLive.Model == PsPad.Kind.Edge);
            if (ps && calTriggers.Checked) calTriggers.Checked = false;
            calTriggers.Enabled = !ps && calStep == 0;
            for (int i = 0; i < 4; i++)
            {
                bool used = calStep > 0 ? (calMask & (1 << i)) != 0 : (i < 2 ? calSticks.Checked : calTriggers.Checked);
                bool done = (calPassed & (1 << i)) != 0 && calStep >= 2;
                calChips[i].Text = (done ? "✔ " : used ? "○ " : "– ") + names[i];
                calChips[i].ForeColor = done ? Color.FromArgb(60, 170, 70) : used ? Ui.Text : Ui.Muted;
            }
        }

        void StartCalibration()
        {
            if (calStep > 0) return;
            calMask = (calSticks.Checked ? 3 : 0) | (calTriggers.Checked ? 12 : 0);
            if (calMask == 0) { calHelp.Text = "Turn on Sticks, Triggers, or both first."; return; }
            if (devs != null && devs.PadSony && !devs.PadTarantula)
            {
                PsConnect();
                if (psLive == null || !psLive.Usb) { calStepLabel.Text = "Plug in the controller with a USB cable"; calHelp.Text = "Calibration only works over the cable. Close Steam or DS4Windows if they're open."; return; }
                calPs = psLive;
                calMask = 3; calPassed = 0;
                calBins = new int[2]; calLaps = new int[2]; calLastBin = new[] { -1, -1 };
                calEdge = calPs.Model == PsPad.Kind.Edge;
                calStep = 1;
                calStepStarted = DateTime.Now;
                calStartBtn.Enabled = false; calCancelBtn.Enabled = true;
                calSticks.Enabled = calTriggers.Enabled = calKeep.Enabled = false;
                calStepLabel.Text = "Step 1 of 2: hands off";
                UpdateCalChips();
                calTimer.Start();
                return;
            }
            try { calPad = GameSirPad.Open(); } catch { calPad = null; }
            if (calPad == null) { calStepLabel.Text = "No supported GameSir found"; calHelp.Text = "Plug in your GameSir (cable or its 2.4G dongle) and close GameSir Connect, then try again."; return; }
            try { calPad.HeartBeat(); } catch { }
            calPassed = 0;
            calStep = 1;
            calStepStarted = calLastBeat = DateTime.Now;
            calStartBtn.Enabled = false; calCancelBtn.Enabled = true;
            calSticks.Enabled = calTriggers.Enabled = false;
            calStepLabel.Text = "Step 1 of 2: hands off";
            UpdateCalChips();
            calTimer.Start();
        }

        void PsCalibrationTick()
        {
            double secs = (DateTime.Now - calStepStarted).TotalSeconds;
            if (calBusy) return;
            var pad = calPs;
            if (pad == null || !pad.Alive) { EndCalibration("Lost the controller", "Plug it back in with the cable and try again. Nothing was saved."); return; }
            if (calStep == 1)
            {
                calHelp.Text = "Centering... don't touch the sticks. " + Math.Max(1, (int)Math.Ceiling(3 - secs));
                if (secs < 3) return;
                calBusy = true;
                calHelp.Text = "Centering...";
                bool ok = false;
                RunInBackground(() =>
                {
                    try
                    {
                        ok = pad.CenterBegin();
                        for (int i = 0; ok && i < 3; i++) { Thread.Sleep(150); ok = pad.CenterSample(); }
                        if (ok) { Thread.Sleep(200); ok = pad.CenterEnd(); }
                        if (ok) { Thread.Sleep(300); ok = pad.RangeBegin(); }
                    }
                    catch { ok = false; }
                }, () =>
                {
                    calBusy = false;
                    if (calStep == 0) return;
                    if (!ok) { EndCalibration("The controller said no", "It didn't accept the calibration commands. Unplug it and plug it back in, close Steam or DS4Windows, then try again. Nothing was saved."); return; }
                    calStep = 2;
                    calStepStarted = DateTime.Now;
                    calStepLabel.Text = "Step 2 of 2: move them";
                    calHelp.Text = "Rotate both sticks slowly all the way around the edge, " + CalLapsNeeded + " times each.";
                });
            }
            else if (calStep == 2)
            {
                var s = pad.State.Pad;
                CalLap(0, s.LX, s.LY);
                CalLap(1, s.RX, s.RY);
                int bits = (calLaps[0] >= CalLapsNeeded ? 1 : 0) | (calLaps[1] >= CalLapsNeeded ? 2 : 0);
                if (bits != calPassed) { calPassed = bits; UpdateCalChips(); }
                calHelp.Text = "Rotate both sticks slowly all the way around the edge.   Left " + Math.Min(calLaps[0], CalLapsNeeded) + "/" + CalLapsNeeded +
                               " laps,  right " + Math.Min(calLaps[1], CalLapsNeeded) + "/" + CalLapsNeeded + " laps";
                bool done = calPassed == 3 && secs >= 8;
                if (!done && secs < 60) return;
                if (!done && calLaps[0] >= 1 && calLaps[1] >= 1) done = true;   // slow, but each stick went all the way round at least once
                calBusy = true;
                calStep = 3;
                calHelp.Text = done ? "All done, saving..." : "Finishing...";
                bool ok = false, kept = false, keep = done && calKeep.Checked && !calEdge;
                RunInBackground(() =>
                {
                    try
                    {
                        ok = pad.RangeEnd();
                        if (ok && keep) { Thread.Sleep(300); kept = pad.SaveToController(); }
                    }
                    catch { ok = false; }
                }, () =>
                {
                    calBusy = false;
                    if (!done) EndCalibration("Calibration didn't finish", "Both sticks need to reach the edge all the way around. Unplug the controller and plug it back in to undo, then try again.");
                    else if (!ok) EndCalibration("The controller said no", "Unplug it and plug it back in to undo, then try again.");
                    else if (calEdge) { EndCalibration("Calibrated \u2714", "This lasts until you unplug the controller. The DualSense Edge keeps its stick calibration inside the swappable stick modules, which can't be written over USB."); SetStatus("Controller calibrated until it's unplugged."); }
                    else if (keep && kept) { EndCalibration("Calibration saved ✔", "Saved inside the controller. Check the sticks on the Test tab."); SetStatus("Controller calibrated and saved."); }
                    else if (keep) EndCalibration("Calibrated, but not saved", "It works until you unplug the controller. Saving into the controller didn't go through.");
                    else { EndCalibration("Calibrated ✔", "This lasts until you unplug the controller. Turn on \"Keep it after unplugging\" to store it."); SetStatus("Controller calibrated until it's unplugged."); }
                });
            }
        }

        // Marks the edge direction a stick is pointing at. Gaps since the last reading are filled in, so a
        // quick turn still counts. 15 of the 16 directions reached = one lap.
        void CalLap(int i, short x, short y)
        {
            double r = Math.Sqrt((double)x * x + (double)y * y) / 32767;
            if (r < 0.80) { calLastBin[i] = -1; return; }
            int bin = (int)Math.Floor((Math.Atan2(y, x) + Math.PI) / (Math.PI / 8)) & 15;
            int last = calLastBin[i];
            calBins[i] |= 1 << bin;
            if (last >= 0 && last != bin)
            {
                int fwd = (bin - last + 16) & 15, step = fwd <= 8 ? 1 : -1, n = fwd <= 8 ? fwd : 16 - fwd;
                if (n <= 4) for (int k = 1; k < n; k++) calBins[i] |= 1 << ((last + step * k + 16) & 15);
            }
            calLastBin[i] = bin;
            int count = 0;
            for (int k = 0; k < 16; k++) if ((calBins[i] & (1 << k)) != 0) count++;
            if (count >= 15) { calLaps[i]++; calBins[i] = 1 << bin; }
        }

        void CalibrationTick()
        {
            if (calPs != null) { PsCalibrationTick(); return; }
            if (calPad == null) return;
            double secs = (DateTime.Now - calStepStarted).TotalSeconds;
            try
            {
                if ((DateTime.Now - calLastBeat).TotalSeconds >= 1) { calLastBeat = DateTime.Now; calPad.HeartBeat(); }
                if (calStep == 1)
                {
                    calHelp.Text = "Centering... don't touch the sticks or triggers. " + Math.Max(1, (int)Math.Ceiling(3 - secs)) + "";
                    if (secs >= 3)
                    {
                        calPad.CalibrationStart(calMask);
                        calStep = 2;
                        calStepStarted = DateTime.Now;
                        calStepLabel.Text = "Step 2 of 2: move them";
                        calHelp.Text = ((calMask & 3) != 0 ? "Rotate both sticks slowly around the edge three times. " : "") +
                                       ((calMask & 12) != 0 ? "Press both triggers gently all the way down three times." : "");
                    }
                }
                else if (calStep == 2)
                {
                    int bits = calPad.CalibrationPassed(20);
                    if (bits >= 0 && bits != calPassed) { calPassed = bits; UpdateCalChips(); }
                    if ((calPassed & calMask) == calMask)
                    {
                        calStep = 3;
                        calStepStarted = DateTime.Now;
                        calHelp.Text = "All done, saving...";
                    }
                    else if (secs > 60)
                    {
                        calPad.CalibrationCancel();
                        EndCalibration("Calibration didn't finish", "It timed out, so nothing was changed. Click Start to try again, and move the sticks all the way to the edge.");
                    }
                }
                else if (calStep == 3 && secs >= 0.5)
                {
                    calPad.CalibrationFinish();
                    EndCalibration("Calibration saved ✔", "Your controller is calibrated. Check it on the Test tab.");
                    SetStatus("Controller calibrated.");
                }
            }
            catch
            {
                EndCalibration("Lost the controller", "The controller stopped answering. Plug it back in and try again.");
            }
        }

        void EndCalibration(string title, string help)
        {
            calTimer.Stop();
            var k = calPad;
            calPad = null;
            if (k != null) k.Dispose();
            calPs = null;
            calKeep.Enabled = true;
            calStep = 0;
            calStepLabel.Text = title;
            calHelp.Text = help;
            calStartBtn.Enabled = true; calCancelBtn.Enabled = false;
            calSticks.Enabled = calTriggers.Enabled = true;
            UpdateCalChips();
        }

        void CancelCalibration(bool show)
        {
            if (calStep == 0) return;
            try { if (calPad != null && calStep >= 2) calPad.CalibrationCancel(); } catch { }
            if (calPs != null)
            {
                var pad = calPs;
                bool started = calStep >= 2 || calBusy;
                if (started) ThreadPool.QueueUserWorkItem(delegate { try { pad.RangeEnd(); } catch { } });
                EndCalibration(show ? "Calibration cancelled" : "", started ? "Nothing was saved. Unplug the controller and plug it back in to undo the part that ran." : "Nothing was changed.");
                return;
            }
            EndCalibration(show ? "Calibration cancelled" : "", show ? "Nothing was changed." : "Pick what to calibrate, then click Start.");
        }

        // ---------------- Controller settings saved inside the GameSir (Tarantula CE)

        static readonly int[] PadRateHz = { 250, 1000, 4000, 8000 };
        static readonly int[] PadRateGear = { 0, 2, 4, 5 };
        Button[] padRateBtns;
        Label padSetInfo, padRateNow;
        SliderRow padRumbleLevel;
        Button padRumbleSave;
        int padGear = -1;
        bool padBusy;
        // Stick bit depth: byte 48 of each profile holds 12 minus the bits (0 = 12 bit ... 4 = 8 bit).
        const int PadBitOffset = 48;
        Button[] padBitBtns;
        Label padBitNow;
        int padBits = -1;
        // Jitter/Smooth (G7 Pro 8K only; GameSir calls it Stick Filtering), on the Sticks tab: -10 Jitter (adds tiny shakes
        // that set off aim assist in some games) to +10 Smooth, 0 = off. Left and right stick at 32+17 and 32+18 of the
        // profile, stored 1..21 for -10..+10 (0 = never set, same as off), the way GameSir Connect keeps it.
        const int PadJitterOffset = 49;
        int[] padJit = new int[2], padJitRead = new int[2];
        int padJitProf = 1;
        bool padJitOk;
        Label padJitVal;
        Button padJitMinus, padJitPlus, padJitReset;
        Control[] padJitCtrls;

        // Sticks tab (GameSir): one stick or trigger at a time. Input range (deadzone and where 100% is reached)
        // on the left with a graph, output range on the right, each with a slider, a number box and quick picks.
        Button padDzSave;
        Label padDzNote, padDzInfo;
        GsDeadzones padDzRead, padDzEdit;
        bool padDzFilling;
        DzGraph padDzGraph;
        int stickSel;
        Button[] stickSelBtns;
        FlatSlider[] dzBars = new FlatSlider[4];        // 0 center deadzone, 1 full input at, 2 lowest output, 3 highest output
        NumberBox[] dzNums = new NumberBox[4];
        Button[][] dzChips = new Button[4][];
        CardPanel[] dzCards = new CardPanel[4];
        Button dzUseDrift;
        Label dzNow;
        // Quick picks, in tenths of a percent (-1 = the controller's own default).
        static readonly int[][] DzChipVals = { new[] { -1, 0, 30, 50, 80, 100 }, new[] { 850, 900, 950, 1000 }, new[] { 0, 50, 100, 150, 200, 250 }, new[] { 900, 950, 1000 } };
        static readonly int[] DzLow = { 0, 500, 0, 500 }, DzHigh = { 300, 1000, 500, 1000 };

        void BuildSticksPage(Panel p)
        {
            padDzInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 30), Size = new Size(650, 22), UseMnemonic = false };
            p.Controls.Add(padDzInfo);

            // Which stick or trigger: one bar of four.
            stickSelBtns = new Button[4];
            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                var b = Ui.MakeButton(GsDeadzones.Names[i], new Rectangle(81 + i * 126, 56, 120, 36), false);
                b.Click += delegate { stickSel = idx; ShowStick(); };
                stickSelBtns[i] = b;
                p.Controls.Add(b);
            }

            var tagIn = new TagChip("INPUT RANGE") { Location = new Point(0, 106) };
            p.Controls.Add(tagIn);
            p.Controls.Add(new Label { Text = "Deadzones", Font = Ui.Bold, Location = new Point(tagIn.Width + 8, 103), Size = new Size(200, 26) });
            var tagOut = new TagChip("OUTPUT RANGE") { Location = new Point(340, 106) };
            p.Controls.Add(tagOut);
            p.Controls.Add(new Label { Text = "Anti-deadzone", Font = Ui.Bold, Location = new Point(340 + tagOut.Width + 8, 103), Size = new Size(200, 26) });

            padDzGraph = new DzGraph { Bounds = new Rectangle(0, 134, 320, 130), Single = true, Highlight = 0 };
            p.Controls.Add(padDzGraph);
            dzNow = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 266), Size = new Size(320, 20), TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false };
            p.Controls.Add(dzNow);

            string[] titles = { "Center deadzone", "Full input at", "Minimum output", "Maximum output" };
            string[] descs =
            {
                "Movement below this is ignored. Set it just above your stick's resting drift.",
                "Full output from here on. Lower it if the stick can't reach the edge.",
                "Output starts here once you leave the deadzone. Match your game's deadzone to skip it.",
                "The most the game ever gets from this stick."
            };
            Rectangle[] cards = { new Rectangle(0, 290, 320, 142), new Rectangle(0, 440, 320, 142), new Rectangle(340, 134, 322, 142), new Rectangle(340, 284, 322, 124) };
            for (int c = 0; c < 4; c++)
            {
                int col = c;
                var card = new CardPanel { Bounds = cards[c], Title = titles[c] };
                dzCards[c] = card;
                p.Controls.Add(card);
                int descH = c == 3 ? 20 : 42;
                card.Controls.Add(new Label { Text = descs[c], Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 32), Size = new Size(card.Width - 28, descH), UseMnemonic = false });
                int y = 32 + descH + 2;
                var bar = new FlatSlider { Bounds = new Rectangle(10, y, card.Width - 150, 30), Minimum = DzLow[c], Maximum = DzHigh[c], SmallChange = 5, LargeChange = 50, TickFrequency = (DzHigh[c] - DzLow[c]) / 5 };
                bar.ValueChanged += delegate { if (!padDzFilling) DzSet(col, bar.Value); };
                dzBars[c] = bar;
                card.Controls.Add(bar);
                var num = new NumberBox { Bounds = new Rectangle(card.Width - 132, y - 1, 118, 32), Decimals = 1, Suffix = "%", Increment = 0.5m, Minimum = DzLow[c] / 10m, Maximum = DzHigh[c] / 10m };
                num.ValueChanged += delegate { if (!padDzFilling) DzSet(col, (int)Math.Round(num.Value * 10)); };
                dzNums[c] = num;
                card.Controls.Add(num);
                var vals = DzChipVals[c];
                dzChips[c] = new Button[vals.Length];
                int x = 14;
                for (int k = 0; k < vals.Length; k++)
                {
                    int v = vals[k];
                    string txt = v < 0 ? "Default" : DzText(v);
                    int w = v < 0 ? 60 : 40;
                    var chip = Ui.MakeButton(txt, new Rectangle(x, y + 36, w, 24), false);
                    chip.Font = Ui.Small;
                    chip.Click += delegate { DzSet(col, v); };
                    dzChips[c][k] = chip;
                    card.Controls.Add(chip);
                    x += w + 4;
                }
            }
            dzUseDrift = Ui.MakeButton("Use drift check", new Rectangle(190, 6, 118, 24), false);
            dzUseDrift.Font = Ui.Small;
            dzUseDrift.Click += delegate { UseDriftCheck(); };
            dzCards[0].Controls.Add(dzUseDrift);

            padDzSave = Ui.MakeButton("Save to controller", new Rectangle(340, 414, 322, 38), true);
            padDzSave.Click += delegate { SavePadDeadzones(); };
            p.Controls.Add(padDzSave);

            // Jitter/Smooth for the picked stick (G7 Pro 8K only). Saved with "Save to controller".
            var jitTitle = new Label { Text = "Jitter/Smooth", Font = Ui.Bold, Location = new Point(340, 464), Size = new Size(110, 26) };
            padJitMinus = Ui.MakeButton("−", new Rectangle(456, 458, 40, 34), false);
            padJitVal = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(498, 464), Size = new Size(52, 26), TextAlign = ContentAlignment.TopCenter, UseMnemonic = false };
            padJitPlus = Ui.MakeButton("+", new Rectangle(552, 458, 40, 34), false);
            padJitReset = Ui.MakeButton("Reset", new Rectangle(600, 458, 62, 34), false);
            padJitMinus.Click += delegate { PadJitStep(-1); };
            padJitPlus.Click += delegate { PadJitStep(1); };
            padJitReset.Click += delegate { PadJitStep(0); };
            padJitCtrls = new Control[] { jitTitle, padJitMinus, padJitVal, padJitPlus, padJitReset };
            foreach (var c in padJitCtrls) { c.Visible = false; p.Controls.Add(c); }

            var reread = Ui.MakeButton("Read from controller", new Rectangle(340, 498, 322, 32), false);
            reread.Click += delegate { LoadPadSettings(); };
            p.Controls.Add(reread);
            padDzNote = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(340, 534), Size = new Size(322, 48), UseMnemonic = false,
                                    Text = "Saved in the profile in use. Default = the controller's own deadzone." };
            p.Controls.Add(padDzNote);
        }
        static string JitText(int v) { return v > 0 ? "+" + v : v.ToString(); }
        static byte JitToByte(int v) { return (byte)(Math.Max(-10, Math.Min(10, v)) + 11); }
        static int JitFromByte(int b) { return b <= 0 ? 0 : b - 11; }
        bool PadJitChanged() { return padJitOk && (padJit[0] != padJitRead[0] || padJit[1] != padJitRead[1]); }

        // step -1 or +1; 0 resets to off.
        void PadJitStep(int step)
        {
            if (!padJitOk || padBusy || stickSel > 1) return;
            padJit[stickSel] = step == 0 ? 0 : Math.Max(-10, Math.Min(10, padJit[stickSel] + step));
            ShowStick();
        }

        static string DzText(int v) { return v < 0 ? "Default" : (v % 10 == 0 ? (v / 10).ToString() : (v / 10.0).ToString("0.0")) + "%"; }

        void ShowPadDeadzones(GsDeadzones d)
        {
            padDzRead = d; padDzEdit = d == null ? null : d.Clone();
            ShowStick();
        }

        static void StyleChip(Button b, bool on)
        {
            b.BackColor = on ? Ui.Mix(Ui.ButtonBg, Ui.Accent, 0.28) : Ui.ButtonBg;
            b.ForeColor = on ? Ui.Text : Ui.ButtonText;
            b.FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
        }

        // Shows the picked stick or trigger.
        void ShowStick()
        {
            if (dzBars[0] == null) return;
            int i = stickSel;
            var d = padDzEdit;
            for (int k = 0; k < 4; k++)
            {
                bool sel = k == i;
                var b = stickSelBtns[k];
                b.BackColor = sel ? Ui.Accent : Ui.ButtonBg;
                b.ForeColor = sel ? Color.White : Ui.ButtonText;
                b.FlatAppearance.BorderColor = sel ? Ui.Accent : Ui.ButtonBorder;
            }
            bool has = d != null && d.Has[i], on = has && d.Start[i] >= 0;
            int[] cur = { on ? d.Start[i] : -1, on ? d.End[i] : 1000, d != null ? d.MinOut[i] : 0, d != null ? d.MaxOut[i] : 1000 };
            padDzFilling = true;
            try
            {
                for (int c = 0; c < 4; c++)
                {
                    int v = c == 0 && cur[0] < 0 ? 0 : cur[c];
                    dzBars[c].Value = v;
                    dzNums[c].Value = Math.Max(DzLow[c], Math.Min(DzHigh[c], v)) / 10m;
                    bool ok = has && !padBusy && (c == 0 || on);
                    dzBars[c].Enabled = dzNums[c].Enabled = ok;
                    var vals = DzChipVals[c];
                    for (int k = 0; k < vals.Length; k++)
                    {
                        dzChips[c][k].Enabled = ok;
                        StyleChip(dzChips[c][k], vals[k] == cur[c]);
                    }
                }
            }
            finally { padDzFilling = false; }
            double drift = i == 0 ? lastDriftL : i == 1 ? lastDriftR : -1;
            dzUseDrift.Visible = i < 2;
            dzUseDrift.Enabled = has && !padBusy && drift >= 0;
            dzNow.Text = !has ? (d == null ? "" : "This controller doesn't have this setting.")
                       : !on ? "Default: the controller's own deadzone"
                       : "Deadzone " + DzText(cur[0]) + "  ·  full at " + DzText(cur[1]) + "  ·  out " + DzText(cur[2]).TrimEnd('%') + "–" + DzText(cur[3]);
            padDzGraph.Highlight = i;
            padDzGraph.Data = d;
            padDzGraph.Invalidate();
            bool jitShow = padJitOk && i < 2;
            foreach (var c in padJitCtrls) c.Visible = jitShow;
            if (jitShow)
            {
                padJitVal.Text = JitText(padJit[i]) + (padJit[i] != padJitRead[i] ? "*" : "");
                padJitMinus.Enabled = !padBusy && padJit[i] > -10;
                padJitPlus.Enabled = !padBusy && padJit[i] < 10;
                padJitReset.Enabled = !padBusy && padJit[i] != 0;
            }
            padDzSave.Enabled = !padBusy && ((d != null && !d.SameAs(padDzRead)) || PadJitChanged());
        }

        // col 0 center deadzone (-1 = default), 1 full input at, 2 lowest output, 3 highest output; v in tenths of a percent.
        void DzSet(int col, int v)
        {
            if (padDzFilling || padDzEdit == null || padBusy) return;
            int i = stickSel;
            var d = padDzEdit;
            if (!d.Has[i]) return;
            if (col == 0)
            {
                if (v < 0) d.Start[i] = d.End[i] = -1;
                else
                {
                    d.Start[i] = Math.Max(0, Math.Min(300, v));
                    if (d.End[i] < 0) d.End[i] = 1000;
                    if (d.End[i] <= d.Start[i] + 10) d.End[i] = Math.Min(1000, d.Start[i] + 100);
                }
            }
            else
            {
                if (d.Start[i] < 0) return;
                if (col == 1) d.End[i] = Math.Max(d.Start[i] + 10, Math.Min(1000, v));
                else if (col == 2) d.MinOut[i] = Math.Max(0, Math.Min(Math.Min(500, d.MaxOut[i] - 10), v));
                else d.MaxOut[i] = Math.Min(1000, Math.Max(d.MinOut[i] + 10, v));
            }
            ShowStick();
        }

        // Sets the center deadzone just above what the last drift check measured on this stick.
        void UseDriftCheck()
        {
            double drift = stickSel == 0 ? lastDriftL : lastDriftR, noise = stickSel == 0 ? lastNoiseL : lastNoiseR;
            if (drift < 0) { SetStatus("Run Check stick drift on the Test tab first."); return; }
            int v = (int)Math.Ceiling((drift + Math.Max(0, noise) / 2) * 1000) + 20;   // 2% above drift and half the noise
            DzSet(0, Math.Max(20, Math.Min(300, v)));
            SetStatus("Center deadzone set from your last drift check. Click Save to controller to keep it.");
        }

        void SavePadDeadzones()
        {
            if (padBusy) return;
            bool dzCh = padDzEdit != null && !padDzEdit.SameAs(padDzRead), jCh = PadJitChanged();
            if (!dzCh && !jCh) return;
            var edit = dzCh ? padDzEdit.Clone() : null;
            var before = padDzRead;
            int jl = padJit[0], jr = padJit[1], jp = padJitProf;
            padBusy = true;
            SetPadSettingsEnabled(false);
            padSetInfo.Text = "Saving to your controller...";
            string err = null;
            RunInBackground(() =>
            {
                try
                {
                    using (var k = GameSirPad.Open())
                    {
                        if (k == null) err = "The controller isn't plugged in.";
                        else
                        {
                            if (edit != null) err = edit.Write(k, before);
                            if (err == null && jCh && (!k.IsG7Pro || !k.WriteProfile(jp, PadJitterOffset, new[] { JitToByte(jl), JitToByte(jr) })))
                                err = "the controller didn't take the jitter/smooth change.";
                        }
                    }
                }
                catch (Exception ex) { err = ex.Message; }
            }, () =>
            {
                padBusy = false;
                string what = dzCh && jCh ? "Deadzones and jitter/smooth" : dzCh ? "Deadzones" : "Jitter/smooth (left " + JitText(jl) + ", right " + JitText(jr) + ")";
                SetStatus(err == null ? what + " saved to profile " + jp + "." : what + " not saved: " + err);
                LoadPadSettings();
            });
        }

        void BuildPadSettingsPage(Panel p)
        {
            AddTitle(p, "Controller settings");
            padSetInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 22), UseMnemonic = false };
            p.Controls.Add(padSetInfo);

            p.Controls.Add(new Label { Text = "Polling rate:", Font = Ui.Bold, Location = new Point(0, 76), Size = new Size(300, 26) });
            padRateNow = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(342, 76), Size = new Size(300, 26), TextAlign = ContentAlignment.TopRight, UseMnemonic = false };
            p.Controls.Add(padRateNow);
            padRateBtns = new Button[PadRateHz.Length];
            for (int i = 0; i < PadRateHz.Length; i++)
            {
                int hz = PadRateHz[i];
                var b = Ui.MakeButton(hz >= 1000 ? (hz / 1000) + "K Hz" : hz + " Hz", new Rectangle(i * 162, 106, 154, 42), false);
                b.Click += delegate { SetPadRate(hz); };
                padRateBtns[i] = b;
                p.Controls.Add(b);
            }
            p.Controls.Add(new Label
            {
                Text = "How often the controller reports to your PC. Higher means less delay. Saved inside the controller for all profiles.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 154), Size = new Size(650, 40)
            });

            padRumbleLevel = new SliderRow("Vibration strength (in games)", "Off", "Strongest", 0, 4, v => v == 0 ? "Off" : (v * 25) + "%") { Location = new Point(0, 204) };
            p.Controls.Add(padRumbleLevel);
            padRumbleSave = Ui.MakeButton("Save vibration strength", new Rectangle(0, 308, 250, 44), true);
            padRumbleSave.Click += delegate { SavePadRumble(); };
            p.Controls.Add(padRumbleSave);
            var reread = Ui.MakeButton("Read from controller", new Rectangle(262, 308, 210, 44), false);
            reread.Click += delegate { LoadPadSettings(); };
            p.Controls.Add(reread);
            p.Controls.Add(new Label
            {
                Text = "Works with GameSir Tarantula CE, G7 Pro 8K and K2 8K, by cable or their 2.4G dongle. Close GameSir Connect while using this page.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 366), Size = new Size(650, 40)
            });
            p.Controls.Add(new Label
            {
                Text = "Deadzones and output range are on the Sticks tab.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 410), Size = new Size(650, 22)
            });

            p.Controls.Add(new Label { Text = "Stick bit depth:", Font = Ui.Bold, Location = new Point(0, 446), Size = new Size(300, 26) });
            padBitNow = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(342, 446), Size = new Size(300, 26), TextAlign = ContentAlignment.TopRight, UseMnemonic = false };
            p.Controls.Add(padBitNow);
            padBitBtns = new Button[5];
            for (int i = 0; i < 5; i++)
            {
                int code = i;
                var b = Ui.MakeButton(i == 0 ? "12 bit (full)" : (12 - i) + " bit", new Rectangle(i * 130, 476, 122, 42), false);
                b.Click += delegate { SetPadBits(code); };
                padBitBtns[i] = b;
                p.Controls.Add(b);
            }
            p.Controls.Add(new Label
            {
                Text = "How finely stick movement is reported. 12 bit is the smoothest; lower steps it more coarsely. Saved for all profiles.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 524), Size = new Size(650, 40)
            });
            SetPadSettingsEnabled(false);
        }

        void SetPadSettingsEnabled(bool on)
        {
            foreach (var b in padRateBtns) b.Enabled = on;
            padRumbleLevel.Enabled = padRumbleSave.Enabled = on;
            if (padBitBtns != null) foreach (var b in padBitBtns) b.Enabled = on && padBits >= 0;
            if (dzBars[0] != null) ShowStick();
        }

        void UpdatePadRateButtons()
        {
            for (int i = 0; i < padRateBtns.Length; i++)
            {
                bool on = PadRateGear[i] == padGear;
                padRateBtns[i].BackColor = on ? Ui.Accent : Ui.ButtonBg;
                padRateBtns[i].ForeColor = on ? Color.White : Ui.ButtonText;
                padRateBtns[i].FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
            }
            padRateNow.Text = padGear < 0 ? "" : "Now: " + GameSirPad.GearToHz(padGear) + " Hz";
            UpdatePadBitButtons();
        }

        void UpdatePadBitButtons()
        {
            if (padBitBtns == null) return;
            for (int i = 0; i < padBitBtns.Length; i++)
            {
                bool on = i == padBits;
                padBitBtns[i].BackColor = on ? Ui.Accent : Ui.ButtonBg;
                padBitBtns[i].ForeColor = on ? Color.White : Ui.ButtonText;
                padBitBtns[i].FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
            }
            padBitNow.Text = padBits < 0 ? "" : "Now: " + (12 - padBits) + " bit";
        }

        void SetPadBits(int code)
        {
            if (padBusy || code == padBits) return;
            padBusy = true;
            SetPadSettingsEnabled(false);
            padSetInfo.Text = "Saving to your controller...";
            bool ok = false;
            RunInBackground(() =>
            {
                try
                {
                    using (var k = GameSirPad.Open())
                    {
                        if (k == null) return;
                        ok = true;
                        for (int p = 1; p <= GameSirPad.ShiftProfile; p++)
                            ok &= k.WriteProfile(p, PadBitOffset, new[] { (byte)code });
                    }
                }
                catch { ok = false; }
            }, () =>
            {
                padBusy = false;
                SetStatus(ok ? "Stick bit depth set to " + (12 - code) + " bit." : "The controller didn't take the change. Close GameSir Connect and Stick Labs, then try again.");
                LoadPadSettings();
            });
        }

        void LoadPadSettings()
        {
            if (padBusy) return;
            padBusy = true;
            SetPadSettingsEnabled(false);
            padSetInfo.Text = "Reading your controller...";
            bool found = false;
            string fw = null;
            int cur = -1, gear = -1, motor = -1, bits = -1, jl = -1, jr = -1, jp = 1;
            GsDeadzones dz = null;
            RunInBackground(() =>
            {
                try
                {
                    using (var k = GameSirPad.Open())
                    {
                        if (k == null) return;
                        found = true;
                        fw = k.FirmwareVersion();
                        cur = k.CurrentProfile();
                        int prof = cur >= 1 && cur <= 4 ? cur : 1;
                        var d = k.ReadProfile(prof, 0, 58);
                        if (d != null && d.Length > GameSirPad.RateOffset) { gear = d[GameSirPad.RateOffset]; motor = d[32]; if (d.Length > PadBitOffset) bits = d[PadBitOffset]; }
                        jp = prof;
                        if (k.IsG7Pro && d != null && d.Length > PadJitterOffset + 1) { jl = d[PadJitterOffset]; jr = d[PadJitterOffset + 1]; }
                        try { dz = GsDeadzones.Read(k, prof); } catch { dz = null; }
                    }
                }
                catch { }
            }, () =>
            {
                padBusy = false;
                padJitOk = jl >= 0 && jl <= 21 && jr >= 0 && jr <= 21;
                padJitProf = jp;
                padJitRead[0] = padJit[0] = JitFromByte(jl);
                padJitRead[1] = padJit[1] = JitFromByte(jr);
                if (dzBars[0] != null) ShowStick();
                if (!found) { padSetInfo.Text = padDzInfo.Text = "No supported GameSir found. Plug it in with the cable or its dongle."; padGear = -1; padBits = -1; UpdatePadRateButtons(); return; }
                if (gear < 0) { padSetInfo.Text = "The controller didn't answer. Close GameSir Connect, then click \"Read from controller\"."; return; }
                padGear = gear;
                padBits = bits >= 0 && bits <= 4 ? bits : -1;
                padRumbleLevel.Value = Math.Max(0, Math.Min(4, (int)Math.Round(motor / 25.0)));
                ShowPadDeadzones(dz);
                padSetInfo.Text = (devs != null && devs.Controller != null ? devs.Controller : "GameSir") + "  ·  firmware " + (fw ?? "?") + "  ·  using profile " + (cur == GameSirPad.ShiftProfile ? "Shift" : cur.ToString());
                padDzInfo.Text = padSetInfo.Text;
                UpdatePadRateButtons();
                SetPadSettingsEnabled(true);
            });
        }

        void SetPadRate(int hz, bool confirmed = false)
        {
            if (padBusy) return;
            int gear = PadRateGear[Array.IndexOf(PadRateHz, hz)];
            if (gear == padGear) return;
            if (!confirmed)
            {
                ShowConfirmBox("Set your controller's polling rate to " + hz + " Hz?",
                    "It's saved inside the controller for all profiles.",
                    "Set " + hz + " Hz", () => SetPadRate(hz, true));
                return;
            }
            padBusy = true;
            SetPadSettingsEnabled(false);
            padSetInfo.Text = "Saving to your controller...";
            bool ok = false;
            RunInBackground(() =>
            {
                try { using (var k = GameSirPad.Open()) { if (k != null) ok = k.SetRateGear(gear); } }
                catch { }
                // The controller drops off and comes back after a rate change: wait for it (up to 8 seconds).
                if (ok)
                {
                    Thread.Sleep(800);
                    int until = Environment.TickCount + 8000;
                    while (Environment.TickCount - until < 0)
                    {
                        try { using (var k = GameSirPad.Open()) if (k != null && k.GetRateGear(1) == gear) break; } catch { }
                        Thread.Sleep(500);
                    }
                }
            }, () =>
            {
                padBusy = false;
                SetStatus(ok ? "Controller polling rate set to " + hz + " Hz." : "The controller didn't take the change. Close GameSir Connect and try again.");
                LoadPadSettings();
            });
        }

        void SavePadRumble()
        {
            if (padBusy) return;
            byte v = (byte)(padRumbleLevel.Value * 25);
            padBusy = true;
            SetPadSettingsEnabled(false);
            padSetInfo.Text = "Saving to your controller...";
            bool ok = false;
            RunInBackground(() =>
            {
                try
                {
                    using (var k = GameSirPad.Open())
                    {
                        if (k == null) return;
                        ok = true;
                        for (int prof = 1; prof <= GameSirPad.ShiftProfile; prof++)
                            ok &= k.WriteProfile(prof, 32, new[] { v, v });
                    }
                }
                catch { ok = false; }
            }, () =>
            {
                padBusy = false;
                SetStatus(ok ? "Vibration strength saved to your controller." : "The controller didn't take the change. Close GameSir Connect and try again.");
                LoadPadSettings();
            });
        }

        // ---------------- PlayStation controllers (DualSense, DualSense Edge, DualShock 4)

        PsPad psLive;
        ColorWheel psWheel;
        BrightBar psBar;
        Label psInfo, psLightText, psNote;
        Button[] psLedBtns, psMicBtns, psTrigBtns;
        Label psLedLabel, psMicLabel, psTrigLabel;
        string psFirmware;
        Label psRate;
        System.Windows.Forms.Timer psRateTimer;
        uint psLastPacket;
        DateTime psLastRateAt;

        // Polling rate: PlayStation controllers have no setting for it, so this shows the live rate
        // and whether it is already the most the connection allows.
        void UpdatePsRate()
        {
            if (!pages[PagePs].Visible) { psRateTimer.Stop(); return; }
            if (psLive == null || !psLive.Alive) { psRate.Text = ""; return; }
            uint pk = psLive.State.Packet;
            var now = DateTime.Now;
            double secs = (now - psLastRateAt).TotalSeconds;
            if (psLastRateAt != DateTime.MinValue && secs > 0.5 && pk >= psLastPacket)
            {
                double hz = (pk - psLastPacket) / secs;
                int shown = hz > 7000 ? 8000 : hz > 3500 ? 4000 : hz > 1800 ? 2000 : hz > 900 ? 1000 : hz > 450 ? 500 : hz > 200 ? 250 : (int)Math.Round(hz);
                psRate.Text = "Polling rate: " + shown + " Hz (measured " + hz.ToString("N0") + "/s)" +
                    (psLive.Usb && shown > 1000 ? "\nRunning faster than Sony's normal 1000 Hz (overclocked by a driver)."
                     : psLive.Usb && shown == 1000 ? "\nSony's normal rate. The controller has no setting to change it."
                     : psLive.Usb ? "\nPlug it straight into the PC (no hub) for the full 1000 Hz."
                     : "\nPlug in the USB cable to get 1000 Hz. Bluetooth is slower.");
            }
            psLastPacket = pk;
            psLastRateAt = now;
        }
        static readonly string[] PsLedNames = { "Off", "1", "2", "3", "4", "All" };
        static readonly string[] PsMicNames = { "Off", "On", "Pulse" };
        static readonly string[] PsTrigNames = { "Off", "Light", "Medium", "Strong" };

        void BuildPsSettingsPage(Panel p)
        {
            AddTitle(p, "Controller settings");
            psInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 22), UseMnemonic = false };
            p.Controls.Add(psInfo);
            psRate = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(0, 542), Size = new Size(650, 40), UseMnemonic = false };
            p.Controls.Add(psRate);
            psRateTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            psRateTimer.Tick += delegate { UpdatePsRate(); };

            p.Controls.Add(new Label { Text = "Light bar color", Font = Ui.Bold, Location = new Point(0, 68), Size = new Size(300, 26) });
            psWheel = new ColorWheel { Bounds = new Rectangle(0, 96, 116, 116) };
            psBar = new BrightBar { Wheel = psWheel, Bounds = new Rectangle(132, 118, 380, 30) };
            psLightText = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(140, 156), Size = new Size(500, 26), UseMnemonic = false,
                Text = "Drag on the wheel to pick the light color" };
            psWheel.Changing += delegate { psBar.Invalidate(); PsPreviewLight(); };
            psBar.Changing += delegate { PsPreviewLight(); };
            psWheel.Picked += delegate { PsSaveLight(); };
            psBar.Picked += delegate { PsSaveLight(); };
            var off = Ui.MakeButton("Light off", new Rectangle(520, 116, 122, 34), false);
            off.Click += delegate { PsSetLight(Color.Black, true); psLightText.Text = "Light bar off"; };
            p.Controls.AddRange(new Control[] { psWheel, psBar, psLightText, off });

            psLedLabel = new Label { Text = "Player lights", Font = Ui.Bold, Location = new Point(0, 226), Size = new Size(300, 26) };
            p.Controls.Add(psLedLabel);
            psLedBtns = PsButtons(p, PsLedNames, 254, 102, i => { psLive_Set(1, i); });
            psMicLabel = new Label { Text = "Mic light", Font = Ui.Bold, Location = new Point(0, 304), Size = new Size(300, 26) };
            p.Controls.Add(psMicLabel);
            psMicBtns = PsButtons(p, PsMicNames, 332, 150, i => { psLive_Set(2, i); });
            psTrigLabel = new Label { Text = "Trigger resistance (adaptive triggers)", Font = Ui.Bold, Location = new Point(0, 382), Size = new Size(400, 26) };
            p.Controls.Add(psTrigLabel);
            psTrigBtns = PsButtons(p, PsTrigNames, 410, 150, i => { psLive_Set(3, i); });

            psNote = new Label
            {
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 462), Size = new Size(650, 80), UseMnemonic = false,
                Text = "GearDeck remembers these and sets them again whenever the controller is plugged in. Games and Steam can change them while they run. " +
                       "Works by cable with DualSense, DualSense Edge, DualShock 4, and Battle Beaver or other modded versions of them."
            };
            p.Controls.Add(psNote);
        }

        Button[] PsButtons(Panel p, string[] names, int y, int w, Action<int> click)
        {
            var arr = new Button[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                int idx = i;
                var b = Ui.MakeButton(names[i], new Rectangle(i * (w + 6), y, w, 38), false);
                b.Click += delegate { click(idx); };
                arr[i] = b;
                p.Controls.Add(b);
            }
            return arr;
        }

        static void MarkButtons(Button[] arr, int sel)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                bool on = i == sel;
                arr[i].BackColor = on ? Ui.Accent : Ui.ButtonBg;
                arr[i].ForeColor = on ? Color.White : Ui.ButtonText;
                arr[i].FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
                arr[i].Font = on ? Ui.Bold : Ui.Base;
            }
        }

        // Opens the connected PlayStation controller, starts reading it and puts back the saved choices.
        void PsConnect()
        {
            if (devs == null || !devs.PadSony) { PsDisconnect(); return; }
            if (psLive != null && psLive.Path == devs.PadHidPath && psLive.Alive) return;
            PsDisconnect();
            try { psLive = PsPad.Open(); } catch { psLive = null; }
            if (psLive == null) return;
            try { psLive.StartReading(); } catch { }
            int light = Store.PsLight, leds = Store.PsLeds, mic = Store.PsMic, trig = Store.PsTrigger;
            if (light != 0) { psLive.Light = Color.FromArgb(light & 0xFFFFFF); psLive.LightSet = true; psLive.Light = Color.FromArgb(255, psLive.Light); }
            if (leds > 0) psLive.PlayerLeds = leds - 1;
            if (mic > 0) psLive.MicLed = mic - 1;
            if (trig > 0) psLive.Trigger = trig - 1;
            var pad = psLive;
            psFirmware = null;
            RunInBackground(() => { try { pad.Send(); psFirmware = pad.FirmwareInfo(); } catch { } }, () => { RefreshPsPage(); });
        }

        // ---------------- Monitor: display settings, the monitor's own picture settings, and full-screen tests
        Label monInfo, monTestInfo, monWarn;
        List<Button> monScreenBtns = new List<Button>();
        FlatCombo monResCombo;
        List<Size> monResVals = new List<Size>();
        Button[] monHzBtns = new Button[6];
        Button[] monOriBtns = new Button[4];
        Button monMainBtn;
        Label monMainNote;
        ToggleSwitch monHdr;
        Label monHdrNote;
        FlatSlider[] monDdc = new FlatSlider[7];
        Label[] monDdcName = new Label[7], monDdcVal = new Label[7];
        Label monDdcNote;
        int[][] monDdcMax = new int[7][];
        int monDdcGen;
        readonly Dictionary<int, int> monDdcPending = new Dictionary<int, int>();
        System.Windows.Forms.Timer monDdcTimer;
        bool monFilling, monDdcBusy;
        int monTarget = -1;        // the picked display (index into monList), -1 = the one GearDeck is on
        List<Displays.Info> monList = new List<Displays.Info>();
        bool monHooked;
        // A change waiting for "Keep": everything goes back on its own if nobody confirms.
        System.Windows.Forms.Timer monRevertTimer;
        Displays.Snapshot monRevert;
        string monRevertWhat;
        int monRevertLeft;
        static readonly string[] OriNames = { "Landscape", "Portrait", "Upside down", "Portrait flipped" };

        void AddDisplayPicker(Panel p, int y)
        {
            p.Controls.Add(new Label { Text = "Display:", Font = Ui.Bold, Location = new Point(0, y + 6), Size = new Size(96, 26) });
            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                var b = Ui.MakeButton("Display " + (i + 1), new Rectangle(100 + i * 114, y, 108, 34), false);
                b.Font = Ui.Small;
                b.Click += delegate { monTarget = idx; ShowMonitorInfo(); MonPickChanged(); };
                b.Visible = false;
                b.Tag = i;
                monScreenBtns.Add(b);
                p.Controls.Add(b);
            }
            var ident = Ui.MakeButton("Identify", new Rectangle(556, y, 106, 34), false);
            ident.Font = Ui.Small;
            ident.Click += delegate { IdentifyMonitors(); };
            p.Controls.Add(ident);
        }

        // Identify: a big number and the monitor's name on each screen for a few seconds (click one to pick it)
        readonly List<Form> identForms = new List<Form>();
        System.Windows.Forms.Timer identTimer;
        void IdentifyMonitors()
        {
            CloseIdentify();
            ShowMonitorInfo();
            var picked = MonPicked();
            for (int i = 0; i < monList.Count; i++)
            {
                var m = monList[i];
                if (m == null || m.Screen == null) continue;
                int idx = i;
                bool sel = m == picked;
                var wa = m.Screen.WorkingArea;
                float s = Math.Max(1f, wa.Height / 800f);   // the same share of every screen, big or small
                int w = (int)(380 * s), ht = (int)(240 * s);
                var fm = new Form
                {
                    FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true, StartPosition = FormStartPosition.Manual,
                    BackColor = sel ? Ui.Accent : Color.FromArgb(24, 24, 27), Size = new Size(w, ht), Cursor = Cursors.Hand
                };
                fm.Location = new Point(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - ht) / 2);
                var num = new Label { Text = (i + 1).ToString(), Font = new Font(Ui.Bold.FontFamily, 96f * s, FontStyle.Bold, GraphicsUnit.Pixel), ForeColor = Color.White, TextAlign = ContentAlignment.MiddleCenter, Bounds = new Rectangle(0, (int)(8 * s), w, (int)(150 * s)), UseMnemonic = false };
                string name = !string.IsNullOrEmpty(m.Monitor) ? m.Monitor : "Display " + (i + 1);
                var info = new Label { Text = name + "\n" + m.Width + " × " + m.Height + (m.Hz > 0 ? "  ·  " + m.Hz + " Hz" : "") + (sel ? "  ·  picked" : ""), Font = new Font(Ui.Base.FontFamily, 17f * s, GraphicsUnit.Pixel), ForeColor = Color.FromArgb(230, 255, 255, 255), TextAlign = ContentAlignment.TopCenter, Bounds = new Rectangle(0, (int)(160 * s), w, (int)(76 * s)), UseMnemonic = false };
                EventHandler pick = delegate { monTarget = idx; CloseIdentify(); ShowMonitorInfo(); MonPickChanged(); };
                fm.Click += pick; num.Click += pick; info.Click += pick;
                fm.Controls.Add(num); fm.Controls.Add(info);
                identForms.Add(fm);
                fm.Show(this);
            }
            if (identTimer == null)
            {
                identTimer = new System.Windows.Forms.Timer { Interval = 4000 };
                identTimer.Tick += delegate { CloseIdentify(); };
            }
            identTimer.Stop(); identTimer.Start();
            SetStatus("Each screen shows its number for a few seconds. Click one to pick it.");
        }
        void CloseIdentify()
        {
            if (identTimer != null) identTimer.Stop();
            foreach (var fm in identForms) { try { fm.Close(); fm.Dispose(); } catch { } }
            identForms.Clear();
        }

        void BuildMonitorPage(Panel p)
        {
            monInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 30), Size = new Size(650, 22), UseMnemonic = false };
            p.Controls.Add(monInfo);
            AddDisplayPicker(p, 56);

            var card = new CardPanel { Bounds = new Rectangle(0, 100, 662, 214), Title = "Display" };
            p.Controls.Add(card);
            monWarn = new Label { Font = Ui.Small, ForeColor = Color.FromArgb(234, 179, 8), Location = new Point(90, 11), Size = new Size(382, 20), TextAlign = ContentAlignment.TopRight, UseMnemonic = false };
            card.Controls.Add(monWarn);
            var best = Ui.MakeButton("Best settings", new Rectangle(484, 6, 164, 30), true);
            best.Font = Ui.Small;
            best.Click += delegate { UseBestDisplaySettings(); };
            card.Controls.Add(best);
            string[] rows = { "Resolution", "Refresh rate", "Orientation", "Main display" };
            for (int r = 0; r < rows.Length; r++)
                card.Controls.Add(new Label { Text = rows[r], Font = Ui.Base, Location = new Point(14, 42 + r * 44), Size = new Size(124, 26) });
            monResCombo = new FlatCombo { Location = new Point(140, 38), Width = 280 };
            monResCombo.SelectedIndexChanged += delegate { if (!monFilling && monResCombo.SelectedIndex >= 0) SetResolution(monResVals[monResCombo.SelectedIndex]); };
            card.Controls.Add(monResCombo);
            for (int i = 0; i < monHzBtns.Length; i++)
            {
                var b = Ui.MakeButton("", new Rectangle(140 + i * 84, 80, 78, 32), false);
                b.Font = Ui.Small;
                b.Click += delegate { if (b.Tag is int) SetRefreshRate((int)b.Tag); };
                b.Visible = false;
                monHzBtns[i] = b;
                card.Controls.Add(b);
            }
            for (int i = 0; i < 4; i++)
            {
                int o = i;
                var b = Ui.MakeButton(OriNames[i], new Rectangle(140 + i * 126, 124, 120, 32), false);
                b.Font = Ui.Small;
                b.Click += delegate { SetOrientation(o); };
                monOriBtns[i] = b;
                card.Controls.Add(b);
            }
            monMainBtn = Ui.MakeButton("Make this my main display", new Rectangle(140, 168, 230, 32), false);
            monMainBtn.Font = Ui.Small;
            monMainBtn.Click += delegate { SetMainDisplay(); };
            card.Controls.Add(monMainBtn);
            monMainNote = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(384, 174), Size = new Size(264, 22), UseMnemonic = false };
            card.Controls.Add(monMainNote);

            var hdr = new CardPanel { Bounds = new Rectangle(0, 324, 322, 92), Title = "HDR" };
            p.Controls.Add(hdr);
            monHdr = new ToggleSwitch { Text = "Use HDR", Font = Ui.Base, Location = new Point(14, 34), Size = new Size(200, 28) };
            monHdr.CheckedChanged += delegate { if (!monFilling) SetHdr(monHdr.Checked); };
            hdr.Controls.Add(monHdr);
            monHdrNote = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 64), Size = new Size(300, 22), UseMnemonic = false };
            hdr.Controls.Add(monHdrNote);

            var more = new CardPanel { Bounds = new Rectangle(340, 324, 322, 92), Title = "Scale, night light, layout" };
            p.Controls.Add(more);
            more.Controls.Add(new Label { Text = "Windows keeps these in its own settings.", Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 32), Size = new Size(300, 20) });
            var win = Ui.MakeButton("Windows display settings", new Rectangle(14, 54, 210, 30), false);
            win.Font = Ui.Small;
            win.Click += delegate { try { Process.Start("ms-settings:display"); } catch { SetStatus("Couldn't open Windows display settings."); } };
            more.Controls.Add(win);

            var pic = new CardPanel { Bounds = new Rectangle(0, 426, 662, 152), Title = "Monitor picture" };
            p.Controls.Add(pic);
            monDdcNote = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(180, 11), Size = new Size(468, 20), TextAlign = ContentAlignment.TopRight, UseMnemonic = false };
            pic.Controls.Add(monDdcNote);
            for (int i = 0; i < 7; i++)
            {
                int idx = i, col = i < 4 ? 0 : 1, row = i < 4 ? i : i - 4;
                int x = 14 + col * 330, y = 38 + row * 28;
                monDdcName[i] = new Label { Text = Ddc.Names[i], Font = Ui.Small, Location = new Point(x, y + 3), Size = new Size(86, 22) };
                monDdc[i] = new FlatSlider { Bounds = new Rectangle(x + 86, y, 176, 26), Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, TickFrequency = 25 };
                monDdc[i].ValueChanged += delegate { DdcMoved(idx); };
                monDdcVal[i] = new Label { Font = Ui.Small, Location = new Point(x + 266, y + 3), Size = new Size(48, 22), TextAlign = ContentAlignment.TopRight };
                pic.Controls.Add(monDdcName[i]); pic.Controls.Add(monDdc[i]); pic.Controls.Add(monDdcVal[i]);
            }
            ShowMonitorInfo();
        }

        void BuildMonitorTestPage(Panel p)
        {
            monTestInfo = new Label
            {
                Text = "Tests fill the picked display. Click or press Space for the next screen, right-click to go back, Esc to stop.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 30), Size = new Size(650, 22), UseMnemonic = false
            };
            p.Controls.Add(monTestInfo);
            AddDisplayPicker(p, 56);
            string[] titles = { "Dead pixels", "Backlight & glow", "Color banding", "Black & white", "Sharpness", "Run all tests" };
            string[] descs =
            {
                "Plain colors. Look for dots that stay lit, dark or one color.",
                "Black and grays. In a dark room, look for glow.",
                "Gradients should look smooth, with every step visible.",
                "Boxes near black and white. Seeing more is better.",
                "Fine lines and small text should look even and crisp.",
                "Every test, one after another, on the picked display."
            };
            for (int i = 0; i < titles.Length; i++)
            {
                int idx = i;
                var card = new CardPanel { Bounds = new Rectangle((i % 3) * 224, 106 + (i / 3) * 128, 214, 120), Title = titles[i] };
                card.Controls.Add(new Label { Text = descs[i], Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 32), Size = new Size(188, 44), UseMnemonic = false });
                var go = Ui.MakeButton("Start", new Rectangle(14, 78, 90, 32), i == titles.Length - 1);
                go.Font = Ui.Small;
                go.Click += delegate { RunScreenTest(idx); };
                card.Controls.Add(go);
                p.Controls.Add(card);
            }
        }

        void RefreshMonitorPage()
        {
            if (!monHooked)
            {
                monHooked = true;
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
            }
            ShowMonitorInfo();
            if (curPage == PageMon) ReadDdc();
            if (curPage == PageMonOsd) ReadOsd();
        }

        void OnDisplaysChanged(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            // A monitor plugged in, swapped or moved: show it, and read its own menu again when that tab is open.
            try
            {
                BeginInvoke((Action)(() =>
                {
                    string before = MonSignature();
                    ShowMonitorInfo();
                    bool changed = MonSignature() != before;

                    if (changed && curPage == PageMonOsd) ReadOsd(true);
                }));
            }
            catch { }
        }

        string MonSignature()
        {
            return string.Join("|", monList.Select(x => x.Device + "/" + x.Monitor).ToArray());
        }


        int MonHere()
        {
            Screen here;
            try { here = Screen.FromControl(this); } catch { here = Screen.PrimaryScreen; }
            return Math.Max(0, monList.FindIndex(m => m.Device == here.DeviceName));
        }

        Displays.Info MonPicked()
        {
            if (monList.Count == 0) return null;
            int t = monTarget >= 0 && monTarget < monList.Count ? monTarget : MonHere();
            return t < monList.Count ? monList[t] : null;
        }

        static string MaxHzFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MouseSettingsApp", "monitor_maxhz.txt"); } }
        Dictionary<string, int> monBestHz;

        // The fastest refresh rate a monitor has ever offered. When it offers less now, an overclock setting in its
        // own menu was most likely turned off.
        int BestHzSeen(Displays.Info m)
        {
            if (monBestHz == null)
            {
                monBestHz = new Dictionary<string, int>();
                try { if (File.Exists(MaxHzFile)) foreach (var l in File.ReadAllLines(MaxHzFile)) { var p = l.Split('\t'); int hz; if (p.Length == 2 && int.TryParse(p[1], out hz)) monBestHz[p[0]] = hz; } } catch { }
            }
            string key = (m.Monitor ?? m.Device) + " " + m.NativeW + "x" + m.NativeH;
            int seen;
            monBestHz.TryGetValue(key, out seen);
            if (m.MaxHz > seen)
            {
                monBestHz[key] = m.MaxHz;
                try { File.WriteAllLines(MaxHzFile, monBestHz.Select(kv => kv.Key + "\t" + kv.Value).ToArray()); } catch { }
                return m.MaxHz;
            }
            return seen;
        }

        string OverclockHint()
        {
            foreach (var m in monList)
            {
                int best = BestHzSeen(m);
                if (best > m.MaxHz + 1)
                    return "Display " + m.Number + " did " + best + " Hz before but Windows only offers " + m.MaxHz + " Hz now: turn its overclock setting back on in the monitor's own menu (often under Gaming), then press Best settings again.";
            }
            return null;
        }

        void ShowMonitorInfo()
        {
            if (monInfo == null) return;
            try { monList = Displays.All(); } catch { monList = new List<Displays.Info>(); }
            foreach (var x in monList) BestHzSeen(x);
            int hereIdx = MonHere();
            if (monTarget >= monList.Count) monTarget = -1;
            int target = monTarget >= 0 ? monTarget : hereIdx;
            var m = MonPicked();
            bool busy = monRevert != null;

            foreach (var b in monScreenBtns)
            {
                int i = (int)b.Tag;
                b.Visible = i < monList.Count;
                if (!b.Visible) continue;
                b.Text = "Display " + monList[i].Number + (i == hereIdx ? " (here)" : "");
                StyleSel(b, i == target);
            }
            if (m == null) { monInfo.Text = "Couldn't read your displays."; return; }
            monInfo.Text = (m.Monitor ?? "Display " + m.Number) + "  ·  " + m.Short + "  ·  " + m.Bits + "-bit color" + (m.Screen.Primary ? "  ·  main display" : "");

            monFilling = true;
            try
            {
                // Resolution
                monResVals = m.Resolutions;
                monResCombo.Items.Clear();
                for (int i = 0; i < monResVals.Count; i++)
                    monResCombo.Items.Add(monResVals[i].Width + " × " + monResVals[i].Height + (i == 0 ? "  (best)" : ""));
                monResCombo.SelectedIndex = monResVals.FindIndex(s => s.Width == m.NativeW && s.Height == m.NativeH);
                monResCombo.Enabled = !busy;

                // Refresh rate: the fastest six at this resolution
                var rates = m.Rates.OrderByDescending(r => r).Take(monHzBtns.Length).OrderBy(r => r).ToList();
                for (int i = 0; i < monHzBtns.Length; i++)
                {
                    var b = monHzBtns[i];
                    b.Visible = i < rates.Count;
                    if (!b.Visible) continue;
                    b.Tag = rates[i];
                    b.Text = rates[i] + " Hz";
                    b.Enabled = !busy;
                    StyleSel(b, rates[i] == m.Hz);
                }
                int seenHz = BestHzSeen(m);
                monWarn.Text = m.MaxHz > m.Hz + 1 ? "Runs at " + m.Hz + " Hz but can do " + m.MaxHz + " Hz"
                    : seenHz > m.MaxHz + 1 ? "Did " + seenHz + " Hz before: turn on overclock in the monitor's menu" : "";

                for (int i = 0; i < 4; i++) { monOriBtns[i].Enabled = !busy; StyleSel(monOriBtns[i], m.Orientation == i); }

                bool main = m.Screen.Primary;
                monMainBtn.Enabled = !main && !busy && monList.Count > 1;
                monMainNote.Text = main ? "This is your main display." : monList.Count > 1 ? "Taskbar and new windows open here." : "";

                monHdr.Checked = m.HdrOn;
                monHdr.Enabled = m.HdrSupported && !busy;
                monHdrNote.Text = !m.HdrSupported ? "This display doesn't offer HDR." : m.HdrOn ? "HDR is on." : "HDR is off.";
            }
            finally { monFilling = false; }

            if (navButtons != null && navButtons.Length > 3 && hereIdx < monList.Count)
            {
                string sub = monList[hereIdx].Short;
                if (navButtons[3].Sub != sub) { navButtons[3].Sub = sub; navButtons[3].Invalidate(); }
            }
        }

        static void StyleSel(Button b, bool on)
        {
            b.BackColor = on ? Ui.Accent : Ui.ButtonBg;
            b.ForeColor = on ? Color.White : Ui.ButtonText;
            b.FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
        }

        // ---- changes that could leave a black screen: try, then wait 15 seconds for Confirm
        void TryDisplayChange(string what, Func<int> change)
        {
            if (monRevert != null) return;
            var snap = Displays.Save();
            int r;
            try { r = change(); } catch { r = -1; }
            if (r != 0) { try { Displays.Restore(snap); } catch { } SetStatus("Windows didn't accept that (" + what + "). Nothing was changed."); ShowMonitorInfo(); return; }
            monRevert = snap;
            monRevertWhat = what;
            monRevertLeft = 15;
            if (monRevertTimer == null)
            {
                monRevertTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                monRevertTimer.Tick += delegate { MonRevertTick(); };
            }
            ShowConfirmBox("Keep " + what + "?", "", "Keep", () =>
            {
                monRevertTimer.Stop();
                monRevert = null;
                SetStatus("Kept: " + monRevertWhat + ".");
                ShowMonitorInfo();
            });
            SetStatus("Keep " + what + "? Click Confirm (bottom right) within 15 s, or it goes back.");
            monRevertTimer.Start();
            ShowMonitorInfo();
        }

        void MonRevertTick()
        {
            if (monRevert == null) { monRevertTimer.Stop(); return; }
            monRevertLeft--;
            bool cancelled = confirmBtn != null && !confirmBtn.Visible;
            if (monRevertLeft > 0 && !cancelled)
            {
                SetStatus("Keep " + monRevertWhat + "? Click Confirm (bottom right) within " + monRevertLeft + " s, or it goes back.");
                return;
            }
            MonRevertNow();
        }

        void MonRevertNow()
        {
            if (monRevert == null) return;
            if (monRevertTimer != null) monRevertTimer.Stop();
            var snap = monRevert;
            monRevert = null;
            CloseConfirmBox();
            int r = -1;
            try { r = Displays.Restore(snap); } catch { }
            SetStatus(r == 0 ? "Put your displays back the way they were." : "Couldn't put everything back. Check Windows display settings.");
            if (!IsDisposed) ShowMonitorInfo();
        }

        // Best settings: every display at its sharpest resolution and the fastest refresh rate it has there (one change, one Keep).
        void UseBestDisplaySettings() { UseBestDisplaySettings(null); }
        // What Best settings would change on the displays: { device, width, height, Hz, display number }.
        List<object[]> BestDisplayPlan()
        {
            var plan = new List<object[]>();
            foreach (var m in monList)
            {
                var res = m.Resolutions;
                if (res.Count == 0) continue;
                var s = res[0];
                var rates = m.Modes.Where(x => x[0] == s.Width && x[1] == s.Height).Select(x => x[2]).ToList();
                int hz = rates.Count > 0 ? rates.Max() : m.Hz;
                if (s.Width == m.NativeW && s.Height == m.NativeH && hz == m.Hz) continue;
                plan.Add(new object[] { m.Device, s.Width, s.Height, hz, m.Number });
            }
            return plan;
        }

        static string PlanText(List<object[]> plan)
        {
            return string.Join(", ", plan.Select(p => "display " + p[4] + " → " + p[1] + " × " + p[2] + " at " + p[3] + " Hz").ToArray());
        }

        void UseBestDisplaySettings(string before)
        {
            ShowMonitorInfo();
            string hint = OverclockHint();
            var plan = BestDisplayPlan();
            if (plan.Count == 0)
            {
                if (hint != null) { SetStatus(hint); if (monWarn != null) monWarn.Text = hint.Substring(0, hint.IndexOf(':')); return; }
                SetStatus((before ?? "") + "Displays already at their best: " + string.Join(", ", monList.Select(m => m.Short.Replace("  ·  ", " at "))) + ".");
                return;
            }
            string what = string.Join(", ", plan.Select(p => "display " + p[4] + " at " + p[1] + " × " + p[2] + ", " + p[3] + " Hz"));
            TryDisplayChange(what, () => Displays.SetModes(plan));
        }

        void SetResolution(Size s)
        {
            var m = MonPicked();
            if (m == null || (s.Width == m.NativeW && s.Height == m.NativeH)) return;
            // keep the refresh rate if this resolution has it, else the fastest it has
            var rates = m.Modes.Where(x => x[0] == s.Width && x[1] == s.Height).Select(x => x[2]).ToList();
            int hz = rates.Contains(m.Hz) ? m.Hz : rates.Count > 0 ? rates.Max() : m.Hz;
            string dev = m.Device;
            TryDisplayChange(s.Width + " × " + s.Height + " at " + hz + " Hz", () => Displays.SetMode(dev, s.Width, s.Height, hz));
        }

        void SetRefreshRate(int hz)
        {
            var m = MonPicked();
            if (m == null || hz == m.Hz) return;
            string dev = m.Device; int w = m.NativeW, h = m.NativeH;
            TryDisplayChange(hz + " Hz", () => Displays.SetMode(dev, w, h, hz));
        }

        void SetOrientation(int o)
        {
            var m = MonPicked();
            if (m == null || o == m.Orientation) return;
            string dev = m.Device;
            TryDisplayChange(OriNames[o].ToLowerInvariant(), () => Displays.SetOrientation(dev, o));
        }

        void SetMainDisplay()
        {
            var m = MonPicked();
            if (m == null || m.Screen.Primary) return;
            string dev = m.Device;
            TryDisplayChange("display " + m.Number + " as the main display", () => Displays.SetPrimary(dev));
        }

        void SetHdr(bool on)
        {
            var m = MonPicked();
            if (m == null || !m.HdrSupported) return;
            bool ok = false;
            try { ok = Displays.SetHdr(m, on); } catch { }
            SetStatus(ok ? "HDR turned " + (on ? "on" : "off") + " on display " + m.Number + "." : "Windows didn't change HDR on this display.");
            ShowMonitorInfo();
        }

        // ---- the monitor's own settings (DDC/CI): read in the background, changes sent shortly after the slider stops
        void ReadDdc()
        {
            var m = MonPicked();
            if (m == null || monDdcNote == null) return;
            int gen = ++monDdcGen;
            var bounds = m.Screen.Bounds;
            monDdcNote.Text = "Reading the monitor...";
            for (int i = 0; i < 7; i++) monDdc[i].Enabled = false;
            int[][] vals = null;
            RunInBackground(() => { try { vals = Ddc.ReadAll(bounds); } catch { vals = null; } }, () =>
            {
                if (gen != monDdcGen) return;
                monDdcMax = vals ?? new int[7][];
                int found = 0;
                monFilling = true;
                try
                {
                    for (int i = 0; i < 7; i++)
                    {
                        var v = monDdcMax[i];
                        bool has = v != null;
                        monDdc[i].Enabled = has;
                        monDdcName[i].ForeColor = has ? Ui.Text : Ui.Muted;
                        if (!has) { monDdcVal[i].Text = "—"; continue; }
                        found++;
                        monDdc[i].Maximum = v[1];
                        monDdc[i].TickFrequency = Math.Max(1, v[1] / 4);
                        monDdc[i].LargeChange = Math.Max(1, v[1] / 10);
                        monDdc[i].Value = v[0];
                        monDdcVal[i].Text = v[0].ToString();
                    }
                }
                finally { monFilling = false; }
                monDdcNote.Text = found > 0 ? "Changes the monitor itself, like its own buttons do." : "Not available: turn on DDC/CI in the monitor's own menu.";
            });
        }

        void DdcMoved(int i)
        {
            if (monFilling || monDdcMax[i] == null) return;
            monDdcVal[i].Text = monDdc[i].Value.ToString();
            monDdcPending[i] = monDdc[i].Value;
            if (monDdcTimer == null)
            {
                monDdcTimer = new System.Windows.Forms.Timer { Interval = 120 };
                monDdcTimer.Tick += delegate { SendDdc(); };
            }
            monDdcTimer.Stop();
            monDdcTimer.Start();
        }

        void SendDdc()
        {
            if (monDdcBusy) return;   // the tick comes again
            monDdcTimer.Stop();
            var m = MonPicked();
            if (m == null || monDdcPending.Count == 0) return;
            var work = monDdcPending.ToList();
            monDdcPending.Clear();
            var bounds = m.Screen.Bounds;
            monDdcBusy = true;
            bool ok = true;
            RunInBackground(() => { foreach (var kv in work) { try { ok &= Ddc.Set(bounds, Ddc.Codes[kv.Key], kv.Value); } catch { ok = false; } } }, () =>
            {
                monDdcBusy = false;
                if (!ok) SetStatus("The monitor didn't take the change.");
                else ScheduleMonitorSave(bounds);
                if (monDdcPending.Count > 0) monDdcTimer.Start();
            });
        }

        // ---- Monitor menu: every setting the monitor says DDC/CI can change (its own on-screen menu)
        Label osdInfo, osdNote;
        CardPanel osdCard;
        Button osdMore, osdBest, osdLearnBtn, osdGuide;
        string osdGuideUrl;
        Panel osdAsk;
        Label osdAskText;
        TextBox osdAskBox;
        bool osdLearning;
        int osdLearnGen;
        Ddc.Feature osdAskFeature;
        List<KeyValuePair<byte, int>> osdUndo;   // what Best settings changed, to put back
        System.Windows.Forms.Timer monSaveTimer;
        Rectangle monSaveBounds;
        List<Ddc.Feature> osdList = new List<Ddc.Feature>();
        // The last menu read from each monitor: shown at once when its tab opens, while fresh values are read.
        readonly Dictionary<string, List<Ddc.Feature>> osdCache = new Dictionary<string, List<Ddc.Feature>>();
        bool osdPrefetched;
        List<Ddc.Feature> CachedOsd(string key)
        {
            List<Ddc.Feature> l;
            lock (osdCache) return key != null && osdCache.TryGetValue(key, out l) && l.Count > 0 ? l : null;
        }
        // Reads every monitor's menu in the background a few seconds after GearDeck opens, so the Monitor menu tab
        // shows right away the first time too.
        void PrefetchOsd()
        {
            if (osdPrefetched) return;
            osdPrefetched = true;
            var jobs = monList.Where(x => x != null && x.Screen != null).Select(x => new { B = x.Screen.Bounds, Key = x.Monitor ?? x.Device }).ToList();
            var t = new System.Windows.Forms.Timer { Interval = 4000 };
            t.Tick += delegate
            {
                t.Stop(); t.Dispose();
                foreach (var j in jobs)
                {
                    var job = j;
                    new Thread(() =>
                    {
                        try
                        {
                            if (CachedOsd(job.Key) != null) return;
                            string model;
                            var l = Ddc.ReadMenu(job.B, job.Key, false, out model);
                            if (l != null && l.Count > 0) lock (osdCache) if (!osdCache.ContainsKey(job.Key)) osdCache[job.Key] = l;
                        }
                        catch { }
                    }) { IsBackground = true }.Start();
                }
            };
            t.Start();
        }
        readonly List<Control> osdRows = new List<Control>();
        int osdGen, osdPage;
        string osdModel;
        readonly Dictionary<byte, int> osdPending = new Dictionary<byte, int>();
        System.Windows.Forms.Timer osdTimer;
        bool osdBusy;
        const int OsdPerPage = 24;

        // TFTCentral's best-settings guides (tftcentral.co.uk/best-settings-guides-index): "Brand MODEL|page"
        static readonly string[] BestGuides = {
            "Alienware AW3226Q|alienware-aw3226q-2",
            "Alienware AW3926QW|alienware-aw3926qw-2",
            "ASRock PGO32UFS|asrock-phantom-gaming-pgo32ufs-2",
            "ASRock PG27FFX2A|asrock-phantom-gaming-pg27ffx2a-2",
            "Asus XG27AQNGV|asus-rog-strix-pulsar-xg27aqngv-2",
            "Asus XG27AQDMG|asus-rog-strix-xg27aqdmg-gen-2-2",
            "Asus XG27AQWMG|asus-rog-strix-xg27aqwmg-2",
            "Asus XG32UCWMG|asus-rog-strix-xg32ucwmg-best-settings-guide",
            "Asus XG32UQWMS|asus-rog-strix-xg32uqwms-2",
            "Asus PG259QWS|asus-rog-swift-pg259qws-ace-2",
            "Asus PG27AQDM|guide-asus-rog-swift-oled-pg27aqdm-best-settings",
            "Asus PG27AQDP|guide-best-settings-for-the-asus-rog-swift-pg27aqdp",
            "Asus PG27AQN|guide-asus-rog-swift-pg27aqn-best-settings",
            "Asus PG27AQWP|asus-rog-swift-pg27aqwp-w-2",
            "Asus PG27UCDM|asus-rog-swift-pg27ucdm-best-settings-guide",
            "Asus PG32UCDM3|asus-rog-swift-pg32ucdm3-2",
            "Asus PG32UCDM|guide-best-settings-for-the-asus-rog-swift-pg32ucdm",
            "Asus PG32UCDP|guide-best-settings-for-the-asus-rog-swift-pg32ucdp",
            "Asus PG32UCWM|asus-rog-swift-pg32ucwm-2",
            "Asus PG34WCDN|asus-rog-swift-pg34wcdn-2",
            "Asus PG42UQ|guide-asus-rog-swift-pg42uq-best-settings-for-desktop-gaming-and-hdr",
            "BenQ MA320U|benq-ma320u-ma320up",
            "Dell AW3225QF|guide-best-settings-for-the-dell-alienware-aw3225qf",
            "Dell AW3426DW|dell-alienware-aw3426dw-2",
            "Dell U5226KW|dell-ultrasharp-u5226kw-2",
            "Gigabyte FO27Q28G|gigabyte-aorus-elite-fo27q28g-2",
            "Gigabyte FO32U2P|guide-best-settings-for-the-gigabyte-aorus-fo32u2p",
            "Gigabyte GO27Q24G|gigabyte-go27q24g-2",
            "Gigabyte MO27Q28G|gigabyte-mo27q28g-2",
            "iiyama GB3290QSU|iiyama-gold-phoenix-gb3290qsu-2",
            "KOORUI S2741LM|koorui-s2741lm-2",
            "KTC M27P6|ktc-m27p6-2",
            "LG 32U990A|lg-ultrafine-32u990a-2",
            "LG 27GM950B|lg-ultragear-evo-27gm950b-2",
            "LG 39GX950B|lg-39gx950b",
            "LG 25G590B|lg-ultragear-25g590b-2",
            "LG 27GR95QE|guide-lg-27gr95qe-best-settings",
            "LG 32GS95UE|guide-best-settings-for-the-lg-32gs95ue",
            "LG 45GX950A|lg-45gx950a-best-settings-guide",
            "MSI 272QPX50|msi-mag-272qp-x50-best-settings-guide",
            "MSI 274QPFX30MV|msi-mag-274qpf-x30mv",
            "MSI MAG341CQP|guide-best-settings-for-the-msi-mag-341cqp",
            "MSI MEG342C|guide-msi-meg-342c-qd-oled-best-settings",
            "MSI 271QRX50|msi-mpg-271qr-x50-2",
            "MSI 271QRX|guide-best-settings-for-the-msi-mpg-271qrx",
            "MSI 272URX|msi-mpg-272urx-best-settings-guide",
            "MSI 274URDFW|msi-mpg-274urdfw-e16m-best-settings-guide",
            "MSI 321URX|best-settings-guide-for-the-msi-mpg-321urx",
            "MSI 322URX24|msi-mpg-322ur-x24-2",
            "MSI 341CQPX|guide-best-settings-for-the-msi-mpg-341cqpx",
            "MSI 341CQRX36|msi-mpg-341cqr-x36-2",
            "MSI 491CQP|guide-best-settings-for-the-msi-mpg-491cqp",
            "MSI MP275QPDG|msi-pro-mp275qpdg-2",
            "Philips 27E3U7903|philips-brilliance-27e3u7903-2",
            "Samsung G80HS|samsung-odyssey-g80hs-2",
            "Samsung G80SD|guide-best-settings-for-the-samsung-odyssey-g80sd",
            "Z-EDGE UG40P|z-edge-infinyx-ug40p-2",
        };
        static string Alnum(string s) { return new string((s ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray()); }
        // The expert guide for this monitor, if there is one: longest model match wins (PG32UCDM3 before PG32UCDM)
        static string BestGuideFor(params string[] names)
        {
            string best = null; int bestLen = 0;
            foreach (var g in BestGuides)
            {
                var parts = g.Split('|');
                var model = Alnum(parts[0].Substring(parts[0].IndexOf(' ') + 1));
                if (model.Length < 5 || model.Length <= bestLen) continue;
                foreach (var n in names)
                    if (Alnum(n).Contains(model)) { best = "https://tftcentral.co.uk/best-settings/" + parts[1]; bestLen = model.Length; break; }
            }
            return best;
        }
        void ShowOsdGuide()
        {
            var m = MonPicked();
            osdGuideUrl = m == null ? null : BestGuideFor(m.Monitor, osdModel);
            if (osdGuide != null) osdGuide.Visible = osdGuideUrl != null;

        }        void BuildMonitorOsdPage(Panel p)
        {
            osdInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 30), Size = new Size(650, 22), UseMnemonic = false };
            p.Controls.Add(osdInfo);
            AddDisplayPicker(p, 56);
            osdCard = new CardPanel { Bounds = new Rectangle(0, 100, 662, 478), Title = "Monitor menu" };
            // The card and its 40-odd rows are drawn off screen first, then shown in one go (no half-drawn frame).
            osdCard.HandleCreated += delegate { SetWindowLong(osdCard.Handle, -20, GetWindowLong(osdCard.Handle, -20) | 0x02000000); };   // WS_EX_COMPOSITED
            p.Controls.Add(osdCard);
            osdNote = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 452), Size = new Size(470, 20), UseMnemonic = false, AutoEllipsis = true };
            osdCard.Controls.Add(osdNote);
            osdLearnBtn = Ui.MakeButton("Name settings", new Rectangle(500, 449, 148, 26), false);
            osdLearnBtn.Font = Ui.Small;
            osdLearnBtn.Click += delegate { if (osdLearning) StopOsdLearn("Stopped."); else StartOsdLearn(); };
            osdCard.Controls.Add(osdLearnBtn);

            // "What is it called?" after a monitor-only setting changed
            osdAsk = new Panel { Bounds = new Rectangle(14, 352, 634, 88), BackColor = Ui.Mix(Ui.Accent, osdCard.BackColor, 0.18), Visible = false };
            osdAskText = new Label { Font = Ui.Small, Location = new Point(12, 8), Size = new Size(610, 22), UseMnemonic = false, AutoEllipsis = true };
            osdAskBox = new TextBox { Font = Ui.Base, Location = new Point(12, 44), Size = new Size(300, 30), BackColor = Ui.Input, ForeColor = Ui.Text, BorderStyle = BorderStyle.FixedSingle };
            osdAskBox.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
            osdAskBox.AutoCompleteSource = AutoCompleteSource.CustomSource;
            osdAskBox.AutoCompleteCustomSource.AddRange(new[] { "Overdrive", "Trace Free", "ELMB", "ELMB Sync", "Shadow Boost", "VividPixel", "Blue Light Filter", "Adaptive-Sync", "Variable Backlight", "Dynamic Dimming", "Black Stabilizer", "Crosshair", "Timer", "FPS Counter", "Sniper", "Eye Care", "Low Blue Light", "Flicker-free", "Response Time", "Motion Blur Reduction", "Power Indicator", "Key Lock", "Menu Timeout", "Auto Input", "Aspect Ratio", "Skin Tone", "Smart View", "HDR", "Light in Black", "Low Input Lag" });
            osdAskBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; OsdAskSave(); } };
            var save = Ui.MakeButton("Save name", new Rectangle(324, 44, 120, 30), true);
            save.Font = Ui.Small;
            save.Click += delegate { OsdAskSave(); };
            var skip = Ui.MakeButton("Skip", new Rectangle(452, 44, 80, 30), false);
            skip.Font = Ui.Small;
            skip.Click += delegate { osdAsk.Visible = false; StartOsdLearn(); };
            osdAsk.Controls.Add(osdAskText); osdAsk.Controls.Add(osdAskBox); osdAsk.Controls.Add(save); osdAsk.Controls.Add(skip);
            osdCard.Controls.Add(osdAsk);
            osdBest = Ui.MakeButton("Best settings", new Rectangle(330, 6, 126, 30), true);
            osdBest.Font = Ui.Small;
            osdBest.Click += delegate { if (osdUndo != null) OsdUndoBest(); else OsdBestSettings(); };
            osdCard.Controls.Add(osdBest);
            osdGuide = Ui.MakeButton("Expert guide", new Rectangle(198, 6, 126, 30), false);
            osdGuide.Font = Ui.Small;
            osdGuide.Visible = false;
            osdGuide.Click += delegate { if (osdGuideUrl != null) try { Process.Start(osdGuideUrl); } catch { SetStatus("Couldn't open the guide."); } };
            osdCard.Controls.Add(osdGuide);
            var again = Ui.MakeButton("Read again", new Rectangle(462, 6, 92, 30), false);
            again.Font = Ui.Small;
            again.Click += delegate { osdFresh = true; ReadOsd(); };
            osdCard.Controls.Add(again);
            osdMore = Ui.MakeButton("More", new Rectangle(560, 6, 88, 30), false);
            osdMore.Font = Ui.Small;
            osdMore.Visible = false;
            osdMore.Click += delegate { osdPage++; ShowOsdRows(); };
            osdCard.Controls.Add(osdMore);
        }

        void MonPickChanged()
        {
            if (curPage == PageMonOsd) ReadOsd(); else ReadDdc();
        }

        void ReadOsd() { ReadOsd(false); }
        void ReadOsd(bool quiet)
        {

            var m = MonPicked();
            if (m == null || osdCard == null) return;
            if (quiet && (osdBusy || osdPending.Count > 0)) return;   // the send re-reads when it's done
            // the same monitor as on screen: keep its rows while the values refresh
            if (!quiet && !osdFresh && osdList.Count > 0 && osdKey == (m.Monitor ?? m.Device)) quiet = true;
            // a monitor read before: show its menu at once, then refresh the values
            var kept = osdFresh ? null : CachedOsd(m.Monitor ?? m.Device);
            if (!quiet && kept != null)
            {
                SetOsdUndo(null);
                osdList = kept;
                osdPage = 0;
                ShowOsdRows();
                quiet = true;
            }
            osdKey = m.Monitor ?? m.Device;
            int gen = ++osdGen;
            var bounds = m.Screen.Bounds;
            // the same line the read ends with, so the text doesn't jump when it's done
            osdInfo.Text = (m.Monitor ?? "Display " + m.Number) + "  ·  display " + m.Number + "  ·  the monitor's own menu, over DDC/CI";
            if (!quiet && CachedOsd(m.Monitor ?? m.Device) == null) osdNote.Text = "Reading the monitor's menu...";
            if (osdLearning) StopOsdLearn(null);
            if (osdAsk != null) osdAsk.Visible = false;
            if (!quiet)
            {
                SetOsdUndo(null);
                osdList = new List<Ddc.Feature>();
                osdPage = 0;
                ShowOsdRows();
            }
            List<Ddc.Feature> list = null;
            string model = null;
            string key = m.Monitor ?? m.Device;
            bool fresh = osdFresh;
            osdFresh = false;
            RunInBackground(() => { try { list = Ddc.ReadMenu(bounds, key, fresh, out model); } catch { list = null; } }, () =>
            {
                if (gen != osdGen) return;
                list = list ?? new List<Ddc.Feature>();
                // the same settings as on screen: just new values, put into the rows in place (no rebuild, no flicker)
                bool inPlace = UpdateOsdInPlace(list);
                if (!inPlace) osdList = list;
                if (osdList.Count > 0) lock (osdCache) osdCache[key] = osdList;
                osdModel = model;
                if (m.Monitor == null && !string.IsNullOrEmpty(model)) osdInfo.Text = model + "  ·  display " + m.Number + "  ·  the monitor's own menu, over DDC/CI";
                osdNote.Text = osdList.Count > 0 ? "Changes the monitor itself, like its own buttons do." : "Not available: turn on DDC/CI in the monitor's own menu.";
                if (!inPlace) ShowOsdRows();
                ShowOsdGuide();
            });
        }

        void ClearOsdRows()
        {
            foreach (var c in osdRows)
            {
                osdCard.Controls.Remove(c);
                zoomBase.Remove(c); zoomFont.Remove(c); zoomHooked.Remove(c);
                c.Dispose();
            }
            osdRows.Clear();
        }

        // The controls on screen for each setting, so fresh values can go into them without rebuilding the rows.
        readonly Dictionary<byte, Control> osdCtl = new Dictionary<byte, Control>();
        readonly Dictionary<byte, Label> osdValLbl = new Dictionary<byte, Label>();

        static string OsdShape(List<Ddc.Feature> l)
        {
            return string.Join(";", l.Select(f => f.Code + "/" + f.Name + "/" + (f.Action ? "a" : f.Values == null ? "s" + f.Max : string.Join(",", f.Values))).ToArray());
        }

        // Fresh values for the same settings: put them into the rows on screen. False when the rows have to be rebuilt.
        bool UpdateOsdInPlace(List<Ddc.Feature> fresh)
        {
            if (osdList.Count == 0 || fresh.Count != osdList.Count || OsdShape(fresh) != OsdShape(osdList)) return false;
            monFilling = true;
            try
            {
                for (int i = 0; i < fresh.Count; i++)
                {
                    var f = osdList[i];
                    f.Cur = fresh[i].Cur;
                    Control c;
                    if (!osdCtl.TryGetValue(f.Code, out c)) continue;
                    var combo = c as FlatCombo;
                    var vals = c.Tag as List<int>;
                    if (combo != null && vals != null)
                    {
                        int k = vals.IndexOf(f.Cur);
                        if (k < 0) return false;   // a value that isn't in the list: rebuild to show it
                        if (combo.SelectedIndex != k) combo.SelectedIndex = k;
                    }
                    var s = c as FlatSlider;
                    if (s != null)
                    {
                        int v = Math.Min(Math.Max(f.Cur, s.Minimum), s.Maximum);
                        if (s.Value != v) s.Value = v;
                        Label vl;
                        if (osdValLbl.TryGetValue(f.Code, out vl)) vl.Text = f.Cur.ToString();
                    }
                }
            }
            finally { monFilling = false; }
            return true;
        }

        void ShowOsdRows()
        {
            HoldDrawing(osdCard);
            try { ShowOsdRowsCore(); }
            finally { DrawNow(osdCard); }
        }

        void ShowOsdRowsCore()
        {
            ClearOsdRows();
            osdCtl.Clear(); osdValLbl.Clear();
            int pagesCount = Math.Max(1, (osdList.Count + OsdPerPage - 1) / OsdPerPage);
            if (osdPage >= pagesCount) osdPage = 0;
            osdMore.Visible = pagesCount > 1;
            osdMore.Text = "More (" + (osdPage + 1) + "/" + pagesCount + ")";
            var shown = osdList.Skip(osdPage * OsdPerPage).Take(OsdPerPage).ToList();
            var add = new List<Control>();
            for (int i = 0; i < shown.Count; i++)
            {
                var f = shown[i];
                int col = i / 12, row = i % 12;
                int x = 14 + col * 324, y = 42 + row * 34;
                var name = new Label { Text = f.Name, Font = Ui.Small, ForeColor = f.Maker ? Ui.Muted : Ui.Text, Location = new Point(x, y + 5), Size = new Size(124, 22), UseMnemonic = false, AutoEllipsis = true };
                add.Add(name);
                if (f.Action)
                {
                    var b = Ui.MakeButton(f.Code == 0x04 ? "Reset everything" : "Reset", new Rectangle(x + 128, y, 150, 30), false);
                    b.Font = Ui.Small;
                    b.Click += delegate { OsdAction(f); };
                    add.Add(b);
                }
                else if (f.Values != null)
                {
                    var combo = new FlatCombo { Location = new Point(x + 128, y), Width = 172, Font = Ui.Small };
                    var vals = new List<int>(f.Values);
                    if (!vals.Contains(f.Cur)) vals.Add(f.Cur);
                    combo.Tag = vals;
                    osdCtl[f.Code] = combo;
                    foreach (int v in vals) combo.Items.Add(f.ValueName(v));
                    combo.SelectedIndex = vals.IndexOf(f.Cur);
                    combo.SelectedIndexChanged += delegate
                    {
                        if (combo.SelectedIndex < 0) return;
                        int v = vals[combo.SelectedIndex];
                        if (v == f.Cur) return;
                        if (f.Risky) OsdAskInput(f, v, combo, vals);
                        else { f.Cur = v; OsdQueue(f.Code, v, true); }
                    };
                    add.Add(combo);
                }
                else
                {
                    var val = new Label { Text = f.Cur.ToString(), Font = Ui.Small, Location = new Point(x + 258, y + 5), Size = new Size(44, 22), TextAlign = ContentAlignment.TopRight };
                    var s = new FlatSlider { Bounds = new Rectangle(x + 128, y + 2, 132, 26), Minimum = 0, Maximum = f.Max, SmallChange = 1, LargeChange = Math.Max(1, f.Max / 10), TickFrequency = Math.Max(1, f.Max / 4), Value = Math.Min(f.Cur, f.Max) };
                    s.ValueChanged += delegate { val.Text = s.Value.ToString(); f.Cur = s.Value; OsdQueue(f.Code, s.Value, false); };
                    osdCtl[f.Code] = s; osdValLbl[f.Code] = val;
                    add.Add(s); add.Add(val);
                }
            }
            if (osdList.Count == 0 && osdNote.Text.StartsWith("Not available"))
            {
                add.Add(new Label
                {
                    Text = "Your monitor didn't answer. Most monitors have a DDC/CI setting in their own menu (often under System or Setup): turn it on, then press Read again.",
                    Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 44), Size = new Size(620, 44), UseMnemonic = false
                });
            }
            foreach (var c in add) { osdRows.Add(c); osdCard.Controls.Add(c); }
            if (osdAsk != null) osdAsk.BringToFront();
        }

        // Switching input shows the other device: the way back is the monitor's own buttons.
        void OsdAskInput(Ddc.Feature f, int v, FlatCombo combo, List<int> vals)
        {
            int old = f.Cur;
            monFilling = true;
            try { combo.SelectedIndex = vals.IndexOf(old); } finally { monFilling = false; }
            ShowConfirmBox("Switch to " + f.ValueName(v) + "?",
                "The monitor will show what's plugged into " + f.ValueName(v) + " instead of this PC. To come back, use the monitor's own buttons.",
                "Switch", () => { f.Cur = v; OsdQueue(f.Code, v, true); ShowOsdRows(); });
        }

        void OsdAction(Ddc.Feature f)
        {
            bool all = f.Code == 0x04;
            if (f.Code == 0x05)
            {
                ShowConfirmBox("Put brightness and contrast back to how the monitor came?", "", "Reset", () => { OsdQueue(f.Code, 1, true); osdResetAfter = true; });
                return;
            }
            ShowConfirmBox(all ? "Factory reset the monitor?" : "Reset the monitor's colors?",
                all ? "Every setting in the monitor's own menu goes back to how it came from the factory." : "The monitor's color settings go back to how they came from the factory.",
                "Reset", () => { OsdQueue(f.Code, 1, true); osdResetAfter = true; });
        }
        bool osdResetAfter, osdFresh, osdBestBatch;
        string osdKey;

        // Name settings: the user changes one setting with the monitor's own buttons; the row that changed is found
        // by reading every value again and again, and a monitor-only one can then be given its real name.
        void StartOsdLearn()
        {
            var m = MonPicked();
            if (m == null || osdList.Count == 0) { SetStatus("Read the monitor's menu first."); return; }
            int gen = ++osdLearnGen;
            osdLearning = true;
            osdLearnBtn.Text = "Stop";
            osdNote.Text = "Now change one setting with your monitor's own buttons...";
            var bounds = m.Screen.Bounds;
            var fs = osdList.Where(x => !x.Action).ToList();
            var start = fs.ToDictionary(x => x.Code, x => x.Cur);
            ThreadPool.QueueUserWorkItem(delegate
            {
              try
              {
                var sw = Stopwatch.StartNew();
                // the monitor's own idea of "now" first, so values that read differently from the list don't count
                var baseVals = Ddc.ReadValues(bounds, fs);
                // some monitors report live readings (not settings) that change by themselves: leave those out
                Thread.Sleep(800);
                var again = Ddc.ReadValues(bounds, fs);
                var live = new HashSet<byte>(again.Where(kv => baseVals.ContainsKey(kv.Key) && baseVals[kv.Key] != kv.Value).Select(kv => kv.Key));
                fs = fs.Where(x => !live.Contains(x.Code)).ToList();
                while (gen == osdLearnGen && sw.Elapsed.TotalSeconds < 120)
                {
                    Thread.Sleep(300);
                    var now = Ddc.ReadValues(bounds, fs);
                    foreach (var kv in now)
                    {
                        int was;
                        if (!baseVals.TryGetValue(kv.Key, out was)) { baseVals[kv.Key] = kv.Value; continue; }
                        if (was == kv.Value) continue;
                        byte code = kv.Key; int v = kv.Value;
                        try { BeginInvoke((Action)(() => { if (gen == osdLearnGen) OsdLearnFound(code, was, v); })); } catch { }
                        return;
                    }
                }
                try { BeginInvoke((Action)(() => { if (gen == osdLearnGen) StopOsdLearn("Nothing changed in 2 minutes. Press Name settings to try again."); })); } catch { }
              }
              catch
              {
                  // the monitor stopped answering (turned off or unplugged)
                  try { BeginInvoke((Action)(() => { if (gen == osdLearnGen) StopOsdLearn("The monitor stopped answering. Press Name settings to try again."); })); } catch { }
              }
            });
        }

        void StopOsdLearn(string why)
        {
            osdLearnGen++;
            osdLearning = false;
            if (osdLearnBtn != null) osdLearnBtn.Text = "Name settings";
            if (why != null) osdNote.Text = why;
        }

        void OsdLearnFound(byte code, int was, int now)
        {
            StopOsdLearn(null);
            var f = osdList.FirstOrDefault(x => x.Code == code);
            if (f == null) return;
            f.Cur = now;
            ShowOsdRows();
            string change = f.Values != null ? f.ValueName(was) + " → " + f.ValueName(now) : was + " → " + now;
            if (!f.Maker)
            {
                osdNote.Text = "That was " + f.Name + " (" + change + "). Change another, or press Stop.";
                StartOsdLearn();
                return;
            }
            osdAskFeature = f;
            osdAskText.Text = "Monitor-only " + code.ToString("X2") + " changed (" + change + "). What is it called in your monitor's menu?";
            osdAskBox.Text = f.Name.StartsWith("Monitor-only") ? "" : f.Name;
            osdAsk.Visible = true;
            osdAsk.BringToFront();
            osdAskBox.Focus();
            osdNote.Text = "Type its name, then Save name.";
        }

        void OsdAskSave()
        {
            var f = osdAskFeature;
            osdAsk.Visible = false;
            if (f == null) return;
            string name = osdAskBox.Text.Trim();
            Ddc.SaveName(osdKey, f.Code, name);
            f.Name = name.Length > 0 ? name : "Monitor-only " + f.Code.ToString("X2");
            ShowOsdRows();
            SetStatus(name.Length > 0 ? "Saved: " + f.Code.ToString("X2") + " is " + name + " on this monitor." : "Name removed.");
            StartOsdLearn();   // ready for the next one
        }

        void ScheduleMonitorSave(Rectangle bounds)
        {
            monSaveBounds = bounds;
            if (monSaveTimer == null)
            {
                monSaveTimer = new System.Windows.Forms.Timer { Interval = 2000 };
                monSaveTimer.Tick += delegate
                {
                    monSaveTimer.Stop();
                    var b = monSaveBounds;
                    RunInBackground(() => { try { Ddc.Save(b); } catch { } }, () => { });
                };
            }
            monSaveTimer.Stop();
            monSaveTimer.Start();
        }

        void SetOsdUndo(List<KeyValuePair<byte, int>> undo)
        {
            osdUndo = undo;
            if (osdBest != null) osdBest.Text = undo != null ? "Undo best" : "Best settings";
        }

        // Best settings, everything at once: brightness, contrast and colors back to the monitor's factory values
        // (what its maker tuned the panel for), then 6500 K white and neutral sharpness, saturation, hue and black
        // levels, then the sharpest resolution and fastest refresh rate. Input, language, volume, picture mode and
        // the monitor-only settings stay as they are: there's no one best for those. Undo puts every value back.
        static readonly byte[] BestCodes = { 0x10, 0x12, 0x87, 0x8A, 0x90, 0x6B, 0x72, 0x14, 0x16, 0x18, 0x1A, 0x6C, 0x6E, 0x70, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x9B, 0x9C, 0x9D, 0x9E, 0x9F, 0xA0 };
        static readonly byte[] BestMiddle = { 0x87, 0x8A, 0x90, 0x6C, 0x6E, 0x70, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x9B, 0x9C, 0x9D, 0x9E, 0x9F, 0xA0 };

        // The plan from the most-viewed monitor settings videos on YouTube ("7 Settings I Change on Every Monitor",
        // optimum, 2.4M views; "The Best Settings for Your Monitor", techless, 1.6M): factory reset, contrast and
        // sharpening left at factory, 6500 K, gamma 2.2, brightness about 30 for a normally lit room, fastest refresh.
        static List<KeyValuePair<byte, int>> ProPlan(List<Ddc.Feature> list, out bool reset05, out bool reset08, out List<KeyValuePair<byte, int>> undo)
        {
            Func<byte, Ddc.Feature> get = c => list.FirstOrDefault(x => x.Code == c && !x.Action && x.Cur >= 0);
            reset05 = list.Any(x => x.Code == 0x05); reset08 = list.Any(x => x.Code == 0x08);
            var temp = get(0x14);
            bool d65 = temp != null && temp.Values != null && temp.Values.Contains(5);
            var targets = new List<KeyValuePair<byte, int>>();
            if (d65) targets.Add(new KeyValuePair<byte, int>(0x14, 5));
            else
                foreach (byte c in new byte[] { 0x16, 0x18, 0x1A }) { var f = get(c); if (f != null && f.Values == null) targets.Add(new KeyValuePair<byte, int>(c, f.Max)); }
            foreach (byte c in BestMiddle) { var f = get(c); if (f != null && f.Values == null && f.Max >= 2) targets.Add(new KeyValuePair<byte, int>(c, (f.Max + 1) / 2)); }
            var bri = get(0x10);
            if (bri != null && bri.Values == null) targets.Add(new KeyValuePair<byte, int>(0x10, (bri.Max * 30 + 50) / 100));
            // the color temperature goes back first, so a custom white's own gains apply again
            // with a 6500 K preset the gains aren't touched, and sending them back would switch some monitors to User mode
            undo = BestCodes.Where(c => !(d65 && (c == 0x16 || c == 0x18 || c == 0x1A))).Select(c => get(c)).Where(f => f != null && (f.Values == null || f.Code == 0x14))
                .Select(f => new KeyValuePair<byte, int>(f.Code, f.Cur)).OrderBy(u => u.Key == 0x14 ? 0 : 1).ToList();
            return targets;
        }
        static bool ApplyProPlan(Rectangle bounds, List<Ddc.Feature> list, out List<KeyValuePair<byte, int>> undo)
        {
            bool r05, r08, ok = true;
            var targets = ProPlan(list, out r05, out r08, out undo);
            if (r05) ok &= Ddc.Set(bounds, 0x05, 1);
            if (r08) ok &= Ddc.Set(bounds, 0x08, 1);
            if (r05 || r08) Ddc.WaitReady(bounds, 400, 3000);   // until it answers again, not a fixed 4 seconds
            // Send every value at once, then read them all back together; a monitor still busy with a reset can
            // ignore some, so only those are sent again.
            var feats = targets.Select(t => new Ddc.Feature { Code = t.Key, Values = t.Key == 0x14 ? new List<int>() : null }).ToList();
            var pending = targets.ToList();
            for (int round = 0; round < 4 && pending.Count > 0; round++)
            {
                if (round > 0) Thread.Sleep(350);
                Ddc.SetMany(bounds, pending);
                Thread.Sleep(150);
                Dictionary<byte, int> got;
                try { got = Ddc.ReadValues(bounds, feats.Where(f => pending.Any(p => p.Key == f.Code)).ToList()); } catch { got = new Dictionary<byte, int>(); }
                // a monitor that doesn't read back counts as taken (it got the value; it just can't say)
                pending = pending.Where(p => { int v; return got.TryGetValue(p.Key, out v) && v != p.Value; }).ToList();
            }
            ok &= pending.Count == 0;
            try { Ddc.Save(bounds); } catch { }
            return ok;
        }

        List<KeyValuePair<Rectangle, List<KeyValuePair<byte, int>>>> osdUndoAll;   // every monitor's values before Best

        // Best settings: the pro plan on every monitor that answers over DDC/CI, then the sharpest resolution and
        // fastest refresh rate on every display. Undo puts every monitor back.
        void OsdBestSettings()
        {
            var m = MonPicked();
            ShowMonitorInfo();
            var mons = monList.Where(x => x != null && x.Screen != null).ToList();
            if (mons.Count == 0) { UseBestDisplaySettings(""); return; }
            var disp = BestDisplayPlan();
            string what = "Top YouTube settings on " + (mons.Count == 1 ? "your monitor" : "all " + mons.Count + " monitors") + ": brightness 30, factory contrast & colors, 6500 K, neutral sharpness & color, " + (disp.Count > 0 ? PlanText(disp) : "fastest refresh (already)") + ". Undo puts yours back.";
            var picked = m != null && osdList.Count > 0 ? m.Screen.Bounds : Rectangle.Empty;
            var pickedList = osdList.ToList();
            ShowConfirmBox(what, "", "Use them", () =>
            {
                osdNote.Text = "Setting the best settings...";
                osdBusy = true;
                int done = 0, failed = 0;
                var undoAll = new List<KeyValuePair<Rectangle, List<KeyValuePair<byte, int>>>>();
                var jobs = mons.Select(x => new { B = x.Screen.Bounds, Key = x.Monitor ?? x.Device }).ToList();
                RunInBackground(() =>
                {
                    // every monitor at the same time (each has its own wire), not one after another
                    var threads = jobs.Select(j => new Thread(() =>
                    {
                        try
                        {
                            List<Ddc.Feature> list;
                            if (j.B == picked && pickedList.Count > 0) list = pickedList;
                            else { list = CachedOsd(j.Key); if (list == null) { string model; list = Ddc.ReadMenu(j.B, j.Key, false, out model); } }
                            if (list == null || list.Count == 0) { lock (undoAll) failed++; return; }
                            List<KeyValuePair<byte, int>> undo;
                            bool okOne = ApplyProPlan(j.B, list, out undo);
                            lock (undoAll)
                            {
                                if (!okOne) failed++;
                                undoAll.Add(new KeyValuePair<Rectangle, List<KeyValuePair<byte, int>>>(j.B, undo));
                                done++;
                            }
                        }
                        catch { lock (undoAll) failed++; }
                    }) { IsBackground = true }).ToList();
                    foreach (var t in threads) t.Start();
                    foreach (var t in threads) t.Join();
                }, () =>
                {
                    osdBusy = false;
                    osdUndoAll = undoAll.Count > 0 ? undoAll : null;
                    SetOsdUndo(osdUndoAll != null ? new List<KeyValuePair<byte, int>>() : null);
                    if (curPage == PageMonOsd) ReadOsd(true);
                    UseBestDisplaySettings(done == 0 ? "No monitor answered over DDC/CI, so their own settings weren't changed. "
                        : (done == 1 ? "Monitor" : done + " monitors") + " set to the top YouTube settings" + (failed > 0 ? " (one didn't take every setting)" : "") + ". ");
                });
            });
        }
        void OsdUndoBest()
        {
            var all = osdUndoAll;
            osdUndoAll = null;
            SetOsdUndo(null);
            if (all == null || all.Count == 0) return;
            osdBusy = true;
            osdNote.Text = "Putting your settings back...";
            RunInBackground(() =>
            {
                foreach (var mon in all)
                {
                    try
                    {
                        // the color temperature first (it can reset the color gains), then everything else in one go
                        var first = mon.Value.Where(u => u.Key == 0x14).ToList();
                        if (first.Count > 0) { Ddc.SetMany(mon.Key, first); Thread.Sleep(250); }
                        Ddc.SetMany(mon.Key, mon.Value.Where(u => u.Key != 0x14).ToList());
                        Ddc.Save(mon.Key);
                    }
                    catch { }
                }
            }, () =>
            {
                osdBusy = false;
                if (curPage == PageMonOsd) ReadOsd(true);
                SetStatus("Put " + (all.Count == 1 ? "the monitor's" : "every monitor's") + " settings back.");
            });
        }
        void OsdQueue(byte code, int value, bool now)
        {

            if (monFilling) return;
            osdPending[code] = value;
            if (osdTimer == null)
            {
                osdTimer = new System.Windows.Forms.Timer { Interval = 120 };
                osdTimer.Tick += delegate { SendOsd(); };
            }
            osdTimer.Stop();
            if (now) SendOsd(); else osdTimer.Start();
        }

        void SendOsd()
        {
            if (osdBusy) { osdTimer.Start(); return; }
            osdTimer.Stop();
            var m = MonPicked();
            if (m == null || osdPending.Count == 0) return;
            var work = osdPending.ToList();
            osdPending.Clear();
            var bounds = m.Screen.Bounds;
            osdBusy = true;
            bool ok = true;
            var feats = osdList.GroupBy(x => x.Code).ToDictionary(g => g.Key, g => g.First());
            string msg = null;
            bool reread = false;
            RunInBackground(() =>
            {
                foreach (var kv in work)
                {
                    Ddc.Feature ft;
                    feats.TryGetValue(kv.Key, out ft);
                    string nm = ft != null ? ft.Name : "The setting";
                    bool list = ft != null && ft.Values != null;
                    if (ft != null && ft.Action) { try { ok &= Ddc.Set(bounds, kv.Key, kv.Value); } catch { ok = false; } continue; }
                    int got, before = -1;
                    if (ft != null)
                        try { int b; var bv = Ddc.ReadValues(bounds, new[] { ft }); if (bv.TryGetValue(ft.Code, out b)) before = list ? b & 0xFF : b; } catch { }
                    try { got = Ddc.SetAndCheck(bounds, kv.Key, kv.Value, list); } catch { got = -2; }

                    string want = list ? ft.ValueName(kv.Value) : kv.Value.ToString();
                    if (got == -2) { ok = false; msg = "The monitor didn't answer when changing " + nm + ". Is DDC/CI on in its menu?"; }
                    else if (got == -1 || got == kv.Value) msg = nm + " set to " + want + " on the monitor.";
                    else if (before >= 0 && got != before)
                    {
                        // it changed, just not to the exact value: the monitor moves in steps or picked its nearest preset
                        msg = nm + " set to " + (list ? ft.ValueName(got) : got.ToString()) + " (the monitor's nearest " + (list ? "choice" : "step") + ").";
                        if (ft != null) ft.Cur = got;
                        reread = true;
                    }
                    else
                    {
                        ok = false;
                        msg = "The monitor ignored " + nm + " (it stayed at " + (list ? ft.ValueName(got) : got.ToString()) + "). It may be locked in this picture mode or by another setting.";
                        if (ft != null) ft.Cur = got;
                        reread = true;
                    }
                    if (list) reread = true;
                }
            }, () =>
            {
                osdBusy = false;
                if (osdBestBatch) { osdBestBatch = false; if (!ok) SetStatus(msg ?? "The monitor didn't take every change."); }   // Best settings says what it did itself
                else if (msg != null) SetStatus(msg); else if (!ok) SetStatus("The monitor didn't take the change.");
                if (!osdResetAfter) ScheduleMonitorSave(bounds);
                if (osdPending.Count > 0) osdTimer.Start();
                else if (reread && !osdResetAfter && curPage == PageMonOsd) ReadOsd(true);   // a mode change can change other settings too
                if (osdResetAfter)
                {
                    osdResetAfter = false;
                    SetStatus(ok ? "The monitor was reset." : "The monitor didn't take the reset.");
                    var t = new System.Windows.Forms.Timer { Interval = 1500 };
                    t.Tick += delegate { t.Stop(); t.Dispose(); if (curPage == PageMonOsd) ReadOsd(); };
                    t.Start();
                }
            });
        }

        void RunScreenTest(int which)
        {
            ShowMonitorInfo();
            var m = MonPicked();
            var scr = m != null ? m.Screen : Screen.FromControl(this);

            var names = new List<string>();
            var steps = new List<Action<Graphics, Rectangle>>();
            Action<string, Action<Graphics, Rectangle>> add = (n, s) => { names.Add(n); steps.Add(s); };
            if (which == 0 || which == 5)
            {
                add("Black", ScreenTest.Solid(Color.Black)); add("White", ScreenTest.Solid(Color.White));
                add("Red", ScreenTest.Solid(Color.FromArgb(255, 0, 0))); add("Green", ScreenTest.Solid(Color.FromArgb(0, 255, 0)));
                add("Blue", ScreenTest.Solid(Color.FromArgb(0, 0, 255))); add("Cyan", ScreenTest.Solid(Color.FromArgb(0, 255, 255)));
                add("Magenta", ScreenTest.Solid(Color.FromArgb(255, 0, 255))); add("Yellow", ScreenTest.Solid(Color.FromArgb(255, 255, 0)));
            }
            if (which == 1 || which == 5)
            {
                add("Black (backlight glow)", ScreenTest.Solid(Color.Black));
                add("Dark gray 10%", ScreenTest.Solid(Color.FromArgb(26, 26, 26)));
                add("Gray 25%", ScreenTest.Solid(Color.FromArgb(64, 64, 64)));
                add("Gray 50%", ScreenTest.Solid(Color.FromArgb(128, 128, 128)));
            }
            if (which == 2 || which == 5)
            {
                add("Gray gradient", ScreenTest.Gradient(Color.White)); add("Red gradient", ScreenTest.Gradient(Color.FromArgb(255, 0, 0)));
                add("Green gradient", ScreenTest.Gradient(Color.FromArgb(0, 255, 0))); add("Blue gradient", ScreenTest.Gradient(Color.FromArgb(0, 0, 255)));
            }
            if (which == 3 || which == 5) { add("Black level", ScreenTest.Levels(true)); add("White level", ScreenTest.Levels(false)); }
            if (which == 4 || which == 5) add("Sharpness", ScreenTest.Sharpness());

            var f = new ScreenTest(scr.Bounds, names.ToArray(), steps.ToArray());
            f.Show(this);
            f.Activate();
        }

        // ---------------- Nintendo Switch controllers
        SwitchPad swLive;
        Label swLabel;
        Button[] swLedBtns;
        Button swHomeBtn;

        void SwConnect()
        {
            if (devs == null || !devs.PadSwitch) { SwDisconnect(); return; }
            if (swLive != null && swLive.Path == devs.PadHidPath && swLive.Alive) return;
            SwDisconnect();
            SwitchPad pad;
            try { pad = SwitchPad.Open(); } catch { pad = null; }
            if (pad == null) return;
            int leds = Store.SwLeds;
            if (leds > 0) pad.PlayerLights = (leds - 1) & 0x0F;
            pad.HomeLight = Store.SwHome == 1;
            swLive = pad;
            RunInBackground(() => { try { pad.Start(); } catch { } }, () => RefreshSwitchLights());
        }

        void SwDisconnect()
        {
            if (swLive == null) return;
            var pad = swLive;
            swLive = null;
            try { pad.Dispose(); } catch { }
            RefreshSwitchLights();
        }

        void RefreshSwitchLights()
        {
            if (swLabel == null) return;
            bool on = swLive != null;
            swLabel.Visible = swHomeBtn.Visible = on;
            for (int i = 0; i < 4; i++)
            {
                var b = swLedBtns[i];
                b.Visible = on;
                if (!on) continue;
                bool lit = (swLive.PlayerLights & (1 << i)) != 0;
                b.BackColor = lit ? Ui.Accent : Ui.ButtonBg;
                b.ForeColor = lit ? Color.White : Ui.ButtonText;
                b.FlatAppearance.BorderColor = lit ? Ui.Accent : Ui.ButtonBorder;
            }
            if (!on) return;
            swHomeBtn.Visible = swLive.Name != "Joy-Con (L)";
            swHomeBtn.BackColor = swLive.HomeLight ? Ui.Accent : Ui.ButtonBg;
            swHomeBtn.ForeColor = swLive.HomeLight ? Color.White : Ui.ButtonText;
            swHomeBtn.FlatAppearance.BorderColor = swLive.HomeLight ? Ui.Accent : Ui.ButtonBorder;
        }

        // bit 1..8 = player light, 0 = Home light
        void SwToggle(int bit)
        {
            var pad = swLive;
            if (pad == null) { SetStatus("Connect your Switch controller first."); return; }
            if (bit == 0) pad.HomeLight = !pad.HomeLight;
            else pad.PlayerLights ^= bit;
            Store.SwLeds = pad.PlayerLights + 1;
            Store.SwHome = pad.HomeLight ? 1 : 0;
            RefreshSwitchLights();
            bool ok = false;
            RunInBackground(() => { try { ok = pad.SetLights(); } catch { } }, () =>
                SetStatus(ok ? "Controller lights changed. GearDeck puts them back each time the controller connects." : "The controller didn't answer. Close Steam if it's open, then try again."));
        }

        void PsDisconnect()
        {
            if (psLive == null) return;
            try { psLive.Dispose(); } catch { }
            psLive = null;
        }

        void RefreshPsPage()
        {
            if (psInfo == null) return;
            if (psLive == null) { psInfo.Text = "No PlayStation controller found. Plug it in with a USB cable."; return; }
            psInfo.Text = psLive.Name + (psLive.Usb ? "  ·  USB" : "  ·  Bluetooth (plug in the cable to change settings)") + (psFirmware != null ? "  ·  " + psFirmware : "") +
                          (psLive.Battery >= 0 ? "  ·  battery " + psLive.Battery + "%" + (psLive.Charging ? " charging" : "") : "");
            bool ds = psLive.IsDualSense;
            foreach (var arr in new[] { psLedBtns, psMicBtns, psTrigBtns }) foreach (var b in arr) b.Visible = ds;
            psLedLabel.Visible = psMicLabel.Visible = psTrigLabel.Visible = ds;
            MarkButtons(psLedBtns, psLive.PlayerLeds);
            MarkButtons(psMicBtns, psLive.MicLed);
            MarkButtons(psTrigBtns, psLive.Trigger);
            if (psLive.LightSet) psWheel.SetColor(psLive.Light.GetBrightness() < 0.02f ? Color.FromArgb(0, 0, 255) : psLive.Light);
            psBar.Invalidate();
        }

        void psLive_Set(int what, int value)
        {
            if (psLive == null) { SetStatus("Plug in your PlayStation controller with a USB cable."); return; }
            if (what == 1) { psLive.PlayerLeds = value; Store.PsLeds = value + 1; }
            if (what == 2) { psLive.MicLed = value; Store.PsMic = value + 1; }
            if (what == 3) { psLive.Trigger = value; Store.PsTrigger = value + 1; }
            bool ok = false;
            try { ok = psLive.Send(); } catch { }
            RefreshPsPage();
            SetStatus(ok ? (what == 3 ? "Trigger resistance set to " + PsTrigNames[value] + ". Press the triggers to feel it." : "Controller lights changed and saved.")
                         : "The controller didn't take the change. Plug it in with a USB cable.");
        }

        void PsPreviewLight()
        {
            var c = psWheel.Value;
            psLightText.ForeColor = Ui.Readable(c);
            psLightText.Text = "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2") + "  ·  let go to set it";
            if (psLive != null) { psLive.Light = c; psLive.LightSet = true; try { psLive.Send(); } catch { } }
        }

        void PsSaveLight() { PsSetLight(psWheel.Value, false); }

        void PsSetLight(Color c, bool silentText)
        {
            Store.PsLight = (c.ToArgb() & 0xFFFFFF) | 0x1000000;
            if (psLive == null) { SetStatus("Plug in your PlayStation controller with a USB cable."); return; }
            psLive.Light = c; psLive.LightSet = true;
            bool ok = false;
            try { ok = psLive.Send(); } catch { }
            if (!silentText) { psLightText.ForeColor = Ui.Readable(c); psLightText.Text = "Light bar: #" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }
            SetStatus(ok ? "Light bar color set and saved." : "The controller didn't take the change. Plug it in with a USB cable.");
        }

        // ---------------- Controller pages (GameSir and other Xbox-style controllers)

        PadView padView;
        Label padInfo, padReadout, batteryInfo, vibInfo;
        System.Windows.Forms.Timer padTimer, rumbleStop;
        int padSlot = -1;
        string batteryText = "";
        DateTime batteryChecked = DateTime.MinValue;
        SliderRow rumbleLeft, rumbleRight;

        void BuildControllerPage(Panel p)
        {
            AddTitle(p, "Controller");
            p.Controls.Add(new Label
            {
                Text = "Move the sticks and press buttons. The button names change to match an Xbox-style or PlayStation controller.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 22)
            });
            padInfo = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(0, 62), Size = new Size(650, 26), UseMnemonic = false };
            p.Controls.Add(padInfo);
            padView = new PadView { Bounds = new Rectangle(0, 96, 642, 270) };
            p.Controls.Add(padView);
            padReadout = new Label { Font = Ui.Small, ForeColor = Ui.Text, Location = new Point(0, 376), Size = new Size(650, 44), UseMnemonic = false };
            p.Controls.Add(padReadout);
            p.Controls.Add(new Label
            {
                Text = "Spin each stick around the edge to test its range. For drift, let go of both sticks and click Check stick drift.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 424), Size = new Size(650, 22)
            });
            var joy = Ui.MakeButton("Windows controller settings...", new Rectangle(0, 462, 290, 42), false);
            joy.Click += delegate { try { Process.Start("joy.cpl"); } catch { } };
            p.Controls.Add(joy);
            driftBtn = Ui.MakeButton("Check stick drift", new Rectangle(302, 462, 200, 42), true);
            var clearRange = Ui.MakeButton("Reset range", new Rectangle(514, 462, 128, 42), false);
            clearRange.Click += delegate { padView.ClearRange(); UpdateHealthTiles(); SetStatus("Range test cleared. Spin each stick slowly around the edge."); };
            p.Controls.Add(clearRange);
            driftBtn.Click += delegate { StartDriftCheck(); };
            p.Controls.Add(driftBtn);
            driftResult = new Label { Font = Ui.Small, ForeColor = Ui.Text, Location = new Point(0, 512), Size = new Size(650, 66), UseMnemonic = false, Visible = false };
            p.Controls.Add(driftResult);
            healthTiles = new StatTiles
            {
                Bounds = new Rectangle(0, 514, 642, 62),
                Labels = new[] { "Drift (L / R)", "Noise", "Deadzone", "Roundness off", "Reach", "Last check" }
            };
            p.Controls.Add(healthTiles);
            padTimer = new System.Windows.Forms.Timer { Interval = 30 };
            padTimer.Tick += delegate { PollPad(); };
        }

        // Stick drift check: three seconds with hands off, then the furthest each stick moved by itself.
        Button driftBtn;
        Label driftResult;
        bool driftOn;
        DateTime driftUntil;
        double driftL, driftR;
        StatTiles healthTiles;
        double[] noiseLo = new double[4], noiseHi = new double[4];   // LX, LY, RX, RY during the rest check
        double lastNoiseL = -1, lastNoiseR = -1, lastDriftL = -1, lastDriftR = -1;
        int healthTick;

        static string Pct(double v) { return v < 0 ? "—" : (v * 100 < 10 ? (v * 100).ToString("0.0") : Math.Round(v * 100).ToString()) + "%"; }

        // Stick health tiles, like a lab report: drift, noise, a deadzone to hide it, and the range test.
        void UpdateHealthTiles()
        {
            if (healthTiles == null) return;
            double cl, el, cr, er;
            padView.RangeResult(0, out cl, out el);
            padView.RangeResult(1, out cr, out er);
            var v = new string[6];
            var c = new Color[6];
            v[0] = lastDriftL < 0 ? "—" : Pct(lastDriftL) + " / " + Pct(lastDriftR);
            if (lastDriftL >= 0) c[0] = Math.Max(lastDriftL, lastDriftR) >= 0.10 ? Ui.Danger : Math.Max(lastDriftL, lastDriftR) >= 0.06 ? Color.FromArgb(234, 179, 8) : Ui.Green;
            v[1] = lastNoiseL < 0 ? "—" : Pct(lastNoiseL) + " / " + Pct(lastNoiseR);
            if (lastDriftL >= 0)
            {
                double need = Math.Max(lastDriftL + lastNoiseL / 2, lastDriftR + lastNoiseR / 2);
                v[2] = Math.Max(2, (int)Math.Ceiling(need * 100) + 2) + "%";
            }
            v[3] = (cl >= 0.98 ? Pct(el) : "—") + " / " + (cr >= 0.98 ? Pct(er) : "—");
            double rl = padView.AvgReach(0), rr = padView.AvgReach(1);
            v[4] = (rl > 0 ? Pct(Math.Min(1.5, rl)) : "—") + " / " + (rr > 0 ? Pct(Math.Min(1.5, rr)) : "—");
            var hist = Store.DriftHistory(devs != null ? devs.Controller : null);
            var prev = hist.Skip(lastDriftL >= 0 ? 1 : 0).FirstOrDefault();
            v[5] = prev == null ? "None yet" : prev.Item1.ToString("MMM d") + "  " + Pct(Math.Max(prev.Item2, prev.Item3));
            bool same = healthTiles.Values.Length == 6 && healthTiles.Values.SequenceEqual(v);
            healthTiles.Values = v; healthTiles.ValueColors = c;
            if (!same) healthTiles.Invalidate();
        }

        void StartDriftCheck()
        {
            driftOn = true;
            driftL = driftR = 0;
            for (int i = 0; i < 4; i++) { noiseLo[i] = 2; noiseHi[i] = -2; }
            SetStatus("Let go of both sticks and don't touch the controller... checking for 3 seconds.");
            driftUntil = DateTime.Now.AddSeconds(3);
            driftBtn.Enabled = false;
            driftResult.ForeColor = Ui.Text;
            driftResult.Text = "Let go of both sticks and don't touch the controller... checking for 3 seconds.";
        }

        static string DriftVerdict(string name, double v)
        {
            int pct = (int)Math.Round(v * 100);
            if (v < 0.06) return name + ": " + pct + "% at rest. No drift.";
            if (v < 0.10) return name + ": " + pct + "% at rest. Fine; a game deadzone of 10% hides it.";
            if (v < 0.20) return name + ": " + pct + "% at rest. Slight drift: set the game's deadzone to about " + (pct + 3) + "%, or recalibrate (Calibrate tab).";
            return name + ": " + pct + "% at rest. This stick is drifting: recalibrate it (Calibrate tab). If that doesn't help, the stick may need repair.";
        }

        void FinishDriftCheck(string error)
        {
            driftOn = false;
            driftBtn.Enabled = true;
            if (error != null) { driftResult.ForeColor = Ui.Danger; driftResult.Text = error; SetStatus(error); return; }
            driftResult.ForeColor = driftL >= 0.10 || driftR >= 0.10 ? Ui.Danger : Ui.Green;
            driftResult.Text = DriftVerdict("Left stick", driftL) + "\n" + DriftVerdict("Right stick", driftR);
            lastDriftL = driftL; lastDriftR = driftR;
            lastNoiseL = Math.Max(0, Math.Max(noiseHi[0] - noiseLo[0], noiseHi[1] - noiseLo[1]));
            lastNoiseR = Math.Max(0, Math.Max(noiseHi[2] - noiseLo[2], noiseHi[3] - noiseLo[3]));
            Store.AddDrift(devs != null ? devs.Controller : null, driftL, driftR);
            UpdateHealthTiles();
            SetStatus(DriftVerdict("Left stick", driftL) + "  " + DriftVerdict("Right stick", driftR));
        }

        void BuildVibrationPage(Panel p)
        {
            AddTitle(p, "Vibration");
            p.Controls.Add(new Label
            {
                Text = "Test the rumble motors. The left motor is the strong one, the right one is gentle.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 22)
            });
            rumbleLeft = new SliderRow("Left motor (strong)", "Off", "Full", 0, 100, v => v + "%") { Location = new Point(0, 70) };
            rumbleRight = new SliderRow("Right motor (gentle)", "Off", "Full", 0, 100, v => v + "%") { Location = new Point(0, 166) };
            rumbleLeft.Bar.TickFrequency = 10; rumbleRight.Bar.TickFrequency = 10;
            rumbleLeft.Value = 60; rumbleRight.Value = 40;
            p.Controls.Add(rumbleLeft); p.Controls.Add(rumbleRight);

            var buzz = Ui.MakeButton("Buzz for 1 second", new Rectangle(0, 274, 210, 44), true);
            buzz.Click += delegate { Buzz(rumbleLeft.Value, rumbleRight.Value); };
            var strong = Ui.MakeButton("Strong", new Rectangle(222, 274, 130, 44), false);
            strong.Click += delegate { Buzz(100, 100); };
            var gentle = Ui.MakeButton("Gentle", new Rectangle(364, 274, 130, 44), false);
            gentle.Click += delegate { Buzz(0, 45); };
            var stop = Ui.MakeButton("Stop", new Rectangle(506, 274, 136, 44), false);
            stop.Click += delegate { Rumble(0, 0); };
            p.Controls.Add(buzz); p.Controls.Add(strong); p.Controls.Add(gentle); p.Controls.Add(stop);

            batteryInfo = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(0, 342), Size = new Size(650, 26), UseMnemonic = false };
            p.Controls.Add(batteryInfo);
            vibInfo = new Label
            {
                Text = "This is a quick motor test. The vibration strength games use is on the Settings tab.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 376), Size = new Size(650, 44)
            };
            p.Controls.Add(vibInfo);
            swLabel = new Label { Text = "Switch controller lights", Font = Ui.Bold, ForeColor = Ui.Text, Location = new Point(0, 432), Size = new Size(650, 26), Visible = false };
            p.Controls.Add(swLabel);
            swLedBtns = new Button[4];
            for (int i = 0; i < 4; i++)
            {
                int bit = 1 << i;
                var b = Ui.MakeButton("Player " + (i + 1), new Rectangle(i * 112, 464, 104, 40), false);
                b.Visible = false;
                b.Click += delegate { SwToggle(bit); };
                swLedBtns[i] = b;
                p.Controls.Add(b);
            }
            swHomeBtn = Ui.MakeButton("Home light", new Rectangle(460, 464, 182, 40), false);
            swHomeBtn.Visible = false;
            swHomeBtn.Click += delegate { SwToggle(0); };
            p.Controls.Add(swHomeBtn);
            rumbleStop = new System.Windows.Forms.Timer { Interval = 1000 };
            rumbleStop.Tick += delegate { rumbleStop.Stop(); Rumble(0, 0); };
        }

        void Rumble(int left, int right)
        {
            if (padSlot < 0 && psLive != null) { try { psLive.Rumble(left, right); } catch { } return; }
            if (padSlot < 0 && swLive != null) { var sw = swLive; RunInBackground(() => { try { sw.Rumble(left, right); } catch { } }, delegate { }); return; }
            if (padSlot < 0) { SetStatus("No controller found. Plug in your controller or turn it on."); return; }
            var v = new Pad.Vibration { Left = (ushort)(left * 65535 / 100), Right = (ushort)(right * 65535 / 100) };
            try { Pad.SetState(padSlot, ref v); } catch { }
        }

        void Buzz(int left, int right)
        {
            Rumble(left, right);
            rumbleStop.Stop();
            rumbleStop.Start();
        }

        void StartPad()
        {
            if (padTimer.Enabled) return;
            padSlot = -1;
            batteryChecked = DateTime.MinValue;
            padTimer.Start();
            PollPad();
        }

        void StopPad()
        {
            if (!padTimer.Enabled) return;
            padTimer.Stop();
            rumbleStop.Stop();
            Rumble(0, 0);
        }

        static string Stick(short x, short y)
        {
            return "x " + (x / 32767.0).ToString("0.00") + "  y " + (y / 32767.0).ToString("0.00");
        }

        void PollPad()
        {
            Pad.State s = new Pad.State();
            bool ok = false;
            try
            {
                if (padSlot >= 0 && Pad.GetState(padSlot, out s) == 0) ok = true;
                else
                {
                    padSlot = -1;
                    for (int i = 0; i < 4 && !ok; i++)
                        if (Pad.GetState(i, out s) == 0) { padSlot = i; ok = true; batteryChecked = DateTime.MinValue; }
                }
            }
            catch { ok = false; padSlot = -1; }
            bool sony = false;
            if (!ok && psLive != null && psLive.Alive && (DateTime.Now - psLive.LastInput).TotalSeconds < 2)
            {
                s = psLive.State;
                ok = sony = true;
            }
            bool nin = false;
            if (!ok && swLive != null && swLive.Alive && (DateTime.Now - swLive.LastInput).TotalSeconds < 2)
            {
                s = swLive.State;
                ok = nin = true;
            }

            // A PlayStation pad read directly, or one that is the only controller (for example through Steam or DS4Windows)
            bool psLabels = sony || (ok && devs != null && devs.PadSony && !devs.PadGameSir && !devs.PadTarantula);
            padView.Connected = ok;
            padView.Sony = psLabels;
            // The extra buttons are only known when GearDeck reads the PlayStation pad itself
            int extra = sony ? psLive.Extra : -1;
            padView.Extra = extra;
            padView.Edge = sony && psLive.Model == PsPad.Kind.Edge;
            padView.State = s;
            calView.Connected = ok;
            calView.Sony = psLabels;
            calView.Extra = extra;
            calView.Edge = padView.Edge;
            // Buttons tab: draw the controller that is plugged in
            int guess = !sony ? (psLabels ? RemapPad.DualSense : RemapPad.Xbox)
                : psLive.Model == PsPad.Kind.Edge ? RemapPad.Edge : psLive.Model == PsPad.Kind.DualShock4 ? RemapPad.DualShock4 : RemapPad.DualSense;
            string padName = devs != null ? devs.Controller : null;
            btnView.Style = RemapPad.StyleFor(padName, guess);
            foreach (var pic in new[] { btnView, btnPad }) { pic.Connected = ok; pic.State = s; pic.Extra = extra; pic.Caption = padName; }
            if (pages[PageBtns].Visible)
            {
                UpdatePadPictures(padName);
                if (btnView.Visible) btnView.Invalidate();
                if (btnEdgePanel.Visible && btnPad.Visible) btnPad.Invalidate();
            }
            calView.State = s;
            if (pages[PageCal].Visible) calView.Invalidate();
            if (pages[PageCt].Visible) padView.Invalidate();
            if (!ok)
            {
                padInfo.Text = devs != null && devs.PadOther ? devs.Controller + " is connected, but its buttons can't be read here. Plug it in with a USB cable." : "No controller found";
                padReadout.Text = "";
                batteryInfo.Text = "No controller found";
                if (driftOn) FinishDriftCheck("No controller found. Plug it in with a USB cable and try again.");
                return;
            }
            if (nin)
            {
                padInfo.Text = swLive.Name + " connected" + (swLive.Usb ? " by USB" : "") +
                               (swLive.Battery >= 0 ? "  ·  battery " + swLive.Battery + "%" + (swLive.Charging ? " (charging)" : "") : "");
                batteryInfo.Text = padInfo.Text;
            }
            else if (sony)
            {
                string bt = psLive.Battery >= 0 ? "  ·  battery " + psLive.Battery + "%" + (psLive.Charging ? " (charging)" : "") : "";
                padInfo.Text = psLive.Name + " connected" + (psLive.Usb ? " by USB" : "") + bt;
                batteryInfo.Text = padInfo.Text;
            }
            else if ((DateTime.Now - batteryChecked).TotalSeconds > 5)
            {
                batteryChecked = DateTime.Now;
                batteryText = "";
                try
                {
                    Pad.Battery b;
                    if (Pad.GetBattery(padSlot, 0, out b) == 0)
                    {
                        if (b.Type == 1) batteryText = "plugged in with a cable";
                        else if (b.Type == 2 || b.Type == 3) batteryText = "battery " + new[] { "empty", "low", "half", "full" }[Math.Min(3, (int)b.Level)];
                    }
                }
                catch { }
            }
            if (!sony && !nin)
            {
                string who = (Pad.GameSirPresent() ? "GameSir controller" : "Controller") + " " + (padSlot + 1) + " connected";
                padInfo.Text = who + (batteryText.Length > 0 ? "  ·  " + batteryText : "");
                batteryInfo.Text = padInfo.Text;
            }
            var p = s.Pad;
            var pressed = new List<string>();
            string[] names = psLabels
                ? new[] { "Up", "Down", "Left", "Right", "Options", "Create", "L3", "R3", "L1", "R1", "", "", "Cross", "Circle", "Square", "Triangle" }
                : nin ? new[] { "Up", "Down", "Left", "Right", "+", "−", "LS", "RS", "L", "R", "", "", "B", "A", "Y", "X" }
                : new[] { "Up", "Down", "Left", "Right", "Menu", "View", "LS", "RS", "LB", "RB", "", "", "A", "B", "X", "Y" };
            for (int i = 0; i < 16; i++) if ((p.Buttons & (1 << i)) != 0 && names[i].Length > 0) pressed.Add(names[i]);
            if (extra > 0)
            {
                string[] more = { "PS", "Touchpad", "Mute", "", "Fn L", "Fn R", "Back L", "Back R" };
                for (int i = 0; i < 8; i++) if ((extra & (1 << i)) != 0 && more[i].Length > 0) pressed.Add(more[i]);
            }
            double ld = Math.Sqrt((double)p.LX * p.LX + (double)p.LY * p.LY) / 32767, rd = Math.Sqrt((double)p.RX * p.RX + (double)p.RY * p.RY) / 32767;
            if (driftOn)
            {
                driftL = Math.Max(driftL, ld); driftR = Math.Max(driftR, rd);
                double[] ax = { p.LX / 32767.0, p.LY / 32767.0, p.RX / 32767.0, p.RY / 32767.0 };
                for (int i = 0; i < 4; i++) { noiseLo[i] = Math.Min(noiseLo[i], ax[i]); noiseHi[i] = Math.Max(noiseHi[i], ax[i]); }
                if (DateTime.Now >= driftUntil) FinishDriftCheck(null);
            }
            if (pages[PageCt].Visible && ++healthTick % 10 == 0) UpdateHealthTiles();
            padReadout.Text = "Left stick  " + Stick(p.LX, p.LY) + "   ·   Right stick  " + Stick(p.RX, p.RY) + "\n" +
                "Triggers  " + (psLabels ? "L2 " : nin ? "ZL " : "LT ") + (p.LT * 100 / 255) + (psLabels ? "%  R2 " : nin ? "%  ZR " : "%  RT ") + (p.RT * 100 / 255) + "%   ·   Pressed: " + (pressed.Count > 0 ? string.Join(" ", pressed.ToArray()) : "nothing") +
                (pressed.Count == 0 && p.LT == 0 && p.RT == 0 ? "   ·   Rest: " + ld.ToString("0.00") + " / " + rd.ToString("0.00") : "");
        }

        // ---------------- GravaStar keyboard pages: key response, travel test, lights

        static string KeyName(int code)
        {
            if (code >= 4 && code <= 29) return ((char)('A' + code - 4)).ToString();
            if (code >= 30 && code <= 38) return ((char)('1' + code - 30)).ToString();
            if (code >= 58 && code <= 69) return "F" + (code - 57);
            switch (code)
            {
                case 1: return "Fn"; case 39: return "0"; case 40: return "Enter"; case 41: return "Esc"; case 42: return "Bksp";
                case 43: return "Tab"; case 44: return "Space"; case 45: return "-"; case 46: return "="; case 47: return "["; case 48: return "]";
                case 49: return "\\"; case 51: return ";"; case 52: return "'"; case 53: return "`"; case 54: return ","; case 55: return ".";
                case 56: return "/"; case 57: return "Caps"; case 73: return "Ins"; case 74: return "Home"; case 75: return "PgUp"; case 76: return "Del";
                case 77: return "End"; case 78: return "PgDn"; case 79: return "→"; case 80: return "←"; case 81: return "↓"; case 82: return "↑";
                case 224: case 228: return "Ctrl"; case 225: case 229: return "Shift"; case 226: case 230: return "Alt"; case 227: case 231: return "Win";
            }
            return code > 0 ? "#" + code : "";
        }

        readonly object kbLock = new object();
        int[,] kbKeys;                    // key codes by [row, col]
        int travelMinUm = 100, travelMaxUm = 3500;

        // --- Key response page
        SliderRow actSlider, rtPressSlider, rtReleaseSlider;
        CheckBox chkRapid;
        Label krInfo;
        Button krApplyBtn, krAllBtn, krWasdBtn;
        bool krWasdOnly, krBusy, krLoaded;

        void BuildKeyResponsePage(Panel p)
        {
            AddTitle(p, "Key response");
            p.Controls.Add(new Label
            {
                Text = "For GravaStar magnetic (Hall effect) keyboards. Saved inside the keyboard when you click Apply.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 22)
            });
            krInfo = new Label { Font = Ui.Small, ForeColor = Ui.Accent, Location = new Point(0, 62), Size = new Size(650, 22), UseMnemonic = false };
            p.Controls.Add(krInfo);

            p.Controls.Add(new Label { Text = "Change:", Font = Ui.Bold, Location = new Point(0, 98), Size = new Size(90, 26) });
            krAllBtn = Ui.MakeButton("All keys", new Rectangle(92, 92, 160, 38), false);
            krWasdBtn = Ui.MakeButton("Only W A S D", new Rectangle(262, 92, 160, 38), false);
            krAllBtn.Click += delegate { krWasdOnly = false; UpdateKrTarget(); };
            krWasdBtn.Click += delegate { krWasdOnly = true; UpdateKrTarget(); };
            p.Controls.Add(krAllBtn); p.Controls.Add(krWasdBtn);

            actSlider = new SliderRow("Actuation point (how deep before a key types)", "Light touch", "Deep press", 2, 70, v => (v * 0.05).ToString("0.00") + " mm") { Location = new Point(0, 140) };
            actSlider.Bar.TickFrequency = 10;
            p.Controls.Add(actSlider);

            chkRapid = MakeToggle(p, "Rapid trigger", "Keys reset as soon as you start lifting, and fire again as soon as you press down. Great for games.", 240);
            rtPressSlider = new SliderRow("Press sensitivity (move down this far to fire again)", "Most sensitive", "Less", 1, 200, v => (v * 0.01).ToString("0.00") + " mm") { Location = new Point(0, 296) };
            rtReleaseSlider = new SliderRow("Release sensitivity (lift this far to reset)", "Most sensitive", "Less", 1, 200, v => (v * 0.01).ToString("0.00") + " mm") { Location = new Point(0, 392) };
            rtPressSlider.Bar.TickFrequency = 20; rtReleaseSlider.Bar.TickFrequency = 20;
            p.Controls.Add(rtPressSlider); p.Controls.Add(rtReleaseSlider);
            chkRapid.CheckedChanged += delegate { rtPressSlider.Enabled = rtReleaseSlider.Enabled = chkRapid.Checked && chkRapid.Enabled; };

            krApplyBtn = Ui.MakeButton("Apply to keyboard", new Rectangle(0, 500, 240, 46), true);
            krApplyBtn.Click += delegate { ApplyKeyResponse(); };
            p.Controls.Add(krApplyBtn);
            var reread = Ui.MakeButton("Read from keyboard", new Rectangle(254, 500, 210, 46), false);
            reread.Click += delegate { LoadKeyResponse(); };
            p.Controls.Add(reread);
            UpdateKrTarget();
            SetKrEnabled(false);
        }

        void UpdateKrTarget()
        {
            foreach (var b in new[] { krAllBtn, krWasdBtn })
            {
                bool on = (b == krWasdBtn) == krWasdOnly;
                b.BackColor = on ? Ui.Accent : Ui.ButtonBg;
                b.ForeColor = on ? Color.White : Ui.ButtonText;
                b.FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
            }
        }

        void SetKrEnabled(bool on)
        {
            foreach (Control c in new Control[] { actSlider, chkRapid, krApplyBtn, krAllBtn, krWasdBtn })
                c.Enabled = on;
            rtPressSlider.Enabled = rtReleaseSlider.Enabled = on && chkRapid.Checked;
        }

        // Reads the W key's settings to show what the keyboard is set to now.
        void LoadKeyResponse()
        {
            if (krBusy) return;
            krBusy = true;
            SetKrEnabled(false);
            krInfo.Text = "Reading your keyboard...";
            int act = -1, rtp = -1, rtr = -1, minUm = 0, maxUm = 0;
            bool found = false, rapid = false;
            int[,] keys = null;
            RunInBackground(() =>
            {
                lock (kbLock)
                {
                    try
                    {
                        using (var k = GravaKeyboard.Open())
                        {
                            if (k == null) return;
                            found = true;
                            int st;
                            k.GetTravelRange(out st, out minUm, out maxUm);
                            keys = k.KeyMatrix();
                            if (!k.ReadKeyResponse(26, out rapid, out act, out rtp, out rtr)) act = -1;
                        }
                    }
                    catch { }
                }
            }, () =>
            {
                krBusy = false;
                if (!found) { krInfo.Text = "No GravaStar keyboard found. These settings only work with GravaStar keyboards."; return; }
                if (keys != null) kbKeys = keys;
                if (maxUm > minUm) { travelMinUm = minUm; travelMaxUm = maxUm; actSlider.Bar.Maximum = Math.Max(3, maxUm / 50); }
                if (act < 0) { krInfo.Text = "The keyboard didn't answer. Click \"Read from keyboard\" to try again."; return; }
                krLoaded = true;
                actSlider.Value = (int)Math.Round(act / 50.0);
                chkRapid.Checked = rapid;
                if (rtp > 0) rtPressSlider.Value = (int)Math.Round(rtp / 10.0);
                if (rtr > 0) rtReleaseSlider.Value = (int)Math.Round(rtr / 10.0);
                krInfo.Text = "Now (W key): actuation " + (act / 1000.0).ToString("0.00") + " mm, rapid trigger " +
                    (rapid ? "on (" + (rtp / 1000.0).ToString("0.00") + " / " + (rtr / 1000.0).ToString("0.00") + " mm)" : "off");
                SetKrEnabled(true);
            });
        }

        void ApplyKeyResponse()
        {
            if (krBusy || !krLoaded) return;
            int act = actSlider.Value * 50, rtp = rtPressSlider.Value * 10, rtr = rtReleaseSlider.Value * 10;
            bool rapid = chkRapid.Checked;
            var targets = new List<int>();
            if (krWasdOnly) targets.AddRange(new[] { 26, 4, 22, 7 });
            else if (kbKeys != null)
            {
                foreach (var code in kbKeys) if (code > 1 && !targets.Contains(code)) targets.Add(code);
            }
            if (targets.Count == 0) { SetStatus("Couldn't read the keyboard's key list. Click \"Read from keyboard\" and try again."); return; }
            string what = krWasdOnly ? "W, A, S and D" : "all " + targets.Count + " keys";
            ShowConfirmBox("Set " + what + " to " + (act / 1000.0).ToString("0.00") + " mm actuation" +
                (rapid ? ", rapid trigger on (" + (rtp / 1000.0).ToString("0.00") + " / " + (rtr / 1000.0).ToString("0.00") + " mm)?" : ", rapid trigger off?"),
                "", "Apply", () => ApplyKeyResponseNow(targets, what, act, rtp, rtr, rapid));
        }

        void ApplyKeyResponseNow(List<int> targets, string what, int act, int rtp, int rtr, bool rapid)
        {
            if (krBusy) return;
            krBusy = true;
            SetKrEnabled(false);
            int failed = 0, done = 0;
            RunInBackground(() =>
            {
                lock (kbLock)
                {
                    try
                    {
                        using (var k = GravaKeyboard.Open())
                        {
                            if (k == null) { failed = targets.Count; return; }
                            foreach (var key in targets)
                            {
                                if (k.WriteKeyResponse(key, rapid, act, rtp, rtr)) done++; else failed++;
                                int n = done + failed;
                                BeginInvoke(new Action(() => krInfo.Text = "Saving... " + n + " of " + targets.Count + " keys"));
                            }
                        }
                    }
                    catch { failed = targets.Count - done; }
                }
            }, () =>
            {
                krBusy = false;
                SetStatus(failed == 0
                    ? "Saved to your keyboard: " + what + " updated."
                    : done + " keys updated, " + failed + " didn't answer. Try Apply again.");
                LoadKeyResponse();
            });
        }

        // --- Travel test page
        TravelGrid travelGrid;
        Label travelInfo;
        System.Windows.Forms.Timer travelTimer;
        GravaKeyboard travelKb;
        bool travelReading;

        void BuildTravelPage(Panel p)
        {
            AddTitle(p, "Key travel test");
            p.Controls.Add(new Label
            {
                Text = "Press keys on your keyboard. Each key fills up as you press it deeper, so you can see exactly how far it goes.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 40)
            });
            travelGrid = new TravelGrid { Bounds = new Rectangle(0, 84, 642, 300) };
            p.Controls.Add(travelGrid);
            travelInfo = new Label { Font = Ui.PageTitle, ForeColor = Ui.Accent, Location = new Point(0, 400), Size = new Size(650, 40), UseMnemonic = false };
            p.Controls.Add(travelInfo);
            p.Controls.Add(new Label
            {
                Text = "The deepest key right now. A key pressed all the way is about 3.5 mm.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 442), Size = new Size(650, 22)
            });
            travelTimer = new System.Windows.Forms.Timer { Interval = 50 };
            travelTimer.Tick += delegate { PollTravel(); };
        }

        void StartTravelTest()
        {
            travelInfo.Text = "Connecting...";
            GravaKeyboard opened = null;
            int[,] keys = kbKeys;
            RunInBackground(() =>
            {
                lock (kbLock)
                {
                    try
                    {
                        opened = GravaKeyboard.Open();
                        if (opened != null && keys == null) keys = opened.KeyMatrix();
                    }
                    catch { }
                }
            }, () =>
            {
                if (opened == null) { travelInfo.Text = "No GravaStar keyboard found"; return; }
                if (!pages[PageKt].Visible || travelKb != null) { RunInBackground(() => { lock (kbLock) opened.Dispose(); }, () => { }); return; }
                travelKb = opened;
                kbKeys = keys;
                travelGrid.Keys = kbKeys;
                travelGrid.MaxUm = travelMaxUm;
                travelGrid.Invalidate();
                travelInfo.Text = "Press a key";
                travelTimer.Start();
            });
        }

        void StopTravelTest()
        {
            travelTimer.Stop();
            var k = travelKb;
            travelKb = null;
            if (k != null) RunInBackground(() => { lock (kbLock) k.Dispose(); }, () => { });
        }

        void PollTravel()
        {
            if (travelReading || travelKb == null) return;
            if (!pages[PageKt].Visible) { StopTravelTest(); return; }
            travelReading = true;
            var k = travelKb;
            int[,] depth = null;
            RunInBackground(() =>
            {
                if (!Monitor.TryEnter(kbLock, 200)) return;
                try { depth = k.Travels(); } catch { }
                finally { Monitor.Exit(kbLock); }
            }, () =>
            {
                travelReading = false;
                if (depth == null) return;
                travelGrid.Depth = depth;
                travelGrid.Invalidate();
                int best = 0, br = -1, bc = -1;
                for (int r = 0; r < 6; r++)
                    for (int c = 0; c < 21; c++)
                        if (depth[r, c] > best) { best = depth[r, c]; br = r; bc = c; }
                if (best < 30 || kbKeys == null) travelInfo.Text = "Press a key";
                else travelInfo.Text = KeyName(kbKeys[br, bc]) + "  —  " + (best / 1000.0).ToString("0.00") + " mm";
            });
        }

        // --- Lights page
        static readonly string[] LightEffects = { "Drift", "Snow", "Blossom", "Sine", "Clouds", "Shadow", "Shine", "Pane", "Ripple", "Flowers", "Rain", "Custom", "Always on", "Rainbow", "Laser", "Waves" };
        static readonly int[] EffectsWithColor = { 0, 1, 2, 3, 10, 12, 14, 15 };
        Button[] effectBtns;
        SliderRow lightBright, lightSpeed;
        ColorDot[] colorDots;
        Label lightInfo;
        Button changeColorBtn;
        byte[] light;
        bool lightLoading;
        System.Windows.Forms.Timer lightSendTimer;

        void BuildLightsPage(Panel p)
        {
            AddTitle(p, "Keyboard lights");
            lightInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 22), UseMnemonic = false };
            p.Controls.Add(lightInfo);
            effectBtns = new Button[LightEffects.Length];
            for (int i = 0; i < LightEffects.Length; i++)
            {
                int idx = i;
                var b = Ui.MakeButton(LightEffects[i], new Rectangle(i % 4 * 162, 66 + i / 4 * 46, 154, 40), false);
                b.Font = Ui.Small;
                b.Click += delegate { if (light == null) return; light[41] = (byte)idx; UpdateLightUi(); SendLightSoon(); };
                effectBtns[i] = b;
                p.Controls.Add(b);
            }
            lightBright = new SliderRow("Brightness", "Off", "Brightest", 0, 4, v => (v * 25) + "%") { Location = new Point(0, 256) };
            lightSpeed = new SliderRow("Speed", "Slow", "Fast", 0, 4, v => (v * 25) + "%") { Location = new Point(0, 352) };
            p.Controls.Add(lightBright); p.Controls.Add(lightSpeed);
            lightBright.Changed += delegate { if (light == null || lightLoading) return; light[40] = (byte)lightBright.Value; SendLightSoon(); };
            lightSpeed.Changed += delegate { if (light == null || lightLoading) return; light[42] = (byte)lightSpeed.Value; SendLightSoon(); };

            p.Controls.Add(new Label { Text = "Color", Font = Ui.Bold, Location = new Point(0, 454), Size = new Size(300, 26) });
            colorDots = new ColorDot[9];
            for (int i = 0; i < 9; i++)
            {
                int idx = i;
                var d = new ColorDot { Bounds = new Rectangle(i * 46, 482, 42, 42) };
                d.Click += delegate { if (light == null || !d.Enabled) return; light[38] = (byte)idx; UpdateLightUi(); SendLightSoon(); };
                colorDots[i] = d;
                p.Controls.Add(d);
            }
            changeColorBtn = Ui.MakeButton("Change this color...", new Rectangle(424, 482, 218, 42), false);
            changeColorBtn.Click += delegate { PickLightColor(); };
            p.Controls.Add(changeColorBtn);
            lightSendTimer = new System.Windows.Forms.Timer { Interval = 250 };
            lightSendTimer.Tick += delegate { lightSendTimer.Stop(); SendLight(); };
            SetLightEnabled(false);
        }

        void SetLightEnabled(bool on)
        {
            foreach (var b in effectBtns) b.Enabled = on;
            lightBright.Enabled = lightSpeed.Enabled = changeColorBtn.Enabled = on;
            foreach (var d in colorDots) d.Enabled = on;
        }

        Color LightColor(int i)
        {
            int o = 2 + i * 4;
            return Color.FromArgb(light[o + 2], light[o + 1], light[o]);
        }

        void UpdateLightUi()
        {
            if (light == null) return;
            lightLoading = true;
            int mode = light[41];
            for (int i = 0; i < effectBtns.Length; i++)
            {
                bool on = i == mode;
                effectBtns[i].BackColor = on ? Ui.Accent : Ui.ButtonBg;
                effectBtns[i].ForeColor = on ? Color.White : Ui.ButtonText;
                effectBtns[i].FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
            }
            lightBright.Value = Math.Min(4, (int)light[40]);
            lightSpeed.Value = Math.Min(4, (int)light[42]);
            for (int i = 0; i < 9; i++) { colorDots[i].Dot = LightColor(i); colorDots[i].Selected = i == light[38]; colorDots[i].Invalidate(); }
            bool usesColor = EffectsWithColor.Contains(mode);
            lightInfo.Text = "Effect: " + LightEffects[Math.Min(mode, LightEffects.Length - 1)] + (usesColor ? "  ·  uses the selected color" : "  ·  this effect picks its own colors") + "  ·  changes are saved in the keyboard";
            lightLoading = false;
        }

        void LoadLights()
        {
            lightInfo.Text = "Reading your keyboard...";
            byte[] got = null;
            bool found = false, eight = false;
            RunInBackground(() =>
            {
                lock (kbLock)
                {
                    try { using (var k = GravaKeyboard.Open()) { if (k != null) { found = true; eight = k.IsV2; got = k.GetLighting(); } } }
                    catch { }
                }
            }, () =>
            {
                if (!found) { lightInfo.Text = "No GravaStar keyboard found. These settings only work with GravaStar keyboards."; return; }
                if (got == null) { lightInfo.Text = "The keyboard didn't answer. Open this page again to retry."; return; }
                light = got;
                colorDots[8].Visible = !eight;       // newer GravaStar keyboards keep 8 colors
                SetLightEnabled(true);
                UpdateLightUi();
            });
        }

        void SendLightSoon() { lightSendTimer.Stop(); lightSendTimer.Start(); }

        void SendLight()
        {
            if (light == null) return;
            var data = (byte[])light.Clone();
            // Same flags GravaStar's software sends: on, plus direction / super response kept.
            data[39] = (byte)(1 | (light[39] & 2) | (light[39] & 16));
            bool ok = false;
            RunInBackground(() =>
            {
                lock (kbLock)
                {
                    try { using (var k = GravaKeyboard.Open()) { if (k != null) ok = k.SetLighting(data); } }
                    catch { }
                }
            }, () => SetStatus(ok ? "Keyboard lights updated." : "The keyboard didn't take the light change. Try again."));
        }

        void PickLightColor()
        {
            if (light == null) return;
            int i = light[38];
            using (var dlg = new ColorDialog { Color = LightColor(i), FullOpen = true })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                int o = 2 + i * 4;
                light[o] = dlg.Color.B; light[o + 1] = dlg.Color.G; light[o + 2] = dlg.Color.R; light[o + 3] = 255;
                UpdateLightUi();
                SendLight();
            }
        }

        // ---------------- Test buttons page

        void BuildTestPage(Panel p)
        {
            AddTitle(p, "Test buttons");
            p.Controls.Add(new Label
            {
                Text = "Point inside the box, then press every button, roll the wheel and tilt it left and right. Each part lights up when it works.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 36), Size = new Size(650, 40)
            });
            tester = new ButtonTester { Bounds = new Rectangle(0, 80, 642, 320) };
            testerInfo = new Label { Location = new Point(0, 408), Size = new Size(642, 50) };
            tester.Updated += delegate
            {
                testerInfo.Text = tester.LastEvent;
                testerInfo.ForeColor = tester.LastEvent.Contains("by itself") ? Ui.Danger : Ui.BodyText;
            };
            var reset = Ui.MakeButton("Start over", new Rectangle(0, 460, 180, 42), false);
            reset.Click += delegate { tester.Reset(); };
            p.Controls.Add(tester);
            p.Controls.Add(testerInfo);
            p.Controls.Add(reset);
        }

        // ---------------- DPI & polling rate page

        void BuildDpiPage(Panel p)
        {
            AddTitle(p, "Measure DPI & polling rate");
            p.Controls.Add(new Label
            {
                Text = "Check what your mouse really does. These numbers come from the mouse itself, before Windows speed or acceleration.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 40)
            });

            testPad = new Panel { Bounds = new Rectangle(0, 86, 642, 150), BackColor = Ui.Surface, Cursor = Cursors.Cross };
            testPad.Paint += PaintTestPad;
            testPad.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                measuring = true; sumX = 0; sumY = 0;
                dpiValue.Text = "Measuring...";
                testPad.Invalidate();
            };
            testPad.MouseUp += (s, e) =>
            {
                if (!measuring) return;
                measuring = false;
                FinishDpiMeasure();
                testPad.Invalidate();
            };
            p.Controls.Add(testPad);

            pollValue = AddCard(p, "Polling rate", 0, 250);
            dpiValue = AddCard(p, "Your mouse DPI", 330, 250);
            pollValue.Text = "Move the mouse";
            dpiValue.Text = "Not measured";

            p.Controls.Add(new Label { Text = "Distance I'll move:", Location = new Point(0, 356), Size = new Size(170, 28) });
            string[] dists = { "5 cm", "10 cm", "4 inches" };
            double[] inches = { 5 / 2.54, 10 / 2.54, 4 };
            distanceBtns = new Button[3];
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                var b = Ui.MakeButton(dists[i], new Rectangle(172 + i * 104, 350, 96, 38), false);
                b.Click += delegate
                {
                    distanceInches = inches[idx];
                    HighlightDistance(idx);
                    testPad.Invalidate();
                };
                distanceBtns[i] = b;
                p.Controls.Add(b);
            }
            HighlightDistance(1);

            effectiveLabel = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 404), Size = new Size(650, 40) };
            p.Controls.Add(effectiveLabel);

            p.Controls.Add(new Label { Text = "If I set my mouse to", Location = new Point(0, 466), Size = new Size(166, 28) });
            newDpiBox = new NumberBox { Minimum = 100, Maximum = 32000, Increment = 100, Value = 1600, Location = new Point(168, 460), Width = 130 };
            newDpiBox.ValueChanged += delegate { UpdateDpiInfo(); };
            p.Controls.Add(newDpiBox);
            calcResult = new Label { Location = new Point(308, 466), Size = new Size(170, 28), AutoEllipsis = true };
            p.Controls.Add(calcResult);
            useSpeedBtn = Ui.MakeButton("Use it", new Rectangle(482, 458, 160, 42), true);
            useSpeedBtn.Click += delegate
            {
                if (suggestedSpeed > 0) speed.Value = suggestedSpeed;
            };
            p.Controls.Add(useSpeedBtn);

            pollTimer = new System.Windows.Forms.Timer { Interval = 250 };
            pollTimer.Tick += delegate { UpdatePollRate(); };
            pollTimer.Start();
        }

        void RunInBackground(Action work, Action done)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { work(); } catch { }
                try { if (IsHandleCreated && !IsDisposed) BeginInvoke(done); } catch { }
            });
        }

        int lastSearchTick = int.MinValue / 2;

        void StartLogiSearch()
        {
            if (logi != null || logiSearching) return;
            if (Environment.TickCount - lastSearchTick < 4000) return;
            lastSearchTick = Environment.TickCount;
            logiSearching = true;
            if (logiPorts != null) { foreach (var port in logiPorts) port.Dispose(); logiPorts = null; }
            rateLabel.Text = "Polling rate: ...";
            List<HidppPort> ports = null;
            IMouseCtl found = null;
            int current = 0;
            bool onboard = false;
            int dpi = 0;
            string want = activeVid, wantPid = activePid;
            RunInBackground(() =>
            {
                lock (logiLock)
                {
                    // Talk to the mouse you are using: Logitech or Razer. Not known yet: Logitech first, then Razer.
                    if (want != "1532")
                    {
                        ports = HidppPort.OpenAll();
                        // The receiver or cable of the mouse you are moving first.
                        ports = ports.OrderBy(p => HidppPort.Pid(p.Path) == wantPid ? 0 : 1).ToList();
                        found = LogiMouse.FindAll(ports, null, true).FirstOrDefault();
                    }
                    if (found == null && want != "046d" && want != "1038" && want != "1b1c" && want != "3554" && want != "362d" && want != "391d")
                    {
                        try { found = RazerMouse.Open(); } catch { }
                    }
                    if (found == null && (want == null || want == "1038"))
                    {
                        try { found = SteelMouse.Open(); } catch { }
                    }
                    if (found == null && (want == null || want == "1b1c"))
                    {
                        try { found = CorsairMouse.Open(); } catch { }
                    }
                    if (found == null && (want == null || want == "3554"))
                    {
                        try { found = GravaMouse.Open(); } catch { }
                    }
                    if (found == null && (want == null || want == "362d" || want == "391d"))
                    {
                        try { found = KcMouse.Open(); } catch { }
                    }
                    if (found != null)
                    {
                        current = found.GetRate();
                        onboard = found.InOnboardMode;
                        try { if (found.HasDpi) dpi = found.GetDpi(); } catch { }
                    }
                }
            }, () =>
            {
                logiSearching = false;
                if (logiPorts != null && logiPorts != ports) foreach (var port in logiPorts) port.Dispose();
                logiPorts = ports;
                var oldOpen = logi as IDisposable;
                if (oldOpen != null && logi != found) oldOpen.Dispose();
                if (want != activeVid || (want == "046d" && wantPid != activePid))
                {
                    // You switched mice while it was looking: look again for the new one.
                    var r = found as IDisposable; if (r != null) r.Dispose();
                    logi = null; lastSearchTick = int.MinValue / 2; StartLogiSearch(); return;
                }
                logi = found;
                if (logi == null)
                {
                    rateLabel.Text = "Polling rate:";
                    foreach (var b in rateBtns) { b.Enabled = false; b.BackColor = Ui.Gray; }
                    foreach (var b in dpiBtns) { b.Enabled = false; b.BackColor = Ui.Gray; }
                    dpiBox.Enabled = dpiSetBtn.Enabled = false;
                    softwareBtn.Visible = false;
                    if (activeMouseName != null) mouseLabel.Text = "Your mouse: " + activeMouseName;
                    bool logitech = ports != null && ports.Count > 0;
                    SetStatus(want == "1532" ? "Your Razer mouse didn't answer. Move it, and close Razer Synapse if it is open."
                        : want == "1038" ? "GearDeck doesn't know this SteelSeries mouse yet, so set DPI and polling rate in SteelSeries GG."
                        : want == "1b1c" ? "Your Corsair mouse didn't answer. Close iCUE if it is open, then move the mouse."
                        : want == "3554" || want == "362d" || want == "391d" ? "Your mouse didn't answer. If it's a GravaStar mouse, move it (it may be asleep) and close GravaStar's software if it is open."
                        : logitech && want == "046d" ? "Your Logitech mouse didn't answer - it may be asleep. Move it over the box below and the buttons will turn on."
                        : want != null && want != "046d" ? "GearDeck can change DPI and polling rate on Logitech, Razer, SteelSeries, Corsair and GravaStar mice. This mouse is a different brand."
                        : "GearDeck can change DPI and polling rate on Logitech, Razer, SteelSeries, Corsair and GravaStar mice.");
                    return;
                }
                Store.MouseKey = logi.Vendor == "046d" ? "" : "_" + logi.Vendor;
                var steel = logi as ISeedable;
                if (steel != null)
                {
                    // SteelSeries and older Corsair mice can't be asked: show what GearDeck last set.
                    steel.Seed(Store.PollRate, Store.MouseDpi);
                    if (current == 0) current = logi.GetRate();
                    if (dpi == 0) dpi = logi.GetDpi();
                }
                mouseLabel.Text = "Your mouse: " + logi;
                navButtons[0].Sub = logi.ToString(); navButtons[0].Invalidate();
                rateLabel.Text = "Polling rate:";
                UpdateRateButtons(current);
                if (logi.Rates.Count == 0) rateNow.Text = "Set by the mouse";
                else if (steel != null && current == 0) rateNow.Text = "Pick one to set it";
                UpdateOnboardButton(onboard);
                if (logi.HasDpi)
                {
                    dpiBox.Minimum = logi.DpiMin;
                    dpiBox.Maximum = logi.DpiMax;
                }
                UpdateDpiButtons(dpi);
                if (dpi > 0 && measuredDpi == 0)
                {
                    measuredDpi = dpi;
                    dpiValue.Text = dpi + " DPI (from mouse)";
                    UpdateDpiInfo();
                }
                int saved = Store.PollRate;
                int savedDpi = Store.MouseDpi;
                if (saved > 0 && current > 0 && saved != current && logi.Rates.Contains(saved))
                    SetPollRate(saved); // the mouse reset (e.g. turned off and on): put the chosen rate back
                else if (savedDpi > 0 && dpi > 0 && savedDpi != dpi && logi.HasDpi)
                    SetMouseDpi(savedDpi);
            });
        }

        void UpdateRateButtons(int current)
        {
            int x = 0;
            foreach (var b in rateBtns)
            {
                int hz = (int)b.Tag;
                // Once the mouse has said which rates it has, show only those (no 8K button on a 1K mouse).
                bool show = logi == null || logi.Rates.Count == 0 || logi.Rates.Contains(hz);
                b.Visible = show;
                if (show) { PlaceX(b, x); x += 93; }
                bool ok = logi != null && logi.Rates.Contains(hz) && !rateBusy;
                bool on = hz == current;
                b.Enabled = ok;
                b.BackColor = on ? Ui.Accent : (ok ? Ui.ButtonBg : Ui.Gray);
                b.ForeColor = on ? Color.White : Ui.ButtonText;
                b.FlatAppearance.BorderColor = on ? Ui.Accent : Ui.Border;
                b.Font = on ? new Font("Segoe UI", 9.5F, FontStyle.Bold) : Ui.Small;
            }
            if (current > 0) rateLabel.Text = "Polling rate:";
            if (current > 0) rateNow.Text = "Now: " + current + " Hz";
        }

        void UpdateDpiButtons(int current)
        {
            bool ok = logi != null && logi.HasDpi && !rateBusy;
            foreach (var b in dpiBtns)
            {
                int d = (int)b.Tag;
                bool fits = ok && d >= logi.DpiMin && d <= logi.DpiMax;
                b.Visible = logi == null || !logi.HasDpi || (d >= logi.DpiMin && d <= logi.DpiMax);
                bool on = d == current;
                b.Enabled = fits;
                b.BackColor = on ? Ui.Accent : (fits ? Ui.ButtonBg : Ui.Gray);
                b.ForeColor = on ? Color.White : Ui.ButtonText;
                b.Font = on ? new Font("Segoe UI", 9.5F, FontStyle.Bold) : Ui.Small;
            }
            dpiBox.Enabled = dpiSetBtn.Enabled = ok;
            if (current > 0)
            {
                dpiNow.Text = "Now: " + current + " DPI";
                if (current >= dpiBox.Minimum && current <= dpiBox.Maximum) dpiBox.Value = current;
            }
        }

        void SetMouseDpi(int dpi)
        {
            if (logi == null || !logi.HasDpi || rateBusy) return;
            dpi = logi.SnapDpi(dpi);
            rateBusy = true;
            UpdateDpiButtons(0);
            UpdateRateButtons(0);
            SetStatus("Setting your mouse to " + dpi + " DPI...");
            int now = 0, hz = 0;
            string error = null;
            RunInBackground(() =>
            {
                lock (logiLock)
                {
                    try
                    {
                        logi.SetDpi(dpi);
                        Thread.Sleep(150);
                        now = logi.GetDpi();
                        hz = logi.GetRate();
                    }
                    catch (HidppException ex) { error = "Your mouse said no (error " + ex.Code + "). If Logitech G HUB is open, close it and try again."; }
                    catch (Exception ex) { error = "Could not change it: " + ex.Message; }
                }
            }, () =>
            {
                rateBusy = false;
                UpdateDpiButtons(now);
                UpdateRateButtons(hz);
                if (error != null) { SetStatus(error); return; }
                if (now == dpi)
                {
                    try { Store.MouseDpi = dpi; } catch { }
                    measuredDpi = dpi;
                    dpiValue.Text = dpi + " DPI (set here)";
                    UpdateOnboardButton(false);
                    UpdateDpiInfo();
                    SetStatus("Your mouse is now at " + dpi + " DPI. (\"Back to onboard memory\" undoes it.)");
                }
                else SetStatus("The mouse is still at " + (now > 0 ? now + " DPI" : "an unknown DPI") + ". It may be asleep: move it and try again.");
            });
        }

        void SetPollRate(int hz)
        {
            if (logi == null || rateBusy) return;
            rateBusy = true;
            UpdateRateButtons(0);
            SetStatus("Setting the polling rate to " + hz + " Hz...");
            int now = 0;
            string error = null;
            RunInBackground(() =>
            {
                lock (logiLock)
                {
                    try
                    {
                        logi.SetRate(hz);
                        Thread.Sleep(200);
                        now = logi.GetRate();
                    }
                    catch (HidppException ex)
                    {
                        error = "Your mouse said no (error " + ex.Code + "). If Logitech G HUB is open, close it and try again.";
                    }
                    catch (Exception ex) { error = "Could not change it: " + ex.Message; }
                }
            }, () =>
            {
                rateBusy = false;
                UpdateRateButtons(now);
                if (error != null) { SetStatus(error); return; }
                if (now == hz)
                {
                    try { Store.PollRate = hz; } catch { }
                    UpdateOnboardButton(false);
                    SetStatus("Polling rate is now " + hz + " Hz. Move the mouse over the box below to check it. (\"Back to onboard memory\" undoes it.)");
                }
                else SetStatus("The mouse is still at " + (now > 0 ? now + " Hz" : "an unknown rate") + ". It may be asleep: move it and try again.");
            });
        }

        void UpdateOnboardButton(bool onboard)
        {
            if (logi == null || !logi.HasOnboardMemory) { softwareBtn.Visible = false; return; }
            // (Razer: nothing to switch back to)
            softwareBtn.Visible = true;
            softwareBtn.Text = onboard ? "Using onboard memory" : "Back to onboard memory";
            softwareBtn.Enabled = !onboard && !rateBusy;
        }

        void RestoreOnboard()
        {
            if (logi == null || rateBusy) return;
            rateBusy = true;
            softwareBtn.Enabled = false;
            UpdateRateButtons(0);
            SetStatus("Switching your mouse back to its onboard memory...");
            int now = 0, restoredDpi = 0;
            bool onboard = false;
            RunInBackground(() =>
            {
                lock (logiLock)
                {
                    try
                    {
                        logi.UseOnboardMemory();
                        Thread.Sleep(200);
                        now = logi.GetRate();
                        onboard = logi.InOnboardMode;
                        try { if (logi.HasDpi) restoredDpi = logi.GetDpi(); } catch { }
                    }
                    catch { }
                }
            }, () =>
            {
                rateBusy = false;
                UpdateRateButtons(now);
                UpdateDpiButtons(restoredDpi);
                UpdateOnboardButton(onboard);
                if (onboard)
                {
                    try { Store.PollRate = 0; Store.MouseDpi = 0; } catch { }
                    SetStatus("Your mouse is back on its onboard memory (its own saved settings)" + (now > 0 ? ", at " + now + " Hz." : "."));
                }
                else SetStatus("The mouse didn't switch back. It may be asleep: move it and try again.");
            });
        }

        // Puts the chosen polling rate back if the mouse reset it (for example after being switched off).
        void CheckSavedPollRate()
        {
            int saved = Store.PollRate;
            if ((saved <= 0 && Store.MouseDpi <= 0) || rateBusy || logiSearching) return;
            if (logi == null) { StartLogiSearch(); return; }
            int now = 0;
            int savedDpi = Store.MouseDpi, dpiNowVal = 0;
            RunInBackground(() => { lock (logiLock) { try { now = logi.GetRate(); if (savedDpi > 0 && logi.HasDpi) dpiNowVal = logi.GetDpi(); } catch { } } }, () =>
            {
                if (saved > 0 && now > 0 && now != saved && !rateBusy) SetPollRate(saved);
                else if (dpiNowVal > 0 && dpiNowVal != savedDpi && !rateBusy) SetMouseDpi(savedDpi);
                else if (now > 0) UpdateRateButtons(now);
            });
        }

        Label AddCard(Panel p, string title, int x, int y)
        {
            var card = new Panel { Bounds = new Rectangle(x, y, 312, 80), BackColor = Ui.AccentLight };
            card.Controls.Add(new Label { Text = title, Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 8), Size = new Size(290, 22) });
            var v = new Label { Font = Ui.PageTitle, ForeColor = Ui.Accent, Location = new Point(12, 32), Size = new Size(292, 40) };
            card.Controls.Add(v);
            p.Controls.Add(card);
            return v;
        }

        void HighlightDistance(int idx)
        {
            for (int i = 0; i < distanceBtns.Length; i++)
            {
                distanceBtns[i].BackColor = i == idx ? Ui.Accent : Ui.ButtonBg;
                distanceBtns[i].ForeColor = i == idx ? Color.White : Ui.ButtonText;
            }
        }

        void PaintTestPad(object sender, PaintEventArgs e)
        {
            var r = testPad.ClientRectangle;
            using (var pen = new Pen(Ui.Border) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                e.Graphics.DrawRectangle(pen, 0, 0, r.Width - 1, r.Height - 1);
            string dist = Math.Abs(distanceInches - 4) < 0.01 ? "4 inches" : Math.Round(distanceInches * 2.54) + " cm";
            string text = measuring
                ? "Keep holding... move exactly " + dist + ", then let go."
                : "Polling rate: move your mouse fast in circles over this box.\n\n" +
                  "DPI: put a ruler next to your mouse. Hold the left button here,\nmove the mouse exactly " + dist + " in a straight line, then let go.";
            Ui.DrawText(e.Graphics, text, Ui.Zf(measuring ? Ui.Bold : Ui.Base), r, measuring ? Ui.Accent : Ui.BodyText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        }

        void RefreshMouseInfo()
        {
            var mice = MouseDevice.Find();
            if (mice.Count == 0)
            {
                mouseLabel.Text = "Your mouse: could not tell the brand";
                return;
            }
            var best = mice.FirstOrDefault(m => m.Brand != "Unknown brand") ?? mice[0];
            mouseLabel.Text = "Your mouse: " + (activeMouseName ?? best.ToString());
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            AppId.ForWindow(Handle);
            SetDarkTitleBar();
            var dev = new[] { new Native.RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = 0, Target = Handle } };
            Native.RegisterRawInputDevices(dev, 1, (uint)Marshal.SizeOf(typeof(Native.RAWINPUTDEVICE)));
        }

        // The Windows colour changed: wait a moment (Windows sends several messages), then redo the icon.
        System.Windows.Forms.Timer themeIconTimer;
        void ThemeIconSoon()
        {
            if (themeIconTimer == null)
            {
                themeIconTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                themeIconTimer.Tick += (s, e) => { themeIconTimer.Stop(); UpdateThemeIcon(); };
            }
            themeIconTimer.Stop(); themeIconTimer.Start();
        }

        void UpdateThemeIcon()
        {
            try
            {
                string before = ThemeIcon.Current;
                string now = ThemeIcon.Ensure();
                if (now == null || string.Equals(now, before, StringComparison.OrdinalIgnoreCase)) return;
                var old = Icon;
                Icon = new Icon(now);
                if (tray != null) tray.Icon = Icon;
                if (old != null) old.Dispose();
                AppId.ForWindow(Handle);
                if (Installer.IsInstalled) Installer.TagShortcuts();
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x00FF) OnRawInput(m.LParam); // WM_INPUT
            if (m.Msg == 0x0219 && pages != null) CheckDevicesSoon();   // WM_DEVICECHANGE: something was plugged in or out
            if (m.Msg == 0x001A || m.Msg == 0x0320) ThemeIconSoon();    // WM_SETTINGCHANGE, WM_DWMCOLORIZATIONCOLORCHANGED

            base.WndProc(ref m);
        }

        // Which mouse is in use: after a short stretch of movement from another mouse, that one becomes
        // the mouse shown in the sidebar and changed on the DPI & Hz page.
        void NoteMouse(IntPtr dev)
        {
            if (dev == activeHandle || dev == IntPtr.Zero) return;
            int now = Environment.TickCount;
            if (activeHandle != IntPtr.Zero)
            {
                if (dev != otherHandle || now - otherSince > 1500) { otherHandle = dev; otherMoves = 0; otherSince = now; }
                if (++otherMoves < 25) return;      // a real move, not a bump of the desk
            }
            activeHandle = dev;
            otherHandle = IntPtr.Zero;
            string path;
            if (!rawPaths.TryGetValue(dev, out path))
            {
                path = "";
                try
                {
                    uint len = 0;
                    Native.GetRawInputDeviceInfo(dev, 0x20000007, null, ref len);
                    if (len > 0)
                    {
                        var sb = new StringBuilder((int)len + 1);
                        Native.GetRawInputDeviceInfo(dev, 0x20000007, sb, ref len);
                        path = sb.ToString();
                    }
                }
                catch { }
                rawPaths[dev] = path;
            }
            string vid = HidppPort.Vid(path);
            if (vid == null) return;
            string pid = HidppPort.Pid(path);
            string name = null;
            try { name = MouseDevice.FromPath(path).Short; } catch { }
            bool changed = vid != activeVid || (vid == "046d" && pid != activePid);
            activeVid = vid;
            activePid = pid;
            activeMouseName = name;
            if (!changed || navButtons == null) return;
            // Another mouse: drop the old one and find the new one.
            var oldLogi = logi as LogiMouse;
            bool otherLogi = oldLogi != null && vid == "046d" && pid != null && HidppPort.Pid(oldLogi.Port.Path) != pid;
            if (logi != null && (logi.Vendor != vid || otherLogi) && !rateBusy)
            {
                var r = logi as IDisposable; logi = null;
                if (r != null) { var rr = r; RunInBackground(() => { lock (logiLock) rr.Dispose(); }, () => { }); }
                lastSearchTick = int.MinValue / 2;
            }
            navButtons[0].Sub = logi != null ? logi.ToString() : (name ?? "Mouse");
            navButtons[0].Invalidate();
            if (logi == null)
            {
                if (pages[PageHw].Visible) { mouseLabel.Text = "Your mouse: " + (name ?? "Mouse"); StartLogiSearch(); }
                else if (vid == "046d" || vid == "1532" || vid == "1038" || vid == "1b1c" || vid == "3554" || vid == "362d" || vid == "391d") StartLogiSearch();
            }
        }

        void OnRawInput(IntPtr hRaw)
        {
            uint headerSize = (uint)(8 + 2 * IntPtr.Size);
            uint size = 256;
            if (Native.GetRawInputData(hRaw, 0x10000003, rawBuffer, ref size, headerSize) == unchecked((uint)-1)) return;
            if (Marshal.ReadInt32(rawBuffer, 0) != 0) return;            // not a mouse
            int off = (int)headerSize;
            if ((Marshal.ReadInt16(rawBuffer, off) & 1) != 0) return;   // absolute (tablet / remote desktop)
            int dx = Marshal.ReadInt32(rawBuffer, off + 12);
            int dy = Marshal.ReadInt32(rawBuffer, off + 16);
            if (dx == 0 && dy == 0) return;
            var rawDev = Marshal.ReadIntPtr(rawBuffer, 8);
            NoteMouse(rawDev);
            if (delayOn && rawDev == activeHandle) DelayMouseReport();
            if (bestMeasuring && rawDev == activeHandle)
            {
                int b = (int)((clock.Elapsed.TotalMilliseconds - bestStart) / 100);
                if (b >= 0 && b < bestBuckets.Length) bestBuckets[b]++;
            }

            if (measuring) { sumX += dx; sumY += dy; }

            if (pages == null) return;
            if ((pages[PageHw].Visible || pages[PageDpi].Visible) && logi == null && !logiSearching && (activeVid == "046d" || activeVid == "1532" || activeVid == "1038" || activeVid == "1b1c" || activeVid == "3554" || activeVid == "362d" || activeVid == "391d"))
                StartLogiSearch(); // the mouse is moving, so it's awake now: try again
            if (!pages[PageDpi].Visible) return;
            double now = clock.Elapsed.TotalMilliseconds;
            var padRect = testPad.RectangleToScreen(testPad.ClientRectangle);
            if (padRect.Contains(Cursor.Position) && lastEventMs >= 0)
            {
                double gap = now - lastEventMs;
                if (gap < 20)
                {
                    intervals.Add(gap);
                    if (intervals.Count > 400) intervals.RemoveRange(0, intervals.Count - 400);
                    lastMoveMs = now;
                }
            }
            lastEventMs = now;
        }

        void UpdatePollRate()
        {
            if (pages == null || !pages[PageDpi].Visible) return;
            double now = clock.Elapsed.TotalMilliseconds;
            if (now - lastMoveMs > 1500) { intervals.Clear(); return; }
            if (intervals.Count < 50) return;
            var sorted = intervals.OrderBy(x => x).ToList();
            double median = sorted[sorted.Count / 2];
            if (median <= 0) return;
            double hz = 1000.0 / median;
            int[] common = { 125, 250, 500, 1000, 2000, 4000, 8000 };
            int nearest = common.OrderBy(c => Math.Abs(c - hz)).First();
            pollValue.Text = Math.Abs(nearest - hz) / nearest < 0.2 ? "≈ " + nearest + " Hz" : "≈ " + (int)Math.Round(hz) + " Hz";
        }

        void FinishDpiMeasure()
        {
            double counts = Math.Sqrt((double)sumX * sumX + (double)sumY * sumY);
            if (counts < 100)
            {
                dpiValue.Text = "Move further";
                return;
            }
            int dpi = (int)Math.Round(counts / distanceInches);
            dpiTries.Add(dpi);
            if (dpiTries.Count > 3) dpiTries.RemoveAt(0);
            double avg = dpiTries.Average();
            measuredDpi = (int)(Math.Round(avg / 50) * 50);
            dpiValue.Text = "≈ " + measuredDpi + " DPI";
            SetStatus(dpiTries.Count < 3
                ? "This try: " + dpi + " DPI. Do it " + (3 - dpiTries.Count) + " more time(s) for a more exact average."
                : "This try: " + dpi + " DPI. Average of your last 3 tries: " + (int)Math.Round(avg) + " DPI.");
            UpdateDpiInfo();
        }

        void UpdateDpiInfo()
        {
            if (effectiveLabel == null) return;
            int sp = speed.Value;
            double mult = MouseState.SpeedMultiplier[sp];
            if (measuredDpi <= 0)
            {
                effectiveLabel.Text = "Pointer speed " + sp + " multiplies your DPI by " + mult + ". Measure your DPI to see your effective DPI.";
                calcResult.Text = "measure DPI first";
                useSpeedBtn.Enabled = false;
                useSpeedBtn.BackColor = Ui.Gray;
                return;
            }
            double effective = measuredDpi * mult;
            effectiveLabel.Text = "Effective DPI: " + measuredDpi + " DPI × " + mult + " (speed " + sp + ") = " + (int)Math.Round(effective) +
                (chkPrecision.Checked ? "   (acceleration is on, so it changes with how fast you move)" : "");
            double want = effective / (double)newDpiBox.Value;
            int best = 1;
            for (int i = 1; i <= 20; i++)
                if (Math.Abs(MouseState.SpeedMultiplier[i] - want) < Math.Abs(MouseState.SpeedMultiplier[best] - want)) best = i;
            suggestedSpeed = best;
            calcResult.Text = "DPI, use speed " + best;
            bool differs = best != sp;
            useSpeedBtn.Enabled = differs;
            useSpeedBtn.BackColor = differs ? Ui.Accent : Ui.Gray;
            useSpeedBtn.Text = differs ? "Use speed " + best : "Already set";
        }

        // ---------------- More settings page

        void BuildMorePage(Panel p)
        {
            AddTitle(p, "More settings");
            hover = new SliderRow("Hover time before tooltips appear", "Quicker", "Slower", 2, 30, v => (v * 50) + " ms") { Location = new Point(0, 44) };
            dblArea = new SliderRow("Double-click area (how far apart 2 clicks can be)", "Smaller", "Bigger", 2, 30, v => v + " px") { Location = new Point(0, 140) };
            drag = new SliderRow("Drag distance (how far to move before dragging starts)", "Shorter", "Longer", 2, 30, v => v + " px") { Location = new Point(0, 236) };
            p.Controls.Add(hover);
            p.Controls.Add(dblArea);
            p.Controls.Add(drag);
            chkFocus = MakeToggle(p, "Activate a window by hovering over it", "Windows come to the front when you rest the pointer on them, without clicking.", 338);
            chkShadow = MakeToggle(p, "Pointer shadow", "Shows a small shadow under the pointer.", 394);
            chkScrollInactive = MakeToggle(p, "Scroll windows when I hover over them", "The wheel scrolls whatever window is under the pointer, even if you haven't clicked it.", 450);
        }

        static void AddTitle(Panel p, string text)
        {
            // The tab bar names the page, so this heading stays hidden (pages now sit lower and it would show under the tabs).
            p.Controls.Add(new Label { Text = text.ToUpperInvariant(), Font = Ui.PageTitle, AutoSize = true, Location = new Point(0, 0), UseMnemonic = false, Visible = false });
        }

        CheckBox MakeToggle(Panel page, string title, string desc, int y)
        {
            var c = new ToggleSwitch { Text = title, Font = Ui.Bold, Location = new Point(0, y), Size = new Size(640, 28) };
            var d = new Label { Text = desc, Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(52, y + 28), Size = new Size(600, 22), Cursor = Cursors.Hand, UseMnemonic = false };
            d.Click += delegate { if (c.Enabled) c.Checked = !c.Checked; };
            page.Controls.Add(c);
            page.Controls.Add(d);
            return c;
        }

        void BuildPointerPage(Panel p)
        {
            AddTitle(p, "Pointer");
            speed = new SliderRow("Pointer speed", "Slower", "Faster", 1, 20, v => v + " / 20") { Location = new Point(0, 48) };
            p.Controls.Add(speed);
            chkPrecision = MakeToggle(p, "Enhance pointer precision", "Mouse acceleration: quick moves go further. Turn off for steadier, more exact aiming.", 170);
            chkTrails = MakeToggle(p, "Show pointer trails", "Leaves a short trail behind the pointer so it is easier to see.", 226);
            chkVanish = MakeToggle(p, "Hide pointer while typing", "The pointer disappears while you type and comes back when you move the mouse.", 282);
            chkSonar = MakeToggle(p, "Show where the pointer is when I press Ctrl", "Circles appear around the pointer when you press and let go of the Ctrl key.", 338);
            chkSnap = MakeToggle(p, "Jump to the default button in new windows", "The pointer moves onto the OK button when a dialog box opens.", 394);
            var size = Ui.MakeButton("Pointer size and color...", new Rectangle(0, 458, 280, 44), false);
            size.Click += delegate { OpenUri("ms-settings:easeofaccess-mousepointer"); };
            p.Controls.Add(size);
        }

        void BuildClickingPage(Panel p)
        {
            AddTitle(p, "Clicking");
            dbl = new SliderRow("Double-click speed", "Slower", "Faster", 1, 15, v => (950 - 50 * v) + " ms") { Location = new Point(0, 48) };
            p.Controls.Add(dbl);
            testBox = new Label
            {
                Text = "Double-click here to test", TextAlign = ContentAlignment.MiddleCenter, Font = Ui.Bold,
                Bounds = new Rectangle(0, 166, 640, 64), BackColor = Ui.AccentLight, Cursor = Cursors.Hand
            };
            testBox.DoubleClick += delegate
            {
                testOn = !testOn;
                testBox.BackColor = testOn ? Ui.GoodBg : Ui.AccentLight;
                testBox.Text = testOn ? "It worked! Double-click again to switch it back." : "It worked! Double-click to test again.";
            };
            p.Controls.Add(testBox);
            chkSwap = MakeToggle(p, "Left-handed mode (swap buttons)", "Your right button becomes the main click. Untick it with your right button to switch back.", 252);
            chkClickLock = MakeToggle(p, "ClickLock", "Hold the button for a moment to lock it, then drag without holding. Click again to let go.", 308);
            var win = Ui.MakeButton("More Windows mouse settings...", new Rectangle(0, 458, 320, 44), false);
            win.Click += delegate { OpenUri("ms-settings:mousetouchpad"); };
            p.Controls.Add(win);
        }

        void BuildScrollingPage(Panel p)
        {
            AddTitle(p, "Scrolling");
            wheel = new SliderRow("Scroll wheel: lines per notch", "Fewer", "More", 1, 20, v => v == 1 ? "1 line" : v + " lines") { Location = new Point(0, 48) };
            hwheel = new SliderRow("Sideways scroll: characters per tilt", "Fewer", "More", 1, 20, v => v == 1 ? "1 char" : v + " chars") { Location = new Point(0, 166) };
            p.Controls.Add(wheel);
            p.Controls.Add(hwheel);
            p.Controls.Add(new Label { Text = "Try it: scroll in the box below.", Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 284), Size = new Size(640, 22) });
            var sb = new StringBuilder();
            for (int i = 1; i <= 150; i++)
                sb.AppendLine("Line " + i + "   -   scroll up and down here to feel your new setting.   " + new string('.', 60) + "   end of line " + i);
            var box = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Bounds = new Rectangle(0, 310, 640, 192), BackColor = Ui.Input, Text = sb.ToString()
            };
            p.Controls.Add(Ui.Framed(box));
        }

        // ---------------- Network section: every Ethernet and Wi-Fi adapter, set for low ping

        Label netInfo;
        Panel netList;
        Button netUndoBtn, netDefBtn, netCheckBtn, netTestBtn;
        bool netTesting;
        System.Windows.Forms.Timer netTestTimer;
        NetAdapter netTestAdapter;
        List<NetTuner.TestItem> netTestItems;
        List<NetChange> netTestSets;
        List<NetAdapter> netAdapters;
        List<NetChange> netChanges = new List<NetChange>();
        bool netBusy;
        HashSet<string> netSkip = NetTuner.LoadSkips();

        List<NetChange> NetPicked() { return netChanges.Where(c => !netSkip.Contains(c.Prop.Keyword)).ToList(); }

        void BuildNetworkPage(Panel p)
        {
            AddTitle(p, "Network adapters");
            netInfo = new Label
            {
                Text = "GearDeck looks at every network adapter in this PC (cable and Wi-Fi) and picks the best gaming setting for each one from what its driver offers.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 44), UseMnemonic = false
            };
            p.Controls.Add(netInfo);
            netTestBtn = Ui.MakeButton("Test settings", new Rectangle(0, 90, 176, 44), true);
            netUndoBtn = Ui.MakeButton("Undo my changes", new Rectangle(184, 90, 160, 44), false);
            netDefBtn = Ui.MakeButton("Windows defaults", new Rectangle(352, 90, 168, 44), false);
            netCheckBtn = Ui.MakeButton("Check again", new Rectangle(528, 90, 124, 44), false);
            netDefBtn.Click += delegate { DefaultNetwork(); };
            netTestBtn.Click += delegate { if (netTesting) StopNetTest(); else TestNetwork(); };
            netUndoBtn.Click += delegate { UndoNetwork(); };
            netCheckBtn.Click += delegate { LoadNetwork(); };
            p.Controls.AddRange(new Control[] { netTestBtn, netUndoBtn, netDefBtn, netCheckBtn });
            netList = new Panel { Location = new Point(0, 148), Size = new Size(662, 430), AutoScroll = true, BackColor = Ui.Page };
            p.Controls.Add(netList);
            netUndoBtn.Enabled = netDefBtn.Enabled = netTestBtn.Enabled = false;
        }

        // The adapter to test: the connected one (cable first), and what to try on it.
        NetAdapter NetTestTarget(out List<NetTuner.TestItem> items)
        {
            items = null;
            if (netAdapters == null) return null;
            var a = netAdapters.Where(x => x.Up).OrderBy(x => x.WiFi ? 1 : 0).FirstOrDefault();
            if (a != null) items = NetTuner.TestPlan(a, netSkip);
            return a;
        }

        // One button for everything: sets the ticked settings that a quick ping test can't judge (power saving, buffers,
        // Wi-Fi and so on) to GearDeck's pick on every adapter, then tests the ones that change ping on the adapter you use.
        void TestNetwork()
        {
            if (netBusy || netTesting) return;
            if (BlockedByGame("testing restarts your network for a moment, which would drop you from the match.")) return;
            List<NetTuner.TestItem> items;
            var a = NetTestTarget(out items);
            if (items == null) items = new List<NetTuner.TestItem>();
            var tested = new HashSet<string>(items.SelectMany(i => i.Props).Select(p => p.Keyword), StringComparer.OrdinalIgnoreCase);
            var sets = NetPicked().Where(c => !(c.Adapter == a && tested.Contains(c.Prop.Keyword))).ToList();
            if (sets.Count == 0 && items.Count == 0)
            {
                SetStatus(a == null ? "Nothing to change, and nothing to test: connect to the internet to test your adapter." : "Nothing to change or test (or you unticked it).");
                return;
            }
            int trials = items.Count > 0 ? 1 + items.Sum(i => i.Options.Count - 1) : 0, settingCount = items.Sum(i => i.Props.Count);
            int minutes = Math.Max(1, (trials * 9 + (sets.Count > 0 ? 15 : 0) + 59) / 60);
            string ask = (sets.Count > 0 ? "Set " + sets.Count + " setting" + (sets.Count == 1 ? "" : "s") : "") +
                         (sets.Count > 0 && items.Count > 0 ? " and test " : items.Count > 0 ? "Test " : "") +
                         (items.Count > 0 ? settingCount + " setting" + (settingCount == 1 ? "" : "s") + " (" + trials + " tries)" : "") + ", about " + minutes + " min? Internet drops briefly.";
            ShowConfirmBox(ask, "", "Test", () =>
            {
                if (netBusy || netTesting) return;
                // Remember how each setting was before GearDeck first touched it, so Undo can put it back.
                try
                {
                    var backup = NetTuner.LoadBackup();
                    foreach (var p in items.SelectMany(i => i.Props)) { string key = a.Name + "\t" + p.Keyword; if (!backup.ContainsKey(key)) backup[key] = p.Reg; }
                    foreach (var c in sets) { string key = c.Adapter.Name + "\t" + c.Prop.Keyword; if (!backup.ContainsKey(key)) backup[key] = c.Prop.Reg; }
                    NetTuner.SaveBackup(backup);
                }
                catch { }
                Process proc;
                bool blocked;
                string err = NetTuner.StartTest(items.Count > 0 ? a : null, items, sets, out proc, out blocked);
                if (err != null)
                {
                    // Windows won't start GearDeck.exe as admin right now: still set what doesn't need testing, the other way.
                    if (blocked && sets.Count > 0)
                    {
                        SetStatus(err);
                        RunNetChange("Setting " + sets.Count + " settings (testing needs GearDeck.exe, which Windows is blocking right now)...",
                            () => NetTuner.Apply(sets.Select(c => new KeyValuePair<NetAdapter, NetProp>(c.Adapter, c.Prop)), p => sets.First(c => c.Prop == p).ToReg),
                            sets.Count, 1);
                    }
                    else SetStatus(err);
                    return;
                }
                netTesting = netBusy = true;
                netTestAdapter = a; netTestItems = items; netTestSets = sets;
                netUndoBtn.Enabled = netDefBtn.Enabled = netCheckBtn.Enabled = false;
                netTestBtn.Text = "Stop test"; netTestBtn.Enabled = true;
                SetStatus("Testing your network settings. Leave games and downloads off until it's done.");
                if (netTestTimer == null) { netTestTimer = new System.Windows.Forms.Timer { Interval = 700 }; netTestTimer.Tick += delegate { ShowNetTest(false); }; }
                netTestShown = null;
                netTestTimer.Start();
                ShowNetTest(false);
                RunInBackground(() => { try { using (proc) proc.WaitForExit(30 * 60 * 1000); } catch { } }, () =>
                {
                    netTestTimer.Stop();
                    netTesting = netBusy = false;
                    netTestBtn.Text = "Test settings";
                    ShowNetTest(true);
                    try { File.Delete(NetTuner.StopFile); } catch { }
                });
            });
        }

        void StopNetTest()
        {
            try { Directory.CreateDirectory(Store.DataDir); File.WriteAllText(NetTuner.StopFile, "stop"); } catch { }
            netTestBtn.Enabled = false;
            netInfo.Text = "Stopping after this try, keeping the fastest found so far...";
        }

        // Shows the test as it goes (read from the file the admin copy writes), and the result at the end.
        string netTestShown;   // what the list shows now, so it's only rebuilt when the test moves on (no flicker)

        void ShowNetTest(bool finished)
        {
            string text;
            try
            {
                using (var fs = new FileStream(NetTuner.TestFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs)) text = r.ReadToEnd();
            }
            catch { text = ""; }
            if (!finished && text == netTestShown) return;
            netTestShown = finished ? null : text;
            string[] lines = text.Split('\n');
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            int total = 0, at = 0, setting = -1, setDone = -1;
            string now = null, error = null, firstScore = null, finalScore = null, firstGw = null, finalGw = null, firstNet = null, finalNet = null;
            bool stoppedEarly = false, done = false;
            var tried = new List<string[]>();
            var picked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in lines)
            {
                var f = raw.TrimEnd('\r').Split('\t');
                if (f[0] == "N" && f.Length > 1) int.TryParse(f[1], out total);
                else if (f[0] == "P" && f.Length > 1) int.TryParse(f[1], out setting);
                else if (f[0] == "Q" && f.Length > 1) int.TryParse(f[1], out setDone);
                else if (f[0] == "R" && f.Length > 3) { int.TryParse(f[1], out at); now = f[2] + "\t" + f[3]; }
                else if (f[0] == "T" && f.Length > 6) { tried.Add(f); if (firstScore == null) { firstScore = f[3]; firstGw = f[4]; firstNet = f[5]; } }
                else if (f[0] == "B" && f.Length > 2) picked[f[1]] = f[2];
                else if (f[0] == "F" && f.Length > 3) { finalScore = f[1]; finalGw = f[2]; finalNet = f[3]; }
                else if (f[0] == "S") stoppedEarly = true;
                else if (f[0] == "D") done = true;
                else if (f[0] == "E" && f.Length > 1) error = f[1];
            }
            // R, T and B lines name a try-out and a choice by number (see NetTuner.RunAdminTest)
            Func<string, NetTuner.TestItem> itemOf = s => { int i; return netTestItems != null && int.TryParse(s, out i) && i >= 0 && i < netTestItems.Count ? netTestItems[i] : null; };
            Func<NetTuner.TestItem, string, string> labelOf = (it, s) => { int i; return it != null && int.TryParse(s, out i) && i >= 0 && i < it.Labels.Count ? it.Labels[i] : s; };
            Func<string, string> ms = s => { double v; return double.TryParse(s, System.Globalization.NumberStyles.Float, inv, out v) && v >= 0 && v < 900 ? Ms(v) : "—"; };

            netList.SuspendLayout();
            foreach (Control c in netList.Controls.Cast<Control>().ToList()) c.Dispose();
            netList.Controls.Clear();
            int y = 0;
            Action<string, Font, Color, int> line = (t, font, col, h) => { netList.Controls.Add(new Label { Text = t, Font = font, ForeColor = col, Location = new Point(0, y), Size = new Size(630, h), AutoEllipsis = true, UseMnemonic = false }); y += h; };
            if (netTestSets != null && netTestSets.Count > 0)
            {
                line("Set to GearDeck's pick" + (setDone >= 0 ? " ✓" : setting >= 0 ? "  (setting...)" : ""), Ui.Bold, Ui.Text, 24);
                string names = string.Join(", ", netTestSets.Select(c => c.Prop.Display + " → " + c.ToDisp).Distinct());
                var l = new Label { Text = names, Font = Ui.Small, ForeColor = setDone >= 0 ? Ui.Accent : Ui.Muted, Location = new Point(0, y), Size = new Size(630, 60), UseMnemonic = false };
                using (var g = netList.CreateGraphics()) l.Height = Math.Min(120, (int)Math.Ceiling(g.MeasureString(names, l.Font, 630).Height) + 6);
                netList.Controls.Add(l);
                y += l.Height + 8;
            }
            if (netTestItems != null && netTestItems.Count > 0)
                line((finished ? "Tested" : "Testing") + "  ·  " + (netTestAdapter != null ? netTestAdapter.Kind + "  ·  " + netTestAdapter.Desc : ""), Ui.Bold, Ui.Text, 28);
            foreach (var grp in tried.GroupBy(t => t[1]))
            {
                var it = itemOf(grp.Key);
                if (it == null) continue;
                string pick;
                picked.TryGetValue(grp.Key, out pick);
                var parts = grp.Select(t => labelOf(it, t[2]) + " " + ms(t[4]) + (pick == t[2] ? " ✓" : ""));
                line(it.Name, Ui.Bold, Ui.Text, 24);
                line("Router ping:  " + string.Join("   ·   ", parts) + (pick == null ? "   (testing...)" : ""), Ui.Small, pick != null ? Ui.Accent : Ui.Muted, 30);
            }
            netList.ResumeLayout();

            if (!finished)
            {
                string cur = "";
                if (now != null) { var f = now.Split('\t'); var it = itemOf(f[0]); if (it != null) cur = it.Name + ": " + labelOf(it, f[1]); }
                netInfo.Text = total == 0 && setting < 0 ? "Waiting for Windows... click Yes when it asks for GearDeck."
                    : at == 0 ? "Setting " + Math.Max(0, setting) + " settings... the internet drops for a few seconds."
                    : "Try " + at + " of " + total + (cur.Length > 0 ? ":  " + cur : "") + ". The internet drops for a few seconds each time.";
                return;
            }
            if (error != null) { netInfo.Text = "The test stopped: " + error; SetStatus("Network test stopped: " + error); }
            else if (total == 0 && setting < 0) { netInfo.Text = "Nothing ran. Windows needs your OK (click Yes when it asks)."; SetStatus("Network test didn't run."); }
            else
            {
                string setText = setDone > 0 ? "Set " + setDone + " setting" + (setDone == 1 ? "" : "s") + ". " : "";
                string head = setText + (stoppedEarly ? "Stopped early: kept the fastest found so far." : total == 0 ? "Done." : done ? "Done: each tested setting is now on its fastest value (✓)." : "The test ended.");
                string gain = finalGw != null ? "  Router ping " + ms(firstGw) + " → " + ms(finalGw) + ", internet " + ms(firstNet) + " → " + ms(finalNet) + "." : "";
                netInfo.Text = head + gain + " Undo puts back what you had. Check again shows every setting.";
                SetStatus("Network test: " + head + gain);
            }
            netCheckBtn.Enabled = true;
            netUndoBtn.Enabled = NetTuner.LoadBackup().Count > 0;
            netTestBtn.Enabled = false;     // until Check again reads the adapters again
            netDefBtn.Enabled = false;
        }

        // Reads every adapter in the background, then shows what would change.
        void LoadNetwork()
        {
            if (netBusy) return;
            netBusy = true;
            netUndoBtn.Enabled = netDefBtn.Enabled = netCheckBtn.Enabled = netTestBtn.Enabled = false;
            if (netAdapters == null) netInfo.Text = "Looking at your network adapters...";
            List<NetAdapter> got = null;
            RunInBackground(() => { try { got = NetTuner.Read(); } catch { } }, () =>
            {
                netBusy = false;
                netCheckBtn.Enabled = true;
                if (got == null) { netInfo.Text = "Windows didn't answer. Click Check again."; return; }
                netAdapters = got;
                ShowNetwork();
            });
        }

        void ShowNetwork()
        {
            netChanges = new List<NetChange>();
            netList.SuspendLayout();
            foreach (Control c in netList.Controls.Cast<Control>().ToList()) c.Dispose();
            netList.Controls.Clear();
            int y = 0, good = 0;
            foreach (var a in netAdapters.OrderBy(x => x.Up ? 0 : 1).ThenBy(x => x.WiFi ? 1 : 0))
            {
                int ok;
                var plan = NetTuner.Plan(a, out ok);
                good += ok;
                netChanges.AddRange(plan);
                netList.Controls.Add(new Label
                {
                    Text = a.Kind + "  ·  " + a.Desc, Font = Ui.Bold, Location = new Point(0, y), Size = new Size(630, 26), AutoEllipsis = true, UseMnemonic = false
                });
                netList.Controls.Add(new Label
                {
                    Text = (a.Up ? "Connected at " + a.Speed : a.Status == "Disconnected" ? "Not connected" : a.Status) + "  ·  " +
                           (plan.Count == 0 ? (ok > 0 ? "all " + ok + " settings GearDeck checks are already set for gaming ✓" : "no settings GearDeck can tune on this adapter")
                                            : plan.Count + " to change, " + ok + " already right"),
                    Font = Ui.Small, ForeColor = plan.Count == 0 ? Ui.Accent : Ui.Muted, Location = new Point(0, y + 26), Size = new Size(630, 22), UseMnemonic = false
                });
                y += 54;
                foreach (var c in plan)
                {
                    string key = c.Prop.Keyword;
                    var box = new TickBox
                    {
                        Text = c.Prop.Display + ":  " + (c.Prop.Value.Length > 0 ? c.Prop.Value : "(not set)") + "  →  " + c.ToDisp,
                        Checked = !netSkip.Contains(key), Location = new Point(6, y), Size = new Size(624, 28), UseMnemonic = false, ForeColor = Ui.Text
                    };
                    box.CheckedChanged += delegate
                    {
                        if (box.Checked) netSkip.Remove(key); else netSkip.Add(key);
                        try { NetTuner.SaveSkips(netSkip); } catch { }
                        // the same setting on another adapter follows along
                        foreach (var other in netList.Controls.OfType<TickBox>()) if (other != box && (string)other.Tag == key && other.Checked != box.Checked) other.Checked = box.Checked;
                        UpdateNetCount();
                    };
                    box.Tag = key;
                    netList.Controls.Add(box);
                    netList.Controls.Add(new Label { Text = c.Why, Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(38, y + 28), Size = new Size(592, 20), UseMnemonic = false });
                    y += 54;
                }
                y += 14;
            }
            if (netAdapters.Count == 0)
                netList.Controls.Add(new Label { Text = "No Ethernet or Wi-Fi adapter found.", Location = new Point(0, 0), Size = new Size(630, 26) });
            netList.ResumeLayout();
            netUndoBtn.Enabled = NetTuner.LoadBackup().Count > 0;
            netDefBtn.Enabled = netAdapters.Any(x => NetTuner.Defaults(x).Count > 0);
            UpdateNetCount();
            var up = netAdapters.FirstOrDefault(x => x.Up);
            navButtons[4].Sub = up != null ? up.Kind + "  ·  " + up.Speed : netAdapters.Count > 0 ? "Not connected" : "No adapter found";
            navButtons[4].Dot = up != null ? 1 : 2;
            navButtons[4].Invalidate();
        }

        void UpdateNetCount()
        {
            int picked = NetPicked().Count, off = netChanges.Count - picked;
            List<NetTuner.TestItem> testable;
            int tests = NetTestTarget(out testable) != null && testable != null ? testable.Sum(i => i.Props.Count) : 0;
            netTestBtn.Enabled = !netBusy && (picked > 0 || tests > 0);
            string testText = tests > 0 ? " Test settings tries every one of the " + tests + " settings on your connected adapter and keeps the fastest." : "";
            netInfo.Text = netChanges.Count > 0 && picked == 0
                ? "Only unticked settings are left (" + off + "), so they stay as they are." + testText
                : netChanges.Count == 0
                ? "Everything GearDeck sets is already right for gaming." + testText + (netUndoBtn.Enabled ? " Undo puts back how it was." : "")
                : picked + " setting" + (picked == 1 ? "" : "s") + " ticked to change" + (off > 0 ? " (" + off + " unticked, left alone)" : "") +
                  ". Untick any you don't want." + (tests > 0 ? testText : " Test settings sets them.") + " The internet drops briefly.";
        }

        // Puts every setting GearDeck tunes back to the adapter driver's own default.
        void DefaultNetwork()
        {
            if (netBusy || netAdapters == null) return;
            var todo = netAdapters.SelectMany(a => NetTuner.Defaults(a)).ToList();
            if (todo.Count == 0) { netDefBtn.Enabled = false; SetStatus("Your network settings are already at Windows defaults."); return; }
            ShowConfirmBox("Set " + todo.Count + " network setting" + (todo.Count == 1 ? "" : "s") + " to Windows defaults? Internet drops for a few seconds.", "", "Reset", () =>
            {
            if (netBusy) return;
            RunNetChange("Setting Windows defaults...", () =>
            {
                var backup = NetTuner.LoadBackup();
                foreach (var c in todo)
                {
                    string key = c.Adapter.Name + "\t" + c.Prop.Keyword;
                    if (!backup.ContainsKey(key)) backup[key] = c.Prop.Reg;
                }
                NetTuner.SaveBackup(backup);
                return NetTuner.Apply(todo.Select(c => new KeyValuePair<NetAdapter, NetProp>(c.Adapter, c.Prop)), p => todo.First(c => c.Prop == p).ToReg);
            }, todo.Count, 2);
            });
        }

        void UndoNetwork()
        {
            if (netBusy || netAdapters == null) return;
            var backup = NetTuner.LoadBackup();
            var back = new List<KeyValuePair<NetAdapter, NetProp>>();
            foreach (var a in netAdapters)
                foreach (var p in a.Props)
                {
                    string was;
                    if (backup.TryGetValue(a.Name + "\t" + p.Keyword, out was) && was.Length > 0 && !string.Equals(was, p.Reg, StringComparison.OrdinalIgnoreCase))
                        back.Add(new KeyValuePair<NetAdapter, NetProp>(a, p));
                }
            if (back.Count == 0) { try { NetTuner.SaveBackup(new Dictionary<string, string>()); } catch { } netUndoBtn.Enabled = false; SetStatus("Nothing to undo: your network settings are as they were."); return; }
            ShowConfirmBox("Put " + back.Count + " network setting" + (back.Count == 1 ? "" : "s") + " back? Internet drops for a few seconds.", "", "Undo", () =>
            {
                if (netBusy) return;
                RunNetChange("Putting your settings back...", () => NetTuner.Apply(back, p =>
                {
                    var kv = back.First(x => x.Value == p);
                    return backup[kv.Key.Name + "\t" + p.Keyword];
                }), back.Count, 0);
            });
        }

        // Runs a change in the background, reads everything again and says how it went.
        void RunNetChange(string busyText, Func<string> work, int count, int mode)
        {
            if (BlockedByGame("changing network settings restarts your network for a moment.")) { LoadNetwork(); return; }
            netBusy = true;
            netUndoBtn.Enabled = netDefBtn.Enabled = netCheckBtn.Enabled = netTestBtn.Enabled = false;
            netInfo.Text = busyText + " Click Yes when Windows asks.";
            SetStatus(busyText + " Click Yes when Windows asks for GearDeck.");
            string err = null;
            List<NetAdapter> after = null;
            RunInBackground(() =>
            {
                try { err = work(); } catch (Exception ex) { err = "Couldn't change the settings: " + ex.Message; }
                if (err == null) { Thread.Sleep(1500); try { after = NetTuner.Read(); } catch { } }
            }, () =>
            {
                netBusy = false;
                netCheckBtn.Enabled = true;
                if (err != null) { SetStatus(err); if (netAdapters != null) ShowNetwork(); return; }
                if (after != null) netAdapters = after;
                if (netAdapters != null) ShowNetwork();
                if (mode == 2)
                {
                    int left = netAdapters == null ? 0 : netAdapters.Sum(a => NetTuner.Defaults(a).Count);
                    SetStatus(left == 0 ? "Network settings are at Windows defaults: " + count + " changed." : (count - left) + " of " + count + " settings went back to default. The adapter refused the rest.");
                }
                else if (mode == 0)
                {
                    // Forget only what really went back.
                    int left = 0;
                    try
                    {
                        var backup = NetTuner.LoadBackup();
                        if (after != null)
                            foreach (var a in after)
                                foreach (var p in a.Props)
                                {
                                    string key = a.Name + "\t" + p.Keyword, was;
                                    if (backup.TryGetValue(key, out was) && string.Equals(was, p.Reg, StringComparison.OrdinalIgnoreCase)) backup.Remove(key);
                                }
                        left = backup.Count;
                        NetTuner.SaveBackup(backup);
                    }
                    catch { }
                    netUndoBtn.Enabled = left > 0;
                    SetStatus(left == 0 ? "Your network settings are back the way they were." : left + " settings didn't go back. Click Undo again.");
                }
                else
                {
                    int left = NetPicked().Count;
                    SetStatus(left == 0 ? "Network settings set: " + (count == 1 ? "1 setting" : "all " + count + " settings") + " changed (without testing)." : (count - left) + " of " + count + " settings changed. The adapter refused the rest.");
                }
            });
        }

        // ---------------- Input delay section: how much delay each device adds, measured live while it's switched on

        CheckBox delaySwitch;
        Label delayHint;
        SmoothLabel delayTotal;
        SmoothLabel[] dlName = new SmoothLabel[5], dlValue = new SmoothLabel[5], dlDetail = new SmoothLabel[5];
        volatile bool delayOn, delayWindowOpen;
        System.Windows.Forms.Timer delayTimer;
        Thread delayThread;
        int kbReadHz; bool kbReadDone, kbReadAsked;
        // mouse: reports counted in tenth-of-a-second buckets while it moves
        long dlBucket = -10; int dlCount; double dlMouseLast = -1e9, dlMouseHz;
        readonly List<double> dlMouseRates = new List<double>();
        // controller (filled by the worker thread)
        double dlPadHz; long dlPadAt; uint dlPsPacket; DateTime dlPsAt = DateTime.MinValue;
        // network ping (filled by the worker thread; lock dlLock)
        readonly object dlLock = new object();
        readonly List<double> dlGw = new List<double>(), dlNet = new List<double>();
        int dlGwSent, dlGwLost, dlNetSent, dlNetLost;
        static readonly int[] CommonHz = { 125, 250, 500, 1000, 2000, 4000, 8000 };

        // ---------------- Optimization: Windows settings that make games run smoother

        CheckBox[] optSwitches;
        Label[] optStates;
        Label optInfo;
        Button optBestBtn, optUndoBtn;
        bool optFilling, optBusy;

        void BuildOptPage(Panel p)
        {
            AddTitle(p, "Optimization");
            optInfo = new Label
            {
                Text = "Windows settings that make games run smoother. Each one changes right away; restart your game to feel it.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 44), Size = new Size(650, 22), UseMnemonic = false
            };
            p.Controls.Add(optInfo);
            int n = WinOpt.Items.Length;
            optSwitches = new CheckBox[n];
            optStates = new Label[n];
            // The settings scroll in their own list, so the buttons below always stay in view.
            var list = new Panel { Location = new Point(0, 72), Size = new Size(662, 412), AutoScroll = true, BackColor = Ui.Page };
            p.Controls.Add(list);
            for (int i = 0; i < n; i++)
            {
                var it = WinOpt.Items[i];
                int y = 4 + i * 58;
                var sw = MakeToggle(list, it.Name, it.Desc, y);
                sw.Size = new Size(480, 28);
                list.Controls[list.Controls.Count - 1].Width = 580;   // the description: fits beside the scroll bar
                var st = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(480, y + 4), Size = new Size(150, 22), TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };
                list.Controls.Add(st);
                optSwitches[i] = sw; optStates[i] = st;
                sw.CheckedChanged += delegate
                {
                    if (optFilling || optBusy) return;
                    bool on = sw.Checked;
                    RunOpt(() => WinOpt.Change(it, on), it.Name + (on ? " on." : " off.") + " Restart your game to feel it.");
                };
            }
            int by = 492;
            optBestBtn = Ui.MakeButton("Best for games", new Rectangle(0, by, 170, 44), true);
            optBestBtn.Click += delegate
            {
                var todo = WinOpt.Items.Where((it, i) => optSwitches[i].Enabled && optSwitches[i].Checked != it.Best).ToList();
                if (todo.Count == 0) { SetStatus("Everything here is already set for games."); return; }
                RunOpt(() => { foreach (var it in todo) WinOpt.Change(it, it.Best); },
                    todo.Count + " setting" + (todo.Count == 1 ? "" : "s") + " set for games. Restart your game to feel it. Undo puts back what you had.");
            };
            optUndoBtn = Ui.MakeButton("Undo my changes", new Rectangle(178, by, 158, 44), false);
            optUndoBtn.Click += delegate
            {
                int count = 0;
                RunOpt(() => { count = WinOpt.Undo(); }, null, () => SetStatus(count == 0 ? "Nothing to undo." : "Put back " + count + " setting" + (count == 1 ? "" : "s") + " the way you had them."));
            };
            var gfx = Ui.MakeButton("Graphics settings...", new Rectangle(344, by, 160, 44), false);
            gfx.Click += delegate { try { Process.Start("ms-settings:display-advancedgraphics"); } catch { } };
            var startup = Ui.MakeButton("Startup apps...", new Rectangle(512, by, 138, 44), false);
            startup.Click += delegate { try { Process.Start("ms-settings:startupapps"); } catch { } };
            p.Controls.AddRange(new Control[] { optBestBtn, optUndoBtn, gfx, startup });
            p.Controls.Add(new Label
            {
                Text = "Graphics settings: GPU scheduling and which graphics card each game uses (they need a restart). Startup apps: turn off apps you don't need running.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, by + 52), Size = new Size(650, 38), UseMnemonic = false
            });
        }

        // Runs a change in the background (powercfg can take a moment), then shows every setting again.
        void RunOpt(Action work, string done, Action after = null)
        {
            if (optBusy) return;
            optBusy = true;
            optBestBtn.Enabled = optUndoBtn.Enabled = false;
            foreach (var s in optSwitches) s.Enabled = false;
            string err = null;
            RunInBackground(() => { try { work(); } catch (Exception ex) { err = ex.Message; } }, () =>
            {
                optBusy = false;
                if (err != null) SetStatus("Couldn't change it: " + err);
                else if (done != null) SetStatus(done);
                if (after != null && err == null) after();
                // Pointer precision and the key shortcuts are on the Mouse and Keyboard pages too: show them as they are now.
                try { baseline = MouseState.ReadFromWindows().Normalized(); ShowState(baseline); } catch { }
                RefreshOpt();
            });
        }

        // Reads each setting (in the background) and shows it.
        void RefreshOpt()
        {
            if (optBusy) return;
            optBusy = true;
            optBestBtn.Enabled = optUndoBtn.Enabled = false;   // until every setting has been read
            var items = WinOpt.Items;
            var state = new bool?[items.Length];
            int backed = 0;
            RunInBackground(() =>
            {
                for (int i = 0; i < items.Length; i++) { try { state[i] = items[i].Get(); } catch { state[i] = null; } }
                backed = WinOpt.LoadBackup().Count;
            }, () =>
            {
                optBusy = false;
                optFilling = true;
                int good = 0, have = 0;
                for (int i = 0; i < items.Length; i++)
                {
                    bool? s = state[i];
                    optSwitches[i].Enabled = s != null;
                    optSwitches[i].Checked = s == true;
                    bool best = s != null && s.Value == items[i].Best;
                    if (s != null) { have++; if (best) good++; }
                    optStates[i].Text = s == null ? "not on this PC" : best ? "best for games ✓" : "best: " + (items[i].Best ? "on" : "off");
                    optStates[i].ForeColor = best ? Ui.Accent : Ui.Muted;
                }
                optFilling = false;
                optBestBtn.Enabled = good < have;
                optUndoBtn.Enabled = backed > 0;
                optInfo.Text = good == have ? "Everything here is set for games ✓. Restart a game after a change to feel it."
                    : (have - good) + " of " + have + " could be better for games. Click Best for games, or flip them one by one.";
            });
        }

        // ---- Game profiles (Network): high network priority for each game, kept by Windows
        CheckBox[] gnSwitches;
        Label[] gnStates;
        Label gnInfo;
        Button gnSaveBtn, gnMineBtn, gnOffBtn;
        HashSet<string> gnActive = new HashSet<string>();
        bool[] gnInstalled, gnRunning;
        bool gnFilling, gnBusy, gnChecking;
        System.Windows.Forms.Timer gnTimer;

        void BuildGamesPage(Panel p)
        {
            AddTitle(p, "Game profiles");
            gnInfo = new Label
            {
                Text = "Pick your games and click Save. Windows gives them top network priority, also after a restart.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 40), Size = new Size(650, 36), UseMnemonic = false
            };
            p.Controls.Add(gnInfo);
            var games = GameNet.Games;
            int n = games.Length;
            gnSwitches = new CheckBox[n];
            gnStates = new Label[n];
            gnInstalled = new bool[n];
            gnRunning = new bool[n];
            // While this page is open, check every 3 seconds which game is running.
            gnTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            gnTimer.Tick += delegate
            {
                if (curPage != PageGames || !Visible || WindowState == FormWindowState.Minimized) { gnTimer.Stop(); return; }
                if (gnChecking || gnBusy) return;
                gnChecking = true;
                var run = new bool[n];
                RunInBackground(() => { for (int i = 0; i < n; i++) { try { run[i] = GameNet.Running(GameNet.Games[i]); } catch { } } },
                    () => { gnChecking = false; gnRunning = run; ShowGamesState(); });
            };
            var list = new Panel { Location = new Point(0, 80), Size = new Size(662, 404), AutoScroll = true, BackColor = Ui.Page };
            p.Controls.Add(list);
            for (int i = 0; i < n; i++)
            {
                var g = games[i];
                int y = 4 + i * 58;
                var sw = MakeToggle(list, g.Name, string.Join(", ", g.Exes), y);
                sw.Size = new Size(480, 28);
                list.Controls[list.Controls.Count - 1].Width = 580;
                var st = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(480, y + 4), Size = new Size(150, 22), TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };
                list.Controls.Add(st);
                gnSwitches[i] = sw; gnStates[i] = st;
                sw.CheckedChanged += delegate { if (!gnFilling) ShowGamesState(); };
            }
            int by = 492;
            gnSaveBtn = Ui.MakeButton("Save", new Rectangle(0, by, 150, 44), true);
            gnSaveBtn.Click += delegate
            {
                var chosen = games.Where((g, i) => gnSwitches[i].Checked).ToList();
                RunGames(() => GameNet.Save(chosen),
                    chosen.Count == 0 ? "Game profiles are off." : chosen.Count + " game" + (chosen.Count == 1 ? "" : "s") + " now get top network priority, also after a restart.");
            };
            gnMineBtn = Ui.MakeButton("Pick my games", new Rectangle(158, by, 170, 44), false);
            gnMineBtn.Click += delegate
            {
                gnFilling = true;
                for (int i = 0; i < n; i++) if (gnInstalled[i]) gnSwitches[i].Checked = true;
                gnFilling = false;
                ShowGamesState();
            };
            gnOffBtn = Ui.MakeButton("Turn all off", new Rectangle(336, by, 150, 44), false);
            gnOffBtn.Click += delegate
            {
                gnFilling = true;
                foreach (var s in gnSwitches) s.Checked = false;
                gnFilling = false;
                ShowGamesState();
            };
            p.Controls.AddRange(new Control[] { gnSaveBtn, gnMineBtn, gnOffBtn });
            p.Controls.Add(new Label
            {
                Text = "It marks the game's traffic as urgent (DSCP 46). It helps most when your router uses QoS. Saving needs your OK (admin).",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, by + 52), Size = new Size(650, 38), UseMnemonic = false
            });
        }

        void RunGames(Func<string> work, string done)
        {
            if (gnBusy) return;
            gnBusy = true;
            gnSaveBtn.Enabled = gnMineBtn.Enabled = gnOffBtn.Enabled = false;
            SetStatus("Saving... Windows will ask for your OK.");
            string err = null;
            RunInBackground(() => { try { err = work(); } catch (Exception ex) { err = ex.Message; } }, () =>
            {
                gnBusy = false;
                gnMineBtn.Enabled = gnOffBtn.Enabled = true;
                SetStatus(err ?? done);
                RefreshGames();
            });
        }

        // Reads which games have priority now (and which are installed), then shows it.
        void RefreshGames()
        {
            if (gnBusy) return;
            gnBusy = true;
            gnSaveBtn.Enabled = false;
            var games = GameNet.Games;
            var inst = new bool[games.Length];
            var run = new bool[games.Length];
            HashSet<string> active = null;
            gnTimer.Start();
            RunInBackground(() =>
            {
                for (int i = 0; i < games.Length; i++) { try { inst[i] = GameNet.Installed(games[i]); run[i] = GameNet.Running(games[i]); } catch { } }
                try { active = GameNet.Active(); } catch { active = new HashSet<string>(); }
            }, () =>
            {
                gnBusy = false;
                gnActive = active;
                gnInstalled = inst;
                gnRunning = run;
                gnFilling = true;
                for (int i = 0; i < games.Length; i++) gnSwitches[i].Checked = active.Contains(games[i].Key);
                gnFilling = false;
                ShowGamesState();
            });
        }

        void ShowGamesState()
        {
            var games = GameNet.Games;
            bool changed = false;
            int on = 0;
            for (int i = 0; i < games.Length; i++)
            {
                bool now = gnActive.Contains(games[i].Key), want = gnSwitches[i].Checked;
                if (now != want) changed = true;
                if (now) on++;
                bool open = gnRunning != null && i < gnRunning.Length && gnRunning[i];
                gnStates[i].Text = now != want ? "not saved" : open ? (now ? "open · priority ✓" : "open · not on") : now ? "top priority ✓" : gnInstalled[i] ? "installed" : "not found";
                gnStates[i].ForeColor = now == want && now ? Ui.Accent : Ui.Muted;
            }
            gnSaveBtn.Enabled = changed && !gnBusy;
            // The game that's open right now, if any.
            int playing = -1;
            for (int i = 0; i < games.Length && gnRunning != null && i < gnRunning.Length; i++) if (gnRunning[i]) { playing = i; break; }
            gnInfo.Text = changed ? "Click Save to keep your changes. Windows will ask for your OK."
                : playing >= 0 ? games[playing].Name + " is open" + (gnActive.Contains(games[playing].Key) ? ": its traffic has top priority right now ✓" : ". Turn it on and Save to give it priority.")
                : on == 0 ? "Pick your games and click Save. Windows gives them top network priority, also after a restart."
                : on + " game" + (on == 1 ? " has" : "s have") + " top network priority, also after a restart (GearDeck can be closed).";
        }

        void BuildDelayPage(Panel p)
        {
            AddTitle(p, "Input delay");
            p.Controls.Add(new Label
            {
                Text = "Shows how much delay each device adds before your PC gets what you do. Turn it on, then use your gear with this window open: move the mouse, move the controller sticks.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 40), UseMnemonic = false
            });
            delaySwitch = MakeToggle(p, "Check input delay", "Off: nothing is measured. On: GearDeck measures live while its window is open.", 84);
            delaySwitch.Checked = Store.DelayCheck;
            delaySwitch.CheckedChanged += delegate
            {
                try { Store.DelayCheck = delaySwitch.Checked; } catch { }
                if (delaySwitch.Checked) StartDelay(); else StopDelay();
                SetStatus(delaySwitch.Checked ? "Input delay check is on. Move your mouse and controller sticks to measure them." : "Input delay check is off. Nothing is being measured.");
            };
            string[] names = { "Mouse", "Keyboard", "Controller", "Display", "Network (ping)" };
            for (int i = 0; i < 5; i++)
            {
                int y = 152 + i * 72;
                dlName[i] = new SmoothLabel { Text = names[i], Font = Ui.Bold, Location = new Point(0, y), Size = new Size(420, 26), AutoEllipsis = true, UseMnemonic = false };
                dlValue[i] = new SmoothLabel { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(420, y), Size = new Size(230, 26), TextAlign = ContentAlignment.TopRight, UseMnemonic = false };
                dlDetail[i] = new SmoothLabel { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, y + 26), Size = new Size(650, 40), UseMnemonic = false };
                p.Controls.AddRange(new Control[] { dlName[i], dlValue[i], dlDetail[i] });
            }
            delayTotal = new SmoothLabel { Font = Ui.Bold, Location = new Point(0, 516), Size = new Size(650, 26), UseMnemonic = false };
            delayHint = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 542), Size = new Size(650, 40), UseMnemonic = false,
                Text = "Each number is the average delay that part adds (half the time between two readings). Games and Windows add their own on top." };
            p.Controls.Add(delayTotal); p.Controls.Add(delayHint);
            delayTimer = new System.Windows.Forms.Timer { Interval = 300 };
            delayTimer.Tick += delegate { UpdateDelay(); };
            FormClosed += delegate { delayOn = false; };
            if (delaySwitch.Checked) StartDelay(); else ShowDelayOff();
        }

        void StartDelay()
        {
            delayOn = true;
            delayWindowOpen = true;
            lock (dlLock) { dlGw.Clear(); dlNet.Clear(); dlGwSent = dlGwLost = dlNetSent = dlNetLost = 0; }
            dlMouseRates.Clear(); dlMouseHz = 0; dlPadHz = 0; dlPsAt = DateTime.MinValue;
            if (delayThread == null || !delayThread.IsAlive)
            {
                delayThread = new Thread(DelayWorker) { IsBackground = true, Name = "InputDelay" };
                delayThread.Start();
            }
            delayTimer.Start();
            UpdateDelay();
        }

        void StopDelay()
        {
            delayOn = false;
            delayTimer.Stop();
            ShowDelayOff();
        }

        void ShowDelayOff()
        {
            for (int i = 0; i < 5; i++) { dlValue[i].Text = "Off"; dlValue[i].ForeColor = Ui.Muted; }
            dlDetail[0].Text = dlDetail[1].Text = dlDetail[2].Text = dlDetail[3].Text = dlDetail[4].Text = "";
            delayTotal.Text = "Turn on \"Check input delay\" to measure.";
            SetDelaySub("Off", 0);
        }

        void SetDelaySub(string sub, int dot)
        {
            if (navButtons == null || navButtons.Length < 7) return;
            if (navButtons[5].Sub != sub || navButtons[5].Dot != dot) { navButtons[5].Sub = sub; navButtons[5].Dot = dot; navButtons[5].Invalidate(); }
        }

        // Called for every movement report of the mouse in use (only while the check is on).
        void DelayMouseReport()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            long b = (long)(now / 100);
            if (b != dlBucket)
            {
                if (b == dlBucket + 1 && dlCount > 1)
                {
                    dlMouseRates.Add(dlCount * 10.0);
                    if (dlMouseRates.Count > 30) dlMouseRates.RemoveAt(0);
                }
                dlBucket = b; dlCount = 0;
            }
            dlCount++;
            dlMouseLast = now;
        }

        static int SnapHz(double hz)
        {
            int n = CommonHz.OrderBy(c => Math.Abs(c - hz)).First();
            return Math.Abs(n - hz) / n < 0.15 ? n : (int)Math.Round(hz);
        }

        static string Ms(double ms) { return ms < 0.995 ? ms.ToString("0.00") + " ms" : ms < 9.95 ? ms.ToString("0.0") + " ms" : Math.Round(ms) + " ms"; }

        static double Percentile(List<double> v, double q)
        {
            if (v.Count == 0) return 0;
            var s = v.OrderBy(x => x).ToList();
            return s[Math.Min(s.Count - 1, (int)(q * s.Count))];
        }

        void UpdateDelay()
        {
            if (!delayOn) return;
            delayWindowOpen = Visible && WindowState != FormWindowState.Minimized;
            // Ask the keyboard for its rate once the window is up (asked earlier, the answer can't arrive).
            if (!kbReadAsked && IsHandleCreated) { kbReadAsked = true; if (!kbReadDone) RefreshKeyboardRate(1, r => { }); }
            double now = clock.Elapsed.TotalMilliseconds, total = 0;
            bool any = false;

            // Mouse
            string mouseName = logi != null ? logi.ToString() : activeMouseName ?? (devs != null ? devs.Mouse : null);
            dlName[0].Text = "Mouse" + (mouseName != null ? "  ·  " + mouseName : "");
            if (dlMouseRates.Count >= 3) dlMouseHz = Percentile(dlMouseRates, 0.75);
            bool moving = now - dlMouseLast < 1500;
            if (dlMouseHz >= 50)
            {
                int hz = SnapHz(dlMouseHz);
                double avg = 500.0 / hz;
                dlValue[0].Text = Ms(avg); dlValue[0].ForeColor = Ui.Accent;
                dlDetail[0].Text = hz + " Hz: a new reading every " + Ms(1000.0 / hz) + "." + (moving ? "" : " Move the mouse to measure again.") +
                    (hz < 1000 ? " Raise the polling rate on Mouse > DPI & Hz for less delay." : "");
                total += avg; any = true;
            }
            else { dlValue[0].Text = "Move it"; dlValue[0].ForeColor = Ui.Muted; dlDetail[0].Text = "Move your mouse in fast circles over this window."; }

            // Keyboard: its own polling rate, when GearDeck can read it
            dlName[1].Text = "Keyboard" + (devs != null && devs.Keyboard != null ? "  ·  " + devs.Keyboard : "");
            if (kbReadHz > 0)
            {
                dlValue[1].Text = Ms(500.0 / kbReadHz); dlValue[1].ForeColor = Ui.Accent;
                dlDetail[1].Text = "Read from the keyboard: " + kbReadHz + " Hz, a new reading every " + Ms(1000.0 / kbReadHz) + "." + (kbReadHz < 1000 ? " Raise it on Keyboard > Settings." : "");
            }
            else
            {
                dlValue[1].Text = kbReadDone ? "≈ 0.50 ms" : "Checking..."; dlValue[1].ForeColor = Ui.Muted;
                dlDetail[1].Text = kbReadDone ? "GearDeck can't read this keyboard's rate. Most keyboards send 1000 readings a second (about 0.5 ms)." : "";
            }

            // Controller
            dlName[2].Text = "Controller" + (devs != null && devs.Controller != null ? "  ·  " + devs.Controller : "");
            if (psLive != null && psLive.Alive)
            {
                uint pk = psLive.State.Packet;
                var t = DateTime.Now;
                double secs = (t - dlPsAt).TotalSeconds;
                if (dlPsAt != DateTime.MinValue && secs > 0.5 && pk >= dlPsPacket) { double r = (pk - dlPsPacket) / secs; if (r >= 50) { dlPadHz = r; dlPadAt = Environment.TickCount; } }
                if (dlPsAt == DateTime.MinValue || secs > 0.5) { dlPsPacket = pk; dlPsAt = t; }
            }
            if (devs != null && devs.Controller == null) dlPadHz = 0;   // unplugged: forget the old reading
            double padHz = dlPadHz;
            if (padHz >= 50)
            {
                int hz = SnapHz(padHz);
                dlValue[2].Text = Ms(500.0 / hz); dlValue[2].ForeColor = Ui.Accent;
                dlDetail[2].Text = hz + " Hz: a new reading every " + Ms(1000.0 / hz) + "." + (Environment.TickCount - dlPadAt > 4000 ? " Move the sticks to measure again." : "");
            }
            else if (devs != null && devs.Controller != null) { dlValue[2].Text = "Move sticks"; dlValue[2].ForeColor = Ui.Muted; dlDetail[2].Text = "Spin both sticks for a second to measure."; }
            else { dlValue[2].Text = "Not connected"; dlValue[2].ForeColor = Ui.Muted; dlDetail[2].Text = "Plug in or turn on a controller."; }

            // Display: half a frame on average at the current refresh rate
            Displays.Info m = null;
            try { var all = monList != null && monList.Count > 0 ? monList : Displays.All(); int here = MonHere(); if (here >= 0 && here < all.Count) m = all[here]; } catch { }
            if (m != null && m.Hz > 0)
            {
                dlName[3].Text = "Display" + (m.Monitor != null ? "  ·  " + m.Monitor : "");
                double avg = 500.0 / m.Hz;
                dlValue[3].Text = Ms(avg); dlValue[3].ForeColor = Ui.Accent;
                dlDetail[3].Text = m.Hz + " Hz: a new frame every " + Ms(1000.0 / m.Hz) + "." + (m.MaxHz > m.Hz + 1 ? " It can do " + m.MaxHz + " Hz: set it on Monitor > Settings." : "");
                total += avg; any = true;
            }
            else { dlValue[3].Text = "—"; dlDetail[3].Text = "Couldn't read this display."; }

            // Network
            double gw, net, gwJit, netJit; int gwLoss, netLoss;
            lock (dlLock)
            {
                gw = dlGw.Count > 0 ? dlGw.Average() : -1; net = dlNet.Count > 0 ? dlNet.Average() : -1;
                gwJit = Jitter(dlGw); netJit = Jitter(dlNet);
                gwLoss = dlGwSent > 0 ? dlGwLost * 100 / dlGwSent : 0; netLoss = dlNetSent > 0 ? dlNetLost * 100 / dlNetSent : 0;
            }
            if (net >= 0)
            {
                dlValue[4].Text = Ms(net); dlValue[4].ForeColor = Ui.Accent;
                dlDetail[4].Text = "Internet " + Ms(net) + " (jitter " + Ms(netJit) + (netLoss > 0 ? ", " + netLoss + "% lost" : "") + ")" +
                    (gw >= 0 ? "  ·  router " + Ms(gw) + " (jitter " + Ms(gwJit) + (gwLoss > 0 ? ", " + gwLoss + "% lost" : "") + ")" : "") + ". Lower jitter means steadier aim online.";
            }
            else { dlValue[4].Text = dlNetSent > 2 ? "No answer" : "Measuring..."; dlValue[4].ForeColor = Ui.Muted; dlDetail[4].Text = dlNetSent > 2 ? "The internet didn't answer. Check your connection." : ""; }

            delayTotal.Text = any ? "Mouse to screen: about " + Ms(total) + " added by your mouse and display on average." : "Move your mouse to measure.";
            SetDelaySub("On" + (any ? "  ·  " + Ms(total) : ""), 1);
        }

        static double Jitter(List<double> v)
        {
            if (v.Count < 2) return 0;
            double s = 0;
            for (int i = 1; i < v.Count; i++) s += Math.Abs(v[i] - v[i - 1]);
            return s / (v.Count - 1);
        }

        // Background work while the check is on: controller readings (in short bursts while the sticks move) and pings.
        void DelayWorker()
        {
            try { DelayLoop(); } catch { }   // never let this thread take GearDeck down
        }

        void DelayLoop()
        {
            int slot = -1, nextFind = 0, nextPing = 0, nextBurst = 0, nextGameCheck = 0;
            bool gameOpen = false;   // while a game is open, GearDeck leaves the controller alone
            var lastPad = new Pad.Gamepad();
            System.Net.IPAddress gateway = null; int nextGw = 0;
            using (var ping = new System.Net.NetworkInformation.Ping())
                while (delayOn)
                {
                    try
                    {
                        if (!delayWindowOpen) { Thread.Sleep(250); continue; }
                        int now = Environment.TickCount;
                        if (now - nextGameCheck >= 0) { gameOpen = GameNet.OpenGame() != null; nextGameCheck = now + 5000; if (gameOpen) slot = -1; }
                        if (!gameOpen && slot < 0 && now - nextFind >= 0)
                        {
                            nextFind = now + 2000;
                            for (int i = 0; i < 4 && slot < 0; i++) { Pad.State s0; if (Pad.GetState(i, out s0) == 0) { slot = i; lastPad = s0.Pad; } }
                        }
                        if (slot >= 0 && !gameOpen)
                        {
                            Pad.State s;
                            if (Pad.GetState(slot, out s) != 0) slot = -1;
                            else
                            {
                                // Measure only while you really move it (some controllers send readings even when still),
                                // in a short burst at most every 3 seconds, so the rest of the PC isn't slowed down.
                                var g = s.Pad;
                                bool moved = g.Buttons != lastPad.Buttons || Math.Abs(g.LX - lastPad.LX) > 1500 || Math.Abs(g.LY - lastPad.LY) > 1500 ||
                                             Math.Abs(g.RX - lastPad.RX) > 1500 || Math.Abs(g.RY - lastPad.RY) > 1500 || Math.Abs(g.LT - lastPad.LT) > 10 || Math.Abs(g.RT - lastPad.RT) > 10;
                                lastPad = g;
                                if (moved && now - nextBurst >= 0)
                                {
                                    var windows = new List<double>();
                                    int calls;
                                    Pad.MeasureChanges(slot, 500, windows, out calls);
                                    double r = Percentile(windows, 0.75);
                                    if (r >= 50) { dlPadHz = r; dlPadAt = Environment.TickCount; }
                                    nextBurst = Environment.TickCount + 3000;
                                    if (Pad.GetState(slot, out s) == 0) lastPad = s.Pad;
                                }
                            }
                        }
                        if (now - nextPing >= 0)
                        {
                            nextPing = now + 1000;
                            if (gateway == null || now - nextGw >= 0) { gateway = FindGateway(); nextGw = now + 15000; }
                            if (gateway != null) DelayPing(ping, gateway, 500, dlGw, ref dlGwSent, ref dlGwLost);
                            DelayPing(ping, System.Net.IPAddress.Parse("1.1.1.1"), 1000, dlNet, ref dlNetSent, ref dlNetLost);
                        }
                        Thread.Sleep(5);
                    }
                    catch { Thread.Sleep(500); }
                }
        }

        void DelayPing(System.Net.NetworkInformation.Ping ping, System.Net.IPAddress ip, int timeout, List<double> into, ref int sent, ref int lost)
        {
            var sw = Stopwatch.StartNew();
            System.Net.NetworkInformation.PingReply r = null;
            try { r = ping.Send(ip, timeout); } catch { }
            double ms = sw.Elapsed.TotalMilliseconds;
            lock (dlLock)
            {
                sent++;
                if (r == null || r.Status != System.Net.NetworkInformation.IPStatus.Success) { lost++; return; }
                // Windows rounds the reply time to whole milliseconds: on a fast link the stopwatch is closer.
                into.Add(r.RoundtripTime <= 1 ? Math.Min(ms, 1.0) : r.RoundtripTime);
                if (into.Count > 30) into.RemoveAt(0);
                if (sent > 60) { sent = 30; lost = lost / 2; }
            }
        }

        // The router of the connection Windows uses (the first adapter that's up and has one).
        static System.Net.IPAddress FindGateway()
        {
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    foreach (var g in ni.GetIPProperties().GatewayAddresses)
                        if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)) return g.Address;
                }
            }
            catch { }
            return null;
        }

        // ---------------- Layout tab (next to App): where the sidebar is, how it looks, which sections it shows, where GearDeck opens

        bool navRight = Store.NavRight, navCompact = Store.NavCompact;
        int navHidden = Store.NavHidden;
        const int NavCompactWidth = 68;
        readonly ToolTip navTips = new ToolTip();
        Button[] layoutSideBtns, layoutStyleBtns, layoutShowBtns, layoutStartBtns;
        static readonly string[] SectionNames = { "Mouse", "Keyboard", "Controller", "Monitor", "Network", "Input delay" };

        // Sections 0-5 (Mouse, Keyboard, Controller, Monitor, Network, Input delay) can be hidden; App (6) always shows.
        bool GroupHidden(int g) { return g >= 0 && g < SectionNames.Length && ((navHidden >> g) & 1) != 0; }

        int FirstShownPage()
        {
            for (int g = 0; g < Groups.Length; g++) if (!GroupHidden(g)) return PageForGroup(g);
            return PageApp;
        }

        // Puts the sidebar buttons in place for the chosen style and sections, then lays the window out again.
        void ApplyNavLayout(bool relayout)
        {
            int y = 70;
            for (int i = 0; i < navButtons.Length; i++)
            {
                var b = navButtons[i];
                bool show = !GroupHidden(i);
                b.Visible = show;
                b.Compact = navCompact;
                navTips.SetToolTip(b, navCompact ? b.Text : null);
                if (!show) continue;
                Place(b, navCompact ? new Rectangle(10, y, 48, 48) : new Rectangle(12, y, 186, 54));
                y += navCompact ? 56 : 58;
                b.Invalidate();
            }
            navTitle.Visible = !navCompact;
            if (!relayout) return;
            ApplyLayout();
            Invalidate(true);
            if (GroupHidden(GroupOf(curPage))) SelectPage(curPage);   // moves to a section that shows
        }

        void BuildLayoutPage(Panel p)
        {
            AddTitle(p, "Layout");
            p.Controls.Add(new Label { Text = "Change how GearDeck's window is laid out. Changes show right away and are saved.", Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 46), Size = new Size(650, 22) });

            p.Controls.Add(new Label { Text = "Sidebar side", Font = Ui.Bold, Location = new Point(0, 84), Size = new Size(300, 26) });
            layoutSideBtns = new Button[2];
            for (int i = 0; i < 2; i++)
            {
                bool right = i == 1;
                var b = Ui.MakeButton(right ? "Right" : "Left", new Rectangle(i * 172, 114, 160, 42), false);
                b.Click += delegate { navRight = right; try { Store.NavRight = right; } catch { } ApplyNavLayout(true); UpdateLayoutButtons(); SetStatus("Sidebar moved to the " + (right ? "right" : "left") + " - saved."); };
                layoutSideBtns[i] = b; p.Controls.Add(b);
            }

            p.Controls.Add(new Label { Text = "Sidebar style", Font = Ui.Bold, Location = new Point(0, 174), Size = new Size(300, 26) });
            layoutStyleBtns = new Button[2];
            for (int i = 0; i < 2; i++)
            {
                bool compact = i == 1;
                var b = Ui.MakeButton(compact ? "Compact (icons only)" : "Full (names and devices)", new Rectangle(i * 222, 204, 210, 42), false);
                b.Click += delegate { navCompact = compact; try { Store.NavCompact = compact; } catch { } ApplyNavLayout(true); UpdateLayoutButtons(); SetStatus((compact ? "Compact sidebar: point at an icon to see its name" : "Full sidebar") + " - saved."); };
                layoutStyleBtns[i] = b; p.Controls.Add(b);
            }

            p.Controls.Add(new Label { Text = "Show in the sidebar", Font = Ui.Bold, Location = new Point(0, 264), Size = new Size(300, 26) });
            layoutShowBtns = new Button[SectionNames.Length];
            for (int i = 0; i < SectionNames.Length; i++)
            {
                int g = i;
                var b = Ui.MakeButton(SectionNames[i], new Rectangle(i * 108, 294, 102, 42), false);
                b.Click += delegate
                {
                    navHidden ^= 1 << g;
                    try { Store.NavHidden = navHidden; } catch { }
                    ApplyNavLayout(true);
                    UpdateLayoutButtons();
                    SetStatus(SectionNames[g] + (GroupHidden(g) ? " is hidden from the sidebar" : " is back in the sidebar") + " - saved.");
                };
                layoutShowBtns[i] = b; p.Controls.Add(b);
            }
            p.Controls.Add(new Label { Text = "Highlighted ones show. App always stays, so you can get back here.", Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 342), Size = new Size(650, 22) });

            p.Controls.Add(new Label { Text = "Open GearDeck on", Font = Ui.Bold, Location = new Point(0, 380), Size = new Size(300, 26) });
            layoutStartBtns = new Button[SectionNames.Length + 1];
            for (int i = 0; i < layoutStartBtns.Length; i++)
            {
                int sg = i;
                var b = Ui.MakeButton(i == 0 ? "Last page" : SectionNames[i - 1], new Rectangle(i * 93, 410, 88, 42), false);
                b.Click += delegate { try { Store.StartGroup = sg; } catch { } UpdateLayoutButtons(); SetStatus("GearDeck will open on " + (sg == 0 ? "the last page you used" : SectionNames[sg - 1]) + " - saved."); };
                layoutStartBtns[i] = b; p.Controls.Add(b);
            }

            var reset = Ui.MakeButton("Reset layout", new Rectangle(0, 486, 200, 40), false);
            reset.Click += delegate
            {
                navRight = false; navCompact = false; navHidden = 0;
                try { Store.NavRight = false; Store.NavCompact = false; Store.NavHidden = 0; Store.StartGroup = 0; } catch { }
                ApplyNavLayout(true);
                UpdateLayoutButtons();
                SetStatus("Layout reset: full sidebar on the left with every section, opening on the last page used.");
            };
            p.Controls.Add(reset);
            UpdateLayoutButtons();
        }

        void UpdateLayoutButtons()
        {
            if (layoutSideBtns == null) return;
            int start = 0;
            try { start = Store.StartGroup; } catch { }
            for (int i = 0; i < 2; i++) { StyleChoice(layoutSideBtns[i], (i == 1) == navRight); StyleChoice(layoutStyleBtns[i], (i == 1) == navCompact); }
            for (int i = 0; i < layoutShowBtns.Length; i++) StyleChoice(layoutShowBtns[i], !GroupHidden(i));
            for (int i = 0; i < layoutStartBtns.Length; i++)
            {
                StyleChoice(layoutStartBtns[i], i == start);
                layoutStartBtns[i].Enabled = i == 0 || !GroupHidden(i - 1);
            }
        }

        void BuildAppPage(Panel p)
        {
            AddTitle(p, "App");
            installInfo = new Label { Location = new Point(0, 46), Size = new Size(650, 50) };
            installBtn = Ui.MakeButton("Install on this PC", new Rectangle(0, 100, 240, 46), true);
            uninstallBtn = Ui.MakeButton("Remove from this PC", new Rectangle(254, 100, 240, 46), false);
            p.Controls.AddRange(new Control[] { installInfo, installBtn, uninstallBtn });
            installBtn.Click += delegate { DoInstall(); };
            uninstallBtn.Click += delegate { DoUninstall(); };

            chkStartup = MakeToggle(p, "Start with Windows", StartupText, 172);
            startupDesc = p.Controls[p.Controls.Count - 1] as Label;   // MakeToggle adds the description last
            chkTray = MakeToggle(p, "Keep running in the tray when I close the window", "Closing the window hides it next to the clock instead of quitting.", 228);
            chkStartup.CheckedChanged += delegate
            {
                if (loading) return;
                try { Store.StartWithWindows = chkStartup.Checked; }
                catch (Exception ex) { SetStatus("Could not change this: " + ex.Message); }
                RefreshAppPage();
            };
            chkTray.CheckedChanged += delegate
            {
                if (loading) return;
                try { Store.TrayMode = chkTray.Checked; } catch { }
            };

            p.Controls.Add(new Label { Text = "Light or dark", Font = Ui.Bold, Location = new Point(0, 290), Size = new Size(300, 26) });
            modeBtns = new Button[Ui.ModeNames.Length];
            for (int i = 0; i < modeBtns.Length; i++)
            {
                var b = Ui.MakeButton(Ui.ModeNames[i], new Rectangle(i * 172, 318, 160, 42), false);
                int idx = i;
                b.Click += delegate { ChangeMode(idx); };
                modeBtns[i] = b;
                p.Controls.Add(b);
            }

            p.Controls.Add(new Label { Text = "App color", Font = Ui.Bold, Location = new Point(0, 372), Size = new Size(300, 26) });
            colorWheel = new ColorWheel { Bounds = new Rectangle(0, 400, 132, 132) };
            colorWheel.SetColor(Ui.Accent);
            colorBar = new BrightBar { Wheel = colorWheel, Bounds = new Rectangle(156, 450, 380, 30) };
            colorText = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(164, 488), Size = new Size(480, 26), UseMnemonic = false };
            colorWheel.Changing += delegate { colorBar.Invalidate(); ShowPickedColor(false); };
            colorBar.Changing += delegate { ShowPickedColor(false); };
            colorWheel.Picked += delegate { UseWheelColor(); };
            colorBar.Picked += delegate { UseWheelColor(); };
            p.Controls.AddRange(new Control[] { colorWheel, colorBar, colorText });

            swatches = new ThemeSwatch[Ui.ThemeNames.Length];
            var tips = new ToolTip();
            for (int i = 0; i < swatches.Length; i++)
            {
                var sw = new ThemeSwatch { Index = i, Bounds = new Rectangle(160 + i * 46, 400, 42, 42), Selected = i == Ui.Theme };
                int idx = i;
                sw.Click += delegate { ChangeTheme(idx); };
                tips.SetToolTip(sw, Ui.ThemeNames[i]);
                swatches[i] = sw;
                p.Controls.Add(sw);
            }
            ShowPickedColor(true);

            var quit = Ui.MakeButton("Quit GearDeck", new Rectangle(0, 544, 130, 34), false);
            quit.Click += delegate { QuitApp(); };
            p.Controls.Add(quit);
            var backup = Ui.MakeButton("Back up settings...", new Rectangle(140, 544, 145, 34), false);
            var restore = Ui.MakeButton("Restore backup...", new Rectangle(295, 544, 135, 34), false);
            backup.Click += delegate { BackupSettings(); };
            restore.Click += delegate { RestoreSettings(); };
            p.Controls.Add(backup); p.Controls.Add(restore);
            appUpdateBtn = Ui.MakeButton("Check for updates", new Rectangle(442, 544, 208, 34), false);
            appUpdateBtn.Click += delegate { if (updateReady) { RestartAfterExit = true; QuitApp(); } else CheckUpdates(true); };
            p.Controls.Add(appUpdateBtn);
            versionLabel = new Label { Text = "Version " + Updater.Version + (Updater.TestSource() != null ? "  (test copy)" : ""), Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(442, 552), Size = new Size(208, 24), UseMnemonic = false };
            p.Controls.Add(versionLabel);
            publishBtn = Ui.MakeButton("Publish update", new Rectangle(508, 100, 142, 46), false);
            publishBtn.Visible = false;
            publishBtn.Click += delegate { DoPublish(); };
            p.Controls.Add(publishBtn);
            BuildPublishPanel(p);
        }

        // ---------------- publishing (only on the PC that makes GearDeck)
        Button publishBtn;
        bool publishing;

        static string PublishScript
        {
            get
            {
                string dir = Store.PublishDir;
                if (string.IsNullOrEmpty(dir)) return null;
                string s = Path.Combine(dir, "Publish-GearDeck.ps1");
                return File.Exists(s) && File.Exists(Path.Combine(dir, "GearDeck.cs")) ? s : null;
            }
        }

        static string SourceVersion()
        {
            try
            {
                string script = PublishScript;
                if (script == null) return null;
                var m = Regex.Match(File.ReadAllText(Path.Combine(Path.GetDirectoryName(script), "GearDeck.cs")), "public const string Version = \"([0-9.]+)\";");
                return m.Success ? m.Groups[1].Value : null;
            }
            catch { return null; }
        }

        bool publishChecking;

        // Shows "Publish 1.5.2" when there is a newer version to send, or "Published ✓" when everyone has it.
        void RefreshPublishButton()
        {
            publishBtn.Visible = PublishScript != null;
            if (!publishBtn.Visible || publishing || publishChecking) return;
            string src = SourceVersion(), live = null;
            publishChecking = true;
            RunInBackground(() => { live = Updater.LiveVersion(); }, () =>
            {
                publishChecking = false;
                if (publishing) return;
                bool hasNew = src != null && (live == null || Updater.Newer(src, live));
                publishBtn.Text = hasNew ? "Publish " + src : "Published ✓";
                publishBtn.Enabled = hasNew;
                publishBtn.BackColor = hasNew ? Ui.Accent : Ui.ButtonBg;
                publishBtn.ForeColor = hasNew ? Color.White : Ui.Muted;
                publishBtn.FlatAppearance.BorderColor = hasNew ? Ui.Accent : Ui.ButtonBorder;
            });
        }

        // The publish box on the App page (no pop-ups): asks, shows progress, then the result.
        Panel publishPanel;
        Label publishTitle, publishBody;
        Button publishGo, publishCancel;
        string publishVer;

        void BuildPublishPanel(Panel p)
        {
            publishPanel = new Panel { Bounds = new Rectangle(0, 156, 662, 206), Visible = false, BorderStyle = BorderStyle.FixedSingle };
            publishTitle = new Label { Font = Ui.Bold, Location = new Point(16, 12), Size = new Size(626, 28), UseMnemonic = false };
            publishBody = new Label { Font = Ui.Small, Location = new Point(16, 44), Size = new Size(626, 100), UseMnemonic = false };
            publishGo = Ui.MakeButton("Send to everyone", new Rectangle(16, 150, 210, 40), true);
            publishCancel = Ui.MakeButton("Cancel", new Rectangle(238, 150, 140, 40), false);
            publishGo.Click += delegate { StartPublish(); };
            publishCancel.Click += delegate { publishPanel.Visible = false; };
            publishPanel.Controls.AddRange(new Control[] { publishTitle, publishBody, publishGo, publishCancel });
            p.Controls.Add(publishPanel);
        }

        void ShowPublishBox(string title, string body, bool canSend, string closeText)
        {
            publishPanel.BackColor = Ui.Surface;
            publishTitle.ForeColor = Ui.Text;
            publishBody.ForeColor = Ui.BodyText;
            publishTitle.Text = title;
            publishBody.Text = body;
            publishGo.Visible = canSend;
            publishCancel.Visible = closeText != null;
            if (closeText != null) publishCancel.Text = closeText;
            PlaceX(publishCancel, canSend ? 238 : 16);
            publishPanel.Visible = true;
            publishPanel.BringToFront();
        }

        void DoPublish()
        {
            string script = PublishScript;
            if (script == null || publishing) return;
            string liveNow = Updater.LiveVersion(), srcNow = SourceVersion();
            if (srcNow != null && liveNow != null && !Updater.Newer(srcNow, liveNow))
            {
                ShowPublishBox("Nothing new to publish", "Everyone already has GearDeck " + liveNow + ".", false, "Close");
                RefreshPublishButton();
                return;
            }
            string code = File.ReadAllText(Path.Combine(Path.GetDirectoryName(script), "GearDeck.cs"));
            var vm = Regex.Match(code, "public const string Version = \"([0-9.]+)\";");
            var wm = Regex.Match(code, "public const string WhatsNew = \"((?:[^\"\\\\]|\\\\.)*)\";");
            publishVer = vm.Success ? vm.Groups[1].Value : "?";
            string notes = wm.Success ? Regex.Unescape(wm.Groups[1].Value) : "";
            ShowPublishBox("Send GearDeck " + publishVer + " to everyone?",
                (liveNow != null ? "Everyone has " + liveNow + " now.  " : "") + "What's new:\n" + notes, true, "Cancel");
        }

        void StartPublish()
        {
            string script = PublishScript, ver = publishVer;
            if (script == null || publishing) return;
            publishing = true;
            publishBtn.Enabled = false;
            publishBtn.Text = "Publishing...";
            ShowPublishBox("Sending GearDeck " + ver + " to everyone...", "This takes about a minute. You can keep using GearDeck.", false, null);
            SetStatus("Sending GearDeck " + ver + " to everyone...");
            var output = new StringBuilder();
            int exit = -1;
            RunInBackground(() =>
            {
                var psi = new ProcessStartInfo(Store.PowerShellExe, "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(script)
                };
                using (var pr = Process.Start(psi))
                {
                    pr.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                    pr.BeginErrorReadLine();
                    string o = pr.StandardOutput.ReadToEnd();
                    pr.WaitForExit();
                    lock (output) output.Insert(0, o);
                    exit = pr.ExitCode;
                }
            }, () =>
            {
                publishing = false;
                string text = output.ToString();
                if (exit == 0 && text.Contains("released"))
                {
                    SetStatus("GearDeck " + ver + " is published.");
                    ShowPublishBox("GearDeck " + ver + " is published ✓",
                        "Everyone's GearDeck picks it up within an hour, or right away with \"Check for updates\".\n\nDownload link: https://github.com/zythe27/GearDeck/releases/latest/download/GearDeck.zip",
                        false, "Close");
                }
                else
                {
                    var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
                    string why = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 4)).ToArray());
                    if (text.Contains("GitHub already has version")) why = "GitHub already has version " + ver + " or newer.";
                    SetStatus("Publishing didn't finish.");
                    ShowPublishBox("Publishing didn't finish", "Nothing new was sent.\n\n" + why, false, "Close");
                }
                RefreshPublishButton();
            });
        }
        // ---------------- updates
        Button appUpdateBtn;
        Label versionLabel;
        bool updateReady, updateChecking;
        public bool RestartAfterExit;
        System.Windows.Forms.Timer updateTimer;

        void StartUpdateTimer()
        {
            updateTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            updateTimer.Tick += delegate { updateTimer.Interval = Updater.TestSource() != null ? 60 * 1000 : 3600 * 1000; if (Store.AutoUpdate) CheckUpdates(false); };
            updateTimer.Start();
        }

        void CheckUpdates(bool manual)
        {
            if (updateChecking || (updateReady && Updater.TestSource() == null)) return;   // a test copy keeps taking newer test versions
            if (Updater.Feed == null) { if (manual) SetStatus("Updates aren't set up for this copy yet."); return; }
            updateChecking = true;
            if (manual) { appUpdateBtn.Enabled = false; SetStatus("Checking for updates..."); }
            Updater.Result r = null;
            RunInBackground(() => { r = Updater.Check(true); }, () =>
            {
                updateChecking = false;
                appUpdateBtn.Enabled = true;
                if (r == null) return;
                if (r.Installed)
                {
                    updateReady = true;
                    appUpdateBtn.Text = "Restart to update";
                    appUpdateBtn.BackColor = Ui.Accent; appUpdateBtn.ForeColor = Color.White; appUpdateBtn.FlatAppearance.BorderColor = Ui.Accent;
                    versionLabel.Text = "Version " + Updater.Version + " → " + r.NewVersion + " ready";
                    SetStatus("GearDeck " + r.NewVersion + " is downloaded" + (string.IsNullOrEmpty(r.Notes) ? "" : " (" + r.Notes + ")") + ". Click \"Restart to update\" on the App page.");
                    // Tell the user: a bar on every page, and a Windows notice once per new version (click it to open GearDeck).
                    ShowUpdateBar(r.NewVersion, r.Notes);
                    if (r.NewVersion != updateTold)
                    {
                        updateTold = r.NewVersion;
                        try { tray.ShowBalloonTip(6000, "GearDeck " + r.NewVersion + " is ready", "Click here, then \"Restart to update\".", ToolTipIcon.Info); } catch { }
                    }
                }
                else if (r.Error != null) { if (manual) SetStatus(r.Error); }
                else if (manual) SetStatus("You have the newest version (" + Updater.Version + ").");
            });
        }

        ColorWheel colorWheel;
        BrightBar colorBar;
        Label colorText;

        void ShowPickedColor(bool applied)
        {
            var c = applied ? Ui.Accent : Ui.Readable(colorWheel.Value);
            string hex = "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
            colorText.ForeColor = c;
            colorText.Text = applied
                ? (Ui.Theme == Ui.CustomTheme ? "Your color: " + hex + "  ·  drag on the wheel to change it" : Ui.ThemeNames[Ui.Theme] + "  ·  or drag on the wheel for any color")
                : "Let go to use " + hex;
        }

        // Uses the color picked on the wheel for the whole app and saves it.
        void UseWheelColor()
        {
            var c = colorWheel.Value;
            Ui.Custom = c;
            try { Store.CustomColor = c.ToArgb() & 0xFFFFFF; if (Store.CustomColor == 0) Store.CustomColor = 1; } catch { }
            ChangeTheme(Ui.CustomTheme);
        }

        ThemeSwatch[] swatches;
        Button[] modeBtns;
        PictureBox logo;
        Label navTitle;
        Panel navPanel;

        void UpdateModeButtons()
        {
            if (modeBtns == null) return;
            int mode = Store.Mode;
            for (int i = 0; i < modeBtns.Length; i++)
            {
                bool on = i == mode;
                modeBtns[i].BackColor = on ? Ui.Accent : Ui.ButtonBg;
                modeBtns[i].ForeColor = on ? Color.White : Ui.ButtonText;
                modeBtns[i].FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
                modeBtns[i].Font = on ? Ui.Bold : Ui.Base;
            }
        }

        // Switches the app's accent color and saves the choice.
        void ChangeTheme(int index)
        {
            if (index == Ui.Theme && index != Ui.CustomTheme) return;
            try { Store.Theme = index; } catch { }
            ApplyPalette(() => Ui.ApplyTheme(index));
            foreach (var sw in swatches) sw.Selected = sw.Index == index;
            if (index != Ui.CustomTheme) colorWheel.SetColor(Ui.Accent);
            colorBar.Invalidate();
            ShowPickedColor(true);
            SetStatus("App color changed to " + (index == Ui.CustomTheme ? "your own color" : Ui.ThemeNames[index]) + " and saved.");
        }

        // Light, dark or match Windows; saved for next time.
        void ChangeMode(int mode)
        {
            try { Store.Mode = mode; } catch { }
            bool dark = Ui.ModeIsDark(mode);
            if (dark != Ui.Dark) ApplyPalette(() => { Ui.ApplyMode(dark); Ui.ApplyTheme(Ui.Theme); });
            UpdateModeButtons();
            SetStatus((mode == 2 ? "Following Windows (" + (dark ? "dark" : "light") + " right now)" : Ui.ModeNames[mode] + " mode") + " - saved.");
        }

        void OnWindowsThemeChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(new Action(() =>
            {
                if (Store.Mode != 2) return;
                bool dark = Ui.WindowsIsDark();
                if (dark != Ui.Dark) ApplyPalette(() => { Ui.ApplyMode(dark); Ui.ApplyTheme(Ui.Theme); });
            }));
        }

        // Runs a color change, then swaps every control's old colors for the new ones.
        void ApplyPalette(Action change)
        {
            var ob = Ui.BackSet(); var of = Ui.ForeSet(); var oe = Ui.EdgeSet(); int os = Ui.Sidebar.ToArgb();
            change();
            SuspendLayout();
            BackColor = Ui.Page;
            ForeColor = Ui.Text;
            Recolor(this, ob, Ui.BackSet(), of, Ui.ForeSet(), oe, Ui.EdgeSet(), os, false);
            navPanel.BackColor = Ui.Sidebar;
            navTitle.ForeColor = Ui.SidebarTitle;
            logo.BackColor = Ui.Sidebar;
            logo.Image = DrawLogo(56);
            FixInputs(this);
            UpdateModeButtons();
            UpdateLayoutButtons();
            UpdateButtons();
            SetDarkTitleBar();
            ResumeLayout();
            Refresh();
        }

        static int Find(Color[] set, Color c)
        {
            int argb = c.ToArgb();
            for (int i = 0; i < set.Length; i++) if (set[i].ToArgb() == argb) return i;
            return -1;
        }

        void Recolor(Control parent, Color[] ob, Color[] nb, Color[] of, Color[] nf, Color[] oe, Color[] ne, int oldSide, bool inNav)
        {
            foreach (Control c in parent.Controls)
            {
                bool nav = inNav || c == navPanel;
                if (nav && c.BackColor.ToArgb() == oldSide) c.BackColor = Ui.Sidebar;
                else
                {
                    int i = Find(ob, c.BackColor);
                    if (i >= 0) c.BackColor = nb[i];
                }
                if (!nav)
                {
                    int j = Find(of, c.ForeColor);
                    if (j >= 0) c.ForeColor = nf[j];
                    var b = c as Button;
                    if (b != null)
                    {
                        int k = Find(oe, b.FlatAppearance.BorderColor);
                        if (k >= 0) b.FlatAppearance.BorderColor = ne[k];
                    }
                }
                Recolor(c, ob, nb, of, nf, oe, ne, oldSide, nav);
                c.Invalidate();
            }
        }

        // Text boxes, lists and drop-downs don't follow the page color by themselves.
        static void FixInputs(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is NumberBox) { ((NumberBox)c).Restyle(); continue; }
                if (c is TextBoxBase || c is ListBox || c is NumericUpDown || c is ComboBox)
                {
                    c.BackColor = Ui.Input;
                    c.ForeColor = Ui.Text;
                    if ((c is TextBoxBase && ((TextBoxBase)c).Multiline) || c is ListBox) Ui.ThemeScrollBars(c);
                    var cb = c as ComboBox;
                    if (cb != null) cb.FlatStyle = FlatStyle.Flat;
                    var nud = c as NumericUpDown;
                    if (nud != null)
                    {
                        nud.BorderStyle = BorderStyle.FixedSingle;
                        foreach (Control part in nud.Controls) { part.BackColor = Ui.Input; part.ForeColor = Ui.Text; }
                        if (nud.Tag == null)
                        {
                            // Windows repaints the box white when it is turned on again, so put the colors back.
                            nud.Tag = "themed";
                            EventHandler recolor = delegate
                            {
                                nud.BackColor = Ui.Input; nud.ForeColor = Ui.Text;
                                foreach (Control part in nud.Controls)
                                {
                                    part.BackColor = Color.Empty; part.BackColor = Ui.Input;
                                    part.ForeColor = Ui.Text;
                                    part.Invalidate();
                                }
                            };
                            nud.EnabledChanged += recolor;
                            nud.HandleCreated += recolor;
                        }
                    }
                }
                else if (c is TrackBar) c.BackColor = parent.BackColor;
                else if (c is Panel && ((Panel)c).AutoScroll) Ui.ThemeScrollBars(c);   // scrolling lists: dark scroll bar in dark mode
                FixInputs(c);
            }
        }

        void SetDarkTitleBar()
        {
            if (!IsHandleCreated) return;
            try { int on = Ui.Dark ? 1 : 0; Native.DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { }
            // Nudge Windows to repaint the title bar.
            if (Visible) { var w = Width; Width = w + 1; Width = w; }
        }

        void BuildBottomBar()
        {
            var bar = new Panel { Bounds = new Rectangle(210, 644, 710, 90), BackColor = Ui.Page };
            bar.Controls.Add(new Panel { Bounds = new Rectangle(0, 0, 710, 1), BackColor = Ui.Gray });
            keepBtn = Ui.MakeButton("Keep these settings", new Rectangle(24, 12, 250, 52), true);
            keepBtn.Visible = false;   // changes save by themselves now
            undoBtn = Ui.MakeButton("Undo my changes", new Rectangle(24, 12, 230, 52), false);
            defaultsBtn = Ui.MakeButton("Windows defaults", new Rectangle(268, 12, 200, 52), false);
            saveTimer = new System.Windows.Forms.Timer { Interval = 600 };
            saveTimer.Tick += delegate { SaveNow(); };
            status = new Label { Location = new Point(24, 66), Size = new Size(670, 22), Font = Ui.Small, ForeColor = Ui.Muted, AutoEllipsis = true, UseMnemonic = false };
            confirmBtn = Ui.MakeButton("Confirm", new Rectangle(482, 12, 120, 52), true);
            confirmCancelBtn = Ui.MakeButton("Cancel", new Rectangle(608, 12, 90, 52), false);
            confirmBtn.Visible = confirmCancelBtn.Visible = false;
            confirmBtn.Click += delegate { var act = pendingConfirm; CloseConfirmBox(); if (act != null) act(); };
            confirmCancelBtn.Click += delegate { CloseConfirmBox(); SetStatus("Cancelled. Nothing was changed."); };
            bar.Controls.AddRange(new Control[] { keepBtn, undoBtn, defaultsBtn, confirmBtn, confirmCancelBtn, status });
            Controls.Add(bar);

            keepBtn.Click += delegate
            {
                var s = ReadUI();
                s.ApplyToWindows(true);
                baseline = s;
                UpdateButtons();
                SetStatus("Saved! Your mouse will stay like this, even after a restart.");
            };
            undoBtn.Click += delegate
            {
                saveTimer.Stop();
                baseline.ApplyToWindows(true);
                ShowState(baseline);
                UpdateButtons();
                SetStatus("Changes undone. Back to how it was when you opened GearDeck.");
            };
            defaultsBtn.Click += delegate { Preview(new MouseState(), "Windows defaults"); };

            EventHandler changed = OnSettingChanged;
            speed.Changed += changed; dbl.Changed += changed; wheel.Changed += changed; hwheel.Changed += changed;
            hover.Changed += changed; dblArea.Changed += changed; drag.Changed += changed;
            keyDelay.Changed += changed; keyRate.Changed += changed;
            foreach (var c in new[] { chkPrecision, chkTrails, chkVanish, chkSonar, chkSnap, chkSwap, chkClickLock, chkFocus, chkShadow, chkScrollInactive, chkSticky, chkFilter, chkToggleKeys })
                c.CheckedChanged += changed;
        }

        void BuildTray()
        {
            tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "GearDeck", Visible = true, ContextMenuStrip = new ContextMenuStrip() };
            tray.BalloonTipClicked += delegate { ShowFromTray(); };
            tray.ContextMenuStrip.Font = Ui.Base;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
        }

        void RebuildTrayMenu()
        {
            var m = tray.ContextMenuStrip;
            m.Items.Clear();
            var open = m.Items.Add("Open GearDeck", null, (s, e) => ShowFromTray());
            open.Font = Ui.Bold;
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Quit", null, (s, e) => QuitApp());
        }

        // ---------------- behaviour

        // Drawing off while a page (or a part of one) is built, then everything drawn in one go: no half-drawn
        // frames where some boxes show before the rest.
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr h, IntPtr rc, IntPtr rgn, uint flags);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int index, int value);
        static void HoldDrawing(Control c)
        {
            if (c != null && c.IsHandleCreated && c.Visible) SendMessage(c.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero);   // WM_SETREDRAW off
        }
        static void DrawNow(Control c)
        {
            if (c == null || !c.IsHandleCreated) return;
            SendMessage(c.Handle, 0x000B, (IntPtr)1, IntPtr.Zero);   // WM_SETREDRAW on
            RedrawWindow(c.Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0100 | 0x0400);   // invalidate, erase, all children, update now, frame
        }

        void SelectPage(int index)
        {
            bool held = Visible && IsHandleCreated && WindowState != FormWindowState.Minimized;
            if (held) HoldDrawing(this);
            try { SelectPageCore(index); }
            finally { if (held) DrawNow(this); }
        }

        void SelectPageCore(int index)
        {
            if (GroupHidden(GroupOf(index))) index = FirstShownPage();
            if (index != curPage) { try { Store.LastPage = index + 1; } catch { } }
            curPage = index;
            for (int i = 0; i < pages.Length; i++)
            {
                bool on = i == index;
                pages[i].Visible = on;
            }
            int grpIdx = GroupOf(index);
            groupLast[grpIdx] = index;
            for (int i = 0; i < navButtons.Length; i++) navButtons[i].Selected = i == grpIdx;
            UpdateTabBar(index);
            // Undo / Windows defaults only where they do something: the pages with Windows mouse and keyboard settings.
            bool winPage = index <= 2 || index == 10 || index == PageKb;
            if (undoBtn != null) undoBtn.Visible = defaultsBtn.Visible = winPage;
            if (index == PageApp) RefreshAppPage();
            if (index == PageKb) { RefreshKeyboardInfo(); RefreshKeyboardRate(); }
            if (index == PageKr && !krBusy) LoadKeyResponse();
            if (index == PageKl) LoadLights();
            if (index == PageNet && !netBusy) LoadNetwork();
            if (index == PageOpt) RefreshOpt();
            if (index == PageGames) RefreshGames();
            if (index == PageCt || index == PageVib || index == PageCal || index == PageBtns) StartPad(); else StopPad();
            if (index == PageBtns) RefreshButtonsPage();
            CloseConfirmBox();
            if (index != PageCal) CancelCalibration(false); else UpdateCalChips();
            if (index == PageCs || index == PageSticks) LoadPadSettings();
            if (index == PagePt) RefreshOverclock();
            if (index == PagePs) { PsConnect(); RefreshPsPage(); psLastRateAt = DateTime.MinValue; psRate.Text = "Polling rate: measuring..."; psRateTimer.Start(); }
            if (index == PageKt) { if (travelKb == null) StartTravelTest(); } else if (travelKb != null) StopTravelTest();
            if (index == PageHw || index == PageDpi)
            {
                if (logi == null) RefreshMouseInfo();
                UpdateDpiInfo();
                StartLogiSearch();
            }
            if (index == PageMon || index == PageMonTest || index == PageMonOsd) RefreshMonitorPage();
            if (index == PageTest) tester.Focus();
            if (index == PageKeys) { keyTester.Focus(); UpdateKeyInfo(); }
        }

        MouseState ReadUI()
        {
            return new MouseState
            {
                Speed = speed.Value,
                DoubleClick = 950 - 50 * dbl.Value,
                Wheel = wheel.Value,
                WheelChars = hwheel.Value,
                Precision = chkPrecision.Checked,
                Trails = chkTrails.Checked,
                Swap = chkSwap.Checked,
                Vanish = chkVanish.Checked,
                Sonar = chkSonar.Checked,
                SnapToDefault = chkSnap.Checked,
                ClickLock = chkClickLock.Checked,
                HoverTime = hover.Value * 50,
                DblClickArea = dblArea.Value,
                DragDist = drag.Value,
                FocusFollows = chkFocus.Checked,
                Shadow = chkShadow.Checked,
                ScrollInactive = chkScrollInactive.Checked,
                KeyDelay = 3 - keyDelay.Value,
                KeyRate = keyRate.Value,
                StickyHotkey = chkSticky.Checked,
                FilterHotkey = chkFilter.Checked,
                ToggleHotkey = chkToggleKeys.Checked
            };
        }

        void ShowState(MouseState s)
        {
            loading = true;
            speed.Value = s.Speed;
            dbl.Value = (int)Math.Round((950 - s.DoubleClick) / 50.0);
            wheel.Value = s.Wheel;
            hwheel.Value = s.WheelChars;
            chkPrecision.Checked = s.Precision;
            chkTrails.Checked = s.Trails;
            chkSwap.Checked = s.Swap;
            chkVanish.Checked = s.Vanish;
            chkSonar.Checked = s.Sonar;
            chkSnap.Checked = s.SnapToDefault;
            chkClickLock.Checked = s.ClickLock;
            hover.Value = (int)Math.Round(s.HoverTime / 50.0);
            dblArea.Value = s.DblClickArea;
            drag.Value = s.DragDist;
            chkFocus.Checked = s.FocusFollows;
            chkShadow.Checked = s.Shadow;
            chkScrollInactive.Checked = s.ScrollInactive;
            keyDelay.Value = 3 - s.KeyDelay;
            keyRate.Value = s.KeyRate;
            chkSticky.Checked = s.StickyHotkey;
            chkFilter.Checked = s.FilterHotkey;
            chkToggleKeys.Checked = s.ToggleHotkey;
            loading = false;
            UpdateButtons();
            UpdateDpiInfo();
        }

        System.Windows.Forms.Timer saveTimer;

        // Saves what's on screen so it stays after the app or the PC restarts.
        void SaveNow()
        {
            saveTimer.Stop();
            try { ReadUI().ApplyToWindows(true); } catch { }
        }

        void SaveSoon()
        {
            saveTimer.Stop();
            saveTimer.Start();
        }

        void UpdateButtons()
        {
            bool changed = !ReadUI().SameAs(baseline);
            keepBtn.Enabled = changed;
            undoBtn.Enabled = changed;
            keepBtn.BackColor = changed ? Ui.Green : Ui.Gray;
            keepBtn.FlatAppearance.BorderColor = changed ? Ui.Green : Ui.Gray;
            keepBtn.ForeColor = changed ? Color.White : Ui.Muted;
        }

        void OnSettingChanged(object sender, EventArgs e)
        {
            if (loading) return;
            ReadUI().ApplyToWindows(false);
            SaveSoon();
            UpdateButtons();
            UpdateDpiInfo();
            if (sender == chkSwap && chkSwap.Checked)
                SetStatus("Buttons swapped! Your RIGHT button now clicks. Untick the box to swap back.");
            else
                SetStatus("Changed and saved. Click \"Undo my changes\" to go back.");
        }

        void Preview(MouseState s, string name)
        {
            ShowState(s);
            ReadUI().ApplyToWindows(false);
            SaveSoon();
            UpdateButtons();
            SetStatus("Switched to \"" + name + "\" and saved. Click \"Undo my changes\" to go back.");
        }

        void SetStatus(string text) { status.Text = text; }

        static MainForm current;
        public static void ReportError(Exception ex)
        {
            Program.LogError(ex);
            try { if (current != null && !current.IsDisposed) current.SetStatus("Something went wrong there, but GearDeck kept running. Try again; if it keeps happening, errors.txt has the details."); } catch { }
        }

        // ---------------- key test (any keyboard)

        KeyTester keyTester;
        Label keyInfo;

        void BuildKeyTestPage(Panel p)
        {
            AddTitle(p, "Key test");
            p.Controls.Add(new Label
            {
                Text = "Works with any keyboard. Click the keyboard below, then press every key: each one turns green once it works. " +
                       "Hold several keys together to see how many your keyboard can send at once.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 44)
            });
            keyTester = new KeyTester { Bounds = new Rectangle(0, 88, 662, 250) };
            keyTester.Updated += delegate { UpdateKeyInfo(); };
            p.Controls.Add(keyTester);
            keyInfo = new Label { Location = new Point(0, 350), Size = new Size(662, 96), UseMnemonic = false };
            p.Controls.Add(keyInfo);
            var again = Ui.MakeButton("Start over", new Rectangle(0, 456, 160, 40), false);
            again.Click += delegate { keyTester.Reset(); keyTester.Focus(); };
            p.Controls.Add(again);
            p.Controls.Add(new Label
            {
                Text = "The Windows key also opens Start: press it again to close Start, then click the keyboard above.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(176, 456), Size = new Size(486, 44)
            });
            UpdateKeyInfo();
        }

        void UpdateKeyInfo()
        {
            if (keyInfo == null) return;
            string head = keyTester.Focused ? "" : "Click the keyboard above to start.\n";
            keyInfo.Text = head + "Keys that work: " + keyTester.Tested + " of " + keyTester.Total +
                "     Most keys at once: " + keyTester.MaxTogether +
                "     Double-types caught: " + keyTester.Chatter + "\n" + keyTester.LastEvent;
            keyInfo.ForeColor = keyTester.Chatter > 0 ? Ui.Danger : Ui.Text;
        }

        // ---------------- what's new after an update

        void CheckWhatsNew()
        {
            string seen;
            try { seen = Store.SeenVersion; } catch { return; }
            if (seen == Updater.Version) return;
            bool usedBefore = seen.Length > 0 || Store.LastPage != 0;
            try { Store.SeenVersion = Updater.Version; } catch { }
            if (!usedBefore || string.IsNullOrEmpty(Updater.WhatsNew)) return;
            string title = "GearDeck updated to " + Updater.Version;
            ShowWhatsNewBox(title);
            try { tray.ShowBalloonTip(6000, title, Updater.WhatsNew.Split('\n')[0], ToolTipIcon.Info); } catch { }
        }

        Panel whatsNewBox;

        // ---------------- resizing: a bigger window makes everything bigger (the sidebar runs the full height)
        readonly Dictionary<Control, Rectangle> layoutBase = new Dictionary<Control, Rectangle>();   // top-level, normal size
        readonly Dictionary<Control, Rectangle> zoomBase = new Dictionary<Control, Rectangle>();     // inside the pages, normal size
        readonly Dictionary<Control, Font> zoomFont = new Dictionary<Control, Font>();
        readonly HashSet<Control> zoomHooked = new HashSet<Control>();
        Size baseClient = Size.Empty;
        bool sizeRestored, zoomApplying, resizing;

        static bool OwnLayout(Control c) { return c is NumberBox; }   // lays out its own parts from its size

        // Remembers a control's normal-size bounds and its font, then shows it at the current zoom.
        void ZoomTree(Control c, bool topLevel)
        {
            if (!zoomHooked.Contains(c))
            {
                zoomHooked.Add(c);
                c.ControlAdded += (s, e) => { if (!zoomApplying) { zoomApplying = true; try { ZoomTree(e.Control, false); } finally { zoomApplying = false; } } };
                c.FontChanged += (s, e) =>
                {
                    if (zoomApplying || Ui.IsZoomed(c.Font)) return;
                    zoomFont[c] = c.Font;                      // the code set a new normal-size font
                    if (Ui.Zoom != 1f) { zoomApplying = true; try { c.Font = Ui.Zf(c.Font); } finally { zoomApplying = false; } }
                };
            }
            Font bf;
            if (!zoomFont.TryGetValue(c, out bf))
            {
                // A font that's already zoomed here came from the parent: leave it inherited.
                if (!Ui.IsZoomed(c.Font)) { bf = c.Font; zoomFont[c] = bf; }
            }
            if (bf != null && c.Font != Ui.Zf(bf)) c.Font = Ui.Zf(bf);
            if (!topLevel && c.Dock == DockStyle.None && !(c.Parent != null && OwnLayout(c.Parent)))
            {
                Rectangle r;
                if (!zoomBase.TryGetValue(c, out r)) { r = c.Bounds; zoomBase[c] = r; }
                var z = Ui.Zr(r);
                bool auto = c.AutoSize;
                if (auto) { if (c.Location != z.Location) c.Location = z.Location; }
                else if (c.Bounds != z) c.Bounds = z;
            }
            foreach (Control k in c.Controls) ZoomTree(k, false);
        }

        // For code that moves a control after it's built: give its normal-size place.
        void Place(Control c, Rectangle r)
        {
            zoomBase[c] = r;
            c.Bounds = Ui.Zr(r);
        }
        void PlaceX(Control c, int x) { Rectangle r; if (!zoomBase.TryGetValue(c, out r)) r = c.Bounds; r.X = x; Place(c, r); }
        void PlaceX(Control c, int x, int y) { Rectangle r; if (!zoomBase.TryGetValue(c, out r)) r = c.Bounds; r.X = x; r.Y = y; Place(c, r); }

        float ZoomFor(Size client)
        {
            if (baseClient.IsEmpty) return 1f;
            float z = Math.Min(client.Width / (float)baseClient.Width, client.Height / (float)baseClient.Height);
            // Grow a bit slower than the window, and at most 60%, so a big window gets room around the page instead of huge text.
            z = 1f + Math.Max(0f, z - 1f) * 0.7f;
            z = (float)Math.Floor(Math.Min(1.6f, z) * 20) / 20f;   // steps of 5%
            return z;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            baseClient = ClientSize;                 // the normal size (after Windows scaling)
            MinimumSize = Size;
            foreach (Control c in Controls) layoutBase[c] = c.Bounds;
            zoomApplying = true;
            try { foreach (Control c in Controls) ZoomTree(c, true); } finally { zoomApplying = false; }
            ControlAdded += (s, ev) => { if (!zoomApplying && Ui.Zoom != 1f) ApplyLayout(); };
            try
            {
                int w = Store.WinWidth, h = Store.WinHeight;
                if (w > Width || h > Height)
                {
                    var area = Screen.FromControl(this).WorkingArea;
                    Size = new Size(Math.Min(Math.Max(w, Width), area.Width), Math.Min(Math.Max(h, Height), area.Height));
                    Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
                }
                if (Store.WinMax) WindowState = FormWindowState.Maximized;
            }
            catch { }
            sizeRestored = true;
            ApplyLayout();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ApplyLayout();
            if (!sizeRestored || WindowState == FormWindowState.Minimized) return;
            try { if (Store.WinMax != (WindowState == FormWindowState.Maximized)) Store.WinMax = WindowState == FormWindowState.Maximized; } catch { }
        }

        protected override void OnResizeBegin(EventArgs e) { base.OnResizeBegin(e); resizing = true; }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            resizing = false;
            ApplyLayout();
            if (WindowState != FormWindowState.Normal) return;
            try { Store.WinWidth = Width; Store.WinHeight = Height; } catch { }
        }

        void ApplyLayout()
        {
            if (baseClient.IsEmpty || WindowState == FormWindowState.Minimized) return;
            // While the edge is being dragged only move things; the new zoom comes when the drag ends.
            float z = resizing ? Ui.Zoom : ZoomFor(ClientSize);
            bool rezoom = z != Ui.Zoom;
            Ui.Zoom = z;
            Rectangle nb;
            int navFull = layoutBase.TryGetValue(navPanel, out nb) ? nb.Width : navPanel.Width;
            int navZ = (int)Math.Round((navCompact ? navFull * NavCompactWidth / 210 : navFull) * z), navFullZ = (int)Math.Round(navFull * z);
            // Content keeps its normal-size places (which start right of a full sidebar), moved into the space beside the sidebar.
            int dx = (navRight ? 0 : navZ) - navFullZ + Math.Max(0, (int)(ClientSize.Width - navZ - (baseClient.Width - navFull) * z)) / 2;
            int dy = Math.Max(0, (int)(ClientSize.Height - baseClient.Height * z)) / 4;   // a little above the middle
            SuspendLayout();
            zoomApplying = true;
            try
            {
                foreach (Control c in Controls)
                {
                    Rectangle r;
                    if (!layoutBase.TryGetValue(c, out r)) { r = c.Bounds; layoutBase[c] = r; }   // added later, placed for the normal size
                    if (!zoomHooked.Contains(c) || rezoom) ZoomTree(c, true);
                    var zr = Ui.Zr(r);
                    if (c == navPanel) c.Bounds = new Rectangle(navRight ? ClientSize.Width - navZ : 0, zr.Y, navZ, ClientSize.Height - zr.Y);
                    else c.Bounds = new Rectangle(zr.X + dx, zr.Y + dy, zr.Width, zr.Height);
                }
            }
            finally { zoomApplying = false; }
            ResumeLayout();
            if (rezoom) Invalidate(true);
        }

        // A bar at the top of the window (no pop-up) when an update has been downloaded.
        Panel updateBar;
        Label updateBarText;
        string updateTold;

        void ShowUpdateBar(string version, string notes)
        {
            string text = "GearDeck " + version + " is ready to install";
            if (updateBar != null)
            {
                bool newer = updateBarText.Text != text;
                updateBarText.Text = text;
                if (newer) updateBar.Visible = true;   // "Later" hides it until the next version
                if (updateBar.Visible) updateBar.BringToFront();
                return;
            }
            var bar = new Panel { Bounds = new Rectangle(238, 98, 662, 66), BackColor = Ui.Surface, BorderStyle = BorderStyle.FixedSingle };
            updateBarText = new Label { Text = text, Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(14, 8), Size = new Size(370, 26), UseMnemonic = false, AutoEllipsis = true };
            var sub = new Label { Text = "It's downloaded. Restart GearDeck to start using it.", Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(14, 34), Size = new Size(370, 24), UseMnemonic = false };
            var go = Ui.MakeButton("Restart to update", new Rectangle(392, 13, 170, 38), true);
            go.Click += delegate { RestartAfterExit = true; QuitApp(); };
            var later = Ui.MakeButton("Later", new Rectangle(570, 13, 78, 38), false);
            later.Click += delegate { bar.Visible = false; };
            bar.Controls.AddRange(new Control[] { updateBarText, sub, go, later });
            Controls.Add(bar);
            bar.BringToFront();
            updateBar = bar;
            ApplyLayout();
        }

        // A box at the top of the window (no pop-up) with what changed in this version.
        void ShowWhatsNewBox(string title)
        {
            var box = new Panel { Bounds = new Rectangle(238, 98, 662, 250), BackColor = Ui.Surface, BorderStyle = BorderStyle.FixedSingle };
            var head = new Label { Text = title + " - what's new", Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(16, 12), Size = new Size(626, 28), UseMnemonic = false };
            var body = new Label { Text = Updater.WhatsNew, Font = Ui.Small, ForeColor = Ui.BodyText, Location = new Point(16, 46), Size = new Size(626, 146), UseMnemonic = false };
            var ok = Ui.MakeButton("Got it", new Rectangle(16, 198, 140, 38), true);
            ok.Click += delegate { box.Visible = false; Controls.Remove(box); box.Dispose(); whatsNewBox = null; };
            box.Controls.AddRange(new Control[] { head, body, ok });
            Controls.Add(box);
            box.BringToFront();
            whatsNewBox = box;
            ApplyLayout();
        }

        // ---------------- Buttons page: controller layout, and remapping on the DualSense Edge

        Panel btnEdgePanel;
        Label btnNote, btnInfo, btnSub;
        RemapPad btnView;
        Button[] btnSlotBtns;
        RemapPad btnPad;
        PadCard btnCard, btnEdgeCard;
        RemapChips btnChips;
        Button btnSaveBtn, btnResetBtn, btnReloadBtn;
        int btnSlot = 2;                       // Circle profile ("Profile 1" on a new Edge)
        EdgeProfiles.Profile btnProfile;
        bool btnBusy, btnIsEdge;

        // GameSir: the same settings GameSir Connect changes, saved in the controller's profiles
        Panel gsPanel;
        Label gsInfo;
        PadCard gsCard;
        GsChips gsChips;
        FlatCombo gsRumble;
        ToggleSwitch gsDpad, gsAbxy;
        Button[] gsProfileBtns;
        Button gsSaveBtn, gsResetBtn, gsReloadBtn;
        GsSettings gsRead, gsEdit;
        int gsProfile, gsInUse;
        bool gsBusy, gsFilling;
        static readonly int[] GsRumbleSteps = { 0, 25, 50, 75, 100 };

        void BuildButtonsPage(Panel p)
        {
            AddTitle(p, "Buttons");
            btnSub = new Label
            {
                Text = "Your controller's buttons. On a DualSense Edge you can change what each button does; it's saved inside the controller.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 38), Size = new Size(650, 40)
            };
            p.Controls.Add(btnSub);
            btnNote = new Label { Font = Ui.Bold, ForeColor = Ui.Accent, Location = new Point(0, 84), Size = new Size(650, 48), UseMnemonic = false };
            p.Controls.Add(btnNote);
            btnView = new RemapPad { Bounds = new Rectangle(0, 136, 662, 352), Connected = false };
            p.Controls.Add(btnView);
            btnCard = new PadCard { Bounds = new Rectangle(0, 136, 662, 330), Visible = false };
            p.Controls.Add(btnCard);

            BuildGameSirButtons(p);
            btnEdgePanel = new Panel { Bounds = new Rectangle(0, 44, 662, 538), Visible = false };
            p.Controls.Add(btnEdgePanel);
            btnEdgePanel.Controls.Add(new Label { Text = "Profile", Font = Ui.Bold, Location = new Point(0, 9), Size = new Size(70, 26) });
            btnSlotBtns = new Button[3];
            for (int i = 0; i < 3; i++)
            {
                int slot = i;
                var b = Ui.MakeButton(EdgeProfiles.SlotNames[i], new Rectangle(74 + i * 152, 0, 144, 40), false);
                b.Click += delegate { if (!btnBusy && btnSlot != slot) { btnSlot = slot; LoadEdgeButtons(); } };
                btnSlotBtns[i] = b;
                btnEdgePanel.Controls.Add(b);
            }
            btnInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 48), Size = new Size(650, 22), UseMnemonic = false };
            btnEdgePanel.Controls.Add(btnInfo);

            btnPad = new RemapPad { Bounds = new Rectangle(0, 80, 662, 352), Editable = true, Style = RemapPad.Edge };
            btnPad.MapChanged += delegate { UpdateButtonsDirty(); if (btnChips != null) btnChips.Invalidate(); };
            btnEdgePanel.Controls.Add(btnPad);
            // With a real picture of the controller: the picture on a card, and the buttons as tiles under it.
            btnEdgeCard = new PadCard { Bounds = new Rectangle(0, 76, 662, 186), Visible = false };
            btnChips = new RemapChips { Bounds = new Rectangle(0, 272, 662, 176), Pad = btnPad, Visible = false };
            btnEdgePanel.Controls.Add(btnEdgeCard);
            btnEdgePanel.Controls.Add(btnChips);
            int by = 456;
            btnSaveBtn = Ui.MakeButton("Save to controller", new Rectangle(0, by, 220, 42), true);
            btnSaveBtn.Click += delegate { AskSaveEdgeButtons(); };
            btnResetBtn = Ui.MakeButton("Reset to normal", new Rectangle(232, by, 180, 42), false);
            btnResetBtn.Click += delegate { var m = new byte[16]; for (int i = 0; i < 16; i++) m[i] = (byte)i; ShowEdgeMap(m); };
            btnReloadBtn = Ui.MakeButton("Read again", new Rectangle(424, by, 150, 42), false);
            btnReloadBtn.Click += delegate { LoadEdgeButtons(); };
            btnEdgePanel.Controls.AddRange(new Control[] { btnSaveBtn, btnResetBtn, btnReloadBtn });
            btnEdgePanel.Controls.Add(new Label
            {
                Text = "Click a tile to change a button. Switch profiles with Fn + Square, Cross or Circle.",
                Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, by + 46), Size = new Size(650, 34)
            });
        }

        void BuildGameSirButtons(Panel p)
        {
            gsPanel = new Panel { Bounds = new Rectangle(0, 44, 662, 538), Visible = false };
            p.Controls.Add(gsPanel);
            gsPanel.Controls.Add(new Label { Text = "Profile", Font = Ui.Bold, Location = new Point(0, 9), Size = new Size(70, 26) });
            gsProfileBtns = new Button[4];
            for (int i = 0; i < 4; i++)
            {
                int prof = i + 1;
                // wide enough for "Profile 3 (in use)"
                var b = Ui.MakeButton("Profile " + prof, new Rectangle(74 + i * 146, 0, 140, 40), false);
                b.Click += delegate { if (!gsBusy && gsProfile != prof) LoadGameSirButtons(prof); };
                gsProfileBtns[i] = b;
                gsPanel.Controls.Add(b);
            }
            gsInfo = new Label { Font = Ui.Small, ForeColor = Ui.Muted, Location = new Point(0, 48), Size = new Size(650, 22), UseMnemonic = false };
            gsPanel.Controls.Add(gsInfo);
            gsCard = new PadCard { Bounds = new Rectangle(0, 74, 662, 150) };
            gsPanel.Controls.Add(gsCard);
            gsChips = new GsChips { Bounds = new Rectangle(0, 232, 662, 196) };
            gsChips.Changed += delegate { UpdateGsDirty(); };
            gsPanel.Controls.Add(gsChips);

            gsPanel.Controls.Add(new Label { Text = "Rumble", Font = Ui.Bold, Location = new Point(0, 442), Size = new Size(72, 26) });
            gsRumble = new FlatCombo { Location = new Point(74, 438), Width = 110 };
            gsRumble.SelectedIndexChanged += delegate { if (gsFilling || gsEdit == null || gsRumble.SelectedIndex < 0) return; gsEdit.Rumble = gsRumbleSteps[gsRumble.SelectedIndex]; UpdateGsDirty(); };
            gsPanel.Controls.Add(gsRumble);
            gsDpad = new ToggleSwitch { Text = "Lock d-pad diagonals", Font = Ui.Bold, Location = new Point(206, 440), Size = new Size(220, 28) };
            gsDpad.CheckedChanged += delegate { if (gsFilling || gsEdit == null) return; gsEdit.DpadLock = gsDpad.Checked; UpdateGsDirty(); };
            gsAbxy = new ToggleSwitch { Text = "Swap A/B and X/Y", Font = Ui.Bold, Location = new Point(440, 440), Size = new Size(222, 28) };
            gsAbxy.CheckedChanged += delegate { if (gsFilling || gsEdit == null) return; gsEdit.AbxySwap = gsAbxy.Checked; UpdateGsDirty(); };
            gsPanel.Controls.Add(gsDpad);
            gsPanel.Controls.Add(gsAbxy);

            gsSaveBtn = Ui.MakeButton("Save to controller", new Rectangle(0, 486, 220, 42), true);
            gsSaveBtn.Click += delegate { SaveGameSirButtons(); };
            gsResetBtn = Ui.MakeButton("Reset buttons", new Rectangle(232, 486, 180, 42), false);
            gsResetBtn.Click += delegate
            {
                if (gsEdit == null) return;
                for (int i = 0; i < GsSettings.Count; i++) if (!GsSettings.IsExtra(i)) gsEdit.Map[i] = 0;
                gsChips.Invalidate(); UpdateGsDirty();
            };
            gsReloadBtn = Ui.MakeButton("Read again", new Rectangle(424, 486, 150, 42), false);
            gsReloadBtn.Click += delegate { LoadGameSirButtons(gsProfile); };
            gsPanel.Controls.AddRange(new Control[] { gsSaveBtn, gsResetBtn, gsReloadBtn });
        }

        // Reads a profile from the GameSir controller (0 = the one in use).
        void LoadGameSirButtons(int profile)
        {
            if (gsBusy) return;
            gsBusy = true;
            SetGsEnabled(false);
            gsInfo.Text = "Reading the controller...";
            GsSettings got = null;
            int inUse = -1;
            bool full = false;
            string err = null;
            RunInBackground(() =>
            {
                try
                {
                    using (var k = GameSirPad.Open(true))
                    {
                        if (k == null) { err = "none"; return; }
                        full = k.FullLayout;
                        inUse = k.CurrentProfile();
                        int prof = profile > 0 ? profile : inUse >= 1 && inUse <= 4 ? inUse : 1;
                        got = GsSettings.Read(k, prof);
                        if (got == null) err = "The controller didn't answer. Plug it in with the cable, close GameSir Connect, and click Read again.";
                    }
                }
                catch (Exception ex) { err = ex.Message; }
            }, () =>
            {
                gsBusy = false;
                if (err == "none") { gsPanel.Visible = false; ShowButtonsNote(); return; }
                gsPanel.Visible = true;
                btnNote.Visible = btnSub.Visible = btnView.Visible = btnCard.Visible = false;
                if (inUse >= 1) gsInUse = inUse;
                if (got == null)
                {
                    gsInfo.Text = err;
                    gsRead = gsEdit = null; gsChips.Settings = null; gsChips.Invalidate();
                    SetGsEnabled(false); gsReloadBtn.Enabled = true;
                    return;
                }
                gsProfile = got.Profile;
                gsRead = got; gsEdit = got.Clone();
                for (int i = 0; i < 4; i++)
                {
                    StyleChoice(gsProfileBtns[i], i + 1 == gsProfile);
                    gsProfileBtns[i].Text = "Profile " + (i + 1) + (i + 1 == gsInUse ? " (in use)" : "");
                }
                // kept short so it fits on one line; the profile in use matters most (changes elsewhere do nothing until you switch)
                gsInfo.ForeColor = gsProfile == gsInUse || gsInUse < 1 ? Ui.Muted : Ui.Accent;
                gsInfo.Text = (gsProfile == gsInUse ? "Profile " + gsProfile + " is in use. Click a button to change it, then Save."
                              : gsInUse >= 1 ? "Profile " + gsProfile + " isn't in use (profile " + gsInUse + " is), so changes here only work after you switch."
                              : "Click a button to change it, then Save.") + (full ? "" : " Back buttons: use GameSir Connect.");
                ShowGsSettings();
                SetGsEnabled(true);
            });
        }

        void ShowGsSettings()
        {
            gsFilling = true;
            gsChips.Settings = gsEdit;
            gsChips.Invalidate();
            var steps = new List<int>(GsRumbleSteps);
            if (gsEdit.Rumble >= 0 && !steps.Contains(gsEdit.Rumble)) { steps.Add(gsEdit.Rumble); steps.Sort(); }
            gsRumble.Items.Clear();
            foreach (int v in steps) gsRumble.Items.Add(v == 0 ? "Off" : v + "%");
            gsRumbleSteps = steps.ToArray();
            gsRumble.SelectedIndex = Math.Max(0, steps.IndexOf(Math.Max(0, gsEdit.Rumble)));
            gsDpad.Checked = gsEdit.DpadLock;
            gsAbxy.Checked = gsEdit.AbxySwap;
            gsFilling = false;
            UpdateGsDirty();
        }
        int[] gsRumbleSteps = GsRumbleSteps;

        void UpdateGsDirty()
        {
            if (gsSaveBtn == null) return;
            // also on a profile that isn't in use, so its buttons can be put on the one in use
            gsSaveBtn.Enabled = !gsBusy && gsEdit != null && (!gsEdit.SameAs(gsRead) || (gsInUse >= 1 && gsInUse <= 4 && gsEdit.Profile != gsInUse));
        }

        void SetGsEnabled(bool on)
        {
            gsChips.Enabled = gsRumble.Enabled = gsDpad.Enabled = gsAbxy.Enabled = on;
            foreach (var b in gsProfileBtns) b.Enabled = on;
            gsResetBtn.Enabled = gsReloadBtn.Enabled = on;
            if (on) UpdateGsDirty(); else gsSaveBtn.Enabled = false;
        }

        void SaveGameSirButtons()
        {
            if (gsBusy || gsEdit == null || gsRead == null) return;
            SaveGameSirTo(gsEdit.Clone(), gsRead, 0);
        }

        // Saves edit (read as "before") to its profile, and to profile "alsoTo" too when that's 1-4.
        void SaveGameSirTo(GsSettings edit, GsSettings before, int alsoTo)
        {
            if (edit == null || before == null) return;
            if (BlockedByGame("saving makes the controller reconnect for a moment.")) return;
            if (gsBusy)
            {
                // still reading the controller after the last save: go ahead as soon as it's done
                if (alsoTo < 1) return;
                var wait = new System.Windows.Forms.Timer { Interval = 200 };
                int tries = 0;
                wait.Tick += delegate { if (gsBusy && ++tries < 50) return; wait.Stop(); wait.Dispose(); if (!gsBusy) SaveGameSirTo(edit, before, alsoTo); };
                wait.Start();
                return;
            }
            gsBusy = true;
            SetGsEnabled(false);
            gsInfo.Text = "Saving...";
            string err = null;
            bool connectOpen = false;
            RunInBackground(() =>
            {
                try { connectOpen = Process.GetProcessesByName("GameSir Connect").Length > 0; } catch { }
                try
                {
                    using (var k = GameSirPad.Open(true))
                    {
                        if (k == null) { err = "The controller isn't plugged in."; return; }
                        if (alsoTo < 1)
                        {
                            err = edit.Write(k, before);
                            return;
                        }
                        // The same buttons on the other profile: read it, then change only what differs there.
                        var there = GsSettings.Read(k, alsoTo);
                        if (there == null) { err = "The controller didn't answer for profile " + alsoTo + "."; return; }
                        var copy = there.Clone();
                        for (int i = 0; i < GsSettings.Count; i++) if (copy.Has[i] && edit.Has[i]) copy.Map[i] = edit.Map[i];
                        copy.Rumble = edit.Rumble; copy.DpadLock = edit.DpadLock; copy.AbxySwap = edit.AbxySwap;
                        err = copy.Write(k, there);
                    }
                }
                catch (Exception ex) { err = ex.Message; }
            }, () =>
            {
                gsBusy = false;
                int prof = alsoTo >= 1 ? alsoTo : edit.Profile;
                if (err != null) { SetStatus("Not saved: " + err); gsInfo.Text = err; SetGsEnabled(true); return; }
                // GameSir Connect can put its own copy of the buttons back while it's open.
                string tail = connectOpen ? " Close GameSir Connect, or it may change them back." : "";
                // Changes to a profile that isn't in use do nothing until you switch to it, so offer the one in use too.
                int use = gsInUse;
                if (alsoTo < 1 && use >= 1 && use <= 4 && edit.Profile != use)
                    ShowConfirmBox("Saved to profile " + edit.Profile + ", but the controller is using profile " + use + ". Put these buttons on profile " + use + " too?" + tail, "", "Save",
                        () => SaveGameSirTo(edit, edit, use));
                else SetStatus("Saved to profile " + prof + " on the controller." + tail);
                LoadGameSirButtons(prof);
            });
        }

        void ShowButtonsNote()
        {
            btnNote.Visible = btnSub.Visible = true;
            UpdatePadPictures(devs != null ? devs.Controller : null);
            btnNote.Text = "Here is your GameSir controller. Press a button to test it. Its settings can't be changed from GearDeck; use GameSir Connect.";
        }

        void RefreshButtonsPage()
        {
            bool present = false;
            RunInBackground(() => { try { present = EdgeProfiles.Present(); } catch { } }, () =>
            {
                btnIsEdge = present;
                btnEdgePanel.Visible = present;
                btnNote.Visible = btnSub.Visible = !present;
                if (present) gsPanel.Visible = false;
                UpdatePadPictures(devs != null ? devs.Controller : null);
                if (present) { btnNote.Text = ""; LoadEdgeButtons(); return; }
                if (devs != null && (devs.PadTarantula || devs.PadGameSir))
                {
                    btnNote.Text = "Reading your GameSir controller...";
                    LoadGameSirButtons(gsPanel.Visible ? gsProfile : 0);
                }
                else if (devs != null && devs.PadSony)
                    btnNote.Text = "Here is your PlayStation controller. Press a button to test it. It doesn't store button changes inside the controller, so they can't be changed here.";
                else if (devs != null && (devs.PadXInput || devs.PadOther))
                    btnNote.Text = "Here is your controller. Press a button to test it. It doesn't store button changes that GearDeck can edit.";
                else
                    btnNote.Text = btnView.Connected ? "Here is your controller. Press a button to test it." : "No controller found. Plug one in with a cable.";
            });
        }

        // Shows the real picture of the controller when its maker's app has one on this PC, otherwise the drawing.
        void UpdatePadPictures(string padName)
        {
            if (gsPanel != null && gsPanel.Visible)
            {
                btnView.Visible = btnCard.Visible = false;
                var pic = PadPhotos.For(padName);
                string line = btnView.PressedText();
                if (gsCard.Photo != pic || gsCard.Title != padName || gsCard.Sub != line)
                {
                    gsCard.Photo = pic; gsCard.Title = padName; gsCard.Sub = line;
                    gsCard.Invalidate();
                }
                return;
            }
            bool edge = btnIsEdge;
            var photo = edge || btnView.Connected ? PadPhotos.For(padName) : null;
            btnView.Visible = !edge && photo == null;
            btnCard.Visible = !edge && photo != null;
            btnPad.Visible = photo == null;
            btnEdgeCard.Visible = btnChips.Visible = photo != null;
            if (photo == null) return;
            var card = edge ? btnEdgeCard : btnCard;
            string sub = (edge ? btnPad : btnView).PressedText();
            if (card.Photo != photo || card.Title != padName || card.Sub != sub)
            {
                card.Photo = photo; card.Title = padName; card.Sub = sub;
                card.Invalidate();
            }
        }

        void LoadEdgeButtons()
        {
            if (btnBusy) return;
            btnBusy = true;
            SetEdgeButtonsEnabled(false);
            btnInfo.Text = "Reading the " + EdgeProfiles.SlotNames[btnSlot] + " profile...";
            for (int i = 0; i < 3; i++) StyleChoice(btnSlotBtns[i], i == btnSlot);
            int slot = btnSlot;
            EdgeProfiles.Profile pr = null;
            RunInBackground(() => { try { pr = EdgeProfiles.Read(slot); } catch { } }, () =>
            {
                btnBusy = false;
                btnProfile = pr;
                if (pr == null) { btnInfo.Text = "Couldn't read this profile. Plug the controller in with the USB cable and click Read again."; btnReloadBtn.Enabled = true; return; }
                btnInfo.Text = pr.Empty ? "This profile is empty. Saving creates it (as a copy of the default profile, named GearDeck)."
                                        : "Profile \"" + pr.Name + "\". Click a button below to change it, then click Save to controller.";
                ShowEdgeMap(pr.Map);
                SetEdgeButtonsEnabled(true);
            });
        }

        static void StyleChoice(Button b, bool on)
        {
            b.BackColor = on ? Ui.Accent : Ui.ButtonBg;
            b.ForeColor = on ? Color.White : Ui.ButtonText;
            b.FlatAppearance.BorderColor = on ? Ui.Accent : Ui.ButtonBorder;
        }

        void ShowEdgeMap(byte[] map)
        {
            btnPad.SetMap(map);
            btnChips.Invalidate();
            UpdateButtonsDirty();
        }

        byte[] EdgeMapFromScreen() { return (byte[])btnPad.Map.Clone(); }

        void UpdateButtonsDirty()
        {
            if (btnSaveBtn == null) return;
            bool changed = btnProfile != null && (btnProfile.Empty || !EdgeMapFromScreen().SequenceEqual(btnProfile.Map));
            btnSaveBtn.Enabled = !btnBusy && btnProfile != null && changed;
        }

        void SetEdgeButtonsEnabled(bool on)
        {
            btnPad.Enabled = btnChips.Enabled = on;
            foreach (var b in btnSlotBtns) b.Enabled = on;
            btnResetBtn.Enabled = btnReloadBtn.Enabled = on;
            UpdateButtonsDirty();
            if (!on) btnSaveBtn.Enabled = false;
        }

        void AskSaveEdgeButtons()
        {
            if (btnBusy || btnProfile == null) return;
            ShowConfirmBox("Save these buttons to the " + EdgeProfiles.SlotNames[btnSlot] + " profile?", "", "Save", SaveEdgeButtons);
        }

        void SaveEdgeButtons()
        {
            if (btnBusy) return;
            btnBusy = true;
            SetEdgeButtonsEnabled(false);
            int slot = btnSlot;
            var map = EdgeMapFromScreen();
            string err = null;
            btnInfo.Text = "Saving...";
            RunInBackground(() => { try { err = EdgeProfiles.Write(slot, map, "GearDeck"); } catch (Exception ex) { err = ex.Message; } }, () =>
            {
                btnBusy = false;
                if (err != null) { SetStatus("Buttons not saved: " + err); btnInfo.Text = err; SetEdgeButtonsEnabled(true); return; }
                SetStatus("Buttons saved to the " + EdgeProfiles.SlotNames[slot] + " profile. Use it with Fn + " + EdgeProfiles.SlotNames[slot] + ".");
                LoadEdgeButtons();
            });
        }

        // ---------------- in-app confirm box (used instead of Windows pop-ups)

        Button confirmBtn, confirmCancelBtn;
        Action pendingConfirm;

        // Asks in the status line and lights up Confirm / Cancel at the bottom right (no pop-up).
        void ShowConfirmBox(string title, string text, string yesText, Action onYes)
        {
            pendingConfirm = onYes;
            confirmBtn.Visible = confirmCancelBtn.Visible = true;
            confirmBtn.BringToFront(); confirmCancelBtn.BringToFront();
            SetStatus(title + "  Click Confirm (bottom right) to go ahead.");
        }

        void CloseConfirmBox()
        {
            if (confirmBtn == null || (pendingConfirm == null && !confirmBtn.Visible)) return;
            pendingConfirm = null;
            confirmBtn.Visible = confirmCancelBtn.Visible = false;
        }

        // ---------------- low controller battery warning

        System.Windows.Forms.Timer batteryTimer;
        bool lowBatteryWarned;

        void CheckLowBattery()
        {
            int pct = -1; bool charging = false, wired = false; string who = "Your controller";
            try
            {
                if (psLive != null && psLive.Battery >= 0) { pct = psLive.Battery; charging = psLive.Charging; who = psLive.Name; }
                else if (swLive != null && swLive.Alive && swLive.Battery >= 0) { pct = swLive.Battery; charging = swLive.Charging; who = swLive.Name; }
                else
                    for (int i = 0; i < 4 && pct < 0; i++)
                    {
                        Pad.Battery b;
                        if (Pad.GetBattery(i, 0, out b) != 0) continue;
                        if (b.Type == 1) { charging = wired = true; pct = 100; }
                        else if (b.Type == 2 || b.Type == 3) pct = b.Level == 0 ? 5 : b.Level == 1 ? 15 : b.Level == 2 ? 50 : 100;
                    }
            }
            catch { return; }
            // Battery next to the controller's name in the sidebar, like G HUB and Synapse show it.
            if (devs != null && devs.Controller != null && navButtons != null)
            {
                string sub = devs.Controller + (pct >= 0 && !wired ? "  ·  " + (charging ? "charging " : "") + pct + "%" : "");
                if (navButtons[2].Sub != sub) { navButtons[2].Sub = sub; navButtons[2].Invalidate(); }
            }
            if (pct < 0) return;
            if (charging || pct > 30) { lowBatteryWarned = false; return; }
            if (pct > 20 || lowBatteryWarned) return;
            lowBatteryWarned = true;
            try { tray.ShowBalloonTip(5000, "Controller battery low", who + " is at about " + pct + "%. Plug it in soon.", ToolTipIcon.Warning); } catch { }
        }

        // ---------------- settings backup (App page)

        void BackupSettings()
        {
            if (saveTimer != null && saveTimer.Enabled) SaveNow();
            using (var d = new SaveFileDialog { Filter = "GearDeck backup (*.txt)|*.txt", FileName = "GearDeck settings backup " + DateTime.Now.ToString("yyyy-MM-dd") + ".txt" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(d.FileName, Store.MakeBackup(), new UTF8Encoding(false)); SetStatus("Settings backed up to " + d.FileName); }
                catch (Exception ex) { SetStatus("Couldn't save the backup: " + ex.Message); }
            }
        }

        void RestoreSettings()
        {
            using (var d = new OpenFileDialog { Filter = "GearDeck backup (*.txt)|*.txt|All files (*.*)|*.*" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    if (new FileInfo(d.FileName).Length > 4 * 1024 * 1024) throw new InvalidDataException("That file is too big to be a GearDeck backup.");
                    Store.RestoreBackup(File.ReadAllText(d.FileName));
                }
                catch (Exception ex) { SetStatus("Couldn't restore: " + ex.Message); return; }
                if (saveTimer != null) saveTimer.Stop();
                SetStatus("Settings restored. GearDeck is restarting to load them...");
                RestartAfterExit = true;
                QuitApp();
            }
        }

        // ---------------- app page

        void RefreshAppPage()
        {
            loading = true;
            bool inst = Installer.IsInstalled;
            if (Store.IsRunningInstalled)
                installInfo.Text = "GearDeck is installed. It is in your Start menu and on your desktop.";
            else if (inst)
                installInfo.Text = "GearDeck is installed. It is in your Start menu and on your desktop. (This window is a separate copy.)";
            else
                installInfo.Text = "GearDeck is not installed yet. Install it to get a Start menu and desktop shortcut.";
            // Installed: "Check for updates" takes the install button's place. Not installed: Install, and the check goes to the bottom.
            installBtn.Visible = !inst;
            installBtn.Text = "Install on this PC";
            if (inst) { Place(appUpdateBtn, new Rectangle(0, 100, 240, 46)); PlaceX(versionLabel, 442, 552); }
            else { Place(appUpdateBtn, new Rectangle(442, 544, 208, 34)); PlaceX(versionLabel, 442, 520); }
            uninstallBtn.Enabled = inst;
            chkStartup.Enabled = inst;
            if (startupDesc != null) startupDesc.Text = StartupText + (inst ? "" : " (Install first.)");
            chkStartup.Checked = Store.StartWithWindows;
            chkTray.Checked = Store.TrayMode;
            loading = false;
            RefreshPublishButton();
        }

        // First start from a downloaded folder: offer to install, once, so people don't have to find the App page.
        void OfferInstall()
        {
            try
            {
                if (Store.IsRunningInstalled || Installer.IsInstalled || Store.PublishDir != null || Store.AskedInstall) return;
                Store.AskedInstall = true;
            }
            catch { return; }
            ShowConfirmBox("Welcome! Install GearDeck on this PC? It adds it to your Start menu and desktop and keeps it up to date (Cancel to just try it from this folder).", "", "Install", () =>
            {
                try { Installer.Install(); }
                catch (Exception ex) { SetStatus("Could not install: " + ex.Message); return; }
                SetStatus("Installed. Opening the installed GearDeck...");
                LaunchInstalledAfterExit = true;
                QuitApp();
            });
        }

        void DoInstall()
        {
            try { Installer.Install(); }
            catch (Exception ex) { SetStatus("Could not install: " + ex.Message); return; }
            RefreshAppPage();
            ShowConfirmBox("Installed! GearDeck is in your Start menu and on your desktop. Switch to the installed app now?", "", "Switch", () =>
            {
                LaunchInstalledAfterExit = true;
                QuitApp();
            });
        }

        void DoUninstall()
        {
            ShowConfirmBox("Remove GearDeck from this PC? Your devices stay set up the way they are now.", "", "Remove", DoUninstallNow);
        }

        void DoUninstallNow()
        {
            bool later;
            try { later = Installer.Uninstall(); }
            catch (Exception ex) { SetStatus("Could not remove: " + ex.Message); return; }
            if (later)
            {
                SetStatus("Removed. GearDeck is closing...");
                DeleteInstallAfterExit = true;
                QuitApp();
            }
            else
            {
                RefreshAppPage();
                SetStatus("Removed from this PC.");
            }
        }

        // ---------------- window / tray

        public void ShowFromTray()
        {
            if (!Visible)
            {
                baseline = MouseState.ReadFromWindows().Normalized();
                ShowState(baseline);
                RefreshAppPage();
            }
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        void QuitApp()
        {
            exiting = true;
            Close();
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason != CloseReason.UserClosing && !exiting) return;

            if (saveTimer != null && saveTimer.Enabled) SaveNow();

            if (!exiting && Store.TrayMode)
            {
                e.Cancel = true;
                Hide();
                if (!trayHintShown)
                {
                    trayHintShown = true;
                    tray.ShowBalloonTip(3000, "GearDeck is still running", "Click the GearDeck gear icon next to the clock to open it.", ToolTipIcon.Info);
                }
            }
        }

        static void OpenUri(string uri)
        {
            try { Process.Start(uri); } catch { }
        }
    }

    // ------------------------------------------------------------------ Updates
    // Checks an online folder for a newer GearDeck. The folder holds update.txt:
    //   version=1.5
    //   notes=What changed
    //   GearDeck.cs=<sha256>
    //   GearDeck.ps1=<sha256>
    //   (MouseSettings.cs and .ps1 are the same files, for copies older than 1.5)
    //   app.ico=<sha256>
    // plus those files. Every file must match its checksum and the new code must build before anything is
    // replaced; the old files are kept as .bak so the launcher can fall back to them.
    public static class Updater
    {
        public const string Version = "1.8.26";
        // Shown once after GearDeck updates to this version.
        public const string WhatsNew = "More GravaStar mice: DPI and polling rate now work on the GravaStar S1, S1 Pro and R1 too (by cable or their receiver), next to the Mercury M1, M2, X, X Air and X Pro.\n\nSmoother loading: pages draw all at once instead of box by box, and the Monitor menu puts fresh values into its rows instead of rebuilding them.\n\nMonitor menu: much faster. Best settings sends every value at once and checks them together, waits only until the monitor is ready after its reset (not a fixed 4 seconds), and does all your monitors at the same time. The menu shows right away (GearDeck reads it in the background when it opens) and refreshes the values while you look.\n\nMonitor: faster. GearDeck now notices display changes the moment they happen (even before you open the Monitor page), remembers each display's list of modes instead of asking Windows again every time, switches several displays in one go with Best settings, and sends brightness and other monitor-menu changes sooner.\n\nSpacing: every page sits lower under the tabs, with more room at the top, the sliders on Mouse, Keyboard and Vibration have more room between them, and the DualSense Edge button tiles have gaps and no longer cut off their text.\n\nController pictures: the PlayStation and Xbox buttons and the D-pad arrows are now drawn as even, centered shapes, with more room between all the buttons.\n\nNew Game profiles (Network): pick your games - Call of Duty (Modern Warfare 4, Warzone), Battlefield 6, VALORANT, Counter-Strike 2 and more - and Windows gives their internet traffic top priority whenever the game is open, from the moment your PC turns on. The page shows which game is open right now.\n\nSafe to keep open while you play: GearDeck never touches a game (no added input, no hooks, nothing read from a game), and while a game is open it waits with anything that would interrupt a match - network tests and changes, saving to the controller, changing the controller polling rate - and the Input delay meter stops reading the controller.\n\nNew Optimization tab (next to Input delay): the Windows settings that make games run smoother in one place - Game Mode, Game Bar recording, the controller button that opens Game Bar, optimizations and variable refresh rate for windowed games, the high performance power plan, USB selective suspend, PCI Express power saving, pointer precision, the Sticky Keys pop-ups, Windows tips, animation and transparency effects. Plus shortcuts to graphics settings and startup apps. Each shows whether it is best for games; Best for games sets them all, Undo puts back what you had.\n\nNew Input delay section: turn on \"Check input delay\" and GearDeck shows, live, how much delay your mouse, keyboard, controller and display add (from their real polling and refresh rates) and your ping and jitter to your router and the internet. Turn it off and nothing is measured. Network: new Test settings button tries every setting GearDeck tunes on the adapter you're using (interrupt moderation, flow control, buffers and more; power saving, checksum and large send offloads are tried as groups so it takes a couple of minutes), measures your router ping for each, and keeps the fastest, or GearDeck's pick when it's just as fast (one Windows OK, Stop any time, Undo puts it back). GameSir Buttons: it now says clearly which profile the controller is using (changes to another profile do nothing until you switch), and offers to put your buttons on that profile too. Tarantula CE: every button can now be changed, including C1-C4 and T1-T3. Fixes: GameSir profile buttons and the screen test cards no longer cut their text off, and Start with Windows only says \"Install first\" when GearDeck isn't installed. Updates: the safety check no longer gets blocked by Smart App Control, which made a new version look like \"you have the newest version\".\n\nNew Network section: GearDeck finds every Ethernet and Wi-Fi adapter in your PC and, with one click (Test settings), sets it for low ping using what that adapter's own driver offers (power saving off, bigger buffers and more), then tests the settings that change ping and keeps the fastest. Untick any setting you don't want changed (GearDeck remembers). Undo puts everything back, and Windows defaults sets them to what the adapter's driver starts with. No more pop-up windows: GearDeck asks in the bottom bar with a Confirm button instead. New Layout tab next to App: put the sidebar on the left or right, make it compact (icons only), hide sections you don't use, and pick which section GearDeck opens on. Fix: with a Razer mouse plugged in, the Keyboard section could show the mouse's name (like a Huntsman Mini showing as Viper V3 Pro): GearDeck now reads each device's name and tells keyboards from mice. More GravaStar gear: every GravaStar magnetic keyboard (Mercury V60, V60 Pro, V75, V75 Pro, V75 Lite and newer) gets polling rate, key response, the key travel test and lights; GravaStar Mercury M1, M2, X, X Air and X Pro mice get DPI and polling rate.\n\nGameSir G7 Pro 8K: Jitter/Smooth (GameSir's stick filtering) on the Sticks tab. Pick the left or right stick and set it from -10 (Jitter: adds tiny shakes that set off aim assist in some games) to +10 (Smooth), then Save to controller. Fixes: if something unexpected goes wrong, GearDeck keeps running and tells you instead of closing; monitors with an unusual settings list no longer leave the Monitor menu empty; Name settings no longer closes the app if the monitor turns off while it watches. Auto switch and Profiles have been removed (your settings save by themselves); Back up settings and Restore backup are now at the bottom of the App page.\n\nMonitor: a new Identify button shows a big number and the name on each screen, so you know which display is which (click one to pick it). Monitor menu: finds settings your monitor answers but leaves off its list (like black levels and sound on many monitors), tests each one once and only shows the ones that really change (some are locked in modes like FPS: switch to User mode and press Read again to test them again). Settings that move in steps (like sharpness in 10s) or jump to the nearest preset now show what the monitor picked instead of saying it was ignored. Undo best no longer switches some monitors to User color mode.\n\nMonitor menu: Name settings learns what your monitor's own settings are called (change one with the monitor's buttons and GearDeck finds it), more of the monitor's settings show up, the menu loads much more reliably, and Best settings now uses what the most-viewed monitor settings videos on YouTube recommend, on every monitor at once (brightness 30, factory contrast and colors, 6500 K, neutral sharpness and color, sharpest resolution and fastest refresh rate, with Undo), and tells you when an overclock setting in the monitor is off. For the 59 monitors TFTCentral has tested, an Expert guide button opens their best settings guide for it.\n\nNew Monitor menu tab: change the settings in your monitor's own menu from GearDeck, like picture mode, color temperature, input, black levels, color tuning and settings only your monitor has. GearDeck asks each monitor what it offers, so it works with any monitor that has DDC/CI on. Best settings picks accurate, neutral colors from what your monitor offers, plus the sharpest resolution and fastest refresh rate, with Undo. Changes are saved in the monitor so they stay after it turns off.\n\nNew Monitor page: Best settings puts every display at its sharpest resolution and fastest refresh rate in one click. You can also change resolution, refresh rate, orientation, main display and HDR (anything that could black out the screen goes back by itself unless you keep it), the monitor's own brightness, contrast, sharpness, volume and color, and full-screen tests for dead pixels, glow, banding, black and white levels, and sharpness.\n\nMake the window bigger (or maximize it) and everything inside grows with it: text, buttons, pictures and the sidebar.\n\nNew look: tabs with icons in one rounded bar, and green dots in the sidebar for what's connected.\n\nController test: the sticks leave a trail, a range test shows how round each stick's reach is, and stick health tiles show drift, noise, the deadzone to use, roundness and reach. Each drift check is saved so you can see if a stick gets worse.\n\nGameSir: a new Sticks tab. Pick a stick or trigger, then set its center deadzone, where full input is reached, and its lowest and highest output with sliders, exact numbers or quick picks, and watch the graph change. Use drift check sets the deadzone from your last drift test. Stick bit depth (12 down to 8 bit) is on the controller Settings tab.";
        // Where updates come from; options.txt "updateurl" overrides it.
        public const string DefaultFeed = "https://raw.githubusercontent.com/zythe27/GearDeck/main/";
        static readonly string[] Files = { "GearDeck.cs", "GearDeck.ps1", "app.ico" };

        public static string Feed
        {
            get
            {
                string u = Store.UpdateUrl;
                if (string.IsNullOrEmpty(u)) u = DefaultFeed;
                if (string.IsNullOrEmpty(u)) return null;
                return u.EndsWith("/") ? u : u + "/";
            }
        }

        public class Result { public string NewVersion, Notes, Error; public bool Installed; }

        static System.Net.WebClient Client()
        {
            try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; } catch { }
            var w = new System.Net.WebClient();
            w.Headers[System.Net.HttpRequestHeader.UserAgent] = "GearDeck-Updater";
            w.Headers[System.Net.HttpRequestHeader.CacheControl] = "no-cache";
            return w;
        }

        static string Url(string feed, string file, string query)
        {
            return feed.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? feed + file + "?" + query : feed + file;
        }

        // GitHub's raw file address is cached for up to 5 minutes; its API isn't, so a new version shows up right away.
        static string ApiUrl(string feed, string file)
        {
            var m = Regex.Match(feed, @"^https://raw\.githubusercontent\.com/([^/]+)/([^/]+)/([^/]+)/$", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return "https://api.github.com/repos/" + m.Groups[1].Value + "/" + m.Groups[2].Value + "/contents/" + Uri.EscapeDataString(file) + "?ref=" + Uri.EscapeDataString(m.Groups[3].Value);
        }

        public static bool LastUsedApi;

        static byte[] Download(string feed, string file, string query)
        {
            string api = ApiUrl(feed, file);
            if (api != null)
            {
                try
                {
                    using (var w = Client())
                    {
                        w.Headers[System.Net.HttpRequestHeader.Accept] = "application/vnd.github.raw";
                        var data = w.DownloadData(api);
                        LastUsedApi = true;
                        return data;
                    }
                }
                catch { }   // over GitHub's hourly limit or offline: use the raw address instead
            }
            LastUsedApi = false;
            using (var w = Client()) return w.DownloadData(Url(feed, file, query));
        }

        // The version everyone gets right now, or null when it can't be read.
        public static string LiveVersion()
        {
            try
            {
                string feed = Feed;
                if (feed == null) return null;
                string text = Encoding.UTF8.GetString(Download(feed, "update.txt", "t=" + DateTime.UtcNow.Ticks)).TrimStart((char)0xFEFF);
                foreach (var line in text.Split('\n'))
                    if (line.StartsWith("version=", StringComparison.OrdinalIgnoreCase)) return line.Substring(8).Trim();
            }
            catch { }
            return null;
        }

        public static bool Newer(string a, string b)
        {
            Version va, vb;
            return System.Version.TryParse(a, out va) && System.Version.TryParse(b, out vb) && va > vb;
        }

        static string Sha256(byte[] data)
        {
            using (var h = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        // Builds the new code in memory the same way the launcher does, so a broken update is never installed.
        static string BuildError(string code)
        {
            // Compile to a temp file and never load it: Windows (Smart App Control) can block loading freshly built code,
            // which used to make a good update look like "no update".
            string outFile = Path.Combine(Path.GetTempPath(), "gdcheck_" + Guid.NewGuid().ToString("N") + ".dll");
            try
            {
                using (var cp = new Microsoft.CSharp.CSharpCodeProvider())
                {
                    var p = new System.CodeDom.Compiler.CompilerParameters { GenerateInMemory = false, OutputAssembly = outFile, TreatWarningsAsErrors = false };
                    foreach (var r in new[] { "System.dll", "System.Core.dll", "System.Windows.Forms.dll", "System.Drawing.dll" }) p.ReferencedAssemblies.Add(r);
                    var res = cp.CompileAssemblyFromSource(p, code);
                    foreach (System.CodeDom.Compiler.CompilerError e in res.Errors)
                        if (!e.IsWarning) return "line " + e.Line + ": " + e.ErrorText;
                }
            }
            finally { try { File.Delete(outFile); } catch { } try { File.Delete(Path.ChangeExtension(outFile, ".pdb")); } catch { } }
            return null;
        }

        // The folder GearDeck is made in, when this PC has one (only the maker's PC: it holds the publish script).
        // That copy is the "test version": it updates from this folder, before anything goes out to everyone.
        public static string TestSource()
        {
            try
            {
                string dir = Store.PublishDir;
                if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "Publish-GearDeck.ps1"))) return null;
                if (Files.Any(n => !File.Exists(Path.Combine(dir, n)))) return null;
                if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(Store.AppDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
                return dir;
            }
            catch { return null; }
        }

        static Result CheckTest(string src, bool install)
        {
            var r = new Result();
            try
            {
                var got = new Dictionary<string, byte[]>();
                foreach (var f in Files) got[f] = File.ReadAllBytes(Path.Combine(src, f));
                string code = Encoding.UTF8.GetString(got["GearDeck.cs"]);
                var m = Regex.Match(code, "public const string Version = \"([0-9.]+)\";");
                if (!m.Success) return r;
                string ver = m.Groups[1].Value;
                if (Newer(Version, ver)) return r;                       // never go back to an older version
                bool same = true;
                foreach (var f in Files)
                {
                    string cur = Path.Combine(Store.AppDir, f);
                    if (!File.Exists(cur) || Sha256(File.ReadAllBytes(cur)) != Sha256(got[f])) { same = false; break; }
                }
                if (same) return r;
                // Same number as now: it's a newer test build of this version, so say when it was saved.
                string when = "";
                try { when = File.GetLastWriteTime(Path.Combine(src, "GearDeck.cs")).ToShortTimeString(); } catch { }
                r.NewVersion = ver == Version ? ver + " (new test build" + (when.Length > 0 ? " saved " + when : "") + ")" : ver;
                r.Notes = "your test version";
                if (!install) return r;
                string err = BuildError(code);
                if (err != null) { r.Error = "The test version doesn't build yet (" + err + "). Nothing was changed."; return r; }
                PutInPlace(got);
                r.Installed = true;
            }
            catch (FileLoadException ex) { r.Error = "Couldn't take the test version (" + ex.Message + ")."; }   // say it, don't hide it
            catch (IOException) { }                                     // being saved right now: try again next time
            catch (Exception ex) { r.Error = "Couldn't take the test version (" + ex.Message + ")."; }
            return r;
        }

        static void PutInPlace(Dictionary<string, byte[]> got)
        {
            string dir = Store.AppDir;
            foreach (var f in Files) File.WriteAllBytes(Path.Combine(dir, f + ".new"), got[f]);
            foreach (var f in Files)
            {
                string cur = Path.Combine(dir, f), bak = cur + ".bak", nw = cur + ".new";
                if (File.Exists(cur)) File.Copy(cur, bak, true);
                File.Copy(nw, cur, true);
                File.Delete(nw);
            }
        }

        // Looks for a newer version and, when install is true, puts it in place. Runs on a background thread.
        public static Result Check(bool install)
        {
            string test = TestSource();
            if (test != null) return CheckTest(test, install);
            var r = new Result();
            string feed = Feed;
            if (feed == null) { r.Error = "No update place is set up yet."; return r; }
            try
            {
                string text;
                text = Encoding.UTF8.GetString(Download(feed, "update.txt", "t=" + DateTime.UtcNow.Ticks)).TrimStart((char)0xFEFF);
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in text.Split('\n'))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                string ver;
                if (!map.TryGetValue("version", out ver)) { r.Error = "The update file is missing its version."; return r; }
                string notes; map.TryGetValue("notes", out notes);
                if (!Newer(ver, Version)) return r;
                r.NewVersion = ver; r.Notes = notes;
                if (!install) return r;

                var got = new Dictionary<string, byte[]>();
                foreach (var f in Files)
                    {
                        string want;
                        if (!map.TryGetValue(f, out want)) { r.Error = "The update file doesn't list " + f + "."; return r; }
                        var data = Download(feed, f, "v=" + Uri.EscapeDataString(ver));
                        if (Sha256(data) != want.ToLowerInvariant()) { r.Error = f + " didn't download correctly (checksum mismatch). Nothing was changed."; return r; }
                        got[f] = data;
                    }
                string err = BuildError(Encoding.UTF8.GetString(got["GearDeck.cs"]));
                if (err != null) { r.Error = "Version " + ver + " didn't pass the safety build (" + err + "). Nothing was changed."; return r; }

                PutInPlace(got);
                r.Installed = true;
            }
            catch (UnauthorizedAccessException) { r.Error = "GearDeck can't write to its own folder (" + Store.AppDir + "). Move it to a folder you own, or use App → Install on this PC."; }
            catch (IOException ex) { r.Error = "Couldn't save the update (" + ex.Message + "). Nothing important was changed; try again later."; }
            catch (Exception ex) { r.Error = "Couldn't reach the update place (" + ex.Message + ")."; }
            return r;
        }
    }

    // ------------------------------------------------------------------ Start-up
    public static class Program
    {
        // Copies from before 1.5 have MouseSettings.cs / MouseSettings.ps1: give them the GearDeck names.
        // Returns true when the installed copy was moved to its new folder and has to be started from there.
        static bool MoveFromOldNames()
        {
            try
            {
                string dir = Store.AppDir;
                string oldCs = Path.Combine(dir, "MouseSettings.cs"), oldPs = Path.Combine(dir, "MouseSettings.ps1");
                if (!File.Exists(oldCs)) return false;
                File.Copy(oldCs, Path.Combine(dir, "GearDeck.cs"), true);
                if (File.Exists(oldPs))
                    File.WriteAllText(Path.Combine(dir, "GearDeck.ps1"), File.ReadAllText(oldPs).Replace("'MouseSettings.cs'", "'GearDeck.cs'"), new UTF8Encoding(true));
                string cmd = Path.Combine(dir, "Start GearDeck.cmd");
                if (File.Exists(cmd)) File.WriteAllText(cmd, File.ReadAllText(cmd).Replace("MouseSettings.ps1", "GearDeck.ps1"), new ASCIIEncoding());
                bool installed = string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(Store.OldInstallDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                if (installed)
                {
                    // Everything is copied and the shortcuts moved before anything old is removed,
                    // so a failure on the way leaves the old copy working.
                    Directory.CreateDirectory(Store.InstallDir);
                    foreach (var f in Store.AppFiles) File.Copy(Path.Combine(dir, f), Path.Combine(Store.InstallDir, f), true);
                    Installer.RefreshShortcuts();
                    if (Store.StartWithWindows) Store.StartWithWindows = true;
                    Store.AppDir = Store.InstallDir;
                    return true;
                }
                foreach (var n in new[] { "MouseSettings.cs", "MouseSettings.ps1" })
                    foreach (var ext in new[] { "", ".bak", ".new" })
                        try { File.Delete(Path.Combine(dir, n + ext)); } catch { }
                return false;
            }
            catch { return false; }
        }

        const string ShowEventName = "MouseSettingsApp_Show";

        // Anything that slips through is written to errors.txt (newest last, kept small) instead of crashing.
        public static void LogError(Exception ex)
        {
            if (ex == null) return;
            try
            {
                string file = Path.Combine(Store.DataDir, "errors.txt");
                Directory.CreateDirectory(Store.DataDir);
                if (File.Exists(file) && new FileInfo(file).Length > 200000) File.Delete(file);
                File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  GearDeck " + Updater.Version + "\r\n" + ex + "\r\n\r\n");
            }
            catch { }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            // Started by GearDeck with Windows' admin OK to change network adapter settings: do only that, with no window.
            foreach (var a in args)
            {
                if (a.StartsWith("--admin-net=", StringComparison.Ordinal)) { Environment.Exit(NetTuner.RunAdminJob(a.Substring(12))); return; }
                if (a.StartsWith("--admin-nettest=", StringComparison.Ordinal)) { Environment.Exit(NetTuner.RunAdminTest(a.Substring(16))); return; }
            }
            try { Native.SetProcessDPIAware(); } catch { }
            AppId.ForProcess();
            foreach (var a in args)
                if (a.StartsWith("--appdir=", StringComparison.OrdinalIgnoreCase)) Store.AppDir = a.Substring(9);
            bool hiddenStart = args.Any(a => a.TrimStart('-', '/').Equals("tray", StringComparison.OrdinalIgnoreCase));
            if (MoveFromOldNames())
            {
                // The installed copy moved to its new folder: start it from there and remove the old folder.
                try
                {
                    Process.Start(new ProcessStartInfo(Store.PowerShellExe, Store.LauncherArgs(Store.InstalledLauncher, hiddenStart ? "tray" : null))
                    { WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = true });
                    var psi = new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 6 > nul & rmdir /s /q \"" + Store.OldInstallDir + "\"");
                    psi.CreateNoWindow = true; psi.UseShellExecute = false;
                    Process.Start(psi);
                    return;
                }
                catch { Store.AppDir = Store.OldInstallDir; }
            }

            bool created;
            using (var mutex = new Mutex(true, "MouseSettingsApp_SingleInstance", out created))
            {
                if (!created)
                {
                    // Already running: bring that window to the front instead.
                    try { using (var existing = EventWaitHandle.OpenExisting(ShowEventName)) existing.Set(); } catch { }
                    return;
                }

                Application.EnableVisualStyles();
                try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (o, e) => MainForm.ReportError(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (o, e) => LogError(e.ExceptionObject as Exception);
                ThemeIcon.Ensure();
                try { if (Installer.IsInstalled && Store.StartWithWindows && !File.Exists(Store.StartupLink)) Store.StartWithWindows = true; } catch { }
                try { if (Installer.IsInstalled) Installer.TagShortcuts(); } catch { }
                bool hidden = hiddenStart;
                try
                {
                    int cc = Store.CustomColor;
                    if (cc != 0) Ui.Custom = Color.FromArgb(255, Color.FromArgb(cc));
                    Ui.ApplyMode(Ui.ModeIsDark(Store.Mode)); Ui.ApplyTheme(Store.Theme);
                }
                catch { }
                var form = new MainForm(hidden);

                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                var listener = new Thread(() =>
                {
                    while (true)
                    {
                        showEvent.WaitOne();
                        try { form.BeginInvoke(new Action(form.ShowFromTray)); } catch { }
                    }
                });
                listener.IsBackground = true;
                listener.Start();

                Application.Run(form);
                mutex.ReleaseMutex();

                if (form.RestartAfterExit && File.Exists(Path.Combine(Store.AppDir, Store.LauncherName)))
                    Process.Start(new ProcessStartInfo(Store.PowerShellExe, Store.LauncherArgs(Path.Combine(Store.AppDir, Store.LauncherName), null))
                    { WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = true });
                else if (form.LaunchInstalledAfterExit && File.Exists(Store.InstalledLauncher))
                    Process.Start(new ProcessStartInfo(Store.PowerShellExe, Store.LauncherArgs(Store.InstalledLauncher, null))
                    { WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = true });
                if (form.DeleteInstallAfterExit)
                    Installer.DeleteFolderLater();
            }
        }
    }
}
