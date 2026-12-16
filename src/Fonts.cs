using System;
using System.Linq;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Windows.Media;

namespace SlideWall;

/// <summary>The built-in fonts (SIL Open Font License; see web/fonts/README.txt).</summary>
public static class Fonts
{
    static readonly ConcurrentDictionary<string, byte[]?> _bytes = new();
    static readonly ConcurrentDictionary<string, FontFamily> _families = new();

    /// <summary>A built-in font file's bytes (null if there's no such file).</summary>
    public static byte[]? Bytes(string file) => _bytes.GetOrAdd(file.ToLowerInvariant(), f =>
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.Equals("fonts/" + f, StringComparison.OrdinalIgnoreCase));
        if (name == null) return null;
        using var st = asm.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        st.CopyTo(ms);
        return ms.ToArray();
    });

    /// <summary>
    /// The font for the scrolling message in a Live info font set. Windows needs it as a file,
    /// so it's copied into the data folder once.
    /// </summary>
    public static FontFamily Ticker(string set, string dataDir) => _families.GetOrAdd(set, s =>
    {
        var fallback = new FontFamily("Segoe UI");
        if (s is not ("modern" or "friendly" or "bold" or "classic")) return fallback;
        try
        {
            // Write all four at once: Windows remembers a font folder's contents after first use.
            var dir = Path.Combine(dataDir, "fonts");
            Directory.CreateDirectory(dir);
            foreach (var set in new[] { "modern", "friendly", "bold", "classic" })
            {
                var path = Path.Combine(dir, $"ticker-{set}.ttf");
                var b = Bytes($"ticker-{set}.ttf");
                if (b != null && (!File.Exists(path) || new FileInfo(path).Length != b.Length)) File.WriteAllBytes(path, b);
            }
            if (!File.Exists(Path.Combine(dir, $"ticker-{s}.ttf"))) return fallback;
            string family = "SlideWall Ticker " + char.ToUpperInvariant(s[0]) + s[1..];
            // Name the file itself, not just the folder, so the right one is always used.
            return new FontFamily(new Uri(dir + Path.DirectorySeparatorChar), $"./ticker-{s}.ttf#{family}");
        }
        catch (Exception ex) { Log.Error("Couldn't load the ticker font", ex); return fallback; }
    });
}
