using System.Net;
using System.Net.Http.Json;
using HRNexus.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Integration.Tests;

/// <summary>
/// Drives the real HTTP pipeline end-to-end (the layer the handler unit tests never reach):
/// exception→status mapping, the per-account lockout returning 429, and the per-IP flood limiter.
/// Each test uses a distinct X-Test-Ip so the rate-limit partitions don't bleed across tests.
/// </summary>
[Collection("postgres")]
public class HttpAuthTests(PostgresFixture fx) : IAsyncLifetime
{
    private TestApiFactory _factory = default!;

    public Task InitializeAsync()
    {
        _factory = new TestApiFactory(fx.ConnectionString);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private async Task SeedLoginAccountAsync(string staffId, string password)
    {
        await using var db = fx.NewDb();
        if (await db.Staff.AnyAsync(s => s.StaffId == staffId)) return;
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == "BARTENDER");
        if (role is null)
        {
            role = E.Role.Create("bartender");
            db.Roles.Add(role);
            await db.SaveChangesAsync();
        }
        var hasher = new PasswordHasher();   // BCrypt — must match the API's real hasher
        db.Staff.Add(E.Staff.Create(staffId, "Http", "Test", $"{staffId}@t.com",
            hasher.Hash(password), new List<Guid> { role.Id }));
        await db.SaveChangesAsync();
    }

