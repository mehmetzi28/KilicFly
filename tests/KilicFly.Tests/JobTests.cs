using KilicFly.Core;
using KilicFly.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KilicFly.Tests;

public class JobTests
{
    private static readonly AirportRef Origin = new("LTBA", 40.9769, 28.8146);
    private static readonly AircraftClass C172 = AircraftClasses.Best(["SEP"]);

    // A ring of airports around the origin: big, small paved, grass strip, too-short strip, far away.
    private static List<JobAirport> Candidates() =>
    [
        new("LTFM", "Istanbul", 41.2622, 28.7278, "large_airport", 13_451, true),
        new("LTBU", "Corlu", 41.1382, 27.9191, "medium_airport", 9_843, true),
        new("LTBQ", "Topel", 40.7350, 30.0833, "medium_airport", 9_800, true),
        new("LTBX", "Samandira", 40.9931, 29.2165, "small_airport", 3_200, true),
        new("XGRS", "Grass strip", 41.4000, 29.5000, "small_airport", 1_900, false),
        new("XTNY", "Tiny strip", 41.3000, 29.3000, "small_airport", 900, false),
        new("LTAC", "Ankara", 40.1281, 32.9951, "large_airport", 12_300, true),
        new("EGLL", "London", 51.4706, -0.4619, "large_airport", 12_799, true),
        new("LTBA", "Origin itself", 40.9769, 28.8146, "large_airport", 9_843, true),
    ];

    [Fact]
    public void Generated_jobs_respect_aircraft_range_runway_and_kind_rules()
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var offers = JobGenerator.Generate(Origin, Candidates(), C172, rank: 1, count: 40, new Random(42), now);

        Assert.NotEmpty(offers);
        foreach (var o in offers)
        {
            Assert.NotEqual("LTBA", o.Arr);
            Assert.NotEqual("XTNY", o.Arr);                 // 900 ft is below the C172's 1,600 ft
            Assert.NotEqual("EGLL", o.Arr);                 // beyond 500 nm range
            Assert.InRange(o.PayloadLbs, 1, C172.MaxPayloadLbs);
            Assert.True(o.Reward >= 300 && o.Reward % 10 == 0);
            Assert.True(o.ExpiresUtc > now);
            switch (o.Kind)
            {
                case JobKind.Bush:
                    Assert.Contains(o.Arr, new[] { "LTBX", "XGRS" });
                    break;
                case JobKind.Charter:
                    Assert.InRange(o.Pax, 1, C172.Seats);
                    Assert.Equal(o.Pax * JobGenerator.PassengerLbs, o.PayloadLbs);
                    Assert.Equal(o.Description.StartsWith("VIP"), o.TimeLimitMin is not null);
                    break;
                case JobKind.Medical:
                    Assert.NotNull(o.TimeLimitMin);
                    Assert.True(o.TimeLimitMin > o.DistanceNm / C172.CruiseKts * 60);
                    break;
                case JobKind.Cargo when o.Description.StartsWith("URGENT"):
                    Assert.NotNull(o.TimeLimitMin);
                    break;
                default:
                    Assert.Null(o.TimeLimitMin);
                    break;
            }
        }
        Assert.Equal(offers.Count, offers.Select(o => (o.Kind, o.Arr)).Distinct().Count());
    }

    [Fact]
    public void Same_seed_gives_same_board_and_harder_jobs_pay_more_per_mile()
    {
        var now = DateTime.UtcNow;
        var a = JobGenerator.Generate(Origin, Candidates(), C172, 1, 20, new Random(7), now);
        var b = JobGenerator.Generate(Origin, Candidates(), C172, 1, 20, new Random(7), now);
        Assert.Equal(a.Select(o => (o.Kind, o.Arr, o.Reward)), b.Select(o => (o.Kind, o.Arr, o.Reward)));
        Assert.True(JobGenerator.KindMultiplier(JobKind.Medical) > JobGenerator.KindMultiplier(JobKind.Bush));
        Assert.True(JobGenerator.KindMultiplier(JobKind.Bush) > JobGenerator.KindMultiplier(JobKind.Cargo));
    }

    [Fact]
    public void Board_round_trip_and_v1_database_is_migrated()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "t.db");

        // Simulate a database created by the previous version (schema v1, no time_limit_min column).
        var db = new Database(path);
        using (var c = new SqliteConnection($"Data Source={path}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            using var s = typeof(Database).Assembly.GetManifestResourceStream("KilicFly.Data.Schema.sql")!;
            cmd.CommandText = new StreamReader(s).ReadToEnd() +
                "; CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL); DELETE FROM schema_version; INSERT INTO schema_version VALUES (1);";
            cmd.ExecuteNonQuery();
        }
        db.EnsureCreated(); // must add the column, not fail

        using (var c = db.Open())
        {
            using var cmd = c.CreateCommand();
            foreach (var a in Candidates().Append(new JobAirport("LTBA", "Origin", Origin.Lat, Origin.Lon, "large_airport", 9_843, true)).DistinctBy(a => a.Icao))
            {
                // Invariant: on a Turkish PC 40.97 would be written as 40,97 and break the SQL (and with it the launcher's update).
                cmd.CommandText = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"INSERT INTO airports(ident, type, name, lat, lon, longest_rwy_ft, has_paved_rwy) VALUES ('{a.Icao}', '{a.Type}', '{a.Name}', {a.Lat}, {a.Lon}, {a.LongestRunwayFt}, {(a.Paved ? 1 : 0)})");
                cmd.ExecuteNonQuery();
            }
        }

        var jobs = new JobRepository(db);
        var added = jobs.EnsureBoard(Origin, C172, 1, target: 8, rng: new Random(3));
        Assert.True(added > 0);
        Assert.Equal(0, jobs.EnsureBoard(Origin, C172, 1, target: added)); // already full

        var board = jobs.Board("LTBA");
        Assert.Equal(added, board.Count);
        Assert.All(board, j => Assert.False(string.IsNullOrEmpty(j.ArrName)));
        Assert.All(board, j => Assert.True(j.ArrLat != 0 && j.ArrLon != 0)); // for the map
        Assert.All(board, j => Assert.Matches(" (h|min)$", j.ExpiresText)); // an urgent job can be open for just under an hour

        var pilot = db.EnsurePilot("Test", "LTBA");
        var job = board[0];
        Assert.True(jobs.Accept(job.Id, pilot));
        Assert.False(jobs.Accept(job.Id, pilot));           // cannot take it twice
        Assert.DoesNotContain(jobs.Board("LTBA"), j => j.Id == job.Id);
        jobs.Finish(job.Id, delivered: true);
        Assert.Equal("completed", jobs.Get(job.Id)!.Status);
        Assert.Equal(["SEP"], db.Licenses(pilot));
    }
}
