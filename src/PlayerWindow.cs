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
        Content = new Grid { Children = { _imgA, _imgB, _tickerBand, _identifyBox, _hintBar } };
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
        _imgA.Source = null;
        _imgB.Source = null;
    }

    /// <summary>Scrolling message along the bottom of the screen (null = none).</summary>
    /// <summary>Colors the ticker to match the Live info theme (background, text and top-line accent as #rrggbb).</summary>
    public void SetTickerColors(string background, string text, string accent)
    {
        string key = background + text + accent;
        if (key == _tickerColors) return;
        _tickerColors = key;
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
            return;
        }
        double band = Math.Round(ActualHeight * 0.075);
        _tickerBand.Height = band;
        _tickerBand.Visibility = Visibility.Visible;
        _tickerText.FontSize = band * 0.5;
        _tickerText.Text = _ticker;
        _tickerText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double textW = _tickerText.DesiredSize.Width, width = ActualWidth;
        Canvas.SetTop(_tickerText, (band - 4 - _tickerText.DesiredSize.Height) / 2);
        double pxPerSecond = Math.Max(60, width / 11);   // crosses the screen in about 11 seconds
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
