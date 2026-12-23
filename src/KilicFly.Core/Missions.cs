using System.Text.Json;
using System.Text.Json.Serialization;

namespace KilicFly.Core;

public enum StopKind { FlyPast, Drop, Search, Circle, Land }

/// <summary>One thing to do on a mission, at a place.</summary>
public sealed record MissionStop(StopKind Kind, string Name, double Lat, double Lon)
{
    /// <summary>A strip to land at: its longest runway and whether that is paved.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RunwayFt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Paved { get; init; }

    [JsonIgnore]
    public string Runway => $"{RunwayFt:N0} ft{(Paved ? "" : ", unpaved")}";
}

/// <summary>A stop that was done: how well (0 to 1, which sets its share of the pay) and a line that says so.</summary>
public sealed record StopResult(int Index, double Quality, string Note);

/// <summary>What the board's map draws of a mission: the stops, or the area to search.</summary>
public sealed record MissionSketch(IReadOnlyList<MapSpot> Stops, MapSpot? Area, double AreaNm)
{
    public IEnumerable<MapSpot> Places => Area is null ? Stops : [Area];
}

/// <summary>
/// A job that ends where it began: a sightseeing tour, a skydiving drop, a search and rescue, or a supply run to bush strips.
/// The stops of a tour or a supply run can be flown in any order; the others are done one after the other.
/// </summary>
public sealed record Mission(JobKind Kind, IReadOnlyList<MissionStop> Stops)
{
    // ---------- limits, the same for every mission of a kind ----------
    public const double SightNearNm = 1.0, SightFarNm = 2.5;
    public const int SightLowFt = 1_000, SightHighFt = 5_000;
    public const double DropNearNm = 0.25, DropFarNm = 0.6, JumpRunNm = 3.0, JumpRunSeconds = 10;
    public const double SeenNm = 1.0, CircleNm = 1.2, CircleSeconds = 150; // longer than it takes to fly straight through
    public const int SearchHighFt = 2_500, CircleHighFt = 3_000;

    /// <summary>Supply run: how close to a strip's position the aircraft has to stand, for how long, and the landing rates for full and for the least pay.</summary>
    public const double StripNm = 1.5, UnloadSeconds = 60, SoftFpm = 300, HardFpm = 700;

    /// <summary>What a stop done at the very edge of what counts is worth.</summary>
    public const double WorstQuality = 0.6;

    /// <summary>Skydiving: lowest height above the ground to jump from, and the highest airspeed.</summary>
    public int DropAglFt { get; init; }
    public int DropMaxKts { get; init; }

    /// <summary>Search and rescue: the area the search covers. What is missing is somewhere inside; only its stop knows where.</summary>
    public double AreaLat { get; init; }
    public double AreaLon { get; init; }
    public double AreaNm { get; init; }
    /// <summary>Found within this many minutes after takeoff earns full pay.</summary>
    public int ParMinutes { get; init; }

    [JsonIgnore]
    public MissionSketch Sketch => Kind == JobKind.Rescue
        ? new([], new("Search area", AreaLat, AreaLon), AreaNm)
        : new(Stops.Select(s => new MapSpot(s.Name, s.Lat, s.Lon)).ToList(), null, 0);

    /// <summary>The rules in one line, for the job's details.</summary>
    [JsonIgnore]
    public string Task => Kind switch
    {
        JobKind.Skydiving => $"Drop everyone over the zone from {DropAglFt:N0} ft above ground or higher, at {DropMaxKts} kt or less",
        JobKind.Rescue => $"Search below {SearchHighFt:N0} ft above ground, then circle for {CircleSeconds / 60:0.#} minutes",
        JobKind.Supply => $"Land {(Stops.Count == 1 ? "there" : "at each strip")} and stand still for {UnloadSeconds:0} seconds. {(Stops.Count == 1 ? "Runway" : "Shortest runway")}: {Stops.MinBy(s => s.RunwayFt)!.Runway}",
        _ => $"Pass each sight within {SightNearNm:0} nm, {SightLowFt:N0} to {SightHighFt:N0} ft above ground",
    };

