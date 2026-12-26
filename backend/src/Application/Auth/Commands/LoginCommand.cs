using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Domain.Constants;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Auth.Commands;

/// <summary>
/// Any active account can sign in. What a person may open or do is decided by their permissions (roles and
/// per-user overrides), enforced by the server on every request; there is no separate staff or admin portal.
/// </summary>
public record LoginCommand(string StaffId, string Password) : IRequest<LoginResult>;

public record LoginResult(string AccessToken, string RefreshToken, int ExpiresIn, UserDto User);

public record UserDto(Guid Id, string StaffId, string FullName, string? Email, List<string> Roles, bool MustChangePassword);

public class LoginCommandHandler(
    IAppDbContext db, IPasswordHasher hasher, ITokenService tokens, IDateTimeProvider clock)
    : IRequestHandler<LoginCommand, LoginResult>
{
    /// <summary>
    /// How often a sign-in starts again when another one for the same account saved first. Each round lets one through,
    /// so this many can arrive together; locking an account takes only a handful of rounds.
    /// </summary>
    private const int MaxTries = 20;

    public async Task<LoginResult> Handle(LoginCommand req, CancellationToken ct)
    {
        (string Hash, bool Matches)? check = null;
        bool Matches(string hash)
        {
            // The check is slow on purpose, so a new try repeats it only when the password itself was changed.
            if (check?.Hash != hash) check = (hash, hasher.Verify(req.Password, hash));
            return check.Value.Matches;
        }

        for (var tries = 0; tries < MaxTries; tries++)
        {
            // Start from the stored row every time: the other sign-in may have locked the account or used up an attempt.
            try { return await TryLoginAsync(req, Matches, ct); }
            catch (DbUpdateConcurrencyException) { db.ClearChangeTracker(); }
        }
        // Says nothing about the password, so an attempt that could not be counted gives nothing away.
        throw new TooManyRequestsException("Too many sign-ins for this account at the same time. Please try again.");
    }

    private async Task<LoginResult> TryLoginAsync(LoginCommand req, Func<string, bool> matches, CancellationToken ct)
    {
        var now = clock.UtcNow;

        var employee = await db.Staff
            .FirstOrDefaultAsync(e => e.StaffId == req.StaffId.Trim().ToUpperInvariant() && e.IsActive, ct)
            ?? throw new UnauthorizedAccessException("Invalid credentials.");

        // Brute-force lockout: a locked account is refused outright, before any password check,
        // so attackers can't keep probing. Returns 429 so the client can show "try again later".
        if (employee.IsLockedOut(now))
            throw new TooManyRequestsException(
                "Account temporarily locked after too many failed attempts. Please try again later.");

        if (!matches(employee.PasswordHash))
        {
            // Count the failure and persist it. If this attempt crossed the threshold, surface the
            // lockout message (429) instead of the generic 401 so the user understands the cooldown.
            var justLocked = employee.RegisterFailedLogin(
                now, AppConstants.Lockout.MaxFailedAttempts, AppConstants.Lockout.Duration);
            await db.SaveChangesAsync(ct);

            if (justLocked)
                throw new TooManyRequestsException(
                    "Account temporarily locked after too many failed attempts. Please try again later.");
            throw new UnauthorizedAccessException("Invalid credentials.");
        }

        // Successful auth — clear any accumulated failed-attempt state and issue tokens.
        employee.RegisterSuccessfulLogin();
        var access  = tokens.GenerateAccessToken(employee);
        var refresh = tokens.GenerateRefreshToken();
        employee.SetRefreshToken(refresh, now.AddDays(30));
        await db.SaveChangesAsync(ct);

        return new LoginResult(access, refresh, 1800,   // ~access-token lifetime (30 min); FE refreshes reactively on 401
            UserDtoFactory.From(employee));
    }
}

/// <summary>Builds the login/refresh <see cref="UserDto"/> from a loaded Staff (with RoleEntries +
/// the AutoInclude'd Role nav). Keeps <c>Roles</c> as role NAMES for the FE auth-tier logic.</summary>
public static class UserDtoFactory
{
    public static UserDto From(HRNexus.Domain.Entities.Staff employee) =>
        new(employee.Id, employee.StaffId, employee.FullName, employee.Email,
            employee.Roles.ToList(), employee.MustChangePassword);
}
