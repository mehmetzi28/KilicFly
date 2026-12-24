// KilicFly.Probe: a console harness for the SimConnect link and the flight state machine.
//
//   KilicFly.Probe                          live telemetry, once per second
//   KilicFly.Probe import <folder>          load airports.csv + runways.csv (OurAirports) into the DB
//   KilicFly.Probe fly <DEP> <ARR> [lbs]    track and score a flight between two ICAO codes
//   KilicFly.Probe load <lbs> <pax> [fuelLbs]  write a job loadout into the aircraft, then show the weights
//
using KilicFly.Core;
using KilicFly.Data;
using KilicFly.Sim;

var db = new Database();
db.EnsureCreated();

if (args is ["load", var lbsText, var paxText, ..])
{
    var req = new LoadoutRequest(int.Parse(lbsText), int.Parse(paxText), 170, args.Length > 3 ? double.Parse(args[3]) : null);
    var sim = new SimConnectClient();
    using var done = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var sent = false;
    sim.Log += m => Console.WriteLine($"[sim] {m}");
    sim.LoadoutApplied += m => { Console.WriteLine(m); Console.WriteLine("Reading back in 3 s ..."); };
    sim.TelemetryReceived += t =>
    {
        if (!sent && sim.IsConnected) { sent = sim.ApplyLoadout(req); Console.WriteLine($"Connected, aircraft: {t.AircraftTitle}"); }
        else if (sent && DateTime.UtcNow.Second % 3 == 0)
            Console.Write($"\rtotal {t.TotalWeightLbs:N0} lb, empty {t.EmptyWeightLbs:N0} lb, fuel {t.FuelLbs:N0} lb, payload {t.TotalWeightLbs - t.EmptyWeightLbs - t.FuelLbs:N0} lb   ");
    };
    Console.WriteLine("Waiting for MSFS ... (stops after 30 s)");
    try { await sim.RunAsync(done.Token); } catch (OperationCanceledException) { }
    Console.WriteLine();
    return;
}

if (args is ["import", var folder])
{
    Console.WriteLine($"Importing OurAirports CSVs from {folder} into {db.Path} ...");
    var (a, r) = new AirportImporter(db).Import(Path.Combine(folder, "airports.csv"), Path.Combine(folder, "runways.csv"));
    Console.WriteLine($"Done: {a:N0} airports, {r:N0} runways.");
    return;
}

using var cts = new CancellationTokenSource();
// First Ctrl+C asks for a clean stop; a second one ends the process immediately.
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested) return; // let Windows terminate us
    e.Cancel = true;
    Console.WriteLine("\nStopping ... (press Ctrl+C again to force quit)");
    cts.Cancel();
};

var client = new SimConnectClient();
client.Log += m => Console.WriteLine($"[sim] {m}");
client.Connected += name => Console.WriteLine($"[sim] Connected to {name}");
client.Disconnected += () => Console.WriteLine("[sim] Disconnected, waiting for the sim ...");

FlightTracker? tracker = null;
long pilotId = 0, flightId = 0;
var logbook = new FlightLogRepository(db);
FlightPlan? plan = null;

if (args is ["fly", var dep, var arr, ..])
{
    var from = db.FindAirport(dep) ?? Fail($"Unknown airport {dep}. Run 'import' first.");
    var to = db.FindAirport(arr) ?? Fail($"Unknown airport {arr}. Run 'import' first.");
    var payload = args.Length > 3 && double.TryParse(args[3], out var p) ? p : 0;

    plan = new FlightPlan(from, to, payload, BoardingTime: TimeSpan.FromSeconds(60), UnloadingTime: TimeSpan.FromSeconds(60),
        DepartureRunways: db.Runways(from.Icao));
    pilotId = db.EnsurePilot(Environment.UserName, from.Icao);
    flightId = logbook.Start(pilotId, jobId: null, aircraftId: null, plan, simVersion: "unknown");
    tracker = new FlightTracker(plan);

    tracker.PhaseChanged += c =>
    {
        Console.WriteLine($"\n>>> {c.TimeUtc:HH:mm:ss}Z  {c.From} -> {c.To}");
        logbook.AddEvent(flightId, new FlightEvent(c.TimeUtc, "phase", $"{c.From} -> {c.To}"));
    };
    tracker.EventLogged += e => { Console.WriteLine($"    {e.Kind}: {e.Detail}"); logbook.AddEvent(flightId, e); };
    tracker.TrackPoint += t => logbook.AddTrackPoint(flightId, t);
    client.Crashed += () => tracker.OnCrash(DateTime.UtcNow);

    Console.WriteLine($"Flight {from.Icao} -> {to.Icao} ({Geo.DistanceNm(from.Lat, from.Lon, to.Lat, to.Lon):F0} nm).");
    Console.WriteLine("Park at the departure airport with the parking brake set to start boarding.");
}

