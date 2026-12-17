using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace SlideWall;

/// <summary>
/// Draws the Live info cards. The cards are web pages served by SlideWall itself (/live/); an invisible
/// built-in browser (Microsoft Edge WebView2, part of Windows 11) draws each one and saves a picture of it.
/// The screens then show those pictures exactly like PowerPoint slides, so fades, pause, the
/// "see what's on it" preview and the ticker all work the same way.
/// Runs on the UI thread.
/// </summary>
public sealed class LiveRenderer
{
    readonly Store _store;
    readonly LiveData _data;
    readonly int _port;
    readonly string _dir;
    readonly Dictionary<string, Rendered> _done = new();
    Window? _window;
    WebView2? _web;
    bool _ready, _busy, _failed;
    int _counter;
    DateTime _startedAtUtc;

    /// <summary>A drawn card. Radar has several frames (oldest first); Path is the newest.</summary>
    record Rendered(string Path, DateTime AtUtc, int DataVersion, string Day, List<string> Frames);

    /// <summary>How many radar pictures make up the loop (one every 10 minutes for the last hour).</summary>
    public const int RadarFrames = 7;

    /// <summary>Why Live info can't draw cards, if it can't (shown on the control page).</summary>
    public string? Problem { get; private set; }

    public LiveRenderer(Store store, LiveData data, int port)
    {
        _store = store;
        _data = data;
        _port = port;
        _dir = Path.Combine(store.DataDir, "live");
    }

    /// <summary>Which cards are shown right now, in order (cards with nothing to show are skipped).</summary>
    public List<string> ActiveCards(AppState s)
    {
        var live = s.Live;
        var today = DateTime.Today;
        var list = new List<string>();
        foreach (var key in live.OrderedCardKeys())
        {
            if (!live.IsOn(key)) continue;
            bool has = key switch
            {
                "weather" or "forecast" => _data.HasWeather,
                "radar" => live.Lat is > 24 and < 50 && live.Lon is > -126 and < -66   // NOAA radar covers the lower 48
                           && (!live.RadarOnlyWhenWeather || _data.RadarHasWeather),
                "history" => _data.HasHistory,
                "traffic" => _data.HasTraffic,
                "markets" => _data.HasMarkets,
                "stocks" => _data.HasStocks,
                "alerts" => _data.HasAlerts,
                "news" => _data.HasNews,
                "localnews" => _data.HasLocalNews,
                "scores" => _data.HasScores,
                "schedule" => _data.HasUpcoming,
                "countdowns" => live.Countdowns.Any(x => DateTime.TryParse(x.Date, out var d) && d.Date >= today),
                "celebrations" => live.Celebrations.Any(x => Soon(x, today)),
                _ => true,
            };
            if (has) list.Add(key);
        }
        if (list.Count == 0) list.Add("clock");
        // Game day: while one of your teams is playing, the score comes around every other card.
        if (list.Contains("scores") && _data.HasLiveGame && list.Count > 2)
        {
            var rest = list.Where(c => c != "scores").ToList();
            list = new List<string>();
            foreach (var c in rest) { list.Add(c); list.Add("scores"); }
        }
        return list;
    }