    /// <summary>The load that is still on board after so many finished stops: the same one when these stops don't change it.</summary>
    public LoadoutRequest LoadAfter(LoadoutRequest load, int stopsDone) => stopsDone <= 0 ? load : Kind switch
    {
        JobKind.Skydiving => load with { PayloadLbs = 0, Pax = 0, FuelLbs = null },
        JobKind.Supply => load with { PayloadLbs = load.PayloadLbs * Math.Max(0, Stops.Count - stopsDone) / Stops.Count, FuelLbs = null },
        _ => load,
    };

    /// <summary>The points for a flight plan. A search gives only the middle of its area away.</summary>
    [JsonIgnore]
    public IReadOnlyList<MapSpot> PlanPoints => Sketch.Places.ToList();

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>Null when there is no mission, or one this version can't read.</summary>
    public static Mission? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<Mission>(json) is { Stops.Count: > 0 } m ? m : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The share of the full pay the finished stops earn. Casual mode takes less off for inaccurate flying.</summary>
    public static double PayShare(FlightReport r, ScoringRules rules) => r.StopsTotal == 0 ? 1
        : r.StopsDone.Sum(s => 1 - (1 - s.Quality) * Math.Clamp(rules.PenaltyFactor, 0, 1)) / r.StopsTotal;

    public static bool IsMission(JobKind kind) => kind is JobKind.Sightseeing or JobKind.Skydiving or JobKind.Rescue or JobKind.Supply;

    private static readonly string[] Winds = ["north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest"];

    /// <summary>"4.2 nm southwest"</summary>
    public static string Way(double nm, double bearing) => $"{(nm < 10 ? nm.ToString("0.0") : nm.ToString("0"))} nm {Winds[(int)Math.Round(bearing / 45) % 8]}";
}

/// <summary>Follows a mission through the telemetry. What is done is kept in the report, so it survives a restart.</summary>
public sealed class MissionTracker(Mission mission, FlightReport report)
{
    private readonly Dictionary<int, (double Quality, double Nm)> _passes = []; // sights in range now, and the best view so far
    private double _closest = double.MaxValue, _farthest; // from the drop zone, on this jump run

    private bool IsDone(int i) => report.StopsDone.Any(d => d.Index == i);

    private int Next => Enumerable.Range(0, mission.Stops.Count).FirstOrDefault(i => !IsDone(i), -1);

    public bool Complete => Next < 0;

    /// <summary>Feed it every sample while airborne. Returns the stops this sample finished.</summary>
    public IReadOnlyList<StopResult> Update(in Telemetry t, TimeSpan dt)
    {
        var done = new List<StopResult>();
        if (mission.Kind == JobKind.Supply) report.StopSeconds = 0; // unloading starts again after every takeoff
        if (Complete || mission.Kind == JobKind.Supply) return done;
        if (mission.Kind == JobKind.Sightseeing)
        {
            for (var i = 0; i < mission.Stops.Count; i++)
                if (!IsDone(i) && Pass(i, t) is { } r) done.Add(r);
        }
        else
        {
            var i = Next;
            var s = mission.Stops[i];
            var r = s.Kind switch
            {
                StopKind.Drop => Drop(i, t, dt),
                StopKind.Search => Search(i, t),
                _ => Circle(i, t, dt),
            };
            if (r is not null) done.Add(r);
        }
        report.StopsDone.AddRange(done);
        return done;
    }

    /// <summary>Call at touchdown: a sight still in range counts with the best view there was of it.</summary>
    public IReadOnlyList<StopResult> Landed()
    {
        var done = _passes.Select(p => Seen(p.Key, p.Value)).ToList();
        _passes.Clear();
        report.StopsDone.AddRange(done);
        return done;
    }

