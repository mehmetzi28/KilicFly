using System.Globalization;
using Dapper;
using KilicFly.Core;
using Microsoft.Data.Sqlite;

namespace KilicFly.Data;

/// <summary>The pilot's company: AI pilots, their aircraft assignments, salaries and real-time AI flights.</summary>
public sealed class CompanyRepository(Database db)
{
    private const string SqlTime = "yyyy-MM-dd HH:mm:ss";

    public static string ToSql(DateTime utc) => utc.ToString(SqlTime, CultureInfo.InvariantCulture);
    public static DateTime FromSql(string s) => DateTime.ParseExact(s, SqlTime, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public CompanyRow? Get(long pilotId)
    {
        using var c = db.Open();
        return c.QueryFirstOrDefault<CompanyRow>(
            "SELECT name AS Name, founded_utc AS FoundedUtc FROM companies WHERE pilot_id = @pilotId", new { pilotId });
    }

    public string? Found(long pilotId, string name)
    {
        name = name.Trim();
        if (name.Length < 2) return "Give the company a name first.";
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM companies WHERE pilot_id = @pilotId", new { pilotId }, tx) > 0)
            return "You already run a company.";
        var (cash, xp) = c.QueryFirst<(long, long)>("SELECT cash, xp FROM pilots WHERE id = @pilotId", new { pilotId }, tx);
        if (Ranks.For(xp).Number < Company.MinRank)
            return $"Founding a company needs the rank {Ranks.All.First(r => r.Number == Company.MinRank).Title}.";
        if (cash < Company.FoundingCost) return $"Founding costs {Company.FoundingCost:N0} cr; you have {cash:N0} cr.";

        c.Execute("INSERT INTO companies(pilot_id, name) VALUES (@pilotId, @name)", new { pilotId, name }, tx);
        Money(c, tx, pilotId, -Company.FoundingCost, "company", null, $"Founded {name}");
        tx.Commit();
        return null;
    }

    public IReadOnlyList<AiPilotRow> Pilots(long pilotId)
    {
        using var c = db.Open();
        return c.Query<AiPilotRow>(
            """
            SELECT p.id AS Id, p.name AS Name, p.skill AS Skill, p.license AS License, p.salary_per_day AS SalaryPerDay,
                   p.aircraft_id AS AircraftId, p.on_duty AS OnDutyFlag, p.flights AS Flights, p.hours AS Hours,
                   COALESCE(a.registration, '') AS Registration, COALESCE(t.name, '') AS AircraftName,
                   COALESCE(a.location_icao, '') AS LocationIcao, COALESCE(a.condition_pct, 100) AS ConditionPct,
                   f.dep_icao AS FlyingFrom, f.arr_icao AS FlyingTo, f.end_utc AS FlyingUntil
            FROM ai_pilots p
            LEFT JOIN aircraft a ON a.id = p.aircraft_id
            LEFT JOIN aircraft_types t ON t.id = a.type_id
            LEFT JOIN ai_flights f ON f.ai_pilot_id = p.id AND f.status = 'flying'
            WHERE p.pilot_id = @pilotId AND p.fired = 0
            ORDER BY p.id
            """, new { pilotId }).ToList();
    }

    /// <summary>Today's applicants, without anyone who works or worked for you: they can't be hired again.</summary>
    public IReadOnlyList<AiPilotProfile> Applicants(long pilotId, DateOnly day)
    {
        using var c = db.Open();
        var known = c.Query<string>("SELECT name FROM ai_pilots WHERE pilot_id = @pilotId", new { pilotId }).ToHashSet();
        return Company.Candidates(pilotId, day).Where(a => !known.Contains(a.Name)).DistinctBy(a => a.Name).ToList();
    }

    public string? Hire(long pilotId, AiPilotProfile who, DateTime nowUtc)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM companies WHERE pilot_id = @pilotId", new { pilotId }, tx) == 0)
            return "Found a company first.";
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM ai_pilots WHERE pilot_id = @pilotId AND name = @Name", new { pilotId, who.Name }, tx) > 0)
            return $"{who.Name} already works for you (or did).";
        var cash = c.ExecuteScalar<long>("SELECT cash FROM pilots WHERE id = @pilotId", new { pilotId }, tx);
        if (cash < who.HiringFee) return $"Hiring {who.Name} costs {who.HiringFee:N0} cr up front; you have {cash:N0} cr.";

        var now = ToSql(nowUtc);
        var id = c.ExecuteScalar<long>(
            """
            INSERT INTO ai_pilots(pilot_id, name, skill, license, salary_per_day, hired_utc, paid_until_utc)
            VALUES (@pilotId, @Name, @Skill, @License, @SalaryPerDay, @now, @paidUntil);
            SELECT last_insert_rowid();
            """, new { pilotId, who.Name, who.Skill, who.License, who.SalaryPerDay, now, paidUntil = ToSql(nowUtc.AddDays(2)) }, tx); // the fee covers two days
        Money(c, tx, pilotId, -who.HiringFee, "hiring", id, $"Hired {who.Name}");
        tx.Commit();
        return null;
    }

