using System.Globalization;
using System.Security;
using System.Text;

namespace KilicFly.Core;

/// <summary>A radio navaid from OurAirports navaids.csv.</summary>
public sealed record Navaid(string Ident, string Name, string Type, double Lat, double Lon, string? Region, string Usage,
    double? FrequencyKhz = null, double? MagVarDeg = null)
{
    public bool IsVor => Type is "VOR" or "VOR-DME" or "VORTAC";
}

/// <summary>An airport as the planner needs it.</summary>
public sealed record PlanAirport(string Icao, string Name, double Lat, double Lon, int ElevationFt, IReadOnlyList<RunwayRef> Runways);

public sealed record PlanWaypoint(string Ident, string Kind, double Lat, double Lon, string? Region, int AltitudeFt, string Name = "");

public sealed record FlightPlanModel(
    PlanAirport Departure,
    PlanAirport Arrival,
    string? DepartureRunway,
    string? ArrivalRunway,
    int CruiseAltFt,
    string RouteType,
    IReadOnlyList<PlanWaypoint> Waypoints, // airport, enroute navaids, airport
    double DirectNm,
    double RouteNm,
    int EteMinutes,
    bool Vfr = false)
{
    /// <summary>What the pilot should know about the plan: the wind behind the runways, and weather too bad for VFR.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public string AltitudeText => CruiseAltFt >= 18_000 ? $"FL{CruiseAltFt / 100:000}" : $"{CruiseAltFt:N0} ft";

    public string RouteText => Waypoints.Count <= 2 ? "DCT" : string.Join(" ", Waypoints.Skip(1).SkipLast(1).Select(w => w.Ident));

    public string Summary =>
        $"{Departure.Icao}{(DepartureRunway is null ? "" : $" rwy {DepartureRunway}")} \u2192 {RouteText} \u2192 " +
        $"{Arrival.Icao}{(ArrivalRunway is null ? "" : $" rwy {ArrivalRunway}")}, {(Vfr ? "VFR" : "IFR")}, cruise {AltitudeText}, " +
        $"{RouteNm:F0} nm, about {EteMinutes / 60}:{EteMinutes % 60:00}";

    public string FileName => $"KilicFly {Departure.Icao}-{Arrival.Icao}.pln";
}

/// <summary>
/// Builds a realistic plan from what OurAirports has: VFR for small planes and IFR for the rest, VOR-to-VOR
/// routing along the great circle, a cruise level that suits the aircraft and the distance and follows the
/// semicircular rule, and the runways that face the wind (or the route when it's calm or unknown). There are no airways or SIDs/STARs
/// in the free data; the sim's ATC and GPS add procedures on top.
/// </summary>
public static class FlightPlanner
{
    private const double EarthNm = 3440.065;

    /// <summary>The highest level the type would normally cruise at (not its certified ceiling).</summary>
    public static int CruiseCeilingFt(AircraftType? t) => t?.IcaoType switch
    {
        null => 9_000,
        "J3" => 5_000,
        "XCUB" or "DHC2" or "C152" => 8_000,
        "C172" or "P28A" or "DR40" => 10_000,
        "DA40" or "SR22" or "BE36" or "C208" or "KODI" or "DHC6" => 12_000,
        "BE58" or "PA34" or "DA62" => 16_000,
        "AT76" or "DH8D" => 25_000,
        "B350" => 27_000,
        "PC12" => 28_000,
        "TBM9" => 30_000,
        "HDJT" or "C25C" => 41_000,
        "C700" => 43_000,
        "B78X" or "B77W" or "A35K" or "B748" => 41_000,
        "A21N" or "A20N" => 39_000,
        _ => t.License switch { "RJ" or "AL" => 37_000, "TP" => 25_000, "MEP" => 16_000, _ => 10_000 },
    };

    /// <summary>Small planes, which cruise below 18,000 ft, fly VFR. An unknown aircraft is planned as a small one.</summary>
    public static bool FliesVfr(AircraftType? t) => CruiseCeilingFt(t) < 18_000;

    private static (double ClimbFtPerNm, double DescentFtPerNm, double CruiseShare) Profile(AircraftType? t) =>
        t?.License switch
        {
            "RJ" or "AL" => (270, 330, 0.9),
            "TP" => (310, 330, 0.8),
            "MEP" => (380, 330, 0.65),
            _ => (400, 320, 0.6),
        };

