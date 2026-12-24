namespace KilicFly.Core;

/// <summary>An airport drawn on the job board's route map.</summary>
public sealed record MapSpot(string Icao, double Lat, double Lon);

/// <summary>
/// The part of the world the route map shows: a flat projection true to scale at its centre, in screen units.
/// </summary>
public sealed record RouteMapView(double Lat, double Lon, double PxPerDeg, double Width, double Height)
{
    private const double MinSpanNm = 40;
    private readonly double _lonScale = PxPerDeg * Math.Max(0.05, Math.Cos(Lat * Math.PI / 180));

    public double PxPerNm => PxPerDeg / 60;
    public double DegWide => Width / _lonScale;
    public double DegHigh => Height / PxPerDeg;

    /// <summary>Screen position; longitudes take the short way round from the centre.</summary>
    public (double X, double Y) Project(double lat, double lon) => ProjectUnwrapped(lat, Lon + WrapLon(lon - Lon));

    /// <summary>Screen position without wrapping the longitude (for shapes that must stay in one piece).</summary>
    public (double X, double Y) ProjectUnwrapped(double lat, double lon) =>
        (Width / 2 + (lon - Lon) * _lonScale, Height / 2 - (lat - Lat) * PxPerDeg);

    /// <summary>The place at a screen position.</summary>
    public (double Lat, double Lon) PlaceAt(double x, double y) =>
        (Lat + (Height / 2 - y) / PxPerDeg, WrapLon(Lon + (x - Width / 2) / _lonScale));

    /// <summary>This view moved (and zoomed to <paramref name="pxPerDeg"/>) so a place sits at a screen position, as far as the map goes.</summary>
    public RouteMapView WithPlaceAt(double lat, double lon, double x, double y, double? pxPerDeg = null)
    {
        // Out to the whole world, in to about 20 nm across, where the coastlines get coarse; never past the poles.
        var farthest = Math.Max(Width / 360, Height / 170);
        var scale = Math.Clamp(pxPerDeg ?? PxPerDeg, farthest, Math.Max(farthest, Math.Min(Width, Height) / (20.0 / 60)));
        var room = Math.Max(0, 84 - Height / scale / 2);
        var centre = Math.Clamp(lat + (y - Height / 2) / scale, -room, room);
        var moved = new RouteMapView(centre, 0, scale, Width, Height);
        return new RouteMapView(centre, WrapLon(lon - (x - Width / 2) / moved._lonScale), scale, Width, Height);
    }

    /// <summary>Zooms by a factor; what is at the given screen position stays there.</summary>
    public RouteMapView Zoomed(double factor, double x, double y)
    {
        var (lat, lon) = PlaceAt(x, y);
        return WithPlaceAt(lat, lon, x, y, PxPerDeg * factor);
    }

    /// <summary>The same centre and scale in a window of another size.</summary>
    public RouteMapView Resized(double width, double height) => new(Lat, Lon, PxPerDeg, width, height);

    /// <summary>True when a place is inside the window.</summary>
    public bool Shows(MapSpot s)
    {
        var (x, y) = Project(s.Lat, s.Lon);
        return x >= 0 && x <= Width && y >= 0 && y <= Height;
    }

    /// <summary>A longitude difference as -180 to 180.</summary>
    public static double WrapLon(double d) => d - 360 * Math.Floor((d + 180) / 360);

