namespace KilicFly.Core;

public static class Geo
{
    private const double EarthRadiusNm = 3440.065;

    /// <summary>
    /// Position of a point relative to the segment A to B, in feet: cross-track (sideways from the line)
    /// and along-track (from A towards B). Flat-earth approximation, accurate over runway distances.
    /// </summary>
    public static (double CrossFt, double AlongFt, double LengthFt) RelativeToSegmentFt(
        double latA, double lonA, double latB, double lonB, double lat, double lon)
    {
        const double FtPerDegLat = 364_567.2; // 60 nm x 6076.12 ft
        var k = Math.Cos(latA * Math.PI / 180) * FtPerDegLat;
        double bx = (lonB - lonA) * k, by = (latB - latA) * FtPerDegLat;
        double px = (lon - lonA) * k, py = (lat - latA) * FtPerDegLat;
        var len = Math.Sqrt(bx * bx + by * by);
        if (len < 1) return (Math.Sqrt(px * px + py * py), 0, 0);
        return (Math.Abs(px * by - py * bx) / len, (px * bx + py * by) / len, len);
    }

    /// <summary>Initial true bearing from A to B in degrees, 0-360.</summary>
    public static double BearingDeg(double latA, double lonA, double latB, double lonB)
    {
        static double Rad(double d) => d * Math.PI / 180.0;
        var y = Math.Sin(Rad(lonB - lonA)) * Math.Cos(Rad(latB));
        var x = Math.Cos(Rad(latA)) * Math.Sin(Rad(latB)) - Math.Sin(Rad(latA)) * Math.Cos(Rad(latB)) * Math.Cos(Rad(lonB - lonA));
        return (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
    }

    /// <summary>Smallest difference between two headings, 0-180.</summary>
    public static double HeadingDiff(double a, double b) => Math.Abs((a - b + 540) % 360 - 180);

    /// <summary>Great-circle distance in nautical miles (haversine).</summary>
    public static double DistanceNm(double lat1, double lon1, double lat2, double lon2)
    {
        static double Rad(double d) => d * Math.PI / 180.0;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * EarthRadiusNm * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }
}
