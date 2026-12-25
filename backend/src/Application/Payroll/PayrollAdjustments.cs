using System.Globalization;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using HRNexus.Domain.Payroll;
using HRNexus.Domain.Policy;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Payroll;

/// <summary>
/// Finds the corrections a new run should offer: where the leave module now disagrees with what an earlier, locked run
/// deducted. A locked run is never touched; the difference is offered to the preparer in the next draft.
///
/// For each person and each leave in a locked month, the days now unpaid are compared with the days that run deducted
/// plus the differences kept since, and the latest one if it was dismissed, so a difference is offered once. The value is
/// worked out date by date: a day given back is worth what the run really deducted for it, a day added costs the salary in
/// force that day (with the divisor the run used, so a change of company policy alone never invents money). Changed dates
/// can therefore be worth something when the number of days is the same (not in a month that reached the cap, below).
///
/// A month never deducts more than its basic pay. Where a month reached that cap, days are no longer worth a day rate each:
/// offers go one way only and are held, together, to the difference between what has been taken and what the month would
/// take now. Once a correction was answered in such a month, its later offers are priced at the leave's average day, because
/// the money of a held offer no longer says which days it paid for. An offer held that way counts only the days its money pays for (<see cref="PayrollAdjustment.FullAmount"/>).
/// </summary>
public static class PayrollAdjustments
{
    /// <summary>Differences smaller than this are rounding of fractional days, not a change.</summary>
    private const decimal Tolerance = 0.0001m;

    /// <summary>
    /// Without a change in the number of days, less than this is the rounding of stored amounts to whole cents (a run puts the
    /// drift of up to a month of days on one of them).
    /// </summary>
    private const decimal MoneyTolerance = 0.20m;

    /// <summary>With a change in the number of days, less than this is still rounding and not worth a decision.</summary>
    private const decimal SmallestOffer = 0.05m;

    /// <param name="isRefund">Whether the person is owed the amount.</param>
    /// <param name="days">The days that explain it, or 0 when only the dates changed.</param>
    /// <param name="year">Year of the corrected month.</param>
    /// <param name="month">Corrected month, 1 to 12.</param>
    public static string Describe(bool isRefund, decimal days, int year, int month)
    {
        var what = days == 0m ? "for changed dates" : $"of {days.ToString("0.####", CultureInfo.InvariantCulture)} {(days == 1m ? "day" : "days")}";
        return $"Adjustment ({(isRefund ? "refund" : "recovery")} {what}, " +
               $"{new DateTime(year, month, 1).ToString("MMMM yyyy", CultureInfo.InvariantCulture)})";
    }

