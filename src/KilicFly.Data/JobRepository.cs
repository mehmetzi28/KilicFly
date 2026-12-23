using System.Globalization;
using Dapper;
using KilicFly.Core;

namespace KilicFly.Data;

/// <summary>The job board: generated offers per airport, accepted contracts and their outcome.</summary>
public sealed class JobRepository(Database db)
{
    private const string SqlTime = "yyyy-MM-dd HH:mm:ss"; // same text format as SQLite's datetime('now')

    /// <summary>Available, unexpired jobs from an airport, best paying first.</summary>
    public IReadOnlyList<JobRow> Board(string icao)
    {
        using var c = db.Open();
        return c.Query<JobRow>(
            """
            SELECT j.id AS Id, j.kind AS Kind, j.dep_icao AS Dep, j.arr_icao AS Arr, COALESCE(a.name, '') AS ArrName,
                   j.distance_nm AS DistanceNm, j.payload_lbs AS PayloadLbs, j.pax AS Pax, COALESCE(j.cargo_desc, '') AS Description,
                   COALESCE(a.lat, 0) AS ArrLat, COALESCE(a.lon, 0) AS ArrLon,
                   COALESCE(a.longest_rwy_ft, 0) AS ArrRunwayFt, COALESCE(a.has_paved_rwy, 0) AS ArrPaved,
                   j.reward AS Reward, j.xp_reward AS Xp, j.time_limit_min AS TimeLimitMin, j.expires_utc AS ExpiresUtc,
                   j.required_license AS License, j.status AS Status, j.mission AS MissionJson
            FROM jobs j LEFT JOIN airports a ON a.ident = j.arr_icao
            WHERE j.dep_icao = @icao COLLATE NOCASE AND j.status = 'available' AND j.expires_utc > datetime('now')
            ORDER BY j.reward DESC
            """, new { icao }).ToList();
    }

    public JobRow? Get(long id)
    {
        using var c = db.Open();
        return c.QueryFirstOrDefault<JobRow>(
            """
            SELECT id AS Id, kind AS Kind, dep_icao AS Dep, arr_icao AS Arr, distance_nm AS DistanceNm, payload_lbs AS PayloadLbs,
                   pax AS Pax, COALESCE(cargo_desc, '') AS Description, reward AS Reward, xp_reward AS Xp,
                   time_limit_min AS TimeLimitMin, expires_utc AS ExpiresUtc, required_license AS License, status AS Status, mission AS MissionJson
            FROM jobs WHERE id = @id
            """, new { id });
    }

    // True for jobs (table jobs) whose destination has a runway the aircraft can use.
    private const string UsableRunway =
        "EXISTS (SELECT 1 FROM airports a WHERE a.ident = jobs.arr_icao AND a.longest_rwy_ft >= @runway AND (a.has_paved_rwy = 1 OR @unpaved))";

    /// <summary>Tops the board at an airport up to <paramref name="target"/> offers. Returns how many were added.</summary>
    public int EnsureBoard(AirportRef origin, AircraftClass ac, int rank, int target = 12, Random? rng = null, double payMultiplier = 1,
        bool replaceMismatched = true)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM jobs WHERE status = 'available' AND expires_utc <= datetime('now')");
        var fit = new
        {
            icao = origin.Icao, lic = ac.License, payload = ac.MaxPayloadLbs, seats = ac.Seats, range = ac.RangeNm,
            runway = ac.MinRunwayFt, unpaved = ac.UnpavedOk,
        };
        // Offers made for a different aircraft (another class, more than this one can carry, or a runway it can't use)
        // make way for new ones.
        if (replaceMismatched) c.Execute(
            $"""
            DELETE FROM jobs WHERE dep_icao = @icao AND status = 'available'
              AND (required_license <> @lic OR payload_lbs > @payload OR pax > @seats OR distance_nm > @range OR (mission IS NULL AND NOT {UsableRunway}))
            """, fit);
        if (replaceMismatched)
            foreach (var (id, json) in c.Query<(long, string)>("SELECT id, mission FROM jobs WHERE dep_icao = @icao AND status = 'available' AND kind = 'supply'", new { icao = origin.Icao }).ToList())
                if (Mission.FromJson(json) is not { } run || !MissionGenerator.StripsFit(run, ac)) c.Execute("DELETE FROM jobs WHERE id = @id", new { id });
        long have;
        if (replaceMismatched)
            have = c.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM jobs WHERE dep_icao = @icao AND status = 'available'", new { icao = origin.Icao });
        else
        {
            // An AI pilot's aircraft: leave the player's offers alone and make sure a few fit this aircraft.
            have = c.ExecuteScalar<long>(
                $"""
                SELECT COUNT(*) FROM jobs WHERE dep_icao = @icao AND status = 'available' AND mission IS NULL AND required_license = @lic
                  AND payload_lbs <= @payload AND pax <= @seats AND distance_nm <= @range AND {UsableRunway}
                """, fit);
            target = Math.Min(target, 6);
        }
        rng ??= Random.Shared;
        IReadOnlyList<JobAirport>? candidates = null;
        IReadOnlyList<JobAirport> Nearby() => candidates ??= Candidates(origin, ac.RangeNm * 0.8);
        var offers = new List<JobOffer>();
        // The board always has one mission of each kind that suits the aircraft. AI pilots don't fly them.
        if (replaceMismatched && MissionGenerator.Suits(ac))
        {
            var there = c.Query<string>("SELECT kind FROM jobs WHERE dep_icao = @icao AND status = 'available' AND mission IS NOT NULL", new { icao = origin.Icao }).ToHashSet();
            var elevation = c.ExecuteScalar<long?>("SELECT elevation_ft FROM airports WHERE ident = @icao", new { icao = origin.Icao }) ?? 0;
            foreach (var kind in MissionGenerator.Kinds.Where(k => !there.Contains(KindCode(k))))
                if (MissionGenerator.Make(kind, origin, (int)elevation, Nearby(), ac, rank, rng, DateTime.UtcNow, payMultiplier) is { } m) offers.Add(m);
        }
        var more = target - have - offers.Count;
        if (more > 0) offers.AddRange(JobGenerator.Generate(origin, Nearby(), ac, rank, (int)more, rng, DateTime.UtcNow, payMultiplier));
        if (offers.Count == 0) return 0;

