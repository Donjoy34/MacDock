using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Windows.Networking.Connectivity;

class Item
{
    public string Id, Name, Aumid, Exe, Launch;
    public bool Pinned, Gone, IsApp;
    public Action Click;
    public FrameworkElement Visual;
    public Ellipse Dot;
    public double Slot = Dock.Size + Dock.Gap, Grow, X, Rest;
    public double BounceAt = -1, BounceFor;
    public List<IntPtr> Wins = new List<IntPtr>();
}

class Dock : Window
{
    const double Margin_ = 4, IconBottom = Margin_ + 8, Hop = 0.55;
    public static double Size, Gap, U; // U: how much bigger than the standard 32
    static double Zoom, Reach, BarH, Tall;
    static bool slow; // this computer cannot keep up: no blur until the next start
    public const string OnlyOne = "MacDock-single-instance";

    static void Measure()
    {
        Size = Set.Size; Zoom = Set.Zoom;
        U = Size / 32; Gap = 6 * U; Reach = 100 * U; BarH = Size + 14;
        Tall = Math.Ceiling(IconBottom + Size * Zoom + 72);
    }
    static readonly string PinDir = Environment.ExpandEnvironmentVariables(
        @"%APPDATA%\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    readonly Canvas canvas = new Canvas();
    readonly TranslateTransform slideBy = new TranslateTransform();
    readonly Border bar = new Border(), hit = new Border(), label = new Border();
    TextBlock wifiIcon, batteryIcon, batteryText, clockTime, clockDate;
    Item wifi, battery;
    readonly Window corner;
    double statusAt = -10;
    readonly TextBlock labelText = new TextBlock();
    readonly List<Item> items = new List<Item>();
    readonly Dictionary<IntPtr, string[]> known = new Dictionary<IntPtr, string[]>();
    readonly HashSet<string> broken = new HashSet<string>();
    readonly Stopwatch time = Stopwatch.StartNew();
    double last, zoom, mouse, left, right;
    double slide = 1, lastWanted, openedUntil;
    int edgeTicks;
    double pace; int frames;
    string[] pins; double pinsAt; volatile bool pinsChanged = true;
    FileSystemWatcher pinWatch;
    DispatcherTimer edge, soon;
    bool running, menuOpen, full, wanted = true;
    DateTime peekUntil;
    IntPtr me;
    readonly Dictionary<IntPtr, double> minimisedAt = new Dictionary<IntPtr, double>(), usedAt = new Dictionary<IntPtr, double>();
    Item hover, pickerFor, dragOn;
    double dragSince;
    bool dragging; // the pop-up was opened by a dragged file
    Window picker;
    IntPtr pickerReturn;
    double quietUntil; // windows flying away or back pass through the front, that is not using them
    static readonly string RemovedFile = System.IO.Path.Combine(Set.Dir, "removed.txt");
    readonly HashSet<string> removed = new HashSet<string>(File.Exists(RemovedFile) ? File.ReadAllLines(RemovedFile) : new string[0]);

    // How far a point `d` away from the cursor is pushed outwards: the integral of the magnification curve.
    // Using the integral keeps the point under the cursor still, so icons never slide away from the mouse.
    public static double Push(double d, double k)
    {
        double a = Math.Min(Math.Abs(d), Reach);
        return Math.Sign(d) * k * (a / 2 + Reach / (2 * Math.PI) * Math.Sin(Math.PI * a / Reach));
    }
    public static double Scale(double d, double k)
    {
        if (Math.Abs(d) >= Reach) return 1;
        double c = Math.Cos(Math.PI * d / (2 * Reach));
        return 1 + k * c * c;
    }

    Dock()
    {
        corner = Corner(ToggleDesktop);
        Title = "MacDock";
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true; Background = null;
        Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Content = canvas; canvas.RenderTransform = slideBy;

        bar.CornerRadius = new CornerRadius(8);
        bar.BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)); bar.BorderThickness = new Thickness(1);
        hit.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // reaches the screen edge
        label.CornerRadius = new CornerRadius(7); label.Padding = new Thickness(10, 4, 10, 5);
        label.Background = new SolidColorBrush(Color.FromArgb(235, 40, 41, 48)); label.IsHitTestVisible = false;
        labelText.Foreground = Brushes.White; labelText.FontSize = 13; label.Child = labelText;
        labelText.MaxWidth = 320; labelText.TextTrimming = TextTrimming.CharacterEllipsis;
        canvas.Children.Add(hit); canvas.Children.Add(bar); canvas.Children.Add(label);
        Panel.SetZIndex(label, 10);

        Build();

        Deactivated += delegate { LeavePicker(); };
        MouseMove += delegate { Wake(); };
        MouseLeave += delegate { Wake(); };
        MouseLeftButtonUp += delegate { if (hover != null) Press(hover); };
        MouseRightButtonUp += delegate { OpenMenu(hover); };
        AllowDrop = true;
        DragEnter += Dragged; DragOver += Dragged; Drop += Dragged;

