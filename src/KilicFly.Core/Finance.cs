namespace KilicFly.Core;

/// <summary>Landing fees by airport size and aircraft weight.</summary>
public static class LandingFees
{
    public static int BaseFee(string? airportType) => airportType switch
    {
        "large_airport" => 600,
        "medium_airport" => 200,
        "small_airport" => 50,
        _ => 0, // heliports, seaplane bases, closed strips, unknown places: free
    };

    /// <summary>Heavier aircraft pay more, like real fees by MTOW. A C172 pays the base fee, an A320 about 9x.</summary>
    public static double WeightFactor(AircraftType t) => Math.Pow(Math.Clamp((t.MaxPayloadLbs + t.MaxFuelLbs) / 1200.0, 1, 40), 0.6);

    public static int Fee(string? airportType, AircraftType t) => (int)Math.Round(BaseFee(airportType) * WeightFactor(t) / 10) * 10;
}

/// <summary>Bank loans: fixed weekly payments over a term, interest set by the career mode.</summary>
public static class Loans
{
    public const int TermWeeks = 20;
    public const int MinLoan = 5_000;

    public static double WeeklyRate(Difficulty mode) => mode switch
    {
        Difficulty.Casual => 0.005,
        Difficulty.Realism => 0.02,
        _ => 0.01,
    };

    /// <summary>How much the bank lends in total: more as your rank and fleet grow.</summary>
    public static int Limit(int rank, long fleetValue) => (int)(Math.Round((25_000 + 25_000 * rank + 0.5 * fleetValue) / 1000) * 1000);

    /// <summary>The fixed weekly payment that clears <paramref name="principal"/> in <paramref name="weeks"/> weeks.</summary>
    public static int WeeklyPayment(int principal, double rate, int weeks = TermWeeks) =>
        (int)Math.Ceiling(rate <= 0 ? (double)principal / weeks : principal * rate / (1 - Math.Pow(1 + rate, -weeks)));

    /// <summary>One week of a loan: interest is added, then the payment (never more than what's owed) is taken.</summary>
    public static (double NewBalance, int Payment, int Interest) Week(double balance, double rate, int weeklyPayment)
    {
        var interest = balance * rate;
        var owed = balance + interest;
        var pay = (int)Math.Ceiling(Math.Min(owed, weeklyPayment));
        return (Math.Max(0, owed - pay), pay, (int)Math.Round(interest));
    }
}

/// <summary>Friendly names for ledger entries.</summary>
public static class Ledger
{
    public static string KindName(string kind) => kind switch
    {
        "job_payout" => "Job pay",
        "grant" => "Starting capital",
        "fuel" => "Fuel",
        "rent" => "Rent",
        "damage" => "Damage",
        "bonus" => "Bonuses",
        "landing_fee" => "Landing fees",
        "purchase" or "buy" => "Aircraft bought",
        "sale" or "sell" => "Aircraft sold",
        "repair" or "maintenance" => "Repairs",
        "license" => "Licenses",
        "salary" => "Salaries",
        "hire" or "hiring" => "Hiring",
        "company" or "founding" => "Company",
        "ai_payout" or "ai_job" => "AI pilot jobs",
        "ai_fuel" => "AI pilot fuel",
        "achievement" => "Achievements",
        "cheat" => "Cheats",
        "daily_goal" => "Daily goals",
        "loan" => "Loans taken",
        "loan_payment" => "Loan payments",
        "" => "Other",
        _ => char.ToUpperInvariant(kind[0]) + kind[1..].Replace('_', ' '),
    };
}
