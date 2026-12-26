using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Domain.Constants;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Auth.Commands;

/// <summary>A person chooses their own password. Their other sessions end when their access token runs out (30 minutes at most); this one goes on with new tokens.</summary>
public record ChangePasswordCommand(Guid UserId, string CurrentPassword, string NewPassword) : IRequest<LoginResult>;

public class ChangePasswordCommandHandler(
    IAppDbContext db, IPasswordHasher hasher, ITokenService tokens, IDateTimeProvider clock, IAuditService audit)
    : IRequestHandler<ChangePasswordCommand, LoginResult>
{
    public async Task<LoginResult> Handle(ChangePasswordCommand req, CancellationToken ct)
    {
        PasswordPolicy.Validate(req.NewPassword);
        if (req.NewPassword == req.CurrentPassword)
            throw new ArgumentException("Choose a password that is different from the current one.");
        return await StaffRowRetry.RunAsync(db, () => ChangeAsync(req, ct));
    }

    private async Task<LoginResult> ChangeAsync(ChangePasswordCommand req, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var person = await db.Staff.FirstOrDefaultAsync(s => s.Id == req.UserId && s.IsActive, ct)
            ?? throw new UnauthorizedAccessException("Please sign in again.");

        // Counted and locked exactly like a sign-in, or a borrowed session could guess the password here without limit.
        if (person.IsLockedOut(now)) throw Locked();
        if (!hasher.Verify(req.CurrentPassword ?? "", person.PasswordHash))
        {
            var justLocked = person.RegisterFailedLogin(now, AppConstants.Lockout.MaxFailedAttempts, AppConstants.Lockout.Duration);
            await db.SaveChangesAsync(ct);
            throw justLocked ? Locked() : new ArgumentException("Your current password is not correct.");
        }

        person.ChangePassword(hasher.Hash(req.NewPassword));
        var refresh = tokens.GenerateRefreshToken();
        person.SetRefreshToken(refresh, now.AddDays(30));
        await audit.LogAsync("Staff", person.Id.ToString(), "PasswordChanged", null, person.FullName, null, ct);   // saves the new password too
        await db.SaveChangesAsync(ct);

        return new LoginResult(tokens.GenerateAccessToken(person), refresh, 1800, UserDtoFactory.From(person));
    }

    private static TooManyRequestsException Locked() =>
        new("Account temporarily locked after too many failed attempts. Please try again later.");
}
