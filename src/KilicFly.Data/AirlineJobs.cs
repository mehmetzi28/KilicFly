using Dapper;
using KilicFly.Core;
using Microsoft.Data.Sqlite;

namespace KilicFly.Data;

/// <summary>
/// Paid jobs on real airline flights. They are ordinary jobs; a table beside the jobs remembers which flight each one is.
/// </summary>
public sealed class AirlineJobs(Database db)
{
    /// <summary>How many airline flights the board offers at a time.</summary>
    public const int BoardOffers = 5;

    /// <summary>Runs on every start: a trigger is lost when the jobs table is rebuilt, and a job's number can be given out again.</summary>
    internal static void CreateTable(SqliteConnection c) => c.Execute(
        """
        CREATE TABLE IF NOT EXISTS airline_jobs (
            job_id       INTEGER PRIMARY KEY,
            callsign     TEXT NOT NULL,
            airline_icao TEXT NOT NULL,
            airline_iata TEXT NOT NULL,
            airline      TEXT NOT NULL,
            number       TEXT NOT NULL
        );
        CREATE TRIGGER IF NOT EXISTS airline_jobs_gone AFTER DELETE ON jobs
        BEGIN DELETE FROM airline_jobs WHERE job_id = OLD.id; END;
        """);

    /// <summary>Fills in which of the jobs are airline flights.</summary>
    public void Mark(IReadOnlyCollection<JobRow> jobs)
    {
        using var c = db.Open();
        var flights = c.Query<Row>(
            "SELECT job_id AS JobId, callsign AS Callsign, airline_icao AS Icao, airline_iata AS Iata, airline AS Airline, number AS Number FROM airline_jobs WHERE job_id IN @ids",
            new { ids = jobs.Select(j => j.Id) }).ToDictionary(r => r.JobId);
        foreach (var j in jobs)
            if (flights.TryGetValue(j.Id, out var r))
                j.Airline = new AirlineFlight(r.Callsign, r.Icao, r.Number, r.Iata, r.Airline, j.Dep, j.Arr);
    }

    /// <summary>
    /// Tops the board up to <paramref name="target"/> airline flights this aircraft can fly, each to another airport.
    /// Flights in <paramref name="flying"/> (callsigns in the air now) go first. Returns how many were added.
    /// </summary>
    public int EnsureBoard(AirportRef origin, IReadOnlyList<AirlineFlight> flights, IReadOnlySet<string> flying, AircraftClass ac, int rank,
        int target = BoardOffers, Random? rng = null, double payMultiplier = 1)
    {
        rng ??= Random.Shared;
        using var c = db.Open();
        var there = c.Query<string>(
            """
            SELECT j.arr_icao FROM jobs j JOIN airline_jobs a ON a.job_id = j.id
            WHERE j.dep_icao = @icao AND j.status = 'available' AND j.expires_utc > datetime('now')
            """, new { icao = origin.Icao }).ToList();
        if (there.Count >= target) return 0;

        var airports = Airports(flights.Select(f => f.Arr));
        var picks = flights
            .Where(f => !there.Contains(f.Arr) && airports.TryGetValue(f.Arr, out var a) && JobGenerator.DestinationProblem(origin, a, ac) is null)
            .OrderByDescending(f => flying.Contains(f.Callsign)).ThenBy(_ => rng.Next())
            .DistinctBy(f => f.Arr)
            .Take(target - there.Count)
            .ToList();
        foreach (var f in picks) Insert(c, f, JobGenerator.AirlineOffer(origin, airports[f.Arr], ac, f.IsCargo, rank, rng, DateTime.UtcNow, payMultiplier));
        return picks.Count;
    }

    /// <summary>Puts one flight on the board, or finds it there. Problem says why it can't be a job for this aircraft.</summary>
    public (long JobId, string? Problem) Take(AirportRef origin, AirlineFlight flight, AircraftClass ac, int rank, Random? rng = null, double payMultiplier = 1)
    {
        if (!Airports([flight.Arr]).TryGetValue(flight.Arr, out var dest)) return (0, $"Unknown airport: {flight.Arr}");
        if (JobGenerator.DestinationProblem(origin, dest, ac) is { } why) return (0, why);
        using var c = db.Open();
        var have = c.ExecuteScalar<long?>(
            """
            SELECT j.id FROM jobs j JOIN airline_jobs a ON a.job_id = j.id
            WHERE a.callsign = @callsign AND j.dep_icao = @dep AND j.arr_icao = @arr AND j.status = 'available' AND j.expires_utc > datetime('now')
              AND j.required_license = @lic AND j.payload_lbs <= @payload AND j.pax <= @seats
            """, new { callsign = flight.Callsign, dep = origin.Icao, arr = dest.Icao, lic = ac.License, payload = ac.MaxPayloadLbs, seats = ac.Seats });
        return (have ?? Insert(c, flight, JobGenerator.AirlineOffer(origin, dest, ac, flight.IsCargo, rank, rng ?? Random.Shared, DateTime.UtcNow, payMultiplier)), null);
    }

    private static long Insert(SqliteConnection c, AirlineFlight f, JobOffer offer)
    {
        JobRepository.Insert(c, [offer]);
        var id = c.ExecuteScalar<long>("SELECT last_insert_rowid()");
        c.Execute("INSERT OR REPLACE INTO airline_jobs(job_id, callsign, airline_icao, airline_iata, airline, number) VALUES (@id, @Callsign, @AirlineIcao, @AirlineIata, @Airline, @FlightNumber)",
            new { id, f.Callsign, f.AirlineIcao, f.AirlineIata, f.Airline, f.FlightNumber });
        return id;
    }

    /// <summary>Airports by exact code, with the facts that decide whether an aircraft can go there. Unknown codes are left out.</summary>
    public IReadOnlyDictionary<string, JobAirport> Airports(IEnumerable<string> icaos)
    {
        using var c = db.Open();
        return c.Query<AirportRow>(
            """
            SELECT ident AS Icao, name AS Name, lat AS Lat, lon AS Lon, type AS Type, longest_rwy_ft AS RunwayFt, COALESCE(has_paved_rwy, 0) AS Paved
            FROM airports WHERE ident IN @icaos
            """, new { icaos = icaos.Distinct().ToList() })
            .ToDictionary(a => a.Icao, a => new JobAirport(a.Icao, a.Name, a.Lat, a.Lon, a.Type, (int?)a.RunwayFt, a.Paved != 0));
    }

    private sealed class Row
    {
        public long JobId { get; set; }
        public string Callsign { get; set; } = "";
        public string Icao { get; set; } = "";
        public string Iata { get; set; } = "";
        public string Airline { get; set; } = "";
        public string Number { get; set; } = "";
    }

    private sealed class AirportRow
    {
        public string Icao { get; set; } = "";
        public string Name { get; set; } = "";
        public double Lat { get; set; }
        public double Lon { get; set; }
        public string Type { get; set; } = "";
        public long? RunwayFt { get; set; }
        public long Paved { get; set; }
    }
}