    public string? Fire(long pilotId, long aiId)
    {
        using var c = db.Open();
        if (IsFlying(c, null, aiId)) return "Wait until the flight lands.";
        c.Execute("UPDATE ai_pilots SET fired = 1, on_duty = 0, aircraft_id = NULL WHERE id = @aiId AND pilot_id = @pilotId",
            new { aiId, pilotId });
        return null;
    }

    /// <summary>Gives an AI pilot one of your owned aircraft (or takes it away with null).</summary>
    public string? Assign(long pilotId, long aiId, long? aircraftId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        if (IsFlying(c, tx, aiId)) return "Wait until the flight lands.";
        if (aircraftId is { } aid)
        {
            var a = c.QueryFirstOrDefault<(string Ownership, string License, string Reg)>(
                """
                SELECT a.ownership, t.license_code, a.registration FROM aircraft a JOIN aircraft_types t ON t.id = a.type_id
                WHERE a.id = @aid AND a.pilot_id = @pilotId
                """, new { aid, pilotId }, tx);
            if (a.Ownership != "owned") return "AI pilots only fly aircraft you own.";
            var license = c.ExecuteScalar<string>("SELECT license FROM ai_pilots WHERE id = @aiId", new { aiId }, tx)!;
            if (!Company.CanFly(license, a.License)) return $"{a.Reg} needs {Wording.A(a.License)} pilot.";
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM ai_pilots WHERE aircraft_id = @aid AND id <> @aiId AND fired = 0", new { aid, aiId }, tx) > 0)
                return $"{a.Reg} already has a pilot.";
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM flight_logs WHERE aircraft_id = @aid AND result = 'in_progress'", new { aid }, tx) > 0)
                return $"You are flying {a.Reg} yourself: finish or cancel that flight first.";
            c.Execute("UPDATE pilots SET active_aircraft_id = NULL WHERE id = @pilotId AND active_aircraft_id = @aid", new { pilotId, aid }, tx);
        }
        c.Execute("UPDATE ai_pilots SET aircraft_id = @aircraftId, on_duty = CASE WHEN @aircraftId IS NULL THEN 0 ELSE on_duty END WHERE id = @aiId AND pilot_id = @pilotId",
            new { aircraftId, aiId, pilotId }, tx);
        tx.Commit();
        return null;
    }

    public void SetOnDuty(long pilotId, long aiId, bool onDuty)
    {
        using var c = db.Open();
        c.Execute("UPDATE ai_pilots SET on_duty = @onDuty WHERE id = @aiId AND pilot_id = @pilotId AND (aircraft_id IS NOT NULL OR @onDuty = 0)",
            new { aiId, pilotId, onDuty = onDuty ? 1 : 0 });
    }

    /// <summary>Aircraft ids given to AI pilots (the player can't fly these).</summary>
    public IReadOnlySet<long> AssignedAircraft(long pilotId)
    {
        using var c = db.Open();
        return c.Query<long>("SELECT aircraft_id FROM ai_pilots WHERE pilot_id = @pilotId AND fired = 0 AND aircraft_id IS NOT NULL",
            new { pilotId }).ToHashSet();
    }

