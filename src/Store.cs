using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace SlideWall;

public sealed class Deck
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string OriginalFileName { get; set; } = "";
    /// <summary>File name of the uploaded presentation inside the deck folder.</summary>
    public string SourceFile { get; set; } = "";
    public DateTime UploadedUtc { get; set; }
    public DateTime? UpdatedUtc { get; set; }
    /// <summary>Seconds each slide stays on screen.</summary>
    public int Seconds { get; set; } = 10;
    /// <summary>Converted slide set currently in use (0 = none ready yet).</summary>
    public int Version { get; set; }
    public int SlideCount { get; set; }
    /// <summary>Version number the next conversion writes to.</summary>
    public int NextVersion { get; set; } = 1;
    /// <summary>queued | converting | ready | error</summary>
    public string Status { get; set; } = "queued";
    public string? Error { get; set; }
    /// <summary>A slideshow built here from templates (not a PowerPoint file): its slides as the editor saved them. Null for PowerPoint slideshows.</summary>
    public MadeShow? Made { get; set; }
    /// <summary>Built slideshows: slide number (1-based) to the Live info card shown live on that slide.</summary>
    public Dictionary<int, string>? LiveSlides { get; set; }
    /// <summary>Settings this version doesn't know (saved by a newer or test version), kept so switching back and forth loses nothing.</summary>
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>A slideshow built from templates on the control page. The slides are drawn to pictures by MadeRenderer,
/// so the screens (and older versions of SlideWall) show them like any other slideshow.</summary>
public sealed class MadeShow
{
    /// <summary>theme (the Live info color theme) | light | dark | color</summary>
    public string Look { get; set; } = "theme";
    public string Accent { get; set; } = "#e8590c";
    public string Font { get; set; } = "standard";
    public bool Logo { get; set; } = true;
    /// <summary>Each slide's template and what was filled in (the control page owns the shape; SlideWall reads kind, hidden and card).</summary>
    public List<JsonElement> Slides { get; set; } = new();
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class WhatsNew
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    /// <summary>Newest first. Empty if the notes couldn't be fetched.</summary>
    public List<ReleaseNote> Notes { get; set; } = new();
}

public sealed class ReleaseNote
{
    public string Version { get; set; } = "";
    public DateTime? Date { get; set; }
    /// <summary>The release's notes as written on GitHub (simple markdown: **bold**, "- " bullets, "## " headings).</summary>
    public string Body { get; set; } = "";
}

public sealed class AppState
{
    public List<Deck> Decks { get; set; } = new();
    /// <summary>Monitor number (1 = leftmost) to deck id. Missing or null = nothing on that monitor.</summary>
    public Dictionary<int, string?> Assignments { get; set; } = new();
    public Dictionary<int, string> MonitorNames { get; set; } = new();
    /// <summary>Order the screens are listed on the control page (to match the wall). Screen numbers, first to last.</summary>
    public List<int> ScreenOrder { get; set; } = new();
    /// <summary>The hidden "peek" extra: a small picture that pops in from a screen edge now and then.</summary>
    public PeekSettings Peek { get; set; } = new();
    public bool Paused { get; set; }
    /// <summary>When a pause ends on its own. Null while paused = paused until someone resumes.</summary>
    public DateTime? ResumeAtUtc { get; set; }
    /// <summary>How long a pause started in the room (Esc, Ctrl+Alt+P, mouse button) lasts.</summary>
    public int DefaultPauseMinutes { get; set; } = 120;
    public string? PasswordHash { get; set; }
    public string? PasswordSalt { get; set; }
    public string CookieSecret { get; set; } = "";
    /// <summary>Install new versions from GitHub overnight (around 3 AM).</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Also install test versions (GitHub pre-releases). Turning it off goes back to the newest regular version.</summary>
    public bool TestVersions { get; set; }
    /// <summary>Show the Slideshows section (beta). Not set yet: on if slideshows were already built here.</summary>
    public bool? SlideshowsBeta { get; set; }
    public DateTime? LastUpdateCheckUtc { get; set; }
    public string? LastUpdateResult { get; set; }
    /// <summary>Set after "go back to the last version": don't reinstall this version (or older) automatically.</summary>
    public string? SkipVersion { get; set; }
    /// <summary>The version that ran last time SlideWall started, to notice an update.</summary>
    public string? LastRunVersion { get; set; }
    /// <summary>What changed in the last update, shown at the top of the control page until someone closes it.</summary>
    public WhatsNew? WhatsNew { get; set; }
    /// <summary>Settings for the "Live info" screen (weather, news, scores...).</summary>
    public LiveSettings Live { get; set; } = new();

