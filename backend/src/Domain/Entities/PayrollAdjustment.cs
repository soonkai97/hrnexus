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
/// <param name="Days">Positive: more unpaid days than were deducted (a recovery). Negative: fewer (a refund).</param>
/// <param name="Amount">Always positive: what the correction is worth.</param>
/// <param name="FullAmount">For a recovery held down at the month's basic, what its days are worth; otherwise null.</param>
public sealed record PayrollAdjustmentProposal(Guid SourceRunId, int SourceYear, int SourceMonth, Guid EmployeeId, Guid LeaveId, decimal Days, decimal Amount,
    decimal? FullAmount = null);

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
    /// What the days of a recovery are worth when the offer was held down at the month's basic (null when it was not),
    /// so that only the days its money pays for count as charged. Encrypted at rest.
    /// </summary>
    public decimal?  FullAmount { get; private set; }

    public bool IsRefund => Days < 0m;

    /// <summary>Days of the difference that really changed what the person was paid: a kept refund in full, a kept recovery by the share of its days' worth that was taken.</summary>
    public decimal ChargedDays =>
        Status != PayrollAdjustmentStatus.Kept ? 0m
        : Days > 0m && Amount > 0m ? Days * Math.Min(AppliedAmount ?? Amount, Amount) / (FullAmount ?? Amount)
        : Days;

    /// <summary>Days someone has looked at and answered: what was charged, plus the whole of a dismissed difference.</summary>
    public decimal AnsweredDays => Status == PayrollAdjustmentStatus.Dismissed ? Days : ChargedDays;

    private PayrollAdjustment() { }

    internal static PayrollAdjustment Create(Guid runId, PayrollAdjustmentProposal p)
    {
        if (p.Days == 0m || p.Amount <= 0m) throw new ArgumentException("An adjustment needs days and a positive amount.");
        return new PayrollAdjustment
        {
            Id = Guid.NewGuid(), RunId = runId, SourceRunId = p.SourceRunId, SourceYear = p.SourceYear, SourceMonth = p.SourceMonth,
            EmployeeId = p.EmployeeId, LeaveId = p.LeaveId, Days = p.Days, Amount = p.Amount, FullAmount = p.FullAmount,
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
