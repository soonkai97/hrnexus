using HRNexus.Application.Holidays;
using HRNexus.Domain.Constants;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HRNexus.Api.Controllers;

/// <summary>
/// The company's public holiday calendar (Phase 7s), one year at a time. Anyone signed in may READ it (the leave
/// forms need it); only policy.manage may change it.
/// </summary>
[ApiController]
[Route("api/public-holidays")]
[Authorize]
public class PublicHolidaysController(IMediator mediator) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int year, CancellationToken ct)
    {
        try { return Ok(await mediator.Send(new GetPublicHolidaysQuery(year), ct)); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
    }

    /// <summary>Replaces the whole year. A stale version is refused (409).</summary>
    [HttpPut("{year:int}")]
    [Authorize(Policy = AppConstants.Permissions.PolicyPrefix + AppConstants.Permissions.PolicyManage)]
    public async Task<IActionResult> Save(int year, [FromBody] SavePublicHolidaysBody body, CancellationToken ct)
    {
        // A missing list must not read as "no holidays": that would empty the year.
        if (body.Holidays is null || body.Holidays.Any(h => h?.Date is null))
            return BadRequest(new { error = "Send the year's holidays, each with a date and a name." });
        try
        {
            var days = body.Holidays.Select(h => new PublicHolidayDto(h.Date!.Value, h.Name ?? "")).ToList();
            var version = await mediator.Send(new SavePublicHolidaysCommand(year, body.Version, days), ct);
            return Ok(new { version });
        }
        catch (ArgumentException ex)         { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return Conflict(new { error = ex.Message }); }
    }
}

public record SavePublicHolidaysBody(int Version, List<PublicHolidayBody>? Holidays);

public record PublicHolidayBody(DateOnly? Date, string? Name);
