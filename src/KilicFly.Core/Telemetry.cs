namespace KilicFly.Core;

/// <summary>One sample of aircraft state, already converted from SimConnect units.</summary>
public readonly record struct Telemetry(
    DateTime TimeUtc,
    string AircraftTitle,
    double Lat,
    double Lon,
    double AltitudeFt,
    double AltAglFt,
    double HeadingTrue,
    double GroundSpeedKts,
    double IasKts,
    double VerticalSpeedFpm,
    bool OnGround,
    double FuelLbs,
    double TotalWeightLbs,
    double EmptyWeightLbs,
    bool ParkingBrake,
    bool BatteryMaster,
    bool AnyEngineRunning,
    double GForce,
    bool Overspeed,
    bool StallWarning,
    double SimRate,
    double TouchdownNormalVelocityFps,
    double PitchDeg = 0,
    double BankDeg = 0)
{
    /// <summary>Payload estimate: everything that is neither airframe nor fuel (includes the pilot).</summary>
    public double PayloadLbs => Math.Max(0, TotalWeightLbs - EmptyWeightLbs - FuelLbs);

    /// <summary>True at 0 north, 0 east, in the sea off Africa: MSFS keeps the aircraft there while its menus are open.</summary>
    public bool InSimMenu => Math.Abs(Lat) < 0.1 && Math.Abs(Lon) < 0.1;
}
