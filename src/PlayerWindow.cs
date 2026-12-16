using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SlideWall;

/// <summary>A borderless full-screen window that shows slides on one monitor.</summary>
public sealed class PlayerWindow : Window
{
    readonly bool _testMode;
    readonly Action _pauseRequested;
    readonly Image _imgA = NewImage(), _imgB = NewImage();
    readonly Border _identifyBox;
    readonly TextBlock _identifyText;
    readonly Border _hintBar;
    readonly DispatcherTimer _hintTimer;
    readonly Border _tickerBand;
    readonly Canvas _tickerCanvas;
    readonly TextBlock _tickerText;
    readonly TranslateTransform _tickerMove = new();
    string? _ticker;
    bool _aOnTop;
    Point? _lastMouse;
    DateTime _identifyUntilUtc;

    public MonitorInfo Monitor { get; private set; }
    public string? CurrentPath { get; private set; }
    /// <summary>How long the latest slide change faded (for the live view in a browser tab).</summary>
    public int LastFadeMs { get; private set; }
    public string? TickerText => _ticker;
    public string[] TickerColors { get; private set; } = { "#0c1628", "#ffffff", "#f59e0b" };
    /// <summary>The latest peek: when it started (UTC), edge, position along it, size as a fraction of the height.</summary>
    public (DateTime At, string Edge, double Along, double Size)? LastPeek { get; private set; }
    public bool Identifying => DateTime.UtcNow < _identifyUntilUtc;

