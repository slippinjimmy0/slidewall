using System;
using System.Collections.Generic;
using System.Linq;

namespace SlideWall;

/// <summary>Quote of the day: the built-in list plus any added on the control page. Same quote all day.</summary>
public static class Quotes
{
    static readonly (string Text, string Author)[] BuiltIn =
    {
        ("Well done is better than well said.", "Benjamin Franklin"),
        ("Either write something worth reading or do something worth writing.", "Benjamin Franklin"),
        ("By failing to prepare, you are preparing to fail.", "Benjamin Franklin"),
        ("Energy and persistence conquer all things.", "Benjamin Franklin"),
        ("There is no substitute for hard work.", "Thomas Edison"),
        ("Whether you think you can, or you think you can't — you're right.", "Henry Ford"),
        ("Do what you can, with what you have, where you are.", "Theodore Roosevelt"),
        ("Nothing in the world is worth having or worth doing unless it means effort, pain, difficulty.", "Theodore Roosevelt"),
        ("Far and away the best prize that life offers is the chance to work hard at work worth doing.", "Theodore Roosevelt"),
        ("Plans are worthless, but planning is everything.", "Dwight D. Eisenhower"),
        ("Never give in, never give in, never, never, never.", "Winston Churchill"),
        ("Efficiency is doing things right; effectiveness is doing the right things.", "Peter Drucker"),
        ("Talent wins games, but teamwork and intelligence win championships.", "Michael Jordan"),
        ("I've failed over and over and over again in my life. And that is why I succeed.", "Michael Jordan"),
        ("Perfection is not attainable, but if we chase perfection we can catch excellence.", "Vince Lombardi"),
        ("The price of success is hard work, dedication to the job at hand.", "Vince Lombardi"),
        ("Individual commitment to a group effort — that is what makes a team work.", "Vince Lombardi"),
        ("It's not whether you get knocked down, it's whether you get up.", "Vince Lombardi"),
        ("Don't let what you cannot do interfere with what you can do.", "John Wooden"),
        ("Be quick, but don't hurry.", "John Wooden"),
        ("If you don't have time to do it right, when will you have time to do it over?", "John Wooden"),
        ("Make each day your masterpiece.", "John Wooden"),
        ("Things turn out best for the people who make the best of the way things turn out.", "John Wooden"),
        ("You miss 100% of the shots you don't take.", "Wayne Gretzky"),
        ("Hard work beats talent when talent doesn't work hard.", "Tim Notke"),
        ("It's not the will to win that matters — everyone has that. It's the will to prepare to win that matters.", "Paul \"Bear\" Bryant"),
        ("Leadership is the art of getting someone else to do something you want done because he wants to do it.", "Dwight D. Eisenhower"),
        ("Great things are done by a series of small things brought together.", "Vincent van Gogh"),
        ("The only place where success comes before work is in the dictionary.", "Vidal Sassoon"),
        ("Alone we can do so little; together we can do so much.", "Helen Keller"),
        ("Keep your face to the sunshine and you cannot see a shadow.", "Helen Keller"),
        ("We are what we repeatedly do. Excellence, then, is not an act, but a habit.", "Will Durant"),
        ("The customer's perception is your reality.", "Kate Zabriskie"),
        ("Act enthusiastic and you will be enthusiastic.", "Dale Carnegie"),
        ("Start where you are. Use what you have. Do what you can.", "Arthur Ashe"),
        ("A journey of a thousand miles begins with a single step.", "Lao Tzu"),
        ("Many hands make light work.", "Proverb"),
        ("The early bird gets the worm.", "Proverb"),
        ("Well begun is half done.", "Aristotle"),
        ("Pleasure in the job puts perfection in the work.", "Aristotle"),
        ("The man who moves a mountain begins by carrying away small stones.", "Proverb"),
        ("Teamwork makes the dream work.", "John C. Maxwell"),
        ("Small deeds done are better than great deeds planned.", "Peter Marshall"),
    };

    public static object? ForToday(LiveSettings live, DateTime today)
    {
        var list = new List<(string Text, string Author)>();
        foreach (var line in live.MyQuotes.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            // "Quote — Author", "Quote - Author" or just "Quote"
            var parts = line.Split(new[] { " — ", " – ", " - " }, 2, StringSplitOptions.TrimEntries);
            string text = parts[0].Trim().Trim('"', '“', '”');
            list.Add((text, parts.Length > 1 ? parts[1].TrimStart('-', '—', '–', ' ') : ""));
        }
        if (live.BuiltInQuotes || list.Count == 0) list.AddRange(BuiltIn);
        if (list.Count == 0) return null;
        // Same quote for the whole day, a different one each day.
        int i = (int)((today - new DateTime(2024, 1, 1)).TotalDays % list.Count);
        var q = list[Math.Abs(i)];
        return new { text = q.Text, author = q.Author };
    }
}
