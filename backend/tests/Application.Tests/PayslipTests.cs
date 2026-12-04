using HRNexus.Application.Common;
using HRNexus.Application.Payroll.Commands.Run;
using HRNexus.Application.Payroll.Payslips;
using HRNexus.Application.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;
using E = HRNexus.Domain.Entities;

namespace HRNexus.Application.Tests;

/// <summary>
/// Payslips (Phase 8d): one per paid person, made when the run locks and gone when it is reopened, readable only by
/// its owner or by someone who may see payroll, and handed out as a PDF that opens only with a password.
///
/// WHY these tests matter: a payslip is the most private paper a company issues. A staff member who guesses another
/// payslip's id must learn nothing (not even that it exists), a payslip must never outlive the figures it states, and
/// the file that leaves the server must be locked.
/// </summary>
public class PayslipTests
{
    private const string AliceIc = "900101-14-5678";

    private sealed class Ctx
    {
        public required PayrollRunKit Kit { get; init; }
        public required E.Staff Prep { get; init; }
        public required E.Staff Hohr { get; init; }
        public required E.Staff Alice { get; init; }
        public required E.Staff Bob { get; init; }
        public Guid RunId { get; set; }
        public long Version => Kit.Db.PayrollRuns.AsNoTracking().Single(r => r.Id == RunId).Version;
        public PayrollActor P => PayrollRunKit.Act(Prep);
        public PayrollActor H => PayrollRunKit.Act(Hohr);
    }

