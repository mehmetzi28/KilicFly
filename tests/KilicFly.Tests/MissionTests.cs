using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

/// <summary>Sightseeing tours, skydiving and search and rescue: offers, flying them, pay and storage.</summary>
public class MissionTests
{
    private static readonly AirportRef Home = new("LTBA", 40.9769, 28.8146);
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly List<JobAirport> Nearby =
    [
        new("LTBX", "Samandira", 40.9931, 29.2165, "small_airport", 3_200, true, "Istanbul"),
        new("XGRS", "Grass strip", 41.4, 29.5, "small_airport", 1_900, false, "Sile"),
        new("XBSH", "Bush Strip", 41.3, 28.2, "small_airport", 2_550, false, ""),
        new("XHZF", "Hezarfen", 41.1036, 28.5486, "small_airport", 3_000, true, "Hezarfen"),
    ];

    private static AircraftType Type(string icao) => HangarRules.Catalog.Single(t => t.IcaoType == icao);
    private static JobOffer? Make(JobKind kind, string icao, int seed, int rank = 3, int elevation = 160, AirportRef? from = null) =>
        MissionGenerator.Make(kind, from ?? Home, elevation, Nearby, Type(icao).AsClass(), rank, new Random(seed), Now);

    // ---------- offers ----------

    public static TheoryData<string> PropTypes() => new(HangarRules.Catalog.Where(t => t.License is "SEP" or "MEP" or "TP").Select(t => t.IcaoType));

    [Theory]
    [MemberData(nameof(PropTypes))]
    public void Every_small_aircraft_can_fly_its_missions_and_earns_on_them(string icao)
    {
        var type = Type(icao);
        foreach (var kind in MissionGenerator.Kinds)
            for (var seed = 0; seed < 25; seed++)
            {
                var o = Make(kind, icao, seed);
                if (o is null) { Assert.True(kind == JobKind.Skydiving && type.Seats < 2 || kind == JobKind.Supply && !type.UnpavedOk, $"no {kind} for {type.Name}"); continue; }
                Assert.Equal((kind, "LTBA", "LTBA"), (o.Kind, o.Dep, o.Arr));
                Assert.Null(HangarRules.JobProblem(type, o.PayloadLbs, o.Pax, o.DistanceNm, o.License));
                Assert.Null(o.TimeLimitMin);
                var hours = o.DistanceNm / type.CruiseKts + 0.4;
                var cost = hours * (type.RentPerHour + type.BurnLbsHr * HangarRules.FuelPricePerLb(type));
                Assert.True(o.Reward > cost, $"{type.Name} {kind}: pays {o.Reward:N0}, costs {cost:N0}");

                var m = o.Mission!;
                Assert.Equal(m.Stops, Mission.FromJson(m.ToJson())!.Stops);
                switch (kind)
                {
                    case JobKind.Sightseeing:
                        Assert.InRange(m.Stops.Count, 2, 4);
                        Assert.All(m.Stops, s => Assert.InRange(Geo.DistanceNm(Home.Lat, Home.Lon, s.Lat, s.Lon), 5, 60));
                        break;
                    case JobKind.Skydiving:
                        Assert.InRange(m.DropAglFt, 4_000, 13_000);
                        Assert.InRange(Geo.DistanceNm(Home.Lat, Home.Lon, m.Stops[0].Lat, m.Stops[0].Lon), 0, 3.01);
                        break;
                    case JobKind.Supply:
                        Assert.InRange(m.Stops.Count, 1, 3);
                        Assert.All(m.Stops, s => Assert.True(s.RunwayFt >= type.MinRunwayFt && (s.Paved || type.UnpavedOk)));
                        Assert.True(MissionGenerator.StripsFit(m, type.AsClass()));
                        Assert.True(o.PayloadLbs > 0 && o.Pax == 0);
                        break;
                    default:
                        Assert.True(Geo.DistanceNm(m.AreaLat, m.AreaLon, m.Stops[0].Lat, m.Stops[0].Lon) <= m.AreaNm);
                        Assert.Empty(m.Sketch.Stops);                                   // the map doesn't tell where
                        Assert.Equal(m.AreaLat, m.PlanPoints.Single().Lat);             // nor does the flight plan
                        break;
                }
            }
    }

