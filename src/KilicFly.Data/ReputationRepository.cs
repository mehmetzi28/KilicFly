using Dapper;
using KilicFly.Core;

namespace KilicFly.Data;

public sealed class ReputationRepository(Database db)
{
    public double Get(long pilotId, string icao)
    {
        using var c = db.Open();
        return c.ExecuteScalar<double?>(
            "SELECT rep FROM airport_reputation WHERE pilot_id = @pilotId AND icao = @icao COLLATE NOCASE",
            new { pilotId, icao }) ?? Reputation.Start;
    }

    /// <summary>Adds <paramref name="change"/> (clamped to 0..100) and returns the new standing.</summary>
    public double Apply(long pilotId, string icao, double change, bool delivered)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var current = c.ExecuteScalar<double?>(
            "SELECT rep FROM airport_reputation WHERE pilot_id = @pilotId AND icao = @icao", new { pilotId, icao }, tx) ?? Reputation.Start;
        var next = Reputation.Apply(current, change);
        c.Execute(
            """
            INSERT INTO airport_reputation(pilot_id, icao, rep, jobs_done, jobs_failed) VALUES (@pilotId, @icao, @next, @done, @failed)
            ON CONFLICT(pilot_id, icao) DO UPDATE SET rep = @next, jobs_done = jobs_done + @done,
                jobs_failed = jobs_failed + @failed, updated_utc = datetime('now')
            """, new { pilotId, icao, next, done = delivered ? 1 : 0, failed = delivered ? 0 : 1 }, tx);
        tx.Commit();
        return next;
    }

    /// <summary>Every airport the pilot has a standing with, best first.</summary>
    public IReadOnlyList<ReputationRow> All(long pilotId)
    {
        using var c = db.Open();
        return c.Query<ReputationRow>(
            """
            SELECT r.icao AS Icao, COALESCE(a.name, '') AS Name, r.rep AS Rep, r.jobs_done AS JobsDone, r.jobs_failed AS JobsFailed
            FROM airport_reputation r LEFT JOIN airports a ON a.ident = r.icao
            WHERE r.pilot_id = @pilotId ORDER BY r.rep DESC
            """, new { pilotId }).ToList();
    }
}

public sealed class ReputationRow
{
    public string Icao { get; set; } = "";
    public string Name { get; set; } = "";
    public double Rep { get; set; }
    public long JobsDone { get; set; }
    public long JobsFailed { get; set; }
    public string RepText => $"{Rep:F0} ({Reputation.Label(Rep)})";
}
