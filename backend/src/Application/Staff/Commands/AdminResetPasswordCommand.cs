using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Staff.Commands;

public record AdminResetPasswordCommand(Guid EmployeeId, string NewPassword) : IRequest;

public class AdminResetPasswordCommandHandler(IAppDbContext db, IPasswordHasher hasher)
    : IRequestHandler<AdminResetPasswordCommand>
{
    public async Task Handle(AdminResetPasswordCommand req, CancellationToken ct)
    {
        PasswordPolicy.Validate(req.NewPassword);
        var hash = hasher.Hash(req.NewPassword);   // slow on purpose, so done once and before the row is read
        await StaffRowRetry.RunAsync(db, () => SaveAsync(req.EmployeeId, hash, ct));
    }

    private async Task SaveAsync(Guid employeeId, string hash, CancellationToken ct)
    {
        var emp = await db.Staff.FirstOrDefaultAsync(e => e.Id == employeeId, ct)
            ?? throw new KeyNotFoundException($"Employee {employeeId} not found.");

        emp.SetPasswordHash(hash);
        emp.ClearRefreshToken();
        await db.SaveChangesAsync(ct);
    }
}
