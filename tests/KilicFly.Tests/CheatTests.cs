using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class CheatTests
{
    [Fact]
    public void Cheats_change_the_career_and_show_in_the_ledger()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute("INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES ('LTBA', 'large_airport', 'Ataturk', 40.97, 28.81, 9843, 1)");
        var pilot = db.CreatePilot("Test", "LTBA", GameModes.Normal);
        var cheats = new CheatRepository(db);
        var finance = new FinanceRepository(db);

        cheats.AddCash(pilot, 50_000);
        Assert.Equal(75_000, db.GetPilot(pilot)!.Cash);
        Assert.Equal(0, finance.Weeks(pilot, DateTime.UtcNow)[0].Income);            // not income
        Assert.Contains(finance.Ledger(pilot), l => l.Name == "Cheats");

        cheats.AddHours(pilot, 12.5);
        Assert.Equal(12.5, db.GetPilot(pilot)!.TotalHours);
        cheats.AddHours(pilot, -100);
        Assert.Equal(0, db.GetPilot(pilot)!.TotalHours);

        using (var c = db.Open())
            Assert.Equal([0.0, 19, 56, 150, 375], c.Query<double>("SELECT min_hours FROM licenses ORDER BY min_hours"));

        Assert.True(cheats.NextRank(pilot));
        Assert.Equal(2, Ranks.For(db.GetPilot(pilot)!.Xp).Number);
        Assert.Equal(4, cheats.AllLicenses(pilot));                                   // SEP was held already
        Assert.Equal(0, cheats.AllLicenses(pilot));

        var hangar = new HangarRepository(db);
        cheats.AddCash(pilot, 200_000);
        Assert.Null(hangar.Buy(pilot, HangarRules.Catalog.First(t => t.IcaoType == "C172").Id));
        using (var c = db.Open()) c.Execute("UPDATE aircraft SET condition_pct = 40");
        Assert.Equal(1, cheats.RepairAll(pilot));
        Assert.Equal(100, hangar.Active(pilot)!.ConditionPct);

        Assert.Null(finance.TakeLoan(pilot, 10_000, GameModes.Normal, DateTime.UtcNow));
        Assert.Equal(1, cheats.ClearLoans(pilot, DateTime.UtcNow));
        Assert.Empty(finance.OpenLoans(pilot));

        cheats.MaxReputation(pilot, "ltba");
        Assert.Equal(100, new ReputationRepository(db).Get(pilot, "LTBA"));
    }
}
