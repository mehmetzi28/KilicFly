using KilicFly.Core;

namespace KilicFly.Data;

/// <summary>
/// One pass of the company clock: pays salaries, lands AI flights that are due, and sends idle on-duty
/// AI pilots on the best job their aircraft can fly. Call it every half minute and on start-up; it
/// catches up on whatever happened while the app was closed.
/// </summary>
public sealed class CompanyOperations(Database db)
{
    private readonly CompanyRepository _company = new(db);
    private readonly JobRepository _jobs = new(db);
    private readonly ReputationRepository _reputation = new(db);

    /// <summary>The most landings handled in one pass; the rest follow on the next tick.</summary>
    public const int MaxRounds = 200;

    public IReadOnlyList<string> Tick(long pilotId, DateTime nowUtc, Random rng)
    {
        var log = new List<string>();
        if (_company.Get(pilotId) is null) return log;
        var mode = db.GetPilot(pilotId)?.GameMode ?? GameModes.Normal;
        var types = HangarRules.Catalog.ToDictionary(t => t.Id);

        // Replays the company's day: a pilot who landed while KilicFly was closed takes off again from the
        // moment they landed, not from now, so a long break earns as much as it costs in salaries.
        var landedAt = new Dictionary<long, DateTime>();
        var catchUp = 0;
        long catchUpNet = 0;
        for (var round = 0; round < MaxRounds; round++)
        {
            var due = _company.Flying(pilotId).Where(f => CompanyRepository.FromSql(f.EndUtc) <= nowUtc).ToList();
            foreach (var f in due)
            {
                if (!types.TryGetValue(f.TypeId, out var type)) continue;
                var end = CompanyRepository.FromSql(f.EndUtc);
                var hours = (end - CompanyRepository.FromSql(f.StartUtc)).TotalHours;
                var fuelFactor = MarketEvents.FuelPriceFactor(f.Dep, DateOnly.FromDateTime(CompanyRepository.FromSql(f.StartUtc)));
                // The career mode applies to the company too: cheaper fuel and slower wear in Casual, faster wear in Realism.
                var r = Company.Fly(rng, (int)f.Skill, f.ConditionPct, (int)f.Reward, type, hours, fuelFactor * mode.CostFactor);
                r = r with { ConditionLoss = Math.Round(r.ConditionLoss * mode.WearFactor, 2) };
                _company.Complete(pilotId, f, r);
                var change = Reputation.Change(true, r.Score, late: false, hardLanding: r.Incident is not null, aborted: false);
                _reputation.Apply(pilotId, f.Dep, change, delivered: true);
                _reputation.Apply(pilotId, f.Arr, change / 2, delivered: true);
                landedAt[f.AiPilotId] = end;
                if (nowUtc - end > TimeSpan.FromMinutes(5)) { catchUp++; catchUpNet += r.Net; continue; }
                log.Add($"{f.PilotName} landed {f.Registration} at {f.Arr}: score {r.Score}, net {r.Net:+#,0;-#,0} cr" +
                        (r.Incident is null ? "." : $". Incident: {r.Incident}."));
            }

            var rank = Ranks.For(db.GetPilot(pilotId)?.Xp ?? 0).Number;
            foreach (var p in _company.ReadyToFly(pilotId))
            {
                var aircraft = new HangarRepository(db).Fleet(pilotId).FirstOrDefault(a => a.AircraftId == p.AircraftId);
                var origin = aircraft is null ? null : db.FindAirport(aircraft.LocationIcao);
                if (aircraft is null || origin is null) continue;

                var type = aircraft.ToType();
                var rep = _reputation.Get(pilotId, origin.Icao);
                _jobs.EnsureBoard(origin, type.AsClass(), rank, Reputation.BoardSize(rep), rng, Reputation.PayMultiplier(rep) * mode.PayFactor, replaceMismatched: false);
                var job = _jobs.Board(origin.Icao)
                    .Where(j => !j.IsMission)
                    .Where(j => j.TimeLimitMin is null) // AI pilots leave deadline work to you
                    .Where(j => j.RunwayFits(type))
                    .Where(j => HangarRules.JobProblem(type, (int)j.PayloadLbs, (int)j.Pax, j.DistanceNm, j.License) is null)
                    .OrderByDescending(j => j.Reward / Company.BlockHours(j.DistanceNm, type.CruiseKts))
                    .FirstOrDefault();
                if (job is null || !_jobs.Accept(job.Id, pilotId)) continue;

                var start = landedAt.TryGetValue(p.Id, out var t) ? t : nowUtc;
                var end = start.AddHours(Company.BlockHours(job.DistanceNm, type.CruiseKts));
                _company.StartFlight(p.Id, aircraft.AircraftId, job.Id, job.Dep, job.Arr, job.DistanceNm, (int)job.Reward, start, end);
                if (end > nowUtc)
                    log.Add($"{p.Name} took off in {aircraft.Registration}: {job.KindText.ToLowerInvariant()} {job.Dep} \u2192 {job.Arr}, " +
                            $"{job.DistanceText}, lands about {end.ToLocalTime():HH:mm}.");
            }
            if (due.Count == 0) break;
        }
        if (catchUp > 0)
            log.Insert(0, $"While KilicFly was closed, your AI pilots flew {Wording.Count(catchUp, "flight")}, net {catchUpNet:+#,0;-#,0;0} cr.");

        // Salaries last, so income earned in the meantime counts before anyone is stood down for lack of money.
        var salaries = _company.PaySalaries(pilotId, nowUtc);
        if (salaries > 0 && db.GetPilot(pilotId) is { Cash: < 0 })
            log.Add($"Salaries of {salaries:N0} cr left you in debt: every AI pilot stands down until you earn some money.");
        return log;
    }
}
