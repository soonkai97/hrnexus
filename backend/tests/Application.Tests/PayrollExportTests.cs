using System.Globalization;
using System.Text;
using HRNexus.Application.Common;
using HRNexus.Application.Payroll;
using HRNexus.Application.Payroll.Commands.Run;
using HRNexus.Application.Payroll.Exports;
using HRNexus.Application.Tests.Infrastructure;
using HRNexus.Domain.Constants;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Application.Tests;

/// <summary>
/// Payroll exports (Phase 8e): the summary, the bank payment file and the statutory listings of a locked run.
///
/// WHY these tests matter: these files carry every bank account number and IC number in the company and tell the
/// bank whom to pay how much. Only someone who holds payroll.export may take them, they must say exactly what the
/// frozen run says, a person who was left out must never be paid, a spreadsheet must never run a name as a formula,
/// and once a bank or statutory file has left the building the run must not be reopened under it.
/// </summary>
public class PayrollExportTests
{
    private const string AliceIc = "900101-14-5678";
    private const string AliceAccount = "1122334455";

    private sealed class Ctx
    {
        public required PayrollRunKit Kit { get; init; }
        public required E.Staff Prep { get; init; }
        public required E.Staff Hohr { get; init; }
        public required E.Staff Exporter { get; init; }
        public required E.Staff Alice { get; init; }
        public required E.Staff Bob { get; init; }
        public Guid RunId { get; set; }
        public long Version => Kit.Db.PayrollRuns.AsNoTracking().Single(r => r.Id == RunId).Version;
        public PayrollActor P => PayrollRunKit.Act(Prep);
        public PayrollActor H => PayrollRunKit.Act(Hohr);
        public PayrollActor X => PayrollRunKit.Act(Exporter);
    }