        Insert(c, offers);
        return offers.Count;
    }

    /// <summary>
    /// Puts jobs to an airport the pilot asked for on the board, up to <see cref="JobGenerator.RequestedOffers"/> of them.
    /// Problem says why there are none.
    /// </summary>
    public (int Added, string? Problem) Request(AirportRef origin, string destIcao, AircraftClass ac, int rank, Random? rng = null, double payMultiplier = 1)
    {
        using var c = db.Open();
        var row = c.QueryFirstOrDefault<CandidateRow>(
            """
            SELECT ident AS Icao, name AS Name, lat AS Lat, lon AS Lon, type AS Type, longest_rwy_ft AS LongestRunwayFt, has_paved_rwy AS Paved
            FROM airports WHERE ident = @destIcao COLLATE NOCASE
            """, new { destIcao = IcaoCode.Clean(destIcao) });
        if (row is null) return (0, $"Unknown airport: {destIcao}");
        var dest = row.ToAirport();
        if (JobGenerator.DestinationProblem(origin, dest, ac) is { } why) return (0, why);

        var have = c.ExecuteScalar<long>(
            """
            SELECT COUNT(*) FROM jobs WHERE dep_icao = @dep AND arr_icao = @arr AND status = 'available' AND expires_utc > datetime('now')
              AND required_license = @lic AND payload_lbs <= @payload AND pax <= @seats
            """, new { dep = origin.Icao, arr = dest.Icao, lic = ac.License, payload = ac.MaxPayloadLbs, seats = ac.Seats });
        var offers = JobGenerator.GenerateTo(origin, dest, ac, rank, (int)Math.Max(0, JobGenerator.RequestedOffers - have),
            rng ?? Random.Shared, DateTime.UtcNow, payMultiplier);
        Insert(c, offers);
        return (offers.Count, null);
    }

    private static string KindCode(JobKind kind) => kind.ToString().ToLowerInvariant();

    internal static void Insert(Microsoft.Data.Sqlite.SqliteConnection c, IReadOnlyList<JobOffer> offers)
    {
        using var tx = c.BeginTransaction();
        foreach (var o in offers)
            c.Execute(
                """
                INSERT INTO jobs(kind, dep_icao, arr_icao, distance_nm, pax, payload_lbs, cargo_desc, required_license,
                                 min_rank, reward, xp_reward, time_limit_min, expires_utc, mission)
                VALUES (@kind, @Dep, @Arr, @DistanceNm, @Pax, @PayloadLbs, @Description, @License,
                        1, @Reward, @Xp, @TimeLimitMin, @expires, @mission)
                """,
                new
                {
                    kind = KindCode(o.Kind), mission = o.Mission?.ToJson(), o.Dep, o.Arr, o.DistanceNm, o.Pax, o.PayloadLbs, o.Description,
                    o.License, o.Reward, o.Xp, o.TimeLimitMin, expires = o.ExpiresUtc.ToString(SqlTime, CultureInfo.InvariantCulture),
                }, tx);
        tx.Commit();
    }

    /// <summary>Airports within range that have runway data, as generator candidates.</summary>
    public IReadOnlyList<JobAirport> Candidates(AirportRef origin, double withinNm)
    {
        var dLat = withinNm / 60.0;
        // Meridians crowd together towards the poles, so measure the width at the far edge; past a pole every longitude counts.
        var edge = Math.Abs(origin.Lat) + dLat;
        var dlon = edge >= 85 ? 360 : dLat / Math.Cos(edge * Math.PI / 180);
        using var c = db.Open();
        return c.Query<CandidateRow>(
            $"""
            SELECT ident AS Icao, name AS Name, lat AS Lat, lon AS Lon, type AS Type,
                   longest_rwy_ft AS LongestRunwayFt, has_paved_rwy AS Paved, COALESCE(municipality, '') AS Town
            FROM airports
            WHERE type IN ('small_airport', 'medium_airport', 'large_airport')
              AND longest_rwy_ft IS NOT NULL
              AND name NOT LIKE '%Air Base%' AND name NOT LIKE '%Airbase%' AND name NOT LIKE '%Air Force%' AND name NOT LIKE '%Military%'
              AND lat BETWEEN @minLat AND @maxLat AND {Database.LonNear}
            """,
            new { minLat = origin.Lat - dLat, maxLat = origin.Lat + dLat, lon = origin.Lon, dlon })
            .Select(r => r.ToAirport())
            .ToList();
    }

    public bool Accept(long jobId, long pilotId)
    {
        using var c = db.Open();
        return c.Execute(
            "UPDATE jobs SET status = 'in_progress', pilot_id = @pilotId, accepted_utc = datetime('now') WHERE id = @jobId AND status = 'available'",
            new { jobId, pilotId }) == 1;
    }

    public void Finish(long jobId, bool delivered, long? flightId = null)
    {
        using var c = db.Open();
        c.Execute("UPDATE jobs SET status = @status, flight_id = COALESCE(@flightId, flight_id) WHERE id = @jobId",
            new { jobId, flightId, status = delivered ? "completed" : "failed" });
    }

    /// <summary>Puts an accepted job back on the board (a multi-job flight that couldn't start, or a flight given up).</summary>
    public void Unaccept(long jobId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        // The given-up flight stays in the logbook without the job: offers get deleted when they expire, and a
        // logbook entry that still pointed at one would block that.
        if (c.Execute("UPDATE jobs SET status = 'available', pilot_id = NULL, accepted_utc = NULL WHERE id = @jobId AND status = 'in_progress'", new { jobId }, tx) > 0)
            c.Execute("UPDATE flight_logs SET job_id = NULL WHERE job_id = @jobId", new { jobId }, tx);
        tx.Commit();
    }

    /// <summary>Fails contracts left 'in progress' by a closed app, except <paramref name="keep"/>, those of the flight that carries on.</summary>
    public int FailAbandoned(IReadOnlyList<long>? keep = null)
    {
        using var c = db.Open();
        // Jobs that AI pilots are flying stay in progress.
        return c.Execute(
            """
            UPDATE jobs SET status = 'failed' WHERE status = 'in_progress'
              AND id NOT IN (SELECT job_id FROM ai_flights WHERE status = 'flying' AND job_id IS NOT NULL)
              AND id NOT IN @keep
            """, new { keep = keep ?? [] });
    }

    private sealed class CandidateRow
    {
        public string Icao { get; set; } = "";
        public string Name { get; set; } = "";
        public double Lat { get; set; }
        public double Lon { get; set; }
        public string Type { get; set; } = "";
        public long? LongestRunwayFt { get; set; }
        public long Paved { get; set; }
        public string Town { get; set; } = "";

        public JobAirport ToAirport() => new(Icao, Name, Lat, Lon, Type, (int?)LongestRunwayFt, Paved != 0, Town.Trim());
    }
}

