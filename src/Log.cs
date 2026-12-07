using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SlideWall;

/// <summary>Simple daily-rolling file log plus an in-memory buffer the web page can show.</summary>
public static class Log
{
    static readonly object Gate = new();
    static readonly LinkedList<string> RecentLines = new();
    static string? _dir;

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
    }

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    public static IReadOnlyList<string> Recent()
    {
        lock (Gate) return RecentLines.ToList();
    }

    static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}";
        lock (Gate)
        {
            RecentLines.AddLast(line);
            while (RecentLines.Count > 300) RecentLines.RemoveFirst();
            if (_dir == null) return;
            try { File.AppendAllText(Path.Combine(_dir, $"slidewall-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine); }
            catch { /* never let logging crash the app */ }
        }
    }
}
