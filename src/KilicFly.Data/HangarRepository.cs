using Dapper;
using KilicFly.Core;
using Microsoft.Data.Sqlite;

namespace KilicFly.Data;

/// <summary>The pilot's aircraft, the catalog, licenses, and every purchase, rental, sale and repair.</summary>
public sealed class HangarRepository(Database db)
{
    private const string TypeColumns =
        """
        t.id AS Id, t.name AS Name, COALESCE(t.icao_type, '') AS IcaoType, t.title_match AS TitleMatch,
        t.license_code AS License, t.seats AS Seats, t.max_payload_lbs AS MaxPayloadLbs, t.max_fuel_lbs AS MaxFuelLbs,
        t.fuel_type AS FuelType, t.burn_lbs_hr AS BurnLbsHr, t.cruise_kts AS CruiseKts, t.range_nm AS RangeNm,
        t.min_runway_ft AS MinRunwayFt, t.unpaved_ok AS UnpavedOk, t.price AS Price, t.rent_per_hour AS RentPerHour
        """;

    public IReadOnlyList<CatalogRow> Catalog()
    {
        using var c = db.Open();
        return c.Query<CatalogRow>($"SELECT {TypeColumns} FROM aircraft_types t ORDER BY t.price").ToList();
    }

    /// <summary>Owned and rented aircraft, the one in use first.</summary>
    public IReadOnlyList<FleetRow> Fleet(long pilotId)
    {
        using var c = db.Open();
        return c.Query<FleetRow>(
            $"""
            SELECT a.id AS AircraftId, a.registration AS Registration, a.ownership AS Ownership,
                   a.location_icao AS LocationIcao, a.airframe_hours AS AirframeHours, a.condition_pct AS ConditionPct,
                   COALESCE(p.active_aircraft_id = a.id, 0) AS Active,
                   COALESCE((SELECT ap.name FROM ai_pilots ap WHERE ap.aircraft_id = a.id AND ap.fired = 0), '') AS CrewName,
                   EXISTS (SELECT 1 FROM ai_flights f WHERE f.aircraft_id = a.id AND f.status = 'flying') AS FlyingFlag, {TypeColumns}
            FROM aircraft a JOIN aircraft_types t ON t.id = a.type_id JOIN pilots p ON p.id = a.pilot_id
            WHERE a.pilot_id = @pilotId AND a.ownership IN ('owned', 'rented')
            ORDER BY Active DESC, a.id
            """, new { pilotId }).ToList();
    }

    public FleetRow? Active(long pilotId) => Fleet(pilotId).FirstOrDefault(a => a.IsActive);

    public IReadOnlyList<LicenseRow> Licenses(long pilotId)
    {
        using var c = db.Open();
        return c.Query<LicenseRow>(
            """
            SELECT l.code AS Code, l.name AS Name, l.min_rank AS MinRank, l.cost AS Cost, l.min_hours AS MinHours,
                   EXISTS (SELECT 1 FROM pilot_licenses pl WHERE pl.pilot_id = @pilotId AND pl.license_code = l.code) AS HeldFlag
            FROM licenses l ORDER BY l.min_rank, l.cost
            """, new { pilotId }).ToList();
    }

    /// <summary>Buys a new aircraft, delivered to the pilot's airport. Returns an error message, or null on success.</summary>
    public string? Buy(long pilotId, long typeId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var (p, t, error) = PilotAndType(c, tx, pilotId, typeId);
        if (error is not null) return error;
        if (p!.Cash < t!.Price) return $"The {t.Name} costs {t.Price:N0} cr; you have {p.Cash:N0} cr.";

        var id = InsertAircraft(c, tx, pilotId, t, "owned", p.CurrentIcao);
        Pay(c, tx, pilotId, -t.Price, "purchase", id, $"Bought {t.Name}");
        c.Execute("UPDATE pilots SET active_aircraft_id = @id WHERE id = @pilotId", new { id, pilotId }, tx);
        tx.Commit();
        return null;
    }

