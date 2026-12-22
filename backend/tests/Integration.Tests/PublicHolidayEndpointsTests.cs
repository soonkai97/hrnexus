using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace HRNexus.Integration.Tests;

/// <summary>
/// Phase 7s-b against REAL Postgres: the holiday calendar is readable by everyone signed in but only editable
/// with policy.manage, a stale or bad save changes nothing, and two administrators saving at once cannot both win.
/// There is no delete, and the database is shared, so each test uses a year of its own.
/// </summary>
[Collection("postgres")]
public class PublicHolidayEndpointsTests(PostgresFixture fx) : IAsyncLifetime
{
    private TestApiFactory _factory = default!;

    public Task InitializeAsync() { _factory = new TestApiFactory(fx.ConnectionString); return Task.CompletedTask; }
    public Task DisposeAsync()    { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<HttpClient> LoginAsync(string staffId, string password, string ip)
    {
        var client = _factory.CreateClient();
        var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { staffId, password, portal = (string?)null }),
        };
        login.Headers.Add("X-Test-Ip", ip);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(login)).StatusCode);
        return client;
    }

    private static async Task<string> HireEmployeeAsync(HttpClient admin)
    {
        var jobName = $"PHJOB{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync("/api/staff/roles", new { name = jobName })).StatusCode);
        var roles = JsonDocument.Parse(await admin.GetStringAsync("/api/staff/roles")).RootElement;
        var roleId = roles.EnumerateArray().First(r => r.GetProperty("name").GetString() == jobName).GetProperty("id").GetGuid();
        var staffId = $"PH{Guid.NewGuid():N}"[..10].ToUpperInvariant();
        var create = await admin.PostAsJsonAsync("/api/staff", new
        {
            staffId, firstName = "Holiday", lastName = "Reader", email = (string?)null, password = "Test@1234", roles = new[] { roleId },
        });
        Assert.True(create.IsSuccessStatusCode, await create.Content.ReadAsStringAsync());
        return staffId;
    }

    private static object Body(int version, params (string Date, string Name)[] days) =>
        new { version, holidays = days.Select(d => new { date = d.Date, name = d.Name }).ToArray() };

    private static async Task<JsonElement> ReadAsync(HttpClient client, int year) =>
        JsonDocument.Parse(await client.GetStringAsync($"/api/public-holidays?year={year}")).RootElement;

    private static (string?, string?)[] Days(JsonElement year) =>
        [.. year.GetProperty("holidays").EnumerateArray().Select(h => (h.GetProperty("date").GetString(), h.GetProperty("name").GetString()))];

    [Fact]
    public async Task EveryoneSignedInReads_OnlyPolicyManageSaves()
    {
        var anonymous = _factory.CreateClient();
        var admin = await LoginAsync("HRADMIN", "Admin@1234", "10.0.11.1");
        var employee = await LoginAsync(await HireEmployeeAsync(admin), "Test@1234", "10.0.11.2");

        var save = await admin.PutAsJsonAsync("/api/public-holidays/2071",
            Body(0, ("2071-08-31", "National Day"), ("2071-05-01", "Workers' Day")));
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await save.Content.ReadAsStringAsync()).RootElement.GetProperty("version").GetInt32());

        var year = await ReadAsync(employee, 2071);
        Assert.True(year.GetProperty("saved").GetBoolean());
        Assert.Equal(1, year.GetProperty("version").GetInt32());
        Assert.Equal([("2071-05-01", "Workers' Day"), ("2071-08-31", "National Day")], Days(year));

        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PutAsJsonAsync("/api/public-holidays/2071", Body(1))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/public-holidays?year=2071")).StatusCode);
    }

    [Fact]
    public async Task AStaleOrBadSaveChangesNothing()
    {
        var admin = await LoginAsync("HRADMIN", "Admin@1234", "10.0.11.3");
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PutAsJsonAsync("/api/public-holidays/2072", Body(0, ("2072-05-01", "Workers' Day")))).StatusCode);
        // Saving again with the version just issued renames, removes and adds rows in one go.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/public-holidays/2072",
            Body(1, ("2072-05-01", "Labour Day"), ("2072-09-16", "Malaysia Day")))).StatusCode);

        var stale = await admin.PutAsJsonAsync("/api/public-holidays/2072", Body(1, ("2072-08-31", "National Day")));
        var otherYear = await admin.PutAsJsonAsync("/api/public-holidays/2072", Body(2, ("2073-08-31", "National Day")));
        var noList = await admin.PutAsJsonAsync("/api/public-holidays/2072", new { version = 2 });
        var noDate = await admin.PutAsJsonAsync("/api/public-holidays/2072",
            new { version = 2, holidays = new[] { new { name = "Someday" } } });
        var noYear = await admin.GetAsync("/api/public-holidays");

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, otherYear.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noList.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noDate.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noYear.StatusCode);
        var year = await ReadAsync(admin, 2072);
        Assert.Equal(2, year.GetProperty("version").GetInt32());
        Assert.Equal([("2072-05-01", "Labour Day"), ("2072-09-16", "Malaysia Day")], Days(year));
    }

    [Fact]
    public async Task TwoSavesFromTheSameVersion_OnlyOneWins()
    {
        var first = await LoginAsync("HRADMIN", "Admin@1234", "10.0.11.4");
        var second = await LoginAsync("HRADMIN", "Admin@1234", "10.0.11.5");

        // Once for a year nobody has saved (both insert) and once for a saved year (both update).
        foreach (var version in new[] { 0, 1 })
        {
            var results = await Task.WhenAll(
                first.PutAsJsonAsync("/api/public-holidays/2074", Body(version, ("2074-05-01", "Workers' Day"))),
                second.PutAsJsonAsync("/api/public-holidays/2074", Body(version, ("2074-08-31", "National Day"))));

            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], results.Select(r => r.StatusCode).Order());
            var year = await ReadAsync(first, 2074);
            Assert.Equal(version + 1, year.GetProperty("version").GetInt32());
            Assert.Single(Days(year));
        }
    }
}
