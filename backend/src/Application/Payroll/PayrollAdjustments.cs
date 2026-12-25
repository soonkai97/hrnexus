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
/// plus the differences kept since, and the latest one if it was dismissed, so a difference is offered once. A refund is
/// valued with what the run really deducted per day; a recovery with what a day of that month costs now (the salary in force
/// that day, and the divisor the run used, so a change of company policy alone never invents money).
///
/// A month never deducts more than its basic pay. Where a month reached that cap, days are no longer worth a day rate each:
/// offers go one way only and are held, together, to the difference between what has been taken and what the month would
/// take now. An offer held that way counts only the days its money pays for (<see cref="PayrollAdjustment.FullAmount"/>).
/// </summary>
public static class PayrollAdjustments
{
    /// <summary>Differences smaller than this are rounding of fractional days, not a change.</summary>
    private const decimal Tolerance = 0.0001m;

    public static string Describe(bool isRefund, decimal days, int year, int month)
    {
        var d = Math.Abs(days);
        return $"Adjustment ({(isRefund ? "refund" : "recovery")} of {d.ToString("0.####", CultureInfo.InvariantCulture)} {(d == 1m ? "day" : "days")}, " +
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
            // day length cannot turn into corrections. (A change to which leave types cost pay, or to the public holidays, is not pinned: the preparer decides.)
            var paidSchedule = new WorkSchedule(source.WorkingDaysMask != 0 ? source.WorkingDaysMask : loaded.Month.Company.DaysMask, source.HoursPerWorkingDay);
            var context = loaded.Month with { Divisor = source.Divisor, Company = paidSchedule };
            var people = loaded.People.ToDictionary(p => p.EmployeeId);

            foreach (var line in source.Lines.Where(l => !l.Excluded && payablePeople.Contains(l.EmployeeId)))
            {
                if (!people.TryGetValue(line.EmployeeId, out var person)) continue;
                var built = PayrollInputBuilder.Build(person with { Pcb = null, Adjustments = null }, context);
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

                foreach (var leaveId in now.Keys.Union(paid.Keys).Union(already.Select(a => a.LeaveId)))
                {
                    var n = now.GetValueOrDefault(leaveId);
                    var p = paid.GetValueOrDefault(leaveId);
                    var settled = already.Where(a => a.LeaveId == leaveId).ToList();
                    // "Charged" is what really changed the person's pay (the run's deduction plus kept corrections). Nothing is offered when
                    // the leave now agrees with what was answered; otherwise the offer is measured from what was charged, so a dismissed
                    // refund never lets a day be charged twice.
                    var charged = p.Days + settled.Sum(a => a.ChargedDays);
                    if (Math.Abs(n.Days - Answered(p.Days, settled)) < Tolerance) continue;
                    var diff = n.Days - charged;
                    if (Math.Abs(diff) < Tolerance) continue;

                    var unit = diff > 0m
                        ? (n.Days > 0m ? n.Cost / n.Days : 0m)
                        : (p.Days > 0m ? (capped ? p.Cost : p.Amount) / p.Days : RecoveredPerDay(settled));
                    var amount = MoneyRounding.Round(Math.Abs(diff) * unit, RoundingRule.NearestCent);
                    if (amount <= 0m) continue;
                    offers.Add(new PayrollAdjustmentProposal(source.Id, source.Year, source.Month, line.EmployeeId, leaveId, diff, amount));
                }

                if (!capped) { due.AddRange(offers); continue; }

                // Money someone already answered by dismissing it, for a leave that still looks as it did then, is not up
                // for offer again under another leave. A recovery given up that way also stays given up when other days are
                // cancelled, so it adds to what can be refunded (never the reverse, which could pass the basic).
                var standing = already.GroupBy(a => a.LeaveId)
                    .Where(g => Math.Abs(now.GetValueOrDefault(g.Key).Days - Answered(paid.GetValueOrDefault(g.Key).Days, [.. g])) < Tolerance)
                    .Select(g => Latest([.. g])!)
                    .Where(a => a.Status == PayrollAdjustmentStatus.Dismissed).ToList();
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
            var refund = offer.Days < 0m;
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
        var kept = settled.Where(a => a.Status == PayrollAdjustmentStatus.Kept && a.Days > 0m).ToList();
        var days = kept.Sum(a => a.ChargedDays);
        return days > 0m ? kept.Sum(a => a.AppliedAmount ?? a.Amount) / days : 0m;
    }
}
