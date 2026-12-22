namespace KilicFly.Core;

public enum Difficulty { Casual, Normal, Realism }

/// <summary>How strictly a flight is scored. Normal matches the original rules.</summary>
/// <summary>
/// How strictly a flight is scored. Normal matches the original rules. PenaltyFactor scales every deduction;
/// LandingFactor scales the touchdown rate before it is rated (0.7 = a -300 fpm landing is rated like -210).
/// </summary>
public sealed record ScoringRules(double MaxSimRate, int SimRatePenalty, int FuelOffPenalty, double PenaltyFactor = 1, double LandingFactor = 1)
{
    public static readonly ScoringRules Normal = new(4, 20, 0);
}

/// <summary>A career's difficulty, chosen when the career starts.</summary>
public sealed record GameMode(
    Difficulty Id, string Name, string Description, int StartingCash,
    double PayFactor, double CostFactor, double WearFactor, double FailureFactor, double DeadlineFactor,
    bool CanJump, ScoringRules Rules);

public static class GameModes
{
    public static readonly GameMode Casual = new(
        Difficulty.Casual, "Casual",
        "Start with 100,000 cr. Forgiving scoring (half penalties, gentler landing ratings). Jobs pay 25 % more, fuel and rent cost half, aircraft wear half as fast, no random failures, " +
        "50 % longer time limits, time acceleration allowed, cheap loans (0.5 % a week), and you can jump to any airport with your aircraft for free.",
        100_000, 1.25, 0.5, 0.5, 0, 1.5, true, new ScoringRules(double.MaxValue, 0, 0, PenaltyFactor: 0.5, LandingFactor: 0.7));

    public static readonly GameMode Normal = new(
        Difficulty.Normal, "Normal",
        "The standard career: start with 25,000 cr, normal pay and costs, time acceleration above 4x costs points, loans at 1 % a week.",
        25_000, 1.0, 1.0, 1.0, 1.0, 1.0, false, ScoringRules.Normal);

    public static readonly GameMode Realism = new(
        Difficulty.Realism, "Realism",
        "Start with 15,000 cr. Aircraft wear 50 % faster and fail more often, any time acceleration costs 20 points, " +
        "flying with fuel consumption off costs 25 points, loans cost 2 % a week, and there is no jumping: fly or ferry everywhere.",
        15_000, 1.0, 1.0, 1.5, 1.5, 1.0, false, new ScoringRules(1.05, 20, 25));

    public static readonly IReadOnlyList<GameMode> All = [Casual, Normal, Realism];

    public static GameMode Get(string? id) =>
        All.FirstOrDefault(m => m.Id.ToString().Equals(id, StringComparison.OrdinalIgnoreCase)) ?? Normal;

    /// <summary>Costs scaled by the mode. Bonuses (negative amounts) are left as they are.</summary>
    public static IReadOnlyList<Charge> ScaleCosts(IEnumerable<Charge> charges, GameMode mode) =>
        charges.Select(c => c.Amount > 0 ? c with
        {
            Amount = (int)Math.Round(c.Amount * mode.CostFactor),
            // The note names the full price, so say why less (or more) of it was charged.
            Note = mode.CostFactor == 1 ? c.Note : $"{c.Note} (x{mode.CostFactor.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} in {mode.Name} mode)",
        } : c).ToList();
}