        SourceInitialized += delegate
        {
            me = new WindowInteropHelper(this).Handle;
            Native.NeverActivate(me);
            int explorerRestarted = Native.RegisterWindowMessage("TaskbarCreated");
            HwndSource.FromHwnd(me).AddHook(delegate(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool done)
            {
                if (msg == explorerRestarted) Place();
                if (msg == Native.SettingsMessage) Setup.ShowSettings(Apply);
                return IntPtr.Zero;
            });
            edge = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) }; // only runs while the dock may hide
            edge.Tick += delegate { Reveal(); };
            // Windows tells us when something opens, closes or comes to the front; many at once become one refresh
            soon = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            soon.Tick += delegate { Refresh(); };
            Place();
            Refresh();
            Native.Watch(delegate(int what, IntPtr h) { if (what != 0x8001 || known.ContainsKey(h)) soon.Start(); });
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; // the clock, and anything without an event
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(GC.Collect)); // the full-size icons are not needed any more
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += delegate { statusAt = -10; }; // charger in or out: seen within a second
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate { Dispatcher.BeginInvoke(new Action(Place)); };
    }

    // The parts that depend on the settings.
    void Build()
    {
        Measure();
        foreach (Item it in items) { canvas.Children.Remove(it.Visual); canvas.Children.Remove(it.Dot); }
        items.Clear(); hover = null; statusAt = -10;
        wifiIcon = new TextBlock(); batteryIcon = new TextBlock(); batteryText = new TextBlock(); clockTime = new TextBlock(); clockDate = new TextBlock();
        bar.Height = BarH; hit.Height = BarH + Margin_;
        Paint();
        Add(new Item { Id = "start", Name = "Start", Visual = StartIcon(), Click = delegate { Native.WinKey(0); } });
        Add(new Item { Id = "sep", Slot = 12 * U, Visual = new Rectangle { Width = 1, Height = 27 * U, Fill = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), Margin = new Thickness(0, 0, 0, 4) } });
        wifi = new Item { Id = "wifi", Name = "Wi-Fi", Slot = 30 * U, Visual = Status(wifiIcon), Click = delegate { Native.WinKey(0x41); } };
        battery = new Item { Id = "battery", Name = "Battery", Slot = 66 * U, Visual = Status(batteryIcon, batteryText), Click = delegate { Native.WinKey(0x41); } };
        if (Set.Status) { Add(wifi); Add(battery); }
        Add(new Item { Id = "clock", Name = "Wi-Fi, sound, battery", Slot = 66 * U, Visual = Clock(), Click = delegate { Native.WinKey(0x41); } });
    }

    static bool Blur { get { return !Set.Light && !slow && Native.CanBlur; } }
    void Paint()
    {
        double dark = Blur ? Set.Dark * 2 + 30 : 215 + Set.Dark * 0.35; // without blur the bar must cover what is behind it
        bar.Background = new LinearGradientBrush(Color.FromArgb((byte)dark, 66, 68, 80), Color.FromArgb((byte)Math.Min(255, dark + 20), 28, 29, 36), 90);
    }

    void Apply()
    {
        ClosePicker();
        Build(); Place(); Refresh();
        foreach (Item it in items) it.Grow = 1; // a changed setting should not replay the opening animation
    }

    // ---- show desktop: a living drop of liquid glass in the bottom right corner, bending the live screen behind it ----
    static Window Corner(Action click)
    {
        const double size = LiquidGlass.Full, reach = 150; // reach: how far the drop follows the cursor before it lets go
        LiquidGlass glass = null; // made at the first visit
        bool able = RenderCapability.IsPixelShaderVersionSupported(3, 0); // otherwise the corner still works, without the effect
        var screen = new Image { Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Hidden };
        // the drop wakes up when the mouse touches this small square
        var hot = new Border { Width = 16, Height = 16, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetName(hot, "Show desktop");
        var w = new Window { Title = "MacDockCorner", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true, Background = null,
            Topmost = true, ShowInTaskbar = false, ShowActivated = false, Width = size, Height = size, Content = new Grid { Children = { screen, hot } } };
        IntPtr me = IntPtr.Zero;
        w.SourceInitialized += delegate
        {
            me = new WindowInteropHelper(w).Handle;
            Native.NeverActivate(me);
            able &= Native.SetWindowDisplayAffinity(me, 0x11); // left out of screen captures, or the glass would film itself
        };

        double grown = 0, body = 0, x = 0, y = 0, vx = 0, vy = 0, clicked = -10, last = 0, pace = 0, detail = 1;
        int frames = 0;
        bool running = false, awake = false, pressed = false;
        Point rested = new Point(-1000, -1000); // where the mouse was at the click; the drop returns once it moves on
        var clock = Stopwatch.StartNew();
        Func<Point> cursor = delegate // distance from the corner
        {
            Native.POINT c; Native.GetCursorPos(out c);
            return new Point(SystemParameters.PrimaryScreenWidth - c.X / Native.Dpi, SystemParameters.PrimaryScreenHeight - c.Y / Native.Dpi);
        };
        EventHandler frame = null;
        frame = delegate
        {
            double now = clock.Elapsed.TotalSeconds, dt = Math.Min(now - last, 0.04), age = now - clicked;
            if (dt < 0.007) return; // more than 120 a second is wasted work
            last = now;
            // a computer that cannot keep up gets a coarser picture first, then no effect; the motion itself always stays on time
            pace += (dt - pace) * 0.08;
            if (++frames > 40 && pace > 0.036) { frames = 0; pace = 0.016; if (detail == 1) detail = 0.5; else able = false; }
            Point c = cursor();
            double far = Math.Sqrt(c.X * c.X + c.Y * c.Y);
            if (far > reach) awake = false;
            Native.ClickThrough(me, far > reach); // the passing wave never blocks what is under it
            bool dissolving = age < LiquidGlass.WaveSeconds || (c - rested).Length < 3;
            if (!dissolving) rested = new Point(-1000, -1000);

            // everything eases like something moving through honey: quick at first, then ever slower
            bool shown = awake && !dissolving;
            grown += ((dissolving && awake ? 1.7 : shown ? (pressed ? 0.8 : 1) : 0.25) - grown) * (1 - Math.Exp(-dt * (shown ? 6.5 : 3.2)));
            body += ((shown ? 1 : 0) - body) * (1 - Math.Exp(-dt * (shown ? 8 : 5.5)));
            // the free end is pulled towards the cursor, heavy and damped
            double tx = awake ? c.X * 0.92 : 0, ty = awake ? c.Y * 0.92 : 0;
            for (int i = 0; i < 4; i++)
            {
                vx += ((tx - x) * 70 - vx * 13) * dt / 4; vy += ((ty - y) * 70 - vy * 13) * dt / 4;
                x += vx * dt / 4; y += vy * dt / 4;
            }

            if (!able || body < 0.003 && !shown && age > LiquidGlass.WaveSeconds)
            {
                if (awake && able) { screen.Visibility = Visibility.Hidden; return; } // waiting for the mouse to move on
                grown = body = x = y = vx = vy = 0; running = false;
                Native.ClickThrough(me, false);
                CompositionTarget.Rendering -= frame;
                screen.Visibility = Visibility.Hidden;
                return;
            }
            double side = age < LiquidGlass.WaveSeconds ? size : 260; // the drop alone needs only a small part
            ImageSource behind = Native.ScreenBehind(w.Left + size, w.Top + size, ref side, detail, age < 0.8);
            if (behind == null) return; // the first copy is still on its way
            screen.Source = behind; screen.Width = screen.Height = glass.Side = side;
            glass.Grown = grown; glass.Body = body; glass.Tip = new Point(x, y); glass.Time = now % 1000; glass.Age = Math.Min(age, 100);
            screen.Visibility = Visibility.Visible;
        };
        hot.MouseEnter += delegate
        {
            awake = true;
            if (running || !able || Set.Light) return;
            if (glass == null) screen.Effect = glass = new LiquidGlass();
            running = true; last = clock.Elapsed.TotalSeconds; frames = 0; pace = 0.016;
            Native.ForgetScreen();
            CompositionTarget.Rendering += frame;
        };
        w.MouseLeftButtonDown += delegate { pressed = awake; };
        w.MouseLeftButtonUp += delegate
        {
            if (!pressed || !awake) { pressed = false; return; }
            pressed = false;
            clicked = clock.Elapsed.TotalSeconds; rested = cursor();
            click();
        };
        return w;
    }

    // Windows brings the windows back with any of them in front, so the last one used is put in front afterwards.
    void ToggleDesktop()
    {
        NoteUsed();
        IntPtr last = usedAt.OrderByDescending(u => u.Value).Select(u => u.Key).FirstOrDefault(Native.IsWindow);
        bool back = last != IntPtr.Zero && Native.IsIconic(last); // the desktop is showing now
        quietUntil = time.Elapsed.TotalSeconds + 1;
        var t = new Thread(delegate()
        {
            Native.ToggleDesktop();
            if (back) Dispatcher.BeginInvoke(new Action(delegate { BringBack(last); }));
        }) { IsBackground = true }; // on its own thread, so the animation never stutters
        t.SetApartmentState(ApartmentState.STA); t.Start();
    }
    static void BringBack(IntPtr h)
    {
        int tries = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        t.Tick += delegate
        {
            if (++tries > 24 || !Native.IsWindow(h) || Native.MouseHeld()) { t.Stop(); return; } // a new click: the user is already elsewhere
            // Windows restores it itself; doing that too soon as well would shrink a maximised window
            if (Native.GetForegroundWindow() != Native.GetLastActivePopup(h) && (tries > 12 || !Native.IsIconic(h))) Native.Focus(h, 9);
        };
        t.Start();
    }

    // ---- look ----
    // The Windows 11 logo: one shape, so the gradient runs across all four squares.
    static FrameworkElement StartIcon()
    {
        double side = 28 * U, gap = 1.6 * U, pane = (side - gap) / 2;
        var squares = new GeometryGroup();
        foreach (double x in new[] { 0, pane + gap })
            foreach (double y in new[] { 0, pane + gap })
                squares.Children.Add(new RectangleGeometry(new Rect(x, y, pane, pane), 1, 1));
        return new System.Windows.Shapes.Path { Data = squares, Width = side, Height = side,
            Fill = new LinearGradientBrush(Color.FromRgb(110, 218, 255), Color.FromRgb(0, 120, 212), 45) };
    }

    FrameworkElement Clock()
    {
        var p = new StackPanel { Width = 66 * U - Gap, VerticalAlignment = VerticalAlignment.Center };
        foreach (var t in new[] { clockTime, clockDate }) { t.Foreground = Brushes.White; t.TextAlignment = TextAlignment.Center; p.Children.Add(t); }
        clockTime.FontSize = 12 * U; clockTime.FontWeight = FontWeights.SemiBold; clockDate.FontSize = 10 * U; clockDate.Opacity = 0.8;
        return new Grid { Height = Size, Children = { p } };
    }

    static FrameworkElement Status(TextBlock icon, TextBlock text = null)
    {
        icon.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"); icon.FontSize = 17 * U;
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var t in new[] { icon, text }) if (t != null) { t.Foreground = Brushes.White; t.VerticalAlignment = VerticalAlignment.Center; p.Children.Add(t); }
        if (text != null) { text.FontSize = 12 * U; text.Margin = new Thickness(4, 0, 0, 1); }
        return p;
    }

    void ShowStatus()
    {
        Native.POWER b; Native.GetSystemPowerStatus(out b);
        bool known = b.Percent <= 100, plugged = b.Plugged == 1;
        int tenth = known ? b.Percent / 10 : 0;
        batteryIcon.Text = ((char)(plugged ? (tenth == 10 ? 0xEA93 : tenth == 9 ? 0xE83E : 0xE85A + tenth) : (tenth == 10 ? 0xE83F : 0xE850 + tenth))).ToString();
        batteryText.Text = known ? b.Percent + "%" : "-";
        batteryIcon.Foreground = known && !plugged && b.Percent <= 20 ? Brushes.Tomato : Brushes.White;
        string left = b.SecondsLeft > 0 ? ", about " + b.SecondsLeft / 3600 + " h " + b.SecondsLeft / 60 % 60 + " min left" : "";
        battery.Name = !known ? "No battery" : "Battery " + b.Percent + "%" + (plugged ? ((b.Flags & 8) != 0 ? ", charging" : ", plugged in") : left);

        int glyph = 0xF384; string name = "Not connected"; // crossed-out globe
        try
        {
            var net = NetworkInformation.GetInternetConnectionProfile();
            if (net != null)
            {
                bool online = net.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess;
                name = net.ProfileName + (online ? "" : " (no internet)");
                if (net.IsWlanConnectionProfile)
                {
                    int bars = net.GetSignalBars() ?? 0; // 0 to 5
                    glyph = bars >= 4 ? 0xE701 : bars == 3 ? 0xE874 : bars == 2 ? 0xE873 : 0xE872;
                    name += ", signal " + bars + " of 5";
                }
                else glyph = 0xE839; // cable
            }
        }
        catch (COMException) { } // Windows network service not ready: shown as not connected
        wifiIcon.Text = ((char)glyph).ToString(); wifi.Name = name;
    }

    // Shrinks the 256 px original once, in high quality, to the exact pixel size of a fully zoomed icon.
    static FrameworkElement Picture(ImageSource src)
    {
        if (src != null)
        {
            int px = (int)Math.Round(Size * Zoom * Native.Dpi);
            var dv = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
            using (DrawingContext dc = dv.RenderOpen()) dc.DrawImage(src, new Rect(0, 0, px, px));
            var small = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
            small.Render(dv); small.Freeze(); src = small;
        }
        var img = new Image { Source = src, Width = Size, Height = Size };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);
        return img;
    }

    void Add(Item it, int at = -1)
    {
        // Wrapped so every kind of icon scales from the same bottom-centre point.
        var box = new Grid { Width = it.Slot - (it.Id == "sep" ? 0 : Gap), Height = Size, RenderTransformOrigin = new Point(0.5, 1) };
        box.Children.Add(it.Visual);
        it.Visual = box;
        box.RenderTransform = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } };
        AutomationProperties.SetName(box, it.Name ?? "");
        Canvas.SetTop(box, Tall - IconBottom - Size);
        it.Dot = new Ellipse { Width = 4, Height = 4, Fill = Brushes.White, Opacity = 0, IsHitTestVisible = false, RenderTransform = new TranslateTransform() }; // moved without a new layout
        Canvas.SetTop(it.Dot, Tall - Margin_ - 6);
        canvas.Children.Add(box); canvas.Children.Add(it.Dot);
        items.Insert(at < 0 ? items.Count : at, it);
        Wake();
    }

    void Place()
    {
        Width = SystemParameters.PrimaryScreenWidth; Height = Tall;
        Left = 0; Top = SystemParameters.PrimaryScreenHeight - Tall;
        Canvas.SetTop(bar, Tall - Margin_ - BarH); Canvas.SetTop(hit, Tall - Margin_ - BarH);
        corner.Left = SystemParameters.PrimaryScreenWidth - corner.Width; corner.Top = SystemParameters.PrimaryScreenHeight - corner.Height;
        Native.HideTaskbar(); Native.ForgetGlass();
        double dpi = PresentationSource.FromVisual(this).CompositionTarget.TransformToDevice.M22;
        if (Set.AutoHide) Native.Release(me); else Native.Reserve(me, (int)Math.Round((BarH + Margin_ * 2) * dpi));
        Wake();
    }

    // Over a fullscreen app the dock hides, and slides up when the mouse rests on the bottom edge of the screen.
    void Reveal()
    {
        double now = time.Elapsed.TotalSeconds;
        Native.POINT p; Native.GetCursorPos(out p);
        edgeTicks = Native.AtBottomEdge(p) ? edgeTicks + 1 : 0;
        if (!(full || Set.AutoHide) || edgeTicks >= 2 || menuOpen || picker != null || hover != null || Native.ShellMenuOpen() || items.Any(i => i.BounceAt >= 0)) lastWanted = now;
        wanted = DateTime.Now >= peekUntil && now - lastWanted < 0.4;
        if (wanted && !IsVisible) { Show(); Native.KeepOnTop(me); }
        bool cornerOn = Set.Corner && !full && DateTime.Now >= peekUntil; // stays out of the way of fullscreen apps and the real taskbar
        if (cornerOn != corner.IsVisible) { if (cornerOn) { corner.Show(); Native.KeepOnTop(new WindowInteropHelper(corner).Handle); } else corner.Hide(); }
        if (wanted ? slide < 1 : slide > 0) Wake();
        edge.IsEnabled = full || Set.AutoHide || !wanted;
    }

    // ---- animation: runs only while something is moving or the mouse is on the dock ----
    void Wake()
    {
        if (running) return;
        running = true; last = time.Elapsed.TotalSeconds; frames = 0; pace = 0.016;
        CompositionTarget.Rendering += Frame;
    }

    void Frame(object sender, EventArgs e)
    {
        double now = time.Elapsed.TotalSeconds, dt = Math.Min(now - last, 0.05);
        if (dt < 0.004) return;
        last = now;
        pace += (dt - pace) * 0.08; // everything below is based on time, so a skipped frame never slows the motion
        if (++frames > 40 && pace > 0.036 && !slow) { slow = true; Paint(); }

        Native.POINT p; Native.GetCursorPos(out p);
        Point c = PointFromScreen(new Point(p.X, p.Y));
        double top = Tall - (zoom > 0.05 ? IconBottom + Size * Zoom : BarH + Margin_);
        bool inside = menuOpen || (IsVisible && wanted && c.X >= left && c.X <= right && c.Y >= top && c.Y <= Tall);

        if (!menuOpen) mouse = zoom < 0.02 ? c.X : mouse + (c.X - mouse) * (1 - Math.Exp(-dt * 35));
        zoom += ((inside ? 1 : 0) - zoom) * (1 - Math.Exp(-dt * 13));
        if (!inside && zoom < 0.002) zoom = 0; else if (inside && zoom > 0.998) zoom = 1;
        double k = zoom * (Zoom - 1);

        slide += ((wanted ? 1 : 0) - slide) * (1 - Math.Exp(-dt * 14));
        if (Math.Abs((wanted ? 1 : 0) - slide) < 0.004) slide = wanted ? 1 : 0;
        slideBy.Y = (1 - slide) * (BarH + Margin_ + 4);
        if (slide == 0 && IsVisible) Hide();

        bool moving = slide != (wanted ? 1 : 0);
        for (int i = items.Count - 1; i >= 0; i--)
        {
            Item it = items[i];
            double goal = it.Gone ? 0 : 1;
            it.Grow += (goal - it.Grow) * (1 - Math.Exp(-dt * 11));
            if (Math.Abs(goal - it.Grow) < 0.004) it.Grow = goal; else moving = true;
            if (it.Gone && it.Grow == 0) { canvas.Children.Remove(it.Visual); canvas.Children.Remove(it.Dot); items.Remove(it); }
        }

        double total = 0, dpi = Native.Dpi;
        foreach (Item it in items) total += it.Slot * it.Grow;
        double fit = Math.Min(1, (Width - 140) / total); // shrink when crowded
        double restLeft = (Width - total * fit) / 2, x = restLeft;
        hover = null; double best = double.MaxValue;
        foreach (Item it in items)
        {
            double w = it.Slot * it.Grow * fit;
            it.Rest = x + w / 2; x += w;
            it.X = it.Rest + Push(it.Rest - mouse, k);
            double s = Scale(it.Rest - mouse, k) * it.Grow * fit, up = 0;

            if (it.BounceAt >= 0)
            {
                double t = now - it.BounceAt;
                if (t >= it.BounceFor) it.BounceAt = -1;
                else { up = Math.Abs(Math.Sin(Math.PI * t / Hop)) * 18; moving = true; }
            }
            var tg = (TransformGroup)it.Visual.RenderTransform;
            var sc = (ScaleTransform)tg.Children[0]; var tr = (TranslateTransform)tg.Children[1];
            sc.ScaleX = sc.ScaleY = s; tr.X = it.X - it.Visual.Width / 2; tr.Y = -up;
            if (k == 0) tr.X = Math.Round(tr.X * dpi) / dpi; // at rest, sit on whole pixels
            ((TranslateTransform)it.Dot.RenderTransform).X = it.X - 2;
            double dist = Math.Abs(it.X - c.X);
            if (inside && it.Name != null && !it.Gone && dist < best) { best = dist; hover = it; }
        }

        double l0 = restLeft - 8, r0 = x + 8;
        left = l0 + Push(l0 - mouse, k); right = r0 + Push(r0 - mouse, k);
        Canvas.SetLeft(bar, left); Canvas.SetLeft(hit, left); bar.Width = hit.Width = right - left;
        double barTop = Top + Tall - Margin_ - BarH + slideBy.Y;
        Native.Glass(me, IsVisible && slide > 0 && Blur, left, barTop, right, barTop + BarH);

        label.Visibility = hover != null && hover.BounceAt < 0 && !menuOpen && picker == null ? Visibility.Visible : Visibility.Hidden;
        if (hover != null)
        {
            if (labelText.Text != hover.Name) labelText.Text = hover.Name;
            label.Measure(new Size(400, 50));
            Canvas.SetLeft(label, hover.X - label.DesiredSize.Width / 2);
            Canvas.SetTop(label, Tall - IconBottom - Size * Scale(hover.Rest - mouse, k) * fit - label.DesiredSize.Height - 8);
            label.Opacity = zoom;
        }

        // also rests while the mouse holds still on the dock; the next mouse move wakes it
        bool still = !inside ? zoom == 0 : zoom == 1 && (menuOpen || (IsMouseOver && Math.Abs(mouse - c.X) < 0.1));
        if (hover == null) dragOn = null;
        if (still && !moving) { running = false; CompositionTarget.Rendering -= Frame; }
    }

    // ---- which apps are pinned / open ----
    void Refresh()
    {
        soon.Stop();
        DateTime n = DateTime.Now;
        clockTime.Text = n.ToShortTimeString(); clockDate.Text = n.ToString("ddd d MMM");

        if (time.Elapsed.TotalSeconds - statusAt > 10 && Set.Status) { statusAt = time.Elapsed.TotalSeconds; ShowStatus(); }

        bool peek = n < peekUntil;
        if (!peek) Native.HideTaskbar(); // Explorer sometimes shows it again by itself

        if (pinsChanged || time.Elapsed.TotalSeconds - pinsAt > 30)
        {
            pinsChanged = false; pinsAt = time.Elapsed.TotalSeconds;
            pins = Pins().Where(f => !removed.Contains(PinKey(f))).OrderBy(f => f.EndsWith("File Explorer.lnk") ? 0 : 1).ThenBy(f => f).ToArray();
            if (pinWatch == null && Directory.Exists(PinDir))
            {
                pinWatch = new FileSystemWatcher(PinDir, "*.lnk");
                FileSystemEventHandler changed = delegate { pinsChanged = true; };
                pinWatch.Created += changed; pinWatch.Deleted += changed; pinWatch.Changed += changed; pinWatch.Renamed += delegate { pinsChanged = true; };
                pinWatch.EnableRaisingEvents = true;
            }
        }
        foreach (Item it in items) if (it.Pinned) it.Gone = !pins.Contains(it.Id);
        foreach (string lnk in pins)
        {
            if (broken.Contains(lnk) || items.Any(i => i.Id == lnk)) continue;
            string[] info = Native.Link(lnk); // app id, target, arguments
            if (info[1] != null && System.IO.Path.IsPathRooted(info[1]) && !File.Exists(info[1]) && !Directory.Exists(info[1])) { broken.Add(lnk); continue; } // app was moved or uninstalled
            Add(new Item { Id = lnk, Name = System.IO.Path.GetFileNameWithoutExtension(lnk), Pinned = true, IsApp = true, Launch = lnk,
                Aumid = info[0], Exe = string.IsNullOrEmpty(info[2]) ? info[1] : null,
                Visual = Picture(Native.Icon(info[2] == null && info[1] != null && File.Exists(info[1]) ? info[1] : lnk) ?? Native.Icon(lnk)) },
                items.FindLastIndex(i => i.Pinned || i.Id == "start") + 1);
        }

        var before = items.ToDictionary(i => i, i => i.Wins.ToArray());
        foreach (Item it in items) it.Wins.Clear();
        List<IntPtr> open = Native.AppWindows();
        full = Native.FullscreenInFront(me, open);
        foreach (IntPtr dead in known.Keys.Except(open).ToList()) { known.Remove(dead); minimisedAt.Remove(dead); usedAt.Remove(dead); }
        foreach (IntPtr w in open)
            if (!Native.IsIconic(w)) minimisedAt.Remove(w);
            else if (!minimisedAt.ContainsKey(w)) minimisedAt[w] = time.Elapsed.TotalSeconds;
        NoteUsed();
        foreach (IntPtr w in open) // front-most first
        {
            string[] id;
            if (!known.TryGetValue(w, out id)) known[w] = id = Native.Identify(w); // app id, exe
            string aumid = id[0], exe = id[1];
            if (aumid == null && exe == null) continue;
            Item it = items.FirstOrDefault(i => i.IsApp && Same(i.Aumid, aumid) && !(i.Pinned && i.Gone))
                   ?? items.FirstOrDefault(i => i.IsApp && Same(i.Exe, exe) && !(i.Pinned && i.Gone) && (i.Pinned || aumid == null))
                   ?? items.FirstOrDefault(i => i.IsApp && !(i.Pinned && i.Gone) && Same(NoProfile(i.Aumid), NoProfile(aumid))); // other Chrome profiles share its icon
            if (it == null)
            {
                string app = aumid == null ? null : "shell:AppsFolder\\" + aumid;
                ImageSource icon = app == null ? null : Native.Icon(app);
                string launch = icon != null ? app : exe;
                it = new Item { Id = aumid ?? exe, Name = (icon != null ? Native.ShellName(app) : null) ?? Native.Describe(exe) ?? Native.Text(w),
                    IsApp = true, Aumid = aumid, Exe = exe, Launch = launch, Visual = Picture(icon ?? (exe == null ? null : Native.Icon(exe))) };
                Add(it, items.FindIndex(i => i.Id == "sep"));
            }
            it.Gone = false;
            it.Wins.Add(w);
        }
        foreach (Item it in items.Where(i => i.IsApp))
        {
            if (!it.Pinned) it.Gone = it.Wins.Count == 0;
            it.Dot.Opacity = it.Wins.Count > 0 ? 0.9 : 0;
            IntPtr[] had;
            IntPtr fresh = it.Wins.Except(before.TryGetValue(it, out had) ? had : new IntPtr[0]).FirstOrDefault();
            if (fresh == IntPtr.Zero) continue;
            if (time.Elapsed.TotalSeconds < openedUntil) { openedUntil = 0; if (full) Focus(fresh); }
            if (it.BounceAt >= 0) // opened: finish this hop, then stop
                it.BounceFor = Math.Min(it.BounceFor, Math.Ceiling((time.Elapsed.TotalSeconds - it.BounceAt) / Hop) * Hop);
        }
        if (picker != null && ((Panel)picker.Content).Children.Count != pickerFor.Wins.Count) // a window opened or closed meanwhile
        {
            if (pickerFor.Wins.Count == 0) ClosePicker(); else ShowPicker(pickerFor, true);
        }
        if (items.Any(i => i.Gone)) Wake();
        Reveal();
    }

    static string NoProfile(string aumid) { return aumid == null ? null : aumid.Split(new[] { ".UserData." }, StringSplitOptions.None)[0]; }
    static string[] Pins() { return Directory.Exists(PinDir) ? Directory.GetFiles(PinDir, "*.lnk") : new string[0]; }
    // With the creation time, so that pinning the app again in Windows brings it back.
    static string PinKey(string lnk) { return System.IO.Path.GetFileName(lnk) + "|" + File.GetCreationTimeUtc(lnk).Ticks; }
    void SetRemoved(string lnk, bool remove)
    {
        if (remove) removed.Add(PinKey(lnk)); else removed.Remove(PinKey(lnk));
        Set.Store(RemovedFile, removed.ToArray());
        pinsChanged = true; Refresh();
    }

    static bool Same(string a, string b) { return a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

    // ---- actions ----
    void Press(Item it)
    {
        bool again = picker != null && pickerFor == it;
        ClosePicker();
        if (!it.IsApp) { it.Click(); return; }
        if (it.Wins.Count == 0) { Open(it); return; }
        if (it.Wins.Count > 1)
        {
            if (again) // second click: minimise them all, noted as one moment
            {
                double now = time.Elapsed.TotalSeconds;
                foreach (IntPtr w in it.Wins) { if (!Native.IsIconic(w)) minimisedAt[w] = now; Native.ShowWindowAsync(w, 6); }
            }
            else if (it.Wins.All(Native.IsIconic)) // bring back the last one minimised; minimised together: the last one used
                Focus(it.Wins.OrderByDescending(w => When(minimisedAt, w)).ThenByDescending(w => When(usedAt, w)).First());
            else ShowPicker(it);
        }
        else if (it.Wins[0] == Native.GetForegroundWindow()) Native.ShowWindowAsync(it.Wins[0], 6); // minimise
        else Focus(it.Wins[0]);
    }

    // ---- dragging a file: holding it over an icon brings that app forward, so the file can be dropped there ----
    const double Hold = 0.5;
    static void NoDrop(DragEventArgs e) { e.Effects = DragDropEffects.None; e.Handled = true; } // the dock itself takes no files
    void Dragged(object sender, DragEventArgs e)
    {
        NoDrop(e); Wake();
        double now = time.Elapsed.TotalSeconds;
        if (hover != dragOn) { dragOn = hover; dragSince = now; }
        if (dragOn == null || now - dragSince < Hold) return;
        dragSince = double.MaxValue; // once per visit
        if (dragOn.Wins.Count == 1) { ClosePicker(); Focus(dragOn.Wins[0]); }
        else if (dragOn.Wins.Count > 1)
        {
            dragging = true;
            ShowPicker(dragOn);
            var end = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) }; // let go anywhere else: the pop-up goes too
            end.Tick += delegate { if (Native.MouseHeld()) return; end.Stop(); dragging = false; ClosePicker(); };
            end.Start();
        }
    }

    static double When(Dictionary<IntPtr, double> at, IntPtr w) { double v; return at.TryGetValue(w, out v) ? v : -1; }
    void NoteUsed()
    {
        if (time.Elapsed.TotalSeconds < quietUntil) return;
        IntPtr f = Native.GetForegroundWindow();
        if (known.ContainsKey(f)) usedAt[f] = time.Elapsed.TotalSeconds;
    }

    // ---- pop-up with a live preview of each window of one app ----
    // shortcut: rows wrap but never scroll, add scrolling if someone keeps 30+ windows of one app open
    // A small round x, invisible until its row or preview is pointed at.
    static Button CloseButton(IntPtr h, string title, Action gone, Action refused)
    {
        var x = new Button { Width = 18, Height = 18, Opacity = 0, FocusVisualStyle = null, VerticalAlignment = VerticalAlignment.Center,
            Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
            "<Border x:Name='b' CornerRadius='9' Background='#50000000'><TextBlock Text='&#xE711;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='8' Foreground='White' HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
            "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#FF453A'/></Trigger></ControlTemplate.Triggers></ControlTemplate>") };
        AutomationProperties.SetName(x, "Close " + title);
        x.Click += delegate(object s, RoutedEventArgs e)
        {
            e.Handled = true;
            Native.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
            int tries = 0;
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            t.Tick += delegate
            {
                if (!Native.IsWindowVisible(h)) { t.Stop(); gone(); }
                else if (++tries > 9) { t.Stop(); refused(); Focus(Native.GetLastActivePopup(h)); } // it is asking something, like "save changes?"
            };
            t.Start();
        };
        return x;
    }

    void ShowPicker(Item it, bool refill = false)
    {
        Window old = picker;
        var row = new WrapPanel { MaxWidth = Width - 40, Margin = new Thickness(6) };
        var p = new Window { Title = "MacDockPicker", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true,
            ShowActivated = false, SizeToContent = SizeToContent.WidthAndHeight, Left = -10000, FontFamily = FontFamily, Content = row,
            Background = Brushes.Transparent };
        var look = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
            "<Border x:Name='b' CornerRadius='6' Padding='8' Background='Transparent'><ContentPresenter/></Border><ControlTemplate.Triggers>" +
            "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#0A6CFF'/></Trigger>" +
            "<Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='Background' Value='#0A6CFF'/></Trigger>" +
            "</ControlTemplate.Triggers></ControlTemplate>");
        var picture = ((Grid)it.Visual).Children[0] as Image;
        var previews = new Dictionary<IntPtr, FrameworkElement>();
        foreach (IntPtr w in it.Wins.OrderBy(w => w.ToInt64())) // steady order, not front-to-back
        {
            IntPtr h = w;
            var preview = new Grid { Width = 176, Height = 100, Margin = new Thickness(0, 6, 0, 0) };
            if (picture != null) preview.Children.Add(new Image { Source = picture.Source, Width = 40, Height = 40 }); // seen when there is no preview
            var title = new TextBlock { Text = Native.Text(h), Margin = new Thickness(22, 0, 22, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White, FontSize = 12, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Button x = CloseButton(h, title.Text, Refresh, ClosePicker);
            x.HorizontalAlignment = HorizontalAlignment.Right; // in the title row, because Windows draws the preview over everything
            var b = new Button { Template = look, FocusVisualStyle = null, Content = new StackPanel { Children = { new Grid { Width = 176, Children = { title, x } }, preview } } };
            b.MouseEnter += delegate { x.Opacity = 1; };
            b.MouseLeave += delegate { x.Opacity = 0; };
            b.IsKeyboardFocusWithinChanged += delegate { x.Opacity = b.IsKeyboardFocusWithin || b.IsMouseOver ? 1 : 0; };
            AutomationProperties.SetName(b, title.Text);
            Action choose = delegate { ClosePicker(); if (Native.CanMaximize(h)) { Native.ShowWindowAsync(h, 3); Focus(h, 3); } else Focus(h); };
            b.Click += delegate { choose(); };
            double since = -1;
            b.AllowDrop = true;
            b.DragOver += delegate(object s, DragEventArgs e)
            {
                NoDrop(e);
                if (since < 0) { since = time.Elapsed.TotalSeconds; ((Border)b.Template.FindName("b", b)).Background = new SolidColorBrush(Color.FromRgb(10, 108, 255)); }
                else if (time.Elapsed.TotalSeconds - since >= Hold) { since = double.MaxValue; choose(); }
            };
            b.DragLeave += delegate { if (!Native.MouseOver(b)) { since = -1; ((Border)b.Template.FindName("b", b)).ClearValue(Border.BackgroundProperty); } };
            row.Children.Add(b); previews[h] = preview;
        }
        NoteUsed();
        if (!refill) pickerReturn = Native.GetForegroundWindow();
        p.Deactivated += delegate { LeavePicker(); };
        p.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) { ClosePicker(); if (Native.IsWindow(pickerReturn)) Focus(pickerReturn); } };
        picker = p; pickerFor = it; Wake();
        p.Show(); p.UpdateLayout();
        IntPtr me2 = new WindowInteropHelper(p).Handle;
        HwndSource.FromHwnd(me2).CompositionTarget.BackgroundColor = Colors.Transparent;
        Native.RoundCorners(me2);
        Native.Blur(me2, 4, unchecked((int)0xB02C2524)); // acrylic with a dark tint, so white titles stay readable
        foreach (var v in previews)
        {
            Point at = v.Value.TranslatePoint(new Point(), row); // row margin is added below
            Native.Preview(me2, v.Key, at.X + row.Margin.Left, at.Y + row.Margin.Top, v.Value.Width, v.Value.Height);
        }
        p.Left = Math.Max(8, Math.Min(Width - p.ActualWidth - 8, it.X - p.ActualWidth / 2));
        double y = Top + Tall - IconBottom - Size * Zoom - 10 - p.ActualHeight;
        p.BeginAnimation(TopProperty, new DoubleAnimation(refill ? y : y + 14, y, TimeSpan.FromMilliseconds(160))
            { EasingFunction = new CubicEase() });
        if (!dragging) Focus(me2); // so that clicking anywhere else closes it
        if (old != null) old.Close();
    }

    // Clicking the dock also takes focus from the pop-up; then Press decides what happens, so only close when both lost it.
    void LeavePicker()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { if (picker != null && !picker.IsActive && !IsActive) ClosePicker(); }));
    }

    void ClosePicker()
    {
        Window p = picker;
        picker = null; // first, because closing also fires Deactivated
        if (p != null) { p.Close(); Wake(); }
    }

    // Windows lets nothing come to the front while Start is open, and a closing Start hands focus back to the app
    // behind it. So: close Start, then check a few times that our window really is, and stays, in front.
    static void Focus(IntPtr h, int restore = 9)
    {
        Native.CloseShellMenu();
        Native.Focus(h, restore);
        int tries = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        t.Tick += delegate
        {
            if (++tries > 8 || !Native.IsWindow(h) || (tries > 2 && Native.SameApp(h, Native.GetForegroundWindow()))) { t.Stop(); return; }
            if (!Native.SameApp(h, Native.GetForegroundWindow())) { Native.CloseShellMenu(); Native.Focus(h, restore); }
        };
        t.Start();
    }

    void Open(Item it)
    {
        it.BounceAt = time.Elapsed.TotalSeconds; it.BounceFor = Hop * 7; openedUntil = it.BounceAt + 20;
        Native.CloseShellMenu();
        if (!Run(it.Launch)) it.BounceAt = -1;
        Wake();
    }

    static bool Run(string what)
    {
        try { Process.Start(new ProcessStartInfo(what) { UseShellExecute = true }); return true; }
        catch (System.ComponentModel.Win32Exception ex)
        {
            if (ex.NativeErrorCode != 1223) MessageBox.Show("Could not open this app:\n" + ex.Message, "MacDock"); // 1223 = user said no to UAC
            return false;
        }
    }

    const string MenuLook = @"<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
