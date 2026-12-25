using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Holidays;
using HRNexus.Application.Tests.Infrastructure;
using HRNexus.Domain.Policy;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Application.Tests;

/// <summary>
/// Phase 7s-f: a calendar saved after leave was recorded changes nothing by itself. The leave is listed as out of step, and
/// only an explicit action, by someone else, moves its hours. 2026-12-21 is a Monday; 2026-12-25 (Friday) is the holiday.
/// </summary>
public class LeaveHolidayDifferencesTests
{
    private sealed class Outbox : INotificationHub, IPushNotificationService, IAuditService
    {
        public List<string> Live { get; } = [];
        public List<string> Audit { get; } = [];
        public bool Offline { get; init; }

        public Task SendToUserAsync(Guid id, NotificationPayload p, CancellationToken ct = default)
        {
            if (Offline) throw new HttpRequestException("offline");
            Live.Add(p.Message);
            return Task.CompletedTask;
        }
        public Task SendAsync(Guid id, string t, string b, string? u = null, CancellationToken ct = default) =>
            Offline ? throw new HttpRequestException("offline") : Task.CompletedTask;
        public Task SendToManyAsync(IEnumerable<Guid> ids, string t, string b, string? u = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task LogAsync(string et, string ei, string a, Guid? pid, string pn, string? c = null, CancellationToken ct = default)
        {
            Audit.Add($"{et} {a}: {c}");
            return Task.CompletedTask;
        }
    }

    private static readonly DateOnly Christmas = new(2026, 12, 25);
    private static readonly WorkSchedule MonToFri = new(0b0011111, 8m);

    private static TestDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static DateTime Dec(int day) => new(2026, 12, day, 0, 0, 0, DateTimeKind.Utc);

    private static async Task<E.Staff> AddStaffAsync(TestDbContext db, string staffId = "S1", decimal annual = 200m)
    {
        var roleId = await RoleSeed.EnsureRoleAsync(db, "BARTENDER");
        var staff = E.Staff.Create(staffId, "Holiday", staffId, $"{staffId}@t.com", "hash", new List<Guid> { roleId });
        db.Staff.Add(staff);
        db.LeaveEntitlements.Add(E.LeaveEntitlement.Create(staff.Id, 2026, annual, 0m));
        await db.SaveChangesAsync();
        return staff;
    }

    private static async Task<E.LeaveRequest> AddLeaveAsync(TestDbContext db, Guid staffId, int from, int to, decimal? hours,
        string type = "annual", string status = "approved", DateOnly[]? skipped = null, WorkSchedule? basis = null,
        string? startTime = null, string? endTime = null, bool keepsBasis = true)
    {
        var leave = E.LeaveRequest.Create(staffId, type, Dec(from), Dec(to), startTime, endTime, hours, null);
        if (keepsBasis) leave.RecordCountingBasis(basis ?? MonToFri, skipped ?? []);
        if (status != "pending") leave.Update(type, Dec(from), Dec(to), startTime, endTime, hours, null, status);
        db.LeaveRequests.Add(leave);
        await db.SaveChangesAsync();
        return leave;
    }

    private static async Task SaveCalendarAsync(TestDbContext db, params DateOnly[] days)
    {
        var calendar = await db.HolidayCalendars.Include(c => c.Holidays).FirstOrDefaultAsync(c => c.Year == 2026);
        if (calendar is null) db.HolidayCalendars.Add(calendar = E.HolidayCalendar.Create(2026));
        calendar.Replace(days.Select(d => (d, $"Holiday {d.Day}")), "test");
        await db.SaveChangesAsync();
    }

    private static Task<HolidayDifferencesDto> ListAsync(TestDbContext db) =>
        new GetHolidayDifferencesQueryHandler(db).Handle(new GetHolidayDifferencesQuery(), CancellationToken.None);

    private static Task<int> ApplyAsync(TestDbContext db, Outbox outbox, Guid? actor, params (Guid Id, decimal Hours)[] items) =>
        new ApplyHolidaysToLeaveCommandHandler(db, outbox, outbox, outbox).Handle(
            new ApplyHolidaysToLeaveCommand(items.Select(i => new HolidayHours(i.Id, i.Hours)).ToList(), actor), CancellationToken.None);

