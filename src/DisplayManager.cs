using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using System.Linq;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace SlideWall;

/// <summary>
/// Owns the player windows (one per monitor), keeps them showing the right slide, handles
/// pause/resume, the tray icon and the Ctrl+Alt+P hotkey, and repairs itself every few seconds.
/// Everything here runs on the UI thread; other threads call in through the public methods.
/// </summary>
public sealed class DisplayManager
{
    const int HotkeyId = 0x5157;

    readonly Store _store;
    readonly bool _testMode;
    readonly int _port;
    readonly LiveData _liveData;
    LiveRenderer? _live;
    readonly List<PlayerWindow> _windows = new();
    Dispatcher _ui = null!;
    DispatcherTimer _timer = null!;
    Forms.NotifyIcon? _tray;
    Forms.ToolStripMenuItem? _statusItem;
    HwndSource? _hotkeyWindow;
    int _ticks;
    volatile IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    bool _refreshQueued;

    public DateTime LastHeartbeatUtc { get; private set; } = DateTime.UtcNow;
    public IReadOnlyList<MonitorInfo> Monitors => _monitors;
    public LiveRenderer? Live => _live;
    /// <summary>Draws the slides of slideshows built on the control page.</summary>
    public MadeRenderer Made { get; }

    public DisplayManager(Store store, bool testMode, int port, LiveData liveData)
    {
        _liveData = liveData;
        _store = store;
        _testMode = testMode;
        _port = port;
        Made = new MadeRenderer(store, port, () => _live);
    }

