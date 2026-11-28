// MonitorLock - keeps the windows on locked monitors where you put them,
// even when another monitor changes resolution (e.g. a game going fullscreen at 1920x1080).
// Each monitor can be locked or unlocked on its own by clicking the padlock on it in the panel
// (left-click the tray icon). Positions are stored relative to the monitor, so when Windows moves
// a monitor in the desktop layout the windows are put back on it. Windows are moved without
// activating them, so a fullscreen game keeps focus. Everything starts unlocked unless
// "Remember locked screens" is on, in which case the screens locked last time are locked again at start.
// The panel follows the portfolio design system (porcelain palette, Inter, paper grain, engraved press);
// fonts and the grain texture are embedded as resources by build.bat.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int idx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dpiX, out uint dpiY);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int val, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int val, int size);
    [DllImport("gdi32.dll")] public static extern IntPtr AddFontMemResourceEx(IntPtr data, uint len, IntPtr reserved, ref uint count);
    public const uint GW_OWNER = 4;
    public const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80;
    public const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_ASYNC = 0x4000;
    public const int SW_SHOWNOACTIVATE = 4, SW_MAXIMIZE = 3;
    public const int WM_DISPLAYCHANGE = 0x7E, WM_DPICHANGED = 0x02E0;

    // DPI of the monitor under a screen point (falls back to the system DPI on old Windows).
    public static float ScaleAt(Point p)
    {
        try
        {
            uint dx, dy;
            var mon = MonitorFromPoint(new POINT { X = p.X, Y = p.Y }, 2);
            if (GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx > 0) return dx / 96f;
        }
        catch { }
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
    }

    // Title bar in the panel's own colors (Windows 11 honours caption, text and border colors).
    public static void ThemeTitleBar(IntPtr hwnd, Theme t)
    {
        try
        {
            int dark = t.Dark ? 1 : 0; DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
            int border = ColorRef(t.Line); DwmSetWindowAttribute(hwnd, 34, ref border, 4);
            int caption = ColorRef(t.Bg); DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
            int text = ColorRef(t.Ink); DwmSetWindowAttribute(hwnd, 36, ref text, 4);
        }
        catch { }
    }
    static int ColorRef(Color c) { return c.R | (c.G << 8) | (c.B << 16); }
}

class Saved
{
    public IntPtr Hwnd; public string Title;
    public int RelX, RelY, W, H; public bool Maximized;
}

class MonitorState
{
    public string Device;
    public Rectangle LastBounds;
    public List<Saved> Windows = new List<Saved>();
}

