using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class AirlineRouteTests
{
    private const string Routes = "\ufeffCallsign,Code,Number,AirlineCode,AirportCodes\n" +
        "THY1,THY,1,THY,LTFM-KJFK\n" +
        "THY2,THY,2,THY,KJFK-LTFM\n" +
        "THY9GR,THY,9GR,THY,LTFM-LIPZ\r\n" +
        "THY800,THY,800,THY,LTFM-SKBO-MPTO-LTFM\n" +
        "FDX5023,FDX,5023,FDX,RJBB-LTFM-LFPG\n" +
        "broken line LTFM\n";

    private static List<AirlineFlight> Leaving(string dep)
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "Code,Name,ICAO,IATA,PositioningFlightPattern,CharterFlightPattern\nTHY,Turkish Airlines,THY,TK,,\n\"XXX\",\"Air, Quoted\",XXX,,,\n");
        return AirlineRoutes.Leaving(new StringReader(Routes), AirlineRoutes.ReadAirlines(path), dep);
    }

    [Fact]
    public void Lists_the_flights_that_leave_an_airport_with_the_leg_that_leaves_it()
    {
        var f = Leaving("LTFM");
        Assert.Equal(["KJFK", "LIPZ", "SKBO", "LFPG"], f.Select(x => x.Arr));
        Assert.Equal("Turkish Airlines", f[0].Airline);
        Assert.Equal("FDX", f[3].Airline); // unknown airline: its code
        Assert.Equal("LTFM", Assert.Single(Leaving("MPTO")).Arr);
        Assert.Empty(Leaving("LTAC"));
    }

    [Fact]
    public void Shows_the_ticket_number_only_when_the_callsign_has_it()
    {
        var f = Leaving("LTFM");
        Assert.Equal("TK1", f[0].Name);
        Assert.Equal("THY9GR", f[1].Name);
        Assert.Equal("FDX5023", f[3].Name);
    }

    [Fact]
    public void Reads_what_is_in_the_air()
    {
        var live = AirlineRoutes.ReadLive("""
            {"ac":[{"flight":"THY1    ","t":"B77W","alt_baro":35000},{"flight":"THY2","t":"B77W","alt_baro":"ground"},
                   {"hex":"4bb18f","alt_baro":1000},{"flight":"THY9GR","alt_baro":9000}],"msg":"No error"}
            """);
        Assert.Equal(2, live.Count);
        Assert.Equal("B77W", live["THY1"]);
        Assert.Equal("", live["THY9GR"]);
        Assert.Empty(AirlineRoutes.ReadLive("{}"));
    }
}
