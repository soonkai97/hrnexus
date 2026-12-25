using System.Globalization;
using HRNexus.Application.Leave;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using HRNexus.Domain.Payroll;
using HRNexus.Domain.Policy;

namespace HRNexus.Application.Payroll;

/// <summary>One row of a person's pay history (the monthly basic from <see cref="EffectiveFrom"/>).</summary>
public sealed record SalaryRow(Guid Id, DateOnly EffectiveFrom, decimal Basic);

/// <summary>
/// The part of a leave request payroll needs: dates without a time zone, the status, and the stored hours with the working week and
/// day length they were counted with (null for rows from before it was kept) and the holidays they left out. The times are only used
/// when the stored hours cannot be. AlreadyDeducted is set when a paid month is looked at again: dates its run deducted for this leave,
/// which cost pay whatever week the leave was counted by since.
/// </summary>
public sealed record PayrollLeaveRow(Guid Id, string Type, DateOnly Start, DateOnly End, decimal? Hours, string Status,
    string? StartTime = null, string? EndTime = null, WorkSchedule? CountedWith = null, IReadOnlyCollection<DateOnly>? SkippedHolidays = null,
    IReadOnlySet<DateOnly>? AlreadyDeducted = null);

/// <summary>An outstanding cash advance: what was lent, the monthly schedule if any, and what earlier runs already took back.</summary>
public sealed record AdvanceRow(Guid Id, decimal Amount, DateOnly AdvanceDate, decimal? RepaymentPerMonth, decimal Repaid);

/// <summary>A correction to an earlier month that was kept: it becomes one line on this month's pay (a refund is an earning, a recovery a deduction).</summary>
public sealed record AdjustmentRow(Guid Id, string Description, bool IsRefund, decimal Amount);

/// <summary>Everything the database says about one person that a month's calculation needs, with nothing decrypted left to do.</summary>
public sealed record PersonSource(
    Guid EmployeeId,
    string StaffId,
    string Name,
    DateOnly? DateOfBirth,
    string? CitizenshipStatus,
    DateOnly? EmploymentStart,
    DateOnly? EmploymentEnd,
    IReadOnlyList<SalaryRow> Salaries,
    IReadOnlyList<PayrollLeaveRow> Leave,
    IReadOnlyList<PayItem> PayItems,
    IReadOnlyList<AdvanceRow> Advances,
    decimal? Pcb,
    IReadOnlyList<AdjustmentRow>? Adjustments = null);

/// <summary>
/// The settings every person in one month's run is calculated with. The holidays are the year's, as entered today; null when nobody
/// has entered that year.
/// </summary>
public sealed record MonthContext(
    int Year,
    int Month,
    decimal Divisor,
    WorkSchedule Company,
    LeaveCatalog Catalog,
    decimal DeductionCapRate,
    IReadOnlyList<RateRule> Rates,
    IReadOnlySet<DateOnly>? Holidays)
{
    public DateOnly First => new(Year, Month, 1);
    public DateOnly Last => new(Year, Month, DateTime.DaysInMonth(Year, Month));
}

/// <summary>An unpaid-leave day before its cost is known (the run calculator prices it).</summary>
public sealed record UnpaidDayDraft(DateOnly Date, decimal Days, Guid LeaveId);

public sealed record BuiltInput(PayrollInput Input, IReadOnlyList<UnpaidDayDraft> UnpaidDays, IReadOnlyList<PayrollWarning> Warnings);

/// <summary>
/// Turns one person's data into the payroll calculator's input for one month. Pure: no database, no clock.
/// Payroll never names a leave type; whether leave costs pay is what the company's leave catalogue says.
/// </summary>
public static class PayrollInputBuilder
{
    /// <summary>Age used for rate selection when the date of birth is missing; the blocking warning stops the run from being approved on it.</summary>
    private const int AssumedAge = 30;

    /// <summary>Cash advance repayments are applied before every other deduction.</summary>
    private const int AdvancePriority = int.MinValue;

    /// <summary>A recovery of pay is taken right after the cash advances, before any pay-item deduction.</summary>
    private const int AdjustmentPriority = int.MinValue + 1;

