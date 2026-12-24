using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class HangarTests
{
    private static readonly AircraftType C172 = HangarRules.Catalog.Single(t => t.IcaoType == "C172");
    private static readonly AircraftType C208 = HangarRules.Catalog.Single(t => t.IcaoType == "C208");

    private static FlightReport Report(double airMin, double blockMin, double fuelUsed, double? vs = -150)
    {
        var off = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var taxi = (blockMin - airMin) / 2;
        return new FlightReport
        {
            DepartureIcao = "LTBA", PlannedArrivalIcao = "LTFM", ActualArrivalIcao = "LTFM",
            BlockOffUtc = off, TakeoffUtc = off.AddMinutes(taxi), LandingUtc = off.AddMinutes(taxi + airMin),
            BlockOnUtc = off.AddMinutes(blockMin), FuelAtBlockOffLbs = 300, FuelAtBlockOnLbs = 300 - fuelUsed,
            LandingVsFpm = vs,
        };
    }

    private static (Database Db, long Pilot) NewDb()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES
                  ('LTBA', 'large_airport', 'Ataturk', 40.9769, 28.8146, 9843, 1),
                  ('LTFM', 'large_airport', 'Istanbul', 41.2622, 28.7278, 13451, 1)
                """);
        return (db, db.EnsurePilot("Test", "LTBA"));
    }

    [Fact]
    public void Rental_pays_fuel_and_hours_and_owner_pays_for_hard_landings()
    {
        var charges = HangarRules.FlightCharges(Report(airMin: 50, blockMin: 66, fuelUsed: 45), FlightPhase.Completed, C172, rented: true);
        Assert.Equal(90, charges.Single(c => c.Kind == "fuel").Amount);       // 45 lb avgas x 2
        Assert.Equal(990, charges.Single(c => c.Kind == "rent").Amount);      // 1.1 h x 900
        Assert.DoesNotContain(charges, c => c.Kind == "damage");

        var hard = HangarRules.FlightCharges(Report(50, 66, 45, vs: -700), FlightPhase.Completed, C172, rented: true);
        Assert.Equal(HangarRules.RepairCost(C172, 96), hard.Single(c => c.Kind == "damage").Amount); // 4 % wear

        // Owned: only fuel is charged now; the wear shows up as condition, paid at repair time.
        var owned = HangarRules.FlightCharges(Report(50, 66, 45, vs: -700), FlightPhase.Completed, C172, rented: false);
        Assert.Equal(["fuel"], owned.Select(c => c.Kind));
        Assert.Equal(50 / 60.0 * 0.5 + 4, HangarRules.ConditionLoss(Report(50, 66, 45, vs: -700), FlightPhase.Completed), 2);
    }

    [Fact]
    public void Short_rental_bills_half_an_hour_and_unburned_fuel_is_estimated()
    {
        var r = Report(airMin: 12, blockMin: 18, fuelUsed: 0);
        Assert.True(r.FuelNotTracked);
        var charges = HangarRules.FlightCharges(r, FlightPhase.Completed, C208, rented: true);
        Assert.Equal(2250, charges.Single(c => c.Kind == "rent").Amount);                     // min 0.5 h x 4,500
        Assert.Equal(Math.Round(380 * 0.2 * 1.1 * 1.5 / 10) * 10, charges.Single(c => c.Kind == "fuel").Amount); // Jet A estimate
        Assert.Contains("estimated", charges.Single(c => c.Kind == "fuel").Note);
    }

    [Fact]
    public void Crash_writes_off_rental_and_owned_aircraft()
    {
        var r = Report(30, 40, 20);
        Assert.Contains(HangarRules.FlightCharges(r, FlightPhase.Crashed, C172, true), c => c.Kind == "damage" && c.Amount == 36_000);
        Assert.Equal(100, HangarRules.ConditionLoss(r, FlightPhase.Crashed));
    }

    [Fact]
    public void Prices_jobs_and_titles()
    {
        Assert.Equal(0, HangarRules.RepairCost(C172, 100));
        Assert.Equal(45_000, HangarRules.RepairCost(C172, 0));
        Assert.Equal(126_000, HangarRules.SaleValue(C172, 100));
        Assert.True(HangarRules.SaleValue(C172, 50) < HangarRules.SaleValue(C172, 90));

        Assert.Null(HangarRules.JobProblem(C172, 600, 0, 200, "SEP"));
        Assert.NotNull(HangarRules.JobProblem(C172, 900, 0, 200, "SEP"));
        Assert.NotNull(HangarRules.JobProblem(C172, 570, 3 + 1, 200, "SEP"));
        Assert.NotNull(HangarRules.JobProblem(C172, 100, 0, 600, "SEP"));
        Assert.NotNull(HangarRules.JobProblem(C172, 100, 0, 100, "TP"));

        Assert.True(C172.MatchesTitle("C172SP G1000 Passengers"));   // Mehmet's MSFS 2024 title
        Assert.True(C172.MatchesTitle("Cessna Skyhawk G1000 Asobo"));  // a Skyhawk without its number
        Assert.False(C172.MatchesTitle("Beechcraft Baron G58"));
        Assert.True(C208.MatchesTitle("Cessna Grand Caravan EX"));
    }

    [Fact]
    public void Catalog_titles_do_not_overlap_and_every_class_profits_after_rent_and_fuel()
    {
        foreach (var a in HangarRules.Catalog)
            foreach (var b in HangarRules.Catalog.Where(b => b != a))
                Assert.False(a.MatchesTitle(b.Name), $"{a.Name} would also match {b.Name}");

        // A full cargo job at 60 % of range, flown at cruise plus 20 min of taxi and climb, must clear its rental.
        foreach (var t in HangarRules.Catalog)
        {
            var nm = t.RangeNm * 0.6;
            var hours = nm / t.CruiseKts + 1 / 3.0;
            var pay = (300 + nm * 45) * JobGenerator.CapacityMultiplier(t.AsClass());
            var cost = hours * (t.RentPerHour + t.BurnLbsHr * HangarRules.FuelPricePerLb(t));
            Assert.True(pay > cost * 1.5, $"{t.Name}: pays {pay:N0}, costs {cost:N0}");
        }
    }

    [Fact]
    public void New_database_has_catalog_and_reachable_license_ranks()
    {
        var (db, pilot) = NewDb();
        var hangar = new HangarRepository(db);
        Assert.Equal(HangarRules.Catalog.Count, hangar.Catalog().Count);
        Assert.Empty(hangar.Fleet(pilot));
        Assert.Null(hangar.Active(pilot));
        var licenses = hangar.Licenses(pilot);
        Assert.True(licenses.Single(l => l.Code == "SEP").Held);
        Assert.All(licenses, l => Assert.InRange(l.MinRank, 1, Ranks.All.Count));
    }

    [Fact]
    public void Rent_buy_fly_repair_sell_round_trip()
    {
        var (db, pilot) = NewDb();
        var hangar = new HangarRepository(db);
        var logbook = new FlightLogRepository(db);

        Assert.NotNull(hangar.Buy(pilot, C172.Id));                 // 25,000 is not enough
        Assert.NotNull(hangar.Rent(pilot, 4));                      // Baron needs MEP

        Assert.Null(hangar.Rent(pilot, C172.Id));
        Assert.Null(hangar.Rent(pilot, 1));                         // swap to a C152: the C172 goes back
        var rental = Assert.Single(hangar.Fleet(pilot));
        Assert.True(rental.IsActive && rental.IsRented);
        Assert.Equal("Cessna 152", rental.Name);
        Assert.Equal("LTBA", rental.LocationIcao);

        using (var c = db.Open()) c.Execute("UPDATE pilots SET cash = 300000 WHERE id = @pilot", new { pilot });
        Assert.Null(hangar.Buy(pilot, C172.Id));
        var mine = hangar.Active(pilot)!;
        Assert.False(mine.IsRented);
        Assert.Equal(2, hangar.Fleet(pilot).Count);
        Assert.Equal(120_000, db.GetPilot(pilot)!.Cash);

        // Fly it to LTFM with a hard landing.
        var r = Report(50, 66, 45, vs: -700);
        var plan = new FlightPlan(new AirportRef("LTBA", 40.9769, 28.8146), new AirportRef("LTFM", 41.2622, 28.7278), 0,
            TimeSpan.Zero, TimeSpan.Zero);
        var flight = logbook.Start(pilot, null, mine.AircraftId, plan, "test");
        var charges = HangarRules.FlightCharges(r, FlightPhase.Completed, mine.ToType(), rented: false);
        var loss = HangarRules.ConditionLoss(r, FlightPhase.Completed);
        logbook.Finish(flight, pilot, r, new ScoreResult(80, 4000, 100, 0, []), FlightPhase.Completed, mine.AircraftId, loss, charges);

        logbook.AddTrackPoint(flight, new Telemetry(DateTime.UtcNow, "C172", 41.0, 28.8, 3000, 2800, 90, 110, 110, 0, false,
            200, 2400, 1600, false, true, true, 1, false, false, 1, 0));
        Assert.Equal(41.0, Assert.Single(logbook.Track(flight)).Lat);

        mine = hangar.Active(pilot)!;
        Assert.Equal("LTFM", mine.LocationIcao);
        Assert.Equal(100 - loss, mine.ConditionPct, 2);
        Assert.Equal(50 / 60.0, mine.AirframeHours, 3);
        Assert.Equal(120_000 + 4000 - 90, db.GetPilot(pilot)!.Cash);

        var repair = mine.RepairCost;
        Assert.True(repair > 0);
        Assert.Null(hangar.Repair(pilot, mine.AircraftId));
        Assert.Equal(100, hangar.Active(pilot)!.ConditionPct);
        Assert.Equal(120_000 + 4000 - 90 - repair, db.GetPilot(pilot)!.Cash);

        Assert.Null(hangar.Release(pilot, mine.AircraftId));        // sell
        Assert.Equal(120_000 + 4000 - 90 - repair + 126_000, db.GetPilot(pilot)!.Cash);
        Assert.Null(hangar.Active(pilot));
        Assert.Single(hangar.Fleet(pilot));                         // the C152 rental is left
    }

    [Fact]
    public void Licenses_need_rank_hours_and_cash()
    {
        var (db, pilot) = NewDb();
        var hangar = new HangarRepository(db);
        Assert.Contains("rank", hangar.BuyLicense(pilot, "MEP"));
        using (var c = db.Open()) c.Execute("UPDATE pilots SET xp = 600, total_hours = 30 WHERE id = @pilot", new { pilot });
        Assert.Null(hangar.BuyLicense(pilot, "MEP"));
        Assert.Equal(10_000, db.GetPilot(pilot)!.Cash);
        Assert.Contains("MEP", db.Licenses(pilot));
        Assert.NotNull(hangar.BuyLicense(pilot, "MEP"));            // already held
        Assert.Null(hangar.Rent(pilot, 4));                         // now the Baron can be rented
    }

    [Fact]
    public void Board_is_regenerated_for_a_smaller_aircraft()
    {
        var (db, _) = NewDb();
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES
                  ('LTBU', 'medium_airport', 'Corlu', 41.1382, 27.9191, 9843, 1),
                  ('LTBQ', 'medium_airport', 'Topel', 40.7350, 30.0833, 9800, 1),
                  ('LTBX', 'small_airport', 'Samandira', 40.9931, 29.2165, 3200, 1)
                """);
        var jobs = new JobRepository(db);
        var origin = db.FindAirport("LTBA")!;
        jobs.EnsureBoard(origin, C172.AsClass(), 1, target: 10, rng: new Random(1));
        Assert.Contains(jobs.Board("LTBA"), j => j.PayloadLbs > 350);

        var c152 = HangarRules.Catalog.Single(t => t.IcaoType == "C152").AsClass();
        jobs.EnsureBoard(origin, c152, 1, target: 10, rng: new Random(2));
        Assert.NotEmpty(jobs.Board("LTBA"));
        Assert.All(jobs.Board("LTBA"), j => Assert.True(j.PayloadLbs <= 350 && j.Pax <= 1));
    }
}

