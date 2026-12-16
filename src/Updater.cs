using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SlideWall;

/// <summary>
/// Keeps SlideWall up to date from the GitHub releases of this project.
/// Checks once a night around 3 AM (or when someone presses "Check for updates" on the control page),
/// downloads the new version, makes sure it starts on this PC, swaps the program file and restarts.
/// Windows lets a running program's file be renamed, so the swap is: SlideWall.exe -> SlideWall.exe.previous,
/// new file -> SlideWall.exe. If the restart itself fails, the every-minute scheduled task starts the new file.
/// </summary>
public sealed class Updater
{
    public const string DefaultRepo = "slippinjimmy0/slidewall";
    const string ExeName = "SlideWall.exe";
    const int SelfTestExitCode = 42;

    readonly Store _store;
    readonly Converter _converter;
    readonly string _repo;
    readonly Action _restart;
    readonly string _workDir;
    readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>This program's version, including a test version's "-beta.N" (from the informational version the build stamps).</summary>
    public static SemVer Current { get; } =
        SemVer.TryParse(Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion, out var v) ? v
        : SemVer.From(Assembly.GetExecutingAssembly().GetName().Version);
    public static string CurrentText => Current.ToString();
    public bool Busy => _gate.CurrentCount == 0;

    public Updater(Store store, Converter converter, string? repo, Action restart)
    {
        _store = store;
        _converter = converter;
        _repo = string.IsNullOrWhiteSpace(repo) ? DefaultRepo : repo;
        _restart = restart;
        _workDir = Path.Combine(store.DataDir, "updates");
    }

