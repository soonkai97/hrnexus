using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Permissions;
using HRNexus.Domain.Constants;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Payroll.Payslips;

/// <summary>A payslip in a list. No amount: the figures are only in the PDF, which is locked.</summary>
public sealed record PayslipDto(Guid Id, string Number, int Year, int Month, DateTime IssuedAt);

/// <summary>A payslip in the payroll register: whose it is as well.</summary>
public sealed record PayslipRegisterRowDto(Guid Id, string Number, int Year, int Month, string StaffId, string Name, DateTime IssuedAt);

/// <summary>The PDF to hand out: already locked with the owner's password.</summary>
public sealed record PayslipFile(string FileName, string ContentType, byte[] Content);

/// <summary>The signed-in person's own payslips, newest month first. There is no way to ask for someone else's.</summary>
public record GetMyPayslipsQuery(Guid UserId) : IRequest<List<PayslipDto>>;

public class GetMyPayslipsQueryHandler(IAppDbContext db) : IRequestHandler<GetMyPayslipsQuery, List<PayslipDto>>
{
    public async Task<List<PayslipDto>> Handle(GetMyPayslipsQuery req, CancellationToken ct) =>
        await db.Payslips.AsNoTracking()
            .Where(p => p.EmployeeId == req.UserId)
            .OrderByDescending(p => p.Year).ThenByDescending(p => p.Month)
            .Select(p => new PayslipDto(p.Id, p.Number, p.Year, p.Month, p.IssuedAt))
            .ToListAsync(ct);
}

/// <summary>Every payslip issued for a month. Needs payroll.view, checked in the database.</summary>
public record GetPayslipRegisterQuery(int Year, int Month, Guid UserId) : IRequest<List<PayslipRegisterRowDto>>;

public class GetPayslipRegisterQueryHandler(IAppDbContext db) : IRequestHandler<GetPayslipRegisterQuery, List<PayslipRegisterRowDto>>
{
    public async Task<List<PayslipRegisterRowDto>> Handle(GetPayslipRegisterQuery req, CancellationToken ct)
    {
        await PayrollAccess.RequireAsync(db, AppConstants.Permissions.PayrollView, req.UserId, ct);
        var rows = await (from p in db.Payslips.AsNoTracking()
                          join s in db.Staff.AsNoTracking() on p.EmployeeId equals s.Id
                          where p.Year == req.Year && p.Month == req.Month
                          select new { p.Id, p.Number, p.Year, p.Month, s.StaffId, s.FirstName, s.LastName, p.IssuedAt }).ToListAsync(ct);
        return rows.OrderBy(r => r.StaffId, StringComparer.Ordinal)
            .Select(r => new PayslipRegisterRowDto(r.Id, r.Number, r.Year, r.Month, r.StaffId, $"{r.FirstName} {r.LastName}".Trim(), r.IssuedAt))
            .ToList();
    }
}

/// <summary>
/// One payslip as a locked PDF. The owner may always have it; anyone else needs payroll.view, re-checked in the
/// database. Everyone else is told "not found", which is also what a made-up id gets, so an id confirms nothing.
/// </summary>
public record GetPayslipFileQuery(Guid PayslipId, Guid UserId) : IRequest<PayslipFile>;

public class GetPayslipFileQueryHandler(IAppDbContext db, IPayslipRenderer renderer, IAuditService audit, IDateTimeProvider clock)
    : IRequestHandler<GetPayslipFileQuery, PayslipFile>
{
    private const string NotFound = "That payslip was not found.";

    public async Task<PayslipFile> Handle(GetPayslipFileQuery req, CancellationToken ct)
    {
        var slip = await db.Payslips.AsNoTracking().FirstOrDefaultAsync(p => p.Id == req.PayslipId, ct)
                   ?? throw new KeyNotFoundException(NotFound);
        if (slip.EmployeeId != req.UserId)
        {
            var holders = await PermissionHolders.GetIdsAsync(db, AppConstants.Permissions.PayrollView, ct);
            if (!holders.Contains(req.UserId)) throw new KeyNotFoundException(NotFound);
        }

        var owner = await db.Staff.AsNoTracking().FirstAsync(s => s.Id == slip.EmployeeId, ct);
        var lockCode = PayslipPassword.For(owner.IcNo, owner.PassportNo)
            ?? throw new InvalidOperationException(
                "This payslip is locked with the last 6 digits of the IC number (or the last 6 characters of the passport number), and none is on file. Add one to the staff record first.");

        var content = renderer.Protect(slip.Pdf(), lockCode);

        // The person has their own payslip now. From here the month's figures cannot change under that number, so the
        // run can no longer be reopened (corrections go through next month's adjustments). Someone in payroll checking the
        // file does not count as handing it out.
        if (slip.EmployeeId == req.UserId)
        {
            var run = await db.PayrollRuns.FirstAsync(r => r.Id == slip.RunId, ct);
            if (run.ExportedAt is null)
            {
                run.MarkExported(clock.UtcNow);
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException)
                {
                    throw new InvalidOperationException("Payroll was being changed at the same moment. Try again.");
                }
            }
        }

        var by = await db.Staff.AsNoTracking().FirstAsync(s => s.Id == req.UserId, ct);
        // The audit row says who took which month's payslip, never an amount or the password.
        await audit.LogAsync("Payslip", slip.Id.ToString(), "PayslipDownloaded", by.Id, by.FullName, $"{slip.Year}-{slip.Month:D2}", ct);
        return new PayslipFile($"{slip.Number}.pdf", "application/pdf", content);
    }
}

/// <summary>
/// The password a payslip PDF opens with: the last six digits of the IC number, or if there is none the last six
/// letters and digits of the passport number. Staff already know it, and it is not printed anywhere in the app.
/// Null when neither gives six characters, in which case no file is handed out.
/// </summary>
public static class PayslipPassword
{
    public static string? For(string? icNo, string? passportNo)
    {
        var ic = new string((icNo ?? "").Where(char.IsAsciiDigit).ToArray());
        if (ic.Length >= 6) return ic[^6..];
        var passport = new string((passportNo ?? "").Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
        return passport.Length >= 6 ? passport[^6..] : null;
    }
}
