using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class CompanyTests
{
    private static readonly AircraftType C172 = HangarRules.Catalog.Single(t => t.IcaoType == "C172");

    [Fact]
    public void Skill_drives_scores_and_incidents()
    {
        (double score, double incidents) Run(int skill, double condition)
        {
            var rng = new Random(3);
            var results = Enumerable.Range(0, 2000).Select(_ => Company.Fly(rng, skill, condition, 5000, C172, 1.2)).ToList();
            return (results.Average(r => r.Score), results.Count(r => r.Incident is not null) / 2000.0);
        }
        var (good, goodInc) = Run(90, 100);
        var (poor, poorInc) = Run(45, 65);
        Assert.InRange(good, 90, 100);
        Assert.InRange(poor, 48, 62);
        Assert.InRange(goodInc, 0.01, 0.05);
        Assert.InRange(poorInc, 0.12, 0.20);
    }

    [Fact]
    public void Applicants_are_stable_for_a_day_and_salaries_follow_license()
    {
        var day = new DateOnly(2026, 12, 20);
        Assert.Equal(Company.Candidates(1, day), Company.Candidates(1, day));
        Assert.NotEqual(Company.Candidates(1, day), Company.Candidates(1, day.AddDays(1)));
        Assert.True(Company.SalaryPerDay("AL", 50) > Company.SalaryPerDay("TP", 50));
        Assert.True(Company.SalaryPerDay("SEP", 90) > Company.SalaryPerDay("SEP", 40));
        Assert.True(Company.CanFly("TP", "SEP"));
        Assert.False(Company.CanFly("SEP", "MEP"));
    }

    [Fact]
    public void Found_hire_assign_fly_land_and_pay()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute(
                """
                INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES
                  ('LTBA', 'large_airport', 'Ataturk', 40.9769, 28.8146, 9843, 1),
                  ('LTFM', 'large_airport', 'Istanbul', 41.2622, 28.7278, 13451, 1),
                  ('LTBU', 'medium_airport', 'Corlu', 41.1382, 27.9191, 9843, 1),
                  ('LTBQ', 'medium_airport', 'Topel', 40.7350, 30.0833, 9800, 1)
                """);
        var pilot = db.EnsurePilot("Test", "LTBA");
        var company = new CompanyRepository(db);
        var hangar = new HangarRepository(db);
        var ops = new CompanyOperations(db);

        Assert.Contains("rank", company.Found(pilot, "Kilic Air"));
        using (var c = db.Open()) c.Execute("UPDATE pilots SET xp = 600, cash = 400000 WHERE id = @pilot", new { pilot });
        Assert.Null(company.Found(pilot, "Kilic Air"));
        Assert.NotNull(company.Found(pilot, "Again"));
        Assert.Null(hangar.Buy(pilot, C172.Id));
        var plane = hangar.Active(pilot)!;

        var t0 = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        var who = new AiPilotProfile("Test Pilot", 80, "SEP", 1_500);
        Assert.Null(company.Hire(pilot, who, t0));
        Assert.NotNull(company.Hire(pilot, who, t0)); // once only
        var ai = Assert.Single(company.Pilots(pilot));
        Assert.Null(company.Assign(pilot, ai.Id, plane.AircraftId));
        Assert.Null(hangar.Active(pilot));                                  // no longer the player's
        Assert.NotNull(hangar.Release(pilot, plane.AircraftId));            // can't sell a crewed aircraft
        company.SetOnDuty(pilot, ai.Id, true);

        var cashBefore = db.GetPilot(pilot)!.Cash;
        var log = ops.Tick(pilot, t0, new Random(1));
        Assert.Contains(log, l => l.Contains("took off"));
        var flight = Assert.Single(company.Flying(pilot));
        Assert.Equal("LTBA", flight.Dep);
        Assert.DoesNotContain(ops.Tick(pilot, t0.AddMinutes(1), new Random(1)), l => l.Contains("took off")); // busy

        // Land it. The hiring fee covers the first two days, so no salary falls due yet.
        var later = t0.AddDays(1);
        log = ops.Tick(pilot, later, new Random(2));
        Assert.Contains(log, l => l.Contains("While KilicFly was closed"));
        var landed = company.Recent(pilot);
        Assert.True(landed.Count > 3, $"{landed.Count} flights"); // kept flying all day, not one leg
        Assert.True(hangar.Fleet(pilot).Single().ConditionPct < 100);
        var cash = db.GetPilot(pilot)!.Cash;
        Assert.Equal(cashBefore + landed.Sum(l => l.Net), cash); // every flight's net
        var next = Assert.Single(company.Flying(pilot));
        Assert.True(CompanyRepository.FromSql(next.EndUtc) > later);      // the leg in progress lands in the future
        Assert.True(CompanyRepository.FromSql(next.StartUtc) <= later);
        Assert.True(new ReputationRepository(db).Get(pilot, "LTBA") != Reputation.Start);
        Assert.Contains(log, l => l.Contains("took off"));                  // and straight onto the next job
        Assert.NotNull(company.Fire(pilot, ai.Id));                        // not while flying
    }
}
