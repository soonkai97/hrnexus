using HRNexus.Application.Common.Interfaces;

namespace HRNexus.Application.Tests.Infrastructure;

/// <summary>Allows everything: for tests about something other than who may give access (that is AccessEscalationTests, on the real API).</summary>
public sealed class NoCeiling : IAccessCeiling
{
    public Task EnsureMayChangeAsync(IReadOnlyCollection<string> permissionKeys, CancellationToken ct) => Task.CompletedTask;
    public Task EnsureMayChangeRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken ct) => Task.CompletedTask;
    public Task EnsureMayControlAsync(Guid staffId, CancellationToken ct) => Task.CompletedTask;
    public void EnsureNotSelf(Guid staffId) { }
    public Task EnsureNotOwnRoleAsync(Guid roleId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>For tests that do not look at the permission cache.</summary>
public sealed class NoResolver : IPermissionResolver
{
    public Task<IReadOnlySet<string>> GetEffectivePermissionsAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    public Task<bool> HasAsync(Guid userId, string permissionKey, CancellationToken ct = default) => Task.FromResult(false);
    public void Invalidate(Guid userId) { }
    public void InvalidateAll() { }
}

/// <summary>Nobody is signed in.</summary>
public sealed class NoUser : ICurrentUserService
{
    public Guid? UserId => null;
    public string? UserName => "Test";
}
