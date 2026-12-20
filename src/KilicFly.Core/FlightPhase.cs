namespace KilicFly.Core;

public enum FlightPhase
{
    Preflight,    // waiting at the gate: on ground at departure, brake set, stationary
    Boarding,     // loading timer runs while parked
    TaxiOut,      // brake released and moving (block-off)
    TakeoffRoll,  // ground speed above takeoff-roll threshold
    Climb,
    Cruise,
    Descent,
    Rollout,      // touchdown captured, decelerating on the runway
    TaxiIn,
    Unloading,    // parked, brake set, engines off: unloading timer runs
    Completed,
    Crashed,
    Aborted,
}

public static class FlightPhaseExtensions
{
    public static bool IsAirborne(this FlightPhase p) => p is FlightPhase.Climb or FlightPhase.Cruise or FlightPhase.Descent;
    public static bool IsFinal(this FlightPhase p) => p is FlightPhase.Completed or FlightPhase.Crashed or FlightPhase.Aborted;
}
