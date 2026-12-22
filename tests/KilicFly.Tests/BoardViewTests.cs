using System.Runtime.CompilerServices;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

/// <summary>The job board's order and wording, the route map's geometry, and the hangar's photos.</summary>
public class BoardViewTests
{
    private static JobRow Job(long id, string arr, JobKind kind = JobKind.Cargo, long reward = 1000, double nm = 100, string expires = "2026-12-22 12:00:00",
        long lbs = 300, long pax = 0, string what = "Mail", long? limit = null) => new()
    {
        Id = id, Dep = "LTBJ", Arr = arr, Kind = kind.ToString().ToLowerInvariant(), Reward = reward, DistanceNm = nm, ExpiresUtc = expires,
        PayloadLbs = lbs, Pax = pax, Description = what, TimeLimitMin = limit, License = "SEP",
    };

    private static AircraftType C172 => HangarRules.Catalog.First(t => t.IcaoType == "C172");

    [Fact]
    public void Board_sorts_and_filters()
    {
        JobRow[] jobs =
        [
            Job(1, "LTAI", reward: 500, nm: 50, expires: "2026-12-22 20:00:00"),
            Job(2, "LTBR", JobKind.Charter, 900, 200, "2026-12-22 10:00:00"),
            Job(3, "LTFE", reward: 700, nm: 100, expires: "2026-12-23 01:00:00"),
        ];
        long[] Ids(JobKind? kind, JobSort sort, string wanted = "") => JobBoardView.Arrange(jobs, kind, sort, wanted).Select(j => j.Id).ToArray();

        Assert.Equal([2, 3, 1], Ids(null, JobSort.BestPay));
        Assert.Equal([1, 3, 2], Ids(null, JobSort.Nearest));
        Assert.Equal([2, 1, 3], Ids(null, JobSort.ExpiringSoon));
        Assert.Equal([3, 1], Ids(JobKind.Cargo, JobSort.BestPay));
        Assert.Equal([1, 2, 3], Ids(null, JobSort.BestPay, "ltai")); // the airport asked for comes first
        Assert.Empty(Ids(JobKind.Bush, JobSort.BestPay));
    }

    [Theory]
    [InlineData("Antalya International Airport", "Antalya")]
    [InlineData("Denizli Çardak Airport", "Denizli Çardak")]
    [InlineData("İstanbul Airport", "İstanbul")]
    [InlineData("Airport", "Airport")]
    [InlineData("Heliport Airportville", "Heliport Airportville")]
    public void Airport_names_lose_their_suffix(string name, string expected) => Assert.Equal(expected, JobBoardView.ShortAirportName(name));

    [Theory]
    [InlineData(45, "45 min")]
    [InlineData(120, "2 h")]
    [InlineData(150.6, "2 h 31 min")]
    [InlineData(-5, "0 min")]
    public void Durations_read_naturally(double minutes, string expected) => Assert.Equal(expected, JobBoardView.Duration(minutes));

    [Fact]
    public void Job_cards_use_plain_words()
    {
        Assert.Equal("Urgent machine parts", JobBoardView.ReadableDescription("URGENT Machine parts"));
        Assert.Equal("VIP, 2 passengers", JobBoardView.ReadableDescription("VIP 2 passengers"));
        Assert.Equal("Mail", JobBoardView.ReadableDescription("Mail"));

        var urgent = Job(1, "LTAI", what: "URGENT Mail", limit: 100);
        urgent.DeadlineFactor = 1.5; // Casual
        Assert.Equal("Cargo: Urgent mail, 300 lb", urgent.WhatText);
        Assert.Equal("Deliver in 2 h 30 min", urgent.TimeText);

        Assert.Equal("Mail, 300 of 800 lb", JobBoardView.OnBoard([Job(1, "LTAI")], 800));
        Assert.Equal("1 passenger, mail, 490 lb", JobBoardView.OnBoard([Job(1, "LTAI"), Job(2, "LTAI", JobKind.Charter, lbs: 190, pax: 1, what: "1 passenger")], null));
    }