<Style x:Key='menu' TargetType='ContextMenu'>
  <Setter Property='Foreground' Value='White'/><Setter Property='FontSize' Value='13'/><Setter Property='HasDropShadow' Value='False'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ContextMenu'>
    <Border x:Name='b' Padding='5' CornerRadius='8' Background='#38303038' BorderBrush='#38FFFFFF' BorderThickness='1'>
      <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
    </Border>
  </ControlTemplate></Setter.Value></Setter>
</Style>
<Style x:Key='item' TargetType='MenuItem'>
  <Setter Property='Foreground' Value='White'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='MenuItem'>
    <Border x:Name='b' CornerRadius='5' Padding='6,3,14,4' Background='Transparent'><DockPanel>
      <ContentPresenter ContentSource='Icon' Width='12' Margin='0,0,6,0' VerticalAlignment='Center'/>
      <ContentPresenter ContentSource='Header' VerticalAlignment='Center'/>
    </DockPanel></Border>
    <ControlTemplate.Triggers><Trigger Property='IsHighlighted' Value='True'><Setter TargetName='b' Property='Background' Value='#0A6CFF'/></Trigger></ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>
</Style>
<Style x:Key='line' TargetType='Separator'><Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Separator'><Border Height='1' Margin='10,5' Background='#30FFFFFF'/></ControlTemplate></Setter.Value></Setter></Style>
</ResourceDictionary>";

    void OpenMenu(Item it)
    {
        ClosePicker();
        var look = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(MenuLook);
        var m = new ContextMenu { Resources = look, Style = (Style)look["menu"], FontFamily = FontFamily };
        Func<string, string, Action, MenuItem> add = delegate(string mark, string text, Action act)
        {
            var mi = new MenuItem { Icon = new TextBlock { Text = mark, FontSize = 11, FontFamily = new FontFamily("Segoe UI Symbol"), HorizontalAlignment = HorizontalAlignment.Center }, Style = (Style)look["item"], Header = new TextBlock { Text = text, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis } };
            mi.Click += delegate { act(); };
            AutomationProperties.SetName(mi, text);
            m.Items.Add(mi);
            return mi;
        };
        if (it != null && it.IsApp)
        {
            Action line = delegate { m.Items.Add(new Separator { Style = (Style)look["line"] }); };
            IntPtr[] wins = it.Wins.ToArray();
            foreach (IntPtr w in wins)
            {
                IntPtr h = w;
                MenuItem mi = add(Native.IsIconic(h) ? "" : "\u25C6", Native.Text(h), delegate { Focus(h); });
                var text = (UIElement)mi.Header;
                Button x = CloseButton(h, Native.Text(h), delegate { m.Items.Remove(mi); }, delegate { m.IsOpen = false; });
                x.Margin = new Thickness(14, -1, -8, -1);
                DockPanel.SetDock(x, System.Windows.Controls.Dock.Right);
                mi.Header = null;
                mi.Header = new DockPanel { Children = { x, text } };
                mi.MouseEnter += delegate { x.Opacity = 1; };
                mi.MouseLeave += delegate { x.Opacity = 0; };
            }
            if (wins.Length > 0) line();
            add("", wins.Length > 0 ? "New Window" : "Open", delegate { Open(it); });
            if (wins.Length > 0) add("", wins.Length > 1 ? "Close All Windows" : "Close Window",
                delegate { foreach (IntPtr h in wins) Native.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero); });
            string gonePin = it.Pinned ? null : Pins().FirstOrDefault(f => removed.Contains(PinKey(f)) && (Same(Native.Link(f)[0], it.Aumid) || Same(Native.Link(f)[1], it.Exe)));
            if (it.Pinned) add("", "Remove from Dock", delegate { SetRemoved(it.Id, true); });
            else if (gonePin != null) add("", "Keep in Dock", delegate { SetRemoved(gonePin, false); });
        }
        if (it == null || (!it.IsApp && it.Id != "clock")) return; // Start, Wi-Fi and battery have no menu
        if (it.Id == "clock")
        {
            add("", "Notifications and Calendar", delegate { Native.WinKey(0x4E); });
            add("", "Show Windows Taskbar for 20 Seconds", delegate { peekUntil = DateTime.Now.AddSeconds(20); Reveal(); Native.ShowTaskbar(); });
            add("", "Dock Settings\u2026", delegate { Setup.ShowSettings(Apply); });
            add("", "Go Back to Windows Taskbar", delegate { Setup.SyncStartup(false); Application.Current.Shutdown(); });
            add("", "Quit Dock", delegate { Application.Current.Shutdown(); });
        }
        // centred above the clicked icon; WPF wants these numbers in screen pixels
        double middle = ((it == null ? mouse : it.X) - left) * Native.Dpi;
        m.PlacementTarget = bar; m.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        m.CustomPopupPlacementCallback = delegate(Size menu, Size target, Point offset)
        {
            return new[] { new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(middle - menu.Width / 2, -menu.Height - 26 * Native.Dpi), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal) };
        };
        menuOpen = true;
        HwndSource back = null; // frosted glass behind the menu
        Action frost = delegate
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
            {
                var top = PresentationSource.FromVisual(m) as HwndSource;
                if (!m.IsOpen || top == null) return;
                Point p = m.PointToScreen(new Point());
                if (back == null) back = Native.NewGlass("MacDockMenuGlass", 4, unchecked((int)0x90302A28));
                Native.PlaceGlass(back, top.Handle, p.X / Native.Dpi, p.Y / Native.Dpi, p.X / Native.Dpi + m.ActualWidth, p.Y / Native.Dpi + m.ActualHeight);
            }));
        };
        m.Opened += delegate { frost(); };
        m.SizeChanged += delegate { frost(); };
        m.Closed += delegate { menuOpen = false; if (back != null) back.Dispose(); Wake(); };
        Native.SetForegroundWindow(me); // otherwise clicking elsewhere would not close the menu
        m.IsOpen = true;
    }

    // ---- start ----
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--test")) return Test();
        if (args.Contains("--shader")) { File.WriteAllBytes(args[1], Native.CompileShader(LiquidGlass.Code)); return 0; }
        if (args.Contains("--restore")) { Setup.BackToWindows(); return 0; }
        if (args.Contains("--uninstall")) return Setup.Uninstall(args.Contains("--quiet"));
        if (args.Contains("--install")) { Setup.Install(true); return 0; }
        if (!Setup.Installed && !args.Contains("--run")) { new Application().Run(Setup.InstallWindow()); return 0; }
        bool first;
        using (new Mutex(true, OnlyOne, out first))
        {
            if (!first) { Native.PostMessage(Native.RunningDock(), Native.SettingsMessage, IntPtr.Zero, IntPtr.Zero); return 0; } // opened again: show the settings
            Set.Load(); Measure();
            Setup.SyncStartup(Set.Startup);
            using (Process p = Process.GetCurrentProcess()) p.PriorityClass = ProcessPriorityClass.AboveNormal; // little work, but it should stay on time when the computer is busy
            var dock = new Dock();
            try { new Application { ShutdownMode = ShutdownMode.OnMainWindowClose }.Run(dock); }
            finally { Native.Release(dock.me); Native.RestoreTaskbar(); }
            Native.End(); // all is saved and restored; .NET would spend 7 more seconds cleaning up memory
        }
        return 0;
    }

    // Exit code 0 = the magnification math holds: no overlap, no crossing, cursor point stays put.
    static int Test()
    {
        foreach (double size in new double[] { 24, 32, 56 })
            foreach (double z in new[] { 1, 1.75, 2.2 }) { Set.Size = size; Set.Zoom = z; Measure(); int bad = TestMath(); if (bad != 0) return bad; }
        return 0;
    }
    static int TestMath()
    {
        double k = Zoom - 1, slot = Size + Gap;
        for (double m = 0; m <= slot * 12; m += 0.5)
            for (int i = 0; i < 11; i++)
            {
                double a = i * slot + slot / 2, b = a + slot;
                double space = (b + Push(b - m, k)) - (a + Push(a - m, k));
                if (space < Size / 2 * (Scale(a - m, k) + Scale(b - m, k)) - 1e-9) return 1;
            }
        if (Push(0, k) != 0 || Math.Abs(Scale(0, k) - Zoom) > 1e-9 || Scale(Reach, k) != 1) return 2;
        if (Math.Abs(Push(Reach, k) - Push(Reach * 3, k)) > 1e-9 || Push(-20, k) != -Push(20, k)) return 3;
        return 0;
    }
}

