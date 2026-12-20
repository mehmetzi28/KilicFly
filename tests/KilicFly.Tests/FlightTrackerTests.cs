using KilicFly.Core;
using Xunit;

namespace KilicFly.Tests;

public class FlightTrackerTests
{
    private static FlightPlan Plan(double arrLat = 41.0, double arrLon = 29.0) => new(
        new AirportRef("LTAA", 41.0, 29.0),
        new AirportRef("LTBB", arrLat, arrLon),
        ExpectedPayloadLbs: 400,
        BoardingTime: TimeSpan.FromSeconds(60),
        UnloadingTime: TimeSpan.FromSeconds(60));

    private static (FakeSim sim, List<FlightPhase> phases, List<FlightEvent> events) Setup(FlightPlan plan)
    {
        var tracker = new FlightTracker(plan);
        var phases = new List<FlightPhase>();
        var events = new List<FlightEvent>();
        tracker.PhaseChanged += c => phases.Add(c.To);
        tracker.EventLogged += events.Add;
        return (new FakeSim(tracker), phases, events);
    }

    [Fact]
    public void Normal_flight_walks_every_phase_and_captures_touchdown_rate()
    {
        var (sim, phases, _) = Setup(Plan());
        sim.FlyPattern(landingVsFpm: -150);

        Assert.Equal(
        [
            FlightPhase.Boarding, FlightPhase.TaxiOut, FlightPhase.TakeoffRoll, FlightPhase.Climb,
            FlightPhase.Cruise, FlightPhase.Descent, FlightPhase.Rollout, FlightPhase.TaxiIn,
            FlightPhase.Unloading, FlightPhase.Completed,
        ], phases);

        var r = sim.Tracker.Report;
        Assert.Equal(-150, r.LandingVsFpm);
        Assert.False(r.Diverted);
        Assert.Equal("LTBB", r.ActualArrivalIcao);
        Assert.Equal(0, r.Bounces);
        Assert.False(r.SlewOrTeleport);
        Assert.InRange(r.PayloadAtBlockOffLbs, 395, 405);
        Assert.True(r.FuelUsedLbs > 0);
        Assert.True(r.AirMinutes > 3);

        var s = Scorer.Score(r, Plan(), reward: 1000, xpReward: 100);
        Assert.Equal(100, s.Score);
        Assert.Equal(1100, s.Payout); // 95+ score earns the 10 % bonus
    }

    [Fact]
    public void Hard_landing_is_scored_and_causes_wear()
    {
        var (sim, _, _) = Setup(Plan());
        sim.FlyPattern(landingVsFpm: -650);

        var r = sim.Tracker.Report;
        Assert.Equal(-650, r.LandingVsFpm);
        Assert.Equal(LandingRating.Hard, Scorer.Classify(-650));

        var s = Scorer.Score(r, Plan(), 1000, 100);
        Assert.Equal(75, s.Score);
        Assert.True(s.WearPct >= 3);
    }

    [Fact]
    public void Bounce_is_counted_once()
    {
        var (sim, _, events) = Setup(Plan());
        sim.FlyPattern(-300, afterTouchdown: s =>
        {
            s.Run(0.5);
            s.AutoContact = false; s.OnGround = false; s.AltAgl = 3; s.Run(1.0);
            s.AltAgl = 0; s.OnGround = true; s.AutoContact = true; s.Run(0.5);
        });

        Assert.Equal(1, sim.Tracker.Report.Bounces);
        Assert.Contains(events, e => e.Kind == "bounce");
        Assert.Equal(FlightPhase.Completed, sim.Tracker.Phase);
    }

    [Fact]
    public void Parking_away_from_destination_is_a_diversion()
    {
        var plan = Plan(arrLat: 42.0); // destination 60 nm north; we land back home
        var (sim, _, _) = Setup(plan);
        sim.FlyPattern(-150);

        var r = sim.Tracker.Report;
        Assert.True(r.Diverted);
        Assert.Null(r.ActualArrivalIcao);
        Assert.Equal(275, Scorer.Score(r, plan, 1000, 100).Payout); // 1000 x 1.10 x 0.25
    }