    /// <summary>Rents an aircraft at the pilot's airport, returning any current rental. Paid per hour flown.</summary>
    public string? Rent(long pilotId, long typeId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var (p, t, error) = PilotAndType(c, tx, pilotId, typeId);
        if (error is not null) return error;

        c.Execute("UPDATE aircraft SET ownership = 'market', pilot_id = NULL WHERE pilot_id = @pilotId AND ownership = 'rented'",
            new { pilotId }, tx);
        var id = InsertAircraft(c, tx, pilotId, t!, "rented", p!.CurrentIcao);
        c.Execute("UPDATE pilots SET active_aircraft_id = @id WHERE id = @pilotId", new { id, pilotId }, tx);
        tx.Commit();
        return null;
    }

    /// <summary>Sells an owned aircraft or hands back a rental.</summary>
    public string? Release(long pilotId, long aircraftId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var a = FleetRowById(c, tx, pilotId, aircraftId);
        if (a is null) return "That aircraft is no longer in your hangar.";
        if (Crew(c, tx, aircraftId) is { } crew) return $"{crew} flies {a.Registration}: take them off it in the Company tab first.";

        if (a.Ownership == "owned")
            Pay(c, tx, pilotId, a.SaleValue, "sale", aircraftId, $"Sold {a.Registration} {a.Name}");
        c.Execute("UPDATE aircraft SET ownership = 'market', pilot_id = NULL WHERE id = @aircraftId", new { aircraftId }, tx);
        c.Execute("UPDATE pilots SET active_aircraft_id = NULL WHERE id = @pilotId AND active_aircraft_id = @aircraftId",
            new { pilotId, aircraftId }, tx);
        tx.Commit();
        return null;
    }

    public string? Repair(long pilotId, long aircraftId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var a = FleetRowById(c, tx, pilotId, aircraftId);
        if (a is null) return "That aircraft is no longer in your hangar.";
        if (a.Ownership != "owned") return "Rentals are maintained by their owner.";
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM ai_flights WHERE aircraft_id = @aircraftId AND status = 'flying'", new { aircraftId }, tx) > 0)
            return $"{a.Registration} is flying; repair it after it lands.";
        var cost = a.RepairCost;
        if (cost <= 0) return "It doesn't need any work.";
        var cash = c.ExecuteScalar<long>("SELECT cash FROM pilots WHERE id = @pilotId", new { pilotId }, tx);
        if (cash < cost) return $"Repairs cost {cost:N0} cr; you have {cash:N0} cr.";

        Pay(c, tx, pilotId, -cost, "maintenance", aircraftId, $"Repaired {a.Registration} to 100 %");
        c.Execute("UPDATE aircraft SET condition_pct = 100, hours_since_check = 0, status = 'available' WHERE id = @aircraftId",
            new { aircraftId }, tx);
        tx.Commit();
        return null;
    }

    private static string? Crew(SqliteConnection c, SqliteTransaction tx, long aircraftId) =>
        c.ExecuteScalar<string?>("SELECT name FROM ai_pilots WHERE aircraft_id = @aircraftId AND fired = 0", new { aircraftId }, tx);

    public void SetActive(long pilotId, long aircraftId)
    {
        using var c = db.Open();
        c.Execute(
            """
            UPDATE pilots SET active_aircraft_id = @aircraftId
            WHERE id = @pilotId AND EXISTS (SELECT 1 FROM aircraft WHERE id = @aircraftId AND pilot_id = @pilotId)
              AND NOT EXISTS (SELECT 1 FROM ai_pilots WHERE aircraft_id = @aircraftId AND fired = 0)
            """, new { pilotId, aircraftId });
    }

    public string? BuyLicense(long pilotId, string code)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var l = c.QueryFirstOrDefault<LicenseRow>(
            "SELECT code AS Code, name AS Name, min_rank AS MinRank, cost AS Cost, min_hours AS MinHours FROM licenses WHERE code = @code",
            new { code }, tx);
        if (l is null) return "Unknown license.";
        var p = c.QueryFirst<PilotMoney>("SELECT cash AS Cash, xp AS Xp, total_hours AS Hours FROM pilots WHERE id = @pilotId", new { pilotId }, tx);
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM pilot_licenses WHERE pilot_id = @pilotId AND license_code = @code", new { pilotId, code }, tx) > 0)
            return "You already hold it.";
        var rank = Ranks.For(p.Xp);
        if (rank.Number < l.MinRank) return $"{l.Name} needs rank {Ranks.All.First(r => r.Number >= l.MinRank).Title}.";
        if (p.Hours < l.MinHours) return $"{l.Name} needs {l.MinHours:F0} flight hours; you have {p.Hours:F1}.";
        if (p.Cash < l.Cost) return $"Training costs {l.Cost:N0} cr; you have {p.Cash:N0} cr.";