// Runs on the graphics card: every pixel looks up the screen behind it at a bent position.
class LiquidGlass : ShaderEffect
{
    public const double Full = 640, WaveSeconds = 1.9;
    public const string Code = @"
sampler2D Screen : register(s0);
float Grown : register(c0); float Body : register(c1); float Time : register(c2); float Age : register(c3); float2 Tip : register(c4); float Side : register(c5);
static const float Seconds = 1.9;

float3 Look(float2 p) { return tex2Dlod(Screen, float4(saturate(1 - p / Side), 0, 0)).rgb; }

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = (1 - uv) * Side;            // distance from the corner
    float d = max(length(p), 0.001);
    float2 n = p / d;

    // the drop: one part anchored in the corner, one drawn to the cursor, melted together
    float stretch = length(Tip);
    float breath = 1 + 0.025 * sin(Time * 1.9);
    float R1 = Grown * (62 - stretch * 0.16) * breath;
    float R2 = Grown * (36 + stretch * 0.05) * (2 - breath);
    float2 v = p - Tip;
    float dv = max(length(v), 0.001);
    float s1 = d - R1, s2 = dv - R2;
    float soft = 30 + 34 * Grown;
    float h = saturate(0.5 + 0.5 * (s2 - s1) / soft);
    float depth = -(lerp(s2, s1, h) - soft * h * (1 - h));
    float2 m = lerp(v / dv, n, h);
    m /= max(length(m), 0.001);
    float inside = smoothstep(-0.9, 0.9, depth);
    float rim = saturate(1 - depth / 34) * inside;
    float2 bend = -m * (rim * rim * rim * 44 + saturate(depth / 60) * 5) * Body;