    /// <summary>
    /// Cruise level: high enough to be worth the climb, low enough to leave a cruise segment, at least
    /// 2,000 ft above the higher airport, and on the semicircular rule (odd thousands eastbound, even westbound,
    /// and 500 ft more for VFR).
    /// </summary>
    public static int CruiseAltitude(AircraftType? t, double directNm, double courseTrue, int depElevFt, int arrElevFt, bool vfr)
    {
        var (climb, descent, share) = Profile(t);
        var field = Math.Max(depElevFt, arrElevFt);
        var reachable = field + directNm * share / (1 / climb + 1 / descent);
        var floor = Math.Max(3_000, field + 2_000);
        var target = Math.Max(floor, Math.Min(reachable, CruiseCeilingFt(t)));

        var eastbound = Norm(courseTrue) < 180;
        var extra = vfr ? 500 : 0;
        int Level(int thousands) => thousands * 1_000 + extra;
        bool Valid(int thousands) => eastbound ? thousands % 2 == 1 : thousands % 2 == 0;

        var down = (int)Math.Floor((target - extra) / 1_000);
        while (down > 0 && !Valid(down)) down--;
        if (Level(down) >= floor) return Level(down);
        var up = (int)Math.Ceiling((floor - extra) / 1_000.0);
        while (!Valid(up)) up++;
        return Level(up);
    }

    /// <summary>The runway end whose heading is closest to the course (departure: the initial course; arrival: the final one).</summary>
    public static string? BestRunwayEnd(PlanAirport a, double courseTrue)
    {
        string? best = null;
        var bestDiff = double.MaxValue;
        foreach (var r in a.Runways)
        {
            var parts = r.Name.Split('/');
            if (parts.Length != 2) continue;
            var leToHe = Geo.BearingDeg(r.LeLat, r.LeLon, r.HeLat, r.HeLon);
            foreach (var (name, hdg) in new[] { (parts[0], leToHe), (parts[1], Norm(leToHe + 180)) })
            {
                var length = Geo.DistanceNm(r.LeLat, r.LeLon, r.HeLat, r.HeLon) * 6076;
                // Prefer alignment, then length: a 10 degree better line-up is worth about 3,000 ft of runway.
                var diff = Math.Abs(Geo.HeadingDiff(hdg, courseTrue)) - length / 300;
                if (diff < bestDiff && !string.IsNullOrWhiteSpace(name)) { bestDiff = diff; best = name.Trim(); }
            }
        }
        return best;
    }

    /// <summary>Wind lighter than this doesn't decide the runway.</summary>
    private const int CalmBelowKt = 5;

    /// <summary>The runway for the current wind, or for the course when the wind is calm, variable or unknown.</summary>
    private static string? PickRunway(PlanAirport a, double courseTrue, AircraftType? type, Metar? weather, List<string> notes)
    {
        if (weather is null || weather.StrongestWind < CalmBelowKt ||
            Metars.BestRunway(weather, a.Runways, type?.MinRunwayFt ?? 0) is not { } best)
            return BestRunwayEnd(a, courseTrue);
        var from = weather.Icao == a.Icao ? "" : $" (reported at {weather.Icao})";
        var gusts = weather.GustKt is { } g ? $" gusting {g}" : "";
        var note = $"Runway {best.Runway} at {a.Icao} for the wind: {weather.WindDir:000}\u00b0 {weather.WindKt} kt{gusts}{from}.";
        if (!notes.Contains(note)) notes.Add(note);
        return best.Runway;
    }

    private static void WarnIfTooBadForVfr(List<string> notes, params Metar?[] weather)
    {
        foreach (var m in weather.OfType<Metar>().Where(m => m.Category is FlightCategory.IFR or FlightCategory.LIFR).DistinctBy(m => m.Icao))
            notes.Add($"\u26a0 The weather at {m.Icao} is too bad for VFR right now. {m.Decoded}.");
    }