    // payablePeople: the people the run being prepared pays (in it and not left out). A correction needs a pay line to land on, so nobody else is offered one.
    public static async Task<IReadOnlyList<PayrollAdjustmentProposal>> DueAsync(IAppDbContext db, int year, int month,
        IReadOnlySet<Guid> payablePeople, CancellationToken ct)
    {
        var target = year * 12 + month;
        var sources = await db.PayrollRuns.AsNoTracking()
            .Include(r => r.Lines).ThenInclude(l => l.UnpaidDays)
            .Where(r => r.State == PayrollRunState.Locked
                     && r.Year * 12 + r.Month < target
                     && r.Year * 12 + r.Month >= target - AppConstants.Payroll.AdjustmentLookbackMonths)
            .OrderBy(r => r.Year).ThenBy(r => r.Month)
            .ToListAsync(ct);
        if (sources.Count == 0) return [];

        var sourceIds = sources.Select(s => s.Id).ToList();
        // The basic each line paid, read on its own: joined to the unpaid days it would multiply the rows.
        var basics = await db.PayrollRuns.AsNoTracking().Where(r => sourceIds.Contains(r.Id))
            .SelectMany(r => r.Lines).SelectMany(l => l.Items).Where(i => i.Type == "basic")
            .ToListAsync(ct);
        var basicByLine = basics.GroupBy(i => i.LineId).ToDictionary(g => g.Key, g => g.Sum(i => i.Amount));
        var decided = await db.PayrollRuns.AsNoTracking().SelectMany(r => r.Adjustments)
            .Where(a => sourceIds.Contains(a.SourceRunId) && a.Status != PayrollAdjustmentStatus.Proposed)
            .ToListAsync(ct);

        var due = new List<PayrollAdjustmentProposal>();
        foreach (var source in sources)
        {
            var loaded = await PayrollRunInputs.LoadAsync(db, source.Year, source.Month, ct);
            // The month is compared under the settings it was paid with, so a later change of the divisor, the working week or the
            // day length cannot turn into corrections. (Each leave costs the days of the week it was recorded with; see AsWorkedThen.) (A change to which leave types cost pay, or to the public holidays, is not pinned: the preparer decides.)
            var paidSchedule = new WorkSchedule(source.WorkingDaysMask != 0 ? source.WorkingDaysMask : loaded.Month.Company.DaysMask, source.HoursPerWorkingDay);
            var context = loaded.Month with { Divisor = source.Divisor, Company = paidSchedule };
            var people = loaded.People.ToDictionary(p => p.EmployeeId);

            foreach (var line in source.Lines.Where(l => !l.Excluded && payablePeople.Contains(l.EmployeeId)))
            {
                if (!people.TryGetValue(line.EmployeeId, out var person)) continue;
                var built = PayrollInputBuilder.Build(
                    person with { Pcb = null, Adjustments = null, Leave = [.. person.Leave.Select(l => AsWorkedThen(l, line.UnpaidDays, paidSchedule))] }, context);
                var now = built.UnpaidDays.GroupBy(d => d.LeaveId).ToDictionary(g => g.Key,
                    g => (Days: g.Sum(d => d.Days), Cost: g.Sum(d => PayrollRunCalculator.RawCost(d, built.Input))));
                // Cost is what the days are worth at the day rate; Amount is what the run took, which the cap can make less.
                var paid = line.UnpaidDays.GroupBy(d => d.LeaveId ?? Guid.Empty).ToDictionary(g => g.Key,
                    g => (Days: g.Sum(d => d.Days), Amount: g.Sum(d => d.DeductionAmount),
                          Cost: g.Sum(d => PayrollRunCalculator.RawCost(new UnpaidDayDraft(d.Date, d.Days, g.Key), built.Input))));
                var already = decided.Where(a => a.SourceRunId == source.Id && a.EmployeeId == line.EmployeeId).ToList();

                var basic = basicByLine.GetValueOrDefault(line.Id);
                var paidTotal = paid.Values.Sum(p => p.Amount);
                var taken = paidTotal + already.Where(a => a.Status == PayrollAdjustmentStatus.Kept)
                    .Sum(a => a.IsRefund ? -a.Amount : a.AppliedAmount ?? a.Amount);
                var costNow = now.Values.Sum(n => n.Cost);
                var fullWhenLocked = basic > 0m && paidTotal >= basic;
                // Once an offer for the month has been held, its days and its money stay apart: keep measuring by the money.
                var capped = basic > 0m && (fullWhenLocked || taken >= basic || costNow >= basic || already.Any(a => a.FullAmount != null));
                var offers = new List<PayrollAdjustmentProposal>();
                var givenUp = new List<PayrollAdjustmentProposal>();

                foreach (var leaveId in now.Keys.Union(paid.Keys).Union(already.Select(a => a.LeaveId)))
                {
                    var n = now.GetValueOrDefault(leaveId);
                    var p = paid.GetValueOrDefault(leaveId);
                    var settled = already.Where(a => a.LeaveId == leaveId).ToList();
                    // "Charged" is what really changed the person's pay (the run's deduction plus kept corrections). Nothing is offered when
                    // the leave now agrees with what was answered; otherwise the offer is measured from what was charged, so a dismissed
                    // refund never lets a day be charged twice.
                    var charged = p.Days + settled.Sum(a => a.ChargedDays);
                    var diff = n.Days - charged;
                    var answeredDays = Math.Abs(n.Days - Answered(p.Days, settled)) < Tolerance;
                    decimal change;
                    PayrollAdjustmentProposal Offer() => new(source.Id, source.Year, source.Month, line.EmployeeId, leaveId, diff,
                        MoneyRounding.Round(Math.Abs(change), RoundingRule.NearestCent), change < 0m);
                    if (capped && settled.Count > 0)
                    {
                        if (answeredDays || Math.Abs(diff) < Tolerance) continue;
                        change = diff * (diff > 0m
                            ? (n.Days > 0m ? n.Cost / n.Days : 0m)
                            : (p.Days > 0m ? p.Cost / p.Days : RecoveredPerDay(settled)));
                    }
                    else
                    {
                        change = capped
                            ? n.Cost - p.Cost
                            : ChangeByDate(leaveId, line.UnpaidDays, built) - settled.Sum(ChargedMoney);
                        var dismissed = Latest(settled) is { Status: PayrollAdjustmentStatus.Dismissed } d ? Signed(d, d.Amount) : 0m;
                        if (answeredDays && Math.Abs(change - dismissed) < MoneyTolerance)
                        {
                            if (!capped && dismissed < 0m && change < 0m) givenUp.Add(Offer());
                            continue;
                        }
                        var explained = Math.Abs(diff) >= Tolerance && diff > 0m == change > 0m;
                        // A held offer keeps track of what is left of it in days, so a capped month offers no change of dates alone.
                        if (capped && !explained) continue;
                        if (Math.Abs(change) < (explained ? SmallestOffer : MoneyTolerance)) continue;
                    }
                    var offer = Offer();
                    if (offer.Amount > 0m) offers.Add(offer);
                }

                if (!capped)
                {
                    // A refund given up is money the month still has. A recovery on top of it could charge the same days twice (leave
                    // cancelled, then recorded again), so the refund is offered again, to be answered together with the recovery.
                    if (offers.Any(o => !o.IsRefund)) offers.AddRange(givenUp);
                    due.AddRange(offers);
                    continue;
                }

                // Money someone already answered by dismissing it, for a leave that still looks as it did then, is not up
                // for offer again under another leave. A recovery given up that way also stays given up when other days are
                // cancelled, so it adds to what can be refunded (never the reverse, which could pass the basic).
                var standing = already.GroupBy(a => a.LeaveId)
                    .Where(g => Math.Abs(now.GetValueOrDefault(g.Key).Days - Answered(paid.GetValueOrDefault(g.Key).Days, [.. g])) < Tolerance)
                    .Select(g => (Answer: Latest([.. g])!, Kept: g.Sum(ChargedMoney)))
                    .Where(x => x.Answer.Status == PayrollAdjustmentStatus.Dismissed && StillAsAnswered(x.Answer, x.Kept))
                    .Select(x => x.Answer).ToList();

                // The day count cannot say whether a dismissed change of dates still stands; its money can.
                bool StillAsAnswered(PayrollAdjustment a, decimal kept) => a.DaysExplained != 0m
                    || Math.Abs(ChangeByDate(a.LeaveId, line.UnpaidDays, built) - kept - Signed(a, a.Amount)) < MoneyTolerance;
                var wouldTakeNow = Math.Min(MoneyRounding.Round(costNow, RoundingRule.NearestCent), basic);
                due.AddRange(HeldToTheCap(offers,
                    refundRoom: taken - wouldTakeNow + standing.Where(a => !a.IsRefund).Sum(a => a.Amount)
                                                      - standing.Where(a => a.IsRefund).Sum(a => a.Amount),
                    recoveryRoom: wouldTakeNow - taken - standing.Where(a => !a.IsRefund).Sum(a => a.Amount),
                    fullWhenLocked));
            }
        }
        return due;
    }