    [Fact]
    public void Moving_the_aircraft_before_block_off_is_not_a_teleport()
    {
        var (sim, _, _) = Setup(Plan());
        sim.Lat += 1.0; sim.Run(1);   // started the flight somewhere else
        sim.Lat -= 1.0; sim.Run(5);   // then moved to the departure gate in the sim
        Assert.False(sim.Tracker.Report.SlewOrTeleport);
        Assert.Equal(FlightPhase.Boarding, sim.Tracker.Phase);
    }

    [Fact]
    public void Time_acceleration_at_the_gate_is_not_scored()
    {
        var (sim, _, _) = Setup(Plan());
        sim.SimRate = 8; sim.Run(10);   // waiting at the gate at 8x
        Assert.Equal(1, sim.Tracker.Report.MaxSimRate);
        sim.SimRate = 1; sim.Run(61);
        sim.Brake = false; sim.Gs = 10; sim.Run(2);
        sim.SimRate = 4; sim.Run(1);    // taxiing at 4x counts
        Assert.Equal(4, sim.Tracker.Report.MaxSimRate);
    }

    [Fact]
    public void Teleport_voids_the_flight()
    {
        var (sim, _, _) = Setup(Plan());
        sim.Run(5); sim.Run(61);
        sim.Brake = false; sim.Gs = 10; sim.Run(5);
        sim.Lat += 1.0; // 60 nm in one frame
        sim.Run(1);

        Assert.True(sim.Tracker.Report.SlewOrTeleport);
        Assert.Equal(0, Scorer.Score(sim.Tracker.Report, Plan(), 1000, 100).Payout);
    }

