namespace KilicFly.Core;

public enum JobKind { Cargo, Charter, Bush, Medical, Sightseeing, Skydiving, Rescue, Supply }

/// <summary>
/// What a license lets you fly, as one representative aircraft class. Used to size jobs until the
/// hangar exists; then the owned or rented airframe's own numbers replace it.
/// </summary>
public sealed record AircraftClass(
    string License, string Name, int MaxPayloadLbs, int Seats, int RangeNm, int CruiseKts, int MinRunwayFt, bool UnpavedOk);

public static class AircraftClasses
{
    public static readonly IReadOnlyList<AircraftClass> All =
    [
        new("SEP", "Single-engine piston (C172 class)", 800, 3, 500, 115, 1600, true),
        new("MEP", "Twin piston (Baron class)", 1_200, 5, 900, 180, 2_500, false),
        new("TP", "Turboprop (Caravan / King Air class)", 2_500, 9, 1_100, 240, 2_500, true),
        new("RJ", "Regional jet (CRJ class)", 12_000, 70, 1_500, 430, 5_500, false),
        new("AL", "Airliner (A320 class)", 40_000, 180, 3_000, 450, 6_500, false),
    ];

    /// <summary>The most capable class the pilot holds a license for (SEP if none).</summary>
    public static AircraftClass Best(IEnumerable<string> licenses)
    {
        var held = licenses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return All.LastOrDefault(c => held.Contains(c.License)) ?? All[0];
    }
}

/// <summary>A possible destination, with the runway facts the generator filters on.</summary>
public sealed record JobAirport(string Icao, string Name, double Lat, double Lon, string Type, int? LongestRunwayFt, bool Paved, string Town = "");

public sealed record JobOffer(
    JobKind Kind,
    string Dep,
    string Arr,
    double DistanceNm,
    int PayloadLbs,
    int Pax,
    string Description,
    int Reward,
    int Xp,
    int? TimeLimitMin,
    DateTime ExpiresUtc,
    string License)
{
    /// <summary>What to do in the air, for the kinds that end where they began.</summary>
    public Mission? Mission { get; init; }
}

/// <summary>Generates contracts from one airport. Pure and seedable, so it is fully unit-tested.</summary>
public static class JobGenerator
{
    private static readonly string[] CargoItems = ["Machine parts", "Mail", "Electronics", "Fresh produce", "Spare parts", "Textiles", "Documents"];
    internal static readonly string[] BushItems = ["Camp supplies", "Fuel drums", "Survey equipment", "Food supplies", "Building materials"];
    private static readonly string[] MedicalItems = ["Patient transfer", "Organ transport", "Blood supplies", "Medical team"];

    public const int PassengerLbs = 190; // passenger plus bags

    public static IReadOnlyList<JobOffer> Generate(
        AirportRef origin, IReadOnlyList<JobAirport> candidates, AircraftClass ac, int rank, int count, Random rng, DateTime nowUtc,
        double payMultiplier = 1)
    {
        // Every destination the aircraft can physically use, with its distance.
        var usable = candidates
            .Where(a => !a.Icao.Equals(origin.Icao, StringComparison.OrdinalIgnoreCase))
            .Where(a => a.LongestRunwayFt >= ac.MinRunwayFt && (a.Paved || ac.UnpavedOk))
            .Select(a => (a, nm: Geo.DistanceNm(origin.Lat, origin.Lon, a.Lat, a.Lon)))
            .ToList();

        var offers = new List<JobOffer>();
        var used = new HashSet<(JobKind, string)>();
        for (var attempt = 0; offers.Count < count && attempt < count * 10; attempt++)
        {
            var kind = PickKind(rng);
            var (minNm, maxNm) = kind switch
            {
                JobKind.Cargo => (25.0, ac.RangeNm * 0.8),
                JobKind.Charter => (25.0, ac.RangeNm * 0.7),
                JobKind.Bush => (10.0, Math.Min(150, ac.RangeNm * 0.5)),
                _ => (15.0, Math.Min(200, ac.RangeNm * 0.4)),
            };

            var pool = usable.Where(x => x.nm >= minNm && x.nm <= maxNm && kind switch
            {
                JobKind.Bush => x.a.Type == "small_airport" && (!x.a.Paved || x.a.LongestRunwayFt < 3_500),
                JobKind.Charter => x.a.Type is "medium_airport" or "large_airport",
                JobKind.Medical => x.a.Type is "medium_airport" or "large_airport" or "small_airport",
                _ => true,
            }).ToList();
            if (pool.Count == 0) continue;

            // Far airports vastly outnumber near ones, so a uniform pick is mostly long legs. Aim at a
            // distance skewed short (u squared), then pick among the five airports closest to it.
            var target = minNm + (maxNm - minNm) * Math.Pow(rng.NextDouble(), 2);
            var near = pool.OrderBy(x => Math.Abs(x.nm - target)).Take(5).ToList();
            var (dest, nm) = near[rng.Next(near.Count)];
            if (!used.Add((kind, dest.Icao))) continue;

            offers.Add(MakeOffer(kind, origin, dest, nm, ac, rank, rng, nowUtc, payMultiplier));
        }
        return offers;
    }

