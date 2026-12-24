namespace KilicFly.Core;

/// <summary>Failures KilicFly can trigger in the sim. Each maps to a legacy SimConnect toggle event.</summary>
public enum FailureKind { PitotBlockage, StaticPortBlockage, VacuumFailure, ElectricalFailure, EngineFailure }

/// <summary>A failure decided at the start of a flight, to happen after some airborne minutes.</summary>
public sealed record FailurePlan(FailureKind Kind, double AfterAirMinutes)
{
    public string Name => Failures.Name(Kind);
}

public static class Failures
{
    public const double BaseChance = 0.04;            // per flight, in a new aircraft
    public const double WearChance = 0.30;            // added at 0 % condition
    public const double HandledBonusShare = 0.20;     // of the payout, when delivered anyway

    public static string Name(FailureKind k) => k switch
    {
        FailureKind.PitotBlockage => "pitot blockage (airspeed unreliable)",
        FailureKind.StaticPortBlockage => "static port blockage (altimeter and VSI unreliable)",
        FailureKind.VacuumFailure => "vacuum failure (attitude and heading gyros)",
        FailureKind.ElectricalFailure => "electrical failure",
        _ => "engine failure on engine 2",
    };

    /// <summary>The sim key event that toggles the failure on (and, sent again, off).</summary>
    public static string SimEvent(FailureKind k) => k switch
    {
        FailureKind.PitotBlockage => "TOGGLE_PITOT_BLOCKAGE",
        FailureKind.StaticPortBlockage => "TOGGLE_STATIC_PORT_BLOCKAGE",
        FailureKind.VacuumFailure => "TOGGLE_VACUUM_FAILURE",
        FailureKind.ElectricalFailure => "TOGGLE_ELECTRICAL_FAILURE",
        _ => "TOGGLE_ENGINE2_FAILURE",
    };

    public static double Chance(double conditionPct) =>
        BaseChance + WearChance * (100 - Math.Clamp(conditionPct, 0, 100)) / 100;

    /// <summary>
    /// Rolls whether this flight gets a failure and when. Engine failures only on multi-engine aircraft,
    /// and only after 5 airborne minutes, so there is always height to work with.
    /// </summary>
    public static FailurePlan? Plan(Random rng, double conditionPct, bool multiEngine, double expectedAirMinutes, double chanceFactor = 1)
    {
        if (rng.NextDouble() >= Chance(conditionPct) * chanceFactor) return null;
        FailureKind[] pool = multiEngine
            ? [FailureKind.PitotBlockage, FailureKind.StaticPortBlockage, FailureKind.VacuumFailure, FailureKind.ElectricalFailure, FailureKind.EngineFailure]
            : [FailureKind.PitotBlockage, FailureKind.StaticPortBlockage, FailureKind.VacuumFailure, FailureKind.ElectricalFailure];
        var kind = pool[rng.Next(pool.Length)];
        var latest = Math.Max(6, expectedAirMinutes * 0.7);
        return new FailurePlan(kind, 5 + rng.NextDouble() * (latest - 5));
    }

    /// <summary>Extra pay for bringing the flight home despite a failure; diverting after one pays 75 % instead of 25 %.</summary>
    public static Charge? Reward(FailurePlan failure, FlightPhase phase, bool diverted, int payout)
    {
        if (phase != FlightPhase.Completed || payout <= 0) return null;
        if (diverted)
            return new Charge("bonus", -payout * 2, $"Diverted after {Wording.A(failure.Name)}: 75 % of the pay instead of 25 %");
        return new Charge("bonus", -(int)(Math.Round(payout * HandledBonusShare / 10) * 10),
            $"Handled {Wording.A(failure.Name)}: {HandledBonusShare:P0} bonus");
    }
}

/// <summary>Airport-level events that change from day to day.</summary>
public static class MarketEvents
{
    /// <summary>Fuel price factor at an airport today, 0.80 to 1.25, the same all day.</summary>
    public static double FuelPriceFactor(string icao, DateOnly day)
    {
        var h = StableHash($"{icao.ToUpperInvariant()}|{day:yyyy-MM-dd}");
        return 0.80 + 0.45 * (h % 1000) / 999.0;
    }

    private static uint StableHash(string s)
    {
        uint h = 2166136261; // FNV-1a: string.GetHashCode changes per process
        foreach (var ch in s) { h ^= ch; h *= 16777619; }
        return h;
    }
}
