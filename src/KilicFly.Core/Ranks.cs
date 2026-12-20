namespace KilicFly.Core;

public sealed record Rank(int Number, string Title, int MinXp);

/// <summary>Rank is a pure function of XP. Thresholds are placeholders until the economy is tuned.</summary>
public static class Ranks
{
    public static readonly IReadOnlyList<Rank> All =
    [
        new(1, "Student Pilot", 0),
        new(2, "Private Pilot", 500),
        new(3, "Commercial Pilot", 1_500),
        new(4, "First Officer", 4_000),
        new(5, "Captain", 8_000),
        new(6, "Senior Captain", 15_000),
        new(7, "Chief Pilot", 30_000),
    ];

    public static Rank For(long xp) => All.Last(r => xp >= r.MinXp);

    public static Rank? Next(long xp) => All.FirstOrDefault(r => r.MinXp > xp);
}