class LockForm : Form
{
    NotifyIcon tray;
    readonly Dictionary<string, MonitorState> locks = new Dictionary<string, MonitorState>();
    Timer poll, settle;
    int settleRuns;
    DateTime lastChange = DateTime.MinValue;
    PanelForm panelForm;
    static readonly string logPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "MonitorLock.log");

    public LockForm()
    {
        ShowInTaskbar = false; WindowState = FormWindowState.Minimized; FormBorderStyle = FormBorderStyle.FixedToolWindow;
        Opacity = 0; Size = new Size(1, 1);
        tray = new NotifyIcon { Icon = Art.TrayIcon(false), Visible = true, Text = "monitorlock (nothing locked)" };
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Opening += (s, e) => BuildMenu();
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowPanel(); };
        BuildMenu();
        poll = new Timer { Interval = 1000 }; poll.Tick += (s, e) => Poll(); poll.Start();
        if (Settings.RememberLocks)
        {
            // Give the desktop a moment after sign-in, then lock the remembered screens again.
            var relock = new Timer { Interval = 1500 };
            relock.Tick += (s, e) => { relock.Stop(); relock.Dispose(); RestoreRemembered(); };
            relock.Start();
        }
        settle = new Timer { Interval = 400 }; settle.Tick += (s, e) => { RestoreAll("settle", false); if (++settleRuns >= 5) settle.Stop(); };
    }

    protected override void SetVisibleCore(bool value) { base.SetVisibleCore(false); if (!IsHandleCreated) CreateHandle(); }

    public static Screen Find(string dev) { if (dev == null) return null; foreach (var s in Screen.AllScreens) if (s.DeviceName == dev) return s; return null; }
    public static string Number(string dev) { return dev.Replace("\\\\.\\DISPLAY", ""); }

    // ---------- public API for the panel ----------
    public bool IsLocked(string dev) { return dev != null && locks.ContainsKey(dev); }
    public int WindowCount(string dev) { MonitorState m; return locks.TryGetValue(dev, out m) ? m.Windows.Count : 0; }
    public int LockedCount { get { return locks.Count; } }
    public int TotalWindows { get { int n = 0; foreach (var m in locks.Values) n += m.Windows.Count; return n; } }
    public void Toggle(string dev) { if (IsLocked(dev)) Unlock(dev); else { var s = Find(dev); if (s != null) Lock(s); } }
    public void RestoreNow() { RestoreAll("manual", false); }

    // ---------- remembered locks ----------
    public bool RememberLocks { get { return Settings.RememberLocks; } }

    public void SetRememberLocks(bool on)
    {
        Settings.RememberLocks = on;
        Settings.LockedScreens = on ? new List<string>(locks.Keys).ToArray() : new string[0];
        Log(on ? "remembering locked screens" : "stopped remembering locked screens");
    }

    void SaveRemembered() { if (Settings.RememberLocks) Settings.LockedScreens = new List<string>(locks.Keys).ToArray(); }

    void RestoreRemembered()
    {
        foreach (var dev in Settings.LockedScreens)
        {
            var s = Find(dev);
            if (s == null) { Log("remembered " + dev + " is not connected; skipped"); continue; }
            if (!IsLocked(dev)) Lock(s);
        }
    }
    public void ExitApp() { tray.Visible = false; Application.Exit(); }

    void BuildMenu()
    {
        var m = tray.ContextMenuStrip; m.Items.Clear();
        var t = Theme.Current();
        m.Renderer = new MenuRenderer(t);
        m.Font = Fonts.Get(FontWeight.Regular, 13f * Native.ScaleAt(Cursor.Position));
        m.ShowImageMargin = false; m.ShowCheckMargin = true;
        foreach (var s in Screen.AllScreens)
        {
            var dev = s.DeviceName;
            var it = new ToolStripMenuItem(string.Format("Lock screen {0} ({1}×{2}{3})", Number(dev), s.Bounds.Width, s.Bounds.Height, s.Primary ? ", main" : ""), null, (o, e) => Toggle(dev));
            it.Checked = IsLocked(dev);
            m.Items.Add(it);
        }
        m.Items.Add(new ToolStripSeparator());
        var r = new ToolStripMenuItem("Restore now", null, (o, e) => RestoreNow()); r.Enabled = locks.Count > 0; m.Items.Add(r);
        var remember = new ToolStripMenuItem("Remember locked screens", null, (o, e) => { SetRememberLocks(!RememberLocks); UpdateTray(); });
        remember.Checked = RememberLocks; m.Items.Add(remember);
        m.Items.Add(new ToolStripMenuItem("Open monitorlock", null, (o, e) => ShowPanel()));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem("Exit", null, (o, e) => ExitApp()));
        foreach (ToolStripItem item in m.Items) { item.ForeColor = t.Ink; item.Padding = new Padding(0, 3, 0, 3); }
    }

    void ShowPanel()
    {
        if (panelForm == null || panelForm.IsDisposed) panelForm = new PanelForm(this);
        var at = Cursor.Position;
        panelForm.Rescale(Native.ScaleAt(at));
        panelForm.RefreshView();
        var wa = Screen.FromPoint(at).WorkingArea;
        int gap = (int)Math.Round(12 * panelForm.UiScale);
        panelForm.StartPosition = FormStartPosition.Manual;
        panelForm.Location = new Point(wa.Right - panelForm.Width - gap, wa.Bottom - panelForm.Height - gap);
        panelForm.Show(); panelForm.Activate();
    }

    void UpdateTray()
    {
        var old = tray.Icon;
        tray.Icon = Art.TrayIcon(locks.Count > 0);
        if (old != null) old.Dispose();
        tray.Text = locks.Count == 0 ? "monitorlock (nothing locked)" : Trunc(string.Format("monitorlock: {0} screen(s), {1} windows locked", locks.Count, TotalWindows));
        if (panelForm != null && !panelForm.IsDisposed && panelForm.Visible) panelForm.RefreshView();
    }
    static string Trunc(string s) { return s.Length > 63 ? s.Substring(0, 63) : s; }

    // ---------- window discovery ----------
    static bool Cloaked(IntPtr h) { int v; return Native.DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0; }

    // top-level, visible, titled app windows whose centre is inside bounds
    static List<Saved> WindowsOn(Rectangle b, HashSet<IntPtr> skip)
    {
        var list = new List<Saved>();
        Native.EnumWindows((h, l) =>
        {
            if ((skip != null && skip.Contains(h)) || !Native.IsWindowVisible(h) || Native.IsIconic(h) || Cloaked(h)) return true;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return true;
            if ((Native.GetWindowLong(h, Native.GWL_EXSTYLE) & Native.WS_EX_TOOLWINDOW) != 0) return true;
            var cls = new StringBuilder(256); Native.GetClassName(h, cls, 256); string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return true;
            Native.RECT r; if (!Native.GetWindowRect(h, out r)) return true;
            if (!b.Contains((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2)) return true;
            var t = new StringBuilder(256); Native.GetWindowText(h, t, 256); if (t.Length == 0) return true;
            list.Add(new Saved { Hwnd = h, Title = t.ToString(), RelX = r.Left - b.Left, RelY = r.Top - b.Top, W = r.Right - r.Left, H = r.Bottom - r.Top, Maximized = Native.IsZoomed(h) });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    HashSet<IntPtr> Tracked() { var set = new HashSet<IntPtr>(); foreach (var m in locks.Values) foreach (var w in m.Windows) set.Add(w.Hwnd); return set; }

    void Lock(Screen s)
    {
        var st = new MonitorState { Device = s.DeviceName, LastBounds = s.Bounds };
        locks[s.DeviceName] = st;
        var skip = Tracked();
        st.Windows = WindowsOn(s.Bounds, skip);
        Log("locked " + s.DeviceName + " " + s.Bounds + ": " + string.Join(" | ", st.Windows.ConvertAll(w => w.Title).ToArray()));
        SaveRemembered();
        UpdateTray();
    }

    void Unlock(string dev) { if (locks.Remove(dev)) { Log("unlocked " + dev); SaveRemembered(); UpdateTray(); } }

    // ---------- watching for changes ----------
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == Native.WM_DISPLAYCHANGE && locks.Count > 0) { Log("WM_DISPLAYCHANGE"); Kick(); }
    }

    void Kick() { lastChange = DateTime.Now; RestoreAll("change", false); settleRuns = 0; settle.Stop(); settle.Start(); }

    void Poll()
    {
        if (locks.Count == 0) return;
        bool changed = false;
        foreach (var st in locks.Values)
        {
            var s = Find(st.Device); if (s == null) continue;
            if (s.Bounds != st.LastBounds) { Log("bounds changed " + st.Device + " " + st.LastBounds + " -> " + s.Bounds); st.LastBounds = s.Bounds; changed = true; }
        }
        if (changed) { Kick(); return; }
        if ((DateTime.Now - lastChange).TotalSeconds < 5) return; // still settling after a layout change
        Learn();
    }

    // screens are stable: follow the user's own moves, drop windows dragged off a locked screen, pick up new ones
    void Learn()
    {
        bool dirty = false;
        foreach (var st in locks.Values)
        {
            var s = Find(st.Device); if (s == null) continue;
            var b = s.Bounds;
            int before = st.Windows.Count;
            st.Windows.RemoveAll(w => !Native.IsWindow(w.Hwnd));
            st.Windows.RemoveAll(w =>
            {
                if (Native.IsIconic(w.Hwnd)) return false;
                Native.RECT r; Native.GetWindowRect(w.Hwnd, out r);
                if (!b.Contains((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2)) { Log("released (moved off " + st.Device + "): " + w.Title); return true; }
                w.Maximized = Native.IsZoomed(w.Hwnd);
                if (!w.Maximized) { w.RelX = r.Left - b.Left; w.RelY = r.Top - b.Top; w.W = r.Right - r.Left; w.H = r.Bottom - r.Top; }
                return false;
            });
            var added = WindowsOn(b, Tracked());
            foreach (var w in added) Log("adopted on " + st.Device + ": " + w.Title);
            st.Windows.AddRange(added);
            if (st.Windows.Count != before || added.Count > 0) dirty = true;
        }
        if (dirty) UpdateTray();
    }

    void RestoreAll(string why, bool unused)
    {
        foreach (var st in locks.Values)
        {
            var s = Find(st.Device); if (s == null) continue;
            var b = s.Bounds; int moved = 0;
            st.Windows.RemoveAll(w => !Native.IsWindow(w.Hwnd));
            foreach (var w in st.Windows)
            {
                if (Native.IsIconic(w.Hwnd)) continue;
                int x = b.Left + w.RelX, y = b.Top + w.RelY;
                Native.RECT r; Native.GetWindowRect(w.Hwnd, out r);
                bool onTarget = b.Contains((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                if (w.Maximized)
                {
                    if (onTarget && Native.IsZoomed(w.Hwnd)) continue;
                    Native.ShowWindow(w.Hwnd, Native.SW_SHOWNOACTIVATE);
                    Native.SetWindowPos(w.Hwnd, IntPtr.Zero, b.Left + 50, b.Top + 50, Math.Min(w.W, b.Width - 100), Math.Min(w.H, b.Height - 100), Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
                    Native.ShowWindow(w.Hwnd, Native.SW_MAXIMIZE);
                }
                else
                {
                    if (onTarget && Math.Abs(r.Left - x) < 2 && Math.Abs(r.Top - y) < 2) continue;
                    Native.SetWindowPos(w.Hwnd, IntPtr.Zero, x, y, w.W, w.H, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNC);
                }
                moved++;
            }
            if (moved > 0) Log(why + ": restored " + moved + " window(s) on " + st.Device + " " + b);
        }
    }

    public static void Log(string m)
    {
        try
        {
            var fi = new FileInfo(logPath);
            if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
            File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + m + Environment.NewLine);
        }
        catch { }
    }
}

// Persistent options in HKCU\Software\MonitorLock (locks themselves live in memory unless remembered).
static class Settings
{
    const string Key = @"Software\MonitorLock";

    public static bool RememberLocks
    {
        get { try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue("RememberLocks") is int && (int)k.GetValue("RememberLocks") != 0; } catch { return false; } }
        set { try { using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key)) k.SetValue("RememberLocks", value ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord); } catch { } }
    }

    // Device names (DISPLAY1, DISPLAY2 ...) of the screens to lock again at start.
    public static string[] LockedScreens
    {
        get { try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key)) { var v = k == null ? null : k.GetValue("LockedScreens") as string[]; return v ?? new string[0]; } } catch { return new string[0]; } }
        set { try { using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key)) k.SetValue("LockedScreens", value, Microsoft.Win32.RegistryValueKind.MultiString); } catch { } }
    }
}