    /// <summary>
    /// A leave as the paid month sees it. It may have been recorded, or counted again, by another week since, so it costs the days
    /// that both its week and the month's week work, and every date the run did deduct for it. A change of the working week alone
    /// is then never a correction. (Seven days means calendar-day leave marked no-show: only the month's week counts.)
    /// </summary>
    private static PayrollLeaveRow AsWorkedThen(PayrollLeaveRow leave, IReadOnlyList<PayrollRunUnpaidDay> deducted, WorkSchedule paid) =>
        leave.CountedWith is not { } recorded || recorded.IsoDays.Length == 7
            ? leave
            : leave with
            {
                CountedWith = recorded with { DaysMask = recorded.DaysMask & paid.DaysMask },
                AlreadyDeducted = deducted.Where(d => d.LeaveId == leave.Id).Select(d => d.Date).ToHashSet(),
            };

    /// <summary>
    /// What one leave costs now, less what the run deducted for it. A date that is still unpaid keeps the amount the run
    /// took for it, so only dates that changed are worth anything.
    /// </summary>
    private static decimal ChangeByDate(Guid leaveId, IReadOnlyList<PayrollRunUnpaidDay> deducted, BuiltInput built)
    {
        var paid = deducted.Where(d => (d.LeaveId ?? Guid.Empty) == leaveId).ToDictionary(d => d.Date, d => (d.Days, Amount: d.DeductionAmount));
        var now = built.UnpaidDays.Where(d => d.LeaveId == leaveId).ToDictionary(d => d.Date, d => d.Days);
        var change = 0m;
        foreach (var date in paid.Keys.Union(now.Keys))
        {
            var was = paid.GetValueOrDefault(date);
            var more = now.GetValueOrDefault(date) - was.Days;
            if (more < 0m) change += was.Amount * more / was.Days;
            else if (more > 0m) change += PayrollRunCalculator.RawCost(new UnpaidDayDraft(date, more, leaveId), built.Input);
        }
        return change;
    }

