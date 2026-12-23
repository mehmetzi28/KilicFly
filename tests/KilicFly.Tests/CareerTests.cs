using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class SimBriefTests
{
    private const string Sample = """
    {
      "fetch": {"userid": "123", "static_id": {}, "status": "Success"},
      "params": {"units": "kgs", "time_generated": "1797768000"},
      "general": {"icao_airline": "THY", "flight_number": "2140", "initial_altitude": "35000", "route": "TUDBU UL333 ERSEN", "route_distance": "201"},
      "origin": {"icao_code": "LTFM", "iata_code": "IST"},
      "destination": {"icao_code": "LTAC"},
      "alternate": {"icao_code": "LTAI"},
      "aircraft": {"icaocode": "A20N", "name": "A320-251N"},
      "fuel": {"plan_ramp": "5200"},
      "weights": {"payload": "14000", "pax_count": "150", "cargo": "1500"},
      "fms_downloads": {"directory": "https://www.simbrief.com/ofp/flightplans/",
                        "pdf": {"name": "PDF", "link": "x.pdf"},
                        "mfs": {"name": "Microsoft Flight Simulator", "link": "LTFMLTAC_MFS_20Dec26.pln"}}
    }
    """;

    [Fact]
    public void Parses_plan_and_converts_kilograms()
    {
        var p = SimBrief.Parse(Sample);
        Assert.Equal("LTFM", p.Origin);
        Assert.Equal("LTAC", p.Destination);
        Assert.Equal("A20N", p.AircraftIcao);
        Assert.Equal(35000, p.CruiseFt);
        Assert.Equal(150, p.Pax);
        Assert.Equal(5200 * SimBrief.KgToLbs, p.RampFuelLbs, 1);
        Assert.Equal(14000 * SimBrief.KgToLbs, p.PayloadLbs, 1);
        Assert.Equal("https://www.simbrief.com/ofp/flightplans/LTFMLTAC_MFS_20Dec26.pln", p.PlnUrl);
        Assert.Equal("THY2140", p.FlightNumber);
        Assert.True(p.Matches("ltfm ", "LTAC"));
        Assert.Contains("FL350", p.Summary);
    }

    [Fact]
    public void Reports_simbrief_errors()
    {
        var ex = Assert.Throws<FormatException>(() => SimBrief.Parse("""{"fetch":{"status":"Error: Unknown UserID"}}"""));
        Assert.Contains("Unknown UserID", ex.Message);
    }

    [Fact]
    public void Builds_links()
    {
        Assert.Contains("userid=123", SimBrief.LatestPlanUrl("123"));
        Assert.Contains("username=mehmet", SimBrief.LatestPlanUrl(" mehmet "));
        var d = SimBrief.DispatchUrl("LTBA", "LTAC", "C172", 0, 450);
        Assert.Contains("orig=LTBA", d);
        Assert.Contains("type=C172", d);
        Assert.Contains("cargo=0.45", d);
        Assert.DoesNotContain("airline=", d);
        Assert.Contains("airline=THY&fltnum=1&callsign=THY1", SimBrief.DispatchUrl("LTFM", "KJFK", "B77W", 0, 0, "THY", "1", "THY1"));
    }

    [Fact]
    public void Only_a_plan_made_after_opening_SimBrief_is_imported_by_itself()
    {
        var plan = SimBrief.Parse(Sample);
        var made = plan.GeneratedUtc!.Value;
        Assert.True(SimBrief.IsNewPlan(plan, "LTFM", "LTAC", null));
        Assert.True(SimBrief.IsNewPlan(plan, "ltfm", "LTAC", made.AddMinutes(-5)));
        Assert.False(SimBrief.IsNewPlan(plan, "LTFM", "LTAC", made)); // the old plan for the same route
        Assert.False(SimBrief.IsNewPlan(plan, "LTFM", "LTAI", null));
    }
}

public class CareerTests
{
    [Fact]
    public void Daily_goals_are_stable_for_a_day_and_differ_between_days()
    {
        var a = DailyGoals.For(1, new DateOnly(2026, 12, 20), 2);
        Assert.Equal(3, a.Count);
        Assert.Equal(a.Select(g => g.Text), DailyGoals.For(1, new DateOnly(2026, 12, 20), 2).Select(g => g.Text));
        Assert.Equal(3, a.Select(g => g.Type).Distinct().Count());
        var week = Enumerable.Range(0, 7).Select(i => string.Join("|", DailyGoals.For(1, new DateOnly(2026, 12, 20).AddDays(i), 2).Select(g => g.Text)));
        Assert.True(week.Distinct().Count() > 3);
    }

