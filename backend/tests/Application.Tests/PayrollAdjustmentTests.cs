using HRNexus.Application.Common;
using HRNexus.Application.Payroll.Commands.Run;
using HRNexus.Application.Payroll.Queries;
using HRNexus.Application.Tests.Infrastructure;
using HRNexus.Domain.Leave;
using HRNexus.Domain.Policy;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Application.Tests;

/// <summary>
/// Corrections to a month that is already locked (leave approved or withdrawn after the pay was settled).
///
/// WHY these tests matter: a locked run is the record of what was paid, so a late change must never touch it. The
/// difference is offered to the preparer as an adjustment in the next run; the preparer decides, the decision is
/// remembered so nobody is refunded or charged twice, and a correction is valued with what was really deducted.
/// </summary>
public class PayrollAdjustmentTests
{
    // 3000 / 26 = 115.38 per unpaid day (the company default divisor).
    private const decimal Day = 115.38m;

    private sealed class Ctx
    {
        public required PayrollRunKit Kit { get; init; }
        public required E.Staff Prep { get; init; }
        public required E.Staff Hohr { get; init; }
        public required E.Staff Alice { get; init; }
        public PayrollActor P => PayrollRunKit.Act(Prep);
        public PayrollActor H => PayrollRunKit.Act(Hohr);
        public long Version(Guid runId) => Kit.Db.PayrollRuns.AsNoTracking().Single(r => r.Id == runId).Version;
    }

    private static async Task<Ctx> CompanyAsync()
    {
        var k = new PayrollRunKit();
        await k.SeedAndVerifyRatesAsync(true);
        var prep = await k.PreparerAsync();
        var hohr = await k.HeadOfHrAsync();
        var alice = await k.PersonAsync("ALICE", 3000m);
        return new Ctx { Kit = k, Prep = prep, Hohr = hohr, Alice = alice };
    }

