using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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
}

[ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IImageList
{
    void Add(); void ReplaceIcon(); void SetOverlayImage(); void Replace(); void AddMasked(); void Draw(); void Remove();
    [PreserveSig] int GetIcon(int i, int flags, out IntPtr h);
}

class Dock
{
    const int ICON = 42, CELL = 50, H = 60, MARGIN = 6, UIH = 130;
    const double R = 22, GAIN = 0.62, RAD = 118, SIDE = 50;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly HashSet<string> SkipCls = new() { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    readonly Window ui;
    readonly Grid layer;
    readonly StackPanel row;
    readonly System.Windows.Shapes.Rectangle glassRect;
    readonly TranslateTransform slideT = new TranslateTransform();
    readonly DispatcherTimer timer;
    readonly System.Windows.Forms.NotifyIcon tray;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly Dictionary<string, ImageSource> cache = new();
    readonly string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiquidDock");
    string cfg => System.IO.Path.Combine(dir, "pinned.txt");
    string flag => System.IO.Path.Combine(dir, "reserve.flag");
    List<Item> pins, items = new();
    string sig = "";
    double[] k = new double[0];
    IntPtr uh, lastFg;
    double dpi = 1, last, mx = double.NaN, tx, curW, tgtW, appliedW = -1, slide = 1, lastHot, lastCap = -9;
    int sw, sh, slideTarget = 1, menuOpen, tickN;
    uint barState;
    bool reserved, done, hover, rendering, capturing, capDue, overlapped;

    public Dock()
    {
        LoadPins();
        glassRect = new System.Windows.Shapes.Rectangle
        {
            RadiusX = R, RadiusY = R, IsHitTestVisible = false,
            Fill = new LinearGradientBrush(Color.FromArgb(110, 190, 200, 215), Color.FromArgb(80, 120, 130, 150), 90)
        };
        var tint = new System.Windows.Shapes.Rectangle
        {
            RadiusX = R, RadiusY = R, IsHitTestVisible = false,
            Fill = new LinearGradientBrush(Color.FromArgb(85, 255, 255, 255), Color.FromArgb(18, 255, 255, 255), 90)
        };
        var ring = new Border
        {
            CornerRadius = new CornerRadius(R), BorderThickness = new Thickness(1.3), IsHitTestVisible = false,
            BorderBrush = new LinearGradientBrush(new GradientStopCollection {
                new GradientStop(Color.FromArgb(200, 255, 255, 255), 0), new GradientStop(Color.FromArgb(45, 255, 255, 255), 0.5),
                new GradientStop(Color.FromArgb(105, 255, 255, 255), 1) }, 90)
        };
        row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        layer = new Grid
        {
            Height = H, Margin = new Thickness(0, 0, 0, MARGIN), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), RenderTransform = slideT
        };
        layer.Children.Add(glassRect); layer.Children.Add(tint); layer.Children.Add(ring); layer.Children.Add(row);
        var root = new Grid { AllowDrop = true };
        root.Children.Add(layer);
        ui = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true, Background = Brushes.Transparent,
            ShowInTaskbar = false, Topmost = true, ShowActivated = false, Width = 300, Height = UIH, Content = root
        };
        root.MouseMove += (_, e) => { if (slideTarget == 0) { tx = e.GetPosition(row).X; hover = true; Kick(); } };
        root.MouseLeave += (_, _) => { hover = false; mx = double.NaN; Kick(); };
        root.Drop += OnDrop;

        var menu = Track(new ContextMenu());
        var auto = new MenuItem { Header = "Автозапуск", IsCheckable = true, IsChecked = Auto };
        auto.Click += (_, _) => Auto = auto.IsChecked;
        var res = new MenuItem { Header = "Резервировать место под док", IsCheckable = true, IsChecked = File.Exists(flag) };
        res.Click += (_, _) =>
        {
            Directory.CreateDirectory(dir);
            if (res.IsChecked) { File.WriteAllText(flag, "1"); Reserve(); } else { File.Delete(flag); Unreserve(); }
        };
        var quit = new MenuItem { Header = "Выход (вернуть панель Windows)" };
        quit.Click += (_, _) => Quit();
        menu.Items.Add(auto); menu.Items.Add(res); menu.Items.Add(quit);
        root.ContextMenu = menu;

        ui.Show();
        uh = new WindowInteropHelper(ui).Handle;
        dpi = VisualTreeHelper.GetDpi(ui).DpiScaleX;
        sw = N.GetSystemMetrics(0); sh = N.GetSystemMetrics(1);
        N.SetLong(uh, -20, (IntPtr)((long)N.GetLong(uh, -20) | 0x80));

        var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = uh };
        barState = (uint)N.SHAppBarMessage(4, ref d);
        d.lp = (IntPtr)1; N.SHAppBarMessage(10, ref d);
        HideBars();

        Refresh(true);
        if (File.Exists(flag)) Reserve();
        Capture();

        tray = new System.Windows.Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Visible = true, Text = "LiquidDock" };
        var cm = new System.Windows.Forms.ContextMenuStrip();
        cm.Items.Add("Выход", null, (_, _) => Quit());
        tray.ContextMenuStrip = cm;

        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => { Tick(); if (++tickN % 4 == 0) { HideBars(); Refresh(); } };
        timer.Start();
    }

    ContextMenu Track(ContextMenu m) { m.Opened += (_, _) => menuOpen++; m.Closed += (_, _) => menuOpen--; return m; }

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

    void SavePins() { Directory.CreateDirectory(dir); File.WriteAllLines(cfg, pins.Select(p => p.Path)); }

    // ---------- панель задач Windows ----------
    static IEnumerable<IntPtr> Bars()
    {
        var a = N.FindWindowW("Shell_TrayWnd", null); if (a != IntPtr.Zero) yield return a;
        var b = N.FindWindowW("Shell_SecondaryTrayWnd", null); if (b != IntPtr.Zero) yield return b;
    }
    static void HideBars() { foreach (var b in Bars()) if (N.IsWindowVisible(b)) N.ShowWindow(b, 0); }

    void Reserve()
    {
        var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = uh, edge = 3 };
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
        var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = uh };
        N.SHAppBarMessage(1, ref d); reserved = false;
    }

    public void Cleanup()
    {
        if (done) return; done = true;
        try
        {
            var d = new N.ABD { cb = Marshal.SizeOf<N.ABD>(), hWnd = uh };
            if (reserved) N.SHAppBarMessage(1, ref d);
            d.lp = (IntPtr)(long)barState; N.SHAppBarMessage(10, ref d);
            foreach (var b in Bars()) N.ShowWindow(b, 5);
            tray?.Dispose();
        }
        catch { }
    }

    void Quit() { Cleanup(); Application.Current.Shutdown(); }

    // ---------- автоскрытие ----------
    void Tick()
    {
        double now = clock.Elapsed.TotalSeconds;
        N.GetCursorPos(out var pt);
        var fg = N.GetForegroundWindow();
        if (fg != uh && fg != IntPtr.Zero) lastFg = fg;
        int pw = (int)Math.Round(curW * dpi), L = (sw - pw) / 2, Rr = L + pw, T = sh - (int)Math.Round((MARGIN + H) * dpi);
        bool edge = pt.y >= sh - 2 && pt.x >= L - 150 * dpi && pt.x <= Rr + 150 * dpi;
        bool inDock = slideTarget == 0 && pt.x >= L - 40 && pt.x <= Rr + 40 && pt.y >= T - 70 * dpi;
        if (edge || inDock || menuOpen > 0) lastHot = now;
        int target = overlapped && now - lastHot > 0.45 ? 1 : 0;
        if (target != slideTarget)
        {
            slideTarget = target;
            if (target == 1) { hover = false; mx = double.NaN; }
            Kick();
        }
        if (slide > 0.5) lastCap = -9;
        if (!capturing && slideTarget == 0 && slide < 0.02 && (capDue || now - lastCap > 0.7)) { capDue = false; Capture(); }
        N.SetWindowPos(uh, (IntPtr)(-1), 0, 0, 0, 0, 0x13);
    }

    // ---------- стекло: снимок экрана + размытие ----------
    async void Capture()
    {
        if (capturing) return;
        capturing = true;
        bool ex = false;
        try
        {
            ex = N.SetWindowDisplayAffinity(uh, 0x11);
            if (!ex && slide < 0.95) return;
            if (ex) await Task.Delay(50);
            int pw = (int)Math.Round(curW * dpi), ph = (int)Math.Round(H * dpi);
            int bottom = sh - (int)Math.Round(MARGIN * dpi), top = bottom - ph, left = (sw - pw) / 2;
            int m = (int)(36 * dpi);
            int x0 = Math.Max(0, left - m), y0 = Math.Max(0, top - m), x1 = Math.Min(sw, left + pw + m), y1 = Math.Min(sh, bottom + m);
            int cw = x1 - x0, ch = y1 - y0;
            var px = new byte[cw * ch * 4];
            using (var bmp = new System.Drawing.Bitmap(cw, ch, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                    g.CopyFromScreen(x0, y0, 0, 0, new System.Drawing.Size(cw, ch), System.Drawing.CopyPixelOperation.SourceCopy | System.Drawing.CopyPixelOperation.CaptureBlt);
                var bd = bmp.LockBits(new System.Drawing.Rectangle(0, 0, cw, ch), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                Marshal.Copy(bd.Scan0, px, 0, px.Length);
                bmp.UnlockBits(bd);
            }
            BoxBlur(px, cw, ch, Math.Max(2, (int)(9 * dpi)));
            int ox = left - x0, oy = top - y0;
            var crop = new byte[pw * ph * 4];
            for (int y = 0; y < ph; y++) Buffer.BlockCopy(px, ((oy + y) * cw + ox) * 4, crop, y * pw * 4, pw * 4);
            var bs = BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Bgr32, null, crop, pw * 4);
            bs.Freeze();
            glassRect.Fill = new ImageBrush(bs) { Stretch = Stretch.Fill };
            lastCap = clock.Elapsed.TotalSeconds;
        }
        catch { }
        finally { if (ex) N.SetWindowDisplayAffinity(uh, 0); capturing = false; }
    }

    static void BoxBlur(byte[] px, int w, int h, int r)
    {
        var tmp = new byte[px.Length];
        for (int it = 0; it < 3; it++) { Blur1D(px, tmp, w, h, r, true); Blur1D(tmp, px, w, h, r, false); }
    }

    static void Blur1D(byte[] s, byte[] d, int w, int h, int r, bool horiz)
    {
        int len = horiz ? w : h, lines = horiz ? h : w, step = horiz ? 4 : w * 4, lstep = horiz ? w * 4 : 4, n = 2 * r + 1;
        for (int l = 0; l < lines; l++)
        {
            int b = l * lstep, sb = 0, sg = 0, sr = 0;
            for (int i = -r; i <= r; i++) { int o = b + Math.Clamp(i, 0, len - 1) * step; sb += s[o]; sg += s[o + 1]; sr += s[o + 2]; }
            for (int i = 0; i < len; i++)
            {
                int o = b + i * step;
                d[o] = (byte)(sb / n); d[o + 1] = (byte)(sg / n); d[o + 2] = (byte)(sr / n); d[o + 3] = 255;
                int a = b + Math.Clamp(i + r + 1, 0, len - 1) * step, rm = b + Math.Clamp(i - r, 0, len - 1) * step;
                sb += s[a] - s[rm]; sg += s[a + 1] - s[rm + 1]; sr += s[a + 2] - s[rm + 2];
            }
        }
    }

    // ---------- окна и элементы дока ----------
    bool Eligible(IntPtr h)
    {
        if (h == uh || !N.IsWindowVisible(h) || N.GetWindow(h, 4) != IntPtr.Zero) return false;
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
        int pw = (int)Math.Round(curW * dpi), dL = (sw - pw) / 2, dR = dL + pw, dT = sh - (int)Math.Round((MARGIN + H) * dpi);
        bool ov = false;
        N.EnumWindows((h, _) =>
        {
            if (!Eligible(h)) return true;
            if (!N.IsIconic(h) && N.DwmGetRect(h, 9, out var r, 16) == 0 && r.b > dT + 2 && r.r > dL && r.l < dR) ov = true;
            N.GetWindowThreadProcessId(h, out uint pid);
            var p = N.PathOf(pid);
            if (p == null) return true;
            bool afh = p.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
            string key = afh ? "w:" + h : p.ToLowerInvariant();
            if (!map.TryGetValue(key, out var l)) { map[key] = l = new(); order.Add(key); paths[key] = p; hw[key] = afh ? h : IntPtr.Zero; }
            l.Add(h);
            return true;
        }, IntPtr.Zero);
        overlapped = ov;

        var list = new List<Item> { new Item { Key = "start", Name = "Пуск", Start = true } };
        foreach (var p in pins)
        {
            var it = NewPin(p.Path);
            if (map.TryGetValue(it.Key, out var w)) it.Wins = w;
            list.Add(it);
        }
        foreach (var key in order)
        {
            if (pins.Any(p => p.Key == key)) continue;
            list.Add(new Item
            {
                Key = key, Path = paths[key], Wins = map[key], WinHandle = hw[key],
                Name = hw[key] != IntPtr.Zero ? Text(hw[key]) : System.IO.Path.GetFileNameWithoutExtension(paths[key])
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
        appliedW = curW;
        layer.Width = curW;
        ui.Width = curW + 2 * SIDE; ui.Height = UIH;
        ui.Left = (sw / dpi - ui.Width) / 2; ui.Top = sh / dpi - UIH;
    }

    // ---------- плавная анимация ----------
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
        if (Math.Abs(tgtW - curW) > 0.3) { curW += (tgtW - curW) * (1 - Math.Exp(-dt * 14)); busy = true; }
        else if (curW != tgtW) { curW = tgtW; capDue = true; }
        if (Math.Abs(curW - appliedW) > 0.01) ApplyWidth();

        double sd = slideTarget - slide;
        if (Math.Abs(sd) > 0.002) { slide += sd * (1 - Math.Exp(-dt * 11)); busy = true; } else slide = slideTarget;
        slideT.Y = slide * (H + MARGIN + 6);

        int n = row.Children.Count;
        if (k.Length != n) k = Enumerable.Repeat(1.0, n).ToArray();
        bool hv = hover && slide < 0.5;
        if (hv)
        {
            mx = double.IsNaN(mx) ? tx : mx + (tx - mx) * (1 - Math.Exp(-dt * 30));
            if (Math.Abs(tx - mx) > 0.3) busy = true;
        }
        double a = 1 - Math.Exp(-dt * 16), total = 0;
        for (int i = 0; i < n; i++)
        {
            double t = 1;
            if (hv) { double c = Math.Cos(Math.Min(Math.Abs(mx - (i * CELL + CELL / 2.0)) / RAD, 1) * Math.PI / 2); t = 1 + GAIN * c * c; }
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

    // ---------- ячейки ----------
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
        var m = Track(new ContextMenu());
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
            int i = it.Wins.IndexOf(lastFg);
            if (i >= 0 && it.Wins.Count == 1) { N.ShowWindow(lastFg, 6); return; }
            var h = i >= 0 ? it.Wins[(i + 1) % it.Wins.Count] : it.Wins[0];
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
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] public struct ABD { public int cb; public IntPtr hWnd; public uint cb2; public uint edge; public RECT rc; public IntPtr lp; }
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
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32")] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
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
    [DllImport("user32")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32")] public static extern void keybd_event(byte v, byte s, uint f, UIntPtr e);
    [DllImport("user32")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("dwmapi")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int s);
    [DllImport("dwmapi", EntryPoint = "DwmGetWindowAttribute")] public static extern int DwmGetRect(IntPtr h, int a, out RECT v, int s);
    [DllImport("shell32")] public static extern UIntPtr SHAppBarMessage(uint m, ref ABD d);
    [DllImport("shell32", CharSet = CharSet.Unicode)] public static extern IntPtr SHGetFileInfoW(string p, uint a, ref SHFI i, uint s, uint f);
    [DllImport("shell32")] public static extern int SHGetImageList(int s, ref Guid g, out IImageList l);
    [DllImport("kernel32")] static extern IntPtr OpenProcess(uint a, bool i, uint p);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int f, StringBuilder s, ref int n);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);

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
