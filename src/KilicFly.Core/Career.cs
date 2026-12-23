namespace KilicFly.Core;

/// <summary>Lifetime numbers that achievements are measured against.</summary>
public sealed record CareerStats(
    int Flights, int JobsDelivered, int CargoJobs, int CharterJobs, int BushJobs, int MedicalJobs,
    double Hours, double TotalNm, double LongestNm, int Airports, int Countries,
    int ButterLandings, int GreatScores, int OwnedAircraft, bool HasCompany, int Rank, int GoalsDone,
    int Tours = 0, int Skydives = 0, int Rescues = 0, int Supplies = 0);

public sealed record Achievement(string Code, string Title, string Description, Func<CareerStats, double> Metric, double Target, int RewardCr, int RewardXp)
{
    public double Progress(CareerStats s) => Math.Min(Metric(s), Target);
    public bool Reached(CareerStats s) => Metric(s) >= Target;
}

public static class Achievements
{
    /// <summary>Softer than this counts as a butter landing.</summary>
    public const double ButterFpm = -100;
    public const int GreatScore = 95;

    public static readonly IReadOnlyList<Achievement> All =
    [
        new("first_flight", "Wheels up", "Finish your first flight.", s => s.Flights, 1, 500, 50),
        new("first_job", "First paycheck", "Deliver your first job.", s => s.JobsDelivered, 1, 1_000, 100),
        new("jobs_10", "Regular", "Deliver 10 jobs.", s => s.JobsDelivered, 10, 5_000, 300),
        new("jobs_50", "Workhorse", "Deliver 50 jobs.", s => s.JobsDelivered, 50, 20_000, 1_000),
        new("jobs_100", "Centurion", "Deliver 100 jobs.", s => s.JobsDelivered, 100, 50_000, 2_000),
        new("jobs_250", "Line veteran", "Deliver 250 jobs.", s => s.JobsDelivered, 250, 120_000, 4_000),
        new("cargo_10", "Freight dog", "Deliver 10 cargo jobs.", s => s.CargoJobs, 10, 6_000, 300),
        new("charter_10", "Charter captain", "Deliver 10 VIP or charter jobs.", s => s.CharterJobs, 10, 8_000, 300),
        new("bush_10", "Bush pilot", "Deliver 10 bush jobs.", s => s.BushJobs, 10, 8_000, 400),
        new("medical_10", "Angel flight", "Deliver 10 medical jobs.", s => s.MedicalJobs, 10, 8_000, 400),
        new("tours_10", "Tour guide", "Finish 10 sightseeing tours.", s => s.Tours, 10, 8_000, 400),
        new("skydives_10", "Jump pilot", "Drop 10 loads of skydivers.", s => s.Skydives, 10, 8_000, 400),
        new("rescue_1", "Lifesaver", "Finish a search and rescue.", s => s.Rescues, 1, 3_000, 200),
        new("rescues_10", "Guardian", "Finish 10 searches and rescues.", s => s.Rescues, 10, 15_000, 800),
        new("supply_1", "Off the map", "Finish a bush supply run.", s => s.Supplies, 1, 3_000, 200),
        new("supply_10", "Lifeline", "Finish 10 bush supply runs.", s => s.Supplies, 10, 12_000, 600),
        new("hours_10", "Logbook started", "Log 10 block hours.", s => s.Hours, 10, 3_000, 200),
        new("hours_50", "Time builder", "Log 50 block hours.", s => s.Hours, 50, 12_000, 600),
        new("hours_100", "Hundred hours", "Log 100 block hours.", s => s.Hours, 100, 25_000, 1_200),
        new("hours_250", "Seasoned", "Log 250 block hours.", s => s.Hours, 250, 60_000, 2_500),
        new("nm_1000", "A thousand miles", "Fly 1,000 nm in total.", s => s.TotalNm, 1_000, 3_000, 200),
        new("nm_10000", "Ten thousand miles", "Fly 10,000 nm in total.", s => s.TotalNm, 10_000, 20_000, 1_000),
        new("nm_50000", "Twice round the world", "Fly 50,000 nm in total.", s => s.TotalNm, 50_000, 75_000, 3_000),
        new("long_500", "Cross-country", "Fly 500 nm in one flight.", s => s.LongestNm, 500, 5_000, 300),
        new("long_1500", "Long haul", "Fly 1,500 nm in one flight.", s => s.LongestNm, 1_500, 15_000, 800),
        new("airports_10", "Explorer", "Land at 10 different airports.", s => s.Airports, 10, 4_000, 250),
        new("airports_25", "Wanderer", "Land at 25 different airports.", s => s.Airports, 25, 10_000, 600),
        new("airports_50", "Pathfinder", "Land at 50 different airports.", s => s.Airports, 50, 25_000, 1_200),
        new("airports_100", "Globetrotter", "Land at 100 different airports.", s => s.Airports, 100, 60_000, 2_500),
        new("countries_3", "Border crosser", "Land in 3 countries.", s => s.Countries, 3, 5_000, 300),
        new("countries_10", "Passport stamps", "Land in 10 countries.", s => s.Countries, 10, 20_000, 1_000),
        new("countries_25", "World traveller", "Land in 25 countries.", s => s.Countries, 25, 60_000, 2_500),
        new("butter_1", "Butter", "Land softer than 100 fpm.", s => s.ButterLandings, 1, 1_500, 100),
        new("butter_25", "Greaser", "Land softer than 100 fpm 25 times.", s => s.ButterLandings, 25, 15_000, 800),
        new("score_1", "By the book", "Score 95 or more on a flight.", s => s.GreatScores, 1, 2_000, 150),
        new("score_10", "Check airman", "Score 95 or more on 10 flights.", s => s.GreatScores, 10, 15_000, 800),
        new("own_1", "Owner", "Buy your first aircraft.", s => s.OwnedAircraft, 1, 5_000, 300),
        new("own_5", "Fleet", "Own 5 aircraft at once.", s => s.OwnedAircraft, 5, 30_000, 1_500),
        new("company", "Boss", "Found your own company.", s => s.HasCompany ? 1 : 0, 1, 10_000, 500),
        new("goals_10", "Goal getter", "Complete 10 daily goals.", s => s.GoalsDone, 10, 5_000, 300),
        new("goals_50", "Every single day", "Complete 50 daily goals.", s => s.GoalsDone, 50, 25_000, 1_200),
    ];

