using HRNexus.Application.Common.Interfaces;
using HRNexus.Application.Payroll.Commands.Run;
using HRNexus.Domain.Constants;
using HRNexus.Domain.Entities;
using HRNexus.Domain.Payroll;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HRNexus.Application.Payroll.Exports;

/// <summary>The files a locked run can be turned into.</summary>
public static class PayrollExportKinds
{
    public const string Summary = "summary";
    public const string Bank = "bank";
    public const string Epf = "epf";
    public const string Socso = "socso";
    public const string Eis = "eis";
    public const string Pcb = "pcb";

    public static readonly IReadOnlyList<string> All = [Summary, Bank, Epf, Socso, Eis, Pcb];
}

/// <summary>A file ready to hand out. <see cref="RowsOmitted"/> counts people the bank file could not pay (no account on file).</summary>
public sealed record PayrollExportFile(string FileName, string ContentType, byte[] Content, int RowsOmitted);

/// <summary>
/// Takes one file out of a locked run. Needs payroll.export, re-checked in the database. Everything comes from the
/// frozen figures of the run; nothing is recalculated. The bank file and the statutory listings are the files that leave
/// the company, so the first of them marks the run exported and it can no longer be reopened under them; the summary
/// is an internal view and does not.
/// </summary>
public record ExportPayrollRunCommand(Guid RunId, string Kind, string? Format, PayrollActor By) : IRequest<PayrollExportFile>;

