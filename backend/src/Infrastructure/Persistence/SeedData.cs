using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using HRNexus.Domain.Payroll;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Infrastructure.Persistence;

public static class SeedData
{
    /// <summary>
    /// The name given to the first administrator role when a database has none. It is only a name: nothing
    /// looks the role up by it afterwards (the role is found by its <c>IsSystem</c> flag), so it can be renamed.
    /// </summary>
    public const string BootstrapRoleName = "ADMINISTRATOR";

    public static void Seed(ModelBuilder mb)
    {
        // Reference data is seeded at runtime via SeedDemoUsersAsync to avoid
        // EF Core HasData migration pain when an entity changes.
    }

    /// <summary>
    /// The first administrator can do everything, so this account needs more than the everyday password rule. It also refuses
    /// Admin@1234, the password older versions created, which anyone can read in this public repository.
    /// </summary>
    private const int FirstAdminPasswordMinLength = 12;

    private static string RequireFirstAdminPassword(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < FirstAdminPasswordMinLength)
            throw new InvalidOperationException(
                "This database is empty, so the first administrator (HRADMIN) has to be created. Set FIRST_ADMIN_PASSWORD in .env " +
                $"(FirstAdmin__Password in the environment when the API runs without Docker) to a password of your own, at least {FirstAdminPasswordMinLength} characters, and start again.");
        return password;
    }

    /// <summary>Runs at every start. <paramref name="firstAdminPassword"/> is used only while the database is empty; it is ignored, and not needed, afterwards.</summary>
    public static async Task SeedDemoUsersAsync(AppDbContext db,
        HRNexus.Application.Common.Interfaces.IPasswordHasher hasher, string? firstAdminPassword)
    {
        // Checked before anything is written, so a refused first start leaves the database as empty as it was. Deleted accounts
        // count too: a deleted or renamed HRADMIN is never created again.
        var newAdminPassword = await db.Staff.IgnoreQueryFilters().AnyAsync() ? null : RequireFirstAdminPassword(firstAdminPassword);

        // The first administrator role: the one role flagged IsSystem. If a database has several (older data),
        // the oldest wins. If none is flagged, an existing role already called ADMINISTRATOR is flagged
        // (never inserted twice: the name is unique), otherwise the role is created.
        var bootstrap = await db.Roles.Where(r => r.IsSystem)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Name).FirstOrDefaultAsync();
        if (bootstrap is null)
        {
            bootstrap = await db.Roles.FirstOrDefaultAsync(r => r.Name == BootstrapRoleName);
            if (bootstrap is null)
            {
                bootstrap = Role.Create(BootstrapRoleName, isSystem: true);
                db.Roles.Add(bootstrap);
            }
            else
            {
                bootstrap.MarkSystem();
            }
        }
        // Save so a newly created role has its id before permissions and the account reference it.
        await db.SaveChangesAsync();

        // It always holds EVERY permission (the roles page does not let anyone edit it), and a permission added
        // to the catalog later is granted here at the next start, so the first administrator is never locked out.
        var held = await db.RolePermissions.Where(rp => rp.RoleId == bootstrap.Id)
            .Select(rp => rp.PermissionKey).ToListAsync();
        foreach (var key in AppConstants.Permissions.All.Except(held))
            db.RolePermissions.Add(RolePermission.Create(bootstrap.Id, key));

        if (newAdminPassword is not null)
        {
            var admin = Staff.Create(
                "HRADMIN", "HR", "Admin", "admin@hrnexus.com",
                hasher.Hash(newAdminPassword),
                new List<Guid> { bootstrap.Id },
                null, null, null, null);
            admin.SetHidden(true);   // the set-up account is not one of the staff
            db.Staff.Add(admin);
        }

        // Statutory rate rows (PRD 6.2), unverified. Insert-if-missing, never HasData: a row's Verified flag is
        // flipped at runtime and must not drift from the model snapshot, and a verified row is never overwritten.
        foreach (var row in StatutoryRateSeed.Rows())
            if (!await db.StatutoryRateTables.AnyAsync(t => t.Scheme == row.Scheme && t.CitizenshipClass == row.CitizenshipClass
                                                          && t.AgeFrom == row.AgeFrom && t.EffectiveFrom == row.EffectiveFrom))
                db.StatutoryRateTables.Add(row);

        await db.SaveChangesAsync();
    }
}
