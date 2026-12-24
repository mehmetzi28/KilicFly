using System.Text.Json;

namespace KilicFly.Data;

/// <summary>One leg a real airline flies. Callsign is what the crew uses on the radio, such as THY1 or THY9GR.</summary>
public sealed record AirlineFlight(string Callsign, string AirlineIcao, string FlightNumber, string AirlineIata, string Airline, string Dep, string Arr)
{
    /// <summary>TK1 when the callsign holds the ticket number. Many airlines fly under a scrambled one, and then only the callsign is known.</summary>
    public string Name => AirlineIata.Length > 0 && FlightNumber.All(char.IsDigit) ? AirlineIata + FlightNumber : Callsign;

    private static readonly HashSet<string> CargoAirlines = ["FDX", "UPS", "DHK", "BCS", "DHX", "GTI", "CKS", "ABX", "NCA", "PAC"]; // no "cargo" in their names
    public bool IsCargo => Airline.Contains("cargo", StringComparison.OrdinalIgnoreCase) || CargoAirlines.Contains(AirlineIcao);
}

/// <summary>
/// Real airline flights, from the open standing data of Virtual Radar Server: which airline flies between which
/// airports under which callsign. It has no routes (waypoints) and no dates, so some flights in it are no longer flown.
/// </summary>
public static class AirlineRoutes
{
    /// <summary>
    /// Reads airlines.csv (Code,Name,ICAO,IATA,...) into code -> (name, IATA code). Throws InvalidDataException when the
    /// file is something else, such as the sign-in page of a hotel network.
    /// </summary>
    public static IReadOnlyDictionary<string, (string Name, string Iata)> ReadAirlines(string path)
    {
        var airlines = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in AirportImporter.ReadCsv(path))
        {
            if (!row.TryGetValue("Code", out var code) || !row.TryGetValue("Name", out var name) || !row.TryGetValue("IATA", out var iata))
                throw new InvalidDataException("The list of airlines is damaged.");
            airlines[code] = (name.Trim(), iata.Trim());
        }
        if (airlines.Count == 0) throw new InvalidDataException("The list of airlines is empty.");
        return airlines;
    }

    /// <summary>
    /// The flights leaving an airport, from routes.csv (Callsign,Code,Number,AirlineCode,AirportCodes). A flight with
    /// stops (LTFM-SKBO-MPTO-LTFM) counts as the leg that leaves this airport.
    /// </summary>
    public static List<AirlineFlight> Leaving(TextReader routes, IReadOnlyDictionary<string, (string Name, string Iata)> airlines, string dep)
    {
        var flights = new List<AirlineFlight>();
        while (routes.ReadLine() is { } line)
        {
            // 600,000 lines: most are out before they are taken apart.
            if (!line.Contains(dep, StringComparison.Ordinal)) continue;
            var f = line.Split(',');
            if (f.Length < 5) continue;
            var stops = f[4].Trim().Split('-');
            for (var i = 0; i < stops.Length - 1; i++)
            {
                if (stops[i] != dep || stops[i + 1] == dep) continue;
                var (name, iata) = airlines.TryGetValue(f[3], out var a) ? a : (f[3], "");
                flights.Add(new AirlineFlight(f[0], f[3], f[2], iata, name, dep, stops[i + 1]));
                break;
            }
        }
        return flights;
    }

    /// <summary>
    /// One flight per airline and destination, in the order they came. The one kept is in the air now if any is, else one
    /// with a ticket number rather than a scrambled callsign.
    /// </summary>
    public static IEnumerable<T> OnePerAirport<T>(IEnumerable<T> rows, Func<T, AirlineFlight> flight, Func<T, bool> inTheAir) =>
        rows.GroupBy(r => (flight(r).AirlineIcao, flight(r).Dep, flight(r).Arr))
            .Select(g => g.OrderByDescending(inTheAir).ThenByDescending(r => flight(r).Name != flight(r).Callsign).First());

    /// <summary>Callsign -> aircraft type of what is flying, from adsb.lol's aircraft list.</summary>
    public static IReadOnlyDictionary<string, string> ReadLive(string json)
    {
        var live = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("ac", out var list) || list.ValueKind != JsonValueKind.Array) return live;
        foreach (var a in list.EnumerateArray())
        {
            if (Text(a, "flight") is not { Length: > 0 } callsign) continue;
            if (Text(a, "alt_baro") == "ground") continue;
            live[callsign] = Text(a, "t") ?? "";
        }
        return live;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : null;
}
