using Dapper;
using KilicFly.Core;
using Microsoft.Data.Sqlite;

namespace KilicFly.Data;

/// <summary>Achievements, daily goals and the airport passport. Rewards go to the pilot's cash and XP.</summary>
public sealed class CareerRepository(Database db)
{
    // Flights that count as "you were there": finished normally or diverted (you still landed somewhere).
    private const string Landed = "result IN ('completed','diverted')";

    public CareerStats Stats(long pilotId)
    {
        using var c = db.Open();
        var f = c.QuerySingle<StatsRow>(
            $"""
            SELECT COUNT(*) AS Flights,
                   COALESCE(SUM(block_minutes), 0) / 60.0 AS Hours,
                   COALESCE(SUM(distance_nm), 0) AS TotalNm,
                   COALESCE(MAX(distance_nm), 0) AS LongestNm,
                   COALESCE(SUM(CASE WHEN landing_vs_fpm < 0 AND landing_vs_fpm >= @butter THEN 1 ELSE 0 END), 0) AS Butter,
                   COALESCE(SUM(CASE WHEN score >= @great THEN 1 ELSE 0 END), 0) AS Great
            FROM flight_logs WHERE pilot_id = @pilotId AND {Landed}
            """, new { pilotId, butter = Achievements.ButterFpm, great = Achievements.GreatScore });
        var kinds = c.Query<KindCount>(
            """
            SELECT j.kind AS Kind, COUNT(DISTINCT j.id) AS N FROM flight_logs f JOIN jobs j ON (j.flight_id = f.id OR j.id = f.job_id)
            WHERE f.pilot_id = @pilotId AND f.result = 'completed' AND j.status = 'completed' GROUP BY j.kind
            """, new { pilotId }).ToDictionary(k => k.Kind, k => (int)k.N);
        var passport = Passport(c, pilotId);
        var owned = c.ExecuteScalar<long>("SELECT COUNT(*) FROM aircraft WHERE pilot_id = @pilotId AND ownership = 'owned'", new { pilotId });
        var company = c.ExecuteScalar<long>("SELECT COUNT(*) FROM companies WHERE pilot_id = @pilotId", new { pilotId }) > 0;
        var xp = c.ExecuteScalar<long>("SELECT xp FROM pilots WHERE id = @pilotId", new { pilotId });
        var goals = c.ExecuteScalar<long>("SELECT COUNT(*) FROM daily_goals WHERE pilot_id = @pilotId AND done_utc IS NOT NULL", new { pilotId });

        return new CareerStats(
            Flights: (int)f.Flights, JobsDelivered: kinds.Values.Sum(),
            CargoJobs: kinds.GetValueOrDefault("cargo"), CharterJobs: kinds.GetValueOrDefault("charter"),
            BushJobs: kinds.GetValueOrDefault("bush"), MedicalJobs: kinds.GetValueOrDefault("medical"),
            Hours: f.Hours, TotalNm: f.TotalNm, LongestNm: f.LongestNm,
            Airports: passport.Count, Countries: passport.Select(p => p.Country).Where(x => x.Length > 0).Distinct().Count(),
            ButterLandings: (int)f.Butter, GreatScores: (int)f.Great, OwnedAircraft: (int)owned, HasCompany: company,
            Rank: Ranks.For((int)xp).Number, GoalsDone: (int)goals,
            Tours: kinds.GetValueOrDefault("sightseeing"), Skydives: kinds.GetValueOrDefault("skydiving"), Rescues: kinds.GetValueOrDefault("rescue"),
            Supplies: kinds.GetValueOrDefault("supply"));
    }

    public IReadOnlyDictionary<string, string> Unlocked(long pilotId)
    {
        using var c = db.Open();
        return c.Query<UnlockRow>("SELECT code AS Code, unlocked_utc AS At FROM achievements WHERE pilot_id = @pilotId", new { pilotId })
            .ToDictionary(r => r.Code, r => r.At);
    }