    public void Start()
    {
        _ui = Dispatcher.CurrentDispatcher;
        _live = new LiveRenderer(_store, _liveData, _port);
        RebuildWindows();
        SetupTray();
        SetupHotkey();

        _store.Changed += QueueRefresh;
        SystemEvents.DisplaySettingsChanged += (_, _) => _ui.BeginInvoke(() =>
        {
            Log.Info("Display settings changed; re-detecting monitors");
            RebuildWindows();
        });
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume) _ui.BeginInvoke(RebuildWindows);
        };

        _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Log.Info($"Display manager started with {_monitors.Count} monitor(s){(_testMode ? " in test-window mode" : "")}");
    }

    // ---------- called from any thread ----------

    public void Pause(int? minutes, string by)
    {
        _store.Update(s =>
        {
            s.Paused = true;
            s.ResumeAtUtc = minutes is > 0 ? DateTime.UtcNow.AddMinutes(minutes.Value) : null;
        });
        Log.Change(minutes is > 0 ? $"Paused the screens for {minutes} min — {by}" : $"Paused the screens until resumed — {by}");
    }

    public void Resume(string by)
    {
        _store.Update(s => { s.Paused = false; s.ResumeAtUtc = null; });
        if (by == "pause time ended") Log.Info("Pause time ended; the screens are back on");
        else Log.Change($"Resumed the screens — {by}");
    }

    public void Identify() => _ui.BeginInvoke(() =>
    {
        var names = _store.Snapshot().MonitorNames;
        foreach (var w in _windows)
        {
            var name = names.TryGetValue(w.Monitor.Number, out var n) && !string.IsNullOrWhiteSpace(n)
                ? n : DefaultName(w.Monitor.Number, _windows.Count);
            w.Identify($"{w.Monitor.Number}\n{name}", TimeSpan.FromSeconds(8));
        }
        Refresh();
    });

    /// <summary>Plain name for a screen when nobody has renamed it: Left / Middle / Right.</summary>
    public static string DefaultName(int number, int count) => count switch
    {
        1 => "Screen",
        2 => number == 1 ? "Left screen" : "Right screen",
        3 => number switch { 1 => "Left screen", 2 => "Middle screen", _ => "Right screen" },
        _ => $"Screen {number}",
    };

    /// <summary>
    /// What a monitor's window is really drawing right now, as a JPEG (null if that monitor doesn't exist).
    /// Rendered by the app itself, so it works whatever else is on screen.
    /// </summary>
    public byte[]? Capture(int monitorNumber, int width = 960) => _ui.Invoke(() =>
    {
        var w = _windows.FirstOrDefault(x => x.Monitor.Number == monitorNumber);
        return w?.CaptureJpeg(width);
    }, DispatcherPriority.Normal, System.Threading.CancellationToken.None, TimeSpan.FromSeconds(5));

    /// <summary>What a screen is showing, for the live view in a browser tab (null if that screen doesn't exist).</summary>
    public object? Mirror(int monitorNumber) => _ui.Invoke(() =>
    {
        var w = _windows.FirstOrDefault(x => x.Monitor.Number == monitorNumber);
        if (w == null) return null;
        string? file = w.IsVisible ? w.CurrentPath : null;
        string? rel = file != null && File.Exists(file) ? Path.GetRelativePath(_store.DataDir, file) : null;
        object? peek = null;
        if (w.LastPeek is { } p && (DateTime.UtcNow - p.At).TotalSeconds < 4)
            peek = new { id = p.At.Ticks, ago = (DateTime.UtcNow - p.At).TotalMilliseconds, edge = p.Edge, along = p.Along, size = p.Size };
        return new
        {
            width = w.Monitor.Width,
            height = w.Monitor.Height,
            slide = rel == null ? null : rel.Replace('\\', '/') + "?v=" + File.GetLastWriteTimeUtc(file!).Ticks,
            fade = w.LastFadeMs,
            ticker = w.IsVisible ? w.TickerText : null,
            tickerColors = w.TickerColors,
            tickerBand = w.TickerBandShare,
            slideRoom = w.SlideRoom,
            tickerSecs = w.TickerCrossSeconds,
            peek,
        };
    }, DispatcherPriority.Normal, System.Threading.CancellationToken.None, TimeSpan.FromSeconds(5));

    void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        _ui.BeginInvoke(() => { _refreshQueued = false; Refresh(); });
    }

    // ---------- UI thread ----------

    void Tick()
    {
        LastHeartbeatUtc = DateTime.UtcNow;
        _ticks++;

        var state = _store.Snapshot();
        if (state.Paused && state.ResumeAtUtc is { } until && DateTime.UtcNow >= until)
        {
            Resume("pause time ended");
            return; // Resume triggers a refresh
        }

        // Every 10 s: notice plugged/unplugged/rearranged monitors even if Windows didn't say so.
        if (_ticks % 10 == 0)
        {
            var now = Native.GetMonitors();
            if (!now.SequenceEqual(_monitors))
            {
                Log.Info("Monitor layout changed; rebuilding windows");
                RebuildWindows();
                return;
            }
        }

        try
        {
            bool liveWanted = state.Assignments.Values.Any(v => v == LiveSettings.ScreenId)
                              || (state.Live.AlertTakeover && _liveData.HasTakeoverAlert);
            _live?.Tick(state, liveWanted, LiveCardsOnSlides(state));
        }
        catch (Exception ex) { Log.Error("Live info tick failed", ex); }
        try { Made.Tick(); } catch (Exception ex) { Log.Error("Slide renderer tick failed", ex); }

        Refresh(state);
        try { MaybePeek(state); } catch (Exception ex) { Log.Error("Peek failed", ex); }

        // Every 30 s: push windows back on top / into place in case something moved them.
        if (_ticks % 30 == 0)
            foreach (var w in _windows.Where(w => w.IsVisible)) w.Place();

        UpdateTray(state);
    }

    // ---------- the hidden peek ----------

    readonly Random _rnd = new();
    DateTime _nextPeekUtc = DateTime.MinValue;
    string _peekKey = "";
    BitmapSource? _peekPicture;
    string _peekPictureKey = "";

    void MaybePeek(AppState state)
    {
        var p = state.Peek;
        string key = $"{p.On}|{p.EveryMinutes}";
        if (key != _peekKey) { _peekKey = key; _nextPeekUtc = NextPeekTime(p); }
        if (!p.On || DateTime.UtcNow < _nextPeekUtc) return;
        _nextPeekUtc = NextPeekTime(p);
        PeekNow(state);
    }

    DateTime NextPeekTime(PeekSettings p) =>
        DateTime.UtcNow.AddMinutes(Math.Clamp(p.EveryMinutes, 1, 1440) * (0.6 + _rnd.NextDouble() * 0.8));

    /// <summary>Pop the picture onto a random screen that's showing something. False if there's nothing to show it on.</summary>
    public bool PeekNow() => _ui.Invoke(() => PeekNow(_store.Snapshot()));

    bool PeekNow(AppState state)
    {
        var p = state.Peek;
        if (state.IsPaused(DateTime.UtcNow) || (state.Live.AlertTakeover && _liveData.HasTakeoverAlert)) return false;
        var pic = PeekPicture(p);
        if (pic == null) return false;
        var screens = _windows.Where(w => w.IsVisible && w.CurrentPath != null && !w.Identifying && !w.Peeking).ToList();
        if (screens.Count == 0) return false;
        var edges = p.Edges.Where(e => PeekSettings.AllEdges.Contains(e)).ToList();
        if (edges.Count == 0) edges.Add("bottom");
        screens[_rnd.Next(screens.Count)].Peek(pic, edges[_rnd.Next(edges.Count)], _rnd.NextDouble(), Math.Clamp(p.SizePercent, 3, 40) / 100.0);
        return true;
    }

    BitmapSource? PeekPicture(PeekSettings p)
    {
        if (string.IsNullOrEmpty(p.Image)) return null;
        var path = Path.Combine(_store.DataDir, p.Image);
        if (!File.Exists(path)) return null;
        string key = path + File.GetLastWriteTimeUtc(path).Ticks;
        if (key == _peekPictureKey) return _peekPicture;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.EndInit();
            bmp.Freeze();
            _peekPicture = bmp;
        }
        catch (Exception ex) { Log.Error("Couldn't load the peek picture", ex); _peekPicture = null; }
        _peekPictureKey = key;
        return _peekPicture;
    }

    void Refresh() => Refresh(_store.Snapshot());

    void Refresh(AppState state)
    {
        var now = DateTime.UtcNow;
        bool paused = state.IsPaused(now);
        var live = state.Live;
        // A tornado (or similar) warning goes on every screen, not just the Live info ones.
        string? alertPath = live.AlertTakeover && _liveData.HasTakeoverAlert ? _live?.PathFor("alerts") : null;
        string? livePath = null;
        bool liveIsRadar = false;
        if (_live != null && state.Assignments.Values.Any(v => v == LiveSettings.ScreenId))
        {
            var (card, into, _) = _live.CardAt(state, now);
            livePath = _live.PathFor(card);
            var frames = _live.FramesFor(card);
            if (frames is { Count: > 1 })
            {
                // Radar loop: one frame a second, then a 2-second pause on the newest.
                livePath = frames[(int)Math.Min(into % (frames.Count + 2), frames.Count - 1)];
                liveIsRadar = true;
            }
        }
        string ticker = live.TickerOn ? live.TickerText.Trim() : "";
        var (tickBg, tickInk, tickAccent) = Themes.Ticker(live, now);

        foreach (var w in _windows)
        {
            try
            {
                state.Assignments.TryGetValue(w.Monitor.Number, out var deckId);
                bool isLive = deckId == LiveSettings.ScreenId;
                var deck = deckId == null || isLive ? null : state.Decks.FirstOrDefault(d => d.Id == deckId);
                bool hasSlides = deck is { Version: > 0, SlideCount: > 0 };
                w.SetTickerColors(tickBg, tickInk, tickAccent);
                w.SetTickerLook(live.TickerBandShare, live.TickerCrossSeconds);
                w.SetTickerFont(Fonts.Ticker(live.Font, _store.DataDir));
                w.SetTicker(ticker != "" && (live.TickerEverywhere || isLive) ? ticker : null);

                // A slide of a built slideshow can be a Live info card, shown live (its saved picture is only a stand-in).
                string? slideLive = null;
                bool slideIsRadar = false;
                if (hasSlides && deck!.LiveSlides is { Count: > 0 } map && map.TryGetValue(Playback.SlideIndex(deck, now) + 1, out var slideCard) && _live != null)
                {
                    slideLive = _live.PathFor(slideCard);
                    if (_live.FramesFor(slideCard) is { Count: > 1 } fr)
                    {
                        long into = new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeSeconds() % Math.Max(1, deck.Seconds);
                        slideLive = fr[(int)Math.Min(into % (fr.Count + 2), fr.Count - 1)];
                        slideIsRadar = true;
                    }
                }

                // What this screen should draw: a warning, a Live info card, or a slide.
                string? path = alertPath
                    ?? (isLive ? livePath ?? (w.CurrentPath != null && w.CurrentPath.StartsWith(Path.Combine(_store.DataDir, "live")) ? w.CurrentPath : null)
                    : slideLive ?? (hasSlides ? _store.SlidePath(deck!.Id, deck.Version, Playback.SlideIndex(deck, now) + 1) : null));

                w.SetSlideRoom(path != null && !path.StartsWith(Path.Combine(_store.DataDir, "live")));

                if (w.Identifying)
                {
                    if (path != null) w.ShowSlide(path);
                    w.SetVisible(true);
                    continue;
                }
                if (paused || path == null)
                {
                    w.SetVisible(false);
                    w.ClearSlide();
                    continue;
                }
                // Radar frames blend quickly so the rain looks like it's moving.
                bool quick = (liveIsRadar && path == livePath || slideIsRadar && path == slideLive) && alertPath == null && w.CurrentPath?.Contains($"{Path.DirectorySeparatorChar}radar-") == true;
                if (w.ShowSlide(path, quick ? 450 : 900)) w.SetVisible(true);
            }
            catch (Exception ex)
            {
                Log.Error($"Monitor {w.Monitor.Number}: refresh failed", ex);
            }
        }
    }

    /// <summary>Live info cards on the current and next slides of built slideshows on screen, so they're drawn fresh in time.</summary>
    List<string> LiveCardsOnSlides(AppState state)
    {
        var cards = new List<string>();
        if (state.IsPaused(DateTime.UtcNow)) return cards;
        var now = DateTime.UtcNow;
        foreach (var id in state.Assignments.Values.Distinct())
        {
            var deck = state.Decks.FirstOrDefault(d => d.Id == id);
            if (deck?.LiveSlides is not { Count: > 0 } map || deck.SlideCount == 0) continue;
            int i = Playback.SlideIndex(deck, now);
            foreach (int n in new[] { i + 1, (i + 1) % deck.SlideCount + 1 })
                if (map.TryGetValue(n, out var card) && !cards.Contains(card)) cards.Add(card);
        }
        return cards;
    }

    void RebuildWindows()
    {
        var monitors = Native.GetMonitors();
        // Reuse existing windows where possible; close extras, add new ones.
        while (_windows.Count > monitors.Count)
        {
            var w = _windows[^1];
            _windows.RemoveAt(_windows.Count - 1);
            try { w.Close(); } catch { }
        }
        for (int i = 0; i < monitors.Count; i++)
        {
            if (i < _windows.Count) _windows[i].MoveTo(monitors[i]);
            else _windows.Add(new PlayerWindow(monitors[i], _testMode, () => PauseFromRoom()));
        }
        _monitors = monitors;
        Refresh();
    }

    void PauseFromRoom()
    {
        int minutes = _store.Snapshot().DefaultPauseMinutes;
        Pause(minutes, "in the room (Ctrl+Alt+P)");
        _tray?.ShowBalloonTip(8000, "Displays paused",
            $"Slides will come back on their own in {Pretty(minutes)}. Press Ctrl+Alt+P again to bring them back sooner.",
            Forms.ToolTipIcon.Info);
    }

    void TogglePauseFromHotkey()
    {
        if (_store.Snapshot().IsPaused(DateTime.UtcNow)) Resume("in the room (Ctrl+Alt+P)");
        else PauseFromRoom();
    }

    static string Pretty(int minutes) =>
        minutes % 60 == 0 ? $"{minutes / 60} hour{(minutes == 60 ? "" : "s")}" : $"{minutes} minutes";

    // ---------- tray icon ----------

    void SetupTray()
    {
        _statusItem = new Forms.ToolStripMenuItem("SlideWall") { Enabled = false };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Pause the displays", null, (_, _) => PauseFromRoom());
        menu.Items.Add("Pause until I resume", null, (_, _) => Pause(null, "from the tray menu on this PC"));
        menu.Items.Add("Resume the displays", null, (_, _) => Resume("from the tray menu on this PC"));
        menu.Items.Add("Which screen is which?", null, (_, _) => Identify());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Open the control page", null, (_, _) =>
            Process.Start(new ProcessStartInfo($"http://localhost:{_port}/") { UseShellExecute = true }));

        _tray = new Forms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "SlideWall",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => TogglePauseFromHotkey();
        System.Windows.Application.Current.Exit += (_, _) => { if (_tray != null) _tray.Visible = false; };
    }

    void UpdateTray(AppState state)
    {
        if (_tray == null || _statusItem == null) return;
        string status = !state.IsPaused(DateTime.UtcNow) ? "Playing"
            : state.ResumeAtUtc is { } until ? $"Paused until {until.ToLocalTime():h:mm tt}" : "Paused";
        if (_statusItem.Text != "SlideWall: " + status)
        {
            _statusItem.Text = "SlideWall: " + status;
            _tray.Text = "SlideWall: " + status;
        }
    }

    static Drawing.Icon MakeIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var fill = new Drawing.SolidBrush(Drawing.Color.FromArgb(20, 110, 220));
            g.FillRectangle(fill, 1, 9, 9, 14);
            g.FillRectangle(fill, 11, 7, 10, 18);
            g.FillRectangle(fill, 22, 9, 9, 14);
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    // ---------- Ctrl+Alt+P ----------

    void SetupHotkey()
    {
        var p = new HwndSourceParameters("SlideWallHotkey") { ParentWindow = new IntPtr(-3) }; // message-only window
        _hotkeyWindow = new HwndSource(p);
        _hotkeyWindow.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                TogglePauseFromHotkey();
            }
            return IntPtr.Zero;
        });
        if (!Native.RegisterHotKey(_hotkeyWindow.Handle, HotkeyId,
                Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x50 /* P */))
            Log.Error("Could not register Ctrl+Alt+P (another program may be using it). Esc on the slides and the tray icon still work.");
    }
}
