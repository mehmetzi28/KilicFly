using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using KilicFly.Core;

namespace KilicFly.App.Controls;

/// <summary>
/// The job board's map: coastlines, range rings and a compass rose around the departure, the destinations on the
/// board, and the course line to the chosen one. Click a destination to choose it, turn the wheel to zoom, drag to move.
/// Drawn offline, without map tiles.
/// </summary>
public sealed class RouteMap : FrameworkElement
{
    private static DependencyProperty Register(string name, Type type) => DependencyProperty.Register(name, type, typeof(RouteMap),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OriginProperty = Register(nameof(Origin), typeof(MapSpot));
    public static readonly DependencyProperty SpotsProperty = Register(nameof(Spots), typeof(IReadOnlyList<MapSpot>));
    public static readonly DependencyProperty AreaProperty = Register(nameof(Area), typeof(IReadOnlyList<MapSpot>));
    public static readonly DependencyProperty ChosenProperty = Register(nameof(Chosen), typeof(MapSpot));
    public static readonly DependencyProperty TourProperty = Register(nameof(Tour), typeof(MissionSketch));
    public static readonly DependencyProperty ChooseCommandProperty = Register(nameof(ChooseCommand), typeof(ICommand));

    public MapSpot? Origin { get => (MapSpot?)GetValue(OriginProperty); set => SetValue(OriginProperty, value); }
    public IReadOnlyList<MapSpot>? Spots { get => (IReadOnlyList<MapSpot>?)GetValue(SpotsProperty); set => SetValue(SpotsProperty, value); }
    /// <summary>What the map shows room for; <see cref="Spots"/> when not set.</summary>
    public IReadOnlyList<MapSpot>? Area { get => (IReadOnlyList<MapSpot>?)GetValue(AreaProperty); set => SetValue(AreaProperty, value); }
    public MapSpot? Chosen { get => (MapSpot?)GetValue(ChosenProperty); set => SetValue(ChosenProperty, value); }
    /// <summary>The chosen mission: a round trip past its stops, or an area to search.</summary>
    public MissionSketch? Tour { get => (MissionSketch?)GetValue(TourProperty); set => SetValue(TourProperty, value); }
    /// <summary>Runs with the ICAO code of the clicked destination.</summary>
    public ICommand? ChooseCommand { get => (ICommand?)GetValue(ChooseCommandProperty); set => SetValue(ChooseCommandProperty, value); }

    private static readonly DependencyPropertyKey IsMovedKey = DependencyProperty.RegisterReadOnly(nameof(IsMoved), typeof(bool),
        typeof(RouteMap), new PropertyMetadata(false));
    public static readonly DependencyProperty IsMovedProperty = IsMovedKey.DependencyProperty;
    /// <summary>True while the pilot has zoomed or moved the map away from the view that shows the whole board.</summary>
    public bool IsMoved => (bool)GetValue(IsMovedProperty);

    private static Brush Fill(byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }

    private static Pen Line(Brush brush, double width, DashStyle? dash = null)
    {
        var p = new Pen(brush, width) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (dash is not null) p.DashStyle = dash;
        p.Freeze();
        return p;
    }

    private static readonly Brush Sea = Fill(0x14, 0x20, 0x2C), Land = Fill(0x26, 0x37, 0x46), Course = Fill(0xF0, 0x7A, 0xD0),
        Dot = Fill(0xC9, 0xD5, 0xDF), Bright = Fill(0xEE, 0xF3, 0xF6), RingInk = Fill(0xA3, 0xB4, 0xC4), ChosenInk = Fill(0xFF, 0xC2, 0xEC);
    private static readonly Pen Shore = Line(Fill(0x3F, 0x56, 0x6B), 1), Ring = Line(Fill(0x6F, 0x86, 0x9B), 1),
        FarRing = Line(Fill(0x5A, 0x71, 0x86), 1, new DashStyle([3, 5], 0)), CoursePen = Line(Course, 4),
        Rim = Line(Sea, 2), Halo = Line(Sea, 4);
    private static readonly Typeface Regular = Face(FontWeights.Normal), Bold = Face(FontWeights.Bold);

    private static Typeface Face(FontWeight weight) =>
        new((FontFamily)Application.Current.FindResource("AppFont"), FontStyles.Normal, weight, FontStretches.Normal);

    private RouteMapView? _view;
    private RouteMapView? _moved; // the pilot's own view; null shows the whole board
    private (double Lat, double Lon)? _grab; // the place under the pressed mouse button
    private Point _pressedAt;
    private bool _dragging;
    private RouteMapView? _landView;
    private Geometry? _land;
    private MapSpot? _over;

    public RouteMap()
    {
        ClipToBounds = true;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Zooms around the middle of the map.</summary>
    public void Zoom(double factor) => Zoom(factor, new Point(ActualWidth / 2, ActualHeight / 2));

    private void Zoom(double factor, Point at)
    {
        if (_view is { } v) Show(v.Zoomed(factor, at.X, at.Y));
    }

    /// <summary>Back to the view that shows the whole board.</summary>
    public void ShowAll() => Show(null);

    private void Show(RouteMapView? view)
    {
        _moved = view;
        // Wheel steps and drags can come faster than the map is drawn; each one builds on the one before.
        if (view is not null) _view = view;
        SetValue(IsMovedKey, view is not null);
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_moved is not { } moved) return;
        // The pilot's view stays while they compare jobs, but not when it would hide the job just chosen or a new departure.
        if (e.Property == OriginProperty && (e.OldValue as MapSpot)?.Icao != Origin?.Icao
            || e.Property == ChosenProperty && Chosen is { } to && (e.OldValue as MapSpot)?.Icao != to.Icao && !moved.Shows(to)
            || e.Property == TourProperty && Tour is { } tour && !tour.Places.All(moved.Shows))
            ShowAll();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Sea, null, new Rect(0, 0, w, h));
        _view = null;
        if (Origin is not { } origin || w < 50 || h < 50) return;

        var spots = Spots ?? [];
        // A mission close by would be a speck among far destinations, so its farthest place decides like a chosen airport does.
        var tour = Tour;
        var reach = tour?.Places.MaxBy(p => Geo.DistanceNm(origin.Lat, origin.Lon, p.Lat, p.Lon));
        var view = _view = _moved?.Resized(w, h)
            ?? (tour is null ? RouteMapView.Fit(origin, Area ?? spots, Chosen, w, h, pad: 48)
                : RouteMapView.Fit(origin, tour.Places, reach, w, h, pad: Math.Min(90, h * 0.2)));
        if (_land is null || _landView != view) { _land = DrawLand(view); _landView = view; }
        dc.DrawGeometry(Land, Shore, _land);
        DrawRings(dc, view, origin);

        if (Chosen is { } to)
            dc.DrawGeometry(null, CoursePen, Path(view, RouteMapView.GreatCircle(origin.Lat, origin.Lon, to.Lat, to.Lon)));

        if (tour is { Area: { } area })
        {
            var edge = Enumerable.Range(0, 73).Select(i => RouteMapView.Destination(area.Lat, area.Lon, i * 5, tour.AreaNm)).ToList();
            dc.DrawGeometry(null, CoursePen, Path(view, edge));
        }
        else if (tour is not null)
        {
            var from = origin;
            foreach (var next in tour.Stops.Append(origin))
            {
                dc.DrawGeometry(null, CoursePen, Path(view, RouteMapView.GreatCircle(from.Lat, from.Lon, next.Lat, next.Lon)));
                from = next;
            }
        }

        // Dots first, then names, the important ones before the others so they win when space is short.
        var taken = new List<Rect>();
        var ordered = spots.Where(s => s.Icao != Chosen?.Icao).ToList();
        foreach (var s in ordered) Mark(dc, view, s, 5, _over?.Icao == s.Icao ? Bright : Dot, taken);
        if (Chosen is { } c) Mark(dc, view, c, 8, Course, taken);
        foreach (var p in tour?.Stops ?? []) Mark(dc, view, p, 7, Course, taken);
        Mark(dc, view, origin, 6.5, Bright, taken);
        WriteName(dc, view, origin, Bold, Bright, taken, must: true);
        foreach (var p in tour?.Places ?? []) WriteName(dc, view, p, Bold, ChosenInk, taken, must: true);
        if (Chosen is { } c2) WriteName(dc, view, c2, Bold, ChosenInk, taken, must: true);
        if (_over is { } o && o.Icao != Chosen?.Icao) WriteName(dc, view, o, Bold, Bright, taken, must: true);
        foreach (var s in ordered.Where(s => s.Icao != _over?.Icao)) WriteName(dc, view, s, Regular, Bright, taken, must: false);
    }