    /// <summary>VORs roughly every 50 nm (low level) or 120 nm (high level) along the great circle.</summary>
    public static IReadOnlyList<Navaid> PickVors(PlanAirport dep, PlanAirport arr, IEnumerable<Navaid> navaids, bool high)
    {
        var direct = Geo.DistanceNm(dep.Lat, dep.Lon, arr.Lat, arr.Lon);
        if (direct < 40) return [];
        var spacing = high ? 120.0 : 50.0;
        var corridor = Math.Max(10, direct * 0.12);

        var usable = navaids
            .Where(n => n.IsVor && (high ? n.Usage is "HI" or "BOTH" or "" : n.Usage is "LO" or "BOTH" or ""))
            .Select(n => (n, at: AlongTrack(dep, arr, n.Lat, n.Lon), xt: Math.Abs(CrossTrack(dep, arr, n.Lat, n.Lon))))
            .Where(x => x.xt <= corridor && x.at > 10 && x.at < direct - 10)
            .ToList();

        var picks = new List<(Navaid n, double at)>();
        var legs = Math.Max(1, (int)Math.Round(direct / spacing));
        for (var i = 1; i < legs; i++)
        {
            var targetAt = direct * i / legs;
            var minAt = picks.Count > 0 ? picks[^1].at + spacing * 0.4 : 10;
            var best = usable
                .Where(x => x.at >= minAt && Math.Abs(x.at - targetAt) <= spacing * 0.5)
                .OrderBy(x => Math.Abs(x.at - targetAt) + x.xt * 2)
                .FirstOrDefault();
            if (best.n is not null) picks.Add((best.n, best.at));
        }

        // Keep the route within 10 % of direct: drop the worst detour until it is.
        var route = picks.Select(p => p.n).ToList();
        while (route.Count > 0 && RouteLength(dep, arr, route) > direct * 1.10)
        {
            var worst = route.OrderByDescending(n => Math.Abs(CrossTrack(dep, arr, n.Lat, n.Lon))).First();
            route.Remove(worst);
        }
        return route;
    }

    public static FlightPlanModel Build(PlanAirport dep, PlanAirport arr, AircraftType? type, IEnumerable<Navaid> navaids, Mission? mission = null,
        Metar? depWeather = null, Metar? arrWeather = null)
    {
        if (mission is not null) return BuildMission(dep, type, mission, depWeather);
        var direct = Geo.DistanceNm(dep.Lat, dep.Lon, arr.Lat, arr.Lon);
        var course = Geo.BearingDeg(dep.Lat, dep.Lon, arr.Lat, arr.Lon);
        var vfr = FliesVfr(type);
        var alt = CruiseAltitude(type, direct, course, dep.ElevationFt, arr.ElevationFt, vfr);
        var vors = PickVors(dep, arr, navaids, high: alt >= 18_000);

        var points = new List<PlanWaypoint> { new(dep.Icao, "Airport", dep.Lat, dep.Lon, null, dep.ElevationFt, dep.Name) };
        points.AddRange(vors.Select(v => new PlanWaypoint(v.Ident, v.Region is null ? "User" : "VOR", v.Lat, v.Lon, v.Region, alt, v.Name)));
        points.Add(new(arr.Icao, "Airport", arr.Lat, arr.Lon, null, arr.ElevationFt, arr.Name));

        var first = points[1];
        var last = points[^2];
        var notes = new List<string>();
        var depRwy = PickRunway(dep, Geo.BearingDeg(dep.Lat, dep.Lon, first.Lat, first.Lon), type, depWeather, notes);
        var arrRwy = PickRunway(arr, Geo.BearingDeg(last.Lat, last.Lon, arr.Lat, arr.Lon), type, arrWeather, notes);

        if (vfr) WarnIfTooBadForVfr(notes, depWeather, arrWeather);

        var routeNm = RouteLength(dep, arr, vors);
        var cruise = Math.Max(60, type?.CruiseKts ?? 110);
        var ete = (int)Math.Round(routeNm / cruise * 60 + 12);
        var routeType = vors.Count == 0 ? "Direct" : "VOR";
        return new FlightPlanModel(dep, arr, depRwy, arrRwy, alt, routeType, points, direct, routeNm, ete, vfr) { Notes = notes };
    }

