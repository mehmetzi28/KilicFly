using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class RecoveryTests
{
    private static readonly AirportRef Dep = new("LTBA", 41.0, 29.0);
    private static readonly AirportRef Arr = new("LTFM", 42.0, 29.0); // 60 nm north

    private static FlightPlan Plan() => new(Dep, Arr, 400, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

    /// <summary>A flight cruising north, some way out of the departure.</summary>
    private static FakeSim Cruising(double cruiseSeconds = 600)
    {
        var sim = new FakeSim(new FlightTracker(Plan()));
        sim.Run(66);
        sim.Brake = false; sim.Gs = 10; sim.Run(30);
        sim.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4));
        sim.OnGround = false; sim.Gs = 120; sim.Vs = 700; sim.Run(120);
        sim.Vs = 0; sim.Run(cruiseSeconds);
        Assert.Equal(FlightPhase.Cruise, sim.Tracker.Phase);
        return sim;
    }

    /// <summary>Saves through JSON like the database does, and continues with a new tracker.</summary>
    private static FakeSim Reopen(FakeSim old, double secondsLater, bool simRestarted)
    {
        var save = new FlightSave(1, 1, old.T, Plan(), old.Tracker.Save(old.T), 1000, 50, null, null, false, 1,
            new FlightContext([7], [JobKind.Cargo], "t", "d", new LoadoutRequest(230, 0, 170, 200)));
        var back = FlightSave.FromJson(save.ToJson())!;
        Assert.Equal([7], back.Context.JobIds);
        var tracker = FlightTracker.Restore(back.Plan, back.Tracker);
        tracker.SimRestarted = simRestarted;
        return new FakeSim(tracker)
        {
            T = old.T.AddSeconds(secondsLater), Lat = old.Lat, Lon = old.Lon, AltAgl = old.AltAgl, Gs = old.Gs, Vs = old.Vs,
            OnGround = old.OnGround, Brake = old.Brake, Engine = old.Engine, Fuel = old.Fuel,
        };
    }

    [Fact]
    public void Sim_crash_in_cruise_carries_on_near_the_same_place()
    {
        var old = Cruising();
        var used = old.Tracker.Report.FuelAtBlockOffLbs - old.Fuel;
        var sim = Reopen(old, 3600, simRestarted: true);
        TimeSpan? lost = null;
        sim.Tracker.Resumed += l => lost = l;
        sim.Lat += 0.1;      // 6 nm further on
        sim.Fuel = 500;      // tanks filled differently in the new session

        sim.Run(1);
        Assert.False(sim.Tracker.Interrupted);
        Assert.Equal(FlightPhase.Cruise, sim.Tracker.Phase);
        Assert.False(sim.Tracker.Report.SlewOrTeleport);
        Assert.Equal(3600, lost!.Value.TotalSeconds, 0);

        sim.Tracker.Abort(sim.T, "stop");
        Assert.Equal(used, sim.Tracker.Report.FuelUsedLbs, 0); // the refuelling is neither burned nor credited
    }

    [Fact]
    public void Time_away_is_not_logged_as_flying()
    {
        var old = Cruising();
        var sim = Reopen(old, 7200, simRestarted: true);
        var airborneSoFar = (old.T - old.Tracker.Report.TakeoffUtc!.Value).TotalMinutes;
        sim.Run(60);
        sim.OnGround = true; sim.Run(0.1);
        Assert.InRange(sim.Tracker.Report.AirMinutes, airborneSoFar + 0.9, airborneSoFar + 1.2);
    }

    [Fact]
    public void After_a_sim_restart_far_away_or_on_the_ground_keeps_waiting()
    {
        var sim = Reopen(Cruising(), 3600, simRestarted: true);
        var (lat, agl) = (sim.Lat, sim.AltAgl);
        sim.Lat = 0; sim.Lon = 0; sim.OnGround = true; sim.AltAgl = 0; sim.Gs = 0; // the main menu
        sim.Run(5);
        Assert.True(sim.Tracker.Interrupted);
        sim.Tracker.OnCrash(sim.T);
        Assert.Equal(FlightPhase.Cruise, sim.Tracker.Phase); // nothing that happens meanwhile counts

        sim.Lat = Arr.Lat; sim.Lon = Arr.Lon; // loading in at the destination is no delivery
        sim.Run(5);
        Assert.True(sim.Tracker.Interrupted);

        sim.Lat = Dep.Lat; sim.Lon = Dep.Lon;
        sim.Run(5);
        Assert.True(sim.Tracker.Interrupted);
        Assert.True(sim.Tracker.CanStartOver(sim.Sample()));

        sim.Lat = lat; sim.OnGround = false; sim.AltAgl = agl; sim.Gs = 120;
        sim.Run(1);
        Assert.False(sim.Tracker.Interrupted);
    }

    [Fact]
    public void Closing_only_KilicFly_lets_the_flight_go_on_without_it()
    {
        var old = Cruising(300);
        var sim = Reopen(old, 600, simRestarted: false);
        sim.Lat += 20 / 60.0;  // 10 minutes at 120 kt
        sim.Fuel -= 20;
        var before = sim.Tracker.Report.DistanceFlownNm;
        sim.Run(1);
        var r = sim.Tracker.Report;
        Assert.False(r.SlewOrTeleport);
        Assert.InRange(r.DistanceFlownNm - before, 19.9, 20.2);
        Assert.InRange(r.LostAirMinutes, 0, 0.1);
        sim.Tracker.Abort(sim.T, "stop");
        Assert.Equal(r.FuelAtBlockOffLbs - sim.Fuel, r.FuelUsedLbs, 1);
    }

    [Fact]
    public void Landing_while_KilicFly_was_closed_still_delivers_without_a_rating()
    {
        var sim = Reopen(Cruising(300), 2400, simRestarted: false);
        sim.Lat = Arr.Lat; sim.OnGround = true; sim.AltAgl = 0; sim.Gs = 0; sim.Vs = 0; sim.Brake = true; sim.Engine = false;
        sim.Run(65);
        var r = sim.Tracker.Report;
        Assert.Equal(FlightPhase.Completed, sim.Tracker.Phase);
        Assert.True(r.Delivered(sim.Tracker.Phase));
        Assert.Null(r.LandingVsFpm);
        var score = Scorer.Score(r, Plan(), 1000, 50);
        Assert.DoesNotContain(score.Lines, l => l.Reason.StartsWith("Landing"));
        Assert.NotEmpty(score.Warnings);
    }

    [Fact]
    public void Reloading_at_the_departure_is_not_a_landing()
    {
        var sim = Reopen(Cruising(40), 300, simRestarted: false);
        sim.Lat = Dep.Lat; sim.OnGround = true; sim.AltAgl = 0; sim.Gs = 0;
        sim.Run(5);
        Assert.True(sim.Tracker.Interrupted);
    }

    [Fact]
    public void Interrupted_boarding_starts_again_by_itself()
    {
        var old = new FakeSim(new FlightTracker(Plan()));
        old.Run(40);
        Assert.Equal(FlightPhase.Boarding, old.Tracker.Phase);
        var sim = Reopen(old, 900, simRestarted: true);
        sim.Run(30);
        Assert.Equal(FlightPhase.Boarding, sim.Tracker.Phase);
        Assert.True(sim.Tracker.BoardingRemaining.TotalSeconds > 25); // the 15 minutes away didn't load anything
    }

    [Fact]
    public void Interrupted_after_landing_finishes_at_the_gate()
    {
        var s3 = Cruising(1500);
        s3.Run(240);
        s3.Lat = Arr.Lat; s3.Vs = -300; s3.AltAgl = 50;
        s3.Run(60, until: s => s.OnGround);
        s3.Run(30, s => s.Gs = Math.Max(8, s.Gs - 0.25));
        Assert.Equal(FlightPhase.TaxiIn, s3.Tracker.Phase);
        var vs = s3.Tracker.Report.LandingVsFpm;
        var back = Reopen(s3, 3600, simRestarted: true);
        back.Gs = 0; back.Brake = true; back.Engine = false;
        back.Run(65);
        Assert.Equal(FlightPhase.Completed, back.Tracker.Phase);
        Assert.Equal(vs, back.Tracker.Report.LandingVsFpm);
        Assert.False(back.Tracker.Report.Diverted);
    }

    [Fact]
    public void Unreadable_saves_are_ignored()
    {
        Assert.Null(FlightSave.FromJson("{}"));
        Assert.Null(FlightSave.FromJson("not json"));
    }

    // ---------- database ----------

    private static (Database Db, long Pilot) NewDb()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES
                  ('LTBA', 'large_airport', 'Ataturk', 40.9769, 28.8146, 9843, 1),
                  ('LTFM', 'large_airport', 'Istanbul', 41.2622, 28.7278, 13451, 1),
                  ('LTBU', 'medium_airport', 'Corlu', 41.1382, 27.9191, 9843, 1),
                  ('XGRS', 'small_airport', 'Grass strip', 41.4, 29.5, 1700, 0),
                  ('LAKE', 'small_airport', 'Lake', 41.5, 29.5, NULL, 0),
                  ('EGLL', 'large_airport', 'London', 51.47, -0.46, 12799, 1)
                """);
        return (db, db.EnsurePilot("Test", "LTBA"));
    }

    [Fact]
    public void A_saved_flight_and_its_jobs_survive_a_restart_and_others_dont()
    {
        var (db, pilot) = NewDb();
        var jobs = new JobRepository(db);
        var log = new FlightLogRepository(db);
        jobs.EnsureBoard(new("LTBA", 40.9769, 28.8146), AircraftClasses.All[0], 1, 4, new Random(1));
        var ids = jobs.Board("LTBA").Select(j => j.Id).Take(2).ToList();
        foreach (var id in ids) Assert.True(jobs.Accept(id, pilot));
        var stray = log.Start(pilot, null, null, Plan(), "x");
        var flight = log.Start(pilot, ids[0], null, Plan(), "x");
        var state = Cruising(40).Tracker.Save(DateTime.UtcNow);
        log.Save(new FlightSave(flight, pilot, DateTime.UtcNow, Plan(), state, 1, 1, null, null, false, 1, new([ids[0]], [JobKind.Cargo], "", "", null)), DateTime.UtcNow);

        var save = log.LoadSave(pilot)!;
        Assert.Equal(flight, save.FlightId);
        Assert.Equal(1, log.CloseAbandoned(save.FlightId));
        Assert.Equal(1, jobs.FailAbandoned(save.Context.JobIds));
        Assert.Equal("in_progress", jobs.Get(ids[0])!.Status);
        Assert.Equal("failed", jobs.Get(ids[1])!.Status);

        Assert.Equal(1, jobs.FailAbandoned()); // nothing to keep
        using (var c = db.Open()) c.Execute("UPDATE jobs SET status = 'in_progress' WHERE id = @id", new { id = ids[0] });

        log.Drop(flight);
        jobs.Unaccept(ids[0]);
        Assert.Null(log.LoadSave(pilot));
        Assert.Equal("available", jobs.Get(ids[0])!.Status);
        Assert.Equal(["aborted", "aborted"], log.Recent(pilot).Select(f => f.Result));
        Assert.NotEqual(stray, flight);
    }

    [Fact]
    public void Finishing_a_flight_removes_its_save()
    {
        var (db, pilot) = NewDb();
        var log = new FlightLogRepository(db);
        var flight = log.Start(pilot, null, null, Plan(), "x");
        var t = Cruising(40).Tracker;
        log.Save(new FlightSave(flight, pilot, DateTime.UtcNow, Plan(), t.Save(DateTime.UtcNow), 1, 1, null, null, false, 1, new([], [], "", "", null)), DateTime.UtcNow);
        log.Finish(flight, pilot, t.Report, new ScoreResult(0, 0, 0, 0, []), FlightPhase.Aborted);
        using var c = db.Open();
        Assert.Equal(0, c.ExecuteScalar<long>("SELECT COUNT(*) FROM flight_saves"));
    }

    [Fact]
    public void Upgrading_an_older_database_adds_the_save_table()
    {
        var (db, pilot) = NewDb();
        using (var c = db.Open()) c.Execute("DROP TABLE flight_saves; UPDATE schema_version SET version = 14");
        db.EnsureCreated();
        Assert.Null(new FlightLogRepository(db).LoadSave(pilot));
    }

    // ---------- jobs to a chosen airport ----------

    [Fact]
    public void Requested_jobs_go_to_the_chosen_airport_and_dont_pile_up()
    {
        var (db, _) = NewDb();
        var jobs = new JobRepository(db);
        var from = new AirportRef("LTBA", 40.9769, 28.8146);
        var c172 = AircraftClasses.All[0];

        Assert.Equal((3, null), jobs.Request(from, "ltbu", c172, 1, new Random(1)));
        Assert.Equal((0, null), jobs.Request(from, "LTBU", c172, 1, new Random(1)));
        var board = jobs.Board("LTBA");
        Assert.Equal(3, board.Count);
        Assert.All(board, j =>
        {
            Assert.Equal("LTBU", j.Arr);
            Assert.InRange(j.PayloadLbs, 1, c172.MaxPayloadLbs);
        });
        jobs.EnsureBoard(from, c172, 1, 3); // a refresh keeps them
        Assert.Equal(3, jobs.Board("LTBA").Count(j => !j.IsMission));
    }

    [Theory]
    [InlineData("EGLL", 0)]  // out of range
    [InlineData("LAKE", 0)]  // water only
    [InlineData("LTBA", 0)]  // already there
    [InlineData("NOPE", 0)]  // unknown
    [InlineData("XGRS", 4)]  // grass, for an airliner
    public void Impossible_requests_say_why(string icao, int aircraft)
    {
        var (db, _) = NewDb();
        var (added, problem) = new JobRepository(db).Request(new("LTBA", 40.9769, 28.8146), icao, AircraftClasses.All[aircraft], 1);
        Assert.Equal(0, added);
        Assert.False(string.IsNullOrEmpty(problem));
    }
}
