using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;

namespace SlideWall;

/// <summary>Reads simple spreadsheets (the first sheet of an .xlsx, or a .csv) for importing a list of locations.</summary>
public static class Sheets
{
    /// <summary>The first worksheet of an Excel file as rows of text (no formulas or formatting, just the values shown).</summary>
    public static List<List<string>> ReadXlsx(Stream s)
    {
        using var zip = new ZipArchive(s, ZipArchiveMode.Read);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var shared = new List<string>();
        var sst = zip.GetEntry("xl/sharedStrings.xml");
        if (sst != null)
            using (var st = sst.Open())
                shared = XDocument.Load(st).Root!.Elements(ns + "si").Select(si => string.Concat(si.Descendants(ns + "t").Select(t => t.Value))).ToList();
        // The first sheet listed in the workbook (usually sheet1.xml).
        var entry = zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml"))
                               .OrderBy(e => e.FullName.Length).ThenBy(e => e.FullName).FirstOrDefault() ?? throw new InvalidDataException();
        var rows = new List<List<string>>();
        using var ws = entry.Open();
        foreach (var row in XDocument.Load(ws).Descendants(ns + "row"))
        {
            var cells = new List<string>();
            foreach (var c in row.Elements(ns + "c"))
            {
                int col = ColumnIndex((string?)c.Attribute("r") ?? "");
                while (col >= 0 && cells.Count < col) cells.Add("");
                string t = (string?)c.Attribute("t") ?? "", v = c.Element(ns + "v")?.Value ?? "";
                string text = t switch
                {
                    "s" => int.TryParse(v, out var i) && i < shared.Count ? shared[i] : "",
                    "inlineStr" => string.Concat(c.Descendants(ns + "t").Select(x => x.Value)),
                    _ => v,
                };
                cells.Add(text.Trim());
            }
            rows.Add(cells);
        }
        return rows;
    }

    static int ColumnIndex(string cellRef)
    {
        int n = 0, i = 0;
        for (; i < cellRef.Length && char.IsLetter(cellRef[i]); i++) n = n * 26 + (char.ToUpperInvariant(cellRef[i]) - 'A' + 1);
        return i == 0 ? -1 : n - 1;
    }

    /// <summary>A .csv file as rows of text (quoted values with commas or line breaks are handled).</summary>
    public static List<List<string>> ReadCsv(string text)
    {
        var rows = new List<List<string>>(); var row = new List<string>(); var cell = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',' || ch == '\t') { row.Add(cell.ToString().Trim()); cell.Clear(); }
            else if (ch == '\n') { row.Add(cell.ToString().Trim()); cell.Clear(); rows.Add(row); row = new(); }
            else if (ch != '\r' && ch != '\uFEFF') cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString().Trim()); rows.Add(row); }
        return rows;
    }

    /// <summary>Locations from a table whose first row has headings: Name (or Store), Address (or Street), City, State, Zip,
    /// and optionally Latitude and Longitude. Without headings, the first column is the name and the second the address.</summary>
    public static List<(string Name, string Address, double? Lat, double? Lon)> Places(List<List<string>> table)
    {
        var rows = table.Where(r => r.Any(c => c != "")).ToList();
        if (rows.Count == 0) return new();
        var head = rows[0].Select(h => h.ToLowerInvariant()).ToList();
        int Find(params string[] words) => head.FindIndex(h => words.Any(w => h == w || h.StartsWith(w + " ") || h.EndsWith(" " + w) || h.Contains(w)));
        int name = Find("name", "store", "location", "site"), addr = Find("address", "street"), city = Find("city", "town"),
            state = Find("state"), zip = Find("zip", "postal"), lat = Find("latitude", "lat"), lon = Find("longitude", "lon", "lng", "long");
        bool hasHeadings = addr >= 0 || lat >= 0;
        if (!hasHeadings) { name = 0; addr = 1; city = state = zip = lat = lon = -1; }
        if (name == addr) name = -1;
        string At(List<string> r, int i) => i >= 0 && i < r.Count ? r[i] : "";
        double? Num(string v) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        var list = new List<(string, string, double?, double?)>();
        foreach (var r in rows.Skip(hasHeadings ? 1 : 0))
        {
            // "123 Main St" + "Norman" + "OK" + "73069" -> "123 Main St, Norman, OK 73069" (skipping parts already in the address).
            string a = At(r, addr);
            string tail = string.Join(" ", new[] { At(r, state), At(r, zip) }.Where(x => x != ""));
            string c = At(r, city);
            if (c != "" && !a.Contains(c, StringComparison.OrdinalIgnoreCase)) a = a == "" ? c : a + ", " + c;
            if (tail != "" && !a.Contains(tail, StringComparison.OrdinalIgnoreCase)) a = a == "" ? tail : a + ", " + tail;
            double? la = Num(At(r, lat)), lo = Num(At(r, lon));
            if (a == "" && la == null) continue;
            list.Add((At(r, name), a, la, lo));
        }
        return list;
    }
}