// ---------- Design system: porcelain palette with MonitorLock's slate Print Ink ----------

class Theme
{
    public bool Dark;
    public Color Bg, Sub, Hover, Line, Strong, Ink, Ink2, Ink3, Cta, Accent, OnCta;

    static Color Hex(int v) { return Color.FromArgb(255, (v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF); }

    public static bool SystemDark()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                var v = k == null ? null : k.GetValue("AppsUseLightTheme");
                return v is int && (int)v == 0;
            }
        }
        catch { return false; }
    }

    public static Theme Current() { return SystemDark() ? DarkTheme() : LightTheme(); }

    static Theme LightTheme()
    {
        return new Theme
        {
            Dark = false,
            Bg = Hex(0xFCFBF9), Sub = Hex(0xF4F2EC), Hover = Hex(0xEAE7DF), Line = Hex(0xE5E1D8), Strong = Hex(0xD4CFC4),
            Ink = Hex(0x181A1F), Ink2 = Hex(0x515661), Ink3 = Hex(0x787D87),
            Cta = Hex(0x525B66), Accent = Hex(0x525B66), OnCta = Hex(0xFCFBF9),
        };
    }

    static Theme DarkTheme()
    {
        return new Theme
        {
            Dark = true,
            Bg = Hex(0x131518), Sub = Hex(0x191C20), Hover = Hex(0x22262C), Line = Hex(0x252930), Strong = Hex(0x343A44),
            Ink = Hex(0xF0EFEA), Ink2 = Hex(0x9EA3AD), Ink3 = Hex(0x747B86),
            Cta = Hex(0x434B54), Accent = Hex(0x7A8592), OnCta = Hex(0xF6F7F8),
        };
    }

    // Selection tint: accent mixed into the canvas (slate sits close to the dark canvas, so dark mode mixes a little more).
    public Color Sel { get { return Draw.Mix(Bg, Accent, Dark ? 0.16f : 0.12f); } }

    // Filled control: rest -> cta-hover -> cta-press. Slate is close to neutral, so dark mode lifts on hover and deepens on press.
    public Color CtaFill(float hover, float press)
    {
        var hovered = Dark ? Draw.Mix(Cta, Accent, 0.22f * hover) : Draw.Mix(Cta, Ink, 0.14f * hover);
        var pressed = Dark ? Draw.Mix(Cta, Color.Black, 0.22f) : Draw.Mix(Cta, Ink, 0.24f);
        return Draw.Mix(hovered, pressed, press);
    }

    public Color NeutralFill(Color rest, float hover, float press) { return Draw.Mix(rest, Hover, Math.Max(hover, press)); }
    public Color NeutralBorder(float hover) { return Draw.Mix(Strong, Ink3, 0.35f * hover); }

    // Engraved press edges at full strength: darker top/leading, lighter bottom/trailing.
    public void Bevel(bool solid, out Color topLeft, out Color bottomRight)
    {
        if (!solid)
        {
            topLeft = Dark ? Color.FromArgb(148, 0, 0, 0) : Color.FromArgb(71, 61, 47, 23);
            bottomRight = Dark ? Color.FromArgb(71, 255, 255, 255) : Color.FromArgb(212, 255, 255, 255);
        }
        else
        {
            topLeft = Color.FromArgb(Dark ? 153 : 107, Draw.Mix(Cta, Color.Black, Dark ? 0.85f : 0.7f));
            bottomRight = Color.FromArgb(Dark ? 51 : 92, Draw.Mix(Cta, Color.White, Dark ? 0.7f : 0.8f));
        }
    }
}

