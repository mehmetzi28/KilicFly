using System.Globalization;
using Dapper;
using KilicFly.Core;

namespace KilicFly.Data;

/// <summary>The money side: weekly figures from the ledger, the fleet's value and bank loans.</summary>
public sealed class FinanceRepository(Database db)
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>Income, costs and profit for each of the last <paramref name="weeks"/> weeks (Monday to Sunday, newest first).</summary>
    public IReadOnlyList<WeekRow> Weeks(long pilotId, DateTime nowUtc, int weeks = 8)
    {
        // Weeks start on Monday at midnight local time; the ledger is stored in UTC.
        var today = nowUtc.ToLocalTime().Date;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        using var c = db.Open();
        var rows = new List<WeekRow>();
        for (var i = 0; i < weeks; i++)
        {
            var from = monday.AddDays(-7 * i);
            var to = from.AddDays(7);
            var fromUtc = DateTime.SpecifyKind(from, DateTimeKind.Local).ToUniversalTime();
            var toUtc = DateTime.SpecifyKind(to, DateTimeKind.Local).ToUniversalTime();
            var r = c.QuerySingle<WeekRow>(
                """
                SELECT COALESCE(SUM(CASE WHEN amount > 0 AND kind NOT IN ('grant','loan','cheat') THEN amount END), 0) AS Income,
                       COALESCE(-SUM(CASE WHEN amount < 0 AND kind <> 'cheat' THEN amount END), 0) AS Costs
                FROM transactions WHERE pilot_id = @pilotId AND t_utc >= @from AND t_utc < @to
                """, new { pilotId, from = fromUtc.ToString(TimeFormat), to = toUtc.ToString(TimeFormat) });
            r.Week = i == 0 ? "This week" : i == 1 ? "Last week" : $"Week of {from:d MMM}";
            rows.Add(r);
        }
        return rows;
    }

    /// <summary>Totals per kind of entry over the last <paramref name="days"/> days, biggest first.</summary>
    public IReadOnlyList<KindRow> Breakdown(long pilotId, DateTime nowUtc, int days = 30)
    {
        using var c = db.Open();
        return c.Query<KindRow>(
            """
            SELECT kind AS Kind, SUM(amount) AS Amount, COUNT(*) AS Entries
            FROM transactions WHERE pilot_id = @pilotId AND t_utc >= @from
            GROUP BY kind ORDER BY ABS(SUM(amount)) DESC
            """, new { pilotId, from = nowUtc.AddDays(-days).ToString(TimeFormat) }).ToList();
    }

    public IReadOnlyList<LedgerRow> Ledger(long pilotId, int limit = 200)
    {
        using var c = db.Open();
        return c.Query<LedgerRow>(
            "SELECT t_utc AS TimeUtc, kind AS Kind, amount AS Amount, COALESCE(note, '') AS Note FROM transactions WHERE pilot_id = @pilotId ORDER BY id DESC LIMIT @limit",
            new { pilotId, limit }).ToList();
    }

    /// <summary>What the owned fleet would sell for today.</summary>
    public long FleetValue(long pilotId)
    {
        using var c = db.Open();
        var rows = c.Query<FleetValueRow>(
            "SELECT type_id AS TypeId, condition_pct AS ConditionPct FROM aircraft WHERE pilot_id = @pilotId AND ownership = 'owned'",
            new { pilotId });
        return rows.Sum(r => HangarRules.Catalog.FirstOrDefault(t => t.Id == r.TypeId) is { } t ? HangarRules.SaleValue(t, r.ConditionPct) : 0L);
    }

    public IReadOnlyList<LoanRow> OpenLoans(long pilotId)
    {
        using var c = db.Open();
        return c.Query<LoanRow>(
            """
            SELECT id AS Id, principal AS Principal, balance AS Balance, weekly_rate AS WeeklyRate, weekly_payment AS WeeklyPayment,
                   taken_utc AS TakenUtc, next_due_utc AS NextDueUtc
            FROM loans WHERE pilot_id = @pilotId AND closed_utc IS NULL ORDER BY id
            """, new { pilotId }).ToList();
    }

    public double Debt(long pilotId) => OpenLoans(pilotId).Sum(l => l.Balance);

    public int LoanLimit(long pilotId)
    {
        var xp = db.GetPilot(pilotId)?.Xp ?? 0;
        return Loans.Limit(Ranks.For(xp).Number, FleetValue(pilotId));
    }

    /// <summary>Borrows money. Returns an error message, or null when the cash is in your account.</summary>
    public string? TakeLoan(long pilotId, int amount, GameMode mode, DateTime nowUtc)
    {
        if (amount < Loans.MinLoan) return $"The smallest loan is {Loans.MinLoan:N0} cr.";
        var room = LoanLimit(pilotId) - Debt(pilotId);
        if (amount > room) return room < Loans.MinLoan
            ? "The bank won't lend you more right now. Pay off a loan, rank up or own more aircraft."
            : $"The bank lends you at most {Math.Floor(room / 1000) * 1000:N0} cr more.";

        var rate = Loans.WeeklyRate(mode.Id);
        var payment = Loans.WeeklyPayment(amount, rate);
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute(
            """
            INSERT INTO loans(pilot_id, principal, balance, weekly_rate, weekly_payment, taken_utc, next_due_utc)
            VALUES (@pilotId, @amount, @amount, @rate, @payment, @now, @due)
            """, new { pilotId, amount, rate, payment, now = nowUtc.ToString(TimeFormat), due = nowUtc.AddDays(7).ToString(TimeFormat) }, tx);
        c.Execute("UPDATE pilots SET cash = cash + @amount WHERE id = @pilotId", new { amount, pilotId }, tx);
        c.Execute("INSERT INTO transactions(pilot_id, amount, kind, note) VALUES (@pilotId, @amount, 'loan', @note)",
            new { pilotId, amount, note = $"Loan, {Loans.TermWeeks} weeks at {rate:P1} a week" }, tx);
        tx.Commit();
        return null;
    }

    /// <summary>Pays a loan off early (no penalty). Returns an error message, or null when it is closed.</summary>
    public string? RepayLoan(long pilotId, long loanId, DateTime nowUtc)
    {
        var loan = OpenLoans(pilotId).FirstOrDefault(l => l.Id == loanId);
        if (loan is null) return "That loan is already paid off.";
        var owed = (int)Math.Ceiling(loan.Balance);
        if ((db.GetPilot(pilotId)?.Cash ?? 0) < owed) return $"You need {owed:N0} cr to pay it off.";
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE loans SET balance = 0, closed_utc = @now WHERE id = @loanId", new { loanId, now = nowUtc.ToString(TimeFormat) }, tx);
        c.Execute("UPDATE pilots SET cash = cash - @owed WHERE id = @pilotId", new { owed, pilotId }, tx);
        c.Execute("INSERT INTO transactions(pilot_id, amount, kind, note) VALUES (@pilotId, @amount, 'loan_payment', 'Loan paid off early')",
            new { pilotId, amount = -owed }, tx);
        tx.Commit();
        return null;
    }

    /// <summary>Takes every weekly payment that has fallen due (also the ones missed while KilicFly was closed).</summary>
    public IReadOnlyList<string> ProcessLoans(long pilotId, DateTime nowUtc)
    {
        var messages = new List<string>();
        using var c = db.Open();
        foreach (var loan in OpenLoans(pilotId))
        {
            var due = DateTime.SpecifyKind(DateTime.ParseExact(loan.NextDueUtc, TimeFormat, CultureInfo.InvariantCulture), DateTimeKind.Utc);
            var balance = loan.Balance;
            var paid = 0;
            using var tx = c.BeginTransaction();
            while (due <= nowUtc && balance > 0.5)
            {
                var (next, pay, interest) = Loans.Week(balance, loan.WeeklyRate, (int)loan.WeeklyPayment);
                balance = next;
                paid += pay;
                c.Execute("UPDATE pilots SET cash = cash - @pay WHERE id = @pilotId", new { pay, pilotId }, tx);
                c.Execute("INSERT INTO transactions(pilot_id, amount, kind, note) VALUES (@pilotId, @amount, 'loan_payment', @note)",
                    new { pilotId, amount = -pay, note = $"Loan payment ({interest:N0} cr interest)" }, tx);
                due = due.AddDays(7);
            }
            if (paid == 0) { tx.Rollback(); continue; }
            var closed = balance <= 0.5;
            c.Execute("UPDATE loans SET balance = @balance, next_due_utc = @due, closed_utc = @closedAt WHERE id = @Id",
                new { balance = closed ? 0 : balance, due = due.ToString(TimeFormat), closedAt = closed ? nowUtc.ToString(TimeFormat) : null, loan.Id }, tx);
            tx.Commit();
            messages.Add(closed ? $"Loan paid off with a final payment ({paid:N0} cr)." : $"Loan payment {paid:N0} cr. Still owed: {balance:N0} cr.");
        }
        return messages;
    }

    private sealed class FleetValueRow
    {
        public long TypeId { get; set; }
        public double ConditionPct { get; set; }
    }
}

