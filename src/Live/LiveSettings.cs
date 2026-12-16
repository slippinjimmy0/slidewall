using System;
using System.Collections.Generic;
using System.Linq;

namespace SlideWall;

/// <summary>Everything the "Live info" screen needs. Saved in state.json on the display PC only.</summary>
public sealed class LiveSettings
{
    /// <summary>Choosing this id for a screen (instead of a slideshow id) shows the Live info cards.</summary>
    public const string ScreenId = "live";

    public string Zip { get; set; } = "";
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    /// <summary>"City, ST" for the zip code.</summary>
    public string Place { get; set; } = "";

    public int SecondsPerCard { get; set; } = 12;
    /// <summary>The order cards come around in (card keys; any not listed follow in the standard order).</summary>
    public List<string> CardOrder { get; set; } = new();
    /// <summary>Cards that get their own time on screen, in seconds (the rest use SecondsPerCard).</summary>
    public Dictionary<string, int> CardSeconds { get; set; } = new();
    /// <summary>Font set for the cards and the scrolling message: standard, modern, friendly, bold, classic.</summary>
    public string Font { get; set; } = "standard";
    public static readonly string[] Fonts = { "standard", "modern", "friendly", "bold", "classic" };

    /// <summary>Card keys in the order they come around.</summary>
    public List<string> OrderedCardKeys()
    {
        var known = LiveCards.All.Select(c => c.Key).ToList();
        return CardOrder.Where(known.Contains).Distinct().Concat(known.Where(k => !CardOrder.Contains(k))).ToList();
    }

    /// <summary>How long a card stays on screen.</summary>
    public int SecondsFor(string card) =>
        Math.Clamp(CardSeconds.TryGetValue(card, out var s) && s > 0 ? s : SecondsPerCard, 5, 300);
    /// <summary>Color theme for the cards (a key from Themes.All, or "logo").</summary>
    public string Theme { get; set; } = "light";
    /// <summary>Theme to switch to between sunset and sunrise ("" = don't switch).</summary>
    public string NightTheme { get; set; } = "";
    /// <summary>Card background: glow, plain, gradient, dots, rings or aurora.</summary>
    public string Background { get; set; } = "glow";
    public static readonly string[] Backgrounds = { "glow", "plain", "gradient", "dots", "rings", "aurora" };
    /// <summary>Text size on the cards: normal, large or xlarge.</summary>
    public string TextSize { get; set; } = "normal";
    /// <summary>Clock card: digital or analog face; times in 12 or 24 hours everywhere.</summary>
    public string ClockFace { get; set; } = "digital";
    public bool Clock24 { get; set; }
    /// <summary>Company logo (a file in the data folder, uploaded on the control page) and whether it shows on the cards.</summary>
    public string LogoFile { get; set; } = "";
    public bool LogoOnCards { get; set; }
    /// <summary>How bright the logo is overall (0 dark … 1 light), to show it in one color when it would disappear into the theme.</summary>
    public double LogoBrightness { get; set; } = .5;
    /// <summary>A dark theme made from the logo's colors (null if the logo has no real color).</summary>
    public Palette? LogoPalette { get; set; }
    /// <summary>Scrolling message look: theme, accent, dark or light; size small/normal/large; speed slow/normal/fast.</summary>
    public string TickerStyle { get; set; } = "theme";
    public string TickerSize { get; set; } = "normal";
    public string TickerSpeed { get; set; } = "normal";
    public double TickerBandShare => TickerSize switch { "small" => .062, "large" => .088, _ => .075 };
    public double TickerCrossSeconds => TickerSpeed switch { "slow" => 15, "fast" => 8, _ => 11 };
    /// <summary>Optional accent color (#rrggbb) that overrides the theme's.</summary>
    /// <summary>Retired (each theme uses its own highlight color). Kept so old settings files still load; always empty.</summary>
    public string Accent { get => ""; set { } }
    /// <summary>Card key to on/off. Cards missing here use their default.</summary>
    public Dictionary<string, bool> Cards { get; set; } = new();

