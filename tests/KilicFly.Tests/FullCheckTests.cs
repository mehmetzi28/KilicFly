using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

/// <summary>Regressions found in the full check of the app on 22 December 2026. Each one failed before its fix.</summary>
public class FullCheckTests
{
    private static readonly AirportRef Dep = new("LTBA", 41.0, 29.0);
    private static readonly AirportRef Arr = new("LTFM", 42.0, 29.0);
    private static FlightPlan Plan() => new(Dep, Arr, 400, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

    private static FakeSim Cruising()
    {
        var sim = new FakeSim(new FlightTracker(Plan()));
        sim.Run(66);
        sim.Brake = false; sim.Gs = 10; sim.Run(30);
        sim.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4));
        sim.OnGround = false; sim.Gs = 120; sim.Vs = 700; sim.Run(120);
        sim.Vs = 0; sim.Run(300);
        Assert.Equal(FlightPhase.Cruise, sim.Tracker.Phase);
        return sim;
    }

    private static Database NewDb(string airports)
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using var c = db.Open();
        c.Execute($"INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES {airports}");
        return db;
    }

    // ---------- flight tracking ----------

    private static FakeSim AfterTouchAndGo()
    {
        var sim = Cruising();
        sim.Vs = -500; sim.Run(400, until: s => s.OnGround);
        Assert.Equal(FlightPhase.Rollout, sim.Tracker.Phase);
        sim.Run(3);
        sim.OnGround = false; sim.Vs = 700; sim.Run(120);
        sim.Vs = 0; sim.Run(60);
        Assert.Equal(1, sim.Tracker.Report.TouchAndGos);
        Assert.True(sim.Tracker.Phase.IsAirborne());
        return sim;
    }

    [Fact]
    public void Time_on_hold_after_a_touch_and_go_is_not_flight_time()
    {
        var sim = AfterTouchAndGo();
        var flown = (sim.T - sim.Tracker.Report.TakeoffUtc!.Value).TotalMinutes;
        sim.Tracker.Interrupt(sim.T);
        sim.Tracker.SimRestarted = true;
        sim.T = sim.T.AddHours(3);
        sim.Run(1);
        Assert.False(sim.Tracker.Interrupted);
        sim.Vs = -500; sim.Run(400, until: s => s.OnGround);
        Assert.InRange(sim.Tracker.Report.AirMinutes, flown, flown + 10);
    }

    [Fact]
    public void A_missed_landing_after_a_touch_and_go_is_not_rated_by_the_touch_and_go()
    {
        var sim = AfterTouchAndGo();
        sim.Tracker.Interrupt(sim.T); // only KilicFly was away
        sim.T = sim.T.AddMinutes(40);
        sim.Lat = Arr.Lat; sim.OnGround = true; sim.AltAgl = 0; sim.Vs = 0; sim.Gs = 0;
        sim.Run(1);
        Assert.Equal(FlightPhase.TaxiIn, sim.Tracker.Phase);
        Assert.Null(sim.Tracker.Report.LandingVsFpm);
    }

    [Fact]
    public void Leaving_to_the_main_menu_puts_the_flight_on_hold_instead_of_voiding_it()
    {
        var sim = Cruising();
        var (lat, lon, agl) = (sim.Lat, sim.Lon, sim.AltAgl);
        sim.Lat = 0.0004; sim.Lon = 0.014; sim.OnGround = true; sim.AltAgl = 0; sim.Gs = 0; // where MSFS parks the aircraft in its menus
        sim.Run(30);
        Assert.True(sim.Tracker.Interrupted);
        Assert.False(sim.Tracker.Report.SlewOrTeleport);
        Assert.Equal(FlightPhase.Cruise, sim.Tracker.Phase);

        // KilicFly closed and opened in the meantime: still the same hold, also hours later in the menu.
        var tracker = FlightTracker.Restore(Plan(), sim.Tracker.Save(sim.T));
        var back = new FakeSim(tracker) { T = sim.T.AddHours(10), Lat = 0.0004, Lon = 0.014, Gs = 0, Fuel = sim.Fuel };
        back.Run(5);
        Assert.True(tracker.Interrupted);

        back.Lat = lat; back.Lon = lon; back.AltAgl = agl; back.OnGround = false; back.Gs = 120; back.Brake = false;
        back.Run(5);
        Assert.False(tracker.Interrupted);
        Assert.False(tracker.Report.SlewOrTeleport);
    }

    [Fact]
    public void A_real_teleport_still_voids_the_flight()
    {
        var sim = Cruising();
        sim.Lat += 5;
        sim.Run(1);
        Assert.True(sim.Tracker.Report.SlewOrTeleport);
        Assert.False(sim.Tracker.Interrupted);
    }

    [Fact]
    public void A_failure_waits_for_flown_minutes_not_for_time_on_hold()
    {
        var r = new FlightReport { TakeoffUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc), LostAirMinutes = 180 };
        Assert.Equal(10, r.MinutesSinceTakeoff(new DateTime(2026, 6, 1, 15, 10, 0, DateTimeKind.Utc)), 3);
        Assert.Equal(0, new FlightReport().MinutesSinceTakeoff(DateTime.UtcNow));
    }

    // ---------- loading ----------

    [Fact]
    public void One_person_at_most_sits_in_the_copilot_seat()
    {
        List<PayloadStation> a320 =
        [
            new(1, "Pilot", 170), new(2, "Co-Pilot", 0), new(3, "First class", 0), new(4, "Economy forward", 0),
            new(5, "Economy aft", 0), new(6, "Forward baggage", 0), new(7, "Aft baggage", 0),
        ];
        var w = Loadout.Plan(a320, new LoadoutRequest(30_780, 162, 170, null), 0).Stations.ToDictionary(s => s.Index, s => s.Lbs);
        Assert.InRange(w[2], 100, JobGenerator.PassengerLbs);
        Assert.Equal(30_780, w.Where(x => x.Key != 1).Sum(x => x.Value), 0);
    }

    [Fact]
    public void Heavy_cargo_in_a_light_aircraft_does_not_all_go_in_the_baggage_area()
    {
        List<PayloadStation> c172 =
        [
            new(1, "Pilot", 170), new(2, "Co-Pilot", 0), new(3, "Rear Passenger Left", 0),
            new(4, "Rear Passenger Right", 0), new(5, "Baggage Area 1", 0), new(6, "Baggage Area 2", 0),
        ];
        var w = Loadout.Plan(c172, new LoadoutRequest(740, 0, 170, null), 0).Stations.ToDictionary(s => s.Index, s => s.Lbs);
        Assert.True(w[5] + w[6] <= 200);
        Assert.Equal(740, w.Where(x => x.Key != 1).Sum(x => x.Value), 0);
    }

    // ---------- airports, codes and the map ----------

    [Fact]
    public void Airport_codes_typed_on_a_turkish_keyboard_are_found()
    {
        var db = NewDb("('LIRF', 'large_airport', 'Fiumicino', 41.8, 12.25, 12000, 1)");
        Assert.Equal("LIRF", db.FindAirport("L\u0130RF")?.Icao);
        Assert.Equal("LIRF", db.FindAirport(" l\u0131rf ")?.Icao);
        Assert.Equal("LIRF", db.PlanAirport("l\u0130rf")?.Icao);
        Assert.Equal("LIRF", IcaoCode.Clean(" lirf"));
    }

    [Fact]
    public void Jobs_and_airports_are_found_across_the_date_line()
    {
        var db = NewDb("""
            ('NFFN', 'large_airport', 'Nadi', -17.755, 177.443, 10739, 1),
            ('NFTL', 'medium_airport', 'East of the line', -17.8, -179.0, 5000, 1),
            ('EDGE', 'small_airport', 'Edge', 0.0, 179.99, 5000, 1)
            """);
        Assert.Contains(new JobRepository(db).Candidates(new AirportRef("NFFN", -17.755, 177.443), 400), a => a.Icao == "NFTL");
        Assert.Equal("EDGE", db.NearestAirport(0.0, -179.99)?.Icao);
    }

    [Fact]
    public void Diverting_names_a_land_airport_before_a_nearer_seaplane_base()
    {
        var db = NewDb("""
            ('LAND', 'small_airport', 'Land', 41.03, 29.0, 3000, 1),
            ('SEAB', 'seaplane_base', 'Sea', 41.01, 29.0, NULL, 0)
            """);
        Assert.Equal("LAND", db.NearestAirport(41.0, 29.0)?.Icao);
    }

    [Fact]
    public void Long_routes_find_the_navaids_on_the_great_circle()
    {
        var db = NewDb("('X', 'small_airport', 'X', 0, 0, 1, 1)");
        using (var c = db.Open())
            c.Execute("""
                INSERT INTO navaids(ident, name, type, lat, lon, usage) VALUES
                  ('NOR', 'North', 'VOR-DME', 69.5, -150, 'HI'), ('PAC', 'Date line', 'VOR-DME', 55, 179.5, 'HI'), ('FAR', 'Far south', 'VOR-DME', -30, -120, 'HI')
                """);
        var found = db.NavaidsBetween(40.64, -73.78, 35.55, 139.78).Select(n => n.Ident).ToList(); // New York to Tokyo passes the Arctic
        Assert.Contains("NOR", found);
        Assert.Contains("PAC", found);
        Assert.DoesNotContain("FAR", found);
    }

    [Fact]
    public void Company_aircraft_fly_the_short_way_over_the_date_line()
    {
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var (_, lon, _) = Company.Position(new("A", 0, 170), new("B", 0, -170), t, t.AddHours(2), t.AddHours(1));
        Assert.Equal(180, Math.Abs(lon), 1);
        var (lat, _, _) = Company.Position(new("A", 50, 0), new("B", 50, 100), t, t.AddHours(2), t.AddHours(1));
        Assert.True(lat > 55); // the great circle bends north
        var end = Company.Position(new("A", 50, 0), new("B", 50, 100), t, t.AddHours(2), t.AddHours(2));
        Assert.Equal(100, end.Lon, 3);
    }

    // ---------- company ----------

    [Fact]
    public void The_first_two_days_of_salary_are_paid_once()
    {
        var db = NewDb("('LTBA', 'large_airport', 'Ataturk', 41, 29, 9843, 1)");
        var pilot = db.EnsurePilot("Test", "LTBA");
        using (var c = db.Open()) c.Execute("UPDATE pilots SET xp = 600, cash = 400000 WHERE id = @pilot", new { pilot });
        var company = new CompanyRepository(db);
        var t0 = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        Assert.Null(company.Found(pilot, "Kilic Air"));
        Assert.Null(company.Hire(pilot, new AiPilotProfile("Ai", 80, "SEP", 1_500), t0));
        Assert.Equal(0, company.PaySalaries(pilot, t0.AddDays(2)));
        Assert.Equal(1_500, company.PaySalaries(pilot, t0.AddDays(3)));
    }

    // ---------- weather ----------

    [Theory]
    [InlineData("TSGR", "thunderstorm hail")]
    [InlineData("+TSGS", "heavy thunderstorm small hail")]
    [InlineData("-SHRA", "light showers of rain")]
    [InlineData("VCTS", "nearby thunderstorm")]
    [InlineData("VA", "volcanic ash")]
    public void Weather_codes_are_read_in_pairs(string code, string text) => Assert.Equal(text, Metars.DescribeWeather(code));

    // ---------- typed numbers ----------

    [Theory]
    [InlineData("1250", 1250)]
    [InlineData("1.250", 1250)]
    [InlineData("1,250", 1250)]
    [InlineData(" 1 250 ", 1250)]
    [InlineData("12.5", 12.5)]
    [InlineData("12,5", 12.5)]
    [InlineData("0.125", 0.125)]
    [InlineData("1.234.567", 1234567)]
    public void Numbers_are_read_as_typed(string text, double value)
    {
        Assert.True(TypedNumber.TryParse(text, out var v));
        Assert.Equal(value, v);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1e5")]
    public void Text_that_is_no_number_is_refused(string text) => Assert.False(TypedNumber.TryParse(text, out _));

    [Fact]
    public void A_cost_scaled_by_the_mode_says_so()
    {
        var rent = new Charge("rent", 3_750, "Rental, 0.5 h at 7,500/h");
        var casual = GameModes.ScaleCosts([rent], GameModes.Get("Casual")).Single();
        Assert.Equal(1_875, casual.Amount);
        Assert.Equal("Rental, 0.5 h at 7,500/h (x0.5 in Casual mode)", casual.Note);
        Assert.Equal(rent, GameModes.ScaleCosts([rent], GameModes.Normal).Single());
    }
}