    /// <summary>The strip of a supply run the aircraft is on, or -1. Done ones count too.</summary>
    private int Strip(in Telemetry t)
    {
        if (mission.Kind != JobKind.Supply || !t.OnGround) return -1;
        for (var i = 0; i < mission.Stops.Count; i++)
            if (Distance(mission.Stops[i], t) <= Mission.StripNm) return i;
        return -1;
    }

    /// <summary>On a strip of a supply run, parking is a stop on the way, not the end of the flight.</summary>
    public bool OnTheWay(in Telemetry t) => Strip(t) >= 0;

    /// <summary>Feed it every sample on the ground after a landing. Returns the strip whose load has just come off.</summary>
    public IReadOnlyList<StopResult> Ground(in Telemetry t, TimeSpan dt, bool still)
    {
        var i = Strip(t);
        if (i < 0 || IsDone(i) || !still) return [];
        report.StopSeconds += dt.TotalSeconds;
        if (report.StopSeconds < Mission.UnloadSeconds) return [];
        report.StopSeconds = 0;
        var name = mission.Stops[i].Name;
        var fpm = Math.Abs(report.LandingVsFpm ?? 0);
        var r = new StopResult(i, Math.Round(Quality(fpm, Mission.SoftFpm, Mission.HardFpm), 2),
            fpm > Mission.SoftFpm ? $"{name}: unloaded after a hard landing at {-fpm:0} fpm" : $"{name}: unloaded, everything in one piece");
        report.StopsDone.Add(r);
        return [r];
    }

    private static double Distance(MissionStop s, in Telemetry t) => Geo.DistanceNm(t.Lat, t.Lon, s.Lat, s.Lon);

    /// <summary>1 up to <paramref name="full"/>, falling to <see cref="Mission.WorstQuality"/> at <paramref name="limit"/>.</summary>
    private static double Quality(double x, double full, double limit) =>
        1 - (1 - Mission.WorstQuality) * Math.Clamp((x - full) / (limit - full), 0, 1);

    private StopResult? Pass(int i, in Telemetry t)
    {
        var nm = Distance(mission.Stops[i], t);
        if (nm > Mission.SightFarNm)
        {
            if (!_passes.Remove(i, out var best)) return null;
            return Seen(i, best);
        }
        var q = Quality(nm, Mission.SightNearNm, Mission.SightFarNm);
        if (t.AltAglFt is < Mission.SightLowFt or > Mission.SightHighFt) q *= 0.75;
        if (!_passes.TryGetValue(i, out var before) || q > before.Quality) _passes[i] = before = (q, nm);
        if (before.Quality < 1) return null;
        _passes.Remove(i);
        return Seen(i, before);
    }

    private StopResult Seen(int i, (double Quality, double Nm) p) => new(i, Math.Round(p.Quality, 2),
        p.Quality >= 1 ? $"{mission.Stops[i].Name}: a perfect view"
            : $"{mission.Stops[i].Name}: seen from {p.Nm:0.0} nm{(Quality(p.Nm, Mission.SightNearNm, Mission.SightFarNm) > p.Quality + 0.001 ? ", too high or too low" : "")}");

    private bool JumpReady(in Telemetry t) => t.AltAglFt >= mission.DropAglFt && t.IasKts <= mission.DropMaxKts;

    private StopResult? Drop(int i, in Telemetry t, TimeSpan dt)
    {
        var nm = Distance(mission.Stops[i], t);
        if (nm > Mission.JumpRunNm || !JumpReady(t))
        {
            report.StopSeconds = 0;
            _closest = double.MaxValue;
            _farthest = 0;
            return null;
        }
        report.StopSeconds += dt.TotalSeconds;
        // They jump over the zone, or where the aircraft starts to move away from it. It has to fly towards the zone
        // first, so nobody jumps when it reaches the height somewhere in a turn. Too far to the side, they stay for another run.
        _closest = Math.Min(_closest, nm);
        _farthest = Math.Max(_farthest, nm);
        var passed = nm > _closest + 0.02;
        if (nm > 0.1 && !passed) return null;
        var jump = _farthest - _closest >= 0.1 && nm <= Mission.DropFarNm && report.StopSeconds >= Mission.JumpRunSeconds;
        if (!jump)
        {
            if (passed) _closest = _farthest = nm;
            return null;
        }
        report.StopSeconds = 0;
        return new(i, Math.Round(Quality(nm, Mission.DropNearNm, Mission.DropFarNm), 2), $"Everyone jumped, {nm:0.00} nm from the middle of the drop zone");
    }