    private static async Task<E.LeaveRequest> ReadAsync(TestDbContext db, Guid id)
    {
        db.ChangeTracker.Clear();
        return await db.LeaveRequests.SingleAsync(l => l.Id == id);
    }

    // ── The list ──────────────────────────────────────────────────────────────

    /// <summary>WHY: next year's leave is often booked before anyone enters its calendar, and is then charged for the holiday.</summary>
    [Fact]
    public async Task Leave_recorded_before_the_calendar_is_listed_with_what_it_costs_now_and_would_cost()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        var leave = await AddLeaveAsync(db, staff.Id, 21, 25, 40m);
        Assert.Equal(0, (await ListAsync(db)).Total);

        await SaveCalendarAsync(db, Christmas);

        var list = await ListAsync(db);
        Assert.Equal(1, list.Total);
        var item = Assert.Single(list.Items);
        Assert.Equal((leave.Id, "annual", "2026-12-21", "2026-12-25", 40m, 32m), (item.Id, item.LeaveType, item.StartDate, item.EndDate, item.Hours, item.NewHours));
        Assert.Equal([new PublicHolidayDto(Christmas, "Holiday 25")], item.Added);
        Assert.Empty(item.Removed);
        Assert.False(item.OverBalance);
        Assert.Equal(40m, (await ReadAsync(db, leave.Id)).Hours);   // listing changes nothing
    }

    /// <summary>WHY: each of these is charged correctly already, or is final; offering to change it would be wrong.</summary>
    [Fact]
    public async Task Leave_that_is_in_step_closed_or_counts_calendar_days_is_not_listed()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        await AddLeaveAsync(db, staff.Id, 21, 25, 32m, skipped: [Christmas]);
        await AddLeaveAsync(db, staff.Id, 21, 24, 32m);
        await AddLeaveAsync(db, staff.Id, 21, 25, 40m, status: "rejected");
        await AddLeaveAsync(db, staff.Id, 21, 25, 40m, status: "cancelled");
        await AddLeaveAsync(db, staff.Id, 21, 25, 40m, type: "maternity", basis: new WorkSchedule(0b1111111, 8m));
        await AddLeaveAsync(db, staff.Id, 21, 25, null, keepsBasis: false);
        await SaveCalendarAsync(db, Christmas);

