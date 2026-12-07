using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SlideWall;

/// <summary>
/// Notices when the last run ended without shutting down properly (crash, power loss, killed) and writes
/// what Windows knows about it into our log. A "running" file is kept while the program runs and touched
/// every minute; a clean exit removes it. If it's still there at startup, the last run didn't end cleanly.
/// </summary>
public static class CrashCheck
{
    static string? _marker;
    static Timer? _touch;

    public static void Start(string dataDir)
    {
        _marker = Path.Combine(dataDir, "running.txt");
        DateTime? lastAliveUtc = null;
        try
        {
            if (File.Exists(_marker))
                lastAliveUtc = DateTime.TryParse(File.ReadAllText(_marker).Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : File.GetLastWriteTimeUtc(_marker);
        }
        catch { /* best effort */ }

        Touch();
        _touch = new Timer(_ => Touch(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        if (lastAliveUtc is { } last) Task.Run(() => Report(last));
    }

    /// <summary>Call right before any deliberate exit or restart.</summary>
    public static void MarkCleanExit()
    {
        try
        {
            _touch?.Dispose();
            if (_marker != null && File.Exists(_marker)) File.Delete(_marker);
        }
        catch { /* best effort */ }
    }

    static void Touch()
    {
        try { if (_marker != null) File.WriteAllText(_marker, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)); }
        catch { /* best effort */ }
    }

    static void Report(DateTime lastAliveUtc)
    {
        try
        {
            var lastLocal = lastAliveUtc.ToLocalTime();
            var bootLocal = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            // Look a little before the last "still alive" stamp, since it's only written once a minute.
            var since = lastAliveUtc - TimeSpan.FromMinutes(2);

            if (bootLocal > lastLocal)
            {
                var found = Events("System", since,
                    "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or (Provider[@Name='EventLog'] and EventID=6008) or (Provider[@Name='User32'] and EventID=1074)");
                Log.Error($"The PC restarted while SlideWall was running (SlideWall was last running at {lastLocal:g}; PC started at {bootLocal:g})."
                          + (found.Count > 0 ? " What Windows recorded:\n" + string.Join("\n", found)
                                             : " Windows recorded no reason, which usually means the power was cut or the PC was switched off at the button."));
                return;
            }

            var crashes = Events("Application", since,
                "(Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='.NET Runtime'] and EventID=1026) or (Provider[@Name='Application Hang'] and EventID=1002)",
                mustMention: "SlideWall");
            Log.Error($"SlideWall stopped unexpectedly last time (it was last running at {lastLocal:g})."
                      + (crashes.Count > 0 ? " What Windows recorded:\n" + string.Join("\n", crashes)
                                           : " Windows recorded no crash, so it was probably ended on purpose (Task Manager, a reinstall) or the PC lost power."));
        }
        catch (Exception ex) { Log.Error("Couldn't check how the last run ended", ex); }
    }

    static List<string> Events(string logName, DateTime sinceUtc, string filter, string? mustMention = null)
    {
        var results = new List<string>();
        long ms = Math.Max(0, (long)(DateTime.UtcNow - sinceUtc).TotalMilliseconds);
        var query = new EventLogQuery(logName, PathType.LogName,
            $"*[System[({filter}) and TimeCreated[timediff(@SystemTime) <= {ms}]]]");
        using var reader = new EventLogReader(query);
        for (EventRecord? rec = reader.ReadEvent(); rec != null && results.Count < 5; rec = reader.ReadEvent())
        {
            using (rec)
            {
                string text;
                try { text = rec.FormatDescription() ?? ""; } catch { text = ""; }
                if (text == "") text = $"(event {rec.Id}, no description)";
                if (mustMention != null && !text.Contains(mustMention, StringComparison.OrdinalIgnoreCase)) continue;
                if (text.Length > 2000) text = text[..2000] + "…";
                results.Add($"  [{rec.TimeCreated:g}] {rec.ProviderName} {rec.Id}: {text.Trim()}");
            }
        }
        return results;
    }
}
