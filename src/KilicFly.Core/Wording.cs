namespace KilicFly.Core;

/// <summary>Small helpers for the sentences KilicFly shows.</summary>
public static class Wording
{
    /// <summary>"1 job", "3 jobs", "0 jobs".</summary>
    public static string Count(long n, string one, string? many = null) => $"{n:N0} {(n == 1 ? one : many ?? one + "s")}";

    /// <summary>The name with "a" or "an" in front, the way it is said: a Cessna, an Airbus, an ATR 72, a B738, an E190.</summary>
    public static string A(string name)
    {
        if (name.Length == 0) return name;
        // Codes such as A20N or MD82 are spelled out, so the sound of the first letter's name decides.
        var word = name.Split(' ', 2)[0];
        var spelled = word.Any(char.IsDigit) || word.Length > 1 && word.All(char.IsUpper);
        var first = char.ToUpperInvariant(name[0]);
        return ((spelled ? "AEFHILMNORSX8" : "AEIOU").Contains(first) ? "an " : "a ") + name;
    }

    /// <summary>The flight phase as the pilot reads it.</summary>
    public static string Name(this FlightPhase phase) => phase switch
    {
        FlightPhase.Preflight => "At the gate",
        FlightPhase.TaxiOut => "Taxi out",
        FlightPhase.TakeoffRoll => "Takeoff",
        FlightPhase.Rollout => "Landing roll",
        FlightPhase.TaxiIn => "Taxi in",
        _ => phase.ToString(),
    };
}
