namespace KilicFly.Core;

/// <summary>Free flights (no job) earn experience only. Money comes from the job board.</summary>
public static class Economy
{
    public const int FreeFlightReward = 0;

    public static int FlightXp(double distanceNm) => (int)Math.Max(50, Math.Round(distanceNm));
}
