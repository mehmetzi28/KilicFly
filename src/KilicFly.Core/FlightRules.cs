namespace KilicFly.Core;

/// <summary>Every threshold the state machine uses, in one place so they can be tuned or loaded from settings.</summary>
public sealed record FlightRules
{
    public double AirportRadiusNm { get; init; } = 3.0;      // "at the airport" if within this of its reference point
    public double StationaryKts { get; init; } = 1.0;
    public double TaxiStartKts { get; init; } = 3.0;
    public double TakeoffRollKts { get; init; } = 40.0;      // on ground and faster than this = takeoff roll
    public double RejectedTakeoffKts { get; init; } = 30.0;  // back below this on the ground = rejected takeoff
    public TimeSpan LiftoffConfirm { get; init; } = TimeSpan.FromSeconds(2); // airborne this long...
    public double LiftoffAglFt { get; init; } = 15.0;        // ...and above this height = takeoff
    public double ClimbFpm { get; init; } = 300.0;           // |VS| below this = cruise
    public TimeSpan AirPhaseDebounce { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan LandingGWindow { get; init; } = TimeSpan.FromSeconds(2); // peak G measured this long after touchdown
    public TimeSpan BounceMinAir { get; init; } = TimeSpan.FromSeconds(0.5); // airborne this long after touchdown = bounce
    public double TouchAndGoAglFt { get; init; } = 100.0;    // climbing above this after touchdown = touch-and-go
    public double RolloutEndKts { get; init; } = 30.0;
    public double StallIgnoreBelowAglFt { get; init; } = 100.0; // stall horn in the flare is not scored
    public double TeleportKts { get; init; } = 1200.0;       // implied speed between samples above this = slew/teleport
    public TimeSpan MaxWarningGap { get; init; } = TimeSpan.FromSeconds(1); // longest gap between samples scored as overspeed or stall
    public double ResumeRadiusNm { get; init; } = 25.0;      // after a sim restart, back in the air this close = same flight
    public double ResumeLandedNm { get; init; } = 10.0;      // after a sim restart, parked at the destination counts if you were this close
    public TimeSpan TrackInterval { get; init; } = TimeSpan.FromSeconds(10);
    public double FlippedBankDeg { get; init; } = 60;        // on the ground and banked past this = on its side or inverted
    public double FlippedPitchDeg { get; init; } = 45;       // on the ground and pitched past this = nosed over
    public TimeSpan FlippedConfirm { get; init; } = TimeSpan.FromSeconds(2);
}