    /// <summary>Unlocks every achievement the pilot has reached, pays its reward and returns what was new.</summary>
    public IReadOnlyList<Achievement> CheckAchievements(long pilotId)
    {
        var stats = Stats(pilotId);
        var fresh = Achievements.NewlyReached(stats, Unlocked(pilotId).Keys.ToHashSet());
        if (fresh.Count == 0) return fresh;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        foreach (var a in fresh)
        {
            c.Execute("INSERT OR IGNORE INTO achievements(pilot_id, code) VALUES (@pilotId, @code)", new { pilotId, code = a.Code }, tx);
            Reward(c, tx, pilotId, a.RewardCr, a.RewardXp, "achievement", $"Achievement: {a.Title}");
        }
        tx.Commit();
        return fresh;
    }

    /// <summary>Today's goals (created on first use, the same all day).</summary>
    public IReadOnlyList<GoalRow> Goals(long pilotId, DateOnly day)
    {
        using var c = db.Open();
        var key = day.ToString("yyyy-MM-dd");
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM daily_goals WHERE pilot_id = @pilotId AND day = @key", new { pilotId, key }) == 0)
        {
            var xp = c.ExecuteScalar<long>("SELECT xp FROM pilots WHERE id = @pilotId", new { pilotId });
            foreach (var g in DailyGoals.For(pilotId, day, Ranks.For((int)xp).Number))
                c.Execute(
                    """
                    INSERT OR IGNORE INTO daily_goals(pilot_id, day, slot, type, kind, target, reward_cr, reward_xp)
                    VALUES (@pilotId, @key, @Slot, @type, @kind, @Target, @RewardCr, @RewardXp)
                    """, new { pilotId, key, g.Slot, type = g.Type.ToString(), kind = g.Kind?.ToString(), g.Target, g.RewardCr, g.RewardXp });
        }
        return c.Query<GoalRow>(
            """
            SELECT slot AS Slot, type AS Type, kind AS Kind, target AS Target, progress AS Progress,
                   reward_cr AS RewardCr, reward_xp AS RewardXp, done_utc AS DoneUtc
            FROM daily_goals WHERE pilot_id = @pilotId AND day = @key ORDER BY slot
            """, new { pilotId, key }).ToList();
    }

    /// <summary>Adds a finished flight to today's goals, pays finished goals (and the all-three bonus). Returns messages.</summary>
    public IReadOnlyList<string> RecordFlight(long pilotId, DateOnly day, GoalFlight flight)
    {
        var rows = Goals(pilotId, day);
        var messages = new List<string>();
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var key = day.ToString("yyyy-MM-dd");
        var openBefore = rows.Count(r => !r.Done);
        var finished = 0;
        foreach (var r in rows.Where(r => !r.Done))
        {
            var add = r.ToGoal().Contribution(flight);
            if (add <= 0) continue;
            var progress = Math.Min(r.Target, r.Progress + add);
            var done = progress >= r.Target;
            c.Execute(
                "UPDATE daily_goals SET progress = @progress, done_utc = CASE WHEN @done THEN datetime('now') END WHERE pilot_id = @pilotId AND day = @key AND slot = @Slot",
                new { progress, done, pilotId, key, r.Slot }, tx);
            if (!done) continue;
            finished++;
            Reward(c, tx, pilotId, (int)r.RewardCr, (int)r.RewardXp, "daily_goal", $"Daily goal: {r.Text}");
            messages.Add($"Daily goal done: {r.Text} (+{r.RewardCr:N0} cr, +{r.RewardXp} XP)");
        }
        if (finished > 0 && finished == openBefore && rows.Count == DailyGoals.PerDay)
        {
            var xp = c.ExecuteScalar<long>("SELECT xp FROM pilots WHERE id = @pilotId", new { pilotId }, tx);
            var (cr, bx) = DailyGoals.Bonus(Ranks.For((int)xp).Number);
            Reward(c, tx, pilotId, cr, bx, "daily_goal", "All daily goals");
            messages.Add($"All three daily goals done: bonus +{cr:N0} cr, +{bx} XP");
        }
        tx.Commit();
        return messages;
    }

