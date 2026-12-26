using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Permissions.Commands;
using MediatR;

namespace HRNexus.Application.Staff.Commands;

public record ActivateStaffCommand(Guid Id) : IRequest;
public record DeactivateStaffCommand(Guid Id) : IRequest;

public class ActivateStaffCommandHandler(IAppDbContext db, IAccessCeiling ceiling, IAuditService audit, IPermissionResolver resolver) : IRequestHandler<ActivateStaffCommand>
{
    public Task Handle(ActivateStaffCommand req, CancellationToken ct) => StaffRowRetry.RunAsync(db, () => SaveAsync(req, ct));

    private async Task SaveAsync(ActivateStaffCommand req, CancellationToken ct)
    {
        var emp = await db.Staff.FindAsync([req.Id], ct)
            ?? throw new KeyNotFoundException($"Employee {req.Id} not found.");
        // The old password works again, with everything the account may do.
        await ceiling.EnsureMayControlAsync(req.Id, ct);
        emp.Activate();
        await audit.LogAsync("Staff", req.Id.ToString(), "Activated", null, "Admin", $"StaffId={emp.StaffId}", ct);   // saves the change too
        await db.SaveChangesAsync(ct);
        resolver.Invalidate(req.Id);
    }
}

public class DeactivateStaffCommandHandler(IAppDbContext db, IAccessCeiling ceiling, IAuditService audit, IPermissionResolver resolver) : IRequestHandler<DeactivateStaffCommand>
{
    public Task Handle(DeactivateStaffCommand req, CancellationToken ct) => StaffRowRetry.RunAsync(db, () => SaveAsync(req, ct));

    private async Task SaveAsync(DeactivateStaffCommand req, CancellationToken ct)
    {
        var emp = await db.Staff.FindAsync([req.Id], ct)
            ?? throw new KeyNotFoundException($"Employee {req.Id} not found.");

        await ceiling.EnsureMayControlAsync(req.Id, ct);

        // Lockout guard: if this person is the last active user with role-management access, refuse to
        // deactivate them — otherwise nobody could sign in to reactivate anyone.
        await RolesManageInvariant.EnsureNotTheLastAsync(db, req.Id, "deactivating", ct);

        emp.Deactivate();
        await audit.LogAsync("Staff", req.Id.ToString(), "Deactivated", null, "Admin", $"StaffId={emp.StaffId}", ct);   // saves the change too
        await db.SaveChangesAsync(ct);
        resolver.Invalidate(req.Id);
    }
}
