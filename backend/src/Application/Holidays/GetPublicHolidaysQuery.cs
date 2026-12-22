using HRNexus.Application.Common.Interfaces;
using HRNexus.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Holidays;

/// <summary>The company's public holidays for one year. Everyone signed in may read them.</summary>
public record GetPublicHolidaysQuery(int Year) : IRequest<PublicHolidayYearDto>;

/// <param name="Year">The calendar year asked for.</param>
/// <param name="Saved">False while nobody has entered this year; a saved year may still hold no holidays.</param>
/// <param name="Version">Counts saves of this year (0 = never saved); a save made from a stale copy is refused.</param>
/// <param name="Holidays">In date order.</param>
public record PublicHolidayYearDto(int Year, bool Saved, int Version, IReadOnlyList<PublicHolidayDto> Holidays);

public record PublicHolidayDto(DateOnly Date, string Name);

public class GetPublicHolidaysQueryHandler(IAppDbContext db) : IRequestHandler<GetPublicHolidaysQuery, PublicHolidayYearDto>
{
    public async Task<PublicHolidayYearDto> Handle(GetPublicHolidaysQuery req, CancellationToken ct)
    {
        HolidayCalendar.EnsureValidYear(req.Year);
        var calendar = await db.HolidayCalendars.AsNoTracking().Include(c => c.Holidays)
            .FirstOrDefaultAsync(c => c.Year == req.Year, ct);
        var holidays = calendar?.Holidays.OrderBy(h => h.Date).Select(h => new PublicHolidayDto(h.Date, h.Name)).ToList();
        return new PublicHolidayYearDto(req.Year, calendar is not null, calendar?.Version ?? 0, holidays ?? []);
    }
}
