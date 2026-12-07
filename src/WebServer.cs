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

    public static void Start(Store store, DisplayManager displays, Converter converter, Updater updater, int port, Action restart)
    {
        Task.Run(async () =>
        {
            while (true)
            {
                try { await Run(store, displays, converter, updater, port, restart); }
                catch (Exception ex) { Log.Error($"Web server on port {port} stopped", ex); }
                await Task.Delay(TimeSpan.FromSeconds(30));
                Log.Info("Restarting web server");
            }
        });
    }

    static async Task Run(Store store, DisplayManager displays, Converter converter, Updater updater, int port, Action restart)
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

        string html;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!)
        using (var r = new StreamReader(s)) html = r.ReadToEnd();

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
            // Slide images are keyed by version in the URL, so they can be cached; everything else is live.
            ctx.Response.Headers.CacheControl = path.Contains("/thumbs/") || path.Contains("/slides/")
                ? "private, max-age=86400" : "no-store";
            await next();
        });

        app.MapGet("/", () => Results.Content(html, "text/html; charset=utf-8"));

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
            Log.Info("Control page password was set");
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
            Log.Info($"Signed in from {ip}");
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
            Log.Info("Control page password was changed");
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
                    deckId = deck?.Id,
                    slide = idx + 1,
                    slideCount = deck?.SlideCount ?? 0,
                    thumb = deck != null && deck.Version > 0 && idx >= 0
                        ? $"/api/decks/{deck.Id}/thumbs/{idx + 1}?v={deck.Version}" : null,
                };
            });
            return new
            {
                paused = s.IsPaused(now),
                resumeAt = s.IsPaused(now) ? s.ResumeAtUtc : null,
                defaultPauseMinutes = s.DefaultPauseMinutes,
                computer = Environment.MachineName,
                version = Updater.CurrentText,
                autoUpdate = s.AutoUpdate,
                updateChecking = updater.Busy,
                lastUpdateCheck = s.LastUpdateCheckUtc,
                lastUpdateResult = s.LastUpdateResult,
                previousVersion = updater.PreviousVersionText,
                startedAt = StartedUtc,
                healthy = DateTime.UtcNow - displays.LastHeartbeatUtc < TimeSpan.FromSeconds(15),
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
                    thumb = d.Version > 0 ? $"/api/decks/{d.Id}/thumbs/1?v={d.Version}" : null,
                    showingOn = s.Assignments.Where(a => a.Value == d.Id).Select(a => a.Key).OrderBy(k => k),
                }),
            };
        });

        app.MapGet("/api/log", () => Log.Recent().Reverse().Take(150));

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
            Log.Info($"Uploaded \"{name}\" ({file.FileName}, {file.Length / 1024} KB)");
            converter.Enqueue(id);
            return Results.Ok(new { id });
        });

        // Upload a new version of an existing deck: same name, settings and monitors.
        app.MapPost("/api/decks/{id}/file", async (string id, HttpContext ctx) =>
        {
            if (store.Snapshot().Decks.All(d => d.Id != id)) return Results.NotFound();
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
            Log.Info($"New version uploaded for deck {id} ({file.FileName})");
            converter.Enqueue(id);
            return Results.Ok(new { ok = true });
        });

        app.MapPut("/api/decks/{id}", async (string id, HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            bool found = false;
            store.Update(s =>
            {
                var d = s.Decks.FirstOrDefault(x => x.Id == id);
                if (d == null) return;
                found = true;
                if (body.TryGetProperty("name", out var n) && n.GetString() is { } name && name.Trim() != "")
                    d.Name = name.Trim();
                if (body.TryGetProperty("seconds", out var sec) && sec.TryGetInt32(out var seconds))
                    d.Seconds = Math.Clamp(seconds, 2, 3600);
            });
            return found ? Results.Ok(new { ok = true }) : Results.NotFound();
        });

        app.MapDelete("/api/decks/{id}", (string id) =>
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
            Log.Info($"Deleted \"{name}\"");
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

        // ---------- monitors ----------

        app.MapPut("/api/monitors/{number:int}", async (int number, HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            store.Update(s =>
            {
                if (body.TryGetProperty("deckId", out var deck))
                    s.Assignments[number] = deck.ValueKind == JsonValueKind.String && s.Decks.Any(d => d.Id == deck.GetString())
                        ? deck.GetString() : null;
                if (body.TryGetProperty("name", out var name))
                    s.MonitorNames[number] = (name.GetString() ?? "").Trim();
            });
            return Results.Ok(new { ok = true });
        });

        // Put one deck (or nothing) on every monitor.
        app.MapPut("/api/monitors", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var deckId = body.TryGetProperty("deckId", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            store.Update(s =>
            {
                if (deckId != null && s.Decks.All(d => d.Id != deckId)) return;
                foreach (var m in displays.Monitors) s.Assignments[m.Number] = deckId;
            });
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/monitors/{number:int}/capture", (int number) =>
        {
            var jpg = displays.Capture(number);
            return jpg == null ? Results.NotFound() : Results.File(jpg, "image/jpeg");
        });

        app.MapPost("/api/identify", () => { displays.Identify(); return Results.Ok(new { ok = true }); });

        // ---------- pause / settings ----------

        app.MapPost("/api/pause", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            int? minutes = body.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var mins) && mins > 0 ? mins : null;
            displays.Pause(minutes, "control page");
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/resume", () => { displays.Resume("control page"); return Results.Ok(new { ok = true }); });

        app.MapPut("/api/settings", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            store.Update(s =>
            {
                if (body.TryGetProperty("defaultPauseMinutes", out var m) && m.TryGetInt32(out var mins))
                    s.DefaultPauseMinutes = Math.Clamp(mins, 5, 24 * 60);
                if (body.TryGetProperty("autoUpdate", out var au) && (au.ValueKind == JsonValueKind.True || au.ValueKind == JsonValueKind.False))
                    s.AutoUpdate = au.GetBoolean();
            });
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/update/check", async () =>
        {
            Log.Info("Update check requested from the control page");
            return Results.Ok(new { message = await updater.CheckAndInstallAsync("control page") });
        });

        app.MapPost("/api/update/rollback", async () =>
        {
            Log.Info("Going back to the previous version, requested from the control page");
            return Results.Ok(new { message = await updater.RollBackAsync() });
        });

        app.MapPost("/api/restart", () =>
        {
            Log.Info("Restart requested from the control page");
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

    static string ClientIp(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return "unknown";
        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    static IResult CachedFile(string path, string type) =>
        Results.File(path, type, lastModified: File.GetLastWriteTimeUtc(path));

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
