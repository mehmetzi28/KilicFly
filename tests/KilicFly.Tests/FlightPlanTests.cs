using System.Xml.Linq;
using KilicFly.Core;
using KilicFly.Data;
using Xunit;

namespace KilicFly.Tests;

public class FlightPlanTests
{
    private static AircraftType Type(string icao) => HangarRules.Catalog.Single(t => t.IcaoType == icao);

    private static PlanAirport Ltba => new("LTBA", "Istanbul Ataturk", 40.9769, 28.8146, 163,
        [new RunwayRef("17L/35R", 41.0000, 28.8100, 40.9600, 28.8200, 150), new RunwayRef("05/23", 40.9700, 28.7900, 40.9800, 28.8200, 150)]);
    private static PlanAirport Ltac => new("LTAC", "Ankara Esenboga", 40.1281, 32.9951, 3125,
        [new RunwayRef("03R/21L", 40.1100, 32.9900, 40.1500, 33.0100, 150)]);
    private static PlanAirport Ltfm => new("LTFM", "Istanbul", 41.2622, 28.7278, 325, []);

    // A line of VORs between Istanbul and Ankara, plus decoys off the route and an NDB.
    private static List<Navaid> Navaids() =>
    [
        new("YAA", "Yalova", "VOR-DME", 40.70, 29.40, "LT", "BOTH"),
        new("KOC", "Kocaeli", "VOR-DME", 40.75, 29.90, "LT", "LO"),
        new("BKZ", "Bolu", "VORTAC", 40.55, 31.20, "LT", "HI"),
        new("ESB", "Esenboga", "VOR-DME", 40.20, 32.60, "LT", "BOTH"),
        new("FAR", "Far away", "VOR", 42.50, 31.00, "LT", "BOTH"),
        new("NDB", "An NDB", "NDB", 40.60, 30.50, "LT", "LO"),
        new("XXX", "No region", "VOR", 40.45, 31.70, null, "BOTH"),
    ];

    [Fact]
    public void Cruise_levels_suit_the_aircraft_distance_and_direction()
    {
        // C172, 25 nm hop eastbound: the floor, an odd thousand.
        Assert.Equal(3_000, FlightPlanner.CruiseAltitude(Type("C172"), 25, 90, 163, 325, vfr: false));
        // C172 westbound 120 nm: even thousands, capped at its 10,000 ft.
        var c172 = FlightPlanner.CruiseAltitude(Type("C172"), 120, 270, 163, 325, vfr: false);
        Assert.True(c172 % 2_000 == 0 && c172 <= 10_000 && c172 >= 6_000, $"{c172}");
        // A320 over 250 nm eastbound: a flight level in the 20s or 30s, odd.
        var a320 = FlightPlanner.CruiseAltitude(Type("A20N"), 250, 100, 163, 3125, vfr: false);
        Assert.InRange(a320, 25_000, 39_000);
        Assert.Equal(1, a320 / 1_000 % 2);
        // Long haul: the type's ceiling at most.
        Assert.True(FlightPlanner.CruiseAltitude(Type("B77W"), 4000, 300, 0, 0, vfr: false) <= 41_000);
        // High airport: at least 2,000 ft above it.
        Assert.True(FlightPlanner.CruiseAltitude(Type("C172"), 30, 90, 5_400, 100, vfr: false) >= 7_400);
    }

    [Fact]
    public void Route_follows_vors_on_the_great_circle()
    {
        var low = FlightPlanner.Build(Ltba, Ltac, Type("C172"), Navaids());
        Assert.Equal("VOR", low.RouteType);
        Assert.DoesNotContain(low.Waypoints, w => w.Ident is "FAR" or "NDB");
        Assert.DoesNotContain(low.Waypoints, w => w.Ident == "BKZ");          // high-level only
        Assert.True(low.RouteNm <= low.DirectNm * 1.10);
        Assert.Equal("LTBA", low.Waypoints[0].Ident);
        Assert.Equal("LTAC", low.Waypoints[^1].Ident);
        Assert.All(low.Waypoints.Skip(1).SkipLast(1), w => Assert.Equal(low.CruiseAltFt, w.AltitudeFt));
        // Waypoints in order along the route.
        var along = low.Waypoints.Skip(1).SkipLast(1).Select(w => FlightPlanner.AlongTrack(Ltba, Ltac, w.Lat, w.Lon)).ToList();
        Assert.Equal(along.OrderBy(x => x), along);
        Assert.Contains(low.Waypoints, w => w.Kind == "User" || w.Region == "LT");

        var high = FlightPlanner.Build(Ltba, Ltac, Type("A20N"), Navaids());
        Assert.True(high.CruiseAltFt >= 18_000);
        Assert.DoesNotContain(high.Waypoints, w => w.Ident == "KOC");          // low-level only

        Assert.Equal("DCT", FlightPlanner.Build(Ltba, Ltfm, Type("C172"), Navaids()).RouteText); // 18 nm: direct
    }

