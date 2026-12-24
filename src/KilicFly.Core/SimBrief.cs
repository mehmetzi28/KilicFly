using System.Globalization;
using System.Text.Json;

namespace KilicFly.Core;

/// <summary>The parts of a SimBrief flight plan (OFP) that KilicFly uses. Weights are in pounds.</summary>
public sealed record SimBriefPlan(
    string Origin, string Destination, string? Alternate, string AircraftIcao, string AircraftName,
    string Route, int CruiseFt, double RampFuelLbs, double PayloadLbs, int Pax, double CargoLbs,
    double? DistanceNm, string? FlightNumber, string? PlnUrl, string? PlnFileName, DateTime? GeneratedUtc)
{
    public string Summary =>
        $"{Origin} \u2192 {Destination} in {Wording.A(AircraftIcao)}, {(CruiseFt >= 18000 ? $"FL{CruiseFt / 100:000}" : $"{CruiseFt:N0} ft")}, " +
        $"block fuel {RampFuelLbs:N0} lb, payload {PayloadLbs:N0} lb{(Pax > 0 ? $" ({Pax} pax)" : "")}";

    public bool Matches(string dep, string arr) =>
        Origin.Equals(dep.Trim(), StringComparison.OrdinalIgnoreCase) && Destination.Equals(arr.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads SimBrief's latest-OFP JSON and builds dispatch links. No network code here.</summary>
public static class SimBrief
{
    public const double KgToLbs = 2.20462;

    /// <summary>The latest OFP of a pilot: a number is a SimBrief user id, anything else a username.</summary>
    public static string LatestPlanUrl(string user)
    {
        var u = user.Trim();
        var key = u.All(char.IsDigit) ? "userid" : "username";
        return $"https://www.simbrief.com/api/xml.fetcher.php?{key}={Uri.EscapeDataString(u)}&json=1";
    }

    /// <summary>Opens SimBrief's dispatch page with the job filled in (airports, aircraft, passengers or cargo, and the airline flight if it is one).</summary>
    public static string DispatchUrl(string orig, string dest, string? aircraftIcao, int pax, double cargoLbs,
        string? airlineIcao = null, string? flightNumber = null, string? callsign = null)
    {
        var q = new List<string> { $"orig={orig}", $"dest={dest}", "units=LBS" };
        if (!string.IsNullOrWhiteSpace(aircraftIcao)) q.Add($"type={Uri.EscapeDataString(aircraftIcao)}");
        if (pax > 0) q.Add($"pax={pax}");
        if (cargoLbs > 0) q.Add("cargo=" + (cargoLbs / 1000).ToString("0.###", CultureInfo.InvariantCulture)); // SimBrief wants thousands
        if (!string.IsNullOrWhiteSpace(airlineIcao)) q.Add($"airline={Uri.EscapeDataString(airlineIcao)}");
        if (!string.IsNullOrWhiteSpace(flightNumber)) q.Add($"fltnum={Uri.EscapeDataString(flightNumber)}");
        if (!string.IsNullOrWhiteSpace(callsign)) q.Add($"callsign={Uri.EscapeDataString(callsign)}");
        return "https://dispatch.simbrief.com/options/custom?" + string.Join("&", q);
    }

    /// <summary>
    /// True when a plan is the one the pilot just generated: for this route, and newer than their latest plan from
    /// before (null when they had none).
    /// </summary>
    public static bool IsNewPlan(SimBriefPlan plan, string dep, string arr, DateTime? before) =>
        plan.Matches(dep, arr) && (before is null || plan.GeneratedUtc > before);

    /// <summary>Parses the JSON from <see cref="LatestPlanUrl"/>. Throws <see cref="FormatException"/> with SimBrief's own message on errors.</summary>
    public static SimBriefPlan Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var status = Str(root, "fetch", "status");
        if (status is not null && !status.Equals("Success", StringComparison.OrdinalIgnoreCase))
            throw new FormatException(status.StartsWith("Error", StringComparison.OrdinalIgnoreCase) ? status : $"SimBrief: {status}");

        var origin = Str(root, "origin", "icao_code") ?? throw new FormatException("The SimBrief plan has no departure airport.");
        var dest = Str(root, "destination", "icao_code") ?? throw new FormatException("The SimBrief plan has no destination.");
        var kg = (Str(root, "params", "units") ?? "lbs").StartsWith("kg", StringComparison.OrdinalIgnoreCase);
        double W(params string[] path) => Num(root, path) * (kg ? KgToLbs : 1);

        string? plnUrl = null, plnName = null;
        if (root.TryGetProperty("fms_downloads", out var fms) && fms.ValueKind == JsonValueKind.Object)
        {
            var dir = Str(fms, "directory") ?? "";
            // MSFS plans: "mfs" in the classic API; other MSFS keys are matched by their display name.
            foreach (var p in fms.EnumerateObject().OrderBy(p => p.Name == "mfs" ? 0 : 1))
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                var name = Str(p.Value, "name") ?? "";
                var link = Str(p.Value, "link");
                if (link is null) continue;
                if (p.Name == "mfs" || name.Contains("Microsoft Flight Simulator", StringComparison.OrdinalIgnoreCase) || name.Contains("MSFS", StringComparison.OrdinalIgnoreCase))
                {
                    plnName = link;
                    plnUrl = link.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? link : dir + link;
                    break;
                }
            }
        }

        DateTime? generated = long.TryParse(Str(root, "params", "time_generated"), out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime : null;
        var airline = Str(root, "general", "icao_airline");
        var number = Str(root, "general", "flight_number");

        return new SimBriefPlan(
            Origin: origin.ToUpperInvariant(),
            Destination: dest.ToUpperInvariant(),
            Alternate: Str(root, "alternate", "icao_code"),
            AircraftIcao: Str(root, "aircraft", "icaocode") ?? Str(root, "aircraft", "icao_code") ?? "",
            AircraftName: Str(root, "aircraft", "name") ?? "",
            Route: Str(root, "general", "route") ?? "",
            CruiseFt: (int)Num(root, "general", "initial_altitude"),
            RampFuelLbs: W("fuel", "plan_ramp"),
            PayloadLbs: W("weights", "payload"),
            Pax: (int)Num(root, "weights", "pax_count"),
            CargoLbs: W("weights", "cargo"),
            DistanceNm: Num(root, "general", "route_distance") is var d and > 0 ? d : null,
            FlightNumber: number is null ? null : (airline ?? "") + number,
            PlnUrl: plnUrl,
            PlnFileName: plnName,
            GeneratedUtc: generated);
    }

    // SimBrief sends empty fields as {} and numbers as strings, so read defensively.
    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var p in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        }
        return e.ValueKind switch
        {
            JsonValueKind.String => e.GetString() is { Length: > 0 } s ? s.Trim() : null,
            JsonValueKind.Number => e.GetRawText(),
            _ => null,
        };
    }

    private static double Num(JsonElement e, params string[] path) =>
        double.TryParse(Str(e, path), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
