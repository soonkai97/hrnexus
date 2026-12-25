namespace HRNexus.Domain.Entities;

public static class PayrollAdjustmentStatus
{
    public const string Proposed  = "proposed";
    public const string Kept      = "kept";
    public const string Dismissed = "dismissed";
}

/// <summary>What the leave module now says about a locked month, compared with what that month's run deducted, for one leave.</summary>
/// <param name="SourceRunId">The locked run being corrected.</param>
/// <param name="SourceYear">Year of the corrected month.</param>
/// <param name="SourceMonth">Corrected month, 1 to 12.</param>
/// <param name="EmployeeId">Whose pay is corrected.</param>
/// <param name="LeaveId">The leave request the difference comes from (empty when the old line named none).</param>
/// <param name="Days">How many more (or, negative, fewer) unpaid days there are than were deducted. Zero when only the dates changed.</param>
/// <param name="Amount">Always positive: what the correction is worth.</param>
/// <param name="IsRefund">True when the person is owed the amount. The money decides, not the days: fewer days at a higher salary can cost more.</param>
/// <param name="FullAmount">For an offer held down at the month's basic, what its days are worth; otherwise null.</param>
public sealed record PayrollAdjustmentProposal(Guid SourceRunId, int SourceYear, int SourceMonth, Guid EmployeeId, Guid LeaveId, decimal Days, decimal Amount,
    bool IsRefund, decimal? FullAmount = null);

/// <summary>
/// A correction to a locked month, offered in a later draft run. The preparer keeps it (it becomes a line on the
/// person's pay) or dismisses it; either way the decision is the record that stops the same difference from being
/// offered again. Owned by the draft run it was offered in; Amount is encrypted at rest.
/// </summary>
public class PayrollAdjustment
{
    public Guid      Id           { get; private set; }
    public Guid      RunId        { get; private set; }
    public Guid      SourceRunId  { get; private set; }
    public int       SourceYear   { get; private set; }
    public int       SourceMonth  { get; private set; }
    public Guid      EmployeeId   { get; private set; }
    public Guid      LeaveId      { get; private set; }
    public decimal   Days         { get; private set; }
    public decimal   Amount       { get; private set; }
    public string    Status       { get; private set; } = PayrollAdjustmentStatus.Proposed;
    public Guid?     DecidedBy    { get; private set; }
    public DateTime? DecidedAt    { get; private set; }
    /// <summary>What a kept recovery really took from the pay when its run was locked (the 50% cap can take less than offered). Null until then. Encrypted at rest.</summary>
    public decimal?  AppliedAmount { get; private set; }

    /// <summary>
    /// What the days of a correction are worth when the offer was held down at the month's basic (null when it was not),
    /// so that only the days its money pays for count as charged. Encrypted at rest.
    /// </summary>
    public decimal?  FullAmount { get; private set; }

    public bool IsRefund { get; private set; }

    /// <summary>The number of days that explains the amount, or 0 when it is the dates that changed (the day count is the same or points the other way).</summary>
    public decimal DaysExplained => Days < 0m == IsRefund ? Math.Abs(Days) : 0m;

    /// <summary>Days of the difference that really changed what the person was paid: the share of the days' worth that was paid back or taken.</summary>
    public decimal ChargedDays =>
        Status != PayrollAdjustmentStatus.Kept ? 0m
        : Amount > 0m ? Days * Math.Min(AppliedAmount ?? Amount, Amount) / (FullAmount ?? Amount)
        : Days;

    private PayrollAdjustment() { }

    internal static PayrollAdjustment Create(Guid runId, PayrollAdjustmentProposal p)
    {
        if (p.Amount <= 0m) throw new ArgumentException("An adjustment needs a positive amount.");
        return new PayrollAdjustment
        {
            Id = Guid.NewGuid(),
            RunId = runId,
            SourceRunId = p.SourceRunId,
            SourceYear = p.SourceYear,
            SourceMonth = p.SourceMonth,
            EmployeeId = p.EmployeeId,
            LeaveId = p.LeaveId,
            Days = p.Days,
            Amount = p.Amount,
            IsRefund = p.IsRefund,
            FullAmount = p.FullAmount,
        };
    }

    internal void RecordApplied(decimal applied) => AppliedAmount = applied;
    internal void ClearApplied() => AppliedAmount = null;

    internal void Decide(bool keep, Guid by, DateTime now)
    {
        Status = keep ? PayrollAdjustmentStatus.Kept : PayrollAdjustmentStatus.Dismissed;
        DecidedBy = by;
        DecidedAt = now;
    }
}
