using System;
using System.Collections.Generic;
using System.Linq;

namespace SlideWall;

/// <summary>A color theme for the Live info cards and the scrolling message.</summary>
public sealed record Palette(string Key, string Name, bool Light, string Bg1, string Bg2, string Ink, string Muted, string Soft, string Accent, string TickerBg)
{
    /// <summary>The CSS variables live.html uses.</summary>
    public Dictionary<string, string> Vars(string accentOverride)
    {
        var v = new Dictionary<string, string>
        {
            ["--bg1"] = Bg1, ["--bg2"] = Bg2, ["--ink"] = Ink, ["--muted"] = Muted, ["--soft"] = Soft,
            ["--accent"] = string.IsNullOrEmpty(accentOverride) ? Accent : accentOverride,
        };
        if (Light)
        {
            v["--line"] = "rgba(20,33,61,.12)"; v["--tile"] = "rgba(255,255,255,.85)"; v["--blue"] = "#1d6fd6";
            v["--good"] = "#15803d"; v["--bad"] = "#dc2626"; v["--chip"] = "rgba(20,33,61,.1)"; v["--pat"] = "rgba(20,33,61,.07)";
        }
        else
        {
            v["--line"] = "rgba(255,255,255,.12)"; v["--tile"] = "rgba(255,255,255,.07)"; v["--blue"] = "#5fb3ff";
            v["--good"] = "#4ade80"; v["--bad"] = "#f87171"; v["--chip"] = "rgba(255,255,255,.15)"; v["--pat"] = "rgba(255,255,255,.05)";
        }
        return v;
    }
}

public static class Themes
{
    public static readonly Palette[] All =
    {
        // Light
        new("light",    "Light",          true,  "#e9eef5", "#ffffff", "#14213d", "#5b6b82", "#33435c", "#ff671b", "#ffffff"),
        new("sand",     "Sand",           true,  "#f1eadd", "#fffaf1", "#2b2118", "#75644f", "#4a3b2c", "#b45309", "#fffaf1"),
        new("sky",      "Sky",            true,  "#dfeefa", "#ffffff", "#0f2742", "#52708f", "#24405f", "#0369a1", "#ffffff"),
        new("mint",     "Mint",           true,  "#e2f2ea", "#ffffff", "#10291f", "#4f6f62", "#23463a", "#047857", "#ffffff"),
        // Dark
        new("navy",     "Navy",           false, "#0b1a33", "#13294f", "#f4f7fb", "#a9b8cf", "#d5deeb", "#f5a524", "#0c1628"),
        new("charcoal", "Charcoal",       false, "#111317", "#262a31", "#f4f7fb", "#a3aab5", "#d6dae0", "#ff671b", "#111317"),
        new("midnight", "Midnight black", false, "#000000", "#141414", "#f5f5f5", "#a1a1aa", "#d4d4d8", "#38bdf8", "#000000"),
        new("slate",    "Slate teal",     false, "#0e1b1f", "#1f3b41", "#f2f7f7", "#9fb8bb", "#d3e3e4", "#2dd4bf", "#0e1b1f"),
        new("ocean",    "Ocean",          false, "#031c2b", "#0a3a55", "#f2f8fb", "#9cc1d3", "#d2e7f0", "#ffb547", "#031c2b"),
        new("forest",   "Forest green",   false, "#0b1d15", "#18392a", "#f4f7fb", "#a7c0b3", "#d5e5dc", "#f2c14e", "#0b1d15"),
        new("burgundy", "Burgundy",       false, "#1f0a10", "#461523", "#f4f7fb", "#c9a9b2", "#ecd8de", "#f2c14e", "#1f0a10"),
        new("plum",     "Plum",           false, "#170b22", "#34194b", "#f7f2fb", "#bba7cc", "#e3d8ee", "#f9a8d4", "#170b22"),
        new("espresso", "Espresso",       false, "#17110d", "#35281e", "#faf6f2", "#c2b2a3", "#e8ddd2", "#f59e0b", "#17110d"),
    };

    public const string Logo = "logo";

