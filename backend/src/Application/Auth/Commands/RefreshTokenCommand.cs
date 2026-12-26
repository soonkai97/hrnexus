using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Auth.Commands;

public record RefreshTokenCommand(string RefreshToken) : IRequest<LoginResult>;

public class RefreshTokenCommandHandler(IAppDbContext db, ITokenService tokens)
    : IRequestHandler<RefreshTokenCommand, LoginResult>
{
    // A clash means a sign-in attempt, a reset or a deactivation saved the row first, so look again: a session that was ended
    // meanwhile must not get one more access token.
    public Task<LoginResult> Handle(RefreshTokenCommand req, CancellationToken ct) => StaffRowRetry.RunAsync(db, () => RefreshAsync(req, ct));

    private async Task<LoginResult> RefreshAsync(RefreshTokenCommand req, CancellationToken ct)
    {
        var employee = await db.Staff
            .FirstOrDefaultAsync(e =>
                e.RefreshToken == req.RefreshToken &&
                e.RefreshTokenExpiry > DateTime.UtcNow &&
                e.IsActive, ct)
            ?? throw new UnauthorizedAccessException("Invalid or expired refresh token.");

        var access = tokens.GenerateAccessToken(employee);

        // We deliberately do NOT rotate the refresh token. Rotation (issue-new + invalidate-old)
        // caused spurious logouts: if the rotated cookie response was lost in transit (a dropped
        // mobile request, backgrounded tab, killed app), the client kept the old token while the
        // server had already replaced it — so the next refresh 401'd and forced a re-login. Instead
        // we keep the same refresh token and slide its 30-day expiry, so an actively-used session
        // never expires and a lost response is harmless (the token in the cookie is still valid).
        employee.SetRefreshToken(req.RefreshToken, DateTime.UtcNow.AddDays(30));

        await db.SaveChangesAsync(ct);

        return new LoginResult(access, req.RefreshToken, 30 * 60,
            UserDtoFactory.From(employee));
    }
}
