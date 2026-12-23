namespace KilicFly.Core;

/// <summary>One job as far as carrying it with others is concerned.</summary>
public sealed record BundleItem(long Id, string Dep, string Arr, double DistanceNm, int PayloadLbs, int Pax, string License, long? TimeLimitMin,
    bool Mission = false);

/// <summary>
/// Several jobs on one flight, like NeoFly: jobs from the same airport to the same destination are carried together
/// when the aircraft has the seats and payload for all of them. Each job pays as if flown alone, so a full aircraft earns more.
/// </summary>
public static class JobBundles
{
    public const int MaxJobs = 6;
    public const string MissionAlone = "A mission is flown on its own";

    /// <summary>Why <paramref name="add"/> can't join the jobs already picked, or null if it can.</summary>
    public static string? Problem(IReadOnlyList<BundleItem> picked, BundleItem add, AircraftType aircraft)
    {
        if (picked.Any(p => p.Id == add.Id)) return "Already picked";
        if (picked.Count >= MaxJobs) return $"At most {MaxJobs} jobs on one flight";
        if (picked.Count > 0)
        {
            var first = picked[0];
            if (add.Mission || first.Mission) return MissionAlone;
            if (!add.Dep.Equals(first.Dep, StringComparison.OrdinalIgnoreCase)) return $"Leaves from {add.Dep}, the others from {first.Dep}";
            if (!add.Arr.Equals(first.Arr, StringComparison.OrdinalIgnoreCase)) return $"Goes to {add.Arr}; the jobs you picked go to {first.Arr}";
        }
        var all = picked.Append(add).ToList();
        var license = all.MaxBy(j => HangarRules.LicenseOrder(j.License))!.License;
        return HangarRules.JobProblem(aircraft, all.Sum(j => j.PayloadLbs), all.Sum(j => j.Pax), add.DistanceNm, license) is { } why
            ? $"Together: {why}"
            : null;
    }

    /// <summary>The tightest time limit of the jobs, in minutes, or null when none has one.</summary>
    public static long? TimeLimit(IEnumerable<BundleItem> jobs) => jobs.Where(j => j.TimeLimitMin is not null).Min(j => j.TimeLimitMin);
}
