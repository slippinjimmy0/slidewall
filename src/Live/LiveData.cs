using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace SlideWall;

/// <summary>
/// Fetches the Live info data in the background and keeps the last good copy of each kind, so a
/// network hiccup shows slightly old data instead of a blank card. All sources are free and need no account:
/// weather and alerts from the US National Weather Service, headlines from RSS feeds, and scores from
/// ESPN's public scoreboard data (unofficial: if ESPN changes it, only the sports cards stop).
/// </summary>
public sealed class LiveData
{
    static readonly HttpClient Http = MakeClient();

    readonly Store _store;
    readonly object _gate = new();
    WeatherInfo? _weather;
    List<AlertInfo> _alerts = new();
    List<Headline> _news = new(), _localNews = new();
    List<GameInfo> _games = new();
    List<HistoryItem> _history = new();
    List<Quote> _indices = new(), _stocks = new();
    DateTime _marketsAt;
    bool _marketOpen;
    string _tickersKey = "";
    string _historyDay = "";
    List<MapPlace> _mapPlaces = new(), _trafficPlaces = new(), _radarCities = new();
    string _mapKey = "", _mapTriedKey = "", _trafficPlacesKey = "", _trafficPlacesTried = "";
    DateTime _trafficPlacesAt;
    DateTime _mapTriedAt;
    DateTime _weatherAt, _alertsAt, _newsAt, _sportsAt, _scoreboardAt, _historyTriedAt;
    string _locationKey = "", _teamsKey = "", _feedsKey = "";
    string? _forecastUrl, _hourlyUrl, _stationsUrl;
    List<string> _stations = new();
    readonly SemaphoreSlim _kick = new(0);

    /// <summary>Bumped whenever any data changes, so pictures of the cards are redrawn.</summary>
    public int Version { get; private set; }

    public LiveData(Store store) => _store = store;

    // The Census map service usually answers in a fraction of a second but sometimes takes 30+ seconds.
    static readonly HttpClient SlowHttp = MakeClient(75);