    /// <summary>Achievements reached by <paramref name="stats"/> that are not in <paramref name="unlocked"/> yet.</summary>
    public static IReadOnlyList<Achievement> NewlyReached(CareerStats stats, IReadOnlySet<string> unlocked) =>
        All.Where(a => !unlocked.Contains(a.Code) && a.Reached(stats)).ToList();
}

/// <summary>What one finished flight did, for daily goals.</summary>
/// <summary>What one finished flight did, for daily goals. <paramref name="Jobs"/> and <paramref name="Kinds"/> cover flights carrying several jobs.</summary>
public sealed record GoalFlight(bool Completed, bool JobDelivered, JobKind? Kind, double DistanceNm, double AirMinutes,
    double LandingVsFpm, int Score, bool NewAirport, int Jobs = 1, IReadOnlyList<JobKind>? Kinds = null);

public enum GoalType { Jobs, Kind, Distance, Soft, Score, NewAirport, AirTime }

public sealed record DailyGoal(int Slot, GoalType Type, double Target, JobKind? Kind, int RewardCr, int RewardXp)
{
    public string Text => Type switch
    {
        GoalType.Jobs => Target == 1 ? "Deliver a job" : $"Deliver {Target:0} jobs",
        GoalType.Kind => $"Deliver a {DailyGoals.KindName(Kind)} job",
        GoalType.Distance => $"Fly {Target:N0} nm",
        GoalType.Soft => $"Land softer than {Target:0} fpm",
        GoalType.Score => $"Score {Target:0} or more on a flight",
        GoalType.NewAirport => "Land at an airport you've never visited",
        GoalType.AirTime => $"Fly {Target:0} minutes in the air",
        _ => Type.ToString(),
    };

    /// <summary>How much a flight adds to this goal (goals that are "once" return the full target or 0).</summary>
    public double Contribution(GoalFlight f)
    {
        if (!f.Completed) return 0;
        return Type switch
        {
            GoalType.Jobs => f.JobDelivered ? Math.Max(1, f.Jobs) : 0,
            GoalType.Kind => f.JobDelivered && (f.Kinds is { } ks ? Kind is { } k && ks.Contains(k) : f.Kind == Kind) ? 1 : 0,
            GoalType.Distance => f.DistanceNm,
            GoalType.Soft => f.LandingVsFpm < 0 && -f.LandingVsFpm < Target ? Target : 0,
            GoalType.Score => f.Score >= Target ? Target : 0,
            GoalType.NewAirport => f.NewAirport ? 1 : 0,
            GoalType.AirTime => f.AirMinutes,
            _ => 0,
        };
    }
}

/// <summary>Three goals a day, the same for the whole day, and a bonus for finishing all three.</summary>
public static class DailyGoals
{
    public const int PerDay = 3;

    // Missions aren't offered to every aircraft and rank, so they are never a goal.
    private static readonly JobKind[] Kinds = [JobKind.Cargo, JobKind.Charter, JobKind.Bush, JobKind.Medical];

    public static string KindName(JobKind? kind) => kind switch
    {
        JobKind.Cargo => "cargo",
        JobKind.Charter => "VIP or charter",
        JobKind.Bush => "bush",
        JobKind.Medical => "medical",
        _ => "",
    };

    public static (int Cr, int Xp) Bonus(int rank) => (2_000 + 1_000 * rank, 150 + 50 * rank);

    public static IReadOnlyList<DailyGoal> For(long pilotId, DateOnly day, int rank)
    {
        var rng = new Random((int)(pilotId * 104_729 + day.DayNumber));
        var types = Enum.GetValues<GoalType>().OrderBy(_ => rng.Next()).Take(PerDay).ToList();
        var crBase = 1_000 + 500 * Math.Max(1, rank);
        var xpBase = 75 + 25 * Math.Max(1, rank);
        var goals = new List<DailyGoal>();
        for (var i = 0; i < types.Count; i++)
        {
            var t = types[i];
            var (target, kind, weight) = t switch
            {
                GoalType.Jobs => (rng.Next(1, 4), (JobKind?)null, 1.0),
                GoalType.Kind => (1, Kinds[rng.Next(Kinds.Length)], 1.2),
                GoalType.Distance => (new[] { 150, 300, 500 }[rng.Next(3)], null, 1.0),
                GoalType.Soft => (new[] { 200, 150, 120 }[rng.Next(3)], null, 1.0),
                GoalType.Score => (new[] { 80, 85, 90 }[rng.Next(3)], null, 1.0),
                GoalType.NewAirport => (1, null, 1.2),
                _ => (new[] { 60, 90, 120 }[rng.Next(3)], null, 1.0),
            };
            goals.Add(new DailyGoal(i, t, target, kind, (int)(crBase * weight), (int)(xpBase * weight)));
        }
        return goals;
    }
}
