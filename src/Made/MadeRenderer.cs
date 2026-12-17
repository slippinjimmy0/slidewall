using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace SlideWall;

/// <summary>
/// Draws the slides of built slideshows (made from templates on the control page) into pictures, in a hidden
/// browser window, the same way the Live info cards are drawn. The pictures go where a converted PowerPoint's
/// would, so the screens show them like any other slideshow.
/// </summary>
public sealed class MadeRenderer
{
    readonly Store _store;
    readonly int _port;
    readonly Func<LiveRenderer?> _live;
    readonly List<string> _queue = new();
    readonly Dictionary<string, int> _failures = new();
    Window? _window;
    WebView2? _web;
    bool _ready, _busy;
    DateTime _retryAtUtc;

    public MadeRenderer(Store store, int port, Func<LiveRenderer?> live)
    {
        _store = store;
        _port = port;
        _live = live;
    }

    /// <summary>Draw this slideshow again (after an edit). Safe from any thread.</summary>
    public void Enqueue(string deckId)
    {
        lock (_queue)
        {
            _failures.Remove(deckId);   // an edit gets fresh tries
            if (!_queue.Contains(deckId)) _queue.Add(deckId);
        }
    }

    /// <summary>Slideshows that were being drawn when SlideWall stopped.</summary>
    public void ResumePending()
    {
        foreach (var d in _store.Snapshot().Decks.Where(d => d.Made != null && (d.Status == "rendering" || d.Version == 0)))
            Enqueue(d.Id);
    }

    /// <summary>The Live info color theme, for slideshows that use it ("Same as Live info").</summary>
    public static object ThemeFor(AppState s)
    {
        var p = Themes.Get(s.Live, s.Live.Theme);
        return new { key = p.Key, light = p.Light, bg1 = p.Bg1, bg2 = p.Bg2, ink = p.Ink, muted = p.Muted, soft = p.Soft, accent = p.Accent };
    }

    string? _themeSeen;
    DateTime _daySeen = DateTime.Today;

    /// <summary>A "One day" slide whose day has passed (unless it's set to keep showing): left off the screens.</summary>
    static bool DayIsOver(JsonElement s) =>
        s.TryGetProperty("kind", out var k) && k.GetString() == "day"
        && !(s.TryGetProperty("after", out var a) && a.GetString() == "keep")
        && s.TryGetProperty("date", out var d) && DateTime.TryParseExact(d.GetString(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)
        && day < DateTime.Today;

    /// <summary>Called every second on the UI thread.</summary>
    public void Tick()
    {
        // The Live info theme changed: slideshows that use it are drawn again in the new colors.
        var snap = _store.Snapshot();
        string theme = JsonSerializer.Serialize(ThemeFor(snap));
        if (_themeSeen != null && theme != _themeSeen)
            foreach (var d in snap.Decks.Where(d => d.Made?.Look == "theme")) { Enqueue(d.Id); _store.Update(s => { var x = s.Decks.FirstOrDefault(y => y.Id == d.Id); if (x != null) x.Status = "rendering"; }); }
        _themeSeen = theme;
        // A new day: slideshows with One day slides are drawn again (finished days come off; newly announced game times go on).
        if (DateTime.Today != _daySeen)
        {
            _daySeen = DateTime.Today;
            foreach (var d in snap.Decks.Where(d => d.Made != null && d.Made.Slides.Any(s => s.TryGetProperty("kind", out var k) && k.GetString() == "day")))
                Enqueue(d.Id);
        }
        if (_busy || DateTime.UtcNow < _retryAtUtc) return;
        string? id;
        lock (_queue) id = _queue.FirstOrDefault();
        if (id == null) return;
        if (!_ready) { _ = StartAsync(); return; }
        lock (_queue) _queue.Remove(id);
        _ = RenderAsync(id);
    }

    async Task StartAsync()
    {
        _busy = true;
        try
        {
            var env = await LiveRenderer.SharedEnvironment(_store.DataDir);
            _web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.White };
            _window = new Window
            {
                Title = "SlideWall slide renderer",
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -32000, Top = -32000, Width = 1920, Height = 1080,
                Content = _web,
            };
            _window.Show();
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
            core.Navigate($"http://localhost:{_port}/made/?render=1");
            if (!await loaded.Task) throw new Exception("The slide page didn't load");
            _ready = true;
        }
        catch (Exception ex)
        {
            Log.Error("Built slideshows: couldn't start the slide renderer", ex);
            Close();
            _retryAtUtc = DateTime.UtcNow.AddMinutes(1);
        }
        finally { _busy = false; }
    }