    [Fact]
    public void Weather_reaches_a_card_that_is_already_shown()
    {
        var job = Job(1, "LTAI");
        var changed = new List<string?>();
        job.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        job.SetWeather(Metars.Parse("LTAI 221150Z 12010KT 3000 BR BKN008 12/11 Q1015"), 1.15);
        Assert.Equal("IFR", job.WeatherCategory);
        Assert.Equal("IFR +15%", job.WeatherText);
        Assert.Contains(nameof(JobRow.WeatherText), changed);
        job.SetWeather(null, 1);
        Assert.Equal("", job.WeatherText);
    }

    [Fact]
    public void Add_explains_why_a_job_does_not_fit()
    {
        var first = Job(1, "LTAI", lbs: 500);
        first.Picked = true;
        Assert.Equal("", JobBoardView.AddProblem(Job(2, "LTAI", lbs: 300), [first], C172));
        Assert.Equal("", JobBoardView.AddProblem(first, [first], C172)); // it can always be taken off again
        Assert.Contains("LTBR", JobBoardView.AddProblem(Job(3, "LTBR"), [first], C172));
        Assert.StartsWith("Together:", JobBoardView.AddProblem(Job(4, "LTAI", lbs: 400), [first], C172));
        Assert.NotEqual("", JobBoardView.AddProblem(Job(5, "LTAI"), [], null));
        var grounded = Job(6, "LTAI");
        grounded.Problem = "Your aircraft is elsewhere";
        Assert.Equal(grounded.Problem, JobBoardView.AddProblem(grounded, [], C172));
    }

    [Fact]
    public void Licenses_say_what_is_missing()
    {
        var tp = new LicenseRow { Code = "TP", Name = "Turboprop", MinRank = 4, MinHours = 50, Cost = 60_000 };
        Assert.Equal("", tp.Missing(4, 50, 60_000));
        var one = tp.Missing(1, 60, 100_000);
        Assert.StartsWith("You need the rank ", one);
        Assert.DoesNotContain("hours", one);
        var all = tp.Missing(1, 10, 0);
        Assert.Contains("more flight hours and", all);
        tp.HeldFlag = 1;
        Assert.Equal("", tp.Missing(1, 0, 0));
        Assert.Equal("Multi-engine piston", new LicenseRow { Name = "Multi-Engine Piston" }.Title); // also with a Turkish Windows
    }

    // ---------- map ----------

    private static readonly MapSpot Izmir = new("LTBJ", 38.29, 27.16), Antalya = new("LTAI", 36.90, 30.80), Ankara = new("LTAC", 40.13, 33.0);

    [Fact]
    public void Map_shows_every_destination_inside_its_edges()
    {
        var v = RouteMapView.Fit(Izmir, [Antalya, Ankara], Antalya, 900, 500, pad: 50);
        foreach (var s in new[] { Izmir, Antalya, Ankara })
        {
            var (x, y) = v.Project(s.Lat, s.Lon);
            Assert.InRange(x, 49, 851);
            Assert.InRange(y, 49, 451);
        }
        Assert.True(v.Project(Antalya.Lat, Antalya.Lon).Y > v.Project(Ankara.Lat, Ankara.Lon).Y); // north is up
        Assert.InRange(v.RingStepNm(75) * v.PxPerNm, 75, 75 * 2.5);
    }

    [Fact]
    public void Map_zooms_in_on_a_short_route_and_survives_an_empty_board()
    {
        var near = new MapSpot("LTFB", 37.95, 27.33);
        var wide = RouteMapView.Fit(Izmir, [near, new("EGLL", 51.5, -0.5)], null, 900, 500);
        var close = RouteMapView.Fit(Izmir, [near, new("EGLL", 51.5, -0.5)], near, 900, 500);
        Assert.True(close.PxPerNm > 3 * wide.PxPerNm);
        var empty = RouteMapView.Fit(Izmir, [], null, 900, 500);
        Assert.True(double.IsFinite(empty.PxPerDeg) && empty.PxPerDeg > 0);
    }

