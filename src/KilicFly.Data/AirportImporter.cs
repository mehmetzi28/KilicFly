using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace KilicFly.Data;

/// <summary>Imports OurAirports airports.csv and runways.csv (https://ourairports.com/data/).</summary>
public sealed class AirportImporter(Database db)
{
    public (int Airports, int Runways) Import(string airportsCsv, string runwaysCsv)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        // A career points at its airports: check that when the new list is complete, not while the table is empty.
        c.Execute("PRAGMA defer_foreign_keys = ON", transaction: tx);
        c.Execute("DELETE FROM runways; DELETE FROM airports;", transaction: tx);

        var airports = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO airports(ident, type, name, lat, lon, elevation_ft, iso_country, municipality, iata_code)
                VALUES ($ident, $type, $name, $lat, $lon, $elev, $country, $city, $iata)
                """;
            var p = AddParams(cmd, "$ident", "$type", "$name", "$lat", "$lon", "$elev", "$country", "$city", "$iata");
            foreach (var row in ReadCsv(airportsCsv))
            {
                var type = row["type"];
                if (type == "closed") continue;
                p["$ident"].Value = row["ident"];
                p["$type"].Value = type;
                p["$name"].Value = row["name"];
                p["$lat"].Value = Dbl(row["latitude_deg"]) ?? 0;
                p["$lon"].Value = Dbl(row["longitude_deg"]) ?? 0;
                p["$elev"].Value = (object?)Int(row["elevation_ft"]) ?? DBNull.Value;
                p["$country"].Value = row["iso_country"];
                p["$city"].Value = row["municipality"];
                p["$iata"].Value = row["iata_code"];
                cmd.ExecuteNonQuery();
                airports++;
            }
        }

        var runways = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO runways(id, airport_ident, length_ft, width_ft, surface, lighted, closed,
                    le_ident, le_lat, le_lon, le_heading_deg, he_ident, he_lat, he_lon, he_heading_deg)
                SELECT $id, $apt, $len, $wid, $surf, $lit, $closed, $le, $lelat, $lelon, $lehdg, $he, $helat, $helon, $hehdg
                WHERE EXISTS (SELECT 1 FROM airports WHERE ident = $apt)
                """;
            var p = AddParams(cmd, "$id", "$apt", "$len", "$wid", "$surf", "$lit", "$closed",
                "$le", "$lelat", "$lelon", "$lehdg", "$he", "$helat", "$helon", "$hehdg");
            foreach (var row in ReadCsv(runwaysCsv))
            {
                p["$id"].Value = Int(row["id"]) ?? 0;
                p["$apt"].Value = row["airport_ident"];
                p["$len"].Value = (object?)Int(row["length_ft"]) ?? DBNull.Value;
                p["$wid"].Value = (object?)Int(row["width_ft"]) ?? DBNull.Value;
                p["$surf"].Value = row["surface"];
                p["$lit"].Value = row["lighted"] == "1" ? 1 : 0;
                p["$closed"].Value = row["closed"] == "1" ? 1 : 0;
                p["$le"].Value = row["le_ident"];
                p["$lelat"].Value = (object?)Dbl(row["le_latitude_deg"]) ?? DBNull.Value;
                p["$lelon"].Value = (object?)Dbl(row["le_longitude_deg"]) ?? DBNull.Value;
                p["$lehdg"].Value = (object?)Dbl(row["le_heading_degT"]) ?? DBNull.Value;
                p["$he"].Value = row["he_ident"];
                p["$helat"].Value = (object?)Dbl(row["he_latitude_deg"]) ?? DBNull.Value;
                p["$helon"].Value = (object?)Dbl(row["he_longitude_deg"]) ?? DBNull.Value;
                p["$hehdg"].Value = (object?)Dbl(row["he_heading_degT"]) ?? DBNull.Value;
                runways += cmd.ExecuteNonQuery();
            }
        }

        UpdateRunwayFacts(c, tx);

        tx.Commit();
        return (airports, runways);
    }

    /// <summary>
    /// Denormalises the runway facts the job generator filters on. Water runways don't count: every aircraft
    /// in the catalog lands on wheels.
    /// </summary>
    internal static void UpdateRunwayFacts(SqliteConnection c, SqliteTransaction? tx = null) =>
        c.Execute("""
            UPDATE airports SET
              longest_rwy_ft = (SELECT MAX(length_ft) FROM runways r WHERE r.airport_ident = airports.ident AND r.closed = 0
                                  AND upper(COALESCE(r.surface, '')) NOT LIKE 'WAT%'),
              has_paved_rwy  = EXISTS (SELECT 1 FROM runways r WHERE r.airport_ident = airports.ident AND r.closed = 0
                                        AND (upper(r.surface) LIKE 'ASP%' OR upper(r.surface) LIKE 'CON%'
                                          OR upper(r.surface) LIKE 'PEM%' OR upper(r.surface) LIKE 'BIT%'
                                          OR upper(r.surface) LIKE 'TAR%' OR upper(r.surface) LIKE 'PAVED%'))
            """, transaction: tx);

    /// <summary>Imports OurAirports navaids.csv (VOR, NDB, DME ...), replacing what was there.</summary>
    public int ImportNavaids(string navaidsCsv)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("DELETE FROM navaids", transaction: tx);
        var n = 0;
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO navaids(id, ident, name, type, freq_khz, lat, lon, elevation_ft, iso_country, mag_var_deg, usage, associated_airport)
            VALUES ($id, $ident, $name, $type, $freq, $lat, $lon, $elev, $country, $magvar, $usage, $apt)
            """;
        var p = AddParams(cmd, "$id", "$ident", "$name", "$type", "$freq", "$lat", "$lon", "$elev", "$country", "$magvar", "$usage", "$apt");
        foreach (var row in ReadCsv(navaidsCsv))
        {
            if (Dbl(row.GetValueOrDefault("latitude_deg", "")) is not { } lat || Dbl(row.GetValueOrDefault("longitude_deg", "")) is not { } lon) continue;
            p["$id"].Value = Int(row.GetValueOrDefault("id", "")) ?? n + 1;
            p["$ident"].Value = row.GetValueOrDefault("ident", "");
            p["$name"].Value = row.GetValueOrDefault("name", "");
            p["$type"].Value = row.GetValueOrDefault("type", "");
            p["$freq"].Value = (object?)Dbl(row.GetValueOrDefault("frequency_khz", "")) ?? DBNull.Value;
            p["$lat"].Value = lat;
            p["$lon"].Value = lon;
            p["$elev"].Value = (object?)Int(row.GetValueOrDefault("elevation_ft", "")) ?? DBNull.Value;
            p["$country"].Value = row.GetValueOrDefault("iso_country", "");
            p["$magvar"].Value = (object?)Dbl(row.GetValueOrDefault("magnetic_variation_deg", "")) ?? DBNull.Value;
            p["$usage"].Value = row.GetValueOrDefault("usageType", "");
            p["$apt"].Value = row.GetValueOrDefault("associated_airport", "");
            cmd.ExecuteNonQuery();
            n++;
        }
        tx.Commit();
        return n;
    }

    private static Dictionary<string, SqliteParameter> AddParams(SqliteCommand cmd, params string[] names) =>
        names.ToDictionary(n => n, n => cmd.Parameters.Add(new SqliteParameter(n, DBNull.Value)));

    private static double? Dbl(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static int? Int(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (int)Math.Round(v) : null;

    /// <summary>Minimal RFC 4180 reader: quoted fields, doubled quotes, commas and newlines inside quotes.</summary>
    internal static IEnumerable<Dictionary<string, string>> ReadCsv(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8);
        string[]? header = null;
        foreach (var fields in ReadRecords(reader))
        {
            if (header is null) { header = fields.ToArray(); continue; }
            var row = new Dictionary<string, string>(header.Length, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Length; i++)
                row[header[i]] = i < fields.Count ? fields[i] : "";
            yield return row;
        }
    }

    private static IEnumerable<List<string>> ReadRecords(TextReader r)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        int ch;
        while ((ch = r.Read()) != -1)
        {
            var c = (char)ch;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (r.Peek() == '"') { sb.Append('"'); r.Read(); }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else if (c == '\r') { }
            else if (c == '\n')
            {
                fields.Add(sb.ToString()); sb.Clear();
                yield return fields;
                fields = new List<string>();
            }
            else sb.Append(c);
        }
        if (sb.Length > 0 || fields.Count > 0)
        {
            fields.Add(sb.ToString());
            yield return fields;
        }
    }
}