    private StopResult? Search(int i, in Telemetry t)
    {
        var s = mission.Stops[i];
        if (t.AltAglFt > Mission.SearchHighFt || Distance(s, t) > Mission.SeenNm) return null;
        var minutes = report.MinutesSinceTakeoff(t.TimeUtc);
        return new(i, Math.Round(Quality(minutes, mission.ParMinutes, 2 * mission.ParMinutes), 2),
            $"{s.Name} found {minutes:0} min after takeoff{(minutes > mission.ParMinutes ? $", later than the {mission.ParMinutes} min for full pay" : "")}");
    }

    private StopResult? Circle(int i, in Telemetry t, TimeSpan dt)
    {
        if (t.AltAglFt <= Mission.CircleHighFt && Distance(mission.Stops[i], t) <= Mission.CircleNm) report.StopSeconds += dt.TotalSeconds;
        if (report.StopSeconds < Mission.CircleSeconds) return null;
        report.StopSeconds = 0;
        return new(i, 1, "Position passed on, the rescue team is on its way");
    }

    /// <summary>What to do now, or null when everything is done.</summary>
    public string? Guidance(in Telemetry t)
    {
        if (Complete) return null;
        var (lat, lon) = (t.Lat, t.Lon);
        if (mission.Kind == JobKind.Supply)
        {
            if (Strip(t) is var here and >= 0 && !IsDone(here))
                return $"{mission.Stops[here].Name}: stand still while they unload, {Math.Ceiling(Mission.UnloadSeconds - report.StopSeconds):0} seconds left.";
            var strips = Enumerable.Range(0, mission.Stops.Count).Where(i => !IsDone(i)).Select(i => mission.Stops[i])
                .OrderBy(s => Geo.DistanceNm(lat, lon, s.Lat, s.Lon)).ToList();
            return $"{(t.OnGround ? "Take off for " : "Land at ")}{strips[0].Name}: {To(t, strips[0].Lat, strips[0].Lon)}, runway {strips[0].Runway}. {strips.Count} of {mission.Stops.Count} to go.";
        }
        if (mission.Kind == JobKind.Sightseeing)
        {
            var left = Enumerable.Range(0, mission.Stops.Count).Where(i => !IsDone(i)).Select(i => mission.Stops[i])
                .OrderBy(s => Geo.DistanceNm(lat, lon, s.Lat, s.Lon)).ToList();
            var height = t.AltAglFt > Mission.SightHighFt ? $" Go below {Mission.SightHighFt:N0} ft above ground."
                : t.AltAglFt < Mission.SightLowFt ? $" Climb above {Mission.SightLowFt:N0} ft above ground." : "";
            return $"{left[0].Name}: {To(t, left[0].Lat, left[0].Lon)}. {left.Count} of {mission.Stops.Count} sights to go.{height}";
        }

        var stop = mission.Stops[Next];
        var nm = Distance(stop, t);
        switch (stop.Kind)
        {
            case StopKind.Drop:
                var way = $"Drop zone {To(t, stop.Lat, stop.Lon)}.";
                if (t.AltAglFt < mission.DropAglFt) return $"{way} Climb to {mission.DropAglFt:N0} ft above ground ({mission.DropAglFt - t.AltAglFt:N0} ft to go).";
                if (t.IasKts > mission.DropMaxKts) return $"{way} Slow to {mission.DropMaxKts} kt for the jump.";
                return nm <= Mission.JumpRunNm ? $"{way} Jump run: hold height and speed, fly straight over it." : $"{way} Ready to jump: fly over it.";

            case StopKind.Search:
                var out_ = Geo.DistanceNm(lat, lon, mission.AreaLat, mission.AreaLon);
                var low = t.AltAglFt > Mission.SearchHighFt ? $" You see too little from here: go below {Mission.SearchHighFt:N0} ft above ground." : "";
                var signal = nm <= 2 ? "strong" : nm <= 4 ? "medium" : nm <= 7 ? "weak" : "";
                if (signal.Length > 0) return $"Emergency beacon: {signal} signal. It gets stronger as you get closer.{low}";
                return out_ > mission.AreaNm ? $"Search area: {To(t, mission.AreaLat, mission.AreaLon)}."
                    : $"Search the area. No beacon signal here: try another part.{low}";

            default:
                var seconds = Math.Max(0, Math.Ceiling(Mission.CircleSeconds - report.StopSeconds));
                return nm > Mission.CircleNm ? $"Go back to {stop.Name.ToLowerInvariant()}: {To(t, stop.Lat, stop.Lon)}."
                    : t.AltAglFt > Mission.CircleHighFt ? $"Circle below {Mission.CircleHighFt:N0} ft above ground."
                    : $"Circle within {Mission.CircleNm:0.0} nm for {seconds:0} more seconds while the rescue team notes the position.";
        }
    }

