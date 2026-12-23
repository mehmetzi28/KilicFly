using System.IO.Compression;

namespace KilicFly.Core;

/// <summary>One closed coastline (or lake shore) with its bounds, in degrees.</summary>
public sealed record CoastRing(float[] Lon, float[] Lat, float MinLon, float MaxLon, float MinLat, float MaxLat);

/// <summary>
/// The world's land, from Natural Earth 1:10m (public domain), for the job board's route map.
/// File format: gzip; varint ring count; per ring a varint point count, then zigzag varint deltas of
/// longitude and latitude in thousandths of a degree.
/// </summary>
public static class Coastlines
{
    private static readonly Lazy<IReadOnlyList<CoastRing>> Loaded = new(Load);

    public static IReadOnlyList<CoastRing> Rings => Loaded.Value;

    /// <summary>True on land; false at sea and on the larger lakes.</summary>
    public static bool IsLand(double lat, double lon)
    {
        var inside = false;
        foreach (var r in Rings)
        {
            if (lat < r.MinLat || lat > r.MaxLat) continue;
            for (var turn = -360; turn <= 360; turn += 360)
            {
                var x = lon + turn;
                if (x < r.MinLon || x > r.MaxLon) continue;
                for (int i = 0, j = r.Lon.Length - 1; i < r.Lon.Length; j = i++)
                    if (r.Lat[i] > lat != r.Lat[j] > lat && x < (r.Lon[j] - r.Lon[i]) * (lat - r.Lat[i]) / (r.Lat[j] - r.Lat[i]) + r.Lon[i])
                        inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>
    /// The ring in screen units, with the points that make no difference inside the window left out. That keeps the map
    /// quick while it is dragged. Shore is false for the line to a point that only cuts land along the 180th meridian.
    /// </summary>
    public static List<(double X, double Y, bool Shore)> Trace(CoastRing ring, RouteMapView v, int turn = 0)
    {
        const double Edge = 20;
        // Which sides of the window a point is beyond. Points in a row beyond the same side can't draw anything inside it.
        int Beyond(double x, double y) =>
            (x < -Edge ? 1 : x > v.Width + Edge ? 2 : 0) | (y < -Edge ? 4 : y > v.Height + Edge ? 8 : 0);

        var (lastX, lastY) = v.ProjectUnwrapped(ring.Lat[0], ring.Lon[0] + turn);
        var points = new List<(double X, double Y, bool Shore)> { (lastX, lastY, true) };
        var side = Beyond(lastX, lastY);
        (double X, double Y, bool Shore)? held = null;
        for (var i = 1; i < ring.Lon.Length; i++)
        {
            var (x, y) = v.ProjectUnwrapped(ring.Lat[i], ring.Lon[i] + turn);
            var shore = !(Math.Abs(ring.Lon[i]) > 179.99f && Math.Abs(ring.Lon[i - 1]) > 179.99f);
            var beyond = Beyond(x, y);
            if ((side & beyond) == 0 && held is { } h)
            {
                points.Add(h);
                (lastX, lastY, held) = (h.X, h.Y, null);
                side = Beyond(h.X, h.Y);
            }
            if ((side & beyond) != 0)
            {
                side &= beyond;
                held = (x, y, shore);
                continue;
            }
            if (Math.Abs(x - lastX) + Math.Abs(y - lastY) < 0.8) continue;
            points.Add((x, y, shore));
            (lastX, lastY, side) = (x, y, beyond);
        }
        if (held is { } end) points.Add(end);
        return points;
    }

    private static IReadOnlyList<CoastRing> Load()
    {
        using var packed = typeof(Coastlines).Assembly.GetManifestResourceStream("land.bin.gz")
            ?? throw new InvalidOperationException("The coastline data is missing from the build.");
        using var gz = new GZipStream(packed, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        gz.CopyTo(buffer);
        var data = buffer.GetBuffer();
        var at = 0;

        var rings = new CoastRing[ReadUnsigned(data, ref at)];
        for (var r = 0; r < rings.Length; r++)
        {
            var n = ReadUnsigned(data, ref at);
            var lon = new float[n];
            var lat = new float[n];
            int x = 0, y = 0;
            for (var i = 0; i < n; i++)
            {
                x += ReadSigned(data, ref at);
                y += ReadSigned(data, ref at);
                lon[i] = x / 1000f;
                lat[i] = y / 1000f;
            }
            Unwrap(lon);
            rings[r] = new CoastRing(lon, lat, lon.Min(), lon.Max(), lat.Min(), lat.Max());
        }
        return rings;
    }

    /// <summary>
    /// Lets land that reaches the 180th meridian carry on past it (181 instead of -179), so its outline doesn't jump
    /// around the world. Antarctica really goes around, and stays as it is.
    /// </summary>
    private static void Unwrap(float[] lon)
    {
        var start = 0;
        for (var i = 1; i < lon.Length; i++)
            if (Math.Abs(lon[i]) < Math.Abs(lon[start])) start = i;
        var whole = (float[])lon.Clone();
        for (var n = 1; n < lon.Length; n++)
        {
            int at = (start + n) % lon.Length, before = (start + n - 1) % lon.Length;
            if (lon[at] - whole[before] > 180) whole[at] = lon[at] - 360;
            else if (lon[at] - whole[before] < -180) whole[at] = lon[at] + 360;
        }
        if (Math.Abs(whole[start] - whole[(start + lon.Length - 1) % lon.Length]) < 180) whole.CopyTo(lon, 0);
    }

    private static int ReadUnsigned(byte[] data, ref int at)
    {
        int value = 0, shift = 0;
        while (true)
        {
            var b = data[at++];
            value |= (b & 127) << shift;
            if (b < 128) return value;
            shift += 7;
        }
    }

    private static int ReadSigned(byte[] data, ref int at)
    {
        var v = ReadUnsigned(data, ref at);
        return (v >> 1) ^ -(v & 1);
    }
}
