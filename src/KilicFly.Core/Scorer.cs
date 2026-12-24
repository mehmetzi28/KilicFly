namespace KilicFly.Core;

public enum LandingRating { Butter, Smooth, Firm, Hard, Damaging }

public sealed record ScoreLine(string Reason, int Points);

public sealed record ScoreResult(int Score, int Payout, int Xp, double WearPct, IReadOnlyList<ScoreLine> Lines)
{
    /// <summary>Things the player should know that did not change the score.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>Turns a finished <see cref="FlightReport"/> into a 0-100 score, a payout and aircraft wear.</summary>
public static class Scorer
{
    public const double HardLandingFpm = -500;

    public static LandingRating Classify(double vsFpm) => vsFpm switch
    {
        >= -60 => LandingRating.Butter,
        >= -240 => LandingRating.Smooth,
        > HardLandingFpm => LandingRating.Firm,
        > -800 => LandingRating.Hard,
        _ => LandingRating.Damaging,
    };

    /// <summary>A hard landing or worse, by the difficulty's own rating. A landing nobody measured is not.</summary>
    public static bool IsHard(double? vsFpm, ScoringRules rules) =>
        vsFpm is { } vs && Classify(vs * rules.LandingFactor) >= LandingRating.Hard;

    public static ScoreResult Score(FlightReport r, FlightPlan plan, int reward, int xpReward, ScoringRules? rules = null)
    {
        rules ??= ScoringRules.Normal;
        var lines = new List<ScoreLine>();
        void Add(string why, int pts)
        {
            if (pts < 0) pts = (int)Math.Round(pts * rules.PenaltyFactor);
            if (pts != 0) lines.Add(new ScoreLine(why, pts));
        }

        if (r.Crashed) return new ScoreResult(0, 0, 0, 100, [new("Aircraft crashed", -100)]);
        if (r.SlewOrTeleport) return new ScoreResult(0, 0, 0, 0, [new("Slew or teleport detected: flight void", -100)]);

        var vs = r.LandingVsFpm ?? 0;
        var rated = vs * rules.LandingFactor;
        // No figure means the landing happened while KilicFly was closed: neither a bonus nor a penalty.
        if (r.LandingVsFpm is not null) Add($"Landing {vs:F0} fpm ({Classify(rated)})", Classify(rated) switch
        {
            LandingRating.Butter => +5,
            LandingRating.Smooth => 0,
            LandingRating.Firm => -5,
            LandingRating.Hard => -25,
            _ => -50,
        });
        Add(Wording.Count(r.Bounces, "bounce"), -5 * r.Bounces);
        Add($"Peak load {r.MaxG:F1} G", r.MaxG > 3.5 ? -25 : r.MaxG > 2.5 ? -10 : 0);
        Add($"Negative load {r.MinG:F1} G", r.MinG < -0.5 ? -10 : 0);
        Add($"Overspeed {r.OverspeedSeconds:F0} s", -Math.Min(30, (int)r.OverspeedSeconds));
        Add($"Stall warning {r.StallSeconds:F0} s", -Math.Min(15, (int)(r.StallSeconds / 2)));
        Add("Taxied before boarding finished", r.LeftBeforeBoardingComplete ? -10 : 0);
        Add($"Sim rate up to {r.MaxSimRate:F0}x", r.MaxSimRate > rules.MaxSimRate ? -rules.SimRatePenalty : 0);
        Add("Fuel consumption off", r.FuelNotTracked ? -rules.FuelOffPenalty : 0);

        if (plan.ExpectedPayloadLbs > 0)
        {
            // Only leaving part of the load behind costs points. Carrying more is fine: the sim's default
            // passengers or bags often add weight the job doesn't know about.
            var shortBy = (plan.ExpectedPayloadLbs - r.PayloadAtBlockOffLbs) / plan.ExpectedPayloadLbs;
            Add($"Payload {r.PayloadAtBlockOffLbs:N0} lb, {plan.ExpectedPayloadLbs:N0} lb agreed (part of the load left behind)", shortBy > LoadKeeper.MayBeMissing && !r.LoadResetBySim ? -15 : 0);
        }

        var score = Math.Clamp(100 + lines.Sum(l => l.Points), 0, 100);

        double pay = reward * (score / 100.0);
        if (score >= 95) pay *= 1.10;                                           // excellence bonus
        if (r.Diverted) pay *= 0.25;                                            // cargo not delivered
        if (plan.DeadlineUtc is { } due && r.BlockOnUtc > due) pay *= 0.5;      // medical / VIP late

        // A mission pays for each stop done, and for how well it was done.
        var share = Mission.PayShare(r, rules);
        pay *= share;

        // Wear: 0.05 % per flight hour plus a hit for anything harder than -500 fpm.
        var wear = r.AirMinutes / 60.0 * 0.05 + (vs < HardLandingFpm ? (HardLandingFpm - vs) / 50.0 : 0);

        var xp = (int)Math.Round(xpReward * (score / 100.0) * (r.Diverted ? 0.5 : 1) * share);

        // Not penalised yet. Once fuel is bought in the economy, a flight without fuel burn should not pay.
        var warnings = new List<string>();
        if (r.StopsDone.Count < r.StopsTotal)
            warnings.Add($"The mission wasn't finished: {r.StopsDone.Count} of {r.StopsTotal} parts done, so the pay is lower.");
        else if (share < 0.995)
            warnings.Add($"The mission paid {share * 100:0} % because it could have been flown more precisely.");
        if (r.FuelNotTracked)
            warnings.Add("No fuel was burned. Turn fuel consumption on in the sim's assistance settings, or fuel costs and range checks won't work.");
        if (r.LandingVsFpm is null && r.LandingUtc is not null)
            warnings.Add("KilicFly was closed when you landed, so the landing is not rated.");
        if (r.LandingVsFpm is not null && r.SimTouchdownFpm is null)
            warnings.Add("The sim did not report its own touchdown rate, so only KilicFly's figure is shown.");

        return new ScoreResult(score, (int)Math.Round(pay), xp, Math.Round(wear, 2), lines) { Warnings = warnings };
    }
}
