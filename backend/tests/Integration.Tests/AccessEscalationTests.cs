using System.Net;
using System.Net.Http.Json;
using HRNexus.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;
using P = HRNexus.Domain.Constants.AppConstants.Permissions;

namespace HRNexus.Integration.Tests;

/// <summary>
/// Attacks on the access rules through the real API. WHY: payroll keeps the person who prepares a run apart from the one who approves it,
/// and that only holds if someone who may manage staff cannot hand themselves, or an account they control, the access they lack.
/// </summary>
[Collection("postgres")]
public class AccessEscalationTests(PostgresFixture fx) : IAsyncLifetime
{
    private const string Password = "Test@1234";
    private static int _ip;
    private TestApiFactory _factory = default!;

    public Task InitializeAsync() { _factory = new TestApiFactory(fx.ConnectionString); return Task.CompletedTask; }
    public Task DisposeAsync()    { _factory.Dispose(); return Task.CompletedTask; }

    private sealed record Person(Guid Id, string StaffId, Guid RoleId, string RoleName);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private async Task<Person> SeedAsync(params string[] keys)
    {
        await using var db = fx.NewDb();
        var role = E.Role.Create(Code("R"));
        db.Roles.Add(role);
        db.RolePermissions.AddRange(keys.Select(k => E.RolePermission.Create(role.Id, k)));
        var staff = E.Staff.Create(Code("A"), "Access", "Test", null, new PasswordHasher().Hash(Password), [role.Id]);
        db.Staff.Add(staff);
        await db.SaveChangesAsync();
        return new Person(staff.Id, staff.StaffId, role.Id, role.Name);
    }