public sealed class JobRow : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private bool _picked;
    /// <summary>Picked to fly together with other jobs to the same place.</summary>
    public bool Picked
    {
        get => _picked;
        set
        {
            if (_picked == value) return;
            _picked = value;
            Changed(nameof(Picked), nameof(PickText));
        }
    }
    public string PickText => Picked ? "Added" : "Add";

    private string _addProblem = "";
    /// <summary>Why it can't join the jobs already added (set by the app), empty if it can.</summary>
    public string AddProblem
    {
        get => _addProblem;
        set
        {
            if (_addProblem == value) return;
            _addProblem = value;
            Changed(nameof(AddProblem), nameof(CanAdd), nameof(AddTip));
        }
    }
    public bool CanAdd => AddProblem.Length == 0;
    public string AddTip => CanAdd ? "Carry it together with other jobs to the same airport" : AddProblem;

    private void Changed(params string[] names)
    {
        foreach (var n in names) PropertyChanged?.Invoke(this, new(n));
    }

    public BundleItem ToBundleItem() => new(Id, Dep, Arr, DistanceNm, (int)PayloadLbs, (int)Pax, License, TimeLimitMin, IsMission);

    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string Dep { get; set; } = "";
    public string Arr { get; set; } = "";
    public string ArrName { get; set; } = "";
    public double ArrLat { get; set; }
    public double ArrLon { get; set; }
    public long ArrRunwayFt { get; set; }
    public long ArrPaved { get; set; }
    /// <summary>True when the destination's runway is long and hard enough for the aircraft.</summary>
    public bool RunwayFits(AircraftType t) => ArrRunwayFt >= t.MinRunwayFt && (ArrPaved != 0 || t.UnpavedOk);
    public double DistanceNm { get; set; }
    public long PayloadLbs { get; set; }
    public long Pax { get; set; }
    public string Description { get; set; } = "";
    public long Reward { get; set; }
    public long Xp { get; set; }
    public long? TimeLimitMin { get; set; }
    public string ExpiresUtc { get; set; } = "";
    public string License { get; set; } = "";
    public string Status { get; set; } = "";

    public string? MissionJson { get; set; }
    private Mission? _mission;
    /// <summary>What to do in the air on a mission; null for other jobs.</summary>
    public Mission? Mission => _mission ??= Mission.FromJson(MissionJson);
    public bool IsMission => Mission.IsMission(JobKind);

    /// <summary>Why the pilot can't fly this job now (set by the app), empty if they can.</summary>
    public string Problem { get; set; } = "";
    public bool CanFly => Problem.Length == 0;

    public JobKind JobKind => Enum.TryParse<JobKind>(Kind, true, out var k) ? k : JobKind.Cargo;
    public string KindText => KindName(JobKind);
    public static string KindName(JobKind kind) => kind switch
    {
        JobKind.Charter => "Charter",
        JobKind.Bush => "Bush",
        JobKind.Medical => "Medical",
        JobKind.Sightseeing => "Sightseeing tour",
        JobKind.Skydiving => "Skydiving",
        JobKind.Rescue => "Search and rescue",
        JobKind.Supply => "Bush supply run",
        _ => "Cargo",
    };
    /// <summary>Destination weather and its extra pay (set by the app after a METAR fetch).</summary>
    public string WeatherText { get; private set; } = "";
    /// <summary>VFR, MVFR, IFR or LIFR; empty when unknown.</summary>
    public string WeatherCategory { get; private set; } = "";
    public double WeatherFactor { get; private set; } = 1;

    public void SetWeather(Metar? there, double factor)
    {
        WeatherCategory = there?.Category.ToString() ?? "";
        WeatherFactor = factor;
        WeatherText = WeatherCategory + (factor > 1 ? $"{(there is null ? "Weather" : "")} +{Math.Round((factor - 1) * 100)}%" : "");
        Changed(nameof(WeatherCategory), nameof(WeatherFactor), nameof(WeatherText));
    }

    // Wording for the job cards.
    public string Title => IsMission ? KindText : ArrName.Length > 0 ? JobBoardView.ShortAirportName(ArrName) : Arr;
    /// <summary>The real airline flight this job is, if it is one.</summary>
    public AirlineFlight? Airline { get; set; }
    public string WhatText => IsMission ? Description : $"{(Airline is { } f ? $"{f.Airline} {f.Name}" : KindText)}: {JobBoardView.ReadableDescription(Description)}, {PayloadLbs:N0} lb";
    public string PlaceText => JobKind == JobKind.Skydiving ? "Near the airport and back"
        : IsMission ? $"Round trip, {DistanceNm:F0} nm" : $"{Arr}, {DistanceNm:F0} nm";
    public bool HasLimit => TimeLimitMin is not null;
    /// <summary>The time limit in this career mode, in minutes.</summary>
    public double? LimitMinutes => TimeLimitMin * DeadlineFactor;
    public string TimeText => LimitMinutes is { } m ? $"Deliver in {JobBoardView.Duration(m)}" : $"Open for {ExpiresText}";
    public string LoadText => Pax > 0 ? $"{Pax} pax ({PayloadLbs:N0} lb)" : $"{PayloadLbs:N0} lb";
    public string DistanceText => $"{DistanceNm:F0} nm";
    public string RewardText => $"{Reward:N0} cr";
    /// <summary>The career mode's deadline factor (Casual gives 50 % longer), so the board shows the real limit.</summary>
    public double DeadlineFactor { get; set; } = 1;
    public string LimitText => TimeLimitMin is { } m && (long)Math.Round(m * DeadlineFactor) is var t ? $"{t / 60}:{t % 60:00}" : "";
    public string ExpiresText => DateTime.TryParse(ExpiresUtc, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var e)
        ? FormatLeft(e - DateTime.UtcNow) : "";

    private static string FormatLeft(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h" : $"{Math.Max(0, (int)t.TotalMinutes)} min";
}
