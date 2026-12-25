namespace KilicFly.Core;

/// <summary>
/// Notices an aircraft that follows a waypoint without a position. MSFS and some aircraft put such a point at
/// 0 north, 0 east, in the sea off Africa, and the autopilot flies there without a word.
/// </summary>
public sealed class CourseWatch(AirportRef arrival)
{
    private const double StepNm = 5;
    private const int StepsNeeded = 4;
    /// <summary>The autopilot follows the line this closely. A course that only happens to point that way rarely does.</summary>
    private const double SameCourseDeg = 0.5;
    /// <summary>When the destination lies in about the same direction, the course is right.</summary>
    private const double OffCourseDeg = 30;

    private (double Lat, double Lon)? _from;
    private int _steps;
    private bool _warned;

    /// <summary>Feed it every airborne sample. True once, when the aircraft has flown straight at 0,0 for 20 nm.</summary>
    public bool Check(in Telemetry t)
    {
        if (_warned) return false;
        if (_from is not { } a) { _from = (t.Lat, t.Lon); return false; }
        var nm = Geo.DistanceNm(a.Lat, a.Lon, t.Lat, t.Lon);
        if (nm < StepNm) return false;
        _from = (t.Lat, t.Lon);

        var toZero = Geo.BearingDeg(a.Lat, a.Lon, 0, 0);
        var suspicious = nm < 2 * StepNm // a longer step is a jump or a gap: it says nothing about the course
            && Geo.HeadingDiff(Geo.BearingDeg(a.Lat, a.Lon, t.Lat, t.Lon), toZero) <= SameCourseDeg
            && Geo.HeadingDiff(Geo.BearingDeg(a.Lat, a.Lon, arrival.Lat, arrival.Lon), toZero) > OffCourseDeg;
        _steps = suspicious ? _steps + 1 : 0;
        return _warned = _steps >= StepsNeeded;
    }
}