    /// <summary>A visual flight from an airport past the mission's places and back.</summary>
    private static FlightPlanModel BuildMission(PlanAirport home, AircraftType? type, Mission mission, Metar? weather)
    {
        var places = mission.PlanPoints;
        var route = places.Select(p => (p.Lat, p.Lon)).Prepend((home.Lat, home.Lon)).Append((home.Lat, home.Lon)).ToList();
        var nm = route.Zip(route.Skip(1), (a, b) => Geo.DistanceNm(a.Item1, a.Item2, b.Item1, b.Item2)).Sum();
        var outbound = Geo.BearingDeg(home.Lat, home.Lon, places[0].Lat, places[0].Lon);
        var alt = mission.Kind == JobKind.Skydiving ? (int)Math.Ceiling((home.ElevationFt + mission.DropAglFt) / 500.0) * 500
            : CruiseAltitude(type, nm / (places.Count + 1), outbound, home.ElevationFt, home.ElevationFt, vfr: true);
        var points = new List<PlanWaypoint> { new(home.Icao, "Airport", home.Lat, home.Lon, null, home.ElevationFt, home.Name) };
        points.AddRange(places.Select((p, i) => new PlanWaypoint($"STOP{i + 1}", "User", p.Lat, p.Lon, null, alt, p.Icao)));
        points.Add(points[0]);
        var minutes = (int)Math.Round(nm / Math.Max(60, type?.CruiseKts ?? 110) * 60 + 12);
        var notes = new List<string>();
        var takeoff = PickRunway(home, outbound, type, weather, notes);
        var landing = PickRunway(home, Geo.BearingDeg(places[^1].Lat, places[^1].Lon, home.Lat, home.Lon), type, weather, notes);
        WarnIfTooBadForVfr(notes, weather);
        return new FlightPlanModel(home, home, takeoff, landing, alt, "Direct", points, 0, nm, minutes, Vfr: true) { Notes = notes };
    }

    // ---------- the .PLN file ----------

