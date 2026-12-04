using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Payroll.Payslips;
using HRNexus.Domain.Constants;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HRNexus.Api.Controllers;

/// <summary>
/// Payslips. Anyone signed in lists their own and downloads their own; the register of a whole month and any other
/// person's payslip need payroll.view. The download is a PDF that opens only with a password (see GetPayslipFileQuery),
/// and an id that is not yours answers 404 exactly like an id that does not exist. The acting person is always the
/// signed-in user; nothing in the request can name someone else.
/// </summary>
[ApiController]
[Route("api/payslips")]
[Authorize]
public class PayslipsController(IMediator mediator, ICurrentUserService currentUser) : ControllerBase
{
    private const string View = AppConstants.Permissions.PolicyPrefix + AppConstants.Permissions.PayrollView;

    private Guid UserId => currentUser.UserId ?? throw new UnauthorizedAccessException("Sign in to continue.");

    [HttpGet("mine")]
    public async Task<IActionResult> Mine(CancellationToken ct) => Ok(await mediator.Send(new GetMyPayslipsQuery(UserId), ct));

    [HttpGet("register")]
    [Authorize(Policy = View)]
    public async Task<IActionResult> Register([FromQuery] int year, [FromQuery] int month, CancellationToken ct)
    {
        if (year is < 2000 or > 2100 || month is < 1 or > 12) throw new ArgumentException("Choose a valid month.");
        return Ok(await mediator.Send(new GetPayslipRegisterQuery(year, month, UserId), ct));
    }

    [HttpGet("{id:guid}/file")]
    public async Task<IActionResult> File(Guid id, CancellationToken ct)
    {
        var file = await mediator.Send(new GetPayslipFileQuery(id, UserId), ct);
        // A payslip is private: no shared or browser cache may keep a copy.
        Response.Headers.CacheControl = "no-store";
        return base.File(file.Content, file.ContentType, file.FileName);
    }
}
