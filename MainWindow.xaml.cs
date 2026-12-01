using System.Diagnostics;
using System.Globalization;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DynamicIsland;

public partial class MainWindow : Window
{
    // Liquid = thin line / drip following the mouse (sketch stages 1-4)
    // Pill   = small floating island (stage 5, or the resting lyrics pill while music plays)
    // Panel  = expanded island with tabs
    enum Mode { Liquid, Pill, Panel }
    Mode mode = Mode.Liquid;

    readonly Settings S = Settings.Load();
    readonly MediaService media = new();
    readonly SysMon sys = new();

    readonly Spring sD = new(2.5), sTw = new(40), sBw = new(40), sOx = new(0), sLiq = new(1),
                    sW = new(16), sH = new(10), sTop = new(1), sR = new(5), sShow = new(0), sPanel = new(0);
    readonly Spring[] all;

    readonly DispatcherTimer anim = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    readonly DispatcherTimer slow = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly Stopwatch sw = new();
    readonly UIElement[] views;

    Matrix toDip = Matrix.Identity;
    long last = Stopwatch.GetTimestamp();
    bool loading = true, dirty, forceDraw = true;
    int tick, tabIndex;
    string alertText = "", shownText = "";
    DateTime alertUntil, lastCollapse, outsideSince = DateTime.MaxValue;
    DateTime? timerEnd;
    double pillW = 110;

    static readonly string[] Accents = { "#7C5CFF", "#3B82F6", "#10B981", "#F59E0B", "#EF4444", "#EC4899", "#FFFFFF" };
    static readonly string[] Islands = { "#000000", "#0B1020", "#1A1025", "#101A14", "#2A0F14", "#1C1C1E" };

    // keyframes for the liquid shape, indexed by "how close is the mouse" (0 far .. 1 touching)
    static readonly double[] KP = { 0, .15, .4, .7, .9, 1 };
    static readonly double[] KD = { 2.5, 8, 26, 44, 50, 50 };    // drip depth
    static readonly double[] KTw = { 40, 70, 62, 46, 40, 40 };   // width where it attaches to the edge
    static readonly double[] KBw = { 40, 36, 28, 16, 12, 12 };   // width of the drop itself

    public MainWindow()
    {
        InitializeComponent();
        all = new[] { sD, sTw, sBw, sOx, sLiq, sW, sH, sTop, sR, sShow, sPanel };
        views = new UIElement[] { V0, V1, V2, V3, V4, V5 };

        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 0;

        AlertList.ItemsSource = S.Alerts;
        foreach (var h in Accents) Swatches.Children.Add(MakeSwatch(h, true));
        foreach (var h in Islands) IslandSwatches.Children.Add(MakeSwatch(h, false));

        SlScale.Value = S.Scale; SlOpacity.Value = S.Opacity; SlRadius.Value = S.Radius; SlGap.Value = S.TopGap;
        CkLyrics.IsChecked = S.LyricsCompact; CkLiquid.IsChecked = S.Liquid; Ck24.IsChecked = S.Clock24;
        CkSec.IsChecked = S.Seconds; CkAuto.IsChecked = S.AutoCollapse; CkStart.IsChecked = S.StartWithWindows;
        loading = false;
        Apply();

        media.Changed += () => Dispatcher.BeginInvoke(new Action(OnMediaChanged));
        _ = media.StartAsync();

        anim.Tick += Tick;
        slow.Tick += Slow;
        anim.Start();
        slow.Start();
        Closing += (_, _) => { S.Save(); sys.Dispose(); };
    }

    // ------------------------------------------------------------------ window plumbing
    void Win_SourceInitialized(object s, EventArgs e)
    {
        toDip = PresentationSource.FromVisual(this).CompositionTarget.TransformFromDevice;
        NoActivate(true);
    }

    // While collapsed the island never steals focus; while expanded it must (for typing)
    void NoActivate(bool on)
    {
        var h = new WindowInteropHelper(this).Handle;
        int ex = Native.GetWindowLong(h, -20) | 0x80;           // WS_EX_TOOLWINDOW: hide from Alt+Tab
        ex = on ? ex | 0x08000000 : ex & ~0x08000000;           // WS_EX_NOACTIVATE
        Native.SetWindowLong(h, -20, ex);
    }

