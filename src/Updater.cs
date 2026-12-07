using System;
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

    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
    public static string CurrentText => Current.ToString(3);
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

        using var resp = await http.GetAsync($"https://api.github.com/repos/{_repo}/releases/latest");
        if (resp.StatusCode == HttpStatusCode.NotFound) return $"Up to date (version {CurrentText}). No releases published yet.";
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        string versionText = tag.TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out var latest)) return $"Couldn't read the latest release number ('{tag}').";
        if (Normalize(latest) <= Normalize(Current)) return $"Up to date (version {CurrentText}).";
        if (Version.TryParse(_store.Snapshot().SkipVersion, out var skip) && Normalize(latest) <= Normalize(skip))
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
        await using (var src = await http.GetStreamAsync(url))
        await using (var dst = File.Create(zipPath))
            await src.CopyToAsync(dst);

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

        string msg = $"Updated from {CurrentText} to {versionText}. Restarting.";
        Log.Info(msg);
        _store.Update(s => { s.LastUpdateCheckUtc = DateTime.UtcNow; s.LastUpdateResult = $"Updated to version {versionText}."; });
        _ = Task.Delay(1500).ContinueWith(_ => _restart());
        return msg;
    }

    string CurrentExe => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExeName);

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
                return Version.TryParse(info.FileVersion, out var v) ? Normalize(v).ToString(3) : null;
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

    static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));
}
