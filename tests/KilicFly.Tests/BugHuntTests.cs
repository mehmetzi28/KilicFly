using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

/// <summary>Regressions found in the December 2026 bug hunt.</summary>
public class BugHuntTests
{
    private static FlightPlan Plan() => new(new AirportRef("LTAA", 41.0, 29.0), new AirportRef("LTBB", 41.0, 29.0), 400,
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

    private static FakeSim Airborne()
    {
        var sim = new FakeSim(new FlightTracker(Plan()));
        sim.Run(66);
        sim.Brake = false; sim.Gs = 10; sim.Run(30);
        sim.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4));
        sim.OnGround = false; sim.Gs = 80; sim.Vs = 700; sim.Run(30);
        sim.Vs = 0;
        Assert.True(sim.Tracker.Phase.IsAirborne());
        return sim;
    }

    private static AircraftType Type(string icao) => HangarRules.Catalog.Single(t => t.IcaoType == icao);

    private static Database NewDb()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES
              ('LTBA', 'large_airport', 'Ataturk', 40.9769, 28.8146, 9843, 1),
              ('LTFM', 'large_airport', 'Istanbul', 41.2622, 28.7278, 13451, 1),
              ('LTBQ', 'medium_airport', 'Topel', 40.7350, 30.0833, 9800, 1),
              ('XGRS', 'small_airport', 'Grass strip', 41.4, 29.5, 1700, 0)
            """);
        return db;
    }

    // ---------- tracker ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancelling_or_crashing_charges_only_the_fuel_burned(bool crash)
    {
        var sim = Airborne();
        var burned = sim.Tracker.Report.FuelAtBlockOffLbs - sim.Fuel;
        if (crash) sim.Tracker.OnCrash(sim.T); else sim.Tracker.Abort(sim.T, "Cancelled");
        Assert.Equal(burned, sim.Tracker.Report.FuelUsedLbs, 3); // not the whole tank
    }

    [Fact]
    public void Cancelling_at_the_gate_burns_nothing()
    {
        var sim = new FakeSim(new FlightTracker(Plan()));
        sim.Run(30);
        sim.Tracker.Abort(sim.T, "Cancelled");
        Assert.Equal(0, sim.Tracker.Report.FuelUsedLbs);
    }

    [Fact]
    public void Crash_before_the_flight_begins_is_ignored()
    {
        var sim = new FakeSim(new FlightTracker(Plan())) { Lat = 45 }; // still somewhere else
        sim.Run(5);
        sim.Tracker.OnCrash(sim.T);
        Assert.Equal(FlightPhase.Preflight, sim.Tracker.Phase);
        Assert.False(sim.Tracker.Report.Crashed);
    }

    [Fact]
    public void Aircraft_changed_before_leaving_the_gate_is_the_one_logged()
    {
        var tracker = new FlightTracker(Plan());
        var sim = new FakeSim(tracker);
        tracker.Update(sim.Sample() with { AircraftTitle = "Menu default" });
        sim.FlyPattern(-150);
        Assert.Equal("Test Cessna", tracker.Report.AircraftTitle);
    }

    [Fact]
    public void Leaving_the_departure_during_boarding_starts_it_over()
    {
        var sim = new FakeSim(new FlightTracker(Plan()));
        sim.Run(50);
        sim.Lat = 45; sim.Run(1);
        sim.Lat = 41; sim.Run(20);
        Assert.Equal(FlightPhase.Boarding, sim.Tracker.Phase);
        Assert.True(sim.Tracker.BoardingRemaining > TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Slamming_down_after_a_bounce_counts_as_the_landing_rate()
    {
        var sim = new FakeSim(new FlightTracker(Plan()));
        sim.FlyPattern(-100, afterTouchdown: s =>
        {
            s.OnGround = false; s.AltAgl = 0.1; s.Vs = 600; s.Run(2);
            s.Vs = -900; s.TouchdownFps = 15; s.Run(10, until: x => x.OnGround);
        });
        var r = sim.Tracker.Report;
        Assert.Equal(1, r.Bounces);
        Assert.Equal(-900, r.LandingVsFpm);
        Assert.Equal(-900, r.SimTouchdownFpm);
    }

    [Fact]
    public void Time_paused_with_a_warning_on_is_not_scored()
    {
        var sim = Airborne();
        sim.Overspeed = true;
        sim.Run(2);
        sim.T = sim.T.AddMinutes(10); // paused: no samples arrive
        sim.Run(2);
        Assert.InRange(sim.Tracker.Report.OverspeedSeconds, 3, 6);
    }

    [Fact]
    public void Teleported_miles_and_deliveries_do_not_count()
    {
        var sim = Airborne();
        var before = sim.Tracker.Report.DistanceFlownNm;
        sim.Lat += 5; sim.Run(1); // 300 nm
        var r = sim.Tracker.Report;
        Assert.True(r.SlewOrTeleport);
        Assert.True(r.DistanceFlownNm < before + 1, $"{r.DistanceFlownNm:F0} nm");
        Assert.False(r.Delivered(FlightPhase.Completed));
        Assert.True(new FlightReport().Delivered(FlightPhase.Completed));
        Assert.False(new FlightReport { Diverted = true }.Delivered(FlightPhase.Completed));
        Assert.False(new FlightReport().Delivered(FlightPhase.Aborted));
    }

    // ---------- data ----------

    [Fact]
    public void Void_flight_earns_no_passport_stamp_or_achievement()
    {
        var db = NewDb();
        var pilot = db.EnsurePilot("Test", "LTBA");
        var log = new FlightLogRepository(db);
        var id = log.Start(pilot, null, null, new FlightPlan(db.FindAirport("LTBA")!, db.FindAirport("LTBQ")!, 0, default, default), "");
        log.Finish(id, pilot, new FlightReport { DepartureIcao = "LTBA", ActualArrivalIcao = "LTBQ", SlewOrTeleport = true, DistanceFlownNm = 900 },
            new ScoreResult(0, 0, 0, 0, []), FlightPhase.Completed);
        Assert.Equal("failed", log.Recent(pilot).Single().Result);
        Assert.Equal(0, new CareerRepository(db).Stats(pilot).Flights);
    }

    [Fact]
    public void Aircraft_you_are_flying_cannot_be_given_to_an_ai_pilot()
    {
        var db = NewDb();
        var pilot = db.EnsurePilot("Test", "LTBA", 1_000_000);
        using (var c = db.Open()) c.Execute("UPDATE pilots SET xp = 600");
        var company = new CompanyRepository(db);
        var hangar = new HangarRepository(db);
        var log = new FlightLogRepository(db);
        Assert.Null(company.Found(pilot, "Kilic Air"));
        Assert.Null(hangar.Buy(pilot, Type("C172").Id));
        var plane = hangar.Active(pilot)!.AircraftId;
        Assert.Null(company.Hire(pilot, new AiPilotProfile("Ai", 80, "SEP", 1_500), DateTime.UtcNow));
        var ai = company.Pilots(pilot).Single().Id;

        log.Start(pilot, null, plane, new FlightPlan(db.FindAirport("LTBA")!, db.FindAirport("LTBQ")!, 0, default, default), "");
        Assert.Contains("flying", company.Assign(pilot, ai, plane));
        log.CloseAbandoned();
        Assert.Null(company.Assign(pilot, ai, plane));
    }

    [Fact]
    public void Removing_money_by_cheat_is_not_a_cost()
    {
        var db = NewDb();
        var pilot = db.EnsurePilot("Test", "LTBA");
        new CheatRepository(db).AddCash(pilot, -5_000);
        Assert.Equal(0, new FinanceRepository(db).Weeks(pilot, DateTime.UtcNow)[0].Costs);
    }

    [Fact]
    public void Board_drops_runways_the_new_aircraft_cannot_use()
    {
        var db = NewDb();
        db.EnsurePilot("Test", "LTBA");
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO jobs(kind, dep_icao, arr_icao, distance_nm, payload_lbs, required_license, reward, xp_reward, expires_utc) VALUES
                  ('bush', 'LTBA', 'XGRS', 40, 300, 'SEP', 9999, 10, '2999-01-01 00:00:00')
                """);
        var jobs = new JobRepository(db);
        var origin = db.FindAirport("LTBA")!;
        jobs.EnsureBoard(origin, Type("C172").AsClass(), 1, rng: new Random(1));
        Assert.Contains(jobs.Board("LTBA"), j => j.Arr == "XGRS" && j.Reward == 9999);   // fine for a C172
        jobs.EnsureBoard(origin, Type("SR22").AsClass(), 1, rng: new Random(1));
        Assert.DoesNotContain(jobs.Board("LTBA"), j => j.Arr == "XGRS");                  // grass, too short for an SR22
    }

    [Fact]
    public void Ai_pilots_do_not_take_jobs_to_runways_their_aircraft_cannot_use()
    {
        var db = NewDb();
        var pilot = db.EnsurePilot("Test", "LTBA", 1_000_000);
        using (var c = db.Open())
            c.Execute(
                """
                UPDATE pilots SET xp = 600;
                INSERT INTO jobs(kind, dep_icao, arr_icao, distance_nm, payload_lbs, required_license, reward, xp_reward, expires_utc) VALUES
                  ('bush', 'LTBA', 'XGRS', 40, 300, 'SEP', 999999, 10, '2999-01-01 00:00:00')
                """);
        var company = new CompanyRepository(db);
        var hangar = new HangarRepository(db);
        company.Found(pilot, "Kilic Air");
        Assert.Null(hangar.Buy(pilot, Type("SR22").Id));
        company.Hire(pilot, new AiPilotProfile("Ai", 80, "SEP", 1_500), DateTime.UtcNow);
        var ai = company.Pilots(pilot).Single().Id;
        Assert.Null(company.Assign(pilot, ai, hangar.Active(pilot)!.AircraftId));
        company.SetOnDuty(pilot, ai, true);
        new CompanyOperations(db).Tick(pilot, DateTime.UtcNow, new Random(1));
        Assert.NotEqual("XGRS", company.Flying(pilot).Single().Arr);
    }

    private const string AirportHeader = "id,ident,type,name,latitude_deg,longitude_deg,elevation_ft,iso_country,municipality,iata_code\n";
    private const string RunwayHeader = "id,airport_ident,length_ft,width_ft,surface,lighted,closed,le_ident,le_latitude_deg,le_longitude_deg,le_heading_degT,he_ident,he_latitude_deg,he_longitude_deg,he_heading_degT\n";

    private static void Import(Database db)
    {
        var dir = Path.GetDirectoryName(db.Path)!;
        var (a, r) = (Path.Combine(dir, "a.csv"), Path.Combine(dir, "r.csv"));
        File.WriteAllText(a, AirportHeader + "1,LTBA,large_airport,Ataturk,40.9,28.8,163,TR,,\n2,LAKE,small_airport,Lake,41,29,0,TR,,\n3,BOTH,small_airport,Both,41,29.2,0,TR,,\n");
        File.WriteAllText(r, RunwayHeader + "1,LTBA,9843,148,CON,1,0,17L,,,,35R,,,\n2,LAKE,8000,200,WATER,0,0,N,,,,S,,,\n" +
                             "3,BOTH,9000,200,Water,0,0,N,,,,S,,,\n4,BOTH,1800,60,GRS,0,0,09,,,,27,,,\n");
        new AirportImporter(db).Import(a, r);
    }

    private static long? Longest(Database db, string icao)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long?>("SELECT longest_rwy_ft FROM airports WHERE ident = @icao", new { icao });
    }

    [Fact]
    public void Water_runways_are_not_landing_places_for_jobs()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        Import(db);
        Assert.Null(Longest(db, "LAKE"));
        Assert.Equal(1_800, Longest(db, "BOTH"));
        Assert.Equal(9_843, Longest(db, "LTBA"));

        // A database imported by an older version is corrected by the upgrade.
        using (var c = db.Open()) c.Execute("UPDATE airports SET longest_rwy_ft = 8000 WHERE ident = 'LAKE'; UPDATE schema_version SET version = 13");
        db.EnsureCreated();
        Assert.Null(Longest(db, "LAKE"));
    }

    [Fact]
    public void Airports_can_be_imported_again_once_a_career_exists()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        Import(db);
        db.EnsurePilot("Test", "LTBA");
        Import(db);
        Assert.Equal(3, db.AirportCount());
    }

    [Fact]
    public void Us_navaids_have_no_guessed_region()
    {
        // US region codes are K1 to K7, which "KJFK" doesn't tell: no region makes it a plain coordinate waypoint.
        var db = NewDb();
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO navaids(ident, name, type, lat, lon, associated_airport) VALUES
                  ('JFK', 'Kennedy', 'VOR-DME', 40.6, -73.7, 'KJFK'), ('IST', 'Istanbul', 'VOR-DME', 41, 28.8, 'LTBA')
                """);
        Assert.Null(db.NavaidsBetween(40, -74, 41, -73).Single().Region);
        Assert.Equal("LT", db.NavaidsBetween(41, 28, 41, 29).Single().Region);
    }
}