    void Win_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Escape) Collapse(); }
    void Win_Deactivated(object s, EventArgs e) { if (mode == Mode.Panel) Collapse(); }

    void Body_Click(object s, MouseButtonEventArgs e)
    {
        if (mode == Mode.Pill && (DateTime.Now - lastCollapse).TotalMilliseconds > 300) { Expand(); e.Handled = true; }
    }

    void Expand()
    {
        mode = Mode.Panel;
        NoActivate(false);
        Activate();
        ShowTab(tabIndex);
        outsideSince = DateTime.MaxValue;
    }

    void Collapse()
    {
        if (mode != Mode.Panel) return;
        mode = Mode.Pill;
        NoActivate(true);
        lastCollapse = DateTime.Now;
        Keyboard.ClearFocus();
    }

    void Collapse_Click(object s, RoutedEventArgs e) => Collapse();
    void OpenSettings(object s, RoutedEventArgs e) { if (mode != Mode.Panel) Expand(); TabSettings.IsChecked = true; }
    void Quit(object s, RoutedEventArgs e) => Application.Current.Shutdown();

    // ------------------------------------------------------------------ animation loop
    void EnterPill()
    {
        if (mode == Mode.Liquid)
        {   // the drop "falls" out of the drip tip
            sW.V = Math.Max(10, sBw.V * 2); sH.V = 8; sTop.V = sD.V * 0.6; sR.V = 4;
        }
        mode = Mode.Pill;
    }

    bool Inside(Point c, double pad)
    {
        double k = S.Scale, cx = SystemParameters.PrimaryScreenWidth / 2;
        double half = sW.T * k / 2 + pad;
        return Math.Abs(c.X - cx) < half && c.Y < (sTop.T + sH.T) * k + pad;
    }

    static double Lerp(double p, double[] k)
    {
        for (int i = 1; i < KP.Length; i++)
            if (p <= KP[i]) return k[i - 1] + (k[i] - k[i - 1]) * (p - KP[i - 1]) / (KP[i] - KP[i - 1]);
        return k[^1];
    }

    void Tick(object s, EventArgs e)
    {
        long t = Stopwatch.GetTimestamp();
        double dt = Math.Min(0.05, (t - last) / (double)Stopwatch.Frequency);
        last = t;

        Native.GetCursorPos(out var p);
        var c = toDip.Transform(new Point(p.X, p.Y));
        double cx = SystemParameters.PrimaryScreenWidth / 2;
        double dist = Math.Sqrt((c.X - cx) * (c.X - cx) + c.Y * c.Y);
        bool rest = media.Playing && media.HasTrack, alert = DateTime.Now < alertUntil;

        // ---- state transitions
        switch (mode)
        {
            case Mode.Liquid:
                if (dist < 45 || rest || alert) EnterPill();
                break;
            case Mode.Pill:
                if (!rest && !alert && !Inside(c, 45)) mode = Mode.Liquid;
                break;
            case Mode.Panel:
                if (S.AutoCollapse && !Body.IsKeyboardFocusWithin && !Inside(c, 60))
                {
                    if (outsideSince == DateTime.MaxValue) outsideSince = DateTime.Now;
                    else if ((DateTime.Now - outsideSince).TotalSeconds > 1.2) Collapse();
                }
                else outsideSince = DateTime.MaxValue;
                break;
        }

        // ---- spring targets for the current state
        switch (mode)
        {
            case Mode.Liquid:
                double pr = S.Liquid ? Math.Clamp(1 - dist / S.Radius, 0, 1) : 0;
                sD.T = Lerp(pr, KD); sTw.T = Lerp(pr, KTw); sBw.T = Lerp(pr, KBw);
                sOx.T = Math.Clamp((c.X - cx) * 0.3, -24, 24) * pr;
                sLiq.T = S.Liquid ? 1 : 0; sShow.T = 0; sPanel.T = 0;
                sW.T = 16; sH.T = 10; sTop.T = sD.T * 0.5; sR.T = 5;
                break;
            case Mode.Pill:
                sLiq.T = 0; sShow.T = 1; sPanel.T = 0;
                sW.T = pillW; sH.T = 34; sTop.T = S.TopGap; sR.T = 17;
                break;
            case Mode.Panel:
                sLiq.T = 0; sShow.T = 1; sPanel.T = 1;
                sW.T = 540; sH.T = 340; sTop.T = S.TopGap; sR.T = 30;
                break;
        }

        bool moving = false;
        foreach (var sp in all) { sp.Step(dt); moving |= !sp.Settled; }
        if (moving || forceDraw) { Render(); forceDraw = false; }

        // idle = very low CPU: poll slowly while nothing is moving
        double iv = moving ? 16 : 40;
        if (anim.Interval.TotalMilliseconds != iv) anim.Interval = TimeSpan.FromMilliseconds(iv);
    }

    void Render()
    {
        double cx = Root.Width / 2, D = Math.Max(0.6, sD.V), tw = Math.Max(2, sTw.V), bw = Math.Max(1, sBw.V), ox = sOx.V;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            double k = D * 0.55, r = D * 0.45;
            ctx.BeginFigure(new Point(cx - tw, 0), true, true);
            ctx.BezierTo(new Point(cx - tw * .4, 0), new Point(cx + ox - bw, D * .15), new Point(cx + ox - bw, k), true, false);
            ctx.BezierTo(new Point(cx + ox - bw, k + r * .55), new Point(cx + ox - bw * .55, D), new Point(cx + ox, D), true, false);
            ctx.BezierTo(new Point(cx + ox + bw * .55, D), new Point(cx + ox + bw, k + r * .55), new Point(cx + ox + bw, k), true, false);
            ctx.BezierTo(new Point(cx + ox + bw, D * .15), new Point(cx + tw * .4, 0), new Point(cx + tw, 0), true, false);
        }
        g.Freeze();
        Liquid.Data = g;
        Liquid.Opacity = Math.Clamp(sLiq.V, 0, 1);

        double show = Math.Clamp(sShow.V, 0, 1);
        Body.Opacity = show;
        Body.Visibility = show > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        Body.IsHitTestVisible = mode != Mode.Liquid;
        double w = Math.Max(1, sW.V), h = Math.Max(1, sH.V);
        Body.Width = w; Body.Height = h;
        Body.CornerRadius = new CornerRadius(Math.Max(0, Math.Min(sR.V, Math.Min(w, h) / 2)));
        Canvas.SetLeft(Body, (Root.Width - w) / 2);
        Canvas.SetTop(Body, sTop.V);

        double pn = Math.Clamp(sPanel.V, 0, 1);
        CompactView.Opacity = Math.Clamp(1 - pn * 2, 0, 1);
        PanelView.Opacity = Math.Clamp(pn * 2 - 1, 0, 1);
        PanelView.Visibility = PanelView.Opacity > 0.01 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ 10x/second work
    void Slow(object s, EventArgs e)
    {
        tick++;
        var now = DateTime.Now;

        double L = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        if (Math.Abs(Left - L) > 1) Left = L;
        if (Top != 0) Top = 0;

        UpdateCompact(now);

        if (tick % 10 == 0)
        {
            CheckAlerts(now);
            if (dirty) { S.Save(); dirty = false; }
        }
        if (mode == Mode.Panel) UpdatePanel(now);

        if (CBars.Visibility == Visibility.Visible)
        {
            double t = tick * 0.35;
            Bar1.Height = 4 + 9 * Math.Abs(Math.Sin(t));
            Bar2.Height = 4 + 9 * Math.Abs(Math.Sin(t * 1.3 + 1));
            Bar3.Height = 4 + 9 * Math.Abs(Math.Sin(t * 0.8 + 2));
        }
    }

    string TimeString(DateTime n, bool sec)
    {
        bool s = sec || S.Seconds;
        string f = S.Clock24 ? (s ? "HH:mm:ss" : "HH:mm") : (s ? "h:mm:ss tt" : "h:mm tt");
        return n.ToString(f, CultureInfo.InvariantCulture);
    }

    double Measure(string t) => new FormattedText(t, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
        13, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip).Width;

    void AnimateText()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        CTextT.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        CText.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
    }

    // What the small pill shows: alert > lyrics / track (while music plays) > clock
    void UpdateCompact(DateTime now)
    {
        bool alert = now < alertUntil;
        bool rest = media.Playing && media.HasTrack && !alert;
        string txt;

        if (alert) txt = alertText;
        else if (rest)
        {
            string line = media.Line(media.Position);
            if (S.LyricsCompact && line != null) txt = line.Length > 0 ? line : "♪";
            else txt = media.Artist.Length > 0 ? media.Title + " — " + media.Artist : media.Title;
        }
        else txt = TimeString(now, false);

        CArt.Visibility = CBars.Visibility = rest ? Visibility.Visible : Visibility.Collapsed;

        if (txt != shownText)
        {
            shownText = txt;
            CText.Text = txt;
            if (rest || alert) AnimateText();
            pillW = Math.Clamp(Measure(txt) + (rest ? 100 : 44), 110, 460);
        }
    }

    // ------------------------------------------------------------------ panel tabs
    void Tab_Checked(object s, RoutedEventArgs e)
    {
        if (views == null) return;
        ShowTab(int.Parse((string)((RadioButton)s).Tag));
    }

    void ShowTab(int i)
    {
        tabIndex = i;
        for (int k = 0; k < views.Length; k++) views[k].Visibility = k == i ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanel(DateTime.Now);
        if (i == 4) UpdateSystem();
    }

    static string Fmt(TimeSpan t, bool cs) =>
        $"{(int)t.TotalMinutes:00}:{t.Seconds:00}" + (cs ? $".{t.Milliseconds / 10:00}" : "");

    static string Fmt2(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    void UpdatePanel(DateTime now)
    {
        switch (tabIndex)
        {
            case 0:
                BigTime.Text = TimeString(now, true);
                BigDate.Text = now.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture);
                var nx = S.Alerts.OrderBy(a => a.At).FirstOrDefault();
                NextAlarm.Text = nx == null ? "No alarms or reminders set" : "Next: " + nx.Display;
                break;
            case 2:
                SwText.Text = Fmt(sw.Elapsed, true);
                if (timerEnd != null)
                {
                    var left = timerEnd.Value - now;
                    TimerText.Text = Fmt(left < TimeSpan.Zero ? TimeSpan.Zero : left, false);
                }
                break;
            case 3: UpdateMusicPanel(); break;
            case 4: if (tick % 10 == 0) UpdateSystem(); break;
        }
    }

    // ------------------------------------------------------------------ alarms, reminders, timers
    void Ring(string t)
    {
        alertText = "⏰ " + t;
        alertUntil = DateTime.Now.AddSeconds(8);
        shownText = "";
        SystemSounds.Exclamation.Play();
    }

    void CheckAlerts(DateTime now)
    {
        foreach (var a in S.Alerts.Where(x => x.At <= now).ToList())
        {
            Ring(a.Label);
            if (a.Daily) { while (a.At <= now) a.At = a.At.AddDays(1); }
            else S.Alerts.Remove(a);
            dirty = true;
        }
        if (timerEnd != null && now >= timerEnd) { timerEnd = null; Ring("Timer finished"); TimerText.Text = "00:00"; }
    }

    void AddAlarm(object s, RoutedEventArgs e)
    {
        if (!DateTime.TryParse(AlTime.Text, out var t)) { AlTime.Text = "07:00"; return; }
        var at = DateTime.Today.Add(t.TimeOfDay);
        if (at <= DateTime.Now) at = at.AddDays(1);
        S.Alerts.Add(new AlertItem { Label = string.IsNullOrWhiteSpace(AlLabel.Text) ? "Alarm" : AlLabel.Text.Trim(), At = at, Daily = true });
        dirty = true;
    }

    void AddReminder(object s, RoutedEventArgs e)
    {
        if (!int.TryParse(RemMin.Text, out var m) || m <= 0) return;
        S.Alerts.Add(new AlertItem { Label = string.IsNullOrWhiteSpace(AlLabel.Text) ? "Reminder" : AlLabel.Text.Trim(), At = DateTime.Now.AddMinutes(m) });
        dirty = true;
    }

    void DelAlert(object s, RoutedEventArgs e)
    {
        if (((FrameworkElement)s).Tag is AlertItem a) { S.Alerts.Remove(a); dirty = true; }
    }

    void SwToggle(object s, RoutedEventArgs e)
    {
        if (sw.IsRunning) { sw.Stop(); SwBtn.Content = "Start"; } else { sw.Start(); SwBtn.Content = "Pause"; }
    }

    void SwReset(object s, RoutedEventArgs e) { sw.Reset(); SwBtn.Content = "Start"; SwText.Text = "00:00.00"; }

    void TimerStart(object s, RoutedEventArgs e)
    {
        if (double.TryParse(TimerMin.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > 0)
            timerEnd = DateTime.Now.AddMinutes(m);
    }

    void TimerStop(object s, RoutedEventArgs e) { timerEnd = null; TimerText.Text = "00:00"; }

    // ------------------------------------------------------------------ music
    void OnMediaChanged()
    {
        Brush soft = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255));
        if (media.Art != null)
        {
            var br = new ImageBrush(media.Art) { Stretch = Stretch.UniformToFill };
            CArt.Background = br; MArt.Background = br;
        }
        else
        {
            CArt.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            MArt.Background = soft;
        }
        shownText = "";
        UpdateCompact(DateTime.Now);
        if (mode == Mode.Panel && tabIndex == 3) UpdateMusicPanel();
    }

    void UpdateMusicPanel()
    {
        var pos = media.Position; var dur = media.Duration;
        MTitle.Text = media.HasTrack ? media.Title : "Nothing playing";
        MArtist.Text = media.Artist;
        MBar.Value = dur.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0, 1) : 0;
        MTime.Text = media.HasTrack ? Fmt2(pos) + " / " + Fmt2(dur) : "";
        PlayBtn.Content = media.Playing ? "\uE103" : "\uE102";

        string cur = media.Line(pos);
        if (cur == null) cur = media.LyricsLoading ? "Loading lyrics…" : (media.HasTrack ? "No synced lyrics found" : "");
        else if (cur.Length == 0) cur = "♪";
        LCur.Text = cur;
        LPrev.Text = media.Line(pos, -1) ?? "";
        LNext.Text = media.Line(pos, 1) ?? "";
    }

    void Prev(object s, RoutedEventArgs e) => media.Prev();
    void PlayPause(object s, RoutedEventArgs e) => media.PlayPause();
    void Next(object s, RoutedEventArgs e) => media.Next();
    void MBar_Down(object s, MouseButtonEventArgs e) => media.Seek(e.GetPosition(MBar).X / MBar.ActualWidth);

    // ------------------------------------------------------------------ system monitor
    static string Speed(double b) => b >= 1048576 ? $"{b / 1048576:0.0} MB/s" : $"{b / 1024:0} KB/s";

    void UpdateSystem()
    {
        sys.Update();
        CpuBar.Value = sys.Cpu; CpuTxt.Text = $"{sys.Cpu:0}%";
        RamBar.Value = sys.Ram; RamTxt.Text = $"{sys.RamUsed:0.0} / {sys.RamTotal:0.0} GB";
        GpuBar.Value = Math.Max(0, sys.GpuLoad);
        GpuTxt.Text = sys.GpuLoad < 0 ? "n/a" : $"{sys.GpuLoad:0}%" + (sys.GpuTemp > 0 ? $"  {sys.GpuTemp:0}°C" : "");
        BatBar.Value = Math.Max(0, sys.Battery);
        BatTxt.Text = sys.Battery < 0 ? "No battery" : $"{sys.Battery}%" + (sys.Charging ? "  charging" : "");
        NetTxt.Text = $"{sys.NetName}    ↓ {Speed(sys.Down)}    ↑ {Speed(sys.Up)}";
    }

    // ------------------------------------------------------------------ settings
    static SolidColorBrush Hex(string h) => (SolidColorBrush)new BrushConverter().ConvertFromString(h);

    Button MakeSwatch(string hex, bool accent)
    {
        var b = new Button
        {
            Width = 26, Height = 26, Padding = new Thickness(0), Margin = new Thickness(0, 0, 8, 6),
            Background = Hex(hex), BorderBrush = Hex("#66FFFFFF"), BorderThickness = new Thickness(1)
        };
        b.Click += (_, _) =>
        {
            if (accent) S.Accent = hex; else S.IslandColor = hex;
            Apply(); dirty = true;
        };
        return b;
    }

    void SettingChanged(object s, RoutedEventArgs e)
    {
        if (loading) return;
        S.Scale = SlScale.Value; S.Opacity = SlOpacity.Value; S.Radius = SlRadius.Value; S.TopGap = SlGap.Value;
        S.LyricsCompact = CkLyrics.IsChecked == true; S.Liquid = CkLiquid.IsChecked == true;
        S.Clock24 = Ck24.IsChecked == true; S.Seconds = CkSec.IsChecked == true; S.AutoCollapse = CkAuto.IsChecked == true;
        bool st = CkStart.IsChecked == true;
        if (st != S.StartWithWindows) { S.StartWithWindows = st; SetAutostart(st); }
        shownText = "";
        Apply();
        dirty = true;
    }

    void Apply()
    {
        RootScale.ScaleX = RootScale.ScaleY = S.Scale;
        Root.Opacity = S.Opacity;
        Application.Current.Resources["AccentBrush"] = Hex(S.Accent);
        var island = Hex(S.IslandColor);
        Liquid.Fill = island;
        Body.Background = island;
        forceDraw = true;
    }

    static void SetAutostart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (k == null) return;
            if (on) k.SetValue("DynamicIsland", "\"" + Environment.ProcessPath + "\"");
            else k.DeleteValue("DynamicIsland", false);
        }
        catch { }
    }
}
