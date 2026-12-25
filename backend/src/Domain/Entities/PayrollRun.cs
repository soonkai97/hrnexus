using HRNexus.Domain.Payroll;

namespace HRNexus.Domain.Entities;

public static class PayrollRunState
{
    public const string Draft     = "draft";
    public const string Submitted = "submitted";
    public const string Approved  = "approved";
    public const string Locked    = "locked";
}

/// <summary>The steps recorded in a run's history (who did what, by staff id).</summary>
public static class PayrollRunAction
{
    public const string Started   = "started";
    public const string Edited    = "edited";
    public const string Submitted = "submitted";
    public const string Returned  = "returned";
    public const string Approved  = "approved";
    public const string Locked    = "locked";
    public const string Reopened  = "reopened";
}

/// <summary>What is needed to reproduce a run's figures months later (copied from the calculator and the company policy when the run starts).</summary>
// WorkingDaysMask: the company's working week (bit mask of ISO weekdays) when the run was made, so a later correction counts days by the week
// that month was paid under. 0 = not recorded.
public sealed record PayrollRunBasis(string CalculatorVersion, decimal Divisor, decimal HoursPerWorkingDay, decimal DeductionCapRate, int PolicyVersion, int WorkingDaysMask = 0);

/// <summary>One unpaid-leave day a line used and what was deducted for it (so a later correction can be compared with what was really paid).</summary>
public sealed record PayrollRunUnpaidDayInput(DateOnly Date, decimal Days, Guid? LeaveId, decimal DeductionAmount);

/// <summary>The outcome of calculating one person, in the plain form the run stores.</summary>
public sealed record PayrollLineResult(
    decimal Gross,
    decimal Net,
    decimal EmployerCost,
    decimal UnappliedDeductions,
    IReadOnlyList<PayLine> Lines,
    IReadOnlyList<PayrollWarning> Warnings,
    IReadOnlyList<PayrollRunUnpaidDayInput> UnpaidDays);

/// <summary>
/// One month's payroll: the state machine (draft, submitted, approved, locked) and the people in it.
///
/// An aggregate root. It decides which step may follow which and who may take it, so that no caller can
/// approve a run out of order, approve figures they prepared, sign off their own pay, or change a run after
/// the approver has seen it. What it cannot know (who is whose reporting manager, whether a rate row is
/// verified, whether an earlier month is locked) the lifecycle commands check before they call it.
/// </summary>
public class PayrollRun
{
    private readonly List<PayrollRunLine>  _lines  = [];
    private readonly List<PayrollRunActor> _actors = [];
    private readonly List<PayrollAdjustment> _adjustments = [];

    public Guid     Id                 { get; private set; }
    public int      Year               { get; private set; }
    public int      Month              { get; private set; }
    public string   State              { get; private set; } = default!;
    /// <summary>Counts every change to the run or its lines; an EF concurrency token, so a stale save is refused.</summary>
    public long     Version            { get; private set; }
    /// <summary>Counts Return and Reopen. History rows carry the cycle they happened in.</summary>
    public int      Cycle              { get; private set; }
    public string   CalculatorVersion  { get; private set; } = default!;
    public decimal  Divisor            { get; private set; }
    public decimal  HoursPerWorkingDay { get; private set; }
    public decimal  DeductionCapRate   { get; private set; }
    public int      PolicyVersion      { get; private set; }
    /// <summary>The working week the figures were calculated under (0 for a run made before it was recorded).</summary>
    public int      WorkingDaysMask    { get; private set; }
    /// <summary>Set when a person took their payslip (Phase 8d) or a bank file was produced (Phase 8e); a run that was exported cannot be reopened.</summary>
    public DateTime? ExportedAt        { get; private set; }
    public DateTime CreatedAt          { get; private set; }

    public IReadOnlyList<PayrollRunLine>  Lines  => _lines;
    public IReadOnlyList<PayrollRunActor> Actors => _actors;
    /// <summary>Corrections to earlier locked months offered in this run (see <see cref="PayrollAdjustment"/>).</summary>
    public IReadOnlyList<PayrollAdjustment> Adjustments => _adjustments;

    private PayrollRun() { }