    public void Start()
    {
        CleanUp();
        NoteNewVersion();
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(TimeSpan.FromMinutes(10));
                try
                {
                    var s = _store.Snapshot();
                    var now = DateTime.Now;
                    bool due = s.AutoUpdate && now.Hour == 3
                               && (s.LastUpdateCheckUtc == null || DateTime.UtcNow - s.LastUpdateCheckUtc > TimeSpan.FromHours(20));
                    if (due) CheckAndInstallAsync("nightly check").GetAwaiter().GetResult();
                }
                catch (Exception ex) { Log.Error("Update check failed", ex); }
            }
        }) { IsBackground = true, Name = "Updater" }.Start();
    }

    /// <summary>Looks for a newer release and installs it. Returns a short message for the control page.</summary>
    public async Task<string> CheckAndInstallAsync(string reason)
    {
        if (!await _gate.WaitAsync(0)) return "An update check is already running.";
        try
        {
            string result = await RunAsync(reason);
            _store.Update(s => { s.LastUpdateCheckUtc = DateTime.UtcNow; s.LastUpdateResult = result; });
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            string result = "Update check failed: " + ex.Message;
            _store.Update(s => { s.LastUpdateCheckUtc = DateTime.UtcNow; s.LastUpdateResult = result; });
            return result;
        }
        finally { _gate.Release(); }
    }

    async Task<string> RunAsync(string reason)
    {
        Log.Info($"Checking for updates ({reason}); this is version {CurrentText}");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"SlideWall/{CurrentText}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        // Regular versions only, unless this PC gets test versions too. Test versions are GitHub "pre-releases".
        bool beta = _store.Snapshot().TestVersions;
        using var resp = await http.GetAsync($"https://api.github.com/repos/{_repo}/releases?per_page=50");
        if (resp.StatusCode == HttpStatusCode.NotFound)   // the repository is gone or private: say so, don't look up to date
            return $"Couldn't check for updates: the download page wasn't found (github.com/{_repo}).";
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var newest = doc.RootElement.EnumerateArray()
            .Where(r => !(r.TryGetProperty("draft", out var d) && d.GetBoolean()))
            .Where(r => beta || !(r.TryGetProperty("prerelease", out var p) && p.GetBoolean()))
            .Select(r => (Release: r, Ok: SemVer.TryParse(r.GetProperty("tag_name").GetString(), out var v), V: v))
            .Where(x => x.Ok && (beta || !x.V.IsBeta))
            .OrderByDescending(x => x.V).FirstOrDefault();
        if (!newest.Ok) return $"Up to date (version {CurrentText}). No releases published yet.";
        var root = newest.Release;
        var latest = newest.V;
        string versionText = latest.ToString();

        // A test version and this PC is back on regular versions: go back to the newest regular one, even though it's older.
        bool leavingBeta = !beta && Current.IsBeta && latest != Current;
        if (latest.CompareTo(Current) <= 0 && !leavingBeta)
            return $"Up to date (version {CurrentText}{(Current.IsBeta ? ", a test version" : "")}).";
        if (!leavingBeta && SemVer.TryParse(_store.Snapshot().SkipVersion, out var skip) && latest.CompareTo(skip) <= 0)
            return $"Staying on version {CurrentText}: version {versionText} was undone on this PC. The next newer version will install as usual.";

        string assetName = $"SlideWall-app-{versionText}.zip";
        var asset = root.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("name").GetString() == assetName);
        if (asset.ValueKind != JsonValueKind.Object) return $"Version {versionText} is out, but its download ({assetName}) isn't ready yet.";
        string url = asset.GetProperty("browser_download_url").GetString()!;
        string? digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;

        // Download and unpack
        Directory.CreateDirectory(_workDir);
        string zipPath = Path.Combine(_workDir, assetName);
        string unpacked = Path.Combine(_workDir, versionText);
        Log.Info($"Downloading version {versionText}");
        // A stalled download must not hold up updates until the next restart: give up if nothing arrives for
        // 2 minutes or it takes longer than 45, and try again at the next check.
        string? slow = null;
        using (var dl = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            dl.EnsureSuccessStatusCode();
            await using var src = await dl.Content.ReadAsStreamAsync();
            await using var dst = File.Create(zipPath);
            var buf = new byte[81920];
            var started = DateTime.UtcNow;
            while (true)
            {
                int n;
                using (var stall = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                {
                    try { n = await src.ReadAsync(buf, stall.Token); }
                    catch (OperationCanceledException) { slow = "stopped arriving"; break; }
                }
                if (n == 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n));
                if (DateTime.UtcNow - started > TimeSpan.FromMinutes(45)) { slow = "was too slow"; break; }
            }
        }
        if (slow != null)
        {
            try { File.Delete(zipPath); } catch { }
            Log.Info($"Download of version {versionText} {slow}");
            return $"The download of version {versionText} {slow}. It will try again next time.";
        }

        if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            string actual;
            await using (var f = File.OpenRead(zipPath)) actual = Convert.ToHexString(await SHA256.HashDataAsync(f));
            if (!actual.Equals(digest[7..], StringComparison.OrdinalIgnoreCase))
                return $"Version {versionText} downloaded damaged (checksum mismatch). It will try again next time.";
        }

        if (Directory.Exists(unpacked)) Directory.Delete(unpacked, true);
        ZipFile.ExtractToDirectory(zipPath, unpacked);
        string newExe = Path.Combine(unpacked, ExeName);
        if (!File.Exists(newExe)) return $"Version {versionText} download didn't contain {ExeName}.";

        // Make sure the new version actually starts on this PC before switching to it.
        using (var test = Process.Start(new ProcessStartInfo(newExe, "--self-test") { UseShellExecute = false, CreateNoWindow = true })!)
        {
            if (!test.WaitForExit(60_000)) { try { test.Kill(); } catch { } return $"Version {versionText} didn't start properly here, so it wasn't installed."; }
            if (test.ExitCode != SelfTestExitCode) return $"Version {versionText} didn't start properly here (code {test.ExitCode}), so it wasn't installed.";
        }

        // Don't swap in the middle of converting a slideshow.
        for (int i = 0; i < 90 && _converter.CurrentDeckId != null; i++) await Task.Delay(TimeSpan.FromSeconds(10));

        string installDir = AppContext.BaseDirectory;
        string currentExe = CurrentExe;
        string previous = currentExe + ".previous";
        string staged = currentExe + ".new";

        File.Copy(newExe, staged, true);
        foreach (var file in Directory.GetFiles(unpacked, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(unpacked, file);
            if (rel.Equals(ExeName, StringComparison.OrdinalIgnoreCase)) continue;
            string target = Path.Combine(installDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        if (File.Exists(previous)) File.Delete(previous);
        File.Move(currentExe, previous);   // allowed while running
        File.Move(staged, currentExe);

        string msg = leavingBeta ? $"Went from test version {CurrentText} back to the regular version {versionText}. Restarting."
                                 : $"Updated from {CurrentText} to {versionText}. Restarting.";
        Log.Info(msg);
        _store.Update(s => { s.LastUpdateCheckUtc = DateTime.UtcNow; s.LastUpdateResult = $"Updated to version {versionText}."; });
        _ = Task.Delay(1500).ContinueWith(_ => _restart());
        return msg;
    }

    string CurrentExe => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExeName);

    /// <summary>
    /// After an update, fetches the notes of every release since the version that ran before and keeps them for the
    /// "What's new" box on the control page. Going back to an older version clears the box instead.
    /// </summary>
    void NoteNewVersion()
    {
        var s = _store.Snapshot();
        string? lastText = s.LastRunVersion ?? PreviousVersionText;   // the first version with this: the one kept from before the update
        if (!SemVer.TryParse(lastText, out var last) || last == Current)
        {
            if (s.LastRunVersion != CurrentText) _store.Update(x => x.LastRunVersion = CurrentText);
            return;
        }
        if (last.CompareTo(Current) > 0)
        {
            _store.Update(x => { x.LastRunVersion = CurrentText; x.WhatsNew = null; });
            return;
        }
        // Not closed since an earlier update: keep listing from where that one started.
        string from = s.WhatsNew != null && SemVer.TryParse(s.WhatsNew.From, out var f) && f.CompareTo(last) < 0 ? s.WhatsNew.From : last.ToString();
        _ = Task.Run(async () =>
        {
            List<ReleaseNote>? notes = null;
            for (int attempt = 0; attempt < 12 && notes == null; attempt++)   // the network may not be up yet right after a restart
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromMinutes(5));
                try { notes = await ReleaseNotesAsync(SemVer.Parse(from)); }
                catch (Exception ex) { Log.Info($"Couldn't fetch what's new in {CurrentText} yet: {ex.Message}"); }
            }
            _store.Update(x =>
            {
                x.LastRunVersion = CurrentText;
                x.WhatsNew = new WhatsNew { From = from, To = CurrentText, Notes = notes ?? new() };
            });
            Log.Info($"Updated from {from} to {CurrentText}; {notes?.Count ?? 0} release notes for the control page");
        });
    }

    /// <summary>Notes of the releases after <paramref name="from"/> up to this version, newest first.</summary>
    async Task<List<ReleaseNote>> ReleaseNotesAsync(SemVer from)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"SlideWall/{CurrentText}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        var list = new List<ReleaseNote>();
        for (int page = 1; page <= 3; page++)
        {
            using var resp = await http.GetAsync($"https://api.github.com/repos/{_repo}/releases?per_page=50&page={page}");
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            int count = 0;
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                count++;
                if (r.TryGetProperty("draft", out var dr) && dr.GetBoolean()) continue;
                if (!SemVer.TryParse(r.GetProperty("tag_name").GetString(), out var v) || v.CompareTo(from) <= 0 || v.CompareTo(Current) > 0) continue;
                if (v.IsBeta && !Current.IsBeta) continue;   // on regular versions, the test versions' notes are covered by the regular one's
                string body = r.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
                body = string.Join("\n", body.Replace("\r", "").Split('\n')
                    .Where(l => !l.TrimStart().StartsWith("**Full Changelog**", StringComparison.OrdinalIgnoreCase))).Trim();
                DateTime? date = r.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTime(out var pd) ? pd : null;
                list.Add(new ReleaseNote { Version = v.ToString(), Date = date, Body = body });
            }
            if (count < 50) break;
        }
        return list.OrderByDescending(n => SemVer.Parse(n.Version)).ToList();
    }

    /// <summary>The version kept from before the last update, if any.</summary>
    public string? PreviousVersionText
    {
        get
        {
            try
            {
                string prev = CurrentExe + ".previous";
                if (!File.Exists(prev)) return null;
                var info = FileVersionInfo.GetVersionInfo(prev);
                return SemVer.TryParse(info.ProductVersion, out var v) || SemVer.TryParse(info.FileVersion, out v) ? v.ToString() : null;
            }
            catch { return null; }
        }
    }

    /// <summary>Puts the previous version back and restarts. The undone version won't be reinstalled automatically.</summary>
    public async Task<string> RollBackAsync()
    {
        if (!await _gate.WaitAsync(0)) return "An update is running right now. Try again in a few minutes.";
        try
        {
            string? prevText = PreviousVersionText;
            if (prevText == null) return "There's no earlier version on this PC to go back to.";
            for (int i = 0; i < 90 && _converter.CurrentDeckId != null; i++) await Task.Delay(TimeSpan.FromSeconds(10));

            string current = CurrentExe, previous = current + ".previous", swap = current + ".swap";
            if (File.Exists(swap)) File.Delete(swap);
            File.Move(current, swap);       // allowed while running
            try { File.Move(previous, current); }
            catch { File.Move(swap, current); throw; }   // never leave the folder without a SlideWall.exe
            File.Move(swap, previous);      // keep the undone version, so this can be undone too

            string msg = $"Went back from version {CurrentText} to {prevText}. Restarting.";
            Log.Info(msg);
            _store.Update(s =>
            {
                s.SkipVersion = CurrentText;
                s.LastUpdateResult = $"Went back to version {prevText}. Version {CurrentText} won't be reinstalled; the next newer version will.";
                s.LastUpdateCheckUtc = DateTime.UtcNow;
            });
            _ = Task.Delay(1500).ContinueWith(_ => _restart());
            return msg;
        }
        catch (Exception ex)
        {
            Log.Error("Going back to the previous version failed", ex);
            return "Couldn't go back: " + ex.Message;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Called with --self-test: proves the program loads on this PC without touching anything.</summary>
    public static int SelfTest() => SelfTestExitCode;

    void CleanUp()
    {
        try
        {
            if (Directory.Exists(_workDir)) Directory.Delete(_workDir, true);
            string staged = (Environment.ProcessPath ?? "") + ".new";
            if (File.Exists(staged)) File.Delete(staged);
        }
        catch (Exception ex) { Log.Error("Couldn't tidy the updates folder", ex); }
    }

}

/// <summary>
/// A version number like 1.0.34, or a test version like 1.1.0-beta.2 (which comes before 1.1.0 and after 1.0.x).
/// Anything after a "+" (the build's commit id) is ignored.
/// </summary>
public readonly record struct SemVer(int Major, int Minor, int Patch, int? Beta) : IComparable<SemVer>
{
    static readonly System.Text.RegularExpressions.Regex Rx =
        new(@"^[vV]?(\d+)\.(\d+)(?:\.(\d+))?(?:\.\d+)?(?:-[A-Za-z]+\.?(\d+))?(?:\+.*)?$");

    public bool IsBeta => Beta != null;

    public static bool TryParse(string? s, out SemVer v)
    {
        v = default;
        var m = Rx.Match((s ?? "").Trim());
        if (!m.Success) return false;
        v = new SemVer(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0, m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : null);
        return true;
    }

    public static SemVer Parse(string s) => TryParse(s, out var v) ? v : throw new FormatException($"Not a version: {s}");
    public static SemVer From(Version? v) => v == null ? default : new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0), null);

    public int CompareTo(SemVer o)
    {
        int c = Major.CompareTo(o.Major);
        if (c == 0) c = Minor.CompareTo(o.Minor);
        if (c == 0) c = Patch.CompareTo(o.Patch);
        if (c == 0) c = (Beta ?? int.MaxValue).CompareTo(o.Beta ?? int.MaxValue);   // 1.1.0-beta.N comes before 1.1.0
        return c;
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Beta is int b ? $"-beta.{b}" : "");
}
