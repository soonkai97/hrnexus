using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Leave;
using HRNexus.Application.Policy;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Application.Payroll;

/// <summary>Someone who works in the month but cannot be in the run yet, and why (listed so nobody is silently skipped).</summary>
public sealed record NotInRun(Guid EmployeeId, string StaffId, string Name, string Reason);

public sealed record PayrollRunPeople(
    MonthContext Month,
    int PolicyVersion,
    IReadOnlyList<PersonSource> People,
    IReadOnlyList<NotInRun> NotInRun);

/// <summary>The few columns of a person the run needs (nothing sensitive beyond the date of birth, which sets the statutory age).</summary>
internal sealed record StaffRowForRun(Guid Id, string StaffId, string FirstName, string LastName, bool IsActive,
    DateTime? DateOfBirth, string? CitizenshipStatus, DateOnly? EmploymentStartDate, DateOnly? EmploymentEndDate)
{
    public string Name => $"{FirstName} {LastName}".Trim();
}

/// <summary>
/// Reads everything a month's payroll run is calculated from: the company's settings, the rate rows, and for each
/// person who works in the month their pay history, leave, pay items and outstanding cash advances.
/// </summary>
public static class PayrollRunInputs
{
    public static async Task<PayrollRunPeople> LoadAsync(IAppDbContext db, int year, int month, CancellationToken ct)
    {
        if (month is < 1 or > 12 || year is < 2000 or > 2200)
            throw new ArgumentException("The payroll month is not a valid month.");
        var first = new DateOnly(year, month, 1);
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));

        var policy = await CompanyPolicyReader.GetAsync(db, ct);
        var catalog = await LeaveCatalogReader.GetAsync(db, ct);
        var rates = await StatutoryRates.LoadRulesAsync(db, ct);
        // No row means nobody has entered the year, which is not the same as a year with no holidays.
        var calendar = await db.HolidayCalendars.AsNoTracking().Include(h => h.Holidays).FirstOrDefaultAsync(h => h.Year == year, ct);
        var holidays = calendar?.Holidays.Select(h => h.Date).ToHashSet();
        var context = new MonthContext(year, month, policy.UnpaidLeaveDivisor, policy.Schedule, catalog, AppConstants.Payroll.DeductionCapRate, rates, holidays);

        // Everyone whose employment touches the month, including people who left in it and people now inactive. Only the
        // columns payroll needs are read: the IC number, passport and phone are not decrypted for this.
        var staff = await db.Staff.AsNoTracking().IgnoreAutoIncludes()
            .Where(s => (s.EmploymentStartDate == null || s.EmploymentStartDate <= last)
                     && (s.EmploymentEndDate == null || s.EmploymentEndDate >= first))
            .OrderBy(s => s.StaffId)
            .Select(s => new StaffRowForRun(s.Id, s.StaffId, s.FirstName, s.LastName, s.IsActive, s.DateOfBirth,
                s.CitizenshipStatus, s.EmploymentStartDate, s.EmploymentEndDate))
            .ToListAsync(ct);
        var ids = staff.Select(s => s.Id).ToList();

        var salaries = (await db.SalaryProfiles.AsNoTracking().Where(p => ids.Contains(p.EmployeeId)).ToListAsync(ct))
            .GroupBy(p => p.EmployeeId)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.EffectiveFrom).Select(p => new SalaryRow(p.Id, p.EffectiveFrom, p.BasicSalary)).ToList());

        // A person is in the run when their salary covers at least one day they worked in the month. Someone who cannot
        // be in it is listed with the reason, so nobody is silently skipped; an account that is not an employee at all
        // (no employment dates and no salary) is not listed, or the list would fill up with logins every month.
        var inRun = new List<StaffRowForRun>();
        var notInRun = new List<NotInRun>();
        foreach (var s in staff)
        {
            var hasSalary = salaries.TryGetValue(s.Id, out var rows);
            if (s.EmploymentStartDate is null && !hasSalary) continue;
            var lastWorked = s.EmploymentEndDate is { } end && end < last ? end : last;
            if (!s.IsActive && s.EmploymentEndDate is null)
                // Deactivating does not set an end date, and no end date means employed for ever: without this they would
                // be paid a full month in every later run.
                notInRun.Add(new NotInRun(s.Id, s.StaffId, s.Name, "The account is inactive and has no employment end date; set the end date to pay them for the days they worked."));
            else if (hasSalary && rows![0].EffectiveFrom <= lastWorked) inRun.Add(s);
            else notInRun.Add(new NotInRun(s.Id, s.StaffId, s.Name, "No salary is set for the days they work this month."));
        }

        // Deleting a person is a soft delete, so the query above no longer sees someone deleted after they worked part
        // of the month. They still have final pay: list them rather than drop them.
        var deleted = await db.Staff.AsNoTracking().IgnoreAutoIncludes().IgnoreQueryFilters()
            .Where(s => s.IsDeleted && s.EmploymentStartDate != null && s.EmploymentStartDate <= last
                     && (s.EmploymentEndDate == null || s.EmploymentEndDate >= first))
            .OrderBy(s => s.StaffId)
            .Select(s => new { s.Id, s.StaffId, s.FirstName, s.LastName })
            .ToListAsync(ct);
        foreach (var s in deleted)
            notInRun.Add(new NotInRun(s.Id, s.StaffId, $"{s.FirstName} {s.LastName}".Trim(),
                "The account was deleted, so they are not in the run; pay them for the days they worked outside it."));
        var runIds = inRun.Select(s => s.Id).ToList();

        var monthStart = DateTime.SpecifyKind(first.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var monthEnd = DateTime.SpecifyKind(last.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var leave = (await db.LeaveRequests.AsNoTracking()
                .Where(l => runIds.Contains(l.EmployeeId)
                         && (l.Status == AppConstants.Leave.Approved || l.Status == AppConstants.Leave.Pending)
                         && l.StartDate <= monthEnd && l.EndDate >= monthStart)
                .ToListAsync(ct))
            .GroupBy(l => l.EmployeeId)
            .ToDictionary(g => g.Key, g => g.Select(l => new PayrollLeaveRow(l.Id, l.LeaveType, DateOnly.FromDateTime(l.StartDate),
                DateOnly.FromDateTime(l.EndDate), l.Hours, l.Status, l.StartTime, l.EndTime,
                l.CountingBasis, l.SkippedHolidays)).ToList());

        var items = (await db.PayItems.AsNoTracking()
                .Where(i => runIds.Contains(i.EmployeeId) && i.From <= last && (i.To == null || i.To >= first))
                .ToListAsync(ct))
            .GroupBy(i => i.EmployeeId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PayItem>)g.ToList());

        var advances = await db.CashAdvances.AsNoTracking()
            .Where(a => runIds.Contains(a.EmployeeId) && a.Status == E.CashAdvance.Outstanding && a.AdvanceDate <= last)
            .ToListAsync(ct);
        var advanceIds = advances.Select(a => a.Id).ToList();
        // Repayment amounts are encrypted, so they are summed here and not in SQL.
        var repaid = (await db.CashAdvanceRepayments.AsNoTracking().Where(r => advanceIds.Contains(r.CashAdvanceId)).ToListAsync(ct))
            .GroupBy(r => r.CashAdvanceId)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Amount));
        var advancesByPerson = advances
            .GroupBy(a => a.EmployeeId)
            .ToDictionary(g => g.Key, g => g.Select(a => new AdvanceRow(a.Id, a.Amount, a.AdvanceDate, a.RepaymentPerMonth,
                repaid.GetValueOrDefault(a.Id))).ToList());

        var people = inRun.Select(s => new PersonSource(
            s.Id, s.StaffId, s.Name,
            s.DateOfBirth is { } dob ? DateOnly.FromDateTime(dob) : null,
            s.CitizenshipStatus, s.EmploymentStartDate, s.EmploymentEndDate,
            salaries[s.Id],
            leave.GetValueOrDefault(s.Id) ?? [],
            items.GetValueOrDefault(s.Id) ?? [],
            (IReadOnlyList<AdvanceRow>?)advancesByPerson.GetValueOrDefault(s.Id) ?? [],
            Pcb: null)).ToList();

        return new PayrollRunPeople(context, policy.Version, people, notInRun);
    }
}
