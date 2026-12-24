using System.IO;
using BruTile.Cache;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling;
using NetTopologySuite.Geometries;
using Color = Mapsui.Styles.Color;
using Brush = Mapsui.Styles.Brush;
using Pen = Mapsui.Styles.Pen;

namespace KilicFly.App.Services;

/// <summary>A point on the map: an airport, a job destination, a track point.</summary>
public readonly record struct MapPoint(double Lat, double Lon);

/// <summary>
/// Owns the Mapsui map: OpenStreetMap tiles (cached on disk), the job board's destinations, the
/// planned route, the flown track and the aircraft. All calls must come from the UI thread.
/// </summary>
public sealed class MapPresenter
{
    private static readonly Color Accent = Color.FromString("#3B9EFF");
    private static readonly Color Good = Color.FromString("#3FCB7E");
    private static readonly Color Warn = Color.FromString("#F2B33D");
    private static readonly Color Ink = Color.FromString("#0F141B");

    private readonly MemoryLayer _jobs = new("Jobs");
    private readonly MemoryLayer _route = new("Route");
    private readonly MemoryLayer _track = new("Track");
    private readonly MemoryLayer _aircraft = new("Aircraft");
    private readonly MemoryLayer _ai = new("Company flights");
    private readonly List<(double Lat, double Lon)> _trackPoints = [];
    private MapPoint? _lastTrack;
    private const int MaxTrackPoints = 2_000;
    private double _trackStepNm = 0.05;
    private bool _followAircraft = true;