        c.Execute("INSERT INTO pilot_licenses(pilot_id, license_code) VALUES (@pilotId, @code)", new { pilotId, code }, tx);
        if (l.Cost > 0)
            c.Execute("INSERT INTO transactions(pilot_id, amount, kind, ref_table, note) VALUES (@pilotId, @amount, 'license', 'licenses', @note)",
                new { pilotId, amount = -l.Cost, note = $"{l.Code} training" }, tx);
        c.Execute("UPDATE pilots SET cash = cash - @cost WHERE id = @pilotId", new { pilotId, cost = l.Cost }, tx);
        tx.Commit();
        return null;
    }

    // ---------- helpers ----------

    private static (PilotMoney? Pilot, CatalogRow? Type, string? Error) PilotAndType(SqliteConnection c, SqliteTransaction tx, long pilotId, long typeId)
    {
        var p = c.QueryFirstOrDefault<PilotMoney>(
            "SELECT cash AS Cash, xp AS Xp, total_hours AS Hours, current_icao AS CurrentIcao FROM pilots WHERE id = @pilotId", new { pilotId }, tx);
        var t = c.QueryFirstOrDefault<CatalogRow>($"SELECT {TypeColumns} FROM aircraft_types t WHERE t.id = @typeId", new { typeId }, tx);
        if (p is null || t is null) return (p, t, "Unknown pilot or aircraft type.");
        var held = c.ExecuteScalar<long>("SELECT COUNT(*) FROM pilot_licenses WHERE pilot_id = @pilotId AND license_code = @lic",
            new { pilotId, lic = t.License }, tx) > 0;
        return held ? (p, t, null) : (p, t, $"The {t.Name} needs the {t.License} license.");
    }

    private static FleetRow? FleetRowById(SqliteConnection c, SqliteTransaction tx, long pilotId, long aircraftId) =>
        c.QueryFirstOrDefault<FleetRow>(
            $"""
            SELECT a.id AS AircraftId, a.registration AS Registration, a.ownership AS Ownership,
                   a.location_icao AS LocationIcao, a.airframe_hours AS AirframeHours, a.condition_pct AS ConditionPct,
                   0 AS Active, {TypeColumns}
            FROM aircraft a JOIN aircraft_types t ON t.id = a.type_id
            WHERE a.id = @aircraftId AND a.pilot_id = @pilotId AND a.ownership IN ('owned', 'rented')
            """, new { pilotId, aircraftId }, tx);

    private static long InsertAircraft(SqliteConnection c, SqliteTransaction tx, long pilotId, CatalogRow t, string ownership, string icao)
    {
        // Returned rentals keep their row, so registrations get used up: three letters (17,576), then a number.
        string reg;
        var tries = 0;
        do
        {
            reg = $"TC-{Letter()}{Letter()}{Letter()}";
            if (++tries > 200) reg += Random.Shared.Next(10, 100);
        }
        while (c.ExecuteScalar<long>("SELECT COUNT(*) FROM aircraft WHERE registration = @reg", new { reg }, tx) > 0);
        static char Letter() => (char)('A' + Random.Shared.Next(26));

        return c.ExecuteScalar<long>(
            """
            INSERT INTO aircraft(type_id, pilot_id, registration, ownership, location_icao, fuel_lbs)
            VALUES (@typeId, @pilotId, @reg, @ownership, @icao, 0);
            SELECT last_insert_rowid();
            """, new { typeId = t.Id, pilotId, reg, ownership, icao }, tx);
    }

    private static void Pay(SqliteConnection c, SqliteTransaction tx, long pilotId, long amount, string kind, long aircraftId, string note)
    {
        c.Execute("UPDATE pilots SET cash = cash + @amount WHERE id = @pilotId", new { pilotId, amount }, tx);
        c.Execute("INSERT INTO transactions(pilot_id, amount, kind, ref_table, ref_id, note) VALUES (@pilotId, @amount, @kind, 'aircraft', @aircraftId, @note)",
            new { pilotId, amount, kind, aircraftId, note }, tx);
    }

    private sealed class PilotMoney
    {
        public long Cash { get; set; }
        public long Xp { get; set; }
        public double Hours { get; set; }
        public string CurrentIcao { get; set; } = "";
    }
}