    private static JobOffer MakeOffer(JobKind kind, AirportRef origin, JobAirport dest, double nm, AircraftClass ac, int rank,
        Random rng, DateTime nowUtc, double payMultiplier, bool specials = true)
    {
        int payload, pax = 0;
        string desc;
        double load;
        switch (kind)
        {
            case JobKind.Charter:
                pax = rng.Next(1, ac.Seats + 1);
                payload = Math.Min(ac.MaxPayloadLbs, pax * PassengerLbs);
                desc = pax == 1 ? "1 passenger" : $"{pax} passengers";
                load = (double)pax / ac.Seats;
                break;
            case JobKind.Bush:
                payload = Round10(ac.MaxPayloadLbs * (0.3 + 0.4 * rng.NextDouble()));
                desc = BushItems[rng.Next(BushItems.Length)];
                load = (double)payload / ac.MaxPayloadLbs;
                break;
            case JobKind.Medical:
                payload = Math.Min(ac.MaxPayloadLbs, Round10(250 + 150 * rng.NextDouble()));
                desc = MedicalItems[rng.Next(MedicalItems.Length)];
                load = 1; // urgency, not weight, drives the price
                break;
            default:
                payload = Round10(ac.MaxPayloadLbs * (0.4 + 0.6 * rng.NextDouble()));
                desc = CargoItems[rng.Next(CargoItems.Length)];
                load = (double)payload / ac.MaxPayloadLbs;
                break;
        }

        // Specials: an urgent shipment (1.5x, time limit) or a VIP charter (2x, time limit).
        var special = specials ? rng.NextDouble() : 1;
        var urgent = kind == JobKind.Cargo && special < 0.12;
        var vip = kind == JobKind.Charter && special < 0.10;
        if (urgent) desc = $"URGENT {desc}";
        if (vip) desc = $"VIP {desc}";

        var extra = urgent ? 1.5 : vip ? 2.0 : 1.0;
        var reward = Reward(kind, nm, load, ac, rank, extra * payMultiplier);
        var xp = Xp(kind, nm, extra);
        // Air time at cruise plus 25 %, and 25 minutes for boarding, taxi, climb and approach (big airports need it).
        int? limit = kind == JobKind.Medical || urgent || vip ? (int)Math.Ceiling(nm / ac.CruiseKts * 60 * 1.25 + 25) : null;

        return new JobOffer(kind, origin.Icao, dest.Icao, Math.Round(nm, 1), payload, pax, desc, reward, xp, limit,
            nowUtc.AddHours(urgent || vip ? 1 + rng.Next(3) : 4 + rng.Next(21)), ac.License);
    }

    /// <summary>Pay for a job over a distance. <paramref name="load"/> is how full the aircraft is, 0 to 1.</summary>
    public static int Reward(JobKind kind, double nm, double load, AircraftClass ac, int rank, double multiplier) =>
        Round10((300 + nm * 45) * (0.6 + 0.4 * Math.Clamp(load, 0.2, 1)) * KindMultiplier(kind) * (1 + 0.05 * (Math.Max(1, rank) - 1)) * CapacityMultiplier(ac) * SmallPlaneMultiplier(ac) * multiplier);

    public static int Xp(JobKind kind, double nm, double multiplier = 1) => (int)Math.Round((30 + nm * 0.8) * KindMultiplier(kind) * multiplier);

    public const int RequestedOffers = 3;