    public static BuiltInput Build(PersonSource p, MonthContext c)
    {
        var warnings = new List<PayrollWarning>();
        var age = AgeAtMonthEnd(p.DateOfBirth, c.Last);
        if (age is null)
            warnings.Add(new PayrollWarning("no-date-of-birth", "The person's date of birth is not set, so their age was assumed for the statutory rates.", Blocking: true));

        if (p.EmploymentStart is null)
            warnings.Add(new PayrollWarning("no-employment-start", "The person has no employment start date, so they are paid for the whole month.", Blocking: false));

        var unpaid = UnpaidDays(p, c, warnings);

        var earnings = new List<EarningInput>();
        var deductions = new List<DeductionInput>();
        // Cash advance repayments first, in a fixed order, then pay-item deductions by priority: when pay cannot cover
        // everything the outcome must not depend on the order the database returned its rows in.
        foreach (var a in p.Advances.OrderBy(a => a.AdvanceDate).ThenBy(a => a.Id))
        {
            var owed = a.Amount - a.Repaid;
            var scheduled = Math.Min(owed, a.RepaymentPerMonth ?? owed);
            if (a.AdvanceDate > c.Last || scheduled <= 0m) continue;
            deductions.Add(new DeductionInput(
                $"Cash advance repayment ({a.AdvanceDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)})", scheduled, AdvancePriority, a.Id));
        }
        // A refund is pay the person was owed: it is not wages for the month, so it counts toward no statutory contribution
        // (an assumption for the accountant to confirm).
        foreach (var adj in (p.Adjustments ?? []).OrderBy(a => a.Description, StringComparer.Ordinal).ThenBy(a => a.Id))
        {
            if (adj.IsRefund) earnings.Add(new EarningInput("adjustment", adj.Description, adj.Amount, CountsForEpf: false, CountsForSocsoEis: false, adj.Id));
            else deductions.Add(new DeductionInput(adj.Description, adj.Amount, AdjustmentPriority, adj.Id));
        }
        foreach (var item in p.PayItems.Where(i => i.AppliesInMonth(c.Year, c.Month)).OrderBy(i => i.Priority).ThenBy(i => i.From).ThenBy(i => i.Id))
        {
            if (item.Kind == PayItemKind.Allowance)
                earnings.Add(new EarningInput("allowance", item.Reason, item.Amount, item.CountsForEpf, item.CountsForSocsoEis, item.Id));
            else
                deductions.Add(new DeductionInput(item.Reason, item.Amount, item.Priority, item.Id));
        }

        var input = new PayrollInput(
            c.Year, c.Month, age ?? AssumedAge, p.CitizenshipStatus, p.EmploymentStart, p.EmploymentEnd,
            Segments(p.Salaries, c),
            unpaid.Select(d => new UnpaidLeaveDay(d.Date, d.Days)).ToList(),
            c.Divisor, earnings, deductions, c.DeductionCapRate, p.Pcb, c.Rates);
        return new BuiltInput(input, unpaid, warnings);
    }

    private static int? AgeAtMonthEnd(DateOnly? dob, DateOnly monthEnd)
    {
        if (dob is not { } d) return null;
        var age = monthEnd.Year - d.Year;
        if (monthEnd < d.AddYears(age)) age--;
        return age;
    }

    /// <summary>One segment per salary row, cut to the month: each row applies from its effective date until the next row takes over.</summary>
    private static List<SalarySegment> Segments(IReadOnlyList<SalaryRow> salaries, MonthContext c)
    {
        var rows = salaries.OrderBy(s => s.EffectiveFrom).ToList();
        var segments = new List<SalarySegment>();
        for (var i = 0; i < rows.Count; i++)
        {
            var from = rows[i].EffectiveFrom > c.First ? rows[i].EffectiveFrom : c.First;
            var until = i + 1 < rows.Count ? rows[i + 1].EffectiveFrom.AddDays(-1) : DateOnly.MaxValue;
            var to = until < c.Last ? until : c.Last;
            if (from <= to) segments.Add(new SalarySegment(from, to, rows[i].Basic, rows[i].Id));
        }
        return segments;
    }