    [Fact]
    public void Overspeed_time_is_measured_and_penalised()
    {
        var (sim, _, _) = Setup(Plan());
        sim.FlyPattern(-150, afterTouchdown: null);
        Assert.Equal(0, sim.Tracker.Report.OverspeedSeconds);

        var (sim2, _, _) = Setup(Plan());
        sim2.Run(5); sim2.Run(61);
        sim2.Brake = false; sim2.Gs = 10; sim2.Run(5);
        sim2.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4));
        sim2.OnGround = false; sim2.Gs = 80; sim2.Vs = 700; sim2.Run(10);
        sim2.Overspeed = true; sim2.Run(10);
        sim2.Overspeed = false; sim2.Run(5);

        Assert.InRange(sim2.Tracker.Report.OverspeedSeconds, 9.9, 10.1);
        var s = Scorer.Score(sim2.Tracker.Report, Plan(), 1000, 100);
        Assert.Contains(s.Lines, l => l.Reason.StartsWith("Overspeed") && l.Points == -10);
    }

    [Fact]
    public void Releasing_the_brake_after_shutdown_does_not_stall_unloading()
    {
        var (sim, phases, _) = Setup(Plan());
        sim.FlyPattern(-150, afterTouchdown: null);   // ends Completed with the brake set
        Assert.Equal(FlightPhase.Completed, sim.Tracker.Phase);

        // Same flight, but brake released 2 s into unloading (chocks in).
        var (sim2, _, _) = Setup(Plan());
        sim2.Run(5); sim2.Run(61);
        sim2.Brake = false; sim2.Gs = 10; sim2.Run(30);
        sim2.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4));
        sim2.OnGround = false; sim2.Gs = 80; sim2.Vs = 700; sim2.Run(30);
        sim2.Dir = -1; sim2.Vs = -500;
        sim2.Run(200, s => { if (s.AltAgl < 25) s.Vs = -150; }, until: s => s.OnGround);
        sim2.Run(30, s => s.Gs = Math.Max(8, s.Gs - 0.25));
        sim2.Gs = 0; sim2.Brake = true; sim2.Engine = false; sim2.Run(2);
        Assert.Equal(FlightPhase.Unloading, sim2.Tracker.Phase);
        Assert.StartsWith("Unloading:", sim2.Tracker.WaitingFor);

        sim2.Brake = false; sim2.Run(60);
        Assert.Equal(FlightPhase.Completed, sim2.Tracker.Phase);
    }

    [Fact]
    public void Sim_touchdown_rate_is_captured_at_contact_not_later()
    {
        var (sim, _, _) = Setup(Plan());
        sim.TouchdownFps = 2.5; // 150 fpm
        sim.FlyPattern(-150);
        Assert.Equal(-150, sim.Tracker.Report.SimTouchdownFpm);
        Assert.Empty(Scorer.Score(sim.Tracker.Report, Plan(), 1000, 100).Warnings);
    }

    [Fact]
    public void No_fuel_burn_is_warned_about()
    {
        var (sim, _, events) = Setup(Plan());
        sim.BurnFuel = false;
        sim.FlyPattern(-150);

        Assert.True(sim.Tracker.Report.FuelNotTracked);
        Assert.Contains(events, e => e.Kind == "warning" && e.Detail.Contains("fuel"));
        Assert.Contains(Scorer.Score(sim.Tracker.Report, Plan(), 1000, 100).Warnings, w => w.Contains("fuel"));
    }

    [Theory]
    [InlineData(29.0, true)]    // runway runs north along our track: real takeoff roll
    [InlineData(29.01, false)]  // runway 0.45 nm east: we are on a taxiway
    public void Fast_taxi_off_the_runway_is_not_a_takeoff(double runwayLon, bool expectRoll)
    {
        var plan = Plan() with { DepartureRunways = [new RunwayRef("36/18", 40.995, runwayLon, 41.05, runwayLon, 150)] };
        var (sim, _, events) = Setup(plan);
        sim.Run(5); sim.Run(61);
        sim.Brake = false; sim.Gs = 47; sim.Run(10); // 47 kt heading north (FakeSim heading is 0)
        sim.Gs = 20; sim.Run(2);

        Assert.Equal(expectRoll, events.Any(e => e.Kind == "rejected_takeoff"));
        Assert.Equal(FlightPhase.TaxiOut, sim.Tracker.Phase);
    }

    [Fact]
    public void Runway_geometry_checks_side_distance_and_heading()
    {
        var rwy = new RunwayRef("36/18", 41.0, 29.0, 41.03, 29.0, 150); // ~1.8 nm long, true north
        Assert.True(rwy.Contains(41.01, 29.0, 2));
        Assert.True(rwy.Contains(41.01, 29.0, 181));      // opposite direction is still the runway
        Assert.False(rwy.Contains(41.01, 29.0, 90));      // crossing it on a taxiway
        Assert.False(rwy.Contains(41.01, 29.002, 0));     // 550 ft to the side: parallel taxiway
        Assert.False(rwy.Contains(41.05, 29.0, 0));       // beyond the far end
    }

    [Fact]
    public void One_frame_G_spike_is_ignored_but_sustained_load_is_scored()
    {
        var (sim, _, _) = Setup(Plan());
        sim.FlyPattern(-150, afterTouchdown: null);
        Assert.InRange(sim.Tracker.Report.MinG, 0.99, 1.01);

        var (s2, _, _) = Setup(Plan());
        s2.Run(5); s2.Run(61);
        s2.Brake = false; s2.Gs = 10; s2.Run(5);
        s2.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4));
        s2.OnGround = false; s2.Gs = 80; s2.Vs = 700; s2.Run(10);

        s2.G = -1.0; s2.Run(FakeSim.Dt); s2.G = 1.0; s2.Run(2);   // one-frame glitch
        Assert.True(s2.Tracker.Report.MinG > 0.5);

        s2.G = -1.0; s2.Run(2); s2.G = 1.0; s2.Run(2);           // real 2 s push-over
        Assert.True(s2.Tracker.Report.MinG < -0.9);
    }

    [Fact]
    public void Flipping_over_on_the_ground_is_a_crash_even_without_a_sim_crash_event()
    {
        var (sim, _, events) = Setup(Plan());
        sim.FlyPattern(-150, afterTouchdown: s =>
        {
            s.Run(3);
            s.Bank = 178; s.G = -1.0; s.Gs = 0; // nosed over and lying inverted
            s.Run(3);
        });

        Assert.Equal(FlightPhase.Crashed, sim.Tracker.Phase);
        Assert.Contains(events, e => e.Kind == "crash" && e.Detail.Contains("flipped"));
        Assert.Equal(0, Scorer.Score(sim.Tracker.Report, Plan(), 1000, 100).Payout);
    }

    [Fact]
    public void Steep_bank_in_the_air_is_not_a_crash()
    {
        var (sim, _, _) = Setup(Plan());
        sim.Run(5); sim.Run(61);
        sim.Brake = false; sim.Gs = 10; sim.Run(5);
        sim.Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4));
        sim.OnGround = false; sim.Gs = 80; sim.Vs = 700; sim.Run(10);
        sim.Bank = 90; sim.Run(5);
        Assert.Equal(FlightPhase.Climb, sim.Tracker.Phase);
    }

    [Fact]
    public void Rejected_takeoff_returns_to_taxi()
    {
        var (sim, phases, events) = Setup(Plan());
        sim.Run(5); sim.Run(61);
        sim.Brake = false; sim.Gs = 10; sim.Run(5);
        sim.Gs = 45; sim.Run(1);
        sim.Gs = 20; sim.Run(1);

        Assert.Equal(FlightPhase.TaxiOut, sim.Tracker.Phase);
        Assert.Contains(FlightPhase.TakeoffRoll, phases);
        Assert.Contains(events, e => e.Kind == "rejected_takeoff");
    }

    [Fact]
    public void Leaving_before_boarding_is_penalised()
    {
        var (sim, _, _) = Setup(Plan());
        sim.Run(5); sim.Run(10);
        sim.Brake = false; sim.Gs = 10; sim.Run(2);

        Assert.Equal(FlightPhase.TaxiOut, sim.Tracker.Phase);
        Assert.True(sim.Tracker.Report.LeftBeforeBoardingComplete);
    }

    [Fact]
    public void Boarding_does_not_start_away_from_departure()
    {
        var (sim, _, _) = Setup(Plan());
        sim.Lat = 45.0;
        sim.Run(10);
        Assert.Equal(FlightPhase.Preflight, sim.Tracker.Phase);
    }

    [Fact]
    public void Crash_ends_the_flight_with_zero_pay()
    {
        var (sim, _, _) = Setup(Plan());
        sim.Run(5);
        sim.Tracker.OnCrash(sim.T);
        Assert.Equal(FlightPhase.Crashed, sim.Tracker.Phase);
        Assert.Equal(0, Scorer.Score(sim.Tracker.Report, Plan(), 1000, 100).Payout);
    }

    [Theory]
    [InlineData(0, 50)]
    [InlineData(35, 50)]
    [InlineData(312.6, 313)]
    public void Free_flight_earns_xp_only(double nm, int expectedXp)
    {
        Assert.Equal(0, Economy.FreeFlightReward);
        Assert.Equal(expectedXp, Economy.FlightXp(nm));
    }

    [Theory]
    [InlineData(-40, LandingRating.Butter)]
    [InlineData(-200, LandingRating.Smooth)]
    [InlineData(-400, LandingRating.Firm)]
    [InlineData(-500, LandingRating.Hard)]
    [InlineData(-900, LandingRating.Damaging)]
    public void Landing_rating_bands(double vs, LandingRating expected) =>
        Assert.Equal(expected, Scorer.Classify(vs));
}