    private static string To(in Telemetry t, double lat, double lon)
    {
        var bearing = Geo.BearingDeg(t.Lat, t.Lon, lat, lon);
        return $"{Mission.Way(Geo.DistanceNm(t.Lat, t.Lon, lat, lon), bearing)} ({(int)Math.Round(bearing) % 360:000}\u00b0 true)";
    }
}

/// <summary>Makes mission offers at an airport, for small and medium aircraft (single, twin and turboprop).</summary>
public static class MissionGenerator
{
    public static readonly IReadOnlyList<JobKind> Kinds = [JobKind.Sightseeing, JobKind.Skydiving, JobKind.Rescue, JobKind.Supply];

    /// <summary>Search and rescue opens at this rank.</summary>
    public const int RescueRank = 2;

    private const int TourLookMinutes = 10; // slowing down and turning around the sights
    private const double MinSightNm = 5, SightsApartNm = 3;
    private const double AreaNm = 6;
    private const double MinStripNm = 10, StripsApartNm = 8, RemoteNm = 15;
    private const int StripMinutes = 8; // the circuit, the ground time and the climb out again
    private static readonly string[] OnLand = ["Missing hikers", "A missing light aircraft", "Lost mountain bikers", "A missing hang glider pilot"];
    private static readonly string[] AtSea = ["A missing fishing boat", "A sailing boat in distress", "Missing kayakers", "A missing motorboat"];

    private sealed record Limits(double MaxLegNm, int DropLowFt, int DropHighFt, int CeilingFt, int DropKts, int ClimbFpm);

    private static Limits? For(string license) => license switch
    {
        "SEP" => new(35, 5_000, 8_000, 11_000, 100, 500),
        "MEP" => new(50, 8_000, 11_000, 15_000, 115, 1_000),
        "TP" => new(60, 10_000, 13_000, 15_000, 120, 1_200),
        _ => null, // jets fly between airports only
    };

    public static bool Suits(AircraftClass ac) => For(ac.License) is not null;

    /// <summary>One offer of a kind, or null when this aircraft, rank or place doesn't suit it.</summary>
    public static JobOffer? Make(JobKind kind, AirportRef origin, int elevationFt, IReadOnlyList<JobAirport> nearby, AircraftClass ac,
        int rank, Random rng, DateTime nowUtc, double payMultiplier = 1)
    {
        if (For(ac.License) is not { } lim) return null;
        return kind switch
        {
            JobKind.Sightseeing => Tour(origin, nearby, ac, lim, rank, rng, nowUtc, payMultiplier),
            JobKind.Skydiving => Skydive(origin, elevationFt, ac, lim, rank, rng, nowUtc, payMultiplier),
            JobKind.Supply => Supply(origin, nearby, ac, lim, rank, rng, nowUtc, payMultiplier),
            JobKind.Rescue when rank >= RescueRank => Rescue(origin, ac, lim, rank, rng, nowUtc, payMultiplier),
            _ => null,
        };
    }