        Assert.Equal(0, (await ListAsync(db)).Total);
    }

    /// <summary>WHY: the leave was counted Monday to Friday, so a Saturday holiday saves it nothing even if Saturdays are worked now.</summary>
    [Fact]
    public async Task The_days_the_leave_was_counted_by_decide_not_todays_working_week()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        await AddLeaveAsync(db, staff.Id, 21, 28, 48m);
        var policy = E.CompanyPolicy.Default();
        policy.Update([1, 2, 3, 4, 5, 6], 10m, 3, 30, "capped", 14m, 26m, "test");
        db.CompanyPolicies.Add(policy);
        await SaveCalendarAsync(db, new DateOnly(2026, 12, 26));
        Assert.Equal(0, (await ListAsync(db)).Total);

        await SaveCalendarAsync(db, Christmas);

        Assert.Equal(40m, Assert.Single((await ListAsync(db)).Items).NewHours);   // one 8h day, not a 10h one
    }

    /// <summary>WHY: a single day has its own clock hours, which is what it costs again once its holiday is taken away.</summary>
    [Theory]
    [InlineData("09:00", "13:00", 4)]
    [InlineData(null, null, 8)]
    public async Task A_single_day_costs_nothing_on_a_holiday_and_its_own_hours_again_when_the_holiday_goes(string? start, string? end, int hours)
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        var leave = await AddLeaveAsync(db, staff.Id, 25, 25, hours, startTime: start, endTime: end);
        await SaveCalendarAsync(db, Christmas);
        Assert.Equal(0m, Assert.Single((await ListAsync(db)).Items).NewHours);
        await ApplyAsync(db, new Outbox(), null, (leave.Id, 0m));

        await SaveCalendarAsync(db);

        var item = Assert.Single((await ListAsync(db)).Items);
        Assert.Equal((0m, (decimal)hours), (item.Hours, item.NewHours));
        Assert.Equal([Christmas], item.Removed);
    }

    /// <summary>WHY: taking a holiday away charges the day again, which the person may no longer have.</summary>
    [Theory]
    [InlineData(39, true)]
    [InlineData(40, false)]
    public async Task A_removed_holiday_that_takes_the_person_over_their_balance_says_so(int entitlement, bool over)
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db, annual: entitlement);
        await AddLeaveAsync(db, staff.Id, 21, 25, 32m, skipped: [Christmas]);
        await SaveCalendarAsync(db);

        var item = Assert.Single((await ListAsync(db)).Items);

        Assert.Equal((40m, over), (item.NewHours, item.OverBalance));
    }

    /// <summary>WHY: each card can be updated on its own, so leave that would get cheaper must not hide that this one goes over.</summary>
    [Fact]
    public async Task Other_leave_that_gets_cheaper_does_not_hide_the_warning()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db, annual: 40m);
        await AddLeaveAsync(db, staff.Id, 14, 14, 8m);
        var raised = await AddLeaveAsync(db, staff.Id, 21, 25, 32m, skipped: [Christmas]);
        await SaveCalendarAsync(db, new DateOnly(2026, 12, 14));

        Assert.Equal([raised.Id], (await ListAsync(db)).Items.Where(i => i.OverBalance).Select(i => i.Id));
    }

    /// <summary>WHY: balances are per year. A holiday that moves over New Year leaves the total alone and charges one year more.</summary>
    [Theory]
    [InlineData(40, true)]
    [InlineData(48, false)]
    public async Task Leave_across_New_Year_is_checked_in_the_year_that_pays_more(int entitlement2027, bool over)
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db, annual: 0m);   // 2026 is over already, and gets cheaper: not this change's doing
        db.LeaveEntitlements.Add(E.LeaveEntitlement.Create(staff.Id, 2027, entitlement2027, 0m));
        var leave = E.LeaveRequest.Create(staff.Id, "annual", Dec(28), new DateTime(2027, 1, 8, 0, 0, 0, DateTimeKind.Utc), null, null, 72m, null);
        leave.RecordCountingBasis(MonToFri, [new DateOnly(2027, 1, 1)]);
        db.LeaveRequests.Add(leave);
        await SaveCalendarAsync(db, new DateOnly(2026, 12, 31));

        var item = Assert.Single((await ListAsync(db)).Items);

        Assert.Equal((72m, 72m, over), (item.Hours, item.NewHours, item.OverBalance));
    }

    // ── Applying it ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Applying_moves_the_hours_once_and_leaves_a_trail_and_a_notice()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        var leave = await AddLeaveAsync(db, staff.Id, 21, 25, 40m);
        await SaveCalendarAsync(db, Christmas);
        var outbox = new Outbox();

        Assert.Equal(1, await ApplyAsync(db, outbox, Guid.NewGuid(), (leave.Id, 32m)));

        var after = await ReadAsync(db, leave.Id);
        Assert.Equal((32m, "approved"), (after.Hours, after.Status));
        Assert.Equal([Christmas], after.SkippedHolidays);
        Assert.Equal(MonToFri, after.CountingBasis);
        Assert.Equal(["LeaveRequest HolidaysApplied: Hours 40 → 32"], outbox.Audit);
        var message = "Your annual leave (Dec 21 – Dec 25) now costs 32h instead of 40h, because the public holidays changed.";
        Assert.Equal([message], outbox.Live);
        var saved = await db.Notifications.SingleAsync();
        Assert.Equal((staff.Id, message, "leave_updated"), (saved.EmployeeId, saved.Message, saved.Type));
        Assert.Equal(0, (await ListAsync(db)).Total);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync(db, outbox, null, (leave.Id, 32m)));
    }

    /// <summary>WHY: payroll prices leave by date, so a holiday that moved inside the leave still counts, but the person has nothing new to read.</summary>
    [Fact]
    public async Task A_holiday_that_moved_within_the_leave_is_applied_without_a_notice()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        var leave = await AddLeaveAsync(db, staff.Id, 21, 25, 32m, skipped: [new DateOnly(2026, 12, 24)]);
        await SaveCalendarAsync(db, Christmas);
        var item = Assert.Single((await ListAsync(db)).Items);
        Assert.Equal((32m, 32m), (item.Hours, item.NewHours));

        await ApplyAsync(db, new Outbox(), null, (leave.Id, 32m));

        Assert.Equal([Christmas], (await ReadAsync(db, leave.Id)).SkippedHolidays);
        Assert.Empty(db.Notifications);
    }

    /// <summary>WHY: the administrator agreed to the figures on the page. If the calendar moved since, they agreed to something else.</summary>
    [Fact]
    public async Task A_figure_that_moved_since_it_was_shown_refuses_the_whole_batch()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        var first = await AddLeaveAsync(db, staff.Id, 21, 22, 16m);
        var second = await AddLeaveAsync(db, staff.Id, 24, 25, 16m);
        await SaveCalendarAsync(db, new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 24), Christmas);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync(db, new Outbox(), null, (first.Id, 8m), (second.Id, 8m)));

        Assert.Equal((16m, 16m), ((await ReadAsync(db, first.Id)).Hours, (await ReadAsync(db, second.Id)).Hours));
    }

    [Fact]
    public async Task Nobody_applies_it_to_their_own_leave()
    {
        await using var db = CreateDb();
        var (me, other) = (await AddStaffAsync(db), await AddStaffAsync(db, "S2"));
        var mine = await AddLeaveAsync(db, me.Id, 21, 25, 40m);
        var theirs = await AddLeaveAsync(db, other.Id, 21, 25, 40m);
        await SaveCalendarAsync(db, Christmas);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync(db, new Outbox(), me.Id, (mine.Id, 32m), (theirs.Id, 32m)));

        Assert.Contains("your own leave", ex.Message);
        Assert.Equal(40m, (await ReadAsync(db, theirs.Id)).Hours);
    }

    /// <summary>WHY: a lock screen must not say which kind of health or family leave someone has.</summary>
    [Fact]
    public async Task A_sensitive_type_is_not_named_in_the_notice()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        var leave = await AddLeaveAsync(db, staff.Id, 21, 25, 40m, type: "hospitalisation");
        await SaveCalendarAsync(db, Christmas);
        var outbox = new Outbox();

        await ApplyAsync(db, outbox, null, (leave.Id, 32m));

        Assert.StartsWith("Your leave (Dec 21", Assert.Single(outbox.Live));
    }

    [Fact]
    public async Task A_failed_live_notice_does_not_undo_the_change()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        var leave = await AddLeaveAsync(db, staff.Id, 21, 25, 40m);
        await SaveCalendarAsync(db, Christmas);

        await ApplyAsync(db, new Outbox { Offline = true }, null, (leave.Id, 32m));

        Assert.Equal(32m, (await ReadAsync(db, leave.Id)).Hours);
        Assert.Equal(1, await db.Notifications.CountAsync());
    }

    [Fact]
    public async Task An_empty_repeated_or_oversized_batch_is_refused()
    {
        await using var db = CreateDb();
        var id = Guid.NewGuid();
        foreach (var items in new[] { [], [(id, 8m), (id, 8m)], Enumerable.Range(0, 101).Select(_ => (Guid.NewGuid(), 8m)).ToArray() })
            await Assert.ThrowsAsync<ArgumentException>(() => ApplyAsync(db, new Outbox(), null, items));
    }

    // ── Carry-over ────────────────────────────────────────────────────────────

    /// <summary>WHY: carry-over is worked out once, from the stored hours, so whoever closes the year must hear that some are out of step.</summary>
    [Fact]
    public async Task Closing_a_year_counts_the_annual_leave_that_is_still_out_of_step()
    {
        await using var db = CreateDb();
        var staff = await AddStaffAsync(db);
        await AddLeaveAsync(db, staff.Id, 21, 25, 40m);
        await AddLeaveAsync(db, staff.Id, 21, 25, 40m, type: "unpaid");
        await SaveCalendarAsync(db, Christmas);
        Task<int> Count(int year) => new CountOutOfStepAnnualLeaveQueryHandler(db).Handle(new CountOutOfStepAnnualLeaveQuery(year), CancellationToken.None);

        Assert.Equal((1, 0), (await Count(2026), await Count(2025)));
    }
}
