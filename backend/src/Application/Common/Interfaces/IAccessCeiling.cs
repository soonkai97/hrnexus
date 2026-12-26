namespace HRNexus.Application.Common.Interfaces;

/// <summary>
/// Nobody gives or takes away access they do not hold themselves, and nobody changes their own. Every command that changes someone's
/// access or account asks this first. Taking away counts too: what the last holder loses, nobody could give back, and a person stripped
/// of their access could have their password reset. Refusals are <see cref="ForbiddenException"/> (403), also for a caller who is no
/// longer active.
/// </summary>
public interface IAccessCeiling
{
    /// <summary>The signed-in person holds every one of these permissions.</summary>
    Task EnsureMayChangeAsync(IReadOnlyCollection<string> permissionKeys, CancellationToken ct);

    /// <summary>The signed-in person holds everything these roles give.</summary>
    Task EnsureMayChangeRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken ct);

    /// <summary>
    /// The signed-in person holds everything this account can do, so resetting its password, renaming its sign-in, switching it on or
    /// off, or deleting it gives them nothing and takes away nothing they could not give back.
    /// </summary>
    Task EnsureMayControlAsync(Guid staffId, CancellationToken ct);

    /// <summary>This is somebody else, not the signed-in person.</summary>
    void EnsureNotSelf(Guid staffId);

    /// <summary>The signed-in person does not have this role: editing it would change their own access.</summary>
    Task EnsureNotOwnRoleAsync(Guid roleId, CancellationToken ct);
}
