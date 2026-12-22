using System.Data.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Holidays;
using HRNexus.Application.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Application.Tests;

/// <summary>
/// The company's public holiday calendar (Phase 7s-b): one save replaces one year under a version token.
///
/// WHY these tests matter: from 7s-c1 a date on this calendar is not charged to leave, so a bad or
/// half-applied year would give or take leave. A stale copy must not overwrite another administrator's
/// dates, and the audit must say which dates appeared or vanished.
/// </summary>
public class PublicHolidayCalendarTests
{
    private sealed class RecordingAudit(IAppDbContext db) : IAuditService
    {
        public List<string> Rows { get; } = [];
        public async Task LogAsync(string et, string ei, string a, Guid? pid, string pn, string? c = null, CancellationToken ct = default)
        {
            Rows.Add($"{et}|{ei}|{a}|{c}");
            db.AuditLogs.Add(E.AuditLog.Create(et, ei, a, pid, pn, c));
            await db.SaveChangesAsync(ct);
        }
    }

    private sealed class StubUser : ICurrentUserService
    {
        public Guid? UserId => null;
        public string? UserName => "admin.lim";
    }

    private static TestDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static PublicHolidayDto Day(int month, int day, string name, int year = 2027) => new(new DateOnly(year, month, day), name);

    private static Task<int> Save(TestDbContext db, int version, params PublicHolidayDto[] days) =>
        SaveWith(db, new RecordingAudit(db), version, days);

    private static Task<int> SaveWith(TestDbContext db, RecordingAudit audit, int version, params PublicHolidayDto[] days) =>
        new SavePublicHolidaysCommandHandler(db, audit, new StubUser())
            .Handle(new SavePublicHolidaysCommand(2027, version, days), CancellationToken.None);

    private static Task<PublicHolidayYearDto> Read(TestDbContext db, int year = 2027) =>
        new GetPublicHolidaysQueryHandler(db).Handle(new GetPublicHolidaysQuery(year), CancellationToken.None);

    private sealed class FakeDbException(bool transient) : DbException("save failed")
    {
        public override bool IsTransient => transient;
    }