    /// <summary>Charges salaries up to now, pro rata, once at least an hour has built up. Returns the total paid.</summary>
    public long PaySalaries(long pilotId, DateTime nowUtc)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        long total = 0;
        foreach (var (id, name, salary, paidUntil) in c.Query<(long, string, long, string)>(
                     "SELECT id, name, salary_per_day, paid_until_utc FROM ai_pilots WHERE pilot_id = @pilotId AND fired = 0", new { pilotId }, tx).ToList())
        {
            var hours = (nowUtc - FromSql(paidUntil)).TotalHours;
            if (hours < 1) continue;
            var amount = (long)Math.Round(salary * hours / 24);
            c.Execute("UPDATE ai_pilots SET paid_until_utc = @now WHERE id = @id", new { id, now = ToSql(nowUtc) }, tx);
            Money(c, tx, pilotId, -amount, "salary", id, $"Salary {name}, {hours:F1} h");
            total += amount;
        }
        // Out of money: everyone stops flying until the pilot earns some.
        if (c.ExecuteScalar<long>("SELECT cash FROM pilots WHERE id = @pilotId", new { pilotId }, tx) < 0)
            c.Execute("UPDATE ai_pilots SET on_duty = 0 WHERE pilot_id = @pilotId", new { pilotId }, tx);
        tx.Commit();
        return total;
    }

    /// <summary>On-duty AI pilots on the ground with an aircraft in flyable condition.</summary>
    public IReadOnlyList<AiPilotRow> ReadyToFly(long pilotId) =>
        Pilots(pilotId).Where(p => p.OnDuty && p.AircraftId is not null && p.FlyingTo is null && p.ConditionPct >= HangarRules.GroundedBelowPct).ToList();

    public long StartFlight(long aiId, long aircraftId, long? jobId, string dep, string arr, double nm, int reward, DateTime startUtc, DateTime endUtc)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>(
            """
            INSERT INTO ai_flights(ai_pilot_id, aircraft_id, job_id, dep_icao, arr_icao, distance_nm, reward, start_utc, end_utc)
            VALUES (@aiId, @aircraftId, @jobId, @dep, @arr, @nm, @reward, @start, @end);
            SELECT last_insert_rowid();
            """, new { aiId, aircraftId, jobId, dep, arr, nm, reward, start = ToSql(startUtc), end = ToSql(endUtc) });
    }

    public IReadOnlyList<AiFlightRow> Flying(long pilotId)
    {
        using var c = db.Open();
        return c.Query<AiFlightRow>(
            """
            SELECT f.id AS Id, f.ai_pilot_id AS AiPilotId, p.name AS PilotName, p.skill AS Skill, f.aircraft_id AS AircraftId,
                   a.registration AS Registration, a.type_id AS TypeId, a.condition_pct AS ConditionPct, f.job_id AS JobId,
                   f.dep_icao AS Dep, f.arr_icao AS Arr, f.distance_nm AS DistanceNm, f.reward AS Reward,
                   f.start_utc AS StartUtc, f.end_utc AS EndUtc
            FROM ai_flights f JOIN ai_pilots p ON p.id = f.ai_pilot_id JOIN aircraft a ON a.id = f.aircraft_id
            WHERE p.pilot_id = @pilotId AND f.status = 'flying'
            ORDER BY f.end_utc
            """, new { pilotId }).ToList();
    }

    /// <summary>Books a landed AI flight: pay, fuel, aircraft position and wear, pilot hours, the job.</summary>
    public void Complete(long pilotId, AiFlightRow f, AiFlightResult r)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var hours = (FromSql(f.EndUtc) - FromSql(f.StartUtc)).TotalHours;
        c.Execute(
            "UPDATE ai_flights SET status = 'done', score = @Score, payout = @Payout, fuel_cost = @FuelCost, incident = @Incident WHERE id = @id",
            new { r.Score, r.Payout, r.FuelCost, r.Incident, id = f.Id }, tx);
        var note = $"{f.Registration} {f.Dep}-{f.Arr} by {f.PilotName}, score {r.Score}";
        if (r.Payout != 0) Money(c, tx, pilotId, r.Payout, "ai_payout", f.Id, note);
        if (r.FuelCost != 0) Money(c, tx, pilotId, -r.FuelCost, "fuel", f.Id, $"Fuel, {note}");
        c.Execute(
            """
            UPDATE aircraft SET location_icao = @arr, airframe_hours = airframe_hours + @hours, hours_since_check = hours_since_check + @hours,
                   condition_pct = MAX(0, condition_pct - @loss)
            WHERE id = @aid
            """, new { arr = f.Arr, hours, loss = r.ConditionLoss, aid = f.AircraftId }, tx);
        c.Execute("UPDATE ai_pilots SET flights = flights + 1, hours = hours + @hours WHERE id = @id", new { hours, id = f.AiPilotId }, tx);
        if (f.JobId is { } jobId)
            c.Execute("UPDATE jobs SET status = 'completed' WHERE id = @jobId", new { jobId }, tx);
        tx.Commit();
    }

    /// <summary>The latest finished AI flights, for the company log.</summary>
    public IReadOnlyList<AiFlightLogRow> Recent(long pilotId, int limit = 50)
    {
        using var c = db.Open();
        return c.Query<AiFlightLogRow>(
            """
            SELECT f.end_utc AS EndUtc, p.name AS PilotName, a.registration AS Registration, f.dep_icao AS Dep, f.arr_icao AS Arr,
                   f.score AS Score, COALESCE(f.payout, 0) - COALESCE(f.fuel_cost, 0) AS Net, COALESCE(f.incident, '') AS Incident
            FROM ai_flights f JOIN ai_pilots p ON p.id = f.ai_pilot_id JOIN aircraft a ON a.id = f.aircraft_id
            WHERE p.pilot_id = @pilotId AND f.status = 'done'
            ORDER BY f.end_utc DESC LIMIT @limit
            """, new { pilotId, limit }).ToList();
    }

    private static bool IsFlying(SqliteConnection c, SqliteTransaction? tx, long aiId) =>
        c.ExecuteScalar<long>("SELECT COUNT(*) FROM ai_flights WHERE ai_pilot_id = @aiId AND status = 'flying'", new { aiId }, tx) > 0;

    private static void Money(SqliteConnection c, SqliteTransaction tx, long pilotId, long amount, string kind, long? refId, string note)
    {
        c.Execute("UPDATE pilots SET cash = cash + @amount WHERE id = @pilotId", new { pilotId, amount }, tx);
        c.Execute("INSERT INTO transactions(pilot_id, amount, kind, ref_table, ref_id, note) VALUES (@pilotId, @amount, @kind, 'company', @refId, @note)",
            new { pilotId, amount, kind, refId, note }, tx);
    }
}

