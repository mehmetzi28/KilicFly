namespace KilicFly.Core;

/// <summary>A pilot for hire, before or after hiring.</summary>
public sealed record AiPilotProfile(string Name, int Skill, string License, int SalaryPerDay)
{
    public int HiringFee => SalaryPerDay * 2;
}

/// <summary>The result of one simulated AI flight.</summary>
public sealed record AiFlightResult(int Score, int Payout, int FuelCost, double ConditionLoss, string? Incident)
{
    public int Net => Payout - FuelCost;
}

/// <summary>
/// Company rules: founding, hiring, and how AI pilots fly. AI flights run in real time: block time is the
/// distance at cruise speed plus 25 minutes for taxi, climb and descent.
/// </summary>
public static class Company
{
    public const int FoundingCost = 50_000;
    public const int MinRank = 2; // Private Pilot
    public const double TurnaroundHours = 25 / 60.0;

    private static readonly string[] First =
    [
        "Ahmet", "Elif", "Mehmet", "Zeynep", "Emre", "Ayşe", "Can", "Deniz", "Burak", "Selin", "Kerem", "Ece",
        "Lucas", "Sofia", "Noah", "Mia", "Liam", "Emma", "Mateo", "Ana", "Jonas", "Lena", "Omar", "Yara",
    ];
    private static readonly string[] Last =
    [
        "Yılmaz", "Kaya", "Demir", "Şahin", "Çelik", "Aydın", "Öztürk", "Arslan", "Doğan", "Koç",
        "Silva", "Müller", "Rossi", "Novak", "Haddad", "Larsen", "Costa", "Weber", "Moreau", "Kowalski",
    ];

    public static int SalaryPerDay(string license, int skill)
    {
        var basePay = license switch { "MEP" => 3_000, "TP" => 6_000, "RJ" => 15_000, "AL" => 30_000, _ => 1_500 };
        return (int)(Math.Round(basePay * (0.7 + 0.6 * skill / 100.0) / 10) * 10);
    }

    /// <summary>Five applicants, the same all day: two SEP, one MEP, one TP and one jet pilot.</summary>
    public static IReadOnlyList<AiPilotProfile> Candidates(long pilotId, DateOnly day)
    {
        var rng = new Random((int)((pilotId * 7919 + day.DayNumber) & 0x7fffffff));
        string[] licenses = ["SEP", "SEP", "MEP", "TP", rng.Next(2) == 0 ? "RJ" : "AL"];
        return licenses.Select(l =>
        {
            var skill = 40 + rng.Next(56); // 40..95
            return new AiPilotProfile($"{First[rng.Next(First.Length)]} {Last[rng.Next(Last.Length)]}", skill, l, SalaryPerDay(l, skill));
        }).ToList();
    }

    public static double BlockHours(double distanceNm, int cruiseKts) => distanceNm / Math.Max(60, cruiseKts) + TurnaroundHours;

    public static bool CanFly(string pilotLicense, string aircraftLicense) =>
        HangarRules.LicenseOrder(pilotLicense) >= HangarRules.LicenseOrder(aircraftLicense);

    /// <summary>
    /// How an AI flight went. Skill sets the score (about skill + 10, give or take 10); incidents are
    /// rarer with skill and more common in a worn aircraft, and halve the pay and damage the aircraft.
    /// </summary>
    public static AiFlightResult Fly(Random rng, int skill, double conditionPct, int reward, AircraftType type, double blockHours,
        double fuelPriceFactor = 1)
    {
        var noise = (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 13; // roughly -20..+20
        var score = (int)Math.Clamp(Math.Round(skill + 10 + noise), 30, 100);

        var incidentChance = 0.02 + (100 - Math.Clamp(conditionPct, 0, 100)) * 0.002 + (100 - skill) * 0.001;
        string? incident = null;
        var loss = Math.Max(0, blockHours - TurnaroundHours) * 0.5;
        if (rng.NextDouble() < incidentChance)
        {
            var damage = 3 + rng.Next(10);
            incident = rng.Next(3) switch
            {
                0 => $"Hard landing, {damage} % damage",
                1 => $"Bird strike, {damage} % damage",
                _ => $"Tail strike on take-off, {damage} % damage",
            };
            loss += damage;
            score = Math.Min(score, 60);
        }

        var pay = reward * score / 100.0 * (score >= 95 ? 1.1 : 1) * (incident is null ? 1 : 0.5);
        var fuel = type.BurnLbsHr * blockHours * 0.9 * HangarRules.FuelPricePerLb(type) * fuelPriceFactor;
        return new AiFlightResult(score, (int)(Math.Round(pay / 10) * 10), (int)(Math.Round(fuel / 10) * 10), Math.Round(loss, 2), incident);
    }

    /// <summary>Where an AI flight is now, along the shortest route between the airports.</summary>
    public static (double Lat, double Lon, double Heading) Position(AirportRef dep, AirportRef arr, DateTime start, DateTime end, DateTime now)
    {
        var f = end <= start ? 1 : Math.Clamp((now - start) / (end - start), 0, 1);
        var course = Geo.BearingDeg(dep.Lat, dep.Lon, arr.Lat, arr.Lon);
        if (f >= 1) return (arr.Lat, arr.Lon, course);
        var (lat, lon) = RouteMapView.Destination(dep.Lat, dep.Lon, course, Geo.DistanceNm(dep.Lat, dep.Lon, arr.Lat, arr.Lon) * f);
        return (lat, lon, Geo.BearingDeg(lat, lon, arr.Lat, arr.Lon));
    }
}