    /// <summary>
    /// Shows the origin and every spot, with <paramref name="pad"/> screen units around them. When that makes the chosen
    /// route shorter than <paramref name="minRoutePx"/>, it zooms in on that route instead.
    /// </summary>
    public static RouteMapView Fit(MapSpot origin, IEnumerable<MapSpot> spots, MapSpot? chosen, double width, double height,
        double pad = 60, double minRoutePx = 70)
    {
        var view = Around(origin, spots, width, height, pad);
        if (chosen is null) return view;
        var (x1, y1) = view.Project(origin.Lat, origin.Lon);
        var (x2, y2) = view.Project(chosen.Lat, chosen.Lon);
        return Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1)) >= minRoutePx
            ? view : Around(origin, [chosen], width, height, pad);
    }

    private static RouteMapView Around(MapSpot origin, IEnumerable<MapSpot> spots, double width, double height, double pad)
    {
        double west = 0, east = 0, south = origin.Lat, north = origin.Lat;
        foreach (var s in spots)
        {
            var d = WrapLon(s.Lon - origin.Lon);
            west = Math.Min(west, d);
            east = Math.Max(east, d);
            south = Math.Min(south, s.Lat);
            north = Math.Max(north, s.Lat);
        }
        var lat = (south + north) / 2;
        var cos = Math.Max(0.05, Math.Cos(lat * Math.PI / 180));
        var w = Math.Max(40, width - 2 * pad);
        var h = Math.Max(40, height - 2 * pad);
        var perDeg = Math.Min(w / Math.Max((east - west) * cos, 1e-6), h / Math.Max(north - south, 1e-6));
        perDeg = Math.Min(perDeg, Math.Min(w, h) / (MinSpanNm / 60));
        return new RouteMapView(lat, WrapLon(origin.Lon + (west + east) / 2), perDeg, width, height);
    }

    /// <summary>Distance between range rings: the smallest round number that keeps them at least <paramref name="minPx"/> apart.</summary>
    public int RingStepNm(double minPx = 75)
    {
        int[] steps = [5, 10, 25, 50, 100, 250, 500, 1000, 2500];
        return steps.FirstOrDefault(s => s * PxPerNm >= minPx, steps[^1]);
    }

    /// <summary>The point <paramref name="nm"/> away on a true bearing.</summary>
    public static (double Lat, double Lon) Destination(double lat, double lon, double bearingDeg, double nm)
    {
        const double Rad = Math.PI / 180;
        var d = nm / 3440.065;
        var b = bearingDeg * Rad;
        var lat2 = Math.Asin(Math.Clamp(Math.Sin(lat * Rad) * Math.Cos(d) + Math.Cos(lat * Rad) * Math.Sin(d) * Math.Cos(b), -1, 1));
        var dLon = Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(lat * Rad), Math.Cos(d) - Math.Sin(lat * Rad) * Math.Sin(lat2));
        return (lat2 / Rad, WrapLon(lon + dLon / Rad));
    }

    /// <summary>Points along the shortest route, both ends included.</summary>
    public static IReadOnlyList<(double Lat, double Lon)> GreatCircle(double lat1, double lon1, double lat2, double lon2, int parts = 48)
    {
        var nm = Geo.DistanceNm(lat1, lon1, lat2, lon2);
        var course = Geo.BearingDeg(lat1, lon1, lat2, lon2);
        var points = new List<(double, double)>(parts + 1) { (lat1, lon1) };
        for (var i = 1; i < parts; i++) points.Add(Destination(lat1, lon1, course, nm * i / parts));
        points.Add((lat2, lon2));
        return points;
    }

    /// <summary>
    /// A line past these places for a flat map that ends at the 180th meridian: each leg follows the shortest route,
    /// and a line that crosses that meridian is cut there instead of running back across the whole map.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>> MapLine(IReadOnlyList<(double Lat, double Lon)> places)
    {
        var points = places.Take(1).ToList();
        for (var i = 1; i < places.Count; i++)
        {
            var (from, to) = (places[i - 1], places[i]);
            var parts = Math.Clamp((int)(Geo.DistanceNm(from.Lat, from.Lon, to.Lat, to.Lon) / 50), 1, 96);
            points.AddRange(GreatCircle(from.Lat, from.Lon, to.Lat, to.Lon, parts).Skip(1));
        }
        return CutAt180(points);
    }

    /// <summary>The same points, in a new piece wherever they step over the 180th meridian.</summary>
    public static IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>> CutAt180(IReadOnlyList<(double Lat, double Lon)> points)
    {
        var pieces = new List<IReadOnlyList<(double Lat, double Lon)>>();
        var piece = new List<(double Lat, double Lon)>();
        foreach (var p in points)
        {
            if (piece.Count > 0 && Math.Abs(p.Lon - piece[^1].Lon) > 180)
            {
                var last = piece[^1];
                var edge = last.Lon > 0 ? 180.0 : -180.0;
                var step = p.Lon + 2 * edge - last.Lon; // degrees to the next point, going over the edge
                var lat = step == 0 ? last.Lat : last.Lat + (p.Lat - last.Lat) * (edge - last.Lon) / step;
                piece.Add((lat, edge));
                pieces.Add(piece);
                piece = [(lat, -edge)];
            }
            piece.Add(p);
        }
        if (piece.Count > 0) pieces.Add(piece);
        return pieces;
    }
}