var lastPrint = DateTime.MinValue;
string? lastHint = null;
var lastHintAt = DateTime.MinValue;
var finished = false;
client.TelemetryReceived += t =>
{
    tracker?.Update(t);

    if (t.TimeUtc - lastPrint >= TimeSpan.FromSeconds(1))
    {
        lastPrint = t.TimeUtc;
        var phase = tracker is null ? "" : $"{tracker.Phase,-11} ";
        Console.Write(
            $"\r{phase}{t.Lat,9:F4} {t.Lon,10:F4}  ALT {t.AltitudeFt,6:F0}ft AGL {t.AltAglFt,6:F0}  " +
            $"GS {t.GroundSpeedKts,3:F0}kt VS {t.VerticalSpeedFpm,5:F0}  {(t.OnGround ? "GND" : "AIR")}  " +
            $"FUEL {t.FuelLbs,6:F0}lb PAY {t.PayloadLbs,5:F0}lb  BRK {(t.ParkingBrake ? 1 : 0)} BAT {(t.BatteryMaster ? 1 : 0)} ENG {(t.AnyEngineRunning ? 1 : 0)}  G {t.GForce:F2}   ");

        // Say what the tracker is waiting for whenever that changes (timers update every 10 s).
        var hint = tracker?.WaitingFor;
        if (hint is not null && (hint != lastHint || t.TimeUtc - lastHintAt >= TimeSpan.FromSeconds(10)))
        {
            lastHint = hint;
            lastHintAt = t.TimeUtc;
            Console.WriteLine($"\n    -> {hint}");
        }
    }

    if (tracker is { Phase: var ph } && ph.IsFinal() && !finished)
    {
        finished = true;
        var r = tracker.Report;
        if (r.Diverted) r.ActualArrivalIcao = db.NearestAirport(t.Lat, t.Lon)?.Icao;
        var score = Scorer.Score(r, plan!, reward: 2_500, xpReward: 100);
        logbook.Finish(flightId, pilotId, r, score, ph);

        Console.WriteLine($"\n\n=== {ph}: {r.DepartureIcao} -> {r.ActualArrivalIcao ?? "?"} ===");
        Console.WriteLine($"Block {r.BlockMinutes:F0} min, air {r.AirMinutes:F0} min, {r.DistanceFlownNm:F0} nm, fuel used {r.FuelUsedLbs:F0} lb");
        var simSays = r.SimTouchdownFpm is { } sv ? $"sim says {sv:F0}" : "sim gave no figure";
        Console.WriteLine($"Landing {r.LandingVsFpm:F0} fpm ({simSays}), {r.LandingG:F2} G, {Wording.Count(r.Bounces, "bounce")}");
        foreach (var line in score.Lines) Console.WriteLine($"  {line.Points,4}  {line.Reason}");
        Console.WriteLine($"Score {score.Score}/100   Payout {score.Payout:N0}   XP {score.Xp}   Wear {score.WearPct}%");
        foreach (var w in score.Warnings) Console.WriteLine($"  ! {w}");
        cts.Cancel();
    }
};

Console.WriteLine("Waiting for MSFS ... (Ctrl+C to quit)");
try { await client.RunAsync(cts.Token); } catch (OperationCanceledException) { }

static AirportRef Fail(string message)
{
    Console.Error.WriteLine(message);
    Environment.Exit(1);
    return null!;
}