public class ReputationTests
{
    [Fact]
    public void Standing_rules()
    {
        Assert.Equal(5, Reputation.Change(true, 100, false, false, false));
        Assert.Equal(2, Reputation.Change(true, 70, false, false, false));
        Assert.Equal(-1, Reputation.Change(true, 70, late: true, hardLanding: false, aborted: false));
        Assert.Equal(-8, Reputation.Change(false, 0, false, false, false));
        Assert.Equal(-5, Reputation.Change(false, 0, false, false, aborted: true));
        Assert.Equal(12, Reputation.BoardSize(Reputation.Start));
        Assert.Equal(16, Reputation.BoardSize(100));
        Assert.Equal(1.0, Reputation.PayMultiplier(Reputation.Start), 6);
        Assert.Equal(100, Reputation.Apply(98, 5));
    }

    [Fact]
    public void Standing_is_stored_per_airport()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            Dapper.SqlMapper.Execute(c, "INSERT INTO airports(ident, type, name, lat, lon) VALUES ('LTBA', 'large_airport', 'Ataturk', 40.97, 28.81)");
        var pilot = db.EnsurePilot("Test", "LTBA");
        var reps = new ReputationRepository(db);
        Assert.Equal(50, reps.Get(pilot, "LTBA"));
        Assert.Equal(55, reps.Apply(pilot, "LTBA", 5, delivered: true));
        Assert.Equal(47, reps.Apply(pilot, "LTFM", -3, delivered: false));
        var all = reps.All(pilot);
        Assert.Equal(["LTBA", "LTFM"], all.Select(r => r.Icao));
        Assert.Equal("Ataturk", all[0].Name);
        Assert.Equal(1, all[1].JobsFailed);
    }
}

