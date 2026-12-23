using KilicFly.Core;
using Xunit;

namespace KilicFly.Tests;

/// <summary>The A320neo V2 flew LTFM-LFOB on 23 December 2026 with 0 lb on board: the sim had thrown the load out at the gate.</summary>
public class LoadKeeperTests
{
    private static readonly LoadoutRequest Job = new(8_360, 44, 170, 19_372);
    private DateTime _now = new(2026, 12, 23, 12, 7, 0, DateTimeKind.Utc);

    /// <summary>One sample a second; returns what the keeper asked for, without the Fine ones.</summary>
    private List<LoadCheck> Run(LoadKeeper keeper, int seconds, double payload, FlightPhase phase = FlightPhase.Boarding, double agl = 0, bool menu = false)
    {
        var asked = new List<LoadCheck>();
        for (var i = 0; i < seconds; i++)
        {
            _now = _now.AddSeconds(1);
            var t = new Telemetry(_now, "A320neo V2", menu ? 0 : 41.27, menu ? 0 : 28.73, agl, agl, 0, 0, 0, 0, agl <= 0, 19_000, 93_697 + 19_000 + payload, 93_697,
                true, true, false, 1, false, false, 1, 0);
            if (keeper.Check(t, phase) is var c and not LoadCheck.Fine) asked.Add(c);
        }
        return asked;
    }

    [Fact]
    public void A_load_that_stays_is_left_alone()
    {
        var keeper = new LoadKeeper(Job);
        Assert.Empty(Run(keeper, 3, 0)); // still being written
        Assert.Empty(Run(keeper, 3_000, 8_530));
        Assert.Empty(Run(keeper, 3_000, 7_600)); // a little less is fine, as in the score
    }

    [Fact]
    public void A_load_thrown_out_at_the_gate_is_put_back()
    {
        var keeper = new LoadKeeper(Job);
        Run(keeper, 600, 8_530);
        Assert.Equal([LoadCheck.Reload], Run(keeper, 12, 0));
        Assert.Empty(Run(keeper, 600, 8_530));
    }

    [Fact]
    public void A_load_thrown_out_in_flight_is_put_back_but_never_near_the_ground()
    {
        var keeper = new LoadKeeper(Job);
        Assert.Empty(Run(keeper, 60, 0, FlightPhase.TakeoffRoll));
        Assert.Empty(Run(keeper, 60, 0, FlightPhase.Climb, agl: 500));
        Assert.Equal([LoadCheck.Reload], Run(keeper, 12, 0, FlightPhase.Cruise, agl: 30_000));
        Assert.Empty(Run(keeper, 60, 0, FlightPhase.Descent, agl: 400));
        Assert.Empty(Run(keeper, 60, 0, FlightPhase.Unloading)); // they are getting out
    }

    [Fact]
    public void It_stops_after_three_tries_and_says_so_once()
    {
        var keeper = new LoadKeeper(Job);
        Assert.Equal([LoadCheck.Reload, LoadCheck.Reload, LoadCheck.Reload, LoadCheck.GiveUp], Run(keeper, 3_000, 0));
        Run(keeper, 120, 8_530); // the pilot entered it on the tablet
        Assert.Equal([LoadCheck.Reload], Run(keeper, 12, 0));
    }

    [Fact]
    public void Nothing_is_loaded_in_the_sims_menu_or_without_a_load()
    {
        Assert.Empty(Run(new LoadKeeper(Job), 600, 0, menu: true));
        Assert.Empty(Run(new LoadKeeper(Job with { PayloadLbs = 0, Pax = 0 }), 600, 0));
    }

    [Fact]
    public void A_load_the_sim_threw_out_costs_no_points()
    {
        var plan = new FlightPlan(new("LTFM", 41, 28), new("LFOB", 49, 2), 8_530, TimeSpan.Zero, TimeSpan.Zero);
        int Score(bool bySim) => Scorer.Score(new FlightReport { LandingVsFpm = -150, LoadResetBySim = bySim }, plan, 1000, 100).Score;
        Assert.Equal(100, Score(true));
        Assert.Equal(85, Score(false)); // left behind by the pilot
    }
}