public sealed class WeekRow
{
    public string Week { get; set; } = "";
    public long Income { get; set; }
    public long Costs { get; set; }
    public long Profit => Income - Costs;
    public string IncomeText => $"{Income:N0}";
    public string CostsText => $"{Costs:N0}";
    public string ProfitText => $"{Profit:+#,0;-#,0;0}";
}

public sealed class KindRow
{
    public string Kind { get; set; } = "";
    public long Amount { get; set; }
    public long Entries { get; set; }
    public string Name => Ledger.KindName(Kind);
    public string AmountText => $"{Amount:+#,0;-#,0;0} cr";
}

public sealed class LedgerRow
{
    public string TimeUtc { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Amount { get; set; }
    public string Note { get; set; } = "";
    public string Name => Ledger.KindName(Kind);
    public string AmountText => $"{Amount:+#,0;-#,0;0}";
    public string When => DateTime.TryParse(TimeUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
        ? d.ToLocalTime().ToString("d MMM HH:mm") : TimeUtc;
}

public sealed class LoanRow
{
    public long Id { get; set; }
    public long Principal { get; set; }
    public double Balance { get; set; }
    public double WeeklyRate { get; set; }
    public long WeeklyPayment { get; set; }
    public string TakenUtc { get; set; } = "";
    public string NextDueUtc { get; set; } = "";
    public string PrincipalText => $"{Principal:N0} cr";
    public string BalanceText => $"{Balance:N0} cr";
    public string RateText => $"{WeeklyRate:P1} / week";
    public string PaymentText => $"{WeeklyPayment:N0} cr / week";
    public string NextText => DateTime.TryParse(NextDueUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
        ? d.ToLocalTime().ToString("d MMM HH:mm") : "";
}
