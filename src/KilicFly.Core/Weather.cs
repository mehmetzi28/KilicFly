using System.Globalization;
using System.Text.RegularExpressions;

namespace KilicFly.Core;

public enum FlightCategory { VFR, MVFR, IFR, LIFR }

/// <summary>A decoded METAR. Wind direction is true; null direction means variable.</summary>
public sealed record Metar(
    string Icao, string Raw, DateTime? ObservedUtc, int? WindDir, int WindKt, int? GustKt,
    double? VisibilitySm, int? CeilingFt, IReadOnlyList<string> Weather, int? TempC, int? DewC, double? QnhHpa)
{
    public FlightCategory Category =>
        CeilingFt < 500 || VisibilitySm < 1 ? FlightCategory.LIFR :
        CeilingFt < 1000 || VisibilitySm < 3 ? FlightCategory.IFR :
        CeilingFt <= 3000 || VisibilitySm <= 5 ? FlightCategory.MVFR : FlightCategory.VFR;

    public bool Thunder => Weather.Any(w => w.Contains("TS"));
    public bool Icing => Weather.Any(w => w.Contains("FZ") || w.Contains("SN") || w.Contains("PL") || w.Contains("GR"));
    public int StrongestWind => Math.Max(WindKt, GustKt ?? 0);

    public string Decoded
    {
        get
        {
            var parts = new List<string>
            {
                WindKt == 0 ? "wind calm" :
                    $"wind {(WindDir is { } d ? $"{d:000}\u00b0" : "variable")} {WindKt} kt{(GustKt is { } g ? $" gusting {g}" : "")}",
                VisibilitySm is { } v ? (v >= 6 ? "visibility 10 km or more" : $"visibility {v * 1.609:0.#} km") : "visibility not reported",
                CeilingFt is { } c ? $"ceiling {c:N0} ft" : "no ceiling",
            };
            if (Weather.Count > 0) parts.Add(string.Join(" ", Weather.Select(Metars.DescribeWeather)));
            if (TempC is { } t) parts.Add($"{t}\u00b0C");
            if (QnhHpa is { } q) parts.Add($"QNH {q:0}");
            return $"{Category}: " + string.Join(", ", parts);
        }
    }
}

/// <summary>Parses raw METARs and turns weather into job pay and crosswind warnings.</summary>
public static partial class Metars
{
    /// <summary>Decodes one METAR; null when it isn't one. Never throws: a garbled report must not break the job board.</summary>
    public static Metar? Parse(string raw)
    {
        try { return ParseCore(raw); }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { return null; }
    }

