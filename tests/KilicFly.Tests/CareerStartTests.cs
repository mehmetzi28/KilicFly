using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class CareerStartTests
{
    private static Database NewDb()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using var c = db.Open();
        c.Execute("INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES ('LTBA', 'large_airport', 'Ataturk', 40.97, 28.81, 9843, 1)");
        return db;
    }

    [Fact]
    public void Beginner_career_holds_only_the_single_engine_license()
    {
        var db = NewDb();
        Assert.Equal(["SEP"], db.Licenses(db.CreatePilot("Test", "LTBA", GameModes.Normal)));
        Assert.Equal(["SEP"], CareerStarts.Beginner.Licenses);
    }

    [Fact]
    public void Airliner_career_can_rent_every_aircraft_and_gets_airliner_jobs()
    {
        var db = NewDb();
        var hangar = new HangarRepository(db);
        var pilot = db.CreatePilot("Test", "LTBA", GameModes.Realism, CareerStarts.Airliner);

        Assert.All(hangar.Licenses(pilot), l => Assert.True(l.Held, l.Code));
        Assert.Equal("AL", AircraftClasses.Best(db.Licenses(pilot)).License);
        foreach (var t in HangarRules.Catalog) Assert.Null(hangar.Rent(pilot, t.Id));
    }

    [Fact]
    public void Airliner_start_keeps_the_modes_money_and_starts_at_the_bottom_rank()
    {
        var db = NewDb();
        var p = db.GetPilot(db.CreatePilot("Test", "LTBA", GameModes.Realism, CareerStarts.Airliner))!;
        Assert.Equal(GameModes.Realism.StartingCash, p.Cash);
        Assert.Equal(GameModes.Realism, p.GameMode);
        Assert.Equal(1, Ranks.For(p.Xp).Number);
        Assert.Equal(0, p.TotalHours);
    }

    [Fact]
    public void Airliner_start_covers_every_license_in_the_database()
    {
        using var c = NewDb().Open();
        Assert.Equal(c.Query<string>("SELECT code FROM licenses").Order(), CareerStarts.Airliner.Licenses.Order());
    }
}