    [Fact]
    public void Missions_need_the_right_aircraft_rank_and_airfield()
    {
        Assert.All(MissionGenerator.Kinds, k => Assert.Null(Make(k, "A20N", 1)));
        Assert.Null(Make(JobKind.Rescue, "C172", 1, rank: 1));
        Assert.NotNull(Make(JobKind.Rescue, "C172", 1, rank: 2));
        Assert.Null(Make(JobKind.Skydiving, "C172", 1, elevation: 8_000));              // 4,000 ft above it is too high for a C172
        Assert.InRange(Make(JobKind.Skydiving, "C172", 1, elevation: 6_000)!.Mission!.DropAglFt, 4_000, 5_000);
        Assert.Null(Make(JobKind.Sightseeing, "C172", 1, from: new("XXXX", -40, -120))); // nothing to see in the open ocean
    }

    [Fact]
    public void Sights_are_real_places_and_the_coastline_knows_land()
    {
        Assert.True(Landmarks.All.Count > 250);
        Assert.All(Landmarks.All, l => Assert.True(l.Name.Length > 0 && Math.Abs(l.Lat) < 72 && Math.Abs(l.Lon) <= 180));
        Assert.Equal(Landmarks.All.Count, Landmarks.All.Select(l => l.Name).Distinct().Count());
        Assert.True(Coastlines.IsLand(39.9, 32.8));    // Ankara
        Assert.True(Coastlines.IsLand(66.5, -179.0));  // Chukotka, past the date line
        Assert.False(Coastlines.IsLand(43.0, 34.0));   // Black Sea
        Assert.False(Coastlines.IsLand(-40, -120));
    }

    [Theory]
    [InlineData("Beverley, East Riding of Yorkshire", "Beverley")]
    [InlineData("Santa Cruz/Graciosa Bay/Luova", "Santa Cruz")]
    [InlineData("\u015eile", "\u015eile")]
    [InlineData("City", "")]
    [InlineData("private airstrip agnes waters", "")]
    [InlineData("", "")]
    public void Towns_read_well(string town, string shown) => Assert.Equal(shown, MissionGenerator.TownName(town));

    // ---------- flying them ----------

    /// <summary>Flies straight lines past a mission at 1 sample a second.</summary>
    private sealed class Flyer(Mission m, FlightReport? report = null)
    {
        public FlightReport Report { get; } = report ?? new() { StopsTotal = m.Stops.Count, TakeoffUtc = Now };
        public MissionTracker Tracker => field ??= new(m, Report);
        public DateTime T = Now;
        public double Agl = 2_000, Ias = 90;

        public Telemetry At(double lat, double lon) => new(T, "C172", lat, lon, Agl + 100, Agl, 0, Ias, Ias, 0, false, 200, 2_300, 1_700,
            false, true, true, 1, false, false, 1, 0);

        /// <summary>From one side of a place to the other, passing <paramref name="offNm"/> beside it.</summary>
        public void Past(double lat, double lon, double offNm = 0, double fromNm = 4)
        {
            var side = RouteMapView.Destination(lat, lon, 90, offNm);
            for (var nm = -fromNm; nm <= fromNm; nm += Ias / 3600)
            {
                var p = RouteMapView.Destination(side.Lat, side.Lon, nm < 0 ? 180 : 0, Math.Abs(nm));
                T = T.AddSeconds(1);
                Tracker.Update(At(p.Lat, p.Lon), TimeSpan.FromSeconds(1));
            }
        }
    }