    public static PayrollRun Start(int year, int month, Guid startedBy, PayrollRunBasis basis, DateTime now)
    {
        if (month is < 1 or > 12) throw new ArgumentException("Month must be between 1 and 12.");
        if (year is < 2000 or > 2200) throw new ArgumentException("Year is out of the supported range.");
        var run = new PayrollRun
        {
            Id                 = Guid.NewGuid(),
            Year               = year,
            Month              = month,
            State              = PayrollRunState.Draft,
            CalculatorVersion  = basis.CalculatorVersion,
            Divisor            = basis.Divisor,
            HoursPerWorkingDay = basis.HoursPerWorkingDay,
            DeductionCapRate   = basis.DeductionCapRate,
            PolicyVersion      = basis.PolicyVersion,
            WorkingDaysMask    = basis.WorkingDaysMask,
            CreatedAt          = now,
        };
        run.Record(PayrollRunAction.Started, startedBy, now);
        return run;
    }

    // ── the people ───────────────────────────────────────────────────────────────

    public PayrollRunLine LineFor(Guid employeeId) =>
        _lines.FirstOrDefault(l => l.EmployeeId == employeeId)
        ?? throw new KeyNotFoundException("That person is not in this payroll run.");

    /// <summary>People who are in the run (not left out).</summary>
    public int     IncludedCount => _lines.Count(l => !l.Excluded);
    public decimal TotalGross    => _lines.Where(l => !l.Excluded).Sum(l => l.Gross);
    public decimal TotalNet      => _lines.Where(l => !l.Excluded).Sum(l => l.Net);

    // ── editing a draft ──────────────────────────────────────────────────────────

    public void AddLine(PayrollRunLine line, Guid addedBy, DateTime now)
    {
        EnsureState(PayrollRunState.Draft, "Only a draft run can be changed.");
        if (_lines.Any(l => l.EmployeeId == line.EmployeeId))
            throw new InvalidOperationException("That person is already in this payroll run.");
        line.AttachTo(Id);
        _lines.Add(line);
        RecordEdit(addedBy, now);
        Version++;
    }

    /// <summary>Sets the hand-entered inputs of one person: the PCB and whether they are left out (with a reason).</summary>
    public void SetLineInputs(Guid employeeId, decimal? pcb, bool excluded, string? excludedReason, Guid editedBy, DateTime now)
    {
        EnsureState(PayrollRunState.Draft, "Only a draft run can be changed.");
        var line = LineFor(employeeId);
        var leftOut = excluded && !line.Excluded;
        line.SetInputs(pcb, excluded, excludedReason);
        // Someone who is not paid by this run cannot be paid a correction by it: whatever was offered or decided for them goes
        // with it, so the difference is offered again in a run that does pay them (a kept correction must never read as settled).
        if (leftOut) _adjustments.RemoveAll(a => a.EmployeeId == employeeId);
        RecordEdit(editedBy, now);
        Version++;
    }

    /// <summary>Stores a calculation for one person, replacing the earlier one. The person's inputs are kept.</summary>
    public void ApplyResult(Guid employeeId, PayrollLineResult result, Guid editedBy, DateTime now)
    {
        EnsureState(PayrollRunState.Draft, "Only a draft run can be changed.");
        LineFor(employeeId).ApplyResult(result);
        RecordEdit(editedBy, now);
        Version++;
    }

    /// <summary>
    /// Replaces the corrections still waiting for a decision with the ones the leave module says are due now. Kept and
    /// dismissed ones are the record of what was decided and stay; an unchanged proposal keeps its row.
    /// </summary>
    public void ReplaceProposals(IReadOnlyList<PayrollAdjustmentProposal> due, Guid by, DateTime now)
    {
        EnsureState(PayrollRunState.Draft, "Only a draft run can be changed.");
        var open = _adjustments.Where(a => a.Status == PayrollAdjustmentStatus.Proposed).ToList();
        var toAdd = due.ToList();
        var toRemove = new List<PayrollAdjustment>();
        foreach (var a in open)
        {
            var same = toAdd.FindIndex(p => p.SourceRunId == a.SourceRunId && p.EmployeeId == a.EmployeeId && p.LeaveId == a.LeaveId
                                         && p.Days == a.Days && p.Amount == a.Amount && p.IsRefund == a.IsRefund && p.FullAmount == a.FullAmount);
            if (same >= 0) toAdd.RemoveAt(same);
            else toRemove.Add(a);
        }
        if (toAdd.Count == 0 && toRemove.Count == 0) return;
        foreach (var a in toRemove) _adjustments.Remove(a);
        foreach (var p in toAdd) _adjustments.Add(PayrollAdjustment.Create(Id, p));
        RecordEdit(by, now);
        Version++;
    }

