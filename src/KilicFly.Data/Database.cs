using System.Reflection;
using Dapper;
using KilicFly.Core;
using Microsoft.Data.Sqlite;

namespace KilicFly.Data;

/// <summary>Opens (and on first run creates) the local KilicFly database.</summary>
public sealed class Database
{
    public const int SchemaVersion = 16;

    public Database(string? path = null)
    {
        Path = path ?? DefaultPath();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        ConnectionString = new SqliteConnectionStringBuilder { DataSource = Path, ForeignKeys = true }.ToString();
    }

    public string Path { get; }
    public string ConnectionString { get; }

    public static string DefaultPath() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KilicFly", "kilicfly.db");

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(ConnectionString);
        c.Open();
        return c;
    }

    /// <summary>Creates tables and seed data if they do not exist. Safe to call on every start.</summary>
    public void EnsureCreated()
    {
        using var c = Open();
        c.Execute("CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");
        var current = c.ExecuteScalar<long?>(
            "SELECT version FROM schema_version LIMIT 1") ?? 0;
        if (current < SchemaVersion) Migrate(c, current);
        AirlineJobs.CreateTable(c);
        SyncCatalog(c);
    }

    /// <summary>Keeps the aircraft catalog in step with <see cref="HangarRules.Catalog"/>, so price changes reach old databases.</summary>
    private static void SyncCatalog(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        foreach (var t in HangarRules.Catalog)
            c.Execute(
                """
                INSERT INTO aircraft_types(id, name, icao_type, title_match, license_code, seats, empty_weight_lbs,
                    mtow_lbs, max_payload_lbs, max_fuel_lbs, fuel_type, burn_lbs_hr, cruise_kts, range_nm, min_runway_ft,
                    unpaved_ok, price, rent_per_hour, maint_per_hour)
                VALUES (@Id, @Name, @IcaoType, @TitleMatch, @License, @Seats, 0, 0, @MaxPayloadLbs, @MaxFuelLbs, @FuelType,
                    @BurnLbsHr, @CruiseKts, @RangeNm, @MinRunwayFt, @UnpavedOk, @Price, @RentPerHour, 0)
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, icao_type = excluded.icao_type, title_match = excluded.title_match,
                    license_code = excluded.license_code, seats = excluded.seats, max_payload_lbs = excluded.max_payload_lbs,
                    max_fuel_lbs = excluded.max_fuel_lbs, fuel_type = excluded.fuel_type, burn_lbs_hr = excluded.burn_lbs_hr,
                    cruise_kts = excluded.cruise_kts, range_nm = excluded.range_nm, min_runway_ft = excluded.min_runway_ft,
                    unpaved_ok = excluded.unpaved_ok, price = excluded.price, rent_per_hour = excluded.rent_per_hour
                """, t, tx);
        tx.Commit();
    }

    /// <summary>
    /// ALTER TABLE ADD COLUMN that can run twice: if an upgrade stopped half way (the app was closed or crashed),
    /// the version number wasn't written and the next start repeats the steps.
    /// </summary>
    private static void AddColumn(SqliteConnection c, string table, string column, string definition, SqliteTransaction? tx = null)
    {
        if (c.ExecuteScalar<long>($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = @column", new { column }, tx) == 0)
            c.Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}", transaction: tx);
    }

    /// <summary>
    /// Takes the fixed list of kinds off the jobs table. SQLite can't change a CHECK, so the table is copied without it,
    /// the way sqlite.org/lang_altertable.html describes. It all happens or none of it does.
    /// </summary>
    private static void FreeJobKinds(SqliteConnection c)
    {
        var old = c.ExecuteScalar<string>("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'jobs'")!;
        var sql = System.Text.RegularExpressions.Regex.Replace(old, @"\s*CHECK\s*\(\s*kind\s+IN\s*\([^)]*\)\s*\)", "");
        if (sql == old) return;
        sql = System.Text.RegularExpressions.Regex.Replace(sql, @"^CREATE TABLE\s+""?jobs""?", "CREATE TABLE jobs_new");
        c.Execute("PRAGMA foreign_keys = OFF"); // has no effect inside a transaction; other tables point at jobs
        try
        {
            using var tx = c.BeginTransaction();
            var indexes = c.Query<string>("SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = 'jobs' AND sql IS NOT NULL", transaction: tx).ToList();
            c.Execute(sql, transaction: tx);
            c.Execute("INSERT INTO jobs_new SELECT * FROM jobs; DROP TABLE jobs; ALTER TABLE jobs_new RENAME TO jobs", transaction: tx);
            foreach (var index in indexes) c.Execute(index, transaction: tx);
            tx.Commit();
        }
        finally { c.Execute("PRAGMA foreign_keys = ON"); }
    }

    private static void Migrate(SqliteConnection c, long current)
    {
        if (current < 1)
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("KilicFly.Data.Schema.sql")!;
            using var reader = new StreamReader(s);
            c.Execute(reader.ReadToEnd());
        }
        if (current < 2)
        {
            // v2: medical and VIP jobs carry a time limit that starts when the flight starts.
            AddColumn(c, "jobs", "time_limit_min", "INTEGER");
        }
        if (current < 3)
        {
            // v3: hangar. Remember the aircraft in use (the catalog itself is synced on every start), and bring license
            // ranks inside the seven ranks that exist.
            using var tx = c.BeginTransaction();
            AddColumn(c, "pilots", "active_aircraft_id", "INTEGER REFERENCES aircraft(id)", tx);
            c.Execute(
                """
                UPDATE licenses SET min_rank = CASE code WHEN 'SEP' THEN 1 WHEN 'MEP' THEN 2 WHEN 'TP' THEN 4
                                                       WHEN 'RJ' THEN 5 WHEN 'AL' THEN 6 ELSE min_rank END
                """, transaction: tx);
            tx.Commit();
        }
        if (current < 4)
        {
            // v4: standing with each airport's customers.
            c.Execute(
                """
                CREATE TABLE IF NOT EXISTS airport_reputation (
                    pilot_id     INTEGER NOT NULL REFERENCES pilots(id) ON DELETE CASCADE,
                    icao         TEXT NOT NULL,
                    rep          REAL NOT NULL DEFAULT 50,
                    jobs_done    INTEGER NOT NULL DEFAULT 0,
                    jobs_failed  INTEGER NOT NULL DEFAULT 0,
                    updated_utc  TEXT NOT NULL DEFAULT (datetime('now')),
                    PRIMARY KEY (pilot_id, icao)
                )
                """);
        }
        if (current < 5)
        {
            // v5: app settings (random failures and the like).
            c.Execute("CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        }
        if (current < 6)
        {
            // v6: company with AI pilots flying in real time.
            c.Execute(
                """
                CREATE TABLE IF NOT EXISTS companies (
                    pilot_id     INTEGER PRIMARY KEY REFERENCES pilots(id) ON DELETE CASCADE,
                    name         TEXT NOT NULL,
                    founded_utc  TEXT NOT NULL DEFAULT (datetime('now'))
                );
                CREATE TABLE IF NOT EXISTS ai_pilots (
                    id             INTEGER PRIMARY KEY,
                    pilot_id       INTEGER NOT NULL REFERENCES pilots(id) ON DELETE CASCADE,
                    name           TEXT NOT NULL,
                    skill          INTEGER NOT NULL,
                    license        TEXT NOT NULL,
                    salary_per_day INTEGER NOT NULL,
                    aircraft_id    INTEGER REFERENCES aircraft(id),
                    on_duty        INTEGER NOT NULL DEFAULT 0,
                    flights        INTEGER NOT NULL DEFAULT 0,
                    hours          REAL NOT NULL DEFAULT 0,
                    hired_utc      TEXT NOT NULL,
                    paid_until_utc TEXT NOT NULL,
                    fired          INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS ai_flights (
                    id            INTEGER PRIMARY KEY,
                    ai_pilot_id   INTEGER NOT NULL REFERENCES ai_pilots(id),
                    aircraft_id   INTEGER NOT NULL REFERENCES aircraft(id),
                    job_id        INTEGER REFERENCES jobs(id),
                    dep_icao      TEXT NOT NULL,
                    arr_icao      TEXT NOT NULL,
                    distance_nm   REAL NOT NULL,
                    reward        INTEGER NOT NULL,
                    start_utc     TEXT NOT NULL,
                    end_utc       TEXT NOT NULL,
                    status        TEXT NOT NULL DEFAULT 'flying' CHECK (status IN ('flying','done')),
                    score         INTEGER,
                    payout        INTEGER,
                    fuel_cost     INTEGER,
                    incident      TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_ai_flights_status ON ai_flights(status, end_utc);
                """);
        }
        if (current < 7)
        {
            // v7: radio navaids (OurAirports navaids.csv) for realistic flight plans.
            c.Execute(
                """
                CREATE TABLE IF NOT EXISTS navaids (
                    id          INTEGER PRIMARY KEY,
                    ident       TEXT NOT NULL,
                    name        TEXT NOT NULL,
                    type        TEXT NOT NULL,
                    freq_khz    REAL,
                    lat         REAL NOT NULL,
                    lon         REAL NOT NULL,
                    elevation_ft INTEGER,
                    iso_country TEXT,
                    mag_var_deg REAL,
                    usage       TEXT,
                    associated_airport TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_navaids_latlon ON navaids(lat, lon);
                """);
        }
        if (current < 8)
        {
            // v8: achievements and daily goals (the airport passport is read from flight_logs).
            c.Execute(
                """
                CREATE TABLE IF NOT EXISTS achievements (
                    pilot_id     INTEGER NOT NULL REFERENCES pilots(id) ON DELETE CASCADE,
                    code         TEXT NOT NULL,
                    unlocked_utc TEXT NOT NULL DEFAULT (datetime('now')),
                    PRIMARY KEY (pilot_id, code)
                );
                CREATE TABLE IF NOT EXISTS daily_goals (
                    pilot_id   INTEGER NOT NULL REFERENCES pilots(id) ON DELETE CASCADE,
                    day        TEXT NOT NULL,
                    slot       INTEGER NOT NULL,
                    type       TEXT NOT NULL,
                    kind       TEXT,
                    target     REAL NOT NULL,
                    progress   REAL NOT NULL DEFAULT 0,
                    reward_cr  INTEGER NOT NULL,
                    reward_xp  INTEGER NOT NULL,
                    done_utc   TEXT,
                    PRIMARY KEY (pilot_id, day, slot)
                );
                """);
        }
        if (current < 9)
        {
            // v9: career difficulty per pilot. Mehmet asked (20 Dec 2026) to start over with the new modes,
            // so an existing career is backed up next to the database and wiped once, here.
            AddColumn(c, "pilots", "mode", "TEXT NOT NULL DEFAULT 'Normal'");
            if (current >= 1 && c.ExecuteScalar<long>("SELECT COUNT(*) FROM pilots") > 0)
                ResetCareer(c, BackupPathFor(c.DataSource, "before-modes"));
        }
        if (current < 10)
        {
            // v10: bank loans.
            c.Execute(
                """
                CREATE TABLE IF NOT EXISTS loans (
                    id             INTEGER PRIMARY KEY,
                    pilot_id       INTEGER NOT NULL REFERENCES pilots(id) ON DELETE CASCADE,
                    principal      INTEGER NOT NULL,
                    balance        REAL NOT NULL,
                    weekly_rate    REAL NOT NULL,
                    weekly_payment INTEGER NOT NULL,
                    taken_utc      TEXT NOT NULL,
                    next_due_utc   TEXT NOT NULL,
                    closed_utc     TEXT
                );
                """);
        }
        if (current < 11)
        {
            // v11: several jobs on one flight. Each job remembers the flight that carried it.
            AddColumn(c, "jobs", "flight_id", "INTEGER REFERENCES flight_logs(id)");
            c.Execute("UPDATE jobs SET flight_id = (SELECT f.id FROM flight_logs f WHERE f.job_id = jobs.id) WHERE flight_id IS NULL");
        }
        if (current < 13)
        {
            // v12/v13: license hours lowered in every mode (Mehmet, 20 Dec 2026): 25/75/200/500 h -> 20/50/150/375 h.
            c.Execute("UPDATE licenses SET min_hours = CASE code WHEN 'MEP' THEN 20 WHEN 'TP' THEN 50 WHEN 'RJ' THEN 150 WHEN 'AL' THEN 375 ELSE min_hours END");
        }
        // v14: water runways no longer count as a place to land a job.
        if (current is >= 1 and < 14) AirportImporter.UpdateRunwayFacts(c);
        if (current < 15)
        {
            // v15: the flight in progress, so it can carry on after KilicFly or the sim was closed.
            c.Execute(
                """
                CREATE TABLE IF NOT EXISTS flight_saves (
                    flight_id INTEGER PRIMARY KEY REFERENCES flight_logs(id) ON DELETE CASCADE,
                    saved_utc TEXT NOT NULL,
                    state     TEXT NOT NULL
                )
                """);
        }
        if (current < 16)
        {
            // v16: missions (tours, skydiving, search and rescue), which are new kinds of job with their own data.
            AddColumn(c, "jobs", "mission", "TEXT");
            FreeJobKinds(c);
        }
        c.Execute("DELETE FROM schema_version; INSERT INTO schema_version(version) VALUES (@v)", new { v = SchemaVersion });
    }

    public string FindAirportName(string icao)
    {
        using var c = Open();
        return c.ExecuteScalar<string?>("SELECT name FROM airports WHERE ident = @icao", new { icao }) ?? "";
    }

    public AirportRef? FindAirport(string icao)
    {
        using var c = Open();
        return c.QueryFirstOrDefault<AirportRef>(
            "SELECT ident AS Icao, lat AS Lat, lon AS Lon FROM airports WHERE ident = @icao COLLATE NOCASE",
            new { icao = IcaoCode.Clean(icao) });
    }

    /// <summary>Open runways that have both threshold coordinates (many small fields have none).</summary>
    public IReadOnlyList<RunwayRef> Runways(string icao)
    {
        // Read into a mutable row, not straight into the record: Dapper matches a record's constructor
        // by exact column types, and SQLite reports integer, real or untyped depending on the data.
        using var c = Open();
        return c.Query<RunwayRow>(
            """
            SELECT le_ident AS LeIdent, he_ident AS HeIdent, le_lat AS LeLat, le_lon AS LeLon,
                   he_lat AS HeLat, he_lon AS HeLon, width_ft AS WidthFt
            FROM runways
            WHERE airport_ident = @icao COLLATE NOCASE AND closed = 0
              AND le_lat IS NOT NULL AND le_lon IS NOT NULL AND he_lat IS NOT NULL AND he_lon IS NOT NULL
            """, new { icao })
            .Select(r => new RunwayRef($"{r.LeIdent}/{r.HeIdent}", r.LeLat, r.LeLon, r.HeLat, r.HeLon, r.WidthFt ?? 100))
            .ToList();
    }

    private sealed class RunwayRow
    {
        public string? LeIdent { get; set; }
        public string? HeIdent { get; set; }
        public double LeLat { get; set; }
        public double LeLon { get; set; }
        public double HeLat { get; set; }
        public double HeLon { get; set; }
        public double? WidthFt { get; set; }
    }

    /// <summary>SQL for "lon is within @dlon degrees of @lon", also across the 180th meridian.</summary>
    internal const string LonNear = "(ABS(lon - @lon) <= @dlon OR ABS(lon - @lon) >= 360 - @dlon)";

    /// <summary>Nearest airport, used to name a diversion airport. Land airports go before seaplane bases.</summary>
    public AirportRef? NearestAirport(double lat, double lon, double withinNm = 5)
    {
        var deg = withinNm / 60.0 + 0.05;
        using var c = Open();
        var candidates = c.Query<NearRow>(
            $"""
            SELECT ident AS Icao, lat AS Lat, lon AS Lon, type = 'seaplane_base' AS Water FROM airports
            WHERE lat BETWEEN @lat - @deg AND @lat + @deg AND {LonNear}
              AND type NOT IN ('heliport', 'balloonport')
            """,
            new { lat, lon, deg, dlon = deg / Math.Max(0.1, Math.Cos(lat * Math.PI / 180)) });
        return candidates
            .Select(a => (a, d: Geo.DistanceNm(lat, lon, a.Lat, a.Lon)))
            .Where(x => x.d <= withinNm)
            .OrderBy(x => x.a.Water)
            .ThenBy(x => x.d)
            .Select(x => new AirportRef(x.a.Icao, x.a.Lat, x.a.Lon))
            .FirstOrDefault();
    }

    /// <summary>
    /// The closest airports with a real ICAO code, nearest first. Small fields rarely report the weather,
    /// so a neighbour's report has to do. Which of these have a weather station is only known by asking.
    /// </summary>
    public IReadOnlyList<string> WeatherStationsNear(double lat, double lon, double withinNm = 25)
    {
        var deg = withinNm / 60.0 + 0.05;
        using var c = Open();
        return c.Query<NearRow>(
            $"""
            SELECT ident AS Icao, lat AS Lat, lon AS Lon FROM airports
            WHERE lat BETWEEN @lat - @deg AND @lat + @deg AND {LonNear}
              AND ident GLOB '[A-Z][A-Z][A-Z][A-Z]' AND type IN ('large_airport', 'medium_airport', 'small_airport')
            """,
            new { lat, lon, deg, dlon = deg / Math.Max(0.1, Math.Cos(lat * Math.PI / 180)) })
            .Select(a => (a.Icao, d: Geo.DistanceNm(lat, lon, a.Lat, a.Lon)))
            .Where(x => x.d <= withinNm)
            .OrderBy(x => x.d)
            .Take(12)
            .Select(x => x.Icao)
            .ToList();
    }

    private sealed class NearRow
    {
        public string Icao { get; set; } = "";
        public double Lat { get; set; }
        public double Lon { get; set; }
        public long Water { get; set; }
    }

    public string? GetSetting(string key)
    {
        using var c = Open();
        return c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key = @key", new { key });
    }

    public void SetSetting(string key, string value)
    {
        using var c = Open();
        c.Execute("INSERT INTO settings(key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            new { key, value });
    }

    /// <summary>An airport with its name, elevation and runways, for the flight planner.</summary>
    public PlanAirport? PlanAirport(string icao)
    {
        using var c = Open();
        var a = c.QueryFirstOrDefault<AirportRow>(
            "SELECT ident AS Icao, name AS Name, lat AS Lat, lon AS Lon, elevation_ft AS ElevationFt FROM airports WHERE ident = @icao COLLATE NOCASE",
            new { icao = IcaoCode.Clean(icao) });
        return a is null ? null : new PlanAirport(a.Icao, a.Name, a.Lat, a.Lon, (int)(a.ElevationFt ?? 0), Runways(a.Icao));
    }

    private sealed class AirportRow
    {
        public string Icao { get; set; } = "";
        public string Name { get; set; } = "";
        public double Lat { get; set; }
        public double Lon { get; set; }
        public long? ElevationFt { get; set; }
    }

    public long NavaidCount()
    {
        using var c = Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM navaids");
    }

    /// <summary>Navaids inside the box around the shortest route between two points (plus a margin), for route building.</summary>
    public IReadOnlyList<Navaid> NavaidsBetween(double lat1, double lon1, double lat2, double lon2, double marginNm = 60)
    {
        var m = marginNm / 60.0;
        // A long route bends towards the pole and may cross the 180th meridian, so follow it instead of its two ends.
        var route = RouteMapView.GreatCircle(lat1, lon1, lat2, lon2);
        double minLat = route.Min(p => p.Lat), maxLat = route.Max(p => p.Lat);
        double at = lon1, west = lon1, east = lon1;
        foreach (var (before, after) in route.Zip(route.Skip(1)))
        {
            at += RouteMapView.WrapLon(after.Lon - before.Lon);
            west = Math.Min(west, at);
            east = Math.Max(east, at);
        }
        var mLon = m / Math.Max(0.1, Math.Cos(Math.Max(Math.Abs(minLat), Math.Abs(maxLat)) * Math.PI / 180));
        using var c = Open();
        return c.Query<NavaidRow>(
            $"""
            SELECT ident AS Ident, name AS Name, type AS Type, freq_khz AS FreqKhz, lat AS Lat, lon AS Lon,
                   mag_var_deg AS MagVar, COALESCE(usage, '') AS Usage, COALESCE(associated_airport, '') AS Airport
            FROM navaids
            WHERE lat BETWEEN @minLat AND @maxLat AND {LonNear}
            """,
            new
            {
                minLat = minLat - m, maxLat = maxLat + m,
                lon = RouteMapView.WrapLon((west + east) / 2), dlon = (east - west) / 2 + mLon,
            })
            .Select(n => new Navaid(n.Ident, n.Name, n.Type, n.Lat, n.Lon,
                // MSFS needs the ICAO region; the associated airport's first two letters give it, except in the
                // US: regions there are K1 to K7, which KJFK doesn't tell. Without one the plan uses coordinates.
                n.Airport.Length == 4 && n.Airport[0] is not ('K' or 'k') && char.IsLetter(n.Airport[0]) && char.IsLetter(n.Airport[1]) ? n.Airport[..2].ToUpperInvariant() : null,
                n.Usage, n.FreqKhz, n.MagVar))
            .ToList();
    }

    private sealed class NavaidRow
    {
        public string Ident { get; set; } = "";
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public double? FreqKhz { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }
        public double? MagVar { get; set; }
        public string Usage { get; set; } = "";
        public string Airport { get; set; } = "";
    }

    public long AirportCount()
    {
        using var c = Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM airports");
    }

    public IReadOnlyList<string> Licenses(long pilotId)
    {
        using var c = Open();
        return c.Query<string>("SELECT license_code FROM pilot_licenses WHERE pilot_id = @pilotId", new { pilotId }).ToList();
    }

    public PilotProfile? GetPilot(long id)
    {
        using var c = Open();
        return c.QueryFirstOrDefault<PilotProfile>(
            "SELECT id AS Id, name AS Name, xp AS Xp, cash AS Cash, home_icao AS HomeIcao, current_icao AS CurrentIcao, total_hours AS TotalHours, mode AS Mode FROM pilots WHERE id = @id",
            new { id });
    }

    /// <summary>The career's pilot, or null when no career has been started.</summary>
    public long? FirstPilotId()
    {
        using var c = Open();
        return c.ExecuteScalar<long?>("SELECT id FROM pilots ORDER BY id LIMIT 1");
    }

    /// <summary>Starts a career: the pilot, the starting licenses (single-engine only unless told otherwise) and the mode's starting capital.</summary>
    public long CreatePilot(string name, string homeIcao, GameMode mode, CareerStart? start = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var pid = c.ExecuteScalar<long>(
            """
            INSERT INTO pilots(name, home_icao, current_icao, cash, mode) VALUES (@name, @homeIcao, @homeIcao, @cash, @mode);
            SELECT last_insert_rowid();
            """, new { name, homeIcao, cash = mode.StartingCash, mode = mode.Id.ToString() }, tx);
        c.Execute("INSERT INTO pilot_licenses(pilot_id, license_code) VALUES (@pid, @code)",
            (start ?? CareerStarts.Beginner).Licenses.Select(code => new { pid, code }), tx);
        c.Execute("INSERT INTO transactions(pilot_id, amount, kind, note) VALUES (@pid, @cash, 'grant', @note)",
            new { pid, cash = mode.StartingCash, note = $"Starting capital ({mode.Name})" }, tx);
        tx.Commit();
        return pid;
    }

    /// <summary>OurAirports type of an airport (large_airport, small_airport ...), for landing fees.</summary>
    public string? AirportType(string icao)
    {
        using var c = Open();
        return c.ExecuteScalar<string?>("SELECT type FROM airports WHERE ident = @icao", new { icao });
    }

    public void RenamePilot(long pilotId, string name)
    {
        using var c = Open();
        c.Execute("UPDATE pilots SET name = @name WHERE id = @pilotId", new { name, pilotId });
    }

    /// <summary>Casual mode: moves the pilot (and the active aircraft, if it isn't crewed) to another airport.</summary>
    public void Jump(long pilotId, string icao, long? aircraftId)
    {
        using var c = Open();
        c.Execute("UPDATE pilots SET current_icao = @icao WHERE id = @pilotId", new { icao, pilotId });
        if (aircraftId is { } id)
            c.Execute("UPDATE aircraft SET location_icao = @icao WHERE id = @id AND pilot_id = @pilotId", new { icao, id, pilotId });
    }

    public string BackupPath(string why) => BackupPathFor(Path, why);

    private static string BackupPathFor(string dbPath, string why) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(dbPath)) ?? ".", $"kilicfly-{why}-{DateTime.Now:yyyyMMdd-HHmmss}.db");

    /// <summary>Copies the whole database to <paramref name="backupPath"/>, then deletes the career (airports, navaids and settings stay).</summary>
    public void ResetCareer(string backupPath)
    {
        using var c = Open();
        ResetCareer(c, backupPath);
    }

    private static void ResetCareer(SqliteConnection c, string backupPath)
    {
        c.Execute("VACUUM INTO @backupPath", new { backupPath });
        using var tx = c.BeginTransaction();
        c.Execute("PRAGMA defer_foreign_keys = ON", transaction: tx); // pilots and aircraft point at each other
        foreach (var table in new[]
                 {
                     "flight_saves", "track_points", "flight_events", "ai_flights", "ai_pilots", "companies", "transactions", "daily_goals",
                     "achievements", "airport_reputation", "flight_logs", "jobs", "pilot_licenses", "loans",
                 })
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }, tx) > 0)
                c.Execute($"DELETE FROM {table}", transaction: tx);
        c.Execute("DELETE FROM aircraft WHERE pilot_id IS NOT NULL", transaction: tx);
        c.Execute("UPDATE pilots SET active_aircraft_id = NULL", transaction: tx);
        c.Execute("DELETE FROM pilots", transaction: tx);
        tx.Commit();
    }

    /// <summary>Returns the first pilot, creating one if the database is new.</summary>
    public long EnsurePilot(string name, string homeIcao, int startingCash = 25_000)
    {
        using var c = Open();
        var id = c.ExecuteScalar<long?>("SELECT id FROM pilots ORDER BY id LIMIT 1");
        if (id is { } existing) return existing;

        using var tx = c.BeginTransaction();
        var pid = c.ExecuteScalar<long>(
            """
            INSERT INTO pilots(name, home_icao, current_icao, cash) VALUES (@name, @homeIcao, @homeIcao, @startingCash);
            SELECT last_insert_rowid();
            """, new { name, homeIcao, startingCash }, tx);
        c.Execute("INSERT INTO pilot_licenses(pilot_id, license_code) VALUES (@pid, 'SEP')", new { pid }, tx);
        c.Execute("INSERT INTO transactions(pilot_id, amount, kind, note) VALUES (@pid, @startingCash, 'grant', 'Starting capital')",
            new { pid, startingCash }, tx);
        tx.Commit();
        return pid;
    }
}

public sealed class PilotProfile
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public long Xp { get; set; }
    public long Cash { get; set; }
    public string HomeIcao { get; set; } = "";
    public string CurrentIcao { get; set; } = "";
    public double TotalHours { get; set; }
    public string Mode { get; set; } = "Normal";
    public GameMode GameMode => GameModes.Get(Mode);
}