    private static Mission Tour() => new(JobKind.Sightseeing, [new(StopKind.FlyPast, "Tower", 41, 29), new(StopKind.FlyPast, "Bridge", 41.3, 29)]);

    [Fact]
    public void A_tour_takes_its_sights_in_any_order()
    {
        var f = new Flyer(Tour());
        Assert.Contains("Tower", f.Tracker.Guidance(f.At(40.9, 29)));
        f.Past(41.3, 29);
        Assert.Contains("1 of 2", f.Tracker.Guidance(f.At(41.2, 29)));
        f.Past(41, 29, offNm: 0.5);
        Assert.True(f.Tracker.Complete);
        Assert.Null(f.Tracker.Guidance(f.At(41, 29)));
        Assert.Equal([1, 0], f.Report.StopsDone.Select(s => s.Index));
        Assert.All(f.Report.StopsDone, s => Assert.Equal(1, s.Quality));
    }

    [Theory]
    [InlineData(1.75, 2_000, 0.8)]  // half way between a perfect and a far view
    [InlineData(0, 8_000, 0.75)]    // too high
    [InlineData(0, 500, 0.75)]      // too low
    [InlineData(2.6, 2_000, null)]  // too far away to count
    public void A_poor_view_counts_for_less(double offNm, double agl, double? quality)
    {
        var f = new Flyer(Tour()) { Agl = agl };
        f.Past(41, 29, offNm);
        if (quality is null) Assert.Empty(f.Report.StopsDone);
        else Assert.Equal(quality.Value, Assert.Single(f.Report.StopsDone).Quality, 0.02);
    }

    private static Mission Jump() => new(JobKind.Skydiving, [new(StopKind.Drop, "Drop zone", 41, 29)]) { DropAglFt = 6_000, DropMaxKts = 100 };

    [Fact]
    public void Skydivers_jump_only_high_and_slow_enough_and_near_the_zone()
    {
        var f = new Flyer(Jump()) { Agl = 5_900 };
        f.Past(41, 29);
        f.Agl = 6_100; f.Ias = 120;
        f.Past(41, 29);
        f.Ias = 90;
        f.Past(41, 29, offNm: 0.8); // too far to the side: they stay for another run
        Assert.Empty(f.Report.StopsDone);
        f.Past(41, 29, offNm: 0.1);
        var jump = Assert.Single(f.Report.StopsDone);
        Assert.Equal(1, jump.Quality);
        Assert.True(f.Tracker.Complete);
    }

    [Fact]
    public void Skydivers_jump_beside_the_zone_for_less_pay_and_never_while_flying_away()
    {
        var f = new Flyer(Jump()) { Agl = 6_100 };
        for (var nm = 0.2; nm < 3; nm += 0.025) // reaches the height next to the zone, going away
        {
            var p = RouteMapView.Destination(41, 29, 0, nm);
            f.Tracker.Update(f.At(p.Lat, p.Lon), TimeSpan.FromSeconds(1));
        }
        Assert.Empty(f.Report.StopsDone);
        f.Past(41, 29, offNm: 0.45);
        Assert.InRange(Assert.Single(f.Report.StopsDone).Quality, 0.6, 0.85);
    }

    private static Mission Lost() => new(JobKind.Rescue, [new(StopKind.Search, "Missing hikers", 41, 29), new(StopKind.Circle, "Missing hikers", 41, 29)])
        { AreaLat = 41.05, AreaLon = 29, AreaNm = 6, ParMinutes = 40 };

