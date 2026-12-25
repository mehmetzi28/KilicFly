namespace KilicFly.Core;

/// <summary>
/// Turns a stream of telemetry samples into flight phases and a <see cref="FlightReport"/>.
/// Feed it every sample (ideally every sim frame) through <see cref="Update"/>. It has no
/// SimConnect or UI dependency, so every rule can be unit-tested with synthetic samples.
/// </summary>
public sealed class FlightTracker
{
    private readonly FlightPlan _plan;
    private readonly FlightRules _rules;

    private Telemetry? _last;
    private TimeSpan _boarded;
    private TimeSpan _unloaded;
    private bool _boardingComplete;
    private DateTime? _liftoffCandidate;      // first airborne sample during the takeoff roll
    private FlightPhase _airCandidate;        // debounced climb/cruise/descent switch
    private DateTime _airCandidateSince;
    private DateTime? _touchdownUtc;          // first contact of the current landing
    private DateTime? _bounceLiftoffUtc;      // left the ground again during rollout
    private double _simTouchdownMaxFps;
    private DateTime _lastTrackPoint = DateTime.MinValue;
    private bool _fuelWarned;
    private double _gSmooth = 1.0;
    private DateTime? _flippedSince;
    private MissionTracker? _mission;
    private readonly CourseWatch _course;

    public FlightTracker(FlightPlan plan, FlightRules? rules = null)
    {
        _plan = plan;
        _rules = rules ?? new FlightRules();
        _course = new CourseWatch(plan.Arrival);
        Report.DepartureIcao = plan.Departure.Icao;
        Report.PlannedArrivalIcao = plan.Arrival.Icao;
        Report.StopsTotal = plan.Mission?.Stops.Count ?? 0;
        FollowMission();
    }

    private void FollowMission() => _mission = _plan.Mission is { } m ? new MissionTracker(m, Report) : null;

    public FlightPhase Phase { get; private set; } = FlightPhase.Preflight;
    public FlightReport Report { get; private set; } = new();
    public TimeSpan BoardingRemaining => _boardingComplete ? TimeSpan.Zero : _plan.BoardingTime - _boarded;
    public TimeSpan UnloadingRemaining => _plan.UnloadingTime - _unloaded;

    /// <summary>One line telling the player what the tracker is waiting for. Show it in the UI.</summary>
    public string WaitingFor => Interrupted ? WaitingToResume : Phase switch
    {
        FlightPhase.Preflight => $"Park at {_plan.Departure.Icao} and set the parking brake to start boarding",
        FlightPhase.Boarding when !_boardingComplete => $"Boarding: {Fmt(BoardingRemaining)} left, stay parked",
        FlightPhase.Boarding => "Boarding complete: release the brake and taxi",
        FlightPhase.TaxiOut => "Taxi to the runway and take off",
        FlightPhase.TakeoffRoll => "Taking off",
        FlightPhase.Climb or FlightPhase.Cruise or FlightPhase.Descent => _mission is null ? $"Fly to {_plan.Arrival.Icao}"
            : _last is { } now && _mission.Guidance(now) is { } next ? next : $"All done: land at {_plan.Arrival.Icao}",
        FlightPhase.Rollout => "Slow below 30 kt",
        FlightPhase.TaxiIn when _last is { } strip && _mission?.OnTheWay(strip) == true =>
            _mission.Guidance(strip) ?? $"All unloaded: take off and land back at {_plan.Arrival.Icao}",
        FlightPhase.TaxiIn => _last is { } l && l.AnyEngineRunning
            ? "Park, set the parking brake and shut down all engines"
            : "Stop and set the parking brake",
        FlightPhase.Unloading => $"Unloading: {Fmt(UnloadingRemaining)} left, stay parked",
        _ => Phase.ToString(),
    };

