using HRNexus.Application.Admin.Commands;
using HRNexus.Application.Admin.Queries;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Application.Tests;

/// <summary>
/// Phase 7s-a (D1): the hours stored on a leave are what it costs. A later change of the company's working
/// week or day length moves neither a balance nor the share each year carries. Dates are fixed: 2026-11-23
/// is a Monday, and 2026-12-28 (Monday) to 2027-01-02 (Saturday) crosses New Year.
/// </summary>
public class LeaveStoredHoursTests
{
    private sealed class NullHub : INotificationHub
    {
        public Task SendToUserAsync(Guid id, NotificationPayload p, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NullPush : IPushNotificationService
    {
        public Task SendAsync(Guid id, string t, string b, string? u = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendToManyAsync(IEnumerable<Guid> ids, string t, string b, string? u = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NullAudit : IAuditService
    {
        public Task LogAsync(string et, string ei, string a, Guid? pid, string pn, string? c = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Clock : IDateTimeProvider
    {
        private static readonly DateTime Now = new(2026, 11, 13, 9, 0, 0, DateTimeKind.Utc);
        public DateTime UtcNow => Now;
        public DateOnly TodayUtc => DateOnly.FromDateTime(Now);
        public TimeZoneInfo VenueTimeZone => TimeZoneInfo.Utc;
        public DateTime LocalNow => Now;
    }

    private static readonly int[] MonToFri = [1, 2, 3, 4, 5];
    private static readonly int[] MonToSat = [1, 2, 3, 4, 5, 6];

    private static TestDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static DateTime D(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);

    private static async Task<E.Staff> AddStaff(TestDbContext db, decimal annual2026 = 200m, decimal annual2027 = 200m)
    {
        var roleId = await RoleSeed.EnsureRoleAsync(db, "BARTENDER");
        var staff = E.Staff.Create("S1", "Stored", "Hours", "s1@t.com", "hash", new List<Guid> { roleId });
        db.Staff.Add(staff);
        db.LeaveEntitlements.Add(E.LeaveEntitlement.Create(staff.Id, 2026, annual2026, 0m));
        db.LeaveEntitlements.Add(E.LeaveEntitlement.Create(staff.Id, 2027, annual2027, 0m));
        await db.SaveChangesAsync();
        return staff;
    }

    private static async Task SetWorkingWeek(TestDbContext db, int[] days, decimal hours = 8m)
    {
        var policy = await db.CompanyPolicies.FirstOrDefaultAsync();
        if (policy is null)
        {
            policy = E.CompanyPolicy.Default();
            db.CompanyPolicies.Add(policy);
        }
        policy.Update(days, hours, 3, 30, "capped", 200m, 26m, "test");
        await db.SaveChangesAsync();
    }

    private static UpsertLeaveCommandHandler Handler(TestDbContext db) =>
        new(db, new NullHub(), new NullPush(), new NullAudit(), new Clock());

    private static Task<Guid> Apply(TestDbContext db, Guid staffId, DateTime start, DateTime end) =>
        Handler(db).Handle(new UpsertLeaveCommand(null, staffId, "annual", start, end, null, null, null, null, "pending"),
            CancellationToken.None);

    private static Task<LeaveBalanceDto> Balance(TestDbContext db, Guid staffId, int year) =>
        new GetLeaveBalanceQueryHandler(db, new Clock()).Handle(new GetLeaveBalanceQuery(staffId, year), CancellationToken.None);

    // ── D1: the balance views ─────────────────────────────────────────────────

    [Fact]
    public async Task Balance_AfterTheWorkingWeekGrows_StillChargesTheStoredHours()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 29));   // Mon-Sun, five working days = 40h

        await SetWorkingWeek(db, MonToSat);

        Assert.Equal(40m, (await Balance(db, staff.Id, 2026)).AnnualUsed);
        var everyone = await new GetAllLeaveBalancesQueryHandler(db, new Clock())
            .Handle(new GetAllLeaveBalancesQuery(2026), CancellationToken.None);
        Assert.Equal(40m, Assert.Single(everyone).AnnualUsed);
        var summary = await new GetLeaveSummaryQueryHandler(db, new Clock())
            .Handle(new GetLeaveSummaryQuery(2026), CancellationToken.None);
        Assert.Equal(40m, Assert.Single(summary).AnnualUsed);
    }

    [Theory]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6 }, 8)]
    [InlineData(new[] { 1, 2, 3, 4, 5 }, 6)]
    public async Task Balance_OfLeaveAcrossNewYear_KeepsEachYearsShareAfterAPolicyChange(int[] days, int hours)
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        await Apply(db, staff.Id, D(2026, 12, 28), D(2027, 1, 2));   // Mon-Fri: 4 days in 2026, 1 in 2027