    private static Metar? ParseCore(string raw)
    {
        var tokens = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (tokens.Count > 0 && tokens[0] is "METAR" or "SPECI" or "COR" or "AUTO") tokens.RemoveAt(0);
        if (tokens.Count < 2 || !IcaoRx().IsMatch(tokens[0])) return null;
        var icao = tokens[0];

        DateTime? observed = null;
        int? dir = null, gust = null, ceiling = null, temp = null, dew = null;
        var wind = 0;
        double? vis = null, qnh = null;
        var wx = new List<string>();

        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t is "RMK" or "TEMPO" or "BECMG" or "NOSIG" or "TREND") break;
            Match m;
            if ((m = TimeRx().Match(t)).Success)
            {
                var now = DateTime.UtcNow;
                var day = int.Parse(m.Groups[1].Value);
                var month = day > now.Day + 1 ? now.AddMonths(-1) : now;
                if (day <= DateTime.DaysInMonth(month.Year, month.Month))
                    observed = new DateTime(month.Year, month.Month, day, int.Parse(m.Groups[2].Value) % 24, int.Parse(m.Groups[3].Value) % 60, 0, DateTimeKind.Utc);
            }
            else if ((m = WindRx().Match(t)).Success)
            {
                var factor = m.Groups[4].Value switch { "MPS" => 1.944, "KMH" => 0.54, _ => 1.0 };
                dir = m.Groups[1].Value == "VRB" ? null : int.Parse(m.Groups[1].Value);
                wind = (int)Math.Round(int.Parse(m.Groups[2].Value) * factor);
                gust = m.Groups[3].Success ? (int)Math.Round(int.Parse(m.Groups[3].Value) * factor) : null;
            }
            else if (t == "CAVOK") vis = 6.2;
            else if (MetersVisRx().IsMatch(t) && vis is null) vis = int.Parse(t[..4]) / 1609.344;
            else if (t.EndsWith("SM") && vis is null)
            {
                // "1 1/2SM" arrives as two tokens.
                var whole = i > 1 && int.TryParse(tokens[i - 1], out var w) && w < 10 ? w : 0;
                vis = whole + ParseSm(t[..^2]);
            }
            else if ((m = CloudRx().Match(t)).Success)
            {
                var baseFt = int.Parse(m.Groups[2].Value) * 100;
                if (m.Groups[1].Value is "BKN" or "OVC" or "VV" && (ceiling is null || baseFt < ceiling)) ceiling = baseFt;
            }
            else if ((m = TempRx().Match(t)).Success)
            {
                temp = SignedTemp(m.Groups[1].Value);
                dew = m.Groups[2].Success && m.Groups[2].Value.Length > 0 ? SignedTemp(m.Groups[2].Value) : null;
            }
            else if (t.Length == 5 && t[0] == 'Q' && int.TryParse(t[1..], out var hpa)) qnh = hpa;
            else if (t.Length == 5 && t[0] == 'A' && int.TryParse(t[1..], out var inHg)) qnh = inHg / 100.0 * 33.8639;
            else if (WxRx().IsMatch(t)) wx.Add(t);
        }
        return new Metar(icao, raw.Trim(), observed, dir, wind, gust, vis, ceiling, wx, temp, dew, qnh);
    }

    /// <summary>Splits an aviationweather.gov "format=raw" answer into one string per report (TAFs span several lines).</summary>
    public static IReadOnlyList<string> SplitReports(string text)
    {
        var reports = new List<string>();
        foreach (var line in text.Replace("\r", "").Split('\n'))
        {
            if (line.Trim().Length == 0) continue;
            if (char.IsWhiteSpace(line[0]) && reports.Count > 0) reports[^1] += " " + line.Trim();
            else reports.Add(line.Trim());
        }
        return reports;
    }

    /// <summary>The ICAO code a raw METAR or TAF is for.</summary>
    public static string? StationOf(string report) =>
        report.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(t => t is not ("METAR" or "SPECI" or "TAF" or "AMD" or "COR") && IcaoRx().IsMatch(t));

    /// <summary>Extra pay for flying into (or out of) bad weather, like NeoFly. The worse end counts. 1.0 = none.</summary>
    public static (double Factor, string Why) PayFactor(Metar? dep, Metar? arr)
    {
        double Score(Metar? m) => m is null ? 0 :
            (m.Category switch { FlightCategory.MVFR => 0.05, FlightCategory.IFR => 0.15, FlightCategory.LIFR => 0.25, _ => 0 })
            + (m.Thunder ? 0.10 : 0) + (m.Icing ? 0.10 : 0) + (m.StrongestWind >= 25 ? 0.05 : 0);
        var worst = Score(dep) >= Score(arr) ? dep : arr;
        var bonus = Math.Min(0.4, Math.Max(Score(dep), Score(arr)));
        if (worst is null || bonus <= 0) return (1, "");
        var why = new List<string>();
        if (worst.Category != FlightCategory.VFR) why.Add(worst.Category.ToString());
        if (worst.Thunder) why.Add("thunderstorms");
        if (worst.Icing) why.Add("snow or icing");
        if (worst.StrongestWind >= 25) why.Add($"wind {worst.StrongestWind} kt");
        return (1 + bonus, $"+{bonus:P0} weather pay at {worst.Icao} ({string.Join(", ", why)})");
    }

    /// <summary>Crosswind the aircraft can handle, by license class.</summary>
    public static int CrosswindLimitKt(string license) => license switch
    {
        "SEP" => 15,
        "MEP" => 20,
        "TP" => 25,
        _ => 33,
    };

    /// <summary>
    /// The runway end facing the wind with the least crosswind (gusts count), with its head and cross components.
    /// Runways shorter than the aircraft needs are left out unless there is nothing else, and where the
    /// crosswind is about the same the longest runway wins.
    /// </summary>
    public static (string Runway, int CrossKt, int HeadKt)? BestRunway(Metar m, IReadOnlyList<RunwayRef> runways, int minLengthFt = 0)
    {
        if (m.WindDir is not { } dir) return null;
        var speed = m.StrongestWind;
        var ends = new List<(string Name, int Cross, int Head, double LengthFt)>();
        foreach (var rw in runways)
        {
            var hdg = Geo.BearingDeg(rw.LeLat, rw.LeLon, rw.HeLat, rw.HeLon);
            var length = Geo.DistanceNm(rw.LeLat, rw.LeLon, rw.HeLat, rw.HeLon) * 6076;
            var names = rw.Name.Split('/');
            foreach (var (name, heading) in new[] { (names[0], hdg), (names[^1], (hdg + 180) % 360) })
            {
                var angle = (dir - heading) * Math.PI / 180;
                var head = (int)Math.Round(Math.Cos(angle) * speed);
                if (head >= 0 && !string.IsNullOrWhiteSpace(name))
                    ends.Add((name.Trim(), (int)Math.Round(Math.Abs(Math.Sin(angle) * speed)), head, length));
            }
        }
        if (ends.Any(e => e.LengthFt >= minLengthFt)) ends.RemoveAll(e => e.LengthFt < minLengthFt);
        if (ends.Count == 0) return null;
        var least = ends.Min(e => e.Cross);
        var best = ends.Where(e => e.Cross <= least + 2).OrderByDescending(e => e.LengthFt).ThenByDescending(e => e.Head).First();
        return (best.Name, best.Cross, best.Head);
    }

    public static string DescribeWeather(string code)
    {
        var intensity = code.StartsWith('+') ? "heavy " : code.StartsWith('-') ? "light " : "";
        var c = code.TrimStart('+', '-');
        var words = new List<string>();
        // Two letters at a time: TSGR is a thunderstorm with hail, and the SG in the middle isn't snow grains.
        for (var i = 0; i + 1 < c.Length; i += 2)
            if (WeatherWords.TryGetValue(c.Substring(i, 2), out var word)) words.Add(word);
        return intensity + (words.Count > 0 ? string.Join(" ", words) : code);
    }

    private static readonly Dictionary<string, string> WeatherWords = new[]
                 {
                     ("VC", "nearby"), ("TS", "thunderstorm"), ("SH", "showers of"), ("FZ", "freezing"), ("BL", "blowing"), ("MI", "shallow"),
                     ("BC", "patches of"), ("DR", "drifting"), ("DZ", "drizzle"), ("RA", "rain"), ("SN", "snow"), ("SG", "snow grains"),
                     ("PL", "ice pellets"), ("GR", "hail"), ("GS", "small hail"), ("BR", "mist"), ("FG", "fog"), ("HZ", "haze"),
                     ("FU", "smoke"), ("DU", "dust"), ("SA", "sand"), ("SQ", "squalls"), ("UP", "precipitation"),
                     ("PR", "partial"), ("IC", "ice crystals"), ("VA", "volcanic ash"), ("PY", "spray"), ("PO", "dust whirls"),
                     ("FC", "funnel cloud"), ("SS", "sandstorm"), ("DS", "duststorm"),
                 }.ToDictionary(x => x.Item1, x => x.Item2);

    private static double ParseSm(string s)
    {
        s = s.TrimStart('P', 'M');
        if (s.Contains('/'))
        {
            var p = s.Split('/');
            return p.Length == 2 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
                   double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? n / d : 10;
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 10;
    }

    private static int SignedTemp(string s) => s.StartsWith('M') ? -int.Parse(s[1..]) : int.Parse(s);

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{3}$")] private static partial Regex IcaoRx();
    [GeneratedRegex(@"^(\d{2})(\d{2})(\d{2})Z$")] private static partial Regex TimeRx();
    [GeneratedRegex(@"^(\d{3}|VRB)(\d{2,3})(?:G(\d{2,3}))?(KT|MPS|KMH)$")] private static partial Regex WindRx();
    [GeneratedRegex(@"^\d{4}(NDV)?$")] private static partial Regex MetersVisRx();
    [GeneratedRegex(@"^(FEW|SCT|BKN|OVC|VV)(\d{3})")] private static partial Regex CloudRx();
    [GeneratedRegex(@"^(M?\d{2})/(M?\d{2})?$")] private static partial Regex TempRx();
    [GeneratedRegex(@"^[+-]?(VC)?(MI|PR|BC|DR|BL|SH|TS|FZ)?(DZ|RA|SN|SG|IC|PL|GR|GS|UP|BR|FG|FU|VA|DU|SA|HZ|PY|PO|SQ|FC|SS|DS)*$")] private static partial Regex WxRx();
}
