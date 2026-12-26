using HRNexus.Application.Auth.Commands;
using HRNexus.Application.Common;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Payroll.Commands;
using HRNexus.Application.Payroll.Commands.Run;
using HRNexus.Application.Staff.Commands;
using HRNexus.Application.Tests.Infrastructure;
using HRNexus.Domain.Constants;
using HRNexus.Infrastructure.Auth;
using HRNexus.Infrastructure.Persistence;
using HRNexus.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Integration.Tests;

/// <summary>
/// Sign-ins and staff changes write the same row. WHY: anyone can type a wrong password for anyone, so a failed attempt landing
/// between another command's read and its save must not make that command fail; and a sign-in must never win against a lock or a
/// password reset that was saved while it was checking the old row. The clash is forced on the first save, so nothing depends on timing.
/// </summary>
[Collection("postgres")]
public class StaffRowConflictTests(PostgresFixture fx)
{
    private const string Password = "Correct@123";
    private static readonly PasswordHasher Hasher = new();

    /// <summary>Runs <paramref name="meanwhile"/> once, just before a save (the first by default): after the command has read its row.</summary>
    private sealed class JustBeforeSave(Func<Task> meanwhile, int save = 1) : SaveChangesInterceptor
    {
        private int _saves;
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (++_saves == save)
            {
                Ran = true;
                await meanwhile();
            }
            return result;
        }
    }

    private sealed class Tokens : ITokenService
    {
        public string GenerateAccessToken(E.Staff employee) => "access";
        public string GenerateRefreshToken() => Guid.NewGuid().ToString("N");
        public Guid? ValidateAccessToken(string token) => null;
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow => DateTime.UtcNow;
        public DateOnly TodayUtc => DateOnly.FromDateTime(UtcNow);
        public TimeZoneInfo VenueTimeZone => TimeZoneInfo.Utc;
        public DateTime LocalNow => UtcNow;
    }

    private async Task<E.Staff> SeedAsync(string? refreshToken = null)
    {
        await using var db = fx.NewDb();
        var role = E.Role.Create("R" + Guid.NewGuid().ToString("N")[..12]);
        db.Roles.Add(role);
        db.RolePermissions.Add(E.RolePermission.Create(role.Id, AppConstants.Permissions.PayrollManage));
        var code = "C" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var staff = E.Staff.Create(code, "Row", "Conflict", $"{code}@t.com", Hasher.Hash(Password), [role.Id]);
        if (refreshToken != null) staff.SetRefreshToken(refreshToken, DateTime.UtcNow.AddDays(1));
        db.Staff.Add(staff);
        await db.SaveChangesAsync();
        return staff;
    }

    private async Task ChangeAsync(Guid id, Action<E.Staff> change)
    {
        await using var db = fx.NewDb();
        change(await db.Staff.SingleAsync(s => s.Id == id));
        await db.SaveChangesAsync();
    }

    private Task WrongPasswordAsync(Guid id) =>
        ChangeAsync(id, s => s.RegisterFailedLogin(DateTime.UtcNow, AppConstants.Lockout.MaxFailedAttempts, AppConstants.Lockout.Duration));

    private static LoginCommandHandler Login(AppDbContext db) => new(db, Hasher, new Tokens(), new Clock());

    [Theory]
    [InlineData("reset")]
    [InlineData("deactivate")]
    [InlineData("activate")]
    [InlineData("bulk-deactivate")]
    [InlineData("update")]
    [InlineData("profile")]
    [InlineData("hide")]
    [InlineData("employment")]
    [InlineData("delete")]
    [InlineData("logout")]
    public async Task AWrongPasswordTypedMeanwhile_DoesNotStopTheChange(string command)
    {
        var token = Guid.NewGuid().ToString("N");
        var seeded = await SeedAsync(token);
        var id = seeded.Id;
        if (command == "activate") await ChangeAsync(id, s => s.Deactivate());
        var clash = new JustBeforeSave(() => WrongPasswordAsync(id));
        await using var db = fx.NewDb(clash);
        var audit = new AuditService(db, new NoUser());
        var ct = CancellationToken.None;

        switch (command)
        {
            case "reset": await new AdminResetPasswordCommandHandler(db, Hasher, new NoCeiling(), audit).Handle(new(id, "Changed@123"), ct); break;
            case "deactivate": await new DeactivateStaffCommandHandler(db, new NoCeiling(), audit, new NoResolver()).Handle(new(id), ct); break;
            case "activate": await new ActivateStaffCommandHandler(db, new NoCeiling(), audit, new NoResolver()).Handle(new(id), ct); break;
            case "bulk-deactivate": Assert.Equal(1, await new BulkDeactivateStaffCommandHandler(db, audit, new NoCeiling(), new NoResolver()).Handle(new([id]), ct)); break;
            case "update":
                await new UpdateStaffCommandHandler(db, audit, new NoCeiling(), new NoResolver()).Handle(
                    new(id, seeded.StaffId, "Renamed", "Conflict", seeded.Email, seeded.RoleEntries.Select(r => r.RoleId).ToList(), null), ct);
                break;
            case "profile": await new UpdateProfileCommandHandler(db).Handle(new(id, "0123456789"), ct); break;
            case "hide": await new SetStaffHiddenCommandHandler(db).Handle(new(id, true), ct); break;
            case "employment":
                await new SetEmploymentDetailsCommandHandler(db, audit).Handle(
                    new(id, AppConstants.Payroll.PermanentResident, new DateOnly(2026, 1, 5), null, new PayrollActor(id, "Test")), ct);
                break;
            case "delete": await new DeleteStaffCommandHandler(db, new NoCeiling(), audit, new NoResolver()).Handle(new(id), ct); break;
            case "logout": await new LogoutCommandHandler(db).Handle(new(token), ct); break;
        }

        Assert.True(clash.Ran);
        await using var check = fx.NewDb();
        var saved = await check.Staff.SingleOrDefaultAsync(s => s.Id == id);
        Assert.True(command switch
        {
            "reset" => Hasher.Verify("Changed@123", saved!.PasswordHash) && saved.RefreshToken is null,
            "deactivate" or "bulk-deactivate" => !saved!.IsActive && saved.RefreshToken is null,
            "activate" => saved!.IsActive,
            "update" => saved!.FirstName == "Renamed",
            "profile" => saved!.PhoneNumber is not null,
            "hide" => saved!.IsHidden,
            "employment" => saved!.CitizenshipStatus == AppConstants.Payroll.PermanentResident,
            "delete" => saved is null,
            _ => saved!.RefreshToken is null,
        });
        // The failed attempt itself is still counted, not overwritten.
        if (saved is not null) Assert.Equal(1, saved.AccessFailedCount);
    }

    /// <summary>WHY: one clash inside a batch must neither lose people nor report fewer than were deactivated.</summary>
    [Fact]
    public async Task BulkDeactivate_CountsEveryone_WhenOneRowClashes()
    {
        var ids = new List<Guid> { (await SeedAsync()).Id, (await SeedAsync()).Id, (await SeedAsync()).Id };
        // Each person is saved on their own, so before the second save one is already done; clash on someone who is not.
        var doneBefore = 0;
        await using var db = fx.NewDb(new JustBeforeSave(async () =>
        {
            await using var other = fx.NewDb();
            var left = await other.Staff.Where(s => ids.Contains(s.Id) && s.IsActive).Select(s => s.Id).ToListAsync();
            doneBefore = ids.Count - left.Count;
            foreach (var id in left) await WrongPasswordAsync(id);
        }, save: 2));

        var count = await new BulkDeactivateStaffCommandHandler(db, new AuditService(db, new NoUser()), new NoCeiling(), new NoResolver()).Handle(new(ids), CancellationToken.None);

        Assert.Equal(1, doneBefore);
        Assert.Equal(3, count);
        await using var check = fx.NewDb();
        Assert.Equal(0, await check.Staff.CountAsync(s => ids.Contains(s.Id) && s.IsActive));
        var keys = ids.Select(i => i.ToString()).ToList();
        Assert.Equal(3, await check.AuditLogs.CountAsync(a => keys.Contains(a.EntityId) && a.Action == "BulkDeactivate"));
    }

    [Fact]
    public async Task TheRightPassword_IsRefused_WhenTheAccountWasLockedMeanwhile()
    {
        var staff = await SeedAsync();
        await using var db = fx.NewDb(new JustBeforeSave(async () =>
        {
            for (var i = 0; i < AppConstants.Lockout.MaxFailedAttempts; i++) await WrongPasswordAsync(staff.Id);
        }));

        await Assert.ThrowsAsync<TooManyRequestsException>(() => Login(db).Handle(new(staff.StaffId, Password), CancellationToken.None));
    }

    [Fact]
    public async Task TheOldPassword_IsRefused_WhenItWasResetMeanwhile()
    {
        var staff = await SeedAsync();
        await using var db = fx.NewDb(new JustBeforeSave(() => ChangeAsync(staff.Id, s => s.ChangePassword(Hasher.Hash("Changed@123")))));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Login(db).Handle(new(staff.StaffId, Password), CancellationToken.None));

        await using var check = fx.NewDb();
        Assert.Null((await check.Staff.SingleAsync(s => s.Id == staff.Id)).RefreshToken);
    }

    /// <summary>WHY: a session being renewed at the moment of a reset or a deactivation must not get one more working token out of it.</summary>
    [Theory]
    [InlineData("reset")]
    [InlineData("deactivate")]
    public async Task RenewingASession_IsRefused_WhenItWasEndedMeanwhile(string how)
    {
        var token = Guid.NewGuid().ToString("N");
        var staff = await SeedAsync(token);
        await using var db = fx.NewDb(new JustBeforeSave(() => ChangeAsync(staff.Id, s =>
        {
            if (how == "reset") s.SetTemporaryPassword(Hasher.Hash("Changed@123")); else s.Deactivate();
        })));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new RefreshTokenCommandHandler(db, new Tokens()).Handle(new(token), CancellationToken.None));
    }

    /// <summary>WHY: anyone can type a wrong password for anyone; that must not sign the person out.</summary>
    [Fact]
    public async Task RenewingASession_StillWorks_WhenAWrongPasswordIsTypedMeanwhile()
    {
        var token = Guid.NewGuid().ToString("N");
        var staff = await SeedAsync(token);
        await using var db = fx.NewDb(new JustBeforeSave(() => WrongPasswordAsync(staff.Id)));

        var result = await new RefreshTokenCommandHandler(db, new Tokens()).Handle(new(token), CancellationToken.None);

        Assert.Equal(token, result.RefreshToken);
        await using var check = fx.NewDb();
        Assert.Equal(1, (await check.Staff.SingleAsync(s => s.Id == staff.Id)).AccessFailedCount);
    }
}
