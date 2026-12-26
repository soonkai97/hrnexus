using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Permissions.Commands;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Staff.Commands;

public record DeleteStaffCommand(Guid Id) : IRequest;

public class DeleteStaffCommandHandler(IAppDbContext db, IAccessCeiling ceiling, IAuditService audit, IPermissionResolver resolver)
    : IRequestHandler<DeleteStaffCommand>
{
    public Task Handle(DeleteStaffCommand req, CancellationToken ct) => StaffRowRetry.RunAsync(db, () => SaveAsync(req, ct));

    private async Task SaveAsync(DeleteStaffCommand req, CancellationToken ct)
    {
        var staff = await db.Staff.FindAsync([req.Id], ct)
            ?? throw new KeyNotFoundException($"Staff {req.Id} not found.");

        await ceiling.EnsureMayControlAsync(req.Id, ct);

        // Pay history is a payroll record kept for the retention period; deleting would also remove their leave and cash
        // advances, which a run and its repayments depend on. Deactivate them instead.
        if (await db.PayrollRuns.AnyAsync(r => r.Lines.Any(l => l.EmployeeId == req.Id), ct))
            throw new InvalidOperationException("This person appears in a payroll run, so they cannot be deleted. Deactivate them instead.");

        // Lockout guard: deleting is as final as deactivating. The last active person who can manage roles
        // and permissions cannot be deleted (protection is by permission, whatever the role is called).
        await RolesManageInvariant.EnsureNotTheLastAsync(db, req.Id, "deleting", ct);

        // Delete is a soft-delete of the Staff row (Remove → IsDeleted=true), so DB cascade does NOT
        // fire — every related record must be removed explicitly, or the person's roles/leave
        // would be orphaned behind them.
        db.StaffRoles              .RemoveRange(db.StaffRoles              .Where(r => r.EmployeeId == req.Id));  // assigned roles
        db.LeaveRequests           .RemoveRange(db.LeaveRequests           .Where(l => l.EmployeeId == req.Id));
        db.LeaveEntitlements       .RemoveRange(db.LeaveEntitlements       .Where(l => l.EmployeeId == req.Id));
        db.CashAdvances            .RemoveRange(db.CashAdvances            .Where(c => c.EmployeeId == req.Id));
        db.StaffPermissionOverrides.RemoveRange(db.StaffPermissionOverrides.Where(o => o.EmployeeId == req.Id));
        db.Notifications           .RemoveRange(db.Notifications           .Where(n => n.EmployeeId == req.Id));
        db.PushSubscriptions       .RemoveRange(db.PushSubscriptions       .Where(p => p.EmployeeId == req.Id));

        // People who reported to them report to nobody now (their pay is signed off by the head of HR). The row is only
        // soft-deleted, so the database never clears this link itself, and a deleted manager must not keep, or later
        // get back, the authority to sign off anyone's pay.
        foreach (var report in await db.Staff.Where(s => s.ReportsToId == req.Id).ToListAsync(ct))
            report.SetReportsTo(null);

        db.Staff.Remove(staff);
        await audit.LogAsync("Staff", req.Id.ToString(), "Deleted", null, "Admin", $"StaffId={staff.StaffId}", ct);   // saves the change too
        await db.SaveChangesAsync(ct);
        resolver.Invalidate(req.Id);
    }
}
