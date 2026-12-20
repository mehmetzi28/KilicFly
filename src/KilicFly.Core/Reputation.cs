namespace KilicFly.Core;

/// <summary>
/// Standing with the customers at one airport, 0 to 100, starting at 50. Good deliveries raise it,
/// failed, late or damaged ones lower it. It sets how many jobs an airport offers and how well they pay.
/// </summary>
public static class Reputation
{
    public const double Start = 50;

    /// <summary>The change for a finished job at its departure airport (the arrival gets half).</summary>
    public static double Change(bool delivered, int score, bool late, bool hardLanding, bool aborted)
    {
        if (aborted) return -5;
        if (!delivered) return -8;          // crashed, diverted or not completed
        var change = 2 + (score - 70) / 10.0; // 100 points: +5, 70: +2, 50: 0
        if (late) change -= 3;
        if (hardLanding) change -= 3;
        return Math.Round(change, 1);
    }

    public static double Apply(double current, double change) => Math.Clamp(current + change, 0, 100);

    /// <summary>8 offers at 0 standing, 12 at the start, 16 at 100.</summary>
    public static int BoardSize(double rep) => 8 + (int)Math.Round(Math.Clamp(rep, 0, 100) / 100 * 8);

    /// <summary>0.9x pay at 0 standing, 1.0x at the start, 1.1x at 100.</summary>
    public static double PayMultiplier(double rep) => 0.9 + 0.2 * Math.Clamp(rep, 0, 100) / 100;

    public static string Label(double rep) => rep switch
    {
        < 25 => "Poor",
        < 45 => "Low",
        < 60 => "Neutral",
        < 80 => "Good",
        _ => "Excellent",
    };
}