    void Close()
    {
        try { _window?.Close(); } catch { }
        _window = null; _web = null; _ready = false;
    }

    async Task RenderAsync(string id)
    {
        _busy = true;
        var deck = _store.Snapshot().Decks.FirstOrDefault(d => d.Id == id);
        if (deck?.Made == null) { _busy = false; return; }
        int version = deck.NextVersion;
        string outDir = _store.SlidesDir(id, version);
        try
        {
            var core = _web!.CoreWebView2;
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);
            var slides = deck.Made.Slides.Where(s => !(s.TryGetProperty("hidden", out var h) && h.ValueKind == JsonValueKind.True) && !DayIsOver(s)).ToList();
            var liveSlides = new Dictionary<int, string>();
            var look = JsonSerializer.Serialize(new
            {
                look = deck.Made.Look, accent = deck.Made.Accent, font = deck.Made.Font, logo = deck.Made.Logo, deck = id,
                logoLight = _store.Snapshot().Live.LogoBrightness > .75,
                logoDark = _store.Snapshot().Live.LogoBrightness < .25,
                theme = ThemeFor(_store.Snapshot()),
            });
            int n = 0;
            foreach (var slide in slides)
            {
                n++;
                string path = Path.Combine(outDir, $"{n:D3}.png");
                string kind = slide.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
                if (kind == "live" && slide.TryGetProperty("card", out var c) && c.GetString() is { Length: > 0 } card)
                {
                    liveSlides[n] = card;
                    // The screens show the card live; this picture is for the thumbnails (and older versions).
                    if (_live()?.PathFor(card) is { } livePng && File.Exists(livePng)) { File.Copy(livePng, path, true); continue; }
                }
                await core.ExecuteScriptAsync($"window.renderSlide({slide.GetRawText()}, {look})");
                for (int i = 0; i < 100; i++)
                {
                    await Task.Delay(100);
                    if (await core.ExecuteScriptAsync("window.slideDone === true") == "true") break;
                }
                await Task.Delay(150);
                await using var fs = File.Create(path);
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
            }
            Converter.MakeThumbnails(outDir, n);

            bool stillExists = false;
            _store.Update(s =>
            {
                var d = s.Decks.FirstOrDefault(x => x.Id == id);
                if (d == null) return;
                stillExists = true;
                d.Version = version;
                d.SlideCount = n;
                d.LiveSlides = liveSlides.Count > 0 ? liveSlides : null;
                d.NextVersion = Math.Max(d.NextVersion, version + 1);
                d.UpdatedUtc = DateTime.UtcNow;
                d.Status = "ready";
                d.Error = null;
            });
            lock (_queue) _failures.Remove(id);
            if (!stillExists) { TryDelete(_store.DeckDir(id)); return; }
            // Remove older pictures once the screens have moved on to the new ones.
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                var now = _store.Snapshot().Decks.FirstOrDefault(d => d.Id == id);
                if (now == null) return;
                foreach (var sub in Directory.GetDirectories(_store.DeckDir(id), "v*"))
                    if (Path.GetFileName(sub) != "v" + now.Version && Path.GetFileName(sub) != "v" + now.NextVersion) TryDelete(sub);
            };
            t.Start();
        }
        catch (Exception ex)
        {
            Log.Error($"Built slideshows: couldn't draw \"{deck.Name}\"", ex);
            TryDelete(outDir);
            int tries;
            lock (_queue) tries = _failures[id] = _failures.GetValueOrDefault(id) + 1;
            _store.Update(s =>
            {
                var d = s.Decks.FirstOrDefault(x => x.Id == id);
                if (d == null) return;
                d.NextVersion = Math.Max(d.NextVersion, version + 1);
                d.Status = tries >= 3 ? "error" : "rendering";
                d.Error = tries >= 3 ? "The slides couldn't be drawn. Change anything to try again, or restart the display program." : null;
            });
            Close();
            if (tries < 3) lock (_queue) if (!_queue.Contains(id)) _queue.Add(id);
            _retryAtUtc = DateTime.UtcNow.AddSeconds(30);
        }
        finally { _busy = false; }
    }

    static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