    private async Task<HttpResponseMessage> LoginAsync(string staffId, string password, string ip)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { staffId, password, portal = (string?)null }),
        };
        req.Headers.Add("X-Test-Ip", ip);
        return await _factory.CreateClient().SendAsync(req);
    }

    [Fact]
    public async Task Login_Returns200_WithValidSeededCredentials()
    {
        // HRADMIN is seeded by the fixture, the way a first start does it.
        var resp = await LoginAsync("HRADMIN", PostgresFixture.AdminPassword, "10.0.0.1");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Login_Returns401_WithWrongPassword()
    {
        await SeedLoginAccountAsync("WRONGPW", "Correct@123");
        var resp = await LoginAsync("WRONGPW", "definitely-wrong", "10.0.0.2");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Login_Returns429_AndStaysLocked_AfterFiveFailedAttempts()
    {
        await SeedLoginAccountAsync("LOCKTEST", "Correct@123");
        const string ip = "10.0.0.3";

        HttpStatusCode last = HttpStatusCode.OK;
        for (var i = 0; i < 5; i++)
            last = (await LoginAsync("LOCKTEST", "wrong", ip)).StatusCode;

        // The attempt that crosses the threshold flips from 401 to 429 (account locked).
        Assert.Equal(HttpStatusCode.TooManyRequests, last);

        // Even the CORRECT password is now refused with 429 while the lockout window holds.
        var correct = await LoginAsync("LOCKTEST", "Correct@123", ip);
        Assert.Equal(HttpStatusCode.TooManyRequests, correct.StatusCode);
    }

    private Task<HttpResponseMessage[]> LoginTogetherAsync(string staffId, string password, int times, string ip) =>
        Task.WhenAll(Enumerable.Range(0, times).Select(_ => LoginAsync(staffId, password, ip)));

    /// <summary>WHY: a phone and a computer signing in at the same moment write the same row; neither may see a server error.</summary>
    [Fact]
    public async Task Login_Returns200_ForEveryoneSigningInToOneAccountAtOnce()
    {
        await SeedLoginAccountAsync("TOGETHER", "Correct@123");

        var responses = await LoginTogetherAsync("TOGETHER", "Correct@123", 8, "10.0.0.30");

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
    }

    /// <summary>WHY: guesses sent in parallel must use up attempts like guesses sent one by one, or the lockout can be walked around.</summary>
    [Fact]
    public async Task Login_CountsEveryWrongPassword_SentAtOnce()
    {
        await SeedLoginAccountAsync("GUESSFEW", "Correct@123");

        var responses = await LoginTogetherAsync("GUESSFEW", "wrong", 4, "10.0.0.31");

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        await using var db = fx.NewDb();
        Assert.Equal(4, (await db.Staff.SingleAsync(s => s.StaffId == "GUESSFEW")).AccessFailedCount);
    }

    [Fact]
    public async Task Login_LocksAfterFiveWrongPasswords_SentAtOnce()
    {
        await SeedLoginAccountAsync("GUESSMANY", "Correct@123");

        var responses = await LoginTogetherAsync("GUESSMANY", "wrong", 12, "10.0.0.32");

        // Four are told the password is wrong; the fifth locks the account and the rest are refused unread.
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized));
        Assert.Equal(8, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync("GUESSMANY", "Correct@123", "10.0.0.32")).StatusCode);
    }

    [Fact]
    public async Task Login_SetsHttpOnlyAuthCookies_NoBodyTokens_AndCookieAuthenticates()
    {
        await SeedLoginAccountAsync("COOKIETEST", "Correct@123");
        const string ip = "10.0.0.20";
        var client = _factory.CreateClient();   // Mvc.Testing client auto-persists Set-Cookie

        var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { staffId = "COOKIETEST", password = "Correct@123", portal = (string?)null }),
        };
        login.Headers.Add("X-Test-Ip", ip);
        var loginResp = await client.SendAsync(login);
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        // Both auth cookies are set and HttpOnly (JS/XSS can't read them).
        var setCookies = loginResp.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToList() : new List<string>();
        Assert.Contains(setCookies, c => c.StartsWith("hrnexus_at=", StringComparison.Ordinal)
            && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(setCookies, c => c.StartsWith("hrnexus_rt=", StringComparison.Ordinal)
            && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        // The response body must NOT carry the tokens any more.
        var body = await loginResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("accessToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", body, StringComparison.OrdinalIgnoreCase);

        // The cookie alone authenticates a protected endpoint (no Authorization header sent).
        var me = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        me.Headers.Add("X-Test-Ip", ip);
        var meResp = await client.SendAsync(me);
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
    }

    [Fact]
    public async Task Logout_ExpiresAuthCookies_AndClearsRefreshToken()
    {
        await SeedLoginAccountAsync("LOGOUTTEST", "Correct@123");
        const string ip = "10.0.0.21";
        var client = _factory.CreateClient();

        var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { staffId = "LOGOUTTEST", password = "Correct@123", portal = (string?)null }),
        };
        login.Headers.Add("X-Test-Ip", ip);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(login)).StatusCode);

        var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        logout.Headers.Add("X-Test-Ip", ip);
        var logoutResp = await client.SendAsync(logout);
        Assert.Equal(HttpStatusCode.NoContent, logoutResp.StatusCode);

        // Cookies are expired (emitted with an empty value).
        var setCookies = logoutResp.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToList() : new List<string>();
        Assert.Contains(setCookies, c => c.StartsWith("hrnexus_at=;", StringComparison.Ordinal));
        Assert.Contains(setCookies, c => c.StartsWith("hrnexus_rt=;", StringComparison.Ordinal));

        // The server-side refresh token is gone, so the session can't be resurrected.
        await using var db = fx.NewDb();
        var refresh = await db.Staff.Where(s => s.StaffId == "LOGOUTTEST")
            .Select(s => s.RefreshToken).FirstOrDefaultAsync();
        Assert.Null(refresh);
    }

    /// <summary>
    /// WHY: every page asks who is signed in and what they may do. A venue shares one address, so if those reads counted as sign-in
    /// attempts, people opening pages would lock each other out. (These tests allow 10 a minute.)
    /// </summary>
    [Fact]
    public async Task OpeningPages_DoesNotUseUpTheSignInAttemptsOfTheAddress()
    {
        const string ip = "10.0.0.41";
        await SeedLoginAccountAsync("PAGEUSER", "Page@1234");
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Ip", ip);
        (await client.PostAsJsonAsync("/api/auth/login", new { staffId = "PAGEUSER", password = "Page@1234" })).EnsureSuccessStatusCode();

        for (var i = 0; i < 15; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me/permissions")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync("PAGEUSER", "Page@1234", ip)).StatusCode);
    }

    [Fact]
    public async Task AuthEndpoint_Returns429_WhenIpFloodsBeyondWindowLimit()
    {
        // PermitLimit is 30/min per IP. Fire 40 from one (unique) IP; the overflow must be 429.
        // Bogus, non-existent account so there is no per-account lockout side effect.
        const string ip = "10.0.0.4";
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 40; i++)
            statuses.Add((await LoginAsync("FLOODBOT", "x", ip)).StatusCode);

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }
}