    /// <summary>
    /// A town as OurAirports writes it, fit for a sentence: "Beverley, East Riding of Yorkshire" is "Beverley". Empty when
    /// it isn't a name, such as "City" or "private airstrip agnes waters".
    /// </summary>
    public static string TownName(string town)
    {
        var name = town.Split(',', '/', '(', ';')[0].Trim();
        return name.Length is < 2 or > 30 || !char.IsUpper(name[0]) || name is "City" or "Unknown" ? "" : name;
    }

    private static JobOffer? Tour(AirportRef origin, IReadOnlyList<JobAirport> nearby, AircraftClass ac, Limits lim, int rank, Random rng, DateTime nowUtc, double pay)
    {
        if (ac.Seats < 1) return null;
        double Nm(double lat, double lon) => Geo.DistanceNm(origin.Lat, origin.Lon, lat, lon);
        bool Near(double lat, double lon) => Nm(lat, lon) is var d && d >= MinSightNm && d <= lim.MaxLegNm;

        // One famous sight when there is one, then others and towns with a small airfield, mixed so tours keep changing.
        var famous = Landmarks.All.Where(l => Near(l.Lat, l.Lon)).OrderBy(_ => rng.Next()).ToList();
        var towns = nearby.Where(a => a.Type == "small_airport" && TownName(a.Town).Length > 0 && a.Icao != origin.Icao && Near(a.Lat, a.Lon))
            .OrderBy(_ => rng.Next()).Select(a => new Landmark(TownName(a.Town), a.Lat, a.Lon));
        var want = rng.Next(2, 5);
        var order = famous.Concat(towns).OrderBy(_ => rng.Next()).ToList();
        if (famous.Count > 0) order.Insert(0, famous[0]);
        var chosen = new List<Landmark>();
        foreach (var s in order)
        {
            if (chosen.Count == want) break;
            if (chosen.Any(c => c.Name == s.Name || Geo.DistanceNm(c.Lat, c.Lon, s.Lat, s.Lon) < SightsApartNm)) continue;
            chosen.Add(s);
        }

        List<MissionStop> stops;
        double nm;
        while (true)
        {
            if (chosen.Count < 2) return null;
            (stops, nm) = Loop(origin, chosen.Select(s => new MissionStop(StopKind.FlyPast, s.Name, s.Lat, s.Lon)));
            if (nm <= ac.RangeNm * 0.6) break;
            chosen.RemoveAt(chosen.Count - 1);
        }

        var pax = Math.Clamp(rng.Next((ac.Seats + 1) / 2, ac.Seats + 1), 1, Math.Max(1, ac.MaxPayloadLbs / JobGenerator.PassengerLbs));
        nm += TourLookMinutes / 60.0 * ac.CruiseKts;
        var names = stops.Select(s => s.Name).ToList();
        return Offer(new Mission(JobKind.Sightseeing, stops), origin, nm, pax, (double)pax / ac.Seats,
            $"{(pax == 1 ? "1 passenger" : $"{pax} passengers")} to {string.Join(", ", names.SkipLast(1))} and {names[^1]}", ac, rank, rng, nowUtc, pay);
    }

    /// <summary>A round trip that always goes on to the nearest place left.</summary>
    private static (List<MissionStop> Stops, double Nm) Loop(AirportRef origin, IEnumerable<MissionStop> places)
    {
        var left = places.ToList();
        var stops = new List<MissionStop>();
        double lat = origin.Lat, lon = origin.Lon, nm = 0;
        while (left.Count > 0)
        {
            var next = left.MinBy(s => Geo.DistanceNm(lat, lon, s.Lat, s.Lon))!;
            left.Remove(next);
            nm += Geo.DistanceNm(lat, lon, next.Lat, next.Lon);
            (lat, lon) = (next.Lat, next.Lon);
            stops.Add(next);
        }
        return (stops, nm + Geo.DistanceNm(lat, lon, origin.Lat, origin.Lon));
    }