enum FontWeight { Regular, Medium, Semi }

// Inter, embedded so every machine renders the same face. Registered with GDI+ (panel) and GDI (tray menu).
static class Fonts
{
    static readonly PrivateFontCollection pfc = new PrivateFontCollection();
    static readonly List<IntPtr> pinned = new List<IntPtr>();
    static readonly Dictionary<string, Font> cache = new Dictionary<string, Font>();

    public static void Load()
    {
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in new[] { "Inter400.ttf", "Inter500.ttf", "Inter600.ttf" })
        {
            try
            {
                using (var s = asm.GetManifestResourceStream(name))
                {
                    if (s == null) continue;
                    var data = new byte[s.Length];
                    int read = 0; while (read < data.Length) { int n = s.Read(data, read, data.Length - read); if (n <= 0) break; read += n; }
                    IntPtr p = Marshal.AllocCoTaskMem(data.Length);
                    Marshal.Copy(data, 0, p, data.Length);
                    pinned.Add(p);
                    pfc.AddMemoryFont(p, data.Length);
                    uint count = 0; Native.AddFontMemResourceEx(p, (uint)data.Length, IntPtr.Zero, ref count);
                }
            }
            catch (Exception e) { LockForm.Log("font load failed (" + name + "): " + e.Message); }
        }
    }

    static FontFamily Family(FontWeight w)
    {
        string want = w == FontWeight.Semi ? "Inter SemiBold" : w == FontWeight.Medium ? "Inter Medium" : "Inter";
        foreach (var f in pfc.Families) if (f.Name == want) return f;
        return new FontFamily(w == FontWeight.Regular ? "Segoe UI" : "Segoe UI Semibold");
    }

    // Size in device pixels; cached because GDI+ fonts are not free.
    public static Font Get(FontWeight w, float px)
    {
        string key = w + ":" + Math.Round(px, 2);
        Font f;
        if (!cache.TryGetValue(key, out f)) { f = new Font(Family(w), px, GraphicsUnit.Pixel); cache[key] = f; }
        return f;
    }
}

