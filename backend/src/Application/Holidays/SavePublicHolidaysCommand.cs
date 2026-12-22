using System.Data.Common;
using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Holidays;

/// <summary>Replaces one year of the holiday calendar; a save made from a stale copy is refused.</summary>
/// <param name="Year">The calendar year being replaced.</param>
/// <param name="ExpectedVersion">The version the editor loaded (0 while the year was never saved).</param>
/// <param name="Holidays">The complete year as it should be after the save.</param>
public record SavePublicHolidaysCommand(int Year, int ExpectedVersion, IReadOnlyList<PublicHolidayDto> Holidays) : IRequest<int>;

public class SavePublicHolidaysCommandHandler(IAppDbContext db, IAuditService audit, ICurrentUserService currentUser)
    : IRequestHandler<SavePublicHolidaysCommand, int>
{
    private const string StaleMessage = "These holidays were changed by someone else. Reload them and try again.";

    /// <returns>The new version of the year.</returns>
    public async Task<int> Handle(SavePublicHolidaysCommand req, CancellationToken ct)
    {
        HolidayCalendar.EnsureValidYear(req.Year);

        // Serializable: two administrators saving at once must not both pass the version check.
        return await SerializableWork.RunAsync(db, async c =>
        {
            var calendar = await db.HolidayCalendars.Include(x => x.Holidays).FirstOrDefaultAsync(x => x.Year == req.Year, c);
            if (req.ExpectedVersion != (calendar?.Version ?? 0)) throw new InvalidOperationException(StaleMessage);

            if (calendar is null)
            {
                calendar = HolidayCalendar.Create(req.Year);
                db.HolidayCalendars.Add(calendar);
            }
            var (added, removed) = calendar.Replace(req.Holidays.Select(h => (h.Date, h.Name)), currentUser.UserName);

            try { await db.SaveChangesAsync(c); }
            catch (DbUpdateException ex) when (ex.InnerException is not DbException { IsTransient: true })
            {
                // Two first saves raced and the second hit the key. A passing failure (serialization, a dropped
                // connection) is left for the retry, which re-reads the year and answers from what is there.
                throw new InvalidOperationException(StaleMessage);
            }

            // Dates, not names: enough to see a holiday appear or vanish. Written in the same transaction.
            var changes = $"Version {calendar.Version}; {calendar.Holidays.Count} holidays"
                + Describe("added", added) + Describe("removed", removed);
            await audit.LogAsync("HolidayCalendar", req.Year.ToString(), "Updated", null, "Admin", changes, c);
            return calendar.Version;
        }, ct);
    }

    private static string Describe(string verb, IReadOnlyList<DateOnly> dates) =>
        dates.Count == 0 ? "" : $"; {verb} {string.Join(", ", dates.Select(d => d.ToString("yyyy-MM-dd")))}";
}