    // one thick, slow wave: runs out fast, then ever slower (logarithmic), widening and fading as it goes
    float q = saturate(Age / Seconds);
    float front = 30 + 500 * log(1 + 14 * q) / log(15);
    float width = 46 + 90 * q;
    float x = (d - front) / width;
    float swell = exp(-x * x * 0.5);
    float power = (1 - q) * (1 - q) * (1 - exp(-Age * 14)) * smoothstep(0, 150, Side - d);
    bend += n * x * swell * power * 95;

    // colours part only a little; several samples keep thin lines whole where the glass squeezes them
    float2 along = bend / max(length(bend), 0.001) * clamp(length(fwidth(bend)) * 0.8, 0, 5);
    float3 c = 0;
    for (int k = -3; k <= 3; k++)
    {
        float2 o = p + along * k / 3;
        c += float3(Look(o + bend * 0.88).r, Look(o + bend).g, Look(o + bend * 1.13).b) / 7;
    }

    // light: a fine bright outline with a slowly wandering glint, a soft sheen, a faint gleam on the wave
    float g = 0.5 + 0.5 * dot(m, float2(cos(Time * 0.5), sin(Time * 0.5)));
    float outline = saturate(1 - abs(depth - 1.3) / 1.4) * inside;
    float film = depth * 0.02 + Time * 0.06;
    c += Body * (outline * (0.22 + 0.55 * g * g) + rim * rim * (0.07 + 0.10 * (0.5 + 0.5 * cos(6.2832 * (film + float3(0, 0.33, 0.67))))) + inside * 0.04);
    c += swell * power * saturate(-x + 0.4) * 0.07;