    /// <summary>
    /// Offers to one airport the pilot asked for, mixing the kinds that suit it. The usual limits for the aircraft hold,
    /// and the pay is the same as for any other job over that distance.
    /// </summary>
    public static IReadOnlyList<JobOffer> GenerateTo(
        AirportRef origin, JobAirport dest, AircraftClass ac, int rank, int count, Random rng, DateTime nowUtc, double payMultiplier = 1)
    {
        var nm = Geo.DistanceNm(origin.Lat, origin.Lon, dest.Lat, dest.Lon);
        if (DestinationProblem(origin, dest, ac) is not null) return [];
        var kinds = new List<JobKind> { JobKind.Cargo };
        if (dest.Type is "medium_airport" or "large_airport" && nm <= ac.RangeNm * 0.7) kinds.Add(JobKind.Charter);
        if (dest.Type == "small_airport" && (!dest.Paved || dest.LongestRunwayFt < 3_500) && nm <= Math.Min(150, ac.RangeNm * 0.5)) kinds.Add(JobKind.Bush);
        if (nm <= Math.Min(200, ac.RangeNm * 0.4)) kinds.Add(JobKind.Medical);
        return Enumerable.Range(0, Math.Max(0, count))
            .Select(i => MakeOffer(kinds[i % kinds.Count], origin, dest, nm, ac, rank, rng, nowUtc, payMultiplier))
            .ToList();
    }

    /// <summary>
    /// A real airline flight as a job: passengers, or cargo for a cargo airline, as much as your aircraft takes. It pays what
    /// any such job over that distance pays. Check <see cref="DestinationProblem"/> first.
    /// </summary>
    public static JobOffer AirlineOffer(AirportRef origin, JobAirport dest, AircraftClass ac, bool cargo, int rank, Random rng, DateTime nowUtc, double payMultiplier = 1) =>
        MakeOffer(cargo ? JobKind.Cargo : JobKind.Charter, origin, dest, Geo.DistanceNm(origin.Lat, origin.Lon, dest.Lat, dest.Lon), ac, rank, rng, nowUtc, payMultiplier, specials: false);

    public const double MinRequestNm = 10;

    /// <summary>Why no job can go to this airport in this aircraft, or null when one can.</summary>
    public static string? DestinationProblem(AirportRef origin, JobAirport dest, AircraftClass ac)
    {
        if (dest.Type is not ("small_airport" or "medium_airport" or "large_airport")) return $"{dest.Icao} is not an airport for aeroplanes";
        var nm = Geo.DistanceNm(origin.Lat, origin.Lon, dest.Lat, dest.Lon);
        if (dest.Icao.Equals(origin.Icao, StringComparison.OrdinalIgnoreCase)) return $"You are already at {dest.Icao}";
        if (nm < MinRequestNm) return $"{dest.Icao} is only {nm:F0} nm away; jobs need at least {MinRequestNm:F0} nm";
        if (nm > ac.RangeNm * 0.8) return $"{dest.Icao} is {nm:N0} nm away; jobs for this aircraft go up to {ac.RangeNm * 0.8:N0} nm";
        if (dest.LongestRunwayFt is not { } ft) return $"{dest.Icao} has no known land runway";
        if (ft < ac.MinRunwayFt) return $"The runway at {dest.Icao} is {ft:N0} ft; this aircraft needs {ac.MinRunwayFt:N0} ft";
        if (!dest.Paved && !ac.UnpavedOk) return $"{dest.Icao} has no paved runway, and this aircraft needs one";
        return null;
    }

    /// <summary>
    /// Bigger aircraft carry more and cost far more per hour, so their contracts pay more: 1.0 for a
    /// C172-sized load (800 lb), about 19x for an A320 or 737, so every class stays profitable after rent.
    /// </summary>
    public static double CapacityMultiplier(AircraftClass ac) => Math.Pow(Math.Max(200, ac.MaxPayloadLbs) / 800.0, 0.75);

    /// <summary>
    /// Extra pay for propeller aircraft, so an early career gets going faster. It shrinks as the aircraft grow, to keep
    /// moving up worthwhile, and jets and airliners get none.
    /// </summary>
    public static double SmallPlaneMultiplier(AircraftClass ac) => ac.License switch
    {
        "SEP" => 2.0,
        "MEP" => 1.75,
        "TP" => 1.4,
        _ => 1.0,
    };

    public static double KindMultiplier(JobKind kind) => kind switch
    {
        JobKind.Charter => 1.2,
        JobKind.Bush => 1.5,
        JobKind.Medical => 1.7,
        JobKind.Sightseeing => 1.3,
        JobKind.Skydiving => 1.4,
        JobKind.Rescue => 1.8,
        JobKind.Supply => 1.7,
        _ => 1.0,
    };

    private static JobKind PickKind(Random rng) => rng.Next(100) switch
    {
        < 40 => JobKind.Cargo,
        < 70 => JobKind.Charter,
        < 85 => JobKind.Bush,
        _ => JobKind.Medical,
    };

    private static int Round10(double v) => (int)(Math.Round(v / 10) * 10);
}
