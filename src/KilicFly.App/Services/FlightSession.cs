using KilicFly.Core;
using KilicFly.Data;
using KilicFly.Sim;

namespace KilicFly.App.Services;

/// <summary>The aircraft a flight is flown in, as far as the economy is concerned.</summary>
public sealed record FlightAircraft(long Id, string Registration, AircraftType Type, bool Rented);

public sealed record FlightOutcome(FlightReport Report, ScoreResult Score, FlightPhase Phase,
    FlightAircraft? Aircraft, IReadOnlyList<Charge> Charges, double ConditionLoss, FailurePlan? Failure)
{
    /// <summary>The logbook entry of this flight.</summary>
    public long FlightId { get; init; }
}

/// <summary>
/// Owns the SimConnect link and the flight in progress. All tracker work happens on the
/// SimConnect worker thread; every event here is raised on that thread, so the UI must marshal.
/// </summary>
public sealed class FlightSession : IDisposable
{
    private readonly Database _db;
    private readonly FlightLogRepository _logbook;
    private readonly SimConnectClient _sim = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private FlightTracker? _tracker;
    private FlightPlan? _plan;
    private long _flightId, _pilotId;
    private int _reward, _xpReward;
    private FlightAircraft? _aircraft;
    private FailurePlan? _failure;
    private bool _failureActive;
    private double _fuelPriceFactor = 1;
    private GameMode _mode = GameModes.Normal;
    private bool _finished;

    public FlightSession(Database db)
    {
        _db = db;
        _logbook = new FlightLogRepository(db);

        _sim.Connected += name => ConnectionChanged?.Invoke(true, name);
        _sim.Disconnected += () => ConnectionChanged?.Invoke(false, "");
        _sim.Log += m => Message?.Invoke($"[sim] {m}");
        _sim.Crashed += () => { lock (_gate) _tracker?.OnCrash(DateTime.UtcNow); };
        _sim.TelemetryReceived += OnTelemetry;
        _sim.LoadoutApplied += m => Message?.Invoke(m);
    }

    /// <summary>Writes a job's payload (and fuel) into the aircraft. False when the sim isn't connected.</summary>
    public bool ApplyLoadout(LoadoutRequest request) => _sim.ApplyLoadout(request);

    public event Action<bool, string>? ConnectionChanged;
    public event Action<Telemetry>? TelemetryReceived;
    public event Action<string>? Message;
    public event Action<PhaseChange>? PhaseChanged;
    public event Action<FlightOutcome>? Finished;

    public bool FlightActive { get { lock (_gate) return _tracker is not null && !_finished; } }

    public string? WaitingFor { get { lock (_gate) return _finished ? null : _tracker?.WaitingFor; } }

    public FlightPhase? Phase { get { lock (_gate) return _tracker?.Phase; } }

    public void Start() => _ = _sim.RunAsync(_cts.Token);

    public bool SimConnected => _sim.IsConnected;
    public DateTime LastSimExceptionUtc => _sim.LastExceptionUtc;

    /// <summary>Asks MSFS to load a flight plan file. False when the sim isn't connected.</summary>
    public bool LoadFlightPlan(string path) => _sim.LoadFlightPlan(path);

    public void BeginFlight(long pilotId, FlightPlan plan, int reward, int xpReward, long? jobId = null, FlightAircraft? aircraft = null,
        FailurePlan? failure = null, double fuelPriceFactor = 1, GameMode? mode = null)
    {
        lock (_gate)
        {
            _mode = mode ?? GameModes.Normal;
            _aircraft = aircraft;
            _failure = failure;
            _failureActive = false;
            _fuelPriceFactor = fuelPriceFactor;
            _plan = plan;
            _pilotId = pilotId;
            _reward = reward;
            _xpReward = xpReward;
            _finished = false;
            _flightId = _logbook.Start(pilotId, jobId, aircraft?.Id, plan, simVersion: "unknown");

            var tracker = new FlightTracker(plan);
            var flightId = _flightId;
            tracker.PhaseChanged += c =>
            {
                _logbook.AddEvent(flightId, new FlightEvent(c.TimeUtc, "phase", $"{c.From} -> {c.To}"));
                PhaseChanged?.Invoke(c);
            };
            tracker.EventLogged += e =>
            {
                _logbook.AddEvent(flightId, e);
                Message?.Invoke(e.Detail);
            };
            tracker.TrackPoint += t => _logbook.AddTrackPoint(flightId, t);
            _tracker = tracker;
        }
        Message?.Invoke($"Flight {plan.Departure.Icao} \u2192 {plan.Arrival.Icao} started. Park at {plan.Departure.Icao} with the parking brake set.");
    }

