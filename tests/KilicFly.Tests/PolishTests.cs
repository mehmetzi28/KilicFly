using Dapper;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

/// <summary>Regressions found in the bug hunt of 24 December 2026.</summary>
public class PolishTests
{
    // ---------- typed amounts ----------

    [Theory]
    [InlineData("25000", 25_000)]
    [InlineData("25,000", 25_000)]
    [InlineData("25.000", 25_000)]
    [InlineData("25 000", 25_000)]
    [InlineData("25000.50", 25_000)] // was read as 2,500,050
    [InlineData("25000,5", 25_000)]
    [InlineData("-1.250", -1_250)]
    public void Typed_credits_keep_their_size(string typed, long credits)
    {
        Assert.True(TypedNumber.TryParseWhole(typed, out var n));
        Assert.Equal(credits, n);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1000000000000000000000000")]
    public void Typed_credits_that_are_no_amount_are_refused(string typed) => Assert.False(TypedNumber.TryParseWhole(typed, out _));

    // ---------- applicants ----------

    [Fact]
    public void Someone_who_worked_for_you_does_not_apply_again()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
            c.Execute("INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES ('LTBA', 'large_airport', 'Ataturk', 41, 29, 9843, 1)");
        var pilot = db.EnsurePilot("Test", "LTBA");
        using (var c = db.Open()) c.Execute("UPDATE pilots SET cash = 10000000, xp = 50000");
        var company = new CompanyRepository(db);
        Assert.Null(company.Found(pilot, "Kilic Air"));
        var day = new DateOnly(2026, 12, 24);
        var who = company.Applicants(pilot, day)[0];
        Assert.Null(company.Hire(pilot, who, new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc)));
        Assert.DoesNotContain(company.Applicants(pilot, day), a => a.Name == who.Name);

        Assert.Null(company.Fire(pilot, company.Pilots(pilot).Single().Id));
        Assert.DoesNotContain(company.Applicants(pilot, day), a => a.Name == who.Name); // hiring them would be refused
    }

    // ---------- landings ----------

    [Fact]
    public void Customers_judge_a_landing_like_the_score_does()
    {
        // Casual rates -600 fpm like -420: firm, not hard.
        Assert.Equal(LandingRating.Firm, Scorer.Classify(-600 * GameModes.Casual.Rules.LandingFactor));
        Assert.False(Scorer.IsHard(-600, GameModes.Casual.Rules));
        Assert.True(Scorer.IsHard(-600, GameModes.Normal.Rules));
        Assert.True(Scorer.IsHard(-500, GameModes.Normal.Rules));
        Assert.True(Scorer.IsHard(-900, GameModes.Casual.Rules));
        Assert.False(Scorer.IsHard(null, GameModes.Normal.Rules));
    }

    [Fact]
    public void The_touchdown_message_rates_like_the_result()
    {
        var at = new AirportRef("LTBA", 41, 29);
        var tracker = new FlightTracker(new FlightPlan(at, at, 400, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60))) { Rating = GameModes.Casual.Rules };
        var said = new List<string>();
        tracker.EventLogged += e => { if (e.Kind == "touchdown") said.Add(e.Detail); };
        new FakeSim(tracker).FlyPattern(-600);
        Assert.EndsWith("Firm", Assert.Single(said));
    }

    // ---------- lines on the map ----------

    [Fact]
    public void A_company_flight_is_drawn_on_its_line()
    {
        var (dep, arr) = (new AirportRef("LTFM", 41.26, 28.73), new AirportRef("KJFK", 40.64, -73.78));
        var start = new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc);
        var (lat, lon, _) = Company.Position(dep, arr, start, start.AddHours(10), start.AddHours(5));
        var line = RouteMapView.MapLine([(dep.Lat, dep.Lon), (arr.Lat, arr.Lon)]).Single();
        Assert.True(line.Min(p => Geo.DistanceNm(p.Lat, p.Lon, lat, lon)) < 60, "the plane is off its line");
    }

    [Fact]
    public void A_line_over_the_180th_meridian_is_cut_there()
    {
        var pieces = RouteMapView.MapLine([(35.76, 140.39), (37.62, -122.38)]); // Tokyo to San Francisco
        Assert.Equal(2, pieces.Count);
        Assert.Equal(180, pieces[0][^1].Lon);
        Assert.Equal(-180, pieces[1][0].Lon);
        Assert.Equal(pieces[0][^1].Lat, pieces[1][0].Lat, 6);
        Assert.All(pieces, piece => Assert.All(piece.Zip(piece.Skip(1)), s => Assert.True(Math.Abs(s.First.Lon - s.Second.Lon) < 20)));
    }

    [Fact]
    public void A_flown_track_over_the_180th_meridian_is_cut_too()
    {
        var pieces = RouteMapView.CutAt180([(10, 179.5), (10, 179.9), (10.2, -179.9), (10.3, -179.5)]);
        Assert.Equal(2, pieces.Count);
        Assert.Equal(3, pieces[0].Count);
        Assert.Equal(10.1, pieces[0][^1].Lat, 3);
        Assert.Single(RouteMapView.CutAt180([(41, 29), (42, 30)]));
    }

    // ---------- downloaded lists ----------

    [Theory]
    [InlineData("<html><body>Sign in to the hotel network</body></html>\nmore\n")]
    [InlineData("")]
    public void A_web_page_in_place_of_the_airline_list_is_noticed(string content)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "airlines.csv");
        File.WriteAllText(path, content);
        Assert.Throws<InvalidDataException>(() => AirlineRoutes.ReadAirlines(path));
    }

    // ---------- wording ----------

    [Theory]
    [InlineData("Cessna 172 Skyhawk", "a Cessna 172 Skyhawk")]
    [InlineData("Airbus A320neo", "an Airbus A320neo")]
    [InlineData("ATR 72-600", "an ATR 72-600")]
    [InlineData("Embraer E175 / E190", "an Embraer E175 / E190")]
    [InlineData("TBM 930", "a TBM 930")]
    [InlineData("A20N", "an A20N")]
    [InlineData("B738", "a B738")]
    [InlineData("C172", "a C172")]
    [InlineData("SR22", "an SR22")]
    public void Aircraft_get_the_right_article(string name, string expected) => Assert.Equal(expected, Wording.A(name));

    [Fact]
    public void Counts_and_phases_read_like_words()
    {
        Assert.Equal("1 job", Wording.Count(1, "job"));
        Assert.Equal("0 jobs", Wording.Count(0, "job"));
        Assert.Equal("2 countries", Wording.Count(2, "country", "countries"));
        foreach (var p in Enum.GetValues<FlightPhase>())
            Assert.DoesNotMatch("[a-z][A-Z]", p.Name());
    }
}
