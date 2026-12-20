using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LiquidDock;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mx = new System.Threading.Mutex(true, "LiquidDock.Single", out bool first);
        if (!first) return;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var dock = new Dock();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => dock.Cleanup();
        try { app.Run(); } finally { dock.Cleanup(); }
    }
}

class Item
{
    public string Key = "", Path = "", Name = "";
    public IntPtr WinHandle;
    public List<IntPtr> Wins = new();
    public bool Pinned, Start;
    public int Next;
}

[ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IImageList
{
    void Add(); void ReplaceIcon(); void SetOverlayImage(); void Replace(); void AddMasked(); void Draw(); void Remove();
    [PreserveSig] int GetIcon(int i, int flags, out IntPtr h);
}

class Dock
{
    const int ICON = 42, CELL = 50, H = 60, MARGIN = 6;
    const double R = 22, GAIN = 0.62, RAD = 118, SIDE = 50;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly HashSet<string> SkipCls = new() { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    readonly Window glass, ui;
    readonly StackPanel row;
    readonly Border bar, ring;
    readonly DispatcherTimer timer;
    readonly System.Windows.Forms.NotifyIcon tray;
    readonly Dictionary<string, ImageSource> cache = new();
    readonly string cfg = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiquidDock", "pinned.txt");
    List<Item> pins, items = new();
    string sig = "";
    IntPtr gh, uh;
    double dpi = 1;
    int sw, sh;
    uint barState;
    bool reserved, done;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly string flag = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiquidDock", "reserve.flag");
    double[] k = new double[0];
    double last, mx = double.NaN, tx, curW, tgtW, appliedW = -1;
    bool hover, rendering;

    public Dock()
    {
        LoadPins();
        glass = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Topmost = true, ShowActivated = false, Background = Brushes.Transparent, Width = 300, Height = H,
            Content = new Border
            {
                Background = new LinearGradientBrush(Color.FromArgb(80, 255, 255, 255), Color.FromArgb(14, 255, 255, 255), 90)
            }
        };
        row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        bar = new Border { Height = H, Margin = new Thickness(0, 0, 0, 2), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Child = row };
        ring = new Border
        {
            Height = H + 2, Margin = new Thickness(0, 0, 0, 1), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(R + 1), BorderThickness = new Thickness(2), IsHitTestVisible = false,
            BorderBrush = new LinearGradientBrush(new GradientStopCollection {
                new GradientStop(Color.FromArgb(175, 255, 255, 255), 0), new GradientStop(Color.FromArgb(55, 255, 255, 255), 0.5), new GradientStop(Color.FromArgb(100, 255, 255, 255), 1) }, 90)
        };
        var root = new Grid { AllowDrop = true };
        root.Children.Add(bar); root.Children.Add(ring);
        ui = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true, Background = Brushes.Transparent,
            ShowInTaskbar = false, Topmost = true, ShowActivated = false, Width = 300, Height = 130, Content = root
        };
        root.MouseMove += (_, e) => { tx = e.GetPosition(row).X; hover = true; Kick(); };
        root.MouseLeave += (_, _) => { hover = false; mx = double.NaN; Kick(); };
        root.Drop += OnDrop;

        var menu = new ContextMenu();
        var auto = new MenuItem { Header = "Автозапуск", IsCheckable = true, IsChecked = Auto };
        auto.Click += (_, _) => Auto = auto.IsChecked;
        var quit = new MenuItem { Header = "Выход (вернуть панель Windows)" };
        quit.Click += (_, _) => Quit();
        var res = new MenuItem { Header = "Резервировать место под док", IsCheckable = true, IsChecked = File.Exists(flag) };
        res.Click += (_, _) =>
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(flag));
            if (res.IsChecked) { File.WriteAllText(flag, "1"); Reserve(); } else { File.Delete(flag); Unreserve(); }
        };
        menu.Items.Add(auto); menu.Items.Add(res); menu.Items.Add(quit);
        root.ContextMenu = menu;

        glass.Show(); ui.Show();
        gh = new WindowInteropHelper(glass).Handle;
        uh = new WindowInteropHelper(ui).Handle;
        dpi = VisualTreeHelper.GetDpi(ui).DpiScaleX;
        sw = N.GetSystemMetrics(0); sh = N.GetSystemMetrics(1);

        HwndSource.FromHwnd(gh).CompositionTarget.BackgroundColor = Colors.Transparent;
        N.SetLong(gh, -20, (IntPtr)((long)N.GetLong(gh, -20) | 0x08000000 | 0x80 | 0x20));
        N.SetLong(uh, -20, (IntPtr)((long)N.GetLong(uh, -20) | 0x80));
        N.Acrylic(gh, 0x2EFFFFFF);

        var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = gh };
        barState = (uint)N.SHAppBarMessage(4, ref d);
        d.lp = (IntPtr)1; N.SHAppBarMessage(10, ref d);
        HideBars();

        Refresh(true);
        if (File.Exists(flag)) Reserve();

        tray = new System.Windows.Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Visible = true, Text = "LiquidDock" };
        var cm = new System.Windows.Forms.ContextMenuStrip();
        cm.Items.Add("Выход", null, (_, _) => Quit());
        tray.ContextMenuStrip = cm;

        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        timer.Tick += (_, _) =>
        {
            HideBars(); Refresh();
            N.SetWindowPos(gh, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
            N.SetWindowPos(uh, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
        };
        timer.Start();
    }

    // ---------- настройки ----------
    bool Auto
    {
        get { using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("LiquidDock") != null; }
        set
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (value) k.SetValue("LiquidDock", "\"" + Environment.ProcessPath + "\""); else k.DeleteValue("LiquidDock", false);
        }
    }

    static Item NewPin(string p) => new Item { Path = p, Key = p.ToLowerInvariant(), Name = System.IO.Path.GetFileNameWithoutExtension(p), Pinned = true };

    void LoadPins()
    {
        List<string> l;
        if (File.Exists(cfg)) l = File.ReadAllLines(cfg).Where(File.Exists).ToList();
        else
        {
            var w = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            l = new[]
            {
                System.IO.Path.Combine(w, "explorer.exe"),
                System.IO.Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                System.IO.Path.Combine(Environment.SystemDirectory, "calc.exe"),
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
            }.Where(File.Exists).ToList();
        }
        pins = l.Select(NewPin).ToList();
    }

    void SavePins()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(cfg));
        File.WriteAllLines(cfg, pins.Select(p => p.Path));
    }

    // ---------- панель задач Windows ----------
    static IEnumerable<IntPtr> Bars()
    {
        var a = N.FindWindowW("Shell_TrayWnd", null); if (a != IntPtr.Zero) yield return a;
        var b = N.FindWindowW("Shell_SecondaryTrayWnd", null); if (b != IntPtr.Zero) yield return b;
    }
    static void HideBars() { foreach (var b in Bars()) if (N.IsWindowVisible(b)) N.ShowWindow(b, 0); }

    void Reserve()
    {
        var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = gh, edge = 3 };
        if (!reserved) { N.SHAppBarMessage(0, ref d); reserved = true; }
        int hh = (int)((H + MARGIN + 4) * dpi);
        d.rc = new N.RECT { l = 0, t = sh - hh, r = sw, b = sh };
        N.SHAppBarMessage(2, ref d);
        d.rc.t = d.rc.b - hh;
        N.SHAppBarMessage(3, ref d);
    }

    void Unreserve()
    {
        if (!reserved) return;
        var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = gh };
        N.SHAppBarMessage(1, ref d); reserved = false;
    }

    public void Cleanup()
    {
        if (done) return; done = true;
        try
        {
            var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = gh };
            if (reserved) N.SHAppBarMessage(1, ref d);
            d.lp = (IntPtr)(long)barState; N.SHAppBarMessage(10, ref d);
            foreach (var b in Bars()) N.ShowWindow(b, 5);
            tray?.Dispose();
        }
        catch { }
    }

    void Quit() { Cleanup(); Application.Current.Shutdown(); }

    // ---------- окна и элементы дока ----------
    bool Eligible(IntPtr h)
    {
        if (h == gh || h == uh || !N.IsWindowVisible(h) || N.GetWindow(h, 4) != IntPtr.Zero) return false;
        long ex = (long)N.GetLong(h, -20);
        if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return false;
        if (Text(h).Length == 0 || SkipCls.Contains(Cls(h))) return false;
        N.DwmGetWindowAttribute(h, 14, out int cloaked, 4);
        return cloaked == 0;
    }
    static string Text(IntPtr h) { var s = new StringBuilder(256); N.GetWindowTextW(h, s, 256); return s.ToString(); }
    static string Cls(IntPtr h) { var s = new StringBuilder(128); N.GetClassNameW(h, s, 128); return s.ToString(); }

    void Refresh(bool force = false)
    {
        var map = new Dictionary<string, List<IntPtr>>();
        var order = new List<string>();
        var paths = new Dictionary<string, string>();
        var hw = new Dictionary<string, IntPtr>();
        N.EnumWindows((h, _) =>
        {
            if (!Eligible(h)) return true;
            N.GetWindowThreadProcessId(h, out uint pid);
            var p = N.PathOf(pid);
            if (p == null) return true;
            bool afh = p.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
            string key = afh ? "w:" + h : p.ToLowerInvariant();
            if (!map.TryGetValue(key, out var l)) { map[key] = l = new(); order.Add(key); paths[key] = p; hw[key] = afh ? h : IntPtr.Zero; }
            l.Add(h);
            return true;
        }, IntPtr.Zero);

        var list = new List<Item> { new Item { Key = "start", Name = "Пуск", Start = true } };
        foreach (var p in pins)
        {
            var it = NewPin(p.Path);
            if (map.TryGetValue(it.Key, out var w)) it.Wins = w;
            list.Add(it);
        }
        foreach (var k in order)
        {
            if (pins.Any(p => p.Key == k)) continue;
            list.Add(new Item
            {
                Key = k, Path = paths[k], Wins = map[k], WinHandle = hw[k],
                Name = hw[k] != IntPtr.Zero ? Text(hw[k]) : System.IO.Path.GetFileNameWithoutExtension(paths[k])
            });
        }
        var s = string.Join("|", list.Select(i => i.Key + (i.Wins.Count > 0 ? "*" : "")));
        if (s != sig || force) { sig = s; items = list; Rebuild(); }
        else for (int i = 0; i < items.Count; i++) items[i].Wins = list[i].Wins;
    }

    void Rebuild()
    {
        row.Children.Clear();
        foreach (var it in items) row.Children.Add(Cell(it));
        k = Enumerable.Repeat(1.0, items.Count).ToArray();
        tgtW = items.Count * CELL + 28;
        if (curW == 0) { curW = tgtW; ApplyWidth(); } else Kick();
    }

    void ApplyWidth()
    {
        double w = curW; appliedW = w;
        double left = (sw / dpi - w) / 2, top = sh / dpi - MARGIN - H;
        glass.Left = left; glass.Top = top; glass.Width = w; glass.Height = H;
        ui.Left = left - SIDE; ui.Width = w + 2 * SIDE; ui.Height = 130; ui.Top = top + H + 2 - 130;
        bar.Width = w; ring.Width = w + 2;
        var rg = N.CreateRoundRectRgn(0, 0, (int)Math.Round(w * dpi), (int)Math.Round(H * dpi), (int)(2 * R * dpi), (int)(2 * R * dpi));
        N.SetWindowRgn(gh, rg, true);
    }

    void Kick()
    {
        if (rendering) return;
        rendering = true; last = clock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += Frame;
    }

    void Frame(object s, EventArgs e)
    {
        double now = clock.Elapsed.TotalSeconds, dt = Math.Min(0.05, now - last);
        last = now;
        if (dt <= 0) return;
        bool busy = false;
        if (Math.Abs(tgtW - curW) > 0.3) { curW += (tgtW - curW) * (1 - Math.Exp(-dt * 14)); busy = true; } else curW = tgtW;
        if (Math.Abs(curW - appliedW) > 0.01) ApplyWidth();
        int n = row.Children.Count;
        if (k.Length != n) k = Enumerable.Repeat(1.0, n).ToArray();
        if (hover)
        {
            mx = double.IsNaN(mx) ? tx : mx + (tx - mx) * (1 - Math.Exp(-dt * 30));
            if (Math.Abs(tx - mx) > 0.3) busy = true;
        }
        double a = 1 - Math.Exp(-dt * 16), total = 0;
        for (int i = 0; i < n; i++)
        {
            double t = 1;
            if (hover) { double c = Math.Cos(Math.Min(Math.Abs(mx - (i * CELL + CELL / 2.0)) / RAD, 1) * Math.PI / 2); t = 1 + GAIN * c * c; }
            k[i] += (t - k[i]) * a;
            if (Math.Abs(t - k[i]) > 0.002) busy = true; else k[i] = t;
            total += CELL * k[i];
        }
        double pos = -(total - n * CELL) / 2;
        for (int i = 0; i < n; i++)
        {
            var tg = (TransformGroup)((Grid)row.Children[i]).RenderTransform;
            var sc = (ScaleTransform)tg.Children[0]; var tr = (TranslateTransform)tg.Children[1];
            double w = CELL * k[i];
            sc.ScaleX = sc.ScaleY = k[i];
            tr.X = pos + w / 2 - (i * CELL + CELL / 2.0);
            pos += w;
        }
        if (!busy) { CompositionTarget.Rendering -= Frame; rendering = false; }
    }

    Grid Cell(Item it)
    {
        var g = new Grid
        {
            Width = CELL, Height = CELL, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            RenderTransform = new TransformGroup { Children = { new ScaleTransform(1, 1), new TranslateTransform(0, 0) } },
            RenderTransformOrigin = new Point(0.5, (double)ICON / CELL), ToolTip = it.Name
        };
        ToolTipService.SetPlacement(g, System.Windows.Controls.Primitives.PlacementMode.Top);
        ToolTipService.SetVerticalOffset(g, -(ICON * GAIN + 12));
        ToolTipService.SetInitialShowDelay(g, 200);
        UIElement icon;
        if (it.Start)
        {
            var u = new System.Windows.Controls.Primitives.UniformGrid { Rows = 2, Columns = 2, Margin = new Thickness(ICON * 0.27) };
            for (int i = 0; i < 4; i++) u.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Margin = new Thickness(1.1), RadiusX = 1, RadiusY = 1,
                Fill = new LinearGradientBrush(Color.FromRgb(255, 255, 255), Color.FromRgb(205, 232, 255), 90)
            });
            var gloss = new Border
            {
                CornerRadius = new CornerRadius(ICON * 0.24), VerticalAlignment = VerticalAlignment.Top, Height = ICON * 0.5,
                Background = new LinearGradientBrush(Color.FromArgb(95, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90)
            };
            var tile = new Grid();
            tile.Children.Add(gloss); tile.Children.Add(u);
            icon = new Border
            {
                Width = ICON, Height = ICON, CornerRadius = new CornerRadius(ICON * 0.24), VerticalAlignment = VerticalAlignment.Top,
                BorderThickness = new Thickness(1), BorderBrush = new LinearGradientBrush(Color.FromArgb(140, 255, 255, 255), Color.FromArgb(20, 255, 255, 255), 90),
                Background = new LinearGradientBrush(Color.FromRgb(72, 178, 255), Color.FromRgb(12, 64, 214), 60), Child = tile
            };
        }
        else
        {
            var src = it.WinHandle != IntPtr.Zero ? IconOfWin(it.WinHandle) : IconOfPath(it.Path);
            var img = new Image { Source = src, Width = ICON, Height = ICON, VerticalAlignment = VerticalAlignment.Top };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            icon = img;
        }
        g.Children.Add(icon);
        g.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 4, Height = 4, Fill = Brushes.White, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 1),
            Visibility = it.Wins.Count > 0 ? Visibility.Visible : Visibility.Hidden
        });
        var item = it;
        g.MouseLeftButtonUp += (_, _) => Click(item);
        if (!it.Start) g.ContextMenu = ItemMenu(it);
        return g;
    }

    ContextMenu ItemMenu(Item it)
    {
        var m = new ContextMenu();
        if (!it.Key.StartsWith("w:"))
        {
            var pin = new MenuItem { Header = it.Pinned ? "Убрать из дока" : "Закрепить в доке" };
            pin.Click += (_, _) =>
            {
                if (it.Pinned) pins.RemoveAll(p => p.Key == it.Key); else pins.Add(NewPin(it.Path));
                SavePins(); Refresh(true);
            };
            m.Items.Add(pin);
        }
        if (it.Wins.Count > 0)
        {
            var c = new MenuItem { Header = "Закрыть окна" };
            c.Click += (_, _) => it.Wins.ForEach(h => N.PostMessageW(h, 0x10, IntPtr.Zero, IntPtr.Zero));
            m.Items.Add(c);
        }
        return m;
    }

    void Click(Item it)
    {
        if (it.Start) { N.keybd_event(0x5B, 0, 0, UIntPtr.Zero); N.keybd_event(0x5B, 0, 2, UIntPtr.Zero); return; }
        if (it.Wins.Count > 0)
        {
            var h = it.Wins[it.Next++ % it.Wins.Count];
            if (N.IsIconic(h)) N.ShowWindow(h, 9);
            N.keybd_event(0x12, 0, 0, UIntPtr.Zero); N.keybd_event(0x12, 0, 2, UIntPtr.Zero);
            N.SetForegroundWindow(h);
        }
        else
        {
            try { Process.Start(new ProcessStartInfo(it.Path) { UseShellExecute = true }); } catch { }
        }
    }

    void OnDrop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] fs) return;
        foreach (var f in fs) if (!pins.Any(p => p.Key == f.ToLowerInvariant())) pins.Add(NewPin(f));
        SavePins(); Refresh(true);
    }

    // ---------- увеличение иконок как в macOS ----------
    void Magnify(object s, MouseEventArgs e)
    {
        double x = e.GetPosition(row).X;
        foreach (Grid g in row.Children)
        {
            double c = g.TranslatePoint(new Point(CELL / 2.0, 0), row).X;
            double k = 1 + 0.7 * Math.Cos(Math.Min(Math.Abs(x - c) / 130, 1) * Math.PI / 2);
            Scale(g, k, false);
        }
    }

    static void Scale(Grid g, double k, bool anim)
    {
        var st = (ScaleTransform)g.RenderTransform;
        double cur = st.ScaleX;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        st.ScaleX = st.ScaleY = k;
        if (!anim || Math.Abs(cur - k) < 0.01) return;
        var a = new DoubleAnimation(cur, k, TimeSpan.FromMilliseconds(130));
        st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, a.Clone());
    }

    // ---------- иконки ----------
    ImageSource IconOfPath(string p)
    {
        if (cache.TryGetValue(p, out var c)) return c;
        ImageSource r = null;
        try
        {
            var fi = new N.SHFI();
            N.SHGetFileInfoW(p, 0, ref fi, (uint)Marshal.SizeOf(fi), 0x4000);
            var g = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
            if (N.SHGetImageList(4, ref g, out var il) == 0 && il.GetIcon(fi.iIcon, 1, out var hi) == 0 && hi != IntPtr.Zero)
            {
                r = Imaging.CreateBitmapSourceFromHIcon(hi, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                r.Freeze(); N.DestroyIcon(hi);
            }
        }
        catch { }
        if (r == null)
        {
            try
            {
                using var ic = System.Drawing.Icon.ExtractAssociatedIcon(p);
                r = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                r.Freeze();
            }
            catch { }
        }
        return cache[p] = r;
    }

    static ImageSource IconOfWin(IntPtr h)
    {
        var r = N.SendMessageW(h, 0x7F, (IntPtr)2, IntPtr.Zero);
        if (r == IntPtr.Zero) r = N.SendMessageW(h, 0x7F, (IntPtr)1, IntPtr.Zero);
        if (r == IntPtr.Zero) r = N.GetClassLong(h, -14);
        if (r == IntPtr.Zero) return null;
        var s = Imaging.CreateBitmapSourceFromHIcon(r, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        s.Freeze(); return s;
    }
}

static class N
{
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential)] public struct ABD { public int cb; public IntPtr hWnd; public uint cb2; public uint edge; public RECT rc; public IntPtr lp; }
    [StructLayout(LayoutKind.Sequential)] struct ACCENT { public int S, F, C, A; }
    [StructLayout(LayoutKind.Sequential)] struct WCA { public int At; public IntPtr D; public int Sz; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFI
    {
        public IntPtr hIcon; public int iIcon; public uint attr;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string disp;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string type;
    }

    [DllImport("user32")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32")] public static extern IntPtr GetWindow(IntPtr h, uint c);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetLong(IntPtr h, int i);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetLong(IntPtr h, int i, IntPtr v);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32")] public static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string t);
    [DllImport("user32")] public static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32")] public static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32", EntryPoint = "GetClassLongPtrW")] public static extern IntPtr GetClassLong(IntPtr h, int i);
    [DllImport("user32")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int w, int hh, uint f);
    [DllImport("user32")] public static extern bool SetWindowRgn(IntPtr h, IntPtr r, bool b);
    [DllImport("user32")] static extern int SetWindowCompositionAttribute(IntPtr h, ref WCA d);
    [DllImport("user32")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32")] public static extern void keybd_event(byte v, byte s, uint f, UIntPtr e);
    [DllImport("user32")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("gdi32")] public static extern IntPtr CreateRoundRectRgn(int a, int b, int c, int d, int e, int f);
    [DllImport("dwmapi")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int s);
    [DllImport("shell32")] public static extern UIntPtr SHAppBarMessage(uint m, ref ABD d);
    [DllImport("shell32", CharSet = CharSet.Unicode)] public static extern IntPtr SHGetFileInfoW(string p, uint a, ref SHFI i, uint s, uint f);
    [DllImport("shell32")] public static extern int SHGetImageList(int s, ref Guid g, out IImageList l);
    [DllImport("kernel32")] static extern IntPtr OpenProcess(uint a, bool i, uint p);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int f, StringBuilder s, ref int n);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);

    // Acrylic blur (aabbggrr). State 4 = ACCENT_ENABLE_ACRYLICBLURBEHIND
    public static void Acrylic(IntPtr h, uint abgr)
    {
        var a = new ACCENT { S = 4, F = 2, C = unchecked((int)abgr) };
        int sz = Marshal.SizeOf(a);
        var p = Marshal.AllocHGlobal(sz);
        Marshal.StructureToPtr(a, p, false);
        var d = new WCA { At = 19, D = p, Sz = sz };
        SetWindowCompositionAttribute(h, ref d);
        Marshal.FreeHGlobal(p);
    }

    public static string PathOf(uint pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var s = new StringBuilder(520); int n = s.Capacity;
            return QueryFullProcessImageNameW(h, 0, s, ref n) ? s.ToString() : null;
        }
        finally { CloseHandle(h); }
    }
}