    public void AbortFlight()
    {
        lock (_gate)
        {
            if (_tracker is null || _finished) return;
            _tracker.Abort(DateTime.UtcNow, "Cancelled by the pilot");
            Complete(_tracker, null);
        }
    }

    private void OnTelemetry(Telemetry t)
    {
        try
        {
            lock (_gate)
            {
                if (_tracker is { } tr && !_finished)
                {
                    tr.Update(t);
                    MaybeTriggerFailure(tr, t);
                    if (tr.Phase.IsFinal()) Complete(tr, t);
                }
            }
            TelemetryReceived?.Invoke(t);
        }
        catch (Exception ex)
        {
            // An exception here would end the SimConnect loop silently: log it once and keep going.
            if (!_workerErrorLogged)
            {
                _workerErrorLogged = true;
                App.Log("SimConnect thread", ex);
                Message?.Invoke($"Error while tracking: {ex.Message} (details in {App.CrashLogPath})");
            }
        }
    }

    private bool _workerErrorLogged;

    // Called with _gate held.
    private void MaybeTriggerFailure(FlightTracker tr, Telemetry t)
    {
        if (_failure is not { } f || _failureActive || !tr.Phase.IsAirborne() || tr.Report.TakeoffUtc is not { } off) return;
        if ((t.TimeUtc - off).TotalMinutes < f.AfterAirMinutes) return;
        _failureActive = true;
        _sim.ToggleFailure(f.Kind);
        var e = new FlightEvent(t.TimeUtc, "failure", $"FAILURE: {f.Name}. Fly the aircraft, then land at the destination or divert.");
        _logbook.AddEvent(_flightId, e);
        Message?.Invoke(e.Detail);
    }

    // Called with _gate held.
    private void Complete(FlightTracker tr, Telemetry? last)
    {
        _finished = true;
        var r = tr.Report;
        if (r.Diverted && last is { } t) r.ActualArrivalIcao = _db.NearestAirport(t.Lat, t.Lon)?.Icao;
        var score = tr.Phase == FlightPhase.Aborted
            ? new ScoreResult(0, 0, 0, 0, [new ScoreLine("Flight cancelled", -100)])
            : Scorer.Score(r, _plan!, _reward, _xpReward, _mode.Rules);
        var charges = new List<Charge>();
        double loss = 0;
        if (_aircraft is { } ac)
        {
            charges.AddRange(GameModes.ScaleCosts(HangarRules.FlightCharges(r, tr.Phase, ac.Type, ac.Rented, _fuelPriceFactor), _mode));
            loss = ac.Rented ? 0 : Math.Min(100, HangarRules.ConditionLoss(r, tr.Phase) * (tr.Phase == FlightPhase.Crashed ? 1 : _mode.WearFactor));
        }
        // Landing fee where you actually landed (also after a diversion), for aircraft in your economy.
        if (_aircraft is { } landed && tr.Phase == FlightPhase.Completed && r.ActualArrivalIcao is { } where &&
            LandingFees.Fee(_db.AirportType(where), landed.Type) is var fee and > 0)
            charges.AddRange(GameModes.ScaleCosts([new Charge("landing_fee", fee, $"Landing fee at {where}")], _mode));
        FailurePlan? failure = null;
        if (_failureActive && _failure is { } f)
        {
            _sim.ToggleFailure(f.Kind); // repair it in the sim
            failure = f;
            if (Failures.Reward(f, tr.Phase, r.Diverted, score.Payout) is { } bonus) charges.Add(bonus);
        }
        _logbook.Finish(_flightId, _pilotId, r, score, tr.Phase, _aircraft?.Id, loss, charges);
        Finished?.Invoke(new FlightOutcome(r, score, tr.Phase, _aircraft, charges, loss, failure) { FlightId = _flightId });
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
