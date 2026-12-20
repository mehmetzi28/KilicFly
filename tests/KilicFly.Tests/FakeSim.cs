using KilicFly.Core;

namespace KilicFly.Tests;

/// <summary>A tiny kinematic "sim" that feeds the tracker at 20 Hz.</summary>
internal sealed class FakeSim(FlightTracker tracker)
{
    public const double Dt = 0.05;
    public DateTime T = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    public double Lat = 41.0, Lon = 29.0, AltAgl, Gs, Vs, G = 1.0, Fuel = 300, SimRate = 1;
    public double TotalWeight = 2400, EmptyWeight = 1700; // payload = 2400 - 1700 - 300 = 400 lb
    public bool OnGround = true, Brake = true, Engine = true, Overspeed;
    public int Dir = 1; // +1 north, -1 south
    public bool AutoContact = true; // land when AGL reaches 0
    public double TouchdownFps;     // what the sim reports as PLANE TOUCHDOWN NORMAL VELOCITY
    public double Bank, Pitch;
    public bool BurnFuel = true;

    public FlightTracker Tracker => tracker;

    public void Run(double seconds, Action<FakeSim>? each = null, Func<FakeSim, bool>? until = null)
    {
        for (var i = 0; i < (int)Math.Round(seconds / Dt); i++)
        {
            if (until?.Invoke(this) == true) return;
            each?.Invoke(this);
            Lat += Dir * Gs * Dt / 3600.0 / 60.0;
            if (!OnGround)
            {
                AltAgl += Vs * Dt / 60.0;
                if (AutoContact && AltAgl <= 0)
                {
                    AltAgl = 0;
                    OnGround = true;
                    Vs = 0; // some aircraft report ~0 VS on the contact frame
                    _contactFrames = 3;
                }
            }
            if (Engine && BurnFuel) Fuel -= 0.002;
            T = T.AddSeconds(Dt);
            tracker.Update(Sample());
            if (_contactFrames > 0) _contactFrames--;
        }
    }

    private int _contactFrames;

    public Telemetry Sample() => new(
        T, "Test Cessna", Lat, Lon, AltAgl + 100, AltAgl, 0, Gs, Gs, Vs, OnGround,
        Fuel, TotalWeight - (300 - Fuel), EmptyWeight, Brake, true, Engine, G, Overspeed, false, SimRate,
        // Like MSFS 2024: the value is only meaningful for a few frames after contact, then decays to ~0.
        _contactFrames > 0 ? TouchdownFps : 0.001, Pitch, Bank);

    /// <summary>Gate-to-gate pattern flight that ends back near the start (so arrival == departure coords).</summary>
    public void FlyPattern(double landingVsFpm, Action<FakeSim>? afterTouchdown = null)
    {
        Run(5);                                   // parked, brake set -> Boarding
        Run(61);                                  // boarding completes
        Brake = false; Gs = 10; Run(30);          // taxi out
        Run(6, s => s.Gs = Math.Min(70, s.Gs + 0.4)); // takeoff roll
        OnGround = false; Gs = 80; Vs = 700;
        Run(60);                                  // climb to ~700 ft
        Vs = 0; Gs = 100; Run(60);                // cruise north
        Dir = -1; Run(60);                        // cruise south
        Vs = -500;
        Run(200, s => { if (s.AltAgl < 25) s.Vs = landingVsFpm; }, until: s => s.OnGround); // touchdown
        afterTouchdown?.Invoke(this);
        Run(30, s => s.Gs = Math.Max(8, s.Gs - 0.25)); // rollout -> taxi in
        Run(20);
        Gs = 0; Brake = true; Engine = false;
        Run(65);                                  // unloading -> completed
    }
}