    public List<FollowedTeam> Teams { get; set; } = new();
    public List<NewsFeed> LocalNews { get; set; } = new();
    /// <summary>Stories on the local sites that aren't about the area (most local TV sites mix in national news):
    /// "first" puts the local ones first, "only" leaves the others out, "all" mixes everything as it comes.</summary>
    public string LocalNewsFocus { get; set; } = "first";
    /// <summary>Kinds of soft story left off both news cards (keys from StoryKinds.All: shopping, howto, entertainment...).</summary>
    public List<string> NewsSkip { get; set; } = StoryKinds.All.Where(k => k.SkipByDefault).Select(k => k.Key).ToList();
    /// <summary>The kinds in the list when the settings were last loaded, so a kind added later that's left out by
    /// default is left out on screens set up before it existed too. Missing in older settings files.</summary>
    public List<string>? NewsKindsSeen { get; set; }
    /// <summary>Settings this version doesn't know (saved by a newer or test version), kept so switching back and forth loses nothing.</summary>
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }

    /// <summary>Leaves out new kinds of soft story that are left out by default (run when the settings load).</summary>
    public void AddNewNewsKinds()
    {
        var seen = NewsKindsSeen ?? new() { "shopping", "howto", "entertainment", "lifestyle", "opinion", "sports" };   // the first list (1.0.31)
        foreach (var k in StoryKinds.All)
            if (k.SkipByDefault && !seen.Contains(k.Key) && !NewsSkip.Contains(k.Key)) NewsSkip.Add(k.Key);
        NewsKindsSeen = StoryKinds.All.Select(k => k.Key).ToList();
    }

    public bool BuiltInQuotes { get; set; } = true;
    /// <summary>One per line: "Quote — Author" (the author part is optional).</summary>
    public List<string> MyQuotes { get; set; } = new();

    public List<Countdown> Countdowns { get; set; } = new();
    /// <summary>Things happening on a day (a party, holiday store hours, an offer), shown on the Coming up card with the teams' games.</summary>
    public List<UpcomingEvent> Events { get; set; } = new();
    public List<Celebration> Celebrations { get; set; } = new();

    public string TickerText { get; set; } = "";
    public bool TickerOn { get; set; }
    /// <summary>True: the message runs along the bottom of every screen. False: only on Live info screens.</summary>
    public bool TickerEverywhere { get; set; } = true;

    /// <summary>During a weather warning for this area, show it on every screen (not just Live info screens).</summary>
    public bool AlertTakeover { get; set; } = true;

    /// <summary>Weather cards get a background that matches the sky (sunny, night, rain, snow...).</summary>
    public bool WeatherBackgrounds { get; set; } = true;
    public bool NewsSummaries { get; set; } = true;
    /// <summary>Words or phrases that keep a story off the news cards (checked in the headline and summary).</summary>
    public List<string> NewsBlocked { get; set; } = new();
    /// <summary>Free TomTom developer key for the Traffic card (traffic speeds and incidents). Empty = no Traffic card.</summary>
    public string TrafficKey { get; set; } = "";
    /// <summary>Traffic map: "tomtom" (TomTom's street map) or "simple" (the plain Radar-style map: counties, highways and towns).</summary>
    public string TrafficMapStyle { get; set; } = "tomtom";
    /// <summary>Radar map zoom from the control page, in quarter steps (0 = the usual view, about 450 miles across; + is closer).</summary>
    public int RadarZoomSteps { get; set; }
    /// <summary>Shade the built-up parts of towns on the plain map (Radar / simple Traffic map).</summary>
    public bool RadarShade { get; set; } = true;
    public bool TrafficShade { get; set; } = true;
    /// <summary>Route number signs on the simple Traffic map's highways (off: just the lines).</summary>
    public bool TrafficSigns { get; set; }
    /// <summary>Radar map nudges, in steps of 5% of the screen: +X shows more to the east, +Y more to the south.</summary>
    public int RadarMoveX { get; set; }
    public int RadarMoveY { get; set; }
    /// <summary>Meters per pixel of the Radar card's map (1920×1080).</summary>
    public double RadarRes => 380 / Math.Pow(2, RadarZoomSteps / 4.0);
    /// <summary>Middle of the Radar card's map in web-Mercator meters (home, moved by the arrows). Keep in step with live.html.</summary>
    public (double X, double Y)? RadarCenter
    {
        get
        {
            if (Lat is not double la || Lon is not double lo) return null;
            const double R = 6378137;
            double x = lo * Math.PI / 180 * R, y = Math.Log(Math.Tan(Math.PI / 4 + la * Math.PI / 360)) * R;
            return (x + RadarMoveX * 0.05 * 1920 * RadarRes, y - RadarMoveY * 0.05 * 1080 * RadarRes);
        }
    }
    /// <summary>The company's own locations (stores, offices), marked on the Radar and Traffic maps. Kept only in this PC's settings.</summary>
    public List<MyPlace> Places { get; set; } = new();
    public bool PlacesOnRadar { get; set; } = true;
    public bool PlacesOnTraffic { get; set; } = true;
    /// <summary>"dot" (a small marker in the highlight color) or "logo" (the uploaded company logo).</summary>
    public string PlaceMarker { get; set; } = "dot";
    public bool PlaceNames { get; set; }
    /// <summary>"metro" (zoom 10, about 90 × 60 miles of map: a whole metro area) or "close" (zoom 11, half that).</summary>
    public string TrafficArea { get; set; } = "metro";
    /// <summary>"all" colors every main road by speed; "slow" colors only the roads slower than normal.</summary>
    public string TrafficRoads { get; set; } = "all";
    /// <summary>Width of TomTom's traffic color lines: 10 is TomTom's normal, up to 20.</summary>
    public int TrafficLineWidth { get; set; } = 10;
    /// <summary>Map zoom from the control page's −/+ buttons, in quarter steps (0 = not set: from TrafficArea).
    /// 10 shows a whole metro area, 11 half as far each way. In-between steps scale TomTom's tiles a little.</summary>
    public double TrafficZoomLevel { get; set; }
    public double TrafficZoom => TrafficZoomLevel > 0 ? Math.Clamp(TrafficZoomLevel, 9, 12.5) : TrafficArea == "close" ? 11 : 10;
    /// <summary>The incident list box: "right", "left" or "none" (map only); "small", "medium" or "large"; how many items.</summary>
    public string TrafficList { get; set; } = "right";
    public string TrafficListSize { get; set; } = "medium";
    public int TrafficListCount { get; set; } = 4;
    /// <summary>"theme" (light map on light themes, dark on dark), "light" or "dark".</summary>
    public string TrafficMapTone { get; set; } = "theme";
    public bool TrafficLegend { get; set; } = true;
    public bool TrafficHomeDot { get; set; } = true;
    /// <summary>Width of the list box as a share of the card, plus its margins (keep in step with live.html).</summary>
    public double TrafficPanelShare => TrafficList == "none" ? 0 : (TrafficListSize switch { "small" => 23, "large" => 34, _ => 28 } + 5) / 100.0;
    /// <summary>The part of the card the map shows clearly, beside the list box (0–1 across).</summary>
    public (double X0, double X1) TrafficVisible => TrafficList == "left" ? (TrafficPanelShare, 1) : (0, 1 - TrafficPanelShare);
    /// <summary>Map nudges from the control page's arrows, in steps of 5% of the screen: +X shows more to the east, +Y more to the south.</summary>
    /// <summary>List road closures on the Traffic card (most are small streets and overnight work, so off by default).</summary>
    public bool TrafficClosures { get; set; }
    public int TrafficMoveX { get; set; }
    public int TrafficMoveY { get; set; }
    /// <summary>Where home sits on the Traffic card (0–1 across and down). By default a third of the way across (the list is on
    /// the right) and above the middle (the scrolling message covers the bottom).</summary>
    public double TrafficHomeX => (TrafficVisible.X0 + TrafficVisible.X1) / 2 - 0.05 * TrafficMoveX;   // the middle of the map area
    public double TrafficHomeY => 0.37 - 0.05 * TrafficMoveY;

    /// <summary>True if the story mentions a blocked word (whole words; "crash" also catches crashes, crashed, crashing).</summary>
    public bool IsBlocked(string title, string summary)
    {
        if (NewsBlocked.Count == 0) return false;
        string text = title + " " + summary;
        foreach (var w in NewsBlocked)
            if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![\p{L}\p{N}])" + System.Text.RegularExpressions.Regex.Escape(w.Trim()) + @"(s|es|ed|d|ing)?(?![\p{L}\p{N}])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
        return false;
    }
    public bool RadarOnlyWhenWeather { get; set; }
    /// <summary>Weather icon set: emoji (Windows' own), meteocons, fluent (3D) or flat.</summary>
    public string Icons { get; set; } = "meteocons";
    /// <summary>Which national news sources to mix on the National news card (keys from NationalNews.All).</summary>
    public List<string> NationalSources { get; set; } = new() { "npr" };
    /// <summary>Stock symbols for the Stocks card, in order.</summary>
    public List<string> Tickers { get; set; } = new() { "AAPL", "MSFT", "NVDA", "AMZN", "GOOGL", "META", "TSLA", "JPM" };

    public bool IsOn(string card) => Cards.TryGetValue(card, out var on) ? on : LiveCards.All.First(c => c.Key == card).OnByDefault;
}