public class ExportPayrollRunCommandHandler(IAppDbContext db, IAuditService audit, IDateTimeProvider clock)
    : IRequestHandler<ExportPayrollRunCommand, PayrollExportFile>
{
    private static readonly string[] SummaryHeader =
        ["Staff ID", "Name", "Gross", "Deductions from gross", "Statutory and tax", "Other deductions", "Net", "Employer cost", "Bank account on file"];

    public async Task<PayrollExportFile> Handle(ExportPayrollRunCommand req, CancellationToken ct)
    {
        await PayrollAccess.RequireAsync(db, AppConstants.Permissions.PayrollExport, req.By.Id, ct, "You are not allowed to export payroll.");
        if (!PayrollExportKinds.All.Contains(req.Kind))
            throw new ArgumentException($"Unknown file. Choose one of: {string.Join(", ", PayrollExportKinds.All)}.");
        var bankFormat = req.Kind == PayrollExportKinds.Bank ? BankFileFormats.Resolve(req.Format) : null;

        var run = await PayrollRunWork.LoadAsync(db, req.RunId, ct);
        if (run.State != PayrollRunState.Locked)
            throw new InvalidOperationException("Files can only be made from a locked run: until then its figures can still change.");

        var lines = run.Lines.Where(l => !l.Excluded).OrderBy(l => l.StaffId, StringComparer.Ordinal).ToList();
        var ids = lines.Select(l => l.EmployeeId).ToList();
        var lastDay = new DateOnly(run.Year, run.Month, DateTime.DaysInMonth(run.Year, run.Month));

        byte[] content;
        string extension = "csv", contentType = "text/csv";
        var omitted = 0;
        switch (req.Kind)
        {
            case PayrollExportKinds.Summary:
                content = Summary(lines, await BankAccountsAsync(ids, lastDay, ct));
                break;
            case PayrollExportKinds.Bank:
                var accounts = await BankAccountsAsync(ids, lastDay, ct);
                var rows = new List<BankPaymentRow>();
                foreach (var l in lines.Where(l => l.Net > 0m))
                {
                    if (accounts.TryGetValue(l.EmployeeId, out var a))
                        rows.Add(new BankPaymentRow(l.StaffId, string.IsNullOrWhiteSpace(a.Holder) ? l.Name : a.Holder!, a.Bank ?? "", a.Account, l.Net));
                    else omitted++;
                }
                content = bankFormat!.Build(new BankFileInput(run.Year, run.Month, rows));
                extension = bankFormat.Extension;
                contentType = bankFormat.ContentType;
                break;
            case PayrollExportKinds.Pcb:
                content = Listing(lines, await IdentifiersAsync(ids, ct), ["Staff ID", "Name", "IC or passport", "PCB amount"],
                    l =>
                    {
                        var pcb = SumType(l, "pcb");
                        return pcb > 0m ? [CsvWriter.Money(pcb)] : null;
                    });
                break;
            default:   // epf, socso, eis
                content = Listing(lines, await IdentifiersAsync(ids, ct),
                    ["Staff ID", "Name", "IC or passport", "Gross pay (reference)", "Employee amount", "Employer amount"],
                    l =>
                    {
                        var ee = SumType(l, $"{req.Kind}-employee");
                        var er = SumType(l, $"{req.Kind}-employer");
                        return ee == 0m && er == 0m ? null : [CsvWriter.Money(l.Gross), CsvWriter.Money(ee), CsvWriter.Money(er)];
                    });
                break;
        }

        // The files that leave the company freeze the month: the first one sets the mark. The audit row says who took which
        // file for which month, never an amount, an account or an IC number. The mark and the audit row are saved together
        // (the audit service saves the context), so the month can never be frozen without a record of who did it, and a
        // file is never handed out unless both were saved. A concurrent change is a clean 409.
        if (req.Kind != PayrollExportKinds.Summary && run.ExportedAt is null) run.MarkExported(clock.UtcNow);
        try
        {
            await PayrollRunWork.AuditAsync(audit, run, $"Exported {req.Kind}", req.By, ct);
            await db.SaveChangesAsync(ct);   // a no-op once the audit service has saved; keeps the mark saved with any other audit sink
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new InvalidOperationException("Payroll was being changed at the same moment. Try again.");
        }
        return new PayrollExportFile($"payroll-{run.Year}-{run.Month:D2}-{req.Kind}.{extension}", contentType, content, omitted);
    }

    private static decimal SumType(PayrollRunLine l, string type) => l.Items.Where(i => i.Type == type).Sum(i => i.Amount);

    private static decimal SumSections(PayrollRunLine l, params LineSection[] sections) => l.Items.Where(i => sections.Contains(i.Section)).Sum(i => i.Amount);

    private static byte[] Summary(List<PayrollRunLine> lines, Dictionary<Guid, (string? Bank, string Account, string? Holder)> accounts) =>
        CsvWriter.Build(SummaryHeader, lines.Select(l => (IReadOnlyList<string>)
        [
            CsvWriter.Text(l.StaffId), CsvWriter.Text(l.Name), CsvWriter.Money(l.Gross),
            CsvWriter.Money(SumSections(l, LineSection.GrossDeduction)), CsvWriter.Money(SumSections(l, LineSection.EmployeeStatutory, LineSection.Tax)),
            CsvWriter.Money(SumSections(l, LineSection.OtherDeduction)), CsvWriter.Money(l.Net), CsvWriter.Money(l.EmployerCost),
            accounts.ContainsKey(l.EmployeeId) ? "yes" : "no",
        ]));

    /// <summary>A listing with the person's identity columns, then the cells <paramref name="figures"/> gives; a null result leaves the person out of the file.</summary>
    private static byte[] Listing(List<PayrollRunLine> lines, Dictionary<Guid, string> identifiers, string[] header,
        Func<PayrollRunLine, IReadOnlyList<string>?> figures)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var l in lines)
            if (figures(l) is { } cells)
                rows.Add([CsvWriter.Text(l.StaffId), CsvWriter.Text(l.Name), CsvWriter.Text(identifiers.GetValueOrDefault(l.EmployeeId, "")), .. cells]);
        return CsvWriter.Build(header, rows);
    }

    /// <summary>The IC number, else the passport number, of each person. Read only for the files that need it.</summary>
    private async Task<Dictionary<Guid, string>> IdentifiersAsync(List<Guid> ids, CancellationToken ct) =>
        (await db.Staff.AsNoTracking().IgnoreAutoIncludes().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.IcNo, s.PassportNo }).ToListAsync(ct))
        .ToDictionary(s => s.Id, s => !string.IsNullOrWhiteSpace(s.IcNo) ? s.IcNo! : s.PassportNo ?? "");

    /// <summary>
    /// The account of each person who has one: from their latest salary row on or before the end of the month that
    /// names an account. Salary rows are append-only and a raise is entered without the bank fields, so a blank account
    /// means "not entered again", never "no account": skipping blank rows keeps a person with a raise in the bank file. The
    /// account is encrypted, so the rows are filtered here; only the bank columns are read (no salary amount is decrypted).
    /// </summary>
    private async Task<Dictionary<Guid, (string? Bank, string Account, string? Holder)>> BankAccountsAsync(List<Guid> ids, DateOnly lastDay, CancellationToken ct)
    {
        var rows = await db.SalaryProfiles.AsNoTracking().Where(p => ids.Contains(p.EmployeeId) && p.EffectiveFrom <= lastDay)
            .Select(p => new { p.EmployeeId, p.EffectiveFrom, p.BankName, p.BankAccount, p.BankHolder }).ToListAsync(ct);
        return rows.Where(p => !string.IsNullOrWhiteSpace(p.BankAccount))
            .GroupBy(p => p.EmployeeId)
            .Select(g => g.OrderByDescending(p => p.EffectiveFrom).First())
            .ToDictionary(p => p.EmployeeId, p => (p.BankName, p.BankAccount!, p.BankHolder));
    }
}