    /// <summary>A database that refuses the next save with the given failure.</summary>
    private sealed class FailingDbContext(DbContextOptions<TestDbContext> options, bool transient) : TestDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken ct = default) =>
            throw new DbUpdateException("save failed", new FakeDbException(transient));
    }

    private static Task<int> SaveWithFailure(bool transient)
    {
        var options = new DbContextOptionsBuilder<TestDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new FailingDbContext(options, transient);
        return Save(db, 0, Day(5, 1, "Workers' Day"));
    }

    [Fact]
    public async Task A_save_that_hits_the_unique_key_is_reported_as_changed_by_someone_else() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveWithFailure(transient: false));

    [Fact]
    public async Task A_passing_database_failure_is_left_for_the_retry_and_not_blamed_on_someone_else() =>
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveWithFailure(transient: true));

    [Fact]
    public async Task A_year_never_saved_reads_as_unsaved_and_empty()
    {
        await using var db = CreateDb();

        var year = await Read(db);

        Assert.Equal(2027, year.Year);
        Assert.False(year.Saved);
        Assert.Equal(0, year.Version);
        Assert.Empty(year.Holidays);
    }

    [Fact]
    public async Task A_saved_year_reads_back_in_date_order_with_names_trimmed()
    {
        await using var db = CreateDb();

        var version = await Save(db, 0, Day(8, 31, "  National Day "), Day(5, 1, "Workers' Day"));
        var year = await Read(db);

        Assert.Equal(1, version);
        Assert.True(year.Saved);
        Assert.Equal(1, year.Version);
        Assert.Equal([Day(5, 1, "Workers' Day"), Day(8, 31, "National Day")], year.Holidays);
    }

    [Fact]
    public async Task Saving_again_replaces_that_year_only()
    {
        await using var db = CreateDb();
        await Save(db, 0, Day(5, 1, "Workers' Day"), Day(8, 31, "National Day"));
        await new SavePublicHolidaysCommandHandler(db, new RecordingAudit(db), new StubUser()).Handle(
            new SavePublicHolidaysCommand(2028, 0, [Day(5, 1, "Workers' Day", 2028)]), CancellationToken.None);

        var version = await Save(db, 1, Day(8, 31, "Merdeka"), Day(9, 16, "Malaysia Day"));

        Assert.Equal(2, version);
        Assert.Equal([Day(8, 31, "Merdeka"), Day(9, 16, "Malaysia Day")], (await Read(db)).Holidays);
        Assert.Single((await Read(db, 2028)).Holidays);
    }

    [Fact]
    public async Task A_year_saved_with_no_holidays_is_still_a_saved_year()
    {
        await using var db = CreateDb();

        await Save(db, 0);
        var year = await Read(db);

        Assert.True(year.Saved);
        Assert.Equal(1, year.Version);
        Assert.Empty(year.Holidays);
    }

    [Fact]
    public async Task A_saved_year_records_who_saved_it()
    {
        await using var db = CreateDb();

        await Save(db, 0, Day(5, 1, "Workers' Day"));

        Assert.Equal("admin.lim", (await db.HolidayCalendars.AsNoTracking().SingleAsync()).UpdatedBy);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_save_from_a_stale_copy_is_refused_and_changes_nothing(int staleVersion)
    {
        await using var db = CreateDb();
        await Save(db, 0, Day(5, 1, "Workers' Day"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(db, staleVersion, Day(8, 31, "National Day")));

        db.ChangeTracker.Clear();
        Assert.Equal([Day(5, 1, "Workers' Day")], (await Read(db)).Holidays);
    }

    public static TheoryData<PublicHolidayDto[]> BadYears() => new()
    {
        new[] { Day(1, 1, "New Year", 2028) },                                // a date in another year
        new[] { Day(5, 1, "Workers' Day"), Day(5, 1, "Labour Day") },         // the same date twice
        new[] { Day(5, 1, "   ") },                                           // no name
        new[] { Day(5, 1, new string('x', 101)) },                            // a name that does not fit
        new[] { new PublicHolidayDto(new DateOnly(2027, 5, 1), null!) },
        new[] { Day(5, 1, "Workers\u0000Day") },                            // the database cannot store it
    };

    [Theory]
    [MemberData(nameof(BadYears))]
    public async Task A_year_with_a_bad_entry_is_refused_as_a_whole(PublicHolidayDto[] days)
    {
        await using var db = CreateDb();

        await Assert.ThrowsAsync<ArgumentException>(() => Save(db, 0, [Day(8, 31, "National Day"), .. days]));

        db.ChangeTracker.Clear();
        Assert.False((await Read(db)).Saved);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1999)]
    [InlineData(2101)]
    public async Task A_year_outside_the_calendar_range_is_refused(int year)
    {
        await using var db = CreateDb();

        await Assert.ThrowsAsync<ArgumentException>(() => Read(db, year));
        await Assert.ThrowsAsync<ArgumentException>(() => new SavePublicHolidaysCommandHandler(db, new RecordingAudit(db), new StubUser())
            .Handle(new SavePublicHolidaysCommand(year, 0, []), CancellationToken.None));
    }

    [Fact]
    public async Task Each_save_audits_which_dates_were_added_and_removed()
    {
        await using var db = CreateDb();
        var audit = new RecordingAudit(db);
        await SaveWith(db, audit, 0, Day(5, 1, "Workers' Day"), Day(8, 31, "National Day"));

        await SaveWith(db, audit, 1, Day(8, 31, "National Day"), Day(9, 16, "Malaysia Day"));

        Assert.Equal(
            [
                "HolidayCalendar|2027|Updated|Version 1; 2 holidays; added 2027-05-01, 2027-08-31",
                "HolidayCalendar|2027|Updated|Version 2; 2 holidays; added 2027-09-16; removed 2027-05-01",
            ],
            audit.Rows);
    }
}
