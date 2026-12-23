namespace KilicFly.Core;

/// <summary>The licenses a new career begins with, chosen beside the difficulty. Money, rank and hours don't depend on it.</summary>
public sealed record CareerStart(string Name, string Description, IReadOnlyList<string> Licenses);

public static class CareerStarts
{
    public static readonly CareerStart Beginner = new(
        "Single-engine license",
        "Start in small propeller aircraft and earn the bigger licenses as you go.",
        ["SEP"]);

    /// <summary>Holds every license below it too, like a pilot who trained all the way up.</summary>
    public static readonly CareerStart Airliner = new(
        "Airliner license",
        "Start with every license, so you can rent any aircraft from a Cessna to a 747 right away. Money, rank and flight hours start the same either way. " +
        "Airliners need long runways, so choose a big home airport.",
        ["SEP", "MEP", "TP", "RJ", "AL"]);

    public static readonly IReadOnlyList<CareerStart> All = [Beginner, Airliner];
}
