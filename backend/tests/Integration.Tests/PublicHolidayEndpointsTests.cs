using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HRNexus.Application.Holidays;
using HRNexus.Domain.Entities;
using HRNexus.Domain.Policy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    private async Task<string> HireEmployeeAsync(HttpClient admin)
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
        await fx.HasChosenPasswordAsync(staffId);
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
        var admin = await LoginAsync("HRADMIN", PostgresFixture.AdminPassword, "10.0.11.1");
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
        var admin = await LoginAsync("HRADMIN", PostgresFixture.AdminPassword, "10.0.11.3");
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

    /// <summary>WHY: saving a calendar moves no leave; the change is a separate step with its own permission, and works once.</summary>
    [Fact]
    public async Task LeaveOutOfStep_IsListedAndAppliedOnce_OnlyByLeaveManage()
    {
        var admin = await LoginAsync("HRADMIN", PostgresFixture.AdminPassword, "10.0.11.6");
        var staffId = await HireEmployeeAsync(admin);
        var employee = await LoginAsync(staffId, "Test@1234", "10.0.11.7");
        Guid leaveId;
        await using (var db = fx.NewDb())
        {
            var (monday, friday) = (new DateTime(2076, 5, 4, 0, 0, 0, DateTimeKind.Utc), new DateTime(2076, 5, 8, 0, 0, 0, DateTimeKind.Utc));
            var owner = await db.Staff.SingleAsync(s => s.StaffId == staffId);
            var leave = LeaveRequest.Create(owner.Id, "annual", monday, friday, null, null, 40m, null);
            leave.RecordCountingBasis(new WorkSchedule(0b0011111, 8m), []);
            db.LeaveRequests.Add(leave);
            await db.SaveChangesAsync();
            leaveId = leave.Id;
        }
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PutAsJsonAsync("/api/public-holidays/2076", Body(0, ("2076-05-06", "Founders Day")))).StatusCode);
        async Task<JsonElement[]> ListedAsync() =>
            [.. JsonDocument.Parse(await admin.GetStringAsync("/api/admin/leave/holiday-differences")).RootElement.GetProperty("items")
                .EnumerateArray().Where(i => i.GetProperty("id").GetGuid() == leaveId)];
        Task<HttpResponseMessage> Apply(HttpClient client, decimal hours) =>
            client.PostAsJsonAsync("/api/admin/leave/apply-holidays", new { items = new[] { new { id = leaveId, hours } } });

        var item = Assert.Single(await ListedAsync());
        Assert.Equal((40m, 32m), (item.GetProperty("hours").GetDecimal(), item.GetProperty("newHours").GetDecimal()));
        Assert.Equal("2076-05-06", item.GetProperty("added")[0].GetProperty("date").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync("/api/admin/leave/holiday-differences")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(employee, 32m)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Apply(admin, 24m)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/leave/apply-holidays", new { })).StatusCode);

        // Two administrators press the button together: it happens once.
        var both = await Task.WhenAll(Apply(admin, 32m), Apply(admin, 32m));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], both.Select(r => r.StatusCode).Order());

        Assert.Empty(await ListedAsync());
        await using var after = fx.NewDb();
        var saved = await after.LeaveRequests.SingleAsync(l => l.Id == leaveId);
        Assert.Equal((32m, new DateOnly(2076, 5, 6)), (saved.Hours, Assert.Single(saved.SkippedHolidays)));
        Assert.Equal(1, await after.AuditLogs.CountAsync(a => a.EntityId == leaveId.ToString() && a.Action == "HolidaysApplied"));
        Assert.Equal(1, await after.Notifications.CountAsync(n => n.RelatedId == leaveId.ToString()));
    }

    private sealed class SqlLog : DbCommandInterceptor
    {
        public List<string> Sent { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sent.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>WHY: the leave page asks for this list on every visit; it shows a name, so it has no business reading IC and passport numbers.</summary>
    [Fact]
    public async Task TheOutOfStepList_ReadsNoIdentityNumbers()
    {
        Guid leaveId;
        await using (var db = fx.NewDb())
        {
            var owner = Staff.Create($"PH{Guid.NewGuid():N}"[..10].ToUpperInvariant(), "Listed", "Person", null, "x", [], icNo: "900101145678");
            var day = new DateTime(2079, 5, 1, 0, 0, 0, DateTimeKind.Utc);   // a Monday
            var leave = LeaveRequest.Create(owner.Id, "annual", day, day, null, null, 8m, null);
            leave.RecordCountingBasis(new WorkSchedule(0b0011111, 8m), []);
            var calendar = HolidayCalendar.Create(2079);
            calendar.Replace([(new DateOnly(2079, 5, 1), "Workers' Day")], "test");
            db.AddRange(owner, leave, calendar);
            await db.SaveChangesAsync();
            leaveId = leave.Id;
        }
        var sql = new SqlLog();
        await using var reading = fx.NewDb(sql);

        var list = await new GetHolidayDifferencesQueryHandler(reading).Handle(new GetHolidayDifferencesQuery(), CancellationToken.None);

        Assert.Equal("Listed Person", Assert.Single(list.Items, i => i.Id == leaveId).StaffName);
        Assert.NotEmpty(sql.Sent);
        Assert.DoesNotContain(sql.Sent, s => s.Contains("IcNo", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TwoSavesFromTheSameVersion_OnlyOneWins()
    {
        var first = await LoginAsync("HRADMIN", PostgresFixture.AdminPassword, "10.0.11.4");
        var second = await LoginAsync("HRADMIN", PostgresFixture.AdminPassword, "10.0.11.5");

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
