using System.Security.Cryptography;
using HRNexus.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Infrastructure.Persistence;

/// <summary>
/// Stops a start with an encryption key that is not the one this database was encrypted with. Without this the API would start, fail
/// on the old records and write new ones under the second key, leaving a database that no single key can read.
/// </summary>
public static class EncryptionKeyCheck
{
    public static async Task EnsureItReadsTheDatabaseAsync(AppDbContext db, IFieldEncryptor encryptor, CancellationToken ct = default)
    {
        // One encrypted value: of people still here first, else of deleted ones, else pay data. Every other encrypted table (repayments,
        // payslips, items and adjustments of a run) comes with a payroll line. Rows from before encryption have no marker and are skipped.
        var stored = await db.Database.SqlQueryRaw<string>(
            """
            SELECT v AS "Value" FROM (
                SELECT CASE WHEN s."IsDeleted" THEN 4 ELSE 1 END AS source, s."CreatedAt" AS at, p.v FROM "Staff" s
                    CROSS JOIN LATERAL (VALUES (s."IcNo"), (s."PassportNo"), (s."PhoneNumber"), (s."DateOfBirth")) AS p(v)
                UNION ALL
                SELECT 2, "CreatedAt", "BasicSalary" FROM "SalaryProfiles"
                UNION ALL
                SELECT 3, "CreatedAt", "Amount" FROM "PayItems"
                UNION ALL
                SELECT 3, now(), "Gross" FROM "PayrollRunLines"
            ) AS x WHERE v LIKE 'enc1:%' ORDER BY source, at LIMIT 1
            """).ToListAsync(ct);
        if (stored.Count == 0) return;

        try
        {
            encryptor.Decrypt(stored[0]);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                "PII_ENCRYPTION_KEY is not the key this database was encrypted with, so the start was stopped. Put the earlier key back " +
                "(Pii__Key when the API runs without Docker). A database on your own computer that never had a key of its own was made with a " +
                "public default: the one in docker-compose.yml if it was first used through Docker (remove PII_ENCRYPTION_KEY and set " +
                "ALLOW_PUBLIC_ENCRYPTION_KEY=true), the one in appsettings.json if it was first used with dotnet run.", ex);
        }
    }
}