    private async Task<HttpClient> SignInAsync(string staffId, string password = Password)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Ip", $"10.9.0.{Interlocked.Increment(ref _ip)}");
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/login", new { staffId, password })).StatusCode);
        return client;
    }

    private static object Override(string key, bool granted = true) => new { overrides = new[] { new { permissionKey = key, granted } } };

    private static object NewStaff(string staffId, params Guid[] roles) =>
        new { staffId, firstName = "New", lastName = "Hire", email = (string?)null, password = Password, roles };

    private static object Edit(Person p, params Guid[] roles) =>
        new { staffId = p.StaffId, firstName = "Edited", lastName = "Person", email = (string?)null, roles };

    private async Task<Guid> SystemRoleAsync()
    {
        await using var db = fx.NewDb();
        return await db.Roles.Where(r => r.IsSystem).Select(r => r.Id).SingleAsync();
    }

    private async Task<List<Guid>> RolesOfAsync(Guid id)
    {
        await using var db = fx.NewDb();
        return await db.StaffRoles.Where(r => r.EmployeeId == id).Select(r => r.RoleId).ToListAsync();
    }

    private async Task<E.AuditLog> AuditAsync(string entityId, string action)
    {
        await using var db = fx.NewDb();
        return await db.AuditLogs.SingleAsync(a => a.EntityId == entityId && a.Action == action);
    }

    // ── Attacks by someone who may only manage staff ─────────────────────────

    [Fact]
    public async Task ManagingStaff_DoesNotLetYouSeeOrChangeAnyonesPermissions()
    {
        var attacker = await SeedAsync(P.StaffView, P.StaffManage);
        var other    = await SeedAsync();
        using var client = await SignInAsync(attacker.StaffId);

        foreach (var id in new[] { attacker.Id, other.Id })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/permissions/users/{id}", Override(P.PayrollApprove))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/permissions/users/{id}")).StatusCode);
        }
        await using var db = fx.NewDb();
        Assert.False(await db.StaffPermissionOverrides.AnyAsync(o => o.EmployeeId == attacker.Id || o.EmployeeId == other.Id));
    }

    [Fact]
    public async Task ManagingStaff_DoesNotLetYouHandOutTheAdministratorRole_OnAnyRoute()
    {
        var attacker = await SeedAsync(P.StaffView, P.StaffManage);
        var friend   = await SeedAsync();
        var system   = await SystemRoleAsync();
        using var client = await SignInAsync(attacker.StaffId);

        var staffId = Code("N");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/staff", NewStaff(staffId, system))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/staff/{attacker.Id}", Edit(attacker, attacker.RoleId, system))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/staff/{friend.Id}", Edit(friend, system))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/staff/bulk/roles", new { staffIds = new[] { friend.Id }, roles = new[] { system } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/staff/bulk/roles", new { staffIds = new[] { friend.Id, attacker.Id }, roles = new[] { friend.RoleId } })).StatusCode);

        Assert.Equal([attacker.RoleId], await RolesOfAsync(attacker.Id));
        Assert.Equal([friend.RoleId], await RolesOfAsync(friend.Id));
        await using var db = fx.NewDb();
        Assert.False(await db.Staff.AnyAsync(s => s.StaffId == staffId));
        Assert.Equal("Access", await db.Staff.Where(s => s.Id == friend.Id).Select(s => s.FirstName).SingleAsync());
    }

    [Theory]
    [InlineData("role")]
    [InlineData("override")]
    [InlineData("deactivated")]
    public async Task ManagingStaff_DoesNotLetYouTakeOverAStrongerAccount_ByResettingItsPassword(string how)
    {
        var attacker = await SeedAsync(P.StaffView, P.StaffManage);
        var approver = how == "override" ? await SeedAsync() : await SeedAsync(P.PayrollApprove);
        await using (var db = fx.NewDb())
        {
            if (how == "override") db.StaffPermissionOverrides.Add(E.StaffPermissionOverride.Create(approver.Id, P.PayrollApprove, true));
            // Deactivated accounts count as well: the same person could reset the password and then activate the account.
            if (how == "deactivated") (await db.Staff.SingleAsync(s => s.Id == approver.Id)).Deactivate();
            await db.SaveChangesAsync();
        }
        using var client = await SignInAsync(attacker.StaffId);

        var res = await client.PostAsJsonAsync($"/api/staff/{approver.Id}/reset-password", new { newPassword = "Taken@1234" });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        await using var after = fx.NewDb();
        Assert.True(new PasswordHasher().Verify(Password, await after.Staff.Where(s => s.Id == approver.Id).Select(s => s.PasswordHash).SingleAsync()));
    }

    // ── Attacks by someone who may manage roles but not payroll ──────────────

    [Fact]
    public async Task ManagingRoles_DoesNotLetYouHandOutWhatYouDoNotHold_NorChangeYourOwnPermissions()
    {
        var attacker = await SeedAsync(P.StaffView, P.StaffManage, P.RolesManage);
        var friend   = await SeedAsync();
        using var client = await SignInAsync(attacker.StaffId);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/permissions/users/{friend.Id}", Override(P.PayrollApprove))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/permissions/users/{attacker.Id}", Override(P.StaffView))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync($"/api/permissions/roles/{friend.RoleName}", new { permissions = new[] { P.PayrollApprove } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync($"/api/permissions/roles/{attacker.RoleName}", new { permissions = new[] { P.StaffManage, P.RolesManage, P.PayrollApprove } })).StatusCode);

        await using var db = fx.NewDb();
        Assert.False(await db.StaffPermissionOverrides.AnyAsync(o => o.EmployeeId == friend.Id || o.EmployeeId == attacker.Id));
        Assert.False(await db.RolePermissions.AnyAsync(r => r.RoleId == friend.RoleId));
        Assert.Equal(3, await db.RolePermissions.CountAsync(r => r.RoleId == attacker.RoleId));
    }

    [Fact]
    public async Task LiftingARevoke_IsHandingOutAccessToo()
    {
        var attacker = await SeedAsync(P.RolesManage);
        var stopped  = await SeedAsync(P.PayrollApprove);
        await using (var db = fx.NewDb())
        {
            db.StaffPermissionOverrides.Add(E.StaffPermissionOverride.Create(stopped.Id, P.PayrollApprove, false));
            await db.SaveChangesAsync();
        }
        using var client = await SignInAsync(attacker.StaffId);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync($"/api/permissions/users/{stopped.Id}", new { overrides = Array.Empty<object>() })).StatusCode);

        await using var after = fx.NewDb();
        Assert.False((await after.StaffPermissionOverrides.SingleAsync(o => o.EmployeeId == stopped.Id)).Granted);
    }

    [Fact]
    public async Task APermissionTakenAwayFromYou_IsNotYoursToGive_EvenIfYourRoleHasIt()
    {
        var attacker = await SeedAsync(P.RolesManage, P.PayrollApprove);
        var friend   = await SeedAsync();
        await using (var db = fx.NewDb())
        {
            db.StaffPermissionOverrides.Add(E.StaffPermissionOverride.Create(attacker.Id, P.PayrollApprove, false));
            await db.SaveChangesAsync();
        }
        using var client = await SignInAsync(attacker.StaffId);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/permissions/users/{friend.Id}", Override(P.PayrollApprove))).StatusCode);
    }

    // ── Ways around the rule ─────────────────────────────────────────────────

    /// <summary>WHY: strip the approver, reset the now ordinary account, wait for an administrator to restore the role: the password is known.</summary>
    [Fact]
    public async Task AStrongerPerson_CannotBeStrippedRenamedSwitchedOffOrDeleted()
    {
        var attacker = await SeedAsync(P.StaffView, P.StaffManage);
        var approver = await SeedAsync(P.PayrollApprove);
        using var client = await SignInAsync(attacker.StaffId);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/staff/{approver.Id}", Edit(approver))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync($"/api/staff/{approver.Id}", Edit(approver with { StaffId = Code("X") }, approver.RoleId))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsync($"/api/staff/{approver.Id}/deactivate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/staff/bulk/deactivate", new { staffIds = new[] { approver.Id } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/staff/{approver.Id}")).StatusCode);

        await using var db = fx.NewDb();
        var saved = await db.Staff.SingleAsync(s => s.Id == approver.Id);
        Assert.True(saved.IsActive);
        Assert.Equal(approver.StaffId, saved.StaffId);
        Assert.Equal([approver.RoleId], await RolesOfAsync(approver.Id));
    }

    [Fact]
    public async Task SwitchingAStrongerAccountBackOn_IsHandingOutItsAccess()
    {
        var attacker = await SeedAsync(P.StaffView, P.StaffManage);
        var former   = await SeedAsync(P.PayrollApprove);
        await using (var db = fx.NewDb())
        {
            (await db.Staff.SingleAsync(s => s.Id == former.Id)).Deactivate();
            await db.SaveChangesAsync();
        }
        using var client = await SignInAsync(attacker.StaffId);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsync($"/api/staff/{former.Id}/activate", null)).StatusCode);

        await using var after = fx.NewDb();
        Assert.False((await after.Staff.SingleAsync(s => s.Id == former.Id)).IsActive);
    }

    /// <summary>WHY: nobody can give back what nobody holds, so taking a permission away from its last holder would lose it for good.</summary>
    [Fact]
    public async Task APermissionYouDoNotHold_IsNotYoursToTakeAway()
    {
        var attacker = await SeedAsync(P.RolesManage);
        var approver = await SeedAsync(P.PayrollApprove);
        using var client = await SignInAsync(attacker.StaffId);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync($"/api/permissions/users/{approver.Id}", Override(P.PayrollApprove, granted: false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync($"/api/permissions/roles/{approver.RoleName}", new { permissions = Array.Empty<string>() })).StatusCode);

        await using var db = fx.NewDb();
        Assert.True(await db.RolePermissions.AnyAsync(r => r.RoleId == approver.RoleId));
        Assert.False(await db.StaffPermissionOverrides.AnyAsync(o => o.EmployeeId == approver.Id));
    }

    /// <summary>WHY: a permission lent to one person could be written into their own role, and would stay after the loan ends.</summary>
    [Fact]
    public async Task YouCannotChangeYourOwnAccess_ThroughYourRoles_EvenWithinWhatYouHold()
    {
        var me    = await SeedAsync(P.StaffView, P.StaffManage, P.RolesManage);
        var plain = await SeedAsync();
        await using (var db = fx.NewDb())
        {
            db.StaffPermissionOverrides.Add(E.StaffPermissionOverride.Create(me.Id, P.PayrollApprove, true));
            await db.SaveChangesAsync();
        }
        using var client = await SignInAsync(me.StaffId);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/permissions/roles/{me.RoleName}",
            new { permissions = new[] { P.StaffView, P.StaffManage, P.RolesManage, P.PayrollApprove } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/staff/{me.Id}", Edit(me, me.RoleId, plain.RoleId))).StatusCode);
    }

    /// <summary>WHY: the permission cache lives five minutes; a person let go must not use them to make themselves a new account.</summary>
    [Theory]
    [InlineData("deactivate")]
    [InlineData("bulk-deactivate")]
    [InlineData("delete")]
    [InlineData("roles")]
    public async Task AccessTakenAway_StopsAtOnce(string how)
    {
        var fired = await SeedAsync(P.StaffView, P.StaffManage);
        var plain = await SeedAsync();
        using var client = await SignInAsync(fired.StaffId);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/staff", NewStaff(Code("N"), plain.RoleId))).StatusCode);   // now cached
        using var admin = await SignInAsync("HRADMIN", PostgresFixture.AdminPassword);

        var res = how switch
        {
            "deactivate"      => await admin.PatchAsync($"/api/staff/{fired.Id}/deactivate", null),
            "bulk-deactivate" => await admin.PostAsJsonAsync("/api/staff/bulk/deactivate", new { staffIds = new[] { fired.Id } }),
            "delete"          => await admin.DeleteAsync($"/api/staff/{fired.Id}"),
            _                 => await admin.PutAsJsonAsync($"/api/staff/{fired.Id}", Edit(fired, plain.RoleId)),
        };
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/staff", NewStaff(Code("N")))).StatusCode);
    }

    // ── What must keep working, and is recorded ──────────────────────────────

    [Fact]
    public async Task EverydayStaffWork_StillWorks_AndRoleChangesAndResetsAreRecorded()
    {
        var hr       = await SeedAsync(P.StaffView, P.StaffManage);
        var employee = await SeedAsync();
        var stronger = await SeedAsync(P.PayrollApprove);
        var plain    = await SeedAsync();
        using var client = await SignInAsync(hr.StaffId);

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/staff", NewStaff(Code("N"), plain.RoleId))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/staff/{employee.Id}", Edit(employee, plain.RoleId))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"/api/staff/{employee.Id}/reset-password", new { newPassword = "Fresh@1234" })).StatusCode);
        // Their name and phone can be corrected as long as the roles stay as they are, also for oneself and for someone with more access.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/staff/{stronger.Id}", Edit(stronger, stronger.RoleId))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/staff/{hr.Id}", Edit(hr, hr.RoleId))).StatusCode);

        var roles = await AuditAsync(employee.Id.ToString(), "RolesChanged");
        Assert.Equal(hr.Id, roles.PerformedById);
        Assert.Equal($"+{plain.RoleName} -{employee.RoleName}", roles.Changes);
        var reset = await AuditAsync(employee.Id.ToString(), "PasswordReset");
        Assert.Equal(hr.Id, reset.PerformedById);
        Assert.Null(reset.Changes);
        await using var db = fx.NewDb();
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == stronger.Id.ToString() && a.Action == "RolesChanged"));
    }

    [Fact]
    public async Task TheAdministrator_CanStillGiveAnyPermissionToOthers_AndItIsRecorded()
    {
        var employee = await SeedAsync();
        using var admin = await SignInAsync("HRADMIN", PostgresFixture.AdminPassword);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/permissions/users/{employee.Id}", Override(P.PayrollApprove))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.PutAsJsonAsync($"/api/permissions/roles/{employee.RoleName}", new { permissions = new[] { P.PayrollView } })).StatusCode);

        Assert.Equal($"{P.PayrollApprove}: by role -> granted", (await AuditAsync(employee.Id.ToString(), "PermissionsChanged")).Changes);
        Assert.Equal($"{employee.RoleName}: +{P.PayrollView}", (await AuditAsync(employee.RoleId.ToString(), "PermissionsChanged")).Changes);
    }

    [Fact]
    public async Task HiringBulkRolesAndSwitchingAccountsOnAndOff_AreRecordedByName()
    {
        var plain    = await SeedAsync();
        var employee = await SeedAsync();
        using var admin = await SignInAsync("HRADMIN", PostgresFixture.AdminPassword);

        var code = Code("N");
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/staff", NewStaff(code, plain.RoleId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PostAsJsonAsync("/api/staff/bulk/roles", new { staffIds = new[] { employee.Id, plain.Id }, roles = new[] { plain.RoleId } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PatchAsync($"/api/staff/{employee.Id}/deactivate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PatchAsync($"/api/staff/{employee.Id}/activate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/staff/{employee.Id}")).StatusCode);

        await using var db = fx.NewDb();
        var hired = await db.Staff.Where(s => s.StaffId == code).Select(s => s.Id).SingleAsync();
        Assert.Equal($"StaffId={code} +{plain.RoleName}", (await AuditAsync(hired.ToString(), "Created")).Changes);
        Assert.Equal($"+{plain.RoleName}", (await AuditAsync(employee.Id.ToString(), "BulkAssignRoles")).Changes);
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == plain.Id.ToString() && a.Action == "BulkAssignRoles"));   // gained nothing
        foreach (var action in new[] { "Deactivated", "Activated", "Deleted" })
            Assert.Equal($"StaffId={employee.StaffId}", (await AuditAsync(employee.Id.ToString(), action)).Changes);
    }

    [Fact]
    public async Task APasswordRequest_GoesToSomeoneWhoCanActuallyResetIt()
    {
        var hr       = await SeedAsync(P.StaffView, P.StaffManage);
        var approver = await SeedAsync(P.PayrollApprove);
        var employee = await SeedAsync();
        using var anyone = _factory.CreateClient();
        anyone.DefaultRequestHeaders.Add("X-Test-Ip", $"10.9.0.{Interlocked.Increment(ref _ip)}");

        foreach (var p in new[] { approver, employee })
            Assert.True((await anyone.PostAsJsonAsync("/api/auth/forgot-password", new { staffId = p.StaffId })).IsSuccessStatusCode);

        await using var db = fx.NewDb();
        var told = await db.Notifications.Where(n => n.EmployeeId == hr.Id).Select(n => n.RelatedId).ToListAsync();
        Assert.Equal([employee.Id.ToString()], told);
        Assert.True(await db.Notifications.AnyAsync(n => n.RelatedId == approver.Id.ToString()));   // the administrator is told
    }
}