    /// <summary>Keeps (it becomes a line on the person's pay) or dismisses a correction. It can be changed again while the run is a draft.</summary>
    public PayrollAdjustment DecideAdjustment(Guid adjustmentId, bool keep, Guid by, DateTime now)
    {
        EnsureState(PayrollRunState.Draft, "Only a draft run can be changed.");
        var a = _adjustments.FirstOrDefault(x => x.Id == adjustmentId)
            ?? throw new KeyNotFoundException("That adjustment is not in this payroll run.");
        // Each offer is measured from what was charged, so the newest one covers what this draft dismissed before it. Until it is
        // answered the dismissal stays as the latest answer but cannot be changed (keeping both would pay the same days twice);
        // once it is answered the dismissal goes, so it can never be switched later and pass for the latest answer.
        var others = _adjustments.Where(x => x.Id != a.Id && x.SourceRunId == a.SourceRunId
            && x.EmployeeId == a.EmployeeId && x.LeaveId == a.LeaveId).ToList();
        if (a.Status == PayrollAdjustmentStatus.Dismissed && others.Any(x => x.Status == PayrollAdjustmentStatus.Proposed))
            throw new InvalidOperationException("There is a newer adjustment for the same leave, which includes this one. Answer that one instead.");
        EnsureNotChargedTwice(a, keep);
        a.Decide(keep, by, now);
        foreach (var covered in others.Where(x => x.Status == PayrollAdjustmentStatus.Dismissed)) _adjustments.Remove(covered);
        RecordEdit(by, now);
        Version++;
        return a;
    }

    /// <summary>
    /// Leave cancelled and recorded again is a refund for one leave and a recovery for the other. They are answered together:
    /// giving up the refund while taking the recovery would charge the person more than the month costs. The refund is kept first,
    /// because a recovery on its own can fill the month to its basic, which hides that a refund is still owed.
    /// </summary>
    private void EnsureNotChargedTwice(PayrollAdjustment a, bool keep)
    {
        if (a.IsRefund == keep) return;   // keeping a refund or dismissing a recovery never takes money
        var sameMonth = _adjustments.Where(x => x.Id != a.Id && x.SourceRunId == a.SourceRunId && x.EmployeeId == a.EmployeeId).ToList();
        // An older dismissal on the same leave is covered by this offer, so it does not count.
        var clash = a.IsRefund
            ? sameMonth.Any(x => !x.IsRefund && x.Status != PayrollAdjustmentStatus.Dismissed)
            : sameMonth.Any(x => x.IsRefund && x.Status != PayrollAdjustmentStatus.Kept && x.LeaveId != a.LeaveId);
        if (!clash) return;
        var month = new DateTime(a.SourceYear, a.SourceMonth, 1).ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        throw new InvalidOperationException(
            $"This person has a refund and a recovery for {month}, and taking the recovery without giving the refund could charge them twice. " +
            "Keep the refund first and then the recovery (only the difference is charged), or dismiss the recovery first and then the refund.");
    }

    /// <summary>The corrections kept for one person: the ones that become lines on their pay.</summary>
    public IReadOnlyList<PayrollAdjustment> KeptAdjustmentsFor(Guid employeeId) =>
        _adjustments.Where(a => a.EmployeeId == employeeId && a.Status == PayrollAdjustmentStatus.Kept).ToList();

    /// <summary>Records the settings the figures were last calculated with (the company policy can change while a run is a draft).</summary>
    public void UpdateBasis(PayrollRunBasis basis)
    {
        EnsureState(PayrollRunState.Draft, "Only a draft run can be changed.");
        if (basis == new PayrollRunBasis(CalculatorVersion, Divisor, HoursPerWorkingDay, DeductionCapRate, PolicyVersion, WorkingDaysMask)) return;
        CalculatorVersion  = basis.CalculatorVersion;
        Divisor            = basis.Divisor;
        HoursPerWorkingDay = basis.HoursPerWorkingDay;
        DeductionCapRate   = basis.DeductionCapRate;
        PolicyVersion      = basis.PolicyVersion;
        WorkingDaysMask    = basis.WorkingDaysMask;
        Version++;
    }