static class Draw
{
    public static Color Mix(Color a, Color b, float t)
    {
        t = Math.Max(0f, Math.Min(1f, t));
        return Color.FromArgb(
            (int)Math.Round(a.A + (b.A - a.A) * t), (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    public static Color Fade(Color c, float k) { return Color.FromArgb((int)Math.Round(c.A * Math.Max(0f, Math.Min(1f, k))), c); }

    public static RectangleF Inset(RectangleF r, float d) { return new RectangleF(r.X + d, r.Y + d, r.Width - 2 * d, r.Height - 2 * d); }
    public static RectangleF Scaled(RectangleF r, float k) { return new RectangleF(r.X + r.Width * (1 - k) / 2, r.Y + r.Height * (1 - k) / 2, r.Width * k, r.Height * k); }

    public static GraphicsPath Rounded(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.1f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    public static void Fill(Graphics g, RectangleF r, float rad, Color c)
    {
        if (c.A == 0) return;
        using (var p = Rounded(r, rad)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
    }

    // Border drawn fully inside r.
    public static void Border(Graphics g, RectangleF r, float rad, Color c, float width)
    {
        if (c.A == 0) return;
        float h = width / 2;
        using (var p = Rounded(Inset(r, h), Math.Max(0, rad - h))) using (var pen = new Pen(c, width)) g.DrawPath(pen, p);
    }

    // Shallow engraved press, k = 0..1.
    public static void Bevel(Graphics g, RectangleF r, float rad, float s, Color topLeft, Color bottomRight, float k)
    {
        if (k <= 0.01f) return;
        float h = s / 2;
        r = Inset(r, h);
        float d = Math.Max(0.2f, Math.Min(Math.Max(0, rad - h) * 2, Math.Min(r.Width, r.Height)));
        using (var tl = new GraphicsPath())
        using (var br = new GraphicsPath())
        using (var penTl = new Pen(Fade(topLeft, k), s))
        using (var penBr = new Pen(Fade(bottomRight, k), s))
        {
            tl.AddArc(r.X, r.Bottom - d, d, d, 135, 45); tl.AddArc(r.X, r.Y, d, d, 180, 90); tl.AddArc(r.Right - d, r.Y, d, d, 270, 45);
            br.AddArc(r.Right - d, r.Y, d, d, 315, 45); br.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); br.AddArc(r.X, r.Bottom - d, d, d, 90, 45);
            g.DrawPath(penTl, tl); g.DrawPath(penBr, br);
        }
    }

    // 2px accent ring, 1px outside the control.
    public static void FocusRing(Graphics g, RectangleF r, float rad, float s, Color c)
    {
        float o = 2 * s;
        using (var p = Rounded(new RectangleF(r.X - o, r.Y - o, r.Width + 2 * o, r.Height + 2 * o), rad + o))
        using (var pen = new Pen(c, 2 * s)) g.DrawPath(pen, p);
    }

    static readonly StringFormat measureFormat = MakeFormat(StringAlignment.Near);
    static StringFormat MakeFormat(StringAlignment h)
    {
        var f = (StringFormat)StringFormat.GenericTypographic.Clone();
        f.Alignment = h; f.LineAlignment = StringAlignment.Center;
        f.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        f.Trimming = StringTrimming.EllipsisCharacter;
        return f;
    }

    public static void Text(Graphics g, string t, Font f, Color c, RectangleF r, StringAlignment h)
    {
        using (var fmt = MakeFormat(h)) using (var b = new SolidBrush(c)) g.DrawString(t, f, b, r, fmt);
    }

    public static float Measure(Graphics g, string t, Font f) { return g.MeasureString(t, f, 10000, measureFormat).Width; }

    // The shared 64x64 paper grain, tiled 1:1 in device pixels.
    static TextureBrush grain;
    public static void Grain(Graphics g, Rectangle r)
    {
        if (grain == null)
        {
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("surface-grain.png"))
                    if (s != null) grain = new TextureBrush(new Bitmap(s), WrapMode.Tile);
            }
            catch { }
            if (grain == null) return;
        }
        var oldInterp = g.InterpolationMode; var oldOffset = g.PixelOffsetMode;
        g.InterpolationMode = InterpolationMode.NearestNeighbor; g.PixelOffsetMode = PixelOffsetMode.None;
        g.FillRectangle(grain, r);
        g.InterpolationMode = oldInterp; g.PixelOffsetMode = oldOffset;
    }
}

// ---------- The panel: status, a map of the screens with a padlock on each, and the startup switch ----------

class PanelForm : Form
{
    class Target { public string Key; public RectangleF Hit, Button; public float Radius; public string Tip; public Action Act; }

    readonly LockForm owner;
    Theme theme = Theme.Current();
    float s = 1f;
    bool startupOn, rememberOn;
    readonly List<Target> targets = new List<Target>();
    readonly Dictionary<string, float> hoverK = new Dictionary<string, float>();
    string hoverKey, pressKey, pressSeen, focusKey;
    float pressK, startupK, rememberK;
    readonly Timer anim = new Timer { Interval = 15 };
    readonly ToolTip tip = new ToolTip { InitialDelay = 450, ReshowDelay = 100 };
    string tipText;

    const float W = 320, Pad = 20, MapTop = 74, MapH = 156, RowTop = 250, RowH = 36, H = 336;
    const string StartupKey = "startup", RememberKey = "remember";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public float UiScale { get { return s; } }

    public PanelForm(LockForm o)
    {
        owner = o;
        Text = "monitorlock"; FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false; TopMost = true; Icon = Art.AppIcon(true, 32); KeyPreview = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = theme.Bg;
        Rescale(1f);
        anim.Tick += (sender, e) => Step();
        Deactivate += (sender, e) => Hide();
        FormClosing += (sender, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
    }

    void OnPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (IsDisposed) return;
        var next = Theme.Current();
        if (next.Dark == theme.Dark) return;
        theme = next; BackColor = theme.Bg;
        if (IsHandleCreated) Native.ThemeTitleBar(Handle, theme);
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Native.ThemeTitleBar(Handle, theme); }

    public void Rescale(float scale)
    {
        s = scale;
        ClientSize = new Size((int)Math.Round(W * s), (int)Math.Round(H * s));
        Invalidate();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == Native.WM_DPICHANGED) Rescale((m.WParam.ToInt64() & 0xFFFF) / 96f);
    }

    public void RefreshView()
    {
        var fresh = Theme.Current();
        if (fresh.Dark != theme.Dark) { theme = fresh; BackColor = theme.Bg; if (IsHandleCreated) Native.ThemeTitleBar(Handle, theme); }
        startupOn = IsStartup();
        rememberOn = owner.RememberLocks;
        if (!Visible) { startupK = startupOn ? 1 : 0; rememberK = rememberOn ? 1 : 0; }
        Kick();
        Invalidate();
    }

    // ---------- layout ----------

    RectangleF MapRect { get { return new RectangleF(Pad * s, MapTop * s, (W - 2 * Pad) * s, MapH * s); } }
    RectangleF RowRect(int i) { return new RectangleF((Pad - 8) * s, (RowTop + i * RowH) * s, (W - 2 * Pad + 16) * s, RowH * s); }
    RectangleF SwitchRect(int i) { var r = RowRect(i); return new RectangleF(r.Right - (38 + 8) * s, r.Y + (r.Height - 22 * s) / 2, 38 * s, 22 * s); }

    class Tile { public Screen Screen; public RectangleF Rect, Button; public bool Locked; }

    List<Tile> Tiles()
    {
        var list = new List<Tile>();
        var all = Screen.AllScreens; if (all.Length == 0) return list;
        Rectangle u = all[0].Bounds; foreach (var sc in all) u = Rectangle.Union(u, sc.Bounds);
        var area = Draw.Inset(MapRect, 12 * s);
        float k = Math.Min(area.Width / u.Width, area.Height / u.Height);
        float ox = area.X + (area.Width - u.Width * k) / 2, oy = area.Y + (area.Height - u.Height * k) / 2;
        float gap = 3 * s;
        foreach (var sc in all)
        {
            var r = new RectangleF(ox + (sc.Bounds.X - u.X) * k + gap, oy + (sc.Bounds.Y - u.Y) * k + gap, sc.Bounds.Width * k - 2 * gap, sc.Bounds.Height * k - 2 * gap);
            float bs = (r.Height < 64 * s ? 28 : 34) * s;
            bool label = r.Height >= bs + 34 * s;
            var b = new RectangleF(r.X + (r.Width - bs) / 2, r.Y + (r.Height - bs) / 2 - (label ? 9 * s : 0), bs, bs);
            list.Add(new Tile { Screen = sc, Rect = r, Button = b, Locked = owner.IsLocked(sc.DeviceName) });
        }
        return list;
    }

    void BuildTargets(List<Tile> tiles)
    {
        targets.Clear();
        foreach (var t in tiles)
        {
            var dev = t.Screen.DeviceName;
            string n = LockForm.Number(dev);
            targets.Add(new Target
            {
                Key = dev, Hit = t.Rect, Button = t.Button, Radius = 9 * s,
                Tip = string.Format(t.Locked ? "Unlock screen {0}" : "Lock screen {0} ({1}×{2})", n, t.Screen.Bounds.Width, t.Screen.Bounds.Height),
                Act = () => { owner.Toggle(dev); RefreshView(); },
            });
        }
        targets.Add(new Target
        {
            Key = StartupKey, Hit = RowRect(0), Button = SwitchRect(0), Radius = 11 * s, Tip = null,
            Act = () => { SetStartup(!startupOn); startupOn = IsStartup(); Kick(); Invalidate(); },
        });
        targets.Add(new Target
        {
            Key = RememberKey, Hit = RowRect(1), Button = SwitchRect(1), Radius = 11 * s,
            Tip = "Lock the same screens again when monitorlock starts",
            Act = () => { owner.SetRememberLocks(!rememberOn); rememberOn = owner.RememberLocks; Kick(); Invalidate(); },
        });
    }

    Target TargetAt(Point p) { foreach (var t in targets) if (t.Hit.Contains(p)) return t; return null; }

    float Hover(string key) { float v; return hoverK.TryGetValue(key, out v) ? v : 0f; }
    float Press(string key) { return pressSeen == key ? pressK : 0f; }

    // ---------- painting ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var t = theme;
        g.Clear(t.Bg);
        Draw.Grain(g, ClientRectangle);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        // Plain antialiasing keeps Inter's own spacing; grid fitting rounds small sizes loose.
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        var tiles = Tiles();
        BuildTargets(tiles);

        // Status
        int n = owner.LockedCount, wins = owner.TotalWindows;
        string title = n == 0 ? "Nothing locked" : string.Format("{0} screen{1} locked", n, n == 1 ? "" : "s");
        string sub = n == 0 ? "Click a padlock to lock a screen." : string.Format("{0} window{1} held in place", wins, wins == 1 ? "" : "s");
        Draw.Text(g, title, Fonts.Get(FontWeight.Semi, 15 * s), t.Ink, new RectangleF(Pad * s, 16 * s, (W - 2 * Pad) * s, 24 * s), StringAlignment.Near);
        Draw.Text(g, sub, Fonts.Get(FontWeight.Regular, 13 * s), t.Ink2, new RectangleF(Pad * s, 40 * s, (W - 2 * Pad) * s, 20 * s), StringAlignment.Near);

        // Recessed map of the screens
        var map = MapRect;
        Draw.Fill(g, map, 11 * s, t.Sub);
        Draw.Border(g, map, 11 * s, t.Line, s);
        foreach (var tile in tiles) PaintTile(g, tile);

        // Divider and startup switch
        using (var pen = new Pen(t.Line, s)) g.DrawLine(pen, Pad * s, (RowTop - 9) * s, (W - Pad) * s, (RowTop - 9) * s);
        PaintSwitchRow(g, 0, StartupKey, "Start with Windows", startupK);
        PaintSwitchRow(g, 1, RememberKey, "Remember locked screens", rememberK);

        if (focusKey != null)
            foreach (var target in targets)
                if (target.Key == focusKey) Draw.FocusRing(g, target.Button, target.Radius, s, t.Accent);
    }