    /// <summary>
    /// Whether an aircraft can use the strips of a supply run. Another aircraft with the same license may need longer or paved ones.
    /// </summary>
    public static bool StripsFit(Mission m, AircraftClass ac) =>
        m.Stops.Where(s => s.Kind == StopKind.Land).All(s => s.RunwayFt >= ac.MinRunwayFt && (s.Paved || ac.UnpavedOk));

    private static JobOffer? Supply(AirportRef origin, IReadOnlyList<JobAirport> nearby, AircraftClass ac, Limits lim, int rank, Random rng, DateTime nowUtc, double pay)
    {
        var big = nearby.Where(a => a.Type is "medium_airport" or "large_airport").ToList();
        // Short for this aircraft: a strip a light single finds long is short for a big turboprop.
        var shortFt = Math.Max(2_600, ac.MinRunwayFt * 1.4);
        var strips = nearby
            .Where(a => a.Type == "small_airport" && !a.Icao.Equals(origin.Icao, StringComparison.OrdinalIgnoreCase)
                && a.LongestRunwayFt >= ac.MinRunwayFt && a.LongestRunwayFt <= Math.Max(4_500, ac.MinRunwayFt * 1.8) && (a.Paved || ac.UnpavedOk))
            .Select(a => (a, nm: Geo.DistanceNm(origin.Lat, origin.Lon, a.Lat, a.Lon)))
            .Where(x => x.nm >= MinStripNm && x.nm <= lim.MaxLegNm * 1.5)
            // Unpaved strips far from any bigger airport come first, with enough luck in it that the runs keep changing.
            .OrderByDescending(x => rng.NextDouble() + (x.a.Paved ? 0 : 0.5)
                + (big.Any(b => Geo.DistanceNm(b.Lat, b.Lon, x.a.Lat, x.a.Lon) < RemoteNm) ? 0 : 0.7) - (x.nm > lim.MaxLegNm ? 0.6 : 0))
            .Select(x => x.a).ToList();
        // Where really short strips are rare, small airfields with a longer runway help out.
        if (strips.Count(a => a.LongestRunwayFt <= shortFt) >= 3) strips.RemoveAll(a => a.LongestRunwayFt > shortFt);
        if (strips.Count == 0) return null;

        var want = rng.Next(1, 4);
        // The later strips lie around the first, so that the run is a round trip and not a zigzag past home.
        var chosen = new List<JobAirport> { strips[0] };
        foreach (var s in strips.Skip(1))
        {
            if (chosen.Count == want) break;
            if (Geo.DistanceNm(strips[0].Lat, strips[0].Lon, s.Lat, s.Lon) > lim.MaxLegNm) continue;
            if (chosen.All(c => Geo.DistanceNm(c.Lat, c.Lon, s.Lat, s.Lon) >= StripsApartNm)) chosen.Add(s);
        }

        List<MissionStop> stops;
        double nm;
        while (true)
        {
            (stops, nm) = Loop(origin, chosen.Select(s => new MissionStop(StopKind.Land, AirportNames.Short(s.Name.Split(',')[0]), s.Lat, s.Lon)
                { RunwayFt = s.LongestRunwayFt!.Value, Paved = s.Paved }));
            nm += stops.Count * StripMinutes / 60.0 * ac.CruiseKts;
            if (nm <= ac.RangeNm * 0.6) break;
            if (chosen.Count == 1) return null;
            chosen.RemoveAt(chosen.Count - 1);
        }

        var payload = (int)(ac.MaxPayloadLbs * (0.4 + 0.4 * rng.NextDouble()) / 10) * 10;
        var names = stops.Select(s => s.Name).ToList();
        var to = names.Count == 1 ? names[0] : $"{string.Join(", ", names.SkipLast(1))} and {names[^1]}";
        return Offer(new Mission(JobKind.Supply, stops), origin, nm, 0, (double)payload / ac.MaxPayloadLbs,
            $"{JobGenerator.BushItems[rng.Next(JobGenerator.BushItems.Length)]} to {to}", ac, rank, rng, nowUtc, pay, payload);
    }