/// <summary>A catalog entry as read from SQLite (mutable, so Dapper copes with SQLite's loose types).</summary>
public class CatalogRow
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string IcaoType { get; set; } = "";
    public string TitleMatch { get; set; } = "";
    public string License { get; set; } = "";
    public long Seats { get; set; }
    public long MaxPayloadLbs { get; set; }
    public long MaxFuelLbs { get; set; }
    public string FuelType { get; set; } = "";
    public long BurnLbsHr { get; set; }
    public long CruiseKts { get; set; }
    public long RangeNm { get; set; }
    public long MinRunwayFt { get; set; }
    public long UnpavedOk { get; set; }
    public long Price { get; set; }
    public long RentPerHour { get; set; }

    public AircraftType ToType() => new(Id, Name, IcaoType, TitleMatch, License, (int)Seats, (int)MaxPayloadLbs, (int)MaxFuelLbs,
        FuelType, (int)BurnLbsHr, (int)CruiseKts, (int)RangeNm, (int)MinRunwayFt, UnpavedOk != 0, (int)Price, (int)RentPerHour);

    public string PriceText => $"{Price:N0} cr";
    /// <summary>The career mode's cost factor (Casual 0.5), set by the app so the shown rent is what you pay.</summary>
    public double CostFactor { get; set; } = 1;
    public long EffectiveRent => (long)Math.Round(RentPerHour * CostFactor);
    public string RentText => $"{EffectiveRent:N0}/h";
    public string SpecText => Seats > 1 || MaxPayloadLbs > 500
        ? $"{Seats} seats, {MaxPayloadLbs:N0} lb, {RangeNm:N0} nm, {CruiseKts} kt"
        : $"{MaxPayloadLbs:N0} lb, {RangeNm:N0} nm, {CruiseKts} kt";

    // Wording for the hangar cards. LicenseHeld, LicenseName and Cash are set by the app.
    public bool LicenseHeld { get; set; } = true;
    public string LicenseName { get; set; } = "";
    public long Cash { get; set; }
    public string LoadText => $"{(Seats > 0 ? JobBoardView.Passengers(Seats) + ", " : "")}{MaxPayloadLbs:N0} lb";
    public string RangeText => $"{RangeNm:N0} nm at {CruiseKts} kt";
    public string RunwayText => $"Runway {MinRunwayFt:N0} ft{(UnpavedOk != 0 ? "" : ", paved")}";
    public string RentPriceText => $"{EffectiveRent:N0} cr/h";
    public bool CanRent => LicenseHeld;
    public bool CanBuy => LicenseHeld && Cash >= Price;
    public string BuyHint => !LicenseHeld ? $"Needs the {LicenseName} license"
        : Cash < Price ? $"You need {Price - Cash:N0} cr more to buy" : "";
}

public sealed class FleetRow : CatalogRow
{
    public long AircraftId { get; set; }
    public string Registration { get; set; } = "";
    public string Ownership { get; set; } = "";
    public string LocationIcao { get; set; } = "";
    public double AirframeHours { get; set; }
    public double ConditionPct { get; set; }
    public long Active { get; set; }
    public bool IsActive => Active != 0;
    public string CrewName { get; set; } = "";
    public long FlyingFlag { get; set; }
    public bool HasCrew => CrewName.Length > 0;

    public bool IsRented => Ownership == "rented";
    public bool Grounded => !IsRented && ConditionPct < HangarRules.GroundedBelowPct;
    public int RepairCost => IsRented ? 0 : HangarRules.RepairCost(ToType(), ConditionPct);
    public int SaleValue => IsRented ? 0 : HangarRules.SaleValue(ToType(), ConditionPct);