    private static string Fmt(TimeSpan t) => t < TimeSpan.Zero ? "0:00" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    public event Action<PhaseChange>? PhaseChanged;
    public event Action<FlightEvent>? EventLogged;
    public event Action<Telemetry>? TrackPoint;
    /// <summary>A stop of the mission was done.</summary>
    public event Action<StopResult>? StopDone;

    // ---------------- interruptions: the sim or KilicFly was closed ----------------

    /// <summary>True while the flight is on hold until the aircraft is back where it was.</summary>
    public bool Interrupted { get; private set; }

    /// <summary>When the last sample before the interruption came in.</summary>
    public DateTime StoppedUtc { get; private set; }

    /// <summary>
    /// Set when the sim itself was started again since <see cref="StoppedUtc"/>, or the pilot left to its menus. If not, only
    /// KilicFly was away and the aircraft may have flown on, or even landed.
    /// </summary>
    public bool SimRestarted { get; set; }

    /// <summary>The difficulty's rules, so that the touchdown message rates a landing like the result will.</summary>
    public ScoringRules Rating { get; set; } = ScoringRules.Normal;

    /// <summary>Raised when an interrupted flight carries on. The argument is the time it stood still.</summary>
    public event Action<TimeSpan>? Resumed;

    public void Interrupt(DateTime utc)
    {
        if (Phase.IsFinal() || Interrupted) return;
        Interrupted = true;
        StoppedUtc = _last?.TimeUtc ?? utc;
    }

    public TrackerState Save(DateTime utc) =>
        new(Phase, Report, _last, Interrupted ? StoppedUtc : _last?.TimeUtc ?? utc, _touchdownUtc, _fuelWarned, SimRestarted);

    /// <summary>A tracker that is on hold where the saved one stopped.</summary>
    public static FlightTracker Restore(FlightPlan plan, TrackerState s, FlightRules? rules = null)
    {
        var tracker = Saved(plan, s, rules);
        tracker.FollowMission(); // it goes on with the saved report
        return tracker;
    }

    private static FlightTracker Saved(FlightPlan plan, TrackerState s, FlightRules? rules) => new(plan, rules)
    {
        Phase = s.Phase,
        Report = s.Report,
        _last = s.Last,
        _touchdownUtc = s.TouchdownUtc,
        _fuelWarned = s.FuelWarned,
        Interrupted = !s.Phase.IsFinal(),
        StoppedUtc = s.StoppedUtc,
        SimRestarted = s.SimRestarted,
    };

    private string WaitingToResume => Phase switch
    {
        <= FlightPhase.Boarding => $"Flight saved: park at {_plan.Departure.Icao} in the sim to carry on",
        FlightPhase.TaxiOut or FlightPhase.TakeoffRoll => $"Flight saved: load the aircraft at {_plan.Departure.Icao} and press Start over",
        FlightPhase.Climb or FlightPhase.Cruise or FlightPhase.Descent =>
            $"Flight saved: put the aircraft in the air within {_rules.ResumeRadiusNm:F0} nm of where you were{Where}, or load it at {_plan.Departure.Icao} and press Start over",
        _ => "Flight saved: load the aircraft where it landed to carry on",
    };

