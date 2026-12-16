using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SlideWall;

/// <summary>
/// Tells when two headlines are the same story in different words ("Supreme Court agrees to hear appeal of E. Jean Carroll
/// verdict" / "Supreme Court to take up E. Jean Carroll case"). It compares the words the two share, giving more weight to
/// words that few of today's stories use: names and places count for a lot, "court" or "Trump" for little.
/// </summary>
public sealed class StoryMatcher
{
    static readonly HashSet<string> Stop = new(("a an the and or but of to in on at for from by with as is are was were be been being has have had do does did " +
        "will would can could may might must shall should it its this that these those he she they them his her their our we you your not no new says said " +
        "say after before over under into about up down out off more most than then just also who what when where why how which while amid against during " +
        "between all any some each one two three first last year years day days week time man woman men women people police officials report reports video " +
        "watch live update updates here there get gets got make makes made take takes took back again still now today tonight").Split(' '));

    readonly Dictionary<Headline, (HashSet<string> Title, HashSet<string> All)> _words = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<string, int> _df = new();
    readonly double _n;

    /// <summary>The pool is every story read this round; how many of them use a word decides how much it counts.</summary>
    public StoryMatcher(IEnumerable<Headline> pool)
    {
        foreach (var h in pool)
        {
            var w = WordsOf(h);
            foreach (var t in w.All) _df[t] = _df.GetValueOrDefault(t) + 1;
        }
        _n = Math.Max(_words.Count, 100);   // a floor, so a small pool doesn't make every word look rare
    }

    (HashSet<string> Title, HashSet<string> All) WordsOf(Headline h)
    {
        if (_words.TryGetValue(h, out var w)) return w;
        var title = Words(h.Title).ToHashSet();
        var all = title.Concat(Words(h.Summary).Take(40)).ToHashSet();
        return _words[h] = (title, all);
    }

    static IEnumerable<string> Words(string s)
    {
        foreach (Match m in Regex.Matches((s ?? "").Replace('’', '\''), @"[A-Za-z0-9][A-Za-z0-9'.\-]*"))
        {
            var w = m.Value.ToLowerInvariant().Trim('.', '\'', '-');
            if (w.EndsWith("'s")) w = w[..^2];
            if (w.Length < 3 || Stop.Contains(w)) continue;
            if (w.Length > 4 && w.EndsWith('s') && !w.EndsWith("ss")) w = w[..^1];   // states / state
            yield return w;
        }
    }

    double Weight(string w) => Math.Log(_n / Math.Max(1, _df.GetValueOrDefault(w)));

    public bool Same(Headline a, Headline b)
    {
        if (ReferenceEquals(a, b)) return true;
        var wa = WordsOf(a); var wb = WordsOf(b);
        double title = wa.Title.Where(wb.Title.Contains).Sum(Weight);
        double smaller = Math.Max(1, Math.Min(wa.Title.Sum(Weight), wb.Title.Sum(Weight)));
        double all = wa.All.Where(wb.All.Contains).Sum(Weight);
        // Headlines that share a good part of their telling words, or a summary that shares a lot and a headline a little.
        return title >= 9 && title / smaller >= 0.3 || all >= 25 && title >= 4;
    }
}

/// <summary>
/// Tells whether a story is about the area around home: it names the state, a town or county in it, or the site
/// files it under Local. Used to put local stories first on the Local news card, since most local TV sites mix
/// in national stories too.
/// </summary>
public sealed class LocalWords
{
    readonly Regex? _text;
    readonly string[] _slugWords;
    readonly string _stateName;

