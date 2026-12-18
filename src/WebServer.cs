using System.IO.Compression;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SlideWall;

/// <summary>The little control website used from another computer on the network.</summary>
public static class WebServer
{
    const string CookieName = "slidewall_auth";
    const long MaxUpload = 1_000_000_000;
    static readonly string[] AllowedExtensions = { ".pptx", ".ppt", ".pptm", ".ppsx", ".pps", ".ppsm", ".potx" };
    static readonly DateTime StartedUtc = DateTime.UtcNow;
    const int MaxWrongPasswords = 10;
    static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(5);
    static readonly object LoginGate = new();
    static readonly Dictionary<string, (int Count, DateTime LockedUntilUtc)> WrongPasswords = new();

    public static void Start(Store store, DisplayManager displays, Converter converter, Updater updater, LiveData liveData, int port, Action restart)
    {
        Task.Run(async () =>
        {
            while (true)
            {
                try { await Run(store, displays, converter, updater, liveData, port, restart); }
                catch (Exception ex) { Log.Error($"Web server on port {port} stopped", ex); }
                await Task.Delay(TimeSpan.FromSeconds(30));
                Log.Info("Restarting web server");
            }
        });
    }

    static async Task Run(Store store, DisplayManager displays, Converter converter, Updater updater, LiveData liveData, int port, Action restart)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new LogBridge());
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(port);
            k.Limits.MaxRequestBodySize = MaxUpload;
        });
        builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = MaxUpload);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        var app = builder.Build();

        string html = Resource("index.html"), liveHtml = Resource("live.html"), peekHtml = Resource("peek.html");

        // Everything under /api needs a login except the login endpoints themselves.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            // /health is open so monitoring tools can check it without a password; it shows nothing private.
            if (path.StartsWith("/api/") && !path.StartsWith("/api/auth/")
                && !store.CheckAuthCookie(ctx.Request.Cookies[CookieName]))
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { error = "Please sign in." });
                return;
            }
            // The Live info card pages are drawn by SlideWall's own hidden browser on this PC; from
            // anywhere else they need the same sign-in as the control page.
            if ((path.StartsWith("/live/") || path.StartsWith("/made/")) && !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress ?? System.Net.IPAddress.None)
                && !store.CheckAuthCookie(ctx.Request.Cookies[CookieName]))
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { error = "Please sign in." });
                return;
            }
            // Slide images are keyed by version in the URL, so they can be cached; everything else is live.
            ctx.Response.Headers.CacheControl = path.Contains("/thumbs/") || path.Contains("/slides/") || path.Contains("/mirror-file/")
                ? "private, max-age=86400" : "no-store";
            await next();
        });

        app.MapGet("/", () => Results.Content(DevFile("index.html") ?? html, "text/html; charset=utf-8"));

        // ---------- sign in ----------

        app.MapGet("/api/auth/status", (HttpContext ctx) => new
        {
            passwordSet = store.Snapshot().PasswordHash != null,
            signedIn = store.CheckAuthCookie(ctx.Request.Cookies[CookieName]),
        });

        app.MapPost("/api/auth/setup", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var pw = Str(body, "password");
            if (store.Snapshot().PasswordHash != null) return Error("A password is already set.");
            if (pw.Length < 4) return Error("Use at least 4 characters.");
            var (hash, salt) = Store.HashPassword(pw);
            store.Update(s => { s.PasswordHash = hash; s.PasswordSalt = salt; });
            Log.Change($"Set the control page password — from {Who(ctx)}");
            SignIn(ctx, store);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/auth/login", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            string ip = ClientIp(ctx);
            lock (LoginGate)
            {
                if (WrongPasswords.TryGetValue(ip, out var w) && w.LockedUntilUtc > DateTime.UtcNow)
                {
                    int mins = (int)Math.Ceiling((w.LockedUntilUtc - DateTime.UtcNow).TotalMinutes);
                    return Error($"Too many wrong passwords. Try again in {mins} minute{(mins == 1 ? "" : "s")}.", 429);
                }
            }
            if (!store.CheckPassword(Str(body, "password")))
            {
                int count;
                bool locked = false;
                lock (LoginGate)
                {
                    WrongPasswords.TryGetValue(ip, out var w);
                    count = w.Count + 1;
                    if (count >= MaxWrongPasswords) { locked = true; WrongPasswords[ip] = (0, DateTime.UtcNow + LockoutTime); }
                    else WrongPasswords[ip] = (count, default);
                }
                await Task.Delay(800);
                if (locked)
                {
                    Log.Error($"Sign-in locked for {LockoutTime.TotalMinutes:0} minutes after {MaxWrongPasswords} wrong passwords from {ip}");
                    return Error($"Too many wrong passwords. Try again in {LockoutTime.TotalMinutes:0} minutes.", 429);
                }
                Log.Info($"Wrong password from {ip} ({count} in a row)");
                return Error("That password isn't right.", 401);
            }
            lock (LoginGate) WrongPasswords.Remove(ip);
            Log.Change($"Signed in — from {Who(ctx)}");
            SignIn(ctx, store);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/auth/logout", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Delete(CookieName);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/password", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            if (!store.CheckPassword(Str(body, "current"))) return Error("The current password isn't right.");
            var pw = Str(body, "new");
            if (pw.Length < 4) return Error("Use at least 4 characters.");
            var (hash, salt) = Store.HashPassword(pw);
            // A new cookie secret signs everyone else out.
            store.Update(s =>
            {
                s.PasswordHash = hash; s.PasswordSalt = salt;
                s.CookieSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            });
            SignIn(ctx, store);
            Log.Change($"Changed the control page password — from {Who(ctx)}");
            return Results.Ok(new { ok = true });
        });

        // ---------- status ----------

        app.MapGet("/api/state", () =>
        {
            var s = store.Snapshot();
            var now = DateTime.UtcNow;
            int monitorCount = displays.Monitors.Count;
            var monitors = displays.Monitors.Select(m =>
            {
                s.Assignments.TryGetValue(m.Number, out var deckId);
                var deck = deckId == null ? null : s.Decks.FirstOrDefault(d => d.Id == deckId);
                int idx = deck != null ? Playback.SlideIndex(deck, now) : -1;
                return new
                {
                    number = m.Number,
                    name = s.MonitorNames.TryGetValue(m.Number, out var n) ? n : "",
                    defaultName = DisplayManager.DefaultName(m.Number, monitorCount),
                    width = m.Width,
                    height = m.Height,
                    primary = m.Primary,
                    deckId = deckId == LiveSettings.ScreenId ? deckId : deck?.Id,
                    slide = idx + 1,
                    slideCount = deck?.SlideCount ?? 0,
                    live = deckId == LiveSettings.ScreenId,
                    liveCard = deckId == LiveSettings.ScreenId && displays.Live != null ? displays.Live.CurrentCard(s, now) : null,
                    thumb = deckId == LiveSettings.ScreenId
                        ? (displays.Live is { } lr && lr.CardAt(s, now) is var at
                            ? $"/api/live/card/{at.Card}.png?t={new DateTimeOffset(now).ToUnixTimeSeconds() - at.Into}" : "/api/live/card/clock.png")
                        : deck != null && deck.Version > 0 && idx >= 0
                        ? $"/api/decks/{deck.Id}/thumbs/{idx + 1}?v={deck.Version}" : null,
                };
            }).OrderBy(x => { int i = s.ScreenOrder.IndexOf(x.number); return i < 0 ? 1000 + x.number : i; }).ToList();
            return new
            {
                paused = s.IsPaused(now),
                resumeAt = s.IsPaused(now) ? s.ResumeAtUtc : null,
                defaultPauseMinutes = s.DefaultPauseMinutes,
                computer = Environment.MachineName,
                version = Updater.CurrentText,
                autoUpdate = s.AutoUpdate,
                testVersions = s.TestVersions,
                slideshowsBeta = s.SlideshowsBeta ?? s.Decks.Any(d => d.Made != null),
                updateChecking = updater.Busy,
                lastUpdateCheck = s.LastUpdateCheckUtc,
                lastUpdateResult = s.LastUpdateResult,
                previousVersion = updater.PreviousVersionText,
                whatsNew = s.WhatsNew,
                startedAt = StartedUtc,
                healthy = DateTime.UtcNow - displays.LastHeartbeatUtc < TimeSpan.FromSeconds(15),
                live = new
                {
                    place = s.Live.Place,
                    seconds = s.Live.SecondsPerCard,
                    problem = displays.Live?.Problem,
                    alert = liveData.HasTakeoverAlert && s.Live.AlertTakeover,
                },
                monitors,
                decks = s.Decks.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).Select(d => new
                {
                    id = d.Id,
                    name = d.Name,
                    fileName = d.OriginalFileName,
                    uploadedAt = d.UploadedUtc,
                    updatedAt = d.UpdatedUtc,
                    seconds = d.Seconds,
                    slideCount = d.SlideCount,
                    status = d.Status,
                    error = d.Error,
                    version = d.Version,
                    thumb = d.Version > 0 && d.SlideCount > 0 ? $"/api/decks/{d.Id}/thumbs/1?v={d.Version}" : null,
                    made = d.Made != null,
                    showingOn = s.Assignments.Where(a => a.Value == d.Id).Select(a => a.Key).OrderBy(k => k),
                }),
            };
        });

        app.MapGet("/api/log", (string? kind) => kind == "changes" ? Log.RecentChanges().Reverse() : Log.Recent().Reverse());

        app.MapGet("/api/log/download", () =>
            Results.File(Log.ZipAll(), "application/zip", $"SlideWall logs {Environment.MachineName} {DateTime.Now:yyyy-MM-dd HHmm}.zip"));

        // For monitoring tools: 200 when the screens are running, 503 when the screen code has stopped responding.
        app.MapGet("/health", () =>
        {
            var s = store.Snapshot();
            var now = DateTime.UtcNow;
            bool screensOk = now - displays.LastHeartbeatUtc < TimeSpan.FromSeconds(30);
            var body = new
            {
                status = screensOk ? "ok" : "screens not responding",
                version = Updater.CurrentText,
                computer = Environment.MachineName,
                runningSince = StartedUtc.ToLocalTime(),
                paused = s.IsPaused(now),
                monitors = displays.Monitors.Count,
                screensShowingSlides = displays.Monitors.Count(m => s.Assignments.TryGetValue(m.Number, out var d) && d != null),
                slideshows = s.Decks.Count,
                slideshowsWithErrors = s.Decks.Count(d => d.Status == "error"),
                converting = converter.CurrentDeckId != null,
                lastError = Log.LastError,
                lastErrorAt = Log.LastErrorLocal,
                lastUpdateResult = s.LastUpdateResult,
            };
            return Results.Json(body, statusCode: screensOk ? 200 : 503);
        });

        // ---------- decks ----------

        app.MapPost("/api/decks", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files["file"];
            if (file == null || file.Length == 0) return Error("Choose a PowerPoint file to upload.");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!AllowedExtensions.Contains(ext)) return Error("That isn't a PowerPoint file (.pptx, .ppt, .ppsx…).");

            var id = Guid.NewGuid().ToString("N")[..12];
            var sourceName = $"source-{DateTime.UtcNow:yyyyMMddHHmmss}{ext}";
            Directory.CreateDirectory(store.DeckDir(id));
            await using (var fs = File.Create(Path.Combine(store.DeckDir(id), sourceName)))
                await file.CopyToAsync(fs);

            var name = form["name"].ToString().Trim();
            if (name == "") name = Path.GetFileNameWithoutExtension(file.FileName);
            int seconds = int.TryParse(form["seconds"], out var sec) ? Math.Clamp(sec, 2, 3600) : 10;

            store.Update(s => s.Decks.Add(new Deck
            {
                Id = id, Name = name, OriginalFileName = Path.GetFileName(file.FileName),
                SourceFile = sourceName, UploadedUtc = DateTime.UtcNow, Seconds = seconds,
            }));
            Log.Change($"Uploaded \"{name}\" ({file.FileName}, {file.Length / 1024} KB) — from {Who(ctx)}");
            converter.Enqueue(id);
            return Results.Ok(new { id });
        });

        // Upload a new version of an existing deck: same name, settings and monitors.
        app.MapPost("/api/decks/{id}/file", async (string id, HttpContext ctx) =>
        {
            if (store.Snapshot().Decks.FirstOrDefault(d => d.Id == id) is not { } existing) return Results.NotFound();
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files["file"];
            if (file == null || file.Length == 0) return Error("Choose a PowerPoint file to upload.");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!AllowedExtensions.Contains(ext)) return Error("That isn't a PowerPoint file (.pptx, .ppt, .ppsx…).");

            var sourceName = $"source-{DateTime.UtcNow:yyyyMMddHHmmss}{ext}";
            await using (var fs = File.Create(Path.Combine(store.DeckDir(id), sourceName)))
                await file.CopyToAsync(fs);
            store.Update(s =>
            {
                var d = s.Decks.First(x => x.Id == id);
                d.SourceFile = sourceName;
                d.OriginalFileName = Path.GetFileName(file.FileName);
                d.UploadedUtc = DateTime.UtcNow;
            });
            Log.Change($"Uploaded a new version of \"{existing.Name}\" ({file.FileName}) — from {Who(ctx)}");
            converter.Enqueue(id);
            return Results.Ok(new { ok = true });
        });

        app.MapPut("/api/decks/{id}", async (string id, HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            bool found = false;
            var did = new List<string>();
            store.Update(s =>
            {
                var d = s.Decks.FirstOrDefault(x => x.Id == id);
                if (d == null) return;
                found = true;
                if (body.TryGetProperty("name", out var n) && n.GetString() is { } name && name.Trim() != "" && name.Trim() != d.Name)
                {
                    did.Add($"Renamed \"{d.Name}\" to \"{name.Trim()}\"");
                    d.Name = name.Trim();
                }
                if (body.TryGetProperty("seconds", out var sec) && sec.TryGetInt32(out var seconds) && Math.Clamp(seconds, 2, 3600) != d.Seconds)
                {
                    d.Seconds = Math.Clamp(seconds, 2, 3600);
                    did.Add($"\"{d.Name}\" now shows each slide for {d.Seconds} seconds");
                }
            });
            foreach (var x in did) Log.Change($"{x} — from {Who(ctx)}");
            return found ? Results.Ok(new { ok = true }) : Results.NotFound();
        });

        app.MapDelete("/api/decks/{id}", (string id, HttpContext ctx) =>
        {
            string? name = null;
            store.Update(s =>
            {
                var d = s.Decks.FirstOrDefault(x => x.Id == id);
                if (d == null) return;
                name = d.Name;
                s.Decks.Remove(d);
                foreach (var key in s.Assignments.Where(a => a.Value == id).Select(a => a.Key).ToList())
                    s.Assignments[key] = null;
            });
            if (name == null) return Results.NotFound();
            Log.Change($"Deleted \"{name}\" — from {Who(ctx)}");
            // Let the screens move off it before removing the files.
            _ = Task.Delay(3000).ContinueWith(_ =>
            {
                if (converter.CurrentDeckId == id) return; // the converter cleans up after itself
                try { Directory.Delete(store.DeckDir(id), true); } catch { }
            });
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/decks/{id}/convert", (string id) =>
        {
            if (store.Snapshot().Decks.All(d => d.Id != id)) return Results.NotFound();
            converter.Enqueue(id);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/decks/{id}/thumbs/{n:int}", (string id, int n) =>
        {
            var d = store.Snapshot().Decks.FirstOrDefault(x => x.Id == id);
            if (d == null || d.Version == 0) return Results.NotFound();
            var path = store.ThumbPath(id, d.Version, n);
            return File.Exists(path) ? CachedFile(path, "image/jpeg") : Results.NotFound();
        });

        app.MapGet("/api/decks/{id}/slides/{n:int}", (string id, int n) =>
        {
            var d = store.Snapshot().Decks.FirstOrDefault(x => x.Id == id);
            if (d == null || d.Version == 0) return Results.NotFound();
            var path = store.SlidePath(id, d.Version, n);
            return File.Exists(path) ? CachedFile(path, "image/png") : Results.NotFound();
        });

        app.MapGet("/api/decks/{id}/download", (string id) =>
        {
            var d = store.Snapshot().Decks.FirstOrDefault(x => x.Id == id);
            if (d == null) return Results.NotFound();
            var path = Path.Combine(store.DeckDir(id), d.SourceFile);
            return File.Exists(path)
                ? Results.File(path, "application/octet-stream", d.OriginalFileName)
                : Results.NotFound();
        });

        // ---------- slideshows built here ----------

        app.MapGet("/made/", () => Results.Content(DevFile("made.html") ?? Resource("made.html"), "text/html; charset=utf-8"));
        app.MapGet("/made/slides.js", () => Results.Content(DevFile("slides.js") ?? Resource("slides.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/made/pic/{id}/{file}", (string id, string file, HttpContext ctx) =>
        {
            if (!SafeName.IsMatch(id) || !SafeName.IsMatch(file)) return Results.NotFound();
            var path = Path.Combine(store.DeckDir(id), "pics", file);
            if (!File.Exists(path)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, max-age=86400";   // a new upload gets a new name
            return Results.File(path, PictureType(path));
        });

        app.MapPost("/api/made", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var name = Str(body, "name").Trim();
            if (name == "") name = "New slideshow";
            var id = Guid.NewGuid().ToString("N")[..12];
            Directory.CreateDirectory(store.DeckDir(id));
            store.Update(s => s.Decks.Add(new Deck
            {
                Id = id, Name = name[..Math.Min(80, name.Length)], UploadedUtc = DateTime.UtcNow, Status = "ready", Made = new MadeShow(),
            }));
            Log.Change($"Started a new slideshow \"{name}\" — from {Who(ctx)}");
            return Results.Ok(new { id });
        });

        app.MapGet("/api/made/{id}", (string id) =>
        {
            var d = store.Snapshot().Decks.FirstOrDefault(x => x.Id == id && x.Made != null);
            return d == null ? Results.NotFound()
                : Results.Ok(new { id = d.Id, name = d.Name, seconds = d.Seconds, made = d.Made, version = d.Version, slideCount = d.SlideCount, status = d.Status, logoLight = store.Snapshot().Live.LogoBrightness > .75, logoDark = store.Snapshot().Live.LogoBrightness < .25, theme = MadeRenderer.ThemeFor(store.Snapshot()) });
        });

        // Save the whole slideshow (the editor sends it all a moment after each change), then draw it again.
        app.MapPut("/api/made/{id}", async (string id, HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            MadeShow? made = null;
            if (body.TryGetProperty("made", out var m))
            {
                try { made = m.Deserialize<MadeShow>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
                catch { return Error("That slideshow couldn't be read."); }
                if (made == null) return Error("That slideshow couldn't be read.");
                if (made.Slides.Count > 300) return Error("A slideshow can have up to 300 slides.");
                if (!System.Text.RegularExpressions.Regex.IsMatch(made.Accent ?? "", "^#[0-9a-fA-F]{6}$")) made.Accent = "#e8590c";
                if (made.Look is not ("theme" or "light" or "dark" or "color")) made.Look = "theme";
            }
            bool found = false;
            var did = new List<string>();
            string showName = "";
            store.Update(s =>
            {
                var d = s.Decks.FirstOrDefault(x => x.Id == id && x.Made != null);
                if (d == null) return;
                found = true;
                showName = d.Name;
                if (body.TryGetProperty("name", out var n) && n.GetString() is { } name && name.Trim() != "" && name.Trim()[..Math.Min(80, name.Trim().Length)] != d.Name)
                {
                    d.Name = name.Trim()[..Math.Min(80, name.Trim().Length)];
                    did.Add($"renamed it \"{d.Name}\"");
                }
                if (made != null && JsonSerializer.Serialize(made.Slides) != JsonSerializer.Serialize(d.Made!.Slides)) did.Add("slides");
                else if (made != null && (made.Look != d.Made!.Look || made.Accent != d.Made.Accent || made.Font != d.Made.Font || made.Logo != d.Made.Logo)) did.Add("look");
                if (body.TryGetProperty("seconds", out var sec) && sec.TryGetInt32(out var seconds)) d.Seconds = Math.Clamp(seconds, 2, 3600);
                if (made != null) { made.Extra = d.Made!.Extra; d.Made = made; d.Status = "rendering"; }
            });
            if (!found) return Results.NotFound();
            if (did.Count > 0) LiveChanges.Add(Who(ctx), did, $"Edited the \"{showName}\" slideshow");
            if (made != null) displays.Made.Enqueue(id);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/made/{id}/copy", async (string id, HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var src = store.Snapshot().Decks.FirstOrDefault(x => x.Id == id && x.Made != null);
            if (src == null) return Results.NotFound();
            var newId = Guid.NewGuid().ToString("N")[..12];
            Directory.CreateDirectory(Path.Combine(store.DeckDir(newId), "pics"));
            var pics = Path.Combine(store.DeckDir(id), "pics");
            if (Directory.Exists(pics))
                foreach (var f in Directory.GetFiles(pics)) File.Copy(f, Path.Combine(store.DeckDir(newId), "pics", Path.GetFileName(f)));
            var name = Str(body, "name").Trim();
            if (name == "") name = "Copy of " + src.Name;
            // Pictures are addressed by slideshow, so point the copied slides at the copied pictures.
            var made = JsonSerializer.Deserialize<MadeShow>(JsonSerializer.Serialize(src.Made).Replace($"/made/pic/{id}/", $"/made/pic/{newId}/"))!;
            store.Update(s => s.Decks.Add(new Deck
            {
                Id = newId, Name = name[..Math.Min(80, name.Length)], UploadedUtc = DateTime.UtcNow, Seconds = src.Seconds, Status = "rendering", Made = made,
            }));
            displays.Made.Enqueue(newId);
            Log.Change($"Copied the \"{src.Name}\" slideshow to \"{name}\" — from {Who(ctx)}");
            return Results.Ok(new { id = newId });
        });

        app.MapPost("/api/made/{id}/pictures", async (string id, HttpContext ctx) =>
        {
            if (store.Snapshot().Decks.All(d => d.Id != id || d.Made == null)) return Results.NotFound();
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Error("Choose a picture.");
            if (file.Length > 20 * 1024 * 1024) return Error("That picture is too big (20 MB at most).");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp")) return Error("Use a PNG, JPG, GIF or WebP picture.");
            var dir = Path.Combine(store.DeckDir(id), "pics");
            Directory.CreateDirectory(dir);
            var name = Guid.NewGuid().ToString("N")[..12] + ext;
            await using (var fs = File.Create(Path.Combine(dir, name)))
                await file.CopyToAsync(fs);
            return Results.Ok(new { url = $"/made/pic/{id}/{name}" });
        });

        // ---------- monitors ----------

        app.MapPut("/api/monitors/{number:int}", async (int number, HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var did = new List<string>();
            store.Update(s =>
            {
                string screen = ScreenName(s, number);
                if (body.TryGetProperty("deckId", out var deck))
                {
                    var was = s.Assignments.GetValueOrDefault(number);
                    s.Assignments[number] = deck.ValueKind == JsonValueKind.String
                        && (deck.GetString() == LiveSettings.ScreenId || s.Decks.Any(d => d.Id == deck.GetString()))
                        ? deck.GetString() : null;
                    if (s.Assignments[number] != was) did.Add($"{screen} now shows {ShowingName(s, s.Assignments[number])}");
                }
                if (body.TryGetProperty("name", out var name))
                {
                    var was = s.MonitorNames.GetValueOrDefault(number) ?? "";
                    s.MonitorNames[number] = (name.GetString() ?? "").Trim();
                    if (s.MonitorNames[number] != was) did.Add($"Renamed {screen} to \"{ScreenName(s, number)}\"");
                }
            });
            foreach (var x in did) Log.Change($"{x} — from {Who(ctx)}");
            return Results.Ok(new { ok = true });
        });

        // The order the screens are listed in, to match how they hang on the wall.
        app.MapPut("/api/screen-order", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            if (!body.TryGetProperty("order", out var o) || o.ValueKind != JsonValueKind.Array) return Results.BadRequest(new { error = "No order given." });
            var order = o.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt32()).Distinct().Take(16).ToList();
            bool moved = false;
            store.Update(s => { moved = !s.ScreenOrder.SequenceEqual(order); s.ScreenOrder = order; });
            if (moved) Log.Change($"Changed the order of the screens — from {Who(ctx)}");
            return Results.Ok(new { ok = true });
        });

        // ---------- the hidden extra (/easteregg; not linked anywhere, no sign-in) ----------

        object PeekView(AppState s) => new
        {
            on = s.Peek.On,
            everyMinutes = s.Peek.EveryMinutes,
            sizePercent = s.Peek.SizePercent,
            edges = s.Peek.Edges,
            hasImage = s.Peek.Image != "" && File.Exists(Path.Combine(store.DataDir, s.Peek.Image)),
        };
        app.MapGet("/easteregg", () => Results.Content(DevFile("peek.html") ?? peekHtml, "text/html; charset=utf-8"));
        app.MapGet("/easteregg/api", () => Results.Ok(PeekView(store.Snapshot())));
        app.MapPut("/easteregg/api", async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx);
            store.Update(s =>
            {
                var p = s.Peek;
                if (b.TryGetProperty("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False) p.On = on.GetBoolean();
                if (b.TryGetProperty("everyMinutes", out var ev) && ev.TryGetInt32(out var e)) p.EveryMinutes = Math.Clamp(e, 1, 1440);
                if (b.TryGetProperty("sizePercent", out var sz) && sz.TryGetInt32(out var z)) p.SizePercent = Math.Clamp(z, 3, 40);
                if (b.TryGetProperty("edges", out var ed) && ed.ValueKind == JsonValueKind.Array)
                    p.Edges = ed.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => PeekSettings.AllEdges.Contains(x)).Distinct().ToList();
            });
            return Results.Ok(PeekView(store.Snapshot()));
        });
        app.MapPost("/easteregg/api/image", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Error("Choose a picture.");
            if (file.Length > 5 * 1024 * 1024) return Error("That picture is too big (5 MB at most).");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".png" or ".gif" or ".jpg" or ".jpeg" or ".bmp")) return Error("Use a PNG, GIF, JPG or BMP picture.");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            try
            {
                ms.Position = 0;
                var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(ms, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                if (dec.Frames.Count == 0 || dec.Frames[0].PixelWidth < 8) return Error("That picture couldn't be read.");
            }
            catch { return Error("That picture couldn't be read."); }
            string name = $"peek-{DateTime.UtcNow:yyyyMMddHHmmss}{ext}";
            await File.WriteAllBytesAsync(Path.Combine(store.DataDir, name), ms.ToArray());
            string old = "";
            store.Update(s => { old = s.Peek.Image; s.Peek.Image = name; });
            if (old != "" && old != name) try { File.Delete(Path.Combine(store.DataDir, old)); } catch { }
            return Results.Ok(PeekView(store.Snapshot()));
        });
        app.MapGet("/easteregg/api/image", () =>
        {
            var s = store.Snapshot();
            var path = s.Peek.Image == "" ? "" : Path.Combine(store.DataDir, s.Peek.Image);
            if (path == "" || !File.Exists(path)) return Results.NotFound();
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return Results.File(File.ReadAllBytes(path), ext switch { ".png" => "image/png", ".gif" => "image/gif", ".bmp" => "image/bmp", _ => "image/jpeg" });
        });
        app.MapPost("/easteregg/api/now", () =>
        {
            var s = store.Snapshot();
            if (s.Peek.Image == "") return Error("Upload a picture first.");
            if (s.IsPaused(DateTime.UtcNow)) return Error("The screens are paused right now.");
            return displays.PeekNow() ? Results.Ok(new { ok = true }) : Error("No screen is showing anything right now.");
        });

        // Put one deck (or nothing) on every monitor.
        app.MapPut("/api/monitors", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var deckId = body.TryGetProperty("deckId", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string? what = null;
            store.Update(s =>
            {
                if (deckId != null && deckId != LiveSettings.ScreenId && s.Decks.All(d => d.Id != deckId)) return;
                foreach (var m in displays.Monitors) s.Assignments[m.Number] = deckId;
                what = ShowingName(s, deckId);
            });
            if (what != null) Log.Change($"Every screen now shows {what} — from {Who(ctx)}");
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/monitors/{number:int}/capture", (int number, int? w) =>
        {
            var jpg = displays.Capture(number, Math.Clamp(w ?? 960, 320, 1920));
            return jpg == null ? Results.NotFound() : Results.File(jpg, "image/jpeg");
        });

        // What a screen is showing (slide, ticker, peek), so a browser tab can mirror it smoothly.
        app.MapGet("/api/monitors/{number:int}/mirror", (int number) =>
            displays.Mirror(number) is { } m ? Results.Ok(m) : Results.NotFound());
        app.MapGet("/api/monitors/{number:int}/mirror-file/{**rel}", (int number, string rel) =>
        {
            var root = Path.GetFullPath(store.DataDir);
            var full = Path.GetFullPath(Path.Combine(root, rel));
            var ext = Path.GetExtension(full).ToLowerInvariant();
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || ext is not (".png" or ".jpg" or ".jpeg") || !File.Exists(full))
                return Results.NotFound();
            return Results.File(File.ReadAllBytes(full), ext == ".png" ? "image/png" : "image/jpeg");
        });

        // A screen, live, in its own browser tab: mirrors the same slide pictures, fades, scrolling message and peeks.
        app.MapGet("/watch/{number:int}", (int number) => Results.Content(WatchPage.Replace("{{N}}", number.ToString()), "text/html; charset=utf-8"));

        app.MapPost("/api/identify", () => { displays.Identify(); return Results.Ok(new { ok = true }); });

        // ---------- pause / settings ----------

        app.MapPost("/api/pause", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            int? minutes = body.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var mins) && mins > 0 ? mins : null;
            displays.Pause(minutes, "from " + Who(ctx));
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/resume", (HttpContext ctx) => { displays.Resume("from " + Who(ctx)); return Results.Ok(new { ok = true }); });

        app.MapPut("/api/settings", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var did = new List<string>();
            store.Update(s =>
            {
                if (body.TryGetProperty("defaultPauseMinutes", out var m) && m.TryGetInt32(out var mins) && Math.Clamp(mins, 5, 24 * 60) != s.DefaultPauseMinutes)
                {
                    s.DefaultPauseMinutes = Math.Clamp(mins, 5, 24 * 60);
                    did.Add($"Set the Ctrl+Alt+P pause to {s.DefaultPauseMinutes} min");
                }
                if (body.TryGetProperty("autoUpdate", out var au) && (au.ValueKind == JsonValueKind.True || au.ValueKind == JsonValueKind.False) && au.GetBoolean() != s.AutoUpdate)
                {
                    s.AutoUpdate = au.GetBoolean();
                    did.Add(s.AutoUpdate ? "Turned on automatic updates" : "Turned off automatic updates");
                }
                if (body.TryGetProperty("testVersions", out var tv) && (tv.ValueKind == JsonValueKind.True || tv.ValueKind == JsonValueKind.False) && tv.GetBoolean() != s.TestVersions)
                {
                    s.TestVersions = tv.GetBoolean();
                    did.Add(s.TestVersions ? "Switched to test versions" : "Switched back to regular versions");
                }
                if (body.TryGetProperty("slideshowsBeta", out var sb) && (sb.ValueKind == JsonValueKind.True || sb.ValueKind == JsonValueKind.False) && sb.GetBoolean() != s.SlideshowsBeta)
                {
                    s.SlideshowsBeta = sb.GetBoolean();
                    did.Add(s.SlideshowsBeta == true ? "Turned on the Slideshows beta" : "Turned off the Slideshows beta");
                }
            });
            foreach (var x in did) Log.Change($"{x} — from {Who(ctx)}");
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/whatsnew/dismiss", () =>
        {
            store.Update(x => x.WhatsNew = null);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/update/check", async (HttpContext ctx) =>
        {
            Log.Change($"Asked for an update check — from {Who(ctx)}");
            return Results.Ok(new { message = await updater.CheckAndInstallAsync("control page") });
        });

        // ---------- live info ----------

        // Check a stock symbol before it's added (returns its name).
        app.MapPost("/api/live/ticker", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            string sym = body.TryGetProperty("symbol", out var v) ? (v.GetString() ?? "").Trim().ToUpperInvariant() : "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(sym, @"^[A-Z0-9.^=\-]{1,12}$")) return Results.BadRequest(new { error = "That doesn't look like a stock symbol." });
            try
            {
                var q = await LiveData.LookUpQuote(sym);
                return q == null ? Results.BadRequest(new { error = $"Couldn't find a stock called {sym}." }) : Results.Ok(new { symbol = q.Symbol, name = q.Name });
            }
            catch { return Results.BadRequest(new { error = "Couldn't check that symbol right now. Try again in a minute." }); }
        });

        // Traffic key: checked with TomTom before it's saved, so a typo doesn't leave the card silently blank.
        app.MapPost("/api/live/traffickey", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            string key = body.TryGetProperty("key", out var v) ? (v.GetString() ?? "").Trim() : "";
            var s0 = store.Snapshot().Live;
            if (key != "")
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(key, @"^[A-Za-z0-9_\-]{16,64}$")) return Results.BadRequest(new { error = "That doesn't look like a TomTom key (it's a long string of letters and numbers)." });
                if (s0.Lat is not double la || s0.Lon is not double lo) return Results.BadRequest(new { error = "Set the zip code first (under Location)." });
                var problem = await LiveData.TestTrafficKey(key, la, lo);
                if (problem != null) return Results.BadRequest(new { error = problem });
            }
            store.Update(st => { st.Live.TrafficKey = key; if (key != "") st.Live.Cards["traffic"] = true; });
            Log.Change((key == "" ? "Removed the traffic key" : "Saved the traffic key (Traffic card turned on)") + $" — from {Who(ctx)}");
            liveData.Kick();
            return Results.Ok(new { ok = true });
        });

        // Your locations: typed one per line ("Name | address" or just the address), or imported from a spreadsheet.
        // Rows with latitude/longitude are used as they are; the rest are looked up once (an address already on the
        // list keeps its spot). The ones that can't be found are sent back so they can be fixed.
        async Task<IResult> SavePlaces(List<(string Name, string Address, double? Lat, double? Lon)> rows, string who)
        {
            var known = store.Snapshot().Live.Places.GroupBy(p => p.Address.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());
            var found = new List<MyPlace>(); var missed = new List<string>();
            foreach (var (name, address, lat, lon) in rows.Take(300))
            {
                if (lat is double la && lon is double lo && la is > -90 and < 90 && lo is > -180 and < 180) { found.Add(new MyPlace { Name = name, Address = address, Lat = la, Lon = lo }); continue; }
                if (address == "") continue;
                if (known.TryGetValue(address.ToLowerInvariant(), out var k)) { found.Add(new MyPlace { Name = name, Address = address, Lat = k.Lat, Lon = k.Lon }); continue; }
                (double Lat, double Lon)? spot = null;
                try { spot = await LiveData.FindAddress(address); } catch { }
                if (spot is { } s1) found.Add(new MyPlace { Name = name, Address = address, Lat = s1.Lat, Lon = s1.Lon });
                else missed.Add(name != "" ? $"{name} | {address}" : address);
            }
            store.Update(st => st.Live.Places = found);
            Log.Change($"Saved your locations: {found.Count} on the map" + (missed.Count > 0 ? $", {missed.Count} not found" : "") + $" — from {who}");
            liveData.Kick();
            return Results.Ok(new { found = found.Count, missed });
        }

        app.MapPost("/api/live/places", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            string text = body.TryGetProperty("text", out var v) ? v.GetString() ?? "" : "";
            var rows = text.Split('\n').Select(x => x.Trim()).Where(x => x != "").Select(line =>
            {
                var parts = line.Split('|', 2, StringSplitOptions.TrimEntries);
                return (Name: parts.Length == 2 ? parts[0] : "", Address: parts.Length == 2 ? parts[1] : parts[0], Lat: (double?)null, Lon: (double?)null);
            }).ToList();
            return await SavePlaces(rows, Who(ctx));
        });

        app.MapPost("/api/live/places/import", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Results.BadRequest(new { error = "Choose a spreadsheet first." });
            if (file.Length > 5_000_000) return Results.BadRequest(new { error = "That file is too big for a list of locations." });
            List<List<string>> table;
            try
            {
                using var ms = new MemoryStream(); await file.CopyToAsync(ms); ms.Position = 0;
                table = Path.GetExtension(file.FileName).ToLowerInvariant() switch
                {
                    ".xlsx" => Sheets.ReadXlsx(ms),
                    ".csv" or ".txt" => Sheets.ReadCsv(new StreamReader(ms).ReadToEnd()),
                    _ => throw new InvalidDataException(),
                };
            }
            catch { return Results.BadRequest(new { error = "Couldn't read that file. Use an Excel file (.xlsx) or a .csv." }); }
            var rows = Sheets.Places(table);
            if (rows.Count == 0) return Results.BadRequest(new { error = "No locations found. The first row should be headings like Name, Address, City, State, Zip." });
            return await SavePlaces(rows, Who(ctx));
        });

        // The list as a spreadsheet (.csv opens in Excel): a backup, or a starting point to fill in and import.
        app.MapGet("/api/live/places.csv", () =>
        {
            static string Q(string v) => v.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
            var sb = new System.Text.StringBuilder("Name,Address,Latitude,Longitude\r\n");
            foreach (var p in store.Snapshot().Live.Places)
                sb.Append($"{Q(p.Name)},{Q(p.Address)},{p.Lat.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)},{p.Lon.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)}\r\n");
            return Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", "locations.csv");
        });

        app.MapGet("/live/", () => Results.Content(DevFile("live.html") ?? liveHtml, "text/html; charset=utf-8"));

        // Weather icon sets for the cards (built in, so nothing is fetched from elsewhere).
        var icons = Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(n => n.StartsWith("icons"))
            .ToDictionary(n => n.Replace('\\', '/').ToLowerInvariant(), n =>
            {
                using var st = Assembly.GetExecutingAssembly().GetManifestResourceStream(n)!;
                using var ms = new MemoryStream();
                st.CopyTo(ms);
                return ms.ToArray();
            });
        app.MapGet("/live/icons/{pack}/{file}", (string pack, string file, HttpContext ctx) =>
        {
            if (!icons.TryGetValue($"icons/{pack}/{file}".ToLowerInvariant(), out var bytes)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.File(bytes, file.EndsWith(".svg") ? "image/svg+xml" : "image/png");
        });
        // Fonts for the cards (built in; all SIL Open Font License, see web/fonts/README.txt).
        app.MapGet("/live/fonts/{file}", (string file, HttpContext ctx) =>
        {
            if (!file.EndsWith(".ttf") || Fonts.Bytes(file) is not { } bytes) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.File(bytes, "font/ttf");
        });
        app.MapGet("/live/data", () => Results.Json(liveData.Snapshot()));
        app.MapGet("/live/logo", (HttpContext ctx) =>
        {
            var f = store.Snapshot().Live.LogoFile;
            var path = f == "" ? "" : Path.Combine(store.DataDir, f);
            if (path == "" || !File.Exists(path)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=86400";   // the file name changes with each upload
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return Results.File(File.ReadAllBytes(path), ext switch { ".png" => "image/png", ".gif" => "image/gif", ".bmp" => "image/bmp", _ => "image/jpeg" });
        });

        app.MapGet("/api/live", () =>
        {
            var s = store.Snapshot();
            return new
            {
                settings = s.Live,
                cards = LiveCards.All.Select(c => new { key = c.Key, title = c.Title, description = c.Description, on = s.Live.IsOn(c.Key) }),
                themes = Themes.All.Concat(s.Live.LogoPalette != null ? new[] { s.Live.LogoPalette } : Array.Empty<Palette>())
                    .Select(p => new { key = p.Key, name = p.Name, light = p.Light, bg1 = p.Bg1, bg2 = p.Bg2, ink = p.Ink, accent = p.Accent }),
                themeNow = Themes.KeyNow(s.Live, DateTime.UtcNow),
                trafficUsage = new { checks = liveData.TrafficUsage.Checks, tiles = liveData.TrafficUsage.Tiles, checkLimit = LiveData.TrafficCheckLimit, tileLimit = LiveData.TrafficTileLimit, paused = liveData.TrafficPaused },
                leagues = LiveLeagues.All.Select(l => new { path = l.Path, name = l.Name }),
                newsSources = NationalNews.All.Select(n => new { key = n.Key, name = n.Name, kind = n.Kind }),
                storyKinds = StoryKinds.All.Select(k => new { key = k.Key, name = k.Name }),
                showingNow = displays.Live?.ActiveCards(s),
                problem = displays.Live?.Problem,
            };
        });

        app.MapPut("/api/live", async (HttpContext ctx) =>
        {
            LiveSettings? incoming;
            try { incoming = await JsonSerializer.DeserializeAsync<LiveSettings>(ctx.Request.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
            catch { return Error("Those settings couldn't be read."); }
            if (incoming == null) return Error("Those settings couldn't be read.");
            var before = store.Snapshot().Live;
            store.Update(s =>
            {
                var l = s.Live;
                l.SecondsPerCard = Math.Clamp(incoming.SecondsPerCard, 5, 300);
                l.CardOrder = (incoming.CardOrder ?? new()).Where(k => LiveCards.All.Any(c => c.Key == k)).Distinct().ToList();
                l.CardSeconds = (incoming.CardSeconds ?? new()).Where(kv => LiveCards.All.Any(c => c.Key == kv.Key) && kv.Value > 0)
                    .ToDictionary(kv => kv.Key, kv => Math.Clamp(kv.Value, 5, 300));
                l.Font = LiveSettings.Fonts.Contains(incoming.Font) ? incoming.Font : "standard";
                l.Theme = Themes.IsKnown(incoming.Theme ?? "", l) ? incoming.Theme! : "light";
                l.NightTheme = incoming.NightTheme is { } nt && nt != "" && Themes.IsKnown(nt, l) ? nt : "";
                l.Background = LiveSettings.Backgrounds.Contains(incoming.Background) ? incoming.Background : "glow";
                l.TextSize = incoming.TextSize is "large" or "xlarge" ? incoming.TextSize : "normal";
                l.ClockFace = incoming.ClockFace == "analog" ? "analog" : "digital";
                l.Clock24 = incoming.Clock24;
                l.LogoOnCards = incoming.LogoOnCards && l.LogoFile != "";
                l.TickerStyle = incoming.TickerStyle is "accent" or "dark" or "light" ? incoming.TickerStyle : "theme";
                l.TickerSize = incoming.TickerSize is "small" or "large" ? incoming.TickerSize : "normal";
                l.TickerSpeed = incoming.TickerSpeed is "slow" or "fast" ? incoming.TickerSpeed : "normal";
                l.Accent = System.Text.RegularExpressions.Regex.IsMatch(incoming.Accent ?? "", "^#[0-9a-fA-F]{6}$") ? incoming.Accent! : "";
                l.Cards = incoming.Cards.Where(c => LiveCards.All.Any(x => x.Key == c.Key)).ToDictionary(c => c.Key, c => c.Value);
                l.Teams = incoming.Teams.Where(t => LiveLeagues.IsKnown(t.League) && t.Id != "").Take(12).ToList();
                l.LocalNews = incoming.LocalNews.Where(f => Uri.TryCreate(f.Url, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http"))
                    .Select(f => new NewsFeed { Url = f.Url.Trim(), Name = string.IsNullOrWhiteSpace(f.Name) ? new Uri(f.Url).Host.Replace("www.", "") : f.Name.Trim() })
                    .Take(6).ToList();
                l.NewsSkip = (incoming.NewsSkip ?? new()).Where(k => StoryKinds.All.Any(x => x.Key == k)).Distinct().ToList();
                l.LocalNewsFocus = incoming.LocalNewsFocus is "only" or "all" ? incoming.LocalNewsFocus : "first";
                l.BuiltInQuotes = incoming.BuiltInQuotes;
                l.MyQuotes = incoming.MyQuotes.Select(q => q.Trim()).Where(q => q != "").Take(200).ToList();
                l.Countdowns = incoming.Countdowns.Where(c => c.Title.Trim() != "" && DateTime.TryParse(c.Date, out _)).Take(30).ToList();
                // Events more than a week past are tidied away; the card only shows today on.
                l.Events = (incoming.Events ?? new()).Where(e => e.Text.Trim() != ""
                        && DateTime.TryParseExact(e.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
                        && d >= DateTime.Today.AddDays(-7))
                    .Select(e => new UpcomingEvent { Date = e.Date, Text = string.Join("\n", e.Text.Replace("\r", "").Split('\n').Select(x => x.Trim()).Where(x => x != "").Take(6)) })
                    .OrderBy(e => e.Date).Take(100).ToList();
                l.Celebrations = incoming.Celebrations.Where(c => c.Name.Trim() != "" && c.Month is >= 1 and <= 12 && c.Day is >= 1 and <= 31)
                    .Select(c => { c.Kind = c.Kind == "anniversary" ? "anniversary" : "birthday"; return c; }).Take(300).ToList();
                l.TickerText = (incoming.TickerText ?? "").Trim();
                if (l.TickerText.Length > 300) l.TickerText = l.TickerText[..300];
                l.TickerOn = incoming.TickerOn && l.TickerText != "";
                l.TickerEverywhere = incoming.TickerEverywhere;
                l.AlertTakeover = incoming.AlertTakeover;
                l.WeatherBackgrounds = incoming.WeatherBackgrounds;
                l.NewsSummaries = incoming.NewsSummaries;
                l.TrafficArea = incoming.TrafficArea == "close" ? "close" : "metro";
                l.TrafficZoomLevel = incoming.TrafficZoomLevel > 0 ? Math.Round(Math.Clamp(incoming.TrafficZoomLevel, 9, 12.5) * 4) / 4 : 0;
                l.TrafficList = incoming.TrafficList is "left" or "none" ? incoming.TrafficList : "right";
                l.TrafficListSize = incoming.TrafficListSize is "small" or "large" ? incoming.TrafficListSize : "medium";
                l.TrafficListCount = incoming.TrafficListCount is 3 or 6 ? incoming.TrafficListCount : 4;
                l.TrafficMapTone = incoming.TrafficMapTone is "light" or "dark" ? incoming.TrafficMapTone : "theme";
                l.TrafficLegend = incoming.TrafficLegend;
                l.TrafficMapStyle = incoming.TrafficMapStyle == "simple" ? "simple" : "tomtom";
                l.RadarZoomSteps = Math.Clamp(incoming.RadarZoomSteps, -4, 12);
                l.RadarShade = incoming.RadarShade; l.TrafficShade = incoming.TrafficShade; l.TrafficSigns = incoming.TrafficSigns;
                l.RadarMoveX = Math.Clamp(incoming.RadarMoveX, -10, 10);
                l.RadarMoveY = Math.Clamp(incoming.RadarMoveY, -10, 10);
                l.PlacesOnRadar = incoming.PlacesOnRadar;
                l.PlacesOnTraffic = incoming.PlacesOnTraffic;
                l.PlaceMarker = incoming.PlaceMarker == "logo" ? "logo" : "dot";
                l.PlaceNames = incoming.PlaceNames;
                l.TrafficHomeDot = incoming.TrafficHomeDot;
                l.TrafficRoads = incoming.TrafficRoads == "slow" ? "slow" : "all";
                l.TrafficLineWidth = incoming.TrafficLineWidth is 10 or 14 or 20 ? incoming.TrafficLineWidth : 10;
                l.TrafficClosures = incoming.TrafficClosures;
                l.TrafficMoveX = Math.Clamp(incoming.TrafficMoveX, -8, 8);
                l.TrafficMoveY = Math.Clamp(incoming.TrafficMoveY, -8, 8);
                l.NewsBlocked = (incoming.NewsBlocked ?? new()).Select(w => (w ?? "").Trim()).Where(w => w.Length is > 1 and <= 60)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
                l.RadarOnlyWhenWeather = incoming.RadarOnlyWhenWeather;
                l.NationalSources = (incoming.NationalSources ?? new()).Where(k => NationalNews.All.Any(n => n.Key == k)).Distinct().ToList();
                l.Tickers = (incoming.Tickers ?? new()).Select(t => (t ?? "").Trim().ToUpperInvariant())
                    .Where(t => System.Text.RegularExpressions.Regex.IsMatch(t, @"^[A-Z0-9.^=\-]{1,12}$")).Distinct().Take(12).ToList();
                l.Icons = incoming.Icons is "emoji" or "fluent" or "flat" ? incoming.Icons : "meteocons";
            });
            LiveChanges.Add(Who(ctx), DescribeLiveChange(before, store.Snapshot().Live));
            liveData.Kick();
            return Results.Ok(new { ok = true });
        });

        // ---------- company logo ----------
        app.MapPost("/api/live/logo", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Error("Choose the logo picture.");
            if (file.Length > 5 * 1024 * 1024) return Error("That picture is too big (5 MB at most).");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp")) return Error("Use a PNG or JPG picture (PNG with a see-through background looks best).");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            (Palette? palette, double brightness) look;
            try { look = Themes.FromLogo(ms.ToArray()); }
            catch { return Error("That picture couldn't be read."); }
            string name = $"logo-{DateTime.UtcNow:yyyyMMddHHmmss}{ext}";
            await File.WriteAllBytesAsync(Path.Combine(store.DataDir, name), ms.ToArray());
            string old = "";
            store.Update(s =>
            {
                old = s.Live.LogoFile;
                s.Live.LogoFile = name;
                s.Live.LogoBrightness = look.brightness;
                s.Live.LogoPalette = look.palette;
                if (look.palette == null && (s.Live.Theme == Themes.Logo)) s.Live.Theme = "light";
                if (look.palette == null && (s.Live.NightTheme == Themes.Logo)) s.Live.NightTheme = "";
            });
            if (old != "" && old != name) try { File.Delete(Path.Combine(store.DataDir, old)); } catch { }
            Log.Change("Uploaded the company logo" + (look.palette == null ? " (black and white, so no logo theme)" : "") + $" — from {Who(ctx)}");
            liveData.Kick();
            return Results.Ok(new { ok = true, hasTheme = look.palette != null });
        });
        app.MapDelete("/api/live/logo", (HttpContext ctx) =>
        {
            string old = "";
            store.Update(s =>
            {
                old = s.Live.LogoFile;
                s.Live.LogoFile = ""; s.Live.LogoOnCards = false; s.Live.LogoPalette = null;
                if (s.Live.Theme == Themes.Logo) s.Live.Theme = "light";
                if (s.Live.NightTheme == Themes.Logo) s.Live.NightTheme = "";
            });
            if (old != "") try { File.Delete(Path.Combine(store.DataDir, old)); } catch { }
            if (old != "") Log.Change($"Removed the company logo — from {Who(ctx)}");
            liveData.Kick();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/live/zip", async (HttpContext ctx) =>
        {
            var zip = Str(await ReadJson(ctx), "zip").Trim();
            if (zip == "")
            {
                store.Update(s => { s.Live.Zip = ""; s.Live.Lat = s.Live.Lon = null; s.Live.Place = ""; });
                Log.Change($"Cleared the Live info location — from {Who(ctx)}");
                return Results.Ok(new { place = "" });
            }
            (double lat, double lon, string place)? found;
            try { found = await LiveData.LookUpZip(zip); }
            catch { return Error("Couldn't look up that zip code right now. Check the internet connection and try again."); }
            if (found == null) return Error("That doesn't look like a US zip code.");
            store.Update(s => { s.Live.Zip = zip; s.Live.Lat = found.Value.lat; s.Live.Lon = found.Value.lon; s.Live.Place = found.Value.place; });
            Log.Change($"Set the Live info location to {found.Value.place} — from {Who(ctx)}");
            liveData.Kick();
            return Results.Ok(new { place = found.Value.place });
        });

        app.MapGet("/api/live/teams", async (string league) =>
        {
            try { return Results.Ok(await LiveData.Teams(league)); }
            catch { return Error("Couldn't get the team list right now. Try again in a minute."); }
        });

        app.MapGet("/api/live/card/{name}.png", (string name) =>
        {
            var path = displays.Live?.PathFor(name);
            if (path == null || !File.Exists(path)) path = displays.Live?.LatestPath();   // still being drawn: show the last one
            return path != null && File.Exists(path) ? Results.File(path, "image/png") : Results.NotFound();
        });

        app.MapPost("/api/update/rollback", async (HttpContext ctx) =>
        {
            Log.Change($"Asked to go back to the previous version — from {Who(ctx)}");
            return Results.Ok(new { message = await updater.RollBackAsync() });
        });

        // ---------- backup / restore ----------

        // Everything needed to set this up again on another PC: settings and slideshows (not logs or caches).
        app.MapGet("/api/backup", (HttpContext ctx) =>
        {
            var s = store.Snapshot();
            var tmp = Path.Combine(Path.GetTempPath(), $"slidewall-backup-{Guid.NewGuid():N}.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(tmp, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("state.json");
                using (var w = new StreamWriter(entry.Open())) w.Write(JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
                foreach (var f in Directory.EnumerateFiles(store.DecksDir, "*", SearchOption.AllDirectories))
                    zip.CreateEntryFromFile(f, "decks/" + Path.GetRelativePath(store.DecksDir, f).Replace('\\', '/'), System.IO.Compression.CompressionLevel.Fastest);
                foreach (var extra in new[] { s.Peek.Image, s.Live.LogoFile })
                    if (extra != "" && File.Exists(Path.Combine(store.DataDir, extra)))
                        zip.CreateEntryFromFile(Path.Combine(store.DataDir, extra), "extras/" + extra);
            }
            Log.Change($"Downloaded a backup — from {Who(ctx)}");
            var stream = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose);
            return Results.File(stream, "application/zip", $"SlideWall backup {DateTime.Now:yyyy-MM-dd}.zip");
        });

        app.MapPost("/api/restore", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Error("Choose a SlideWall backup file (.zip).");
            var tmp = Path.Combine(Path.GetTempPath(), $"slidewall-restore-{Guid.NewGuid():N}.zip");
            var staging = Path.Combine(store.DataDir, "restore-staging");
            try
            {
                await using (var fs = File.Create(tmp)) await file.CopyToAsync(fs);
                AppState? restored;
                using (var zip = System.IO.Compression.ZipFile.OpenRead(tmp))
                {
                    var stateEntry = zip.GetEntry("state.json");
                    if (stateEntry == null) return Error("That isn't a SlideWall backup (there are no settings in it).");
                    using (var r = new StreamReader(stateEntry.Open())) restored = JsonSerializer.Deserialize<AppState>(r.ReadToEnd());
                    if (restored == null) return Error("The settings in that backup couldn't be read.");

                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                    Directory.CreateDirectory(staging);
                    var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                    foreach (var e in zip.Entries)
                    {
                        if (e.FullName == "state.json" || e.FullName.EndsWith("/")) continue;
                        if (!e.FullName.StartsWith("decks/") && !e.FullName.StartsWith("extras/")) continue;
                        var dest = Path.GetFullPath(Path.Combine(staging, e.FullName));
                        if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;   // ignore anything trying to escape the folder
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        e.ExtractToFile(dest, true);
                    }
                }

                // Swap the slideshows in, keeping the current ones once as decks-before-restore (just in case).
                var keep = Path.Combine(store.DataDir, "decks-before-restore");
                if (Directory.Exists(keep)) Directory.Delete(keep, true);
                if (Directory.Exists(store.DecksDir)) Directory.Move(store.DecksDir, keep);
                var newDecks = Path.Combine(staging, "decks");
                if (Directory.Exists(newDecks)) Directory.Move(newDecks, store.DecksDir); else Directory.CreateDirectory(store.DecksDir);
                var extras = Path.Combine(staging, "extras");
                if (Directory.Exists(extras))
                    foreach (var f in Directory.EnumerateFiles(extras)) File.Copy(f, Path.Combine(store.DataDir, Path.GetFileName(f)), true);

                // The password and sign-in stay as they are on this PC, so whoever restores stays signed in.
                var current = store.Snapshot();
                restored.PasswordHash = current.PasswordHash;
                restored.PasswordSalt = current.PasswordSalt;
                restored.CookieSecret = current.CookieSecret;
                store.Replace(restored);
                Log.Change($"Restored a backup ({restored.Decks.Count} slideshows) and restarted — from {Who(ctx)}");
                _ = Task.Delay(800).ContinueWith(_ => restart());
                return Results.Ok(new { ok = true, decks = restored.Decks.Count });
            }
            catch (System.IO.InvalidDataException) { return Error("That file isn't a readable .zip backup."); }
            catch (Exception ex) { Log.Error("Restore failed", ex); return Error("The backup couldn't be restored: " + ex.Message); }
            finally
            {
                try { File.Delete(tmp); } catch { }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            }
        });

        app.MapPost("/api/restart", (HttpContext ctx) =>
        {
            Log.Change($"Restarted SlideWall — from {Who(ctx)}");
            _ = Task.Delay(500).ContinueWith(_ => restart());
            return Results.Ok(new { ok = true });
        });

        Log.Info($"Control page listening on http://{Environment.MachineName}:{port}/");
        await app.RunAsync();
    }

    static void SignIn(HttpContext ctx, Store store) =>
        ctx.Response.Cookies.Append(CookieName, store.MakeAuthCookie(TimeSpan.FromDays(90)), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Expires = DateTimeOffset.UtcNow.AddDays(90),
            IsEssential = true,
        });

    /// <summary>For working on the pages: set SLIDEWALL_WEB_DIR to the src\web folder to serve them from disk.</summary>
    static readonly System.Text.RegularExpressions.Regex SafeName = new("^[A-Za-z0-9_-]+(\\.[a-z]{3,4})?$");
    static string PictureType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".gif" => "image/gif", ".bmp" => "image/bmp", ".webp" => "image/webp", _ => "image/jpeg",
    };

    static string? DevFile(string name)
    {
        var dir = Environment.GetEnvironmentVariable("SLIDEWALL_WEB_DIR");
        return string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, name)) ? null : File.ReadAllText(Path.Combine(dir, name));
    }

    static string Resource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    // ---------- who made a change ----------

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Name, DateTime AtUtc)> PcNames = new();

    /// <summary>The computer a request came from, by name when the network knows it (the control page has one shared
    /// password, so the computer is the best clue to who made a change).</summary>
    static string Who(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return "an unknown computer";
        if (System.Net.IPAddress.IsLoopback(ip)) return $"{Environment.MachineName} (this PC)";
        string key = ClientIp(ctx);
        if (PcNames.TryGetValue(key, out var known) && known.AtUtc > DateTime.UtcNow.AddHours(-6)) return known.Name;
        string name = key;
        try
        {
            var look = System.Net.Dns.GetHostEntryAsync(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
            if (look.Wait(TimeSpan.FromSeconds(2)) && look.Result.HostName is { Length: > 0 } host && host != key)
                name = $"{host.Split('.')[0].ToUpperInvariant()} ({key})";
        }
        catch { /* no name on the network: the address will do */ }
        PcNames[key] = (name, DateTime.UtcNow);
        return name;
    }

    static string ScreenName(AppState s, int number) =>
        s.MonitorNames.GetValueOrDefault(number) is { Length: > 0 } n ? n : $"Screen {number}";

    static string ShowingName(AppState s, string? id) =>
        id == null ? "nothing" : id == LiveSettings.ScreenId ? "Live info"
        : s.Decks.FirstOrDefault(d => d.Id == id) is { } d ? $"\"{d.Name}\"" : "nothing";

    /// <summary>Live info is saved a little at a time as it's changed, so its changes are gathered up and written as one
    /// line once the person has stopped for half a minute.</summary>
    static class LiveChanges
    {
        static readonly object Gate = new();
        static readonly Dictionary<string, (List<string> What, System.Threading.Timer Timer)> Pending = new();

        public static void Add(string who, List<string> what) => Add(who, what, "Changed Live info");

        /// <summary>Gathers changes under a heading ("Edited the \"Sales\" slideshow"); with nothing listed, just the heading is written.</summary>
        public static void Add(string who, List<string> what, string heading)
        {
            if (what.Count == 0 && heading == "Changed Live info") return;
            string key = who + "\n" + heading;
            lock (Gate)
            {
                if (!Pending.TryGetValue(key, out var p))
                    Pending[key] = p = (new List<string>(), new System.Threading.Timer(_ => Flush(key)));
                foreach (var w in what)
                {
                    // A later change to the same thing replaces the earlier one ("Scrolling message: ..." typed twice).
                    var head = w.Split(':')[0];
                    p.What.RemoveAll(x => x.Split(':')[0] == head);
                    p.What.Add(w);
                }
                p.Timer.Change(TimeSpan.FromSeconds(30), System.Threading.Timeout.InfiniteTimeSpan);
            }
        }

        static void Flush(string key)
        {
            List<string> what;
            lock (Gate)
            {
                if (!Pending.Remove(key, out var p)) return;
                p.Timer.Dispose();
                what = p.What;
            }
            var (who, heading) = (key.Split('\n')[0], key.Split('\n')[1]);
            Log.Change(heading + (what.Count > 0 ? ": " + string.Join("; ", what) : "") + $" — from {who}");
        }
    }

    /// <summary>What changed in the Live info settings, in words.</summary>
    static List<string> DescribeLiveChange(LiveSettings a, LiveSettings b)
    {
        var said = new List<string>();
        void Say(string what) { if (!said.Contains(what)) said.Add(what); }
        string J(object? o) => JsonSerializer.Serialize(o);
        string Title(string key) => LiveCards.All.FirstOrDefault(c => c.Key == key)?.Title ?? key;

        foreach (var c in LiveCards.All)
        {
            bool was = a.Cards.TryGetValue(c.Key, out var x) ? x : c.OnByDefault, now = b.Cards.TryGetValue(c.Key, out var y) ? y : c.OnByDefault;
            if (was != now) Say($"{(now ? "turned on" : "turned off")} {Title(c.Key)}");
        }
        if (J(a.CardOrder) != J(b.CardOrder)) Say("card order");
        if (a.SecondsPerCard != b.SecondsPerCard || J(a.CardSeconds) != J(b.CardSeconds)) Say("time on each card");
        if (a.TickerText != b.TickerText) Say(b.TickerText == "" ? "scrolling message: cleared" : $"scrolling message: \"{(b.TickerText.Length > 80 ? b.TickerText[..80] + "…" : b.TickerText)}\"");
        if (a.TickerOn != b.TickerOn) Say(b.TickerOn ? "turned on the scrolling message" : "turned off the scrolling message");
        if (a.TickerEverywhere != b.TickerEverywhere || a.TickerStyle != b.TickerStyle || a.TickerSize != b.TickerSize || a.TickerSpeed != b.TickerSpeed) Say("scrolling message look");
        if (J(a.Teams) != J(b.Teams)) Say("teams");
        if (J(a.Tickers) != J(b.Tickers)) Say("stocks");
        if (J(a.Countdowns) != J(b.Countdowns)) Say("countdowns");
        if (J(a.Events) != J(b.Events)) Say("your events");
        if (J(a.Celebrations) != J(b.Celebrations)) Say("birthdays & anniversaries");
        if (a.BuiltInQuotes != b.BuiltInQuotes || J(a.MyQuotes) != J(b.MyQuotes)) Say("quotes");
        if (J(a.LocalNews) != J(b.LocalNews) || a.LocalNewsFocus != b.LocalNewsFocus) Say("local news");
        if (J(a.NationalSources) != J(b.NationalSources) || J(a.NewsSkip) != J(b.NewsSkip) || J(a.NewsBlocked) != J(b.NewsBlocked) || a.NewsSummaries != b.NewsSummaries) Say("news");
        if (a.Theme != b.Theme || a.NightTheme != b.NightTheme || a.Font != b.Font || a.Background != b.Background || a.TextSize != b.TextSize
            || a.Accent != b.Accent || a.Icons != b.Icons || a.ClockFace != b.ClockFace || a.Clock24 != b.Clock24 || a.LogoOnCards != b.LogoOnCards) Say("look");
        if (a.AlertTakeover != b.AlertTakeover || a.WeatherBackgrounds != b.WeatherBackgrounds || a.RadarOnlyWhenWeather != b.RadarOnlyWhenWeather) Say("weather options");
        if (a.RadarZoomSteps != b.RadarZoomSteps || a.RadarShade != b.RadarShade || a.RadarMoveX != b.RadarMoveX || a.RadarMoveY != b.RadarMoveY || a.PlacesOnRadar != b.PlacesOnRadar) Say("radar map");
        if (a.TrafficArea != b.TrafficArea || a.TrafficZoomLevel != b.TrafficZoomLevel || a.TrafficList != b.TrafficList || a.TrafficListSize != b.TrafficListSize
            || a.TrafficListCount != b.TrafficListCount || a.TrafficMapTone != b.TrafficMapTone || a.TrafficLegend != b.TrafficLegend || a.TrafficMapStyle != b.TrafficMapStyle
            || a.TrafficShade != b.TrafficShade || a.TrafficSigns != b.TrafficSigns || a.PlacesOnTraffic != b.PlacesOnTraffic || a.TrafficHomeDot != b.TrafficHomeDot
            || a.TrafficRoads != b.TrafficRoads || a.TrafficLineWidth != b.TrafficLineWidth || a.TrafficClosures != b.TrafficClosures
            || a.TrafficMoveX != b.TrafficMoveX || a.TrafficMoveY != b.TrafficMoveY || a.PlaceMarker != b.PlaceMarker || a.PlaceNames != b.PlaceNames) Say("traffic map");
        return said;
    }

    static string ClientIp(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return "unknown";
        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    static IResult CachedFile(string path, string type) =>
        Results.File(path, type, lastModified: File.GetLastWriteTimeUtc(path));

    const string WatchPage = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Screen {{N}} live</title>
        <style>
          html, body { margin: 0; height: 100%; background: #000; overflow: hidden; font-family: "Segoe UI", system-ui, sans-serif; }
          #stage { position: absolute; left: 50%; top: 50%; transform: translate(-50%, -50%); overflow: hidden; background: #000; container-type: size; }
          #stage img.slide { position: absolute; left: 0; top: 0; width: 100%; height: 100%; object-fit: contain; opacity: 0; }
          #band { position: absolute; left: 0; right: 0; bottom: 0; height: 7.5cqh; border-top: .37cqh solid #f59e0b; box-sizing: border-box; overflow: hidden; display: none; z-index: 5; }
          #band span { position: absolute; left: 0; top: 50%; transform: translateY(-50%); white-space: nowrap; font-weight: 600; font-size: 3.75cqh; will-change: transform; }
          #peek { position: absolute; display: none; z-index: 4; }
          .tag { position: fixed; left: 14px; top: 12px; color: #fff; background: rgba(0,0,0,.55); padding: 5px 11px; border-radius: 99px; z-index: 9;
            display: flex; gap: 7px; align-items: center; font-size: 14px; transition: opacity .6s; }
          body:not(:hover) .tag.ok { opacity: 0; }
          .dot { width: 8px; height: 8px; border-radius: 50%; background: #ef4444; box-shadow: 0 0 6px #ef4444; }
          .tag.bad .dot { background: #9ca3af; box-shadow: none; }
        </style></head>
        <body>
        <div id="stage"><img class="slide" alt=""><img class="slide" alt=""><img id="peek" alt=""><div id="band"><span></span></div></div>
        <div class="tag" id="tag"><span class="dot"></span><span id="txt">Screen {{N}} · live</span></div>
        <script>
          const N = {{N}}, stage = document.getElementById('stage'), band = document.getElementById('band'), bandText = band.querySelector('span');
          const imgs = [...document.querySelectorAll('img.slide')], peekImg = document.getElementById('peek');
          const tag = document.getElementById('tag'), txt = document.getElementById('txt');
          let aspect = 16 / 9, slide = null, front = 0, ticker = null, tickerAnim = null, peekId = null, bandShare = .075, crossSecs = 11;

          function fit() {
            const w = Math.min(innerWidth, innerHeight * aspect);
            stage.style.width = w + 'px'; stage.style.height = w / aspect + 'px';
            startTicker(true);
          }
          addEventListener('resize', fit);

          async function showSlide(key, fade) {
            if (!key) { imgs.forEach(i => { i.getAnimations().forEach(a => a.cancel()); i.style.opacity = 0; }); return; }
            const pic = new Image(); pic.src = '/api/monitors/' + N + '/mirror-file/' + key;
            try { await pic.decode(); } catch { return; }
            if (key !== slide) return;                       // something newer arrived while loading
            const incoming = imgs[1 - front], outgoing = imgs[front];
            incoming.src = pic.src; incoming.style.zIndex = 1; outgoing.style.zIndex = 0; front = 1 - front;
            incoming.getAnimations().forEach(a => a.cancel());
            if (fade > 0) {
              incoming.style.opacity = 0;
              await incoming.animate([{ opacity: 0 }, { opacity: 1 }], { duration: fade, fill: 'forwards' }).finished.catch(() => {});
            }
            incoming.getAnimations().forEach(a => a.cancel());
            incoming.style.opacity = 1;
            if (key === slide) outgoing.style.opacity = 0;
          }

          function startTicker(force) {
            if (!ticker) { band.style.display = 'none'; tickerAnim?.cancel(); tickerAnim = null; return; }
            band.style.display = 'block';
            if (tickerAnim && !force) return;
            tickerAnim?.cancel();
            bandText.textContent = ticker;
            band.style.height = bandShare * 100 + 'cqh'; bandText.style.fontSize = bandShare * 50 + 'cqh';
            const W = stage.clientWidth, tw = bandText.scrollWidth, speed = Math.max(60, W / crossSecs);
            tickerAnim = bandText.animate([{ transform: `translate(${W}px, -50%)` }, { transform: `translate(${-tw}px, -50%)` }],
              { duration: (W + tw) / speed * 1000, iterations: Infinity });
          }

          // Same moves as the screen: out head-first with a little overshoot, a wobble, then back in (3.9 s).
          function peek(p) {
            const W = stage.clientWidth, H = stage.clientHeight;
            peekImg.onload = () => {
              const h = Math.max(24 * H / 1080, H * p.size), w = h * peekImg.naturalWidth / peekImg.naturalHeight;
              const angle = { top: 180, left: 90, right: -90 }[p.edge] || 0, depth = h * .8, m = .12, along = m + p.along * (1 - 2 * m);
              let cx, cy, dx = 0, dy = 0;
              const bandH = ticker ? band.offsetHeight : 0;
              if (p.edge === 'top') { cx = W * along; cy = -h / 2; dy = depth; }
              else if (p.edge === 'left') { cx = -h / 2; cy = H * along; dx = depth; }
              else if (p.edge === 'right') { cx = W + h / 2; cy = H * along; dx = -depth; }
              else { cx = W * along; cy = H + h / 2; dy = -(depth + bandH); }
              Object.assign(peekImg.style, { display: 'block', width: w + 'px', height: h + 'px', left: cx - w / 2 + 'px', top: cy - h / 2 + 'px' });
              const at = (x, y, wob) => `translate(${x}px, ${y}px) rotate(${angle + wob}deg)`;
              const k = [[0, 0, 0], [.7 / 3.9, 1, 0], [1 / 3.9, 1, 0], [1.25 / 3.9, 1, 6], [1.55 / 3.9, 1, -5], [1.85 / 3.9, 1, 4], [2.15 / 3.9, 1, -3], [2.45 / 3.9, 1, 0], [3.3 / 3.9, 1, 0], [1, 0, 0]];
              const a = peekImg.animate(k.map(([offset, out, wob], i) => ({ offset, transform: at(dx * out, dy * out, wob),
                easing: i === 0 ? 'cubic-bezier(.2,1.3,.5,1)' : i === 8 ? 'ease-in' : 'ease-in-out' })), { duration: 3900, fill: 'forwards' });
              a.currentTime = Math.min(p.ago, 3800);
              a.finished.then(() => { peekImg.style.display = 'none'; }).catch(() => {});
            };
            peekImg.src = '/easteregg/api/image?id=' + p.id;
          }

          async function poll() {
            try {
              const r = await fetch('/api/monitors/' + N + '/mirror', { cache: 'no-store' });
              if (r.status === 401) { location.href = '/'; return; }
              if (r.status === 404) throw new Error("That screen isn't connected");
              if (!r.ok) throw new Error("Can't reach SlideWall");
              const m = await r.json();
              const a = m.width / m.height;
              if (Math.abs(a - aspect) > .001) { aspect = a; fit(); }
              const colors = m.tickerColors || [];
              band.style.background = colors[0] || '#0c1628'; bandText.style.color = colors[1] || '#fff'; band.style.borderTopColor = colors[2] || '#f59e0b';
              const look = (m.tickerBand || .075) + '/' + (m.tickerSecs || 11);
              if (look !== bandShare + '/' + crossSecs) { bandShare = m.tickerBand || .075; crossSecs = m.tickerSecs || 11; startTicker(true); }
              if (m.ticker !== ticker) { ticker = m.ticker; startTicker(true); }
              const h = m.slideRoom && m.ticker ? (100 - bandShare * 100) + '%' : '100%';
              imgs.forEach(i => { if (i.style.height !== h) i.style.height = h; });
              if (m.slide !== slide) { slide = m.slide; showSlide(slide, m.fade); }
              if (m.peek && m.peek.id !== peekId) { peekId = m.peek.id; peek(m.peek); }
              tag.className = 'tag ok'; txt.textContent = 'Screen ' + N + ' · live';
            } catch (e) { tag.className = 'tag bad'; txt.textContent = e.message || 'Reconnecting…'; }
            setTimeout(poll, document.hidden ? 3000 : 350);
          }
          fit(); poll();
        </script></body></html>
        """;

    static IResult Error(string message, int status = 400) =>
        Results.Json(new { error = message }, statusCode: status);

    static async Task<JsonElement> ReadJson(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            return doc.RootElement.Clone();
        }
        catch { return JsonDocument.Parse("{}").RootElement.Clone(); }
    }

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
}