    public string OwnershipText => IsRented ? $"Rented, {EffectiveRent:N0}/h"
        : HasCrew ? $"Owned, {(FlyingFlag != 0 ? "flying" : "flown")} by {CrewName}" : "Owned";
    public string ConditionText => IsRented ? "\u2013" : $"{ConditionPct:F0} %{(Grounded ? " grounded" : ConditionPct < HangarRules.WarnBelowPct ? " worn" : "")}";
    public string ValueText => IsRented ? "\u2013" : $"{SaleValue:N0} cr";
    public string ReleaseText => IsRented ? "Return" : "Sell";
    public string ActiveText => IsActive ? "In use" : HasCrew ? "Crewed" : "Use";
    public bool HasCondition => !IsRented;
    public string ConditionLine => IsRented ? $"Rented at {EffectiveRent:N0} cr/h"
        : $"Condition {ConditionPct:F0}%{(Grounded ? ", grounded" : ConditionPct < HangarRules.WarnBelowPct ? ", worn" : "")}";
    /// <summary>"Good", "Warn" or "Bad", for the color of the condition.</summary>
    public string ConditionLevel => IsRented ? "None" : Grounded ? "Bad" : ConditionPct < HangarRules.WarnBelowPct ? "Warn" : "Good";
    public bool CanRepair => RepairCost > 0;
    public string RepairText => $"Repair for {RepairCost:N0} cr";
    public bool CanUse => !IsActive && !HasCrew;
    public string PlaceText => $"{Name}, at {LocationIcao}";
    public string WorthText => IsRented ? "You pay per hour flown, plus fuel."
        : $"{AirframeHours:N1} airframe hours. Worth {SaleValue:N0} cr today.";
    public string CrewText => HasCrew ? $"{(FlyingFlag != 0 ? "Flying with" : "Flown by")} {CrewName}" : "";
    public string Summary => $"{Registration} {Name} ({(IsRented ? "rented" : $"owned, {ConditionPct:F0} %")}) at {LocationIcao}";
}

public sealed class LicenseRow
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public long MinRank { get; set; }
    public long Cost { get; set; }
    public double MinHours { get; set; }
    public long HeldFlag { get; set; }
    public bool Held => HeldFlag != 0;

    public string RankText => Ranks.All.FirstOrDefault(r => r.Number >= MinRank)?.Title ?? $"Rank {MinRank}";
    public string NeedsText => $"{RankText}, {MinHours:F0} h";
    public string CostText => Cost == 0 ? "free" : $"{Cost:N0} cr";
    /// <summary>What the pilot still needs for it, empty when nothing (set by the app from <see cref="Missing"/>).</summary>
    public string MissingText { get; set; } = "";
    /// <summary>How many aircraft it lets you fly (set by the app).</summary>
    public int AircraftCount { get; set; }
    public string CountText => $"{AircraftCount} aircraft";
    /// <summary>"Multi-Engine Piston" as "Multi-engine piston".</summary>
    public string Title => Name.Length == 0 ? Code : Name[..1] + Name[1..].ToLowerInvariant();
    public string StepText => Held ? "You hold this license" : $"Needs {RankText}, {MinHours:F0} h";
    public string TrainText => Cost == 0 ? "Train for free" : $"Train for {Cost:N0} cr";

    /// <summary>What still stands between the pilot and this license, or empty when training can start.</summary>
    public string Missing(long rankNumber, double hours, long cash)
    {
        if (Held) return "";
        var needs = new List<string>();
        if (rankNumber < MinRank) needs.Add($"the rank {RankText}");
        if (hours < MinHours) needs.Add($"{MinHours - hours:N1} more flight hours");
        if (cash < Cost) needs.Add($"{Cost - cash:N0} cr more");
        return needs.Count switch
        {
            0 => "",
            1 => $"You need {needs[0]}.",
            _ => $"You need {string.Join(", ", needs.Take(needs.Count - 1))} and {needs[^1]}.",
        };
    }
}
