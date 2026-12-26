using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HRNexus.Api.Middleware;
using HRNexus.Domain.Constants;
using HRNexus.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using E = HRNexus.Domain.Entities;
using P = HRNexus.Domain.Constants.AppConstants.Permissions;

namespace HRNexus.Integration.Tests;

/// <summary>
/// People choose their own password, through the real API. WHY: whoever sets a password for someone knows it, so access given to that
/// person later would also be theirs. A password set by somebody else therefore opens nothing but the page to replace it.
/// </summary>
[Collection("postgres")]
public class OwnPasswordTests(PostgresFixture fx) : IAsyncLifetime
{
    private const string Given = "Given@1234";
    private const string Own   = "Chosen@5678";
    private static int _ip;
    private TestApiFactory _factory = default!;

    public Task InitializeAsync() { _factory = new TestApiFactory(fx.ConnectionString); return Task.CompletedTask; }
    public Task DisposeAsync()    { _factory.Dispose(); return Task.CompletedTask; }

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private HttpClient NewClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Ip", $"10.10.0.{Interlocked.Increment(ref _ip)}");
        return client;
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string staffId, string password) =>
        client.PostAsJsonAsync("/api/auth/login", new { staffId, password });

    private async Task<(HttpClient Client, JsonElement User)> SignInAsync(string staffId, string password)
    {
        var client = NewClient();
        var res = await LoginAsync(client, staffId, password);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (client, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("user"));
    }

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient client, string current, string next) =>
        client.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = current, newPassword = next });

    /// <summary>An account whose holder already chose their password (Given), with these permissions.</summary>
    private async Task<(Guid Id, string StaffId)> SeedAsync(params string[] keys)
    {
        await using var db = fx.NewDb();
        var role = E.Role.Create(Code("R"));
        db.Roles.Add(role);
        db.RolePermissions.AddRange(keys.Select(k => E.RolePermission.Create(role.Id, k)));
        var staff = E.Staff.Create(Code("O"), "Own", "Password", null, new PasswordHasher().Hash(Given), [role.Id]);
        db.Staff.Add(staff);
        await db.SaveChangesAsync();
        return (staff.Id, staff.StaffId);
    }

    private async Task<(Guid Id, string StaffId)> HireAsync()
    {
        var (admin, _) = await SignInAsync("HRADMIN", PostgresFixture.AdminPassword);
        var staffId = Code("H");
        var res = await admin.PostAsJsonAsync("/api/staff",
            new { staffId, firstName = "New", lastName = "Hire", email = (string?)null, password = Given, roles = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid(), staffId);
    }

    private async Task<E.Staff> RowAsync(Guid id)
    {
        await using var db = fx.NewDb();
        return await db.Staff.SingleAsync(s => s.Id == id);
    }

    [Fact]
    public async Task APasswordSetBySomeoneElse_OpensNothing_UntilThePersonChoosesTheirOwn()
    {
        var (id, staffId) = await HireAsync();
        // Whatever is granted later must not open for the one who knows the first password.
        await using (var db = fx.NewDb())
        {
            db.StaffPermissionOverrides.Add(E.StaffPermissionOverride.Create(id, P.PayrollView, true));
            await db.SaveChangesAsync();
        }
        var (client, user) = await SignInAsync(staffId, Given);
        Assert.True(user.GetProperty("mustChangePassword").GetBoolean());

        foreach (var url in new[] { "/api/auth/me", "/api/auth/me/permissions", "/api/payslips/mine", "/api/payroll/runs", "/api/notifications", "/api/company-policy" })
        {
            var res = await client.GetAsync(url);
            Assert.True(res.StatusCode == HttpStatusCode.Forbidden, $"{url}: {res.StatusCode}");
            Assert.Contains("password_change_required", await res.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync("/api/auth/profile", new { phoneNumber = "0123456789" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/hubs/shift/negotiate?negotiateVersion=1", null)).StatusCode);
        // A fresh token is no way round it.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/auth/refresh", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/auth/me")).StatusCode);

        var changed = await ChangeAsync(client, Given, Own);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.False(JsonDocument.Parse(await changed.Content.ReadAsStringAsync()).RootElement.GetProperty("user").GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);   // same session, no second sign-in
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/payroll/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(NewClient(), staffId, Given)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(NewClient(), staffId, Own)).StatusCode);
    }

    [Fact]
    public async Task AfterAReset_TheSameApplies()
    {
        var (id, staffId) = await SeedAsync();
        var (admin, _) = await SignInAsync("HRADMIN", PostgresFixture.AdminPassword);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/staff/{id}/reset-password", new { newPassword = "Reset@1234" })).StatusCode);

        var (client, user) = await SignInAsync(staffId, "Reset@1234");

        Assert.True(user.GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    /// <summary>WHY: someone else may be signed in as this person, with the old password or on a lost phone.</summary>
    [Fact]
    public async Task ChangingIt_EndsEveryOtherSession_AndIsRecordedWithoutThePassword()
    {
        var (id, staffId) = await SeedAsync();
        var (phone, _)  = await SignInAsync(staffId, Given);
        var (laptop, _) = await SignInAsync(staffId, Given);

        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(laptop, Given, Own)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.PostAsync("/api/auth/refresh", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await laptop.PostAsync("/api/auth/refresh", null)).StatusCode);
        await using var db = fx.NewDb();
        var row = await db.AuditLogs.SingleAsync(a => a.EntityId == id.ToString() && a.Action == "PasswordChanged");
        Assert.Equal(id, row.PerformedById);
        Assert.Null(row.Changes);
    }

    [Theory]
    [InlineData("Wrong@1234", Own)]      // the current password is not right
    [InlineData(Given, "short")]         // too short
    [InlineData(Given, Given)]           // the one somebody else knows
    [InlineData(Given, "")]
    public async Task ARefusedChange_KeepsTheOldPassword(string current, string next)
    {
        var (id, staffId) = await HireAsync();
        var (client, _) = await SignInAsync(staffId, Given);

        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeAsync(client, current, next)).StatusCode);

        var row = await RowAsync(id);
        Assert.True(new PasswordHasher().Verify(Given, row.PasswordHash));
        Assert.True(row.MustChangePassword);
    }

    /// <summary>WHY: with a borrowed session, this page would otherwise be a way to guess the password without the sign-in lock.</summary>
    [Fact]
    public async Task GuessingTheCurrentPassword_LocksTheAccount_LikeGuessingAtSignIn()
    {
        var (id, staffId) = await SeedAsync();
        var (client, _) = await SignInAsync(staffId, Given);

        for (var i = 1; i < AppConstants.Lockout.MaxFailedAttempts; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await ChangeAsync(client, $"Guess@{i}", Own)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await ChangeAsync(client, "Guess@last", Own)).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await ChangeAsync(client, Given, Own)).StatusCode);   // also with the right one
        Assert.True((await RowAsync(id)).IsLockedOut(DateTime.UtcNow));
    }

    [Fact]
    public async Task WithoutASession_NothingCanBeChanged() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangeAsync(NewClient(), Given, Own)).StatusCode);

    [Fact]
    public async Task SomeoneWhoChoseTheirOwnPassword_IsNotAsked()
    {
        var (_, staffId) = await SeedAsync();
        var (client, user) = await SignInAsync(staffId, Given);

        Assert.False(user.GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    /// <summary>WHY: a borrowed administrator session must not become the account's owner without knowing the password.</summary>
    [Fact]
    public async Task ResettingYourself_IsNoWayRoundTheCurrentPassword()
    {
        var (id, staffId) = await SeedAsync(P.StaffView, P.StaffManage);
        var (client, _) = await SignInAsync(staffId, Given);

        var res = await client.PostAsJsonAsync($"/api/staff/{id}/reset-password", new { newPassword = Own });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.True(new PasswordHasher().Verify(Given, (await RowAsync(id)).PasswordHash));
    }

    /// <summary>WHY: each further endpoint that accepts a password somebody else knows is a way in for them.</summary>
    [Fact]
    public void OnlyChoosingAPassword_WorksWithATemporaryOne()
    {
        var open = typeof(Program).Assembly.GetTypes().SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttributes(typeof(AllowTemporaryPasswordAttribute), false).Length > 0)
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}");

        Assert.Equal(["AuthController.ChangePassword"], open);
    }

    /// <summary>
    /// WHY: until this feature nobody could choose a password, so existing ones are known to whoever set them. Their holders are signed
    /// out too, or an open page would start being refused. Whoever chose their own already is left alone.
    /// </summary>
    [Fact]
    public async Task ExistingAccounts_AreAskedOnce_UnlessTheyAlreadyChose()
    {
        await using var db = fx.NewDbOn($"ask_{Guid.NewGuid():N}");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261226090921_StaffMustChangePassword");
        var known = E.Staff.Create("KNOWN", "Known", "Password", null, "hash", []);
        var chosen = E.Staff.Create("CHOSEN", "Own", "Password", null, "hash", []);
        foreach (var s in new[] { known, chosen }) s.SetRefreshToken($"token-{s.StaffId}", DateTime.UtcNow.AddDays(30));
        db.Staff.AddRange(known, chosen);
        db.AuditLogs.Add(E.AuditLog.Create("Staff", chosen.Id.ToString(), "PasswordChanged", null, "Own Password"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync();

        var after = await db.Staff.OrderBy(s => s.StaffId).Select(s => new { s.StaffId, s.MustChangePassword, s.RefreshToken }).ToListAsync();
        Assert.Equal([new { StaffId = "CHOSEN", MustChangePassword = false, RefreshToken = (string?)"token-CHOSEN" },
                      new { StaffId = "KNOWN", MustChangePassword = true, RefreshToken = (string?)null }], after);
    }
}
