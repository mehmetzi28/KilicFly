using KilicFly.Core;
using Xunit;

namespace KilicFly.Tests;

public class LoadoutTests
{
    private static List<PayloadStation> C172() =>
    [
        new(1, "Pilot", 170), new(2, "Co-Pilot", 0), new(3, "Rear Passenger Left", 0),
        new(4, "Rear Passenger Right", 0), new(5, "Baggage Area 1", 0), new(6, "Baggage Area 2", 0),
    ];

    [Fact]
    public void Passengers_go_in_the_seats_and_bags_in_the_hold()
    {
        var plan = Loadout.Plan(C172(), new LoadoutRequest(570, 3, 170, null), 0);
        var w = plan.Stations.ToDictionary(s => s.Index, s => s.Lbs);
        Assert.Equal(170, w[1]);
        Assert.InRange(w[2] + w[3] + w[4] + w[5] + w[6], 569.5, 570.5);
        Assert.True(w[2] > 100 && w[3] > 100 && w[4] > 100);
        Assert.True(w[5] > 0);
        Assert.Null(plan.FuelFraction);
    }

    [Fact]
    public void Cargo_goes_in_the_cargo_stations_only()
    {
        var plan = Loadout.Plan(C172(), new LoadoutRequest(200, 0, 170, null), 0);
        var w = plan.Stations.ToDictionary(s => s.Index, s => s.Lbs);
        Assert.Equal(0, w[2]);
        Assert.Equal(100, w[5]);
        Assert.Equal(100, w[6]);
    }

    [Fact]
    public void Cargo_spills_into_seats_when_there_is_no_hold_and_old_weights_are_cleared()
    {
        List<PayloadStation> st = [new(1, "Front Left", 200), new(2, "Front Right", 150), new(3, "Rear", 90)];
        var w = Loadout.Plan(st, new LoadoutRequest(300, 0, 170, null), 0).Stations.ToDictionary(s => s.Index, s => s.Lbs);
        Assert.Equal(170, w[1]);
        Assert.Equal(150, w[2]);
        Assert.Equal(150, w[3]);
    }

    [Fact]
    public void Fuel_covers_trip_and_reserve_and_never_exceeds_full()
    {
        var c172 = HangarRules.Catalog.Single(t => t.IcaoType == "C172");
        var need = Loadout.TripFuelLbs(c172, 120);
        Assert.True(need > c172.BurnLbsHr * (120.0 / c172.CruiseKts + 0.75));
        var plan = Loadout.Plan(C172(), new LoadoutRequest(0, 0, 170, need), 318);
        Assert.InRange(plan.FuelFraction!.Value, need / 318 - 0.001, need / 318 + 0.001);
        Assert.Equal(1.0, Loadout.Plan(C172(), new LoadoutRequest(0, 0, 170, 5000), 318).FuelFraction);
    }

    [Fact]
    public void No_stations_means_nothing_written()
    {
        var plan = Loadout.Plan([], new LoadoutRequest(500, 2, 170, null), 0);
        Assert.Empty(plan.Stations);
        Assert.Contains("payload in the sim", plan.Summary);
    }
}