    void PaintTile(Graphics g, Tile tile)
    {
        var t = theme;
        string key = tile.Screen.DeviceName;
        float hover = Hover(key), press = Press(key);

        // The monitor itself: a canvas-coloured screen that takes the Print Ink tint while locked.
        var screenFill = tile.Locked ? t.Sel : Draw.Mix(t.Bg, t.Hover, 0.45f * hover);
        Draw.Fill(g, tile.Rect, 7 * s, screenFill);
        if (tile.Locked) Draw.Border(g, tile.Rect, 7 * s, t.Accent, 1.5f * s);
        else Draw.Border(g, tile.Rect, 7 * s, t.NeutralBorder(hover), s);

        // Padlock key: outlined when unlocked, solid Print Ink when locked; shrinks and engraves while held.
        var b = Draw.Scaled(tile.Button, 1 - 0.06f * press);
        float rad = 9 * s;
        Color tl, br;
        if (tile.Locked)
        {
            Draw.Fill(g, b, rad, t.CtaFill(hover, press));
            t.Bevel(true, out tl, out br);
        }
        else
        {
            Draw.Fill(g, b, rad, t.NeutralFill(t.Sub, hover, press));
            Draw.Border(g, b, rad, t.NeutralBorder(hover), s);
            t.Bevel(false, out tl, out br);
        }
        Draw.Bevel(g, b, rad, s, tl, br, press);
        float glyph = (tile.Button.Width < 32 * s ? 16 : 18) * s;
        Art.Padlock(g, new RectangleF(b.X + (b.Width - glyph) / 2, b.Y + (b.Height - glyph) / 2, glyph, glyph), tile.Locked, tile.Locked ? t.OnCta : t.Ink2);

        // Label under the key, shortened until it fits.
        float labelTop = tile.Button.Bottom + 6 * s;
        if (tile.Rect.Bottom - labelTop < 16 * s) return;
        var font = Fonts.Get(FontWeight.Medium, 12 * s);
        string num = LockForm.Number(key);
        bool main = tile.Screen.Primary;
        int w = owner.WindowCount(key);
        string wins = string.Format("{0} window{1}", w, w == 1 ? "" : "s");
        var options = tile.Locked
            ? new[] { "Screen " + num + (main ? " · main" : "") + " · " + wins, num + (main ? " · main" : "") + " · " + wins, num + " · " + w, num }
            : new[] { "Screen " + num + (main ? " · main" : ""), num + (main ? " · main" : ""), num };
        string label = options[options.Length - 1];
        foreach (var o in options) if (Draw.Measure(g, o, font) <= tile.Rect.Width - 12 * s) { label = o; break; }
        Draw.Text(g, label, font, tile.Locked ? t.Ink : t.Ink2, new RectangleF(tile.Rect.X + 4 * s, labelTop, tile.Rect.Width - 8 * s, 18 * s), StringAlignment.Center);
    }