    private string Where => _last is { } l
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" ({l.Lat:F2}, {l.Lon:F2}, {l.AltitudeFt:F0} ft)") : "";

    /// <summary>Whether the aircraft can start this flight again from the beginning.</summary>
    public bool CanStartOver(in Telemetry t) => Interrupted && t.OnGround && At(_plan.Departure, t);

    /// <summary>Carries on when the aircraft is back in a place that fits the flight. False = keep waiting.</summary>
    private bool TryResume(in Telemetry t)
    {
        var gap = t.TimeUtc > StoppedUtc ? t.TimeUtc - StoppedUtc : TimeSpan.Zero;
        if (Phase <= FlightPhase.Boarding || _last is not { } prev)
        {
            _boarded = TimeSpan.Zero; // still at the gate: just board again
            _boardingComplete = false;
            Carry(t, gap);
            SetPhase(FlightPhase.Preflight, t.TimeUtc);
            return true;
        }

        if (t.InSimMenu) return false;
        var nm = Geo.DistanceNm(prev.Lat, prev.Lon, t.Lat, t.Lon);
        // The flight went on without KilicFly: count the time the distance took, not the time the sim was paused.
        var flown = TimeSpan.Zero;
        var landedUnseen = false;
        if (!SimRestarted)
        {
            if (nm > 0.5 + _rules.TeleportKts * gap.TotalHours) return false;
            if (t.OnGround && !At(_plan.Arrival, t) && At(_plan.Departure, t) && Phase.IsAirborne()) return false; // reloaded at the start
            landedUnseen = t.OnGround && (Phase.IsAirborne() ||
                Phase is FlightPhase.TaxiOut or FlightPhase.TakeoffRoll && At(_plan.Arrival, t) && !At(_plan.Departure, t));
            if (nm > 0.5) flown = TimeSpan.FromHours(Math.Min(gap.TotalHours, nm / Math.Max(60, prev.GroundSpeedKts)));
        }
        else if (Phase.IsAirborne())
        {
            landedUnseen = t.OnGround && At(_plan.Arrival, t) && !At(_plan.Departure, t) && nm <= _rules.ResumeLandedNm;
            if (!landedUnseen && (t.OnGround || nm > _rules.ResumeRadiusNm)) return false;
        }
        else if (Phase is FlightPhase.TaxiOut or FlightPhase.TakeoffRoll) return false; // nothing flown yet: start over
        else if (!t.OnGround || nm > _rules.AirportRadiusNm) return false;

        // The tanks are often filled differently in the new session: only fuel burned on this flight may count.
        var aloft = Report.TakeoffUtc is { } off && Report.LandingUtc is null ? (prev.TimeUtc - off).TotalHours - Report.LostAirMinutes / 60 : 0;
        var rate = aloft > 0.01 ? Math.Max(0, Report.FuelAtBlockOffLbs - prev.FuelLbs) / aloft : double.MaxValue;
        var burned = flown > TimeSpan.Zero ? Math.Clamp(prev.FuelLbs - t.FuelLbs, 0, rate * flown.TotalHours * 1.5) : 0;
        var refuelled = t.FuelLbs + burned - prev.FuelLbs;
        Report.FuelAtBlockOffLbs += refuelled;
        if (Report.BlockOnUtc is not null) Report.FuelAtBlockOnLbs += refuelled;

        var lost = gap - flown;
        if (Report.BlockOnUtc is null) Report.LostBlockMinutes += lost.TotalMinutes;
        if (Report.TakeoffUtc is not null && Report.LandingUtc is null) Report.LostAirMinutes += lost.TotalMinutes;
        if (flown > TimeSpan.Zero) Report.DistanceFlownNm += nm;

        Carry(t, lost);
        if (landedUnseen)
        {
            Report.TakeoffUtc ??= prev.TimeUtc;
            Report.LandingUtc = t.TimeUtc;
            Log(t.TimeUtc, "touchdown", "Landed while KilicFly was closed: the landing is not rated");
            SetPhase(FlightPhase.TaxiIn, t.TimeUtc);
        }
        return true;
    }

    private void Carry(in Telemetry t, TimeSpan lost)
    {
        Interrupted = false;
        SimRestarted = false;
        _last = t; // the jump from the old position is not a teleport
        _liftoffCandidate = null;
        _bounceLiftoffUtc = null;
        _flippedSince = null;
        _gSmooth = 1.0;
        _airCandidate = Phase;
        _airCandidateSince = t.TimeUtc;
        Log(t.TimeUtc, "resumed", "Flight resumed");
        Resumed?.Invoke(lost);
    }

    public void Update(in Telemetry t)
    {
        if (Phase.IsFinal()) return;
        if (Interrupted && !TryResume(t)) return;
        if (LeftToMenu(t))
        {
            Interrupt(t.TimeUtc);
            SimRestarted = true; // the next flight in the sim is a fresh one
            return;
        }

        var dt = _last is { } prev && t.TimeUtc > prev.TimeUtc ? t.TimeUtc - prev.TimeUtc : TimeSpan.Zero;
        Monitor(t, dt);
        if (Phase.IsFinal()) { _last = t; return; }

        switch (Phase)
        {
            case FlightPhase.Preflight: Preflight(t); break;
            case FlightPhase.Boarding: Boarding(t, dt); break;
            case FlightPhase.TaxiOut: TaxiOut(t); break;
            case FlightPhase.TakeoffRoll: TakeoffRoll(t); break;
            case FlightPhase.Climb or FlightPhase.Cruise or FlightPhase.Descent: Airborne(t, dt); break;
            case FlightPhase.Rollout: Rollout(t); break;
            case FlightPhase.TaxiIn: TaxiIn(t, dt); break;
            case FlightPhase.Unloading: Unloading(t, dt); break;
        }

        _last = t;
    }

    /// <summary>Quitting to the sim's menu puts the aircraft far away in one step. That is an interruption, not a teleport.</summary>
    private bool LeftToMenu(in Telemetry t) =>
        Phase >= FlightPhase.TaxiOut && t.InSimMenu && _last is { InSimMenu: false } prev && Geo.DistanceNm(prev.Lat, prev.Lon, t.Lat, t.Lon) > 5;

    /// <summary>Call when the sim raises its "Crashed" system event.</summary>
    public void OnCrash(DateTime utc)
    {
        // Before boarding the flight hasn't begun: a crash while still flying to the gate is not this flight's.
        if (Phase.IsFinal() || Phase == FlightPhase.Preflight || Interrupted) return;
        Report.Crashed = true;
        StopFuelCount();
        Log(utc, "crash", "Aircraft crashed");
        SetPhase(FlightPhase.Crashed, utc);
    }

    public void Abort(DateTime utc, string reason)
    {
        if (Phase.IsFinal()) return;
        StopFuelCount();
        Log(utc, "abort", reason);
        SetPhase(FlightPhase.Aborted, utc);
    }

    /// <summary>A flight that ends before parking has no block-on fuel: use what is left now, or the whole tank counts as burned.</summary>
    private void StopFuelCount()
    {
        if (Phase is >= FlightPhase.TaxiOut and <= FlightPhase.TaxiIn && _last is { } last) Report.FuelAtBlockOnLbs = last.FuelLbs;
    }

    // ---------------- continuous monitoring (every phase) ----------------

    private void Monitor(in Telemetry t, TimeSpan dt)
    {
        // The aircraft can still be swapped in the sim until it leaves the gate.
        if (string.IsNullOrEmpty(Report.AircraftTitle) || Phase is FlightPhase.Preflight or FlightPhase.Boarding)
            Report.AircraftTitle = t.AircraftTitle;
        // Time acceleration only counts once you've left the gate: speeding up the wait while parked changes nothing.
        if (Phase is >= FlightPhase.TaxiOut and <= FlightPhase.TaxiIn)
            Report.MaxSimRate = Math.Max(Report.MaxSimRate, t.SimRate);

        if (_last is { } prev && dt > TimeSpan.Zero)
        {
            var nm = Geo.DistanceNm(prev.Lat, prev.Lon, t.Lat, t.Lon);
            var impliedKts = nm / dt.TotalHours;
            var plausibleKts = Math.Max(_rules.TeleportKts, t.GroundSpeedKts * Math.Max(1, t.SimRate) * 2);
            // Repositioning before block-off (moving to the gate, or to the airport you jumped to) is fine.
            var jumped = nm > 0.5 && impliedKts > plausibleKts;
            if (jumped && !Report.SlewOrTeleport && Phase >= FlightPhase.TaxiOut)
            {
                Report.SlewOrTeleport = true;
                Log(t.TimeUtc, "penalty", $"Position jumped {nm:F1} nm in {dt.TotalSeconds:F1} s (slew or teleport)");
            }

            if (!jumped && Phase is >= FlightPhase.TaxiOut and <= FlightPhase.TaxiIn)
                Report.DistanceFlownNm += nm;

            if (Phase.IsAirborne() || Phase is FlightPhase.TakeoffRoll or FlightPhase.Rollout)
            {
                // No samples arrive while the sim is paused, so a long gap says nothing about how long a warning was on.
                var warned = Math.Min(dt.TotalSeconds, _rules.MaxWarningGap.TotalSeconds);
                if (t.Overspeed) Report.OverspeedSeconds += warned;
                // The horn sounding in the flare (or right at rotation) is normal technique, not a stall.
                if (t.StallWarning && !t.OnGround && t.AltAglFt > _rules.StallIgnoreBelowAglFt) Report.StallSeconds += warned;
                // Score sustained load only, in the air: single-frame G spikes (runway bumps, gear contact,
                // sim glitches) are filtered by a ~0.3 s exponential average. Landing G is measured separately.
                var a = 1 - Math.Exp(-dt.TotalSeconds / 0.3);
                _gSmooth += (t.GForce - _gSmooth) * a;
                if (!t.OnGround)
                {
                    Report.MaxG = Math.Max(Report.MaxG, _gSmooth);
                    Report.MinG = Math.Min(Report.MinG, _gSmooth);
                }
            }
        }

        // An aircraft lying on its side or upside down has crashed, even when the sim's crash
        // detection is off and no "Crashed" event comes. Ground-only, so aerobatics don't count.
        var flipped = t.OnGround && (Math.Abs(t.BankDeg) > _rules.FlippedBankDeg || Math.Abs(t.PitchDeg) > _rules.FlippedPitchDeg);
        if (!flipped) _flippedSince = null;
        else if ((_flippedSince ??= t.TimeUtc) <= t.TimeUtc - _rules.FlippedConfirm && Phase is not FlightPhase.Preflight)
        {
            Report.Crashed = true;
            StopFuelCount();
            Log(t.TimeUtc, "crash", $"Aircraft flipped over (bank {t.BankDeg:F0}\u00b0, pitch {t.PitchDeg:F0}\u00b0)");
            SetPhase(FlightPhase.Crashed, t.TimeUtc);
            return;
        }

        if (Phase is not FlightPhase.Preflight and not FlightPhase.Boarding &&
            t.TimeUtc - _lastTrackPoint >= _rules.TrackInterval)
        {
            _lastTrackPoint = t.TimeUtc;
            TrackPoint?.Invoke(t);
        }
    }

    // ---------------- phase handlers ----------------

    private void Preflight(in Telemetry t)
    {
        if (t.OnGround && t.GroundSpeedKts < _rules.StationaryKts && t.ParkingBrake && At(_plan.Departure, t))
        {
            Log(t.TimeUtc, "boarding", $"Boarding started at {_plan.Departure.Icao}");
            SetPhase(FlightPhase.Boarding, t.TimeUtc);
        }
    }

    private void Boarding(in Telemetry t, TimeSpan dt)
    {
        if (!t.OnGround || !At(_plan.Departure, t))
        {
            _boarded = TimeSpan.Zero; // moved away (or teleported): start over
            _boardingComplete = false;
            SetPhase(FlightPhase.Preflight, t.TimeUtc);
            return;
        }

        // Loading progresses while the aircraft stands still. The brake was needed to start boarding,
        // but releasing it afterwards (chocks in, as many airliner procedures do) does not pause it.
        if (t.GroundSpeedKts < _rules.StationaryKts)
            _boarded += dt;

        if (!_boardingComplete && _boarded >= _plan.BoardingTime)
        {
            _boardingComplete = true;
            Log(t.TimeUtc, "boarding", "Boarding complete, cleared to taxi");
        }

        if (!t.ParkingBrake && t.GroundSpeedKts > _rules.TaxiStartKts)
        {
            if (!_boardingComplete)
            {
                Report.LeftBeforeBoardingComplete = true;
                Log(t.TimeUtc, "penalty", "Taxied before boarding was complete");
            }
            Report.BlockOffUtc = t.TimeUtc;
            Report.FuelAtBlockOffLbs = t.FuelLbs;
            Report.PayloadAtBlockOffLbs = t.PayloadLbs;
            SetPhase(FlightPhase.TaxiOut, t.TimeUtc);
        }
    }

    private void TaxiOut(in Telemetry t)
    {
        // Light aircraft into a headwind can lift off below the takeoff-roll ground speed.
        if (!t.OnGround || (t.GroundSpeedKts >= _rules.TakeoffRollKts && OnDepartureRunway(t)))
            SetPhase(FlightPhase.TakeoffRoll, t.TimeUtc);
    }

    private void TakeoffRoll(in Telemetry t)
    {
        if (t.OnGround)
        {
            _liftoffCandidate = null; // a skip off the runway does not count as liftoff
            if (t.GroundSpeedKts < _rules.RejectedTakeoffKts)
            {
                Log(t.TimeUtc, "rejected_takeoff", "Takeoff rejected");
                SetPhase(FlightPhase.TaxiOut, t.TimeUtc);
            }
            return;
        }

        _liftoffCandidate ??= t.TimeUtc;
        if (t.TimeUtc - _liftoffCandidate >= _rules.LiftoffConfirm && t.AltAglFt > _rules.LiftoffAglFt)
        {
            Report.TakeoffUtc ??= _liftoffCandidate;
            Log(t.TimeUtc, "takeoff", $"Airborne from {_plan.Departure.Icao}");
            _airCandidate = FlightPhase.Climb;
            _airCandidateSince = t.TimeUtc;
            SetPhase(FlightPhase.Climb, t.TimeUtc);
        }
    }

    private void StopsFinished(IReadOnlyList<StopResult>? stops, DateTime utc)
    {
        foreach (var s in stops ?? [])
        {
            Log(utc, "mission", s.Note);
            StopDone?.Invoke(s);
        }
    }

    private void Airborne(in Telemetry t, TimeSpan dt)
    {
        if (t.OnGround)
        {
            Touchdown(t);
            return;
        }

        // Pausing the sim sends no samples, so a long gap is not time spent on the mission.
        StopsFinished(_mission?.Update(t, dt < _rules.MaxWarningGap ? dt : _rules.MaxWarningGap), t.TimeUtc);

        // Two minutes airborne with exactly the block-off fuel means the sim is not burning fuel.
        if (!_fuelWarned && Report.TakeoffUtc is { } up && t.TimeUtc - up >= TimeSpan.FromMinutes(2) &&
            Math.Abs(t.FuelLbs - Report.FuelAtBlockOffLbs) < 0.01)
        {
            _fuelWarned = true;
            Log(t.TimeUtc, "warning", "No fuel burn detected: is fuel consumption (unlimited fuel) turned off in the sim's assistance settings?");
        }

        // Missions wander about on purpose.
        if (_mission is null && _course.Check(t))
            Log(t.TimeUtc, "warning", $"\u26a0 You are flying toward 0\u00b0 N, 0\u00b0 E, not {_plan.Arrival.Icao}. The next waypoint in the aircraft's flight plan has probably lost its position: delete it or fly direct to the one after it.");

        var wanted = t.VerticalSpeedFpm > _rules.ClimbFpm ? FlightPhase.Climb
                   : t.VerticalSpeedFpm < -_rules.ClimbFpm ? FlightPhase.Descent
                   : FlightPhase.Cruise;

        if (wanted != _airCandidate)
        {
            _airCandidate = wanted;
            _airCandidateSince = t.TimeUtc;
        }
        else if (wanted != Phase && t.TimeUtc - _airCandidateSince >= _rules.AirPhaseDebounce)
        {
            SetPhase(wanted, t.TimeUtc);
        }
    }

    private void Touchdown(in Telemetry t)
    {
        // The last airborne sample is the descent rate at contact. At sim-frame rate it is ~16 ms old.
        // Take the worse of it and the contact sample, because some aircraft report VS ~0 on the contact frame.
        var lastAir = _last ?? t;
        var vs = Math.Min(lastAir.VerticalSpeedFpm, t.VerticalSpeedFpm);

        Report.LandingUtc = t.TimeUtc;
        Report.LandingVsFpm = Math.Round(vs, 0);
        Report.LandingG = t.GForce;
        _touchdownUtc = t.TimeUtc;
        _bounceLiftoffUtc = null;
        _simTouchdownMaxFps = Math.Abs(t.TouchdownNormalVelocityFps);
        Report.SimTouchdownFpm = null;

        Log(t.TimeUtc, "touchdown", $"Touchdown at {vs:F0} fpm, {Scorer.Classify(vs * Rating.LandingFactor)}");
        StopsFinished(_mission?.Landed(), t.TimeUtc);
        SetPhase(FlightPhase.Rollout, t.TimeUtc);
    }

    private void Rollout(in Telemetry t)
    {
        var sinceTouchdown = t.TimeUtc - (_touchdownUtc ?? t.TimeUtc);

        if (sinceTouchdown <= _rules.LandingGWindow)
            Report.LandingG = Math.Max(Report.LandingG ?? t.GForce, t.GForce);

        // The sim's own touchdown velocity is only meaningful right at contact: on the ground it keeps
        // being refreshed by small gear contacts and decays to ~0. Keep the peak of the first second.
        if (sinceTouchdown <= TimeSpan.FromSeconds(1))
        {
            _simTouchdownMaxFps = Math.Max(_simTouchdownMaxFps, Math.Abs(t.TouchdownNormalVelocityFps));
            if (_simTouchdownMaxFps * 60 >= 1)
                Report.SimTouchdownFpm = Math.Round(-_simTouchdownMaxFps * 60, 0);
        }

        if (!t.OnGround)
        {
            _bounceLiftoffUtc ??= t.TimeUtc;
            if (t.AltAglFt > _rules.TouchAndGoAglFt)
            {
                Report.TouchAndGos++;
                ForgetLanding();
                Log(t.TimeUtc, "touch_and_go", "Touch-and-go");
                _airCandidate = FlightPhase.Climb;
                _airCandidateSince = t.TimeUtc;
                SetPhase(FlightPhase.Climb, t.TimeUtc);
            }
            return;
        }

        if (_bounceLiftoffUtc is { } up)
        {
            if (t.TimeUtc - up >= _rules.BounceMinAir)
            {
                Report.Bounces++;
                Log(t.TimeUtc, "bounce", $"Bounce #{Report.Bounces}");

                // Coming down harder than the first contact is the landing that counts.
                var vs = Math.Round(Math.Min((_last ?? t).VerticalSpeedFpm, t.VerticalSpeedFpm), 0);
                if (vs < Report.LandingVsFpm)
                {
                    Report.LandingVsFpm = vs;
                    Report.SimTouchdownFpm = null;
                    _touchdownUtc = t.TimeUtc;
                    _simTouchdownMaxFps = Math.Abs(t.TouchdownNormalVelocityFps);
                    Log(t.TimeUtc, "touchdown", $"Harder touchdown after the bounce at {vs:F0} fpm, {Scorer.Classify(vs * Rating.LandingFactor)}");
                }
            }
            _bounceLiftoffUtc = null;
        }

        if (t.GroundSpeedKts < _rules.RolloutEndKts)
            SetPhase(FlightPhase.TaxiIn, t.TimeUtc);
    }

    /// <summary>Airborne again: the flight isn't over, and the landing that counts is still to come.</summary>
    private void ForgetLanding()
    {
        Report.LandingUtc = null;
        Report.LandingVsFpm = null;
        Report.LandingG = null;
        Report.SimTouchdownFpm = null;
    }

    private void TaxiIn(in Telemetry t, TimeSpan dt)
    {
        if (!t.OnGround && t.AltAglFt > _rules.TouchAndGoAglFt)
        {
            Log(t.TimeUtc, "departed_again", "Took off again after landing");
            ForgetLanding();
            _airCandidate = FlightPhase.Climb;
            _airCandidateSince = t.TimeUtc;
            SetPhase(FlightPhase.Climb, t.TimeUtc);
            return;
        }

        StopsFinished(_mission?.Ground(t, dt < _rules.MaxWarningGap ? dt : _rules.MaxWarningGap, t.GroundSpeedKts < _rules.StationaryKts), t.TimeUtc);
        if (_mission?.OnTheWay(t) == true) return;

        if (t.OnGround && t.GroundSpeedKts < _rules.StationaryKts && t.ParkingBrake && !t.AnyEngineRunning)
        {
            Report.BlockOnUtc = t.TimeUtc;
            Report.FuelAtBlockOnLbs = t.FuelLbs;
            if (At(_plan.Arrival, t))
            {
                Report.ActualArrivalIcao = _plan.Arrival.Icao;
                Report.Diverted = false;
            }
            else
            {
                Report.ActualArrivalIcao = null; // resolved to the nearest airport by the caller (needs the DB)
                Report.Diverted = true;
                Log(t.TimeUtc, "diverted", $"Parked away from {_plan.Arrival.Icao}");
            }
            SetPhase(FlightPhase.Unloading, t.TimeUtc);
        }
    }

    private void Unloading(in Telemetry t, TimeSpan dt)
    {
        if (t.GroundSpeedKts > _rules.TaxiStartKts)
        {
            _unloaded = TimeSpan.Zero;
            Report.BlockOnUtc = null; // not parked after all
            Report.Diverted = false;
            Report.ActualArrivalIcao = null;
            SetPhase(FlightPhase.TaxiIn, t.TimeUtc);
            return;
        }

        // Same rule as boarding: standing still is enough once unloading has started.
        // (Requiring the brake here left flights stuck when the brake was released after shutdown.)
        if (t.GroundSpeedKts < _rules.StationaryKts) _unloaded += dt;

        if (_unloaded >= _plan.UnloadingTime)
        {
            Report.CompletedUtc = t.TimeUtc;
            Log(t.TimeUtc, "completed", Report.Diverted ? "Flight ended at a diversion airport" : $"Arrived at {_plan.Arrival.Icao}");
            SetPhase(FlightPhase.Completed, t.TimeUtc);
        }
    }

    // ---------------- helpers ----------------

    /// <summary>Fast taxiing is not a takeoff: when runway data exists, the roll must be on a runway.</summary>
    private bool OnDepartureRunway(in Telemetry t)
    {
        var runways = _plan.DepartureRunways;
        if (runways is null || runways.Count == 0) return true; // no data: fall back to speed only
        foreach (var r in runways)
            if (r.Contains(t.Lat, t.Lon, t.HeadingTrue)) return true;
        return false;
    }

    private bool At(AirportRef apt, in Telemetry t) =>
        Geo.DistanceNm(apt.Lat, apt.Lon, t.Lat, t.Lon) <= _rules.AirportRadiusNm;

    private void SetPhase(FlightPhase next, DateTime utc)
    {
        if (next == Phase) return;
        var from = Phase;
        Phase = next;
        PhaseChanged?.Invoke(new PhaseChange(from, next, utc));
    }

    private void Log(DateTime utc, string kind, string detail) =>
        EventLogged?.Invoke(new FlightEvent(utc, kind, detail));
}