    /// <summary>What a kept correction changed the pay by: positive when it was taken, negative when it was given back.</summary>
    private static decimal ChargedMoney(PayrollAdjustment a) =>
        a.Status == PayrollAdjustmentStatus.Kept ? Signed(a, a.AppliedAmount ?? a.Amount) : 0m;

    private static decimal Signed(PayrollAdjustment a, decimal amount) => a.IsRefund ? -amount : amount;

    /// <summary>
    /// The days of one leave someone has looked at and answered: what was charged, plus the latest difference if it was
    /// dismissed. Every offer is measured from what was charged, so a later answer already covers the earlier dismissals.
    /// </summary>
    private static decimal Answered(decimal paidDays, IReadOnlyList<PayrollAdjustment> settled) =>
        paidDays + settled.Sum(a => a.ChargedDays)
        + (Latest(settled) is { Status: PayrollAdjustmentStatus.Dismissed } dismissed ? dismissed.Days : 0m);

    private static PayrollAdjustment? Latest(IReadOnlyList<PayrollAdjustment> settled) => settled.MaxBy(a => a.DecidedAt);

    /// <summary>
    /// Holds one person's offers for a capped month to what the month as a whole is out by. Only that direction has room:
    /// a refund and a recovery offered side by side could be answered one way only, taking more than the basic.
    /// </summary>
    private static IEnumerable<PayrollAdjustmentProposal> HeldToTheCap(IReadOnlyList<PayrollAdjustmentProposal> offers,
        decimal refundRoom, decimal recoveryRoom, bool fullWhenLocked)
    {
        foreach (var offer in offers)
        {
            var refund = offer.IsRefund;
            var amount = Math.Min(offer.Amount, refund ? refundRoom : recoveryRoom);
            if (amount <= 0m) continue;
            if (refund) refundRoom -= amount; else recoveryRoom -= amount;
            // A cent of rounding is not a holding. In a month already full when locked, the days past the basic were never
            // paid for, so giving them back in full is what brings the days and the money together again.
            var held = offer.Amount - amount > 0.01m && !(refund && fullWhenLocked);
            yield return offer with { Amount = amount, FullAmount = held ? offer.Amount : null };
        }
    }

    /// <summary>What a day was worth when an earlier recovery took it back (used to value a refund of a day that was only ever recovered).</summary>
    private static decimal RecoveredPerDay(IReadOnlyList<PayrollAdjustment> settled)
    {
        var kept = settled.Where(a => a.Status == PayrollAdjustmentStatus.Kept && a.Days > 0m && !a.IsRefund).ToList();
        var days = kept.Sum(a => a.ChargedDays);
        return days > 0m ? kept.Sum(a => a.AppliedAmount ?? a.Amount) / days : 0m;
    }
}