    [Fact]
    public void Goal_contributions()
    {
        var soft = new DailyGoal(0, GoalType.Soft, 150, null, 1000, 50);
        var flight = new GoalFlight(true, true, JobKind.Cargo, 210, 75, -120, 88, false);
        Assert.Equal(150, soft.Contribution(flight));
        Assert.Equal(0, soft.Contribution(flight with { LandingVsFpm = -180 }));
        Assert.Equal(0, soft.Contribution(flight with { Completed = false }));
        Assert.Equal(1, new DailyGoal(0, GoalType.Kind, 1, JobKind.Cargo, 0, 0).Contribution(flight));
        Assert.Equal(0, new DailyGoal(0, GoalType.Kind, 1, JobKind.Bush, 0, 0).Contribution(flight));
        Assert.Equal(210, new DailyGoal(0, GoalType.Distance, 300, null, 0, 0).Contribution(flight));
    }

    [Fact]
    public void Achievement_codes_are_unique()
    {
        Assert.Equal(Achievements.All.Count, Achievements.All.Select(a => a.Code).Distinct().Count());
    }

    [Fact]
    public void Stats_achievements_goals_and_passport_from_the_logbook()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO airports(ident, type, name, lat, lon, iso_country, longest_rwy_ft, has_paved_rwy) VALUES
                  ('LTBA', 'large_airport', 'Ataturk', 40.97, 28.81, 'TR', 9843, 1),
                  ('LTAC', 'large_airport', 'Esenboga', 40.12, 32.99, 'TR', 12303, 1),
                  ('LGAV', 'large_airport', 'Athens', 37.93, 23.94, 'GR', 13000, 1)
                """);
        var pilot = db.EnsurePilot("Test", "LTBA");
        var career = new CareerRepository(db);
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO flight_logs(pilot_id, dep_icao, arr_icao_planned, arr_icao_actual, block_off_utc, block_on_utc,
                                        block_minutes, distance_nm, landing_vs_fpm, score, result) VALUES
                  (@pilot, 'LTBA', 'LTAC', 'LTAC', '2026-12-19T09:00:00Z', '2026-12-19T10:30:00Z', 90, 197, -80, 96, 'completed'),
                  (@pilot, 'LTAC', 'LGAV', 'LGAV', '2026-12-19T12:00:00Z', '2026-12-19T14:00:00Z', 120, 420, -250, 70, 'completed'),
                  (@pilot, 'LGAV', 'LTBA', NULL, '2026-12-19T15:00:00Z', NULL, 10, 3, 0, NULL, 'aborted')
                """, new { pilot });

        var s = career.Stats(pilot);
        Assert.Equal(2, s.Flights);
        Assert.Equal(3, s.Airports);
        Assert.Equal(2, s.Countries);
        Assert.Equal(1, s.ButterLandings);
        Assert.Equal(1, s.GreatScores);
        Assert.Equal(3.5, s.Hours, 3);

        var cashBefore = db.GetPilot(pilot)!.Cash;
        var fresh = career.CheckAchievements(pilot).Select(a => a.Code).ToList();
        Assert.Contains("first_flight", fresh);
        Assert.Contains("butter_1", fresh);
        Assert.Contains("score_1", fresh);
        Assert.DoesNotContain("first_job", fresh);
        Assert.True(db.GetPilot(pilot)!.Cash > cashBefore);
        Assert.Empty(career.CheckAchievements(pilot)); // only once

        Assert.False(career.IsNewAirport(pilot, "LGAV", excludingFlightId: 999));
        Assert.True(career.IsNewAirport(pilot, "EGLL", excludingFlightId: 999));
        Assert.Equal("LGAV", career.Passport(pilot)[0].Icao);

        // Goals: make one flight that satisfies every goal type, then check the all-three bonus.
        var day = new DateOnly(2026, 12, 20);
        var goals = career.Goals(pilot, day);
        Assert.Equal(3, goals.Count);
        var kind = goals.Select(g => g.ToGoal().Kind).FirstOrDefault(k => k is not null) ?? JobKind.Cargo;
        var perfect = new GoalFlight(true, true, kind, 600, 130, -50, 99, true);
        var messages = career.RecordFlight(pilot, day, perfect);
        var jobs = goals.FirstOrDefault(g => g.Type == "Jobs");
        if (jobs is null || jobs.Target == 1)
        {
            Assert.Contains(messages, m => m.StartsWith("All three"));
            Assert.All(career.Goals(pilot, day), g => Assert.True(g.Done));
        }
        Assert.NotEmpty(messages);
        Assert.Empty(career.RecordFlight(pilot, day, perfect with { JobDelivered = false, NewAirport = false, Score = 0, LandingVsFpm = -900, DistanceNm = 0, AirMinutes = 0 }));
    }
}