    /// <summary>The plan as an MSFS (AceXML) flight plan file, which both MSFS 2020 and 2024 open.</summary>
    public static string ToPln(FlightPlanModel p)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<SimBase.Document Type=\"AceXML\" version=\"1,0\">");
        sb.AppendLine("    <Descr>AceXML Document</Descr>");
        sb.AppendLine("    <FlightPlan.FlightPlan>");
        Tag(sb, 2, "Title", $"{p.Departure.Icao} to {p.Arrival.Icao}");
        Tag(sb, 2, "FPType", p.Vfr ? "VFR" : "IFR");
        Tag(sb, 2, "RouteType", p.RouteType);
        Tag(sb, 2, "CruisingAlt", p.CruiseAltFt.ToString("F3", CultureInfo.InvariantCulture));
        Tag(sb, 2, "DepartureID", p.Departure.Icao);
        Tag(sb, 2, "DepartureLLA", Lla(p.Departure.Lat, p.Departure.Lon, p.Departure.ElevationFt));
        Tag(sb, 2, "DestinationID", p.Arrival.Icao);
        Tag(sb, 2, "DestinationLLA", Lla(p.Arrival.Lat, p.Arrival.Lon, p.Arrival.ElevationFt));
        Tag(sb, 2, "Descr", $"{p.Departure.Icao}, {p.Arrival.Icao} (KilicFly: {p.RouteText}, {p.AltitudeText})");
        if (p.DepartureRunway is not null) Tag(sb, 2, "DeparturePosition", p.DepartureRunway);
        Tag(sb, 2, "DepartureName", p.Departure.Name);
        Tag(sb, 2, "DestinationName", p.Arrival.Name);
        sb.AppendLine("        <AppVersion>");
        Tag(sb, 3, "AppVersionMajor", "11");
        Tag(sb, 3, "AppVersionBuild", "282174");
        sb.AppendLine("        </AppVersion>");

        for (var i = 0; i < p.Waypoints.Count; i++)
        {
            var w = p.Waypoints[i];
            sb.AppendLine($"        <ATCWaypoint id=\"{Esc(w.Ident)}\">");
            Tag(sb, 3, "ATCWaypointType", w.Kind);
            Tag(sb, 3, "WorldPosition", Lla(w.Lat, w.Lon, w.AltitudeFt));
            var runway = w.Kind == "Airport" ? (i == 0 ? p.DepartureRunway : p.ArrivalRunway) : null;
            if (runway is not null && SplitRunway(runway) is var (number, designator))
            {
                Tag(sb, 3, "RunwayNumberFP", number);
                if (designator is not null) Tag(sb, 3, "RunwayDesignatorFP", designator);
            }
            if (w.Kind != "User")
            {
                sb.AppendLine("            <ICAO>");
                if (w.Region is not null) Tag(sb, 4, "ICAORegion", w.Region);
                Tag(sb, 4, "ICAOIdent", w.Ident);
                sb.AppendLine("            </ICAO>");
            }
            sb.AppendLine("        </ATCWaypoint>");
        }
        sb.AppendLine("    </FlightPlan.FlightPlan>");
        sb.AppendLine("</SimBase.Document>");
        return sb.ToString();
    }

    /// <summary>"N40° 58' 36.84",E28° 48' 52.56",+000163.00"</summary>
    public static string Lla(double lat, double lon, double altFt)
    {
        static string Dms(double v, char pos, char neg)
        {
            var a = Math.Abs(v);
            var d = (int)a;
            var mFull = (a - d) * 60;
            var m = (int)mFull;
            var s = (mFull - m) * 60;
            if (s >= 59.995) { s = 0; m++; }
            if (m >= 60) { m = 0; d++; }
            return string.Create(CultureInfo.InvariantCulture, $"{(v < 0 ? neg : pos)}{d}° {m}' {s:00.00}\"");
        }
        return $"{Dms(lat, 'N', 'S')},{Dms(lon, 'E', 'W')},{(altFt < 0 ? "-" : "+")}{Math.Abs(altFt).ToString("000000.00", CultureInfo.InvariantCulture)}";
    }

    private static (string Number, string? Designator)? SplitRunway(string rwy)
    {
        var digits = new string(rwy.TakeWhile(char.IsDigit).ToArray());
        if (digits.Length == 0) return null;
        var designator = rwy[digits.Length..].Trim().ToUpperInvariant() switch
        {
            "L" => "LEFT", "R" => "RIGHT", "C" => "CENTER", _ => null,
        };
        return (int.Parse(digits, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture), designator);
    }

    private static void Tag(StringBuilder sb, int indent, string name, string value) =>
        sb.Append(' ', indent * 4).Append('<').Append(name).Append('>').Append(Esc(value)).Append("</").Append(name).AppendLine(">");

    private static string Esc(string s) => SecurityElement.Escape(s) ?? "";

    // ---------- great-circle helpers ----------

    private static double RouteLength(PlanAirport dep, PlanAirport arr, IReadOnlyList<Navaid> vors)
    {
        var pts = new List<(double Lat, double Lon)> { (dep.Lat, dep.Lon) };
        pts.AddRange(vors.Select(v => (v.Lat, v.Lon)));
        pts.Add((arr.Lat, arr.Lon));
        return pts.Zip(pts.Skip(1), (a, b) => Geo.DistanceNm(a.Lat, a.Lon, b.Lat, b.Lon)).Sum();
    }

    /// <summary>Distance of a point off the dep-arr great circle, nm (signed).</summary>
    public static double CrossTrack(PlanAirport dep, PlanAirport arr, double lat, double lon)
    {
        var d13 = Geo.DistanceNm(dep.Lat, dep.Lon, lat, lon) / EarthNm;
        var t13 = Geo.BearingDeg(dep.Lat, dep.Lon, lat, lon) * Math.PI / 180;
        var t12 = Geo.BearingDeg(dep.Lat, dep.Lon, arr.Lat, arr.Lon) * Math.PI / 180;
        return Math.Asin(Math.Sin(d13) * Math.Sin(t13 - t12)) * EarthNm;
    }

    /// <summary>Distance along the dep-arr great circle to the point abeam, nm (negative if behind dep).</summary>
    public static double AlongTrack(PlanAirport dep, PlanAirport arr, double lat, double lon)
    {
        var d13 = Geo.DistanceNm(dep.Lat, dep.Lon, lat, lon) / EarthNm;
        var xt = CrossTrack(dep, arr, lat, lon) / EarthNm;
        var at = Math.Acos(Math.Clamp(Math.Cos(d13) / Math.Cos(xt), -1, 1)) * EarthNm;
        var ahead = Math.Abs(Geo.HeadingDiff(Geo.BearingDeg(dep.Lat, dep.Lon, lat, lon), Geo.BearingDeg(dep.Lat, dep.Lon, arr.Lat, arr.Lon))) <= 90;
        return ahead ? at : -at;
    }

    private static double Norm(double deg) => (deg % 360 + 360) % 360;
}