public sealed class FollowedTeam
{
    /// <summary>ESPN sport/league path, e.g. "basketball/nba".</summary>
    public string League { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Abbrev { get; set; } = "";
    public string Logo { get; set; } = "";
    public string Color { get; set; } = "";
}

public sealed class NewsFeed
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed class Countdown
{
    public string Title { get; set; } = "";
    /// <summary>yyyy-MM-dd</summary>
    public string Date { get; set; } = "";
}

public sealed class UpcomingEvent
{
    /// <summary>yyyy-MM-dd</summary>
    public string Date { get; set; } = "";
    /// <summary>One or more lines; each shows as its own line on the card.</summary>
    public string Text { get; set; } = "";
}

public sealed class Celebration
{
    public string Name { get; set; } = "";
    /// <summary>"birthday" or "anniversary"</summary>
    public string Kind { get; set; } = "birthday";
    public int Month { get; set; }
    public int Day { get; set; }
    /// <summary>Optional: start year for work anniversaries ("5 years").</summary>
    public int? Year { get; set; }
}

public sealed record NewsSource(string Key, string Name, string Url, string Kind);

/// <summary>National news feeds that can be ticked on the control page (all free RSS, checked working Dec 2026).</summary>
public static class NationalNews
{
    public static readonly NewsSource[] All =
    {
        new("npr", "NPR", "https://feeds.npr.org/1001/rss.xml", "General news"),
        new("abc", "ABC News", "https://abcnews.go.com/abcnews/topstories", "General news"),
        new("cbs", "CBS News", "https://www.cbsnews.com/latest/rss/main", "General news"),
        new("nbc", "NBC News", "https://feeds.nbcnews.com/nbcnews/public/news", "General news"),
        new("fox", "Fox News", "https://moxie.foxnews.com/google-publisher/latest.xml", "General news"),
        new("pbs", "PBS NewsHour", "https://www.pbs.org/newshour/feeds/rss/headlines", "General news"),
        new("nyt", "New York Times", "https://rss.nytimes.com/services/xml/rss/nyt/HomePage.xml", "General news"),
        new("wapo", "Washington Post", "https://feeds.washingtonpost.com/rss/national", "General news"),
        new("newsweek", "Newsweek", "https://www.newsweek.com/rss", "General news"),
        new("bbc", "BBC (US news)", "https://feeds.bbci.co.uk/news/world/us_and_canada/rss.xml", "General news"),
        new("bbcworld", "BBC (world news)", "https://feeds.bbci.co.uk/news/world/rss.xml", "World news"),
        new("hill", "The Hill", "https://thehill.com/news/feed/", "Politics"),
        new("axios", "Axios", "https://api.axios.com/feed/", "Politics and business"),
        new("cnbc", "CNBC", "https://www.cnbc.com/id/100003114/device/rss/rss.html", "Business"),
        new("wsj", "Wall Street Journal", "https://feeds.content.dowjones.io/public/rss/RSSUSnews", "Business and US news"),
        new("bloomberg", "Bloomberg", "https://feeds.bloomberg.com/markets/news.rss", "Markets"),
    };
}

public sealed record LiveCard(string Key, string Title, string Description, bool OnByDefault);

public static class LiveCards
{
    /// <summary>Every card, in the order they're shown.</summary>
    public static readonly LiveCard[] All =
    {
        new("clock", "Clock", "Big time and date", true),
        new("weather", "Weather now", "Current conditions and the next few hours", true),
        new("forecast", "7-day forecast", "The week ahead", true),
        new("radar", "Radar", "Animated rain and storm radar for the last hour around you", true),
        new("alerts", "Weather alerts", "Watches and warnings for your area (only shows when there are any)", true),
        new("news", "National news", "Top headlines from the national sources you tick below", true),
        new("localnews", "Local news", "Headlines from the local news sites you add below", true),
        new("scores", "Scores", "Recent and live scores for your teams", true),
        new("schedule", "Coming up", "Your events and your teams' games, day by day", true),
        new("markets", "Markets", "S&P 500, Dow and Nasdaq for the day (about 15 minutes delayed)", true),
        new("stocks", "Stocks", "The stock tickers you pick below (about 15 minutes delayed)", true),
        new("quote", "Quote of the day", "A new quote every day", true),
        new("traffic", "Traffic", "Traffic speeds, crashes and closures around you (needs a free TomTom key)", false),
        new("history", "On this day", "A few things that happened on today's date (from Wikipedia)", true),
        new("countdowns", "Countdowns", "Days left until the events you add", false),
        new("celebrations", "Birthdays & anniversaries", "Shows during the week of each one", false),
    };
}

/// <summary>One of the company's own locations: a name, the address as typed, and where it is.</summary>
public sealed class MyPlace
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public double Lat { get; set; }
    public double Lon { get; set; }
}

/// <summary>Sports leagues offered in the team picker (ESPN paths).</summary>
public static class LiveLeagues
{
    public static readonly (string Path, string Name)[] All =
    {
        ("football/nfl", "NFL"),
        ("basketball/nba", "NBA"),
        ("baseball/mlb", "MLB"),
        ("hockey/nhl", "NHL"),
        ("basketball/wnba", "WNBA"),
        ("football/college-football", "College football"),
        ("basketball/mens-college-basketball", "Men's college basketball"),
        ("basketball/womens-college-basketball", "Women's college basketball"),
        ("baseball/college-baseball", "College baseball"),
        ("soccer/usa.1", "MLS"),
    };

    public static bool IsKnown(string path) => All.Any(l => l.Path == path);
}
