using System.Globalization;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Leave;
using HRNexus.Application.Policy;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using HRNexus.Domain.Leave;
using HRNexus.Domain.Policy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Holidays;

/// <summary>Pending and approved leave whose stored hours no longer match the holiday calendar.</summary>
public record GetHolidayDifferencesQuery : IRequest<HolidayDifferencesDto>;

/// <summary>How much of the closing year's annual leave is out of step; carry-over would work from its old hours.</summary>
public record CountOutOfStepAnnualLeaveQuery(int Year) : IRequest<int>;

/// <param name="Total">Every leave that is out of step.</param>
/// <param name="Items">The first ones, at most what one apply request takes.</param>
public record HolidayDifferencesDto(int Total, IReadOnlyList<HolidayDifferenceDto> Items);

// Hours: what the leave costs now. NewHours: what it would cost by the calendar as it is (the apply request sends it back).
// Added: holidays it is still charged for. Removed: dates it was not charged for that are no longer holidays.
// OverBalance: it charges a year more and can take the person over that year's balance.
public record HolidayDifferenceDto(
    Guid Id, Guid EmployeeId, string StaffId, string StaffName, string LeaveType, string StartDate, string EndDate, string Status,
    decimal Hours, decimal NewHours, IReadOnlyList<PublicHolidayDto> Added, IReadOnlyList<DateOnly> Removed, bool OverBalance);

public class GetHolidayDifferencesQueryHandler(IAppDbContext db) : IRequestHandler<GetHolidayDifferencesQuery, HolidayDifferencesDto>
{
    public async Task<HolidayDifferencesDto> Handle(GetHolidayDifferencesQuery req, CancellationToken ct)
    {
        var company = (await CompanyPolicyReader.GetAsync(db, ct)).Schedule;
        var catalog = await LeaveCatalogReader.GetAsync(db, ct);
        var found = await LeaveHolidayDifferences.FindAsync(db, catalog, company, db.LeaveRequests.AsNoTracking(), ct);
        if (found.Count == 0) return new HolidayDifferencesDto(0, []);

        var names = await db.HolidayCalendars.AsNoTracking().SelectMany(c => c.Holidays).ToDictionaryAsync(h => h.Date, h => h.Name, ct);
        var over = await OverBalanceAsync(found, catalog, company, ct);
        var shown = found.Take(ApplyHolidaysToLeaveCommand.MaxItems).ToList();
        var ids = shown.Select(d => d.Leave.EmployeeId).Distinct().ToList();
        var people = await db.Staff.AsNoTracking().Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.StaffId, s.FirstName, s.LastName }).ToDictionaryAsync(s => s.Id, ct);
        var items = shown.Select(d => new HolidayDifferenceDto(
            d.Leave.Id, d.Leave.EmployeeId, people[d.Leave.EmployeeId].StaffId,
            $"{people[d.Leave.EmployeeId].FirstName} {people[d.Leave.EmployeeId].LastName}".Trim(), d.Leave.LeaveType,
            d.Leave.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.Leave.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            d.Leave.Status, d.Leave.Hours!.Value, d.NewHours,
            d.Added.Select(day => new PublicHolidayDto(day, names.GetValueOrDefault(day, ""))).ToList(),
            d.Removed.ToList(), over.Contains(d.Leave.Id))).ToList();
        return new HolidayDifferencesDto(found.Count, items);
    }

    /// <summary>
    /// The leave that would charge some year more and can take its owner over that year's balance. Each leave can be updated on its
    /// own, so the owner's other leave counts at the higher of what it costs now and what it would cost.
    /// </summary>
    private async Task<HashSet<Guid>> OverBalanceAsync(List<LeaveHolidayDifference> found, LeaveCatalog catalog, WorkSchedule company, CancellationToken ct)
    {
        decimal Share(LeaveRow row, int year) => LeaveBalanceCalculator.HoursInYear(catalog, company, row, year);
        var raised = (from d in found
                      where catalog.Find(d.Leave.LeaveType) is { Pool: not LeavePools.None }
                      from year in Enumerable.Range(d.Leave.StartDate.Year, d.Leave.EndDate.Year - d.Leave.StartDate.Year + 1)
                      where Share(RowOf(d.Leave, d), year) > Share(RowOf(d.Leave, null), year)
                      select (d.Leave, Type: catalog.Find(d.Leave.LeaveType)!, Year: year)).ToList();
        if (raised.Count == 0) return [];

        var people = raised.Select(r => r.Leave.EmployeeId).Distinct().ToList();
        var entitlements = await db.LeaveEntitlements.AsNoTracking().Where(e => people.Contains(e.EmployeeId)).ToListAsync(ct);
        var changed = found.ToDictionary(d => d.Leave.Id);
        var leaves = (await db.LeaveRequests.AsNoTracking()
                .Where(l => people.Contains(l.EmployeeId) && (l.Status == AppConstants.Leave.Pending || l.Status == AppConstants.Leave.Approved))
                .ToListAsync(ct))
            .ToLookup(l => l.EmployeeId);

        var over = new HashSet<Guid>();
        foreach (var (leave, type, year) in raised)
        {
            var pool = catalog.PoolKeys(type);
            var used = leaves[leave.EmployeeId].Where(l => pool.Contains(l.LeaveType, StringComparer.OrdinalIgnoreCase))
                .Sum(l => Math.Max(Share(RowOf(l, null), year), Share(RowOf(l, changed.GetValueOrDefault(l.Id)), year)));
            var entitlement = entitlements.FirstOrDefault(e => e.EmployeeId == leave.EmployeeId && e.Year == year);
            var allowed = type.Pool switch
            {
                LeavePools.Own => (type.AllowanceDays ?? 0m) * company.WorkdayHours,
                LeavePools.Annual => entitlement?.TotalAnnualHours ?? 0m,
                _ => entitlement?.SickHours ?? 0m,
            };
            if (used > allowed) over.Add(leave.Id);
        }
        return over;
    }

    private static LeaveRow RowOf(LeaveRequest l, LeaveHolidayDifference? change) => change is null
        ? new LeaveRow(l.LeaveType, l.StartDate, l.EndDate, l.Hours, l.CountedDaysMask, l.CountedDayHours, l.SkippedHolidays)
        : new LeaveRow(l.LeaveType, l.StartDate, l.EndDate, change.NewHours, change.Basis.DaysMask, change.Basis.WorkdayHours, change.Holidays);
}

public class CountOutOfStepAnnualLeaveQueryHandler(IAppDbContext db) : IRequestHandler<CountOutOfStepAnnualLeaveQuery, int>
{
    public async Task<int> Handle(CountOutOfStepAnnualLeaveQuery req, CancellationToken ct)
    {
        var company = (await CompanyPolicyReader.GetAsync(db, ct)).Schedule;
        var catalog = await LeaveCatalogReader.GetAsync(db, ct);
        var annual = catalog.Types.Where(t => t.Pool == LeavePools.Annual).Select(t => t.Key).ToList();
        var found = await LeaveHolidayDifferences.FindAsync(db, catalog, company,
            db.LeaveRequests.AsNoTracking().Where(l => annual.Contains(l.LeaveType)), ct);
        return found.Count(d => d.Added.Concat(d.Removed).Any(day => day.Year == req.Year));
    }
}
