namespace HRNexus.Domain.Entities;

/// <summary>One holiday the company observes, on the date it is observed.</summary>
public class PublicHoliday
{
    public int      Year { get; private set; }
    public DateOnly Date { get; private set; }
    public string   Name { get; private set; } = default!;

    private PublicHoliday() { }

    internal PublicHoliday(DateOnly date, string name)
    {
        Year = date.Year;
        Date = date;
        Name = name;
    }

    internal void Rename(string name) => Name = name;
}

/// <summary>
/// The company's public holidays for one year (Phase 7s). Which days are holidays differs by company and state
/// and several move with the lunar calendar, so they are entered by hand, never built in. A year saved with no
/// holidays is different from a year nobody has entered: only the second has no row.
/// </summary>
public class HolidayCalendar
{
    public const int MinYear = 2000;
    public const int MaxYear = 2100;
    public const int MaxNameLength = 100;

    private readonly List<PublicHoliday> _holidays = [];

    public int      Year      { get; private set; }
    /// <summary>Counts saves of this year; a save made from a stale copy is refused.</summary>
    public int      Version   { get; private set; }
    public DateTime UpdatedAt { get; private set; }
    public string?  UpdatedBy { get; private set; }
    public IReadOnlyCollection<PublicHoliday> Holidays => _holidays;

    private HolidayCalendar() { }

    /// <exception cref="ArgumentException">The year is outside the calendar's range.</exception>
    public static HolidayCalendar Create(int year)
    {
        EnsureValidYear(year);
        return new HolidayCalendar { Year = year };
    }

    /// <exception cref="ArgumentException">The year is outside the calendar's range.</exception>
    public static void EnsureValidYear(int year)
    {
        if (year is < MinYear or > MaxYear)
            throw new ArgumentException($"Choose a year between {MinYear} and {MaxYear}.");
    }

    /// <summary>Replaces the whole year. Nothing changes unless every entry is valid.</summary>
    /// <returns>The dates this save added and removed.</returns>
    /// <exception cref="ArgumentException">A date is outside the year or repeated, or a name is blank or too long.</exception>
    public (IReadOnlyList<DateOnly> Added, IReadOnlyList<DateOnly> Removed) Replace(
        IEnumerable<(DateOnly Date, string Name)> holidays, string? updatedBy)
    {
        var wanted = new SortedDictionary<DateOnly, string>();
        foreach (var (date, rawName) in holidays)
        {
            var name = rawName?.Trim() ?? "";
            if (date.Year != Year)
                throw new ArgumentException($"{date:yyyy-MM-dd} is not in {Year}.");
            if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl))
                throw new ArgumentException($"Give each holiday a name of at most {MaxNameLength} characters.");
            if (!wanted.TryAdd(date, name))
                throw new ArgumentException($"{date:yyyy-MM-dd} is listed twice.");
        }

        var removed = _holidays.Where(h => !wanted.ContainsKey(h.Date)).Select(h => h.Date).Order().ToList();
        _holidays.RemoveAll(h => !wanted.ContainsKey(h.Date));

        var added = new List<DateOnly>();
        foreach (var (date, name) in wanted)
        {
            var existing = _holidays.Find(h => h.Date == date);
            if (existing is not null) existing.Rename(name);
            else
            {
                _holidays.Add(new PublicHoliday(date, name));
                added.Add(date);
            }
        }

        Version++;
        UpdatedAt = DateTime.UtcNow;
        UpdatedBy = updatedBy;
        return (added, removed);
    }
}