    private static Point At(RouteMapView v, double lat, double lon)
    {
        var (x, y) = v.Project(lat, lon);
        return new Point(x, y);
    }

    private static StreamGeometry Path(RouteMapView v, IReadOnlyList<(double Lat, double Lon)> points)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            Point last = default;
            for (var i = 0; i < points.Count; i++)
            {
                var p = At(v, points[i].Lat, points[i].Lon);
                // A jump across the back of the globe starts a new piece.
                if (i == 0 || v.DegWide > 180 && Math.Abs(p.X - last.X) > v.Width * 0.5) ctx.BeginFigure(p, false, false);
                else ctx.LineTo(p, true, true);
                last = p;
            }
        }
        g.Freeze();
        return g;
    }

    private static Geometry DrawLand(RouteMapView v)
    {
        var g = new StreamGeometry { FillRule = FillRule.EvenOdd };
        double halfW = v.DegWide / 2 + 1, halfH = v.DegHigh / 2 + 1;
        using (var ctx = g.Open())
        {
            foreach (var ring in Coastlines.Rings)
            {
                if (ring.MaxLat < v.Lat - halfH || ring.MinLat > v.Lat + halfH) continue;
                for (var turn = -360; turn <= 360; turn += 360)
                {
                    if (ring.MaxLon + turn < v.Lon - halfW || ring.MinLon + turn > v.Lon + halfW) continue;
                    var points = Coastlines.Trace(ring, v, turn);
                    if (points.Count < 3) continue;
                    // Far outside the window, keep points in range so the drawing layer stays accurate.
                    static Point Near(double x, double y) => new(Math.Clamp(x, -20_000, 20_000), Math.Clamp(y, -20_000, 20_000));
                    ctx.BeginFigure(Near(points[0].X, points[0].Y), true, true);
                    for (var i = 1; i < points.Count; i++) ctx.LineTo(Near(points[i].X, points[i].Y), points[i].Shore, true);
                }
            }
        }
        g.Freeze();
        return g;
    }

    private void DrawRings(DrawingContext dc, RouteMapView v, MapSpot o)
    {
        var step = v.RingStepNm();
        for (var n = 1; n <= 4 && n * step * v.PxPerNm < Math.Max(v.Width, v.Height); n++)
        {
            var points = Enumerable.Range(0, 121).Select(i => RouteMapView.Destination(o.Lat, o.Lon, i * 3, n * step)).ToList();
            dc.DrawGeometry(null, n == 1 ? Ring : FarRing, Path(v, points));
            var west = RouteMapView.Destination(o.Lat, o.Lon, 270, n * step);
            var at = At(v, west.Lat, west.Lon);
            var text = Text(n == 1 ? $"{step:N0} nm" : $"{n * step:N0}", Regular, 11.5, RingInk);
            if (at.X - text.Width - 5 > 2) Outlined(dc, text, new Point(at.X - text.Width - 5, at.Y - text.Height / 2));
        }
        for (var b = 0; b < 360; b += 10)
        {
            var outer = RouteMapView.Destination(o.Lat, o.Lon, b, step);
            var p = At(v, outer.Lat, outer.Lon);
            var c = At(v, o.Lat, o.Lon);
            var inward = c - p;
            if (inward.Length < 1) continue;
            inward.Normalize();
            dc.DrawLine(Ring, p, p + inward * (b % 30 == 0 ? 10 : 5));
        }
    }

    private static void Mark(DrawingContext dc, RouteMapView v, MapSpot s, double radius, Brush fill, List<Rect> taken)
    {
        var p = At(v, s.Lat, s.Lon);
        dc.DrawEllipse(fill, Rim, p, radius, radius);
        taken.Add(new Rect(p.X - radius, p.Y - radius, radius * 2, radius * 2));
    }

    private void WriteName(DrawingContext dc, RouteMapView v, MapSpot s, Typeface face, Brush ink, List<Rect> taken, bool must)
    {
        var text = Text(s.Icao, face, 13.5, ink);
        var p = At(v, s.Lat, s.Lon);
        double tw = text.Width, th = text.Height;
        Point[] places =
        [
            new(p.X + 11, p.Y - th - 2), new(p.X - tw - 11, p.Y - th - 2), new(p.X + 12, p.Y - th / 2), new(p.X - tw - 12, p.Y - th / 2),
            new(p.X - tw / 2, p.Y - th - 11), new(p.X - tw / 2, p.Y + 10),
        ];
        var window = new Rect(2, 2, Math.Max(0, v.Width - 4), Math.Max(0, v.Height - 4));
        var spot = Array.FindIndex(places, q => new Rect(q, new Size(tw, th)) is var r && window.Contains(r) && !taken.Any(t => t.IntersectsWith(r)));
        if (spot < 0) { if (!must) return; spot = 0; }
        taken.Add(new Rect(places[spot], new Size(tw, th)));
        Outlined(dc, text, places[spot]);
    }

    /// <summary>Text with a dark edge, readable over coastlines and rings.</summary>
    private static void Outlined(DrawingContext dc, FormattedText text, Point at)
    {
        dc.DrawGeometry(null, Halo, text.BuildGeometry(at));
        dc.DrawText(text, at);
    }

    private FormattedText Text(string s, Typeface face, double size, Brush ink) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    // ---------- mouse ----------

    private MapSpot? Nearest(Point p) => _view is not { } v || Spots is null ? null
        : Spots.Select(s => (Spot: s, Far: (At(v, s.Lat, s.Lon) - p).Length)).Where(x => x.Far < 20).OrderBy(x => x.Far).FirstOrDefault().Spot;

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var at = e.GetPosition(this);
        Zoom(Math.Pow(1.25, e.Delta / 120.0), at);
        if (_grab is not null) Grab(at);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        if (e.ClickCount == 2 && Nearest(at) is null) { Zoom(2, at); return; }
        if (_view is null || !CaptureMouse()) return;
        Grab(at);
        _pressedAt = at;
        _dragging = false;
    }

    private void Grab(Point at) => _grab = _view?.PlaceAt(at.X, at.Y);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var at = e.GetPosition(this);
        if (_grab is { } place && _view is { } v)
        {
            // A click with a slightly unsteady hand is still a click.
            if (!_dragging && (at - _pressedAt).Length < 5) return;
            _dragging = true;
            Cursor = Cursors.SizeAll;
            _over = null;
            Show(v.WithPlaceAt(place.Lat, place.Lon, at.X, at.Y));
            return;
        }
        PointAt(at);
    }

    private void PointAt(Point at)
    {
        var over = Nearest(at);
        Cursor = over is null ? null : Cursors.Hand;
        if (over?.Icao == _over?.Icao) return;
        _over = over;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_over is null) return;
        _over = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_grab is null) return;
        var dragged = _dragging;
        ReleaseMouseCapture();
        var at = e.GetPosition(this);
        if (!dragged && Nearest(at) is { } s && ChooseCommand?.CanExecute(s.Icao) == true) ChooseCommand.Execute(s.Icao);
        PointAt(at);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _grab = null;
        _dragging = false;
        Cursor = null;
    }
}