    /// <summary>
    /// ALICE (IC, a bank account, PCB 150) and BOB (IC, no bank account, no PCB) are paid. The run is approved, not locked.
    /// <paramref name="aliceStaffId"/> lets a test give a staff ID that a spreadsheet would read as a formula.
    /// </summary>
    private static async Task<Ctx> ApprovedAsync(bool leaveBobOut = false, string aliceStaffId = "ALICE", string? aliceIc = AliceIc,
        string? alicePassport = null, string holder = "ALICE TAN", bool bobHasAccountAndPcb = false, bool aliceHadARaise = false)
    {
        var k = new PayrollRunKit();
        await k.SeedAndVerifyRatesAsync(true);
        var alice = await k.PersonAsync(aliceStaffId, 3000m, icNo: aliceIc, passportNo: alicePassport);
        // A later salary row that names the bank account (the row at month end is the one the bank file reads).
        k.Db.SalaryProfiles.Add(E.SalaryProfile.Create(alice.Id, new DateOnly(2021, 1, 1), 3000m, "monthly", "Maybank", AliceAccount, holder));
        // A raise is entered without the bank fields (the form opens empty), and is the latest row at month end.
        if (aliceHadARaise) k.Db.SalaryProfiles.Add(E.SalaryProfile.Create(alice.Id, new DateOnly(2026, 9, 1), 3300m, "monthly", null, null, null));
        await k.Db.SaveChangesAsync();
        var c = new Ctx
        {
            Kit = k, Prep = await k.PreparerAsync(), Hohr = await k.HeadOfHrAsync(),
            Exporter = await k.PersonAsync("EXPO", role: "EXPORTER", keys: [AppConstants.Permissions.PayrollExport], salary: false),
            Alice = alice,
            Bob = await k.PersonAsync("BOB", 2500m, icNo: "850505-10-1111"),
        };
        c.RunId = await new StartPayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new StartPayrollRunCommand(2026, 10, c.P), CancellationToken.None);
        await new UpdatePayrollRunLineCommandHandler(k.Db, k.Audit, k.Clock)
            .Handle(new UpdatePayrollRunLineCommand(c.RunId, c.Alice.Id, 150m, false, null, c.Version, c.P), CancellationToken.None);
        if (bobHasAccountAndPcb)
        {
            k.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Bob.Id, new DateOnly(2021, 1, 1), 2500m, "monthly", "CIMB", "9988776655", "BOB LEE"));
            await k.Db.SaveChangesAsync();
        }
        if (leaveBobOut || bobHasAccountAndPcb)
            await new UpdatePayrollRunLineCommandHandler(k.Db, k.Audit, k.Clock)
                .Handle(new UpdatePayrollRunLineCommand(c.RunId, c.Bob.Id, bobHasAccountAndPcb ? 80m : null, leaveBobOut, leaveBobOut ? "Resigned" : null, c.Version, c.P), CancellationToken.None);
        await new SubmitPayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new SubmitPayrollRunCommand(c.RunId, c.Version, c.P), CancellationToken.None);
        await new SignOffAllPayrollLinesCommandHandler(k.Db, k.Audit, k.Clock).Handle(new SignOffAllPayrollLinesCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        await new ApprovePayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new ApprovePayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        return c;
    }

    private static async Task<Ctx> LockedAsync(bool leaveBobOut = false, string aliceStaffId = "ALICE", string? aliceIc = AliceIc,
        string? alicePassport = null, string holder = "ALICE TAN", bool bobHasAccountAndPcb = false, bool aliceHadARaise = false)
    {
        var c = await ApprovedAsync(leaveBobOut, aliceStaffId, aliceIc, alicePassport, holder, bobHasAccountAndPcb, aliceHadARaise);
        await new LockPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock, c.Kit.Payslips)
            .Handle(new LockPayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        return c;
    }

    private static Task<PayrollExportFile> Export(Ctx c, string kind, E.Staff? by = null, string? format = null) =>
        new ExportPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock)
            .Handle(new ExportPayrollRunCommand(c.RunId, kind, format, PayrollRunKit.Act(by ?? c.Exporter)), CancellationToken.None);

    private static string M(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>The file as header-keyed rows. Cells in these tests never hold a comma or a quote, so a plain split is enough.</summary>
    private static List<Dictionary<string, string>> Rows(PayrollExportFile f)
    {
        Assert.Equal([0xEF, 0xBB, 0xBF], f.Content.Take(3).Select(b => (int)b).ToArray());   // a byte-order mark, so Excel reads UTF-8
        var lines = Encoding.UTF8.GetString(f.Content.AsSpan(3)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var header = lines[0].Split(',');
        return lines.Skip(1).Select(l => header.Zip(l.Split(','), (h, v) => (h, v)).ToDictionary(p => p.h, p => p.v)).ToList();
    }

    /// <summary>The line as the lock froze it, read straight from the database.</summary>
    private static async Task<E.PayrollRunLine> Frozen(Ctx c, E.Staff who) =>
        (await c.Kit.Db.PayrollRuns.AsNoTracking().Where(r => r.Id == c.RunId).SelectMany(r => r.Lines).Include(l => l.Items).ToListAsync())
        .Single(l => l.EmployeeId == who.Id);

    // ── who may take a file, and when ───────────────────────────────────────────

    [Fact]
    public async Task Seeing_payroll_is_not_enough_to_take_its_files_only_payroll_export_is()
    {
        var c = await LockedAsync();
        // The head of HR holds payroll.view and may lock, yet may not take the bank file; neither may the preparer.
        await Assert.ThrowsAsync<ForbiddenException>(() => Export(c, PayrollExportKinds.Bank, c.Hohr));
        await Assert.ThrowsAsync<ForbiddenException>(() => Export(c, PayrollExportKinds.Summary, c.Prep));
        await Assert.ThrowsAsync<ForbiddenException>(() => Export(c, PayrollExportKinds.Epf, c.Alice));
        Assert.Null((await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId)).ExportedAt);   // a refusal changes nothing
    }

    [Fact]
    public async Task A_run_that_is_not_locked_has_no_files_because_its_figures_can_still_change()
    {
        var c = await ApprovedAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Export(c, PayrollExportKinds.Bank));
        Assert.Contains("locked", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_unknown_file_or_bank_format_is_a_bad_request_and_a_made_up_run_is_not_found()
    {
        var c = await LockedAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Export(c, "payslips"));
        await Assert.ThrowsAsync<ArgumentException>(() => Export(c, PayrollExportKinds.Bank, format: "cimb-biz"));
        c.RunId = Guid.NewGuid();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Export(c, PayrollExportKinds.Summary));
    }

    // ── the summary ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_summary_states_the_frozen_figures_and_says_who_has_no_bank_account_but_does_not_close_the_month()
    {
        var c = await LockedAsync();
        var file = await Export(c, PayrollExportKinds.Summary);

        var rows = Rows(file);
        var alice = await Frozen(c, c.Alice);
        var a = rows.Single(r => r["Staff ID"] == "ALICE");
        Assert.Equal(M(alice.Gross), a["Gross"]);
        Assert.Equal(M(alice.Net), a["Net"]);
        Assert.Equal(M(alice.EmployerCost), a["Employer cost"]);
        Assert.Equal("yes", a["Bank account on file"]);
        Assert.Equal("no", rows.Single(r => r["Staff ID"] == "BOB")["Bank account on file"]);
        Assert.Equal("payroll-2026-10-summary.csv", file.FileName);
        // A summary is an internal view of the figures; only a file that leaves the company freezes the month.
        Assert.Null((await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId)).ExportedAt);
    }

    [Fact]
    public async Task A_person_who_was_left_out_of_the_run_is_in_no_file_at_all()
    {
        // BOB has an account, an IC and a PCB, so only being left out can keep him out of the bank file and the PCB listing.
        var c = await LockedAsync(leaveBobOut: true, bobHasAccountAndPcb: true);
        foreach (var kind in PayrollExportKinds.All)
            Assert.DoesNotContain(Rows(await Export(c, kind)), r => r["Staff ID"] == "BOB");

        // The same person, not left out, is in every file: the test above could pass only because he has nothing to list.
        var included = await LockedAsync(bobHasAccountAndPcb: true);
        foreach (var kind in PayrollExportKinds.All)
            Assert.Contains(Rows(await Export(included, kind)), r => r["Staff ID"] == "BOB");
    }

    [Fact]
    public async Task A_raise_entered_without_bank_details_does_not_drop_the_person_from_the_bank_file()
    {
        // The Add-salary form opens with empty bank fields, so a raise is a newer row with no account; the account on the
        // earlier row still stands. Dropping her would leave her unpaid and tell the page she has no account.
        var c = await LockedAsync(aliceHadARaise: true);

        var file = await Export(c, PayrollExportKinds.Bank);

        var row = Assert.Single(Rows(file));
        Assert.Equal(AliceAccount, row["Account number"]);
        Assert.Equal(1, file.RowsOmitted);   // only BOB, who really has none
        Assert.Equal("yes", Rows(await Export(c, PayrollExportKinds.Summary)).Single(r => r["Staff ID"] == "ALICE")["Bank account on file"]);
    }

    [Fact]
    public async Task A_newer_account_replaces_the_older_one()
    {
        var c = await LockedAsync();
        c.Kit.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Alice.Id, new DateOnly(2026, 9, 1), 3000m, "monthly", "RHB", "5566778899", "ALICE TAN"));
        await c.Kit.Db.SaveChangesAsync();

        var row = Assert.Single(Rows(await Export(c, PayrollExportKinds.Bank)));

        Assert.Equal("5566778899", row["Account number"]);
        Assert.Equal("RHB", row["Bank"]);
    }

    [Fact]
    public async Task A_salary_row_that_starts_after_the_month_is_never_used_for_that_months_bank_file()
    {
        var c = await LockedAsync();
        c.Kit.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Alice.Id, new DateOnly(2026, 11, 1), 3000m, "monthly", "RHB", "5566778899", "ALICE TAN"));
        await c.Kit.Db.SaveChangesAsync();

        Assert.Equal(AliceAccount, Assert.Single(Rows(await Export(c, PayrollExportKinds.Bank)))["Account number"]);
    }

    // ── the bank file ───────────────────────────────────────────────────────────

    [Fact]
    public async Task The_bank_file_pays_each_person_their_frozen_net_into_the_account_on_their_salary_row()
    {
        var c = await LockedAsync();
        var file = await Export(c, PayrollExportKinds.Bank);

        var alice = await Frozen(c, c.Alice);
        var row = Assert.Single(Rows(file));
        Assert.Equal("ALICE", row["Staff ID"]);
        Assert.Equal("ALICE TAN", row["Beneficiary"]);
        Assert.Equal("Maybank", row["Bank"]);
        Assert.Equal(AliceAccount, row["Account number"]);
        Assert.Equal(M(alice.Net), row["Amount"]);
        Assert.Equal("Salary 2026-10", row["Reference"]);
        Assert.Equal("payroll-2026-10-bank.csv", file.FileName);
    }

    [Fact]
    public async Task The_bank_file_leaves_out_someone_with_no_account_and_says_how_many_so_nobody_is_silently_unpaid()
    {
        var c = await LockedAsync();
        var file = await Export(c, PayrollExportKinds.Bank);

        Assert.DoesNotContain(Rows(file), r => r["Staff ID"] == "BOB");
        Assert.Equal(1, file.RowsOmitted);
    }

    [Fact]
    public async Task The_bank_file_amount_is_what_the_run_froze_even_if_the_salary_is_raised_afterwards()
    {
        var c = await LockedAsync();
        var alice = await Frozen(c, c.Alice);
        c.Kit.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Alice.Id, new DateOnly(2026, 9, 1), 9000m, "monthly", "Maybank", AliceAccount, "ALICE TAN"));
        await c.Kit.Db.SaveChangesAsync();

        Assert.Equal(M(alice.Net), Assert.Single(Rows(await Export(c, PayrollExportKinds.Bank)))["Amount"]);
    }

    [Fact]
    public async Task A_bank_file_closes_the_month_so_it_cannot_be_reopened_under_a_payment_already_sent()
    {
        var c = await LockedAsync();
        await Export(c, PayrollExportKinds.Bank);

        Assert.NotNull((await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId)).ExportedAt);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReopenPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new ReopenPayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None));
    }

    // ── the statutory listings ──────────────────────────────────────────────────

    [Theory]
    [InlineData("epf")]
    [InlineData("socso")]
    [InlineData("eis")]
    public async Task A_statutory_listing_repeats_what_the_run_took_from_each_person_and_from_the_employer(string scheme)
    {
        var c = await LockedAsync();
        var file = await Export(c, scheme);
        var alice = await Frozen(c, c.Alice);

        var a = Rows(file).Single(r => r["Staff ID"] == "ALICE");
        Assert.Equal(AliceIc, a["IC or passport"]);
        Assert.Equal(M(alice.Items.Single(i => i.Type == $"{scheme}-employee").Amount), a["Employee amount"]);
        Assert.Equal(M(alice.Items.Single(i => i.Type == $"{scheme}-employer").Amount), a["Employer amount"]);
        Assert.Equal(M(alice.Gross), a["Gross pay (reference)"]);
        Assert.Equal($"payroll-2026-10-{scheme}.csv", file.FileName);
        Assert.NotNull((await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId)).ExportedAt);
    }

    [Fact]
    public async Task A_person_with_no_IC_is_listed_by_passport_number()
    {
        var c = await LockedAsync(aliceIc: null, alicePassport: "A1234567");
        Assert.Equal("A1234567", Rows(await Export(c, PayrollExportKinds.Epf)).Single(r => r["Staff ID"] == "ALICE")["IC or passport"]);
    }

    [Fact]
    public async Task The_PCB_listing_has_only_people_who_had_tax_deducted_and_the_exact_hand_entered_amount()
    {
        var c = await LockedAsync();
        var file = await Export(c, PayrollExportKinds.Pcb);

        var row = Assert.Single(Rows(file));   // BOB had no PCB entered
        Assert.Equal("ALICE", row["Staff ID"]);
        Assert.Equal("150.00", row["PCB amount"]);
        Assert.Equal(AliceIc, row["IC or passport"]);
    }

    // ── what a spreadsheet must never do ────────────────────────────────────────

    [Fact]
    public async Task A_staff_ID_or_account_holder_that_a_spreadsheet_would_run_as_a_formula_is_neutralised_in_every_file()
    {
        var c = await LockedAsync(aliceStaffId: "=HYPERLINK(1)", holder: "@evil");
        var bank = Assert.Single(Rows(await Export(c, PayrollExportKinds.Bank)));
        Assert.Equal("'=HYPERLINK(1)", bank["Staff ID"]);
        Assert.Equal("'@evil", bank["Beneficiary"]);
        Assert.All(Rows(await Export(c, PayrollExportKinds.Summary)).Select(r => r["Staff ID"]), id => Assert.DoesNotMatch("^[=+\\-@]", id));
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tTab", "'\tTab")]
    [InlineData("Tan Ah Kow", "Tan Ah Kow")]
    [InlineData("Tan, Ah Kow", "\"Tan, Ah Kow\"")]
    [InlineData("He said \"hi\"", "\"He said \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("", "")]
    public void A_text_cell_is_quoted_when_it_must_be_and_never_starts_a_formula(string text, string cell) =>
        Assert.Equal(cell, CsvWriter.Text(text));

    [Fact]
    public void A_money_cell_always_has_two_decimals_a_dot_and_no_thousands_separator_and_a_negative_is_not_a_formula()
    {
        Assert.Equal("1234567.50", CsvWriter.Money(1234567.5m));
        Assert.Equal("0.00", CsvWriter.Money(0m));
        Assert.Equal("-12.30", CsvWriter.Money(-12.3m));   // a number is written by code, so it is never given the formula prefix
    }

    private sealed class FailingAudit : HRNexus.Application.Common.Interfaces.IAuditService
    {
        public Task LogAsync(string entityType, string entityId, string action, Guid? performedById, string performedByName,
            string? changes = null, CancellationToken ct = default) => throw new InvalidOperationException("The audit store is down.");
    }

    [Fact]
    public async Task If_the_record_of_who_took_the_file_cannot_be_written_the_month_is_not_frozen_and_no_file_is_handed_out()
    {
        var c = await LockedAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ExportPayrollRunCommandHandler(c.Kit.Db, new FailingAudit(), c.Kit.Clock)
                .Handle(new ExportPayrollRunCommand(c.RunId, PayrollExportKinds.Bank, null, c.X), CancellationToken.None));

        // A month frozen by nobody, with no file to show for it, could never be reopened to fix.
        Assert.Null((await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId)).ExportedAt);
    }

    // ── the record of it ────────────────────────────────────────────────────────

    [Fact]
    public async Task The_audit_says_who_took_which_file_for_which_month_and_never_an_amount_or_an_account_or_an_IC()
    {
        var c = await LockedAsync();
        await Export(c, PayrollExportKinds.Bank);
        await Export(c, PayrollExportKinds.Epf);

        var rows = c.Kit.Audit.Entries.Where(e => e.Action.StartsWith("Exported", StringComparison.Ordinal)).ToList();
        Assert.Equal(["Exported bank", "Exported epf"], rows.Select(r => r.Action).ToList());
        Assert.All(rows, r =>
        {
            Assert.Equal(c.Exporter.Id, r.By);
            Assert.Equal("2026-10", r.Changes);
            Assert.Equal(c.RunId.ToString(), r.Id);
        });
    }

    // ── what the page is offered ────────────────────────────────────────────────

    [Fact]
    public async Task The_run_offers_Export_only_when_it_is_locked_and_the_caller_may_take_the_files()
    {
        var c = await ApprovedAsync();
        var who = await PayrollCaller.LoadAsync(c.Kit.Db, c.Exporter.Id, CancellationToken.None);
        var run = await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId);
        Assert.DoesNotContain(PayrollRunActions.Export, PayrollRunActions.For(run, who));   // approved, not locked

        await new LockPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock, c.Kit.Payslips).Handle(new LockPayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        run = await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId);
        Assert.Contains(PayrollRunActions.Export, PayrollRunActions.For(run, who));

        var head = await PayrollCaller.LoadAsync(c.Kit.Db, c.Hohr.Id, CancellationToken.None);   // may lock, may not export
        Assert.DoesNotContain(PayrollRunActions.Export, PayrollRunActions.For(run, head));
    }
}