    void PaintSwitchRow(Graphics g, int index, string key, string label, float k)
    {
        var t = theme;
        // The whole row is the click target: a soft hover fill marks it, but the row itself never presses.
        // The switch is the control, so it takes the hover tint and the engraved press.
        float hover = Hover(key), press = Press(key);
        var row = RowRect(index);
        Draw.Fill(g, row, 9 * s, Draw.Fade(t.Hover, 0.6f * hover));
        Draw.Text(g, label, Fonts.Get(FontWeight.Regular, 13 * s), t.Ink, new RectangleF(row.X + 8 * s, row.Y, row.Width - 70 * s, row.Height), StringAlignment.Near);

        // 38x22 pill: sub track and ink-2 knob when off, solid Print Ink when on.
        var track = Draw.Scaled(SwitchRect(index), 1 - 0.06f * press);
        float pill = track.Height / 2;
        var on = t.CtaFill(hover, press);
        Draw.Fill(g, track, pill, Draw.Mix(t.NeutralFill(t.Sub, hover, press), on, k));
        Draw.Border(g, track, pill, Draw.Mix(t.NeutralBorder(hover), on, k), s);
        Color tl, br; t.Bevel(k > 0.5f, out tl, out br);
        Draw.Bevel(g, track, pill, s, tl, br, press);
        float pad = 3 * s, d = track.Height - 2 * pad;
        using (var knob = new SolidBrush(Draw.Mix(t.Ink2, t.OnCta, k)))
            g.FillEllipse(knob, track.X + pad + (track.Width - d - 2 * pad) * k, track.Y + pad, d, d);
    }

    // ---------- motion: eased hover, press and switch, timer only runs while something moves ----------

    void Kick() { if (!anim.Enabled) anim.Start(); }

    static bool Approach(ref float v, float target, float speed)
    {
        if (Math.Abs(v - target) <= 0.006f) { v = target; return false; }
        v += (target - v) * (SystemInformation.UIEffectsEnabled ? speed : 1f);
        if (Math.Abs(v - target) <= 0.006f) { v = target; return false; }
        return true;
    }

    void Step()
    {
        bool moving = false;
        foreach (var target in targets)
        {
            float v = Hover(target.Key);
            if (Approach(ref v, hoverKey == target.Key ? 1f : 0f, 0.32f)) moving = true;
            hoverK[target.Key] = v;
        }
        if (Approach(ref pressK, pressKey != null && pressKey == pressSeen ? 1f : 0f, 0.42f)) moving = true;
        if (Approach(ref startupK, startupOn ? 1f : 0f, 0.22f)) moving = true;
        if (Approach(ref rememberK, rememberOn ? 1f : 0f, 0.22f)) moving = true;
        if (!moving) anim.Stop();
        Invalidate();
    }

    // ---------- input ----------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var t = TargetAt(e.Location);
        string key = t == null ? null : t.Key;
        Cursor = t != null ? Cursors.Hand : Cursors.Default;
        if (key != hoverKey) { hoverKey = key; Kick(); }
        string text = t == null ? null : t.Tip;
        if (text != tipText) { tipText = text; tip.SetToolTip(this, text); }
    }

    protected override void OnMouseLeave(EventArgs e) { hoverKey = null; tipText = null; tip.SetToolTip(this, null); Kick(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        focusKey = null;
        var t = TargetAt(e.Location);
        if (t == null) { Invalidate(); return; }
        pressKey = pressSeen = t.Key;
        Capture = true;
        Kick();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (pressKey == null) return;
        var t = TargetAt(e.Location);
        string held = pressKey;
        pressKey = null; Capture = false; Kick();
        if (t != null && t.Key == held) t.Act();
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        var key = keyData & Keys.KeyCode;
        if (key == Keys.Tab && targets.Count > 0)
        {
            bool back = (keyData & Keys.Shift) != 0;
            int i = targets.FindIndex(x => x.Key == focusKey);
            i = i < 0 ? (back ? targets.Count - 1 : 0) : (i + (back ? targets.Count - 1 : 1)) % targets.Count;
            focusKey = targets[i].Key; Invalidate();
            return true;
        }
        if (key == Keys.Escape) { Hide(); return true; }
        if ((key == Keys.Space || key == Keys.Enter) && focusKey != null)
        {
            var t = targets.Find(x => x.Key == focusKey);
            if (t != null) { pressSeen = t.Key; pressK = 1; Kick(); t.Act(); }
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    // ---------- startup registry ----------

    static bool IsStartup()
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
            if (k == null || k.GetValue("MonitorLock") == null) return false;
        // Task Manager disables a startup app by flipping this flag (odd first byte = disabled), leaving the Run value in place.
        using (var a = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey))
        {
            var flag = a == null ? null : a.GetValue("MonitorLock") as byte[];
            return flag != null && flag.Length > 0 && (flag[0] & 1) == 0;
        }
    }

    static void SetStartup(bool on)
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
        {
            if (k == null) return;
            if (on) k.SetValue("MonitorLock", "\"" + Application.ExecutablePath + "\"");
            else if (k.GetValue("MonitorLock") != null) k.DeleteValue("MonitorLock");
        }
        // Newer Windows builds skip Run entries that have no "enabled" flag in StartupApproved.
        using (var a = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ApprovedKey))
        {
            if (a == null) return;
            if (on) a.SetValue("MonitorLock", new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
            else if (a.GetValue("MonitorLock") != null) a.DeleteValue("MonitorLock");
        }
    }
}

