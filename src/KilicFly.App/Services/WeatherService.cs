using System.Net.Http;
using KilicFly.Core;

namespace KilicFly.App.Services;

/// <summary>Real-world METARs and TAFs from aviationweather.gov (NOAA), cached for 10 minutes.</summary>
public sealed class WeatherService
{
    private static readonly HttpClient Http = CreateClient();
    private readonly Dictionary<string, (Metar? Metar, string? Taf, DateTime At)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("KilicFly/0.2 (MSFS career app)"); // the API asks for a custom user agent
        return h;
    }

    /// <summary>Without internet the last report stays in use this long. After that it says nothing about the weather now.</summary>
    private static readonly TimeSpan Outdated = TimeSpan.FromHours(2);

    public Metar? CachedMetar(string icao) => Usable(icao)?.Metar;
    /// <summary>The first report among these airports, which are given nearest first.</summary>
    public Metar? NearestMetar(IEnumerable<string> icaos) => icaos.Select(CachedMetar).FirstOrDefault(m => m is not null);
    public string? CachedTaf(string icao) => Usable(icao)?.Taf;
    private (Metar? Metar, string? Taf, DateTime At)? Usable(string icao) =>
        _cache.TryGetValue(icao, out var e) && DateTime.UtcNow - e.At < Outdated ? e : null;

    /// <summary>Fetches the airports that aren't cached (one request for METARs, one for TAFs). False when offline.</summary>
    public async Task<bool> RefreshAsync(IEnumerable<string> icaos)
    {
        var now = DateTime.UtcNow;
        var need = icaos.Where(i => i.Length == 4).Select(i => i.ToUpperInvariant()).Distinct()
            .Where(i => !_cache.TryGetValue(i, out var e) || now - e.At > MaxAge).Take(60).ToList();
        if (need.Count == 0) return true;
        try
        {
            var ids = string.Join(",", need);
            var metars = await Http.GetStringAsync($"https://aviationweather.gov/api/data/metar?ids={ids}&format=raw");
            string tafs;
            try { tafs = await Http.GetStringAsync($"https://aviationweather.gov/api/data/taf?ids={ids}&format=raw"); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { tafs = ""; } // the METARs still count

            var m = Metars.SplitReports(metars).Select(Metars.Parse).OfType<Metar>()
                .GroupBy(x => x.Icao).ToDictionary(g => g.Key, g => g.First());
            var t = Metars.SplitReports(tafs).GroupBy(r => Metars.StationOf(r) ?? "").ToDictionary(g => g.Key, g => g.First());
            foreach (var icao in need)
                _cache[icao] = (m.GetValueOrDefault(icao), t.GetValueOrDefault(icao), now); // null = the airport has no weather station
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