    private static JobOffer? Skydive(AirportRef origin, int elevationFt, AircraftClass ac, Limits lim, int rank, Random rng, DateTime nowUtc, double pay)
    {
        var most = Math.Min(Math.Min(ac.Seats, 18), ac.MaxPayloadLbs / JobGenerator.PassengerLbs);
        if (most < 2) return null;
        var drop = Math.Min(rng.Next(lim.DropLowFt / 500, lim.DropHighFt / 500 + 1) * 500, (lim.CeilingFt - elevationFt) / 500 * 500);
        if (drop < 4_000) return null; // a high airfield leaves no room for a safe jump

        (double Lat, double Lon) zone = (origin.Lat, origin.Lon);
        for (var i = 0; i < 8; i++)
        {
            var p = RouteMapView.Destination(origin.Lat, origin.Lon, rng.Next(360), 1 + 2 * rng.NextDouble());
            if (!Coastlines.IsLand(p.Lat, p.Lon)) continue;
            zone = p;
            break;
        }
        var pax = rng.Next(2, most + 1);
        var minutes = (double)drop / lim.ClimbFpm + 15;
        var mission = new Mission(JobKind.Skydiving, [new(StopKind.Drop, "Drop zone", zone.Lat, zone.Lon)]) { DropAglFt = drop, DropMaxKts = lim.DropKts };
        return Offer(mission, origin, minutes / 60 * ac.CruiseKts, pax, (double)pax / most, $"{pax} skydivers, jump from {drop:N0} ft", ac, rank, rng, nowUtc, pay);
    }

    private static JobOffer Rescue(AirportRef origin, AircraftClass ac, Limits lim, int rank, Random rng, DateTime nowUtc, double pay)
    {
        const int searchMinutes = 20;
        var far = 12 + (Math.Min(lim.MaxLegNm + 5, ac.RangeNm * 0.2) - 12) * rng.NextDouble();
        var bearing = rng.Next(360);
        var area = RouteMapView.Destination(origin.Lat, origin.Lon, bearing, far);
        // The square root spreads the places evenly over the circle.
        var spot = RouteMapView.Destination(area.Lat, area.Lon, rng.Next(360), (AreaNm - 1) * Math.Sqrt(rng.NextDouble()));
        var words = Coastlines.IsLand(spot.Lat, spot.Lon) ? OnLand : AtSea;
        var what = words[rng.Next(words.Length)];
        var mission = new Mission(JobKind.Rescue, [new(StopKind.Search, what, spot.Lat, spot.Lon), new(StopKind.Circle, what, spot.Lat, spot.Lon)])
        {
            AreaLat = area.Lat, AreaLon = area.Lon, AreaNm = AreaNm,
            ParMinutes = (int)Math.Ceiling(far / ac.CruiseKts * 60 * 1.25 + 5 + searchMinutes),
        };
        return Offer(mission, origin, 2 * far + searchMinutes / 60.0 * ac.CruiseKts, Math.Min(1, ac.Seats), 1,
            $"{what}, {Mission.Way(far, bearing)}", ac, rank, rng, nowUtc, pay);
    }

    private static JobOffer Offer(Mission m, AirportRef origin, double nm, int pax, double load, string what, AircraftClass ac, int rank, Random rng, DateTime nowUtc, double pay, int cargoLbs = 0) =>
        new(m.Kind, origin.Icao, origin.Icao, Math.Round(nm, 1), pax * JobGenerator.PassengerLbs + cargoLbs, pax, what,
            JobGenerator.Reward(m.Kind, nm, load, ac, rank, pay), JobGenerator.Xp(m.Kind, nm), null, nowUtc.AddHours(4 + rng.Next(21)), ac.License) { Mission = m };
}