    /// <summary>Only a draft that was never reviewed can be deleted: a run that was returned or reopened has history (and may have been paid) that must stay.</summary>
    public void EnsureCanDelete()
    {
        if (State != PayrollRunState.Draft)
            throw new InvalidOperationException("Only a draft payroll run can be deleted.");
        if (Cycle > 0)
            throw new InvalidOperationException("This payroll run was returned or reopened, so its history must stay and it cannot be deleted.");
    }

    // ── the lifecycle ────────────────────────────────────────────────────────────

    public void Submit(Guid by, DateTime now)
    {
        EnsureState(PayrollRunState.Draft, "Only a draft run can be submitted.");
        var included = _lines.Where(l => !l.Excluded).ToList();
        if (included.Count == 0)
            throw new InvalidOperationException("The run has nobody in it to pay.");
        if (included.Any(l => !l.Calculated))
            throw new InvalidOperationException("Every person in the run must be calculated before it is submitted.");
        // An unverified rate row is the accountant's gate at Approve; every other blocking warning stops here.
        if (included.Any(l => l.Warnings.Any(w => w.Blocking && w.Code != "unverified-rate")))
            throw new InvalidOperationException("A person in the run has a blocking warning; fix it before submitting.");
        if (included.Any(l => l.Net < 0m))
            throw new InvalidOperationException("A person in the run has negative net pay; fix it before submitting.");
        if (_adjustments.Any(a => a.Status == PayrollAdjustmentStatus.Proposed))
            throw new InvalidOperationException("An adjustment for an earlier month is waiting for a decision; keep or dismiss it before submitting (recalculate the run if the page does not show it).");
        State = PayrollRunState.Submitted;
        Record(PayrollRunAction.Submitted, by, now);
        Version++;
    }

    /// <summary>
    /// Confirms one person's line. WHO may do it (that person's reporting manager or a head of HR) is checked by
    /// the command; the run refuses the rules it can see itself: not your own line, not by someone who prepared
    /// the run, not twice, and not for someone who is left out.
    /// </summary>
    public void SignOff(Guid employeeId, Guid signerId, DateTime now)
    {
        EnsureState(PayrollRunState.Submitted, "Only a submitted run can be signed off.");
        var line = LineFor(employeeId);
        if (line.Excluded) throw new InvalidOperationException("That person is left out of the run, so there is nothing to sign.");
        if (signerId == employeeId) throw new InvalidOperationException("Nobody can sign off their own pay.");
        EnsureNotPreparer(signerId, "someone who prepared a run cannot sign it off");
        if (line.IsSignedOff) throw new InvalidOperationException("That line is already signed off.");
        line.SignOff(signerId, now);
        Version++;
    }

    public void Approve(Guid by, DateTime now)
    {
        EnsureState(PayrollRunState.Submitted, "Only a submitted run can be approved.");
        if (_lines.Any(l => !l.Excluded && !l.IsSignedOff))
            throw new InvalidOperationException("Every person's line must be signed off before the run is approved.");
        EnsureNotPreparer(by, "whoever prepared a run cannot approve it");
        if (_lines.Any(l => !l.Excluded && l.EmployeeId == by))
            throw new InvalidOperationException("Not allowed: nobody can approve a run that contains their own pay; another approver is needed.");
        State = PayrollRunState.Approved;
        Record(PayrollRunAction.Approved, by, now);
        Version++;
    }

    /// <summary>Sends a submitted or approved run back to draft with a reason. Every sign-off is cleared.</summary>
    public void Return(Guid by, string reason, DateTime now)
    {
        if (State is not (PayrollRunState.Submitted or PayrollRunState.Approved))
            throw new InvalidOperationException("Only a submitted or approved run can be returned.");
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Returning a run needs a reason.");
        if (reason.Trim().Length > 500) throw new ArgumentException("The reason can be at most 500 characters.");
        BackToDraft(PayrollRunAction.Returned, by, now, reason.Trim());
    }

