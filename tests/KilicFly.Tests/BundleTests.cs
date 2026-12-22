using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class BundleTests
{
    private static readonly AircraftType C208 = HangarRules.Catalog.First(t => t.IcaoType == "C208"); // 9 seats, 2,500 lb

    private static BundleItem Job(long id, string arr = "LTBU", int lbs = 400, int pax = 0, long? limit = null) =>
        new(id, "LTBA", arr, 60, lbs, pax, "SEP", limit);

    [Fact]
    public void Jobs_to_the_same_place_fit_together_until_the_aircraft_is_full()
    {
        var picked = new List<BundleItem> { Job(1, lbs: 1_000) };
        Assert.Null(JobBundles.Problem(picked, Job(2, lbs: 1_000), C208));
        picked.Add(Job(2, lbs: 1_000));
        Assert.Contains("Together", JobBundles.Problem(picked, Job(3, lbs: 800), C208));   // 2,800 lb > 2,500
        Assert.Contains("LTBQ", JobBundles.Problem(picked, Job(4, arr: "LTBQ"), C208));    // other destination
        Assert.NotNull(JobBundles.Problem(picked, Job(1), C208));                          // already in
        Assert.Contains("seats", JobBundles.Problem([Job(5, pax: 6, lbs: 1_000)], Job(6, pax: 4, lbs: 700), C208));
    }

    [Fact]
    public void The_tightest_time_limit_counts()
    {
        Assert.Null(JobBundles.TimeLimit([Job(1), Job(2)]));
        Assert.Equal(45, JobBundles.TimeLimit([Job(1, limit: 90), Job(2), Job(3, limit: 45)]));
    }

    [Fact]
    public void Daily_goals_count_every_job_on_the_flight()
    {
        var jobs = new DailyGoal(0, GoalType.Jobs, 3, null, 1000, 100);
        var medical = new DailyGoal(1, GoalType.Kind, 1, JobKind.Medical, 1000, 100);
        var flight = new GoalFlight(true, true, JobKind.Cargo, 60, 30, -150, 90, false, 3, [JobKind.Cargo, JobKind.Medical, JobKind.Cargo]);
        Assert.Equal(3, jobs.Contribution(flight));
        Assert.Equal(1, medical.Contribution(flight));
    }

    [Fact]
    public void Every_job_on_a_flight_counts_as_delivered()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute("INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES ('LTBA', 'large_airport', 'Ataturk', 40.97, 28.81, 9843, 1), ('LTBU', 'medium_airport', 'Corlu', 41.13, 27.91, 9843, 1)");
        var pilot = db.CreatePilot("Test", "LTBA", GameModes.Normal);
        using (var c = db.Open())
        {
            c.Execute("INSERT INTO flight_logs(id, pilot_id, dep_icao, arr_icao_planned, arr_icao_actual, result) VALUES (7, @pilot, 'LTBA', 'LTBU', 'LTBU', 'completed')", new { pilot });
            foreach (var (id, kind) in new[] { (1, "cargo"), (2, "medical"), (3, "cargo") })
                c.Execute("""
                    INSERT INTO jobs(id, kind, dep_icao, arr_icao, distance_nm, pax, payload_lbs, cargo_desc, required_license, min_rank, reward, xp_reward, expires_utc)
                    VALUES (@id, @kind, 'LTBA', 'LTBU', 60, 0, 300, 'Boxes', 'SEP', 1, 1000, 50, datetime('now', '+1 day'))
                    """, new { id, kind });
        }
        var jobs = new JobRepository(db);
        foreach (var id in new long[] { 1, 2, 3 }) { Assert.True(jobs.Accept(id, pilot)); jobs.Finish(id, true, 7); }
        jobs.Unaccept(1); // finished jobs can't be put back
        var stats = new CareerRepository(db).Stats(pilot);
        Assert.Equal(3, stats.JobsDelivered);
        Assert.Equal(2, stats.CargoJobs);
        Assert.Equal(1, stats.MedicalJobs);
    }

    [Fact]
    public void A_given_up_job_can_still_expire()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute("INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES ('LTBA', 'large_airport', 'Ataturk', 40.97, 28.81, 9843, 1), ('LTBU', 'medium_airport', 'Corlu', 41.13, 27.91, 9843, 1)");
        var pilot = db.CreatePilot("Test", "LTBA", GameModes.Normal);
        using (var c = db.Open())
            c.Execute("""
                INSERT INTO jobs(id, kind, dep_icao, arr_icao, distance_nm, pax, payload_lbs, cargo_desc, required_license, min_rank, reward, xp_reward, expires_utc)
                VALUES (1, 'cargo', 'LTBA', 'LTBU', 60, 0, 300, 'Boxes', 'SEP', 1, 1000, 50, datetime('now', '-1 minute'))
                """);
        var jobs = new JobRepository(db);
        var logbook = new FlightLogRepository(db);
        Assert.True(jobs.Accept(1, pilot));
        var plan = new FlightPlan(db.FindAirport("LTBA")!, db.FindAirport("LTBU")!, 300, TimeSpan.Zero, TimeSpan.Zero);
        var flight = logbook.Start(pilot, 1, null, plan, "test");
        logbook.Drop(flight);
        jobs.Unaccept(1);

        jobs.EnsureBoard(db.FindAirport("LTBA")!, HangarRules.Catalog[1].AsClass(), 1); // deletes the expired offer
        Assert.DoesNotContain(jobs.Board("LTBA"), j => j.Description == "Boxes");
        Assert.Single(logbook.Recent(pilot)); // the flight stays in the logbook
    }
}