    [Fact]
    public void A_search_finds_circles_and_reports()
    {
        var f = new Flyer(Lost()) { Agl = 4_000 };
        Assert.Contains("Search area", f.Tracker.Guidance(f.At(41.5, 29)));
        Assert.Contains("weak", f.Tracker.Guidance(f.At(41.1, 29)));
        Assert.Contains("strong", f.Tracker.Guidance(f.At(41.02, 29)));
        f.Past(41, 29);
        Assert.Empty(f.Report.StopsDone); // too high to see anyone
        f.Agl = 1_500;
        f.Past(41, 29, offNm: 0.5);
        Assert.True(f.Report.StopSeconds > 30); // flying through is not enough
        Assert.Equal(1, Assert.Single(f.Report.StopsDone).Quality);
        Assert.Contains("missing hikers", f.Tracker.Guidance(f.At(41.2, 29)));

        // Saved and picked up again in the middle of circling.
        var again = new Flyer(Lost(), f.Report);
        for (var i = 0; i < 150 && !again.Tracker.Complete; i++) again.Tracker.Update(again.At(41.01, 29), TimeSpan.FromSeconds(1));
        Assert.True(again.Tracker.Complete);
        Assert.Equal(2, f.Report.StopsDone.Count);
    }

    [Fact]
    public void A_late_find_pays_less_and_casual_is_gentler()
    {
        var f = new Flyer(Lost()) { Agl = 1_500, T = Now.AddMinutes(59) };
        f.Past(41, 29);
        Assert.InRange(f.Report.StopsDone[0].Quality, 0.75, 0.82); // half way from 40 to 80 minutes
        var normal = Mission.PayShare(f.Report, ScoringRules.Normal);
        Assert.True(Mission.PayShare(f.Report, GameModes.Casual.Rules) > normal);
        Assert.InRange(normal, 0.37, 0.41); // half the job, found late
    }

    // ---------- a whole flight ----------

