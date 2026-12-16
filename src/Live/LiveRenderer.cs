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

    record Rendered(string Path, DateTime AtUtc, int DataVersion, string Day);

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
        foreach (var c in LiveCards.All)
        {
            if (!live.IsOn(c.Key)) continue;
            bool has = c.Key switch
            {
                "weather" or "forecast" => _data.HasWeather,
                "alerts" => _data.HasAlerts,
                "news" => _data.HasNews,
                "localnews" => _data.HasLocalNews,
                "scores" => _data.HasScores,
                "schedule" => _data.HasUpcoming,
                "countdowns" => live.Countdowns.Any(x => DateTime.TryParse(x.Date, out var d) && d.Date >= today),
                "celebrations" => live.Celebrations.Any(x => Soon(x, today)),
                _ => true,
            };
            if (has) list.Add(c.Key);
        }
        if (list.Count == 0) list.Add("clock");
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

    /// <summary>The card a Live info screen should show at this moment. Screens showing Live info change cards together.</summary>
    public string CurrentCard(AppState s, DateTime utcNow, int offset = 0)
    {
        var cards = ActiveCards(s);
        long seconds = Math.Clamp(s.Live.SecondsPerCard, 5, 300);
        long tick = new DateTimeOffset(utcNow, TimeSpan.Zero).ToUnixTimeSeconds() / seconds + offset;
        return cards[(int)(tick % cards.Count)];
    }

    /// <summary>Picture of the card, or null if it hasn't been drawn yet.</summary>
    public string? PathFor(string card) => _done.TryGetValue(card, out var r) ? r.Path : null;

    /// <summary>Called every second by the display manager: draws whichever card is needed next.</summary>
    public void Tick(AppState s, bool wanted)
    {
        if (!wanted || _busy || _failed) return;
        if (_web == null) { _ = StartAsync(); return; }
        if (!_ready) return;

        var now = DateTime.UtcNow;
        var needed = new List<string>();
        if (s.Live.AlertTakeover && _data.HasTakeoverAlert) needed.Add("alerts");
        if (s.Assignments.Values.Any(v => v == LiveSettings.ScreenId))
        {
            needed.Add(CurrentCard(s, now));
            needed.Add(CurrentCard(s, now.AddSeconds(4)));   // the next card, drawn a few seconds early
        }
        var card = needed.FirstOrDefault(Stale);
        if (card != null) _ = RenderAsync(card);
    }

    bool Stale(string card)
    {
        if (!_done.TryGetValue(card, out var r) || !File.Exists(r.Path)) return true;
        var age = DateTime.UtcNow - r.AtUtc;
        if (card == "clock") return age > TimeSpan.FromSeconds(20);             // the time on it must be right
        if (r.Day != DateTime.Today.ToString("yyyyMMdd")) return true;
        return r.DataVersion != _data.Version || age > TimeSpan.FromMinutes(5);  // "updated 5 min ago" text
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
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_store.DataDir, "webview2"),
                new CoreWebView2EnvironmentOptions("--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --autoplay-policy=no-user-gesture-required"));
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
            int version = _data.Version;
            await core.ExecuteScriptAsync($"window.showCard({System.Text.Json.JsonSerializer.Serialize(card)})");
            // The page sets window.cardDone once the data is in and every logo has loaded (or failed).
            for (int i = 0; i < 80; i++)
            {
                await Task.Delay(100);
                if (await core.ExecuteScriptAsync("window.cardDone === true") == "true") break;
            }
            await Task.Delay(150);   // let the frame reach the screen buffer

            string path = Path.Combine(_dir, $"{card}-{++_counter}.png");
            await using (var fs = File.Create(path))
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
            var old = _done.TryGetValue(card, out var prev) ? prev.Path : null;
            _done[card] = new Rendered(path, DateTime.UtcNow, version, DateTime.Today.ToString("yyyyMMdd"));
            if (old != null)
            {
                // Delete the old picture a little later, once the screens have moved on to the new one.
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                t.Tick += (_, _) => { t.Stop(); try { File.Delete(old); } catch { } };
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
