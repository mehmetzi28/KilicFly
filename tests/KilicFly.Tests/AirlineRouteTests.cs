using Dapper;
using KilicFly.Core;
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
    public void Lists_one_flight_per_airline_and_destination()
    {
        static AirlineFlight F(string callsign, string number, string arr) => new(callsign, callsign[..3], number, callsign[..3] == "THY" ? "TK" : "PC", "", "LTFM", arr);
        AirlineFlight[] all = [F("THY9GR", "9GR", "LTBJ"), F("THY2310", "2310", "LTBJ"), F("PGT5A", "5A", "LTBJ"), F("THY2400", "2400", "LTAI"), F("THY2402", "2402", "LTAI")];
        string[] Listed(params string[] flying) => AirlineRoutes.OnePerAirport(all, f => f, f => flying.Contains(f.Callsign)).Select(f => f.Callsign).ToArray();

        Assert.Equal(["THY2310", "PGT5A", "THY2400"], Listed()); // a ticket number before a scrambled callsign
        Assert.Equal(["THY9GR", "PGT5A", "THY2402"], Listed("THY9GR", "THY2402")); // the one in the air first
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

public class AirlineJobTests
{
    private static readonly AirportRef Ltfm = new("LTFM", 41.26, 28.74);
    private static readonly AircraftClass C172 = AircraftClasses.All[0];

    private static AirlineFlight Flight(string callsign, string arr, string airline = "Turkish Airlines") =>
        new(callsign, callsign[..3], callsign[3..], "", airline, "LTFM", arr);

    private static readonly AirlineFlight[] Flights =
    [
        Flight("THY1", "KJFK"), Flight("THY2", "LTBJ"), Flight("THY3", "LTBJ"), Flight("THY4", "LTAI"), Flight("FDX5", "LTAC", "FedEx Express"), Flight("THY6", "ZZZZ"),
    ];

    private static Database NewDb()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using var c = db.Open();
        foreach (var (icao, lat, lon) in new[] { ("LTFM", 41.26, 28.74), ("LTBJ", 38.29, 27.16), ("LTAI", 36.90, 30.79), ("LTAC", 40.13, 33.00), ("KJFK", 40.64, -73.78) })
            c.Execute("INSERT INTO airports(ident, type, name, lat, lon, iso_country, longest_rwy_ft, has_paved_rwy) VALUES (@icao, 'large_airport', @icao, @lat, @lon, 'TR', 9000, 1)", new { icao, lat, lon });
        return db;
    }

    [Fact]
    public void The_board_gets_paid_airline_flights_the_aircraft_can_fly()
    {
        var db = NewDb();
        var jobs = new AirlineJobs(db);
        Assert.Equal(3, jobs.EnsureBoard(Ltfm, Flights, new HashSet<string> { "THY3" }, C172, 1)); // not New York, not the unknown airport
        Assert.Equal(0, jobs.EnsureBoard(Ltfm, Flights, new HashSet<string>(), C172, 1)); // nothing left to add

        var board = new JobRepository(db).Board("LTFM");
        jobs.Mark(board);
        Assert.Equal(["LTAC", "LTAI", "LTBJ"], board.Select(j => j.Arr).Order());
        Assert.All(board, j => { Assert.NotNull(j.Airline); Assert.True(j.Reward > 0); Assert.Null(j.TimeLimitMin); Assert.InRange(j.PayloadLbs, 1, C172.MaxPayloadLbs); });
        var izmir = board.Single(j => j.Arr == "LTBJ");
        Assert.Equal("THY3", izmir.Airline!.Callsign); // the one in the air now
        Assert.StartsWith("Turkish Airlines THY3: ", izmir.WhatText);
        Assert.Equal(JobKind.Charter, izmir.JobKind);
        Assert.Equal(JobKind.Cargo, board.Single(j => j.Arr == "LTAC").JobKind);
    }

    [Fact]
    public void Taking_a_flight_makes_one_job_and_says_why_it_cannot()
    {
        var db = NewDb();
        var jobs = new AirlineJobs(db);
        var (id, problem) = jobs.Take(Ltfm, Flights[1], C172, 1);
        Assert.Null(problem);
        Assert.Equal(id, jobs.Take(Ltfm, Flights[1], C172, 1).JobId); // the same one again
        Assert.NotEqual(id, jobs.Take(Ltfm, Flights[2], C172, 1).JobId);
        Assert.Contains("nm away", jobs.Take(Ltfm, Flights[0], C172, 1).Problem);
    }

    [Fact]
    public void A_new_job_with_an_old_jobs_number_is_not_an_airline_flight()
    {
        var db = NewDb();
        var jobs = new AirlineJobs(db);
        var (id, _) = jobs.Take(Ltfm, Flights[1], C172, 1);
        using (var c = db.Open()) c.Execute("DELETE FROM jobs");
        db.EnsureCreated(); // a second start is fine
        var repo = new JobRepository(db);
        Assert.True(repo.Request(Ltfm, "LTAI", C172, 1).Added > 0);
        var board = repo.Board("LTFM");
        jobs.Mark(board);
        Assert.Contains(board, j => j.Id == id);
        Assert.All(board, j => Assert.Null(j.Airline));
    }
}
