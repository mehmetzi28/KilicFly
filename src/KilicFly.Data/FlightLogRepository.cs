using Dapper;
using KilicFly.Core;

namespace KilicFly.Data;

public sealed class FlightLogRepository(Database db)
{
    /// <summary>
    /// Marks flights left 'in progress' by a closed app as aborted, except <paramref name="keepFlightId"/>, the one that carries on.
    /// </summary>
    public int CloseAbandoned(long? keepFlightId = null)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM flight_saves WHERE flight_id <> COALESCE(@keepFlightId, -1)", new { keepFlightId });
        return c.Execute("UPDATE flight_logs SET result = 'aborted' WHERE result = 'in_progress' AND id <> COALESCE(@keepFlightId, -1)", new { keepFlightId });
    }

    /// <summary>Stores the flight in progress, replacing its previous save.</summary>
    public void Save(FlightSave save, DateTime utc)
    {
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO flight_saves(flight_id, saved_utc, state) VALUES (@FlightId, @t, @state)
            ON CONFLICT(flight_id) DO UPDATE SET saved_utc = excluded.saved_utc, state = excluded.state
            """, new { save.FlightId, t = utc.ToString("O"), state = save.ToJson() });
    }

    /// <summary>The pilot's flight that was in progress when the app closed, or null.</summary>
    public FlightSave? LoadSave(long pilotId)
    {
        using var c = db.Open();
        var json = c.QueryFirstOrDefault<string>(
            """
            SELECT s.state FROM flight_saves s JOIN flight_logs f ON f.id = s.flight_id
            WHERE f.pilot_id = @pilotId AND f.result = 'in_progress' ORDER BY s.flight_id DESC LIMIT 1
            """, new { pilotId });
        return json is null ? null : FlightSave.FromJson(json);
    }

    /// <summary>Gives up an interrupted flight: no pay, no costs, nothing moves.</summary>
    public void Drop(long flightId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE flight_logs SET result = 'aborted' WHERE id = @flightId", new { flightId }, tx);
        c.Execute("DELETE FROM flight_saves WHERE flight_id = @flightId", new { flightId }, tx);
        tx.Commit();
    }

    /// <summary>Forgets the track flown so far, for a flight that starts over.</summary>
    public void ClearTrack(long flightId)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM track_points WHERE flight_id = @flightId", new { flightId });
    }

    /// <summary>Newest flights first, for the logbook view.</summary>
    public IReadOnlyList<LogbookRow> Recent(long pilotId, int limit = 100)
    {
        using var c = db.Open();
        return c.Query<LogbookRow>(
            """
            SELECT id AS Id, COALESCE(block_off_utc, '') AS BlockOffUtc, dep_icao AS Dep,
                   COALESCE(arr_icao_actual, arr_icao_planned, '') AS Arr, COALESCE(sim_title, '') AS Aircraft,
                   block_minutes AS BlockMinutes, landing_vs_fpm AS LandingVsFpm, score AS Score,
                   payout AS Payout, result AS Result
            FROM flight_logs WHERE pilot_id = @pilotId ORDER BY id DESC LIMIT @limit
            """, new { pilotId, limit }).ToList();
    }

    /// <summary>The stored track of a flight (one point every 10 s), oldest first.</summary>
    public IReadOnlyList<TrackPointRow> Track(long flightId)
    {
        using var c = db.Open();
        return c.Query<TrackPointRow>(
            "SELECT lat AS Lat, lon AS Lon, alt_ft AS AltFt FROM track_points WHERE flight_id = @flightId ORDER BY t_utc",
            new { flightId }).ToList();
    }

    /// <summary>Creates the logbook row when tracking starts and returns its id.</summary>
    public long Start(long pilotId, long? jobId, long? aircraftId, FlightPlan plan, string simVersion)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>(
            """
            INSERT INTO flight_logs(pilot_id, job_id, aircraft_id, dep_icao, arr_icao_planned, sim_version)
            VALUES (@pilotId, @jobId, @aircraftId, @dep, @arr, @simVersion);
            SELECT last_insert_rowid();
            """,
            new { pilotId, jobId, aircraftId, dep = plan.Departure.Icao, arr = plan.Arrival.Icao, simVersion });
    }

    public void AddEvent(long flightId, FlightEvent e)
    {
        using var c = db.Open();
        c.Execute("INSERT INTO flight_events(flight_id, t_utc, kind, detail) VALUES (@flightId, @t, @Kind, @Detail)",
            new { flightId, t = e.TimeUtc.ToString("O"), e.Kind, e.Detail });
    }

    public void AddTrackPoint(long flightId, Telemetry t)
    {
        using var c = db.Open();
        c.Execute(
            "INSERT INTO track_points(flight_id, t_utc, lat, lon, alt_ft, gs_kts, vs_fpm) VALUES (@flightId, @ts, @Lat, @Lon, @AltitudeFt, @GroundSpeedKts, @VerticalSpeedFpm)",
            new { flightId, ts = t.TimeUtc.ToString("O"), t.Lat, t.Lon, t.AltitudeFt, t.GroundSpeedKts, t.VerticalSpeedFpm });
    }

    /// <summary>
    /// Writes the final report, pays the pilot, charges the flight's costs, logs hours and moves and wears
    /// the aircraft, all in one transaction.
    /// </summary>
    public void Finish(long flightId, long pilotId, FlightReport r, ScoreResult s, FlightPhase finalPhase,
        long? aircraftId = null, double conditionLoss = 0, IReadOnlyList<Charge>? charges = null)
    {
        var result = finalPhase switch
        {
            FlightPhase.Crashed => "crashed",
            FlightPhase.Aborted => "aborted",
            FlightPhase.Completed when r.SlewOrTeleport => "failed", // void: no passport stamp, no achievements
            FlightPhase.Completed when r.Diverted => "diverted",
            FlightPhase.Completed => "completed",
            _ => "failed",
        };

        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute(
            """
            UPDATE flight_logs SET
              sim_title = @AircraftTitle, arr_icao_actual = @ActualArrivalIcao,
              block_off_utc = @off, takeoff_utc = @to, landing_utc = @ldg, block_on_utc = @on,
              air_minutes = @AirMinutes, block_minutes = @BlockMinutes, distance_nm = @DistanceFlownNm,
              fuel_used_lbs = @FuelUsedLbs, landing_vs_fpm = @LandingVsFpm, landing_g = @LandingG,
              max_g = @MaxG, min_g = @MinG, bounces = @Bounces, overspeed_sec = @OverspeedSeconds,
              stall_sec = @StallSeconds, max_sim_rate = @MaxSimRate, slew_or_teleport = @SlewOrTeleport,
              score = @score, payout = @payout, xp_earned = @xp, result = @result
            WHERE id = @flightId
            """,
            new
            {
                r.AircraftTitle, r.ActualArrivalIcao,
                off = r.BlockOffUtc?.ToString("O"), to = r.TakeoffUtc?.ToString("O"),
                ldg = r.LandingUtc?.ToString("O"), on = r.BlockOnUtc?.ToString("O"),
                r.AirMinutes, r.BlockMinutes, r.DistanceFlownNm, r.FuelUsedLbs, r.LandingVsFpm, r.LandingG,
                r.MaxG, r.MinG, r.Bounces, r.OverspeedSeconds, r.StallSeconds, r.MaxSimRate, r.SlewOrTeleport,
                score = s.Score, payout = s.Payout, xp = s.Xp, result, flightId,
            }, tx);

        c.Execute(
            """
            UPDATE pilots SET cash = cash + @payout, xp = xp + @xp, total_hours = total_hours + @hours,
                   current_icao = COALESCE(@arr, current_icao)
            WHERE id = @pilotId
            """,
            new { payout = s.Payout, xp = s.Xp, hours = r.BlockMinutes / 60.0, arr = r.ActualArrivalIcao, pilotId }, tx);

        if (s.Payout != 0)
            c.Execute(
                "INSERT INTO transactions(pilot_id, amount, kind, ref_table, ref_id, note) VALUES (@pilotId, @amount, 'job_payout', 'flight_logs', @flightId, @note)",
                new { pilotId, amount = s.Payout, flightId, note = $"{r.DepartureIcao}-{r.ActualArrivalIcao ?? "?"} score {s.Score}" }, tx);

        foreach (var ch in charges ?? [])
        {
            c.Execute("UPDATE pilots SET cash = cash - @amount WHERE id = @pilotId", new { amount = ch.Amount, pilotId }, tx);
            c.Execute(
                "INSERT INTO transactions(pilot_id, amount, kind, ref_table, ref_id, note) VALUES (@pilotId, @amount, @kind, 'flight_logs', @flightId, @note)",
                new { pilotId, amount = -ch.Amount, kind = ch.Kind, flightId, note = ch.Note }, tx);
        }

        if (aircraftId is { } aid)
            c.Execute(
                """
                UPDATE aircraft SET
                  location_icao = COALESCE(@arr, location_icao),
                  airframe_hours = airframe_hours + @air, hours_since_check = hours_since_check + @air,
                  condition_pct = CASE WHEN ownership = 'owned' THEN MAX(0, condition_pct - @loss) ELSE condition_pct END
                WHERE id = @aid
                """, new { arr = r.ActualArrivalIcao, air = r.AirMinutes / 60.0, loss = conditionLoss, aid }, tx);

        c.Execute("DELETE FROM flight_saves WHERE flight_id = @flightId", new { flightId }, tx);
        tx.Commit();
    }
}

public sealed class TrackPointRow
{
    public double Lat { get; set; }
    public double Lon { get; set; }
    public double AltFt { get; set; }
}

public sealed class LogbookRow
{
    public long Id { get; set; }
    public string BlockOffUtc { get; set; } = "";
    public string Dep { get; set; } = "";
    public string Arr { get; set; } = "";
    public string Aircraft { get; set; } = "";
    public double? BlockMinutes { get; set; }
    public double? LandingVsFpm { get; set; }
    public long? Score { get; set; }
    public long? Payout { get; set; }
    public string Result { get; set; } = "";
    public string ResultText => Result.Length == 0 ? "" : char.ToUpperInvariant(Result[0]) + Result[1..].Replace('_', ' ');

    public string Date => DateTime.TryParse(BlockOffUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)
        ? d.ToLocalTime().ToString("dd MMM HH:mm") : "";
    public string Route => $"{Dep} \u2192 {Arr}";
}