public class FailureTests
{
    [Fact]
    public void Worn_aircraft_fail_more_and_singles_never_lose_an_engine()
    {
        int Count(double condition, bool multi, out bool engine)
        {
            var rng = new Random(5);
            var n = 0; engine = false;
            for (var i = 0; i < 4000; i++)
                if (Failures.Plan(rng, condition, multi, 60) is { } p)
                {
                    n++;
                    engine |= p.Kind == FailureKind.EngineFailure;
                    Assert.InRange(p.AfterAirMinutes, 5, 42);
                }
            return n;
        }
        var fresh = Count(100, false, out var singleEngine);
        var worn = Count(40, true, out var twinEngine);
        Assert.InRange(fresh, 100, 230);          // about 4 %
        Assert.InRange(worn, 750, 1050);          // about 22 %
        Assert.False(singleEngine);
        Assert.True(twinEngine);
    }

    [Fact]
    public void Handling_a_failure_pays_and_waives_the_diversion_penalty()
    {
        var plan = new FailurePlan(FailureKind.VacuumFailure, 10);
        Assert.Equal(-1000, Failures.Reward(plan, FlightPhase.Completed, diverted: false, payout: 5000)!.Amount);
        Assert.Equal(-2000, Failures.Reward(plan, FlightPhase.Completed, diverted: true, payout: 1000)!.Amount); // 0.25 -> 0.75
        Assert.Null(Failures.Reward(plan, FlightPhase.Crashed, false, 0));
        Assert.Equal("TOGGLE_ENGINE2_FAILURE", Failures.SimEvent(FailureKind.EngineFailure));
    }

    [Fact]
    public void Fuel_price_changes_by_airport_and_day_but_not_within_a_day()
    {
        var day = new DateOnly(2026, 12, 20);
        var a = MarketEvents.FuelPriceFactor("LTBA", day);
        Assert.Equal(a, MarketEvents.FuelPriceFactor("ltba", day));
        Assert.InRange(a, 0.8, 1.25);
        var factors = Enumerable.Range(0, 60).Select(d => MarketEvents.FuelPriceFactor("LTBA", day.AddDays(d))).ToList();
        Assert.True(factors.Max() - factors.Min() > 0.2);

        var c172 = HangarRules.Catalog.Single(t => t.IcaoType == "C172");
        var r = new FlightReport { BlockOffUtc = DateTime.UtcNow, BlockOnUtc = DateTime.UtcNow.AddHours(1), FuelAtBlockOffLbs = 100, FuelAtBlockOnLbs = 50 };
        Assert.Equal(120, HangarRules.FlightCharges(r, FlightPhase.Completed, c172, false, 1.2).Single().Amount); // 50 lb x 2 x 1.2
    }
}