    public MapPresenter()
    {
        OpenStreetMap.DefaultCache = new FileCache(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KilicFly", "tiles"), "png");
        Map.Layers.Add(OpenStreetMap.CreateTileLayer("KilicFly/0.2 (MSFS career app)"));
        foreach (var l in new[] { _jobs, _ai, _route, _track, _aircraft })
        {
            l.Style = null; // every feature carries its own style
            Map.Layers.Add(l);
        }
        Map.BackColor = Ink;
    }

    public Map Map { get; } = new();

    /// <summary>Stop re-centring on the aircraft once the pilot pans the map; Centre turns it back on.</summary>
    public bool FollowAircraft { get => _followAircraft; set => _followAircraft = value; }

    /// <summary>The board: a dot and code per destination, a faint line from the origin.</summary>
    public void ShowJobs(MapPoint origin, string originIcao, IEnumerable<(MapPoint At, string Label, bool CanFly)> jobs)
    {
        var features = new List<IFeature> { Airport(origin, originIcao, Accent, 1.0) };
        foreach (var (at, label, canFly) in jobs)
        {
            var line = new GeometryFeature(Line([origin, at]));
            line.Styles.Add(new VectorStyle { Line = new Pen(Color.Opacity(canFly ? Good : Warn, 0.35f), 1.5) });
            features.Add(line);
            features.Add(Airport(at, label, canFly ? Good : Warn, 0.7));
        }
        _jobs.Features = features;
        _jobs.FeaturesWereModified();
        Map.RefreshData();
    }

    /// <summary>A flight plan: the airports and the waypoints between them.</summary>
    public void ShowPlan(IReadOnlyList<(MapPoint At, string Ident)> points)
    {
        var features = new List<IFeature>();
        if (points.Count >= 2)
        {
            var line = new GeometryFeature(Line(points.Select(p => p.At)));
            line.Styles.Add(new VectorStyle { Line = new Pen(Accent, 2.5) { PenStyle = PenStyle.Dash } });
            features.Add(line);
            for (var i = 0; i < points.Count; i++)
                features.Add(Airport(points[i].At, points[i].Ident, Accent, i == 0 || i == points.Count - 1 ? 1.0 : 0.7));
            ZoomTo(points.Select(p => p.At));
        }
        _route.Features = features;
        _route.FeaturesWereModified();
        Map.RefreshData();
    }

    /// <summary>The planned leg of the flight in progress, or null to clear it.</summary>
    public void ShowRoute(MapPoint? from, string fromIcao, MapPoint? to, string toIcao)
    {
        var features = new List<IFeature>();
        if (from is { } a && to is { } b)
        {
            var line = new GeometryFeature(Line([a, b]));
            line.Styles.Add(new VectorStyle { Line = new Pen(Accent, 2.5) { PenStyle = PenStyle.Dash } });
            features.Add(line);
            features.Add(Airport(a, fromIcao, Accent, 1.0));
            features.Add(Airport(b, toIcao, Accent, 1.0));
            ZoomTo([a, b]);
        }
        _route.Features = features;
        _route.FeaturesWereModified();
        Map.RefreshData();
    }

    /// <summary>A mission from an airport and back: the stops in order, or the area to search and what was found in it.</summary>
    public void ShowMission(MapPoint home, string homeIcao, Core.MissionSketch sketch, bool zoom = true)
    {
        var features = new List<IFeature>();
        var stops = sketch.Stops.Select(s => (At: new MapPoint(s.Lat, s.Lon), Label: s.Icao)).ToList();
        void Dashed(IEnumerable<MapPoint> points)
        {
            var line = new GeometryFeature(Line(points));
            line.Styles.Add(new VectorStyle { Line = new Pen(Accent, 2.5) { PenStyle = PenStyle.Dash } });
            features.Add(line);
        }
        var shown = new List<MapPoint> { home };
        if (sketch.Area is { } area)
        {
            var edge = Enumerable.Range(0, 73).Select(i => Core.RouteMapView.Destination(area.Lat, area.Lon, i * 5, sketch.AreaNm))
                .Select(p => new MapPoint(p.Lat, p.Lon)).ToList();
            Dashed(edge);
            shown.AddRange(edge);
            features.Add(Airport(new MapPoint(area.Lat, area.Lon), area.Icao, Accent, 0.7));
        }
        else if (stops.Count > 0) Dashed([home, .. stops.Select(s => s.At), home]);
        features.Add(Airport(home, homeIcao, Accent, 1.0));
        features.AddRange(stops.Select(s => Airport(s.At, s.Label, Warn, 0.9)));
        shown.AddRange(stops.Select(s => s.At));
        _route.Features = features;
        _route.FeaturesWereModified();
        if (zoom) ZoomTo(shown);
        Map.RefreshData();
    }

    /// <summary>Your company's AI flights: their route and where they are now.</summary>
    public void ShowAiFlights(IEnumerable<(MapPoint From, MapPoint To, MapPoint Now, double Heading, string Label)> flights)
    {
        var purple = Color.FromString("#B48CFF");
        var features = new List<IFeature>();
        foreach (var (from, to, now, heading, label) in flights)
        {
            var line = new GeometryFeature(Line([from, to]));
            line.Styles.Add(new VectorStyle { Line = new Pen(Color.Opacity(purple, 0.6f), 2) { PenStyle = PenStyle.Dot } });
            features.Add(line);
            var (x, y) = SphericalMercator.FromLonLat(now.Lon, now.Lat);
            var plane = new PointFeature(x, y);
            plane.Styles.Add(new SymbolStyle
            {
                SymbolType = SymbolType.Triangle, SymbolScale = 0.45, SymbolRotation = heading, RotateWithMap = true,
                Fill = new Brush(purple), Outline = new Pen(Ink, 1.5),
            });
            plane.Styles.Add(new LabelStyle
            {
                Text = label, ForeColor = Color.White, BackColor = new Brush(Color.Opacity(Ink, 0.75f)), Offset = new Offset(0, 18),
                Font = new Font { Size = 10 },
            });
            features.Add(plane);
        }
        _ai.Features = features;
        _ai.FeaturesWereModified();
        Map.RefreshData();
    }

    /// <summary>Starts an empty live track (a new flight).</summary>
    public void ClearTrack()
    {
        _trackPoints.Clear();
        _lastTrack = null;
        _trackStepNm = 0.05;
        DrawTrack();
    }

    /// <summary>Appends a live position when it has moved about 100 m (more on a long flight), and moves the aircraft symbol.</summary>
    public void UpdateAircraft(MapPoint at, double headingTrue, bool recordTrack)
    {
        if (recordTrack && (_lastTrack is not { } last || Core.Geo.DistanceNm(last.Lat, last.Lon, at.Lat, at.Lon) > _trackStepNm))
        {
            _trackPoints.Add((at.Lat, at.Lon));
            _lastTrack = at;
            if (_trackPoints.Count > MaxTrackPoints)
            {
                // The whole line is drawn again for each new point, so a long flight keeps every second one and adds fewer.
                for (var i = _trackPoints.Count - 2; i > 0; i -= 2) _trackPoints.RemoveAt(i);
                _trackStepNm *= 2;
            }
            DrawTrack();
        }

        var (x, y) = SphericalMercator.FromLonLat(at.Lon, at.Lat);
        var plane = new PointFeature(x, y);
        plane.Styles.Add(new SymbolStyle
        {
            SymbolType = SymbolType.Triangle, SymbolScale = 0.55, SymbolRotation = headingTrue, RotateWithMap = true,
            Fill = new Brush(Color.White), Outline = new Pen(Ink, 2),
        });
        _aircraft.Features = [plane];
        _aircraft.FeaturesWereModified();
        if (_followAircraft) Map.Navigator.CenterOn(x, y);
        Map.RefreshGraphics();
    }

    /// <summary>Draws a stored flight from the logbook and zooms to it.</summary>
    public void ShowFlight(IReadOnlyList<MapPoint> track, MapPoint? from, string fromIcao, MapPoint? to, string toIcao)
    {
        _followAircraft = false;
        _trackPoints.Clear();
        _trackPoints.AddRange(track.Select(p => (p.Lat, p.Lon)));
        _lastTrack = null;
        DrawTrack();
        ShowRoute(from, fromIcao, to, toIcao);
        if (track.Count > 1) ZoomTo(track);
    }

    public void CentreOn(MapPoint at, double resolution = 150)
    {
        var (x, y) = SphericalMercator.FromLonLat(at.Lon, at.Lat);
        Map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), resolution);
    }

    private void DrawTrack()
    {
        var features = new List<IFeature>();
        if (_trackPoints.Count > 1)
        {
            var line = new GeometryFeature(Pieces(Core.RouteMapView.CutAt180(_trackPoints)));
            line.Styles.Add(new VectorStyle { Line = new Pen(Color.FromString("#FF5FA2"), 3) });
            features.Add(line);
        }
        _track.Features = features;
        _track.FeaturesWereModified();
        Map.RefreshData();
    }

    private void ZoomTo(IEnumerable<MapPoint> points)
    {
        var coords = points.Select(ToCoordinate).ToList();
        if (coords.Count == 0) return;
        var minX = coords.Min(c => c.X); var maxX = coords.Max(c => c.X);
        var minY = coords.Min(c => c.Y); var maxY = coords.Max(c => c.Y);
        var pad = Math.Max(Math.Max(maxX - minX, maxY - minY) * 0.15, 5_000);
        Map.Navigator.ZoomToBox(new MRect(minX - pad, minY - pad, maxX + pad, maxY + pad), MBoxFit.Fit);
    }

    private static IFeature Airport(MapPoint at, string label, Color color, double scale)
    {
        var (x, y) = SphericalMercator.FromLonLat(at.Lon, at.Lat);
        var f = new PointFeature(x, y);
        f.Styles.Add(new SymbolStyle
        {
            SymbolType = SymbolType.Ellipse, SymbolScale = 0.35 * scale,
            Fill = new Brush(color), Outline = new Pen(Ink, 1.5),
        });
        f.Styles.Add(new LabelStyle
        {
            Text = label, ForeColor = Color.White, BackColor = new Brush(Color.Opacity(Ink, 0.75f)),
            Offset = new Offset(0, -16), Font = new Font { Size = 11 * scale + 1 },
        });
        return f;
    }

    /// <summary>A line along the shortest route, which is where the aircraft fly. On this map that is a curve.</summary>
    private static MultiLineString Line(IEnumerable<MapPoint> points) =>
        Pieces(Core.RouteMapView.MapLine(points.Select(p => (p.Lat, p.Lon)).ToList()));

    private static MultiLineString Pieces(IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>> pieces) =>
        new([.. pieces.Where(p => p.Count > 1).Select(p => new LineString([.. p.Select(x => ToCoordinate(new MapPoint(x.Lat, x.Lon)))]))]);

    private static Coordinate ToCoordinate(MapPoint p)
    {
        var (x, y) = SphericalMercator.FromLonLat(p.Lon, p.Lat);
        return new Coordinate(x, y);
    }
}