    static bool Soon(Celebration c, DateTime today)
    {
        for (int i = 0; i <= 7; i++)
        {
            var d = today.AddDays(i);
            if (d.Month == c.Month && (d.Day == c.Day || (c.Day > DateTime.DaysInMonth(d.Year, d.Month) && d.Day == DateTime.DaysInMonth(d.Year, d.Month))))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The card a Live info screen should show at this moment, how many seconds it has been up, and how long it stays.
    /// Worked out from the clock (each card's time in order, round and round), so every screen and the
    /// PowerPoints change together whenever the times line up.
    /// </summary>
    public (string Card, int Into, int Length) CardAt(AppState s, DateTime utcNow)
    {
        var cards = ActiveCards(s);
        var lengths = cards.Select(c => s.Live.SecondsFor(c)).ToList();
        long cycle = lengths.Sum();
        long t = new DateTimeOffset(utcNow, TimeSpan.Zero).ToUnixTimeSeconds() % cycle;
        for (int i = 0; i < cards.Count; i++)
        {
            if (t < lengths[i]) return (cards[i], (int)t, lengths[i]);
            t -= lengths[i];
        }
        return (cards[^1], 0, lengths[^1]);
    }

    public string CurrentCard(AppState s, DateTime utcNow) => CardAt(s, utcNow).Card;

    /// <summary>Picture of the card, or null if it hasn't been drawn yet.</summary>
    public string? PathFor(string card) => _done.TryGetValue(card, out var r) ? r.Path : null;

    /// <summary>The most recently drawn card picture (for the control page while the next one is still being drawn).</summary>
    public string? LatestPath()
    {
        try { return _done.Values.ToList().OrderByDescending(r => r.AtUtc).Select(r => r.Path).FirstOrDefault(File.Exists); }
        catch (InvalidOperationException) { return null; }   // a card finished drawing at that same moment
    }

    /// <summary>All the pictures of a card (several for the radar loop, one for the rest).</summary>
    public List<string>? FramesFor(string card) => _done.TryGetValue(card, out var r) ? r.Frames : null;

    /// <summary>Called every second by the display manager: draws whichever card is needed next.</summary>
    public void Tick(AppState s, bool wanted, IReadOnlyList<string>? extra = null)
    {
        if ((!wanted && extra is not { Count: > 0 }) || _busy || _failed) return;
        if (_web == null) { _ = StartAsync(); return; }
        if (!_ready) return;

        var now = DateTime.UtcNow;
        var needed = new List<string>();
        if (s.Live.AlertTakeover && _data.HasTakeoverAlert) needed.Add("alerts");
        if (s.Assignments.Values.Any(v => v == LiveSettings.ScreenId))
        {
            var (card0, into, length) = CardAt(s, now);
            needed.Add(card0);
            var next = now.AddSeconds(length - into);            // the next card, drawn ahead of time
            needed.Add(CurrentCard(s, next));
            needed.Add(CurrentCard(s, next.AddSeconds(CardAt(s, next).Length)));   // and the one after (radar takes a while)
        }
        if (extra != null) needed.AddRange(extra);   // Live info cards on slides of built slideshows
        var card = needed.FirstOrDefault(Stale);
        if (card != null) _ = RenderAsync(card);
    }

    bool Stale(string card)
    {
        if (!_done.TryGetValue(card, out var r) || !File.Exists(r.Path)) return true;
        var age = DateTime.UtcNow - r.AtUtc;
        if (card == "clock") return age > TimeSpan.FromSeconds(20);             // the time on it must be right
        if (r.Day != DateTime.Today.ToString("yyyyMMdd")) return true;
        // New radar pictures come every few minutes; redraw the loop every 10 (sooner if settings changed).
        if (card == "radar") return age > TimeSpan.FromMinutes(10) || (r.DataVersion != _data.Version && age > TimeSpan.FromMinutes(2));
        // Traffic: only when its own data or the settings change (each drawing loads about 40 map pictures from TomTom).
        if (card == "traffic") return r.DataVersion != _data.TrafficVersion || age > TimeSpan.FromMinutes(60);
        return r.DataVersion != _data.Version || age > TimeSpan.FromMinutes(5);  // "updated 5 min ago" text
    }

    static Task<CoreWebView2Environment>? _env;
    /// <summary>One browser setup for the Live info cards and the built slideshows (they share the browser process).</summary>
    internal static Task<CoreWebView2Environment> SharedEnvironment(string dataDir)
    {
        // A failed start is tried again next time.
        if (_env == null || _env.IsFaulted || _env.IsCanceled)
            _env = CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDir, "webview2"),
                new CoreWebView2EnvironmentOptions("--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --autoplay-policy=no-user-gesture-required"));
        return _env;
    }