    [Fact]
    public void Map_crosses_the_date_line_the_short_way()
    {
        var fiji = new MapSpot("NFFN", -17.8, 177.4);
        var samoa = new MapSpot("NSFA", -13.8, -172.0);
        var v = RouteMapView.Fit(fiji, [samoa], samoa, 900, 500, pad: 50);
        var (x1, _) = v.Project(fiji.Lat, fiji.Lon);
        var (x2, _) = v.Project(samoa.Lat, samoa.Lon);
        Assert.InRange(x1, 49, 851);
        Assert.InRange(x2, x1 + 300, 851);
    }

    [Fact]
    public void Map_zooms_around_the_mouse_and_follows_a_drag()
    {
        var v = RouteMapView.Fit(Izmir, [Antalya, Ankara], Antalya, 900, 500);
        var (x, y) = v.Project(Antalya.Lat, Antalya.Lon);
        var closer = v.Zoomed(3, x, y);
        Assert.Equal(3 * v.PxPerDeg, closer.PxPerDeg, 6);
        At(closer, Antalya, x, y);

        var (lat, lon) = closer.PlaceAt(200, 100);
        var dragged = closer.WithPlaceAt(lat, lon, 650, 420);
        At(dragged, new("", lat, lon), 650, 420);
        Assert.Equal(closer.PxPerDeg, dragged.PxPerDeg);

        static void At(RouteMapView view, MapSpot s, double x, double y)
        {
            var (px, py) = view.Project(s.Lat, s.Lon);
            Assert.Equal(x, px, 6);
            Assert.Equal(y, py, 6);
        }
    }