    private static Task<Guid> Start(Ctx c, int year, int month) =>
        new StartPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new StartPayrollRunCommand(year, month, c.P), CancellationToken.None);

    /// <summary>Submits, signs off, approves and locks a run, the way the people would.</summary>
    private static async Task LockAsync(Ctx c, Guid runId)
    {
        var k = c.Kit;
        await new SubmitPayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new SubmitPayrollRunCommand(runId, c.Version(runId), c.P), CancellationToken.None);
        await new SignOffAllPayrollLinesCommandHandler(k.Db, k.Audit, k.Clock).Handle(new SignOffAllPayrollLinesCommand(runId, c.Version(runId), c.H), CancellationToken.None);
        await new ApprovePayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new ApprovePayrollRunCommand(runId, c.Version(runId), c.H), CancellationToken.None);
        await new LockPayrollRunCommandHandler(k.Db, k.Audit, k.Clock, k.Payslips).Handle(new LockPayrollRunCommand(runId, c.Version(runId), c.H), CancellationToken.None);
    }

    private static async Task<E.LeaveRequest> UnpaidLeaveAsync(Ctx c, DateTime day, string status = "approved", E.Staff? who = null)
    {
        var leave = E.LeaveRequest.Create((who ?? c.Alice).Id, "unpaid", day, day, null, null, 8m, null);
        leave.Update("unpaid", day, day, null, null, 8m, null, status);
        c.Kit.Db.LeaveRequests.Add(leave);
        await c.Kit.Db.SaveChangesAsync();
        return leave;
    }

    /// <summary>October is locked (with or without a day of unpaid leave already in it) and the next run is the draft for November.</summary>
    private static async Task<(Ctx C, Guid October, E.LeaveRequest? Leave)> LockedOctoberAsync(bool leaveBeforeLock)
    {
        var c = await CompanyAsync();
        E.LeaveRequest? leave = null;
        if (leaveBeforeLock) leave = await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var october = await Start(c, 2026, 10);
        await LockAsync(c, october);
        return (c, october, leave);
    }

    private static async Task<PayrollRunDetailDto> DetailAsync(Ctx c, Guid runId) =>
        await new GetPayrollRunQueryHandler(c.Kit.Db).Handle(new GetPayrollRunQuery(runId, c.Prep.Id), CancellationToken.None);

    private static async Task<List<PayrollAdjustmentDto>> AdjustmentsAsync(Ctx c, Guid runId) =>
        [.. (await DetailAsync(c, runId)).Adjustments];

    private static Task<long> Decide(Ctx c, Guid runId, Guid adjustmentId, bool keep, PayrollActor? by = null, long? version = null) =>
        new DecidePayrollAdjustmentCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock)
            .Handle(new DecidePayrollAdjustmentCommand(runId, adjustmentId, keep, version ?? c.Version(runId), by ?? c.P), CancellationToken.None);

    private static Task<long> Recalculate(Ctx c, Guid runId) =>
        new RecalculatePayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new RecalculatePayrollRunCommand(runId, c.Version(runId), c.P), CancellationToken.None);

    private static async Task<E.PayrollRunLine> LineAsync(Ctx c, Guid runId)
    {
        var run = await c.Kit.Db.PayrollRuns.AsNoTracking().Include(r => r.Lines).SingleAsync(r => r.Id == runId);
        await c.Kit.Db.PayrollRuns.AsNoTracking().Where(r => r.Id == runId).SelectMany(r => r.Lines).Include(l => l.Items).LoadAsync();
        return run.LineFor(c.Alice.Id);
    }

    // ── what is proposed ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Leave_approved_after_the_lock_is_offered_as_a_recovery_and_the_locked_run_is_untouched()
    {
        var (c, october, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        var grossBefore = (await LineAsync(c, october)).Gross;
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));

        var november = await Start(c, 2026, 11);

        var a = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal("recovery", a.Kind);
        Assert.Equal(1m, a.Days);
        Assert.Equal(Day, a.Amount);
        Assert.Equal((2026, 10), (a.SourceYear, a.SourceMonth));
        Assert.Equal("proposed", a.Status);
        Assert.Equal("ALICE", a.StaffId);
        Assert.Equal(grossBefore, (await LineAsync(c, october)).Gross);
    }

    [Fact]
    public async Task Leave_withdrawn_after_the_lock_is_offered_as_a_refund_of_what_was_really_deducted()
    {
        var (c, _, leave) = await LockedOctoberAsync(leaveBeforeLock: true);
        var tracked = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave!.Id);
        tracked.Cancel();
        await c.Kit.Db.SaveChangesAsync();

        var november = await Start(c, 2026, 11);

        var a = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal("refund", a.Kind);
        Assert.Equal(1m, a.Days);
        Assert.Equal(Day, a.Amount);
    }

    [Fact]
    public async Task Nothing_is_offered_when_the_leave_has_not_changed()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: true);

        var november = await Start(c, 2026, 11);

        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    [Fact]
    public async Task Someone_left_out_of_the_locked_run_is_not_charged_for_leave_they_were_never_deducted_for()
    {
        var c = await CompanyAsync();
        await c.Kit.PersonAsync("BOB", 3000m); // someone else is paid, so the run can go through
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var october = await Start(c, 2026, 10);
        await new UpdatePayrollRunLineCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(
            new UpdatePayrollRunLineCommand(october, c.Alice.Id, null, true, "Paid outside the system", c.Version(october), c.P), CancellationToken.None);
        await LockAsync(c, october);

        var november = await Start(c, 2026, 11);

        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    // ── public holidays entered or removed after the lock ─────────────────────────

    private static async Task SaveHolidaysAsync(Ctx c, params int[] octoberDays)
    {
        var calendar = await c.Kit.Db.HolidayCalendars.Include(h => h.Holidays).SingleOrDefaultAsync(h => h.Year == 2026);
        if (calendar is null) c.Kit.Db.HolidayCalendars.Add(calendar = E.HolidayCalendar.Create(2026));
        calendar.Replace(octoberDays.Select(d => (new DateOnly(2026, 10, d), "Founders Day")), null);
        await c.Kit.Db.SaveChangesAsync();
    }

    /// <summary>WHY: the holiday was owed when the month was paid, so entering it late gives the day back, once.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_holiday_entered_after_the_lock_is_offered_once_as_a_refund(bool keep)
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: true);
        await SaveHolidaysAsync(c, 7);

        var november = await Start(c, 2026, 11);
        var a = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal(("refund", 1m, Day), (a.Kind, a.Days, a.Amount));

        await Decide(c, november, a.Id, keep);
        await LockAsync(c, november);
        Assert.Empty(await AdjustmentsAsync(c, await Start(c, 2026, 12)));
    }

    [Fact]
    public async Task A_holiday_removed_after_the_lock_is_offered_as_a_recovery()
    {
        var c = await CompanyAsync();
        await SaveHolidaysAsync(c, 7);
        await UnpaidRangeAsync(c, new DateTime(2026, 10, 6), new DateTime(2026, 10, 8));
        var october = await Start(c, 2026, 10);
        await LockAsync(c, october);
        await SaveHolidaysAsync(c);

        var a = Assert.Single(await AdjustmentsAsync(c, await Start(c, 2026, 11)));

        Assert.Equal(("recovery", 1m, Day), (a.Kind, a.Days, a.Amount));
    }

    /// <summary>WHY: 27 unpaid days cost no more than the basic, and so do 26: giving one back would pay someone who worked no day.</summary>
    [Fact]
    public async Task A_late_holiday_in_a_full_month_of_unpaid_leave_offers_no_refund_until_the_month_costs_less_than_the_basic()
    {
        var (c, _) = await LockedMonSatOctoberAsync(unpaidUpTo: 31);
        await SaveHolidaysAsync(c, 7);
        var november = await Start(c, 2026, 11);
        Assert.Empty(await AdjustmentsAsync(c, november));

        await SaveHolidaysAsync(c, 7, 8);   // 25 days cost 2884.62
        await Recalculate(c, november);

        var a = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal(("refund", Day), (a.Kind, a.Amount));
    }

    // ── a raise inside the leave ─────────────────────────────────────────────────
    // RM 2,600 up to 15 October (RM 100 a day) and RM 5,200 from the 16th (RM 200 a day), on unpaid leave from Monday 12
    // to Tuesday 20 October: four days at 100 and three at 200. The days are not worth the same, so an average is wrong.

    private static async Task<(Ctx C, E.LeaveRequest Leave)> LockedAcrossARaiseAsync(params int[] holidays)
    {
        var c = await CompanyWithARaiseAsync(holidays);
        var leave = await UnpaidRangeAsync(c, Oct(12), Oct(20));
        await LockAsync(c, await Start(c, 2026, 10));
        return (c, leave);
    }

    private static async Task<Ctx> CompanyWithARaiseAsync(params int[] holidays)
    {
        var c = await CompanyAsync();
        c.Kit.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Alice.Id, new DateOnly(2026, 10, 1), 2600m, "monthly", null, null, null));
        c.Kit.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Alice.Id, new DateOnly(2026, 10, 16), 5200m, "monthly", null, null, null));
        if (holidays.Length > 0) await SaveHolidaysAsync(c, holidays);
        await c.Kit.Db.SaveChangesAsync();
        return c;
    }

    private static void WorkMondayToSaturday(Ctx c)
    {
        var policy = E.CompanyPolicy.Default();
        policy.Update([1, 2, 3, 4, 5, 6], 8m, 3, 30, "capped", 14m, 26m, "admin");
        c.Kit.Db.CompanyPolicies.Add(policy);
    }

    [Theory]
    [InlineData(14, 100)]
    [InlineData(20, 200)]
    public async Task A_day_given_back_is_worth_what_that_day_cost_not_the_average_of_the_leave(int holiday, int worth)
    {
        var (c, _) = await LockedAcrossARaiseAsync();
        await SaveHolidaysAsync(c, holiday);

        var a = Assert.Single(await AdjustmentsAsync(c, await Start(c, 2026, 11)));

        Assert.Equal(("refund", 1m, (decimal)worth), (a.Kind, a.Days, a.Amount));
    }

    [Theory]
    [InlineData(14, 100)]
    [InlineData(20, 200)]
    public async Task A_day_taken_back_costs_the_salary_in_force_on_that_day(int holiday, int worth)
    {
        var (c, _) = await LockedAcrossARaiseAsync(holiday);
        await SaveHolidaysAsync(c);

        var a = Assert.Single(await AdjustmentsAsync(c, await Start(c, 2026, 11)));

        Assert.Equal(("recovery", 1m, (decimal)worth), (a.Kind, a.Days, a.Amount));
    }

    /// <summary>WHY: the number of unpaid days is the same, but RM 100 too much was taken; counting days alone would never say so.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_holiday_moved_across_the_raise_offers_the_difference_once(bool keep)
    {
        var (c, _) = await LockedAcrossARaiseAsync(14);
        await SaveHolidaysAsync(c, 19);
        var november = await StartAfterAsync(c, 2026, 11);
        var grossBefore = (await LineAsync(c, november)).Gross;

        var a = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal(("refund", 0m, 100m), (a.Kind, a.Days, a.Amount));
        await Decide(c, november, a.Id, keep);

        var line = await LineAsync(c, november);
        Assert.Equal(grossBefore + (keep ? 100m : 0m), line.Gross);
        if (keep) Assert.Contains(line.Items, i => i.Description == "Adjustment (refund for changed dates, October 2026)");
        await LockAsync(c, november);
        Assert.Empty(await AdjustmentsAsync(c, await StartAfterAsync(c, 2026, 12)));
    }

    /// <summary>WHY: one unpaid day fewer, yet the month costs RM 100 more: the money decides the direction, not the day count.</summary>
    [Fact]
    public async Task Fewer_but_dearer_days_are_a_recovery()
    {
        var (c, _) = await LockedAcrossARaiseAsync(19, 20);   // 4 x 100 + 200 = 600
        await SaveHolidaysAsync(c, 13, 14, 15);               // 100 + 3 x 200 = 700

        var a = Assert.Single(await AdjustmentsAsync(c, await Start(c, 2026, 11)));

        Assert.Equal(("recovery", 0m, 100m), (a.Kind, a.Days, a.Amount));
    }

    [Fact]
    public async Task What_is_left_after_a_kept_refund_is_the_money_still_owed_not_an_average()
    {
        var (c, leave) = await LockedAcrossARaiseAsync();     // 1000 was taken
        await SaveHolidaysAsync(c, 20);
        await AnswerAndLockAsync(c, 2026, 11, keep: true);    // 200 was given back
        await CancelLeaveAsync(c, leave.Id);

        var a = await OfferedAfterAsync(c, 2026, 12);

        Assert.Equal(("refund", 6m, 800m), (a.Kind, a.Days, a.Amount));
    }

    [Fact]
    public async Task A_holiday_moved_back_after_the_difference_was_paid_recovers_it()
    {
        var (c, _) = await LockedAcrossARaiseAsync(14);
        await SaveHolidaysAsync(c, 19);
        await AnswerAndLockAsync(c, 2026, 11, keep: true);
        await SaveHolidaysAsync(c, 14);

        var a = await OfferedAfterAsync(c, 2026, 12);

        Assert.Equal(("recovery", 0m, 100m), (a.Kind, a.Days, a.Amount));
    }

    /// <summary>WHY: days are stored in whole cents, so moving a day at one salary leaves a cent of rounding, which is nobody's money.</summary>
    [Fact]
    public async Task Dates_moved_at_the_same_salary_offer_nothing()
    {
        var c = await CompanyAsync();
        var leave = await UnpaidRangeAsync(c, Oct(5), Oct(9));   // four days at 115.38 and the last, with the rounding, at 115.40
        await LockAsync(c, await Start(c, 2026, 10));
        leave = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave.Id);
        leave.Update("unpaid", Oct(2), Oct(8), null, null, 8m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();

        Assert.Empty(await AdjustmentsAsync(c, await Start(c, 2026, 11)));
    }

    /// <summary>WHY: every offer has to be answered before the run can be submitted, so two cents of rounding must not become one.</summary>
    [Fact]
    public async Task Rounding_that_happens_to_match_a_change_in_days_is_not_offered()
    {
        var c = await CompanyAsync();
        c.Kit.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Alice.Id, new DateOnly(2026, 10, 16), 6000m, "monthly", null, null, null));
        await SaveHolidaysAsync(c, 16);
        await UnpaidRangeAsync(c, Oct(7), Oct(16));
        await LockAsync(c, await Start(c, 2026, 10));   // seven days at 115.38
        await SaveHolidaysAsync(c, 14, 15);             // two of them back, and one added at 230.77

        Assert.Empty(await AdjustmentsAsync(c, await Start(c, 2026, 11)));
    }

    /// <summary>WHY: a held offer without days could not say what is left of it, so the rest would be lost. Such a month offers changes in days only.</summary>
    [Fact]
    public async Task Changed_dates_alone_offer_nothing_in_a_month_that_reached_the_basic()
    {
        var c = await CompanyWithARaiseAsync(19);
        WorkMondayToSaturday(c);
        await UnpaidRangeAsync(c, Oct(1), Oct(2));
        await UnpaidRangeAsync(c, Oct(3), Oct(31));
        await LockAsync(c, await Start(c, 2026, 10));   // 3900 of the 3941.94 basic
        await SaveHolidaysAsync(c, 14);                 // 4000

        Assert.Empty(await AdjustmentsAsync(c, await Start(c, 2026, 11)));
    }

    /// <summary>WHY: a refund given up for dates that then moved back is about nothing, so it must not shrink what is owed for another leave.</summary>
    [Fact]
    public async Task A_dismissed_change_of_dates_no_longer_counts_once_the_dates_move_back()
    {
        var c = await CompanyWithARaiseAsync(14);
        WorkMondayToSaturday(c);
        await UnpaidRangeAsync(c, Oct(3), Oct(31));
        await LockAsync(c, await Start(c, 2026, 10));          // 3800 of the 3941.94 basic
        await SaveHolidaysAsync(c, 19);
        await AnswerAndLockAsync(c, 2026, 11, keep: false);   // 100 back, given up
        await SaveHolidaysAsync(c, 14);
        var other = await UnpaidRangeAsync(c, Oct(1), Oct(2));
        await AnswerAndLockAsync(c, 2026, 12, keep: true);    // 200 more, held at 141.94
        await CancelLeaveAsync(c, other.Id);

        var a = await OfferedAfterAsync(c, 2027, 1);

        Assert.Equal(("refund", 141.94m), (a.Kind, a.Amount));
    }

    // ── the same days charged once ───────────────────────────────────────────────
    // Leave cancelled and recorded again is a refund for one leave and a recovery for the other. Giving up the refund and
    // taking the recovery would charge the person more than the month costs.

    /// <summary>October locked with the 7th and 8th unpaid; that leave is then cancelled and the same days recorded as another one.</summary>
    private static async Task<(Ctx C, E.LeaveRequest Again)> RecordedAgainAsync()
    {
        var c = await CompanyAsync();
        var first = await UnpaidRangeAsync(c, Oct(7), Oct(8));
        await LockAsync(c, await Start(c, 2026, 10));
        await CancelLeaveAsync(c, first.Id);
        return (c, await UnpaidRangeAsync(c, Oct(7), Oct(8)));
    }

    [Theory]
    [InlineData("proposed")]
    [InlineData("kept")]
    public async Task The_refund_cannot_be_dismissed_while_the_recovery_is_open_or_kept(string recoveryIs)
    {
        var (c, _) = await RecordedAgainAsync();
        var november = await Start(c, 2026, 11);
        var offers = await AdjustmentsAsync(c, november);
        var refund = offers.Single(a => a.Kind == "refund");
        if (recoveryIs == "kept")
        {
            await Decide(c, november, refund.Id, keep: true);
            await Decide(c, november, offers.Single(a => a.Kind == "recovery").Id, keep: true);
        }

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, november, refund.Id, keep: false));

        Assert.Contains("October 2026", refused.Message);
        c.Kit.Db.ChangeTracker.Clear();
        Assert.Equal(recoveryIs, (await AdjustmentsAsync(c, november)).Single(a => a.Id == refund.Id).Status);
    }

    [Fact]
    public async Task A_dismissed_recovery_can_be_kept_after_all_only_once_the_refund_is_kept()
    {
        var (c, _) = await RecordedAgainAsync();
        var november = await Start(c, 2026, 11);
        var offers = await AdjustmentsAsync(c, november);
        var recovery = offers.Single(a => a.Kind == "recovery");
        var refund = offers.Single(a => a.Kind == "refund");
        await Decide(c, november, recovery.Id, keep: false);
        await Decide(c, november, refund.Id, keep: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, november, recovery.Id, keep: true));
        c.Kit.Db.ChangeTracker.Clear();
        await Decide(c, november, refund.Id, keep: true);
        await Decide(c, november, recovery.Id, keep: true);

        Assert.All(await AdjustmentsAsync(c, november), a => Assert.Equal("kept", a.Status));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]   // in the person's favour, so it is the preparer's choice
    public async Task Every_other_pair_of_answers_is_allowed_and_not_asked_again(bool keepRefund, bool keepRecovery)
    {
        var (c, _) = await RecordedAgainAsync();
        var november = await StartAfterAsync(c, 2026, 11);
        var offers = (await AdjustmentsAsync(c, november)).OrderBy(a => a.Kind).ToList();
        if (keepRefund) offers.Reverse();   // the refund is kept first, the recovery dismissed first
        foreach (var a in offers) await Decide(c, november, a.Id, a.Kind == "refund" ? keepRefund : keepRecovery);
        await LockAsync(c, november);

        Assert.Empty(await AdjustmentsAsync(c, await StartAfterAsync(c, 2026, 12)));
    }

    [Fact]
    public async Task A_refund_and_a_recovery_for_different_people_are_answered_on_their_own()
    {
        var c = await CompanyAsync();
        var bob = await c.Kit.PersonAsync("BOB", 3000m);
        var alices = await UnpaidLeaveAsync(c, Oct(7));
        await LockAsync(c, await Start(c, 2026, 10));
        await CancelLeaveAsync(c, alices.Id);
        await UnpaidLeaveAsync(c, Oct(7), who: bob);
        var november = await Start(c, 2026, 11);
        var offers = await AdjustmentsAsync(c, november);

        await Decide(c, november, offers.Single(a => a.Kind == "refund").Id, keep: false);
        await Decide(c, november, offers.Single(a => a.Kind == "recovery").Id, keep: true);

        Assert.Equal(["dismissed", "kept"], (await AdjustmentsAsync(c, november)).Select(a => a.Status).Order());
    }

    /// <summary>October's unpaid days are cancelled and that refund dismissed in November; then the same days are recorded again.</summary>
    private static async Task<Ctx> RecordedAgainAfterDismissalAsync(int from = 7, int to = 8)
    {
        var c = await CompanyAsync();
        var first = await UnpaidRangeAsync(c, Oct(from), Oct(to));
        await LockAsync(c, await Start(c, 2026, 10));
        await CancelLeaveAsync(c, first.Id);
        await AnswerAndLockAsync(c, 2026, 11, keep: false);
        await UnpaidRangeAsync(c, Oct(from), Oct(to));
        return c;
    }

    /// <summary>WHY: the days are still paid for from October, so a recovery on its own would take them a second time.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refund_dismissed_in_an_earlier_run_is_offered_again_with_a_new_recovery(bool keep)
    {
        var c = await RecordedAgainAfterDismissalAsync();

        var december = await StartAfterAsync(c, 2026, 12);
        var offers = (await AdjustmentsAsync(c, december)).OrderBy(a => a.Kind).ToList();
        Assert.Equal([("recovery", 230.77m), ("refund", 230.77m)], offers.Select(a => (a.Kind, a.Amount)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, december, offers[1].Id, keep: false));
        c.Kit.Db.ChangeTracker.Clear();

        if (keep) offers.Reverse();   // the refund is kept first, the recovery dismissed first
        foreach (var a in offers) await Decide(c, december, a.Id, keep);
        await LockAsync(c, december);
        Assert.Empty(await AdjustmentsAsync(c, await StartAfterAsync(c, 2027, 1)));
    }

    /// <summary>
    /// WHY: 13 days are half the basic, so a recovery kept first would fill the month. A recalculation then sees nothing left to give
    /// back, and October would have cost 3000 for 1500 of leave.
    /// </summary>
    [Fact]
    public async Task The_refund_has_to_be_kept_before_the_recovery_and_the_month_then_costs_what_it_should()
    {
        var c = await RecordedAgainAfterDismissalAsync(from: 1, to: 19);
        var december = await StartAfterAsync(c, 2026, 12);
        var netBefore = (await LineAsync(c, december)).Net;
        var offers = await AdjustmentsAsync(c, december);
        var recovery = offers.Single(a => a.Kind == "recovery");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, december, recovery.Id, keep: true));
        c.Kit.Db.ChangeTracker.Clear();
        await Decide(c, december, offers.Single(a => a.Kind == "refund").Id, keep: true);
        await Recalculate(c, december);
        await Decide(c, december, (await AdjustmentsAsync(c, december)).Single(a => a.Kind == "recovery").Id, keep: true);
        await Recalculate(c, december);

        Assert.Equal([("recovery", "kept", 1500m), ("refund", "kept", 1500m)],
            (await AdjustmentsAsync(c, december)).Select(a => (a.Kind, a.Status, a.Amount)).Order());
        Assert.Equal(netBefore, (await LineAsync(c, december)).Net);
        await LockAsync(c, december);
        Assert.Empty(await AdjustmentsAsync(c, await StartAfterAsync(c, 2027, 1)));
    }

    /// <summary>WHY: the refund was dismissed in this very draft before the days were recorded again; its new offer must still allow an answer.</summary>
    [Fact]
    public async Task Leave_recorded_again_while_the_draft_is_open_can_still_be_answered()
    {
        var c = await CompanyAsync();
        var first = await UnpaidRangeAsync(c, Oct(7), Oct(8));
        await LockAsync(c, await Start(c, 2026, 10));
        await CancelLeaveAsync(c, first.Id);
        var november = await StartAfterAsync(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: false);
        await UnpaidRangeAsync(c, Oct(7), Oct(9));
        await Recalculate(c, november);

        foreach (var a in (await AdjustmentsAsync(c, november)).Where(a => a.Status == "proposed").OrderByDescending(a => a.Kind))
            await Decide(c, november, a.Id, keep: true);

        Assert.Equal([("recovery", "kept", 346.15m), ("refund", "kept", 230.77m)],
            (await AdjustmentsAsync(c, november)).Select(a => (a.Kind, a.Status, a.Amount)).Order());
    }

    /// <summary>WHY: a leave that first shrank and then grew has an old dismissed refund and a new recovery; the recovery covers it and stands alone.</summary>
    [Fact]
    public async Task A_dismissed_refund_on_the_same_leave_does_not_block_the_recovery_that_replaces_it()
    {
        var (c, leave) = await LockedWithLeaveUpToAsync(6);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 5);
        var november = await StartAfterAsync(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 7);
        await Recalculate(c, november);

        await Decide(c, november, (await AdjustmentsAsync(c, november)).Single(a => a.Status == "proposed").Id, keep: true);

        Assert.Equal(("recovery", "kept"), Assert.Single((await AdjustmentsAsync(c, november)).Select(a => (a.Kind, a.Status))));
    }

    /// <summary>WHY: two cancelled leaves recorded again as one: every refund has to be given before the recovery can stand.</summary>
    [Fact]
    public async Task One_dismissed_refund_among_several_still_blocks_the_recovery()
    {
        var c = await CompanyAsync();
        var a = await UnpaidRangeAsync(c, Oct(7), Oct(8));
        var b = await UnpaidLeaveAsync(c, Oct(9));
        await LockAsync(c, await Start(c, 2026, 10));
        await CancelLeaveAsync(c, a.Id);
        await CancelLeaveAsync(c, b.Id);
        await UnpaidRangeAsync(c, Oct(7), Oct(9));
        var november = await Start(c, 2026, 11);
        var offers = await AdjustmentsAsync(c, november);
        var recovery = offers.Single(o => o.Kind == "recovery");
        var refunds = offers.Where(o => o.Kind == "refund").ToList();
        await Decide(c, november, recovery.Id, keep: false);
        foreach (var r in refunds) await Decide(c, november, r.Id, keep: false);
        await Decide(c, november, refunds[0].Id, keep: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, november, recovery.Id, keep: true));
    }

    // ── deciding ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Keeping_a_recovery_takes_it_from_that_persons_pay_as_a_deduction_line()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        var netBefore = (await LineAsync(c, november)).Net;
        var a = Assert.Single(await AdjustmentsAsync(c, november));

        await Decide(c, november, a.Id, keep: true);

        var line = await LineAsync(c, november);
        var item = Assert.Single(line.Items, i => i.Description.StartsWith("Adjustment"));
        Assert.Equal(Day, item.Amount);
        Assert.Equal("Adjustment (recovery of 1 day, October 2026)", item.Description);
        Assert.Equal(netBefore - Day, line.Net);
        Assert.Equal("kept", Assert.Single(await AdjustmentsAsync(c, november)).Status);
    }

    [Fact]
    public async Task Keeping_a_refund_adds_it_to_that_persons_pay_as_an_earning_line()
    {
        var (c, _, leave) = await LockedOctoberAsync(leaveBeforeLock: true);
        (await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave!.Id)).Cancel();
        await c.Kit.Db.SaveChangesAsync();
        var november = await Start(c, 2026, 11);
        var grossBefore = (await LineAsync(c, november)).Gross;
        var a = Assert.Single(await AdjustmentsAsync(c, november));

        await Decide(c, november, a.Id, keep: true);

        var line = await LineAsync(c, november);
        var item = Assert.Single(line.Items, i => i.Description.StartsWith("Adjustment"));
        Assert.Equal(Day, item.Amount);
        Assert.Equal("Adjustment (refund of 1 day, October 2026)", item.Description);
        Assert.Equal(grossBefore + Day, line.Gross);
    }

    [Fact]
    public async Task A_dismissed_adjustment_changes_no_pay_and_is_not_offered_again()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        var netBefore = (await LineAsync(c, november)).Net;
        var a = Assert.Single(await AdjustmentsAsync(c, november));

        await Decide(c, november, a.Id, keep: false);
        await Recalculate(c, november);

        var after = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal("dismissed", after.Status);
        Assert.Equal(netBefore, (await LineAsync(c, november)).Net);
    }

    [Fact]
    public async Task A_kept_adjustment_that_was_paid_is_not_offered_again_in_a_later_run()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: true);
        await LockAsync(c, november);

        var december = await Start(c, 2026, 12);

        Assert.Empty(await AdjustmentsAsync(c, december));
    }

    [Fact]
    public async Task A_decision_can_be_changed_while_the_run_is_a_draft()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        var netBefore = (await LineAsync(c, november)).Net;
        var id = Assert.Single(await AdjustmentsAsync(c, november)).Id;

        await Decide(c, november, id, keep: true);
        await Decide(c, november, id, keep: false);

        Assert.Equal(netBefore, (await LineAsync(c, november)).Net);
        Assert.DoesNotContain((await LineAsync(c, november)).Items, i => i.Description.StartsWith("Adjustment"));
    }

    [Fact]
    public async Task A_run_cannot_be_submitted_while_an_adjustment_waits_for_a_decision()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SubmitPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new SubmitPayrollRunCommand(november, c.Version(november), c.P), CancellationToken.None));

        Assert.Contains("adjustment", ex.Message, StringComparison.OrdinalIgnoreCase);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: false);
        await new SubmitPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new SubmitPayrollRunCommand(november, c.Version(november), c.P), CancellationToken.None);
    }

    // ── recalculation and deletion ───────────────────────────────────────────────

    [Fact]
    public async Task Recalculating_offers_a_late_change_made_after_the_draft_started_and_drops_one_that_no_longer_applies()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        var november = await Start(c, 2026, 11);
        Assert.Empty(await AdjustmentsAsync(c, november));

        var leave = await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        await Recalculate(c, november);
        Assert.Single(await AdjustmentsAsync(c, november));

        (await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave.Id)).Cancel();
        await c.Kit.Db.SaveChangesAsync();
        await Recalculate(c, november);
        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    [Fact]
    public async Task Deleting_the_draft_takes_its_adjustments_with_it_so_the_next_draft_offers_them_again()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: true);

        await new DeletePayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit).Handle(new DeletePayrollRunCommand(november, c.P), CancellationToken.None);
        var again = await Start(c, 2026, 11);

        Assert.Equal("proposed", Assert.Single(await AdjustmentsAsync(c, again)).Status);
    }

    // ── the ledger must only count money that really moved ──────────────────────

    [Fact]
    public async Task A_kept_adjustment_for_someone_then_left_out_goes_away_so_the_difference_is_offered_again_next_run()
    {
        var c = await CompanyAsync();
        await c.Kit.PersonAsync("BOB", 3000m);
        var leave = await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var october = await Start(c, 2026, 10);
        await LockAsync(c, october);
        (await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave.Id)).Cancel();
        await c.Kit.Db.SaveChangesAsync();
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: true);

        await new UpdatePayrollRunLineCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(
            new UpdatePayrollRunLineCommand(november, c.Alice.Id, null, true, "Paid outside the system", c.Version(november), c.P), CancellationToken.None);

        Assert.Empty(await AdjustmentsAsync(c, november));
        await LockAsync(c, november);
        var december = await Start(c, 2026, 12);
        Assert.Equal("refund", Assert.Single(await AdjustmentsAsync(c, december)).Kind);
    }

    [Fact]
    public async Task A_recovery_the_deduction_cap_only_partly_took_offers_the_rest_next_run()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        // 1450 owed is taken first, and half of 3000 is the most that may be deducted, so only 50 is left for the recovery.
        var advance = E.CashAdvance.Create(c.Alice.Id, 1450m, new DateOnly(2026, 9, 2), "Rent", "admin");
        c.Kit.Db.CashAdvances.Add(advance);
        await c.Kit.Db.SaveChangesAsync();
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: true);
        await LockAsync(c, november);

        var december = await Start(c, 2026, 12);

        var rest = Assert.Single(await AdjustmentsAsync(c, december));
        Assert.Equal("recovery", rest.Kind);
        Assert.InRange(rest.Amount, 65.37m, 65.39m);   // 115.38 - the 50.00 that was taken
    }

    [Fact]
    public async Task A_dismissed_refund_does_not_let_the_same_day_be_charged_again_if_the_leave_changes_back()
    {
        var (c, _, leave) = await LockedOctoberAsync(leaveBeforeLock: true);
        var day = new DateTime(2026, 10, 7);
        (await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave!.Id)).Update("annual", day, day, null, null, 8m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: false);
        await LockAsync(c, november);

        // It was unpaid all along: October's deduction was right after all.
        (await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave!.Id)).Update("unpaid", day, day, null, null, 8m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();
        var december = await Start(c, 2026, 12);

        Assert.Empty(await AdjustmentsAsync(c, december));
    }

    [Fact]
    public async Task A_later_change_of_working_week_does_not_invent_corrections_for_months_already_paid()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        var policy = E.CompanyPolicy.Default();
        policy.Update([1, 2, 3, 4, 5, 6], 8m, 3, 30, "capped", 14m, 26m, "admin");
        c.Kit.Db.CompanyPolicies.Add(policy);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 3));   // a Saturday: not a working day when October was paid
        await c.Kit.Db.SaveChangesAsync();

        var november = await Start(c, 2026, 11);

        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    private static readonly int[] MonFri = [1, 2, 3, 4, 5];
    private static readonly int[] MonSat = [1, 2, 3, 4, 5, 6];

    private static async Task SetWeekAsync(Ctx c, int[] days)
    {
        var policy = await c.Kit.Db.CompanyPolicies.SingleOrDefaultAsync();
        if (policy is null) c.Kit.Db.CompanyPolicies.Add(policy = E.CompanyPolicy.Default());
        policy.Update(days, 8m, 3, 30, "capped", 14m, 26m, "admin");
        await c.Kit.Db.SaveChangesAsync();
    }

    /// <summary>Unpaid leave from Monday 5 to Sunday 11 October, counted with the given week.</summary>
    private static async Task<Guid> UnpaidWeekAsync(Ctx c, int[]? recordedWith)
    {
        var leave = E.LeaveRequest.Create(c.Alice.Id, "unpaid", Oct(5), Oct(11), null, null, 40m, null);
        if (recordedWith != null) leave.RecordCountingBasis(WorkSchedule.FromIsoDays(recordedWith, 8m), []);
        leave.Update("unpaid", Oct(5), Oct(11), null, null, leave.Hours, null, "approved");
        c.Kit.Db.LeaveRequests.Add(leave);
        await c.Kit.Db.SaveChangesAsync();
        return leave.Id;
    }

    /// <summary>An edit of the dates after the month was paid: the whole leave is counted again, by today's week.</summary>
    private static async Task RecountAsync(Ctx c, Guid leaveId, DateTime from, DateTime to, int[] week)
    {
        var leave = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leaveId);
        leave.Update(leave.LeaveType, from, to, null, null, leave.Hours, null, "approved");
        leave.RecordCountingBasis(WorkSchedule.FromIsoDays(week, 8m), []);
        await c.Kit.Db.SaveChangesAsync();
    }

    /// <summary>WHY: Saturday was a working day in the paid month and was rightly deducted; recounting the leave by a shorter week later does not give it back.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // from before leave kept its week
    public async Task Leave_recounted_after_the_week_got_shorter_does_not_give_back_a_day_that_was_worked_then(bool keptItsWeek)
    {
        var c = await CompanyAsync();
        await SetWeekAsync(c, MonSat);
        var leave = await UnpaidWeekAsync(c, keptItsWeek ? MonSat : null);
        await LockAsync(c, await Start(c, 2026, 10));
        await SetWeekAsync(c, MonFri);
        await RecountAsync(c, leave, Oct(5), Oct(11), MonFri);

        var november = await Start(c, 2026, 11);

        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    /// <summary>WHY: a Saturday the run deducted says nothing about another Saturday, which nobody worked in the paid month.</summary>
    [Fact]
    public async Task Leave_made_longer_after_the_lock_is_not_charged_for_another_day_nobody_worked_then()
    {
        var c = await CompanyAsync();
        var leave = await UnpaidWeekAsync(c, MonSat);
        await LockAsync(c, await Start(c, 2026, 10));   // the company works Monday to Friday; the leave costs its six days
        await SetWeekAsync(c, MonSat);
        await RecountAsync(c, leave, Oct(5), Oct(18), MonSat);

        var november = await Start(c, 2026, 11);

        Assert.Equal(5m, Assert.Single(await AdjustmentsAsync(c, november)).Days);
    }

    /// <summary>WHY: leave counted straight through costs working days only once it is a no-show, so the weekend it was charged for is given back.</summary>
    [Fact]
    public async Task Calendar_day_leave_marked_no_show_after_the_lock_gives_back_the_weekend()
    {
        var c = await CompanyAsync();
        await SetWeekAsync(c, [1, 2, 3, 4, 5]);
        var types = E.LeaveTypeDefinition.Create(new LeaveTypeSpec("long", "Long absence", "info", 90, true, LeavePools.None, null, null, false, null,
            false, DeductsPay: true, false, CountsCalendarDays: true, false));
        c.Kit.Db.LeaveTypes.AddRange([.. LeaveTypeDefaults.All(), types]);
        await c.Kit.Db.SaveChangesAsync();
        var id = await UnpaidWeekAsync(c, [1, 2, 3, 4, 5, 6, 7]);
        var leave = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == id);
        leave.Update("long", Oct(5), Oct(11), null, null, 56m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();
        await LockAsync(c, await Start(c, 2026, 10));
        leave = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == id);
        leave.Update("no-show", Oct(5), Oct(11), null, null, 56m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();

        var november = await Start(c, 2026, 11);

        var a = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal(("refund", 2m), (a.Kind, a.Days));
    }

    /// <summary>WHY: the run deducts what the leave record says, and comparing the paid month later must read it the same way, or it would invent a correction.</summary>
    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 5)]
    public async Task A_week_change_between_the_leave_and_the_run_changes_neither_the_pay_nor_later_offers(bool weekGotShorter, int days)
    {
        var c = await CompanyAsync();
        await UnpaidWeekAsync(c, weekGotShorter ? MonSat : MonFri);
        await SetWeekAsync(c, weekGotShorter ? MonFri : MonSat);
        var october = await Start(c, 2026, 10);
        await LockAsync(c, october);

        var deducted = await c.Kit.Db.PayrollRuns.AsNoTracking().Where(r => r.Id == october)
            .SelectMany(r => r.Lines).SelectMany(l => l.UnpaidDays).SumAsync(d => d.Days);
        var november = await Start(c, 2026, 11);

        Assert.Equal(days, deducted);
        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    /// <summary>WHY: leave typed in late is counted by the new week, but Saturday was not a working day in the month that was paid.</summary>
    [Fact]
    public async Task Leave_recorded_late_with_a_longer_week_is_offered_without_the_day_nobody_worked_then()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await SetWeekAsync(c, MonSat);
        await UnpaidWeekAsync(c, MonSat);

        var november = await Start(c, 2026, 11);

        Assert.Equal(5m, Assert.Single(await AdjustmentsAsync(c, november)).Days);
    }

    [Fact]
    public async Task The_run_does_not_offer_to_submit_while_an_adjustment_waits_for_a_decision()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        Assert.DoesNotContain("submit", (await DetailAsync(c, november)).AllowedActions);

        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: false);

        Assert.Contains("submit", (await DetailAsync(c, november)).AllowedActions);
    }

    // ── a month that reached the cap (D2) ────────────────────────────────────────
    // Mon-Sat: October 2026 has 27 working days, one more than the divisor of 26. Unpaid leave all month costs
    // 3115.38, but a month never deducts more than the basic of 3000, so a change to it is worth what the month
    // would now deduct differently, not days times a day rate.

    private static DateTime Oct(int day) => new(2026, 10, day);

    private static async Task<(Ctx C, E.LeaveRequest Leave)> LockedMonSatOctoberAsync(int unpaidUpTo)
    {
        var c = await CompanyAsync();
        var policy = E.CompanyPolicy.Default();
        policy.Update([1, 2, 3, 4, 5, 6], 8m, 3, 30, "capped", 14m, 26m, "admin");
        c.Kit.Db.CompanyPolicies.Add(policy);
        var leave = await UnpaidRangeAsync(c, Oct(1), Oct(unpaidUpTo));
        await LockAsync(c, await Start(c, 2026, 10));
        return (c, leave);
    }

    private static async Task<E.LeaveRequest> UnpaidRangeAsync(Ctx c, DateTime from, DateTime to)
    {
        var leave = E.LeaveRequest.Create(c.Alice.Id, "unpaid", from, to, null, null, 8m, null);
        leave.Update("unpaid", from, to, null, null, 8m, null, "approved");
        c.Kit.Db.LeaveRequests.Add(leave);
        await c.Kit.Db.SaveChangesAsync();
        return leave;
    }

    private static async Task ChangeLeaveAsync(Ctx c, Guid leaveId, int unpaidUpTo)
    {
        var leave = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leaveId);
        leave.Update("unpaid", Oct(1), Oct(unpaidUpTo), null, null, 8m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();
    }

    private static async Task CancelLeaveAsync(Ctx c, Guid leaveId)
    {
        (await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leaveId)).Cancel();
        await c.Kit.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_day_taken_back_from_a_capped_month_refunds_nothing_while_the_month_still_costs_the_basic()
    {
        var (c, leave) = await LockedMonSatOctoberAsync(unpaidUpTo: 31);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 30);   // 26 days still cost the whole 3000

        var november = await Start(c, 2026, 11);

        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    [Fact]
    public async Task A_capped_month_refunds_only_what_it_would_no_longer_deduct()
    {
        var (c, leave) = await LockedMonSatOctoberAsync(unpaidUpTo: 31);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 29);   // 25 days cost 2884.62

        var november = await Start(c, 2026, 11);

        var a = Assert.Single(await AdjustmentsAsync(c, november));
        Assert.Equal(("refund", 2m, Day), (a.Kind, a.Days, a.Amount));
    }

    [Fact]
    public async Task The_rest_of_a_capped_month_comes_back_in_full_after_a_first_refund()
    {
        var (c, leave) = await LockedMonSatOctoberAsync(unpaidUpTo: 31);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 29);
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: true);
        await LockAsync(c, november);
        await CancelLeaveAsync(c, leave.Id);

        var december = await Start(c, 2026, 12);

        var a = Assert.Single(await AdjustmentsAsync(c, december));
        Assert.Equal(("refund", 3000m - Day), (a.Kind, a.Amount));
    }

    [Theory]
    [InlineData(29, 115.38)]   // 2884.62 was deducted: only 115.38 is left below the basic
    [InlineData(30, 0)]        // the whole basic was already deducted
    public async Task Days_added_to_a_month_are_recovered_only_up_to_the_basic(int paidUpTo, double expected)
    {
        var (c, leave) = await LockedMonSatOctoberAsync(paidUpTo);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 31);

        var november = await Start(c, 2026, 11);

        var amounts = (await AdjustmentsAsync(c, november)).Select(a => (a.Kind, a.Amount));
        Assert.Equal(expected == 0 ? [] : [("recovery", (decimal)expected)], amounts);
    }

    [Fact]
    public async Task A_recovery_held_at_the_basic_is_not_refunded_for_more_than_was_taken()
    {
        var (c, leave) = await LockedMonSatOctoberAsync(unpaidUpTo: 29);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 31);
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: true);
        await LockAsync(c, november);
        await CancelLeaveAsync(c, leave.Id);

        var december = await Start(c, 2026, 12);

        var a = Assert.Single(await AdjustmentsAsync(c, december));
        Assert.Equal(("refund", 3000m), (a.Kind, a.Amount));
    }

    [Fact]
    public async Task Days_moved_from_one_leave_to_another_are_offered_in_full_both_ways()
    {
        var c = await CompanyAsync();
        var first = await UnpaidRangeAsync(c, Oct(7), Oct(8));
        await LockAsync(c, await Start(c, 2026, 10));
        await CancelLeaveAsync(c, first.Id);
        await UnpaidRangeAsync(c, Oct(12), Oct(14));

        var november = await Start(c, 2026, 11);

        var amounts = (await AdjustmentsAsync(c, november)).Select(a => (a.Kind, a.Amount)).OrderBy(a => a.Amount);
        Assert.Equal([("refund", 230.77m), ("recovery", 346.15m)], amounts);
    }

    // Sequences across several runs: once a recovery is held at the basic, later changes must still be worth money
    // that really moved, not days that were never paid for.

    private static async Task<Guid> AdvanceAsync(Ctx c, decimal amount)
    {
        var advance = E.CashAdvance.Create(c.Alice.Id, amount, new DateOnly(2026, 9, 2), "Rent", "admin");
        c.Kit.Db.CashAdvances.Add(advance);
        await c.Kit.Db.SaveChangesAsync();
        return advance.Id;
    }

    /// <summary>Starts the run for a month, keeps its single adjustment and locks it.</summary>
    private static async Task<PayrollAdjustmentDto> KeepAndLockAsync(Ctx c, int year, int month)
    {
        var run = await Start(c, year, month);
        var a = Assert.Single(await AdjustmentsAsync(c, run));
        await Decide(c, run, a.Id, keep: true);
        await LockAsync(c, run);
        return a;
    }

    private static async Task<PayrollAdjustmentDto> OfferedAsync(Ctx c, int year, int month) =>
        Assert.Single(await AdjustmentsAsync(c, await Start(c, year, month)));

    [Fact]
    public async Task A_held_recovery_only_partly_taken_is_refunded_for_what_was_taken()
    {
        var (c, leave) = await LockedMonSatOctoberAsync(unpaidUpTo: 29);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 31);
        await AdvanceAsync(c, 1442.31m);   // leaves 57.69 of November's deduction cap for the recovery
        await KeepAndLockAsync(c, 2026, 11);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 29);

        var a = await OfferedAsync(c, 2026, 12);

        Assert.Equal("refund", a.Kind);
        Assert.InRange(a.Amount, 57.68m, 57.70m);
    }

    [Fact]
    public async Task A_held_recovery_is_given_back_in_full_as_the_leave_shrinks_below_the_basic()
    {
        var (c, _) = await LockedMonSatOctoberAsync(unpaidUpTo: 26);
        var later = await UnpaidRangeAsync(c, Oct(27), Oct(31));
        Assert.Equal(461.54m, (await KeepAndLockAsync(c, 2026, 11)).Amount);
        c.Kit.Clock = new FixedClock(new DateTime(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc));

        var entry = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == later.Id);
        entry.Update("unpaid", Oct(27), Oct(27), null, null, 8m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();
        var first = await KeepAndLockAsync(c, 2026, 12);
        await CancelLeaveAsync(c, later.Id);
        var second = await OfferedAsync(c, 2027, 1);

        Assert.Equal(("refund", 346.15m), (first.Kind, first.Amount));
        Assert.Equal("refund", second.Kind);
        Assert.InRange(second.Amount, 115.37m, 115.40m);
    }

    [Fact]
    public async Task A_held_recovery_partly_taken_still_recovers_the_rest_when_the_leave_shrinks()
    {
        var (c, _) = await LockedMonSatOctoberAsync(unpaidUpTo: 26);
        var later = await UnpaidRangeAsync(c, Oct(27), Oct(31));
        await AdvanceAsync(c, 1300m);   // 200.00 of the 461.54 can be taken
        await KeepAndLockAsync(c, 2026, 11);
        var entry = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == later.Id);
        entry.Update("unpaid", Oct(27), Oct(28), null, null, 8m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();

        var a = await OfferedAsync(c, 2026, 12);   // 2769.23 is due and 2738.46 was taken

        Assert.Equal("recovery", a.Kind);
        Assert.InRange(a.Amount, 30.76m, 30.78m);
    }

    /// <summary>Mon-Sat October locked with two leaves; by default they cover all 27 days, so only the basic was taken.</summary>
    private static async Task<(Ctx C, E.LeaveRequest Most, E.LeaveRequest Last)> LockedOctoberInTwoLeavesAsync(
        int firstUpTo = 30, int secondFrom = 31, int secondUpTo = 31)
    {
        var c = await CompanyAsync();
        var policy = E.CompanyPolicy.Default();
        policy.Update([1, 2, 3, 4, 5, 6], 8m, 3, 30, "capped", 14m, 26m, "admin");
        c.Kit.Db.CompanyPolicies.Add(policy);
        var most = await UnpaidRangeAsync(c, Oct(1), Oct(firstUpTo));
        var last = await UnpaidRangeAsync(c, Oct(secondFrom), Oct(secondUpTo));
        await LockAsync(c, await Start(c, 2026, 10));
        return (c, most, last);
    }

    [Fact]
    public async Task A_day_recorded_again_under_another_leave_in_a_capped_month_offers_nothing()
    {
        var (c, _, last) = await LockedOctoberInTwoLeavesAsync();
        await CancelLeaveAsync(c, last.Id);
        await UnpaidRangeAsync(c, Oct(31), Oct(31));   // the month still costs the whole basic

        var november = await Start(c, 2026, 11);

        // A refund and a recovery offered side by side could be answered one way only, taking more than the basic.
        Assert.Empty(await AdjustmentsAsync(c, november));
    }

    [Fact]
    public async Task A_dismissed_refund_in_a_capped_month_does_not_come_back_under_another_leave()
    {
        var (c, most, last) = await LockedOctoberInTwoLeavesAsync();
        await ChangeLeaveAsync(c, most.Id, unpaidUpTo: 29);
        await CancelLeaveAsync(c, last.Id);
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: false);

        await Recalculate(c, november);

        Assert.Equal("dismissed", Assert.Single(await AdjustmentsAsync(c, november)).Status);
    }

    [Fact]
    public async Task A_held_refund_counts_only_its_money_where_the_month_was_not_full_when_locked()
    {
        var (c, _, two) = await LockedOctoberInTwoLeavesAsync(26, 27, 28);   // 24 days: 2769.23 taken
        await CancelLeaveAsync(c, two.Id);
        var four = await UnpaidRangeAsync(c, Oct(28), Oct(31));
        await KeepAndLockAsync(c, 2026, 11);                           // the recovery is held at the basic
        var cut = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == four.Id);
        cut.Update("unpaid", Oct(28), Oct(30), null, null, 8m, null, "approved");
        await c.Kit.Db.SaveChangesAsync();
        await KeepAndLockAsync(c, 2026, 12);                           // the refund of the two days is held
        c.Kit.Clock = new FixedClock(new DateTime(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc));

        var january = await Start(c, 2027, 1);

        // 2884.62 has been taken for a month that costs 2884.62, so there is nothing to offer.
        Assert.Empty(await AdjustmentsAsync(c, january));

        var again = await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == four.Id);
        again.Update("unpaid", Oct(28), Oct(29), null, null, 8m, null, "approved");   // the month now costs 2769.23
        await c.Kit.Db.SaveChangesAsync();
        await Recalculate(c, january);

        var a = Assert.Single(await AdjustmentsAsync(c, january));
        Assert.Equal("refund", a.Kind);
        Assert.InRange(a.Amount, 115.37m, 115.40m);
    }

    [Fact]
    public async Task A_day_added_back_to_a_month_that_was_full_when_locked_is_recovered_after_a_held_refund()
    {
        var (c, leave) = await LockedMonSatOctoberAsync(unpaidUpTo: 31);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 29);
        await KeepAndLockAsync(c, 2026, 11);                           // 2884.62 is left taken
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 30);           // the month costs 3000 again

        var a = await OfferedAsync(c, 2026, 12);

        Assert.Equal(("recovery", Day), (a.Kind, a.Amount));
    }

    [Fact]
    public async Task A_day_cancelled_after_a_held_recovery_was_dismissed_is_still_refunded()
    {
        var (c, _, two) = await LockedOctoberInTwoLeavesAsync(27, 28, 29);   // 25 days: 2884.62 taken
        await UnpaidRangeAsync(c, Oct(30), Oct(31));                         // recorded late: held to 115.38
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: false);
        await LockAsync(c, november);
        await CancelLeaveAsync(c, two.Id);

        var a = await OfferedAsync(c, 2026, 12);

        // The month now costs 2884.62 and 115.38 of it was given up by the dismissal, which stands.
        Assert.Equal(("refund", Day), (a.Kind, a.Amount));
    }

    // Several answers on one leave: each offer is measured from what was charged, so the latest answer covers the earlier ones.

    /// <summary>Starts the run for a month once that month is over, so every answer is later than the one before it.</summary>
    private static Task<Guid> StartAfterAsync(Ctx c, int year, int month)
    {
        c.Kit.Clock = new FixedClock(new DateTime(year, month, 1, 9, 0, 0, DateTimeKind.Utc).AddMonths(1));
        return Start(c, year, month);
    }

    private static async Task AnswerAndLockAsync(Ctx c, int year, int month, bool keep)
    {
        var run = await StartAfterAsync(c, year, month);
        await Decide(c, run, Assert.Single(await AdjustmentsAsync(c, run), a => a.Status == "proposed").Id, keep);
        await LockAsync(c, run);
    }

    private static async Task<PayrollAdjustmentDto> OfferedAfterAsync(Ctx c, int year, int month) =>
        Assert.Single(await AdjustmentsAsync(c, await StartAfterAsync(c, year, month)));

    /// <summary>Mon-Fri October locked with unpaid leave from the 1st: up to the 7th is five days, the 6th four, the 5th three, the 2nd two.</summary>
    private static async Task<(Ctx C, E.LeaveRequest Leave)> LockedWithLeaveUpToAsync(int day)
    {
        var c = await CompanyAsync();
        var leave = await UnpaidRangeAsync(c, Oct(1), Oct(day));
        await LockAsync(c, await Start(c, 2026, 10));
        return (c, leave);
    }

    [Fact]
    public async Task Two_dismissed_refunds_on_one_leave_do_not_hide_a_later_one()
    {
        var (c, leave) = await LockedWithLeaveUpToAsync(7);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 6);
        await AnswerAndLockAsync(c, 2026, 11, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 5);
        await AnswerAndLockAsync(c, 2026, 12, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 2);

        var a = await OfferedAfterAsync(c, 2027, 1);

        Assert.Equal("refund", a.Kind);
        Assert.InRange(a.Amount, 346.14m, 346.16m);   // the three days this leave is now short of what was deducted
    }

    [Fact]
    public async Task Two_dismissed_recoveries_on_one_leave_do_not_hide_a_later_one()
    {
        var (c, leave) = await LockedWithLeaveUpToAsync(2);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 5);
        await AnswerAndLockAsync(c, 2026, 11, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 6);
        await AnswerAndLockAsync(c, 2026, 12, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 7);

        var a = await OfferedAfterAsync(c, 2027, 1);

        Assert.Equal("recovery", a.Kind);
        Assert.InRange(a.Amount, 346.14m, 346.16m);
    }

    [Fact]
    public async Task A_dismissal_followed_by_a_kept_correction_no_longer_counts()
    {
        var (c, leave) = await LockedWithLeaveUpToAsync(7);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 6);
        await AnswerAndLockAsync(c, 2026, 11, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 5);
        await AnswerAndLockAsync(c, 2026, 12, keep: true);     // two days paid back: three are charged
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 2);

        var a = await OfferedAfterAsync(c, 2027, 1);

        Assert.Equal(("refund", Day), (a.Kind, a.Amount));
    }

    [Fact]
    public async Task Two_dismissals_in_the_same_draft_do_not_hide_a_later_refund()
    {
        var (c, leave) = await LockedWithLeaveUpToAsync(7);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 6);
        var run = await StartAfterAsync(c, 2026, 11);
        await Decide(c, run, Assert.Single(await AdjustmentsAsync(c, run)).Id, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 5);
        await Recalculate(c, run);
        c.Kit.Clock = new FixedClock(new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc));
        await Decide(c, run, Assert.Single(await AdjustmentsAsync(c, run), a => a.Status == "proposed").Id, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 2);

        await Recalculate(c, run);

        var a = Assert.Single(await AdjustmentsAsync(c, run), a => a.Status == "proposed");
        Assert.InRange(a.Amount, 346.14m, 346.16m);
    }

    [Fact]
    public async Task Only_the_latest_dismissal_stands_against_another_leave_of_a_capped_month()
    {
        var (c, most, last) = await LockedOctoberInTwoLeavesAsync();   // 27 days: the basic of 3000 was taken
        await ChangeLeaveAsync(c, most.Id, unpaidUpTo: 28);
        await AnswerAndLockAsync(c, 2026, 11, keep: false);           // 115.38 offered and given up
        await ChangeLeaveAsync(c, most.Id, unpaidUpTo: 27);
        await AnswerAndLockAsync(c, 2026, 12, keep: false);           // 230.77 offered, which includes it
        await CancelLeaveAsync(c, last.Id);

        var a = await OfferedAfterAsync(c, 2027, 1);

        // The month now costs 2653.85 and 230.77 of the difference was given up: 115.38 has not been answered.
        Assert.Equal("refund", a.Kind);
        Assert.InRange(a.Amount, 115.37m, 115.40m);
    }

    [Fact]
    public async Task Answering_a_newer_offer_removes_the_dismissal_it_covers_so_that_cannot_be_switched_back_on()
    {
        var (c, leave) = await LockedWithLeaveUpToAsync(7);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 6);
        var run = await StartAfterAsync(c, 2026, 11);
        var first = Assert.Single(await AdjustmentsAsync(c, run));
        await Decide(c, run, first.Id, keep: false);
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 5);
        await Recalculate(c, run);

        // The two-day offer covers the dismissed day. Left on the page, that day could be switched again after the newer
        // offer was answered, pass for the latest answer and hide a later refund.
        var newer = Assert.Single(await AdjustmentsAsync(c, run), a => a.Status == "proposed");
        // Keeping both would pay the first day back twice.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, run, first.Id, keep: true));
        c.Kit.Db.ChangeTracker.Clear();
        await Decide(c, run, newer.Id, keep: true);

        var left = Assert.Single(await AdjustmentsAsync(c, run));
        Assert.Equal((newer.Id, "kept"), (left.Id, left.Status));
    }

    [Fact]
    public async Task An_open_offer_survives_a_second_recalculation_when_an_earlier_run_dismissed_the_same_days()
    {
        var (c, leave) = await LockedWithLeaveUpToAsync(5);            // three days
        await ChangeLeaveAsync(c, leave.Id, unpaidUpTo: 1);
        await AnswerAndLockAsync(c, 2026, 11, keep: false);           // two days back, dismissed
        await MoveAsync(Oct(3));                                      // a Saturday: no unpaid day left
        var december = await StartAfterAsync(c, 2026, 12);
        await Decide(c, december, Assert.Single(await AdjustmentsAsync(c, december)).Id, keep: false);   // all three, dismissed
        await MoveAsync(Oct(1));                                      // one day again: two days are offered once more
        await Recalculate(c, december);
        var offer = Assert.Single(await AdjustmentsAsync(c, december), a => a.Status == "proposed");

        await Recalculate(c, december);   // for example because someone else's pay changed

        Assert.Equal(offer.Id, Assert.Single(await AdjustmentsAsync(c, december), a => a.Status == "proposed").Id);

        async Task MoveAsync(DateTime day)
        {
            (await c.Kit.Db.LeaveRequests.SingleAsync(l => l.Id == leave.Id)).Update("unpaid", day, day, null, null, 8m, null, "approved");
            await c.Kit.Db.SaveChangesAsync();
        }
    }

    // ── who and when ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Only_someone_who_prepares_payroll_can_decide_an_adjustment()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        var id = Assert.Single(await AdjustmentsAsync(c, november)).Id;

        await Assert.ThrowsAsync<ForbiddenException>(() => Decide(c, november, id, keep: true, by: c.H));
        Assert.Equal("proposed", Assert.Single(await AdjustmentsAsync(c, november)).Status);
    }

    [Fact]
    public async Task A_stale_version_or_an_unknown_adjustment_is_refused()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        var id = Assert.Single(await AdjustmentsAsync(c, november)).Id;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, november, id, keep: true, version: c.Version(november) - 1));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Decide(c, november, Guid.NewGuid(), keep: true));
    }

    [Fact]
    public async Task An_adjustment_cannot_be_decided_once_the_run_is_submitted()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        var id = Assert.Single(await AdjustmentsAsync(c, november)).Id;
        await Decide(c, november, id, keep: false);
        await new SubmitPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new SubmitPayrollRunCommand(november, c.Version(november), c.P), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(c, november, id, keep: true));
    }

    [Fact]
    public async Task The_audit_row_says_an_adjustment_was_decided_but_never_the_amount()
    {
        var (c, _, _) = await LockedOctoberAsync(leaveBeforeLock: false);
        await UnpaidLeaveAsync(c, new DateTime(2026, 10, 7));
        var november = await Start(c, 2026, 11);
        await Decide(c, november, Assert.Single(await AdjustmentsAsync(c, november)).Id, keep: true);

        var entry = Assert.Single(c.Kit.Audit.Entries, e => e.Action == "AdjustmentKept");
        Assert.Equal(c.Prep.Id, entry.By);
        Assert.DoesNotContain("115", entry.Changes ?? "");
    }
}
