using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace SlideWall;

/// <summary>Simple daily-rolling file log plus an in-memory buffer the web page can show.</summary>
public static class Log
{
    const int KeepLines = 300, KeepChanges = 400;
    static readonly object Gate = new();
    static readonly LinkedList<string> RecentLines = new();
    static readonly LinkedList<string> ChangeLines = new();   // just the changes people made, kept longer

    /// <summary>Lines from before changes had their own level that were still changes someone made.</summary>
    static readonly System.Text.RegularExpressions.Regex OldChange = new(
        @"^\S+ \S+ INFO\s+(Uploaded |New version uploaded|Deleted |Paused |Resumed \((?!pause time)|Signed in from|Control page password|Company logo|Live info location set|Traffic key|Locations saved|Restored a backup|Restart requested|Going back to the previous|Update check requested)");
    static string? _dir;

    public static string? Dir => _dir;
    public static DateTime? LastErrorLocal { get; private set; }
    public static string? LastError { get; private set; }

    public static void Init(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var f in Directory.GetFiles(dir, "slidewall-*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
        }
        catch { /* best effort */ }

        // Reload the end of the newest log files so the control page still shows what happened before a restart.
        try
        {
            var lines = new List<string>();
            foreach (var f in Directory.GetFiles(dir, "slidewall-*.log").OrderByDescending(f => f).Take(2).Reverse())
                lines.AddRange(ReadShared(f));
            lock (Gate)
                foreach (var l in lines.TakeLast(KeepLines)) RecentLines.AddLast(l);
        }
        catch { /* best effort */ }

        // The changes go back further: everything still on disk (14 days).
        try
        {
            var changes = new List<string>();
            foreach (var f in Directory.GetFiles(dir, "slidewall-*.log").OrderBy(f => f))
                changes.AddRange(ReadShared(f).Where(IsChange));
            lock (Gate)
                foreach (var l in changes.TakeLast(KeepChanges)) ChangeLines.AddLast(l);
        }
        catch { /* best effort */ }
    }

    public static void Info(string message) => Write("INFO ", message);

    /// <summary>A change someone made (what, and from which computer); these are what the Activity log shows first.</summary>
    public static void Change(string message) => Write("CHANGE", message);

    static bool IsChange(string line) => line.Length > 20 && (line.AsSpan(20).StartsWith("CHANGE") || OldChange.IsMatch(line));

    public static void Error(string message, Exception? ex = null)
    {
        LastErrorLocal = DateTime.Now;
        LastError = message;
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
    }

    public static IReadOnlyList<string> Recent()
    {
        lock (Gate) return RecentLines.ToList();
    }

    public static IReadOnlyList<string> RecentChanges()
    {
        lock (Gate) return ChangeLines.ToList();
    }

    /// <summary>All log files (up to 14 days) zipped, for the "Download logs" button.</summary>
    public static byte[] ZipAll()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            if (_dir != null)
                lock (Gate)
                    foreach (var f in Directory.GetFiles(_dir, "*.log"))
                    {
                        var entry = zip.CreateEntry(Path.GetFileName(f), CompressionLevel.Optimal);
                        using var dst = entry.Open();
                        using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        src.CopyTo(dst);
                    }
        }
        return ms.ToArray();
    }

    static IEnumerable<string> ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs);
        var all = new List<string>();
        string? line;
        while ((line = r.ReadLine()) != null) all.Add(line);
        return all;
    }

    static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}";
        lock (Gate)
        {
            RecentLines.AddLast(line);
            while (RecentLines.Count > KeepLines) RecentLines.RemoveFirst();
            if (level == "CHANGE")
            {
                ChangeLines.AddLast(line);
                while (ChangeLines.Count > KeepChanges) ChangeLines.RemoveFirst();
            }
            if (_dir == null) return;
            try { File.AppendAllText(Path.Combine(_dir, $"slidewall-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine); }
            catch { /* never let logging crash the app */ }
        }
    }
}

/// <summary>Sends the web server's own warnings and errors (e.g. a page request that blew up) into our log.</summary>
public sealed class LogBridge : Microsoft.Extensions.Logging.ILoggerProvider
{
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string category) => new Logger(category);
    public void Dispose() { }

    sealed class Logger(string category) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => level >= Microsoft.Extensions.Logging.LogLevel.Warning;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
            Exception? ex, Func<TState, Exception?, string> format)
        {
            if (!IsEnabled(level)) return;
            string msg = $"Web server ({category.Split('.').Last()}): {format(state, ex)}";
            if (level >= Microsoft.Extensions.Logging.LogLevel.Error) SlideWall.Log.Error(msg, ex);
            else SlideWall.Log.Info("WARN " + msg);
        }
    }
}