    /// <summary>Town names that are also common words, first or last names, or bigger places elsewhere: they only count
    /// next to a local word ("Clinton Police Department"), not alone ("Clinton says").</summary>
    static readonly HashSet<string> Unsure = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ada", "Alex", "Allen", "Amber", "Apache", "Beaver", "Buffalo", "Cache", "Calvin", "Cameron", "Canton", "Carmen", "Carney", "Chattanooga",
        "Cleveland", "Clinton", "Cole", "Colbert", "Commerce", "Corn", "Covington", "Davenport", "Davis", "Dewey", "Dover", "Elgin", "Fargo",
        "Frederick", "Gore", "Granite", "Grove", "Helena", "Hooker", "Hope", "Hugo", "Jackson", "Jay", "Johnson", "Jones", "Kansas", "Katie",
        "Kingston", "Lexington", "Lincoln", "Lindsay", "Madison", "Miami", "Morris", "Morrison", "Mounds", "Oakland", "Okay", "Panama", "Paris",
        "Perkins", "Perry", "Pink", "Porter", "Ramona", "Ryan", "Salina", "Sawyer", "Silo", "Spencer", "Sterling", "Temple", "Thomas", "Tupelo",
        "Tyrone", "Vera", "Washington", "Wayne", "Welch", "Wilson", "Winchester", "Yale", "Franklin", "Jefferson", "Austin", "Phoenix", "Columbus",
        "Charlotte", "Aurora", "Independence", "Liberty", "Union", "Center", "Central", "Village", "The Village", "Hollywood", "Brooklyn",
    };

    /// <summary>Short names people use for a few big cities.</summary>
    static readonly Dictionary<string, string> CityShort = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Oklahoma City"] = "OKC", ["Kansas City"] = "KC", ["New York"] = "NYC", ["Salt Lake City"] = "SLC", ["Los Angeles"] = "LA",
        ["Washington"] = "DC", ["Dallas"] = "DFW", ["Fort Worth"] = "DFW", ["San Francisco"] = "SF", ["New Orleans"] = "NOLA",
    };

    public LocalWords(string place, IEnumerable<(string Name, double Pop)> towns, IEnumerable<string> counties, IEnumerable<string> storeCities)
    {
        var m = Regex.Match(place ?? "", @"^\s*(.+?)\s*,\s*([A-Za-z]{2})\s*$");
        string city = m.Success ? m.Groups[1].Value : (place ?? "").Trim();
        var st = m.Success ? UsStates.Find(m.Groups[2].Value) : null;
        _stateName = st?.Name ?? "";

        var sure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unsure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, bool big)
        {
            name = name.Trim();
            if (name.Length < 3) return;
            if (Unsure.Contains(name) || !big) unsure.Add(name); else sure.Add(name);
        }
        foreach (var (name, pop) in towns) Add(name, pop >= 1000);
        foreach (var name in storeCities.Append(city)) Add(name, true);
        unsure.ExceptWith(sure);

        var parts = new List<string>();
        if (_stateName != "") parts.Add(Regex.Escape(_stateName) + @"\w*");   // Oklahoma, Oklahoman, Oklahomans
        if (st?.Ap is { Length: > 0 } ap) parts.Add(Regex.Escape(ap) + "(?!\\w)");
        if (CityShort.TryGetValue(city, out var shortName)) parts.Add(shortName);
        var countyList = counties.Select(c => c.Trim()).Where(c => c != "").ToList();
        if (countyList.Count > 0) parts.Add("(?:" + Alt(countyList) + @")\s+(?:County|Co\.)");
        if (sure.Count > 0) parts.Add(Alt(sure));
        // Unsure names count when they come with something only a town has.
        if (unsure.Count > 0) parts.Add("(?:" + Alt(unsure) + @")\s+(?:Police|Fire|High|Middle|Elementary|Public|City Council|Mayor|Municipal|Schools|County)");
        if (parts.Count > 0)
            _text = new Regex(@"(?<![\p{L}\p{N}])(?:" + string.Join("|", parts) + @")(?![\p{L}\p{N}])", RegexOptions.Compiled);

        _slugWords = new[] { Slug(_stateName), shortName == null ? "" : shortName.ToLowerInvariant(), Slug(city) }
            .Where(s => s.Length >= 3).Distinct().ToArray();
    }

    static string Alt(IEnumerable<string> names) => string.Join("|", names.OrderByDescending(n => n.Length).Select(n => Regex.Escape(n).Replace("\\ ", @"\s+")));
    static string Slug(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');

    public bool IsLocal(Headline h)
    {
        // The site's own sections first (some local TV feeds file stories under Local or National).
        if (h.Tags.Any(t => t.Equals("Local", StringComparison.OrdinalIgnoreCase) || _stateName != "" && t.Contains(_stateName, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (h.Tags.Any(t => t is "National" or "World" or "Nation" or "International" or "US News" or "U.S." or "Politics"))
            return false;
        if (_text != null && _text.IsMatch(h.Title + " \n " + h.Summary)) return true;
        var link = h.Link.ToLowerInvariant();
        return _slugWords.Any(w => Regex.IsMatch(link, @"(?<![a-z0-9])" + Regex.Escape(w) + @"(?![a-z0-9])"));
    }
}

public sealed record UsState(string Abbr, string Fips, string Name, string Ap);

public static class UsStates
{
    public static UsState? Find(string abbr) => All.FirstOrDefault(s => s.Abbr.Equals(abbr, StringComparison.OrdinalIgnoreCase));

    /// <summary>Postal code, census number, name, and the newspaper (AP) short form.</summary>
    public static readonly UsState[] All =
    {
        new("AL", "01", "Alabama", "Ala."), new("AK", "02", "Alaska", ""), new("AZ", "04", "Arizona", "Ariz."), new("AR", "05", "Arkansas", "Ark."),
        new("CA", "06", "California", "Calif."), new("CO", "08", "Colorado", "Colo."), new("CT", "09", "Connecticut", "Conn."), new("DE", "10", "Delaware", "Del."),
        new("DC", "11", "District of Columbia", "D.C."), new("FL", "12", "Florida", "Fla."), new("GA", "13", "Georgia", "Ga."), new("HI", "15", "Hawaii", ""),
        new("ID", "16", "Idaho", ""), new("IL", "17", "Illinois", "Ill."), new("IN", "18", "Indiana", "Ind."), new("IA", "19", "Iowa", ""),
        new("KS", "20", "Kansas", "Kan."), new("KY", "21", "Kentucky", "Ky."), new("LA", "22", "Louisiana", "La."), new("ME", "23", "Maine", ""),
        new("MD", "24", "Maryland", "Md."), new("MA", "25", "Massachusetts", "Mass."), new("MI", "26", "Michigan", "Mich."), new("MN", "27", "Minnesota", "Minn."),
        new("MS", "28", "Mississippi", "Miss."), new("MO", "29", "Missouri", "Mo."), new("MT", "30", "Montana", "Mont."), new("NE", "31", "Nebraska", "Neb."),
        new("NV", "32", "Nevada", "Nev."), new("NH", "33", "New Hampshire", "N.H."), new("NJ", "34", "New Jersey", "N.J."), new("NM", "35", "New Mexico", "N.M."),
        new("NY", "36", "New York", "N.Y."), new("NC", "37", "North Carolina", "N.C."), new("ND", "38", "North Dakota", "N.D."), new("OH", "39", "Ohio", ""),
        new("OK", "40", "Oklahoma", "Okla."), new("OR", "41", "Oregon", "Ore."), new("PA", "42", "Pennsylvania", "Pa."), new("RI", "44", "Rhode Island", "R.I."),
        new("SC", "45", "South Carolina", "S.C."), new("SD", "46", "South Dakota", "S.D."), new("TN", "47", "Tennessee", "Tenn."), new("TX", "48", "Texas", "Texas"),
        new("UT", "49", "Utah", ""), new("VT", "50", "Vermont", "Vt."), new("VA", "51", "Virginia", "Va."), new("WA", "53", "Washington", "Wash."),
        new("WV", "54", "West Virginia", "W.Va."), new("WI", "55", "Wisconsin", "Wis."), new("WY", "56", "Wyoming", "Wyo."),
    };
}

/// <summary>
/// Sorts out the soft stories news sites mix in with the news: shopping deals, how-to advice, celebrities, food and
/// travel, opinion columns and sports. It goes by the site's own section (the web address and the feed's categories)
/// and by tell-tale headlines ("How to...", "25% off").
/// </summary>
public static class StoryKinds
{
    public sealed record Kind(string Key, string Name, bool SkipByDefault, string[] Sections, Regex? Headline);

    static Regex R(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Kind[] All =
    {
        new("shopping", "Shopping, deals and betting picks", true,
            new[] { "deals", "deal", "shopping", "select", "coupons", "underscored", "commerce", "product-reviews", "reviews", "gift-guide", "gifts", "buying-guide", "best-products" },
            R(@"\b\d{1,2}% off\b|\bdeals?\b.*\b(today|now|sale)\b|\bon sale\b|\bbest gifts?\b|\bgift guide\b|\bdiscounts?\b|\bcoupons?\b|\bBlack Friday\b|\bCyber Monday\b|\bPrime Day\b|\bthat (?:are|is) (?:worth|on sale)|^This \$\d|\btoday'?s top pick\b|\bbest bets?\b|\bpicks? (?:and|&) predictions?\b|\bodds,? picks\b")),
        new("howto", "How-to and advice", true,
            new[] { "personaltech", "how-to", "howto", "advice", "explainers", "service", "content type: service", "wellness", "personal-finance", "money-tips" },
            R(@"^(?:WATCH:\s*)?How to\b|^Here'?s how\b|\beverything (?:you|\w+ want you) (?:need )?to know\b|^\d+ (?:ways|tips|things|signs|mistakes|habits|foods|easy)\b|^(?:Should|Do|Does|Can|Is|Are) (?:you|your)\b|\btips for\b|^Why you should\b")),
        new("entertainment", "Celebrities and entertainment", true,
            new[] { "entertainment", "celebrity", "celebrities", "culture", "outkick-culture", "movies", "tv", "television", "music", "arts", "style", "gma", "pop-culture", "royals", "streaming" },
            R(@"\b(?:world premiere|red carpet|box office|season finale)\b")),
        new("lifestyle", "Food, travel and lifestyle", true,
            new[] { "lifestyle", "food", "food-drink", "dining", "recipes", "cooking", "travel", "home", "homes", "real-estate", "pets", "parenting", "relationships", "horoscope", "horoscopes", "games", "puzzles", "restaurants", "fashion", "beauty" },
            R(@"\brecipes?\b|\bhoroscopes?\b|\bcrossword\b|\bwordle\b")),
        new("opinion", "Opinion columns", true,
            new[] { "opinion", "opinions", "commentary", "op-ed", "editorials", "columns", "columnists", "perspective" },
            R(@"\|\s*Opinion\s*$|^Opinion\s*[:|]")),
        new("promos", "The station's own promos and photo requests", true,
            new[] { "contests", "contest", "sweepstakes", "giveaways", "promotions", "sponsored", "sponsored-content", "partner-content", "paid-content", "brandedcontent" },
            R(@"^We want to (?:see|hear)\b|\b(?:send|share|upload|submit|show) us your\b|\benter (?:to win|our|the) (?:\w+ )?(?:contest|giveaway|sweepstakes)\b|\benter to win\b|\bphoto contest\b|\bvote for your favorite\b|\bdownload (?:the|our)\b.*\bapp\b|\bsign up for (?:the|our)\b.*\bnewsletters?\b|^Sponsored\b")),
        new("sports", "Sports", false,
            new[] { "sports", "sport", "outkick-sports", "nfl", "nba", "mlb", "nhl", "ncaa", "college-sports", "golf", "soccer" },
            null),
    };

    /// <summary>The kinds of soft story this one is (none for ordinary news).</summary>
    public static IEnumerable<string> Of(Headline h)
    {
        // Sections: the parts of the web address's path (/food-drink/..., /select/shopping/...) and the feed's
        // categories, split the same way ("fox-news/tech/topics/security", "Opinions - Judiciary").
        var sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Uri.TryCreate(h.Link, UriKind.Absolute, out var u))
        {
            var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts.Take(Math.Max(0, parts.Length - 1)).Take(3)) sections.Add(p);   // not the story's own name at the end
        }
        foreach (var t in h.Tags)
        {
            if (t.Contains('/')) { sections.Add(t.TrimEnd('/').Split('/')[^1].Trim()); continue; }   // "fox-news/entertainment/genres/crime": crime
            sections.Add(t.Trim());
            foreach (var p in Regex.Split(t, @"\s*,\s*|\s+-\s+")) if (p != "") sections.Add(p.Trim());   // "Opinions - Judiciary"
        }
        foreach (var k in All)
            if (k.Sections.Any(sections.Contains) || k.Headline != null && k.Headline.IsMatch(h.Title))
                yield return k.Key;
    }
}
