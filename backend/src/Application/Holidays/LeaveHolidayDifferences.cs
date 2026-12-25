using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Leave;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using HRNexus.Domain.Policy;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Holidays;

/// <summary>One leave whose hours were counted with other holidays than the calendar has now.</summary>
/// <param name="Leave">The leave as it is stored.</param>
/// <param name="Basis">The days and day length its hours were counted with.</param>
/// <param name="Holidays">The holidays the calendar has on its counted days, in date order.</param>
/// <param name="NewHours">What it costs with those holidays.</param>
internal sealed record LeaveHolidayDifference(LeaveRequest Leave, WorkSchedule Basis, DateOnly[] Holidays, decimal NewHours)
{
    public IEnumerable<DateOnly> Added => Holidays.Except(Leave.SkippedHolidays);
    public IEnumerable<DateOnly> Removed => Leave.SkippedHolidays.Except(Holidays).Order();
}

/// <summary>
/// Finds leave that is out of step with the holiday calendar (Phase 7s-f). Saving a calendar moves no leave already recorded;
/// the list and the action that applies it both read this, so what is shown is what is done.
/// </summary>
internal static class LeaveHolidayDifferences
{
    /// <param name="db">The database.</param>
    /// <param name="catalog">The company's leave types (a type that counts calendar days runs through holidays).</param>
    /// <param name="company">Today's working week, for a leave that did not keep the one it was counted with.</param>
    /// <param name="leaves">Which leave to look at; the caller decides whether it is tracked.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<List<LeaveHolidayDifference>> FindAsync(
        IAppDbContext db, LeaveCatalog catalog, WorkSchedule company, IQueryable<LeaveRequest> leaves, CancellationToken ct)
    {
        var calendars = await db.HolidayCalendars.AsNoTracking().Include(c => c.Holidays).ToListAsync(ct);
        if (calendars.Count == 0) return [];
        var holidays = calendars.SelectMany(c => c.Holidays).Select(h => h.Date).Order().ToList();
        var from = new DateTime(calendars.Min(c => c.Year), 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(calendars.Max(c => c.Year), 12, 31, 0, 0, 0, DateTimeKind.Utc);

        // Only leave of people who still exist. The person is not loaded: that would read (and decrypt) their identity numbers.
        var open = await leaves
            .Where(l => db.Staff.Any(s => s.Id == l.EmployeeId))
            .Where(l => (l.Status == AppConstants.Leave.Pending || l.Status == AppConstants.Leave.Approved)
                     && l.Hours != null && l.EndDate >= from && l.StartDate <= to)
            .OrderBy(l => l.StartDate).ThenBy(l => l.Id)
            .ToListAsync(ct);

        var found = new List<LeaveHolidayDifference>();
        foreach (var leave in open)
        {
            if (catalog.Find(leave.LeaveType)?.CountsCalendarDays == true) continue;
            var basis = leave.CountingBasis ?? catalog.ScheduleFor(leave.LeaveType, company);
            var (start, end) = (DateOnly.FromDateTime(leave.StartDate), DateOnly.FromDateTime(leave.EndDate));
            DateOnly[] now = [.. holidays.Where(h => h >= start && h <= end && basis.IsWorkingDay(h.DayOfWeek))];
            if (now.SequenceEqual(leave.SkippedHolidays.Order())) continue;
            found.Add(new LeaveHolidayDifference(leave, basis, now, Math.Round(HoursWith(leave, basis, now), 2)));
        }
        return found;
    }

    /// <summary>The stored hours, one counted day less for each new holiday and one more for each that went.</summary>
    private static decimal HoursWith(LeaveRequest leave, WorkSchedule basis, DateOnly[] holidays)
    {
        if (leave.StartDate.Date != leave.EndDate.Date)
            return Math.Max(0m, leave.Hours!.Value + (leave.SkippedHolidays.Length - holidays.Length) * basis.WorkdayHours);
        if (holidays.Length > 0) return 0m;
        // The only day is a working day again, so it costs its own times.
        try { return LeaveHoursCalculator.Calculate(leave.StartDate, leave.EndDate, leave.StartTime, leave.EndTime, basis, []).Hours; }
        catch (ArgumentException) { return basis.WorkdayHours; }   // times from before they were checked: a full day
    }
}