// Tray menu in the porcelain palette: flat hover rows, hairline separators, ink text and tick.
class MenuRenderer : ToolStripProfessionalRenderer
{
    readonly Theme t;
    public MenuRenderer(Theme theme) : base(new MenuColors(theme)) { t = theme; RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? t.Ink : t.Ink3;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var r = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Draw.Fill(e.Graphics, r, 6, t.Hover);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        float k = r.Height / 16f;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(t.Ink, 1.8f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            e.Graphics.DrawLines(pen, new[] { new PointF(r.X + 3.5f * k, r.Y + 8.5f * k), new PointF(r.X + 6.5f * k, r.Y + 11.5f * k), new PointF(r.X + 12.5f * k, r.Y + 4.5f * k) });
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using (var pen = new Pen(t.Line)) e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
    }

    class MenuColors : ProfessionalColorTable
    {
        readonly Theme t;
        public MenuColors(Theme theme) { t = theme; UseSystemColors = false; }
        public override Color ToolStripDropDownBackground { get { return t.Bg; } }
        public override Color MenuBorder { get { return t.Line; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemSelected { get { return t.Hover; } }
        public override Color ImageMarginGradientBegin { get { return t.Bg; } }
        public override Color ImageMarginGradientMiddle { get { return t.Bg; } }
        public override Color ImageMarginGradientEnd { get { return t.Bg; } }
        public override Color CheckBackground { get { return Color.Transparent; } }
        public override Color CheckSelectedBackground { get { return Color.Transparent; } }
        public override Color CheckPressedBackground { get { return Color.Transparent; } }
        public override Color SeparatorDark { get { return t.Line; } }
        public override Color SeparatorLight { get { return t.Bg; } }
    }
}

// Icons drawn in code from the design system's SVGs, so the tool needs no image files for them.
static class Art
{
    // design-system/icons/ui/lock.svg and unlock.svg (20x20 viewBox) drawn into r.
    public static void Padlock(Graphics g, RectangleF r, bool locked, Color c)
    {
        float k = r.Width / 20f;
        var state = g.Save();
        g.TranslateTransform(r.X, r.Y); g.ScaleTransform(k, k);
        using (var pen = new Pen(c, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var shackle = new GraphicsPath())
        {
            shackle.AddLine(6.8f, 9.2f, 6.8f, 6.6f);
            if (locked) { shackle.AddArc(6.8f, 3.4f, 6.4f, 6.4f, 180, 180); shackle.AddLine(13.2f, 6.6f, 13.2f, 9.2f); }
            else shackle.AddArc(6.8f, 3.4f, 6.4f, 6.4f, 180, 147.8f);
            g.DrawPath(pen, shackle);
        }
        using (var body = Draw.Rounded(new RectangleF(3.8f, 8.6f, 12.4f, 9.2f), 2.6f))
        using (var brush = new SolidBrush(c))
        {
            body.AddEllipse(8.6f, 11.8f, 2.8f, 2.8f);
            body.FillMode = FillMode.Alternate;
            g.FillPath(brush, body);
        }
        g.Restore(state);
    }

    // design-system/icons/apps/monitorlock.svg: porcelain tile, slate Print Ink stadium lock that closes when locked.
    public static Bitmap AppIconBitmap(bool locked, int size)
    {
        var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float k = size / 128f;
            g.ScaleTransform(k, k);
            // Title-bar and tray sizes (scaled down to 16-24px): a heavier shackle so the loop survives the downscale
            // and reads as a lock, not just the body.
            bool small = size <= 48;
            float shackleWidth = small ? 18f : 13.5f;
            var tile = new RectangleF(1.5f, 1.5f, 125, 125);
            using (var clip = Draw.Rounded(tile, 34))
            {
                using (var bg = new LinearGradientBrush(new PointF(0, 0), new PointF(128, 128), Color.White, Color.FromArgb(0xF3, 0xEF, 0xE6))) g.FillPath(bg, clip);
                var state = g.Save();
                g.SetClip(clip);
                using (var halo = new GraphicsPath())
                {
                    halo.AddEllipse(8, 8, 112, 112);
                    using (var hb = new PathGradientBrush(halo) { CenterColor = Color.FromArgb(41, 0x52, 0x5B, 0x66), SurroundColors = new[] { Color.FromArgb(0, 0x52, 0x5B, 0x66) } })
                        g.FillPath(hb, halo);
                }
                using (var ink = new LinearGradientBrush(new PointF(20, 26), new PointF(108, 102), Color.Black, Color.Black))
                {
                    ink.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.FromArgb(0x8C, 0x96, 0xA1), Color.FromArgb(0x52, 0x5B, 0x66), Color.FromArgb(0x2B, 0x31, 0x38) },
                        Positions = new[] { 0f, 0.52f, 1f },
                    };
                    using (var body = Draw.Rounded(new RectangleF(22, 34, 44, 60), 14)) g.FillPath(ink, body);
                    using (var pen = new Pen(ink, shackleWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    using (var shackle = new GraphicsPath())
                    {
                        shackle.AddLine(62, 82, 84, 82);
                        shackle.AddBezier(84, 82, 95, 82, 104, 74, 104, 64);
                        shackle.AddBezier(104, 64, 104, 54, 95, 46, 84, 46);
                        shackle.AddLine(84, 46, locked ? 62 : 80, 46);
                        g.DrawPath(pen, shackle);
                    }
                }
                g.Restore(state);
            }
            using (var rim = new Pen(Color.FromArgb(0xD8, 0xD0, 0xBE), 2.2f))
            using (var p = Draw.Rounded(tile, 34)) g.DrawPath(rim, p);
        }
        return bmp;
    }

    public static Icon AppIcon(bool locked, int size)
    {
        using (var bmp = AppIconBitmap(locked, size))
        {
            IntPtr h = bmp.GetHicon();
            var ico = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            return ico;
        }
    }

    // Tray: the app icon drawn at twice the small-icon size and scaled down by the shell (as pinchzoom does),
    // which keeps the curves and rim smooth; the lock closes while any screen is locked.
    public static Icon TrayIcon(bool locked) { return AppIcon(locked, 2 * Math.Max(16, SystemInformation.SmallIconSize.Width)); }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
}

static class Program
{
    [STAThread]
    static void Main()
    {
        try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } // per-monitor v2
        bool created;
        using (var mx = new System.Threading.Mutex(true, "MonitorLock_single_instance", out created))
        {
            if (!created) return;
            // never die silently: log any error and keep running
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => LockForm.Log("UI error (kept running): " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => LockForm.Log("FATAL: " + e.ExceptionObject);
            Application.ApplicationExit += (s, e) => LockForm.Log("exiting normally");
            Microsoft.Win32.SystemEvents.SessionEnding += (s, e) => LockForm.Log("Windows session ending: " + e.Reason);
            LockForm.Log("started (everything unlocked)");
            Application.EnableVisualStyles();
            Fonts.Load();
            Application.Run(new LockForm());
        }
    }
}