        await SetWorkingWeek(db, days, hours);

        Assert.Equal(32m, (await Balance(db, staff.Id, 2026)).AnnualUsed);
        Assert.Equal(8m, (await Balance(db, staff.Id, 2027)).AnnualUsed);
    }

    // ── D1: the balance check and carry-over ──────────────────────────────────

    [Fact]
    public async Task Apply_AfterTheWorkingWeekGrows_CountsEarlierLeaveByItsStoredHours()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db, annual2026: 48m);
        await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 29));   // 40h of 48h

        await SetWorkingWeek(db, MonToSat);

        // Recomputed with Saturday the earlier leave would be 48h and this last day would be refused.
        await Apply(db, staff.Id, D(2026, 11, 30), D(2026, 11, 30));
        Assert.Equal(48m, (await Balance(db, staff.Id, 2026)).AnnualUsed);
    }

    [Fact]
    public async Task CarryOver_AfterTheWorkingWeekGrows_CountsLeaveByItsStoredHours()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db, annual2026: 100m);
        await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 29));
        await SetWorkingWeek(db, MonToSat);

        await new CarryOverLeaveEntitlementCommandHandler(db)
            .Handle(new CarryOverLeaveEntitlementCommand(2026, 2027), CancellationToken.None);

        var next = await db.LeaveEntitlements.FirstAsync(e => e.EmployeeId == staff.Id && e.Year == 2027);
        Assert.Equal(60m, next.CarryOverHours);
    }

    // ── the basis the hours were counted with ─────────────────────────────────

    private static Task<E.LeaveRequest> Stored(TestDbContext db, Guid id)
    {
        db.ChangeTracker.Clear();
        return db.LeaveRequests.FirstAsync(l => l.Id == id);
    }

    private static Task<Guid> Edit(TestDbContext db, E.LeaveRequest leave, string status, DateTime? end = null,
        string? type = null, string? notes = null) =>
        Handler(db).Handle(new UpsertLeaveCommand(leave.Id, leave.EmployeeId, type ?? leave.LeaveType, leave.StartDate,
            end ?? leave.EndDate, leave.StartTime, leave.EndTime, null, notes, status), CancellationToken.None);

    [Theory]
    [InlineData("annual", 31)]     // Monday to Friday
    [InlineData("maternity", 127)] // every day of the week
    public async Task Apply_RecordsTheDaysAndDayLengthItCountedWith(string type, int mask)
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);

        var id = await Handler(db).Handle(new UpsertLeaveCommand(null, staff.Id, type, D(2026, 11, 23), D(2026, 11, 24),
            null, null, null, null, "pending"), CancellationToken.None);

        var leave = await Stored(db, id);
        Assert.Equal((mask, 8m), (leave.CountedDaysMask, leave.CountedDayHours));
    }

    [Fact]
    public async Task StatusOnlyEdit_KeepsTheHoursAndTheirBasis()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        var id = await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 29));
        await SetWorkingWeek(db, MonToSat, 6m);

        await Edit(db, await Stored(db, id), "approved", notes: "ok");

        var leave = await Stored(db, id);
        Assert.Equal((40m, 31, 8m), (leave.Hours, leave.CountedDaysMask, leave.CountedDayHours));
    }

    [Fact]
    public async Task EditThatChangesTheDates_CountsAgainAndRecordsTheNewBasis()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        var id = await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 24));
        await SetWorkingWeek(db, MonToSat, 6m);

        await Edit(db, await Stored(db, id), "pending", end: D(2026, 11, 28));

        var leave = await Stored(db, id);
        Assert.Equal((36m, 63, 6m), (leave.Hours, leave.CountedDaysMask, leave.CountedDayHours));
    }

    [Fact]
    public async Task BulkApproveAndBulkNoShow_KeepTheHoursAndTheirBasis()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        var id = await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 29));
        await SetWorkingWeek(db, MonToSat, 6m);

        await new BulkUpdateLeaveStatusCommandHandler(db, new NullHub(), new NullPush(), new NullAudit())
            .Handle(new BulkUpdateLeaveStatusCommand([id], "approved", null), CancellationToken.None);
        await new BulkMarkLeaveNoShowCommandHandler(db, new NullAudit())
            .Handle(new BulkMarkLeaveNoShowCommand([id]), CancellationToken.None);

        var leave = await Stored(db, id);
        Assert.Equal("no-show", leave.LeaveType);
        Assert.Equal((40m, 31, 8m), (leave.Hours, leave.CountedDaysMask, leave.CountedDayHours));
    }

    [Fact]
    public async Task Approving_LeaveAcrossNewYear_ChecksEachYearAgainstItsStoredShare()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db, annual2027: 8m);
        var id = await Apply(db, staff.Id, D(2026, 12, 28), D(2027, 1, 2));   // 8h of it in 2027
        await SetWorkingWeek(db, MonToSat);

        // Split by today's week 2027 would ask for 16h and the approval would be refused.
        await Edit(db, await Stored(db, id), "approved");

        Assert.Equal("approved", (await Stored(db, id)).Status);
    }

    [Fact]
    public async Task ARowRecordedWithoutABasis_IsSplitByTodaysWeek_AndTheSharesStillAddUp()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        db.LeaveRequests.Add(E.LeaveRequest.Create(staff.Id, "annual", D(2026, 12, 28), D(2027, 1, 2),
            null, null, 40m, null));
        await db.SaveChangesAsync();
        await SetWorkingWeek(db, MonToSat, 6m);

        // 2026 takes 4 days of today's 6h; 2027 takes the rest of the stored 40h.
        Assert.Equal(24m, (await Balance(db, staff.Id, 2026)).AnnualUsed);
        Assert.Equal(16m, (await Balance(db, staff.Id, 2027)).AnnualUsed);
    }

    // ── public holidays (7s-c1) ───────────────────────────────────────────────

    private static async Task SetHolidays(TestDbContext db, int year, params DateOnly[] dates)
    {
        db.ChangeTracker.Clear();
        var calendar = await db.HolidayCalendars.Include(c => c.Holidays).FirstOrDefaultAsync(c => c.Year == year);
        if (calendar is null) db.HolidayCalendars.Add(calendar = E.HolidayCalendar.Create(year));
        calendar.Replace(dates.Select(d => (d, "Holiday")), "test");
        await db.SaveChangesAsync();
    }

    private static readonly DateOnly Wednesday = new(2026, 11, 25);

    [Fact]
    public async Task Apply_AcrossAHoliday_ChargesOneDayLess_AndSaysWhichDay()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        await SetHolidays(db, 2026, Wednesday);

        var id = await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 27));

        var leave = await Stored(db, id);
        Assert.Equal(32m, leave.Hours);
        Assert.Equal([Wednesday], leave.SkippedHolidays);
        Assert.Equal(32m, (await Balance(db, staff.Id, 2026)).AnnualUsed);
        var listed = await new GetLeaveQueryHandler(db).Handle(new GetLeaveQuery(staff.Id, null, null), CancellationToken.None);
        Assert.Equal(["2026-11-25"], Assert.Single(listed.Items).SkippedHolidays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // a seven-day company counts the same days as maternity, but only maternity ignores holidays
    public async Task Apply_ForConsecutiveDayLeave_ChargesTheHolidayToo(bool sevenDayWeek)
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        if (sevenDayWeek) await SetWorkingWeek(db, [1, 2, 3, 4, 5, 6, 7]);
        await SetHolidays(db, 2026, Wednesday);

        var id = await Handler(db).Handle(new UpsertLeaveCommand(null, staff.Id, "maternity", D(2026, 11, 23), D(2026, 11, 29),
            null, null, null, null, "pending"), CancellationToken.None);

        var leave = await Stored(db, id);
        Assert.Equal(56m, leave.Hours);
        Assert.Empty(leave.SkippedHolidays);
    }

    [Fact]
    public async Task Apply_OnlyForAHoliday_IsRefusedWithTheReason()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        await SetHolidays(db, 2026, Wednesday);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Apply(db, staff.Id, D(2026, 11, 25), D(2026, 11, 25)));

        Assert.Contains("public holiday", ex.Message);
    }

    [Fact]
    public async Task Apply_AcrossNewYear_ReadsBothYearsCalendars_AndEachYearCarriesItsOwnShare()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db, annual2026: 24m, annual2027: 16m);   // exactly what is left once both holidays are skipped
        await SetHolidays(db, 2026, new DateOnly(2026, 12, 30));
        await SetHolidays(db, 2027, new DateOnly(2027, 1, 1));

        await Apply(db, staff.Id, D(2026, 12, 28), D(2027, 1, 5));

        Assert.Equal(24m, (await Balance(db, staff.Id, 2026)).AnnualUsed);
        Assert.Equal(16m, (await Balance(db, staff.Id, 2027)).AnnualUsed);
        var everyone = await new GetAllLeaveBalancesQueryHandler(db, new Clock()).Handle(new GetAllLeaveBalancesQuery(2026), CancellationToken.None);
        Assert.Equal(24m, Assert.Single(everyone).AnnualUsed);
        var summary = await new GetLeaveSummaryQueryHandler(db, new Clock()).Handle(new GetLeaveSummaryQuery(2026), CancellationToken.None);
        Assert.Equal(24m, Assert.Single(summary).AnnualUsed);
    }

    [Fact]
    public async Task CarryOver_OfLeaveAcrossNewYear_LeavesTheSkippedHolidayWithThePerson()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db, annual2026: 100m);
        await SetWorkingWeek(db, MonToFri);
        await SetHolidays(db, 2026, new DateOnly(2026, 12, 30));
        await Apply(db, staff.Id, D(2026, 12, 28), D(2027, 1, 5));   // 24h of it in 2026

        await new CarryOverLeaveEntitlementCommandHandler(db)
            .Handle(new CarryOverLeaveEntitlementCommand(2026, 2027), CancellationToken.None);

        Assert.Equal(76m, (await db.LeaveEntitlements.FirstAsync(e => e.EmployeeId == staff.Id && e.Year == 2027)).CarryOverHours);
    }

    [Fact]
    public async Task SavingACalendar_MovesNoLeaveAlreadyRecorded_NotEvenWhenItsStatusChanges()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        var before = await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 27));
        await SetHolidays(db, 2026, new DateOnly(2026, 12, 2));
        var skipped = await Apply(db, staff.Id, D(2026, 11, 30), D(2026, 12, 4));

        await SetHolidays(db, 2026, Wednesday);   // the first leave now has a holiday in it and the second no longer has
        await Edit(db, await Stored(db, before), "approved");
        await Edit(db, await Stored(db, skipped), "approved");

        var first = await Stored(db, before);
        Assert.Equal(40m, first.Hours);
        Assert.Empty(first.SkippedHolidays);
        var second = await Stored(db, skipped);
        Assert.Equal(32m, second.Hours);
        Assert.Equal([new DateOnly(2026, 12, 2)], second.SkippedHolidays);
    }

    [Fact]
    public async Task Approving_LeaveAcrossNewYear_ChecksEachYearWithTheHolidaysItSkipped()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db, annual2026: 24m, annual2027: 24m);
        await SetHolidays(db, 2026, new DateOnly(2026, 12, 30));
        var id = await Apply(db, staff.Id, D(2026, 12, 28), D(2027, 1, 5));
        await SetHolidays(db, 2026);   // the calendar changed since; the stored split must not

        await Edit(db, await Stored(db, id), "approved");

        Assert.Equal("approved", (await Stored(db, id)).Status);
    }

    [Fact]
    public async Task ChangingTheDatesOrToConsecutiveDayLeave_CountsTheHolidaysAgain()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        await SetHolidays(db, 2026, Wednesday);
        var id = await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 24));

        await Edit(db, await Stored(db, id), "pending", end: D(2026, 11, 27));
        var longer = await Stored(db, id);
        Assert.Equal(32m, longer.Hours);
        Assert.Equal([Wednesday], longer.SkippedHolidays);

        await Edit(db, longer, "pending", type: "maternity");
        var retyped = await Stored(db, id);
        Assert.Equal(40m, retyped.Hours);
        Assert.Empty(retyped.SkippedHolidays);
    }

    // ── an own allowance is a number of days ──────────────────────────────────

    private static Task<Guid> Hospitalisation(TestDbContext db, Guid staffId, DateTime start, DateTime end) =>
        Handler(db).Handle(new UpsertLeaveCommand(null, staffId, "hospitalisation", start, end, null, null, null, null, "pending"),
            CancellationToken.None);

    [Theory]
    [InlineData(6)]
    [InlineData(10)]
    public async Task OwnAllowance_AfterTheDayLengthChanges_KeepsTheSameDaysUsedAndLeft(int hours)
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        await Hospitalisation(db, staff.Id, D(2026, 11, 23), D(2026, 11, 27));   // 5 of the 60 days

        await SetWorkingWeek(db, MonToFri, hours);

        var line = (await Balance(db, staff.Id, 2026)).Types!.Single(t => t.Key == "hospitalisation");
        Assert.Equal((5m * hours, 60m * hours, 55m * hours), (line.Used, line.Entitlement, line.Remaining));
    }

    [Fact]
    public async Task Approving_OwnAllowanceLeave_AfterTheDayShortens_StillFitsTheDaysItBooked()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        await Hospitalisation(db, staff.Id, D(2026, 2, 2), D(2026, 2, 27));      // 20 days
        await Hospitalisation(db, staff.Id, D(2026, 3, 2), D(2026, 3, 27));      // 20 days
        var last = await Hospitalisation(db, staff.Id, D(2026, 12, 7), D(2026, 12, 18));   // 10 days: 50 of 60
        await SetWorkingWeek(db, MonToFri, 6m);

        // Stored hours (400h) exceed the allowance at 6h a day (360h), but only 50 of the 60 days are booked.
        await Edit(db, await Stored(db, last), "approved");

        Assert.Equal("approved", (await Stored(db, last)).Status);
    }

    // ── retyping between working-day and calendar-day types ───────────────────

    [Fact]
    public async Task RetypingToACalendarDayType_CountsAgain_EvenWhenTheCompanyNowWorksEveryDay()
    {
        await using var db = CreateDb();
        var staff = await AddStaff(db);
        var id = await Apply(db, staff.Id, D(2026, 11, 23), D(2026, 11, 29));   // Mon-Fri week: 40h
        await SetWorkingWeek(db, [1, 2, 3, 4, 5, 6, 7]);

        await Edit(db, await Stored(db, id), "pending", type: "maternity");

        var leave = await Stored(db, id);
        Assert.Equal((56m, 127, 8m), (leave.Hours, leave.CountedDaysMask, leave.CountedDayHours));
    }
}