    static HttpClient MakeClient(int seconds = 25)
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(seconds) };
        // The weather service asks every program to identify itself.
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"SlideWall/{Updater.CurrentText} (+https://github.com/{Updater.DefaultRepo})");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/geo+json, application/json, application/rss+xml, application/xml, text/xml, */*");
        return h;
    }

    public void Start()
    {
        new Thread(() =>
        {
            while (true)
            {
                try { RefreshAsync().GetAwaiter().GetResult(); }
                catch (Exception ex) { Log.Error("Live info refresh failed", ex); }
                _kick.Wait(TimeSpan.FromSeconds(30));
            }
        }) { IsBackground = true, Name = "Live info" }.Start();
    }

    /// <summary>Fetch again soon (after settings change).</summary>
    /// <summary>Settings changed: redraw the cards and fetch anything new right away.</summary>
    public void Kick() { Changed(); TrafficVersion++; if (_kick.CurrentCount == 0) _kick.Release(); }

    /// <summary>Bumped only when the traffic data or the settings change, so the Traffic card (about 40 map pictures from
    /// TomTom each time) isn't redrawn just because the weather or news changed.</summary>
    public int TrafficVersion { get; private set; }

    /// <summary>How often to ask TomTom for traffic (local time). TomTom's free plan allows 2,500 incident checks a MONTH,
    /// so: every 8 minutes at weekday rush hours, 30 in the daytime, 45 on weekend days, 2 hours overnight.
    /// About 76 a weekday and 27 a weekend day: roughly 1,900 a month.</summary>
    public static TimeSpan TrafficEvery(DateTime local)
    {
        double h = local.Hour + local.Minute / 60.0;
        bool weekday = local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        if (h < 5 || h >= 22) return TimeSpan.FromMinutes(120);                                  // night
        if (!weekday) return TimeSpan.FromMinutes(45);
        if ((h >= 6 && h < 9.5) || (h >= 15.5 && h < 19)) return TimeSpan.FromMinutes(8);      // rush hours
        return TimeSpan.FromMinutes(30);
    }

    // ---- this month's TomTom use, counted here so the free plan never runs out ----
    public const int TrafficCheckLimit = 2500, TrafficTileLimit = 200_000;
    const int CheckStop = 2350, TileStop = 185_000;   // stop a little short, for the control page's previews and key checks
    sealed class TrafficUse { public string Month { get; set; } = ""; public int Checks { get; set; } public int Tiles { get; set; } }
    TrafficUse? _use;
    string UsePath => System.IO.Path.Combine(_store.DataDir, "traffic-usage.json");
    TrafficUse Use()
    {
        string month = DateTime.Now.ToString("yyyy-MM");
        if (_use == null)
            try { _use = System.Text.Json.JsonSerializer.Deserialize<TrafficUse>(System.IO.File.ReadAllText(UsePath)); } catch { }
        if (_use == null || _use.Month != month) _use = new TrafficUse { Month = month };
        return _use;
    }
    void SaveUse() { try { System.IO.File.WriteAllText(UsePath, System.Text.Json.JsonSerializer.Serialize(_use)); } catch { } }
    /// <summary>This month's counts: traffic checks and map pictures (each kind: road map and speeds).</summary>
    public (int Checks, int Tiles) TrafficUsage { get { lock (_gate) { var u = Use(); return (u.Checks, u.Tiles); } } }
    /// <summary>True once this month's use is close to TomTom's free limits: the Traffic card waits until the 1st.</summary>
    public bool TrafficPaused { get { var (c, t) = TrafficUsage; return c >= CheckStop || t >= TileStop; } }
    /// <summary>Called each time the Traffic card is drawn: counts the map pictures it loaded (each tile has a road map and a speeds layer).</summary>
    public void CountTrafficDraw(LiveSettings live)
    {
        if (live.Lat is not double la || live.Lon is not double lo) return;
        int n = TrafficTiles(la, lo, live.TrafficZoom, live.TrafficHomeX, live.TrafficHomeY);
        lock (_gate) { Use().Tiles += n; SaveUse(); }
    }
    /// <summary>How many 512-pixel tiles cover the card (same sums as live.html).</summary>
    public static int TrafficTiles(double lat, double lon, double zoom, double homeX, double homeY)
    {
        int tz = (int)Math.Round(zoom); double sc = Math.Pow(2, zoom - tz);   // TomTom's zoom level, and how much its tiles are scaled
        double world = 512 * Math.Pow(2, tz);
        double gx = (lon + 180) / 360 * world, gy = (1 - Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360)) / Math.PI) / 2 * world;
        double left = gx - 1920 * homeX / sc, top = gy - 1080 * homeY / sc, w = 1920 / sc, h = 1080 / sc;
        int cols = (int)(Math.Floor((left + w - 1) / 512) - Math.Floor(left / 512) + 1), rows = (int)(Math.Floor((top + h - 1) / 512) - Math.Floor(top / 512) + 1);
        return cols * rows;
    }

    /// <summary>Is anyone using Live info? If not, nothing is fetched.</summary>
    static bool InUse(AppState s) =>
        s.Assignments.Values.Any(v => v == LiveSettings.ScreenId) || (s.Live.AlertTakeover && s.Live.Lat != null) || s.Live.TickerOn;

    async Task RefreshAsync()
    {
        var s = _store.Snapshot();
        if (!InUse(s)) return;
        var live = s.Live;
        var now = DateTime.UtcNow;

        // Night theme: when sunset or sunrise switches it, the cards need drawing again.
        var themeNow = Themes.KeyNow(live, now);
        if (_themeNow != null && themeNow != _themeNow) { Log.Info($"Theme switched to {Themes.Get(live, themeNow).Name} for the {(Themes.IsNight(live, now) ? "night" : "day")}"); Changed(); TrafficVersion++; }
        _themeNow = themeNow;

        string loc = live.Lat is { } la && live.Lon is { } lo ? $"{la:0.####},{lo:0.####}" : "";
        if (loc != _locationKey)
        {
            _locationKey = loc; _forecastUrl = _hourlyUrl = _stationsUrl = null; _stations.Clear();
            _weatherAt = _alertsAt = default;
            lock (_gate) { _weather = null; _alerts = new(); }
            Changed();
        }
        if (loc != "")
        {
            if (now - _alertsAt > TimeSpan.FromMinutes(2)) await Try("weather alerts", async () => { await FetchAlerts(loc); _alertsAt = now; });
            bool wantWeather = live.IsOn("weather") || live.IsOn("forecast") || live.IsOn("clock");
            if (wantWeather && now - _weatherAt > TimeSpan.FromMinutes(10)) await Try("weather", async () => { await FetchWeather(loc); _weatherAt = now; });
        }

        string feeds = string.Join("|", live.LocalNews.Select(f => f.Url).Concat(live.NationalSources)) + "|" + live.LocalNewsFocus + "|" + string.Join(",", live.NewsSkip) + "|" + live.Place + "|" + live.IsOn("news") + live.IsOn("localnews");
        if (feeds != _feedsKey) { _feedsKey = feeds; _newsAt = default; }
        if ((live.IsOn("news") || live.IsOn("localnews")) && now - _newsAt > TimeSpan.FromMinutes(15))
        {
            await Try("news", FetchNews);
            _newsAt = now;
        }

        string radarArea = live.RadarCenter is { } rc0 ? $"{rc0.X:F0},{rc0.Y:F0},{live.RadarRes:F1}" : "";
        if (radarArea != _rainArea) { _rainArea = radarArea; _rainAt = default; }   // moved or zoomed: check the new area now
        if (live.IsOn("radar") && live.RadarOnlyWhenWeather && live.RadarCenter is { } rc && now - _rainAt > TimeSpan.FromMinutes(5))
        {
            _rainAt = now;
            await Try("radar check", () => MeasureRain(rc.X, rc.Y, live.RadarRes));
        }

        // Town names for the Radar map (urban areas), fetched again when the map is moved or zoomed.
        string mapKey = radarArea;
        if (live.IsOn("radar") && mapKey != "" && mapKey != _mapKey && (mapKey != _mapTriedKey || now - _mapTriedAt > TimeSpan.FromMinutes(3)))
        {
            _mapTriedAt = now; _mapTriedKey = mapKey;
            var c = live.RadarCenter!.Value; double r = live.RadarRes;
            await Try("radar map towns", async () =>
            {
                var list = await FetchMapPlaces(88, c.X, c.Y, r);
                var cities = await FetchMapPlaces(28, c.X, c.Y, r);   // so towns with a store get their own names
                lock (_gate) { _mapPlaces = list; _radarCities = cities; }
                _mapKey = mapKey; Changed();
            });
        }

        // Traffic: crashes, closures and slowdowns while the card is on: every 3 minutes at rush hour, 10 in the day, 30 at night.
        string trafficKey = live.IsOn("traffic") && live.TrafficKey != "" && loc != "" ? live.TrafficKey + "|" + loc + "|" + live.TrafficZoom + "|" + live.TrafficMoveX + "," + live.TrafficMoveY + "|" + live.TrafficList + live.TrafficListSize : "";
        if (trafficKey != _trafficKey) { _trafficKey = trafficKey; _trafficAt = default; lock (_gate) _traffic = null; Changed(); TrafficVersion++; }
        if (trafficKey != "" && now - _trafficAt > TrafficEvery(DateTime.Now) - TimeSpan.FromSeconds(20) && !TrafficPaused)
        {
            _trafficAt = now;
            lock (_gate) { Use().Checks++; SaveUse(); }
            await Try("traffic", async () =>
            {
                var list = await FetchTraffic(live.TrafficKey, live.Lat!.Value, live.Lon!.Value, live.TrafficZoom, live.TrafficHomeX, live.TrafficHomeY, live.TrafficVisible.X0, live.TrafficVisible.X1);
                lock (_gate) { _traffic = list; _trafficUpdated = DateTime.UtcNow; }
                Changed(); TrafficVersion++;
            });
        }

        // Town names for the simple Traffic map (cities and towns), for the area the card shows.
        if (trafficKey != "" && live.TrafficMapStyle == "simple" && live.Lat is double tla && live.Lon is double tlo)
        {
            const double R = 6378137;
            double z = live.TrafficZoom, tres = 2 * Math.PI * R / (512 * Math.Pow(2, z));
            double hx = tlo * Math.PI / 180 * R, hy = Math.Log(Math.Tan(Math.PI / 4 + tla * Math.PI / 360)) * R;
            double tcx = hx + (0.5 - live.TrafficHomeX) * 1920 * tres, tcy = hy + (live.TrafficHomeY - 0.5) * 1080 * tres;
            string tkey = $"{tcx:F0},{tcy:F0},{tres:F1}";
            if (tkey != _trafficPlacesKey && (tkey != _trafficPlacesTried || now - _trafficPlacesAt > TimeSpan.FromMinutes(3)))
            {
                _trafficPlacesTried = tkey; _trafficPlacesAt = now;
                await Try("traffic map towns", async () =>
                {
                    var list = await FetchMapPlaces(28, tcx, tcy, tres);
                    lock (_gate) _trafficPlaces = list;
                    _trafficPlacesKey = tkey; Changed(); TrafficVersion++;
                });
            }
        }

        if (live.IsOn("history") && _historyDay != DateTime.Today.ToString("yyyyMMdd") && now - _historyTriedAt > TimeSpan.FromMinutes(30))
        {
            _historyTriedAt = now;
            await Try("this day in history", () => FetchHistory(DateTime.Today));
        }

        // Fetch again right away when the symbols change or the Markets/Stocks cards are turned on.
        string tickers = string.Join(",", live.Tickers) + "|" + live.IsOn("markets") + "|" + live.IsOn("stocks");
        if (tickers != _tickersKey) { _tickersKey = tickers; _marketsAt = default; }
        if ((live.IsOn("markets") || live.IsOn("stocks")) && now - _marketsAt > TimeSpan.FromMinutes(_marketOpen ? 5 : 60))
        {
            _marketsAt = now;
            await Try("stock prices", () => FetchMarkets(live.IsOn("markets"), live.IsOn("stocks") ? live.Tickers : new List<string>()));
        }

        string teams = string.Join("|", live.Teams.Select(t => t.League + "/" + t.Id));
        if (teams != _teamsKey) { _teamsKey = teams; _sportsAt = _scoreboardAt = default; lock (_gate) _games = new(); Changed(); }
        if (live.Teams.Count > 0 && (live.IsOn("scores") || live.IsOn("schedule")))
        {
            if (now - _sportsAt > TimeSpan.FromMinutes(30)) { await Try("team schedules", () => FetchSchedules(live.Teams)); _sportsAt = now; _scoreboardAt = default; }
            bool gameOn;
            lock (_gate) gameOn = _games.Any(g => g.State == "in" || (g.State == "pre" && g.Date < now.AddMinutes(30) && g.Date > now.AddHours(-6)));
            bool playing;
            lock (_gate) playing = _games.Any(g => g.State == "in");
            if (gameOn && now - _scoreboardAt > TimeSpan.FromMinutes(playing ? 1 : 2)) { await Try("live scores", () => FetchScoreboards(live.Teams)); _scoreboardAt = now; }
        }
    }

    // ---------- stocks ----------

    static readonly (string Symbol, string Name)[] Indices = { ("^GSPC", "S&P 500"), ("^DJI", "Dow"), ("^IXIC", "Nasdaq") };

    /// <summary>A stock or index for the day, from Yahoo Finance's public chart feed (unofficial, about 15 minutes delayed, no account).</summary>
    public static async Task<Quote?> LookUpQuote(string symbol)
    {
        using var resp = await Http.GetAsync($"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?range=1d&interval=5m");
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var res = doc.RootElement.GetProperty("chart").GetProperty("result");
        if (res.ValueKind != JsonValueKind.Array || res.GetArrayLength() == 0) return null;
        var r = res[0];
        var m = r.GetProperty("meta");
        double Num(JsonElement e, string name) => e.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : double.NaN;
        double price = Num(m, "regularMarketPrice"), prev = Num(m, "chartPreviousClose");
        if (double.IsNaN(prev)) prev = Num(m, "previousClose");
        if (double.IsNaN(price)) return null;
        var points = new List<double>();
        if (r.TryGetProperty("indicators", out var ind) && ind.GetProperty("quote")[0].TryGetProperty("close", out var closes))
            foreach (var c in closes.EnumerateArray()) if (c.ValueKind == JsonValueKind.Number) points.Add(Math.Round(c.GetDouble(), 2));
        bool open = false;
        if (m.TryGetProperty("currentTradingPeriod", out var tp) && tp.TryGetProperty("regular", out var reg))
        {
            long nowS = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            open = nowS >= reg.GetProperty("start").GetInt64() && nowS < reg.GetProperty("end").GetInt64();
        }
        string name = m.TryGetProperty("shortName", out var sn) ? sn.GetString() ?? "" : "";
        if (name == "" && m.TryGetProperty("longName", out var ln)) name = ln.GetString() ?? "";
        return new Quote
        {
            Symbol = m.TryGetProperty("symbol", out var s) ? s.GetString() ?? symbol : symbol,
            Name = Regex.Replace(name, @",?\s+(Inc\.?|Corporation|Corp\.?|Company|Co\.|Incorporated|Ltd\.?|plc|N\.V\.|Holdings,? Inc\.?)$", "", RegexOptions.IgnoreCase).Trim().TrimEnd('&', ',', ' '),
            Price = Math.Round(price, 2),
            PrevClose = double.IsNaN(prev) ? null : Math.Round(prev, 2),
            AsOf = m.TryGetProperty("regularMarketTime", out var t) && t.TryGetInt64(out var ts) ? DateTimeOffset.FromUnixTimeSeconds(ts) : DateTimeOffset.UtcNow,
            Open = open,
            Points = points,
        };
    }

    async Task FetchMarkets(bool indices, List<string> tickers)
    {
        var idx = new List<Quote>();
        if (indices)
            foreach (var (sym, name) in Indices)
                if (await LookUpQuote(sym) is { } q) { q.Name = name; idx.Add(q); }
        var stocks = new List<Quote>();
        foreach (var sym in tickers)
        {
            try { if (await LookUpQuote(sym) is { } q) stocks.Add(q); }
            catch (Exception ex) { Log.Info($"WARN Live info: couldn't get {sym} ({ex.Message})"); }
        }
        lock (_gate)
        {
            if (idx.Count > 0 || !indices) _indices = idx;
            if (stocks.Count > 0 || tickers.Count == 0) _stocks = stocks;
            _marketOpen = idx.Concat(stocks).Any(q => q.Open);
        }
        Changed();
    }

    // ---------- radar map town names ----------

    /// <summary>
    /// Towns and cities around the radar map, biggest first, from the Census Bureau's public map service
    /// (urban areas; public domain, no account). The card picks which names fit without crowding.
    /// </summary>
    string? _themeNow;

    // ---- is anything on the radar? ----
    DateTime _rainAt;
    double? _rainShare;      // share of the radar map with rain or snow on it right now
    DateTime _rainMeasuredAt;

    /// <summary>Downloads a small copy of the current radar picture (same area as the Radar card) and measures how much of it has rain or snow.</summary>
    string _rainArea = "";

    async Task MeasureRain(double x, double y, double cardRes)
    {
        double res = cardRes * 4; const int W = 480, H = 270;   // the card's area, at a quarter of the size
        string bbox = string.Join(",", new[] { x - W / 2.0 * res, y - H / 2.0 * res, x + W / 2.0 * res, y + H / 2.0 * res }.Select(v => v.ToString("F0", CultureInfo.InvariantCulture)));
        var url = "https://opengeo.ncep.noaa.gov/geoserver/conus/conus_bref_qcd/ows?service=WMS&version=1.3.0&request=GetMap&layers=conus_bref_qcd&styles=&crs=EPSG:3857" +
                  $"&bbox={bbox}&width={W}&height={H}&format=image/png&transparent=true";
        var bytes = await Http.GetByteArrayAsync(url);
        using var ms = new System.IO.MemoryStream(bytes);
        var frame = System.Windows.Media.Imaging.BitmapFrame.Create(ms, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var bgra = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        var px = new byte[w * h * 4];
        bgra.CopyPixels(px, w * 4, 0);
        int wet = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            int b = px[i], g = px[i + 1], r = px[i + 2], alpha = px[i + 3];
            if (alpha <= 40) continue;
            if (b - g > 25 && b - r > 25 && g < 165) continue;   // the faint gray-blue: barely-there echoes that usually don't reach the ground
            wet++;
        }
        double share = (double)wet / (w * h);
        bool before, after;
        lock (_gate) { before = _rainShare >= 0.002; _rainShare = share; _rainMeasuredAt = DateTime.UtcNow; after = share >= 0.002; }
        if (before != after) Log.Info(after ? $"Radar: rain or snow on the map ({share:P1}), showing the Radar card" : "Radar: nothing on the map, skipping the Radar card");
    }

    /// <summary>True when the Radar card is worth showing: some rain or snow on the map, or a weather alert. If the radar couldn't be checked lately, it's shown anyway.</summary>
    public bool RadarHasWeather
    {
        get
        {
            lock (_gate)
            {
                if (_alerts.Count > 0) return true;
                if (_rainShare == null || DateTime.UtcNow - _rainMeasuredAt > TimeSpan.FromMinutes(30)) return true;
                return _rainShare >= 0.002;   // more than a speck (stray echoes) — about a small county's worth
            }
        }
    }

    /// <summary>The cities the saved locations are in ("123 Main St, Norman, OK 73069" -> "norman").</summary>
    static HashSet<string> StoreCities(LiveSettings live) =>
        live.Places.Select(p => p.Address.Split(','))
                   .Where(parts => parts.Length >= 3).Select(parts => parts[^2].Trim().ToLowerInvariant()).ToHashSet();

    /// <summary>Town names for a map, in the order they get a spot: towns with a store first (biggest first), then the
    /// usual list. Big ones (100,000+ people, or the six biggest of the usual list) are drawn bolder.</summary>
    static List<MapPlace> TownNames(List<MapPlace> usual, List<MapPlace> cities, HashSet<string> storeCities)
    {
        var list = new List<MapPlace>(); var seen = new HashSet<string>();
        foreach (var c in cities.Where(c => storeCities.Contains(c.Name.ToLowerInvariant())).OrderByDescending(c => c.Pop))
            if (seen.Add(c.Name.ToLowerInvariant())) list.Add(new MapPlace { Name = c.Name, Lat = c.Lat, Lon = c.Lon, Pop = c.Pop, Big = c.Pop >= 100_000 });
        int i = 0;
        foreach (var u in usual)
        {
            bool big = i++ < 6;
            var key = u.Name.ToLowerInvariant();
            if (!seen.Add(key)) { if (big) list.First(x => x.Name.ToLowerInvariant() == key).Big = true; continue; }
            list.Add(new MapPlace { Name = u.Name, Lat = u.Lat, Lon = u.Lon, Pop = u.Pop, Big = big });
        }
        return list;
    }

    /// <param name="layer">88 = urban areas (for a state-wide map), 28 = incorporated places (cities and towns, for a metro map).</param>
    /// <param name="x">Middle of the map in web-Mercator meters; the map is 1920×1080 at <paramref name="res"/> meters a pixel.</param>
    static async Task<List<MapPlace>> FetchMapPlaces(int layer, double x, double y, double res)
    {
        const double W = 1920, H = 1080;
        string bbox = string.Join(",", new[] { x - W / 2 * res, y - H / 2 * res, x + W / 2 * res, y + H / 2 * res }.Select(v => v.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)));
        // Cities and towns come from the 2020 census map, which has population: biggest first, so Moore beats a
        // spread-out village. Urban areas (state-wide) go by land area.
        bool cities = layer == 28;
        var url = (cities ? "https://tigerweb.geo.census.gov/arcgis/rest/services/TIGERweb/tigerWMS_Census2020/MapServer/26/query"
                          : $"https://tigerweb.geo.census.gov/arcgis/rest/services/TIGERweb/tigerWMS_Current/MapServer/{layer}/query") +
            $"?geometry={bbox}&geometryType=esriGeometryEnvelope&inSR=3857&spatialRel=esriSpatialRelIntersects" +
            $"&outFields=BASENAME,AREALAND,INTPTLAT,INTPTLON{(cities ? ",POP100" : "")}&orderByFields={(cities ? "POP100" : "AREALAND")}%20DESC&resultRecordCount={(cities ? 1000 : 150)}&returnGeometry=false&f=json";
        using var doc = JsonDocument.Parse(await SlowHttp.GetStringAsync(url));
        var list = new List<MapPlace>();
        foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            var a = f.GetProperty("attributes");
            string name = a.GetProperty("BASENAME").GetString() ?? "";
            name = Regex.Replace(name, @",\s*[A-Z]{2}(--[A-Z]{2})*$", "");   // "Sherman--Denison, TX" -> "Sherman--Denison"
            name = name.Split("--")[0].Trim();                               // -> "Sherman"
            if (name == "") continue;
            double Coord(string n) => double.Parse(a.GetProperty(n).GetString() ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            list.Add(new MapPlace { Name = name, Lat = Coord("INTPTLAT"), Lon = Coord("INTPTLON"), Area = a.GetProperty("AREALAND").GetDouble(),
                                    Pop = cities && a.TryGetProperty("POP100", out var pp) && pp.ValueKind == JsonValueKind.Number ? pp.GetDouble() : 0 });
        }
        return list;
    }

    // ---------- on this day ----------

    /// <summary>Things that happened on today's date, from Wikipedia's "On this day" (once a day, no account).</summary>
    async Task FetchHistory(DateTime today)
    {
        using var doc = await GetJson($"https://api.wikimedia.org/feed/v1/wikipedia/en/onthisday/selected/{today:MM}/{today:dd}");
        var items = new List<HistoryItem>();
        foreach (var e in doc.RootElement.GetProperty("selected").EnumerateArray())
        {
            string text = e.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            int year = e.TryGetProperty("year", out var y) && y.TryGetInt32(out var yy) ? yy : 0;
            text = Regex.Replace(text, @"\s*\([^()]*\bpictured\b[^()]*\)", "");   // "(pictured)" notes refer to Wikipedia's photos
            text = Regex.Replace(text, @"\s+", " ").Trim();
            // It's an office wall: leave out the grim ones.
            if (year == 0 || text.Length is < 20 or > 230 || Grim.IsMatch(text)) continue;
            items.Add(new HistoryItem { Year = year, Text = text });
        }
        // A steady pick for the day, oldest first.
        var rnd = new Random(today.DayOfYear + today.Year * 1000);
        var pick = items.OrderBy(_ => rnd.Next()).Take(3).OrderBy(i => i.Year).ToList();
        lock (_gate) { _history = pick; _historyDay = today.ToString("yyyyMMdd"); }
        Changed();
    }

    static readonly Regex Grim = new(
        @"\b(kill|killed|killing|dead|death|deaths|die|died|dies|murder|massacre|shoot|shooting|shot|bomb|bombing|terror|hostage|attack|attacked|crash|crashed|disaster|earthquake|tsunami|genocide|assassinat\w*|execut\w*|war crime|suicide|rape|abuse|explosion|sank|sinking|fire killed|casualties|victims|wounded|injured|slaughter|torture|plague|famine|hijack\w*|riot\w*|lynch\w*|holocaust|nazi\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static async Task Try(string what, Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) { Log.Info($"WARN Live info: couldn't get {what} ({ex.GetType().Name}: {ex.Message}). Keeping the last copy."); }
    }

    void Changed() { lock (_gate) Version++; }

    // ---------- zip code ----------

    /// <summary>Turns a US zip code into a location. Uses zippopotam.us (free, no account).</summary>
    public static async Task<(double lat, double lon, string place)?> LookUpZip(string zip)
    {
        if (!Regex.IsMatch(zip, @"^\d{5}$")) return null;
        using var resp = await Http.GetAsync($"https://api.zippopotam.us/us/{zip}");
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var p = doc.RootElement.GetProperty("places")[0];
        double lat = double.Parse(p.GetProperty("latitude").GetString()!, CultureInfo.InvariantCulture);
        double lon = double.Parse(p.GetProperty("longitude").GetString()!, CultureInfo.InvariantCulture);
        return (lat, lon, $"{p.GetProperty("place name").GetString()}, {p.GetProperty("state abbreviation").GetString()}");
    }

    // ---------- weather (api.weather.gov) ----------

    // ---------- traffic (TomTom) ----------
    string _trafficKey = "";
    DateTime _trafficAt, _trafficUpdated;
    List<TrafficItem>? _traffic;

    /// <summary>The Traffic card's map uses 512-pixel tiles at zoom 10 (about 76 meters a pixel: a whole metro area on a
    /// 1920×1080 card) or 11 (closer in), set on the control page. Keep in step with live.html.</summary>

    /// <summary>The visible map area (west, south, east, north) of the Traffic card: the left part, beside the list.</summary>
    public static (double W, double S, double E, double N) TrafficBox(double lat, double lon, double zoom, double homeX = 0.32, double homeY = 0.37, double x0 = 0, double x1 = 0.64)
    {
        const double R = 6378137;
        double res = 2 * Math.PI * R / (512 * Math.Pow(2, zoom));
        double x = lon * Math.PI / 180 * R, y = Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360)) * R;
        double left = x - 1920 * (homeX - x0) * res, right = x + 1920 * (x1 - homeX) * res;
        double top = y + 1080 * homeY * res, bottom = y - 1080 * (0.91 - homeY) * res;   // down to the scrolling message
        static double Lon(double mx) => mx / R * 180 / Math.PI;
        static double Lat(double my) => (2 * Math.Atan(Math.Exp(my / R)) - Math.PI / 2) * 180 / Math.PI;
        return (Lon(left), Lat(bottom), Lon(right), Lat(top));
    }

    static string TrafficUrl(string key, (double W, double S, double E, double N) b)
    {
        string bbox = string.Join(",", new[] { b.W, b.S, b.E, b.N }.Select(v => v.ToString("F5", CultureInfo.InvariantCulture)));
        string fields = "{incidents{type,geometry{type,coordinates},properties{id,iconCategory,magnitudeOfDelay,events{description},from,to,delay,roadNumbers,length}}}";
        return $"https://api.tomtom.com/traffic/services/5/incidentDetails?key={Uri.EscapeDataString(key)}&bbox={bbox}" +
               $"&fields={Uri.EscapeDataString(fields)}&language=en-US&timeValidityFilter=present";
    }

    /// <summary>Finds an address on the map with the Census Bureau's free geocoder (US street addresses, no key needed).
    /// Returns null if it can't be found.</summary>
    public static async Task<(double Lat, double Lon)?> FindAddress(string address)
    {
        if (await FindExact(address) is { } spot) return spot;
        // The Census list sometimes lacks one house number ("4701 S May" when it has 4700 across the street):
        // the numbers next to it are the same spot on a city-sized map.
        var m = Regex.Match(address, @"^\s*(\d+)(\s.*)$");
        if (!m.Success) return null;
        long n = long.Parse(m.Groups[1].Value);
        foreach (var d in new[] { -1, 1, -2, 2 })
            if (n + d > 0 && await FindExact((n + d) + m.Groups[2].Value) is { } near) return near;
        return null;
    }

    static async Task<(double Lat, double Lon)?> FindExact(string address)
    {
        string url = "https://geocoding.geo.census.gov/geocoder/locations/onelineaddress?address=" + Uri.EscapeDataString(address) +
                     "&benchmark=Public_AR_Current&format=json";
        using var resp = await Http.GetAsync(url);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var m = doc.RootElement.GetProperty("result").GetProperty("addressMatches");
        if (m.GetArrayLength() == 0) return null;
        var c = m[0].GetProperty("coordinates");
        return (c.GetProperty("y").GetDouble(), c.GetProperty("x").GetDouble());
    }

    /// <summary>Checks a TomTom key with one small request. Returns null if it works, or what went wrong.</summary>
    public static async Task<string?> TestTrafficKey(string key, double lat, double lon)
    {
        try
        {
            using var resp = await Http.GetAsync(TrafficUrl(key, TrafficBox(lat, lon, 11)));
            if (resp.IsSuccessStatusCode) return null;
            return (int)resp.StatusCode is 401 or 403 ? "TomTom didn't accept that key. Check it was copied whole." : $"TomTom answered with an error ({(int)resp.StatusCode}). Try again in a minute.";
        }
        catch { return "Couldn't reach TomTom right now. Try again in a minute."; }
    }

    async Task<List<TrafficItem>> FetchTraffic(string key, double lat, double lon, double zoom, double homeX, double homeY, double x0, double x1)
    {
        using var doc = await GetJson(TrafficUrl(key, TrafficBox(lat, lon, zoom, homeX, homeY, x0, x1)));
        var list = new List<TrafficItem>();
        foreach (var f in doc.RootElement.GetProperty("incidents").EnumerateArray())
        {
            if (!f.TryGetProperty("properties", out var p)) continue;
            int icon = p.TryGetProperty("iconCategory", out var ic) && ic.TryGetInt32(out var i1) ? i1 : 0;
            int mag = p.TryGetProperty("magnitudeOfDelay", out var mg) && mg.TryGetInt32(out var m1) ? m1 : 0;
            int delay = p.TryGetProperty("delay", out var dl) && dl.ValueKind == JsonValueKind.Number ? (int)dl.GetDouble() : 0;
            string kind = icon switch
            {
                1 => "Crash", 8 => "Road closed", 7 => "Lane closed", 6 => "Slow traffic", 9 => "Road work",
                14 => "Stalled vehicle", 11 => "Flooding", 5 => "Ice", 3 => "Hazard", 2 => "Fog", _ => "",
            };
            if (kind == "") continue;
            // Leave out the everyday noise: light slowdowns and long-running road work with no delay.
            if (icon == 6 && mag < 2 && delay < 180) continue;
            if (icon is 9 or 7 && mag < 2 && delay < 180) continue;
            string desc = p.TryGetProperty("events", out var ev) && ev.ValueKind == JsonValueKind.Array && ev.GetArrayLength() > 0
                ? ev[0].TryGetProperty("description", out var de) ? de.GetString() ?? "" : "" : "";
            string road = p.TryGetProperty("roadNumbers", out var rn) && rn.ValueKind == JsonValueKind.Array
                ? string.Join(" / ", rn.EnumerateArray().Select(r => r.GetString()).Where(r => !string.IsNullOrEmpty(r)).Take(2)) : "";
            string from = p.TryGetProperty("from", out var fr) ? fr.GetString() ?? "" : "";
            string to = p.TryGetProperty("to", out var tt) ? tt.GetString() ?? "" : "";
            // A point for the map: the middle of the affected stretch.
            double? plat = null, plon = null;
            if (f.TryGetProperty("geometry", out var g) && g.TryGetProperty("coordinates", out var c))
            {
                var pt = c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0 && c[0].ValueKind == JsonValueKind.Array ? c[c.GetArrayLength() / 2] : c;
                if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2) { plon = pt[0].GetDouble(); plat = pt[1].GetDouble(); }
            }
            // Crashes first, then closures of numbered roads (highways), then anything causing real delays.
            // A side-street closure with no delay goes to the bottom.
            int rank = icon switch { 1 => 3000, 8 when road != "" => 2500, 14 or 11 or 5 or 3 => 1000, 8 => 0, _ => 0 } + mag * 200 + Math.Min(delay, 3600) / 6
                       - (icon == 8 && road == "" && delay < 120 ? 900 : 0);
            list.Add(new TrafficItem { Kind = kind, Icon = icon, Severity = mag, DelayMinutes = (int)Math.Round(delay / 60.0), Road = road, Description = desc, From = from, To = to, Lat = plat, Lon = plon, Rank = rank });
        }
        // The same crash or closure is often reported once for each direction (A to B, then B to A); keep one.
        return list.OrderByDescending(t => t.Rank)
            .GroupBy(t => (t.Kind, t.Road, string.CompareOrdinal(t.From, t.To) <= 0 ? t.From + "|" + t.To : t.To + "|" + t.From))
            .Select(g => g.First()).Take(16).ToList();   // more than fit, so the list stays full when closures are hidden
    }

    async Task<JsonDocument> GetJson(string url)
    {
        using var resp = await Http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    }

    async Task FetchWeather(string loc)
    {
        if (_forecastUrl == null)
        {
            using var pts = await GetJson($"https://api.weather.gov/points/{loc}");
            var p = pts.RootElement.GetProperty("properties");
            _forecastUrl = p.GetProperty("forecast").GetString();
            _hourlyUrl = p.GetProperty("forecastHourly").GetString();
            _stationsUrl = p.GetProperty("observationStations").GetString();
        }
        if (_stations.Count == 0 && _stationsUrl != null)
        {
            using var st = await GetJson(_stationsUrl);
            _stations = st.RootElement.GetProperty("features").EnumerateArray()
                .Select(f => f.GetProperty("properties").GetProperty("stationIdentifier").GetString()!).Take(3).ToList();
        }

        var w = new WeatherInfo();
        using (var fc = await GetJson(_forecastUrl!))
            foreach (var p in fc.RootElement.GetProperty("properties").GetProperty("periods").EnumerateArray())
                w.Periods.Add(new ForecastPeriod
                {
                    Name = p.GetProperty("name").GetString() ?? "",
                    Start = p.GetProperty("startTime").GetDateTimeOffset(),
                    IsDay = p.GetProperty("isDaytime").GetBoolean(),
                    Temp = p.GetProperty("temperature").GetInt32(),
                    Short = p.GetProperty("shortForecast").GetString() ?? "",
                    Detail = p.GetProperty("detailedForecast").GetString() ?? "",
                    Icon = IconCode(p.GetProperty("icon").GetString()),
                    Precip = Pct(p),
                    Wind = p.GetProperty("windSpeed").GetString() ?? "",
                });
        using (var hr = await GetJson(_hourlyUrl!))
            foreach (var p in hr.RootElement.GetProperty("properties").GetProperty("periods").EnumerateArray().Take(24))
                w.Hours.Add(new HourInfo
                {
                    Time = p.GetProperty("startTime").GetDateTimeOffset(),
                    IsDay = p.GetProperty("isDaytime").GetBoolean(),
                    Temp = p.GetProperty("temperature").GetInt32(),
                    Short = p.GetProperty("shortForecast").GetString() ?? "",
                    Icon = IconCode(p.GetProperty("icon").GetString()),
                    Precip = Pct(p),
                    Wind = p.GetProperty("windSpeed").GetString() ?? "",
                    WindDir = p.GetProperty("windDirection").GetString() ?? "",
                    Humidity = p.TryGetProperty("relativeHumidity", out var rh) && rh.TryGetProperty("value", out var rv) && rv.ValueKind == JsonValueKind.Number ? rv.GetInt32() : null,
                });

        // Current conditions from the nearest station that has a recent reading; otherwise this hour's forecast.
        foreach (var id in _stations)
        {
            try
            {
                using var ob = await GetJson($"https://api.weather.gov/stations/{id}/observations/latest");
                var p = ob.RootElement.GetProperty("properties");
                var when = p.GetProperty("timestamp").GetDateTimeOffset();
                double? c = Num(p, "temperature");
                if (c == null || DateTimeOffset.UtcNow - when > TimeSpan.FromHours(2)) continue;
                w.Now = new NowInfo
                {
                    Temp = (int)Math.Round(c.Value * 9 / 5 + 32),
                    Text = p.GetProperty("textDescription").GetString() ?? "",
                    Icon = IconCode(p.GetProperty("icon").ValueKind == JsonValueKind.String ? p.GetProperty("icon").GetString() : null),
                    Humidity = Num(p, "relativeHumidity") is { } h ? (int)Math.Round(h) : null,
                    WindMph = Num(p, "windSpeed") is { } ws ? (int)Math.Round(ws * 0.621371) : null,
                    FeelsLike = (Num(p, "heatIndex") ?? Num(p, "windChill")) is { } f ? (int)Math.Round(f * 9 / 5 + 32) : null,
                    ObservedAt = when,
                };
                break;
            }
            catch { /* try the next station */ }
        }
        if (w.Now == null && w.Hours.Count > 0)
        {
            var h = w.Hours[0];
            w.Now = new NowInfo { Temp = h.Temp, Text = h.Short, Icon = h.Icon, Humidity = h.Humidity, ObservedAt = h.Time };
        }
        if (string.IsNullOrEmpty(w.Now?.Icon) && w.Hours.Count > 0) w.Now!.Icon = w.Hours[0].Icon;
        if (w.Now != null) w.Now.IsDay = w.Hours.FirstOrDefault()?.IsDay ?? true;

        lock (_gate) _weather = w;
        Changed();
    }

    async Task FetchAlerts(string loc)
    {
        using var doc = await GetJson($"https://api.weather.gov/alerts/active?point={loc}");
        var list = doc.RootElement.GetProperty("features").EnumerateArray().Select(f =>
        {
            var p = f.GetProperty("properties");
            DateTimeOffset? Date(string n) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetDateTimeOffset() : null;
            return new AlertInfo
            {
                Id = p.GetProperty("id").GetString() ?? "",
                Event = p.GetProperty("event").GetString() ?? "",
                Severity = p.GetProperty("severity").GetString() ?? "",
                Headline = Str(p, "headline"),
                Description = Trim(Str(p, "description"), 600),
                Instruction = Trim(Str(p, "instruction"), 400),
                Ends = Date("ends") ?? Date("expires"),
            };
        })
        .Where(a => a.Ends == null || a.Ends > DateTimeOffset.UtcNow)
        .GroupBy(a => a.Event).Select(g => g.First())   // the same warning is often issued several times
        .OrderBy(a => a.Rank).ToList();

        bool changed;
        lock (_gate)
        {
            changed = string.Join("|", list.Select(a => a.Id)) != string.Join("|", _alerts.Select(a => a.Id));
            _alerts = list;
        }
        if (changed)
        {
            Changed();
            foreach (var a in list) Log.Info($"Weather alert: {a.Event} until {a.Ends?.ToLocalTime():g}");
        }
    }

    static string IconCode(string? url)
    {
        // e.g. https://api.weather.gov/icons/land/day/tsra_hi,40/rain,30?size=medium -> "tsra_hi"
        if (string.IsNullOrEmpty(url)) return "";
        var m = Regex.Match(url, @"/icons/land/(?:day|night)/([a-z_]+)");
        return m.Success ? m.Groups[1].Value : "";
    }

    static int? Pct(JsonElement p) =>
        p.TryGetProperty("probabilityOfPrecipitation", out var pp) && pp.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    static double? Num(JsonElement p, string name) =>
        p.TryGetProperty(name, out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    static string Str(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static string Trim(string s, int max)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length <= max ? s : s[..max].TrimEnd() + "…";
    }

    // ---------- news (RSS) ----------

    async Task FetchNews()
    {
        var s = _store.Snapshot().Live;
        var national = NationalNews.All.Where(n => s.NationalSources.Contains(n.Key)).Select(n => (n.Url, n.Name)).ToList();
        bool wantNational = s.IsOn("news") && national.Count > 0, wantLocal = s.IsOn("localnews") && s.LocalNews.Count > 0;
        var natTask = wantNational ? ReadAll(national) : Task.FromResult(new List<List<Headline>>());
        var locTask = wantLocal ? ReadAll(s.LocalNews.Select(f => (f.Url, f.Name)).ToList()) : Task.FromResult(new List<List<Headline>>());
        var natLists = Soft(await natTask, s); var locLists = Soft(await locTask, s);
        // One pool, so "the same story" is judged the same way on both cards.
        var matcher = new StoryMatcher(natLists.Concat(locLists).SelectMany(l => l));

        if (wantNational)
        {
            var mixed = Mix(natLists, matcher, new());
            if (mixed.Count > 0) { lock (_gate) _news = mixed; Changed(); }
        }
        else lock (_gate) _news = new();

        if (wantLocal)
        {
            // Leave out what the National card already shows, then put the stories about this area first.
            List<Headline> shown;
            lock (_gate) shown = wantNational ? _news.Where(h => !s.IsBlocked(h.Title, h.Summary)).Take(7).ToList() : new();
            var mixed = Mix(locLists, matcher, shown, 40);
            if (s.LocalNewsFocus != "all")
            {
                var words = await LocalWordsFor(s);
                var local = mixed.Where(words.IsLocal).ToList();
                mixed = s.LocalNewsFocus == "only" ? local : local.Concat(mixed.Where(h => !local.Contains(h))).ToList();
            }
            mixed = mixed.Take(24).ToList();
            if (mixed.Count > 0 || locLists.Count > 0) { lock (_gate) _localNews = mixed; Changed(); }
        }
        else lock (_gate) _localNews = new();
    }

    static readonly HashSet<string> SoftSeen = new();

    /// <summary>Takes out the kinds of soft story (shopping, how-to, celebrities...) ticked to be left out.</summary>
    static List<List<Headline>> Soft(List<List<Headline>> lists, LiveSettings s)
    {
        if (s.NewsSkip.Count == 0) return lists;
        var left = new List<string>();
        var kept = lists.Select(l => l.Where(h => { bool soft = StoryKinds.Of(h).Any(s.NewsSkip.Contains); if (soft) left.Add(h.Title); return !soft; }).ToList())
                        .Where(l => l.Count > 0).ToList();
        // Only the ones not mentioned before, so the same stories aren't listed again every 15 minutes.
        List<string> fresh;
        lock (SoftSeen) { fresh = left.Where(SoftSeen.Add).ToList(); if (SoftSeen.Count > 2000) SoftSeen.Clear(); }
        if (fresh.Count > 0) Log.Info($"Live info: left out {fresh.Count} soft stor{(fresh.Count == 1 ? "y" : "ies")}: " + string.Join(" | ", fresh.Select(t => t.Length > 60 ? t[..60] + "…" : t)));
        return kept;
    }

    static async Task<List<List<Headline>>> ReadAll(List<(string Url, string Name)> feeds)
    {
        var tasks = feeds.Select(async f =>
        {
            try { return await ReadFeed(f.Url, f.Name); }
            catch (Exception ex) { Log.Info($"WARN Live info: couldn't read the news feed {f.Url} ({ex.Message})"); return new List<Headline>(); }
        }).ToList();
        return (await Task.WhenAll(tasks)).Where(l => l.Count > 0).ToList();
    }

    /// <summary>Mixes several feeds: newest first, no one source taking over, and the same story only once (even when
    /// two sources word it differently), leaving out stories that match any in <paramref name="skip"/>.</summary>
    static List<Headline> Mix(List<List<Headline>> lists, StoryMatcher matcher, List<Headline> skip, int max = 24)
    {
        if (lists.Count == 0) return new();
        // Take turns: each source's newest headline, then each one's second, and so on, so every
        // source shows up on the card (it fits about 6).
        var queues = lists.Select(l => new Queue<Headline>(l.OrderByDescending(h => h.Published ?? DateTimeOffset.MinValue)))
            .OrderByDescending(q => q.Peek().Published ?? DateTimeOffset.MinValue).ToList();
        var mixed = new List<Headline>();
        while (mixed.Count < max && queues.Any(q => q.Count > 0))
            foreach (var q in queues)
            {
                while (q.Count > 0)
                {
                    var h = q.Dequeue();
                    if (!mixed.Any(m => matcher.Same(m, h)) && !skip.Any(m => matcher.Same(m, h))) { mixed.Add(h); break; }
                }
                if (mixed.Count >= max) break;   // extra, so the cards stay full after blocked words are taken out
            }
        return mixed;
    }

    // Towns and counties of the home state, for telling local stories from national ones (fetched once per state).
    string _stateKey = "", _stateTriedKey = "";
    DateTime _stateTriedAt;
    List<(string Name, double Pop)> _stateTowns = new();
    List<string> _stateCounties = new();

    async Task<LocalWords> LocalWordsFor(LiveSettings s)
    {
        var abbr = Regex.Match(s.Place ?? "", @",\s*([A-Za-z]{2})\s*$").Groups[1].Value;
        var st = UsStates.Find(abbr);
        string key = st?.Fips ?? "";
        if (key != "" && key != _stateKey && (key != _stateTriedKey || DateTime.UtcNow - _stateTriedAt > TimeSpan.FromMinutes(3)))
        {
            _stateTriedKey = key; _stateTriedAt = DateTime.UtcNow;
            try
            {
                const string Tiger = "https://tigerweb.geo.census.gov/arcgis/rest/services/TIGERweb/";
                string where = Uri.EscapeDataString($"STATE='{key}'");
                using var towns = JsonDocument.Parse(await SlowHttp.GetStringAsync(Tiger + $"tigerWMS_Census2020/MapServer/26/query?where={where}&outFields=BASENAME,POP100&resultRecordCount=3000&returnGeometry=false&f=json"));
                using var counties = JsonDocument.Parse(await SlowHttp.GetStringAsync(Tiger + $"tigerWMS_Current/MapServer/82/query?where={where}&outFields=BASENAME&resultRecordCount=500&returnGeometry=false&f=json"));
                _stateTowns = towns.RootElement.GetProperty("features").EnumerateArray().Select(f => f.GetProperty("attributes"))
                    .Select(a => (a.GetProperty("BASENAME").GetString() ?? "", a.TryGetProperty("POP100", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0))
                    .Where(t => t.Item1 != "").ToList();
                _stateCounties = counties.RootElement.GetProperty("features").EnumerateArray()
                    .Select(f => f.GetProperty("attributes").GetProperty("BASENAME").GetString() ?? "").Where(n => n != "").ToList();
                _stateKey = key;
                Log.Info($"Live info: {_stateTowns.Count} towns and {_stateCounties.Count} counties for sorting local news");
            }
            catch (Exception ex) { Log.Info($"WARN Live info: couldn't get the state's town names for local news ({ex.Message})"); }
        }
        var storeCities = s.Places.Select(p => p.Address.Split(',')).Where(parts => parts.Length >= 3).Select(parts => parts[^2].Trim());
        return key == _stateKey ? new LocalWords(s.Place ?? "", _stateTowns, _stateCounties, storeCities)
                                : new LocalWords(s.Place ?? "", Array.Empty<(string, double)>(), Array.Empty<string>(), storeCities);
    }

    static async Task<List<Headline>> ReadFeed(string url, string source)
    {
        // Read the raw bytes so the feed's own encoding declaration is honored.
        var bytes = await Http.GetByteArrayAsync(url);
        using var ms = new System.IO.MemoryStream(bytes);
        var doc = XDocument.Load(ms);
        XNamespace atom = "http://www.w3.org/2005/Atom";
        var list = new List<Headline>();
        foreach (var item in doc.Descendants("item"))
        {
            var title = Clean(item.Element("title")?.Value);
            list.Add(new Headline { Title = title, Summary = Summary(item.Element("description")?.Value, title), Source = source, Published = ParseDate(item.Element("pubDate")?.Value),
                                    Link = item.Element("link")?.Value.Trim() ?? "", Tags = item.Elements("category")
                                        // Not topic keywords (the New York Times lists every subject, "Food" included), except its "Content Type".
                                        .Where(c => !((string?)c.Attribute("domain") ?? "").Contains("keywords") || c.Value.StartsWith("Content Type"))
                                        .Select(c => Clean(c.Value)).Where(c => c != "").ToList() });
        }
        foreach (var entry in doc.Descendants(atom + "entry"))
        {
            var title = Clean(entry.Element(atom + "title")?.Value);
            list.Add(new Headline { Title = title, Summary = Summary((entry.Element(atom + "summary") ?? entry.Element(atom + "content"))?.Value, title), Source = source, Published = ParseDate(entry.Element(atom + "updated")?.Value ?? entry.Element(atom + "published")?.Value),
                                    Link = (string?)entry.Element(atom + "link")?.Attribute("href") ?? "", Tags = entry.Elements(atom + "category").Select(c => (string?)c.Attribute("term") ?? "").Where(c => c != "").ToList() });
        }
        return list.Where(h => h.Title != "").Take(25).ToList();   // extra, since soft stories may be taken out
    }

    /// <summary>The feed's short description of the story: plain text, about two sentences, and blank if it only repeats the headline.</summary>
    static string Summary(string? raw, string title)
    {
        var s = Regex.Replace(Clean(raw), @"\s+", " ").Trim();
        s = Regex.Replace(s, @"^[A-Z][A-Z .,']{2,40}(\([^)]{1,30}\))?\s*[-—–]+\s*", "");   // "OKLAHOMA CITY (KFOR) - "
        s = Regex.Replace(s, @"\s*(Continue reading|Read more|The post .* appeared first on .*)\.?\s*(…|\.\.\.)?$", "", RegexOptions.IgnoreCase).Trim();
        if (s.Length < 30 || s.StartsWith(title, StringComparison.OrdinalIgnoreCase) && s.Length < title.Length + 20) return "";
        if (s.Length <= 260) return s;
        // Long ones (some feeds send the whole article): cut at a sentence end, else a word, and add an ellipsis.
        var cut = s[..260];
        int dot = Math.Max(cut.LastIndexOf(". "), cut.LastIndexOf("? "));
        return dot > 80 ? cut[..(dot + 1)] : cut[..cut.LastIndexOf(' ')].TrimEnd(',', ';', ':') + "…";
    }

    static string Clean(string? s) => System.Net.WebUtility.HtmlDecode(Regex.Replace(s ?? "", "<.*?>", "")).Trim();

    static DateTimeOffset? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)) return d;
        // RFC 822 dates like "Tue, 15 Dec 2026 21:03:40 -0500" or "... GMT"
        var m = Regex.Match(s, @"(\d{1,2} \w{3} \d{4} \d{2}:\d{2}(?::\d{2})?)\s*([+-]\d{4}|[A-Z]{1,4})?");
        if (!m.Success) return null;
        if (!DateTime.TryParseExact(m.Groups[1].Value, new[] { "d MMM yyyy HH:mm:ss", "d MMM yyyy HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return null;
        var zone = m.Groups[2].Value;
        var offset = zone switch
        {
            "" or "GMT" or "UT" or "UTC" or "Z" => TimeSpan.Zero,
            "EST" => TimeSpan.FromHours(-5), "EDT" => TimeSpan.FromHours(-4),
            "CST" => TimeSpan.FromHours(-6), "CDT" => TimeSpan.FromHours(-5),
            "MST" => TimeSpan.FromHours(-7), "MDT" => TimeSpan.FromHours(-6),
            "PST" => TimeSpan.FromHours(-8), "PDT" => TimeSpan.FromHours(-7),
            _ when zone.Length == 5 => new TimeSpan(int.Parse(zone[1..3]), int.Parse(zone[3..]), 0) * (zone[0] == '-' ? -1 : 1),
            _ => TimeSpan.Zero,
        };
        return new DateTimeOffset(dt, offset);
    }

    // ---------- sports (ESPN public data) ----------

    const string Espn = "https://site.api.espn.com/apis/site/v2/sports";

    /// <summary>Teams in a league, for the team picker on the control page.</summary>
    public static async Task<List<FollowedTeam>> Teams(string league)
    {
        if (!LiveLeagues.IsKnown(league)) return new();
        using var resp = await Http.GetAsync($"{Espn}/{league}/teams?limit=1000");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("sports")[0].GetProperty("leagues")[0].GetProperty("teams").EnumerateArray()
            .Select(x => x.GetProperty("team"))
            .Select(t => new FollowedTeam
            {
                League = league,
                Id = t.GetProperty("id").GetString() ?? "",
                Name = Str(t, "displayName"),
                Abbrev = Str(t, "abbreviation"),
                Color = Str(t, "color"),
                Logo = t.TryGetProperty("logos", out var l) && l.GetArrayLength() > 0 ? Str(l[0], "href") : "",
            })
            .OrderBy(t => t.Name).ToList();
    }

    async Task FetchSchedules(List<FollowedTeam> teams)
    {
        var games = new Dictionary<string, GameInfo>();
        foreach (var t in teams)
        {
            try
            {
                using var doc = await GetJson($"{Espn}/{t.League}/teams/{t.Id}/schedule");
                foreach (var e in doc.RootElement.GetProperty("events").EnumerateArray())
                    if (ParseGame(e, t) is { } g) games[g.Key] = g;
            }
            catch (Exception ex) { Log.Info($"WARN Live info: couldn't get the schedule for {t.Name} ({ex.Message})"); }
        }
        // Keep what the live scoreboard said about games in progress: the schedule lags behind.
        lock (_gate)
        {
            foreach (var old in _games.Where(g => g.State == "in" && games.ContainsKey(g.Key)))
                if (games[old.Key].State == "pre") games[old.Key] = old;
            _games = games.Values.OrderBy(g => g.Date).ToList();
        }
        Changed();
    }

    async Task FetchScoreboards(List<FollowedTeam> teams)
    {
        var updates = new List<GameInfo>();
        foreach (var league in teams.Select(t => t.League).Distinct())
        {
            using var doc = await GetJson($"{Espn}/{league}/scoreboard");
            foreach (var e in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                var team = teams.FirstOrDefault(t => t.League == league && e.GetProperty("competitions")[0].GetProperty("competitors").EnumerateArray()
                    .Any(c => c.GetProperty("team").GetProperty("id").GetString() == t.Id));
                if (team != null && ParseGame(e, team) is { } g) updates.Add(g);
            }
        }
        lock (_gate)
        {
            foreach (var g in updates)
            {
                int i = _games.FindIndex(x => x.Key == g.Key);
                if (i >= 0) _games[i] = g; else _games.Add(g);
            }
            _games = _games.OrderBy(g => g.Date).ToList();
        }
        Changed();
    }

    static GameInfo? ParseGame(JsonElement e, FollowedTeam team)
    {
        try
        {
            var c = e.GetProperty("competitions")[0];
            var status = c.GetProperty("status").GetProperty("type");
            var sides = c.GetProperty("competitors").EnumerateArray().Select(x =>
            {
                var t = x.GetProperty("team");
                string logo = t.TryGetProperty("logo", out var lg) && lg.ValueKind == JsonValueKind.String ? lg.GetString()!
                    : t.TryGetProperty("logos", out var ls) && ls.GetArrayLength() > 0 ? Str(ls[0], "href") : "";
                string? score = x.TryGetProperty("score", out var sc)
                    ? sc.ValueKind == JsonValueKind.String ? sc.GetString()
                    : sc.ValueKind == JsonValueKind.Object ? Str(sc, "displayValue") : null
                    : null;
                return new GameSide
                {
                    Id = t.GetProperty("id").GetString() ?? "",
                    Name = t.TryGetProperty("shortDisplayName", out var sd) ? sd.GetString() ?? "" : Str(t, "displayName"),
                    Abbrev = Str(t, "abbreviation"),
                    Logo = logo,
                    Score = string.IsNullOrEmpty(score) ? null : score,
                    Home = Str(x, "homeAway") == "home",
                    Winner = x.TryGetProperty("winner", out var w) && w.ValueKind == JsonValueKind.True,
                };
            }).ToList();
            string tv = "";
            if (c.TryGetProperty("broadcasts", out var bc))
                tv = string.Join(", ", bc.EnumerateArray().Select(b =>
                    b.TryGetProperty("media", out var m) ? Str(m, "shortName") : b.TryGetProperty("names", out var n) && n.GetArrayLength() > 0 ? n[0].GetString() ?? "" : "")
                    .Where(x => x != "").Distinct().Take(2));
            return new GameInfo
            {
                Key = team.League + ":" + e.GetProperty("id").GetString(),
                League = LiveLeagues.All.FirstOrDefault(l => l.Path == team.League).Name ?? "",
                TeamId = team.Id,
                Date = e.GetProperty("date").GetDateTimeOffset().UtcDateTime,
                State = Str(status, "state"),
                Detail = Str(status, "shortDetail"),
                Tv = tv,
                Away = sides.FirstOrDefault(x => !x.Home) ?? sides[0],
                Home = sides.FirstOrDefault(x => x.Home) ?? sides[^1],
            };
        }
        catch { return null; }
    }

    // ---------- what the cards get ----------

    public object Snapshot()
    {
        var s = _store.Snapshot();
        var live = s.Live;
        var now = DateTime.UtcNow;
        var today = DateTime.Today;
        lock (_gate)
        {
            var scores = _games.Where(g => g.State == "in" || (g.State == "post" && g.Date > now.AddDays(-3)))
                .OrderByDescending(g => g.State == "in").ThenByDescending(g => g.Date).Take(6).ToList();
            var upcoming = _games.Where(g => g.State == "pre" && g.Date > now.AddHours(-6))
                .GroupBy(g => g.TeamId).SelectMany(g => g.Take(2)).OrderBy(g => g.Date).Take(6).ToList();
            return new
            {
                version = Version,
                place = live.Place,
                theme = Themes.KeyNow(live, now),
                accent = live.Accent,
                palettes = Themes.All.Concat(live.LogoPalette != null ? new[] { live.LogoPalette } : Array.Empty<Palette>())
                    .ToDictionary(p => p.Key, p => new { light = p.Light, vars = p.Vars(live.Accent) }),
                background = live.Background,
                textSize = live.TextSize,
                clockFace = live.ClockFace,
                clock24 = live.Clock24,
                logo = live.LogoOnCards && live.LogoFile != "" ? "logo?f=" + Uri.EscapeDataString(live.LogoFile) : null,
                logoBrightness = live.LogoBrightness,
                hasLocation = live.Lat != null,
                lat = live.Lat,
                lon = live.Lon,
                weatherBackgrounds = live.WeatherBackgrounds,
                newsSummaries = live.NewsSummaries,
                icons = live.Icons,
                font = live.Font,
                mapPlaces = TownNames(_mapPlaces, _radarCities, StoreCities(live)),
                radarLook = new { res = live.RadarRes, mx = live.RadarMoveX, my = live.RadarMoveY, shade = live.RadarShade },
                trafficPlaces = live.TrafficMapStyle == "simple" ? TownNames(_trafficPlaces, _trafficPlaces, StoreCities(live)) : null,
                history = _historyDay == today.ToString("yyyyMMdd") ? _history : new List<HistoryItem>(),
                traffic = live.TrafficKey != "" && _traffic != null ? new { key = live.TrafficKey, updated = _trafficUpdated, items = _traffic.Where(t => live.TrafficClosures || t.Icon != 8).Take(live.TrafficListCount) } : null,
                // How the Traffic card looks (also used by the example before a key is added).
                places = live.Places.Count == 0 ? null : new { radar = live.PlacesOnRadar, traffic = live.PlacesOnTraffic, marker = live.PlaceMarker, names = live.PlaceNames,
                    list = live.Places.Select(p => new { name = p.Name, lat = p.Lat, lon = p.Lon }) },
                trafficLook = new { width = live.TrafficLineWidth, style = live.TrafficMapStyle, shade = live.TrafficShade, signs = live.TrafficSigns, zoom = live.TrafficZoom, roads = live.TrafficRoads, homeX = live.TrafficHomeX, homeY = live.TrafficHomeY, list = live.TrafficList,
                    listSize = live.TrafficListSize, count = live.TrafficListCount, tone = live.TrafficMapTone, legend = live.TrafficLegend, homeDot = live.TrafficHomeDot,
                    x0 = live.TrafficVisible.X0, x1 = live.TrafficVisible.X1 },
                gameOn = _games.Any(g => g.State == "in"),
                markets = _indices,
                stocks = _stocks,
                marketOpen = _marketOpen,
                weather = _weather,
                alerts = _alerts,
                news = _news.Where(h => !live.IsBlocked(h.Title, h.Summary)).Take(7),
                localNews = _localNews.Where(h => !live.IsBlocked(h.Title, h.Summary)).Take(7),
                scores,
                upcoming,
                // For the Coming up card's day-by-day view: the next two weeks of games and of the events typed in.
                agendaGames = _games.Where(g => g.State == "pre" && g.Date > now.AddHours(-6) && g.Date < now.AddDays(15)).OrderBy(g => g.Date).Take(30),
                events = live.Events
                    .Where(e => DateTime.TryParseExact(e.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d >= today && d < today.AddDays(15))
                    .OrderBy(e => e.Date).Select(e => new { date = e.Date, lines = e.Text.Split('\n') }),
                quote = Quotes.ForToday(live, today),
                countdowns = live.Countdowns
                    .Select(c => (c, d: DateTime.TryParse(c.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.Date : (DateTime?)null))
                    .Where(x => x.d != null && x.d >= today)
                    .OrderBy(x => x.d).Take(5)
                    .Select(x => new { title = x.c.Title, date = x.d!.Value.ToString("yyyy-MM-dd"), days = (int)(x.d.Value - today).TotalDays }),
                celebrations = live.Celebrations.Select(c => (c, next: NextDate(c, today))).Where(x => x.next != null && x.next <= today.AddDays(7))
                    .OrderBy(x => x.next).Take(8)
                    .Select(x => new
                    {
                        name = x.c.Name,
                        kind = x.c.Kind,
                        date = x.next!.Value.ToString("yyyy-MM-dd"),
                        days = (int)(x.next.Value - today).TotalDays,
                        years = x.c.Year is { } y && x.c.Kind == "anniversary" ? x.next.Value.Year - y : (int?)null,
                    }),
                ticker = live.TickerOn ? live.TickerText : "",
            };
        }
    }

    /// <summary>Weather warnings strong enough to show on every screen (tornado, severe thunderstorm, flash flood...).</summary>
    public bool HasTakeoverAlert
    {
        get { lock (_gate) return _alerts.Any(a => a.Takeover); }
    }

    public bool HasAlerts { get { lock (_gate) return _alerts.Count > 0; } }
    public bool HasNews { get { var l = _store.Snapshot().Live; lock (_gate) return _news.Any(h => !l.IsBlocked(h.Title, h.Summary)); } }
    public bool HasLocalNews { get { var l = _store.Snapshot().Live; lock (_gate) return _localNews.Any(h => !l.IsBlocked(h.Title, h.Summary)); } }
    public bool HasWeather { get { lock (_gate) return _weather != null; } }
    public bool HasTraffic { get { if (TrafficPaused) return false; lock (_gate) return _traffic != null; } }
    public bool HasHistory { get { lock (_gate) return _history.Count > 0 && _historyDay == DateTime.Today.ToString("yyyyMMdd"); } }
    public bool HasMarkets { get { lock (_gate) return _indices.Count > 0; } }
    public bool HasStocks { get { lock (_gate) return _stocks.Count > 0; } }
    public bool HasLiveGame { get { lock (_gate) return _games.Any(g => g.State == "in"); } }
    public bool HasScores { get { var now = DateTime.UtcNow; lock (_gate) return _games.Any(g => g.State == "in" || (g.State == "post" && g.Date > now.AddDays(-3))); } }
    public bool HasUpcoming { get { var now = DateTime.UtcNow; lock (_gate) return _games.Any(g => g.State == "pre" && g.Date > now.AddHours(-6)); } }

    static DateTime? NextDate(Celebration c, DateTime today)
    {
        if (c.Month is < 1 or > 12 || c.Day < 1) return null;
        for (int y = today.Year; y <= today.Year + 1; y++)
        {
            int day = Math.Min(c.Day, DateTime.DaysInMonth(y, c.Month));
            var d = new DateTime(y, c.Month, day);
            if (d >= today) return d;
        }
        return null;
    }
}

// ---------- data shapes sent to the card page ----------

public sealed class WeatherInfo
{
    public NowInfo? Now { get; set; }
    public List<HourInfo> Hours { get; set; } = new();
    public List<ForecastPeriod> Periods { get; set; } = new();
}

public sealed class Quote
{
    public string Symbol { get; set; } = "";
    public string Name { get; set; } = "";
    public double Price { get; set; }
    public double? PrevClose { get; set; }
    public DateTimeOffset AsOf { get; set; }
    public bool Open { get; set; }
    /// <summary>Prices through the day, every 5 minutes (for the little chart).</summary>
    public List<double> Points { get; set; } = new();
}

public sealed class MapPlace
{
    public string Name { get; set; } = "";
    public double Lat { get; set; }
    public double Lon { get; set; }
    public double Area { get; set; }
    public double Pop { get; set; }
    /// <summary>Drawn larger and bolder on the map.</summary>
    public bool Big { get; set; }
}

public sealed class TrafficItem
{
    public string Kind { get; set; } = "";
    public int Icon { get; set; }
    public int Severity { get; set; }
    public int DelayMinutes { get; set; }
    public string Road { get; set; } = "";
    public string Description { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public int Rank { get; set; }
}

public sealed class HistoryItem
{
    public int Year { get; set; }
    public string Text { get; set; } = "";
}

public sealed class NowInfo
{
    public int Temp { get; set; }
    public string Text { get; set; } = "";
    public string Icon { get; set; } = "";
    public bool IsDay { get; set; } = true;
    public int? Humidity { get; set; }
    public int? WindMph { get; set; }
    public int? FeelsLike { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
}

public sealed class HourInfo
{
    public DateTimeOffset Time { get; set; }
    public bool IsDay { get; set; }
    public int Temp { get; set; }
    public string Short { get; set; } = "";
    public string Icon { get; set; } = "";
    public int? Precip { get; set; }
    public string Wind { get; set; } = "";
    public string WindDir { get; set; } = "";
    public int? Humidity { get; set; }
}

public sealed class ForecastPeriod
{
    public string Name { get; set; } = "";
    public DateTimeOffset Start { get; set; }
    public bool IsDay { get; set; }
    public int Temp { get; set; }
    public string Short { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Icon { get; set; } = "";
    public int? Precip { get; set; }
    public string Wind { get; set; } = "";
}

public sealed class AlertInfo
{
    public string Id { get; set; } = "";
    public string Event { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Headline { get; set; } = "";
    public string Description { get; set; } = "";
    public string Instruction { get; set; } = "";
    public DateTimeOffset? Ends { get; set; }

    /// <summary>
    /// Short-lived, act-now warnings take over every screen. Long ones (winter storm, heat, wind advisories)
    /// only show on the Live info card, so they don't cover the slides all day.
    /// </summary>
    public bool Takeover => TakeoverEvents.Contains(Event);

    static readonly HashSet<string> TakeoverEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tornado Warning", "Severe Thunderstorm Warning", "Flash Flood Warning", "Extreme Wind Warning",
        "Dust Storm Warning", "Snow Squall Warning", "Tornado Emergency", "Flash Flood Emergency",
    };

    public int Rank => Takeover ? 0 : Event.EndsWith("Warning") ? 1 : Event.EndsWith("Watch") ? 2 : 3;
}

public sealed class Headline
{
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTimeOffset? Published { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string Link { get; set; } = "";
    /// <summary>The feed's own sections for the story (some local TV sites file stories under Local or National).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public List<string> Tags { get; set; } = new();
}

public sealed class GameInfo
{
    public string Key { get; set; } = "";
    public string League { get; set; } = "";
    public string TeamId { get; set; } = "";
    public DateTime Date { get; set; }
    /// <summary>pre | in | post</summary>
    public string State { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Tv { get; set; } = "";
    public GameSide Away { get; set; } = new();
    public GameSide Home { get; set; } = new();
}

public sealed class GameSide
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Abbrev { get; set; } = "";
    public string Logo { get; set; } = "";
    public string? Score { get; set; }
    public bool Home { get; set; }
    public bool Winner { get; set; }
}
