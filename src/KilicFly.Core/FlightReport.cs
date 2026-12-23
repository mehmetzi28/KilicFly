namespace KilicFly.Core;

public sealed record AirportRef(string Icao, double Lat, double Lon);

/// <summary>A runway centreline from threshold to threshold (OurAirports le_/he_ ends).</summary>
public sealed record RunwayRef(string Name, double LeLat, double LeLon, double HeLat, double HeLon, double WidthFt)
{
    /// <summary>True when the aircraft sits on the runway surface (plus a margin) and points along it.</summary>
    public bool Contains(double lat, double lon, double headingTrue, double maxHeadingDiff = 25)
    {
        var (cross, along, len) = Geo.RelativeToSegmentFt(LeLat, LeLon, HeLat, HeLon, lat, lon);
        if (cross > Math.Max(WidthFt, 100) / 2 + 60 || along < -300 || along > len + 300) return false;
        var bearing = Geo.BearingDeg(LeLat, LeLon, HeLat, HeLon);
        return Geo.HeadingDiff(headingTrue, bearing) <= maxHeadingDiff ||
               Geo.HeadingDiff(headingTrue, (bearing + 180) % 360) <= maxHeadingDiff;
    }
}

/// <summary>What the player accepted: where from, where to, and how long loading takes.</summary>
public sealed record FlightPlan(
    AirportRef Departure,
    AirportRef Arrival,
    double ExpectedPayloadLbs,
    TimeSpan BoardingTime,
    TimeSpan UnloadingTime,
    DateTime? DeadlineUtc = null,
    IReadOnlyList<RunwayRef>? DepartureRunways = null,
    Mission? Mission = null);

public sealed record PhaseChange(FlightPhase From, FlightPhase To, DateTime TimeUtc);

public sealed record FlightEvent(DateTime TimeUtc, string Kind, string Detail);

/// <summary>Everything measured during one flight. Filled in by <see cref="FlightTracker"/>.</summary>
public sealed class FlightReport
{
    public string DepartureIcao { get; set; } = "";
    public string PlannedArrivalIcao { get; set; } = "";
    public string? ActualArrivalIcao { get; set; }
    public string AircraftTitle { get; set; } = "";

    public DateTime? BlockOffUtc { get; set; }
    public DateTime? TakeoffUtc { get; set; }
    public DateTime? LandingUtc { get; set; }
    public DateTime? BlockOnUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }

    public double FuelAtBlockOffLbs { get; set; }
    public double FuelAtBlockOnLbs { get; set; }
    public double FuelUsedLbs => Math.Max(0, FuelAtBlockOffLbs - FuelAtBlockOnLbs);
    /// <summary>True when the sim reported no fuel burn at all: unlimited fuel, or a SimVar the aircraft does not drive.</summary>
    public bool FuelNotTracked => AirMinutes > 2 && FuelUsedLbs < 0.1;
    public double PayloadAtBlockOffLbs { get; set; }
    /// <summary>KilicFly loaded the job, but the sim or the aircraft threw the load out again. Not the pilot's fault, so it costs no points.</summary>
    public bool LoadResetBySim { get; set; }
    public double DistanceFlownNm { get; set; }

    public double? LandingVsFpm { get; set; }       // negative = descending; from the last airborne sample
    public double? SimTouchdownFpm { get; set; }    // the sim's own PLANE TOUCHDOWN NORMAL VELOCITY, for comparison
    public double? LandingG { get; set; }
    public double MaxG { get; set; } = 1.0;
    public double MinG { get; set; } = 1.0;
    public int Bounces { get; set; }
    public int TouchAndGos { get; set; }

    public double OverspeedSeconds { get; set; }
    public double StallSeconds { get; set; }
    public double MaxSimRate { get; set; } = 1.0;
    public bool SlewOrTeleport { get; set; }
    public bool LeftBeforeBoardingComplete { get; set; }
    public bool Diverted { get; set; }
    public bool Crashed { get; set; }

    /// <summary>A mission's stops: how many there are, those done, and the seconds the current one has been held for.</summary>
    public int StopsTotal { get; set; }
    public List<StopResult> StopsDone { get; set; } = [];
    public double StopSeconds { get; set; }

    /// <summary>
    /// True when the load reached its destination: finished there, and not by slewing or teleporting. A mission also
    /// needs everything done that was asked for in the air.
    /// </summary>
    public bool Delivered(FlightPhase finalPhase) =>
        finalPhase == FlightPhase.Completed && !Diverted && !SlewOrTeleport && StopsDone.Count >= StopsTotal;

    /// <summary>Minutes between block-off and block-on (and between takeoff and landing) when the flight stood still because the sim or KilicFly was closed.</summary>
    public double LostBlockMinutes { get; set; }
    public double LostAirMinutes { get; set; }

    /// <summary>Minutes flown up to now, without the time the flight stood still. 0 before takeoff.</summary>
    public double MinutesSinceTakeoff(DateTime utc) => TakeoffUtc is { } off ? Math.Max(0, (utc - off).TotalMinutes - LostAirMinutes) : 0;

    public double AirMinutes => TakeoffUtc is { } t && LandingUtc is { } l ? Math.Max(0, (l - t).TotalMinutes - LostAirMinutes) : 0;
    public double BlockMinutes => BlockOffUtc is { } o && BlockOnUtc is { } n ? Math.Max(0, (n - o).TotalMinutes - LostBlockMinutes) : 0;
}
