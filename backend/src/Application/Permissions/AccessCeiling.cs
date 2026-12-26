using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Permissions;

/// <summary>
/// Reads the database, never the permission cache: access withdrawn a moment ago must not be handed on. Without a signed-in person
/// everything is refused; no background job gives access.
/// </summary>
public class AccessCeiling(IAppDbContext db, ICurrentUserService currentUser) : IAccessCeiling
{
    public Task EnsureMayChangeAsync(IReadOnlyCollection<string> permissionKeys, CancellationToken ct) =>
        EnsureHoldsAsync(permissionKeys, "You can only give or take away permissions that you hold yourself.", ct);

    public async Task EnsureMayChangeRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken ct)
    {
        var keys = await db.RolePermissions.Where(rp => roleIds.Contains(rp.RoleId)).Select(rp => rp.PermissionKey).Distinct().ToListAsync(ct);
        await EnsureHoldsAsync(keys, "You can only give or take away a role if you hold all of its permissions yourself.", ct);
    }

    public async Task EnsureMayControlAsync(Guid staffId, CancellationToken ct) =>
        await EnsureHoldsAsync(await HeldAsync(db, staffId, ct),
            "This person has access that you do not have, so you cannot change their account. Ask an administrator.", ct);

    public void EnsureNotSelf(Guid staffId)
    {
        if (staffId == Me) throw new ForbiddenException("You cannot change your own access. Ask another administrator.");
    }

    public async Task EnsureNotOwnRoleAsync(Guid roleId, CancellationToken ct)
    {
        if (await db.StaffRoles.AnyAsync(sr => sr.EmployeeId == Me && sr.RoleId == roleId, ct))
            throw new ForbiddenException("You have this role yourself, so you cannot change its permissions. Ask another administrator.");
    }

    private Guid Me => currentUser.UserId ?? throw new ForbiddenException();

    private async Task EnsureHoldsAsync(IReadOnlyCollection<string> keys, string refusal, CancellationToken ct)
    {
        if (!await db.Staff.AnyAsync(s => s.Id == Me && s.IsActive, ct)) throw new ForbiddenException();
        if (!(await HeldAsync(db, Me, ct)).IsSupersetOf(keys)) throw new ForbiddenException(refusal);
    }

    /// <summary>
    /// What an account can do by its roles and its own grants and revokes (revoke wins), whether or not it is active: a deactivated
    /// account can be activated again.
    /// </summary>
    internal static async Task<HashSet<string>> HeldAsync(IAppDbContext db, Guid staffId, CancellationToken ct)
    {
        var held = (await (from sr in db.StaffRoles
                           join rp in db.RolePermissions on sr.RoleId equals rp.RoleId
                           where sr.EmployeeId == staffId
                           select rp.PermissionKey).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var own = await db.StaffPermissionOverrides.Where(o => o.EmployeeId == staffId)
            .Select(o => new { o.PermissionKey, o.Granted }).ToListAsync(ct);
        held.UnionWith(own.Where(o => o.Granted).Select(o => o.PermissionKey));
        held.ExceptWith(own.Where(o => !o.Granted).Select(o => o.PermissionKey));
        return held;
    }
}