    /// <summary>Settings this version doesn't know (saved by a newer or test version), kept so switching back and forth loses nothing.</summary>
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public bool IsPaused(DateTime utcNow) => Paused && (ResumeAtUtc == null || utcNow < ResumeAtUtc);
}

/// <summary>Thread-safe owner of the saved settings (state.json) and the deck folders.</summary>
public sealed class Store
{
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    readonly object _gate = new();
    AppState _state;

    public string DataDir { get; }
    public string DecksDir { get; }
    string StatePath => Path.Combine(DataDir, "state.json");

    /// <summary>Raised (on the calling thread) after any change is saved.</summary>
    public event Action? Changed;

    Store(string dataDir, AppState state)
    {
        DataDir = dataDir;
        DecksDir = Path.Combine(dataDir, "decks");
        _state = state;
    }

    public static Store Load(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(dataDir, "decks"));
        var path = Path.Combine(dataDir, "state.json");
        AppState? state = TryRead(path) ?? TryRead(path + ".bak");
        if (state == null && File.Exists(path)) Log.Error("state.json could not be read; starting with empty settings");
        state ??= new AppState();
        state.Live.AddNewNewsKinds();
        var store = new Store(dataDir, state);
        if (string.IsNullOrEmpty(state.CookieSecret))
            store.Update(s => s.CookieSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        return store;
    }

    static AppState? TryRead(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(path)) : null; }
        catch (Exception ex) { Log.Error($"Could not read {path}", ex); return null; }
    }

    /// <summary>A private copy of the current state, safe to read on any thread.</summary>
    public AppState Snapshot()
    {
        lock (_gate) return JsonSerializer.Deserialize<AppState>(JsonSerializer.Serialize(_state))!;
    }

    public void Update(Action<AppState> change)
    {
        lock (_gate)
        {
            change(_state);
            Save();
        }
        try { Changed?.Invoke(); } catch (Exception ex) { Log.Error("Change handler failed", ex); }
    }

    void Save()
    {
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOpts));
        if (File.Exists(StatePath)) File.Copy(StatePath, StatePath + ".bak", true);
        File.Move(tmp, StatePath, true);
    }

    /// <summary>Replaces all settings at once (restoring a backup). The caller restarts the program afterwards.</summary>
    public void Replace(AppState state)
    {
        lock (_gate) { _state = state; Save(); }
    }

    public string DeckDir(string id) => Path.Combine(DecksDir, id);
    public string SlidesDir(string id, int version) => Path.Combine(DeckDir(id), "v" + version);
    public string SlidePath(string id, int version, int number) => Path.Combine(SlidesDir(id, version), $"{number:D3}.png");
    public string ThumbPath(string id, int version, int number) => Path.Combine(SlidesDir(id, version), "thumbs", $"{number:D3}.jpg");

    // ---- password / login cookie ----

    public static (string hash, string salt) HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    public bool CheckPassword(string password)
    {
        var s = Snapshot();
        if (s.PasswordHash == null || s.PasswordSalt == null) return false;
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(s.PasswordSalt), 100_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(s.PasswordHash));
    }

    public string MakeAuthCookie(TimeSpan lifetime)
    {
        var expires = DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds().ToString();
        return expires + "." + Sign(expires);
    }

    public bool CheckAuthCookie(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        var parts = value.Split('.');
        if (parts.Length != 2 || !long.TryParse(parts[0], out var exp)) return false;
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return false;
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(Sign(parts[0])), System.Text.Encoding.ASCII.GetBytes(parts[1]));
    }

    string Sign(string text)
    {
        string secret;
        lock (_gate) secret = _state.CookieSecret;
        var mac = HMACSHA256.HashData(Convert.FromBase64String(secret), System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

public static class Playback
{
    /// <summary>
    /// Which slide (0-based) a deck should be on right now. Based on the clock, so every monitor
    /// showing the same deck flips in sync, and a restart picks up where it would have been.
    /// </summary>
    public static int SlideIndex(Deck deck, DateTime utcNow)
    {
        if (deck.SlideCount <= 0) return -1;
        long seconds = Math.Max(1, deck.Seconds);
        long tick = new DateTimeOffset(utcNow, TimeSpan.Zero).ToUnixTimeSeconds() / seconds;
        return (int)(tick % deck.SlideCount);
    }
}
