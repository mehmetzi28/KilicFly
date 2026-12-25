using KilicFly.Core;
using KilicFly.Data;
using KilicFly.Sim;

namespace KilicFly.App.Services;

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
    private DateTime _startedUtc;
    private FlightContext _context = new([], [], "", "", null);
    private LoadKeeper? _keeper; // watches the load KilicFly put on board; null when the pilot loads the aircraft
    private DateTime _nextSaveUtc;
    private Telemetry? _latest;
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);

    public FlightSession(Database db)
    {
        _db = db;
        _logbook = new FlightLogRepository(db);

        _sim.Connected += name =>
        {
            lock (_gate)
                if (_tracker is { Interrupted: true } tr && !_finished) tr.SimRestarted |= SimStartedAfter(tr.StoppedUtc);
            ConnectionChanged?.Invoke(true, name);
        };
        _sim.Disconnected += () =>
        {
            lock (_gate)
            {
                _latest = null;
                if (_tracker is { } tr && !_finished)
                {
                    tr.Interrupt(DateTime.UtcNow);
                    SaveFlight();
                    Message?.Invoke("The connection to MSFS was lost. Your flight is saved: start MSFS again to carry on.");
                }
            }
            ConnectionChanged?.Invoke(false, "");
        };
        _sim.Log += m => Message?.Invoke($"[sim] {m}");
        _sim.Crashed += () => { lock (_gate) _tracker?.OnCrash(DateTime.UtcNow); };
        _sim.TelemetryReceived += OnTelemetry;
        _sim.LoadoutApplied += m =>
        {
            // In the logbook too, so that it can be seen later when the load went in.
            lock (_gate)
                if (_tracker is not null && !_finished)
                    try { _logbook.AddEvent(_flightId, new FlightEvent(DateTime.UtcNow, "loadout", m)); }
                    catch (Exception ex) { App.Log("Logging the loadout", ex); } // must not end the SimConnect loop
            Message?.Invoke(m);
        };
    }

    /// <summary>Writes a job's payload (and fuel) into the aircraft. False when the sim isn't connected.</summary>
    public bool ApplyLoadout(LoadoutRequest request) => _sim.ApplyLoadout(request);

    public event Action<bool, string>? ConnectionChanged;
    public event Action<Telemetry>? TelemetryReceived;
    public event Action<string>? Message;
    public event Action<PhaseChange>? PhaseChanged;
    public event Action<FlightOutcome>? Finished;
    /// <summary>An interrupted flight carries on; arg: its deadline, moved by the time it stood still.</summary>
    public event Action<DateTime?>? Resumed;

    /// <summary>A stop of the mission in progress was done.</summary>
    public event Action<StopResult>? StopDone;

    /// <summary>True while a flight waits for the aircraft to be back where it was.</summary>
    public bool Interrupted { get { lock (_gate) return !_finished && _tracker is { Interrupted: true }; } }

    public bool FlightActive { get { lock (_gate) return _tracker is not null && !_finished; } }

    public string? WaitingFor { get { lock (_gate) return _finished ? null : _tracker?.WaitingFor; } }

    public FlightPhase? Phase { get { lock (_gate) return _tracker?.Phase; } }

    public void Start() => _sim.RunAsync(_cts.Token).ContinueWith(t =>
    {
        // Such as a missing or damaged SimConnect.dll: without this line the app would just say "Waiting for MSFS" forever.
        App.Log("SimConnect", t.Exception);
        Message?.Invoke($"The link to MSFS stopped: {t.Exception!.GetBaseException().Message} Restart KilicFly; if it happens again, run install.cmd.");
    }, TaskContinuationOptions.OnlyOnFaulted);

    public bool SimConnected => _sim.IsConnected;
    public DateTime LastSimExceptionUtc => _sim.LastExceptionUtc;

    /// <summary>Asks MSFS to load a flight plan file. False when the sim isn't connected.</summary>
    public bool LoadFlightPlan(string path) => _sim.LoadFlightPlan(path);

    public void BeginFlight(long pilotId, FlightPlan plan, int reward, int xpReward, long? jobId = null, FlightAircraft? aircraft = null,
        FailurePlan? failure = null, double fuelPriceFactor = 1, GameMode? mode = null, FlightContext? context = null)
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
            _startedUtc = DateTime.UtcNow;
            _context = context ?? new([], [], "", "", null);
            _flightId = _logbook.Start(pilotId, jobId, aircraft?.Id, plan, simVersion: "unknown");
            Track(new FlightTracker(plan));
            SaveFlight();
        }
        Message?.Invoke($"{(plan.Mission is null ? $"Flight {plan.Departure.Icao} \u2192 {plan.Arrival.Icao}" : $"Mission from {plan.Departure.Icao}")} started. Park at {plan.Departure.Icao} with the parking brake set.");
    }

    /// <summary>Puts the flight that was in progress when KilicFly closed back on hold, until the sim shows the aircraft again.</summary>
    public void Restore(FlightSave save, GameMode mode)
    {
        lock (_gate)
        {
            _mode = mode;
            _aircraft = save.Aircraft;
            _failure = save.Failure;
            _failureActive = save.FailureActive;
            _fuelPriceFactor = save.FuelPriceFactor;
            _plan = save.Plan;
            _pilotId = save.PilotId;
            _reward = save.Reward;
            _xpReward = save.Xp;
            _finished = false;
            _startedUtc = save.StartedUtc;
            _context = save.Context;
            _flightId = save.FlightId;
            Track(FlightTracker.Restore(save.Plan, save.Tracker));
        }
    }

    /// <summary>Begins the interrupted flight again from the gate, with a full time limit. Null when the aircraft isn't at the departure.</summary>
    public LoadoutStart? StartOver()
    {
        lock (_gate)
        {
            if (_finished || _plan is not { } plan || _tracker is not { } old || _latest is not { } t || !old.CanStartOver(t)) return null;
            if (_failureActive && _failure is { } f && !old.SimRestarted) _sim.ToggleFailure(f.Kind); // still broken in the sim: repair it
            _failureActive = false;
            var now = DateTime.UtcNow;
            _plan = plan = plan with { DeadlineUtc = plan.DeadlineUtc + (now - _startedUtc) };
            _startedUtc = now;
            _logbook.ClearTrack(_flightId);
            _logbook.AddEvent(_flightId, new FlightEvent(now, "restarted", "Flight started over"));
            Track(new FlightTracker(plan));
            SaveFlight();
            return new LoadoutStart(_context.Loadout, plan.DeadlineUtc);
        }
    }

    public sealed record LoadoutStart(LoadoutRequest? Loadout, DateTime? DeadlineUtc);

    /// <summary>Gives up an interrupted flight without pay or costs.</summary>
    public void DropFlight()
    {
        lock (_gate)
        {
            if (_tracker is not { Interrupted: true } tr || _finished) return;
            if (_failureActive && _failure is { } f && !tr.SimRestarted) _sim.ToggleFailure(f.Kind);
            _finished = true;
            _logbook.Drop(_flightId);
        }
    }

    // Called with _gate held.
    private void Track(FlightTracker tracker)
    {
        var flightId = _flightId;
        tracker.Rating = _mode.Rules;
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
        tracker.StopDone += s =>
        {
            // The skydivers or the supplies for this strip are gone, and so is their weight.
            if (_plan?.Mission is { } m && _context.Loadout is { } load && m.LoadAfter(load, tracker.Report.StopsDone.Count) is var left && left != load)
            {
                _keeper = left.PayloadLbs > 0 ? new LoadKeeper(left) : null;
                _sim.ApplyLoadout(left);
            }
            StopDone?.Invoke(s);
        };
        tracker.TrackPoint += t => _logbook.AddTrackPoint(flightId, t);
        tracker.Resumed += lost =>
        {
            // A fresh sim session has no failure switched on: let it strike again.
            if (_resumedAfterSimRestart) _failureActive = false;
            _plan = _plan! with { DeadlineUtc = _plan.DeadlineUtc + lost };
            _startedUtc += lost;
            Resumed?.Invoke(_plan.DeadlineUtc);
        };
        _tracker = tracker;
        // What already left the aircraft on a mission must not come back when a flight is restored.
        var aboard = _context.Loadout is { } wanted ? _plan?.Mission?.LoadAfter(wanted, tracker.Report.StopsDone.Count) ?? wanted : null;
        _keeper = aboard is { PayloadLbs: > 0 } ? new LoadKeeper(aboard) : null;
    }

    private bool _resumedAfterSimRestart;

    // Called with _gate held. A failed save must never disturb the flight itself.
    private void SaveFlight()
    {
        if (_finished || _tracker is not { } tr || _plan is not { } plan) return;
        var now = DateTime.UtcNow;
        _nextSaveUtc = now + SaveEvery;
        try
        {
            _logbook.Save(new FlightSave(_flightId, _pilotId, _startedUtc, plan, tr.Save(now), _reward, _xpReward,
                _aircraft, _failure, _failureActive, _fuelPriceFactor, _context), now);
        }
        catch (Exception ex) { App.Log("Saving the flight", ex); }
    }

    /// <summary>Whether MSFS on this PC was started after a moment. False when that can't be told.</summary>
    private static bool SimStartedAfter(DateTime utc)
    {
        foreach (var name in new[] { "FlightSimulator2024", "FlightSimulator" })
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                using (p)
                {
                    try { return p.StartTime.ToUniversalTime() > utc; }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                }
        return false;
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
                _latest = t;
                if (_tracker is { } tr && !_finished)
                {
                    var before = tr.Phase;
                    var wasOnHold = tr.Interrupted;
                    _resumedAfterSimRestart = tr.SimRestarted;
                    tr.Update(t);
                    if (!tr.Phase.IsFinal() && !tr.Interrupted && (tr.Phase != before || DateTime.UtcNow >= _nextSaveUtc)) SaveFlight();
                    if (tr.Interrupted && !wasOnHold)
                    {
                        SaveFlight();
                        Message?.Invoke("You left the flight in MSFS. It is saved here: load it again near where you stopped to carry on.");
                    }
                    KeepLoad(tr, t);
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
    private void KeepLoad(FlightTracker tr, Telemetry t)
    {
        if (_keeper is not { } keeper || tr.Interrupted) return;
        var check = keeper.Check(t, tr.Phase);
        if (check == LoadCheck.Fine) return;
        tr.Report.LoadResetBySim = true;
        var load = keeper.Load;
        var what = load.Pax > 0 ? $"{load.Pax} passengers ({load.PayloadLbs:N0} lb)" : $"{load.PayloadLbs:N0} lb";
        string text;
        if (check == LoadCheck.Reload)
        {
            text = $"The sim shows only {t.PayloadLbs:N0} lb on board. Loading {what} again\u2026";
            _sim.ApplyLoadout(load with { FuelLbs = null }); // never touch the fuel again: some of it may be burned
        }
        else text = $"The aircraft doesn't keep the load KilicFly puts in ({t.PayloadLbs:N0} lb on board now). Enter {what} on the aircraft's own tablet if it has one. It won't cost you points.";
        _logbook.AddEvent(_flightId, new FlightEvent(t.TimeUtc, "payload",
            // The weights as the sim gave them: "0 lb" alone can't tell an empty aircraft from a wrong total or empty weight.
            $"{text} [total {t.TotalWeightLbs:F0}, empty {t.EmptyWeightLbs:F0}, fuel {t.FuelLbs:F0} lb]"));
        Message?.Invoke(text);
    }

    // Called with _gate held.
    private void MaybeTriggerFailure(FlightTracker tr, Telemetry t)
    {
        if (_failure is not { } f || _failureActive || tr.Interrupted || !tr.Phase.IsAirborne() || tr.Report.TakeoffUtc is null) return;
        if (tr.Report.MinutesSinceTakeoff(t.TimeUtc) < f.AfterAirMinutes) return;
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
        lock (_gate) SaveFlight();
        _cts.Cancel();
        _cts.Dispose();
    }
}
