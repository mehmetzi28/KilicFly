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
            rings[r] = new CoastRing(lon, lat, lon.Min(), lon.Max(), lat.Min(), lat.Max());
        }
        return rings;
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