    [Fact]
    public void Runway_ends_line_up_with_the_course()
    {
        // Eastbound departure from LTBA: 05 (about 060) beats 17L/35R.
        Assert.Equal("05", FlightPlanner.BestRunwayEnd(Ltba, 70));
        Assert.Equal("35R", FlightPlanner.BestRunwayEnd(Ltba, 350));
        Assert.Null(FlightPlanner.BestRunwayEnd(Ltfm, 90));
    }

    [Fact]
    public void Pln_file_is_valid_msfs_xml()
    {
        var plan = FlightPlanner.Build(Ltba, Ltac, Type("C172"), Navaids());
        var xml = XDocument.Parse(FlightPlanner.ToPln(plan));
        var fp = xml.Root!.Element("FlightPlan.FlightPlan")!;
        Assert.Equal("LTBA", fp.Element("DepartureID")!.Value);
        Assert.Equal("LTAC", fp.Element("DestinationID")!.Value);
        Assert.Equal("VFR", fp.Element("FPType")!.Value);
        Assert.Equal(plan.CruiseAltFt, (int)double.Parse(fp.Element("CruisingAlt")!.Value, System.Globalization.CultureInfo.InvariantCulture));
        var wps = fp.Elements("ATCWaypoint").ToList();
        Assert.Equal(plan.Waypoints.Count, wps.Count);
        Assert.Equal("Airport", wps[0].Element("ATCWaypointType")!.Value);
        Assert.NotNull(wps[0].Element("RunwayNumberFP"));
        Assert.Equal("N40° 58' 36.84\",E28° 48' 52.56\",+000163.00", FlightPlanner.Lla(40.9769, 28.8146, 163));
        Assert.Equal("S33° 56' 46.00\",E151° 10' 37.00\",-000010.00", FlightPlanner.Lla(-33.946111, 151.176944, -10));
    }

    [Fact]
    public void Vfr_levels_are_odd_or_even_thousands_plus_500()
    {
        Assert.Equal(3_500, FlightPlanner.CruiseAltitude(Type("C172"), 25, 90, 163, 325, vfr: true));
        Assert.Equal(4_500, FlightPlanner.CruiseAltitude(Type("C172"), 25, 270, 163, 325, vfr: true));
        Assert.Equal(9_500, FlightPlanner.CruiseAltitude(Type("C172"), 300, 90, 163, 325, vfr: true));  // under its 10,000 ft
        Assert.Equal(8_500, FlightPlanner.CruiseAltitude(Type("C172"), 300, 270, 163, 325, vfr: true));
    }

    [Fact]
    public void A_low_flying_type_gets_a_plan_from_a_high_airport()
    {
        // 2,000 ft above a 4,000 ft field is more than the Cub's usual 5,000 ft.
        Assert.Equal(7_500, FlightPlanner.CruiseAltitude(Type("J3"), 40, 90, 4_000, 100, vfr: true));
    }

    [Theory]
    [InlineData("C172", true)]
    [InlineData("DA62", true)]
    [InlineData("C208", true)]
    [InlineData("TBM9", false)]
    [InlineData("A20N", false)]
    public void Small_planes_fly_vfr_and_the_rest_ifr(string type, bool vfr)
    {
        var plan = FlightPlanner.Build(Ltba, Ltac, Type(type), Navaids());
        Assert.Equal(vfr, plan.Vfr);
        Assert.Equal(vfr ? 500 : 0, plan.CruiseAltFt % 1_000);
        Assert.Contains(vfr ? "VFR" : "IFR", plan.Summary);
    }

    private static Metar Wx(string rest) => Metars.Parse($"LTBA 201420Z {rest} 08/05 Q1012")!;
    private static FlightPlanModel WithWind(Metar? dep, Metar? arr = null, string type = "C172") =>
        FlightPlanner.Build(Ltba, Ltac, Type(type), [], null, dep, arr);

    [Fact]
    public void Runways_face_the_wind_not_the_route()
    {
        Assert.Equal("05", WithWind(null).DepartureRunway);                      // eastbound, no weather report
        Assert.Equal("23", WithWind(Wx("24015KT 9999")).DepartureRunway);
        Assert.Equal("35R", WithWind(Wx("35015KT 9999")).DepartureRunway);
        Assert.Equal("21L", WithWind(null, Wx("20015KT 9999")).ArrivalRunway);
        Assert.Contains(WithWind(Wx("24015KT 9999")).Notes, n => n.Contains("23") && n.Contains("240") && n.Contains("15 kt"));
    }

