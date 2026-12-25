using KilicFly.Core;
using Xunit;

namespace KilicFly.Tests;

/// <summary>The A320 flight of 25 December 2026: near Frankfurt it turned toward 0,0 instead of on to Debrecen.</summary>
public class CourseWatchTests
{
    private static readonly AirportRef Debrecen = new("LHDC", 47.489469, 21.616278);
    private static readonly AirportRef Accra = new("DGAA", 5.605, -0.1668);

    /// <summary>Flies from a point toward another in 1 nm steps and counts the warnings.</summary>
    private static int Fly(CourseWatch watch, double lat, double lon, double toLat, double toLon, int nm, double offDeg = 0)
    {
        var warnings = 0;
        for (var i = 0; i < nm; i++)
        {
            var course = (Geo.BearingDeg(lat, lon, toLat, toLon) + offDeg) * Math.PI / 180;
            lat += Math.Cos(course) / 60;
            lon += Math.Sin(course) / 60 / Math.Cos(lat * Math.PI / 180);
            if (watch.Check(At(lat, lon))) warnings++;
        }
        return warnings;
    }

    private static Telemetry At(double lat, double lon) => new(DateTime.UnixEpoch, "A320neo V2", lat, lon, 39_000, 36_000, 0, 438, 220, 0,
        false, 20_000, 125_000, 93_697, false, true, true, 1, false, false, 1, 0);

    [Fact]
    public void Flying_at_zero_zero_warns_once() => Assert.Equal(1, Fly(new CourseWatch(Debrecen), 49.845, 9.409, 0, 0, 200));

    [Fact]
    public void The_warning_comes_within_30_nm() => Assert.Equal(1, Fly(new CourseWatch(Debrecen), 49.845, 9.409, 0, 0, 30));

    [Fact]
    public void The_right_course_does_not_warn() => Assert.Equal(0, Fly(new CourseWatch(Debrecen), 49.845, 9.409, Debrecen.Lat, Debrecen.Lon, 400));

    [Fact]
    public void A_course_that_only_roughly_points_there_does_not_warn() => Assert.Equal(0, Fly(new CourseWatch(Debrecen), 49.845, 9.409, 0, 0, 200, offDeg: 2));

    [Fact]
    public void A_destination_in_that_direction_does_not_warn() => Assert.Equal(0, Fly(new CourseWatch(Accra), 49.845, 9.409, 0, 0, 400));

    [Fact]
    public void The_tracker_logs_the_warning()
    {
        // FakeSim flies due south along 0 east, which is straight at 0,0.
        var start = new AirportRef("DEP", 41, 0);
        var tracker = new FlightTracker(new FlightPlan(start, new AirportRef("ARR", 41, 20), 400, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
        var log = new List<FlightEvent>();
        tracker.EventLogged += log.Add;
        var sim = new FakeSim(tracker) { Lon = 0, Dir = -1 };
        sim.Run(15);
        sim.Brake = false; sim.Gs = 10; sim.Run(10);
        sim.Gs = 70; sim.Run(3);
        sim.OnGround = false; sim.Gs = 400; sim.Vs = 1_000; sim.Run(300);
        Assert.Single(log, e => e.Kind == "warning" && e.Detail.Contains("not ARR"));
    }

    [Fact]
    public void Messages_are_kept_and_the_file_stays_small()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "sub", "messages.log");
        var log = new MessageLog(path, maxBytes: 100);
        for (var i = 0; i < 10; i++) log.Add(new DateTime(2026, 12, 25, 23, 18, i), $"Message {i} \u2192 LHDC");
        Assert.EndsWith("2026-12-25 23:18:09  Message 9 \u2192 LHDC", File.ReadAllText(path).TrimEnd());
        Assert.True(new FileInfo(path).Length < 200);
        Assert.True(File.Exists(log.OldPath));
    }
}
