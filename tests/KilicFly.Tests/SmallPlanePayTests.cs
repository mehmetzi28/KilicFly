using KilicFly.Core;
using Xunit;

namespace KilicFly.Tests;

public class SmallPlanePayTests
{
    private static AircraftClass Type(string icao) => HangarRules.Catalog.Single(t => t.IcaoType == icao).AsClass();

    private static int FullCargo(string icao, double nm = 100) => JobGenerator.Reward(JobKind.Cargo, nm, 1, Type(icao), 1, 1);

    [Theory]
    [InlineData("C172", 9_600)]    // was 4,800
    [InlineData("BE58", 11_390)]   // was 6,510
    [InlineData("C208", 15_790)]   // was 11,280
    public void Small_planes_get_the_raise(string icao, int pay) => Assert.Equal(pay, FullCargo(icao));

    [Theory]
    [InlineData("HDJT", 6_090)]
    [InlineData("CRJ7", 43_250)]
    [InlineData("A20N", 90_250)]
    [InlineData("B748", 218_460)]
    public void Jets_and_airliners_pay_as_before(string icao, int pay) => Assert.Equal(pay, FullCargo(icao));

    [Fact]
    public void Moving_up_from_a_Skyhawk_to_a_Baron_to_a_Caravan_earns_more_an_hour()
    {
        double Net(string icao)
        {
            var t = HangarRules.Catalog.Single(x => x.IcaoType == icao);
            var air = 100.0 / t.CruiseKts;
            var block = air + 0.4;
            return (FullCargo(icao) - block * t.RentPerHour - air * t.BurnLbsHr * HangarRules.FuelPricePerLb(t)) / block;
        }
        Assert.True(Net("C172") < Net("BE58"));
        Assert.True(Net("BE58") < Net("C208"));
    }

    [Fact]
    public void The_raise_leaves_experience_alone() => Assert.Equal(110, JobGenerator.Xp(JobKind.Cargo, 100));
}