    [Fact]
    public void Map_stops_at_the_whole_world_and_at_the_poles()
    {
        var v = RouteMapView.Fit(Izmir, [Antalya], null, 900, 500);
        var world = v;
        for (var i = 0; i < 60; i++) world = world.Zoomed(0.8, 700, 60);
        Assert.InRange(world.DegHigh, 80, 180);
        Assert.InRange(world.DegWide, 180, 365);
        Assert.Equal(world, world.Zoomed(0.8, 700, 60));

        var close = v;
        for (var i = 0; i < 60; i++) close = close.Zoomed(1.25, 450, 250);
        Assert.InRange(close.DegHigh * 60, 15, 25);

        var north = v;
        for (var i = 0; i < 40; i++) north = north.Zoomed(1, 450, 250).WithPlaceAt(north.PlaceAt(0, 0).Lat, north.Lon, 450, 500);
        Assert.InRange(north.Lat + north.DegHigh / 2, 80, 90);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(60)]
    [InlineData(0.05)]
    public void Leaving_out_far_coast_points_changes_nothing_in_the_window(double zoom)
    {
        var v = RouteMapView.Fit(Izmir, [Antalya, Ankara], null, 900, 500).Zoomed(zoom, 300, 200);
        var all = Coastlines.Rings.Sum(r => r.Lon.Length);
        var kept = 0;
        var traced = new List<List<(double X, double Y, bool Shore)>>();
        foreach (var r in Coastlines.Rings)
        {
            traced.Add(Coastlines.Trace(r, v));
            kept += traced[^1].Count;
        }
        Assert.True(kept < all / 4, $"{kept} of {all} points kept");

        // A grid of points off the pixel lines, compared with the full coastline.
        int differ = 0, land = 0, n = 0;
        for (var x = 7.3; x < 900; x += 40)
            for (var y = 5.7; y < 500; y += 40)
            {
                var full = false;
                foreach (var r in Coastlines.Rings)
                {
                    var (_, top) = v.ProjectUnwrapped(r.MaxLat, 0);
                    var (_, bottom) = v.ProjectUnwrapped(r.MinLat, 0);
                    if (y < top || y > bottom) continue;
                    full ^= Inside(r.Lon.Length, i => v.ProjectUnwrapped(r.Lat[i], r.Lon[i]), x, y);
                }
                var quick = traced.Aggregate(false, (a, t) => a ^ Inside(t.Count, i => (t[i].X, t[i].Y), x, y));
                n++;
                if (full) land++;
                if (full != quick) differ++;
            }
        Assert.InRange(land, 1, n);
        Assert.InRange(differ, 0, n / 100); // points closer than a pixel to the shore may fall on either side

        static bool Inside(int count, Func<int, (double X, double Y)> at, double x, double y)
        {
            var inside = false;
            var b = at(count - 1);
            for (var i = 0; i < count; i++)
            {
                var a = at(i);
                if (a.Y > y != b.Y > y && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
                b = a;
            }
            return inside;
        }
    }

    [Fact]
    public void Route_line_starts_and_ends_at_the_airports_and_ring_points_are_at_their_distance()
    {
        var line = RouteMapView.GreatCircle(Izmir.Lat, Izmir.Lon, 40.64, -73.78);
        Assert.Equal((Izmir.Lat, Izmir.Lon), line[0]);
        Assert.Equal((40.64, -73.78), line[^1]);
        Assert.True(line.Max(p => p.Lat) > 48); // the shortest way to New York goes north
        foreach (var b in new[] { 0.0, 90, 225 })
        {
            var (lat, lon) = RouteMapView.Destination(Izmir.Lat, Izmir.Lon, b, 100);
            Assert.Equal(100, Geo.DistanceNm(Izmir.Lat, Izmir.Lon, lat, lon), 1);
            Assert.True(Geo.HeadingDiff(b, Geo.BearingDeg(Izmir.Lat, Izmir.Lon, lat, lon)) < 0.5);
        }
    }

    [Theory]
    [InlineData(39.0, 35.0, true)]   // Anatolia
    [InlineData(38.5, 25.0, false)]  // Aegean Sea
    [InlineData(37.75, 26.8, true)]  // Samos
    [InlineData(0.0, -30.0, false)]  // Atlantic
    [InlineData(65.0, 179.0, true)]  // Chukotka, by the date line
    public void Coastlines_know_land_from_sea(double lat, double lon, bool land)
    {
        var inside = false;
        foreach (var r in Coastlines.Rings)
            for (int i = 0, j = r.Lon.Length - 1; i < r.Lon.Length; j = i++)
                if (r.Lat[i] > lat != r.Lat[j] > lat && lon < (r.Lon[j] - r.Lon[i]) * (lat - r.Lat[i]) / (r.Lat[j] - r.Lat[i]) + r.Lon[i])
                    inside = !inside;
        Assert.Equal(land, inside);
    }

    [Fact]
    public void No_coastline_runs_around_the_world()
    {
        foreach (var r in Coastlines.Rings.Where(r => r.MinLat > -80)) // Antarctica really does
            for (int i = 0, j = r.Lon.Length - 1; i < r.Lon.Length; j = i++)
                Assert.True(Math.Abs(r.Lon[i] - r.Lon[j]) < 90, $"{r.Lon[j]} to {r.Lon[i]} at {r.Lat[i]}");
    }

    // ---------- photos ----------

    [Fact]
    public void Every_aircraft_type_has_a_credited_photo()
    {
        var folder = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", "KilicFly.App", "Assets", "Aircraft");
        var credits = PhotoCredits.Parse(File.ReadAllText(Path.Combine(folder, "credits.json")));
        foreach (var t in HangarRules.Catalog)
        {
            var c = Assert.Single(credits, c => c.TypeId == t.Id);
            Assert.True(File.Exists(Path.Combine(folder, $"{t.Id:00}.jpg")), $"No photo for {t.Name}");
            Assert.NotEqual("", c.Author);
            Assert.NotEqual("", c.License);
            Assert.StartsWith("https://", c.PageUrl);
            Assert.StartsWith("https://", c.LicenseLink);
        }

        static string Here([CallerFilePath] string path = "") => path;
    }
}
