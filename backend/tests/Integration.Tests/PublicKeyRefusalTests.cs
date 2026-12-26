using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using HRNexus.Application.Common.Interfaces;
using HRNexus.Infrastructure.Auth;
using HRNexus.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Integration.Tests;

/// <summary>
/// WHY: with a signing key that anyone can read in this public repository, nobody needs a password: they write themselves an
/// administrator's token. So a server does not start with one, unless it is a developer's own machine that says so.
/// </summary>
[Collection("postgres")]
public class PublicKeyRefusalTests(PostgresFixture fx)
{
    private const string PublicJwtKey = "HRNexus_Dev_Secret_Change_In_Production_Min32Chars";
    private const string PublicPiiKey = "HRNexus_Dev_PII_Key_Change_In_Production_32c";
    private const string OwnJwtKey = "Integration-own-signing-key-0123456789-abcdef";
    private const string OwnPiiKey = "Integration_Test_PII_Key_0123456789_abcdefXYZ";   // the one the fixture encrypts with

    private WebApplicationFactory<Program> Server(string jwtKey, string piiKey, bool allowPublicEncryptionKey = false, string environment = "Production", string? database = null) =>
        new TestApiFactory(database ?? fx.ConnectionString).WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            b.UseSetting("Jwt:Key", jwtKey);
            b.UseSetting("Pii:Key", piiKey);
            b.UseSetting("Jwt:Issuer", "hrnexus");
            b.UseSetting("Jwt:Audience", "hrnexus-clients");
            b.UseSetting("Security:AllowPublicEncryptionKey", allowPublicEncryptionKey ? "true" : "false");
            b.UseSetting("FirstAdmin:Password", PostgresFixture.AdminPassword);
        });

    [Theory]
    [InlineData(PublicJwtKey, OwnPiiKey, false, "JWT_SECRET")]
    [InlineData(PublicJwtKey, OwnPiiKey, true, "JWT_SECRET")]   // the opt-in is for the encryption key only
    [InlineData("too-short", OwnPiiKey, false, "JWT_SECRET")]
    [InlineData(" ", OwnPiiKey, false, "JWT_SECRET")]
    [InlineData(OwnJwtKey, PublicPiiKey, false, "PII_ENCRYPTION_KEY")]
    [InlineData(OwnJwtKey, "short-key", false, "PII_ENCRYPTION_KEY")]
    [InlineData(OwnJwtKey, " ", true, "PII_ENCRYPTION_KEY")]
    public async Task A_server_does_not_start_with_a_missing_public_or_short_key(string jwtKey, string piiKey, bool allowPublic, string names)
    {
        await using var server = Server(jwtKey, piiKey, allowPublic);

        var ex = Assert.ThrowsAny<Exception>(() => server.CreateClient());

        Assert.Contains(names, ex.ToString());
        foreach (var key in new[] { jwtKey, piiKey }.Where(k => !string.IsNullOrWhiteSpace(k))) Assert.DoesNotContain(key, ex.ToString());
    }

    /// <summary>WHY: replacing the encryption key of a database in use makes its data unreadable, so the message must not simply say "set a new one".</summary>
    [Fact]
    public async Task The_encryption_key_message_warns_about_a_database_that_already_has_data()
    {
        await using var server = Server(OwnJwtKey, PublicPiiKey);

        var ex = Assert.ThrowsAny<Exception>(() => server.CreateClient());

        Assert.Contains("unreadable", ex.ToString());
    }

    [Fact]
    public async Task A_server_starts_with_its_own_keys_and_a_developer_with_public_ones()
    {
        await using var own = Server(OwnJwtKey, OwnPiiKey);
        Assert.Equal(HttpStatusCode.OK, (await own.CreateClient().GetAsync("/health")).StatusCode);

        await using var development = Server(PublicJwtKey, OwnPiiKey, environment: "Development");
        Assert.Equal(HttpStatusCode.OK, (await development.CreateClient().GetAsync("/health")).StatusCode);
    }

    /// <summary>
    /// WHY: a fresh key on a database in use would start, fail to read the old records and write new ones under the second key. A local
    /// database made with the public key must keep working through the opt-in, and stop before anything is written with any other key.
    /// </summary>
    [Fact]
    public async Task A_database_is_only_opened_with_the_key_it_was_encrypted_with()
    {
        // EF keeps the key of the first server in a test process; make sure that is the one all other tests use.
        await using (var usual = Server(OwnJwtKey, OwnPiiKey)) usual.CreateClient();

        var database = fx.NewDbOn($"key_{Guid.NewGuid():N}").Database.GetConnectionString()!;
        await using (var first = Server(OwnJwtKey, PublicPiiKey, allowPublicEncryptionKey: true, database: database))
        {
            first.CreateClient();
            await using var scope = first.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Encrypted explicitly: EF keeps the key of the first server in this test process, a real server is a process of its own.
            var icNo = scope.ServiceProvider.GetRequiredService<IFieldEncryptor>().Encrypt("900615-10-5523")!;
            await db.Database.ExecuteSqlAsync($"""UPDATE "Staff" SET "IcNo" = {icNo}""");
        }

        await using (var otherKey = Server(OwnJwtKey, OwnPiiKey, database: database))
        {
            var ex = Assert.ThrowsAny<Exception>(() => otherKey.CreateClient());
            Assert.Contains("PII_ENCRYPTION_KEY is not the key", ex.ToString());
        }

        await using var again = Server(OwnJwtKey, PublicPiiKey, allowPublicEncryptionKey: true, database: database);
        Assert.Equal(HttpStatusCode.OK, (await again.CreateClient().GetAsync("/health")).StatusCode);
    }

    private static FieldEncryptor With(string key) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Pii:Key"] = key }).Build());

    private async Task<AppDbContext> DatabaseWithAsync(params E.Staff[] people)
    {
        var db = fx.NewDbOn($"key_{Guid.NewGuid():N}");
        await db.Database.MigrateAsync();
        db.Staff.AddRange(people);
        await db.SaveChangesAsync();
        return db;
    }

    /// <summary>WHY: records of deleted people are never read, so an older key on them must not stop a server that works.</summary>
    [Fact]
    public async Task The_key_that_reads_the_people_still_here_is_the_right_one()
    {
        var gone = E.Staff.Create("GONE1", "Gone", "Person", "gone1@t.com", "hash", []);
        await using var db = await DatabaseWithAsync(gone, E.Staff.Create("HERE1", "Here", "Person", "here1@t.com", "hash", [], icNo: "900615-10-5523"));
        var old = With(PublicPiiKey).Encrypt("880101-10-5521")!;
        await db.Database.ExecuteSqlAsync($"""UPDATE "Staff" SET "IcNo" = {old}, "IsDeleted" = true WHERE "Id" = {gone.Id}""");

        await EncryptionKeyCheck.EnsureItReadsTheDatabaseAsync(db, With(OwnPiiKey));
        await Assert.ThrowsAsync<InvalidOperationException>(() => EncryptionKeyCheck.EnsureItReadsTheDatabaseAsync(db, With(PublicPiiKey)));
    }

    /// <summary>WHY: a pay item can exist before anyone has personal details or a salary, and a second key would make it unreadable too.</summary>
    [Fact]
    public async Task A_wrong_key_is_noticed_when_only_a_pay_item_is_encrypted_and_an_empty_database_takes_any_key()
    {
        var person = E.Staff.Create("PAYONLY1", "Pay", "Only", "payonly1@t.com", "hash", []);
        await using var db = await DatabaseWithAsync(person);
        await EncryptionKeyCheck.EnsureItReadsTheDatabaseAsync(db, With(PublicPiiKey));

        db.PayItems.Add(E.PayItem.Create(person.Id, E.PayItemKind.Allowance, "Transport", 150m, true, true, 0, new DateOnly(2026, 1, 1), null, "admin"));
        await db.SaveChangesAsync();

        await EncryptionKeyCheck.EnsureItReadsTheDatabaseAsync(db, With(OwnPiiKey));
        await Assert.ThrowsAsync<InvalidOperationException>(() => EncryptionKeyCheck.EnsureItReadsTheDatabaseAsync(db, With(PublicPiiKey)));
    }

    /// <summary>The attack itself: a token for the real administrator, signed with the key from the repository, against a server with its own key.</summary>
    [Fact]
    public async Task A_token_forged_with_the_public_key_is_refused()
    {
        await using var db = fx.NewDb();
        var admin = await db.Staff.AsNoTracking().SingleAsync(s => s.StaffId == "HRADMIN");
        await using var server = Server(OwnJwtKey, OwnPiiKey);
        using var client = server.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        async Task<HttpStatusCode> ReadStaffWith(string key)
        {
            var token = new JwtSecurityToken("hrnexus", "hrnexus-clients",
                [new Claim("sub", admin.Id.ToString())],
                expires: DateTime.UtcNow.AddMinutes(5),
                signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/staff");
            req.Headers.Add("Cookie", $"hrnexus_at={new JwtSecurityTokenHandler().WriteToken(token)}");
            return (await client.SendAsync(req)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await ReadStaffWith(PublicJwtKey));
        Assert.Equal(HttpStatusCode.OK, await ReadStaffWith(OwnJwtKey));   // proves the token is otherwise valid, so the key is what decides
    }
}