    private static List<UnpaidDayDraft> UnpaidDays(PersonSource p, MonthContext c, List<PayrollWarning> warnings)
    {
        var days = new List<UnpaidDayDraft>();
        var holidaysUnknown = false;
        foreach (var leave in p.Leave)
        {
            var approved = leave.Status.Equals(AppConstants.Leave.Approved, StringComparison.OrdinalIgnoreCase);
            var pending = leave.Status.Equals(AppConstants.Leave.Pending, StringComparison.OrdinalIgnoreCase);
            if ((!approved && !pending) || leave.End < c.First || leave.Start > c.Last) continue;

            var type = c.Catalog.Find(leave.Type);
            if (type is null)
            {
                if (approved)
                    warnings.Add(new PayrollWarning("leave-type-unknown",
                        $"Approved leave starting {leave.Start:yyyy-MM-dd} is of a type the company no longer lists, so whether it costs pay cannot be known.", Blocking: true));
                continue;
            }
            if (!type.DeductsPay) continue;
            if (pending)
            {
                warnings.Add(new PayrollWarning("pending-unpaid-leave",
                    $"Leave starting {leave.Start:yyyy-MM-dd} that would cost pay is still pending, so nothing was deducted for it.", Blocking: false));
                continue;
            }

            var schedule = CountedBy(leave, type, c.Company);
            // A public holiday is paid, so it costs nothing, except to a type that counts every calendar day.
            bool IsCharged(DateOnly d) =>
                (schedule.IsWorkingDay(d.DayOfWeek) || leave.AlreadyDeducted?.Contains(d) == true) && (type.CountsCalendarDays || c.Holidays?.Contains(d) != true);
            var before = days.Count;
            if (leave.Start == leave.End)
            {
                if (!IsCharged(leave.Start)) continue;
                var fraction = FractionOfDay(leave, schedule, warnings);
                if (fraction > 0m) days.Add(new UnpaidDayDraft(leave.Start, fraction, leave.Id));
            }
            else
            {
                for (var d = leave.Start > c.First ? leave.Start : c.First; d <= leave.End && d <= c.Last; d = d.AddDays(1))
                    if (IsCharged(d)) days.Add(new UnpaidDayDraft(d, 1m, leave.Id));
            }
            holidaysUnknown |= c.Holidays is null && !type.CountsCalendarDays && days.Count > before;
        }
        if (holidaysUnknown)
            warnings.Add(new PayrollWarning("no-holiday-calendar",
                $"The public holidays of {c.Year} are not entered, so unpaid leave on one of them was deducted.", Blocking: false));
        return OneDayAtMost(days, warnings);
    }

    /// <summary>
    /// The week a leave costs pay by: the one it was recorded with, so pay agrees with the leave record after the company changes
    /// its working week; today's for a row that did not keep one. A type that counts calendar days always counts all seven.
    /// </summary>
    private static WorkSchedule CountedBy(PayrollLeaveRow leave, LeaveTypeDefinition type, WorkSchedule company)
    {
        if (type.CountsCalendarDays || leave.CountedWith is not { } recorded) return type.ScheduleFor(company);
        // Calendar-day leave marked no-show keeps the seven days it was counted by, but a no-show costs working days only.
        // (A company that really worked seven days and stopped looks the same; its leave then costs the shorter week.)
        return recorded.IsoDays.Length == 7 ? company : recorded;
    }

    /// <summary>A date costs one day of pay at most, whatever the data says (two leaves should never cover the same day, but old data or a race could).</summary>
    private static List<UnpaidDayDraft> OneDayAtMost(List<UnpaidDayDraft> days, List<PayrollWarning> warnings)
    {
        var used = new Dictionary<DateOnly, decimal>();
        var kept = new List<UnpaidDayDraft>();
        var warned = new HashSet<DateOnly>();
        foreach (var d in days)
        {
            var room = 1m - used.GetValueOrDefault(d.Date);
            var take = Math.Min(d.Days, room);
            if (take < d.Days && warned.Add(d.Date))
                warnings.Add(new PayrollWarning("unpaid-day-overlap",
                    $"More than one leave covers {d.Date:yyyy-MM-dd}, so it was charged as one day at most.", Blocking: false));
            if (take <= 0m) continue;
            used[d.Date] = used.GetValueOrDefault(d.Date) + take;
            kept.Add(d with { Days = take });
        }
        return kept;
    }

    /// <summary>A day booked before hours were stored: its hours come from its start and end times, by the same rule the leave module uses. Unreadable times count as a full day.</summary>
    private static decimal? HoursFromTimes(PayrollLeaveRow leave, WorkSchedule schedule)
    {
        if (leave.StartTime is null || leave.EndTime is null) return null;
        try
        {
            var day = leave.Start.ToDateTime(TimeOnly.MinValue);
            return LeaveHoursCalculator.Calculate(day, day, leave.StartTime, leave.EndTime, schedule, []).Hours;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// A single day of leave: the stored hours over the working day they were counted with (4 of 8 hours is half a day; today's
    /// for a row that did not keep it), never more than a day. Hours stored while the day was a holiday do not say what the
    /// day costs now that it is not one, so those are counted from the times again.
    /// </summary>
    private static decimal FractionOfDay(PayrollLeaveRow leave, WorkSchedule schedule, List<PayrollWarning> warnings)
    {
        var countedWith = leave.CountedWith ?? schedule;
        var workdayHours = countedWith.WorkdayHours;
        var wasHoliday = leave.SkippedHolidays?.Contains(leave.Start) == true;
        var stored = (wasHoliday ? null : leave.Hours) ?? HoursFromTimes(leave, countedWith);
        if (stored is not { } hours || workdayHours <= 0m) return 1m;
        var fraction = Math.Round(hours / workdayHours, 4);
        if (fraction <= 1m) return fraction;
        warnings.Add(new PayrollWarning("leave-hours-exceed-day",
            $"Leave on {leave.Start:yyyy-MM-dd} has more hours than a working day now has, so it was counted as one day.", Blocking: false));
        return 1m;
    }
}
