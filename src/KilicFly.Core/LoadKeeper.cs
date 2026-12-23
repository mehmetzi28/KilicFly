namespace KilicFly.Core;

public enum LoadCheck { Fine, Reload, GiveUp }

/// <summary>
/// Watches that the load KilicFly put into the aircraft stays there. MSFS and some airliners reset the payload
/// stations by themselves, for example when their own tablet starts up or the pilot leaves the aircraft to walk around it.
/// Says when to load again, and when to stop trying because the aircraft keeps throwing the load out.
/// </summary>
public sealed class LoadKeeper(LoadoutRequest load)
{
    /// <summary>The same share of the load that <see cref="Scorer"/> lets be missing.</summary>
    public const double MayBeMissing = 0.15;
    public const int MaxTries = 3;
    /// <summary>In the air the weight is only changed above this height: never close to the ground.</summary>
    public const double MinAglFt = 1_000;

    private static readonly TimeSpan Confirm = TimeSpan.FromSeconds(10); // longer than a load takes to arrive
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(60);

    private DateTime? _shortSince, _fineSince;
    private int _tries;
    private bool _gaveUp;

    public LoadoutRequest Load { get; } = load;
    public double ExpectedLbs => Load.PayloadLbs + Load.PilotLbs;

    /// <summary>Feed it every sample. Reload and GiveUp are each returned once per attempt, not on every sample.</summary>
    public LoadCheck Check(in Telemetry t, FlightPhase phase)
    {
        if (Load.PayloadLbs <= 0 || t.InSimMenu || !MayLoad(t, phase))
        {
            _shortSince = _fineSince = null;
            return LoadCheck.Fine;
        }

        if (t.PayloadLbs >= ExpectedLbs * (1 - MayBeMissing))
        {
            _shortSince = null;
            _fineSince ??= t.TimeUtc;
            // It stayed for a while, so a later reset is a new one.
            if (t.TimeUtc - _fineSince >= Settled) { _tries = 0; _gaveUp = false; }
            return LoadCheck.Fine;
        }

        _fineSince = null;
        _shortSince ??= t.TimeUtc;
        if (_gaveUp || t.TimeUtc - _shortSince < Confirm) return LoadCheck.Fine;
        _shortSince = t.TimeUtc; // give the next attempt the same time
        if (_tries >= MaxTries) { _gaveUp = true; return LoadCheck.GiveUp; }
        _tries++;
        return LoadCheck.Reload;
    }

    private static bool MayLoad(in Telemetry t, FlightPhase phase) => phase switch
    {
        FlightPhase.Preflight or FlightPhase.Boarding or FlightPhase.TaxiOut => t.OnGround,
        FlightPhase.Climb or FlightPhase.Cruise or FlightPhase.Descent => !t.OnGround && t.AltAglFt >= MinAglFt,
        _ => false,
    };
}