    /// <summary>ALICE (IC on file) and BOB are paid; with <paramref name="leaveBobOut"/> BOB is left out. The run is approved, not yet locked.</summary>
    private static async Task<Ctx> ApprovedAsync(bool leaveBobOut = false, string? aliceIc = AliceIc, string? alicePassport = null)
    {
        var k = new PayrollRunKit();
        await k.SeedAndVerifyRatesAsync(true);
        var c = new Ctx
        {
            Kit = k, Prep = await k.PreparerAsync(), Hohr = await k.HeadOfHrAsync(),
            Alice = await k.PersonAsync("ALICE", 3000m, icNo: aliceIc, passportNo: alicePassport),
            Bob = await k.PersonAsync("BOB", 2500m, icNo: "850505-10-1111"),
        };
        c.RunId = await new StartPayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new StartPayrollRunCommand(2026, 10, c.P), CancellationToken.None);
        if (leaveBobOut)
            await new UpdatePayrollRunLineCommandHandler(k.Db, k.Audit, k.Clock)
                .Handle(new UpdatePayrollRunLineCommand(c.RunId, c.Bob.Id, null, true, "Resigned", c.Version, c.P), CancellationToken.None);
        await new SubmitPayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new SubmitPayrollRunCommand(c.RunId, c.Version, c.P), CancellationToken.None);
        await new SignOffAllPayrollLinesCommandHandler(k.Db, k.Audit, k.Clock).Handle(new SignOffAllPayrollLinesCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        await new ApprovePayrollRunCommandHandler(k.Db, k.Audit, k.Clock).Handle(new ApprovePayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        return c;
    }

    private static Task Lock(Ctx c) =>
        new LockPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock, c.Kit.Payslips).Handle(new LockPayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None);

    private static Task Reopen(Ctx c) =>
        new ReopenPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new ReopenPayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None);

    private static Task<List<PayslipDto>> Mine(Ctx c, E.Staff who) =>
        new GetMyPayslipsQueryHandler(c.Kit.Db).Handle(new GetMyPayslipsQuery(who.Id), CancellationToken.None);

    private static Task<PayslipFile> File(Ctx c, Guid payslipId, E.Staff by) =>
        new GetPayslipFileQueryHandler(c.Kit.Db, c.Kit.Payslips, c.Kit.Audit, c.Kit.Clock).Handle(new GetPayslipFileQuery(payslipId, by.Id), CancellationToken.None);

    private static Task<List<PayslipRegisterRowDto>> Register(Ctx c, E.Staff by, int year = 2026, int month = 10) =>
        new GetPayslipRegisterQueryHandler(c.Kit.Db).Handle(new GetPayslipRegisterQuery(year, month, by.Id), CancellationToken.None);

    // ── issuing and removing ────────────────────────────────────────────────────

    [Fact]
    public async Task Locking_a_run_issues_one_numbered_payslip_per_paid_person_and_none_for_someone_left_out()
    {
        var c = await ApprovedAsync(leaveBobOut: true);
        await Lock(c);

        var slips = await c.Kit.Db.Payslips.AsNoTracking().ToListAsync();
        var only = Assert.Single(slips);
        Assert.Equal("202610-ALICE", only.Number);
        Assert.Equal(c.Alice.Id, only.EmployeeId);
        Assert.Empty(await Mine(c, c.Bob));
    }

    [Fact]
    public async Task A_payslip_prints_the_frozen_figures_and_the_divisor_of_the_run_and_does_not_recalculate()
    {
        var c = await ApprovedAsync();
        await Lock(c);

        var line = (await c.Kit.Db.PayrollRuns.AsNoTracking().Include(r => r.Lines).SingleAsync(r => r.Id == c.RunId)).Lines.Single(l => l.EmployeeId == c.Alice.Id);
        var run = await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId);
        var doc = c.Kit.Payslips.Rendered.Single(d => d.StaffId == "ALICE");
        Assert.Equal(line.Net, doc.Net);
        Assert.Equal(line.Gross, doc.Gross);
        Assert.Equal(line.EmployerCost, doc.EmployerCost);
        Assert.Equal(run.Divisor, doc.Divisor);
        Assert.Equal(run.HoursPerWorkingDay, doc.HoursPerWorkingDay);
        Assert.NotEmpty(doc.Earnings);
        Assert.NotEmpty(doc.EmployerContributions);
    }

    [Fact]
    public async Task Reopening_a_run_removes_its_payslips_and_locking_again_issues_the_same_number()
    {
        var c = await ApprovedAsync();
        await Lock(c);
        await Reopen(c);

        Assert.Empty(await c.Kit.Db.Payslips.AsNoTracking().ToListAsync());
        Assert.Empty(await Mine(c, c.Alice));   // a reopened month shows the person nothing: its figures are no longer final

        // The run goes back to draft; the same path leads back to a lock.
        await new SubmitPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new SubmitPayrollRunCommand(c.RunId, c.Version, c.P), CancellationToken.None);
        await new SignOffAllPayrollLinesCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new SignOffAllPayrollLinesCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        await new ApprovePayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock).Handle(new ApprovePayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None);
        await Lock(c);
        Assert.Equal(["202610-ALICE", "202610-BOB"], (await c.Kit.Db.Payslips.AsNoTracking().ToListAsync()).Select(p => p.Number).Order().ToList());
    }

    [Fact]
    public async Task A_run_that_is_not_locked_has_no_payslips()
    {
        var c = await ApprovedAsync();
        Assert.Empty(await Mine(c, c.Alice));
    }

    // ── who can read what (BOLA) ────────────────────────────────────────────────

    [Fact]
    public async Task A_person_lists_only_their_own_payslips()
    {
        var c = await ApprovedAsync();
        await Lock(c);

        var mine = Assert.Single(await Mine(c, c.Alice));
        Assert.Equal("202610-ALICE", mine.Number);
        Assert.Equal(2026, mine.Year);
        Assert.Equal(10, mine.Month);
        Assert.Equal("202610-BOB", Assert.Single(await Mine(c, c.Bob)).Number);
    }

    [Fact]
    public async Task A_person_cannot_fetch_someone_elses_payslip_and_is_told_it_does_not_exist()
    {
        var c = await ApprovedAsync();
        await Lock(c);
        var bobsSlip = (await Mine(c, c.Bob)).Single();

        // 404, not 403: the answer must not confirm that the id belongs to a real payslip.
        await Assert.ThrowsAsync<KeyNotFoundException>(() => File(c, bobsSlip.Id, c.Alice));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => File(c, Guid.NewGuid(), c.Alice));
        Assert.DoesNotContain(c.Kit.Audit.Entries, e => e.Action == "PayslipDownloaded");
    }

    [Fact]
    public async Task Someone_who_can_see_payroll_may_fetch_any_payslip_and_it_is_audited_without_figures()
    {
        var c = await ApprovedAsync();
        await Lock(c);
        var alicesSlip = (await Mine(c, c.Alice)).Single();

        var file = await File(c, alicesSlip.Id, c.Hohr);   // the head of HR holds payroll.view

        Assert.Equal("202610-ALICE.pdf", file.FileName);
        var entry = Assert.Single(c.Kit.Audit.Entries, e => e.Action == "PayslipDownloaded");
        Assert.Equal(c.Hohr.Id, entry.By);
        Assert.Equal("2026-10", entry.Changes);   // the month only: no amount, no password
    }

    [Fact]
    public async Task Payroll_view_is_checked_in_the_database_so_a_withdrawn_permission_stops_working_at_once()
    {
        var c = await ApprovedAsync();
        await Lock(c);
        var alicesSlip = (await Mine(c, c.Alice)).Single();
        await File(c, alicesSlip.Id, c.Hohr);

        (await c.Kit.Db.Staff.SingleAsync(s => s.Id == c.Hohr.Id)).Deactivate();
        await c.Kit.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => File(c, alicesSlip.Id, c.Hohr));
    }

    // ── the downloaded file ─────────────────────────────────────────────────────

    [Fact]
    public async Task The_downloaded_pdf_is_locked_with_the_last_six_digits_of_the_ic_number()
    {
        var c = await ApprovedAsync();
        await Lock(c);

        var file = await File(c, (await Mine(c, c.Alice)).Single().Id, c.Alice);

        var text = System.Text.Encoding.UTF8.GetString(file.Content);
        Assert.StartsWith("LOCKED[145678]", text);   // 900101-14-5678 → digits 900101145678 → last six 145678
        Assert.Contains("PDF|202610-ALICE", text);
        Assert.Equal("application/pdf", file.ContentType);
    }

    [Fact]
    public async Task A_person_with_a_passport_and_no_ic_is_locked_with_the_last_six_characters_of_the_passport()
    {
        var c = await ApprovedAsync(aliceIc: null, alicePassport: "a1234567");
        await Lock(c);

        var file = await File(c, (await Mine(c, c.Alice)).Single().Id, c.Alice);

        Assert.StartsWith("LOCKED[234567]", System.Text.Encoding.UTF8.GetString(file.Content));
    }

    [Fact]
    public async Task Without_an_ic_or_passport_there_is_no_password_so_the_file_is_refused_not_sent_unlocked()
    {
        var c = await ApprovedAsync(aliceIc: null);
        await Lock(c);

        var id = (await Mine(c, c.Alice)).Single().Id;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => File(c, id, c.Alice));
        Assert.Contains("IC", ex.Message);
        Assert.DoesNotContain("PDF|", ex.Message);
    }

    [Fact]
    public async Task The_stored_copy_is_the_plain_pdf_and_the_password_follows_the_current_ic_number()
    {
        var c = await ApprovedAsync();
        await Lock(c);
        var id = (await Mine(c, c.Alice)).Single().Id;

        // The IC number is corrected after the payslip was issued: the next download uses the corrected number.
        var alice = await c.Kit.Db.Staff.SingleAsync(s => s.Id == c.Alice.Id);
        alice.UpdateDetails(alice.StaffId, alice.FirstName, alice.LastName, alice.Email, [], alice.PhoneNumber, "900202-14-9999", alice.PassportNo, alice.DateOfBirth);
        await c.Kit.Db.SaveChangesAsync();

        var file = await File(c, id, c.Alice);
        Assert.StartsWith("LOCKED[149999]", System.Text.Encoding.UTF8.GetString(file.Content));
        Assert.StartsWith("PDF|202610-ALICE", System.Text.Encoding.UTF8.GetString((await c.Kit.Db.Payslips.AsNoTracking().SingleAsync(p => p.Id == id)).Pdf()));
    }

    // ── handing a payslip out, and what a lock must never half-do ──────────────

    [Fact]
    public async Task Once_the_owner_has_taken_their_payslip_the_month_cannot_be_reopened_so_one_number_never_means_two_sets_of_figures()
    {
        var c = await ApprovedAsync();
        await Lock(c);
        var id = (await Mine(c, c.Alice)).Single().Id;

        await File(c, id, c.Alice);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Reopen(c));
        Assert.Contains("already produced", ex.Message);
        Assert.Equal(2, await c.Kit.Db.Payslips.CountAsync());   // nothing was withdrawn
        Assert.NotNull((await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId)).ExportedAt);
    }

    [Fact]
    public async Task Payroll_staff_checking_a_payslip_does_not_hand_it_out_so_a_correction_is_still_possible()
    {
        var c = await ApprovedAsync();
        await Lock(c);

        await File(c, (await Mine(c, c.Alice)).Single().Id, c.Hohr);   // HR opens it to check it

        await Reopen(c);   // no exception: nobody outside payroll has it
        Assert.Empty(await c.Kit.Db.Payslips.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task A_payslip_prints_what_was_approved_even_if_the_salary_is_changed_before_the_lock()
    {
        var c = await ApprovedAsync();
        var approvedNet = (await c.Kit.Db.PayrollRuns.AsNoTracking().Include(r => r.Lines).SingleAsync(r => r.Id == c.RunId)).Lines.Single(l => l.EmployeeId == c.Alice.Id).Net;
        // A raise recorded after the head of HR signed: the run's figures are frozen, so the payslip must not follow it.
        c.Kit.Db.SalaryProfiles.Add(E.SalaryProfile.Create(c.Alice.Id, new DateOnly(2026, 9, 1), 9000m, "monthly", null, null, null));
        await c.Kit.Db.SaveChangesAsync();

        await Lock(c);

        Assert.Equal(approvedNet, c.Kit.Payslips.Rendered.Single(d => d.StaffId == "ALICE").Net);
    }

    [Fact]
    public async Task A_lock_that_cannot_draw_a_payslip_leaves_the_run_approved_with_no_lock_and_no_payslips()
    {
        var c = await ApprovedAsync();
        var broken = new ThrowingRenderer();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LockPayrollRunCommandHandler(c.Kit.Db, c.Kit.Audit, c.Kit.Clock, broken).Handle(new LockPayrollRunCommand(c.RunId, c.Version, c.H), CancellationToken.None));

        c.Kit.Db.ChangeTracker.Clear();
        Assert.Equal("approved", (await c.Kit.Db.PayrollRuns.AsNoTracking().SingleAsync(r => r.Id == c.RunId)).State);
        Assert.Empty(await c.Kit.Db.Payslips.AsNoTracking().ToListAsync());
        Assert.Empty(await c.Kit.Db.PayrollLocks.AsNoTracking().ToListAsync());
    }

    private sealed class ThrowingRenderer : IPayslipRenderer
    {
        public byte[] Render(PayslipDocument document) => throw new InvalidOperationException("No font.");
        public byte[] Protect(byte[] pdf, string password) => pdf;
    }

    // ── the register ────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_register_lists_a_months_payslips_for_someone_who_can_see_payroll_and_refuses_everyone_else()
    {
        var c = await ApprovedAsync();
        await Lock(c);

        var rows = await Register(c, c.Hohr);
        Assert.Equal(["ALICE", "BOB"], rows.Select(r => r.StaffId).ToList());
        Assert.All(rows, r => Assert.Equal(10, r.Month));
        Assert.Empty(await Register(c, c.Hohr, 2026, 9));
        await Assert.ThrowsAsync<ForbiddenException>(() => Register(c, c.Alice));
    }
}