public sealed class CompanyRow
{
    public string Name { get; set; } = "";
    public string FoundedUtc { get; set; } = "";
}

public sealed class AiPilotRow
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public long Skill { get; set; }
    public string License { get; set; } = "";
    public long SalaryPerDay { get; set; }
    public long? AircraftId { get; set; }
    public long OnDutyFlag { get; set; }
    public long Flights { get; set; }
    public double Hours { get; set; }
    public string Registration { get; set; } = "";
    public string AircraftName { get; set; } = "";
    public string LocationIcao { get; set; } = "";
    public double ConditionPct { get; set; }
    public string? FlyingFrom { get; set; }
    public string? FlyingTo { get; set; }
    public string? FlyingUntil { get; set; }

    public bool OnDuty => OnDutyFlag != 0;
    public long AircraftKey => AircraftId ?? 0;
    public string AircraftText => AircraftId is null ? "none" : $"{Registration} {AircraftName}";
    public string StatusText => FlyingTo is not null
        ? $"Flying {FlyingFrom} \u2192 {FlyingTo}, lands {CompanyRepository.FromSql(FlyingUntil!).ToLocalTime():HH:mm}"
        : AircraftId is null ? "No aircraft"
        : ConditionPct < HangarRules.GroundedBelowPct ? $"Grounded at {LocationIcao}: aircraft needs repair"
        : OnDuty ? $"Waiting for a job at {LocationIcao}" : $"Off duty at {LocationIcao}";
    public string SkillText => $"{Skill} ({License})";
    public string SalaryText => $"{SalaryPerDay:N0}/day";
    public string DutyText => OnDuty ? "Stand down" : "On duty";
}

public sealed class AiFlightRow
{
    public long Id { get; set; }
    public long AiPilotId { get; set; }
    public string PilotName { get; set; } = "";
    public long Skill { get; set; }
    public long AircraftId { get; set; }
    public string Registration { get; set; } = "";
    public long TypeId { get; set; }
    public double ConditionPct { get; set; }
    public long? JobId { get; set; }
    public string Dep { get; set; } = "";
    public string Arr { get; set; } = "";
    public double DistanceNm { get; set; }
    public long Reward { get; set; }
    public string StartUtc { get; set; } = "";
    public string EndUtc { get; set; } = "";
}

public sealed class AiFlightLogRow
{
    public string EndUtc { get; set; } = "";
    public string PilotName { get; set; } = "";
    public string Registration { get; set; } = "";
    public string Dep { get; set; } = "";
    public string Arr { get; set; } = "";
    public long? Score { get; set; }
    public long Net { get; set; }
    public string Incident { get; set; } = "";

    public string When => CompanyRepository.FromSql(EndUtc).ToLocalTime().ToString("dd MMM HH:mm");
    public string Route => $"{Dep} \u2192 {Arr}";
    public string NetText => $"{Net:+#,0;-#,0;0} cr";
}