    /// <summary>True if the pilot never landed at <paramref name="icao"/> (nor left from it) before this flight.</summary>
    public bool IsNewAirport(long pilotId, string icao, long excludingFlightId)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>(
            $"""
            SELECT COUNT(*) FROM flight_logs WHERE pilot_id = @pilotId AND id <> @excludingFlightId AND {Landed}
              AND (dep_icao = @icao OR arr_icao_actual = @icao)
            """, new { pilotId, icao, excludingFlightId }) == 0;
    }

    public long LastFlightId(long pilotId)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long?>("SELECT MAX(id) FROM flight_logs WHERE pilot_id = @pilotId", new { pilotId }) ?? 0;
    }

    public IReadOnlyList<PassportRow> Passport(long pilotId)
    {
        using var c = db.Open();
        return Passport(c, pilotId);
    }

    private static List<PassportRow> Passport(SqliteConnection c, long pilotId) =>
        c.Query<PassportRow>(
            $"""
            WITH visits AS (
                SELECT dep_icao AS icao, block_off_utc AS t FROM flight_logs WHERE pilot_id = @pilotId AND {Landed}
                UNION ALL
                SELECT arr_icao_actual, block_on_utc FROM flight_logs WHERE pilot_id = @pilotId AND {Landed} AND arr_icao_actual IS NOT NULL
            )
            SELECT v.icao AS Icao, COALESCE(a.name, '') AS Name, COALESCE(a.iso_country, '') AS Country,
                   COALESCE(a.municipality, '') AS City, COUNT(*) AS Visits, MIN(v.t) AS FirstUtc,
                   COALESCE(a.lat, 0) AS Lat, COALESCE(a.lon, 0) AS Lon
            FROM visits v LEFT JOIN airports a ON a.ident = v.icao
            GROUP BY v.icao ORDER BY MIN(v.t) DESC
            """, new { pilotId }).ToList();

    private static void Reward(SqliteConnection c, SqliteTransaction tx, long pilotId, int cr, int xp, string kind, string note)
    {
        c.Execute("UPDATE pilots SET cash = cash + @cr, xp = xp + @xp WHERE id = @pilotId", new { cr, xp, pilotId }, tx);
        if (cr != 0)
            c.Execute("INSERT INTO transactions(pilot_id, amount, kind, note) VALUES (@pilotId, @cr, @kind, @note)",
                new { pilotId, cr, kind, note }, tx);
    }

    private sealed class StatsRow
    {
        public long Flights { get; set; }
        public double Hours { get; set; }
        public double TotalNm { get; set; }
        public double LongestNm { get; set; }
        public long Butter { get; set; }
        public long Great { get; set; }
    }

    private sealed class KindCount
    {
        public string Kind { get; set; } = "";
        public long N { get; set; }
    }

    private sealed class UnlockRow
    {
        public string Code { get; set; } = "";
        public string At { get; set; } = "";
    }
}

public sealed class GoalRow
{
    public long Slot { get; set; }
    public string Type { get; set; } = "";
    public string? Kind { get; set; }
    public double Target { get; set; }
    public double Progress { get; set; }
    public long RewardCr { get; set; }
    public long RewardXp { get; set; }
    public string? DoneUtc { get; set; }

    public bool Done => DoneUtc is not null;
    public DailyGoal ToGoal() => new((int)Slot, Enum.Parse<GoalType>(Type), Target,
        Kind is null ? null : Enum.Parse<JobKind>(Kind), (int)RewardCr, (int)RewardXp);
    public string Text => ToGoal().Text;
    public bool IsOnce => ToGoal().Type is GoalType.Soft or GoalType.Score or GoalType.NewAirport or GoalType.Kind;
    public string ProgressText => Done ? "Done" : IsOnce ? "Not yet" : $"{Progress:N0} / {Target:N0}";
    public double Percent => Target <= 0 ? 0 : Math.Min(100, 100 * Progress / Target);
    public string RewardText => $"{RewardCr:N0} cr \u00b7 {RewardXp} XP";
}

public sealed class PassportRow
{
    public string Icao { get; set; } = "";
    public string Name { get; set; } = "";
    public string Country { get; set; } = "";
    public string City { get; set; } = "";
    public long Visits { get; set; }
    public string? FirstUtc { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }

    public string FirstText => DateTime.TryParse(FirstUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)
        ? d.ToLocalTime().ToString("d MMM yyyy") : "";
}