    public static bool IsKnown(string key, LiveSettings l) => All.Any(p => p.Key == key) || (key == Logo && l.LogoPalette != null);

    public static Palette Get(LiveSettings l, string key) =>
        key == Logo && l.LogoPalette != null ? l.LogoPalette : All.FirstOrDefault(p => p.Key == key) ?? All[0];

    /// <summary>The theme in use right now: the night theme between sunset and sunrise, if one is picked.</summary>
    public static string KeyNow(LiveSettings l, DateTime utcNow) =>
        l.NightTheme != "" && IsKnown(l.NightTheme, l) && IsNight(l, utcNow) ? l.NightTheme : l.Theme;

    public static Palette Now(LiveSettings l, DateTime utcNow) => Get(l, KeyNow(l, utcNow));

    public static bool IsNight(LiveSettings l, DateTime utcNow)
    {
        if (l.Lat is double lat && l.Lon is double lon && SunTimes(lat, lon, DateTime.Today) is { } sun)
            return utcNow < sun.Rise || utcNow > sun.Set;
        var h = utcNow.ToLocalTime().Hour;   // no location yet: 7 PM to 7 AM
        return h < 7 || h >= 19;
    }

    /// <summary>Sunrise and sunset in UTC for a local date (the NOAA/SunCalc formulas, same as live.html).</summary>
    public static (DateTime Rise, DateTime Set)? SunTimes(double lat, double lon, DateTime localDate)
    {
        const double rad = Math.PI / 180, J1970 = 2440588, J2000 = 2451545, e = rad * 23.4397;
        var noon = new DateTimeOffset(localDate.Date.AddHours(12), TimeZoneInfo.Local.GetUtcOffset(localDate.Date.AddHours(12)));
        double d = noon.ToUnixTimeMilliseconds() / 86400000.0 - 0.5 + J1970 - J2000;
        double lw = rad * -lon, phi = rad * lat;
        double n = Math.Round(d - 0.0009 - lw / (2 * Math.PI));
        double ds = 0.0009 + lw / (2 * Math.PI) + n;
        double M = rad * (357.5291 + 0.98560028 * ds);
        double C = rad * (1.9148 * Math.Sin(M) + 0.02 * Math.Sin(2 * M) + 0.0003 * Math.Sin(3 * M));
        double L = M + C + rad * 102.9372 + Math.PI;
        double dec = Math.Asin(Math.Sin(e) * Math.Sin(L));
        double jNoon = J2000 + ds + 0.0053 * Math.Sin(M) - 0.0069 * Math.Sin(2 * L);
        double cosW = (Math.Sin(rad * -0.833) - Math.Sin(phi) * Math.Sin(dec)) / (Math.Cos(phi) * Math.Cos(dec));
        if (Math.Abs(cosW) > 1) return null;
        double w = Math.Acos(cosW);
        double jSet = J2000 + 0.0009 + (w + lw) / (2 * Math.PI) + n + 0.0053 * Math.Sin(M) - 0.0069 * Math.Sin(2 * L);
        DateTime FromJ(double j) => DateTimeOffset.FromUnixTimeMilliseconds((long)((j + 0.5 - J1970) * 86400000)).UtcDateTime;
        return (FromJ(jNoon - (jSet - jNoon)), FromJ(jSet));
    }

    /// <summary>Colors for the scrolling message: background, text, top line.</summary>
    public static (string Bg, string Ink, string Line) Ticker(LiveSettings l, DateTime utcNow)
    {
        var p = Now(l, utcNow);
        string accent = string.IsNullOrEmpty(l.Accent) ? p.Accent : l.Accent;
        return l.TickerStyle switch
        {
            "accent" => (accent, Luminance(accent) > .45 ? "#111827" : "#ffffff", accent),
            "dark" => ("#0a0a0a", "#ffffff", accent),
            "light" => ("#ffffff", "#111827", accent),
            _ => (p.TickerBg, p.Ink, accent),
        };
    }

    // ---------- a theme from the company logo ----------

