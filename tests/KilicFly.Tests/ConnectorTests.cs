using System.Net;
using System.Text;
using System.Text.Json;
using KilicFly.Core;
using KilicFly.Core.Connector;
using Xunit;

namespace KilicFly.Tests;

public sealed class ConnectorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kilicfly-connector").FullName;
    private static readonly HttpClient Http = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static PlanRoute Route(string dep = "LTBA", string arr = "LTAC") => new(dep, arr, "17L", "03R", 9000, false,
        [new("YAA", "VOR", 40.7, 29.4, "")]);

    [Fact]
    public void A_kilicfly_plan_survives_the_trip_through_its_pln_file()
    {
        var plan = FlightPlanner.Build(
            new("LTBA", "Istanbul Ataturk", 40.9769, 28.8146, 163, [new RunwayRef("17L/35R", 41.0000, 28.8100, 40.9600, 28.8200, 150)]),
            new("LTAC", "Ankara Esenboga", 40.1281, 32.9951, 3125, [new RunwayRef("03R/21L", 40.1100, 32.9900, 40.1500, 33.0100, 150)]),
            HangarRules.Catalog.Single(t => t.IcaoType == "C172"),
            [new("YAA", "Yalova", "VOR-DME", 40.70, 29.40, "LT", "BOTH"), new("KOC", "Kocaeli", "VOR-DME", 40.75, 29.90, null, "LO")]);
        var route = PlanRoute.FromPln(FlightPlanner.ToPln(plan));

        Assert.Equal(("LTBA", "LTAC"), (route.Departure, route.Arrival));
        Assert.Equal((plan.DepartureRunway, plan.ArrivalRunway), (route.DepartureRunway, route.ArrivalRunway));
        Assert.Equal(plan.CruiseAltFt, route.CruiseFt);
        Assert.Equal(plan.Waypoints.Count - 2, route.Legs.Count);
        Assert.NotEmpty(route.Legs);
        foreach (var (leg, w) in route.Legs.Zip(plan.Waypoints.Skip(1)))
        {
            Assert.Equal(w.Ident, leg.Ident);
            Assert.Equal(w.Lat, leg.Lat, 4);
            Assert.Equal(w.Lon, leg.Lon, 4);
        }
    }

    [Fact]
    public void A_simbrief_style_plan_keeps_airways_and_leaves_out_sid_and_star_points()
    {
        static string Point(string id, string type, string pos, string extra = "") =>
            $"""<ATCWaypoint id="{id}"><ATCWaypointType>{type}</ATCWaypointType><WorldPosition>{pos}</WorldPosition>{extra}<ICAO><ICAOIdent>{id}</ICAOIdent></ICAO></ATCWaypoint>""";
        var route = PlanRoute.FromPln($"""
            <?xml version="1.0" encoding="UTF-8"?>
            <SimBase.Document Type="AceXML" version="1,0"><FlightPlan.FlightPlan>
            <FPType>IFR</FPType><CruisingAlt>35000</CruisingAlt><DepartureID>SBGR</DepartureID><DestinationID>KMIA</DestinationID>
            {Point("SBGR", "Airport", "S23° 26' 8.00\",W46° 28' 23.00\",+002461.00", "<RunwayNumberFP>10</RunwayNumberFP><RunwayDesignatorFP>LEFT</RunwayDesignatorFP>")}
            {Point("SIDPT", "Intersection", "S23° 0' 0.00\",W46° 0' 0.00\",+010000.00", "<DepartureFP>UKBE1A</DepartureFP>")}
            {Point("ABC", "VOR", "S22° 30' 0.00\",W46° 15' 0.00\",+035000.00")}
            {Point("DEF", "Intersection", "S20° 0' 0.00\",W48° 0' 0.00\",+035000.00", "<ATCAirway>UZ6</ATCAirway>")}
            {Point("STARP", "Intersection", "N25° 0' 0.00\",W80° 0' 0.00\",+010000.00", "<ArrivalFP>CSTAL</ArrivalFP>")}
            {Point("KMIA", "Airport", "N25° 47' 36.00\",W80° 17' 26.00\",+000008.00", "<RunwayNumberFP>9</RunwayNumberFP>")}
            </FlightPlan.FlightPlan></SimBase.Document>
            """.Replace("\\\"", "\"").Trim());
        Assert.Equal(["ABC", "DEF"], route.Legs.Select(l => l.Ident));
        Assert.Equal("UZ6", route.Legs[1].Airway);
        Assert.Equal(-22.5, route.Legs[0].Lat, 6);
        Assert.Equal(-46.25, route.Legs[0].Lon, 6);
        Assert.Equal(("10L", "09"), (route.DepartureRunway, route.ArrivalRunway));
        Assert.Equal(35000, route.CruiseFt);
    }

    [Theory]
    [InlineData("not xml")]
    [InlineData("<a/>")]
    [InlineData("<S><FlightPlan.FlightPlan><DepartureID>LTBA</DepartureID></FlightPlan.FlightPlan></S>")]
    public void A_bad_plan_file_is_refused(string xml) => Assert.Throws<FormatException>(() => PlanRoute.FromPln(xml));

    private static HttpRequestMessage Get(ConnectorServer s, string? origin = "coui://html_ui", string? host = null)
    {
        var m = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{s.Port}/plan?v=1.0.0");
        if (origin is not null) m.Headers.Add("Origin", origin);
        if (host is not null) m.Headers.Host = host;
        return m;
    }

    private static async Task<JsonElement> Poll(ConnectorServer s) =>
        JsonDocument.Parse(await (await Http.SendAsync(Get(s))).Content.ReadAsStringAsync()).RootElement;

    private static Task<HttpResponseMessage> Report(ConnectorServer s, string id) => Http.PostAsync($"http://127.0.0.1:{s.Port}/result",
        new StringContent($$"""{"id":"{{id}}","tablet":"loaded","avionics":"sent","atc":"loaded","unknown":["XXX"],"error":""}""", Encoding.UTF8, "text/plain"));

    [Fact]
    public async Task The_tablet_gets_a_plan_once_and_its_report_comes_back()
    {
        using var server = new ConnectorServer(0);
        Assert.True(server.Start());
        var done = new TaskCompletionSource<(PlanRoute, PlanResult)>();
        server.Finished += (route, result) => done.TrySetResult((route, result));
        Assert.False(server.TabletConnected);

        Assert.Equal(JsonValueKind.Null, (await Poll(server)).GetProperty("plan").ValueKind);
        Assert.True(server.TabletConnected);

        server.Offer(Route("LTBA", "LTBJ"));
        var old = (await Poll(server)).GetProperty("id").GetString()!;
        server.Offer(Route()); // the pilot changed their mind
        var sent = await Poll(server);
        Assert.Equal("LTAC", sent.GetProperty("plan").GetProperty("arrival").GetString());
        Assert.Equal("YAA", sent.GetProperty("plan").GetProperty("legs")[0].GetProperty("ident").GetString());
        Assert.Equal(JsonValueKind.Null, (await Poll(server)).GetProperty("plan").ValueKind); // not twice

        await Report(server, old);
        Assert.False(done.Task.IsCompleted);
        await Report(server, sent.GetProperty("id").GetString()!);
        var (route, result) = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("LTAC", route.Arrival);
        Assert.Equal(("loaded", "sent", "loaded"), (result.Tablet, result.Avionics, result.Atc));
        Assert.Equal(["XXX"], result.Unknown);
    }

    [Fact]
    public async Task Websites_get_nothing()
    {
        using var server = new ConnectorServer(0);
        server.Start();
        server.Offer(Route());
        Assert.Equal(HttpStatusCode.Forbidden, (await Http.SendAsync(Get(server, "https://example.com"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Http.SendAsync(Get(server, null, "example.com"))).StatusCode);
        var ok = await Http.SendAsync(Get(server));
        Assert.Equal("coui://html_ui", ok.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("LTAC", await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public void A_second_kilicfly_does_not_crash_on_the_port()
    {
        using var first = new ConnectorServer(0);
        first.Start();
        using var second = new ConnectorServer(first.Port);
        Assert.False(second.Start());
    }

    [Fact]
    public void Installs_where_the_sims_settings_point()
    {
        var packages = Path.Combine(_dir, "My Packages");
        Directory.CreateDirectory(Path.Combine(packages, "Community"));
        var cfg = Path.Combine(_dir, "UserCfg.opt");
        File.WriteAllText(cfg, $"{{Graphics\r\n}}\r\n\r\nInstalledPackagesPath \"{packages}\"\r\n");
        string[] settings = [Path.Combine(_dir, "missing", "UserCfg.opt"), cfg];
        Assert.Equal(Path.Combine(packages, "Community"), ConnectorPackage.FindCommunityFolder(settings));
        Directory.CreateDirectory(Path.Combine(packages, "Community2024"));
        var community = ConnectorPackage.FindCommunityFolder(settings)!;
        Assert.Equal(Path.Combine(packages, "Community2024"), community);
        Assert.Null(ConnectorPackage.FindCommunityFolder(settings[..1]));

        Assert.Null(ConnectorPackage.InstalledVersion(community));
        ConnectorPackage.Install(community);
        Assert.Matches(@"^\d+\.\d+\.\d+$", ConnectorPackage.Version);
        Assert.Equal(ConnectorPackage.Version, ConnectorPackage.InstalledVersion(community));

        // MSFS ignores files that layout.json doesn't list with the right size.
        var root = Path.Combine(community, ConnectorPackage.FolderName);
        var listed = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "layout.json"))).RootElement.GetProperty("content").EnumerateArray()
            .ToDictionary(e => e.GetProperty("path").GetString()!, e => e.GetProperty("size").GetInt64());
        var onDisk = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) is not ("layout.json" or "manifest.json"))
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), f => new FileInfo(f).Length);
        Assert.Equal(onDisk.OrderBy(x => x.Key), listed.OrderBy(x => x.Key));

        ConnectorPackage.Uninstall(community);
        Assert.Null(ConnectorPackage.InstalledVersion(community));
    }
}