    public void Lock(Guid by, DateTime now)
    {
        EnsureState(PayrollRunState.Approved, "Only an approved run can be locked.");
        // What each kept recovery really took: the 50% cap can take less than was offered, and only that part is settled.
        foreach (var a in _adjustments.Where(a => a.Status == PayrollAdjustmentStatus.Kept && !a.IsRefund))
            a.RecordApplied(_lines.Where(l => l.EmployeeId == a.EmployeeId && !l.Excluded)
                .SelectMany(l => l.Items).Where(i => i.SourceId == a.Id).Sum(i => i.Amount));
        State = PayrollRunState.Locked;
        Record(PayrollRunAction.Locked, by, now);
        Version++;
    }

    public void Reopen(Guid by, DateTime now)
    {
        EnsureState(PayrollRunState.Locked, "Only a locked run can be reopened.");
        if (ExportedAt is not null)
            throw new InvalidOperationException("Payslips, a bank file or a statutory listing were already produced for this run, so it cannot be reopened.");
        BackToDraft(PayrollRunAction.Reopened, by, now, null);
    }

    /// <summary>Called when a payslip reaches its owner (8d) or a bank file is produced (8e): the figures can no longer change under their number.</summary>
    public void MarkExported(DateTime now)
    {
        EnsureState(PayrollRunState.Locked, "Only a locked run can be exported.");
        ExportedAt ??= now;
        Version++;
    }

    // ── internals ────────────────────────────────────────────────────────────────

    private void BackToDraft(string action, Guid by, DateTime now, string? reason)
    {
        foreach (var l in _lines) l.ClearSignOff();
        foreach (var a in _adjustments) a.ClearApplied();
        State = PayrollRunState.Draft;
        Cycle++;
        Record(action, by, now, reason);
        Version++;
    }

    private void EnsureState(string expected, string message)
    {
        if (State != expected) throw new InvalidOperationException(message);
    }

    /// <summary>
    /// A "preparer" started the run, or edited or submitted it, in ANY round. The owner's rule is that whoever
    /// prepared the figures never signs or approves them; a Return or Reopen does not wash that away, because the
    /// hand-entered inputs they typed are still on the lines.
    /// </summary>
    /// <summary>Whether this person started, edited or submitted the run in any round: they may never sign or approve it.</summary>
    public bool HasPrepared(Guid staffId) =>
        _actors.Any(a => a.StaffId == staffId &&
            a.Action is PayrollRunAction.Started or PayrollRunAction.Edited or PayrollRunAction.Submitted);

    /// <summary>Whether this person's own pay is in the run (left-out people are not paid by it).</summary>
    public bool ContainsPayOf(Guid staffId) => _lines.Any(l => !l.Excluded && l.EmployeeId == staffId);

    /// <summary>Whether the run could be deleted (the same rule as <see cref="EnsureCanDelete"/>).</summary>
    public bool CanDelete => State == PayrollRunState.Draft && Cycle == 0;

    private void EnsureNotPreparer(Guid staffId, string message)
    {
        if (HasPrepared(staffId)) throw new InvalidOperationException($"Not allowed: {message}.");
    }

    private void Record(string action, Guid staffId, DateTime now, string? reason = null) =>
        _actors.Add(PayrollRunActor.Create(Id, staffId, action, Cycle, now, reason));

    /// <summary>One "edited" row per person is enough to know they edited.</summary>
    private void RecordEdit(Guid staffId, DateTime now)
    {
        if (!_actors.Any(a => a.StaffId == staffId && a.Action == PayrollRunAction.Edited))
            Record(PayrollRunAction.Edited, staffId, now);
    }
}

/// <summary>A row of a run's history: which step, by whom (staff id, never a display name), when and in which round.</summary>
public class PayrollRunActor
{
    public Guid     Id     { get; private set; }
    public Guid     RunId  { get; private set; }
    public Guid     StaffId { get; private set; }
    public string   Action { get; private set; } = default!;
    public int      Cycle  { get; private set; }
    public DateTime At     { get; private set; }
    public string?  Reason { get; private set; }

    private PayrollRunActor() { }

    internal static PayrollRunActor Create(Guid runId, Guid staffId, string action, int cycle, DateTime at, string? reason) =>
        new() { Id = Guid.NewGuid(), RunId = runId, StaffId = staffId, Action = action, Cycle = cycle, At = at, Reason = reason };
}
