using System.Text.RegularExpressions;
using KilicFly.Core;

namespace KilicFly.Data;

public enum JobSort { BestPay, Nearest, ExpiringSoon }

/// <summary>Which jobs the board lists and in what order, and how it words them.</summary>
public static partial class JobBoardView
{
    /// <summary>
    /// The jobs of one kind (null for all) in the chosen order. Jobs to <paramref name="wanted"/>, the airport the
    /// pilot asked for, come first. <paramref name="missions"/> leaves only tours, skydiving and rescues.
    /// </summary>
    public static IReadOnlyList<JobRow> Arrange(IEnumerable<JobRow> jobs, JobKind? kind, JobSort sort, string wanted = "",
        bool missions = false)
    {
        var first = jobs.Where(j => (kind is null || j.JobKind == kind) && (!missions || j.IsMission))
            .OrderByDescending(j => wanted.Length > 0 && j.Arr.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        return (sort switch
        {
            JobSort.Nearest => first.ThenBy(j => j.DistanceNm).ThenByDescending(j => j.Reward),
            JobSort.ExpiringSoon => first.ThenBy(j => j.ExpiresUtc, StringComparer.Ordinal).ThenByDescending(j => j.Reward),
            _ => first.ThenByDescending(j => j.Reward),
        }).ToList();
    }

    [GeneratedRegex(@"\s+(International\s+)?(Airport|Airfield|Aerodrome|Air Field|Airstrip)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AirportSuffix();

    /// <summary>"Antalya International Airport" as "Antalya".</summary>
    public static string ShortAirportName(string name)
    {
        var s = AirportSuffix().Replace(name.Trim(), "").Trim();
        return s.Length > 0 ? s : name.Trim();
    }

    /// <summary>Minutes as "2 h 31 min", "2 h" or "45 min".</summary>
    public static string Duration(double minutes)
    {
        var m = (long)Math.Round(Math.Max(0, minutes));
        return m < 60 ? $"{m} min" : m % 60 == 0 ? $"{m / 60} h" : $"{m / 60} h {m % 60} min";
    }

    public static string Passengers(long n) => n == 1 ? "1 passenger" : $"{n} passengers";

    /// <summary>The job's description for reading: "URGENT Machine parts" as "Urgent machine parts", "VIP 2 passengers" as "VIP, 2 passengers".</summary>
    public static string ReadableDescription(string description)
    {
        if (description.StartsWith("URGENT ", StringComparison.Ordinal) && description.Length > 7)
            return $"Urgent {char.ToLowerInvariant(description[7])}{description[8..]}";
        return description.StartsWith("VIP ", StringComparison.Ordinal) ? $"VIP, {description[4..]}" : description;
    }

    /// <summary>What the jobs flown together carry, for the details: "2 passengers and mail, 790 of 800 lb".</summary>
    public static string OnBoard(IReadOnlyList<JobRow> jobs, long? maxPayloadLbs)
    {
        var pax = jobs.Sum(j => j.Pax);
        var parts = new List<string>();
        if (jobs is [{ IsMission: true } m]) parts.Add(m.JobKind switch
        {
            JobKind.Skydiving => $"{pax} skydivers",
            JobKind.Rescue => pax > 0 ? "1 observer" : "",
            _ => Passengers(pax),
        });
        else if (jobs.Count == 1) parts.Add(ReadableDescription(jobs[0].Description));
        else
        {
            if (pax > 0) parts.Add(Passengers(pax));
            var things = jobs.Where(j => j.Pax == 0).Select(j => ReadableDescription(j.Description)).ToList();
            parts.AddRange(things.Select((t, i) => pax == 0 && i == 0 || t.Length == 0 ? t : char.ToLowerInvariant(t[0]) + t[1..]));
        }
        var lbs = jobs.Sum(j => j.PayloadLbs);
        return $"{string.Join(", ", parts.Where(p => p.Length > 0))}, {lbs:N0}{(maxPayloadLbs is { } max ? $" of {max:N0}" : "")} lb";
    }

    /// <summary>
    /// Why the job can't be added to the ones already picked, or empty when it can (or is one of them).
    /// </summary>
    public static string AddProblem(JobRow job, IReadOnlyList<JobRow> picked, AircraftType? aircraft)
    {
        if (job.Picked) return "";
        if (!job.CanFly) return job.Problem;
        if (job.IsMission) return JobBundles.MissionAlone;
        if (aircraft is null) return "Rent or buy an aircraft first";
        return JobBundles.Problem(picked.Select(p => p.ToBundleItem()).ToList(), job.ToBundleItem(), aircraft) ?? "";
    }
}