    public PlayerWindow(MonitorInfo monitor, bool testMode, Action pauseRequested)
    {
        Monitor = monitor;
        _testMode = testMode;
        _pauseRequested = pauseRequested;

        Title = $"SlideWall – Monitor {monitor.Number}";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = !testMode;
        Background = Brushes.Black;
        Cursor = Cursors.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000; Top = -32000; Width = 10; Height = 10; // real placement happens via SetWindowPos

        _identifyText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 160,
            FontWeight = FontWeights.Bold,
            TextAlignment = TextAlignment.Center,
        };
        _identifyBox = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 20, 90, 200)),
            CornerRadius = new CornerRadius(24),
            Padding = new Thickness(60, 30, 60, 30),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Viewbox { Child = _identifyText, MaxHeight = 400 },
            Visibility = Visibility.Collapsed,
        };

        var pauseButton = new Button
        {
            Content = "Pause the displays",
            FontSize = 22,
            Padding = new Thickness(24, 10, 24, 10),
            Margin = new Thickness(20, 0, 0, 0),
            Cursor = Cursors.Hand,
        };
        pauseButton.Click += (_, _) => _pauseRequested();
        _hintBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 30, 30, 30)),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(24, 14, 14, 14),
            Margin = new Thickness(0, 0, 0, 40),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Need the screens for a meeting?  Press Ctrl+Alt+P, or",
                        Foreground = Brushes.White, FontSize = 22, VerticalAlignment = VerticalAlignment.Center,
                    },
                    pauseButton,
                },
            },
        };

        // Announcement ticker along the bottom (optional, set on the control page).
        _tickerText = new TextBlock
        {
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI"),
            RenderTransform = _tickerMove,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _tickerCanvas = new Canvas { ClipToBounds = true, Children = { _tickerText } };
        _tickerBand = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(235, 12, 22, 40)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11)),
            BorderThickness = new Thickness(0, 4, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = _tickerCanvas,
            Visibility = Visibility.Collapsed,
        };

        // The two slide images swap between z-index 0 and 1 while cross-fading; overlays sit above both.
        Panel.SetZIndex(_tickerBand, 5);
        Panel.SetZIndex(_identifyBox, 10);
        Panel.SetZIndex(_hintBar, 11);
        _peekImage = new Image { Stretch = Stretch.Uniform, RenderTransformOrigin = new Point(0.5, 0.5), Visibility = Visibility.Collapsed };
        _peekLayer = new Canvas { ClipToBounds = true, IsHitTestVisible = false, Children = { _peekImage } };
        Panel.SetZIndex(_peekLayer, 4);   // under the scrolling message, so from the bottom he peeks over it
        Content = new Grid { Children = { _imgA, _imgB, _tickerBand, _peekLayer, _identifyBox, _hintBar } };
        SizeChanged += (_, _) => RestartTicker();

        _hintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _hintTimer.Tick += (_, _) => HideHint();

        KeyDown += (_, e) => { if (e.Key == Key.Escape) _pauseRequested(); };
        MouseMove += OnMouseMove;
        MouseDown += (_, _) => ShowHint(); // clicking a slide brings up the Pause button
        SourceInitialized += (_, _) => Place();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Place, DispatcherPriority.Background);
    }

    static Image NewImage()
    {
        var img = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    public void MoveTo(MonitorInfo monitor)
    {
        Monitor = monitor;
        Title = $"SlideWall – Monitor {monitor.Number}";
        if (IsVisible) Place();
    }

    /// <summary>Snap the window over its monitor (and above everything else).</summary>
    public void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int x = Monitor.X, y = Monitor.Y, w = Monitor.Width, h = Monitor.Height;
        if (_testMode)
        {
            // Small tiles in the corner of the screen so testing doesn't take over the desk.
            w = 480; h = 270;
            x = 40 + (Monitor.Number - 1) * (w + 20);
            y = 40;
        }
        Native.SetWindowPos(hwnd, _testMode ? Native.HWND_TOP : Native.HWND_TOPMOST, x, y, w, h,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    public void SetVisible(bool visible)
    {
        if (visible && !IsVisible) { Show(); Place(); }
        else if (!visible && IsVisible) { HideHint(); Hide(); }
    }

    /// <summary>Show a slide image, cross-fading from the previous one. Returns false if it couldn't be loaded.</summary>
    public bool ShowSlide(string path, int fadeMs = 900)
    {
        if (path == CurrentPath) return true;
        BitmapImage bmp;
        try
        {
            bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            if (!_testMode) bmp.DecodePixelWidth = Math.Max(640, Monitor.Width);
            bmp.EndInit();
            bmp.Freeze();
        }
        catch (Exception ex)
        {
            Log.Error($"Monitor {Monitor.Number}: could not load {path}", ex);
            return false;
        }

        var incoming = _aOnTop ? _imgB : _imgA;
        var outgoing = _aOnTop ? _imgA : _imgB;
        bool fade = IsVisible && CurrentPath != null;
        CurrentPath = path;
        LastFadeMs = fade ? fadeMs : 0;
        _aOnTop = !_aOnTop;

        incoming.Source = bmp;
        Panel.SetZIndex(incoming, 1);
        Panel.SetZIndex(outgoing, 0);
        if (!fade)
        {
            incoming.BeginAnimation(OpacityProperty, null);
            incoming.Opacity = 1;
            outgoing.Source = null;
            return true;
        }
        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(fadeMs)) { FillBehavior = FillBehavior.HoldEnd };
        anim.Completed += (_, _) => { if (incoming.Source == bmp) outgoing.Source = null; };
        incoming.BeginAnimation(OpacityProperty, anim);
        return true;
    }

    public void ClearSlide()
    {
        CurrentPath = null;
        LastFadeMs = 0;
        _imgA.Source = null;
        _imgB.Source = null;
    }

    /// <summary>Scrolling message along the bottom of the screen (null = none).</summary>
    readonly Canvas _peekLayer;
    readonly Image _peekImage;

    /// <summary>True while a peek is on this screen.</summary>
    public bool Peeking { get; private set; }

    /// <summary>
    /// Pops the picture in from one edge, holds it for a moment with a little wiggle, and ducks it back out.
    /// edge: bottom/top/left/right; along: 0-1 position along that edge; sizeFraction: picture height / screen height.
    /// </summary>
    public void Peek(BitmapSource picture, string edge, double along, double sizeFraction)
    {
        if (Peeking || !IsVisible || ActualHeight <= 0) return;
        double sw = ActualWidth, sh = ActualHeight;
        double h = Math.Max(24, sh * sizeFraction), w = h * picture.PixelWidth / Math.Max(1, picture.PixelHeight);
        _peekImage.Source = picture;
        _peekImage.Width = w;
        _peekImage.Height = h;

        // Head first: upright from the bottom, upside down from the top, sideways from the sides.
        double angle = edge switch { "top" => 180, "left" => 90, "right" => -90, _ => 0 };
        double depth = h * 0.8;             // how far he comes out (most of the way)
        double cx, cy, dx = 0, dy = 0;       // centre while hidden, and the direction he moves in
        double margin = 0.12;
        along = margin + along * (1 - 2 * margin);
        switch (edge)
        {
            case "top": cx = sw * along; cy = -h / 2; dy = depth; break;
            case "left": cx = -h / 2; cy = sh * along; dx = depth; break;
            case "right": cx = sw + h / 2; cy = sh * along; dx = -depth; break;
            default:
                // With the scrolling message showing, rise from behind it and peek over the top.
                double band = _tickerBand.Visibility == Visibility.Visible ? _tickerBand.ActualHeight : 0;
                cx = sw * along; cy = sh + h / 2; dy = -(depth + band); break;
        }
        Canvas.SetLeft(_peekImage, cx - w / 2);
        Canvas.SetTop(_peekImage, cy - h / 2);
        var wiggle = new RotateTransform(0);
        var move = new TranslateTransform();
        _peekImage.RenderTransform = new TransformGroup { Children = { new RotateTransform(angle), wiggle, move } };
        _peekImage.Visibility = Visibility.Visible;
        Peeking = true;
        LastPeek = (DateTime.UtcNow, edge, along, sizeFraction);

        // Out (0.7 s, with a little overshoot), hold about 2.6 s with a small wobble, back in (0.6 s).
        var outAt = TimeSpan.Zero; var holdAt = TimeSpan.FromSeconds(0.7); var backAt = TimeSpan.FromSeconds(3.3); var end = TimeSpan.FromSeconds(3.9);
        AnimationTimeline Slide(double to)
        {
            var a = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.HoldEnd };
            a.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(outAt)));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(holdAt), new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 }));
            a.KeyFrames.Add(new LinearDoubleKeyFrame(to, KeyTime.FromTimeSpan(backAt)));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(end), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
            return a;
        }
        var wob = new DoubleAnimationUsingKeyFrames();
        wob.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.0))));
        foreach (var (t, v) in new[] { (1.25, 6.0), (1.55, -5.0), (1.85, 4.0), (2.15, -3.0), (2.45, 0.0) })
            wob.KeyFrames.Add(new EasingDoubleKeyFrame(v, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(t)), new SineEase()));
        var main = Slide(dx != 0 ? dx : dy);
        main.Completed += (_, _) =>
        {
            _peekImage.Visibility = Visibility.Collapsed;
            _peekImage.Source = null;
            Peeking = false;
        };
        wiggle.BeginAnimation(RotateTransform.AngleProperty, wob);
        move.BeginAnimation(dx != 0 ? TranslateTransform.XProperty : TranslateTransform.YProperty, main);
    }

    /// <summary>Colors the ticker to match the Live info theme (background, text and top-line accent as #rrggbb).</summary>
    public void SetTickerColors(string background, string text, string accent)
    {
        string key = background + text + accent;
        if (key == _tickerColors) return;
        _tickerColors = key;
        TickerColors = new[] { background, text, accent };
        try
        {
            var bg = (Color)ColorConverter.ConvertFromString(background);
            _tickerBand.Background = new SolidColorBrush(Color.FromArgb(240, bg.R, bg.G, bg.B));
            _tickerText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(text));
            _tickerBand.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accent));
        }
        catch { }
    }
    string? _tickerColors;

    /// <summary>True when a PowerPoint slide is showing: it's shrunk to sit above the scrolling message instead of under it.
    /// (Live info cards leave that space empty themselves.)</summary>
    public bool SlideRoom { get; private set; }
    public void SetSlideRoom(bool room)
    {
        if (room == SlideRoom) return;
        SlideRoom = room;
        ApplySlideRoom();
    }
    void ApplySlideRoom()
    {
        double bottom = SlideRoom && _tickerBand.Visibility == Visibility.Visible ? _tickerBand.Height : 0;
        if (double.IsNaN(bottom)) bottom = 0;
        _imgA.Margin = _imgB.Margin = new Thickness(0, 0, 0, bottom);
    }

    public double TickerBandShare { get; private set; } = .075;
    public double TickerCrossSeconds { get; private set; } = 11;

    /// <summary>Scrolling message size (share of the screen height) and speed (seconds to cross the screen).</summary>
    public void SetTickerLook(double bandShare, double crossSeconds)
    {
        if (bandShare == TickerBandShare && crossSeconds == TickerCrossSeconds) return;
        TickerBandShare = bandShare; TickerCrossSeconds = crossSeconds;
        RestartTicker();
    }

    public void SetTickerFont(FontFamily font)
    {
        if (_tickerText.FontFamily == font) return;
        _tickerText.FontFamily = font;
        // Built-in ticker fonts are already semi-bold; Segoe UI needs it asked for.
        _tickerText.FontWeight = font.Source == "Segoe UI" ? FontWeights.SemiBold : FontWeights.Normal;
        RestartTicker();
    }

    public void SetTicker(string? text)
    {
        if (text == _ticker) return;
        _ticker = text;
        RestartTicker();
    }

    void RestartTicker()
    {
        _tickerMove.BeginAnimation(TranslateTransform.XProperty, null);
        if (string.IsNullOrEmpty(_ticker) || ActualHeight <= 0)
        {
            _tickerBand.Visibility = Visibility.Collapsed;
            ApplySlideRoom();
            return;
        }
        double band = Math.Round(ActualHeight * TickerBandShare);
        _tickerBand.Height = band;
        _tickerBand.Visibility = Visibility.Visible;
        ApplySlideRoom();
        _tickerText.FontSize = band * 0.5;
        _tickerText.Text = _ticker;
        _tickerText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double textW = _tickerText.DesiredSize.Width, width = ActualWidth;
        Canvas.SetTop(_tickerText, (band - 4 - _tickerText.DesiredSize.Height) / 2);
        double pxPerSecond = Math.Max(60, width / TickerCrossSeconds);   // crosses the screen in 8, 11 or 15 seconds
        var anim = new DoubleAnimation(width, -textW, TimeSpan.FromSeconds((width + textW) / pxPerSecond))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        _tickerMove.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    /// <summary>Show a big monitor number so people can tell which screen is which.</summary>
    public void Identify(string label, TimeSpan duration)
    {
        _identifyText.Text = label;
        _identifyBox.Visibility = Visibility.Visible;
        _identifyUntilUtc = DateTime.UtcNow + duration;
        var t = new DispatcherTimer { Interval = duration };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!Identifying) _identifyBox.Visibility = Visibility.Collapsed;
        };
        t.Start();
    }

    /// <summary>Render the window's current contents to a JPEG of the given width (black if hidden).</summary>
    public byte[] CaptureJpeg(int width)
    {
        var root = Content as FrameworkElement;
        bool drawn = IsVisible && root != null && root.ActualWidth > 0 && root.ActualHeight > 0;
        double w = drawn ? root!.ActualWidth : Monitor.Width, h = drawn ? root!.ActualHeight : Monitor.Height;
        int outW = width, outH = Math.Max(1, (int)Math.Round(width * h / w));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, outW, outH));
            if (drawn)
            {
                var brush = new VisualBrush(root) { Stretch = Stretch.Fill };
                dc.DrawRectangle(brush, null, new Rect(0, 0, outW, outH));
            }
        }
        var rtb = new RenderTargetBitmap(outW, outH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var enc = new JpegBitmapEncoder { QualityLevel = 80 };
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new System.IO.MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    void OnMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_lastMouse is { } last && (Math.Abs(p.X - last.X) > 8 || Math.Abs(p.Y - last.Y) > 8))
            ShowHint();
        _lastMouse = p;
    }

    void ShowHint()
    {
        _hintBar.Visibility = Visibility.Visible;
        Cursor = Cursors.Arrow;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    void HideHint()
    {
        _hintTimer.Stop();
        _hintBar.Visibility = Visibility.Collapsed;
        Cursor = Cursors.None;
        _lastMouse = null;
    }
}
