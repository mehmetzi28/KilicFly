using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class DataTests
{
    [Fact]
    public void Schema_import_and_logbook_round_trip()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var db = new Database(Path.Combine(dir, "t.db"));
        db.EnsureCreated();
        db.EnsureCreated(); // idempotent

        File.WriteAllText(Path.Combine(dir, "airports.csv"),
            "\"id\",\"ident\",\"type\",\"name\",\"latitude_deg\",\"longitude_deg\",\"elevation_ft\",\"iso_country\",\"municipality\",\"iata_code\"\n" +
            "1,\"LTFM\",\"large_airport\",\"Istanbul Airport\",41.2622,28.7278,325,\"TR\",\"Istanbul\",\"IST\"\n" +
            "2,\"LTBA\",\"large_airport\",\"Atat\u00fcrk, \"\"old\"\" airport\",40.9769,28.8146,163,\"TR\",\"Istanbul\",\"ISL\"\n" +
            "3,\"XXXX\",\"closed\",\"Gone\",0,0,,\"TR\",\"\",\"\"\n");
        File.WriteAllText(Path.Combine(dir, "runways.csv"),
            "\"id\",\"airport_ref\",\"airport_ident\",\"length_ft\",\"width_ft\",\"surface\",\"lighted\",\"closed\",\"le_ident\",\"le_latitude_deg\",\"le_longitude_deg\",\"le_elevation_ft\",\"le_heading_degT\",\"le_displaced_threshold_ft\",\"he_ident\",\"he_latitude_deg\",\"he_longitude_deg\",\"he_elevation_ft\",\"he_heading_degT\",\"he_displaced_threshold_ft\"\n" +
            "10,1,\"LTFM\",13451,197,\"ASP\",1,0,\"16L\",41.2893,28.7183,,163,,\"34R\",41.2533,28.7372,,343,\n" +
            "11,2,\"LTBA\",9843,148,\"CON\",1,0,\"17L\",,,,,,\"35R\",,,,,\n" +
            "12,3,\"XXXX\",1000,50,\"GRS\",0,0,\"09\",,,,,,\"27\",,,,,\n");

        var (a, r) = new AirportImporter(db).Import(Path.Combine(dir, "airports.csv"), Path.Combine(dir, "runways.csv"));
        Assert.Equal(2, a);
        Assert.Equal(2, r);
        var found = db.FindAirports(["LTFM", "ZZZZ", "LTBA"]);
        Assert.Equal(2, found.Count);
        Assert.Equal("Istanbul Airport", found["LTFM"].Name);
        Assert.Equal(41.2622, found["LTFM"].Airport.Lat, 4);

        var ltfm = db.FindAirport("ltfm");
        Assert.NotNull(ltfm);
        Assert.Equal(41.2622, ltfm.Lat, 4);
        Assert.Equal("LTBA", db.NearestAirport(40.98, 28.82)?.Icao);
        Assert.Null(db.NearestAirport(0, 0)); // empty result must not throw either

        // Real Dapper materialisation of RunwayRef (SQLite integers must map to the record's double).
        var rwys = db.Runways("LTFM");
        var rwy = Assert.Single(rwys);
        Assert.Equal("16L/34R", rwy.Name);
        Assert.Equal(197, rwy.WidthFt);
        Assert.True(rwy.Contains(41.2713, 28.72775, 163));
        Assert.Empty(db.Runways("LTBA")); // no threshold coordinates in the data

        var pilot = db.EnsurePilot("Test", "LTFM");
        Assert.Equal(pilot, db.EnsurePilot("Other", "LTBA"));

        var plan = new FlightPlan(ltfm, db.FindAirport("LTBA")!, 0, TimeSpan.Zero, TimeSpan.Zero);
        var repo = new FlightLogRepository(db);
        var id = repo.Start(pilot, null, null, plan, "2024");
        var report = new FlightReport { DepartureIcao = "LTFM", ActualArrivalIcao = "LTBA", LandingVsFpm = -120 };
        repo.Finish(id, pilot, report, new ScoreResult(98, 1100, 100, 0, []), FlightPhase.Completed);

        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT cash || '|' || xp || '|' || current_icao FROM pilots WHERE id = " + pilot;
        Assert.Equal("26100|100|LTBA", cmd.ExecuteScalar());

        var profile = db.GetPilot(pilot)!;
        Assert.Equal(26100, profile.Cash);
        Assert.Equal("LTBA", profile.CurrentIcao);
        Assert.Equal("Private Pilot", Ranks.For(600).Title);

        var row = Assert.Single(repo.Recent(pilot));
        Assert.Equal("LTFM \u2192 LTBA", row.Route);
        Assert.Equal(98, row.Score);
        Assert.Equal("completed", row.Result);
    }
}