    [Theory]
    [InlineData("24003KT 9999")]
    [InlineData("00000KT 9999")]
    [InlineData("VRB08KT 9999")]
    public void Calm_or_variable_wind_leaves_the_runway_to_the_route(string wind)
    {
        var plan = WithWind(Wx(wind));
        Assert.Equal("05", plan.DepartureRunway);
        Assert.Empty(plan.Notes);
    }

    [Fact]
    public void The_wind_never_picks_a_runway_too_short_for_the_aircraft()
    {
        // A 1,800 ft strip straight into the wind beside a 10,000 ft runway across it.
        var field = Ltba with { Runways = [new("09/27", 41, 28.80, 41, 28.8066, 60), new("18/36", 41.0137, 28.81, 40.9863, 28.81, 150)] };
        string? Runway(string type) => FlightPlanner.Build(field, Ltac, Type(type), [], null, Wx("27020KT 9999")).DepartureRunway;
        Assert.Equal("27", Runway("J3"));
        Assert.Contains(Runway("A20N"), new[] { "18", "36" });
    }

    [Fact]
    public void Of_two_parallel_runways_the_longer_one_is_used()
    {
        RunwayRef shorter = new("36L/18R", 41, 28.80, 41.010, 28.80, 100), longer = new("36R/18L", 41, 28.82, 41.027, 28.82, 150);
        foreach (var runways in new[] { new[] { shorter, longer }, [longer, shorter] })
            Assert.Equal("36R", Metars.BestRunway(Wx("35015KT 9999"), runways)!.Value.Runway);
    }

    [Fact]
    public void A_vfr_plan_warns_when_the_weather_is_too_bad_for_it()
    {
        Assert.Contains(WithWind(Wx("00000KT 0800 FG OVC003")).Notes, n => n.Contains("LTBA") && n.Contains("VFR"));
        Assert.Empty(WithWind(Wx("00000KT 0800 FG OVC003"), type: "A20N").Notes);
    }

    [Fact]
    public void Missions_take_the_runway_into_the_wind_both_ways()
    {
        var tour = new Mission(JobKind.Sightseeing, [new(StopKind.FlyPast, "Sight", 41.2, 29.4)]);
        var plan = FlightPlanner.Build(Ltba, Ltba, Type("C172"), [], tour, Wx("24015KT 9999"), Wx("24015KT 9999"));
        Assert.Equal(("23", "23"), (plan.DepartureRunway, plan.ArrivalRunway));
        Assert.Single(plan.Notes);
    }

    [Fact]
    public void Finds_the_airports_around_a_field_that_may_report_the_weather()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.EnsureCreated();
        using (var c = db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO airports (ident, name, lat, lon, type) VALUES
                ('TR-0001', 'Strip', 41.00, 28.80, 'small_airport'), ('LTFM', 'Near', 41.25, 28.80, 'large_airport'),
                ('LTBA', 'Nearest', 41.05, 28.80, 'medium_airport'), ('LTAC', 'Far', 41.00, 33.00, 'large_airport'),
                ('TR-0002', 'No code', 41.01, 28.80, 'small_airport'), ('LTXX', 'Shut', 41.02, 28.80, 'closed')
                """;
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(["LTBA", "LTFM"], db.WeatherStationsNear(41.00, 28.80));
    }

    [Fact]
    public void Navaids_import_and_query()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var db = new Database(Path.Combine(dir, "t.db"));
        db.EnsureCreated();
        var csv = Path.Combine(dir, "navaids.csv");
        File.WriteAllText(csv,
            "\"id\",\"filename\",\"ident\",\"name\",\"type\",\"frequency_khz\",\"latitude_deg\",\"longitude_deg\",\"elevation_ft\",\"iso_country\",\"dme_frequency_khz\",\"dme_channel\",\"dme_latitude_deg\",\"dme_longitude_deg\",\"dme_elevation_ft\",\"slaved_variation_deg\",\"magnetic_variation_deg\",\"usageType\",\"power\",\"associated_airport\"\n" +
            "1,\"x\",\"YAA\",\"Yalova\",\"VOR-DME\",112600,40.70,29.40,30,\"TR\",,,,,,,5.2,\"BOTH\",\"HIGH\",\"LTBA\"\n" +
            "2,\"x\",\"ZZZ\",\"Nowhere\",\"VOR\",113000,10.0,10.0,0,\"XX\",,,,,,,,\"HI\",,\"\"\n");
        Assert.Equal(2, new AirportImporter(db).ImportNavaids(csv));
        Assert.Equal(2, db.NavaidCount());
        var near = Assert.Single(db.NavaidsBetween(40.97, 28.81, 40.12, 32.99));
        Assert.Equal("YAA", near.Ident);
        Assert.Equal("LT", near.Region);
        Assert.True(near.IsVor);
    }
}