    float seen = saturate(Body * 3) * inside;
    float alpha = saturate(max(seen, swell * power * 250));
    float shadow = (1 - inside) * exp(min(depth, 0) / 14) * 0.22 * Body;
    return float4(saturate(c) * alpha, alpha + shadow * (1 - alpha));
}";
    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(LiquidGlass), 0);
    static DependencyProperty Number(string name, int register) { return DependencyProperty.Register(name, typeof(double), typeof(LiquidGlass), new UIPropertyMetadata(0.0, PixelShaderConstantCallback(register))); }
    static readonly DependencyProperty GrownProperty = Number("Grown", 0), BodyProperty = Number("Body", 1), TimeProperty = Number("Time", 2), AgeProperty = Number("Age", 3), SideProperty = Number("Side", 5),
        TipProperty = DependencyProperty.Register("Tip", typeof(Point), typeof(LiquidGlass), new UIPropertyMetadata(new Point(), PixelShaderConstantCallback(4)));
    public double Grown { set { SetValue(GrownProperty, value); } }
    public double Body { set { SetValue(BodyProperty, value); } }
    public double Time { set { SetValue(TimeProperty, value); } }
    public double Side { set { SetValue(SideProperty, value); } }
    public double Age { set { SetValue(AgeProperty, value); } }
    public Point Tip { set { SetValue(TipProperty, value); } }

    public LiquidGlass()
    {
        PixelShader = new PixelShader();
        PixelShader.SetStreamSource(typeof(LiquidGlass).Assembly.GetManifestResourceStream("glass.ps")); // compiled by build.cmd
        UpdateShaderValue(InputProperty);
        foreach (var p in new[] { GrownProperty, BodyProperty, TimeProperty, AgeProperty, TipProperty, SideProperty }) UpdateShaderValue(p);
    }
}

