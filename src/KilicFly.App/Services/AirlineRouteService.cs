using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using KilicFly.Core;
using KilicFly.Data;

namespace KilicFly.App.Services;

/// <summary>
/// Downloads the list of real airline flights (kept for a week, so it also works offline) and asks adsb.lol
/// which of them are in the air. Both are free and need no account.
/// </summary>
public sealed class AirlineRouteService
{
    private const string RoutesUrl = "https://vrs-standing-data.adsb.lol/routes.csv.gz";
    private const string AirlinesUrl = "https://raw.githubusercontent.com/vradarserver/standing-data/main/airlines/schema-01/airlines.csv";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly HttpClient Http = CreateClient();

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KilicFly", "airlines");

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("KilicFly/0.2 (MSFS career app)");
        return h;
    }

    /// <summary>The flights leaving an airport. Throws HttpRequestException or TaskCanceledException when there is no list yet and no internet.</summary>
    public async Task<List<AirlineFlight>> LeavingAsync(string dep)
    {
        var routes = await FileAsync(RoutesUrl, "routes.csv.gz");
        var airlines = await FileAsync(AirlinesUrl, "airlines.csv");
        return await Task.Run(() =>
        {
            using var reader = new StreamReader(new GZipStream(File.OpenRead(routes), CompressionMode.Decompress));
            return AirlineRoutes.Leaving(reader, AirlineRoutes.ReadAirlines(airlines), dep);
        });
    }

    /// <summary>What flies within 250 nm of the airport now (callsign -> aircraft type). Null when adsb.lol can't be reached.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> LiveAsync(AirportRef near)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return AirlineRoutes.ReadLive(await Http.GetStringAsync(string.Create(CultureInfo.InvariantCulture,
                $"https://api.adsb.lol/v2/lat/{near.Lat:0.####}/lon/{near.Lon:0.####}/dist/250"), limit.Token));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<string> FileAsync(string url, string name)
    {
        var path = Path.Combine(Folder, name);
        var have = File.Exists(path);
        if (have && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < MaxAge) return path;
        try
        {
            var bytes = await Http.GetByteArrayAsync(url);
            Directory.CreateDirectory(Folder);
            // Never a half-written list: the old one stays until the new one is complete.
            await File.WriteAllBytesAsync(path + ".new", bytes);
            File.Move(path + ".new", path, overwrite: true);
        }
        catch (Exception ex) when (have && ex is (HttpRequestException or TaskCanceledException or IOException))
        {
            // An old list beats none.
        }
        return path;
    }
}