    /// <summary>Picks the logo's main color and builds a dark theme around it. Also says whether the logo itself is mostly dark or mostly light.</summary>
    public static (Palette? Palette, double Brightness) FromLogo(byte[] image)
    {
        using var ms = new System.IO.MemoryStream(image);
        var frame = System.Windows.Media.Imaging.BitmapFrame.Create(ms, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        System.Windows.Media.Imaging.BitmapSource src = frame;
        double scale = Math.Min(1, 160.0 / Math.Max(frame.PixelWidth, frame.PixelHeight));
        if (scale < 1) src = new System.Windows.Media.Imaging.TransformedBitmap(frame, new System.Windows.Media.ScaleTransform(scale, scale));
        var bgra = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        var px = new byte[w * h * 4];
        bgra.CopyPixels(px, w * 4, 0);

        var bins = new double[24];            // hue buckets, weighted by how colorful each pixel is
        var best = new (double S, double L, double Weight)[24];
        double lumSum = 0; int opaque = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i + 3] < 128) continue;
            double b = px[i] / 255.0, g = px[i + 1] / 255.0, r = px[i + 2] / 255.0;
            opaque++; lumSum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
            var (hue, sat, lig) = ToHsl(r, g, b);
            if (sat < .25 || lig < .12 || lig > .92) continue;   // grays, black, white: not the brand color
            int bin = (int)(hue / 15) % 24;
            double weight = sat * (1 - Math.Abs(lig - .5));
            bins[bin] += weight;
            if (weight > best[bin].Weight) best[bin] = (sat, lig, weight);
        }
        double brightness = opaque == 0 ? .5 : lumSum / opaque;
        int top = Array.IndexOf(bins, bins.Max());
        if (bins[top] < opaque * .01 || opaque == 0) return (null, brightness);   // no real color in it (black and white logo)

        double hueMain = top * 15 + 7.5, satMain = Math.Clamp(best[top].S, .35, 1);
        // A second color for the highlight: the next strongest hue at least 60° away, else a light version of the main one.
        int second = Enumerable.Range(0, 24).Where(b => bins[b] > bins[top] * .15 && Math.Min(Math.Abs(b - top), 24 - Math.Abs(b - top)) >= 4)
            .OrderByDescending(b => bins[b]).DefaultIfEmpty(-1).First();
        string accent = second >= 0
            ? Hex(second * 15 + 7.5, Math.Clamp(best[second].S, .55, 1), Math.Clamp(best[second].L, .55, .68))
            : Hex(hueMain, Math.Clamp(satMain, .6, 1), .62);
        var palette = new Palette(Logo, "From your logo", false,
            Bg1: Hex(hueMain, Math.Min(satMain, .55), .085),
            Bg2: Hex(hueMain, Math.Min(satMain, .5), .19),
            Ink: "#f6f7f9",
            Muted: Hex(hueMain, .18, .72),
            Soft: Hex(hueMain, .22, .88),
            Accent: accent,
            TickerBg: Hex(hueMain, Math.Min(satMain, .55), .085));
        return (palette, brightness);
    }

    static (double H, double S, double L) ToHsl(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        if (d < 1e-6) return (0, 0, l);
        double s = d / (1 - Math.Abs(2 * l - 1));
        double h = max == r ? 60 * (((g - b) / d) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        return ((h + 360) % 360, s, l);
    }

    static string Hex(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        var (r, g, b) = h < 60 ? (c, x, 0.0) : h < 120 ? (x, c, 0.0) : h < 180 ? (0.0, c, x) : h < 240 ? (0.0, x, c) : h < 300 ? (x, 0.0, c) : (c, 0.0, x);
        return $"#{(int)Math.Round((r + m) * 255):x2}{(int)Math.Round((g + m) * 255):x2}{(int)Math.Round((b + m) * 255):x2}";
    }

    static double Luminance(string hex)
    {
        try
        {
            int v = Convert.ToInt32(hex.TrimStart('#'), 16);
            return (0.2126 * (v >> 16 & 255) + 0.7152 * (v >> 8 & 255) + 0.0722 * (v & 255)) / 255;
        }
        catch { return .5; }
    }
}