static class Native
{
    public struct POINT { public int X, Y; }
    public struct POWER { public byte Plugged, Flags, Percent, Saver; public int SecondsLeft, SecondsFull; }
    [DllImport("kernel32.dll")] public static extern bool GetSystemPowerStatus(out POWER p);
    public struct RECT { public int L, T, R, B; }
    struct APPBARDATA { public int cb; public IntPtr hWnd; public uint msg, edge; public RECT rc; public IntPtr lParam; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct PKEY { public Guid fmt; public int pid; public PKEY(string g, int p) { fmt = new Guid(g); pid = p; } }
    [StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public short vt; short a, b, c; public IntPtr p; IntPtr q; }
    struct SIZE { public int W, H; }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore { void GetCount(out int n); void GetAt(int i, out PKEY k); [PreserveSig] int GetValue(ref PKEY k, out PROPVARIANT v); }
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE s, int flags, out IntPtr hbmp); }
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem { void Bind(IntPtr a, ref Guid b, ref Guid c, out IntPtr d); void GetParent(out IShellItem p); [PreserveSig] int GetDisplayName(int kind, out IntPtr name); }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetLastActivePopup(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int t, int flags);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, int flags, IntPtr extra);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string s);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int size);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int size);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int PrivateExtractIcons(string file, int index, int w, int h, IntPtr[] icons, int[] ids, int n, int flags);
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref WCADATA d);
    struct WCADATA { public int attr; public IntPtr data; public IntPtr size; }
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int f, StringBuilder s, ref int n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetApplicationUserModelId(IntPtr h, ref int n, StringBuilder s);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT v);
    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(int msg, ref APPBARDATA d);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr h, ref Guid iid, out IPropertyStore s);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bc, int flags, ref Guid iid, out IPropertyStore s);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, IntPtr bc, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);

    static readonly PKEY AppId = new PKEY("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3", 5);
    static readonly PKEY Target = new PKEY("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25", 2);
    static readonly PKEY Arguments = new PKEY("436F2667-14E2-4FEB-B30A-146C53B5B674", 100);

    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr p, int code);
    public static void End() { TerminateProcess((IntPtr)(-1), 0); } // -1 = this program

    // ---- taskbar ----
    public static void ForgetGlass() { gb = -2; } // place it again next time
    public static double Dpi { get { return GetSystemMetrics(0) / SystemParameters.PrimaryScreenWidth; } }
    static IntPtr Tray { get { return FindWindow("Shell_TrayWnd", null); } }
    static void TaskbarState(int state)
    {
        var d = new APPBARDATA { hWnd = Tray, lParam = (IntPtr)state };
        d.cb = Marshal.SizeOf(d);
        SHAppBarMessage(10, ref d);
    }
    public static void HideTaskbar()
    {
        if (!IsWindowVisible(Tray)) return;
        TaskbarState(1); // auto-hide, so Windows gives its strip of the screen back
        ShowWindow(Tray, 0);
    }
    public static void ShowTaskbar() { ShowWindow(Tray, 5); }
    // shortcut: always restores to "not auto-hide", save the old state if you ever use auto-hide without the dock
    public static void RestoreTaskbar() { TaskbarState(2); ShowTaskbar(); }

    // Keeps maximised windows above the dock.
    public static void Reserve(IntPtr h, int height)
    {
        Release(h);
        var d = new APPBARDATA { hWnd = h, edge = 3 };
        d.cb = Marshal.SizeOf(d);
        SHAppBarMessage(0, ref d);
        d.rc = new RECT { L = 0, R = GetSystemMetrics(0), B = GetSystemMetrics(1), T = GetSystemMetrics(1) - height };
        SHAppBarMessage(3, ref d);
    }
    public static void Release(IntPtr h)
    {
        var d = new APPBARDATA { hWnd = h };
        d.cb = Marshal.SizeOf(d);
        SHAppBarMessage(1, ref d);
    }

    // ---- liquid glass ----
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr h, int mode);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int fx, int fy, int op);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO i, int usage, out IntPtr bits, IntPtr section, int offset);
    struct BITMAPINFO { public int size, w, h; public short planes, bpp; public int compression, image, xppm, yppm, used, important, colour; }
    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IBlob { [PreserveSig] IntPtr Pointer(); [PreserveSig] IntPtr Size(); }
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)] static extern int D3DCompile(byte[] code, IntPtr length, string name, IntPtr defines, IntPtr include, string entry, string target, int f1, int f2, out IBlob result, out IBlob errors);

    public static byte[] CompileShader(string code)
    {
        byte[] text = Encoding.ASCII.GetBytes(code); IBlob result, errors;
        if (D3DCompile(text, (IntPtr)text.Length, null, IntPtr.Zero, IntPtr.Zero, "main", "ps_3_0", 0, 0, out result, out errors) != 0)
            throw new InvalidOperationException(errors == null ? "shader" : Marshal.PtrToStringAnsi(errors.Pointer()));
        var b = new byte[result.Size().ToInt32()];
        Marshal.Copy(result.Pointer(), b, 0, b.Length);
        return b;
    }

    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int fx, int fy, int fw, int fh, int op);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    class Copy { public IntPtr Dc, Bits; public WriteableBitmap Picture; public double Side; public int X, Y, Full, N; }
    static readonly Dictionary<int, Copy> copies = new Dictionary<int, Copy>(); // one per size, so changing size never stutters
    static IntPtr screenDc;
    static Copy coming, shown;
    static volatile bool copying;
    static AutoResetEvent copyNow;
    public static void ForgetScreen() { coming = shown = null; }

    // Windows makes whoever copies the screen wait for the monitor, so a second thread does that. This hands out its latest
    // picture (null when there is none yet), says how big a part of the screen it shows, and asks for the next one.
    // Every copy costs one animation frame, so a picture that stands still is only looked at 4 times a second.
    public static ImageSource ScreenBehind(double right, double bottom, ref double side, double detail, bool lively)
    {
        if (!copying)
        {
            if (coming != null) { coming.Picture.WritePixels(new Int32Rect(0, 0, coming.N, coming.N), coming.Bits, coming.N * coming.N * 4, coming.N * 4); shown = coming; coming = null; }
            int full = (int)Math.Round(side * Dpi), n = (int)(full * detail), now = Environment.TickCount;
            if (shown != null && shown.N == n && now - asked < (lively || changed ? 40 : 250)) { side = shown.Side; return shown.Picture; }
            asked = now;
            if (!copies.TryGetValue(n, out coming))
            {
                if (screenDc == IntPtr.Zero) screenDc = GetDC(IntPtr.Zero);
                var i = new BITMAPINFO { size = 40, w = n, h = -n, planes = 1, bpp = 32 };
                copies[n] = coming = new Copy { Dc = CreateCompatibleDC(screenDc), N = n, Picture = new WriteableBitmap(n, n, 96, 96, PixelFormats.Bgr32, null) };
                SelectObject(coming.Dc, CreateDIBSection(screenDc, ref i, 0, out coming.Bits, IntPtr.Zero, 0));
            }
            coming.Side = side; coming.Full = full; coming.X = (int)Math.Round(right * Dpi) - full; coming.Y = (int)Math.Round(bottom * Dpi) - full;
            if (copyNow == null) { copyNow = new AutoResetEvent(false); new Thread(CopyScreen) { IsBackground = true }.Start(); }
            work = coming; copying = true; copyNow.Set();
        }
        if (shown == null) return null;
        side = shown.Side;
        return shown.Picture;
    }
    static Copy work;
    static int asked, seen;
    static volatile bool changed;
    static void CopyScreen()
    {
        while (copyNow.WaitOne())
        {
            Copy c = work;
            if (c.N == c.Full) BitBlt(c.Dc, 0, 0, c.N, c.N, screenDc, c.X, c.Y, 0x00CC0020); else StretchBlt(c.Dc, 0, 0, c.N, c.N, screenDc, c.X, c.Y, c.Full, c.Full, 0x00CC0020);
            GdiFlush();
            int sum = c.N;
            for (int i = 0; i < c.N * c.N; i += 61) sum = unchecked(sum * 31 + Marshal.ReadInt32(c.Bits, i * 4)); // a sample is enough
            changed = sum != seen; seen = sum;
            copying = false;
        }
    }
    // ---- news from Windows about other programs' windows ----
    delegate void WinEvent(IntPtr hook, int what, IntPtr h, int obj, int child, int thread, int time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(int first, int last, IntPtr module, WinEvent f, int pid, int thread, int flags);
    static WinEvent keep; // Windows holds on to it, so it must not be cleaned up
    public static void Watch(Action<int, IntPtr> seen)
    {
        keep = delegate(IntPtr hook, int what, IntPtr h, int obj, int child, int thread, int time)
        {
            if (obj == 0 && child == 0 && h != IntPtr.Zero && (GetWindowLong(h, -16) & 0x40000000) == 0) seen(what, h); // whole windows only
        };
        // to the front; minimised or restored; closed, shown, hidden; moved to or from another desktop
        foreach (var range in new[] { new[] { 3, 3 }, new[] { 0x16, 0x17 }, new[] { 0x8001, 0x8003 }, new[] { 0x8017, 0x8018 } })
            SetWinEventHook(range[0], range[1], IntPtr.Zero, keep, 0, 0, 0);
    }

    public static readonly int SettingsMessage = RegisterWindowMessage("MacDockSettings");
    // By class too: a folder window called MacDock has the same title.
    public static IntPtr RunningDock()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l) { if (Text(h) == "MacDock" && Class(h).StartsWith("HwndWrapper[MacDock")) found = h; return found == IntPtr.Zero; }, IntPtr.Zero);
        return found;
    }
    // ---- frosted glass: a second window right behind the dock, because a see-through window cannot blur by itself ----
    static HwndSource glass;
    static bool rounded; // Windows 10 cannot round the blur, so there the bar is plain
    static int gx, gy, gr, gb = -1; // where the glass is now; -1 = hidden
    public static bool CanBlur { get { if (glass == null) glass = NewGlass("MacDockGlass", 3, 0); return rounded; } }
    public static HwndSource NewGlass(string name, int kind, int tint)
    {
        var p = new HwndSourceParameters(name, 1, 1);
        p.WindowStyle = unchecked((int)0x80000000); // WS_POPUP
        p.ExtendedWindowStyle = 0x08000000 | 0x80 | 0x8; // NOACTIVATE | TOOLWINDOW | TOPMOST
        var glass = new HwndSource(p);
        glass.CompositionTarget.BackgroundColor = Colors.Transparent;
        int round = 2, none = -2; // Windows own 8 px rounding: the only kind that also clips the blur; and no outline
        rounded = DwmSetWindowAttribute(glass.Handle, 33, ref round, 4) == 0;
        DwmSetWindowAttribute(glass.Handle, 34, ref none, 4);
        Blur(glass.Handle, kind, tint);
        return glass;
    }
    // 3 = plain blur, 4 = acrylic with a tint (AABBGGRR)
    public static void Blur(IntPtr h, int kind, int tint)
    {
        int[] accent = { kind, 2, tint, 0 };
        GCHandle pin = GCHandle.Alloc(accent, GCHandleType.Pinned);
        var d = new WCADATA { attr = 19, data = pin.AddrOfPinnedObject(), size = (IntPtr)16 };
        SetWindowCompositionAttribute(h, ref d);
        pin.Free();
    }
    public static void Glass(IntPtr dock, bool show, double l, double t, double r, double b)
    {
        if (!show) { if (gb != -1 && glass != null) ShowWindow(glass.Handle, 0); gb = -1; return; }
        double k = Dpi;
        int x = (int)Math.Round(l * k), y = (int)Math.Round(t * k), x2 = (int)Math.Round(r * k), y2 = (int)Math.Round(b * k);
        if (x == gx && y == gy && x2 == gr && y2 == gb) return; // did not move
        gx = x; gy = y; gr = x2; gb = y2;
        PlaceGlass(glass, dock, l, t, r, b);
    }
    public static void PlaceGlass(HwndSource glass, IntPtr above, double l, double t, double r, double b)
    {
        double k = Dpi;
        int x = (int)Math.Round(l * k), y = (int)Math.Round(t * k);
        SetWindowPos(glass.Handle, above, x, y, (int)Math.Round(r * k) - x, (int)Math.Round(b * k) - y, 0x50); // directly below that window, no activate, show
    }

    // ---- live previews ----
    struct THUMB { public int flags; public RECT dest, source; public byte opacity; public int visible, clientOnly; }
    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr id);
    [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr id, out SIZE s);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr id, ref THUMB p);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    public static void RoundCorners(IntPtr h) { int round = 2; DwmSetWindowAttribute(h, 33, ref round, 4); }

    // Windows itself draws the preview, and drops it when the pop-up closes.
    public static void Preview(IntPtr popup, IntPtr h, double x, double y, double w, double t)
    {
        IntPtr id; SIZE s;
        if (DwmRegisterThumbnail(popup, h, out id) != 0 || DwmQueryThumbnailSourceSize(id, out s) != 0 || s.W < 1 || s.H < 60) return;
        double fit = Math.Min(w / s.W, t / s.H), l = x + (w - s.W * fit) / 2, top = y + (t - s.H * fit) / 2;
        var p = new THUMB { flags = 1 | 8, visible = 1, dest = new RECT { L = (int)(l * Dpi), T = (int)(top * Dpi), R = (int)((l + s.W * fit) * Dpi), B = (int)((top + s.H * fit) * Dpi) } };
        DwmUpdateThumbnailProperties(id, ref p);
    }

    // Not for fixed-size windows, nor for one that is fullscreen already.
    public static bool CanMaximize(IntPtr h) { return (GetWindowLong(h, -16) & 0x10000) != 0 && !CoversScreen(h); }

    // ---- windows ----
    static string Class(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
    public static string Text(IntPtr h) { var s = new StringBuilder(512); GetWindowText(h, s, 512); return s.ToString(); }

    static bool CoversScreen(IntPtr h)
    {
        RECT r;
        return GetWindowRect(h, out r) && r.L <= 0 && r.T <= 0 && r.R >= GetSystemMetrics(0) && r.B >= GetSystemMetrics(1);
    }

    // True while a fullscreen app is the front-most app, also when only the Start menu or the dock is on top of it.
    public static bool FullscreenInFront(IntPtr dock, List<IntPtr> open)
    {
        IntPtr f = GetForegroundWindow();
        string c = Class(f); // desktop, Start menu and Alt-Tab also cover the screen
        if (f != dock && CoversScreen(f) && c != "Progman" && c != "WorkerW" && c != "Windows.UI.Core.CoreWindow" && c != "XamlExplorerHostIslandWindow") return true;
        if (c == "Progman" || c == "WorkerW") return false;
        // small always-on-top windows (picture-in-picture) do not count as "in front"
        return CoversScreen(open.FirstOrDefault(h => !IsIconic(h) && (CoversScreen(h) || (GetWindowLong(h, -20) & 8) == 0)));
    }

    public static bool ShellMenuOpen() { string c = Class(GetForegroundWindow()); return c == "Windows.UI.Core.CoreWindow" || c == "ControlCenterWindow"; } // Start, search, notifications; quick settings
    public static void ClickThrough(IntPtr h, bool on)
    {
        int now = GetWindowLong(h, -20), want = on ? now | 0x20 : now & ~0x20;
        if (now != want) SetWindowLong(h, -20, want);
    }
    public static void NeverActivate(IntPtr h) { SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x80); } // NOACTIVATE | TOOLWINDOW
    public static void CloseShellMenu() { if (ShellMenuOpen()) { keybd_event(0x1B, 0, 0, IntPtr.Zero); keybd_event(0x1B, 0, 2, IntPtr.Zero); } } // Esc
    public static bool AtBottomEdge(POINT p) { int h = GetSystemMetrics(1); return p.Y >= h - 2 && p.Y < h && p.X >= 0 && p.X < GetSystemMetrics(0); }
    public static void KeepOnTop(IntPtr h) { SetWindowPos(h, (IntPtr)(-1), 0, 0, 0, 0, 0x13); } // no move, size or activate
    public static bool SameApp(IntPtr a, IntPtr b) { int x, y; GetWindowThreadProcessId(a, out x); GetWindowThreadProcessId(b, out y); return a == b || (x == y && !CoversScreen(b)); }

    public static List<IntPtr> AppWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            int ex = GetWindowLong(h, -20), cloaked;
            bool forced = (ex & 0x40000) != 0; // WS_EX_APPWINDOW
            if (!IsWindowVisible(h) || (ex & 0x80) != 0 || (!forced && ((ex & 0x08000000) != 0 || GetWindow(h, 4) != IntPtr.Zero))) return true;
            if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
            if (Text(h) == "" || Class(h) == "Progman") return true;
            list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static void Focus(IntPtr h, int restore)
    {
        if (IsIconic(h)) ShowWindowAsync(h, restore);
        SetForegroundWindow(h);
    }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    public static bool MouseHeld() { return GetAsyncKeyState(GetSystemMetrics(23) != 0 ? 2 : 1) < 0; } // 23: left and right are swapped
    public static bool MouseOver(FrameworkElement e)
    {
        POINT c; GetCursorPos(out c);
        Point p = e.PointFromScreen(new Point(c.X, c.Y));
        return p.X >= 0 && p.Y >= 0 && p.X < e.ActualWidth && p.Y < e.ActualHeight;
    }

    // Shows the desktop; again brings the windows back. Asks Explorer directly, because a simulated Win+D sometimes gets lost.
    public static void ToggleDesktop()
    {
        Type t = Type.GetTypeFromProgID("Shell.Application");
        object shell = Activator.CreateInstance(t);
        t.InvokeMember("ToggleDesktop", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
        Marshal.ReleaseComObject(shell);
    }

    public static void WinKey(byte key)
    {
        keybd_event(0x5B, 0, 0, IntPtr.Zero);
        if (key != 0) { keybd_event(key, 0, 0, IntPtr.Zero); keybd_event(key, 0, 2, IntPtr.Zero); }
        keybd_event(0x5B, 0, 2, IntPtr.Zero);
    }

    // ---- identity and icons ----
    static string Read(IPropertyStore s, PKEY k)
    {
        PROPVARIANT v;
        if (s.GetValue(ref k, out v) != 0) return null;
        string r = v.vt == 31 ? Marshal.PtrToStringUni(v.p) : v.vt == 8 ? Marshal.PtrToStringBSTR(v.p) : null;
        PropVariantClear(ref v);
        return string.IsNullOrEmpty(r) ? null : r;
    }

    public static string[] Link(string lnk)
    {
        Guid iid = typeof(IPropertyStore).GUID; IPropertyStore s;
        if (SHGetPropertyStoreFromParsingName(lnk, IntPtr.Zero, 0, ref iid, out s) != 0) return new string[3];
        var r = new[] { Read(s, AppId), Read(s, Target), Read(s, Arguments) };
        Marshal.ReleaseComObject(s);
        return r;
    }

    public static string[] Identify(IntPtr h)
    {
        string app = null, exe = null;
        Guid iid = typeof(IPropertyStore).GUID; IPropertyStore s;
        if (SHGetPropertyStoreForWindow(h, ref iid, out s) == 0) { app = Read(s, AppId); Marshal.ReleaseComObject(s); }
        int pid; GetWindowThreadProcessId(h, out pid);
        IntPtr p = OpenProcess(0x1000, false, pid);
        if (p != IntPtr.Zero)
        {
            var b = new StringBuilder(1024); int n = 1024;
            if (QueryFullProcessImageName(p, 0, b, ref n)) exe = b.ToString();
            n = 1024; b = new StringBuilder(1024);
            if (app == null && GetApplicationUserModelId(p, ref n, b) == 0) app = b.ToString();
            CloseHandle(p);
        }
        if (app == null && exe != null && exe.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase)) app = "Microsoft.Windows.Explorer";
        if (app == null && exe != null && System.IO.Path.GetFileName(exe).ToLowerInvariant().StartsWith("java")) exe = JavaApp(Text(h)) ?? exe;
        return new[] { app, exe };
    }

    // Java apps run inside javaw.exe; the Start menu shortcut with the same name as the window tells which app it really is.
    static string JavaApp(string title)
    {
        foreach (var root in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs })
            try
            {
                foreach (string lnk in Directory.GetFiles(Environment.GetFolderPath(root), "*.lnk", SearchOption.AllDirectories)
                    .Where(f => title.StartsWith(System.IO.Path.GetFileNameWithoutExtension(f), StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => System.IO.Path.GetFileName(f).Length))
                {
                    string target = Link(lnk)[1];
                    if (target != null && File.Exists(target)) return target;
                }
            }
            catch (UnauthorizedAccessException) { } // a locked Start menu folder: keep the Java icon
        return null;
    }

    public static string Describe(string exe)
    {
        try { string d = exe == null ? null : FileVersionInfo.GetVersionInfo(exe).FileDescription; return string.IsNullOrWhiteSpace(d) ? null : d; }
        catch (IOException) { return null; }
    }

    public static string ShellName(string path)
    {
        Guid iid = typeof(IShellItem).GUID; object o; IntPtr n;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out o) != 0 || ((IShellItem)o).GetDisplayName(0, out n) != 0) return null;
        string s = Marshal.PtrToStringUni(n);
        Marshal.FreeCoTaskMem(n);
        return s;
    }

    // Programs without a large icon get a tiny one from the shell, centred in a big faint frame.
    static bool Tiny(BitmapSource b)
    {
        int w = b.PixelWidth, h = b.PixelHeight;
        var px = new byte[w * h * 4];
        b.CopyPixels(px, w * 4, 0);
        for (int y = h / 32; y < h - h / 32; y++)
            for (int x = w / 32; x < w - w / 32; x++)
            {
                bool middle = x >= w * 5 / 16 && x < w * 11 / 16 && y >= h * 5 / 16 && y < h * 11 / 16;
                if (!middle && px[(y * w + x) * 4 + 3] > 8) return false;
            }
        return true;
    }

    public static ImageSource Icon(string path)
    {
        BitmapSource b = ShellIcon(path, 256);
        if (b == null || !Tiny(b)) return b;
        var big = new IntPtr[1];
        if (File.Exists(path) && PrivateExtractIcons(path, 0, 256, 256, big, new int[1], 1, 0) == 1 && big[0] != IntPtr.Zero)
        {
            try { b = Imaging.CreateBitmapSourceFromHIcon(big[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); b.Freeze(); return b; }
            finally { DestroyIcon(big[0]); }
        }
        return ShellIcon(path, 48) ?? b; // 48 px is the size that comes without the frame
    }

    static BitmapSource ShellIcon(string path, int size)
    {
        Guid iid = typeof(IShellItemImageFactory).GUID; object o; IntPtr bmp;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out o) != 0) return null;
        if (((IShellItemImageFactory)o).GetImage(new SIZE { W = size, H = size }, 4, out bmp) != 0) return null; // 4 = icon, not thumbnail
        try
        {
            BitmapSource b = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            b.Freeze();
            return b;
        }
        finally { DeleteObject(bmp); }
    }
}