    private static (FakeSim Sim, List<FlightEvent> Events) Fly(Mission m)
    {
        var plan = new FlightPlan(new("LTAA", 41, 29), new("LTAA", 41, 29), 400, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), Mission: m);
        var tracker = new FlightTracker(plan);
        var events = new List<FlightEvent>();
        tracker.EventLogged += events.Add;
        var sim = new FakeSim(tracker);
        sim.FlyPattern(-150);
        return (sim, events);
    }

    [Fact]
    public void A_finished_mission_is_delivered_and_an_unfinished_one_pays_its_part()
    {
        var near = new MissionStop(StopKind.FlyPast, "Tower", 41.04, 29);
        var far = new MissionStop(StopKind.FlyPast, "Bridge", 42, 29);

        var (sim, events) = Fly(new(JobKind.Sightseeing, [near]));
        var r = sim.Tracker.Report;
        Assert.Equal(FlightPhase.Completed, sim.Tracker.Phase);
        Assert.False(r.Diverted);
        Assert.True(r.Delivered(FlightPhase.Completed));
        Assert.Contains(events, e => e.Kind == "mission");
        Assert.Equal(0.75, Assert.Single(r.StopsDone).Quality); // the pattern is flown at 700 ft

        var (half, _) = Fly(new(JobKind.Sightseeing, [near, far]));
        Assert.False(half.Tracker.Report.Delivered(FlightPhase.Completed));

        var plain = new FlightPlan(new("LTAA", 41, 29), new("LTAA", 41, 29), 400, TimeSpan.Zero, TimeSpan.Zero);
        var full = Scorer.Score(r, plain, 1000, 100);
        var part = Scorer.Score(half.Tracker.Report, plain, 1000, 100);
        Assert.Equal(full.Payout / 2.0, part.Payout, 2.0);
        Assert.Contains(part.Warnings, w => w.Contains("1 of 2"));
    }

    [Fact]
    public void Progress_survives_a_restart()
    {
        var (sim, _) = Fly(new(JobKind.Sightseeing, [new(StopKind.FlyPast, "Tower", 41.04, 29), new(StopKind.FlyPast, "Bridge", 42, 29)]));
        var plan = new FlightPlan(new("LTAA", 41, 29), new("LTAA", 41, 29), 400, TimeSpan.Zero, TimeSpan.Zero, Mission: Tour());
        var save = new FlightSave(1, 1, Now, plan, sim.Tracker.Save(Now) with { Phase = FlightPhase.Cruise }, 1, 1, null, null, false, 1, new([1], [JobKind.Sightseeing], "", "", null));
        var back = FlightSave.FromJson(save.ToJson())!;
        Assert.Equal(plan.Mission!.Stops, back.Plan.Mission!.Stops);
        Assert.Equal(sim.Tracker.Report.StopsDone, back.Tracker.Report.StopsDone);
        Assert.Equal(2, back.Tracker.Report.StopsTotal);
        Assert.Same(back.Tracker.Report, FlightTracker.Restore(back.Plan, back.Tracker).Report);
    }

    [Fact]
    public void A_plan_goes_past_the_sights_and_back()
    {
        var home = new PlanAirport("LTBA", "Ataturk", Home.Lat, Home.Lon, 163, []);
        var plan = FlightPlanner.Build(home, home, Type("C172"), [], Tour());
        Assert.Equal(["LTBA", "STOP1", "STOP2", "LTBA"], plan.Waypoints.Select(w => w.Ident));
        Assert.InRange(plan.CruiseAltFt, 2_000, 6_000);
        var route = KilicFly.Core.Connector.PlanRoute.FromPln(FlightPlanner.ToPln(plan));
        Assert.True(route.Vfr);
        Assert.Equal(["STOP1", "STOP2"], route.Legs.Select(l => l.Ident));
        Assert.Equal(41.3, route.Legs[1].Lat, 3);
        Assert.InRange(FlightPlanner.Build(home, home, Type("C172"), [], Jump()).CruiseAltFt, 6_163, 6_700);
    }

    // ---------- the board and the database ----------

    private static Database NewDb()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        AddAirports(db);
        return db;
    }

    private static void AddAirports(Database db)
    {
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO airports(ident, type, name, lat, lon, elevation_ft, longest_rwy_ft, has_paved_rwy, municipality) VALUES
              ('LTBA', 'large_airport', 'Ataturk', 40.9769, 28.8146, 163, 9843, 1, 'Istanbul'),
              ('LTFM', 'large_airport', 'Istanbul', 41.2622, 28.7278, 325, 13451, 1, 'Istanbul'),
              ('LTBU', 'medium_airport', 'Corlu', 41.1382, 27.9191, 574, 9843, 1, 'Corlu'),
              ('XBSH', 'small_airport', 'Bush Strip', 41.3, 28.2, 300, 2000, 0, ''),
              ('LTBQ', 'medium_airport', 'Topel', 40.7350, 30.0833, 182, 9800, 1, 'Izmit')
            """);
    }

    [Fact]
    public void The_board_has_one_mission_of_each_kind_and_keeps_it()
    {
        var db = NewDb();
        var jobs = new JobRepository(db);
        jobs.EnsureBoard(Home, Type("C172").AsClass(), rank: 2, target: 10, rng: new Random(1));
        var missions = jobs.Board("LTBA").Where(j => j.IsMission).ToList();
        Assert.Equal(MissionGenerator.Kinds.Order(), missions.Select(j => j.JobKind).Order());
        Assert.All(missions, j => Assert.NotNull(j.Mission));
        Assert.All(missions, j => Assert.NotNull(jobs.Get(j.Id)!.Mission));
        Assert.Equal(4, JobBoardView.Arrange(jobs.Board("LTBA"), null, JobSort.BestPay, missions: true).Count);

        jobs.EnsureBoard(Home, Type("C172").AsClass(), rank: 2, target: 10, rng: new Random(2));
        Assert.Equal(missions.Select(j => j.Id).Order(), jobs.Board("LTBA").Where(j => j.IsMission).Select(j => j.Id).Order());

        // A mission flies alone.
        var other = jobs.Board("LTBA").First(j => !j.IsMission);
        Assert.Equal(JobBundles.MissionAlone, JobBoardView.AddProblem(missions[0], [], Type("C172")));
        Assert.Equal(JobBundles.MissionAlone, JobBundles.Problem([other.ToBundleItem()], missions[0].ToBundleItem(), Type("C172")));
        Assert.Null(JobBundles.Problem([], missions[0].ToBundleItem(), Type("C172")));
    }

    [Fact]
    public void Ai_pilots_leave_missions_alone()
    {
        var db = NewDb();
        var pilot = db.EnsurePilot("Test", "LTBA");
        using (var c = db.Open()) c.Execute("UPDATE pilots SET xp = 600, cash = 400000 WHERE id = @pilot", new { pilot });
        var company = new CompanyRepository(db);
        var hangar = new HangarRepository(db);
        Assert.Null(company.Found(pilot, "Kilic Air"));
        Assert.Null(hangar.Buy(pilot, Type("C172").Id));
        new JobRepository(db).EnsureBoard(Home, Type("C172").AsClass(), 2, target: 3, rng: new Random(1));
        using (var c = db.Open()) c.Execute("UPDATE jobs SET reward = 9999999 WHERE mission IS NOT NULL");
        Assert.Null(company.Hire(pilot, new("Test Pilot", 80, "SEP", 1_500), Now));
        var ai = Assert.Single(company.Pilots(pilot));
        Assert.Null(company.Assign(pilot, ai.Id, hangar.Active(pilot)!.AircraftId));
        company.SetOnDuty(pilot, ai.Id, true);
        new CompanyOperations(db).Tick(pilot, Now, new Random(1));
        var flight = Assert.Single(company.Flying(pilot));
        Assert.NotEqual("LTBA", flight.Arr);
    }

    [Fact]
    public void An_old_database_keeps_its_jobs_and_takes_missions()
    {
        var db = NewDb();
        var pilot = db.EnsurePilot("Test", "LTBA");
        using (var c = db.Open())
        {
            // The jobs table as version 15 had it: a fixed list of kinds and no missions.
            var sql = c.ExecuteScalar<string>("SELECT sql FROM sqlite_master WHERE name = 'jobs'")!;
            c.Execute("DROP TABLE jobs");
            c.Execute(sql.Replace("kind            TEXT NOT NULL,", "kind            TEXT NOT NULL CHECK (kind IN ('cargo','charter','bush','medical')),").Replace(", mission TEXT", ""));
            c.Execute("CREATE INDEX ix_jobs_board ON jobs(dep_icao, status)");
            c.Execute(
                """
                INSERT INTO jobs(id, kind, dep_icao, arr_icao, distance_nm, payload_lbs, cargo_desc, required_license, reward, xp_reward, expires_utc, time_limit_min, status)
                  VALUES (7, 'medical', 'LTBA', 'LTBU', 41, 300, 'Blood', 'SEP', 999, 50, '2999-01-01 00:00:00', 44, 'completed');
                INSERT INTO flight_logs(id, pilot_id, job_id, dep_icao, result) VALUES (3, 1, 7, 'LTBA', 'completed');
                UPDATE jobs SET flight_id = 3;
                UPDATE schema_version SET version = 15;
                """);
            Assert.ThrowsAny<Exception>(() => c.Execute("UPDATE jobs SET kind = 'rescue'")); // the old rule is really there
        }
        db.EnsureCreated();
        db.EnsureCreated();

        using var after = db.Open();
        Assert.Empty(after.Query("PRAGMA foreign_key_check"));
        Assert.Equal(1, after.ExecuteScalar<long>("PRAGMA foreign_keys"));
        Assert.Equal(1, after.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_jobs_board'"));
        var old = after.QuerySingle<JobRow>("SELECT id AS Id, kind AS Kind, reward AS Reward, time_limit_min AS TimeLimitMin FROM jobs WHERE flight_id = 3");
        Assert.Equal((7L, "medical", 999L, 44L), (old.Id, old.Kind, old.Reward, old.TimeLimitMin!.Value));
        Assert.Equal(1, new CareerRepository(db).Stats(pilot).MedicalJobs);
        Assert.ThrowsAny<Exception>(() => after.Execute("DELETE FROM jobs WHERE id = 7")); // the logbook still points at it
        Assert.True(new JobRepository(db).EnsureBoard(Home, Type("C172").AsClass(), 2) > 0);
    }

    [Fact]
    public void Missions_count_for_their_achievements()
    {
        var db = NewDb();
        var pilot = db.EnsurePilot("Test", "LTBA");
        var jobs = new JobRepository(db);
        jobs.EnsureBoard(Home, Type("C172").AsClass(), 2, rng: new Random(1));
        var rescue = jobs.Board("LTBA").Single(j => j.JobKind == JobKind.Rescue);
        Assert.True(jobs.Accept(rescue.Id, pilot));
        using (var c = db.Open()) c.Execute("INSERT INTO flight_logs(id, pilot_id, job_id, dep_icao, result) VALUES (5, @pilot, @id, 'LTBA', 'completed')", new { pilot, id = rescue.Id });
        jobs.Finish(rescue.Id, true, 5);
        Assert.Equal(1, new CareerRepository(db).Stats(pilot).Rescues);
        Assert.Contains(new CareerRepository(db).CheckAchievements(pilot), a => a.Code == "rescue_1");
    }

    // ---------- supply runs ----------

    private static MissionStop Strip(string name, double lat, int ft = 1_800, bool paved = false) => new(StopKind.Land, name, lat, 29) { RunwayFt = ft, Paved = paved };

    /// <summary>From 41 north to a strip at each latitude in turn, standing on it for some seconds, and back home.</summary>
    private static (FakeSim Sim, List<FlightEvent> Events) Supply(Mission m, double[] legs, double wait = 65, double fpm = -200, bool engineOff = false)
    {
        var home = new AirportRef("LTAA", 41, 29);
        var tracker = new FlightTracker(new(home, home, 400, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), Mission: m));
        var events = new List<FlightEvent>();
        tracker.EventLogged += events.Add;
        var sim = new FakeSim(tracker);
        sim.Run(15);
        foreach (var lat in legs.Append(41))
        {
            sim.Brake = false; sim.Engine = true; sim.Gs = 10; sim.Run(3);
            sim.Dir = lat >= sim.Lat ? 1 : -1;
            sim.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.6));
            sim.OnGround = false; sim.Gs = 120; sim.Vs = 1_000; sim.Run(30);
            sim.Vs = 0; sim.Run(3_000, until: s => Math.Abs(lat - s.Lat) * 60 < 1);
            sim.Gs = 70; sim.Vs = -900; sim.Run(200, s => { if (s.AltAgl < 25) s.Vs = fpm; }, until: s => s.OnGround);
            sim.Vs = 0; sim.Run(10, s => s.Gs = Math.Max(0, s.Gs - 0.5));
            sim.Gs = 0; sim.Brake = true; sim.Engine = !engineOff && lat != 41;
            sim.Run(wait);
        }
        return (sim, events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_supply_run_unloads_at_each_strip_and_ends_at_home(bool engineOff)
    {
        var (sim, events) = Supply(new(JobKind.Supply, [Strip("North", 41.2), Strip("Far", 41.4)]), [41.4, 41.2], engineOff: engineOff);
        var r = sim.Tracker.Report;
        Assert.Equal(FlightPhase.Completed, sim.Tracker.Phase);
        Assert.True(r.Delivered(FlightPhase.Completed));
        Assert.False(r.Diverted);
        Assert.Equal([1, 0], r.StopsDone.Select(d => d.Index));
        Assert.All(r.StopsDone, d => Assert.Equal(1, d.Quality));
        Assert.DoesNotContain(events, e => e.Kind == "diverted");
    }

    [Fact]
    public void A_short_wait_or_a_strip_left_out_is_not_a_delivery()
    {
        var run = new Mission(JobKind.Supply, [Strip("North", 41.2), Strip("Far", 41.4)]);
        Assert.Empty(Supply(run, [41.2], wait: 30).Sim.Tracker.Report.StopsDone);
        var one = Supply(run, [41.2]).Sim.Tracker;
        Assert.Equal(FlightPhase.Completed, one.Phase);
        Assert.False(one.Report.Delivered(FlightPhase.Completed));
        Assert.Equal(0.5, Mission.PayShare(one.Report, GameModes.Normal.Rules), 3);
    }

    [Fact]
    public void A_hard_landing_on_a_strip_pays_less()
    {
        var r = Supply(new(JobKind.Supply, [Strip("North", 41.2)]), [41.2], fpm: -500).Sim.Tracker.Report;
        Assert.Equal(0.8, Assert.Single(r.StopsDone).Quality, 2);
        Assert.Contains("hard landing", r.StopsDone[0].Note);
    }

    [Fact]
    public void The_flight_screen_guides_to_the_strips_and_home()
    {
        var home = new AirportRef("LTAA", 41, 29);
        var said = new HashSet<string>();
        var m = new Mission(JobKind.Supply, [Strip("North", 41.2)]);
        var tracker = new FlightTracker(new(home, home, 400, TimeSpan.Zero, TimeSpan.Zero, Mission: m));
        tracker.PhaseChanged += _ => said.Add(tracker.WaitingFor);
        var sim = new FakeSim(tracker);
        sim.Run(5); sim.Brake = false; sim.Gs = 10; sim.Run(3); sim.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.6));
        sim.OnGround = false; sim.Gs = 120; sim.Vs = 1_000; sim.Run(30);
        Assert.StartsWith("Land at North: 1", tracker.WaitingFor);
        Assert.Contains($"runway {1_800:N0} ft, unpaved. 1 of 1 to go", tracker.WaitingFor);
        sim.Vs = 0; sim.Run(3_000, until: s => (41.2 - s.Lat) * 60 < 1);
        sim.Vs = -900; sim.Run(200, until: s => s.OnGround);
        sim.Vs = 0; sim.Gs = 0; sim.Run(20);
        Assert.StartsWith("North: stand still while they unload, 4", tracker.WaitingFor);
        sim.Run(50);
        Assert.Equal("All unloaded: take off and land back at LTAA", tracker.WaitingFor);
    }

    [Fact]
    public void Supplies_get_lighter_at_every_strip()
    {
        var m = new Mission(JobKind.Supply, [Strip("A", 41.2), Strip("B", 41.4)]);
        var load = new LoadoutRequest(400, 0, 170, 90);
        Assert.Equal(load, m.LoadAfter(load, 0));
        Assert.Equal(new(200, 0, 170, null), m.LoadAfter(load, 1)); // the fuel stays as it is
        Assert.Equal(new(0, 0, 170, null), m.LoadAfter(load, 2));
        Assert.Equal(new(0, 0, 170, null), Jump().LoadAfter(new(380, 2, 170, 90), 1));
        Assert.Equal(load, Tour().LoadAfter(load, 1));
        Assert.Contains($"Shortest runway: {1_800:N0} ft, unpaved", m.Task);
    }

    [Fact]
    public void A_run_with_strips_too_short_for_the_aircraft_makes_way()
    {
        var db = NewDb();
        var jobs = new JobRepository(db);
        jobs.EnsureBoard(Home, Type("C172").AsClass(), 2, rng: new Random(1));
        var id = jobs.Board("LTBA").Single(j => j.JobKind == JobKind.Supply).Id;
        jobs.EnsureBoard(Home, Type("C172").AsClass() with { MinRunwayFt = 2_200 }, 2, rng: new Random(1));
        Assert.DoesNotContain(jobs.Board("LTBA"), j => j.Id == id);
    }
}
