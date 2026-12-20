using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class ModeFinanceTests
{
    private static AircraftType Type(string icao) => HangarRules.Catalog.First(t => t.IcaoType == icao);

    [Fact]
    public void Modes_scale_costs_but_not_bonuses()
    {
        var c = GameModes.ScaleCosts([new Charge("fuel", 1000, ""), new Charge("bonus", -500, "")], GameModes.Casual);
        Assert.Equal(500, c[0].Amount);
        Assert.Equal(-500, c[1].Amount);
        Assert.Equal(GameModes.Normal, GameModes.Get("nonsense"));
        Assert.Equal(GameModes.Realism, GameModes.Get("realism"));
    }

    [Fact]
    public void Landing_fees_grow_with_airport_and_weight()
    {
        Assert.Equal(50, LandingFees.Fee("small_airport", Type("C172")));
        Assert.Equal(0, LandingFees.Fee("heliport", Type("C172")));
        Assert.True(LandingFees.Fee("large_airport", Type("A20N")) > 8 * LandingFees.Fee("large_airport", Type("C172")));
    }

    [Fact]
    public void Loan_payments_clear_the_loan_in_the_term()
    {
        var rate = Loans.WeeklyRate(Difficulty.Normal);
        var pay = Loans.WeeklyPayment(20_000, rate);
        double balance = 20_000;
        var weeks = 0;
        while (balance > 0.5 && weeks < 100) { balance = Loans.Week(balance, rate, pay).NewBalance; weeks++; }
        Assert.InRange(weeks, Loans.TermWeeks - 1, Loans.TermWeeks);
        Assert.True(pay * Loans.TermWeeks > 20_000);
    }

    private static (Database Db, long Pilot) NewCareer(GameMode mode)
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute("INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES ('LTBA', 'large_airport', 'Ataturk', 40.97, 28.81, 9843, 1)");
        return (db, db.CreatePilot("Test", "LTBA", mode));
    }

    [Fact]
    public void Loans_borrow_pay_weekly_and_repay()
    {
        var (db, pilot) = NewCareer(GameModes.Normal);
        var fin = new FinanceRepository(db);
        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.NotNull(fin.TakeLoan(pilot, 1_000, GameModes.Normal, t0));          // too small
        Assert.NotNull(fin.TakeLoan(pilot, 10_000_000, GameModes.Normal, t0));     // over the limit
        Assert.Null(fin.TakeLoan(pilot, 20_000, GameModes.Normal, t0));
        Assert.Equal(45_000, db.GetPilot(pilot)!.Cash);
        Assert.Empty(fin.ProcessLoans(pilot, t0.AddDays(3)));
        Assert.Single(fin.ProcessLoans(pilot, t0.AddDays(15)));                    // two weeks due at once
        var loan = Assert.Single(fin.OpenLoans(pilot));
        Assert.True(loan.Balance < 20_000);
        Assert.Equal(45_000 - 2 * loan.WeeklyPayment, db.GetPilot(pilot)!.Cash);
        Assert.Null(fin.RepayLoan(pilot, loan.Id, t0.AddDays(16)));
        Assert.Empty(fin.OpenLoans(pilot));
        var weeks = fin.Weeks(pilot, t0.AddDays(16));
        Assert.Equal(8, weeks.Count);
        Assert.True(weeks.Sum(w => w.Costs) > 20_000);
        Assert.Contains(fin.Breakdown(pilot, t0.AddDays(16)), k => k.Name == "Loan payments");
    }

    [Fact]
    public void New_career_wipes_progress_and_keeps_a_backup()
    {
        var (db, pilot) = NewCareer(GameModes.Casual);
        Assert.Equal(100_000, db.GetPilot(pilot)!.Cash);
        Assert.Equal("Casual", db.GetPilot(pilot)!.Mode);
        db.RenamePilot(pilot, "Kilic");
        Assert.Equal("Kilic", db.GetPilot(pilot)!.Name);
        new FinanceRepository(db).TakeLoan(pilot, 10_000, GameModes.Casual, DateTime.UtcNow);

        var backup = db.BackupPath("test");
        db.ResetCareer(backup);
        Assert.True(File.Exists(backup));
        Assert.Null(db.FirstPilotId());
        Assert.NotNull(db.FindAirport("LTBA"));
        Assert.Equal(1, new Database(backup).FirstPilotId() is null ? 0 : 1);
    }

    [Fact]
    public void Realism_punishes_time_acceleration_and_casual_allows_it()
    {
        var plan = new FlightPlan(new AirportRef("LTBA", 40.97, 28.81), new AirportRef("LTFM", 41.26, 28.72), 0, TimeSpan.Zero, TimeSpan.Zero);
        var r = new FlightReport { MaxSimRate = 2, LandingVsFpm = -150 };
        Assert.Equal(100, Scorer.Score(r, plan, 1000, 100).Score);
        Assert.Equal(80, Scorer.Score(r, plan, 1000, 100, GameModes.Realism.Rules).Score);
        r.MaxSimRate = 8;
        Assert.Equal(80, Scorer.Score(r, plan, 1000, 100).Score);
        Assert.Equal(100, Scorer.Score(r, plan, 1000, 100, GameModes.Casual.Rules).Score);
    }

    [Fact]
    public void Casual_scoring_is_forgiving()
    {
        var plan = new FlightPlan(new AirportRef("LTBA", 40.97, 28.81), new AirportRef("LTFM", 41.26, 28.72), 0, TimeSpan.Zero, TimeSpan.Zero);
        var r = new FlightReport { LandingVsFpm = -650, MaxG = 2.8, Bounces = 2, OverspeedSeconds = 20 };
        var normal = Scorer.Score(r, plan, 1000, 100);
        var casual = Scorer.Score(r, plan, 1000, 100, GameModes.Casual.Rules);
        Assert.True(casual.Score >= normal.Score + 25, $"{casual.Score} vs {normal.Score}");
        Assert.True(casual.Payout > normal.Payout);
        Assert.Equal(0, Scorer.Score(new FlightReport { LandingVsFpm = -300 }, plan, 1000, 100, GameModes.Casual.Rules).Lines.Sum(l => l.Points));
    }

    [Fact]
    public void Board_shows_the_mode_time_limit_and_rent()
    {
        var job = new JobRow { TimeLimitMin = 60 };
        Assert.Equal("1:00", job.LimitText);
        job.DeadlineFactor = GameModes.Casual.DeadlineFactor;
        Assert.Equal("1:30", job.LimitText);
        var c172 = new CatalogRow { RentPerHour = 900, CostFactor = GameModes.Casual.CostFactor };
        Assert.Equal(450, c172.EffectiveRent);
    }

    [Fact]
    public void Registrations_never_run_out()
    {
        var (db, pilot) = NewCareer(GameModes.Casual);
        var hangar = new HangarRepository(db);
        var c172 = hangar.Catalog().First(t => t.IcaoType == "C172");
        for (var i = 0; i < 300; i++) Assert.Null(hangar.Rent(pilot, c172.Id)); // each rental returns the last one
        using var c = db.Open();
        Assert.Equal(c.ExecuteScalar<long>("SELECT COUNT(*) FROM aircraft"), c.ExecuteScalar<long>("SELECT COUNT(DISTINCT registration) FROM aircraft"));
        Assert.True(c.ExecuteScalar<long>("SELECT COUNT(*) FROM aircraft") >= 300);
        Assert.Matches("^TC-[A-Z]{3}", hangar.Active(pilot)!.Registration);
    }

    [Fact]
    public void Interrupted_upgrade_can_run_again()
    {
        var (db, pilot) = NewCareer(GameModes.Normal);
        using (var c = db.Open()) c.Execute("UPDATE schema_version SET version = 1"); // as if the version write never happened
        db.EnsureCreated(); // repeats every step: columns that exist already must not fail
        using var c2 = db.Open();
        Assert.Equal(Database.SchemaVersion, c2.ExecuteScalar<long>("SELECT version FROM schema_version"));
    }

    [Fact]
    public void Finance_weeks_count_this_week()
    {
        var (db, pilot) = NewCareer(GameModes.Normal);
        var weeks = new FinanceRepository(db).Weeks(pilot, DateTime.UtcNow);
        Assert.Equal(8, weeks.Count);
        Assert.Equal(0, weeks[0].Income); // the starting grant is not income
    }

    [Fact]
    public void Extra_payload_is_not_penalised_but_missing_payload_is()
    {
        var plan = new FlightPlan(new AirportRef("LTBA", 41, 29), new AirportRef("LTBU", 41.1, 27.9), 1_000, TimeSpan.Zero, TimeSpan.Zero);
        int Score(double lbs) => Scorer.Score(new FlightReport { LandingVsFpm = -150, PayloadAtBlockOffLbs = lbs }, plan, 1000, 100).Score;
        Assert.Equal(100, Score(1_000));
        Assert.Equal(100, Score(1_600)); // more than the job needs
        Assert.Equal(85, Score(700));    // 30 % left behind
    }
}