    async Task StartAsync()
    {
        _busy = true;
        try
        {
            Directory.CreateDirectory(_dir);
            foreach (var f in Directory.GetFiles(_dir, "*.png")) try { File.Delete(f); } catch { }
            try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch
            {
                Problem = "Live info needs Microsoft Edge WebView2, which isn't on this PC. Install the \"Evergreen\" runtime from Microsoft's WebView2 page.";
                Log.Error(Problem);
                _failed = true;
                return;
            }

            // Keep rendering even though this window is off screen (browsers normally pause hidden pages).
            var env = await SharedEnvironment(_store.DataDir);
            _web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Black };
            _window = new Window
            {
                Title = "SlideWall live info renderer",
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -30000, Top = -30000, Width = 1920, Height = 1080,
                Content = _web,
            };
            _window.Show();
            // Size the page to 1920x1080 real pixels whatever the Windows scaling setting is.
            var dpi = VisualTreeHelper.GetDpi(_window);
            _window.Width = 1920 / dpi.DpiScaleX;
            _window.Height = 1080 / dpi.DpiScaleY;

            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            var loaded = new TaskCompletionSource<bool>();
            core.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
            core.Navigate($"http://localhost:{_port}/live/?render=1");
            if (!await loaded.Task) throw new Exception("The Live info page didn't load");
            _ready = true;
            _startedAtUtc = DateTime.UtcNow;
            Problem = null;
            Log.Info($"Live info renderer started (WebView2 {CoreWebView2Environment.GetAvailableBrowserVersionString()})");
        }
        catch (Exception ex)
        {
            Log.Error("Live info: couldn't start the card renderer", ex);
            Problem = "Live info couldn't start: " + ex.Message;
            try { _window?.Close(); } catch { }
            _window = null; _web = null;
            // Try again in a minute.
            var retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            retry.Tick += (_, _) => { retry.Stop(); _failed = false; };
            retry.Start();
            _failed = true;
        }
        finally { _busy = false; }
    }

    async Task RenderAsync(string card)
    {
        _busy = true;
        try
        {
            var core = _web!.CoreWebView2;
            int version = card == "traffic" ? _data.TrafficVersion : _data.Version;
            int n = ++_counter;
            int frames = card == "radar" ? RadarFrames : 1;
            var paths = new List<string>();
            for (int f = 0; f < frames; f++)
            {
                await core.ExecuteScriptAsync($"window.showCard({System.Text.Json.JsonSerializer.Serialize(card)}, {f}, {frames})");
                // The page sets window.cardDone once the data is in and every logo/map has loaded (or failed).
                for (int i = 0; i < 100; i++)
                {
                    await Task.Delay(100);
                    if (await core.ExecuteScriptAsync("window.cardDone === true") == "true") break;
                }
                await Task.Delay(150);   // let the frame reach the screen buffer

                string path = Path.Combine(_dir, frames == 1 ? $"{card}-{n}.png" : $"{card}-{n}-{f}.png");
                await using (var fs = File.Create(path))
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                paths.Add(path);
            }
            var old = _done.TryGetValue(card, out var prev) ? prev.Frames : null;
            _done[card] = new Rendered(paths[^1], DateTime.UtcNow, version, DateTime.Today.ToString("yyyyMMdd"), paths);
            if (card == "traffic") _data.CountTrafficDraw(_store.Snapshot().Live);
            if (old != null)
            {
                // Delete the old pictures a little later, once the screens have moved on to the new ones.
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                t.Tick += (_, _) => { t.Stop(); foreach (var o in old) try { File.Delete(o); } catch { } };
                t.Start();
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Live info: couldn't draw the {card} card", ex);
            // A broken renderer gets rebuilt on the next tick.
            try { _window?.Close(); } catch { }
            _window = null; _web = null; _ready = false;
        }
        finally { _busy = false; }
    }

    /// <summary>A picture of any card on demand, for the control page's preview.</summary>
    public string? Peek(string card) => PathFor(card);
}
