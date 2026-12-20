using Dapper;
using KilicFly.Core;

namespace KilicFly.Data;

/// <summary>
/// Cheats for testing and for fun. Every one is written to the ledger as kind 'cheat', so the Finance tab
/// shows what came from cheating.
/// </summary>
public sealed class CheatRepository(Database db)
{
    public void AddCash(long pilotId, long amount)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE pilots SET cash = cash + @amount WHERE id = @pilotId", new { amount, pilotId }, tx);
        c.Execute("INSERT INTO transactions(pilot_id, amount, kind, note) VALUES (@pilotId, @amount, 'cheat', @note)",
            new { pilotId, amount, note = amount >= 0 ? "Cheat: money added" : "Cheat: money removed" }, tx);
        tx.Commit();
    }

    public void AddXp(long pilotId, int xp)
    {
        using var c = db.Open();
        c.Execute("UPDATE pilots SET xp = MAX(0, xp + @xp) WHERE id = @pilotId", new { xp, pilotId });
    }

    /// <summary>Adds (or removes) logged flight hours, which licenses ask for. Never below zero.</summary>
    public void AddHours(long pilotId, double hours)
    {
        using var c = db.Open();
        c.Execute("UPDATE pilots SET total_hours = MAX(0, total_hours + @hours) WHERE id = @pilotId", new { hours, pilotId });
    }

    /// <summary>Sets the pilot's XP to the start of the next rank. False at the top rank.</summary>
    public bool NextRank(long pilotId)
    {
        var xp = db.GetPilot(pilotId)?.Xp ?? 0;
        if (Ranks.Next(xp) is not { } next) return false;
        using var c = db.Open();
        c.Execute("UPDATE pilots SET xp = @xp WHERE id = @pilotId", new { xp = next.MinXp, pilotId });
        return true;
    }

    /// <summary>Every license, for free. Returns how many were new.</summary>
    public int AllLicenses(long pilotId)
    {
        using var c = db.Open();
        return c.Execute("INSERT OR IGNORE INTO pilot_licenses(pilot_id, license_code) SELECT @pilotId, code FROM licenses", new { pilotId });
    }

    /// <summary>Repairs every owned aircraft to 100 % for free. Returns how many needed it.</summary>
    public int RepairAll(long pilotId)
    {
        using var c = db.Open();
        return c.Execute(
            "UPDATE aircraft SET condition_pct = 100, hours_since_check = 0, status = 'available' WHERE pilot_id = @pilotId AND ownership = 'owned' AND condition_pct < 100",
            new { pilotId });
    }

    /// <summary>Clears every open loan without paying. Returns how many.</summary>
    public int ClearLoans(long pilotId, DateTime nowUtc)
    {
        using var c = db.Open();
        return c.Execute("UPDATE loans SET balance = 0, closed_utc = @now WHERE pilot_id = @pilotId AND closed_utc IS NULL",
            new { pilotId, now = nowUtc.ToString("yyyy-MM-dd HH:mm:ss") });
    }

    /// <summary>Top standing (100) with an airport's customers: the biggest board and the best pay there.</summary>
    public void MaxReputation(long pilotId, string icao)
    {
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO airport_reputation(pilot_id, icao, rep) VALUES (@pilotId, @icao, 100)
            ON CONFLICT(pilot_id, icao) DO UPDATE SET rep = 100, updated_utc = datetime('now')
            """, new { pilotId, icao = icao.ToUpperInvariant() });
    }

    /// <summary>Throws away the offers at an airport so the next refresh makes new ones.</summary>
    public int NewBoard(string icao)
    {
        using var c = db.Open();
        return c.Execute("DELETE FROM jobs WHERE dep_icao = @icao COLLATE NOCASE AND status = 'available'", new { icao });
    }
}
