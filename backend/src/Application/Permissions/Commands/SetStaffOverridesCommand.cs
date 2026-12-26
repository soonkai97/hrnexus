using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Permissions.Queries;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Permissions.Commands;

/// <summary>Replace a user's per-user permission overrides (replace-all semantics).</summary>
public record SetStaffOverridesCommand(Guid EmployeeId, List<StaffOverrideDto> Overrides) : IRequest;

public class SetStaffOverridesHandler(IAppDbContext db, IPermissionResolver resolver, IAccessCeiling ceiling, IAuditService audit)
    : IRequestHandler<SetStaffOverridesCommand>
{
    public async Task Handle(SetStaffOverridesCommand req, CancellationToken ct)
    {
        if (!await db.Staff.AnyAsync(s => s.Id == req.EmployeeId, ct))
            throw new KeyNotFoundException("Staff member not found.");

        ceiling.EnsureNotSelf(req.EmployeeId);

        var overrides = req.Overrides
            .GroupBy(o => o.PermissionKey)
            .Select(g => g.Last())   // last write wins if a key is sent twice
            .ToList();

        var unknown = overrides.Where(o => !AppConstants.Permissions.All.Contains(o.PermissionKey))
            .Select(o => o.PermissionKey).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException($"Unknown permission(s): {string.Join(", ", unknown)}");

        var existing = await db.StaffPermissionOverrides
            .Where(o => o.EmployeeId == req.EmployeeId).ToListAsync(ct);
        var before = existing.ToDictionary(o => o.PermissionKey, o => o.Granted);
        var after  = overrides.ToDictionary(o => o.PermissionKey, o => o.Granted);
        // Lifting a revoke is a change like any other: whatever their roles hold comes back.
        var changed = before.Keys.Union(after.Keys).Where(k => State(before, k) != State(after, k)).Order(StringComparer.Ordinal).ToList();
        await ceiling.EnsureMayChangeAsync(changed, ct);

        // Lockout guard: if this edit removes the user's OWN role-management access and they currently have
        // it, ensure at least one OTHER active user still does (else nobody could log in to undo it).
        var adminOverride = overrides.FirstOrDefault(o => o.PermissionKey == AppConstants.Permissions.RolesManage);
        bool userKeepsAdmin;
        if (adminOverride is not null)
        {
            userKeepsAdmin = adminOverride.Granted;   // explicit grant keeps it; explicit revoke drops it
        }
        else
        {
            // No explicit override after this change → falls back to the user's role defaults.
            var userRoles = await db.StaffRoles.Where(sr => sr.EmployeeId == req.EmployeeId)
                .Select(sr => sr.RoleId).ToListAsync(ct);
            userKeepsAdmin = userRoles.Count > 0
                && await db.RolePermissions.AnyAsync(
                    rp => userRoles.Contains(rp.RoleId)
                       && rp.PermissionKey == AppConstants.Permissions.RolesManage, ct);
        }

        if (!userKeepsAdmin && await RolesManageInvariant.UserHasAdminAsync(db, req.EmployeeId, ct))
        {
            var adminRoles = await db.RolePermissions
                .Where(rp => rp.PermissionKey == AppConstants.Permissions.RolesManage)
                .Select(rp => rp.RoleId).Distinct().ToListAsync(ct);
            if (await RolesManageInvariant.CountActiveAdminsAsync(db, adminRoles, exclude: req.EmployeeId, ct) == 0)
                throw new ArgumentException(
                    "This change would remove role-management access from the last administrator. " +
                    "Grant 'Manage roles & permissions' to another user or role first.");
        }

        db.StaffPermissionOverrides.RemoveRange(existing);
        foreach (var o in overrides)
            db.StaffPermissionOverrides.Add(
                StaffPermissionOverride.Create(req.EmployeeId, o.PermissionKey, o.Granted));

        // Saved together with the change itself.
        if (changed.Count > 0)
            await audit.LogAsync("Staff", req.EmployeeId.ToString(), "PermissionsChanged", null, "Admin",
                string.Join(", ", changed.Select(k => $"{k}: {State(before, k)} -> {State(after, k)}")), ct);
        await db.SaveChangesAsync(ct);
        resolver.Invalidate(req.EmployeeId);
    }

    private static string State(Dictionary<string, bool> overrides, string key) =>
        !overrides.TryGetValue(key, out var granted) ? "by role" : granted ? "granted" : "revoked";
}
